use core::arch::x86_64::*;
use core::cell::Cell;
use core::sync::atomic::{AtomicBool, AtomicI64, AtomicU32, AtomicU64, AtomicUsize, Ordering};
use std::sync::Mutex;

use crate::bsg_common::{FRAME_INDEX, IN_RAID, QPC_TICKS_PER_US, now_qpc, qpc_ticks_per_ms};
use crate::hook::{
    AtomicCodePatch, HookError, HookGroup, HookTransaction, RelaySlab, StubBuilder,
    patch_code_bytes_atomic,
};
use crate::il2cpp_ptr::{AnimatorTag, TypedPtr, UntrustedNativePtr};
use crate::sync_primitives::{DoubleBuffer, MainThreadCell};
use crate::win32::{get_module_image_size, safe_read_val};

// ==================== Verified UnityPlayer.dll RVAs (Unity 6000.5.7f1 / EFT 1.3.5.1.48982) ====================
const RVA_UPDATE_AVATARS: usize = 0x08EFD20;
const RVA_PREPARE_FRAME_JOB: usize = 0x10CEAD0;
const RVA_CALC_LODS_JOB: usize = 0x12E9340;
const RVA_CALC_LOD_MASK: usize = 0x12E8E40;
const RVA_JOBQUEUE_STEAL_FENCE1: usize = 0x14DC704;
const RVA_JOBQUEUE_STEAL_FENCE2: usize = 0x14DC901;
const RVA_LIGHT_LIST_COUNT_LOOP: usize = 0x143AEA3;
const RVA_LIGHT_MANAGER_GLOBAL: usize = 0x20506D0;
// V2 P1-01: PhysicsManager::SyncTransformsIfAutoSyncEnabled (14B leaf) & SyncTransforms
const RVA_SYNC_IF_AUTO: usize = 0x0CE6ED0;
const RVA_SYNC_TRANSFORMS: usize = 0x0CF3650;
// V2.2-U1: JobQueue::Steal spin limit (0x0A -> 0x7F) & WaitOnAddress call site (Spin-before-Sleep)
const RVA_JOBQUEUE_SPIN_CMP: usize = 0x14DCAB2;
const RVA_JOBQUEUE_WAIT_CALL: usize = 0x14DCB36;
const RVA_WAIT_ON_ADDRESS_THUNK: usize = 0x1533691;
// V2.2-U2: Camera.Cull 90k-renderer flag byte-scan loop (32-wide AVX2 vpcmpeqb)
const RVA_CULL_FLAGS_LOOP: usize = 0x1470390;
const RVA_CULL_FLAGS_DONE: usize = 0x14703CF;
// V2.5-LightCull: LightManager::CullLights filter loop mid-stub (UP!0x1479670 -> 0x14796F6 / 0x1479BA0)
const RVA_LIGHT_CULL_LOOP: usize = 0x1479670;
const RVA_LIGHT_CULL_EMIT: usize = 0x14796F6;
const RVA_LIGHT_CULL_EPILOGUE: usize = 0x1479BA0;
const RVA_LIGHT_RENDER_LAYER_MASK: usize = 0x1485B10;
// V2.5-OpticLOD: LODGroupManager::CalculateLODs per-camera private snapshot for PiP OpticCamera
//   UP!0x144CAA0: Camera::Cull(Camera*, ScriptableCullingParameters*, CullResults*, bool) -> RAII TLS guard
//   UP!0x12E9490: LODGroupManager::CalculateLODs(mgr, params, fade_dt, out_masks, out_fades) -> u8
const RVA_CAMERA_CULL: usize = 0x144CAA0;
const RVA_CALC_LODS_ENTRY: usize = 0x12E9490;

// Exact verified byte signatures (dumped directly from UnityPlayer.dll)
const SIG_UPDATE_AVATARS: [u8; 7] = [0x48, 0x8B, 0xC4, 0x48, 0x89, 0x58, 0x10];
const SIG_PREPARE_FRAME_JOB: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x10];
const SIG_CALC_LODS_JOB: [u8; 5] = [0x4C, 0x8B, 0xDC, 0x53, 0x56];
const SIG_LOCK_OR_RSP_0: [u8; 5] = [0xF0, 0x83, 0x0C, 0x24, 0x00];
const NOP_5: [u8; 5] = [0x0F, 0x1F, 0x44, 0x00, 0x00];
const SIG_SYNC_IF_AUTO: [u8; 14] = [
    0x80, 0xB9, 0x06, 0x01, 0x00, 0x00, 0x00, // cmp byte ptr [rcx+0x106], 0
    0x0F, 0x85, 0x73, 0xC7, 0x00, 0x00,       // jne UP!0x0CF3650
    0xC3,                                     // ret
];
const SIG_JOBQUEUE_SPIN_CMP: [u8; 3] = [0x83, 0xF8, 0x0A];   // cmp eax, 0x0A
const PATCH_JOBQUEUE_SPIN_127: [u8; 3] = [0x83, 0xF8, 0x7F]; // cmp eax, 0x7F (~25us user-mode awake spin)
const SIG_JOBQUEUE_WAIT_CALL: [u8; 5] = [0xE8, 0x56, 0x6B, 0x05, 0x00]; // call UP!0x1533691 (WaitOnAddress)
const SIG_CULL_FLAGS_LOOP: [u8; 7] = [0x48, 0x8B, 0xAB, 0xC8, 0x00, 0x00, 0x00]; // mov rbp, [rbx+0xC8]
// UP!0x1479670: `mov rdi, [rbx+8]` (4B) + `movzx edx, byte ptr [rbp+0xB0]` (7B) = 11B non-RIP-relative
const SIG_LIGHT_CULL_LOOP: [u8; 11] = [
    0x48, 0x8B, 0x7B, 0x08,
    0x0F, 0xB6, 0x95, 0xB0, 0x00, 0x00, 0x00,
];
// UP!0x144CAA0: `mov [rsp+18h], rbx` (5B non-RIP-relative, 4 register args, returns void)
const SIG_CAMERA_CULL: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x18];
// UP!0x12E9490: `mov [rsp+8], rbx` (5B non-RIP-relative)
const SIG_CALC_LODS_ENTRY: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x08];

const SIG_LIGHT_COUNT_LOOP: [u8; 25] = [
    0x48, 0x8B, 0x48, 0x08, // mov rcx, [rax+8]
    0x48, 0x3B, 0xC8,       // cmp rcx, rax
    0x74, 0x10,             // je +16
    0x0F, 0x1F, 0x40, 0x00, // nop dword [rax]
    0x48, 0x8B, 0x49, 0x08, // mov rcx, [rcx+8]
    0x48, 0xFF, 0xC6,       // inc rsi
    0x48, 0x3B, 0xC8,       // cmp rcx, rax
    0x75, 0xF4,             // jne -12
];
const PATCH_LIGHT_COUNT_O1: [u8; 25] = [
    0x8B, 0x70, 0x1C, // mov esi, dword ptr [rax+0x1C]
    0x66, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x66, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x0F, 0x1F, 0x40, 0x00,
];

// ==================== Feature Gates ====================
pub static ENABLE_U1_ANIM_PARALLEL: AtomicBool = AtomicBool::new(false);
pub static ENABLE_U2_JOBQUEUE_TSO: AtomicBool = AtomicBool::new(false);
pub static ENABLE_U3_LIGHT_O1: AtomicBool = AtomicBool::new(false);
pub static ENABLE_U4_LOD_AVX2: AtomicBool = AtomicBool::new(false);
pub static ENABLE_P101_SYNC_COALESCE: AtomicBool = AtomicBool::new(false);
pub static ENABLE_V22_JOBQUEUE_SPIN: AtomicBool = AtomicBool::new(false);
pub static ENABLE_V26_JOBQUEUE_STEAL_SPIN: AtomicBool = AtomicBool::new(false);
pub static ENABLE_V22_CULL_FLAGS_AVX2: AtomicBool = AtomicBool::new(false);
pub static ENABLE_V25_LIGHT_CULL_OPT: AtomicBool = AtomicBool::new(false);
pub static ENABLE_V25_OPTIC_LOD_CACHE: AtomicBool = AtomicBool::new(false);
pub static ENABLE_V31_MAIN_LOD_CACHE: AtomicBool = AtomicBool::new(false);
pub static OPTIC_ACTIVE_NOW: AtomicBool = AtomicBool::new(false);
// Exact native UnityEngine::Camera* (`m_CachedPtr`) of PiP OpticCamera & MainCamera synced by
// OpticCameraOptimizer (updated only on pointer/ADS transition; 0 P/Invoke calls/frame steady-state).
pub static OPTIC_NATIVE_CAM_PTR: AtomicUsize = AtomicUsize::new(0);
pub static MAIN_NATIVE_CAM_PTR: AtomicUsize = AtomicUsize::new(0);
// Monotonic invalidation epochs bumped whenever camera pointer changes or raid resets.
static OPTIC_LOD_EPOCH: AtomicU64 = AtomicU64::new(1);
static MAIN_LOD_EPOCH: AtomicU64 = AtomicU64::new(1);
pub static V31_MAIN_LOD_MOVE_SQ_BITS: AtomicU32 = AtomicU32::new(0.25f32.to_bits()); // default 0.50m (0.50^2)
pub static V31_MAIN_LOD_MAX_AGE_MS: AtomicU32 = AtomicU32::new(66);                  // default 66ms (~15 Hz floor)
pub static V25_SPIN_BUDGET_US: AtomicU32 = AtomicU32::new(0);

// P1-01 boundary sync trigger (set by BallisticsTick, MainPlayer.ArmsLateUpdate, or new frame)
static FORCE_NEXT_IMPLICIT_SYNC: AtomicBool = AtomicBool::new(true);
static LAST_SYNC_FRAME: AtomicU64 = AtomicU64::new(u64::MAX);
static LAST_EXPLICIT_SYNC_FRAME: AtomicU64 = AtomicU64::new(u64::MAX);
static LAST_SYNC_QPC: AtomicI64 = AtomicI64::new(0);

// ==================== Live Telemetry ====================
pub static STAT_U1_ANIM_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_U1_ANIM_STEPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_U1_GRAPH_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_U1_GRAPH_STEPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_U4_LOD_BATCHES: AtomicU64 = AtomicU64::new(0);
pub static STAT_U4_LOD_AVX2_FAST: AtomicU64 = AtomicU64::new(0);
pub static STAT_U4_LOD_FALLBACK: AtomicU64 = AtomicU64::new(0);
pub static STAT_U3_LIST_COUNT: AtomicU32 = AtomicU32::new(0);
pub static STAT_U3_DENSE_COUNT: AtomicU32 = AtomicU32::new(0);
pub static STAT_U3_VERIFIED: AtomicBool = AtomicBool::new(false);
pub static STAT_U3_PATCHED: AtomicBool = AtomicBool::new(false);
pub static STAT_U2_PATCHED: AtomicBool = AtomicBool::new(false);
pub static STAT_P101_SYNC_TOTAL: AtomicU64 = AtomicU64::new(0);
pub static STAT_P101_SYNC_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_V22_SPIN_WAKES: AtomicU64 = AtomicU64::new(0);
pub static STAT_V22_SPIN_SLEEPS: AtomicU64 = AtomicU64::new(0);
pub static STAT_V26_SPIN_TOTAL_US: AtomicU64 = AtomicU64::new(0);
pub static STAT_V22_CULL_BATCHES: AtomicU64 = AtomicU64::new(0);
pub static STAT_V22_CULL_AVX2_SCANNED: AtomicU64 = AtomicU64::new(0);
pub static STAT_V25_LIGHT_FAST_PASSES: AtomicU64 = AtomicU64::new(0);
pub static STAT_V25_LIGHT_CACHE_HITS: AtomicU64 = AtomicU64::new(0);
pub static STAT_V25_OPTIC_LOD_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_V31_MAIN_LOD_SKIPPED: AtomicU64 = AtomicU64::new(0);
pub static STAT_V31_MAIN_LOD_MISS_MOVE: AtomicU64 = AtomicU64::new(0);
pub static STAT_V31_MAIN_LOD_MISS_FADE: AtomicU64 = AtomicU64::new(0);

// ==================== Hook State (RAII HookGroup, ZERO static mut!) ====================
static UP_BASE: AtomicUsize = AtomicUsize::new(0);
static UP_RANGE_START: AtomicUsize = AtomicUsize::new(0);
static UP_RANGE_END: AtomicUsize = AtomicUsize::new(0);
// Dynamically learned C++ vtable of live `UnityEngine::Animator` instances seen inside Unity's own
// `Animator::UpdateAvatars` array (lives inside UnityPlayer.dll .rdata). Rejects freed/reused heap UAF!
static ANIMATOR_VTABLE_PRIMARY: AtomicUsize = AtomicUsize::new(0);
static ANIMATOR_VTABLE_MULTI: AtomicBool = AtomicBool::new(false);

static INSTALLED_HOOKS: Mutex<Vec<HookGroup>> = Mutex::new(Vec::new());

struct JobQueueSpinPatches {
    spin: AtomicCodePatch,
    wait_call: AtomicCodePatch,
}

static JOBQUEUE_SPIN_PATCHES: Mutex<JobQueueSpinPatches> = Mutex::new(JobQueueSpinPatches {
    spin: AtomicCodePatch::empty(),
    wait_call: AtomicCodePatch::empty(),
});

static TRAMP_UPDATE_AVATARS: AtomicUsize = AtomicUsize::new(0);
static TRAMP_PREPARE_FRAME_JOB: AtomicUsize = AtomicUsize::new(0);
static TRAMP_CALC_LODS_JOB: AtomicUsize = AtomicUsize::new(0);
static TRAMP_CAMERA_CULL: AtomicUsize = AtomicUsize::new(0);
static TRAMP_CALC_LODS_ENTRY: AtomicUsize = AtomicUsize::new(0);

static FN_CALC_LOD_MASK: AtomicUsize = AtomicUsize::new(0);
static FN_SYNC_TRANSFORMS: AtomicUsize = AtomicUsize::new(0);
static FN_WAIT_ON_ADDRESS_THUNK: AtomicUsize = AtomicUsize::new(0);
static FN_LIGHT_RENDER_LAYER_MASK: AtomicUsize = AtomicUsize::new(0);

// ==================== Double-Buffered Lock-Free T3 Animator Throttle Table (M4-U1) ====================
pub const MAX_ANIM_ENTRIES: usize = 256;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct AnimThrottleInput {
    pub animator_ptr: usize,
    pub player_ptr: usize,
    pub speed_scale: f32,
    pub should_run: u8,
    pub is_body: u8,
    pub _pad: [u8; 2],
}

#[derive(Clone, Copy)]
struct AnimThrottleEntry {
    animator_ptr: usize,
    player_ptr: usize,
    graph_ptr: usize,
    speed_scale: f32,
    should_run: u8,
    is_body: u8,
}

impl AnimThrottleEntry {
    const fn empty() -> Self {
        Self {
            animator_ptr: 0,
            player_ptr: 0,
            graph_ptr: 0,
            speed_scale: 1.0,
            should_run: 1,
            is_body: 0,
        }
    }
}

static ANIM_TABLE: DoubleBuffer<AnimThrottleEntry, MAX_ANIM_ENTRIES> =
    DoubleBuffer::new(AnimThrottleEntry::empty());

#[inline(always)]
pub fn force_next_implicit_sync() {
    FORCE_NEXT_IMPLICIT_SYNC.store(true, Ordering::Release);
}

#[inline(always)]
pub fn clear_forced_implicit_sync() {
    FORCE_NEXT_IMPLICIT_SYNC.store(false, Ordering::Release);
}

