using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Metadata;

namespace UnityShaderDecompiler.Core.Hlsl.Ast;

public static partial class HlslPrettyPrinter
{
    // Every word is backed by the serialized layout or an explicitly named
    // padding word. Do not select a field from the pre-multiply instance ID:
    // the raw 32-bit relative register address may wrap.
    private static string? PackedStructureSlot(CbufferVariableMetadata member, int slot,
        string element, int[] comps, IReadOnlyDictionary<string,string>? renames)
    {
        if (member.StructureArray is not { PackedWidths: { } widths } schema || widths.Length != schema.Fields.Length ||
            slot < 0 || slot >= schema.Stride / 16 || comps.Length == 0 || comps.Any(c => c < 0 || c > 3)) return null;
        var lanes = new List<(int Field, int Lane)>();
        foreach (int c in comps)
        {
            int word = slot * 4 + c, f = 0;
            while (f < widths.Length && word >= widths[f]) { word -= widths[f]; f++; }
            if (f >= widths.Length || word < 0) return null;
            lanes.Add((f,word));
        }
        string NameOf(int field) => RenameCbufferMember($"{member.Name}[{element}].{schema.Fields[field]}", renames);
        string One((int Field,int Lane) lane) => NameOf(lane.Field) + (widths[lane.Field] == 1 ? "" : "." + ComponentLetters[lane.Lane]);
        int first = lanes[0].Field;
        if (lanes.All(l => l.Field == first) && widths[first] > 1)
        {
            string name = NameOf(first);
            return lanes.Select(l => l.Lane).SequenceEqual(Enumerable.Range(0,widths[first])) ? name :
                name + "." + string.Concat(lanes.Select(l => ComponentLetters[l.Lane]));
        }
        if (lanes.Count == 1) return One(lanes[0]);
        return $"float{lanes.Count}({string.Join(", ", lanes.Select(One))})";
    }

    private static string? ResolvePackedStructureRead(CbufferMetadata cb, IRRegister reg,
        string? relativeIndex, IReadOnlyDictionary<string,string>? renames, IRValueType view)
    {
        if (reg.SymbolicName is not null || reg.Indices.Count != 2 || reg.Indices[0] != (uint)cb.Slot ||
            reg.RelativeIndices[0] is not null || reg.RelativeIndices[1] is null || reg.RelativeIndices[2] is not null ||
            cb.VerifiedDynamicStructureSlots <= 0 || cb.Variables.Count != 1) return null;
        var member = cb.Variables[0];
        if (member.StructureArray is not { PackedWidths: not null } schema || !member.FromBinaryRecord ||
            member.Offset != 0 || member.ArraySize <= 0 || schema.Stride <= 0 ||
            (long)member.ArraySize * schema.Stride != cb.LayoutBytes ||
            (long)cb.VerifiedDynamicStructureSlots * 16 > cb.LayoutBytes) return null;
        int[] comps = ReadComponentIndices(reg).ToArray();
        if (comps.Length == 0 || comps.Any(c => c < 0 || c > 3)) return null;
        int stride = schema.Stride / 16;
        if (stride < 1 || stride > 16) return null;
        string address = $"(({relativeIndex ?? "0u"}) + {reg.Indices[1]}u)";
        int extent = cb.VerifiedDynamicStructureSlots;
        // Bounded diagnostic policy, same as the non-flexible homogeneous
        // path: preserve all in-declaration words. Clamp the evaluated index
        // even on the unselected arm. Do not approve runtime larger buffers.
        string safe = $"min({address}, {extent - 1}u)";
        string element = $"({safe} / {stride}u)";
        string local = $"({safe} % {stride}u)";
        string? selected = null;
        for (int slot = stride - 1; slot >= 0; slot--)
        {
            string? access = PackedStructureSlot(member,slot,element,comps,renames);
            if (access is null) return null;
            selected = selected is null ? access : $"(({local} == {slot}u) ? {access} : {selected})";
        }
        string zero = comps.Length == 1 ? "0.0" : $"(float{comps.Length})0.0";
        return CbufferBitView($"(({address} < {extent}u) ? {selected} : {zero})", "float", view);
    }
}
