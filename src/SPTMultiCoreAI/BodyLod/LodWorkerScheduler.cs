using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace SPTMultiCoreAI.BodyLod;

internal enum BodyLodTier : byte
{
    T0_Full = 0,
    T1_MidOrOptic = 1,
    T2_FarVisible = 2,
    T3_OffscreenOrOccluded = 3
}

[StructLayout(LayoutKind.Sequential)]
internal struct AiLodEvalInput
{
    public long PtrKey;
    public int StableSlot;
    public float PosX;
    public float PosY;
    public float PosZ;
    public byte IsCombat;
    public byte IsStationary;
    public byte IsDead;
    public byte NativeCullingHidden;
    public byte RayOccluded;
    public byte PrevTier;
    public float LastPromoteTime;
    public float ForceWakeUntil;
}

[StructLayout(LayoutKind.Sequential)]
internal struct AiLodEvalOutput
{
    public long PtrKey;
    public float Distance;
    public byte InMainFrustum;
    public byte InOpticFrustum;
    public byte TargetTier;
    public byte IsOffscreenBothFrustums;
    public byte PromotedThisFrame;
    public byte RunAnimTick;
    public byte RunArmsAnimTick;
    public byte RunVisualPass;
}

[StructLayout(LayoutKind.Sequential)]
internal struct LodEvalParams
{
    public float T0MaxDist;
    public float T1MaxDist;
    public float T3MinOffscreenDist;
    public float T3MinOccludedDist;
    public float CombatT0MaxDist;
    public float Hysteresis;
    public float DowngradeCooldownSec;
    public int T2AnimStride;
    public int T3AnimStride;
    public int ArmsAnimStride;
    public int T3VisualPassStride;
    public float MainSphereRadius;
    public float OpticSphereRadius;
    public byte SmartCombatCull;
}

/// <summary>
/// Pure-blittable .NET 10 LOD evaluator (runs inline for <= 48 AI to avoid ThreadPool kernel wake tax,
/// or on ThreadPool for huge raids > 48 AI). Zero Unity/IL2CPP access off main thread, zero heap allocations.
/// </summary>
internal static class LodWorkerScheduler
{
    internal const int MaxAiCapacity = 128;

    private static readonly AiLodEvalInput[] _inputs = new AiLodEvalInput[MaxAiCapacity];
    private static readonly AiLodEvalOutput[] _outputs = new AiLodEvalOutput[MaxAiCapacity];
    private static readonly ManualResetEventSlim _doneEvent = new(true);
    private static readonly WaitCallback _workerCallback = EvaluateWorker;

    private static CameraSnapshot _activeCam;
    private static LodEvalParams _activeParams;
    private static int _activeCount;
    private static bool _inFlight;

    internal static AiLodEvalInput[] InputBuffer => _inputs;
    internal static AiLodEvalOutput[] OutputBuffer => _outputs;
    internal static int LastEvaluatedCount { get; private set; }
    internal static int LastWorkerThreadId { get; private set; }

    internal static void BeginEvaluation(int count, in CameraSnapshot cam, in LodEvalParams parms, bool runOnThreadPool)
    {
        if (count <= 0)
        {
            _activeCount = 0;
            LastEvaluatedCount = 0;
            _inFlight = false;
            return;
        }

        if (count > MaxAiCapacity) count = MaxAiCapacity;
        _activeCount = count;
        _activeCam = cam;
        _activeParams = parms;

        if (runOnThreadPool && count > 48)
        {
            _doneEvent.Reset();
            _inFlight = true;
            ThreadPool.UnsafeQueueUserWorkItem(_workerCallback, null);
        }
        else
        {
            _inFlight = false;
            EvaluateRange(0, count);
            LastEvaluatedCount = count;
            LastWorkerThreadId = Environment.CurrentManagedThreadId;
        }
    }

    internal static int CompleteEvaluation()
    {
        if (_inFlight)
        {
            _doneEvent.Wait();
            _inFlight = false;
            LastEvaluatedCount = _activeCount;
        }
        return LastEvaluatedCount;
    }

    private static void EvaluateWorker(object state)
    {
        try
        {
            LastWorkerThreadId = Environment.CurrentManagedThreadId;
            EvaluateRange(0, _activeCount);
        }
        finally
        {
            _doneEvent.Set();
        }
    }

