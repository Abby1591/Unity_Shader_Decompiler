using System.Text.Json;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.Hlsl.Ast;

namespace UnityShaderDecompiler.Tests;

public class RecoveryMatrixOrientationTests
{
    private static CbufferVariableMetadata Matrix(bool binary = true, int count = 0) => new()
    { Name = "M", Offset = 64, Dim = 4, RowCount = 4, IsMatrix = true, ArraySize = count, FromBinaryRecord = binary };
    private static CbufferMetadata Layout(CbufferVariableMetadata m) => new()
    { Name = "Test", Slot = 0, Stage = "Vertex", LayoutBytes = 192, Variables = [m] };
    private static IRRegister Read(uint slot, byte swizzle = 0xe4) => new()
    { RegisterType = RegisterType.ConstantBuffer, Indices = { 0, slot }, ComponentMode = Operand.OperandComponentMode.Swizzle, Swizzle = swizzle };

    [Theory]
    [InlineData(4u, "transpose(M)[0]")]
    [InlineData(5u, "transpose(M)[1]")]
    [InlineData(6u, "transpose(M)[2]")]
    [InlineData(7u, "transpose(M)[3]")]
    public void FullPhysicalRegisterMapsToColumn(uint slot, string expected)
        => Assert.Equal(expected, HlslPrettyPrinter.ResolveCbufferRead(Layout(Matrix()), Read(slot)));

    [Fact]
    public void StaticArrayIndexAndColumnRemainDistinct()
    {
        var cb = Layout(Matrix(count:2));
        Assert.Equal("transpose(M[0])[3]", HlslPrettyPrinter.ResolveCbufferRead(cb, Read(7)));
        Assert.Equal("transpose(M[1])[0]", HlslPrettyPrinter.ResolveCbufferRead(cb, Read(8)));
        Assert.Equal("transpose(M[1])[3].wzyx", HlslPrettyPrinter.ResolveCbufferRead(cb, Read(11, 0x1b)));
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb, Read(12)));
    }

    [Fact]
    public void ScalarMaskAndRawWordViewsKeepLaneOrder()
    {
        var cb = Layout(Matrix()); var r = Read(5);
        r.ComponentMode = Operand.OperandComponentMode.Select1; r.Component = 2;
        Assert.Equal("transpose(M)[1].z", HlslPrettyPrinter.ResolveCbufferRead(cb, r));
        r.ComponentMode = Operand.OperandComponentMode.Mask; r.Mask = 9;
        Assert.Equal("asuint(transpose(M)[1].xw)", HlslPrettyPrinter.ResolveCbufferRead(cb, r, view: IRValueType.UInt));
        Assert.Equal("asint(transpose(M)[1].xw)", HlslPrettyPrinter.ResolveCbufferRead(cb, r, view: IRValueType.Int));
    }

    [Fact]
    public void RenamingPrecedesTransposeAndNamingHintsStayIdentifiers()
    {
        var cb = Layout(Matrix(count:2)); var renames = new Dictionary<string,string> { ["M"] = "Fresh" };
        Assert.Equal("transpose(Fresh[1])[1].wzyx", HlslPrettyPrinter.ResolveCbufferRead(cb, Read(9,0x1b), renames:renames));
        Assert.Equal("Fresh[1][1].wzyx", HlslPrettyPrinter.ResolveCbufferRead(cb, Read(9,0x1b), allowComposite:false, renames:renames));
    }

    [Fact]
    public void LegacyMetadataKeepsExistingConvention()
    {
        var cb = Layout(Matrix(binary:false));
        Assert.Equal("M[1]", HlslPrettyPrinter.ResolveCbufferRead(cb, Read(5)));
        Assert.False(cb.Variables[0].PhysicalMatrixColumns);
    }

    [Fact]
    public void ActualCommonMatrixShapeIsClonedIntoRecoveredLayoutOnly()
    {
        using var doc = JsonDocument.Parse("""
        {"constantBuffers":[{"name":"Test","size":192,"variables":[]}],"constantBufferBindings":[{"name":"Test","slot":0}]}
        """);
        // Unity common metadata stores rowCount but omits dim for matrices.
        var common = Layout(new CbufferVariableMetadata {Name="M",Offset=64,RowCount=4,IsMatrix=true});
        var cb = Assert.Single(CbufferRecovery.Resolve(doc.RootElement, [common], "Vertex"));
        var m = Assert.Single(cb.Variables);
        Assert.NotSame(common.Variables[0],m);
        Assert.False(m.FromBinaryRecord); Assert.True(m.FromRecoveredCommonLayout); Assert.True(m.PhysicalMatrixColumns);
        Assert.False(common.Variables[0].PhysicalMatrixColumns);
        Assert.Equal("transpose(M)[3]",HlslPrettyPrinter.ResolveCbufferRead(cb,Read(7)));
        Assert.Equal("M[3]",HlslPrettyPrinter.ResolveCbufferRead(common,Read(7)));
    }

    [Fact]
    public void DeclarationAndOperandShareColumnPolicy()
    {
        var cb=Layout(Matrix(count:2)); var r=Read(9);
        var block=new IRBlock(); block.Statements.Add(new IRStatement.IRAssignment
        {Destination=new IRRegister {RegisterType=RegisterType.Temp,Index=0,ComponentMode=Operand.OperandComponentMode.Mask,Mask=15},Expression=new IRExpression.RegisterExpression{Register=r}});
        var resource=Assert.Single(HlslAstBuilder.BuildResources([new IRDeclaration.IRConstantBufferDeclaration{Slot=0}],blocks:[block],cbuffers:new(){[(0,"Vertex")]=cb},stage:"Vertex"));
        var v=Assert.Single(resource.Variables); Assert.True(v.PhysicalMatrixColumns); Assert.Equal(128u,v.Size); Assert.Equal(64u,v.Offset); Assert.Equal(2,v.ArraySize);
        var shader=new HlslShaderNode{Name="Test/Columns"};var sub=new HlslSubShaderNode();shader.SubShaders.Add(sub);
        var pass=new HlslPassNode{VertexFunction=new HlslFunctionNode{Name="vert",Stage=HlslShaderStage.Vertex}};sub.Passes.Add(pass);pass.Resources.Add(resource);
        Assert.Contains("column_major float4x4 M[2] : packoffset(c4);",HlslPrettyPrinter.Print(shader,fuseTemps:false));
    }
}
