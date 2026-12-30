using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SPTMultiCoreAI.Core;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace SPTMultiCoreAI.MultiCore;

/// <summary>
/// Phase 2.3: Zero-invoke 8-core Unity Job System asynchronous batch raycast pool (`RaycastCommand.ScheduleBatch`).
/// Uses double-buffered `Allocator.Persistent` NativeArrays accessed directly via verified `m_Buffer` raw pointers
/// (52B NativeRaycastCommand / 48B NativeRaycastHit verified by `Il2CppLayoutVerifier`), avoiding all per-element
/// Il2CppInterop invoke & boxing overhead.
/// Runs across Unity's 8 Job Workers in parallel with Main Thread work (used for two-stage cover Top-4 PhysX
/// verification and mid/far perception pre-evaluation).
/// </summary>
internal static unsafe class AsyncBatchRaycastPool
{
    internal const int MaxRaysPerBatch = 256;
    private const int DefaultCoverMask = 1 << 12 | 1 << 11 | 1 << 18; // HighPolyCollider / Terrain / LowPolyCollider

    internal struct CachedRayResult
    {
        public bool HasHit;
        public float Distance;
        public int FrameId;
    }

    private sealed class BatchSlot
    {
        public NativeArray<RaycastCommand> Commands;
        public NativeArray<RaycastHit> Hits;
        public NativeRaycastCommand* CmdPtr;
        public NativeRaycastHit* HitPtr;
        public readonly long[] Keys = new long[MaxRaysPerBatch];
        public int Count;
        public int FrameId;
        public bool InFlight;
        public JobHandle Handle;
        public bool Allocated;
    }

    private static readonly BatchSlot[] _slots = { new(), new() };
    private static int _writeSlot;
    private static bool _initialized;
    private static bool _failedPermanently;

    private static readonly Dictionary<long, CachedRayResult> _results = new(MaxRaysPerBatch * 2);
    private static readonly HashSet<long> _frameEnqueuedKeys = new(MaxRaysPerBatch);

    // Live telemetry
    internal static long TotalBatchesDispatched { get; private set; }
    internal static long TotalRaysScheduled { get; private set; }
    internal static long TotalCacheHits { get; private set; }
    internal static int LastBatchRayCount { get; private set; }
    internal static bool IsReady => _initialized && !_failedPermanently;

    internal static void InitializeForRaid()
    {
        if (_failedPermanently || _initialized) return;
        if (!Il2CppLayoutVerifier.IsRaycastLayoutVerified)
        {
            Plugin.LogSource.LogWarning("[V3 BatchRay] Raycast layout unverified; 8-core batch raycast pool disabled.");
            _failedPermanently = true;
            return;
        }

        try
        {
            for (int i = 0; i < 2; i++)
            {
                var s = _slots[i];
                s.Commands = new NativeArray<RaycastCommand>(MaxRaysPerBatch, Allocator.Persistent, NativeArrayOptions.ClearMemory);
                s.Hits = new NativeArray<RaycastHit>(MaxRaysPerBatch, Allocator.Persistent, NativeArrayOptions.ClearMemory);
                s.CmdPtr = (NativeRaycastCommand*)s.Commands.m_Buffer;
                s.HitPtr = (NativeRaycastHit*)s.Hits.m_Buffer;
                s.Count = 0;
                s.InFlight = false;
                s.Allocated = s.CmdPtr != null && s.HitPtr != null;
                if (!s.Allocated)
                {
                    throw new InvalidOperationException("NativeArray.m_Buffer returned null");
                }
            }

            _writeSlot = 0;
            _results.Clear();
            _frameEnqueuedKeys.Clear();
            _initialized = true;
            Plugin.LogSource.LogInfo($"[V3 BatchRay] Initialized double-buffered 8-core RaycastCommand pool ({MaxRaysPerBatch} rays/slot, zero-invoke unsafe pointers).");
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[V3 BatchRay] Init failed (disabling pool safely): {ex.GetType().Name}: {ex.Message}");
            ShutdownAndDispose();
            _failedPermanently = true;
        }
    }

    internal static void ResetTelemetry()
    {
        TotalBatchesDispatched = 0;
        TotalRaysScheduled = 0;
        TotalCacheHits = 0;
        LastBatchRayCount = 0;
    }

    internal static void ShutdownAndDispose()
    {
        for (int i = 0; i < 2; i++)
        {
            var s = _slots[i];
            try
            {
                if (s.InFlight)
                {
                    s.Handle.Complete();
                    s.InFlight = false;
                }
            }
            catch { }

            try
            {
                if (s.Allocated)
                {
                    s.Commands.Dispose();
                    s.Hits.Dispose();
                }
            }
            catch { }

            s.CmdPtr = null;
            s.HitPtr = null;
            s.Count = 0;
            s.Allocated = false;
        }

        _results.Clear();
        _frameEnqueuedKeys.Clear();
        _initialized = false;
    }

