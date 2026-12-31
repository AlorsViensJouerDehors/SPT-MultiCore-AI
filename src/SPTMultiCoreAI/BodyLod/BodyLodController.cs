using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AnimationSystem;
using EFT;
using EFT.HealthSystem;
using SPTMultiCoreAI.Core;
using SPTMultiCoreAI.MultiCore;
using SPTMultiCoreAI.Native;
using UnityEngine;

namespace SPTMultiCoreAI.BodyLod;

/// <summary>
/// M1b + M1c Body LOD runtime controller (v2.0 cleaned — zero M2/dead-branch legacy code).
/// Single-pass cached scan feeds RaidContext (eliminating duplicate per-frame IL2CPP traversal),
/// synchronizes M4-U1 parallel animator throttle table & V2 P1-05c non-T0 AI table to Rust,
/// and applies lossless, reversible main-thread LOD transitions.
/// NEVER disables _hitColliders or _armorPlateColliders.
/// </summary>
internal static class BodyLodController
{
    private const int Capacity = LodWorkerScheduler.MaxAiCapacity;
    private const int NativeAnimCapacity = 256; // Matches Rust unity_hooks::MAX_ANIM_ENTRIES (Body + Arms)
    private const Player.EAnimatorMask MaskT2T3 = Player.EAnimatorMask.Thirdperson;
    private const Player.EAnimatorMask MaskStripFbbik = Player.EAnimatorMask.FBBIK;

    private sealed class AiBodyState
    {
        public bool Occupied;
        public long PtrKey;
        public int StableSlot;
        public int LastSeenFrame;

        public Player Player;
        public LocalPlayer LocalPlayer;
        public BotOwner BotOwner;
        public BotMemory CachedBotMemory;
        public MovementContext CachedMC;
        public IHealthController CachedHealth;
        public BasePlayerCulling CachedCulling;
        public bool CachedIsStationary;
        public bool CachedIsDead;
        public Player.EAnimatorMask LastAppliedEnabledMask;
        public bool HasAppliedEnabledMask;
        public IAnimator BodyAnimator;
        public IAnimator ArmsAnimator;
        public UnityAnimatorWrapper BodyWrapper;
        public UnityAnimatorWrapper ArmsWrapper;
        public bool BodyIsUnityWrapper;
        public IntPtr NativeBodyAnimatorPtr;
        public IntPtr NativeArmsAnimatorPtr;
        public SimpleCharacterController CachedSimpleCc;
        public IntPtr SimpleCcPtr;
        public IntPtr PhysicalPtr;
        public bool IsCombatNow;

        // Captured vanilla originals for lossless restore
        public Player.EAnimatorMask OrigEnabledAnimators;
        public bool OrigTriggerEnabled;
        public bool HasCapturedOriginals;

        // Live LOD state
        public BodyLodTier Tier;
        public float Distance;
        public bool InMainFrustum;
        public bool InOpticFrustum;
        public bool IsOffscreenBoth;
        public float LastPromoteTime;
        public float ForceWakeUntil;

        // Per-frame flags driven by LodWorkerScheduler
        public bool RunAnimTickThisFrame;
        public bool RunArmsAnimTickThisFrame;
        public bool RunVisualPassThisFrame;
        public Vector3 LastPos;
        public int LastRayOccFrame;
        public byte RayOccludedStreak;
        public bool RayOccluded;

        // Applied control mirrors (avoid redundant native calls)
        public bool TriggerDisabledByUs;
        public bool AnimatorsDisabledByUs;
        public bool CullingForcedByUs;
        public BasePlayerCulling.EMode LastForcedCullingMode;
        public float PendingAnimDt;
        public float PendingArmsAnimDt;

        // v3.0 Brain-tier classification (one-shot cached, decoupled from BodyLodTier)
        public bool BrainRoleChecked;
        public bool IsBossOrGuard;
        public bool IsSainBot;
    }

    private static readonly AiBodyState[] _slots = new AiBodyState[Capacity];
    private static readonly Dictionary<long, int> _ptrToSlot = new(Capacity);
    private static readonly int[] _frameSlotOrder = new int[Capacity];
    private static readonly IntPtr[] _aiPtrScratch = new IntPtr[Capacity];
    private static readonly IntPtr[] _nonT0PlayerPtrs = new IntPtr[Capacity];
    private static readonly IntPtr[] _t3ArmsPlayerPtrs = new IntPtr[Capacity];
    private static readonly NativeT23EntityInput[] _t23Entities = new NativeT23EntityInput[Capacity];
    private static readonly NativeAnimThrottleInput[] _nativeAnimInputs = new NativeAnimThrottleInput[NativeAnimCapacity];
    private static readonly NativeVisualPropSkipInput[] _visualPropSkips = new NativeVisualPropSkipInput[Capacity];
    private static readonly Vector3[] _humanAnchorScratch = new Vector3[RaidContext.MaxHumanAnchors];
    private static readonly NativeHumanEntityInput[] _humanEntityScratch = new NativeHumanEntityInput[RaidContext.MaxHumanAnchors];
    private static readonly string[] _humanProfileScratch = new string[RaidContext.MaxHumanAnchors];
    private static readonly Vector3[] _headlessAiPosScratch = new Vector3[Capacity];
    private static readonly bool[] _headlessAiEligibleScratch = new bool[Capacity];

    private static int _frameCounter;
    private static bool _wasM1bActive;
    private static bool _wasHeadlessTablesPopulated;
    private static bool _nativeTablesPopulated;
    private static int _lastFrameCount;
    private static Vector3 _lastCamPos;
    private static float _lastShotHostilityDirtyRealtime = -10f;

    // Live telemetry for HUD / Reports
    internal static int CountT0 { get; private set; }
    internal static int CountT1 { get; private set; }
    internal static int CountT2 { get; private set; }
    internal static int CountT3 { get; private set; }
    internal static int CountRayOccluded { get; private set; }
    internal static int CountOpticWakes { get; private set; }
    internal static int CountHitWakes { get; private set; }
    internal static int CountAnimThrottled { get; private set; }
    internal static int CountArmsAnimThrottled { get; private set; }
    internal static int CountCullingForcedHidden { get; private set; }
    internal static int CountVisualPassSkippedThisFrame { get; private set; }
    internal static bool IsOpticActiveNow { get; private set; }

    static BodyLodController()
    {
        for (int i = 0; i < Capacity; i++)
        {
            _slots[i] = new AiBodyState { StableSlot = i };
        }
    }

    internal static void ResetAll(string reason, bool restoreLivePlayers)
    {
        if (restoreLivePlayers)
        {
            RestoreAllTrackedToVanilla(reason);
        }

        _ptrToSlot.Clear();
        for (int i = 0; i < Capacity; i++)
        {
            var s = _slots[i];
            s.Occupied = false;
            s.PtrKey = 0;
            s.Player = null;
            s.LocalPlayer = null;
            s.BotOwner = null;
            s.CachedBotMemory = null;
            s.CachedMC = null;
            s.CachedHealth = null;
            s.CachedCulling = null;
            s.CachedIsStationary = false;
            s.CachedIsDead = false;
            s.HasAppliedEnabledMask = false;
            s.BodyAnimator = null;
            s.ArmsAnimator = null;
            s.BodyWrapper = null;
            s.ArmsWrapper = null;
            s.BodyIsUnityWrapper = false;
            s.NativeBodyAnimatorPtr = IntPtr.Zero;
            s.NativeArmsAnimatorPtr = IntPtr.Zero;
            s.CachedSimpleCc = null;
            s.SimpleCcPtr = IntPtr.Zero;
            s.PhysicalPtr = IntPtr.Zero;
            s.IsCombatNow = false;
            s.HasCapturedOriginals = false;
            s.TriggerDisabledByUs = false;
            s.AnimatorsDisabledByUs = false;
            s.CullingForcedByUs = false;
            s.PendingAnimDt = 0f;
            s.PendingArmsAnimDt = 0f;
            s.BrainRoleChecked = false;
            s.IsBossOrGuard = false;
            s.IsSainBot = false;
            s.LastRayOccFrame = 0;
            s.RayOccludedStreak = 0;
            s.RayOccluded = false;
        }

        DualFrustumExtractor.Reset();
        NativeBridge.SyncAnimTable(null, 0);
        NativeBridge.SyncHumanPlayers(null, 0);
        NativeBridge.SyncNonT0Players(null, 0);
        NativeBridge.SyncT23Entities(null, 0);
        NativeBridge.SyncVisualPropSkips(null, 0);
        NativeBridge.SyncT3ArmsPlayers(null, 0);
        _wasM1bActive = false;
        _wasHeadlessTablesPopulated = false;
        _nativeTablesPopulated = false;
        _lastFrameCount = 0;
        _frameCounter = 0;
        CountT0 = CountT1 = CountT2 = CountT3 = 0;
        CountRayOccluded = 0;
        CountOpticWakes = CountHitWakes = 0;
        CountAnimThrottled = CountArmsAnimThrottled = CountCullingForcedHidden = 0;
        CountVisualPassSkippedThisFrame = 0;
        IsOpticActiveNow = false;
    }

