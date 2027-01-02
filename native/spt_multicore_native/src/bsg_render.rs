use core::sync::atomic::{AtomicBool, AtomicI64, AtomicU64, AtomicUsize, Ordering};
use std::sync::Mutex;

use crate::bsg_common::{
    Bounds, GA_BASE, IN_RAID, Plane, is_ai_player, now_qpc, ptr_slot, qpc_ticks_per_ms,
};
use crate::hook::{AtomicCodePatch, HookGroup, HookTransaction, RelaySlab};
use crate::sync_primitives::MainThreadCell;

// ==================== Verified GameAssembly.dll Render / FX / UI RVAs (ALL ICF=1!) ====================
const RVA_CLOUDS_LATE_UPDATE: usize = 0x4A4D790;       // Clouds.LateUpdate
const RVA_SCOPE_RECORD_MASK: usize = 0x4AF7B70;        // ScopeOverlayRenderer.RecordScopeMask
const RVA_SCOPE_IS_IN_FRUSTUM: usize = 0x4AF91C0;      // ScopeOverlayRenderer.IsInFrustum
const RVA_RENDERER_GET_BOUNDS_SLOT: usize = 0x75FEF90; // Cached ICALL Renderer.get_bounds_Injected
const RVA_PLAYER_FBBIK_UPDATE: usize = 0x25C3B60;      // EFT.Player.FBBIKUpdate
const RVA_MUZZLE_UPD_EFFECTS: usize = 0x1FD8570;       // MuzzleManager.UpdateMuzzleEffectsValues
const RVA_WEAPON_OVERHEAT_LATE: usize = 0x1D4FF30;     // WeaponOverHeatSystem.LateUpdateComponent
const RVA_IS_ARRAY_BLITTABLE: usize = 0x548FF50;       // UnsafeUtility.IsArrayBlittable
const RVA_WEATHER_CONTROL: usize = 0x0E182C0;          // WeatherControllerRs.ControlComponents
const RVA_SOFTMASK_CHECK: usize = 0x26E2EA0;           // CanvasViewChangeTrigger.CheckViewProjectionMatrix
const RVA_HIDEOUT_UPDATE: usize = 0x0D12110;           // HideoutRepresentation.Update
const RVA_FLARES_CALC_INSTANT: usize = 0x4B62270;      // Flares.CalculateInstantBatches
const RVA_FLARES_HAS_FLARES: usize = 0x4B62180;
const RVA_FLARES_UPDATE_POS: usize = 0x4B64BE0;
const RVA_FLARE_BATCH_SCHEDULE: usize = 0x4B634E0;
const RVA_FLARE_BATCH_COMPLETE: usize = 0x4B635C0;
const RVA_FLARES_INIT_FLAG1: usize = 0x75F978D;
const RVA_FLARES_INIT_FLAG2: usize = 0x75F97AB;
const RVA_FLARES_CLEANUP_FN: usize = 0x0038EE0;
const RVA_FLARES_CLEANUP_META: usize = 0x72C7BD8;
const RVA_LOOT_REGCULL_LOG: usize = 0x138FB30 + 0x0173; // GA!0x138FCA3 -> jmp +0x0244 (GA!0x138FD74)
// v2.5 P4-01b: SceneIk direct native writeback (eliminates 6x TransformAccessArray rebuild + 6x micro-Job roundtrips!)
const RVA_FBBIK_APPLY_RESULTS: usize = 0x0F85F20;       // ObservedPlayerFullBodyBatchSolver.ApplyResults (ICF=1)
const RVA_FBBIK_APPLY_INIT_FLAG: usize = 0x75E52FC;
const RVA_FBBIK_SOLVER_CLASS: usize = 0x7306888;
const RVA_LIMB_APPLY_ROTATIONS: usize = 0x0FE0970;      // SceneIkBurstPipeline.ApplySolvedLimbRotations (ICF=1)
const RVA_LIMB_APPLY_INIT_FLAG: usize = 0x75E54D8;
const RVA_TR_GET_LOCAL_POS_SLOT: usize = 0x76009D8;     // Transform.get_localPosition_Injected
const RVA_TR_SET_LOCAL_POS_SLOT: usize = 0x76009E0;     // Transform.set_localPosition_Injected
const RVA_TR_SET_ROT_SLOT: usize = 0x76009F0;           // Transform.set_rotation_Injected

// Exact verified byte signatures (dumped directly from GameAssembly.dll)
const SIG_CLOUDS_LATE_UPDATE: [u8; 6] = [0x40, 0x53, 0x48, 0x83, 0xEC, 0x60];
const SIG_SCOPE_RECORD_MASK: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x10];
const SIG_SCOPE_IS_IN_FRUSTUM: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x10];
const SIG_PLAYER_FBBIK_UPDATE: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x10];
const SIG_MUZZLE_UPD_EFFECTS: [u8; 6] = [0x41, 0x57, 0x48, 0x83, 0xEC, 0x40];
const SIG_WEAPON_OVERHEAT_LATE: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x20];
const SIG_IS_ARRAY_BLITTABLE: [u8; 6] = [0x40, 0x53, 0x48, 0x83, 0xEC, 0x20];
const SIG_WEATHER_CONTROL: [u8; 9] = [0x40, 0x53, 0x48, 0x81, 0xEC, 0x00, 0x01, 0x00, 0x00];
const SIG_SOFTMASK_CHECK: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x18];
const SIG_HIDEOUT_UPDATE: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x18];
const SIG_FLARES_CALC_INSTANT: [u8; 6] = [0x40, 0x56, 0x48, 0x83, 0xEC, 0x40];
const SIG_LOOT_REGCULL_LOG: [u8; 7] = [0x48, 0x8B, 0x0D, 0x76, 0xB0, 0xF6, 0x05];
// `jmp rel32 (+0xCC)` = 0x138FCA3 + 5 + 0xCC = 0x138FD74 (exact epilogue) + 2 NOPs
const PATCH_LOOT_REGCULL_SKIP: [u8; 7] = [0xE9, 0xCC, 0x00, 0x00, 0x00, 0x90, 0x90];
const SIG_FBBIK_APPLY_RESULTS: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x10];
const SIG_LIMB_APPLY_ROTATIONS: [u8; 6] = [0x89, 0x54, 0x24, 0x10, 0x53, 0x57];

