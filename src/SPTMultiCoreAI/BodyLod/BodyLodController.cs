using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using AnimationSystem;
using EFT;
using EFT.HealthSystem;
using SPTMultiCoreAI.Core;
using SPTMultiCoreAI.Native;
using SPTMultiCoreAI.Surgical;
using UnityEngine;

namespace SPTMultiCoreAI.BodyLod;

/// <summary>
/// M1b + M1c Body LOD runtime controller.
/// Coordinates DualFrustumExtractor + LodWorkerScheduler (.NET 10 worker) and applies safe, reversible
/// main-thread controls to each tracked AI LocalPlayer:
///   - EnabledAnimators bitmask stripping (T1: -FBBIK; T2/T3: Thirdperson only)
///   - TriggerColliderSearcher disable on T1/T2/T3
///   - Native Unity Animator CullCompletely / ManualThrottle with keepAnimatorControllerStateOnDisable=true
///   - OfflinePlayerCulling Mode sync (Hidden when offscreen both frustums, Visible when in Optic, Auto otherwise)
///   - M1c VisualPass / PropUpdate T3 staggered throttling state & instant wakeup guards
/// NEVER disables _hitColliders or _armorPlateColliders.
/// </summary>
internal static class BodyLodController
{
    private const int Capacity = LodWorkerScheduler.MaxAiCapacity;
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
        public SimpleCharacterController SimpleCC;
        public bool CachedIsStationary;
        public bool CachedIsDead;
        public Player.EAnimatorMask LastAppliedEnabledMask;
        public bool HasAppliedEnabledMask;
        public long BotPtrKey;
        public long AgentPtrKey;
        public IAnimator BodyAnimator;
        public IAnimator ArmsAnimator;
        public UnityAnimatorWrapper BodyWrapper;
        public UnityAnimatorWrapper ArmsWrapper;
        public bool BodyIsUnityWrapper;
        public bool ArmsIsUnityWrapper;
        public IntPtr NativeBodyAnimatorPtr;
        public float OrigBodySpeed;
        public bool PulsedBodyThisFrame;

        // Captured vanilla originals for lossless restore
        public Player.EAnimatorMask OrigEnabledAnimators;
        public bool OrigTriggerEnabled;
        public float OrigFixedDeltaDistance;
        public bool OrigResolveDepenetrationBug;
        public bool HasCapturedCcOriginals;
        public bool HasCapturedOriginals;

        // Live LOD state
        public BodyLodTier Tier;
        public Vector3 LastPos;
        public float Distance;
        public bool InMainFrustum;
        public bool InOpticFrustum;
        public bool IsOffscreenBoth;
        public float LastPromoteTime;
        public float ForceWakeUntil;
        public float ForceHearWakeUntil;

        // Per-frame flags driven by LodWorkerScheduler
        public bool RunAnimTickThisFrame;
        public bool RunVisualPassThisFrame;
        public bool EligibleForM2Sim;
        public bool RunSimTickThisFrame;

