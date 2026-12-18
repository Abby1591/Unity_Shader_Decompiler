using System.Text.Json;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.Hlsl.Ast;

namespace UnityShaderDecompiler.Tests;

public class RecoveryResourceTests
{
    [Fact]
    public void MetadataUsesStageAndProgramIndex()
    {
        using var doc = JsonDocument.Parse("""
            {"programBindings":{"Vertex":{"42":{"textures":[{"name":"_VertexTex","slot":0,"samplerSlot":2}]}},
              "Fragment":{"43":{"textures":[{"name":"_FragmentTex","slot":0,"samplerSlot":1}]}}}}
            """);
        var pass = PassMetadata.From(doc.RootElement);
        Assert.Equal("_VertexTex", Assert.Single(pass.ProgramTextureBindings[("Vertex",42)]).Name);
        Assert.Equal("_FragmentTex", Assert.Single(pass.ProgramTextureBindings[("Fragment",43)]).Name);
    }

    [Fact]
    public void ResourceNamesDoNotOverrideDxbcDimension()
    {
        List<IRDeclaration> decls = [
            new IRDeclaration.IRResourceDeclaration { Slot=2, Dimension=ResourceDimension.TextureCube },
            new IRDeclaration.IRSamplerDeclaration { Slot=1 }
        ];
        var resources = HlslAstBuilder.BuildResources(decls,
            textureNames: new Dictionary<uint,string>{{2,"unity_SpecCube0"}},
            samplerNames: new Dictionary<uint,string>{{1,"sampler_unity_SpecCube0"}}).ToList();
        Assert.Equal("unity_SpecCube0", resources[0].Name);
        Assert.Equal("TextureCube", resources[0].TypeHint);
        Assert.Equal("sampler_unity_SpecCube0", resources[1].Name);
    }

    [Fact]
    public void StageLocalResourceSlotsRemainDistinct()
    {
        var pass = new HlslPassNode();
        var vert = new HlslFunctionNode { Name="vert", Stage=HlslShaderStage.Vertex };
        var frag = new HlslFunctionNode { Name="frag", Stage=HlslShaderStage.Fragment };
        pass.FunctionResources[vert] = [new HlslResourceNode { Slot=0, Name="_VertexTex", Kind=HlslResourceKind.Texture }];
        pass.FunctionResources[frag] = [new HlslResourceNode { Slot=0, Name="_FragmentTex", Kind=HlslResourceKind.Texture }];
        Assert.Equal("_VertexTex", Assert.Single(pass.ResourcesFor(vert)).Name);
        Assert.Equal("_FragmentTex", Assert.Single(pass.ResourcesFor(frag)).Name);
    }
}
