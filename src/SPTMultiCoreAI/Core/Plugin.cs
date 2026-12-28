using System;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using SPTMultiCoreAI.BodyLod;
using SPTMultiCoreAI.Diagnostics;
using SPTMultiCoreAI.Native;
using SPTMultiCoreAI.Rendering;

namespace SPTMultiCoreAI.Core;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public class Plugin : BasePlugin
{
    public const string PluginGuid = "com.spt.multicoreai";
    public const string PluginName = "SPT-MultiCore-AI";
    public const string PluginVersion = "2.6.1";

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

        // Initialize Rust v2.0 native hooks FIRST so verified native prologues are hooked cleanly before Harmony touches anything
        NativeBridge.Initialize();

        // Minimal functional C# Harmony hooks (5 total: 1 affinity guard + 4 BodyLod/wakeup hooks; all physics/AI/render hooks live in zero-bridge Rust!)
        AffinityTuner.Initialize(HarmonyInstance);
        BodyLodPatches.Apply(HarmonyInstance);
        OpticCameraOptimizer.Initialize();
        LootShadowOptimizer.Initialize(HarmonyInstance);

        // Optional M0 profiler hooks (default Off = 0 profiler Harmony hooks)
        ProfilerPatches.Apply(HarmonyInstance, ModConfig.HookTier.Value);

        AddComponent<RuntimeBehaviour>();

        LogSource.LogInfo(
            $"[{PluginName} v{PluginVersion}] Ready | Stage={ModConfig.M1Stage.Value} ({AffinityTuner.StatusShort}) | " +
            $"RustV2={(NativeBridge.IsLoaded ? $"Mask=0x{NativeBridge.InstalledMask:X7}/Flags=0x{NativeBridge.ActiveFlags:X7}" : "OFF")} | " +
            $"M1Hooks={BodyLodPatches.AttachedCount}/{BodyLodPatches.TotalAttemptedCount} | " +
            $"ProfilerTier={ModConfig.HookTier.Value} ({ProfilerPatches.AttachedCount}/{ProfilerPatches.TotalAttemptedCount}) | " +
            $"Hotkeys: {ModConfig.CycleM1StageKey.Value}=Stage, {ModConfig.CycleHudKey.Value}=HUD, {ModConfig.ToggleRuntimeKey.Value}=Pause, {ModConfig.DumpReportKey.Value}=Dump | " +
            $"{ModConfig.ModifierKey.Value}+[F5:SpinUs F6:StealSpin F7:Iso F8:Win120/600 F9:T2Par F10:Wrk F11:NativeVP]");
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
            OpticCameraOptimizer.EnsureShadowRestored();
            GlobalShadowOptimizer.OnConfigOrStageChanged("StageChanged");
            LootShadowOptimizer.OnConfigOrStageChanged("StageChanged");
            NativeBridge.ApplyCurrentPolicy("StageChanged");
            NativeBridge.ResetRaidCaches();
            NativeBridge.ResetStats();
            HierarchicalProfiler.ResetWindow(clearCompletedSnapshot: true);
            ProfilerHud.ForceRefresh();
        }

        void OnNativeConfigChanged(object sender, EventArgs args)
        {
            BodyLodController.RestoreAllTrackedToVanilla("NativeConfigChanged");
            NativeBridge.ApplyCurrentPolicy("NativeConfigChanged");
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