// ==================== Feature Gates ====================
pub static ENABLE_P301_CLOUDS_10HZ: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P303_SCOPE_6M_CULL: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P401_FBBIK_FAR_SKIP: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P104_MUZZLE_COOL: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P107_OVERHEAT_COLD: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P305_BLITTABLE_CACHE: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P309_WEATHER_10HZ: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P306A_SOFTMASK_5HZ: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P108_HIDEOUT_1HZ: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P402_FLARES_BATCH: AtomicBool = AtomicBool::new(false);
pub static ENABLE_V25_SCENEIK_DIRECT: AtomicBool = AtomicBool::new(false);

// ==================== Telemetry ====================
pub static STAT_P301_CLOUDS_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P303_SCOPE_CULLED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P401_FBBIK_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P104_MUZZLE_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P107_OVERHEAT_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P305_BLITTABLE_HITS: AtomicU64 = AtomicU64::new(0);
pub static STAT_P309_WEATHER_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P306A_SOFTMASK_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P108_HIDEOUT_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P402_FLARES_PARALLEL: AtomicU64 = AtomicU64::new(0);
pub static STAT_V25_SCENEIK_DIRECT: AtomicU64 = AtomicU64::new(0);

// ==================== Hooks & Trampolines (RAII HookGroup, ZERO static mut!) ====================
static INSTALLED_HOOKS: Mutex<Vec<HookGroup>> = Mutex::new(Vec::new());
static PATCH_LOOT_LOG_SKIP: Mutex<AtomicCodePatch> = Mutex::new(AtomicCodePatch::empty());

static TRAMP_CLOUDS_LATE: AtomicUsize = AtomicUsize::new(0);
static TRAMP_SCOPE_RECORD: AtomicUsize = AtomicUsize::new(0);
static TRAMP_SCOPE_FRUSTUM: AtomicUsize = AtomicUsize::new(0);
static TRAMP_FBBIK_UPDATE: AtomicUsize = AtomicUsize::new(0);
static TRAMP_MUZZLE_UPD: AtomicUsize = AtomicUsize::new(0);
static TRAMP_OVERHEAT_LATE: AtomicUsize = AtomicUsize::new(0);
static TRAMP_IS_BLITTABLE: AtomicUsize = AtomicUsize::new(0);
static TRAMP_WEATHER_CTRL: AtomicUsize = AtomicUsize::new(0);
static TRAMP_SOFTMASK_CHK: AtomicUsize = AtomicUsize::new(0);
static TRAMP_HIDEOUT_UPD: AtomicUsize = AtomicUsize::new(0);
static TRAMP_FLARES_CALC: AtomicUsize = AtomicUsize::new(0);
static TRAMP_FBBIK_APPLY: AtomicUsize = AtomicUsize::new(0);
static TRAMP_LIMB_APPLY: AtomicUsize = AtomicUsize::new(0);

// ==================== Fixed-Size Caches (ZERO static mut!) ====================
static LAST_CLOUDS_PTR: AtomicUsize = AtomicUsize::new(0);
static LAST_CLOUDS_QPC: AtomicI64 = AtomicI64::new(0);

static SCOPE_PASS_EPOCH: AtomicU64 = AtomicU64::new(1);
const SCOPE_SLOTS: usize = 64;
#[derive(Clone, Copy)]
struct ScopeEntry {
    renderer: usize,
    pass_epoch: u64,
    far_qpc: i64,
    pass_result: u8,
    is_far: bool,
}
impl ScopeEntry {
    const fn empty() -> Self {
        Self { renderer: 0, pass_epoch: 0, far_qpc: 0, pass_result: 0, is_far: false }
    }
}

const MUZZLE_SLOTS: usize = 256;
#[derive(Clone, Copy)]
struct MuzzleEntry {
    ptr: usize,
    cool_since_qpc: i64,
}
impl MuzzleEntry {
    const fn empty() -> Self {
        Self { ptr: 0, cool_since_qpc: 0 }
    }
}

// Lock-free 64-slot cache for UnsafeUtility.IsArrayBlittable (packed: (klass & !3) | 2 | result)
const BLIT_SLOTS: usize = 64;
static BLIT_CACHE: [AtomicU64; BLIT_SLOTS] = [const { AtomicU64::new(0) }; BLIT_SLOTS];

static LAST_WEATHER_PTR: AtomicUsize = AtomicUsize::new(0);
static LAST_WEATHER_QPC: AtomicI64 = AtomicI64::new(0);

const SOFTMASK_SLOTS: usize = 64;
#[derive(Clone, Copy)]
struct SoftMaskEntry {
    ptr: usize,
    last_qpc: i64,
}
impl SoftMaskEntry {
    const fn empty() -> Self {
        Self { ptr: 0, last_qpc: 0 }
    }
}

struct RenderCaches {
    scope: [ScopeEntry; SCOPE_SLOTS],
    muzzle: [MuzzleEntry; MUZZLE_SLOTS],
    softmask: [SoftMaskEntry; SOFTMASK_SLOTS],
    hideout_accum_dt: f32,
    hideout_last_qpc: i64,
}

impl RenderCaches {
    const fn new() -> Self {
        Self {
            scope: [ScopeEntry::empty(); SCOPE_SLOTS],
            muzzle: [MuzzleEntry::empty(); MUZZLE_SLOTS],
            softmask: [SoftMaskEntry::empty(); SOFTMASK_SLOTS],
            hideout_accum_dt: 0.0,
            hideout_last_qpc: 0,
        }
    }

    fn reset(&mut self) {
        self.scope = [ScopeEntry::empty(); SCOPE_SLOTS];
        self.muzzle = [MuzzleEntry::empty(); MUZZLE_SLOTS];
        self.softmask = [SoftMaskEntry::empty(); SOFTMASK_SLOTS];
        self.hideout_accum_dt = 0.0;
        self.hideout_last_qpc = 0;
    }
}

