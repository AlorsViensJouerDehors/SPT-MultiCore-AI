#![allow(non_snake_case)]

mod bsg_ai_audio;
mod bsg_ai_raycast;
mod bsg_common;
mod bsg_lod_visual;
mod bsg_physics;
mod bsg_render;
mod hook;
mod il2cpp_ptr;
mod mc_engine;
mod sync_primitives;
mod unity_hooks;
mod win32;

use core::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::OnceLock;

use bsg_ai_raycast::{BatchRayResult, PendingRay};
use bsg_common::{HumanEntityInput, T23EntityInput, VisualPropSkipInput};
use hook::RelaySlab;
use mc_engine::{BotCoverTopK, BotIntentSlot, HearingEvent, McBotInput, StaticCoverPoint};
use unity_hooks::AnimThrottleInput;
use win32::get_module_base;

static INITIALIZED: AtomicBool = AtomicBool::new(false);
static UP_SLAB: OnceLock<RelaySlab> = OnceLock::new();
static GA_SLAB: OnceLock<RelaySlab> = OnceLock::new();
static UP_BASE_DIAG: AtomicUsize = AtomicUsize::new(0);
static GA_BASE_DIAG: AtomicUsize = AtomicUsize::new(0);
static INSTALLED_MASK: AtomicU64 = AtomicU64::new(0);

/// Unified 64-bit feature bitmask (identical between `m4_init()` installed mask and `m4_set_flags()`):
///   bit  0: M4-U1    UnityPlayer Parallel Mecanim Batch Throttle (UP!0x08EFD20 + UP!0x10CEAD0)
///   bit  1: M4-U2    UnityPlayer JobQueue::Steal x86-64 TSO Fence Fix (UP!0x14DC704/901)
///   bit  2: M4-U3    UnityPlayer Camera.Cull LightManager O(1) Count (UP!0x143AEA3)
///   bit  3: M4-U4    UnityPlayer LODGroupManager AVX2 8-wide Vectorizer (UP!0x12E9340)
///   bit  4: M4-G1a   MovementContext.GroundCollisionRaycast AI Cache (GA!0x0888A90)
///   bit  5: M4-G1b   BotMover.ManualUpdate Pose Convergence (S0-1 <0.002 fix, GA!0x1AC4C90)
///   bit  6: M4-G1c   BotGroupHostility Zero-Bridge 100ms (GA!0x1BA5A40)
///   bit  7: V2-P102  SimpleCC.Move `_isGrounded` mid-stub skip (GA!0x1D0B235)
///   bit  8: V2-P301  Clouds.LateUpdate 10Hz throttle (GA!0x4A4D790)
///   bit  9: V2-P103  AudioSourceCullingHandler.GetPosition 250ms cache (GA!0x22328D0)
///   bit 10: V2-P303  ScopeOverlayRenderer 6.5m Near-Plane cull + dedup (GA!0x4AF7B70/91C0)
///   bit 11: V2-P105  Zero-bridge Rust Physics (Extrusion + SimpleCC Neighbours + WeaponOverlap)
///   bit 12: V2-P201  MovementContext.CanStandAt + FoliageIntersectionSystem throttle
///   bit 13: V2-P101  UnityPlayer SyncTransformsIfAutoSyncEnabled frame/boundary coalescing
///   bit 14: V2-P401  Player.FBBIKUpdate AI >15m skip registration (GA!0x25C3B60)
///   bit 15: V2-P202  HealNode 100ms backoff + BotSurgicalKit `!canApply` log mid-stub
///   bit 16: V2-P104  MuzzleManager cold gun 3s skip (GA!0x1FD8570)
///   bit 17: V2-P107  WeaponOverHeatSystem cold pre-scan (GA!0x1D4FF30)
///   bit 18: V2-P305  UnsafeUtility.IsArrayBlittable lock-free 64-slot cache (GA!0x548FF50)
///   bit 19: V2-P309  WeatherControllerRs 10Hz throttle (GA!0x0E182C0)
///   bit 20: V2-P306a CanvasViewChangeTrigger (UISoftMask) 5Hz in-raid (GA!0x26E2EA0)
///   bit 21: V2-P108  Hideout 1Hz in-raid + BetterSource culled 20Hz + SpringMag 8Hz
///   bit 22: V2-P402  Flares.CalculateInstantBatches 2-pass parallel Schedule/Complete
///   bit 23: V2-P203a AICoreAgent.MeasureStep production Stopwatch bypass
///   bit 24: V2-P204a AIRegularTaskGroup.UpdateGroup zero-closure rewrite
///   bit 25: V2-P207a BotPathFinderCorePoints.FindPath persistent NavMeshPath reuse
///   bit 26: V2-NOP   Debug.DrawRay 5B NOP + LootItem.RegisterInCullingObject log skip
///   bit 27: V2.1-AIM FirearmController.SetAim(false) AI sprint spam dedup (GA!0x0782010)
///   bit 28: V2.1-DEP SimpleCC.ResolveUnityDepenetrationBug T2/T3 far AI skip (GA!0x1D0E8F0)
///   bit 29: V2.1-HS  HealthControllerUpdate + Physical.Update T2/T3 non-combat AI 4Hz delta-accum
///   bit 30: V2.1-MLF MalfunctionLayer.ShallUseNow 150ms no-jam cache (GA!0x1577AD0)
///   bit 31: V2.2-U1  UnityPlayer JobQueue WaitOnAddress User-Mode Spin Detour (UP!0x14DCB36)
///   bit 32: V2.2-U2  UnityPlayer Camera.Cull 90k-Renderer Flag 32-Wide AVX2 Scan (UP!0x1470390)
///   bit 33: V2.5-MXR MetaXRAcousticGeometry.LateUpdate 4Hz Static Building Throttle (GA!0x4447EA0)
///   bit 34: V2.5-IK  SceneIk Direct Native Transform Writeback (GA!0x0F85F20 + GA!0x0FE0970)
///   bit 35: V2.5-LTC LightManager::CullLights Stateless Line-0 Filter + 2-Stage Prefetch (UP!0x1479670)
///   bit 36: V2.5-OLD Camera::Cull TLS Guard + Private-Snapshot PiP OpticCamera 20Hz LOD Cache (UP!0x144CAA0 + UP!0x12E9490)
///   bit 37: V2.5-VP  Zero-Bridge Rust Player.VisualPass + Player.PropUpdate Skip (GA!0x25B6BF0 + GA!0x25B9490)
///   bit 38: V2.6-STL UnityPlayer JobQueue::Steal 0x0A->0x7F Spin Limit Patch (UP!0x14DCAB2)
///   bit 39: V3.0-KIN Decoupled Kinematic Locomotion Proxy (GA!0x0880320 AnimatorStatesLateUpdate)
///   bit 40: V3.0-ARM T3 Offscreen Non-Combat AI ArmsLateUpdate 10Hz Delta-Accumulated (GA!0x25F13E0)
///   bit 41: V3.0-MCB Persistent Rust Multi-Core Brain/Spatial/Cover/Hearing Worker Pool
///   bit 42: V3.1-MLD MainCamera LODGroupManager::CalculateLODs Private-Snapshot Micro-Move Cache
///   bit 43: V3.2-RAY Zero-Bridge AI Vision/Cover 8-Core Async Batch Raycast Consumer (5 GA call-sites)
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct NativeStatsSnapshot {
    pub installed_mask: u64,
    // 6 x u32 = 24 bytes (8-byte aligned before u64 block)
    pub u2_patched: u32,
    pub u3_verified: u32,
    pub u3_patched: u32,
    pub u3_list_count: u32,
    pub u3_dense_count: u32,
    pub debug_nop_active: u32,
    // M4 v1 counters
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
    // V2 counters
    pub p101_sync_total: u64,
    pub p101_sync_skipped: u64,
    pub p102_cc_ray_skipped: u64,
    pub p103_audio_hits: u64,
    pub p104_muzzle_skipped: u64,
    pub p105_ext_hits: u64,
    pub p105_cc_hits: u64,
    pub p105_wpn_skipped: u64,
    pub p107_overheat_skipped: u64,
    pub p108_hideout_skipped: u64,
    pub p108_better_src_skipped: u64,
    pub p108_spring_mag_skipped: u64,
    pub p201_canstand_hits: u64,
    pub p201_foliage_skipped: u64,
    pub p202_heal_skipped: u64,
    pub p202_surg_log_skipped: u64,
    pub p203a_measure_bypassed: u64,
    pub p204a_noalloc_calls: u64,
    pub p207a_navmesh_reused: u64,
    pub p301_clouds_skipped: u64,
    pub p303_scope_culled: u64,
    pub p305_blittable_hits: u64,
    pub p306a_softmask_skipped: u64,
    pub p309_weather_skipped: u64,
    pub p401_fbbik_skipped: u64,
    pub p402_flares_parallel: u64,
    // v2.1 counters
    pub v21_set_aim_skipped: u64,
    pub v21_depenetration_skipped: u64,
    pub v21_health_stamina_skipped: u64,
    pub v21_malfunction_skipped: u64,
    // v2.2 UnityPlayer engine-core counters
    pub v22_spin_wakes: u64,
    pub v22_spin_sleeps: u64,
    pub v22_cull_batches: u64,
    pub v22_cull_avx2_scanned: u64,
    // v2.5 counters
    pub v25_metaxr_skipped: u64,
    pub v25_sceneik_direct: u64,
    pub v25_light_fast_passes: u64,
    pub v25_light_cache_hits: u64,
    pub v25_optic_lod_skipped: u64,
    pub v25_visual_skipped: u64,
    pub v25_prop_skipped: u64,
    // v2.6 counters
    pub v26_spin_total_us: u64,
    // v3.0 multi-core counters
    pub v30_kin_steps: u64,
    pub v30_kin_deferred: u64,
    pub v30_kin_skipped_idle: u64,
    pub v30_arms_late_skipped: u64,
    pub v30_mc_dispatches: u64,
    pub v30_mc_pack_us: u64,
    pub v30_mc_work_us: u64,
    pub v30_mc_cover_scored: u64,
    pub v30_mc_intents_valid: u64,
    pub v30_mc_intents_expired: u64,
    // v3.1 engine counters
    pub v31_main_lod_skipped: u64,
    pub v31_main_lod_miss_move: u64,
    pub v31_main_lod_miss_fade: u64,
    // v3.2 multi-core consumer counters
    pub v32_ray_vision_hits: u64,
    pub v32_ray_cover_hits: u64,
    pub v32_ray_misses: u64,
    pub v32_ray_batch_published: u64,
}

