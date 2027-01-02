use core::cell::UnsafeCell;
use core::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Condvar, Mutex, OnceLock, RwLock};
use std::thread::{self, JoinHandle};

use crate::bsg_common::{
    FRAME_INDEX, IN_RAID, MAIN_PLAYER_PTR, MC_OFF_FREEFALL_TIME, MC_OFF_IS_PRONE,
    MC_OFF_PLAYER, MC_OFF_POSE_LEVEL, MC_OFF_PREV_POS, PLAYER_OFF_MC, Vec3, is_ai_player,
    is_human_player, now_qpc, qpc_ticks_per_us,
};
use crate::hook::RelaySlab;
use crate::sync_primitives::{DoubleBuffer, MainThreadCell, SpscRing};

// Note: `EFT.MovementContext.AnimatorStatesLateUpdate` (GA!0x0880320, 76B) is inlined into
// `EFT.Player.LateUpdate` (GA!0x25B86E0 +0xB3: `cmp byte ptr [rcx+0x360], 0`).
// Therefore V3-KIN injects `(motion, dt)` directly inside `unity_hooks::detour_update_avatars`
// at the exact moment a bot's BodyAnimator is skipped — the exact same Unity PlayerLoop slot where
// vanilla `OnStateMove` writes `[mc + 0x360..0x370]` right before `Player.LateUpdate` consumes it!
// Zero extra inline hook, zero hash lookup, zero main-player/T0/T1 overhead.

// Verified EFT.Player field offsets
const PLAYER_OFF_INPUT_DIR: usize = 0x00A8; // Vector2 <InputDirection>
const PLAYER_OFF_LAST_MOVE: usize = 0x00C4; // float _lastMovement (UnityEngine.Time.time)

// Verified EFT.MovementContext field offsets
const MC_OFF_MOVE_DIR: usize = 0x00B8;        // Vector2 _movementDirection
const MC_OFF_STATE_SPEED_LIM: usize = 0x01B4; // float <StateSpeedLimit>
const MC_OFF_LAST_DT: usize = 0x0258;         // float <LastDeltaTime>
const MC_OFF_IN_MOUNTED: usize = 0x0260;      // bool _inMountedState
const MC_OFF_SCHED_APPLY: usize = 0x0360;     // bool _scheduleDirectApplyMotion
const MC_OFF_SCHED_MOTION: usize = 0x0364;    // Vector3 _scheduledMotion
const MC_OFF_SCHED_DT: usize = 0x0370;        // float _scheduledDeltaTime
const MC_OFF_MAX_SPEED: usize = 0x0384;       // float <MaxSpeed>
const MC_OFF_SPRINT_SPEED: usize = 0x0388;    // float <SprintingSpeed>
const MC_OFF_CHAR_SPEED: usize = 0x03A8;      // float <CharacterMovementSpeed> (0..1)
const MC_OFF_REAL_FORWARD: usize = 0x03E4;    // Vector3 _playerRealForward
const MC_OFF_IS_GROUNDED: usize = 0x03F1;     // bool _isGrounded
const MC_OFF_SURFACE_NORMAL: usize = 0x0400;  // Vector3 <PlayerSurfaceUpAlignNormal>
const MC_OFF_IS_SPRINT_BTN: usize = 0x0470;   // bool IsSprintButtonPressed

// Verified EFT.BotOwner / BotMemory / EnemyInfo / ShootData field offsets
const BOT_OFF_MEMORY: usize = 0x0060;
const BOT_OFF_SHOOT_DATA: usize = 0x0280;
const MEM_OFF_IS_IN_COVER: usize = 0x0058;
const MEM_OFF_GOAL_ENEMY: usize = 0x0060;
const MEM_OFF_UNDER_FIRE_END: usize = 0x0090;
const ENEMY_OFF_IS_VISIBLE: usize = 0x0095;
const ENEMY_OFF_LAST_POS: usize = 0x00C8;
const SHOOT_OFF_SHOOTING: usize = 0x0064;

// ==================== Limits & Feature Gates ====================
pub const MAX_MC_ENTITIES: usize = 64;
pub const MAX_MC_BOTS: usize = 64;
pub const MAX_STATIC_COVERS: usize = 16384;
pub const MAX_HEARING_EVENTS: usize = 64;

pub static ENABLE_V30_KINEMATIC_PROXY: AtomicBool = AtomicBool::new(false);
pub static ENABLE_V30_MC_BRAIN_POOL: AtomicBool = AtomicBool::new(false);
pub static V30_BRAIN_WORKER_TARGET: AtomicU32 = AtomicU32::new(2);
pub static V30_BRAIN_STEP_INTERVAL_MS: AtomicU32 = AtomicU32::new(50); // 20 Hz default for far bots
pub static V30_T3_KIN_STRIDE: AtomicU32 = AtomicU32::new(3); // Staggered 3-frame dt-accumulated V3-KIN for T3 offscreen AI

static CURRENT_GAME_TIME_BITS: AtomicU32 = AtomicU32::new(0);
static CURRENT_FRAME_DT_BITS: AtomicU32 = AtomicU32::new(0);
static CURRENT_EPOCH: AtomicU64 = AtomicU64::new(1);

// ==================== Telemetry ====================
pub static STAT_V30_KIN_STEPS: AtomicU64 = AtomicU64::new(0);
pub static STAT_V30_KIN_DEFERRED: AtomicU64 = AtomicU64::new(0);
pub static STAT_V30_KIN_SKIPPED_IDLE: AtomicU64 = AtomicU64::new(0);
pub static STAT_V30_MC_DISPATCHES: AtomicU64 = AtomicU64::new(0);
pub static STAT_V30_MC_PACK_US: AtomicU64 = AtomicU64::new(0);
pub static STAT_V30_MC_WORK_US: AtomicU64 = AtomicU64::new(0);
pub static STAT_V30_MC_COVER_SCORED: AtomicU64 = AtomicU64::new(0);
pub static STAT_V30_MC_INTENTS_VALID: AtomicU64 = AtomicU64::new(0);
pub static STAT_V30_MC_INTENTS_EXPIRED: AtomicU64 = AtomicU64::new(0);

// ==================== FFI Input / Output POD Structs ====================

/// Per-frame compact bot descriptor passed from C# (pointer-only, zero per-field C# interop!).
/// Rust reads all gameplay/physics/memory fields directly via verified offsets in 3-16us.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct McBotInput {
    pub player_ptr: usize,
    pub bot_ptr: usize,
    pub body_tier: u8,  // 0=T0, 1=T1, 2=T2, 3=T3
    pub brain_tier: u8, // 0=NearMain, 1=FarMultiCore, 2=ExemptBoss, 3=ExemptSain
    pub is_alive: u8,
    pub is_combat: u8,
    pub _pad: u32,
}

/// Static cover point uploaded ONCE per raid from `AICoversData.Points`.
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct StaticCoverPoint {
    pub cover_id: i32,
    pub pos: Vec3,
    pub wall_dir_x: f32,
    pub wall_dir_z: f32,
    pub cover_level: i32,
    pub place_id: i32,
    pub conn_group: i32,
}

/// Hearing event pushed into lock-free SPSC ring (32B POD).
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct HearingEvent {
    pub pos: Vec3,
    pub power: f32,
    pub time: f32,
    pub sound_type: u32,
    pub source_player_ptr: usize,
}

impl HearingEvent {
    const EMPTY: Self = Self {
        pos: Vec3::ZERO,
        power: 0.0,
        time: -100.0,
        sound_type: 0,
        source_player_ptr: 0,
    };
}

/// Fixed 64B intent + precomputed spatial/kinematic output slot per bot (double-buffered, TTL-checked).
#[repr(C)]
#[derive(Clone, Copy)]
pub struct BotIntentSlot {
    pub player_ptr: usize,     // +0x00 (8B)
    pub bot_ptr: usize,        // +0x08 (8B)
    pub frame_id: u64,         // +0x10 (8B)
    pub epoch: u32,            // +0x18 (4B)
    pub valid_mask: u32,       // +0x1C (4B) bit0=kin, bit1=cover, bit2=threat, bit3=avoid, bit4=hearing
    pub kin_motion: Vec3,      // +0x20 (12B)
    pub kin_dt: f32,           // +0x2C (4B)
    pub best_cover_id: i32,    // +0x30 (4B)
    pub best_cover_score: f32, // +0x34 (4B)
    pub nearest_enemy_dist: f32, // +0x38 (4B)
    pub avoid_x: f32,          // +0x3C (4B) -> total 64B
}

const _: () = assert!(core::mem::size_of::<BotIntentSlot>() == 64);

pub const INTENT_BIT_KINEMATIC: u32 = 1 << 0;
pub const INTENT_BIT_COVER: u32 = 1 << 1;
pub const INTENT_BIT_THREAT: u32 = 1 << 2;
pub const INTENT_BIT_AVOID: u32 = 1 << 3;
pub const INTENT_BIT_HEARING: u32 = 1 << 4;

impl BotIntentSlot {
    pub const EMPTY: Self = Self {
        player_ptr: 0,
        bot_ptr: 0,
        frame_id: 0,
        epoch: 0,
        valid_mask: 0,
        kin_motion: Vec3::ZERO,
        kin_dt: 0.0,
        best_cover_id: -1,
        best_cover_score: -1e9,
        nearest_enemy_dist: 1e6,
        avoid_x: 0.0,
    };
}

/// Extended Top-4 cover candidates for two-stage main-thread PhysX verification.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct BotCoverTopK {
    pub player_ptr: usize,
    pub frame_id: u64,
    pub cover_ids: [i32; 4],
    pub scores: [f32; 4],
}

impl BotCoverTopK {
    pub const EMPTY: Self = Self {
        player_ptr: 0,
        frame_id: 0,
        cover_ids: [-1; 4],
        scores: [-1e9; 4],
    };
}

// ==================== Internal Double-Buffered Snapshots ====================

#[derive(Clone, Copy)]
struct EntitySnap {
    player_ptr: usize,
    pos: Vec3,
    forward: Vec3,
    is_ai: u8,
    is_alive: u8,
}

impl EntitySnap {
    const EMPTY: Self = Self {
        player_ptr: 0,
        pos: Vec3::ZERO,
        forward: Vec3 { x: 0.0, y: 0.0, z: 1.0 },
        is_ai: 0,
        is_alive: 0,
    };
}

#[derive(Clone, Copy)]
struct BotSnap {
    player_ptr: usize,
    bot_ptr: usize,
    mc_ptr: usize,
    body_tier: u8,
    brain_tier: u8,
    is_alive: u8,
    is_combat: u8,
    // Movement & kinematic state (native-read directly from Player/MovementContext)
    pos: Vec3,
    forward: Vec3,
    surface_normal: Vec3,
    input_x: f32,
    input_y: f32,
    last_move_time: f32,
    char_speed: f32,
    max_speed: f32,
    sprint_speed: f32,
    state_speed_limit: f32,
    pose_level: f32,
    last_dt: f32,
    freefall_time: f32,
    is_sprint: u8,
    is_prone: u8,
    is_grounded: u8,
    in_mounted: u8,
    // Brain / memory / combat state (native-read directly from BotOwner/BotMemory/EnemyInfo/ShootData)
    is_in_cover: u8,
    is_shooting: u8,
    has_goal_enemy: u8,
    goal_enemy_visible: u8,
    goal_enemy_pos: Vec3,
    under_fire_end: f32,
}

