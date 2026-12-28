using System;
using Comfort.Common;
using EFT;
using SPTMultiCoreAI.Native;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SPTMultiCoreAI.Core;

internal static class RaidContext
{
    private const int MaxTrackedAi = 128;
    internal const int MaxHumanAnchors = 16;

    private static readonly IntPtr[] _aiPlayerPtrs = new IntPtr[MaxTrackedAi];
    private static int _aiPlayerPtrCount;
    private static readonly Vector3[] _humanAnchorPositions = new Vector3[MaxHumanAnchors];
    private static int _humanAnchorCount;
    private static readonly NativeHumanEntityInput[] _humanEntities = new NativeHumanEntityInput[MaxHumanAnchors];
    private static int _humanEntityCount;
    private static readonly string[] _seenHumanProfiles = new string[MaxHumanAnchors];
    private static int _fallbackScanTicker;

    internal static bool IsInRaid { get; private set; }
    internal static bool IsHeadlessRaid { get; private set; }
    internal static GameWorld GameWorld { get; private set; }
    internal static Player MainPlayer { get; private set; }
    internal static IntPtr MainPlayerPtr { get; private set; }
    internal static BotsController BotsController { get; private set; }
    internal static string ActiveSceneName { get; private set; } = string.Empty;
    internal static float RaidEnterRealtime { get; private set; }
    internal static float FirstBotsRealtime { get; private set; }
    internal static bool HasSeenBotsThisRaid { get; private set; }
    internal static int HumanAnchorCount => _humanAnchorCount;
    internal static Vector3[] HumanAnchorPositions => _humanAnchorPositions;
    internal static int HumanEntityCount => _humanEntityCount;
    internal static NativeHumanEntityInput[] HumanEntities => _humanEntities;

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

