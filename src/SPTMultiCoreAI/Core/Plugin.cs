using System;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using SPTMultiCoreAI.AsyncVision;
using SPTMultiCoreAI.BodyLod;
using SPTMultiCoreAI.Diagnostics;
using SPTMultiCoreAI.SimThrottle;
using SPTMultiCoreAI.Surgical;

namespace SPTMultiCoreAI.Core;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public class Plugin : BasePlugin
{
    public const string PluginGuid = "com.spt.multicoreai";
    public const string PluginName = "SPT-MultiCore-AI";
    public const string PluginVersion = "0.4.1";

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

        // Functional M1 + M2 + M3 patches always attach (even when Profiler HookTier=Off for pure FPS benchmarking)
        AffinityTuner.Initialize(HarmonyInstance);
        BodyLodPatches.Apply(HarmonyInstance);
        AiSimPatches.Apply(HarmonyInstance);
        SurgicalPatches.Apply(HarmonyInstance);

        // Optional M0/M0.5/M2 profiler hooks
        ProfilerPatches.Apply(HarmonyInstance, ModConfig.HookTier.Value);

        AddComponent<RuntimeBehaviour>();

        LogSource.LogInfo(
            $"[{PluginName} v{PluginVersion}] Ready | Stage={ModConfig.M1Stage.Value} ({AffinityTuner.StatusShort}) | " +
            $"M1Hooks={BodyLodPatches.AttachedCount}/{BodyLodPatches.TotalAttemptedCount} | " +
            $"M2Hooks={AiSimPatches.AttachedCount}/{AiSimPatches.TotalAttemptedCount} | " +
            $"M3Hooks={SurgicalPatches.AttachedCount}/{SurgicalPatches.TotalAttemptedCount} | " +
            $"ProfilerTier={ModConfig.HookTier.Value} ({ProfilerPatches.AttachedCount}/{ProfilerPatches.TotalAttemptedCount}) | " +
            $"Hotkeys: {ModConfig.CycleM1StageKey.Value}=Stage, {ModConfig.CycleHudKey.Value}=HUD, {ModConfig.ToggleRuntimeKey.Value}=Pause, {ModConfig.DumpReportKey.Value}=Dump, {ModConfig.ProbeModifierKey.Value}+{ModConfig.CycleWorkersKey.Value}=Workers");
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
            // Always restore tracked AI cleanly on stage switch so M3a NativeBatchPulse speed/enabled transitions stay 100% spotless
            BodyLodController.RestoreAllTrackedToVanilla("StageChanged");
            if (!ModConfig.IsM2cAsyncVisionActive)
            {
                AsyncVisionBatcher.AbortAndDispose("StageChanged");
            }
            AsyncVisionBatcher.ResetStats();
            SurgicalOptimizations.ResetAll();
            HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);
            ProfilerHud.ForceRefresh();
        }

        void OnM3SurgicalChanged(object sender, EventArgs args)
        {
            SurgicalOptimizations.ResetAll();
            HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);
            ProfilerHud.ForceRefresh();
        }

        ModConfig.RuntimeActive.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.M1Stage.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.M1aEnable.SettingChanged += OnM1aSettingChanged;
        ModConfig.M1aUnlockAllLogicalCores.SettingChanged += OnM1aSettingChanged;
        ModConfig.M1aJobWorkerCount.SettingChanged += OnM1aSettingChanged;
        ModConfig.M2aEnable.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.M2bEnable.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.M2cEnable.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.M2SimStrideFrames.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.M3aEnable.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.M3aKeepT2NativeParallel.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.M3aSkipT3ArmsAnimator.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.M3aUseNativeBatchPulse.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.M3bEnable.SettingChanged += OnM1aSettingChanged;
        ModConfig.M3bJobWorkerCount.SettingChanged += OnM1aSettingChanged;
        ModConfig.M3cEnable.SettingChanged += OnM3SurgicalChanged;
        ModConfig.M3dEnable.SettingChanged += OnM3SurgicalChanged;
        ModConfig.M3eEnable.SettingChanged += OnM3SurgicalChanged;
        ModConfig.M3fEnable.SettingChanged += OnM3SurgicalChanged;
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
