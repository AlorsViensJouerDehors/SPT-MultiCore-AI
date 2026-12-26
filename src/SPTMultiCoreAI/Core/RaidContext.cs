using System;
using Comfort.Common;
using EFT;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SPTMultiCoreAI.Core;

internal static class RaidContext
{
    private const int MaxTrackedAi = 128;

    private static readonly IntPtr[] _aiPlayerPtrs = new IntPtr[MaxTrackedAi];
    private static int _aiPlayerPtrCount;
    private static int _fallbackScanTicker;

    internal static bool IsInRaid { get; private set; }
    internal static GameWorld GameWorld { get; private set; }
    internal static Player MainPlayer { get; private set; }
    internal static IntPtr MainPlayerPtr { get; private set; }
    internal static BotsController BotsController { get; private set; }
    internal static string ActiveSceneName { get; private set; } = string.Empty;
    internal static float RaidEnterRealtime { get; private set; }
    internal static float FirstBotsRealtime { get; private set; }
    internal static bool HasSeenBotsThisRaid { get; private set; }

    // Live AI counts (fed directly by BodyLodController single-pass cache when M1b is active;
    // low-rate fallback when Stage=Off so RaidContext never performs redundant per-frame IL2CPP crossings!)
    internal static int TotalAiCount { get; private set; }
    internal static int AliveAiCount { get; private set; }
    internal static int CombatAiCount { get; private set; }
    internal static int PausedAiCount { get; private set; }
    internal static int CulledHiddenAiCount { get; private set; }

    internal static event Action OnRaidEnter;
    internal static event Action OnRaidExit;

    internal static void CaptureBotsController(BotsController controller)
    {
        if (controller != null)
        {
            BotsController = controller;
        }
    }

    internal static bool IsAiPlayerFast(Player player)
    {
        if (!IsInRaid || !ModConfig.RuntimeActive.Value || player == null)
        {
            return false;
        }

        IntPtr ptr = player.Pointer;
        if (ptr == IntPtr.Zero || ptr == MainPlayerPtr)
        {
            return false;
        }

        int count = _aiPlayerPtrCount;
        for (int i = 0; i < count; i++)
        {
            if (_aiPlayerPtrs[i] == ptr)
            {
                return true;
            }
        }

        // Pure managed lookup only: never invoke native player.IsAI inside a Harmony detour
        return false;
    }

    /// <summary>
    /// Called by BodyLodController.BeginFrameUpdate() after its cached single-pass scan over AllAlivePlayersList,
    /// completely eliminating RaidContext's redundant per-frame IL2CPP traversal (~0.8% main thread saved!).
    /// </summary>
    internal static void PublishLodSnapshot(
        int aliveAi,
        int combatAi,
        int culledHiddenAi,
        IntPtr[] aiPtrs,
        int aiPtrCount,
        BotsController discoveredController)
    {
        if (discoveredController != null && BotsController == null)
        {
            BotsController = discoveredController;
        }

        if (aiPtrs != null)
        {
            int copyCount = Math.Min(aiPtrCount, MaxTrackedAi);
            Array.Copy(aiPtrs, _aiPlayerPtrs, copyCount);
            _aiPlayerPtrCount = copyCount;
        }

        AliveAiCount = aliveAi;
        TotalAiCount = BotsController != null ? BotsController.AliveAndLoadingBotsCount : aliveAi;
        CombatAiCount = combatAi;
        CulledHiddenAiCount = culledHiddenAi;
        PausedAiCount = 0;

        if (!HasSeenBotsThisRaid && aliveAi > 0)
        {
            HasSeenBotsThisRaid = true;
            FirstBotsRealtime = Time.realtimeSinceStartup;
        }
    }

