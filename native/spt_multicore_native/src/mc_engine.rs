use core::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Condvar, Mutex};
use std::thread::{self, JoinHandle};

use crate::bsg_common::{
    FRAME_INDEX, IN_RAID, MAIN_PLAYER_PTR, MC_OFF_FREEFALL_TIME, MC_OFF_IS_PRONE,
    MC_OFF_POSE_LEVEL, MC_OFF_PREV_POS, PLAYER_OFF_MC, Vec3, is_ai_player, is_human_player,
    now_qpc, qpc_ticks_per_us,
};
use crate::hook::RelaySlab;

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

/// Hearing event pushed into lock-free ring (32B POD).
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct HearingEvent {
    pub pos: Vec3,
    pub power: f32,
    pub time: f32,
    pub sound_type: u32,
    pub source_player_ptr: usize,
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

struct WorldSnapBuf {
    frame_id: u64,
    epoch: u32,
    game_time: f32,
    dt: f32,
    entity_count: usize,
    bot_count: usize,
    entities: [EntitySnap; MAX_MC_ENTITIES],
    bots: [BotSnap; MAX_MC_BOTS],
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
            entities: [EntitySnap::EMPTY; MAX_MC_ENTITIES],
            bots: [BotSnap::EMPTY; MAX_MC_BOTS],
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

static mut SNAP_BUFS: [WorldSnapBuf; 2] = [WorldSnapBuf::new(), WorldSnapBuf::new()];
static ACTIVE_SNAP_BUF: AtomicUsize = AtomicUsize::new(0);

static mut INTENT_BUFS: [IntentBuf; 2] = [IntentBuf::new(), IntentBuf::new()];
static ACTIVE_INTENT_BUF: AtomicUsize = AtomicUsize::new(0);

// Static cover graph (written ONCE on raid enter, read-only by all workers during raid!)
static mut STATIC_COVERS: Vec<StaticCoverPoint> = Vec::new();
static STATIC_COVER_COUNT: AtomicUsize = AtomicUsize::new(0);

// Hearing event ring (main thread pushes, workers read snapshot)
static mut HEARING_RING: [HearingEvent; MAX_HEARING_EVENTS] = [HearingEvent {
    pos: Vec3::ZERO,
    power: 0.0,
    time: -100.0,
    sound_type: 0,
    source_player_ptr: 0,
}; MAX_HEARING_EVENTS];
static HEARING_WRITE_HEAD: AtomicUsize = AtomicUsize::new(0);

// ==================== T3 Offscreen Non-Combat Player Table (for bit 40 V3-ARMS) ====================
const MAX_T3_ARMS_PLAYERS: usize = 128;
static mut T3_ARMS_BUFS: [[usize; MAX_T3_ARMS_PLAYERS]; 2] = [[0; MAX_T3_ARMS_PLAYERS]; 2];
static mut T3_ARMS_COUNTS: [usize; 2] = [0, 0];
static ACTIVE_T3_ARMS_BUF: AtomicUsize = AtomicUsize::new(0);

// ==================== T3 Offscreen Staggered V3-KIN Accumulator Table ====================
// Defers 2 out of 3 frames on completely invisible T3 bots with exact accumulated dt (clamped <= 0.065s),
// preserving 100% real walking speed while cutting T3 SimpleCC.Move + PhysX SyncTransforms collider dirtying by ~66%!
const KIN_ACCUM_SLOTS: usize = 256;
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
        last_frame: 0,
    };
}
static mut KIN_ACCUM_TABLE: [KinAccumEntry; KIN_ACCUM_SLOTS] =
    [KinAccumEntry::EMPTY; KIN_ACCUM_SLOTS];

