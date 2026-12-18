using UnityShaderDecompiler.Core.DXBC.Chunks;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using Expr = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;
using Constant = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.ConstantExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoveryRegisterTypeTests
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

    [Fact]
    public void DivisionAndCopiesKeepNativeUnsignedType()
    {
        var input = new IRRegister { RegisterType = RegisterType.Input, Index = 0,
            Mask = 1, ComponentMode = Operand.OperandComponentMode.Mask };
        string text = Print(Write(Temp(0), Divide(Read(input))), Write(Temp(1), Read(Temp(0))),
            Write(Temp(2), Divide(Read(Temp(1)))));
        Assert.Contains("uint r0_x_1 = (", text);
        Assert.Contains(" / 3u);", text);
        Assert.Contains("uint r1_x_1 = r0_x_1;", text);
        Assert.Contains("uint r2_x_1 = (r1_x_1 / 3u);", text);
        Assert.DoesNotContain("asuint(r1_x_1)", text);
    }

    [Fact]
    public void ExplicitSignedConversionAndCopyKeepIntType()
    {
        var cast = new Expr.IntrinsicExpression { Intrinsic = Expr.IRIntrinsic.CastInt };
        cast.Arguments.Add(Float());
        string text = Print(Write(Temp(0), cast), Write(Temp(1), Read(Temp(0))));
        Assert.Contains("int r0_x_1 = ", text);
        Assert.Contains("int r1_x_1 = r0_x_1;", text);
    }

    [Fact]
    public void ReusedRegisterHasIndependentVersionTypes()
    {
        string text = Print(Write(Temp(0), UInt(42)), Write(Temp(0, version: 2), Float()),
            Write(Temp(1), Read(Temp(0))), Write(Temp(2), Read(Temp(0, version: 2))));
        Assert.Contains("uint r0_x_1 = 42u;", text);
        Assert.Contains("float r0_x_2 = 1;", text);
        Assert.Contains("uint r1_x_1 = r0_x_1;", text);
        Assert.Contains("float r2_x_1 = r0_x_2;", text);
    }

    [Fact]
    public void SplitUnsignedLanesUseAnUnsignedConstructor()
    {
        string text = Print(Write(Temp(0, 1), UInt(1)), Write(Temp(0, 2), UInt(2)),
            Write(Temp(1, 3), Read(Temp(0, 3))));
        Assert.Contains("uint2 r1_xy_1 = uint2(r0_x_1, r0_y_1);", text);
    }

    [Fact]
    public void MixedLanesPreserveIntegerWordInLegacyFloatView()
    {
        string text = Print(Write(Temp(0, 1), UInt(1)), Write(Temp(0, 2), Float()),
            Write(Temp(1, 3), Read(Temp(0, 3))));
        Assert.Contains("float2 r1_xy_1 = float2(asfloat(r0_x_1), r0_y_1);", text);
    }

    [Fact]
    public void ConflictingBranchWritesAreNotPromoted()
    {
        var thenBlock = new HlslBlockStatement(); thenBlock.Statements.Add(Write(Temp(0), UInt(2)));
        var elseBlock = new HlslBlockStatement(); elseBlock.Statements.Add(Write(Temp(0), Float()));
        string text = Print(new HlslIfStatement { Condition = Float(), Then = thenBlock, Else = elseBlock },
            Write(Temp(1), Read(Temp(0))));
        Assert.Contains("float r0_x_1;", text);
        Assert.Contains("r0_x_1 = asfloat(2u);", text);
        Assert.DoesNotContain("uint r0_x_1", text);
        Assert.Contains("float r1_x_1 = r0_x_1;", text);
    }

    [Fact]
    public void GenericArithmeticIsNotGuessedFromOperands()
    {
        var expr = new Expr.BinaryExpression { Operation = Expr.BinaryOperation.Add, Left = UInt(1), Right = UInt(2) };
        string text = Print(Write(Temp(0), expr));
        Assert.Contains("float r0_x_1 = ", text);
    }
}