    internal static void RestoreAllTrackedToVanilla(string reason)
    {
        NativeBridge.SyncAnimTable(null, 0);
        NativeBridge.SyncNonT0Players(null, 0);
        NativeBridge.SyncT23Entities(null, 0);
        NativeBridge.SyncVisualPropSkips(null, 0);
        NativeBridge.SyncT3ArmsPlayers(null, 0);
        _nativeTablesPopulated = false;
        int restored = 0;
        for (int i = 0; i < Capacity; i++)
        {
            var s = _slots[i];
            if (!s.Occupied || s.Player == null) continue;
            try
            {
                RestorePlayerToVanilla(s, flushAnimator: true);
                restored++;
            }
            catch
            {
                // Player may have been destroyed during scene unload
            }
        }

        CountT0 = CountT1 = CountT2 = CountT3 = 0;
        CountRayOccluded = 0;
        CountAnimThrottled = CountArmsAnimThrottled = 0;
        CountCullingForcedHidden = 0;
        if (restored > 0)
        {
            Plugin.LogSource.LogInfo($"[M1b BodyLod] Restored {restored} tracked AI to vanilla state ({reason}).");
        }
    }

    /// <summary>
    /// Phase 1 (early in RuntimeBehaviour.Update): Single-pass cached AI scan feeding both RaidContext and LOD worker.
    /// </summary>
    internal static void BeginFrameUpdate()
    {
        CountVisualPassSkippedThisFrame = 0;

        if (!RaidContext.IsInRaid)
        {
            return;
        }

        bool m1bActive = ModConfig.IsM1bActive;
        if (!m1bActive)
        {
            if (_wasM1bActive)
            {
                RestoreAllTrackedToVanilla("M1b disabled");
                _wasM1bActive = false;
            }
            _lastFrameCount = 0;
            return;
        }

        _wasM1bActive = true;
        _frameCounter++;

        var gw = RaidContext.GameWorld;
        var aliveList = gw?.AllAlivePlayersList;
        var mainPlayer = RaidContext.MainPlayer;
        if (aliveList == null || mainPlayer == null)
        {
            _lastFrameCount = 0;
            return;
        }

        float now = Time.realtimeSinceStartup;
        CameraSnapshot cam = DualFrustumExtractor.Capture(mainPlayer.Position, _frameCounter, now);
        _lastCamPos = new Vector3(cam.MainPosX, cam.MainPosY, cam.MainPosZ);
        IsOpticActiveNow = cam.OpticActive != 0;

        int listCount = aliveList.Count;
        int evalCount = 0;
        int combatAi = 0;
        int culledHiddenAi = 0;
        int remoteHumanCount = 0;
        IntPtr mainPtr = RaidContext.MainPlayerPtr;
        var inputs = LodWorkerScheduler.InputBuffer;

        for (int i = 0; i < listCount && evalCount < Capacity; i++)
        {
            var p = aliveList[i];
            if (p == null) continue;

            IntPtr ptr = p.Pointer;
            if (ptr == IntPtr.Zero || ptr == mainPtr || !IsUnityObjectAlive(ptr)) continue;
            try { if (p.Destroyed) continue; } catch { continue; }
            if (!p.IsAI)
            {
                // Exempt remote human teammates (Fika Coop Client) from Rust AI-only hooks
                bool isRemoteHuman = true;
                try { if (p.AIData?.BotOwner != null) isRemoteHuman = false; } catch { }
                if (isRemoteHuman && remoteHumanCount < RaidContext.MaxHumanAnchors)
                {
                    IntPtr ccPtr = IntPtr.Zero;
                    try { var cc = p.CharacterController?.TryCast<SimpleCharacterController>(); if (cc != null) ccPtr = cc.Pointer; } catch { }
                    _humanEntityScratch[remoteHumanCount++] = new NativeHumanEntityInput
                    {
                        PlayerPtr = ptr,
                        CcPtr = ccPtr
                    };
                }
                continue;
            }

            long ptrKey = ptr.ToInt64();
            AiBodyState st = GetOrCreateSlot(ptrKey, p);
            if (st == null) continue;

            st.LastSeenFrame = _frameCounter;
            if (!st.HasCapturedOriginals)
            {
                CaptureOriginals(st);
            }

            Vector3 pos = p.Position;
            st.LastPos = pos;

            bool isCombat = false;
            var bot = st.BotOwner;
            if (bot == null)
            {
                bot = p.AIData?.BotOwner;
                if (bot != null)
                {
                    st.BotOwner = bot;
                }
            }

            // One-shot discovery of AICoreAgent<BotLogicDecision>.MeasureStep once ANY bot finishes Brain.Agent init
            if (bot != null && !NativeBridge.SpecializedMeasureStepAttempted)
            {
                try
                {
                    var agent = bot.Brain?.Agent;
                    if (agent != null && agent.Pointer != IntPtr.Zero)
                    {
                        NativeBridge.TryRegisterSpecializedMeasureStep(agent.Pointer);
                    }
                }
                catch { }
            }

            if (bot != null)
            {
                if (!st.BrainRoleChecked)
                {
                    st.BrainRoleChecked = true;
                    try { st.IsBossOrGuard = MultiCoreBrainCoordinator.IsTrueMapBossOrGuardRole(bot.Role); } catch { }
                    st.IsSainBot = MultiCoreBrainCoordinator.DetectBotSainBrain(bot);
                }

                if (ModConfig.IsV3Active && ModConfig.V3MultiCoreBrainPool.Value)
                {
                    MultiCoreBrainCoordinator.TryUploadStaticCoversOnce(bot, _frameCounter);
                }

                var mem = st.CachedBotMemory ?? (st.CachedBotMemory = bot.Memory);
                if (mem != null && (mem.HaveEnemy || mem.IsUnderFire))
                {
                    isCombat = true;
                    combatAi++;
                }
            }
            st.IsCombatNow = isCombat;

            // Poll slow-changing flags every 4th frame; OnDead prefix wakes in 0 frames
            if (((_frameCounter + st.StableSlot) & 3) == 0)
            {
                try
                {
                    var mc = st.CachedMC ?? (st.CachedMC = p.MovementContext);
                    st.CachedIsStationary = mc != null && mc.IsStationaryWeaponInHands;
                }
                catch
                {
                    st.CachedIsStationary = false;
                }

                try
                {
                    var hc = st.CachedHealth ?? (st.CachedHealth = p.HealthController);
                    bool deadNow = hc != null && !hc.IsAlive;
                    if (deadNow && !st.CachedIsDead)
                    {
                        NativeBridge.ClearVisualPropSkip(ptr);
                        NativeBridge.ClearPlayerAnimAndArms(ptr, isDead: true);
                    }
                    st.CachedIsDead = deadNow;
                }
                catch
                {
                    st.CachedIsDead = false;
                }
            }

            bool nativeHidden = false;
            var bpc = st.CachedCulling ?? (st.CachedCulling = st.LocalPlayer?.botPlayerCulling);
            if (bpc != null)
            {
                bool visible = bpc.IsVisible;
                if (!visible)
                {
                    culledHiddenAi++;
                    if (!st.CullingForcedByUs)
                    {
                        nativeHidden = true;
                    }
                }
            }

            ref AiLodEvalInput inp = ref inputs[evalCount];
            inp.PtrKey = ptrKey;
            inp.StableSlot = st.StableSlot;
            inp.PosX = pos.x;
            inp.PosY = pos.y;
            inp.PosZ = pos.z;
            inp.IsCombat = isCombat ? (byte)1 : (byte)0;
            inp.IsStationary = st.CachedIsStationary ? (byte)1 : (byte)0;
            inp.IsDead = st.CachedIsDead ? (byte)1 : (byte)0;
            inp.NativeCullingHidden = nativeHidden ? (byte)1 : (byte)0;
            inp.RayOccluded = st.RayOccluded ? (byte)1 : (byte)0;
            inp.PrevTier = (byte)st.Tier;
            inp.LastPromoteTime = st.LastPromoteTime;
            inp.ForceWakeUntil = st.ForceWakeUntil;

            _frameSlotOrder[evalCount] = st.StableSlot;
            _aiPtrScratch[evalCount] = ptr;
            evalCount++;
        }

        // Feed RaidContext directly from this single cached pass (zero redundant IL2CPP traversal!)
        RaidContext.PublishLodSnapshot(evalCount, combatAi, culledHiddenAi, _aiPtrScratch, evalCount, null);
        if (NativeBridge.IsLoaded && NativeBridge.SupportsMultiHumanExemption)
        {
            NativeBridge.SyncHumanPlayers(_humanEntityScratch, remoteHumanCount);
        }

        _lastFrameCount = evalCount;

        int t3Stride = NativeBridge.IsV3KinematicActiveNow
            ? Math.Max(4, ModConfig.V3T3BodyAnimStride.Value)
            : Math.Max(2, ModConfig.M1bT3AnimatorStrideFrames.Value);
        int armsStride = Math.Max(2, ModConfig.M1bT3AnimatorStrideFrames.Value);

        var parms = new LodEvalParams
        {
            T0MaxDist = ModConfig.M1bT0MaxDistance.Value,
            T1MaxDist = ModConfig.M1bT1MaxDistance.Value,
            T3MinOffscreenDist = ModConfig.M1bT3MinOffscreenDistance.Value,
            T3MinOccludedDist = ModConfig.M1bT3MinOccludedDistance.Value,
            CombatT0MaxDist = ModConfig.M1bCombatT0MaxDistance.Value,
            Hysteresis = ModConfig.M1bHysteresisMeters.Value,
            DowngradeCooldownSec = ModConfig.M1bDowngradeCooldownSec.Value,
            T2AnimStride = Math.Max(1, ModConfig.M1bT2AnimatorStrideFrames.Value),
            T3AnimStride = t3Stride,
            ArmsAnimStride = armsStride,
            T3VisualPassStride = Math.Max(2, ModConfig.M1cT3VisualPassStrideFrames.Value),
            MainSphereRadius = 2.6f,
            OpticSphereRadius = 3.8f,
            SmartCombatCull = ModConfig.V25LodSmartCombatCull.Value ? (byte)1 : (byte)0
        };

        LodWorkerScheduler.BeginEvaluation(evalCount, in cam, in parms, ModConfig.M1bUseBackgroundWorker.Value);
    }

