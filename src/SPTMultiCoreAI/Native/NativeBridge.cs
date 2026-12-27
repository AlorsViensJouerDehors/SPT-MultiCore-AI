using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using SPTMultiCoreAI.Core;
using UnityEngine.AI;

namespace SPTMultiCoreAI.Native;

[StructLayout(LayoutKind.Sequential)]
internal struct NativeAnimThrottleInput
{
    public IntPtr AnimatorPtr;
    public float SpeedScale;
    public byte ShouldRun;
    private byte _pad0;
    private byte _pad1;
    private byte _pad2;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeT23EntityInput
{
    public IntPtr PlayerPtr;
    public IntPtr CcPtr;
    public IntPtr PhysicalPtr;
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
    private delegate byte RegisterFnDelegate(IntPtr fnAddr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SyncPtrTableDelegate(IntPtr ptr, uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void VoidDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GetStatsDelegate(out NativeStatsSnapshot stats);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GetInitDiagDelegate(out IntPtr upBase, out IntPtr gaBase, out IntPtr upSlab, out IntPtr gaSlab);

    private static IntPtr _libHandle;
    private static InitDelegate _fnInit;
    private static SetFlagsDelegate _fnSetFlags;
    private static ProbeLightDelegate _fnProbeLight;
    private static SetRaidStateDelegate _fnSetRaidState;
    private static SetFrameIndexDelegate _fnSetFrameIndex;
    private static SetBsgParamsDelegate _fnSetBsgParams;
    private static SetU32Delegate _fnSetSpinUs;
    private static SetU8Delegate _fnSetOpticActive;
    private static SetPtrDelegate _fnSetSharedNavMeshPath;
    private static RegisterFnDelegate _fnRegisterSpecMeasureStep;
    private static SyncPtrTableDelegate _fnSyncAnimTable;
    private static SyncPtrTableDelegate _fnSyncNonT0Players;
    private static SyncPtrTableDelegate _fnSyncT23Entities;
    private static SyncPtrTableDelegate _fnSyncVisualPropSkips;
    private static SetPtrDelegate _fnClearVisualPropSkip;
    private static VoidDelegate _fnMarkHostilityDirty;
    private static VoidDelegate _fnResetRaidCaches;
    private static VoidDelegate _fnResetStats;
    private static GetStatsDelegate _fnGetStats;
    private static GetInitDiagDelegate _fnGetInitDiag;
    private static VoidDelegate _fnShutdown;

    // Strong managed root for P2-07a persistent NavMeshPath (never collected by IL2CPP GC)
    private static NavMeshPath _sharedNavMeshPath;
    internal static bool SpecializedMeasureStepAttempted { get; private set; }
    internal static bool SpecializedMeasureStepHooked { get; private set; }

    internal static bool IsLoaded { get; private set; }
    internal static ulong InstalledMask { get; private set; }
    internal static ulong ActiveFlags { get; private set; }
    internal static string LoadError { get; private set; } = string.Empty;

    internal static bool HasBit(ulong bit) => IsLoaded && (InstalledMask & bit) != 0;
    internal static bool HasU1AnimHooks => HasBit(BitU1AnimParallel);
    internal static bool HasU3LightSig => HasBit(BitU3LightO1);
    internal static bool IsU1AnimParallelActiveNow => HasU1AnimHooks && (ActiveFlags & BitU1AnimParallel) != 0;
    internal static bool IsNativeVisualPropActiveNow => HasBit(BitV25NativeVisualProp) && (ActiveFlags & BitV25NativeVisualProp) != 0;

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
            _fnSetSharedNavMeshPath = Bind<SetPtrDelegate>("m4_set_shared_navmesh_path");
            _fnRegisterSpecMeasureStep = Bind<RegisterFnDelegate>("m4_register_specialized_measure_step");
            _fnSyncAnimTable = Bind<SyncPtrTableDelegate>("m4_sync_anim_table");
            _fnSyncNonT0Players = Bind<SyncPtrTableDelegate>("m4_sync_non_t0_players");
            _fnSyncT23Entities = Bind<SyncPtrTableDelegate>("m4_sync_t23_entities");
            _fnSyncVisualPropSkips = Bind<SyncPtrTableDelegate>("m4_sync_visual_prop_skips");
            _fnClearVisualPropSkip = Bind<SetPtrDelegate>("m4_clear_player_visual_prop_skip");
            _fnMarkHostilityDirty = Bind<VoidDelegate>("m4_mark_hostility_dirty");
            _fnResetRaidCaches = Bind<VoidDelegate>("m4_reset_raid_caches");
            _fnResetStats = Bind<VoidDelegate>("m4_reset_stats");
            _fnGetStats = Bind<GetStatsDelegate>("m4_get_stats");
            _fnGetInitDiag = Bind<GetInitDiagDelegate>("m4_get_init_diag");
            _fnShutdown = Bind<VoidDelegate>("m4_shutdown");

            InstalledMask = _fnInit();
            IsLoaded = true;

            _fnGetInitDiag(out IntPtr upBase, out IntPtr gaBase, out IntPtr upSlab, out IntPtr gaSlab);
            int installedBits = System.Numerics.BitOperations.PopCount(InstalledMask);
            Plugin.LogSource.LogInfo(
                $"[Native v{Plugin.PluginVersion}] Loaded {NativeDllName} cleanly | InstalledMask=0x{InstalledMask:X10} ({installedBits}/39 hooks verified) | UP=0x{upBase.ToInt64():X}(slab=0x{upSlab.ToInt64():X}) GA=0x{gaBase.ToInt64():X}(slab=0x{gaSlab.ToInt64():X})");
            if (installedBits < 39)
            {
                Plugin.LogSource.LogWarning(
                    $"[Native v{Plugin.PluginVersion}] Partial hook attach ({installedBits}/39)! Check UP/GA slab addresses above.");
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

    internal static void ApplyCurrentPolicy(string reason)
    {
        if (!IsLoaded) return;

        ulong flags = 0;
        uint hostilityMs = 0;
        uint groundAgeMs = (uint)Math.Clamp(ModConfig.M4G1aGroundCacheMaxAgeMs.Value, 15, 200);

        if (ModConfig.IsM1cActive && ModConfig.V25NativeVisualProp.Value && HasBit(BitV25NativeVisualProp))
        {
            flags |= BitV25NativeVisualProp;
        }

        if (ModConfig.IsM4Active)
        {
            if (ModConfig.M4U1AnimParallel.Value && HasBit(BitU1AnimParallel)) flags |= BitU1AnimParallel;
            if (ModConfig.M4U2JobQueueTso.Value && HasBit(BitU2JobQueueTso)) flags |= BitU2JobQueueTso;
            if (ModConfig.M4U3LightO1.Value && HasBit(BitU3LightO1)) flags |= BitU3LightO1;
            if (ModConfig.M4U4LodAvx2.Value && HasBit(BitU4LodAvx2)) flags |= BitU4LodAvx2;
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
            if (ModConfig.V2P301Clouds10Hz.Value && HasBit(BitP301Clouds10Hz)) flags |= BitP301Clouds10Hz;
            if (ModConfig.V2P103AudioCullPos.Value && HasBit(BitP103AudioCullPos)) flags |= BitP103AudioCullPos;
            if (ModConfig.V2P303Scope6mCull.Value && HasBit(BitP303Scope6mCull)) flags |= BitP303Scope6mCull;
            if (ModConfig.V2P105PhysicsRust.Value && HasBit(BitP105PhysicsRust)) flags |= BitP105PhysicsRust;
            if (ModConfig.V2P201CanStandFoliage.Value && HasBit(BitP201CanStandFoliage)) flags |= BitP201CanStandFoliage;
            if (ModConfig.V2P101SyncCoalesce.Value && HasBit(BitP101SyncCoalesce)) flags |= BitP101SyncCoalesce;
            if (ModConfig.V2P401FbbikFarSkip.Value && HasBit(BitP401FbbikFarSkip)) flags |= BitP401FbbikFarSkip;
            if (ModConfig.V2P202HealLogFix.Value && HasBit(BitP202HealLogFix)) flags |= BitP202HealLogFix;
            if (ModConfig.V2P104MuzzleCool.Value && HasBit(BitP104MuzzleCool)) flags |= BitP104MuzzleCool;
            if (ModConfig.V2P107OverheatCold.Value && HasBit(BitP107OverheatCold)) flags |= BitP107OverheatCold;
            if (ModConfig.V2P305BlittableCache.Value && HasBit(BitP305BlittableCache)) flags |= BitP305BlittableCache;
            if (ModConfig.V2P309Weather10Hz.Value && HasBit(BitP309Weather10Hz)) flags |= BitP309Weather10Hz;
            if (ModConfig.V2P306aSoftMask5Hz.Value && HasBit(BitP306aSoftMask5Hz)) flags |= BitP306aSoftMask5Hz;
            if (ModConfig.V2P108MiscCleanup.Value && HasBit(BitP108MiscCleanup)) flags |= BitP108MiscCleanup;
            if (ModConfig.V2P402FlaresBatch.Value && HasBit(BitP402FlaresBatch)) flags |= BitP402FlaresBatch;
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
            if (ModConfig.V22CullFlagsAvx2.Value && HasBit(BitV22CullFlagsAvx2)) flags |= BitV22CullFlagsAvx2;
            if (ModConfig.V25MetaXrStaticThrottle.Value && HasBit(BitV25MetaXrStatic)) flags |= BitV25MetaXrStatic;
            if (ModConfig.V25P401SceneIkDirect.Value && HasBit(BitV25SceneIkDirect)) flags |= BitV25SceneIkDirect;
            if (ModConfig.V25LightCullOpt.Value && HasBit(BitV25LightCullOpt)) flags |= BitV25LightCullOpt;
            if (ModConfig.V25OpticLodCache.Value && HasBit(BitV25OpticLodCache)) flags |= BitV25OpticLodCache;
        }

        uint spinUs = (uint)Math.Clamp(ModConfig.V25JobQueueSpinUs.Value, 0, 100);
        _fnSetBsgParams(hostilityMs, groundAgeMs);
        _fnSetSpinUs?.Invoke(spinUs);
        _fnSetFlags(flags);
        ActiveFlags = flags;

        if ((flags & BitU3LightO1) != 0 && RaidContext.IsInRaid)
        {
            TryProbeAndEnableLightO1(reason);
        }

        int activeCount = System.Numerics.BitOperations.PopCount(flags);
        Plugin.LogSource.LogInfo(
            $"[Native v2] Policy applied ({reason}) | Stage={ModConfig.M1Stage.Value} | Flags=0x{flags:X7} ({activeCount} active, HostMs={hostilityMs}, GndMs={groundAgeMs})");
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

    internal static void SetOpticActive(bool active)
    {
        if (IsLoaded) _fnSetOpticActive?.Invoke(active ? (byte)1 : (byte)0);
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
        return $"V2: Sync={syncPct:F0}% CC={s.P102CcRaySkipped} Phy={s.P105ExtHits + s.P105CcHits} | Spin={ModConfig.V25JobQueueSpinUs.Value}us/{stl}({spinHit:F0}%,{s.V26SpinTotalUs / 1000.0:F0}ms) | MXR={s.V25MetaXrSkipped} IK={s.V25SceneIkDirect} LtC={s.V25LightCacheHits}/{s.V25LightFastPasses} OLod={s.V25OpticLodSkipped}";
    }
}
