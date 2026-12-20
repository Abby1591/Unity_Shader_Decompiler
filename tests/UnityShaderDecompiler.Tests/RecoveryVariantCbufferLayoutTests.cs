using System.Text.Json;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.Hlsl.Ast;

namespace UnityShaderDecompiler.Tests;

public class RecoveryVariantCbufferLayoutTests
{
    // Reduced from Milk ForwardAdd. The vertex stage contains no serialized
    // common definition of $Globals, only an explicit binding. The legacy
    // exporter fills its size=0 layout with members from ForwardBase.
    [Theory]
    [InlineData(480, 80, 272, 368)]
    [InlineData(544, 144, 336, 432)]
    public void VariantLocalMembersKeepTheirOriginalOffsets(int bytes, int objectOffset, int colorOffset, int stepsOffset)
    {
        using var pass = JsonDocument.Parse("""
        {"constantBuffers":[
          {"name":"$Globals","stage":"Vertex","slot":0,"size":0,"variables":[
            {"name":"_ObjectToWorld","offset":80,"rowCount":4,"isMatrix":true},
            {"name":"_MilkColor","offset":272,"dim":4,"serializedType":0},
            {"name":"_MilkViewSteps","offset":368,"dim":1,"serializedType":1}]},
          {"name":"$Globals","stage":"Fragment","slot":0,"size":544,"variables":[
            {"name":"_LightColor0","offset":0,"dim":4,"serializedType":0}]}],
         "commonConstantBufferBindings":{"Vertex":[{"name":"$Globals","slot":0}],"Fragment":[{"name":"$Globals","slot":0}]},
         "programBindings":{"Vertex":{"250":{"parameterIndex":0}},"Fragment":{"652":{"parameterIndex":1}}}}
        """);
        using var records = JsonDocument.Parse($$$"""
        {"0":{"constantBuffers":[{"name":"$Globals","size":{{{bytes}}},"variables":[
            {"name":"_ObjectToWorld","offset":{{{objectOffset}}},"serializedType":0,"rows":4,"columns":4,"isMatrix":true}]}]},
         "1":{"constantBuffers":[{"name":"$Globals","size":{{{bytes}}},"variables":[
            {"name":"_MilkColor","offset":{{{colorOffset}}},"serializedType":0,"rows":1,"columns":4},
            {"name":"_MilkViewSteps","offset":{{{stepsOffset}}},"serializedType":1,"rows":1,"columns":1}]}]}}
        """);
        var meta = PassMetadata.From(pass.RootElement, records.RootElement);
        var vs = Assert.Single(meta.ProgramConstantBuffers[("Vertex",250)]);
        var ps = Assert.Single(meta.ProgramConstantBuffers[("Fragment",652)]);
        Assert.Equal(bytes, vs.LayoutBytes);
        Assert.Equal(bytes, ps.LayoutBytes);
        Assert.Equal(objectOffset, Assert.Single(vs.Variables).Offset);
        Assert.Equal("_ObjectToWorld", vs.Variables[0].Name);
        Assert.Equal(colorOffset, Assert.Single(ps.Variables, v => v.Name == "_MilkColor").Offset);
        var steps = Assert.Single(ps.Variables, v => v.Name == "_MilkViewSteps");
        Assert.Equal(stepsOffset, steps.Offset);
        Assert.Equal("int", steps.TypeName);
        Assert.Equal(0, Assert.Single(ps.Variables, v => v.Name == "_LightColor0").Offset);
        var reg = new IRRegister { RegisterType = RegisterType.ConstantBuffer, Indices = {0,(uint)(stepsOffset / 16)}, ComponentMode = Operand.OperandComponentMode.Select1, Component = (byte)(stepsOffset % 16 / 4) };
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(vs, reg));
        Assert.Equal("asfloat(_MilkViewSteps)", HlslPrettyPrinter.ResolveCbufferRead(ps, reg));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void UnknownSizeCannotDonateMembersOrImplicitBinding(int size)
    {
        using var record = JsonDocument.Parse("""
        {"constantBuffers":[{"name":"$Globals","size":32,"variables":[]}]}
        """);
        var common = new[] { new CbufferMetadata { Name="$Globals", Slot=0, Stage="Vertex", LayoutBytes=size,
            Variables=[new CbufferVariableMetadata { Name="_Borrowed", Offset=0, Dim=4 }] } };
        Assert.Empty(CbufferRecovery.Resolve(record.RootElement, common, "Vertex"));
        using var bindings = JsonDocument.Parse("""[{"name":"$Globals","slot":0}]""");
        var cb = Assert.Single(CbufferRecovery.Resolve(record.RootElement, common, "Vertex", bindings.RootElement));
        Assert.Equal(32,cb.LayoutBytes);
        Assert.Empty(cb.Variables);
    }

    [Fact]
    public void ExplicitLocalBindingAndRealCommonDefinitionSurviveUnknownSizeDonor()
    {
        using var record = JsonDocument.Parse("""
        {"constantBuffers":[{"name":"UnityLighting","size":64,"variables":[
            {"name":"_Local","offset":32,"serializedType":0,"rows":1,"columns":4}]}],
         "constantBufferBindings":[{"name":"UnityLighting","slot":3}]}
        """);
        var common = new[] {
            new CbufferMetadata { Name="UnityLighting", Slot=2, Stage="Fragment", LayoutBytes=0,
                Variables=[new CbufferVariableMetadata { Name="_Borrowed", Offset=0, Dim=4 }] },
            new CbufferMetadata { Name="UnityLighting", Slot=2, Stage="Fragment", LayoutBytes=64,
                Variables=[new CbufferVariableMetadata { Name="_Real", Offset=0, Dim=4 }] },
            new CbufferMetadata { Name="UnityLighting", Slot=3, Stage="Vertex", LayoutBytes=64,
                Variables=[new CbufferVariableMetadata { Name="_OtherStage", Offset=16, Dim=4 }] }
        };
        var cb = Assert.Single(CbufferRecovery.Resolve(record.RootElement, common, "Fragment"));
        Assert.Equal(3,cb.Slot);
        Assert.Equal(new[]{"_Real","_Local"},cb.Variables.Select(v=>v.Name));
    }
}
