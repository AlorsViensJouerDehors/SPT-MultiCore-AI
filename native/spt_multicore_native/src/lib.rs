#![allow(static_mut_refs, non_snake_case)]

mod bsg_hooks;
mod hook;
mod unity_hooks;
mod win32;

use core::sync::atomic::{AtomicBool, Ordering};

use hook::RelaySlab;
use unity_hooks::AnimThrottleInput;
use win32::get_module_base;

static INITIALIZED: AtomicBool = AtomicBool::new(false);
static mut UP_SLAB: Option<RelaySlab> = None;
static mut GA_SLAB: Option<RelaySlab> = None;
static mut INSTALLED_MASK: u32 = 0;

/// Bitmask of enabled M4 native features passed via `m4_set_flags`:
///   bit 0 (0x01): M4-U1 UnityPlayer Parallel Mecanim Batch Throttle (UP!0x8EFD20 + UP!0x10CEAD0)
///   bit 1 (0x02): M4-U2 UnityPlayer JobQueue::Steal x86-64 TSO Fence Fix (UP!0x14DC704/0x14DC901)
///   bit 2 (0x04): M4-U3 UnityPlayer Camera.Cull LightManager O(1) Count (UP!0x143AEA3)
///   bit 3 (0x08): M4-U4 UnityPlayer LODGroupManager AVX2 8-wide Vectorizer (UP!0x12E9340)
///   bit 4 (0x10): M4-G1a GameAssembly GroundCollisionRaycast AI Cache (GA!0x888A90)
///   bit 5 (0x20): M4-G1b GameAssembly BotMover Pose Asymptotic Convergence (GA!0x1AC4C90)
///   bit 6 (0x40): M4-G1c GameAssembly BotGroupHostility Zero-Bridge 16Hz (GA!0x1BA5A40)
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct NativeStatsSnapshot {
    pub installed_mask: u32,
    pub u2_patched: u32,
    pub u3_verified: u32,
    pub u3_patched: u32,
    pub u3_list_count: u32,
    pub u3_dense_count: u32,
    pub u1_anim_skipped: u64,
    pub u1_anim_stepped: u64,
    pub u1_graph_skipped: u64,
    pub u1_graph_stepped: u64,
    pub u4_lod_batches: u64,
    pub u4_lod_avx2_fast: u64,
    pub u4_lod_fallback: u64,
    pub g1a_ground_total: u64,
    pub g1a_ground_hits: u64,
    pub g1b_pose_total: u64,
    pub g1b_pose_snapped: u64,
    pub g1b_pose_blocked_skipped: u64,
    pub g1c_hostility_total: u64,
    pub g1c_hostility_skipped: u64,
}

/// Initializes native slabs & installs all verified trampolines (all features start DISABLED until `m4_set_flags`).
/// Returns bitmask of verified/installed hook targets:
///   bit 0: UP!0x8EFD20, bit 1: UP!0x10CEAD0, bit 2: UP!0x12E9340 (AVX2),
///   bit 3: UP!0x14DC704/901 sig OK, bit 4: UP!0x143AEA3 sig OK,
///   bit 5: GA!0x888A90, bit 6: GA!0x1AC4C90, bit 7: GA!0x1BA5A40.
#[unsafe(no_mangle)]
pub extern "C" fn m4_init() -> u32 {
    if INITIALIZED.swap(true, Ordering::SeqCst) {
        return unsafe { INSTALLED_MASK };
    }

    let up_base = get_module_base("UnityPlayer.dll");
    let ga_base = get_module_base("GameAssembly.dll");
    let mut mask: u32 = 0;

    if up_base != 0 {
        if let Ok(slab) = RelaySlab::allocate_near(up_base + 0x100_0000, 4096) {
            mask |= unsafe { unity_hooks::install_all(up_base, &slab) };
            unsafe { UP_SLAB = Some(slab) };
        }
    }

    if ga_base != 0 {
        if let Ok(slab) = RelaySlab::allocate_near(ga_base + 0x100_0000, 4096) {
            mask |= unsafe { bsg_hooks::install_all(ga_base, &slab) };
            unsafe { GA_SLAB = Some(slab) };
        }
    }

    unsafe { INSTALLED_MASK = mask };
    mask
}