    /// <summary>
    /// Fika-Headless simulation-only single-pass AI &amp; human anchor updater:
    /// NEVER strips EnabledAnimators, NEVER throttles Animator, NEVER disables TriggerColliderSearcher,
    /// NEVER skips VisualPass/PropUpdate, and NEVER forces botPlayerCulling Hidden (so hitboxes &amp; skeletal sync
    /// stay 100% vanilla even at 200m+ sniping).
    /// Scans AllAlivePlayersList ONCE per frame (plus merges any ObservedPlayerView humans from RegisteredPlayers),
    /// syncs all alive humans into Rust's multi-human exemption table, discovers specialized
    /// AICoreAgent&lt;BotLogicDecision&gt;.MeasureStep, and feeds distance-based non-T0 / far non-combat T2/T3
    /// entity tables with hysteresis and 0-frame hit-wakeup protection.
    /// </summary>
    internal static void UpdateHeadlessAiTables()
    {
        if (!RaidContext.IsInRaid)
        {
            return;
        }

        if (!ModConfig.RuntimeActive.Value || ModConfig.M1Stage.Value == M1StagePreset.Off)
        {
            if (_wasHeadlessTablesPopulated && NativeBridge.IsLoaded)
            {
                NativeBridge.SyncAnimTable(null, 0);
                NativeBridge.SyncVisualPropSkips(null, 0);
                NativeBridge.SyncNonT0Players(null, 0);
                NativeBridge.SyncT23Entities(null, 0);
                _wasHeadlessTablesPopulated = false;
            }
            return;
        }

        _frameCounter++;

        var gw = RaidContext.GameWorld;
        var aliveList = gw?.AllAlivePlayersList;
        if (aliveList == null)
        {
            return;
        }

        float now = Time.realtimeSinceStartup;
        int listCount = aliveList.Count;
        int aiCount = 0;
        int combatAi = 0;
        int humanAnchorCount = 0;
        int humanEntityCount = 0;
        int humanProfileCount = 0;

        // Pass 1 (single IL2CPP traversal of AllAlivePlayersList): classify all humans and bots
        for (int i = 0; i < listCount; i++)
        {
            var p = aliveList[i];
            if (p == null) continue;

            IntPtr ptr = p.Pointer;
            if (ptr == IntPtr.Zero || !IsUnityObjectAlive(ptr)) continue;
            try { if (p.Destroyed) continue; } catch { continue; }

            if (!p.IsAI)
            {
                bool isHuman = true;
                try { if (p.AIData?.BotOwner != null) isHuman = false; } catch { }
                if (isHuman)
                {
                    if (humanEntityCount < RaidContext.MaxHumanAnchors)
                    {
                        IntPtr ccPtr = IntPtr.Zero;
                        try
                        {
                            var cc = p.CharacterController?.TryCast<SimpleCharacterController>();
                            if (cc != null) ccPtr = cc.Pointer;
                        }
                        catch { }

                        _humanEntityScratch[humanEntityCount++] = new NativeHumanEntityInput
                        {
                            PlayerPtr = ptr,
                            CcPtr = ccPtr
                        };
                    }

                    if (humanAnchorCount < RaidContext.MaxHumanAnchors)
                    {
                        _humanAnchorScratch[humanAnchorCount++] = p.Position;
                    }

                    if (humanProfileCount < RaidContext.MaxHumanAnchors)
                    {
                        string pid = null;
                        try { pid = p.ProfileId; } catch { }
                        if (!string.IsNullOrEmpty(pid))
                        {
                            _humanProfileScratch[humanProfileCount++] = pid;
                        }
                    }
                    continue;
                }
            }

            if (aiCount >= Capacity) continue;

            long ptrKey = ptr.ToInt64();
            AiBodyState st = GetOrCreateSlot(ptrKey, p);
            if (st == null) continue;

            st.LastSeenFrame = _frameCounter;

            var bot = st.BotOwner;
            if (bot == null)
            {
                bot = p.AIData?.BotOwner;
                if (bot != null) st.BotOwner = bot;
            }

            if (bot != null && !NativeBridge.SpecializedMeasureStepAttempted)
            {
                try
                {
                    var agent = bot.Brain?.Agent;
                    if (agent != null && agent.Pointer != IntPtr.Zero)
                    {
                        NativeBridge.TryRegisterSpecializedMeasureStep(agent.Pointer);
                    }
                }
                catch { }
            }

            bool isCombat = false;
            if (bot != null)
            {
                if (!st.BrainRoleChecked)
                {
                    st.BrainRoleChecked = true;
                    try { st.IsBossOrGuard = MultiCoreBrainCoordinator.IsTrueMapBossOrGuardRole(bot.Role); } catch { }
                    st.IsSainBot = MultiCoreBrainCoordinator.DetectBotSainBrain(bot);
                }

                if (ModConfig.IsV3Active && ModConfig.V3MultiCoreBrainPool.Value)
                {
                    MultiCoreBrainCoordinator.TryUploadStaticCoversOnce(bot, _frameCounter);
                }

                var mem = st.CachedBotMemory ?? (st.CachedBotMemory = bot.Memory);
                if (mem != null && (mem.HaveEnemy || mem.IsUnderFire))
                {
                    isCombat = true;
                    combatAi++;
                }
            }
            bool forceWaked = now < st.ForceWakeUntil;
            st.IsCombatNow = isCombat || forceWaked;

            if (((_frameCounter + st.StableSlot) & 3) == 0)
            {
                try
                {
                    var hc = st.CachedHealth ?? (st.CachedHealth = p.HealthController);
                    bool deadNow = hc != null && !hc.IsAlive;
                    if (deadNow && !st.CachedIsDead)
                    {
                        NativeBridge.ClearVisualPropSkip(ptr);
                        NativeBridge.ClearPlayerAnimAndArms(ptr, isDead: true);
                    }
                    st.CachedIsDead = deadNow;
                }
                catch
                {
                    st.CachedIsDead = false;
                }
            }

            bool eligibleForFar = !st.IsCombatNow && !st.CachedIsDead;
            _frameSlotOrder[aiCount] = st.StableSlot;
            _aiPtrScratch[aiCount] = ptr;
            _headlessAiEligibleScratch[aiCount] = eligibleForFar;
            if (eligibleForFar)
            {
                _headlessAiPosScratch[aiCount] = p.Position;
            }
            aiCount++;
        }

        // Supplement any alive remote human IPlayer (e.g. ObservedPlayerView) from RegisteredPlayers
        try
        {
            var reg = gw.RegisteredPlayers;
            if (reg != null)
            {
                int regCount = reg.Count;
                for (int i = 0; i < regCount && humanAnchorCount < RaidContext.MaxHumanAnchors; i++)
                {
                    var ip = reg[i];
                    if (ip == null || ip.IsAI) continue;
                    try
                    {
                        var hc = ip.HealthController;
                        if (hc != null && !hc.IsAlive) continue;
                    }
                    catch { }

                    string pid = null;
                    try { pid = ip.ProfileId; } catch { }
                    if (!string.IsNullOrEmpty(pid) && RaidContext.ContainsProfile(_humanProfileScratch, humanProfileCount, pid))
                    {
                        continue;
                    }

                    _humanAnchorScratch[humanAnchorCount++] = ip.Position;
                    if (!string.IsNullOrEmpty(pid) && humanProfileCount < RaidContext.MaxHumanAnchors)
                    {
                        _humanProfileScratch[humanProfileCount++] = pid;
                    }
                }
            }
        }
        catch { }

        // Pass 2 (pure managed math, zero IL2CPP crossings): distance-based non-T0 & T2/T3 classification with hysteresis
        bool feedFarTables = ModConfig.IsV2Active && ModConfig.HeadlessFeedFarAiTables.Value && humanAnchorCount > 0;
        float hyst = Math.Max(0f, ModConfig.M1bHysteresisMeters.Value);
        float t0ExitDist = ModConfig.M1bT0MaxDistance.Value;
        float t0EnterDist = t0ExitDist + hyst;
        float t2ExitDist = ModConfig.M1bT1MaxDistance.Value;
        float t2EnterDist = t2ExitDist + hyst;

        float t0ExitSq = t0ExitDist * t0ExitDist;
        float t0EnterSq = t0EnterDist * t0EnterDist;
        float t2ExitSq = t2ExitDist * t2ExitDist;
        float t2EnterSq = t2EnterDist * t2EnterDist;

        int c0 = 0, c1 = 0, c2 = 0;
        int nonT0Count = 0;
        int t23Count = 0;

        for (int i = 0; i < aiCount; i++)
        {
            var st = _slots[_frameSlotOrder[i]];
            if (!feedFarTables || !_headlessAiEligibleScratch[i])
            {
                st.Tier = BodyLodTier.T0_Full;
                c0++;
                continue;
            }

            Vector3 pos = _headlessAiPosScratch[i];
            float minDistSq = float.MaxValue;
            for (int h = 0; h < humanAnchorCount; h++)
            {
                Vector3 d = pos - _humanAnchorScratch[h];
                float dSq = d.x * d.x + d.y * d.y + d.z * d.z;
                if (dSq < minDistSq) minDistSq = dSq;
            }

            bool wantT23 = st.Tier >= BodyLodTier.T2_FarVisible ? (minDistSq > t2ExitSq) : (minDistSq > t2EnterSq);
            bool wantNonT0 = wantT23 || (st.Tier >= BodyLodTier.T1_MidOrOptic ? (minDistSq > t0ExitSq) : (minDistSq > t0EnterSq));

            if (wantT23)
            {
                st.Tier = BodyLodTier.T2_FarVisible;
                c2++;
                IntPtr ptr = _aiPtrScratch[i];
                if (nonT0Count < Capacity) _nonT0PlayerPtrs[nonT0Count++] = ptr;

                if (t23Count < Capacity)
                {
                    if (st.SimpleCcPtr == IntPtr.Zero)
                    {
                        try { var cc = st.Player?.CharacterController?.TryCast<SimpleCharacterController>(); if (cc != null) st.SimpleCcPtr = cc.Pointer; } catch { }
                    }
                    if (st.PhysicalPtr == IntPtr.Zero)
                    {
                        try { var phys = st.Player?.Physical; if (phys != null) st.PhysicalPtr = phys.Pointer; } catch { }
                    }
                    _t23Entities[t23Count++] = new NativeT23EntityInput
                    {
                        PlayerPtr = ptr,
                        CcPtr = st.SimpleCcPtr,
                        PhysicalPtr = st.PhysicalPtr
                    };
                }
            }
            else if (wantNonT0)
            {
                st.Tier = BodyLodTier.T1_MidOrOptic;
                c1++;
                if (nonT0Count < Capacity) _nonT0PlayerPtrs[nonT0Count++] = _aiPtrScratch[i];
            }
            else
            {
                st.Tier = BodyLodTier.T0_Full;
                c0++;
            }
        }

        CountT0 = c0;
        CountT1 = c1;
        CountT2 = c2;
        CountT3 = 0;

        RaidContext.PublishHeadlessSnapshot(
            aiCount,
            combatAi,
            _aiPtrScratch,
            aiCount,
            _humanAnchorScratch,
            humanAnchorCount,
            _humanEntityScratch,
            humanEntityCount);

        if (NativeBridge.IsLoaded)
        {
            NativeBridge.SyncHumanPlayers(_humanEntityScratch, humanEntityCount);
            NativeBridge.SyncAnimTable(null, 0);
            NativeBridge.SyncVisualPropSkips(null, 0);
            NativeBridge.SyncNonT0Players(_nonT0PlayerPtrs, nonT0Count);
            NativeBridge.SyncT23Entities(_t23Entities, t23Count);
            _wasHeadlessTablesPopulated = nonT0Count > 0 || t23Count > 0;
        }

        if ((_frameCounter & 63) == 0)
        {
            PruneStaleSlots();
        }
    }