    private static void EvaluateRange(int start, int count)
    {
        CameraSnapshot cam = _activeCam;
        LodEvalParams p = _activeParams;
        int end = start + count;
        int t2Stride = p.T2AnimStride < 1 ? 1 : p.T2AnimStride;
        int animStride = p.T3AnimStride < 2 ? 2 : p.T3AnimStride;
        int armsStride = p.ArmsAnimStride < 2 ? 2 : p.ArmsAnimStride;
        int visStride = p.T3VisualPassStride < 2 ? 2 : p.T3VisualPassStride;

        for (int i = start; i < end; i++)
        {
            ref readonly AiLodEvalInput inp = ref _inputs[i];
            ref AiLodEvalOutput outp = ref _outputs[i];

            outp.PtrKey = inp.PtrKey;

            // Bounding sphere centered at torso (+1.0m above feet)
            float cx = inp.PosX;
            float cy = inp.PosY + 1.0f;
            float cz = inp.PosZ;

            float dx = cx - cam.MainPosX;
            float dy = cy - cam.MainPosY;
            float dz = cz - cam.MainPosZ;
            float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            outp.Distance = dist;

            bool inMain = cam.MainFrustum.IntersectsSphere(cx, cy, cz, p.MainSphereRadius);
            bool inOptic = cam.OpticActive != 0 && cam.OpticFrustum.IntersectsSphere(cx, cy, cz, p.OpticSphereRadius);
            outp.InMainFrustum = inMain ? (byte)1 : (byte)0;
            outp.InOpticFrustum = inOptic ? (byte)1 : (byte)0;
            outp.IsOffscreenBothFrustums = (!inMain && !inOptic) ? (byte)1 : (byte)0;

            byte rawTier = ComputeRawTier(in inp, dist, inMain, inOptic, cam.RealtimeNow, in p);

            byte prev = inp.PrevTier;
            byte finalTier = rawTier;
            if (rawTier > prev)
            {
                bool inCooldown = (cam.RealtimeNow - inp.LastPromoteTime) < p.DowngradeCooldownSec;
                if (inCooldown || ShouldHoldPreviousTierByHysteresis(prev, rawTier, dist, inMain, inOptic, inp.RayOccluded != 0, in p))
                {
                    finalTier = prev;
                }
            }

            outp.TargetTier = finalTier;
            outp.PromotedThisFrame = finalTier < prev ? (byte)1 : (byte)0;

            if (finalTier == (byte)BodyLodTier.T3_OffscreenOrOccluded)
            {
                int phase = cam.FrameNumber + inp.StableSlot;
                outp.RunAnimTick = (phase % animStride) == 0 ? (byte)1 : (byte)0;
                outp.RunArmsAnimTick = (phase % armsStride) == 0 ? (byte)1 : (byte)0;
                outp.RunVisualPass = (phase % visStride) == 0 ? (byte)1 : (byte)0;
            }
            else if (finalTier == (byte)BodyLodTier.T2_FarVisible)
            {
                int phase = cam.FrameNumber + inp.StableSlot;
                byte runT2 = t2Stride > 1 ? ((phase % t2Stride) == 0 ? (byte)1 : (byte)0) : (byte)1;
                outp.RunAnimTick = runT2;
                outp.RunArmsAnimTick = (phase % armsStride) == 0 ? (byte)1 : (byte)0;
                outp.RunVisualPass = runT2;
            }
            else if (finalTier == (byte)BodyLodTier.T1_MidOrOptic)
            {
                int phase = cam.FrameNumber + inp.StableSlot;
                outp.RunAnimTick = 1;
                outp.RunArmsAnimTick = (phase & 1) == 0 ? (byte)1 : (byte)0;
                outp.RunVisualPass = 1;
            }
            else
            {
                outp.RunAnimTick = 1;
                outp.RunArmsAnimTick = 1;
                outp.RunVisualPass = 1;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ComputeRawTier(
        in AiLodEvalInput inp,
        float dist,
        bool inMain,
        bool inOptic,
        float now,
        in LodEvalParams p)
    {
        bool visibleNotOccluded = inOptic || (inMain && inp.NativeCullingHidden == 0 && inp.RayOccluded == 0);

        if (inp.IsDead != 0 ||
            inp.IsStationary != 0 ||
            inp.ForceWakeUntil > now ||
            dist <= p.T0MaxDist)
        {
            return (byte)BodyLodTier.T0_Full;
        }

        if (inp.IsCombat != 0)
        {
            if (p.SmartCombatCull == 0)
            {
                if (dist <= p.CombatT0MaxDist) return (byte)BodyLodTier.T0_Full;
                return (byte)BodyLodTier.T1_MidOrOptic;
            }

            // v2.5 smart combat LOD: visible/unoccluded combatants stay T0 (<=CombatT0MaxDist) or T1 (>CombatT0MaxDist).
            // Far offscreen or wall-occluded AI fighting other bots out of sight are NOT falsely promoted to T0/T1,
            // preventing outdoor map (Customs) LOD collapse while waking in 0 frames the instant they enter view!
            if (visibleNotOccluded)
            {
                return dist <= p.CombatT0MaxDist
                    ? (byte)BodyLodTier.T0_Full
                    : (byte)BodyLodTier.T1_MidOrOptic;
            }
        }

        if (inOptic)
        {
            return (byte)BodyLodTier.T1_MidOrOptic;
        }

        if (!inMain && dist >= p.T3MinOffscreenDist)
        {
            return (byte)BodyLodTier.T3_OffscreenOrOccluded;
        }

        if (inMain && inp.RayOccluded != 0 && dist > p.T0MaxDist + 4f)
        {
            return (byte)BodyLodTier.T3_OffscreenOrOccluded;
        }

        if (inMain && inp.NativeCullingHidden != 0 && dist >= p.T3MinOccludedDist)
        {
            return (byte)BodyLodTier.T3_OffscreenOrOccluded;
        }

        if (dist <= p.T1MaxDist)
        {
            return (byte)BodyLodTier.T1_MidOrOptic;
        }

        return (byte)BodyLodTier.T2_FarVisible;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldHoldPreviousTierByHysteresis(
        byte prev,
        byte candidate,
        float dist,
        bool inMain,
        bool inOptic,
        bool rayOccluded,
        in LodEvalParams p)
    {
        float h = p.Hysteresis;
        if (h <= 0.1f) return false;

        if (prev == (byte)BodyLodTier.T0_Full && dist < p.T0MaxDist + h)
            return true;

        if (prev == (byte)BodyLodTier.T1_MidOrOptic && candidate == (byte)BodyLodTier.T2_FarVisible && dist < p.T1MaxDist + h)
            return true;

        if (candidate == (byte)BodyLodTier.T3_OffscreenOrOccluded)
        {
            if (!inMain && !inOptic && dist < p.T3MinOffscreenDist + h)
                return true;
            if (inMain && !rayOccluded && dist < p.T3MinOccludedDist + h)
                return true;
            if (inMain && rayOccluded && dist < p.T0MaxDist + 4f + h * 0.5f)
                return true;
        }

        return false;
    }
}
