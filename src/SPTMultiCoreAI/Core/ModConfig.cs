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
    M1a_Affinity = 1,
    M1b_BodyLod = 2,
    M1c_FullM1 = 3,
    M2a_BrainThrottle = 4,
    M2b_SimBodyThrottle = 5,
    M2c_FullM2 = 6,
    M3_FullM3 = 7,
    M4_FullM4 = 8
}

public enum T3AnimatorThrottleMode
{
    Off = 0,
    CullCompletely = 1,
    ManualThrottle = 2,
    NativeBatchPulse = 3
}

internal static class ModConfig
{
    // 1. General
    internal static ConfigEntry<bool> RuntimeActive;
    internal static ConfigEntry<M1StagePreset> M1Stage;
    internal static ConfigEntry<string> ReportOutputDir;

    // 2. Profiler (M0)
    internal static ConfigEntry<ProfilerHookTier> HookTier;
    internal static ConfigEntry<float> BaselineNoAiFrameMs;
    internal static ConfigEntry<int> WindowFrames;
    internal static ConfigEntry<int> AutoLogEveryNWindows;
    internal static ConfigEntry<bool> AutoRunEngineAudit;
    internal static ConfigEntry<float> EngineAuditDelaySeconds;

    // 3. HUD
    internal static ConfigEntry<HudDisplayMode> HudMode;
    internal static ConfigEntry<int> HudX;
    internal static ConfigEntry<int> HudY;

    // 4. Hotkeys (non-conflicting with MyAILimit F9/F10 and ConfigManager F12)
    internal static ConfigEntry<KeyCode> CycleHudKey;
    internal static ConfigEntry<KeyCode> ToggleRuntimeKey;
    internal static ConfigEntry<KeyCode> DumpReportKey;
    internal static ConfigEntry<KeyCode> CycleM1StageKey;
    internal static ConfigEntry<KeyCode> ProbeModifierKey;
    internal static ConfigEntry<KeyCode> EngineAuditKey;
    internal static ConfigEntry<KeyCode> ProbeAKey;
    internal static ConfigEntry<KeyCode> ProbeBKey;
    internal static ConfigEntry<KeyCode> ProbeBOffThreadKey;
    internal static ConfigEntry<KeyCode> CycleWorkersKey;

    // 5. Probes (M0)
    internal static ConfigEntry<int> ProbeARayCount;
    internal static ConfigEntry<int> ProbeARounds;
    internal static ConfigEntry<int> ProbeAMinCommandsPerJob;
    internal static ConfigEntry<int> ProbeBMaxNodesPerStep;

    // 6. M1a: CPU Affinity & Job Workers
    internal static ConfigEntry<bool> M1aEnable;
    internal static ConfigEntry<bool> M1aUnlockAllLogicalCores;
    internal static ConfigEntry<int> M1aJobWorkerCount;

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
    internal static ConfigEntry<int> M1bT2AnimatorStrideFrames;
    internal static ConfigEntry<int> M1bT3AnimatorStrideFrames;
    internal static ConfigEntry<bool> M1bSyncOfflineCulling;

    // 8. M1c: LateUpdate VisualPass/PropUpdate Throttling & Wakeup Guards
    internal static ConfigEntry<bool> M1cEnable;
    internal static ConfigEntry<bool> M1cThrottleT3VisualPass;
    internal static ConfigEntry<bool> M1cThrottleT3PropUpdate;
    internal static ConfigEntry<int> M1cT3VisualPassStrideFrames;
    internal static ConfigEntry<float> M1cHitWakeDurationSec;

    // 9. M2a/M2b: Synchronized T3 Non-Combat Brain & Delta-Accumulated Body Simulation Throttling
    internal static ConfigEntry<bool> M2aEnable;
    internal static ConfigEntry<bool> M2aThrottleCoreAgent;
    internal static ConfigEntry<bool> M2bEnable;
    internal static ConfigEntry<bool> M2bThrottleArmsUpdate;
    internal static ConfigEntry<bool> M2bScaleT3CharControllerStep;
    internal static ConfigEntry<bool> M2bDisableT3DepenetrationWorkaround;
    internal static ConfigEntry<int> M2SimStrideFrames;
    internal static ConfigEntry<float> M2MinThrottleDistance;
    internal static ConfigEntry<float> M2HearWakeDurationSec;
    internal static ConfigEntry<float> M2MaxAccumulatedDtSec;

    // 10. M2c: Probe-A Async Combat Vision Raycast Batcher (RaycastCommand.ScheduleBatch)
    internal static ConfigEntry<bool> M2cEnable;
    internal static ConfigEntry<float> M2cMinAsyncDistance;
    internal static ConfigEntry<float> M2cMaxCacheAgeSec;
    internal static ConfigEntry<float> M2cMaxEndpointDriftMeters;
    internal static ConfigEntry<float> M2cMaxOccludedCacheAgeSec;
    internal static ConfigEntry<float> M2cMaxOccludedDriftMeters;
    internal static ConfigEntry<int> M2cMinRaysToSchedule;
    internal static ConfigEntry<int> M2cMinCommandsPerJob;

