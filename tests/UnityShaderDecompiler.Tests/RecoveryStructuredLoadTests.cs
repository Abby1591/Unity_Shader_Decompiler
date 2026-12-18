using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using Expr = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoveryStructuredLoadTests
{
    private static Expr UInt(uint value) => new Expr.ConstantExpression
        { Kind = Expr.ConstantExpression.ConstantKind.UInt, RawValues = [value] };
    private static IRRegister Temp(byte mask)
    {
        var r = new IRRegister { RegisterType = RegisterType.Temp, Index = 0,
            Mask = mask, ComponentMode = Operand.OperandComponentMode.Mask };
        for (int c = 0; c < 4; c++) if ((mask & (1 << c)) != 0) r.SsaVersion[c] = 1;
        return r;
    }
    private static Expr Load(byte swizzle, uint offset, bool uav = false) => new Expr.TextureOperationExpression
    {
        Operation = Expr.TextureOperation.LoadStructured,
        Resource = new IRRegister { RegisterType = uav ? RegisterType.UnorderedAccessView : RegisterType.Resource,
            Index = 1, ComponentMode = Operand.OperandComponentMode.Swizzle, Swizzle = swizzle },
        Coordinates = UInt(7), Offset = UInt(offset),
    };
    private static string Print(Expr load, string? hint, byte mask, bool uav = false)
    {
        var shader = new HlslShaderNode { Name = "Test/StructuredLoad" };
        var sub = new HlslSubShaderNode(); shader.SubShaders.Add(sub);
        var fn = new HlslFunctionNode { Name = "frag", Stage = HlslShaderStage.Fragment };
        var pass = new HlslPassNode { FragmentFunction = fn }; sub.Passes.Add(pass);
        var resource = new HlslResourceNode { Name = "Buffer", Slot = 1,
            Kind = uav ? HlslResourceKind.Uav : HlslResourceKind.Texture, TypeHint = hint };
        pass.Resources.Add(resource); pass.FunctionResources[fn] = [resource];
        fn.Statements.Statements.Add(new HlslAssignmentStatement { Destination = Temp(mask), Expression = load });
        return HlslPrettyPrinter.Print(shader, fuseTemps: false);
    }

    [Fact]
    public void ActualVoxelizeScalarLoadKeepsIndexAndByteOffsetSeparate()
    {
        // Exact instruction from DXBC vertex subprograms 1 and 2.
        uint[] instruction = [0x8b0000a7, 0x80002302, 0x00199983, 0x00100022, 0,
            0x0010000a, 0, 0x00004001, 0, 0x00107006, 1];
        uint[] words = new uint[] { 0x00010050, (uint)instruction.Length + 2 }.Concat(instruction).ToArray();
        byte[] bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        var parser = new ShdrParser(); parser.Parse(bytes);
        Assert.Empty(parser.Warnings);
        var assignment = Assert.IsType<IRStatement.IRAssignment>(Assert.Single(new IRBuilder().Build(parser, true).Statements));
        var load = Assert.IsType<Expr.TextureOperationExpression>(assignment.Expression);
        Assert.Equal(Expr.TextureOperation.LoadStructured, load.Operation);
        Assert.Equal(1u, load.Resource.Index);
        Assert.Equal((byte)0, load.Resource.Swizzle);
        Assert.IsType<Expr.RegisterExpression>(load.Coordinates);
        Assert.Equal(0u, Assert.Single(Assert.IsType<Expr.ConstantExpression>(load.Offset).RawValues));
    }

    [Fact]
    public void ScalarUintLoadIntoYIsNotSwizzledOrNumericallyConverted()
    {
        string text = Print(Load(0, 0), "StructuredBuffer<uint>", 2);
        Assert.Contains("uint r0_y_1 = Buffer.Load(7u);", text);
        Assert.DoesNotContain("Buffer.Load(7u)).y", text);
    }

    [Fact]
    public void VectorLoadKeepsFloat4()
    {
        string text = Print(Load(0xe4, 0), "StructuredBuffer<float4>", 15);
        Assert.Contains("float4 r0_xyzw_1 = Buffer.Load(7u);", text);
    }

    [Fact]
    public void VectorLoadUsesByteOffsetInsideElementNotNextElement()
    {
        string text = Print(Load(0, 8), "StructuredBuffer<float4>", 2);
        Assert.Contains("float r0_y_1 = (Buffer.Load(7u)).z;", text);
    }

    [Fact]
    public void UavLoadKeepsCorrectResourceNamespace()
    {
        string text = Print(Load(0xe4, 0, true), "RWStructuredBuffer<float4>", 15, true);
        Assert.Contains("float4 r0_xyzw_1 = Buffer.Load(7u);", text);
    }

    [Theory]
    [InlineData("StructuredBuffer<uint>", 4u)]
    [InlineData("StructuredBuffer<float4>", 16u)]
    [InlineData(null, 0u)]
    public void UnknownOrOutOfRangeLayoutIsNotSilentlyLowered(string? hint, uint offset)
    {
        string text = Print(Load(0, offset), hint, 1);
        Assert.Contains("TODO: unsupported structured load layout", text);
        Assert.Contains("__recovery_unresolved_structured_load", text);
    }

    [Fact]
    public void UnsupportedReadOnlyStrideIsNotGuessedAsUint()
    {
        var res = Assert.Single(HlslAstBuilder.BuildResources([new IRDeclaration.IRResourceStructuredDeclaration
            { Slot = 1, StructureStride = 20 }]));
        Assert.Null(res.TypeHint);
    }

    [Fact]
    public void IntegerVaryingIsFlatButVertexInputAndRenderTargetAreUnchanged()
    {
        var shader = new HlslShaderNode { Name = "Test/Flat" };
        var sub = new HlslSubShaderNode(); shader.SubShaders.Add(sub);
        var vert = new HlslFunctionNode { Name = "vert", Stage = HlslShaderStage.Vertex };
        var frag = new HlslFunctionNode { Name = "frag", Stage = HlslShaderStage.Fragment };
        var pass = new HlslPassNode { VertexFunction = vert, FragmentFunction = frag }; sub.Passes.Add(pass);
        HlslStructNode Make(string name, string field, string semantic, string type)
        {
            var s = new HlslStructNode { Name = name };
            s.Fields.Add(new HlslFieldNode { Name = field, Semantic = semantic, TypeHint = type });
            pass.Structs.Add(s); return s;
        }
        vert.InputStruct = Make("appdata", "vertexId", "SV_VertexID", "uint");
        vert.OutputStruct = Make("v2f", "triangleId", "TEXCOORD0", "uint");
        frag.InputStruct = Make("fIn", "tri", "TEXCOORD0", "uint");
        frag.OutputStruct = Make("fOut", "target", "SV_Target", "uint");
        string text = HlslPrettyPrinter.Print(shader, fuseTemps: false);
        Assert.Contains("nointerpolation uint triangleId : TEXCOORD0;", text);
        Assert.Contains("nointerpolation uint tri : TEXCOORD0;", text);
        Assert.DoesNotContain("nointerpolation uint vertexId", text);
        Assert.DoesNotContain("nointerpolation uint target", text);
    }
}
