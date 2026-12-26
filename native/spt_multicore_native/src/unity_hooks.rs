use core::arch::x86_64::*;
use core::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, AtomicUsize, Ordering};

use crate::hook::{InlineHook, RelaySlab, patch_code_bytes_atomic};

// ==================== Verified UnityPlayer.dll RVAs (Unity 6000.5.7f1 / EFT 1.3.5.1.48982) ====================
const RVA_UPDATE_AVATARS: usize = 0x08EFD20;
const RVA_PREPARE_FRAME_JOB: usize = 0x10CEAD0;
const RVA_CALC_LODS_JOB: usize = 0x12E9340;
const RVA_CALC_LOD_MASK: usize = 0x12E8E40;
const RVA_JOBQUEUE_STEAL_FENCE1: usize = 0x14DC704;
const RVA_JOBQUEUE_STEAL_FENCE2: usize = 0x14DC901;
const RVA_LIGHT_LIST_COUNT_LOOP: usize = 0x143AEA3;
const RVA_LIGHT_MANAGER_GLOBAL: usize = 0x20506D0;

// Exact verified byte signatures (dumped from UnityPlayer.dll PDB Key F4251B64C860449F81C850EDAF6036DC1)
const SIG_UPDATE_AVATARS: [u8; 7] = [0x48, 0x8B, 0xC4, 0x48, 0x89, 0x58, 0x10];
const SIG_PREPARE_FRAME_JOB: [u8; 5] = [0x48, 0x89, 0x5C, 0x24, 0x10];
const SIG_CALC_LODS_JOB: [u8; 5] = [0x4C, 0x8B, 0xDC, 0x53, 0x56];
const SIG_LOCK_OR_RSP_0: [u8; 5] = [0xF0, 0x83, 0x0C, 0x24, 0x00];
const NOP_5: [u8; 5] = [0x0F, 0x1F, 0x44, 0x00, 0x00];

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
    0x8B, 0x70, 0x1C, // mov esi, dword ptr [rax+0x1C]  (zero-extends into rsi!)
    0x66, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00, // 9B nop
    0x66, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00, // 9B nop
    0x0F, 0x1F, 0x40, 0x00, // 4B nop
];

// ==================== Feature Gates ====================
pub static ENABLE_U1_ANIM_PARALLEL: AtomicBool = AtomicBool::new(false);
pub static ENABLE_U2_JOBQUEUE_TSO: AtomicBool = AtomicBool::new(false);
pub static ENABLE_U3_LIGHT_O1: AtomicBool = AtomicBool::new(false);
pub static ENABLE_U4_LOD_AVX2: AtomicBool = AtomicBool::new(false);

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

// ==================== Hook State ====================
static mut UP_BASE: usize = 0;
static mut HOOK_UPDATE_AVATARS: InlineHook = InlineHook::empty();
static mut HOOK_PREPARE_FRAME_JOB: InlineHook = InlineHook::empty();
static mut HOOK_CALC_LODS_JOB: InlineHook = InlineHook::empty();
static mut FN_CALC_LOD_MASK: usize = 0;

// ==================== Double-Buffered Lock-Free T3 Animator Throttle Table (M4-U1) ====================
pub const MAX_ANIM_ENTRIES: usize = 128;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct AnimThrottleInput {
    pub animator_ptr: usize,
    pub speed_scale: f32,
    pub should_run: u8,
    pub _pad: [u8; 3],
}

#[derive(Clone, Copy)]
struct AnimThrottleEntry {
    animator_ptr: usize,
    graph_ptr: usize,
    speed_scale: f32,
    should_run: u8,
}

impl AnimThrottleEntry {
    const fn empty() -> Self {
        Self {
            animator_ptr: 0,
            graph_ptr: 0,
            speed_scale: 1.0,
            should_run: 1,
        }
    }
}

struct AnimTableBuf {
    count: usize,
    entries: [AnimThrottleEntry; MAX_ANIM_ENTRIES],
}

