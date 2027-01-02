use core::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, AtomicUsize, Ordering};
use std::sync::Mutex;

use crate::bsg_common::{
    GA_BASE, HOSTILITY_INTERVAL_MS, IN_RAID, SHARED_NAVMESH_PATH_PTR, Vec3, is_ai_player,
    is_physical_t23, is_player_t23, now_qpc, ptr_slot, qpc_ticks_per_ms,
};
use crate::hook::{HookError, HookGroup, HookTransaction, RelaySlab, StubBuilder};
use crate::sync_primitives::MainThreadCell;

// ==================== Verified GameAssembly.dll AI & Audio RVAs ====================
const RVA_HOSTILITY_UPDATE_ALL: usize = 0x1BA5A40; // BotGroupHostility.UpdateHostilityStatusForAllPlayers (ICF=1)
const RVA_AUDIO_CULL_GET_POS: usize = 0x22328D0;   // AudioSourceCullingHandler.GetPosition (ICF=1)
const RVA_BETTER_SOURCE_MANUAL: usize = 0x1E390A0; // BetterSource.ManualUpdate (ICF=1)
const RVA_SPRING_MAG_UPDATE: usize = 0x08659C0;    // SpringMagazineVisual.Update/CheckDiff (ICF=2!)
const RVA_HEAL_NODE_UPDATE: usize = 0x1CD83A0;     // HealNode.UpdateNodeByBrain (ICF=1, verified caller!)
const RVA_SURG_KIT_MID: usize = 0x1ABC6C0 + 0x0215;     // GA!0x1ABC8D5 movzx ebp,al; call AILogger.get_Instance
const RVA_SURG_KIT_RET: usize = 0x1ABC6C0 + 0x032F;     // GA!0x1ABC9EF fail epilogue
const RVA_AI_LOGGER_INSTANCE: usize = 0x1E7C570;        // AILogger.get_Instance
const RVA_MEASURE_STEP_SHARED: usize = 0x3180100;  // AICoreAgent`1.MeasureStep (shared generic)
const RVA_AI_TASK_UPDATE_GROUP: usize = 0x1B97740; // AIRegularTaskGroup.UpdateGroup (ICF=1)
const RVA_FIND_PATH: usize = 0x1AE27C0;            // BotPathFinderCorePoints.FindPath (ICF=1)
// v2.1 verified ICF=1 RVAs
const RVA_FIREARM_SET_AIM: usize = 0x0782010;      // EFT.Player+FirearmController.SetAim(bool)
const RVA_HEALTH_CTRL_UPDATE: usize = 0x25F1210;   // EFT.Player.HealthControllerUpdate(float)
const RVA_PHYSICAL_UPDATE: usize = 0x1D5A140;      // Physical.Update(float)
const RVA_MALFUNCTION_SHALL_USE: usize = 0x1577AD0; // MalfunctionLayer.ShallUseNow()
// v2.5 verified ICF=1 RVA
const RVA_METAXR_ACOUSTIC_LATE: usize = 0x4447EA0; // MetaXRAcousticGeometry.LateUpdate()

// Helper RVAs verified from disassembly
const RVA_AI_TASK_INIT_FLAG: usize = 0x75E9ECF;
const RVA_TIME_DELTATIME_SLOT: usize = 0x76007D8;
const RVA_CEIL_TO_INT: usize = 0x07003F0;
const RVA_GET_CURRENT_TIME: usize = 0x1211E50;
const RVA_INTERFACE_CALL_FLOAT: usize = 0x000F9A0;
const RVA_AI_TASK_IFACE_META: usize = 0x72E7418;

const RVA_FIND_PATH_INIT_FLAG: usize = 0x75E9B12;
const RVA_NAVMESH_CLEAR_CORNERS: usize = 0x545CD60;
const RVA_NAVMESH_CALC_SLOT: usize = 0x75FD258;
const RVA_NAVMESH_STATUS_SLOT: usize = 0x75FD2C8;
const RVA_NAVMESH_GET_CORNERS: usize = 0x545CEB0;
const RVA_GC_WBARRIER_FLAG: usize = 0x75E1EC0;
const RVA_GC_WRITE_BARRIER: usize = 0x05D32F0;

// Exact verified byte signatures (dumped directly from GameAssembly.dll)
const SIG_HOSTILITY_UPDATE: [u8; 7] = [0x48, 0x8B, 0xC4, 0x48, 0x89, 0x58, 0x10];
const SIG_AUDIO_CULL_GET_POS: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x10];
const SIG_BETTER_SOURCE_MANUAL: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x10];
const SIG_SPRING_MAG_UPDATE: [u8; 6] = [0x40, 0x55, 0x48, 0x83, 0xEC, 0x30];
const SIG_HEAL_NODE_UPDATE: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x08];
const SIG_SURG_KIT_MID: [u8; 8] = [0x0F, 0xB6, 0xE8, 0xE8, 0x93, 0xFC, 0x3B, 0x00];
const SIG_MEASURE_STEP_SHARED: [u8; 7] = [0x48, 0x8B, 0xC4, 0x4C, 0x89, 0x48, 0x20];
const SIG_AI_TASK_UPDATE_GROUP: [u8; 6] = [0x40, 0x53, 0x48, 0x83, 0xEC, 0x30];
const SIG_FIND_PATH: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x08];
const SIG_FIREARM_SET_AIM: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x18];
const SIG_HEALTH_CTRL_UPDATE: [u8; 6] = [0x40, 0x53, 0x48, 0x83, 0xEC, 0x30];
const SIG_PHYSICAL_UPDATE: [u8; 6] = [0x40, 0x53, 0x48, 0x83, 0xEC, 0x30];
const SIG_MALFUNCTION_SHALL_USE: [u8; 8] = [0x48, 0x83, 0xEC, 0x28, 0x48, 0x8B, 0x41, 0x28];
const SIG_METAXR_ACOUSTIC_LATE: [u8; 6] = [0x48, 0x89, 0x4C, 0x24, 0x08, 0x53];

// ==================== Feature Gates ====================
pub static ENABLE_G1C_HOSTILITY_RUST: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P103_AUDIO_CULL_POS: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P108_AUDIO_MAG_CLEANUP: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P202_HEAL_LOG_FIX: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P203A_MEASURE_STEP: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P204A_AI_TASK_NOALLOC: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P207A_NAVMESH_REUSE: AtomicBool = AtomicBool::new(false);
pub static ENABLE_V21_SET_AIM_DEDUP: AtomicBool = AtomicBool::new(false);
pub static ENABLE_V21_FAR_HEALTH_STAMINA: AtomicBool = AtomicBool::new(false);
pub static ENABLE_V21_MALFUNCTION_CACHE: AtomicBool = AtomicBool::new(false);
pub static ENABLE_V25_METAXR_STATIC: AtomicBool = AtomicBool::new(false);

static HOSTILITY_DIRTY_EPOCH: AtomicU32 = AtomicU32::new(1);

// ==================== Telemetry ====================
pub static STAT_G1C_TOTAL: AtomicU64 = AtomicU64::new(0);
pub static STAT_G1C_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P103_AUDIO_HITS: AtomicU64 = AtomicU64::new(0);
pub static STAT_P108_BETTER_SRC_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P108_SPRING_MAG_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P202_HEAL_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P202_SURG_LOG_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P203A_MEASURE_BYPASSED: AtomicU64 = AtomicU64::new(0);
pub static STAT_P204A_NOALLOC_CALLS: AtomicU64 = AtomicU64::new(0);
pub static STAT_P207A_NAVMESH_REUSED: AtomicU64 = AtomicU64::new(0);
pub static STAT_V21_SET_AIM_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_V21_HEALTH_STAMINA_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_V21_MALFUNCTION_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_V25_METAXR_SKIPPED: AtomicU64 = AtomicU64::new(0);

// ==================== Hooks & Trampolines (RAII HookGroup, ZERO static mut!) ====================
static INSTALLED_HOOKS: Mutex<Vec<HookGroup>> = Mutex::new(Vec::new());

