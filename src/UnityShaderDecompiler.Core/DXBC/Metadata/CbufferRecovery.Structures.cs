using UnityShaderDecompiler.Core.DXBC.Instructions;
using System.Text.Json;

namespace UnityShaderDecompiler.Core.DXBC.Metadata;

// Homogeneous complete structure arrays: full float4 fields (03C.4)
// or float4x4 fields (03C.5), plus the verified Unity matrix + LOD fade
// layout (03I.6). Other mixed fields, holes or nested structures are unsupported.
internal sealed record CbufferStructureArray(string TypeName, int Stride, string[] Fields, bool MatrixFields = false, bool LodFadeTail = false, int[]? PackedWidths = null)
{
    internal int FieldSlots => MatrixFields ? 4 : 1;
    internal string FieldType => MatrixFields ? "float4x4" : "float4";
    internal string FieldTypeAt(int i) => PackedWidths is { } widths ? (widths[i] == 1 ? "float" : $"float{widths[i]}") : LodFadeTail ? (i == 0 ? "float4x4" : "float2") : FieldType;
    internal bool MatrixAt(int i) => LodFadeTail ? i == 0 : MatrixFields;
}

public static partial class CbufferRecovery
{
    private static CbufferVariableMetadata? ParseStaticStructureArray(JsonElement definition, string bufferName, int bytes)
    {
        if (!Identifier(bufferName) || !definition.TryGetProperty("variables", out var top) ||
            top.ValueKind != JsonValueKind.Array || top.GetArrayLength() != 0) return null;
        var structures = Array(definition, "structures").ToArray();
        if (structures.Length != 1) return null;
        var s = structures[0];
        string name = Name(s);
        int offset = Int(s, "offset"), count = Int(s, "arraySize"), stride = Int(s, "stride");
        if (!Identifier(name) || name.StartsWith("cb", StringComparison.Ordinal) ||
            offset != 0 || count < 1 || count > 4096 || stride <= 0 || stride % 16 != 0 ||
            (long)count * stride != bytes) return null;
        var fields = Array(s, "variables").OrderBy(v => Int(v, "offset")).ToArray();
        if (fields.Length == 0) return null;
        // Exact ABI from CTI/LOD Leaves and Bark: one column-major 4x4
        // followed by a float2, with implicit 8-byte cbuffer packing padding.
        bool IsField(JsonElement f, string fieldName, int at, int rows, int columns, bool matrix)
            => Name(f) == fieldName && Int(f, "offset") == at && Int(f, "serializedType") == 0 &&
               Int(f, "rows") == rows && Int(f, "columns") == columns && Int(f, "arraySize") == 0 &&
               f.TryGetProperty("isMatrix", out var m) && m.ValueKind == (matrix ? JsonValueKind.True : JsonValueKind.False) &&
               !Array(f, "structures").Any();
        if (bufferName == "UnityInstancing_PerDraw0" && name == "unity_Builtins0Array" &&
            count == 2 && stride == 80 && fields.Length == 2 && !Array(s, "structures").Any() &&
            IsField(fields[0], "unity_ObjectToWorldArray", 0, 4, 4, true) &&
            IsField(fields[1], "unity_LODFadeArray", 64, 1, 2, false))
            return new CbufferVariableMetadata { Name = name, Offset = offset, ArraySize = count,
                FromBinaryRecord = true, StructureArray = new($"_RecoveryStruct_{bufferName.Length}_{bufferName}_{name}",
                    stride, fields.Select(Name).ToArray(), LodFadeTail: true) };
        // A genuine packed scalar/vector layout (at least two named fields
        // share a register). Prove natural HLSL packing before adding explicit
        // padding members, so each physical word has an exact representation.
        // Unlike the special Unity matrix/LOD ABI this stays bounded by the
        // declared dynamic extent until runtime binding has been validated.
        if (!Array(s, "structures").Any() && TryPackedFloatStructure(fields, stride, out var packedNames, out var packedWidths))
            return new CbufferVariableMetadata { Name = name, Offset = offset, ArraySize = count,
                FromBinaryRecord = true, StructureArray = new($"_RecoveryStruct_{bufferName.Length}_{bufferName}_{name}",
                    stride, packedNames, PackedWidths: packedWidths) };
        bool matrices = fields[0].TryGetProperty("isMatrix", out var firstMatrix) && firstMatrix.ValueKind == JsonValueKind.True;
        int fieldBytes = matrices ? 64 : 16;
        if ((long)fields.Length * fieldBytes != stride) return null;
        for (int i = 0; i < fields.Length; i++)
        {
            var f = fields[i];
            if (!Identifier(Name(f)) || Int(f, "offset") != i * fieldBytes || Int(f, "serializedType") != 0 ||
                Int(f, "rows") != (matrices ? 4 : 1) || Int(f, "columns") != 4 || Int(f, "arraySize") != 0 ||
                !f.TryGetProperty("isMatrix", out var matrix) || matrix.ValueKind != (matrices ? JsonValueKind.True : JsonValueKind.False) ||
                Array(f, "structures").Any()) return null;
        }
        string[] names = fields.Select(Name).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length || Array(s,"structures").Any()) return null;
        // Include the buffer name to avoid reusing one synthetic type across
        // different buffers. The length delimiter makes the pair unambiguous.
        string typeName = $"_RecoveryStruct_{bufferName.Length}_{bufferName}_{name}";
        return new CbufferVariableMetadata { Name = name, Offset = offset, ArraySize = count,
            FromBinaryRecord = true, StructureArray = new(typeName, stride, names, matrices) };
    }

    private static bool TryPackedFloatStructure(JsonElement[] fields, int stride, out string[] names, out int[] widths)
    {
        names = []; widths = [];
        // Bound generated selectors and avoid taking over the existing
        // homogeneous and matrix paths. Only natural 32-bit float packing.
        if (stride <= 0 || stride > 256 || stride % 16 != 0 || fields.Length < 2 || fields.Length > 32)
            return false;
        var originalNames = fields.Select(Name).ToHashSet(StringComparer.Ordinal);
        if (originalNames.Count != fields.Length || originalNames.Any(n => !Identifier(n) || n.StartsWith("_RecoveryPadding_", StringComparison.Ordinal)))
            return false;
        var ns = new List<string>(); var ws = new List<int>();
        int cursor = 0; bool sharesRegister = false;
        void PadTo(int end)
        {
            while (cursor < end)
            {
                int width = Math.Min((end - cursor) / 4, (16 - cursor % 16) / 4);
                ns.Add($"_RecoveryPadding_{cursor}"); ws.Add(width); cursor += width * 4;
            }
        }
        foreach (var f in fields)
        {
            int width = Int(f, "columns"), offset = Int(f, "offset");
            if (width is < 1 or > 4 || Int(f,"serializedType") != 0 || Int(f,"rows") != 1 || Int(f,"arraySize") != 0 ||
                !f.TryGetProperty("isMatrix", out var matrix) || matrix.ValueKind != JsonValueKind.False || Array(f,"structures").Any())
                return false;
            int natural = cursor % 16 + width * 4 > 16 ? (cursor + 15) & ~15 : cursor;
            if (offset != natural || offset + width * 4 > stride) return false;
            if (offset % 16 != 0) sharesRegister = true;
            PadTo(offset); ns.Add(Name(f)); ws.Add(width); cursor += width * 4;
        }
        if (!sharesRegister || ((cursor + 15) & ~15) != stride) return false;
        PadTo(stride); names = ns.ToArray(); widths = ws.ToArray(); return true;
    }

    // Called only on a fresh exact case. Do not mutate cached layouts shared
    // by the old merged-variant emitter. Refuse conflicting stage definitions
    // and collisions with any other recovered member or synthetic type name.
    internal static void EnableStaticStructureArrays(Dictionary<(string Stage, int Index), List<CbufferMetadata>> layouts,
        Func<(string Stage, int Index), CbufferMetadata, bool>? matrixExtentVerified = null,
        Func<(string Stage, int Index), CbufferMetadata, int>? declaredDynamicSlots = null,
        Func<(string Stage, int Index), bool>? instancingProgram = null)
    {
        var all = layouts.Values.SelectMany(x => x).ToArray();
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        int VerifiedSlots((string Stage, int Index) key, CbufferMetadata cb)
        {
            int slots = declaredDynamicSlots?.Invoke(key, cb) ?? 0;
            return slots > 0 && (long)slots * 16 <= cb.LayoutBytes ? slots : 0;
        }
        foreach (var group in all.GroupBy(b => b.Name))
        {
            var first = group.First().StaticStructureArray;
            if (first is null || first.StructureArray is not { } schema) continue;
            bool Matches(CbufferMetadata b) => b.Variables.Count == 0 && b.LayoutBytes == first.SizeBytes &&
                b.StaticStructureArray is { StructureArray: { } s } v && v.Name == first.Name &&
                v.Offset == first.Offset && v.ArraySize == first.ArraySize && s.TypeName == schema.TypeName &&
                s.Stride == schema.Stride && s.MatrixFields == schema.MatrixFields && s.LodFadeTail == schema.LodFadeTail &&
                (s.PackedWidths ?? System.Array.Empty<int>()).SequenceEqual(schema.PackedWidths ?? System.Array.Empty<int>()) && s.Fields.SequenceEqual(schema.Fields, StringComparer.Ordinal);
            if (!group.All(Matches)) continue;
            // Do not enable the mixed ABI in a non-instancing program or
            // without a verified dynamic declaration in every participating stage.
            if (schema.LodFadeTail && layouts.Any(kv => kv.Value.Any(b => b.Name == group.Key &&
                (VerifiedSlots(kv.Key, b) == 0 || !(instancingProgram?.Invoke(kv.Key) ?? false))))) continue;
            // 03F.3: allow a verified shorter declaration without shortening
            // the actual serialized structure ABI. Require evidence in each
            // stage, and carry the stage-specific extent to the renderer.
            if (schema.MatrixFields && layouts.Any(kv => kv.Value.Any(b => b.Name == group.Key &&
                VerifiedSlots(kv.Key, b) == 0 && !(matrixExtentVerified?.Invoke(kv.Key, b) ?? false)))) continue;
            if (all.Any(b => b.Name == first.Name || b.Name == schema.TypeName ||
                b.Variables.Any(v => v.Name == first.Name || v.Name == schema.TypeName) ||
                (b.Name != group.Key && b.StaticStructureArray is { } other &&
                    (other.Name == first.Name || other.Name == schema.TypeName || other.TypeName == first.Name || other.TypeName == schema.TypeName)))) continue;
            enabled.Add(group.Key);
        }
        if (enabled.Count == 0) return;
        foreach (var key in layouts.Keys.ToArray())
            layouts[key] = layouts[key].Select(b => enabled.Contains(b.Name)
                ? new CbufferMetadata { Name = b.Name, Slot = b.Slot, Stage = b.Stage, LayoutBytes = b.LayoutBytes,
                    Variables = [b.StaticStructureArray!], VerifiedDynamicStructureSlots = VerifiedSlots(key, b),
                    FlexibleInstanceStructure = VerifiedSlots(key, b) > 0 &&
                        (instancingProgram?.Invoke(key) ?? false) && IsKnownFlexibleInstanceLayout(b, VerifiedSlots(key, b)) }
                : b).ToList();
    }
    // Unity flexible buffers use a two-element serialized layout. Do not
    // infer this policy from a short extent, array count or name prefix alone.
    // 03I.9 adds only the experimentally verified CTI wind ABI; all other
    // custom buffers (including PlanarClipProps) retain the bounded policy.
    private static bool IsKnownFlexibleInstanceLayout(CbufferMetadata cb, int declaredSlots)
    {
        if (cb.StaticStructureArray is not { StructureArray: { } schema } member ||
            schema.PackedWidths is not null || !member.FromBinaryRecord || member.Offset != 0 || member.ArraySize != 2 ||
            (long)member.ArraySize * schema.Stride != cb.LayoutBytes) return false;
        // CTI/LOD Leaves and Bark: one float4 _Wind per instance. Original
        // VS742/12140/13751 use dynamic cb7[2]; the 03I.8 D3D11 reference
        // experiment confirmed binding beyond element 1. Keep the exact ABI
        // and require the complete observed dynamic declaration in the VS.
        if (cb.Name == "UnityInstancing_CTIProperties")
            return cb.Stage == "Vertex" && declaredSlots == 2 &&
                member.Name == "CTIPropertiesArray" && cb.LayoutBytes == 32 &&
                !schema.MatrixFields && !schema.LodFadeTail && schema.Stride == 16 &&
                schema.Fields.Length == 1 && schema.Fields[0] == "_Wind";
        if (cb.Name == "UnityInstancing_PerDraw0" && member.Name == "unity_Builtins0Array")
            return (schema.LodFadeTail && schema.Stride == 80 && schema.Fields.SequenceEqual(
                new[] { "unity_ObjectToWorldArray", "unity_LODFadeArray" }, StringComparer.Ordinal)) ||
                (schema.MatrixFields && schema.Stride == 128 && schema.Fields.SequenceEqual(
                new[] { "unity_ObjectToWorldArray", "unity_WorldToObjectArray" }, StringComparer.Ordinal));
        if (cb.Name != "UnityInstancing_PerDraw2" || member.Name != "unity_Builtins2Array" || schema.MatrixFields)
            return false;
        string[] sh = ["unity_SHArArray", "unity_SHAgArray", "unity_SHAbArray", "unity_SHBrArray",
            "unity_SHBgArray", "unity_SHBbArray", "unity_SHCArray"];
        return (schema.Stride == 112 && schema.Fields.SequenceEqual(sh, StringComparer.Ordinal)) ||
            (schema.Stride == 128 && schema.Fields.SequenceEqual(sh.Append("unity_ProbesOcclusionArray"), StringComparer.Ordinal)) ||
            (schema.Stride == 16 && schema.Fields.Length == 1 &&
                schema.Fields[0] is "unity_LightmapSTArray" or "unity_ProbesOcclusionArray");
    }

    internal static bool MatchesDynamicStructureExtent(CbufferMetadata cb, IEnumerable<Instruction> instructions)
        => cb.LayoutBytes > 0 && (long)DeclaredDynamicStructureSlots(cb, instructions) * 16 == cb.LayoutBytes;

    internal static int DeclaredDynamicStructureSlots(CbufferMetadata cb, IEnumerable<Instruction> instructions)
    {
        if (cb.Slot < 0 || cb.LayoutBytes <= 0 || cb.LayoutBytes % 16 != 0) return 0;
        var decls = instructions.Where(i => i.Opcode == Opcode.DclConstantBuffer &&
            i.Operands.Count == 1 && i.Operands[0].Index0 == (uint)cb.Slot).ToArray();
        if (decls.Length != 1) return 0;
        var d = decls[0]; var o = d.Operands[0];
        if ((d.OpcodeToken & 0x800u) == 0 || o.RegisterType != RegisterType.ConstantBuffer ||
            o.Indices.Count != 2 || o.Index1 == 0 || o.Index1 > (uint)(cb.LayoutBytes / 16) ||
            o.IndexRepresentation[0] != Operand.OperandIndexRepresentation.Immediate32 ||
            o.IndexRepresentation[1] != Operand.OperandIndexRepresentation.Immediate32 ||
            o.RelativeOperands.Any(x => x is not null)) return 0;
        return (int)o.Index1;
    }
}
