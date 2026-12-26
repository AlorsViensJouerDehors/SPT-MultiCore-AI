use core::sync::atomic::{AtomicBool, AtomicI64, AtomicU64, AtomicUsize, Ordering};

use crate::bsg_common::{
    Bounds, GA_BASE, IN_RAID, Plane, is_ai_player, now_qpc, ptr_slot, qpc_ticks_per_ms,
};
use crate::hook::{AtomicCodePatch, InlineHook, RelaySlab};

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

// ==================== Hooks ====================
static mut HOOK_CLOUDS_LATE: InlineHook = InlineHook::empty();
static mut HOOK_SCOPE_RECORD: InlineHook = InlineHook::empty();
static mut HOOK_SCOPE_FRUSTUM: InlineHook = InlineHook::empty();
static mut HOOK_FBBIK_UPDATE: InlineHook = InlineHook::empty();
static mut HOOK_MUZZLE_UPD: InlineHook = InlineHook::empty();
static mut HOOK_OVERHEAT_LATE: InlineHook = InlineHook::empty();
static mut HOOK_IS_BLITTABLE: InlineHook = InlineHook::empty();
static mut HOOK_WEATHER_CTRL: InlineHook = InlineHook::empty();
static mut HOOK_SOFTMASK_CHK: InlineHook = InlineHook::empty();
static mut HOOK_HIDEOUT_UPD: InlineHook = InlineHook::empty();
static mut HOOK_FLARES_CALC: InlineHook = InlineHook::empty();
static mut PATCH_LOOT_LOG_SKIP: AtomicCodePatch = AtomicCodePatch::empty();

// ==================== Fixed-Size Caches ====================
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
static mut SCOPE_CACHE: [ScopeEntry; SCOPE_SLOTS] = [ScopeEntry::empty(); SCOPE_SLOTS];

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
static mut MUZZLE_CACHE: [MuzzleEntry; MUZZLE_SLOTS] = [MuzzleEntry::empty(); MUZZLE_SLOTS];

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
static mut SOFTMASK_CACHE: [SoftMaskEntry; SOFTMASK_SLOTS] = [SoftMaskEntry::empty(); SOFTMASK_SLOTS];

static mut HIDEOUT_ACCUM_DT: f32 = 0.0;
static mut HIDEOUT_LAST_QPC: i64 = 0;

// ==================== Install / Uninstall / Reset ====================

