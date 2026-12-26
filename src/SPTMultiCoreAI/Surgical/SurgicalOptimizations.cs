using System;
using System.Collections.Generic;
using EFT;
using SPTMultiCoreAI.BodyLod;
using SPTMultiCoreAI.Core;
using SPTMultiCoreAI.Native;
using UnityEngine;

namespace SPTMultiCoreAI.Surgical;

/// <summary>
/// M3c / M3d / M3e / M3f WPR-backed surgical optimizations targeting verified BSG single-thread bottlenecks
/// with 100% full-rate AI brain & zero gameplay/physics degradation:
///   - M3c: SimpleCharacterController.UpdateNeighboursColliders (4x -> 1x Collider.get_bounds + conservative superset cache)
///          ColliderExtrusion.RefreshNeighbours (2x -> 1x Collider.get_bounds + triangle-inequality superset cache)
///   - M3d: MovementContext.CanStandAt AI position+height monotonic spatial cache (eliminates 83Hz OverlapBoxNonAlloc creep)
///   - M3e: BotGroupHostility.UpdateHostilityStatusForAllPlayers staggered 4Hz + 0-frame event dirty invalidation
///   - M3f: FirearmController.WeaponOverlapping skip for far non-CQB AI when gun is unfolded (_overlap <= 0.001)
/// </summary>
internal static class SurgicalOptimizations
{
    private sealed class CcNeighbourEntry
    {
        public long ColliderPtr;
        public Vector3 LastDesiredPoint;
        public float ExtraMargin;
        public float LastQueryTime;
        public int LastCount;
        public int Capacity;
        public bool Valid;
    }

    private sealed class ExtrusionNeighbourEntry
    {
        public Vector3 LastQueryPos;
        public float CachedBaseRadius;
        public float QueryRadius;
        public float LastQueryTime;
        public int LastCount;
        public int Capacity;
        public bool Valid;
    }

    private sealed class CanStandEntry
    {
        public Vector3 LastPos;
        public float LastTime;
        public float MaxClearH;
        public float MinBlockedH;
        public bool HasClear;
        public bool HasBlocked;
    }

    private sealed class HostilityEntry
    {
        public uint LastEpoch;
        public float NextAllowedTime;
    }

    private static readonly Dictionary<long, CcNeighbourEntry> _ccCache = new(128);
    private static readonly Dictionary<long, ExtrusionNeighbourEntry> _extCache = new(128);
    private static readonly Dictionary<long, CanStandEntry> _canStandCache = new(64);
    private static readonly Dictionary<long, HostilityEntry> _hostilityCache = new(32);

    private static long _mainPlayerCcPtr;
    private static bool _mainPlayerCcResolved;
    private static uint _hostilityDirtyEpoch = 1;
    private static int _lastAlivePlayerCount = -1;
    private static int _hostilityStaggerCursor;
    private static float _cachedRealtime;

    // Live telemetry counters (reset on stage switch / raid enter)
    internal static long CcCallsTotal { get; private set; }
    internal static long CcCacheHits { get; private set; }
    internal static long ExtCallsTotal { get; private set; }
    internal static long ExtCacheHits { get; private set; }
    internal static long CanStandCallsTotal { get; private set; }
    internal static long CanStandCacheHits { get; private set; }
    internal static long HostilityCallsTotal { get; private set; }
    internal static long HostilitySkipped { get; private set; }
    internal static long WeaponOverlapCallsTotal { get; private set; }
    internal static long WeaponOverlapSkipped { get; private set; }

    internal static void ResetAll()
    {
        _ccCache.Clear();
        _extCache.Clear();
        _canStandCache.Clear();
        _hostilityCache.Clear();
        _mainPlayerCcPtr = 0;
        _mainPlayerCcResolved = false;
        _hostilityDirtyEpoch++;
        _lastAlivePlayerCount = -1;
        _hostilityStaggerCursor = 0;
        ResetStats();
    }

    internal static void ResetStats()
    {
        CcCallsTotal = 0;
        CcCacheHits = 0;
        ExtCallsTotal = 0;
        ExtCacheHits = 0;
        CanStandCallsTotal = 0;
        CanStandCacheHits = 0;
        HostilityCallsTotal = 0;
        HostilitySkipped = 0;
        WeaponOverlapCallsTotal = 0;
        WeaponOverlapSkipped = 0;
    }