impl BotSnap {
    const EMPTY: Self = Self {
        player_ptr: 0,
        bot_ptr: 0,
        mc_ptr: 0,
        body_tier: 0,
        brain_tier: 0,
        is_alive: 0,
        is_combat: 0,
        pos: Vec3::ZERO,
        forward: Vec3 { x: 0.0, y: 0.0, z: 1.0 },
        surface_normal: Vec3 { x: 0.0, y: 1.0, z: 0.0 },
        input_x: 0.0,
        input_y: 0.0,
        last_move_time: -100.0,
        char_speed: 0.0,
        max_speed: 4.0,
        sprint_speed: 6.5,
        state_speed_limit: 4.0,
        pose_level: 1.0,
        last_dt: 0.016,
        freefall_time: 0.0,
        is_sprint: 0,
        is_prone: 0,
        is_grounded: 1,
        in_mounted: 0,
        is_in_cover: 0,
        is_shooting: 0,
        has_goal_enemy: 0,
        goal_enemy_visible: 0,
        goal_enemy_pos: Vec3::ZERO,
        under_fire_end: 0.0,
    };
}

const MAX_ACTIVE_SOUNDS: usize = 16;

struct WorldSnapBuf {
    frame_id: u64,
    epoch: u32,
    game_time: f32,
    dt: f32,
    entity_count: usize,
    bot_count: usize,
    active_sound_count: usize,
    entities: [EntitySnap; MAX_MC_ENTITIES],
    bots: [BotSnap; MAX_MC_BOTS],
    active_sounds: [HearingEvent; MAX_ACTIVE_SOUNDS],
}

impl WorldSnapBuf {
    const fn new() -> Self {
        Self {
            frame_id: 0,
            epoch: 0,
            game_time: 0.0,
            dt: 0.016,
            entity_count: 0,
            bot_count: 0,
            active_sound_count: 0,
            entities: [EntitySnap::EMPTY; MAX_MC_ENTITIES],
            bots: [BotSnap::EMPTY; MAX_MC_BOTS],
            active_sounds: [HearingEvent::EMPTY; MAX_ACTIVE_SOUNDS],
        }
    }
}

struct IntentBuf {
    frame_id: u64,
    epoch: u32,
    count: usize,
    slots: [BotIntentSlot; MAX_MC_BOTS],
    cover_topk: [BotCoverTopK; MAX_MC_BOTS],
}

impl IntentBuf {
    const fn new() -> Self {
        Self {
            frame_id: 0,
            epoch: 0,
            count: 0,
            slots: [BotIntentSlot::EMPTY; MAX_MC_BOTS],
            cover_topk: [BotCoverTopK::EMPTY; MAX_MC_BOTS],
        }
    }
}

/// Static BSS double-slot storage synchronized by `POOL_IN_FLIGHT` + `ACTIVE_*_BUF`.
/// Eliminates `static mut` and allows disjoint raw-pointer worker writes without aliasing `&mut`.
struct PoolBufferPair<T> {
    slots: [UnsafeCell<T>; 2],
}

// SAFETY: Access is partitioned between Main Thread and workers via `POOL_IN_FLIGHT` and `ACTIVE_*_BUF`.
unsafe impl<T: Send> Sync for PoolBufferPair<T> {}

impl<T> PoolBufferPair<T> {
    const fn new(a: T, b: T) -> Self {
        Self {
            slots: [UnsafeCell::new(a), UnsafeCell::new(b)],
        }
    }

    #[inline(always)]
    unsafe fn get(&self, idx: usize) -> &T {
        unsafe { &*self.slots[idx & 1].get() }
    }

    #[inline(always)]
    unsafe fn get_mut(&self, idx: usize) -> &mut T {
        unsafe { &mut *self.slots[idx & 1].get() }
    }

    #[inline(always)]
    fn as_mut_ptr(&self, idx: usize) -> *mut T {
        self.slots[idx & 1].get()
    }
}

static SNAP_BUFS: PoolBufferPair<WorldSnapBuf> =
    PoolBufferPair::new(WorldSnapBuf::new(), WorldSnapBuf::new());
static ACTIVE_SNAP_BUF: AtomicUsize = AtomicUsize::new(0);

static INTENT_BUFS: PoolBufferPair<IntentBuf> =
    PoolBufferPair::new(IntentBuf::new(), IntentBuf::new());
static ACTIVE_INTENT_BUF: AtomicUsize = AtomicUsize::new(0);

// Static cover graph (written ONCE on raid enter, sorted into 40m 2D CSR spatial cells; RwLock-protected!)
const COVER_CELL_SIZE: f32 = 40.0;
const COVER_INV_CELL_SIZE: f32 = 1.0 / COVER_CELL_SIZE;

#[derive(Clone, Copy)]
struct CoverCellBucket {
    key: u64,
    start: u32,
    len: u32, // 0 == empty bucket sentinel (safe for all (cx, cz) including (-1, -1)!)
}

impl CoverCellBucket {
    const EMPTY: Self = Self { key: 0, start: 0, len: 0 };
}

struct StaticCoverIndex {
    covers: Vec<StaticCoverPoint>,
    grid: Vec<CoverCellBucket>,
}

impl StaticCoverIndex {
    const fn new() -> Self {
        Self {
            covers: Vec::new(),
            grid: Vec::new(),
        }
    }

    fn clear(&mut self) {
        self.covers.clear();
        self.grid.clear();
    }

    fn rebuild_from(&mut self, raw: &[StaticCoverPoint]) {
        self.covers.clear();
        self.grid.clear();
        self.covers.reserve(raw.len());
        for &c in raw {
            if c.pos.x.is_finite() && c.pos.y.is_finite() && c.pos.z.is_finite() {
                self.covers.push(c);
            }
        }
        let n = self.covers.len();
        if n == 0 {
            return;
        }
        // Sort covers contiguously by 2D 40m cell key so each cell is a single cache-friendly slice.
        self.covers.sort_unstable_by_key(|c| {
            let (cx, cz) = cover_cell_coords(c.pos.x, c.pos.z);
            cover_cell_key(cx, cz)
        });

        // Count unique cells
        let mut unique_cells = 0usize;
        let mut i = 0usize;
        while i < n {
            let (cx, cz) = cover_cell_coords(self.covers[i].pos.x, self.covers[i].pos.z);
            let k = cover_cell_key(cx, cz);
            unique_cells += 1;
            i += 1;
            while i < n {
                let (nx, nz) = cover_cell_coords(self.covers[i].pos.x, self.covers[i].pos.z);
                if cover_cell_key(nx, nz) != k {
                    break;
                }
                i += 1;
            }
        }

        let table_len = (unique_cells * 2).max(64).next_power_of_two();
        let mask = table_len - 1;
        self.grid.resize(table_len, CoverCellBucket::EMPTY);

        let mut start = 0usize;
        while start < n {
            let (cx, cz) = cover_cell_coords(self.covers[start].pos.x, self.covers[start].pos.z);
            let k = cover_cell_key(cx, cz);
            let mut end = start + 1;
            while end < n {
                let (nx, nz) = cover_cell_coords(self.covers[end].pos.x, self.covers[end].pos.z);
                if cover_cell_key(nx, nz) != k {
                    break;
                }
                end += 1;
            }
            let mut slot = cover_cell_hash(k, mask);
            while self.grid[slot].len != 0 {
                slot = (slot + 1) & mask;
            }
            self.grid[slot] = CoverCellBucket {
                key: k,
                start: start as u32,
                len: (end - start) as u32,
            };
            start = end;
        }
    }
}

static COVER_INDEX: RwLock<StaticCoverIndex> = RwLock::new(StaticCoverIndex::new());

#[inline(always)]
fn cover_cell_coords(x: f32, z: f32) -> (i32, i32) {
    ((x * COVER_INV_CELL_SIZE).floor() as i32, (z * COVER_INV_CELL_SIZE).floor() as i32)
}

#[inline(always)]
fn cover_cell_key(cx: i32, cz: i32) -> u64 {
    ((cx as u32 as u64) << 32) | (cz as u32 as u64)
}

#[inline(always)]
fn cover_cell_hash(key: u64, mask: usize) -> usize {
    let h = key.wrapping_mul(0x9E37_79B9_7F4A_7C15u64);
    ((h ^ (h >> 32)) as usize) & mask
}



#[inline]
fn score_top4_covers_spatial(
    covers: &[StaticCoverPoint],
    grid: &[CoverCellBucket],
    bot_pos: Vec3,
    threat_pos: Vec3,
) -> ([i32; 4], [f32; 4]) {
    let mut best_ids = [-1i32; 4];
    let mut best_scores = [-1e9f32; 4];
    if covers.is_empty()
        || grid.is_empty()
        || !bot_pos.x.is_finite()
        || !bot_pos.y.is_finite()
        || !bot_pos.z.is_finite()
    {
        return (best_ids, best_scores);
    }

    let mask = grid.len() - 1;
    let (bcx, bcz) = cover_cell_coords(bot_pos.x, bot_pos.z);

    // 40m radius is mathematically guaranteed to reside inside the 3x3 neighborhood of 40m cells!
    for dz_cell in -1..=1 {
        let cz = bcz.wrapping_add(dz_cell);
        for dx_cell in -1..=1 {
            let cx = bcx.wrapping_add(dx_cell);
            let k = cover_cell_key(cx, cz);
            let mut slot = cover_cell_hash(k, mask);
            loop {
                let bkt = grid[slot];
                if bkt.len == 0 {
                    break;
                }
                if bkt.key == k {
                    let s = (bkt.start as usize).min(covers.len());
                    let e = s.saturating_add(bkt.len as usize).min(covers.len());
                    for c in &covers[s..e] {
                        let dx = c.pos.x - bot_pos.x;
                        let dy = c.pos.y - bot_pos.y;
                        let dz = c.pos.z - bot_pos.z;
                        if dy.abs() > 8.0 {
                            continue;
                        }
                        let d2 = dx * dx + dz * dz;
                        if d2 > 1600.0 {
                            continue;
                        }

                        let tx = threat_pos.x - c.pos.x;
                        let tz = threat_pos.z - c.pos.z;
                        let tlen = (tx * tx + tz * tz).sqrt().max(0.01);
                        let shield_dot = (c.wall_dir_x * tx + c.wall_dir_z * tz) / tlen;

                        let level_bonus = if c.cover_level >= 2 {
                            12.0
                        } else if c.cover_level == 1 {
                            6.0
                        } else {
                            0.0
                        };
                        let score = level_bonus + shield_dot * 15.0 - d2.sqrt() * 0.45;

                        if score > best_scores[3] {
                            let mut pos_k = 3;
                            while pos_k > 0 && score > best_scores[pos_k - 1] {
                                best_scores[pos_k] = best_scores[pos_k - 1];
                                best_ids[pos_k] = best_ids[pos_k - 1];
                                pos_k -= 1;
                            }
                            best_scores[pos_k] = score;
                            best_ids[pos_k] = c.cover_id;
                        }
                    }
                    break;
                }
                slot = (slot + 1) & mask;
            }
        }
    }

    (best_ids, best_scores)
}

// ==================== Lock-Free Hearing Queue + Main-Thread Sliding Window ====================
// Replaces the old racy `HEARING_RING`: producers push into `HEARING_QUEUE` (SpscRing),
// `dispatch_frame` drains into `HEARING_WINDOW` on Main Thread, filters active sounds (<= 2.0s),
// and embeds the immutable slice directly into `WorldSnapBuf` for zero-race worker reads!
static HEARING_QUEUE: SpscRing<HearingEvent, MAX_HEARING_EVENTS> = SpscRing::new();

