using SPTMultiCoreAI.Core;

namespace SPTMultiCoreAI.Diagnostics;

internal enum ProfileSlot
{
    // Top-Level Brain Root
    Brain_UpdateByUnity = 0,

    // Brain Children
    Brain_AITaskManager,
    Brain_LookSensor,
    Brain_VisionCast,
    Brain_ShootCast,
    Brain_UpdateManual,
    Brain_AICoreController,
    Brain_CoverSearch,
    Brain_PathFindFull,
    Brain_PathFindNav,
    Brain_Connections,
    Brain_CalcGoal,

    // Top-Level Body Roots (AI-only, except static LocalSceneIkBatch)
    Body_UpdateTick,
    Body_FixedUpdate,
    Body_FixedUpdateTick,
    Body_LateUpdate,
    Body_LocalSceneIkBatch,

    // Body Children (AI-only + static LateUpdate batch stages)
    Body_ManualUpdate,
    Body_DelayedMove,
    Body_ComplexUpdate,
    Body_VisualPass,
    Body_PropUpdate,
    Body_IkFullBodyStage,
    Body_FovBatch,
    Body_FBBIKUpdate,
    Body_BodyUpdate,
    Body_ArmsUpdate,
    Body_HealthUpdate,
    Body_TriggerSearcher,
    Body_Audio,

    // World / 0-AI Base Floor Unmasking Subsystems (Diagnostic Detailed only; NOT added to ManagedAiTotal)
    World_MainPlayer,
    World_GameWorld,
    World_GPUCulling,
    World_Lighting,
    World_SkyWeather,
    World_CameraOptic,
    World_PostFx,
    World_SpatialAudio,
    World_BetterAudio,
    World_ObservedCulling,
    World_PlayerSpirit,

    Count
}

internal enum SlotCategory
{
    BrainRoot,
    BrainChild,
    BodyRoot,
    BodyChild,
    WorldSubsystem
}

internal readonly struct ProfileSlotInfo
{
    public readonly ProfileSlot Slot;
    public readonly string DisplayName;
    public readonly SlotCategory Category;
    public readonly ProfilerHookTier MinTier;
    public readonly int IndentLevel;

    public ProfileSlotInfo(ProfileSlot slot, string displayName, SlotCategory category, ProfilerHookTier minTier, int indentLevel)
    {
        Slot = slot;
        DisplayName = displayName;
        Category = category;
        MinTier = minTier;
        IndentLevel = indentLevel;
    }

    public bool IsRoot => Category == SlotCategory.BrainRoot || Category == SlotCategory.BodyRoot;
    public bool IsBrain => Category == SlotCategory.BrainRoot || Category == SlotCategory.BrainChild;
}

