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

internal static class ModConfig
{
    // General
    internal static ConfigEntry<bool> RuntimeActive;
    internal static ConfigEntry<string> ReportOutputDir;

    // Profiler (M0)
    internal static ConfigEntry<ProfilerHookTier> HookTier;
    internal static ConfigEntry<float> BaselineNoAiFrameMs;
    internal static ConfigEntry<int> WindowFrames;
    internal static ConfigEntry<int> AutoLogEveryNWindows;
    internal static ConfigEntry<bool> AutoRunEngineAudit;
    internal static ConfigEntry<float> EngineAuditDelaySeconds;

    // HUD
    internal static ConfigEntry<HudDisplayMode> HudMode;
    internal static ConfigEntry<int> HudX;
    internal static ConfigEntry<int> HudY;

    // Hotkeys (non-conflicting with MyAILimit F9/F10 and ConfigManager F12)
    internal static ConfigEntry<KeyCode> CycleHudKey;
    internal static ConfigEntry<KeyCode> ToggleRuntimeKey;
    internal static ConfigEntry<KeyCode> DumpReportKey;
    internal static ConfigEntry<KeyCode> ProbeModifierKey;
    internal static ConfigEntry<KeyCode> EngineAuditKey;
    internal static ConfigEntry<KeyCode> ProbeAKey;
    internal static ConfigEntry<KeyCode> ProbeBKey;
    internal static ConfigEntry<KeyCode> ProbeBOffThreadKey;

    // Probes (M0)
    internal static ConfigEntry<int> ProbeARayCount;
    internal static ConfigEntry<int> ProbeARounds;
    internal static ConfigEntry<int> ProbeAMinCommandsPerJob;
    internal static ConfigEntry<int> ProbeBMaxNodesPerStep;

    internal static string ResolveDefaultLogsDir()
    {
        return Path.Combine(BepInEx.Paths.GameRootPath, "SPT-MultiCore-AI", "logs");
    }

    internal static void Bind(ConfigFile config)
    {
        string defaultLogsDir = ResolveDefaultLogsDir();

        RuntimeActive = config.Bind(
            "1. General",
            "RuntimeActive",
            true,
            "主开关（局内按 F7 可实时切换 Active / Off；M0 阶段控制 Profiler 采样，M1+ 控制优化模块 A/B 切换）");

        ReportOutputDir = config.Bind(
            "1. General",
            "ReportOutputDir",
            defaultLogsDir,
            "M0 体检报告、120帧账本与 Probe 日志输出目录（默认写入项目 SPT-MultiCore-AI\\logs）");

        HookTier = config.Bind(
            "2. Profiler (M0)",
            "HookTier",
            ProfilerHookTier.Detailed,
            "启动时挂载的 Profiler Harmony 钩子级别（需重启生效）：Off=零钩子纯净压测，Coarse=仅8个顶层根节点，Detailed=全部23个父子节点");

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

        CycleHudKey = config.Bind(
            "4. Hotkeys",
            "CycleHudKey",
            KeyCode.F6,
            "循环切换 HUD 模式（Hidden / Compact / Detailed）");

        ToggleRuntimeKey = config.Bind(
            "4. Hotkeys",
            "ToggleRuntimeKey",
            KeyCode.F7,
            "实时切换插件运行状态（Active / Off）并重置当前采样窗口");

        DumpReportKey = config.Bind(
            "4. Hotkeys",
            "DumpReportKey",
            KeyCode.F8,
            "立即导出当前 120 帧闭环 Profiler 报告（Markdown + CSV）至 ReportOutputDir");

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
            "组合键 [ProbeModifierKey + 此键] 触发 Probe-B2（NavWorld .NET 10 后台线程并发安全测试，仅在 B1 通过后手动运行）");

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
    }
}