struct HearingWindow {
    events: [HearingEvent; MAX_ACTIVE_SOUNDS],
    len: usize,
}

impl HearingWindow {
    const fn new() -> Self {
        Self {
            events: [HearingEvent::EMPTY; MAX_ACTIVE_SOUNDS],
            len: 0,
        }
    }

    fn clear(&mut self) {
        self.len = 0;
    }

    fn ingest_and_snapshot(&mut self, game_time: f32, out: &mut [HearingEvent; MAX_ACTIVE_SOUNDS]) -> usize {
        // 1. Prune expired sounds from previous frames
        let mut kept = 0usize;
        for i in 0..self.len {
            let ev = self.events[i];
            let age = game_time - ev.time;
            if ev.power > 0.1 && age >= 0.0 && age <= 2.0 {
                self.events[kept] = ev;
                kept += 1;
            }
        }
        self.len = kept;

        // 2. Drain newly pushed events from lock-free SPSC queue
        while let Some(ev) = HEARING_QUEUE.try_pop() {
            let age = game_time - ev.time;
            if ev.power > 0.1 && age >= 0.0 && age <= 2.0 {
                if self.len < MAX_ACTIVE_SOUNDS {
                    self.events[self.len] = ev;
                    self.len += 1;
                } else {
                    // Evict oldest slot (index 0) to keep newest sounds
                    self.events.copy_within(1..MAX_ACTIVE_SOUNDS, 0);
                    self.events[MAX_ACTIVE_SOUNDS - 1] = ev;
                }
            }
        }

        out[..self.len].copy_from_slice(&self.events[..self.len]);
        self.len
    }
}

static HEARING_WINDOW: MainThreadCell<HearingWindow> = MainThreadCell::new(HearingWindow::new());

// ==================== T3 Offscreen Non-Combat Player Table (for bit 40 V3-ARMS) ====================
const MAX_T3_ARMS_PLAYERS: usize = 128;
static T3_ARMS: DoubleBuffer<usize, MAX_T3_ARMS_PLAYERS> = DoubleBuffer::new(0);

// ==================== T3 Offscreen Staggered V3-KIN Accumulator Table ====================
// Defers (stride - 1) out of `stride` frames on completely invisible T3 bots with exact accumulated dt
// (scaled with stride, <= 0.25s), using tombstone open-addressing (0% collision up to 256 bots) and
// per-frame deduplication (guards against Unity calling Animator::UpdateAvatars twice per frame!).
const KIN_ACCUM_SLOTS: usize = 256;
const KIN_TOMBSTONE: usize = 1;
const KIN_NO_FRAME: u64 = u64::MAX;

#[derive(Clone, Copy)]
struct KinAccumEntry {
    player_ptr: usize,
    accum_dt: f32,
    last_frame: u64,
}
impl KinAccumEntry {
    const EMPTY: Self = Self {
        player_ptr: 0,
        accum_dt: 0.0,
        last_frame: KIN_NO_FRAME,
    };
}

struct KinAccumTable {
    entries: [KinAccumEntry; KIN_ACCUM_SLOTS],
}

impl KinAccumTable {
    const fn new() -> Self {
        Self {
            entries: [KinAccumEntry::EMPTY; KIN_ACCUM_SLOTS],
        }
    }

    fn reset(&mut self) {
        self.entries = [KinAccumEntry::EMPTY; KIN_ACCUM_SLOTS];
    }

    #[inline]
    fn find_existing(&self, player_ptr: usize) -> Option<usize> {
        let start = ((player_ptr >> 4) ^ (player_ptr >> 12)) & (KIN_ACCUM_SLOTS - 1);
        for step in 0..KIN_ACCUM_SLOTS {
            let idx = (start + step) & (KIN_ACCUM_SLOTS - 1);
            let p = self.entries[idx].player_ptr;
            if p == player_ptr {
                return Some(idx);
            }
            if p == 0 {
                return None;
            }
        }
        None
    }

    #[inline]
    fn find_or_alloc(&mut self, player_ptr: usize, frame: u64) -> usize {
        let start = ((player_ptr >> 4) ^ (player_ptr >> 12)) & (KIN_ACCUM_SLOTS - 1);
        let mut first_reusable: Option<usize> = None;
        for step in 0..KIN_ACCUM_SLOTS {
            let idx = (start + step) & (KIN_ACCUM_SLOTS - 1);
            let e = &self.entries[idx];
            if e.player_ptr == player_ptr {
                return idx;
            }
            if e.player_ptr == 0 {
                let target = first_reusable.unwrap_or(idx);
                if target != idx || self.entries[target].player_ptr != player_ptr {
                    self.entries[target] = KinAccumEntry {
                        player_ptr,
                        accum_dt: 0.0,
                        last_frame: KIN_NO_FRAME,
                    };
                }
                return target;
            }
            if first_reusable.is_none() {
                let stale = e.player_ptr == KIN_TOMBSTONE
                    || (e.last_frame != KIN_NO_FRAME && frame > e.last_frame.saturating_add(120));
                if stale {
                    first_reusable = Some(idx);
                }
            }
        }
        let target = first_reusable.unwrap_or(start);
        self.entries[target] = KinAccumEntry {
            player_ptr,
            accum_dt: 0.0,
            last_frame: KIN_NO_FRAME,
        };
        target
    }

    #[inline]
    fn clear_player(&mut self, player_ptr: usize) {
        if let Some(slot) = self.find_existing(player_ptr) {
            self.entries[slot] = KinAccumEntry {
                player_ptr: KIN_TOMBSTONE,
                accum_dt: 0.0,
                last_frame: KIN_NO_FRAME,
            };
        }
    }
}

static KIN_ACCUM: MainThreadCell<KinAccumTable> = MainThreadCell::new(KinAccumTable::new());

/// 0-frame death/hit wakeup cleanup: removes player from T3 Arms table and clears its KIN accumulator.
pub fn clear_player_t3_arms_and_kin(player: usize) {
    if player < 0x10000 {
        return;
    }
    unsafe {
        T3_ARMS.mutate_active_in_place(|slice| {
            for p in slice.iter_mut() {
                if *p == player {
                    *p = 0;
                }
            }
        });
        KIN_ACCUM.with_mut(|tbl| tbl.clear_player(player));
    }
}

pub unsafe fn sync_t3_arms_players(ptrs: *const usize, count: usize) {
    if ptrs.is_null() || count == 0 {
        T3_ARMS.clear();
        return;
    }
    let clamped = count.min(MAX_T3_ARMS_PLAYERS);
    let slice = unsafe { core::slice::from_raw_parts(ptrs, clamped) };
    T3_ARMS.publish(slice.iter().copied().filter(|&p| p >= 0x10000));
}

pub fn clear_t3_arms_players() {
    T3_ARMS.clear();
}

#[inline(always)]
pub fn is_player_t3_arms_eligible(player: usize) -> bool {
    if player < 0x10000 || player == MAIN_PLAYER_PTR.load(Ordering::Relaxed) || is_human_player(player) {
        return false;
    }
    T3_ARMS.read(|slice| slice.contains(&player))
}

// ==================== Persistent Zero-Dependency Rust Worker Thread Pool ====================

struct PoolSignal {
    dispatch_gen: u64,
    snap_buf_idx: usize,
    out_buf_idx: usize,
    bot_count: usize,
    spawned_workers: usize,
    active_workers: usize,
    completed_workers: usize,
    shutdown: bool,
}

struct PersistentPool {
    state: Mutex<PoolSignal>,
    wake_workers: Condvar,
    done_cv: Condvar,
    handles: Mutex<Vec<JoinHandle<()>>>,
}

static POOL: OnceLock<PersistentPool> = OnceLock::new();
static LAST_DISPATCH_QPC: AtomicU64 = AtomicU64::new(0);
static POOL_IN_FLIGHT: AtomicBool = AtomicBool::new(false);
static WORKER_ACTIVE_COUNT: AtomicUsize = AtomicUsize::new(0);

fn ensure_pool_started(desired_workers: usize) -> &'static PersistentPool {
    let n = desired_workers.clamp(1, 6);
    let pool = POOL.get_or_init(|| PersistentPool {
        state: Mutex::new(PoolSignal {
            dispatch_gen: 0,
            snap_buf_idx: 0,
            out_buf_idx: 0,
            bot_count: 0,
            spawned_workers: 0,
            active_workers: 0,
            completed_workers: 0,
            shutdown: false,
        }),
        wake_workers: Condvar::new(),
        done_cv: Condvar::new(),
        handles: Mutex::new(Vec::new()),
    });

    if let Ok(mut handles) = pool.handles.lock() {
        if handles.is_empty() {
            if let Ok(mut st) = pool.state.lock() {
                st.shutdown = false;
                st.completed_workers = 0;
                st.spawned_workers = 0;
                let init_gen = st.dispatch_gen;
                for _ in 0..n {
                    let wid = handles.len();
                    let h = thread::Builder::new()
                        .name(format!("SPTMcBrain-{}", wid))
                        .spawn(move || worker_loop(wid, init_gen));
                    if let Ok(jh) = h {
                        handles.push(jh);
                    }
                }
                let actual = handles.len();
                st.spawned_workers = actual;
                WORKER_ACTIVE_COUNT.store(actual, Ordering::Release);
            }
        }
    }
    pool
}

fn worker_loop(worker_id: usize, init_gen: u64) {
    let Some(pool) = POOL.get() else { return };
    let mut last_gen: u64 = init_gen;

    loop {
        let (dispatch_gen, snap_idx, out_idx, bot_count, active_w) = {
            let Ok(mut st) = pool.state.lock() else { return };
            while !st.shutdown && st.dispatch_gen == last_gen {
                st = match pool.wake_workers.wait(st) {
                    Ok(g) => g,
                    Err(_) => return,
                };
            }
            if st.shutdown {
                return;
            }
            let total_w = st.spawned_workers.max(1);
            (
                st.dispatch_gen,
                st.snap_buf_idx,
                st.out_buf_idx,
                st.bot_count,
                st.active_workers.max(1).min(total_w),
            )
        };

        last_gen = dispatch_gen;

        let t0 = now_qpc();
        if worker_id < active_w && bot_count > 0 {
            let chunk = (bot_count + active_w - 1) / active_w;
            let start = worker_id * chunk;
            let end = (start + chunk).min(bot_count);
            if start < end {
                process_bot_slice(snap_idx, out_idx, start, end);
            }
        }
        let elapsed_us = ((now_qpc() - t0).max(0) / qpc_ticks_per_us().max(1)) as u64;
        if worker_id == 0 {
            STAT_V30_MC_WORK_US.store(elapsed_us, Ordering::Relaxed);
        }

        if let Ok(mut st) = pool.state.lock() {
            st.completed_workers += 1;
            let expected = st.spawned_workers.max(1);
            if st.completed_workers >= expected {
                // Publish completed intent buffer atomically!
                ACTIVE_INTENT_BUF.store(out_idx, Ordering::Release);
                POOL_IN_FLIGHT.store(false, Ordering::Release);
                pool.done_cv.notify_all();
            }
        }
    }
}

