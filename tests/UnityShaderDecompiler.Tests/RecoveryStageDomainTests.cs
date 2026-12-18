using UnityShaderDecompiler.Core;

namespace UnityShaderDecompiler.Tests;

public class RecoveryStageDomainTests
{
    private static ExactCase Pair(params string[] keywords) => new() { Keywords = keywords, VertexIndex = 12, FragmentIndex = 68 };
    [Fact]
    public void ProjectsBothStagesIndependently()
    {
        var item = Pair("DIRECTIONAL", "VERTEXLIGHT_ON", "_EMISSION", "_NORMALMAP", "_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A");
        var (v, f) = ExactVariantPlan.StageDomainKeywords(item,
            ["DIRECTIONAL", "VERTEXLIGHT_ON", "_NORMALMAP"],
            ["DIRECTIONAL", "_EMISSION", "_NORMALMAP", "_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A"]);
        Assert.Equal(new[] { "DIRECTIONAL", "VERTEXLIGHT_ON", "_NORMALMAP" }, v);
        Assert.Equal(new[] { "DIRECTIONAL", "_EMISSION", "_NORMALMAP", "_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A" }, f);
        Assert.Equal(5, item.Keywords.Length);
    }
    [Fact]
    public void SharedKeywordsAreNeverDropped()
    {
        var (v, f) = ExactVariantPlan.StageDomainKeywords(Pair("_NORMALMAP"), ["_NORMALMAP", "_EMISSION"], ["_NORMALMAP", "_EMISSION"]);
        Assert.Equal(new[] { "_NORMALMAP" }, v);
        Assert.Equal(v, f);
    }
    [Theory]
    [InlineData("_NORMALMAP")]
    [InlineData("_METALLICGLOSSMAP")]
    [InlineData("STEREO_INSTANCING_ON")]
    public void RejectsUnknownStageExclusiveKeyword(string keyword) => Assert.Throws<InvalidDataException>(() =>
        ExactVariantPlan.StageDomainKeywords(Pair(keyword), [keyword], []));
    [Fact]
    public void RejectsUnknownActiveKeyword() => Assert.Throws<InvalidDataException>(() =>
        ExactVariantPlan.StageDomainKeywords(Pair("_NOT_PRESENT"), ["DIRECTIONAL"], ["DIRECTIONAL"]));
    [Fact]
    public void RejectsLegacyDonorInSchemaThree()
    {
        var item = Pair("VERTEXLIGHT_ON"); item.ProjectedDonorVertexIndex = 1;
        Assert.Throws<InvalidDataException>(() => ExactVariantPlan.StageDomainKeywords(item, ["VERTEXLIGHT_ON"], []));
    }
    [Fact]
    public void RejectsDuplicateActiveKeyword() => Assert.Throws<InvalidDataException>(() =>
        ExactVariantPlan.StageDomainKeywords(Pair("DIRECTIONAL", "DIRECTIONAL"), ["DIRECTIONAL"], ["DIRECTIONAL"]));
}