/// v2.1/v2.5.1: Called right after MainPlayer.ArmsLateUpdate executes explicit `Simulation.SyncTransforms`
/// (`UP!0xCF3650`), preventing both trailing same-frame implicit syncs AND next-frame Update-phase
/// redundant implicit syncs (static-terrain GroundCollisionRaycast 3.40% Main!).
#[inline(always)]
pub fn mark_explicit_sync_completed() {
    let f = FRAME_INDEX.load(Ordering::Relaxed);
    FORCE_NEXT_IMPLICIT_SYNC.store(false, Ordering::Release);
    LAST_SYNC_FRAME.store(f, Ordering::Relaxed);
    LAST_EXPLICIT_SYNC_FRAME.store(f, Ordering::Relaxed);
    LAST_SYNC_QPC.store(now_qpc(), Ordering::Relaxed);
}

#[repr(C)]
#[derive(Clone, Copy)]
struct AnimSlotHeader {
    slot: usize,  // +0x638
    gen_raw: u32, // +0x640
    _pad: u32,    // +0x644
}

#[repr(C)]
#[derive(Clone, Copy)]
struct PlayableSlotData {
    slot_gen: u32,    // +0x20
    _pad: u32,        // +0x24
    graph_ptr: usize, // +0x28
}

#[inline]
fn observe_live_animator_vtable(anim_ptr: usize) {
    let up_start = UP_RANGE_START.load(Ordering::Relaxed);
    let up_end = UP_RANGE_END.load(Ordering::Relaxed);
    if up_start == 0 || up_end <= up_start || ANIMATOR_VTABLE_MULTI.load(Ordering::Relaxed) {
        return;
    }
    let vt = unsafe { *(anim_ptr as *const usize) };
    if vt < up_start || vt >= up_end {
        return;
    }
    let primary = ANIMATOR_VTABLE_PRIMARY.load(Ordering::Relaxed);
    if primary == 0 {
        let _ = ANIMATOR_VTABLE_PRIMARY.compare_exchange(0, vt, Ordering::Release, Ordering::Relaxed);
    } else if primary != vt {
        // Fallback cleanly to full [UP_BASE, UP_END) range if Unity ever hosts >1 Animator vtable
        ANIMATOR_VTABLE_MULTI.store(true, Ordering::Release);
    }
}

/// Validates that `animator_ptr` points to a readable, live `UnityEngine::Animator` (via kernel-SEH
/// `ReadProcessMemory` + UnityPlayer vtable type-state verification) and extracts its `PlayableGraph*`.
/// Returns `None` if `animator_ptr` is freed/unmapped/reused (caller must reject entry),
/// `Some(0)` if the Animator is live but currently has no valid PlayableGraph,
/// or `Some(graph_ptr)` when bound.
fn validate_and_read_animator_graph(animator_ptr: usize) -> Option<usize> {
    if (animator_ptr & 7) != 0 {
        return None;
    }

    // 1) Safe-read C++ vtable at +0x00 via UntrustedNativePtr type-state verification
    let up_start = UP_RANGE_START.load(Ordering::Acquire);
    let up_end = UP_RANGE_END.load(Ordering::Acquire);
    let verified_anim: TypedPtr<AnimatorTag> = if up_start != 0 && up_end > up_start {
        let expected_vt = if ANIMATOR_VTABLE_MULTI.load(Ordering::Acquire) {
            0
        } else {
            ANIMATOR_VTABLE_PRIMARY.load(Ordering::Acquire)
        };
        UntrustedNativePtr::<AnimatorTag>::new(animator_ptr)
            .verify_vtable(up_start, up_end - up_start, expected_vt)?
            .as_typed()
    } else {
        let ptr = TypedPtr::<AnimatorTag>::from_addr(animator_ptr)?;
        let _vtable: usize = ptr.safe_read_field(0)?;
        ptr
    };

    // 2) Safe-read slot pointer (+0x638) & generation (+0x640)
    let hdr: AnimSlotHeader = verified_anim.safe_read_field(0x638)?;
    if hdr.slot < 0x10000 || (hdr.slot & 7) != 0 {
        return Some(0);
    }

    // 3) Safe-read slot generation (+0x20) & PlayableGraph* (+0x28)
    let slot_data: PlayableSlotData = match safe_read_val(hdr.slot.wrapping_add(0x20)) {
        Some(v) => v,
        None => return Some(0),
    };
    let gen_val = hdr.gen_raw & 0xFFFF_FFFE;
    if slot_data.slot_gen != gen_val {
        return Some(0);
    }
    if slot_data.graph_ptr < 0x10000 || (slot_data.graph_ptr & 7) != 0 {
        return Some(0);
    }
    Some(slot_data.graph_ptr)
}

pub unsafe fn sync_anim_table(inputs: *const AnimThrottleInput, count: usize) {
    if inputs.is_null() || count == 0 {
        ANIM_TABLE.clear();
        return;
    }
    let clamped = count.min(MAX_ANIM_ENTRIES);
    let slice = unsafe { core::slice::from_raw_parts(inputs, clamped) };
    ANIM_TABLE.publish(slice.iter().filter_map(|inp| {
        // Freed/reused/invalid Animator*: reject cleanly without faulting!
        let graph_ptr = validate_and_read_animator_graph(inp.animator_ptr)?;
        let scale = if inp.speed_scale.is_finite() {
            inp.speed_scale.clamp(1.0, 8.0)
        } else {
            1.0
        };
        Some(AnimThrottleEntry {
            animator_ptr: inp.animator_ptr,
            player_ptr: inp.player_ptr,
            graph_ptr,
            speed_scale: scale,
            should_run: inp.should_run,
            is_body: inp.is_body,
        })
    }));
}

pub unsafe fn clear_anim_table() {
    ANIM_TABLE.clear();
}

/// 0-frame death/hit wakeup cleanup: publishes a filtered back-buffer copy excluding `player_ptr`
/// (never mutates the live read buffer in-place, staying formally race-free with JobWorkers).
pub fn clear_player_anim_entry(player_ptr: usize) {
    if player_ptr < 0x10000 {
        return;
    }
    let mut kept = [AnimThrottleEntry::empty(); MAX_ANIM_ENTRIES];
    let mut out_n = 0usize;
    let found = ANIM_TABLE.read(|src| {
        let mut any = false;
        for &e in src {
            if e.player_ptr == player_ptr {
                any = true;
            } else if out_n < MAX_ANIM_ENTRIES {
                kept[out_n] = e;
                out_n += 1;
            }
        }
        any
    });
    if found {
        ANIM_TABLE.publish(kept[..out_n].iter().copied());
    }
}

pub fn set_optic_camera_ptr(cam_ptr: usize) {
    let prev = OPTIC_NATIVE_CAM_PTR.swap(cam_ptr, Ordering::AcqRel);
    if prev != cam_ptr {
        OPTIC_LOD_EPOCH.fetch_add(1, Ordering::Release);
    }
}

pub fn set_main_camera_ptr(cam_ptr: usize) {
    let prev = MAIN_NATIVE_CAM_PTR.swap(cam_ptr, Ordering::AcqRel);
    if prev != cam_ptr {
        MAIN_LOD_EPOCH.fetch_add(1, Ordering::Release);
    }
}

pub fn set_main_lod_params(move_meters: f32, max_age_ms: u32) {
    let m = if move_meters.is_finite() {
        move_meters.clamp(0.05, 1.50)
    } else {
        0.50
    };
    V31_MAIN_LOD_MOVE_SQ_BITS.store((m * m).to_bits(), Ordering::Relaxed);
    V31_MAIN_LOD_MAX_AGE_MS.store(max_age_ms.clamp(16, 150), Ordering::Relaxed);
}

pub fn invalidate_main_lod_cache() {
    MAIN_LOD_EPOCH.fetch_add(1, Ordering::Release);
}

pub fn reset_p101_sync_state() {
    FORCE_NEXT_IMPLICIT_SYNC.store(true, Ordering::Release);
    LAST_SYNC_FRAME.store(u64::MAX, Ordering::Relaxed);
    LAST_EXPLICIT_SYNC_FRAME.store(u64::MAX, Ordering::Relaxed);
    LAST_SYNC_QPC.store(0, Ordering::Relaxed);
}

pub fn reset_sync_state() {
    reset_p101_sync_state();
    OPTIC_ACTIVE_NOW.store(false, Ordering::Relaxed);
    OPTIC_NATIVE_CAM_PTR.store(0, Ordering::Release);
    MAIN_NATIVE_CAM_PTR.store(0, Ordering::Release);
    OPTIC_LOD_EPOCH.fetch_add(1, Ordering::Release);
    MAIN_LOD_EPOCH.fetch_add(1, Ordering::Release);
    unsafe {
        reset_optic_lod_cache();
        reset_main_lod_cache();
    }
}

// ==================== Init / Shutdown / Live Patch Controls ====================

pub unsafe fn install_all(up_base: usize, slab: &RelaySlab) -> u64 {
    let up_img_size = get_module_image_size(up_base);
    UP_RANGE_START.store(up_base, Ordering::Release);
    UP_RANGE_END.store(up_base.saturating_add(up_img_size), Ordering::Release);
    ANIMATOR_VTABLE_PRIMARY.store(0, Ordering::Release);
    ANIMATOR_VTABLE_MULTI.store(false, Ordering::Release);
    UP_BASE.store(up_base, Ordering::Release);
    FN_CALC_LOD_MASK.store(up_base + RVA_CALC_LOD_MASK, Ordering::Release);
    FN_SYNC_TRANSFORMS.store(up_base + RVA_SYNC_TRANSFORMS, Ordering::Release);
    FN_WAIT_ON_ADDRESS_THUNK.store(up_base + RVA_WAIT_ON_ADDRESS_THUNK, Ordering::Release);
    FN_LIGHT_RENDER_LAYER_MASK.store(up_base + RVA_LIGHT_RENDER_LAYER_MASK, Ordering::Release);

    let mut groups: Vec<HookGroup> = Vec::new();
    let mut mask: u64 = 0;

    // M4-U1a + M4-U1b -> bit 0 (transactional: rolls back U1a automatically if U1b fails!)
    let u1_res: Result<HookGroup, HookError> = (|| {
        let mut tx = HookTransaction::new();
        let t1 = unsafe {
            tx.install_inline(
                slab,
                up_base + RVA_UPDATE_AVATARS,
                detour_update_avatars as *const () as usize,
                &SIG_UPDATE_AVATARS,
            )?
        };
        TRAMP_UPDATE_AVATARS.store(t1, Ordering::Release);
        let t2 = unsafe {
            tx.install_inline(
                slab,
                up_base + RVA_PREPARE_FRAME_JOB,
                detour_prepare_frame_job as *const () as usize,
                &SIG_PREPARE_FRAME_JOB,
            )?
        };
        TRAMP_PREPARE_FRAME_JOB.store(t2, Ordering::Release);
        Ok(tx.commit())
    })();
    if let Ok(g) = u1_res {
        groups.push(g);
        mask |= 1u64 << 0;
    } else {
        TRAMP_UPDATE_AVATARS.store(0, Ordering::Release);
        TRAMP_PREPARE_FRAME_JOB.store(0, Ordering::Release);
    }

    // M4-U2 signature -> bit 1
    unsafe {
        let p1 = core::slice::from_raw_parts((up_base + RVA_JOBQUEUE_STEAL_FENCE1) as *const u8, 5);
        let p2 = core::slice::from_raw_parts((up_base + RVA_JOBQUEUE_STEAL_FENCE2) as *const u8, 5);
        if p1 == SIG_LOCK_OR_RSP_0 && p2 == SIG_LOCK_OR_RSP_0 {
            mask |= 1u64 << 1;
        }
        // M4-U3 signature -> bit 2
        let pl = core::slice::from_raw_parts((up_base + RVA_LIGHT_LIST_COUNT_LOOP) as *const u8, 25);
        if pl == SIG_LIGHT_COUNT_LOOP {
            mask |= 1u64 << 2;
        }
    }

    // M4-U4 AVX2 LOD -> bit 3
    if is_x86_feature_detected!("avx2") && is_x86_feature_detected!("fma") {
        let mut tx = HookTransaction::new();
        if let Ok(t) = unsafe {
            tx.install_inline(
                slab,
                up_base + RVA_CALC_LODS_JOB,
                detour_calc_lods_job as *const () as usize,
                &SIG_CALC_LODS_JOB,
            )
        } {
            TRAMP_CALC_LODS_JOB.store(t, Ordering::Release);
            groups.push(tx.commit());
            mask |= 1u64 << 3;
        }
    }

    // V2 P1-01: UP!0x0CE6ED0 SyncTransformsIfAutoSyncEnabled -> bit 13
    {
        let mut tx = HookTransaction::new();
        if unsafe {
            tx.install_replace(
                slab,
                up_base + RVA_SYNC_IF_AUTO,
                detour_sync_if_auto as *const () as usize,
                &SIG_SYNC_IF_AUTO,
            )
        }
        .is_ok()
        {
            groups.push(tx.commit());
            mask |= 1u64 << 13;
        }
    }

    // V2.6 split of V2.2-U1 JobQueue two-stage Spin-before-Sleep:
    //   bit 38: Unity JobQueue::Steal spin limit patch (UP!0x14DCAB2: cmp eax, 0x0A -> 0x7F)
    //   bit 31: Rust WaitOnAddress user-mode spin detour (UP!0x14DCB36)
    if let Ok(mut patches) = JOBQUEUE_SPIN_PATCHES.lock() {
        if let Ok(p) = unsafe {
            AtomicCodePatch::verify(
                up_base + RVA_JOBQUEUE_SPIN_CMP,
                &SIG_JOBQUEUE_SPIN_CMP,
                &PATCH_JOBQUEUE_SPIN_127,
            )
        } {
            patches.spin = p;
            mask |= 1u64 << 38;
        }
        if let Ok(thunk) = slab.alloc_chunk(16) {
            let mut sb = StubBuilder::new();
            sb.emit_abs_jmp(detour_jobqueue_wait_on_address as *const () as u64);
            unsafe { core::ptr::copy_nonoverlapping(sb.as_slice().as_ptr(), thunk, sb.as_slice().len()) };
            let call_site = up_base + RVA_JOBQUEUE_WAIT_CALL;
            let rel = (thunk as isize) - ((call_site + 5) as isize);
            if rel >= i32::MIN as isize && rel <= i32::MAX as isize {
                let mut call_bytes = [0u8; 5];
                call_bytes[0] = 0xE8;
                call_bytes[1..5].copy_from_slice(&(rel as i32).to_le_bytes());
                if let Ok(p) = unsafe {
                    AtomicCodePatch::verify(call_site, &SIG_JOBQUEUE_WAIT_CALL, &call_bytes)
                } {
                    patches.wait_call = p;
                    mask |= 1u64 << 31;
                }
            }
        }
    }

    // V2.2-U2: Camera.Cull 90k-renderer flag byte-scan 32-wide AVX2 -> bit 32
    if is_x86_feature_detected!("avx2") {
        if let Ok(g) = unsafe { install_cull_flags_avx2_mid_stub(up_base, slab) } {
            groups.push(g);
            mask |= 1u64 << 32;
        }
    }

    // V2.5-LightCull: LightManager::CullLights stateless cache-line-0 filter + 2-stage prefetch -> bit 35
    if let Ok(g) = unsafe { install_light_cull_mid_stub(up_base, slab) } {
        groups.push(g);
        mask |= 1u64 << 35;
    }

    // V2.5-OpticLOD + V3.1-MainLOD: Camera::Cull TLS guard + CalculateLODs private-snapshot cache -> bits 36 & 42
    // Transactional: if CalculateLODs fails, Camera::Cull rolls back automatically on Drop!
    let lod_res: Result<HookGroup, HookError> = (|| {
        let mut tx = HookTransaction::new();
        let t_cam = unsafe {
            tx.install_inline(
                slab,
                up_base + RVA_CAMERA_CULL,
                detour_camera_cull as *const () as usize,
                &SIG_CAMERA_CULL,
            )?
        };
        TRAMP_CAMERA_CULL.store(t_cam, Ordering::Release);
        let t_entry = unsafe {
            tx.install_inline(
                slab,
                up_base + RVA_CALC_LODS_ENTRY,
                detour_calc_lods_entry as *const () as usize,
                &SIG_CALC_LODS_ENTRY,
            )?
        };
        TRAMP_CALC_LODS_ENTRY.store(t_entry, Ordering::Release);
        Ok(tx.commit())
    })();
    if let Ok(g) = lod_res {
        groups.push(g);
        // Bit 36 (V2.5-OpticLOD) & Bit 42 (V3.1-MainLOD) share the exact same Camera::Cull + CalculateLODs hooks.
        mask |= (1u64 << 36) | (1u64 << 42);
    } else {
        TRAMP_CAMERA_CULL.store(0, Ordering::Release);
        TRAMP_CALC_LODS_ENTRY.store(0, Ordering::Release);
    }

    if let Ok(mut installed) = INSTALLED_HOOKS.lock() {
        installed.extend(groups);
    }

    mask
}

