using System.IO;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace SPTMultiCoreAI.Core;

public enum ProfilerHookTier
{
    Off = 0,
    Coarse = 1,
    Detailed = 2
}

public enum HudDisplayMode
{
    Hidden = 0,
    Compact = 1,
    Detailed = 2
}

public enum M1StagePreset
{
    Off = 0,
    M1c_FullM1 = 1,
    M4_v1 = 2,
    V2_Full = 3,
    V3_Full = 4
}

public enum T3AnimatorThrottleMode
{
    Off = 0,
    ManualThrottle = 1
}

public enum CoreIsolationMode
{
    AllCores = 0,
    CoreIsolated = 1
}

public enum OpticShadowMode
{
    Vanilla = 0,
    Half = 1,
    Quarter = 2,
    Off = 3
}

public enum LootShadowMode
{
    Vanilla = 0,
    SmallOnly = 1,
    AllLoot = 2
}

public enum GlobalShadowMode
{
    Vanilla = 0,
    Adaptive = 1,
    Scale75 = 2,
    Scale50 = 3,
    Scale35 = 4,
    Custom = 5
}

public enum ShadowCascadeMode
{
    Vanilla = 0,
    TwoCascades = 1,
    NoCascades = 2
}

internal static class ModConfig
{
    internal const int CurrentConfigVersion = 1;

    // Minimal duck-typed tag recognized by BepInEx ConfigurationManager to hide internal keys from F12 UI
    private sealed class ConfigurationManagerAttributes
    {
        public bool? Browsable;
        public bool? ReadOnly;
    }

    // 0. Internal
    internal static ConfigEntry<int> ConfigVersion;

    // 1. General
    internal static ConfigEntry<bool> RuntimeActive;
    internal static ConfigEntry<M1StagePreset> M1Stage;
    internal static ConfigEntry<string> ReportOutputDir;

    // 2. Profiler (F8 / HUD)
    internal static ConfigEntry<ProfilerHookTier> HookTier;
    internal static ConfigEntry<float> BaselineNoAiFrameMs;
    internal static ConfigEntry<string> MapBaselineNoAiMs;
    internal static ConfigEntry<int> WindowFrames;
    internal static ConfigEntry<int> AutoLogEveryNWindows;

    // 3. HUD
    internal static ConfigEntry<HudDisplayMode> HudMode;
    internal static ConfigEntry<int> HudX;
    internal static ConfigEntry<int> HudY;

    // 4. Hotkeys
    internal static ConfigEntry<KeyCode> CycleHudKey;
    internal static ConfigEntry<KeyCode> ToggleRuntimeKey;
    internal static ConfigEntry<KeyCode> DumpReportKey;
    internal static ConfigEntry<KeyCode> CycleM1StageKey;
    internal static ConfigEntry<KeyCode> ModifierKey;
    internal static ConfigEntry<KeyCode> CycleWorkersKey;
    internal static ConfigEntry<KeyCode> CycleSpinUsKey;
    internal static ConfigEntry<KeyCode> ToggleStealSpinKey;
    internal static ConfigEntry<KeyCode> ToggleCoreIsoKey;
    internal static ConfigEntry<KeyCode> ToggleWindowFramesKey;
    internal static ConfigEntry<KeyCode> ToggleT2ParallelKey;
    internal static ConfigEntry<KeyCode> ToggleNativeVisualPropKey;

    // 6. M1a / M3b: CPU Affinity & Job Workers
    internal static ConfigEntry<bool> M1aEnable;
    internal static ConfigEntry<bool> M1aUnlockAllLogicalCores;
    internal static ConfigEntry<bool> M1aRespectExternalCcdAffinity;
    internal static ConfigEntry<int> M1aJobWorkerCount;
    internal static ConfigEntry<bool> M3bEnable;
    internal static ConfigEntry<int> M3bJobWorkerCount;

    // 7. M1b: Dual-Frustum Parallel LOD & Native Body/Animator Stripping
    internal static ConfigEntry<bool> M1bEnable;
    internal static ConfigEntry<bool> M1bUseBackgroundWorker;
    internal static ConfigEntry<float> M1bT0MaxDistance;
    internal static ConfigEntry<float> M1bT1MaxDistance;
    internal static ConfigEntry<float> M1bT3MinOffscreenDistance;
    internal static ConfigEntry<float> M1bT3MinOccludedDistance;
    internal static ConfigEntry<float> M1bCombatT0MaxDistance;
    internal static ConfigEntry<float> M1bHysteresisMeters;
    internal static ConfigEntry<float> M1bDowngradeCooldownSec;
    internal static ConfigEntry<bool> M1bStripEnabledAnimators;
    internal static ConfigEntry<bool> M1bDisableFarTriggerSearcher;
    internal static ConfigEntry<T3AnimatorThrottleMode> M1bT3AnimatorMode;
    internal static ConfigEntry<bool> M1bKeepT2NativeParallel;
    internal static ConfigEntry<int> M1bT2AnimatorStrideFrames;
    internal static ConfigEntry<int> M1bT3AnimatorStrideFrames;
    internal static ConfigEntry<bool> M1bSyncOfflineCulling;

    // 8. M1c: LateUpdate VisualPass/PropUpdate Throttling & Wakeup Guards
    internal static ConfigEntry<bool> M1cEnable;
    internal static ConfigEntry<bool> M1cThrottleT3VisualPass;
    internal static ConfigEntry<bool> M1cThrottleT3PropUpdate;
    internal static ConfigEntry<int> M1cT3VisualPassStrideFrames;
    internal static ConfigEntry<float> M1cHitWakeDurationSec;

    // 9. M4 (v1): Rust Native Engine Hooks
    internal static ConfigEntry<bool> M4Enable;
    internal static ConfigEntry<bool> M4U1AnimParallel;
    internal static ConfigEntry<bool> M4U2JobQueueTso;
    internal static ConfigEntry<bool> M4U3LightO1;
    internal static ConfigEntry<bool> M4U4LodAvx2;
    internal static ConfigEntry<bool> M4G1aGroundRayCache;
    internal static ConfigEntry<int> M4G1aGroundCacheMaxAgeMs;
    internal static ConfigEntry<bool> M4G1bPoseConverge;
    internal static ConfigEntry<bool> M4G1cHostilityRust;
    internal static ConfigEntry<int> M4G1cHostilityIntervalMs;

    // 10. V2: Verified Zero-Side-Effect BSG + Unity Native Takeovers
    internal static ConfigEntry<bool> V2Enable;
    internal static ConfigEntry<bool> V2P101SyncCoalesce;
    internal static ConfigEntry<bool> V2P102CcGrounded;
    internal static ConfigEntry<bool> V2P103AudioCullPos;
    internal static ConfigEntry<bool> V2P104MuzzleCool;
    internal static ConfigEntry<bool> V2P105PhysicsRust;
    internal static ConfigEntry<bool> V2P107OverheatCold;
    internal static ConfigEntry<bool> V2P108MiscCleanup;
    internal static ConfigEntry<bool> V2P201CanStandFoliage;
    internal static ConfigEntry<bool> V2P202HealLogFix;
    internal static ConfigEntry<bool> V2P203aMeasureStep;
    internal static ConfigEntry<bool> V2P204aAiTaskNoAlloc;
    internal static ConfigEntry<bool> V2P207aNavMeshReuse;
    internal static ConfigEntry<bool> V2P301Clouds10Hz;
    internal static ConfigEntry<bool> V2P303Scope6mCull;
    internal static ConfigEntry<bool> V2P305BlittableCache;
    internal static ConfigEntry<bool> V2P306aSoftMask5Hz;
    internal static ConfigEntry<bool> V2P309Weather10Hz;
    internal static ConfigEntry<bool> V2P401FbbikFarSkip;
    internal static ConfigEntry<bool> V2P402FlaresBatch;
    internal static ConfigEntry<bool> V2DebugSpamNop;
    // v2.1 precision cleanups
    internal static ConfigEntry<bool> V21SetAimDedup;
    internal static ConfigEntry<bool> V21FarDepenetrationSkip;
    internal static ConfigEntry<bool> V21FarHealthStamina4Hz;
    internal static ConfigEntry<bool> V21MalfunctionCache;
    // v2.2 UnityPlayer.dll engine-core surgery
    internal static ConfigEntry<bool> V22JobQueueSpin;
    internal static ConfigEntry<bool> V22CullFlagsAvx2;

