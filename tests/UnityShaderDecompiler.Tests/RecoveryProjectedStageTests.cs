using System.Text;
using UnityShaderDecompiler.Core;
using UnityShaderDecompiler.Core.DXBC.Chunks;
using UnityShaderDecompiler.Core.Hlsl.Ast;

namespace UnityShaderDecompiler.Tests;

public class RecoveryProjectedStageTests
{
    private static ExactCase Pair(params string[] keywords) => new()
    {
        VertexIndex = 420, FragmentIndex = 2078, ProjectedDonorVertexIndex = 100,
        Keywords = keywords
    };

    [Fact]
    public void ProjectionRemovesOnlyVertexLightFromFragment()
    {
        var pair = Pair("DIRECTIONAL", "LIGHTPROBE_SH", "VERTEXLIGHT_ON");
        Assert.Equal(new[] { "DIRECTIONAL", "LIGHTPROBE_SH" }, ExactVariantPlan.FragmentKeywords(2, pair));
        Assert.Contains("VERTEXLIGHT_ON", pair.Keywords);
        Assert.Equal(420, pair.VertexIndex);
    }

    [Fact]
    public void ExactSchemaRejectsProjection() => Assert.Throws<InvalidDataException>(() =>
        ExactVariantPlan.FragmentKeywords(1, Pair("DIRECTIONAL", "VERTEXLIGHT_ON")));

    [Fact]
    public void ExactCaseDoesNotChangeKeywords()
    {
        var pair = Pair("VERTEXLIGHT_ON"); pair.ProjectedDonorVertexIndex = null;
        Assert.Equal(pair.Keywords, ExactVariantPlan.FragmentKeywords(1, pair));
        Assert.Equal(pair.Keywords, ExactVariantPlan.FragmentKeywords(2, pair));
    }

    [Theory]
    [InlineData("DIRECTIONAL")]
    [InlineData("STEREO_INSTANCING_ON")]
    [InlineData("UNITY_SINGLE_PASS_STEREO")]
    public void RejectsUnsupportedProjection(string keyword)
    {
        var pair = keyword == "DIRECTIONAL" ? Pair(keyword) : Pair(keyword, "VERTEXLIGHT_ON");
        Assert.Throws<InvalidDataException>(() => ExactVariantPlan.FragmentKeywords(2, pair));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(420)]
    public void RejectsInvalidDonor(int donor)
    {
        var pair = Pair("VERTEXLIGHT_ON"); pair.ProjectedDonorVertexIndex = donor;
        Assert.Throws<InvalidDataException>(() => ExactVariantPlan.FragmentKeywords(2, pair));
    }

    private static SignatureElement Element(byte mask = 15, uint register = 1, uint type = 3,
        uint system = 0, byte used = 0) => new()
    { SemanticName = "TEXCOORD", SemanticIndex = 0, Mask = mask, Register = register,
        ComponentType = type, SystemValue = system, ReadWriteMask = used };

    [Fact]
    public void VertexOutputWitnessIncludesFullSignature()
    {
        Assert.True(ExactVariantPlan.IdenticalVertexOutputs([Element()], [Element()]));
        Assert.False(ExactVariantPlan.IdenticalVertexOutputs([Element()], [Element(mask: 7)]));
        Assert.False(ExactVariantPlan.IdenticalVertexOutputs([Element()], [Element(register: 2)]));
        Assert.False(ExactVariantPlan.IdenticalVertexOutputs([Element()], [Element(type: 1)]));
        Assert.False(ExactVariantPlan.IdenticalVertexOutputs([Element()], [Element(system: 1)]));
        Assert.False(ExactVariantPlan.IdenticalVertexOutputs([Element()], [Element(used: 1)]));
        Assert.False(ExactVariantPlan.IdenticalVertexOutputs([], []));
        Assert.False(ExactVariantPlan.IdenticalVertexOutputs(null, [Element()]));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void RejectsMissingProjectionEvidence(bool exactFragment, bool sharedKeyword, bool outputWitness) =>
        Assert.Throws<InvalidDataException>(() =>
            ExactVariantPlan.ValidateProjectionInventory(exactFragment, sharedKeyword, outputWitness));

    [Fact]
    public void AcceptsRequiredInventory() => ExactVariantPlan.ValidateProjectionInventory(false, false, true);

    [Fact]
    public void ProjectedGroupCannotMasqueradeAsExact()
    {
        var a = new HlslExactVariantCase(0, "!defined(VERTEXLIGHT_ON)", [], 100, 2078, new());
        var b = new HlslExactVariantCase(1, "defined(VERTEXLIGHT_ON)", ["VERTEXLIGHT_ON"], 420, 2078, new()) { IsProjected = true };
        var sb = new StringBuilder();
        HlslPrettyPrinter.WriteExactVariantGroups(sb, [("body\n", new List<HlslExactVariantCase>{a,b})]);
        Assert.Contains("// Exact case 0: VS=100 PS=2078", sb.ToString());
        Assert.Contains("// Experimental projected case 1: VS=420 PS=2078", sb.ToString());
        Assert.Contains("#error RECOVERY_03C_UNRESOLVED_KEYWORD_STATE", sb.ToString());
    }
}
