using System.Collections;
using LibCpp2IL;
using Microsoft.Diagnostics.Symbols;
using Microsoft.Diagnostics.Tracing.Etlx;

namespace EtlAnalyzer;

internal sealed class SymbolResolver
{
    public readonly struct FuncRange
    {
        public readonly uint Start;
        public readonly uint End;
        public readonly string Name;

        public FuncRange(uint start, uint end, string name)
        {
            Start = start;
            End = end;
            Name = name;
        }
    }

    private static readonly Dictionary<uint, string> KnownUnityPlayerNames = new()
    {
        [0x00F9BE0] = "FMOD::SystemI::update",
        [0x040EF30] = "ParticleSystem::WaitOrFinalize",
        [0x0414850] = "PreLateUpdate.ParticleSystemBeginUpdateAll",
        [0x0419C76] = "ParticleSystemManager::UpdateAll",
        [0x08EFD20] = "Animator::UpdateAvatars [M4-U1a]",
        [0x08F14B2] = "Animator::Update(dt)",
        [0x0A33AF0] = "AudioSource::Update",
        [0x0A3B930] = "PostLateUpdate.UpdateAudio",
        [0x0CBB8D0] = "Collider::GetBounds",
        [0x0CD9AB0] = "PhysicsManager::SyncTransformsInternal",
        [0x0CE6ED0] = "PhysicsManager::SyncTransformsIfAutoSyncEnabled [P1-01]",
        [0x0CF3650] = "PhysicsManager::SyncTransforms",
        [0x0CFB600] = "PhysicsScene::Raycast",
        [0x0E2BDE0] = "Graphics::ExecuteCommandBuffer_ICALL",
        [0x0E55FC0] = "Renderer::GetBounds_ICALL",
        [0x10CCD80] = "DirectorUpdateAnimation::PlayableGraph",
        [0x10CD10D] = "DirectorUpdateAnimation::WaitPlayableGraph",
        [0x10CD1F1] = "DirectorUpdateAnimation::UpdateAvatars",
        [0x10CEAD0] = "PlayableGraph::PrepareFrameJob [M4-U1b]",
        [0x10D47AB] = "PlayableGraph::TraverseNodes",
        [0x1167860] = "Transform::SetRotation",
        [0x1171C43] = "Transform::SyncJobFence",
        [0x120BBE0] = "UpdateAllRenderers_Entry",
        [0x12BC570] = "UpdateAllRenderers::WaitBounds",
        [0x12DE0BE] = "MeshRenderer::ExtractRenderNode",
        [0x12E13D0] = "RenderNodeQueue::WaitJobs",
        [0x12E8E40] = "LODGroupManager::CalculateLODMask",
        [0x12E9340] = "LODGroupManager::CalculateLODsJob [M4-U4]",
        [0x12E9490] = "LODGroupManager::CalculateLODs [v2.5-OpticLod]",
        [0x136DD43] = "Graphics::ExecuteCommandBuffer",
        [0x137F210] = "RenderNodeQueue::Sync",
        [0x13E4336] = "Camera::Cull_ShadowCull1",
        [0x13E4411] = "Camera::Cull_ShadowCull2",
        [0x13EBDC9] = "Camera::Cull_ShadowEntry",
        [0x14166D0] = "MeshRenderer::ExtractRenderNodesLoop",
        [0x1416850] = "Camera::Render_BatchingWait",
        [0x1417080] = "GetLightManager",
        [0x1418C48] = "Camera::OpticOrSubCamRender",
        [0x1419C20] = "UpdateAllRenderers::Update",
        [0x143AE80] = "Camera::Cull_CountLights [M4-U3]",
        [0x143B8A0] = "Camera::Cull_UmbraOcclusion",
        [0x144CD49] = "Camera::Cull_Entry",
        [0x144D036] = "Camera::Render_Entry",
        [0x14532B0] = "Camera::PrepareScene",
        [0x146C360] = "ShadowCull::Dispatch",
        [0x1470370] = "Camera::Cull_RendererFlagsScan [v2.2-U2]",
        [0x1479560] = "LightManager::CullLights [v2.5-LightOpt]",
        [0x14DC540] = "JobQueue::Steal [M4-U2/v2.2-U1]",
        [0x14E2250] = "JobQueue::WaitForJobGroupID",
        [0x14E2BC2] = "JobQueue::ScheduleJob",
        [0x14E34A0] = "JobQueue::ScheduleGroup",
        [0x14E35C0] = "JobQueue::ScheduleInternal",
        [0x14E4140] = "JobQueue::WaitForJobGroup_Inner",
        [0x152FBFD] = "GfxDeviceClient::RingBufWait",
        [0x1533691] = "WaitOnAddress_Thunk",
        [0x18447A0] = "FMOD::System::update",
        [0x1856F30] = "FMOD::ChannelGroupI::updateVolume",
    };

