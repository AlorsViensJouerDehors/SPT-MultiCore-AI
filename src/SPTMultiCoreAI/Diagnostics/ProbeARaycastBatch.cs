using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using SPTMultiCoreAI.Core;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace SPTMultiCoreAI.Diagnostics;

internal static class ProbeARaycastBatch
{
    private struct RaySpec
    {
        public Vector3 Start;
        public Vector3 End;
        public int LayerMask;
        public QueryTriggerInteraction TriggerInteraction;
        public bool IsAiTarget;
    }

    private struct SyncRefResult
    {
        public bool Hit;
        public ulong EntityIdRaw;
        public float Distance;
        public Vector3 Point;
    }

    private static bool _running;
    private static bool _waitingForComplete;
    private static int _totalRounds;
    private static int _currentRound;
    private static int _rayCount;
    private static int _minCommandsPerJob;

    private static NativeArray<RaycastCommand> _commands;
    private static NativeArray<RaycastHit> _results;
    private static bool _buffersAllocated;
    private static JobHandle _pendingHandle;

    private static RaySpec[] _specs;
    private static SyncRefResult[] _syncBefore;
    private static StringBuilder _report;

    private static double _totalWriteMs;
    private static double _totalScheduleMs;
    private static double _totalCompleteMs;
    private static double _totalReadMs;
    private static double _totalSyncLinecastMs;
    private static int _totalRaysTested;
    private static int _totalExactMatches;
    private static int _totalMovedBetweenFrames;
    private static int _totalMismatches;
    private static int _totalAlreadyCompletedCount;
    private static int _totalColliderUnboxChecks;
    private static int _totalColliderUnboxOk;

    internal static string StatusShort { get; private set; } = "Idle";

