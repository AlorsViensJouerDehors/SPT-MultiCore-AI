using System;
using System.Reflection;
using HarmonyLib;
using SPTMultiCoreAI.Core;

namespace SPTMultiCoreAI.MultiCore;

/// <summary>
/// v3.2 Multi-Core Brain Consumer: wires Rust CSR Top-4 pre-scored cover candidates + 8-core
/// `AsyncBatchRaycastPool` occlusion verification into `CoverPointMaster.GetCoverPointMain2(CoverSearchData)`.
///
/// Strict safety contract:
/// - Only active for `BotBrainTier.FarMultiCore` vanilla non-combat bots (`!Plugin.SainDetected`);
/// - Bosses, Guards, SAIN bots, and near/combat bots return immediately to 100% vanilla search;
/// - Every candidate is verified against live `IsSpotted`, `IsFreeById`, `ConnectionGroup`, `CoverType`,
///   `MinDistSqr`/`MaxDistSqr`, `PlaceInfo`, `EnvironmentId`, `CarePositions`, and 8-core ray occlusion;
/// - Any failed invariant seamlessly falls back to vanilla `CoverPointMaster.GetCoverPointMain2`.
/// </summary>
internal static class MultiCoreCoverPatches
{
    private const BindingFlags AnyInstance =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    internal static bool Attached { get; private set; }
    internal static long FastPathHits { get; private set; }
    internal static long FastPathAttempts { get; private set; }

    internal static void ResetTelemetry()
    {
        FastPathHits = 0;
        FastPathAttempts = 0;
    }

    internal static void Apply(Harmony harmony)
    {
        if (Attached || harmony == null)
        {
            return;
        }
        if (Plugin.IsHeadlessModeActive || !ModConfig.V3MultiCoreBrainPool.Value || !ModConfig.V32CoverFastPath.Value)
        {
            return;
        }

        try
        {
            var target = typeof(CoverPointMaster).GetMethod(
                "GetCoverPointMain2",
                AnyInstance,
                null,
                new[] { typeof(CoverSearchData) },
                null);

            if (target == null)
            {
                Plugin.LogSource.LogWarning("[V3.2 CoverFastPath] CoverPointMaster.GetCoverPointMain2 not found; consumer disabled.");
                return;
            }

            var prefix = typeof(MultiCoreCoverPatches).GetMethod(
                nameof(GetCoverPointMain2_Prefix),
                BindingFlags.Static | BindingFlags.NonPublic);

            harmony.Patch(target, prefix: new HarmonyMethod(prefix) { priority = Priority.High });
            Attached = true;
            Plugin.LogSource.LogInfo("[V3.2 CoverFastPath] Attached CoverPointMaster.GetCoverPointMain2 consumer cleanly.");
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[V3.2 CoverFastPath] Failed to attach CoverPointMaster.GetCoverPointMain2: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool GetCoverPointMain2_Prefix(CoverSearchData data, ref CustomNavigationPoint __result)
    {
        if (!RaidContext.IsInRaid ||
            !ModConfig.IsV3Active ||
            !ModConfig.V3MultiCoreBrainPool.Value ||
            !ModConfig.V32CoverFastPath.Value ||
            Plugin.SainDetected ||
            data == null)
        {
            return true;
        }

        FastPathAttempts++;
        if (MultiCoreBrainCoordinator.TryGetFastPathCover(data, out CustomNavigationPoint navPoint) && navPoint != null)
        {
            __result = navPoint;
            FastPathHits++;
            return false;
        }

        return true;
    }
}
