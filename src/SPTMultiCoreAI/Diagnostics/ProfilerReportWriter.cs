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

        var inv = CultureInfo.InvariantCulture;
        bool hasHooks = s.HookTier != ProfilerHookTier.Off && s.AttachedHooks > 0;
        string stealStr = s.StealSpinPatched ? "0x7F(Patched)" : "0x0A(Vanilla)";
        string posStr = s.HasPlayerPose
            ? string.Format(inv, "({0:F1}, {1:F1}, {2:F1})", s.PlayerPosX, s.PlayerPosY, s.PlayerPosZ)
            : "unknown";
        string yawStr = s.HasPlayerPose ? string.Format(inv, "{0:F1}°", s.PlayerYawDeg) : "unknown";
        string opticStr = s.OpticActiveFraction > 0.005
            ? string.Format(inv, "ON ({0:F0}% of window)", s.OpticActiveFraction * 100.0)
            : (s.OpticActiveNow ? "ON" : "OFF");

        var sb = new StringBuilder(4096);
        sb.AppendLine($"# Profiler Report v3 ({tag} | {s.M1StageTag})");
        sb.AppendLine();
        sb.AppendLine($"- **Captured (Local)**: `{DateTime.Now:yyyy-MM-dd HH:mm:ss}` | **Plugin**: `v{Plugin.PluginVersion}` | **ConfigHash**: `{s.ConfigHash}`");
        sb.AppendLine($"- **Scene**: `{s.SceneName}` | **Window**: `{s.SampleFrames} frames` (`{s.WindowDurationSec:F2} s`)");
        sb.AppendLine($"- **Player Pose**: `Pos={posStr}` | `Yaw={yawStr}` | **OpticActive**: `{opticStr}`");
        sb.AppendLine($"- **Optimization Stage**: `{ModConfig.M1Stage.Value}` (`{s.M1StageTag}`) | **Affinity**: `{AffinityTuner.StatusShort}` | **IsoMode**: `{s.IsoMode}`");
        sb.AppendLine($"- **V2.6 A/B Controls**: `SpinUs={s.SpinUs}` | `StealSpin={stealStr}` | `T2Parallel={s.T2ParallelActive}` | `NativeVP(bit37)={s.NativeVisualPropActive}` | `Flags=0x{s.ActiveFlags:X10}`");
        sb.AppendLine($"- **AI & LOD Avg**: `Alive={s.AvgAliveAi:F1}` | `Combat={s.AvgCombatAi:F1}` | **`ActiveNonT3(T0+T1+T2)={s.AvgVisibleAi:F1}`** (`T0={s.AvgT0:F1}`, `T1={s.AvgT1:F1}`, `T2={s.AvgT2:F1}`, `T3={s.AvgT3:F1}`) | `CulledHidden={s.AvgCulledAi:F1}` | `RayOccHidden={BodyLodController.CountRayOccluded}` | `OpticWakes={BodyLodController.CountOpticWakes}` | `HitWakes={BodyLodController.CountHitWakes}`");

        if (NativeBridge.IsLoaded)
        {
            var ns = NativeBridge.GetStats();
            ulong winSpinTotal = s.WindowSpinWakes + s.WindowSpinSleeps;
            double winSpinHitPct = winSpinTotal > 0 ? s.WindowSpinWakes * 100.0 / winSpinTotal : 0.0;
            double winSpinCores = s.WindowDurationSec > 0.01 ? (s.WindowSpinTotalUs / 1_000_000.0) / s.WindowDurationSec : 0.0;

            sb.AppendLine($"- **Window Spin Telemetry (V26-P0-1)**: `Wakes={s.WindowSpinWakes}/{winSpinTotal} ({winSpinHitPct:F1}%)` | `SpinTime={s.WindowSpinTotalUs:N0} us ({s.WindowSpinTotalUs / 1000.0:F1} ms)` | `EstSpinCores≈{winSpinCores:F2} cores`");
            sb.AppendLine($"- **Rust Native M4 v1 (`Mask=0x{ns.InstalledMask:X10}` / `Flags=0x{s.ActiveFlags:X10}`)**: `{NativeBridge.BuildHudStatusLine()}` (`U1Anim={ns.U1AnimSkipped}skip/{ns.U1AnimStepped}step`, `U1Graph={ns.U1GraphSkipped}skip/{ns.U1GraphStepped}step`, `U2TSO={ns.U2Patched}`, `U3Light={ns.U3Patched}({ns.U3ListCount}/{ns.U3DenseCount})`, `U4AVX2={ns.U4LodBatches}b/{ns.U4LodAvx2Fast}fast/{ns.U4LodFallback}fb`, `G1aGnd={ns.G1aGroundHits}/{ns.G1aGroundTotal}`, `G1bPose={ns.G1bPoseSnapped}snap/{ns.G1bPoseBlockedSkipped}blk/{ns.G1bPoseTotal}`, `G1cHost={ns.G1cHostilitySkipped}/{ns.G1cHostilityTotal}`)");
            sb.AppendLine($"- **Rust Native V2/v2.5/v2.6 Takeovers**: `P101Sync={ns.P101SyncSkipped}/{ns.P101SyncTotal}`, `P102CC={ns.P102CcRaySkipped}`, `P103Aud={ns.P103AudioHits}`, `P104Muz={ns.P104MuzzleSkipped}`, `P105(Ext={ns.P105ExtHits}/CC={ns.P105CcHits}/Wpn={ns.P105WpnSkipped})`, `P107Heat={ns.P107OverheatSkipped}`, `P108(Hide={ns.P108HideoutSkipped}/BSrc={ns.P108BetterSrcSkipped}/Mag={ns.P108SpringMagSkipped})`, `P201(Stand={ns.P201CanStandHits}/Fol={ns.P201FoliageSkipped})`, `P202(Heal={ns.P202HealSkipped}/SurgLog={ns.P202SurgLogSkipped})`, `P203aMeas={ns.P203aMeasureBypassed}(Spec={NativeBridge.SpecializedMeasureStepHooked})`, `P204aTask={ns.P204aNoAllocCalls}`, `P207aNav={ns.P207aNavMeshReused}`, `P301Cld={ns.P301CloudsSkipped}`, `P303Scp={ns.P303ScopeCulled}`, `P305Blit={ns.P305BlittableHits}`, `P306aMask={ns.P306aSoftMaskSkipped}`, `P309Wth={ns.P309WeatherSkipped}`, `P401IK={ns.P401FbbikSkipped}`, `P402Flr={ns.P402FlaresParallel}`, `DebugNop={ns.DebugNopActive}` | `v2.1(Aim={ns.V21SetAimSkipped}/Dep={ns.V21DepenetrationSkipped}/HS={ns.V21HealthStaminaSkipped}/Mlf={ns.V21MalfunctionSkipped})` | `v2.2(SpinWake={ns.V22SpinWakes}/{ns.V22SpinWakes + ns.V22SpinSleeps}/SpinTotUs={ns.V26SpinTotalUs}/CullAVX2={ns.V22CullBatches}b/{ns.V22CullAvx2Scanned})` | `v2.5(MXR={ns.V25MetaXrSkipped}/IK={ns.V25SceneIkDirect}/LtC={ns.V25LightCacheHits}/{ns.V25LightFastPasses}/OLod={ns.V25OpticLodSkipped}/VP={ns.V25VisualSkipped}/{ns.V25PropSkipped}/OShd={OpticCameraOptimizer.ShadowReliefPasses})` | `v3.1(MLod={ns.V31MainLodSkipped}/{ns.V31MainLodMissMove}+{ns.V31MainLodMissFade}f)`");
            if (ModConfig.IsV3Active)
            {
                sb.AppendLine($"- **V3.2 True Multi-Core AI**: `{NativeBridge.BuildV3HudStatusLine()}` (`CoversUploaded={MultiCore.MultiCoreBrainCoordinator.UploadedCoverCount}`, `McDispatches={ns.V30McDispatches}`, `IntentsValid={ns.V30McIntentsValid}`, `IntentsExpired={ns.V30McIntentsExpired}`, `CoverFastPath={MultiCore.MultiCoreCoverPatches.FastPathHits}/{MultiCore.MultiCoreCoverPatches.FastPathAttempts}`, `BatchRayBatches={MultiCore.AsyncBatchRaycastPool.TotalBatchesDispatched}`, `BatchRayHits={MultiCore.AsyncBatchRaycastPool.TotalCacheHits}`, `NativeRayHits={ns.V32RayVisionHits}v+{ns.V32RayCoverHits}c/{ns.V32RayMisses}m`, `NativeRayPub={ns.V32RayBatchPublished}`)");
            }
        }
        sb.AppendLine($"- **Shadows & Loot (`E0-3` / `P3-08`)**: `GlobalShd={GlobalShadowOptimizer.BuildTelemetryShort()}` | `OpticShd={ModConfig.V25OpticShadowMode.Value}({OpticCameraOptimizer.ShadowReliefPasses}p)` | `LootShd={LootShadowOptimizer.BuildTelemetryShort()}`");
        sb.AppendLine($"- **HookTier**: `{s.HookTier}` (`{s.AttachedHooks}/{s.AttemptedHooks}` profiler hooks) | **MyAILimit Detected**: `{Plugin.MyAILimitDetected}`");
        sb.AppendLine();

        sb.AppendLine("## 1. Frame Time & Window Summary");
        sb.AppendLine();
        sb.AppendLine("| Metric | Value | Notes |");
        sb.AppendLine("| :--- | :---: | :--- |");
        sb.AppendLine($"| **Avg FPS / 1% Low FPS** | **`{s.AvgFps:F1}` / `{s.OnePercentLowFps:F1}`** | Window={s.SampleFrames} frames ({s.WindowDurationSec:F2} s) |");
        sb.AppendLine($"| **Frame Time (Avg / P50 / P95 / P99)** | `{s.AvgFrameMs:F2}` / `{s.P50FrameMs:F2}` / `{s.P95FrameMs:F2}` / `{s.P99FrameMs:F2} ms` | Wall-clock `Stopwatch` |");

        if (s.HasSceneBaseline)
        {
            sb.AppendLine($"| **Scene 0-AI Measured Baseline (`{s.SceneName}`)** | `{s.BaselineNoAiMs:F2} ms` | From `MapBaselineNoAiMs` |");
            sb.AppendLine($"| **Delta vs Scene 0-AI Baseline** | **`{s.DeltaVsBaselineMs:F2} ms`** | `AvgFrameMs - SceneBaseline` |");
        }

        if (hasHooks)
        {
            sb.AppendLine($"| **Tracked Brain Root (Non-Overlap)** | `{s.BrainRootMs:F2} ms` ({Pct(s.BrainRootMs, s.AvgFrameMs)}) | `BotsController.UpdateByUnity` |");
            sb.AppendLine($"| **Tracked AI Body Roots (Non-Overlap)** | `{s.BodyRootMs:F2} ms` ({Pct(s.BodyRootMs, s.AvgFrameMs)}) | AI `Player` lifecycle + `LocalSceneIkBatch` |");
            sb.AppendLine($"| **Tracked Managed AI Total (Non-Overlap)** | **`{s.ManagedAiTotalMs:F2} ms`** ({Pct(s.ManagedAiTotalMs, s.AvgFrameMs)}) | Strict call-depth non-overlapping sum |");
            if (s.HasSceneBaseline)
            {
                sb.AppendLine($"| **Residual Unhooked Delta** | **`{s.ResidualUnhookedMs:F2} ms`** ({Pct(s.ResidualUnhookedMs, s.AvgFrameMs)}) | `DeltaVsBaseline - ManagedAI` (PhysX/Anim/Render/Other) |");
            }
            sb.AppendLine($"| **Diagnostic World Subsystems (Info)** | `{s.WorldSubsystemsTotalMs:F2} ms` ({Pct(s.WorldSubsystemsTotalMs, s.AvgFrameMs)}) | MainPlayer + GameWorld + GPUCull + Lighting + Sky/Weather + Cam/Optic + PostFx + Audio + Culling |");
        }
        sb.AppendLine();

        if (hasHooks)
        {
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
        }
        else
        {
            sb.AppendLine("> `HookTier=Off` (0 Harmony profiler hooks attached): per-method managed breakdown table omitted to avoid all-zero noise.");
            sb.AppendLine();
        }

        if (ProfilerPatches.FailedHooks.Count > 0)
        {
            sb.AppendLine("## 3. Unattached / Failed Hooks");
            foreach (var f in ProfilerPatches.FailedHooks)
            {
                sb.AppendLine($"- `{f}`");
            }
        }

        string stagePart = SanitizeFilePart(s.M1StageTag);
        string mdPath = WriteMarkdownReport($"profiler_v3_{stagePart}_{s.ConfigHash}_{s.HookTier}", sb.ToString());
        AppendCsvRowV3(s, tag);
        Plugin.LogSource.LogInfo($"[ReportWriter] Profiler v3 report written -> {mdPath}");
        return mdPath;
    }

    private static void AppendCsvRowV3(ProfilerSnapshot s, string tag)
    {
        try
        {
            string dir = EnsureOutputDirectory();
            string csvPath = Path.Combine(dir, "profiler_history_v3.csv");
            bool writeHeader = !File.Exists(csvPath);

            var sb = new StringBuilder(1024);
            if (writeHeader)
            {
                sb.AppendLine(
                    "Timestamp,Tag,PluginVersion,ConfigHash,M1Stage,Scene,HookTier,Frames,WindowSec," +
                    "SpinUs,StealSpinPatch,IsoMode,T2Parallel,NativeVP,ActiveFlagsHex," +
                    "AliveAI,CombatAI,VisibleAI,AvgT0,AvgT1,AvgT2,AvgT3,OpticActive,PlayerPos,PlayerYaw," +
                    "AvgFPS,OnePctLowFPS,AvgFrameMs,P50Ms,P95Ms,P99Ms,SceneBaselineMs," +
                    "SpinWakes,SpinSleeps,SpinTotalUs,BrainRootMs,BodyRootMs,ManagedAiMs");
            }

            var inv = CultureInfo.InvariantCulture;
            string posField = s.HasPlayerPose
                ? string.Format(inv, "{0:F1};{1:F1};{2:F1}", s.PlayerPosX, s.PlayerPosY, s.PlayerPosZ)
                : "";
            string yawField = s.HasPlayerPose ? s.PlayerYawDeg.ToString("F1", inv) : "";
            string opticField = s.OpticActiveFraction > 0.005
                ? s.OpticActiveFraction.ToString("F2", inv)
                : (s.OpticActiveNow ? "1.00" : "0.00");
            string baseField = s.HasSceneBaseline ? s.BaselineNoAiMs.ToString("F2", inv) : "";

            sb.AppendFormat(inv,
                "{0:yyyy-MM-dd HH:mm:ss},{1},{2},{3},{4},{5},{6},{7},{8:F2}," +
                "{9},{10},{11},{12},{13},0x{14:X10}," +
                "{15:F1},{16:F1},{17:F1},{18:F1},{19:F1},{20:F1},{21:F1},{22},{23},{24}," +
                "{25:F2},{26:F2},{27:F3},{28:F3},{29:F3},{30:F3},{31}," +
                "{32},{33},{34},{35:F3},{36:F3},{37:F3}",
                DateTime.Now,
                SanitizeFilePart(tag),
                Plugin.PluginVersion,
                s.ConfigHash ?? "",
                SanitizeFilePart(s.M1StageTag),
                SanitizeFilePart(s.SceneName),
                s.HookTier,
                s.SampleFrames,
                s.WindowDurationSec,
                s.SpinUs,
                s.StealSpinPatched ? 1 : 0,
                s.IsoMode,
                s.T2ParallelActive ? 1 : 0,
                s.NativeVisualPropActive ? 1 : 0,
                s.ActiveFlags,
                s.AvgAliveAi,
                s.AvgCombatAi,
                s.AvgVisibleAi,
                s.AvgT0,
                s.AvgT1,
                s.AvgT2,
                s.AvgT3,
                opticField,
                posField,
                yawField,
                s.AvgFps,
                s.OnePercentLowFps,
                s.AvgFrameMs,
                s.P50FrameMs,
                s.P95FrameMs,
                s.P99FrameMs,
                baseField,
                s.WindowSpinWakes,
                s.WindowSpinSleeps,
                s.WindowSpinTotalUs,
                s.BrainRootMs,
                s.BodyRootMs,
                s.ManagedAiTotalMs);
            sb.AppendLine();

            File.AppendAllText(csvPath, sb.ToString(), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[ReportWriter] Failed to append CSV v3: {ex.Message}");
        }
    }

    private static string Pct(double part, double total)
    {
        if (total <= 0.001) return "0.0%";
        return $"{part * 100.0 / total:F1}%";
    }
}
