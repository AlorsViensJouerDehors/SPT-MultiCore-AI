using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using EFT;
using EFT.CameraControl;
using SPTMultiCoreAI.BodyLod;
using SPTMultiCoreAI.Core;
using Unity.Jobs.LowLevel.Unsafe;
using UnityEngine;

namespace SPTMultiCoreAI.Diagnostics;

internal static class EngineAudit
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessAffinityMask(IntPtr hProcess, out UIntPtr lpProcessAffinityMask, out UIntPtr lpSystemAffinityMask);

    internal static string LastShortStatus { get; private set; } = "Pending";

    internal static void RunAndSave(string triggerReason)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine($"# Engine Multi-Core & Default State Audit ({triggerReason})");
        sb.AppendLine();
        sb.AppendLine($"- **Timestamp (Local)**: `{DateTime.Now:yyyy-MM-dd HH:mm:ss}`");
        sb.AppendLine($"- **Scene**: `{RaidContext.ActiveSceneName}` | **Alive AI**: `{RaidContext.AliveAiCount}` (Total: `{RaidContext.TotalAiCount}`)");
        sb.AppendLine($"- **M1 Stage**: `{ModConfig.M1Stage.Value}` (`{ModConfig.ActiveM1SummaryTag()}`) | **AffinityTuner**: `{AffinityTuner.StatusShort}`");
        sb.AppendLine($"- **MyAILimit Detected**: `{Plugin.MyAILimitDetected}`");
        sb.AppendLine($"- **Profiler HookTier**: `{ModConfig.HookTier.Value}` (`{ProfilerPatches.AttachedCount}/{ProfilerPatches.TotalAttemptedCount}` profiler, `{BodyLodPatches.AttachedCount}/{BodyLodPatches.TotalAttemptedCount}` M1 functional)");
        sb.AppendLine($"- **Layout Verifier**: `Raycast={Il2CppLayoutVerifier.IsRaycastLayoutVerified}`, `NavNode={Il2CppLayoutVerifier.IsNavNodeLayoutVerified}`");
        sb.AppendLine();

        // 1. CPU Affinity & Unity Job System
        sb.AppendLine("## 1. CPU Affinity & Unity Job System");
        int procMaskCores = -1;
        int sysMaskCores = -1;
        string affinityNote = "Unknown";
        try
        {
            if (GetProcessAffinityMask(GetCurrentProcess(), out UIntPtr procMask, out UIntPtr sysMask))
            {
                ulong pm = procMask.ToUInt64();
                ulong sm = sysMask.ToUInt64();
                procMaskCores = BitOperations.PopCount(pm);
                sysMaskCores = BitOperations.PopCount(sm);
                bool restricted = procMaskCores < sysMaskCores;
                affinityNote = restricted
                    ? $"RESTRICTED ({procMaskCores}/{sysMaskCores} logical cores active — check 'Use only physical cores'!)"
                    : $"FULL ({procMaskCores}/{sysMaskCores} logical cores)";
                sb.AppendLine($"- **Win32 ProcessAffinityMask**: `0x{pm:X}` ({procMaskCores} cores) / **SystemMask**: `0x{sm:X}` ({sysMaskCores} cores) → **{affinityNote}**");
            }
            else
            {
                sb.AppendLine($"- **Win32 ProcessAffinityMask**: failed (Win32Error={Marshal.GetLastWin32Error()})");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"- **Win32 ProcessAffinityMask**: exception `{ex.Message}`");
        }

        int jobWorkerCount = -1;
        int jobWorkerMax = -1;
        int queueWorkers = -1;
        try
        {
            jobWorkerCount = JobsUtility.JobWorkerCount;
            jobWorkerMax = JobsUtility.JobWorkerMaximumCount;
            queueWorkers = JobsUtility.GetJobQueueWorkerThreadCount();
            sb.AppendLine($"- **Environment.ProcessorCount**: `{Environment.ProcessorCount}`");
            sb.AppendLine($"- **JobsUtility.JobWorkerCount**: `{jobWorkerCount}` / **JobWorkerMaximumCount**: `{jobWorkerMax}` / **QueueWorkerThreadCount**: `{queueWorkers}`");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"- **JobsUtility**: exception `{ex.Message}`");
        }
        sb.AppendLine();

        // 2. Physics & Frame Settings
        sb.AppendLine("## 2. Physics & Frame Configuration");
        try
        {
            sb.AppendLine($"- **Physics.autoSyncTransforms**: `{Physics.autoSyncTransforms}`");
            sb.AppendLine($"- **Physics.simulationMode**: `{Physics.simulationMode}`");
            sb.AppendLine($"- **Time.fixedDeltaTime**: `{Time.fixedDeltaTime:F4}s` ({1f / Math.Max(0.0001f, Time.fixedDeltaTime):F1} Hz) | **maximumDeltaTime**: `{Time.maximumDeltaTime:F4}s`");
            sb.AppendLine($"- **QualitySettings.vSyncCount**: `{QualitySettings.vSyncCount}` | **Application.targetFrameRate**: `{Application.targetFrameRate}`");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"- **Physics/Time**: exception `{ex.Message}`");
        }
        try
        {
            var hs = EFTHardSettings.Instance;
            if (hs != null)
            {
                sb.AppendLine($"- **EFTHardSettings**: `CULL_GROUNDER={hs.CULL_GROUNDER:F1}m`, `AnimatorCullDistance={hs.AnimatorCullDistance:F1}m`, `CULLING_PLAYER_DISTANCE={hs.CULLING_PLAYER_DISTANCE:F1}m`");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"- **EFTHardSettings**: exception `{ex.Message}`");
        }
        sb.AppendLine();

        // 3. Dual-Frustum Camera Interface Check
        sb.AppendLine("## 3. CameraManager & OpticCameraManager Check");
        try
        {
            var camMgr = CameraManager.Instance;
            if (camMgr == null)
            {
                sb.AppendLine("- **CameraManager.Instance**: `null`");
            }
            else
            {
                var mainCam = camMgr.Camera;
                var opticMgr = camMgr.OpticCameraManager;
                var opticCam = opticMgr?.Camera;
                string camMgrType = camMgr.TryCast<Il2CppSystem.Object>()?.GetIl2CppType()?.FullName ?? camMgr.GetType().Name;
                string opticMgrType = opticMgr != null
                    ? (opticMgr.TryCast<Il2CppSystem.Object>()?.GetIl2CppType()?.FullName ?? opticMgr.GetType().Name)
                    : "null";
                sb.AppendLine($"- **CameraManager.Instance**: `{camMgrType}` | **FOV**: `{camMgr.Fov:F1}`");
                sb.AppendLine($"- **Main Camera**: `{(mainCam != null ? $"{mainCam.name} (enabled={mainCam.enabled}, fov={mainCam.fieldOfView:F1})" : "null")}`");
                sb.AppendLine($"- **OpticCameraManager**: `{opticMgrType}`");
                sb.AppendLine($"- **Optic Camera**: `{(opticCam != null ? $"{opticCam.name} (enabled={opticCam.enabled}, fov={opticCam.fieldOfView:F1})" : "null")}` | **CurrentOpticSight**: `{(opticMgr?.CurrentOpticSight != null ? opticMgr.CurrentOpticSight.name : "null")}`");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"- **CameraManager**: exception `{ex.Message}`");
        }
        sb.AppendLine();

        // 4. AITaskManager Native Time-Slicing Params
        sb.AppendLine("## 4. AITaskManager Native Regular Task Groups");
        try
        {
            var bc = RaidContext.BotsController;
            var tm = bc?.AiTaskManager;
            if (tm == null)
            {
                sb.AppendLine("- **BotsController.AiTaskManager**: `null`");
            }
            else
            {
                var groups = tm._regularTasks;
                if (groups == null)
                {
                    sb.AppendLine("- **_regularTasks**: `null`");
                }
                else
                {
                    sb.AppendLine($"- **Group Count**: `{groups.Count}`");
                    if (groups.ContainsKey(EAITaskGroupType.LookSensor))
                    {
                        var g = groups[EAITaskGroupType.LookSensor];
                        sb.AppendLine($"  - `LookSensor`: `Tasks={g.Datas?.Count ?? -1}`, `DefaultUpdatePeriod={g.DefaultUpdatePeriod:F3}s`, `AverageTaskCount={g.AverageTaskCount}`, `MaxUpdatePeriod={g.MaxUpdatePeriod:F3}s`, `LastIdx={g._lastHandledIndex}`");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"- **AITaskManager**: exception `{ex.Message}`");
        }
        sb.AppendLine();

        // 5. GameWorld Culling Controllers & AI LocalPlayer Defaults
        sb.AppendLine("## 5. GameWorld Culling & Sample AI LocalPlayer Defaults");
        try
        {
            var gw = RaidContext.GameWorld;
            sb.AppendLine($"- **GameWorld.BotsCulling**: `{(gw?.BotsCulling != null ? $"Present (ForcedHidden={gw.BotsCulling.PlayerIdToForcedHidden?.Count ?? 0})" : "null")}`");
            sb.AppendLine($"- **GameWorld.BotsCullingClientController**: `{(gw?.BotsCullingClientController != null ? $"Present (enabled={gw.BotsCullingClientController.enabled})" : "null")}`");
            if (gw != null)
            {
                sb.AppendLine($"- **GameWorld.CulledPlayersCount / TotalPlayersCountToCull**: `{gw.CulledPlayersCount()} / {gw.TotalPlayersCountToCull()}`");
            }

            var alive = gw?.AllAlivePlayersList;
            if (alive != null)
            {
                sb.AppendLine();
                sb.AppendLine("| # | Id | Dist(m) | EnabledAnimators | BodyMode | BodyAnimType / En / Cull / Keep | ArmsCull | botPlayerCulling | Visible | Hit/Armor |");
                sb.AppendLine("| :-: | :-: | :-: | :--- | :-: | :--- | :-: | :--- | :-: | :-: |");

                UnityEngine.Vector3 mainPos = RaidContext.MainPlayer != null ? RaidContext.MainPlayer.Position : UnityEngine.Vector3.zero;
                int shown = 0;
                for (int i = 0; i < alive.Count && shown < 8; i++)
                {
                    var p = alive[i];
                    if (p == null || !p.IsAI) continue;

                    shown++;
                    float dist = UnityEngine.Vector3.Distance(mainPos, p.Position);
                    var lp = p.TryCast<LocalPlayer>();
                    var bpc = lp?.botPlayerCulling;
                    string cullStr = bpc != null ? $"Mode={bpc.Mode}(Vis={bpc.IsVisible})" : "null";
                    int hitCols = p._hitColliders != null ? p._hitColliders.Length : -1;
                    int armorCols = p._armorPlateColliders != null ? p._armorPlateColliders.Length : -1;

                    string bodyAnimInfo = "null";
                    try
                    {
                        var ba = p.BodyAnimatorCommon;
                        if (ba != null)
                        {
                            string baType = ba.TryCast<Il2CppSystem.Object>()?.GetIl2CppType()?.Name ?? ba.GetType().Name;
                            bodyAnimInfo = $"{baType} / en={ba.enabled} / {ba.cullingMode} / keep={ba.keepAnimatorControllerStateOnDisable}";
                        }
                    }
                    catch { bodyAnimInfo = "err"; }

                    string armsCull = "null";
                    try
                    {
                        var aa = p.GetArmsAnimatorCommon();
                        if (aa != null) armsCull = $"{aa.cullingMode}(en={aa.enabled})";
                    }
                    catch { armsCull = "err"; }

                    sb.AppendLine(
                        $"| {shown} | {p.Id} | {dist:F1} | `{p.EnabledAnimators}` | `{p.BodyUpdateMode}` | `{bodyAnimInfo}` | `{armsCull}` | `{cullStr}` | `{p.IsVisible}/{p.IsVisibleToCamera}` | `{hitCols}/{armorCols}` |");
                }
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"- **LocalPlayer sampling**: exception `{ex.Message}`");
        }

        string reportText = sb.ToString();
        string filePath = ProfilerReportWriter.WriteMarkdownReport("engine_audit", reportText);

        LastShortStatus = $"Cores:{procMaskCores}/{sysMaskCores} JobW:{jobWorkerCount}/{jobWorkerMax}";
        Plugin.LogSource.LogInfo($"[EngineAudit] Complete ({triggerReason}) | {LastShortStatus} | Affinity={affinityNote} | Saved -> {filePath}");
        ProfilerHud.NotifyToast($"EngineAudit saved ({LastShortStatus})");
    }
}