pub fn shutdown_pool() {
    if let Some(pool) = POOL.get() {
        if let Ok(mut st) = pool.state.lock() {
            st.shutdown = true;
            pool.wake_workers.notify_all();
            pool.done_cv.notify_all();
        }
        if let Ok(mut handles) = pool.handles.lock() {
            for h in handles.drain(..) {
                let _ = h.join();
            }
        }
        if let Ok(mut st) = pool.state.lock() {
            st.spawned_workers = 0;
            st.completed_workers = 0;
        }
        WORKER_ACTIVE_COUNT.store(0, Ordering::Release);
        POOL_IN_FLIGHT.store(false, Ordering::Release);
    }
}

fn wait_pool_idle() {
    if !POOL_IN_FLIGHT.load(Ordering::Acquire) {
        return;
    }
    if let Some(pool) = POOL.get() {
        if let Ok(mut st) = pool.state.lock() {
            while !st.shutdown
                && st.spawned_workers > 0
                && st.completed_workers < st.spawned_workers
                && POOL_IN_FLIGHT.load(Ordering::Acquire)
            {
                st = match pool.done_cv.wait(st) {
                    Ok(g) => g,
                    Err(_) => {
                        POOL_IN_FLIGHT.store(false, Ordering::Release);
                        return;
                    }
                };
            }
            if st.shutdown || st.spawned_workers == 0 {
                POOL_IN_FLIGHT.store(false, Ordering::Release);
            }
        }
    } else {
        POOL_IN_FLIGHT.store(false, Ordering::Release);
    }
}

// ==================== Pure-Math Multi-Core Worker Kernel ====================

#[inline(always)]
fn compute_kinematic_motion(b: &BotSnap, game_time: f32, override_dt: f32) -> (Vec3, f32, bool) {
    if b.is_alive == 0 || b.in_mounted != 0 || b.freefall_time > 0.08 {
        return (Vec3::ZERO, 0.0, false);
    }

    let dt = if override_dt.is_finite() && override_dt >= 0.0005 && override_dt <= 0.25 {
        override_dt
    } else if b.last_dt.is_finite() && b.last_dt >= 0.0005 && b.last_dt <= 0.25 {
        b.last_dt
    } else {
        0.016
    };

    // Guard against NaN / Inf penetrating `<` comparisons and poisoning MovementContext position!
    if !game_time.is_finite()
        || !b.last_move_time.is_finite()
        || !b.input_x.is_finite()
        || !b.input_y.is_finite()
        || !b.forward.x.is_finite()
        || !b.forward.z.is_finite()
    {
        return (Vec3::ZERO, dt, false);
    }

    // Active move intent from Player._lastMovement (universal across Vanilla BotMover & SAIN!)
    // Deadzone |dir| >= 0.10 (in_sq >= 0.01) filters stationary micro-jitter so idle bots don't dirty PhysX colliders.
    let recent_move = b.last_move_time > 0.001 && (game_time - b.last_move_time) <= 0.22;
    let in_sq = b.input_x * b.input_x + b.input_y * b.input_y;
    if !recent_move || !in_sq.is_finite() || !(in_sq >= 0.01) {
        return (Vec3::ZERO, dt, false);
    }

    // Normalize local input (x = right/strafe, y = forward)
    let in_len = in_sq.sqrt();
    if !in_len.is_finite() || !(in_len >= 0.1) {
        return (Vec3::ZERO, dt, false);
    }
    let mag = in_len.min(1.0);
    let lx = b.input_x / in_len;
    let ly = b.input_y / in_len;

    // Horizontal forward unit vector from MovementContext._playerRealForward
    let fx = b.forward.x;
    let fz = b.forward.z;
    let flen = (fx * fx + fz * fz).sqrt();
    if !flen.is_finite() || !(flen >= 0.001) {
        return (Vec3::ZERO, dt, false);
    }
    let fnx = fx / flen;
    let fnz = fz / flen;
    // Unity left-handed Y-up: right = cross(up(0,1,0), forward(fnx,0,fnz)) = (fnz, 0, -fnx)
    let rnx = fnz;
    let rnz = -fnx;

    let mut wx = rnx * lx + fnx * ly;
    let mut wz = rnz * lx + fnz * ly;
    let wlen = (wx * wx + wz * wz).sqrt();
    if !wlen.is_finite() || !(wlen >= 0.001) {
        return (Vec3::ZERO, dt, false);
    }
    wx /= wlen;
    wz /= wlen;

    // Compute realistic EFT movement speed (respecting sprint, crouch/prone pose, StateSpeedLimit & CharacterMovementSpeed)
    let walk_max = if b.max_speed.is_finite() && b.max_speed > 0.5 && b.max_speed < 10.0 {
        b.max_speed
    } else {
        4.2
    };
    let char_frac = if b.char_speed.is_finite() {
        b.char_speed.clamp(0.15, 1.0)
    } else {
        1.0
    };
    let mut speed = walk_max * char_frac;

    if b.is_prone != 0 {
        speed = speed.min(1.2);
    } else if b.pose_level.is_finite() && b.pose_level < 0.65 {
        // Crouch speed scaling
        let crouch_k = 0.45 + 0.55 * (b.pose_level.clamp(0.0, 1.0) / 0.65);
        speed *= crouch_k;
    } else if b.is_sprint != 0 && ly > 0.5 && b.sprint_speed.is_finite() && b.sprint_speed > speed {
        speed = b.sprint_speed.min(7.5);
    }

    if b.state_speed_limit.is_finite() && b.state_speed_limit > 0.2 && b.state_speed_limit < speed {
        speed = b.state_speed_limit;
    }

    // Clamp to conservative safety bound so SimpleCharacterController never clips/teleports
    speed = (speed * mag).clamp(0.1, 7.5);

    // Project onto terrain slope normal if grounded and normal is valid
    let mut vx = wx * speed;
    let mut vy = 0.0f32;
    let mut vz = wz * speed;

    if b.is_grounded != 0 {
        let nx = b.surface_normal.x;
        let ny = b.surface_normal.y;
        let nz = b.surface_normal.z;
        let nlen2 = nx * nx + ny * ny + nz * nz;
        if ny > 0.5 && nlen2 > 0.5 && nlen2 < 1.5 {
            let dot = vx * nx + vz * nz;
            vx -= nx * dot;
            vy -= ny * dot;
            vz -= nz * dot;
        }
        // Mild downward stick force matching EFT grounded locomotion
        if vy > -0.02 {
            vy -= 0.02;
        }
    } else {
        vy = -9.81 * dt;
    }

    let motion = Vec3 {
        x: vx * dt,
        y: vy * dt,
        z: vz * dt,
    };
    if !motion.x.is_finite() || !motion.y.is_finite() || !motion.z.is_finite() {
        return (Vec3::ZERO, 0.0, false);
    }
    (motion, dt, true)
}

fn process_bot_slice(snap_idx: usize, out_idx: usize, start: usize, end: usize) {
    // SAFETY: `snap_idx` is immutable for the duration of the pool dispatch;
    // each worker writes only its disjoint `[start..end)` indices of `out_ptr` without forming aliasing `&mut`.
    let snap = unsafe { SNAP_BUFS.get(snap_idx) };
    let out_ptr = INTENT_BUFS.as_mut_ptr(out_idx);
    let ent_count = snap.entity_count;
    let cover_guard = COVER_INDEX.read().ok();
    let (covers, cover_grid): (&[StaticCoverPoint], &[CoverCellBucket]) = match cover_guard.as_ref() {
        Some(idx) => (&idx.covers[..], &idx.grid[..]),
        None => (&[], &[]),
    };
    let mut covers_scored_local = 0u64;

    // Immutable hearing snapshot pre-filtered on Main Thread (zero data race, zero redundant scan!)
    let sound_n = snap.active_sound_count.min(MAX_ACTIVE_SOUNDS);
    let active_sounds = &snap.active_sounds[..sound_n];

    for i in start..end {
        let b = &snap.bots[i];
        let mut intent = BotIntentSlot::EMPTY;
        intent.player_ptr = b.player_ptr;
        intent.bot_ptr = b.bot_ptr;
        intent.frame_id = snap.frame_id;
        intent.epoch = snap.epoch;

        let mut topk = BotCoverTopK::EMPTY;
        topk.player_ptr = b.player_ptr;
        topk.frame_id = snap.frame_id;

        if b.player_ptr < 0x10000 || b.is_alive == 0 {
            unsafe {
                (*out_ptr).slots.as_mut_ptr().add(i).write(intent);
                (*out_ptr).cover_topk.as_mut_ptr().add(i).write(topk);
            }
            continue;
        }

        // 1. Always compute analytic kinematic motion vector (zero-cost pure math, ready for V3-KIN!)
        let (kin_m, kin_dt, kin_ok) = compute_kinematic_motion(b, snap.game_time, snap.dt);
        if kin_ok {
            intent.kin_motion = kin_m;
            intent.kin_dt = kin_dt;
            intent.valid_mask |= INTENT_BIT_KINEMATIC;
        }

        // 2. Pairwise spatial distance & local avoidance vector across all 64 entities
        let mut min_human_d2 = f32::MAX;
        let mut avoid_x = 0.0f32;
        for e_idx in 0..ent_count {
            let e = &snap.entities[e_idx];
            if e.player_ptr == b.player_ptr || e.is_alive == 0 {
                continue;
            }
            let dx = b.pos.x - e.pos.x;
            let dy = b.pos.y - e.pos.y;
            let dz = b.pos.z - e.pos.z;
            let d2 = dx * dx + dy * dy + dz * dz;
            if e.is_ai == 0 && d2 < min_human_d2 {
                min_human_d2 = d2;
            }
            // Local bot-to-bot personal space repulsion (< 1.8m)
            if d2 > 0.001 && d2 < 3.24 && dy.abs() < 2.0 {
                let inv_d = 1.0 / d2.sqrt();
                avoid_x += dx * inv_d * (1.8 - d2.sqrt());
            }
        }
        if min_human_d2 < f32::MAX {
            intent.nearest_enemy_dist = min_human_d2.sqrt();
            intent.valid_mask |= INTENT_BIT_THREAT;
        }
        if avoid_x.abs() > 0.01 {
            intent.avoid_x = avoid_x.clamp(-2.0, 2.0);
            intent.valid_mask |= INTENT_BIT_AVOID;
        }

        // 3. Hearing event ring attenuation evaluation
        for s_idx in 0..sound_n {
            let ev = &active_sounds[s_idx];
            if ev.source_player_ptr == b.player_ptr {
                continue;
            }
            let d2 = b.pos.dist_sq(ev.pos);
            let max_r = (ev.power * 35.0).clamp(10.0, 180.0);
            if d2 <= max_r * max_r {
                intent.valid_mask |= INTENT_BIT_HEARING;
                break;
            }
        }

        // 4. Two-stage Static Cover Top-4 Scoring via 40m 2D CSR Spatial Grid (ONLY for FarMultiCore brain_tier == 1!)
        // Boss (brain_tier == 2), SAIN (brain_tier == 3), and NearMain (brain_tier == 0) never enter cover worker scoring.
        if b.brain_tier == 1 && !covers.is_empty() && !cover_grid.is_empty() {
            let threat_pos = if b.has_goal_enemy != 0 {
                b.goal_enemy_pos
            } else if ent_count > 0 && snap.entities[0].is_ai == 0 {
                snap.entities[0].pos
            } else {
                Vec3 {
                    x: b.pos.x + b.forward.x * 30.0,
                    y: b.pos.y,
                    z: b.pos.z + b.forward.z * 30.0,
                }
            };

            let (best_ids, best_scores) = score_top4_covers_spatial(covers, cover_grid, b.pos, threat_pos);

            if best_ids[0] >= 0 {
                intent.best_cover_id = best_ids[0];
                intent.best_cover_score = best_scores[0];
                intent.valid_mask |= INTENT_BIT_COVER;
                topk.cover_ids = best_ids;
                topk.scores = best_scores;
                covers_scored_local += 1;
            }
        }

        unsafe {
            (*out_ptr).slots.as_mut_ptr().add(i).write(intent);
            (*out_ptr).cover_topk.as_mut_ptr().add(i).write(topk);
        }
    }

    if covers_scored_local > 0 {
        STAT_V30_MC_COVER_SCORED.fetch_add(covers_scored_local, Ordering::Relaxed);
    }
}

