using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using Expr = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;
using Atomic = UnityShaderDecompiler.Core.DXBC.IR.IRStatement.IRAtomicOp;
using Op = UnityShaderDecompiler.Core.DXBC.IR.IRStatement.AtomicOperation;

namespace UnityShaderDecompiler.Tests;

public class RecoveryAtomicTests
{
    private static IRRegister Uav(uint slot = 2) => new()
    {
        RegisterType = RegisterType.UnorderedAccessView, Index = slot,
        Mask = 15, ComponentMode = Operand.OperandComponentMode.Mask,
    };
    private static IRRegister Temp(uint slot, byte mask = 1, int version = 1)
    {
        var r = new IRRegister { RegisterType = RegisterType.Temp, Index = slot,
            Mask = mask, ComponentMode = Operand.OperandComponentMode.Mask };
        for (int c = 0; c < 4; c++) if ((mask & (1 << c)) != 0) r.SsaVersion[c] = version;
        return r;
    }
    private static Expr UInt(params uint[] values) => new Expr.ConstantExpression
        { Kind = Expr.ConstantExpression.ConstantKind.UInt, RawValues = values };
    private static Expr Read(IRRegister r) => new Expr.RegisterExpression { Register = r };
    private static HlslAssignmentStatement Write(IRRegister r, Expr e) => new() { Destination = r, Expression = e };
    private static HlslRawStatement Node(Atomic atom) => new() { Source = atom };
    private static Atomic Add(Expr address, IRRegister? result = null) => new()
        { Operation = Op.IAdd, Resource = Uav(), Address = address, Value = UInt(1), ResultDestination = result };

    private static string Print(string type, uint? stride, bool fuse, params HlslStatementNode[] statements)
    {
        var shader = new HlslShaderNode { Name = "Test/RecoveryAtomic" };
        var sub = new HlslSubShaderNode(); shader.SubShaders.Add(sub);
        var fn = new HlslFunctionNode { Name = "frag", Stage = HlslShaderStage.Fragment };
        var pass = new HlslPassNode { FragmentFunction = fn }; sub.Passes.Add(pass);
        var counter = new HlslResourceNode { Name = "Counter", Kind = HlslResourceKind.Uav, Slot = 2,
            TypeHint = type, UavStructureStride = stride };
        var output = new HlslResourceNode { Name = "Indices", Kind = HlslResourceKind.Uav, Slot = 3,
            TypeHint = "RWStructuredBuffer<uint>", UavStructureStride = 4 };
        pass.Resources.Add(counter); pass.Resources.Add(output); pass.FunctionResources[fn] = [counter, output];
        fn.Statements.Statements.AddRange(statements);
        return HlslPrettyPrinter.Print(shader, fuseTemps: fuse);
    }

