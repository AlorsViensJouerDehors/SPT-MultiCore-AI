use core::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::Mutex;

use crate::bsg_common::{
    GROUND_CACHE_MAX_AGE_MS, IN_RAID, MAIN_PLAYER_CC_PTR, MAIN_PLAYER_PTR, MC_OFF_FREEFALL_TIME,
    MC_OFF_IS_PRONE, MC_OFF_PLAYER, MC_OFF_POSE_LEVEL, MC_OFF_PREV_GROUND_RES, MC_OFF_PREV_POS,
    PLAYER_OFF_MC, Ray, RaycastHit, Vec3, is_ai_mc, is_ai_player, is_cc_t23, is_human_cc,
    is_player_non_t0, is_player_t23, now_qpc, ptr_slot, qpc_ticks_per_ms,
};
use crate::hook::{AtomicCodePatch, HookError, HookGroup, HookTransaction, RelaySlab, StubBuilder};
use crate::mc_engine::is_player_t3_arms_eligible;
use crate::sync_primitives::MainThreadCell;
use crate::unity_hooks::{clear_forced_implicit_sync, force_next_implicit_sync, mark_explicit_sync_completed};

// ==================== Verified GameAssembly.dll Physics RVAs (ALL ICF=1!) ====================
const RVA_GROUND_COLLISION_RAYCAST: usize = 0x0888A90; // EFT.MovementContext.GroundCollisionRaycast
const RVA_BOT_MOVER_MANUAL_UPDATE: usize = 0x1AC4C90;  // BotMover.ManualUpdate
const RVA_SIMPLE_CC_MOVE_MID: usize = 0x1D0AE90 + 0x03A5;     // GA!0x1D0B235
const RVA_SIMPLE_CC_MOVE_EPILOGUE: usize = 0x1D0AE90 + 0x050D; // GA!0x1D0B39D
const RVA_SIMPLE_CC_INIT_FLAG: usize = 0x75E0098;             // cmp [75E0098h], r14b
const RVA_EXTRUSION_REFRESH: usize = 0x1CF6EE0;        // ColliderExtrusion.RefreshNeighbours
const RVA_SIMPLE_CC_UPD_NEIGHBOURS: usize = 0x1D0CB80; // SimpleCharacterController.UpdateNeighboursColliders
const RVA_WEAPON_OVERLAPPING: usize = 0x077BB50;       // EFT.Player+FirearmController.WeaponOverlapping
const RVA_MC_CAN_STAND_AT: usize = 0x088ED00;          // EFT.MovementContext.CanStandAt
const RVA_FOLIAGE_RECALC: usize = 0x24EE880;           // EFT.FoliageIntersectionSystem.RecalculateLocalPoints
const RVA_DEPENETRATION_BUG: usize = 0x1D0E8F0;        // SimpleCharacterController.ResolveUnityDepenetrationBug (ICF=1)
const RVA_DEPENETRATION_DRAWRAY: usize = 0x1D0E8F0 + 0x0352; // GA!0x1D0EC42 call UnityEngine.Debug.DrawRay
const RVA_BALLISTICS_TICK: usize = 0x2507BA0;          // EFT.GameWorld.BallisticsTick
const RVA_ARMS_LATE_UPDATE: usize = 0x25F13E0;         // EFT.Player.ArmsLateUpdate

// Verified exact byte signatures (dumped directly from GameAssembly.dll)
const SIG_GROUND_RAYCAST: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x08];
const SIG_BOT_MOVER_UPDATE: [u8; 6] = [0x40, 0x53, 0x48, 0x83, 0xEC, 0x40];
const SIG_SIMPLE_CC_MOVE_MID: [u8; 7] = [0x44, 0x38, 0x35, 0x5C, 0x4E, 0x8D, 0x05]; // cmp [rip+0x58D4E5C], r14b
const SIG_EXTRUSION_REFRESH: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x10];
const SIG_SIMPLE_CC_UPD_NEIGHBOURS: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x18];
const SIG_WEAPON_OVERLAPPING: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x20];
const SIG_MC_CAN_STAND_AT: [u8; 9] = [0x40, 0x56, 0x48, 0x81, 0xEC, 0xF0, 0x00, 0x00, 0x00];
const SIG_FOLIAGE_RECALC: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x08];
const SIG_DEPENETRATION_BUG: [u8; 7] = [0x48, 0x8B, 0xC4, 0x48, 0x89, 0x58, 0x10];
const SIG_DEPENETRATION_DRAWRAY: [u8; 5] = [0xE8, 0x19, 0x34, 0x79, 0x03];
const NOP_5: [u8; 5] = [0x0F, 0x1F, 0x44, 0x00, 0x00];
const SIG_BALLISTICS_TICK: [u8; 6] = [0x40, 0x53, 0x48, 0x83, 0xEC, 0x30];
const SIG_ARMS_LATE_UPDATE: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x08];

// Verified field offsets
const BM_OFF_PLAYER: usize = 0x30;
const BM_OFF_POSE_FACTOR: usize = 0xA4;
const BM_OFF_TARGET_POSE: usize = 0x144;

const EXT_OFF_COLLIDER: usize = 0x20;
const EXT_OFF_CAST_HALO: usize = 0x28;
const EXT_OFF_NEIGHBOURS_ARR: usize = 0x30;
const EXT_OFF_NEIGHBOURS_CNT: usize = 0x38;
const EXT_OFF_CAST_RADIUS: usize = 0x3C;

const CC_OFF_CAST_HALO: usize = 0x3C;
const CC_ARR_OFF_COLLIDERS: usize = 0x10;
const CC_ARR_OFF_COUNT: usize = 0x20;

const FC_OFF_PLAYER: usize = 0x80;
const FC_OFF_OVERLAP: usize = 0xFC;

// ==================== Feature Gates ====================
pub static ENABLE_G1A_GROUND_RAY_CACHE: AtomicBool = AtomicBool::new(false);
pub static ENABLE_G1B_POSE_CONVERGE: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P102_CC_GROUNDED: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P105_PHYSICS_RUST: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P201_CANSTAND_FOLIAGE: AtomicBool = AtomicBool::new(false);
pub static ENABLE_V21_FAR_DEPENETRATION: AtomicBool = AtomicBool::new(false);
pub static ENABLE_V30_ARMS_LATE_THROTTLE: AtomicBool = AtomicBool::new(false);
pub static BALLISTICS_TICK_HOOKED: AtomicBool = AtomicBool::new(false);

// ==================== Telemetry ====================
pub static STAT_G1A_TOTAL: AtomicU64 = AtomicU64::new(0);
pub static STAT_G1A_HITS: AtomicU64 = AtomicU64::new(0);
pub static STAT_G1B_TOTAL: AtomicU64 = AtomicU64::new(0);
pub static STAT_G1B_SNAPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_G1B_BLOCKED_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P102_CC_RAY_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P105_EXT_HITS: AtomicU64 = AtomicU64::new(0);
pub static STAT_P105_CC_HITS: AtomicU64 = AtomicU64::new(0);
pub static STAT_P105_WPN_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P201_CANSTAND_HITS: AtomicU64 = AtomicU64::new(0);
pub static STAT_P201_FOLIAGE_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_V21_DEPENETRATION_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_V30_ARMS_LATE_SKIPPED: AtomicU64 = AtomicU64::new(0);

// ==================== Hooks & Trampolines (RAII HookGroup, ZERO static mut!) ====================
static INSTALLED_HOOKS: Mutex<Vec<HookGroup>> = Mutex::new(Vec::new());
static PATCH_DEPENETRATION_DRAWRAY: Mutex<AtomicCodePatch> = Mutex::new(AtomicCodePatch::empty());

