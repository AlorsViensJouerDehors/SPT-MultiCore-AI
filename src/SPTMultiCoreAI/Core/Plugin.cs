using System;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using SPTMultiCoreAI.BodyLod;
using SPTMultiCoreAI.Diagnostics;

namespace SPTMultiCoreAI.Core;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public class Plugin : BasePlugin
{
    public const string PluginGuid = "com.spt.multicoreai";
    public const string PluginName = "SPT-MultiCore-AI";
    public const string PluginVersion = "0.2.0";

    internal static ManualLogSource LogSource;
    internal static Harmony HarmonyInstance;
    internal static bool MyAILimitDetected { get; private set; }

    public override void Load()
    {
        LogSource = Log;
        ModConfig.Bind(Config);
        HookLiveConfigChanges();

        LogSource.LogInfo($"[{PluginName} v{PluginVersion}] Loading on .NET {Environment.Version}, OS={Environment.OSVersion}, LogicalCores={Environment.ProcessorCount}");

        CheckPluginCoexistence();
        Il2CppLayoutVerifier.VerifyAll();

        HarmonyInstance = new Harmony(PluginGuid);

        // Functional M1 patches always attach (even when Profiler HookTier=Off for pure FPS benchmarking)
        AffinityTuner.Initialize(HarmonyInstance);
        BodyLodPatches.Apply(HarmonyInstance);

        // Optional M0/M0.5 profiler hooks
        ProfilerPatches.Apply(HarmonyInstance, ModConfig.HookTier.Value);

        AddComponent<RuntimeBehaviour>();

        LogSource.LogInfo(
            $"[{PluginName} v{PluginVersion}] Ready | M1Stage={ModConfig.M1Stage.Value} ({AffinityTuner.StatusShort}) | " +
            $"M1Hooks={BodyLodPatches.AttachedCount}/{BodyLodPatches.TotalAttemptedCount} | " +
            $"ProfilerTier={ModConfig.HookTier.Value} ({ProfilerPatches.AttachedCount}/{ProfilerPatches.TotalAttemptedCount}) | " +
            $"Hotkeys: {ModConfig.CycleM1StageKey.Value}=M1Stage, {ModConfig.CycleHudKey.Value}=HUD, {ModConfig.ToggleRuntimeKey.Value}=Pause, {ModConfig.DumpReportKey.Value}=Dump");
    }

    private static void HookLiveConfigChanges()
    {
        void OnM1aSettingChanged(object sender, EventArgs args)
        {
            AffinityTuner.ApplyCurrentPolicy("ConfigChanged");
            HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);
            ProfilerHud.ForceRefresh();
        }

        void OnStageOrRuntimeChanged(object sender, EventArgs args)
        {
            AffinityTuner.ApplyCurrentPolicy("StageChanged");
            if (!ModConfig.IsM1bActive)
            {
                BodyLodController.RestoreAllTrackedToVanilla("StageChanged");
            }
            HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);
            ProfilerHud.ForceRefresh();
        }

        ModConfig.RuntimeActive.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.M1Stage.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.M1aEnable.SettingChanged += OnM1aSettingChanged;
        ModConfig.M1aUnlockAllLogicalCores.SettingChanged += OnM1aSettingChanged;
        ModConfig.M1aJobWorkerCount.SettingChanged += OnM1aSettingChanged;
    }

    private static void CheckPluginCoexistence()
    {
        try
        {
            if (IL2CPPChainloader.Instance?.Plugins != null &&
                IL2CPPChainloader.Instance.Plugins.ContainsKey("com.local.myailimit"))
            {
                MyAILimitDetected = true;
                LogSource.LogWarning("[Coexistence] Detected 'MyAILimit' (F9/F10). Keep MyAILimit OFF (VANILLA) during M1 A/B benchmarks.");
            }
        }
        catch (Exception ex)
        {
            LogSource.LogDebug($"[Coexistence] Plugin scan skipped: {ex.Message}");
        }
    }
}