    // 11. V2.5 / V2.6: Engine, Topology, SceneIk, Lights & PiP Optic
    internal static ConfigEntry<bool> V25MetaXrStaticThrottle;
    internal static ConfigEntry<bool> V25LodSmartCombatCull;
    internal static ConfigEntry<bool> V25P302ThrottleT3ArmsAnim;
    internal static ConfigEntry<bool> V26ThrottleT1ArmsAnim;
    internal static ConfigEntry<bool> V25M4U1ThrottleT2Parallel;
    internal static ConfigEntry<bool> V25NativeVisualProp;
    internal static ConfigEntry<bool> V25P401SceneIkDirect;
    internal static ConfigEntry<CoreIsolationMode> V25CoreIsolationMode;
    internal static ConfigEntry<int> V25JobQueueSpinUs;
    internal static ConfigEntry<bool> V26JobQueueStealSpinPatch;
    internal static ConfigEntry<bool> V25LightCullOpt;
    internal static ConfigEntry<bool> V25OpticLodCache;
    internal static ConfigEntry<OpticShadowMode> V25OpticShadowMode;

    // 12. V2.5 Wave 2: Optional Shadow & Loot Tradeoffs (Default Vanilla = Zero Visual Change)
    internal static ConfigEntry<LootShadowMode> V25LootShadowMode;
    internal static ConfigEntry<float> V25LootShadowMaxExtent;
    internal static ConfigEntry<GlobalShadowMode> V25GlobalShadowMode;
    internal static ConfigEntry<ShadowCascadeMode> V25ShadowCascadeMode;
    internal static ConfigEntry<float> V25ShadowOutdoorScale;
    internal static ConfigEntry<float> V25ShadowIndoorScale;

    // 13. Fika Headless Adapter
    internal static ConfigEntry<bool> HeadlessEnable;
    internal static ConfigEntry<bool> HeadlessFeedFarAiTables;
    internal static ConfigEntry<int> HeadlessStatsLogIntervalSec;

    // 14. V3.0: True Multi-Core AI Refactor (Fuse: V3Enable=false -> 100% v2.6.3 behavior)
    internal static ConfigEntry<bool> V3Enable;
    internal static ConfigEntry<bool> V3KinematicLocomotion;
    internal static ConfigEntry<int> V3T3KinematicStride;
    internal static ConfigEntry<int> V3T3BodyAnimStride;
    internal static ConfigEntry<bool> V3FarArmsLateThrottle;
    internal static ConfigEntry<bool> V3MultiCoreBrainPool;
    internal static ConfigEntry<int> V3BrainWorkerCount;
    internal static ConfigEntry<int> V3BrainIntervalMs;
    internal static ConfigEntry<bool> V3AsyncBatchRaycast;
    internal static ConfigEntry<bool> V32RayCacheConsumer;
    internal static ConfigEntry<bool> V32RayOcclusionLod;
    internal static ConfigEntry<bool> V32CoverFastPath;

    // 15. V3.1: Engine Wait-Reduction & Spatial Acceleration (active in V3_Full)
    internal static ConfigEntry<bool> V31MainLodCache;
    internal static ConfigEntry<float> V31MainLodMoveMeters;
    internal static ConfigEntry<int> V31MainLodMaxAgeMs;

    // Active stage helpers
    internal static bool IsM1aActive =>
        RuntimeActive.Value && M1Stage.Value >= M1StagePreset.M1c_FullM1 && M1aEnable.Value;

    internal static bool IsM1bActive =>
        RuntimeActive.Value && M1Stage.Value >= M1StagePreset.M1c_FullM1 && M1bEnable.Value;

    internal static bool IsM1cActive =>
        RuntimeActive.Value && M1Stage.Value >= M1StagePreset.M1c_FullM1 && M1cEnable.Value;

    internal static bool IsM3bActive =>
        RuntimeActive.Value && M1Stage.Value >= M1StagePreset.M4_v1 && M3bEnable.Value;

    internal static bool IsM4Active =>
        RuntimeActive.Value && M1Stage.Value >= M1StagePreset.M4_v1 && M4Enable.Value;

    internal static bool IsV2Active =>
        IsM4Active && M1Stage.Value >= M1StagePreset.V2_Full && V2Enable.Value;

    internal static bool IsV3Active =>
        IsV2Active && M1Stage.Value >= M1StagePreset.V3_Full && V3Enable.Value;

    internal static string ActiveM1SummaryTag()
    {
        if (!RuntimeActive.Value || M1Stage.Value == M1StagePreset.Off)
        {
            return "OFF";
        }

        string tag = M1Stage.Value.ToString();
        if (IsV2Active)
        {
            tag += $"_W{BodyLod.AffinityTuner.CurrentJobWorkerCount}_{(IsV3Active ? "V3MC" : "RustV2")}";
            if (V2P101SyncCoalesce.Value) tag += "_P101Sync";
            if (V2P102CcGrounded.Value) tag += "_P102CC";
            if (V2P105PhysicsRust.Value) tag += "_P105Phy";
            if (V2P301Clouds10Hz.Value) tag += "_P301Cld";
            if (V2P303Scope6mCull.Value) tag += "_P303Scp";
            if (V25GlobalShadowMode.Value != GlobalShadowMode.Vanilla) tag += $"_Shd{V25GlobalShadowMode.Value}";
            if (V25ShadowCascadeMode.Value != ShadowCascadeMode.Vanilla) tag += $"_Casc{V25ShadowCascadeMode.Value}";
            if (V25LootShadowMode.Value != LootShadowMode.Vanilla) tag += $"_P308{V25LootShadowMode.Value}";
        }
        else if (IsM4Active)
        {
            tag += $"_W{BodyLod.AffinityTuner.CurrentJobWorkerCount}_RustV1";
            if (M4U1AnimParallel.Value) tag += "_U1";
            if (M4U2JobQueueTso.Value) tag += "_U2";
            if (M4U3LightO1.Value) tag += "_U3";
            if (M4U4LodAvx2.Value) tag += "_U4";
        }
        else if (IsM1bActive)
        {
            tag += $"_Anim{M1bT3AnimatorMode.Value}_Cull{(M1bSyncOfflineCulling.Value ? 1 : 0)}";
        }
        return tag;
    }

    internal static string ResolveDefaultLogsDir()
    {
        return Path.Combine(BepInEx.Paths.GameRootPath, "SPT-MultiCore-AI", "logs");
    }