static TRAMP_GROUND_RAYCAST: AtomicUsize = AtomicUsize::new(0);
static TRAMP_BOT_MOVER: AtomicUsize = AtomicUsize::new(0);
static TRAMP_EXTRUSION_REFRESH: AtomicUsize = AtomicUsize::new(0);
static TRAMP_SIMPLE_CC_NEIGHBOURS: AtomicUsize = AtomicUsize::new(0);
static TRAMP_WEAPON_OVERLAP: AtomicUsize = AtomicUsize::new(0);
static TRAMP_CAN_STAND_AT: AtomicUsize = AtomicUsize::new(0);
static TRAMP_FOLIAGE_RECALC: AtomicUsize = AtomicUsize::new(0);
static TRAMP_DEPENETRATION_BUG: AtomicUsize = AtomicUsize::new(0);
static TRAMP_BALLISTICS_TICK: AtomicUsize = AtomicUsize::new(0);
static TRAMP_ARMS_LATE_UPDATE: AtomicUsize = AtomicUsize::new(0);

// ==================== Fixed-Size Caches (Zero Heap Allocation, Main Thread Only) ====================
const GROUND_SLOTS: usize = 256;
#[derive(Clone, Copy)]
struct GroundCacheEntry {
    mc_ptr: usize,
    qpc_time: i64,
    origin: Vec3,
    hit: RaycastHit,
    valid: bool,
}
impl GroundCacheEntry {
    const fn empty() -> Self {
        Self {
            mc_ptr: 0,
            qpc_time: 0,
            origin: Vec3::ZERO,
            hit: RaycastHit {
                point: Vec3::ZERO,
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


const EXT_SLOTS: usize = 256;
#[derive(Clone, Copy)]
struct ExtrusionCacheEntry {
    ext_ptr: usize,
    col_ptr: usize,
    last_query_pos: Vec3,
    cached_base_radius: f32,
    query_radius: f32,
    effective_margin: f32,
    last_qpc: i64,
    retry_expand_qpc: i64,
    last_count: i32,
    capacity: i32,
    valid: bool,
}
impl ExtrusionCacheEntry {
    const fn empty() -> Self {
        Self {
            ext_ptr: 0,
            col_ptr: 0,
            last_query_pos: Vec3::ZERO,
            cached_base_radius: 0.0,
            query_radius: 0.0,
            effective_margin: 0.40,
            last_qpc: 0,
            retry_expand_qpc: 0,
            last_count: 0,
            capacity: 0,
            valid: false,
        }
    }
}


const CC_SLOTS: usize = 256;
#[derive(Clone, Copy)]
struct CcNeighbourCacheEntry {
    arr_ptr: usize,
    col_ptr: usize,
    last_desired: Vec3,
    extra_margin: f32,
    effective_margin: f32,
    last_qpc: i64,
    retry_expand_qpc: i64,
    last_count: i32,
    capacity: i32,
    valid: bool,
}
impl CcNeighbourCacheEntry {
    const fn empty() -> Self {
        Self {
            arr_ptr: 0,
            col_ptr: 0,
            last_desired: Vec3::ZERO,
            extra_margin: 0.0,
            effective_margin: 0.40,
            last_qpc: 0,
            retry_expand_qpc: 0,
            last_count: 0,
            capacity: 0,
            valid: false,
        }
    }
}


const STAND_SLOTS: usize = 128;
#[derive(Clone, Copy)]
struct CanStandEntry {
    mc_ptr: usize,
    pos: Vec3,
    last_qpc: i64,
    max_clear_h: f32,
    min_blocked_h: f32,
    has_clear: bool,
    has_blocked: bool,
}
impl CanStandEntry {
    const fn empty() -> Self {
        Self {
            mc_ptr: 0,
            pos: Vec3::ZERO,
            last_qpc: 0,
            max_clear_h: 0.0,
            min_blocked_h: 1.0,
            has_clear: false,
            has_blocked: false,
        }
    }
}


const FOLIAGE_SLOTS: usize = 128;
#[derive(Clone, Copy)]
struct FoliageCacheEntry {
    ptr: usize,
    last_qpc: i64,
}
impl FoliageCacheEntry {
    const fn empty() -> Self {
        Self { ptr: 0, last_qpc: 0 }
    }
}


const ARMS_LATE_SLOTS: usize = 256;
const ARMS_LATE_TOMBSTONE: usize = 1;
#[derive(Clone, Copy)]
struct ArmsLateAccumEntry {
    ptr: usize,
    last_flush_qpc: i64,
    accum_dt: f32,
}
impl ArmsLateAccumEntry {
    const fn empty() -> Self {
        Self { ptr: 0, last_flush_qpc: 0, accum_dt: 0.0 }
    }
}
struct PhysicsCaches {
    ground: [GroundCacheEntry; GROUND_SLOTS],
    pose: [PoseBlockEntry; POSE_SLOTS],
    ext: [ExtrusionCacheEntry; EXT_SLOTS],
    cc: [CcNeighbourCacheEntry; CC_SLOTS],
    stand: [CanStandEntry; STAND_SLOTS],
    foliage: [FoliageCacheEntry; FOLIAGE_SLOTS],
    arms_late: [ArmsLateAccumEntry; ARMS_LATE_SLOTS],
}

impl PhysicsCaches {
    const fn new() -> Self {
        Self {
            ground: [GroundCacheEntry::empty(); GROUND_SLOTS],
            pose: [PoseBlockEntry::empty(); POSE_SLOTS],
            ext: [ExtrusionCacheEntry::empty(); EXT_SLOTS],
            cc: [CcNeighbourCacheEntry::empty(); CC_SLOTS],
            stand: [CanStandEntry::empty(); STAND_SLOTS],
            foliage: [FoliageCacheEntry::empty(); FOLIAGE_SLOTS],
            arms_late: [ArmsLateAccumEntry::empty(); ARMS_LATE_SLOTS],
        }
    }

    fn reset(&mut self) {
        self.ground = [GroundCacheEntry::empty(); GROUND_SLOTS];
        self.pose = [PoseBlockEntry::empty(); POSE_SLOTS];
        self.ext = [ExtrusionCacheEntry::empty(); EXT_SLOTS];
        self.cc = [CcNeighbourCacheEntry::empty(); CC_SLOTS];
        self.stand = [CanStandEntry::empty(); STAND_SLOTS];
        self.foliage = [FoliageCacheEntry::empty(); FOLIAGE_SLOTS];
        self.arms_late = [ArmsLateAccumEntry::empty(); ARMS_LATE_SLOTS];
    }

    #[inline]
    fn find_arms_slot_existing(&self, ptr: usize) -> Option<usize> {
        let start = ptr_slot(ptr, ARMS_LATE_SLOTS - 1);
        for step in 0..ARMS_LATE_SLOTS {
            let idx = (start + step) & (ARMS_LATE_SLOTS - 1);
            let p = self.arms_late[idx].ptr;
            if p == ptr {
                return Some(idx);
            }
            if p == 0 {
                return None;
            }
        }
        None
    }

    #[inline]
    fn find_or_alloc_arms_slot(&mut self, ptr: usize, now: i64, stale_ticks: i64) -> usize {
        let start = ptr_slot(ptr, ARMS_LATE_SLOTS - 1);
        let mut first_reusable: Option<usize> = None;
        for step in 0..ARMS_LATE_SLOTS {
            let idx = (start + step) & (ARMS_LATE_SLOTS - 1);
            let e = &self.arms_late[idx];
            if e.ptr == ptr {
                return idx;
            }
            if e.ptr == 0 {
                let target = first_reusable.unwrap_or(idx);
                self.arms_late[target] = ArmsLateAccumEntry {
                    ptr,
                    last_flush_qpc: 0,
                    accum_dt: 0.0,
                };
                return target;
            }
            if first_reusable.is_none()
                && (e.ptr == ARMS_LATE_TOMBSTONE || now.saturating_sub(e.last_flush_qpc) > stale_ticks)
            {
                first_reusable = Some(idx);
            }
        }
        let target = first_reusable.unwrap_or(start);
        self.arms_late[target] = ArmsLateAccumEntry {
            ptr,
            last_flush_qpc: 0,
            accum_dt: 0.0,
        };
        target
    }

    #[inline]
    fn clear_arms_player(&mut self, ptr: usize) {
        if let Some(slot) = self.find_arms_slot_existing(ptr) {
            self.arms_late[slot] = ArmsLateAccumEntry {
                ptr: ARMS_LATE_TOMBSTONE,
                last_flush_qpc: 0,
                accum_dt: 0.0,
            };
        }
    }
}

static PHYSICS_CACHES: MainThreadCell<PhysicsCaches> = MainThreadCell::new(PhysicsCaches::new());

pub fn clear_player_arms_accum(ptr: usize) {
    if ptr < 0x10000 {
        return;
    }
    unsafe {
        PHYSICS_CACHES.with_mut(|c| c.clear_arms_player(ptr));
    }
}

// ==================== Install / Uninstall / Reset ====================

unsafe fn install_single(
    groups: &mut Vec<HookGroup>,
    slab: &RelaySlab,
    target: usize,
    detour: usize,
    sig: &[u8],
    tramp_slot: &AtomicUsize,
) -> bool {
    let mut tx = HookTransaction::new();
    match unsafe { tx.install_inline(slab, target, detour, sig) } {
        Ok(tramp) => {
            tramp_slot.store(tramp, Ordering::Release);
            groups.push(tx.commit());
            true
        }
        Err(_) => false,
    }
}

pub unsafe fn install_all(ga_base: usize, slab: &RelaySlab) -> u64 {
    let mut mask: u64 = 0;
    let mut groups: Vec<HookGroup> = Vec::new();

    // Bit 4: M4-G1a GroundCollisionRaycast
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_GROUND_COLLISION_RAYCAST,
            detour_ground_raycast as *const () as usize,
            &SIG_GROUND_RAYCAST,
            &TRAMP_GROUND_RAYCAST,
        )
    } {
        mask |= 1u64 << 4;
    }

    // Bit 5: M4-G1b BotMover.ManualUpdate (with S0-1 <0.0001 epsilon fix!)
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_BOT_MOVER_MANUAL_UPDATE,
            detour_bot_mover_manual_update as *const () as usize,
            &SIG_BOT_MOVER_UPDATE,
            &TRAMP_BOT_MOVER,
        )
    } {
        mask |= 1u64 << 5;
    }