    // 11. M3: WPR-Backed Surgical Optimizations (Zero AI IQ Loss)
    internal static ConfigEntry<bool> M3aEnable;
    internal static ConfigEntry<bool> M3aKeepT2NativeParallel;
    internal static ConfigEntry<bool> M3aSkipT3ArmsAnimator;
    internal static ConfigEntry<bool> M3aUseNativeBatchPulse;

    internal static ConfigEntry<bool> M3bEnable;
    internal static ConfigEntry<int> M3bJobWorkerCount;

    internal static ConfigEntry<bool> M3cEnable;
    internal static ConfigEntry<float> M3cNeighbourCacheMarginMeters;
    internal static ConfigEntry<float> M3cNeighbourCacheMaxAgeSec;
    internal static ConfigEntry<bool> M3cCacheMainPlayer;

    internal static ConfigEntry<bool> M3dEnable;
    internal static ConfigEntry<float> M3dCanStandCacheMaxAgeSec;
    internal static ConfigEntry<float> M3dCanStandCacheMaxDriftMeters;

    internal static ConfigEntry<bool> M3eEnable;
    internal static ConfigEntry<float> M3eHostilityIntervalSec;

    internal static ConfigEntry<bool> M3fEnable;

    // 12. M4: Rust Native Inline Hooks (UnityPlayer.dll C++ & GameAssembly.dll)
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

    // Active stage helpers
    internal static bool IsM1aActive =>
        RuntimeActive.Value && M1Stage.Value >= M1StagePreset.M1a_Affinity && M1aEnable.Value;

    internal static bool IsM1bActive =>
        RuntimeActive.Value && M1Stage.Value >= M1StagePreset.M1b_BodyLod && M1bEnable.Value;

    internal static bool IsM1cActive =>
        RuntimeActive.Value && M1Stage.Value >= M1StagePreset.M1c_FullM1 && M1cEnable.Value;

    internal static bool IsM2aBrainActive =>
        IsM1cActive && M1Stage.Value >= M1StagePreset.M2a_BrainThrottle && M1Stage.Value <= M1StagePreset.M2c_FullM2 && M2aEnable.Value;

    internal static bool IsM2bSimBodyActive =>
        IsM2aBrainActive && M1Stage.Value >= M1StagePreset.M2b_SimBodyThrottle && M1Stage.Value <= M1StagePreset.M2c_FullM2 && M2bEnable.Value;

    internal static bool IsM2cAsyncVisionActive =>
        IsM1cActive && M1Stage.Value == M1StagePreset.M2c_FullM2 && M2cEnable.Value;

    internal static bool IsM3Active =>
        RuntimeActive.Value && M1Stage.Value >= M1StagePreset.M3_FullM3;

    internal static bool IsM3aActive => IsM3Active && M3aEnable.Value;
    internal static bool IsM3bActive => IsM3Active && M3bEnable.Value;
    internal static bool IsM3cActive => IsM3Active && M3cEnable.Value;
    internal static bool IsM3dActive => IsM3Active && M3dEnable.Value;
    internal static bool IsM3eActive => IsM3Active && M3eEnable.Value;
    internal static bool IsM3fActive => IsM3Active && M3fEnable.Value;

    internal static bool IsM4Active =>
        RuntimeActive.Value && M1Stage.Value >= M1StagePreset.M4_FullM4 && M4Enable.Value;

