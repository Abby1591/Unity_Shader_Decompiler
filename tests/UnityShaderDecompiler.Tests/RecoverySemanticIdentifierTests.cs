using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;
using C = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.ConstantExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoverySemanticIdentifierTests
{
    private static IRRegister Temp(uint index, byte mask, string? label = null, int version = 1)
    {
        var r = new IRRegister { RegisterType = RegisterType.Temp, Index = index,
            Mask = mask, ComponentMode = Operand.OperandComponentMode.Mask, SymbolicName = label };
        for (int c = 0; c < 4; ++c) if ((mask & (1 << c)) != 0) r.SsaVersion[c] = version;
        return r;
    }
    private static E Read(uint index, byte mask, string? label = null, int version = 1)
        => new E.RegisterExpression { Register = Temp(index, mask, label, version) };
    private static E Raw(params uint[] words) => new C { Kind = C.ConstantKind.Float, RawValues = words };
    private static HlslAssignmentStatement Write(IRRegister r, E e) => new() { Destination = r, Expression = e };
    private static E Dot(E a, E b) => new E.DotProductExpression { Left = a, Right = b, Components = 3 };
    private static E Normalize(E value)
    {
        var e = new E.IntrinsicExpression { Intrinsic = E.IRIntrinsic.Normalize };
        e.Arguments.Add(value); return e;
    }
    private static string Print(bool fuse, params HlslStatementNode[] statements)
    {
        var shader = new HlslShaderNode { Name = "Test/RecoverySemanticIdentifiers" };
        var sub = new HlslSubShaderNode(); shader.SubShaders.Add(sub);
        var fn = new HlslFunctionNode { Name = "frag", Stage = HlslShaderStage.Fragment };
        fn.Statements.Statements.AddRange(statements);
        sub.Passes.Add(new HlslPassNode { FragmentFunction = fn });
        return HlslPrettyPrinter.Print(shader, fuseTemps: fuse);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Standard2070ShapeKeepsTwoIndependentNormalizedValues(bool fuse)
    {
        // Reduced AST of the PS2070 collision, not a bytecode equivalence test.
        // r2.xyz and r3.xyz are distinct first versions despite the same label.
        const string label = "unitWorldPos";
        string text = Print(fuse,
            Write(Temp(0, 7, "normalSource"), Raw(0x3f800000, 0, 0)),
            Write(Temp(1, 7, "viewSource"), Raw(0, 0x3f800000, 0)),
            Write(Temp(2, 7, label), Normalize(Read(0, 7, "normalSource"))),
            Write(Temp(3, 7, label), Normalize(Read(1, 7, "viewSource"))),
            Write(Temp(4, 2, "reflectionDot"), Dot(Read(3, 7, label), Read(2, 7, label))));
        Assert.Contains("float3 unitWorldPos_xyz_1 =", text);
        Assert.Contains("float3 unitWorldPos_r3_xyz_1 =", text);
        Assert.Contains("dot(unitWorldPos_r3_xyz_1", text);
        Assert.DoesNotContain("dot(unitWorldPos_xyz_1, unitWorldPos_xyz_1)", text);
        Assert.Matches(@"dot\(unitWorldPos_r3_xyz_1(?:\.xyz)?, unitWorldPos_xyz_1(?:\.xyz)?\)", text);
    }

    [Fact]
    public void SemanticLabelCannotStealRawRegisterIdentifier()
    {
        string text = Print(false,
            Write(Temp(2, 1, "r3"), Raw(0x3f800000)),
            Write(Temp(3, 1), Raw(0x40000000)),
            Write(Temp(4, 1), new E.BinaryExpression { Operation = E.BinaryOperation.Add,
                Left = Read(2, 1), Right = Read(3, 1), FloatOperands = true }));
        Assert.Contains("float r3_x_1 =", text);
        Assert.Contains("float r3_r3_x_1 =", text);
        Assert.Contains("(r3_x_1 + r3_r3_x_1)", text);
    }

    [Fact]
    public void PhiCopiesWithDifferentLabelsStillShareOneDeclaration()
    {
        var yes = new HlslBlockStatement(); var no = new HlslBlockStatement();
        yes.Statements.Add(Write(Temp(2, 1, "firstLabel", 7), Raw(0x3f800000)));
        no.Statements.Add(Write(Temp(2, 1, "otherLabel", 7), Raw(0x40000000)));
        var test = new E.IntrinsicExpression { Intrinsic = E.IRIntrinsic.TestWordNonZero };
        test.Arguments.Add(new C { Kind = C.ConstantKind.UInt, RawValues = [1u] });
        string text = Print(false, new HlslIfStatement { Condition = test, Then = yes, Else = no },
            Write(Temp(3, 1), Read(2, 1, version: 7)));
        Assert.Contains("float firstLabel_x_7;", text);
        Assert.Contains("firstLabel_x_7 = 1", text);
        Assert.Contains("firstLabel_x_7 = 2", text);
        Assert.DoesNotContain("otherLabel_x_7", text);
    }
}
