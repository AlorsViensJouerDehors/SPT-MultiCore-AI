using System;
using System.Diagnostics;
using SPTMultiCoreAI.BodyLod;
using SPTMultiCoreAI.Diagnostics;
using UnityEngine;

namespace SPTMultiCoreAI.Core;

public class RuntimeBehaviour : MonoBehaviour
{
    private long _lastFrameTimestamp;
    private bool _auditCompletedThisRaid;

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
        AffinityTuner.ShutdownAndRestore();
        ProbeARaycastBatch.AbortAndDispose("RuntimeBehaviour.OnDestroy");
        ProbeBNavWorld.AbortAndDispose("RuntimeBehaviour.OnDestroy");
        RaidContext.ForceExitRaid("RuntimeBehaviour.OnDestroy");
    }

    private void HandleRaidEnter()
    {
        _auditCompletedThisRaid = false;
        BodyLodController.ResetAll("OnRaidEnter", restoreLivePlayers: false);
        AffinityTuner.ApplyCurrentPolicy("OnRaidEnter");
        HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);
        ProfilerHud.NotifyToast($"Raid started | M1Stage={ModConfig.M1Stage.Value} (Press {ModConfig.CycleM1StageKey.Value} to step M1a->M1b->M1c)", 8.0f);
    }

    private void HandleRaidExit()
    {
        _auditCompletedThisRaid = false;
        BodyLodController.ResetAll("OnRaidExit", restoreLivePlayers: false);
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

        ProbeARaycastBatch.Tick();
        ProbeBNavWorld.Tick();

        // Phase 2: Join .NET 10 worker and apply lightweight main-thread Body LOD state transitions
        BodyLodController.EndFrameApply();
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

                return;
            }

            if (Input.GetKeyDown(ModConfig.CycleM1StageKey.Value))
            {
                M1StagePreset next = ModConfig.M1Stage.Value switch
                {
                    M1StagePreset.Off => M1StagePreset.M1a_Affinity,
                    M1StagePreset.M1a_Affinity => M1StagePreset.M1b_BodyLod,
                    M1StagePreset.M1b_BodyLod => M1StagePreset.M1c_FullM1,
                    _ => M1StagePreset.Off
                };
                ModConfig.M1Stage.Value = next;
                // SettingChanged handler triggers AffinityTuner, restores vanilla if Off/M1a, and resets Profiler window
                ProfilerHud.NotifyToast($"M1 Stage -> {next} ({AffinityTuner.StatusShort}) | Window reset");
                Plugin.LogSource.LogInfo($"[M1 Stage] Switched -> {next} ({ModConfig.ActiveM1SummaryTag()})");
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
