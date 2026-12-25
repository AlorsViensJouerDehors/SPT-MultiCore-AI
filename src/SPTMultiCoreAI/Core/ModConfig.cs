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
    M1c_FullM1 = 3
}

public enum T3AnimatorThrottleMode
{
    Off = 0,
    CullCompletely = 1,
    ManualThrottle = 2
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

    // Active stage helpers
    internal static bool IsM1aActive =>
        RuntimeActive.Value && M1Stage.Value >= M1StagePreset.M1a_Affinity && M1aEnable.Value;

    internal static bool IsM1bActive =>
        RuntimeActive.Value && M1Stage.Value >= M1StagePreset.M1b_BodyLod && M1bEnable.Value;

    internal static bool IsM1cActive =>
        RuntimeActive.Value && M1Stage.Value >= M1StagePreset.M1c_FullM1 && M1cEnable.Value;

    internal static string ActiveM1SummaryTag()
    {
        if (!RuntimeActive.Value || M1Stage.Value == M1StagePreset.Off)
        {
            return "M1_OFF";
        }

        string tag = M1Stage.Value.ToString();
        if (IsM1bActive)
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
            M1StagePreset.M1c_FullM1,
            "M1 优化阶段档位（局内按 Insert 实时步进单变量 A/B：Off -> M1a_Affinity -> M1b_BodyLod -> M1c_FullM1；切回 Off 即时还原原版状态）");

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
            35f,
            new ConfigDescription("主+开镜双视锥均不可见时进入 T3 深度休眠的最小距离 (m)", new AcceptableValueRange<float>(15f, 150f)));

        M1bT3MinOccludedDistance = config.Bind(
            "7. M1b (Body LOD & Animators)",
            "T3MinOccludedDistance",
            40f,
            new ConfigDescription("位于主视锥方向但已被 EFT 原生遮挡剔除（墙后/跨楼层）的 AI 进入 T3 动画降频的最小距离 (m)", new AcceptableValueRange<float>(20f, 200f)));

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
            8,
            new ConfigDescription("T3 不可见/墙后 AI ManualThrottle 错峰步进间隔帧数（8=约 8~10Hz 错峰）", new AcceptableValueRange<int>(2, 20)));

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
            8,
            new ConfigDescription("T3 VisualPass/PropUpdate 错峰步进间隔帧数（默认与 T3 动画步长对齐）", new AcceptableValueRange<int>(2, 20)));

        M1cHitWakeDurationSec = config.Bind(
            "8. M1c (VisualPass & Guards)",
            "HitWakeDurationSec",
            3.5f,
            new ConfigDescription("受击（ApplyShot）后强制保持 T0 全保真的时间 (s)", new AcceptableValueRange<float>(1.0f, 15.0f)));
    }
}