impl AnimTableBuf {
    const fn new() -> Self {
        Self {
            count: 0,
            entries: [AnimThrottleEntry::empty(); MAX_ANIM_ENTRIES],
        }
    }
}

// Double buffer: Main thread writes inactive slot, then atomically flips ACTIVE_ANIM_BUF (0 or 1).
// Job Workers reading UP!0x10CEAD0 only read the active slot (which is immutable during DirectorUpdateAnimation).
static mut ANIM_BUFS: [AnimTableBuf; 2] = [AnimTableBuf::new(), AnimTableBuf::new()];
static ACTIVE_ANIM_BUF: AtomicUsize = AtomicUsize::new(0);

#[inline(always)]
unsafe fn read_animator_playable_graph(animator_ptr: usize) -> usize {
    if animator_ptr < 0x10000 {
        return 0;
    }
    // Verified from UP!0x08F14FD..0x08F151B:
    //   slot = *(animator_ptr + 0x638)
    //   gen  = *(animator_ptr + 0x640) & 0xFFFFFFFE
    //   if *(slot + 0x20) == gen { graph = *(slot + 0x28) }
    unsafe {
        let slot = *(animator_ptr.wrapping_add(0x638) as *const usize);
        if slot < 0x10000 {
            return 0;
        }
        let gen_val = (*(animator_ptr.wrapping_add(0x640) as *const u32)) & 0xFFFF_FFFE;
        let slot_gen = *(slot.wrapping_add(0x20) as *const u32);
        if slot_gen != gen_val {
            return 0;
        }
        *(slot.wrapping_add(0x28) as *const usize)
    }
}

pub unsafe fn sync_anim_table(inputs: *const AnimThrottleInput, count: usize) {
    let next_idx = ACTIVE_ANIM_BUF.load(Ordering::Acquire) ^ 1;
    let clamped = count.min(MAX_ANIM_ENTRIES);
    unsafe {
        let buf = &mut ANIM_BUFS[next_idx];
        let mut out_n = 0usize;
        if !inputs.is_null() {
            for i in 0..clamped {
                let inp = *inputs.add(i);
                if inp.animator_ptr < 0x10000 {
                    continue;
                }
                let graph_ptr = read_animator_playable_graph(inp.animator_ptr);
                let scale = if inp.speed_scale.is_finite() {
                    inp.speed_scale.clamp(1.0, 8.0)
                } else {
                    1.0
                };
                buf.entries[out_n] = AnimThrottleEntry {
                    animator_ptr: inp.animator_ptr,
                    graph_ptr,
                    speed_scale: scale,
                    should_run: inp.should_run,
                };
                out_n += 1;
            }
        }
        buf.count = out_n;
    }
    ACTIVE_ANIM_BUF.store(next_idx, Ordering::Release);
}

pub unsafe fn clear_anim_table() {
    unsafe { sync_anim_table(core::ptr::null(), 0) };
}

// ==================== Init / Shutdown / Live Patch Controls ====================