static TRAMP_HOSTILITY: AtomicUsize = AtomicUsize::new(0);
static TRAMP_AUDIO_CULL_POS: AtomicUsize = AtomicUsize::new(0);
static TRAMP_BETTER_SOURCE: AtomicUsize = AtomicUsize::new(0);
static TRAMP_SPRING_MAG: AtomicUsize = AtomicUsize::new(0);
static TRAMP_HEAL_NODE: AtomicUsize = AtomicUsize::new(0);
static TRAMP_MEASURE_STEP_SHARED: AtomicUsize = AtomicUsize::new(0);
static TARGET_MEASURE_STEP_SHARED: AtomicUsize = AtomicUsize::new(0);
static TRAMP_MEASURE_STEP_SPEC: AtomicUsize = AtomicUsize::new(0);
static TRAMP_AI_TASK_GROUP: AtomicUsize = AtomicUsize::new(0);
static TRAMP_FIND_PATH: AtomicUsize = AtomicUsize::new(0);
static TRAMP_FIREARM_SET_AIM: AtomicUsize = AtomicUsize::new(0);
static TRAMP_HEALTH_CTRL_UPDATE: AtomicUsize = AtomicUsize::new(0);
static TRAMP_PHYSICAL_UPDATE: AtomicUsize = AtomicUsize::new(0);
static TRAMP_MALFUNCTION_SHALL_USE: AtomicUsize = AtomicUsize::new(0);
static TRAMP_METAXR_ACOUSTIC_LATE: AtomicUsize = AtomicUsize::new(0);
static FN_COMP_GET_TRANSFORM: AtomicUsize = AtomicUsize::new(0);

// ==================== Fixed-Size Caches ====================
const HOSTILITY_SLOTS: usize = 128;
#[derive(Clone, Copy)]
struct HostilityCacheEntry {
    ptr: usize,
    epoch: u32,
    next_qpc: i64,
}
impl HostilityCacheEntry {
    const fn empty() -> Self {
        Self { ptr: 0, epoch: 0, next_qpc: 0 }
    }
}


const AUDIO_POS_SLOTS: usize = 2048;
#[derive(Clone, Copy)]
struct AudioPosEntry {
    src_ptr: usize,
    native_ptr: usize,
    native_tr: usize,
    pos: Vec3,
    last_qpc: i64,
    still_streak: u8,
}
impl AudioPosEntry {
    const fn empty() -> Self {
        Self {
            src_ptr: 0,
            native_ptr: 0,
            native_tr: 0,
            pos: Vec3::ZERO,
            last_qpc: 0,
            still_streak: 0,
        }
    }
}


/// Verified directly from UnityPlayer.dll (`UP!0x1171BE0` -> `UP!0x1171C30 + 0x26`):
/// `Transform::GetPosition` reads `access = *(Transform* + 0x50)`, `hierarchy = *(access)`,
/// and checks `*(u64*)(hierarchy + 0x68) != 0` before calling `SyncJobFence` (`WaitForJobGroup`).
#[inline(always)]
unsafe fn is_transform_job_fence_busy(native_tr: usize) -> bool {
    if native_tr < 0x10000 {
        return false;
    }
    unsafe {
        let access_ptr = *((native_tr + 0x50) as *const usize);
        if access_ptr < 0x10000 {
            return false;
        }
        let hierarchy = *(access_ptr as *const usize);
        if hierarchy < 0x10000 {
            return false;
        }
        *((hierarchy + 0x68) as *const u64) != 0
    }
}

const BETTER_SRC_SLOTS: usize = 512;
#[derive(Clone, Copy)]
struct BetterSrcEntry {
    ptr: usize,
    last_qpc: i64,
}
impl BetterSrcEntry {
    const fn empty() -> Self {
        Self { ptr: 0, last_qpc: 0 }
    }
}


const SPRING_MAG_SLOTS: usize = 256;
#[derive(Clone, Copy)]
struct SpringMagEntry {
    ptr: usize,
    last_qpc: i64,
}
impl SpringMagEntry {
    const fn empty() -> Self {
        Self { ptr: 0, last_qpc: 0 }
    }
}


const HEAL_NODE_SLOTS: usize = 128;
#[derive(Clone, Copy)]
struct HealNodeEntry {
    node_ptr: usize,
    retry_qpc: i64,
}
impl HealNodeEntry {
    const fn empty() -> Self {
        Self { node_ptr: 0, retry_qpc: 0 }
    }
}


const SET_AIM_SLOTS: usize = 256;
#[derive(Clone, Copy)]
struct SetAimEntry {
    fc_ptr: usize,
    last_false_qpc: i64,
}
impl SetAimEntry {
    const fn empty() -> Self {
        Self { fc_ptr: 0, last_false_qpc: 0 }
    }
}


const DT_ACCUM_SLOTS: usize = 256;
#[derive(Clone, Copy)]
struct DtAccumEntry {
    ptr: usize,
    last_flush_qpc: i64,
    accum_dt: f32,
}
impl DtAccumEntry {
    const fn empty() -> Self {
        Self { ptr: 0, last_flush_qpc: 0, accum_dt: 0.0 }
    }
}


const MALF_SLOTS: usize = 128;
#[derive(Clone, Copy)]
struct MalfEntry {
    layer_ptr: usize,
    last_false_qpc: i64,
}
impl MalfEntry {
    const fn empty() -> Self {
        Self { layer_ptr: 0, last_false_qpc: 0 }
    }
}


const METAXR_SLOTS: usize = 2048;
#[derive(Clone, Copy)]
struct MetaXrEntry {
    ptr: usize,
    last_qpc: i64,
}
impl MetaXrEntry {
    const fn empty() -> Self {
        Self { ptr: 0, last_qpc: 0 }
    }
}
struct AiAudioCaches {
    hostility: [HostilityCacheEntry; HOSTILITY_SLOTS],
    hostility_stagger: u32,
    audio_pos: [AudioPosEntry; AUDIO_POS_SLOTS],
    better_src: [BetterSrcEntry; BETTER_SRC_SLOTS],
    spring_mag: [SpringMagEntry; SPRING_MAG_SLOTS],
    heal_node: [HealNodeEntry; HEAL_NODE_SLOTS],
    set_aim: [SetAimEntry; SET_AIM_SLOTS],
    health_accum: [DtAccumEntry; DT_ACCUM_SLOTS],
    physical_accum: [DtAccumEntry; DT_ACCUM_SLOTS],
    malf: [MalfEntry; MALF_SLOTS],
    metaxr: [MetaXrEntry; METAXR_SLOTS],
}

impl AiAudioCaches {
    const fn new() -> Self {
        Self {
            hostility: [HostilityCacheEntry::empty(); HOSTILITY_SLOTS],
            hostility_stagger: 0,
            audio_pos: [AudioPosEntry::empty(); AUDIO_POS_SLOTS],
            better_src: [BetterSrcEntry::empty(); BETTER_SRC_SLOTS],
            spring_mag: [SpringMagEntry::empty(); SPRING_MAG_SLOTS],
            heal_node: [HealNodeEntry::empty(); HEAL_NODE_SLOTS],
            set_aim: [SetAimEntry::empty(); SET_AIM_SLOTS],
            health_accum: [DtAccumEntry::empty(); DT_ACCUM_SLOTS],
            physical_accum: [DtAccumEntry::empty(); DT_ACCUM_SLOTS],
            malf: [MalfEntry::empty(); MALF_SLOTS],
            metaxr: [MetaXrEntry::empty(); METAXR_SLOTS],
        }
    }

