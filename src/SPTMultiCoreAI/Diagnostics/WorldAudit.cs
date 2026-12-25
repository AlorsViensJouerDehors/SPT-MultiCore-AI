using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using EFT;
using EFT.CameraControl;
using EFT.Interactive;
using SPTMultiCoreAI.Core;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;

namespace SPTMultiCoreAI.Diagnostics;

/// <summary>
/// M3-Pre One-Shot World & Loose Loot Census (ZERO per-frame overhead).
/// Triggered once automatically in raid (works for BOTH 0-AI and 30-AI raids) and manually alongside EngineAudit.
/// Inspects Loose Loot (LootItems), Containers/WIOs, Scene Renderers & Shadow Casters, Realtime Lights,
/// Non-AI Animators/Rigidbodies, Top 30 Active MonoBehaviour Instance Counts, and Quality/Camera/GC config.
/// </summary>
internal static class WorldAudit
{
    internal static string LastShortStatus { get; private set; } = "Pending";

    internal static void RunAndSave(string triggerReason)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var sb = new StringBuilder(8192);

        Vector3 mainPos = RaidContext.MainPlayer != null ? RaidContext.MainPlayer.Position : Vector3.zero;

        sb.AppendLine($"# M3-Pre World & Loose Loot Census ({triggerReason})");
        sb.AppendLine();
        sb.AppendLine($"- **Timestamp (Local)**: `{DateTime.Now:yyyy-MM-dd HH:mm:ss}`");
        sb.AppendLine($"- **Scene**: `{RaidContext.ActiveSceneName}` | **Alive AI**: `{RaidContext.AliveAiCount}` | **Stage**: `{ModConfig.M1Stage.Value}` (`{ModConfig.ActiveM1SummaryTag()}`)");
        sb.AppendLine($"- **Player Pos**: `({mainPos.x:F1}, {mainPos.y:F1}, {mainPos.z:F1})`");
        sb.AppendLine();

        int lootTotal = 0;
        int lootShadowRenderers = 0;
        int totalSceneShadowCasters = 0;
        int realtimeShadowLights = 0;

