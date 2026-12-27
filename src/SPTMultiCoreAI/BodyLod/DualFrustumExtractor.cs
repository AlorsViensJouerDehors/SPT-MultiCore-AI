using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using EFT.CameraControl;
using UnityEngine;

namespace SPTMultiCoreAI.BodyLod;

[StructLayout(LayoutKind.Sequential)]
internal struct Plane4
{
    public float A;
    public float B;
    public float C;
    public float D;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Plane4 Normalize(float a, float b, float c, float d)
    {
        float lenSq = a * a + b * b + c * c;
        if (lenSq > 1e-12f)
        {
            float inv = 1f / MathF.Sqrt(lenSq);
            return new Plane4 { A = a * inv, B = b * inv, C = c * inv, D = d * inv };
        }
        return new Plane4 { A = 0f, B = 1f, C = 0f, D = 0f };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly float SignedDistance(float x, float y, float z)
    {
        return A * x + B * y + C * z + D;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct Frustum6
{
    public Plane4 Left;
    public Plane4 Right;
    public Plane4 Bottom;
    public Plane4 Top;
    public Plane4 Near;
    public Plane4 Far;
    public byte Valid;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IntersectsSphere(float x, float y, float z, float radius)
    {
        if (Valid == 0) return true; // Fail-open: never falsely cull if camera unavailable
        float negR = -radius;
        if (Left.SignedDistance(x, y, z) < negR) return false;
        if (Right.SignedDistance(x, y, z) < negR) return false;
        if (Bottom.SignedDistance(x, y, z) < negR) return false;
        if (Top.SignedDistance(x, y, z) < negR) return false;
        if (Near.SignedDistance(x, y, z) < negR) return false;
        if (Far.SignedDistance(x, y, z) < negR) return false;
        return true;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct CameraSnapshot
{
    public float MainPosX;
    public float MainPosY;
    public float MainPosZ;
    public Frustum6 MainFrustum;
    public Frustum6 OpticFrustum;
    public byte MainValid;
    public byte OpticActive;
    public byte OpticJustEnabled;
    public int FrameNumber;
    public float RealtimeNow;
}

/// <summary>
/// Extracts MainCamera and PiP OpticCamera frustum planes into pure unmanaged blittable structs
/// via Gribb-Hartmann matrix extraction (zero heap allocation, zero IL2CPP Plane[] marshaling).
/// Must run on Unity main thread.
/// </summary>
internal static class DualFrustumExtractor
{
    private static bool _wasOpticActive;

    internal static void Reset()
    {
        _wasOpticActive = false;
    }

    /// <summary>
    /// Lightweight main-thread snapshot of player position, camera yaw (deg), and PiP optic active state.
    /// Safe to call even when M1b BodyLod is disabled (e.g., Stage=Off A/B baselines).
    /// </summary>
    internal static bool TrySamplePlayerPoseAndOptic(
        EFT.Player mainPlayer,
        out Vector3 pos,
        out float yawDeg,
        out bool opticActive)
    {
        pos = default;
        yawDeg = 0f;
        opticActive = false;
        try
        {
            if (mainPlayer != null)
            {
                pos = mainPlayer.Position;
                var tr = mainPlayer.Transform;
                if (tr != null) yawDeg = tr.eulerAngles.y;
            }

            var camMgr = CameraManager.Instance;
            if (camMgr != null)
            {
                var mainCam = camMgr.Camera;
                if (mainCam != null && mainCam.enabled)
                {
                    var ctr = mainCam.transform;
                    if (ctr != null)
                    {
                        yawDeg = ctr.eulerAngles.y;
                        if (mainPlayer == null) pos = ctr.position;
                    }
                }

                var opticMgr = camMgr.OpticCameraManager;
                if (opticMgr != null && opticMgr.CurrentOpticSight != null)
                {
                    var opticCam = opticMgr.Camera;
                    if (opticCam != null && opticCam.enabled)
                    {
                        opticActive = true;
                    }
                }
            }

            return mainPlayer != null || camMgr != null;
        }
        catch
        {
            return false;
        }
    }

    internal static CameraSnapshot Capture(Vector3 fallbackMainPlayerPos, int frameNumber, float realtimeNow)
    {
        var snap = new CameraSnapshot
        {
            MainPosX = fallbackMainPlayerPos.x,
            MainPosY = fallbackMainPlayerPos.y,
            MainPosZ = fallbackMainPlayerPos.z,
            FrameNumber = frameNumber,
            RealtimeNow = realtimeNow
        };

        try
        {
            var camMgr = CameraManager.Instance;
            if (camMgr == null)
            {
                _wasOpticActive = false;
                return snap;
            }

            var mainCam = camMgr.Camera;
            if (mainCam != null && mainCam.enabled)
            {
                var pos = mainCam.transform.position;
                snap.MainPosX = pos.x;
                snap.MainPosY = pos.y;
                snap.MainPosZ = pos.z;
                snap.MainFrustum = ExtractFromCamera(mainCam);
                snap.MainValid = snap.MainFrustum.Valid;
            }

            bool opticNow = false;
            var opticMgr = camMgr.OpticCameraManager;
            if (opticMgr != null && opticMgr.CurrentOpticSight != null)
            {
                var opticCam = opticMgr.Camera;
                if (opticCam != null && opticCam.enabled)
                {
                    snap.OpticFrustum = ExtractFromCamera(opticCam);
                    if (snap.OpticFrustum.Valid != 0)
                    {
                        opticNow = true;
                        snap.OpticActive = 1;
                    }
                }
            }

            if (opticNow && !_wasOpticActive)
            {
                snap.OpticJustEnabled = 1;
            }
            _wasOpticActive = opticNow;
        }
        catch
        {
            // Fail-open: MainFrustum.Valid remains 0 so all AI stay visible if CameraManager throws during transition
            _wasOpticActive = false;
        }

        return snap;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Frustum6 ExtractFromCamera(Camera cam)
    {
        // Unity Camera.projectionMatrix is always OpenGL clip-space [-w, +w] across all backends
        Matrix4x4 vp = cam.projectionMatrix * cam.worldToCameraMatrix;

        return new Frustum6
        {
            Left   = Plane4.Normalize(vp.m30 + vp.m00, vp.m31 + vp.m01, vp.m32 + vp.m02, vp.m33 + vp.m03),
            Right  = Plane4.Normalize(vp.m30 - vp.m00, vp.m31 - vp.m01, vp.m32 - vp.m02, vp.m33 - vp.m03),
            Bottom = Plane4.Normalize(vp.m30 + vp.m10, vp.m31 + vp.m11, vp.m32 + vp.m12, vp.m33 + vp.m13),
            Top    = Plane4.Normalize(vp.m30 - vp.m10, vp.m31 - vp.m11, vp.m32 - vp.m12, vp.m33 - vp.m13),
            Near   = Plane4.Normalize(vp.m30 + vp.m20, vp.m31 + vp.m21, vp.m32 + vp.m22, vp.m33 + vp.m23),
            Far    = Plane4.Normalize(vp.m30 - vp.m20, vp.m31 - vp.m21, vp.m32 - vp.m22, vp.m33 - vp.m23),
            Valid  = 1
        };
    }
}