    fn reset(&mut self) {
        self.hostility = [HostilityCacheEntry::empty(); HOSTILITY_SLOTS];
        self.hostility_stagger = 0;
        self.audio_pos = [AudioPosEntry::empty(); AUDIO_POS_SLOTS];
        self.better_src = [BetterSrcEntry::empty(); BETTER_SRC_SLOTS];
        self.spring_mag = [SpringMagEntry::empty(); SPRING_MAG_SLOTS];
        self.heal_node = [HealNodeEntry::empty(); HEAL_NODE_SLOTS];
        self.set_aim = [SetAimEntry::empty(); SET_AIM_SLOTS];
        self.health_accum = [DtAccumEntry::empty(); DT_ACCUM_SLOTS];
        self.physical_accum = [DtAccumEntry::empty(); DT_ACCUM_SLOTS];
        self.malf = [MalfEntry::empty(); MALF_SLOTS];
        self.metaxr = [MetaXrEntry::empty(); METAXR_SLOTS];
    }
}

static AI_AUDIO_CACHES: MainThreadCell<AiAudioCaches> = MainThreadCell::new(AiAudioCaches::new());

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

    // Bit 6: M4-G1c BotGroupHostility
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_HOSTILITY_UPDATE_ALL,
            detour_hostility_update as *const () as usize,
            &SIG_HOSTILITY_UPDATE,
            &TRAMP_HOSTILITY,
        )
    } {
        mask |= 1u64 << 6;
    }

    // Bit 9: V2 P1-03 AudioSourceCullingHandler.GetPosition
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_AUDIO_CULL_GET_POS,
            detour_audio_cull_get_pos as *const () as usize,
            &SIG_AUDIO_CULL_GET_POS,
            &TRAMP_AUDIO_CULL_POS,
        )
    } {
        unsafe {
            // Dynamically resolve Component.get_transform after verifying full 6B pattern at GA!0x22328D0 + 0x16:
            // `33 D2 49 8B C8 E8` (`xor edx, edx; mov rcx, r8; call rel32`)
            const SIG_CALL_GET_TR: [u8; 6] = [0x33, 0xD2, 0x49, 0x8B, 0xC8, 0xE8];
            let pat = core::slice::from_raw_parts((ga_base + RVA_AUDIO_CULL_GET_POS + 0x16) as *const u8, 6);
            if pat == SIG_CALL_GET_TR {
                let rel = core::ptr::read_unaligned((ga_base + RVA_AUDIO_CULL_GET_POS + 0x1C) as *const i32) as isize;
                let next_ip = (ga_base + RVA_AUDIO_CULL_GET_POS + 0x20) as isize;
                FN_COMP_GET_TRANSFORM.store(next_ip.wrapping_add(rel) as usize, Ordering::Release);
            }
        }
        mask |= 1u64 << 9;
    }

    // Bit 15: V2 P2-02 HealNode + BotSurgicalKit mid-stub
    let mut p202_ok = false;
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_HEAL_NODE_UPDATE,
            detour_heal_node_update as *const () as usize,
            &SIG_HEAL_NODE_UPDATE,
            &TRAMP_HEAL_NODE,
        )
    } {
        p202_ok = true;
    }
    if let Ok(g) = unsafe { install_surg_kit_mid_stub(ga_base, slab) } {
        groups.push(g);
        p202_ok = true;
    }
    if p202_ok {
        mask |= 1u64 << 15;
    }

    // Bit 21 (audio/mag parts): BetterSource + SpringMagazineVisual
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_BETTER_SOURCE_MANUAL,
            detour_better_source_manual as *const () as usize,
            &SIG_BETTER_SOURCE_MANUAL,
            &TRAMP_BETTER_SOURCE,
        )
    } {
        mask |= 1u64 << 21;
    }
    let _ = unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_SPRING_MAG_UPDATE,
            detour_spring_mag_update as *const () as usize,
            &SIG_SPRING_MAG_UPDATE,
            &TRAMP_SPRING_MAG,
        )
    };

    // Bit 23: V2 P2-03a AICoreAgent`1.MeasureStep (shared generic; C# can also register value-type specialization!)
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_MEASURE_STEP_SHARED,
            detour_measure_step_shared as *const () as usize,
            &SIG_MEASURE_STEP_SHARED,
            &TRAMP_MEASURE_STEP_SHARED,
        )
    } {
        TARGET_MEASURE_STEP_SHARED.store(ga_base + RVA_MEASURE_STEP_SHARED, Ordering::Release);
        mask |= 1u64 << 23;
    }

    // Bit 24: V2 P2-04a AIRegularTaskGroup.UpdateGroup zero-closure rewrite
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_AI_TASK_UPDATE_GROUP,
            detour_ai_task_update_group as *const () as usize,
            &SIG_AI_TASK_UPDATE_GROUP,
            &TRAMP_AI_TASK_GROUP,
        )
    } {
        mask |= 1u64 << 24;
    }

    // Bit 25: V2 P2-07a BotPathFinderCorePoints.FindPath static NavMeshPath reuse
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_FIND_PATH,
            detour_find_path as *const () as usize,
            &SIG_FIND_PATH,
            &TRAMP_FIND_PATH,
        )
    } {
        mask |= 1u64 << 25;
    }

    // Bit 27: v2.1 FirearmController.SetAim(false) AI dedup (GA!0x0782010)
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_FIREARM_SET_AIM,
            detour_firearm_set_aim as *const () as usize,
            &SIG_FIREARM_SET_AIM,
            &TRAMP_FIREARM_SET_AIM,
        )
    } {
        mask |= 1u64 << 27;
    }

    // Bit 29: v2.1 Player.HealthControllerUpdate + Physical.Update T2/T3 4Hz delta-accumulated (transactional pair)
    let hs_res = (|| -> Result<HookGroup, HookError> {
        let mut tx = HookTransaction::new();
        let t1 = unsafe {
            tx.install_inline(
                slab,
                ga_base + RVA_HEALTH_CTRL_UPDATE,
                detour_health_ctrl_update as *const () as usize,
                &SIG_HEALTH_CTRL_UPDATE,
            )?
        };
        let t2 = unsafe {
            tx.install_inline(
                slab,
                ga_base + RVA_PHYSICAL_UPDATE,
                detour_physical_update as *const () as usize,
                &SIG_PHYSICAL_UPDATE,
            )?
        };
        TRAMP_HEALTH_CTRL_UPDATE.store(t1, Ordering::Release);
        TRAMP_PHYSICAL_UPDATE.store(t2, Ordering::Release);
        Ok(tx.commit())
    })();
    if let Ok(g) = hs_res {
        groups.push(g);
        mask |= 1u64 << 29;
    }

    // Bit 30: v2.1 MalfunctionLayer.ShallUseNow 150ms no-jam fast cache (GA!0x1577AD0)
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_MALFUNCTION_SHALL_USE,
            detour_malfunction_shall_use as *const () as usize,
            &SIG_MALFUNCTION_SHALL_USE,
            &TRAMP_MALFUNCTION_SHALL_USE,
        )
    } {
        mask |= 1u64 << 30;
    }

    // Bit 33: v2.5 MetaXRAcousticGeometry.LateUpdate static-building 4Hz throttle (GA!0x4447EA0)
    if unsafe {
        install_single(
            &mut groups,
            slab,
            ga_base + RVA_METAXR_ACOUSTIC_LATE,
            detour_metaxr_acoustic_late as *const () as usize,
            &SIG_METAXR_ACOUSTIC_LATE,
            &TRAMP_METAXR_ACOUSTIC_LATE,
        )
    } {
        mask |= 1u64 << 33;
    }

    if let Ok(mut guard) = INSTALLED_HOOKS.lock() {
        *guard = groups;
    }
    mask
}

