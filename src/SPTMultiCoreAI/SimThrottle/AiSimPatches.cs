using System;
using System.Collections.Generic;
using System.Reflection;
using EFT;
using HarmonyLib;
using SPTMultiCoreAI.AsyncVision;
using SPTMultiCoreAI.BodyLod;
using SPTMultiCoreAI.Core;
using UnityEngine;

namespace SPTMultiCoreAI.SimThrottle;

/// <summary>
/// Functional M2a / M2b / M2c Harmony patches (always attached independently of Profiler HookTier).
/// Every target below was verified ICF=1 (unique native address) in docs/05_M2_Pre_Reverse_Engineering.md:
///   - EFT.BotOwner.UpdateManual()                       (RVA 0x817E40,  ICF=1)
///   - AICoreController.Update()                         (RVA 0x1709B00, ICF=1)
///   - EFT.LocalPlayer.ManualUpdate(float, float?, int)  (RVA 0xBA5460,  ICF=1)
///   - EFT.Player.ArmsUpdate(float)                      (RVA 0x25F0720, ICF=1)
///   - BotHearingSensor.SoundHeared(...)                 (RVA 0x1B989A0, ICF=1)
///   - EnemyPartVision.DoCastAndCacheObstacles(...)      (RVA 0x1AB2C50, ICF=1)
/// </summary>
internal static class AiSimPatches
{
    private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    internal static int AttachedCount { get; private set; }
    internal static int TotalAttemptedCount { get; private set; }
    internal static readonly List<string> FailedHooks = new();

    private static int _agentErrorLogBudget = 5;

    internal static void Apply(Harmony harmony)
    {
        AttachedCount = 0;
        TotalAttemptedCount = 0;
        FailedHooks.Clear();

        // M2a: T3 far non-combat brain throttling
        Patch(harmony, typeof(BotOwner), "UpdateManual", AnyInstance,
            nameof(BotOwner_UpdateManual_Prefix), Priority.High);

        Patch(harmony, typeof(AICoreController), "Update", AnyInstance,
            nameof(AICoreController_Update_Prefix), Priority.High);

        // M2b: Synchronized deltaTime-accumulated body simulation throttling
        Patch(harmony, typeof(LocalPlayer), "ManualUpdate", AnyInstance,
            nameof(LocalPlayer_ManualUpdate_Prefix), Priority.High);

        Patch(harmony, typeof(Player), "ArmsUpdate", AnyInstance,
            nameof(Player_ArmsUpdate_Prefix), Priority.High);

        // Guard 5: Exact hearing wakeup (only when wasHeard == true)
        Patch(harmony, typeof(BotHearingSensor), "SoundHeared", AnyInstance,
            nameof(BotHearingSensor_SoundHeared_Prefix), Priority.First);

        // M2c: Probe-A async vision raycast batcher (>= 15m non-smoke solid/clear LOS)
        Patch(harmony, typeof(EnemyPartVision), "DoCastAndCacheObstacles", AnyInstance,
            nameof(EnemyPartVision_DoCast_Prefix), Priority.High);

        if (FailedHooks.Count > 0)
        {
            Plugin.LogSource.LogWarning($"[M2 AiSimPatches] {FailedHooks.Count} hooks failed: {string.Join("; ", FailedHooks)}");
        }
        else
        {
            Plugin.LogSource.LogInfo($"[M2 AiSimPatches] Attached {AttachedCount}/{TotalAttemptedCount} functional M2 hooks cleanly.");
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

            var preMethod = typeof(AiSimPatches).GetMethod(prefixName, BindingFlags.Static | BindingFlags.NonPublic);
            var pre = new HarmonyMethod(preMethod) { priority = prefixPriority };
            harmony.Patch(target, prefix: pre);
            AttachedCount++;
        }
        catch (Exception ex)
        {
            FailedHooks.Add($"{label} ({ex.GetType().Name}: {ex.Message})");
        }
    }

    // ==================== M2a: BotOwner.UpdateManual & AICoreController.Update ====================

    private static bool BotOwner_UpdateManual_Prefix(BotOwner __instance)
    {
        if (BodyLodController.ShouldSkipBotUpdateManual(__instance))
        {
            return false;
        }
        return true;
    }

    private static bool AICoreController_Update_Prefix(AICoreController __instance)
    {
        if (!ModConfig.IsM2aBrainActive || !ModConfig.M2aThrottleCoreAgent.Value || __instance == null)
        {
            return true;
        }

        if (!__instance._enable)
        {
            return false;
        }

        var agents = __instance._listAgents;
        if (agents == null)
        {
            return true;
        }

        // 1. Exact parity with vanilla deletion queue flush
        var toDel = __instance._listToDel;
        if (toDel != null && toDel.Count > 0)
        {
            var delEnum = toDel.GetEnumerator();
            while (delEnum.MoveNext())
            {
                agents.Remove(delEnum.Current);
            }
            toDel.Clear();
        }

        // 2. Filtered update loop: skip only T3 far non-combat bots on their synchronized skipped phase
        var enumerator = agents.GetEnumerator();
        while (enumerator.MoveNext())
        {
            var agent = enumerator.Current;
            if (agent == null) continue;

            if (BodyLodController.ShouldSkipCoreAgent(agent))
            {
                continue;
            }

            try
            {
                agent.Update();
            }
            catch (Exception ex)
            {
                if (_agentErrorLogBudget > 0)
                {
                    _agentErrorLogBudget--;
                    Plugin.LogSource.LogWarning($"[M2a AICoreController] Agent.Update exception: {ex.Message}");
                }
            }
        }

        return false;
    }

    // ==================== M2b: Synchronized deltaTime-Accumulated ManualUpdate & ArmsUpdate ====================

    private static bool LocalPlayer_ManualUpdate_Prefix(LocalPlayer __instance, ref float deltaTime)
    {
        return BodyLodController.PrepareManualUpdate(__instance, ref deltaTime);
    }

    private static bool Player_ArmsUpdate_Prefix(Player __instance, ref float deltaTime)
    {
        return BodyLodController.PrepareArmsUpdate(__instance, ref deltaTime);
    }

    // ==================== Guard 5: Exact Hearing Wakeup ====================

    private static void BotHearingSensor_SoundHeared_Prefix(BotHearingSensor __instance, bool wasHeard)
    {
        if (wasHeard && __instance != null)
        {
            BodyLodController.OnHearingWakeup(__instance._botOwner);
        }
    }

    // ==================== M2c: Probe-A Async Vision Raycast Batcher ====================

    private static bool EnemyPartVision_DoCast_Prefix(
        EnemyPartVision __instance,
        BotOwner botOwner,
        LayerMask lookSensorMask,
        Vector3 sensorOrigin,
        Vector3 partRaycastTarget)
    {
        if (AsyncVisionBatcher.TryHandleDoCastAndCacheObstacles(
            __instance, botOwner, lookSensorMask, sensorOrigin, partRaycastTarget))
        {
            return false;
        }
        return true;
    }
}
