using System;
using System.Diagnostics;
using EFT;
using SPTMultiCoreAI.BodyLod;
using SPTMultiCoreAI.Diagnostics;
using SPTMultiCoreAI.MultiCore;
using SPTMultiCoreAI.Native;
using SPTMultiCoreAI.Rendering;
using UnityEngine;

namespace SPTMultiCoreAI.Core;

public class RuntimeBehaviour : MonoBehaviour
{
    public RuntimeBehaviour(IntPtr ptr) : base(ptr) { }

    private long _lastFrameTimestamp;
    private ulong _frameIndex;
    private int _lastAliveTotal = -1;
    private int _lastHumanAnchorCount = -1;
    private bool _lightO1ProbedThisRaid;
    private float _raidEnterRealtime;
    private float _nextHeadlessStatsLogTime;

    private void Awake()
    {
        RaidContext.OnRaidEnter += HandleRaidEnter;
        RaidContext.OnRaidExit += HandleRaidExit;
        _lastFrameTimestamp = Stopwatch.GetTimestamp();
    }

    private void OnDestroy()
    {
        RaidContext.OnRaidEnter -= HandleRaidEnter;
        RaidContext.OnRaidExit -= HandleRaidExit;
        BodyLodController.ResetAll("RuntimeBehaviour.OnDestroy", restoreLivePlayers: false);
        MultiCoreBrainCoordinator.ResetForRaid("RuntimeBehaviour.OnDestroy");
        if (!Plugin.IsHeadlessModeActive)
        {
            OpticCameraOptimizer.Shutdown();
            GlobalShadowOptimizer.Shutdown();
            LootShadowOptimizer.Shutdown();
        }
        NativeBridge.SetRaidState(false, IntPtr.Zero, IntPtr.Zero);
        NativeBridge.Shutdown();
        AffinityTuner.ShutdownAndRestore();
        RaidContext.ForceExitRaid("RuntimeBehaviour.OnDestroy");
    }

    private void HandleRaidEnter()
    {
        _lightO1ProbedThisRaid = false;
        _lastAliveTotal = -1;
        _lastHumanAnchorCount = -1;
        _raidEnterRealtime = Time.realtimeSinceStartup;
        _nextHeadlessStatsLogTime = _raidEnterRealtime + Math.Max(10, ModConfig.HeadlessStatsLogIntervalSec.Value);

        BodyLodController.ResetAll("OnRaidEnter", restoreLivePlayers: false);
        MultiCoreBrainCoordinator.ResetForRaid("OnRaidEnter");
        MultiCoreBrainCoordinator.EnsureRaidResources();
        bool headless = Plugin.IsHeadlessModeActive;
        if (!headless)
        {
            OpticCameraOptimizer.OnRaidReset();
            GlobalShadowOptimizer.OnRaidEnter();
            LootShadowOptimizer.OnRaidEnter();
        }

        IntPtr mainCcPtr = IntPtr.Zero;
        if (!RaidContext.IsHeadlessRaid)
        {
            try
            {
                var cc = RaidContext.MainPlayer?.CharacterController?.TryCast<SimpleCharacterController>();
                if (cc != null) mainCcPtr = cc.Pointer;
            }
            catch { }
        }

        NativeBridge.EnsureV2RaidResources();
        NativeBridge.SetRaidState(true, RaidContext.MainPlayerPtr, mainCcPtr);
        NativeBridge.ResetRaidCaches();
        if (RaidContext.HumanEntityCount > 0)
        {
            NativeBridge.SyncHumanPlayers(RaidContext.HumanEntities, RaidContext.HumanEntityCount);
        }
        NativeBridge.ResetStats();
        NativeBridge.ApplyCurrentPolicy("OnRaidEnter");
        AffinityTuner.ApplyCurrentPolicy("OnRaidEnter");
        HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);