    // Bit 7: V2 P1-02 SimpleCharacterController.Move `_isGrounded (+0xD8)` mid-function short-circuit
    if let Ok(g) = unsafe { install_p102_mid_stub(ga_base, slab) } {
        groups.push(g);
        mask |= 1u64 << 7;
    }

    // Bit 11: V2 P1-05 M3c/M3f zero-bridge Rust physics hooks (transactional 3-hook group)
    let p105_res = (|| -> Result<HookGroup, HookError> {
        let mut tx = HookTransaction::new();
        let t1 = unsafe {
            tx.install_inline(
                slab,
                ga_base + RVA_EXTRUSION_REFRESH,
                detour_extrusion_refresh as *const () as usize,
                &SIG_EXTRUSION_REFRESH,
            )?
        };
        let t2 = unsafe {
            tx.install_inline(
                slab,
                ga_base + RVA_SIMPLE_CC_UPD_NEIGHBOURS,
                detour_simple_cc_update_neighbours as *const () as usize,
                &SIG_SIMPLE_CC_UPD_NEIGHBOURS,
            )?
        };
        let t3 = unsafe {
            tx.install_inline(
                slab,
                ga_base + RVA_WEAPON_OVERLAPPING,
                detour_weapon_overlapping as *const () as usize,
                &SIG_WEAPON_OVERLAPPING,
            )?
        };
        TRAMP_EXTRUSION_REFRESH.store(t1, Ordering::Release);
        TRAMP_SIMPLE_CC_NEIGHBOURS.store(t2, Ordering::Release);
        TRAMP_WEAPON_OVERLAP.store(t3, Ordering::Release);
        Ok(tx.commit())
    })();
    if let Ok(g) = p105_res {
        groups.push(g);
        mask |= 1u64 << 11;
    }

    // Bit 12: V2 P2-01 MovementContext.CanStandAt + FoliageIntersectionSystem.RecalculateLocalPoints
    let mut p201_ok = false;
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_MC_CAN_STAND_AT,
            detour_can_stand_at as *const () as usize,
            &SIG_MC_CAN_STAND_AT,
            &TRAMP_CAN_STAND_AT,
        )
    } {
        p201_ok = true;
    }
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_FOLIAGE_RECALC,
            detour_foliage_recalc as *const () as usize,
            &SIG_FOLIAGE_RECALC,
            &TRAMP_FOLIAGE_RECALC,
        )
    } {
        p201_ok = true;
    }
    if p201_ok {
        mask |= 1u64 << 12;
    }

    // P1-01 boundary triggers (BallisticsTick + MainPlayer.ArmsLateUpdate): lightweight flag setters
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_BALLISTICS_TICK,
            detour_ballistics_tick as *const () as usize,
            &SIG_BALLISTICS_TICK,
            &TRAMP_BALLISTICS_TICK,
        )
    } {
        BALLISTICS_TICK_HOOKED.store(true, Ordering::SeqCst);
    } else {
        BALLISTICS_TICK_HOOKED.store(false, Ordering::SeqCst);
    }
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_ARMS_LATE_UPDATE,
            detour_arms_late_update as *const () as usize,
            &SIG_ARMS_LATE_UPDATE,
            &TRAMP_ARMS_LATE_UPDATE,
        )
    } {
        // Bit 40: V3-ARMS T3 offscreen non-combat AI ArmsLateUpdate 10Hz delta-accumulated throttle
        mask |= 1u64 << 40;
    }

    // Bit 26 (part 1): P1-06 Debug.DrawRay 5B NOP in ResolveUnityDepenetrationBug
    if let Ok(p) = unsafe {
        AtomicCodePatch::verify(
            ga_base + RVA_DEPENETRATION_DRAWRAY,
            &SIG_DEPENETRATION_DRAWRAY,
            &NOP_5,
        )
    } {
        if let Ok(mut guard) = PATCH_DEPENETRATION_DRAWRAY.lock() {
            *guard = p;
        }
        mask |= 1u64 << 26;
    }

    // Bit 28: v2.1 ResolveUnityDepenetrationBug far T2/T3 AI skip (GA!0x1D0E8F0)
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_DEPENETRATION_BUG,
            detour_depenetration_bug as *const () as usize,
            &SIG_DEPENETRATION_BUG,
            &TRAMP_DEPENETRATION_BUG,
        )
    } {
        mask |= 1u64 << 28;
    }

    if let Ok(mut guard) = INSTALLED_HOOKS.lock() {
        *guard = groups;
    }
    mask
}

pub unsafe fn set_debug_drawray_nop(enable: bool) -> bool {
    match PATCH_DEPENETRATION_DRAWRAY.lock() {
        Ok(mut guard) => unsafe { guard.set_active(enable) },
        Err(_) => false,
    }
}

pub unsafe fn uninstall_all() {
    ENABLE_G1A_GROUND_RAY_CACHE.store(false, Ordering::SeqCst);
    ENABLE_G1B_POSE_CONVERGE.store(false, Ordering::SeqCst);
    ENABLE_P102_CC_GROUNDED.store(false, Ordering::SeqCst);
    ENABLE_P105_PHYSICS_RUST.store(false, Ordering::SeqCst);
    ENABLE_P201_CANSTAND_FOLIAGE.store(false, Ordering::SeqCst);
    ENABLE_V21_FAR_DEPENETRATION.store(false, Ordering::SeqCst);
    ENABLE_V30_ARMS_LATE_THROTTLE.store(false, Ordering::SeqCst);
    BALLISTICS_TICK_HOOKED.store(false, Ordering::SeqCst);
    if let Ok(mut guard) = PATCH_DEPENETRATION_DRAWRAY.lock() {
        let _ = unsafe { guard.set_active(false) };
    }
    if let Ok(mut guard) = INSTALLED_HOOKS.lock() {
        guard.clear();
    }
}

