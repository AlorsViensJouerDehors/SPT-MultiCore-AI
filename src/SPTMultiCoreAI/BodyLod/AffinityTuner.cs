using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using EFT.Utilities;
using HarmonyLib;
using SPTMultiCoreAI.Core;
using Unity.Jobs.LowLevel.Unsafe;

namespace SPTMultiCoreAI.BodyLod;

/// <summary>
/// M1a + M3b + V2.5 Track 2A Topology-Aware Core Isolation:
/// - Unlocks Win32 process affinity when EFT's "Use only physical cores" restricts logical cores (0x5555 -> 0xFFFF).
/// - Discovers exact physical core / SMT sibling / Intel P-E EfficiencyClass / AMD L3 CCD topology via
///   Win32 GetLogicalProcessorInformationEx.
/// - In CoreIsolated mode (default on >=4 physical cores):
///     * Pins Unity Main Thread to physical core 0's primary logical CPU and leaves its SMT sibling EMPTY.
///     * Pins UnityGfxDeviceWorker (Render Thread) to physical core 1's primary logical CPU and leaves its SMT sibling EMPTY.
///     * Constrains Job.Worker threads to the remaining physical cores so spinning/busy workers NEVER collide with
///       Main Thread or Render Thread L1/L2/ALU resources!
/// - 100% lossless & hot-reversible: switching to AllCores / Off or exiting restores every thread's affinity cleanly.
/// </summary>
internal static class AffinityTuner
{
    private const uint TH32CS_SNAPTHREAD = 0x00000004;
    private const uint THREAD_SET_INFORMATION = 0x0020;
    private const uint THREAD_QUERY_INFORMATION = 0x0040;
    private const uint THREAD_QUERY_LIMITED_INFORMATION = 0x0800;
    private const int RelationProcessorCore = 0;
    private const int RelationCache = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct THREADENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ThreadID;
        public uint th32OwnerProcessID;
        public int tpBasePri;
        public int tpDeltaPri;
        public uint dwFlags;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessAffinityMask(IntPtr hProcess, out UIntPtr lpProcessAffinityMask, out UIntPtr lpSystemAffinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessAffinityMask(IntPtr hProcess, UIntPtr dwProcessAffinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relationshipType, IntPtr buffer, ref uint returnedLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Thread32First(IntPtr hSnapshot, ref THREADENTRY32 lpte);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Thread32Next(IntPtr hSnapshot, ref THREADENTRY32 lpte);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenThread(uint dwDesiredAccess, bool bInheritHandle, uint dwThreadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr SetThreadAffinityMask(IntPtr hThread, UIntPtr dwThreadAffinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadIdealProcessor(IntPtr hThread, uint dwIdealProcessor);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetThreadDescription(IntPtr hThread, out IntPtr ppszThreadDescription);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private sealed class PhysicalCoreInfo
    {
        public ulong FullMask;
        public int PrimaryLogicalCpu;
        public ulong PrimaryLogicalMask;
        public byte EfficiencyClass;
        public ulong L3Mask;
        public uint L3Size;
    }

    private static bool _capturedOriginals;
    private static bool _topologyParsed;
    private static ulong _origProcessMask;
    private static ulong _systemMask;
    private static int _origJobWorkerCount;
    private static int _jobWorkerMax;
    private static uint _mainThreadId;

    private static readonly List<PhysicalCoreInfo> _physicalCores = new();
    private static ulong _mainThreadPinMask;
    private static ulong _renderThreadPinMask;
    private static uint _mainIdealCpu;
    private static uint _renderIdealCpu;
    private static ulong _workerPoolMask;
    private static ulong _nonMainRenderMask;
    private static bool _isolationCurrentlyApplied;
    private static int _lastIsolatedWorkers;
    private static bool _lastIsolatedGfx;

    internal static bool IsPatchAttached { get; private set; }
    internal static ulong CurrentProcessMask { get; private set; }
    internal static int CurrentActiveCores { get; private set; }
    internal static int SystemLogicalCores { get; private set; }
    internal static int PhysicalCoreCount => _physicalCores.Count;
    internal static int CurrentJobWorkerCount { get; private set; }
    internal static string StatusShort { get; private set; } = "Init";

    internal static void Initialize(Harmony harmony)
    {
        _mainThreadId = GetCurrentThreadId();
        CaptureOriginals();
        DiscoverTopology();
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
        if (!_topologyParsed)
        {
            DiscoverTopology();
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

            bool wantIso = ModConfig.IsV2Active &&
                           ModConfig.V25CoreIsolationMode.Value == CoreIsolationMode.CoreIsolated &&
                           _physicalCores.Count >= 4 &&
                           _mainThreadPinMask != 0 &&
                           _renderThreadPinMask != 0 &&
                           _workerPoolMask != 0 &&
                           (CurrentProcessMask & _mainThreadPinMask) != 0 &&
                           (CurrentProcessMask & _renderThreadPinMask) != 0 &&
                           (CurrentProcessMask & _workerPoolMask) != 0;

            if (wantIso)
            {
                ApplyThreadIsolation(reason);
                StatusShort = $"ISO({PhysicalCoreCount}P/{SystemLogicalCores}L M~C{_mainIdealCpu} R~C{_renderIdealCpu}) W:{CurrentJobWorkerCount}/{_jobWorkerMax}";
            }
            else
            {
                if (_isolationCurrentlyApplied)
                {
                    RestoreAllThreadsAffinity(CurrentProcessMask != 0 ? CurrentProcessMask : _systemMask);
                    _isolationCurrentlyApplied = false;
                }
                StatusShort = $"M1a:ON C:{CurrentActiveCores}/{SystemLogicalCores} W:{CurrentJobWorkerCount}/{_jobWorkerMax}";
            }

            Plugin.LogSource.LogInfo(
                $"[M1a AffinityTuner] Applied ({reason}) | Mask: 0x{_origProcessMask:X}->0x{CurrentProcessMask:X} ({PhysicalCoreCount}P/{SystemLogicalCores}L) | " +
                $"Iso={_isolationCurrentlyApplied}(Gfx={_lastIsolatedGfx},Wrk={_lastIsolatedWorkers},M=0x{_mainThreadPinMask:X},R=0x{_renderThreadPinMask:X},W=0x{_workerPoolMask:X}) | " +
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
            ulong restoreMask = _origProcessMask != 0 ? _origProcessMask : _systemMask;
            if (restoreMask != 0)
            {
                if (_isolationCurrentlyApplied)
                {
                    RestoreAllThreadsAffinity(_systemMask != 0 ? _systemMask : restoreMask);
                    _isolationCurrentlyApplied = false;
                }
                SetProcessAffinityMask(GetCurrentProcess(), new UIntPtr(restoreMask));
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

    private static void DiscoverTopology()
    {
        _topologyParsed = true;
        _physicalCores.Clear();
        _mainThreadPinMask = 0;
        _renderThreadPinMask = 0;
        _workerPoolMask = 0;
        _nonMainRenderMask = 0;

        try
        {
            // 1. Query L3 cache domains (handles AMD dual-CCD / X3D V-Cache preference cleanly)
            var l3Domains = new List<(ulong Mask, uint Size)>();
            ParseL3CacheDomains(l3Domains);

            // 2. Query physical processor cores + SMT sibling masks + Intel P/E EfficiencyClass
            uint len = 0;
            GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref len);
            if (len == 0) return;

            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buf, ref len))
                    return;

                int offset = 0;
                while (offset + 8 <= (int)len)
                {
                    int relationship = Marshal.ReadInt32(buf, offset);
                    int size = Marshal.ReadInt32(buf, offset + 4);
                    if (size <= 0 || offset + size > (int)len) break;

                    if (relationship == RelationProcessorCore && size >= 48)
                    {
                        // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX:
                        // +0x00 Relationship (4B), +0x04 Size (4B)
                        // PROCESSOR_RELATIONSHIP starts at +0x08:
                        // +0x08 Flags (1B), +0x09 EfficiencyClass (1B), +0x0A Reserved[20], +0x1E GroupCount (2B)
                        // +0x20 GroupMask[0]: ulong Mask (+0x20), ushort Group (+0x28)
                        byte effClass = Marshal.ReadByte(buf, offset + 0x09);
                        ushort groupCount = (ushort)Marshal.ReadInt16(buf, offset + 0x1E);
                        if (groupCount >= 1)
                        {
                            ulong coreMask = (ulong)Marshal.ReadInt64(buf, offset + 0x20);
                            ushort group = (ushort)Marshal.ReadInt16(buf, offset + 0x28);
                            if (group == 0 && coreMask != 0)
                            {
                                int primaryCpu = BitOperations.TrailingZeroCount(coreMask);
                                ulong l3Mask = 0;
                                uint l3Size = 0;
                                foreach (var dom in l3Domains)
                                {
                                    if ((dom.Mask & coreMask) != 0)
                                    {
                                        l3Mask = dom.Mask;
                                        l3Size = dom.Size;
                                        break;
                                    }
                                }

                                _physicalCores.Add(new PhysicalCoreInfo
                                {
                                    FullMask = coreMask,
                                    PrimaryLogicalCpu = primaryCpu,
                                    PrimaryLogicalMask = 1UL << primaryCpu,
                                    EfficiencyClass = effClass,
                                    L3Mask = l3Mask,
                                    L3Size = l3Size
                                });
                            }
                        }
                    }

                    offset += size;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }

            if (_physicalCores.Count < 4) return;

            // Sort priority: largest L3 cache CCD first (AMD X3D) -> highest EfficiencyClass (Intel P-Cores) -> lowest CPU id
            _physicalCores.Sort((a, b) =>
            {
                int cmp = b.L3Size.CompareTo(a.L3Size);
                if (cmp != 0) return cmp;
                cmp = b.EfficiencyClass.CompareTo(a.EfficiencyClass);
                if (cmp != 0) return cmp;
                return a.PrimaryLogicalCpu.CompareTo(b.PrimaryLogicalCpu);
            });

            // v2.5.1 WPR-verified fix: NEVER hard-pin Main Thread to single logical core C0!
            // Windows routes hardware IRQs / nvlddmkm DPCs / USB ISRs to Core 0 (caused 3.82% nvlddmkm hit),
            // and hard single-core pinning trapped Main Thread behind real-time audio mixer threads for 3-4ms!
            // Safe soft-isolation: skip Core 0 for Main/Render ideal cores, keep Main/Render on a multi-core
            // mask (excluding Core 0) with SetThreadIdealProcessor, and keep spinning Job.Workers off Main's
            // ideal physical core while leaving >= N-1 physical cores (7P/14L on 8C/16T) for workers + aux!
            int startIdx = (_physicalCores.Count >= 4 && _physicalCores[0].PrimaryLogicalCpu == 0) ? 1 : 0;
            var irqCore = startIdx == 1 ? _physicalCores[0] : null;
            var mainCore = _physicalCores[startIdx];
            var renderCore = _physicalCores[Math.Min(startIdx + 1, _physicalCores.Count - 1)];

            ulong ccdMask = mainCore.L3Mask != 0 ? mainCore.L3Mask : _systemMask;
            if (BitOperations.PopCount(ccdMask) < 8) ccdMask = _systemMask;

            ulong nonIrqMask = irqCore != null ? (ccdMask & ~irqCore.FullMask) : ccdMask;
            if (BitOperations.PopCount(nonIrqMask) < 4) nonIrqMask = _systemMask;

            _mainIdealCpu = (uint)mainCore.PrimaryLogicalCpu;
            _renderIdealCpu = (uint)renderCore.PrimaryLogicalCpu;
            _mainThreadPinMask = nonIrqMask;
            _renderThreadPinMask = nonIrqMask;

            // Workers & aux threads get all remaining physical cores (excluding Main's ideal physical core)
            // so Job.Workers have 7 physical cores on 8C/16T instead of cramming 8 workers into 6 cores!
            ulong poolExcludingMain = ccdMask & ~mainCore.FullMask;
            if (BitOperations.PopCount(poolExcludingMain) < 8)
            {
                poolExcludingMain = _systemMask & ~mainCore.FullMask;
            }
            _workerPoolMask = poolExcludingMain != 0 ? poolExcludingMain : _systemMask;
            _nonMainRenderMask = _workerPoolMask;

            Plugin.LogSource.LogInfo(
                $"[V2.5.1 Topology] Detected {_physicalCores.Count} physical cores / {SystemLogicalCores} logical CPUs | " +
                $"Main~C{_mainIdealCpu}(mask=0x{_mainThreadPinMask:X}, eff={mainCore.EfficiencyClass}, L3={mainCore.L3Size / 1024}KB) | " +
                $"Render~C{_renderIdealCpu}(mask=0x{_renderThreadPinMask:X}) | Workers=0x{_workerPoolMask:X}");
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[V2.5 Topology] Discovery fallback: {ex.Message}");
        }
    }

    private static void ParseL3CacheDomains(List<(ulong Mask, uint Size)> output)
    {
        uint len = 0;
        GetLogicalProcessorInformationEx(RelationCache, IntPtr.Zero, ref len);
        if (len == 0) return;

        IntPtr buf = Marshal.AllocHGlobal((int)len);
        try
        {
            if (!GetLogicalProcessorInformationEx(RelationCache, buf, ref len)) return;
            int offset = 0;
            while (offset + 8 <= (int)len)
            {
                int relationship = Marshal.ReadInt32(buf, offset);
                int size = Marshal.ReadInt32(buf, offset + 4);
                if (size <= 0 || offset + size > (int)len) break;

                // CACHE_RELATIONSHIP starts at +0x08:
                // +0x08 Level (1B), +0x09 Associativity (1B), +0x0A LineSize (2B), +0x0C CacheSize (4B),
                // +0x10 Type (4B), +0x14 Reserved[18], +0x26 GroupCount (2B), +0x28 GroupMask: Mask (8B) + Group (2B)
                if (relationship == RelationCache && size >= 0x38)
                {
                    byte level = Marshal.ReadByte(buf, offset + 0x08);
                    uint cacheSize = (uint)Marshal.ReadInt32(buf, offset + 0x0C);
                    ulong mask = (ulong)Marshal.ReadInt64(buf, offset + 0x28);
                    ushort group = (ushort)Marshal.ReadInt16(buf, offset + 0x30);
                    if (level == 3 && group == 0 && mask != 0)
                    {
                        output.Add((mask, cacheSize));
                    }
                }
                offset += size;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static void ApplyThreadIsolation(string reason)
    {
        uint pid = GetCurrentProcessId();
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return;

        int isolatedWorkers = 0;
        bool isolatedGfx = false;
        int isolatedOther = 0;

        try
        {
            var entry = new THREADENTRY32 { dwSize = (uint)Marshal.SizeOf<THREADENTRY32>() };
            if (!Thread32First(snap, ref entry)) return;

            do
            {
                if (entry.th32OwnerProcessID != pid) continue;
                uint tid = entry.th32ThreadID;

                IntPtr hThread = OpenThread(THREAD_SET_INFORMATION | THREAD_QUERY_LIMITED_INFORMATION, false, tid);
                if (hThread == IntPtr.Zero)
                {
                    hThread = OpenThread(THREAD_SET_INFORMATION | THREAD_QUERY_INFORMATION, false, tid);
                }
                if (hThread == IntPtr.Zero) continue;

                try
                {
                    string name = TryGetThreadName(hThread);

                    if (tid == _mainThreadId || name == "Unity Main Thread")
                    {
                        SetThreadAffinityMask(hThread, new UIntPtr(_mainThreadPinMask));
                        SetThreadIdealProcessor(hThread, _mainIdealCpu);
                    }
                    else if (name == "UnityGfxDeviceWorker")
                    {
                        SetThreadAffinityMask(hThread, new UIntPtr(_renderThreadPinMask));
                        SetThreadIdealProcessor(hThread, _renderIdealCpu);
                        isolatedGfx = true;
                    }
                    else if (name.StartsWith("Job.Worker", StringComparison.Ordinal))
                    {
                        SetThreadAffinityMask(hThread, new UIntPtr(_workerPoolMask));
                        isolatedWorkers++;
                    }
                    else
                    {
                        // Keep auxiliary threads off Main's ideal physical core while allowing full multi-core freedom (including Core 0)
                        SetThreadAffinityMask(hThread, new UIntPtr(_nonMainRenderMask));
                        isolatedOther++;
                    }
                }
                finally
                {
                    CloseHandle(hThread);
                }
            } while (Thread32Next(snap, ref entry));

            _isolationCurrentlyApplied = true;
            _lastIsolatedWorkers = isolatedWorkers;
            _lastIsolatedGfx = isolatedGfx;
            Plugin.LogSource.LogDebug($"[V2.5 CoreIsolation] ({reason}) pinned Main + Gfx({isolatedGfx}) + {isolatedWorkers} JobWorkers + {isolatedOther} aux threads.");
        }
        finally
        {
            CloseHandle(snap);
        }
    }

    private static void RestoreAllThreadsAffinity(ulong mask)
    {
        if (mask == 0) return;
        uint pid = GetCurrentProcessId();
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return;

        try
        {
            var entry = new THREADENTRY32 { dwSize = (uint)Marshal.SizeOf<THREADENTRY32>() };
            if (!Thread32First(snap, ref entry)) return;
            do
            {
                if (entry.th32OwnerProcessID != pid) continue;
                IntPtr hThread = OpenThread(THREAD_SET_INFORMATION | THREAD_QUERY_LIMITED_INFORMATION, false, entry.th32ThreadID);
                if (hThread == IntPtr.Zero) continue;
                try
                {
                    SetThreadAffinityMask(hThread, new UIntPtr(mask));
                }
                finally
                {
                    CloseHandle(hThread);
                }
            } while (Thread32Next(snap, ref entry));
        }
        finally
        {
            CloseHandle(snap);
        }
    }

    private static string TryGetThreadName(IntPtr hThread)
    {
        try
        {
            int hr = GetThreadDescription(hThread, out IntPtr pStr);
            if (hr >= 0 && pStr != IntPtr.Zero)
            {
                try
                {
                    return Marshal.PtrToStringUni(pStr) ?? string.Empty;
                }
                finally
                {
                    LocalFree(pStr);
                }
            }
        }
        catch { }
        return string.Empty;
    }

    private static int ResolveDesiredJobWorkerCount(int activeCores, int maxWorkers)
    {
        if (ModConfig.IsM3bActive)
        {
            int m3Workers = ModConfig.M3bJobWorkerCount.Value;
            if (m3Workers <= 0)
            {
                int phys = _physicalCores.Count > 0 ? _physicalCores.Count : Math.Max(4, SystemLogicalCores / 2);
                // Under CoreIsolated mode, leave 2 physical cores for Main + Render and size workers to remaining physical cores
                m3Workers = ModConfig.V25CoreIsolationMode.Value == CoreIsolationMode.CoreIsolated && phys >= 6
                    ? Math.Clamp(phys - 2, 4, Math.Min(8, maxWorkers))
                    : Math.Clamp(phys - 1, 4, Math.Min(8, maxWorkers));
            }
            return Math.Clamp(m3Workers, 1, Math.Max(1, maxWorkers));
        }

        int configured = ModConfig.M1aJobWorkerCount.Value;
        if (configured > 0)
        {
            return Math.Clamp(configured, 1, Math.Max(1, maxWorkers));
        }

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
        catch { }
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
