using UnityShaderDecompiler.Core.Analysis;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using UnityShaderDecompiler.Core.Optimizations;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;
using S = UnityShaderDecompiler.Core.DXBC.IR.IRStatement;

namespace UnityShaderDecompiler.Tests;

public class RecoverySincosParallelTests
{
    // Original SM4 DXBC words from Capsule VS92 record 142 and PS1268
    // record 47. The synthetic mov merely seeds a known incoming version.
    private static readonly uint[] VertexSincos =
        [0x0700004du, 0x00100012u, 1u, 0x00100012u, 3u, 0x0010000au, 1u];
    private static readonly uint[] FragmentSincos =
        [0x0700004du, 0x00100012u, 5u, 0x00100012u, 6u, 0x0010000au, 5u];

    private static uint[] Seed(uint register, byte mask = 1) =>
        [0x05000036u, 0x00100002u | ((uint)mask << 4), register,
            0x00004001u, 0x3f800000u];

    private static IRProgram Parse(bool vertex, params uint[][] pieces)
    {
        uint[] tokens = pieces.SelectMany(p => p).ToArray();
        uint[] words = new uint[] { vertex ? 0x00010040u : 0x00000040u,
            (uint)tokens.Length + 2 }.Concat(tokens).ToArray();
        byte[] bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        var parser = new ShdrParser();
        parser.Parse(bytes);
        Assert.Empty(parser.Warnings);
        return new IRBuilder().Build(parser, true);
    }

    private static List<IRBlock> Rename(IRProgram program)
    {
        var blocks = IRBlockBuilder.Build(program);
        IRControlFlowGraphBuilder.Connect(blocks);
        IRSsaRenaming.Rename(blocks, IRDominatorAnalysis.Compute(blocks));
        Assert.True(IRSsaVerifier.Verify(blocks).IsValid);
        return blocks;
    }

    private static E.IntrinsicExpression Intrinsic(E expression, E.IRIntrinsic expected)
    {
        var intrinsic = Assert.IsType<E.IntrinsicExpression>(expression);
        Assert.Equal(expected, intrinsic.Intrinsic);
        Assert.True(intrinsic.FloatOperands);
        Assert.Equal(IRValueType.Float, intrinsic.Type);
        return intrinsic;
    }

    private static IRRegister Argument(S.IRMultiAssignment multi, int result, E.IRIntrinsic expected)
        => Assert.IsType<E.RegisterExpression>(Assert.Single(Intrinsic(multi.Expressions[result], expected).Arguments)).Register;

    private static string Print(List<IRBlock> blocks, bool vertex)
    {
        var body = HlslStatementBuilder.Build(blocks.SelectMany(b => b.Statements).ToList());
        var shader = new HlslShaderNode { Name = "Test/SincosParallel" };
        var sub = new HlslSubShaderNode();
        shader.SubShaders.Add(sub);
        var fn = new HlslFunctionNode { Name = vertex ? "vert" : "frag",
            Stage = vertex ? HlslShaderStage.Vertex : HlslShaderStage.Fragment };
        fn.Statements.Statements.AddRange(body.Statements);
        sub.Passes.Add(vertex ? new HlslPassNode { VertexFunction = fn }
            : new HlslPassNode { FragmentFunction = fn });
        return HlslPrettyPrinter.Print(shader, fuseTemps: false);
    }

    [Theory]
    [InlineData(true, 1u, 3u)]
    [InlineData(false, 5u, 6u)]
    public void ActualCapsuleInstructionReadsSamePreWriteVersion(bool vertex, uint source, uint cosineDestination)
    {
        var program = Parse(vertex, Seed(source), vertex ? VertexSincos : FragmentSincos,
            [0x05000036u, 0x00100012u, 20u, 0x0010000au, source]);
        var blocks = Rename(program);
        var statements = blocks.SelectMany(b => b.Statements).ToList();
        var multi = Assert.IsType<S.IRMultiAssignment>(statements[1]);
        var sin = Argument(multi, 0, E.IRIntrinsic.Sin);
        var cos = Argument(multi, 1, E.IRIntrinsic.Cos);
        Assert.NotSame(sin, cos); // Independent operand trees.
        Assert.Equal(source, sin.Index);
        Assert.Equal(source, cos.Index);
        Assert.Equal(1, sin.SsaVersion[0]);
        Assert.Equal(1, cos.SsaVersion[0]);
        Assert.Equal(2, multi.Destinations[0]!.SsaVersion[0]);
        Assert.Equal(cosineDestination, multi.Destinations[1]!.Index);
        Assert.Equal(1, multi.Destinations[1]!.SsaVersion[0]);
        Assert.All(multi.Destinations, d => Assert.Equal(IRValueType.Float, d!.Type));
        var following = Assert.IsType<S.IRAssignment>(statements[2]);
        Assert.Equal(2, Assert.IsType<E.RegisterExpression>(following.Expression).Register.SsaVersion[0]);
        string hlsl = Print(blocks, vertex);
        Assert.Contains($"sin(r{source}_x_1)", hlsl);
        Assert.Contains($"cos(r{source}_x_1)", hlsl);
        Assert.DoesNotContain($"cos(r{source}_x_2)", hlsl);
    }