pub unsafe fn sync_t3_arms_players(ptrs: *const usize, count: usize) {
    let next = ACTIVE_T3_ARMS_BUF.load(Ordering::Acquire) ^ 1;
    let clamped = count.min(MAX_T3_ARMS_PLAYERS);
    unsafe {
        let dst = &mut T3_ARMS_BUFS[next];
        let mut n = 0usize;
        if !ptrs.is_null() {
            for i in 0..clamped {
                let p = *ptrs.add(i);
                if p >= 0x10000 {
                    dst[n] = p;
                    n += 1;
                }
            }
        }
        T3_ARMS_COUNTS[next] = n;
    }
    ACTIVE_T3_ARMS_BUF.store(next, Ordering::Release);
}

pub fn clear_t3_arms_players() {
    unsafe { sync_t3_arms_players(core::ptr::null(), 0) };
}

#[inline(always)]
pub fn is_player_t3_arms_eligible(player: usize) -> bool {
    if player < 0x10000 || player == MAIN_PLAYER_PTR.load(Ordering::Relaxed) || is_human_player(player) {
        return false;
    }
    let idx = ACTIVE_T3_ARMS_BUF.load(Ordering::Acquire);
    unsafe {
        let count = T3_ARMS_COUNTS[idx];
        let buf = &T3_ARMS_BUFS[idx];
        for i in 0..count {
            if buf[i] == player {
                return true;
            }
        }
    }
    false
}

// ==================== Persistent Zero-Dependency Rust Worker Thread Pool ====================

struct PoolSignal {
    dispatch_gen: u64,
    snap_buf_idx: usize,
    out_buf_idx: usize,
    bot_count: usize,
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

static POOL: once_cell_lite::OnceLock<PersistentPool> = once_cell_lite::OnceLock::new();
static LAST_DISPATCH_QPC: AtomicU64 = AtomicU64::new(0);
static POOL_IN_FLIGHT: AtomicBool = AtomicBool::new(false);
static WORKER_ACTIVE_COUNT: AtomicUsize = AtomicUsize::new(0);

mod once_cell_lite {
    use core::cell::UnsafeCell;
    use core::sync::atomic::{AtomicU8, Ordering};

    pub struct OnceLock<T> {
        state: AtomicU8, // 0=empty, 1=initializing, 2=ready
        val: UnsafeCell<Option<T>>,
    }
    unsafe impl<T: Send + Sync> Sync for OnceLock<T> {}
    impl<T> OnceLock<T> {
        pub const fn new() -> Self {
            Self {
                state: AtomicU8::new(0),
                val: UnsafeCell::new(None),
            }
        }
        pub fn get(&self) -> Option<&T> {
            if self.state.load(Ordering::Acquire) == 2 {
                unsafe { (*self.val.get()).as_ref() }
            } else {
                None
            }
        }
        pub fn get_or_init<F: FnOnce() -> T>(&self, f: F) -> &T {
            if self.state.load(Ordering::Acquire) == 2 {
                return unsafe { (*self.val.get()).as_ref().unwrap() };
            }
            while self
                .state
                .compare_exchange(0, 1, Ordering::AcqRel, Ordering::Acquire)
                .is_err()
            {
                if self.state.load(Ordering::Acquire) == 2 {
                    return unsafe { (*self.val.get()).as_ref().unwrap() };
                }
                std::thread::yield_now();
            }
            let v = f();
            unsafe { *self.val.get() = Some(v) };
            self.state.store(2, Ordering::Release);
            unsafe { (*self.val.get()).as_ref().unwrap() }
        }
    }
}

fn ensure_pool_started(desired_workers: usize) -> &'static PersistentPool {
    let n = desired_workers.clamp(1, 6);
    let pool = POOL.get_or_init(|| {
        let p = PersistentPool {
            state: Mutex::new(PoolSignal {
                dispatch_gen: 0,
                snap_buf_idx: 0,
                out_buf_idx: 0,
                bot_count: 0,
                active_workers: 0,
                completed_workers: 0,
                shutdown: false,
            }),
            wake_workers: Condvar::new(),
            done_cv: Condvar::new(),
            handles: Mutex::new(Vec::new()),
        };
        p
    });