    /// <summary>
    /// Looks up a per-scene measured 0-AI baseline frame time (ms) from MapBaselineNoAiMs
    /// (format: "SceneA=7.40;SceneB=9.50"). Returns false if no measured baseline exists for this scene.
    /// </summary>
    internal static bool TryGetSceneBaselineNoAiMs(string sceneName, out double baselineMs)
    {
        baselineMs = 0.0;
        if (string.IsNullOrWhiteSpace(sceneName)) return false;
        string raw = MapBaselineNoAiMs?.Value;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string[] parts = raw.Split(new[] { ';', ',', '\n', '\r' }, System.StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            int eq = parts[i].IndexOf('=');
            if (eq <= 0 || eq >= parts[i].Length - 1) continue;
            string key = parts[i].Substring(0, eq).Trim();
            if (!key.Equals(sceneName, System.StringComparison.OrdinalIgnoreCase)) continue;

            string valStr = parts[i].Substring(eq + 1).Trim();
            if (double.TryParse(valStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed) &&
                parsed > 0.5 && parsed < 200.0)
            {
                baselineMs = parsed;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Deterministic 8-hex-char FNV-1a hash of the active performance-affecting configuration
    /// so every F8 report and profiler_history_v3.csv row can be grouped cleanly for A/B comparison.
    /// </summary>
    internal static string ComputeConfigHash()
    {
        string sig = string.Concat(
            "v=", Plugin.PluginVersion,
            "|act=", RuntimeActive.Value ? "1" : "0",
            "|stg=", (int)M1Stage.Value,
            "|w=", BodyLod.AffinityTuner.CurrentJobWorkerCount,
            "|iso=", (int)V25CoreIsolationMode.Value,
            "|flags=", Native.NativeBridge.ActiveFlags.ToString("X10"),
            "|spin=", V25JobQueueSpinUs.Value,
            "|stl=", V26JobQueueStealSpinPatch.Value ? "1" : "0",
            "|t2p=", V25M4U1ThrottleT2Parallel.Value ? "1" : "0",
            "|t1a=", V26ThrottleT1ArmsAnim.Value ? "1" : "0",
            "|vp=", V25NativeVisualProp.Value ? "1" : "0",
            "|smrt=", V25LodSmartCombatCull.Value ? "1" : "0",
            "|arms=", V25P302ThrottleT3ArmsAnim.Value ? "1" : "0",
            "|oshd=", (int)V25OpticShadowMode.Value,
            "|gshd=", (int)V25GlobalShadowMode.Value,
            "|casc=", (int)V25ShadowCascadeMode.Value,
            "|lshd=", (int)V25LootShadowMode.Value,
            "|hl=", Plugin.IsHeadlessModeActive ? "1" : "0",
            "|v3=", V3Enable.Value ? "1" : "0",
            "|kin=", V3KinematicLocomotion.Value ? "1" : "0",
            "|ks=", V3T3KinematicStride.Value,
            "|t3s=", V3T3BodyAnimStride.Value,
            "|arm=", V3FarArmsLateThrottle.Value ? "1" : "0",
            "|mcb=", V3MultiCoreBrainPool.Value ? "1" : "0",
            "|mcw=", V3BrainWorkerCount.Value,
            "|ray=", V3AsyncBatchRaycast.Value ? "1" : "0",
            "|rc=", V32RayCacheConsumer.Value ? "1" : "0",
            "|rocc=", V32RayOcclusionLod.Value ? "1" : "0",
            "|cfp=", V32CoverFastPath.Value ? "1" : "0",
            "|mlod=", V31MainLodCache.Value ? "1" : "0",
            "|mlm=", V31MainLodMoveMeters.Value.ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
            "|mla=", V31MainLodMaxAgeMs.Value);

        uint h = 2166136261u;
        for (int i = 0; i < sig.Length; i++)
        {
            h ^= sig[i];
            h *= 16777619u;
        }
        return h.ToString("X8");
    }

    internal static void Bind(ConfigFile config)
    {
        bool hadExistingCfg = File.Exists(config.ConfigFilePath);
        string defaultLogsDir = ResolveDefaultLogsDir();

        // === 0. Internal ===
        ConfigVersion = config.Bind(
            "0. Internal",
            "ConfigVersion",
            0,
            new ConfigDescription(
                "Internal config schema version for one-time migration on upgrade. Do not edit manually.",
                null,
                new ConfigurationManagerAttributes { Browsable = false, ReadOnly = true }));

        // === 1. General ===
        RuntimeActive = config.Bind(
            "1. General",
            "RuntimeActive",
            true,
            "总开关（局内按 F7 切换 Active / Paused；控制 Profiler 与优化模块全局启停）");

        M1Stage = config.Bind(
            "1. General",
            "M1Stage",
            M1StagePreset.V3_Full,
            "优化阶段档位（默认 V3_Full：全量 v3.1 多核/解耦运动学/主相机 LOD 快照 + v2.6 全部零副作用原生接管；局内按 Insert 在 Off -> M1c_FullM1 -> M4_v1 -> V2_Full -> V3_Full 之间无损热切换，切至 V2_Full 即可 100% 精确对照 v2.6.3 行为）");

        ReportOutputDir = config.Bind(
            "1. General",
            "ReportOutputDir",
            defaultLogsDir,
            "F8 性能报告与 CSV 输出目录（默认写入项目 SPT-MultiCore-AI\\logs）");

        // === 2. Profiler (F8 / HUD) ===
        HookTier = config.Bind(
            "2. Profiler (F8 / HUD)",
            "HookTier",
            ProfilerHookTier.Off,
            "启动时挂载的 Profiler Harmony 钩子级别（需重启生效）：Off=零钩子纯净游玩（默认），Coarse=顶层根节点，Detailed=全部父子节点");

        BaselineNoAiFrameMs = config.Bind(
            "2. Profiler (F8 / HUD)",
            "BaselineNoAiFrameMs",
            0f,
            new ConfigDescription(
                "[v2.6 已废弃] 请改用 MapBaselineNoAiMs 按地图填写 0-AI 实测基线（避免跨地图误导）",
                new AcceptableValueRange<float>(0.0f, 30.0f)));

        MapBaselineNoAiMs = config.Bind(
            "2. Profiler (F8 / HUD)",
            "MapBaselineNoAiMs",
            "",
            "v2.6 按地图记录的 0-AI 实测基线帧耗时 (ms)，格式示例：Shopping_Scripts=7.40;custom_Scripts=9.50（留空或未匹配当前地图时不显示基线差值）");

        WindowFrames = config.Bind(
            "2. Profiler (F8 / HUD)",
            "WindowFrames",
            120,
            new ConfigDescription(
                "每多少帧汇总一次统计窗口（默认 120 帧；支持 600 帧 ≈ 10s 固定点位基准，局内可按 RightAlt+F8 在 120/600 间即时切换）",
                new AcceptableValueRange<int>(30, 1200)));

        AutoLogEveryNWindows = config.Bind(
            "2. Profiler (F8 / HUD)",
            "AutoLogEveryNWindows",
            0,
            new ConfigDescription(
                "每隔 N 个窗口自动在 BepInEx 日志输出一行精简汇总（默认 0=关闭自动日志，仅手动按 F8 导出）",
                new AcceptableValueRange<int>(0, 20)));

        // === 3. HUD ===
        HudMode = config.Bind(
            "3. HUD",
            "HudMode",
            HudDisplayMode.Hidden,
            "HUD 显示模式（生产默认 Hidden 零 OnGUI 开销，局内按 F6 循环切换：Hidden / Compact / Detailed）");

        HudX = config.Bind(
            "3. HUD",
            "HudX",
            12,
            new ConfigDescription("HUD 左上角 X 坐标", new AcceptableValueRange<int>(0, 3840)));

        HudY = config.Bind(
            "3. HUD",
            "HudY",
            210,
            new ConfigDescription("HUD 左上角 Y 坐标", new AcceptableValueRange<int>(0, 2160)));

        // === 4. Hotkeys ===
        CycleHudKey = config.Bind(
            "4. Hotkeys",
            "CycleHudKey",
            KeyCode.F6,
            "循环切换 HUD 模式（Hidden / Compact / Detailed）");

        ToggleRuntimeKey = config.Bind(
            "4. Hotkeys",
            "ToggleRuntimeKey",
            KeyCode.F7,
            "实时切换插件总开关（Active / Paused）并重置当前采样窗口");

        DumpReportKey = config.Bind(
            "4. Hotkeys",
            "DumpReportKey",
            KeyCode.F8,
            "立即导出当前窗口 Profiler 报告 v3（Markdown + profiler_history_v3.csv）至 ReportOutputDir");

        CycleM1StageKey = config.Bind(
            "4. Hotkeys",
            "CycleM1StageKey",
            KeyCode.Insert,
            "局内无损循环切换优化档位（Off -> M1c_FullM1 -> M4_v1 -> V2_Full -> V3_Full -> Off）");

        ModifierKey = config.Bind(
            "4. Hotkeys",
            "ModifierKey",
            KeyCode.RightAlt,
            "组合功能键修饰键（配合 F5/F6/F7/F8/F9/F10/F11 进行局内同点位 A/B 热切换）");

        CycleWorkersKey = config.Bind(
            "4. Hotkeys",
            "CycleWorkersKey",
            KeyCode.F10,
            "组合键 [ModifierKey + 此键] 局内实时循环切换 JobWorkerCount（7 -> 6 -> 8 -> 11 -> 15）");

        CycleSpinUsKey = config.Bind(
            "4. Hotkeys",
            "CycleSpinUsKey",
            KeyCode.F5,
            "组合键 [ModifierKey + 此键] 局内实时循环 V25JobQueueSpinUs（0 -> 10 -> 20 -> 30 -> 60 us，V26-P0-1 自旋阶梯 A/B）");

        ToggleStealSpinKey = config.Bind(
            "4. Hotkeys",
            "ToggleStealSpinKey",
            KeyCode.F6,
            "组合键 [ModifierKey + 此键] 局内实时切换 Unity JobQueue::Steal 0x0A(原版) / 0x7F(补丁)（V26-P0-1）");

        ToggleCoreIsoKey = config.Bind(
            "4. Hotkeys",
            "ToggleCoreIsoKey",
            KeyCode.F7,
            "组合键 [ModifierKey + 此键] 局内实时切换核调度策略 AllCores / CoreIsolated（V26-P0-2）");

        ToggleWindowFramesKey = config.Bind(
            "4. Hotkeys",
            "ToggleWindowFramesKey",
            KeyCode.F8,
            "组合键 [ModifierKey + 此键] 局内实时切换 F8 采样窗口 120 帧 <-> 600 帧（约 10s，V26-P0-4/P0-5）");

        ToggleT2ParallelKey = config.Bind(
            "4. Hotkeys",
            "ToggleT2ParallelKey",
            KeyCode.F9,
            "组合键 [ModifierKey + 此键] 局内实时切换 V25M4U1ThrottleT2Parallel 开关（V26-P0-3 单开关 A/B）");

        ToggleNativeVisualPropKey = config.Bind(
            "4. Hotkeys",
            "ToggleNativeVisualPropKey",
            KeyCode.F11,
            "组合键 [ModifierKey + 此键] 局内实时切换 bit 37 原生 VisualPass/PropUpdate 节流开关（V26-P0-3 单开关 A/B）");

        // === 6. M1a / M3b: CPU Affinity & Job Workers ===
        M1aEnable = config.Bind(
            "6. M1a (Affinity & Jobs)",
            "Enable",
            true,
            "启用 CPU 亲和性解锁与 JobWorker 调优");

        M1aUnlockAllLogicalCores = config.Bind(
            "6. M1a (Affinity & Jobs)",
            "UnlockAllLogicalCores",
            true,
            "解除游戏‘仅物理核心’导致的 0x5555 锁核限制，释放全部逻辑核心（0xFFFF）并拦截 EFT 设置重锁");

        M1aRespectExternalCcdAffinity = config.Bind(
            "6. M1a (Affinity & Jobs)",
            "RespectExternalCcdAffinity",
            true,
            "保留外部启动脚本（如 Ryzen 9 7950X 客户端 CCD0=0x0000FFFF / Fika-Headless CCD1=0xFFFF0000）设定的进程亲和性掩码，绝不强行重置为全核；仅在 EFT 奇偶锁物理核时于当前 CCD 内解锁超线程，CoreIsolated 模式也严格约束在当前 CCD 内");

        M1aJobWorkerCount = config.Bind(
            "6. M1a (Affinity & Jobs)",
            "JobWorkerCount",
            0,
            new ConfigDescription(
                "M1c 档位 Unity JobWorkerCount 目标值（0=自动）",
                new AcceptableValueRange<int>(0, 32)));

        M3bEnable = config.Bind(
            "6. M1a (Affinity & Jobs)",
            "M3bSweetSpotEnable",
            true,
            "在 M4_v1 / V2_Full 档位启用黄金甜点 JobWorkerCount，消除 15-Worker 内核唤醒风暴");

        M3bJobWorkerCount = config.Bind(
            "6. M1a (Affinity & Jobs)",
            "M3bJobWorkerCount",
            8,
            new ConfigDescription(
                "M4_v1 / V2_Full 档位 Unity JobWorkerCount 目标值（默认 8，8C/16T 实测甜点；0=自动）",
                new AcceptableValueRange<int>(0, 32)));

        // === 7. M1b: Dual-Frustum Parallel LOD & Native Animator/Trigger/Culling ===
        M1bEnable = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "Enable",
            true,
            "启用双视锥四档 AI 躯体 LOD 与远距冗余组件裁剪");

        M1bUseBackgroundWorker = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "UseBackgroundWorker",
            true,
            "超大局（>48 AI）时将双视锥 LOD 数学计算投递至 .NET 10 后台线程池（<=48 AI 零唤醒开销直接内联）");

        M1bT0MaxDistance = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "T0MaxDistance",
            30f,
            new ConfigDescription("T0 全保真近距半径 (m)", new AcceptableValueRange<float>(10f, 100f)));

        M1bT1MaxDistance = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "T1MaxDistance",
            80f,
            new ConfigDescription("T1 主视锥中距上限 (m)；开镜视锥内 AI 无论距离均保底 T1", new AcceptableValueRange<float>(30f, 250f)));