/// Synchronizes the hardware code patches for JobQueue two-layer spin (V26-P0-1 split):
/// - `spin` (bit 38): Unity `JobQueue::Steal` 0x0A -> 0x7F limit patch
/// - `wait_call` (bit 31): Rust `WaitOnAddress` user-mode spin detour (auto-bypassed when SpinUs == 0)
/// Both only stay active IN-RAID (zero idle menu power/CPU tax!).
pub unsafe fn sync_v22_jobqueue_spin_patches() {
    let in_raid = IN_RAID.load(Ordering::SeqCst);
    let want_steal = ENABLE_V26_JOBQUEUE_STEAL_SPIN.load(Ordering::SeqCst) && in_raid;
    let want_wait = ENABLE_V22_JOBQUEUE_SPIN.load(Ordering::SeqCst)
        && in_raid
        && V25_SPIN_BUDGET_US.load(Ordering::Relaxed) > 0;
    if let Ok(mut patches) = JOBQUEUE_SPIN_PATCHES.lock() {
        unsafe {
            let _ = patches.spin.set_active(want_steal);
            let _ = patches.wait_call.set_active(want_wait);
        }
    }
}

pub unsafe fn set_u2_jobqueue_tso(enable: bool) -> bool {
    let base = UP_BASE.load(Ordering::Acquire);
    if base == 0 {
        return false;
    }
    ENABLE_U2_JOBQUEUE_TSO.store(enable, Ordering::SeqCst);
    let already = STAT_U2_PATCHED.load(Ordering::SeqCst);
    if enable == already {
        return true;
    }

    let a1 = base + RVA_JOBQUEUE_STEAL_FENCE1;
    let a2 = base + RVA_JOBQUEUE_STEAL_FENCE2;
    let expect = if enable { &SIG_LOCK_OR_RSP_0 } else { &NOP_5 };
    let target = if enable { &NOP_5 } else { &SIG_LOCK_OR_RSP_0 };

    unsafe {
        let cur1 = core::slice::from_raw_parts(a1 as *const u8, 5);
        let cur2 = core::slice::from_raw_parts(a2 as *const u8, 5);
        if cur1 != expect || cur2 != expect {
            return false;
        }
        if patch_code_bytes_atomic(a1, target).is_err() {
            return false;
        }
        if patch_code_bytes_atomic(a2, target).is_err() {
            let _ = patch_code_bytes_atomic(a1, expect);
            return false;
        }
    }
    STAT_U2_PATCHED.store(enable, Ordering::SeqCst);
    true
}

pub unsafe fn probe_and_set_u3_light_o1(enable: bool) -> i32 {
    let base = UP_BASE.load(Ordering::Acquire);
    if base == 0 {
        return 0;
    }
    ENABLE_U3_LIGHT_O1.store(enable, Ordering::SeqCst);
    let patch_addr = base + RVA_LIGHT_LIST_COUNT_LOOP;

    if !enable {
        if STAT_U3_PATCHED.load(Ordering::SeqCst) {
            unsafe {
                let cur = core::slice::from_raw_parts(patch_addr as *const u8, 25);
                if cur == PATCH_LIGHT_COUNT_O1 {
                    let _ = patch_code_bytes_atomic(patch_addr, &SIG_LIGHT_COUNT_LOOP);
                }
            }
            STAT_U3_PATCHED.store(false, Ordering::SeqCst);
        }
        return 1;
    }

    let (list_count, dense_count) = unsafe {
        let lm = *((base + RVA_LIGHT_MANAGER_GLOBAL) as *const usize);
        if lm < 0x10000 {
            return -1;
        }
        let mut node = *((lm + 8) as *const usize);
        let mut cnt: u32 = 0;
        while node != lm && node >= 0x10000 && cnt < 200_000 {
            node = *((node + 8) as *const usize);
            cnt += 1;
        }
        if node != lm {
            return -2;
        }
        let dense = *((lm + 0x1C) as *const u32);
        (cnt, dense)
    };

    STAT_U3_LIST_COUNT.store(list_count, Ordering::Relaxed);
    STAT_U3_DENSE_COUNT.store(dense_count, Ordering::Relaxed);

    let safe_match = list_count >= 10
        && dense_count >= list_count
        && dense_count <= list_count.saturating_add(64);
    STAT_U3_VERIFIED.store(safe_match, Ordering::SeqCst);

    if !safe_match {
        return 0;
    }

    if !STAT_U3_PATCHED.load(Ordering::SeqCst) {
        unsafe {
            let cur = core::slice::from_raw_parts(patch_addr as *const u8, 25);
            if cur != SIG_LIGHT_COUNT_LOOP {
                return -3;
            }
            if patch_code_bytes_atomic(patch_addr, &PATCH_LIGHT_COUNT_O1).is_err() {
                return -4;
            }
        }
        STAT_U3_PATCHED.store(true, Ordering::SeqCst);
    }
    1
}

pub unsafe fn uninstall_all() {
    ENABLE_U1_ANIM_PARALLEL.store(false, Ordering::SeqCst);
    ENABLE_U4_LOD_AVX2.store(false, Ordering::SeqCst);
    ENABLE_P101_SYNC_COALESCE.store(false, Ordering::SeqCst);
    ENABLE_V22_JOBQUEUE_SPIN.store(false, Ordering::SeqCst);
    ENABLE_V26_JOBQUEUE_STEAL_SPIN.store(false, Ordering::SeqCst);
    ENABLE_V22_CULL_FLAGS_AVX2.store(false, Ordering::SeqCst);
    ENABLE_V25_LIGHT_CULL_OPT.store(false, Ordering::SeqCst);
    ENABLE_V25_OPTIC_LOD_CACHE.store(false, Ordering::SeqCst);
    ENABLE_V31_MAIN_LOD_CACHE.store(false, Ordering::SeqCst);
    OPTIC_ACTIVE_NOW.store(false, Ordering::SeqCst);
    OPTIC_NATIVE_CAM_PTR.store(0, Ordering::SeqCst);
    MAIN_NATIVE_CAM_PTR.store(0, Ordering::SeqCst);
    OPTIC_LOD_EPOCH.fetch_add(1, Ordering::SeqCst);
    MAIN_LOD_EPOCH.fetch_add(1, Ordering::SeqCst);
    ANIMATOR_VTABLE_PRIMARY.store(0, Ordering::SeqCst);
    ANIMATOR_VTABLE_MULTI.store(false, Ordering::SeqCst);
    UP_RANGE_START.store(0, Ordering::SeqCst);
    UP_RANGE_END.store(0, Ordering::SeqCst);
    if let Ok(mut patches) = JOBQUEUE_SPIN_PATCHES.lock() {
        unsafe {
            let _ = patches.spin.set_active(false);
            let _ = patches.wait_call.set_active(false);
        }
    }
    unsafe {
        let _ = set_u2_jobqueue_tso(false);
        let _ = probe_and_set_u3_light_o1(false);
    }
    if let Ok(mut hooks) = INSTALLED_HOOKS.lock() {
        while let Some(group) = hooks.pop() {
            drop(group);
        }
    }
    TRAMP_UPDATE_AVATARS.store(0, Ordering::SeqCst);
    TRAMP_PREPARE_FRAME_JOB.store(0, Ordering::SeqCst);
    TRAMP_CALC_LODS_JOB.store(0, Ordering::SeqCst);
    TRAMP_CAMERA_CULL.store(0, Ordering::SeqCst);
    TRAMP_CALC_LODS_ENTRY.store(0, Ordering::SeqCst);
    unsafe {
        reset_optic_lod_cache();
        reset_main_lod_cache();
    }
}

// ==================== V2 P1-01: UP!0x0CE6ED0 SyncTransformsIfAutoSyncEnabled ====================
// Coalesces 50-100 redundant per-frame implicit SyncTransforms calls into frame-boundary &
// critical-boundary syncs (BallisticsTick, MainPlayer.ArmsLateUpdate, new frame, or >=4ms safety cap).
// Explicit Physics.SyncTransforms() & Physics.Simulate call UP!0x0CF3650 directly and ALWAYS execute!

type SyncTransformsFn = unsafe extern "C" fn();

#[inline(always)]
fn should_run_implicit_sync(
    frame: u64,
    last_sync_frame: u64,
    last_explicit_frame: u64,
    forced: bool,
    elapsed_ticks: i64,
    stale_ticks: i64,
) -> bool {
    let stale = elapsed_ticks >= stale_ticks;
    // v2.5.1: MainPlayer.ArmsLateUpdate executes an explicit full-scene Simulation.SyncTransforms()
    // at the end of every frame. When explicit sync completed on the immediately preceding frame
    // (frame <= last_explicit + 1) and elapsed < 33ms, skip the redundant Update-phase implicit
    // sync (3.40% Main triggered by static-terrain GroundCollisionRaycast). BallisticsTick still
    // sets `forced = true` for 0-frame bullet hit-reg, and if ArmsLateUpdate stops (death/spectator)
    // or frame drops <30 FPS (>=33ms), we automatically fall back to 1x/frame implicit sync!
    let covered_by_recent_explicit =
        last_explicit_frame != u64::MAX && frame <= last_explicit_frame.saturating_add(1) && !stale;
    let new_frame = last_sync_frame != frame && !covered_by_recent_explicit;
    forced || new_frame || stale
}

unsafe extern "C" fn detour_sync_if_auto(mgr: *mut u8) {
    if mgr.is_null() {
        return;
    }
    let sync_addr = FN_SYNC_TRANSFORMS.load(Ordering::Acquire);
    if sync_addr == 0 {
        return;
    }
    unsafe {
        if *mgr.add(0x106) == 0 {
            return;
        }
        let sync_fn: SyncTransformsFn = core::mem::transmute(sync_addr);
        if !ENABLE_P101_SYNC_COALESCE.load(Ordering::Relaxed) || !IN_RAID.load(Ordering::Relaxed) {
            sync_fn();
            return;
        }

        STAT_P101_SYNC_TOTAL.fetch_add(1, Ordering::Relaxed);

        let frame = FRAME_INDEX.load(Ordering::Relaxed);
        let forced = FORCE_NEXT_IMPLICIT_SYNC.swap(false, Ordering::AcqRel);
        let last_sync_frame = LAST_SYNC_FRAME.load(Ordering::Relaxed);
        let last_explicit_frame = LAST_EXPLICIT_SYNC_FRAME.load(Ordering::Relaxed);
        let now = now_qpc();
        let elapsed = now.saturating_sub(LAST_SYNC_QPC.load(Ordering::Relaxed));
        let stale_ticks = 33 * qpc_ticks_per_ms();

        if should_run_implicit_sync(frame, last_sync_frame, last_explicit_frame, forced, elapsed, stale_ticks) {
            LAST_SYNC_FRAME.store(frame, Ordering::Relaxed);
            LAST_SYNC_QPC.store(now, Ordering::Relaxed);
            sync_fn();
        } else {
            STAT_P101_SYNC_SKIPPED.fetch_add(1, Ordering::Relaxed);
        }
    }
}

// ==================== M4-U1a: UP!0x08EFD20 Animator::UpdateAvatars ====================

#[repr(C)]
#[derive(Clone, Copy)]
struct UnityDynamicArray {
    data: *mut usize,
    mem_label: usize,
    size: usize,
    capacity: usize,
}

type UpdateAvatarsFn = unsafe extern "C" fn(*mut UnityDynamicArray, u8, u8, u8);

unsafe extern "C" fn detour_update_avatars(
    arr: *mut UnityDynamicArray,
    arg_dl: u8,
    arg_r8: u8,
    arg_r9: u8,
) {
    let tramp = TRAMP_UPDATE_AVATARS.load(Ordering::Acquire);
    if tramp == 0 {
        return;
    }
    let orig: UpdateAvatarsFn = unsafe { core::mem::transmute(tramp) };

    if !ENABLE_U1_ANIM_PARALLEL.load(Ordering::Relaxed) || arr.is_null() {
        unsafe { orig(arr, arg_dl, arg_r8, arg_r9) };
        return;
    }

    let hdr = unsafe { *arr };
    if hdr.size <= 1 || hdr.size > 512 || hdr.data.is_null() {
        unsafe { orig(arr, arg_dl, arg_r8, arg_r9) };
        return;
    }

    let mut filtered = [0usize; 512];
    let mut filtered_len = 0usize;
    let mut stepped_tail = [0usize; MAX_ANIM_ENTRIES];
    let mut stepped_tail_len = 0usize;

    let mut saved_speeds: [(usize, f32, usize, f32); MAX_ANIM_ENTRIES] =
        [(0, 0.0, 0, 0.0); MAX_ANIM_ENTRIES];
    let mut saved_count = 0usize;
    let mut skipped_local = 0u64;
    let mut stepped_local = 0u64;

    let has_table = ANIM_TABLE.read(|entries| {
        if entries.is_empty() {
            return false;
        }
        unsafe {
            for i in 0..hdr.size {
                let elem = *hdr.data.add(i);
                if elem < 0x10000 {
                    filtered[filtered_len] = elem;
                    filtered_len += 1;
                    continue;
                }
                let anim_ptr = *((elem + 0xC0) as *const usize);
                let matched = if anim_ptr >= 0x10000 {
                    observe_live_animator_vtable(anim_ptr);
                    entries.iter().find(|e| e.animator_ptr == anim_ptr)
                } else {
                    None
                };

                if let Some(e) = matched {
                    if e.should_run == 0 {
                        skipped_local += 1;
                        if e.is_body != 0 && e.player_ptr >= 0x10000 {
                            crate::mc_engine::apply_kinematic_for_skipped_player(e.player_ptr, e.is_body);
                        }
                        continue;
                    }
                    stepped_local += 1;
                    if e.speed_scale > 1.01 && saved_count < MAX_ANIM_ENTRIES {
                        let speed_ptr = (anim_ptr + 0x4A8) as *mut f32;
                        let orig_spd = *speed_ptr;
                        if orig_spd.is_finite() && orig_spd > 0.02 && orig_spd < 4.0 {
                            let mut pslot: usize = 0;
                            let mut pval: f32 = 0.0;
                            let p628 = *((anim_ptr + 0x628) as *const usize);
                            if p628 >= 0x10000 {
                                let s = *((p628 + 0x128) as *const usize);
                                if s >= 0x10000 {
                                    pslot = s;
                                    pval = *(s as *const f32);
                                }
                            }
                            saved_speeds[saved_count] = (anim_ptr, orig_spd, pslot, pval);
                            saved_count += 1;
                            *speed_ptr = orig_spd * e.speed_scale;
                        }
                    }
                    if stepped_tail_len < MAX_ANIM_ENTRIES {
                        stepped_tail[stepped_tail_len] = elem;
                        stepped_tail_len += 1;
                        continue;
                    }
                }

                filtered[filtered_len] = elem;
                filtered_len += 1;
            }

            for k in 0..stepped_tail_len {
                if filtered_len < 512 {
                    filtered[filtered_len] = stepped_tail[k];
                    filtered_len += 1;
                }
            }
        }
        true
    });

    if !has_table {
        unsafe { orig(arr, arg_dl, arg_r8, arg_r9) };
        return;
    }

    if skipped_local > 0 {
        STAT_U1_ANIM_SKIPPED.fetch_add(skipped_local, Ordering::Relaxed);
    }
    if stepped_local > 0 {
        STAT_U1_ANIM_STEPPED.fetch_add(stepped_local, Ordering::Relaxed);
    }

    if filtered_len == 0 {
        unsafe {
            for k in 0..saved_count {
                let (ap, os, ps, pv) = saved_speeds[k];
                *((ap + 0x4A8) as *mut f32) = os;
                if ps != 0 {
                    *(ps as *mut f32) = pv;
                }
            }
        }
        return;
    }

    let mut stack_arr = UnityDynamicArray {
        data: filtered.as_mut_ptr(),
        mem_label: hdr.mem_label,
        size: filtered_len,
        capacity: (filtered_len << 1) | 1,
    };

    unsafe {
        orig(&mut stack_arr, arg_dl, arg_r8, arg_r9);
        for k in 0..saved_count {
            let (ap, os, ps, pv) = saved_speeds[k];
            *((ap + 0x4A8) as *mut f32) = os;
            if ps != 0 {
                *(ps as *mut f32) = pv;
            }
        }
    }
}