/// Dynamically hooks the value-type specialized `AICoreAgent<BotLogicDecision>.MeasureStep` discovered by C#.
/// Validates a clean non-RIP-relative x64 prologue before attaching.
pub unsafe fn install_specialized_measure_step(fn_addr: usize, slab: &RelaySlab) -> bool {
    if fn_addr < 0x10000 {
        return false;
    }
    if TRAMP_MEASURE_STEP_SPEC.load(Ordering::Acquire) != 0
        || fn_addr == TARGET_MEASURE_STEP_SHARED.load(Ordering::Acquire)
    {
        return true;
    }
    unsafe {
        let b = core::slice::from_raw_parts(fn_addr as *const u8, 12);
        // Check standard MSVC x64 IL2CPP prologues (zero RIP-relative bytes!)
        let stolen_len = if b[0] == 0x48 && b[1] == 0x8B && b[2] == 0xC4 && b[3] == 0x4C && b[4] == 0x89 {
            7 // `mov rax, rsp; mov [rax+20h], r9`
        } else if b[0] == 0x48 && b[1] == 0x89 && (b[2] == 0x5C || b[2] == 0x4C) && b[3] == 0x24 {
            5 // `mov [rsp+imm8], rbx/rcx`
        } else if b[0] == 0x40 && (b[1] == 0x53 || b[1] == 0x55 || b[1] == 0x56 || b[1] == 0x57)
            && b[2] == 0x48 && b[3] == 0x83 && b[4] == 0xEC
        {
            6 // `push reg; sub rsp, imm8`
        } else {
            return false;
        };

        let mut tx = HookTransaction::new();
        if let Ok(tramp) = tx.install_inline(
            slab,
            fn_addr,
            detour_measure_step_spec as *const () as usize,
            &b[..stolen_len],
        ) {
            TRAMP_MEASURE_STEP_SPEC.store(tramp, Ordering::Release);
            if let Ok(mut guard) = INSTALLED_HOOKS.lock() {
                guard.push(tx.commit());
            }
            return true;
        }
    }
    false
}

pub unsafe fn uninstall_all() {
    ENABLE_G1C_HOSTILITY_RUST.store(false, Ordering::SeqCst);
    ENABLE_P103_AUDIO_CULL_POS.store(false, Ordering::SeqCst);
    ENABLE_P108_AUDIO_MAG_CLEANUP.store(false, Ordering::SeqCst);
    ENABLE_P202_HEAL_LOG_FIX.store(false, Ordering::SeqCst);
    ENABLE_P203A_MEASURE_STEP.store(false, Ordering::SeqCst);
    ENABLE_P204A_AI_TASK_NOALLOC.store(false, Ordering::SeqCst);
    ENABLE_P207A_NAVMESH_REUSE.store(false, Ordering::SeqCst);
    ENABLE_V21_SET_AIM_DEDUP.store(false, Ordering::SeqCst);
    ENABLE_V21_FAR_HEALTH_STAMINA.store(false, Ordering::SeqCst);
    ENABLE_V21_MALFUNCTION_CACHE.store(false, Ordering::SeqCst);
    ENABLE_V25_METAXR_STATIC.store(false, Ordering::SeqCst);
    TRAMP_MEASURE_STEP_SPEC.store(0, Ordering::Release);
    TARGET_MEASURE_STEP_SHARED.store(0, Ordering::Release);
    if let Ok(mut guard) = INSTALLED_HOOKS.lock() {
        guard.clear();
    }
}

pub unsafe fn reset_caches() {
    unsafe {
        AI_AUDIO_CACHES.with_mut(|c| c.reset());
    }
    HOSTILITY_DIRTY_EPOCH.fetch_add(1, Ordering::SeqCst);
}

pub fn mark_hostility_dirty() {
    HOSTILITY_DIRTY_EPOCH.fetch_add(1, Ordering::Release);
}

// ==================== V2 P2-02b: BotSurgicalKit.ApplyToCurrentPart Mid-Stub ====================
// Verified exact bytes at GA!0x1ABC8D5 (+0x0215): `0F B6 E8` (movzx ebp, al) + `E8 93 FC 3B 00` (call AILogger.get_Instance).
// Note: `rcx` was zeroed at +0x0213 (`xor ecx, ecx`) and MUST be preserved for AILogger.get_Instance!
// If ENABLE_P202_HEAL_LOG_FIX != 0 && canApply (al/bpl) == 0 -> jump straight to +0x032F (GA!0x1ABC9EF),
// skipping Enum.ToString + String.Format + AILogger.Log entirely!
unsafe fn install_surg_kit_mid_stub(ga_base: usize, slab: &RelaySlab) -> Result<HookGroup, HookError> {
    let target = ga_base + RVA_SURG_KIT_MID;
    let resume_orig = (target + SIG_SURG_KIT_MID.len()) as u64; // GA!0x1ABC8DD (+0x021D)
    let fail_ret = (ga_base + RVA_SURG_KIT_RET) as u64;         // GA!0x1ABC9EF (+0x032F)
    let logger_fn = (ga_base + RVA_AI_LOGGER_INSTANCE) as u64;
    let enable_addr = &ENABLE_P202_HEAL_LOG_FIX as *const AtomicBool as u64;
    let stat_addr = &STAT_P202_SURG_LOG_SKIPPED as *const AtomicU64 as u64;

    let mut sb = StubBuilder::new();
    // movzx ebp, al (0F B6 E8)
    sb.push(&[0x0F, 0xB6, 0xE8]);
    // mov rax, enable_addr; cmp byte ptr [rax], 0; je orig
    sb.emit_mov_rax_u64(enable_addr);
    sb.push(&[0x80, 0x38, 0x00, 0x74, 0x00]);
    let je_orig_1 = sb.pos() - 1;
    // test bpl, bpl (40 84 ED); jne orig (only skip on !canApply!)
    sb.push(&[0x40, 0x84, 0xED, 0x75, 0x00]);
    let jne_orig_2 = sb.pos() - 1;
    // !canApply -> inc stat; jmp fail_ret
    sb.emit_mov_rax_u64(stat_addr);
    sb.push(&[0x48, 0xFF, 0x00]);
    sb.emit_abs_jmp(fail_ret);

    let orig_lbl = sb.pos();
    sb.patch_rel8(je_orig_1, orig_lbl);
    sb.patch_rel8(jne_orig_2, orig_lbl);
    // Original path: call AILogger.get_Instance() (rcx is already 0, stack 16B aligned!)
    sb.emit_mov_rax_u64(logger_fn);
    sb.push(&[0xFF, 0xD0]); // call rax
    sb.emit_abs_jmp(resume_orig);

    let mut tx = HookTransaction::new();
    unsafe { tx.install_mid_stub(slab, target, &SIG_SURG_KIT_MID, sb.as_slice())? };
    Ok(tx.commit())
}

// ==================== M4-G1c: GA!0x1BA5A40 BotGroupHostility ====================

type VoidThisFn = unsafe extern "C" fn(*mut u8, *const u8);

unsafe extern "C" fn detour_hostility_update(hostility: *mut u8, method_info: *const u8) {
    let orig: VoidThisFn = unsafe { core::mem::transmute(TRAMP_HOSTILITY.load(Ordering::Acquire)) };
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
        let now = now_qpc();
        let interval_ticks = (interval_ms as i64) * qpc_ticks_per_ms();
        let epoch = HOSTILITY_DIRTY_EPOCH.load(Ordering::Acquire);
        let slot = ptr_slot(hostility as usize, HOSTILITY_SLOTS - 1);

        let should_skip = AI_AUDIO_CACHES.with_mut(|c| {
            let entry = &mut c.hostility[slot];
            if entry.ptr == hostility as usize && entry.epoch == epoch && now < entry.next_qpc {
                return true;
            }
            let stagger = if entry.ptr != hostility as usize {
                let s = c.hostility_stagger & 7;
                c.hostility_stagger = c.hostility_stagger.wrapping_add(1);
                (s as i64) * (interval_ticks / 8)
            } else {
                0
            };
            entry.ptr = hostility as usize;
            entry.epoch = epoch;
            entry.next_qpc = now + interval_ticks + stagger;
            false
        });
        if should_skip {
            STAT_G1C_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }
        orig(hostility, method_info);
    }
}

// ==================== V2 P1-03: GA!0x22328D0 AudioSourceCullingHandler.GetPosition ====================
// Verified Win64 ABI: rcx = hidden *mut Vec3, rdx = this, r8 = AudioSource*, r9 = MethodInfo*; returns rcx.