static RENDER_CACHES: MainThreadCell<RenderCaches> = MainThreadCell::new(RenderCaches::new());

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

    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_CLOUDS_LATE_UPDATE,
            detour_clouds_late as *const () as usize,
            &SIG_CLOUDS_LATE_UPDATE,
            &TRAMP_CLOUDS_LATE,
        )
    } {
        mask |= 1u64 << 8;
    }

    // Bit 10: Scope pair (transactional: rolls back hook 1 if hook 2 fails)
    let scope_res = (|| -> Result<HookGroup, crate::hook::HookError> {
        let mut tx = HookTransaction::new();
        let t1 = unsafe {
            tx.install_inline(
                slab,
                ga_base + RVA_SCOPE_RECORD_MASK,
                detour_scope_record_mask as *const () as usize,
                &SIG_SCOPE_RECORD_MASK,
            )?
        };
        let t2 = unsafe {
            tx.install_inline(
                slab,
                ga_base + RVA_SCOPE_IS_IN_FRUSTUM,
                detour_scope_is_in_frustum as *const () as usize,
                &SIG_SCOPE_IS_IN_FRUSTUM,
            )?
        };
        TRAMP_SCOPE_RECORD.store(t1, Ordering::Release);
        TRAMP_SCOPE_FRUSTUM.store(t2, Ordering::Release);
        Ok(tx.commit())
    })();
    if let Ok(g) = scope_res {
        groups.push(g);
        mask |= 1u64 << 10;
    }

    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_PLAYER_FBBIK_UPDATE,
            detour_fbbik_update as *const () as usize,
            &SIG_PLAYER_FBBIK_UPDATE,
            &TRAMP_FBBIK_UPDATE,
        )
    } {
        mask |= 1u64 << 14;
    }

    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_MUZZLE_UPD_EFFECTS,
            detour_muzzle_update_effects as *const () as usize,
            &SIG_MUZZLE_UPD_EFFECTS,
            &TRAMP_MUZZLE_UPD,
        )
    } {
        mask |= 1u64 << 16;
    }

    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_WEAPON_OVERHEAT_LATE,
            detour_weapon_overheat_late as *const () as usize,
            &SIG_WEAPON_OVERHEAT_LATE,
            &TRAMP_OVERHEAT_LATE,
        )
    } {
        mask |= 1u64 << 17;
    }

    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_IS_ARRAY_BLITTABLE,
            detour_is_array_blittable as *const () as usize,
            &SIG_IS_ARRAY_BLITTABLE,
            &TRAMP_IS_BLITTABLE,
        )
    } {
        mask |= 1u64 << 18;
    }

    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_WEATHER_CONTROL,
            detour_weather_control as *const () as usize,
            &SIG_WEATHER_CONTROL,
            &TRAMP_WEATHER_CTRL,
        )
    } {
        mask |= 1u64 << 19;
    }

    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_SOFTMASK_CHECK,
            detour_softmask_check as *const () as usize,
            &SIG_SOFTMASK_CHECK,
            &TRAMP_SOFTMASK_CHK,
        )
    } {
        mask |= 1u64 << 20;
    }

    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_HIDEOUT_UPDATE,
            detour_hideout_update as *const () as usize,
            &SIG_HIDEOUT_UPDATE,
            &TRAMP_HIDEOUT_UPD,
        )
    } {
        mask |= 1u64 << 21;
    }

    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_FLARES_CALC_INSTANT,
            detour_flares_calc_instant as *const () as usize,
            &SIG_FLARES_CALC_INSTANT,
            &TRAMP_FLARES_CALC,
        )
    } {
        mask |= 1u64 << 22;
    }

    if let Ok(p) = unsafe {
        AtomicCodePatch::verify(ga_base + RVA_LOOT_REGCULL_LOG, &SIG_LOOT_REGCULL_LOG, &PATCH_LOOT_REGCULL_SKIP)
    } {
        if let Ok(mut guard) = PATCH_LOOT_LOG_SKIP.lock() {
            *guard = p;
        }
        mask |= 1u64 << 26;
    }

    // Bit 34: v2.5 P4-01b SceneIk direct native Transform writeback (transactional pair)
    let ik_res = (|| -> Result<HookGroup, crate::hook::HookError> {
        let mut tx = HookTransaction::new();
        let t1 = unsafe {
            tx.install_inline(
                slab,
                ga_base + RVA_FBBIK_APPLY_RESULTS,
                detour_fbbik_apply_results as *const () as usize,
                &SIG_FBBIK_APPLY_RESULTS,
            )?
        };
        let t2 = unsafe {
            tx.install_inline(
                slab,
                ga_base + RVA_LIMB_APPLY_ROTATIONS,
                detour_limb_apply_rotations as *const () as usize,
                &SIG_LIMB_APPLY_ROTATIONS,
            )?
        };
        TRAMP_FBBIK_APPLY.store(t1, Ordering::Release);
        TRAMP_LIMB_APPLY.store(t2, Ordering::Release);
        Ok(tx.commit())
    })();
    if let Ok(g) = ik_res {
        groups.push(g);
        mask |= 1u64 << 34;
    }

    if let Ok(mut guard) = INSTALLED_HOOKS.lock() {
        *guard = groups;
    }
    mask
}

pub unsafe fn set_loot_log_skip(enable: bool) -> bool {
    match PATCH_LOOT_LOG_SKIP.lock() {
        Ok(mut guard) => unsafe { guard.set_active(enable) },
        Err(_) => false,
    }
}

pub unsafe fn uninstall_all() {
    ENABLE_P301_CLOUDS_10HZ.store(false, Ordering::SeqCst);
    ENABLE_P303_SCOPE_6M_CULL.store(false, Ordering::SeqCst);
    ENABLE_P401_FBBIK_FAR_SKIP.store(false, Ordering::SeqCst);
    ENABLE_P104_MUZZLE_COOL.store(false, Ordering::SeqCst);
    ENABLE_P107_OVERHEAT_COLD.store(false, Ordering::SeqCst);
    ENABLE_P305_BLITTABLE_CACHE.store(false, Ordering::SeqCst);
    ENABLE_P309_WEATHER_10HZ.store(false, Ordering::SeqCst);
    ENABLE_P306A_SOFTMASK_5HZ.store(false, Ordering::SeqCst);
    ENABLE_P108_HIDEOUT_1HZ.store(false, Ordering::SeqCst);
    ENABLE_P402_FLARES_BATCH.store(false, Ordering::SeqCst);
    ENABLE_V25_SCENEIK_DIRECT.store(false, Ordering::SeqCst);
    if let Ok(mut guard) = PATCH_LOOT_LOG_SKIP.lock() {
        let _ = unsafe { guard.set_active(false) };
    }
    // Dropping all HookGroups uninstalls every hook in LIFO order automatically!
    if let Ok(mut guard) = INSTALLED_HOOKS.lock() {
        guard.clear();
    }
}

