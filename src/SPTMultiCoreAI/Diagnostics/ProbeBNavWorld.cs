using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SPTMultiCoreAI.Core;
using Unity.AI.Navigation.LowLevel;
using Unity.Collections;
using UnityEngine;
using UnityEngine.AI;

namespace SPTMultiCoreAI.Diagnostics;

internal static class ProbeBNavWorld
{
    private enum ProbeBMode
    {
        None = 0,
        MainThreadTimeSliced = 1,
        OffThreadTask = 2
    }

    private static ProbeBMode _mode = ProbeBMode.None;
    private static NavWorld _world;
    private static NavQueryBuffer _queryBuffer;
    private static bool _bufferAllocated;

    private static Vector3 _startPos;
    private static Vector3 _endPos;
    private static int _framesStepped;
    private static int _totalNodesVisited;
    private static double _accumMainStepMs;
    private static NavQueryStatus _lastStatus;
    private static StringBuilder _report;

    // Off-thread state (Probe-B2)
    private static Task<OffThreadResult> _offThreadTask;
    private static int _mainThreadId;

    private struct OffThreadResult
    {
        public bool Success;
        public int WorkerThreadId;
        public NavQueryStatus FinalStatus;
        public int NodesVisited;
        public int PathPolyCount;
        public bool PortalOk;
        public Vector3 PortalLeft;
        public Vector3 PortalRight;
        public double ElapsedMs;
        public string Error;
    }

    internal static bool MainThreadPassed { get; private set; }
    internal static string StatusShort { get; private set; } = "Idle";

    internal static void StartMainThreadProbe()
    {
        if (_mode != ProbeBMode.None)
        {
            Plugin.LogSource.LogWarning("[Probe-B] A NavWorld probe is already running.");
            return;
        }

        if (!RaidContext.IsInRaid || RaidContext.MainPlayer == null)
        {
            Plugin.LogSource.LogWarning("[Probe-B] Must be in raid with valid MainPlayer.");
            ProfilerHud.NotifyToast("Probe-B: enter raid first");
            return;
        }

        _report = new StringBuilder(2048);
        _report.AppendLine("# M0 Probe-B1: Unity 6 `NavWorld` + `NavQueryBuffer` (Main-Thread Time-Sliced icall Verification)");
        _report.AppendLine();
        _report.AppendLine($"- **Timestamp**: `{DateTime.Now:yyyy-MM-dd HH:mm:ss}` | **Scene**: `{RaidContext.ActiveSceneName}` | **Alive AI**: `{RaidContext.AliveAiCount}`");
        _report.AppendLine($"- **NavNode Layout Verified (8B)**: `{Il2CppLayoutVerifier.IsNavNodeLayoutVerified}`");
        _report.AppendLine();

        PickTestEndpoints(out _startPos, out _endPos, out string targetDesc);
        _report.AppendLine($"- **Endpoints**: Start=`{_startPos}` -> End=`{_endPos}` ({targetDesc}, StraightDist=`{Vector3.Distance(_startPos, _endPos):F1}m`)");

        try
        {
            // Step 1: GetDefaultWorld
            long t0 = Stopwatch.GetTimestamp();
            _world = NavWorld.GetDefaultWorld();
            bool validWorld = _world.IsValid();
            _report.AppendLine($"- **Step 1 `NavWorld.GetDefaultWorld()`**: `IsValid={validWorld}`, `navMeshPtr=0x{_world.navMeshPtr.ToInt64():X}`, `uniqueId={_world.uniqueId}`");
            if (!validWorld || _world.navMeshPtr == IntPtr.Zero)
            {
                FailAndSave("Step 1: NavWorld.GetDefaultWorld returned invalid world", "FAIL(NoWorld)");
                return;
            }

            // Step 2: Allocate NavQueryBuffer
            _queryBuffer = new NavQueryBuffer(_world, Allocator.Persistent, 1024);
            _bufferAllocated = true;
            _report.AppendLine($"- **Step 2 `new NavQueryBuffer(1024)`**: `isNull={_queryBuffer.isNull}`, `queryPtr=0x{_queryBuffer.navMeshQueryPtr.ToInt64():X}`");
            if (_queryBuffer.isNull || _queryBuffer.navMeshQueryPtr == IntPtr.Zero)
            {
                FailAndSave("Step 2: NavQueryBuffer allocation returned null pointer", "FAIL(NoQueryBuf)");
                return;
            }

            // Step 3: MapLocation start & end
            Vector3 extents = new Vector3(4f, 6f, 4f);
            NavLocation startLoc = NavWorld.MapLocation(_queryBuffer.navMeshQueryPtr, _startPos, extents, 0, -1);
            NavLocation endLoc = NavWorld.MapLocation(_queryBuffer.navMeshQueryPtr, _endPos, extents, 0, -1);
            _report.AppendLine($"- **Step 3 `MapLocation`**: StartPoly=`0x{startLoc.node.m_PolyRef:X}` (Null={startLoc.node.IsNull()}), EndPoly=`0x{endLoc.node.m_PolyRef:X}` (Null={endLoc.node.IsNull()})");
            if (startLoc.node.IsNull() || endLoc.node.IsNull())
            {
                FailAndSave("Step 3: MapLocation failed to project start or end onto NavMesh", "FAIL(MapLoc)");
                return;
            }

            // Step 4: BeginFindPath
            unsafe
            {
                _lastStatus = NavWorld.BeginFindPath(_queryBuffer.navMeshQueryPtr, startLoc, endLoc, -1, null);
            }
            double setupMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            _report.AppendLine($"- **Step 4 `BeginFindPath`**: `Status={_lastStatus}` (`0x{(uint)_lastStatus:X8}`), SetupTime=`{setupMs:F3}ms`");

            if ((_lastStatus & NavQueryStatus.Failure) != 0)
            {
                FailAndSave($"Step 4: BeginFindPath returned Failure ({_lastStatus})", "FAIL(BeginPath)");
                return;
            }

            _framesStepped = 0;
            _totalNodesVisited = 0;
            _accumMainStepMs = setupMs;
            _mode = ProbeBMode.MainThreadTimeSliced;
            StatusShort = "B1 Stepping...";
            Plugin.LogSource.LogInfo("[Probe-B1] BeginFindPath succeeded; stepping ContinueFindPath across frames...");
            ProfilerHud.NotifyToast("Probe-B1 started (time-sliced NavWorld)...");
        }
        catch (Exception ex)
        {
            FailAndSave($"Exception during B1 setup: {ex.GetType().Name}: {ex.Message}\n```\n{ex}\n```", "FAIL(Exception)");
        }
    }

