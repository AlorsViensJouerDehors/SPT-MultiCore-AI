using System;
using EFT.EnvironmentEffect;
using SPTMultiCoreAI.Core;
using UnityEngine;

namespace SPTMultiCoreAI.Rendering;

/// <summary>
/// V2.5 E0-3 (Optional Visual Tradeoff, default Vanilla/Off):
/// Scene- & Environment-Adaptive Global Shadow Distance + Shadow Cascade Reduction lever targeting
/// Unity's `Camera::Cull_ShadowEntry` (7.30% Main Thread on Customs) and `UP!0x12FE834` shadow draw submission (8.05%).
///
/// Key engineering guarantees (verified via GameAssembly.dll disassembly of EnvironmentManager.Update):
/// 1. `EnvironmentManager.Update()` writes `QualitySettings.shadowDistance` every frame via an inlined ICALL.
///    Therefore, GlobalShadowOptimizer coordinates with `OpticCameraOptimizer`'s single `Camera.onPreCull` /
///    `Camera.onPostRender` pair: EFT computes the exact vanilla frame distance (with dawn/dusk long-shadow
///    correction), we apply our scale right before `Camera::Cull`, and immediately restore exact vanilla distance
///    after render — ZERO tug-of-war with EFT, ZERO RenderTexture reallocations, ZERO shader recompiles!
/// 2. `QualitySettings.shadowCascades` is NEVER toggled per-camera (avoids shader keyword churn). It is applied
///    statically on raid enter / config toggle and restored 100% losslessly on Vanilla / Stage=Off / Raid Exit.
/// 3. Automatically yields (passes through 100% vanilla distance) whenever `EnvironmentManager.IsMainThermalVisionOn`
///    is true so thermal sights are completely untouched.
/// 4. Smoothly interpolates the indoor/outdoor scale over ~0.35s so stepping through doorways never snaps shadows,
///    while F12 config toggles snap immediately for clean A/B F8 measurements.
/// </summary>
internal static class GlobalShadowOptimizer
{
    private const float EnvPollIntervalSec = 0.20f; // 5 Hz lightweight poll of EnvironmentManager
    private const float DoorwaySmoothSpeed = 3.2f;  // ~0.3s smooth indoor/outdoor blend

    private static float _lastEnvPollTime;
    private static bool _isIndoor;
    private static bool _isInBunker;
    private static bool _isThermalActive;
    private static bool _isStreetsScene;
    private static float _currentScale = 1.0f;
    private static bool _snapScaleNextTick = true;

    // Cascade state (static across cameras; restored on Vanilla / Off / RaidExit)
    private static bool _hasCapturedVanillaCascades;
    private static int _vanillaShadowCascades = 4;
    private static bool _cascadesOverridden;
    private static int _lastAppliedCascades = -1;

    // Live telemetry for F8 reports & HUD
    internal static float LastVanillaShadowDistance { get; private set; }
    internal static float LastAppliedMainShadowDistance { get; private set; }
    internal static int VanillaShadowCascades => _hasCapturedVanillaCascades ? _vanillaShadowCascades : QualitySettings.shadowCascades;
    internal static int ActiveShadowCascades => _cascadesOverridden ? _lastAppliedCascades : VanillaShadowCascades;
    internal static bool IsPlayerIndoorNow => _isIndoor || _isInBunker;
    internal static bool IsThermalActiveNow => _isThermalActive;
    internal static long MainShadowOverridePasses { get; private set; }

    internal static void OnRaidEnter()
    {
        _lastEnvPollTime = -10f;
        _isIndoor = false;
        _isInBunker = false;
        _isThermalActive = false;
        _isStreetsScene = RaidContext.ActiveSceneName.IndexOf("City", StringComparison.OrdinalIgnoreCase) >= 0;
        _currentScale = 1.0f;
        _snapScaleNextTick = true;
        MainShadowOverridePasses = 0;

        CaptureVanillaCascadesIfNeeded(forceRecapture: true);
        LastVanillaShadowDistance = SafeGetShadowDistance();
        LastAppliedMainShadowDistance = LastVanillaShadowDistance;

        PollEnvironmentNow();
        ApplyCascadePolicy("OnRaidEnter");
    }

    internal static void OnRaidExit()
    {
        RestoreCascades("OnRaidExit");
        _hasCapturedVanillaCascades = false;
        _isIndoor = false;
        _isInBunker = false;
        _isThermalActive = false;
        _currentScale = 1.0f;
        _snapScaleNextTick = true;
        MainShadowOverridePasses = 0;
    }

    internal static void Shutdown()
    {
        RestoreCascades("Shutdown");
        _hasCapturedVanillaCascades = false;
    }