    private readonly TraceLog _log;
    private readonly FuncRange[] _gaRanges;
    private readonly FuncRange[] _upRanges;
    private readonly FuncRange[] _natRanges;
    private readonly List<(ulong Base, ulong End, string Name)> _modTable = new();
    private readonly Dictionary<CodeAddressIndex, (string Mod, string Sym, ulong RelRva)> _cache = new();

    public ulong GaBase { get; }
    public ulong GaEnd { get; }
    public ulong UpBase { get; }
    public ulong UpEnd { get; }
    public ulong NatBase { get; }
    public ulong NatEnd { get; }
    public bool NativePdbLoaded { get; }

    public SymbolResolver(TraceLog log, TraceProcess targetProc, string? gameDir, bool loadIl2Cpp)
    {
        _log = log;

        string gaPath = !string.IsNullOrEmpty(gameDir) ? Path.Combine(gameDir, "GameAssembly.dll") : "";
        string upPath = !string.IsNullOrEmpty(gameDir) ? Path.Combine(gameDir, "UnityPlayer.dll") : "";
        string natPluginDir = !string.IsNullOrEmpty(gameDir) ? Path.Combine(gameDir, @"BepInEx\plugins\SPTMultiCoreAI") : "";
        string natPath = !string.IsNullOrEmpty(natPluginDir) ? Path.Combine(natPluginDir, "SPTMultiCoreAI_Native.dll") : "";
        string natReleaseDir = !string.IsNullOrEmpty(gameDir)
            ? Path.Combine(gameDir, @"SPT-MultiCore-AI\native\spt_multicore_native\target\release")
            : "";

        foreach (var m in targetProc.LoadedModules)
        {
            if (m.ImageBase == 0 || m.ModuleFile == null || m.ModuleFile.ImageSize <= 0) continue;
            ulong b = (ulong)m.ImageBase;
            ulong e = b + (ulong)m.ModuleFile.ImageSize;
            _modTable.Add((b, e, m.Name));
            if (m.Name.Equals("gameassembly", StringComparison.OrdinalIgnoreCase)) { GaBase = b; GaEnd = e; }
            else if (m.Name.Equals("unityplayer", StringComparison.OrdinalIgnoreCase)) { UpBase = b; UpEnd = e; }
            else if (m.Name.Equals("sptmulticoreai_native", StringComparison.OrdinalIgnoreCase)) { NatBase = b; NatEnd = e; }
        }
        _modTable.Sort((a, b) => a.Base.CompareTo(b.Base));

        // Try local-only PDB symbol resolution for SPTMultiCoreAI_Native.dll (no network symbol servers!)
        bool pdbOk = false;
        var localSymDirs = new List<string>();
        if (Directory.Exists(natPluginDir)) localSymDirs.Add(natPluginDir);
        if (Directory.Exists(natReleaseDir)) localSymDirs.Add(natReleaseDir);
        if (localSymDirs.Count > 0)
        {
            try
            {
                using var symLog = new StringWriter();
                using var symReader = new SymbolReader(symLog, string.Join(";", localSymDirs))
                {
                    SecurityCheck = _ => true
                };
                foreach (var mod in targetProc.LoadedModules)
                {
                    if (mod.ModuleFile != null &&
                        mod.Name.Equals("sptmulticoreai_native", StringComparison.OrdinalIgnoreCase))
                    {
                        log.CodeAddresses.LookupSymbolsForModule(symReader, mod.ModuleFile);
                        pdbOk = true;
                        break;
                    }
                }
            }
            catch
            {
                pdbOk = false;
            }
        }
        NativePdbLoaded = pdbOk;

        Dictionary<uint, string>? gaMap = null;
        if (loadIl2Cpp && File.Exists(gaPath) && File.Exists(upPath) && !string.IsNullOrEmpty(gameDir))
        {
            string metaPath = Path.Combine(gameDir, @"EscapeFromTarkov_Data\il2cpp_data\Metadata\global-metadata.dat");
            string dataPath = Path.Combine(gameDir, "EscapeFromTarkov_Data");
            if (File.Exists(metaPath) && Directory.Exists(dataPath))
            {
                try
                {
                    gaMap = LoadGameAssemblySymbols(gaPath, upPath, metaPath, dataPath);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[Warn] LibCpp2IL symbol load skipped: {ex.Message}");
                }
            }
        }

        _gaRanges = LoadPdata(gaPath, "GA", gaMap);
        _upRanges = LoadPdata(upPath, "UP", KnownUnityPlayerNames);
        for (int i = 0; i < _upRanges.Length; i++)
        {
            if (_upRanges[i].Name.Contains('[')) continue;
            foreach (var kv in KnownUnityPlayerNames)
            {
                if (kv.Key >= _upRanges[i].Start && kv.Key < _upRanges[i].End)
                {
                    _upRanges[i] = new FuncRange(_upRanges[i].Start, _upRanges[i].End, $"UP!0x{_upRanges[i].Start:X} [~{kv.Value}]");
                    break;
                }
            }
        }
        _natRanges = LoadPdata(natPath, "Native");
    }