    /// <summary>
    /// Phase 2 (end of RuntimeBehaviour.Update): Join LOD worker, apply transitions, and flush Rust double-buffered tables.
    /// </summary>
    internal static void EndFrameApply()
    {
        if (!ModConfig.IsM1bActive || _lastFrameCount <= 0)
        {
            if (_nativeTablesPopulated && NativeBridge.IsLoaded)
            {
                NativeBridge.SyncAnimTable(null, 0);
                NativeBridge.SyncNonT0Players(null, 0);
                NativeBridge.SyncT23Entities(null, 0);
                NativeBridge.SyncT3ArmsPlayers(null, 0);
                NativeBridge.SyncVisualPropSkips(null, 0);
                _nativeTablesPopulated = false;
            }
            if (_lastFrameCount <= 0)
            {
                CountT0 = CountT1 = CountT2 = CountT3 = 0;
                CountAnimThrottled = CountArmsAnimThrottled = CountCullingForcedHidden = 0;
            }
            return;
        }

        int count = LodWorkerScheduler.CompleteEvaluation();
        var outputs = LodWorkerScheduler.OutputBuffer;
        float dt = Time.deltaTime;
        float now = Time.realtimeSinceStartup;

        int c0 = 0, c1 = 0, c2 = 0, c3 = 0;
        int animThrottled = 0;
        int armsAnimThrottled = 0;
        int forcedHidden = 0;
        bool needPhysicsSyncForOpticWake = false;

        bool stripAnimators = ModConfig.M1bStripEnabledAnimators.Value;
        bool disableFarTrigger = ModConfig.M1bDisableFarTriggerSearcher.Value;
        T3AnimatorThrottleMode animMode = ModConfig.M1bT3AnimatorMode.Value;
        bool syncCulling = ModConfig.M1bSyncOfflineCulling.Value;
        bool u1NativeParallel = NativeBridge.IsU1AnimParallelActiveNow;
        bool nativeVisualProp = NativeBridge.IsNativeVisualPropActiveNow && ModConfig.IsM1cActive;
        bool throttleVis = ModConfig.M1cThrottleT3VisualPass.Value;
        bool throttleProp = ModConfig.M1cThrottleT3PropUpdate.Value;
        int nativeAnimCount = 0;
        int nonT0Count = 0;
        int t23Count = 0;
        int t3ArmsCount = 0;
        int visualPropSkipCount = 0;
        bool v3Active = ModConfig.IsV3Active;
        bool v3ArmsLate = NativeBridge.IsV3ArmsLateActiveNow;
        var mcInputs = MultiCoreBrainCoordinator.SharedBotInputBuffer;
        int mcBotCount = 0;
        int brainNear = 0, brainFar = 0, brainBoss = 0, brainSain = 0;

        for (int i = 0; i < count; i++)
        {
            ref readonly AiLodEvalOutput outp = ref outputs[i];
            var st = _slots[_frameSlotOrder[i]];
            if (!st.Occupied || st.PtrKey != outp.PtrKey || st.Player == null) continue;

            IntPtr playerPtr = st.Player.Pointer;
            bool playerDestroyed = !IsUnityObjectAlive(playerPtr);
            if (!playerDestroyed)
            {
                try { playerDestroyed = st.Player.Destroyed; } catch { playerDestroyed = true; }
            }
            if (playerDestroyed)
            {
                NativeBridge.ClearVisualPropSkip(new IntPtr(st.PtrKey));
                NativeBridge.ClearPlayerAnimAndArms(new IntPtr(st.PtrKey), isDead: true);
                UnregisterSlot(st);
                continue;
            }

            BodyLodTier prevTier = st.Tier;
            BodyLodTier tier = (BodyLodTier)outp.TargetTier;

            st.Tier = tier;
            st.Distance = outp.Distance;
            st.InMainFrustum = outp.InMainFrustum != 0;
            st.InOpticFrustum = outp.InOpticFrustum != 0;
            st.IsOffscreenBoth = outp.IsOffscreenBothFrustums != 0;
            st.RunAnimTickThisFrame = outp.RunAnimTick != 0;
            st.RunArmsAnimTickThisFrame = outp.RunArmsAnimTick != 0;
            st.RunVisualPassThisFrame = outp.RunVisualPass != 0;

            if (nativeVisualProp && !st.RunVisualPassThisFrame && visualPropSkipCount < Capacity)
            {
                byte skipFlags = 0;
                if (throttleVis && (tier == BodyLodTier.T3_OffscreenOrOccluded || tier == BodyLodTier.T2_FarVisible))
                {
                    skipFlags |= NativeBridge.SkipFlagVisual;
                }
                if (throttleProp && tier == BodyLodTier.T3_OffscreenOrOccluded)
                {
                    skipFlags |= NativeBridge.SkipFlagProp;
                }
                if (skipFlags != 0)
                {
                    _visualPropSkips[visualPropSkipCount++] = new NativeVisualPropSkipInput
                    {
                        PlayerPtr = new IntPtr(st.PtrKey),
                        SkipFlags = skipFlags
                    };
                }
            }

            if (outp.PromotedThisFrame != 0)
            {
                st.LastPromoteTime = now;
                if (st.InOpticFrustum && prevTier == BodyLodTier.T3_OffscreenOrOccluded)
                {
                    CountOpticWakes++;
                    needPhysicsSyncForOpticWake = true;
                }
            }

            switch (tier)
            {
                case BodyLodTier.T0_Full: c0++; break;
                case BodyLodTier.T1_MidOrOptic: c1++; break;
                case BodyLodTier.T2_FarVisible: c2++; break;
                default: c3++; break;
            }

            if (tier >= BodyLodTier.T1_MidOrOptic && nonT0Count < Capacity)
            {
                _nonT0PlayerPtrs[nonT0Count++] = new IntPtr(st.PtrKey);
            }

            if (tier >= BodyLodTier.T2_FarVisible && !st.IsCombatNow && !st.CachedIsDead && t23Count < Capacity)
            {
                if (st.CachedSimpleCc != null)
                {
                    IntPtr ccPtr = st.CachedSimpleCc.Pointer;
                    if (!IsUnityObjectAlive(ccPtr))
                    {
                        st.CachedSimpleCc = null;
                        st.SimpleCcPtr = IntPtr.Zero;
                    }
                    else
                    {
                        st.SimpleCcPtr = ccPtr;
                    }
                }
                if (st.SimpleCcPtr == IntPtr.Zero)
                {
                    try
                    {
                        var cc = st.Player.CharacterController?.TryCast<SimpleCharacterController>();
                        if (cc != null && IsUnityObjectAlive(cc.Pointer))
                        {
                            st.CachedSimpleCc = cc;
                            st.SimpleCcPtr = cc.Pointer;
                        }
                    }
                    catch { }
                }
                if (st.PhysicalPtr == IntPtr.Zero)
                {
                    try { var phys = st.Player.Physical; if (phys != null) st.PhysicalPtr = phys.Pointer; } catch { }
                }
                _t23Entities[t23Count++] = new NativeT23EntityInput
                {
                    PlayerPtr = new IntPtr(st.PtrKey),
                    CcPtr = st.SimpleCcPtr,
                    PhysicalPtr = st.PhysicalPtr
                };
            }

            if (v3ArmsLate &&
                tier == BodyLodTier.T3_OffscreenOrOccluded &&
                !st.IsCombatNow &&
                !st.CachedIsDead &&
                now >= st.ForceWakeUntil &&
                t3ArmsCount < Capacity)
            {
                _t3ArmsPlayerPtrs[t3ArmsCount++] = new IntPtr(st.PtrKey);
            }

            if (v3Active && mcBotCount < mcInputs.Length)
            {
                BotBrainTier bTier = MultiCoreBrainCoordinator.ClassifyBrainTier(
                    st.IsBossOrGuard,
                    st.IsSainBot,
                    st.IsCombatNow,
                    st.Distance,
                    tier);
                switch (bTier)
                {
                    case BotBrainTier.NearMain: brainNear++; break;
                    case BotBrainTier.FarMultiCore: brainFar++; break;
                    case BotBrainTier.ExemptBoss: brainBoss++; break;
                    default: brainSain++; break;
                }
                IntPtr liveBotPtr = IntPtr.Zero;
                if (st.BotOwner != null)
                {
                    IntPtr bp = st.BotOwner.Pointer;
                    if (IsUnityObjectAlive(bp))
                    {
                        liveBotPtr = bp;
                        MultiCoreBrainCoordinator.RecordBotBrainTier(st.BotOwner, st.PtrKey, bTier);
                    }
                    else
                    {
                        st.BotOwner = null;
                        st.CachedBotMemory = null;
                    }
                }
                mcInputs[mcBotCount++] = new NativeMcBotInput
                {
                    PlayerPtr = new IntPtr(st.PtrKey),
                    BotPtr = liveBotPtr,
                    BodyTier = (byte)tier,
                    BrainTier = (byte)bTier,
                    IsAlive = st.CachedIsDead ? (byte)0 : (byte)1,
                    IsCombat = st.IsCombatNow ? (byte)1 : (byte)0
                };
            }

            ApplyToPlayer(st, tier, dt, stripAnimators, disableFarTrigger, animMode, syncCulling, u1NativeParallel, ref animThrottled, ref armsAnimThrottled, ref forcedHidden, ref nativeAnimCount);
        }

        // Single zero-GC P/Invoke flush to Rust M4-U1 & V2 P1-05c double-buffered tables
        if (u1NativeParallel)
        {
            NativeBridge.SyncAnimTable(_nativeAnimInputs, nativeAnimCount);
        }
        else if (NativeBridge.IsLoaded)
        {
            NativeBridge.SyncAnimTable(null, 0);
        }

        if (NativeBridge.IsLoaded)
        {
            NativeBridge.SyncNonT0Players(_nonT0PlayerPtrs, nonT0Count);
            NativeBridge.SyncT23Entities(_t23Entities, t23Count);
            NativeBridge.SyncT3ArmsPlayers(v3ArmsLate ? _t3ArmsPlayerPtrs : null, v3ArmsLate ? t3ArmsCount : 0);
            if (nativeVisualProp)
            {
                NativeBridge.SyncVisualPropSkips(_visualPropSkips, visualPropSkipCount);
            }
            else
            {
                NativeBridge.SyncVisualPropSkips(null, 0);
            }
            _nativeTablesPopulated =
                (u1NativeParallel && nativeAnimCount > 0) ||
                nonT0Count > 0 ||
                t23Count > 0 ||
                (v3ArmsLate && t3ArmsCount > 0) ||
                (nativeVisualProp && visualPropSkipCount > 0);
        }

        if (v3Active)
        {
            var humanPtrs = MultiCoreBrainCoordinator.SharedHumanPtrBuffer;
            int humanCount = 0;
            if (RaidContext.MainPlayerPtr != IntPtr.Zero)
            {
                humanPtrs[humanCount++] = RaidContext.MainPlayerPtr;
            }
            Vector3 mainPos = RaidContext.MainPlayer != null ? RaidContext.MainPlayer.Position : Vector3.zero;
            MultiCoreBrainCoordinator.TickFrame(
                _frameCounter,
                Time.time,
                dt,
                mcBotCount,
                mcInputs,
                humanCount,
                humanPtrs,
                mainPos,
                brainNear,
                brainFar,
                brainBoss,
                brainSain);
        }

        if (needPhysicsSyncForOpticWake)
        {
            Physics.SyncTransforms();
        }

        CountT0 = c0;
        CountT1 = c1;
        CountT2 = c2;
        CountT3 = c3;
        CountAnimThrottled = animThrottled;
        CountArmsAnimThrottled = armsAnimThrottled;
        CountCullingForcedHidden = forcedHidden;

        if ((_frameCounter & 63) == 0)
        {
            PruneStaleSlots();
        }
    }