pub unsafe fn reset_caches() {
    LAST_CLOUDS_PTR.store(0, Ordering::Relaxed);
    LAST_CLOUDS_QPC.store(0, Ordering::Relaxed);
    LAST_WEATHER_PTR.store(0, Ordering::Relaxed);
    LAST_WEATHER_QPC.store(0, Ordering::Relaxed);
    SCOPE_PASS_EPOCH.fetch_add(1, Ordering::Relaxed);
    unsafe {
        RENDER_CACHES.with_mut(|c| c.reset());
    }
}

// ==================== V2 P3-01: GA!0x4A4D790 Clouds.LateUpdate (85Hz -> 10Hz) ====================

type VoidThisFn = unsafe extern "C" fn(*mut u8, *const u8);

unsafe extern "C" fn detour_clouds_late(this: *mut u8, method: *const u8) {
    let orig: VoidThisFn = unsafe { core::mem::transmute(TRAMP_CLOUDS_LATE.load(Ordering::Acquire)) };
    if !ENABLE_P301_CLOUDS_10HZ.load(Ordering::Relaxed) || this.is_null() {
        unsafe { orig(this, method) };
        return;
    }

    unsafe {
        let res = *(this.add(0x28) as *const *const u8);
        let is_baked = !res.is_null() && {
            let pre = *(res.add(0x28) as *const *const u8);
            !pre.is_null() && *pre.add(0x1C) != 0
        };
        let now = now_qpc();
        let prev_ptr = LAST_CLOUDS_PTR.load(Ordering::Relaxed);
        let last_qpc = LAST_CLOUDS_QPC.load(Ordering::Relaxed);
        if is_baked
            && prev_ptr == this as usize
            && (now - last_qpc) < 100 * qpc_ticks_per_ms()
        {
            STAT_P301_CLOUDS_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }
        LAST_CLOUDS_PTR.store(this as usize, Ordering::Relaxed);
        LAST_CLOUDS_QPC.store(now, Ordering::Relaxed);
        orig(this, method);
    }
}

// ==================== V2 P3-03: ScopeOverlayRenderer Near-Plane 6.5m Cull + Same-Pass Dedup ====================

unsafe extern "C" fn detour_scope_record_mask(this: *mut u8, method: *const u8) {
    SCOPE_PASS_EPOCH.fetch_add(1, Ordering::Relaxed);
    let orig: VoidThisFn = unsafe { core::mem::transmute(TRAMP_SCOPE_RECORD.load(Ordering::Acquire)) };
    unsafe { orig(this, method) };
}

type IsInFrustumFn = unsafe extern "C" fn(*mut u8, *mut u8, *const u8) -> u8;
type GetBoundsInjectedFn = unsafe extern "C" fn(usize, *mut Bounds);

unsafe extern "C" fn detour_scope_is_in_frustum(this: *mut u8, renderer: *mut u8, method: *const u8) -> u8 {
    let orig: IsInFrustumFn = unsafe { core::mem::transmute(TRAMP_SCOPE_FRUSTUM.load(Ordering::Acquire)) };
    if !ENABLE_P303_SCOPE_6M_CULL.load(Ordering::Relaxed) || this.is_null() || renderer.is_null() {
        return unsafe { orig(this, renderer, method) };
    }

    unsafe {
        let epoch = SCOPE_PASS_EPOCH.load(Ordering::Relaxed);
        let now = now_qpc();
        let slot = ptr_slot(renderer as usize, SCOPE_SLOTS - 1);
        let cached = RENDER_CACHES.with_mut(|c| {
            let entry = &mut c.scope[slot];
            // 1) Same RecordScopeMask pass dedup (DrawCollimatorCrosshair reuses DrawCollimatorMask result!)
            if entry.renderer == renderer as usize && entry.pass_epoch == epoch {
                return Some(entry.pass_result);
            }
            // 2) Far-collimator short cooldown (>10m behind walls cannot teleport to face in <80ms)
            if entry.renderer == renderer as usize
                && entry.is_far
                && (now - entry.far_qpc) < 80 * qpc_ticks_per_ms()
            {
                entry.pass_epoch = epoch;
                entry.pass_result = 0;
                return Some(0);
            }
            None
        });
        if let Some(res) = cached {
            STAT_P303_SCOPE_CULLED.fetch_add(1, Ordering::Relaxed);
            return res;
        }

        // 3) Near-plane depth test using ScopeOverlayRenderer._frustumPlanes (+0x50)[4] (Unity Near Plane)
        let ga = GA_BASE.load(Ordering::Relaxed);
        let planes_arr = *(this.add(0x50) as *const usize);
        let native_ren = *(renderer.add(0x10) as *const usize);
        let get_bounds_ptr = if ga != 0 {
            *((ga + RVA_RENDERER_GET_BOUNDS_SLOT) as *const usize)
        } else {
            0
        };

        if planes_arr >= 0x10000
            && native_ren >= 0x10000
            && get_bounds_ptr >= 0x10000
            && *((planes_arr + 0x18) as *const i32) >= 5
        {
            let mut b = Bounds {
                center: crate::bsg_common::Vec3::ZERO,
                extents: crate::bsg_common::Vec3::ZERO,
            };
            let get_bounds: GetBoundsInjectedFn = core::mem::transmute(get_bounds_ptr);
            get_bounds(native_ren, &mut b);

            let near = *((planes_arr + 0x20 + 4 * core::mem::size_of::<Plane>()) as *const Plane);
            let depth = near.normal.x * b.center.x
                + near.normal.y * b.center.y
                + near.normal.z * b.center.z
                + near.distance;

            if depth > 6.5 {
                RENDER_CACHES.with_mut(|c| {
                    let entry = &mut c.scope[slot];
                    entry.renderer = renderer as usize;
                    entry.pass_epoch = epoch;
                    entry.pass_result = 0;
                    entry.is_far = depth > 10.0;
                    entry.far_qpc = now;
                });
                STAT_P303_SCOPE_CULLED.fetch_add(1, Ordering::Relaxed);
                return 0;
            }
        }

        let res = orig(this, renderer, method);
        RENDER_CACHES.with_mut(|c| {
            let entry = &mut c.scope[slot];
            entry.renderer = renderer as usize;
            entry.pass_epoch = epoch;
            entry.pass_result = res;
            entry.is_far = false;
        });
        res
    }
}

