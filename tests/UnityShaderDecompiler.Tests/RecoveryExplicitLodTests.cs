using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Optimizations;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;
using S = UnityShaderDecompiler.Core.DXBC.IR.IRStatement;
using T = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.TextureOperation;

namespace UnityShaderDecompiler.Tests;

public class RecoveryExplicitLodTests
{
    // Exact instruction words from Milk fragment subprogram 162.
    public static TheoryData<uint[], T, uint?> MilkSamples => new()
    {
        { new uint[] { 0x8d000048, 0x80000142, 0x00155543, 0x00100042,
            0xb, 0x00100246, 0xe, 0x00107c96, 2, 0x00106000, 4, 0x4001, 0 }, T.SampleLevel, 0u },
        { new uint[] { 0x8d000048, 0x80000142, 0x00155543, 0x00100082,
            4, 0x00100246, 0x18, 0x00107396, 2, 0x00106000, 4, 0x4001, 0 }, T.SampleLevel, 0u },
        { new uint[] { 0x90000048, 0x80000182, 0x00155543, 0x001000f2,
            0x12, 0x4002, 0x3f800000, 0, 0, 0, 0x00107e46, 5, 0x00106000, 0, 0x4001, 0x40c00000 }, T.SampleLevel, 0x40c00000u },
        { new uint[] { 0x8b000045, 0x800000c2, 0x00155543, 0x00100082,
            0, 0x00100046, 0, 0x00107396, 0, 0x00106000, 5 }, T.Sample, null },
    };

    [Theory]
    [MemberData(nameof(MilkSamples))]
    public void OriginalSamplingModeSurvivesRecognitionAndEmission(uint[] instruction, T operation, uint? lodBits)
    {
        uint[] words = new uint[] { 0x00000050, (uint)instruction.Length + 2 }.Concat(instruction).ToArray();
        byte[] bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        var parser = new ShdrParser();
        parser.Parse(bytes);
        Assert.Empty(parser.Warnings);
        var program = new IRBuilder().Build(parser, true);
        var blocks = IRBlockBuilder.Build(program);
        IRShaderPatternRecognition.Run(blocks);
        var assignment = Assert.IsType<S.IRAssignment>(Assert.Single(Assert.Single(blocks).Statements));
        var sample = Assert.IsType<E.TextureOperationExpression>(assignment.Expression);
        Assert.Equal(operation, sample.Operation);
        if (lodBits.HasValue)
            Assert.Equal(lodBits.Value, Assert.Single(Assert.IsType<E.ConstantExpression>(sample.LOD).RawValues));
        else
            Assert.Null(sample.LOD);

        var shader = new HlslShaderNode { Name = "Test/ExplicitLod" };
        var sub = new HlslSubShaderNode(); shader.SubShaders.Add(sub);
        var fn = new HlslFunctionNode { Name = "frag", Stage = HlslShaderStage.Fragment };
        var pass = new HlslPassNode { FragmentFunction = fn }; sub.Passes.Add(pass);
        var texture = new HlslResourceNode { Name = "SourceTex", Kind = HlslResourceKind.Texture,
            Slot = sample.Resource.Index, TypeHint = sample.Resource.Index == 5 ? "TextureCube" : sample.Resource.Index == 2 ? "Texture3D" : "Texture2D" };
        var sampler = new HlslResourceNode { Name = "SourceSampler", Kind = HlslResourceKind.Sampler,
            Slot = sample.Sampler!.Index };
        pass.Resources.Add(texture); pass.Resources.Add(sampler);
        pass.FunctionResources[fn] = [texture, sampler];
        fn.Statements.Statements.Add(new HlslAssignmentStatement { Destination = assignment.Destination, Expression = sample });
        string text = HlslPrettyPrinter.Print(shader, fuseTemps: false);
        Assert.Contains(operation == T.SampleLevel ? "SourceTex.SampleLevel(" : "SourceTex.Sample(", text);
        if (operation == T.SampleLevel)
            Assert.DoesNotContain("SourceTex.Sample(", text);
        else
            Assert.DoesNotContain("SourceTex.SampleLevel(", text);
    }

    [Theory]
    [InlineData(T.SampleLevel)]
    [InlineData(T.SampleGrad)]
    [InlineData(T.SampleBias)]
    public void VariableLodGradientsBiasAndOffsetsAreNotRewritten(T operation)
    {
        E coord = new E.RegisterExpression { Register = new IRRegister { RegisterType = RegisterType.Temp, Index = 1 } };
        E offset = new E.ConstantExpression { Kind = E.ConstantExpression.ConstantKind.Int, RawValues = [1u, 0u] };
        var sample = new E.TextureOperationExpression
        {
            Operation = operation,
            Resource = new IRRegister { RegisterType = RegisterType.Resource, Index = 2 },
            Sampler = new IRRegister { RegisterType = RegisterType.Sampler, Index = 4 },
            Coordinates = coord, Offset = offset,
            LOD = operation == T.SampleLevel ? coord : null,
            GradX = operation == T.SampleGrad ? coord : null,
            GradY = operation == T.SampleGrad ? coord : null,
            Bias = operation == T.SampleBias ? coord : null,
        };
        var block = new IRBlock();
        var assignment = new S.IRAssignment { Destination = new IRRegister { RegisterType = RegisterType.Temp }, Expression = sample };
        block.Statements.Add(assignment);
        Assert.False(IRTexturePatternRecognition.Run([block]));
        Assert.Same(assignment, Assert.Single(block.Statements));
    }
}