    private static void ApplyToPlayer(
        AiBodyState st,
        BodyLodTier tier,
        float dt,
        bool stripAnimators,
        bool disableFarTrigger,
        T3AnimatorThrottleMode animMode,
        bool syncCulling,
        bool u1NativeParallel,
        ref int animThrottled,
        ref int armsAnimThrottled,
        ref int forcedHidden,
        ref int nativeAnimCount)
    {
        var p = st.Player;
        if (p == null || st.CachedIsDead || !IsUnityObjectAlive(p.Pointer))
        {
            return;
        }

        // 1. EnabledAnimators bitmask (natively respected by EFT.Player.VisualPass & FBBIKUpdate)
        if (stripAnimators)
        {
            Player.EAnimatorMask desiredMask = tier switch
            {
                BodyLodTier.T0_Full => st.OrigEnabledAnimators,
                BodyLodTier.T1_MidOrOptic => st.OrigEnabledAnimators & ~MaskStripFbbik,
                _ => MaskT2T3
            };

            if (!st.HasAppliedEnabledMask || st.LastAppliedEnabledMask != desiredMask || ((_frameCounter + st.StableSlot) & 15) == 0)
            {
                if (p.EnabledAnimators != desiredMask)
                {
                    p.EnabledAnimators = desiredMask;
                }
                st.LastAppliedEnabledMask = desiredMask;
                st.HasAppliedEnabledMask = true;
            }
        }
        else if (st.HasAppliedEnabledMask && st.LastAppliedEnabledMask != st.OrigEnabledAnimators)
        {
            if (p.EnabledAnimators != st.OrigEnabledAnimators)
            {
                p.EnabledAnimators = st.OrigEnabledAnimators;
            }
            st.LastAppliedEnabledMask = st.OrigEnabledAnimators;
        }

        // 2. TriggerColliderSearcher (saves ~0.435ms/frame on far AI)
        bool shouldDisableTrigger = disableFarTrigger && tier != BodyLodTier.T0_Full;
        if (shouldDisableTrigger != st.TriggerDisabledByUs)
        {
            SetTriggerSearcher(st, !shouldDisableTrigger);
            st.TriggerDisabledByUs = shouldDisableTrigger;
        }

        // 3. Native C++ Animator Throttling (M4-U1 8-core parallel batch in M4/V2, or serial ManualThrottle fallback in M1c)
        // v3.1.2: NEVER trust a permanently cached native UnityEngine::Animator*! Always re-read live `m_CachedPtr`
        // (+0x10) on the Main Thread right before syncing to Rust; if an Animator was destroyed/swapped (weapon/hands
        // rebuild, despawn, culling), clear stale refs and re-acquire cleanly so Rust NEVER sees a dangling pointer.
        EnsureAnimatorRefs(st);
        bool liveBody = TryReadLiveNativeAnimatorPtr(st.BodyWrapper, out IntPtr liveBodyNativePtr);
        if (!liveBody && st.BodyAnimator != null)
        {
            st.BodyAnimator = null;
            st.BodyWrapper = null;
            st.BodyIsUnityWrapper = false;
            st.NativeBodyAnimatorPtr = IntPtr.Zero;
            EnsureAnimatorRefs(st);
            liveBody = TryReadLiveNativeAnimatorPtr(st.BodyWrapper, out liveBodyNativePtr);
        }
        st.NativeBodyAnimatorPtr = liveBodyNativePtr;

        bool liveArms = TryReadLiveNativeAnimatorPtr(st.ArmsWrapper, out IntPtr liveArmsNativePtr);
        if (!liveArms && st.ArmsAnimator != null)
        {
            st.ArmsAnimator = null;
            st.ArmsWrapper = null;
            st.NativeArmsAnimatorPtr = IntPtr.Zero;
            EnsureAnimatorRefs(st);
            liveArms = TryReadLiveNativeAnimatorPtr(st.ArmsWrapper, out liveArmsNativePtr);
        }
        st.NativeArmsAnimatorPtr = liveArmsNativePtr;

        bool allowT2ParallelBody =
            (ModConfig.V25M4U1ThrottleT2Parallel.Value || !ModConfig.M1bKeepT2NativeParallel.Value) &&
            ModConfig.M1bT2AnimatorStrideFrames.Value > 1;
        bool allowT2SerialBody =
            !ModConfig.M1bKeepT2NativeParallel.Value &&
            ModConfig.M1bT2AnimatorStrideFrames.Value > 1;

        bool wantBodyThrottle =
            !st.CachedIsDead &&
            animMode == T3AnimatorThrottleMode.ManualThrottle &&
            st.BodyIsUnityWrapper &&
            liveBody &&
            (tier == BodyLodTier.T3_OffscreenOrOccluded ||
             (tier == BodyLodTier.T2_FarVisible && (u1NativeParallel ? allowT2ParallelBody : allowT2SerialBody)));

        // v2.5.1 P3-02 + v2.6.1: T2/T3 ArmsAnimator runs at stride=4; T1 (30..80m visible) optionally runs
        // ArmsAnimator (invisible first-person viewmodel hands) at stride=2 while keeping third-person BodyAnimator 100% full-rate!
        bool wantArmsThrottle =
            !st.CachedIsDead &&
            u1NativeParallel &&
            liveArms &&
            liveArmsNativePtr != IntPtr.Zero &&
            liveArmsNativePtr != liveBodyNativePtr &&
            ((ModConfig.V25P302ThrottleT3ArmsAnim.Value &&
              (tier == BodyLodTier.T3_OffscreenOrOccluded || tier == BodyLodTier.T2_FarVisible)) ||
             (ModConfig.V26ThrottleT1ArmsAnim.Value && tier == BodyLodTier.T1_MidOrOptic));

        if (u1NativeParallel && (wantBodyThrottle || wantArmsThrottle))
        {
            if (st.AnimatorsDisabledByUs)
            {
                DisengageManualAnimatorThrottle(st, flushPose: false);
            }

            if (wantBodyThrottle && liveBodyNativePtr != IntPtr.Zero)
            {
                animThrottled++;
                st.PendingAnimDt += dt;

                bool runNow = st.RunAnimTickThisFrame;
                float speedScale = 1.0f;
                if (runNow)
                {
                    float stepDt = Math.Min(st.PendingAnimDt, 0.25f);
                    st.PendingAnimDt = 0f;
                    speedScale = Math.Clamp(stepDt / Math.Max(dt, 0.004f), 1.0f, 6.0f);
                }

                if (nativeAnimCount < NativeAnimCapacity)
                {
                    _nativeAnimInputs[nativeAnimCount++] = new NativeAnimThrottleInput
                    {
                        AnimatorPtr = liveBodyNativePtr,
                        PlayerPtr = new IntPtr(st.PtrKey),
                        SpeedScale = speedScale,
                        ShouldRun = runNow ? (byte)1 : (byte)0,
                        IsBody = tier == BodyLodTier.T3_OffscreenOrOccluded ? (byte)2 : (byte)1
                    };
                }
            }
            else
            {
                st.PendingAnimDt = 0f;
            }

            if (wantArmsThrottle)
            {
                st.PendingArmsAnimDt += dt;

                bool runArmsNow = st.RunArmsAnimTickThisFrame;
                float armsScale = 1.0f;
                if (runArmsNow)
                {
                    float stepDt = Math.Min(st.PendingArmsAnimDt, 0.25f);
                    st.PendingArmsAnimDt = 0f;
                    armsScale = Math.Clamp(stepDt / Math.Max(dt, 0.004f), 1.0f, 6.0f);
                }

                if (nativeAnimCount < NativeAnimCapacity)
                {
                    _nativeAnimInputs[nativeAnimCount++] = new NativeAnimThrottleInput
                    {
                        AnimatorPtr = liveArmsNativePtr,
                        PlayerPtr = new IntPtr(st.PtrKey),
                        SpeedScale = armsScale,
                        ShouldRun = runArmsNow ? (byte)1 : (byte)0,
                        IsBody = 0
                    };
                    armsAnimThrottled++;
                }
            }
            else
            {
                st.PendingArmsAnimDt = 0f;
            }
        }
        else if (!u1NativeParallel && wantBodyThrottle)
        {
            if (!st.AnimatorsDisabledByUs)
            {
                EngageManualAnimatorThrottle(st);
            }

            animThrottled++;
            st.PendingAnimDt += dt;
            st.PendingArmsAnimDt = 0f;

            if (st.RunAnimTickThisFrame && st.PendingAnimDt > 0.0001f)
            {
                float stepDt = Math.Min(st.PendingAnimDt, 0.25f);
                st.PendingAnimDt = 0f;
                StepThrottledAnimators(st, stepDt);
            }
        }
        else
        {
            st.PendingAnimDt = 0f;
            st.PendingArmsAnimDt = 0f;
            if (st.AnimatorsDisabledByUs)
            {
                DisengageManualAnimatorThrottle(st, flushPose: true);
            }
        }

        // 4. OfflinePlayerCulling Mode sync
        var bpc = st.CachedCulling ?? (st.CachedCulling = st.LocalPlayer?.botPlayerCulling);
        if (bpc != null)
        {
            if (syncCulling)
            {
                BasePlayerCulling.EMode targetMode;
                if (st.InOpticFrustum)
                {
                    targetMode = BasePlayerCulling.EMode.Visible;
                }
                else if (tier == BodyLodTier.T3_OffscreenOrOccluded && st.IsOffscreenBoth)
                {
                    targetMode = BasePlayerCulling.EMode.Hidden;
                    forcedHidden++;
                }
                else
                {
                    targetMode = BasePlayerCulling.EMode.Auto;
                }

                bool needRecheck = ((_frameCounter + st.StableSlot) & 15) == 0;
                if (!st.CullingForcedByUs && targetMode == BasePlayerCulling.EMode.Auto && !needRecheck)
                {
                    // Already Auto
                }
                else if (st.LastForcedCullingMode != targetMode || (needRecheck && bpc.Mode != targetMode))
                {
                    bpc.SetMode(targetMode);
                    st.LastForcedCullingMode = targetMode;
                    st.CullingForcedByUs = targetMode != BasePlayerCulling.EMode.Auto;
                }
            }
            else if (st.CullingForcedByUs)
            {
                bpc.SetMode(BasePlayerCulling.EMode.Auto);
                st.CullingForcedByUs = false;
                st.LastForcedCullingMode = BasePlayerCulling.EMode.Auto;
            }
        }
    }

