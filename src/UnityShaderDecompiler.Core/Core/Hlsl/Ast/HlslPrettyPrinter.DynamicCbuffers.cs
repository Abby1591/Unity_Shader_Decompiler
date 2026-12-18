using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Metadata;

namespace UnityShaderDecompiler.Core.Hlsl.Ast;

public static partial class HlslPrettyPrinter
{
    // HLSL subscripts select logical rows regardless of storage packing.
    // Preserve the ABI's column_major declaration and select the physical
    // column by transposing the matrix expression, not its storage.
    private static string MatrixColumnAccess(string matrix, string column,
        IReadOnlyDictionary<string,string>? renames)
        => $"transpose({RenameCbufferMember(matrix, renames)})[{column}]";

    private static bool IsScalarRecoveryBfi(IRExpression.BitFieldInsertExpression b, PrintContext ctx)
        => b.Width is IRExpression.ConstantExpression { RawValues.Length: 1 } w &&
           b.Offset is IRExpression.ConstantExpression { RawValues.Length: 1 } o &&
           w.Kind != IRExpression.ConstantExpression.ConstantKind.Double &&
           o.Kind != IRExpression.ConstantExpression.ConstantKind.Double &&
           w.RawValues[0] is >= 1 and <= 31 && o.RawValues[0] <= 31 &&
           w.RawValues[0] + o.RawValues[0] <= 32 &&
           ExpressionWidth(b.Base,ctx) == 1 && ExpressionWidth(b.Insert,ctx) == 1;

    private static string RenderScalarRecoveryBfi(IRExpression.BitFieldInsertExpression b, PrintContext ctx)
    {
        uint width = ((IRExpression.ConstantExpression)b.Width).RawValues[0];
        uint shift = ((IRExpression.ConstantExpression)b.Offset).RawValues[0];
        uint mask = (1u << (int)width) - 1u;
        string bas = RenderNumericBitView(b.Base,IRValueType.UInt,ctx);
        string insert = RenderNumericBitView(b.Insert,IRValueType.UInt,ctx);
        return $"((({bas}) & ~{mask << (int)shift}u) | ((({insert}) & {mask}u) << {shift}u))";
    }