// ==================== Native Zero-Bridge Snapshot Packer (3-16us!) ====================

unsafe fn pack_single_bot_native(inp: &McBotInput) -> BotSnap {
    let mut b = BotSnap::EMPTY;
    b.player_ptr = inp.player_ptr;
    b.bot_ptr = inp.bot_ptr;
    b.body_tier = inp.body_tier;
    b.brain_tier = inp.brain_tier;
    b.is_alive = inp.is_alive;
    b.is_combat = inp.is_combat;

    if inp.player_ptr < 0x10000 {
        return b;
    }

    // Kernel-SEH safe read of UnityEngine.Object.m_CachedPtr (+0x10): never faults even if freed/unmapped!
    match crate::win32::safe_read_val::<usize>(inp.player_ptr.wrapping_add(0x10)) {
        Some(cached) if cached >= 0x10000 => {}
        _ => {
            b.is_alive = 0;
            return b;
        }
    }

    unsafe {
        let p = inp.player_ptr as *const u8;
        b.input_x = *(p.add(PLAYER_OFF_INPUT_DIR) as *const f32);
        b.input_y = *(p.add(PLAYER_OFF_INPUT_DIR + 4) as *const f32);
        b.last_move_time = *(p.add(PLAYER_OFF_LAST_MOVE) as *const f32);

        let mc_ptr = *(p.add(PLAYER_OFF_MC) as *const usize);
        b.mc_ptr = mc_ptr;
        if mc_ptr >= 0x10000
            && crate::win32::safe_read_val::<usize>(mc_ptr.wrapping_add(MC_OFF_PLAYER))
                == Some(inp.player_ptr)
        {
            let mc = mc_ptr as *const u8;
            b.pos = *(mc.add(MC_OFF_PREV_POS) as *const Vec3);
            b.forward = *(mc.add(MC_OFF_REAL_FORWARD) as *const Vec3);
            b.surface_normal = *(mc.add(MC_OFF_SURFACE_NORMAL) as *const Vec3);
            b.char_speed = *(mc.add(MC_OFF_CHAR_SPEED) as *const f32);
            b.max_speed = *(mc.add(MC_OFF_MAX_SPEED) as *const f32);
            b.sprint_speed = *(mc.add(MC_OFF_SPRINT_SPEED) as *const f32);
            b.state_speed_limit = *(mc.add(MC_OFF_STATE_SPEED_LIM) as *const f32);
            b.pose_level = *(mc.add(MC_OFF_POSE_LEVEL) as *const f32);
            b.last_dt = *(mc.add(MC_OFF_LAST_DT) as *const f32);
            b.freefall_time = *(mc.add(MC_OFF_FREEFALL_TIME) as *const f32);
            b.is_sprint = *mc.add(MC_OFF_IS_SPRINT_BTN);
            b.is_prone = *mc.add(MC_OFF_IS_PRONE);
            b.is_grounded = *mc.add(MC_OFF_IS_GROUNDED);
            b.in_mounted = *mc.add(MC_OFF_IN_MOUNTED);
            // Fallback to MovementContext._movementDirection if Player.InputDirection is zero
            if b.input_x * b.input_x + b.input_y * b.input_y < 0.0001 {
                b.input_x = *(mc.add(MC_OFF_MOVE_DIR) as *const f32);
                b.input_y = *(mc.add(MC_OFF_MOVE_DIR + 4) as *const f32);
            }
        }

        if inp.bot_ptr >= 0x10000
            && matches!(
                crate::win32::safe_read_val::<usize>(inp.bot_ptr.wrapping_add(0x10)),
                Some(cached) if cached >= 0x10000
            )
        {
            let bot = inp.bot_ptr as *const u8;
            let mem_ptr = *(bot.add(BOT_OFF_MEMORY) as *const usize);
            if mem_ptr >= 0x10000 {
                let mem = mem_ptr as *const u8;
                b.is_in_cover = *mem.add(MEM_OFF_IS_IN_COVER);
                b.under_fire_end = *(mem.add(MEM_OFF_UNDER_FIRE_END) as *const f32);
                let enemy_ptr = *(mem.add(MEM_OFF_GOAL_ENEMY) as *const usize);
                if enemy_ptr >= 0x10000 {
                    let en = enemy_ptr as *const u8;
                    b.has_goal_enemy = 1;
                    b.goal_enemy_visible = *en.add(ENEMY_OFF_IS_VISIBLE);
                    b.goal_enemy_pos = *(en.add(ENEMY_OFF_LAST_POS) as *const Vec3);
                }
            }
            let shoot_ptr = *(bot.add(BOT_OFF_SHOOT_DATA) as *const usize);
            if shoot_ptr >= 0x10000 {
                b.is_shooting = *((shoot_ptr + SHOOT_OFF_SHOOTING) as *const u8);
            }
        }
    }
    b
}

pub unsafe fn dispatch_frame(
    bots: *const McBotInput,
    bot_count: usize,
    human_ptrs: *const usize,
    human_count: usize,
    game_time: f32,
    dt: f32,
) {
    CURRENT_GAME_TIME_BITS.store(game_time.to_bits(), Ordering::Relaxed);
    CURRENT_FRAME_DT_BITS.store(dt.to_bits(), Ordering::Relaxed);

    if !ENABLE_V30_MC_BRAIN_POOL.load(Ordering::Relaxed) || !IN_RAID.load(Ordering::Relaxed) {
        return;
    }

    // Batched cadence guard (avoid waking workers faster than V30_BRAIN_STEP_INTERVAL_MS when no urgent change)
    let min_interval_us = (V30_BRAIN_STEP_INTERVAL_MS.load(Ordering::Relaxed) as u64) * 1000;
    let now = now_qpc() as u64;
    let prev = LAST_DISPATCH_QPC.load(Ordering::Relaxed);
    let ticks_us = qpc_ticks_per_us().max(1) as u64;
    if prev != 0 && min_interval_us > 0 && now.saturating_sub(prev) < min_interval_us * ticks_us {
        return;
    }
    if POOL_IN_FLIGHT.load(Ordering::Acquire) {
        return;
    }
    LAST_DISPATCH_QPC.store(now, Ordering::Relaxed);

    let t_pack0 = now_qpc();
    let next_snap = ACTIVE_SNAP_BUF.load(Ordering::Acquire) ^ 1;
    let next_out = ACTIVE_INTENT_BUF.load(Ordering::Acquire) ^ 1;
    let frame = FRAME_INDEX.load(Ordering::Relaxed);
    let epoch = CURRENT_EPOCH.load(Ordering::Acquire) as u32;

    let clamped_bots = bot_count.min(MAX_MC_BOTS);
    let clamped_humans = human_count.min(16);

    let packed_bots = unsafe {
        let sb = SNAP_BUFS.get_mut(next_snap);
        sb.frame_id = frame;
        sb.epoch = epoch;
        sb.game_time = game_time;
        sb.dt = dt;
        sb.active_sound_count =
            HEARING_WINDOW.with_mut(|hw| hw.ingest_and_snapshot(game_time, &mut sb.active_sounds));

        let mut ec = 0usize;
        // Pack humans first (slot 0 = MainPlayer when present)
        if !human_ptrs.is_null() {
            for h in 0..clamped_humans {
                let hp = *human_ptrs.add(h);
                if hp < 0x10000 || ec >= MAX_MC_ENTITIES {
                    continue;
                }
                let mc_ptr = *((hp + PLAYER_OFF_MC) as *const usize);
                if mc_ptr < 0x10000 {
                    continue;
                }
                let mut es = EntitySnap::EMPTY;
                es.player_ptr = hp;
                es.is_ai = 0;
                es.is_alive = 1;
                es.pos = *((mc_ptr + MC_OFF_PREV_POS) as *const Vec3);
                es.forward = *((mc_ptr + MC_OFF_REAL_FORWARD) as *const Vec3);
                sb.entities[ec] = es;
                ec += 1;
            }
        }

        let mut bc = 0usize;
        if !bots.is_null() {
            for i in 0..clamped_bots {
                let inp = *bots.add(i);
                if inp.player_ptr < 0x10000 {
                    continue;
                }
                let bsnap = pack_single_bot_native(&inp);
                if bsnap.mc_ptr < 0x10000 {
                    continue;
                }
                if ec < MAX_MC_ENTITIES {
                    sb.entities[ec] = EntitySnap {
                        player_ptr: bsnap.player_ptr,
                        pos: bsnap.pos,
                        forward: bsnap.forward,
                        is_ai: 1,
                        is_alive: bsnap.is_alive,
                    };
                    ec += 1;
                }
                sb.bots[bc] = bsnap;
                bc += 1;
            }
        }

        sb.entity_count = ec;
        sb.bot_count = bc;

        let ob = INTENT_BUFS.get_mut(next_out);
        ob.frame_id = frame;
        ob.epoch = epoch;
        ob.count = bc;
        bc
    };

    ACTIVE_SNAP_BUF.store(next_snap, Ordering::Release);
    let pack_us = ((now_qpc() - t_pack0).max(0) / qpc_ticks_per_us().max(1)) as u64;
    STAT_V30_MC_PACK_US.store(pack_us, Ordering::Relaxed);

    if packed_bots == 0 {
        return;
    }

    let desired_w = (V30_BRAIN_WORKER_TARGET.load(Ordering::Relaxed) as usize).clamp(1, 6);
    let pool = ensure_pool_started(desired_w);
    let total_w = WORKER_ACTIVE_COUNT.load(Ordering::Acquire);
    if total_w == 0 {
        // Fallback inline if OS thread spawn failed
        process_bot_slice(next_snap, next_out, 0, packed_bots);
        ACTIVE_INTENT_BUF.store(next_out, Ordering::Release);
        STAT_V30_MC_DISPATCHES.fetch_add(1, Ordering::Relaxed);
        return;
    }

    POOL_IN_FLIGHT.store(true, Ordering::Release);
    if let Ok(mut st) = pool.state.lock() {
        st.snap_buf_idx = next_snap;
        st.out_buf_idx = next_out;
        st.bot_count = packed_bots;
        st.active_workers = total_w.min(packed_bots);
        st.completed_workers = 0;
        st.dispatch_gen = st.dispatch_gen.wrapping_add(1);
        pool.wake_workers.notify_all();
    }
    STAT_V30_MC_DISPATCHES.fetch_add(1, Ordering::Relaxed);
}

pub unsafe fn upload_static_covers(covers: *const StaticCoverPoint, count: usize) {
    wait_pool_idle();
    let clamped = count.min(MAX_STATIC_COVERS);
    if let Ok(mut idx) = COVER_INDEX.write() {
        if !covers.is_null() && clamped > 0 {
            let slice = unsafe { core::slice::from_raw_parts(covers, clamped) };
            idx.rebuild_from(slice);
        } else {
            idx.clear();
        }
    }
}

pub fn push_hearing_event(ev: HearingEvent) {
    let _ = HEARING_QUEUE.try_push(ev);
}

