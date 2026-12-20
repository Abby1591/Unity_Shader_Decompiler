using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using UnityShaderDecompiler.Core.Optimizations;
using Expr = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;
using Op = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.IRIntrinsic;
using Constant = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.ConstantExpression;
using Mod = UnityShaderDecompiler.Core.DXBC.Instructions.ShdrParser.OperandModifier;

namespace UnityShaderDecompiler.Tests;

public class RecoveryTypedModifierTests
{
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
    private static Expr Literal(Constant.ConstantKind kind, params uint[] bits) => new Constant { Kind = kind, RawValues = bits };
    private static HlslAssignmentStatement Write(uint index, Expr e, byte mask = 1) => new()
        { Destination = Temp(index, mask), Expression = e };
    private static string Print(params HlslStatementNode[] statements)
    {
        var shader = new HlslShaderNode { Name = "Test/TypedModifiers" };
        var sub = new HlslSubShaderNode(); shader.SubShaders.Add(sub);
        var fn = new HlslFunctionNode { Name = "frag", Stage = HlslShaderStage.Fragment };
        fn.Statements.Statements.AddRange(statements);
        sub.Passes.Add(new HlslPassNode { FragmentFunction = fn });
        return HlslPrettyPrinter.Print(shader, fuseTemps: false);
    }
    private static Expr Build(Opcode opcode, Operand source)
    {
        var i = new Instruction { Opcode = opcode };
        i.Operands.Add(new Operand { RegisterType = RegisterType.Temp, Mask = 1 });
        i.Operands.Add(source);
        var parser = new ShdrParser(); parser.Instructions.Add(i);
        return Assert.IsType<IRStatement.IRAssignment>(Assert.Single(new IRBuilder().Build(parser, true).Statements)).Expression;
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
    [Fact]
    public void ActualVoxelizeIaddKeepsNegationInIntegerDomain()
    {
        // Four identical instructions in the original four fragment programs.
        var a = Assert.IsType<IRStatement.IRAssignment>(Assert.Single(Parse(0x0800001e, 0x00100072,
            0, 0x00100386, 0, 0x80100246, 0x00000041, 4).Statements));
        var add = Assert.IsType<Expr.IntrinsicExpression>(a.Expression);
        Assert.Equal(Op.IAddBits, add.Intrinsic);
        var neg = Assert.IsType<Expr.IntrinsicExpression>(add.Arguments[1]);
        Assert.Equal(Op.INegBits, neg.Intrinsic);
        var reg = Assert.IsType<Expr.RegisterExpression>(neg.Arguments[0]).Register;
        Assert.Equal(4u, reg.Index);
        Assert.Equal(Mod.None, reg.Modifier);
        Assert.Equal(Op.INegBits, Assert.IsType<Expr.IntrinsicExpression>(IRExpressionRewriter.Rewrite(neg, e => e)).Intrinsic);
    }
    [Theory]
    [InlineData(Opcode.Itof, Op.SignedToFloat, Op.INegBits)]
    [InlineData(Opcode.Utof, Op.UnsignedToFloat, Op.UNegBits)]
    [InlineData(Opcode.Ftoi, Op.FloatToSigned, Op.FloatNegBits)]
    public void ConversionUsesSourceDomain(Opcode opcode, Op outer, Op inner)
    {
        var e = Assert.IsType<Expr.IntrinsicExpression>(Build(opcode,
            new Operand { RegisterType = RegisterType.Temp, Mask = 1, Modifier = Mod.Neg }));
        Assert.Equal(outer, e.Intrinsic);
        Assert.Equal(inner, Assert.IsType<Expr.IntrinsicExpression>(e.Arguments[0]).Intrinsic);
    }
    [Fact]
    public void FloatAbsNegIsAbsThenNeg()
    {
        var e = Assert.IsType<Expr.IntrinsicExpression>(Build(Opcode.Ftoi,
            new Operand { RegisterType = RegisterType.Temp, Mask = 1, Modifier = Mod.AbsNeg }));
        var neg = Assert.IsType<Expr.IntrinsicExpression>(e.Arguments[0]);
        Assert.Equal(Op.FloatNegBits, neg.Intrinsic);
        Assert.Equal(Op.FloatAbsBits, Assert.IsType<Expr.IntrinsicExpression>(neg.Arguments[0]).Intrinsic);
    }
    [Theory]
    [InlineData(Opcode.Itof, Mod.Neg, 1u, 0xffffffffu)]
    [InlineData(Opcode.Itof, Mod.Neg, 0x80000000u, 0x80000000u)]
    [InlineData(Opcode.Utof, Mod.Neg, 1u, 0xffffffffu)]
    [InlineData(Opcode.Ftoi, Mod.Neg, 0u, 0x80000000u)]
    [InlineData(Opcode.Ftoi, Mod.Abs, 0xbf800000u, 0x3f800000u)]
    [InlineData(Opcode.Ftoi, Mod.AbsNeg, 0x3f800000u, 0xbf800000u)]
    public void ImmediateModifierUsesRawBitsWithoutMutatingParser(Opcode opcode, Mod modifier, uint bits, uint expected)
    {
        uint[] original = [bits];
        var e = Assert.IsType<Expr.IntrinsicExpression>(Build(opcode, new Operand
            { RegisterType = RegisterType.Immediate32, Immediate32Values = original, Modifier = modifier }));
        Assert.Equal(expected, Assert.Single(Assert.IsType<Constant>(e.Arguments[0]).RawValues));
        Assert.Equal(bits, original[0]);
    }
    [Fact]
    public void InvalidIntegerAbsoluteValueIsRejected()
    {
        Assert.Throws<InvalidDataException>(() => Build(Opcode.Itof,
            new Operand { RegisterType = RegisterType.Temp, Mask = 1, Modifier = Mod.Abs }));
    }
    [Fact]
    public void NegationOfFloatBackedIntegerReinterpretsBeforeNegating()
    {
        string text = Print(Write(0, Literal(Constant.ConstantKind.Float, 1u)),
            Write(1, Intrinsic(Op.IAddBits, Literal(Constant.ConstantKind.Int, 3u), Intrinsic(Op.INegBits, Read(0)))));
        Assert.Contains("int r1_x_1 = (3 + (-asint(r0_x_1)));", text);
        Assert.DoesNotContain("asint(-r0_x_1)", text);
    }
    [Fact]
    public void NativeIntegerNegationDoesNotRoundTripThroughFloat()
    {
        string text = Print(Write(0, Literal(Constant.ConstantKind.Int, 1u)), Write(1, Intrinsic(Op.INegBits, Read(0))));
        Assert.Contains("int r1_x_1 = (-r0_x_1);", text);
    }
    [Fact]
    public void UnsignedNegationWrapsModulo32Bits()
    {
        string text = Print(Write(0, Literal(Constant.ConstantKind.UInt, 1u)), Write(1, Intrinsic(Op.UNegBits, Read(0))));
        Assert.Contains("uint r1_x_1 = (0u - r0_x_1);", text);
    }
    [Fact]
    public void FloatNegationReinterpretsIntegerStorageAsFloat()
    {
        string text = Print(Write(0, Literal(Constant.ConstantKind.UInt, 0x3f800000u)), Write(1, Intrinsic(Op.FloatNegBits, Read(0))));
        Assert.Contains("float r1_x_1 = (-asfloat(r0_x_1));", text);
    }
    [Fact]
    public void VectorIntegerModifierPreservesVectorWidth()
    {
        string text = Print(Write(0, Literal(Constant.ConstantKind.Float, 1u, 2u, 3u), 7),
            Write(1, Intrinsic(Op.INegBits, Read(0, 7)), 7));
        Assert.Contains("int3 r1_xyz_1 = (-asint(r0_xyz_1));", text);
    }
}
