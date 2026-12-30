using System;
using System.Runtime.InteropServices;
using EFT.CameraControl;
using SPTMultiCoreAI.Core;
using SPTMultiCoreAI.Native;
using SPTMultiCoreAI.Rendering;
using UnityEngine;

namespace SPTMultiCoreAI.BodyLod;

/// <summary>
/// V2.5 Unified Camera PreCull/PostRender Shadow Coordinator (PiP OpticCamera + E0-3 Global Adaptive Shadow):
/// - Tracks the live OpticCamera managed pointer (for shadow coordination) AND its exact native `UnityEngine::Camera*`
///   (`m_CachedPtr` at `+0x10`) for Rust's `UP!0x144CAA0` (`Camera::Cull`) TLS RAII guard (bit 36), notifying Rust
///   ONLY on state/pointer transitions (0 P/Invoke calls/frame steady-state).
/// - Acts as the SINGLE owner of `QualitySettings.shadowDistance` override/restore across both MainCamera (`E0-3`
///   via `GlobalShadowOptimizer`) and PiP `OpticCamera` (`V25OpticShadowMode`) so the two levers NEVER fight or
///   corrupt each other's saved vanilla shadow distance, and EFT's `EnvironmentManager.Update()` always sees the
///   exact true vanilla distance on the next frame.
/// - Adjusts `QualitySettings.shadowDistance` ONLY inside `onPreCull`/`onPostRender` (never toggles
///   `QualitySettings.shadows` or `shadowCascades` per-camera) so Unity triggers ZERO shadowmap RenderTexture
///   reallocations and ZERO shader variant recompilations!
/// </summary>
internal static class OpticCameraOptimizer
{
    private static bool _callbacksAttached;
    private static bool _lastSentOpticActive;
    private static IntPtr _lastSentOpticNativePtr;
    private static IntPtr _lastSentMainNativePtr;
    private static IntPtr _opticCamPtr;
    private static Camera.CameraCallback _preCullCallback;
    private static Camera.CameraCallback _postRenderCallback;

    private static bool _shadowOverrideActive;
    private static float _savedShadowDistance;
    internal static bool IsShadowOverrideActive => _shadowOverrideActive;
    internal static long ShadowReliefPasses { get; private set; }

    internal static void Initialize()
    {
        if (_callbacksAttached) return;
        try
        {
            _preCullCallback = new Action<Camera>(OnCameraPreCull);
            _postRenderCallback = new Action<Camera>(OnCameraPostRender);
            Camera.onPreCull += _preCullCallback;
            Camera.onPostRender += _postRenderCallback;
            _callbacksAttached = true;
        }
        catch (Exception ex)
        {
            Plugin.LogSource.LogWarning($"[V2.5 OpticOpt] Failed to attach Camera callbacks: {ex.Message}");
        }
    }

    internal static void Shutdown()
    {
        EnsureShadowRestored();
        SyncOpticCameraPtr(IntPtr.Zero);
        SyncMainCameraPtr(IntPtr.Zero);
        if (_lastSentOpticActive)
        {
            _lastSentOpticActive = false;
            NativeBridge.SetOpticActive(false);
        }
        _opticCamPtr = IntPtr.Zero;

        if (_callbacksAttached)
        {
            try
            {
                if (_preCullCallback != null) Camera.onPreCull -= _preCullCallback;
                if (_postRenderCallback != null) Camera.onPostRender -= _postRenderCallback;
            }
            catch { }
            _callbacksAttached = false;
        }
    }

    internal static void OnRaidReset()
    {
        EnsureShadowRestored();
        SyncOpticCameraPtr(IntPtr.Zero);
        SyncMainCameraPtr(IntPtr.Zero);
        _opticCamPtr = IntPtr.Zero;
        ShadowReliefPasses = 0;
        if (_lastSentOpticActive)
        {
            _lastSentOpticActive = false;
            NativeBridge.SetOpticActive(false);
        }
    }

    internal static void InvalidateCachedCameraPtrs()
    {
        _lastSentOpticNativePtr = IntPtr.Zero;
        _lastSentMainNativePtr = IntPtr.Zero;
        _lastSentOpticActive = false;
    }