// ==================== M4-U1b: UP!0x10CEAD0 PlayableGraph::PrepareFrameJob ====================

type PrepareFrameJobFn = unsafe extern "C" fn(*const u8, u32);

unsafe extern "C" fn detour_prepare_frame_job(job_array: *const u8, index: u32) {
    let tramp = TRAMP_PREPARE_FRAME_JOB.load(Ordering::Acquire);
    if tramp == 0 {
        return;
    }
    let orig: PrepareFrameJobFn = unsafe { core::mem::transmute(tramp) };

    if !ENABLE_U1_ANIM_PARALLEL.load(Ordering::Relaxed) || job_array.is_null() {
        unsafe { orig(job_array, index) };
        return;
    }

    unsafe {
        let entry_ptr = job_array.add((index as usize) * 0x50);
        let graph_ptr = *(entry_ptr.add(0x48) as *const usize);
        let matched = if graph_ptr >= 0x10000 {
            ANIM_TABLE.read(|entries| entries.iter().copied().find(|e| e.graph_ptr == graph_ptr))
        } else {
            None
        };
        if let Some(e) = matched {
            if e.should_run == 0 {
                STAT_U1_GRAPH_SKIPPED.fetch_add(1, Ordering::Relaxed);
                return;
            }
            STAT_U1_GRAPH_STEPPED.fetch_add(1, Ordering::Relaxed);
            if e.speed_scale > 1.01 {
                let mut local_copy = [0u8; 0x50];
                core::ptr::copy_nonoverlapping(entry_ptr, local_copy.as_mut_ptr(), 0x50);
                let dt0 = *(local_copy.as_ptr() as *const f32);
                let dt1 = *(local_copy.as_ptr().add(4) as *const f32);
                let dt2 = *(local_copy.as_ptr().add(8) as *const f32);
                *(local_copy.as_mut_ptr() as *mut f32) = (dt0 * e.speed_scale).min(0.25);
                *(local_copy.as_mut_ptr().add(4) as *mut f32) = (dt1 * e.speed_scale).min(0.25);
                *(local_copy.as_mut_ptr().add(8) as *mut f32) = (dt2 * e.speed_scale).min(0.25);
                orig(local_copy.as_ptr(), 0);
                return;
            }
        }
        orig(job_array, index);
    }
}

// ==================== M4-U4: UP!0x12E9340 LODGroupManager::CalculateLODsJob (AVX2 8-wide!) ====================

type CalcLodsJobFn = unsafe extern "C" fn(*mut u8, u32);
type CalcLodMaskFn = unsafe extern "C" fn(
    *const u8,
    f32,
    u32,
    u32,
    f32,
    *mut u8,
    *mut f32,
    *mut u32,
);

unsafe extern "C" fn detour_calc_lods_job(job_data: *mut u8, batch_idx: u32) {
    if !ENABLE_U4_LOD_AVX2.load(Ordering::Relaxed) || job_data.is_null() {
        let tramp = TRAMP_CALC_LODS_JOB.load(Ordering::Acquire);
        if tramp != 0 {
            let orig: CalcLodsJobFn = unsafe { core::mem::transmute(tramp) };
            unsafe { orig(job_data, batch_idx) };
        }
        return;
    }

    unsafe {
        calc_lods_job_avx2(job_data, batch_idx);
    }
}

#[cold]
#[inline(never)]
unsafe fn invoke_calc_lod_mask_cold(
    lod: *const u8,
    scaled_dist: f32,
    max_lod_level: u32,
    max_lod_mask: u32,
    fade_speed: f32,
    om: *mut u8,
    of: *mut f32,
) {
    let mut scratch: u32 = 0;
    let calc_addr = FN_CALC_LOD_MASK.load(Ordering::Acquire);
    if calc_addr == 0 {
        return;
    }
    unsafe {
        let calc_mask_orig: CalcLodMaskFn = core::mem::transmute(calc_addr);
        calc_mask_orig(
            lod,
            scaled_dist,
            max_lod_level,
            max_lod_mask,
            fade_speed,
            om,
            of,
            &mut scratch,
        );
    }
}

#[target_feature(enable = "avx2,fma")]
unsafe fn calc_lods_job_avx2(job_data: *mut u8, batch_idx: u32) {
    unsafe {
        let range_off = (batch_idx as usize) * 12;
        let start = *(job_data.add(range_off) as *const i32) as usize;
        let count = *(job_data.add(range_off + 4) as *const i32) as usize;
        if count == 0 {
            return;
        }
        let end = start + count;

        let lod_base = *(job_data.add(0xC0) as *const *const u8);
        let out_masks = *(job_data.add(0xC8) as *const *mut u8);
        let out_fades = *(job_data.add(0xD0) as *const *mut f32);
        let cam_x = *(job_data.add(0xD8) as *const f32);
        let cam_y = *(job_data.add(0xDC) as *const f32);
        let cam_z = *(job_data.add(0xE0) as *const f32);
        let scale_sq = *(job_data.add(0xE4) as *const f32);
        let fade_speed = *(job_data.add(0xE8) as *const f32);
        let max_lod_level = *(job_data.add(0xEC)) as u32;
        let max_lod_mask = *(job_data.add(0xED)) as u32;

        if lod_base.is_null() || out_masks.is_null() || out_fades.is_null() {
            return;
        }

        let v_cam_x = _mm256_set1_ps(cam_x);
        let v_cam_y = _mm256_set1_ps(cam_y);
        let v_cam_z = _mm256_set1_ps(cam_z);
        let v_scale_sq = _mm256_set1_ps(scale_sq);
        let v_zero = _mm256_setzero_ps();

        let mut fast_local = 0u64;
        let mut fallback_local = 0u64;

        let mut i = start;
        while i + 8 <= end {
            let p0 = lod_base.add(i * 0x68);
            let p1 = p0.add(0x68);
            let p2 = p1.add(0x68);
            let p3 = p2.add(0x68);
            let p4 = p3.add(0x68);
            let p5 = p4.add(0x68);
            let p6 = p5.add(0x68);
            let p7 = p6.add(0x68);

            if i + 24 <= end {
                let pf = lod_base.add((i + 16) * 0x68);
                _mm_prefetch(pf as *const i8, _MM_HINT_T0);
                _mm_prefetch(pf.add(0x68 * 2) as *const i8, _MM_HINT_T0);
                _mm_prefetch(pf.add(0x68 * 4) as *const i8, _MM_HINT_T0);
                _mm_prefetch(pf.add(0x68 * 6) as *const i8, _MM_HINT_T0);
            }

            let xs = _mm256_setr_ps(
                *(p0 as *const f32), *(p1 as *const f32), *(p2 as *const f32), *(p3 as *const f32),
                *(p4 as *const f32), *(p5 as *const f32), *(p6 as *const f32), *(p7 as *const f32),
            );
            let ys = _mm256_setr_ps(
                *(p0.add(4) as *const f32), *(p1.add(4) as *const f32), *(p2.add(4) as *const f32), *(p3.add(4) as *const f32),
                *(p4.add(4) as *const f32), *(p5.add(4) as *const f32), *(p6.add(4) as *const f32), *(p7.add(4) as *const f32),
            );
            let zs = _mm256_setr_ps(
                *(p0.add(8) as *const f32), *(p1.add(8) as *const f32), *(p2.add(8) as *const f32), *(p3.add(8) as *const f32),
                *(p4.add(8) as *const f32), *(p5.add(8) as *const f32), *(p6.add(8) as *const f32), *(p7.add(8) as *const f32),
            );
            let max_dists = _mm256_setr_ps(
                *(p0.add(0x10) as *const f32), *(p1.add(0x10) as *const f32), *(p2.add(0x10) as *const f32), *(p3.add(0x10) as *const f32),
                *(p4.add(0x10) as *const f32), *(p5.add(0x10) as *const f32), *(p6.add(0x10) as *const f32), *(p7.add(0x10) as *const f32),
            );

            let dx = _mm256_sub_ps(xs, v_cam_x);
            let dy = _mm256_sub_ps(ys, v_cam_y);
            let dz = _mm256_sub_ps(zs, v_cam_z);

            let d2 = _mm256_fmadd_ps(dz, dz, _mm256_fmadd_ps(dy, dy, _mm256_mul_ps(dx, dx)));
            let scaled_d2 = _mm256_max_ps(_mm256_mul_ps(d2, v_scale_sq), v_zero);

            let max_d2 = _mm256_mul_ps(max_dists, max_dists);
            let cull_cmp = _mm256_cmp_ps::<_CMP_GE_OQ>(scaled_d2, max_d2);
            let cull_bits = _mm256_movemask_ps(cull_cmp) as u32;

            let ptrs = [p0, p1, p2, p3, p4, p5, p6, p7];

            if cull_bits == 0xFF {
                let force_or = *p0.add(0x60) | *p1.add(0x60) | *p2.add(0x60) | *p3.add(0x60)
                    | *p4.add(0x60) | *p5.add(0x60) | *p6.add(0x60) | *p7.add(0x60);
                if force_or == 0 {
                    let mut any_anim_fade = false;
                    for &lod in &ptrs {
                        let lod_cnt = *(lod.add(0x14) as *const u32);
                        if lod_cnt > 0
                            && lod_cnt < 8
                            && ((*(lod.add(0x38 + ((lod_cnt - 1) as usize) * 4) as *const u32)
                                & 0xFFFF_FFFD)
                                == 0x8000_0001)
                        {
                            any_anim_fade = true;
                            break;
                        }
                    }
                    if !any_anim_fade {
                        core::ptr::write_unaligned(out_masks.add(i) as *mut u64, 0u64);
                        _mm256_storeu_ps(out_fades.add(i), v_zero);
                        fast_local += 8;
                        i += 8;
                        continue;
                    }
                }
            }

            let dists = _mm256_sqrt_ps(scaled_d2);
            let mut dist_arr = [0.0f32; 8];
            _mm256_storeu_ps(dist_arr.as_mut_ptr(), dists);

            for lane in 0..8 {
                let idx = i + lane;
                let lod = ptrs[lane];
                let om = out_masks.add(idx);
                let of = out_fades.add(idx);
                let force = *lod.add(0x60);
                if force != 0 {
                    *om = force;
                    *of = 0.0;
                    fast_local += 1;
                    continue;
                }

                let lod_cnt = *(lod.add(0x14) as *const u32);
                let is_culled = ((cull_bits >> lane) & 1) != 0 || max_lod_level >= lod_cnt;
                if is_culled {
                    let has_anim_fade = lod_cnt > 0
                        && lod_cnt < 8
                        && ((*(lod.add(0x38 + ((lod_cnt - 1) as usize) * 4) as *const u32)
                            & 0xFFFF_FFFD)
                            == 0x8000_0001);
                    if !has_anim_fade {
                        *om = 0;
                        *of = 0.0;
                        fast_local += 1;
                        continue;
                    }
                    fallback_local += 1;
                    invoke_calc_lod_mask_cold(lod, dist_arr[lane], max_lod_level, max_lod_mask, fade_speed, om, of);
                    continue;
                }

                let sd = dist_arr[lane];
                let mut lvl = max_lod_level;
                let mut mask = max_lod_mask as u8;
                let mut matched = false;
                while lvl < lod_cnt {
                    let thresh = *(lod.add(0x18 + (lvl as usize) * 4) as *const f32);
                    if sd < thresh {
                        let fade_bits = *(lod.add(0x38 + (lvl as usize) * 4) as *const u32);
                        if fade_bits == 0 {
                            *om = mask;
                            *of = 0.0;
                            fast_local += 1;
                        } else {
                            fallback_local += 1;
                            invoke_calc_lod_mask_cold(lod, sd, max_lod_level, max_lod_mask, fade_speed, om, of);
                        }
                        matched = true;
                        break;
                    }
                    mask = mask.wrapping_shl(1);
                    lvl += 1;
                }
                if !matched {
                    *om = 0;
                    *of = 0.0;
                    fast_local += 1;
                }
            }

            i += 8;
        }

        while i < end {
            let lod = lod_base.add(i * 0x68);
            let dx = *(lod as *const f32) - cam_x;
            let dy = *(lod.add(4) as *const f32) - cam_y;
            let dz = *(lod.add(8) as *const f32) - cam_z;
            let sd2 = ((dx * dx + dy * dy + dz * dz) * scale_sq).max(0.0);
            let sd = sd2.sqrt();
            invoke_calc_lod_mask_cold(lod, sd, max_lod_level, max_lod_mask, fade_speed, out_masks.add(i), out_fades.add(i));
            fallback_local += 1;
            i += 1;
        }

        STAT_U4_LOD_BATCHES.fetch_add(1, Ordering::Relaxed);
        STAT_U4_LOD_AVX2_FAST.fetch_add(fast_local, Ordering::Relaxed);
        if fallback_local > 0 {
            STAT_U4_LOD_FALLBACK.fetch_add(fallback_local, Ordering::Relaxed);
        }
    }
}

// ==================== V2.2-U1: JobQueue::Steal Spin-Before-Sleep (UP!0x14DCB36) ====================

type WaitOnAddressFn = unsafe extern "C" fn(*const u32, *const u32, usize, u32) -> i32;