pub unsafe fn reset_caches() {
    unsafe {
        PHYSICS_CACHES.with_mut(|c| c.reset());
    }
}

// ==================== V2 P1-02: SimpleCharacterController.Move `_isGrounded` Mid-Stub ====================
// Verified exact machine code at GA!0x1D0B235 (+0x03A5): `44 38 35 5C 4E 8D 05` (`cmp [ga+0x75E0098], r14b`).
// Register liveness verified: `rax` is dead at +0x03A5 (both incoming paths overwrite rax before reading it).
// When ENABLE_P102_CC_GROUNDED != 0 && [rbx+0xD8] (_isGrounded) != 0:
//   writes [rbx+0xD9] (_isAbsoluteGrounded) = 1, increments STAT_P102_CC_RAY_SKIPPED, jumps directly to epilogue +0x050D!
// Otherwise executes exact relocated `cmp byte ptr [ga+0x75E0098], r14b` (preserving RFLAGS!) and jumps to +0x03AC.
unsafe fn install_p102_mid_stub(ga_base: usize, slab: &RelaySlab) -> Result<HookGroup, HookError> {
    let target = ga_base + RVA_SIMPLE_CC_MOVE_MID;
    let resume_orig = (target + SIG_SIMPLE_CC_MOVE_MID.len()) as u64; // +0x03AC
    let epilogue = (ga_base + RVA_SIMPLE_CC_MOVE_EPILOGUE) as u64;    // +0x050D
    let init_flag_addr = (ga_base + RVA_SIMPLE_CC_INIT_FLAG) as u64;
    let enable_addr = &ENABLE_P102_CC_GROUNDED as *const AtomicBool as u64;
    let stat_addr = &STAT_P102_CC_RAY_SKIPPED as *const AtomicU64 as u64;

    let mut sb = StubBuilder::new();
    // mov rax, enable_addr; cmp byte ptr [rax], 0; je orig
    sb.emit_mov_rax_u64(enable_addr);
    sb.push(&[0x80, 0x38, 0x00, 0x74, 0x00]);
    let je_orig_1 = sb.pos() - 1;

    // cmp byte ptr [rbx + 0xD8], 0; je orig
    sb.push(&[0x80, 0xBB, 0xD8, 0x00, 0x00, 0x00, 0x00, 0x74, 0x00]);
    let je_orig_2 = sb.pos() - 1;

    // mov byte ptr [rbx + 0xD9], 1
    sb.push(&[0xC6, 0x83, 0xD9, 0x00, 0x00, 0x00, 0x01]);
    // mov rax, stat_addr; inc qword ptr [rax]
    sb.emit_mov_rax_u64(stat_addr);
    sb.push(&[0x48, 0xFF, 0x00]);
    // jmp epilogue (+0x050D)
    sb.emit_abs_jmp(epilogue);

    let orig_lbl = sb.pos();
    sb.patch_rel8(je_orig_1, orig_lbl);
    sb.patch_rel8(je_orig_2, orig_lbl);

    // Original relocated instruction: mov rax, init_flag_addr; cmp byte ptr [rax], r14b (44 38 30)
    // Note: `jmp [rip+0]` does NOT modify RFLAGS, so ZF from `cmp` arrives intact at +0x03BF `jne`!
    sb.emit_mov_rax_u64(init_flag_addr);
    sb.push(&[0x44, 0x38, 0x30]);
    sb.emit_abs_jmp(resume_orig);

    let mut tx = HookTransaction::new();
    unsafe { tx.install_mid_stub(slab, target, &SIG_SIMPLE_CC_MOVE_MID, sb.as_slice())? };
    Ok(tx.commit())
}

// ==================== P1-01 Boundary Sync Triggers ====================

type FloatMethodFn = unsafe extern "C" fn(*mut u8, f32, *const u8);

unsafe extern "C" fn detour_ballistics_tick(gw: *mut u8, dt: f32, method: *const u8) {
    force_next_implicit_sync();
    let orig: FloatMethodFn = unsafe { core::mem::transmute(TRAMP_BALLISTICS_TICK.load(Ordering::Acquire)) };
    unsafe { orig(gw, dt, method) };
    // v2.5 fix: disarm immediately after BallisticsTick returns so 0-bullet frames never leak
    // an armed force-sync to downstream Raycast / CanStandAt / MgBelt queries!
    clear_forced_implicit_sync();
}

unsafe extern "C" fn detour_arms_late_update(player: *mut u8, dt: f32, method: *const u8) {
    let orig: FloatMethodFn = unsafe { core::mem::transmute(TRAMP_ARMS_LATE_UPDATE.load(Ordering::Acquire)) };
    let ptr = player as usize;
    let main_ptr = MAIN_PLAYER_PTR.load(Ordering::Relaxed);
    let is_main = main_ptr != 0 && ptr == main_ptr;

    // Bit 40 (V3-ARMS): Only throttle T3 offscreen non-combat AI at 10Hz (100ms) with exact dt accumulation.
    // MainPlayer, remote humans, T0/T1/T2 visible AI, and combat/shooting AI ALWAYS execute at 100% vanilla rate!
    if !is_main && ptr >= 0x10000 && ENABLE_V30_ARMS_LATE_THROTTLE.load(Ordering::Relaxed) && IN_RAID.load(Ordering::Relaxed) {
        enum ArmsAction {
            Skip,
            Flush(f32),
            Vanilla,
        }
        let action = unsafe {
            if is_player_t3_arms_eligible(ptr) {
                let now = now_qpc();
                let ticks_ms = qpc_ticks_per_ms();
                let interval = 100 * ticks_ms; // 10 Hz
                PHYSICS_CACHES.with_mut(|c| {
                    let slot = c.find_or_alloc_arms_slot(ptr, now, 2000 * ticks_ms);
                    let e = &mut c.arms_late[slot];
                    if e.last_flush_qpc != 0 && now.saturating_sub(e.last_flush_qpc) < interval {
                        e.accum_dt = (e.accum_dt + dt).min(0.20);
                        ArmsAction::Skip
                    } else {
                        let flush_dt = if e.last_flush_qpc != 0 { (e.accum_dt + dt).min(0.20) } else { dt };
                        e.last_flush_qpc = now;
                        e.accum_dt = 0.0;
                        ArmsAction::Flush(flush_dt)
                    }
                })
            } else {
                PHYSICS_CACHES.with_mut(|c| {
                    if let Some(slot) = c.find_arms_slot_existing(ptr) {
                        let e = &mut c.arms_late[slot];
                        let pending = e.accum_dt;
                        e.ptr = ARMS_LATE_TOMBSTONE;
                        e.accum_dt = 0.0;
                        e.last_flush_qpc = 0;
                        if pending > 0.0 {
                            return ArmsAction::Flush((pending + dt).min(0.20));
                        }
                    }
                    ArmsAction::Vanilla
                })
            }
        };
        match action {
            ArmsAction::Skip => {
                STAT_V30_ARMS_LATE_SKIPPED.fetch_add(1, Ordering::Relaxed);
                return;
            }
            ArmsAction::Flush(flush_dt) => {
                unsafe { orig(player, flush_dt, method) };
                return;
            }
            ArmsAction::Vanilla => {}
        }
    }

    unsafe { orig(player, dt, method) };
    // v2.1: MainPlayer.ArmsLateUpdate calls explicit `Simulation.SyncTransforms` (`UP!0xCF3650`),
    // so mark the frame sync completed to eliminate redundant trailing implicit syncs!
    // On Fika-Headless, MAIN_PLAYER_PTR stays 0 so remote players never falsely suppress sync.
    if is_main {
        mark_explicit_sync_completed();
    }
}