        // ==================== 1. LOOSE LOOT DEEP CENSUS ====================
        sb.AppendLine("## 1. Loose Loot Deep Census (`GameWorld.LootItems`)");
        try
        {
            var gw = RaidContext.GameWorld;
            if (gw == null)
            {
                sb.AppendLine("- `GameWorld` is null.");
            }
            else
            {
                int lootListCount = gw.LootList?.Count ?? -1;
                int allLootCount = gw.AllLoot?.Count ?? -1;
                int questListCount = gw._questLootItems?.Count ?? -1;
                var lootItems = gw.LootItems;
                lootTotal = lootItems?.Count ?? 0;

                sb.AppendLine($"- **`GameWorld.LootItems.Count`**: **`{lootTotal}`** | `LootList.Count`: `{lootListCount}` | `AllLoot.Count`: `{allLootCount}` | `_questLootItems.Count`: `{questListCount}`");

                int d0_15 = 0, d15_40 = 0, d40_80 = 0, d80_150 = 0, d150p = 0;
                int questProfileTagged = 0;
                int hasCullingObj = 0, noCullingObj = 0;
                int hasVisibilityEnabled = 0;
                int physicsOn = 0, hasRb = 0, awakeRb = 0, activeBoundCol = 0;

                int totalLootRenderers = 0, enabledLootRenderers = 0, activeRenderingLootRenderers = 0;
                int visibleNowLootRenderers = 0;
                int shadowNear = 0, shadowMid = 0, shadowFar = 0;
                int totalLootLodGroups = 0;

                var byTemplate = new Dictionary<string, (int items, int renderers, int shadows)>(128);

                if (lootItems != null)
                {
                    for (int i = 0; i < lootTotal; i++)
                    {
                        LootItem li = null;
                        try { li = lootItems.GetByIndex(i); } catch { continue; }
                        if (li == null) continue;

                        Vector3 pos = Vector3.zero;
                        try { pos = li.transform.position; } catch { continue; }
                        float dist = Vector3.Distance(mainPos, pos);

                        if (dist < 15f) d0_15++;
                        else if (dist < 40f) d15_40++;
                        else if (dist < 80f) d40_80++;
                        else if (dist < 150f) d80_150++;
                        else d150p++;

                        try
                        {
                            if (li.ValidProfiles != null && li.ValidProfiles.Length > 0) questProfileTagged++;
                        }
                        catch { }

                        if (li.CullingObject != null) hasCullingObj++;
                        else noCullingObj++;

                        try { if (li.IsVisibilityEnabled) hasVisibilityEnabled++; } catch { }
                        try { if (li.IsPhysicsOn) physicsOn++; } catch { }

                        try
                        {
                            var rb = li.RigidBody;
                            if (rb != null)
                            {
                                hasRb++;
                                if (!rb.IsSleeping()) awakeRb++;
                            }
                        }
                        catch { }

                        try
                        {
                            var bc = li.BoundCollider;
                            if (bc != null && bc.enabled) activeBoundCol++;
                        }
                        catch { }

                        int itemRends = 0;
                        int itemShadows = 0;
                        try
                        {
                            var rends = li._renderers;
                            if (rends != null)
                            {
                                int rc = rends.Count;
                                for (int r = 0; r < rc; r++)
                                {
                                    var rend = rends[r];
                                    if (rend == null) continue;
                                    totalLootRenderers++;
                                    itemRends++;
                                    if (rend.enabled)
                                    {
                                        enabledLootRenderers++;
                                        if (!rend.forceRenderingOff)
                                        {
                                            activeRenderingLootRenderers++;
                                            if (rend.isVisible) visibleNowLootRenderers++;
                                            if (rend.shadowCastingMode != ShadowCastingMode.Off)
                                            {
                                                lootShadowRenderers++;
                                                itemShadows++;
                                                if (dist < 15f) shadowNear++;
                                                else if (dist < 40f) shadowMid++;
                                                else shadowFar++;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        catch { }

                        try
                        {
                            if (li._lodGroups != null) totalLootLodGroups += li._lodGroups.Count;
                        }
                        catch { }

                        string key = li.Name ?? li.TemplateId ?? "unknown";
                        if (key.Length > 42) key = key[..42];
                        if (byTemplate.TryGetValue(key, out var agg))
                            byTemplate[key] = (agg.items + 1, agg.renderers + itemRends, agg.shadows + itemShadows);
                        else
                            byTemplate[key] = (1, itemRends, itemShadows);
                    }
                }

                sb.AppendLine($"- **Distance Buckets**: `<15m={d0_15}` | `15-40m={d15_40}` | `40-80m={d40_80}` | `80-150m={d80_150}` | `>150m={d150p}`");
                sb.AppendLine($"- **Culling Registration**: `HasCullingObject={hasCullingObj}` | **`Unculled(CullingObject==null)={noCullingObj}`** | `IsVisibilityEnabled={hasVisibilityEnabled}` | `QuestProfileTagged={questProfileTagged}`");
                sb.AppendLine($"- **Physics / Colliders**: `IsPhysicsOn={physicsOn}` | `HasRigidBody={hasRb}` | `AwakeRigidBody={awakeRb}` | `EnabledBoundCollider={activeBoundCol}`");
                sb.AppendLine($"- **Loose Loot Renderers**: `Total={totalLootRenderers}` | `Enabled={enabledLootRenderers}` | `Active(!forceOff)={activeRenderingLootRenderers}` | `isVisibleNow={visibleNowLootRenderers}` | `LODGroups={totalLootLodGroups}`");
                sb.AppendLine($"- **Loose Loot Shadow Casters (Active)**: **`Total={lootShadowRenderers}`** (`<15m={shadowNear}`, `15-40m={shadowMid}`, **`>40m={shadowFar}`**)");
                sb.AppendLine();

                if (byTemplate.Count > 0)
                {
                    sb.AppendLine("### Top 15 Loose Loot Types (by Total Renderers)");
                    sb.AppendLine("| Loot Name | Instances | Renderers | Active Shadow Casters |");
                    sb.AppendLine("| :--- | :-: | :-: | :-: |");
                    foreach (var kv in byTemplate.OrderByDescending(x => x.Value.renderers).Take(15))
                    {
                        sb.AppendLine($"| `{kv.Key}` | `{kv.Value.items}` | `{kv.Value.renderers}` | `{kv.Value.shadows}` |");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"- Loose Loot census exception: `{ex.Message}`");
        }
        sb.AppendLine();

        // ==================== 2. CONTAINERS & INTERACTIVE OBJECTS ====================
        sb.AppendLine("## 2. Containers, Doors & Culling Volumes");
        try
        {
            var containers = UnityEngine.Object.FindObjectsOfType<LootableContainer>(false);
            var wios = UnityEngine.Object.FindObjectsOfType<WorldInteractiveObject>(false);
            var dcos = UnityEngine.Object.FindObjectsOfType<DisablerCullingObject>(false);
            var ocm = UnityEngine.Object.FindObjectOfType<ObservedCullingManager>(false);
            int ocmCount = -1;
            try
            {
                if (ocm != null && ocm._observedCullingObjects != null) ocmCount = ocm._observedCullingObjects.Count;
            }
            catch { }

            int wioWithObstacle = 0;
            if (wios != null)
            {
                for (int i = 0; i < wios.Length; i++)
                {
                    try { if (wios[i] != null && wios[i].Obstacle != null && wios[i].Obstacle.enabled) wioWithObstacle++; } catch { }
                }
            }

            sb.AppendLine($"- **`LootableContainer` (active)**: `{containers?.Length ?? 0}`");
            sb.AppendLine($"- **`WorldInteractiveObject` (active, incl. Containers/Doors)**: `{wios?.Length ?? 0}` (Active `NavMeshObstacle`=`{wioWithObstacle}`)");
            sb.AppendLine($"- **`DisablerCullingObject` (active)**: `{dcos?.Length ?? 0}` | **`ObservedCullingManager._objects`**: `{ocmCount}`");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"- Containers/WIO census exception: `{ex.Message}`");
        }
        sb.AppendLine();

        // ==================== 3. WHOLE-SCENE RENDERERS, SHADOWS, LIGHTS, ANIMATORS ====================
        sb.AppendLine("## 3. Whole-Scene Renderers, Shadow Casters, Lights & Components");
        try
        {
            var allRenderers = UnityEngine.Object.FindObjectsOfType<Renderer>(false);
            int totalR = allRenderers?.Length ?? 0;
            int enabledR = 0, activeR = 0, visibleR = 0;
            int meshR = 0, skinnedR = 0, particleR = 0, otherR = 0;
            int shadowActiveMesh = 0, shadowActiveSkinned = 0, shadowActiveOther = 0;
            int shadowOnlyR = 0;

            if (allRenderers != null)
            {
                for (int i = 0; i < allRenderers.Length; i++)
                {
                    var r = allRenderers[i];
                    if (r == null) continue;

                    string rType = r.GetIl2CppType()?.Name ?? "";
                    bool isMesh = rType == "MeshRenderer";
                    bool isSkinned = rType == "SkinnedMeshRenderer";
                    bool isPart = rType == "ParticleSystemRenderer";
                    if (isMesh) meshR++;
                    else if (isSkinned) skinnedR++;
                    else if (isPart) particleR++;
                    else otherR++;

                    if (!r.enabled) continue;
                    enabledR++;
                    if (r.forceRenderingOff) continue;
                    activeR++;
                    if (r.isVisible) visibleR++;

                    var sm = r.shadowCastingMode;
                    if (sm != ShadowCastingMode.Off)
                    {
                        totalSceneShadowCasters++;
                        if (sm == ShadowCastingMode.ShadowsOnly) shadowOnlyR++;
                        if (isMesh) shadowActiveMesh++;
                        else if (isSkinned) shadowActiveSkinned++;
                        else shadowActiveOther++;
                    }
                }
            }

            sb.AppendLine($"- **All Scene Renderers (active GO)**: `Total={totalR}` (`Mesh={meshR}`, `Skinned={skinnedR}`, `Particle={particleR}`, `Other={otherR}`)");
            sb.AppendLine($"- **Active Submitting Renderers**: `Enabled={enabledR}` | `Active(!forceOff)={activeR}` | `isVisibleNow={visibleR}`");
            sb.AppendLine($"- **Active Shadow Casters (Whole Scene)**: **`Total={totalSceneShadowCasters}`** (`Mesh={shadowActiveMesh}`, `Skinned={shadowActiveSkinned}`, `Other={shadowActiveOther}`, `ShadowsOnly={shadowOnlyR}`) — LooseLoot share: `{Pct(lootShadowRenderers, totalSceneShadowCasters)}`");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"- Scene Renderer census exception: `{ex.Message}`");
        }

        try
        {
            var allLights = UnityEngine.Object.FindObjectsOfType<Light>(false);
            int totalL = allLights?.Length ?? 0;
            int enabledL = 0, dirL = 0, pointL = 0, spotL = 0;
            int shadowSoft = 0, shadowHard = 0;
            int shadowNear = 0, shadowMid = 0, shadowFar = 0;
            var shadowLightList = new List<(string name, LightType type, LightShadows shadows, float range, float dist)>();

            if (allLights != null)
            {
                for (int i = 0; i < allLights.Length; i++)
                {
                    var l = allLights[i];
                    if (l == null || !l.enabled) continue;
                    enabledL++;
                    switch (l.type)
                    {
                        case LightType.Directional: dirL++; break;
                        case LightType.Point: pointL++; break;
                        case LightType.Spot: spotL++; break;
                    }

                    if (l.shadows != LightShadows.None)
                    {
                        realtimeShadowLights++;
                        if (l.shadows == LightShadows.Soft) shadowSoft++;
                        else shadowHard++;

                        float dist = l.type == LightType.Directional ? 0f : Vector3.Distance(mainPos, l.transform.position);
                        if (l.type != LightType.Directional)
                        {
                            if (dist < 25f) shadowNear++;
                            else if (dist < 60f) shadowMid++;
                            else shadowFar++;
                        }
                        shadowLightList.Add((l.name ?? "?", l.type, l.shadows, l.range, dist));
                    }
                }
            }

            sb.AppendLine($"- **Active Scene Lights**: `Total={totalL}` | `Enabled={enabledL}` (`Dir={dirL}`, `Point={pointL}`, `Spot={spotL}`)");
            sb.AppendLine($"- **Shadow-Casting Enabled Lights**: **`Total={realtimeShadowLights}`** (`Soft={shadowSoft}`, `Hard={shadowHard}` | Non-Dir dist: `<25m={shadowNear}`, `25-60m={shadowMid}`, `>60m={shadowFar}`)");
            if (shadowLightList.Count > 0)
            {
                sb.AppendLine("  - Sample Shadow Lights (up to 10): " + string.Join("; ",
                    shadowLightList.OrderBy(x => x.dist).Take(10).Select(x => $"`{x.name}({x.type},{x.shadows},r={x.range:F0}m,d={x.dist:F0}m)`")));
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"- Scene Light census exception: `{ex.Message}`");
        }

        try
        {
            var anims = UnityEngine.Object.FindObjectsOfType<Animator>(false);
            int animTotal = anims?.Length ?? 0;
            int animEnabled = 0, animAlways = 0, animCullUpd = 0, animCullComp = 0;
            if (anims != null)
            {
                for (int i = 0; i < anims.Length; i++)
                {
                    var a = anims[i];
                    if (a == null) continue;
                    if (a.enabled) animEnabled++;
                    switch (a.cullingMode)
                    {
                        case AnimatorCullingMode.AlwaysAnimate: animAlways++; break;
                        case AnimatorCullingMode.CullUpdateTransforms: animCullUpd++; break;
                        case AnimatorCullingMode.CullCompletely: animCullComp++; break;
                    }
                }
            }

            var lodGroups = UnityEngine.Object.FindObjectsOfType<LODGroup>(false);
            var rbs = UnityEngine.Object.FindObjectsOfType<Rigidbody>(false);
            int rbAwake = 0;
            if (rbs != null)
            {
                for (int i = 0; i < rbs.Length; i++)
                {
                    try { if (rbs[i] != null && !rbs[i].IsSleeping()) rbAwake++; } catch { }
                }
            }

            sb.AppendLine($"- **Scene `Animator`s**: `Total={animTotal}` | `Enabled={animEnabled}` (`AlwaysAnimate={animAlways}`, `CullUpdateTransforms={animCullUpd}`, `CullCompletely={animCullComp}`)");
            sb.AppendLine($"- **Scene `LODGroup`s**: `{lodGroups?.Length ?? 0}` | **`Rigidbody`s**: `Total={rbs?.Length ?? 0}` (`Awake={rbAwake}`)");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"- Scene Component census exception: `{ex.Message}`");
        }
        sb.AppendLine();

        // ==================== 4. TOP 30 ACTIVE MONOBEHAVIOURS ====================
        sb.AppendLine("## 4. Top 30 Active `MonoBehaviour` Types (by Enabled Instance Count)");
        try
        {
            var mbs = UnityEngine.Object.FindObjectsOfType<MonoBehaviour>(false);
            var counts = new Dictionary<string, (int total, int enabled)>(256);
            int totalMb = mbs?.Length ?? 0;
            int enabledMb = 0;

            if (mbs != null)
            {
                for (int i = 0; i < mbs.Length; i++)
                {
                    var mb = mbs[i];
                    if (mb == null) continue;
                    bool en = false;
                    try { en = mb.enabled; } catch { }
                    if (en) enabledMb++;

                    string tName;
                    try { tName = mb.GetIl2CppType()?.FullName ?? mb.GetType().FullName ?? "?"; }
                    catch { tName = mb.GetType().Name; }

                    if (counts.TryGetValue(tName, out var c))
                        counts[tName] = (c.total + 1, c.enabled + (en ? 1 : 0));
                    else
                        counts[tName] = (1, en ? 1 : 0);
                }
            }

            sb.AppendLine($"- **Total Active-GO `MonoBehaviour`s**: `{totalMb}` (`Enabled={enabledMb}`, `DistinctTypes={counts.Count}`)");
            sb.AppendLine();
            sb.AppendLine("| # | MonoBehaviour Type | Enabled | Total |");
            sb.AppendLine("| :-: | :--- | :-: | :-: |");

            int rank = 0;
            foreach (var kv in counts.OrderByDescending(x => x.Value.enabled).ThenByDescending(x => x.Value.total).Take(30))
            {
                rank++;
                sb.AppendLine($"| {rank} | `{kv.Key}` | `{kv.Value.enabled}` | `{kv.Value.total}` |");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"- MonoBehaviour census exception: `{ex.Message}`");
        }
        sb.AppendLine();

        // ==================== 5. QUALITY, CAMERA & GC CONFIGURATION ====================
        sb.AppendLine("## 5. Unity Quality, Camera & Garbage Collector Configuration");
        try
        {
            sb.AppendLine($"- **Shadows**: `Mode={QualitySettings.shadows}`, `Res={QualitySettings.shadowResolution}`, `Dist={QualitySettings.shadowDistance:F1}m`, `Cascades={QualitySettings.shadowCascades}`");
            sb.AppendLine($"- **LOD & Lights**: `lodBias={QualitySettings.lodBias:F2}`, `maxLODLevel={QualitySettings.maximumLODLevel}`, `pixelLightCount={QualitySettings.pixelLightCount}`, `AA={QualitySettings.antiAliasing}`, `Aniso={QualitySettings.anisotropicFiltering}`");
            sb.AppendLine($"- **Async Upload**: `timeSlice={QualitySettings.asyncUploadTimeSlice}ms`, `bufferSize={QualitySettings.asyncUploadBufferSize}MB`");

            var mainCam = CameraManager.Instance?.Camera ?? Camera.main;
            if (mainCam != null)
            {
                var cullDists = mainCam.layerCullDistances;
                var nonZeroLayers = new List<string>();
                if (cullDists != null)
                {
                    for (int li = 0; li < cullDists.Length; li++)
                    {
                        if (cullDists[li] > 0.01f)
                        {
                            string ln = LayerMask.LayerToName(li);
                            if (string.IsNullOrEmpty(ln)) ln = $"L{li}";
                            nonZeroLayers.Add($"{ln}={cullDists[li]:F0}m");
                        }
                    }
                }

                sb.AppendLine($"- **Main Camera**: `{mainCam.name}`, `RenderingPath={mainCam.renderingPath}` (Actual=`{mainCam.actualRenderingPath}`), `OcclusionCulling={mainCam.useOcclusionCulling}`, `FarClip={mainCam.farClipPlane:F0}m`, `LayerCullSpherical={mainCam.layerCullSpherical}`");
                sb.AppendLine($"- **Camera LayerCullDistances (non-zero)**: `{(nonZeroLayers.Count > 0 ? string.Join(", ", nonZeroLayers) : "None (all 0 = FarClip)")}`");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"- Quality/Camera audit exception: `{ex.Message}`");
        }

        try
        {
            // Inspect UnityEngine.Scripting.GarbageCollector safely via reflection
            string gcSummary = "Unavailable";
            var gcType = typeof(Application).Assembly.GetType("UnityEngine.Scripting.GarbageCollector");
            if (gcType != null)
            {
                object gcMode = gcType.GetProperty("GCMode", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                object isInc = gcType.GetProperty("isIncremental", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                object sliceNs = gcType.GetProperty("incrementalTimeSliceNanoseconds", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                gcSummary = $"GCMode={gcMode}, isIncremental={isInc}, incrementalTimeSliceNs={sliceNs}";
            }

            long unityAllocMb = Profiler.GetTotalAllocatedMemoryLong() / (1024 * 1024);
            long unityResMb = Profiler.GetTotalReservedMemoryLong() / (1024 * 1024);
            long il2cppGcMb = Profiler.GetMonoUsedSizeLong() / (1024 * 1024);
            long il2cppHeapMb = Profiler.GetMonoHeapSizeLong() / (1024 * 1024);

            sb.AppendLine($"- **Unity GarbageCollector**: `{gcSummary}`");
            sb.AppendLine($"- **Memory**: `UnityAlloc={unityAllocMb} MB` / `Reserved={unityResMb} MB` | `IL2CPP Boehm Used={il2cppGcMb} MB` / `Heap={il2cppHeapMb} MB` | `.NET10 GC Gen0/1/2={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}`");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"- GC/Memory audit exception: `{ex.Message}`");
        }

        sw.Stop();
        sb.AppendLine();
        sb.AppendLine($"- **Audit Scan Duration (one-shot)**: `{sw.ElapsedMilliseconds} ms`");

        string path = ProfilerReportWriter.WriteMarkdownReport("world_audit", sb.ToString());
        LastShortStatus = $"Loot:{lootTotal}(Shd:{lootShadowRenderers}) SceneShd:{totalSceneShadowCasters} ShdLights:{realtimeShadowLights}";
        Plugin.LogSource.LogInfo($"[WorldAudit] Complete ({triggerReason}, {sw.ElapsedMilliseconds}ms) | {LastShortStatus} | Saved -> {path}");
        ProfilerHud.NotifyToast($"WorldAudit saved ({LastShortStatus})", 6.0f);
    }

    private static string Pct(int part, int total)
    {
        if (total <= 0) return "0.0%";
        return $"{part * 100.0 / total:F1}%";
    }
}