    internal static void StartOffThreadProbe()
    {
        if (_mode != ProbeBMode.None)
        {
            Plugin.LogSource.LogWarning("[Probe-B2] A NavWorld probe is already running.");
            return;
        }

        if (!RaidContext.IsInRaid || RaidContext.MainPlayer == null)
        {
            Plugin.LogSource.LogWarning("[Probe-B2] Must be in raid with valid MainPlayer.");
            ProfilerHud.NotifyToast("Probe-B2: enter raid first");
            return;
        }

        if (!MainThreadPassed)
        {
            Plugin.LogSource.LogWarning("[Probe-B2] Recommend running Probe-B1 (RightAlt+F8) first! Proceeding anyway...");
        }

        _report = new StringBuilder(2048);
        _report.AppendLine("# M0 Probe-B2: Unity 6 `NavWorld` `.NET 10` Background Thread Safety Test");
        _report.AppendLine();
        _report.AppendLine($"- **Timestamp**: `{DateTime.Now:yyyy-MM-dd HH:mm:ss}` | **Scene**: `{RaidContext.ActiveSceneName}`");
        PickTestEndpoints(out _startPos, out _endPos, out string targetDesc);
        _report.AppendLine($"- **Endpoints**: Start=`{_startPos}` -> End=`{_endPos}` ({targetDesc}, Dist=`{Vector3.Distance(_startPos, _endPos):F1}m`)");

        try
        {
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            _world = NavWorld.GetDefaultWorld();
            if (!_world.IsValid() || _world.navMeshPtr == IntPtr.Zero)
            {
                FailAndSave("NavWorld.GetDefaultWorld invalid", "B2 FAIL(NoWorld)");
                return;
            }

            _queryBuffer = new NavQueryBuffer(_world, Allocator.Persistent, 1024);
            _bufferAllocated = true;
            if (_queryBuffer.isNull || _queryBuffer.navMeshQueryPtr == IntPtr.Zero)
            {
                FailAndSave("NavQueryBuffer allocation failed", "B2 FAIL(NoBuf)");
                return;
            }

            IntPtr queryPtr = _queryBuffer.navMeshQueryPtr;
            Vector3 s = _startPos;
            Vector3 e = _endPos;

            Plugin.LogSource.LogWarning($"[Probe-B2] Dispatching NavWorld icalls to .NET 10 ThreadPool (MainThreadId={_mainThreadId}, queryPtr=0x{queryPtr.ToInt64():X})...");
            ProfilerHud.NotifyToast("Probe-B2 dispatched to .NET 10 worker thread...");

            _offThreadTask = Task.Run(() => RunOffThreadNavQuery(queryPtr, s, e));
            _mode = ProbeBMode.OffThreadTask;
            StatusShort = "B2 OffThread...";
        }
        catch (Exception ex)
        {
            FailAndSave($"Exception launching Probe-B2: {ex}", "B2 FAIL(Launch)");
        }
    }

