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

    internal static bool IsInRaid { get; private set; }
    internal static GameWorld GameWorld { get; private set; }
    internal static Player MainPlayer { get; private set; }
    internal static IntPtr MainPlayerPtr { get; private set; }
    internal static BotsController BotsController { get; private set; }
    internal static string ActiveSceneName { get; private set; } = string.Empty;
    internal static float RaidEnterRealtime { get; private set; }
    internal static float FirstBotsRealtime { get; private set; }
    internal static bool HasSeenBotsThisRaid { get; private set; }

    // Live per-frame AI counts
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

            string sceneName = SceneManager.GetActiveScene().name ?? string.Empty;
            if (IsInRaid && (GameWorld == null || GameWorld.Pointer != gw.Pointer))
            {
                ExitRaid("GameWorld instance replaced");
            }

            GameWorld = gw;
            MainPlayer = mainPlayer;
            MainPlayerPtr = mainPlayer.Pointer;
            ActiveSceneName = sceneName;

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
                IsInRaid = true;
                RaidEnterRealtime = Time.realtimeSinceStartup;
                FirstBotsRealtime = -1f;
                HasSeenBotsThisRaid = false;
                Plugin.LogSource.LogInfo($"[RaidContext] Entered raid: Scene='{ActiveSceneName}', MainPlayer={MainPlayer.ProfileId}");
                OnRaidEnter?.Invoke();
            }

            RefreshAiSnapshot(aliveList);
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogDebug($"[RaidContext] Tick skipped: {ex.Message}");
        }
    }

    private static void RefreshAiSnapshot(Il2CppSystem.Collections.Generic.List<Player> aliveList)
    {
        int listCount = aliveList.Count;
        int ptrCount = 0;
        int aliveAi = 0;
        int combatAi = 0;
        int pausedAi = 0;
        int culledHiddenAi = 0;

        for (int i = 0; i < listCount; i++)
        {
            var p = aliveList[i];
            if (p == null) continue;

            IntPtr ptr = p.Pointer;
            if (ptr == MainPlayerPtr) continue;
            if (!p.IsAI) continue;

            if (ptrCount < MaxTrackedAi)
            {
                _aiPlayerPtrs[ptrCount++] = ptr;
            }

            aliveAi++;

            var aiData = p.AIData;
            var bot = aiData?.BotOwner;
            if (bot != null)
            {
                if (BotsController == null)
                {
                    BotsController = bot.BotsController;
                }

                var mem = bot.Memory;
                if (mem != null && (mem.HaveEnemy || mem.IsUnderFire))
                {
                    combatAi++;
                }

                var sb = bot.StandBy;
                if (sb != null && sb.StandByType == BotStandByType.paused)
                {
                    pausedAi++;
                }
            }

            var lp = p.TryCast<LocalPlayer>();
            if (lp != null)
            {
                var culling = lp.botPlayerCulling;
                if (culling != null && !culling.IsVisible)
                {
                    culledHiddenAi++;
                }
            }
        }

        _aiPlayerPtrCount = ptrCount;
        AliveAiCount = aliveAi;
        TotalAiCount = BotsController != null ? BotsController.AliveAndLoadingBotsCount : aliveAi;
        CombatAiCount = combatAi;
        PausedAiCount = pausedAi;
        CulledHiddenAiCount = culledHiddenAi;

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
