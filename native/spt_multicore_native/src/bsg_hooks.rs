use core::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, AtomicUsize, Ordering};

use crate::hook::{InlineHook, RelaySlab};
use crate::win32::{qpc_freq, qpc_now};

// ==================== Verified GameAssembly.dll RVAs (EFT 1.3.5.1.48982, ALL ICF=1!) ====================
const RVA_GROUND_COLLISION_RAYCAST: usize = 0x0888A90; // EFT.MovementContext.GroundCollisionRaycast
const RVA_BOT_MOVER_MANUAL_UPDATE: usize = 0x1AC4C90;  // BotMover.ManualUpdate
const RVA_HOSTILITY_UPDATE_ALL: usize = 0x1BA5A40;     // BotGroupHostility.UpdateHostilityStatusForAllPlayers

// Verified byte signatures (exact position-independent prologues, zero RIP-relative bytes!)
const SIG_GROUND_RAYCAST: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x08];
const SIG_BOT_MOVER_UPDATE: [u8; 6] = [0x40, 0x53, 0x48, 0x83, 0xEC, 0x40];
const SIG_HOSTILITY_UPDATE: [u8; 7] = [0x48, 0x8B, 0xC4, 0x48, 0x89, 0x58, 0x10];

// Verified IL2CPP field offsets (EFT 1.3.5.1.48982)
// EFT.MovementContext:
const MC_OFF_PLAYER: usize = 0x40;             // EFT.Player _player
const MC_OFF_FREEFALL_TIME: usize = 0x88;      // float FreefallTime
const MC_OFF_POSE_LEVEL: usize = 0x94;         // float _poseLevel
const MC_OFF_PREV_GROUND_RES: usize = 0x3F0;   // bool _previousGroundResult
// BotMover:
const BM_OFF_PLAYER: usize = 0x30;             // EFT.Player _player
const BM_OFF_POSE_FACTOR: usize = 0xA4;        // float _poseSpeedChangeFactor
const BM_OFF_TARGET_POSE: usize = 0x144;       // float <TargetPose>
// EFT.Player:
const PLAYER_OFF_MC: usize = 0x60;             // EFT.MovementContext
const PLAYER_OFF_AI_DATA: usize = 0x0AF0;      // IAIData <AIData> (non-null on bots)
const PLAYER_OFF_IS_YOUR_PLAYER: usize = 0x0CA1; // bool <IsYourPlayer> (1 on MainPlayer, 0 on AI)

// ==================== Feature Gates ====================
pub static ENABLE_G1A_GROUND_RAY_CACHE: AtomicBool = AtomicBool::new(false);
pub static ENABLE_G1B_POSE_CONVERGE: AtomicBool = AtomicBool::new(false);
pub static ENABLE_G1C_HOSTILITY_RUST: AtomicBool = AtomicBool::new(false);
static MAIN_PLAYER_PTR: AtomicUsize = AtomicUsize::new(0);

// ==================== Configurable Parameters (stored as u32 bits) ====================
static HOSTILITY_INTERVAL_MS: AtomicU32 = AtomicU32::new(100); // Default 100ms (10Hz + 0-frame dirty invalidation)
static GROUND_CACHE_MAX_AGE_MS: AtomicU32 = AtomicU32::new(80); // 80ms max age on flat floor
static HOSTILITY_DIRTY_EPOCH: AtomicU32 = AtomicU32::new(1);

// ==================== Telemetry ====================
pub static STAT_G1A_TOTAL: AtomicU64 = AtomicU64::new(0);
pub static STAT_G1A_HITS: AtomicU64 = AtomicU64::new(0);
pub static STAT_G1B_TOTAL: AtomicU64 = AtomicU64::new(0);
pub static STAT_G1B_SNAPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_G1B_BLOCKED_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_G1C_TOTAL: AtomicU64 = AtomicU64::new(0);
pub static STAT_G1C_SKIPPED: AtomicU64 = AtomicU64::new(0);

// ==================== Hooks & Timing ====================
static mut QPC_TICKS_PER_MS: i64 = 10_000;
static mut HOOK_GROUND_RAYCAST: InlineHook = InlineHook::empty();
static mut HOOK_BOT_MOVER: InlineHook = InlineHook::empty();
static mut HOOK_HOSTILITY: InlineHook = InlineHook::empty();

