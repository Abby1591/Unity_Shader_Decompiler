using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;
using Op = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.IRIntrinsic;
using C = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.ConstantExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoverySplitMinMaxTests
{
    private static IRRegister Temp(uint index, byte mask, int x, int z = 0)
    {
        var r = new IRRegister { RegisterType = RegisterType.Temp, Index = index,
            Mask = mask, ComponentMode = Operand.OperandComponentMode.Mask };
        if ((mask & 1) != 0) r.SsaVersion[0] = x;
        if ((mask & 2) != 0) r.SsaVersion[1] = x;
        if ((mask & 4) != 0) r.SsaVersion[2] = z;
        return r;
    }

    private static E Read(IRRegister r) => new E.RegisterExpression { Register = r };
    private static E Words(C.ConstantKind kind, params uint[] values) => new C { Kind = kind, RawValues = values };
    private static E Call(Op op, params E[] args)
    {
        var e = new E.IntrinsicExpression { Intrinsic = op };
        e.Arguments.AddRange(args);
        return e;
    }
    private static HlslAssignmentStatement Write(IRRegister r, E expr) => new() { Destination = r, Expression = expr };
    private static E BroadcastXZ(uint index, int x, int z, byte swizzle = 0x20)
    {
        var r = Temp(index, 5, x, z);
        r.ComponentMode = Operand.OperandComponentMode.Swizzle;
        r.Swizzle = swizzle; // xxzx for imin; xzxx for itof
        return Read(r);
    }
    private static string Print(params HlslStatementNode[] statements)
    {
        var shader = new HlslShaderNode { Name = "Test/SplitMinMax" };
        var sub = new HlslSubShaderNode(); shader.SubShaders.Add(sub);
        var fn = new HlslFunctionNode { Name = "vert", Stage = HlslShaderStage.Vertex };
        fn.Statements.Statements.AddRange(statements);
        sub.Passes.Add(new HlslPassNode { VertexFunction = fn });
        return HlslPrettyPrinter.Print(shader, fuseTemps: false);
    }

    [Theory]
    [InlineData(Op.IMaxBits, Op.IMinBits, C.ConstantKind.Int, Op.SignedToFloat, "int")]
    [InlineData(Op.UMaxBits, Op.UMinBits, C.ConstantKind.UInt, Op.UnsignedToFloat, "uint")]
    public void DivergentLaneVersionsKeepNativeTypeThroughClampAndConversion(
        Op max, Op min, C.ConstantKind kind, Op toFloat, string type)
    {
        // Milk's real shape: imax/imin r3.xz, with independent x/z SSA versions.
        var text = Print(
            Write(Temp(3, 5, 4, 5), Call(max, Words(kind, 2, 0, 40, 0), Words(kind, 4, 0, 4, 0))),
            Write(Temp(3, 5, 5, 6), Call(min, BroadcastXZ(3, 4, 5), Words(kind, 24, 0, 24, 0))),
            Write(Temp(6, 1, 1), Call(toFloat, Read(Temp(3, 1, 5)))),
            Write(Temp(7, 1, 1), Call(toFloat, Read(Temp(3, 4, 0, 6)))),
            Write(Temp(8, 3, 1), Call(toFloat, BroadcastXZ(3, 5, 6, 0x08))),
            Write(Temp(9, 1, 1), Call(type == "int" ? Op.SignedGreaterEqualMask : Op.UnsignedGreaterEqualMask,
                Words(kind, 0), Read(Temp(3, 1, 5)))));
        Assert.Contains($"{type} r3_x_4 = (max(", text);
        Assert.Contains($"{type} r3_z_5 = (max(", text);
        Assert.Contains($"{type} r3_x_5 = (min({type}4(r3_x_4, r3_x_4, r3_z_5, r3_x_4)", text);
        Assert.Contains($"{type} r3_z_6 = (min(", text);
        Assert.Contains("float r6_x_1 = (float)(r3_x_5);", text);
        Assert.Contains("float r7_x_1 = (float)(r3_z_6);", text);
        Assert.Contains($"float2 r8_xy_1 = ((float4)({type}4(r3_x_5, r3_z_6, r3_x_5, r3_x_5))).xy;", text);
        Assert.Contains($"{(type == "int" ? "0" : "0u")} >= r3_x_5", text);
        Assert.DoesNotContain("asfloat(r3_", text);
        Assert.DoesNotContain("asint(float4(r3_", text);
        Assert.DoesNotContain("asuint(float4(r3_", text);
    }

    [Theory]
    [InlineData(Op.Min)]
    [InlineData(Op.Max)]
    public void FloatingMinMaxIsNotPromoted(Op op)
    {
        var text = Print(Write(Temp(3, 5, 4, 5), Call(op,
            Words(C.ConstantKind.Float, 0x3f800000u, 0, 0x40000000u, 0),
            Words(C.ConstantKind.Float, 0x40800000u, 0, 0x40800000u, 0))));
        Assert.Contains("float r3_x_4 = ", text);
        Assert.Contains("float r3_z_5 = ", text);
    }

    [Fact]
    public void RepeatedSplitWriteDoesNotPromoteConflictingLane()
    {
        var text = Print(Write(Temp(3, 5, 4, 5), Call(Op.IMaxBits,
                Words(C.ConstantKind.Int, 2, 0, 40, 0), Words(C.ConstantKind.Int, 4, 0, 4, 0))),
            Write(Temp(3, 1, 4), Words(C.ConstantKind.Float, 0x3f800000u)));
        Assert.Contains("float r3_x_4 = asfloat(", text);
        Assert.Contains("int r3_z_5 = ", text);
        Assert.DoesNotContain("int r3_x_4 = ", text);
    }

    [Fact]
    public void EqualVersionsStillUseSingleTypedVector()
    {
        var text = Print(Write(Temp(3, 5, 4, 4), Call(Op.IMaxBits,
            Words(C.ConstantKind.Int, 2, 0, 40, 0), Words(C.ConstantKind.Int, 4, 0, 4, 0))));
        Assert.Contains("int2 r3_xz_4 = ", text);
        Assert.DoesNotContain("r3_x_4 = ", text);
    }
}
