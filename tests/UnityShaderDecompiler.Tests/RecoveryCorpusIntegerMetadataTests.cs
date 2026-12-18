namespace UnityShaderDecompiler.Tests;

public class RecoveryCorpusIntegerMetadataTests
{
    [Fact]
    public void Properties_RecoversSignedIntAtOriginalOffset()
    {
        var result = FixtureCache.Decompile("Corpus_01 Properties");
        Assert.Contains("int _Int : packoffset(c3.y);", result.ShaderText);
    }
}