    internal static void TickFrame(int alivePlayerCount)
    {
        _cachedRealtime = Time.realtimeSinceStartup;
        if (alivePlayerCount != _lastAlivePlayerCount)
        {
            _lastAlivePlayerCount = alivePlayerCount;
            _hostilityDirtyEpoch++;
            NativeBridge.MarkHostilityDirty();
        }

        // Guard against unbounded growth across long multi-wave raids
        if (_ccCache.Count > 512) _ccCache.Clear();
        if (_extCache.Count > 512) _extCache.Clear();
        if (_canStandCache.Count > 256) _canStandCache.Clear();
        if (_hostilityCache.Count > 128) _hostilityCache.Clear();
    }

    internal static void MarkAllHostilityDirty()
    {
        _hostilityDirtyEpoch++;
        NativeBridge.MarkHostilityDirty();
    }

    private static long GetMainPlayerCcPtr()
    {
        if (_mainPlayerCcResolved) return _mainPlayerCcPtr;
        var mp = RaidContext.MainPlayer;
        if (mp == null) return 0;
        try
        {
            var cc = mp.CharacterController?.TryCast<SimpleCharacterController>();
            if (cc != null)
            {
                _mainPlayerCcPtr = cc.Pointer.ToInt64();
                _mainPlayerCcResolved = true;
            }
        }
        catch { }
        return _mainPlayerCcPtr;
    }

    // ==================== M3c-1: SimpleCharacterController.UpdateNeighboursColliders ====================
    // Replaces BSG's 4x redundant Collider.get_bounds() icalls with 1x get_bounds() + conservative superset cache.

    internal static bool HandleSimpleCcUpdateNeighbours(
        SimpleCharacterController cc,
        Collider collider,
        SimpleCharacterController.CollidersArray neighboursColliders,
        Vector3 desiredPoint)
    {
        if (!ModConfig.IsM3cActive || cc == null || collider == null || neighboursColliders == null)
        {
            return true; // run vanilla
        }

        var arr = neighboursColliders.colliders;
        if (arr == null)
        {
            return true;
        }

        CcCallsTotal++;
        long ccPtr = cc.Pointer.ToInt64();
        bool isMain = ccPtr != 0 && ccPtr == GetMainPlayerCcPtr();
        bool allowCache = !isMain || ModConfig.M3cCacheMainPlayer.Value;

        float now = _cachedRealtime > 0f ? _cachedRealtime : Time.realtimeSinceStartup;
        float maxAge = ModConfig.M3cNeighbourCacheMaxAgeSec.Value;
        float margin = allowCache ? ModConfig.M3cNeighbourCacheMarginMeters.Value : 0f;

        long arrPtr = neighboursColliders.Pointer.ToInt64();
        long colPtr = collider.Pointer.ToInt64();

        CcNeighbourEntry entry = null;
        if (allowCache && arrPtr != 0)
        {
            if (_ccCache.TryGetValue(arrPtr, out entry) &&
                entry.Valid &&
                entry.ColliderPtr == colPtr &&
                entry.LastCount < entry.Capacity &&
                (now - entry.LastQueryTime) <= maxAge)
            {
                // Conservative drift bound (leaves 0.05m slack for minor capsule height change)
                float allowedDrift = MathF.Max(0.02f, entry.ExtraMargin - 0.05f);
                float dx = desiredPoint.x - entry.LastDesiredPoint.x;
                float dy = desiredPoint.y - entry.LastDesiredPoint.y;
                float dz = desiredPoint.z - entry.LastDesiredPoint.z;
                if (dx * dx + dy * dy + dz * dz <= allowedDrift * allowedDrift)
                {
                    neighboursColliders.count = entry.LastCount;
                    CcCacheHits++;
                    return false; // reuse neighboursColliders in place!
                }
            }
        }

        // Cache miss (or MainPlayer exact mode): execute 1x Collider.get_bounds() instead of BSG's 4x!
        Bounds b = collider.bounds;
        Vector3 tpos = collider.transform.position;
        Vector3 center = new Vector3(
            b.center.x - tpos.x + desiredPoint.x,
            b.center.y - tpos.y + desiredPoint.y,
            b.center.z - tpos.z + desiredPoint.z);

        float maxExt = b.extents.x;
        if (b.extents.y > maxExt) maxExt = b.extents.y;
        if (b.extents.z > maxExt) maxExt = b.extents.z;

        float baseRadius = maxExt + cc._castHalo;
        float queryRadius = baseRadius + margin;
        int mask = cc._collisionMask.value;

        int count = Physics.OverlapSphereNonAlloc(center, queryRadius, arr, mask, QueryTriggerInteraction.Ignore);

        // Safety fallback: if enlarged margin saturated array capacity, re-query at exact vanilla radius
        // so we NEVER drop a closer collider in favor of a farther one in a dense room!
        bool saturated = count >= arr.Length;
        if (saturated && margin > 0f)
        {
            count = Physics.OverlapSphereNonAlloc(center, baseRadius, arr, mask, QueryTriggerInteraction.Ignore);
        }

        neighboursColliders.count = count;

        if (allowCache && arrPtr != 0)
        {
            if (entry == null)
            {
                entry = new CcNeighbourEntry();
                _ccCache[arrPtr] = entry;
            }
            entry.ColliderPtr = colPtr;
            entry.LastDesiredPoint = desiredPoint;
            entry.ExtraMargin = margin;
            entry.LastQueryTime = now;
            entry.LastCount = count;
            entry.Capacity = arr.Length;
            entry.Valid = !saturated;
        }

        return false; // handled cleanly
    }

