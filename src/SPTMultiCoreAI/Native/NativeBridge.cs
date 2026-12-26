using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using SPTMultiCoreAI.Core;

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
internal struct NativeStatsSnapshot
{
    public uint InstalledMask;
    public uint U2Patched;
    public uint U3Verified;
    public uint U3Patched;
    public uint U3ListCount;
    public uint U3DenseCount;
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
}

/// <summary>
/// P/Invoke bridge to SPTMultiCoreAI_Native.dll (zero-dependency Rust cdylib).
/// Manages verified UnityPlayer.dll C++ inline hooks / atomic patches and zero-bridge GameAssembly.dll hooks:
///   - M4-U1: UP!0x8EFD20 (Animator::UpdateAvatars) + UP!0x10CEAD0 (PlayableGraph::PrepareFrameJob)
///   - M4-U2: UP!0x14DC704 / UP!0x14DC901 (JobQueue::Steal redundant Load-Load lock or TSO fix)
///   - M4-U3: UP!0x143AEA3 (Camera.Cull LightManager O(1) count patch after runtime verification)
///   - M4-U4: UP!0x12E9340 (LODGroupManager::CalculateLODsJob AVX2 8-wide vectorizer)
///   - M4-G1a: GA!0x888A90 (MovementContext.GroundCollisionRaycast AI flat-floor spatial cache)
///   - M4-G1b: GA!0x1AC4C90 (BotMover.ManualUpdate pose asymptotic convergence + ceiling-block backoff)
///   - M4-G1c: GA!0x1BA5A40 (BotGroupHostility.UpdateHostilityStatusForAllPlayers zero-bridge 16Hz/4Hz)
/// </summary>
internal static class NativeBridge
{
    private const string NativeDllName = "SPTMultiCoreAI_Native.dll";

    // InstalledMask bit positions from Rust m4_init()
    private const uint MaskU1UpdateAvatars = 1u << 0;
    private const uint MaskU1PrepareFrame = 1u << 1;
    private const uint MaskU4LodAvx2 = 1u << 2;
    private const uint MaskU2JobQueueSig = 1u << 3;
    private const uint MaskU3LightLoopSig = 1u << 4;
    private const uint MaskG1aGroundRay = 1u << 5;
    private const uint MaskG1bBotMoverPose = 1u << 6;
    private const uint MaskG1cHostility = 1u << 7;

