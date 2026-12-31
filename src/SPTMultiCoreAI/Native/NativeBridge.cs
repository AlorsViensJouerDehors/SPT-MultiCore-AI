using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using SPTMultiCoreAI.Core;
using UnityEngine;
using UnityEngine.AI;

namespace SPTMultiCoreAI.Native;

[StructLayout(LayoutKind.Sequential)]
internal struct NativeAnimThrottleInput
{
    public IntPtr AnimatorPtr;
    public IntPtr PlayerPtr;
    public float SpeedScale;
    public byte ShouldRun;
    public byte IsBody;
    private byte _pad0;
    private byte _pad1;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeMcBotInput
{
    public IntPtr PlayerPtr;
    public IntPtr BotPtr;
    public byte BodyTier;
    public byte BrainTier;
    public byte IsAlive;
    public byte IsCombat;
    private uint _pad;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeStaticCoverPoint
{
    public int CoverId;
    public float PosX;
    public float PosY;
    public float PosZ;
    public float WallDirX;
    public float WallDirZ;
    public int CoverLevel;
    public int PlaceId;
    public int ConnGroup;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeBotCoverTopK
{
    public IntPtr PlayerPtr;
    public ulong FrameId;
    public int CoverId0;
    public int CoverId1;
    public int CoverId2;
    public int CoverId3;
    public float Score0;
    public float Score1;
    public float Score2;
    public float Score3;
}

/// <summary>
/// Exact 32-byte ABI match with Rust `bsg_ai_raycast::PendingRay`.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativePendingRay
{
    public Vector3 From;
    public Vector3 To;
    public int LayerMask;
    public int QueryTrigger;
}

/// <summary>
/// Exact 88-byte ABI match with Rust `bsg_ai_raycast::BatchRayResult`.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeBatchRayResult
{
    public Vector3 From;
    public Vector3 To;
    public int LayerMask;
    public int QueryTrigger;
    public NativeRaycastHit Hit;
    public byte HasHit;
    private byte _p0, _p1, _p2, _p3, _p4, _p5, _p6;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeT23EntityInput
{
    public IntPtr PlayerPtr;
    public IntPtr CcPtr;
    public IntPtr PhysicalPtr;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeHumanEntityInput
{
    public IntPtr PlayerPtr;
    public IntPtr CcPtr;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeVisualPropSkipInput
{
    public IntPtr PlayerPtr;
    public byte SkipFlags;
    private byte _p0, _p1, _p2, _p3, _p4, _p5, _p6;
}

/// <summary>
/// Exact 1:1 binary layout match with Rust `NativeStatsSnapshot` (`#[repr(C)]`) in `lib.rs`.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeStatsSnapshot
{
    public ulong InstalledMask;
    // 6 x uint = 24 bytes (8-byte aligned before ulong block)
    public uint U2Patched;
    public uint U3Verified;
    public uint U3Patched;
    public uint U3ListCount;
    public uint U3DenseCount;
    public uint DebugNopActive;
    // M4 v1 counters
    public ulong U1AnimSkipped;
    public ulong U1AnimStepped;
    public ulong U1GraphSkipped;
    public ulong U1GraphStepped;
    public ulong U4LodBatches;
    public ulong U4LodAvx2Fast;
    public ulong U4LodFallback;
    public ulong G1aGroundTotal;
    public ulong G1aGroundHits;
    public ulong G1bPoseTotal;
    public ulong G1bPoseSnapped;
    public ulong G1bPoseBlockedSkipped;
    public ulong G1cHostilityTotal;
    public ulong G1cHostilitySkipped;
    // V2 counters
    public ulong P101SyncTotal;
    public ulong P101SyncSkipped;
    public ulong P102CcRaySkipped;
    public ulong P103AudioHits;
    public ulong P104MuzzleSkipped;
    public ulong P105ExtHits;
    public ulong P105CcHits;
    public ulong P105WpnSkipped;
    public ulong P107OverheatSkipped;
    public ulong P108HideoutSkipped;
    public ulong P108BetterSrcSkipped;
    public ulong P108SpringMagSkipped;
    public ulong P201CanStandHits;
    public ulong P201FoliageSkipped;
    public ulong P202HealSkipped;
    public ulong P202SurgLogSkipped;
    public ulong P203aMeasureBypassed;
    public ulong P204aNoAllocCalls;
    public ulong P207aNavMeshReused;
    public ulong P301CloudsSkipped;
    public ulong P303ScopeCulled;
    public ulong P305BlittableHits;
    public ulong P306aSoftMaskSkipped;
    public ulong P309WeatherSkipped;
    public ulong P401FbbikSkipped;
    public ulong P402FlaresParallel;
    // v2.1 counters
    public ulong V21SetAimSkipped;
    public ulong V21DepenetrationSkipped;
    public ulong V21HealthStaminaSkipped;
    public ulong V21MalfunctionSkipped;
    // v2.2 UnityPlayer engine-core counters
    public ulong V22SpinWakes;
    public ulong V22SpinSleeps;
    public ulong V22CullBatches;
    public ulong V22CullAvx2Scanned;
    // v2.5 counters
    public ulong V25MetaXrSkipped;
    public ulong V25SceneIkDirect;
    public ulong V25LightFastPasses;
    public ulong V25LightCacheHits;
    public ulong V25OpticLodSkipped;
    public ulong V25VisualSkipped;
    public ulong V25PropSkipped;
    // v2.6 counters
    public ulong V26SpinTotalUs;
    // v3.0 multi-core counters
    public ulong V30KinSteps;
    public ulong V30KinDeferred;
    public ulong V30KinSkippedIdle;
    public ulong V30ArmsLateSkipped;
    public ulong V30McDispatches;
    public ulong V30McPackUs;
    public ulong V30McWorkUs;
    public ulong V30McCoverScored;
    public ulong V30McIntentsValid;
    public ulong V30McIntentsExpired;
    // v3.1 engine counters
    public ulong V31MainLodSkipped;
    public ulong V31MainLodMissMove;
    public ulong V31MainLodMissFade;
    // v3.2 multi-core consumer counters
    public ulong V32RayVisionHits;
    public ulong V32RayCoverHits;
    public ulong V32RayMisses;
    public ulong V32RayBatchPublished;
}

/// <summary>
/// P/Invoke bridge to SPTMultiCoreAI_Native.dll v2.0.0 (zero-dependency Rust cdylib).
/// Owns all M4 v1 UnityPlayer/GameAssembly hooks plus V2 zero-side-effect BSG/Unity native takeovers.
/// </summary>
internal static class NativeBridge
{
    private const string NativeDllName = "SPTMultiCoreAI_Native.dll";

    // Unified 64-bit feature/installed bit positions (1:1 with Rust lib.rs)
    internal const ulong BitU1AnimParallel = 1UL << 0;
    internal const ulong BitU2JobQueueTso = 1UL << 1;
    internal const ulong BitU3LightO1 = 1UL << 2;
    internal const ulong BitU4LodAvx2 = 1UL << 3;
    internal const ulong BitG1aGroundRay = 1UL << 4;
    internal const ulong BitG1bPoseConverge = 1UL << 5;
    internal const ulong BitG1cHostility = 1UL << 6;
    internal const ulong BitP102CcGrounded = 1UL << 7;
    internal const ulong BitP301Clouds10Hz = 1UL << 8;
    internal const ulong BitP103AudioCullPos = 1UL << 9;
    internal const ulong BitP303Scope6mCull = 1UL << 10;
    internal const ulong BitP105PhysicsRust = 1UL << 11;
    internal const ulong BitP201CanStandFoliage = 1UL << 12;
    internal const ulong BitP101SyncCoalesce = 1UL << 13;
    internal const ulong BitP401FbbikFarSkip = 1UL << 14;
    internal const ulong BitP202HealLogFix = 1UL << 15;
    internal const ulong BitP104MuzzleCool = 1UL << 16;
    internal const ulong BitP107OverheatCold = 1UL << 17;
    internal const ulong BitP305BlittableCache = 1UL << 18;
    internal const ulong BitP309Weather10Hz = 1UL << 19;
    internal const ulong BitP306aSoftMask5Hz = 1UL << 20;
    internal const ulong BitP108MiscCleanup = 1UL << 21;
    internal const ulong BitP402FlaresBatch = 1UL << 22;
    internal const ulong BitP203aMeasureStep = 1UL << 23;
    internal const ulong BitP204aAiTaskNoAlloc = 1UL << 24;
    internal const ulong BitP207aNavMeshReuse = 1UL << 25;
    internal const ulong BitDebugSpamNop = 1UL << 26;
    internal const ulong BitV21SetAimDedup = 1UL << 27;
    internal const ulong BitV21FarDepenetrationSkip = 1UL << 28;
    internal const ulong BitV21FarHealthStamina4Hz = 1UL << 29;
    internal const ulong BitV21MalfunctionCache = 1UL << 30;
    internal const ulong BitV22JobQueueSpin = 1UL << 31;
    internal const ulong BitV22CullFlagsAvx2 = 1UL << 32;
    internal const ulong BitV25MetaXrStatic = 1UL << 33;
    internal const ulong BitV25SceneIkDirect = 1UL << 34;
    internal const ulong BitV25LightCullOpt = 1UL << 35;
    internal const ulong BitV25OpticLodCache = 1UL << 36;
    internal const ulong BitV25NativeVisualProp = 1UL << 37;
    internal const ulong BitV26JobQueueStealSpin = 1UL << 38;
    internal const ulong BitV30KinematicProxy = 1UL << 39;
    internal const ulong BitV30ArmsLateThrottle = 1UL << 40;
    internal const ulong BitV30McBrainPool = 1UL << 41;
    internal const ulong BitV31MainLodCache = 1UL << 42;
    internal const ulong BitV32RayCache = 1UL << 43;

    private const int TotalExpectedHookBits = 44;
    private static readonly string[] HookBitLabels =
    {
        "bit 0: M4-U1 Animator::UpdateAvatars+PrepareFrameJob",
        "bit 1: M4-U2 JobQueue::Steal TSO Fence",
        "bit 2: M4-U3 LightManager O(1) Count",
        "bit 3: M4-U4 LODGroupManager AVX2",
        "bit 4: M4-G1a MovementContext.GroundCollisionRaycast",
        "bit 5: M4-G1b BotMover.ManualUpdate",
        "bit 6: M4-G1c BotGroupHostility",
        "bit 7: V2-P102 SimpleCC.Move _isGrounded",
        "bit 8: V2-P301 Clouds.LateUpdate",
        "bit 9: V2-P103 AudioSourceCullingHandler.GetPosition",
        "bit 10: V2-P303 ScopeOverlayRenderer",
        "bit 11: V2-P105 PhysicsRust (Extrusion/SimpleCC/WeaponOverlap)",
        "bit 12: V2-P201 CanStandAt+Foliage",
        "bit 13: V2-P101 SyncTransformsIfAutoSyncEnabled",
        "bit 14: V2-P401 Player.FBBIKUpdate",
        "bit 15: V2-P202 HealNode+BotSurgicalKit",
        "bit 16: V2-P104 MuzzleManager",
        "bit 17: V2-P107 WeaponOverHeatSystem",
        "bit 18: V2-P305 UnsafeUtility.IsArrayBlittable",
        "bit 19: V2-P309 WeatherControllerRs",
        "bit 20: V2-P306a CanvasViewChangeTrigger",
        "bit 21: V2-P108 Hideout+BetterSource+SpringMag",
        "bit 22: V2-P402 Flares.CalculateInstantBatches",
        "bit 23: V2-P203a AICoreAgent.MeasureStep",
        "bit 24: V2-P204a AIRegularTaskGroup.UpdateGroup",
        "bit 25: V2-P207a BotPathFinderCorePoints.FindPath",
        "bit 26: V2-NOP Debug.DrawRay+LootLog",
        "bit 27: V2.1-AIM FirearmController.SetAim",
        "bit 28: V2.1-DEP SimpleCC.ResolveUnityDepenetrationBug",
        "bit 29: V2.1-HS HealthControllerUpdate+Physical.Update",
        "bit 30: V2.1-MLF MalfunctionLayer.ShallUseNow",
        "bit 31: V2.2-U1 JobQueue WaitOnAddress Spin",
        "bit 32: V2.2-U2 Camera.Cull Flags AVX2",
        "bit 33: V2.5-MXR MetaXRAcousticGeometry.LateUpdate",
        "bit 34: V2.5-IK SceneIk Direct Writeback",
        "bit 35: V2.5-LTC LightManager::CullLights",
        "bit 36: V2.5-OLD LODGroupManager PiP Optic Cache",
        "bit 37: V2.5-VP Player.VisualPass+PropUpdate",
        "bit 38: V2.6-STL JobQueue::Steal Spin Limit",
        "bit 39: V3.0-KIN MovementContext.AnimatorStatesLateUpdate Kinematic Proxy",
        "bit 40: V3.0-ARM Player.ArmsLateUpdate T3 10Hz Delta-Accumulated",
        "bit 41: V3.0-MCB Persistent Rust Multi-Core Brain Worker Pool",
        "bit 42: V3.1-MLD MainCamera LODGroupManager Private-Snapshot Cache",
        "bit 43: V3.2-RAY Zero-Bridge AI Vision/Cover 8-Core Async Batch Raycast Consumer"
    };

    internal const byte SkipFlagVisual = 1 << 0;
    internal const byte SkipFlagProp = 1 << 1;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong InitDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetFlagsDelegate(ulong flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ProbeLightDelegate(byte enable);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetRaidStateDelegate(byte inRaid, IntPtr mainPlayerPtr, IntPtr mainPlayerCcPtr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetFrameIndexDelegate(ulong frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetBsgParamsDelegate(uint hostilityIntervalMs, uint groundMaxAgeMs);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetU32Delegate(uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetU8Delegate(byte value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetPtrDelegate(IntPtr ptr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ClearPlayerFlagDelegate(IntPtr ptr, byte flag);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte RegisterFnDelegate(IntPtr fnAddr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SyncPtrTableDelegate(IntPtr ptr, uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void VoidDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GetStatsDelegate(out NativeStatsSnapshot stats);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GetInitDiagDelegate(out IntPtr upBase, out IntPtr gaBase, out IntPtr upSlab, out IntPtr gaSlab);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint GetU32Delegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetFrameTimeDelegate(float gameTime, float dt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetMainLodParamsDelegate(float moveMeters, uint maxAgeMs);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void McConfigureDelegate(uint workers, uint intervalMs, uint t3KinStride);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void McDispatchDelegate(IntPtr bots, uint botCount, IntPtr humans, uint humanCount, float gameTime, float dt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint McReadWithAgeDelegate(IntPtr outBuf, uint maxCount, ulong maxAgeFrames);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint DrainPtrTableDelegate(IntPtr outBuf, uint maxCount);

    private static IntPtr _libHandle;
    private static InitDelegate _fnInit;
    private static SetFlagsDelegate _fnSetFlags;
    private static ProbeLightDelegate _fnProbeLight;
    private static SetRaidStateDelegate _fnSetRaidState;
    private static SetFrameIndexDelegate _fnSetFrameIndex;
    private static SetBsgParamsDelegate _fnSetBsgParams;
    private static SetU32Delegate _fnSetSpinUs;
    private static SetU8Delegate _fnSetOpticActive;
    private static SetPtrDelegate _fnSetOpticCameraPtr;
    private static SetPtrDelegate _fnSetMainCameraPtr;
    private static SetMainLodParamsDelegate _fnSetMainLodParams;
    private static SetPtrDelegate _fnSetSharedNavMeshPath;
    private static RegisterFnDelegate _fnRegisterSpecMeasureStep;
    private static SyncPtrTableDelegate _fnSyncAnimTable;
    private static SyncPtrTableDelegate _fnSyncHumanPlayers;
    private static SyncPtrTableDelegate _fnSyncNonT0Players;
    private static SyncPtrTableDelegate _fnSyncT23Entities;
    private static SyncPtrTableDelegate _fnSyncVisualPropSkips;
    private static SetPtrDelegate _fnClearVisualPropSkip;
    private static ClearPlayerFlagDelegate _fnClearPlayerAnimAndArms;
    private static GetU32Delegate _fnGetAuxHookFlags;
    private static SetU8Delegate _fnSetBallisticsSyncGuard;
    private static VoidDelegate _fnMarkHostilityDirty;
    private static VoidDelegate _fnResetRaidCaches;
    private static VoidDelegate _fnResetStats;
    private static GetStatsDelegate _fnGetStats;
    private static GetInitDiagDelegate _fnGetInitDiag;
    private static VoidDelegate _fnShutdown;
    private static SetFrameTimeDelegate _fnSetFrameTime;
    private static SyncPtrTableDelegate _fnSyncT3ArmsPlayers;
    private static McConfigureDelegate _fnMcConfigure;
    private static SyncPtrTableDelegate _fnMcUploadCovers;
    private static McDispatchDelegate _fnMcDispatchFrame;
    private static McReadWithAgeDelegate _fnMcReadCoverTopK;
    private static DrainPtrTableDelegate _fnRayDrainPending;
    private static SyncPtrTableDelegate _fnRayPublishResults;

    // Strong managed root for P2-07a persistent NavMeshPath (never collected by IL2CPP GC)
    private static NavMeshPath _sharedNavMeshPath;
    internal static bool SpecializedMeasureStepAttempted { get; private set; }
    internal static bool SpecializedMeasureStepHooked { get; private set; }
    internal static bool HasBallisticsTickHook { get; private set; } = true;
    internal static bool SupportsMultiHumanExemption => _fnSyncHumanPlayers != null;

    internal static bool IsLoaded { get; private set; }
    internal static ulong InstalledMask { get; private set; }
    internal static ulong ActiveFlags { get; private set; }
    internal static string LoadError { get; private set; } = string.Empty;

    internal static bool HasBit(ulong bit) => IsLoaded && (InstalledMask & bit) != 0;
    internal static bool HasU1AnimHooks => HasBit(BitU1AnimParallel);
    internal static bool HasU3LightSig => HasBit(BitU3LightO1);
    internal static bool IsU1AnimParallelActiveNow => HasU1AnimHooks && (ActiveFlags & BitU1AnimParallel) != 0;
    internal static bool IsNativeVisualPropActiveNow => HasBit(BitV25NativeVisualProp) && (ActiveFlags & BitV25NativeVisualProp) != 0;
    internal static bool IsV3KinematicActiveNow => IsU1AnimParallelActiveNow && HasBit(BitV30KinematicProxy) && (ActiveFlags & BitV30KinematicProxy) != 0;
    internal static bool IsV3ArmsLateActiveNow => HasBit(BitV30ArmsLateThrottle) && (ActiveFlags & BitV30ArmsLateThrottle) != 0;
    internal static bool IsV3McBrainActiveNow => HasBit(BitV30McBrainPool) && (ActiveFlags & BitV30McBrainPool) != 0;
    internal static bool IsV32RayCacheActiveNow => HasBit(BitV32RayCache) && (ActiveFlags & BitV32RayCache) != 0;

    internal static bool Initialize()
    {
        if (IsLoaded) return true;

        try
        {
            string pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
            string dllPath = Path.Combine(pluginDir, NativeDllName);
            if (!File.Exists(dllPath))
            {
                LoadError = $"Missing {dllPath}";
                Plugin.LogSource.LogWarning($"[Native v2] {NativeDllName} not found at '{dllPath}'. Rust native optimizations disabled.");
                return false;
            }

            if (!NativeLibrary.TryLoad(dllPath, out _libHandle))
            {
                LoadError = $"NativeLibrary.TryLoad failed for {dllPath}";
                Plugin.LogSource.LogError($"[Native v2] Failed to load '{dllPath}'.");
                return false;
            }

            _fnInit = Bind<InitDelegate>("m4_init");
            _fnSetFlags = Bind<SetFlagsDelegate>("m4_set_flags");
            _fnProbeLight = Bind<ProbeLightDelegate>("m4_probe_and_enable_light_o1");
            _fnSetRaidState = Bind<SetRaidStateDelegate>("m4_set_raid_state");
            _fnSetFrameIndex = Bind<SetFrameIndexDelegate>("m4_set_frame_index");
            _fnSetBsgParams = Bind<SetBsgParamsDelegate>("m4_set_bsg_params");
            _fnSetSpinUs = Bind<SetU32Delegate>("m4_set_spin_us");
            _fnSetOpticActive = Bind<SetU8Delegate>("m4_set_optic_active");
            _fnSetOpticCameraPtr = TryBind<SetPtrDelegate>("m4_set_optic_camera_ptr");
            _fnSetMainCameraPtr = TryBind<SetPtrDelegate>("m4_set_main_camera_ptr");
            _fnSetMainLodParams = TryBind<SetMainLodParamsDelegate>("m4_set_main_lod_params");
            _fnSetSharedNavMeshPath = Bind<SetPtrDelegate>("m4_set_shared_navmesh_path");
            _fnRegisterSpecMeasureStep = Bind<RegisterFnDelegate>("m4_register_specialized_measure_step");
            _fnSyncAnimTable = Bind<SyncPtrTableDelegate>("m4_sync_anim_table");
            _fnSyncHumanPlayers = TryBind<SyncPtrTableDelegate>("m4_sync_human_players");
            _fnSyncNonT0Players = Bind<SyncPtrTableDelegate>("m4_sync_non_t0_players");
            _fnSyncT23Entities = Bind<SyncPtrTableDelegate>("m4_sync_t23_entities");
            _fnSyncVisualPropSkips = Bind<SyncPtrTableDelegate>("m4_sync_visual_prop_skips");
            _fnClearVisualPropSkip = Bind<SetPtrDelegate>("m4_clear_player_visual_prop_skip");
            _fnClearPlayerAnimAndArms = TryBind<ClearPlayerFlagDelegate>("m4_clear_player_anim_and_arms");
            _fnGetAuxHookFlags = TryBind<GetU32Delegate>("m4_get_aux_hook_flags");
            _fnSetBallisticsSyncGuard = TryBind<SetU8Delegate>("m4_set_ballistics_sync_guard");
            _fnMarkHostilityDirty = Bind<VoidDelegate>("m4_mark_hostility_dirty");
            _fnResetRaidCaches = Bind<VoidDelegate>("m4_reset_raid_caches");
            _fnResetStats = Bind<VoidDelegate>("m4_reset_stats");
            _fnGetStats = Bind<GetStatsDelegate>("m4_get_stats");
            _fnGetInitDiag = Bind<GetInitDiagDelegate>("m4_get_init_diag");
            _fnShutdown = Bind<VoidDelegate>("m4_shutdown");
            _fnSetFrameTime = TryBind<SetFrameTimeDelegate>("m4_set_frame_time");
            _fnSyncT3ArmsPlayers = TryBind<SyncPtrTableDelegate>("m4_sync_t3_arms_players");
            _fnMcConfigure = TryBind<McConfigureDelegate>("m4_mc_configure");
            _fnMcUploadCovers = TryBind<SyncPtrTableDelegate>("m4_mc_upload_covers");
            _fnMcDispatchFrame = TryBind<McDispatchDelegate>("m4_mc_dispatch_frame");
            _fnMcReadCoverTopK = TryBind<McReadWithAgeDelegate>("m4_mc_read_cover_topk");
            _fnRayDrainPending = TryBind<DrainPtrTableDelegate>("m4_ray_drain_pending");
            _fnRayPublishResults = TryBind<SyncPtrTableDelegate>("m4_ray_publish_results");

            InstalledMask = _fnInit();
            IsLoaded = true;
            HasBallisticsTickHook = _fnGetAuxHookFlags == null || ((_fnGetAuxHookFlags() & 1u) != 0);

            _fnGetInitDiag(out IntPtr upBase, out IntPtr gaBase, out IntPtr upSlab, out IntPtr gaSlab);
            int installedBits = System.Numerics.BitOperations.PopCount(InstalledMask);
            Plugin.LogSource.LogInfo(
                $"[Native v{Plugin.PluginVersion}] Loaded {NativeDllName} cleanly | InstalledMask=0x{InstalledMask:X10} ({installedBits}/{TotalExpectedHookBits} hooks verified, BallisticsHook={HasBallisticsTickHook}, MultiHumanExemption={SupportsMultiHumanExemption}) | UP=0x{upBase.ToInt64():X}(slab=0x{upSlab.ToInt64():X}) GA=0x{gaBase.ToInt64():X}(slab=0x{gaSlab.ToInt64():X})");

            if (installedBits < TotalExpectedHookBits)
            {
                string missingList = FormatMissingHooks(InstalledMask);
                bool knownSainYield = installedBits == TotalExpectedHookBits - 1 &&
                                      Plugin.SainDetected &&
                                      !HasBit(BitG1bPoseConverge);
                if (knownSainYield)
                {
                    Plugin.LogSource.LogInfo(
                        $"[Native v{Plugin.PluginVersion}] [Coexistence] SAIN coexistence active ({installedBits}/{TotalExpectedHookBits}): cleanly yielded [{missingList}].");
                }
                else if (Plugin.SainDetected || Plugin.FikaCoreDetected || Plugin.IsHeadlessProcess)
                {
                    Plugin.LogSource.LogWarning(
                        $"[Native v{Plugin.PluginVersion}] [Coexistence] Partial hook attach ({installedBits}/{TotalExpectedHookBits}) with SAIN={Plugin.SainDetected}/FikaCore={Plugin.FikaCoreDetected}/Headless={Plugin.IsHeadlessProcess} | Yielded/Unattached: [{missingList}]");
                }
                else
                {
                    Plugin.LogSource.LogWarning(
                        $"[Native v{Plugin.PluginVersion}] Partial hook attach ({installedBits}/{TotalExpectedHookBits})! Unattached: [{missingList}] | Check UP/GA slab addresses above.");
                }
            }

            if (!HasBallisticsTickHook)
            {
                Plugin.LogSource.LogInfo(
                    $"[Native v{Plugin.PluginVersion}] [Coexistence] GameWorld.BallisticsTick prologue already patched by another mod; C# Harmony fallback guard will maintain P1-01 0-frame ballistics sync.");
            }

            ApplyCurrentPolicy("Init");
            return true;
        }
        catch (Exception ex)
        {
            LoadError = $"{ex.GetType().Name}: {ex.Message}";
            Plugin.LogSource.LogError($"[Native v2] Initialization exception: {LoadError}");
            IsLoaded = false;
            return false;
        }
    }

    private static T Bind<T>(string exportName) where T : Delegate
    {
        IntPtr proc = NativeLibrary.GetExport(_libHandle, exportName);
        return Marshal.GetDelegateForFunctionPointer<T>(proc);
    }

    private static T TryBind<T>(string exportName) where T : Delegate
    {
        return NativeLibrary.TryGetExport(_libHandle, exportName, out IntPtr proc)
            ? Marshal.GetDelegateForFunctionPointer<T>(proc)
            : null;
    }

    private static string FormatMissingHooks(ulong installedMask)
    {
        var missing = new System.Collections.Generic.List<string>(8);
        for (int b = 0; b < HookBitLabels.Length; b++)
        {
            if ((installedMask & (1UL << b)) == 0)
            {
                missing.Add(HookBitLabels[b]);
            }
        }
        return string.Join(", ", missing);
    }

    internal static void ApplyCurrentPolicy(string reason)
    {
        if (!IsLoaded) return;

        ulong flags = 0;
        uint hostilityMs = 0;
        uint groundAgeMs = (uint)Math.Clamp(ModConfig.M4G1aGroundCacheMaxAgeMs.Value, 15, 200);
        bool headless = Plugin.IsHeadlessModeActive;

        if (!headless && ModConfig.IsM1cActive && ModConfig.V25NativeVisualProp.Value && HasBit(BitV25NativeVisualProp))
        {
            flags |= BitV25NativeVisualProp;
        }

        if (ModConfig.IsM4Active)
        {
            if (!headless && ModConfig.M4U1AnimParallel.Value && HasBit(BitU1AnimParallel)) flags |= BitU1AnimParallel;
            if (ModConfig.M4U2JobQueueTso.Value && HasBit(BitU2JobQueueTso)) flags |= BitU2JobQueueTso;
            if (!headless && ModConfig.M4U3LightO1.Value && HasBit(BitU3LightO1)) flags |= BitU3LightO1;
            if (!headless && ModConfig.M4U4LodAvx2.Value && HasBit(BitU4LodAvx2)) flags |= BitU4LodAvx2;
            if (ModConfig.M4G1aGroundRayCache.Value && HasBit(BitG1aGroundRay)) flags |= BitG1aGroundRay;
            if (ModConfig.M4G1bPoseConverge.Value && HasBit(BitG1bPoseConverge)) flags |= BitG1bPoseConverge;
            if (ModConfig.M4G1cHostilityRust.Value && HasBit(BitG1cHostility))
            {
                flags |= BitG1cHostility;
                hostilityMs = (uint)Math.Clamp(ModConfig.M4G1cHostilityIntervalMs.Value, 0, 2000);
            }
        }

        if (ModConfig.IsV2Active)
        {
            if (ModConfig.V2P102CcGrounded.Value && HasBit(BitP102CcGrounded)) flags |= BitP102CcGrounded;
            if (!headless && ModConfig.V2P301Clouds10Hz.Value && HasBit(BitP301Clouds10Hz)) flags |= BitP301Clouds10Hz;
            if (!headless && ModConfig.V2P103AudioCullPos.Value && HasBit(BitP103AudioCullPos)) flags |= BitP103AudioCullPos;
            if (!headless && ModConfig.V2P303Scope6mCull.Value && HasBit(BitP303Scope6mCull)) flags |= BitP303Scope6mCull;
            if (ModConfig.V2P105PhysicsRust.Value && HasBit(BitP105PhysicsRust)) flags |= BitP105PhysicsRust;
            if (ModConfig.V2P201CanStandFoliage.Value && HasBit(BitP201CanStandFoliage)) flags |= BitP201CanStandFoliage;
            if (ModConfig.V2P101SyncCoalesce.Value && HasBit(BitP101SyncCoalesce)) flags |= BitP101SyncCoalesce;
            if (!headless && ModConfig.V2P401FbbikFarSkip.Value && HasBit(BitP401FbbikFarSkip)) flags |= BitP401FbbikFarSkip;
            if (ModConfig.V2P202HealLogFix.Value && HasBit(BitP202HealLogFix)) flags |= BitP202HealLogFix;
            if (!headless && ModConfig.V2P104MuzzleCool.Value && HasBit(BitP104MuzzleCool)) flags |= BitP104MuzzleCool;
            if (!headless && ModConfig.V2P107OverheatCold.Value && HasBit(BitP107OverheatCold)) flags |= BitP107OverheatCold;
            if (ModConfig.V2P305BlittableCache.Value && HasBit(BitP305BlittableCache)) flags |= BitP305BlittableCache;
            if (!headless && ModConfig.V2P309Weather10Hz.Value && HasBit(BitP309Weather10Hz)) flags |= BitP309Weather10Hz;
            if (!headless && ModConfig.V2P306aSoftMask5Hz.Value && HasBit(BitP306aSoftMask5Hz)) flags |= BitP306aSoftMask5Hz;
            if (!headless && ModConfig.V2P108MiscCleanup.Value && HasBit(BitP108MiscCleanup)) flags |= BitP108MiscCleanup;
            if (!headless && ModConfig.V2P402FlaresBatch.Value && HasBit(BitP402FlaresBatch)) flags |= BitP402FlaresBatch;
            if (ModConfig.V2P203aMeasureStep.Value && HasBit(BitP203aMeasureStep)) flags |= BitP203aMeasureStep;
            if (ModConfig.V2P204aAiTaskNoAlloc.Value && HasBit(BitP204aAiTaskNoAlloc)) flags |= BitP204aAiTaskNoAlloc;
            if (ModConfig.V2P207aNavMeshReuse.Value && HasBit(BitP207aNavMeshReuse)) flags |= BitP207aNavMeshReuse;
            if (ModConfig.V2DebugSpamNop.Value && HasBit(BitDebugSpamNop)) flags |= BitDebugSpamNop;
            if (ModConfig.V21SetAimDedup.Value && HasBit(BitV21SetAimDedup)) flags |= BitV21SetAimDedup;
            if (ModConfig.V21FarDepenetrationSkip.Value && HasBit(BitV21FarDepenetrationSkip)) flags |= BitV21FarDepenetrationSkip;
            if (ModConfig.V21FarHealthStamina4Hz.Value && HasBit(BitV21FarHealthStamina4Hz)) flags |= BitV21FarHealthStamina4Hz;
            if (ModConfig.V21MalfunctionCache.Value && HasBit(BitV21MalfunctionCache)) flags |= BitV21MalfunctionCache;
            if (ModConfig.V22JobQueueSpin.Value && HasBit(BitV22JobQueueSpin)) flags |= BitV22JobQueueSpin;
            if (ModConfig.V26JobQueueStealSpinPatch.Value && HasBit(BitV26JobQueueStealSpin)) flags |= BitV26JobQueueStealSpin;
            if (!headless && ModConfig.V22CullFlagsAvx2.Value && HasBit(BitV22CullFlagsAvx2)) flags |= BitV22CullFlagsAvx2;
            if (!headless && ModConfig.V25MetaXrStaticThrottle.Value && HasBit(BitV25MetaXrStatic)) flags |= BitV25MetaXrStatic;
            if (!headless && ModConfig.V25P401SceneIkDirect.Value && HasBit(BitV25SceneIkDirect)) flags |= BitV25SceneIkDirect;
            if (!headless && ModConfig.V25LightCullOpt.Value && HasBit(BitV25LightCullOpt)) flags |= BitV25LightCullOpt;
            if (!headless && ModConfig.V25OpticLodCache.Value && HasBit(BitV25OpticLodCache)) flags |= BitV25OpticLodCache;
        }

        if (ModConfig.IsV3Active)
        {
            if (!headless && ModConfig.V3KinematicLocomotion.Value && (flags & BitU1AnimParallel) != 0 && HasBit(BitV30KinematicProxy)) flags |= BitV30KinematicProxy;
            if (!headless && ModConfig.V3FarArmsLateThrottle.Value && HasBit(BitV30ArmsLateThrottle)) flags |= BitV30ArmsLateThrottle;
            if (ModConfig.V3MultiCoreBrainPool.Value && HasBit(BitV30McBrainPool)) flags |= BitV30McBrainPool;
            if (!headless && ModConfig.V31MainLodCache.Value && HasBit(BitV31MainLodCache)) flags |= BitV31MainLodCache;
            if (!headless && ModConfig.V3AsyncBatchRaycast.Value && ModConfig.V32RayCacheConsumer.Value && HasBit(BitV32RayCache)) flags |= BitV32RayCache;
        }

        uint spinUs = (uint)Math.Clamp(ModConfig.V25JobQueueSpinUs.Value, 0, 100);
        uint mcWorkers = (uint)Math.Clamp(ModConfig.V3BrainWorkerCount.Value, 1, 6);
        uint mcIntervalMs = (uint)Math.Clamp(ModConfig.V3BrainIntervalMs.Value, 0, 250);
        uint t3KinStride = (uint)Math.Clamp(ModConfig.V3T3KinematicStride.Value, 1, 6);
        float mainLodMove = Math.Clamp(ModConfig.V31MainLodMoveMeters.Value, 0.05f, 1.50f);
        uint mainLodAgeMs = (uint)Math.Clamp(ModConfig.V31MainLodMaxAgeMs.Value, 16, 150);
        _fnSetBsgParams(hostilityMs, groundAgeMs);
        _fnSetSpinUs?.Invoke(spinUs);
        _fnMcConfigure?.Invoke(mcWorkers, mcIntervalMs, t3KinStride);
        _fnSetMainLodParams?.Invoke(mainLodMove, mainLodAgeMs);
        _fnSetFlags(flags);
        ActiveFlags = flags;

        if (!headless && (flags & BitU3LightO1) != 0 && RaidContext.IsInRaid)
        {
            TryProbeAndEnableLightO1(reason);
        }

        int activeCount = System.Numerics.BitOperations.PopCount(flags);
        Plugin.LogSource.LogInfo(
            $"[Native v2] Policy applied ({reason}) | Mode={(headless ? "Headless" : "Client")} | Stage={ModConfig.M1Stage.Value} | Flags=0x{flags:X10} ({activeCount} active, HostMs={hostilityMs}, GndMs={groundAgeMs}, SpinUs={spinUs})");
    }

    /// <summary>
    /// Allocates persistent Unity NavMeshPath on Main Thread for P2-07a zero-alloc pathfinding reuse.
    /// </summary>
    internal static void EnsureV2RaidResources()
    {
        if (!IsLoaded) return;
        try
        {
            if (_sharedNavMeshPath == null || _sharedNavMeshPath.Pointer == IntPtr.Zero)
            {
                _sharedNavMeshPath = new NavMeshPath();
                _fnSetSharedNavMeshPath?.Invoke(_sharedNavMeshPath.Pointer);
                Plugin.LogSource.LogInfo($"[Native v2 P2-07a] Registered persistent NavMeshPath (0x{_sharedNavMeshPath.Pointer.ToInt64():X}) for zero-alloc FindPath.");
            }
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[Native v2 P2-07a] Failed to allocate persistent NavMeshPath: {ex.Message}");
        }
    }

    /// <summary>
    /// Dynamically discovers the native methodPointer of `AICoreAgent&lt;BotLogicDecision&gt;.MeasureStep` from a live
    /// bot's Brain.Agent IL2CPP class metadata and registers it with Rust P2-03a (in addition to the shared generic).
    /// </summary>
    internal static void TryRegisterSpecializedMeasureStep(IntPtr agentObjectPtr)
    {
        if (!IsLoaded || SpecializedMeasureStepAttempted || agentObjectPtr == IntPtr.Zero) return;
        SpecializedMeasureStepAttempted = true;

        try
        {
            IntPtr klass = IL2CPP.il2cpp_object_get_class(agentObjectPtr);
            IntPtr methodInfo = IntPtr.Zero;
            IntPtr cur = klass;
            for (int depth = 0; depth < 6 && cur != IntPtr.Zero && methodInfo == IntPtr.Zero; depth++)
            {
                methodInfo = IL2CPP.il2cpp_class_get_method_from_name(cur, "MeasureStep", 2);
                if (methodInfo == IntPtr.Zero)
                {
                    cur = IL2CPP.il2cpp_class_get_parent(cur);
                }
            }

            if (methodInfo == IntPtr.Zero)
            {
                Plugin.LogSource.LogInfo($"[Native v2 P2-03a] MeasureStep(2) not found on agent class 0x{klass.ToInt64():X} (using shared generic hook).");
                return;
            }

            // Il2CppMethodInfo.methodPointer is always at offset +0x00
            IntPtr fnPtr = Marshal.ReadIntPtr(methodInfo, 0);
            if (fnPtr == IntPtr.Zero) return;

            byte ok = _fnRegisterSpecMeasureStep(fnPtr);
            SpecializedMeasureStepHooked = ok != 0;
            Plugin.LogSource.LogInfo(
                $"[Native v2 P2-03a] Specialized AICoreAgent<BotLogicDecision>.MeasureStep @ 0x{fnPtr.ToInt64():X} -> hooked={SpecializedMeasureStepHooked}");
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogInfo($"[Native v2 P2-03a] Specialized MeasureStep lookup skipped: {ex.Message}");
        }
    }

    internal static void TryProbeAndEnableLightO1(string reason)
    {
        if (!IsLoaded || !HasU3LightSig) return;
        bool want = ModConfig.IsM4Active && ModConfig.M4U3LightO1.Value;
        int rc = _fnProbeLight(want ? (byte)1 : (byte)0);
        var st = GetStats();
        Plugin.LogSource.LogInfo(
            $"[M4-U3 LightO1] Probe({reason}, want={want}) rc={rc} | listCount={st.U3ListCount} denseCount={st.U3DenseCount} verified={st.U3Verified != 0} patched={st.U3Patched != 0}");
    }

    internal static void RestoreLightO1ForMenu()
    {
        if (!IsLoaded || !HasU3LightSig) return;
        _fnProbeLight(0);
    }

    internal static void SetRaidState(bool inRaid, IntPtr mainPlayerPtr, IntPtr mainPlayerCcPtr)
    {
        if (IsLoaded) _fnSetRaidState?.Invoke(inRaid ? (byte)1 : (byte)0, mainPlayerPtr, mainPlayerCcPtr);
    }

    internal static void SetFrameIndex(ulong frame)
    {
        if (IsLoaded) _fnSetFrameIndex?.Invoke(frame);
    }

    internal static void SetFrameTime(float gameTime, float dt)
    {
        if (IsLoaded) _fnSetFrameTime?.Invoke(gameTime, dt);
    }

    internal static unsafe void SyncT3ArmsPlayers(IntPtr[] buffer, int count)
    {
        if (!IsLoaded || _fnSyncT3ArmsPlayers == null) return;
        if (count <= 0 || buffer == null)
        {
            _fnSyncT3ArmsPlayers(IntPtr.Zero, 0);
            return;
        }
        fixed (IntPtr* ptr = buffer)
        {
            _fnSyncT3ArmsPlayers((IntPtr)ptr, (uint)count);
        }
    }

    internal static unsafe bool McUploadCovers(NativeStaticCoverPoint[] covers, int count)
    {
        if (!IsLoaded || _fnMcUploadCovers == null) return false;
        if (count <= 0 || covers == null)
        {
            _fnMcUploadCovers(IntPtr.Zero, 0);
            return false;
        }
        fixed (NativeStaticCoverPoint* ptr = covers)
        {
            _fnMcUploadCovers((IntPtr)ptr, (uint)count);
        }
        return true;
    }

    internal static unsafe void McDispatchFrame(
        NativeMcBotInput[] bots,
        int botCount,
        IntPtr[] humans,
        int humanCount,
        float gameTime,
        float dt)
    {
        if (!IsLoaded || _fnMcDispatchFrame == null) return;
        if (botCount <= 0 || bots == null) return;
        fixed (NativeMcBotInput* bPtr = bots)
        fixed (IntPtr* hPtr = humans)
        {
            _fnMcDispatchFrame((IntPtr)bPtr, (uint)botCount, humanCount > 0 ? (IntPtr)hPtr : IntPtr.Zero, (uint)Math.Max(0, humanCount), gameTime, dt);
        }
    }

    internal static unsafe int McReadCoverTopK(NativeBotCoverTopK[] outBuf, int maxCount, ulong maxAgeFrames)
    {
        if (!IsLoaded || _fnMcReadCoverTopK == null || outBuf == null || maxCount <= 0) return 0;
        fixed (NativeBotCoverTopK* ptr = outBuf)
        {
            return (int)_fnMcReadCoverTopK((IntPtr)ptr, (uint)maxCount, maxAgeFrames);
        }
    }

    internal static void SetOpticActive(bool active)
    {
        if (IsLoaded) _fnSetOpticActive?.Invoke(active ? (byte)1 : (byte)0);
    }

    internal static void SetOpticCameraPtr(IntPtr nativeCamPtr)
    {
        if (IsLoaded) _fnSetOpticCameraPtr?.Invoke(nativeCamPtr);
    }

    internal static void SetMainCameraPtr(IntPtr nativeCamPtr)
    {
        if (IsLoaded) _fnSetMainCameraPtr?.Invoke(nativeCamPtr);
    }

    internal static void SetBallisticsSyncGuard(bool active)
    {
        if (IsLoaded) _fnSetBallisticsSyncGuard?.Invoke(active ? (byte)1 : (byte)0);
    }

    internal static unsafe void SyncHumanPlayers(NativeHumanEntityInput[] buffer, int count)
    {
        if (!IsLoaded || _fnSyncHumanPlayers == null) return;
        if (count <= 0 || buffer == null)
        {
            _fnSyncHumanPlayers(IntPtr.Zero, 0);
            return;
        }

        fixed (NativeHumanEntityInput* ptr = buffer)
        {
            _fnSyncHumanPlayers((IntPtr)ptr, (uint)count);
        }
    }

    internal static unsafe void SyncAnimTable(NativeAnimThrottleInput[] buffer, int count)
    {
        if (!IsLoaded || _fnSyncAnimTable == null) return;
        if (count <= 0 || buffer == null)
        {
            _fnSyncAnimTable(IntPtr.Zero, 0);
            return;
        }

        fixed (NativeAnimThrottleInput* ptr = buffer)
        {
            _fnSyncAnimTable((IntPtr)ptr, (uint)count);
        }
    }

    internal static unsafe void SyncNonT0Players(IntPtr[] buffer, int count)
    {
        if (!IsLoaded || _fnSyncNonT0Players == null) return;
        if (count <= 0 || buffer == null)
        {
            _fnSyncNonT0Players(IntPtr.Zero, 0);
            return;
        }

        fixed (IntPtr* ptr = buffer)
        {
            _fnSyncNonT0Players((IntPtr)ptr, (uint)count);
        }
    }

    internal static unsafe void SyncT23Entities(NativeT23EntityInput[] buffer, int count)
    {
        if (!IsLoaded || _fnSyncT23Entities == null) return;
        if (count <= 0 || buffer == null)
        {
            _fnSyncT23Entities(IntPtr.Zero, 0);
            return;
        }

        fixed (NativeT23EntityInput* ptr = buffer)
        {
            _fnSyncT23Entities((IntPtr)ptr, (uint)count);
        }
    }

    internal static unsafe void SyncVisualPropSkips(NativeVisualPropSkipInput[] buffer, int count)
    {
        if (!IsLoaded || _fnSyncVisualPropSkips == null) return;
        if (count <= 0 || buffer == null)
        {
            _fnSyncVisualPropSkips(IntPtr.Zero, 0);
            return;
        }

        fixed (NativeVisualPropSkipInput* ptr = buffer)
        {
            _fnSyncVisualPropSkips((IntPtr)ptr, (uint)count);
        }
    }

    internal static void ClearVisualPropSkip(IntPtr playerPtr)
    {
        if (IsLoaded && playerPtr != IntPtr.Zero)
        {
            _fnClearVisualPropSkip?.Invoke(playerPtr);
        }
    }

    internal static void ClearPlayerAnimAndArms(IntPtr playerPtr, bool isDead)
    {
        if (IsLoaded && playerPtr != IntPtr.Zero)
        {
            _fnClearPlayerAnimAndArms?.Invoke(playerPtr, isDead ? (byte)1 : (byte)0);
        }
    }

    internal static unsafe int RayDrainPending(NativePendingRay[] outBuf, int maxCount)
    {
        if (!IsLoaded || _fnRayDrainPending == null || outBuf == null || maxCount <= 0) return 0;
        fixed (NativePendingRay* p = outBuf)
        {
            return (int)_fnRayDrainPending((IntPtr)p, (uint)Math.Min(maxCount, outBuf.Length));
        }
    }

    internal static unsafe void RayPublishResults(NativeBatchRayResult[] results, int count)
    {
        if (!IsLoaded || _fnRayPublishResults == null || results == null || count <= 0) return;
        fixed (NativeBatchRayResult* p = results)
        {
            _fnRayPublishResults((IntPtr)p, (uint)Math.Min(count, results.Length));
        }
    }

    internal static void MarkHostilityDirty()
    {
        if (IsLoaded) _fnMarkHostilityDirty?.Invoke();
    }

    internal static void ResetRaidCaches()
    {
        if (IsLoaded) _fnResetRaidCaches?.Invoke();
    }

    internal static void ResetStats()
    {
        if (IsLoaded) _fnResetStats?.Invoke();
    }

    internal static NativeStatsSnapshot GetStats()
    {
        if (!IsLoaded || _fnGetStats == null) return default;
        _fnGetStats(out var snap);
        return snap;
    }

    internal static void Shutdown()
    {
        if (!IsLoaded) return;
        try
        {
            _fnSetSharedNavMeshPath?.Invoke(IntPtr.Zero);
            _fnShutdown?.Invoke();
            _sharedNavMeshPath = null;
            ActiveFlags = 0;
            IsLoaded = false;
            Plugin.LogSource.LogInfo("[Native v2] All Rust inline hooks, mid-stubs & atomic patches cleanly restored.");
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[Native v2] Shutdown warning: {ex.Message}");
        }
    }

    internal static string BuildHudStatusLine()
    {
        if (!IsLoaded)
        {
            return $"Rust v2: NOT LOADED ({LoadError})";
        }

        var s = GetStats();
        double gndPct = s.G1aGroundTotal > 0 ? s.G1aGroundHits * 100.0 / s.G1aGroundTotal : 0.0;
        double hostPct = s.G1cHostilityTotal > 0 ? s.G1cHostilitySkipped * 100.0 / s.G1cHostilityTotal : 0.0;
        ulong animTot = s.U1AnimSkipped + s.U1AnimStepped;
        double animSkipPct = animTot > 0 ? s.U1AnimSkipped * 100.0 / animTot : 0.0;
        string u2 = s.U2Patched != 0 ? "ON" : "off";
        string u3 = s.U3Patched != 0 ? $"O(1):{s.U3DenseCount}" : "off";
        string u4 = (ActiveFlags & BitU4LodAvx2) != 0 ? $"AVX2({s.U4LodBatches})" : "off";

        return $"M4: U1Skip={animSkipPct:F0}% U2={u2} U3={u3} U4={u4} | Gnd={gndPct:F0}% PoseS={s.G1bPoseSnapped} Host={hostPct:F0}%";
    }

    internal static string BuildV2HudStatusLine()
    {
        if (!IsLoaded) return string.Empty;
        var s = GetStats();
        double syncPct = s.P101SyncTotal > 0 ? s.P101SyncSkipped * 100.0 / s.P101SyncTotal : 0.0;
        ulong spinTot = s.V22SpinWakes + s.V22SpinSleeps;
        double spinHit = spinTot > 0 ? s.V22SpinWakes * 100.0 / spinTot : 0.0;
        string stl = (ActiveFlags & BitV26JobQueueStealSpin) != 0 ? "0x7F" : "0x0A";
        string mlodPart = (ActiveFlags & BitV31MainLodCache) != 0 || s.V31MainLodSkipped > 0
            ? $" MLod={s.V31MainLodSkipped}/{s.V31MainLodMissMove}+{s.V31MainLodMissFade}f"
            : string.Empty;
        return $"V2: Sync={syncPct:F0}% CC={s.P102CcRaySkipped} Phy={s.P105ExtHits + s.P105CcHits} | Spin={ModConfig.V25JobQueueSpinUs.Value}us/{stl}({spinHit:F0}%,{s.V26SpinTotalUs / 1000.0:F0}ms) | MXR={s.V25MetaXrSkipped} IK={s.V25SceneIkDirect} LtC={s.V25LightCacheHits}/{s.V25LightFastPasses} OLod={s.V25OpticLodSkipped}{mlodPart}";
    }

    internal static string BuildV3HudStatusLine()
    {
        if (!IsLoaded || !ModConfig.IsV3Active) return string.Empty;
        var s = GetStats();
        return $"V3-MC: Kin={s.V30KinSteps}(Def:{s.V30KinDeferred}/Idle:{s.V30KinSkippedIdle}) ArmsSkip={s.V30ArmsLateSkipped} | RayOcc={BodyLod.BodyLodController.CountRayOccluded} | Ray8C={MultiCore.AsyncBatchRaycastPool.TotalRaysScheduled}({MultiCore.AsyncBatchRaycastPool.LastBatchRayCount}/f,Hit:{s.V32RayVisionHits}v+{s.V32RayCoverHits}c/Pub:{s.V32RayBatchPublished}) | Pool(W={ModConfig.V3BrainWorkerCount.Value} Pack={s.V30McPackUs}us Work={s.V30McWorkUs}us Cov={s.V30McCoverScored}/Fast:{MultiCore.MultiCoreCoverPatches.FastPathHits})";
    }
}