    // Both resource collection and rendering call this resolver. With no
    // relativeIndex text, it is only a coverage query (never emitted).
    private static string? ResolveProvenArrayRead(CbufferMetadata cb, IRRegister reg,
        string? relativeIndex, IReadOnlyDictionary<string,string>? renames, IRValueType view)
    {
        if (reg.SymbolicName is not null || reg.Indices.Count != 2 || reg.RelativeIndices[0] is not null ||
            reg.RelativeIndices[1] is null || reg.RelativeIndices[2] is not null ||
            reg.ProvenRelativeCbufferIndices is not { Length: > 0 } values || cb.LayoutBytes <= 0)
            return null;
        int[] comps = ReadComponentIndices(reg).ToArray();
        if (comps.Length == 0 || comps.Any(c => c < 0 || c > 3)) return null;
        long[] slots = values.Select(v => (long)v + reg.Indices[1]).Distinct().ToArray();
        if (slots.Any(s => comps.Any(c => s * 16 + c * 4 + 4 > cb.LayoutBytes))) return null;
        // Every possible slot must be in the same explicitly named array,
        // with each accessed lane covered. Reject ambiguous layouts/padding.
        var matches = cb.Variables.Where(v => v.FromBinaryRecord && v.StructureArray is null && v.ArraySize > 0 && v.Offset % 16 == 0 &&
            slots.All(s => ResolveCbufferMember(v, s * 16, comps) is not null)).ToList();
        if (matches.Count != 1) return null;
        var member = matches[0];
        if (slots.Any(s => cb.Variables.Any(v => !ReferenceEquals(v,member) &&
            comps.Any(c => s*16+c*4 >= v.Offset && s*16+c*4 < (long)v.Offset+v.SizeBytes)))) return null;
        bool matrix = member.IsMatrix || member.RowCount > 0;
        int rows = matrix ? member.Rows : 1;
        int width = matrix ? 4 : member.Dim;
        if (rows <= 0 || width is < 1 or > 4 || (matrix && rows != 4)) return null;
        string address = $"(({relativeIndex ?? "0u"}) + {reg.Indices[1]}u - {member.Offset / 16}u)";
        long[] local = slots.Select(s => s - member.Offset/16).ToArray();
        var elements = local.Select(s => s / rows).Distinct().ToArray();
        string element = elements.Length == 1 ? elements[0].ToString(System.Globalization.CultureInfo.InvariantCulture)
            : rows == 1 ? address : $"({address} / {rows}u)";
        string name = member.Name + $"[{element}]";
        if (matrix)
        {
            var row = local.Select(s => s % rows).Distinct().ToArray();
            string rowIndex = row.Length == 1 ? row[0].ToString() : $"({address} % {rows}u)";
            name = member.PhysicalMatrixColumns ? MatrixColumnAccess(name, rowIndex, renames) : name + $"[{rowIndex}]";
        }
        if (!comps.SequenceEqual(Enumerable.Range(0,width)))
            name += "." + string.Concat(comps.Select(c => ComponentLetters[c]));
        return CbufferBitView(member.PhysicalMatrixColumns ? name : RenameCbufferMember(name,renames),member.ScalarType,view);
    }
    // 03C.5. A structure-aligned but unbounded relative address maps to
    // one known matrix row. The original 32-bit shift result is retained;
    // dividing the pre-shift instance ID would change wraparound semantics.
    // A correctly sized D3D11 cbuffer returns zero for OOB reads. Explicitly
    // guard the result AND keep the actual HLSL subscript in range, even if
    // a compiler evaluates both sides of ?: (including non-D3D targets).
    private static string? ResolveAlignedMatrixStructureRead(CbufferMetadata cb, IRRegister reg,
        string? relativeIndex, IReadOnlyDictionary<string,string>? renames, IRValueType view)
    {
        if (reg.SymbolicName is not null || reg.Indices.Count != 2 || reg.Indices[0] != (uint)cb.Slot ||
            reg.RelativeIndices[0] is not null || reg.RelativeIndices[1] is null || reg.RelativeIndices[2] is not null ||
            reg.ProvenRelativeCbufferAlignment == 0 || cb.Variables.Count != 1 || cb.LayoutBytes <= 0)
            return null;
        var member = cb.Variables[0];
        if (!member.FromBinaryRecord || member.Offset != 0 || member.ArraySize <= 0 ||
            member.StructureArray is not { MatrixFields: true } schema || schema.Stride <= 0 ||
            (long)schema.Fields.Length * 64 != schema.Stride ||
            (long)schema.Stride * member.ArraySize != cb.LayoutBytes)
            return null;
        // The original 03C.5 full-extent path stays byte-identical. A
        // shortened extent uses the new 03F.3 guard, never this old bound.
        if (cb.VerifiedDynamicStructureSlots != 0 &&
            (long)cb.VerifiedDynamicStructureSlots * 16 != cb.LayoutBytes) return null;
        uint stride = (uint)(schema.Stride / 16);
        uint baseSlot = reg.Indices[1];
        uint alignment = reg.ProvenRelativeCbufferAlignment;
        if (baseSlot >= stride || (alignment & (alignment - 1)) != 0 || alignment % stride != 0)
            return null;
        // baseSlot < stride <= alignment, so adding it to any aligned raw
        // word cannot overflow the uint address. Row/field never vary.
        int[] comps = ReadComponentIndices(reg).ToArray();
        if (comps.Length == 0 || comps.Any(c => c < 0 || c > 3)) return null;
        string index = $"(({relativeIndex ?? "0u"}) / {stride}u)";
        string element = cb.FlexibleInstanceStructure ? index : $"min({index}, {member.ArraySize - 1}u)";
        string matrix = $"{member.Name}[{element}].{schema.Fields[(int)(baseSlot / 4)]}";
        string access = MatrixColumnAccess(matrix, (baseSlot % 4).ToString(), renames);
        if (!comps.SequenceEqual(Enumerable.Range(0, 4)))
            access += "." + string.Concat(comps.Select(c => ComponentLetters[c]));
        string zero = comps.Length == 1 ? "0.0" : $"(float{comps.Length})0.0";
        return CbufferBitView(cb.FlexibleInstanceStructure ? access :
            $"(({index} < {member.ArraySize}u) ? {access} : {zero})", "float", view);
    }

