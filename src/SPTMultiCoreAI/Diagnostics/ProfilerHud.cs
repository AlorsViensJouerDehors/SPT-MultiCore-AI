using System.Text;
using SPTMultiCoreAI.BodyLod;
using SPTMultiCoreAI.Core;
using SPTMultiCoreAI.Native;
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
        if (!RaidContext.IsInRaid || ModConfig.HudMode.Value == HudDisplayMode.Hidden)
        {
            return;
        }

        // Fixed-rect HUD only needs to draw during Repaint (skips redundant Layout/MouseMove IMGUI passes)
        var ev = Event.current;
        if (ev == null || ev.type != EventType.Repaint || GUI.skin == null)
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
            float w = ModConfig.HudMode.Value == HudDisplayMode.Detailed ? 650f : 630f;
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
        catch { }
    }

    private static void RebuildLines()
    {
        string stateTag = ModConfig.RuntimeActive.Value ? $"Stage:{ModConfig.M1Stage.Value}" : "PAUSED";
        _headerLine = $"[SPT-MultiCore-AI v{Plugin.PluginVersion}] {stateTag} | Prof:{ModConfig.HookTier.Value} | Ins:Stage F6:HUD F7:Pause F8:Dump";

        var snap = HierarchicalProfiler.GetLatestOrCurrentSnapshot();
        double liveMs = HierarchicalProfiler.LiveSmoothFrameMs;
        double liveFps = liveMs > 0.05 ? 1000.0 / liveMs : 0.0;

        var sb = new StringBuilder(2048);
        int lines = 0;

        if (snap != null && snap.SampleFrames > 0)
        {
            int targetWin = ModConfig.WindowFrames.Value;
            string winStatus = HierarchicalProfiler.HasCompletedWindowForCurrentStage
                ? $"{snap.SampleFrames}f READY ({HierarchicalProfiler.CurrentWindowFrameCount}/{targetWin})"
                : $"{snap.SampleFrames}/{targetWin}f";
            sb.AppendLine($"FPS: {liveFps:F1} (Win:{snap.AvgFps:F1}, 1%Low:{snap.OnePercentLowFps:F1}) | Frame: {snap.AvgFrameMs:F2}ms (P95:{snap.P95FrameMs:F2}, P99:{snap.P99FrameMs:F2}) [{winStatus}]");
            lines++;
            sb.AppendLine($"AI: Alive={RaidContext.AliveAiCount}/{RaidContext.TotalAiCount} | Vis={BodyLodController.CountT0 + BodyLodController.CountT1 + BodyLodController.CountT2} | Cbt={RaidContext.CombatAiCount} | Cul={RaidContext.CulledHiddenAiCount} | {AffinityTuner.StatusShort}");
            lines++;
            sb.AppendLine($"LOD(T0/1/2/3): {BodyLodController.CountT0}/{BodyLodController.CountT1}/{BodyLodController.CountT2}/{BodyLodController.CountT3} | AnimThr={BodyLodController.CountAnimThrottled} | Optic={(BodyLodController.IsOpticActiveNow ? "ON" : "off")} (O:{BodyLodController.CountOpticWakes}/H:{BodyLodController.CountHitWakes})");
            lines++;
            if (ModConfig.IsM4Active)
            {
                sb.AppendLine(NativeBridge.BuildHudStatusLine());
                lines++;
            }
            if (ModConfig.IsV2Active)
            {
                sb.AppendLine(NativeBridge.BuildV2HudStatusLine());
                lines++;
            }
            if (ModConfig.IsV3Active)
            {
                string v3Line = NativeBridge.BuildV3HudStatusLine();
                if (!string.IsNullOrEmpty(v3Line))
                {
                    sb.AppendLine(v3Line);
                    lines++;
                }
            }
            if (snap.HookTier != ProfilerHookTier.Off && snap.AttachedHooks > 0)
            {
                string baseStr = snap.HasSceneBaseline ? $"Base {snap.BaselineNoAiMs:F1}ms, Res={snap.ResidualUnhookedMs:F2}ms" : "NoSceneBase";
                sb.AppendLine($"Hooks({baseStr}): Brain={snap.BrainRootMs:F2} | Body={snap.BodyRootMs:F2} | MgdAI={snap.ManagedAiTotalMs:F2}ms");
                lines++;
            }
            else
            {
                string stl = snap.StealSpinPatched ? "0x7F" : "0x0A";
                string pose = snap.HasPlayerPose ? $"({snap.PlayerPosX:F0},{snap.PlayerPosY:F0},{snap.PlayerPosZ:F0}) Y={snap.PlayerYawDeg:F0}" : "-";
                sb.AppendLine($"V2.6 A/B [{snap.ConfigHash}]: Spin={snap.SpinUs}us/{stl} Iso={snap.IsoMode} T2P={(snap.T2ParallelActive ? 1 : 0)} VP={(snap.NativeVisualPropActive ? 1 : 0)} | Pos={pose}");
                lines++;
            }

            if (ModConfig.HudMode.Value == HudDisplayMode.Detailed)
            {
                sb.AppendLine($"-- Brain ({snap.BrainRootMs:F2}ms) --  Calls/f={snap.TotalHookCallsPerFrame:F0}  WorkerTID={LodWorkerScheduler.LastWorkerThreadId}");
                lines++;
                AppendSlotLine(sb, snap, ProfileSlot.Brain_AITaskManager, "AITaskManager", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Brain_LookSensor, "  LookSensor", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Brain_VisionCast, "    VisionCast(DoCast)", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Brain_UpdateManual, "BotOwner.UpdateManual", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Brain_AICoreController, "AICoreController.Upd", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Brain_PathFindFull, "  PathFindFull", ref lines);

                sb.AppendLine($"-- AI Body ({snap.BodyRootMs:F2}ms) --  Roots: Upd={snap.SlotAvgMs[(int)ProfileSlot.Body_UpdateTick]:F2} Late={snap.SlotAvgMs[(int)ProfileSlot.Body_LateUpdate]:F2}ms");
                lines++;
                AppendSlotLine(sb, snap, ProfileSlot.Body_ManualUpdate, "LocalPlayer.ManualUpd", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Body_DelayedMove, "MovementCtx.DelayedMv", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Body_VisualPass, "Player.VisualPass", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Body_ArmsUpdate, "ArmsUpdate+Late", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Body_TriggerSearcher, "  TriggerSearcher", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.Body_HealthUpdate, "  HealthUpdate", ref lines);

                sb.AppendLine($"-- World Unmask ({snap.WorldSubsystemsTotalMs:F2}ms) --");
                lines++;
                AppendSlotLine(sb, snap, ProfileSlot.World_SpatialAudio, "SpatialAudio.Upd+Late", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.World_BetterAudio, "BetterAudio.Upd+Late", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.World_ObservedCulling, "ObservedCulling.Upd", ref lines);
                AppendSlotLine(sb, snap, ProfileSlot.World_PlayerSpirit, "PlayerSpiritBase.Upd", ref lines);
            }
        }
        else
        {
            sb.AppendLine($"FPS: {liveFps:F1} ({liveMs:F2}ms) | Warming up profiler window... [{ModConfig.ActiveM1SummaryTag()}]");
            lines++;
            sb.AppendLine($"AI: Alive={RaidContext.AliveAiCount}/{RaidContext.TotalAiCount} | Cbt={RaidContext.CombatAiCount} | {AffinityTuner.StatusShort}");
            lines++;
            sb.AppendLine($"LOD(T0/1/2/3): {BodyLodController.CountT0}/{BodyLodController.CountT1}/{BodyLodController.CountT2}/{BodyLodController.CountT3} | AnimThr={BodyLodController.CountAnimThrottled}");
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
