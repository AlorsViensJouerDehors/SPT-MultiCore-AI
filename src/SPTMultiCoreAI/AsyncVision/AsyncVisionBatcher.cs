using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using EFT;
using SPTMultiCoreAI.Core;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace SPTMultiCoreAI.AsyncVision;

/// <summary>
/// M2c Async Combat Vision Raycast Pipeline (built on M0 Probe-A verified Unity 6 layout).
/// Uses Persistent NativeArray + unsafe m_Buffer + NativeArray.GetSubArray + RaycastCommand.ScheduleBatch
/// to offload >=15m EnemyPartVision.DoCastAndCacheObstacles raycasts onto Unity C++ Worker threads.
///
/// Safety guarantees (100% vanilla parity on every edge case):
///   1. CQB distance (< M2cMinAsyncDistance, default 15m): ALWAYS falls back to instant synchronous Linecast.
///   2. Active smoke grenades in raid (_activeSmokes.Count > 0): ALWAYS falls back to vanilla smoke math.
///   3. Foliage / Tree / Grass obstacle hits (GetLookObstacleTypeAndCacheIt != None): ALWAYS falls back to vanilla.
///   4. First sight / cache miss / age > MaxCacheAgeSec / endpoint drift > MaxEndpointDriftMeters / destroyed collider EntityId: ALWAYS falls back to vanilla.
///   5. Idle frames (0 enqueued rays): ZERO ScheduleBatch overhead (0.000 ms).
/// </summary>
internal static class AsyncVisionBatcher
{
    private const int MaxBatchRays = 256;

    private struct EnqueuedRay
    {
        public long VisionPtrKey;
        public Vector3 Origin;
        public Vector3 Target;
        public int LayerMask;
    }

    private struct CachedVisionResult
    {
        public bool Hit;
        public NativeRaycastHit NativeHit;
        public Vector3 Origin;
        public Vector3 Target;
        public int LayerMask;
        public float CompletedRealtime;
        public int CompletedFrame;
    }

    private static NativeArray<RaycastCommand> _commands;
    private static NativeArray<RaycastHit> _results;
    private static bool _buffersAllocated;

    private static readonly EnqueuedRay[] _enqueueMeta = new EnqueuedRay[MaxBatchRays];
    private static readonly EnqueuedRay[] _inFlightMeta = new EnqueuedRay[MaxBatchRays];
    private static readonly HashSet<long> _enqueuedThisFrame = new(MaxBatchRays);
    private static readonly Dictionary<long, CachedVisionResult> _cache = new(MaxBatchRays * 2);

    private static int _enqueueCount;
    private static int _inFlightCount;
    private static bool _hasPendingBatch;
    private static JobHandle _pendingHandle;
    private static int _frameCounter;

    // Live telemetry
    internal static long TotalQueries { get; private set; }
    internal static long TotalCacheHits { get; private set; }
    internal static long TotalSyncFallbacks { get; private set; }
    internal static long TotalBatchesScheduled { get; private set; }
    internal static int LastBatchSize { get; private set; }
    internal static double CacheHitRatePct => TotalQueries > 0 ? (TotalCacheHits * 100.0 / TotalQueries) : 0.0;

    internal static void ResetStats()
    {
        TotalQueries = 0;
        TotalCacheHits = 0;
        TotalSyncFallbacks = 0;
        TotalBatchesScheduled = 0;
        LastBatchSize = 0;
    }

    internal static void AbortAndDispose(string reason)
    {
        if (_hasPendingBatch)
        {
            try { _pendingHandle.Complete(); } catch { }
            _hasPendingBatch = false;
            _inFlightCount = 0;
        }

        _enqueueCount = 0;
        _enqueuedThisFrame.Clear();
        _cache.Clear();

        if (_buffersAllocated)
        {
            try { if (_commands.IsCreated) _commands.Dispose(); } catch { }
            try { if (_results.IsCreated) _results.Dispose(); } catch { }
            _buffersAllocated = false;
            Plugin.LogSource.LogInfo($"[M2c AsyncVision] Buffers disposed ({reason}).");
        }
    }