type AudioGetPosFn = unsafe extern "C" fn(*mut Vec3, *mut u8, *mut u8, *const u8) -> *mut Vec3;
type CompGetTransformFn = unsafe extern "C" fn(*mut u8, *const u8) -> *mut u8;

unsafe extern "C" fn detour_audio_cull_get_pos(
    ret_out: *mut Vec3,
    this: *mut u8,
    src: *mut u8,
    method: *const u8,
) -> *mut Vec3 {
    let orig: AudioGetPosFn = unsafe { core::mem::transmute(TRAMP_AUDIO_CULL_POS.load(Ordering::Acquire)) };
    if !ENABLE_P103_AUDIO_CULL_POS.load(Ordering::Relaxed) || ret_out.is_null() || src.is_null() {
        return unsafe { orig(ret_out, this, src, method) };
    }

    unsafe {
        let native_ptr = *(src.add(0x10) as *const usize);
        if native_ptr < 0x10000 {
            return orig(ret_out, this, src, method);
        }

        let now = now_qpc();
        let ticks_ms = qpc_ticks_per_ms();
        let slot = ptr_slot(src as usize, AUDIO_POS_SLOTS - 1);

        enum AudioProbe {
            Hit(Vec3),
            Miss { same_obj: bool, prev_pos: Vec3, prev_streak: u8 },
        }
        let probe = AI_AUDIO_CACHES.with_ref(|c| {
            let entry = &c.audio_pos[slot];
            let same_obj = entry.src_ptr == src as usize && entry.native_ptr == native_ptr;
            if same_obj {
                let age = now.saturating_sub(entry.last_qpc);
                // Require >= 3 consecutive stationary refreshes (>=750ms) before extending TTL to 1000ms
                // so momentarily paused bots don't get frozen for 1.0-1.5s when resuming sprint!
                let ttl_ms: i64 = if entry.still_streak >= 3 { 1000 } else { 250 };
                if age < ttl_ms * ticks_ms {
                    return AudioProbe::Hit(entry.pos);
                }
                // V3.1 Transform::SyncJobFence avoidance: if the TransformHierarchy JobFence (+0x68)
                // is actively busy on a JobWorker, defer refresh up to 1500ms to avoid stalling Main Thread!
                if age < 1500 * ticks_ms && is_transform_job_fence_busy(entry.native_tr) {
                    return AudioProbe::Hit(entry.pos);
                }
            }
            AudioProbe::Miss {
                same_obj,
                prev_pos: entry.pos,
                prev_streak: if same_obj { entry.still_streak } else { 0 },
            }
        });

        let (same_obj, prev_pos, prev_streak) = match probe {
            AudioProbe::Hit(pos) => {
                *ret_out = pos;
                STAT_P103_AUDIO_HITS.fetch_add(1, Ordering::Relaxed);
                return ret_out;
            }
            AudioProbe::Miss { same_obj, prev_pos, prev_streak } => (same_obj, prev_pos, prev_streak),
        };

        let out = orig(ret_out, this, src, method);
        let new_pos = *out;
        let still_streak = if same_obj && new_pos.dist_sq(prev_pos) < 0.0004 {
            prev_streak.saturating_add(1).min(3)
        } else {
            0
        };

        // Re-resolve native Transform* on every miss refresh to stay immune even to double-ABA pointer reuse.
        let mut native_tr = 0usize;
        let fn_get_tr = FN_COMP_GET_TRANSFORM.load(Ordering::Acquire);
        if fn_get_tr >= 0x10000 {
            let get_tr: CompGetTransformFn = core::mem::transmute(fn_get_tr);
            let managed_tr = get_tr(src, core::ptr::null());
            if (managed_tr as usize) >= 0x10000 {
                let tr_native = *(managed_tr.add(0x10) as *const usize);
                if tr_native >= 0x10000 {
                    native_tr = tr_native;
                }
            }
        }

        AI_AUDIO_CACHES.with_mut(|c| {
            c.audio_pos[slot] = AudioPosEntry {
                src_ptr: src as usize,
                native_ptr,
                native_tr,
                pos: new_pos,
                last_qpc: now,
                still_streak,
            };
        });
        out
    }
}

// ==================== V2 P1-08a: GA!0x1E390A0 BetterSource.ManualUpdate ====================

unsafe extern "C" fn detour_better_source_manual(this: *mut u8, method: *const u8) {
    let orig: VoidThisFn = unsafe { core::mem::transmute(TRAMP_BETTER_SOURCE.load(Ordering::Acquire)) };
    if !ENABLE_P108_AUDIO_MAG_CLEANUP.load(Ordering::Relaxed) || this.is_null() {
        unsafe { orig(this, method) };
        return;
    }

    unsafe {
        // !IsActive (+0x110) -> vanilla immediately returns!
        if *this.add(0x110) == 0 {
            return;
        }
        // Culled audio source (+0x118 IsCulled != 0 && +0x11C _cullingMode != 0) without pending fade/stop:
        // throttle to 20Hz (50ms) so playback completion/release stays responsive while skipping 75%+ get_gameObject!
        let is_culled = *this.add(0x118) != 0 && *(this.add(0x11C) as *const i32) != 0;
        let has_fade_or_stop = *this.add(0x98) != 0 || *this.add(0x99) != 0;
        if is_culled && !has_fade_or_stop {
            let now = now_qpc();
            let slot = ptr_slot(this as usize, BETTER_SRC_SLOTS - 1);
            let should_skip = AI_AUDIO_CACHES.with_mut(|c| {
                let entry = &mut c.better_src[slot];
                if entry.ptr == this as usize && (now - entry.last_qpc) < 50 * qpc_ticks_per_ms() {
                    return true;
                }
                entry.ptr = this as usize;
                entry.last_qpc = now;
                false
            });
            if should_skip {
                STAT_P108_BETTER_SRC_SKIPPED.fetch_add(1, Ordering::Relaxed);
                return;
            }
        }
        orig(this, method);
    }
}

// ==================== V2 P1-08c: GA!0x08659C0 SpringMagazineVisual.Update/CheckDiff (ICF=2) ====================

unsafe extern "C" fn detour_spring_mag_update(this: *mut u8, method: *const u8) {
    let orig: VoidThisFn = unsafe { core::mem::transmute(TRAMP_SPRING_MAG.load(Ordering::Acquire)) };
    if !ENABLE_P108_AUDIO_MAG_CLEANUP.load(Ordering::Relaxed)
        || !IN_RAID.load(Ordering::Relaxed)
        || this.is_null()
    {
        unsafe { orig(this, method) };
        return;
    }

    unsafe {
        let now = now_qpc();
        let slot = ptr_slot(this as usize, SPRING_MAG_SLOTS - 1);
        let should_skip = AI_AUDIO_CACHES.with_mut(|c| {
            let entry = &mut c.spring_mag[slot];
            // Safe ~8Hz (120ms) rate limit: respects ICF=2 shared with CheckDiff() while cutting 90% StackSlot.get_Count!
            if entry.ptr == this as usize && (now - entry.last_qpc) < 120 * qpc_ticks_per_ms() {
                return true;
            }
            entry.ptr = this as usize;
            entry.last_qpc = now;
            false
        });
        if should_skip {
            STAT_P108_SPRING_MAG_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }
        orig(this, method);
    }
}

// ==================== V2 P2-02a: GA!0x1CD83A0 HealNode.UpdateNodeByBrain ====================

type HealNodeFn = unsafe extern "C" fn(*mut u8, *mut u8, *const u8);

