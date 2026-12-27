using System.Diagnostics;
using System.Text;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;

namespace EtlAnalyzer;

internal static class Program
{
    private const double StackCoverageWarnThresholdPct = 90.0;
    private const ulong UpQueueLoopLo = 0x14DC000;
    private const ulong UpQueueLoopHi = 0x14DD000;
    private const ulong UpWaitCallRvaLo = 0x14DCB20;
    private const ulong UpWaitCallRvaHi = 0x14DCB60;

    static int Main(string[] args)
    {
        if (args.Length == 0 || args.Contains("-h") || args.Contains("--help"))
        {
            PrintUsage();
            return 1;
        }

        string? inputPath = null;
        string? outPath = null;
        string? indexPath = null;
        string? gameDir = null;
        string processName = "EscapeFromTarkov";
        bool reconvert = false;
        bool noIl2Cpp = false;
        bool diagRaw = false;
        bool strictCoverage = false;
        bool deepCombat = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out" when i + 1 < args.Length:
                    outPath = Path.GetFullPath(args[++i]);
                    break;
                case "--index" when i + 1 < args.Length:
                    indexPath = Path.GetFullPath(args[++i]);
                    break;
                case "--game-dir" when i + 1 < args.Length:
                    gameDir = Path.GetFullPath(args[++i]);
                    break;
                case "--process" when i + 1 < args.Length:
                    processName = args[++i];
                    break;
                case "--reconvert":
                    reconvert = true;
                    break;
                case "--no-il2cpp":
                    noIl2Cpp = true;
                    break;
                case "--diag-raw":
                    diagRaw = true;
                    break;
                case "--strict-coverage":
                    strictCoverage = true;
                    break;
                case "--deep-combat":
                    deepCombat = true;
                    break;
                default:
                    if (!args[i].StartsWith("-") && inputPath == null)
                        inputPath = Path.GetFullPath(args[i]);
                    break;
            }
        }

        if (string.IsNullOrEmpty(inputPath) || !File.Exists(inputPath))
        {
            Console.Error.WriteLine($"Error: trace file not found: {inputPath ?? "<missing>"}");
            return 2;
        }

        gameDir ??= DetectGameDir();

        if (diagRaw)
        {
            return RunRawEtwDiag(inputPath);
        }

        string etlxPath = inputPath.EndsWith(".etlx", StringComparison.OrdinalIgnoreCase)
            ? inputPath
            : Path.ChangeExtension(inputPath, ".etlx");

        var sw = Stopwatch.StartNew();
        if (!inputPath.EndsWith(".etlx", StringComparison.OrdinalIgnoreCase) && (reconvert || !File.Exists(etlxPath)))
        {
            Console.WriteLine($"[EtlAnalyzer] Converting {Path.GetFileName(inputPath)} -> {Path.GetFileName(etlxPath)} ...");
            if (File.Exists(etlxPath)) File.Delete(etlxPath);
            var opts = new TraceLogOptions { ContinueOnError = true, MaxEventCount = int.MaxValue };
            TraceLog.CreateFromEventTraceLogFile(inputPath, etlxPath, opts);
            Console.WriteLine($"[EtlAnalyzer] Converted in {sw.Elapsed.TotalSeconds:F1}s");
        }

        var sb = new StringBuilder(32768);
        void Log(string line = "")
        {
            sb.AppendLine(line);
            Console.WriteLine(line);
        }

        using var log = TraceLog.OpenOrConvert(etlxPath);
        double durSec = Math.Max(0.001, log.SessionDuration.TotalSeconds);
        double sampleHz = log.SampleProfileInterval.TotalSeconds > 0
            ? 1.0 / log.SampleProfileInterval.TotalSeconds
            : 1000.0;

        // Pass 1: locate target process & collect per-process sample counts
        var procSamples = new Dictionary<int, long>();
        var procNames = new Dictionary<int, string>();
        using (var src = log.Events.GetSource())
        {
            src.Kernel.PerfInfoSample += d =>
            {
                int pid = d.ProcessID;
                procSamples[pid] = procSamples.GetValueOrDefault(pid) + 1;
                if (!procNames.ContainsKey(pid))
                    procNames[pid] = d.ProcessName ?? $"PID_{pid}";
            };
            src.Process();
        }

        var matching = procSamples
            .Where(kv => procNames.GetValueOrDefault(kv.Key, "").Contains(processName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(kv => kv.Value)
            .ToList();

        int targetPid = matching.Count > 0
            ? matching[0].Key
            : procSamples.OrderByDescending(kv => kv.Value).FirstOrDefault().Key;

        var targetProc = log.Processes.FirstOrDefault(p => p.ProcessID == targetPid);
        if (targetProc == null)
        {
            Console.Error.WriteLine($"Error: process '{processName}' not found in trace.");
            return 3;
        }

        var tidNames = new Dictionary<int, string>();
        foreach (var th in targetProc.Threads)
        {
            if (!string.IsNullOrWhiteSpace(th.ThreadInfo))
                tidNames[th.ThreadID] = th.ThreadInfo;
        }

        var resolver = new SymbolResolver(log, targetProc, gameDir, !noIl2Cpp);

        // Identify Main Thread, Gfx Thread, Job.Worker threads
        var tmpThreadSamples = new Dictionary<int, long>();
        using (var src = log.Events.GetSource())
        {
            src.Kernel.PerfInfoSample += d =>
            {
                if (d.ProcessID == targetPid)
                    tmpThreadSamples[d.ThreadID] = tmpThreadSamples.GetValueOrDefault(d.ThreadID) + 1;
            };
            src.Process();
        }

        int mainTid = tidNames.FirstOrDefault(kv => kv.Value.Equals("Unity Main Thread", StringComparison.OrdinalIgnoreCase)).Key;
        if (mainTid == 0 && tmpThreadSamples.Count > 0)
            mainTid = tmpThreadSamples.OrderByDescending(kv => kv.Value).First().Key;
        int gfxTid = tidNames.FirstOrDefault(kv => kv.Value.Equals("UnityGfxDeviceWorker", StringComparison.OrdinalIgnoreCase)).Key;
        var workerTids = new HashSet<int>(tidNames.Where(kv => kv.Value.StartsWith("Job.Worker", StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key));

        // Pass 2: Full metrics, stacks, idle-loop classification, CSwitch scheduling, core topology, 1s timeline
        int numCpus = Math.Max(1, log.NumberOfProcessors);
        var thrTotal = new Dictionary<int, long>();
        var thrStacked = new Dictionary<int, long>();
        var thrNativeSpin = new Dictionary<int, long>();
        var thrUpQueueLoop = new Dictionary<int, long>();
        var thrCores = new Dictionary<int, long[]>();
        var thrTopMod = new Dictionary<int, Dictionary<string, long>>();

        var mainIncl = new Dictionary<string, long>();
        var mainExcl = new Dictionary<string, long>();
        var mainGaIncl = new Dictionary<string, long>();
        var mainUpIncl = new Dictionary<string, long>();
        var mainExclMod = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var mainNativeExcl = new Dictionary<string, long>();
        var mainNativeEntry = new Dictionary<string, long>();
        var mainWaitJobCallers = new Dictionary<string, long>();

        // V26-P1-0 Combat / Visible AI Inclusive Buckets (non-mutually-exclusive subtree shares on Main Thread)
        var mainBuckets = new Dictionary<string, long>
        {
            ["AI_Brain (BotsController/AITask/BotOwner/AICore/Path)"] = 0,
            ["AI_Body_Script (Player.UpdateTick/LateUpdate/Visual/Arms)"] = 0,
            ["Animation (UpdateAvatars/PlayableGraph/SkinnedMesh)"] = 0,
            ["Physics_Raycast_Sync (SyncTransforms/Raycast/SimpleCC)"] = 0,
            ["Render_Camera_Shadow_Light (Camera.Render/Cull/Shadow/Light)"] = 0,
            ["Audio_FMOD_MetaXR"] = 0,
            ["Main_WaitForJobGroup"] = 0,
        };

        var gfxExcl = new Dictionary<string, long>();
        var gfxExclMod = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var workerIncl = new Dictionary<string, long>();
        var workerExcl = new Dictionary<string, long>();

        // Deep combat drill-down dictionaries (populated only when --deep-combat is set)
        var audioChains = new Dictionary<string, long>();
        var animChains = new Dictionary<string, long>();
        var lateUpdateCallees = new Dictionary<string, long>();
        var updateTickCallees = new Dictionary<string, long>();
        var hostilityCallees = new Dictionary<string, long>();
        var mystery25B6CD0Chains = new Dictionary<string, long>();
        var audioSecCounts = new SortedDictionary<int, long>();
        var animSecCounts = new SortedDictionary<int, long>();
        var hostilitySecCounts = new SortedDictionary<int, long>();

        // Per-second timeline: [0]=eftTotal, [1]=eftStacked, [2]=mainTotal, [3]=mainStacked, [4]=nativeSpin, [5]=upQueue
        var timeline = new SortedDictionary<int, long[]>();

        // Core contention tracking (main thread cores & SMT siblings)
        var mainCpuSamples = new long[numCpus];
        var workerCpuSamples = new long[numCpus];

        // Main thread CSwitch + ReadyDelay tracking
        double mainRunMs = 0, mainWaitMs = 0, mainReadyMs = 0;
        double mainLastOut = -1, mainLastIn = -1, mainLastReady = -1;
        int mainState = 0; // 1=run, 2=wait, 3=ready
        long mainVolWaits = 0, mainPreempts = 0;
        var readyDelays = new List<double>(8192);
        var waitReasons = new Dictionary<string, (long Cnt, double Ms)>();
        string lastWaitReason = "";
        long workerCsw = 0;

        var seenMain = new HashSet<string>();
        var seenWorker = new HashSet<string>();
        var framesScratch = new List<(string Mod, string Sym, ulong Rel)>(64);

        using (var src = log.Events.GetSource())
        {
            var callStacks = log.CallStacks;

            src.Kernel.PerfInfoSample += d =>
            {
                if (d.ProcessID != targetPid) return;
                int tid = d.ThreadID;
                int cpu = d.ProcessorNumber;
                int sec = Math.Max(0, (int)(d.TimeStampRelativeMSec / 1000.0));
                if (!timeline.TryGetValue(sec, out var tl)) { tl = new long[6]; timeline[sec] = tl; }

                tl[0]++;
                if (tid == mainTid) tl[2]++;
                thrTotal[tid] = thrTotal.GetValueOrDefault(tid) + 1;

                if (cpu >= 0 && cpu < numCpus)
                {
                    if (!thrCores.TryGetValue(tid, out var carr)) { carr = new long[numCpus]; thrCores[tid] = carr; }
                    carr[cpu]++;
                    if (tid == mainTid) mainCpuSamples[cpu]++;
                    else if (workerTids.Contains(tid)) workerCpuSamples[cpu]++;
                }

                var csi = d.CallStackIndex();
                if (csi == CallStackIndex.Invalid) return;

                tl[1]++;
                if (tid == mainTid) tl[3]++;
                thrStacked[tid] = thrStacked.GetValueOrDefault(tid) + 1;

                framesScratch.Clear();
                for (var cur = csi; cur != CallStackIndex.Invalid && framesScratch.Count < 96; cur = callStacks.Caller(cur))
                {
                    framesScratch.Add(resolver.Resolve(callStacks.CodeAddressIndex(cur)));
                }
                if (framesScratch.Count == 0) return;

                var leaf = framesScratch[0];
                if (!thrTopMod.TryGetValue(tid, out var mdict)) { mdict = new Dictionary<string, long>(); thrTopMod[tid] = mdict; }
                mdict[leaf.Mod] = mdict.GetValueOrDefault(leaf.Mod) + 1;

                bool isNativeMod(string m) => m.Equals("SPTMultiCoreAI_Native", StringComparison.OrdinalIgnoreCase);

                // Classify spin-loop samples robustly (works both with and without PDB symbols!)
                bool isNativeSpin = false;
                if (isNativeMod(leaf.Mod))
                {
                    if (leaf.Sym.Contains("detour_jobqueue_wait_on_address", StringComparison.OrdinalIgnoreCase))
                    {
                        isNativeSpin = true;
                    }
                    else if (framesScratch.Count >= 2 &&
                             framesScratch[1].Mod == "UnityPlayer" &&
                             framesScratch[1].Rel >= UpWaitCallRvaLo && framesScratch[1].Rel <= UpWaitCallRvaHi)
                    {
                        isNativeSpin = true;
                    }
                    else if (framesScratch.Count >= 3 &&
                             framesScratch[2].Mod == "UnityPlayer" &&
                             framesScratch[2].Rel >= UpWaitCallRvaLo && framesScratch[2].Rel <= UpWaitCallRvaHi)
                    {
                        isNativeSpin = true;
                    }
                }

                bool isUpQueue = !isNativeSpin &&
                                 leaf.Mod == "UnityPlayer" &&
                                 leaf.Rel >= UpQueueLoopLo && leaf.Rel <= UpQueueLoopHi;

                if (isNativeSpin)
                {
                    thrNativeSpin[tid] = thrNativeSpin.GetValueOrDefault(tid) + 1;
                    tl[4]++;
                }
                else if (isUpQueue)
                {
                    thrUpQueueLoop[tid] = thrUpQueueLoop.GetValueOrDefault(tid) + 1;
                    tl[5]++;
                }

                if (tid == mainTid)
                {
                    mainExclMod[leaf.Mod] = mainExclMod.GetValueOrDefault(leaf.Mod) + 1;
                    mainExcl[leaf.Sym] = mainExcl.GetValueOrDefault(leaf.Sym) + 1;
                    if (isNativeMod(leaf.Mod))
                        mainNativeExcl[leaf.Sym] = mainNativeExcl.GetValueOrDefault(leaf.Sym) + 1;

                    seenMain.Clear();
                    int waitIdx = -1;
                    bool bBrain = false, bBody = false, bAnim = false, bPhys = false, bRend = false, bAudio = false, bWait = false;
                    for (int i = 0; i < framesScratch.Count; i++)
                    {
                        var f = framesScratch[i];
                        if (seenMain.Add(f.Sym))
                        {
                            mainIncl[f.Sym] = mainIncl.GetValueOrDefault(f.Sym) + 1;
                            if (f.Mod == "GameAssembly") mainGaIncl[f.Sym] = mainGaIncl.GetValueOrDefault(f.Sym) + 1;
                            else if (f.Mod == "UnityPlayer") mainUpIncl[f.Sym] = mainUpIncl.GetValueOrDefault(f.Sym) + 1;
                        }
                        if (waitIdx < 0 && f.Sym.Contains("WaitForJobGroup", StringComparison.OrdinalIgnoreCase))
                            waitIdx = i;

                        string s = f.Sym;
                        if (!bBrain && (s.Contains("BotsController", StringComparison.OrdinalIgnoreCase) ||
                                        s.Contains("BotOwner", StringComparison.OrdinalIgnoreCase) ||
                                        s.Contains("AITaskManager", StringComparison.OrdinalIgnoreCase) ||
                                        s.Contains("AICore", StringComparison.OrdinalIgnoreCase) ||
                                        s.Contains("BotMemory", StringComparison.OrdinalIgnoreCase) ||
                                        s.Contains("LookSensor", StringComparison.OrdinalIgnoreCase) ||
                                        s.Contains("PathFinder", StringComparison.OrdinalIgnoreCase)))
                            bBrain = true;
                        if (!bBody && (s.Contains("EFT.Player.LateUpdate", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("EFT.Player.UpdateTick", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("EFT.Player.VisualPass", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("EFT.Player.PropUpdate", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("EFT.Player.ArmsLateUpdate", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("LocalPlayer.ManualUpdate", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("MovementContext", StringComparison.OrdinalIgnoreCase)))
                            bBody = true;
                        if (!bAnim && (s.Contains("UpdateAvatars", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("PlayableGraph", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("Animator::", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("DirectorUpdateAnimation", StringComparison.OrdinalIgnoreCase)))
                            bAnim = true;
                        if (!bPhys && (s.Contains("PhysicsManager::", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("PhysicsScene::", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("GroundCollisionRaycast", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("SimpleCharacterController", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("Collider::", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("OverlapSphere", StringComparison.OrdinalIgnoreCase)))
                            bPhys = true;
                        if (!bRend && (s.Contains("Camera::Render", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("Camera::Cull", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("Shadow", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("LightManager::", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("UpdateAllRenderers", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("LODGroupManager", StringComparison.OrdinalIgnoreCase) ||
                                       s.Contains("OpticOrSubCam", StringComparison.OrdinalIgnoreCase)))
                            bRend = true;
                        bool isTrueAudioSym =
                            s.Contains("FMOD", StringComparison.OrdinalIgnoreCase) ||
                            s.Contains("MetaXR", StringComparison.OrdinalIgnoreCase) ||
                            s.Contains("BetterSource", StringComparison.OrdinalIgnoreCase) ||
                            s.Contains("SpatialAudio", StringComparison.OrdinalIgnoreCase) ||
                            s.Contains("SuperSource", StringComparison.OrdinalIgnoreCase) ||
                            s.Contains("SoundOcclusion", StringComparison.OrdinalIgnoreCase) ||
                            (s.Contains("Audio", StringComparison.OrdinalIgnoreCase) &&
                             !s.Contains("bsg_ai_audio::", StringComparison.OrdinalIgnoreCase)) ||
                            s.Contains("bsg_ai_audio::detour_audio_", StringComparison.OrdinalIgnoreCase) ||
                            s.Contains("bsg_ai_audio::detour_better_source", StringComparison.OrdinalIgnoreCase) ||
                            s.Contains("bsg_ai_audio::detour_metaxr", StringComparison.OrdinalIgnoreCase);
                        if (!bAudio && isTrueAudioSym)
                            bAudio = true;
                        if (!bWait && s.Contains("WaitForJobGroup", StringComparison.OrdinalIgnoreCase))
                            bWait = true;
                    }
                    if (bBrain) mainBuckets["AI_Brain (BotsController/AITask/BotOwner/AICore/Path)"]++;
                    if (bBody) mainBuckets["AI_Body_Script (Player.UpdateTick/LateUpdate/Visual/Arms)"]++;
                    if (bAnim) mainBuckets["Animation (UpdateAvatars/PlayableGraph/SkinnedMesh)"]++;
                    if (bPhys) mainBuckets["Physics_Raycast_Sync (SyncTransforms/Raycast/SimpleCC)"]++;
                    if (bRend) mainBuckets["Render_Camera_Shadow_Light (Camera.Render/Cull/Shadow/Light)"]++;
                    if (bAudio) mainBuckets["Audio_FMOD_MetaXR"]++;
                    if (bWait) mainBuckets["Main_WaitForJobGroup"]++;

                    if (deepCombat)
                    {
                        if (bAudio)
                        {
                            audioSecCounts[sec] = audioSecCounts.GetValueOrDefault(sec) + 1;
                            int aIdx = framesScratch.FindIndex(x =>
                                x.Sym.Contains("FMOD", StringComparison.OrdinalIgnoreCase) ||
                                x.Sym.Contains("MetaXR", StringComparison.OrdinalIgnoreCase) ||
                                x.Sym.Contains("BetterSource", StringComparison.OrdinalIgnoreCase) ||
                                x.Sym.Contains("SpatialAudio", StringComparison.OrdinalIgnoreCase) ||
                                (x.Sym.Contains("Audio", StringComparison.OrdinalIgnoreCase) &&
                                 !x.Sym.Contains("bsg_ai_audio::", StringComparison.OrdinalIgnoreCase)) ||
                                x.Sym.Contains("bsg_ai_audio::detour_audio_", StringComparison.OrdinalIgnoreCase) ||
                                x.Sym.Contains("bsg_ai_audio::detour_better_source", StringComparison.OrdinalIgnoreCase) ||
                                x.Sym.Contains("bsg_ai_audio::detour_metaxr", StringComparison.OrdinalIgnoreCase));
                            if (aIdx >= 0)
                            {
                                var slice = framesScratch.Skip(Math.Max(0, aIdx - 1)).Take(5).Select(x => x.Sym);
                                string key = string.Join(" <- ", slice);
                                audioChains[key] = audioChains.GetValueOrDefault(key) + 1;
                            }
                        }
                        if (bAnim)
                        {
                            animSecCounts[sec] = animSecCounts.GetValueOrDefault(sec) + 1;
                            var slice = framesScratch.Take(4).Select(x => x.Sym);
                            string key = string.Join(" <- ", slice);
                            animChains[key] = animChains.GetValueOrDefault(key) + 1;
                        }
                        for (int i = 0; i < framesScratch.Count; i++)
                        {
                            string s = framesScratch[i].Sym;
                            if (s.StartsWith("GA!0x25B86E0")) // EFT.Player.LateUpdate
                            {
                                string sub = i >= 1 ? framesScratch[i - 1].Sym : "[SELF]";
                                if (i >= 2) sub += " -> " + framesScratch[i - 2].Sym;
                                lateUpdateCallees[sub] = lateUpdateCallees.GetValueOrDefault(sub) + 1;
                            }
                            else if (s.StartsWith("GA!0x25F0340")) // EFT.Player.UpdateTick
                            {
                                string sub = i >= 1 ? framesScratch[i - 1].Sym : "[SELF]";
                                if (i >= 2) sub += " -> " + framesScratch[i - 2].Sym;
                                updateTickCallees[sub] = updateTickCallees.GetValueOrDefault(sub) + 1;
                            }
                            else if (s.Contains("detour_hostility_update", StringComparison.OrdinalIgnoreCase))
                            {
                                hostilitySecCounts[sec] = hostilitySecCounts.GetValueOrDefault(sec) + 1;
                                string sub = i >= 1 ? framesScratch[i - 1].Sym : "[SELF]";
                                if (i >= 2) sub += " -> " + framesScratch[i - 2].Sym;
                                hostilityCallees[sub] = hostilityCallees.GetValueOrDefault(sub) + 1;
                            }
                            else if (s.StartsWith("GA!0x25B6CD0"))
                            {
                                var slice = framesScratch.Skip(Math.Max(0, i - 2)).Take(5).Select(x => x.Sym);
                                string key = string.Join(" <- ", slice);
                                mystery25B6CD0Chains[key] = mystery25B6CD0Chains.GetValueOrDefault(key) + 1;
                            }
                        }
                    }

                    if (waitIdx >= 0)
                    {
                        var chain = new List<string>(5);
                        for (int j = waitIdx + 1; j < Math.Min(framesScratch.Count, waitIdx + 6); j++)
                            chain.Add(framesScratch[j].Sym);
                        string wkey = string.Join(" <- ", chain);
                        mainWaitJobCallers[wkey] = mainWaitJobCallers.GetValueOrDefault(wkey) + 1;
                    }

                    // Outermost native frame <- caller
                    for (int i = framesScratch.Count - 1; i >= 0; i--)
                    {
                        if (!isNativeMod(framesScratch[i].Mod)) continue;
                        string caller = i + 1 < framesScratch.Count ? framesScratch[i + 1].Sym : "<root>";
                        string entryKey = $"{framesScratch[i].Sym} <- {caller}";
                        mainNativeEntry[entryKey] = mainNativeEntry.GetValueOrDefault(entryKey) + 1;
                        break;
                    }
                }
                else if (tid == gfxTid)
                {
                    gfxExclMod[leaf.Mod] = gfxExclMod.GetValueOrDefault(leaf.Mod) + 1;
                    gfxExcl[leaf.Sym] = gfxExcl.GetValueOrDefault(leaf.Sym) + 1;
                }
                else if (workerTids.Contains(tid))
                {
                    workerExcl[leaf.Sym] = workerExcl.GetValueOrDefault(leaf.Sym) + 1;
                    seenWorker.Clear();
                    foreach (var f in framesScratch)
                    {
                        if (seenWorker.Add(f.Sym))
                            workerIncl[f.Sym] = workerIncl.GetValueOrDefault(f.Sym) + 1;
                    }
                }
            };

            src.Kernel.DispatcherReadyThread += rt =>
            {
                if (rt.AwakenedThreadID == mainTid)
                    mainLastReady = rt.TimeStampRelativeMSec;
            };

            src.Kernel.ThreadCSwitch += csw =>
            {
                double t = csw.TimeStampRelativeMSec;
                if (csw.OldProcessID == targetPid && workerTids.Contains(csw.OldThreadID))
                    workerCsw++;

                if (csw.OldProcessID == targetPid && csw.OldThreadID == mainTid)
                {
                    if (mainState == 1 && mainLastIn >= 0)
                    {
                        double dt = t - mainLastIn;
                        if (dt > 0 && dt < 5000) mainRunMs += dt;
                    }
                    mainLastOut = t;
                    if (csw.OldThreadState.ToString() == "Ready")
                    {
                        mainState = 3;
                        mainPreempts++;
                    }
                    else
                    {
                        mainState = 2;
                        mainVolWaits++;
                        lastWaitReason = csw.OldThreadWaitReason.ToString();
                    }
                }

                if (csw.NewProcessID == targetPid && csw.NewThreadID == mainTid)
                {
                    if (mainState == 2 && mainLastOut >= 0)
                    {
                        double dt = t - mainLastOut;
                        if (dt > 0 && dt < 5000)
                        {
                            mainWaitMs += dt;
                            var cur = waitReasons.GetValueOrDefault(lastWaitReason);
                            waitReasons[lastWaitReason] = (cur.Cnt + 1, cur.Ms + dt);
                        }
                    }
                    else if (mainState == 3 && mainLastOut >= 0)
                    {
                        double dt = t - mainLastOut;
                        if (dt > 0 && dt < 5000) mainReadyMs += dt;
                    }

                    if (mainLastOut >= 0 && mainLastReady >= mainLastOut)
                    {
                        double rd = t - mainLastReady;
                        if (rd >= 0 && rd < 5000) readyDelays.Add(rd);
                    }
                    mainState = 1;
                    mainLastIn = t;
                }
            };

            src.Process();
        }

        long eftTotal = thrTotal.Values.Sum();
        long eftStacked = thrStacked.Values.Sum();
        long mainTotal = thrTotal.GetValueOrDefault(mainTid);
        long mainStacked = thrStacked.GetValueOrDefault(mainTid);
        double eftCovPct = 100.0 * eftStacked / Math.Max(1, eftTotal);
        double mainCovPct = 100.0 * mainStacked / Math.Max(1, mainTotal);
        double eftAvgCores = eftTotal / sampleHz / durSec;

        // Compute active recording window (excluding trailing wpr -stop DCStop rundown seconds with <50% stack cov)
        int lastFullStackSec = -1;
        foreach (var kv in timeline)
        {
            double scov = 100.0 * kv.Value[1] / Math.Max(1, kv.Value[0]);
            if (kv.Value[0] > 0 && scov >= 50.0) lastFullStackSec = kv.Key;
        }
        long activeEftTotal = 0, activeEftStacked = 0, activeMainTotal = 0, activeMainStacked = 0;
        int activeSecCount = 0;
        foreach (var kv in timeline)
        {
            if (kv.Key <= lastFullStackSec)
            {
                activeEftTotal += kv.Value[0];
                activeEftStacked += kv.Value[1];
                activeMainTotal += kv.Value[2];
                activeMainStacked += kv.Value[3];
                activeSecCount++;
            }
        }
        double activeEftCovPct = 100.0 * activeEftStacked / Math.Max(1, activeEftTotal);
        double activeMainCovPct = 100.0 * activeMainStacked / Math.Max(1, activeMainTotal);
        double activeRatioPct = 100.0 * activeSecCount / Math.Max(1, timeline.Count);
        bool lowCoverage = activeSecCount == 0
            || activeEftCovPct < StackCoverageWarnThresholdPct
            || activeMainCovPct < StackCoverageWarnThresholdPct
            || activeRatioPct < 55.0;

        // ==================== REPORT OUTPUT ====================
        Log($"================================================================================");
        Log($"SPT-MultiCore-AI EtlAnalyzer Report | {Path.GetFileName(inputPath)}");
        Log($"================================================================================");
        Log($"StartTime={log.SessionStartTime:yyyy-MM-dd HH:mm:ss} | Duration={durSec:F2}s (ActiveStackWindow={activeSecCount}s / {activeRatioPct:F0}%) | CPUs={numCpus} | SampleHz={sampleHz:F0} | EventsLost={log.EventsLost}");
        Log($"Target={procNames.GetValueOrDefault(targetPid)} (PID={targetPid}) | MainTID={mainTid} | GfxTID={gfxTid} | Workers={workerTids.Count} | NativePDB={resolver.NativePdbLoaded}");
        Log($"EFT Avg CPU = {eftAvgCores:F2} cores ({eftTotal} samples) | ActiveWindow StackCov: EFT={activeEftCovPct:F1}%, Main={activeMainCovPct:F1}% | FullTrace StackCov: EFT={eftCovPct:F1}%, Main={mainCovPct:F1}%");

        if (lowCoverage)
        {
            Log();
            Log($"[!!! WARNING: LOW CALL-STACK COVERAGE (<{StackCoverageWarnThresholdPct:F0}%) !!!]");
            Log($"  ActiveWindow ({activeSecCount}s / {activeRatioPct:F0}% of trace): EFT={activeEftCovPct:F1}%, Main={activeMainCovPct:F1}% | FullTrace: EFT={eftCovPct:F1}%, Main={mainCovPct:F1}%, EventsLost={log.EventsLost}.");
            Log($"  Per V2.6 Policy: DO NOT draw hotspot conclusions from traces with <90% active stack coverage or truncated windows!");
            Log($"  Use WPR_Tool.bat / tools/record_wpr.ps1 (custom SampledProfile-only stack profile, <=20s, filemode).");
            Log();
        }

        // Section 1: Per-thread busy%, stack coverage, idle-loop share
        Log("\n## 1. Per-Thread Busy%, Stack Coverage & Idle-Loop Share");
        Log($"{"Thread",-28} | {"Busy%",6} | {"StkCov%",7} | {"RustSpin%",9} | {"UpQueue%",8} | {"IdleCores",9} | TopCores");
        Log(new string('-', 105));

        double totalEstIdleCores = 0.0;
        foreach (var kv in thrTotal.OrderByDescending(k => k.Value))
        {
            long st = thrStacked.GetValueOrDefault(kv.Key);
            if (st > 0)
            {
                long idle = thrNativeSpin.GetValueOrDefault(kv.Key) + thrUpQueueLoop.GetValueOrDefault(kv.Key);
                totalEstIdleCores += (idle / (double)st) * kv.Value / sampleHz / durSec;
            }
        }

        foreach (var kv in thrTotal.OrderByDescending(k => k.Value).Take(18))
        {
            int tid = kv.Key;
            long tot = kv.Value;
            long st = thrStacked.GetValueOrDefault(tid);
            long sp = thrNativeSpin.GetValueOrDefault(tid);
            long q = thrUpQueueLoop.GetValueOrDefault(tid);
            double busy = 100.0 * tot / (durSec * sampleHz);
            double cov = 100.0 * st / Math.Max(1, tot);
            double spPct = st > 0 ? 100.0 * sp / st : 0.0;
            double qPct = st > 0 ? 100.0 * q / st : 0.0;
            double idleCores = st > 0 ? ((sp + q) / (double)st) * tot / sampleHz / durSec : 0.0;

            string name = tidNames.GetValueOrDefault(tid, "");
            if (string.IsNullOrEmpty(name))
            {
                string hint = thrTopMod.TryGetValue(tid, out var topModDict)
                    ? string.Join(",", topModDict.OrderByDescending(x => x.Value).Take(2).Select(x => x.Key))
                    : "?";
                name = $"TID_{tid} ({hint})";
            }
            if (name.Length > 28) name = name[..28];

            string coreSummary = "";
            if (thrCores.TryGetValue(tid, out var carr))
            {
                long csum = Math.Max(1, carr.Sum());
                coreSummary = string.Join(" ", Enumerable.Range(0, numCpus)
                    .Where(c => carr[c] > 0)
                    .OrderByDescending(c => carr[c])
                    .Take(4)
                    .Select(c => $"C{c}:{100 * carr[c] / csum}%"));
            }

            Log($"{name,-28} | {busy,5:F1}% | {cov,6:F1}% | {spPct,8:F1}% | {qPct,7:F1}% | {idleCores,9:F2} | {coreSummary}");
        }
        Log($"  => Extrapolated Idle-Loop CPU: {totalEstIdleCores:F2} cores out of {eftAvgCores:F2} EFT cores | Worker CSwitch={workerCsw / durSec:F0}/s");

        // Section 2: Main Thread Scheduling & SMT Sibling Contention (for V26-P0-2)
        double trackedMs = mainRunMs + mainWaitMs + mainReadyMs;
        Log("\n## 2. Main Thread Scheduling & SMT Sibling Contention");
        if (trackedMs > 0)
        {
            readyDelays.Sort();
            double rdP50 = readyDelays.Count > 0 ? readyDelays[readyDelays.Count / 2] : 0;
            double rdP99 = readyDelays.Count > 0 ? readyDelays[(int)(readyDelays.Count * 0.99)] : 0;
            double rdMax = readyDelays.Count > 0 ? readyDelays[^1] : 0;
            int rdGt1 = readyDelays.Count(x => x >= 1.0);
            Log($"  CSwitch Breakdown: Running={100.0 * mainRunMs / trackedMs:F1}% | Wait={100.0 * mainWaitMs / trackedMs:F1}% | Ready={100.0 * mainReadyMs / trackedMs:F1}% | VolWaits={mainVolWaits} | Preempts={mainPreempts}");
            Log($"  Main ReadyDelay  : P50={rdP50:F3}ms | P99={rdP99:F2}ms | Max={rdMax:F2}ms | >=1ms count={rdGt1}");
            foreach (var wr in waitReasons.OrderByDescending(x => x.Value.Ms).Take(5))
                Log($"    WaitReason {wr.Key,-22}: {wr.Value.Ms / 1000.0,6:F2}s ({100.0 * wr.Value.Ms / Math.Max(1, mainWaitMs),5:F1}%)  Cnt={wr.Value.Cnt}");
        }

        // SMT sibling check (assuming adjacent logical CPUs 2k / 2k+1 share physical core on x86-64 SMT)
        long wrkOnMainCore = 0, wrkOnMainSmtSibling = 0, wrkTotalCoreSamples = workerCpuSamples.Sum();
        var mainActiveCores = Enumerable.Range(0, numCpus).Where(c => mainCpuSamples[c] > mainTotal * 0.05).ToList();
        foreach (int c in mainActiveCores)
        {
            wrkOnMainCore += workerCpuSamples[c];
            int sib = c ^ 1;
            if (sib < numCpus) wrkOnMainSmtSibling += workerCpuSamples[sib];
        }
        Log($"  Main Hot Cores (>5%): {string.Join(" ", mainActiveCores.Select(c => $"C{c}:{100.0 * mainCpuSamples[c] / Math.Max(1, mainTotal):F0}%"))}");
        Log($"  Worker Samples on Main Hot Cores={wrkOnMainCore} ({100.0 * wrkOnMainCore / Math.Max(1, wrkTotalCoreSamples):F1}%), on SMT Siblings={wrkOnMainSmtSibling} ({100.0 * wrkOnMainSmtSibling / Math.Max(1, wrkTotalCoreSamples):F1}%)");

        // Section 3: Main Thread Module Breakdown & Top Inclusive/Exclusive Frames
        long md = Math.Max(1, mainStacked);
        Log($"\n## 3. Main Thread Subsystem Cost Buckets (Inclusive Subtrees, Stacked={mainStacked})");
        foreach (var kv in mainBuckets.OrderByDescending(x => x.Value))
            Log($"  {kv.Key,-60} {kv.Value,6} ({100.0 * kv.Value / md,5:F2}%)");

        Log($"\n## 3b. Main Thread Exclusive Modules (Stacked={mainStacked})");
        foreach (var kv in mainExclMod.OrderByDescending(x => x.Value).Take(14))
            Log($"  {kv.Key,-30} {kv.Value,6} ({100.0 * kv.Value / md,5:F2}%)");

        Log($"\n## 4. Main Thread Top 35 INCLUSIVE Frames (Stacked={mainStacked})");
        foreach (var kv in mainIncl.OrderByDescending(x => x.Value).Take(35))
            Log($"  {kv.Value,6} ({100.0 * kv.Value / md,5:F2}%)  {kv.Key}");

        Log($"\n## 4b. GameAssembly.dll Top 30 INCLUSIVE Functions on Main Thread (AI/Combat/Scripts)");
        foreach (var kv in mainGaIncl.OrderByDescending(x => x.Value).Take(30))
            Log($"  {kv.Value,6} ({100.0 * kv.Value / md,5:F2}%)  {kv.Key}");

        Log($"\n## 4c. UnityPlayer.dll Top 25 INCLUSIVE Functions on Main Thread (Engine/Render/Anim/Phys)");
        foreach (var kv in mainUpIncl.OrderByDescending(x => x.Value).Take(25))
            Log($"  {kv.Value,6} ({100.0 * kv.Value / md,5:F2}%)  {kv.Key}");

        Log($"\n## 5. Main Thread Top 25 EXCLUSIVE Leaf Frames (Stacked={mainStacked})");
        foreach (var kv in mainExcl.OrderByDescending(x => x.Value).Take(25))
            Log($"  {kv.Value,6} ({100.0 * kv.Value / md,5:F2}%)  {kv.Key}");

        Log($"\n## 6. Plugin Native (SPTMultiCoreAI_Native) Main Thread Summary");
        long natExclTot = mainNativeExcl.Values.Sum();
        Log($"  Native Exclusive Total = {natExclTot} ({100.0 * natExclTot / md:F2}% of Main stacked)");
        Log("  Entry Points (outermost native frame <- caller):");
        foreach (var kv in mainNativeEntry.OrderByDescending(x => x.Value).Take(15))
            Log($"    {kv.Value,6} ({100.0 * kv.Value / md,5:F2}%)  {kv.Key}");
        Log("  Native Exclusive Leaf Frames:");
        foreach (var kv in mainNativeExcl.OrderByDescending(x => x.Value).Take(12))
            Log($"    {kv.Value,6} ({100.0 * kv.Value / md,5:F2}%)  {kv.Key}");

        if (mainWaitJobCallers.Count > 0)
        {
            Log($"\n## 7. Main Thread WaitForJobGroup Top 12 Callers");
            foreach (var kv in mainWaitJobCallers.OrderByDescending(x => x.Value).Take(12))
                Log($"  {kv.Value,6} ({100.0 * kv.Value / md,5:F2}%)  {kv.Key}");
        }

        // Section 8: Worker & Render Thread Top Exclusive
        long wd = Math.Max(1, workerTids.Sum(t => thrStacked.GetValueOrDefault(t)));
        Log($"\n## 8. Job.Workers Top 15 Exclusive Frames (Stacked={wd})");
        foreach (var kv in workerExcl.OrderByDescending(x => x.Value).Take(15))
            Log($"  {kv.Value,6} ({100.0 * kv.Value / wd,5:F2}%)  {kv.Key}");

        long gd = Math.Max(1, thrStacked.GetValueOrDefault(gfxTid));
        if (gfxTid > 0 && thrStacked.GetValueOrDefault(gfxTid) > 0)
        {
            Log($"\n## 8b. UnityGfxDeviceWorker (Render Thread) Breakdown (Stacked={gd})");
            Log("  Top Modules:");
            foreach (var kv in gfxExclMod.OrderByDescending(x => x.Value).Take(8))
                Log($"    {kv.Key,-30} {kv.Value,6} ({100.0 * kv.Value / gd,5:F2}%)");
            Log("  Top 12 Exclusive Frames:");
            foreach (var kv in gfxExcl.OrderByDescending(x => x.Value).Take(12))
                Log($"    {kv.Value,6} ({100.0 * kv.Value / gd,5:F2}%)  {kv.Key}");
        }

        // Section 9: 1s Timeline
        Log("\n## 9. Per-Second Timeline (1s buckets)");
        Log($"{"Sec",4} | {"EFT_Cores",9} | {"MainBusy%",9} | {"EftStk",7} | {"StkCov%",7} | {"MainStk",7} | {"RustSpin",8} | {"UpQueue",7}");
        Log(new string('-', 80));
        foreach (var kv in timeline)
        {
            var v = kv.Value;
            double eftC = v[0] / sampleHz;
            double mainB = 100.0 * v[2] / sampleHz;
            double cov = 100.0 * v[1] / Math.Max(1, v[0]);
            Log($"{kv.Key,4} | {eftC,9:F2} | {mainB,8:F1}% | {v[1],7} | {cov,6:F1}% | {v[3],7} | {v[4],8} | {v[5],7}");
        }

        if (deepCombat)
        {
            Log("\n## 10. DEEP COMBAT DRILL-DOWN (--deep-combat)");
            Log("\n--- 10a. Audio / FMOD / MetaXR Top 20 Call Chains ---");
            foreach (var kv in audioChains.OrderByDescending(x => x.Value).Take(20))
                Log($"  {kv.Value,5} ({100.0 * kv.Value / md,5:F2}%)  {kv.Key}");

            Log("\n--- 10b. Animation (UpdateAvatars / PlayableGraph) Top 20 Leaf Chains ---");
            foreach (var kv in animChains.OrderByDescending(x => x.Value).Take(20))
                Log($"  {kv.Value,5} ({100.0 * kv.Value / md,5:F2}%)  {kv.Key}");

            Log("\n--- 10c. EFT.Player.LateUpdate Direct Callees (Top 15) ---");
            foreach (var kv in lateUpdateCallees.OrderByDescending(x => x.Value).Take(15))
                Log($"  {kv.Value,5} ({100.0 * kv.Value / md,5:F2}%)  {kv.Key}");

            Log("\n--- 10d. EFT.Player.UpdateTick Direct Callees (Top 15) ---");
            foreach (var kv in updateTickCallees.OrderByDescending(x => x.Value).Take(15))
                Log($"  {kv.Value,5} ({100.0 * kv.Value / md,5:F2}%)  {kv.Key}");

            Log("\n--- 10e. detour_hostility_update Callees (Top 12) ---");
            foreach (var kv in hostilityCallees.OrderByDescending(x => x.Value).Take(12))
                Log($"  {kv.Value,5} ({100.0 * kv.Value / md,5:F2}%)  {kv.Key}");

            Log("\n--- 10f. GA!0x25B6CD0 Call Chains (Top 10) ---");
            foreach (var kv in mystery25B6CD0Chains.OrderByDescending(x => x.Value).Take(10))
                Log($"  {kv.Value,5} ({100.0 * kv.Value / md,5:F2}%)  {kv.Key}");

            Log("\n--- 10g. Per-Second Combat Hotspot Timeline (Audio / Anim / Hostility samples) ---");
            foreach (var kv in timeline)
            {
                if (kv.Value[3] == 0) continue;
                int s = kv.Key;
                Log($"  t={s,2}s (MainStk={kv.Value[3],4}): Audio={audioSecCounts.GetValueOrDefault(s),4} ({100.0 * audioSecCounts.GetValueOrDefault(s) / kv.Value[3],4:F1}%) | Anim={animSecCounts.GetValueOrDefault(s),4} ({100.0 * animSecCounts.GetValueOrDefault(s) / kv.Value[3],4:F1}%) | Hostility={hostilitySecCounts.GetValueOrDefault(s),4}");
            }
        }

        if (!string.IsNullOrEmpty(outPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outPath) ?? ".");
            string content = outPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                ? $"# WPR Trace Report: `{Path.GetFileName(inputPath)}`\n\n```text\n{sb}\n```\n"
                : sb.ToString();
            File.WriteAllText(outPath, content, Encoding.UTF8);
            Console.WriteLine($"\n[EtlAnalyzer] Report saved -> {outPath}");
        }

        if (!string.IsNullOrEmpty(indexPath))
        {
            AppendIndexRow(
                indexPath,
                Path.GetFileName(inputPath),
                outPath != null ? Path.GetFileName(outPath) : "-",
                durSec,
                eftCovPct,
                eftAvgCores,
                100.0 * mainTotal / (durSec * sampleHz),
                trackedMs > 0 ? 100.0 * mainWaitMs / trackedMs : 0.0,
                totalEstIdleCores,
                100.0 * mainBuckets["AI_Brain (BotsController/AITask/BotOwner/AICore/Path)"] / md,
                100.0 * mainBuckets["AI_Body_Script (Player.UpdateTick/LateUpdate/Visual/Arms)"] / md,
                100.0 * mainBuckets["Animation (UpdateAvatars/PlayableGraph/SkinnedMesh)"] / md,
                100.0 * mainBuckets["Physics_Raycast_Sync (SyncTransforms/Raycast/SimpleCC)"] / md,
                100.0 * mainBuckets["Render_Camera_Shadow_Light (Camera.Render/Cull/Shadow/Light)"] / md,
                100.0 * natExclTot / md);
        }

        if (strictCoverage && lowCoverage)
            return 10;

        return 0;
    }

    private static void AppendIndexRow(
        string indexPath,
        string traceFile,
        string reportFile,
        double durSec,
        double stkCovPct,
        double eftCores,
        double mainBusyPct,
        double mainWaitPct,
        double idleCores,
        double brainPct,
        double bodyPct,
        double animPct,
        double physPct,
        double rendPct,
        double natExclPct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(indexPath) ?? ".");
        bool writeHeader = !File.Exists(indexPath);
        var line = new StringBuilder();
        if (writeHeader)
        {
            line.AppendLine("# WPR Trace Summary Index (AI-Ready)");
            line.AppendLine();
            line.AppendLine("| Time | Trace | Report | Dur(s) | StkCov% | EFT Cores | MainBusy% | MainWait% | IdleCores | Brain% | Body% | Anim% | Phys% | Render% | NativeExcl% |");
            line.AppendLine("| :--- | :--- | :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |");
        }
        string covTag = stkCovPct < StackCoverageWarnThresholdPct ? $"**{stkCovPct:F1}% LOW**" : $"{stkCovPct:F1}%";
        line.AppendLine(
            $"| {DateTime.Now:yyyy-MM-dd HH:mm} | `{traceFile}` | `{reportFile}` | {durSec:F1} | {covTag} | {eftCores:F2} | {mainBusyPct:F1}% | {mainWaitPct:F1}% | {idleCores:F2} | {brainPct:F1}% | {bodyPct:F1}% | {animPct:F1}% | {physPct:F1}% | {rendPct:F1}% | {natExclPct:F2}% |");
        File.AppendAllText(indexPath, line.ToString(), Encoding.UTF8);
    }

    /// <summary>
    /// Direct raw ETW inspection (before TraceLog conversion) to diagnose StackWalk drops / buffer limits.
    /// </summary>
    private static int RunRawEtwDiag(string etlPath)
    {
        Console.WriteLine($"=== RAW ETW DIAGNOSTIC: {Path.GetFileName(etlPath)} ===");
        var secSample = new SortedDictionary<int, long>();
        var secCsw = new SortedDictionary<int, long>();
        var secReady = new SortedDictionary<int, long>();
        var secStack = new SortedDictionary<int, long>();
        var eventTypesAfter12s = new Dictionary<string, long>();
        double lastStackMs = 0;
        long totalEvents = 0;

        using var source = new ETWTraceEventSource(etlPath);
        Console.WriteLine($"SessionStart={source.SessionStartTime:yyyy-MM-dd HH:mm:ss} | Duration={source.SessionDuration.TotalSeconds:F2}s | EventsLost={source.EventsLost}");

        source.Kernel.PerfInfoSample += d =>
        {
            int s = Math.Max(0, (int)(d.TimeStampRelativeMSec / 1000.0));
            secSample[s] = secSample.GetValueOrDefault(s) + 1;
        };
        source.Kernel.ThreadCSwitch += d =>
        {
            int s = Math.Max(0, (int)(d.TimeStampRelativeMSec / 1000.0));
            secCsw[s] = secCsw.GetValueOrDefault(s) + 1;
        };
        source.Kernel.DispatcherReadyThread += d =>
        {
            int s = Math.Max(0, (int)(d.TimeStampRelativeMSec / 1000.0));
            secReady[s] = secReady.GetValueOrDefault(s) + 1;
        };
        source.Kernel.StackWalkStack += d =>
        {
            int s = Math.Max(0, (int)(d.TimeStampRelativeMSec / 1000.0));
            secStack[s] = secStack.GetValueOrDefault(s) + 1;
            if (d.TimeStampRelativeMSec > lastStackMs) lastStackMs = d.TimeStampRelativeMSec;
        };
        source.AllEvents += d =>
        {
            totalEvents++;
            if (d.TimeStampRelativeMSec > 12000.0 && d.EventName != "PerfInfo/Sample")
            {
                string key = $"{d.ProviderName}:{d.EventName}";
                eventTypesAfter12s[key] = eventTypesAfter12s.GetValueOrDefault(key) + 1;
            }
        };

        source.Process();

        Console.WriteLine($"Total Raw ETW Events = {totalEvents:N0} | EventsLost(after)={source.EventsLost} | LastStackWalk={lastStackMs / 1000.0:F2}s");
        Console.WriteLine($"{"Sec",4} | {"Samples",9} | {"CSwitch",9} | {"ReadyThr",9} | {"StackWalk",10} | {"Stack/(S+C+R)",13}");
        var allSecs = new SortedSet<int>(secSample.Keys);
        allSecs.UnionWith(secStack.Keys);
        allSecs.UnionWith(secCsw.Keys);
        foreach (int s in allSecs)
        {
            long sp = secSample.GetValueOrDefault(s);
            long cw = secCsw.GetValueOrDefault(s);
            long rd = secReady.GetValueOrDefault(s);
            long sw = secStack.GetValueOrDefault(s);
            double ratio = 100.0 * sw / Math.Max(1, sp + cw + rd);
            Console.WriteLine($"{s,4} | {sp,9:N0} | {cw,9:N0} | {rd,9:N0} | {sw,10:N0} | {ratio,12:F1}%");
        }
        if (eventTypesAfter12s.Count > 0)
        {
            Console.WriteLine("\nNon-Sample events after t=12s (top 15):");
            foreach (var kv in eventTypesAfter12s.OrderByDescending(x => x.Value).Take(15))
                Console.WriteLine($"  {kv.Value,8:N0}  {kv.Key}");
        }
        return 0;
    }

    private static string? DetectGameDir()
    {
        // Walk up from current dir / executable dir looking for EscapeFromTarkov.exe
        var seeds = new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory };
        foreach (var seed in seeds)
        {
            var cur = new DirectoryInfo(seed);
            for (int depth = 0; depth < 8 && cur != null; depth++, cur = cur.Parent)
            {
                if (File.Exists(Path.Combine(cur.FullName, "GameAssembly.dll")) &&
                    File.Exists(Path.Combine(cur.FullName, "UnityPlayer.dll")))
                {
                    return cur.FullName;
                }
            }
        }
        return null;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("SPT-MultiCore-AI EtlAnalyzer (V26-T1)");
        Console.WriteLine("Usage:");
        Console.WriteLine("  EtlAnalyzer <trace.etl|trace.etlx> [options]");
        Console.WriteLine("Options:");
        Console.WriteLine("  --out <path>          Write report text to file");
        Console.WriteLine("  --game-dir <path>     Override EFT root directory (auto-detected by default)");
        Console.WriteLine("  --process <name>      Target process name substring (default: EscapeFromTarkov)");
        Console.WriteLine("  --reconvert           Force reconvert .etl -> .etlx");
        Console.WriteLine("  --no-il2cpp           Skip LibCpp2IL GameAssembly symbol loading (faster)");
        Console.WriteLine("  --strict-coverage     Exit code 10 if stack coverage < 90%");
        Console.WriteLine("  --diag-raw            Inspect raw ETW Sample/CSwitch/Ready/StackWalk counts per second");
    }
}