// ==================== v2.1 Bit 28: GA!0x1D0E8F0 SimpleCC.ResolveUnityDepenetrationBug ====================
// Verified Win64 ABI: rcx = hidden *mut Vec3, rdx = SimpleCC*, r8 = *const Vec3 point, r9 = MethodInfo*; returns rcx.
// For far/offscreen T2/T3 AI only (NEVER MainPlayer, NEVER T0/T1!), returns *point immediately without extra RaycastNonAlloc.

type DepenetrationBugFn = unsafe extern "C" fn(*mut Vec3, *mut u8, *const Vec3, *const u8) -> *mut Vec3;

unsafe extern "C" fn detour_depenetration_bug(
    ret_out: *mut Vec3,
    cc: *mut u8,
    point: *const Vec3,
    method: *const u8,
) -> *mut Vec3 {
    if ENABLE_V21_FAR_DEPENETRATION.load(Ordering::Relaxed)
        && !ret_out.is_null()
        && !point.is_null()
        && is_cc_t23(cc as usize)
    {
        unsafe { *ret_out = *point };
        STAT_V21_DEPENETRATION_SKIPPED.fetch_add(1, Ordering::Relaxed);
        return ret_out;
    }
    let orig: DepenetrationBugFn = unsafe { core::mem::transmute(TRAMP_DEPENETRATION_BUG.load(Ordering::Acquire)) };
    unsafe { orig(ret_out, cc, point, method) }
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
    let orig: GroundRaycastFn = unsafe { core::mem::transmute(TRAMP_GROUND_RAYCAST.load(Ordering::Acquire)) };

    if !ENABLE_G1A_GROUND_RAY_CACHE.load(Ordering::Relaxed)
        || mc.is_null()
        || ray.is_null()
        || out_hit.is_null()
    {
        return unsafe { orig(mc, ray, ground_dist, add_search, delta_time, out_hit, method_info) };
    }

    unsafe {
        if !is_ai_mc(mc) {
            return orig(mc, ray, ground_dist, add_search, delta_time, out_hit, method_info);
        }

        STAT_G1A_TOTAL.fetch_add(1, Ordering::Relaxed);

        let prev_grounded = *mc.add(MC_OFF_PREV_GROUND_RES) != 0;
        let freefall = *(mc.add(MC_OFF_FREEFALL_TIME) as *const f32);
        let r = *ray;
        let req_dist = ground_dist + add_search;

        let slot = ptr_slot(mc as usize, GROUND_SLOTS - 1);
        let now = now_qpc();
        let player_ptr = *(mc.add(MC_OFF_PLAYER) as *const usize);
        let is_t23 = is_player_t23(player_ptr);
        let base_age_ms = GROUND_CACHE_MAX_AGE_MS.load(Ordering::Relaxed) as i64;
        let ticks_ms = qpc_ticks_per_ms();

        let cached_hit = PHYSICS_CACHES.with_ref(|c| {
            let entry = &c.ground[slot];
            let is_far_flat = is_t23 && entry.hit.normal.y > 0.94;
            let max_age_ticks = (if is_far_flat { (base_age_ms * 2).min(180) } else { base_age_ms }) * ticks_ms;
            let max_xz_sq = if is_far_flat { 0.0484f32 } else { 0.0196f32 }; // 0.22m far T2/T3 vs 0.14m close T0/T1
            let max_dy = if is_far_flat { 0.055f32 } else { 0.035f32 };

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
                if (dx * dx + dz * dz) <= max_xz_sq && dy.abs() <= max_dy && req_dist >= adj_dist + 0.04 {
                    let mut h = entry.hit;
                    h.distance = adj_dist;
                    h.point.x = r.origin.x;
                    h.point.z = r.origin.z;
                    return Some(h);
                }
            }
            None
        });
        if let Some(h) = cached_hit {
            *out_hit = h;
            STAT_G1A_HITS.fetch_add(1, Ordering::Relaxed);
            return 1;
        }

        let res = orig(mc, ray, ground_dist, add_search, delta_time, out_hit, method_info);
        let h = if res != 0 { Some(*out_hit) } else { None };
        PHYSICS_CACHES.with_mut(|c| {
            let entry = &mut c.ground[slot];
            if let Some(hit) = h {
                if hit.normal.y > 0.90 && hit.collider_id != 0 && r.direction.y < -0.98 {
                    entry.mc_ptr = mc as usize;
                    entry.qpc_time = now;
                    entry.origin = r.origin;
                    entry.hit = hit;
                    entry.valid = true;
                } else {
                    entry.valid = false;
                }
            } else {
                entry.valid = false;
            }
        });
        res
    }
}

// ==================== M4-G1b (Fixed S0-1): GA!0x1AC4C90 BotMover.ManualUpdate ====================
// S0-1 BUG FIX: Vanilla constant GA!0x6A1E928 is float.Epsilon (1.4e-45f), NOT 1e-4!
// Previously `if diff < 0.0001 { orig(); return; }` leaked 900-frame Zeno decay & 0.9999997f ULP loops!
// Now when `0 < diff < 0.002`, we temporarily mask `TargetPose = cur` so ChangePose/CanStandAt/Foliage
// are 100% skipped while LocalAvoidance & path checks still execute at full rate!

type VoidThisFn = unsafe extern "C" fn(this_ptr: *mut u8, method_info: *const u8);

unsafe extern "C" fn detour_bot_mover_manual_update(bm: *mut u8, method_info: *const u8) {
    let orig: VoidThisFn = unsafe { core::mem::transmute(TRAMP_BOT_MOVER.load(Ordering::Acquire)) };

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

        // Exact IEEE-754 zero: vanilla skips ChangePose naturally
        if diff == 0.0 {
            orig(bm, method_info);
            return;
        }

        // S0-1 FIX: Sub-millimeter epsilon tail (diff < 0.002) -> mask TargetPose = cur to kill
        // vanilla's 980-frame float.Epsilon Zeno decay & ULP stand-up loop!
        if diff < 0.002 {
            *target_ptr = cur;
            orig(bm, method_info);
            *target_ptr = target;
            STAT_G1B_SNAPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }

        let slot = ptr_slot(bm as usize, POSE_SLOTS - 1);
        let now = now_qpc();
        let ticks_ms = qpc_ticks_per_ms();

        // Case 1: Small tail (0.002..0.03) -> snap in 1 frame with factor = 1.0
        if diff < 0.03 {
            let orig_factor = *factor_ptr;
            *factor_ptr = 1.0;
            orig(bm, method_info);
            *factor_ptr = orig_factor;

            let after = *cur_pose_ptr;
            let blocked = (after - cur).abs() < 0.0001;
            PHYSICS_CACHES.with_mut(|c| {
                let pentry = &mut c.pose[slot];
                if blocked {
                    pentry.bm_ptr = bm as usize;
                    pentry.blocked_target = target;
                    pentry.blocked_cur = cur;
                    pentry.retry_qpc = now + 150 * ticks_ms;
                    pentry.skipped_frames = 0;
                } else {
                    pentry.retry_qpc = 0;
                    pentry.skipped_frames = 0;
                }
            });
            if !blocked {
                STAT_G1B_SNAPPED.fetch_add(1, Ordering::Relaxed);
            }
            return;
        }

        // Cases 2 & 3: Check blocked retry / normal transition batching (borrow released before orig!)
        enum PoseDecision {
            MaskSkip,
            Step(f32),
        }
        let decision = PHYSICS_CACHES.with_mut(|c| {
            let pentry = &mut c.pose[slot];
            // Case 2: Blocked under low ceiling -> rate-limit retries to 6.7Hz (150ms)
            if pentry.bm_ptr == bm as usize
                && (pentry.blocked_target - target).abs() < 0.01
                && (pentry.blocked_cur - cur).abs() < 0.005
                && now < pentry.retry_qpc
            {
                return PoseDecision::MaskSkip;
            }
            // Case 3: Normal pose transition -> batch at ~18Hz (55ms) with exact factor compensation
            if pentry.bm_ptr == bm as usize && now < pentry.next_step_qpc && pentry.skipped_frames < 5 {
                pentry.skipped_frames += 1;
                return PoseDecision::MaskSkip;
            }
            let mult = if pentry.bm_ptr == bm as usize && pentry.skipped_frames > 0 {
                (pentry.skipped_frames + 1) as f32
            } else {
                1.0
            };
            PoseDecision::Step(mult)
        });

        let mult = match decision {
            PoseDecision::MaskSkip => {
                *target_ptr = cur;
                orig(bm, method_info);
                *target_ptr = target;
                STAT_G1B_BLOCKED_SKIPPED.fetch_add(1, Ordering::Relaxed);
                return;
            }
            PoseDecision::Step(m) => m,
        };

        if mult > 1.01 {
            let orig_factor = *factor_ptr;
            *factor_ptr = (orig_factor * mult).min(1.0);
            orig(bm, method_info);
            *factor_ptr = orig_factor;
        } else {
            orig(bm, method_info);
        }

        let after = *cur_pose_ptr;
        PHYSICS_CACHES.with_mut(|c| {
            let pentry = &mut c.pose[slot];
            pentry.bm_ptr = bm as usize;
            pentry.skipped_frames = 0;
            if target > cur && (after - cur).abs() < 0.0001 {
                pentry.blocked_target = target;
                pentry.blocked_cur = cur;
                pentry.retry_qpc = now + 150 * ticks_ms;
                pentry.next_step_qpc = 0;
            } else {
                pentry.retry_qpc = 0;
                pentry.next_step_qpc = now + 55 * ticks_ms;
            }
        });
    }
}