unsafe extern "C" fn detour_heal_node_update(node: *mut u8, data: *mut u8, method: *const u8) {
    let orig: HealNodeFn = unsafe { core::mem::transmute(TRAMP_HEAL_NODE.load(Ordering::Acquire)) };
    if !ENABLE_P202_HEAL_LOG_FIX.load(Ordering::Relaxed) || node.is_null() {
        unsafe { orig(node, data, method) };
        return;
    }

    unsafe {
        let owner = *(node.add(0x10) as *const *const u8);
        if owner.is_null() {
            orig(node, data, method);
            return;
        }
        let med = *(owner.add(0x2C8) as *const *const u8);
        if med.is_null() {
            orig(node, data, method);
            return;
        }

        // If BotMedecine.Using (+0x34) is already true, vanilla exits early cleanly; pass through.
        if *med.add(0x34) != 0 {
            orig(node, data, method);
            return;
        }

        let now = now_qpc();
        let slot = ptr_slot(node as usize, HEAL_NODE_SLOTS - 1);
        let should_skip = AI_AUDIO_CACHES.with_ref(|c| {
            let entry = &c.heal_node[slot];
            entry.node_ptr == node as usize && now < entry.retry_qpc
        });
        if should_skip {
            STAT_P202_HEAL_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }

        orig(node, data, method);

        // If after attempting HealNode the bot is STILL not using medicine, back off 100ms (85Hz -> 10Hz)
        let still_not_using = *med.add(0x34) == 0;
        AI_AUDIO_CACHES.with_mut(|c| {
            let entry = &mut c.heal_node[slot];
            if still_not_using {
                entry.node_ptr = node as usize;
                entry.retry_qpc = now + 100 * qpc_ticks_per_ms();
            } else {
                entry.retry_qpc = 0;
            }
        });
    }
}

// ==================== V2 P2-03a: AICoreAgent.MeasureStep (Bypass Production Stopwatch QPC) ====================

type MeasureStepFn = unsafe extern "C" fn(*mut u8, *mut u8, *mut u8, *const u8);
type ActionInvokeFn = unsafe extern "C" fn(*mut u8, *const u8);

#[inline(always)]
unsafe fn invoke_action_direct(action: *mut u8) -> bool {
    if action.is_null() {
        return false;
    }
    unsafe {
        // Verified exact IL2CPP Action layout from GA!0x3180100 +0x0132..+0x013E:
        //   method_ptr  = [action + 0x18]
        //   method_info = [action + 0x28]
        //   target      = [action + 0x40]
        let fn_ptr = *(action.add(0x18) as *const usize);
        if fn_ptr < 0x10000 {
            return false;
        }
        let m_info = *(action.add(0x28) as *const *const u8);
        let target = *(action.add(0x40) as *const *mut u8);
        let invoke: ActionInvokeFn = core::mem::transmute(fn_ptr);
        invoke(target, m_info);
        true
    }
}

unsafe extern "C" fn detour_measure_step_shared(
    this: *mut u8,
    step_name: *mut u8,
    action: *mut u8,
    method: *const u8,
) {
    if ENABLE_P203A_MEASURE_STEP.load(Ordering::Relaxed) && unsafe { invoke_action_direct(action) } {
        STAT_P203A_MEASURE_BYPASSED.fetch_add(1, Ordering::Relaxed);
        return;
    }
    let orig: MeasureStepFn = unsafe { core::mem::transmute(TRAMP_MEASURE_STEP_SHARED.load(Ordering::Acquire)) };
    unsafe { orig(this, step_name, action, method) };
}

unsafe extern "C" fn detour_measure_step_spec(
    this: *mut u8,
    step_name: *mut u8,
    action: *mut u8,
    method: *const u8,
) {
    if ENABLE_P203A_MEASURE_STEP.load(Ordering::Relaxed) && unsafe { invoke_action_direct(action) } {
        STAT_P203A_MEASURE_BYPASSED.fetch_add(1, Ordering::Relaxed);
        return;
    }
    let orig: MeasureStepFn = unsafe { core::mem::transmute(TRAMP_MEASURE_STEP_SPEC.load(Ordering::Acquire)) };
    unsafe { orig(this, step_name, action, method) };
}

// ==================== V2 P2-04a: GA!0x1B97740 AIRegularTaskGroup.UpdateGroup (Zero-Closure) ====================

type UpdateGroupFn = unsafe extern "C" fn(*mut u8, i32, *const u8);
type FloatNoArgFn = unsafe extern "C" fn() -> f32;
type FloatOneNullFn = unsafe extern "C" fn(*const u8) -> f32;
type CeilToIntFn = unsafe extern "C" fn(f32) -> i32;
type InterfaceFloatCallFn = unsafe extern "C" fn(i32, *const u8, *mut u8, f32);

unsafe extern "C" fn detour_ai_task_update_group(group: *mut u8, group_type: i32, method: *const u8) {
    let orig: UpdateGroupFn = unsafe { core::mem::transmute(TRAMP_AI_TASK_GROUP.load(Ordering::Acquire)) };
    let ga = GA_BASE.load(Ordering::Relaxed);
    if !ENABLE_P204A_AI_TASK_NOALLOC.load(Ordering::Relaxed) || group.is_null() || ga == 0 {
        unsafe { orig(group, group_type, method) };
        return;
    }

    unsafe {
        if *((ga + RVA_AI_TASK_INIT_FLAG) as *const u8) == 0 {
            orig(group, group_type, method);
            return;
        }
        let dt_icall_ptr = *((ga + RVA_TIME_DELTATIME_SLOT) as *const usize);
        if dt_icall_ptr < 0x10000 {
            orig(group, group_type, method);
            return;
        }

        let datas = *(group.add(0x20) as *const *const u8);
        if datas.is_null() {
            orig(group, group_type, method);
            return;
        }
        let count = *(datas.add(0x18) as *const i32);
        if count <= 0 {
            return;
        }
        let items = *(datas.add(0x10) as *const *const u8);
        if items.is_null() || *(items.add(0x18) as *const i32) < count {
            orig(group, group_type, method);
            return;
        }

        // Pre-scan for any pending IsRemoved (+0x24) tasks; delegate rare removal frames to vanilla!
        for i in 0..(count as usize) {
            let td = *(items.add(0x20 + i * 8) as *const *const u8);
            if td.is_null() || *td.add(0x24) != 0 {
                orig(group, group_type, method);
                return;
            }
        }

        // Exact math from GA!0x1B97740 +0x00AF..+0x0152
        let avg_cnt = *(group.add(0x14) as *const i32);
        let default_period = *(group.add(0x10) as *const f32);
        let max_period = *(group.add(0x18) as *const f32);
        let ratio = if count > avg_cnt && avg_cnt > 0 {
            (count as f32) / (avg_cnt as f32)
        } else {
            1.0
        };
        let period = (ratio * default_period).min(max_period);

        let get_dt: FloatNoArgFn = core::mem::transmute(dt_icall_ptr);
        let frame_dt = get_dt();
        if frame_dt <= 0.0 || period <= 0.0 {
            orig(group, group_type, method);
            return;
        }
        let ceil_fn: CeilToIntFn = core::mem::transmute(ga + RVA_CEIL_TO_INT);
        let mut remaining = ceil_fn((count as f32) / (period / frame_dt));

        let last_idx = *(group.add(0x34) as *const i32);
        let mut idx = if last_idx + 1 < count { last_idx + 1 } else { 0 };
        let get_time: FloatOneNullFn = core::mem::transmute(ga + RVA_GET_CURRENT_TIME);
        let iface_call: InterfaceFloatCallFn = core::mem::transmute(ga + RVA_INTERFACE_CALL_FLOAT);
        let iface_meta = *((ga + RVA_AI_TASK_IFACE_META) as *const *const u8);

        for _ in 0..count {
            if remaining <= 0 {
                break;
            }
            // Re-read items/count safely in case a task callback mutated the list
            let cur_count = *(datas.add(0x18) as *const i32);
            let cur_items = *(datas.add(0x10) as *const *const u8);
            if idx < 0 || idx >= cur_count || cur_items.is_null() {
                break;
            }
            let td = *(cur_items.add(0x20 + (idx as usize) * 8) as *const *mut u8);
            if td.is_null() || *td.add(0x24) != 0 {
                break;
            }

            let now_t = get_time(core::ptr::null());
            let dt_task = now_t - *(td.add(0x20) as *const f32);
            if dt_task >= period {
                remaining -= 1;
                let updatable = *(td.add(0x18) as *const *mut u8);
                if !updatable.is_null() {
                    iface_call(0, iface_meta, updatable, dt_task);
                }
                *(td.add(0x20) as *mut f32) = get_time(core::ptr::null());
            }

            *(group.add(0x34) as *mut i32) = idx;
            let cur_count_after = *(datas.add(0x18) as *const i32);
            idx = if idx + 1 < cur_count_after { idx + 1 } else { 0 };
        }

        STAT_P204A_NOALLOC_CALLS.fetch_add(1, Ordering::Relaxed);
    }
}

