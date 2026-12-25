using System;
using System.Collections.Generic;
using System.Reflection;
using EFT;
using HarmonyLib;
using SPTMultiCoreAI.Core;

namespace SPTMultiCoreAI.BodyLod;

/// <summary>
/// Functional M1b / M1c Harmony patches (always attached independently of Profiler HookTier).
/// Every target below was verified ICF=1 (unique non-empty native address) in docs/03_M1_Pre_Reverse_Engineering.md:
///   - EFT.Player.VisualPass()          (RVA 0x25B6BF0, ICF=1)
///   - EFT.Player.PropUpdate()          (RVA 0x25B9490, ICF=1)
///   - EFT.Player.ApplyShot(...)        (RVA 0x25F89F0, ICF=1)
///   - EFT.LocalPlayer.OnDead(...)      (RVA 0xBA5D90,  ICF=1)
/// </summary>
internal static class BodyLodPatches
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

        Patch(harmony, typeof(Player), "VisualPass", AnyInstance,
            prefixName: nameof(VisualPass_Prefix),
            postfixName: nameof(VisualPass_Postfix),
            prefixPriority: Priority.High);

        Patch(harmony, typeof(Player), "PropUpdate", AnyInstance,
            prefixName: nameof(PropUpdate_Prefix),
            postfixName: null,
            prefixPriority: Priority.High);

        Patch(harmony, typeof(Player), "ApplyShot", AnyInstance,
            prefixName: nameof(ApplyShot_Prefix),
            postfixName: null,
            prefixPriority: Priority.First);

        Patch(harmony, typeof(LocalPlayer), "OnDead", AnyInstance,
            prefixName: nameof(LocalPlayer_OnDead_Prefix),
            postfixName: null,
            prefixPriority: Priority.First);

        if (FailedHooks.Count > 0)
        {
            Plugin.LogSource.LogWarning($"[M1 BodyLodPatches] {FailedHooks.Count} hooks failed: {string.Join("; ", FailedHooks)}");
        }
        else
        {
            Plugin.LogSource.LogInfo($"[M1 BodyLodPatches] Attached {AttachedCount}/{TotalAttemptedCount} functional M1 hooks cleanly.");
        }
    }

    private static void Patch(
        Harmony harmony,
        Type targetType,
        string methodName,
        BindingFlags flags,
        string prefixName,
        string postfixName,
        int prefixPriority)
    {
        TotalAttemptedCount++;
        string label = $"{targetType.Name}.{methodName}";
        try
        {
            var target = targetType.GetMethod(methodName, flags);
            if (target == null)
            {
                FailedHooks.Add($"{label} (not found)");
                return;
            }

            HarmonyMethod pre = null;
            if (!string.IsNullOrEmpty(prefixName))
            {
                var preMethod = typeof(BodyLodPatches).GetMethod(prefixName, BindingFlags.Static | BindingFlags.NonPublic);
                pre = new HarmonyMethod(preMethod) { priority = prefixPriority };
            }

            HarmonyMethod post = null;
            if (!string.IsNullOrEmpty(postfixName))
            {
                var postMethod = typeof(BodyLodPatches).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic);
                post = new HarmonyMethod(postMethod) { priority = Priority.Low };
            }

            harmony.Patch(target, prefix: pre, postfix: post);
            AttachedCount++;
        }
        catch (Exception ex)
        {
            FailedHooks.Add($"{label} ({ex.GetType().Name}: {ex.Message})");
        }
    }

    // ==================== M1c: VisualPass & PropUpdate T3 Throttling ====================

    private static bool VisualPass_Prefix(Player __instance)
    {
        if (BodyLodController.ShouldSkipVisualPass(__instance))
        {
            return false;
        }
        return true;
    }

    private static void VisualPass_Postfix(Player __instance, bool __runOriginal)
    {
        if (__runOriginal)
        {
            BodyLodController.OnVisualPassPostfix(__instance);
        }
    }

    private static bool PropUpdate_Prefix(Player __instance)
    {
        if (BodyLodController.ShouldSkipPropUpdate(__instance))
        {
            return false;
        }
        return true;
    }

    // ==================== Wakeup Guards (Hit & Death) ====================

    private static void ApplyShot_Prefix(Player __instance)
    {
        BodyLodController.OnApplyShotWakeup(__instance);
    }

    private static void LocalPlayer_OnDead_Prefix(LocalPlayer __instance)
    {
        BodyLodController.OnPlayerDeadRestore(__instance);
    }
}