    // 03I.6: the five-register PerDraw0 layout has a matrix followed by
    // a float2 LOD fade. Preserve the raw uint address (mul by 5 may wrap)
    // before div/rem. The serialized array count is not a runtime bound.
    // The last two lanes of the fifth register are unnamed ABI padding;
    // they are not supported data. Use zero only in the dynamic fallback
    // for those lanes, not for any named field or instance index.
    private static string? ResolveMixedLodStructureRead(CbufferMetadata cb, IRRegister reg,
        string? relativeIndex, IReadOnlyDictionary<string,string>? renames, IRValueType view)
    {
        if (!cb.FlexibleInstanceStructure || cb.VerifiedDynamicStructureSlots <= 0 ||
            cb.Variables.Count != 1 || reg.SymbolicName is not null || reg.Indices.Count != 2 ||
            reg.Indices[0] != (uint)cb.Slot || reg.RelativeIndices[0] is not null ||
            reg.RelativeIndices[1] is null || reg.RelativeIndices[2] is not null) return null;
        var member = cb.Variables[0];
        if (member.StructureArray is not { LodFadeTail: true, Stride: 80 } schema ||
            member.Offset != 0 || member.ArraySize != 2 || cb.LayoutBytes != 160 ||
            schema.Fields.Length != 2 || !member.FromBinaryRecord) return null;
        int[] comps = ReadComponentIndices(reg).ToArray();
        if (comps.Length == 0 || comps.Any(c => c < 0 || c > 3)) return null;
        string relative = relativeIndex ?? "0u"; // null is a coverage query
        string address = $"(({relative}) + {reg.Indices[1]}u)";
        // 03I.15: a finite raw-word domain can prove one physical slot
        // even across wrap. Do not infer this from an unbounded IMUL by 5.
        // For address % 5 == field, (address-field)*5^-1 mod 2^32
        // is exactly address/5. This recovers the element without UDIV
        // or a selector and never clamps to the serialized array count.
        if (reg.ProvenRelativeCbufferIndices is { Length: > 0 } domain)
        {
            uint field = unchecked(domain[0] + reg.Indices[1]) % 5u;
            if (domain.All(word => unchecked(word + reg.Indices[1]) % 5u == field) &&
                (field < 4u || comps.All(c => c < 2)))
            {
                string multiple = reg.Indices[1] == field ? $"({relative})" : $"({address} - {field}u)";
                string element = $"({multiple} * 3435973837u)";
                string memberRoot = $"{member.Name}[{element}]";
                string direct = field < 4u
                    ? MatrixColumnAccess(memberRoot + "." + schema.Fields[0], field.ToString(), renames)
                    : RenameCbufferMember(memberRoot + "." + schema.Fields[1], renames);
                int width = field < 4u ? 4 : 2;
                if (!comps.SequenceEqual(Enumerable.Range(0, width)))
                    direct += "." + string.Concat(comps.Select(c => ComponentLetters[c]));
                return CbufferBitView(direct, "float", view);
            }
        }
        string instance = $"({address} / 5u)";
        string local = $"({address} % 5u)";
        string root = $"{member.Name}[{instance}]";
        string suffix = comps.SequenceEqual(Enumerable.Range(0, 4)) ? "" :
            "." + string.Concat(comps.Select(c => ComponentLetters[c]));
        string lod = RenameCbufferMember(root + "." + schema.Fields[1], renames);
        string value = comps.All(c => c < 2)
            ? lod + (comps.SequenceEqual(Enumerable.Range(0, 2)) ? "" : suffix)
            : $"(float4({lod}, 0.0, 0.0)){suffix}";
        // 03I.18: retain the physical uint address and the reflected structure.
        // The remainder is 0..4; only the matrix column is clamped, never
        // the instance index. Both operands have the same swizzle/width.
        // Clamp the unselected matrix arm too, so no column 4 is accessed.
        string column = $"min({local}, 3u)";
        string matrix = MatrixColumnAccess(root + "." + schema.Fields[0], column, renames) + suffix;
        return CbufferBitView($"(({local} == 4u) ? {value} : {matrix})", "float", view);
    }

