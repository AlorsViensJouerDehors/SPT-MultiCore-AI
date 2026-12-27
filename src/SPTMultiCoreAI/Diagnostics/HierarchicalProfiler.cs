using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using SPTMultiCoreAI.Core;

namespace SPTMultiCoreAI.Diagnostics;

internal sealed class ProfilerSnapshot
{
    public DateTime CapturedAtUtc;
    public string SceneName;
    public ProfilerHookTier HookTier;
    public int AttachedHooks;
    public int AttemptedHooks;
    public int SampleFrames;

    // Frame timing stats
    public double AvgFrameMs;
    public double P50FrameMs;
    public double P95FrameMs;
    public double P99FrameMs;
    public double AvgFps;
    public double OnePercentLowFps;
    public double WindowDurationSec;

    // Closed-loop ledger (ms/frame, strictly non-overlapping roots)
    public bool HasSceneBaseline;
    public double BaselineNoAiMs;
    public double DeltaVsBaselineMs;
    public double BrainRootMs;
    public double BodyRootMs;
    public double ManagedAiTotalMs;
    public double ResidualUnhookedMs;
    public double BrainUnattributedMs;
    public double BodyUnattributedMs;
    public double WorldSubsystemsTotalMs;

    // Per-slot averages
    public double[] SlotAvgMs;
    public double[] SlotAvgCalls;
    public double TotalHookCallsPerFrame;

    // AI population averages across window
    public double AvgAliveAi;
    public double AvgCombatAi;
    public double AvgPausedAi;
    public double AvgCulledAi;

    // M1 state summary & V2.6 A/B metadata captured with window
    public string M1StageTag;
    public string ConfigHash;
    public ulong ActiveFlags;
    public int SpinUs;
    public bool StealSpinPatched;
    public CoreIsolationMode IsoMode;
    public bool T2ParallelActive;
    public bool NativeVisualPropActive;
    public double AvgT0;
    public double AvgT1;
    public double AvgT2;
    public double AvgT3;
    public double AvgVisibleAi;
    public double OpticActiveFraction;
    public bool OpticActiveNow;
    public bool HasPlayerPose;
    public float PlayerPosX;
    public float PlayerPosY;
    public float PlayerPosZ;
    public float PlayerYawDeg;

    // Per-window native spin deltas
    public ulong WindowSpinWakes;
    public ulong WindowSpinSleeps;
    public ulong WindowSpinTotalUs;
}

internal static class HierarchicalProfiler
{
    private const int SlotCount = (int)ProfileSlot.Count;
    private const long FlagOwnSlot = 1L << 62;
    private const long FlagOwnCategoryRoot = 1L << 61;
    private const long FlagOwnTotalRoot = 1L << 60;
    private const long FlagActive = 1L << 59;
    private const long TimestampMask = (1L << 59) - 1L;

    private static readonly long _epochTs = Stopwatch.GetTimestamp();
    private static readonly double _ticksToMs = 1000.0 / Stopwatch.Frequency;

    // Per-frame live accumulators (main thread only)
    private static readonly long[] _frameSlotTicks = new long[SlotCount];
    private static readonly int[] _frameSlotCalls = new int[SlotCount];
    private static readonly byte[] _slotDepth = new byte[SlotCount];

    private static long _frameBrainRootTicks;
    private static long _frameBodyRootTicks;
    private static long _frameTotalRootTicks;
    private static int _brainRootDepth;
    private static int _bodyRootDepth;
    private static int _totalRootDepth;

    // Rolling window accumulators
    private static double[] _windowFrameMs = new double[120];
    private static readonly long[] _windowSlotTicks = new long[SlotCount];
    private static readonly long[] _windowSlotCalls = new long[SlotCount];
    private static long _windowBrainRootTicks;
    private static long _windowBodyRootTicks;
    private static long _windowTotalRootTicks;
    private static long _windowAliveAiSum;
    private static long _windowCombatAiSum;
    private static long _windowPausedAiSum;
    private static long _windowCulledAiSum;
    private static long _windowT0Sum;
    private static long _windowT1Sum;
    private static long _windowT2Sum;
    private static long _windowT3Sum;
    private static long _windowOpticActiveFrames;
    private static double _windowFrameMsSum;
    private static ulong _windowStartSpinWakes;
    private static ulong _windowStartSpinSleeps;
    private static ulong _windowStartSpinTotalUs;
    private static int _windowFrameCount;
    private static int _completedWindowCount;

    // Scratch sort buffer for percentiles (avoid allocations)
    private static double[] _sortScratch = new double[120];

