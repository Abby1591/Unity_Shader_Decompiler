using System.Globalization;
using UnityShaderDecompiler.Core.DXBC.IR;
using Constant = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.ConstantExpression;

namespace UnityShaderDecompiler.Core.Hlsl.Ast;

// Recovery 02B.1: preserve the bits of untyped MOV/MOVC constants instead
// of guessing a numeric interpretation from a tiny decimal value.
public static class HlslLiteralFormatter
{
    public static string Render(Constant c)
    {
        if (c.Kind == Constant.ConstantKind.Double)
            return c.ToString(); // double lowering is outside this patch

        string Scalar(uint bits) => c.Kind switch
        {
            Constant.ConstantKind.Float => RenderFloat(bits),
            Constant.ConstantKind.Int => bits == 0x80000000u
                ? "asint(0x80000000u)"
                : unchecked((int)bits).ToString(CultureInfo.InvariantCulture),
            Constant.ConstantKind.UInt => bits.ToString(CultureInfo.InvariantCulture) + "u",
            _ => throw new ArgumentOutOfRangeException(nameof(c))
        };
        if (c.RawValues.Length == 1) return Scalar(c.RawValues[0]);
        if (c.RawValues.Length == 0) return c.ToString();
        string prefix = c.Kind switch
        {
            Constant.ConstantKind.Int => "int",
            Constant.ConstantKind.UInt => "uint",
            _ => "float"
        };
        return $"{prefix}{c.RawValues.Length}({string.Join(", ", c.RawValues.Select(Scalar))})";
    }

    public static string RenderUIntBits(Constant c)
    {
        if (c.Kind == Constant.ConstantKind.Double || c.RawValues.Length == 0)
            throw new ArgumentException("Expected a 32-bit immediate", nameof(c));
        string Scalar(uint bits) => bits.ToString(CultureInfo.InvariantCulture) + "u";
        return c.RawValues.Length == 1 ? Scalar(c.RawValues[0])
            : $"uint{c.RawValues.Length}({string.Join(", ", c.RawValues.Select(Scalar))})";
    }

    private static string RenderFloat(uint bits)
    {
        uint exponent = bits & 0x7f800000u;
        uint mantissa = bits & 0x007fffffu;
        if (exponent == 0x7f800000u || (exponent == 0u && mantissa != 0u) || bits == 0x80000000u)
            return $"asfloat(0x{bits:X8}u)";
        return BitConverter.Int32BitsToSingle(unchecked((int)bits)).ToString("R", CultureInfo.InvariantCulture);
    }
}
