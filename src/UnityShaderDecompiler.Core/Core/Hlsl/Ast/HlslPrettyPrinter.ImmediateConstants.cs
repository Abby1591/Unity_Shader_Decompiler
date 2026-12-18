using System.Text;
using UnityShaderDecompiler.Core.DXBC.IR;

namespace UnityShaderDecompiler.Core.Hlsl.Ast;

public static partial class HlslPrettyPrinter
{
    private const string ImmediateConstantName = "_RecoveryImmediateConstantWords";

    private static void PrintImmediateConstantBuffer(StringBuilder sb, uint[]? words)
    {
        if (words is null) return;
        if (words.Length == 0 || words.Length % 4 != 0)
            throw new InvalidDataException("Invalid immediate constant buffer word count.");
        sb.Append("                static const uint4 ").Append(ImmediateConstantName)
            .Append('[').Append(words.Length / 4).Append("] = {\n");
        for (int i = 0; i < words.Length; i += 4)
        {
            sb.Append("                    uint4(");
            for (int j = 0; j < 4; j++)
            {
                if (j != 0) sb.Append(", ");
                sb.Append("0x").Append(words[i + j].ToString("X8", System.Globalization.CultureInfo.InvariantCulture)).Append('u');
            }
            sb.Append(i + 4 == words.Length ? ")\n" : "),\n");
        }
        sb.Append("                };\n");
    }

    private static string RenderImmediateConstantRead(IRRegister reg, IRValueType view, PrintContext ctx)
    {
        if (ctx.ImmediateConstantCount == 0 || reg.Indices.Count != 1 ||
            reg.RelativeIndices.Skip(1).Any(x => x is not null))
            throw new InvalidDataException("Immediate constant buffer read without a valid declaration/index.");
        uint offset = reg.Indices[0];
        string index = offset.ToString(System.Globalization.CultureInfo.InvariantCulture) + "u";
        if (reg.RelativeIndices[0] is { } relative)
        {
            string dynamicIndex = RenderNumericBitView(relative, IRValueType.UInt, ctx);
            index = offset == 0 ? dynamicIndex : $"({dynamicIndex} + {index})";
        }
        else if (offset >= (uint)ctx.ImmediateConstantCount)
            throw new InvalidDataException("Static immediate constant buffer index out of bounds.");
        string raw = $"{ImmediateConstantName}[{index}]" + MaskOrSwizzleSuffix(reg);
        return view switch
        {
            IRValueType.UInt => raw,
            IRValueType.Int => $"asint({raw})",
            _ => $"asfloat({raw})",
        };
    }
}