pub unsafe fn install_all(ga_base: usize, slab: &RelaySlab) -> u64 {
    let mut mask: u64 = 0;

    if let Ok(h) = unsafe {
        InlineHook::install(slab, ga_base + RVA_CLOUDS_LATE_UPDATE, detour_clouds_late as *const () as usize, &SIG_CLOUDS_LATE_UPDATE)
    } {
        unsafe { HOOK_CLOUDS_LATE = h };
        mask |= 1u64 << 8;
    }

    let mut scope_ok = 0u32;
    if let Ok(h) = unsafe {
        InlineHook::install(slab, ga_base + RVA_SCOPE_RECORD_MASK, detour_scope_record_mask as *const () as usize, &SIG_SCOPE_RECORD_MASK)
    } {
        unsafe { HOOK_SCOPE_RECORD = h };
        scope_ok |= 1;
    }
    if let Ok(h) = unsafe {
        InlineHook::install(slab, ga_base + RVA_SCOPE_IS_IN_FRUSTUM, detour_scope_is_in_frustum as *const () as usize, &SIG_SCOPE_IS_IN_FRUSTUM)
    } {
        unsafe { HOOK_SCOPE_FRUSTUM = h };
        scope_ok |= 2;
    }
    if scope_ok == 3 {
        mask |= 1u64 << 10;
    }

    if let Ok(h) = unsafe {
        InlineHook::install(slab, ga_base + RVA_PLAYER_FBBIK_UPDATE, detour_fbbik_update as *const () as usize, &SIG_PLAYER_FBBIK_UPDATE)
    } {
        unsafe { HOOK_FBBIK_UPDATE = h };
        mask |= 1u64 << 14;
    }

    if let Ok(h) = unsafe {
        InlineHook::install(slab, ga_base + RVA_MUZZLE_UPD_EFFECTS, detour_muzzle_update_effects as *const () as usize, &SIG_MUZZLE_UPD_EFFECTS)
    } {
        unsafe { HOOK_MUZZLE_UPD = h };
        mask |= 1u64 << 16;
    }

    if let Ok(h) = unsafe {
        InlineHook::install(slab, ga_base + RVA_WEAPON_OVERHEAT_LATE, detour_weapon_overheat_late as *const () as usize, &SIG_WEAPON_OVERHEAT_LATE)
    } {
        unsafe { HOOK_OVERHEAT_LATE = h };
        mask |= 1u64 << 17;
    }

    if let Ok(h) = unsafe {
        InlineHook::install(slab, ga_base + RVA_IS_ARRAY_BLITTABLE, detour_is_array_blittable as *const () as usize, &SIG_IS_ARRAY_BLITTABLE)
    } {
        unsafe { HOOK_IS_BLITTABLE = h };
        mask |= 1u64 << 18;
    }

    if let Ok(h) = unsafe {
        InlineHook::install(slab, ga_base + RVA_WEATHER_CONTROL, detour_weather_control as *const () as usize, &SIG_WEATHER_CONTROL)
    } {
        unsafe { HOOK_WEATHER_CTRL = h };
        mask |= 1u64 << 19;
    }

    if let Ok(h) = unsafe {
        InlineHook::install(slab, ga_base + RVA_SOFTMASK_CHECK, detour_softmask_check as *const () as usize, &SIG_SOFTMASK_CHECK)
    } {
        unsafe { HOOK_SOFTMASK_CHK = h };
        mask |= 1u64 << 20;
    }

    if let Ok(h) = unsafe {
        InlineHook::install(slab, ga_base + RVA_HIDEOUT_UPDATE, detour_hideout_update as *const () as usize, &SIG_HIDEOUT_UPDATE)
    } {
        unsafe { HOOK_HIDEOUT_UPD = h };
        mask |= 1u64 << 21;
    }

    if let Ok(h) = unsafe {
        InlineHook::install(slab, ga_base + RVA_FLARES_CALC_INSTANT, detour_flares_calc_instant as *const () as usize, &SIG_FLARES_CALC_INSTANT)
    } {
        unsafe { HOOK_FLARES_CALC = h };
        mask |= 1u64 << 22;
    }

    if let Ok(p) = unsafe {
        AtomicCodePatch::verify(ga_base + RVA_LOOT_REGCULL_LOG, &SIG_LOOT_REGCULL_LOG, &PATCH_LOOT_REGCULL_SKIP)
    } {
        unsafe { PATCH_LOOT_LOG_SKIP = p };
        mask |= 1u64 << 26;
    }

    mask
}

pub unsafe fn set_loot_log_skip(enable: bool) -> bool {
    unsafe { PATCH_LOOT_LOG_SKIP.set_active(enable) }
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
    unsafe {
        let _ = PATCH_LOOT_LOG_SKIP.set_active(false);
        HOOK_CLOUDS_LATE.uninstall();
        HOOK_SCOPE_RECORD.uninstall();
        HOOK_SCOPE_FRUSTUM.uninstall();
        HOOK_FBBIK_UPDATE.uninstall();
        HOOK_MUZZLE_UPD.uninstall();
        HOOK_OVERHEAT_LATE.uninstall();
        HOOK_IS_BLITTABLE.uninstall();
        HOOK_WEATHER_CTRL.uninstall();
        HOOK_SOFTMASK_CHK.uninstall();
        HOOK_HIDEOUT_UPD.uninstall();
        HOOK_FLARES_CALC.uninstall();
    }
}

pub unsafe fn reset_caches() {
    LAST_CLOUDS_PTR.store(0, Ordering::Relaxed);
    LAST_CLOUDS_QPC.store(0, Ordering::Relaxed);
    LAST_WEATHER_PTR.store(0, Ordering::Relaxed);
    LAST_WEATHER_QPC.store(0, Ordering::Relaxed);
    SCOPE_PASS_EPOCH.fetch_add(1, Ordering::Relaxed);
    unsafe {
        SCOPE_CACHE = [ScopeEntry::empty(); SCOPE_SLOTS];
        MUZZLE_CACHE = [MuzzleEntry::empty(); MUZZLE_SLOTS];
        SOFTMASK_CACHE = [SoftMaskEntry::empty(); SOFTMASK_SLOTS];
        HIDEOUT_ACCUM_DT = 0.0;
        HIDEOUT_LAST_QPC = 0;
    }
}