/// Reads TTL-verified latest intents produced by the persistent multi-core worker pool.
pub unsafe fn read_latest_intents(out: *mut BotIntentSlot, max_count: usize, max_age_frames: u64) -> usize {
    if out.is_null() || max_count == 0 {
        return 0;
    }
    let idx = ACTIVE_INTENT_BUF.load(Ordering::Acquire);
    let cur_frame = FRAME_INDEX.load(Ordering::Relaxed);
    let cur_epoch = CURRENT_EPOCH.load(Ordering::Acquire) as u32;

    unsafe {
        let ib = INTENT_BUFS.get(idx);
        if ib.count == 0 || ib.epoch != cur_epoch {
            return 0;
        }
        if cur_frame > ib.frame_id && (cur_frame - ib.frame_id) > max_age_frames {
            STAT_V30_MC_INTENTS_EXPIRED.fetch_add(ib.count as u64, Ordering::Relaxed);
            return 0;
        }
        let n = ib.count.min(max_count);
        core::ptr::copy_nonoverlapping(ib.slots.as_ptr(), out, n);
        STAT_V30_MC_INTENTS_VALID.fetch_add(n as u64, Ordering::Relaxed);
        n
    }
}

pub unsafe fn read_latest_cover_topk(out: *mut BotCoverTopK, max_count: usize, max_age_frames: u64) -> usize {
    if out.is_null() || max_count == 0 {
        return 0;
    }
    let idx = ACTIVE_INTENT_BUF.load(Ordering::Acquire);
    let cur_frame = FRAME_INDEX.load(Ordering::Relaxed);
    let cur_epoch = CURRENT_EPOCH.load(Ordering::Acquire) as u32;

    unsafe {
        let ib = INTENT_BUFS.get(idx);
        if ib.count == 0 || ib.epoch != cur_epoch {
            return 0;
        }
        if cur_frame > ib.frame_id && (cur_frame - ib.frame_id) > max_age_frames {
            return 0;
        }
        let n = ib.count.min(max_count);
        core::ptr::copy_nonoverlapping(ib.cover_topk.as_ptr(), out, n);
        n
    }
}

// ==================== Bit 39: V3-KIN Decoupled Kinematic Locomotion Proxy ====================
// Called directly from `unity_hooks::detour_update_avatars` on Main Thread at the exact moment
// a bot's BodyAnimator is skipped (`should_run == 0 && is_body != 0`):
//   - `body_kind == 1` (T2 visible): executes every skipped frame (stride=1) for smooth visible motion;
//   - `body_kind == 2` (T3 offscreen): staggered every `V30_T3_KIN_STRIDE` frames (default 3) with exact
//     accumulated `dt` (clamped <= 0.065s), preserving 100% real speed while cutting T3 SimpleCC.Move +
//     PhysX SyncTransforms collider dirtying by ~66%!

#[inline]
pub unsafe fn apply_kinematic_for_skipped_player(player_ptr: usize, body_kind: u8) {
    if !ENABLE_V30_KINEMATIC_PROXY.load(Ordering::Relaxed)
        || !IN_RAID.load(Ordering::Relaxed)
        || player_ptr < 0x10000
    {
        return;
    }

    // Kernel-SEH safe read of Player m_CachedPtr (+0x10) before touching any Player/MC fields
    match crate::win32::safe_read_val::<usize>(player_ptr.wrapping_add(0x10)) {
        Some(cached) if cached >= 0x10000 => {}
        _ => return,
    }

    unsafe {
        if !is_ai_player(player_ptr) {
            return;
        }
        let p = player_ptr as *const u8;
        let mc_ptr = match crate::win32::safe_read_val::<usize>(player_ptr.wrapping_add(PLAYER_OFF_MC)) {
            Some(v) if v >= 0x10000 => v,
            _ => return,
        };
        // Defense-in-depth pointer validity check: MovementContext._player (+0x40) must point back to player_ptr!
        if crate::win32::safe_read_val::<usize>(mc_ptr.wrapping_add(MC_OFF_PLAYER)) != Some(player_ptr) {
            return;
        }
        let mc = mc_ptr as *mut u8;
        // If vanilla already scheduled motion (+0x360 != 0), never overwrite!
        if *mc.add(MC_OFF_SCHED_APPLY) != 0 {
            return;
        }

        let frame = FRAME_INDEX.load(Ordering::Relaxed);
        let game_time = f32::from_bits(CURRENT_GAME_TIME_BITS.load(Ordering::Relaxed));
        let fallback_dt = f32::from_bits(CURRENT_FRAME_DT_BITS.load(Ordering::Relaxed));
        let raw_last_dt = *(mc.add(MC_OFF_LAST_DT) as *const f32);
        let frame_dt = if raw_last_dt.is_finite() && raw_last_dt >= 0.0005 {
            raw_last_dt.min(0.10)
        } else if fallback_dt.is_finite() && fallback_dt >= 0.0005 {
            fallback_dt.min(0.10)
        } else {
            0.016
        };

        let mut input_x = *(p.add(PLAYER_OFF_INPUT_DIR) as *const f32);
        let mut input_y = *(p.add(PLAYER_OFF_INPUT_DIR + 4) as *const f32);
        if !input_x.is_finite() || !input_y.is_finite() {
            input_x = 0.0;
            input_y = 0.0;
        }
        let last_move_time = *(p.add(PLAYER_OFF_LAST_MOVE) as *const f32);
        if input_x * input_x + input_y * input_y < 0.0001 {
            let mx = *(mc.add(MC_OFF_MOVE_DIR) as *const f32);
            let my = *(mc.add(MC_OFF_MOVE_DIR + 4) as *const f32);
            if mx.is_finite() && my.is_finite() {
                input_x = mx;
                input_y = my;
            }
        }

        let recent_move =
            game_time.is_finite() && last_move_time.is_finite() && last_move_time > 0.001 && (game_time - last_move_time) <= 0.22;
        let in_sq = input_x * input_x + input_y * input_y;
        let stride = (V30_T3_KIN_STRIDE.load(Ordering::Relaxed) as u64).clamp(1, 6);
        let max_accum_dt = (0.05 * (stride as f32)).clamp(0.065, 0.25);

        let step_dt_opt = KIN_ACCUM.with_mut(|tbl| {
            let slot = tbl.find_or_alloc(player_ptr, frame);
            let acc = &mut tbl.entries[slot];
            // Unity invokes Animator::UpdateAvatars twice per frame for the same animator:
            // deduplicate per (player_ptr, frame) so deferred frames never double-count dt or idle stats!
            if acc.last_frame == frame {
                return None;
            }
            if !recent_move || !in_sq.is_finite() || !(in_sq >= 0.01) {
                acc.accum_dt = 0.0;
                acc.last_frame = frame;
                STAT_V30_KIN_SKIPPED_IDLE.fetch_add(1, Ordering::Relaxed);
                return None;
            }
            // T3 offscreen staggered dt-accumulation (default stride = 3 -> ~66% fewer DirectApplyMotion & SyncTransforms!)
            // Accumulator ceiling scales with stride (<= 0.25s) so low-FPS (<46fps) & higher strides retain 100% real speed.
            let fresh_prev =
                acc.last_frame != KIN_NO_FRAME && frame <= acc.last_frame.saturating_add(stride + 1);
            let mut step_dt = frame_dt;
            if body_kind == 2 {
                if stride > 1 {
                    let phase = frame.wrapping_add((player_ptr >> 6) as u64) % stride;
                    if phase != 0 {
                        let prev_accum = if fresh_prev { acc.accum_dt } else { 0.0 };
                        acc.accum_dt = (prev_accum + frame_dt).min(max_accum_dt);
                        acc.last_frame = frame;
                        STAT_V30_KIN_DEFERRED.fetch_add(1, Ordering::Relaxed);
                        return None;
                    }
                    if fresh_prev {
                        step_dt = (acc.accum_dt + frame_dt).min(max_accum_dt);
                    }
                    acc.accum_dt = 0.0;
                    acc.last_frame = frame;
                } else {
                    acc.accum_dt = 0.0;
                    acc.last_frame = frame;
                }
            } else {
                // Bot promoted from T3 -> T2: flush pending accumulated dt only when fresh!
                if acc.accum_dt > 0.0 && fresh_prev {
                    step_dt = (acc.accum_dt + frame_dt).min(max_accum_dt);
                }
                acc.accum_dt = 0.0;
                acc.last_frame = frame;
            }
            Some(step_dt)
        });
        let Some(step_dt) = step_dt_opt else {
            return;
        };

        let mut b = BotSnap::EMPTY;
        b.player_ptr = player_ptr;
        b.mc_ptr = mc_ptr;
        b.is_alive = 1;
        b.input_x = input_x;
        b.input_y = input_y;
        b.last_move_time = last_move_time;
        b.forward = *(mc.add(MC_OFF_REAL_FORWARD) as *const Vec3);
        b.surface_normal = *(mc.add(MC_OFF_SURFACE_NORMAL) as *const Vec3);
        b.char_speed = *(mc.add(MC_OFF_CHAR_SPEED) as *const f32);
        b.max_speed = *(mc.add(MC_OFF_MAX_SPEED) as *const f32);
        b.sprint_speed = *(mc.add(MC_OFF_SPRINT_SPEED) as *const f32);
        b.state_speed_limit = *(mc.add(MC_OFF_STATE_SPEED_LIM) as *const f32);
        b.pose_level = *(mc.add(MC_OFF_POSE_LEVEL) as *const f32);
        b.last_dt = step_dt;
        b.freefall_time = *(mc.add(MC_OFF_FREEFALL_TIME) as *const f32);
        b.is_sprint = *mc.add(MC_OFF_IS_SPRINT_BTN);
        b.is_prone = *mc.add(MC_OFF_IS_PRONE);
        b.is_grounded = *mc.add(MC_OFF_IS_GROUNDED);
        b.in_mounted = *mc.add(MC_OFF_IN_MOUNTED);

        let (motion, dt, ok) = compute_kinematic_motion(&b, game_time, step_dt);
        if ok {
            *(mc.add(MC_OFF_SCHED_MOTION) as *mut Vec3) = motion;
            *(mc.add(MC_OFF_SCHED_DT) as *mut f32) = dt;
            *mc.add(MC_OFF_SCHED_APPLY) = 1;
            STAT_V30_KIN_STEPS.fetch_add(1, Ordering::Relaxed);
        } else {
            STAT_V30_KIN_SKIPPED_IDLE.fetch_add(1, Ordering::Relaxed);
        }
    }
}

// ==================== Lifecycle ====================

pub unsafe fn install_all(_ga_base: usize, _slab: &RelaySlab, u1_installed: bool) -> u64 {
    // Bit 39 (V3-KIN via M4-U1 detour_update_avatars direct injection) requires M4-U1 installed!
    // Bit 41 (V3-MCBRAIN persistent pool) is pure Rust.
    let mut mask = 1u64 << 41;
    if u1_installed {
        mask |= 1u64 << 39;
    }
    mask
}

pub unsafe fn uninstall_all() {
    ENABLE_V30_KINEMATIC_PROXY.store(false, Ordering::SeqCst);
    ENABLE_V30_MC_BRAIN_POOL.store(false, Ordering::SeqCst);
    shutdown_pool();
}