    if let Ok(mut handles) = pool.handles.lock() {
        if handles.is_empty() {
            for wid in 0..n {
                let h = thread::Builder::new()
                    .name(format!("SPTMcBrain-{}", wid))
                    .spawn(move || worker_loop(wid, n));
                if let Ok(jh) = h {
                    handles.push(jh);
                }
            }
            WORKER_ACTIVE_COUNT.store(handles.len(), Ordering::Release);
        }
    }
    pool
}

fn worker_loop(worker_id: usize, total_workers: usize) {
    let Some(pool) = POOL.get() else { return };
    let mut last_gen: u64 = 0;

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
            (
                st.dispatch_gen,
                st.snap_buf_idx,
                st.out_buf_idx,
                st.bot_count,
                st.active_workers.max(1).min(total_workers),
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
            if st.completed_workers >= total_workers {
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
            let total = WORKER_ACTIVE_COUNT.load(Ordering::Acquire);
            while !st.shutdown && total > 0 && st.completed_workers < total && POOL_IN_FLIGHT.load(Ordering::Acquire) {
                st = match pool.done_cv.wait(st) {
                    Ok(g) => g,
                    Err(_) => break,
                };
            }
        }
    }
}

// ==================== Pure-Math Multi-Core Worker Kernel ====================

#[inline(always)]
fn compute_kinematic_motion(b: &BotSnap, game_time: f32, override_dt: f32) -> (Vec3, f32, bool) {
    if b.is_alive == 0 || b.in_mounted != 0 || b.freefall_time > 0.08 {
        return (Vec3::ZERO, 0.0, false);
    }

    let dt = if override_dt.is_finite() && override_dt >= 0.0005 && override_dt <= 0.10 {
        override_dt
    } else if b.last_dt.is_finite() && b.last_dt >= 0.0005 && b.last_dt <= 0.10 {
        b.last_dt
    } else {
        0.016
    };

    // Active move intent from Player._lastMovement (universal across Vanilla BotMover & SAIN!)
    // Deadzone |dir| >= 0.10 (in_sq >= 0.01) filters stationary micro-jitter so idle bots don't dirty PhysX colliders.
    let recent_move = b.last_move_time > 0.001 && (game_time - b.last_move_time) <= 0.22;
    let in_sq = b.input_x * b.input_x + b.input_y * b.input_y;
    if !recent_move || in_sq < 0.01 {
        return (Vec3::ZERO, dt, false);
    }

    // Normalize local input (x = right/strafe, y = forward)
    let in_len = in_sq.sqrt();
    let mag = in_len.min(1.0);
    let lx = b.input_x / in_len;
    let ly = b.input_y / in_len;

    // Horizontal forward unit vector from MovementContext._playerRealForward
    let fx = b.forward.x;
    let fz = b.forward.z;
    let flen = (fx * fx + fz * fz).sqrt();
    if flen < 0.001 {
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
    if wlen < 0.001 {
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
    (motion, dt, true)
}

fn process_bot_slice(snap_idx: usize, out_idx: usize, start: usize, end: usize) {
    let (snap, out) = unsafe { (&SNAP_BUFS[snap_idx], &mut INTENT_BUFS[out_idx]) };
    let ent_count = snap.entity_count;
    let covers_n = STATIC_COVER_COUNT.load(Ordering::Acquire);
    let covers = unsafe { &STATIC_COVERS[..covers_n.min(STATIC_COVERS.len())] };
    let mut covers_scored_local = 0u64;

    // Copy recent hearing events (within last 2.0s) onto stack for fast inner loop
    let mut active_sounds = [HearingEvent::default(); 16];
    let mut sound_n = 0usize;
    unsafe {
        for ev in &HEARING_RING {
            if ev.power > 0.1 && (snap.game_time - ev.time) >= 0.0 && (snap.game_time - ev.time) <= 2.0 {
                if sound_n < 16 {
                    active_sounds[sound_n] = *ev;
                    sound_n += 1;
                }
            }
        }
    }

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
            out.slots[i] = intent;
            out.cover_topk[i] = topk;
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

        // 4. Two-stage Static Cover Top-4 Scoring (ONLY for FarMultiCore brain_tier == 1!)
        // Boss (brain_tier == 2), SAIN (brain_tier == 3), and NearMain (brain_tier == 0) never enter cover worker scoring.
        if b.brain_tier == 1 && !covers.is_empty() {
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

            let mut best_ids = [-1i32; 4];
            let mut best_scores = [-1e9f32; 4];

            // Bounded spatial scan over static cover graph (pure cache-friendly SoA math!)
            for c in covers {
                let dx = c.pos.x - b.pos.x;
                let dy = c.pos.y - b.pos.y;
                let dz = c.pos.z - b.pos.z;
                if dy.abs() > 8.0 {
                    continue;
                }
                let d2 = dx * dx + dz * dz;
                if d2 > 1600.0 {
                    // > 40m radius skipped
                    continue;
                }

                // Cover alignment relative to threat direction
                let tx = threat_pos.x - c.pos.x;
                let tz = threat_pos.z - c.pos.z;
                let tlen = (tx * tx + tz * tz).sqrt().max(0.01);
                let shield_dot = (c.wall_dir_x * tx + c.wall_dir_z * tz) / tlen;

                let level_bonus = if c.cover_level >= 2 { 12.0 } else if c.cover_level == 1 { 6.0 } else { 0.0 };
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

            if best_ids[0] >= 0 {
                intent.best_cover_id = best_ids[0];
                intent.best_cover_score = best_scores[0];
                intent.valid_mask |= INTENT_BIT_COVER;
                topk.cover_ids = best_ids;
                topk.scores = best_scores;
                covers_scored_local += 1;
            }
        }

        out.slots[i] = intent;
        out.cover_topk[i] = topk;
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

    unsafe {
        let p = inp.player_ptr as *const u8;
        b.input_x = *(p.add(PLAYER_OFF_INPUT_DIR) as *const f32);
        b.input_y = *(p.add(PLAYER_OFF_INPUT_DIR + 4) as *const f32);
        b.last_move_time = *(p.add(PLAYER_OFF_LAST_MOVE) as *const f32);

        let mc_ptr = *(p.add(PLAYER_OFF_MC) as *const usize);
        b.mc_ptr = mc_ptr;
        if mc_ptr >= 0x10000 {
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

        if inp.bot_ptr >= 0x10000 {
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

    unsafe {
        let sb = &mut SNAP_BUFS[next_snap];
        sb.frame_id = frame;
        sb.epoch = epoch;
        sb.game_time = game_time;
        sb.dt = dt;

        let mut ec = 0usize;
        // Pack humans first (slot 0 = MainPlayer when present)
        if !human_ptrs.is_null() {
            for h in 0..clamped_humans {
                let hp = *human_ptrs.add(h);
                if hp < 0x10000 || ec >= MAX_MC_ENTITIES {
                    continue;
                }
                let mc_ptr = *((hp + PLAYER_OFF_MC) as *const usize);
                let mut es = EntitySnap::EMPTY;
                es.player_ptr = hp;
                es.is_ai = 0;
                es.is_alive = 1;
                if mc_ptr >= 0x10000 {
                    es.pos = *((mc_ptr + MC_OFF_PREV_POS) as *const Vec3);
                    es.forward = *((mc_ptr + MC_OFF_REAL_FORWARD) as *const Vec3);
                }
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

        let ob = &mut INTENT_BUFS[next_out];
        ob.frame_id = frame;
        ob.epoch = epoch;
        ob.count = bc;
    }

    ACTIVE_SNAP_BUF.store(next_snap, Ordering::Release);
    let pack_us = ((now_qpc() - t_pack0).max(0) / qpc_ticks_per_us().max(1)) as u64;
    STAT_V30_MC_PACK_US.store(pack_us, Ordering::Relaxed);

    if clamped_bots == 0 {
        return;
    }

    let desired_w = (V30_BRAIN_WORKER_TARGET.load(Ordering::Relaxed) as usize).clamp(1, 6);
    let pool = ensure_pool_started(desired_w);
    let total_w = WORKER_ACTIVE_COUNT.load(Ordering::Acquire);
    if total_w == 0 {
        // Fallback inline if OS thread spawn failed
        process_bot_slice(next_snap, next_out, 0, clamped_bots);
        ACTIVE_INTENT_BUF.store(next_out, Ordering::Release);
        STAT_V30_MC_DISPATCHES.fetch_add(1, Ordering::Relaxed);
        return;
    }

    POOL_IN_FLIGHT.store(true, Ordering::Release);
    if let Ok(mut st) = pool.state.lock() {
        st.snap_buf_idx = next_snap;
        st.out_buf_idx = next_out;
        st.bot_count = clamped_bots;
        st.active_workers = total_w.min(clamped_bots);
        st.completed_workers = 0;
        st.dispatch_gen = st.dispatch_gen.wrapping_add(1);
        pool.wake_workers.notify_all();
    }
    STAT_V30_MC_DISPATCHES.fetch_add(1, Ordering::Relaxed);
}

pub unsafe fn upload_static_covers(covers: *const StaticCoverPoint, count: usize) {
    wait_pool_idle();
    let clamped = count.min(MAX_STATIC_COVERS);
    unsafe {
        STATIC_COVERS.clear();
        if !covers.is_null() && clamped > 0 {
            STATIC_COVERS.reserve(clamped);
            for i in 0..clamped {
                STATIC_COVERS.push(*covers.add(i));
            }
        }
        STATIC_COVER_COUNT.store(STATIC_COVERS.len(), Ordering::Release);
    }
}

pub fn push_hearing_event(ev: HearingEvent) {
    let idx = HEARING_WRITE_HEAD.fetch_add(1, Ordering::Relaxed) & (MAX_HEARING_EVENTS - 1);
    unsafe {
        HEARING_RING[idx] = ev;
    }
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
        let ib = &INTENT_BUFS[idx];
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
        let ib = &INTENT_BUFS[idx];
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

    unsafe {
        if !is_ai_player(player_ptr) {
            return;
        }
        let p = player_ptr as *const u8;
        let mc_ptr = *(p.add(PLAYER_OFF_MC) as *const usize);
        if mc_ptr < 0x10000 {
            return;
        }
        let mc = mc_ptr as *mut u8;
        // If vanilla already scheduled motion (+0x360 != 0), never overwrite!
        if *mc.add(MC_OFF_SCHED_APPLY) != 0 {
            return;
        }

        let game_time = f32::from_bits(CURRENT_GAME_TIME_BITS.load(Ordering::Relaxed));
        let fallback_dt = f32::from_bits(CURRENT_FRAME_DT_BITS.load(Ordering::Relaxed));
        let raw_last_dt = *(mc.add(MC_OFF_LAST_DT) as *const f32);
        let frame_dt = if raw_last_dt.is_finite() && raw_last_dt >= 0.0005 && raw_last_dt <= 0.05 {
            raw_last_dt
        } else if fallback_dt.is_finite() && fallback_dt >= 0.0005 && fallback_dt <= 0.05 {
            fallback_dt
        } else {
            0.016
        };

        let mut input_x = *(p.add(PLAYER_OFF_INPUT_DIR) as *const f32);
        let mut input_y = *(p.add(PLAYER_OFF_INPUT_DIR + 4) as *const f32);
        let last_move_time = *(p.add(PLAYER_OFF_LAST_MOVE) as *const f32);
        if input_x * input_x + input_y * input_y < 0.0001 {
            input_x = *(mc.add(MC_OFF_MOVE_DIR) as *const f32);
            input_y = *(mc.add(MC_OFF_MOVE_DIR + 4) as *const f32);
        }

        let recent_move = last_move_time > 0.001 && (game_time - last_move_time) <= 0.22;
        let in_sq = input_x * input_x + input_y * input_y;
        let slot = ((player_ptr >> 4) ^ (player_ptr >> 12)) & (KIN_ACCUM_SLOTS - 1);
        let acc = &mut KIN_ACCUM_TABLE[slot];
        let frame = FRAME_INDEX.load(Ordering::Relaxed);

        if !recent_move || in_sq < 0.01 {
            if acc.player_ptr == player_ptr {
                acc.accum_dt = 0.0;
                acc.last_frame = frame;
            }
            STAT_V30_KIN_SKIPPED_IDLE.fetch_add(1, Ordering::Relaxed);
            return;
        }

        // T3 offscreen staggered dt-accumulation (default stride = 3 -> ~66% fewer DirectApplyMotion & SyncTransforms!)
        let mut step_dt = frame_dt;
        if body_kind == 2 {
            let stride = (V30_T3_KIN_STRIDE.load(Ordering::Relaxed) as u64).clamp(1, 6);
            if stride > 1 {
                let phase = frame.wrapping_add((player_ptr >> 6) as u64) % stride;
                if phase != 0 {
                    let prev_accum = if acc.player_ptr == player_ptr && frame <= acc.last_frame.saturating_add(3) {
                        acc.accum_dt
                    } else {
                        0.0
                    };
                    acc.player_ptr = player_ptr;
                    acc.accum_dt = (prev_accum + frame_dt).min(0.065);
                    acc.last_frame = frame;
                    STAT_V30_KIN_DEFERRED.fetch_add(1, Ordering::Relaxed);
                    return;
                }
                if acc.player_ptr == player_ptr && frame <= acc.last_frame.saturating_add(stride + 1) {
                    step_dt = (acc.accum_dt + frame_dt).min(0.065);
                }
                acc.player_ptr = player_ptr;
                acc.accum_dt = 0.0;
                acc.last_frame = frame;
            }
        } else if acc.player_ptr == player_ptr && acc.accum_dt > 0.0 {
            // Bot promoted from T3 -> T2: flush any pending accumulated dt immediately!
            step_dt = (acc.accum_dt + frame_dt).min(0.065);
            acc.accum_dt = 0.0;
            acc.last_frame = frame;
        }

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

pub unsafe fn install_all(_ga_base: usize, _slab: &RelaySlab) -> u64 {
    // Bit 39 (V3-KIN via M4-U1 detour_update_avatars direct injection) & Bit 41 (V3-MCBRAIN persistent pool)
    (1u64 << 39) | (1u64 << 41)
}

pub unsafe fn uninstall_all() {
    ENABLE_V30_KINEMATIC_PROXY.store(false, Ordering::SeqCst);
    ENABLE_V30_MC_BRAIN_POOL.store(false, Ordering::SeqCst);
    shutdown_pool();
}

pub fn reset_raid_state() {
    CURRENT_EPOCH.fetch_add(1, Ordering::AcqRel);
    wait_pool_idle();
    LAST_DISPATCH_QPC.store(0, Ordering::Relaxed);
    clear_t3_arms_players();
    unsafe {
        KIN_ACCUM_TABLE = [KinAccumEntry::EMPTY; KIN_ACCUM_SLOTS];
        INTENT_BUFS[0].count = 0;
        INTENT_BUFS[1].count = 0;
        SNAP_BUFS[0].bot_count = 0;
        SNAP_BUFS[1].bot_count = 0;
        STATIC_COVERS.clear();
        STATIC_COVER_COUNT.store(0, Ordering::Release);
        for ev in &mut HEARING_RING {
            ev.power = 0.0;
            ev.time = -100.0;
        }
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

        // Accumulated 3-frame dt (0.06s) -> exact 3x distance (0.24m)
        b.input_x = 0.0;
        b.input_y = 1.0;
        let (m3, dt3, ok3) = compute_kinematic_motion(&b, 10.05, 0.06);
        assert!(ok3);
        assert!((dt3 - 0.06).abs() < 1e-6);
        assert!((m3.z - 0.24).abs() < 1e-4);
    }

    #[test]
    fn test_persistent_pool_cover_scoring_and_ttl() {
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
            let sb = &mut SNAP_BUFS[0];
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

            let ob = &mut INTENT_BUFS[1];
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

        shutdown_pool();
    }
}