// ==================== V2 P4-01a: GA!0x25C3B60 EFT.Player.FBBIKUpdate (AI > 15m skip Register) ====================

type FbbikUpdateFn = unsafe extern "C" fn(*mut u8, f32, *const u8);

unsafe extern "C" fn detour_fbbik_update(player: *mut u8, distance: f32, method: *const u8) {
    let orig: FbbikUpdateFn = unsafe { core::mem::transmute(TRAMP_FBBIK_UPDATE.load(Ordering::Acquire)) };
    if !ENABLE_P401_FBBIK_FAR_SKIP.load(Ordering::Relaxed) || player.is_null() {
        unsafe { orig(player, distance, method) };
        return;
    }

    unsafe {
        if distance > 15.0 && is_ai_player(player as usize) {
            // Check EnabledAnimators & FBBIK (0x8) at +0x800; write solver.iterations = 0 and skip batch registration!
            if (*player.add(0x800) & 8) != 0 {
                let fbbik = *(player.add(0x198) as *const *mut u8);
                if !fbbik.is_null() {
                    let solver = *(fbbik.add(0x50) as *const *mut u8);
                    if !solver.is_null() {
                        *(solver.add(0x58) as *mut i32) = 0;
                    }
                }
            }
            STAT_P401_FBBIK_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }
        orig(player, distance, method);
    }
}

// ==================== V2 P1-04: GA!0x1FD8570 MuzzleManager.UpdateMuzzleEffectsValues ====================

unsafe extern "C" fn detour_muzzle_update_effects(mm: *mut u8, method: *const u8) {
    let orig: VoidThisFn = unsafe { core::mem::transmute(TRAMP_MUZZLE_UPD.load(Ordering::Acquire)) };
    if !ENABLE_P104_MUZZLE_COOL.load(Ordering::Relaxed) || mm.is_null() {
        unsafe { orig(mm, method) };
        return;
    }

    unsafe {
        let t_after_end = *mm.add(0xC4);
        let slot = ptr_slot(mm as usize, MUZZLE_SLOTS - 1);
        let now = now_qpc();
        let should_skip = RENDER_CACHES.with_mut(|c| {
            let entry = &mut c.muzzle[slot];
            if t_after_end == 0 {
                if entry.ptr == mm as usize {
                    entry.cool_since_qpc = 0;
                }
                return false;
            }
            if entry.ptr != mm as usize || entry.cool_since_qpc == 0 {
                entry.ptr = mm as usize;
                entry.cool_since_qpc = now;
                return false;
            }
            // Keep updating smoke trails for 3.0 seconds after shot ends, then skip cold gun Transform reads!
            (now - entry.cool_since_qpc) >= 3000 * qpc_ticks_per_ms()
        });
        if should_skip {
            STAT_P104_MUZZLE_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }
        orig(mm, method);
    }
}

// ==================== V2 P1-07: GA!0x1D4FF30 WeaponOverHeatSystem.LateUpdateComponent ====================

type OverheatLateFn = unsafe extern "C" fn(*mut u8, *mut u8, *const u8);

unsafe extern "C" fn detour_weapon_overheat_late(sys: *mut u8, wp: *mut u8, method: *const u8) {
    let orig: OverheatLateFn = unsafe { core::mem::transmute(TRAMP_OVERHEAT_LATE.load(Ordering::Acquire)) };
    if !ENABLE_P107_OVERHEAT_COLD.load(Ordering::Relaxed) || wp.is_null() {
        unsafe { orig(sys, wp, method) };
        return;
    }

    unsafe {
        let list = *(wp.add(0x1B8) as *const *const u8);
        if list.is_null() {
            STAT_P107_OVERHEAT_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }
        let count = *(list.add(0x18) as *const i32);
        if count <= 0 {
            STAT_P107_OVERHEAT_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }
        let items = *(list.add(0x10) as *const *const u8);
        if items.is_null() {
            orig(sys, wp, method);
            return;
        }
        let arr_len = *(items.add(0x18) as *const i32);
        let n = count.min(arr_len) as usize;
        let mut any_hot = false;
        for i in 0..n {
            let elem = *(items.add(0x20 + i * 8) as *const *const u8);
            if !elem.is_null() && *elem.add(0x5C) != 0 {
                any_hot = true;
                break;
            }
        }
        if !any_hot {
            STAT_P107_OVERHEAT_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }
        orig(sys, wp, method);
    }
}

// ==================== V2 P3-05: GA!0x548FF50 UnsafeUtility.IsArrayBlittable ====================

type IsArrayBlittableFn = unsafe extern "C" fn(*const u8, *const u8) -> u8;

unsafe extern "C" fn detour_is_array_blittable(arr: *const u8, method: *const u8) -> u8 {
    let orig: IsArrayBlittableFn = unsafe { core::mem::transmute(TRAMP_IS_BLITTABLE.load(Ordering::Acquire)) };
    if !ENABLE_P305_BLITTABLE_CACHE.load(Ordering::Relaxed) {
        return unsafe { orig(arr, method) };
    }
    if arr.is_null() {
        return 0;
    }

    unsafe {
        let klass = *(arr as *const u64);
        if klass < 0x10000 || (klass & 3) != 0 {
            return orig(arr, method);
        }
        let idx = (((klass >> 5) ^ (klass >> 12)) as usize) & (BLIT_SLOTS - 1);
        let packed = BLIT_CACHE[idx].load(Ordering::Relaxed);
        if (packed & !3u64) == klass && (packed & 2u64) != 0 {
            STAT_P305_BLITTABLE_HITS.fetch_add(1, Ordering::Relaxed);
            return (packed & 1u64) as u8;
        }

        let res = orig(arr, method) & 1;
        BLIT_CACHE[idx].store(klass | 2u64 | (res as u64), Ordering::Relaxed);
        res
    }
}