    public (string Mod, string Sym, ulong RelRva) Resolve(CodeAddressIndex cai)
    {
        if (_cache.TryGetValue(cai, out var cached)) return cached;

        var ca = _log.CodeAddresses;
        ulong addr = ca.Address(cai);
        var modFile = ca.ModuleFile(cai);
        string mod = modFile?.Name ?? "";
        var mi = ca.MethodIndex(cai);
        string pdbSym = mi != MethodIndex.Invalid ? ca.Methods.FullMethodName(mi) : "";
        ulong rel = modFile != null && addr >= modFile.ImageBase ? addr - modFile.ImageBase : 0;

        string sym;
        if (GaBase != 0 && addr >= GaBase && addr < GaEnd)
        {
            mod = "GameAssembly";
            rel = addr - GaBase;
            sym = _gaRanges.Length > 0 ? LookupPdata(_gaRanges, (uint)rel, "GA") : $"GA!+0x{rel:X}";
        }
        else if (UpBase != 0 && addr >= UpBase && addr < UpEnd)
        {
            mod = "UnityPlayer";
            rel = addr - UpBase;
            sym = _upRanges.Length > 0 ? LookupPdata(_upRanges, (uint)rel, "UP") : $"UP!+0x{rel:X}";
        }
        else if (NatBase != 0 && addr >= NatBase && addr < NatEnd)
        {
            mod = "SPTMultiCoreAI_Native";
            rel = addr - NatBase;
            bool usefulPdb = !string.IsNullOrEmpty(pdbSym) &&
                             !pdbSym.Equals("__ImageBase", StringComparison.OrdinalIgnoreCase) &&
                             !pdbSym.EndsWith("!__ImageBase", StringComparison.OrdinalIgnoreCase);
            if (usefulPdb)
            {
                sym = pdbSym.Contains('!') ? pdbSym : $"Native!{pdbSym}";
            }
            else
            {
                sym = _natRanges.Length > 0 ? LookupPdata(_natRanges, (uint)rel, "Native") : $"Native!+0x{rel:X}";
            }
        }
        else
        {
            if (string.IsNullOrEmpty(mod))
            {
                int lo = 0, hi = _modTable.Count - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (addr < _modTable[mid].Base) hi = mid - 1;
                    else if (addr >= _modTable[mid].End) lo = mid + 1;
                    else
                    {
                        mod = _modTable[mid].Name;
                        rel = addr - _modTable[mid].Base;
                        break;
                    }
                }
                if (string.IsNullOrEmpty(mod))
                    mod = addr >= 0xFFFF800000000000UL ? "kernel" : "JIT/Dynamic";
            }

            if (!string.IsNullOrEmpty(pdbSym))
            {
                sym = pdbSym.Contains('!') ? pdbSym : $"{mod}!{pdbSym}";
            }
            else if (rel > 0)
            {
                sym = $"{mod}!+0x{rel:X}";
            }
            else
            {
                sym = $"{mod}!0x{addr:X}";
            }
        }