    private static unsafe OffThreadResult RunOffThreadNavQuery(IntPtr queryPtr, Vector3 startPos, Vector3 endPos)
    {
        var res = new OffThreadResult
        {
            WorkerThreadId = Thread.CurrentThread.ManagedThreadId
        };

        long t0 = Stopwatch.GetTimestamp();
        try
        {
            Vector3 extents = new Vector3(4f, 6f, 4f);
            NavLocation startLoc = NavWorld.MapLocation(queryPtr, startPos, extents, 0, -1);
            NavLocation endLoc = NavWorld.MapLocation(queryPtr, endPos, extents, 0, -1);
            if (startLoc.node.IsNull() || endLoc.node.IsNull())
            {
                res.Error = "MapLocation returned null NavNode on worker thread";
                return res;
            }

            NavQueryStatus status = NavWorld.BeginFindPath(queryPtr, startLoc, endLoc, -1, null);
            int totalVisited = 0;
            int guard = 0;
            while ((status & NavQueryStatus.InProgress) != 0 && guard < 128)
            {
                status = NavWorld.ContinueFindPath(queryPtr, 64, out int visited);
                totalVisited += visited;
                guard++;
            }

            status = NavWorld.EndFindPath(queryPtr, out int pathSize);

            NavNode* corridor = stackalloc NavNode[256];
            int copied = NavWorld.GetResultFromFindPath(queryPtr, corridor, 256);

            bool portalOk = false;
            Vector3 pLeft = Vector3.zero;
            Vector3 pRight = Vector3.zero;
            if (copied >= 2)
            {
                portalOk = NavWorld.GetPortalPoints(queryPtr, corridor[0], corridor[1], out pLeft, out pRight);
            }

            res.Success = (status & NavQueryStatus.Success) != 0 && copied > 0;
            res.FinalStatus = status;
            res.NodesVisited = totalVisited;
            res.PathPolyCount = copied;
            res.PortalOk = portalOk;
            res.PortalLeft = pLeft;
            res.PortalRight = pRight;
        }
        catch (Exception ex)
        {
            res.Error = $"{ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            res.ElapsedMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        }
        return res;
    }

    internal static void Tick()
    {
        if (_mode == ProbeBMode.None)
        {
            return;
        }

        if (!RaidContext.IsInRaid)
        {
            AbortAndDispose("Left raid during Probe-B");
            return;
        }

        if (_mode == ProbeBMode.MainThreadTimeSliced)
        {
            TickMainThreadStep();
        }
        else if (_mode == ProbeBMode.OffThreadTask)
        {
            TickOffThreadPoll();
        }
    }

    private static unsafe void TickMainThreadStep()
    {
        try
        {
            int maxNodes = Math.Clamp(ModConfig.ProbeBMaxNodesPerStep.Value, 8, 512);
            if ((_lastStatus & NavQueryStatus.InProgress) != 0 && _framesStepped < 60)
            {
                long t0 = Stopwatch.GetTimestamp();
                _lastStatus = NavWorld.ContinueFindPath(_queryBuffer.navMeshQueryPtr, maxNodes, out int visited);
                double stepMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

                _framesStepped++;
                _totalNodesVisited += visited;
                _accumMainStepMs += stepMs;
                StatusShort = $"B1 Frame {_framesStepped} ({_totalNodesVisited}n)";

                if ((_lastStatus & NavQueryStatus.InProgress) != 0)
                {
                    return; // Continue next frame
                }
            }

            // Finish EndFindPath + GetResultFromFindPath + GetPortalPoints + NavMesh.CalculatePath cross-check
            long tEnd0 = Stopwatch.GetTimestamp();
            NavQueryStatus endStatus = NavWorld.EndFindPath(_queryBuffer.navMeshQueryPtr, out int pathSize);

            NavNode* corridor = stackalloc NavNode[256];
            int copied = NavWorld.GetResultFromFindPath(_queryBuffer.navMeshQueryPtr, corridor, 256);

            bool portalOk = false;
            Vector3 left = Vector3.zero, right = Vector3.zero;
            if (copied >= 2)
            {
                portalOk = NavWorld.GetPortalPoints(_queryBuffer.navMeshQueryPtr, corridor[0], corridor[1], out left, out right);
            }
            double endMs = (Stopwatch.GetTimestamp() - tEnd0) * 1000.0 / Stopwatch.Frequency;
            _accumMainStepMs += endMs;

            // Cross-check against synchronous NavMesh.CalculatePath
            long tSync0 = Stopwatch.GetTimestamp();
            var syncPath = new NavMeshPath();
            bool syncOk = NavMesh.CalculatePath(_startPos, _endPos, -1, syncPath);
            double syncMs = (Stopwatch.GetTimestamp() - tSync0) * 1000.0 / Stopwatch.Frequency;
            int syncCorners = syncPath.corners != null ? syncPath.corners.Length : 0;

            bool pass = (endStatus & NavQueryStatus.Success) != 0 && copied > 0;
            MainThreadPassed = pass;

            _report.AppendLine($"- **Step 5 `ContinueFindPath`**: `Frames={_framesStepped}`, `TotalNodesVisited={_totalNodesVisited}`, `LastStatus={_lastStatus}`");
            _report.AppendLine($"- **Step 6 `EndFindPath + GetResultFromFindPath(void*)`**: `EndStatus={endStatus}`, `ReportedPathSize={pathSize}`, `CopiedPolys={copied}`, `EndTime={endMs:F3}ms`");
            _report.AppendLine($"- **Step 7 `GetPortalPoints(node[0], node[1])`**: `Ok={portalOk}`, `Left={left}`, `Right={right}`");
            _report.AppendLine($"- **Step 8 Sync `NavMesh.CalculatePath` Ref**: `Ok={syncOk}`, `Status={syncPath.status}`, `Corners={syncCorners}`, `SyncTime={syncMs:F3}ms`");
            _report.AppendLine($"- **Total NavWorld Time**: `{_accumMainStepMs:F3}ms` across `{_framesStepped}` frame(s)");
            _report.AppendLine();
            _report.AppendLine($"## Verdict: **`{(pass ? "PASS_TIMESLICE_MAIN (run RightAlt+F9 for B2 OffThread test)" : "FAIL")}`**");

            CleanupBuffer();
            _mode = ProbeBMode.None;

            string path = ProfilerReportWriter.WriteMarkdownReport("probe_b1_navworld", _report.ToString());
            StatusShort = pass ? $"B1 PASS ({copied} polys)" : $"B1 FAIL ({endStatus})";
            Plugin.LogSource.LogInfo($"[Probe-B1] {StatusShort} | Nodes={_totalNodesVisited}, SyncCorners={syncCorners}, Portal={portalOk}, Report -> {path}");
            ProfilerHud.NotifyToast($"Probe-B1 {StatusShort}");
        }
        catch (Exception ex)
        {
            FailAndSave($"Exception during B1 step: {ex}", "B1 FAIL(Step)");
        }
    }

    private static void TickOffThreadPoll()
    {
        if (_offThreadTask == null || !_offThreadTask.IsCompleted)
        {
            return;
        }

        try
        {
            var res = _offThreadTask.GetAwaiter().GetResult();
            _offThreadTask = null;

            bool differentThread = res.WorkerThreadId != _mainThreadId;
            bool pass = res.Success && differentThread;

            _report.AppendLine($"- **MainThreadId**: `{_mainThreadId}` | **WorkerThreadId**: `{res.WorkerThreadId}` (OffThread=`{differentThread}`)");
            _report.AppendLine($"- **FinalStatus**: `{res.FinalStatus}` | **NodesVisited**: `{res.NodesVisited}` | **Polys**: `{res.PathPolyCount}` | **PortalOk**: `{res.PortalOk}`");
            _report.AppendLine($"- **Worker Elapsed**: `{res.ElapsedMs:F3} ms`");
            if (!string.IsNullOrEmpty(res.Error))
            {
                _report.AppendLine($"- **Error**: `{res.Error}`");
            }
            _report.AppendLine();
            _report.AppendLine($"## Verdict: **`{(pass ? "PASS_OFFTHREAD (M3 Branch A Unlocked!)" : "FAIL_OFFTHREAD (Use M3 Branch B Main-Thread Time-Slice)")}`**");

            CleanupBuffer();
            _mode = ProbeBMode.None;

            string path = ProfilerReportWriter.WriteMarkdownReport("probe_b2_navworld_offthread", _report.ToString());
            StatusShort = pass ? $"B2 PASS ({res.PathPolyCount}p, {res.ElapsedMs:F2}ms)" : $"B2 FAIL";
            Plugin.LogSource.LogInfo($"[Probe-B2] {StatusShort} | WorkerTID={res.WorkerThreadId} (Main={_mainThreadId}), Polys={res.PathPolyCount}, Report -> {path}");
            ProfilerHud.NotifyToast($"Probe-B2 {StatusShort}");
        }
        catch (Exception ex)
        {
            _offThreadTask = null;
            FailAndSave($"Exception finishing Probe-B2: {ex}", "B2 FAIL(Err)");
        }
    }

    private static void PickTestEndpoints(out Vector3 startPos, out Vector3 endPos, out string desc)
    {
        startPos = RaidContext.MainPlayer.Position;
        endPos = startPos + RaidContext.MainPlayer.Transform.forward * 45f;
        desc = "Fallback +45m forward";

        var alive = RaidContext.GameWorld?.AllAlivePlayersList;
        if (alive == null) return;

        float bestScore = float.MaxValue;
        for (int i = 0; i < alive.Count; i++)
        {
            var p = alive[i];
            if (p == null || !p.IsAI) continue;
            float dist = Vector3.Distance(startPos, p.Position);
            // Prefer an AI ~60m away (30m..180m) for realistic mid-long pathfinding test
            float score = Math.Abs(dist - 60f);
            if (dist >= 20f && score < bestScore)
            {
                bestScore = score;
                endPos = p.Position;
                desc = $"AI Id={p.Id}";
            }
        }
    }

    private static void FailAndSave(string message, string shortStatus)
    {
        _report?.AppendLine($"\n> **FAILURE**: {message}");
        _report?.AppendLine("\n## Verdict: **`FAIL_UNAVAILABLE`**");
        string path = ProfilerReportWriter.WriteMarkdownReport("probe_b_navworld_fail", _report?.ToString() ?? message);

        CleanupBuffer();
        _mode = ProbeBMode.None;
        StatusShort = shortStatus;
        Plugin.LogSource.LogWarning($"[Probe-B] {shortStatus}: {message} | Report -> {path}");
        ProfilerHud.NotifyToast($"Probe-B {shortStatus}");
    }

    internal static void AbortAndDispose(string reason)
    {
        if (_offThreadTask != null)
        {
            try { _offThreadTask.Wait(500); } catch { }
            _offThreadTask = null;
        }

        if (_mode != ProbeBMode.None || _bufferAllocated)
        {
            Plugin.LogSource.LogInfo($"[Probe-B] Cleaning up ({reason})...");
        }

        CleanupBuffer();
        _mode = ProbeBMode.None;
    }

    private static void CleanupBuffer()
    {
        if (!_bufferAllocated) return;
        try { if (!_queryBuffer.isNull) _queryBuffer.Dispose(); } catch { }
        _bufferAllocated = false;
    }
}