    internal static string ActiveM1SummaryTag()
    {
        if (!RuntimeActive.Value || M1Stage.Value == M1StagePreset.Off)
        {
            return "M1_OFF";
        }

        string tag = M1Stage.Value.ToString();
        if (IsM4Active)
        {
            tag += $"_W{BodyLod.AffinityTuner.CurrentJobWorkerCount}_Rust";
            if (M4U1AnimParallel.Value) tag += "_U1ParAnim";
            if (M4U2JobQueueTso.Value) tag += "_U2TSO";
            if (M4U3LightO1.Value) tag += "_U3LtO1";
            if (M4U4LodAvx2.Value) tag += "_U4AVX2";
            if (M4G1aGroundRayCache.Value) tag += "_G1aRay";
            if (M4G1bPoseConverge.Value) tag += "_G1bPose";
            if (M4G1cHostilityRust.Value) tag += $"_G1cH{M4G1cHostilityIntervalMs.Value}ms";
        }
        else if (IsM3Active)
        {
            tag += $"_W{BodyLod.AffinityTuner.CurrentJobWorkerCount}";
            if (IsM3aActive) tag += M3aUseNativeBatchPulse.Value ? "_BatchAnim" : "_SyncAnim";
            if (IsM3cActive) tag += "_PhyC";
            if (IsM3dActive) tag += "_PoseC";
            if (IsM3eActive) tag += "_Host4Hz";
            if (IsM3fActive) tag += "_WpnF";
        }
        else if (IsM2aBrainActive)
        {
            tag += $"_S{M2SimStrideFrames.Value}";
            if (IsM2bSimBodyActive) tag += "_BodyDt";
            if (IsM2cAsyncVisionActive) tag += "_AsyncVis";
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

    internal static void Bind(ConfigFile config)
    {
        string defaultLogsDir = ResolveDefaultLogsDir();

        // === 1. General ===
        RuntimeActive = config.Bind(
            "1. General",
            "RuntimeActive",
            true,
            "总开关（局内按 F7 切换 Active / Paused；控制 Profiler 与优化模块全局启停）");

        M1Stage = config.Bind(
            "1. General",
            "M1Stage",
            M1StagePreset.M4_FullM4,
            "优化阶段档位（默认 M4_FullM4：Rust 原生直击 UnityPlayer.dll C++ + GameAssembly.dll + 100% 满血高灵动 AI；局内按 Insert 在 Off -> M1c_FullM1 -> M3_FullM3 -> M4_FullM4 之间无损 A/B 热切换）");

        ReportOutputDir = config.Bind(
            "1. General",
            "ReportOutputDir",
            defaultLogsDir,
            "体检报告、120帧账本与 Probe 日志输出目录（默认写入项目 SPT-MultiCore-AI\\logs）");

        // === 2. Profiler (M0) ===
        HookTier = config.Bind(
            "2. Profiler (M0)",
            "HookTier",
            ProfilerHookTier.Off,
            "启动时挂载的 Profiler Harmony 钩子级别（需重启生效）：Off=零钩子纯净压测（推荐日常游玩），Coarse=顶层根节点，Detailed=全部父子节点（含 M1 新增 VisualPass/PropUpdate/IkFullBodyStage）");

        BaselineNoAiFrameMs = config.Bind(
            "2. Profiler (M0)",
            "BaselineNoAiFrameMs",
            7.4f,
            new ConfigDescription(
                "0-AI 基线帧耗时 (ms)，用于闭环估算 Native C++ 黑盒耗时 = (AvgFrameMs - Baseline) - ManagedAiMs",
                new AcceptableValueRange<float>(1.0f, 30.0f)));

        WindowFrames = config.Bind(
            "2. Profiler (M0)",
            "WindowFrames",
            120,
            new ConfigDescription(
                "每多少帧汇总一次统计窗口（默认 120 帧）",
                new AcceptableValueRange<int>(30, 600)));

        AutoLogEveryNWindows = config.Bind(
            "2. Profiler (M0)",
            "AutoLogEveryNWindows",
            1,
            new ConfigDescription(
                "每隔 N 个窗口自动在 BepInEx 日志输出一行精简汇总（0=关闭自动日志，仅手动按 F8 导出）",
                new AcceptableValueRange<int>(0, 20)));

        AutoRunEngineAudit = config.Bind(
            "2. Profiler (M0)",
            "AutoRunEngineAudit",
            true,
            "进局检测到首批 AI 后自动执行一次引擎多核与默认状态体检并写入日志");

        EngineAuditDelaySeconds = config.Bind(
            "2. Profiler (M0)",
            "EngineAuditDelaySeconds",
            3.0f,
            new ConfigDescription(
                "检测到首批 AI 后延迟多少秒执行自动引擎体检（等待 AI 躯体初始化完毕）",
                new AcceptableValueRange<float>(0.5f, 30.0f)));

        // === 3. HUD ===
        HudMode = config.Bind(
            "3. HUD",
            "HudMode",
            HudDisplayMode.Compact,
            "HUD 显示模式（局内按 F6 循环切换：Hidden / Compact / Detailed）");

        HudX = config.Bind(
            "3. HUD",
            "HudX",
            12,
            new ConfigDescription("HUD 左上角 X 坐标", new AcceptableValueRange<int>(0, 3840)));

        HudY = config.Bind(
            "3. HUD",
            "HudY",
            210,
            new ConfigDescription("HUD 左上角 Y 坐标（默认避开微星小飞机与 MyAILimit）", new AcceptableValueRange<int>(0, 2160)));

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
            "立即导出当前 120 帧闭环 Profiler 报告（Markdown + CSV）至 ReportOutputDir");

        CycleM1StageKey = config.Bind(
            "4. Hotkeys",
            "CycleM1StageKey",
            KeyCode.Insert,
            "局内实时步进 M1 单变量阶段（Off -> M1a_Affinity -> M1b_BodyLod -> M1c_FullM1），切换时自动重置 120 帧统计窗口");

        ProbeModifierKey = config.Bind(
            "4. Hotkeys",
            "ProbeModifierKey",
            KeyCode.RightAlt,
            "触发体检与 Probe 探针的组合修饰键（按住此键 + 对应功能键）");

        EngineAuditKey = config.Bind(
            "4. Hotkeys",
            "EngineAuditKey",
            KeyCode.F6,
            "组合键 [ProbeModifierKey + 此键] 手动重跑引擎多核体检");

        ProbeAKey = config.Bind(
            "4. Hotkeys",
            "ProbeAKey",
            KeyCode.F7,
            "组合键 [ProbeModifierKey + 此键] 触发 Probe-A（RaycastCommand.ScheduleBatch 冒烟验证）");

        ProbeBKey = config.Bind(
            "4. Hotkeys",
            "ProbeBKey",
            KeyCode.F8,
            "组合键 [ProbeModifierKey + 此键] 触发 Probe-B1（NavWorld 主线程分片 icall 冒烟验证）");

        ProbeBOffThreadKey = config.Bind(
            "4. Hotkeys",
            "ProbeBOffThreadKey",
            KeyCode.F9,
            "组合键 [ProbeModifierKey + 此键] 触发 Probe-B2（NavWorld .NET 10 后台线程并发安全测试）");

        CycleWorkersKey = config.Bind(
            "4. Hotkeys",
            "CycleWorkersKey",
            KeyCode.F10,
            "组合键 [ProbeModifierKey + 此键] 局内实时循环切换 M3b JobWorkerCount（7 -> 6 -> 8 -> 11 -> 15）并重置 120 帧窗口，便于同点位压测甜点线程数");

        // === 5. Probes (M0) ===
        ProbeARayCount = config.Bind(
            "5. Probes (M0)",
            "ProbeARayCount",
            256,
            new ConfigDescription("Probe-A 每轮测试射线总数", new AcceptableValueRange<int>(32, 1024)));

        ProbeARounds = config.Bind(
            "5. Probes (M0)",
            "ProbeARounds",
            5,
            new ConfigDescription("Probe-A 连续跨帧测试轮数", new AcceptableValueRange<int>(1, 20)));

        ProbeAMinCommandsPerJob = config.Bind(
            "5. Probes (M0)",
            "ProbeAMinCommandsPerJob",
            8,
            new ConfigDescription("Probe-A ScheduleBatch minCommandsPerJob 参数", new AcceptableValueRange<int>(1, 64)));

        ProbeBMaxNodesPerStep = config.Bind(
            "5. Probes (M0)",
            "ProbeBMaxNodesPerStep",
            64,
            new ConfigDescription("Probe-B 每次 ContinueFindPath 访问的最大节点数", new AcceptableValueRange<int>(8, 512)));

        // === 6. M1a: CPU Affinity & Job Workers ===
        M1aEnable = config.Bind(
            "6. M1a (Affinity & Jobs)",
            "Enable",
            true,
            "启用 M1a 模块（当 M1Stage >= M1a_Affinity 时生效）");

        M1aUnlockAllLogicalCores = config.Bind(
            "6. M1a (Affinity & Jobs)",
            "UnlockAllLogicalCores",
            true,
            "解除游戏‘仅物理核心’导致的 0x5555 锁核限制，释放全部逻辑核心（0xFFFF）并拦截 EFT 设置重锁");

        M1aJobWorkerCount = config.Bind(
            "6. M1a (Affinity & Jobs)",
            "JobWorkerCount",
            0,
            new ConfigDescription(
                "Unity JobWorkerCount 目标值（0=自动：仅锁核时下调防过载，全 16 核保持 15 满额；>0=手动指定）",
                new AcceptableValueRange<int>(0, 32)));

        // === 7. M1b: Dual-Frustum Parallel LOD & Native Animator/Trigger/Culling ===
        M1bEnable = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "Enable",
            true,
            "启用 M1b 模块（当 M1Stage >= M1b_BodyLod 时生效）");

        M1bUseBackgroundWorker = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "UseBackgroundWorker",
            true,
            "将双视锥可见性+滞回四档 LOD 评估投递至 .NET 10 后台线程池（纯值类型数组，零 Unity/IL2CPP 跨线程访问）");