    /// <summary>
    /// Called once per frame in RuntimeBehaviour.Update after DualFrustumExtractor updates.
    /// Zero allocations; only invokes Rust P/Invoke when optic active state or native Camera* actually changes.
    /// </summary>
    internal static void SyncFrameState(bool opticActiveNow)
    {
        IntPtr nativeMainPtr = IntPtr.Zero;
        try
        {
            var mainCam = CameraManager.Instance?.Camera;
            if (mainCam != null && mainCam.Pointer != IntPtr.Zero && mainCam.enabled)
            {
                IntPtr cachedMain = Marshal.ReadIntPtr(mainCam.Pointer, 0x10);
                if (cachedMain.ToInt64() >= 0x10000)
                {
                    nativeMainPtr = cachedMain;
                }
            }
        }
        catch
        {
            nativeMainPtr = IntPtr.Zero;
        }
        SyncMainCameraPtr(nativeMainPtr);

        IntPtr nativeOpticPtr = IntPtr.Zero;
        if (opticActiveNow)
        {
            try
            {
                var opticCam = CameraManager.Instance?.OpticCameraManager?.Camera;
                if (opticCam != null && opticCam.Pointer != IntPtr.Zero)
                {
                    _opticCamPtr = opticCam.Pointer;
                    IntPtr cached = Marshal.ReadIntPtr(opticCam.Pointer, 0x10);
                    if (cached.ToInt64() >= 0x10000)
                    {
                        nativeOpticPtr = cached;
                    }
                }
                else
                {
                    _opticCamPtr = IntPtr.Zero;
                }
            }
            catch
            {
                _opticCamPtr = IntPtr.Zero;
                nativeOpticPtr = IntPtr.Zero;
            }
        }
        else
        {
            _opticCamPtr = IntPtr.Zero;
        }

        // Sync native Camera* BEFORE enabling OPTIC_ACTIVE_NOW so bit 36 always sees the exact pointer.
        SyncOpticCameraPtr(nativeOpticPtr);
        if (opticActiveNow != _lastSentOpticActive)
        {
            _lastSentOpticActive = opticActiveNow;
            NativeBridge.SetOpticActive(opticActiveNow);
        }

        // Always restore before Update/LateUpdate finish so EnvironmentManager sees true vanilla distance
        EnsureShadowRestored();
    }

    private static void SyncOpticCameraPtr(IntPtr nativePtr)
    {
        if (nativePtr != _lastSentOpticNativePtr)
        {
            _lastSentOpticNativePtr = nativePtr;
            NativeBridge.SetOpticCameraPtr(nativePtr);
        }
    }

    private static void SyncMainCameraPtr(IntPtr nativePtr)
    {
        if (nativePtr != _lastSentMainNativePtr)
        {
            _lastSentMainNativePtr = nativePtr;
            NativeBridge.SetMainCameraPtr(nativePtr);
        }
    }

    internal static void EnsureShadowRestored()
    {
        if (!_shadowOverrideActive) return;
        _shadowOverrideActive = false;
        try
        {
            QualitySettings.shadowDistance = _savedShadowDistance;
        }
        catch { }
    }

    private static void OnCameraPreCull(Camera cam)
    {
        if (cam == null || !RaidContext.IsInRaid || !ModConfig.IsV2Active)
        {
            EnsureShadowRestored();
            return;
        }

        bool isOptic = _opticCamPtr != IntPtr.Zero && cam.Pointer == _opticCamPtr;
        OpticShadowMode opticMode = ModConfig.V25OpticShadowMode.Value;
        bool wantGlobal = GlobalShadowOptimizer.IsDistanceOverrideActiveNow;
        bool wantOptic = isOptic && opticMode != OpticShadowMode.Vanilla;

        if (!wantGlobal && !wantOptic)
        {
            EnsureShadowRestored();
            return;
        }

        try
        {
            // Preserve true vanilla shadowDistance even across nested Camera.Render() calls
            float vanillaDist = _shadowOverrideActive ? _savedShadowDistance : QualitySettings.shadowDistance;

            if (GlobalShadowOptimizer.IsThermalActiveNow)
            {
                EnsureShadowRestored();
                return;
            }

            float targetDist = vanillaDist;
            bool shouldOverride = false;

            if (isOptic)
            {
                // Start from Global E0-3 distance if active so OpticCamera never exceeds MainCamera shadow range
                float baseDist = GlobalShadowOptimizer.ComputeEffectiveMainDistancePure(vanillaDist);

                if (opticMode != OpticShadowMode.Vanilla)
                {
                    targetDist = opticMode switch
                    {
                        OpticShadowMode.Off => 0f,
                        OpticShadowMode.Quarter => baseDist * 0.25f,
                        OpticShadowMode.Half => baseDist * 0.50f,
                        _ => baseDist
                    };
                    shouldOverride = true;
                    ShadowReliefPasses++;
                }
                else if (baseDist < vanillaDist - 0.01f)
                {
                    targetDist = baseDist;
                    shouldOverride = true;
                }
            }
            else if (wantGlobal && GlobalShadowOptimizer.TryComputeMainCameraShadowDistance(vanillaDist, out float mainTarget))
            {
                targetDist = mainTarget;
                shouldOverride = true;
            }

            if (shouldOverride)
            {
                if (!_shadowOverrideActive)
                {
                    _savedShadowDistance = vanillaDist;
                    _shadowOverrideActive = true;
                }
                QualitySettings.shadowDistance = targetDist;
            }
            else
            {
                EnsureShadowRestored();
            }
        }
        catch
        {
            EnsureShadowRestored();
        }
    }

    private static void OnCameraPostRender(Camera cam)
    {
        if (!_shadowOverrideActive) return;
        EnsureShadowRestored();
    }
}
