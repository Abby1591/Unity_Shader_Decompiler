using UnityShaderDecompiler.Core.Analysis;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using S = UnityShaderDecompiler.Core.DXBC.IR.IRStatement;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoveryNestedPhiTests
{
    private static IRRegister Temp(int version, uint index = 0)
    {
        var r = new IRRegister { RegisterType = RegisterType.Temp, Index = index,
            Mask = 1, Component = 0, ComponentMode = Operand.OperandComponentMode.Select1 };
        r.SsaVersion[0] = version;
        return r;
    }

    private static E Read(int version) => new E.RegisterExpression { Register = Temp(version) };
    private static E Literal(uint bits) => new E.ConstantExpression
    { Kind = E.ConstantExpression.ConstantKind.Float, RawValues = [bits] };
    private static S.IRAssignment Write(int version, uint bits) => new()
    { Destination = Temp(version), Expression = Literal(bits) };
    private static S.IRIf Branch() => new() { Condition = new E.IntrinsicExpression
    { Intrinsic = E.IRIntrinsic.TestWordNonZero, Arguments = { new E.ConstantExpression
        { Kind = E.ConstantExpression.ConstantKind.UInt, RawValues = [1u] } } } };

    private static void AddPhi(IRBlock join, int destination, Func<IRBlock, int> incoming)
    {
        var phi = new S.IRPhi { Destination = Temp(destination) };
        foreach (var pred in join.Predecessors)
            phi.Operands.Add(Temp(incoming(pred)));
        join.Statements.Insert(0, phi);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OuterMergeCopyExecutesAfterBothInnerArms(bool nestedInThen)
    {
        var program = new IRProgram();
        var inner = new S.IREndIf();
        var outer = new S.IREndIf();
        var innerTrue = Write(1, 0x3f800000u);
        var innerFalse = Write(2, 0x40000000u);
        var other = Write(4, 0x40400000u);
        S[] nested = [Branch(), innerTrue, new S.IRElse(), innerFalse, inner];
        program.Statements.Add(Branch());
        if (nestedInThen) program.Statements.AddRange(nested);
        else program.Statements.Add(other);
        program.Statements.Add(new S.IRElse());
        if (nestedInThen) program.Statements.Add(other);
        else program.Statements.AddRange(nested);
        program.Statements.Add(outer);
        program.Statements.Add(new S.IRAssignment { Destination = Temp(1, 1), Expression = Read(5) });
        var blocks = IRBlockBuilder.Build(program);
        IRControlFlowGraphBuilder.Connect(blocks);
        var innerJoin = Assert.Single(blocks.Where(b => b.Statements.Contains(inner)));
        var outerJoin = Assert.Single(blocks.Where(b => b.Statements.Contains(outer)));
        Assert.Equal(2, innerJoin.Predecessors.Count);
        Assert.Equal(2, outerJoin.Predecessors.Count);
        AddPhi(innerJoin, 3, p => p.Statements.Contains(innerTrue) ? 1 : 2);
        AddPhi(outerJoin, 5, p => p == innerJoin ? 3 : 4);

        IRLeaveSsa.Run(blocks);

        // The copy of the merged inner value must be AFTER endif, not
        // inside either of its arms, and before the outer else/endif.
        Assert.Same(inner, innerJoin.Statements[0]);
        var copy = Assert.IsType<S.IRAssignment>(Assert.Single(innerJoin.Statements.Skip(1)));
        Assert.Equal(5, copy.Destination.SsaVersion[0]);
        Assert.Equal(3, Assert.IsType<E.RegisterExpression>(copy.Expression).Register.SsaVersion[0]);
        Assert.DoesNotContain(blocks.SelectMany(b => b.Statements), s => s is S.IRPhi);
        var ast = HlslStatementBuilder.Build(blocks.SelectMany(b => b.Statements).ToList());
        var outerIf = Assert.IsType<HlslIfStatement>(ast.Statements[0]);
        var nestedArm = nestedInThen ? outerIf.Then : outerIf.Else!;
        var otherArm = nestedInThen ? outerIf.Else! : outerIf.Then;
        Assert.IsType<HlslIfStatement>(nestedArm.Statements[0]);
        Assert.Equal(2, nestedArm.Statements.Count);
        Assert.Equal(5, Assert.IsType<HlslAssignmentStatement>(nestedArm.Statements[1]).Destination.SsaVersion[0]);
        Assert.Equal(5, Assert.IsType<HlslAssignmentStatement>(otherArm.Statements[^1]).Destination.SsaVersion[0]);

        var shader = new HlslShaderNode { Name = "Test/NestedPhi" };
        var sub = new HlslSubShaderNode(); shader.SubShaders.Add(sub);
        var fn = new HlslFunctionNode { Name = "vert", Stage = HlslShaderStage.Vertex };
        fn.Statements.Statements.AddRange(ast.Statements);
        sub.Passes.Add(new HlslPassNode { VertexFunction = fn });
        string hlsl = HlslPrettyPrinter.Print(shader, fuseTemps: false);
        Assert.Contains("float r0_x_5;", hlsl);
        Assert.Contains("r0_x_5 = r0_x_3;", hlsl);
        Assert.Contains("r0_x_5 = r0_x_4;", hlsl);
        Assert.DoesNotContain("float r0_x_5 =", hlsl);
    }

    [Fact]
    public void IfWithoutElseRetainsDefaultCopyBeforeCondition()
    {
        var program = new IRProgram();
        var before = Write(1, 0x3f800000u);
        var condition = Branch();
        var inside = Write(2, 0x40000000u);
        var join = new S.IREndIf();
        program.Statements.AddRange([before, condition, inside, join]);
        var blocks = IRBlockBuilder.Build(program);
        IRControlFlowGraphBuilder.Connect(blocks);
        var merge = Assert.Single(blocks.Where(b => b.Statements.Contains(join)));
        AddPhi(merge, 3, p => p.Statements.Contains(condition) ? 1 : 2);
        IRLeaveSsa.Run(blocks);
        var flat = blocks.SelectMany(b => b.Statements).ToList();
        Assert.Same(before, flat[0]);
        var defaultCopy = Assert.IsType<S.IRAssignment>(flat[1]);
        Assert.Equal(3, defaultCopy.Destination.SsaVersion[0]);
        Assert.Equal(1, Assert.IsType<E.RegisterExpression>(defaultCopy.Expression).Register.SsaVersion[0]);
        Assert.Same(condition, flat[2]);
        Assert.Same(inside, flat[3]);
        Assert.Equal(3, Assert.IsType<S.IRAssignment>(flat[4]).Destination.SsaVersion[0]);
        Assert.Same(join, flat[5]);
    }
}