static DEBUG_NOP_ACTIVE: AtomicBool = AtomicBool::new(false);

/// Initializes 16KB relay slabs near `UnityPlayer.dll` and `GameAssembly.dll` and installs all
/// signature-verified trampolines & mid-stubs (all feature gates start DISABLED until `m4_set_flags`).
#[unsafe(no_mangle)]
pub extern "C" fn m4_init() -> u64 {
    if INITIALIZED.swap(true, Ordering::SeqCst) {
        return INSTALLED_MASK.load(Ordering::Acquire);
    }

    bsg_common::init_timing();

    let up_base = get_module_base("UnityPlayer.dll");
    let ga_base = get_module_base("GameAssembly.dll");
    UP_BASE_DIAG.store(up_base, Ordering::Release);
    GA_BASE_DIAG.store(ga_base, Ordering::Release);
    bsg_common::GA_BASE.store(ga_base, Ordering::SeqCst);

    let mut mask: u64 = 0;

    if up_base != 0 {
        if let Ok(slab) = RelaySlab::allocate_near_or_pe_cave(up_base, up_base + 0x100_0000, 16384) {
            mask |= unsafe { unity_hooks::install_all(up_base, &slab) };
            let _ = UP_SLAB.set(slab);
        }
    }

    if ga_base != 0 {
        // Primary: +/-1.81GB near slab; Fallback: verified PE executable slack cave + 64-bit tramp slab.
        if let Ok(slab) = RelaySlab::allocate_near_or_pe_cave(ga_base, ga_base + 0x300_0000, 16384) {
            mask |= unsafe { bsg_physics::install_all(ga_base, &slab) };
            mask |= unsafe { bsg_render::install_all(ga_base, &slab) };
            mask |= unsafe { bsg_ai_audio::install_all(ga_base, &slab) };
            mask |= unsafe { bsg_lod_visual::install_all(ga_base, &slab) };
            let u1_installed = (mask & (1u64 << 0)) != 0;
            mask |= unsafe { mc_engine::install_all(ga_base, &slab, u1_installed) };
            mask |= unsafe { bsg_ai_raycast::install_all(ga_base, &slab) };
            let _ = GA_SLAB.set(slab);
        }
    }

    INSTALLED_MASK.store(mask, Ordering::Release);
    mask
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_get_init_diag(
    out_up_base: *mut usize,
    out_ga_base: *mut usize,
    out_up_slab: *mut usize,
    out_ga_slab: *mut usize,
) {
    unsafe {
        if !out_up_base.is_null() { *out_up_base = UP_BASE_DIAG.load(Ordering::Acquire); }
        if !out_ga_base.is_null() { *out_ga_base = GA_BASE_DIAG.load(Ordering::Acquire); }
        if !out_up_slab.is_null() { *out_up_slab = UP_SLAB.get().map_or(0, |s| s.base()); }
        if !out_ga_slab.is_null() { *out_ga_slab = GA_SLAB.get().map_or(0, |s| s.base()); }
    }
}

/// Enables/disables individual M4 + V2 native features cleanly at runtime (Main Thread).
#[unsafe(no_mangle)]
pub extern "C" fn m4_set_flags(flags: u64) -> i32 {
    if !INITIALIZED.load(Ordering::SeqCst) {
        return -1;
    }

    let bit = |b: u32| -> bool { (flags & (1u64 << b)) != 0 };

    // M4 v1 features
    let u1 = bit(0);
    let u2 = bit(1);
    let u3 = bit(2);
    let u4 = bit(3);
    unity_hooks::ENABLE_U1_ANIM_PARALLEL.store(u1, Ordering::SeqCst);
    if !u1 {
        unsafe { unity_hooks::clear_anim_table() };
    }
    unity_hooks::ENABLE_U4_LOD_AVX2.store(u4, Ordering::SeqCst);

    bsg_physics::ENABLE_G1A_GROUND_RAY_CACHE.store(bit(4), Ordering::SeqCst);
    bsg_physics::ENABLE_G1B_POSE_CONVERGE.store(bit(5), Ordering::SeqCst);
    bsg_ai_audio::ENABLE_G1C_HOSTILITY_RUST.store(bit(6), Ordering::SeqCst);

    // V2 features
    bsg_physics::ENABLE_P102_CC_GROUNDED.store(bit(7), Ordering::SeqCst);
    bsg_render::ENABLE_P301_CLOUDS_10HZ.store(bit(8), Ordering::SeqCst);
    bsg_ai_audio::ENABLE_P103_AUDIO_CULL_POS.store(bit(9), Ordering::SeqCst);
    bsg_render::ENABLE_P303_SCOPE_6M_CULL.store(bit(10), Ordering::SeqCst);
    bsg_physics::ENABLE_P105_PHYSICS_RUST.store(bit(11), Ordering::SeqCst);
    bsg_physics::ENABLE_P201_CANSTAND_FOLIAGE.store(bit(12), Ordering::SeqCst);

    let p101 = bit(13);
    unity_hooks::ENABLE_P101_SYNC_COALESCE.store(p101, Ordering::SeqCst);
    if !p101 {
        // Only reset P1-01 sync bookkeeping; NEVER wipe Optic/MainCamera LOD pointers!
        unity_hooks::reset_p101_sync_state();
    }

    bsg_render::ENABLE_P401_FBBIK_FAR_SKIP.store(bit(14), Ordering::SeqCst);
    bsg_ai_audio::ENABLE_P202_HEAL_LOG_FIX.store(bit(15), Ordering::SeqCst);
    bsg_render::ENABLE_P104_MUZZLE_COOL.store(bit(16), Ordering::SeqCst);
    bsg_render::ENABLE_P107_OVERHEAT_COLD.store(bit(17), Ordering::SeqCst);
    bsg_render::ENABLE_P305_BLITTABLE_CACHE.store(bit(18), Ordering::SeqCst);
    bsg_render::ENABLE_P309_WEATHER_10HZ.store(bit(19), Ordering::SeqCst);
    bsg_render::ENABLE_P306A_SOFTMASK_5HZ.store(bit(20), Ordering::SeqCst);

    let p108 = bit(21);
    bsg_render::ENABLE_P108_HIDEOUT_1HZ.store(p108, Ordering::SeqCst);
    bsg_ai_audio::ENABLE_P108_AUDIO_MAG_CLEANUP.store(p108, Ordering::SeqCst);

    bsg_render::ENABLE_P402_FLARES_BATCH.store(bit(22), Ordering::SeqCst);
    bsg_ai_audio::ENABLE_P203A_MEASURE_STEP.store(bit(23), Ordering::SeqCst);
    bsg_ai_audio::ENABLE_P204A_AI_TASK_NOALLOC.store(bit(24), Ordering::SeqCst);
    bsg_ai_audio::ENABLE_P207A_NAVMESH_REUSE.store(bit(25), Ordering::SeqCst);

    // v2.1 features
    bsg_ai_audio::ENABLE_V21_SET_AIM_DEDUP.store(bit(27), Ordering::SeqCst);
    bsg_physics::ENABLE_V21_FAR_DEPENETRATION.store(bit(28), Ordering::SeqCst);
    bsg_ai_audio::ENABLE_V21_FAR_HEALTH_STAMINA.store(bit(29), Ordering::SeqCst);
    bsg_ai_audio::ENABLE_V21_MALFUNCTION_CACHE.store(bit(30), Ordering::SeqCst);

    // v2.2 / v2.6 UnityPlayer engine-core features
    unity_hooks::ENABLE_V22_JOBQUEUE_SPIN.store(bit(31), Ordering::SeqCst);
    unity_hooks::ENABLE_V26_JOBQUEUE_STEAL_SPIN.store(bit(38), Ordering::SeqCst);
    unity_hooks::ENABLE_V22_CULL_FLAGS_AVX2.store(bit(32), Ordering::SeqCst);

    // v2.5 features
    bsg_ai_audio::ENABLE_V25_METAXR_STATIC.store(bit(33), Ordering::SeqCst);
    bsg_render::ENABLE_V25_SCENEIK_DIRECT.store(bit(34), Ordering::SeqCst);
    unity_hooks::ENABLE_V25_LIGHT_CULL_OPT.store(bit(35), Ordering::SeqCst);
    unity_hooks::ENABLE_V25_OPTIC_LOD_CACHE.store(bit(36), Ordering::SeqCst);
    let vp = bit(37);
    bsg_lod_visual::ENABLE_V25_NATIVE_VISUAL_PROP.store(vp, Ordering::SeqCst);
    if !vp {
        bsg_common::clear_visual_prop_skips();
    }

    // v3.0 multi-core features (bit 39 V3-KIN strictly requires M4-U1 active!)
    mc_engine::ENABLE_V30_KINEMATIC_PROXY.store(bit(39) && u1, Ordering::SeqCst);
    let arms_late = bit(40);
    bsg_physics::ENABLE_V30_ARMS_LATE_THROTTLE.store(arms_late, Ordering::SeqCst);
    if !arms_late {
        mc_engine::clear_t3_arms_players();
    }
    mc_engine::ENABLE_V30_MC_BRAIN_POOL.store(bit(41), Ordering::SeqCst);

    // v3.1 MainCamera LODGroup private-snapshot micro-movement cache (bit 42)
    let main_lod = bit(42);
    unity_hooks::ENABLE_V31_MAIN_LOD_CACHE.store(main_lod, Ordering::SeqCst);
    if !main_lod {
        unity_hooks::invalidate_main_lod_cache();
    }

    // v3.2 Zero-Bridge AI Vision/Cover 8-Core Async Batch Raycast Consumer (bit 43)
    let ray_cache = bit(43);
    bsg_ai_raycast::ENABLE_V32_RAY_CACHE.store(ray_cache, Ordering::SeqCst);
    if !ray_cache {
        bsg_ai_raycast::reset_caches();
    }

    let mut rc = 0i32;
    unsafe {
        if unity_hooks::set_u2_jobqueue_tso(u2) {
            rc |= 1;
        }
        if !u3 {
            let _ = unity_hooks::probe_and_set_u3_light_o1(false);
        } else if unity_hooks::STAT_U3_VERIFIED.load(Ordering::SeqCst) {
            let _ = unity_hooks::probe_and_set_u3_light_o1(true);
            rc |= 2;
        }
        let debug_nop = bit(26);
        let d1 = bsg_physics::set_debug_drawray_nop(debug_nop);
        let d2 = bsg_render::set_loot_log_skip(debug_nop);
        DEBUG_NOP_ACTIVE.store(debug_nop && (d1 || d2), Ordering::SeqCst);
        if debug_nop && (d1 || d2) {
            rc |= 4;
        }
        unity_hooks::sync_v22_jobqueue_spin_patches();
        bsg_ai_raycast::sync_ray_patches();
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
pub extern "C" fn m4_set_raid_state(in_raid: u8, main_player_ptr: usize, main_player_cc_ptr: usize) {
    let active = in_raid != 0;
    bsg_common::IN_RAID.store(active, Ordering::SeqCst);
    bsg_common::MAIN_PLAYER_PTR.store(if active { main_player_ptr } else { 0 }, Ordering::SeqCst);
    bsg_common::MAIN_PLAYER_CC_PTR.store(if active { main_player_cc_ptr } else { 0 }, Ordering::SeqCst);
    if !active {
        unity_hooks::reset_sync_state();
        bsg_common::clear_human_players();
        bsg_common::clear_non_t0_players();
        bsg_common::clear_t23_entities();
        bsg_common::clear_visual_prop_skips();
        mc_engine::reset_raid_state();
        bsg_ai_raycast::reset_caches();
    }
    unsafe {
        unity_hooks::sync_v22_jobqueue_spin_patches();
        bsg_ai_raycast::sync_ray_patches();
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_ray_drain_pending(out: *mut PendingRay, max_count: u32) -> u32 {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return 0;
    }
    unsafe { bsg_ai_raycast::drain_pending_rays(out, max_count as usize) as u32 }
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_ray_publish_results(results: *const BatchRayResult, count: u32) {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return;
    }
    unsafe { bsg_ai_raycast::publish_batch_results(results, count as usize) };
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_set_frame_time(game_time: f32, dt: f32) {
    mc_engine::set_frame_time(game_time, dt);
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_sync_t3_arms_players(ptrs: *const usize, count: u32) {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return;
    }
    unsafe { mc_engine::sync_t3_arms_players(ptrs, count as usize) };
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_mc_configure(workers: u32, interval_ms: u32, t3_kin_stride: u32) {
    mc_engine::V30_BRAIN_WORKER_TARGET.store(workers.clamp(1, 6), Ordering::Relaxed);
    mc_engine::V30_BRAIN_STEP_INTERVAL_MS.store(interval_ms.clamp(0, 250), Ordering::Relaxed);
    mc_engine::V30_T3_KIN_STRIDE.store(t3_kin_stride.clamp(1, 6), Ordering::Relaxed);
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_mc_upload_covers(covers: *const StaticCoverPoint, count: u32) {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return;
    }
    unsafe { mc_engine::upload_static_covers(covers, count as usize) };
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_mc_dispatch_frame(
    bots: *const McBotInput,
    bot_count: u32,
    humans: *const usize,
    human_count: u32,
    game_time: f32,
    dt: f32,
) {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return;
    }
    unsafe {
        mc_engine::dispatch_frame(
            bots,
            bot_count as usize,
            humans,
            human_count as usize,
            game_time,
            dt,
        );
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_mc_push_hearing(ev: HearingEvent) {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return;
    }
    mc_engine::push_hearing_event(ev);
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_mc_read_intents(
    out: *mut BotIntentSlot,
    max_count: u32,
    max_age_frames: u64,
) -> u32 {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return 0;
    }
    unsafe { mc_engine::read_latest_intents(out, max_count as usize, max_age_frames) as u32 }
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_mc_read_cover_topk(
    out: *mut BotCoverTopK,
    max_count: u32,
    max_age_frames: u64,
) -> u32 {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return 0;
    }
    unsafe { mc_engine::read_latest_cover_topk(out, max_count as usize, max_age_frames) as u32 }
}

/// Syncs live human player/SimpleCC pointers (up to 16) for multi-human Fika-Headless & Fika Coop exemption.
#[unsafe(no_mangle)]
pub extern "C" fn m4_sync_human_players(entries: *const HumanEntityInput, count: u32) {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return;
    }
    unsafe { bsg_common::sync_human_players(entries, count as usize) };
}

/// Auxiliary hook diagnostic flags:
///   bit 0 (0x1): `GameWorld.BallisticsTick` P1-01 sync trigger hooked natively.
#[unsafe(no_mangle)]
pub extern "C" fn m4_get_aux_hook_flags() -> u32 {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return 0;
    }
    let mut flags = 0u32;
    if bsg_physics::BALLISTICS_TICK_HOOKED.load(Ordering::Relaxed) {
        flags |= 1u32 << 0;
    }
    flags
}

/// Fallback P1-01 BallisticsTick guard callable from C# Harmony if another mod hooked BallisticsTick first.
#[unsafe(no_mangle)]
pub extern "C" fn m4_set_ballistics_sync_guard(active: u8) {
    if active != 0 {
        unity_hooks::force_next_implicit_sync();
    } else {
        unity_hooks::clear_forced_implicit_sync();
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_set_frame_index(frame: u64) {
    bsg_common::FRAME_INDEX.store(frame, Ordering::Relaxed);
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_set_bsg_params(hostility_interval_ms: u32, ground_max_age_ms: u32) {
    bsg_common::HOSTILITY_INTERVAL_MS.store(hostility_interval_ms, Ordering::Relaxed);
    bsg_common::GROUND_CACHE_MAX_AGE_MS.store(ground_max_age_ms, Ordering::Relaxed);
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_set_spin_us(spin_us: u32) {
    unity_hooks::V25_SPIN_BUDGET_US.store(spin_us.min(200), Ordering::Relaxed);
    if INITIALIZED.load(Ordering::SeqCst) {
        unsafe { unity_hooks::sync_v22_jobqueue_spin_patches() };
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_set_optic_active(active: u8) {
    unity_hooks::OPTIC_ACTIVE_NOW.store(active != 0, Ordering::Relaxed);
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_set_optic_camera_ptr(cam_ptr: usize) {
    unity_hooks::set_optic_camera_ptr(cam_ptr);
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_set_main_camera_ptr(cam_ptr: usize) {
    unity_hooks::set_main_camera_ptr(cam_ptr);
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_set_main_lod_params(move_meters: f32, max_age_ms: u32) {
    unity_hooks::set_main_lod_params(move_meters, max_age_ms);
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_set_shared_navmesh_path(path_ptr: usize) {
    bsg_common::SHARED_NAVMESH_PATH_PTR.store(path_ptr, Ordering::Release);
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_register_specialized_measure_step(fn_addr: usize) -> u8 {
    if !INITIALIZED.load(Ordering::SeqCst) || fn_addr < 0x10000 {
        return 0;
    }
    if let Some(slab) = GA_SLAB.get() {
        if unsafe { bsg_ai_audio::install_specialized_measure_step(fn_addr, slab) } {
            return 1;
        }
    }
    0
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_sync_anim_table(entries: *const AnimThrottleInput, count: u32) {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return;
    }
    unsafe { unity_hooks::sync_anim_table(entries, count as usize) };
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_sync_non_t0_players(ptrs: *const usize, count: u32) {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return;
    }
    unsafe { bsg_common::sync_non_t0_players(ptrs, count as usize) };
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_sync_t23_entities(entries: *const T23EntityInput, count: u32) {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return;
    }
    unsafe { bsg_common::sync_t23_entities(entries, count as usize) };
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_sync_visual_prop_skips(entries: *const VisualPropSkipInput, count: u32) {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return;
    }
    unsafe { bsg_common::sync_visual_prop_skips(entries, count as usize) };
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_clear_player_visual_prop_skip(player_ptr: usize) {
    if !INITIALIZED.load(Ordering::Relaxed) {
        return;
    }
    bsg_common::clear_player_visual_prop_skip(player_ptr);
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_clear_player_anim_and_arms(player_ptr: usize, is_dead: u8) {
    if !INITIALIZED.load(Ordering::Relaxed) || player_ptr < 0x10000 {
        return;
    }
    unity_hooks::clear_player_anim_entry(player_ptr);
    mc_engine::clear_player_t3_arms_and_kin(player_ptr);
    if is_dead != 0 {
        bsg_physics::clear_player_arms_accum(player_ptr);
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_mark_hostility_dirty() {
    bsg_ai_audio::mark_hostility_dirty();
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_reset_raid_caches() {
    unsafe {
        unity_hooks::clear_anim_table();
        unity_hooks::reset_sync_state();
        bsg_common::clear_human_players();
        bsg_common::clear_non_t0_players();
        bsg_common::clear_t23_entities();
        bsg_common::clear_visual_prop_skips();
        bsg_physics::reset_caches();
        bsg_render::reset_caches();
        bsg_ai_audio::reset_caches();
        mc_engine::reset_raid_state();
        bsg_ai_raycast::reset_caches();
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
    unity_hooks::STAT_P101_SYNC_TOTAL.store(0, Ordering::Relaxed);
    unity_hooks::STAT_P101_SYNC_SKIPPED.store(0, Ordering::Relaxed);
    unity_hooks::STAT_V22_SPIN_WAKES.store(0, Ordering::Relaxed);
    unity_hooks::STAT_V22_SPIN_SLEEPS.store(0, Ordering::Relaxed);
    unity_hooks::STAT_V26_SPIN_TOTAL_US.store(0, Ordering::Relaxed);
    unity_hooks::STAT_V22_CULL_BATCHES.store(0, Ordering::Relaxed);
    unity_hooks::STAT_V22_CULL_AVX2_SCANNED.store(0, Ordering::Relaxed);
    unity_hooks::STAT_V25_LIGHT_FAST_PASSES.store(0, Ordering::Relaxed);
    unity_hooks::STAT_V25_LIGHT_CACHE_HITS.store(0, Ordering::Relaxed);
    unity_hooks::STAT_V25_OPTIC_LOD_SKIPPED.store(0, Ordering::Relaxed);
    unity_hooks::STAT_V31_MAIN_LOD_SKIPPED.store(0, Ordering::Relaxed);
    unity_hooks::STAT_V31_MAIN_LOD_MISS_MOVE.store(0, Ordering::Relaxed);
    unity_hooks::STAT_V31_MAIN_LOD_MISS_FADE.store(0, Ordering::Relaxed);

    bsg_physics::STAT_G1A_TOTAL.store(0, Ordering::Relaxed);
    bsg_physics::STAT_G1A_HITS.store(0, Ordering::Relaxed);
    bsg_physics::STAT_G1B_TOTAL.store(0, Ordering::Relaxed);
    bsg_physics::STAT_G1B_SNAPPED.store(0, Ordering::Relaxed);
    bsg_physics::STAT_G1B_BLOCKED_SKIPPED.store(0, Ordering::Relaxed);
    bsg_physics::STAT_P102_CC_RAY_SKIPPED.store(0, Ordering::Relaxed);
    bsg_physics::STAT_P105_EXT_HITS.store(0, Ordering::Relaxed);
    bsg_physics::STAT_P105_CC_HITS.store(0, Ordering::Relaxed);
    bsg_physics::STAT_P105_WPN_SKIPPED.store(0, Ordering::Relaxed);
    bsg_physics::STAT_P201_CANSTAND_HITS.store(0, Ordering::Relaxed);
    bsg_physics::STAT_P201_FOLIAGE_SKIPPED.store(0, Ordering::Relaxed);
    bsg_physics::STAT_V21_DEPENETRATION_SKIPPED.store(0, Ordering::Relaxed);

    bsg_render::STAT_P301_CLOUDS_SKIPPED.store(0, Ordering::Relaxed);
    bsg_render::STAT_P303_SCOPE_CULLED.store(0, Ordering::Relaxed);
    bsg_render::STAT_P401_FBBIK_SKIPPED.store(0, Ordering::Relaxed);
    bsg_render::STAT_P104_MUZZLE_SKIPPED.store(0, Ordering::Relaxed);
    bsg_render::STAT_P107_OVERHEAT_SKIPPED.store(0, Ordering::Relaxed);
    bsg_render::STAT_P305_BLITTABLE_HITS.store(0, Ordering::Relaxed);
    bsg_render::STAT_P309_WEATHER_SKIPPED.store(0, Ordering::Relaxed);
    bsg_render::STAT_P306A_SOFTMASK_SKIPPED.store(0, Ordering::Relaxed);
    bsg_render::STAT_P108_HIDEOUT_SKIPPED.store(0, Ordering::Relaxed);
    bsg_render::STAT_P402_FLARES_PARALLEL.store(0, Ordering::Relaxed);
    bsg_render::STAT_V25_SCENEIK_DIRECT.store(0, Ordering::Relaxed);

    bsg_ai_audio::STAT_G1C_TOTAL.store(0, Ordering::Relaxed);
    bsg_ai_audio::STAT_G1C_SKIPPED.store(0, Ordering::Relaxed);
    bsg_ai_audio::STAT_P103_AUDIO_HITS.store(0, Ordering::Relaxed);
    bsg_ai_audio::STAT_P108_BETTER_SRC_SKIPPED.store(0, Ordering::Relaxed);
    bsg_ai_audio::STAT_P108_SPRING_MAG_SKIPPED.store(0, Ordering::Relaxed);
    bsg_ai_audio::STAT_P202_HEAL_SKIPPED.store(0, Ordering::Relaxed);
    bsg_ai_audio::STAT_P202_SURG_LOG_SKIPPED.store(0, Ordering::Relaxed);
    bsg_ai_audio::STAT_P203A_MEASURE_BYPASSED.store(0, Ordering::Relaxed);
    bsg_ai_audio::STAT_P204A_NOALLOC_CALLS.store(0, Ordering::Relaxed);
    bsg_ai_audio::STAT_P207A_NAVMESH_REUSED.store(0, Ordering::Relaxed);
    bsg_ai_audio::STAT_V21_SET_AIM_SKIPPED.store(0, Ordering::Relaxed);
    bsg_ai_audio::STAT_V21_HEALTH_STAMINA_SKIPPED.store(0, Ordering::Relaxed);
    bsg_ai_audio::STAT_V21_MALFUNCTION_SKIPPED.store(0, Ordering::Relaxed);
    bsg_ai_audio::STAT_V25_METAXR_SKIPPED.store(0, Ordering::Relaxed);
    bsg_lod_visual::STAT_V25_VISUAL_SKIPPED.store(0, Ordering::Relaxed);
    bsg_lod_visual::STAT_V25_PROP_SKIPPED.store(0, Ordering::Relaxed);
    mc_engine::STAT_V30_KIN_STEPS.store(0, Ordering::Relaxed);
    mc_engine::STAT_V30_KIN_DEFERRED.store(0, Ordering::Relaxed);
    mc_engine::STAT_V30_KIN_SKIPPED_IDLE.store(0, Ordering::Relaxed);
    bsg_physics::STAT_V30_ARMS_LATE_SKIPPED.store(0, Ordering::Relaxed);
    mc_engine::STAT_V30_MC_DISPATCHES.store(0, Ordering::Relaxed);
    mc_engine::STAT_V30_MC_PACK_US.store(0, Ordering::Relaxed);
    mc_engine::STAT_V30_MC_WORK_US.store(0, Ordering::Relaxed);
    mc_engine::STAT_V30_MC_COVER_SCORED.store(0, Ordering::Relaxed);
    mc_engine::STAT_V30_MC_INTENTS_VALID.store(0, Ordering::Relaxed);
    mc_engine::STAT_V30_MC_INTENTS_EXPIRED.store(0, Ordering::Relaxed);
    bsg_ai_raycast::STAT_V32_RAY_VISION_HITS.store(0, Ordering::Relaxed);
    bsg_ai_raycast::STAT_V32_RAY_COVER_HITS.store(0, Ordering::Relaxed);
    bsg_ai_raycast::STAT_V32_RAY_MISSES.store(0, Ordering::Relaxed);
    bsg_ai_raycast::STAT_V32_RAY_BATCH_PUBLISHED.store(0, Ordering::Relaxed);
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_get_stats(out: *mut NativeStatsSnapshot) {
    if out.is_null() {
        return;
    }
    unsafe {
        *out = NativeStatsSnapshot {
            installed_mask: INSTALLED_MASK.load(Ordering::Acquire),
            u2_patched: unity_hooks::STAT_U2_PATCHED.load(Ordering::Relaxed) as u32,
            u3_verified: unity_hooks::STAT_U3_VERIFIED.load(Ordering::Relaxed) as u32,
            u3_patched: unity_hooks::STAT_U3_PATCHED.load(Ordering::Relaxed) as u32,
            u3_list_count: unity_hooks::STAT_U3_LIST_COUNT.load(Ordering::Relaxed),
            u3_dense_count: unity_hooks::STAT_U3_DENSE_COUNT.load(Ordering::Relaxed),
            debug_nop_active: DEBUG_NOP_ACTIVE.load(Ordering::Relaxed) as u32,
            u1_anim_skipped: unity_hooks::STAT_U1_ANIM_SKIPPED.load(Ordering::Relaxed),
            u1_anim_stepped: unity_hooks::STAT_U1_ANIM_STEPPED.load(Ordering::Relaxed),
            u1_graph_skipped: unity_hooks::STAT_U1_GRAPH_SKIPPED.load(Ordering::Relaxed),
            u1_graph_stepped: unity_hooks::STAT_U1_GRAPH_STEPPED.load(Ordering::Relaxed),
            u4_lod_batches: unity_hooks::STAT_U4_LOD_BATCHES.load(Ordering::Relaxed),
            u4_lod_avx2_fast: unity_hooks::STAT_U4_LOD_AVX2_FAST.load(Ordering::Relaxed),
            u4_lod_fallback: unity_hooks::STAT_U4_LOD_FALLBACK.load(Ordering::Relaxed),
            g1a_ground_total: bsg_physics::STAT_G1A_TOTAL.load(Ordering::Relaxed),
            g1a_ground_hits: bsg_physics::STAT_G1A_HITS.load(Ordering::Relaxed),
            g1b_pose_total: bsg_physics::STAT_G1B_TOTAL.load(Ordering::Relaxed),
            g1b_pose_snapped: bsg_physics::STAT_G1B_SNAPPED.load(Ordering::Relaxed),
            g1b_pose_blocked_skipped: bsg_physics::STAT_G1B_BLOCKED_SKIPPED.load(Ordering::Relaxed),
            g1c_hostility_total: bsg_ai_audio::STAT_G1C_TOTAL.load(Ordering::Relaxed),
            g1c_hostility_skipped: bsg_ai_audio::STAT_G1C_SKIPPED.load(Ordering::Relaxed),
            p101_sync_total: unity_hooks::STAT_P101_SYNC_TOTAL.load(Ordering::Relaxed),
            p101_sync_skipped: unity_hooks::STAT_P101_SYNC_SKIPPED.load(Ordering::Relaxed),
            p102_cc_ray_skipped: bsg_physics::STAT_P102_CC_RAY_SKIPPED.load(Ordering::Relaxed),
            p103_audio_hits: bsg_ai_audio::STAT_P103_AUDIO_HITS.load(Ordering::Relaxed),
            p104_muzzle_skipped: bsg_render::STAT_P104_MUZZLE_SKIPPED.load(Ordering::Relaxed),
            p105_ext_hits: bsg_physics::STAT_P105_EXT_HITS.load(Ordering::Relaxed),
            p105_cc_hits: bsg_physics::STAT_P105_CC_HITS.load(Ordering::Relaxed),
            p105_wpn_skipped: bsg_physics::STAT_P105_WPN_SKIPPED.load(Ordering::Relaxed),
            p107_overheat_skipped: bsg_render::STAT_P107_OVERHEAT_SKIPPED.load(Ordering::Relaxed),
            p108_hideout_skipped: bsg_render::STAT_P108_HIDEOUT_SKIPPED.load(Ordering::Relaxed),
            p108_better_src_skipped: bsg_ai_audio::STAT_P108_BETTER_SRC_SKIPPED.load(Ordering::Relaxed),
            p108_spring_mag_skipped: bsg_ai_audio::STAT_P108_SPRING_MAG_SKIPPED.load(Ordering::Relaxed),
            p201_canstand_hits: bsg_physics::STAT_P201_CANSTAND_HITS.load(Ordering::Relaxed),
            p201_foliage_skipped: bsg_physics::STAT_P201_FOLIAGE_SKIPPED.load(Ordering::Relaxed),
            p202_heal_skipped: bsg_ai_audio::STAT_P202_HEAL_SKIPPED.load(Ordering::Relaxed),
            p202_surg_log_skipped: bsg_ai_audio::STAT_P202_SURG_LOG_SKIPPED.load(Ordering::Relaxed),
            p203a_measure_bypassed: bsg_ai_audio::STAT_P203A_MEASURE_BYPASSED.load(Ordering::Relaxed),
            p204a_noalloc_calls: bsg_ai_audio::STAT_P204A_NOALLOC_CALLS.load(Ordering::Relaxed),
            p207a_navmesh_reused: bsg_ai_audio::STAT_P207A_NAVMESH_REUSED.load(Ordering::Relaxed),
            p301_clouds_skipped: bsg_render::STAT_P301_CLOUDS_SKIPPED.load(Ordering::Relaxed),
            p303_scope_culled: bsg_render::STAT_P303_SCOPE_CULLED.load(Ordering::Relaxed),
            p305_blittable_hits: bsg_render::STAT_P305_BLITTABLE_HITS.load(Ordering::Relaxed),
            p306a_softmask_skipped: bsg_render::STAT_P306A_SOFTMASK_SKIPPED.load(Ordering::Relaxed),
            p309_weather_skipped: bsg_render::STAT_P309_WEATHER_SKIPPED.load(Ordering::Relaxed),
            p401_fbbik_skipped: bsg_render::STAT_P401_FBBIK_SKIPPED.load(Ordering::Relaxed),
            p402_flares_parallel: bsg_render::STAT_P402_FLARES_PARALLEL.load(Ordering::Relaxed),
            v21_set_aim_skipped: bsg_ai_audio::STAT_V21_SET_AIM_SKIPPED.load(Ordering::Relaxed),
            v21_depenetration_skipped: bsg_physics::STAT_V21_DEPENETRATION_SKIPPED.load(Ordering::Relaxed),
            v21_health_stamina_skipped: bsg_ai_audio::STAT_V21_HEALTH_STAMINA_SKIPPED.load(Ordering::Relaxed),
            v21_malfunction_skipped: bsg_ai_audio::STAT_V21_MALFUNCTION_SKIPPED.load(Ordering::Relaxed),
            v22_spin_wakes: unity_hooks::STAT_V22_SPIN_WAKES.load(Ordering::Relaxed),
            v22_spin_sleeps: unity_hooks::STAT_V22_SPIN_SLEEPS.load(Ordering::Relaxed),
            v22_cull_batches: unity_hooks::STAT_V22_CULL_BATCHES.load(Ordering::Relaxed),
            v22_cull_avx2_scanned: unity_hooks::STAT_V22_CULL_AVX2_SCANNED.load(Ordering::Relaxed),
            v25_metaxr_skipped: bsg_ai_audio::STAT_V25_METAXR_SKIPPED.load(Ordering::Relaxed),
            v25_sceneik_direct: bsg_render::STAT_V25_SCENEIK_DIRECT.load(Ordering::Relaxed),
            v25_light_fast_passes: unity_hooks::STAT_V25_LIGHT_FAST_PASSES.load(Ordering::Relaxed),
            v25_light_cache_hits: unity_hooks::STAT_V25_LIGHT_CACHE_HITS.load(Ordering::Relaxed),
            v25_optic_lod_skipped: unity_hooks::STAT_V25_OPTIC_LOD_SKIPPED.load(Ordering::Relaxed),
            v25_visual_skipped: bsg_lod_visual::STAT_V25_VISUAL_SKIPPED.load(Ordering::Relaxed),
            v25_prop_skipped: bsg_lod_visual::STAT_V25_PROP_SKIPPED.load(Ordering::Relaxed),
            v26_spin_total_us: unity_hooks::STAT_V26_SPIN_TOTAL_US.load(Ordering::Relaxed),
            v30_kin_steps: mc_engine::STAT_V30_KIN_STEPS.load(Ordering::Relaxed),
            v30_kin_deferred: mc_engine::STAT_V30_KIN_DEFERRED.load(Ordering::Relaxed),
            v30_kin_skipped_idle: mc_engine::STAT_V30_KIN_SKIPPED_IDLE.load(Ordering::Relaxed),
            v30_arms_late_skipped: bsg_physics::STAT_V30_ARMS_LATE_SKIPPED.load(Ordering::Relaxed),
            v30_mc_dispatches: mc_engine::STAT_V30_MC_DISPATCHES.load(Ordering::Relaxed),
            v30_mc_pack_us: mc_engine::STAT_V30_MC_PACK_US.load(Ordering::Relaxed),
            v30_mc_work_us: mc_engine::STAT_V30_MC_WORK_US.load(Ordering::Relaxed),
            v30_mc_cover_scored: mc_engine::STAT_V30_MC_COVER_SCORED.load(Ordering::Relaxed),
            v30_mc_intents_valid: mc_engine::STAT_V30_MC_INTENTS_VALID.load(Ordering::Relaxed),
            v30_mc_intents_expired: mc_engine::STAT_V30_MC_INTENTS_EXPIRED.load(Ordering::Relaxed),
            v31_main_lod_skipped: unity_hooks::STAT_V31_MAIN_LOD_SKIPPED.load(Ordering::Relaxed),
            v31_main_lod_miss_move: unity_hooks::STAT_V31_MAIN_LOD_MISS_MOVE.load(Ordering::Relaxed),
            v31_main_lod_miss_fade: unity_hooks::STAT_V31_MAIN_LOD_MISS_FADE.load(Ordering::Relaxed),
            v32_ray_vision_hits: bsg_ai_raycast::STAT_V32_RAY_VISION_HITS.load(Ordering::Relaxed),
            v32_ray_cover_hits: bsg_ai_raycast::STAT_V32_RAY_COVER_HITS.load(Ordering::Relaxed),
            v32_ray_misses: bsg_ai_raycast::STAT_V32_RAY_MISSES.load(Ordering::Relaxed),
            v32_ray_batch_published: bsg_ai_raycast::STAT_V32_RAY_BATCH_PUBLISHED.load(Ordering::Relaxed),
        };
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn m4_shutdown() {
    if !INITIALIZED.swap(false, Ordering::SeqCst) {
        return;
    }
    DEBUG_NOP_ACTIVE.store(false, Ordering::SeqCst);
    unsafe {
        bsg_ai_raycast::uninstall_all();
        unity_hooks::uninstall_all();
        bsg_physics::uninstall_all();
        bsg_render::uninstall_all();
        bsg_ai_audio::uninstall_all();
        bsg_lod_visual::uninstall_all();
        mc_engine::uninstall_all();
        // Keep slabs mapped until process exit so any in-flight worker returning through a trampoline never faults.
    }
}
