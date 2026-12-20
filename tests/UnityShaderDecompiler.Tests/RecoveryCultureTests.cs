using System.Globalization;
using System.Text.Json;
using UnityShaderDecompiler.Core.Hlsl.Ast;

namespace UnityShaderDecompiler.Tests;

public class RecoveryCultureTests
{
    [Theory]
    [InlineData("pl-PL")]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    public void ShaderLabNumbersIgnoreCallerCulture(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            using var json = JsonDocument.Parse("""{"x":0.125,"y":-0.25,"z":0.5,"w":1}""");
            var shader = new HlslShaderNode { Name = "Test/Culture" };
            shader.Properties.Add(new HlslPropertyNode { Name="_Range", Kind=HlslPropertyKind.Range,
                Range=(0.01f, 1.5f), DefaultComponents=[0.5f,0,0,0] });
            shader.Properties.Add(new HlslPropertyNode { Name="_Color", Kind=HlslPropertyKind.Color,
                DefaultComponents=[0.2f,0.2f,0.2f,1] });
            shader.Properties.Add(new HlslPropertyNode { Name="_Scalar", Kind=HlslPropertyKind.Float,
                DefaultValue=json.RootElement });
            shader.Properties.Add(new HlslPropertyNode { Name="_Vector", Kind=HlslPropertyKind.Vector,
                DefaultValue=json.RootElement });
            var sub = new HlslSubShaderNode(); shader.SubShaders.Add(sub);
            sub.Passes.Add(new HlslPassNode { State = new HlslRenderState { OffsetFactor=-0.5f, OffsetUnits=1.25f } });
            string actual = HlslPrettyPrinter.Print(shader);
            Assert.Contains("_Range (\"_Range\", Range(0.01, 1.5)) = 0.5", actual);
            Assert.Contains("_Color (\"_Color\", Color) = (0.2,0.2,0.2,1)", actual);
            Assert.Contains("_Scalar (\"_Scalar\", Float) = 0.125", actual);
            Assert.Contains("_Vector (\"_Vector\", Vector) = (0.125,-0.25,0.5,1)", actual);
            Assert.Contains("Offset -0.5, 1.25", actual);
            Assert.Equal(culture, CultureInfo.CurrentCulture.Name);
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            Assert.Equal(HlslPrettyPrinter.Print(shader), actual);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData("pl-PL")]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    public void FixtureOutputIsIndependentOfCulture(string culture)
    {
        // Bypass FixtureCache: it would hide per-call culture dependence.
        var previous = CultureInfo.CurrentCulture;
        try
        {
            var options = new UnityShaderDecompiler.Core.DecompileOptions { Verbose=false };
            string folder = TestPaths.FixtureFolder("Corpus_01 Properties");
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            string expected = UnityShaderDecompiler.Core.Decompiler.DecompileFolder(folder, options).ShaderText;
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            string actual = UnityShaderDecompiler.Core.Decompiler.DecompileFolder(folder, options).ShaderText;
            Assert.Equal(expected, actual);
            Assert.Equal(culture, CultureInfo.CurrentCulture.Name);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }
}
