using System;
using System.Collections.Generic;
using System.Reflection;
using EFT.Interactive;
using HarmonyLib;
using SPTMultiCoreAI.Core;
using UnityEngine;
using UnityEngine.Rendering;

namespace SPTMultiCoreAI.Rendering;

/// <summary>
/// V2.5 P3-08 (Optional Visual Tradeoff, default Vanilla/Off):
/// Disables dynamic shadow casting (`ShadowCastingMode.Off`) on loose ground `LootItem` renderers
/// (either small loose items below a configurable bounding radius, or all non-corpse loose loot)
/// to cut Unity native `ShadowCull` / `MeshRenderer::ExtractRenderNode` overhead on dense loot maps
/// (Streets, Interchange, Customs).
///
/// Safety guarantees:
/// - Strictly excludes `EFT.Interactive.Corpse` (which inherits from `LootItem`!).
/// - Relies on EFT's own `LootItem.Kill() -> RestoreShadows()` on pickup/pool-return so pooled item
///   meshes NEVER leak `ShadowCastingMode.Off` into equipped first/third-person gear.
/// - Also tracks every renderer we modified so toggling OFF via F12 / Stage=Off restores exact
///   original `ShadowCastingMode` in 0 frames cleanly for apples-to-apples A/B F8 benchmarking.
/// - Zero per-frame overhead: runs only on Raid Enter / delayed initial sweep / F12 toggle / new item spawn.
/// </summary>
internal static class LootShadowOptimizer
{
    private const BindingFlags AnyInstance =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private sealed class ModifiedRendererRecord
    {
        public LootItem OwnerItem;
        public Renderer Renderer;
        public ShadowCastingMode OriginalMode;
    }

    // Keyed by native Renderer.Pointer to guarantee deduplication and O(1) lossless restore
    private static readonly Dictionary<IntPtr, ModifiedRendererRecord> _modifiedRenderers = new(4096);
    private static readonly HashSet<IntPtr> _affectedItems = new(1024);

    internal static bool IsHookAttached { get; private set; }
    internal static int LastScannedLootItems { get; private set; }
    internal static int LastSkippedCorpses { get; private set; }
    internal static int LastSkippedLargeItems { get; private set; }
    internal static int AffectedItemCount => _affectedItems.Count;
    internal static int DisabledRendererCount => _modifiedRenderers.Count;

    internal static void Initialize(Harmony harmony)
    {
        AttachTryDisableShadowPostfix(harmony);
    }

    internal static void Shutdown()
    {
        RestoreAll("Shutdown");
    }

    internal static void OnRaidEnter()
    {
        // Clear stale references from any prior raid without touching destroyed objects
        _modifiedRenderers.Clear();
        _affectedItems.Clear();
        LastScannedLootItems = 0;
        LastSkippedCorpses = 0;
        LastSkippedLargeItems = 0;

        if (IsActiveNow)
        {
            SweepCurrentRaidLoot("OnRaidEnter");
        }
    }

    internal static void OnRaidExit()
    {
        // Scene is tearing down; just drop references cleanly
        _modifiedRenderers.Clear();
        _affectedItems.Clear();
        LastScannedLootItems = 0;
        LastSkippedCorpses = 0;
        LastSkippedLargeItems = 0;
    }

    internal static void OnConfigOrStageChanged(string reason)
    {
        if (!RaidContext.IsInRaid)
        {
            _modifiedRenderers.Clear();
            _affectedItems.Clear();
            return;
        }

        // Always restore first so shrinking radius or switching AllLoot -> SmallOnly -> Vanilla is 100% exact
        RestoreAll(reason);

        if (IsActiveNow)
        {
            SweepCurrentRaidLoot(reason);
        }
    }

    internal static void SweepCurrentRaidLoot(string reason)
    {
        if (!RaidContext.IsInRaid || !IsActiveNow) return;

        var gw = RaidContext.GameWorld;
        var lootHydra = gw?.LootItems;
        if (lootHydra == null) return;

        int scanned = 0;
        int corpses = 0;
        int skippedLarge = 0;

        try
        {
            var iterList = lootHydra._iteration;
            if (iterList == null) return;

            int count = iterList.Count;
            LootShadowMode mode = ModConfig.V25LootShadowMode.Value;
            float maxExtent = ModConfig.V25LootShadowMaxExtent.Value;

            for (int i = 0; i < count; i++)
            {
                LootItem item = iterList[i];
                if (item == null) continue;
                scanned++;

                if (IsCorpse(item))
                {
                    corpses++;
                    continue;
                }

                if (item.Pointer != IntPtr.Zero && _affectedItems.Contains(item.Pointer))
                {
                    continue;
                }

                if (mode == LootShadowMode.SmallOnly && !IsSmallLootItem(item, maxExtent))
                {
                    skippedLarge++;
                    continue;
                }

                ApplyDisableToItem(item);
            }

            LastScannedLootItems = scanned;
            LastSkippedCorpses = corpses;
            LastSkippedLargeItems = skippedLarge;

            Plugin.LogSource.LogInfo(
                $"[V2.5 P3-08 LootShadow] Sweep({reason}) Mode={mode} (MaxExt={maxExtent:F2}m) | " +
                $"Scanned={scanned}, AffectedItems={_affectedItems.Count}, DisabledRenderers={_modifiedRenderers.Count}, " +
                $"SkippedCorpses={corpses}, SkippedLarge={skippedLarge}");
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[V2.5 P3-08 LootShadow] Sweep({reason}) partial/error: {ex.Message}");
        }
    }

