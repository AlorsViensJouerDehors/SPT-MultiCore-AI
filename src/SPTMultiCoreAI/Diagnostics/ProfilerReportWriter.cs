using System;
using System.Globalization;
using System.IO;
using System.Text;
using SPTMultiCoreAI.BodyLod;
using SPTMultiCoreAI.Core;
using SPTMultiCoreAI.Native;
using SPTMultiCoreAI.Rendering;

namespace SPTMultiCoreAI.Diagnostics;

internal static class ProfilerReportWriter
{
    private static string EnsureOutputDirectory()
    {
        string dir = ModConfig.ReportOutputDir.Value;
        if (string.IsNullOrWhiteSpace(dir))
        {
            dir = ModConfig.ResolveDefaultLogsDir();
        }

        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string SanitizeFilePart(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "unknown";
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
        }
        return sb.ToString();
    }

    internal static string WriteMarkdownReport(string prefix, string content)
    {
        try
        {
            string dir = EnsureOutputDirectory();
            string scene = SanitizeFilePart(RaidContext.ActiveSceneName);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string path = Path.Combine(dir, $"{prefix}_{scene}_{stamp}.md");
            File.WriteAllText(path, content, Encoding.UTF8);
            return path;
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogError($"[ReportWriter] Failed to write {prefix}: {ex.Message}");
            return string.Empty;
        }
    }

