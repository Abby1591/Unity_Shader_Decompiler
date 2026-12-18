using System.Text;
using UnityShaderDecompiler.Core.DXBC.Metadata;

namespace UnityShaderDecompiler.Core.Hlsl.Ast;

public static partial class HlslPrettyPrinter
{
    // 03C.3a: Unity checks the full UnityStereoGlobals byte extent even if
    // the serialized binary records list only the members used by each stage.
    // Scope the experiment to validated exact pairs and this known ABI buffer.
    // Do not impose padding on other buffers or on the legacy merged path.
    internal static void PrintExactVariantResource(StringBuilder text, HlslPassNode body,
        HlslResourceNode resource, bool stripRegisterBindings, Dictionary<string, string>? renames = null)
    {
        PrintResource(text, resource, stripRegisterBindings, renames,
            StereoExtentPadding(body, resource));
    }

    internal static HlslCBufferVariable? StereoExtentPadding(HlslPassNode body, HlslResourceNode resource)
    {
        if (resource.Kind != HlslResourceKind.ConstantBuffer || !resource.RecoveryAutoBind ||
            resource.RecoveryFallback || resource.Name != "UnityStereoGlobals" || resource.Variables.Count == 0)
            return null;

        // The exact body contains the selected programs' binary-record
        // layouts, not the pass-wide common/borrowed layout. Both stages must
        // agree on the extent. Do not select max(size) across conflicting ABIs.
        var claims = body.ProgramConstantBuffers.SelectMany(p => p.Value
            .Where(b => b.Name == resource.Name)
            .Select(b => (Key: p.Key, Layout: b))).ToArray();
        if (claims.Length != 2 || claims.Count(c => c.Key.Stage == "Vertex") != 1 ||
            claims.Count(c => c.Key.Stage == "Fragment") != 1)
            return null;
        int bytes = claims[0].Layout.LayoutBytes;
        if (bytes <= 0 || bytes > 65536 || bytes % 16 != 0 ||
            claims.Any(c => c.Layout.LayoutBytes != bytes || c.Layout.Stage != c.Key.Stage ||
                c.Layout.Slot < 0 || c.Layout.Slot >= 14 || c.Layout.Variables.Count == 0 ||
                c.Layout.Variables.Any(v => !v.FromBinaryRecord)))
            return null;
        foreach (var claim in claims)
            if (body.Resources.Any(r => r.RecoveryFallback &&
                r.Name == $"_RecoveryMissing_{claim.Key.Stage}_{claim.Key.Index}_b{claim.Layout.Slot}"))
                return null;

        // Validate that the merged declarations are exactly the binary
        // members. In particular, do not pad a layout whose conflicting
        // member was silently discarded by the existing merge code.
        var members = claims.SelectMany(c => c.Layout.Variables).ToArray();
        bool Matches(CbufferVariableMetadata m, HlslCBufferVariable v) =>
            m.Name == v.Name && m.Offset >= 0 && (uint)m.Offset == v.Offset &&
            m.SizeBytes > 0 && (uint)m.SizeBytes == v.Size && m.TypeName == v.TypeName &&
            (m.ArraySize > 0 ? (int?)m.ArraySize : null) == v.ArraySize;
        if (members.Any(m => !resource.Variables.Any(v => Matches(m, v))) ||
            resource.Variables.Any(v => !members.Any(m => Matches(m, v))) ||
            resource.Variables.Select(v => v.Name).Distinct(StringComparer.Ordinal).Count() != resource.Variables.Count)
            return null;

        ulong end = 0;
        var ranges = new List<(ulong Start, ulong End)>();
        foreach (var v in resource.Variables)
        {
            ulong start = v.Offset;
            // SizeBytes for float3[2] is 28; the containing register extent
            // is 32. Round the final occupied byte up, not down to c65.
            ulong stop = start + v.Size;
            if (v.Size == 0 || stop > (ulong)bytes || start % 4 != 0 ||
                ranges.Any(r => start < r.End && r.Start < stop))
                return null;
            ranges.Add((start, stop));
            end = Math.Max(end, stop);
        }
        end = (end + 15UL) & ~15UL;
        if (end >= (ulong)bytes) return null;

        const string name = "_RecoveryExtent_UnityStereoGlobals";
        if (body.Resources.Any(r => r.Name == name || r.Variables.Any(v => v.Name == name)))
            return null;
        uint tail = (uint)((ulong)bytes - end);
        return new HlslCBufferVariable { Name = name, TypeName = "float4", Offset = (uint)end,
            Size = tail, ArraySize = (int)(tail / 16) };
    }
}
