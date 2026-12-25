using System;
using System.Collections.Generic;
using System.Reflection;
using Audio.SpatialSystem;
using EFT;
using EFT.CameraControl;
using EFT.NextObservedPlayer;
using EFT.Weather;
using HarmonyLib;
using Il2CppSystems.Effects;
using SPTMultiCoreAI.Core;

namespace SPTMultiCoreAI.Diagnostics;

internal static class ProfilerPatches
{
    private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
    private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;

    internal static int AttachedCount { get; private set; }
    internal static int TotalAttemptedCount { get; private set; }
    internal static readonly List<string> FailedHooks = new();

    internal static void Apply(Harmony harmony, ProfilerHookTier tier)
    {
        AttachedCount = 0;
        TotalAttemptedCount = 0;
        FailedHooks.Clear();

        if (tier == ProfilerHookTier.Off)
        {
            Plugin.LogSource.LogInfo("[ProfilerPatches] HookTier=Off -> ZERO profiler Harmony hooks attached (pure benchmark mode).");
            return;
        }

        // === COARSE (Top-Level Roots) ===
        PatchSingle(harmony, typeof(BotsController), "UpdateByUnity", AnyInstance,
            nameof(Brain_UpdateByUnity_Prefix), nameof(Brain_UpdateByUnity_Postfix));

        PatchSingle(harmony, typeof(Player), "UpdateTick", AnyInstance,
            nameof(Body_UpdateTick_Prefix), nameof(Body_UpdateTick_Postfix));
        PatchSingle(harmony, typeof(Player), "FixedUpdate", AnyInstance,
            nameof(Body_FixedUpdate_Prefix), nameof(Body_FixedUpdate_Postfix));
        PatchSingle(harmony, typeof(Player), "FixedUpdateTick", AnyInstance,
            nameof(Body_FixedUpdateTick_Prefix), nameof(Body_FixedUpdateTick_Postfix));
        PatchSingle(harmony, typeof(Player), "LateUpdate", AnyInstance,
            nameof(Body_LateUpdate_Prefix), nameof(Body_LateUpdate_Postfix));

        PatchSingle(harmony, typeof(Player), "ExecuteLocalSceneIkBatch", AnyStatic,
            nameof(Body_LocalSceneIk_Prefix), nameof(Body_LocalSceneIk_Postfix));
        PatchSingle(harmony, typeof(Player), "ApplyLocalSceneIkPostBatch", AnyStatic,
            nameof(Body_LocalSceneIk_Prefix), nameof(Body_LocalSceneIk_Postfix));

        if (tier == ProfilerHookTier.Detailed)
        {
            // === DETAILED: Brain Children ===
            PatchSingle(harmony, typeof(AITaskManager), "Update", AnyInstance,
                nameof(Brain_AITaskManager_Prefix), nameof(Brain_AITaskManager_Postfix));
            PatchSingle(harmony, typeof(LookSensor), "UpdateLook", AnyInstance,
                nameof(Brain_LookSensor_Prefix), nameof(Brain_LookSensor_Postfix));
            PatchSingle(harmony, typeof(EnemyPartVision), "DoCastAndCacheObstacles", AnyInstance,
                nameof(Brain_VisionCast_Prefix), nameof(Brain_VisionCast_Postfix));
            PatchSingle(harmony, typeof(EnemyPartVision), "CheckCanShoot", AnyInstance,
                nameof(Brain_ShootCast_Prefix), nameof(Brain_ShootCast_Postfix));
            PatchSingle(harmony, typeof(BotOwner), "UpdateManual", AnyInstance,
                nameof(Brain_UpdateManual_Prefix), nameof(Brain_UpdateManual_Postfix));
            // Priority.First/Last so Brain_AICoreController measures BOTH vanilla and M2a filtered loop
            PatchSingle(harmony, typeof(AICoreController), "Update", AnyInstance,
                nameof(Brain_AICoreController_Prefix), nameof(Brain_AICoreController_Postfix),
                prefixPriority: Priority.First, postfixPriority: Priority.Last);
            PatchSingle(harmony, typeof(CoverPointMaster), "GetCoverPointMain", AnyInstance,
                nameof(Brain_CoverSearch_Prefix), nameof(Brain_CoverSearch_Postfix));
            PatchAllOverloads(harmony, typeof(BotPathFinderCorePoints), "CalculatePathFull", AnyStatic,
                nameof(Brain_PathFindFull_Prefix), nameof(Brain_PathFindFull_Postfix));
            PatchSingle(harmony, typeof(BotPathFinderCorePoints), "FindPath", AnyStatic,
                nameof(Brain_PathFindNav_Prefix), nameof(Brain_PathFindNav_Postfix));
            PatchSingle(harmony, typeof(BotsConnections), "ManualUpdate", AnyInstance,
                nameof(Brain_Connections_Prefix), nameof(Brain_Connections_Postfix));
            PatchSingle(harmony, typeof(BotCalcGoal), "CalcGoalForBot", AnyInstance,
                nameof(Brain_CalcGoal_Prefix), nameof(Brain_CalcGoal_Postfix));

            // === DETAILED: Body Children ===
            PatchSingle(harmony, typeof(LocalPlayer), "ManualUpdate", AnyInstance,
                nameof(Body_ManualUpdate_Prefix), nameof(Body_ManualUpdate_Postfix));
            PatchSingle(harmony, typeof(MovementContext), "DirectApplyMotion", AnyInstance,
                nameof(Body_DelayedMove_Prefix), nameof(Body_DelayedMove_Postfix));
            PatchSingle(harmony, typeof(Player), "ComplexUpdate", AnyInstance,
                nameof(Body_ComplexUpdate_Prefix), nameof(Body_ComplexUpdate_Postfix));
            PatchSingle(harmony, typeof(Player), "VisualPass", AnyInstance,
                nameof(Body_VisualPass_Prefix), nameof(Body_VisualPass_Postfix));
            PatchSingle(harmony, typeof(Player), "PropUpdate", AnyInstance,
                nameof(Body_PropUpdate_Prefix), nameof(Body_PropUpdate_Postfix));
            PatchSingle(harmony, typeof(IkBatchScheduler), "ExecuteFullBodyStage", AnyStatic,
                nameof(Body_IkFullBodyStage_Prefix), nameof(Body_IkFullBodyStage_Postfix));
            PatchSingle(harmony, typeof(Player), "ExecuteLocalSceneFovBatch", AnyStatic,
                nameof(Body_FovBatch_Prefix), nameof(Body_FovBatch_Postfix));
            PatchSingle(harmony, typeof(Player), "FBBIKUpdate", AnyInstance,
                nameof(Body_FBBIK_Prefix), nameof(Body_FBBIK_Postfix));
            PatchSingle(harmony, typeof(Player), "BodyUpdate", AnyInstance,
                nameof(Body_BodyUpdate_Prefix), nameof(Body_BodyUpdate_Postfix));
            PatchSingle(harmony, typeof(Player), "ArmsUpdate", AnyInstance,
                nameof(Body_Arms_Prefix), nameof(Body_Arms_Postfix));
            PatchSingle(harmony, typeof(Player), "ArmsLateUpdate", AnyInstance,
                nameof(Body_Arms_Prefix), nameof(Body_Arms_Postfix));
            PatchSingle(harmony, typeof(Player), "HealthControllerUpdate", AnyInstance,
                nameof(Body_Health_Prefix), nameof(Body_Health_Postfix));
            PatchSingle(harmony, typeof(Player), "UpdateTriggerColliderSearcher", AnyInstance,
                nameof(Body_Trigger_Prefix), nameof(Body_Trigger_Postfix));
            PatchSingle(harmony, typeof(Player), "UpdateMuffledState", AnyInstance,
                nameof(Body_Audio_Prefix), nameof(Body_Audio_Postfix));
            PatchSingle(harmony, typeof(Player), "UpdateBreathStatus", AnyInstance,
                nameof(Body_Audio_Prefix), nameof(Body_Audio_Postfix));
            PatchSingle(harmony, typeof(Player), "UpdateStepSourceRolloff", AnyInstance,
                nameof(Body_Audio_Prefix), nameof(Body_Audio_Postfix));

            // === DETAILED: World / 0-AI Base Floor Unmasking Subsystems (Diagnostic, all ICF=1) ===
            PatchSingle(harmony, typeof(GameWorld), "Update", AnyInstance,
                nameof(World_GameWorld_Prefix), nameof(World_GameWorld_Postfix));
            PatchSingle(harmony, typeof(GPUCullingManager), "LateUpdate", AnyInstance,
                nameof(World_GPUCulling_Prefix), nameof(World_GPUCulling_Postfix));
            PatchSingle(harmony, typeof(VolumetricLightRenderer), "Update", AnyInstance,
                nameof(World_Lighting_Prefix), nameof(World_Lighting_Postfix));
            PatchSingle(harmony, typeof(VolumetricLightRenderer), "OnPreRender", AnyInstance,
                nameof(World_Lighting_Prefix), nameof(World_Lighting_Postfix));
            PatchSingle(harmony, typeof(AmbientLight), "Update", AnyInstance,
                nameof(World_Lighting_Prefix), nameof(World_Lighting_Postfix));
            PatchSingle(harmony, typeof(AmbientLight), "LateUpdate", AnyInstance,
                nameof(World_Lighting_Prefix), nameof(World_Lighting_Postfix));
            PatchSingle(harmony, typeof(AreaLightRenderer), "Update", AnyInstance,
                nameof(World_Lighting_Prefix), nameof(World_Lighting_Postfix));
            PatchSingle(harmony, typeof(TubeLightRenderer), "Update", AnyInstance,
                nameof(World_Lighting_Prefix), nameof(World_Lighting_Postfix));
            PatchSingle(harmony, typeof(TOD_Sky), "LateUpdate", AnyInstance,
                nameof(World_SkyWeather_Prefix), nameof(World_SkyWeather_Postfix));
            PatchSingle(harmony, typeof(TODSkySimple), "Update", AnyInstance,
                nameof(World_SkyWeather_Prefix), nameof(World_SkyWeather_Postfix));
            PatchSingle(harmony, typeof(WeatherControllerMono), "LateUpdate", AnyInstance,
                nameof(World_SkyWeather_Prefix), nameof(World_SkyWeather_Postfix));
            PatchSingle(harmony, typeof(PlayerCameraController), "Update", AnyInstance,
                nameof(World_CameraOptic_Prefix), nameof(World_CameraOptic_Postfix));
            PatchSingle(harmony, typeof(PlayerCameraController), "LateUpdate", AnyInstance,
                nameof(World_CameraOptic_Prefix), nameof(World_CameraOptic_Postfix));
            PatchSingle(harmony, typeof(OpticComponentUpdater), "LateUpdate", AnyInstance,
                nameof(World_CameraOptic_Prefix), nameof(World_CameraOptic_Postfix));
            PatchSingle(harmony, typeof(OpticCameraUpdaterRs), "LateUpdate", AnyInstance,
                nameof(World_CameraOptic_Prefix), nameof(World_CameraOptic_Postfix));
            PatchSingle(harmony, typeof(PrismEffects), "OnRenderImage", AnyInstance,
                nameof(World_PostFx_Prefix), nameof(World_PostFx_Postfix));

            PatchSingle(harmony, typeof(SpatialAudioSystem), "Update", AnyInstance,
                nameof(World_SpatialAudio_Prefix), nameof(World_SpatialAudio_Postfix));
            PatchSingle(harmony, typeof(SpatialAudioSystem), "LateUpdate", AnyInstance,
                nameof(World_SpatialAudio_Prefix), nameof(World_SpatialAudio_Postfix));
            PatchSingle(harmony, typeof(BetterAudio), "Update", AnyInstance,
                nameof(World_BetterAudio_Prefix), nameof(World_BetterAudio_Postfix));
            PatchSingle(harmony, typeof(BetterAudio), "LateUpdate", AnyInstance,
                nameof(World_BetterAudio_Prefix), nameof(World_BetterAudio_Postfix));
            PatchSingle(harmony, typeof(ObservedCullingManager), "Update", AnyInstance,
                nameof(World_ObservedCulling_Prefix), nameof(World_ObservedCulling_Postfix));
            PatchSingle(harmony, typeof(PlayerSpiritBase), "Update", AnyInstance,
                nameof(World_PlayerSpirit_Prefix), nameof(World_PlayerSpirit_Postfix));
        }

        if (FailedHooks.Count > 0)
        {
            Plugin.LogSource.LogWarning($"[ProfilerPatches] {FailedHooks.Count} hooks failed: {string.Join("; ", FailedHooks)}");
        }
    }

