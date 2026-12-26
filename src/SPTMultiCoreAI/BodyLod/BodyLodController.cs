using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using AnimationSystem;
using EFT;
using EFT.HealthSystem;
using SPTMultiCoreAI.Core;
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
        public bool RunVisualPassThisFrame;

        // Applied control mirrors (avoid redundant native calls)
        public bool TriggerDisabledByUs;
        public bool AnimatorsDisabledByUs;
        public bool CullingForcedByUs;
        public BasePlayerCulling.EMode LastForcedCullingMode;
        public float PendingAnimDt;
    }

    private static readonly AiBodyState[] _slots = new AiBodyState[Capacity];
    private static readonly Dictionary<long, int> _ptrToSlot = new(Capacity);
    private static readonly int[] _frameSlotOrder = new int[Capacity];
    private static readonly IntPtr[] _aiPtrScratch = new IntPtr[Capacity];
    private static readonly IntPtr[] _nonT0PlayerPtrs = new IntPtr[Capacity];
    private static readonly NativeT23EntityInput[] _t23Entities = new NativeT23EntityInput[Capacity];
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
    internal static int CountAnimThrottled { get; private set; }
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
            s.SimpleCcPtr = IntPtr.Zero;
            s.PhysicalPtr = IntPtr.Zero;
            s.IsCombatNow = false;
            s.HasCapturedOriginals = false;
            s.TriggerDisabledByUs = false;
            s.AnimatorsDisabledByUs = false;
            s.CullingForcedByUs = false;
            s.PendingAnimDt = 0f;
        }

        DualFrustumExtractor.Reset();
        NativeBridge.SyncAnimTable(null, 0);
        NativeBridge.SyncNonT0Players(null, 0);
        NativeBridge.SyncT23Entities(null, 0);
        _wasM1bActive = false;
        _frameCounter = 0;
        CountT0 = CountT1 = CountT2 = CountT3 = 0;
        CountOpticWakes = CountHitWakes = 0;
        CountAnimThrottled = CountCullingForcedHidden = 0;
        CountVisualPassSkippedThisFrame = 0;
        IsOpticActiveNow = false;
    }

    internal static void RestoreAllTrackedToVanilla(string reason)
    {
        NativeBridge.SyncAnimTable(null, 0);
        NativeBridge.SyncNonT0Players(null, 0);
        NativeBridge.SyncT23Entities(null, 0);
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
        IsOpticActiveNow = cam.OpticActive != 0;

        int listCount = aliveList.Count;
        int evalCount = 0;
        int combatAi = 0;
        int culledHiddenAi = 0;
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
                    st.CachedIsDead = hc != null && !hc.IsAlive;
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
            inp.PrevTier = (byte)st.Tier;
            inp.LastPromoteTime = st.LastPromoteTime;
            inp.ForceWakeUntil = st.ForceWakeUntil;

            _frameSlotOrder[evalCount] = st.StableSlot;
            _aiPtrScratch[evalCount] = ptr;
            evalCount++;
        }

        // Feed RaidContext directly from this single cached pass (zero redundant IL2CPP traversal!)
        RaidContext.PublishLodSnapshot(evalCount, combatAi, culledHiddenAi, _aiPtrScratch, evalCount, null);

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
            MainSphereRadius = 2.6f,
            OpticSphereRadius = 3.8f
        };

        LodWorkerScheduler.BeginEvaluation(evalCount, in cam, in parms, ModConfig.M1bUseBackgroundWorker.Value);
    }

    /// <summary>
    /// Phase 2 (end of RuntimeBehaviour.Update): Join LOD worker, apply transitions, and flush Rust double-buffered tables.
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
        int forcedHidden = 0;
        bool needPhysicsSyncForOpticWake = false;

        bool stripAnimators = ModConfig.M1bStripEnabledAnimators.Value;
        bool disableFarTrigger = ModConfig.M1bDisableFarTriggerSearcher.Value;
        T3AnimatorThrottleMode animMode = ModConfig.M1bT3AnimatorMode.Value;
        bool syncCulling = ModConfig.M1bSyncOfflineCulling.Value;
        bool u1NativeParallel = NativeBridge.IsU1AnimParallelActiveNow;
        int nativeAnimCount = 0;
        int nonT0Count = 0;
        int t23Count = 0;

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
                if (st.SimpleCcPtr == IntPtr.Zero)
                {
                    try { var cc = st.Player.CharacterController?.TryCast<SimpleCharacterController>(); if (cc != null) st.SimpleCcPtr = cc.Pointer; } catch { }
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

            ApplyToPlayer(st, tier, dt, stripAnimators, disableFarTrigger, animMode, syncCulling, u1NativeParallel, ref animThrottled, ref forcedHidden, ref nativeAnimCount);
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

        // 3. Native C++ Animator Throttling (M4-U1 parallel batch in M4/V2, or serial ManualThrottle fallback in M1c)
        EnsureAnimatorRefs(st);
        bool allowT2Throttle = !ModConfig.M1bKeepT2NativeParallel.Value && ModConfig.M1bT2AnimatorStrideFrames.Value > 1;
        bool wantThrottle =
            animMode == T3AnimatorThrottleMode.ManualThrottle &&
            st.BodyIsUnityWrapper &&
            (tier == BodyLodTier.T3_OffscreenOrOccluded ||
             (tier == BodyLodTier.T2_FarVisible && allowT2Throttle));

        if (u1NativeParallel && wantThrottle && st.NativeBodyAnimatorPtr != IntPtr.Zero)
        {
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

            if (st.RunAnimTickThisFrame && st.PendingAnimDt > 0.0001f)
            {
                float stepDt = Math.Min(st.PendingAnimDt, 0.25f);
                st.PendingAnimDt = 0f;
                StepThrottledAnimators(st, stepDt);
            }
        }
        else if (st.AnimatorsDisabledByUs)
        {
            DisengageManualAnimatorThrottle(st, flushPose: true);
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
    /// Guard 2: Called in EFT.Player.ApplyShot Prefix. Promotes AI to T0 immediately & invalidates Rust hostility cache.
    /// </summary>
    internal static void OnApplyShotWakeup(Player player)
    {
        NativeBridge.MarkHostilityDirty();

        if (player == null || !RaidContext.IsInRaid) return;

        long key = player.Pointer.ToInt64();
        if (!_ptrToSlot.TryGetValue(key, out int slotIdx)) return;

        var st = _slots[slotIdx];
        if (!st.Occupied) return;

        float now = Time.realtimeSinceStartup;
        st.ForceWakeUntil = now + ModConfig.M1cHitWakeDurationSec.Value;
        st.LastPromoteTime = now;

        bool wasThrottled = st.Tier != BodyLodTier.T0_Full || st.AnimatorsDisabledByUs || st.CullingForcedByUs;
        st.Tier = BodyLodTier.T0_Full;
        st.RunAnimTickThisFrame = true;
        st.RunVisualPassThisFrame = true;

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

        long key = player.Pointer.ToInt64();
        if (!_ptrToSlot.TryGetValue(key, out int slotIdx)) return;

        var st = _slots[slotIdx];
        if (!st.Occupied) return;

        try
        {
            RestorePlayerToVanilla(st, flushAnimator: true);
        }
        catch { }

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
                st.SimpleCcPtr = IntPtr.Zero;
                st.PhysicalPtr = IntPtr.Zero;
                st.IsCombatNow = false;
                st.HasCapturedOriginals = false;
                st.Tier = BodyLodTier.T0_Full;
                st.LastPromoteTime = Time.realtimeSinceStartup;
                st.ForceWakeUntil = 0f;
                st.RunAnimTickThisFrame = true;
                st.RunVisualPassThisFrame = true;
                st.TriggerDisabledByUs = false;
                st.AnimatorsDisabledByUs = false;
                st.CullingForcedByUs = false;
                st.LastForcedCullingMode = BasePlayerCulling.EMode.Auto;
                st.PendingAnimDt = 0f;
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
        st.SimpleCcPtr = IntPtr.Zero;
        st.PhysicalPtr = IntPtr.Zero;
        st.IsCombatNow = false;
        st.HasCapturedOriginals = false;
        st.PendingAnimDt = 0f;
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
                if (cc != null) st.SimpleCcPtr = cc.Pointer;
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
                    if (st.BodyWrapper != null)
                    {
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
