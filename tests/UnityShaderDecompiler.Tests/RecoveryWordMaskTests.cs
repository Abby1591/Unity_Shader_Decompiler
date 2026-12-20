using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using UnityShaderDecompiler.Core.Optimizations;
using Expr = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;
using Op = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.IRIntrinsic;

namespace UnityShaderDecompiler.Tests;

public class RecoveryWordMaskTests
{
    private static Expr UInt(params uint[] words) => new Expr.ConstantExpression
        { Kind = Expr.ConstantExpression.ConstantKind.UInt, RawValues = words };
    private static Expr Float(params uint[] words) => new Expr.ConstantExpression
        { Kind = Expr.ConstantExpression.ConstantKind.Float, RawValues = words };
    private static Expr Intrinsic(Op op, params Expr[] args)
    {
        var e = new Expr.IntrinsicExpression { Intrinsic = op };
        e.Arguments.AddRange(args);
        return e;
    }
    private static IRRegister Temp(uint index, byte mask = 1)
    {
        var r = new IRRegister { RegisterType = RegisterType.Temp, Index = index,
            Mask = mask, ComponentMode = Operand.OperandComponentMode.Mask };
        for (int c = 0; c < 4; c++) if ((mask & (1 << c)) != 0) r.SsaVersion[c] = 1;
        return r;
    }
    private static Expr Read(uint index, byte mask = 1) => new Expr.RegisterExpression { Register = Temp(index, mask) };
    private static HlslAssignmentStatement Write(uint index, Expr e, byte mask = 1) => new()
        { Destination = Temp(index, mask), Expression = e };
    private static string Print(params HlslStatementNode[] statements)
    {
        var shader = new HlslShaderNode { Name = "Test/WordMask" };
        var sub = new HlslSubShaderNode(); shader.SubShaders.Add(sub);
        var fn = new HlslFunctionNode { Name = "frag", Stage = HlslShaderStage.Fragment };
        fn.Statements.Statements.AddRange(statements);
        sub.Passes.Add(new HlslPassNode { FragmentFunction = fn });
        return HlslPrettyPrinter.Print(shader, fuseTemps: false);
    }
    private static IRProgram Parse(params uint[] instruction)
    {
        uint[] words = new uint[] { 0x00000050, (uint)instruction.Length + 2 }.Concat(instruction).ToArray();
        byte[] bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        var parser = new ShdrParser(); parser.Parse(bytes);
        Assert.Empty(parser.Warnings);
        return new IRBuilder().Build(parser, true);
    }
    [Theory]
    [InlineData(Opcode.Eq, Op.FloatEqualMask)]
    [InlineData(Opcode.Ne, Op.FloatNotEqualMask)]
    [InlineData(Opcode.GE, Op.FloatGreaterEqualMask)]
    [InlineData(Opcode.Lt, Op.FloatLessThanMask)]
    [InlineData(Opcode.IEq, Op.SignedEqualMask)]
    [InlineData(Opcode.INe, Op.SignedNotEqualMask)]
    [InlineData(Opcode.IGe, Op.SignedGreaterEqualMask)]
    [InlineData(Opcode.ILt, Op.SignedLessThanMask)]
    [InlineData(Opcode.Uge, Op.UnsignedGreaterEqualMask)]
    [InlineData(Opcode.Ult, Op.UnsignedLessThanMask)]
    public void ComparisonDomainSurvivesRewriter(Opcode opcode, Op expected)
    {
        var i = new Instruction { Opcode = opcode };
        i.Operands.Add(new Operand { RegisterType = RegisterType.Temp, Mask = 1 });
        i.Operands.Add(new Operand { RegisterType = RegisterType.Immediate32, Immediate32Values = [0x80000000u] });
        i.Operands.Add(new Operand { RegisterType = RegisterType.Immediate32, Immediate32Values = [0u] });
        var parser = new ShdrParser(); parser.Instructions.Add(i);
        var a = Assert.IsType<IRStatement.IRAssignment>(Assert.Single(new IRBuilder().Build(parser, true).Statements));
        var e = Assert.IsType<Expr.IntrinsicExpression>(IRExpressionRewriter.Rewrite(a.Expression, v => v));
        Assert.Equal(expected, e.Intrinsic);
        Assert.Equal(IRValueType.UInt, e.Type);
        Assert.Equal(2, e.Arguments.Count);
    }
    [Fact]
    public void RealVoxelizeInePreservesMask()
    {
        var a = Assert.IsType<IRStatement.IRAssignment>(Assert.Single(Parse(0x08000027, 0x00100022,
            0, 0x0010001a, 0, 0x0020800a, 0, 2).Statements));
        Assert.Equal(Op.SignedNotEqualMask, Assert.IsType<Expr.IntrinsicExpression>(a.Expression).Intrinsic);
    }
    [Theory]
    [InlineData(0x0304001fu, Op.TestWordNonZero)]
    [InlineData(0x0300001fu, Op.TestWordZero)]
    public void IfHonorsTokenTestFlag(uint token, Op op)
    {
        var a = Assert.IsType<IRStatement.IRIf>(Assert.Single(Parse(token, 0x0010001a, 0).Statements));
        Assert.Equal(op, Assert.IsType<Expr.IntrinsicExpression>(a.Condition).Intrinsic);
    }
    [Fact]
    public void RealVoxelizeDiscardUsesNonZeroWord()
    {
        var a = Assert.IsType<IRStatement.IRDiscard>(Assert.Single(Parse(0x0304000d, 0x0010002a, 0).Statements));
        Assert.Equal(Op.TestWordNonZero, Assert.IsType<Expr.IntrinsicExpression>(a.Condition).Intrinsic);
    }
    [Fact]
    public void RealVoxelizeMovcUsesWordSelect()
    {
        var a = Assert.IsType<IRStatement.IRAssignment>(Assert.Single(Parse(0x09000037, 0x001000c2, 0,
            0x00100556, 0, 0x00100ea6, 1, 0x00100ea6, 0).Statements));
        var select = Assert.IsType<Expr.IntrinsicExpression>(a.Expression);
        Assert.Equal(Op.SelectWord, select.Intrinsic);
        Assert.Equal(Op.TestWordNonZero, Assert.IsType<Expr.IntrinsicExpression>(select.Arguments[0]).Intrinsic);
    }
    [Fact]
    public void MaskIsStoredAsUnsignedWordAndAndRetainsBits()
    {
        string text = Print(Write(0, Intrinsic(Op.SignedEqualMask, UInt(1), UInt(1))),
            Write(1, new Expr.BinaryExpression { Operation = Expr.BinaryOperation.BitwiseAnd,
                Left = Read(0), Right = UInt(0x3f800000u) }));
        Assert.Contains("uint r0_x_1 = (0u - (uint)(1 == 1));", text);
        Assert.Contains("uint r1_x_1 = (r0_x_1 & ", text);
        Assert.DoesNotContain("asfloat(asint(r0_x_1)", text);
    }
    [Fact]
    public void VectorMaskUsesVectorCast()
    {
        string text = Print(Write(0, Intrinsic(Op.SignedEqualMask, UInt(1, 2, 3, 4), UInt(1)), 15));
        Assert.Contains("uint4 r0_xyzw_1 = (0u - (uint4)", text);
    }
    [Fact]
    public void NegativeZeroIsTestedAsRawNonzeroWord()
    {
        string text = Print(new HlslIfStatement { Condition = Intrinsic(Op.TestWordNonZero, Float(0x80000000u)) });
        Assert.Contains("!= 0u", text);
        Assert.DoesNotContain("-0 !=", text);
    }
    [Fact]
    public void SelectKeepsIntegerArmsAndTestsWord()
    {
        string text = Print(Write(0, Intrinsic(Op.SelectWord, Intrinsic(Op.TestWordNonZero, UInt(0xffffffffu)), UInt(3), UInt(5))));
        Assert.Contains("uint r0_x_1 =", text);
        Assert.Contains("? 3u : 5u", text);
        Assert.Contains("!= 0u", text);
    }
    [Fact]
    public void SelectMixedArmsUsesBitViewNotNumericConversion()
    {
        string text = Print(Write(0, UInt(1)), Write(1, Intrinsic(Op.SelectWord,
            Intrinsic(Op.TestWordZero, UInt(0)), Read(0), Float(0x3f800000u))));
        Assert.Contains("float r1_x_1 =", text);
        Assert.Contains("asfloat(r0_x_1)", text);
    }
    [Fact]
    public void VectorSelectEmitsOneTernaryPerLane()
    {
        string text = Print(Write(0, Intrinsic(Op.SelectWord, Intrinsic(Op.TestWordNonZero, UInt(0, 1)), UInt(3), UInt(5)), 3));
        Assert.Contains("uint2 r0_xy_1 = uint2(", text);
        Assert.Equal(2, text.Count(c => c == '?'));
    }
}
