using System;
using System.Text;
using SPTMultiCoreAI.Core;
using UnityEngine;

namespace SPTMultiCoreAI.Diagnostics;

internal static class ProfilerHud
{
    private static float _nextRefreshTime;
    private static string _headerLine = string.Empty;
    private static string _bodyText = string.Empty;
    private static int _bodyLineCount = 4;

    private static string _toastMessage = string.Empty;
    private static float _toastExpireRealtime;

    private static GUIStyle _boxStyle;
    private static GUIStyle _headerStyle;
    private static GUIStyle _bodyStyle;
    private static GUIStyle _toastStyle;
    private static Texture2D _bgTex;

    internal static void ForceRefresh()
    {
        _nextRefreshTime = 0f;
    }

    internal static void NotifyToast(string msg, float durationSeconds = 6.0f)
    {
        _toastMessage = msg ?? string.Empty;
        _toastExpireRealtime = Time.realtimeSinceStartup + durationSeconds;
        _nextRefreshTime = 0f;
    }

    internal static void Render()
    {
        if (!RaidContext.IsInRaid || ModConfig.HudMode.Value == HudDisplayMode.Hidden || GUI.skin == null)
        {
            return;
        }

        try
        {
            EnsureStyles();

            float now = Time.realtimeSinceStartup;
            if (now >= _nextRefreshTime)
            {
                _nextRefreshTime = now + 0.25f;
                RebuildLines();
            }

            bool hasToast = !string.IsNullOrEmpty(_toastMessage) && now < _toastExpireRealtime;
            float x = ModConfig.HudX.Value;
            float y = ModConfig.HudY.Value;
            float w = ModConfig.HudMode.Value == HudDisplayMode.Detailed ? 540f : 500f;
            float lineH = 17f;
            float h = 28f + _bodyLineCount * lineH + (hasToast ? 22f : 6f);

            _headerStyle.normal.textColor = ModConfig.RuntimeActive.Value
                ? new Color(0.40f, 0.95f, 0.72f, 1f)
                : new Color(0.85f, 0.72f, 0.40f, 1f);

            GUI.Box(new Rect(x, y, w, h), string.Empty, _boxStyle);
            GUI.Label(new Rect(x + 8f, y + 5f, w - 16f, 20f), _headerLine, _headerStyle);
            GUI.Label(new Rect(x + 8f, y + 25f, w - 16f, _bodyLineCount * lineH + 4f), _bodyText, _bodyStyle);

            if (hasToast)
            {
                GUI.Label(new Rect(x + 8f, y + h - 22f, w - 16f, 18f), $"» {_toastMessage}", _toastStyle);
            }
        }
        catch
        {
            // Never allow HUD rendering issues to impact gameplay
        }
    }