// ==================== V2 P2-07a: GA!0x1AE27C0 BotPathFinderCorePoints.FindPath ====================
// Reuses a single persistent C#-owned NavMeshPath* instead of allocating a native C++ NavMeshPath
// + GC finalizer on every single pathfinding call!

type FindPathFn = unsafe extern "C" fn(*const Vec3, *const Vec3, *mut *mut u8, *const u8) -> u8;
type CalcPathInjectedFn = unsafe extern "C" fn(*const Vec3, *const Vec3, i32, usize) -> u8;
type GetStatusInjectedFn = unsafe extern "C" fn(usize) -> i32;
type GetCornersFn = unsafe extern "C" fn(*mut u8, *const u8) -> *mut u8;
type GcWriteBarrierFn = unsafe extern "C" fn(*mut *mut u8);

unsafe extern "C" fn detour_find_path(
    from: *const Vec3,
    to: *const Vec3,
    out_corners: *mut *mut u8,
    method: *const u8,
) -> u8 {
    let orig: FindPathFn = unsafe { core::mem::transmute(TRAMP_FIND_PATH.load(Ordering::Acquire)) };
    let ga = GA_BASE.load(Ordering::Relaxed);
    let shared_path = SHARED_NAVMESH_PATH_PTR.load(Ordering::Acquire);
    if !ENABLE_P207A_NAVMESH_REUSE.load(Ordering::Relaxed)
        || from.is_null()
        || to.is_null()
        || out_corners.is_null()
        || ga == 0
        || shared_path < 0x10000
    {
        return unsafe { orig(from, to, out_corners, method) };
    }

    unsafe {
        if *((ga + RVA_FIND_PATH_INIT_FLAG) as *const u8) == 0 {
            return orig(from, to, out_corners, method);
        }
        let native_path = *((shared_path + 0x10) as *const usize);
        let calc_ptr = *((ga + RVA_NAVMESH_CALC_SLOT) as *const usize);
        let status_ptr = *((ga + RVA_NAVMESH_STATUS_SLOT) as *const usize);
        if native_path < 0x10000 || calc_ptr < 0x10000 || status_ptr < 0x10000 {
            return orig(from, to, out_corners, method);
        }

        let clear_fn: VoidThisFn = core::mem::transmute(ga + RVA_NAVMESH_CLEAR_CORNERS);
        clear_fn(shared_path as *mut u8, core::ptr::null());

        let f_local = *from;
        let t_local = *to;
        let calc_fn: CalcPathInjectedFn = core::mem::transmute(calc_ptr);
        let status_fn: GetStatusInjectedFn = core::mem::transmute(status_ptr);
        let wb_fn: GcWriteBarrierFn = core::mem::transmute(ga + RVA_GC_WRITE_BARRIER);

        STAT_P207A_NAVMESH_REUSED.fetch_add(1, Ordering::Relaxed);

        if calc_fn(&f_local, &t_local, -1, native_path) != 0 && status_fn(native_path) == 0 {
            let get_corners: GetCornersFn = core::mem::transmute(ga + RVA_NAVMESH_GET_CORNERS);
            let corners = get_corners(shared_path as *mut u8, core::ptr::null());
            *out_corners = corners;
            if *((ga + RVA_GC_WBARRIER_FLAG) as *const i32) != 0 {
                wb_fn(out_corners);
            }
            return 1;
        }

        *out_corners = core::ptr::null_mut();
        if *((ga + RVA_GC_WBARRIER_FLAG) as *const i32) != 0 {
            wb_fn(out_corners);
        }
        0
    }
}

// ==================== v2.1 Bit 27: GA!0x0782010 FirearmController.SetAim(Boolean) ====================
// Eliminates BotOwner.Sprint -> SetAim(false) 85Hz spam when AI is already not aiming!
// MainPlayer and SetAim(true) ALWAYS pass through instantaneously.

type SetAimFn = unsafe extern "C" fn(*mut u8, u8, *const u8);

unsafe extern "C" fn detour_firearm_set_aim(fc: *mut u8, value: u8, method: *const u8) {
    let orig: SetAimFn = unsafe { core::mem::transmute(TRAMP_FIREARM_SET_AIM.load(Ordering::Acquire)) };
    if !ENABLE_V21_SET_AIM_DEDUP.load(Ordering::Relaxed) || fc.is_null() {
        unsafe { orig(fc, value, method) };
        return;
    }

    unsafe {
        let player = *(fc.add(0x80) as *const usize);
        if !is_ai_player(player) {
            orig(fc, value, method);
            return;
        }

        let slot = ptr_slot(fc as usize, SET_AIM_SLOTS - 1);
        if value != 0 {
            AI_AUDIO_CACHES.with_mut(|c| {
                let entry = &mut c.set_aim[slot];
                if entry.fc_ptr == fc as usize {
                    entry.last_false_qpc = 0;
                }
            });
            orig(fc, value, method);
            return;
        }

        // Verified FirearmController fields: +0x114 AimingInterruptedByOverlap, +0x115 _isAiming,
        // +0x116 _inChangeAimingAnimationState, +0x170 _blindfire
        let already_idle = *fc.add(0x114) == 0
            && *fc.add(0x115) == 0
            && *fc.add(0x116) == 0
            && *fc.add(0x170) == 0;
        let now = now_qpc();

        let should_skip = already_idle
            && AI_AUDIO_CACHES.with_ref(|c| {
                let entry = &c.set_aim[slot];
                entry.fc_ptr == fc as usize
                    && entry.last_false_qpc != 0
                    && (now - entry.last_false_qpc) < 500 * qpc_ticks_per_ms()
            });
        if should_skip {
            STAT_V21_SET_AIM_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }

        orig(fc, value, method);
        let idle_after = *fc.add(0x114) == 0 && *fc.add(0x115) == 0 && *fc.add(0x116) == 0;
        AI_AUDIO_CACHES.with_mut(|c| {
            let entry = &mut c.set_aim[slot];
            if idle_after {
                entry.fc_ptr = fc as usize;
                entry.last_false_qpc = now;
            } else if entry.fc_ptr == fc as usize {
                entry.last_false_qpc = 0;
            }
        });
    }
}

// ==================== v2.1 Bit 29: HealthControllerUpdate + Physical.Update 4Hz (T2/T3 AI) ====================
// Exact deltaTime accumulation for far/offscreen non-combat AI only; flushes immediately on combat/T0/T1!

type FloatThisFn = unsafe extern "C" fn(*mut u8, f32, *const u8);

#[inline]
fn step_dt_accum(entry: &mut DtAccumEntry, ptr: usize, dt: f32, active: bool) -> Option<f32> {
    if !active {
        let flush = if entry.ptr == ptr && entry.accum_dt > 0.0 {
            let acc = entry.accum_dt;
            entry.accum_dt = 0.0;
            entry.last_flush_qpc = 0;
            (dt + acc).min(0.35)
        } else {
            dt
        };
        return Some(flush);
    }
    let now = now_qpc();
    if entry.ptr == ptr
        && entry.last_flush_qpc != 0
        && (now - entry.last_flush_qpc) < 250 * qpc_ticks_per_ms()
        && entry.accum_dt < 0.28
    {
        entry.accum_dt += dt;
        return None;
    }
    let total_dt = if entry.ptr == ptr {
        (dt + entry.accum_dt).min(0.35)
    } else {
        dt
    };
    entry.ptr = ptr;
    entry.accum_dt = 0.0;
    entry.last_flush_qpc = now;
    Some(total_dt)
}