        if (!headless)
        {
            ProfilerHud.NotifyToast($"Raid started | Stage={ModConfig.M1Stage.Value} ({AffinityTuner.StatusShort}) | Ins:Off/M1c/M4/V2/V3, F6:HUD", 6.0f);
        }
        else
        {
            Plugin.LogSource.LogInfo(
                $"[Headless] Raid optimizations ACTIVE | Scene='{RaidContext.ActiveSceneName}' | Stage={ModConfig.M1Stage.Value} ({AffinityTuner.StatusShort}) | " +
                $"Flags=0x{NativeBridge.ActiveFlags:X10} | Humans={RaidContext.HumanAnchorCount} (ExemptEntities={RaidContext.HumanEntityCount}) | " +
                $"FeedFarAiTables={ModConfig.HeadlessFeedFarAiTables.Value}");
        }
    }

    private void HandleRaidExit()
    {
        bool headless = Plugin.IsHeadlessModeActive;
        if (headless && NativeBridge.IsLoaded)
        {
            LogHeadlessTelemetrySummary("RaidExit");
        }
        else if (!headless && ModConfig.IsV3Active && NativeBridge.IsLoaded)
        {
            var s = NativeBridge.GetStats();
            Plugin.LogSource.LogInfo(
                $"[V3.2 MultiCore] RaidExit | SAIN={Plugin.SainDetected} | KinSteps={s.V30KinSteps} (IdleSkip={s.V30KinSkippedIdle}) | " +
                $"ArmsLateSkip={s.V30ArmsLateSkipped} | McPool(Dispatches={s.V30McDispatches}, Pack={s.V30McPackUs}us, Work={s.V30McWorkUs}us, Covers={MultiCoreBrainCoordinator.UploadedCoverCount}, Scored={s.V30McCoverScored}, FastHits={MultiCoreCoverPatches.FastPathHits}/{MultiCoreCoverPatches.FastPathAttempts}) | " +
                $"BatchRays8C={AsyncBatchRaycastPool.TotalRaysScheduled} ({AsyncBatchRaycastPool.TotalBatchesDispatched} batches, VisHit={s.V32RayVisionHits}, CovHit={s.V32RayCoverHits}, Miss={s.V32RayMisses}, Pub={s.V32RayBatchPublished})");
        }

        _lightO1ProbedThisRaid = false;
        _lastAliveTotal = -1;
        _lastHumanAnchorCount = -1;

        BodyLodController.ResetAll("OnRaidExit", restoreLivePlayers: false);
        MultiCoreBrainCoordinator.ResetForRaid("OnRaidExit");
        if (!headless)
        {
            OpticCameraOptimizer.OnRaidReset();
            GlobalShadowOptimizer.OnRaidExit();
            LootShadowOptimizer.OnRaidExit();
        }
        NativeBridge.SetRaidState(false, IntPtr.Zero, IntPtr.Zero);
        if (!headless)
        {
            NativeBridge.RestoreLightO1ForMenu();
        }
        NativeBridge.ResetRaidCaches();
        HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);

        if (headless)
        {
            Plugin.LogSource.LogInfo("[Headless] Raid optimizations RESTORED to idle state (caches & human/AI tables cleared).");
        }
    }

    private void Update()
    {
        long nowTs = Stopwatch.GetTimestamp();
        double frameMs = (nowTs - _lastFrameTimestamp) * 1000.0 / Stopwatch.Frequency;
        _lastFrameTimestamp = nowTs;

        bool headlessMode = Plugin.IsHeadlessModeActive;
        if (!headlessMode && RaidContext.IsInRaid && ModConfig.RuntimeActive.Value)
        {
            HierarchicalProfiler.EndFrameAndRecord(frameMs);
        }
        else
        {
            HierarchicalProfiler.DiscardCurrentFrame();
        }

        RaidContext.Tick();
        if (!headlessMode)
        {
            HandleHotkeys();
        }

        if (!RaidContext.IsInRaid)
        {
            return;
        }

        // Advance frame counter & game time for Rust V2 P1-01 + V3.0 Kinematic/MultiCore engine
        NativeBridge.SetFrameIndex(++_frameIndex);
        NativeBridge.SetFrameTime(Time.time, Time.deltaTime);

        if (headlessMode)
        {
            // Single-pass scan for human anchors/exemptions + AI tables
            BodyLodController.UpdateHeadlessAiTables();

            // Zero-latency hostility dirty trigger on player/bot spawn, extraction or death (including ObservedPlayer humans)
            int aliveTotal = RaidContext.GameWorld?.AllAlivePlayersList?.Count ?? 0;
            int humanCount = RaidContext.HumanAnchorCount;
            if (aliveTotal != _lastAliveTotal || humanCount != _lastHumanAnchorCount)
            {
                _lastAliveTotal = aliveTotal;
                _lastHumanAnchorCount = humanCount;
                NativeBridge.MarkHostilityDirty();
            }

            if (!_lightO1ProbedThisRaid &&
                ModConfig.IsV2Active &&
                ModConfig.V25CoreIsolationMode.Value == CoreIsolationMode.CoreIsolated &&
                (Time.realtimeSinceStartup - _raidEnterRealtime) >= 2.0f)
            {
                _lightO1ProbedThisRaid = true;
                AffinityTuner.ApplyCurrentPolicy("HeadlessAuto2s");
            }

            int logSec = ModConfig.HeadlessStatsLogIntervalSec.Value;
            if (logSec > 0 && Time.realtimeSinceStartup >= _nextHeadlessStatsLogTime)
            {
                _nextHeadlessStatsLogTime = Time.realtimeSinceStartup + logSec;
                LogHeadlessTelemetrySummary("Periodic");
            }
            return;
        }

        // Zero-latency hostility dirty trigger on player/bot spawn or death
        int clientAliveTotal = RaidContext.GameWorld?.AllAlivePlayersList?.Count ?? 0;
        if (clientAliveTotal != _lastAliveTotal)
        {
            _lastAliveTotal = clientAliveTotal;
            NativeBridge.MarkHostilityDirty();
        }

        // Phase 1: Single-pass AI scan feeding RaidContext + LOD evaluation
        BodyLodController.BeginFrameUpdate();
        GlobalShadowOptimizer.TickInRaid();
        OpticCameraOptimizer.SyncFrameState(BodyLodController.IsOpticActiveNow);

        // M4-U3 LightManager O(1) verification & late-spawned thread isolation refresh: runs once per raid after 2.0s
        if (!_lightO1ProbedThisRaid &&
            ModConfig.IsM4Active &&
            (Time.realtimeSinceStartup - _raidEnterRealtime) >= 2.0f)
        {
            _lightO1ProbedThisRaid = true;
            if (ModConfig.M4U3LightO1.Value && NativeBridge.HasU3LightSig)
            {
                NativeBridge.TryProbeAndEnableLightO1("RaidAuto2s");
            }
            if (ModConfig.IsV2Active && ModConfig.V25CoreIsolationMode.Value == CoreIsolationMode.CoreIsolated)
            {
                AffinityTuner.ApplyCurrentPolicy("RaidAuto2s");
            }
            LootShadowOptimizer.SweepCurrentRaidLoot("RaidAuto2s");
        }

        // Phase 2: Apply lightweight main-thread Body LOD transitions & flush Rust double-buffered tables
        BodyLodController.EndFrameApply();
    }

    private static void LogHeadlessTelemetrySummary(string tag)
    {
        if (!NativeBridge.IsLoaded) return;
        var s = NativeBridge.GetStats();
        double syncPct = s.P101SyncTotal > 0 ? s.P101SyncSkipped * 100.0 / s.P101SyncTotal : 0.0;
        double gndPct = s.G1aGroundTotal > 0 ? s.G1aGroundHits * 100.0 / s.G1aGroundTotal : 0.0;
        double hostPct = s.G1cHostilityTotal > 0 ? s.G1cHostilitySkipped * 100.0 / s.G1cHostilityTotal : 0.0;
        Plugin.LogSource.LogInfo(
            $"[Headless Telemetry:{tag}] AI={RaidContext.AliveAiCount} (Combat={RaidContext.CombatAiCount}, T0={BodyLodController.CountT0}/T1={BodyLodController.CountT1}/T2={BodyLodController.CountT2}, Humans={RaidContext.HumanAnchorCount}/{RaidContext.HumanEntityCount}) | " +
            $"SyncSkip={syncPct:F1}% ({s.P101SyncSkipped}) | HostSkip={hostPct:F1}% | GndHit={gndPct:F1}% | " +
            $"Phy={s.P105ExtHits + s.P105CcHits}(Wpn={s.P105WpnSkipped}) | CanStand={s.P201CanStandHits} | NavReuse={s.P207aNavMeshReused} | " +
            $"MeasureSkip={s.P203aMeasureBypassed} | AiTask={s.P204aNoAllocCalls} | " +
            $"Aim={s.V21SetAimSkipped} Dep={s.V21DepenetrationSkipped} HS={s.V21HealthStaminaSkipped} Mlf={s.V21MalfunctionSkipped} | " +
            $"HitWakes={BodyLodController.CountHitWakes} | SpinUs={ModConfig.V25JobQueueSpinUs.Value}({s.V26SpinTotalUs / 1000.0:F0}ms)");
    }

    private void HandleHotkeys()
    {
        try
        {
            if (Input.GetKey(ModConfig.ModifierKey.Value))
            {
                if (Input.GetKeyDown(ModConfig.CycleSpinUsKey.Value))
                {
                    int cur = ModConfig.V25JobQueueSpinUs.Value;
                    int next = cur switch
                    {
                        0 => 10,
                        10 => 20,
                        20 => 30,
                        30 => 60,
                        _ => 0
                    };
                    ModConfig.V25JobQueueSpinUs.Value = next;
                    ProfilerHud.NotifyToast($"[P0-1] SpinUs {cur} -> {next} us (Steal={(ModConfig.V26JobQueueStealSpinPatch.Value ? "0x7F" : "0x0A")}) | Window reset");
                    Plugin.LogSource.LogInfo($"[V26-P0-1] Cycled V25JobQueueSpinUs {cur} -> {next} us");
                }
                else if (Input.GetKeyDown(ModConfig.ToggleStealSpinKey.Value))
                {
                    bool next = !ModConfig.V26JobQueueStealSpinPatch.Value;
                    ModConfig.V26JobQueueStealSpinPatch.Value = next;
                    string lbl = next ? "0x7F (Patched)" : "0x0A (Vanilla)";
                    ProfilerHud.NotifyToast($"[P0-1] Unity StealSpin -> {lbl} (SpinUs={ModConfig.V25JobQueueSpinUs.Value}us) | Window reset");
                    Plugin.LogSource.LogInfo($"[V26-P0-1] Toggled V26JobQueueStealSpinPatch -> {lbl}");
                }
                else if (Input.GetKeyDown(ModConfig.ToggleCoreIsoKey.Value))
                {
                    var next = ModConfig.V25CoreIsolationMode.Value == CoreIsolationMode.AllCores
                        ? CoreIsolationMode.CoreIsolated
                        : CoreIsolationMode.AllCores;
                    ModConfig.V25CoreIsolationMode.Value = next;
                    ProfilerHud.NotifyToast($"[P0-2] CoreIsolation -> {next} ({AffinityTuner.StatusShort}) | Window reset");
                    Plugin.LogSource.LogInfo($"[V26-P0-2] Toggled V25CoreIsolationMode -> {next}");
                }
                else if (Input.GetKeyDown(ModConfig.ToggleWindowFramesKey.Value))
                {
                    int next = ModConfig.WindowFrames.Value >= 600 ? 120 : 600;
                    ModConfig.WindowFrames.Value = next;
                    ProfilerHud.NotifyToast($"[P0-4] WindowFrames -> {next}f ({(next == 600 ? "~10s bench" : "quick")}) | Window reset");
                    Plugin.LogSource.LogInfo($"[V26-P0-4] Toggled WindowFrames -> {next}");
                }
                else if (Input.GetKeyDown(ModConfig.ToggleT2ParallelKey.Value))
                {
                    bool next = !ModConfig.V25M4U1ThrottleT2Parallel.Value;
                    ModConfig.V25M4U1ThrottleT2Parallel.Value = next;
                    ProfilerHud.NotifyToast($"[P0-3] T2ParallelAnim -> {(next ? "ON" : "OFF")} | Window reset");
                    Plugin.LogSource.LogInfo($"[V26-P0-3] Toggled V25M4U1ThrottleT2Parallel -> {next}");
                }
                else if (Input.GetKeyDown(ModConfig.ToggleNativeVisualPropKey.Value))
                {
                    bool next = !ModConfig.V25NativeVisualProp.Value;
                    ModConfig.V25NativeVisualProp.Value = next;
                    ProfilerHud.NotifyToast($"[P0-3] NativeVP(bit37) -> {(next ? "ON" : "OFF")} | Window reset");
                    Plugin.LogSource.LogInfo($"[V26-P0-3] Toggled V25NativeVisualProp (bit 37) -> {next}");
                }
                else if (Input.GetKeyDown(ModConfig.CycleWorkersKey.Value))
                {
                    int curW = ModConfig.M3bJobWorkerCount.Value;
                    int nextW = curW switch
                    {
                        7 => 6,
                        6 => 8,
                        8 => 11,
                        11 => 15,
                        _ => 7
                    };
                    ModConfig.M3bJobWorkerCount.Value = nextW;
                    ProfilerHud.NotifyToast($"JobWorkerCount -> {nextW} ({AffinityTuner.StatusShort}) | Window reset");
                    Plugin.LogSource.LogInfo($"[Workers] Cycled JobWorkerCount {curW} -> {nextW} ({AffinityTuner.StatusShort})");
                }

                return;
            }

            if (Input.GetKeyDown(ModConfig.CycleM1StageKey.Value))
            {
                // Clean lossless A/B cycle: Off -> M1c_FullM1 -> M4_v1 -> V2_Full -> V3_Full -> Off
                M1StagePreset next = ModConfig.M1Stage.Value switch
                {
                    M1StagePreset.Off => M1StagePreset.M1c_FullM1,
                    M1StagePreset.M1c_FullM1 => M1StagePreset.M4_v1,
                    M1StagePreset.M4_v1 => M1StagePreset.V2_Full,
                    M1StagePreset.V2_Full => M1StagePreset.V3_Full,
                    _ => M1StagePreset.Off
                };

                ModConfig.M1Stage.Value = next;
                ProfilerHud.NotifyToast($"Stage -> {next} ({AffinityTuner.StatusShort}) | Window reset");
                Plugin.LogSource.LogInfo($"[Stage] Switched -> {next} ({ModConfig.ActiveM1SummaryTag()})");
            }

            if (Input.GetKeyDown(ModConfig.CycleHudKey.Value))
            {
                ModConfig.HudMode.Value = ModConfig.HudMode.Value switch
                {
                    HudDisplayMode.Hidden => HudDisplayMode.Compact,
                    HudDisplayMode.Compact => HudDisplayMode.Detailed,
                    _ => HudDisplayMode.Hidden
                };
                ProfilerHud.ForceRefresh();
                Plugin.LogSource.LogInfo($"[HUD] Mode -> {ModConfig.HudMode.Value}");
            }

            if (Input.GetKeyDown(ModConfig.ToggleRuntimeKey.Value))
            {
                ModConfig.RuntimeActive.Value = !ModConfig.RuntimeActive.Value;
                ProfilerHud.NotifyToast($"RuntimeActive -> {ModConfig.RuntimeActive.Value}");
                Plugin.LogSource.LogInfo($"[Runtime] Active -> {ModConfig.RuntimeActive.Value}");
            }

            if (Input.GetKeyDown(ModConfig.DumpReportKey.Value))
            {
                if (!RaidContext.IsInRaid)
                {
                    Plugin.LogSource.LogWarning("[Profiler] Not in raid; skipping report dump.");
                    return;
                }

                var snap = HierarchicalProfiler.GetLatestOrCurrentSnapshot();
                string path = ProfilerReportWriter.WriteProfilerSnapshot(snap, $"ManualF8_{ModConfig.M1Stage.Value}");
                ProfilerHud.NotifyToast($"Report saved -> {System.IO.Path.GetFileName(path)}");
            }
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogDebug($"[Hotkeys] Skipped: {ex.Message}");
        }
    }

    private void LateUpdate()
    {
        if (Plugin.IsHeadlessModeActive) return;
        OpticCameraOptimizer.EnsureShadowRestored();
    }

    private void OnGUI()
    {
        if (Plugin.IsHeadlessModeActive) return;
        ProfilerHud.Render();
    }
}
