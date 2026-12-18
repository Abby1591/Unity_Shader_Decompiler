using UnityShaderDecompiler.Core.DXBC.IR;
using Op = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.IRIntrinsic;

namespace UnityShaderDecompiler.Core.Hlsl.Ast;

public static partial class HlslPrettyPrinter
{
    private static bool IsWordMask(Op op) => op is
        Op.FloatEqualMask or Op.FloatNotEqualMask or Op.FloatGreaterEqualMask or Op.FloatLessThanMask or Op.SignedEqualMask or Op.SignedNotEqualMask or Op.SignedGreaterEqualMask or Op.SignedLessThanMask or Op.UnsignedGreaterEqualMask or Op.UnsignedLessThanMask;

    private static string RenderWordMask(IRExpression.IntrinsicExpression e, PrintContext ctx)
    {
        var (domain, comparison) = e.Intrinsic switch
        {
            Op.FloatEqualMask => (IRValueType.Float, "=="),
            Op.FloatNotEqualMask => (IRValueType.Float, "!="),
            Op.FloatGreaterEqualMask => (IRValueType.Float, ">="),
            Op.FloatLessThanMask => (IRValueType.Float, "<"),
            Op.SignedEqualMask => (IRValueType.Int, "=="),
            Op.SignedNotEqualMask => (IRValueType.Int, "!="),
            Op.SignedGreaterEqualMask => (IRValueType.Int, ">="),
            Op.SignedLessThanMask => (IRValueType.Int, "<"),
            Op.UnsignedGreaterEqualMask => (IRValueType.UInt, ">="),
            Op.UnsignedLessThanMask => (IRValueType.UInt, "<"),
            _ => throw new InvalidOperationException("Not a word comparison"),
        };
        string left = RenderNumericBitView(e.Arguments[0], domain, ctx);
        string right = RenderNumericBitView(e.Arguments[1], domain, ctx);
        int width = ExpressionWidth(e, ctx);
        // bool -> uint (0 or 1), then unsigned subtraction -> 0 or all ones.
        // Explicit vector casts retain the result of every comparison lane.
        return $"(0u - ({TypeName(IRValueType.UInt, width)})({left} {comparison} {right}))";
    }

    private static string RenderWordTest(IRExpression.IntrinsicExpression e, PrintContext ctx)
        => $"({RenderNumericBitView(e.Arguments[0], IRValueType.UInt, ctx)} {(e.Intrinsic == Op.TestWordZero ? "==" : "!=")} 0u)";

    private static string RenderPredicate(IRExpression expression, PrintContext ctx)
    {
        if (IsComparisonish(expression) || expression.Type == IRValueType.Bool)
            return RenderExpression(expression, ctx);
        return $"({RenderNumericBitView(expression, IRValueType.UInt, ctx)} != 0u)";
    }

    private static IRValueType SelectWordIntegerType(IRExpression.IntrinsicExpression e, PrintContext ctx, bool rendered = false)
    {
        var a = IntegerExpressionType(e.Arguments[1], ctx, rendered);
        var b = IntegerExpressionType(e.Arguments[2], ctx, rendered);
        return a == b ? a : IRValueType.Unknown;
    }

    // movc selects raw 32-bit words. Both arms are rendered in a common
    // bit view; integer/float mixtures must not trigger HLSL numeric casts.
    // Use scalar ternaries per lane (also valid in HLSL 2021).
    private static string RenderSelectWord(IRExpression.IntrinsicExpression e, PrintContext ctx, IRValueType? requested = null)
    {
        var predicate = e.Arguments[0];
        var yes = e.Arguments[1]; var no = e.Arguments[2];
        var resultType = requested ?? SelectWordIntegerType(e, ctx, rendered: true);
        var view = resultType == IRValueType.Unknown ? IRValueType.Float : resultType;
        string test = RenderPredicate(predicate, ctx);
        string a = RenderNumericBitView(yes, view, ctx);
        string b = RenderNumericBitView(no, view, ctx);
        int tw = ExpressionWidth(predicate, ctx), aw = ExpressionWidth(yes, ctx), bw = ExpressionWidth(no, ctx);
        int width = Math.Max(tw, Math.Max(aw, bw));
        string Lane(string value, int w, int lane) => w == 1 ? value : $"({value}).{ComponentLetters[lane]}";
        if (width == 1) return $"({test} ? {a} : {b})";
        return $"{TypeName(resultType, width)}({string.Join(", ", Enumerable.Range(0, width).Select(lane => $"({Lane(test, tw, lane)} ? {Lane(a, aw, lane)} : {Lane(b, bw, lane)})"))})";
    }
}