    [Fact]
    public void StructuredAddUsesElementNotWholeAddress()
    {
        string text = Print("RWStructuredBuffer<uint>", 4, false, Node(Add(UInt(12, 0, 12, 12))));
        Assert.Contains("InterlockedAdd(Counter[12u], 1u);", text);
        Assert.DoesNotContain("TODO: unsupported atomic", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImmediateAddDefinesNativeUintUsedByFollowingStore(bool fuse)
    {
        var result = Temp(2, 1, 5);
        string text = Print("RWStructuredBuffer<uint>", 4, fuse,
            Node(Add(UInt(9, 0), result)),
            new HlslMemoryStoreStatement { Resource = Uav(3), Address = Read(Temp(2, 1, 5)), Value = UInt(77) });
        Assert.Contains("uint _recoveryAtomicOld1;", text);
        Assert.Contains("InterlockedAdd(Counter[9u], 1u, _recoveryAtomicOld1);", text);
        Assert.Contains("uint r2_x_5 = _recoveryAtomicOld1;", text);
        Assert.Contains("Indices[r2_x_5] = 77u;", text);
    }

    [Fact]
    public void VoxelizeSwizzleUsesOnlyCorrectSsaLane()
    {
        var address = Temp(5, 3);
        address.ComponentMode = Operand.OperandComponentMode.Swizzle;
        address.Swizzle = 4; // xyxx
        address.SsaVersion[0] = 3;
        address.SsaVersion[1] = 6;
        string text = Print("RWStructuredBuffer<uint>", 4, false,
            Write(Temp(5, 1, 3), UInt(14)),
            Write(Temp(5, 2, 6), new Expr.ConstantExpression { RawValues = [0u] }),
            Node(Add(Read(address))));
        Assert.Contains("InterlockedAdd(Counter[r5_x_3], 1u);", text);
    }

    [Fact]
    public void RawByteAddressUsesMethodAndOutParameterEvenWithoutResult()
    {
        string text = Print("RWByteAddressBuffer", null, false, Node(Add(UInt(16))));
        Assert.Contains("uint _recoveryAtomicOld1;", text);
        Assert.Contains("Counter.InterlockedAdd(16u, 1u, _recoveryAtomicOld1);", text);
    }

    [Fact]
    public void CompareExchangePreservesCompareBeforeReplacementAndOldValue()
    {
        var atom = new Atomic { Operation = Op.CompareExchange, Resource = Uav(), Address = UInt(2, 0),
            CompareValue = UInt(19), Value = UInt(27), ResultDestination = Temp(3) };
        string text = Print("RWStructuredBuffer<uint>", 4, false, Node(atom));
        Assert.Contains("InterlockedCompareExchange(Counter[2u], 19u, 27u, _recoveryAtomicOld1);", text);
        Assert.Contains("uint r3_x_1 = _recoveryAtomicOld1;", text);
    }

    [Fact]
    public void SignedMinOnUnsignedResourceRemainsExplicitlyUnsupported()
    {
        var atom = new Atomic { Operation = Op.IMin, Resource = Uav(), Address = UInt(2, 0), Value = UInt(0xffffffff) };
        string text = Print("RWStructuredBuffer<uint>", 4, false, Node(atom));
        Assert.Contains("TODO: unsupported atomic layout or operation", text);
        Assert.DoesNotContain("InterlockedMin(", text);
    }

    [Fact]
    public void NonzeroOffsetOrMultiwordStructureIsNotSilentlyLowered()
    {
        string nonzero = Print("RWStructuredBuffer<uint>", 4, false, Node(Add(UInt(5, 4))));
        string multi = Print("RWStructuredBuffer<float4>", 16, false, Node(Add(UInt(5, 0))));
        Assert.Contains("TODO: unsupported atomic", nonzero);
        Assert.Contains("TODO: unsupported atomic", multi);
        Assert.DoesNotContain("InterlockedAdd(", nonzero);
        Assert.DoesNotContain("InterlockedAdd(", multi);
    }

    [Fact]
    public void MergedAtomicResultUsesBitPreservingLegacyFloatStorage()
    {
        var thenBlock = new HlslBlockStatement(); thenBlock.Statements.Add(Node(Add(UInt(2, 0), Temp(0))));
        var elseBlock = new HlslBlockStatement(); elseBlock.Statements.Add(Node(Add(UInt(3, 0), Temp(0))));
        string text = Print("RWStructuredBuffer<uint>", 4, false,
            new HlslIfStatement { Condition = UInt(1), Then = thenBlock, Else = elseBlock },
            new HlslMemoryStoreStatement { Resource = Uav(3), Address = Read(Temp(0)), Value = UInt(4) });
        Assert.Contains("float r0_x_1;", text);
        Assert.Contains("r0_x_1 = asfloat(_recoveryAtomicOld1);", text);
        Assert.Contains("r0_x_1 = asfloat(_recoveryAtomicOld2);", text);
        Assert.Contains("Indices[asuint(r0_x_1)] = 4u;", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ActualVoxelizeAtomicInstructionDecodesAndEmits(bool immediate)
    {
        uint[] instructions = immediate
            ? [0x090000b4, 0x00100012, 2, 0x0011e000, 2, 0x00100046, 2, 0x00004001, 1]
            : [0x070000ad, 0x0011e000, 2, 0x00100046, 5, 0x00004001, 1];
        uint[] words = new uint[] { 0x50, (uint)instructions.Length + 2 }.Concat(instructions).ToArray();
        byte[] bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        var parser = new ShdrParser(); parser.Parse(bytes);
        Assert.Empty(parser.Warnings);
        var atom = Assert.IsType<Atomic>(Assert.Single(new IRBuilder().Build(parser, true).Statements));
        Assert.Equal(2u, atom.Resource.Index);
        var address = Assert.IsType<Expr.RegisterExpression>(atom.Address).Register;
        address.SsaVersion[0] = 3; address.SsaVersion[1] = 1;
        if (atom.ResultDestination is { } result) result.SsaVersion[0] = 4;
        string text = Print("RWStructuredBuffer<uint>", 4, false,
            Write(Temp(address.Index, 1, 3), UInt(10)), Write(Temp(address.Index, 2), UInt(0)), Node(atom));
        Assert.Contains($"InterlockedAdd(Counter[r{address.Index}_x_3], 1u", text);
        Assert.DoesNotContain("TODO: unsupported atomic", text);
        if (immediate) Assert.Contains("uint r2_x_4 = _recoveryAtomicOld1;", text);
    }
}