    internal static void Tick()
    {
        try
        {
            var gw = Singleton<GameWorld>.Instance;
            if (gw == null)
            {
                if (IsInRaid)
                {
                    ExitRaid("GameWorld null");
                }
                return;
            }

            var mainPlayer = gw.MainPlayer;
            var aliveList = gw.AllAlivePlayersList;
            if (mainPlayer == null || aliveList == null)
            {
                if (IsInRaid)
                {
                    ExitRaid("MainPlayer or AllAlivePlayersList null");
                }
                return;
            }

            bool worldReplaced = IsInRaid && (GameWorld == null || GameWorld.Pointer != gw.Pointer);
            if (worldReplaced)
            {
                ExitRaid("GameWorld instance replaced");
            }

            GameWorld = gw;
            MainPlayer = mainPlayer;
            MainPlayerPtr = mainPlayer.Pointer;

            if (BotsController == null)
            {
                var botGame = Singleton<IBotGame>.Instance;
                if (botGame != null)
                {
                    BotsController = botGame.BotsController;
                }
            }

            if (!IsInRaid)
            {
                ActiveSceneName = SceneManager.GetActiveScene().name ?? string.Empty;
                IsInRaid = true;
                RaidEnterRealtime = Time.realtimeSinceStartup;
                FirstBotsRealtime = -1f;
                HasSeenBotsThisRaid = false;
                _fallbackScanTicker = 0;
                Plugin.LogSource.LogInfo($"[RaidContext] Entered raid: Scene='{ActiveSceneName}', MainPlayer={MainPlayer.ProfileId}");
                OnRaidEnter?.Invoke();
            }

            // When M1b is active, BodyLodController.BeginFrameUpdate() feeds all AI counts in a single cached pass.
            // Only fall back to lightweight counting here when M1b is OFF (e.g. A/B Off stage) or Profiler needs ptr list.
            if (!ModConfig.IsM1bActive)
            {
                bool needExactPtrs = ModConfig.HookTier.Value != ProfilerHookTier.Off;
                if (needExactPtrs || ((_fallbackScanTicker++ & 15) == 0))
                {
                    RefreshLightweightFallback(aliveList, needExactPtrs);
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogDebug($"[RaidContext] Tick skipped: {ex.Message}");
        }
    }

    private static void RefreshLightweightFallback(Il2CppSystem.Collections.Generic.List<Player> aliveList, bool capturePtrs)
    {
        int listCount = aliveList.Count;
        int ptrCount = 0;
        int aliveAi = 0;

        for (int i = 0; i < listCount; i++)
        {
            var p = aliveList[i];
            if (p == null) continue;

            IntPtr ptr = p.Pointer;
            if (ptr == IntPtr.Zero || ptr == MainPlayerPtr) continue;
            if (!p.IsAI) continue;

            aliveAi++;
            if (capturePtrs && ptrCount < MaxTrackedAi)
            {
                _aiPlayerPtrs[ptrCount++] = ptr;
            }
        }

        if (capturePtrs)
        {
            _aiPlayerPtrCount = ptrCount;
        }
        AliveAiCount = aliveAi;
        TotalAiCount = BotsController != null ? BotsController.AliveAndLoadingBotsCount : aliveAi;
        CombatAiCount = 0;
        PausedAiCount = 0;
        CulledHiddenAiCount = 0;

        if (!HasSeenBotsThisRaid && aliveAi > 0)
        {
            HasSeenBotsThisRaid = true;
            FirstBotsRealtime = Time.realtimeSinceStartup;
        }
    }

    internal static void ForceExitRaid(string reason)
    {
        if (IsInRaid)
        {
            ExitRaid(reason);
        }
    }

    private static void ExitRaid(string reason)
    {
        Plugin.LogSource.LogInfo($"[RaidContext] Exited raid ({reason}), previous scene='{ActiveSceneName}'");
        IsInRaid = false;
        GameWorld = null;
        MainPlayer = null;
        MainPlayerPtr = IntPtr.Zero;
        BotsController = null;
        _aiPlayerPtrCount = 0;
        TotalAiCount = 0;
        AliveAiCount = 0;
        CombatAiCount = 0;
        PausedAiCount = 0;
        CulledHiddenAiCount = 0;
        HasSeenBotsThisRaid = false;
        FirstBotsRealtime = -1f;

        try
        {
            OnRaidExit?.Invoke();
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogError($"[RaidContext] OnRaidExit handler failed: {ex}");
        }
    }
}