// ==================== V2 P1-05a: GA!0x1CF6EE0 ColliderExtrusion.RefreshNeighbours ====================

type ExtrusionRefreshFn = unsafe extern "C" fn(*mut u8, *const Vec3, *const Vec3, *const u8);

unsafe extern "C" fn detour_extrusion_refresh(
    ext: *mut u8,
    pos: *const Vec3,
    motion: *const Vec3,
    method: *const u8,
) {
    let orig: ExtrusionRefreshFn = unsafe { core::mem::transmute(TRAMP_EXTRUSION_REFRESH.load(Ordering::Acquire)) };

    if !ENABLE_P105_PHYSICS_RUST.load(Ordering::Relaxed)
        || ext.is_null()
        || pos.is_null()
        || motion.is_null()
    {
        unsafe { orig(ext, pos, motion, method) };
        return;
    }

    unsafe {
        let col = *(ext.add(EXT_OFF_COLLIDER) as *const usize);
        let arr = *(ext.add(EXT_OFF_NEIGHBOURS_ARR) as *const usize);
        if col < 0x10000 || arr < 0x10000 {
            orig(ext, pos, motion, method);
            return;
        }
        let capacity = *((arr + 0x18) as *const i32);
        if capacity <= 0 {
            orig(ext, pos, motion, method);
            return;
        }

        let p = *pos;
        let m = *motion;
        let query_pos = Vec3 {
            x: p.x + m.x * 0.5,
            y: p.y + m.y * 0.5,
            z: p.z + m.z * 0.5,
        };
        let half_motion = (m.x * m.x + m.y * m.y + m.z * m.z).sqrt() * 0.5;

        let now = now_qpc();
        let ticks_ms = qpc_ticks_per_ms();
        let max_age_ticks = 100 * ticks_ms; // 100ms
        let slot = ptr_slot(ext as usize, EXT_SLOTS - 1);

        enum ExtProbe {
            Hit(f32, i32),
            Miss { margin: f32, prev_retry: i64 },
        }
        let probe = PHYSICS_CACHES.with_ref(|c| {
            let entry = &c.ext[slot];
            if entry.valid
                && entry.ext_ptr == ext as usize
                && entry.col_ptr == col
                && entry.last_count < entry.capacity
                && (now - entry.last_qpc) <= max_age_ticks
            {
                let drift = query_pos.dist_sq(entry.last_query_pos).sqrt();
                let required_radius = entry.cached_base_radius + half_motion;
                if drift + required_radius <= entry.query_radius {
                    return ExtProbe::Hit(entry.cached_base_radius, entry.last_count);
                }
            }
            let same_entry = entry.ext_ptr == ext as usize;
            ExtProbe::Miss {
                margin: if same_entry { entry.effective_margin } else { 0.40 },
                prev_retry: if same_entry { entry.retry_expand_qpc } else { 0 },
            }
        });

        let (margin, prev_retry) = match probe {
            ExtProbe::Hit(cached_r, last_cnt) => {
                *(ext.add(EXT_OFF_CAST_RADIUS) as *mut f32) = cached_r;
                *(ext.add(EXT_OFF_NEIGHBOURS_CNT) as *mut i32) = last_cnt;
                STAT_P105_EXT_HITS.fetch_add(1, Ordering::Relaxed);
                return;
            }
            ExtProbe::Miss { margin, prev_retry } => (margin, prev_retry),
        };

        // v2.5.1 saturation backoff fix: if margin == 0.0 (cooldown after dense bush/prone saturation),
        // call vanilla ONCE with zero halo mutation — never double-call OverlapSphereNonAlloc per frame!
        if margin <= 0.0 {
            orig(ext, pos, motion, method);
            let count = *(ext.add(EXT_OFF_NEIGHBOURS_CNT) as *const i32);
            let base_cast_r = *(ext.add(EXT_OFF_CAST_RADIUS) as *const f32);
            let (next_margin, next_retry) =
                compute_cooldown_recovery(count, capacity, now, prev_retry, ticks_ms);
            PHYSICS_CACHES.with_mut(|c| {
                c.ext[slot] = ExtrusionCacheEntry {
                    ext_ptr: ext as usize,
                    col_ptr: col,
                    last_query_pos: query_pos,
                    cached_base_radius: base_cast_r,
                    query_radius: base_cast_r + half_motion,
                    effective_margin: next_margin,
                    last_qpc: now,
                    retry_expand_qpc: next_retry,
                    last_count: count,
                    capacity,
                    valid: false,
                };
            });
            return;
        }

        // Cache miss with margin > 0: temporarily expand `_castHalo` so vanilla runs exact superset query!
        let halo_ptr = ext.add(EXT_OFF_CAST_HALO) as *mut f32;
        let orig_halo = *halo_ptr;
        *halo_ptr = orig_halo + margin;
        orig(ext, pos, motion, method);
        *halo_ptr = orig_halo;

        let mut count = *(ext.add(EXT_OFF_NEIGHBOURS_CNT) as *const i32);
        let expanded_cast_r = *(ext.add(EXT_OFF_CAST_RADIUS) as *const f32);
        let base_cast_r = (expanded_cast_r - margin).max(0.001);
        *(ext.add(EXT_OFF_CAST_RADIUS) as *mut f32) = base_cast_r;

        let saturated = count >= capacity;
        if saturated {
            // Re-query ONCE at exact vanilla radius so physics receives exact nearest colliders
            orig(ext, pos, motion, method);
            count = *(ext.add(EXT_OFF_NEIGHBOURS_CNT) as *const i32);
        }
        let (next_margin, next_retry) =
            compute_margin_after_expanded(margin, saturated, count, capacity, now, ticks_ms);

        PHYSICS_CACHES.with_mut(|c| {
            c.ext[slot] = ExtrusionCacheEntry {
                ext_ptr: ext as usize,
                col_ptr: col,
                last_query_pos: query_pos,
                cached_base_radius: base_cast_r,
                query_radius: base_cast_r + half_motion + margin,
                effective_margin: next_margin,
                last_qpc: now,
                retry_expand_qpc: next_retry,
                last_count: count,
                capacity,
                valid: !saturated,
            };
        });
    }
}

