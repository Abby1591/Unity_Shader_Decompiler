using UnityShaderDecompiler.Core.Hlsl.Ast;

namespace UnityShaderDecompiler.Tests;

public class RecoveryFragmentRegionTests
{
    [Fact]
    public void PassWidePragmasDoNotMixVertexAndFragmentFeatures()
    {
        string text = """
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #if defined(A)
            program1Output vert(program1Input i)
            {
                VERTEX_ONLY_A();
            }
            program2Output frag(program2Input i)
            {
                if (i.flag)
                {
                    FRAGMENT_ONLY_A();
                }
            }
            #else
            program3Output vert(program3Input i)
            {
                VERTEX_ONLY_B();
            }
            program4Output frag(program4Input i)
            {
                FRAGMENT_ONLY_B();
            }
            #endif
            ENDHLSL
            """;
        var regions = HlslSurfaceShaderRecognizer.FragmentRegions(text).ToArray();
        Assert.Equal(2, regions.Length);
        Assert.Contains("FRAGMENT_ONLY_A", regions[0]);
        Assert.Contains("FRAGMENT_ONLY_B", regions[1]);
        Assert.All(regions, r => Assert.DoesNotContain("VERTEX_ONLY", r));
        Assert.All(regions, r => Assert.DoesNotContain("#else", r));
    }
}