pub fn reset_raid_state() {
    CURRENT_EPOCH.fetch_add(1, Ordering::AcqRel);
    wait_pool_idle();
    POOL_IN_FLIGHT.store(false, Ordering::Release);
    LAST_DISPATCH_QPC.store(0, Ordering::Relaxed);
    clear_t3_arms_players();
    HEARING_QUEUE.clear();
    if let Ok(mut idx) = COVER_INDEX.write() {
        idx.clear();
    }
    unsafe {
        KIN_ACCUM.with_mut(|tbl| tbl.reset());
        HEARING_WINDOW.with_mut(|hw| hw.clear());
        INTENT_BUFS.get_mut(0).count = 0;
        INTENT_BUFS.get_mut(1).count = 0;
        SNAP_BUFS.get_mut(0).bot_count = 0;
        SNAP_BUFS.get_mut(0).active_sound_count = 0;
        SNAP_BUFS.get_mut(1).bot_count = 0;
        SNAP_BUFS.get_mut(1).active_sound_count = 0;
    }
}

pub fn set_frame_time(game_time: f32, dt: f32) {
    CURRENT_GAME_TIME_BITS.store(game_time.to_bits(), Ordering::Relaxed);
    CURRENT_FRAME_DT_BITS.store(dt.to_bits(), Ordering::Relaxed);
}

// ==================== Unit Tests ====================

#[cfg(test)]
mod tests {
    use super::*;

    static TEST_GLOBAL_LOCK: Mutex<()> = Mutex::new(());

    #[test]
    fn test_kinematic_motion_forward_slope_and_idle() {
        let mut b = BotSnap::EMPTY;
        b.is_alive = 1;
        b.input_x = 0.0;
        b.input_y = 1.0; // forward
        b.last_move_time = 10.0;
        b.forward = Vec3 { x: 0.0, y: 0.0, z: 1.0 };
        b.surface_normal = Vec3 { x: 0.0, y: 1.0, z: 0.0 };
        b.char_speed = 1.0;
        b.max_speed = 4.0;
        b.state_speed_limit = 4.0;
        b.pose_level = 1.0;
        b.last_dt = 0.02;
        b.is_grounded = 1;

        let (m, dt, ok) = compute_kinematic_motion(&b, 10.05, 0.02);
        assert!(ok);
        assert!((dt - 0.02).abs() < 1e-6);
        assert!((m.z - 0.08).abs() < 1e-4); // 4.0 m/s * 0.02s = 0.08m
        assert!(m.x.abs() < 1e-4);

        // Stale _lastMovement (> 0.22s ago) -> idle, must NOT emit motion!
        let (_, _, ok_idle) = compute_kinematic_motion(&b, 10.50, 0.02);
        assert!(!ok_idle);

        // Strafe right (input_x = 1, forward = +Z -> right = +X in Unity left-handed coords)
        b.input_x = 1.0;
        b.input_y = 0.0;
        let (mr, _, ok_r) = compute_kinematic_motion(&b, 10.05, 0.02);
        assert!(ok_r);
        assert!((mr.x - 0.08).abs() < 1e-4);
        assert!(mr.z.abs() < 1e-4);

        // Deadzone (< 0.10) -> ignored
        b.input_x = 0.05;
        b.input_y = 0.0;
        let (_, _, ok_dead) = compute_kinematic_motion(&b, 10.05, 0.02);
        assert!(!ok_dead);

        // Accumulated 3-frame dt at 20 FPS (0.15s) -> exact 3x distance (0.60m), not capped at 0.065/0.10!
        b.input_x = 0.0;
        b.input_y = 1.0;
        let (m3, dt3, ok3) = compute_kinematic_motion(&b, 10.05, 0.15);
        assert!(ok3);
        assert!((dt3 - 0.15).abs() < 1e-6);
        assert!((m3.z - 0.60).abs() < 1e-4);

        // C3 regression: NaN / Inf inputs or forward vectors must NEVER produce ok=true!
        let mut b_nan = b;
        b_nan.input_x = f32::NAN;
        let (mn1, _, ok_n1) = compute_kinematic_motion(&b_nan, 10.05, 0.02);
        assert!(!ok_n1 && mn1.x.is_finite() && mn1.z.is_finite());

        let mut b_inf = b;
        b_inf.input_y = f32::INFINITY;
        let (_, _, ok_inf) = compute_kinematic_motion(&b_inf, 10.05, 0.02);
        assert!(!ok_inf);

        let mut b_fwd_nan = b;
        b_fwd_nan.forward.z = f32::NAN;
        let (_, _, ok_fn) = compute_kinematic_motion(&b_fwd_nan, 10.05, 0.02);
        assert!(!ok_fn);
    }

    #[test]
    fn test_kin_accum_collision_dedup_lowfps_and_backptr() {
        let _guard = TEST_GLOBAL_LOCK.lock().unwrap();
        reset_raid_state();

        // 1. Open-addressing collision + tombstone chain preservation (B1)
        let p1: usize = 0x2000_0040;
        let p2: usize = p1 + 0x10_0000; // Identical initial hash bucket ((p>>4)^(p>>12)) & 255!
        assert_eq!(
            ((p1 >> 4) ^ (p1 >> 12)) & (KIN_ACCUM_SLOTS - 1),
            ((p2 >> 4) ^ (p2 >> 12)) & (KIN_ACCUM_SLOTS - 1)
        );
        unsafe {
            let (s1, s2) = KIN_ACCUM.with_mut(|tbl| {
                (tbl.find_or_alloc(p1, 10), tbl.find_or_alloc(p2, 10))
            });
            assert_ne!(s1, s2);
            clear_player_t3_arms_and_kin(p1);
            KIN_ACCUM.with_ref(|tbl| {
                assert_eq!(tbl.find_existing(p1), None);
                assert_eq!(tbl.find_existing(p2), Some(s2));
            });
        }

        // 2. End-to-end S3 double-call dedup + B2 30FPS full speed + C1 back-pointer + stale T3->T2 flush guard
        reset_raid_state();
        let mut fake_player = vec![0u8; 0xE00];
        let mut fake_mc = vec![0u8; 0x500];
        let p_ptr = fake_player.as_mut_ptr() as usize;
        let mc_ptr = fake_mc.as_mut_ptr() as usize;

        unsafe {
            *(fake_player.as_mut_ptr().add(0x10) as *mut usize) = 0x0000_0200_0000_1000; // live m_CachedPtr
            *(fake_player.as_mut_ptr().add(PLAYER_OFF_MC) as *mut usize) = mc_ptr;
            *(fake_player.as_mut_ptr().add(crate::bsg_common::PLAYER_OFF_AI_DATA) as *mut usize) = 0x100000;
            *fake_player.as_mut_ptr().add(crate::bsg_common::PLAYER_OFF_IS_YOUR_PLAYER) = 0;
            *(fake_player.as_mut_ptr().add(PLAYER_OFF_INPUT_DIR) as *mut f32) = 0.0;
            *(fake_player.as_mut_ptr().add(PLAYER_OFF_INPUT_DIR + 4) as *mut f32) = 1.0;
            *(fake_player.as_mut_ptr().add(PLAYER_OFF_LAST_MOVE) as *mut f32) = 10.0;

            *(fake_mc.as_mut_ptr().add(MC_OFF_PLAYER) as *mut usize) = p_ptr;
            *(fake_mc.as_mut_ptr().add(MC_OFF_REAL_FORWARD) as *mut Vec3) = Vec3 { x: 0.0, y: 0.0, z: 1.0 };
            *(fake_mc.as_mut_ptr().add(MC_OFF_SURFACE_NORMAL) as *mut Vec3) = Vec3 { x: 0.0, y: 1.0, z: 0.0 };
            *(fake_mc.as_mut_ptr().add(MC_OFF_CHAR_SPEED) as *mut f32) = 1.0;
            *(fake_mc.as_mut_ptr().add(MC_OFF_MAX_SPEED) as *mut f32) = 4.0;
            *(fake_mc.as_mut_ptr().add(MC_OFF_STATE_SPEED_LIM) as *mut f32) = 4.0;
            *(fake_mc.as_mut_ptr().add(MC_OFF_POSE_LEVEL) as *mut f32) = 1.0;
            *(fake_mc.as_mut_ptr().add(MC_OFF_LAST_DT) as *mut f32) = 0.033; // 30 FPS
            *fake_mc.as_mut_ptr().add(MC_OFF_IS_GROUNDED) = 1;
        }

        IN_RAID.store(true, Ordering::SeqCst);
        ENABLE_V30_KINEMATIC_PROXY.store(true, Ordering::SeqCst);
        V30_T3_KIN_STRIDE.store(3, Ordering::SeqCst);
        set_frame_time(10.05, 0.033);

        // Pick first frame so phase starts at 1 -> deferred on f0, f1, steps on f2!
        let base_phase = (p_ptr >> 6) as u64;
        let f0 = 100 + ((3 - ((100 + base_phase) % 3)) % 3) + 1;

        let mut total_steps = 0;
        let mut applied_dt = 0.0f32;
        let mut applied_z = 0.0f32;
        for df in 0..3u64 {
            FRAME_INDEX.store(f0 + df, Ordering::SeqCst);
            unsafe {
                *fake_mc.as_mut_ptr().add(MC_OFF_SCHED_APPLY) = 0;
                // Simulate Unity calling Animator::UpdateAvatars TWICE per frame!
                apply_kinematic_for_skipped_player(p_ptr, 2);
                apply_kinematic_for_skipped_player(p_ptr, 2);
                if *fake_mc.as_ptr().add(MC_OFF_SCHED_APPLY) != 0 {
                    total_steps += 1;
                    applied_dt = *(fake_mc.as_ptr().add(MC_OFF_SCHED_DT) as *const f32);
                    applied_z = (*(fake_mc.as_ptr().add(MC_OFF_SCHED_MOTION) as *const Vec3)).z;
                }
            }
        }
        assert_eq!(total_steps, 1);
        // Must be exact 3 * 0.033 = 0.099s (NOT double-counted 5*0.033 and NOT clamped to 0.065!)
        assert!((applied_dt - 0.099).abs() < 1e-4, "expected 0.099, got {}", applied_dt);
        assert!((applied_z - 0.396).abs() < 1e-3, "expected 0.396, got {}", applied_z);

        // Stale T3->T2 promotion must NOT flush ancient accumulated dt (B11)
        FRAME_INDEX.store(f0 + 3, Ordering::SeqCst);
        unsafe {
            *fake_mc.as_mut_ptr().add(MC_OFF_SCHED_APPLY) = 0;
            apply_kinematic_for_skipped_player(p_ptr, 2); // deferred (phase=1) -> accum_dt = 0.033
            assert_eq!(*fake_mc.as_ptr().add(MC_OFF_SCHED_APPLY), 0);
            FRAME_INDEX.store(f0 + 60, Ordering::SeqCst); // 57 frames later -> stale!
            apply_kinematic_for_skipped_player(p_ptr, 1); // promoted T2
            assert_eq!(*fake_mc.as_ptr().add(MC_OFF_SCHED_APPLY), 1);
            let promo_dt = *(fake_mc.as_ptr().add(MC_OFF_SCHED_DT) as *const f32);
            assert!((promo_dt - 0.033).abs() < 1e-4, "stale accum leaked: {}", promo_dt);

            // C1 back-pointer rejection: mismatched MC._player must abort write!
            *(fake_mc.as_mut_ptr().add(MC_OFF_PLAYER) as *mut usize) = p_ptr + 0x100;
            *fake_mc.as_mut_ptr().add(MC_OFF_SCHED_APPLY) = 0;
            FRAME_INDEX.store(f0 + 61, Ordering::SeqCst);
            apply_kinematic_for_skipped_player(p_ptr, 1);
            assert_eq!(*fake_mc.as_ptr().add(MC_OFF_SCHED_APPLY), 0);

            // Destroyed Player (m_CachedPtr == 0) must abort cleanly!
            *(fake_mc.as_mut_ptr().add(MC_OFF_PLAYER) as *mut usize) = p_ptr;
            *(fake_player.as_mut_ptr().add(0x10) as *mut usize) = 0;
            *fake_mc.as_mut_ptr().add(MC_OFF_SCHED_APPLY) = 0;
            FRAME_INDEX.store(f0 + 62, Ordering::SeqCst);
            apply_kinematic_for_skipped_player(p_ptr, 1);
            assert_eq!(*fake_mc.as_ptr().add(MC_OFF_SCHED_APPLY), 0);
        }

        ENABLE_V30_KINEMATIC_PROXY.store(false, Ordering::SeqCst);
        IN_RAID.store(false, Ordering::SeqCst);
        reset_raid_state();
    }