/// Computes next expansion margin & cooldown when currently in `margin == 0.0` saturation cooldown.
#[inline(always)]
fn compute_cooldown_recovery(
    count: i32,
    capacity: i32,
    now: i64,
    prev_retry: i64,
    ticks_ms: i64,
) -> (f32, i64) {
    if now < prev_retry {
        return (0.0, prev_retry);
    }
    if count * 2 < capacity {
        (0.40, 0)
    } else if count * 4 < capacity * 3 {
        (0.15, 0)
    } else {
        (0.0, now.saturating_add(500 * ticks_ms))
    }
}

/// Computes next expansion margin & cooldown after an expanded (`margin > 0`) query.
/// Breaks outdoor dense-collider double-call loops by dropping to `0.0` + 500ms cooldown when
/// vanilla is already saturated OR even the shrunk `<= 0.15` margin saturated!
#[inline(always)]
fn compute_margin_after_expanded(
    margin: f32,
    expanded_saturated: bool,
    final_count: i32,
    capacity: i32,
    now: i64,
    ticks_ms: i64,
) -> (f32, i64) {
    if expanded_saturated {
        if final_count >= capacity || margin <= 0.15 {
            (0.0, now.saturating_add(500 * ticks_ms))
        } else {
            (0.12, 0)
        }
    } else if margin < 0.40 && final_count * 2 < capacity {
        (0.40, 0)
    } else {
        (margin, 0)
    }
}

// ==================== V2 P1-05b: GA!0x1D0CB80 SimpleCharacterController.UpdateNeighboursColliders ====================

type SimpleCcNeighboursFn = unsafe extern "C" fn(*mut u8, *mut u8, *mut u8, *const Vec3, *const u8);

unsafe extern "C" fn detour_simple_cc_update_neighbours(
    cc: *mut u8,
    collider: *mut u8,
    neighbours_arr: *mut u8,
    desired_point: *const Vec3,
    method: *const u8,
) {
    let orig: SimpleCcNeighboursFn =
        unsafe { core::mem::transmute(TRAMP_SIMPLE_CC_NEIGHBOURS.load(Ordering::Acquire)) };

    if !ENABLE_P105_PHYSICS_RUST.load(Ordering::Relaxed)
        || cc.is_null()
        || collider.is_null()
        || neighbours_arr.is_null()
        || desired_point.is_null()
    {
        unsafe { orig(cc, collider, neighbours_arr, desired_point, method) };
        return;
    }

    // MainPlayer AND all synced human players (Fika Coop / Headless) stay 100% exact vanilla!
    let cc_addr = cc as usize;
    if cc_addr == MAIN_PLAYER_CC_PTR.load(Ordering::Relaxed) || is_human_cc(cc_addr) {
        unsafe { orig(cc, collider, neighbours_arr, desired_point, method) };
        return;
    }

    unsafe {
        let arr = *(neighbours_arr.add(CC_ARR_OFF_COLLIDERS) as *const usize);
        if arr < 0x10000 {
            orig(cc, collider, neighbours_arr, desired_point, method);
            return;
        }
        let capacity = *((arr + 0x18) as *const i32);
        if capacity <= 0 {
            orig(cc, collider, neighbours_arr, desired_point, method);
            return;
        }

        let desired = *desired_point;
        let now = now_qpc();
        let ticks_ms = qpc_ticks_per_ms();
        let max_age_ticks = 100 * ticks_ms;
        let slot = ptr_slot(neighbours_arr as usize, CC_SLOTS - 1);

        enum CcProbe {
            Hit(i32),
            Miss { margin: f32, prev_retry: i64 },
        }
        let probe = PHYSICS_CACHES.with_ref(|c| {
            let entry = &c.cc[slot];
            if entry.valid
                && entry.arr_ptr == neighbours_arr as usize
                && entry.col_ptr == collider as usize
                && entry.last_count < entry.capacity
                && (now - entry.last_qpc) <= max_age_ticks
            {
                let allowed = (entry.extra_margin - 0.05).max(0.02);
                if desired.dist_sq(entry.last_desired) <= allowed * allowed {
                    return CcProbe::Hit(entry.last_count);
                }
            }
            let same_entry = entry.arr_ptr == neighbours_arr as usize;
            CcProbe::Miss {
                margin: if same_entry { entry.effective_margin } else { 0.40 },
                prev_retry: if same_entry { entry.retry_expand_qpc } else { 0 },
            }
        });

        let (margin, prev_retry) = match probe {
            CcProbe::Hit(last_cnt) => {
                *(neighbours_arr.add(CC_ARR_OFF_COUNT) as *mut i32) = last_cnt;
                STAT_P105_CC_HITS.fetch_add(1, Ordering::Relaxed);
                return;
            }
            CcProbe::Miss { margin, prev_retry } => (margin, prev_retry),
        };

        // v2.5.1 saturation backoff fix: single vanilla call during dense-clutter cooldown (zero 2x calls!)
        if margin <= 0.0 {
            orig(cc, collider, neighbours_arr, desired_point, method);
            let count = *(neighbours_arr.add(CC_ARR_OFF_COUNT) as *const i32);
            let (next_margin, next_retry) =
                compute_cooldown_recovery(count, capacity, now, prev_retry, ticks_ms);
            PHYSICS_CACHES.with_mut(|c| {
                c.cc[slot] = CcNeighbourCacheEntry {
                    arr_ptr: neighbours_arr as usize,
                    col_ptr: collider as usize,
                    last_desired: desired,
                    extra_margin: 0.0,
                    effective_margin: next_margin,
                    last_qpc: now,
                    retry_expand_qpc: next_retry,
                    last_count: count,
                    capacity,
                    valid: false,
                };
            });
            return;
        }

        let halo_ptr = cc.add(CC_OFF_CAST_HALO) as *mut f32;
        let orig_halo = *halo_ptr;
        *halo_ptr = orig_halo + margin;
        orig(cc, collider, neighbours_arr, desired_point, method);
        *halo_ptr = orig_halo;

        let mut count = *(neighbours_arr.add(CC_ARR_OFF_COUNT) as *const i32);
        let saturated = count >= capacity;
        if saturated {
            orig(cc, collider, neighbours_arr, desired_point, method);
            count = *(neighbours_arr.add(CC_ARR_OFF_COUNT) as *const i32);
        }
        let (next_margin, next_retry) =
            compute_margin_after_expanded(margin, saturated, count, capacity, now, ticks_ms);

        PHYSICS_CACHES.with_mut(|c| {
            c.cc[slot] = CcNeighbourCacheEntry {
                arr_ptr: neighbours_arr as usize,
                col_ptr: collider as usize,
                last_desired: desired,
                extra_margin: margin,
                effective_margin: next_margin,
                last_qpc: now,
                retry_expand_qpc: next_retry,
                last_count: count,
                capacity,
                valid: !saturated,
            };
        });
    }
}

// ==================== V2 P1-05c: GA!0x077BB50 FirearmController.WeaponOverlapping ====================

unsafe extern "C" fn detour_weapon_overlapping(fc: *mut u8, method: *const u8) {
    let orig: VoidThisFn = unsafe { core::mem::transmute(TRAMP_WEAPON_OVERLAP.load(Ordering::Acquire)) };

    if !ENABLE_P105_PHYSICS_RUST.load(Ordering::Relaxed) || fc.is_null() {
        unsafe { orig(fc, method) };
        return;
    }

    unsafe {
        let player = *(fc.add(FC_OFF_PLAYER) as *const usize);
        if is_ai_player(player) {
            let overlap = *(fc.add(FC_OFF_OVERLAP) as *const f32);
            if overlap <= 0.001 && is_player_non_t0(player) {
                STAT_P105_WPN_SKIPPED.fetch_add(1, Ordering::Relaxed);
                return;
            }
        }
        orig(fc, method);
    }
}

// ==================== V2 P2-01a: GA!0x088ED00 MovementContext.CanStandAt ====================
// Uses triple-verified `is_ai_mc` (NEVER `_isBot +0x48`!) + zero-icall `PreviousPosition (+0x378)`.