    // 03F.3: recover complete homogeneous structure arrays using the raw
    // declared register extent. The metadata array count stays unchanged.
    // For addresses outside that declaration choose a deterministic zero;
    // D3D11 does NOT guarantee zero there if a larger buffer is bound.
    // The following expressions preserve defined in-range register reads.
    // They never assume an instance ID is bounded by the serialized count.
    private static string? ResolveDeclaredStructureRead(CbufferMetadata cb, IRRegister reg,
        string? relativeIndex, IReadOnlyDictionary<string,string>? renames, IRValueType view)
    {
        if (reg.SymbolicName is not null || reg.Indices.Count != 2 || reg.Indices[0] != (uint)cb.Slot ||
            reg.RelativeIndices[0] is not null || reg.RelativeIndices[1] is null || reg.RelativeIndices[2] is not null ||
            cb.VerifiedDynamicStructureSlots <= 0 || cb.Variables.Count != 1 || cb.LayoutBytes <= 0 ||
            (long)cb.VerifiedDynamicStructureSlots * 16 > cb.LayoutBytes) return null;
        var member = cb.Variables[0];
        if (!member.FromBinaryRecord || member.Offset != 0 || member.ArraySize <= 0 ||
            member.StructureArray is not { } schema || schema.Stride <= 0 || schema.Fields.Length == 0 ||
            (long)schema.Fields.Length * schema.FieldSlots * 16 != schema.Stride ||
            (long)schema.Stride * member.ArraySize != cb.LayoutBytes) return null;
        // Bound generated expression size. Larger/nonhomogeneous structures
        // need a separate recovery strategy; do not erase their diagnostics.
        if (schema.Fields.Length > 16) return null;
        int[] comps = ReadComponentIndices(reg).ToArray();
        if (comps.Length == 0 || comps.Any(c => c < 0 || c > 3)) return null;
        uint stride = (uint)(schema.Stride / 16), baseSlot = reg.Indices[1];
        uint extent = (uint)cb.VerifiedDynamicStructureSlots;
        uint alignment = reg.ProvenRelativeCbufferAlignment;
        bool aligned = alignment != 0 && (alignment & (alignment - 1)) == 0 &&
            alignment % stride == 0 && baseSlot < stride;
        string relative = relativeIndex ?? "0u"; // null is a coverage query
        string zero = comps.Length == 1 ? "0.0" : $"(float{comps.Length})0.0";
        string swizzle = comps.SequenceEqual(Enumerable.Range(0, 4)) ? "" :
            "." + string.Concat(comps.Select(c => ComponentLetters[c]));
        string Access(int field, string element, string row)
        {
            string name = $"{member.Name}[{element}].{schema.Fields[field]}";
            return (schema.MatrixFields ? MatrixColumnAccess(name, row, renames) : RenameCbufferMember(name, renames)) + swizzle;
        }
        if (aligned)
        {
            // base < stride divides the alignment, hence no wrap when
            // adding the base to the aligned raw word. The field is fixed.
            // Flexible Unity buffers are sized at runtime. Keep the actual
            // raw register address and never clamp it to the metadata count.
            if (cb.FlexibleInstanceStructure)
                return CbufferBitView(Access((int)(baseSlot / (uint)schema.FieldSlots),
                    $"(({relative}) / {stride}u)", (baseSlot % (uint)schema.FieldSlots).ToString()), "float", view);
            // Partial last elements can have a different bound for each row.
            if (baseSlot >= extent) return CbufferBitView(zero, "float", view);
            uint last = (extent - 1 - baseSlot) / stride;
            string index = $"(({relative}) / {stride}u)";
            string access = Access((int)(baseSlot / (uint)schema.FieldSlots),
                $"min({index}, {last}u)", (baseSlot % (uint)schema.FieldSlots).ToString());
            return CbufferBitView($"(({index} < {last + 1}u) ? {access} : {zero})", "float", view);
        }
        // Do not infer a 7-register stride alignment from a low-word
        // multiply by 7: unsigned 32-bit wrap can change the remainder.
        // Recover the actual address first. Use a clamped register address
        // for every subscript, even when both branches of ?: are evaluated.
        string address = $"(({relative}) + {baseSlot}u)";
        if (cb.FlexibleInstanceStructure)
        {
            // Preserve the uint addition (including wrap) before division or
            // modulo, particularly for the seven-register SH structure. A
            // matrix read without alignment proof must select the physical
            // column as well as the field; do not assume the field is fixed.
            string instance = stride == 1 ? address : $"({address} / {stride}u)";
            string slotInInstance = $"({address} % {stride}u)";
            string At(int slot) => Access(slot / schema.FieldSlots, instance,
                (slot % schema.FieldSlots).ToString());
            string value = At((int)stride - 1);
            for (int slot = (int)stride - 2; slot >= 0; --slot)
                value = $"(({slotInInstance} == {slot}u) ? {At(slot)} : {value})";
            return CbufferBitView(value, "float", view);
        }
        if (schema.MatrixFields)
        {
            // Some ShadowCaster reads lose the scalar shift proof through a
            // branch/copy. A small complete layout still maps EVERY declared
            // slot to an actual physical column. Use only constant subscripts
            // on this fallback path, never guess which matrix the index names.
            if (extent > 16) return null;
            string chosen = zero;
            for (int slot = (int)extent - 1; slot >= 0; --slot)
            {
                int localSlot = slot % (int)stride;
                string access = Access(localSlot / schema.FieldSlots, (slot / (int)stride).ToString(),
                    (localSlot % schema.FieldSlots).ToString());
                chosen = $"(({address} == {slot}u) ? {access} : {chosen})";
            }
            return CbufferBitView(chosen, "float", view);
        }
        string safe = $"min({address}, {extent - 1}u)";
        string element = stride == 1 ? safe : $"({safe} / {stride}u)";
        string local = $"({safe} % {stride}u)";
        string selected = Access(schema.Fields.Length - 1, element, "0");
        for (int field = schema.Fields.Length - 2; field >= 0; --field)
            selected = $"(({local} == {field}u) ? {Access(field, element, "0")} : {selected})";
        return CbufferBitView($"(({address} < {extent}u) ? {selected} : {zero})", "float", view);
    }
}
