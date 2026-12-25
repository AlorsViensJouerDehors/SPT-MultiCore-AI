using System;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using EFT.Utilities;
using HarmonyLib;
using SPTMultiCoreAI.Core;
using Unity.Jobs.LowLevel.Unsafe;

namespace SPTMultiCoreAI.BodyLod;

/// <summary>
/// M1a: Unlocks Win32 process affinity when EFT's "Use only physical cores" restricts logical cores
/// (e.g. 0x5555 -> 0xFFFF on 8C/16T) and aligns Unity JobsUtility.JobWorkerCount so workers do not
/// oversubscribe the active core mask.
/// Snapshots original values at startup so toggling M1a OFF restores exact vanilla state for clean A/B testing.
/// </summary>
internal static class AffinityTuner
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessAffinityMask(IntPtr hProcess, out UIntPtr lpProcessAffinityMask, out UIntPtr lpSystemAffinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessAffinityMask(IntPtr hProcess, UIntPtr dwProcessAffinityMask);

    private static bool _capturedOriginals;
    private static ulong _origProcessMask;
    private static ulong _systemMask;
    private static int _origJobWorkerCount;
    private static int _jobWorkerMax;

    internal static bool IsPatchAttached { get; private set; }
    internal static ulong CurrentProcessMask { get; private set; }
    internal static int CurrentActiveCores { get; private set; }
    internal static int SystemLogicalCores { get; private set; }
    internal static int CurrentJobWorkerCount { get; private set; }
    internal static string StatusShort { get; private set; } = "Init";

    internal static void Initialize(Harmony harmony)
    {
        CaptureOriginals();
        AttachAffinityGuardPatch(harmony);
        ApplyCurrentPolicy("Startup");
    }

    internal static void ShutdownAndRestore()
    {
        if (!_capturedOriginals) return;
        RestoreVanilla("Shutdown");
    }

    internal static void ApplyCurrentPolicy(string reason)
    {
        if (!_capturedOriginals)
        {
            CaptureOriginals();
        }

        if (!ModConfig.IsM1aActive)
        {
            RestoreVanilla(reason);
            return;
        }

        try
        {
            ulong targetMask = ModConfig.M1aUnlockAllLogicalCores.Value && _systemMask != 0
                ? _systemMask
                : _origProcessMask;

            if (targetMask != 0)
            {
                if (!SetProcessAffinityMask(GetCurrentProcess(), new UIntPtr(targetMask)))
                {
                    Plugin.LogSource.LogWarning($"[M1a AffinityTuner] SetProcessAffinityMask(0x{targetMask:X}) failed (Win32Error={Marshal.GetLastWin32Error()}).");
                }
            }

            RefreshLiveMasks();

            int desiredWorkers = ResolveDesiredJobWorkerCount(CurrentActiveCores, _jobWorkerMax);
            if (desiredWorkers > 0 && desiredWorkers <= _jobWorkerMax)
            {
                JobsUtility.JobWorkerCount = desiredWorkers;
            }

            RefreshLiveWorkers();
            StatusShort = $"M1a:ON C:{CurrentActiveCores}/{SystemLogicalCores} W:{CurrentJobWorkerCount}/{_jobWorkerMax}";
            Plugin.LogSource.LogInfo(
                $"[M1a AffinityTuner] Applied ({reason}) | Mask: 0x{_origProcessMask:X}->0x{CurrentProcessMask:X} ({CurrentActiveCores}/{SystemLogicalCores} cores) | " +
                $"JobWorkers: {_origJobWorkerCount}->{CurrentJobWorkerCount} (Max={_jobWorkerMax})");
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogError($"[M1a AffinityTuner] ApplyCurrentPolicy({reason}) failed: {ex.Message}");
        }
    }

    internal static void RestoreVanilla(string reason)
    {
        if (!_capturedOriginals) return;

        try
        {
            if (_origProcessMask != 0)
            {
                SetProcessAffinityMask(GetCurrentProcess(), new UIntPtr(_origProcessMask));
            }

            if (_origJobWorkerCount > 0 && _origJobWorkerCount <= _jobWorkerMax)
            {
                JobsUtility.JobWorkerCount = _origJobWorkerCount;
            }

            RefreshLiveMasks();
            RefreshLiveWorkers();
            StatusShort = $"M1a:OFF C:{CurrentActiveCores}/{SystemLogicalCores} W:{CurrentJobWorkerCount}/{_jobWorkerMax}";
            Plugin.LogSource.LogInfo(
                $"[M1a AffinityTuner] Restored vanilla ({reason}) | Mask: 0x{CurrentProcessMask:X} ({CurrentActiveCores}/{SystemLogicalCores} cores) | " +
                $"JobWorkers: {CurrentJobWorkerCount}/{_jobWorkerMax}");
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[M1a AffinityTuner] RestoreVanilla({reason}) failed: {ex.Message}");
        }
    }

    private static int ResolveDesiredJobWorkerCount(int activeCores, int maxWorkers)
    {
        // M3b: sweet-spot worker count while keeping full 0xFFFF logical core affinity
        // Eliminates the 15,406 wakes/sec WakeByAddress kernel storm measured on W=15.
        if (ModConfig.IsM3bActive)
        {
            int m3Workers = ModConfig.M3bJobWorkerCount.Value;
            if (m3Workers <= 0)
            {
                int physApprox = Math.Max(4, SystemLogicalCores / 2);
                m3Workers = Math.Clamp(physApprox - 1, 4, Math.Min(8, maxWorkers));
            }
            return Math.Clamp(m3Workers, 1, Math.Max(1, maxWorkers));
        }

        int configured = ModConfig.M1aJobWorkerCount.Value;
        if (configured > 0)
        {
            return Math.Clamp(configured, 1, Math.Max(1, maxWorkers));
        }

        // Auto mode for M1a..M2c: only clamp down when OS affinity is restricted (e.g. 0x5555 = 8 cores);
        // when all logical cores are available (e.g. 16T), keep max workers (activeCores - 1).
        if (activeCores <= 0) activeCores = Environment.ProcessorCount;
        int autoTarget = activeCores < SystemLogicalCores
            ? Math.Max(2, activeCores - 1)
            : Math.Min(maxWorkers, Math.Max(4, activeCores - 1));

        return Math.Clamp(autoTarget, 1, Math.Max(1, maxWorkers));
    }

    private static void CaptureOriginals()
    {
        try
        {
            if (GetProcessAffinityMask(GetCurrentProcess(), out UIntPtr procMask, out UIntPtr sysMask))
            {
                _origProcessMask = procMask.ToUInt64();
                _systemMask = sysMask.ToUInt64();
                CurrentProcessMask = _origProcessMask;
                CurrentActiveCores = BitOperations.PopCount(_origProcessMask);
                SystemLogicalCores = BitOperations.PopCount(_systemMask);
            }

            _origJobWorkerCount = JobsUtility.JobWorkerCount;
            _jobWorkerMax = Math.Max(1, JobsUtility.JobWorkerMaximumCount);
            CurrentJobWorkerCount = _origJobWorkerCount;
            _capturedOriginals = true;
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[M1a AffinityTuner] CaptureOriginals failed: {ex.Message}");
        }
    }

    private static void RefreshLiveMasks()
    {
        if (GetProcessAffinityMask(GetCurrentProcess(), out UIntPtr procMask, out UIntPtr sysMask))
        {
            CurrentProcessMask = procMask.ToUInt64();
            CurrentActiveCores = BitOperations.PopCount(CurrentProcessMask);
            SystemLogicalCores = BitOperations.PopCount(sysMask.ToUInt64());
        }
    }

    private static void RefreshLiveWorkers()
    {
        try
        {
            CurrentJobWorkerCount = JobsUtility.JobWorkerCount;
        }
        catch
        {
            // ignore
        }
    }

    private static void AttachAffinityGuardPatch(Harmony harmony)
    {
        try
        {
            var target = typeof(CpuAffinityHelper).GetMethod(
                "SetAffinityToLogicalCoresEnabled",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);

            if (target == null)
            {
                Plugin.LogSource.LogWarning("[M1a AffinityTuner] CpuAffinityHelper.SetAffinityToLogicalCoresEnabled not found; guard patch skipped.");
                return;
            }

            var prefix = typeof(AffinityTuner).GetMethod(nameof(SetAffinityGuard_Prefix), BindingFlags.Static | BindingFlags.NonPublic);
            harmony.Patch(target, prefix: new HarmonyMethod(prefix));
            IsPatchAttached = true;
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[M1a AffinityTuner] Failed to attach affinity guard patch: {ex.Message}");
        }
    }

    private static bool SetAffinityGuard_Prefix(bool enabled)
    {
        if (ModConfig.IsM1aActive && ModConfig.M1aUnlockAllLogicalCores.Value)
        {
            Plugin.LogSource.LogInfo($"[M1a AffinityTuner] Intercepted EFT SetAffinityToLogicalCoresEnabled({enabled}) -> keeping full logical core mask.");
            ApplyCurrentPolicy("EFT Settings Intercept");
            return false;
        }

        return true;
    }
}