    internal static string WriteProfilerSnapshot(ProfilerSnapshot s, string tag)
    {
        if (s == null || s.SampleFrames <= 0)
        {
            Plugin.LogSource.LogWarning("[ReportWriter] No profiler frames captured yet.");
            return string.Empty;
        }

        var sb = new StringBuilder(4096);
        sb.AppendLine($"# Closed-Loop Profiler Report ({tag} | {s.M1StageTag})");
        sb.AppendLine();
        sb.AppendLine($"- **Captured (Local)**: `{DateTime.Now:yyyy-MM-dd HH:mm:ss}` | **Plugin**: `v{Plugin.PluginVersion}`");
        sb.AppendLine($"- **Scene**: `{s.SceneName}` | **Frames Sampled**: `{s.SampleFrames}`");
        sb.AppendLine($"- **Optimization Stage**: `{ModConfig.M1Stage.Value}` (`{s.M1StageTag}`) | **Affinity**: `{AffinityTuner.StatusShort}`");
        sb.AppendLine($"- **LOD Avg Distribution**: `T0={s.AvgT0:F1}` | `T1={s.AvgT1:F1}` | `T2={s.AvgT2:F1}` | `T3={s.AvgT3:F1}` | `OpticWakes={BodyLodController.CountOpticWakes}` | `HitWakes={BodyLodController.CountHitWakes}`");
        if (NativeBridge.IsLoaded)
        {
            var ns = NativeBridge.GetStats();
            sb.AppendLine($"- **Rust Native M4 v1 (`Mask=0x{ns.InstalledMask:X7}` / `Flags=0x{NativeBridge.ActiveFlags:X7}`)**: `{NativeBridge.BuildHudStatusLine()}` (`U1Anim={ns.U1AnimSkipped}skip/{ns.U1AnimStepped}step`, `U1Graph={ns.U1GraphSkipped}skip/{ns.U1GraphStepped}step`, `U2TSO={ns.U2Patched}`, `U3Light={ns.U3Patched}({ns.U3ListCount}/{ns.U3DenseCount})`, `U4AVX2={ns.U4LodBatches}b/{ns.U4LodAvx2Fast}fast/{ns.U4LodFallback}fb`, `G1aGnd={ns.G1aGroundHits}/{ns.G1aGroundTotal}`, `G1bPose={ns.G1bPoseSnapped}snap/{ns.G1bPoseBlockedSkipped}blk/{ns.G1bPoseTotal}`, `G1cHost={ns.G1cHostilitySkipped}/{ns.G1cHostilityTotal}`)");
            sb.AppendLine($"- **Rust Native V2/v2.1/v2.2/v2.5 Takeovers**: `P101Sync={ns.P101SyncSkipped}/{ns.P101SyncTotal}`, `P102CC={ns.P102CcRaySkipped}`, `P103Aud={ns.P103AudioHits}`, `P104Muz={ns.P104MuzzleSkipped}`, `P105(Ext={ns.P105ExtHits}/CC={ns.P105CcHits}/Wpn={ns.P105WpnSkipped})`, `P107Heat={ns.P107OverheatSkipped}`, `P108(Hide={ns.P108HideoutSkipped}/BSrc={ns.P108BetterSrcSkipped}/Mag={ns.P108SpringMagSkipped})`, `P201(Stand={ns.P201CanStandHits}/Fol={ns.P201FoliageSkipped})`, `P202(Heal={ns.P202HealSkipped}/SurgLog={ns.P202SurgLogSkipped})`, `P203aMeas={ns.P203aMeasureBypassed}(Spec={NativeBridge.SpecializedMeasureStepHooked})`, `P204aTask={ns.P204aNoAllocCalls}`, `P207aNav={ns.P207aNavMeshReused}`, `P301Cld={ns.P301CloudsSkipped}`, `P303Scp={ns.P303ScopeCulled}`, `P305Blit={ns.P305BlittableHits}`, `P306aMask={ns.P306aSoftMaskSkipped}`, `P309Wth={ns.P309WeatherSkipped}`, `P401IK={ns.P401FbbikSkipped}`, `P402Flr={ns.P402FlaresParallel}`, `DebugNop={ns.DebugNopActive}` | `v2.1(Aim={ns.V21SetAimSkipped}/Dep={ns.V21DepenetrationSkipped}/HS={ns.V21HealthStaminaSkipped}/Mlf={ns.V21MalfunctionSkipped})` | `v2.2(SpinWake={ns.V22SpinWakes}/{ns.V22SpinWakes + ns.V22SpinSleeps}/CullAVX2={ns.V22CullBatches}b/{ns.V22CullAvx2Scanned})` | `v2.5(MXR={ns.V25MetaXrSkipped}/IK={ns.V25SceneIkDirect}/LtC={ns.V25LightCacheHits}/{ns.V25LightFastPasses}/OLod={ns.V25OpticLodSkipped}/VP={ns.V25VisualSkipped}/{ns.V25PropSkipped}/OShd={OpticCameraOptimizer.ShadowReliefPasses})`");
        }
        sb.AppendLine($"- **V2.5 Shadows & Loot (`E0-3` / `P3-08`)**: `GlobalShd={GlobalShadowOptimizer.BuildTelemetryShort()}` | `OpticShd={ModConfig.V25OpticShadowMode.Value}({OpticCameraOptimizer.ShadowReliefPasses}p)` | `LootShd={LootShadowOptimizer.BuildTelemetryShort()}`");
        sb.AppendLine($"- **HookTier**: `{s.HookTier}` (`{s.AttachedHooks}/{s.AttemptedHooks}` profiler hooks) | **Total Hook Calls/Frame**: `{s.TotalHookCallsPerFrame:F1}`");
        sb.AppendLine($"- **AI Avg Counts**: `Alive={s.AvgAliveAi:F1}` | `Combat={s.AvgCombatAi:F1}` | `StandByPaused={s.AvgPausedAi:F1}` | `CulledHidden={s.AvgCulledAi:F1}`");
        sb.AppendLine($"- **MyAILimit Detected**: `{Plugin.MyAILimitDetected}`");
        sb.AppendLine();

        sb.AppendLine("## 1. Frame Time & Closed-Loop Ledger");
        sb.AppendLine();
        sb.AppendLine("| Metric | Value | Notes |");
        sb.AppendLine("| :--- | :---: | :--- |");
        sb.AppendLine($"| **Avg FPS / 1% Low FPS** | **`{s.AvgFps:F1}` / `{s.OnePercentLowFps:F1}`** | Window={s.SampleFrames} frames |");
        sb.AppendLine($"| **Frame Time (Avg / P50 / P95 / P99)** | `{s.AvgFrameMs:F2}` / `{s.P50FrameMs:F2}` / `{s.P95FrameMs:F2}` / `{s.P99FrameMs:F2} ms` | Wall-clock `Stopwatch` |");
        sb.AppendLine($"| **0-AI Baseline (Configured)** | `{s.BaselineNoAiMs:F2} ms` | Editable in config |");
        sb.AppendLine($"| **Total Estimated AI Overhead** | **`{s.TotalAiOverheadMs:F2} ms`** | `AvgFrameMs - Baseline` |");
        sb.AppendLine($"| **Tracked Brain Root (Non-Overlap)** | `{s.BrainRootMs:F2} ms` ({Pct(s.BrainRootMs, s.AvgFrameMs)}) | `BotsController.UpdateByUnity` |");
        sb.AppendLine($"| **Tracked AI Body Roots (Non-Overlap)** | `{s.BodyRootMs:F2} ms` ({Pct(s.BodyRootMs, s.AvgFrameMs)}) | AI `Player` lifecycle + `LocalSceneIkBatch` |");
        sb.AppendLine($"| **Tracked Managed AI Total (Non-Overlap)** | **`{s.ManagedAiTotalMs:F2} ms`** ({Pct(s.ManagedAiTotalMs, s.AvgFrameMs)}) | Strict call-depth non-overlapping sum |");
        sb.AppendLine($"| **Estimated Native C++ Black-Box** | **`{s.EstimatedNativeBlackBoxMs:F2} ms`** ({Pct(s.EstimatedNativeBlackBoxMs, s.AvgFrameMs)}) | PhysX / Animator / Render / Unhooked World overhead |");
        sb.AppendLine($"| **Diagnostic World Subsystems (Info)** | `{s.WorldSubsystemsTotalMs:F2} ms` ({Pct(s.WorldSubsystemsTotalMs, s.AvgFrameMs)}) | MainPlayer + GameWorld + GPUCull + Lighting + Sky/Weather + Cam/Optic + PostFx + Audio + Culling |");
        sb.AppendLine();

        sb.AppendLine("## 2. Hierarchical Method Breakdown (Inclusive per Slot)");
        sb.AppendLine();
        sb.AppendLine("| Category | Method / Slot | Avg ms/frame | % Frame | Calls/frame | Avg us/call |");
        sb.AppendLine("| :--- | :--- | :---: | :---: | :---: | :---: |");

        foreach (var info in ProfileSlotRegistry.All)
        {
            int idx = (int)info.Slot;
            double ms = s.SlotAvgMs[idx];
            double calls = s.SlotAvgCalls[idx];
            double usPerCall = calls > 0.0001 ? (ms * 1000.0) / calls : 0.0;
            string indent = info.IndentLevel > 0 ? new string('-', info.IndentLevel * 2) + " " : "";
            string cat = info.Category.ToString();
            sb.AppendLine($"| `{cat}` | `{indent}{info.DisplayName}` | `{ms:F3}` | {Pct(ms, s.AvgFrameMs)} | `{calls:F1}` | `{usPerCall:F1}` |");
        }

        sb.AppendLine($"| `Residual` | `Brain.Unattributed (UpdateByUnity - direct children)` | `{s.BrainUnattributedMs:F3}` | {Pct(s.BrainUnattributedMs, s.AvgFrameMs)} | `-` | `-` |");
        sb.AppendLine($"| `Residual` | `Body.Unattributed (BodyRoots - direct children)` | `{s.BodyUnattributedMs:F3}` | {Pct(s.BodyUnattributedMs, s.AvgFrameMs)} | `-` | `-` |");
        sb.AppendLine();

        if (ProfilerPatches.FailedHooks.Count > 0)
        {
            sb.AppendLine("## 3. Unattached / Failed Hooks");
            foreach (var f in ProfilerPatches.FailedHooks)
            {
                sb.AppendLine($"- `{f}`");
            }
        }

        string stagePart = SanitizeFilePart(s.M1StageTag);
        string mdPath = WriteMarkdownReport($"profiler_{stagePart}_{s.HookTier}", sb.ToString());
        AppendCsvRow(s, tag);
        Plugin.LogSource.LogInfo($"[ReportWriter] Profiler report written -> {mdPath}");
        return mdPath;
    }