    private static void PatchSingle(
        Harmony harmony,
        Type targetType,
        string methodName,
        BindingFlags flags,
        string prefixName,
        string postfixName,
        int prefixPriority = Priority.Normal,
        int postfixPriority = Priority.Normal)
    {
        TotalAttemptedCount++;
        string label = $"{targetType.Name}.{methodName}";
        try
        {
            var target = targetType.GetMethod(methodName, flags);
            if (target == null)
            {
                FailedHooks.Add($"{label} (not found)");
                return;
            }

            var pre = typeof(ProfilerPatches).GetMethod(prefixName, BindingFlags.Static | BindingFlags.NonPublic);
            var post = typeof(ProfilerPatches).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic);
            harmony.Patch(
                target,
                prefix: new HarmonyMethod(pre) { priority = prefixPriority },
                postfix: new HarmonyMethod(post) { priority = postfixPriority });
            AttachedCount++;
        }
        catch (Exception ex)
        {
            FailedHooks.Add($"{label} ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private static void PatchAllOverloads(Harmony harmony, Type targetType, string methodName, BindingFlags flags, string prefixName, string postfixName)
    {
        var methods = targetType.GetMethods(flags);
        var pre = typeof(ProfilerPatches).GetMethod(prefixName, BindingFlags.Static | BindingFlags.NonPublic);
        var post = typeof(ProfilerPatches).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic);
        int matched = 0;

        foreach (var m in methods)
        {
            if (m.Name != methodName) continue;
            matched++;
            TotalAttemptedCount++;
            try
            {
                harmony.Patch(m, prefix: new HarmonyMethod(pre), postfix: new HarmonyMethod(post));
                AttachedCount++;
            }
            catch (Exception ex)
            {
                FailedHooks.Add($"{targetType.Name}.{methodName}({m.GetParameters().Length}p) ({ex.GetType().Name}: {ex.Message})");
            }
        }

        if (matched == 0)
        {
            TotalAttemptedCount++;
            FailedHooks.Add($"{targetType.Name}.{methodName} (no overloads found)");
        }
    }

    // ==================== BRAIN ROOTS & CHILDREN ====================

    private static void Brain_UpdateByUnity_Prefix(BotsController __instance, out long __state)
    {
        RaidContext.CaptureBotsController(__instance);
        __state = HierarchicalProfiler.Begin(ProfileSlot.Brain_UpdateByUnity, isRoot: true, isBrain: true);
    }
    private static void Brain_UpdateByUnity_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Brain_UpdateByUnity, isRoot: true, isBrain: true, __state);