unsafe extern "C" fn detour_jobqueue_wait_on_address(
    addr: *const u32,
    cmp: *const u32,
    size: usize,
    timeout: u32,
) -> i32 {
    if ENABLE_V22_JOBQUEUE_SPIN.load(Ordering::Relaxed)
        && IN_RAID.load(Ordering::Relaxed)
        && size == 4
        && !addr.is_null()
        && !cmp.is_null()
    {
        let spin_us = V25_SPIN_BUDGET_US.load(Ordering::Relaxed);
        if spin_us > 0 {
            let expected = unsafe { *cmp };
            // Tunable user-mode spin budget before WaitOnAddress kernel sleep (default 0us per V26-P0-1:
            // WPR + F8 v3 proved spin burns ~1.24 cores with zero perceptible FPS gain and 0.02ms ReadyDelay P99).
            let ticks_per_us = QPC_TICKS_PER_US.load(Ordering::Relaxed).max(1);
            let spin_budget = ticks_per_us.saturating_mul(spin_us as i64);
            let start = now_qpc();
            loop {
                for _ in 0..32 {
                    if unsafe { core::ptr::read_volatile(addr) } != expected {
                        let elapsed_us = (now_qpc().saturating_sub(start) / ticks_per_us) as u64;
                        STAT_V26_SPIN_TOTAL_US.fetch_add(elapsed_us, Ordering::Relaxed);
                        STAT_V22_SPIN_WAKES.fetch_add(1, Ordering::Relaxed);
                        return 1;
                    }
                    _mm_pause();
                }
                let elapsed = now_qpc().saturating_sub(start);
                if elapsed >= spin_budget {
                    let elapsed_us = (elapsed / ticks_per_us) as u64;
                    STAT_V26_SPIN_TOTAL_US.fetch_add(elapsed_us, Ordering::Relaxed);
                    break;
                }
            }
            STAT_V22_SPIN_SLEEPS.fetch_add(1, Ordering::Relaxed);
        }
    }

    let wait_addr = FN_WAIT_ON_ADDRESS_THUNK.load(Ordering::Acquire);
    if wait_addr == 0 {
        return 0;
    }
    let orig_wait: WaitOnAddressFn = unsafe { core::mem::transmute(wait_addr) };
    unsafe { orig_wait(addr, cmp, size, timeout) }
}

// ==================== V2.2-U2: UP!0x1470390 Camera.Cull Renderer Flag 32-Wide AVX2 ====================

unsafe fn install_cull_flags_avx2_mid_stub(
    up_base: usize,
    slab: &RelaySlab,
) -> Result<HookGroup, HookError> {
    let target = up_base + RVA_CULL_FLAGS_LOOP;
    let resume_orig = (target + SIG_CULL_FLAGS_LOOP.len()) as u64; // 0x1470397
    let done_lbl = (up_base + RVA_CULL_FLAGS_DONE) as u64;         // 0x14703CF
    let enable_addr = &ENABLE_V22_CULL_FLAGS_AVX2 as *const AtomicBool as u64;
    let helper_addr = cull_renderer_flags_avx2_entry as *const () as u64;

    let mut sb = StubBuilder::new();
    // mov rax, enable_addr; cmp byte ptr [rax], 0; je orig
    sb.emit_mov_rax_u64(enable_addr);
    sb.push(&[0x80, 0x38, 0x00, 0x74, 0x00]);
    let je_orig = sb.pos() - 1;

    // Fast AVX2 path (RSP is verified 16B aligned at UP!0x1470390!)
    sb.push(&[0x48, 0x83, 0xEC, 0x20]); // sub rsp, 0x20 (fresh Win64 shadow space)
    sb.push(&[0x48, 0x89, 0xD9]);       // mov rcx, rbx
    sb.push(&[0x4C, 0x89, 0xF2]);       // mov rdx, r14
    sb.emit_mov_rax_u64(helper_addr);
    sb.push(&[0xFF, 0xD0]);             // call rax
    sb.push(&[0x48, 0x83, 0xC4, 0x20]); // add rsp, 0x20
    sb.push(&[0x4C, 0x89, 0xF7]);       // mov rdi, r14 (exact post-loop rdi == count)
    sb.emit_abs_jmp(done_lbl);

    let orig_lbl = sb.pos();
    sb.patch_rel8(je_orig, orig_lbl);
    // Exact relocated instruction: mov rbp, [rbx+0xC8]
    sb.push(&SIG_CULL_FLAGS_LOOP);
    sb.emit_abs_jmp(resume_orig);

    let mut tx = HookTransaction::new();
    unsafe { tx.install_mid_stub(slab, target, &SIG_CULL_FLAGS_LOOP, sb.as_slice())? };
    Ok(tx.commit())
}

unsafe extern "C" fn cull_renderer_flags_avx2_entry(cull_ctx: *mut u8, count: usize) {
    if cull_ctx.is_null() || count == 0 {
        return;
    }
    unsafe {
        cull_renderer_flags_avx2(cull_ctx, count);
    }
}

#[cold]
#[inline(never)]
unsafe fn invoke_cull_flag_hit_cold(cull_ctx: *mut u8, idx: usize) -> *mut u8 {
    type VtblPrepFn = unsafe extern "C" fn(usize);
    unsafe {
        let entries = *(cull_ctx.add(0x88) as *const *const u8);
        if !entries.is_null() {
            let rdx = *(entries.add(idx * 0x18) as *const usize);
            if rdx >= 0x10050 {
                let obj = rdx.wrapping_sub(0x50);
                let vtbl = *(obj as *const *const usize);
                let prep: VtblPrepFn = core::mem::transmute(*vtbl.add(0xE8 / 8));
                prep(obj);
            }
        }
        let flags = *(cull_ctx.add(0xC8) as *const *mut u8);
        if !flags.is_null() {
            *flags.add(idx) |= 4;
        }
        flags
    }
}

#[target_feature(enable = "avx2")]
unsafe fn cull_renderer_flags_avx2(cull_ctx: *mut u8, count: usize) {
    unsafe {
        let mut flags = *(cull_ctx.add(0xC8) as *const *mut u8);
        if flags.is_null() {
            return;
        }

        let ones = _mm256_set1_epi8(1);
        let mut i = 0usize;

        while i + 32 <= count {
            let chunk = _mm256_loadu_si256(flags.add(i) as *const __m256i);
            let cmp = _mm256_cmpeq_epi8(chunk, ones);
            let mut mask = _mm256_movemask_epi8(cmp) as u32;
            while mask != 0 {
                let bit = mask.trailing_zeros() as usize;
                flags = invoke_cull_flag_hit_cold(cull_ctx, i + bit);
                if flags.is_null() {
                    return;
                }
                mask &= mask - 1;
            }
            i += 32;
        }

        while i < count {
            if *flags.add(i) == 1 {
                flags = invoke_cull_flag_hit_cold(cull_ctx, i);
                if flags.is_null() {
                    return;
                }
            }
            i += 1;
        }

        STAT_V22_CULL_BATCHES.fetch_add(1, Ordering::Relaxed);
        STAT_V22_CULL_AVX2_SCANNED.fetch_add(count as u64, Ordering::Relaxed);
    }
}

// ==================== V2.5-LightCull (Bit 35): UP!0x1479670 LightManager::CullLights ====================
// Streets has 6,814 lights (13,628 scanned per frame when PiP OpticCamera renders!).
// Vanilla calls UP!0x1460200 -> 0x10DDB50 -> 0x144FCF0 and UP!0x1460560 on ALL lights BEFORE checking
// intensity < 0.001f or cullingMask == 0, with zero prefetching across 2 random heap chases!
// Our mid-stub at UP!0x1479670 (RSP verified 16B aligned!) is 100% STATELESS, THREAD-SAFE & RE-ENTRANT:
//   1) Rejects dead/wrong-layer lights on Cache Line 0 (+0x30 cullingMask, +0x38 lightType, +0x3C intensity)
//      BEFORE ever touching Cache Line 1 (+0x40 range, +0x4C spotAngle, +0x7C bakeType) or Cache Line 2 (+0x84 isBaked);
//   2) Inlines UP!0x1460200 -> 0x10DDB50 -> 0x144FCF0 and UP!0x1460560 with bit-exact semantics;
//   3) Uses 2-stage _mm_prefetch (8 slots ahead Light*+0x40, 4 slots ahead LightData*+0x00);
//   4) ZERO cross-camera cache & ZERO mutable global state: 100% immune to WeaponPreview ABA light swaps,
//      same-frame intensity ramps, armor-plate/magazine inspect blackouts, and OpticCamera render-order issues.

#[repr(C)]
struct LightCullHit {
    slot_rbx: usize,
    light_rdi: usize,
    data_r13: usize,
    light_type_r15: u64,
}

fn build_light_cull_stub(up_base: usize) -> StubBuilder {
    let target = up_base + RVA_LIGHT_CULL_LOOP;
    let resume_orig = (target + SIG_LIGHT_CULL_LOOP.len()) as u64; // 0x147967B
    let emit_lbl = (up_base + RVA_LIGHT_CULL_EMIT) as u64;         // 0x14796F6
    let epilogue_lbl = (up_base + RVA_LIGHT_CULL_EPILOGUE) as u64; // 0x1479BA0
    let enable_addr = &ENABLE_V25_LIGHT_CULL_OPT as *const AtomicBool as u64;
    let helper_addr = light_cull_find_next as *const () as u64;

    let mut sb = StubBuilder::new();
    // mov rax, enable_addr; cmp byte ptr [rax], 0; je orig
    sb.emit_mov_rax_u64(enable_addr);
    sb.push(&[0x80, 0x38, 0x00, 0x74, 0x00]);
    let je_orig = sb.pos() - 1;

    // Allocate 0x40B stack frame (RSP stays 16B aligned: [rsp+0..1F] shadow, [rsp+20..3F] LightCullHit)
    sb.push(&[0x48, 0x83, 0xEC, 0x40]);             // sub rsp, 0x40
    sb.push(&[0x48, 0x89, 0xD9]);                   // mov rcx, rbx (cur_slot)
    sb.push(&[0x4C, 0x89, 0xE2]);                   // mov rdx, r12 (end_slot)
    sb.push(&[0x4C, 0x8B, 0x85, 0xA8, 0x00, 0x00, 0x00]); // mov r8, [rbp+0xA8] (cull_params)
    sb.push(&[0x4C, 0x8D, 0x4C, 0x24, 0x20]);       // lea r9, [rsp+0x20] (&mut LightCullHit)
    sb.emit_mov_rax_u64(helper_addr);
    sb.push(&[0xFF, 0xD0]);                         // call rax
    sb.push(&[0x84, 0xC0]);                         // test al, al
    sb.push(&[0x74, 0x00]);                         // je done
    let je_done = sb.pos() - 1;

    // Hit found -> populate rbx, rdi, r13, r15, restore rsp, jump directly to UP!0x14796F6 (emit)
    sb.push(&[0x48, 0x8B, 0x5C, 0x24, 0x20]);       // mov rbx, [rsp+0x20]
    sb.push(&[0x48, 0x8B, 0x7C, 0x24, 0x28]);       // mov rdi, [rsp+0x28]
    sb.push(&[0x4C, 0x8B, 0x6C, 0x24, 0x30]);       // mov r13, [rsp+0x30]
    sb.push(&[0x4C, 0x8B, 0x7C, 0x24, 0x38]);       // mov r15, [rsp+0x38]
    sb.push(&[0x48, 0x83, 0xC4, 0x40]);             // add rsp, 0x40
    sb.emit_abs_jmp(emit_lbl);

    let done_pos = sb.pos();
    sb.patch_rel8(je_done, done_pos);
    sb.push(&[0x48, 0x83, 0xC4, 0x40]);             // add rsp, 0x40
    sb.emit_abs_jmp(epilogue_lbl);

    let orig_pos = sb.pos();
    sb.patch_rel8(je_orig, orig_pos);
    sb.push(&SIG_LIGHT_CULL_LOOP);
    sb.emit_abs_jmp(resume_orig);
    sb
}

unsafe fn install_light_cull_mid_stub(
    up_base: usize,
    slab: &RelaySlab,
) -> Result<HookGroup, HookError> {
    let target = up_base + RVA_LIGHT_CULL_LOOP;
    let sb = build_light_cull_stub(up_base);
    let mut tx = HookTransaction::new();
    unsafe { tx.install_mid_stub(slab, target, &SIG_LIGHT_CULL_LOOP, sb.as_slice())? };
    Ok(tx.commit())
}

type GetRenderLayerMaskFn = unsafe extern "C" fn(usize) -> u64;

#[inline(always)]
unsafe fn should_skip_light_data(data: *const u8, culling_mask: u32, ltype_out: &mut u32) -> bool {
    const MIN_INTENSITY: f32 = 0.0010000000474974513; // exact UP!0x1A9EE0C
    const MIN_POINT_RANGE: f32 = 9.99999993922529e-09; // exact UP!0x1ADFDE0

    unsafe {
        // ---- Cache Line 0 (+0x30..+0x3F): reject ~95% of dead / wrong-layer lights in 1 cache line! ----
        // Check 1: intensity < 0.001f (matches vanilla `comiss xmm12, [r13+0x3C]; ja skip` bit-for-bit, incl. NaN)
        if *(data.add(0x3C) as *const f32) < MIN_INTENSITY {
            return true;
        }
        // Check 2: cullingMask (+0x30) & camera culling_mask == 0
        if (*(data.add(0x30) as *const u32) & culling_mask) == 0 {
            return true;
        }
        // Check 3: Disc light (type 4) -> UP!0x1460200 returns 2 (skipped)
        let ltype = *(data.add(0x38) as *const u32);
        if ltype == 4 {
            return true;
        }
        *ltype_out = ltype;

        // ---- Cache Line 1 (+0x40..+0x7F): range/angle + bakeType ----
        // Check 4: Inlined UP!0x1460560 (valid range & spot angle)
        if ltype == 0 || ltype == 5 || ltype == 6 {
            if *(data.add(0x40) as *const f32) < MIN_INTENSITY
                || *(data.add(0x4C) as *const f32) < MIN_INTENSITY
            {
                return true;
            }
        } else if ltype == 2 {
            if *(data.add(0x40) as *const f32) < MIN_POINT_RANGE {
                return true;
            }
        }

        // Check 5: Inlined UP!0x1460200 -> UP!0x10DDB50 -> UP!0x144FCF0
        // Returns 2 (skip) iff lightmapBakeType (+0x7C) == 2 && isBaked (+0x84) != 0.
        // Checking +0x7C (Line 1) BEFORE +0x84 (Line 2) avoids touching Cache Line 2 for all realtime/mixed lights!
        if *(data.add(0x7C) as *const u32) == 2 && *data.add(0x84) != 0 {
            return true;
        }
        false
    }
}