// ==================== V2 P3-01: GA!0x4A4D790 Clouds.LateUpdate (85Hz -> 10Hz) ====================

type VoidThisFn = unsafe extern "C" fn(*mut u8, *const u8);

unsafe extern "C" fn detour_clouds_late(this: *mut u8, method: *const u8) {
    let orig: VoidThisFn = unsafe { core::mem::transmute(HOOK_CLOUDS_LATE.trampoline) };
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
    let orig: VoidThisFn = unsafe { core::mem::transmute(HOOK_SCOPE_RECORD.trampoline) };
    unsafe { orig(this, method) };
}

type IsInFrustumFn = unsafe extern "C" fn(*mut u8, *mut u8, *const u8) -> u8;
type GetBoundsInjectedFn = unsafe extern "C" fn(usize, *mut Bounds);

unsafe extern "C" fn detour_scope_is_in_frustum(this: *mut u8, renderer: *mut u8, method: *const u8) -> u8 {
    let orig: IsInFrustumFn = unsafe { core::mem::transmute(HOOK_SCOPE_FRUSTUM.trampoline) };
    if !ENABLE_P303_SCOPE_6M_CULL.load(Ordering::Relaxed) || this.is_null() || renderer.is_null() {
        return unsafe { orig(this, renderer, method) };
    }

    unsafe {
        let epoch = SCOPE_PASS_EPOCH.load(Ordering::Relaxed);
        let now = now_qpc();
        let slot = ptr_slot(renderer as usize, SCOPE_SLOTS - 1);
        let entry = &mut SCOPE_CACHE[slot];

        // 1) Same RecordScopeMask pass dedup (DrawCollimatorCrosshair reuses DrawCollimatorMask result!)
        if entry.renderer == renderer as usize && entry.pass_epoch == epoch {
            STAT_P303_SCOPE_CULLED.fetch_add(1, Ordering::Relaxed);
            return entry.pass_result;
        }

        // 2) Far-collimator short cooldown (>10m behind walls cannot teleport to face in <80ms)
        if entry.renderer == renderer as usize
            && entry.is_far
            && (now - entry.far_qpc) < 80 * qpc_ticks_per_ms()
        {
            entry.pass_epoch = epoch;
            entry.pass_result = 0;
            STAT_P303_SCOPE_CULLED.fetch_add(1, Ordering::Relaxed);
            return 0;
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
                entry.renderer = renderer as usize;
                entry.pass_epoch = epoch;
                entry.pass_result = 0;
                entry.is_far = depth > 10.0;
                entry.far_qpc = now;
                STAT_P303_SCOPE_CULLED.fetch_add(1, Ordering::Relaxed);
                return 0;
            }
        }

        let res = orig(this, renderer, method);
        entry.renderer = renderer as usize;
        entry.pass_epoch = epoch;
        entry.pass_result = res;
        entry.is_far = false;
        res
    }
}

// ==================== V2 P4-01a: GA!0x25C3B60 EFT.Player.FBBIKUpdate (AI > 15m skip Register) ====================

type FbbikUpdateFn = unsafe extern "C" fn(*mut u8, f32, *const u8);

