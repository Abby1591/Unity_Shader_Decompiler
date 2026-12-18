using UnityShaderDecompiler.Core.DXBC.Chunks;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using Expr = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;
using Constant = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.ConstantExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoveryOperandTypeTests
{
    private static IRRegister Temp(uint index, byte mask = 1, int version = 1)
    {
        var r = new IRRegister { RegisterType = RegisterType.Temp, Index = index,
            Mask = mask, ComponentMode = Operand.OperandComponentMode.Mask };
        for (int c = 0; c < 4; c++) if ((mask & (1 << c)) != 0) r.SsaVersion[c] = version;
        return r;
    }
    private static Expr Read(IRRegister r) => new Expr.RegisterExpression { Register = r };
    private static Constant UInt(params uint[] values) => new() { Kind = Constant.ConstantKind.UInt, RawValues = values };
    private static Constant Float(uint bits = 0x3f800000u) => new() { RawValues = [bits] };
    private static Expr Divide(Expr left) => new Expr.BinaryExpression { Operation = Expr.BinaryOperation.UnsignedDivide, Left = left, Right = UInt(3) };
    private static HlslAssignmentStatement Write(IRRegister r, Expr e) => new() { Destination = r, Expression = e };

    private static string Print(params HlslStatementNode[] statements)
    {
        var shader = new HlslShaderNode { Name = "Test/RecoveryTypes" };
        var sub = new HlslSubShaderNode(); shader.SubShaders.Add(sub);
        var fn = new HlslFunctionNode { Name = "vert", Stage = HlslShaderStage.Vertex };
        fn.InputStruct = new HlslStructNode { Name = "appdata" };
        fn.InputStruct.Fields.Add(new HlslFieldNode { Name = "sv_Vertexid0", Semantic = "SV_VertexID", TypeHint = "uint" });
        fn.InputElementsByRegister[0] = [new SignatureElement { Register = 0, Mask = 1, ComponentType = 1, SemanticName = "SV_VertexID" }];
        fn.Statements.Statements.AddRange(statements);
        sub.Passes.Add(new HlslPassNode { VertexFunction = fn });
        return HlslPrettyPrinter.Print(shader, fuseTemps: false);
    }

    private static Expr Intrinsic(Expr.IRIntrinsic opcode, params Expr[] args)
    {
        var e = new Expr.IntrinsicExpression { Intrinsic = opcode };
        e.Arguments.AddRange(args);
        return e;
    }

    [Theory]
    [InlineData(Opcode.IAdd, Expr.IRIntrinsic.IAddBits, 2)]
    [InlineData(Opcode.IMad, Expr.IRIntrinsic.IMadBits, 3)]
    [InlineData(Opcode.UMad, Expr.IRIntrinsic.UMadBits, 3)]
    [InlineData(Opcode.Itof, Expr.IRIntrinsic.SignedToFloat, 1)]
    [InlineData(Opcode.Utof, Expr.IRIntrinsic.UnsignedToFloat, 1)]
    [InlineData(Opcode.Ftoi, Expr.IRIntrinsic.FloatToSigned, 1)]
    [InlineData(Opcode.Ftou, Expr.IRIntrinsic.FloatToUnsigned, 1)]
    public void BuilderKeepsOpcodeDomain(Opcode opcode, Expr.IRIntrinsic expected, int count)
    {
        var inst = new Instruction { Opcode = opcode };
        inst.Operands.Add(new Operand { RegisterType = RegisterType.Temp, Mask = 1 });
        for (int i = 0; i < count; i++) inst.Operands.Add(new Operand { RegisterType = RegisterType.Immediate32, Immediate32Values = [1u] });
        var parser = new ShdrParser(); parser.Instructions.Add(inst);
        var statement = Assert.IsType<IRStatement.IRAssignment>(Assert.Single(new IRBuilder().Build(parser, true).Statements));
        var expr = Assert.IsType<Expr.IntrinsicExpression>(statement.Expression);
        Assert.Equal(expected, expr.Intrinsic);
        Assert.Equal(count, expr.Arguments.Count);
    }

    [Fact]
    public void SignedMadDoesNotEmitFloatMad()
    {
        string text = Print(Write(Temp(0), Float(3u)),
            Write(Temp(1), Intrinsic(Expr.IRIntrinsic.IMadBits, Read(Temp(0)), UInt(2), UInt(1))));
        Assert.Contains("int r1_x_1 = ((asint(r0_x_1) * 2) + 1);", text);
        Assert.DoesNotContain("mad(", text);
    }

    [Fact]
    public void SignedToFloatIsNumericAfterReadingBits()
    {
        string text = Print(Write(Temp(0), Float(0xffffffffu)),
            Write(Temp(1), Intrinsic(Expr.IRIntrinsic.SignedToFloat, Read(Temp(0)))));
        Assert.Contains("float r1_x_1 = (float)(asint(r0_x_1));", text);
    }

    [Fact]
    public void FloatToSignedReadsFloatBitsFromIntegerBackedRegister()
    {
        string text = Print(Write(Temp(0), UInt(0x3f800000u)),
            Write(Temp(1), Intrinsic(Expr.IRIntrinsic.FloatToSigned, Read(Temp(0)))));
        Assert.Contains("int r1_x_1 = (int)(asfloat(r0_x_1));", text);
    }

    [Fact]
    public void UnsignedMadKeepsNativeUnsignedOperands()
    {
        string text = Print(Write(Temp(0), UInt(3)),
            Write(Temp(1), Intrinsic(Expr.IRIntrinsic.UMadBits, Read(Temp(0)), UInt(2), UInt(1))));
        Assert.Contains("uint r1_x_1 = ((r0_x_1 * 2u) + 1u);", text);
    }
    [Fact]
    public void FloatingMadStillHasItsOwnNode()
    {
        var inst = new Instruction { Opcode = Opcode.Mad };
        inst.Operands.Add(new Operand { RegisterType = RegisterType.Temp, Mask = 1 });
        for (int i = 0; i < 3; i++) inst.Operands.Add(new Operand { RegisterType = RegisterType.Immediate32, Immediate32Values = [0x3f800000u] });
        var parser = new ShdrParser(); parser.Instructions.Add(inst);
        var assignment = Assert.IsType<IRStatement.IRAssignment>(Assert.Single(new IRBuilder().Build(parser, true).Statements));
        Assert.IsType<Expr.FusedMultiplyAddExpression>(assignment.Expression);
    }

    [Theory]
    [InlineData(Opcode.IMul, Expr.IRIntrinsic.IMulBits, true)]
    [InlineData(Opcode.UMul, Expr.IRIntrinsic.UMulBits, false)]
    public void MultiplyUsesBothSourceOperandsAndCorrectLowDestination(Opcode opcode, Expr.IRIntrinsic expected, bool signed)
    {
        var inst = new Instruction { Opcode = opcode };
        inst.Operands.Add(new Operand { RegisterType = RegisterType.Null });
        inst.Operands.Add(new Operand { RegisterType = RegisterType.Temp, Mask = 1 });
        inst.Operands.Add(new Operand { RegisterType = RegisterType.Immediate32, Immediate32Values = [3u] });
        inst.Operands.Add(new Operand { RegisterType = RegisterType.Immediate32, Immediate32Values = [5u] });
        var parser = new ShdrParser(); parser.Instructions.Add(inst);
        var multi = Assert.IsType<IRStatement.IRMultiAssignment>(Assert.Single(new IRBuilder().Build(parser, true).Statements));
        Assert.Null(multi.Destinations[0]);
        Assert.NotNull(multi.Destinations[1]);
        Assert.Equal(signed, Assert.IsType<Expr.MultiplyHighExpression>(multi.Expressions[0]).Signed);
        var low = Assert.IsType<Expr.IntrinsicExpression>(multi.Expressions[1]);
        Assert.Equal(expected, low.Intrinsic);
        Assert.Equal(3u, Assert.Single(Assert.IsType<Constant>(low.Arguments[0]).RawValues));
        Assert.Equal(5u, Assert.Single(Assert.IsType<Constant>(low.Arguments[1]).RawValues));
    }

    [Fact]
    public void GenericIrRewriterPreservesIntegerOpcode()
    {
        var expr = Intrinsic(Expr.IRIntrinsic.IMadBits, UInt(1), UInt(2), UInt(3));
        var rewritten = UnityShaderDecompiler.Core.Optimizations.IRExpressionRewriter.Rewrite(expr, e => e);
        Assert.Equal(Expr.IRIntrinsic.IMadBits, Assert.IsType<Expr.IntrinsicExpression>(rewritten).Intrinsic);
    }
}