    // ==================== M1c HOOK QUERIES & WAKEUP GUARDS ====================

    internal static bool ShouldSkipVisualPass(Player player)
    {
        if (!ModConfig.IsM1cActive || !ModConfig.M1cThrottleT3VisualPass.Value || player == null)
            return false;

        long key = player.Pointer.ToInt64();
        if (!_ptrToSlot.TryGetValue(key, out int slotIdx))
            return false;

        var st = _slots[slotIdx];
        if (!st.Occupied || st.RunVisualPassThisFrame)
            return false;

        if (st.Tier != BodyLodTier.T3_OffscreenOrOccluded && st.Tier != BodyLodTier.T2_FarVisible)
            return false;

        CountVisualPassSkippedThisFrame++;
        return true;
    }

    internal static bool ShouldSkipPropUpdate(Player player)
    {
        if (!ModConfig.IsM1cActive || !ModConfig.M1cThrottleT3PropUpdate.Value || player == null)
            return false;

        long key = player.Pointer.ToInt64();
        if (!_ptrToSlot.TryGetValue(key, out int slotIdx))
            return false;

        var st = _slots[slotIdx];
        return st.Occupied && st.Tier == BodyLodTier.T3_OffscreenOrOccluded && !st.RunVisualPassThisFrame;
    }

    /// <summary>
    /// Guard 2: Called in EFT.Player.ApplyShot Prefix. Promotes AI to T0 immediately & invalidates Rust hostility cache
    /// with 100ms full-auto burst coalescing (first shot in any firefight still refreshes hostility in 0 frames).
    /// </summary>
    internal static void OnApplyShotWakeup(Player player)
    {
        float now = Time.realtimeSinceStartup;
        if (now - _lastShotHostilityDirtyRealtime >= 0.10f)
        {
            _lastShotHostilityDirtyRealtime = now;
            NativeBridge.MarkHostilityDirty();
        }

        if (player == null || !RaidContext.IsInRaid) return;

        long key = player.Pointer.ToInt64();
        if (!_ptrToSlot.TryGetValue(key, out int slotIdx)) return;

        var st = _slots[slotIdx];
        if (!st.Occupied) return;

        if (Plugin.IsHeadlessModeActive)
        {
            // Keep shot bot at full-rate simulation for HitWakeDurationSec even before BotMemory flips IsUnderFire
            st.ForceWakeUntil = now + ModConfig.M1cHitWakeDurationSec.Value;
            st.LastPromoteTime = now;
            st.IsCombatNow = true;
            if (st.Tier != BodyLodTier.T0_Full)
            {
                st.Tier = BodyLodTier.T0_Full;
                CountHitWakes++;
            }
            return;
        }

        // v2.5 smart combat LOD: don't force-wake far completely offscreen AI fighting other bots!
        // Any shot taken by the player (inside frustum or close range) still wakes in 0 frames.
        if (ModConfig.V25LodSmartCombatCull.Value &&
            st.IsOffscreenBoth &&
            st.Distance > ModConfig.M1bT3MinOffscreenDistance.Value)
        {
            return;
        }

        st.ForceWakeUntil = now + ModConfig.M1cHitWakeDurationSec.Value;
        st.LastPromoteTime = now;

        bool wasThrottled = st.Tier != BodyLodTier.T0_Full || st.AnimatorsDisabledByUs || st.CullingForcedByUs;
        st.Tier = BodyLodTier.T0_Full;
        st.LastRayOccFrame = 0;
        st.RayOccludedStreak = 0;
        st.RayOccluded = false;
        st.RunAnimTickThisFrame = true;
        st.RunArmsAnimTickThisFrame = true;
        st.RunVisualPassThisFrame = true;
        st.PendingAnimDt = 0f;
        st.PendingArmsAnimDt = 0f;
        NativeBridge.ClearVisualPropSkip(player.Pointer);
        NativeBridge.ClearPlayerAnimAndArms(player.Pointer, isDead: false);

        if (wasThrottled)
        {
            CountHitWakes++;
            RestorePlayerToVanilla(st, flushAnimator: true);
        }
    }