unsafe extern "C" fn detour_fbbik_update(player: *mut u8, distance: f32, method: *const u8) {
    let orig: FbbikUpdateFn = unsafe { core::mem::transmute(HOOK_FBBIK_UPDATE.trampoline) };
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
    let orig: VoidThisFn = unsafe { core::mem::transmute(HOOK_MUZZLE_UPD.trampoline) };
    if !ENABLE_P104_MUZZLE_COOL.load(Ordering::Relaxed) || mm.is_null() {
        unsafe { orig(mm, method) };
        return;
    }

    unsafe {
        let t_after_end = *mm.add(0xC4);
        let slot = ptr_slot(mm as usize, MUZZLE_SLOTS - 1);
        let entry = &mut MUZZLE_CACHE[slot];

        if t_after_end == 0 {
            if entry.ptr == mm as usize {
                entry.cool_since_qpc = 0;
            }
            orig(mm, method);
            return;
        }

        let now = now_qpc();
        if entry.ptr != mm as usize || entry.cool_since_qpc == 0 {
            entry.ptr = mm as usize;
            entry.cool_since_qpc = now;
            orig(mm, method);
            return;
        }

        // Keep updating smoke trails for 3.0 seconds after shot ends, then skip cold gun Transform reads!
        if (now - entry.cool_since_qpc) >= 3000 * qpc_ticks_per_ms() {
            STAT_P104_MUZZLE_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }
        orig(mm, method);
    }
}

// ==================== V2 P1-07: GA!0x1D4FF30 WeaponOverHeatSystem.LateUpdateComponent ====================

type OverheatLateFn = unsafe extern "C" fn(*mut u8, *mut u8, *const u8);

unsafe extern "C" fn detour_weapon_overheat_late(sys: *mut u8, wp: *mut u8, method: *const u8) {
    let orig: OverheatLateFn = unsafe { core::mem::transmute(HOOK_OVERHEAT_LATE.trampoline) };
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
    let orig: IsArrayBlittableFn = unsafe { core::mem::transmute(HOOK_IS_BLITTABLE.trampoline) };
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
    let orig: VoidThisFn = unsafe { core::mem::transmute(HOOK_WEATHER_CTRL.trampoline) };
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
    let orig: VoidThisFn = unsafe { core::mem::transmute(HOOK_SOFTMASK_CHK.trampoline) };
    if !ENABLE_P306A_SOFTMASK_5HZ.load(Ordering::Relaxed) || !IN_RAID.load(Ordering::Relaxed) || this.is_null() {
        unsafe { orig(this, method) };
        return;
    }

    unsafe {
        let now = now_qpc();
        let slot = ptr_slot(this as usize, SOFTMASK_SLOTS - 1);
        let entry = &mut SOFTMASK_CACHE[slot];
        if entry.ptr == this as usize && (now - entry.last_qpc) < 200 * qpc_ticks_per_ms() {
            STAT_P306A_SOFTMASK_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }
        entry.ptr = this as usize;
        entry.last_qpc = now;
        orig(this, method);
    }
}

// ==================== V2 P1-08b: GA!0x0D12110 HideoutRepresentation.Update ====================

type HideoutUpdateFn = unsafe extern "C" fn(*mut u8, f32, *const u8);

unsafe extern "C" fn detour_hideout_update(this: *mut u8, dt: f32, method: *const u8) {
    let orig: HideoutUpdateFn = unsafe { core::mem::transmute(HOOK_HIDEOUT_UPD.trampoline) };
    if !ENABLE_P108_HIDEOUT_1HZ.load(Ordering::Relaxed) || this.is_null() {
        unsafe {
            let acc = HIDEOUT_ACCUM_DT;
            HIDEOUT_ACCUM_DT = 0.0;
            orig(this, dt + acc, method);
        }
        return;
    }

    unsafe {
        if !IN_RAID.load(Ordering::Relaxed) {
            let acc = HIDEOUT_ACCUM_DT;
            HIDEOUT_ACCUM_DT = 0.0;
            HIDEOUT_LAST_QPC = 0;
            orig(this, dt + acc, method);
            return;
        }

        let now = now_qpc();
        if HIDEOUT_LAST_QPC != 0 && (now - HIDEOUT_LAST_QPC) < 1000 * qpc_ticks_per_ms() {
            HIDEOUT_ACCUM_DT += dt;
            STAT_P108_HIDEOUT_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }

        let total_dt = dt + HIDEOUT_ACCUM_DT;
        HIDEOUT_ACCUM_DT = 0.0;
        HIDEOUT_LAST_QPC = now;
        orig(this, total_dt, method);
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
    let orig: VoidThisFn = unsafe { core::mem::transmute(HOOK_FLARES_CALC.trampoline) };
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