        // Applied control mirrors (avoid redundant native calls)
        public bool TriggerDisabledByUs;
        public bool AnimatorsDisabledByUs;
        public bool CullingForcedByUs;
        public bool CcStepScaledByUs;
        public int LastAppliedCcStride;
        public BasePlayerCulling.EMode LastForcedCullingMode;
        public float PendingAnimDt;
        public float PendingMoveDt;
        public float PendingArmsDt;
    }

    private static bool _loggedSampleCcDefaults;

    private static readonly AiBodyState[] _slots = new AiBodyState[Capacity];
    private static readonly Dictionary<long, int> _ptrToSlot = new(Capacity);
    private static readonly Dictionary<long, int> _botPtrToSlot = new(Capacity);
    private static readonly Dictionary<long, int> _agentPtrToSlot = new(Capacity);
    private static readonly int[] _frameSlotOrder = new int[Capacity];
    private static readonly NativeAnimThrottleInput[] _nativeAnimInputs = new NativeAnimThrottleInput[Capacity];

    private static int _frameCounter;
    private static bool _wasM1bActive;
    private static int _lastFrameCount;

    // Live telemetry for HUD / Reports
    internal static int CountT0 { get; private set; }
    internal static int CountT1 { get; private set; }
    internal static int CountT2 { get; private set; }
    internal static int CountT3 { get; private set; }
    internal static int CountOpticWakes { get; private set; }
    internal static int CountHitWakes { get; private set; }
    internal static int CountHearWakes { get; private set; }
    internal static int CountAnimThrottled { get; private set; }
    internal static int CountM2SimThrottled { get; private set; }
    internal static int CountCullingForcedHidden { get; private set; }
    internal static int CountVisualPassSkippedThisFrame { get; private set; }
    internal static int CountBotManualSkippedThisFrame { get; private set; }
    internal static int CountAgentSkippedThisFrame { get; private set; }
    internal static int CountManualUpdateSkippedThisFrame { get; private set; }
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
        _botPtrToSlot.Clear();
        _agentPtrToSlot.Clear();
        for (int i = 0; i < Capacity; i++)
        {
            var s = _slots[i];
            s.Occupied = false;
            s.PtrKey = 0;
            s.BotPtrKey = 0;
            s.AgentPtrKey = 0;
            s.Player = null;
            s.LocalPlayer = null;
            s.BotOwner = null;
            s.CachedBotMemory = null;
            s.CachedMC = null;
            s.CachedHealth = null;
            s.CachedCulling = null;
            s.SimpleCC = null;
            s.CachedIsStationary = false;
            s.CachedIsDead = false;
            s.HasAppliedEnabledMask = false;
            s.BodyAnimator = null;
            s.ArmsAnimator = null;
            s.BodyWrapper = null;
            s.ArmsWrapper = null;
            s.NativeBodyAnimatorPtr = IntPtr.Zero;
            s.OrigBodySpeed = 1f;
            s.PulsedBodyThisFrame = false;
            s.HasCapturedOriginals = false;
            s.HasCapturedCcOriginals = false;
            s.TriggerDisabledByUs = false;
            s.AnimatorsDisabledByUs = false;
            s.CullingForcedByUs = false;
            s.CcStepScaledByUs = false;
            s.EligibleForM2Sim = false;
            s.RunSimTickThisFrame = true;
            s.ForceHearWakeUntil = 0f;
            s.PendingAnimDt = 0f;
            s.PendingMoveDt = 0f;
            s.PendingArmsDt = 0f;
        }

        DualFrustumExtractor.Reset();
        NativeBridge.SyncAnimTable(null, 0);
        _wasM1bActive = false;
        _loggedSampleCcDefaults = false;
        _frameCounter = 0;
        CountT0 = CountT1 = CountT2 = CountT3 = 0;
        CountOpticWakes = CountHitWakes = CountHearWakes = 0;
        CountAnimThrottled = CountM2SimThrottled = CountCullingForcedHidden = 0;
        CountVisualPassSkippedThisFrame = 0;
        CountBotManualSkippedThisFrame = 0;
        CountAgentSkippedThisFrame = 0;
        CountManualUpdateSkippedThisFrame = 0;
        IsOpticActiveNow = false;
    }

    internal static void RestoreAllTrackedToVanilla(string reason)
    {
        NativeBridge.SyncAnimTable(null, 0);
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
        CountAnimThrottled = 0;
        CountM2SimThrottled = 0;
        CountCullingForcedHidden = 0;
        if (restored > 0)
        {
            Plugin.LogSource.LogInfo($"[M1b BodyLod] Restored {restored} tracked AI to vanilla state ({reason}).");
        }
    }

    /// <summary>
    /// Phase 1 (early in RuntimeBehaviour.Update): Snapshot AI transforms/states and kick .NET 10 ThreadPool LOD job.
    /// </summary>
    internal static void BeginFrameUpdate()
    {
        CountVisualPassSkippedThisFrame = 0;
        CountBotManualSkippedThisFrame = 0;
        CountAgentSkippedThisFrame = 0;
        CountManualUpdateSkippedThisFrame = 0;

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
        IsOpticActiveNow = cam.OpticActive != 0;

        int listCount = aliveList.Count;
        int evalCount = 0;
        IntPtr mainPtr = RaidContext.MainPlayerPtr;
        var inputs = LodWorkerScheduler.InputBuffer;

        for (int i = 0; i < listCount && evalCount < Capacity; i++)
        {
            var p = aliveList[i];
            if (p == null) continue;

            IntPtr ptr = p.Pointer;
            if (ptr == IntPtr.Zero || ptr == mainPtr) continue;
            if (!p.IsAI) continue;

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

            // Cache BotOwner/BotMemory/MC/Health/Culling handles once per slot to cut ~250 IL2CPP crossings/frame!
            bool isCombat = false;
            var bot = st.BotOwner;
            if (bot == null)
            {
                bot = p.AIData?.BotOwner;
                if (bot != null)
                {
                    EnsureBotAndAgentRegistration(st, bot);
                }
            }
            if (bot != null)
            {
                var mem = st.CachedBotMemory;
                if (mem == null)
                {
                    mem = bot.Memory;
                    st.CachedBotMemory = mem;
                }
                if (mem != null && (mem.HaveEnemy || mem.IsUnderFire))
                {
                    isCombat = true;
                }
            }

            // Slow-changing flags (stationary weapon / dead) polled every 4th frame; OnDead prefix wakes in 0 frames!
            if (((_frameCounter + st.StableSlot) & 3) == 0)
            {
                var mc = st.CachedMC ?? (st.CachedMC = p.MovementContext);
                st.CachedIsStationary = mc != null && mc.IsStationaryWeaponInHands;

                var hc = st.CachedHealth ?? (st.CachedHealth = p.HealthController);
                st.CachedIsDead = hc != null && !hc.IsAlive;
            }
            bool isStationary = st.CachedIsStationary;
            bool isDead = st.CachedIsDead;

            // Only trust native EFT occlusion culler's !IsVisible when it is actually in Auto mode
            // (not when WE forced Hidden in a previous frame!)
            bool nativeHidden = false;
            var bpc = st.CachedCulling ?? (st.CachedCulling = st.LocalPlayer?.botPlayerCulling);
            if (bpc != null && !st.CullingForcedByUs && !bpc.IsVisible)
            {
                nativeHidden = true;
            }

            ref AiLodEvalInput inp = ref inputs[evalCount];
            inp.PtrKey = ptrKey;
            inp.StableSlot = st.StableSlot;
            inp.PosX = pos.x;
            inp.PosY = pos.y;
            inp.PosZ = pos.z;
            inp.IsCombat = isCombat ? (byte)1 : (byte)0;
            inp.IsStationary = isStationary ? (byte)1 : (byte)0;
            inp.IsDead = isDead ? (byte)1 : (byte)0;
            inp.NativeCullingHidden = nativeHidden ? (byte)1 : (byte)0;
            inp.PrevTier = (byte)st.Tier;
            inp.LastPromoteTime = st.LastPromoteTime;
            inp.ForceWakeUntil = st.ForceWakeUntil;
            inp.ForceHearWakeUntil = st.ForceHearWakeUntil;

            _frameSlotOrder[evalCount] = st.StableSlot;
            evalCount++;
        }

        _lastFrameCount = evalCount;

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
            T3AnimStride = Math.Max(2, ModConfig.M1bT3AnimatorStrideFrames.Value),
            T3VisualPassStride = Math.Max(2, ModConfig.M1cT3VisualPassStrideFrames.Value),
            M2SimStride = Math.Max(2, ModConfig.M2SimStrideFrames.Value),
            M2MinThrottleDist = ModConfig.M2MinThrottleDistance.Value,
            MainSphereRadius = 2.6f,
            OpticSphereRadius = 3.8f
        };

        LodWorkerScheduler.BeginEvaluation(evalCount, in cam, in parms, ModConfig.M1bUseBackgroundWorker.Value);
    }

    /// <summary>
    /// Phase 2 (end of RuntimeBehaviour.Update): Join .NET 10 worker and apply lightweight main-thread state updates.
    /// </summary>
    internal static void EndFrameApply()
    {
        if (!ModConfig.IsM1bActive || _lastFrameCount <= 0)
        {
            return;
        }

        int count = LodWorkerScheduler.CompleteEvaluation();
        var outputs = LodWorkerScheduler.OutputBuffer;
        float dt = Time.deltaTime;
        float now = Time.realtimeSinceStartup;

        int c0 = 0, c1 = 0, c2 = 0, c3 = 0;
        int animThrottled = 0;
        int simThrottled = 0;
        int forcedHidden = 0;
        bool needPhysicsSyncForOpticWake = false;

        bool stripAnimators = ModConfig.M1bStripEnabledAnimators.Value;
        bool disableFarTrigger = ModConfig.M1bDisableFarTriggerSearcher.Value;
        T3AnimatorThrottleMode animMode = ModConfig.M1bT3AnimatorMode.Value;
        bool syncCulling = ModConfig.M1bSyncOfflineCulling.Value;
        bool m2aActive = ModConfig.IsM2aBrainActive;
        bool u1NativeParallel = NativeBridge.IsU1AnimParallelActiveNow;
        int nativeAnimCount = 0;

        for (int i = 0; i < count; i++)
        {
            ref readonly AiLodEvalOutput outp = ref outputs[i];
            var st = _slots[_frameSlotOrder[i]];
            if (!st.Occupied || st.PtrKey != outp.PtrKey || st.Player == null) continue;

            BodyLodTier prevTier = st.Tier;
            BodyLodTier tier = (BodyLodTier)outp.TargetTier;

            st.Tier = tier;
            st.Distance = outp.Distance;
            st.InMainFrustum = outp.InMainFrustum != 0;
            st.InOpticFrustum = outp.InOpticFrustum != 0;
            st.IsOffscreenBoth = outp.IsOffscreenBothFrustums != 0;
            st.RunAnimTickThisFrame = outp.RunAnimTick != 0;
            st.RunVisualPassThisFrame = outp.RunVisualPass != 0;
            st.EligibleForM2Sim = m2aActive && outp.EligibleForM2SimThrottle != 0;
            st.RunSimTickThisFrame = !st.EligibleForM2Sim || outp.RunSimTick != 0;
            if (st.EligibleForM2Sim) simThrottled++;

            if (outp.PromotedThisFrame != 0)
            {
                st.LastPromoteTime = now;
                st.RunSimTickThisFrame = true;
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

            ApplyToPlayer(st, tier, dt, stripAnimators, disableFarTrigger, animMode, syncCulling, u1NativeParallel, ref animThrottled, ref forcedHidden, ref nativeAnimCount);
        }

        // Single zero-GC P/Invoke flush to Rust M4-U1 double-buffered throttle table
        if (u1NativeParallel)
        {
            NativeBridge.SyncAnimTable(_nativeAnimInputs, nativeAnimCount);
        }
        else if (NativeBridge.IsLoaded)
        {
            NativeBridge.SyncAnimTable(null, 0);
        }

        if (needPhysicsSyncForOpticWake)
        {
            // Ensure flushed hitboxes on newly optic-woken T3 targets are immediately synchronized with PhysX
            Physics.SyncTransforms();
        }

        CountT0 = c0;
        CountT1 = c1;
        CountT2 = c2;
        CountT3 = c3;
        CountAnimThrottled = animThrottled;
        CountM2SimThrottled = simThrottled;
        CountCullingForcedHidden = forcedHidden;

        // Periodically evict stale slots (dead / despawned AI)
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
        ref int forcedHidden,
        ref int nativeAnimCount)
    {
        var p = st.Player;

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

        // 3. Native C++ Animator Throttling (targets 10.63ms Black-Box)
        // CRITICAL (proven by live M1b test): NEVER flip Animator.cullingMode back and forth against
        // VisualPass (which writes CullUpdateTransforms every frame), because Unity C++ Animator::OnCullingModeChanged()
        // costs ~90us/call! In ManualThrottle mode, disabling Animator.enabled stops C++ evaluation completely
        // with ZERO cullingMode changes and ZERO OnCullingModeChanged thrashing.
        EnsureAnimatorRefs(st);
        bool m3aActive = ModConfig.IsM3aActive;
        bool allowT2Throttle = !(m3aActive && ModConfig.M3aKeepT2NativeParallel.Value) &&
                               ModConfig.M1bT2AnimatorStrideFrames.Value > 1;
        bool useBatchPulse = m3aActive && ModConfig.M3aUseNativeBatchPulse.Value;
        bool skipT3Arms = m3aActive && ModConfig.M3aSkipT3ArmsAnimator.Value;

        bool wantThrottle =
            (animMode == T3AnimatorThrottleMode.ManualThrottle || animMode == T3AnimatorThrottleMode.NativeBatchPulse) &&
            st.BodyIsUnityWrapper &&
            (tier == BodyLodTier.T3_OffscreenOrOccluded ||
             (tier == BodyLodTier.T2_FarVisible && allowT2Throttle));

        if (u1NativeParallel && wantThrottle && st.NativeBodyAnimatorPtr != IntPtr.Zero)
        {
            // M4-U1: Keep BOTH BodyAnimator & ArmsAnimator permanently enabled (ZERO AddToManager rebinds,
            // ZERO serial StepThrottledAnimators, ZERO UtilityOperationEvent errors!).
            // Rust UP!0x8EFD20 + UP!0x10CEAD0 filter skipped T3 BodyAnimators out of Unity's native batch and
            // execute due T3 BodyAnimators IN PARALLEL on all 8 Job Workers inside DirectorUpdateAnimation!
            if (st.AnimatorsDisabledByUs)
            {
                DisengageManualAnimatorThrottle(st, flushPose: false);
            }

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

            if (nativeAnimCount < Capacity)
            {
                _nativeAnimInputs[nativeAnimCount++] = new NativeAnimThrottleInput
                {
                    AnimatorPtr = st.NativeBodyAnimatorPtr,
                    SpeedScale = speedScale,
                    ShouldRun = runNow ? (byte)1 : (byte)0
                };
            }
        }
        else if (wantThrottle)
        {
            if (!st.AnimatorsDisabledByUs)
            {
                EngageManualAnimatorThrottle(st);
            }

            animThrottled++;
            st.PendingAnimDt += dt;

            bool pulseMode = useBatchPulse || animMode == T3AnimatorThrottleMode.NativeBatchPulse;
            if (pulseMode)
            {
                // M3a NativeBatchPulse: let Unity evaluate active T3 BodyAnimators in ONE parallel Job wave
                // during PreLateUpdate.DirectorUpdateAnimation instead of serial Main-Thread Animator.Update(dt)!
                if (st.RunAnimTickThisFrame && st.PendingAnimDt > 0.0001f)
                {
                    float stepDt = Math.Min(st.PendingAnimDt, 0.25f);
                    st.PendingAnimDt = 0f;
                    PulseBodyAnimatorForParallelBatch(st, stepDt, dt);
                    if (!skipT3Arms && tier != BodyLodTier.T3_OffscreenOrOccluded)
                    {
                        StepArmsAnimatorOnly(st, stepDt);
                    }
                }
                else if (st.PulsedBodyThisFrame)
                {
                    EndBodyAnimatorPulse(st);
                }
            }
            else
            {
                if (st.PulsedBodyThisFrame)
                {
                    EndBodyAnimatorPulse(st);
                }

                if (st.RunAnimTickThisFrame && st.PendingAnimDt > 0.0001f)
                {
                    float stepDt = Math.Min(st.PendingAnimDt, 0.25f);
                    st.PendingAnimDt = 0f;
                    StepThrottledAnimators(st, stepDt, stepArms: !(skipT3Arms && tier == BodyLodTier.T3_OffscreenOrOccluded));
                }
            }
        }
        else if (tier == BodyLodTier.T3_OffscreenOrOccluded && animMode == T3AnimatorThrottleMode.CullCompletely)
        {
            if (st.AnimatorsDisabledByUs)
            {
                DisengageManualAnimatorThrottle(st, flushPose: true);
            }
            ApplyDesiredCullingMode(st, AnimatorCullingMode.CullCompletely, AnimatorCullingMode.CullCompletely);
            animThrottled++;
        }
        else
        {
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
                    // Guard 1: guarantee optic targets at 200-400m are never hidden by EFT distance culling
                    targetMode = BasePlayerCulling.EMode.Visible;
                }
                else if (tier == BodyLodTier.T3_OffscreenOrOccluded && st.IsOffscreenBoth)
                {
                    // Mathematically outside BOTH main & optic frustums -> force Renderer.forceRenderingOff=true
                    targetMode = BasePlayerCulling.EMode.Hidden;
                    forcedHidden++;
                }
                else
                {
                    // Visible, close, or wall-occluded (let EFT's own occlusion culler wake it immediately on peek!)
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

        // 5. M2b SimpleCharacterController substep alignment (prevents 3-4x SingleMove explosion on accumulated dt!)
        bool wantCcScale =
            ModConfig.IsM2bSimBodyActive &&
            st.EligibleForM2Sim &&
            (ModConfig.M2bScaleT3CharControllerStep.Value || ModConfig.M2bDisableT3DepenetrationWorkaround.Value);

        if (wantCcScale)
        {
            EnsureSimpleCc(st);
            int curStride = Math.Max(2, ModConfig.M2SimStrideFrames.Value);
            if (st.SimpleCC != null && st.HasCapturedCcOriginals && (!st.CcStepScaledByUs || st.LastAppliedCcStride != curStride))
            {
                try
                {
                    if (ModConfig.M2bScaleT3CharControllerStep.Value && st.OrigFixedDeltaDistance > 0.001f)
                    {
                        float scaled = Math.Min(st.OrigFixedDeltaDistance * curStride, 0.28f);
                        st.SimpleCC._fixedDeltaDistance = Math.Max(scaled, st.OrigFixedDeltaDistance);
                    }
                    else
                    {
                        st.SimpleCC._fixedDeltaDistance = st.OrigFixedDeltaDistance;
                    }

                    st.SimpleCC._resolveHuunityDepenetrationBug =
                        ModConfig.M2bDisableT3DepenetrationWorkaround.Value ? false : st.OrigResolveDepenetrationBug;

                    st.CcStepScaledByUs = true;
                    st.LastAppliedCcStride = curStride;
                }
                catch { }
            }
        }
        else if (st.CcStepScaledByUs)
        {
            RestoreSimpleCc(st);
        }
    }

    // ==================== M1c / M3 HOOK QUERIES & WAKEUP GUARDS (ZERO-NATIVE FAST PATH) ====================

    internal static bool TryGetTrackedState(long ptrKey, out BodyLodTier tier, out Vector3 lastPos)
    {
        if (_ptrToSlot.TryGetValue(ptrKey, out int slotIdx))
        {
            var st = _slots[slotIdx];
            if (st.Occupied)
            {
                tier = st.Tier;
                lastPos = st.LastPos;
                return true;
            }
        }
        tier = BodyLodTier.T0_Full;
        lastPos = default;
        return false;
    }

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

    internal static void OnVisualPassPostfix(Player player)
    {
        // Only maintain CullCompletely if user explicitly chose CullCompletely mode (not ManualThrottle).
        // In ManualThrottle mode we intentionally do NOT mutate cullingMode to avoid OnCullingModeChanged thrashing!
        if (!ModConfig.IsM1bActive || ModConfig.M1bT3AnimatorMode.Value != T3AnimatorThrottleMode.CullCompletely || player == null)
            return;

        long key = player.Pointer.ToInt64();
        if (!_ptrToSlot.TryGetValue(key, out int slotIdx))
            return;

        var st = _slots[slotIdx];
        if (st.Occupied && st.Tier == BodyLodTier.T3_OffscreenOrOccluded)
        {
            ApplyDesiredCullingMode(st, AnimatorCullingMode.CullCompletely, AnimatorCullingMode.CullCompletely);
        }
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
    /// Guard 2: Called in EFT.Player.ApplyShot Prefix. Promotes AI to T0 immediately BEFORE damage/flinch runs.
    /// </summary>
    internal static void OnApplyShotWakeup(Player player)
    {
        // M3e: Any gunshot hit immediately invalidates hostility caches so scav/boss aggro reacts in 0 frames!
        SurgicalOptimizations.MarkAllHostilityDirty();

        if (player == null || !RaidContext.IsInRaid) return;

        long key = player.Pointer.ToInt64();
        if (!_ptrToSlot.TryGetValue(key, out int slotIdx)) return;

        var st = _slots[slotIdx];
        if (!st.Occupied) return;

        float now = Time.realtimeSinceStartup;
        st.ForceWakeUntil = now + ModConfig.M1cHitWakeDurationSec.Value;
        st.LastPromoteTime = now;

        bool wasThrottled = st.Tier != BodyLodTier.T0_Full || st.AnimatorsDisabledByUs || st.CullingForcedByUs || st.EligibleForM2Sim;
        st.Tier = BodyLodTier.T0_Full;
        st.RunAnimTickThisFrame = true;
        st.RunVisualPassThisFrame = true;
        st.EligibleForM2Sim = false;
        st.RunSimTickThisFrame = true;

        if (wasThrottled)
        {
            CountHitWakes++;
            RestorePlayerToVanilla(st, flushAnimator: true);
        }
    }

    // ==================== M2a / M2b SIMULATION THROTTLE & GUARD 5 (HEARING WAKEUP) ====================

    internal static bool ShouldSkipBotUpdateManual(BotOwner bot)
    {
        if (!ModConfig.IsM2aBrainActive || bot == null)
            return false;

        long botKey = bot.Pointer.ToInt64();
        if (!_botPtrToSlot.TryGetValue(botKey, out int slotIdx))
            return false;

        var st = _slots[slotIdx];
        if (!st.Occupied || !st.EligibleForM2Sim || st.RunSimTickThisFrame)
            return false;

        // Zero-frame mid-frame combat guard (e.g. LookSensor spotted an enemy earlier in this same frame!)
        var mem = bot.Memory;
        if (mem != null && (mem.HaveEnemy || mem.IsUnderFire))
        {
            st.EligibleForM2Sim = false;
            st.RunSimTickThisFrame = true;
            return false;
        }

        CountBotManualSkippedThisFrame++;
        return true;
    }

    internal static bool ShouldSkipCoreAgent(AICoreAgentBase agent)
    {
        if (!ModConfig.IsM2aBrainActive || agent == null)
            return false;

        long agentKey = agent.Pointer.ToInt64();
        if (!_agentPtrToSlot.TryGetValue(agentKey, out int slotIdx))
            return false;

        var st = _slots[slotIdx];
        if (!st.Occupied || !st.EligibleForM2Sim || st.RunSimTickThisFrame)
            return false;

        // Mid-frame combat guard
        var mem = st.BotOwner?.Memory;
        if (mem != null && (mem.HaveEnemy || mem.IsUnderFire))
        {
            st.EligibleForM2Sim = false;
            st.RunSimTickThisFrame = true;
            return false;
        }

        CountAgentSkippedThisFrame++;
        return true;
    }

    /// <summary>
    /// Synchronized deltaTime-accumulated M2b throttle for LocalPlayer.ManualUpdate.
    /// Returns false to skip original (accumulating deltaTime); returns true to execute original with folded deltaTime.
    /// </summary>
    internal static bool PrepareManualUpdate(LocalPlayer lp, ref float deltaTime)
    {
        if (lp == null)
            return true;

        long key = lp.Pointer.ToInt64();
        if (!_ptrToSlot.TryGetValue(key, out int slotIdx))
            return true;

        var st = _slots[slotIdx];
        if (!st.Occupied)
            return true;

        bool canSkip = ModConfig.IsM2bSimBodyActive && st.EligibleForM2Sim && !st.RunSimTickThisFrame;
        if (canSkip)
        {
            // Mid-frame combat guard
            var mem = st.BotOwner?.Memory;
            if (mem != null && (mem.HaveEnemy || mem.IsUnderFire))
            {
                st.EligibleForM2Sim = false;
                st.RunSimTickThisFrame = true;
                canSkip = false;
            }
        }

        if (canSkip)
        {
            st.PendingMoveDt += deltaTime;
            CountManualUpdateSkippedThisFrame++;
            return false;
        }

        if (st.PendingMoveDt > 0.0001f)
        {
            float maxDt = ModConfig.M2MaxAccumulatedDtSec.Value;
            deltaTime = Math.Min(deltaTime + st.PendingMoveDt, maxDt);
            st.PendingMoveDt = 0f;
        }

        return true;
    }

    /// <summary>
    /// Synchronized deltaTime-accumulated M2b throttle for Player.ArmsUpdate.
    /// Returns false to skip original (accumulating deltaTime); returns true to execute original with folded deltaTime.
    /// </summary>
    internal static bool PrepareArmsUpdate(Player player, ref float deltaTime)
    {
        if (player == null)
            return true;

        long key = player.Pointer.ToInt64();
        if (!_ptrToSlot.TryGetValue(key, out int slotIdx))
            return true;

        var st = _slots[slotIdx];
        if (!st.Occupied)
            return true;

        bool canSkip = ModConfig.IsM2bSimBodyActive && ModConfig.M2bThrottleArmsUpdate.Value &&
                       st.EligibleForM2Sim && !st.RunSimTickThisFrame;
        if (canSkip)
        {
            st.PendingArmsDt += deltaTime;
            return false;
        }

        if (st.PendingArmsDt > 0.0001f)
        {
            float maxDt = ModConfig.M2MaxAccumulatedDtSec.Value;
            deltaTime = Math.Min(deltaTime + st.PendingArmsDt, maxDt);
            st.PendingArmsDt = 0f;
        }

        return true;
    }

    /// <summary>
    /// Guard 5: Called from BotHearingSensor.SoundHeared Prefix ONLY when wasHeard == true.
    /// Wakes the bot's brain & body simulation with zero-frame latency so it reacts to footsteps/gunshots immediately.
    /// </summary>
    internal static void OnHearingWakeup(BotOwner bot)
    {
        if (bot == null || !RaidContext.IsInRaid) return;

        long botKey = bot.Pointer.ToInt64();
        if (!_botPtrToSlot.TryGetValue(botKey, out int slotIdx)) return;

        var st = _slots[slotIdx];
        if (!st.Occupied) return;

        float now = Time.realtimeSinceStartup;
        st.ForceHearWakeUntil = now + ModConfig.M2HearWakeDurationSec.Value;
        if (st.EligibleForM2Sim)
        {
            st.EligibleForM2Sim = false;
            st.RunSimTickThisFrame = true;
            if (st.CcStepScaledByUs) RestoreSimpleCc(st);
            CountHearWakes++;
        }
    }

    /// <summary>
    /// Guard 3: Called in EFT.LocalPlayer.OnDead Prefix. Fully restores AI before ragdoll & looting transition.
    /// </summary>
    internal static void OnPlayerDeadRestore(Player player)
    {
        // M3e: Any player/bot death immediately invalidates hostility caches (e.g. traitor scav / boss death)
        SurgicalOptimizations.MarkAllHostilityDirty();

        if (player == null) return;

        long key = player.Pointer.ToInt64();
        if (!_ptrToSlot.TryGetValue(key, out int slotIdx)) return;

        var st = _slots[slotIdx];
        if (!st.Occupied) return;

        try
        {
            RestorePlayerToVanilla(st, flushAnimator: true);
        }
        catch
        {
            // ignore during teardown
        }

        UnregisterSlot(st);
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
                st.BotPtrKey = 0;
                st.AgentPtrKey = 0;
                st.Player = player;
                st.LocalPlayer = player.TryCast<LocalPlayer>();
                st.BotOwner = null;
                st.CachedBotMemory = null;
                st.CachedMC = null;
                st.CachedHealth = null;
                st.CachedCulling = null;
                st.SimpleCC = null;
                st.CachedIsStationary = false;
                st.CachedIsDead = false;
                st.HasAppliedEnabledMask = false;
                st.BodyAnimator = null;
                st.ArmsAnimator = null;
                st.BodyWrapper = null;
                st.ArmsWrapper = null;
                st.BodyIsUnityWrapper = false;
                st.ArmsIsUnityWrapper = false;
                st.NativeBodyAnimatorPtr = IntPtr.Zero;
                st.OrigBodySpeed = 1f;
                st.PulsedBodyThisFrame = false;
                st.HasCapturedOriginals = false;
                st.HasCapturedCcOriginals = false;
                st.Tier = BodyLodTier.T0_Full;
                st.LastPromoteTime = Time.realtimeSinceStartup;
                st.ForceWakeUntil = 0f;
                st.ForceHearWakeUntil = 0f;
                st.RunAnimTickThisFrame = true;
                st.RunVisualPassThisFrame = true;
                st.EligibleForM2Sim = false;
                st.RunSimTickThisFrame = true;
                st.TriggerDisabledByUs = false;
                st.AnimatorsDisabledByUs = false;
                st.CullingForcedByUs = false;
                st.CcStepScaledByUs = false;
                st.LastForcedCullingMode = BasePlayerCulling.EMode.Auto;
                st.PendingAnimDt = 0f;
                st.PendingMoveDt = 0f;
                st.PendingArmsDt = 0f;
                _ptrToSlot[ptrKey] = i;
                return st;
            }
        }

        return null;
    }

    private static void EnsureBotAndAgentRegistration(AiBodyState st, BotOwner bot)
    {
        long botPtr = bot.Pointer.ToInt64();
        if (botPtr != 0 && st.BotPtrKey != botPtr)
        {
            if (st.BotPtrKey != 0) _botPtrToSlot.Remove(st.BotPtrKey);
            st.BotOwner = bot;
            st.BotPtrKey = botPtr;
            _botPtrToSlot[botPtr] = st.StableSlot;
        }

        if (st.AgentPtrKey == 0)
        {
            try
            {
                var agent = bot.Brain?.Agent;
                if (agent != null)
                {
                    long agentPtr = agent.Pointer.ToInt64();
                    if (agentPtr != 0)
                    {
                        st.AgentPtrKey = agentPtr;
                        _agentPtrToSlot[agentPtr] = st.StableSlot;
                    }
                }
            }
            catch
            {
                // Brain.Agent may not be initialized on the very first spawn frame
            }
        }
    }

    private static void UnregisterSlot(AiBodyState st)
    {
        if (st.PtrKey != 0) _ptrToSlot.Remove(st.PtrKey);
        if (st.BotPtrKey != 0) _botPtrToSlot.Remove(st.BotPtrKey);
        if (st.AgentPtrKey != 0) _agentPtrToSlot.Remove(st.AgentPtrKey);

        st.Occupied = false;
        st.PtrKey = 0;
        st.BotPtrKey = 0;
        st.AgentPtrKey = 0;
        st.Player = null;
        st.LocalPlayer = null;
        st.BotOwner = null;
        st.CachedBotMemory = null;
        st.CachedMC = null;
        st.CachedHealth = null;
        st.CachedCulling = null;
        st.SimpleCC = null;
        st.CachedIsStationary = false;
        st.CachedIsDead = false;
        st.HasAppliedEnabledMask = false;
        st.BodyAnimator = null;
        st.ArmsAnimator = null;
        st.BodyWrapper = null;
        st.ArmsWrapper = null;
        st.NativeBodyAnimatorPtr = IntPtr.Zero;
        st.OrigBodySpeed = 1f;
        st.PulsedBodyThisFrame = false;
        st.HasCapturedOriginals = false;
        st.HasCapturedCcOriginals = false;
        st.CcStepScaledByUs = false;
        st.EligibleForM2Sim = false;
        st.RunSimTickThisFrame = true;
        st.PendingAnimDt = 0f;
        st.PendingMoveDt = 0f;
        st.PendingArmsDt = 0f;
    }

    private static void CaptureOriginals(AiBodyState st)
    {
        try
        {
            st.OrigEnabledAnimators = st.Player.EnabledAnimators;
            var tcs = st.Player._triggerColliderSearcher;
            st.OrigTriggerEnabled = tcs == null || tcs.IsEnabled;
            EnsureAnimatorRefs(st);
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
                    if (st.BodyWrapper != null)
                    {
                        float spd = st.BodyWrapper.speed;
                        st.OrigBodySpeed = (spd > 0.05f && spd < 4.0f) ? spd : 1.0f;
                        // Resolve native Unity C++ Animator* directly via verified offsets:
                        // UnityAnimatorWrapper + 0x10 = UnityEngine.Animator (_animator), UnityEngine.Object + 0x10 = m_CachedPtr
                        IntPtr wrapperPtr = st.BodyWrapper.Pointer;
                        if (wrapperPtr != IntPtr.Zero)
                        {
                            IntPtr managedAnimPtr = Marshal.ReadIntPtr(wrapperPtr, 0x10);
                            if (managedAnimPtr != IntPtr.Zero)
                            {
                                st.NativeBodyAnimatorPtr = Marshal.ReadIntPtr(managedAnimPtr, 0x10);
                            }
                        }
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
                    st.ArmsIsUnityWrapper = st.ArmsWrapper != null;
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
                float spd = st.BodyWrapper.speed;
                if (spd > 0.05f && spd < 4.0f) st.OrigBodySpeed = spd;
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
            st.PulsedBodyThisFrame = false;
            st.PendingAnimDt = 0f;
        }
        catch
        {
            // Never allow animator toggle exception to leak
        }
    }

    private static void PulseBodyAnimatorForParallelBatch(AiBodyState st, float stepDt, float frameDt)
    {
        try
        {
            if (st.BodyWrapper != null)
            {
                float mult = Math.Clamp(stepDt / Math.Max(frameDt, 0.004f), 1.0f, 8.0f);
                st.BodyWrapper.speed = st.OrigBodySpeed * mult;
                st.BodyWrapper.enabled = true;
                st.PulsedBodyThisFrame = true;
            }
        }
        catch
        {
            st.PulsedBodyThisFrame = false;
        }
    }

    private static void EndBodyAnimatorPulse(AiBodyState st)
    {
        try
        {
            if (st.BodyWrapper != null)
            {
                st.BodyWrapper.speed = st.OrigBodySpeed;
                st.BodyWrapper.enabled = false;
            }
        }
        catch { }
        st.PulsedBodyThisFrame = false;
    }

    private static void StepArmsAnimatorOnly(AiBodyState st, float stepDt)
    {
        try
        {
            if (st.ArmsWrapper != null &&
                (st.BodyWrapper == null || st.ArmsWrapper.Pointer != st.BodyWrapper.Pointer))
            {
                st.ArmsWrapper.Update(stepDt);
            }
        }
        catch { }
    }

    private static void StepThrottledAnimators(AiBodyState st, float stepDt, bool stepArms)
    {
        try
        {
            if (st.BodyWrapper != null)
            {
                st.BodyWrapper.Update(stepDt);
            }

            if (stepArms && st.ArmsWrapper != null &&
                (st.BodyWrapper == null || st.ArmsWrapper.Pointer != st.BodyWrapper.Pointer))
            {
                st.ArmsWrapper.Update(stepDt);
            }
        }
        catch
        {
            // ignore if animator destroyed mid-frame
        }
    }

    private static void DisengageManualAnimatorThrottle(AiBodyState st, bool flushPose)
    {
        try
        {
            float flushDt = flushPose ? Math.Min(st.PendingAnimDt, 0.25f) : 0f;
            st.PendingAnimDt = 0f;

            if (st.BodyWrapper != null)
            {
                if (st.PulsedBodyThisFrame)
                {
                    st.BodyWrapper.speed = st.OrigBodySpeed;
                    st.PulsedBodyThisFrame = false;
                }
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
            st.PulsedBodyThisFrame = false;
            st.AnimatorsDisabledByUs = false;
        }
    }

    private static void ApplyDesiredCullingMode(AiBodyState st, AnimatorCullingMode bodyMode, AnimatorCullingMode armsMode)
    {
        try
        {
            if (st.BodyAnimator != null && st.BodyAnimator.cullingMode != bodyMode)
            {
                st.BodyAnimator.cullingMode = bodyMode;
            }

            if (st.ArmsAnimator != null &&
                (st.BodyAnimator == null || st.ArmsAnimator.Pointer != st.BodyAnimator.Pointer) &&
                st.ArmsAnimator.cullingMode != armsMode)
            {
                st.ArmsAnimator.cullingMode = armsMode;
            }
        }
        catch
        {
            // ignore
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
        catch
        {
            // ignore
        }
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
        else if (ModConfig.M1bT3AnimatorMode.Value == T3AnimatorThrottleMode.CullCompletely)
        {
            ApplyDesiredCullingMode(st, AnimatorCullingMode.CullUpdateTransforms, AnimatorCullingMode.CullUpdateTransforms);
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

        if (st.CcStepScaledByUs)
        {
            RestoreSimpleCc(st);
        }

        st.EligibleForM2Sim = false;
        st.RunSimTickThisFrame = true;
        st.PendingMoveDt = 0f;
        st.PendingArmsDt = 0f;
    }

    private static void EnsureSimpleCc(AiBodyState st)
    {
        if (st.HasCapturedCcOriginals || st.Player == null) return;
        try
        {
            var cc = st.Player.CharacterController?.TryCast<SimpleCharacterController>();
            if (cc != null)
            {
                st.SimpleCC = cc;
                st.OrigFixedDeltaDistance = cc._fixedDeltaDistance;
                st.OrigResolveDepenetrationBug = cc._resolveHuunityDepenetrationBug;
                st.HasCapturedCcOriginals = true;
                if (!_loggedSampleCcDefaults)
                {
                    _loggedSampleCcDefaults = true;
                    Plugin.LogSource.LogInfo(
                        $"[M2b SimpleCC] Captured vanilla AI SimpleCharacterController defaults: _fixedDeltaDistance={st.OrigFixedDeltaDistance:F4}m, _resolveHuunityDepenetrationBug={st.OrigResolveDepenetrationBug}");
                }
            }
        }
        catch { }
    }

    private static void RestoreSimpleCc(AiBodyState st)
    {
        if (!st.CcStepScaledByUs) return;
        try
        {
            if (st.SimpleCC != null && st.HasCapturedCcOriginals)
            {
                st.SimpleCC._fixedDeltaDistance = st.OrigFixedDeltaDistance;
                st.SimpleCC._resolveHuunityDepenetrationBug = st.OrigResolveDepenetrationBug;
            }
        }
        catch { }
        st.CcStepScaledByUs = false;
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