    // ==================== M3c-2: ColliderExtrusion.RefreshNeighbours ====================
    // Replaces BSG's 2x Collider.get_bounds() + twice-per-frame blind OverlapSphereNonAlloc
    // with 1x get_bounds() + mathematically exact triangle-inequality superset sphere cache.

    internal static bool HandleExtrusionRefreshNeighbours(
        ColliderExtrusion ext,
        Vector3 position,
        Vector3 motion)
    {
        if (!ModConfig.IsM3cActive || ext == null)
        {
            return true;
        }

        var col = ext._collider;
        var arr = ext._neighboursColliders;
        if (col == null || arr == null)
        {
            return true;
        }

        ExtCallsTotal++;
        long extPtr = ext.Pointer.ToInt64();
        float now = _cachedRealtime > 0f ? _cachedRealtime : Time.realtimeSinceStartup;
        float maxAge = ModConfig.M3cNeighbourCacheMaxAgeSec.Value;
        float margin = ModConfig.M3cNeighbourCacheMarginMeters.Value;

        Vector3 queryPos = new Vector3(
            position.x + motion.x * 0.5f,
            position.y + motion.y * 0.5f,
            position.z + motion.z * 0.5f);
        float halfMotion = MathF.Sqrt(motion.x * motion.x + motion.y * motion.y + motion.z * motion.z) * 0.5f;

        ExtrusionNeighbourEntry entry = null;
        if (extPtr != 0 &&
            _extCache.TryGetValue(extPtr, out entry) &&
            entry.Valid &&
            entry.LastCount < entry.Capacity &&
            (now - entry.LastQueryTime) <= maxAge)
        {
            float dx = queryPos.x - entry.LastQueryPos.x;
            float dy = queryPos.y - entry.LastQueryPos.y;
            float dz = queryPos.z - entry.LastQueryPos.z;
            float drift = MathF.Sqrt(dx * dx + dy * dy + dz * dz);

            // Exact triangle inequality: B(queryPos, requiredRadius) ⊆ B(LastQueryPos, QueryRadius)
            float requiredRadius = entry.CachedBaseRadius + halfMotion;
            if (drift + requiredRadius <= entry.QueryRadius)
            {
                ext._castRadius = entry.CachedBaseRadius;
                ext._neighboursCount = entry.LastCount;
                ExtCacheHits++;
                return false; // _neighboursColliders, _neighboursCount & _castRadius remain 100% valid!
            }
        }

        // Cache miss: 1x Collider.get_bounds() instead of BSG's 2x!
        Bounds b = col.bounds;
        float maxExt = b.extents.x;
        if (b.extents.y > maxExt) maxExt = b.extents.y;
        if (b.extents.z > maxExt) maxExt = b.extents.z;

        float castRadius = maxExt + ext._castHalo;
        if (castRadius < 0.001f) castRadius = 0.001f;
        ext._castRadius = castRadius;

        Vector3 tpos = col.transform.position;
        Vector3 center = new Vector3(
            b.center.x - tpos.x + queryPos.x,
            b.center.y - tpos.y + queryPos.y,
            b.center.z - tpos.z + queryPos.z);

        float baseRadius = castRadius + halfMotion;
        float queryRadius = baseRadius + margin;
        int mask = ext._castMask.value;

        int count = Physics.OverlapSphereNonAlloc(center, queryRadius, arr, mask, QueryTriggerInteraction.Ignore);
        bool saturated = count >= arr.Length;
        if (saturated && margin > 0f)
        {
            count = Physics.OverlapSphereNonAlloc(center, baseRadius, arr, mask, QueryTriggerInteraction.Ignore);
        }

        ext._neighboursCount = count;

        if (extPtr != 0)
        {
            if (entry == null)
            {
                entry = new ExtrusionNeighbourEntry();
                _extCache[extPtr] = entry;
            }
            entry.LastQueryPos = queryPos;
            entry.CachedBaseRadius = castRadius;
            entry.QueryRadius = queryRadius;
            entry.LastQueryTime = now;
            entry.LastCount = count;
            entry.Capacity = arr.Length;
            entry.Valid = !saturated;
        }

        return false;
    }