type CanStandAtFn = unsafe extern "C" fn(*mut u8, f32, *const u8) -> u8;

unsafe extern "C" fn detour_can_stand_at(mc: *mut u8, h: f32, method: *const u8) -> u8 {
    let orig: CanStandAtFn = unsafe { core::mem::transmute(TRAMP_CAN_STAND_AT.load(Ordering::Acquire)) };

    if !ENABLE_P201_CANSTAND_FOLIAGE.load(Ordering::Relaxed) || mc.is_null() {
        return unsafe { orig(mc, h, method) };
    }

    unsafe {
        if !is_ai_mc(mc) || *mc.add(MC_OFF_IS_PRONE) != 0 {
            return orig(mc, h, method);
        }

        let cur_pose = *(mc.add(MC_OFF_POSE_LEVEL) as *const f32);
        if h < cur_pose {
            STAT_P201_CANSTAND_HITS.fetch_add(1, Ordering::Relaxed);
            return 1;
        }

        let pos = *(mc.add(MC_OFF_PREV_POS) as *const Vec3);
        let clamped_h = h.clamp(0.0, 1.0);
        let now = now_qpc();
        let max_age_ticks = 150 * qpc_ticks_per_ms();
        let slot = ptr_slot(mc as usize, STAND_SLOTS - 1);

        let cached = PHYSICS_CACHES.with_ref(|c| {
            let entry = &c.stand[slot];
            if entry.mc_ptr == mc as usize
                && (now - entry.last_qpc) <= max_age_ticks
                && pos.dist_sq(entry.pos) <= 0.0064
            {
                let clear_tol = if clamped_h >= 0.94 { 0.025 } else { 0.005 };
                if entry.has_clear && clamped_h <= entry.max_clear_h + clear_tol {
                    return Some(1u8);
                }
                if entry.has_blocked && clamped_h >= entry.min_blocked_h - 0.005 {
                    return Some(0u8);
                }
            }
            None
        });
        if let Some(res) = cached {
            STAT_P201_CANSTAND_HITS.fetch_add(1, Ordering::Relaxed);
            return res;
        }

        let res = orig(mc, h, method);
        PHYSICS_CACHES.with_mut(|c| {
            let entry = &mut c.stand[slot];
            let stale = entry.mc_ptr != mc as usize
                || (now - entry.last_qpc) > max_age_ticks
                || pos.dist_sq(entry.pos) > 0.0064;
            if stale {
                *entry = CanStandEntry {
                    mc_ptr: mc as usize,
                    pos,
                    last_qpc: now,
                    max_clear_h: 0.0,
                    min_blocked_h: 1.0,
                    has_clear: false,
                    has_blocked: false,
                };
            }
            if res != 0 {
                if !entry.has_clear || clamped_h > entry.max_clear_h {
                    entry.has_clear = true;
                    entry.max_clear_h = clamped_h;
                }
            } else if !entry.has_blocked || clamped_h < entry.min_blocked_h {
                entry.has_blocked = true;
                entry.min_blocked_h = clamped_h;
            }
        });
        res
    }
}

// ==================== V2 P2-01b: GA!0x24EE880 FoliageIntersectionSystem.RecalculateLocalPoints ====================

unsafe extern "C" fn detour_foliage_recalc(this: *mut u8, method: *const u8) {
    let orig: VoidThisFn = unsafe { core::mem::transmute(TRAMP_FOLIAGE_RECALC.load(Ordering::Acquire)) };

    if !ENABLE_P201_CANSTAND_FOLIAGE.load(Ordering::Relaxed) || this.is_null() {
        unsafe { orig(this, method) };
        return;
    }

    unsafe {
        let now = now_qpc();
        let slot = ptr_slot(this as usize, FOLIAGE_SLOTS - 1);
        let should_skip = PHYSICS_CACHES.with_mut(|c| {
            let entry = &mut c.foliage[slot];
            if entry.ptr == this as usize && (now - entry.last_qpc) < 80 * qpc_ticks_per_ms() {
                return true;
            }
            entry.ptr = this as usize;
            entry.last_qpc = now;
            false
        });
        if should_skip {
            STAT_P201_FOLIAGE_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }
        orig(this, method);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_p105_saturation_backoff_prevents_double_call_loop() {
        let ticks_ms = 10_000i64;
        let t0 = 1_000_000i64;
        let cap = 16;

        // Case 1: Expanded (0.40) saturates, vanilla also saturates (count=16) -> immediate 0.0 + 500ms cooldown!
        let (m, retry) = compute_margin_after_expanded(0.40, true, 16, cap, t0, ticks_ms);
        assert_eq!(m, 0.0);
        assert_eq!(retry, t0 + 500 * ticks_ms);

        // Case 2: Expanded (0.40) saturates, vanilla ok (count=10) -> shrink to 0.12 once
        let (m2, r2) = compute_margin_after_expanded(0.40, true, 10, cap, t0, ticks_ms);
        assert_eq!(m2, 0.12);
        assert_eq!(r2, 0);

        // Case 3: Shrunk (0.12) STILL saturates even if vanilla count=12 -> drop to 0.0 + 500ms cooldown!
        let (m3, r3) = compute_margin_after_expanded(0.12, true, 12, cap, t0, ticks_ms);
        assert_eq!(m3, 0.0);
        assert_eq!(r3, t0 + 500 * ticks_ms);

        // During cooldown (< 500ms), stay at 0.0 (1x vanilla call per frame, zero 2x queries)
        let (mc, rc) = compute_cooldown_recovery(4, cap, t0 + 200 * ticks_ms, r3, ticks_ms);
        assert_eq!(mc, 0.0);
        assert_eq!(rc, r3);

        // After cooldown (>= 500ms), uncluttered area (count=5 < cap/2) recovers straight to 0.40!
        let (m_rec, r_rec) = compute_cooldown_recovery(5, cap, t0 + 500 * ticks_ms, r3, ticks_ms);
        assert_eq!(m_rec, 0.40);
        assert_eq!(r_rec, 0);

        // After cooldown in moderately dense area (count=14 >= 3/4 cap), extend cooldown another 500ms
        let (m_ext, r_ext) = compute_cooldown_recovery(14, cap, t0 + 500 * ticks_ms, r3, ticks_ms);
        assert_eq!(m_ext, 0.0);
        assert_eq!(r_ext, t0 + 1000 * ticks_ms);
    }

    #[test]
    fn test_arms_late_open_addressing_collision_and_tombstone() {
        unsafe {
            reset_caches();
            let p1: usize = 0x2000_0040;
            let p2: usize = p1 + 0x10_0000; // Identical initial hash bucket
            assert_eq!(ptr_slot(p1, ARMS_LATE_SLOTS - 1), ptr_slot(p2, ARMS_LATE_SLOTS - 1));

            let (s1, s2) = PHYSICS_CACHES.with_mut(|c| {
                let s1 = c.find_or_alloc_arms_slot(p1, 1000, 20_000);
                c.arms_late[s1].last_flush_qpc = 1000;
                c.arms_late[s1].accum_dt = 0.05;

                let s2 = c.find_or_alloc_arms_slot(p2, 1000, 20_000);
                c.arms_late[s2].last_flush_qpc = 1000;
                c.arms_late[s2].accum_dt = 0.08;
                (s1, s2)
            });

            assert_ne!(s1, s2);
            PHYSICS_CACHES.with_ref(|c| {
                assert!((c.arms_late[s1].accum_dt - 0.05).abs() < 1e-6);
                assert!((c.arms_late[s2].accum_dt - 0.08).abs() < 1e-6);
            });

            // Clearing p1 writes a tombstone, never breaking p2's probe chain!
            clear_player_arms_accum(p1);
            PHYSICS_CACHES.with_ref(|c| {
                assert_eq!(c.find_arms_slot_existing(p1), None);
                assert_eq!(c.find_arms_slot_existing(p2), Some(s2));
            });
            reset_caches();
        }
    }
}