    /// <summary>
    /// Guard 3: Called in EFT.LocalPlayer.OnDead Prefix. Fully restores AI before ragdoll & invalidates Rust hostility cache.
    /// </summary>
    internal static void OnPlayerDeadRestore(Player player)
    {
        NativeBridge.MarkHostilityDirty();

        if (player == null) return;
        IntPtr ptr = player.Pointer;
        if (ptr == IntPtr.Zero) return;
        if (!Plugin.IsHeadlessModeActive)
        {
            NativeBridge.ClearVisualPropSkip(ptr);
            NativeBridge.ClearPlayerAnimAndArms(ptr, isDead: true);
        }

        long key = ptr.ToInt64();
        if (!_ptrToSlot.TryGetValue(key, out int slotIdx)) return;

        var st = _slots[slotIdx];
        if (!st.Occupied) return;

        if (!Plugin.IsHeadlessModeActive)
        {
            try
            {
                RestorePlayerToVanilla(st, flushAnimator: true);
            }
            catch { }
        }

        UnregisterSlot(st);
    }

    /// <summary>
    /// Guard 4 (v3.1.2): Called in EFT.Player.OnDestroy &amp; EFT.Player.Dispose Prefixes.
    /// Zero Unity component mutations (safe during teardown/despawn/SAIN/Donuts/Fika recycling);
    /// immediately purges native Animator/Visual/Arms tables and unregisters the slot.
    /// </summary>
    internal static void OnPlayerDestroyed(Player player)
    {
        NativeBridge.MarkHostilityDirty();
        if (player == null) return;

        IntPtr ptr = player.Pointer;
        if (ptr == IntPtr.Zero) return;

        if (!Plugin.IsHeadlessModeActive)
        {
            NativeBridge.ClearVisualPropSkip(ptr);
            NativeBridge.ClearPlayerAnimAndArms(ptr, isDead: true);
        }

        long key = ptr.ToInt64();
        if (_ptrToSlot.TryGetValue(key, out int slotIdx))
        {
            var st = _slots[slotIdx];
            if (st.Occupied)
            {
                UnregisterSlot(st);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsUnityObjectAlive(IntPtr il2cppObjPtr)
    {
        if (il2cppObjPtr.ToInt64() < 0x10000) return false;
        return Marshal.ReadIntPtr(il2cppObjPtr, 0x10).ToInt64() >= 0x10000;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadLiveNativeAnimatorPtr(UnityAnimatorWrapper wrapper, out IntPtr nativePtr)
    {
        nativePtr = IntPtr.Zero;
        if (wrapper == null) return false;
        IntPtr wrapperPtr = wrapper.Pointer;
        if (wrapperPtr.ToInt64() < 0x10000) return false;
        IntPtr managedAnimPtr = Marshal.ReadIntPtr(wrapperPtr, 0x10);
        if (managedAnimPtr.ToInt64() < 0x10000) return false;
        IntPtr cachedPtr = Marshal.ReadIntPtr(managedAnimPtr, 0x10);
        if (cachedPtr.ToInt64() < 0x10000) return false;
        nativePtr = cachedPtr;
        return true;
    }

    // ==================== LOW-LEVEL STATE HELPERS ====================

    private static AiBodyState GetOrCreateSlot(long ptrKey, Player player)
    {
        if (_ptrToSlot.TryGetValue(ptrKey, out int existingIdx))
        {
            var existing = _slots[existingIdx];
            existing.Player = player;
            return existing;
        }

        for (int i = 0; i < Capacity; i++)
        {
            if (!_slots[i].Occupied)
            {
                var st = _slots[i];
                st.Occupied = true;
                st.PtrKey = ptrKey;
                st.Player = player;
                st.LocalPlayer = player.TryCast<LocalPlayer>();
                st.BotOwner = null;
                st.CachedBotMemory = null;
                st.CachedMC = null;
                st.CachedHealth = null;
                st.CachedCulling = null;
                st.CachedIsStationary = false;
                st.CachedIsDead = false;
                st.HasAppliedEnabledMask = false;
                st.BodyAnimator = null;
                st.ArmsAnimator = null;
                st.BodyWrapper = null;
                st.ArmsWrapper = null;
                st.BodyIsUnityWrapper = false;
                st.NativeBodyAnimatorPtr = IntPtr.Zero;
                st.NativeArmsAnimatorPtr = IntPtr.Zero;
                st.CachedSimpleCc = null;
                st.SimpleCcPtr = IntPtr.Zero;
                st.PhysicalPtr = IntPtr.Zero;
                st.IsCombatNow = false;
                st.HasCapturedOriginals = false;
                st.Tier = BodyLodTier.T0_Full;
                st.LastPromoteTime = Time.realtimeSinceStartup;
                st.ForceWakeUntil = 0f;
                st.RunAnimTickThisFrame = true;
                st.RunArmsAnimTickThisFrame = true;
                st.RunVisualPassThisFrame = true;
                st.TriggerDisabledByUs = false;
                st.AnimatorsDisabledByUs = false;
                st.CullingForcedByUs = false;
                st.LastForcedCullingMode = BasePlayerCulling.EMode.Auto;
                st.PendingAnimDt = 0f;
                st.PendingArmsAnimDt = 0f;
                st.BrainRoleChecked = false;
                st.IsBossOrGuard = false;
                st.IsSainBot = false;
                st.LastRayOccFrame = 0;
                st.RayOccludedStreak = 0;
                st.RayOccluded = false;
                _ptrToSlot[ptrKey] = i;
                return st;
            }
        }

        return null;
    }

    private static void UnregisterSlot(AiBodyState st)
    {
        if (st.PtrKey != 0) _ptrToSlot.Remove(st.PtrKey);
        st.Occupied = false;
        st.PtrKey = 0;
        st.Player = null;
        st.LocalPlayer = null;
        st.BotOwner = null;
        st.CachedBotMemory = null;
        st.CachedMC = null;
        st.CachedHealth = null;
        st.CachedCulling = null;
        st.CachedIsStationary = false;
        st.CachedIsDead = false;
        st.HasAppliedEnabledMask = false;
        st.BodyAnimator = null;
        st.ArmsAnimator = null;
        st.BodyWrapper = null;
        st.ArmsWrapper = null;
        st.BodyIsUnityWrapper = false;
        st.NativeBodyAnimatorPtr = IntPtr.Zero;
        st.NativeArmsAnimatorPtr = IntPtr.Zero;
        st.CachedSimpleCc = null;
        st.SimpleCcPtr = IntPtr.Zero;
        st.PhysicalPtr = IntPtr.Zero;
        st.IsCombatNow = false;
        st.HasCapturedOriginals = false;
        st.PendingAnimDt = 0f;
        st.PendingArmsAnimDt = 0f;
        st.BrainRoleChecked = false;
        st.IsBossOrGuard = false;
        st.IsSainBot = false;
        st.LastRayOccFrame = 0;
        st.RayOccludedStreak = 0;
        st.RayOccluded = false;
    }

    /// <summary>
    /// v3.2.1 8-Core Solid-Wall Occlusion LOD:
    /// Called inside `MultiCoreBrainCoordinator.TickFrame` right after `CompletePreviousAndBeginFrame()`
    /// and Priority-1 `DrainNativePendingRays()`, and right before `DispatchCurrentBatch()`.
    /// Uses opaque `TerrainLowPoly` (excluding glass/foliage/players) chest+head dual rays every 3 frames
    /// for in-frustum AI beyond `T0MaxDistance` so bots hidden behind concrete warehouses/hills on outdoor
    /// maps drop cleanly into T3 (without hiding their mesh), waking in 0 frames the instant either ray clears!
    /// </summary>
    internal static void EvaluateAndEnqueueRayOcclusion(int frameCounter)
    {
        if (!ModConfig.IsV3Active ||
            !ModConfig.V3AsyncBatchRaycast.Value ||
            !ModConfig.V32RayOcclusionLod.Value ||
            !AsyncBatchRaycastPool.IsReady)
        {
            if (CountRayOccluded != 0)
            {
                for (int i = 0; i < Capacity; i++)
                {
                    _slots[i].RayOccludedStreak = 0;
                    _slots[i].RayOccluded = false;
                }
                CountRayOccluded = 0;
            }
            return;
        }

        Vector3 camPos = _lastCamPos;
        float minDist = ModConfig.M1bT0MaxDistance.Value + 2f;
        int solidMask = AsyncBatchRaycastPool.SolidOcclusionMask;
        int occludedNow = 0;

        for (int i = 0; i < _lastFrameCount; i++)
        {
            var st = _slots[_frameSlotOrder[i]];
            if (!st.Occupied || st.CachedIsDead)
            {
                st.RayOccludedStreak = 0;
                st.RayOccluded = false;
                continue;
            }

            if (!st.InMainFrustum || st.InOpticFrustum || st.Distance <= minDist)
            {
                st.RayOccludedStreak = 0;
                st.RayOccluded = false;
                continue;
            }

            long keyChest = (st.PtrKey << 2) | 1L;
            long keyHead = (st.PtrKey << 2) | 2L;
            Vector3 chestPos = st.LastPos + new Vector3(0f, 0.95f, 0f);
            Vector3 headPos = st.LastPos + new Vector3(0f, 1.75f, 0f);

            bool hasChest = AsyncBatchRaycastPool.TryGetCachedHit(keyChest, frameCounter, maxAgeFrames: 10, out bool hitChest, out float distChest, out int frameChest);
            bool hasHead = AsyncBatchRaycastPool.TryGetCachedHit(keyHead, frameCounter, maxAgeFrames: 10, out bool hitHead, out float distHead, out int frameHead);

            if (hasChest && hasHead)
            {
                int latestSampleFrame = Math.Max(frameChest, frameHead);
                int oldestSampleFrame = Math.Min(frameChest, frameHead);
                float dChest = Vector3.Distance(camPos, chestPos);
                float dHead = Vector3.Distance(camPos, headPos);
                bool solidBlocked = hitChest && hitHead &&
                                    distChest > 0f && distChest < (dChest - 1.5f) &&
                                    distHead > 0f && distHead < (dHead - 1.5f);
                if (!solidBlocked)
                {
                    // 0-frame instant wake the moment either chest or head clears the solid wall!
                    st.LastRayOccFrame = latestSampleFrame;
                    st.RayOccludedStreak = 0;
                    st.RayOccluded = false;
                }
                else if (oldestSampleFrame > st.LastRayOccFrame)
                {
                    // Only advance streak when a brand-new dual-ray pair arrives (true 2-round debounce)
                    st.LastRayOccFrame = latestSampleFrame;
                    if (st.RayOccludedStreak < 4) st.RayOccludedStreak++;
                    if (st.RayOccludedStreak >= 2) st.RayOccluded = true;
                }
            }
            else
            {
                // Fail-open if ray results expired or pool cleared: never leave a visible bot stuck in T3
                st.RayOccludedStreak = 0;
                st.RayOccluded = false;
            }

            if (st.RayOccluded) occludedNow++;

            // Stagger across 3 frames (~4-8 bots/frame = 8-16 rays/frame on 8 background JobWorkers)
            if (((frameCounter + st.StableSlot) % 3) == 0)
            {
                AsyncBatchRaycastPool.EnqueueSegment(
                    keyChest,
                    in camPos,
                    in chestPos,
                    solidMask,
                    QueryTriggerInteraction.Ignore,
                    publishToNative: false);
                AsyncBatchRaycastPool.EnqueueSegment(
                    keyHead,
                    in camPos,
                    in headPos,
                    solidMask,
                    QueryTriggerInteraction.Ignore,
                    publishToNative: false);
            }
        }

        CountRayOccluded = occludedNow;
    }

    private static void CaptureOriginals(AiBodyState st)
    {
        try
        {
            st.OrigEnabledAnimators = st.Player.EnabledAnimators;
            var tcs = st.Player._triggerColliderSearcher;
            st.OrigTriggerEnabled = tcs == null || tcs.IsEnabled;
            EnsureAnimatorRefs(st);
            try
            {
                var cc = st.Player.CharacterController?.TryCast<SimpleCharacterController>();
                if (cc != null && IsUnityObjectAlive(cc.Pointer))
                {
                    st.CachedSimpleCc = cc;
                    st.SimpleCcPtr = cc.Pointer;
                }
            }
            catch { }
            try
            {
                var phys = st.Player.Physical;
                if (phys != null) st.PhysicalPtr = phys.Pointer;
            }
            catch { }
            st.HasCapturedOriginals = true;
        }
        catch
        {
            st.OrigEnabledAnimators = Player.EAnimatorMask.Thirdperson | Player.EAnimatorMask.Arms |
                                      Player.EAnimatorMask.Procedural | Player.EAnimatorMask.FBBIK |
                                      Player.EAnimatorMask.IK;
            st.OrigTriggerEnabled = true;
            st.HasCapturedOriginals = true;
        }
    }

    private static void EnsureAnimatorRefs(AiBodyState st)
    {
        if (st.BodyAnimator == null)
        {
            try
            {
                var ba = st.Player.BodyAnimatorCommon;
                if (ba != null)
                {
                    st.BodyAnimator = ba;
                    st.BodyWrapper = ba.TryCast<UnityAnimatorWrapper>();
                    st.BodyIsUnityWrapper = st.BodyWrapper != null;
                    if (st.BodyWrapper != null && TryReadLiveNativeAnimatorPtr(st.BodyWrapper, out IntPtr liveBody))
                    {
                        st.NativeBodyAnimatorPtr = liveBody;
                    }
                    else
                    {
                        st.NativeBodyAnimatorPtr = IntPtr.Zero;
                    }
                }
            }
            catch { }
        }

        if (st.ArmsAnimator == null)
        {
            try
            {
                var aa = st.Player.GetArmsAnimatorCommon();
                if (aa != null)
                {
                    st.ArmsAnimator = aa;
                    st.ArmsWrapper = aa.TryCast<UnityAnimatorWrapper>();
                    if (st.ArmsWrapper != null && TryReadLiveNativeAnimatorPtr(st.ArmsWrapper, out IntPtr liveArms))
                    {
                        st.NativeArmsAnimatorPtr = liveArms;
                    }
                    else
                    {
                        st.NativeArmsAnimatorPtr = IntPtr.Zero;
                    }
                }
            }
            catch { }
        }
    }

    private static void EngageManualAnimatorThrottle(AiBodyState st)
    {
        try
        {
            if (st.BodyWrapper != null)
            {
                if (!st.BodyWrapper.keepAnimatorControllerStateOnDisable)
                    st.BodyWrapper.keepAnimatorControllerStateOnDisable = true;
                st.BodyWrapper.enabled = false;
            }

            if (st.ArmsWrapper != null &&
                (st.BodyWrapper == null || st.ArmsWrapper.Pointer != st.BodyWrapper.Pointer))
            {
                if (!st.ArmsWrapper.keepAnimatorControllerStateOnDisable)
                    st.ArmsWrapper.keepAnimatorControllerStateOnDisable = true;
                st.ArmsWrapper.enabled = false;
            }

            st.AnimatorsDisabledByUs = true;
            st.PendingAnimDt = 0f;
        }
        catch { }
    }

    private static void StepThrottledAnimators(AiBodyState st, float stepDt)
    {
        try
        {
            st.BodyWrapper?.Update(stepDt);
            if (st.ArmsWrapper != null &&
                (st.BodyWrapper == null || st.ArmsWrapper.Pointer != st.BodyWrapper.Pointer))
            {
                st.ArmsWrapper.Update(stepDt);
            }
        }
        catch { }
    }

    private static void DisengageManualAnimatorThrottle(AiBodyState st, bool flushPose)
    {
        try
        {
            float flushDt = flushPose ? Math.Min(st.PendingAnimDt, 0.25f) : 0f;
            st.PendingAnimDt = 0f;

            if (st.BodyWrapper != null)
            {
                st.BodyWrapper.enabled = true;
                if (flushPose && flushDt > 0.0001f)
                {
                    st.BodyWrapper.Update(flushDt);
                }
            }

            if (st.ArmsWrapper != null &&
                (st.BodyWrapper == null || st.ArmsWrapper.Pointer != st.BodyWrapper.Pointer))
            {
                st.ArmsWrapper.enabled = true;
                if (flushPose && flushDt > 0.0001f)
                {
                    st.ArmsWrapper.Update(flushDt);
                }
            }

            st.AnimatorsDisabledByUs = false;
        }
        catch
        {
            st.AnimatorsDisabledByUs = false;
        }
    }

    private static void SetTriggerSearcher(AiBodyState st, bool enabled)
    {
        try
        {
            if (st.LocalPlayer != null)
            {
                st.LocalPlayer.ToggleTriggerColliderSearcher(enabled);
            }
            else if (st.Player._triggerColliderSearcher != null)
            {
                st.Player._triggerColliderSearcher.IsEnabled = enabled;
            }
        }
        catch { }
    }

    private static void RestorePlayerToVanilla(AiBodyState st, bool flushAnimator)
    {
        if (st.HasCapturedOriginals && st.Player != null)
        {
            if (st.Player.EnabledAnimators != st.OrigEnabledAnimators)
            {
                st.Player.EnabledAnimators = st.OrigEnabledAnimators;
            }
        }

        if (st.TriggerDisabledByUs)
        {
            SetTriggerSearcher(st, st.OrigTriggerEnabled);
            st.TriggerDisabledByUs = false;
        }

        if (st.AnimatorsDisabledByUs)
        {
            DisengageManualAnimatorThrottle(st, flushAnimator);
        }

        if (st.CullingForcedByUs)
        {
            var bpc = st.LocalPlayer?.botPlayerCulling;
            if (bpc != null)
            {
                bpc.SetMode(BasePlayerCulling.EMode.Auto);
            }
            st.CullingForcedByUs = false;
            st.LastForcedCullingMode = BasePlayerCulling.EMode.Auto;
        }
    }

    private static void PruneStaleSlots()
    {
        int cutoff = _frameCounter - 120;
        for (int i = 0; i < Capacity; i++)
        {
            var st = _slots[i];
            if (st.Occupied && st.LastSeenFrame < cutoff)
            {
                UnregisterSlot(st);
            }
        }
    }
}
