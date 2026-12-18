using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using Constant = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.ConstantExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoveryTypeLiteralTests
{
    [Theory]
    [InlineData(0x00000001u, "asfloat(0x00000001u)")]
    [InlineData(0x80000001u, "asfloat(0x80000001u)")]
    [InlineData(0x80000000u, "asfloat(0x80000000u)")]
    [InlineData(0x7fc01234u, "asfloat(0x7FC01234u)")]
    [InlineData(0x7f800000u, "asfloat(0x7F800000u)")]
    [InlineData(0x3f800000u, "1")]
    [InlineData(0x3f000000u, "0.5")]
    public void FloatLiteralPreservesSpecialBits(uint bits, string expected)
        => Assert.Equal(expected, HlslLiteralFormatter.Render(new Constant { RawValues = [bits] }));

    [Fact]
    public void MixedFloatVectorPreservesRawMove()
        => Assert.Equal("float4(0, asfloat(0x00000001u), 0, 0)",
            HlslLiteralFormatter.Render(new Constant { RawValues = [0u, 1u, 0u, 0u] }));

    [Fact]
    public void IntegerLiteralsAreNotFloatBitPatterns()
    {
        Assert.Equal("4294967295u", HlslLiteralFormatter.Render(new Constant { Kind = Constant.ConstantKind.UInt, RawValues = [uint.MaxValue] }));
        Assert.Equal("asint(0x80000000u)", HlslLiteralFormatter.Render(new Constant { Kind = Constant.ConstantKind.Int, RawValues = [0x80000000u] }));
        Assert.Equal("3u", HlslLiteralFormatter.RenderUIntBits(new Constant { Kind = Constant.ConstantKind.UInt, RawValues = [3u] }));
        Assert.Equal("1065353216u", HlslLiteralFormatter.RenderUIntBits(new Constant { RawValues = [0x3f800000u] }));
        Assert.Equal("uint2(1u, 4294967295u)", HlslLiteralFormatter.RenderUIntBits(new Constant { RawValues = [1u, uint.MaxValue] }));
    }

    [Theory]
    [InlineData(Opcode.AtomicIAdd, false, Constant.ConstantKind.Int)]
    [InlineData(Opcode.ImmAtomicIAdd, true, Constant.ConstantKind.Int)]
    [InlineData(Opcode.AtomicIMin, false, Constant.ConstantKind.Int)]
    [InlineData(Opcode.AtomicUMin, false, Constant.ConstantKind.UInt)]
    [InlineData(Opcode.ImmAtomicOr, true, Constant.ConstantKind.UInt)]
    public void AtomicImmediateIsInteger(Opcode opcode, bool returnsValue, Constant.ConstantKind kind)
    {
        var instruction = new Instruction { Opcode = opcode };
        if (returnsValue) instruction.Operands.Add(new Operand { RegisterType = RegisterType.Temp, Mask = 1 });
        instruction.Operands.Add(new Operand { RegisterType = RegisterType.UnorderedAccessView });
        instruction.Operands.Add(Immediate(4));
        instruction.Operands.Add(Immediate(1));
        var parser = new ShdrParser();
        parser.Instructions.Add(instruction);
        var atomic = Assert.IsType<IRStatement.IRAtomicOp>(Assert.Single(new IRBuilder().Build(parser, true).Statements));
        var address = Assert.IsType<Constant>(atomic.Address);
        var value = Assert.IsType<Constant>(atomic.Value);
        Assert.Equal(Constant.ConstantKind.UInt, address.Kind);
        Assert.Equal(4u, Assert.Single(address.RawValues));
        Assert.Equal(kind, value.Kind);
        Assert.Equal(1u, Assert.Single(value.RawValues));
        Assert.Equal(returnsValue, atomic.ResultDestination != null);
    }

    [Theory]
    [InlineData(Opcode.AtomicCmpStore, false)]
    [InlineData(Opcode.ImmAtomicCmpExch, true)]
    public void AtomicCompareKeepsRawIntegerWords(Opcode opcode, bool returnsValue)
    {
        var instruction = new Instruction { Opcode = opcode };
        if (returnsValue) instruction.Operands.Add(new Operand { RegisterType = RegisterType.Temp, Mask = 1 });
        instruction.Operands.Add(new Operand { RegisterType = RegisterType.UnorderedAccessView });
        instruction.Operands.Add(Immediate(4));
        instruction.Operands.Add(Immediate(uint.MaxValue));
        instruction.Operands.Add(Immediate(1));
        var parser = new ShdrParser();
        parser.Instructions.Add(instruction);
        var atomic = Assert.IsType<IRStatement.IRAtomicOp>(Assert.Single(new IRBuilder().Build(parser, true).Statements));
        Assert.Equal(Constant.ConstantKind.UInt, Assert.IsType<Constant>(atomic.CompareValue).Kind);
        Assert.Equal(uint.MaxValue, Assert.Single(Assert.IsType<Constant>(atomic.CompareValue).RawValues));
        Assert.Equal(Constant.ConstantKind.UInt, Assert.IsType<Constant>(atomic.Value).Kind);
    }

    private static Operand Immediate(uint bits) => new() { RegisterType = RegisterType.Immediate32, Immediate32Values = [bits] };
}
