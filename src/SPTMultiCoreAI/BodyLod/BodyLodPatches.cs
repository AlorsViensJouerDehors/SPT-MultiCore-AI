using System;
using System.Collections.Generic;
using System.Reflection;
using EFT;
using HarmonyLib;
using SPTMultiCoreAI.Core;
using SPTMultiCoreAI.Native;

namespace SPTMultiCoreAI.BodyLod;

/// <summary>
/// Functional M1b / M1c Harmony patches (all verified ICF=1):
///   - EFT.Player.ApplyShot(...)        (RVA 0x25F89F0, ICF=1) — rare event wakeup guard
///   - EFT.LocalPlayer.OnDead(...)      (RVA 0x0BA5D90, ICF=1) — rare event ragdoll restore guard
///   - EFT.Player.VisualPass()          (RVA 0x25B6BF0, ICF=1) — zero-bridge Rust native (bit 37); C# fallback only if native missing
///   - EFT.Player.PropUpdate()          (RVA 0x25B9490, ICF=1) — zero-bridge Rust native (bit 37); C# fallback only if native missing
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

        bool headless = Plugin.IsHeadlessModeActive;
        bool useNativeVisualProp = NativeBridge.HasBit(NativeBridge.BitV25NativeVisualProp);
        if (!headless && !useNativeVisualProp)
        {
            Patch(harmony, typeof(Player), "VisualPass", AnyInstance, nameof(VisualPass_Prefix), Priority.High);
            Patch(harmony, typeof(Player), "PropUpdate", AnyInstance, nameof(PropUpdate_Prefix), Priority.High);
        }
        Patch(harmony, typeof(Player), "ApplyShot", AnyInstance, nameof(ApplyShot_Prefix), Priority.First);
        Patch(harmony, typeof(LocalPlayer), "OnDead", AnyInstance, nameof(LocalPlayer_OnDead_Prefix), Priority.First);
        Patch(harmony, typeof(Player), "OnDestroy", AnyInstance, nameof(Player_OnDestroyOrDispose_Prefix), Priority.First);
        Patch(harmony, typeof(Player), "Dispose", AnyInstance, nameof(Player_OnDestroyOrDispose_Prefix), Priority.First);

        // If another mod (e.g. Fika) hooked GameWorld.BallisticsTick before Rust native init,
        // attach a lightweight Harmony fallback guard so P1-01 bullet hit-reg sync stays 0-frame!
        bool needBallisticsFallback = NativeBridge.IsLoaded && !NativeBridge.HasBallisticsTickHook;
        if (needBallisticsFallback)
        {
            PatchWithPostfix(
                harmony,
                typeof(GameWorld),
                "BallisticsTick",
                AnyInstance,
                nameof(BallisticsTick_Prefix),
                nameof(BallisticsTick_Postfix),
                Priority.First);
        }

        if (FailedHooks.Count > 0)
        {
            Plugin.LogSource.LogWarning($"[M1 BodyLodPatches] {FailedHooks.Count} hooks failed: {string.Join("; ", FailedHooks)}");
        }
        else
        {
            string vpMode = headless
                ? (needBallisticsFallback ? "Headless-SimOnly (ApplyShot+OnDead+BallisticsTick fallback)" : "Headless-SimOnly (ApplyShot+OnDead only)")
                : (useNativeVisualProp ? "VisualPass+PropUpdate in zero-bridge Rust (0 per-frame Harmony hooks!)" : "C# Harmony fallback");
            Plugin.LogSource.LogInfo($"[M1 BodyLodPatches] Attached {AttachedCount}/{TotalAttemptedCount} functional M1 hooks cleanly ({vpMode}).");
        }
    }

    private static void PatchWithPostfix(
        Harmony harmony,
        Type targetType,
        string methodName,
        BindingFlags flags,
        string prefixName,
        string postfixName,
        int priority)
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

            var preMethod = typeof(BodyLodPatches).GetMethod(prefixName, BindingFlags.Static | BindingFlags.NonPublic);
            var postMethod = typeof(BodyLodPatches).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic);
            var pre = new HarmonyMethod(preMethod) { priority = priority };
            var post = new HarmonyMethod(postMethod) { priority = Priority.Last };

            harmony.Patch(target, prefix: pre, postfix: post);
            AttachedCount++;
        }
        catch (Exception ex)
        {
            FailedHooks.Add($"{label} ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private static void Patch(
        Harmony harmony,
        Type targetType,
        string methodName,
        BindingFlags flags,
        string prefixName,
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

            var preMethod = typeof(BodyLodPatches).GetMethod(prefixName, BindingFlags.Static | BindingFlags.NonPublic);
            var pre = new HarmonyMethod(preMethod) { priority = prefixPriority };

            harmony.Patch(target, prefix: pre);
            AttachedCount++;
        }
        catch (Exception ex)
        {
            FailedHooks.Add($"{label} ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private static bool VisualPass_Prefix(Player __instance)
    {
        return !BodyLodController.ShouldSkipVisualPass(__instance);
    }

    private static bool PropUpdate_Prefix(Player __instance)
    {
        return !BodyLodController.ShouldSkipPropUpdate(__instance);
    }

    private static void ApplyShot_Prefix(Player __instance)
    {
        BodyLodController.OnApplyShotWakeup(__instance);
    }

    private static void LocalPlayer_OnDead_Prefix(LocalPlayer __instance)
    {
        BodyLodController.OnPlayerDeadRestore(__instance);
    }

    private static void Player_OnDestroyOrDispose_Prefix(Player __instance)
    {
        BodyLodController.OnPlayerDestroyed(__instance);
    }

    private static void BallisticsTick_Prefix()
    {
        NativeBridge.SetBallisticsSyncGuard(true);
    }

    private static void BallisticsTick_Postfix()
    {
        NativeBridge.SetBallisticsSyncGuard(false);
    }
}