    private static void RebuildLines()
    {
        string stateTag = ModConfig.RuntimeActive.Value ? "ACTIVE" : "PAUSED";
        _headerLine = $"[SPT-MultiCore-AI v{Plugin.PluginVersion} | M0] {stateTag} | Tier:{ModConfig.HookTier.Value} ({ProfilerPatches.AttachedCount}/{ProfilerPatches.TotalAttemptedCount}) | F6:HUD F7:Toggle F8:Dump";

        var snap = HierarchicalProfiler.GetLatestOrCurrentSnapshot();
        double liveMs = HierarchicalProfiler.LiveSmoothFrameMs;
        double liveFps = liveMs > 0.05 ? 1000.0 / liveMs : 0.0;

        var sb = new StringBuilder(1024);
        int lines = 0;

        if (snap != null && snap.SampleFrames > 0)
        {
            sb.AppendLine($"FPS: {liveFps:F1} (Win:{snap.AvgFps:F1}, 1%Low:{snap.OnePercentLowFps:F1}) | Frame: {snap.AvgFrameMs:F2}ms (P95:{snap.P95FrameMs:F2}ms) [{snap.SampleFrames}f]");
            lines++;
            sb.AppendLine($"AI: Alive={RaidContext.AliveAiCount}/{RaidContext.TotalAiCount} | Combat={RaidContext.CombatAiCount} | Paused={RaidContext.PausedAiCount} | Culled={RaidContext.CulledHiddenAiCount} | {EngineAudit.LastShortStatus}");
            lines++;
            sb.AppendLine($"Ledger(Base {snap.BaselineNoAiMs:F1}ms): Brain={snap.BrainRootMs:F2}ms | Body={snap.BodyRootMs:F2}ms | MgdAI={snap.ManagedAiTotalMs:F2}ms | BlackBox={snap.EstimatedNativeBlackBoxMs:F2}ms");
            lines++;
            sb.AppendLine($"Probes(RAlt+F6/F7/F8/F9): A={ProbeARaycastBatch.StatusShort} | B={ProbeBNavWorld.StatusShort}");
            lines++;

            if (ModConfig.HudMode.Value == HudDisplayMode.Detailed)
            {
                sb.AppendLine($"-- Brain ({snap.BrainRootMs:F2}ms) --  Calls/f={snap.TotalHookCallsPerFrame:F0}");
                lines++;
                AppendSlotLine(sb, snap, ProfileSlot.Brain_AITaskManager, "AITaskManager", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Brain_LookSensor, "  LookSensor", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Brain_VisionCast, "    VisionCast", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Brain_ShootCast, "    ShootCast", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Brain_UpdateManual, "BotOwner.UpdateManual", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Brain_CoverSearch, "  CoverSearch", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Brain_PathFindFull, "  PathFindFull", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Brain_PathFindNav, "    FindPath(Nav)", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Brain_Connections, "BotsConnections", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Brain_CalcGoal, "  BotCalcGoal", ref lines);

                sb.AppendLine($"-- AI Body ({snap.BodyRootMs:F2}ms) --");
                lines++;
                AppendSlotLine(sb, snap, ProfileSlot.Body_ManualUpdate, "LocalPlayer.ManualUpd", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Body_ComplexUpdate, "Player.ComplexUpdate", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Body_LocalSceneIkBatch, "LocalSceneIkBatch(stat)", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Body_FBBIKUpdate, "FBBIKUpdate", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Body_BodyUpdate, "BodyUpdate", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Body_ArmsUpdate, "ArmsUpdate+Late", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Body_HealthUpdate, "HealthUpdate", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Body_TriggerSearcher, "TriggerSearcher", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Body_Audio, "AudioUpdates", ref lines);
                sb.AppendLine($"  Roots: Upd={snap.SlotAvgMs[(int)ProfileSlot.Body_UpdateTick]:F2} Fix={snap.SlotAvgMs[(int)ProfileSlot.Body_FixedUpdate]:F2}+{snap.SlotAvgMs[(int)ProfileSlot.Body_FixedUpdateTick]:F2} Late={snap.SlotAvgMs[(int)ProfileSlot.Body_LateUpdate]:F2}ms");
                lines++;
            }
        }
        else
        {
            sb.AppendLine($"FPS: {liveFps:F1} ({liveMs:F2}ms) | Warming up profiler window...");
            lines++;
            sb.AppendLine($"AI: Alive={RaidContext.AliveAiCount}/{RaidContext.TotalAiCount} | Combat={RaidContext.CombatAiCount} | {EngineAudit.LastShortStatus}");
            lines++;
            sb.AppendLine($"Probes(RAlt+F6/F7/F8/F9): A={ProbeARaycastBatch.StatusShort} | B={ProbeBNavWorld.StatusShort}");
            lines++;
        }

        _bodyText = sb.ToString().TrimEnd();
        _bodyLineCount = lines;
    }

    private static void AppendSlotLine(StringBuilder sb, ProfilerSnapshot snap, ProfileSlot slot, string label, ref int lines)
    {
        int i = (int)slot;
        double ms = snap.SlotAvgMs[i];
        double calls = snap.SlotAvgCalls[i];
        sb.AppendLine($"{label,-24} {ms,6:F3} ms  ({calls,5:F1}/f)");
        lines++;
    }

    private static void EnsureStyles()
    {
        if (_bgTex == null)
        {
            _bgTex = new Texture2D(1, 1);
            _bgTex.SetPixel(0, 0, new Color(0.04f, 0.06f, 0.09f, 0.78f));
            _bgTex.Apply();
            UnityEngine.Object.DontDestroyOnLoad(_bgTex);
        }

        if (_boxStyle == null)
        {
            _boxStyle = new GUIStyle(GUI.skin.box);
            _boxStyle.normal.background = _bgTex;
        }

        if (_headerStyle == null)
        {
            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                wordWrap = false
            };
        }

        if (_bodyStyle == null)
        {
            _bodyStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                wordWrap = false
            };
            _bodyStyle.normal.textColor = new Color(0.92f, 0.95f, 0.98f, 1f);
        }

        if (_toastStyle == null)
        {
            _toastStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                wordWrap = false
            };
            _toastStyle.normal.textColor = new Color(1.0f, 0.86f, 0.35f, 1f);
        }
    }
}