        var res = (mod, sym, rel);
        _cache[cai] = res;
        return res;
    }

    private static FuncRange[] LoadPdata(string pePath, string prefix, Dictionary<uint, string>? nameMap = null)
    {
        if (string.IsNullOrEmpty(pePath) || !File.Exists(pePath)) return Array.Empty<FuncRange>();
        using var fs = File.OpenRead(pePath);
        using var br = new BinaryReader(fs);
        fs.Position = 0x3C;
        int peOff = br.ReadInt32();
        fs.Position = peOff + 6;
        ushort numSec = br.ReadUInt16();
        fs.Position = peOff + 20;
        ushort optSize = br.ReadUInt16();
        long optStart = peOff + 24;
        fs.Position = optStart;
        ushort magic = br.ReadUInt16();
        long ddOff = optStart + (magic == 0x20B ? 112 : 96);
        fs.Position = ddOff + 3 * 8;
        uint exRva = br.ReadUInt32();
        uint exSize = br.ReadUInt32();
        if (exRva == 0 || exSize == 0) return Array.Empty<FuncRange>();

        long secStart = optStart + optSize;
        uint exFileOff = 0;
        for (int i = 0; i < numSec; i++)
        {
            fs.Position = secStart + i * 40 + 8;
            uint vSize = br.ReadUInt32();
            uint vAddr = br.ReadUInt32();
            uint rSize = br.ReadUInt32();
            uint rPtr = br.ReadUInt32();
            if (exRva >= vAddr && exRva < vAddr + Math.Max(vSize, rSize))
            {
                exFileOff = rPtr + (exRva - vAddr);
                break;
            }
        }
        if (exFileOff == 0) return Array.Empty<FuncRange>();

        fs.Position = exFileOff;
        int count = (int)(exSize / 12);
        var list = new List<FuncRange>(count);
        for (int i = 0; i < count; i++)
        {
            uint start = br.ReadUInt32();
            uint end = br.ReadUInt32();
            br.ReadUInt32();
            if (start == 0 && end == 0) continue;
            string name = (nameMap != null && nameMap.TryGetValue(start, out var mapped))
                ? $"{prefix}!0x{start:X} [{mapped}]"
                : $"{prefix}!0x{start:X}";
            list.Add(new FuncRange(start, end, name));
        }
        list.Sort((a, b) => a.Start.CompareTo(b.Start));
        return list.ToArray();
    }

    private static string LookupPdata(FuncRange[] ranges, uint rva, string prefix)
    {
        int lo = 0, hi = ranges.Length - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (rva < ranges[mid].Start) hi = mid - 1;
            else if (rva >= ranges[mid].End) lo = mid + 1;
            else return ranges[mid].Name;
        }
        return $"{prefix}+0x{rva:X}";
    }

    private static Dictionary<uint, string> LoadGameAssemblySymbols(
        string gaPath, string upPath, string metaPath, string dataPath)
    {
        var map = new Dictionary<uint, string>(200_000);
        var origOut = Console.Out;
        try
        {
            Console.SetOut(TextWriter.Null);
            LibCpp2IlBinaryRegistry.RegisterBuiltInBinarySupport();
            var ver = LibCpp2IlMain.DetermineUnityVersion(upPath, dataPath);
            var ctx = LibCpp2IlMain.LoadFromFileAsContext(gaPath, metaPath, ver);
            foreach (var m in ctx.Metadata.methodDefs)
            {
                if (m.Rva == 0) continue;
                uint r = (uint)m.Rva;
                string decl = m.DeclaringType != null
                    ? (string.IsNullOrEmpty(m.DeclaringType.Namespace)
                        ? m.DeclaringType.Name ?? "<anon>"
                        : $"{m.DeclaringType.Namespace}.{m.DeclaringType.Name}")
                    : "<global>";
                if (!map.ContainsKey(r)) map[r] = $"{decl}.{m.Name}";
            }
            var prop = ctx.Binary.GetType().GetProperty("ConcreteGenericImplementationsByAddress");
            if (prop?.GetValue(ctx.Binary) is IDictionary genDict)
            {
                ulong imgBase = 0x180000000UL;
                var imgProp = ctx.Binary.GetType().GetProperty("ImageBase");
                if (imgProp?.GetValue(ctx.Binary) is ulong ib && ib > 0) imgBase = ib;
                foreach (DictionaryEntry de in genDict)
                {
                    if (de.Key is ulong va && va > imgBase)
                    {
                        uint r = (uint)(va - imgBase);
                        if (!map.ContainsKey(r) && de.Value is IEnumerable specs)
                        {
                            foreach (var sp in specs)
                            {
                                map[r] = sp?.ToString() ?? $"Generic_0x{r:X}";
                                break;
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            Console.SetOut(origOut);
        }
        return map;
    }
}