unsafe extern "C" fn light_cull_find_next(
    cur_rbx: usize,
    end_r12: usize,
    cull_params: *const u8,
    out: *mut LightCullHit,
) -> u8 {
    if cur_rbx >= end_r12 || cull_params.is_null() || out.is_null() {
        return 0;
    }

    unsafe {
        let culling_mask = *(cull_params.add(0x240) as *const u32);
        let cam_ctx = *(cull_params.add(0xA40) as *const usize);
        let cam_layer_mask = if cam_ctx >= 0x10000 {
            *((cam_ctx + 0xC8) as *const u64)
        } else {
            u64::MAX
        };
        let layer_fn_addr = FN_LIGHT_RENDER_LAYER_MASK.load(Ordering::Acquire);
        if layer_fn_addr == 0 {
            return 0;
        }
        let get_layer_mask: GetRenderLayerMaskFn = core::mem::transmute(layer_fn_addr);

        let mut slot = cur_rbx;
        while slot < end_r12 {
            // 2-stage pipeline prefetch:
            //   +8 slots ahead -> Light*+0x40 (covers +0x48 layer_obj & +0x68 LightData* in 1 line)
            //   +4 slots ahead -> LightData*+0x00 (covers +0x30 cullingMask, +0x38 ltype, +0x3C intensity in 1 line)
            let pf8 = slot + 0x80;
            if pf8 < end_r12 && *(pf8 as *const u32) < 0xFFFF_FFFE {
                let pf_light = *((pf8 + 8) as *const usize);
                if pf_light >= 0x10000 {
                    _mm_prefetch((pf_light + 0x40) as *const i8, _MM_HINT_T0);
                }
            }
            let pf4 = slot + 0x40;
            if pf4 < end_r12 && *(pf4 as *const u32) < 0xFFFF_FFFE {
                let pf_light = *((pf4 + 8) as *const usize);
                if pf_light >= 0x10000 {
                    let pf_data = *((pf_light + 0x68) as *const usize);
                    if pf_data >= 0x10000 {
                        _mm_prefetch(pf_data as *const i8, _MM_HINT_T0);
                    }
                }
            }

            if *(slot as *const u32) >= 0xFFFF_FFFE {
                slot += 0x10;
                continue;
            }

            let light = *((slot + 8) as *const usize);
            if light < 0x10000 {
                slot += 0x10;
                continue;
            }
            let data = *((light + 0x68) as *const *const u8);
            if data.is_null() {
                slot += 0x10;
                continue;
            }

            let mut ltype = 0u32;
            if should_skip_light_data(data, culling_mask, &mut ltype) {
                slot += 0x10;
                continue;
            }

            let layer_obj = *((light + 0x48) as *const usize);
            if (get_layer_mask(layer_obj) & cam_layer_mask) == 0 {
                slot += 0x10;
                continue;
            }

            *out = LightCullHit {
                slot_rbx: slot,
                light_rdi: light,
                data_r13: data as usize,
                light_type_r15: ltype as u64,
            };
            return 1;
        }

        // Exactly 1 atomic increment per finished CullLights pass (zero cursor globals, 100% thread-safe!)
        STAT_V25_LIGHT_FAST_PASSES.fetch_add(1, Ordering::Relaxed);
        0
    }
}

// ==================== V2.5-OpticLOD (Bit 36): UP!0x144CAA0 Camera::Cull + UP!0x12E9490 CalculateLODs ====================
// Disassembly of UP!0x144CC0D -> UP!0x1452EF0 -> UP!0x1453426 -> UP!0x12E8AC0 proved two critical Unity 6 facts:
//   1) LODGroupManager::CalculateLODsForCamera keys its `out_masks`/`out_fades` buffer by SceneHandle (0 for main scene),
//      NOT per-camera — so MainCamera, OpticCamera, and WeaponPreview all SHARE and OVERWRITE the same buffer!
//      Simply returning 0 on cache hit would leave MainCamera's 1x LOD masks in OpticCamera's buffer!
//   2) A second caller (UP!0x1293488 -> 0x12E98A0 -> 0x12E9490) passes a freshly allocated temp buffer.
//
// Bulletproof design:
//   - Exact native Camera* RAII TLS guard around UP!0x144CAA0 (`Camera::Cull`): zero C# onPreCull/onPostRender
//     role-stack leaks, 100% nesting-safe, 100% thread-safe, 0 P/Invoke calls/frame steady-state!
//   - Private `OpticLodSnapshot` (`Vec<u8>` + `Vec<f32>`, allocated once per raid): on OpticCamera cache hit
//     (same camera ptr, same lod_count/bias/max_lod, |dfov|<0.05 deg, move<0.5m, age<50ms, no active cross-fade),
//     `memcpy` restores OpticCamera's exact masks/fades into `out_masks`/`out_fades` in ~10us instead of running
//     CalculateLODs across 42,000 LODGroups + waking 8 Job Workers!
//   - MainCamera, WeaponPreview, hideout, reflection probes, and active LOD cross-fades (ret != 0) ALWAYS run 100% vanilla.

#[repr(C)]
#[derive(Clone, Copy)]
struct LodParameters {
    is_ortho: u32,
    pos_x: f32,
    pos_y: f32,
    pos_z: f32,
    fov: f32,
    ortho_size: f32,
}

const MAX_OPTIC_LOD_COUNT: usize = 262_144;
const CAM_KIND_OTHER: u8 = 0;
const CAM_KIND_OPTIC: u8 = 1;
const CAM_KIND_MAIN: u8 = 2;

struct CameraLodSnapshot {
    valid: bool,
    epoch: u64,
    cam_ptr: usize,
    lod_mgr_ptr: usize,
    lod_count: usize,
    lod_bias_bits: u32,
    max_lod: u32,
    pos_x: f32,
    pos_y: f32,
    pos_z: f32,
    fov: f32,
    last_qpc: i64,
    masks: Vec<u8>,
    fades: Vec<f32>,
}

impl CameraLodSnapshot {
    const fn empty() -> Self {
        Self {
            valid: false,
            epoch: 0,
            cam_ptr: 0,
            lod_mgr_ptr: 0,
            lod_count: 0,
            lod_bias_bits: 0,
            max_lod: 0,
            pos_x: 0.0,
            pos_y: 0.0,
            pos_z: 0.0,
            fov: 0.0,
            last_qpc: 0,
            masks: Vec::new(),
            fades: Vec::new(),
        }
    }

    fn invalidate(&mut self) {
        self.valid = false;
        self.cam_ptr = 0;
        self.lod_mgr_ptr = 0;
        self.lod_count = 0;
    }
}

struct LodSnapshots {
    optic: CameraLodSnapshot,
    main: CameraLodSnapshot,
}

impl LodSnapshots {
    const fn empty() -> Self {
        Self {
            optic: CameraLodSnapshot::empty(),
            main: CameraLodSnapshot::empty(),
        }
    }
}

static LOD_SNAPSHOTS: MainThreadCell<LodSnapshots> = MainThreadCell::new(LodSnapshots::empty());

thread_local! {
    static TLS_CULLING_CAM_KIND: Cell<u8> = const { Cell::new(CAM_KIND_OTHER) };
}

unsafe fn reset_optic_lod_cache() {
    unsafe {
        LOD_SNAPSHOTS.with_mut(|snaps| {
            snaps.optic.invalidate();
            snaps.optic.masks.clear();
            snaps.optic.fades.clear();
        });
    }
}

unsafe fn reset_main_lod_cache() {
    unsafe {
        LOD_SNAPSHOTS.with_mut(|snaps| {
            snaps.main.invalidate();
            snaps.main.masks.clear();
            snaps.main.fades.clear();
        });
    }
}

type CameraCullFn = unsafe extern "C" fn(*mut u8, *mut u8, *mut u8, u8);

unsafe extern "C" fn detour_camera_cull(
    cam: *mut u8,
    params: *mut u8,
    results: *mut u8,
    fire_pre_cull: u8,
) {
    let tramp = TRAMP_CAMERA_CULL.load(Ordering::Acquire);
    if tramp == 0 {
        return;
    }
    let orig: CameraCullFn = unsafe { core::mem::transmute(tramp) };
    let cam_ptr = cam as usize;
    let kind = if IN_RAID.load(Ordering::Relaxed) && cam_ptr >= 0x10000 {
        let optic_ptr = OPTIC_NATIVE_CAM_PTR.load(Ordering::Relaxed);
        if optic_ptr != 0 && cam_ptr == optic_ptr && OPTIC_ACTIVE_NOW.load(Ordering::Relaxed) {
            CAM_KIND_OPTIC
        } else {
            let main_ptr = MAIN_NATIVE_CAM_PTR.load(Ordering::Relaxed);
            if main_ptr != 0 && cam_ptr == main_ptr {
                CAM_KIND_MAIN
            } else {
                CAM_KIND_OTHER
            }
        }
    } else {
        CAM_KIND_OTHER
    };

    // Always push/restore on stack so nested Camera.Render() (e.g. WeaponPreview, shadow/sub-camera,
    // or reflection probe inside MainCamera/OpticCamera) temporarily sets CAM_KIND_OTHER and restores outer state.
    let prev = TLS_CULLING_CAM_KIND.replace(kind);
    unsafe { orig(cam, params, results, fire_pre_cull) };
    TLS_CULLING_CAM_KIND.set(prev);
}

type CalcLodsEntryFn = unsafe extern "C" fn(*mut u8, *const LodParameters, f32, *mut u8, *mut f32) -> u8;

#[inline(always)]
unsafe fn try_restore_lod_snapshot(
    snap: &CameraLodSnapshot,
    lod_mgr: *const u8,
    p: &LodParameters,
    out_masks: *mut u8,
    out_fades: *mut f32,
    cam_ptr: usize,
    epoch: u64,
    now: i64,
    max_dist_sq: f32,
    max_age_ms: i64,
) -> bool {
    if p.is_ortho != 0
        || lod_mgr.is_null()
        || out_masks.is_null()
        || out_fades.is_null()
        || !p.pos_x.is_finite()
        || !p.pos_y.is_finite()
        || !p.pos_z.is_finite()
        || !p.fov.is_finite()
    {
        return false;
    }

    unsafe {
        let lod_count = *(lod_mgr.add(0x18) as *const usize);
        if lod_count <= 1 || lod_count > MAX_OPTIC_LOD_COUNT {
            return false;
        }
        let lod_bias_bits = *(lod_mgr.add(0x28) as *const u32);
        let max_lod = *(lod_mgr.add(0x2C) as *const u32);

        if !snap.valid
            || snap.epoch != epoch
            || snap.cam_ptr != cam_ptr
            || snap.lod_mgr_ptr != (lod_mgr as usize)
            || snap.lod_count != lod_count
            || snap.lod_bias_bits != lod_bias_bits
            || snap.max_lod != max_lod
            || snap.masks.len() != lod_count
            || snap.fades.len() != lod_count
        {
            return false;
        }

        let dx = p.pos_x - snap.pos_x;
        let dy = p.pos_y - snap.pos_y;
        let dz = p.pos_z - snap.pos_z;
        let dist_sq = dx * dx + dy * dy + dz * dz;
        let dfov = (p.fov - snap.fov).abs();
        let age = now.saturating_sub(snap.last_qpc);

        if !(dfov < 0.05) || !(dist_sq < max_dist_sq) || age >= max_age_ms * qpc_ticks_per_ms() {
            return false;
        }

        core::ptr::copy_nonoverlapping(snap.masks.as_ptr(), out_masks, lod_count);
        core::ptr::copy_nonoverlapping(snap.fades.as_ptr(), out_fades, lod_count);
        true
    }
}

#[inline(always)]
unsafe fn capture_lod_snapshot(
    snap: &mut CameraLodSnapshot,
    lod_mgr: *const u8,
    p: &LodParameters,
    out_masks: *const u8,
    out_fades: *const f32,
    cam_ptr: usize,
    epoch: u64,
    now: i64,
    orig_ret: u8,
) {
    unsafe {
        // If any LODGroup is actively cross-fading (orig_ret != 0), never freeze fades; invalidate snapshot.
        if orig_ret != 0
            || p.is_ortho != 0
            || lod_mgr.is_null()
            || out_masks.is_null()
            || out_fades.is_null()
            || !p.pos_x.is_finite()
            || !p.pos_y.is_finite()
            || !p.pos_z.is_finite()
            || !p.fov.is_finite()
        {
            snap.valid = false;
            return;
        }

        let lod_count = *(lod_mgr.add(0x18) as *const usize);
        if lod_count <= 1 || lod_count > MAX_OPTIC_LOD_COUNT {
            snap.valid = false;
            return;
        }

        let lod_bias_bits = *(lod_mgr.add(0x28) as *const u32);
        let max_lod = *(lod_mgr.add(0x2C) as *const u32);

        if snap.masks.len() != lod_count {
            snap.masks.resize(lod_count, 0);
        }
        if snap.fades.len() != lod_count {
            snap.fades.resize(lod_count, 0.0);
        }
        core::ptr::copy_nonoverlapping(out_masks, snap.masks.as_mut_ptr(), lod_count);
        core::ptr::copy_nonoverlapping(out_fades, snap.fades.as_mut_ptr(), lod_count);

        snap.valid = true;
        snap.epoch = epoch;
        snap.cam_ptr = cam_ptr;
        snap.lod_mgr_ptr = lod_mgr as usize;
        snap.lod_count = lod_count;
        snap.lod_bias_bits = lod_bias_bits;
        snap.max_lod = max_lod;
        snap.pos_x = p.pos_x;
        snap.pos_y = p.pos_y;
        snap.pos_z = p.pos_z;
        snap.fov = p.fov;
        snap.last_qpc = now;
    }
}