    [Fact]
    public void DisjointVectorWritesInSameRegisterReadOriginalSwizzledLanes()
    {
        // sincos r1.xy, r1.zw, r1.wzyx
        var program = Parse(true, Seed(1, 15),
            [0x0700004du, 0x00100032u, 1u, 0x001000c2u, 1u, 0x001001b6u, 1u]);
        var blocks = Rename(program);
        var multi = Assert.IsType<S.IRMultiAssignment>(blocks.SelectMany(b => b.Statements).Last());
        var sin = Argument(multi, 0, E.IRIntrinsic.Sin);
        var cos = Argument(multi, 1, E.IRIntrinsic.Cos);
        Assert.Equal(Operand.OperandComponentMode.Swizzle, sin.ComponentMode);
        Assert.Equal((byte)0x1b, sin.Swizzle);
        Assert.Equal(sin.Swizzle, cos.Swizzle);
        Assert.All(sin.SsaVersion, version => Assert.Equal(1, version));
        Assert.All(cos.SsaVersion, version => Assert.Equal(1, version));
        Assert.Equal(new int?[] { 2, 2, null, null }, multi.Destinations[0]!.SsaVersion);
        Assert.Equal(new int?[] { null, null, 2, 2 }, multi.Destinations[1]!.SsaVersion);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NullDestinationKeepsSingleAssignmentAndIncomingSource(bool keepSine)
    {
        uint[] operands = keepSine
            ? [0x0600004du, 0x00100012u, 1u, 0x0000d000u, 0x0010000au, 1u]
            : [0x0600004du, 0x0000d000u, 0x00100012u, 1u, 0x0010000au, 1u];
        var blocks = Rename(Parse(true, Seed(1), operands));
        var result = Assert.IsType<S.IRAssignment>(blocks.SelectMany(b => b.Statements).Last());
        var call = Intrinsic(result.Expression, keepSine ? E.IRIntrinsic.Sin : E.IRIntrinsic.Cos);
        var reg = Assert.IsType<E.RegisterExpression>(Assert.Single(call.Arguments)).Register;
        Assert.Equal(1, reg.SsaVersion[0]);
        Assert.Equal(2, result.Destination.SsaVersion[0]);
        Assert.Equal(IRValueType.Float, result.Destination.Type);
    }

    [Fact]
    public void CosineCanAlsoOverwriteTheSourceWithoutChangingEitherArgument()
    {
        // sincos r2.x, r1.x, r1.x
        var blocks = Rename(Parse(true, Seed(1),
            [0x0700004du, 0x00100012u, 2u, 0x00100012u, 1u, 0x0010000au, 1u]));
        var multi = Assert.IsType<S.IRMultiAssignment>(blocks.SelectMany(b => b.Statements).Last());
        Assert.Equal(1, Argument(multi, 0, E.IRIntrinsic.Sin).SsaVersion[0]);
        Assert.Equal(1, Argument(multi, 1, E.IRIntrinsic.Cos).SsaVersion[0]);
        Assert.Equal(2, multi.Destinations[1]!.SsaVersion[0]);
    }

    [Fact]
    public void OptimizationCannotRedirectCosineToNewSineVersion()
    {
        var program = Parse(true,
            [0x05000036u, 0x00100012u, 1u, 0x0010100au, 0u], // mov r1.x, v0.x
            VertexSincos,
            [0x05000036u, 0x00102012u, 0u, 0x0010000au, 1u], // mov o0.x, r1.x
            [0x05000036u, 0x00102022u, 0u, 0x0010000au, 3u], // mov o0.y, r3.x
            [0x0100003eu]);
        var blocks = Rename(program);
        var verified = IROptimizationPipeline.Run(blocks, IRDominatorAnalysis.Compute(blocks));
        Assert.True(verified.IsValid, string.Join("\n", verified.Errors));
        var multi = Assert.Single(blocks.SelectMany(b => b.Statements).OfType<S.IRMultiAssignment>());
        var sin = Assert.Single(Intrinsic(multi.Expressions[0], E.IRIntrinsic.Sin).Arguments);
        var cos = Assert.Single(Intrinsic(multi.Expressions[1], E.IRIntrinsic.Cos).Arguments);
        Assert.Equal(sin.ToString(), cos.ToString());
        // Propagation may replace r1.x_1 with v0.x; it must never use r1.x_2.
        foreach (var reg in cos.CollectRegisterUses())
            if (reg.RegisterType == RegisterType.Temp && reg.Index == 1)
                Assert.Equal(1, reg.SsaVersion[0]);
    }

    [Fact]
    public void SourceNegationRemainsInFloatDomainForBothOutputs()
    {
        // sincos r1.x, r3.x, -r1.x (extended source modifier)
        var blocks = Rename(Parse(true, Seed(1),
            [0x0800004du, 0x00100012u, 1u, 0x00100012u, 3u, 0x8010000au, 0x00000041u, 1u]));
        var multi = Assert.IsType<S.IRMultiAssignment>(blocks.SelectMany(b => b.Statements).Last());
        for (int i = 0; i < 2; i++)
        {
            var call = Intrinsic(multi.Expressions[i], i == 0 ? E.IRIntrinsic.Sin : E.IRIntrinsic.Cos);
            var neg = Assert.IsType<E.IntrinsicExpression>(Assert.Single(call.Arguments));
            Assert.Equal(E.IRIntrinsic.FloatNegBits, neg.Intrinsic);
            var reg = Assert.IsType<E.RegisterExpression>(Assert.Single(neg.Arguments)).Register;
            Assert.Equal(1, reg.SsaVersion[0]);
        }
    }
}
