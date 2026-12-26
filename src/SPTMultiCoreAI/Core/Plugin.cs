using System;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using SPTMultiCoreAI.AsyncVision;
using SPTMultiCoreAI.BodyLod;
using SPTMultiCoreAI.Diagnostics;
using SPTMultiCoreAI.Native;
using SPTMultiCoreAI.SimThrottle;
using SPTMultiCoreAI.Surgical;

namespace SPTMultiCoreAI.Core;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public class Plugin : BasePlugin
{
    public const string PluginGuid = "com.spt.multicoreai";
    public const string PluginName = "SPT-MultiCore-AI";
    public const string PluginVersion = "0.5.1";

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

        // Initialize M4 Rust native hooks FIRST so verified native prologues are hooked cleanly before Harmony touches anything
        NativeBridge.Initialize();

        // Functional M1 + M3 patches; M4-G2 retires idle M2 AiSimPatches unless user explicitly opted into experimental M2!
        AffinityTuner.Initialize(HarmonyInstance);
        BodyLodPatches.Apply(HarmonyInstance);
        if (ModConfig.M2aEnable.Value || ModConfig.M2bEnable.Value || ModConfig.M2cEnable.Value)
        {
            AiSimPatches.Apply(HarmonyInstance);
        }
        else
        {
            LogSource.LogInfo("[M4-G2] M2 disabled -> skipped attaching 6 idle M2 Harmony/ReversePInvoke bridges (0 bridge overhead).");
        }
        SurgicalPatches.Apply(HarmonyInstance);

        // Optional M0/M0.5/M2 profiler hooks
        ProfilerPatches.Apply(HarmonyInstance, ModConfig.HookTier.Value);

        AddComponent<RuntimeBehaviour>();

        LogSource.LogInfo(
            $"[{PluginName} v{PluginVersion}] Ready | Stage={ModConfig.M1Stage.Value} ({AffinityTuner.StatusShort}) | " +
            $"M4Native={(NativeBridge.IsLoaded ? $"0x{NativeBridge.InstalledMask:X2}/Flags=0x{NativeBridge.ActiveFlags:X2}" : "OFF")} | " +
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
            // Restore tracked AI cleanly BEFORE toggling M4-U1 so enabled/speed state transitions are 100% spotless
            BodyLodController.RestoreAllTrackedToVanilla("StageChanged");
            NativeBridge.ApplyCurrentPolicy("StageChanged");
            NativeBridge.ResetRaidCaches();
            NativeBridge.ResetStats();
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
            NativeBridge.ApplyCurrentPolicy("M3SurgicalChanged");
            SurgicalOptimizations.ResetAll();
            HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);
            ProfilerHud.ForceRefresh();
        }

        void OnM4NativeChanged(object sender, EventArgs args)
        {
            BodyLodController.RestoreAllTrackedToVanilla("M4ConfigChanged");
            NativeBridge.ApplyCurrentPolicy("M4ConfigChanged");
            NativeBridge.ResetStats();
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
        ModConfig.M4Enable.SettingChanged += OnM4NativeChanged;
        ModConfig.M4U1AnimParallel.SettingChanged += OnM4NativeChanged;
        ModConfig.M4U2JobQueueTso.SettingChanged += OnM4NativeChanged;
        ModConfig.M4U3LightO1.SettingChanged += OnM4NativeChanged;
        ModConfig.M4U4LodAvx2.SettingChanged += OnM4NativeChanged;
        ModConfig.M4G1aGroundRayCache.SettingChanged += OnM4NativeChanged;
        ModConfig.M4G1aGroundCacheMaxAgeMs.SettingChanged += OnM4NativeChanged;
        ModConfig.M4G1bPoseConverge.SettingChanged += OnM4NativeChanged;
        ModConfig.M4G1cHostilityRust.SettingChanged += OnM4NativeChanged;
        ModConfig.M4G1cHostilityIntervalMs.SettingChanged += OnM4NativeChanged;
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