    /// <summary>
    /// Called by BodyLodController.UpdateHeadlessAiTables() after its single-pass scan over AllAlivePlayersList
    /// + RegisteredPlayers, avoiding duplicate per-frame IL2CPP traversals on Fika-Headless.
    /// </summary>
    internal static void PublishHeadlessSnapshot(
        int aliveAi,
        int combatAi,
        IntPtr[] aiPtrs,
        int aiPtrCount,
        Vector3[] humanAnchors,
        int humanAnchorCount,
        NativeHumanEntityInput[] humanEntities,
        int humanEntityCount)
    {
        PublishLodSnapshot(aliveAi, combatAi, 0, aiPtrs, aiPtrCount, null);

        if (humanAnchors != null)
        {
            int copyAnchors = Math.Min(humanAnchorCount, MaxHumanAnchors);
            Array.Copy(humanAnchors, _humanAnchorPositions, copyAnchors);
            _humanAnchorCount = copyAnchors;
        }
        else
        {
            _humanAnchorCount = 0;
        }

        if (humanEntities != null)
        {
            int copyEntities = Math.Min(humanEntityCount, MaxHumanAnchors);
            Array.Copy(humanEntities, _humanEntities, copyEntities);
            _humanEntityCount = copyEntities;
        }
        else
        {
            _humanEntityCount = 0;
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
            if (aliveList == null)
            {
                if (IsInRaid)
                {
                    ExitRaid("AllAlivePlayersList null");
                }
                return;
            }

            bool headlessMode = Plugin.IsHeadlessModeActive;
            if (!headlessMode && mainPlayer == null)
            {
                if (IsInRaid)
                {
                    ExitRaid("MainPlayer null");
                }
                return;
            }

            string sceneNow = null;
            if (headlessMode && mainPlayer == null)
            {
                sceneNow = SceneManager.GetActiveScene().name ?? string.Empty;
                if (IsMenuOrTransitionScene(sceneNow))
                {
                    if (IsInRaid)
                    {
                        ExitRaid($"Headless returned to non-raid scene '{sceneNow}'");
                    }
                    return;
                }

                var botGameCheck = Singleton<IBotGame>.Instance;
                int regCount = 0;
                try { regCount = gw.RegisteredPlayers?.Count ?? 0; } catch { }
                bool hasRaidActivity = (botGameCheck?.BotsController != null) || aliveList.Count > 0 || regCount > 0;
                if (!hasRaidActivity)
                {
                    if (IsInRaid)
                    {
                        ExitRaid("Headless raid inactive");
                    }
                    return;
                }
            }

            bool worldReplaced = IsInRaid && (GameWorld == null || GameWorld.Pointer != gw.Pointer);
            if (worldReplaced)
            {
                ExitRaid("GameWorld instance replaced");
            }

            GameWorld = gw;
            MainPlayer = mainPlayer;
            // CRITICAL: Keep MainPlayerPtr == IntPtr.Zero on Fika-Headless so Rust's ArmsLateUpdate
            // never falsely marks explicit SyncTransforms completed for a remote player!
            // Multi-human player exemption is handled via NativeBridge.SyncHumanPlayers().
            MainPlayerPtr = mainPlayer != null ? mainPlayer.Pointer : IntPtr.Zero;
            IsHeadlessRaid = headlessMode && mainPlayer == null;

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
                if (IsHeadlessRaid)
                {
                    RefreshHeadlessHumansFallback(gw, aliveList);
                }
                else
                {
                    _humanAnchorCount = 0;
                    _humanEntityCount = 0;
                    if (mainPlayer != null)
                    {
                        _humanAnchorPositions[0] = mainPlayer.Position;
                        _humanAnchorCount = 1;
                    }
                }

                ActiveSceneName = sceneNow ?? (SceneManager.GetActiveScene().name ?? string.Empty);
                IsInRaid = true;
                RaidEnterRealtime = Time.realtimeSinceStartup;
                FirstBotsRealtime = -1f;
                HasSeenBotsThisRaid = false;
                _fallbackScanTicker = 0;
                Plugin.LogSource.LogInfo(
                    IsHeadlessRaid
                        ? $"[RaidContext] Entered Fika-Headless raid: Scene='{ActiveSceneName}', Alive={aliveList.Count}, Humans={_humanAnchorCount} (Entities={_humanEntityCount})"
                        : $"[RaidContext] Entered raid: Scene='{ActiveSceneName}', MainPlayer={MainPlayer.ProfileId}");
                OnRaidEnter?.Invoke();
            }

            // When M1b is active (client) or headless AI tables are active (headless), BodyLodController feeds all counts in a single pass.
            // Only fall back to low-rate scanning here when optimization is paused/Off.
            if (IsHeadlessRaid)
            {
                if (!ModConfig.RuntimeActive.Value || ModConfig.M1Stage.Value == M1StagePreset.Off)
                {
                    if ((_fallbackScanTicker++ & 15) == 0)
                    {
                        RefreshHeadlessHumansFallback(gw, aliveList);
                        RefreshLightweightFallback(aliveList, capturePtrs: false);
                        NativeBridge.SyncHumanPlayers(_humanEntities, _humanEntityCount);
                    }
                }
            }
            else if (!ModConfig.IsM1bActive)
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

    private static bool IsMenuOrTransitionScene(string sceneName)
    {
        if (string.IsNullOrEmpty(sceneName)) return true;
        return sceneName.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0 ||
               sceneName.IndexOf("CommonUIScene", StringComparison.OrdinalIgnoreCase) >= 0 ||
               sceneName.IndexOf("EnvironmentUIScene", StringComparison.OrdinalIgnoreCase) >= 0 ||
               sceneName.IndexOf("Login", StringComparison.OrdinalIgnoreCase) >= 0 ||
               sceneName.IndexOf("Preloader", StringComparison.OrdinalIgnoreCase) >= 0 ||
               sceneName.IndexOf("Empty", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static void RefreshHeadlessHumansFallback(GameWorld gw, Il2CppSystem.Collections.Generic.List<Player> aliveList)
    {
        int anchorCount = 0;
        int entityCount = 0;
        int profileCount = 0;

        try
        {
            int aliveCount = aliveList.Count;
            for (int i = 0; i < aliveCount; i++)
            {
                var p = aliveList[i];
                if (p == null || p.IsAI) continue;
                try
                {
                    if (p.AIData?.BotOwner != null) continue;
                }
                catch { }

                IntPtr pPtr = p.Pointer;
                if (pPtr != IntPtr.Zero && entityCount < MaxHumanAnchors)
                {
                    IntPtr ccPtr = IntPtr.Zero;
                    try
                    {
                        var cc = p.CharacterController?.TryCast<SimpleCharacterController>();
                        if (cc != null) ccPtr = cc.Pointer;
                    }
                    catch { }

                    _humanEntities[entityCount++] = new NativeHumanEntityInput
                    {
                        PlayerPtr = pPtr,
                        CcPtr = ccPtr
                    };
                }

                if (anchorCount < MaxHumanAnchors)
                {
                    _humanAnchorPositions[anchorCount++] = p.Position;
                }

                if (profileCount < MaxHumanAnchors)
                {
                    string pid = null;
                    try { pid = p.ProfileId; } catch { }
                    if (!string.IsNullOrEmpty(pid))
                    {
                        _seenHumanProfiles[profileCount++] = pid;
                    }
                }
            }
        }
        catch { }

        // Merge any additional alive non-AI IPlayer (e.g. Fika ObservedPlayerView) from RegisteredPlayers
        try
        {
            var reg = gw.RegisteredPlayers;
            if (reg != null)
            {
                int regCount = reg.Count;
                for (int i = 0; i < regCount && anchorCount < MaxHumanAnchors; i++)
                {
                    var ip = reg[i];
                    if (ip == null || ip.IsAI) continue;
                    try
                    {
                        var hc = ip.HealthController;
                        if (hc != null && !hc.IsAlive) continue;
                    }
                    catch { }

                    string pid = null;
                    try { pid = ip.ProfileId; } catch { }
                    if (!string.IsNullOrEmpty(pid) && ContainsProfile(_seenHumanProfiles, profileCount, pid))
                    {
                        continue;
                    }

                    _humanAnchorPositions[anchorCount++] = ip.Position;
                    if (!string.IsNullOrEmpty(pid) && profileCount < MaxHumanAnchors)
                    {
                        _seenHumanProfiles[profileCount++] = pid;
                    }
                }
            }
        }
        catch { }

        _humanAnchorCount = anchorCount;
        _humanEntityCount = entityCount;
    }

    internal static bool ContainsProfile(string[] buffer, int count, string profileId)
    {
        for (int i = 0; i < count; i++)
        {
            if (string.Equals(buffer[i], profileId, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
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
        IsHeadlessRaid = false;
        GameWorld = null;
        MainPlayer = null;
        MainPlayerPtr = IntPtr.Zero;
        BotsController = null;
        _aiPlayerPtrCount = 0;
        _humanAnchorCount = 0;
        _humanEntityCount = 0;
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