    private static void AppendCsvRow(ProfilerSnapshot s, string tag)
    {
        try
        {
            string dir = EnsureOutputDirectory();
            string csvPath = Path.Combine(dir, "profiler_history_v2.csv");
            bool writeHeader = !File.Exists(csvPath);

            var sb = new StringBuilder(640);
            if (writeHeader)
            {
                sb.Append("Timestamp,Tag,M1Stage,Scene,HookTier,Frames,AliveAI,CombatAI,PausedAI,CulledAI,AvgT0,AvgT1,AvgT2,AvgT3,AvgFPS,OnePctLowFPS,AvgFrameMs,P95Ms,BaselineMs,BrainRootMs,BodyRootMs,ManagedAiMs,BlackBoxMs,HookCallsPerFrame");
                foreach (var info in ProfileSlotRegistry.All)
                {
                    sb.Append(',').Append(info.Slot);
                }
                sb.AppendLine();
            }

            var inv = CultureInfo.InvariantCulture;
            sb.AppendFormat(inv, "{0:yyyy-MM-dd HH:mm:ss},{1},{2},{3},{4},{5},{6:F1},{7:F1},{8:F1},{9:F1},{10:F1},{11:F1},{12:F1},{13:F1},{14:F2},{15:F2},{16:F3},{17:F3},{18:F2},{19:F3},{20:F3},{21:F3},{22:F3},{23:F1}",
                DateTime.Now, tag, SanitizeFilePart(s.M1StageTag), SanitizeFilePart(s.SceneName), s.HookTier, s.SampleFrames,
                s.AvgAliveAi, s.AvgCombatAi, s.AvgPausedAi, s.AvgCulledAi,
                s.AvgT0, s.AvgT1, s.AvgT2, s.AvgT3,
                s.AvgFps, s.OnePercentLowFps, s.AvgFrameMs, s.P95FrameMs, s.BaselineNoAiMs,
                s.BrainRootMs, s.BodyRootMs, s.ManagedAiTotalMs, s.EstimatedNativeBlackBoxMs, s.TotalHookCallsPerFrame);

            for (int i = 0; i < (int)ProfileSlot.Count; i++)
            {
                sb.Append(',').Append(s.SlotAvgMs[i].ToString("F4", inv));
            }
            sb.AppendLine();

            File.AppendAllText(csvPath, sb.ToString(), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[ReportWriter] Failed to append CSV: {ex.Message}");
        }
    }

    private static string Pct(double part, double total)
    {
        if (total <= 0.001) return "0.0%";
        return $"{part * 100.0 / total:F1}%";
    }
}
