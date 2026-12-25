using System;
using System.Diagnostics;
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
        ProbeARaycastBatch.AbortAndDispose("RuntimeBehaviour.OnDestroy");
        ProbeBNavWorld.AbortAndDispose("RuntimeBehaviour.OnDestroy");
        RaidContext.ForceExitRaid("RuntimeBehaviour.OnDestroy");
    }

    private void HandleRaidEnter()
    {
        _auditCompletedThisRaid = false;
        HierarchicalProfiler.ResetWindow();
    }

    private void HandleRaidExit()
    {
        _auditCompletedThisRaid = false;
        ProbeARaycastBatch.AbortAndDispose("OnRaidExit");
        ProbeBNavWorld.AbortAndDispose("OnRaidExit");
        HierarchicalProfiler.ResetWindow();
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

        // Auto-run EngineAudit once after first bots spawn and stabilize
        if (!_auditCompletedThisRaid &&
            ModConfig.AutoRunEngineAudit.Value &&
            RaidContext.HasSeenBotsThisRaid &&
            (Time.realtimeSinceStartup - RaidContext.FirstBotsRealtime) >= ModConfig.EngineAuditDelaySeconds.Value)
        {
            _auditCompletedThisRaid = true;
            EngineAudit.RunAndSave("Auto");
        }

        // Advance active multi-frame probes
        ProbeARaycastBatch.Tick();
        ProbeBNavWorld.Tick();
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
                HierarchicalProfiler.ResetWindow();
                ProfilerHud.ForceRefresh();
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
                string path = ProfilerReportWriter.WriteProfilerSnapshot(snap, "ManualF8");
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
