using System;
using System.Collections.Generic;
using System.Reflection;
using EFT;
using HarmonyLib;
using SPTMultiCoreAI.Core;
using SPTMultiCoreAI.Native;
using UnityEngine;

namespace SPTMultiCoreAI.Surgical;

/// <summary>
/// Functional M3c / M3d / M3e / M3f Harmony patches (attached independently of Profiler HookTier).
/// Every target below was verified ICF=1 in docs/09_M3_WPR_Flamegraph_Analysis.md:
///   - SimpleCharacterController.UpdateNeighboursColliders (RVA 0x1D0CB80, ICF=1)
///   - ColliderExtrusion.RefreshNeighbours                 (RVA 0x1CF6EE0, ICF=1)
///   - EFT.MovementContext.CanStandAt                      (RVA 0x88ED00,  ICF=1)
///   - BotGroupHostility.UpdateHostilityStatusForAllPlayers(RVA 0x1BA5A40, ICF=1)
///   - EFT.Player+FirearmController.WeaponOverlapping      (RVA 0x77BB50,  ICF=1)
/// When Stage != M3_FullM3 (e.g. Off or M1c_FullM1), all prefixes immediately fast-return true (100% vanilla).
/// </summary>
internal static class SurgicalPatches
{
    private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    internal static int AttachedCount { get; private set; }
    internal static int TotalAttemptedCount { get; private set; }
    internal static readonly List<string> FailedHooks = new();

    internal static void Apply(Harmony harmony)
    {
        AttachedCount = 0;
        TotalAttemptedCount = 0;
        FailedHooks.Clear();

        // M3c-1: SimpleCharacterController.UpdateNeighboursColliders(Collider, CollidersArray, Vector3)
        PatchExact(harmony,
            typeof(SimpleCharacterController),
            "UpdateNeighboursColliders",
            new[] { typeof(Collider), typeof(SimpleCharacterController.CollidersArray), typeof(Vector3) },
            nameof(SimpleCc_UpdateNeighbours_Prefix),
            null);

        // M3c-2: ColliderExtrusion.RefreshNeighbours(Vector3, Vector3)
        PatchExact(harmony,
            typeof(ColliderExtrusion),
            "RefreshNeighbours",
            new[] { typeof(Vector3), typeof(Vector3) },
            nameof(ColliderExtrusion_RefreshNeighbours_Prefix),
            null);

        // M3d: EFT.MovementContext.CanStandAt(float)
        // Skip attaching C# Harmony bridge when M4-G1b Rust BotMover pose convergence hook is installed (saves 0.4% managed bridge!)
        if (!(NativeBridge.HasG1bPoseHook && ModConfig.M4Enable.Value && ModConfig.M4G1bPoseConverge.Value))
        {
            PatchExact(harmony,
                typeof(MovementContext),
                "CanStandAt",
                new[] { typeof(float) },
                nameof(MovementContext_CanStandAt_Prefix),
                nameof(MovementContext_CanStandAt_Postfix));
        }
        else
        {
            Plugin.LogSource.LogInfo("[M3/M4 SurgicalPatches] Skipped C# CanStandAt Harmony hook (superseded by zero-bridge Rust M4-G1b BotMover hook).");
        }

        // M3e: BotGroupHostility.UpdateHostilityStatusForAllPlayers()
        // NEVER double-hook if Rust M4-G1c already hooked GA!0x1BA5A40!
        if (!NativeBridge.HasG1cHostilityHook)
        {
            PatchExact(harmony,
                typeof(BotGroupHostility),
                "UpdateHostilityStatusForAllPlayers",
                Type.EmptyTypes,
                nameof(BotGroupHostility_UpdateAll_Prefix),
                null);
        }
        else
        {
            Plugin.LogSource.LogInfo("[M3/M4 SurgicalPatches] Skipped C# BotGroupHostility Harmony hook (owned by zero-bridge Rust M4-G1c hook).");
        }

        // M3f: EFT.Player+FirearmController.WeaponOverlapping()
        PatchExact(harmony,
            typeof(Player.FirearmController),
            "WeaponOverlapping",
            Type.EmptyTypes,
            nameof(FirearmController_WeaponOverlapping_Prefix),
            null);

        if (FailedHooks.Count > 0)
        {
            Plugin.LogSource.LogWarning($"[M3 SurgicalPatches] {FailedHooks.Count} hooks failed: {string.Join("; ", FailedHooks)}");
        }
        else
        {
            Plugin.LogSource.LogInfo($"[M3 SurgicalPatches] Attached {AttachedCount}/{TotalAttemptedCount} functional M3 hooks cleanly.");
        }
    }

    private static void PatchExact(
        Harmony harmony,
        Type targetType,
        string methodName,
        Type[] paramTypes,
        string prefixName,
        string postfixName)
    {
        TotalAttemptedCount++;
        string label = $"{targetType.Name}.{methodName}";
        try
        {
            var target = targetType.GetMethod(methodName, AnyInstance, null, paramTypes, null)
                         ?? targetType.GetMethod(methodName, AnyInstance);
            if (target == null)
            {
                FailedHooks.Add($"{label} (not found)");
                return;
            }

            HarmonyMethod pre = !string.IsNullOrEmpty(prefixName)
                ? new HarmonyMethod(typeof(SurgicalPatches).GetMethod(prefixName, BindingFlags.Static | BindingFlags.NonPublic)) { priority = Priority.High }
                : null;
            HarmonyMethod post = !string.IsNullOrEmpty(postfixName)
                ? new HarmonyMethod(typeof(SurgicalPatches).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic)) { priority = Priority.Low }
                : null;

            harmony.Patch(target, prefix: pre, postfix: post);
            AttachedCount++;
        }
        catch (Exception ex)
        {
            FailedHooks.Add($"{label} ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private static bool SimpleCc_UpdateNeighbours_Prefix(
        SimpleCharacterController __instance,
        Collider collider,
        SimpleCharacterController.CollidersArray neighboursColliders,
        Vector3 desiredPoint)
    {
        return SurgicalOptimizations.HandleSimpleCcUpdateNeighbours(__instance, collider, neighboursColliders, desiredPoint);
    }

    private static bool ColliderExtrusion_RefreshNeighbours_Prefix(
        ColliderExtrusion __instance,
        Vector3 position,
        Vector3 motion)
    {
        return SurgicalOptimizations.HandleExtrusionRefreshNeighbours(__instance, position, motion);
    }

    private static bool MovementContext_CanStandAt_Prefix(
        MovementContext __instance,
        float h,
        ref bool __result,
        out bool __state)
    {
        return SurgicalOptimizations.HandleCanStandAtPrefix(__instance, h, ref __result, out __state);
    }

    private static void MovementContext_CanStandAt_Postfix(
        MovementContext __instance,
        float h,
        bool __result,
        bool __state)
    {
        if (__state)
        {
            SurgicalOptimizations.HandleCanStandAtPostfix(__instance, h, __result);
        }
    }

    private static bool BotGroupHostility_UpdateAll_Prefix(BotGroupHostility __instance)
    {
        return SurgicalOptimizations.HandleHostilityUpdatePrefix(__instance);
    }

    private static bool FirearmController_WeaponOverlapping_Prefix(Player.FirearmController __instance)
    {
        return SurgicalOptimizations.HandleWeaponOverlappingPrefix(__instance);
    }
}