pub unsafe fn install_all(up_base: usize, slab: &RelaySlab) -> u32 {
    unsafe {
        UP_BASE = up_base;
        FN_CALC_LOD_MASK = up_base + RVA_CALC_LOD_MASK;
    }
    let mut mask: u32 = 0;

    // M4-U1a: UP!0x08EFD20 (Animator::UpdateAvatars)
    if let Ok(h) = unsafe {
        InlineHook::install(
            slab,
            up_base + RVA_UPDATE_AVATARS,
            detour_update_avatars as *const () as usize,
            &SIG_UPDATE_AVATARS,
        )
    } {
        unsafe { HOOK_UPDATE_AVATARS = h };
        mask |= 1 << 0;
    }

    // M4-U1b: UP!0x10CEAD0 (PlayableGraph::PrepareFrameJob)
    if let Ok(h) = unsafe {
        InlineHook::install(
            slab,
            up_base + RVA_PREPARE_FRAME_JOB,
            detour_prepare_frame_job as *const () as usize,
            &SIG_PREPARE_FRAME_JOB,
        )
    } {
        unsafe { HOOK_PREPARE_FRAME_JOB = h };
        mask |= 1 << 1;
    }

    // M4-U4: UP!0x12E9340 (LODGroupManager::CalculateLODsJob)
    if is_x86_feature_detected!("avx2") && is_x86_feature_detected!("fma") {
        if let Ok(h) = unsafe {
            InlineHook::install(
                slab,
                up_base + RVA_CALC_LODS_JOB,
                detour_calc_lods_job as *const () as usize,
                &SIG_CALC_LODS_JOB,
            )
        } {
            unsafe { HOOK_CALC_LODS_JOB = h };
            mask |= 1 << 2;
        }
    }

    // Verify M4-U2 signature presence (patching itself is toggled live via set_u2_jobqueue_tso)
    unsafe {
        let p1 = core::slice::from_raw_parts((up_base + RVA_JOBQUEUE_STEAL_FENCE1) as *const u8, 5);
        let p2 = core::slice::from_raw_parts((up_base + RVA_JOBQUEUE_STEAL_FENCE2) as *const u8, 5);
        if p1 == SIG_LOCK_OR_RSP_0 && p2 == SIG_LOCK_OR_RSP_0 {
            mask |= 1 << 3;
        }
        let pl = core::slice::from_raw_parts((up_base + RVA_LIGHT_LIST_COUNT_LOOP) as *const u8, 25);
        if pl == SIG_LIGHT_COUNT_LOOP {
            mask |= 1 << 4;
        }
    }

    mask
}

pub unsafe fn set_u2_jobqueue_tso(enable: bool) -> bool {
    let base = unsafe { UP_BASE };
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
            // Rollback first patch
            let _ = patch_code_bytes_atomic(a1, expect);
            return false;
        }
    }
    STAT_U2_PATCHED.store(enable, Ordering::SeqCst);
    true
}

