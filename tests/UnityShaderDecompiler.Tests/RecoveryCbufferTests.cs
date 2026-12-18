using System.Text.Json;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.Hlsl.Ast;

namespace UnityShaderDecompiler.Tests;

public class RecoveryCbufferTests
{
    [Fact]
    public void ProgramBindingBeatsCommonStageSlotAndDoesNotAliasStages()
    {
        using var passJson = JsonDocument.Parse("""
        {"constantBuffers":[{"stage":"Vertex","slot":0,"name":"$Globals","size":32,"variables":[{"name":"_Common","offset":0,"dim":4}]},
           {"stage":"Fragment","slot":1,"name":"UnityReflectionProbes","size":32,"variables":[{"name":"_SharedProbe","offset":16,"dim":4}]}],
         "programBindings":{"Vertex":{"42":{"parameterIndex":0}},"Fragment":{"43":{"parameterIndex":1}}}}
        """);
        using var records = JsonDocument.Parse("""
        {"0":{"constantBuffers":[{"name":"$Globals","size":32,"variables":[]},{"name":"UnityPerDraw","size":64,"variables":[{"name":"unity_ObjectToWorld","offset":0,"serializedType":0,"rows":4,"columns":4,"isMatrix":true,"arraySize":0}]}],"constantBufferBindings":[{"name":"UnityPerDraw","slot":1}]},
         "1":{"constantBuffers":[{"name":"UnityReflectionProbes","size":32,"variables":[]},{"name":"UnityLighting","size":16,"variables":[{"name":"_LightColor0","offset":0,"serializedType":0,"rows":1,"columns":4,"arraySize":0}]}],"constantBufferBindings":[{"name":"UnityLighting","slot":1},{"name":"UnityReflectionProbes","slot":2}]}}
        """);
        var pass = PassMetadata.From(passJson.RootElement, records.RootElement);
        var vertex = pass.ProgramConstantBuffers[("Vertex",42)];
        var fragment = pass.ProgramConstantBuffers[("Fragment",43)];
        Assert.Equal("UnityPerDraw", vertex.Single(x => x.Slot == 1).Name);
        Assert.Equal("UnityLighting", fragment.Single(x => x.Slot == 1).Name);
        Assert.Equal("_Common", Assert.Single(vertex.Single(x => x.Slot == 0).Variables).Name);
        Assert.Equal("_SharedProbe", Assert.Single(fragment.Single(x => x.Slot == 2).Variables).Name);
        Assert.Equal(64, vertex.Single(x => x.Slot == 1).LayoutBytes);
        Assert.Equal("float4x4", Assert.Single(vertex.Single(x => x.Slot == 1).Variables).TypeName);
    }

    [Fact]
    public void AmbiguousSlotsAndUnsupportedTypesAreNotInvented()
    {
        using var record = JsonDocument.Parse("""
        {"constantBuffers":[{"name":"A","size":16,"variables":[]},{"name":"B","size":16,"variables":[]},
          {"name":"C","size":16,"variables":[{"name":"_Int","offset":0,"serializedType":2,"rows":1,"columns":1}]}],
         "constantBufferBindings":[{"name":"A","slot":1},{"name":"B","slot":1},{"name":"C","slot":2}]}
        """);
        var layout = CbufferRecovery.Resolve(record.RootElement, new List<CbufferMetadata>(), "Vertex");
        Assert.Equal("C", Assert.Single(layout).Name);
        Assert.Empty(layout[0].Variables);
    }

    [Fact]
    public void ArrayElementsAndReversedSwizzlesUseCorrectComponentOrder()
    {
        var cb = new CbufferMetadata { Name="Test", Slot=0, Variables = [
            new CbufferVariableMetadata { Name="_Array", Offset=0, Dim=4, ArraySize=3 },
            new CbufferVariableMetadata { Name="_ScalarArray", Offset=48, Dim=1, ArraySize=2 }
        ] };
        var reg = new IRRegister { RegisterType=RegisterType.ConstantBuffer, Indices={0,1}, ComponentMode=Operand.OperandComponentMode.Swizzle, Swizzle=0x1b };
        Assert.Equal("_Array[1].wzyx", HlslPrettyPrinter.ResolveCbufferRead(cb,reg));
        reg.Indices[1]=4;
        reg.ComponentMode=Operand.OperandComponentMode.Select1;
        reg.Component=0;
        Assert.Equal("_ScalarArray[1]", HlslPrettyPrinter.ResolveCbufferRead(cb,reg));
        reg.Component=1;
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,reg));
        reg.Component=0;
        reg.RelativeIndices[1]=new IRExpression.ConstantExpression { RawValues=[1u] };
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,reg));
    }

    [Fact]
    public void OlderMetadataKeepsLegacyPath()
    {
        using var doc = JsonDocument.Parse("{}");
        Assert.Empty(PassMetadata.From(doc.RootElement).ProgramConstantBuffers);
    }

    [Fact]
    public void CbufferDeclarationsUseNamedBufferAndExplicitMemberOffsets()
    {
        var shader=new HlslShaderNode { Name="Test/Recovery" };
        var sub=new HlslSubShaderNode(); shader.SubShaders.Add(sub);
        var pass=new HlslPassNode { VertexFunction=new HlslFunctionNode { Name="vert", Stage=HlslShaderStage.Vertex } };
        sub.Passes.Add(pass);
        pass.ProgramConstantBuffers[("Vertex",1)]=[];
        var cb=new HlslResourceNode { Name="UnityPerDraw", Kind=HlslResourceKind.ConstantBuffer, Slot=1, RecoveryAutoBind=true };
        cb.Variables.Add(new HlslCBufferVariable { Name="unity_ObjectToWorld", TypeName="float4x4", Offset=64, Size=64 });
        pass.Resources.Add(cb);
        string text=HlslPrettyPrinter.Print(shader);
        Assert.Contains("cbuffer UnityPerDraw",text);
        Assert.Contains("float4x4 unity_ObjectToWorld : packoffset(c4);",text);
        Assert.DoesNotContain("register(b1)",text);
    }
}