/// Enables/disables individual M4 features cleanly at runtime (called on Main Thread).
#[unsafe(no_mangle)]
pub extern "C" fn m4_set_flags(flags: u32) -> i32 {
    if !INITIALIZED.load(Ordering::SeqCst) {
        return -1;
    }

    let u1 = (flags & 0x01) != 0;
    let u2 = (flags & 0x02) != 0;
    let u3 = (flags & 0x04) != 0;
    let u4 = (flags & 0x08) != 0;
    let g1a = (flags & 0x10) != 0;
    let g1b = (flags & 0x20) != 0;
    let g1c = (flags & 0x40) != 0;

    unity_hooks::ENABLE_U1_ANIM_PARALLEL.store(u1, Ordering::SeqCst);
    if !u1 {
        unsafe { unity_hooks::clear_anim_table() };
    }
    unity_hooks::ENABLE_U4_LOD_AVX2.store(u4, Ordering::SeqCst);
    bsg_hooks::ENABLE_G1A_GROUND_RAY_CACHE.store(g1a, Ordering::SeqCst);
    bsg_hooks::ENABLE_G1B_POSE_CONVERGE.store(g1b, Ordering::SeqCst);
    bsg_hooks::ENABLE_G1C_HOSTILITY_RUST.store(g1c, Ordering::SeqCst);

    let mut rc = 0i32;
    unsafe {
        if unity_hooks::set_u2_jobqueue_tso(u2) {
            rc |= 1;
        }
        // Only disable U3 here; enabling U3 inside a raid calls `m4_probe_and_enable_light_o1(1)`
        // once scene lights exist so list_count >= 10 verification succeeds cleanly!
        if !u3 {
            let _ = unity_hooks::probe_and_set_u3_light_o1(false);
        } else if unity_hooks::STAT_U3_VERIFIED.load(Ordering::SeqCst) {
            let _ = unity_hooks::probe_and_set_u3_light_o1(true);
            rc |= 2;
        }
    }
    rc
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_probe_and_enable_light_o1(enable: u8) -> i32 {
    if !INITIALIZED.load(Ordering::SeqCst) {
        return -10;
    }
    unsafe { unity_hooks::probe_and_set_u3_light_o1(enable != 0) }
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_set_main_player(player_ptr: usize) {
    bsg_hooks::set_main_player(player_ptr);
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_set_bsg_params(hostility_interval_ms: u32, ground_max_age_ms: u32) {
    bsg_hooks::set_params(hostility_interval_ms, ground_max_age_ms);
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_sync_anim_table(entries: *const AnimThrottleInput, count: u32) {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return;
    }
    unsafe { unity_hooks::sync_anim_table(entries, count as usize) };
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_mark_hostility_dirty() {
    bsg_hooks::mark_hostility_dirty();
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_reset_raid_caches() {
    unsafe {
        unity_hooks::clear_anim_table();
        bsg_hooks::reset_caches();
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_reset_stats() {
    unity_hooks::STAT_U1_ANIM_SKIPPED.store(0, Ordering::Relaxed);
    unity_hooks::STAT_U1_ANIM_STEPPED.store(0, Ordering::Relaxed);
    unity_hooks::STAT_U1_GRAPH_SKIPPED.store(0, Ordering::Relaxed);
    unity_hooks::STAT_U1_GRAPH_STEPPED.store(0, Ordering::Relaxed);
    unity_hooks::STAT_U4_LOD_BATCHES.store(0, Ordering::Relaxed);
    unity_hooks::STAT_U4_LOD_AVX2_FAST.store(0, Ordering::Relaxed);
    unity_hooks::STAT_U4_LOD_FALLBACK.store(0, Ordering::Relaxed);
    bsg_hooks::STAT_G1A_TOTAL.store(0, Ordering::Relaxed);
    bsg_hooks::STAT_G1A_HITS.store(0, Ordering::Relaxed);
    bsg_hooks::STAT_G1B_TOTAL.store(0, Ordering::Relaxed);
    bsg_hooks::STAT_G1B_SNAPPED.store(0, Ordering::Relaxed);
    bsg_hooks::STAT_G1B_BLOCKED_SKIPPED.store(0, Ordering::Relaxed);
    bsg_hooks::STAT_G1C_TOTAL.store(0, Ordering::Relaxed);
    bsg_hooks::STAT_G1C_SKIPPED.store(0, Ordering::Relaxed);
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_get_stats(out: *mut NativeStatsSnapshot) {
    if out.is_null() {
        return;
    }
    unsafe {
        *out = NativeStatsSnapshot {
            installed_mask: INSTALLED_MASK,
            u2_patched: unity_hooks::STAT_U2_PATCHED.load(Ordering::Relaxed) as u32,
            u3_verified: unity_hooks::STAT_U3_VERIFIED.load(Ordering::Relaxed) as u32,
            u3_patched: unity_hooks::STAT_U3_PATCHED.load(Ordering::Relaxed) as u32,
            u3_list_count: unity_hooks::STAT_U3_LIST_COUNT.load(Ordering::Relaxed),
            u3_dense_count: unity_hooks::STAT_U3_DENSE_COUNT.load(Ordering::Relaxed),
            u1_anim_skipped: unity_hooks::STAT_U1_ANIM_SKIPPED.load(Ordering::Relaxed),
            u1_anim_stepped: unity_hooks::STAT_U1_ANIM_STEPPED.load(Ordering::Relaxed),
            u1_graph_skipped: unity_hooks::STAT_U1_GRAPH_SKIPPED.load(Ordering::Relaxed),
            u1_graph_stepped: unity_hooks::STAT_U1_GRAPH_STEPPED.load(Ordering::Relaxed),
            u4_lod_batches: unity_hooks::STAT_U4_LOD_BATCHES.load(Ordering::Relaxed),
            u4_lod_avx2_fast: unity_hooks::STAT_U4_LOD_AVX2_FAST.load(Ordering::Relaxed),
            u4_lod_fallback: unity_hooks::STAT_U4_LOD_FALLBACK.load(Ordering::Relaxed),
            g1a_ground_total: bsg_hooks::STAT_G1A_TOTAL.load(Ordering::Relaxed),
            g1a_ground_hits: bsg_hooks::STAT_G1A_HITS.load(Ordering::Relaxed),
            g1b_pose_total: bsg_hooks::STAT_G1B_TOTAL.load(Ordering::Relaxed),
            g1b_pose_snapped: bsg_hooks::STAT_G1B_SNAPPED.load(Ordering::Relaxed),
            g1b_pose_blocked_skipped: bsg_hooks::STAT_G1B_BLOCKED_SKIPPED.load(Ordering::Relaxed),
            g1c_hostility_total: bsg_hooks::STAT_G1C_TOTAL.load(Ordering::Relaxed),
            g1c_hostility_skipped: bsg_hooks::STAT_G1C_SKIPPED.load(Ordering::Relaxed),
        };
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_shutdown() {
    if !INITIALIZED.swap(false, Ordering::SeqCst) {
        return;
    }
    unsafe {
        unity_hooks::uninstall_all();
        bsg_hooks::uninstall_all();
        // Keep slabs mapped until process exit so any in-flight worker returning through a trampoline never faults.
    }
}