    internal static void RestoreAll(string reason)
    {
        if (_modifiedRenderers.Count == 0)
        {
            _affectedItems.Clear();
            return;
        }

        int restored = 0;
        foreach (var kv in _modifiedRenderers)
        {
            var rec = kv.Value;
            try
            {
                // Pool-safety guard: if the LootItem was picked up, LootItem.Kill() already restored its
                // original shadow mode before returning to AssetPool; only restore live ground items still Off.
                if (rec.OwnerItem != null &&
                    rec.OwnerItem.Pointer != IntPtr.Zero &&
                    rec.Renderer != null &&
                    rec.Renderer.Pointer != IntPtr.Zero &&
                    rec.Renderer.shadowCastingMode == ShadowCastingMode.Off)
                {
                    rec.Renderer.shadowCastingMode = rec.OriginalMode;
                    restored++;
                }
            }
            catch
            {
                // Renderer may have been destroyed or picked up already (LootItem.Kill restores its own shadows)
            }
        }

        _modifiedRenderers.Clear();
        _affectedItems.Clear();
        Plugin.LogSource.LogInfo($"[V2.5 P3-08 LootShadow] Restored {restored} loot renderers ({reason}).");
    }

    internal static string BuildTelemetryShort()
    {
        if (!IsActiveNow)
        {
            return $"Off({ModConfig.V25LootShadowMode.Value})";
        }
        return $"{ModConfig.V25LootShadowMode.Value}({AffectedItemCount}i/{DisabledRendererCount}r)";
    }

    private static bool IsActiveNow =>
        ModConfig.IsV2Active && ModConfig.V25LootShadowMode.Value != LootShadowMode.Vanilla;

    private static bool IsCorpse(LootItem item)
    {
        try
        {
            return item.TryCast<Corpse>() != null;
        }
        catch
        {
            return true; // Fail safe: never touch uncertain objects
        }
    }

    private static bool IsSmallLootItem(LootItem item, float maxExtentMeters)
    {
        try
        {
            var bc = item._boundCollider;
            if (bc != null)
            {
                Vector3 ext = bc.bounds.extents;
                // Ignore uninitialized zero bounds and fall back to renderer bounds below
                if (ext.sqrMagnitude > 1e-6f)
                {
                    return ext.magnitude <= maxExtentMeters;
                }
            }

            var renderers = item._renderers;
            if (renderers != null && renderers.Count > 0)
            {
                float maxMag = 0f;
                int n = renderers.Count;
                for (int i = 0; i < n; i++)
                {
                    var r = renderers[i];
                    if (r == null) continue;
                    float mag = r.bounds.extents.magnitude;
                    if (mag > maxMag) maxMag = mag;
                }
                if (maxMag > 1e-4f)
                {
                    return maxMag <= maxExtentMeters;
                }
            }
        }
        catch { }

        // If bounds could not be read reliably, keep vanilla shadow in SmallOnly mode
        return false;
    }

    private static void ApplyDisableToItem(LootItem item)
    {
        var renderers = item._renderers;
        if (renderers == null) return;

        int n = renderers.Count;
        if (n <= 0) return;

        bool touchedAny = false;
        for (int i = 0; i < n; i++)
        {
            var r = renderers[i];
            if (r == null) continue;

            IntPtr rPtr = r.Pointer;
            if (rPtr == IntPtr.Zero) continue;

            ShadowCastingMode cur = r.shadowCastingMode;
            if (cur == ShadowCastingMode.Off) continue;

            if (!_modifiedRenderers.ContainsKey(rPtr))
            {
                _modifiedRenderers[rPtr] = new ModifiedRendererRecord
                {
                    OwnerItem = item,
                    Renderer = r,
                    OriginalMode = cur
                };
            }

            r.shadowCastingMode = ShadowCastingMode.Off;
            touchedAny = true;
        }

        if (touchedAny && item.Pointer != IntPtr.Zero)
        {
            _affectedItems.Add(item.Pointer);
        }
    }

    private static void AttachTryDisableShadowPostfix(Harmony harmony)
    {
        try
        {
            // Target parameterless LootItem.TryDisableShadow() (GA!0x1390AC0, ICF=1)
            MethodInfo target = typeof(LootItem).GetMethod("TryDisableShadow", AnyInstance, null, Type.EmptyTypes, null);
            if (target == null)
            {
                Plugin.LogSource.LogWarning("[V2.5 P3-08 LootShadow] LootItem.TryDisableShadow() not found; dynamic drop hook skipped (raid sweep still active).");
                return;
            }

            MethodInfo postfix = typeof(LootShadowOptimizer).GetMethod(nameof(TryDisableShadow_Postfix), BindingFlags.Static | BindingFlags.NonPublic);
            harmony.Patch(target, postfix: new HarmonyMethod(postfix));
            IsHookAttached = true;
            Plugin.LogSource.LogInfo("[V2.5 P3-08 LootShadow] Attached LootItem.TryDisableShadow() spawn/drop postfix cleanly.");
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[V2.5 P3-08 LootShadow] Failed to attach postfix: {ex.Message}");
        }
    }

    private static void TryDisableShadow_Postfix(LootItem __instance)
    {
        if (__instance == null || !IsActiveNow || !RaidContext.IsInRaid) return;

        try
        {
            if (IsCorpse(__instance)) return;

            LootShadowMode mode = ModConfig.V25LootShadowMode.Value;
            if (mode == LootShadowMode.SmallOnly && !IsSmallLootItem(__instance, ModConfig.V25LootShadowMaxExtent.Value))
            {
                return;
            }

            ApplyDisableToItem(__instance);
        }
        catch { }
    }
}
