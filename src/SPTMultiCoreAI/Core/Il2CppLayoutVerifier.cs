using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Unity.AI.Navigation.LowLevel;
using UnityEngine;

namespace SPTMultiCoreAI.Core;

[StructLayout(LayoutKind.Explicit, Size = 8)]
internal struct NativePhysicsScene
{
    [FieldOffset(0)] public int Index;
    [FieldOffset(4)] public int Version;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
internal struct NativeQueryParameters
{
    [FieldOffset(0)] public int LayerMask;
    [FieldOffset(4)] public byte HitMultipleFaces;
    [FieldOffset(8)] public QueryTriggerInteraction HitTriggers;
    [FieldOffset(12)] public byte HitBackfaces;
}

[StructLayout(LayoutKind.Explicit, Size = 52)]
internal struct NativeRaycastCommand
{
    [FieldOffset(0)] public Vector3 From;
    [FieldOffset(12)] public Vector3 Direction;
    [FieldOffset(24)] public NativePhysicsScene PhysicsScene;
    [FieldOffset(32)] public float Distance;
    [FieldOffset(36)] public NativeQueryParameters QueryParameters;
}

[StructLayout(LayoutKind.Explicit, Size = 8)]
internal struct NativeEntityId
{
    [FieldOffset(0)] public ulong RawData;
    public readonly bool IsValid => RawData != 0UL;
}

[StructLayout(LayoutKind.Explicit, Size = 48)]
internal struct NativeRaycastHit
{
    [FieldOffset(0)] public Vector3 Point;
    [FieldOffset(12)] public Vector3 Normal;
    [FieldOffset(24)] public uint FaceId;
    [FieldOffset(28)] public float Distance;
    [FieldOffset(32)] public Vector2 Uv;
    [FieldOffset(40)] public NativeEntityId ColliderEntityId;
}

internal static class Il2CppLayoutVerifier
{
    internal static bool IsRaycastLayoutVerified { get; private set; }
    internal static bool IsNavNodeLayoutVerified { get; private set; }
    internal static string SummaryReport { get; private set; } = "Not verified";

