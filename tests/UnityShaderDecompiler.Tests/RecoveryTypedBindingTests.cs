using System.Text.Json;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.Hlsl.Ast;

namespace UnityShaderDecompiler.Tests;

public class RecoveryTypedBindingTests
{
    [Fact]
    public void ReadOnlyBufferNamesAreStageLocalAndDoNotCreateSamplers()
    {
        using var doc = JsonDocument.Parse("""
        {"programBindings":{"Vertex":{"1":{"buffers":[{"name":"vertices","slot":0},{"name":"coordFlip","slot":1}]}},
           "Fragment":{"2":{"buffers":[{"name":"other","slot":0}]}}}}
        """);
        var pass = PassMetadata.From(doc.RootElement);
        Assert.Empty(pass.ProgramTextureBindings);
        Assert.Equal("other", Assert.Single(pass.ProgramBufferBindings[("Fragment",2)]).Name);
        var names = pass.ProgramBufferBindings[("Vertex",1)].ToDictionary(b => (uint)b.Slot, b => b.Name);
        List<IRDeclaration> decls = [
            new IRDeclaration.IRResourceStructuredDeclaration { Slot=0, StructureStride=16 },
            new IRDeclaration.IRResourceStructuredDeclaration { Slot=1, StructureStride=4 },
            new IRDeclaration.IRResourceRawDeclaration { Slot=2 },
            new IRDeclaration.IRResourceDeclaration { Slot=0, Dimension=ResourceDimension.Texture2D }
        ];
        var resources = HlslAstBuilder.BuildResources(decls, bufferNames:names).ToList();
        Assert.Equal("vertices",resources[0].Name);
        Assert.Equal("StructuredBuffer<float4>",resources[0].TypeHint);
        Assert.Equal("coordFlip",resources[1].Name);
        Assert.Equal("StructuredBuffer<uint>",resources[1].TypeHint);
        Assert.Equal("t2",resources[2].Name);
        Assert.Equal("t0",resources[3].Name);
    }

    [Fact]
    public void AmbiguousBufferNamesDoNotBind()
    {
        using var doc = JsonDocument.Parse("""
        {"programBindings":{"Vertex":{"1":{"buffers":[{"name":"a","slot":0},{"name":"b","slot":0}]}}}}
        """);
        Assert.Empty(PassMetadata.From(doc.RootElement).ProgramBufferBindings[("Vertex",1)]);
    }

    [Fact]
    public void CommonVoxelParametersKeepTheirTypeAndOffset()
    {
        using var doc = JsonDocument.Parse("""
        {"constantBuffers":[{"name":"$Globals","slot":0,"stage":"Fragment","size":48,"variables":[
          {"name":"currentAxis","offset":32,"dim":1,"serializedType":1},
          {"name":"dimX","offset":36,"dim":1,"serializedType":1},
          {"name":"dimY","offset":40,"dim":1,"serializedType":1},
          {"name":"dimZ","offset":44,"dim":1,"serializedType":1}]}],
         "programBindings":{"Fragment":{"3":{"parameterIndex":0}}}}
        """);
        using var records = JsonDocument.Parse("""
        {"0":{"constantBuffers":[{"name":"$Globals","size":48,"variables":[]}],"constantBufferBindings":[]}}
        """);
        var layout = Assert.Single(PassMetadata.From(doc.RootElement,records.RootElement).ProgramConstantBuffers[("Fragment",3)]);
        Assert.Equal(48,layout.LayoutBytes);
        Assert.Equal(new[]{32,36,40,44},layout.Variables.Select(v=>v.Offset).ToArray());
        Assert.All(layout.Variables,v=>Assert.Equal("int",v.TypeName));
        var read = new IRRegister { RegisterType=RegisterType.ConstantBuffer, Indices={0,2}, ComponentMode=Operand.OperandComponentMode.Swizzle, Swizzle=0xe4 };
        Assert.Equal("int4(currentAxis, dimX, dimY, dimZ)",HlslPrettyPrinter.ResolveCbufferRead(layout,read,view:IRValueType.Int));
        Assert.Equal("float4(asfloat(currentAxis), asfloat(dimX), asfloat(dimY), asfloat(dimZ))",HlslPrettyPrinter.ResolveCbufferRead(layout,read));
    }

    [Fact]
    public void BinarySignedVectorMetadataIsPreserved()
    {
        using var doc = JsonDocument.Parse("""
        {"constantBuffers":[{"name":"Test","size":16,"variables":[{"name":"index","offset":0,"serializedType":1,"rows":1,"columns":2}]}],"constantBufferBindings":[{"name":"Test","slot":1}]}
        """);
        var variable = Assert.Single(Assert.Single(CbufferRecovery.Resolve(doc.RootElement,[],"Vertex")).Variables);
        Assert.Equal("int2",variable.TypeName);
        Assert.Equal(8,variable.SizeBytes);
    }

    [Fact]
    public void MixedPackedReadReinterpretsEachLaneBeforeConstructingVector()
    {
        var cb=new CbufferMetadata { Name="Mixed", Slot=0, Variables=[
            new CbufferVariableMetadata {Name="index",Offset=0,Dim=1,SerializedType=1},
            new CbufferVariableMetadata {Name="weight",Offset=4,Dim=1,SerializedType=0}
        ]};
        var reg=new IRRegister { RegisterType=RegisterType.ConstantBuffer, Indices={0,0}, ComponentMode=Operand.OperandComponentMode.Mask, Mask=3 };
        Assert.Equal("int2(index, asint(weight))",HlslPrettyPrinter.ResolveCbufferRead(cb,reg,view:IRValueType.Int));
        Assert.Equal("uint2(asuint(index), asuint(weight))",HlslPrettyPrinter.ResolveCbufferRead(cb,reg,view:IRValueType.UInt));
        Assert.Equal("float2(asfloat(index), weight)",HlslPrettyPrinter.ResolveCbufferRead(cb,reg));
        reg.Mask=1;
        Assert.Equal("index",HlslPrettyPrinter.ResolveCbufferRead(cb,reg,allowComposite:false));
    }
}
