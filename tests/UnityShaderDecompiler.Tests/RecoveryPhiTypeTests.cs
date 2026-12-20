using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;
using Op = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.IRIntrinsic;
using C = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.ConstantExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoveryPhiTypeTests
{
    private static IRRegister Temp(uint index, byte mask = 1, int version = 1)
    {
        var r = new IRRegister { RegisterType = RegisterType.Temp, Index = index,
            Mask = mask, ComponentMode = Operand.OperandComponentMode.Mask };
        for (int c = 0; c < 4; c++) if ((mask & (1 << c)) != 0) r.SsaVersion[c] = version;
        return r;
    }
    private static E Read(uint index, byte mask = 1, int version = 1) => new E.RegisterExpression { Register = Temp(index, mask, version) };
    private static E Raw(params uint[] words) => new C { Kind = C.ConstantKind.Float, RawValues = words };
    private static E UInt(params uint[] words) => new C { Kind = C.ConstantKind.UInt, RawValues = words };
    private static E Int(params uint[] words) => new C { Kind = C.ConstantKind.Int, RawValues = words };
    private static E Intrinsic(Op op, params E[] args)
    {
        var e = new E.IntrinsicExpression { Intrinsic = op }; e.Arguments.AddRange(args); return e;
    }
    private static E Slice(E e, params int[] components) => new E.SwizzleExpression { Value = e, Components = components.ToList() };
    private static HlslAssignmentStatement Write(uint index, E e, byte mask = 1, int version = 1)
        => new() { Destination = Temp(index, mask, version), Expression = e };
    private static HlslIfStatement Branch(HlslAssignmentStatement a, HlslAssignmentStatement b)
    {
        var yes = new HlslBlockStatement(); yes.Statements.Add(a);
        var no = new HlslBlockStatement(); no.Statements.Add(b);
        return new HlslIfStatement { Condition = Intrinsic(Op.TestWordNonZero, UInt(1)), Then = yes, Else = no };
    }
    private static string Print(bool fuse, params HlslStatementNode[] statements)
    {
        var shader = new HlslShaderNode { Name = "Test/RecoveryPhiTypes" };
        var sub = new HlslSubShaderNode(); shader.SubShaders.Add(sub);
        var fn = new HlslFunctionNode { Name = "vert", Stage = HlslShaderStage.Vertex };
        fn.Statements.Statements.AddRange(statements);
        sub.Passes.Add(new HlslPassNode { VertexFunction = fn });
        return HlslPrettyPrinter.Print(shader, fuseTemps: fuse);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VoxelOffsetMergeKeepsLiteralWordsThroughSelectAndSwizzle(bool fuse)
    {
        // Shape of VoxelizeShader's r4_xyz_4: both arms write the same
        // three lanes, one with MOV and the other with MOVC, then IADD and INEG.
        var select = Intrinsic(Op.SelectWord, UInt(0xffffffffu, 0xffffffffu, 0xffffffffu, 0xffffffffu),
            Raw(1, 0, 0, 0), Raw(0, 0, 1, 0));
        var text = Print(fuse,
            Branch(Write(4, Slice(Raw(0, 1, 0, 0), 0, 1, 2), 7, 4), Write(4, Slice(select, 0, 1, 2), 7, 4)),
            Write(5, Intrinsic(Op.IAddBits, Int(5, 6, 7), Read(4, 7, 4)), 7),
            Write(6, Intrinsic(Op.INegBits, Read(4, 7, 4)), 7));
        Assert.Contains("int3 r4_xyz_4;", text);
        Assert.Contains("int4(0, 1, 0, 0)", text);
        Assert.Contains("int4(1, 0, 0, 0)", text);
        Assert.Contains("int4(0, 0, 1, 0)", text);
        Assert.DoesNotContain("asfloat(0x00000001u)", text);
        Assert.DoesNotContain("asint(r4_xyz_4)", text);
        Assert.Contains("(-r4_xyz_4)", text);
    }

    [Fact]
    public void UnsignedOnlyConsumerChoosesUnsignedStorage()
    {
        var text = Print(false, Branch(Write(0, Raw(0xffffffffu)), Write(0, Raw(1))),
            Write(1, new E.BinaryExpression { Operation = E.BinaryOperation.UnsignedDivide, Left = Read(0), Right = UInt(3) }));
        Assert.Contains("uint r0_x_1;", text);
        Assert.Contains("r0_x_1 = 4294967295u;", text);
        Assert.Contains("r0_x_1 = 1u;", text);
        Assert.Contains("r0_x_1 / 3u", text);
    }

    [Fact]
    public void SignedAndUnsignedReadsShareRawBits()
    {
        var text = Print(false, Branch(Write(0, Raw(0xffffffffu)), Write(0, Raw(1))),
            Write(1, Intrinsic(Op.INegBits, Read(0))), Write(2, Intrinsic(Op.UnsignedToFloat, Read(0))));
        Assert.Contains("int r0_x_1;", text);
        Assert.Contains("r0_x_1 = -1;", text);
        Assert.Contains("asuint(r0_x_1)", text);
    }

    [Fact]
    public void UntypedFloatArithmeticVetoesPromotion()
    {
        var text = Print(false, Branch(Write(0, Raw(0x3f800000)), Write(0, Raw(1))),
            Write(1, Intrinsic(Op.INegBits, Read(0))),
            Write(2, new E.BinaryExpression { Operation = E.BinaryOperation.Add, Left = Read(0), Right = Raw(0x3f800000) }));
        Assert.Contains("float r0_x_1;", text);
        Assert.Contains("asfloat(0x00000001u)", text);
    }

    [Fact]
    public void ExplicitFloatBitViewRemainsBitcastAfterPromotion()
    {
        var text = Print(false, Branch(Write(0, Raw(0x3f800000)), Write(0, Raw(1))),
            Write(1, Intrinsic(Op.INegBits, Read(0))), Write(2, Intrinsic(Op.FloatNegBits, Read(0))));
        Assert.Contains("int r0_x_1;", text);
        Assert.Contains("(-asfloat(r0_x_1))", text);
    }

    [Fact]
    public void MixedLaneReadVetoesPromotion()
    {
        var text = Print(false, Branch(Write(0, Raw(0)), Write(0, Raw(1))),
            Write(0, Raw(0x3f800000), 2), Write(1, Intrinsic(Op.INegBits, Read(0, 3)), 3));
        Assert.Contains("float r0_x_1;", text);
        Assert.DoesNotContain("int r0_x_1;", text);
    }

    [Fact]
    public void ExplicitIntegerBranchValuesCanMerge()
    {
        var text = Print(false, Branch(Write(0, Int(7)), Write(0, Int(9))),
            Write(1, Intrinsic(Op.INegBits, Read(0))));
        Assert.Contains("int r0_x_1;", text);
        Assert.Contains("r0_x_1 = 7;", text);
        Assert.Contains("r0_x_1 = 9;", text);
    }

    [Fact]
    public void IntegerConsumerOfInlineRawSelectionKeepsBits()
    {
        var selection = Intrinsic(Op.SelectWord, UInt(1), Raw(1), Raw(0));
        var text = Print(false, Write(0, Intrinsic(Op.IAddBits, selection, Int(2))));
        Assert.DoesNotContain("asfloat(0x00000001u)", text);
        Assert.Contains("? 1 : 0", text);
    }
}
