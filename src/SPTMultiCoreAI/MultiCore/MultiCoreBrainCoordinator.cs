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
    private static readonly Dictionary<int, GroupPoint> _coverPointLookup = new(4096);
    private static readonly Dictionary<int, BotBrainTier> _botIdToBrainTier = new(MaxBots * 2);
    private static readonly Dictionary<int, long> _botIdToPlayerKey = new(MaxBots * 2);
    private static readonly Dictionary<long, (NativeBotCoverTopK TopK, int Frame)> _playerKeyToTopK = new(MaxBots * 2);

    private static bool _coversUploadedThisRaid;
    private static int _coverUploadRetryFrame;
    private static int _lastFrameCounter;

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
        _lastFrameCounter = 0;
        _coverPosLookup.Clear();
        _coverPointLookup.Clear();
        _botIdToBrainTier.Clear();
        _botIdToPlayerKey.Clear();
        _playerKeyToTopK.Clear();
        UploadedCoverCount = 0;
        CountBrainNear = CountBrainFar = CountBrainBoss = CountBrainSain = 0;
        LastCoverTopKConsumed = 0;
        AsyncBatchRaycastPool.ShutdownAndDispose();
        AsyncBatchRaycastPool.ResetTelemetry();
        MultiCoreCoverPatches.ResetTelemetry();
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
        _coverPointLookup.Clear();
        _playerKeyToTopK.Clear();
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
            _coverPointLookup.Clear();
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
                _coverPointLookup[id] = gp;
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
        _lastFrameCounter = frameCounter;

        if (!ModConfig.IsV3Active || !NativeBridge.IsLoaded)
        {
            return;
        }

        bool useBatchRay = ModConfig.V3AsyncBatchRaycast.Value && AsyncBatchRaycastPool.IsReady;
        if (useBatchRay)
        {
            // 1) Complete last frame's 8-core JobWorker batch and publish hits straight into Rust RAY_CACHE
            AsyncBatchRaycastPool.CompletePreviousAndBeginFrame(frameCounter);
            // 2) Priority-1 drain: real mid/far AI Vision & Cover rays queued by Rust bsg_ai_raycast
            //    (works for BOTH vanilla AI AND SAIN!)
            AsyncBatchRaycastPool.DrainNativePendingRays();
            // 3) Priority-2: 8-core solid-wall (TerrainLowPoly) occlusion checks for in-frustum >30m AI
            BodyLodController.EvaluateAndEnqueueRayOcclusion(frameCounter);
        }

        // 4) Optional Rust persistent brain worker pool (only when explicitly enabled; vanilla FarMultiCore bots)
        if (ModConfig.V3MultiCoreBrainPool.Value && !Plugin.SainDetected && farCount > 0 && botInputCount > 0)
        {
            int clamped = Math.Min(botInputCount, MaxBots);
            NativeBridge.McDispatchFrame(inputs, clamped, humanPtrs, humanCount, gameTime, dt);

            if (_coversUploadedThisRaid)
            {
                int topkCount = NativeBridge.McReadCoverTopK(_coverTopKScratch, MaxBots, maxAgeFrames: 15);
                LastCoverTopKConsumed = topkCount;
                for (int i = 0; i < topkCount; i++)
                {
                    ref readonly var tk = ref _coverTopKScratch[i];
                    if (tk.PlayerPtr == IntPtr.Zero) continue;
                    _playerKeyToTopK[tk.PlayerPtr.ToInt64()] = (tk, frameCounter);
                }
            }
        }

        if (useBatchRay)
        {
            AsyncBatchRaycastPool.DispatchCurrentBatch();
        }
    }

    internal static void RecordBotBrainTier(BotOwner bot, long playerPtrKey, BotBrainTier tier)
    {
        if (bot == null) return;
        try
        {
            int id = bot.Id;
            _botIdToBrainTier[id] = tier;
            _botIdToPlayerKey[id] = playerPtrKey;
        }
        catch { }
    }

    /// <summary>
    /// v3.2 Consumer Fast-Path for `CoverPointMaster.GetCoverPointMain2(CoverSearchData)`:
    /// Returns a fully validated `CustomNavigationPoint` from Rust's pre-scored CSR Top-4 covers
    /// for `BotBrainTier.FarMultiCore` vanilla bots, or `false` to fall back 100% to vanilla search.
    /// </summary>
    internal static bool TryGetFastPathCover(CoverSearchData data, out CustomNavigationPoint result)
    {
        result = null;
        if (!_coversUploadedThisRaid || data == null) return false;

        try
        {
            var bot = data.Bot;
            if (bot == null) return false;

            int botId = bot.Id;
            if (!_botIdToBrainTier.TryGetValue(botId, out BotBrainTier tier) || tier != BotBrainTier.FarMultiCore)
            {
                return false;
            }
            if (!_botIdToPlayerKey.TryGetValue(botId, out long playerKey))
            {
                return false;
            }
            if (!_playerKeyToTopK.TryGetValue(playerKey, out var cachedTopK) ||
                (_lastFrameCounter - cachedTopK.Frame) > 15)
            {
                return false;
            }
            NativeBotCoverTopK tk = cachedTopK.TopK;

            // Restrict fast-path strictly to standard non-special hide/neutral cover searches
            if (data.Special != 0) return false;
            var arrayType = data.ArrayType;
            if (arrayType != PointsArrayType.byShootType &&
                arrayType != PointsArrayType.covers &&
                arrayType != PointsArrayType.both)
            {
                return false;
            }
            bool needHide = data.CheckShootHide == ECheckSHootHide.hide || data.shootType == CoverShootType.hide;
            bool allowNeutral = data.CheckShootHide == ECheckSHootHide.nothing;
            if (!needHide && !allowNeutral)
            {
                return false;
            }
            if (data.CheckShootHide == ECheckSHootHide.shoot || data.CheckShootHide == ECheckSHootHide.shootAndHide)
            {
                return false;
            }

            int botConnGroup = bot.ConnectionGroupId;
            Vector3 centerPos = data.CenterPos;
            float minDistSq = data.MinDistSqr;
            float maxDistSq = data.MaxDistSqr;
            var placeInfo = data.PlaceInfo;
            bool hasPlace = placeInfo != null && placeInfo.HasValue;
            int reqPlace = hasPlace ? placeInfo.Value : 0;
            var envInfo = data.EnvironmentId;
            bool hasEnv = envInfo != null && envInfo.HasValue;
            int reqEnv = hasEnv ? envInfo.Value : 0;
            float minCareSq = data.MinSDistToCarePos;
            var carePositions = (minCareSq > 0f) ? data.CarePositions : null;
            bool checkRayHide = needHide && AsyncBatchRaycastPool.IsReady;
            long baseKey = playerKey << 16;

            for (int c = 0; c < 4; c++)
            {
                int cid = c switch
                {
                    0 => tk.CoverId0,
                    1 => tk.CoverId1,
                    2 => tk.CoverId2,
                    _ => tk.CoverId3
                };
                if (cid < 0 || !_coverPointLookup.TryGetValue(cid, out GroupPoint gp) || gp == null)
                {
                    continue;
                }

                if (gp.IsSpotted || !gp.IsFreeById(botId)) continue;
                if (gp.ConnectionGroup != botConnGroup) continue;
                if (gp.CoverType != CoverType.Wall) continue;
                if (hasPlace && gp.PlaceId != reqPlace) continue;
                if (hasEnv && gp.IdEnvironment != reqEnv) continue;

                Vector3 gpos = gp.Position;
                Vector3 dc = gpos - centerPos;
                float dSq = dc.x * dc.x + dc.y * dc.y + dc.z * dc.z;
                if (minDistSq > 0f && dSq < minDistSq) continue;
                if (maxDistSq > 0f && dSq > maxDistSq) continue;

                if (checkRayHide)
                {
                    long rayKey = baseKey ^ (uint)cid;
                    // Require 8-core AsyncBatchRaycastPool to have positively confirmed solid cover occlusion!
                    if (!AsyncBatchRaycastPool.TryGetCachedHit(rayKey, _lastFrameCounter, maxAgeFrames: 12, out bool hasHit, out _))
                    {
                        // On-demand enqueue for next query instead of speculative per-frame spray
                        Vector3 threatPos = centerPos;
                        if (carePositions != null && carePositions.Count > 0)
                        {
                            foreach (Vector3 cp in carePositions)
                            {
                                threatPos = cp;
                                break;
                            }
                        }
                        Vector3 coverEye = gpos + new Vector3(0f, 1.45f, 0f);
                        Vector3 threatEye = threatPos + new Vector3(0f, 1.45f, 0f);
                        AsyncBatchRaycastPool.EnqueueSegment(
                            rayKey,
                            in coverEye,
                            in threatEye,
                            AsyncBatchRaycastPool.SolidOcclusionMask,
                            QueryTriggerInteraction.Ignore,
                            publishToNative: false);
                        continue;
                    }
                    if (!hasHit)
                    {
                        continue;
                    }
                }

                if (carePositions != null && carePositions.Count > 0)
                {
                    bool tooClose = false;
                    foreach (Vector3 cp in carePositions)
                    {
                        Vector3 dCare = gpos - cp;
                        if ((dCare.x * dCare.x + dCare.y * dCare.y + dCare.z * dCare.z) < minCareSq)
                        {
                            tooClose = true;
                            break;
                        }
                    }
                    if (tooClose) continue;
                }

                var navPt = gp.GetById(botId);
                if (navPt != null)
                {
                    result = navPt;
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    internal static NativeMcBotInput[] SharedBotInputBuffer => _botInputs;
    internal static IntPtr[] SharedHumanPtrBuffer => _humanPtrs;
}