unsafe extern "C" fn detour_calc_lods_entry(
    lod_mgr: *mut u8,
    params: *const LodParameters,
    fade_dt: f32,
    out_masks: *mut u8,
    out_fades: *mut f32,
) -> u8 {
    let tramp = TRAMP_CALC_LODS_ENTRY.load(Ordering::Acquire);
    if tramp == 0 {
        return 0;
    }
    let orig: CalcLodsEntryFn = unsafe { core::mem::transmute(tramp) };
    if !IN_RAID.load(Ordering::Relaxed) || params.is_null() || out_masks.is_null() || out_fades.is_null() {
        return unsafe { orig(lod_mgr, params, fade_dt, out_masks, out_fades) };
    }

    match TLS_CULLING_CAM_KIND.get() {
        CAM_KIND_OPTIC if ENABLE_V25_OPTIC_LOD_CACHE.load(Ordering::Relaxed) && OPTIC_ACTIVE_NOW.load(Ordering::Relaxed) => {
            let optic_ptr = OPTIC_NATIVE_CAM_PTR.load(Ordering::Acquire);
            if optic_ptr == 0 {
                return unsafe { orig(lod_mgr, params, fade_dt, out_masks, out_fades) };
            }
            unsafe {
                let p = *params;
                let now = now_qpc();
                let epoch = OPTIC_LOD_EPOCH.load(Ordering::Acquire);
                let hit = LOD_SNAPSHOTS.with_ref(|snaps| {
                    try_restore_lod_snapshot(
                        &snaps.optic, lod_mgr, &p, out_masks, out_fades, optic_ptr, epoch, now, 0.25, 50,
                    )
                });
                if hit {
                    STAT_V25_OPTIC_LOD_SKIPPED.fetch_add(1, Ordering::Relaxed);
                    return 0;
                }
                // Borrow released before orig() so any nested camera call cannot alias LOD_SNAPSHOTS
                let ret = orig(lod_mgr, params, fade_dt, out_masks, out_fades);
                LOD_SNAPSHOTS.with_mut(|snaps| {
                    capture_lod_snapshot(&mut snaps.optic, lod_mgr, &p, out_masks, out_fades, optic_ptr, epoch, now, ret);
                });
                ret
            }
        }
        CAM_KIND_MAIN if ENABLE_V31_MAIN_LOD_CACHE.load(Ordering::Relaxed) => {
            let main_ptr = MAIN_NATIVE_CAM_PTR.load(Ordering::Acquire);
            if main_ptr == 0 {
                return unsafe { orig(lod_mgr, params, fade_dt, out_masks, out_fades) };
            }
            unsafe {
                let p = *params;
                let now = now_qpc();
                let epoch = MAIN_LOD_EPOCH.load(Ordering::Acquire);
                let max_dist_sq = f32::from_bits(V31_MAIN_LOD_MOVE_SQ_BITS.load(Ordering::Relaxed));
                let max_age_ms = V31_MAIN_LOD_MAX_AGE_MS.load(Ordering::Relaxed) as i64;
                let hit = LOD_SNAPSHOTS.with_ref(|snaps| {
                    try_restore_lod_snapshot(
                        &snaps.main,
                        lod_mgr,
                        &p,
                        out_masks,
                        out_fades,
                        main_ptr,
                        epoch,
                        now,
                        max_dist_sq,
                        max_age_ms,
                    )
                });
                if hit {
                    STAT_V31_MAIN_LOD_SKIPPED.fetch_add(1, Ordering::Relaxed);
                    return 0;
                }
                let ret = orig(lod_mgr, params, fade_dt, out_masks, out_fades);
                if ret != 0 {
                    STAT_V31_MAIN_LOD_MISS_FADE.fetch_add(1, Ordering::Relaxed);
                } else {
                    STAT_V31_MAIN_LOD_MISS_MOVE.fetch_add(1, Ordering::Relaxed);
                }
                LOD_SNAPSHOTS.with_mut(|snaps| {
                    capture_lod_snapshot(&mut snaps.main, lod_mgr, &p, out_masks, out_fades, main_ptr, epoch, now, ret);
                });
                ret
            }
        }
        _ => unsafe { orig(lod_mgr, params, fade_dt, out_masks, out_fades) },
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    extern "C" fn dummy_calc_mask(
        _lod: *const u8,
        _sd: f32,
        _max_lvl: u32,
        _max_mask: u32,
        _fade_spd: f32,
        om: *mut u8,
        of: *mut f32,
        _scratch: *mut u32,
    ) {
        unsafe {
            *om = 0xAA;
            *of = 0.5;
        }
    }

    #[test]
    fn test_avx2_lod_kernel_correctness() {
        if !(is_x86_feature_detected!("avx2") && is_x86_feature_detected!("fma")) {
            return;
        }
        const N: usize = 27;
        let mut lods = vec![0u8; N * 0x68];
        let mut out_masks = vec![0xFFu8; N];
        let mut out_fades = vec![99.0f32; N];
        let mut job_data = vec![0u8; 0xF0];

        unsafe {
            *(job_data.as_mut_ptr() as *mut i32) = 0;
            *(job_data.as_mut_ptr().add(4) as *mut i32) = N as i32;
            *(job_data.as_mut_ptr().add(0xC0) as *mut *const u8) = lods.as_ptr();
            *(job_data.as_mut_ptr().add(0xC8) as *mut *mut u8) = out_masks.as_mut_ptr();
            *(job_data.as_mut_ptr().add(0xD0) as *mut *mut f32) = out_fades.as_mut_ptr();
            *(job_data.as_mut_ptr().add(0xD8) as *mut f32) = 0.0;
            *(job_data.as_mut_ptr().add(0xDC) as *mut f32) = 0.0;
            *(job_data.as_mut_ptr().add(0xE0) as *mut f32) = 0.0;
            *(job_data.as_mut_ptr().add(0xE4) as *mut f32) = 1.0;
            *(job_data.as_mut_ptr().add(0xE8) as *mut f32) = 1.0;
            *job_data.as_mut_ptr().add(0xEC) = 0;
            *job_data.as_mut_ptr().add(0xED) = 1;

            for i in 0..N {
                let p = lods.as_mut_ptr().add(i * 0x68);
                *(p as *mut f32) = (i as f32) * 10.0;
                *(p.add(0x10) as *mut f32) = 50.0;
                *(p.add(0x14) as *mut u32) = 3;
                *(p.add(0x18) as *mut f32) = 15.0;
                *(p.add(0x1C) as *mut f32) = 35.0;
                *(p.add(0x20) as *mut f32) = 50.0;
            }
            *lods.as_mut_ptr().add(7 * 0x68 + 0x60) = 0x04;
            *(lods.as_mut_ptr().add(2 * 0x68 + 0x38 + 4) as *mut u32) = 0x3F00_0000;

            FN_CALC_LOD_MASK.store(dummy_calc_mask as *const () as usize, Ordering::Release);
            calc_lods_job_avx2(job_data.as_mut_ptr(), 0);
        }

        assert_eq!(out_masks[0], 0x01);
        assert_eq!(out_masks[1], 0x01);
        assert_eq!(out_masks[2], 0xAA);
        assert_eq!(out_fades[2], 0.5);
        assert_eq!(out_masks[3], 0x02);
        assert_eq!(out_masks[4], 0x04);
        assert_eq!(out_masks[5], 0x00);
        assert_eq!(out_masks[6], 0x00);
        assert_eq!(out_masks[7], 0x04);
        for k in 8..24 {
            assert_eq!(out_masks[k], 0x00);
            assert_eq!(out_fades[k], 0.0);
        }
        assert_eq!(out_masks[24], 0xAA);
        assert_eq!(out_masks[26], 0xAA);
    }

    static TEST_CULL_CALLS: AtomicU64 = AtomicU64::new(0);
    static TEST_CULL_XOR_SUM: AtomicU64 = AtomicU64::new(0);

    extern "C" fn dummy_cull_prep(obj: usize) {
        TEST_CULL_CALLS.fetch_add(1, Ordering::SeqCst);
        TEST_CULL_XOR_SUM.fetch_xor(obj as u64, Ordering::SeqCst);
    }

    #[test]
    fn test_avx2_cull_flags_kernel_correctness() {
        if !is_x86_feature_detected!("avx2") {
            return;
        }
        const N: usize = 1027;
        let mut flags = vec![0u8; N];
        let mut entries = vec![0u8; N * 0x18];
        let mut ctx = vec![0u8; 0x100];

        // Fake vtable with dummy_cull_prep at +0xE8 (index 29)
        let mut vtbl = [0usize; 32];
        vtbl[0xE8 / 8] = dummy_cull_prep as *const () as usize;

        // Fake objects (size 0x60 so +0x50 offset is valid!)
        let hit_indices = [0usize, 1, 31, 32, 33, 511, 1023, 1024, 1026];
        let mut objs = vec![[0usize; 12]; hit_indices.len()];
        let mut expected_xor = 0u64;

        for (k, &idx) in hit_indices.iter().enumerate() {
            objs[k][0] = vtbl.as_ptr() as usize;
            let obj_addr = objs[k].as_ptr() as usize;
            let rdx_val = obj_addr + 0x50;
            expected_xor ^= obj_addr as u64;
            flags[idx] = 1;
            unsafe {
                *(entries.as_mut_ptr().add(idx * 0x18) as *mut usize) = rdx_val;
            }
        }
        // Non-1 flags must NOT trigger callbacks and must remain untouched
        flags[2] = 0;
        flags[3] = 2;
        flags[4] = 5;
        flags[100] = 0xFF;

        unsafe {
            *(ctx.as_mut_ptr().add(0x88) as *mut *mut u8) = entries.as_mut_ptr();
            *(ctx.as_mut_ptr().add(0xC8) as *mut *mut u8) = flags.as_mut_ptr();
            TEST_CULL_CALLS.store(0, Ordering::SeqCst);
            TEST_CULL_XOR_SUM.store(0, Ordering::SeqCst);
            cull_renderer_flags_avx2(ctx.as_mut_ptr(), N);
        }

        assert_eq!(TEST_CULL_CALLS.load(Ordering::SeqCst), hit_indices.len() as u64);
        assert_eq!(TEST_CULL_XOR_SUM.load(Ordering::SeqCst), expected_xor);
        for &idx in &hit_indices {
            assert_eq!(flags[idx], 5, "idx {} should become 1|4=5", idx);
        }
        assert_eq!(flags[2], 0);
        assert_eq!(flags[3], 2);
        assert_eq!(flags[4], 5);
        assert_eq!(flags[100], 0xFF);
    }

    extern "C" fn dummy_render_layer_mask(obj: usize) -> u64 {
        if obj == 0x20000 { 0x01 } else { 0x00 }
    }

    #[test]
    fn test_light_cull_stateless_filter_and_aba_safety() {
        const N: usize = 64;
        // Build 64 slots (16B each): [key_u32, pad_u32, Light* u64]
        let mut slots = vec![0u8; N * 16];
        let mut lights = vec![[0usize; 16]; N]; // +0x48 = index 9 (layer_obj), +0x68 = index 13 (LightData*)
        let mut datas = vec![[0u8; 0x90]; N];

        for i in 0..N {
            let s = unsafe { slots.as_mut_ptr().add(i * 16) };
            if i % 3 == 0 {
                unsafe { *(s as *mut u32) = 0xFFFF_FFFE };
                continue;
            }
            unsafe {
                *(s as *mut u32) = i as u32;
                *(s.add(8) as *mut usize) = lights[i].as_ptr() as usize;
            }
            lights[i][0x48 / 8] = 0x20000;
            lights[i][0x68 / 8] = datas[i].as_ptr() as usize;
            let d = datas[i].as_mut_ptr();
            unsafe {
                *(d.add(0x30) as *mut u32) = 0xFFFF_FFFF; // cullingMask
                *(d.add(0x38) as *mut u32) = 2;           // Point light
                *(d.add(0x3C) as *mut f32) = 0.0;         // intensity = 0 (disabled by default!)
                *(d.add(0x40) as *mut f32) = 10.0;        // range
                *(d.add(0x7C) as *mut u32) = 4;           // realtime
                *d.add(0x84) = 0;                         // isBaked = false
            }
        }

        unsafe {
            // idx 5: active, mask 1
            *(datas[5].as_mut_ptr().add(0x30) as *mut u32) = 1;
            *(datas[5].as_mut_ptr().add(0x3C) as *mut f32) = 1.5;
            // idx 11: baked -> SKIP
            *(datas[11].as_mut_ptr().add(0x3C) as *mut f32) = 2.0;
            *datas[11].as_mut_ptr().add(0x84) = 1;
            *(datas[11].as_mut_ptr().add(0x7C) as *mut u32) = 2;
            // idx 17: active, mask 2
            *(datas[17].as_mut_ptr().add(0x30) as *mut u32) = 2;
            *(datas[17].as_mut_ptr().add(0x3C) as *mut f32) = 3.0;
            // idx 23: disc light (type 4) -> SKIP
            *(datas[23].as_mut_ptr().add(0x38) as *mut u32) = 4;
            *(datas[23].as_mut_ptr().add(0x3C) as *mut f32) = 5.0;
            // idx 41: active, mask 3
            *(datas[41].as_mut_ptr().add(0x30) as *mut u32) = 3;
            *(datas[41].as_mut_ptr().add(0x3C) as *mut f32) = 1.0;

            let mut cam_ctx = [0u64; 32];
            cam_ctx[0xC8 / 8] = 0x01;
            let mut cull_params = vec![0u8; 0xB00];
            *(cull_params.as_mut_ptr().add(0x240) as *mut u32) = 1;
            *(cull_params.as_mut_ptr().add(0xA40) as *mut usize) = cam_ctx.as_ptr() as usize;

            FN_LIGHT_RENDER_LAYER_MASK.store(dummy_render_layer_mask as *const () as usize, Ordering::Release);
            STAT_V25_LIGHT_FAST_PASSES.store(0, Ordering::SeqCst);

            let base = slots.as_ptr() as usize;
            let end = base + N * 16;

            // Pass 1 (mask=1): yields idx 5 and idx 41
            let mut cur = base;
            let mut hit = LightCullHit { slot_rbx: 0, light_rdi: 0, data_r13: 0, light_type_r15: 0 };
            let mut found1 = Vec::new();
            while light_cull_find_next(cur, end, cull_params.as_ptr(), &mut hit) != 0 {
                found1.push((hit.slot_rbx - base) / 16);
                cur = hit.slot_rbx + 16;
            }
            assert_eq!(found1, vec![5, 41]);
            assert_eq!(STAT_V25_LIGHT_FAST_PASSES.load(Ordering::SeqCst), 1);

            // Pass 2 (same frame, mask=2): yields idx 17 and idx 41
            *(cull_params.as_mut_ptr().add(0x240) as *mut u32) = 2;
            cur = base;
            let mut found2 = Vec::new();
            while light_cull_find_next(cur, end, cull_params.as_ptr(), &mut hit) != 0 {
                found2.push((hit.slot_rbx - base) / 16);
                cur = hit.slot_rbx + 16;
            }
            assert_eq!(found2, vec![17, 41]);
            assert_eq!(STAT_V25_LIGHT_FAST_PASSES.load(Ordering::SeqCst), 2);

            // Regression: Dual armor / plate / magazine WeaponPreview ABA swap & intensity ramp in same frame
            // (idx 5 turned off, idx 7 & 19 enabled — total active count unchanged / ABA!) MUST see exact live lights!
            *(datas[5].as_mut_ptr().add(0x3C) as *mut f32) = 0.0;
            *(datas[7].as_mut_ptr().add(0x30) as *mut u32) = 1;
            *(datas[7].as_mut_ptr().add(0x3C) as *mut f32) = 1.8;
            *(datas[19].as_mut_ptr().add(0x30) as *mut u32) = 1;
            *(datas[19].as_mut_ptr().add(0x3C) as *mut f32) = 2.0;
            *(cull_params.as_mut_ptr().add(0x240) as *mut u32) = 1;
            cur = base;
            let mut found_preview = Vec::new();
            while light_cull_find_next(cur, end, cull_params.as_ptr(), &mut hit) != 0 {
                found_preview.push((hit.slot_rbx - base) / 16);
                cur = hit.slot_rbx + 16;
            }
            assert_eq!(found_preview, vec![7, 19, 41]);
            assert_eq!(STAT_V25_LIGHT_FAST_PASSES.load(Ordering::SeqCst), 3);
        }
    }

    #[test]
    fn test_optic_lod_private_snapshot_survives_main_camera_overwrite() {
        const LOD_N: usize = 32;
        let mut fake_mgr = [0u8; 0x40];
        let mut shared_masks = vec![0u8; LOD_N];
        let mut shared_fades = vec![0.0f32; LOD_N];

        unsafe {
            *(fake_mgr.as_mut_ptr().add(0x18) as *mut usize) = LOD_N;
            *(fake_mgr.as_mut_ptr().add(0x28) as *mut f32) = 2.0;
            *(fake_mgr.as_mut_ptr().add(0x2C) as *mut u32) = 0;

            reset_optic_lod_cache();
            let optic_ptr: usize = 0xDEAD_BEE0;
            set_optic_camera_ptr(optic_ptr);
            let epoch = OPTIC_LOD_EPOCH.load(Ordering::Acquire);
            let t0 = 1_000_000i64;
            let tick_ms = qpc_ticks_per_ms();

            let optic_p = LodParameters { is_ortho: 0, pos_x: 10.0, pos_y: 1.5, pos_z: 20.0, fov: 12.0, ortho_size: 0.0 };

            // Frame 1 (OpticCamera): cache miss -> orig writes OpticCamera's 12-deg LOD masks, snapshot captured.
            assert!(!LOD_SNAPSHOTS.with_ref(|s| try_restore_lod_snapshot(
                &s.optic, fake_mgr.as_ptr(), &optic_p, shared_masks.as_mut_ptr(), shared_fades.as_mut_ptr(), optic_ptr, epoch, t0, 0.25, 50
            )));
            for i in 0..LOD_N {
                shared_masks[i] = (i as u8) | 0x40;
                shared_fades[i] = i as f32 * 0.25;
            }
            LOD_SNAPSHOTS.with_mut(|s| capture_lod_snapshot(
                &mut s.optic, fake_mgr.as_ptr(), &optic_p, shared_masks.as_ptr(), shared_fades.as_ptr(), optic_ptr, epoch, t0, 0
            ));

            // Simulate MainCamera overwriting the EXACT SAME SceneHandle=0 shared buffer with 1x masks!
            shared_masks.fill(0x01);
            shared_fades.fill(0.0);

            // Frame 2 (+16ms, OpticCamera): MUST hit snapshot AND restore OpticCamera's exact masks/fades!
            assert!(LOD_SNAPSHOTS.with_ref(|s| try_restore_lod_snapshot(
                &s.optic, fake_mgr.as_ptr(), &optic_p, shared_masks.as_mut_ptr(), shared_fades.as_mut_ptr(), optic_ptr, epoch, t0 + 16 * tick_ms, 0.25, 50
            )));
            for i in 0..LOD_N {
                assert_eq!(shared_masks[i], (i as u8) | 0x40);
                assert_eq!(shared_fades[i], i as f32 * 0.25);
            }

            // Zoom change (FOV 12 -> 6): MUST miss in 0 frames!
            let zoomed_p = LodParameters { fov: 6.0, ..optic_p };
            assert!(!LOD_SNAPSHOTS.with_ref(|s| try_restore_lod_snapshot(
                &s.optic, fake_mgr.as_ptr(), &zoomed_p, shared_masks.as_mut_ptr(), shared_fades.as_mut_ptr(), optic_ptr, epoch, t0 + 20 * tick_ms, 0.25, 50
            )));

            // 55ms expiry: MUST miss!
            assert!(!LOD_SNAPSHOTS.with_ref(|s| try_restore_lod_snapshot(
                &s.optic, fake_mgr.as_ptr(), &optic_p, shared_masks.as_mut_ptr(), shared_fades.as_mut_ptr(), optic_ptr, epoch, t0 + 55 * tick_ms, 0.25, 50
            )));

            // Active cross-fade (orig_ret == 1): MUST invalidate snapshot so fades never freeze!
            LOD_SNAPSHOTS.with_mut(|s| capture_lod_snapshot(
                &mut s.optic, fake_mgr.as_ptr(), &optic_p, shared_masks.as_ptr(), shared_fades.as_ptr(), optic_ptr, epoch, t0 + 60 * tick_ms, 1
            ));
            assert!(!LOD_SNAPSHOTS.with_ref(|s| try_restore_lod_snapshot(
                &s.optic, fake_mgr.as_ptr(), &optic_p, shared_masks.as_mut_ptr(), shared_fades.as_mut_ptr(), optic_ptr, epoch, t0 + 65 * tick_ms, 0.25, 50
            )));

            // Optic camera pointer change bumps epoch & invalidates!
            LOD_SNAPSHOTS.with_mut(|s| capture_lod_snapshot(
                &mut s.optic, fake_mgr.as_ptr(), &optic_p, shared_masks.as_ptr(), shared_fades.as_ptr(), optic_ptr, epoch, t0 + 70 * tick_ms, 0
            ));
            set_optic_camera_ptr(0xDEAD_BFF0);
            let new_epoch = OPTIC_LOD_EPOCH.load(Ordering::Acquire);
            assert_ne!(new_epoch, epoch);
            assert!(!LOD_SNAPSHOTS.with_ref(|s| try_restore_lod_snapshot(
                &s.optic, fake_mgr.as_ptr(), &optic_p, shared_masks.as_mut_ptr(), shared_fades.as_mut_ptr(), 0xDEAD_BFF0, new_epoch, t0 + 75 * tick_ms, 0.25, 50
            )));

            set_optic_camera_ptr(0);
            reset_optic_lod_cache();
        }
    }

    #[test]
    fn test_v31_main_lod_snapshot_isolation_and_thresholds() {
        const LOD_N: usize = 32;
        let mut fake_mgr = [0u8; 0x40];
        let mut shared_masks = vec![0u8; LOD_N];
        let mut shared_fades = vec![0.0f32; LOD_N];

        unsafe {
            *(fake_mgr.as_mut_ptr().add(0x18) as *mut usize) = LOD_N;
            *(fake_mgr.as_mut_ptr().add(0x28) as *mut f32) = 2.0;
            *(fake_mgr.as_mut_ptr().add(0x2C) as *mut u32) = 0;

            reset_main_lod_cache();
            reset_optic_lod_cache();
            let main_ptr: usize = 0x1111_0000;
            let optic_ptr: usize = 0x2222_0000;
            set_main_camera_ptr(main_ptr);
            set_optic_camera_ptr(optic_ptr);
            set_main_lod_params(0.35, 50);

            let m_epoch = MAIN_LOD_EPOCH.load(Ordering::Acquire);
            let o_epoch = OPTIC_LOD_EPOCH.load(Ordering::Acquire);
            let max_d2 = f32::from_bits(V31_MAIN_LOD_MOVE_SQ_BITS.load(Ordering::Relaxed));
            let max_age = V31_MAIN_LOD_MAX_AGE_MS.load(Ordering::Relaxed) as i64;
            let t0 = 5_000_000i64;
            let tick_ms = qpc_ticks_per_ms();

            let main_p = LodParameters { is_ortho: 0, pos_x: 100.0, pos_y: 2.0, pos_z: -50.0, fov: 65.0, ortho_size: 0.0 };
            let optic_p = LodParameters { is_ortho: 0, pos_x: 100.0, pos_y: 2.0, pos_z: -50.0, fov: 12.0, ortho_size: 0.0 };

            // Capture MainCamera snapshot
            for i in 0..LOD_N {
                shared_masks[i] = 0x01;
                shared_fades[i] = 0.0;
            }
            LOD_SNAPSHOTS.with_mut(|s| capture_lod_snapshot(&mut s.main, fake_mgr.as_ptr(), &main_p, shared_masks.as_ptr(), shared_fades.as_ptr(), main_ptr, m_epoch, t0, 0));

            // OpticCamera overwrites shared buffer AND captures its own snapshot
            for i in 0..LOD_N {
                shared_masks[i] = 0x04;
                shared_fades[i] = 0.5;
            }
            LOD_SNAPSHOTS.with_mut(|s| capture_lod_snapshot(&mut s.optic, fake_mgr.as_ptr(), &optic_p, shared_masks.as_ptr(), shared_fades.as_ptr(), optic_ptr, o_epoch, t0, 0));

            // MainCamera micro-move 0.20m (< 0.35m) @ +16ms: MUST hit & restore MainCamera's 0x01 masks (never Optic's 0x04)!
            let main_small_move = LodParameters { pos_x: 100.20, ..main_p };
            assert!(LOD_SNAPSHOTS.with_ref(|s| try_restore_lod_snapshot(&s.main, fake_mgr.as_ptr(), &main_small_move, shared_masks.as_mut_ptr(), shared_fades.as_mut_ptr(), main_ptr, m_epoch, t0 + 16 * tick_ms, max_d2, max_age)));
            assert!(shared_masks.iter().all(|&m| m == 0x01));

            // MainCamera move 0.40m (>= 0.35m): MUST miss!
            let main_big_move = LodParameters { pos_x: 100.40, ..main_p };
            assert!(!LOD_SNAPSHOTS.with_ref(|s| try_restore_lod_snapshot(&s.main, fake_mgr.as_ptr(), &main_big_move, shared_masks.as_mut_ptr(), shared_fades.as_mut_ptr(), main_ptr, m_epoch, t0 + 16 * tick_ms, max_d2, max_age)));

            // NaN position: MUST miss safely!
            let main_nan = LodParameters { pos_x: f32::NAN, ..main_p };
            assert!(!LOD_SNAPSHOTS.with_ref(|s| try_restore_lod_snapshot(&s.main, fake_mgr.as_ptr(), &main_nan, shared_masks.as_mut_ptr(), shared_fades.as_mut_ptr(), main_ptr, m_epoch, t0 + 16 * tick_ms, max_d2, max_age)));

            // Different lod_mgr pointer with identical lod_count: MUST miss safely!
            let other_mgr = fake_mgr;
            assert!(!LOD_SNAPSHOTS.with_ref(|s| try_restore_lod_snapshot(&s.main, other_mgr.as_ptr(), &main_small_move, shared_masks.as_mut_ptr(), shared_fades.as_mut_ptr(), main_ptr, m_epoch, t0 + 16 * tick_ms, max_d2, max_age)));

            // Turning off P1-01 calls reset_p101_sync_state(): MUST NOT wipe Main/Optic camera pointers!
            reset_p101_sync_state();
            assert_eq!(MAIN_NATIVE_CAM_PTR.load(Ordering::Acquire), main_ptr);
            assert_eq!(OPTIC_NATIVE_CAM_PTR.load(Ordering::Acquire), optic_ptr);

            set_main_camera_ptr(0);
            set_optic_camera_ptr(0);
            reset_main_lod_cache();
            reset_optic_lod_cache();
        }
    }

    #[test]
    fn test_light_cull_stub_builder_bounds() {
        let sb = build_light_cull_stub(0x7FF7_0000_0000);
        let bytes = sb.as_slice();
        assert_eq!(bytes.len(), 134);
        assert!(bytes.len() <= 256);
    }

    #[test]
    fn test_p101_sync_coalesce_explicit_coverage() {
        let stale = 330_000i64; // 33ms at 10MHz
        let ms15 = 150_000i64;

        // 1) First frame of raid (no explicit sync yet): MUST sync
        assert!(should_run_implicit_sync(1, u64::MAX, u64::MAX, false, 0, stale));

        // 2) Frame N+1 after Frame N explicit ArmsLateUpdate sync (<33ms, no bullets): SKIP!
        assert!(!should_run_implicit_sync(11, 10, 10, false, ms15, stale));

        // 3) Frame N+1 with BallisticsTick forced=true: MUST sync immediately!
        assert!(should_run_implicit_sync(11, 10, 10, true, ms15, stale));

        // 4) Frame N+1 stalled >= 33ms: MUST sync safety fallback!
        assert!(should_run_implicit_sync(11, 10, 10, false, stale, stale));

        // 5) MainPlayer dead/spectator (ArmsLateUpdate stopped at frame 10, now frame 12): MUST fall back to 1x/frame sync!
        assert!(should_run_implicit_sync(12, 10, 10, false, ms15, stale));
        // Once frame 12 synced implicitly, 2nd call on frame 12 skips:
        assert!(!should_run_implicit_sync(12, 12, 10, false, 10_000, stale));
    }

    #[test]
    fn test_sync_anim_table_safe_read_and_uaf_rejection() {
        use crate::win32::{MEM_COMMIT, MEM_RELEASE, MEM_RESERVE, PAGE_EXECUTE_READWRITE, VirtualAlloc, VirtualFree};

        // Reset module range so we can simulate UnityPlayer.dll [up_start, up_end)
        let fake_up_start: usize = 0x7FF7_1000_0000;
        let fake_up_end: usize = 0x7FF7_1400_0000;
        let good_vt: usize = fake_up_start + 0x123450;
        let bad_vt: usize = fake_up_start + 0x999990;
        UP_RANGE_START.store(fake_up_start, Ordering::SeqCst);
        UP_RANGE_END.store(fake_up_end, Ordering::SeqCst);
        ANIMATOR_VTABLE_PRIMARY.store(good_vt, Ordering::SeqCst);
        ANIMATOR_VTABLE_MULTI.store(false, Ordering::SeqCst);

        // 1) Completely unmapped dangling address -> MUST return None without 0xC0000005!
        assert_eq!(validate_and_read_animator_graph(0x0000_0000_DEAD_BEE0), None);
        // Unaligned / kernel-half addresses -> MUST return None!
        assert_eq!(validate_and_read_animator_graph(0x0000_0000_0010_0003), None);
        assert_eq!(validate_and_read_animator_graph(0xFFFF_8000_0000_1000), None);

        // 2) Explicitly VirtualAlloc -> VirtualFree'd page (exact freed-page UAF!) -> MUST return None!
        unsafe {
            let freed_page = VirtualAlloc(core::ptr::null_mut(), 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
            assert!(!freed_page.is_null());
            let freed_addr = freed_page as usize;
            assert_ne!(VirtualFree(freed_page, 0, MEM_RELEASE), 0);
            assert_eq!(validate_and_read_animator_graph(freed_addr), None);
        }

        // 3) Valid live Animator with valid slot + matching gen -> MUST return exact graph_ptr!
        let mut fake_anim = vec![0u64; 0x100]; // 2048B, 8-byte aligned
        let mut fake_slot = vec![0u64; 0x10];  // 128B, 8-byte aligned
        let anim_ptr = fake_anim.as_mut_ptr() as usize;
        let slot_ptr = fake_slot.as_mut_ptr() as usize;
        let expected_graph: usize = 0x0000_0123_4567_89A0;
        unsafe {
            *(anim_ptr as *mut usize) = good_vt;
            *((anim_ptr + 0x638) as *mut usize) = slot_ptr;
            *((anim_ptr + 0x640) as *mut u32) = 0x0000_0043; // masked with & !1 -> 0x42
            *((slot_ptr + 0x20) as *mut u32) = 0x0000_0042;
            *((slot_ptr + 0x28) as *mut usize) = expected_graph;
        }
        assert_eq!(validate_and_read_animator_graph(anim_ptr), Some(expected_graph));

        // 4) Valid Animator whose slot pointer points to unmapped garbage -> returns Some(0) without faulting!
        unsafe {
            *((anim_ptr + 0x638) as *mut usize) = 0x0000_0000_CAFE_BAB0;
        }
        assert_eq!(validate_and_read_animator_graph(anim_ptr), Some(0));

        // 5) Heap-reuse UAF (readable page, overwritten with another object's vtable or non-UP data) -> None!
        unsafe {
            *((anim_ptr + 0x638) as *mut usize) = slot_ptr;
            *(anim_ptr as *mut usize) = bad_vt;
        }
        assert_eq!(validate_and_read_animator_graph(anim_ptr), None);
        unsafe {
            *(anim_ptr as *mut usize) = 0x4142_4344_4546_4748; // ASCII heap reuse
        }
        assert_eq!(validate_and_read_animator_graph(anim_ptr), None);

        // 6) sync_anim_table end-to-end: skips dangling + UAF entries, keeps valid entry with graph_ptr!
        unsafe {
            *(anim_ptr as *mut usize) = good_vt;
            let inputs = [
                AnimThrottleInput { animator_ptr: 0xDEAD_BEE0, player_ptr: 0x100000, speed_scale: 1.0, should_run: 0, is_body: 2, _pad: [0; 2] },
                AnimThrottleInput { animator_ptr: anim_ptr, player_ptr: 0x200000, speed_scale: 2.0, should_run: 1, is_body: 1, _pad: [0; 2] },
            ];
            sync_anim_table(inputs.as_ptr(), inputs.len());
            ANIM_TABLE.read(|entries| {
                assert_eq!(entries.len(), 1);
                assert_eq!(entries[0].animator_ptr, anim_ptr);
                assert_eq!(entries[0].graph_ptr, expected_graph);
            });
            clear_player_anim_entry(0x200000);
            ANIM_TABLE.read(|entries| assert!(entries.is_empty()));
            clear_anim_table();
        }

        // Clean up global range state for other unit tests
        UP_RANGE_START.store(0, Ordering::SeqCst);
        UP_RANGE_END.store(0, Ordering::SeqCst);
        ANIMATOR_VTABLE_PRIMARY.store(0, Ordering::SeqCst);
        ANIMATOR_VTABLE_MULTI.store(false, Ordering::SeqCst);
    }
}
