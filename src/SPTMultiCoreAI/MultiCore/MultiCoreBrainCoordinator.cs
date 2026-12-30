using System;
using System.Collections.Generic;
using EFT;
using SPTMultiCoreAI.BodyLod;
using SPTMultiCoreAI.Core;
using SPTMultiCoreAI.Native;
using UnityEngine;

namespace SPTMultiCoreAI.MultiCore;

/// <summary>
/// Separate Brain Tier (strictly decoupled from BodyLodTier per v3.0 architecture!):
///   - NearMain:     close/combat bot stays 100% on Main Thread (0-frame latency)
///   - FarMultiCore: far vanilla bot offloads cover Top-4 scoring, spatial matrix & hearing to Rust persistent pool
///   - ExemptBoss:   true map Boss + dedicated Boss Guards (by exact WildSpawnType whitelist, NEVER PMCs)
///   - ExemptSain:   per-bot SAIN brain detected (never injected with conflicting decision intents)
/// </summary>
internal enum BotBrainTier : byte
{
    NearMain = 0,
    FarMultiCore = 1,
    ExemptBoss = 2,
    ExemptSain = 3
}

/// <summary>
/// Phase 2.1 + 2.2 Coordinator:
///   1. Uploads static `AICoversData.Points` cover graph ONCE per raid into Rust `mc_engine` SoA storage;
///   2. Maintains separate `BotBrainTier` classification (Boss whitelist + per-bot SAIN detection);
///   3. Dispatches compact pointer-only `NativeMcBotInput[]` to Rust native snapshot packer (3-16us);
///   4. Drains TTL-verified `NativeBotCoverTopK[]` from Rust workers and feeds Top-4 cover candidates
///      into `AsyncBatchRaycastPool` (8-core PhysX verification).
/// </summary>
internal static class MultiCoreBrainCoordinator
{
    private const int MaxBots = 64;
    private const int MaxStaticCovers = 16384;
    private const float BrainOffloadMinDistMeters = 55f;

    private static readonly NativeMcBotInput[] _botInputs = new NativeMcBotInput[MaxBots];
    private static readonly IntPtr[] _humanPtrs = new IntPtr[RaidContext.MaxHumanAnchors + 1];
    private static readonly NativeBotCoverTopK[] _coverTopKScratch = new NativeBotCoverTopK[MaxBots];
    private static readonly Dictionary<int, Vector3> _coverPosLookup = new(4096);

    private static bool _coversUploadedThisRaid;
    private static int _coverUploadRetryFrame;

    // Live telemetry
    internal static int UploadedCoverCount { get; private set; }
    internal static int CountBrainNear { get; private set; }
    internal static int CountBrainFar { get; private set; }
    internal static int CountBrainBoss { get; private set; }
    internal static int CountBrainSain { get; private set; }
    internal static int LastCoverTopKConsumed { get; private set; }

    internal static void ResetForRaid(string reason)
    {
        _coversUploadedThisRaid = false;
        _coverUploadRetryFrame = 0;
        _coverPosLookup.Clear();
        UploadedCoverCount = 0;
        CountBrainNear = CountBrainFar = CountBrainBoss = CountBrainSain = 0;
        LastCoverTopKConsumed = 0;
        AsyncBatchRaycastPool.ShutdownAndDispose();
        AsyncBatchRaycastPool.ResetTelemetry();
    }

    internal static void EnsureRaidResources()
    {
        if (ModConfig.IsV3Active && ModConfig.V3AsyncBatchRaycast.Value && !Plugin.IsHeadlessModeActive)
        {
            AsyncBatchRaycastPool.InitializeForRaid();
        }
    }

    internal static void OnConfigOrStageChanged()
    {
        // Rust reset_raid_state() clears STATIC_COVERS; always allow re-upload when enabled mid-raid.
        _coversUploadedThisRaid = false;
        _coverUploadRetryFrame = 0;
        _coverPosLookup.Clear();
        UploadedCoverCount = 0;
        LastCoverTopKConsumed = 0;

        if (RaidContext.IsInRaid && ModConfig.IsV3Active && ModConfig.V3AsyncBatchRaycast.Value && !Plugin.IsHeadlessModeActive)
        {
            AsyncBatchRaycastPool.InitializeForRaid();
        }
        else if (AsyncBatchRaycastPool.IsReady)
        {
            AsyncBatchRaycastPool.ShutdownAndDispose();
        }
    }