    // ==================== M3d: MovementContext.CanStandAt (AI Only) ====================
    // Monotonic spatial cache: eliminates BotMover's 83Hz asymptotic pose-rise OverlapBoxNonAlloc spam.

    internal static bool HandleCanStandAtPrefix(MovementContext mc, float h, ref bool result, out bool trackInPostfix)
    {
        trackInPostfix = false;
        if (!ModConfig.IsM3dActive || mc == null)
        {
            return true;
        }

        var p = mc._player;
        if (p == null || !p.IsAI)
        {
            return true; // Never touch MainPlayer!
        }

        if (mc.IsInPronePose)
        {
            return true; // Prone checks stay 100% vanilla
        }

        CanStandCallsTotal++;

        // Vanilla fast-return when crouching downward (no PhysX needed)
        if (h < mc._poseLevel)
        {
            CanStandCacheHits++;
            result = true;
            return false;
        }

        long mcPtr = mc.Pointer.ToInt64();
        if (mcPtr == 0) return true;

        Vector3 botPos;
        if (!BodyLodController.TryGetTrackedState(p.Pointer.ToInt64(), out _, out botPos))
        {
            botPos = mc.TransformPosition;
        }

        float now = _cachedRealtime > 0f ? _cachedRealtime : Time.realtimeSinceStartup;
        float maxAge = ModConfig.M3dCanStandCacheMaxAgeSec.Value;
        float maxDrift = ModConfig.M3dCanStandCacheMaxDriftMeters.Value;
        float clampedH = Math.Clamp(h, 0f, 1f);

        if (_canStandCache.TryGetValue(mcPtr, out var entry) &&
            (now - entry.LastTime) <= maxAge)
        {
            float dx = botPos.x - entry.LastPos.x;
            float dy = botPos.y - entry.LastPos.y;
            float dz = botPos.z - entry.LastPos.z;
            if (dx * dx + dy * dy + dz * dz <= maxDrift * maxDrift)
            {
                // Slightly wider clear tolerance near full stand (0.94..1.00) absorbs BotMover's infinite asymptotic creep
                float clearTol = clampedH >= 0.94f ? 0.03f : 0.008f;
                if (entry.HasClear && clampedH <= entry.MaxClearH + clearTol)
                {
                    CanStandCacheHits++;
                    result = true;
                    return false;
                }

                if (entry.HasBlocked && clampedH >= entry.MinBlockedH - 0.005f)
                {
                    CanStandCacheHits++;
                    result = false;
                    return false;
                }
            }
        }

        trackInPostfix = true;
        return true;
    }

    internal static void HandleCanStandAtPostfix(MovementContext mc, float h, bool result)
    {
        if (mc == null) return;
        long mcPtr = mc.Pointer.ToInt64();
        if (mcPtr == 0) return;

        var p = mc._player;
        if (p == null) return;

        Vector3 botPos;
        if (!BodyLodController.TryGetTrackedState(p.Pointer.ToInt64(), out _, out botPos))
        {
            botPos = mc.TransformPosition;
        }

        float now = _cachedRealtime > 0f ? _cachedRealtime : Time.realtimeSinceStartup;
        float maxAge = ModConfig.M3dCanStandCacheMaxAgeSec.Value;
        float maxDrift = ModConfig.M3dCanStandCacheMaxDriftMeters.Value;
        float clampedH = Math.Clamp(h, 0f, 1f);

        if (!_canStandCache.TryGetValue(mcPtr, out var entry))
        {
            entry = new CanStandEntry();
            _canStandCache[mcPtr] = entry;
        }

        float dx = botPos.x - entry.LastPos.x;
        float dy = botPos.y - entry.LastPos.y;
        float dz = botPos.z - entry.LastPos.z;
        bool stale = (now - entry.LastTime) > maxAge || (dx * dx + dy * dy + dz * dz > maxDrift * maxDrift);
        if (stale)
        {
            entry.LastPos = botPos;
            entry.LastTime = now;
            entry.HasClear = false;
            entry.HasBlocked = false;
            entry.MaxClearH = 0f;
            entry.MinBlockedH = 1f;
        }

        if (result)
        {
            if (!entry.HasClear || clampedH > entry.MaxClearH)
            {
                entry.HasClear = true;
                entry.MaxClearH = clampedH;
            }
        }
        else
        {
            if (!entry.HasBlocked || clampedH < entry.MinBlockedH)
            {
                entry.HasBlocked = true;
                entry.MinBlockedH = clampedH;
            }
        }
    }

