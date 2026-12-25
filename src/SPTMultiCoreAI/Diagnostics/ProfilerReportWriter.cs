using System;
using System.Globalization;
using System.IO;
using System.Text;
using SPTMultiCoreAI.Core;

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
        sb.AppendLine($"# M0 Closed-Loop Profiler Report ({tag})");
        sb.AppendLine();
        sb.AppendLine($"- **Captured (Local)**: `{DateTime.Now:yyyy-MM-dd HH:mm:ss}`");
        sb.AppendLine($"- **Scene**: `{s.SceneName}` | **Frames Sampled**: `{s.SampleFrames}`");
        sb.AppendLine($"- **HookTier**: `{s.HookTier}` (`{s.AttachedHooks}/{s.AttemptedHooks}` hooks) | **Total Hook Calls/Frame**: `{s.TotalHookCallsPerFrame:F1}`");
        sb.AppendLine($"- **AI Avg Counts**: `Alive={s.AvgAliveAi:F1}` | `Combat={s.AvgCombatAi:F1}` | `StandByPaused={s.AvgPausedAi:F1}` | `CulledHidden={s.AvgCulledAi:F1}`");
        sb.AppendLine($"- **EngineAudit**: `{EngineAudit.LastShortStatus}` | **MyAILimit Detected**: `{Plugin.MyAILimitDetected}`");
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
        sb.AppendLine($"| **Estimated Native C++ Black-Box** | **`{s.EstimatedNativeBlackBoxMs:F2} ms`** ({Pct(s.EstimatedNativeBlackBoxMs, s.AvgFrameMs)}) | PhysX / Animator / Render overhead of AI |");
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

        string mdPath = WriteMarkdownReport($"profiler_{s.HookTier}", sb.ToString());
        AppendCsvRow(s, tag);
        Plugin.LogSource.LogInfo($"[ReportWriter] Profiler report written -> {mdPath}");
        return mdPath;
    }

    private static void AppendCsvRow(ProfilerSnapshot s, string tag)
    {
        try
        {
            string dir = EnsureOutputDirectory();
            string csvPath = Path.Combine(dir, "profiler_history.csv");
            bool writeHeader = !File.Exists(csvPath);

            var sb = new StringBuilder(512);
            if (writeHeader)
            {
                sb.Append("Timestamp,Tag,Scene,HookTier,Frames,AliveAI,CombatAI,PausedAI,CulledAI,AvgFPS,OnePctLowFPS,AvgFrameMs,P95Ms,BaselineMs,BrainRootMs,BodyRootMs,ManagedAiMs,BlackBoxMs,HookCallsPerFrame");
                foreach (var info in ProfileSlotRegistry.All)
                {
                    sb.Append(',').Append(info.Slot);
                }
                sb.AppendLine();
            }

            var inv = CultureInfo.InvariantCulture;
            sb.AppendFormat(inv, "{0:yyyy-MM-dd HH:mm:ss},{1},{2},{3},{4},{5:F1},{6:F1},{7:F1},{8:F1},{9:F2},{10:F2},{11:F3},{12:F3},{13:F2},{14:F3},{15:F3},{16:F3},{17:F3},{18:F1}",
                DateTime.Now, tag, SanitizeFilePart(s.SceneName), s.HookTier, s.SampleFrames,
                s.AvgAliveAi, s.AvgCombatAi, s.AvgPausedAi, s.AvgCulledAi,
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