    internal static void Start()
    {
        if (_running)
        {
            Plugin.LogSource.LogWarning("[Probe-A] Already running.");
            return;
        }

        if (!RaidContext.IsInRaid || RaidContext.MainPlayer == null)
        {
            Plugin.LogSource.LogWarning("[Probe-A] Must be in raid with valid MainPlayer.");
            ProfilerHud.NotifyToast("Probe-A: enter raid first");
            return;
        }

        if (!Il2CppLayoutVerifier.IsRaycastLayoutVerified)
        {
            StatusShort = "BLOCKED(Layout)";
            Plugin.LogSource.LogError("[Probe-A] Aborted: Il2CppLayoutVerifier reported Raycast struct layout mismatch!");
            ProfilerHud.NotifyToast("Probe-A BLOCKED: layout mismatch!");
            return;
        }

        _rayCount = Math.Clamp(ModConfig.ProbeARayCount.Value, 32, 1024);
        _totalRounds = Math.Clamp(ModConfig.ProbeARounds.Value, 1, 20);
        _minCommandsPerJob = Math.Clamp(ModConfig.ProbeAMinCommandsPerJob.Value, 1, 64);
        _currentRound = 0;
        _waitingForComplete = false;

        _totalWriteMs = 0;
        _totalScheduleMs = 0;
        _totalCompleteMs = 0;
        _totalReadMs = 0;
        _totalSyncLinecastMs = 0;
        _totalRaysTested = 0;
        _totalExactMatches = 0;
        _totalMovedBetweenFrames = 0;
        _totalMismatches = 0;
        _totalAlreadyCompletedCount = 0;
        _totalColliderUnboxChecks = 0;
        _totalColliderUnboxOk = 0;

        _specs = new RaySpec[_rayCount];
        _syncBefore = new SyncRefResult[_rayCount];
        _report = new StringBuilder(4096);
        _report.AppendLine("# M0 Probe-A: Unity 6 `RaycastCommand.ScheduleBatch` + `unsafe m_Buffer` Verification");
        _report.AppendLine();
        _report.AppendLine($"- **Timestamp**: `{DateTime.Now:yyyy-MM-dd HH:mm:ss}` | **Scene**: `{RaidContext.ActiveSceneName}` | **Alive AI**: `{RaidContext.AliveAiCount}`");
        _report.AppendLine($"- **Config**: `Rays={_rayCount}`, `Rounds={_totalRounds}`, `MinCommandsPerJob={_minCommandsPerJob}`, `Allocator=Persistent`");
        _report.AppendLine($"- **Layout Verifier**: `{Il2CppLayoutVerifier.SummaryReport.Replace('\n', ' ').Replace("\r", "")}`");
        _report.AppendLine();

        try
        {
            _commands = new NativeArray<RaycastCommand>(_rayCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _results = new NativeArray<RaycastHit>(_rayCount, Allocator.Persistent, NativeArrayOptions.ClearMemory);
            _buffersAllocated = true;

            unsafe
            {
                if (_commands.m_Buffer == null || _results.m_Buffer == null)
                {
                    throw new InvalidOperationException("NativeArray.m_Buffer returned null pointer!");
                }
            }

            _running = true;
            StatusShort = $"Running 0/{_totalRounds}";
            Plugin.LogSource.LogInfo($"[Probe-A] Started: {_rayCount} rays x {_totalRounds} rounds (Persistent unsafe m_Buffer).");
            ProfilerHud.NotifyToast($"Probe-A started ({_rayCount} rays x {_totalRounds} rounds)");
        }
        catch (Exception ex)
        {
            StatusShort = "FAIL(Alloc)";
            Plugin.LogSource.LogError($"[Probe-A] Allocation failed: {ex}");
            ProfilerHud.NotifyToast($"Probe-A FAIL: {ex.Message}");
            CleanupBuffers();
        }
    }

    internal static void Tick()
    {
        if (!_running)
        {
            return;
        }

        if (!RaidContext.IsInRaid || RaidContext.MainPlayer == null)
        {
            AbortAndDispose("Left raid during Probe-A");
            return;
        }

        try
        {
            if (_waitingForComplete)
            {
                CompleteAndVerifyCurrentRound();
                _waitingForComplete = false;
                _currentRound++;

                if (_currentRound >= _totalRounds)
                {
                    FinishAndSaveReport();
                    return;
                }
            }

            ScheduleNextRound();
            _waitingForComplete = true;
            StatusShort = $"Running {_currentRound + 1}/{_totalRounds}";
        }
        catch (Exception ex)
        {
            StatusShort = "FAIL(Runtime)";
            Plugin.LogSource.LogError($"[Probe-A] Runtime exception on round {_currentRound + 1}: {ex}");
            _report?.AppendLine($"\n> **ERROR** on round {_currentRound + 1}: `{ex}`");
            ProfilerReportWriter.WriteMarkdownReport("probe_a_raycast_error", _report?.ToString() ?? ex.ToString());
            ProfilerHud.NotifyToast($"Probe-A ERROR: {ex.Message}");
            AbortAndDispose("Exception");
        }
    }

    private static unsafe void ScheduleNextRound()
    {
        int lookMask = ResolveEftLookMask();
        Vector3 origin = RaidContext.MainPlayer.Position + new Vector3(0f, 1.55f, 0f);
        BuildTestRays(origin, lookMask, _currentRound);

        PhysicsScene defaultScene = Physics.defaultPhysicsScene;
        NativePhysicsScene nativeScene = Unsafe.As<PhysicsScene, NativePhysicsScene>(ref defaultScene);

        long t0 = Stopwatch.GetTimestamp();
        NativeRaycastCommand* cmdPtr = (NativeRaycastCommand*)_commands.m_Buffer;

        for (int i = 0; i < _rayCount; i++)
        {
            ref RaySpec spec = ref _specs[i];
            Vector3 delta = spec.End - spec.Start;
            float dist = delta.magnitude;
            Vector3 dir = dist > 1e-5f ? (delta / dist) : Vector3.forward;
            if (dist < 1e-5f) dist = 1e-5f;

            cmdPtr[i] = new NativeRaycastCommand
            {
                From = spec.Start,
                Direction = dir,
                PhysicsScene = nativeScene,
                Distance = dist,
                QueryParameters = new NativeQueryParameters
                {
                    LayerMask = spec.LayerMask,
                    HitMultipleFaces = 0,
                    HitTriggers = spec.TriggerInteraction,
                    HitBackfaces = 0
                }
            };
        }
        long t1 = Stopwatch.GetTimestamp();

        _pendingHandle = RaycastCommand.ScheduleBatch(_commands, _results, _minCommandsPerJob, default);
        JobHandle.ScheduleBatchedJobs();
        long t2 = Stopwatch.GetTimestamp();

        // Synchronous Linecast baseline captured on schedule frame
        for (int i = 0; i < _rayCount; i++)
        {
            ref RaySpec spec = ref _specs[i];
            bool hit = Physics.Linecast(spec.Start, spec.End, out RaycastHit syncHit, spec.LayerMask, spec.TriggerInteraction);
            _syncBefore[i] = new SyncRefResult
            {
                Hit = hit,
                EntityIdRaw = hit ? syncHit.m_Collider.m_rawData : 0UL,
                Distance = hit ? syncHit.m_Distance : 0f,
                Point = hit ? syncHit.m_Point : Vector3.zero
            };
        }
        long t3 = Stopwatch.GetTimestamp();

        double ticksToMs = 1000.0 / Stopwatch.Frequency;
        double writeMs = (t1 - t0) * ticksToMs;
        double schedMs = (t2 - t1) * ticksToMs;
        double syncMs = (t3 - t2) * ticksToMs;

        _totalWriteMs += writeMs;
        _totalScheduleMs += schedMs;
        _totalSyncLinecastMs += syncMs;

        _report.AppendLine($"### Round {_currentRound + 1} (LookMask=`0x{lookMask:X}`)");
        _report.AppendLine($"- Schedule Frame: `UnsafeWrite={writeMs:F3}ms`, `ScheduleBatch+Kick={schedMs:F3}ms`, `SyncLinecast({_rayCount})={syncMs:F3}ms`");
    }

    private static unsafe void CompleteAndVerifyCurrentRound()
    {
        bool alreadyDone = _pendingHandle.IsCompleted;
        if (alreadyDone) _totalAlreadyCompletedCount++;

        long t0 = Stopwatch.GetTimestamp();
        _pendingHandle.Complete();
        long t1 = Stopwatch.GetTimestamp();

        NativeRaycastHit* hitPtr = (NativeRaycastHit*)_results.m_Buffer;
        int exactMatches = 0;
        int movedBetweenFrames = 0;
        int mismatches = 0;
        int hitCount = 0;
        int unboxSampled = 0;

        for (int i = 0; i < _rayCount; i++)
        {
            NativeRaycastHit batchHit = hitPtr[i];
            bool batchHasHit = batchHit.ColliderEntityId.IsValid;
            if (batchHasHit) hitCount++;

            ref SyncRefResult before = ref _syncBefore[i];
            bool matchesBefore = IsResultEqual(batchHasHit, batchHit, before);

            if (matchesBefore)
            {
                exactMatches++;
            }
            else
            {
                // Re-check sync Linecast on completion frame to distinguish dynamic motion from real mismatch
                ref RaySpec spec = ref _specs[i];
                bool afterHit = Physics.Linecast(spec.Start, spec.End, out RaycastHit syncAfterHit, spec.LayerMask, spec.TriggerInteraction);
                var after = new SyncRefResult
                {
                    Hit = afterHit,
                    EntityIdRaw = afterHit ? syncAfterHit.m_Collider.m_rawData : 0UL,
                    Distance = afterHit ? syncAfterHit.m_Distance : 0f,
                    Point = afterHit ? syncAfterHit.m_Point : Vector3.zero
                };

                if (IsResultEqual(batchHasHit, batchHit, after) || before.Hit != after.Hit || before.EntityIdRaw != after.EntityIdRaw)
                {
                    movedBetweenFrames++;
                }
                else
                {
                    mismatches++;
                    if (mismatches <= 3)
                    {
                        _report.AppendLine($"  - `[MISMATCH #{mismatches}]` ray={i} aiTarget={spec.IsAiTarget} trig={spec.TriggerInteraction} | Batch(hit={batchHasHit}, eid={batchHit.ColliderEntityId.RawData}, dist={batchHit.Distance:F3}) vs Sync(hit={before.Hit}, eid={before.EntityIdRaw}, dist={before.Distance:F3})");
                    }
                }
            }

            // Sample-verify Collider resolution from raw NativeRaycastHit -> UnityEngine.RaycastHit
            if (batchHasHit && unboxSampled < 8)
            {
                unboxSampled++;
                _totalColliderUnboxChecks++;
                RaycastHit managedHit = Unsafe.As<NativeRaycastHit, RaycastHit>(ref batchHit);
                var col = managedHit.collider;
                if (col != null)
                {
                    _totalColliderUnboxOk++;
                }
            }
        }
        long t2 = Stopwatch.GetTimestamp();

        double ticksToMs = 1000.0 / Stopwatch.Frequency;
        double completeMs = (t1 - t0) * ticksToMs;
        double readMs = (t2 - t1) * ticksToMs;

        _totalCompleteMs += completeMs;
        _totalReadMs += readMs;
        _totalRaysTested += _rayCount;
        _totalExactMatches += exactMatches;
        _totalMovedBetweenFrames += movedBetweenFrames;
        _totalMismatches += mismatches;

        _report.AppendLine($"- Complete Frame (N+1): `AlreadyCompleted={alreadyDone}`, `CompleteWait={completeMs:F3}ms`, `UnsafeRead+Check={readMs:F3}ms`, `Hits={hitCount}/{_rayCount}`, `ExactMatch={exactMatches}`, `MovedDynamic={movedBetweenFrames}`, `RealMismatch={mismatches}`");
    }

    private static bool IsResultEqual(bool batchHasHit, in NativeRaycastHit batchHit, in SyncRefResult syncRef)
    {
        if (batchHasHit != syncRef.Hit) return false;
        if (!batchHasHit) return true;
        if (batchHit.ColliderEntityId.RawData != syncRef.EntityIdRaw) return false;
        if (Math.Abs(batchHit.Distance - syncRef.Distance) > 0.02f) return false;
        if ((batchHit.Point - syncRef.Point).sqrMagnitude > 0.0025f) return false; // 5cm tolerance
        return true;
    }

    private static void BuildTestRays(Vector3 origin, int lookMask, int round)
    {
        var alive = RaidContext.GameWorld?.AllAlivePlayersList;
        int idx = 0;

        // First: up to 64 rays aimed directly at live AI torsos/heads (mix Ignore & Collide triggers)
        if (alive != null)
        {
            for (int i = 0; i < alive.Count && idx < Math.Min(64, _rayCount / 2); i++)
            {
                var p = alive[i];
                if (p == null || !p.IsAI) continue;

                Vector3 target = p.Position + new Vector3(0f, 1.35f, 0f);
                _specs[idx++] = new RaySpec
                {
                    Start = origin,
                    End = target,
                    LayerMask = lookMask,
                    TriggerInteraction = (idx % 2 == 0) ? QueryTriggerInteraction.Collide : QueryTriggerInteraction.Ignore,
                    IsAiTarget = true
                };
            }
        }

        // Remaining rays: deterministic 360-degree + pitch hemisphere sweep against world geometry
        int rem = _rayCount - idx;
        float angleOffset = round * 0.17f;
        for (int k = 0; k < rem; k++)
        {
            float t = (float)k / Math.Max(1, rem);
            float yaw = (t * Mathf.PI * 2f * 7f) + angleOffset;
            float pitch = Mathf.Lerp(-0.35f, 0.35f, (k % 11) / 10f);
            float dist = 15f + (k % 9) * 14f; // 15m .. 127m

            float cp = Mathf.Cos(pitch);
            Vector3 dir = new Vector3(Mathf.Cos(yaw) * cp, Mathf.Sin(pitch), Mathf.Sin(yaw) * cp);
            _specs[idx++] = new RaySpec
            {
                Start = origin,
                End = origin + dir * dist,
                LayerMask = lookMask,
                TriggerInteraction = (k % 3 == 0) ? QueryTriggerInteraction.Collide : QueryTriggerInteraction.Ignore,
                IsAiTarget = false
            };
        }
    }

    private static int ResolveEftLookMask()
    {
        try
        {
            var alive = RaidContext.GameWorld?.AllAlivePlayersList;
            if (alive != null)
            {
                for (int i = 0; i < alive.Count; i++)
                {
                    var p = alive[i];
                    var ls = p?.AIData?.BotOwner?.LookSensor;
                    if (ls != null && ls.Mask.value != 0)
                    {
                        return ls.Mask.value;
                    }
                }
            }
        }
        catch
        {
            // Fallback below
        }

        return Physics.DefaultRaycastLayers;
    }

    private static void FinishAndSaveReport()
    {
        CleanupBuffers();
        _running = false;

        int stableRays = Math.Max(1, _totalRaysTested - _totalMovedBetweenFrames);
        double agreementPct = _totalExactMatches * 100.0 / stableRays;
        bool pass = _totalMismatches == 0 && _totalRaysTested > 0;

        double avgWrite = _totalWriteMs / _totalRounds;
        double avgSched = _totalScheduleMs / _totalRounds;
        double avgComp = _totalCompleteMs / _totalRounds;
        double avgRead = _totalReadMs / _totalRounds;
        double avgSync = _totalSyncLinecastMs / _totalRounds;
        double avgMainThreadBatch = avgWrite + avgSched + avgComp + avgRead;

        _report.AppendLine();
        _report.AppendLine("## Summary & Verdict");
        _report.AppendLine();
        _report.AppendLine($"- **VERDICT**: **`{(pass ? "PASS" : "FAIL")}`**");
        _report.AppendLine($"- **Accuracy**: `ExactMatches={_totalExactMatches}/{stableRays}` (`{agreementPct:F2}%`), `DynamicMoved={_totalMovedBetweenFrames}`, `RealMismatches={_totalMismatches}`");
        _report.AppendLine($"- **Collider Unbox Check**: `{_totalColliderUnboxOk}/{_totalColliderUnboxChecks}` valid");
        _report.AppendLine($"- **Worker Overlap**: `{_totalAlreadyCompletedCount}/{_totalRounds}` rounds already completed before N+1 `Complete()`");
        _report.AppendLine($"- **Main Thread Cost ({_rayCount} rays/round avg)**:");
        _report.AppendLine($"  - `UnsafeWrite`: `{avgWrite:F3} ms`");
        _report.AppendLine($"  - `ScheduleBatch + Kick`: `{avgSched:F3} ms`");
        _report.AppendLine($"  - `Complete Wait`: `{avgComp:F3} ms`");
        _report.AppendLine($"  - `UnsafeRead (incl. verify)`: `{avgRead:F3} ms`");
        _report.AppendLine($"  - **Batch Main-Thread Total**: **`{avgMainThreadBatch:F3} ms`** vs **Sync `Physics.Linecast`**: **`{avgSync:F3} ms`** (Speedup: **`{(avgMainThreadBatch > 0.001 ? avgSync / avgMainThreadBatch : 0):F2}x`**)");

        string path = ProfilerReportWriter.WriteMarkdownReport("probe_a_raycast", _report.ToString());
        StatusShort = pass ? $"PASS ({avgMainThreadBatch:F2} vs {avgSync:F2}ms)" : $"FAIL ({_totalMismatches} mis)";

        Plugin.LogSource.LogInfo($"[Probe-A] {StatusShort} | Exact={_totalExactMatches}/{stableRays} ({agreementPct:F2}%), Mismatch={_totalMismatches}, Report -> {path}");
        ProfilerHud.NotifyToast($"Probe-A {StatusShort}");
    }

    internal static void AbortAndDispose(string reason)
    {
        if (_running || _buffersAllocated)
        {
            Plugin.LogSource.LogInfo($"[Probe-A] Cleaning up ({reason})...");
        }

        if (_waitingForComplete)
        {
            try { _pendingHandle.Complete(); } catch { }
            _waitingForComplete = false;
        }

        CleanupBuffers();
        _running = false;
    }

    private static void CleanupBuffers()
    {
        if (!_buffersAllocated) return;
        try { if (_commands.IsCreated) _commands.Dispose(); } catch { }
        try { if (_results.IsCreated) _results.Dispose(); } catch { }
        _buffersAllocated = false;
    }
}