    /// <summary>
    /// Completes the previous frame's parallel raycast batch and publishes O(1) lookup results.
    /// Call once at the start of frame before enqueueing new rays.
    /// </summary>
    internal static void CompletePreviousAndBeginFrame(int frameId)
    {
        _frameEnqueuedKeys.Clear();
        if (!_initialized) return;

        int prevIdx = _writeSlot ^ 1;
        var prev = _slots[prevIdx];
        if (prev.InFlight)
        {
            try
            {
                prev.Handle.Complete();
                int n = prev.Count;
                for (int i = 0; i < n; i++)
                {
                    ref readonly NativeRaycastHit h = ref prev.HitPtr[i];
                    bool hasHit = h.ColliderEntityId.IsValid;
                    _results[prev.Keys[i]] = new CachedRayResult
                    {
                        HasHit = hasHit,
                        Distance = hasHit ? h.Distance : -1f,
                        FrameId = prev.FrameId
                    };
                }
            }
            catch (Exception ex)
            {
                Plugin.LogSource.LogDebug($"[V3 BatchRay] Complete error: {ex.Message}");
            }
            finally
            {
                prev.InFlight = false;
                prev.Count = 0;
            }
        }

        // Prune stale cache entries periodically to keep dictionary tiny
        if ((frameId & 63) == 0 && _results.Count > MaxRaysPerBatch * 2)
        {
            _results.Clear();
        }

        var cur = _slots[_writeSlot];
        if (cur.InFlight)
        {
            try { cur.Handle.Complete(); } catch { }
            cur.InFlight = false;
        }
        cur.Count = 0;
        cur.FrameId = frameId;
    }

    internal static bool TryGetCachedHit(long key, int currentFrame, int maxAgeFrames, out bool hasHit, out float distance)
    {
        if (_results.TryGetValue(key, out var r) && (currentFrame - r.FrameId) <= maxAgeFrames)
        {
            hasHit = r.HasHit;
            distance = r.Distance;
            TotalCacheHits++;
            return true;
        }
        hasHit = false;
        distance = -1f;
        return false;
    }

    internal static bool EnqueueSegment(
        long key,
        in Vector3 from,
        in Vector3 to,
        int layerMask = DefaultCoverMask,
        QueryTriggerInteraction trigger = QueryTriggerInteraction.Ignore)
    {
        if (!_initialized || _failedPermanently) return false;
        var cur = _slots[_writeSlot];
        if (cur.Count >= MaxRaysPerBatch || !_frameEnqueuedKeys.Add(key)) return false;

        Vector3 delta = to - from;
        float distSq = delta.x * delta.x + delta.y * delta.y + delta.z * delta.z;
        if (distSq < 1e-4f || distSq > 250_000f) return false;

        float dist = MathF.Sqrt(distSq);
        float invDist = 1f / dist;

        PhysicsScene scene = Physics.defaultPhysicsScene;
        NativePhysicsScene nativeScene = Unsafe.As<PhysicsScene, NativePhysicsScene>(ref scene);

        int idx = cur.Count++;
        cur.Keys[idx] = key;
        cur.CmdPtr[idx] = new NativeRaycastCommand
        {
            From = from,
            Direction = new Vector3(delta.x * invDist, delta.y * invDist, delta.z * invDist),
            PhysicsScene = nativeScene,
            Distance = dist,
            QueryParameters = new NativeQueryParameters
            {
                LayerMask = layerMask,
                HitMultipleFaces = 0,
                HitTriggers = trigger,
                HitBackfaces = 0
            }
        };
        return true;
    }

    /// <summary>
    /// Schedules the active buffer onto Unity's 8 Job Workers and wakes workers immediately.
    /// </summary>
    internal static void DispatchCurrentBatch()
    {
        if (!_initialized || _failedPermanently) return;
        var cur = _slots[_writeSlot];
        LastBatchRayCount = cur.Count;
        if (cur.Count <= 0) return;

        try
        {
            int minPerJob = cur.Count >= 32 ? 8 : Math.Max(1, cur.Count / 4);
            // Zero mask & distance with valid unit direction on trailing unused slots so PhysX never warns
            for (int i = cur.Count; i < MaxRaysPerBatch; i++)
            {
                cur.CmdPtr[i].Direction = new Vector3(0f, -1f, 0f);
                cur.CmdPtr[i].Distance = 0f;
                cur.CmdPtr[i].QueryParameters.LayerMask = 0;
            }
            cur.Handle = RaycastCommand.ScheduleBatch(cur.Commands, cur.Hits, minPerJob, default);
            JobHandle.ScheduleBatchedJobs();
            cur.InFlight = true;

            TotalBatchesDispatched++;
            TotalRaysScheduled += cur.Count;
            _writeSlot ^= 1;
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[V3 BatchRay] ScheduleBatch failed (disabling pool safely): {ex.GetType().Name}: {ex.Message}");
            cur.InFlight = false;
            cur.Count = 0;
            _failedPermanently = true;
        }
    }
}
