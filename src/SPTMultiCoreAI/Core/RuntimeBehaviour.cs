using System;
using System.Diagnostics;
using SPTMultiCoreAI.AsyncVision;
using SPTMultiCoreAI.BodyLod;
using SPTMultiCoreAI.Diagnostics;
using SPTMultiCoreAI.Native;
using SPTMultiCoreAI.Surgical;
using UnityEngine;

namespace SPTMultiCoreAI.Core;

public class RuntimeBehaviour : MonoBehaviour
{
    private long _lastFrameTimestamp;
    private bool _auditCompletedThisRaid;
    private bool _worldAuditCompletedThisRaid;
    private bool _lightO1ProbedThisRaid;
    private float _raidEnterRealtime;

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
        AsyncVisionBatcher.AbortAndDispose("RuntimeBehaviour.OnDestroy");
        SurgicalOptimizations.ResetAll();
        BodyLodController.ResetAll("RuntimeBehaviour.OnDestroy", restoreLivePlayers: false);
        NativeBridge.Shutdown();
        AffinityTuner.ShutdownAndRestore();
        ProbeARaycastBatch.AbortAndDispose("RuntimeBehaviour.OnDestroy");
        ProbeBNavWorld.AbortAndDispose("RuntimeBehaviour.OnDestroy");
        RaidContext.ForceExitRaid("RuntimeBehaviour.OnDestroy");
    }

    private void HandleRaidEnter()
    {
        _auditCompletedThisRaid = false;
        _worldAuditCompletedThisRaid = false;
        _lightO1ProbedThisRaid = false;
        _raidEnterRealtime = Time.realtimeSinceStartup;
        AsyncVisionBatcher.AbortAndDispose("OnRaidEnter");
        AsyncVisionBatcher.ResetStats();
        SurgicalOptimizations.ResetAll();
        BodyLodController.ResetAll("OnRaidEnter", restoreLivePlayers: false);
        NativeBridge.SetMainPlayer(RaidContext.MainPlayerPtr);
        NativeBridge.ResetRaidCaches();
        NativeBridge.ResetStats();
        NativeBridge.ApplyCurrentPolicy("OnRaidEnter");
        AffinityTuner.ApplyCurrentPolicy("OnRaidEnter");
        HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);
        ProfilerHud.NotifyToast($"Raid started | Stage={ModConfig.M1Stage.Value} ({AffinityTuner.StatusShort}) | Ins:Off/M1c/M3/M4, RAlt+F10:Workers", 8.0f);
    }

    private void HandleRaidExit()
    {
        _auditCompletedThisRaid = false;
        _worldAuditCompletedThisRaid = false;
        _lightO1ProbedThisRaid = false;
        AsyncVisionBatcher.AbortAndDispose("OnRaidExit");
        SurgicalOptimizations.ResetAll();
        BodyLodController.ResetAll("OnRaidExit", restoreLivePlayers: false);
        NativeBridge.SetMainPlayer(IntPtr.Zero);
        NativeBridge.RestoreLightO1ForMenu();
        NativeBridge.ResetRaidCaches();
        ProbeARaycastBatch.AbortAndDispose("OnRaidExit");
        ProbeBNavWorld.AbortAndDispose("OnRaidExit");
        HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);
    }

    private void Update()
    {
        long nowTs = Stopwatch.GetTimestamp();
        double frameMs = (nowTs - _lastFrameTimestamp) * 1000.0 / Stopwatch.Frequency;
        _lastFrameTimestamp = nowTs;

        // Commit previous frame's profiler accumulators and start clean frame
        if (RaidContext.IsInRaid && ModConfig.RuntimeActive.Value)
        {
            HierarchicalProfiler.EndFrameAndRecord(frameMs);
        }
        else
        {
            HierarchicalProfiler.DiscardCurrentFrame();
        }

        RaidContext.Tick();
        HandleHotkeys();

        if (!RaidContext.IsInRaid)
        {
            return;
        }

        // Complete M2c async vision raycasts dispatched during previous LateUpdate (overlapped with GPU/render)
        AsyncVisionBatcher.CompletePendingBatch();

        // Update M3 per-frame clock & alive-player count dirty guard for BotGroupHostility
        int aliveTotal = RaidContext.GameWorld?.AllAlivePlayersList?.Count ?? 0;
        SurgicalOptimizations.TickFrame(aliveTotal);

        // Phase 1: Snapshot AI & Dual-Frustum and dispatch .NET 10 background LOD worker early
        BodyLodController.BeginFrameUpdate();

        // Overlap auto-audit and probes with background LOD evaluation
        if (!_auditCompletedThisRaid &&
            ModConfig.AutoRunEngineAudit.Value &&
            RaidContext.HasSeenBotsThisRaid &&
            (Time.realtimeSinceStartup - RaidContext.FirstBotsRealtime) >= ModConfig.EngineAuditDelaySeconds.Value)
        {
            _auditCompletedThisRaid = true;
            EngineAudit.RunAndSave("Auto");
        }

        // M4-U3 LightManager O(1) probe: runs once per raid after 2.0s once scene lights are registered
        if (!_lightO1ProbedThisRaid &&
            ModConfig.IsM4Active &&
            ModConfig.M4U3LightO1.Value &&
            NativeBridge.HasU3LightSig &&
            (Time.realtimeSinceStartup - _raidEnterRealtime) >= 2.0f)
        {
            _lightO1ProbedThisRaid = true;
            NativeBridge.TryProbeAndEnableLightO1("RaidAuto2s");
        }

        // Auto WorldAudit (M3-Pre): runs once per raid after 6s (works in BOTH 0-AI and 30-AI raids!)
        if (!_worldAuditCompletedThisRaid &&
            ModConfig.AutoRunEngineAudit.Value &&
            (Time.realtimeSinceStartup - _raidEnterRealtime) >= 6.0f)
        {
            _worldAuditCompletedThisRaid = true;
            WorldAudit.RunAndSave("Auto");
        }

        ProbeARaycastBatch.Tick();
        ProbeBNavWorld.Tick();

        // Phase 2: Join .NET 10 worker and apply lightweight main-thread Body LOD state transitions
        BodyLodController.EndFrameApply();
    }

    private void LateUpdate()
    {
        if (!RaidContext.IsInRaid)
        {
            return;
        }

        // Dispatch M2c vision raycasts enqueued during this frame's BotsController/LookSensor onto Unity C++ Worker threads
        AsyncVisionBatcher.SchedulePendingBatch();
    }

    private void HandleHotkeys()
    {
        try
        {
            bool modifierHeld = Input.GetKey(ModConfig.ProbeModifierKey.Value);

            if (modifierHeld)
            {
                if (Input.GetKeyDown(ModConfig.EngineAuditKey.Value))
                {
                    EngineAudit.RunAndSave("Manual");
                    WorldAudit.RunAndSave("Manual");
                    return;
                }

                if (Input.GetKeyDown(ModConfig.ProbeAKey.Value))
                {
                    ProbeARaycastBatch.Start();
                    return;
                }

                if (Input.GetKeyDown(ModConfig.ProbeBKey.Value))
                {
                    ProbeBNavWorld.StartMainThreadProbe();
                    return;
                }

                if (Input.GetKeyDown(ModConfig.ProbeBOffThreadKey.Value))
                {
                    ProbeBNavWorld.StartOffThreadProbe();
                    return;
                }

                if (Input.GetKeyDown(ModConfig.CycleWorkersKey.Value))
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
                    ProfilerHud.NotifyToast($"M3b JobWorkerCount -> {nextW} ({AffinityTuner.StatusShort}) | Window reset");
                    Plugin.LogSource.LogInfo($"[M3b] Cycled JobWorkerCount {curW} -> {nextW} ({AffinityTuner.StatusShort})");
                    return;
                }

                return;
            }

            if (Input.GetKeyDown(ModConfig.CycleM1StageKey.Value))
            {
                bool anyM2Enabled = ModConfig.M2aEnable.Value || ModConfig.M2bEnable.Value || ModConfig.M2cEnable.Value;
                M1StagePreset next;
                if (!anyM2Enabled)
                {
                    // Clean production A/B cycle: Off -> M1c_FullM1 -> M3_FullM3 -> M4_FullM4 -> Off
                    next = ModConfig.M1Stage.Value switch
                    {
                        M1StagePreset.Off => M1StagePreset.M1c_FullM1,
                        M1StagePreset.M1c_FullM1 => M1StagePreset.M3_FullM3,
                        M1StagePreset.M3_FullM3 => M1StagePreset.M4_FullM4,
                        _ => M1StagePreset.Off
                    };
                }
                else
                {
                    next = ModConfig.M1Stage.Value switch
                    {
                        M1StagePreset.Off => M1StagePreset.M1c_FullM1,
                        M1StagePreset.M1a_Affinity => M1StagePreset.M1c_FullM1,
                        M1StagePreset.M1b_BodyLod => M1StagePreset.M1c_FullM1,
                        M1StagePreset.M1c_FullM1 => M1StagePreset.M2a_BrainThrottle,
                        M1StagePreset.M2a_BrainThrottle => M1StagePreset.M2b_SimBodyThrottle,
                        M1StagePreset.M2b_SimBodyThrottle => M1StagePreset.M2c_FullM2,
                        M1StagePreset.M2c_FullM2 => M1StagePreset.M3_FullM3,
                        M1StagePreset.M3_FullM3 => M1StagePreset.M4_FullM4,
                        _ => M1StagePreset.Off
                    };
                }
                ModConfig.M1Stage.Value = next;
                // SettingChanged handler triggers AffinityTuner, restores vanilla animators cleanly, resets M3 caches, and resets Profiler window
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

    private void OnGUI()
    {
        ProfilerHud.Render();
    }
}
