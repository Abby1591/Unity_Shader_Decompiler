using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using UnityShaderDecompiler.Core.Optimizations;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;
using B = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.BinaryOperation;
using C = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.ConstantExpression;
using Op = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.IRIntrinsic;

namespace UnityShaderDecompiler.Tests;

public class RecoveryNumericDomainTests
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
    private static E Intrinsic(Op op, params E[] args)
    {
        var e = new E.IntrinsicExpression { Intrinsic = op }; e.Arguments.AddRange(args); return e;
    }
    private static E Binary(B op, E a, E b, bool floating = false) => new E.BinaryExpression
        { Operation = op, Left = a, Right = b, FloatOperands = floating };
    private static HlslAssignmentStatement Write(uint index, E e, byte mask = 1, int version = 1)
        => new() { Destination = Temp(index, mask, version), Expression = e };
    private static string Print(params HlslStatementNode[] statements)
    {
        var shader = new HlslShaderNode { Name = "Test/NumericDomain" };
        var sub = new HlslSubShaderNode(); shader.SubShaders.Add(sub);
        var fn = new HlslFunctionNode { Name = "frag", Stage = HlslShaderStage.Fragment };
        fn.Statements.Statements.AddRange(statements);
        sub.Passes.Add(new HlslPassNode { FragmentFunction = fn });
        return HlslPrettyPrinter.Print(shader, fuseTemps: false);
    }
    private static E Parse(params uint[] instruction)
    {
        uint[] words = new uint[] { 0x00000050, (uint)instruction.Length + 2 }.Concat(instruction).ToArray();
        byte[] bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        var parser = new ShdrParser(); parser.Parse(bytes);
        Assert.Empty(parser.Warnings);
        return Assert.IsType<IRStatement.IRAssignment>(Assert.Single(new IRBuilder().Build(parser, true).Statements)).Expression;
    }
    private static IRBlock Block(E e)
    {
        var block = new IRBlock { Id = 0 };
        block.Statements.Add(new IRStatement.IRAssignment { Destination = Temp(9), Expression = e });
        return block;
    }
    private static E Result(IRBlock block) => Assert.IsType<IRStatement.IRAssignment>(Assert.Single(block.Statements)).Expression;

    [Fact]
    public void OriginalMilkMulKeepsFloatDomainThroughRewriter()
    {
        // Milk PS162 DWORD 3608 (real instruction, not a synthetic opcode).
        var e = Assert.IsType<E.BinaryExpression>(Parse(0x7000038u, 0x100082u, 0x11u,
            0x10003au, 0x11u, 0x10002au, 0x12u));
        Assert.Equal(B.Multiply, e.Operation);
        Assert.True(e.FloatOperands);
        Assert.True(Assert.IsType<E.BinaryExpression>(IRExpressionRewriter.Rewrite(e, x => x)).FloatOperands);
    }

    [Fact]
    public void OriginalMilkPhiConsumerUsesFloatDomain()
    {
        // PS162 DWORD 2797, ADD after the merge.
        var e = Assert.IsType<E.BinaryExpression>(Parse(0x7000000u, 0x100082u, 0xbu,
            0x10003au, 0xbu, 0x10000au, 0xcu));
        Assert.Equal(B.Add, e.Operation);
        Assert.True(e.FloatOperands);
    }

    [Fact]
    public void OriginalMilkAndKeepsMaskBits()
    {
        // PS162 DWORD 3558.
        var e = Assert.IsType<E.BinaryExpression>(Parse(0x7000001u, 0x100042u, 0x12u,
            0x10002au, 0x12u, 0x4001u, 0x3f800000u));
        Assert.Equal(B.BitwiseAnd, e.Operation);
        Assert.False(e.FloatOperands);
        Assert.Equal(0x3f800000u, Assert.Single(Assert.IsType<C>(e.Right).RawValues));
    }

    [Fact]
    public void FloatMultiplyReinterpretsWordWhileUtofConvertsNumerically()
    {
        var mask = Binary(B.BitwiseAnd, Read(0), UInt(0x3f800000u));
        string text = Print(Write(0, UInt(0xffffffffu)), Write(1, mask),
            Write(2, Raw(0x3f000000u)), Write(3, Binary(B.Multiply, Read(2), Read(1), true)),
            Write(4, Intrinsic(Op.UnsignedToFloat, Read(1))));
        Assert.Contains("uint r1_x_1 = (r0_x_1 & 1065353216u);", text);
        Assert.Contains("float r3_x_1 = (r2_x_1 * asfloat(r1_x_1));", text);
        Assert.Contains("float r4_x_1 = (float)(r1_x_1);", text);
    }

    [Fact]
    public void FloatMadAndIntrinsicUseRawWordView()
    {
        var min = new E.IntrinsicExpression { Intrinsic = Op.Min, FloatOperands = true };
        min.Arguments.AddRange([Read(0), Raw(0x3f000000u)]);
        string text = Print(Write(0, UInt(0x3f800000u)),
            Write(1, new E.FusedMultiplyAddExpression { FloatOperands = true, A = Read(0), B = Raw(0x3f000000u), C = Raw(0) }),
            Write(2, min));
        Assert.Contains("mad(asfloat(r0_x_1), 0.5, 0)", text);
        Assert.Contains("min(asfloat(r0_x_1), 0.5)", text);
        Assert.True(Assert.IsType<E.IntrinsicExpression>(IRExpressionRewriter.Rewrite(min, x => x)).FloatOperands);
    }

    [Fact]
    public void FloatConstantFoldingUsesRawBitsNotIntegerArithmetic()
    {
        var block = Block(Binary(B.Multiply, UInt(0x3f800000u), UInt(0x3f000000u), true));
        Assert.True(IRConstantFolding.Run([block]));
        var result = Assert.IsType<C>(Result(block));
        Assert.Equal(C.ConstantKind.Float, result.Kind);
        Assert.Equal(0x3f000000u, Assert.Single(result.RawValues));
    }

    [Fact]
    public void FloatMultiplyCannotBecomeIntegerShiftFromPropagatedWord()
    {
        var block = Block(Binary(B.Multiply, Read(0), UInt(2), true));
        Assert.False(IRStrengthReduction.Run([block]));
        Assert.Equal(B.Multiply, Assert.IsType<E.BinaryExpression>(Result(block)).Operation);
        var identity = Block(Binary(B.Multiply, Read(0), UInt(1), true));
        Assert.False(IRAlgebraicSimplification.Run([identity]));
    }

    [Fact]
    public void StrengthReductionPreservesFloatDomain()
    {
        var block = Block(Binary(B.Multiply, Read(0), Raw(0x40000000u), true));
        Assert.True(IRStrengthReduction.Run([block]));
        var result = Assert.IsType<E.BinaryExpression>(Result(block));
        Assert.Equal(B.Add, result.Operation);
        Assert.True(result.FloatOperands);
    }

    [Fact]
    public void OriginalMilkDp3AritySurvivesRewriter()
    {
        // VS2 DWORD 247.
        var e = Assert.IsType<E.DotProductExpression>(Parse(0x7000010u, 0x100082u, 0u,
            0x100246u, 3u, 0x100246u, 3u));
        Assert.Equal(3, e.Components);
        Assert.Equal(3, Assert.IsType<E.DotProductExpression>(IRExpressionRewriter.Rewrite(e, x => x)).Components);
    }

    [Theory]
    [InlineData(2, ".xy")]
    [InlineData(3, ".xyz")]
    [InlineData(4, "")]
    public void DotUsesOpcodeWidthWithoutRemovingRepeatedLanes(int n, string suffix)
    {
        var reg = Temp(0, 7); reg.ComponentMode = Operand.OperandComponentMode.Swizzle;
        reg.Swizzle = 0x06; // z,y,x,x (the duplicate x is intentional in dp4)
        var v = new E.RegisterExpression { Register = reg };
        string text = Print(Write(0, Raw(0x3f800000u, 0x40000000u, 0x40400000u), 7),
            Write(1, new E.DotProductExpression { Left = v, Right = v, Components = n }));
        string operand = n == 4 ? "r0_xyz_1.zyxx" : $"(r0_xyz_1.zyxx){suffix}";
        Assert.Contains($"dot({operand}, {operand})", text);
    }

    [Fact]
    public void NormalizeRecognitionCannotWidenDp3()
    {
        var reg = Temp(0, 7); reg.ComponentMode = Operand.OperandComponentMode.Swizzle; reg.Swizzle = 0x24; // xyzx
        var v = new E.RegisterExpression { Register = reg };
        var dot = new E.DotProductExpression { Left = v, Right = v, Components = 3 };
        var block = Block(Binary(B.Multiply, v, Intrinsic(Op.Rsqrt, dot), true));
        IRVectorPatternRecognition.Run([block]);
        Assert.IsType<E.BinaryExpression>(Result(block));
    }

    [Fact]
    public void PhiEdgeFromIntegerWordIntoFloatStorageIsABitcast()
    {
        var yes = new HlslBlockStatement(); var no = new HlslBlockStatement();
        yes.Statements.Add(Write(2, Read(0))); no.Statements.Add(Write(2, Raw(0)));
        string text = Print(Write(0, UInt(0x3f000000u)),
            new HlslIfStatement { Condition = Intrinsic(Op.TestWordNonZero, UInt(1)), Then = yes, Else = no },
            Write(3, Binary(B.Add, Raw(0x3f800000u), Read(2), true)));
        Assert.Contains("float r2_x_1;", text);
        Assert.Contains("r2_x_1 = asfloat(r0_x_1);", text);
        Assert.Contains("r2_x_1 = 0;", text);
    }

    [Fact]
    public void SplitMixedRegisterCopyUsesActualTypeOfSelectedLane()
    {
        var dest = Temp(2, 3); dest.SsaVersion[1] = 2;
        string text = Print(Write(0, UInt(0x3f000000u)), Write(0, Raw(0x40000000u), 2),
            new HlslAssignmentStatement { Destination = dest, Expression = Read(0, 3) });
        Assert.Contains("float r2_x_1 = asfloat(r0_x_1);", text);
        Assert.Contains("float r2_y_2 = r0_y_1;", text);
    }
}