    internal static void OnConfigOrStageChanged(string reason)
    {
        _snapScaleNextTick = true;
        if (!RaidContext.IsInRaid)
        {
            RestoreCascades(reason);
            return;
        }

        PollEnvironmentNow();
        ApplyCascadePolicy(reason);
    }

    /// <summary>
    /// Called once per frame in RuntimeBehaviour.Update (in raid).
    /// Polls EnvironmentManager at 5 Hz and advances smooth doorway transition.
    /// </summary>
    internal static void TickInRaid()
    {
        if (!RaidContext.IsInRaid) return;

        float now = Time.realtimeSinceStartup;
        if ((now - _lastEnvPollTime) >= EnvPollIntervalSec)
        {
            _lastEnvPollTime = now;
            PollEnvironmentNow();

            if (!BodyLod.OpticCameraOptimizer.IsShadowOverrideActive)
            {
                float liveDist = SafeGetShadowDistance();
                if (liveDist > 0.01f)
                {
                    LastVanillaShadowDistance = liveDist;
                    if (!IsDistanceOverrideActiveNow)
                    {
                        LastAppliedMainShadowDistance = liveDist;
                    }
                }
            }

            // Re-verify cascade override periodically in case user tweaked EFT's Graphics menu mid-raid
            if (IsCascadeOverrideActiveNow && QualitySettings.shadowCascades != _lastAppliedCascades)
            {
                _vanillaShadowCascades = QualitySettings.shadowCascades;
                _hasCapturedVanillaCascades = true;
                ApplyCascadePolicy("GraphicsMenuSync");
            }
        }

        float targetScale = ResolveTargetScale();
        if (_snapScaleNextTick || !IsDistanceOverrideActiveNow)
        {
            _currentScale = targetScale;
            _snapScaleNextTick = false;
        }
        else
        {
            float step = Mathf.Clamp01(Time.deltaTime * DoorwaySmoothSpeed);
            _currentScale = Mathf.MoveTowards(_currentScale, targetScale, step);
        }
    }

    /// <summary>
    /// Pure helper for OpticCameraOptimizer: computes the E0-3 main shadow distance without bumping main pass counters.
    /// </summary>
    internal static float ComputeEffectiveMainDistancePure(float vanillaDistance)
    {
        if (!IsDistanceOverrideActiveNow || _isThermalActive || vanillaDistance <= 0.01f)
            return vanillaDistance;

        float scale = Mathf.Clamp(_currentScale, 0.05f, 1.0f);
        if (scale >= 0.995f) return vanillaDistance;

        float minFloor = ResolveMinDistanceFloor(vanillaDistance);
        return Mathf.Clamp(vanillaDistance * scale, minFloor, vanillaDistance);
    }

    /// <summary>
    /// Called by OpticCameraOptimizer inside Camera.onPreCull for MainCamera / non-optic cameras.
    /// Zero IL2CPP calls when inactive; returns whether shadowDistance should be overridden.
    /// </summary>
    internal static bool TryComputeMainCameraShadowDistance(float vanillaDistance, out float targetDistance)
    {
        LastVanillaShadowDistance = vanillaDistance;
        targetDistance = ComputeEffectiveMainDistancePure(vanillaDistance);

        if (targetDistance >= vanillaDistance - 0.01f)
        {
            LastAppliedMainShadowDistance = vanillaDistance;
            return false;
        }

        LastAppliedMainShadowDistance = targetDistance;
        MainShadowOverridePasses++;
        return true;
    }

    internal static bool IsDistanceOverrideActiveNow =>
        RaidContext.IsInRaid &&
        ModConfig.IsV2Active &&
        ModConfig.V25GlobalShadowMode.Value != GlobalShadowMode.Vanilla;

    internal static bool IsCascadeOverrideActiveNow =>
        RaidContext.IsInRaid &&
        ModConfig.IsV2Active &&
        ModConfig.V25ShadowCascadeMode.Value != ShadowCascadeMode.Vanilla;

    internal static string BuildTelemetryShort()
    {
        string envTag = _isInBunker ? "Bnk" : (_isIndoor ? "In" : "Out");
        string distPart = IsDistanceOverrideActiveNow
            ? $"{ModConfig.V25GlobalShadowMode.Value}({envTag}:{LastAppliedMainShadowDistance:F0}/{LastVanillaShadowDistance:F0}m)"
            : $"Van({LastVanillaShadowDistance:F0}m)";
        string cascPart = IsCascadeOverrideActiveNow
            ? $"C:{VanillaShadowCascades}->{ActiveShadowCascades}"
            : $"C:{VanillaShadowCascades}";
        return $"{distPart},{cascPart}";
    }