    /// <summary>
    /// Exact true Map Boss &amp; dedicated Boss Guard WildSpawnType whitelist.
    /// Strictly excludes `pmcBEAR(51)`, `pmcUSEC(52)`, `assault(1)`, `assaultGroup(19)`, `pmcBot(9)`, `exUsec(24)`
    /// because SPT uses BSG's BotBoss/BotFollower framework for ordinary PMC squads.
    /// </summary>
    internal static bool IsTrueMapBossOrGuardRole(WildSpawnType role)
    {
        return (int)role switch
        {
            3  => true, // bossBully (Reshala)
            5  => true, // followerBully
            6  => true, // bossKilla
            7  => true, // bossKojaniy (Shturman)
            8  => true, // followerKojaniy
            11 => true, // bossGluhar
            12 => true, // followerGluharAssault
            13 => true, // followerGluharSecurity
            14 => true, // followerGluharScout
            15 => true, // followerGluharSnipe
            16 => true, // followerSanitar
            17 => true, // bossSanitar
            20 => true, // sectantWarrior
            21 => true, // sectantPriest
            22 => true, // bossTagilla
            23 => true, // followerTagilla
            25 => true, // gifter
            26 => true, // bossKnight
            27 => true, // followerBigPipe
            28 => true, // followerBirdEye
            29 => true, // bossZryachiy
            30 => true, // followerZryachiy
            32 => true, // bossBoar (Kaban)
            33 => true, // followerBoar
            36 => true, // bossBoarSniper
            38 => true, // peacefullZryachiyEvent
            39 => true, // sectactPriestEvent
            40 => true, // ravangeZryachiyEvent
            41 => true, // followerBoarClose1
            42 => true, // followerBoarClose2
            43 => true, // bossKolontay
            44 => true, // followerKolontayAssault
            45 => true, // followerKolontaySecurity
            46 => true, // shooterBTR
            47 => true, // bossPartisan
            57 => true, // sectantPredvestnik
            58 => true, // sectantPrizrak
            59 => true, // sectantOni
            64 => true, // infectedTagilla
            65 => true, // bossTagillaAgro
            66 => true, // bossKillaAgro
            67 => true, // tagillaHelperAgro
            76 => true, // bossWedge
            77 => true, // bossBullyBlackDiv
            78 => true, // followerBullyBlackDiv
            80 => true, // bossWedgeLab
            81 => true, // followerWedgeLab
            84 => true, // bossScourgeEventLab
            85 => true, // followerScourgeEventLab
            _  => false
        };
    }