// ==================== V2 P3-09: GA!0x0E182C0 WeatherControllerRs.ControlComponents ====================

unsafe extern "C" fn detour_weather_control(this: *mut u8, method: *const u8) {
    let orig: VoidThisFn = unsafe { core::mem::transmute(TRAMP_WEATHER_CTRL.load(Ordering::Acquire)) };
    if !ENABLE_P309_WEATHER_10HZ.load(Ordering::Relaxed) || !IN_RAID.load(Ordering::Relaxed) || this.is_null() {
        unsafe { orig(this, method) };
        return;
    }

    let now = now_qpc();
    let prev = LAST_WEATHER_PTR.load(Ordering::Relaxed);
    let last_qpc = LAST_WEATHER_QPC.load(Ordering::Relaxed);
    if prev == this as usize && (now - last_qpc) < 100 * qpc_ticks_per_ms() {
        STAT_P309_WEATHER_SKIPPED.fetch_add(1, Ordering::Relaxed);
        return;
    }
    LAST_WEATHER_PTR.store(this as usize, Ordering::Relaxed);
    LAST_WEATHER_QPC.store(now, Ordering::Relaxed);
    unsafe { orig(this, method) };
}

// ==================== V2 P3-06a: GA!0x26E2EA0 CanvasViewChangeTrigger.CheckViewProjectionMatrix ====================

unsafe extern "C" fn detour_softmask_check(this: *mut u8, method: *const u8) {
    let orig: VoidThisFn = unsafe { core::mem::transmute(TRAMP_SOFTMASK_CHK.load(Ordering::Acquire)) };
    if !ENABLE_P306A_SOFTMASK_5HZ.load(Ordering::Relaxed) || !IN_RAID.load(Ordering::Relaxed) || this.is_null() {
        unsafe { orig(this, method) };
        return;
    }

    unsafe {
        let now = now_qpc();
        let slot = ptr_slot(this as usize, SOFTMASK_SLOTS - 1);
        let should_skip = RENDER_CACHES.with_mut(|c| {
            let entry = &mut c.softmask[slot];
            if entry.ptr == this as usize && (now - entry.last_qpc) < 200 * qpc_ticks_per_ms() {
                return true;
            }
            entry.ptr = this as usize;
            entry.last_qpc = now;
            false
        });
        if should_skip {
            STAT_P306A_SOFTMASK_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }
        orig(this, method);
    }
}

// ==================== V2 P1-08b: GA!0x0D12110 HideoutRepresentation.Update ====================

type HideoutUpdateFn = unsafe extern "C" fn(*mut u8, f32, *const u8);

unsafe extern "C" fn detour_hideout_update(this: *mut u8, dt: f32, method: *const u8) {
    let orig: HideoutUpdateFn = unsafe { core::mem::transmute(TRAMP_HIDEOUT_UPD.load(Ordering::Acquire)) };
    if !ENABLE_P108_HIDEOUT_1HZ.load(Ordering::Relaxed) || this.is_null() {
        let acc = unsafe {
            RENDER_CACHES.with_mut(|c| {
                let a = c.hideout_accum_dt;
                c.hideout_accum_dt = 0.0;
                a
            })
        };
        unsafe { orig(this, dt + acc, method) };
        return;
    }

    unsafe {
        if !IN_RAID.load(Ordering::Relaxed) {
            let acc = RENDER_CACHES.with_mut(|c| {
                let a = c.hideout_accum_dt;
                c.hideout_accum_dt = 0.0;
                c.hideout_last_qpc = 0;
                a
            });
            orig(this, dt + acc, method);
            return;
        }

        let now = now_qpc();
        let total_dt_opt = RENDER_CACHES.with_mut(|c| {
            if c.hideout_last_qpc != 0 && (now - c.hideout_last_qpc) < 1000 * qpc_ticks_per_ms() {
                c.hideout_accum_dt += dt;
                return None;
            }
            let total = dt + c.hideout_accum_dt;
            c.hideout_accum_dt = 0.0;
            c.hideout_last_qpc = now;
            Some(total)
        });
        match total_dt_opt {
            Some(total_dt) => orig(this, total_dt, method),
            None => {
                STAT_P108_HIDEOUT_SKIPPED.fetch_add(1, Ordering::Relaxed);
            }
        }
    }
}

// ==================== V2 P4-02: GA!0x4B62270 Flares.CalculateInstantBatches ====================
// Splits single-loop `Schedule(); Complete();` into Pass 1 (all Schedule) + Pass 2 (all Complete),
// preserving exact LightStorage cleanup (+0x024C..+0x025D) and letting vanilla run first until
// IL2CPP lazy init flags are set.

#[repr(C)]
#[derive(Clone, Copy)]
struct JobHandle16 {
    a: u64,
    b: u64,
}

type HasFlaresFn = unsafe extern "C" fn(*mut u8, *const u8) -> u8;
type UpdatePositionsFn = unsafe extern "C" fn(*mut JobHandle16, *mut u8, *const u8) -> *mut JobHandle16;
type FlareScheduleFn = unsafe extern "C" fn(*mut u8, *const JobHandle16, *const u8);
type FlareCleanupFn = unsafe extern "C" fn(*mut u8, *const u8);