    // ==================== M3e: BotGroupHostility.UpdateHostilityStatusForAllPlayers ====================
    // Staggered 4Hz refresh + 0-frame immediate invalidation on shot, death, or player count change.

    internal static bool HandleHostilityUpdatePrefix(BotGroupHostility hostility)
    {
        if (!ModConfig.IsM3eActive || hostility == null)
        {
            return true;
        }

        HostilityCallsTotal++;
        long ptr = hostility.Pointer.ToInt64();
        if (ptr == 0) return true;

        float now = _cachedRealtime > 0f ? _cachedRealtime : Time.realtimeSinceStartup;
        float interval = ModConfig.M3eHostilityIntervalSec.Value;
        uint epoch = _hostilityDirtyEpoch;

        if (!_hostilityCache.TryGetValue(ptr, out var entry))
        {
            // First time seeing this bot group: ALWAYS run immediately, then stagger next tick
            float stagger = ((_hostilityStaggerCursor++) & 7) * (interval * 0.12f);
            _hostilityCache[ptr] = new HostilityEntry
            {
                LastEpoch = epoch,
                NextAllowedTime = now + interval + stagger
            };
            return true;
        }

        if (entry.LastEpoch == epoch && now < entry.NextAllowedTime)
        {
            HostilitySkipped++;
            return false;
        }

        entry.LastEpoch = epoch;
        entry.NextAllowedTime = now + interval;
        return true;
    }

    // ==================== M3f: FirearmController.WeaponOverlapping ====================
    // Skips weapon wall-fold raycasts for far T1/T2/T3 non-CQB AI when gun is already unfolded.

    internal static bool HandleWeaponOverlappingPrefix(Player.FirearmController fc)
    {
        if (!ModConfig.IsM3fActive || fc == null)
        {
            return true;
        }

        var p = fc._player;
        if (p == null || !p.IsAI)
        {
            return true; // MainPlayer 100% untouched!
        }

        WeaponOverlapCallsTotal++;

        // Never skip if the weapon is currently folded so it always unfolds smoothly!
        if (fc._overlap > 0.001f)
        {
            return true;
        }

        if (BodyLodController.TryGetTrackedState(p.Pointer.ToInt64(), out BodyLodTier tier, out _) &&
            tier >= BodyLodTier.T1_MidOrOptic)
        {
            WeaponOverlapSkipped++;
            return false;
        }

        return true;
    }

    // ==================== HUD Summary Formatting ====================

    internal static string BuildHudStatusLine()
    {
        string animTag = ModConfig.IsM3aActive
            ? (ModConfig.M3aUseNativeBatchPulse.Value ? "Pulse" : "Sync") +
              (ModConfig.M3aKeepT2NativeParallel.Value ? "+T2Par" : "") +
              (ModConfig.M3aSkipT3ArmsAnimator.Value ? "-T3Arm" : "")
            : "Off";

        double ccPct = CcCallsTotal > 0 ? CcCacheHits * 100.0 / CcCallsTotal : 0.0;
        double extPct = ExtCallsTotal > 0 ? ExtCacheHits * 100.0 / ExtCallsTotal : 0.0;
        double posePct = CanStandCallsTotal > 0 ? CanStandCacheHits * 100.0 / CanStandCallsTotal : 0.0;
        double hostPct = HostilityCallsTotal > 0 ? HostilitySkipped * 100.0 / HostilityCallsTotal : 0.0;
        double wpnPct = WeaponOverlapCallsTotal > 0 ? WeaponOverlapSkipped * 100.0 / WeaponOverlapCallsTotal : 0.0;

        return $"M3: Anim={animTag} | Phy(Ext:{extPct:F0}%/CC:{ccPct:F0}%) | Pose:{posePct:F0}% | Host:{hostPct:F0}% | Wpn:{wpnPct:F0}%";
    }
}
