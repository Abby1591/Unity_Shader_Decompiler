using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using System.Linq;

namespace UnityShaderDecompiler.Tests;

public class RecoveryUavTests
{
    private static ShdrParser Parse(params uint[] instructions)
    {
        var words = new uint[] { 0x50, (uint)instructions.Length + 2 }.Concat(instructions).ToArray();
        var bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        var parser = new ShdrParser();
        parser.Parse(bytes);
        Assert.Empty(parser.Warnings);
        return parser;
    }

    [Theory]
    [InlineData(1u, 16u, "RWStructuredBuffer<float4>")]
    [InlineData(2u, 4u, "RWStructuredBuffer<uint>")]
    [InlineData(3u, 4u, "RWStructuredBuffer<uint>")]
    [InlineData(4u, 16u, "RWStructuredBuffer<float4>")]
    public void ActualVoxelizeTokensProduceStructuredUav(uint slot, uint stride, string expected)
    {
        // Exact dcl_uav_structured form extracted from Hidden/VoxelizeShader.
        var parser = Parse(0x0400009e, 0x0011e000, slot, stride);
        var program = new IRBuilder().Build(parser, true);
        var decl = Assert.IsType<IRDeclaration.IRUAVStructuredDeclaration>(Assert.Single(program.Declarations));
        Assert.Equal(stride, decl.StructureStride);
        var resource = Assert.Single(HlslAstBuilder.BuildResources(program.Declarations));
        Assert.Equal(HlslResourceKind.Uav, resource.Kind);
        Assert.Equal(slot, resource.Slot);
        Assert.Equal(expected, resource.TypeHint);
        Assert.Equal(stride, resource.UavStructureStride!.Value);
    }

    [Fact]
    public void TypedUavConsumesReturnTokenAndPreservesDimension()
    {
        var parser = Parse(0x0400189c, 0x0011e000, 2, 0x4444); // texture2D, uint4
        var program = new IRBuilder().Build(parser, true);
        var decl = Assert.IsType<IRDeclaration.IRUAVDeclaration>(Assert.Single(program.Declarations));
        Assert.Equal(ResourceDimension.Texture2D, decl.Dimension);
        Assert.Equal(0x4444u, decl.ReturnTypeToken);
        Assert.Equal("RWTexture2D<uint4>", Assert.Single(HlslAstBuilder.BuildResources(program.Declarations)).TypeHint);
    }

    [Fact]
    public void RawUavRetainsCoherencyAndSlot()
    {
        var program = new IRBuilder().Build(Parse(0x0301009d, 0x0011e000, 5), true);
        var res = Assert.Single(HlslAstBuilder.BuildResources(program.Declarations));
        Assert.Equal("RWByteAddressBuffer", res.TypeHint);
        Assert.Equal(5u, res.Slot);
        Assert.True(res.UavGloballyCoherent);
    }

    [Fact]
    public void UnknownStrideIsNotSilentlyGuessed()
    {
        var res = Assert.Single(HlslAstBuilder.BuildResources([new IRDeclaration.IRUAVStructuredDeclaration { Slot = 2, StructureStride = 20 }]));
        Assert.Null(res.TypeHint);
        Assert.Contains("20", res.UavRecoveryDiagnostic);
    }

    [Fact]
    public void PrinterUsesExplicitBindingAndHandleWithoutSwizzle()
    {
        var shader = new HlslShaderNode { Name = "Test/UavRecovery" };
        var sub = new HlslSubShaderNode(); shader.SubShaders.Add(sub);
        var fn = new HlslFunctionNode { Name = "frag", Stage = HlslShaderStage.Fragment };
        var pass = new HlslPassNode { FragmentFunction = fn }; sub.Passes.Add(pass);
        var res = new HlslResourceNode { Name = "Counter", Kind = HlslResourceKind.Uav, Slot = 2, TypeHint = "RWStructuredBuffer<uint>" };
        pass.Resources.Add(res); pass.FunctionResources[fn] = [res];
        fn.Statements.Statements.Add(new HlslMemoryStoreStatement
        {
            Resource = new IRRegister { RegisterType = RegisterType.UnorderedAccessView, Index = 2, Mask = 15, ComponentMode = Operand.OperandComponentMode.Mask },
            Address = new IRExpression.ConstantExpression { Kind = IRExpression.ConstantExpression.ConstantKind.UInt, RawValues = [0u] },
            Value = new IRExpression.ConstantExpression { Kind = IRExpression.ConstantExpression.ConstantKind.UInt, RawValues = [1u] }
        });
        string text = HlslPrettyPrinter.Print(shader, fuseTemps: false);
        Assert.Contains("RWStructuredBuffer<uint> Counter : register(u2);", text);
        Assert.Contains("Counter[0u] = 1u;", text);
        Assert.DoesNotContain("Counter.xyzw", text);
    }
}