unsafe extern "C" fn detour_flares_calc_instant(this: *mut u8, method: *const u8) {
    let orig: VoidThisFn = unsafe { core::mem::transmute(TRAMP_FLARES_CALC.load(Ordering::Acquire)) };
    let ga = GA_BASE.load(Ordering::Relaxed);
    if !ENABLE_P402_FLARES_BATCH.load(Ordering::Relaxed) || this.is_null() || ga == 0 {
        unsafe { orig(this, method) };
        return;
    }

    unsafe {
        // Ensure vanilla ran at least once so all IL2CPP metadata tokens are initialized!
        if *((ga + RVA_FLARES_INIT_FLAG1) as *const u8) == 0
            || *((ga + RVA_FLARES_INIT_FLAG2) as *const u8) == 0
        {
            orig(this, method);
            return;
        }

        let batches_obj = *(this.add(0x20) as *const *mut u8);
        let light_storage = *(this.add(0x18) as *const *mut u8);
        if batches_obj.is_null() || light_storage.is_null() {
            orig(this, method);
            return;
        }

        let list = *(batches_obj.add(0x20) as *const *mut u8);
        if list.is_null() {
            orig(this, method);
            return;
        }

        // Validate standard List<FlareBatch> layout (+0x10 items array, +0x18 size); fallback cleanly otherwise
        let items = *(list.add(0x10) as *const *const u8);
        let count = *(list.add(0x18) as *const i32);
        if items.is_null() || count <= 1 || count > 64 {
            orig(this, method);
            return;
        }
        let arr_len = *(items.add(0x18) as *const i32);
        if arr_len < count {
            orig(this, method);
            return;
        }

        let mut dep = JobHandle16 { a: 0, b: 0 };
        let has_flares_fn: HasFlaresFn = core::mem::transmute(ga + RVA_FLARES_HAS_FLARES);
        if has_flares_fn(list, core::ptr::null()) != 0 {
            let upd_pos_fn: UpdatePositionsFn = core::mem::transmute(ga + RVA_FLARES_UPDATE_POS);
            upd_pos_fn(&mut dep, light_storage, core::ptr::null());
        }

        let schedule_fn: FlareScheduleFn = core::mem::transmute(ga + RVA_FLARE_BATCH_SCHEDULE);
        let complete_fn: VoidThisFn = core::mem::transmute(ga + RVA_FLARE_BATCH_COMPLETE);

        // Pass 1: Schedule ALL FlareBatches concurrently before waiting on any of them!
        let n = count as usize;
        let mut ptrs = [core::ptr::null_mut::<u8>(); 64];
        for i in 0..n {
            let batch = *(items.add(0x20 + i * 8) as *const *mut u8);
            ptrs[i] = batch;
            if !batch.is_null() {
                schedule_fn(batch, &dep, core::ptr::null());
            }
        }

        // Pass 2: Complete all batches
        for i in 0..n {
            if !ptrs[i].is_null() {
                complete_fn(ptrs[i], core::ptr::null());
            }
        }

        // Exact LightStorage tail cleanup (+0x024C..+0x025D)
        if *(light_storage.add(0x28) as *const u64) != 0 {
            let cleanup_meta = *((ga + RVA_FLARES_CLEANUP_META) as *const *const u8);
            let cleanup_fn: FlareCleanupFn = core::mem::transmute(ga + RVA_FLARES_CLEANUP_FN);
            cleanup_fn(light_storage.add(0x28), cleanup_meta);
        }

        STAT_P402_FLARES_PARALLEL.fetch_add(1, Ordering::Relaxed);
    }
}

// ==================== V2.5 P4-01b (Bit 34): SceneIk Direct Native Transform Writeback ====================
// Eliminates 6x per-frame TransformAccessArray.Add rebuilds + 6x IJobParallelForTransform schedules +
// 2x JobHandle.Complete futex waits for <= 48 visible characters. 100% mathematically bit-exact!

#[repr(C)]
#[derive(Clone, Copy)]
struct Quat4 {
    x: f32,
    y: f32,
    z: f32,
    w: f32,
}

type StaticVoidFn = unsafe extern "C" fn(*const u8);
type LimbApplyFn = unsafe extern "C" fn(*const u8, i32, *const u8);
type TrGetVec3Fn = unsafe extern "C" fn(usize, *mut crate::bsg_common::Vec3);
type TrSetVec3Fn = unsafe extern "C" fn(usize, *const crate::bsg_common::Vec3);
type TrSetQuatFn = unsafe extern "C" fn(usize, *const Quat4);

#[inline(always)]
unsafe fn apply_local_pos_offset(
    native_tr: usize,
    off: crate::bsg_common::Vec3,
    get_fn: TrGetVec3Fn,
    set_fn: TrSetVec3Fn,
) {
    if off.x == 0.0 && off.y == 0.0 && off.z == 0.0 {
        return;
    }
    let mut cur = crate::bsg_common::Vec3::ZERO;
    unsafe {
        get_fn(native_tr, &mut cur);
        cur.x += off.x;
        cur.y += off.y;
        cur.z += off.z;
        set_fn(native_tr, &cur);
    }
}