internal static class ProfileSlotRegistry
{
    internal static readonly ProfileSlotInfo[] All =
    {
        // Brain
        new(ProfileSlot.Brain_UpdateByUnity, "BotsController.UpdateByUnity", SlotCategory.BrainRoot, ProfilerHookTier.Coarse, 0),
        new(ProfileSlot.Brain_AITaskManager, "AITaskManager.Update", SlotCategory.BrainChild, ProfilerHookTier.Detailed, 1),
        new(ProfileSlot.Brain_LookSensor, "LookSensor.UpdateLook", SlotCategory.BrainChild, ProfilerHookTier.Detailed, 2),
        new(ProfileSlot.Brain_VisionCast, "EnemyPartVision.DoCastAndCacheObstacles", SlotCategory.BrainChild, ProfilerHookTier.Detailed, 3),
        new(ProfileSlot.Brain_ShootCast, "EnemyPartVision.CheckCanShoot", SlotCategory.BrainChild, ProfilerHookTier.Detailed, 3),
        new(ProfileSlot.Brain_UpdateManual, "BotOwner.UpdateManual", SlotCategory.BrainChild, ProfilerHookTier.Detailed, 1),
        new(ProfileSlot.Brain_AICoreController, "AICoreController.Update", SlotCategory.BrainChild, ProfilerHookTier.Detailed, 1),
        new(ProfileSlot.Brain_CoverSearch, "CoverPointMaster.GetCoverPointMain", SlotCategory.BrainChild, ProfilerHookTier.Detailed, 2),
        new(ProfileSlot.Brain_PathFindFull, "BotPathFinderCorePoints.CalculatePathFull", SlotCategory.BrainChild, ProfilerHookTier.Detailed, 2),
        new(ProfileSlot.Brain_PathFindNav, "BotPathFinderCorePoints.FindPath", SlotCategory.BrainChild, ProfilerHookTier.Detailed, 3),
        new(ProfileSlot.Brain_Connections, "BotsConnections.ManualUpdate", SlotCategory.BrainChild, ProfilerHookTier.Detailed, 1),
        new(ProfileSlot.Brain_CalcGoal, "BotCalcGoal.CalcGoalForBot", SlotCategory.BrainChild, ProfilerHookTier.Detailed, 2),

        // Body Roots
        new(ProfileSlot.Body_UpdateTick, "Player(AI).UpdateTick", SlotCategory.BodyRoot, ProfilerHookTier.Coarse, 0),
        new(ProfileSlot.Body_FixedUpdate, "Player(AI).FixedUpdate", SlotCategory.BodyRoot, ProfilerHookTier.Coarse, 0),
        new(ProfileSlot.Body_FixedUpdateTick, "Player(AI).FixedUpdateTick", SlotCategory.BodyRoot, ProfilerHookTier.Coarse, 0),
        new(ProfileSlot.Body_LateUpdate, "Player(AI).LateUpdate", SlotCategory.BodyRoot, ProfilerHookTier.Coarse, 0),
        new(ProfileSlot.Body_LocalSceneIkBatch, "Player.LocalSceneIkBatch (static)", SlotCategory.BodyRoot, ProfilerHookTier.Coarse, 0),

        // Body Children
        new(ProfileSlot.Body_ManualUpdate, "LocalPlayer(AI).ManualUpdate", SlotCategory.BodyChild, ProfilerHookTier.Detailed, 1),
        new(ProfileSlot.Body_DelayedMove, "MovementContext(AI).DirectApplyMotion", SlotCategory.BodyChild, ProfilerHookTier.Detailed, 1),
        new(ProfileSlot.Body_ComplexUpdate, "Player(AI).ComplexUpdate", SlotCategory.BodyChild, ProfilerHookTier.Detailed, 1),
        new(ProfileSlot.Body_VisualPass, "Player(AI).VisualPass", SlotCategory.BodyChild, ProfilerHookTier.Detailed, 1),
        new(ProfileSlot.Body_PropUpdate, "Player(AI).PropUpdate", SlotCategory.BodyChild, ProfilerHookTier.Detailed, 1),
        new(ProfileSlot.Body_IkFullBodyStage, "IkBatchScheduler.ExecuteFullBodyStage", SlotCategory.BodyChild, ProfilerHookTier.Detailed, 1),
        new(ProfileSlot.Body_FovBatch, "Player.ExecuteLocalSceneFovBatch", SlotCategory.BodyChild, ProfilerHookTier.Detailed, 1),
        new(ProfileSlot.Body_FBBIKUpdate, "Player(AI).FBBIKUpdate", SlotCategory.BodyChild, ProfilerHookTier.Detailed, 2),
        new(ProfileSlot.Body_BodyUpdate, "Player(AI).BodyUpdate", SlotCategory.BodyChild, ProfilerHookTier.Detailed, 2),
        new(ProfileSlot.Body_ArmsUpdate, "Player(AI).ArmsUpdate+Late", SlotCategory.BodyChild, ProfilerHookTier.Detailed, 1),
        new(ProfileSlot.Body_HealthUpdate, "Player(AI).HealthControllerUpdate", SlotCategory.BodyChild, ProfilerHookTier.Detailed, 2),
        new(ProfileSlot.Body_TriggerSearcher, "Player(AI).UpdateTriggerColliderSearcher", SlotCategory.BodyChild, ProfilerHookTier.Detailed, 2),
        new(ProfileSlot.Body_Audio, "Player(AI).AudioUpdates", SlotCategory.BodyChild, ProfilerHookTier.Detailed, 1),

        // World / 0-AI Base Floor Unmasking Subsystems
        new(ProfileSlot.World_MainPlayer, "MainPlayer(!AI).Update+Late+Fixed", SlotCategory.WorldSubsystem, ProfilerHookTier.Detailed, 0),
        new(ProfileSlot.World_GameWorld, "GameWorld.Update", SlotCategory.WorldSubsystem, ProfilerHookTier.Detailed, 0),
        new(ProfileSlot.World_GPUCulling, "GPUCullingManager.LateUpdate", SlotCategory.WorldSubsystem, ProfilerHookTier.Detailed, 0),
        new(ProfileSlot.World_Lighting, "Lighting(Volumetric+Ambient+Area/Tube)", SlotCategory.WorldSubsystem, ProfilerHookTier.Detailed, 0),
        new(ProfileSlot.World_SkyWeather, "Sky+Weather(TOD_Sky+TODSimple+Weather)", SlotCategory.WorldSubsystem, ProfilerHookTier.Detailed, 0),
        new(ProfileSlot.World_CameraOptic, "Camera+Optic(PlayerCam+OpticUpd)", SlotCategory.WorldSubsystem, ProfilerHookTier.Detailed, 0),
        new(ProfileSlot.World_PostFx, "PrismEffects.OnRenderImage", SlotCategory.WorldSubsystem, ProfilerHookTier.Detailed, 0),
        new(ProfileSlot.World_SpatialAudio, "SpatialAudioSystem.Update+Late", SlotCategory.WorldSubsystem, ProfilerHookTier.Detailed, 0),
        new(ProfileSlot.World_BetterAudio, "BetterAudio.Update+Late", SlotCategory.WorldSubsystem, ProfilerHookTier.Detailed, 0),
        new(ProfileSlot.World_ObservedCulling, "ObservedCullingManager.Update", SlotCategory.WorldSubsystem, ProfilerHookTier.Detailed, 0),
        new(ProfileSlot.World_PlayerSpirit, "PlayerSpiritBase.Update", SlotCategory.WorldSubsystem, ProfilerHookTier.Detailed, 0),
    };
}
