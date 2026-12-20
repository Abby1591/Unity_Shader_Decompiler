using System.Text.Json;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.Hlsl.Ast;

namespace UnityShaderDecompiler.Tests;

public class RecoveryCommonCbufferTests
{
    private const string Record = """
    {"constantBuffers":[{"name":"$Globals","size":32,"variables":[]},
      {"name":"UnityPerCamera","size":144,"variables":[{"name":"_ProjectionParams","offset":80,"serializedType":0,"rows":1,"columns":4}]},
      {"name":"UnityLighting","size":768,"variables":[{"name":"unity_SHAr","offset":624,"serializedType":0,"rows":1,"columns":4}]},
      {"name":"UnityPerFrame","size":368,"variables":[]}],
     "constantBufferBindings":[{"name":"UnityPerFrame","slot":3}]}
    """;

    [Fact]
    public void CommonSlotsRecoverBinaryDefinitionsAndCommonMembers()
    {
        using var r = JsonDocument.Parse(Record);
        using var p = JsonDocument.Parse("""
        {"constantBuffers":[{"stage":"Fragment","slot":2,"name":"UnityLighting","size":768,"variables":[{"name":"_WorldSpaceLightPos0","offset":0,"dim":4,"serializedType":0}]}],
         "commonConstantBufferBindings":{"Fragment":[{"name":"$Globals","slot":0},{"name":"UnityPerCamera","slot":1},{"name":"UnityLighting","slot":2}]},
         "programBindings":{"Fragment":{"162":{"parameterIndex":0}}}}
        """);
        using var records = JsonDocument.Parse("{\"0\":" + r.RootElement.GetRawText() + "}");
        var layout = PassMetadata.From(p.RootElement,records.RootElement).ProgramConstantBuffers[("Fragment",162)];
        Assert.Equal(4,layout.Count);
        var camera = Assert.Single(layout, x => x.Slot == 1);
        Assert.Equal("UnityPerCamera",camera.Name);
        Assert.Equal(144,camera.LayoutBytes);
        var reg = new IRRegister { RegisterType=RegisterType.ConstantBuffer, Indices={1,5}, ComponentMode=Operand.OperandComponentMode.Select1, Component=0 };
        Assert.Equal("_ProjectionParams.x",HlslPrettyPrinter.ResolveCbufferRead(camera,reg));
        var lighting = Assert.Single(layout, x => x.Slot == 2);
        Assert.Equal(new[]{"_WorldSpaceLightPos0","unity_SHAr"},lighting.Variables.Select(v => v.Name));
    }

    [Theory]
    [InlineData("[{\"name\":\"UnityPerCamera\",\"slot\":3}]")]
    [InlineData("[{\"name\":\"UnityPerFrame\",\"slot\":1}]")]
    [InlineData("[{\"name\":\"UnityPerCamera\",\"slot\":1},{\"name\":\"UnityLighting\",\"slot\":1}]")]
    [InlineData("[{\"name\":\"UnityPerCamera\",\"slot\":1},{\"name\":\"UnityPerCamera\",\"slot\":2}]")]
    [InlineData("[{\"name\":\"Unknown\",\"slot\":1}]")]
    public void CommonBindingsCannotOverrideLocalOrInventLayouts(string common)
    {
        using var r = JsonDocument.Parse(Record);
        using var b = JsonDocument.Parse(common);
        var layout = CbufferRecovery.Resolve(r.RootElement, [], "Fragment", b.RootElement);
        Assert.Equal("UnityPerFrame",Assert.Single(layout).Name);
        Assert.Equal(3,layout[0].Slot);
    }

    [Fact]
    public void SharedRecordUsesDifferentExplicitSlotsPerStage()
    {
        using var p = JsonDocument.Parse("""
        {"commonConstantBufferBindings":{"Vertex":[{"name":"UnityPerCamera","slot":1}],"Fragment":[{"name":"UnityPerCamera","slot":2}]},
         "programBindings":{"Vertex":{"2":{"parameterIndex":0}},"Fragment":{"162":{"parameterIndex":0}}}}
        """);
        using var records = JsonDocument.Parse("{\"0\":" + Record + "}");
        var pass = PassMetadata.From(p.RootElement,records.RootElement);
        Assert.Equal(1,Assert.Single(pass.ProgramConstantBuffers[("Vertex",2)], b => b.Name == "UnityPerCamera").Slot);
        Assert.Equal(2,Assert.Single(pass.ProgramConstantBuffers[("Fragment",162)], b => b.Name == "UnityPerCamera").Slot);
    }
}