        M1bT3MinOffscreenDistance = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "T3MinOffscreenDistance",
            50f,
            new ConfigDescription("双视锥外进入 T3 的最小距离 (m)", new AcceptableValueRange<float>(15f, 150f)));

        M1bT3MinOccludedDistance = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "T3MinOccludedDistance",
            45f,
            new ConfigDescription("主视锥内但被墙后遮挡剔除的 AI 进入 T3 的最小距离 (m)", new AcceptableValueRange<float>(20f, 200f)));

        M1bCombatT0MaxDistance = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "CombatT0MaxDistance",
            85f,
            new ConfigDescription("交战/受压制 AI 在此距离内保底 T0", new AcceptableValueRange<float>(30f, 200f)));

        M1bHysteresisMeters = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "HysteresisMeters",
            8f,
            new ConfigDescription("距离降级滞回带宽 (m)", new AcceptableValueRange<float>(0f, 30f)));

        M1bDowngradeCooldownSec = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "DowngradeCooldownSec",
            0.35f,
            new ConfigDescription("升级后防抖降级冷却时间 (s)", new AcceptableValueRange<float>(0f, 3.0f)));

        M1bStripEnabledAnimators = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "StripEnabledAnimators",
            true,
            "按档位裁剪 EnabledAnimators（T1 去 FBBIK；T2/T3 仅留 Thirdperson）");

        M1bDisableFarTriggerSearcher = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "DisableFarTriggerSearcher",
            true,
            "对 T1/T2/T3 远距 AI 关闭 TriggerColliderSearcher");

        M1bT3AnimatorMode = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "T3AnimatorMode",
            T3AnimatorThrottleMode.ManualThrottle,
            "T3 动画降频模式：Off=关闭，ManualThrottle=在 M4/V2 档走 Rust M4-U1 8核并行批处理（M1c 档自动回退串行步进）");

        M1bKeepT2NativeParallel = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "KeepT2NativeParallel",
            true,
            "保持 T2 远距可见 AI 留在 Unity 原生多核并行动画管线（动作丝滑无顿挫）");

        M1bT2AnimatorStrideFrames = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "T2AnimatorStrideFrames",
            2,
            new ConfigDescription("仅在 KeepT2NativeParallel=false 时生效的 T2 动画步长", new AcceptableValueRange<int>(1, 6)));

        M1bT3AnimatorStrideFrames = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "T3AnimatorStrideFrames",
            4,
            new ConfigDescription("T3 远距不可见/墙后 AI 动画错峰步长（4=约 20~25Hz）", new AcceptableValueRange<int>(2, 20)));

        M1bSyncOfflineCulling = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "SyncOfflineCulling",
            true,
            "将双视锥结论同步至 LocalPlayer.botPlayerCulling（双视锥外 T3 设 Hidden，开镜目标强制 Visible）");

        // === 8. M1c: LateUpdate VisualPass/PropUpdate Throttling & Wakeup Guards ===
        M1cEnable = config.Bind(
            "8. M1c (VisualPass & Guards)",
            "Enable",
            true,
            "启用 T3 远距 VisualPass / PropUpdate 错峰与受击/死亡零帧唤醒守卫");

        M1cThrottleT3VisualPass = config.Bind(
            "8. M1c (VisualPass & Guards)",
            "ThrottleT3VisualPass",
            true,
            "对 T3 远距不可见 AI 错峰跳过 Player.VisualPass");

        M1cThrottleT3PropUpdate = config.Bind(
            "8. M1c (VisualPass & Guards)",
            "ThrottleT3PropUpdate",
            true,
            "对 T3 远距不可见 AI 错峰跳过 Player.PropUpdate");

        M1cT3VisualPassStrideFrames = config.Bind(
            "8. M1c (VisualPass & Guards)",
            "T3VisualPassStrideFrames",
            4,
            new ConfigDescription("T3 VisualPass/PropUpdate 错峰步长", new AcceptableValueRange<int>(2, 20)));

        M1cHitWakeDurationSec = config.Bind(
            "8. M1c (VisualPass & Guards)",
            "HitWakeDurationSec",
            3.5f,
            new ConfigDescription("受击后强制保持 T0 全保真的时间 (s)", new AcceptableValueRange<float>(1.0f, 15.0f)));

        // === 9. M4 (v1): Rust Native Engine Hooks ===
        M4Enable = config.Bind(
            "9. M4 (Rust Native v1)",
            "M4Enable",
            true,
            "启用 Rust 原生伴生 DLL（SPTMultiCoreAI_Native.dll）底层直击总开关");

        M4U1AnimParallel = config.Bind(
            "9. M4 (Rust Native v1)",
            "M4U1AnimParallel",
            true,
            "M4-U1 [UnityPlayer]: UP!0x08EFD20 + UP!0x10CEAD0 8核并行 T3 动画批处理");

        M4U2JobQueueTso = config.Bind(
            "9. M4 (Rust Native v1)",
            "M4U2JobQueueTso",
            true,
            "M4-U2 [UnityPlayer]: 消除 JobQueue::Steal 两处 x86-64 TSO 硬件冗余 lock or 屏障");

        M4U3LightO1 = config.Bind(
            "9. M4 (Rust Native v1)",
            "M4U3LightO1",
            true,
            "M4-U3 [UnityPlayer]: Camera.Cull 灯光链表 O(N) 计数替换为 O(1) 读取（带运行期探针校验）");

        M4U4LodAvx2 = config.Bind(
            "9. M4 (Rust Native v1)",
            "M4U4LodAvx2",
            true,
            "M4-U4 [UnityPlayer]: LODGroupManager::CalculateLODsJob AVX2+FMA 8 路向量化");

        M4G1aGroundRayCache = config.Bind(
            "9. M4 (Rust Native v1)",
            "M4G1aGroundRayCache",
            true,
            "M4-G1a [GameAssembly]: AI 平地 GroundCollisionRaycast 零桥接空间缓存（主角 100% 原版）");

        M4G1aGroundCacheMaxAgeMs = config.Bind(
            "9. M4 (Rust Native v1)",
            "M4G1aGroundCacheMaxAgeMs",
            80,
            new ConfigDescription("M4-G1a AI 平地地面射线缓存寿命 (ms)", new AcceptableValueRange<int>(15, 200)));

        M4G1bPoseConverge = config.Bind(
            "9. M4 (Rust Native v1)",
            "M4G1bPoseConverge",
            true,
            "M4-G1b [GameAssembly]: BotMover 姿态渐近收敛（v2.0 已修复 <0.002 芝诺尾流漏洞 + 低矮掩体防抖）");

        M4G1cHostilityRust = config.Bind(
            "9. M4 (Rust Native v1)",
            "M4G1cHostilityRust",
            true,
            "M4-G1c [GameAssembly]: BotGroupHostility 零桥接 10Hz + 交火/死亡/刷人 0 帧立即标脏");

        M4G1cHostilityIntervalMs = config.Bind(
            "9. M4 (Rust Native v1)",
            "M4G1cHostilityIntervalMs",
            250,
            new ConfigDescription("M4-G1c 阵营敌对稳态刷新间隔 (ms)（v3.2.1 默认 250ms = 4Hz + 刷人/死亡/交火首枪 0 帧立即刷新，兼顾 >95% 主线程减负与动态转敌响应速度；0=100%每帧原版）", new AcceptableValueRange<int>(0, 2000)));

        // === 10. V2: Verified Zero-Side-Effect BSG + Unity Native Takeovers ===
        V2Enable = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2Enable",
            true,
            "启用 V2 全量零副作用原版瓶颈接管（当 M1Stage == V2_Full 时生效）");

        V2P101SyncCoalesce = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P101SyncCoalesce",
            true,
            "V2 P1-01 [UnityPlayer]: 合并单帧 50~100 次隐式 Physics.SyncTransformsIfAutoSyncEnabled（弹道/主角持枪/每帧首调/4ms兜底必同步，显式 SyncTransforms/Simulate 不受影响；如遇开门或上下楼梯碰撞异常可单独关闭此项）");

        V2P102CcGrounded = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P102CcGrounded",
            true,
            "V2 P1-02 [GameAssembly]: SimpleCharacterController.Move 中段桩修复（_isGrounded=true 时直接跳过重复的 GroundSphereCast 与绝对着地判定）");

        V2P103AudioCullPos = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P103AudioCullPos",
            true,
            "V2 P1-03 [GameAssembly]: AudioSourceCullingHandler.GetPosition 250ms 位置缓存（消除每帧数千次音频源位置跨界查询）");

        V2P104MuzzleCool = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P104MuzzleCool",
            true,
            "V2 P1-04 [GameAssembly]: MuzzleManager 冷枪停火 3 秒后跳过枪口火焰/烟雾空轮询");

        V2P105PhysicsRust = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P105PhysicsRust",
            true,
            "V2 P1-05 [GameAssembly]: 全 Rust 零桥接接管 ColliderExtrusion + SimpleCC.UpdateNeighbours + FirearmController.WeaponOverlapping（含高密度货架自适应余量收敛，彻底淘汰 C# Harmony 物理钩子）");

        V2P107OverheatCold = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P107OverheatCold",
            true,
            "V2 P1-07 [GameAssembly]: WeaponOverHeatSystem 预扫冷枪跳过材质/Shader 热辐射空更新");

        V2P108MiscCleanup = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P108MiscCleanup",
            true,
            "V2 P1-08 [GameAssembly]: 局内藏身处 1Hz（带 dt 累加）+ 剔除音频源 BetterSource 20Hz + 弹匣弹簧可视 8Hz");

        V2P201CanStandFoliage = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P201CanStandFoliage",
            true,
            "V2 P2-01 [GameAssembly]: MovementContext.CanStandAt 三重 AI 守卫空间缓存（彻底绕过 SPT _isBot=0 陷阱）+ FoliageIntersectionSystem 80ms 降频");

        V2P202HealLogFix = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P202HealLogFix",
            true,
            "V2 P2-02 [GameAssembly]: HealNode 失败 100ms 退避 + BotSurgicalKit 失败日志中段桩（零 Enum.ToString / String.Format GC 垃圾）");

        V2P203aMeasureStep = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P203aMeasureStep",
            true,
            "V2 P2-03a [GameAssembly]: 绕过 AICoreAgent.MeasureStep 生产环境遗留 Stopwatch QPC 计时包装（100% 满帧执行原 AI 逻辑）");

        V2P204aAiTaskNoAlloc = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P204aAiTaskNoAlloc",
            true,
            "V2 P2-04a [GameAssembly]: AIRegularTaskGroup.UpdateGroup 零闭包堆分配原生循环重写（100% 满帧精确执行全部 AI 常规任务）");

        V2P207aNavMeshReuse = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P207aNavMeshReuse",
            true,
            "V2 P2-07a [GameAssembly]: BotPathFinderCorePoints.FindPath 复用单个常驻 NavMeshPath（消除每次寻路 C++ 对象分配与 GC 终结器风暴）");

        V2P301Clouds10Hz = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P301Clouds10Hz",
            true,
            "V2 P3-01 [GameAssembly]: Clouds.LateUpdate 天空云烘焙完成后降至 10Hz 更新（消除每帧材质块重传与冗余太阳光计算）");

        V2P303Scope6mCull = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P303Scope6mCull",
            true,
            "V2 P3-03 [GameAssembly]: ScopeOverlayRenderer 6.5m 近平面深度剔除 + 同 Pass 掩码/准星去重（消除全图 100+ 把 AI 枪全息镜空渲染）");

        V2P305BlittableCache = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P305BlittableCache",
            true,
            "V2 P3-05 [GameAssembly]: UnsafeUtility.IsArrayBlittable 64 槽无锁类型缓存");

        V2P306aSoftMask5Hz = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P306aSoftMask5Hz",
            true,
            "V2 P3-06a [GameAssembly]: 局内 UISoftMask (CanvasViewChangeTrigger) 5Hz 视图矩阵检查（大厅/菜单保持 100% 原版）");

        V2P309Weather10Hz = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P309Weather10Hz",
            true,
            "V2 P3-09 [GameAssembly]: 局内 WeatherControllerRs.ControlComponents 10Hz 更新");

        V2P401FbbikFarSkip = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P401FbbikFarSkip",
            true,
            "V2 P4-01a [GameAssembly]: Player.FBBIKUpdate 对 >15m 远距 AI 直接跳过批处理管线注册（零 TransformAccessArray 同步税）");

        V2P402FlaresBatch = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2P402FlaresBatch",
            true,
            "V2 P4-02 [GameAssembly]: Flares.CalculateInstantBatches 两趟并行 Schedule/Complete（消除循环内主线程同步死等并完整保留 LightStorage 清理）");

        V2DebugSpamNop = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V2DebugSpamNop",
            true,
            "V2 P1-06 + P3-08-Log [GameAssembly]: 可逆原子热补丁消除正式版遗留的 Debug.DrawRay 与 LootItem.RegisterInCullingObject 日志格式化开销");

        V21SetAimDedup = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V21SetAimDedup",
            true,
            "v2.1 [GameAssembly]: FirearmController.SetAim(false) AI 奔跑去重（AI 已处于非开镜态时跳过 85Hz 重复 SetAim(false) 调用；主角与开镜 100% 原版瞬时穿透）");

        V21FarDepenetrationSkip = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V21FarDepenetrationSkip",
            true,
            "v2.1 [GameAssembly]: SimpleCharacterController.ResolveUnityDepenetrationBug 仅对 T2/T3 远距非交战 AI 跳过额外补救射线（主角与 T0/T1 保持 100% 原版）");

        V21FarHealthStamina4Hz = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V21FarHealthStamina4Hz",
            true,
            "v2.1 [GameAssembly]: Player.HealthControllerUpdate + Physical.Update 仅对 T2/T3 远距非交战 AI 启用 4Hz 精确累时步进（交火/受击/进入近距 0 帧冲刷完整 dt，数学零误差）");

        V21MalfunctionCache = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V21MalfunctionCache",
            true,
            "v2.1 [GameAssembly]: MalfunctionLayer.ShallUseNow 150ms 无卡壳快速缓存（已处于排障状态直接 2ns 返回 true，削减 92% 冗余 get_CurrentWeapon 查询）");

        V22JobQueueSpin = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V22JobQueueSpin",
            true,
            "v2.2 [UnityPlayer.dll]: JobQueue 两段式自适应自旋（局内延长 Worker 空转窗口 10->127 次 + WaitOnAddress 前 60us 用户态自旋，大幅压灭每秒 2.5 万次内核休眠与主线程 WakeByAddress 唤醒风暴；退局/大厅自动还原零功耗）");

        V22CullFlagsAvx2 = config.Bind(
            "10. V2 (Rust BSG Takeovers)",
            "V22CullFlagsAvx2",
            true,
            "v2.2 [UnityPlayer.dll]: Camera.Cull 全图 9 万渲染器标志字节扫描 (UP!0x1470390) 改用 32 路 AVX2 vpcmpeqb 向量化（100% 数学等价，32x 扫描吞吐）");

        // === 11. V2.5: Engine, Topology, SceneIk, Lights & PiP Optic ===
        V25MetaXrStaticThrottle = config.Bind(
            "11. V2.5 (Engine, Topology & PiP)",
            "V25MetaXrStaticThrottle",
            true,
            "v2.5 [GameAssembly]: MetaXRAcousticGeometry.LateUpdate 静态建筑 4Hz 节流（街区消除上千栋静态墙体每帧空查 transform.hasChanged，零听感损失）");

        V25LodSmartCombatCull = config.Bind(
            "11. V2.5 (Engine, Topology & PiP)",
            "V25LodSmartCombatCull",
            true,
            "v2.5 [BodyLOD]: 修复远距屏外/墙后 AI 互殴时因 IsCombat 误升 T0/T1 导致的户外图 LOD 坍塌（进入视锥/开镜/近距仍 0 帧满保真唤醒，大脑 100% 满血）");

        V25P302ThrottleT3ArmsAnim = config.Bind(
            "11. V2.5 (Engine, Topology & PiP)",
            "V25P302ThrottleT3ArmsAnim",
            true,
            "v2.5.1 P3-02 [M4-U1 扩展]: 将 T2/T3 远距与离屏 AI 的 ArmsAnimator 同步纳入 Rust M4-U1 8 核并行过滤表（T2/T3 早已剥离 Arms 掩码，消灭 85Hz 手臂 PlayableGraph 空转，开镜/近距/受击 0 帧恢复）");

        V26ThrottleT1ArmsAnim = config.Bind(
            "11. V2.5 (Engine, Topology & PiP)",
            "V26ThrottleT1ArmsAnim",
            true,
            "v2.6.1 [M4-U1 中距交火减负]: 对 T1（30~80m 可见 AI）仅将不可见的第一人称 ArmsAnimator 纳入 Rust M4-U1 8 核并行 2 帧步长（可见第三人称躯干动画保持 100% 满帧丝滑，进入 T0 近距或受击 0 帧恢复）");

        V25M4U1ThrottleT2Parallel = config.Bind(
            "11. V2.5 (Engine, Topology & PiP)",
            "V25M4U1ThrottleT2Parallel",
            true,
            "v2.5.1 [M4-U1 户外图突破]: 在 M4/V2 档位让 T2（>80m 非开镜远距可见 AI）躯干动画走 Rust M4-U1 8 核并行步长（默认 stride=2，约 30~40Hz 精确累时补偿），大幅削减户外图动画等待与骨骼 SyncTransforms 压力，开镜/近距/受击 0 帧满帧恢复");

        V25NativeVisualProp = config.Bind(
            "11. V2.5 (Engine, Topology & PiP)",
            "V25NativeVisualProp",
            true,
            "v2.5.1 [bit 37 原生 VisualPass/PropUpdate]: 用 Rust 零桥接钩子接管 T3 AI 的 Player.VisualPass / PropUpdate 错峰跳过（可配合 RightAlt+F11 做 V26-P0-3 单开关 A/B 验证）");

        V25P401SceneIkDirect = config.Bind(
            "11. V2.5 (Engine, Topology & PiP)",
            "V25P401SceneIkDirect",
            true,
            "v2.5 P4-01b [GameAssembly]: SceneIk 骨骼解算结果原生原地写回（可见角色 <=48 时跳过每帧 6 次 TransformAccessArray 重建与 6 次微任务 Job 往返，100% 数值等价）");

        V25CoreIsolationMode = config.Bind(
            "11. V2.5 (Engine, Topology & PiP)",
            "V25CoreIsolationMode",
            CoreIsolationMode.AllCores,
            "v2.5.1 [调度策略]: AllCores=默认全逻辑核自由调度（待 V26-P0-2 固定点位 A/B 验证）；CoreIsolated=避开 C0 中断核的软隔离优选（不再硬钉单核，局内可用 RightAlt+F7 热切换对比）");

        V25JobQueueSpinUs = config.Bind(
            "11. V2.5 (Engine, Topology & PiP)",
            "V25JobQueueSpinUs",
            0,
            new ConfigDescription(
                "v2.6.1 [V26-P0-1 定版默认值 0]: JobWorker 进内核休眠前的 Rust 用户态自旋预算 (us)。实测证明 60us 白烧 ~1.24 核且无帧数收益，0us 时直接卸载 WaitOnAddress 补丁零开销且主线程 ReadyDelay P99=0.02ms（仍可用 RightAlt+F5 热切换复测）",
                new AcceptableValueRange<int>(0, 100)));

        V26JobQueueStealSpinPatch = config.Bind(
            "11. V2.5 (Engine, Topology & PiP)",
            "V26JobQueueStealSpinPatch",
            false,
            "v2.6.1 [V26-P0-1 定版默认值 false]: Unity JobQueue::Steal 自旋上限补丁（false=原版 0x0A 消除剩余 ~0.53 核空转；true=0x7F 补丁态；仍可用 RightAlt+F6 热切换复测）");

        V25LightCullOpt = config.Bind(
            "11. V2.5 (Engine, Topology & PiP)",
            "V25LightCullOpt",
            true,
            "v2.5 [UnityPlayer.dll]: LightManager::CullLights 街区大灯加速（100% 无状态单缓存行优先淘汰 intensity/cullingMask + 内联烘焙/范围检查 + 两级软件预取，彻底移除跨相机缓存以杜绝检视防弹插板/弹匣/双护甲变黑与动态灯 ABA 漏灯，数学 100% 零副作用）");

        V25OpticLodCache = config.Bind(
            "11. V2.5 (Engine, Topology & PiP)",
            "V25OpticLodCache",
            true,
            "v2.5 [UnityPlayer.dll]: PiP 高倍镜 OpticCamera 专属 LODGroup 20Hz 私有快照缓存（原生 Camera::Cull 精确比对 OpticCamera 指针 + 独立私有快照避免与主相机共享缓冲互踩 + 交叉淡入/变倍/移位 0 帧刷新，主相机与检视相机 100% 原版）");

        V25OpticShadowMode = config.Bind(
            "11. V2.5 (Engine, Topology & PiP)",
            "V25OpticShadowMode",
            OpticShadowMode.Vanilla,
            "v2.5 [PiP 开镜阴影独立开关・可选画质取舍]: 仅在 PiP 副相机渲染瞬间动态缩短阴影距离（零 RenderTexture 重分配/零 Shader 重编译，主相机 100% 原版阴影）：Vanilla=原版（默认零画质改动），Half=倍镜内 50% 阴影距离，Quarter=25%，Off=关闭倍镜内阴影（大幅降低开镜 CPU+GPU 掉帧）");

        // === 12. V2.5 Wave 2: Optional Global Shadow & Loot Shadow Tradeoffs (Default Vanilla) ===
        V25LootShadowMode = config.Bind(
            "12. V2.5 Shadows & Loot (Optional Tradeoffs)",
            "V25LootShadowMode",
            LootShadowMode.Vanilla,
            "v2.5 P3-08 [可选画质取舍・默认关闭]: 关闭地面散落战利品（LootItem）动态阴影投射（严格排除尸体 Corpse，拾取/回池由原版 RestoreShadows 自动还原，局内 F12 热切换即时无损生效）：Vanilla=原版关闭，SmallOnly=仅关闭小件散落物阴影（保留大背包/步枪），AllLoot=关闭全部非尸体散落物阴影");

        V25LootShadowMaxExtent = config.Bind(
            "12. V2.5 Shadows & Loot (Optional Tradeoffs)",
            "V25LootShadowMaxExtent",
            0.35f,
            new ConfigDescription(
                "v2.5 P3-08 [SmallOnly 尺寸阈值 (m)]: 仅当 V25LootShadowMode=SmallOnly 时生效；包围盒半轴长度 <= 此值的小件物资关闭阴影投射（默认 0.35m，覆盖螺丝/食物/医疗/弹匣/配件等绝大多数散落小件）",
                new AcceptableValueRange<float>(0.10f, 1.50f)));

        V25GlobalShadowMode = config.Bind(
            "12. V2.5 Shadows & Loot (Optional Tradeoffs)",
            "V25GlobalShadowMode",
            GlobalShadowMode.Vanilla,
            "v2.5 E0-3 [全局阴影距离自适应/阶梯・可选画质取舍・默认关闭]: 针对 9 万+阴影投射体直击 Camera.Cull_ShadowEntry 与阴影绘制提交（零 RenderTexture 重分配、热成像自动让渡、进出室内平滑过渡）：Vanilla=原版，Adaptive=室外75%(街区65%)/室内45%/地堡30%甜点，Scale75=75%，Scale50=50%，Scale35=35%，Custom=使用下方自定义室外/室内倍率");

        V25ShadowCascadeMode = config.Bind(
            "12. V2.5 Shadows & Loot (Optional Tradeoffs)",
            "V25ShadowCascadeMode",
            ShadowCascadeMode.Vanilla,
            "v2.5 E0-3 [全局阴影级联数・可选画质取舍・默认关闭]: 静态调节 QualitySettings.shadowCascades（绝不逐相机切换、不高于原版画质设定、退局/关闭自动还原）：Vanilla=原版，TwoCascades=强制 2 级联（将 4 级联阴影剔除与绘制 Pass 砍半），NoCascades=1 级联（极限 CPU 减负/测绘用）");

        V25ShadowOutdoorScale = config.Bind(
            "12. V2.5 Shadows & Loot (Optional Tradeoffs)",
            "V25ShadowOutdoorScale",
            0.75f,
            new ConfigDescription(
                "v2.5 E0-3 [Custom 室外阴影距离倍率]: 仅在 V25GlobalShadowMode=Custom 时生效（相对游戏原版实时阴影距离的比例）",
                new AcceptableValueRange<float>(0.15f, 1.00f)));

        V25ShadowIndoorScale = config.Bind(
            "12. V2.5 Shadows & Loot (Optional Tradeoffs)",
            "V25ShadowIndoorScale",
            0.45f,
            new ConfigDescription(
                "v2.5 E0-3 [Custom 室内/地堡阴影距离倍率]: 仅在 V25GlobalShadowMode=Custom 时生效（自动通过 EnvironmentManager 识别室内外）",
                new AcceptableValueRange<float>(0.10f, 1.00f)));

        // === 13. Fika Headless Adapter ===
        HeadlessEnable = config.Bind(
            "13. Fika Headless",
            "EnableHeadlessMode",
            true,
            "在 Fika-Headless 无头端自动启用无头专属仿真优化模式（识别无 MainPlayer 的对局生命周期、激活 P1-01/P2-07a/P2-03a/G1a/G1c 等全量 AI 物理与调度优化，并自动关闭渲染/相机/阴影/HUD/骨骼裁剪）");

        HeadlessFeedFarAiTables = config.Bind(
            "13. Fika Headless",
            "FeedFarAiTables",
            true,
            "在无头端基于全部存活真人玩家实时位置安全驱动远距非交战 AI 的 nonT0 与 T2/T3 物理/血量/体力优化表（进战/靠近/受击 0 帧唤醒并冲刷剩余 dt，绝不改动 Animator 与 Hitbox）");

        HeadlessStatsLogIntervalSec = config.Bind(
            "13. Fika Headless",
            "StatsLogIntervalSec",
            60,
            new ConfigDescription(
                "无头端局内每隔 N 秒向 BepInEx/LogOutput.log 输出一行 Rust 遥测汇总（0=仅退局输出）",
                new AcceptableValueRange<int>(0, 600)));

        // === 14. V3.0: True Multi-Core AI Refactor ===
        V3Enable = config.Bind(
            "14. V3.0 (True Multi-Core AI)",
            "V3Enable",
            true,
            "v3.0-test 真多核重构总熔断开关（关闭即 100% 精确回退至 v2.6.3 行为）");

        V3KinematicLocomotion = config.Bind(
            "14. V3.0 (True Multi-Core AI)",
            "V3KinematicLocomotion",
            true,
            "v3.0 [bit 39 V3-KIN]: 解耦位移与骨骼动画！当 M4-U1 跳过 AI 的 BodyAnimator 帧时，由原生运动学代理直接驱动 MovementContext.ApplyMotion，彻底根治 Boss/PMC/Scav/SAIN 站桩与降速问题，且无需放行 15 名 PMC");

        V3T3KinematicStride = config.Bind(
            "14. V3.0 (True Multi-Core AI)",
            "V3T3KinematicStride",
            3,
            new ConfigDescription(
                "v3.0 T3 屏外不可见 AI 的 V3-KIN 错峰累时步长（默认 3 = 每 3 帧精确累时提交 1 次位移，按步长自适应钳制 <=0.25s 经 SimpleCC 0.10m 子步扫掠零穿墙、100% 真实移速，削减 66% SimpleCC.Move 与 PhysX SyncTransforms 标脏开销；T2 可见 AI 恒为 1 逐帧丝滑）",
                new AcceptableValueRange<int>(1, 6)));

        V3T3BodyAnimStride = config.Bind(
            "14. V3.0 (True Multi-Core AI)",
            "V3T3BodyAnimStride",
            16,
            new ConfigDescription(
                "v3.0 开启 V3KinematicLocomotion 后，T3 屏外不可见 AI 的 BodyAnimator 真休眠心跳步长（默认 16 ≈ 4~5Hz，远优于 v2.6 的 4；关闭 V3-KIN 时自动回退 M1b T3AnimatorStrideFrames）",
                new AcceptableValueRange<int>(4, 60)));

        V3FarArmsLateThrottle = config.Bind(
            "14. V3.0 (True Multi-Core AI)",
            "V3FarArmsLateThrottle",
            true,
            "v3.0 [bit 40 V3-ARM]: 对 T3 屏外非交战 AI 的 Player.ArmsLateUpdate 启用 10Hz 精确累时步进（主角/联机真人/T0-T2 可见与交战 AI 100% 原版直通，直击 6.03% 主线程热点）");

        V3MultiCoreBrainPool = config.Bind(
            "14. V3.0 (True Multi-Core AI)",
            "V3MultiCoreBrainPool",
            false,
            "v3.2 [bit 41 V3-MCB・可选实验开关，默认关闭]: 启用 Rust 常驻多核决策/空间工作线程池（40m CSR 空间网格 Top-4 掩体预评分；实测常规海关非交战掩体快路径命中率低，默认关闭以避免后台线程与静态表上传空转）");

        V3BrainWorkerCount = config.Bind(
            "14. V3.0 (True Multi-Core AI)",
            "V3BrainWorkerCount",
            2,
            new ConfigDescription(
                "v3.0 Rust 常驻大脑工作线程数（默认 2，与 8 个 Unity JobWorker 错开零超额订阅；大厅自动休眠 0% CPU）",
                new AcceptableValueRange<int>(1, 6)));

        V3BrainIntervalMs = config.Bind(
            "14. V3.0 (True Multi-Core AI)",
            "V3BrainIntervalMs",
            50,
            new ConfigDescription(
                "v3.0 远距大脑多核池攒批节拍 (ms)（默认 50ms = 20Hz，摊薄跨线程唤醒开销）",
                new AcceptableValueRange<int>(0, 250)));

        V3AsyncBatchRaycast = config.Bind(
            "14. V3.0 (True Multi-Core AI)",
            "V3AsyncBatchRaycast",
            true,
            "v3.2 [默认开启]: 启用 8 核 Unity Job System 异步批量射线池（RaycastCommand.ScheduleBatch 子切片派发，并行执行中远距 AI 视觉/射界/掩体射线与实心墙体遮挡验证；原版与 SAIN 均可收益）");

        V32RayCacheConsumer = config.Bind(
            "14. V3.0 (True Multi-Core AI)",
            "V32RayCacheConsumer",
            true,
            "v3.2 [bit 43 V3.2-RAY・默认开启]: 零桥接重定向 5 处 AI 视觉与掩体射线调用点（EnemyPartVision.DoCastAndCacheObstacles/CheckCanShoot + AIUtility.CanShootToTarget + CoverFindLibrary.CheckCanShotHide），近战 <=15m(视觉)/<=10m(掩体) 100% 同步直通，中远距消费 8 核异步批处理结果并保留完整烟雾/植被/碰撞体存活校验");

        V32RayOcclusionLod = config.Bind(
            "14. V3.0 (True Multi-Core AI)",
            "V32RayOcclusionLod",
            true,
            "v3.2 [V3.2-OCC・默认开启]: 利用 8 核异步射线池对视锥内 >30m 非开镜 AI 每 3 帧做胸+头双点实心建筑/山体（TerrainLowPoly，排除玻璃/草丛/角色）遮挡验证，连续 2 轮被实心墙挡住安全降入 T3（绝不隐藏视锥内模型、任一点通透 0 帧唤醒），消除户外图面向建筑群时的“假可见”掉帧");

        V32CoverFastPath = config.Bind(
            "14. V3.0 (True Multi-Core AI)",
            "V32CoverFastPath",
            false,
            "v3.2 [V3.2-COV・可选实验开关，默认关闭]: 将 Rust 40m CSR Top-4 预评分掩体接入 CoverPointMaster.GetCoverPointMain2 快路径（需同时开启 V3MultiCoreBrainPool，仅服务原版远距非交战 AI）");

        // === 15. V3.1: Engine Wait-Reduction & Spatial Acceleration ===
        V31MainLodCache = config.Bind(
            "15. V3.1 (Engine & Spatial)",
            "V31MainLodCache",
            true,
            "v3.1 [bit 42 V3.1-MLD・V3_Full 默认开启]: 主相机 LODGroupManager::CalculateLODs 私有快照微移缓存（直击街区 5.50% 主线程 + 11.40% Worker 热点；严格比对 MainCamera 原生指针，绝不影响检视/倍镜/反射探针，FOV 变化与交叉淡入 0 帧刷新，局内 F12 可随时热切换）");

        V31MainLodMoveMeters = config.Bind(
            "15. V3.1 (Engine & Spatial)",
            "V31MainLodMoveMeters",
            0.50f,
            new ConfigDescription(
                "v3.1 主相机 LOD 缓存失效位移阈值 (m)（默认 0.50m：静态/架枪跳过 ~80%，奔跑稳定跳过 ~70% 且无可见跳变）",
                new AcceptableValueRange<float>(0.05f, 1.50f)));

        V31MainLodMaxAgeMs = config.Bind(
            "15. V3.1 (Engine & Spatial)",
            "V31MainLodMaxAgeMs",
            66,
            new ConfigDescription(
                "v3.1 主相机 LOD 缓存最大复用时间 (ms)（默认 66ms ≈ 15Hz 保底刷新）",
                new AcceptableValueRange<int>(16, 150)));

        MigrateIfNeeded(config, hadExistingCfg);
    }

    private static void MigrateIfNeeded(ConfigFile config, bool hadExistingCfg)
    {
        if (!hadExistingCfg)
        {
            ConfigVersion.Value = CurrentConfigVersion;
            return;
        }

        int oldVersion = ConfigVersion.Value;
        if (oldVersion >= CurrentConfigVersion)
        {
            return;
        }

        bool prevSaveOnSet = config.SaveOnConfigSet;
        config.SaveOnConfigSet = false;
        var migrated = new System.Collections.Generic.List<string>(6);

        try
        {
            if (oldVersion < 1)
            {
                // Upgrade legacy stages (M1c/M4_v1/V2_Full -> V3_Full), preserving deliberate Off
                if (M1Stage.Value != M1StagePreset.Off && M1Stage.Value < M1StagePreset.V3_Full)
                {
                    var prev = M1Stage.Value;
                    M1Stage.Value = M1StagePreset.V3_Full;
                    migrated.Add($"M1Stage:{prev}->V3_Full");
                }

                // v2.6.0 -> v2.6.1+ spin defaults
                if (V25JobQueueSpinUs.Value == 60)
                {
                    V25JobQueueSpinUs.Value = 0;
                    migrated.Add("V25JobQueueSpinUs:60->0");
                }
                if (V26JobQueueStealSpinPatch.Value)
                {
                    V26JobQueueStealSpinPatch.Value = false;
                    migrated.Add("V26JobQueueStealSpinPatch:true->false");
                }

                // v3.0/v3.1 -> v3.2 defaults
                if (V3MultiCoreBrainPool.Value)
                {
                    V3MultiCoreBrainPool.Value = false;
                    migrated.Add("V3MultiCoreBrainPool:true->false");
                }
                if (!V3AsyncBatchRaycast.Value)
                {
                    V3AsyncBatchRaycast.Value = true;
                    migrated.Add("V3AsyncBatchRaycast:false->true");
                }
            }

            ConfigVersion.Value = CurrentConfigVersion;
            config.Save();
        }
        finally
        {
            config.SaveOnConfigSet = prevSaveOnSet;
        }

        Plugin.LogSource?.LogInfo(
            migrated.Count > 0
                ? $"[ModConfig] Migrated legacy config v{oldVersion} -> v{CurrentConfigVersion}: {string.Join(", ", migrated)}"
                : $"[ModConfig] Stamped config schema v{oldVersion} -> v{CurrentConfigVersion} (all settings already current).");
    }
}
