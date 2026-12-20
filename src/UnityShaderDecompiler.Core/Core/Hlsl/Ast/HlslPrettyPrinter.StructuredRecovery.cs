using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;

namespace UnityShaderDecompiler.Core.Hlsl.Ast;

public static partial class HlslPrettyPrinter
{
    // This is a conservative lowering for the existing recovered scalar
    // and float4 buffer declarations, not a reconstruction of arbitrary structs.
    private sealed record StructuredRead(IRValueType IntegerType, int Words, int[] Lanes);

    private static StructuredRead? RecoverStructuredRead(IRExpression.TextureOperationExpression tex, PrintContext ctx)
    {
        if (tex.Coordinates is null || tex.Resource.RelativeIndices.Any(i => i is not null)) return null;
        if (tex.Offset is not IRExpression.ConstantExpression { RawValues.Length: 1 } offset
            || offset.Kind == IRExpression.ConstantExpression.ConstantKind.Double) return null;
        uint bytes = offset.RawValues[0];
        if (bytes % 4 != 0 || bytes > 12) return null;
        string? hint = tex.Resource.RegisterType switch
        {
            RegisterType.Resource => ctx.TextureTypeBySlot.GetValueOrDefault((int)tex.Resource.Index),
            RegisterType.Uav or RegisterType.UnorderedAccessView =>
                ctx.UavResourceBySlot.GetValueOrDefault((int)tex.Resource.Index)?.TypeHint,
            _ => null,
        };
        var (type, words) = hint switch
        {
            "StructuredBuffer<uint>" or "RWStructuredBuffer<uint>" => (IRValueType.UInt, 1),
            "StructuredBuffer<int>" or "RWStructuredBuffer<int>" => (IRValueType.Int, 1),
            "StructuredBuffer<float>" or "RWStructuredBuffer<float>" => (IRValueType.Unknown, 1),
            "StructuredBuffer<float4>" or "RWStructuredBuffer<float4>" => (IRValueType.Unknown, 4),
            "StructuredBuffer<uint4>" or "RWStructuredBuffer<uint4>" => (IRValueType.UInt, 4),
            "StructuredBuffer<int4>" or "RWStructuredBuffer<int4>" => (IRValueType.Int, 4),
            _ => (IRValueType.Unknown, 0),
        };
        if (words == 0) return null;
        // DXBC applies the resource swizzle after the byte offset. A scalar
        // source such as t1.xxxx is a broadcast, not a read of element.y.
        var lanes = (tex.Resource.ComponentMode == Operand.OperandComponentMode.Swizzle
            ? ActiveComponents(tex.Resource)
            : tex.Resource.ComponentMode == Operand.OperandComponentMode.Select1
                ? new List<int> { tex.Resource.Component }
                : Enumerable.Range(0, words).ToList())
            .Select(c => c + (int)(bytes / 4)).ToArray();
        if (lanes.Length == 0 || lanes.Any(c => c < 0 || c >= words)) return null;
        return new StructuredRead(type, words, lanes);
    }

    private static int StructuredLoadWidth(IRExpression.TextureOperationExpression tex, PrintContext ctx)
        => RecoverStructuredRead(tex, ctx) is { } layout
            ? layout.Lanes.Distinct().Count() == 1 ? 1 : layout.Lanes.Length
            : 4;

    private static IRValueType StructuredLoadIntegerType(IRExpression.TextureOperationExpression tex, PrintContext ctx)
        => RecoverStructuredRead(tex, ctx)?.IntegerType ?? IRValueType.Unknown;

    private static string RenderStructuredLoad(IRExpression.TextureOperationExpression tex, PrintContext ctx)
    {
        string resource = BaseIdentifier(tex.Resource, ctx);
        string index = tex.Coordinates is null ? "0u" : AtomicWord(tex.Coordinates, 0, IRValueType.UInt, ctx);
        if (RecoverStructuredRead(tex, ctx) is not { } layout)
        {
            // Intentionally unresolved: a dynamic or unknown member offset
            // cannot be mapped faithfully to the provisional HLSL element type.
            // Do not generate apparently valid but wrong buffer access.
            string offset = tex.Offset is null ? "0u" : AtomicWord(tex.Offset, 0, IRValueType.UInt, ctx);
            return $"/* TODO: unsupported structured load layout */ __recovery_unresolved_structured_load({resource}, {index}, {offset})";
        }
        string load = $"{resource}.Load({index})";
        if (layout.Words == 1) return load;
        if (layout.Lanes.SequenceEqual(Enumerable.Range(0, layout.Words))) return load;
        var lanes = layout.Lanes.Distinct().Count() == 1 ? layout.Lanes.Take(1) : layout.Lanes.AsEnumerable();
        return $"({load}).{string.Concat(lanes.Select(c => ComponentLetters[c]))}";
    }

    private static bool IsIntegerUserVarying(HlslFieldNode field)
        => !field.Semantic.StartsWith("SV_", StringComparison.OrdinalIgnoreCase)
            && field.TypeHint is "int" or "int2" or "int3" or "int4" or "uint" or "uint2" or "uint3" or "uint4";
}
