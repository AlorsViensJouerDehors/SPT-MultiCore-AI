using System;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using SPTMultiCoreAI.BodyLod;
using SPTMultiCoreAI.Diagnostics;
using SPTMultiCoreAI.MultiCore;
using SPTMultiCoreAI.Native;
using SPTMultiCoreAI.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace SPTMultiCoreAI.Core;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
// Soft-depend on SAIN / FairPlayFix / Fika so their Harmony/Dobby patches attach FIRST.
// Any method already patched by SAIN or Fika (e.g. BotMover.ManualUpdate) is then cleanly
// skipped by Rust's prologue byte signature verifier without double-hooking or overwriting.
[BepInDependency("me.sol.sain", BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency("com.dafeiyu.sain5.fairplayfix", BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency("com.fika.core", BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency("com.fika.headless", BepInDependency.DependencyFlags.SoftDependency)]
public class Plugin : BasePlugin
{
    public const string PluginGuid = "com.spt.multicoreai";
    public const string PluginName = "SPT-MultiCore-AI";
    public const string PluginVersion = "3.2.0";

    internal static ManualLogSource LogSource;
    internal static Harmony HarmonyInstance;
    internal static bool MyAILimitDetected { get; private set; }
    internal static bool IsHeadlessProcess { get; private set; }
    internal static bool FikaCoreDetected { get; private set; }
    internal static bool FikaHeadlessPluginDetected { get; private set; }
    internal static bool SainDetected { get; private set; }
    internal static bool SainFairPlayFixDetected { get; private set; }

    internal static bool IsHeadlessModeActive => IsHeadlessProcess && ModConfig.HeadlessEnable.Value;

    public override void Load()
    {
        LogSource = Log;
        ModConfig.Bind(Config);
        HookLiveConfigChanges();

        DetectRuntimeEnvironment();

        LogSource.LogInfo(
            $"[{PluginName} v{PluginVersion}] Loading on .NET {Environment.Version}, OS={Environment.OSVersion}, " +
            $"LogicalCores={Environment.ProcessorCount}, Mode={(IsHeadlessProcess ? "Fika-Headless" : "Client")}, " +
            $"FikaCore={FikaCoreDetected}, FikaHeadless={FikaHeadlessPluginDetected}, SAIN={SainDetected}");

        CheckPluginCoexistence();
        Il2CppLayoutVerifier.VerifyAll();

        HarmonyInstance = new Harmony(PluginGuid);

        // Initialize Rust native hooks (after SAIN/Fika due to SoftDependency, so any already-hooked prologue is cleanly yielded)
        NativeBridge.Initialize();
        LogLegacyConfigHintsIfNeeded();

        // Minimal functional C# Harmony hooks (affinity guard + BodyLod/wakeup hooks; headless skips all rendering/camera/shadow/profiler hooks)
        AffinityTuner.Initialize(HarmonyInstance);
        BodyLodPatches.Apply(HarmonyInstance);
        MultiCoreCoverPatches.Apply(HarmonyInstance);
        if (!IsHeadlessModeActive)
        {
            OpticCameraOptimizer.Initialize();
            LootShadowOptimizer.Initialize(HarmonyInstance);
            ProfilerPatches.Apply(HarmonyInstance, ModConfig.HookTier.Value);
        }

        AddComponent<RuntimeBehaviour>();

        if (IsHeadlessModeActive)
        {
            LogSource.LogInfo(
                $"[{PluginName} v{PluginVersion}] Ready | Mode=Headless-SimOnly | Stage={ModConfig.M1Stage.Value} ({AffinityTuner.StatusShort}) | " +
                $"RustV2={(NativeBridge.IsLoaded ? $"Mask=0x{NativeBridge.InstalledMask:X10}/Flags=0x{NativeBridge.ActiveFlags:X10}" : "OFF")} | " +
                $"M1Hooks={BodyLodPatches.AttachedCount}/{BodyLodPatches.TotalAttemptedCount} | " +
                $"FeedFarAiTables={ModConfig.HeadlessFeedFarAiTables.Value} | StatsLogInterval={ModConfig.HeadlessStatsLogIntervalSec.Value}s");
        }
        else
        {
            LogSource.LogInfo(
                $"[{PluginName} v{PluginVersion}] Ready | Mode=Client | Stage={ModConfig.M1Stage.Value} ({AffinityTuner.StatusShort}) | " +
                $"RustV2={(NativeBridge.IsLoaded ? $"Mask=0x{NativeBridge.InstalledMask:X10}/Flags=0x{NativeBridge.ActiveFlags:X10}" : "OFF")} | " +
                $"M1Hooks={BodyLodPatches.AttachedCount}/{BodyLodPatches.TotalAttemptedCount} | " +
                $"ProfilerTier={ModConfig.HookTier.Value} ({ProfilerPatches.AttachedCount}/{ProfilerPatches.TotalAttemptedCount}) | " +
                $"Hotkeys: {ModConfig.CycleM1StageKey.Value}=Stage, {ModConfig.CycleHudKey.Value}=HUD, {ModConfig.ToggleRuntimeKey.Value}=Pause, {ModConfig.DumpReportKey.Value}=Dump | " +
                $"{ModConfig.ModifierKey.Value}+[F5:SpinUs F6:StealSpin F7:Iso F8:Win120/600 F9:T2Par F10:Wrk F11:NativeVP]");
        }
    }

    private static void HookLiveConfigChanges()
    {
        void OnAffinitySettingChanged(object sender, EventArgs args)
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
            if (!IsHeadlessModeActive)
            {
                OpticCameraOptimizer.EnsureShadowRestored();
                GlobalShadowOptimizer.OnConfigOrStageChanged("StageChanged");
                LootShadowOptimizer.OnConfigOrStageChanged("StageChanged");
            }
            NativeBridge.ApplyCurrentPolicy("StageChanged");
            NativeBridge.ResetRaidCaches();
            if (!IsHeadlessModeActive)
            {
                OpticCameraOptimizer.InvalidateCachedCameraPtrs();
            }
            MultiCoreBrainCoordinator.OnConfigOrStageChanged();
            NativeBridge.ResetStats();
            HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);
            ProfilerHud.ForceRefresh();
        }

        void OnNativeConfigChanged(object sender, EventArgs args)
        {
            BodyLodController.RestoreAllTrackedToVanilla("NativeConfigChanged");
            MultiCoreCoverPatches.Apply(HarmonyInstance);
            NativeBridge.ApplyCurrentPolicy("NativeConfigChanged");
            if (!IsHeadlessModeActive)
            {
                OpticCameraOptimizer.InvalidateCachedCameraPtrs();
            }
            NativeBridge.ResetStats();
            HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);
            ProfilerHud.ForceRefresh();
        }

        ModConfig.RuntimeActive.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.M1Stage.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.M1aEnable.SettingChanged += OnAffinitySettingChanged;
        ModConfig.M1aUnlockAllLogicalCores.SettingChanged += OnAffinitySettingChanged;
        ModConfig.M1aRespectExternalCcdAffinity.SettingChanged += OnAffinitySettingChanged;
        ModConfig.M1aJobWorkerCount.SettingChanged += OnAffinitySettingChanged;
        ModConfig.M3bEnable.SettingChanged += OnAffinitySettingChanged;
        ModConfig.M3bJobWorkerCount.SettingChanged += OnAffinitySettingChanged;
        ModConfig.HeadlessEnable.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.HeadlessFeedFarAiTables.SettingChanged += OnNativeConfigChanged;
        ModConfig.M1bKeepT2NativeParallel.SettingChanged += OnStageOrRuntimeChanged;

        // M4 v1 native flags
        ModConfig.M4Enable.SettingChanged += OnNativeConfigChanged;
        ModConfig.M4U1AnimParallel.SettingChanged += OnNativeConfigChanged;
        ModConfig.M4U2JobQueueTso.SettingChanged += OnNativeConfigChanged;
        ModConfig.M4U3LightO1.SettingChanged += OnNativeConfigChanged;
        ModConfig.M4U4LodAvx2.SettingChanged += OnNativeConfigChanged;
        ModConfig.M4G1aGroundRayCache.SettingChanged += OnNativeConfigChanged;
        ModConfig.M4G1aGroundCacheMaxAgeMs.SettingChanged += OnNativeConfigChanged;
        ModConfig.M4G1bPoseConverge.SettingChanged += OnNativeConfigChanged;
        ModConfig.M4G1cHostilityRust.SettingChanged += OnNativeConfigChanged;
        ModConfig.M4G1cHostilityIntervalMs.SettingChanged += OnNativeConfigChanged;

        // V2 native flags
        ModConfig.V2Enable.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P101SyncCoalesce.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P102CcGrounded.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P103AudioCullPos.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P104MuzzleCool.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P105PhysicsRust.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P107OverheatCold.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P108MiscCleanup.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P201CanStandFoliage.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P202HealLogFix.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P203aMeasureStep.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P204aAiTaskNoAlloc.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P207aNavMeshReuse.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P301Clouds10Hz.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P303Scope6mCull.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P305BlittableCache.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P306aSoftMask5Hz.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P309Weather10Hz.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P401FbbikFarSkip.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2P402FlaresBatch.SettingChanged += OnNativeConfigChanged;
        ModConfig.V2DebugSpamNop.SettingChanged += OnNativeConfigChanged;
        ModConfig.V21SetAimDedup.SettingChanged += OnNativeConfigChanged;
        ModConfig.V21FarDepenetrationSkip.SettingChanged += OnNativeConfigChanged;
        ModConfig.V21FarHealthStamina4Hz.SettingChanged += OnNativeConfigChanged;
        ModConfig.V21MalfunctionCache.SettingChanged += OnNativeConfigChanged;
        ModConfig.V22JobQueueSpin.SettingChanged += OnNativeConfigChanged;
        ModConfig.V22CullFlagsAvx2.SettingChanged += OnNativeConfigChanged;
        ModConfig.V25MetaXrStaticThrottle.SettingChanged += OnNativeConfigChanged;
        ModConfig.V25LodSmartCombatCull.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.V25P302ThrottleT3ArmsAnim.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.V26ThrottleT1ArmsAnim.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.V25M4U1ThrottleT2Parallel.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.V25NativeVisualProp.SettingChanged += OnNativeConfigChanged;
        ModConfig.M1cEnable.SettingChanged += OnNativeConfigChanged;
        ModConfig.M1cThrottleT3VisualPass.SettingChanged += OnNativeConfigChanged;
        ModConfig.M1cThrottleT3PropUpdate.SettingChanged += OnNativeConfigChanged;
        ModConfig.V25P401SceneIkDirect.SettingChanged += OnNativeConfigChanged;
        ModConfig.V25CoreIsolationMode.SettingChanged += OnAffinitySettingChanged;
        ModConfig.V25JobQueueSpinUs.SettingChanged += OnNativeConfigChanged;
        ModConfig.V26JobQueueStealSpinPatch.SettingChanged += OnNativeConfigChanged;
        ModConfig.WindowFrames.SettingChanged += (_, _) =>
        {
            HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);
            ProfilerHud.ForceRefresh();
        };
        ModConfig.V25LightCullOpt.SettingChanged += OnNativeConfigChanged;
        ModConfig.V25OpticLodCache.SettingChanged += OnNativeConfigChanged;
        ModConfig.V3Enable.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.V3KinematicLocomotion.SettingChanged += OnNativeConfigChanged;
        ModConfig.V3T3KinematicStride.SettingChanged += OnNativeConfigChanged;
        ModConfig.V3T3BodyAnimStride.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.V3FarArmsLateThrottle.SettingChanged += OnNativeConfigChanged;
        ModConfig.V3MultiCoreBrainPool.SettingChanged += OnNativeConfigChanged;
        ModConfig.V3BrainWorkerCount.SettingChanged += OnNativeConfigChanged;
        ModConfig.V3BrainIntervalMs.SettingChanged += OnNativeConfigChanged;
        ModConfig.V3AsyncBatchRaycast.SettingChanged += OnStageOrRuntimeChanged;
        ModConfig.V32RayCacheConsumer.SettingChanged += OnNativeConfigChanged;
        ModConfig.V32RayOcclusionLod.SettingChanged += OnNativeConfigChanged;
        ModConfig.V32CoverFastPath.SettingChanged += OnNativeConfigChanged;
        ModConfig.V31MainLodCache.SettingChanged += OnNativeConfigChanged;
        ModConfig.V31MainLodMoveMeters.SettingChanged += OnNativeConfigChanged;
        ModConfig.V31MainLodMaxAgeMs.SettingChanged += OnNativeConfigChanged;
        ModConfig.V25OpticShadowMode.SettingChanged += (_, _) =>
        {
            OpticCameraOptimizer.EnsureShadowRestored();
            HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);
            ProfilerHud.ForceRefresh();
        };

        void OnShadowSettingChanged(object sender, EventArgs args)
        {
            OpticCameraOptimizer.EnsureShadowRestored();
            GlobalShadowOptimizer.OnConfigOrStageChanged("ConfigChanged");
            HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);
            ProfilerHud.ForceRefresh();
            if (RaidContext.IsInRaid)
            {
                ProfilerHud.NotifyToast($"Shadow -> {GlobalShadowOptimizer.BuildTelemetryShort()} | Window reset");
            }
        }

        void OnLootShadowSettingChanged(object sender, EventArgs args)
        {
            LootShadowOptimizer.OnConfigOrStageChanged("ConfigChanged");
            HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);
            ProfilerHud.ForceRefresh();
            if (RaidContext.IsInRaid)
            {
                ProfilerHud.NotifyToast($"LootShadow -> {LootShadowOptimizer.BuildTelemetryShort()} | Window reset");
            }
        }

        ModConfig.V25GlobalShadowMode.SettingChanged += OnShadowSettingChanged;
        ModConfig.V25ShadowCascadeMode.SettingChanged += OnShadowSettingChanged;
        ModConfig.V25ShadowOutdoorScale.SettingChanged += OnShadowSettingChanged;
        ModConfig.V25ShadowIndoorScale.SettingChanged += OnShadowSettingChanged;
        ModConfig.V25LootShadowMode.SettingChanged += OnLootShadowSettingChanged;
        ModConfig.V25LootShadowMaxExtent.SettingChanged += OnLootShadowSettingChanged;
    }

    private static void LogLegacyConfigHintsIfNeeded()
    {
        if (ModConfig.RuntimeActive.Value && ModConfig.M1Stage.Value == M1StagePreset.V2_Full && ModConfig.V3Enable.Value)
        {
            LogSource.LogInfo(
                "[Config Upgrade Hint] M1Stage is currently 'V2_Full' (from an older config). Switch M1Stage -> 'V3_Full' in F12 (or press Insert) to activate v3.2 V3-KIN, V3-ARM, MainLOD Cache & 8-Core Ray/Cover consumers.");
        }
        if (ModConfig.IsV3Active && !ModConfig.V3AsyncBatchRaycast.Value)
        {
            LogSource.LogInfo(
                "[Config Upgrade Hint] V3AsyncBatchRaycast is disabled (likely carried over from v3.1.x .cfg). Enable it in F12 (or regenerate .cfg) to activate v3.2 8-core AI raycast offloading & solid-wall occlusion LOD.");
        }
    }

    private static void DetectRuntimeEnvironment()
    {
        bool headless = false;
        try
        {
            if (Application.isBatchMode) headless = true;
        }
        catch { }

        try
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) headless = true;
        }
        catch { }

        try
        {
            foreach (string arg in Environment.GetCommandLineArgs())
            {
                if (string.Equals(arg, "-batchmode", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg, "-nographics", StringComparison.OrdinalIgnoreCase))
                {
                    headless = true;
                    break;
                }
            }
        }
        catch { }

        try
        {
            var plugins = IL2CPPChainloader.Instance?.Plugins;
            if (plugins != null)
            {
                FikaHeadlessPluginDetected = plugins.ContainsKey("com.fika.headless");
                if (FikaHeadlessPluginDetected) headless = true;
                FikaCoreDetected = plugins.ContainsKey("com.fika.core");
                SainDetected = plugins.ContainsKey("me.sol.sain");
                SainFairPlayFixDetected = plugins.ContainsKey("com.dafeiyu.sain5.fairplayfix");
            }
        }
        catch { }

        IsHeadlessProcess = headless;
    }

    private static void CheckPluginCoexistence()
    {
        try
        {
            if (IL2CPPChainloader.Instance?.Plugins != null &&
                IL2CPPChainloader.Instance.Plugins.ContainsKey("com.local.myailimit"))
            {
                MyAILimitDetected = true;
                LogSource.LogWarning("[Coexistence] Detected 'MyAILimit' (F9/F10). Keep MyAILimit OFF (VANILLA) during A/B benchmarks.");
            }
        }
        catch (Exception ex)
        {
            LogSource.LogDebug($"[Coexistence] Plugin scan skipped: {ex.Message}");
        }
    }
}
