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
    V2_Full = 3
}

public enum T3AnimatorThrottleMode
{
    Off = 0,
    ManualThrottle = 1
}

internal static class ModConfig
{
    // 1. General
    internal static ConfigEntry<bool> RuntimeActive;
    internal static ConfigEntry<M1StagePreset> M1Stage;
    internal static ConfigEntry<string> ReportOutputDir;

    // 2. Profiler (F8 / HUD)
    internal static ConfigEntry<ProfilerHookTier> HookTier;
    internal static ConfigEntry<float> BaselineNoAiFrameMs;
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

    // 6. M1a / M3b: CPU Affinity & Job Workers
    internal static ConfigEntry<bool> M1aEnable;
    internal static ConfigEntry<bool> M1aUnlockAllLogicalCores;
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

    internal static string ActiveM1SummaryTag()
    {
        if (!RuntimeActive.Value || M1Stage.Value == M1StagePreset.Off)
        {
            return "OFF";
        }

        string tag = M1Stage.Value.ToString();
        if (IsV2Active)
        {
            tag += $"_W{BodyLod.AffinityTuner.CurrentJobWorkerCount}_RustV2";
            if (V2P101SyncCoalesce.Value) tag += "_P101Sync";
            if (V2P102CcGrounded.Value) tag += "_P102CC";
            if (V2P105PhysicsRust.Value) tag += "_P105Phy";
            if (V2P301Clouds10Hz.Value) tag += "_P301Cld";
            if (V2P303Scope6mCull.Value) tag += "_P303Scp";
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
            M1StagePreset.V2_Full,
            "优化阶段档位（默认 V2_Full：Rust v2.0 全量零副作用原版屎山接管 + M4 引擎底层优化 + 100% 满血 AI；局内按 Insert 在 Off -> M1c_FullM1 -> M4_v1 -> V2_Full 之间无损热切换）");

        ReportOutputDir = config.Bind(
            "1. General",
            "ReportOutputDir",
            defaultLogsDir,
            "120帧 F8 性能报告与 CSV 输出目录（默认写入项目 SPT-MultiCore-AI\\logs）");

        // === 2. Profiler (F8 / HUD) ===
        HookTier = config.Bind(
            "2. Profiler (F8 / HUD)",
            "HookTier",
            ProfilerHookTier.Off,
            "启动时挂载的 Profiler Harmony 钩子级别（需重启生效）：Off=零钩子纯净游玩（默认），Coarse=顶层根节点，Detailed=全部父子节点");

        BaselineNoAiFrameMs = config.Bind(
            "2. Profiler (F8 / HUD)",
            "BaselineNoAiFrameMs",
            7.4f,
            new ConfigDescription(
                "0-AI 基线帧耗时 (ms)，用于闭环估算 Native C++ 黑盒耗时",
                new AcceptableValueRange<float>(1.0f, 30.0f)));

        WindowFrames = config.Bind(
            "2. Profiler (F8 / HUD)",
            "WindowFrames",
            120,
            new ConfigDescription(
                "每多少帧汇总一次统计窗口（默认 120 帧）",
                new AcceptableValueRange<int>(30, 600)));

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
            "立即导出当前 120 帧闭环 Profiler 报告（Markdown + CSV）至 ReportOutputDir");

        CycleM1StageKey = config.Bind(
            "4. Hotkeys",
            "CycleM1StageKey",
            KeyCode.Insert,
            "局内无损循环切换优化档位（Off -> M1c_FullM1 -> M4_v1 -> V2_Full -> Off）");

        ModifierKey = config.Bind(
            "4. Hotkeys",
            "ModifierKey",
            KeyCode.RightAlt,
            "组合功能键修饰键（配合 CycleWorkersKey 切换 JobWorkerCount）");

        CycleWorkersKey = config.Bind(
            "4. Hotkeys",
            "CycleWorkersKey",
            KeyCode.F10,
            "组合键 [ModifierKey + 此键] 局内实时循环切换 JobWorkerCount（7 -> 6 -> 8 -> 11 -> 15）");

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
            new ConfigDescription("M4-G1c 阵营敌对稳态刷新间隔 (ms)（v2.1 默认 250ms = 4Hz + 交火/死亡/刷人 0 帧立即刷新，0=100%每帧原版）", new AcceptableValueRange<int>(0, 500)));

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
    }
}