unsafe extern "C" fn detour_health_ctrl_update(player: *mut u8, dt: f32, method: *const u8) {
    let orig: FloatThisFn = unsafe { core::mem::transmute(TRAMP_HEALTH_CTRL_UPDATE.load(Ordering::Acquire)) };
    if player.is_null() {
        unsafe { orig(player, dt, method) };
        return;
    }

    let slot = ptr_slot(player as usize, DT_ACCUM_SLOTS - 1);
    let active = ENABLE_V21_FAR_HEALTH_STAMINA.load(Ordering::Relaxed) && is_player_t23(player as usize);
    let dt_opt = unsafe {
        AI_AUDIO_CACHES.with_mut(|c| step_dt_accum(&mut c.health_accum[slot], player as usize, dt, active))
    };
    match dt_opt {
        Some(total_dt) => unsafe { orig(player, total_dt, method) },
        None => {
            STAT_V21_HEALTH_STAMINA_SKIPPED.fetch_add(1, Ordering::Relaxed);
        }
    }
}

unsafe extern "C" fn detour_physical_update(phys: *mut u8, dt: f32, method: *const u8) {
    let orig: FloatThisFn = unsafe { core::mem::transmute(TRAMP_PHYSICAL_UPDATE.load(Ordering::Acquire)) };
    if phys.is_null() {
        unsafe { orig(phys, dt, method) };
        return;
    }

    let slot = ptr_slot(phys as usize, DT_ACCUM_SLOTS - 1);
    let active = ENABLE_V21_FAR_HEALTH_STAMINA.load(Ordering::Relaxed) && is_physical_t23(phys as usize);
    let dt_opt = unsafe {
        AI_AUDIO_CACHES.with_mut(|c| step_dt_accum(&mut c.physical_accum[slot], phys as usize, dt, active))
    };
    match dt_opt {
        Some(total_dt) => unsafe { orig(phys, total_dt, method) },
        None => {
            STAT_V21_HEALTH_STAMINA_SKIPPED.fetch_add(1, Ordering::Relaxed);
        }
    }
}

// ==================== v2.1 Bit 30: GA!0x1577AD0 MalfunctionLayer.ShallUseNow ====================
// Fast direct check of active malfunction fix flag (+0x28 -> +0x308 -> +0x68 -> +0x20),
// and 150ms (~7Hz) cache when weapon is NOT jammed, cutting ~92% of get_CurrentWeapon calls!

type BoolThisFn = unsafe extern "C" fn(*mut u8, *const u8) -> u8;

unsafe extern "C" fn detour_malfunction_shall_use(layer: *mut u8, method: *const u8) -> u8 {
    let orig: BoolThisFn = unsafe { core::mem::transmute(TRAMP_MALFUNCTION_SHALL_USE.load(Ordering::Acquire)) };
    if !ENABLE_V21_MALFUNCTION_CACHE.load(Ordering::Relaxed) || layer.is_null() {
        return unsafe { orig(layer, method) };
    }

    unsafe {
        let owner = *(layer.add(0x28) as *const *const u8);
        if !owner.is_null() {
            let wm = *(owner.add(0x308) as *const *const u8);
            if !wm.is_null() {
                let malf = *(wm.add(0x68) as *const *const u8);
                if !malf.is_null() && *malf.add(0x20) != 0 {
                    // Already fixing a malfunction -> immediate true in 2ns!
                    return 1;
                }
            }
        }

        let now = now_qpc();
        let slot = ptr_slot(layer as usize, MALF_SLOTS - 1);
        let should_skip = AI_AUDIO_CACHES.with_ref(|c| {
            let entry = &c.malf[slot];
            entry.layer_ptr == layer as usize
                && entry.last_false_qpc != 0
                && (now - entry.last_false_qpc) < 150 * qpc_ticks_per_ms()
        });
        if should_skip {
            STAT_V21_MALFUNCTION_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return 0;
        }

        let res = orig(layer, method);
        AI_AUDIO_CACHES.with_mut(|c| {
            let entry = &mut c.malf[slot];
            if res == 0 {
                entry.layer_ptr = layer as usize;
                entry.last_false_qpc = now;
            } else if entry.layer_ptr == layer as usize {
                entry.last_false_qpc = 0;
            }
        });
        res
    }
}

// ==================== v2.5 Bit 33: GA!0x4447EA0 MetaXRAcousticGeometry.LateUpdate ====================
// On Streets of Tarkov, hundreds/thousands of static building MetaXRAcousticGeometry components poll
// `transform.hasChanged` every single frame at 60-85Hz (1.43% Main Thread, 100% returning false!).
// Once a geometry instance is loaded (+0x22 LoadGeometryProcessCompleted != 0 && +0x70 isLoaded != 0),
// rate-limiting LateUpdate checks to 4Hz (250ms) cuts ~95% of polling while keeping any rare dynamic
// acoustic meshes (doors/BTR) responsive within 250ms with zero acoustic quality loss.

unsafe extern "C" fn detour_metaxr_acoustic_late(this: *mut u8, method: *const u8) {
    let orig: VoidThisFn = unsafe { core::mem::transmute(TRAMP_METAXR_ACOUSTIC_LATE.load(Ordering::Acquire)) };
    if !ENABLE_V25_METAXR_STATIC.load(Ordering::Relaxed)
        || !IN_RAID.load(Ordering::Relaxed)
        || this.is_null()
    {
        unsafe { orig(this, method) };
        return;
    }

    unsafe {
        // Only throttle fully loaded geometry (+0x22 LoadGeometryProcessCompleted, +0x70 isLoaded)
        if *this.add(0x22) == 0 || *this.add(0x70) == 0 {
            orig(this, method);
            return;
        }

        let now = now_qpc();
        let slot = ptr_slot(this as usize, METAXR_SLOTS - 1);
        let should_skip = AI_AUDIO_CACHES.with_mut(|c| {
            let entry = &mut c.metaxr[slot];
            if entry.ptr == this as usize && (now - entry.last_qpc) < 250 * qpc_ticks_per_ms() {
                return true;
            }
            entry.ptr = this as usize;
            entry.last_qpc = now;
            false
        });
        if should_skip {
            STAT_V25_METAXR_SKIPPED.fetch_add(1, Ordering::Relaxed);
            return;
        }
        orig(this, method);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_p103_transform_job_fence_probe() {
        let mut fake_hierarchy = [0u8; 0x80];
        let mut access_slot: usize = fake_hierarchy.as_mut_ptr() as usize;
        let mut fake_transform = [0u8; 0x80];

        unsafe {
            // Null / low pointer safety
            assert!(!is_transform_job_fence_busy(0));
            assert!(!is_transform_job_fence_busy(0x1000));

            // Transform* + 0x50 -> &access_slot -> fake_hierarchy; JobFence at +0x68
            *(fake_transform.as_mut_ptr().add(0x50) as *mut usize) =
                (&mut access_slot as *mut usize) as usize;
            *(fake_hierarchy.as_mut_ptr().add(0x68) as *mut u64) = 0;
            assert!(!is_transform_job_fence_busy(fake_transform.as_ptr() as usize));

            // Active JobFence != 0 -> MUST detect busy!
            *(fake_hierarchy.as_mut_ptr().add(0x68) as *mut u64) = 0x1234_5678;
            assert!(is_transform_job_fence_busy(fake_transform.as_ptr() as usize));

            // Null hierarchy slot -> fail-safe false
            core::ptr::write_volatile(&mut access_slot, 0);
            assert!(!is_transform_job_fence_busy(fake_transform.as_ptr() as usize));
        }
    }
}