    #[test]
    fn test_persistent_pool_cover_scoring_ttl_and_restart() {
        let _guard = TEST_GLOBAL_LOCK.lock().unwrap();
        reset_raid_state();
        let covers = [
            StaticCoverPoint {
                cover_id: 101,
                pos: Vec3 { x: 5.0, y: 0.0, z: 0.0 },
                wall_dir_x: 1.0,
                wall_dir_z: 0.0,
                cover_level: 2,
                place_id: 1,
                conn_group: 1,
            },
            StaticCoverPoint {
                cover_id: 202,
                pos: Vec3 { x: 35.0, y: 0.0, z: 0.0 },
                wall_dir_x: -1.0,
                wall_dir_z: 0.0,
                cover_level: 0,
                place_id: 1,
                conn_group: 1,
            },
        ];
        unsafe { upload_static_covers(covers.as_ptr(), covers.len()) };

        // Populate snap buf directly for pure-Rust test (no real game pointers)
        let epoch = CURRENT_EPOCH.load(Ordering::Acquire) as u32;
        FRAME_INDEX.store(100, Ordering::Relaxed);
        unsafe {
            let sb = SNAP_BUFS.get_mut(0);
            sb.frame_id = 100;
            sb.epoch = epoch;
            sb.game_time = 20.0;
            sb.dt = 0.016;
            sb.entity_count = 1;
            sb.entities[0] = EntitySnap {
                player_ptr: 0x2000_0000,
                pos: Vec3 { x: 30.0, y: 0.0, z: 0.0 },
                forward: Vec3 { x: -1.0, y: 0.0, z: 0.0 },
                is_ai: 0,
                is_alive: 1,
            };
            sb.bot_count = 1;
            let mut b = BotSnap::EMPTY;
            b.player_ptr = 0x3000_0000;
            b.bot_ptr = 0x3000_0100;
            b.brain_tier = 1; // FarMultiCore
            b.is_alive = 1;
            b.pos = Vec3 { x: 0.0, y: 0.0, z: 0.0 };
            b.has_goal_enemy = 1;
            b.goal_enemy_pos = Vec3 { x: 30.0, y: 0.0, z: 0.0 };
            sb.bots[0] = b;

            let ob = INTENT_BUFS.get_mut(1);
            ob.frame_id = 100;
            ob.epoch = epoch;
            ob.count = 1;
        }

        let pool = ensure_pool_started(2);
        POOL_IN_FLIGHT.store(true, Ordering::Release);
        {
            let mut st = pool.state.lock().unwrap();
            st.snap_buf_idx = 0;
            st.out_buf_idx = 1;
            st.bot_count = 1;
            st.active_workers = 2;
            st.completed_workers = 0;
            st.dispatch_gen += 1;
            pool.wake_workers.notify_all();
        }
        wait_pool_idle();

        let mut out = [BotIntentSlot::EMPTY; 4];
        let n = unsafe { read_latest_intents(out.as_mut_ptr(), 4, 4) };
        assert_eq!(n, 1);
        assert_eq!(out[0].best_cover_id, 101);
        assert!((out[0].valid_mask & INTENT_BIT_COVER) != 0);

        // TTL rejection check: advance frame by 10 (> max_age 4)
        FRAME_INDEX.store(110, Ordering::Relaxed);
        let n_expired = unsafe { read_latest_intents(out.as_mut_ptr(), 4, 4) };
        assert_eq!(n_expired, 0);

        // C2 regression: shutdown_pool() followed by restart must NOT deadlock or treat old dispatch_gen as work!
        shutdown_pool();
        FRAME_INDEX.store(120, Ordering::Relaxed);
        unsafe {
            SNAP_BUFS.get_mut(0).frame_id = 120;
            let ob0 = INTENT_BUFS.get_mut(0);
            ob0.frame_id = 120;
            ob0.epoch = epoch;
            ob0.count = 1;
        }
        let pool2 = ensure_pool_started(2);
        assert_eq!(WORKER_ACTIVE_COUNT.load(Ordering::Acquire), 2);
        assert!(!POOL_IN_FLIGHT.load(Ordering::Acquire));
        POOL_IN_FLIGHT.store(true, Ordering::Release);
        {
            let mut st = pool2.state.lock().unwrap();
            assert!(!st.shutdown);
            st.snap_buf_idx = 0;
            st.out_buf_idx = 0;
            st.bot_count = 1;
            st.active_workers = 2;
            st.completed_workers = 0;
            st.dispatch_gen += 1;
            pool2.wake_workers.notify_all();
        }
        wait_pool_idle();
        assert!(!POOL_IN_FLIGHT.load(Ordering::Acquire));
        let n2 = unsafe { read_latest_intents(out.as_mut_ptr(), 4, 4) };
        assert_eq!(n2, 1);
        assert_eq!(out[0].best_cover_id, 101);

        shutdown_pool();
    }

    #[test]
    fn test_cover_spatial_grid_matches_bruteforce_top4() {
        let _guard = TEST_GLOBAL_LOCK.lock().unwrap();
        reset_raid_state();

        // Deterministic 2,000 covers across [-600..600] including negative (-1,-1) cell boundary!
        let mut raw = Vec::with_capacity(2000);
        let mut seed: u64 = 0x1234_5678_9ABC_DEF0;
        let mut next_f = || -> f32 {
            seed = seed.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
            ((seed >> 40) as f32) / ((1u32 << 24) as f32)
        };
        for id in 0..2000i32 {
            let x = (next_f() - 0.5) * 1200.0;
            let z = (next_f() - 0.5) * 1200.0;
            let y = (next_f() - 0.5) * 12.0;
            let ang = next_f() * 6.2831853;
            raw.push(StaticCoverPoint {
                cover_id: id,
                pos: Vec3 { x, y, z },
                wall_dir_x: ang.cos(),
                wall_dir_z: ang.sin(),
                cover_level: (id % 3),
                place_id: 1,
                conn_group: 1,
            });
        }
        // Explicitly place covers inside (-1, -1) cell ([-40..0), [-40..0)) to test sentinel safety
        raw.push(StaticCoverPoint {
            cover_id: 9001,
            pos: Vec3 { x: -12.0, y: 0.0, z: -15.0 },
            wall_dir_x: 1.0,
            wall_dir_z: 0.0,
            cover_level: 2,
            place_id: 1,
            conn_group: 1,
        });

        unsafe { upload_static_covers(raw.as_ptr(), raw.len()) };

        let queries = [
            (Vec3 { x: -10.0, y: 0.0, z: -10.0 }, Vec3 { x: 30.0, y: 0.0, z: -10.0 }),
            (Vec3 { x: 0.0, y: 0.0, z: 0.0 }, Vec3 { x: 50.0, y: 0.0, z: 50.0 }),
            (Vec3 { x: 240.0, y: 2.0, z: -319.9 }, Vec3 { x: 200.0, y: 2.0, z: -280.0 }),
            (Vec3 { x: -410.0, y: -1.0, z: 380.0 }, Vec3 { x: -380.0, y: 0.0, z: 350.0 }),
        ];

        for &(bot_pos, threat_pos) in &queries {
            // Brute-force reference
            let mut ref_ids = [-1i32; 4];
            let mut ref_scores = [-1e9f32; 4];
            for c in &raw {
                let dx = c.pos.x - bot_pos.x;
                let dy = c.pos.y - bot_pos.y;
                let dz = c.pos.z - bot_pos.z;
                if dy.abs() > 8.0 { continue; }
                let d2 = dx * dx + dz * dz;
                if d2 > 1600.0 { continue; }
                let tx = threat_pos.x - c.pos.x;
                let tz = threat_pos.z - c.pos.z;
                let tlen = (tx * tx + tz * tz).sqrt().max(0.01);
                let shield_dot = (c.wall_dir_x * tx + c.wall_dir_z * tz) / tlen;
                let level_bonus = if c.cover_level >= 2 { 12.0 } else if c.cover_level == 1 { 6.0 } else { 0.0 };
                let score = level_bonus + shield_dot * 15.0 - d2.sqrt() * 0.45;
                if score > ref_scores[3] {
                    let mut pos_k = 3;
                    while pos_k > 0 && score > ref_scores[pos_k - 1] {
                        ref_scores[pos_k] = ref_scores[pos_k - 1];
                        ref_ids[pos_k] = ref_ids[pos_k - 1];
                        pos_k -= 1;
                    }
                    ref_scores[pos_k] = score;
                    ref_ids[pos_k] = c.cover_id;
                }
            }

            let idx = COVER_INDEX.read().unwrap();
            let (grid_ids, grid_scores) =
                score_top4_covers_spatial(&idx.covers[..], &idx.grid[..], bot_pos, threat_pos);
            assert_eq!(grid_ids, ref_ids);
            for k in 0..4 {
                assert!((grid_scores[k] - ref_scores[k]).abs() < 1e-5);
            }
        }
        reset_raid_state();
    }

    #[test]
    fn test_hearing_queue_snapshot_no_race_and_ttl() {
        let _guard = TEST_GLOBAL_LOCK.lock().unwrap();
        reset_raid_state();

        // Push 1 expired (>2s), 1 too quiet (<=0.1), and 1 valid sound
        push_hearing_event(HearingEvent {
            pos: Vec3 { x: 1.0, y: 0.0, z: 0.0 },
            power: 1.0,
            time: 5.0,
            sound_type: 1,
            source_player_ptr: 0x10000,
        });
        push_hearing_event(HearingEvent {
            pos: Vec3 { x: 2.0, y: 0.0, z: 0.0 },
            power: 0.05,
            time: 9.5,
            sound_type: 1,
            source_player_ptr: 0x20000,
        });
        push_hearing_event(HearingEvent {
            pos: Vec3 { x: 3.0, y: 0.0, z: 0.0 },
            power: 0.8,
            time: 9.5,
            sound_type: 2,
            source_player_ptr: 0x30000,
        });

        let mut out = [HearingEvent::EMPTY; MAX_ACTIVE_SOUNDS];
        let n = unsafe {
            HEARING_WINDOW.with_mut(|hw| hw.ingest_and_snapshot(10.0, &mut out))
        };
        assert_eq!(n, 1);
        assert_eq!(out[0].source_player_ptr, 0x30000);

        // Advance 3 seconds -> sound expires cleanly
        let n2 = unsafe {
            HEARING_WINDOW.with_mut(|hw| hw.ingest_and_snapshot(13.0, &mut out))
        };
        assert_eq!(n2, 0);
        reset_raid_state();
    }
}