    // Runtime feature flags passed to Rust m4_set_flags()
    private const uint FlagU1AnimParallel = 1u << 0;
    private const uint FlagU2JobQueueTso = 1u << 1;
    private const uint FlagU3LightO1 = 1u << 2;
    private const uint FlagU4LodAvx2 = 1u << 3;
    private const uint FlagG1aGroundRay = 1u << 4;
    private const uint FlagG1bPoseConverge = 1u << 5;
    private const uint FlagG1cHostility = 1u << 6;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint InitDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetFlagsDelegate(uint flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ProbeLightDelegate(byte enable);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetMainPlayerDelegate(IntPtr playerPtr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetBsgParamsDelegate(uint hostilityIntervalMs, uint groundMaxAgeMs);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SyncAnimTableDelegate(IntPtr entries, uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void VoidDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GetStatsDelegate(out NativeStatsSnapshot stats);

    private static IntPtr _libHandle;
    private static InitDelegate _fnInit;
    private static SetFlagsDelegate _fnSetFlags;
    private static ProbeLightDelegate _fnProbeLight;
    private static SetMainPlayerDelegate _fnSetMainPlayer;
    private static SetBsgParamsDelegate _fnSetBsgParams;
    private static SyncAnimTableDelegate _fnSyncAnimTable;
    private static VoidDelegate _fnMarkHostilityDirty;
    private static VoidDelegate _fnResetRaidCaches;
    private static VoidDelegate _fnResetStats;
    private static GetStatsDelegate _fnGetStats;
    private static VoidDelegate _fnShutdown;

    internal static bool IsLoaded { get; private set; }
    internal static uint InstalledMask { get; private set; }
    internal static uint ActiveFlags { get; private set; }
    internal static string LoadError { get; private set; } = string.Empty;

    internal static bool HasU1AnimHooks => IsLoaded && (InstalledMask & (MaskU1UpdateAvatars | MaskU1PrepareFrame)) == (MaskU1UpdateAvatars | MaskU1PrepareFrame);
    internal static bool HasU2JobQueueSig => IsLoaded && (InstalledMask & MaskU2JobQueueSig) != 0;
    internal static bool HasU3LightSig => IsLoaded && (InstalledMask & MaskU3LightLoopSig) != 0;
    internal static bool HasU4LodAvx2Hook => IsLoaded && (InstalledMask & MaskU4LodAvx2) != 0;
    internal static bool HasG1aGroundHook => IsLoaded && (InstalledMask & MaskG1aGroundRay) != 0;
    internal static bool HasG1bPoseHook => IsLoaded && (InstalledMask & MaskG1bBotMoverPose) != 0;
    internal static bool HasG1cHostilityHook => IsLoaded && (InstalledMask & MaskG1cHostility) != 0;

    internal static bool IsU1AnimParallelActiveNow =>
        HasU1AnimHooks && (ActiveFlags & FlagU1AnimParallel) != 0;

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
                Plugin.LogSource.LogWarning($"[M4 Native] {NativeDllName} not found at '{dllPath}'. M4 Rust hooks disabled; falling back to C# M3.");
                return false;
            }

            if (!NativeLibrary.TryLoad(dllPath, out _libHandle))
            {
                LoadError = $"NativeLibrary.TryLoad failed for {dllPath}";
                Plugin.LogSource.LogError($"[M4 Native] Failed to load '{dllPath}'.");
                return false;
            }

            _fnInit = Bind<InitDelegate>("m4_init");
            _fnSetFlags = Bind<SetFlagsDelegate>("m4_set_flags");
            _fnProbeLight = Bind<ProbeLightDelegate>("m4_probe_and_enable_light_o1");
            _fnSetMainPlayer = Bind<SetMainPlayerDelegate>("m4_set_main_player");
            _fnSetBsgParams = Bind<SetBsgParamsDelegate>("m4_set_bsg_params");
            _fnSyncAnimTable = Bind<SyncAnimTableDelegate>("m4_sync_anim_table");
            _fnMarkHostilityDirty = Bind<VoidDelegate>("m4_mark_hostility_dirty");
            _fnResetRaidCaches = Bind<VoidDelegate>("m4_reset_raid_caches");
            _fnResetStats = Bind<VoidDelegate>("m4_reset_stats");
            _fnGetStats = Bind<GetStatsDelegate>("m4_get_stats");
            _fnShutdown = Bind<VoidDelegate>("m4_shutdown");

            InstalledMask = _fnInit();
            IsLoaded = true;

            Plugin.LogSource.LogInfo(
                $"[M4 Native] Loaded {NativeDllName} cleanly | InstalledMask=0x{InstalledMask:X2} " +
                $"(U1Anim={HasU1AnimHooks}, U2TSO={HasU2JobQueueSig}, U3Light={HasU3LightSig}, U4AVX2={HasU4LodAvx2Hook}, " +
                $"G1aRay={HasG1aGroundHook}, G1bPose={HasG1bPoseHook}, G1cHost={HasG1cHostilityHook})");

            ApplyCurrentPolicy("Init");
            return true;
        }
        catch (Exception ex)
        {
            LoadError = $"{ex.GetType().Name}: {ex.Message}";
            Plugin.LogSource.LogError($"[M4 Native] Initialization exception: {LoadError}");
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

        uint flags = 0;
        uint hostilityMs = 0;
        uint groundAgeMs = (uint)Math.Clamp(ModConfig.M4G1aGroundCacheMaxAgeMs.Value, 15, 200);

        if (ModConfig.IsM4Active)
        {
            if (ModConfig.M4U1AnimParallel.Value && HasU1AnimHooks) flags |= FlagU1AnimParallel;
            if (ModConfig.M4U2JobQueueTso.Value && HasU2JobQueueSig) flags |= FlagU2JobQueueTso;
            if (ModConfig.M4U3LightO1.Value && HasU3LightSig) flags |= FlagU3LightO1;
            if (ModConfig.M4U4LodAvx2.Value && HasU4LodAvx2Hook) flags |= FlagU4LodAvx2;
            if (ModConfig.M4G1aGroundRayCache.Value && HasG1aGroundHook) flags |= FlagG1aGroundRay;
            if (ModConfig.M4G1bPoseConverge.Value && HasG1bPoseHook) flags |= FlagG1bPoseConverge;
            if (ModConfig.M4G1cHostilityRust.Value && HasG1cHostilityHook)
            {
                flags |= FlagG1cHostility;
                hostilityMs = (uint)Math.Clamp(ModConfig.M4G1cHostilityIntervalMs.Value, 0, 500);
            }
        }
        else if (ModConfig.IsM3Active && ModConfig.M3eEnable.Value && HasG1cHostilityHook)
        {
            // When comparing M3_FullM3 vs M4_FullM4, Rust owns GA!0x1BA5A40 (avoiding Harmony double-hook)
            // and runs M3e's configured interval cleanly!
            flags |= FlagG1cHostility;
            hostilityMs = (uint)Math.Clamp((int)(ModConfig.M3eHostilityIntervalSec.Value * 1000f), 0, 1000);
        }

        _fnSetBsgParams(hostilityMs, groundAgeMs);
        _fnSetFlags(flags);
        ActiveFlags = flags;

        if ((flags & FlagU3LightO1) != 0 && RaidContext.IsInRaid)
        {
            TryProbeAndEnableLightO1(reason);
        }

        Plugin.LogSource.LogInfo($"[M4 Native] Policy applied ({reason}) | Stage={ModConfig.M1Stage.Value} | Flags=0x{flags:X2} (HostMs={hostilityMs}, GndMs={groundAgeMs})");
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

    internal static void SetMainPlayer(IntPtr playerPtr)
    {
        if (IsLoaded) _fnSetMainPlayer?.Invoke(playerPtr);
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
            _fnShutdown?.Invoke();
            ActiveFlags = 0;
            IsLoaded = false;
            Plugin.LogSource.LogInfo("[M4 Native] All Rust inline hooks & atomic patches cleanly restored.");
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[M4 Native] Shutdown warning: {ex.Message}");
        }
    }

    internal static string BuildHudStatusLine()
    {
        if (!IsLoaded)
        {
            return $"M4 Rust: NOT LOADED ({LoadError})";
        }

        var s = GetStats();
        double gndPct = s.G1aGroundTotal > 0 ? s.G1aGroundHits * 100.0 / s.G1aGroundTotal : 0.0;
        double hostPct = s.G1cHostilityTotal > 0 ? s.G1cHostilitySkipped * 100.0 / s.G1cHostilityTotal : 0.0;
        ulong animTot = s.U1AnimSkipped + s.U1AnimStepped;
        double animSkipPct = animTot > 0 ? s.U1AnimSkipped * 100.0 / animTot : 0.0;
        string u2 = s.U2Patched != 0 ? "ON" : "off";
        string u3 = s.U3Patched != 0 ? $"O(1):{s.U3DenseCount}" : (s.U3ListCount > 0 ? $"Wait({s.U3ListCount}/{s.U3DenseCount})" : "off");
        string u4 = (ActiveFlags & FlagU4LodAvx2) != 0 ? $"AVX2({s.U4LodBatches})" : "off";

        return $"M4 Rust: U1AnimSkip={animSkipPct:F0}% | U2TSO={u2} | U3Lt={u3} | U4={u4} | G1Gnd={gndPct:F0}% | PoseS={s.G1bPoseSnapped}/B={s.G1bPoseBlockedSkipped} | Host={hostPct:F0}%";
    }
}