        M1bT0MaxDistance = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "T0MaxDistance",
            30f,
            new ConfigDescription("T0 全保真近距半径 (m)，范围内保持 100% 原版动画/IK/触发器", new AcceptableValueRange<float>(10f, 100f)));

        M1bT1MaxDistance = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "T1MaxDistance",
            80f,
            new ConfigDescription("T1 主视锥中距上限 (m)；开镜视锥内 AI 无论距离均强制保底 T1", new AcceptableValueRange<float>(30f, 250f)));

        M1bT3MinOffscreenDistance = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "T3MinOffscreenDistance",
            50f,
            new ConfigDescription("主+开镜双视锥均不可见时进入 T3 深度休眠的最小距离 (m)（拉远至 50m 保中近距 AI 100% 满帧灵动）", new AcceptableValueRange<float>(15f, 150f)));

        M1bT3MinOccludedDistance = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "T3MinOccludedDistance",
            45f,
            new ConfigDescription("位于主视锥方向但已被 EFT 原生遮挡剔除（墙后/跨楼层）的 AI 进入 T3 动画降频的最小距离 (m)（拉远至 45m 消除墙后拐角顿挫）", new AcceptableValueRange<float>(20f, 200f)));

        M1bCombatT0MaxDistance = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "CombatT0MaxDistance",
            85f,
            new ConfigDescription("处于交战/受火力压制状态的 AI 在此距离内保底 T0（超过此距离保底 T1）", new AcceptableValueRange<float>(30f, 200f)));

        M1bHysteresisMeters = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "HysteresisMeters",
            8f,
            new ConfigDescription("距离降级滞回带宽 (m)，防止临界距离反复抖动", new AcceptableValueRange<float>(0f, 30f)));

        M1bDowngradeCooldownSec = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "DowngradeCooldownSec",
            0.35f,
            new ConfigDescription("升级后防抖降级冷却时间 (s)（升级零帧延迟，仅降级受冷却约束）", new AcceptableValueRange<float>(0f, 3.0f)));

        M1bStripEnabledAnimators = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "StripEnabledAnimators",
            true,
            "按档位裁剪 EnabledAnimators（T1 去 FBBIK；T2/T3 仅留 Thirdperson，原生关闭 ProcessEffectors/FBBIK/14次GetCurveValue/骨骼IK）");

        M1bDisableFarTriggerSearcher = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "DisableFarTriggerSearcher",
            true,
            "对 T1/T2/T3 远距 AI 关闭 TriggerColliderSearcher（直省 ~0.43ms/帧物理重叠探测）");

        M1bT3AnimatorMode = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "T3AnimatorMode",
            T3AnimatorThrottleMode.ManualThrottle,
            "T3 远距/不可见 AI 的原生 C++ Animator 抑制策略：Off=不动，CullCompletely=仅改剔除模式，ManualThrottle=关闭原生自动Tick并错峰手动步进（直击 10.63ms 黑盒）");

        M1bT2AnimatorStrideFrames = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "T2AnimatorStrideFrames",
            2,
            new ConfigDescription("T2 远距主视锥（>80m 未开镜）AI 动画错峰步长（1=满帧不降频，2=半帧率 ~30-40Hz 错峰，开镜 0 帧瞬时升 T1 满帧）", new AcceptableValueRange<int>(1, 6)));

        M1bT3AnimatorStrideFrames = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "T3AnimatorStrideFrames",
            4,
            new ConfigDescription("T3 远距不可见/墙后 AI 动画错峰步进间隔帧数（4=约 20~25Hz，配合 M4-U1 原生 8 核并行批次零阻塞且动作更灵动）", new AcceptableValueRange<int>(2, 20)));

        M1bSyncOfflineCulling = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "SyncOfflineCulling",
            true,
            "将双视锥结论同步至 LocalPlayer.botPlayerCulling（双视锥外 T3 设 Hidden，开镜目标强制 Visible，其余回 Auto）");

        // === 8. M1c: LateUpdate VisualPass/PropUpdate Throttling & Wakeup Guards ===
        M1cEnable = config.Bind(
            "8. M1c (VisualPass & Guards)",
            "Enable",
            true,
            "启用 M1c 模块（当 M1Stage >= M1c_FullM1 时生效）");

        M1cThrottleT3VisualPass = config.Bind(
            "8. M1c (VisualPass & Guards)",
            "ThrottleT3VisualPass",
            true,
            "对 T3 远距/不可见 AI 按错峰步长跳过 Player.VisualPass（保持 Player.LateUpdate 内 MovementContext/体力/IK配对计数 100% 完整）");

        M1cThrottleT3PropUpdate = config.Bind(
            "8. M1c (VisualPass & Guards)",
            "ThrottleT3PropUpdate",
            true,
            "对 T3 远距/不可见 AI 按错峰步长跳过 Player.PropUpdate 挂件骨骼拷贝");

        M1cT3VisualPassStrideFrames = config.Bind(
            "8. M1c (VisualPass & Guards)",
            "T3VisualPassStrideFrames",
            4,
            new ConfigDescription("T3 VisualPass/PropUpdate 错峰步进间隔帧数（与 T3 动画步长 4 对齐，保证远距转向/朝向响应丝滑）", new AcceptableValueRange<int>(2, 20)));

        M1cHitWakeDurationSec = config.Bind(
            "8. M1c (VisualPass & Guards)",
            "HitWakeDurationSec",
            3.5f,
            new ConfigDescription("受击（ApplyShot）后强制保持 T0 全保真的时间 (s)", new AcceptableValueRange<float>(1.0f, 15.0f)));

        // === 9. M2a/M2b: Experimental T3 Brain & Body Throttling (Default OFF to preserve 100% AI reactivity) ===
        M2aEnable = config.Bind(
            "9. M2a/b (Sim & Brain Throttle)",
            "M2aEnable",
            false,
            "【实验项，默认关闭以保持 100% AI 满血智商与反应】启用 M2a 模块（T3 远距非交战 AI 错峰跳过 BotOwner.UpdateManual 与 AICoreAgent；实测仅省 ~0.6ms 但会导致 45m+ AI 转身/记忆变慢）");

        M2aThrottleCoreAgent = config.Bind(
            "9. M2a/b (Sim & Brain Throttle)",
            "M2aThrottleCoreAgent",
            true,
            "在 AICoreController.Update 中对处于跳过帧的 T3 远距非交战 AI 同步跳过决策树（直切 0.43ms Brain.Unattributed）");

        M2bEnable = config.Bind(
            "9. M2a/b (Sim & Brain Throttle)",
            "M2bEnable",
            false,
            "【实验项，默认关闭】启用 M2b 模块（与 M2a 同相跳过 LocalPlayer.ManualUpdate 并累时传回 deltaTime）");

        M2bThrottleArmsUpdate = config.Bind(
            "9. M2a/b (Sim & Brain Throttle)",
            "M2bThrottleArmsUpdate",
            true,
            "与 LocalPlayer.ManualUpdate 同相累时步进 T3 非交战 AI 的 Player.ArmsUpdate(deltaTime)");

        M2bScaleT3CharControllerStep = config.Bind(
            "9. M2a/b (Sim & Brain Throttle)",
            "M2bScaleT3CharControllerStep",
            true,
            "在 M2b 累时步进期间，按步长同比放大 T3 远距 AI 的 SimpleCharacterController._fixedDeltaDistance（钳制 <= 0.28m，小于胶囊半径），防止单步越线触发 3~4 次 SingleMove 子步回退；唤醒/关停即时还原原值");

        M2bDisableT3DepenetrationWorkaround = config.Bind(
            "9. M2a/b (Sim & Brain Throttle)",
            "M2bDisableT3DepenetrationWorkaround",
            true,
            "对 M2b 降频中的 T3 远距非交战 AI 暂闭 SimpleCharacterController._resolveHuunityDepenetrationBug 额外射线回退，唤醒/关停即时还原原值");

        M2SimStrideFrames = config.Bind(
            "9. M2a/b (Sim & Brain Throttle)",
            "SimStrideFrames",
            4,
            new ConfigDescription("T3 远距非交战 AI 大脑与位移同相错峰步长（4=整除 T3AnimStride=8，在 80-90 FPS 下保持 ~20-23Hz 流畅巡逻且零互质冗余帧）", new AcceptableValueRange<int>(2, 8)));

        M2MinThrottleDistance = config.Bind(
            "9. M2a/b (Sim & Brain Throttle)",
            "MinThrottleDistance",
            45f,
            new ConfigDescription("允许进入 M2 模拟降频的最小距离 (m)；小于此距离即使在墙后也保持 100% 满帧模拟", new AcceptableValueRange<float>(20f, 150f)));

        M2HearWakeDurationSec = config.Bind(
            "9. M2a/b (Sim & Brain Throttle)",
            "HearWakeDurationSec",
            3.0f,
            new ConfigDescription("听觉唤醒（BotHearingSensor.SoundHeared wasHeard=true）后强制满帧响应的时间 (s)", new AcceptableValueRange<float>(0.5f, 10.0f)));

        M2MaxAccumulatedDtSec = config.Bind(
            "9. M2a/b (Sim & Brain Throttle)",
            "MaxAccumulatedDtSec",
            0.12f,
            new ConfigDescription("累时步进传入 ManualUpdate/ArmsUpdate 的最大单步 deltaTime 安全上限 (s)，防止大步穿模", new AcceptableValueRange<float>(0.05f, 0.25f)));

        // === 10. M2c: Probe-A Async Combat Vision Raycast Batcher (Experimental, Default OFF) ===
        M2cEnable = config.Bind(
            "10. M2c (Async Vision Raycasts)",
            "M2cEnable",
            false,
            "【实验项，默认关闭】启用 M2c 异步视觉射线批处理（严格探头防滞阈值下实测命中率仅 3.4%，日常保持原版瞬时同步 Linecast 以确保零探头延迟）");

        M2cMinAsyncDistance = config.Bind(
            "10. M2c (Async Vision Raycasts)",
            "MinAsyncDistance",
            22f,
            new ConfigDescription("低于此距离 (m) 的近战/走廊视觉射线无条件走原版瞬时同步 Linecast", new AcceptableValueRange<float>(5f, 80f)));

        M2cMaxCacheAgeSec = config.Bind(
            "10. M2c (Async Vision Raycasts)",
            "MaxCacheAgeSec",
            0.40f,
            new ConfigDescription("无遮挡异步视觉射线结果最大有效年龄 (s)", new AcceptableValueRange<float>(0.05f, 0.80f)));

        M2cMaxEndpointDriftMeters = config.Bind(
            "10. M2c (Async Vision Raycasts)",
            "MaxEndpointDriftMeters",
            0.65f,
            new ConfigDescription("无遮挡射线起点或目标点相对异步结果位移超过此阈值 (m) 时立刻回退原版同步检测", new AcceptableValueRange<float>(0.20f, 3.0f)));

        M2cMaxOccludedCacheAgeSec = config.Bind(
            "10. M2c (Async Vision Raycasts)",
            "MaxOccludedCacheAgeSec",
            0.20f,
            new ConfigDescription("被墙体/掩体遮挡结果的严格最大有效年龄 (s)，防止掩体后探头出现半秒反应延迟", new AcceptableValueRange<float>(0.05f, 0.50f)));

        M2cMaxOccludedDriftMeters = config.Bind(
            "10. M2c (Async Vision Raycasts)",
            "MaxOccludedDriftMeters",
            0.28f,
            new ConfigDescription("被墙体/掩体遮挡结果的严格位移漂移阈值 (m)：Q/E 探头或横移 >0.28m 即 0 帧回退原版瞬时 Linecast", new AcceptableValueRange<float>(0.10f, 1.0f)));

        M2cMinRaysToSchedule = config.Bind(
            "10. M2c (Async Vision Raycasts)",
            "MinRaysToSchedule",
            2,
            new ConfigDescription("单帧至少积攒多少条 >=15m 视觉射线才提交 RaycastCommand.ScheduleBatch（避免 0~1 条射线低负载帧的额外调度开销）", new AcceptableValueRange<int>(1, 16)));

        M2cMinCommandsPerJob = config.Bind(
            "10. M2c (Async Vision Raycasts)",
            "MinCommandsPerJob",
            4,
            new ConfigDescription("RaycastCommand.ScheduleBatch minCommandsPerJob 粒度", new AcceptableValueRange<int>(1, 32)));

        // === 11. M3: WPR-Backed Surgical Optimizations (Zero AI IQ Loss) ===
        M3aEnable = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3aEnable",
            true,
            "启用 M3a 动画并行批处理修复（WPR 实测原 StepThrottledAnimators 主线程同步阻塞高达 9.2%）");

        M3aKeepT2NativeParallel = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3aKeepT2NativeParallel",
            true,
            "M3a：让 T2 远距可见 AI 留在 Unity 原生多核并行 DirectorUpdateAnimation 管线（比主线程同步 ManualThrottle 快 2.5 倍且动画更丝滑）");

        M3aSkipT3ArmsAnimator = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3aSkipT3ArmsAnimator",
            false,
            "【默认关闭】对 T3 AI 停跑 ArmsAnimator 会导致霰弹枪 Scav 装弹时丢失 UtilityOperationEvent 并刷红字报错，切勿开启");

        M3aUseNativeBatchPulse = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3aUseNativeBatchPulse",
            false,
            "【实验项，默认关闭】T3 BodyAnimator 改用单帧 enabled=true/false 脉冲（每帧频繁触发 Unity Animator::AddToManager 重绑，可能抵消 M3c~f 收益；默认保持 M1b 低开销 ManualThrottle）");

        M3bEnable = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3bEnable",
            true,
            "启用 M3b JobWorkerCount 黄金甜点调优（保持 0xFFFF 全 16 线程亲和性，消除 W=15 引发的每秒 1.54 万次内核唤醒风暴）");

        M3bJobWorkerCount = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3bJobWorkerCount",
            8,
            new ConfigDescription(
                "M3b Unity JobWorkerCount 目标值（默认 8，8C/16T 实测零抖动甜点；0=自动；局内按 RightAlt+F10 可在 7/6/8/11/15 间实时循环实测）",
                new AcceptableValueRange<int>(0, 32)));

        M3cEnable = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3cEnable",
            true,
            "启用 M3c BSG 物理邻居缓存与 4合1 get_bounds() 修复（SimpleCharacterController.UpdateNeighboursColliders 2.5% + ColliderExtrusion.RefreshNeighbours 4.7%）");

        M3cNeighbourCacheMarginMeters = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3cNeighbourCacheMarginMeters",
            0.45f,
            new ConfigDescription("M3c 邻居检索球保守外扩安全余量 (m)（满足三角不等式严格超集 + 满容自动回退，零穿模）", new AcceptableValueRange<float>(0.10f, 1.0f)));

        M3cNeighbourCacheMaxAgeSec = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3cNeighbourCacheMaxAgeSec",
            0.10f,
            new ConfigDescription("M3c 物理邻居缓存最大有效年龄 (s)（默认 0.10s = 10Hz 刷新，兼顾高命中率与动态门/障碍物实时性）", new AcceptableValueRange<float>(0.02f, 0.25f)));

        M3cCacheMainPlayer = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3cCacheMainPlayer",
            false,
            "M3c 是否也对主玩家启用 SimpleCharacterController 邻居位移缓存（默认 false：主玩家仅应用 4合1 get_bounds 修复以保持 100% 逐子步原生手感）");

        M3dEnable = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3dEnable",
            true,
            "启用 M3d MovementContext.CanStandAt AI 位置+高度单调空间缓存（WPR 实测 BotMover 渐近蹲起每帧空跑 OverlapBoxNonAlloc 占主线程 3.8%；仅对 AI 生效，主玩家完全不干预）");

        M3dCanStandCacheMaxAgeSec = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3dCanStandCacheMaxAgeSec",
            0.16f,
            new ConfigDescription("M3d AI CanStandAt 空间缓存最大有效年龄 (s)", new AcceptableValueRange<float>(0.04f, 0.50f)));

        M3dCanStandCacheMaxDriftMeters = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3dCanStandCacheMaxDriftMeters",
            0.15f,
            new ConfigDescription("M3d AI CanStandAt 位移超过此阈值 (m) 立即失效重算", new AcceptableValueRange<float>(0.05f, 0.50f)));

        M3eEnable = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3eEnable",
            true,
            "启用 M3e BotGroupHostility.UpdateHostilityStatusForAllPlayers 错峰 4Hz + 事件零延迟标脏（WPR 实测每帧 LINQ 占主线程 3.7%，交火/死亡/刷人时 0 帧立刻重算）");

        M3eHostilityIntervalSec = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3eHostilityIntervalSec",
            0.25f,
            new ConfigDescription("M3e 静态无事件时同一 AI 小队阵营敌对判定最小刷新间隔 (s)（默认 0.25s = 4Hz，受击/击杀/人数变化立即 0 帧刷新）", new AcceptableValueRange<float>(0.05f, 1.0f)));

        M3fEnable = config.Bind(
            "11. M3 (WPR Surgical)",
            "M3fEnable",
            true,
            "启用 M3f FirearmController.WeaponOverlapping 远距 AI 守卫（WPR 实测 1.0%；主玩家与 T0 近战 AI 保持 100% 满帧，T1/T2/T3 远距非收枪 AI 跳过多余射线）");

        // === 12. M4: Rust Native Inline Hooks (UnityPlayer.dll C++ & GameAssembly.dll) ===
        M4Enable = config.Bind(
            "12. M4 (Rust Native Engine Hooks)",
            "M4Enable",
            true,
            "启用 M4 Rust 原生伴生 DLL（SPTMultiCoreAI_Native.dll）底层直击优化总开关");

        M4U1AnimParallel = config.Bind(
            "12. M4 (Rust Native Engine Hooks)",
            "M4U1AnimParallel",
            true,
            "M4-U1 [UnityPlayer.dll]: 原生 Hook UP!0x8EFD20 (Animator::UpdateAvatars) + UP!0x10CEAD0 (PlayableGraph::PrepareFrameJob)，彻底删除串行 StepThrottledAnimators (8.2%) 并将 T3 动画送入 Unity 8 核并行管线");

        M4U2JobQueueTso = config.Bind(
            "12. M4 (Rust Native Engine Hooks)",
            "M4U2JobQueueTso",
            true,
            "M4-U2 [UnityPlayer.dll]: 可逆 16 字节原子热补丁消除 JobQueue::Steal (UP!0x14DC704/0x14DC901) 中两处 x86-64 TSO 硬件冗余 Load-Load lock or 屏障（直击 3.5% 主线程 + 4.7% Worker 自耗时）");

        M4U3LightO1 = config.Bind(
            "12. M4 (Rust Native Engine Hooks)",
            "M4U3LightO1",
            true,
            "M4-U3 [UnityPlayer.dll]: 首帧探针校验 [LightManager+0x1C] 后，将 Camera.Cull 灯光链表 O(N) 指针追逐计数 (UP!0x143AEA3, 1.5%) 替换为 O(1) 读取");

        M4U4LodAvx2 = config.Bind(
            "12. M4 (Rust Native Engine Hooks)",
            "M4U4LodAvx2",
            true,
            "M4-U4 [UnityPlayer.dll]: 原生 Hook UP!0x12E9340 (LODGroupManager::CalculateLODsJob)，用 Rust AVX2+FMA 8 路向量化替代 59,542 个 LODGroup 的标量 sqrtss 循环（直击 2.2% 主线程 + Worker）");

        M4G1aGroundRayCache = config.Bind(
            "12. M4 (Rust Native Engine Hooks)",
            "M4G1aGroundRayCache",
            true,
            "M4-G1a [GameAssembly.dll]: Rust 零桥接 Hook GroundCollisionRaycast (GA!0x888A90, 3.7%)，仅对站稳平地的 AI 启用 5ns 空间缓存（主角 100% 不碰）");

        M4G1aGroundCacheMaxAgeMs = config.Bind(
            "12. M4 (Rust Native Engine Hooks)",
            "M4G1aGroundCacheMaxAgeMs",
            80,
            new ConfigDescription("M4-G1a AI 平地 GroundCollisionRaycast 空间缓存最大有效寿命 (ms)", new AcceptableValueRange<int>(15, 200)));

        M4G1bPoseConverge = config.Bind(
            "12. M4 (Rust Native Engine Hooks)",
            "M4G1bPoseConverge",
            true,
            "M4-G1b [GameAssembly.dll]: Rust 零桥接 Hook BotMover.ManualUpdate (GA!0x1AC4C90, 2.8%)，一步收敛指数渐近姿态尾流并对低矮掩体受阻防抖，根治 CanStandAt + 室内白算灌木 FoliageIntersectionSystem 刷屏");

        M4G1cHostilityRust = config.Bind(
            "12. M4 (Rust Native Engine Hooks)",
            "M4G1cHostilityRust",
            true,
            "M4-G1c [GameAssembly.dll]: Rust 零桥接 Hook BotGroupHostility.UpdateHostilityStatusForAllPlayers (GA!0x1BA5A40)，高频 16Hz (60ms) + 交火/死亡/刷人 0 帧立刻刷新，消除 0.25s 延迟担忧并去除托管桥接");

        M4G1cHostilityIntervalMs = config.Bind(
            "12. M4 (Rust Native Engine Hooks)",
            "M4G1cHostilityIntervalMs",
            100,
            new ConfigDescription("M4-G1c Rust 阵营敌对刷新间隔 (ms)（默认 100ms = 10Hz + 交火/死亡/刷人 0 帧立刻刷新，0=100% 每帧原版）", new AcceptableValueRange<int>(0, 500)));
    }
}