    private static float ResolveTargetScale()
    {
        if (!IsDistanceOverrideActiveNow) return 1.0f;

        GlobalShadowMode mode = ModConfig.V25GlobalShadowMode.Value;
        bool indoor = _isIndoor || _isInBunker;

        return mode switch
        {
            GlobalShadowMode.Adaptive => _isInBunker
                ? 0.30f
                : (indoor ? 0.45f : (_isStreetsScene ? 0.65f : 0.75f)),
            GlobalShadowMode.Scale75 => indoor ? 0.55f : 0.75f,
            GlobalShadowMode.Scale50 => indoor ? 0.35f : 0.50f,
            GlobalShadowMode.Scale35 => indoor ? 0.25f : 0.35f,
            GlobalShadowMode.Custom => indoor
                ? Mathf.Clamp(ModConfig.V25ShadowIndoorScale.Value, 0.10f, 1.0f)
                : Mathf.Clamp(ModConfig.V25ShadowOutdoorScale.Value, 0.15f, 1.0f),
            _ => 1.0f
        };
    }

    private static float ResolveMinDistanceFloor(float vanillaDistance)
    {
        // Never clamp floor above the game's own vanilla shadowDistance (e.g. Low/Med Graphics.ini = 40m)
        float rawFloor = _isInBunker ? 8f : (_isIndoor ? 10f : 12f);
        return Mathf.Min(rawFloor, vanillaDistance * 0.35f);
    }

    private static void PollEnvironmentNow()
    {
        try
        {
            var envMgr = EnvironmentManager.Instance;
            if (envMgr != null)
            {
                _isIndoor = envMgr.Environment == EnvironmentType.Indoor;
                _isInBunker = envMgr.InBunker;
                _isThermalActive = envMgr.IsMainThermalVisionOn;
                return;
            }
        }
        catch { }

        try
        {
            var mp = RaidContext.MainPlayer;
            if (mp != null)
            {
                _isIndoor = mp.Environment == EnvironmentType.Indoor;
            }
        }
        catch { }
    }

    private static void CaptureVanillaCascadesIfNeeded(bool forceRecapture)
    {
        if (_cascadesOverridden && !forceRecapture) return;
        try
        {
            if (!_cascadesOverridden)
            {
                _vanillaShadowCascades = QualitySettings.shadowCascades;
                _hasCapturedVanillaCascades = true;
            }
        }
        catch { }
    }

    private static void ApplyCascadePolicy(string reason)
    {
        if (!IsCascadeOverrideActiveNow)
        {
            RestoreCascades(reason);
            return;
        }

        CaptureVanillaCascadesIfNeeded(forceRecapture: false);

        int desired = ModConfig.V25ShadowCascadeMode.Value switch
        {
            ShadowCascadeMode.TwoCascades => 2,
            ShadowCascadeMode.NoCascades => 1,
            _ => _vanillaShadowCascades
        };

        // Never INCREASE cascades beyond the player's vanilla EFT Graphics setting!
        int target = Math.Min(desired, Math.Max(1, _vanillaShadowCascades));

        try
        {
            if (QualitySettings.shadowCascades != target)
            {
                QualitySettings.shadowCascades = target;
            }
            _cascadesOverridden = target != _vanillaShadowCascades;
            _lastAppliedCascades = target;

            Plugin.LogSource.LogInfo(
                $"[V2.5 E0-3 Shadow] Cascade policy ({reason}) | Mode={ModConfig.V25ShadowCascadeMode.Value} | " +
                $"ShadowCascades: {_vanillaShadowCascades} -> {target} | ShadowDistMode={ModConfig.V25GlobalShadowMode.Value} (Vanilla={LastVanillaShadowDistance:F1}m)");
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[V2.5 E0-3 Shadow] ApplyCascadePolicy({reason}) failed: {ex.Message}");
        }
    }

    private static void RestoreCascades(string reason)
    {
        if (!_cascadesOverridden || !_hasCapturedVanillaCascades)
        {
            _cascadesOverridden = false;
            _lastAppliedCascades = -1;
            return;
        }

        try
        {
            if (QualitySettings.shadowCascades != _vanillaShadowCascades)
            {
                QualitySettings.shadowCascades = _vanillaShadowCascades;
            }
            Plugin.LogSource.LogInfo($"[V2.5 E0-3 Shadow] Restored ShadowCascades -> {_vanillaShadowCascades} ({reason}).");
        }
        catch { }
        finally
        {
            _cascadesOverridden = false;
            _lastAppliedCascades = -1;
        }
    }

    private static float SafeGetShadowDistance()
    {
        try
        {
            return QualitySettings.shadowDistance;
        }
        catch
        {
            return 0f;
        }
    }
}