    private static void Brain_AITaskManager_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.Brain_AITaskManager, isRoot: false, isBrain: true);
    private static void Brain_AITaskManager_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Brain_AITaskManager, isRoot: false, isBrain: true, __state);

    private static void Brain_LookSensor_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.Brain_LookSensor, isRoot: false, isBrain: true);
    private static void Brain_LookSensor_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Brain_LookSensor, isRoot: false, isBrain: true, __state);

    private static void Brain_VisionCast_Prefix(bool __runOriginal, out long __state) =>
        __state = __runOriginal ? HierarchicalProfiler.Begin(ProfileSlot.Brain_VisionCast, isRoot: false, isBrain: true) : 0L;
    private static void Brain_VisionCast_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Brain_VisionCast, isRoot: false, isBrain: true, __state);

    private static void Brain_ShootCast_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.Brain_ShootCast, isRoot: false, isBrain: true);
    private static void Brain_ShootCast_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Brain_ShootCast, isRoot: false, isBrain: true, __state);

    private static void Brain_UpdateManual_Prefix(bool __runOriginal, out long __state) =>
        __state = __runOriginal ? HierarchicalProfiler.Begin(ProfileSlot.Brain_UpdateManual, isRoot: false, isBrain: true) : 0L;
    private static void Brain_UpdateManual_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Brain_UpdateManual, isRoot: false, isBrain: true, __state);

    private static void Brain_AICoreController_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.Brain_AICoreController, isRoot: false, isBrain: true);
    private static void Brain_AICoreController_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Brain_AICoreController, isRoot: false, isBrain: true, __state);

    private static void Brain_CoverSearch_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.Brain_CoverSearch, isRoot: false, isBrain: true);
    private static void Brain_CoverSearch_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Brain_CoverSearch, isRoot: false, isBrain: true, __state);

    private static void Brain_PathFindFull_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.Brain_PathFindFull, isRoot: false, isBrain: true);
    private static void Brain_PathFindFull_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Brain_PathFindFull, isRoot: false, isBrain: true, __state);

    private static void Brain_PathFindNav_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.Brain_PathFindNav, isRoot: false, isBrain: true);
    private static void Brain_PathFindNav_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Brain_PathFindNav, isRoot: false, isBrain: true, __state);

    private static void Brain_Connections_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.Brain_Connections, isRoot: false, isBrain: true);
    private static void Brain_Connections_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Brain_Connections, isRoot: false, isBrain: true, __state);

    private static void Brain_CalcGoal_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.Brain_CalcGoal, isRoot: false, isBrain: true);
    private static void Brain_CalcGoal_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Brain_CalcGoal, isRoot: false, isBrain: true, __state);

    // ==================== BODY ROOTS (AI-ONLY + MAIN PLAYER 0-AI TIMING + STATIC IK BATCH) ====================

    private static void Body_UpdateTick_Prefix(Player __instance, out long __state)
    {
        if (RaidContext.IsAiPlayerFast(__instance))
            __state = HierarchicalProfiler.Begin(ProfileSlot.Body_UpdateTick, isRoot: true, isBrain: false);
        else if (__instance != null && __instance.Pointer == RaidContext.MainPlayerPtr)
            __state = -HierarchicalProfiler.Begin(ProfileSlot.World_MainPlayer, isRoot: false, isBrain: false);
        else
            __state = 0L;
    }
    private static void Body_UpdateTick_Postfix(long __state)
    {
        if (__state > 0L) HierarchicalProfiler.End(ProfileSlot.Body_UpdateTick, isRoot: true, isBrain: false, __state);
        else if (__state < 0L) HierarchicalProfiler.End(ProfileSlot.World_MainPlayer, isRoot: false, isBrain: false, -__state);
    }

    private static void Body_FixedUpdate_Prefix(Player __instance, out long __state)
    {
        if (RaidContext.IsAiPlayerFast(__instance))
            __state = HierarchicalProfiler.Begin(ProfileSlot.Body_FixedUpdate, isRoot: true, isBrain: false);
        else if (__instance != null && __instance.Pointer == RaidContext.MainPlayerPtr)
            __state = -HierarchicalProfiler.Begin(ProfileSlot.World_MainPlayer, isRoot: false, isBrain: false);
        else
            __state = 0L;
    }
    private static void Body_FixedUpdate_Postfix(long __state)
    {
        if (__state > 0L) HierarchicalProfiler.End(ProfileSlot.Body_FixedUpdate, isRoot: true, isBrain: false, __state);
        else if (__state < 0L) HierarchicalProfiler.End(ProfileSlot.World_MainPlayer, isRoot: false, isBrain: false, -__state);
    }

    private static void Body_FixedUpdateTick_Prefix(Player __instance, out long __state) =>
        __state = RaidContext.IsAiPlayerFast(__instance)
            ? HierarchicalProfiler.Begin(ProfileSlot.Body_FixedUpdateTick, isRoot: true, isBrain: false) : 0L;
    private static void Body_FixedUpdateTick_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Body_FixedUpdateTick, isRoot: true, isBrain: false, __state);

    private static void Body_LateUpdate_Prefix(Player __instance, out long __state)
    {
        if (RaidContext.IsAiPlayerFast(__instance))
            __state = HierarchicalProfiler.Begin(ProfileSlot.Body_LateUpdate, isRoot: true, isBrain: false);
        else if (__instance != null && __instance.Pointer == RaidContext.MainPlayerPtr)
            __state = -HierarchicalProfiler.Begin(ProfileSlot.World_MainPlayer, isRoot: false, isBrain: false);
        else
            __state = 0L;
    }
    private static void Body_LateUpdate_Postfix(long __state)
    {
        if (__state > 0L) HierarchicalProfiler.End(ProfileSlot.Body_LateUpdate, isRoot: true, isBrain: false, __state);
        else if (__state < 0L) HierarchicalProfiler.End(ProfileSlot.World_MainPlayer, isRoot: false, isBrain: false, -__state);
    }

    private static void Body_LocalSceneIk_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.Body_LocalSceneIkBatch, isRoot: true, isBrain: false);
    private static void Body_LocalSceneIk_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Body_LocalSceneIkBatch, isRoot: true, isBrain: false, __state);

    // ==================== BODY CHILDREN (AI-ONLY) ====================

    private static void Body_ManualUpdate_Prefix(LocalPlayer __instance, bool __runOriginal, out long __state) =>
        __state = (__runOriginal && RaidContext.IsAiPlayerFast(__instance))
            ? HierarchicalProfiler.Begin(ProfileSlot.Body_ManualUpdate, isRoot: false, isBrain: false) : 0L;
    private static void Body_ManualUpdate_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Body_ManualUpdate, isRoot: false, isBrain: false, __state);

    private static void Body_DelayedMove_Prefix(MovementContext __instance, out long __state) =>
        __state = (__instance != null && RaidContext.IsAiPlayerFast(__instance._player))
            ? HierarchicalProfiler.Begin(ProfileSlot.Body_DelayedMove, isRoot: false, isBrain: false) : 0L;
    private static void Body_DelayedMove_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Body_DelayedMove, isRoot: false, isBrain: false, __state);

    private static void Body_ComplexUpdate_Prefix(Player __instance, out long __state) =>
        __state = RaidContext.IsAiPlayerFast(__instance)
            ? HierarchicalProfiler.Begin(ProfileSlot.Body_ComplexUpdate, isRoot: false, isBrain: false) : 0L;
    private static void Body_ComplexUpdate_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Body_ComplexUpdate, isRoot: false, isBrain: false, __state);

    private static void Body_VisualPass_Prefix(Player __instance, bool __runOriginal, out long __state) =>
        __state = (__runOriginal && RaidContext.IsAiPlayerFast(__instance))
            ? HierarchicalProfiler.Begin(ProfileSlot.Body_VisualPass, isRoot: false, isBrain: false) : 0L;
    private static void Body_VisualPass_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Body_VisualPass, isRoot: false, isBrain: false, __state);

    private static void Body_PropUpdate_Prefix(Player __instance, bool __runOriginal, out long __state) =>
        __state = (__runOriginal && RaidContext.IsAiPlayerFast(__instance))
            ? HierarchicalProfiler.Begin(ProfileSlot.Body_PropUpdate, isRoot: false, isBrain: false) : 0L;
    private static void Body_PropUpdate_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Body_PropUpdate, isRoot: false, isBrain: false, __state);

    private static void Body_IkFullBodyStage_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.Body_IkFullBodyStage, isRoot: false, isBrain: false);
    private static void Body_IkFullBodyStage_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Body_IkFullBodyStage, isRoot: false, isBrain: false, __state);

    private static void Body_FovBatch_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.Body_FovBatch, isRoot: false, isBrain: false);
    private static void Body_FovBatch_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Body_FovBatch, isRoot: false, isBrain: false, __state);

    private static void Body_FBBIK_Prefix(Player __instance, out long __state) =>
        __state = RaidContext.IsAiPlayerFast(__instance)
            ? HierarchicalProfiler.Begin(ProfileSlot.Body_FBBIKUpdate, isRoot: false, isBrain: false) : 0L;
    private static void Body_FBBIK_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Body_FBBIKUpdate, isRoot: false, isBrain: false, __state);

    private static void Body_BodyUpdate_Prefix(Player __instance, out long __state) =>
        __state = RaidContext.IsAiPlayerFast(__instance)
            ? HierarchicalProfiler.Begin(ProfileSlot.Body_BodyUpdate, isRoot: false, isBrain: false) : 0L;
    private static void Body_BodyUpdate_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Body_BodyUpdate, isRoot: false, isBrain: false, __state);

    private static void Body_Arms_Prefix(Player __instance, bool __runOriginal, out long __state) =>
        __state = (__runOriginal && RaidContext.IsAiPlayerFast(__instance))
            ? HierarchicalProfiler.Begin(ProfileSlot.Body_ArmsUpdate, isRoot: false, isBrain: false) : 0L;
    private static void Body_Arms_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Body_ArmsUpdate, isRoot: false, isBrain: false, __state);

    private static void Body_Health_Prefix(Player __instance, out long __state) =>
        __state = RaidContext.IsAiPlayerFast(__instance)
            ? HierarchicalProfiler.Begin(ProfileSlot.Body_HealthUpdate, isRoot: false, isBrain: false) : 0L;
    private static void Body_Health_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Body_HealthUpdate, isRoot: false, isBrain: false, __state);

    private static void Body_Trigger_Prefix(Player __instance, out long __state) =>
        __state = RaidContext.IsAiPlayerFast(__instance)
            ? HierarchicalProfiler.Begin(ProfileSlot.Body_TriggerSearcher, isRoot: false, isBrain: false) : 0L;
    private static void Body_Trigger_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Body_TriggerSearcher, isRoot: false, isBrain: false, __state);

    private static void Body_Audio_Prefix(Player __instance, out long __state) =>
        __state = RaidContext.IsAiPlayerFast(__instance)
            ? HierarchicalProfiler.Begin(ProfileSlot.Body_Audio, isRoot: false, isBrain: false) : 0L;
    private static void Body_Audio_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.Body_Audio, isRoot: false, isBrain: false, __state);

    // ==================== WORLD / 0-AI BASE FLOOR UNMASKING SUBSYSTEMS ====================

    private static void World_GameWorld_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.World_GameWorld, isRoot: false, isBrain: false);
    private static void World_GameWorld_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.World_GameWorld, isRoot: false, isBrain: false, __state);

    private static void World_GPUCulling_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.World_GPUCulling, isRoot: false, isBrain: false);
    private static void World_GPUCulling_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.World_GPUCulling, isRoot: false, isBrain: false, __state);

    private static void World_Lighting_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.World_Lighting, isRoot: false, isBrain: false);
    private static void World_Lighting_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.World_Lighting, isRoot: false, isBrain: false, __state);

    private static void World_SkyWeather_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.World_SkyWeather, isRoot: false, isBrain: false);
    private static void World_SkyWeather_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.World_SkyWeather, isRoot: false, isBrain: false, __state);

    private static void World_CameraOptic_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.World_CameraOptic, isRoot: false, isBrain: false);
    private static void World_CameraOptic_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.World_CameraOptic, isRoot: false, isBrain: false, __state);

    private static void World_PostFx_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.World_PostFx, isRoot: false, isBrain: false);
    private static void World_PostFx_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.World_PostFx, isRoot: false, isBrain: false, __state);

    private static void World_SpatialAudio_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.World_SpatialAudio, isRoot: false, isBrain: false);
    private static void World_SpatialAudio_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.World_SpatialAudio, isRoot: false, isBrain: false, __state);

    private static void World_BetterAudio_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.World_BetterAudio, isRoot: false, isBrain: false);
    private static void World_BetterAudio_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.World_BetterAudio, isRoot: false, isBrain: false, __state);

    private static void World_ObservedCulling_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.World_ObservedCulling, isRoot: false, isBrain: false);
    private static void World_ObservedCulling_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.World_ObservedCulling, isRoot: false, isBrain: false, __state);

    private static void World_PlayerSpirit_Prefix(out long __state) =>
        __state = HierarchicalProfiler.Begin(ProfileSlot.World_PlayerSpirit, isRoot: false, isBrain: false);
    private static void World_PlayerSpirit_Postfix(long __state) =>
        HierarchicalProfiler.End(ProfileSlot.World_PlayerSpirit, isRoot: false, isBrain: false, __state);
}