    internal static ProfilerSnapshot LatestCompletedSnapshot { get; private set; }
    internal static double LiveSmoothFrameMs { get; private set; } = 16.67;
    internal static int CurrentWindowFrameCount => _windowFrameCount;
    internal static bool HasCompletedWindowForCurrentStage =>
        LatestCompletedSnapshot != null &&
        LatestCompletedSnapshot.SampleFrames > 0 &&
        LatestCompletedSnapshot.ConfigHash == ModConfig.ComputeConfigHash();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long Begin(ProfileSlot slot, bool isRoot, bool isBrain)
    {
        if (!RaidContext.IsInRaid || !ModConfig.RuntimeActive.Value)
        {
            return 0L;
        }

        int idx = (int)slot;
        _frameSlotCalls[idx]++;

        long state = ((Stopwatch.GetTimestamp() - _epochTs) & TimestampMask) | FlagActive;

        if (_slotDepth[idx]++ == 0)
        {
            state |= FlagOwnSlot;
        }

        if (isRoot)
        {
            if (isBrain)
            {
                if (_brainRootDepth++ == 0) state |= FlagOwnCategoryRoot;
            }
            else
            {
                if (_bodyRootDepth++ == 0) state |= FlagOwnCategoryRoot;
            }

            if (_totalRootDepth++ == 0)
            {
                state |= FlagOwnTotalRoot;
            }
        }

        return state;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void End(ProfileSlot slot, bool isRoot, bool isBrain, long state)
    {
        if (state <= 0L || (state & FlagActive) == 0L)
        {
            return;
        }

        long nowRel = (Stopwatch.GetTimestamp() - _epochTs) & TimestampMask;
        long elapsed = nowRel - (state & TimestampMask);
        if (elapsed < 0L) elapsed = 0L;

        int idx = (int)slot;
        if (_slotDepth[idx] > 0) _slotDepth[idx]--;
        if ((state & FlagOwnSlot) != 0)
        {
            _frameSlotTicks[idx] += elapsed;
        }

        if (isRoot)
        {
            if (isBrain)
            {
                if (_brainRootDepth > 0) _brainRootDepth--;
                if ((state & FlagOwnCategoryRoot) != 0) _frameBrainRootTicks += elapsed;
            }
            else
            {
                if (_bodyRootDepth > 0) _bodyRootDepth--;
                if ((state & FlagOwnCategoryRoot) != 0) _frameBodyRootTicks += elapsed;
            }

            if (_totalRootDepth > 0) _totalRootDepth--;
            if ((state & FlagOwnTotalRoot) != 0) _frameTotalRootTicks += elapsed;
        }
    }

    internal static void DiscardCurrentFrame()
    {
        ClearFrameState();
    }

    internal static void ResetWindow(bool clearCompletedSnapshot = false)
    {
        ClearFrameState();
        EnsureWindowCapacity(ModConfig.WindowFrames.Value);
        Array.Clear(_windowSlotTicks, 0, SlotCount);
        Array.Clear(_windowSlotCalls, 0, SlotCount);
        _windowBrainRootTicks = 0;
        _windowBodyRootTicks = 0;
        _windowTotalRootTicks = 0;
        _windowAliveAiSum = 0;
        _windowCombatAiSum = 0;
        _windowPausedAiSum = 0;
        _windowCulledAiSum = 0;
        _windowT0Sum = 0;
        _windowT1Sum = 0;
        _windowT2Sum = 0;
        _windowT3Sum = 0;
        _windowOpticActiveFrames = 0;
        _windowFrameMsSum = 0.0;
        if (Native.NativeBridge.IsLoaded)
        {
            var ns = Native.NativeBridge.GetStats();
            _windowStartSpinWakes = ns.V22SpinWakes;
            _windowStartSpinSleeps = ns.V22SpinSleeps;
            _windowStartSpinTotalUs = ns.V26SpinTotalUs;
        }
        else
        {
            _windowStartSpinWakes = 0;
            _windowStartSpinSleeps = 0;
            _windowStartSpinTotalUs = 0;
        }
        _windowFrameCount = 0;
        if (clearCompletedSnapshot)
        {
            LatestCompletedSnapshot = null;
        }
    }

    internal static void EndFrameAndRecord(double frameMs)
    {
        // Guard against spike outliers from alt-tab / loading hitch (> 1000 ms)
        if (frameMs <= 0.05 || frameMs > 1000.0)
        {
            ClearFrameState();
            return;
        }

        LiveSmoothFrameMs += (frameMs - LiveSmoothFrameMs) * 0.1;

        int targetWindow = Math.Clamp(ModConfig.WindowFrames.Value, 30, 1200);
        EnsureWindowCapacity(targetWindow);

        _windowFrameMs[_windowFrameCount] = frameMs;
        _windowFrameMsSum += frameMs;
        for (int i = 0; i < SlotCount; i++)
        {
            _windowSlotTicks[i] += _frameSlotTicks[i];
            _windowSlotCalls[i] += _frameSlotCalls[i];
        }

        _windowBrainRootTicks += _frameBrainRootTicks;
        _windowBodyRootTicks += _frameBodyRootTicks;
        _windowTotalRootTicks += _frameTotalRootTicks;
        _windowAliveAiSum += RaidContext.AliveAiCount;
        _windowCombatAiSum += RaidContext.CombatAiCount;
        _windowPausedAiSum += RaidContext.PausedAiCount;
        _windowCulledAiSum += RaidContext.CulledHiddenAiCount;
        _windowT0Sum += SPTMultiCoreAI.BodyLod.BodyLodController.CountT0;
        _windowT1Sum += SPTMultiCoreAI.BodyLod.BodyLodController.CountT1;
        _windowT2Sum += SPTMultiCoreAI.BodyLod.BodyLodController.CountT2;
        _windowT3Sum += SPTMultiCoreAI.BodyLod.BodyLodController.CountT3;
        if (SPTMultiCoreAI.BodyLod.BodyLodController.IsOpticActiveNow)
        {
            _windowOpticActiveFrames++;
        }
        _windowFrameCount++;

        ClearFrameState();

        if (_windowFrameCount >= targetWindow)
        {
            var snap = BuildSnapshotFromCurrentWindow();
            LatestCompletedSnapshot = snap;
            _completedWindowCount++;

            int logEvery = ModConfig.AutoLogEveryNWindows.Value;
            if (logEvery > 0 && (_completedWindowCount % logEvery) == 0)
            {
                LogCompactWindowSummary(snap);
            }

            ResetWindow();
        }
    }

    internal static ProfilerSnapshot GetLatestOrCurrentSnapshot()
    {
        // Prefer the most recently completed full 120-frame window for the active M1 stage,
        // so pressing F8 at any moment after one full cycle always exports an exact 120f benchmark!
        if (HasCompletedWindowForCurrentStage)
        {
            return LatestCompletedSnapshot;
        }

        return BuildSnapshotFromCurrentWindow();
    }

    private static ProfilerSnapshot BuildSnapshotFromCurrentWindow()
    {
        int n = _windowFrameCount;
        bool hasBaseline = ModConfig.TryGetSceneBaselineNoAiMs(RaidContext.ActiveSceneName, out double sceneBaselineMs);
        bool hasPose = SPTMultiCoreAI.BodyLod.DualFrustumExtractor.TrySamplePlayerPoseAndOptic(
            RaidContext.MainPlayer, out var playerPos, out float playerYaw, out bool opticNow);

        var snap = new ProfilerSnapshot
        {
            CapturedAtUtc = DateTime.UtcNow,
            SceneName = RaidContext.ActiveSceneName,
            HookTier = ModConfig.HookTier.Value,
            AttachedHooks = ProfilerPatches.AttachedCount,
            AttemptedHooks = ProfilerPatches.TotalAttemptedCount,
            SampleFrames = n,
            WindowDurationSec = _windowFrameMsSum / 1000.0,
            HasSceneBaseline = hasBaseline,
            BaselineNoAiMs = hasBaseline ? sceneBaselineMs : 0.0,
            ConfigHash = ModConfig.ComputeConfigHash(),
            ActiveFlags = Native.NativeBridge.ActiveFlags,
            SpinUs = ModConfig.V25JobQueueSpinUs.Value,
            StealSpinPatched = (Native.NativeBridge.ActiveFlags & Native.NativeBridge.BitV26JobQueueStealSpin) != 0,
            IsoMode = ModConfig.V25CoreIsolationMode.Value,
            T2ParallelActive = ModConfig.IsM4Active && ModConfig.V25M4U1ThrottleT2Parallel.Value,
            NativeVisualPropActive = Native.NativeBridge.IsNativeVisualPropActiveNow,
            OpticActiveNow = opticNow || SPTMultiCoreAI.BodyLod.BodyLodController.IsOpticActiveNow,
            HasPlayerPose = hasPose,
            PlayerPosX = playerPos.x,
            PlayerPosY = playerPos.y,
            PlayerPosZ = playerPos.z,
            PlayerYawDeg = playerYaw,
            SlotAvgMs = new double[SlotCount],
            SlotAvgCalls = new double[SlotCount]
        };

        if (Native.NativeBridge.IsLoaded)
        {
            var ns = Native.NativeBridge.GetStats();
            snap.WindowSpinWakes = ns.V22SpinWakes >= _windowStartSpinWakes ? ns.V22SpinWakes - _windowStartSpinWakes : ns.V22SpinWakes;
            snap.WindowSpinSleeps = ns.V22SpinSleeps >= _windowStartSpinSleeps ? ns.V22SpinSleeps - _windowStartSpinSleeps : ns.V22SpinSleeps;
            snap.WindowSpinTotalUs = ns.V26SpinTotalUs >= _windowStartSpinTotalUs ? ns.V26SpinTotalUs - _windowStartSpinTotalUs : ns.V26SpinTotalUs;
        }

        if (n <= 0)
        {
            return snap;
        }

        double frameSum = 0.0;
        for (int i = 0; i < n; i++)
        {
            double v = _windowFrameMs[i];
            frameSum += v;
            _sortScratch[i] = v;
        }
        Array.Sort(_sortScratch, 0, n);

        snap.AvgFrameMs = frameSum / n;
        snap.P50FrameMs = PercentileSorted(_sortScratch, n, 0.50);
        snap.P95FrameMs = PercentileSorted(_sortScratch, n, 0.95);
        snap.P99FrameMs = PercentileSorted(_sortScratch, n, 0.99);
        snap.AvgFps = snap.AvgFrameMs > 0.001 ? 1000.0 / snap.AvgFrameMs : 0.0;

        // 1% Low FPS: mean of slowest 1% frames (at least 1 frame)
        int worstCount = Math.Max(1, (int)Math.Ceiling(n * 0.01));
        double worstSum = 0.0;
        for (int i = n - worstCount; i < n; i++)
        {
            worstSum += _sortScratch[i];
        }
        double worstAvgMs = worstSum / worstCount;
        snap.OnePercentLowFps = worstAvgMs > 0.001 ? 1000.0 / worstAvgMs : 0.0;

        double invN = 1.0 / n;
        double totalCalls = 0.0;
        for (int i = 0; i < SlotCount; i++)
        {
            snap.SlotAvgMs[i] = _windowSlotTicks[i] * _ticksToMs * invN;
            snap.SlotAvgCalls[i] = _windowSlotCalls[i] * invN;
            totalCalls += snap.SlotAvgCalls[i];
        }
        snap.TotalHookCallsPerFrame = totalCalls;

        snap.BrainRootMs = _windowBrainRootTicks * _ticksToMs * invN;
        snap.BodyRootMs = _windowBodyRootTicks * _ticksToMs * invN;
        snap.ManagedAiTotalMs = _windowTotalRootTicks * _ticksToMs * invN;
        snap.DeltaVsBaselineMs = snap.HasSceneBaseline ? (snap.AvgFrameMs - snap.BaselineNoAiMs) : 0.0;
        snap.ResidualUnhookedMs = snap.HasSceneBaseline ? (snap.DeltaVsBaselineMs - snap.ManagedAiTotalMs) : 0.0;

        // Direct children sum for unattributed residual visibility
        double directBrainChildren =
            snap.SlotAvgMs[(int)ProfileSlot.Brain_AITaskManager] +
            snap.SlotAvgMs[(int)ProfileSlot.Brain_UpdateManual] +
            snap.SlotAvgMs[(int)ProfileSlot.Brain_AICoreController] +
            snap.SlotAvgMs[(int)ProfileSlot.Brain_Connections];
        snap.BrainUnattributedMs = Math.Max(0.0, snap.BrainRootMs - directBrainChildren);

        double directBodyChildren =
            snap.SlotAvgMs[(int)ProfileSlot.Body_ManualUpdate] +
            snap.SlotAvgMs[(int)ProfileSlot.Body_DelayedMove] +
            snap.SlotAvgMs[(int)ProfileSlot.Body_VisualPass] +
            snap.SlotAvgMs[(int)ProfileSlot.Body_PropUpdate] +
            snap.SlotAvgMs[(int)ProfileSlot.Body_IkFullBodyStage] +
            snap.SlotAvgMs[(int)ProfileSlot.Body_FovBatch] +
            snap.SlotAvgMs[(int)ProfileSlot.Body_ArmsUpdate] +
            snap.SlotAvgMs[(int)ProfileSlot.Body_Audio] +
            snap.SlotAvgMs[(int)ProfileSlot.Body_LocalSceneIkBatch];
        snap.BodyUnattributedMs = Math.Max(0.0, snap.BodyRootMs - directBodyChildren);

        snap.WorldSubsystemsTotalMs =
            snap.SlotAvgMs[(int)ProfileSlot.World_MainPlayer] +
            snap.SlotAvgMs[(int)ProfileSlot.World_GameWorld] +
            snap.SlotAvgMs[(int)ProfileSlot.World_GPUCulling] +
            snap.SlotAvgMs[(int)ProfileSlot.World_Lighting] +
            snap.SlotAvgMs[(int)ProfileSlot.World_SkyWeather] +
            snap.SlotAvgMs[(int)ProfileSlot.World_CameraOptic] +
            snap.SlotAvgMs[(int)ProfileSlot.World_PostFx] +
            snap.SlotAvgMs[(int)ProfileSlot.World_SpatialAudio] +
            snap.SlotAvgMs[(int)ProfileSlot.World_BetterAudio] +
            snap.SlotAvgMs[(int)ProfileSlot.World_ObservedCulling] +
            snap.SlotAvgMs[(int)ProfileSlot.World_PlayerSpirit];

        snap.AvgAliveAi = _windowAliveAiSum * invN;
        snap.AvgCombatAi = _windowCombatAiSum * invN;
        snap.AvgPausedAi = _windowPausedAiSum * invN;
        snap.AvgCulledAi = _windowCulledAiSum * invN;
        snap.M1StageTag = ModConfig.ActiveM1SummaryTag();
        snap.AvgT0 = _windowT0Sum * invN;
        snap.AvgT1 = _windowT1Sum * invN;
        snap.AvgT2 = _windowT2Sum * invN;
        snap.AvgT3 = _windowT3Sum * invN;
        snap.AvgVisibleAi = snap.AvgT0 + snap.AvgT1 + snap.AvgT2;
        snap.OpticActiveFraction = _windowOpticActiveFrames * invN;

        return snap;
    }

    private static double PercentileSorted(double[] sorted, int count, double p)
    {
        if (count <= 0) return 0.0;
        double idx = p * (count - 1);
        int lo = (int)Math.Floor(idx);
        int hi = Math.Min(count - 1, lo + 1);
        double frac = idx - lo;
        return sorted[lo] + (sorted[hi] - sorted[lo]) * frac;
    }

    private static void EnsureWindowCapacity(int target)
    {
        if (_windowFrameMs.Length < target)
        {
            _windowFrameMs = new double[target];
            _sortScratch = new double[target];
        }
    }

    private static void ClearFrameState()
    {
        Array.Clear(_frameSlotTicks, 0, SlotCount);
        Array.Clear(_frameSlotCalls, 0, SlotCount);
        Array.Clear(_slotDepth, 0, SlotCount);
        _frameBrainRootTicks = 0;
        _frameBodyRootTicks = 0;
        _frameTotalRootTicks = 0;
        _brainRootDepth = 0;
        _bodyRootDepth = 0;
        _totalRootDepth = 0;
    }

    private static void LogCompactWindowSummary(ProfilerSnapshot s)
    {
        string stl = s.StealSpinPatched ? "0x7F" : "0x0A";
        Plugin.LogSource.LogInfo(
            $"[Profiler {s.SampleFrames}f/{s.WindowDurationSec:F1}s | {s.M1StageTag} | Hash={s.ConfigHash} | {s.SceneName} | " +
            $"AI:{s.AvgAliveAi:F1} (Vis:{s.AvgVisibleAi:F1}, Cbt:{s.AvgCombatAi:F1}, LOD:{s.AvgT0:F0}/{s.AvgT1:F0}/{s.AvgT2:F0}/{s.AvgT3:F0})] " +
            $"FPS:{s.AvgFps:F1} (1%Low:{s.OnePercentLowFps:F1}) | Frame:{s.AvgFrameMs:F2}ms (P50:{s.P50FrameMs:F2}, P95:{s.P95FrameMs:F2}, P99:{s.P99FrameMs:F2}) | " +
            $"Spin:{s.SpinUs}us/{stl}({s.WindowSpinTotalUs / 1000.0:F1}ms) | Iso:{s.IsoMode} | Optic:{(s.OpticActiveFraction > 0.01 || s.OpticActiveNow ? $"{s.OpticActiveFraction * 100.0:F0}%" : "OFF")} | " +
            $"Pos:({s.PlayerPosX:F1},{s.PlayerPosY:F1},{s.PlayerPosZ:F1}) Yaw:{s.PlayerYawDeg:F0}");
    }
}