unsafe extern "C" fn detour_fbbik_apply_results(method: *const u8) {
    let orig: StaticVoidFn = unsafe { core::mem::transmute(TRAMP_FBBIK_APPLY.load(Ordering::Acquire)) };
    let ga = GA_BASE.load(Ordering::Relaxed);
    if !ENABLE_V25_SCENEIK_DIRECT.load(Ordering::Relaxed) || ga == 0 {
        unsafe { orig(method) };
        return;
    }

    unsafe {
        if *((ga + RVA_FBBIK_APPLY_INIT_FLAG) as *const u8) == 0 {
            orig(method);
            return;
        }
        let klass = *((ga + RVA_FBBIK_SOLVER_CLASS) as *const usize);
        if klass < 0x10000 || *((klass + 0xE4) as *const u32) == 0 {
            orig(method);
            return;
        }
        let sf = *((klass + 0xA0) as *const *const u8);
        if sf.is_null() {
            orig(method);
            return;
        }
        let count = *(sf.add(0x1D0) as *const i32);
        if count <= 0 {
            return;
        }
        if count > 48 {
            orig(method);
            return;
        }

        let get_ptr = *((ga + RVA_TR_GET_LOCAL_POS_SLOT) as *const usize);
        let set_ptr = *((ga + RVA_TR_SET_LOCAL_POS_SLOT) as *const usize);
        if get_ptr < 0x10000 || set_ptr < 0x10000 {
            orig(method);
            return;
        }

        let res_valid = *(sf.add(0x120) as *const *const u8);
        let suppress = *(sf.add(0x0B0) as *const *const u8);
        let root_offs = *(sf.add(0x0D0) as *const *const crate::bsg_common::Vec3);
        let left_offs = *(sf.add(0x100) as *const *const crate::bsg_common::Vec3);
        let right_offs = *(sf.add(0x110) as *const *const crate::bsg_common::Vec3);
        let root_arr = *(sf.add(0x1A0) as *const *const u8);
        let left_arr = *(sf.add(0x1A8) as *const *const u8);
        let right_arr = *(sf.add(0x1B0) as *const *const u8);

        if res_valid.is_null()
            || suppress.is_null()
            || root_offs.is_null()
            || left_offs.is_null()
            || right_offs.is_null()
            || root_arr.is_null()
            || left_arr.is_null()
            || right_arr.is_null()
        {
            orig(method);
            return;
        }

        let n = count as usize;
        if (*(root_arr.add(0x18) as *const i32) as usize) < n
            || (*(left_arr.add(0x18) as *const i32) as usize) < n
            || (*(right_arr.add(0x18) as *const i32) as usize) < n
        {
            orig(method);
            return;
        }

        let get_fn: TrGetVec3Fn = core::mem::transmute(get_ptr);
        let set_fn: TrSetVec3Fn = core::mem::transmute(set_ptr);

        for i in 0..n {
            if *res_valid.add(i) == 0 || *suppress.add(i) != 0 {
                continue;
            }
            let tr_r = *(root_arr.add(0x20 + i * 8) as *const usize);
            let tr_l = *(left_arr.add(0x20 + i * 8) as *const usize);
            let tr_ri = *(right_arr.add(0x20 + i * 8) as *const usize);
            if tr_r < 0x10000 || tr_l < 0x10000 || tr_ri < 0x10000 {
                continue;
            }
            let nat_r = *((tr_r + 0x10) as *const usize);
            let nat_l = *((tr_l + 0x10) as *const usize);
            let nat_ri = *((tr_ri + 0x10) as *const usize);
            if nat_r < 0x10000 || nat_l < 0x10000 || nat_ri < 0x10000 {
                continue;
            }

            apply_local_pos_offset(nat_r, *root_offs.add(i), get_fn, set_fn);
            apply_local_pos_offset(nat_l, *left_offs.add(i), get_fn, set_fn);
            apply_local_pos_offset(nat_ri, *right_offs.add(i), get_fn, set_fn);
        }

        STAT_V25_SCENEIK_DIRECT.fetch_add(1, Ordering::Relaxed);
    }
}

unsafe extern "C" fn detour_limb_apply_rotations(
    data: *const u8,
    entry_count: i32,
    method: *const u8,
) {
    let orig: LimbApplyFn = unsafe { core::mem::transmute(TRAMP_LIMB_APPLY.load(Ordering::Acquire)) };
    let ga = GA_BASE.load(Ordering::Relaxed);
    if !ENABLE_V25_SCENEIK_DIRECT.load(Ordering::Relaxed) || data.is_null() || ga == 0 {
        unsafe { orig(data, entry_count, method) };
        return;
    }

    if entry_count <= 0 {
        return;
    }
    if entry_count > 48 {
        unsafe { orig(data, entry_count, method) };
        return;
    }

    unsafe {
        if *((ga + RVA_LIMB_APPLY_INIT_FLAG) as *const u8) == 0 {
            orig(data, entry_count, method);
            return;
        }
        let set_rot_ptr = *((ga + RVA_TR_SET_ROT_SLOT) as *const usize);
        if set_rot_ptr < 0x10000 {
            orig(data, entry_count, method);
            return;
        }

        let res_valid = *(data.add(0x00) as *const *const u8);
        let r1_buf = *(data.add(0x10) as *const *const Quat4);
        let r2_buf = *(data.add(0x20) as *const *const Quat4);
        let r3_buf = *(data.add(0x30) as *const *const Quat4);
        let b1_arr = *(data.add(0x40) as *const *const u8);
        let b2_arr = *(data.add(0x48) as *const *const u8);
        let b3_arr = *(data.add(0x50) as *const *const u8);

        if res_valid.is_null()
            || r1_buf.is_null()
            || r2_buf.is_null()
            || r3_buf.is_null()
            || b1_arr.is_null()
            || b2_arr.is_null()
            || b3_arr.is_null()
        {
            orig(data, entry_count, method);
            return;
        }

        let n = entry_count as usize;
        if (*(b1_arr.add(0x18) as *const i32) as usize) < n
            || (*(b2_arr.add(0x18) as *const i32) as usize) < n
            || (*(b3_arr.add(0x18) as *const i32) as usize) < n
        {
            orig(data, entry_count, method);
            return;
        }

        let set_rot: TrSetQuatFn = core::mem::transmute(set_rot_ptr);

        // Apply parent -> child (Bone1 -> Bone2 -> Bone3) so each child's world rotation
        // resolves cleanly against its parent's freshly updated rotation!
        for i in 0..n {
            if *res_valid.add(i) == 0 {
                continue;
            }
            let t1 = *(b1_arr.add(0x20 + i * 8) as *const usize);
            let t2 = *(b2_arr.add(0x20 + i * 8) as *const usize);
            let t3 = *(b3_arr.add(0x20 + i * 8) as *const usize);
            if t1 < 0x10000 || t2 < 0x10000 || t3 < 0x10000 {
                continue;
            }
            let nat1 = *((t1 + 0x10) as *const usize);
            let nat2 = *((t2 + 0x10) as *const usize);
            let nat3 = *((t3 + 0x10) as *const usize);
            if nat1 < 0x10000 || nat2 < 0x10000 || nat3 < 0x10000 {
                continue;
            }

            let q1 = *r1_buf.add(i);
            let q2 = *r2_buf.add(i);
            let q3 = *r3_buf.add(i);
            if (q1.x * q1.x + q1.y * q1.y + q1.z * q1.z + q1.w * q1.w) > 1e-8 {
                set_rot(nat1, &q1);
            }
            if (q2.x * q2.x + q2.y * q2.y + q2.z * q2.z + q2.w * q2.w) > 1e-8 {
                set_rot(nat2, &q2);
            }
            if (q3.x * q3.x + q3.y * q3.y + q3.z * q3.z + q3.w * q3.w) > 1e-8 {
                set_rot(nat3, &q3);
            }
        }

        STAT_V25_SCENEIK_DIRECT.fetch_add(1, Ordering::Relaxed);
    }
}