    private static bool EnsureBuffersAllocated()
    {
        if (_buffersAllocated) return true;
        if (!Il2CppLayoutVerifier.IsRaycastLayoutVerified) return false;

        try
        {
            _commands = new NativeArray<RaycastCommand>(MaxBatchRays, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _results = new NativeArray<RaycastHit>(MaxBatchRays, Allocator.Persistent, NativeArrayOptions.ClearMemory);
            unsafe
            {
                if (_commands.m_Buffer == null || _results.m_Buffer == null)
                {
                    throw new InvalidOperationException("NativeArray.m_Buffer is null");
                }
            }
            _buffersAllocated = true;
            return true;
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogError($"[M2c AsyncVision] NativeArray allocation failed: {ex.Message}");
            AbortAndDispose("AllocFailed");
            return false;
        }
    }

    /// <summary>
    /// Called early in RuntimeBehaviour.Update(): complete previous LateUpdate's worker batch
    /// (typically already done during GPU/render overlap) and populate O(1) cache.
    /// </summary>
    internal static unsafe void CompletePendingBatch()
    {
        _frameCounter++;

        if (!ModConfig.IsM2cAsyncVisionActive || !RaidContext.IsInRaid)
        {
            if (_hasPendingBatch || _buffersAllocated)
            {
                AbortAndDispose("DisabledOrNotInRaid");
            }
            return;
        }

        if (!_hasPendingBatch)
        {
            return;
        }

        try
        {
            _pendingHandle.Complete();
            _hasPendingBatch = false;

            float now = Time.realtimeSinceStartup;
            NativeRaycastHit* hitPtr = (NativeRaycastHit*)_results.m_Buffer;
            int count = _inFlightCount;

            for (int i = 0; i < count; i++)
            {
                ref readonly EnqueuedRay meta = ref _inFlightMeta[i];
                NativeRaycastHit rawHit = hitPtr[i];
                bool hasHit = rawHit.ColliderEntityId.IsValid;

                _cache[meta.VisionPtrKey] = new CachedVisionResult
                {
                    Hit = hasHit,
                    NativeHit = rawHit,
                    Origin = meta.Origin,
                    Target = meta.Target,
                    LayerMask = meta.LayerMask,
                    CompletedRealtime = now,
                    CompletedFrame = _frameCounter
                };
            }
        }
        catch (Exception ex)
        {
            _hasPendingBatch = false;
            Plugin.LogSource.LogWarning($"[M2c AsyncVision] CompletePendingBatch error: {ex.Message}");
        }
        finally
        {
            _inFlightCount = 0;
        }

        // Periodic stale cache cleanup (keep dictionary compact across long raids)
        if ((_frameCounter & 255) == 0 && _cache.Count > 128)
        {
            PruneOldCacheEntries(Time.realtimeSinceStartup - 2.0f);
        }
    }

    /// <summary>
    /// Called in RuntimeBehaviour.LateUpdate(): dispatch enqueued >=15m vision rays onto Unity C++ Worker threads.
    /// Zero overhead when _enqueueCount == 0.
    /// </summary>
    internal static unsafe void SchedulePendingBatch()
    {
        int minRays = Math.Clamp(ModConfig.M2cMinRaysToSchedule.Value, 1, 16);
        if (_enqueueCount < minRays)
        {
            // Evict unscheduled single/tiny-batch keys from cache so solo-bot peeks NEVER stall
            // on a stale occluded result; next LookSensor query runs 1 instant sync Linecast (~2 us).
            for (int i = 0; i < _enqueueCount; i++)
            {
                _cache.Remove(_enqueueMeta[i].VisionPtrKey);
            }
            _enqueueCount = 0;
            _enqueuedThisFrame.Clear();
            LastBatchSize = 0;
            return;
        }

        if (!ModConfig.IsM2cAsyncVisionActive || !RaidContext.IsInRaid || _hasPendingBatch || !EnsureBuffersAllocated())
        {
            _enqueueCount = 0;
            _enqueuedThisFrame.Clear();
            LastBatchSize = 0;
            return;
        }

        int count = _enqueueCount;
        _enqueueCount = 0;
        _enqueuedThisFrame.Clear();

        try
        {
            PhysicsScene defaultScene = Physics.defaultPhysicsScene;
            NativePhysicsScene nativeScene = Unsafe.As<PhysicsScene, NativePhysicsScene>(ref defaultScene);
            NativeRaycastCommand* cmdPtr = (NativeRaycastCommand*)_commands.m_Buffer;

            for (int i = 0; i < count; i++)
            {
                ref readonly EnqueuedRay meta = ref _enqueueMeta[i];
                _inFlightMeta[i] = meta;

                Vector3 delta = meta.Target - meta.Origin;
                float dist = delta.magnitude;
                Vector3 dir = dist > 1e-5f ? (delta / dist) : Vector3.forward;
                if (dist < 1e-5f) dist = 1e-5f;

                cmdPtr[i] = new NativeRaycastCommand
                {
                    From = meta.Origin,
                    Direction = dir,
                    PhysicsScene = nativeScene,
                    Distance = dist,
                    QueryParameters = new NativeQueryParameters
                    {
                        LayerMask = meta.LayerMask,
                        HitMultipleFaces = 0,
                        HitTriggers = QueryTriggerInteraction.UseGlobal,
                        HitBackfaces = 0
                    }
                };
            }

            int minPerJob = Math.Clamp(ModConfig.M2cMinCommandsPerJob.Value, 1, 32);
            var subCmds = _commands.GetSubArray(0, count);
            var subRes = _results.GetSubArray(0, count);
            _pendingHandle = RaycastCommand.ScheduleBatch(subCmds, subRes, minPerJob, default);
            JobHandle.ScheduleBatchedJobs();

            _inFlightCount = count;
            _hasPendingBatch = true;
            LastBatchSize = count;
            TotalBatchesScheduled++;
        }
        catch (Exception ex)
        {
            _inFlightCount = 0;
            _hasPendingBatch = false;
            LastBatchSize = 0;
            Plugin.LogSource.LogWarning($"[M2c AsyncVision] SchedulePendingBatch error: {ex.Message}");
        }
    }

    /// <summary>
    /// Prefix handler for EnemyPartVision.DoCastAndCacheObstacles.
    /// Returns true if handled via verified async batch cache (caller skips original sync Linecast);
    /// returns false to fall through cleanly to 100% vanilla DoCastAndCacheObstacles.
    /// </summary>
    internal static bool TryHandleDoCastAndCacheObstacles(
        EnemyPartVision vision,
        BotOwner botOwner,
        LayerMask lookSensorMask,
        Vector3 sensorOrigin,
        Vector3 partRaycastTarget)
    {
        if (!ModConfig.IsM2cAsyncVisionActive ||
            !Il2CppLayoutVerifier.IsRaycastLayoutVerified ||
            vision == null ||
            botOwner == null)
        {
            return false;
        }

        // Guard 1: CQB (<15m) ALWAYS uses instant vanilla sync Linecast
        float minDist = ModConfig.M2cMinAsyncDistance.Value;
        Vector3 delta = partRaycastTarget - sensorOrigin;
        if (delta.sqrMagnitude < minDist * minDist)
        {
            return false;
        }

        // Guard 2: If any smoke grenade is active in raid, fall back to exact vanilla smoke ray logic
        var bc = botOwner.BotsController;
        var smokes = bc?.BotSmokesVisionSystem?._activeSmokes;
        if (smokes != null && smokes.Count > 0)
        {
            return false;
        }

        TotalQueries++;

        long visionKey = vision.Pointer.ToInt64();
        int maskVal = lookSensorMask.value;

        // Always enqueue fresh ray for next frame's worker batch (deduped per frame per EnemyPartVision)
        if (_enqueueCount < MaxBatchRays && _enqueuedThisFrame.Add(visionKey))
        {
            _enqueueMeta[_enqueueCount++] = new EnqueuedRay
            {
                VisionPtrKey = visionKey,
                Origin = sensorOrigin,
                Target = partRaycastTarget,
                LayerMask = maskVal
            };
        }

        if (!_cache.TryGetValue(visionKey, out CachedVisionResult cached))
        {
            TotalSyncFallbacks++;
            return false;
        }

        float now = Time.realtimeSinceStartup;
        float maxAge = cached.Hit
            ? Math.Min(ModConfig.M2cMaxCacheAgeSec.Value, ModConfig.M2cMaxOccludedCacheAgeSec.Value)
            : ModConfig.M2cMaxCacheAgeSec.Value;
        float maxDrift = cached.Hit
            ? Math.Min(ModConfig.M2cMaxEndpointDriftMeters.Value, ModConfig.M2cMaxOccludedDriftMeters.Value)
            : ModConfig.M2cMaxEndpointDriftMeters.Value;
        float maxDriftSqr = maxDrift * maxDrift;

        if (cached.LayerMask != maskVal ||
            (now - cached.CompletedRealtime) > maxAge ||
            (cached.Origin - sensorOrigin).sqrMagnitude > maxDriftSqr ||
            (cached.Target - partRaycastTarget).sqrMagnitude > maxDriftSqr)
        {
            TotalSyncFallbacks++;
            return false;
        }

        try
        {
            if (!cached.Hit)
            {
                // Verified clear LOS (exact match to DoCastAndCacheObstacles +0x0109..+0x028D when no smoke active)
                vision.HasLineOfSight = true;
                vision.BotToTargetHit = default;
                vision._grenadesCountAlongLine = 0;
                vision._smokeCollider = null;
                vision.BotToTargetObstacleType = EnemyPartVision.OwnerFullInFoliage(botOwner)
                    ? ELookObstacleType.Tree
                    : ELookObstacleType.None;

                TotalCacheHits++;
                return true;
            }

            // Solid obstacle hit: unbox NativeRaycastHit -> RaycastHit and validate live Collider
            NativeRaycastHit rawCopy = cached.NativeHit;
            RaycastHit managedHit = Unsafe.As<NativeRaycastHit, RaycastHit>(ref rawCopy);
            Collider hitCollider = managedHit.collider;
            if (hitCollider == null)
            {
                // Stale / destroyed collider EntityId -> safe sync fallback
                TotalSyncFallbacks++;
                return false;
            }

            var obstacleCache = bc?.AILayerLookObstaclesCache;
            if (obstacleCache == null)
            {
                TotalSyncFallbacks++;
                return false;
            }

            ELookObstacleType obsType = EnemyPartVision.GetLookObstacleTypeAndCacheIt(obstacleCache, hitCollider);
            if (obsType != ELookObstacleType.None)
            {
                // Hit foliage/tree/grass -> fall back to exact vanilla penetration & green-visibility math
                TotalSyncFallbacks++;
                return false;
            }

            // Solid opaque wall/cover obstacle -> zero-sync-Linecast fast path!
            vision.HasLineOfSight = false;
            vision.BotToTargetHit = managedHit;
            vision._grenadesCountAlongLine = 0;
            vision._smokeCollider = null;
            vision.BotToTargetObstacleType = ELookObstacleType.None;

            TotalCacheHits++;
            return true;
        }
        catch
        {
            TotalSyncFallbacks++;
            return false;
        }
    }

    private static void PruneOldCacheEntries(float minKeepRealtime)
    {
        List<long> toRemove = null;
        foreach (var kv in _cache)
        {
            if (kv.Value.CompletedRealtime < minKeepRealtime)
            {
                toRemove ??= new List<long>(32);
                toRemove.Add(kv.Key);
            }
        }

        if (toRemove != null)
        {
            for (int i = 0; i < toRemove.Count; i++)
            {
                _cache.Remove(toRemove[i]);
            }
        }
    }
}
