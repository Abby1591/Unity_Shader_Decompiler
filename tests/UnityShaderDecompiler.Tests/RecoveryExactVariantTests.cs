using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Cli;
using UnityShaderDecompiler.Core;
using UnityShaderDecompiler.Core.DXBC.Chunks;
using UnityShaderDecompiler.Core.Hlsl.Ast;

namespace UnityShaderDecompiler.Tests;

public class RecoveryExactVariantTests
{
    [Fact]
    public void GuardIncludesPositiveAndNegativeKeywordsInOrdinalOrder()
    {
        Assert.Equal("defined(A) && !defined(B)", ExactVariantPlan.Guard(["A"], ["B", "A"]));
        Assert.Equal("!defined(A) && !defined(B)", ExactVariantPlan.Guard([], ["B", "A"]));
        Assert.Equal("1", ExactVariantPlan.Guard([], []));
    }

    [Theory]
    [InlineData("A-B")]
    [InlineData("A\n#error bad")]
    [InlineData("0KEY")]
    public void InvalidMacroIsRejected(string name) =>
        Assert.Throws<InvalidDataException>(() => ExactVariantPlan.Guard([], [name]));

    [Fact]
    public void UnknownActiveMacroIsRejected() =>
        Assert.Throws<InvalidDataException>(() => ExactVariantPlan.Guard(["X"], ["A"]));

    private static SignatureElement Element(byte mask, uint type = 3, uint register = 1, uint system = 0) =>
        new() { SemanticName = "TEXCOORD", SemanticIndex = 0, Mask = mask,
            ComponentType = type, Register = register, SystemValue = system };

    [Fact]
    public void UserVaryingMaskCanBeSubset()
    {
        Assert.True(ExactVariantPlan.UserVaryingsCompatible([Element(15)], [Element(3)]));
        Assert.True(ExactVariantPlan.UserVaryingsCompatible([Element(1), Element(2)], [Element(3)]));
        Assert.True(ExactVariantPlan.UserVaryingsCompatible([], [Element(1, system: 1)]));
    }

    [Fact]
    public void UserVaryingTypeMaskRegisterAndMissingSignaturesReject()
    {
        Assert.False(ExactVariantPlan.UserVaryingsCompatible([Element(1)], [Element(3)]));
        Assert.False(ExactVariantPlan.UserVaryingsCompatible([Element(3, type: 1)], [Element(3)]));
        Assert.False(ExactVariantPlan.UserVaryingsCompatible([Element(3, register: 2)], [Element(3)]));
        Assert.False(ExactVariantPlan.UserVaryingsCompatible(null, []));
    }

    [Fact]
    public void GroupsKeepEveryExactGuardAndNoFallbackBody()
    {
        var a = new HlslExactVariantCase(0, "!defined(A)", [], 1, 2, new());
        var b = new HlslExactVariantCase(1, "defined(A)", ["A"], 3, 4, new());
        var sb = new StringBuilder();
        HlslPrettyPrinter.WriteExactVariantGroups(sb, [("body\n", new List<HlslExactVariantCase>{a,b})]);
        Assert.Contains("#if (!defined(A)) || (defined(A))", sb.ToString());
        Assert.Contains("#else\n            #error RECOVERY_03C_UNRESOLVED_KEYWORD_STATE", sb.ToString());
        Assert.Contains("case 0: VS=1 PS=2", sb.ToString());
        Assert.Contains("case 1: VS=3 PS=4", sb.ToString());
        Assert.DoesNotContain("#pragma multi_compile", sb.ToString());
    }

    [Fact]
    public void EmptyGroupsReject() => Assert.Throws<InvalidOperationException>(() =>
        HlslPrettyPrinter.WriteExactVariantGroups(new StringBuilder(), []));

    [Fact]
    public void ProbeRequiresPlan()
    {
        var result = CliCommand.Create().Parse(["--exact-variant-probe", "0"]);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void PlanAndProbeAreOptIn()
    {
        Assert.Null(new DecompileOptions().ExactVariantPlanPath);
        Assert.Null(new DecompileOptions().ExactVariantProbe);
        var result = CliCommand.Create().Parse([]);
        Assert.Null(result.GetValue(CliOptions.ExactVariantPlan));
        Assert.Null(result.GetValue(CliOptions.ExactVariantProbe));
    }

    private static string Corpus01Plan(ShaderProject project, TempDirectory dir, bool stale = false)
    {
        var plan = new ExactVariantPlan
        {
            SchemaVersion = 1, Shader = project.Metadata.Name,
            BlobSha256 = Convert.ToHexString(SHA256.HashData(project.Blob)),
            MetadataFileSha256 = stale ? "invalid" : Convert.ToHexString(SHA256.HashData(
                File.ReadAllBytes(Path.Combine(project.FolderPath, "metadata.json")))),
            Passes = [new ExactPass { SubShader = 0, PassIndex = 0, ObservedCount = 1,
                Cases = [new ExactCase { Guard = "1", VertexIndex = 1, FragmentIndex = 3 }] }]
        };
        string path = Path.Combine(dir.Path, "plan.json");
        File.WriteAllText(path, JsonSerializer.Serialize(plan));
        return path;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Corpus01_ExactEmissionUsesRealPairAndLocalResources(bool probe)
    {
        using var dir = new TempDirectory();
        var project = ShaderProject.LoadFromFolder(TestPaths.FixtureFolder("Corpus_01 Properties"));
        var path = Corpus01Plan(project, dir);
        var result = Decompiler.Decompile(project, new DecompileOptions
        {
            ExactVariantPlanPath = path, ExactVariantProbe = probe ? 0 : null,
            OutRoot = dir.Path, Verbose = false, FailOnError = true
        });
        var pass = Assert.Single(result.Passes);
        var c = Assert.Single(pass.ExactVariantCases);
        Assert.Equal(1, c.VertexIndex);
        Assert.Equal(3, c.FragmentIndex);
        Assert.Empty(pass.Resources);
        Assert.NotEmpty(c.Body.Resources);
        Assert.Contains("#pragma vertex vert", result.ShaderText);
        Assert.Contains("#pragma fragment frag", result.ShaderText);
        Assert.Contains("Texture2D _BaseMap", result.ShaderText);
        if (probe)
        {
            Assert.Contains("Exact probe 0: VS=1 PS=3", result.ShaderText);
            Assert.DoesNotContain("RECOVERY_03C_UNRESOLVED_KEYWORD_STATE", result.ShaderText);
            Assert.EndsWith("_ExactProbe0.shader", result.OutputPath);
        }
        else
        {
            Assert.Contains("#if (1)", result.ShaderText);
            Assert.Contains("#error RECOVERY_03C_UNRESOLVED_KEYWORD_STATE", result.ShaderText);
            Assert.EndsWith("_ExactDispatch.shader.txt", result.OutputPath);
            Assert.True(result.ShaderText.IndexOf("#if (1)", StringComparison.Ordinal) <
                result.ShaderText.IndexOf("Texture2D _BaseMap", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void StaleMetadataFingerprintRejectsBeforeDecompilation()
    {
        using var dir = new TempDirectory();
        var project = ShaderProject.LoadFromFolder(TestPaths.FixtureFolder("Corpus_01 Properties"));
        var path = Corpus01Plan(project, dir, stale: true);
        Assert.Throws<InvalidDataException>(() => Decompiler.Decompile(project,
            new DecompileOptions { ExactVariantPlanPath = path, Verbose = false }));
    }
}