    internal static bool DetectBotSainBrain(BotOwner bot)
    {
        if (!Plugin.SainDetected || bot == null) return false;
        try
        {
            // Check if SAIN has attached custom brain/layers; fallback to global SainDetected when unsure (fail-closed)
            string stateName = bot.Brain?.BaseBrain?.ShortName();
            if (!string.IsNullOrEmpty(stateName) &&
                stateName.IndexOf("SAIN", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }
        catch { }
        return true; // Fail-closed when SAIN is installed: never inject conflicting intents into SAIN bots
    }

    internal static BotBrainTier ClassifyBrainTier(
        bool isBossOrGuard,
        bool isSainBot,
        bool isCombat,
        float distanceMeters,
        BodyLodTier bodyTier)
    {
        if (isBossOrGuard) return BotBrainTier.ExemptBoss;
        if (isSainBot) return BotBrainTier.ExemptSain;
        if (isCombat || distanceMeters < BrainOffloadMinDistMeters || bodyTier == BodyLodTier.T0_Full)
        {
            return BotBrainTier.NearMain;
        }
        return BotBrainTier.FarMultiCore;
    }

    internal static void TryUploadStaticCoversOnce(BotOwner anyBot, int frameCounter)
    {
        if (_coversUploadedThisRaid || Plugin.SainDetected || anyBot == null || !NativeBridge.IsLoaded) return;
        if (frameCounter < _coverUploadRetryFrame) return;
        _coverUploadRetryFrame = frameCounter + 60;

        try
        {
            var bc = anyBot.BotsController;
            var points = bc?.CoversData?.Points;
            if (points == null || points.Count <= 0) return;

            int count = Math.Min(points.Count, MaxStaticCovers);
            var arr = new NativeStaticCoverPoint[count];
            _coverPosLookup.Clear();
            int validCount = 0;

            for (int i = 0; i < count; i++)
            {
                var gp = points[i];
                if (gp == null) continue;
                Vector3 pos = gp.Position;
                Vector3 wall = gp.WallDirection;
                int id = gp.Id;
                arr[validCount++] = new NativeStaticCoverPoint
                {
                    CoverId = id,
                    PosX = pos.x,
                    PosY = pos.y,
                    PosZ = pos.z,
                    WallDirX = wall.x,
                    WallDirZ = wall.z,
                    CoverLevel = (int)gp.CoverLevel,
                    PlaceId = gp.PlaceId,
                    ConnGroup = gp.ConnectionGroup
                };
                _coverPosLookup[id] = pos;
            }

            if (validCount <= 0) return;

            if (!NativeBridge.McUploadCovers(arr, validCount)) return;
            UploadedCoverCount = validCount;
            _coversUploadedThisRaid = true;
            Plugin.LogSource.LogInfo($"[V3 McBrain] Uploaded {validCount} static AICoversData points to Rust multi-core SoA cover graph.");
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogDebug($"[V3 McBrain] Cover graph upload deferred: {ex.Message}");
        }
    }

    /// <summary>
    /// Called once per frame from `BodyLodController` with the already-scanned bot slots (zero extra IL2CPP pass).
    /// Dispatches Rust native snapshot + persistent workers and feeds Top-4 cover candidates into 8-core batch rays.
    /// </summary>
    internal static void TickFrame(
        int frameCounter,
        float gameTime,
        float dt,
        int botInputCount,
        NativeMcBotInput[] inputs,
        int humanCount,
        IntPtr[] humanPtrs,
        Vector3 mainPlayerPos,
        int nearCount,
        int farCount,
        int bossCount,
        int sainCount)
    {
        CountBrainNear = nearCount;
        CountBrainFar = farCount;
        CountBrainBoss = bossCount;
        CountBrainSain = sainCount;

        if (!ModConfig.IsV3Active || !NativeBridge.IsLoaded)
        {
            return;
        }

        bool useBatchRay = ModConfig.V3AsyncBatchRaycast.Value && AsyncBatchRaycastPool.IsReady;
        if (useBatchRay)
        {
            AsyncBatchRaycastPool.CompletePreviousAndBeginFrame(frameCounter);
        }

        // Dispatch persistent Rust worker pool (skip entirely under SAIN or when no FarMultiCore bots exist!)
        if (ModConfig.V3MultiCoreBrainPool.Value && !Plugin.SainDetected && farCount > 0 && botInputCount > 0)
        {
            int clamped = Math.Min(botInputCount, MaxBots);
            NativeBridge.McDispatchFrame(inputs, clamped, humanPtrs, humanCount, gameTime, dt);

            // Stage 2 of two-stage cover search: read Top-4 scored covers from Rust workers and schedule 8-core PhysX rays!
            if (useBatchRay && _coversUploadedThisRaid)
            {
                int topkCount = NativeBridge.McReadCoverTopK(_coverTopKScratch, MaxBots, maxAgeFrames: 12);
                LastCoverTopKConsumed = topkCount;
                Vector3 threatEye = mainPlayerPos + new Vector3(0f, 1.55f, 0f);

                for (int i = 0; i < topkCount; i++)
                {
                    ref readonly var tk = ref _coverTopKScratch[i];
                    if (tk.PlayerPtr == IntPtr.Zero) continue;
                    long baseKey = tk.PlayerPtr.ToInt64() << 16;

                    for (int c = 0; c < 4; c++)
                    {
                        int cid = c switch
                        {
                            0 => tk.CoverId0,
                            1 => tk.CoverId1,
                            2 => tk.CoverId2,
                            _ => tk.CoverId3
                        };
                        if (cid < 0 || !_coverPosLookup.TryGetValue(cid, out Vector3 cpos)) continue;

                        Vector3 coverEye = cpos + new Vector3(0f, 1.35f, 0f);
                        long rayKey = baseKey ^ (uint)cid;
                        if (!AsyncBatchRaycastPool.TryGetCachedHit(rayKey, frameCounter, maxAgeFrames: 8, out _, out _))
                        {
                            AsyncBatchRaycastPool.EnqueueSegment(rayKey, in coverEye, in threatEye);
                        }
                    }
                }
            }
        }

        if (useBatchRay)
        {
            AsyncBatchRaycastPool.DispatchCurrentBatch();
        }
    }

    internal static NativeMcBotInput[] SharedBotInputBuffer => _botInputs;
    internal static IntPtr[] SharedHumanPtrBuffer => _humanPtrs;
}
