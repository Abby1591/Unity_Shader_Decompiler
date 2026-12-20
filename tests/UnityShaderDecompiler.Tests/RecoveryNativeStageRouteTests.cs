using UnityShaderDecompiler.Core;
namespace UnityShaderDecompiler.Tests;
public class RecoveryNativeStageRouteTests
{
    private static ExactCase Route() => new() { VertexIndex=10, FragmentIndex=20, ProjectedDonorVertexIndex=30,
        Keywords=["DIRECTIONAL","SHADOWS_SCREEN","VERTEXLIGHT_ON","LIGHTMAP_SHADOW_MIXING","INSTANCING_ON"],
        ExplicitFragmentKeywords=["DIRECTIONAL","SHADOWS_SCREEN","INSTANCING_ON"] };
    [Fact] public void NativeRouteKeepsFullGuardAndExplicitFragmentSet()
    { var c=Route(); Assert.Equal(c.ExplicitFragmentKeywords,ExactVariantPlan.FragmentKeywords(4,c)); Assert.Contains("defined(LIGHTMAP_SHADOW_MIXING)",ExactVariantPlan.Guard(c.Keywords,c.Keywords)); }
    [Theory] [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public void EarlierSchemasRejectExplicitRoute(int schema) => Assert.Throws<InvalidDataException>(()=>ExactVariantPlan.FragmentKeywords(schema,Route()));
    [Theory] [InlineData("SHADOWS_SHADOWMASK")] [InlineData("LIGHTPROBE_SH")] [InlineData("PROCEDURAL_INSTANCING_ON")] [InlineData("STEREO_INSTANCING_ON")]
    public void UnsupportedFamiliesReject(string keyword)
    { var c=Route(); c.Keywords=[..c.Keywords,keyword]; Assert.Throws<InvalidDataException>(()=>ExactVariantPlan.FragmentKeywords(4,c)); }
    [Fact] public void ArbitraryKeywordRemovalRejects()
    { var c=Route(); c.ExplicitFragmentKeywords=["DIRECTIONAL","SHADOWS_SCREEN"]; Assert.Throws<InvalidDataException>(()=>ExactVariantPlan.FragmentKeywords(4,c)); }
    [Fact] public void MissingDonorRejects()
    { var c=Route(); c.ProjectedDonorVertexIndex=null; Assert.Throws<InvalidDataException>(()=>ExactVariantPlan.FragmentKeywords(4,c)); }
    [Fact] public void LegacyProjectionStillWorks()
    { var c=Route(); c.ExplicitFragmentKeywords=null; Assert.Equal(ExactVariantPlan.FragmentKeywords(2,c),ExactVariantPlan.FragmentKeywords(4,c)); }
    [Theory] [InlineData(true,true,true,true)] [InlineData(false,false,true,true)] [InlineData(false,true,false,true)] [InlineData(false,true,true,false)]
    public void MissingEvidenceRejects(bool intermediate,bool dxbc,bool binding,bool exactDonor) => Assert.Throws<InvalidDataException>(()=>ExactVariantPlan.ValidateNativeRouteEvidence(intermediate,dxbc,binding,exactDonor));
    [Fact] public void CompleteEvidenceAccepted()=>ExactVariantPlan.ValidateNativeRouteEvidence(false,true,true,true);
}