    internal static void VerifyAll()
    {
        var sb = new StringBuilder(512);
        bool rayOk = true;

        int managedCmdSize = Unsafe.SizeOf<RaycastCommand>();
        int mirrorCmdSize = Unsafe.SizeOf<NativeRaycastCommand>();
        int managedHitSize = Unsafe.SizeOf<RaycastHit>();
        int mirrorHitSize = Unsafe.SizeOf<NativeRaycastHit>();
        int managedQpSize = Unsafe.SizeOf<QueryParameters>();
        int mirrorQpSize = Unsafe.SizeOf<NativeQueryParameters>();
        int managedSceneSize = Unsafe.SizeOf<PhysicsScene>();
        int managedEntitySize = Unsafe.SizeOf<EntityId>();
        int managedNavNodeSize = Unsafe.SizeOf<NavNode>();
        int pendingRaySize = Unsafe.SizeOf<Native.NativePendingRay>();
        int batchResSize = Unsafe.SizeOf<Native.NativeBatchRayResult>();

        sb.AppendLine($"Sizes: RaycastCommand={managedCmdSize}/{mirrorCmdSize}B, RaycastHit={managedHitSize}/{mirrorHitSize}B, QueryParameters={managedQpSize}/{mirrorQpSize}B, PhysicsScene={managedSceneSize}B, EntityId={managedEntitySize}B, NavNode={managedNavNodeSize}B, PendingRay={pendingRaySize}B, BatchRayResult={batchResSize}B");

        if (managedCmdSize != 52 || mirrorCmdSize != 52) rayOk = false;
        if (managedHitSize != 48 || mirrorHitSize != 48) rayOk = false;
        if (managedQpSize != 16 || mirrorQpSize != 16) rayOk = false;
        if (managedSceneSize != 8 || managedEntitySize != 8) rayOk = false;
        if (pendingRaySize != 32 || batchResSize != 88) rayOk = false;

        rayOk &= CheckStructFieldOffsets(typeof(RaycastCommand), "NativeFieldOffset__from_k__BackingField", new (string, int)[]
        {
            ("NativeFieldOffset__from_k__BackingField", 0),
            ("NativeFieldOffset__direction_k__BackingField", 12),
            ("NativeFieldOffset__physicsScene_k__BackingField", 24),
            ("NativeFieldOffset__distance_k__BackingField", 32),
            ("NativeFieldOffset_queryParameters", 36),
        }, sb);

        rayOk &= CheckStructFieldOffsets(typeof(RaycastHit), "NativeFieldOffset_m_Point", new (string, int)[]
        {
            ("NativeFieldOffset_m_Point", 0),
            ("NativeFieldOffset_m_Normal", 12),
            ("NativeFieldOffset_m_FaceID", 24),
            ("NativeFieldOffset_m_Distance", 28),
            ("NativeFieldOffset_m_UV", 32),
            ("NativeFieldOffset_m_Collider", 40),
        }, sb);

        rayOk &= CheckStructFieldOffsets(typeof(QueryParameters), "NativeFieldOffset_layerMask", new (string, int)[]
        {
            ("NativeFieldOffset_layerMask", 0),
            ("NativeFieldOffset_hitMultipleFaces", 4),
            ("NativeFieldOffset_hitTriggers", 8),
            ("NativeFieldOffset_hitBackfaces", 12),
        }, sb);

        rayOk &= CheckStructFieldOffsets(typeof(EntityId), "NativeFieldOffset_m_rawData", new (string, int)[]
        {
            ("NativeFieldOffset_m_rawData", 0),
        }, sb);

        IsRaycastLayoutVerified = rayOk;
        IsNavNodeLayoutVerified = managedNavNodeSize == 8;
        SummaryReport = sb.ToString().TrimEnd();

        if (IsRaycastLayoutVerified && IsNavNodeLayoutVerified)
        {
            Plugin.LogSource.LogInfo($"[LayoutVerifier] PASS | {SummaryReport.Replace('\n', ' ').Replace("\r", "")}");
        }
        else
        {
            Plugin.LogSource.LogError($"[LayoutVerifier] MISMATCH! RaycastOk={IsRaycastLayoutVerified}, NavNodeOk={IsNavNodeLayoutVerified}\n{SummaryReport}");
        }
    }

    private static bool CheckStructFieldOffsets(Type type, string baseFieldName, (string FieldName, int ExpectedRelative)[] checks, StringBuilder sb)
    {
        try
        {
            // Trigger static constructor so Il2CppInterop populates NativeFieldOffset_* via il2cpp_field_get_offset
            RuntimeHelpers.RunClassConstructor(type.TypeHandle);

            var baseField = type.GetField(baseFieldName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (baseField == null)
            {
                sb.AppendLine($"  [WARN] {type.Name}.{baseFieldName} not found");
                return false;
            }

            // In 64-bit IL2CPP, il2cpp_field_get_offset on ValueTypes includes the 16-byte Il2CppObject boxed header (or 0 if unboxed)
            int baseOffset = (int)baseField.GetValue(null);
            if (baseOffset != 0 && baseOffset != 16)
            {
                sb.AppendLine($"  [FAIL] {type.Name} unexpected base offset={baseOffset} (expected 0 or 16)");
                return false;
            }

            bool allOk = true;
            foreach (var (fieldName, expectedRel) in checks)
            {
                var field = type.GetField(fieldName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (field == null)
                {
                    sb.AppendLine($"  [WARN] {type.Name}.{fieldName} not found");
                    allOk = false;
                    continue;
                }

                int actualRaw = (int)field.GetValue(null);
                int actualRel = actualRaw - baseOffset;
                if (actualRel != expectedRel)
                {
                    sb.AppendLine($"  [FAIL] {type.Name}.{fieldName}: expectedRel={expectedRel}, actualRel={actualRel} (raw={actualRaw}, base={baseOffset})");
                    allOk = false;
                }
            }

            return allOk;
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  [ERR] {type.Name}: {ex.Message}");
            return false;
        }
    }
}