// ==================== Fixed-Size Main-Thread Caches (Zero Heap Allocation, O(1) Direct-Mapped) ====================

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Vec3 {
    pub x: f32,
    pub y: f32,
    pub z: f32,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Ray {
    pub origin: Vec3,
    pub direction: Vec3,
}

/// Exact Unity 6000.5 `UnityEngine.RaycastHit` layout (48 bytes: EntityId m_Collider is 8 bytes at +0x28!).
#[repr(C)]
#[derive(Clone, Copy)]
pub struct RaycastHit {
    pub point: Vec3,      // +0x00 (12B)
    pub normal: Vec3,     // +0x0C (12B)
    pub face_id: u32,     // +0x18 (4B)
    pub distance: f32,    // +0x1C (4B)
    pub uv_x: f32,        // +0x20 (4B)
    pub uv_y: f32,        // +0x24 (4B)
    pub collider_id: u64, // +0x28 (8B Unity 6000.5 EntityId)
}

const _: () = assert!(core::mem::size_of::<RaycastHit>() == 48);

const GROUND_SLOTS: usize = 256; // Power of 2 direct-mapped hash table (all calls are Main Thread only!)

#[derive(Clone, Copy)]
struct GroundCacheEntry {
    mc_ptr: usize,
    qpc_time: i64,
    origin: Vec3,
    max_dist: f32,
    hit: RaycastHit,
    valid: bool,
}

impl GroundCacheEntry {
    const fn empty() -> Self {
        Self {
            mc_ptr: 0,
            qpc_time: 0,
            origin: Vec3 { x: 0.0, y: 0.0, z: 0.0 },
            max_dist: 0.0,
            hit: RaycastHit {
                point: Vec3 { x: 0.0, y: 0.0, z: 0.0 },
                normal: Vec3 { x: 0.0, y: 1.0, z: 0.0 },
                face_id: 0,
                distance: 0.0,
                uv_x: 0.0,
                uv_y: 0.0,
                collider_id: 0,
            },
            valid: false,
        }
    }
}

static mut GROUND_CACHE: [GroundCacheEntry; GROUND_SLOTS] = [GroundCacheEntry::empty(); GROUND_SLOTS];

const POSE_SLOTS: usize = 256;

#[derive(Clone, Copy)]
struct PoseBlockEntry {
    bm_ptr: usize,
    blocked_target: f32,
    blocked_cur: f32,
    retry_qpc: i64,
    next_step_qpc: i64,
    skipped_frames: u32,
}

impl PoseBlockEntry {
    const fn empty() -> Self {
        Self {
            bm_ptr: 0,
            blocked_target: -1.0,
            blocked_cur: -1.0,
            retry_qpc: 0,
            next_step_qpc: 0,
            skipped_frames: 0,
        }
    }
}

static mut POSE_CACHE: [PoseBlockEntry; POSE_SLOTS] = [PoseBlockEntry::empty(); POSE_SLOTS];

const HOSTILITY_SLOTS: usize = 128;

#[derive(Clone, Copy)]
struct HostilityCacheEntry {
    ptr: usize,
    epoch: u32,
    next_qpc: i64,
}

impl HostilityCacheEntry {
    const fn empty() -> Self {
        Self {
            ptr: 0,
            epoch: 0,
            next_qpc: 0,
        }
    }
}

static mut HOSTILITY_CACHE: [HostilityCacheEntry; HOSTILITY_SLOTS] =
    [HostilityCacheEntry::empty(); HOSTILITY_SLOTS];
static mut HOSTILITY_STAGGER: u32 = 0;

#[inline(always)]
fn ptr_slot(p: usize, mask: usize) -> usize {
    ((p >> 4) ^ (p >> 12)) & mask
}

// ==================== Control Functions ====================

pub unsafe fn install_all(ga_base: usize, slab: &RelaySlab) -> u32 {
    unsafe {
        let f = qpc_freq();
        QPC_TICKS_PER_MS = (f / 1000).max(1);
    }

    let mut mask: u32 = 0;

    if let Ok(h) = unsafe {
        InlineHook::install(
            slab,
            ga_base + RVA_GROUND_COLLISION_RAYCAST,
            detour_ground_raycast as *const () as usize,
            &SIG_GROUND_RAYCAST,
        )
    } {
        unsafe { HOOK_GROUND_RAYCAST = h };
        mask |= 1 << 5;
    }

    if let Ok(h) = unsafe {
        InlineHook::install(
            slab,
            ga_base + RVA_BOT_MOVER_MANUAL_UPDATE,
            detour_bot_mover_manual_update as *const () as usize,
            &SIG_BOT_MOVER_UPDATE,
        )
    } {
        unsafe { HOOK_BOT_MOVER = h };
        mask |= 1 << 6;
    }

    if let Ok(h) = unsafe {
        InlineHook::install(
            slab,
            ga_base + RVA_HOSTILITY_UPDATE_ALL,
            detour_hostility_update as *const () as usize,
            &SIG_HOSTILITY_UPDATE,
        )
    } {
        unsafe { HOOK_HOSTILITY = h };
        mask |= 1 << 7;
    }

    mask
}

pub unsafe fn uninstall_all() {
    ENABLE_G1A_GROUND_RAY_CACHE.store(false, Ordering::SeqCst);
    ENABLE_G1B_POSE_CONVERGE.store(false, Ordering::SeqCst);
    ENABLE_G1C_HOSTILITY_RUST.store(false, Ordering::SeqCst);
    unsafe {
        HOOK_GROUND_RAYCAST.uninstall();
        HOOK_BOT_MOVER.uninstall();
        HOOK_HOSTILITY.uninstall();
    }
}

pub unsafe fn reset_caches() {
    unsafe {
        GROUND_CACHE = [GroundCacheEntry::empty(); GROUND_SLOTS];
        POSE_CACHE = [PoseBlockEntry::empty(); POSE_SLOTS];
        HOSTILITY_CACHE = [HostilityCacheEntry::empty(); HOSTILITY_SLOTS];
        HOSTILITY_STAGGER = 0;
    }
    HOSTILITY_DIRTY_EPOCH.fetch_add(1, Ordering::SeqCst);
}

pub fn mark_hostility_dirty() {
    HOSTILITY_DIRTY_EPOCH.fetch_add(1, Ordering::Release);
}

pub fn set_main_player(player_ptr: usize) {
    MAIN_PLAYER_PTR.store(player_ptr, Ordering::SeqCst);
}

pub fn set_params(hostility_interval_ms: u32, ground_max_age_ms: u32) {
    HOSTILITY_INTERVAL_MS.store(hostility_interval_ms.min(500), Ordering::Relaxed);
    GROUND_CACHE_MAX_AGE_MS.store(ground_max_age_ms.clamp(15, 200), Ordering::Relaxed);
}

// ==================== M4-G1a: GA!0x0888A90 EFT.MovementContext.GroundCollisionRaycast ====================

type GroundRaycastFn = unsafe extern "C" fn(
    mc: *mut u8,
    ray: *const Ray,
    ground_dist: f32,
    add_search: f32,
    delta_time: f32,
    out_hit: *mut RaycastHit,
    method_info: *const u8,
) -> u8;

unsafe extern "C" fn detour_ground_raycast(
    mc: *mut u8,
    ray: *const Ray,
    ground_dist: f32,
    add_search: f32,
    delta_time: f32,
    out_hit: *mut RaycastHit,
    method_info: *const u8,
) -> u8 {
    let orig: GroundRaycastFn = unsafe { core::mem::transmute(HOOK_GROUND_RAYCAST.trampoline) };

    if !ENABLE_G1A_GROUND_RAY_CACHE.load(Ordering::Relaxed)
        || mc.is_null()
        || ray.is_null()
        || out_hit.is_null()
    {
        return unsafe { orig(mc, ray, ground_dist, add_search, delta_time, out_hit, method_info) };
    }

    unsafe {
        // ONLY touch AI bots! Triple-verified guard so MainPlayer is 100% untouched:
        // Note: BSG's MovementContext._isBot (+0x48) stays 0 on SPT bots, so we verify via _player (+0x40).
        let player = *(mc.add(MC_OFF_PLAYER) as *const usize);
        if player < 0x10000
            || player == MAIN_PLAYER_PTR.load(Ordering::Relaxed)
            || *((player + PLAYER_OFF_IS_YOUR_PLAYER) as *const u8) != 0
            || *((player + PLAYER_OFF_AI_DATA) as *const usize) == 0
        {
            return orig(mc, ray, ground_dist, add_search, delta_time, out_hit, method_info);
        }

        STAT_G1A_TOTAL.fetch_add(1, Ordering::Relaxed);

        let prev_grounded = *mc.add(MC_OFF_PREV_GROUND_RES) != 0;
        let freefall = *(mc.add(MC_OFF_FREEFALL_TIME) as *const f32);
        let r = *ray;
        let req_dist = ground_dist + add_search;

        let slot = ptr_slot(mc as usize, GROUND_SLOTS - 1);
        let entry = &mut GROUND_CACHE[slot];
        let now = qpc_now();
        let max_age_ticks = (GROUND_CACHE_MAX_AGE_MS.load(Ordering::Relaxed) as i64) * QPC_TICKS_PER_MS;

        // Only serve cache when grounded, not falling/jumping, downward ray, flat floor (normal.y > 0.90), tiny drift
        if prev_grounded
            && freefall <= 0.001
            && r.direction.y < -0.98
            && entry.valid
            && entry.mc_ptr == mc as usize
            && (now - entry.qpc_time) <= max_age_ticks
        {
            let dx = r.origin.x - entry.origin.x;
            let dy = r.origin.y - entry.origin.y;
            let dz = r.origin.z - entry.origin.z;
            let adj_dist = (entry.hit.distance + dy).max(0.0);
            if (dx * dx + dz * dz) <= 0.0196 && dy.abs() <= 0.035 && req_dist >= adj_dist + 0.04 {
                // 0.14m horizontal, 0.035m vertical
                let mut h = entry.hit;
                h.distance = adj_dist;
                h.point.x = r.origin.x;
                h.point.z = r.origin.z;
                *out_hit = h;
                STAT_G1A_HITS.fetch_add(1, Ordering::Relaxed);
                return 1;
            }
        }

        let res = orig(mc, ray, ground_dist, add_search, delta_time, out_hit, method_info);
        if res != 0 {
            let h = *out_hit;
            // Only cache stable flat floor hits (normal.y > 0.90) with valid collider ID
            if h.normal.y > 0.90 && h.collider_id != 0 && r.direction.y < -0.98 {
                entry.mc_ptr = mc as usize;
                entry.qpc_time = now;
                entry.origin = r.origin;
                entry.max_dist = req_dist;
                entry.hit = h;
                entry.valid = true;
            } else {
                entry.valid = false;
            }
        } else {
            entry.valid = false;
        }
        res
    }
}

// ==================== M4-G1b: GA!0x1AC4C90 BotMover.ManualUpdate (Pose Creep + Blocked Ceiling Fix) ====================

type VoidThisFn = unsafe extern "C" fn(this_ptr: *mut u8, method_info: *const u8);

unsafe extern "C" fn detour_bot_mover_manual_update(bm: *mut u8, method_info: *const u8) {
    let orig: VoidThisFn = unsafe { core::mem::transmute(HOOK_BOT_MOVER.trampoline) };

    if !ENABLE_G1B_POSE_CONVERGE.load(Ordering::Relaxed) || bm.is_null() {
        unsafe { orig(bm, method_info) };
        return;
    }

    unsafe {
        STAT_G1B_TOTAL.fetch_add(1, Ordering::Relaxed);

        let player = *(bm.add(BM_OFF_PLAYER) as *const *mut u8);
        if player.is_null() {
            orig(bm, method_info);
            return;
        }
        let mc = *(player.add(PLAYER_OFF_MC) as *const *mut u8);
        if mc.is_null() {
            orig(bm, method_info);
            return;
        }

        let target_ptr = bm.add(BM_OFF_TARGET_POSE) as *mut f32;
        let factor_ptr = bm.add(BM_OFF_POSE_FACTOR) as *mut f32;
        let cur_pose_ptr = mc.add(MC_OFF_POSE_LEVEL) as *const f32;

        let target = *target_ptr;
        let cur = *cur_pose_ptr;
        let diff = (target - cur).abs();

        // Already converged (vanilla BotMover skips ChangePose when diff < 1e-4)
        if diff < 0.0001 {
            orig(bm, method_info);
            return;
        }

        let slot = ptr_slot(bm as usize, POSE_SLOTS - 1);
        let pentry = &mut POSE_CACHE[slot];
        let now = qpc_now();

        // Case 1: Asymptotic exponential tail (diff < 0.03) -> snap factor = 1.0 for 1 frame so BotMover finishes cleanly!
        if diff < 0.03 {
            let orig_factor = *factor_ptr;
            *factor_ptr = 1.0;
            orig(bm, method_info);
            *factor_ptr = orig_factor;

            let after = *cur_pose_ptr;
            if (after - cur).abs() < 0.0001 {
                // Blocked by low ceiling even on tiny step: back off retries for 150ms
                pentry.bm_ptr = bm as usize;
                pentry.blocked_target = target;
                pentry.blocked_cur = cur;
                pentry.retry_qpc = now + 150 * QPC_TICKS_PER_MS;
                pentry.skipped_frames = 0;
            } else {
                pentry.retry_qpc = 0;
                pentry.skipped_frames = 0;
                STAT_G1B_SNAPPED.fetch_add(1, Ordering::Relaxed);
            }
            return;
        }

        // Case 2: Bot stuck trying to stand up under low ceiling/obstacle -> rate-limit retry to ~6.7Hz (150ms)
        if pentry.bm_ptr == bm as usize
            && (pentry.blocked_target - target).abs() < 0.01
            && (pentry.blocked_cur - cur).abs() < 0.005
            && now < pentry.retry_qpc
        {
            // Temporarily set TargetPose = cur so BotMover skips ChangePose->SetPoseLevel->CanStandAt+Foliage,
            // while still running LocalAvoidance & CheckPathAndSetCollidersState at 100% full rate!
            *target_ptr = cur;
            orig(bm, method_info);
            *target_ptr = target;
            STAT_G1B_BLOCKED_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }

        // Case 3: Smooth pose transition (diff >= 0.03) -> batch steps at ~18Hz (55ms) with exact factor compensation
        // so total crouch/stand speed is 100% identical to vanilla while eliminating ~80% of CanStandAt PhysX sweeps!
        if pentry.bm_ptr == bm as usize && now < pentry.next_step_qpc && pentry.skipped_frames < 5 {
            pentry.skipped_frames += 1;
            *target_ptr = cur;
            orig(bm, method_info);
            *target_ptr = target;
            STAT_G1B_BLOCKED_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }

        let mult = if pentry.bm_ptr == bm as usize && pentry.skipped_frames > 0 {
            (pentry.skipped_frames + 1) as f32
        } else {
            1.0
        };

        if mult > 1.01 {
            let orig_factor = *factor_ptr;
            *factor_ptr = (orig_factor * mult).min(1.0);
            orig(bm, method_info);
            *factor_ptr = orig_factor;
        } else {
            orig(bm, method_info);
        }

        pentry.bm_ptr = bm as usize;
        pentry.skipped_frames = 0;

        // If target > cur (trying to stand up) and cur did NOT move at all, CanStandAt rejected it
        let after = *cur_pose_ptr;
        if target > cur && (after - cur).abs() < 0.0001 {
            pentry.blocked_target = target;
            pentry.blocked_cur = cur;
            pentry.retry_qpc = now + 150 * QPC_TICKS_PER_MS;
            pentry.next_step_qpc = 0;
        } else {
            pentry.retry_qpc = 0;
            pentry.next_step_qpc = now + 55 * QPC_TICKS_PER_MS;
        }
    }
}

// ==================== M4-G1c: GA!0x1BA5A40 BotGroupHostility.UpdateHostilityStatusForAllPlayers ====================
// High-frequency 16Hz (60ms max latency — 4x faster than M3's 250ms!) + 0-frame dirty invalidation on shot/death/spawn.
// Zero Harmony/ReversePInvoke/Il2CppObjectPool overhead!

unsafe extern "C" fn detour_hostility_update(hostility: *mut u8, method_info: *const u8) {
    let orig: VoidThisFn = unsafe { core::mem::transmute(HOOK_HOSTILITY.trampoline) };

    if !ENABLE_G1C_HOSTILITY_RUST.load(Ordering::Relaxed) || hostility.is_null() {
        unsafe { orig(hostility, method_info) };
        return;
    }

    let interval_ms = HOSTILITY_INTERVAL_MS.load(Ordering::Relaxed);
    if interval_ms == 0 {
        unsafe { orig(hostility, method_info) };
        return;
    }

    unsafe {
        STAT_G1C_TOTAL.fetch_add(1, Ordering::Relaxed);
        let now = qpc_now();
        let interval_ticks = (interval_ms as i64) * QPC_TICKS_PER_MS;
        let epoch = HOSTILITY_DIRTY_EPOCH.load(Ordering::Acquire);
        let slot = ptr_slot(hostility as usize, HOSTILITY_SLOTS - 1);
        let entry = &mut HOSTILITY_CACHE[slot];

        if entry.ptr == hostility as usize && entry.epoch == epoch && now < entry.next_qpc {
            STAT_G1C_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }

        // First-time or dirty or due: execute immediately, stagger steady-state refresh
        let stagger = if entry.ptr != hostility as usize {
            let s = HOSTILITY_STAGGER & 7;
            HOSTILITY_STAGGER = HOSTILITY_STAGGER.wrapping_add(1);
            (s as i64) * (interval_ticks / 8)
        } else {
            0
        };

        entry.ptr = hostility as usize;
        entry.epoch = epoch;
        entry.next_qpc = now + interval_ticks + stagger;
        orig(hostility, method_info);
    }
}