/// Probes LightManager linked-list count vs `[LightManager+0x1C]` dense count on Main Thread.
/// Returns `1` if exact/safe upper bound verified (`dense >= list && dense <= list + 64`), else `0`.
pub unsafe fn probe_and_set_u3_light_o1(enable: bool) -> i32 {
    let base = unsafe { UP_BASE };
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

    // Walk LightManager linked list once to verify [lm+0x1C] matches exact/safe capacity!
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
            return -2; // corrupted/unexpected sentinel
        }
        let dense = *((lm + 0x1C) as *const u32);
        (cnt, dense)
    };

    STAT_U3_LIST_COUNT.store(list_count, Ordering::Relaxed);
    STAT_U3_DENSE_COUNT.store(dense_count, Ordering::Relaxed);

    // Must be non-trivial scene (> 10 lights) and dense_count MUST be >= list_count (never under-allocate!)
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
    unsafe {
        let _ = set_u2_jobqueue_tso(false);
        let _ = probe_and_set_u3_light_o1(false);
        HOOK_UPDATE_AVATARS.uninstall();
        HOOK_PREPARE_FRAME_JOB.uninstall();
        HOOK_CALC_LODS_JOB.uninstall();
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
    let orig: UpdateAvatarsFn = unsafe { core::mem::transmute(HOOK_UPDATE_AVATARS.trampoline) };

    if !ENABLE_U1_ANIM_PARALLEL.load(Ordering::Relaxed) || arr.is_null() {
        unsafe { orig(arr, arg_dl, arg_r8, arg_r9) };
        return;
    }

    let hdr = unsafe { *arr };
    // Never touch explicit single-animator Animator.Update(dt) calls (size <= 1) or oversized batches
    if hdr.size <= 1 || hdr.size > 512 || hdr.data.is_null() {
        unsafe { orig(arr, arg_dl, arg_r8, arg_r9) };
        return;
    }

    let buf_idx = ACTIVE_ANIM_BUF.load(Ordering::Acquire);
    let table = unsafe { &ANIM_BUFS[buf_idx] };
    let tcount = table.count;
    if tcount == 0 {
        unsafe { orig(arr, arg_dl, arg_r8, arg_r9) };
        return;
    }

    let mut filtered = [0usize; 512];
    let mut filtered_len = 0usize;
    let mut stepped_tail = [0usize; MAX_ANIM_ENTRIES];
    let mut stepped_tail_len = 0usize;

    // Save/restore temporarily scaled Animator.speed (+0x4A8) & playable speed slot
    let mut saved_speeds: [(usize, f32, usize, f32); MAX_ANIM_ENTRIES] =
        [(0, 0.0, 0, 0.0); MAX_ANIM_ENTRIES];
    let mut saved_count = 0usize;
    let mut skipped_local = 0u64;
    let mut stepped_local = 0u64;

    unsafe {
        for i in 0..hdr.size {
            let elem = *hdr.data.add(i);
            if elem < 0x10000 {
                filtered[filtered_len] = elem;
                filtered_len += 1;
                continue;
            }
            // Verified UP!0x08B4660: Animator* = *(elem + 0xC0)
            let anim_ptr = *((elem + 0xC0) as *const usize);
            let mut matched: Option<&AnimThrottleEntry> = None;
            if anim_ptr >= 0x10000 {
                for j in 0..tcount {
                    let e = &table.entries[j];
                    if e.animator_ptr == anim_ptr {
                        matched = Some(e);
                        break;
                    }
                }
            }

            if let Some(e) = matched {
                if e.should_run == 0 {
                    skipped_local += 1;
                    continue; // Omit from parallel batch without ever disabling Animator!
                }
                stepped_local += 1;
                if e.speed_scale > 1.01 && saved_count < MAX_ANIM_ENTRIES {
                    let speed_ptr = (anim_ptr + 0x4A8) as *mut f32;
                    let orig_spd = *speed_ptr;
                    if orig_spd.is_finite() && orig_spd > 0.02 && orig_spd < 4.0 {
                        // Also capture playable speed slot *( *(anim+0x628) + 0x128 ) so we restore it cleanly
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
                // Place stepped T3 animators AFTER unthrottled elements so filtered[0] is ALWAYS a 1x-dt
                // animator (MainPlayer/T0/T1), preventing UP!0x08EFD86 from reading a scaled dt for the batch!
                if stepped_tail_len < MAX_ANIM_ENTRIES {
                    stepped_tail[stepped_tail_len] = elem;
                    stepped_tail_len += 1;
                    continue;
                }
            }

            filtered[filtered_len] = elem;
            filtered_len += 1;
        }

        // Append stepped T3 animators at tail of filtered[]
        for k in 0..stepped_tail_len {
            if filtered_len < 512 {
                filtered[filtered_len] = stepped_tail[k];
                filtered_len += 1;
            }
        }
    }

    if skipped_local > 0 {
        STAT_U1_ANIM_SKIPPED.fetch_add(skipped_local, Ordering::Relaxed);
    }
    if stepped_local > 0 {
        STAT_U1_ANIM_STEPPED.fetch_add(stepped_local, Ordering::Relaxed);
    }

    if filtered_len == 0 {
        // Nothing left to evaluate this frame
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
        capacity: (filtered_len << 1) | 1, // bit 0 = embedded/non-owning
    };

    unsafe {
        orig(&mut stack_arr, arg_dl, arg_r8, arg_r9);

        // Unconditionally restore Animator.speed & playable speed slot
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
// Runs on Unity Job Workers (read-only lock-free lookup into ACTIVE_ANIM_BUF!).

type PrepareFrameJobFn = unsafe extern "C" fn(*const u8, u32);

unsafe extern "C" fn detour_prepare_frame_job(job_array: *const u8, index: u32) {
    let orig: PrepareFrameJobFn =
        unsafe { core::mem::transmute(HOOK_PREPARE_FRAME_JOB.trampoline) };

    if !ENABLE_U1_ANIM_PARALLEL.load(Ordering::Relaxed) || job_array.is_null() {
        unsafe { orig(job_array, index) };
        return;
    }

    let buf_idx = ACTIVE_ANIM_BUF.load(Ordering::Acquire);
    let table = unsafe { &ANIM_BUFS[buf_idx] };
    let tcount = table.count;
    if tcount == 0 {
        unsafe { orig(job_array, index) };
        return;
    }

    unsafe {
        let entry_ptr = job_array.add((index as usize) * 0x50);
        let graph_ptr = *(entry_ptr.add(0x48) as *const usize);
        if graph_ptr >= 0x10000 {
            for j in 0..tcount {
                let e = &table.entries[j];
                if e.graph_ptr == graph_ptr {
                    if e.should_run == 0 {
                        STAT_U1_GRAPH_SKIPPED.fetch_add(1, Ordering::Relaxed);
                        return;
                    }
                    STAT_U1_GRAPH_STEPPED.fetch_add(1, Ordering::Relaxed);
                    if e.speed_scale > 1.01 {
                        // Scale dt fields ([+0x00], [+0x04], [+0x08]) on a private 0x50-byte stack copy!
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
                    break;
                }
            }
        }
        orig(job_array, index);
    }
}

// ==================== M4-U4: UP!0x12E9340 LODGroupManager::CalculateLODsJob (AVX2 8-wide!) ====================

type CalcLodsJobFn = unsafe extern "C" fn(*mut u8, u32);
type CalcLodMaskFn = unsafe extern "C" fn(
    *const u8, // rcx: lod_group
    f32,       // xmm1: scaled_dist (Wait: Windows x64 ABI puts 2nd float arg in xmm1!)
    u32,       // r8d: max_lod_level
    u32,       // r9d: max_lod_mask
    f32,       // [rsp+20h]: fade_speed
    *mut u8,   // [rsp+28h]: out_mask
    *mut f32,  // [rsp+30h]: out_fade
    *mut u32,  // [rsp+38h]: scratch/flag
);

unsafe extern "C" fn detour_calc_lods_job(job_data: *mut u8, batch_idx: u32) {
    if !ENABLE_U4_LOD_AVX2.load(Ordering::Relaxed) || job_data.is_null() {
        let orig: CalcLodsJobFn = unsafe { core::mem::transmute(HOOK_CALC_LODS_JOB.trampoline) };
        unsafe { orig(job_data, batch_idx) };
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
    unsafe {
        let calc_mask_orig: CalcLodMaskFn = core::mem::transmute(FN_CALC_LOD_MASK);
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
    // Verified UP!0x12E9340..0x12E936C:
    //   range_off = batch_idx * 12
    //   start = *(i32*)(job_data + range_off)
    //   count = *(i32*)(job_data + range_off + 4)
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

        // Prefetch 16 LODGroups ahead (~1.6 KB, ideal L3->L1 lead for DDR4-3200)
        if i + 24 <= end {
            let pf = lod_base.add((i + 16) * 0x68);
            _mm_prefetch(pf as *const i8, _MM_HINT_T0);
            _mm_prefetch(pf.add(0x68 * 2) as *const i8, _MM_HINT_T0);
            _mm_prefetch(pf.add(0x68 * 4) as *const i8, _MM_HINT_T0);
            _mm_prefetch(pf.add(0x68 * 6) as *const i8, _MM_HINT_T0);
        }

        let xs = _mm256_setr_ps(
            *(p0 as *const f32),
            *(p1 as *const f32),
            *(p2 as *const f32),
            *(p3 as *const f32),
            *(p4 as *const f32),
            *(p5 as *const f32),
            *(p6 as *const f32),
            *(p7 as *const f32),
        );
        let ys = _mm256_setr_ps(
            *(p0.add(4) as *const f32),
            *(p1.add(4) as *const f32),
            *(p2.add(4) as *const f32),
            *(p3.add(4) as *const f32),
            *(p4.add(4) as *const f32),
            *(p5.add(4) as *const f32),
            *(p6.add(4) as *const f32),
            *(p7.add(4) as *const f32),
        );
        let zs = _mm256_setr_ps(
            *(p0.add(8) as *const f32),
            *(p1.add(8) as *const f32),
            *(p2.add(8) as *const f32),
            *(p3.add(8) as *const f32),
            *(p4.add(8) as *const f32),
            *(p5.add(8) as *const f32),
            *(p6.add(8) as *const f32),
            *(p7.add(8) as *const f32),
        );
        let max_dists = _mm256_setr_ps(
            *(p0.add(0x10) as *const f32),
            *(p1.add(0x10) as *const f32),
            *(p2.add(0x10) as *const f32),
            *(p3.add(0x10) as *const f32),
            *(p4.add(0x10) as *const f32),
            *(p5.add(0x10) as *const f32),
            *(p6.add(0x10) as *const f32),
            *(p7.add(0x10) as *const f32),
        );

        let dx = _mm256_sub_ps(xs, v_cam_x);
        let dy = _mm256_sub_ps(ys, v_cam_y);
        let dz = _mm256_sub_ps(zs, v_cam_z);

        let d2 = _mm256_fmadd_ps(dz, dz, _mm256_fmadd_ps(dy, dy, _mm256_mul_ps(dx, dx)));
        let scaled_d2 = _mm256_max_ps(_mm256_mul_ps(d2, v_scale_sq), v_zero);

        // Pre-sqrt squared-distance cull test! (max_dists >= 0 -> scaled_d2 >= max_dists^2 <=> sqrt(scaled_d2) >= max_dists)
        let max_d2 = _mm256_mul_ps(max_dists, max_dists);
        let cull_cmp = _mm256_cmp_ps::<_CMP_GE_OQ>(scaled_d2, max_d2);
        let cull_bits = _mm256_movemask_ps(cull_cmp) as u32;

        let ptrs = [p0, p1, p2, p3, p4, p5, p6, p7];

        // ZERO-SQRT ULTRA FAST PATH: all 8 lanes outside maxDistance!
        if cull_bits == 0xFF {
            let force_or = *p0.add(0x60)
                | *p1.add(0x60)
                | *p2.add(0x60)
                | *p3.add(0x60)
                | *p4.add(0x60)
                | *p5.add(0x60)
                | *p6.add(0x60)
                | *p7.add(0x60);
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
                    // Single 64-bit store for 8 masks + single AVX2 store for 8 fades; ZERO vsqrtps!
                    core::ptr::write_unaligned(out_masks.add(i) as *mut u64, 0u64);
                    _mm256_storeu_ps(out_fades.add(i), v_zero);
                    fast_local += 8;
                    i += 8;
                    continue;
                }
            }
        }

        // Mixed / visible chunk: compute 8-wide sqrt only when needed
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
                invoke_calc_lod_mask_cold(
                    lod,
                    dist_arr[lane],
                    max_lod_level,
                    max_lod_mask,
                    fade_speed,
                    om,
                    of,
                );
                continue;
            }

            // Visible lane: check LOD thresholds inline; delegate to cold helper only if fade != 0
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
                        invoke_calc_lod_mask_cold(
                            lod,
                            sd,
                            max_lod_level,
                            max_lod_mask,
                            fade_speed,
                            om,
                            of,
                        );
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

    // Remainder (< 8 items)
    while i < end {
        let lod = lod_base.add(i * 0x68);
        let dx = *(lod as *const f32) - cam_x;
        let dy = *(lod.add(4) as *const f32) - cam_y;
        let dz = *(lod.add(8) as *const f32) - cam_z;
        let sd2 = ((dx * dx + dy * dy + dz * dz) * scale_sq).max(0.0);
        let sd = sd2.sqrt();
        invoke_calc_lod_mask_cold(
            lod,
            sd,
            max_lod_level,
            max_lod_mask,
            fade_speed,
            out_masks.add(i),
            out_fades.add(i),
        );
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
        const N: usize = 27; // chunk0 mixed + chunk1 all-8-culled zero-sqrt + chunk2 all-8-culled + 3 remainder
        let mut lods = vec![0u8; N * 0x68];
        let mut out_masks = vec![0xFFu8; N];
        let mut out_fades = vec![99.0f32; N];
        let mut job_data = vec![0u8; 0xF0];

        // Configure batch 0: start=0, count=N
        unsafe {
            *(job_data.as_mut_ptr() as *mut i32) = 0;
            *(job_data.as_mut_ptr().add(4) as *mut i32) = N as i32;
            *(job_data.as_mut_ptr().add(0xC0) as *mut *const u8) = lods.as_ptr();
            *(job_data.as_mut_ptr().add(0xC8) as *mut *mut u8) = out_masks.as_mut_ptr();
            *(job_data.as_mut_ptr().add(0xD0) as *mut *mut f32) = out_fades.as_mut_ptr();
            // Camera at (0,0,0), scale_sq=1.0, fade_speed=1.0, maxLodLevel=0, maxLodMask=1
            *(job_data.as_mut_ptr().add(0xD8) as *mut f32) = 0.0;
            *(job_data.as_mut_ptr().add(0xDC) as *mut f32) = 0.0;
            *(job_data.as_mut_ptr().add(0xE0) as *mut f32) = 0.0;
            *(job_data.as_mut_ptr().add(0xE4) as *mut f32) = 1.0;
            *(job_data.as_mut_ptr().add(0xE8) as *mut f32) = 1.0;
            *job_data.as_mut_ptr().add(0xEC) = 0;
            *job_data.as_mut_ptr().add(0xED) = 1;

            for i in 0..N {
                let p = lods.as_mut_ptr().add(i * 0x68);
                *(p as *mut f32) = (i as f32) * 10.0; // dist = i*10
                *(p.add(0x10) as *mut f32) = 50.0;    // maxDistance = 50
                *(p.add(0x14) as *mut u32) = 3;       // 3 LOD levels
                *(p.add(0x18) as *mut f32) = 15.0;    // LOD0 < 15
                *(p.add(0x1C) as *mut f32) = 35.0;    // LOD1 < 35
                *(p.add(0x20) as *mut f32) = 50.0;    // LOD2 < 50
            }
            // Item 7: forced LOD mask = 0x04
            *lods.as_mut_ptr().add(7 * 0x68 + 0x60) = 0x04;
            // Item 2: distance 20 (LOD1) WITH crossfade bits != 0 -> must hit fallback!
            *(lods.as_mut_ptr().add(2 * 0x68 + 0x38 + 4) as *mut u32) = 0x3F00_0000;

            FN_CALC_LOD_MASK = dummy_calc_mask as *const () as usize;
            calc_lods_job_avx2(job_data.as_mut_ptr(), 0);
        }

        // Verify exact masks!
        assert_eq!(out_masks[0], 0x01); // dist 0 -> LOD0
        assert_eq!(out_masks[1], 0x01); // dist 10 -> LOD0
        assert_eq!(out_masks[2], 0xAA); // dist 20 + fade -> fallback!
        assert_eq!(out_fades[2], 0.5);
        assert_eq!(out_masks[3], 0x02); // dist 30 -> LOD1
        assert_eq!(out_masks[4], 0x04); // dist 40 -> LOD2
        assert_eq!(out_masks[5], 0x00); // dist 50 >= maxDist -> culled!
        assert_eq!(out_masks[6], 0x00); // dist 60 -> culled!
        assert_eq!(out_masks[7], 0x04); // forced mask!
        // Chunk 1 & 2 (items 8..23): all-8-culled ZERO-SQRT fast path!
        for k in 8..24 {
            assert_eq!(out_masks[k], 0x00);
            assert_eq!(out_fades[k], 0.0);
        }
        // Remainder items 24..26 hit dummy fallback
        assert_eq!(out_masks[24], 0xAA);
        assert_eq!(out_masks[26], 0xAA);
    }
}
