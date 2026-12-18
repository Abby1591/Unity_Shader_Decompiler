using System.Text;
using System.Text.RegularExpressions;
using UnityShaderDecompiler.Core.Hlsl.Ast;

namespace UnityShaderDecompiler.Tests;

public class RecoveryVariantDedupTests
{
    private static string Body(int id, string value = "1", string semantic = "SV_POSITION") => $$"""
            struct program{{id}}Input
            {
                uint vertexID : SV_VertexID;
            };
            struct program{{id}}Output
            {
                float4 position : {{semantic}};
            };
            program{{id}}Output vert(program{{id}}Input i)
            {
                program{{id}}Output o = (program{{id}}Output)0;
                o.position = {{value}};
                return o;
            }
        """ + "\n";

    [Fact]
    public void GeneratedStructIdentifiersAreNotARealVariantDifference()
    {
        Assert.Equal(HlslPrettyPrinter.RecoveredVariantBodyKey(Body(1)),
            HlslPrettyPrinter.RecoveredVariantBodyKey(Body(2)));
    }

    private static string WithLineEndings(string body, string lineEnding) =>
        body.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\n", lineEnding, StringComparison.Ordinal);

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void DeduplicationWorksWithExplicitLineEndings(string lineEnding)
    {
        string fallback = WithLineEndings(Body(1), lineEnding);
        string same = WithLineEndings(Body(2), lineEnding);
        string different = WithLineEndings(Body(3, "2"), lineEnding);
        Assert.Equal(HlslPrettyPrinter.RecoveredVariantBodyKey(fallback),
            HlslPrettyPrinter.RecoveredVariantBodyKey(same));
        Assert.NotEqual(HlslPrettyPrinter.RecoveredVariantBodyKey(fallback),
            HlslPrettyPrinter.RecoveredVariantBodyKey(different));
        var sb = new StringBuilder();
        Assert.Equal(1, HlslPrettyPrinter.WriteRecoveredVariantBodies(sb,
            [("defined(A)", same)], fallback));
        Assert.DoesNotContain("#if", sb.ToString());
        Assert.EndsWith(fallback, sb.ToString());
    }

    [Fact]
    public void MixedLineEndingsDoNotAffectGeneratedTypeComparison()
    {
        string lf = WithLineEndings(Body(1), "\n");
        string crlf = WithLineEndings(Body(2), "\r\n");
        string mixed = crlf[..^2] + "\n";
        string key = HlslPrettyPrinter.RecoveredVariantBodyKey(lf);
        Assert.Equal(key, HlslPrettyPrinter.RecoveredVariantBodyKey(crlf));
        Assert.Equal(key, HlslPrettyPrinter.RecoveredVariantBodyKey(mixed));
    }

    [Fact]
    public void RawFallbackPreservesUnknownIdentifierUseAndLineEndings()
    {
        string body = WithLineEndings(
            Body(1).Replace("o.position = 1;", "o.position = program1Input.Load(0);"),
            "\r\n");
        Assert.Equal("raw\0" + body, HlslPrettyPrinter.RecoveredVariantBodyKey(body));
    }

    [Fact]
    public void LiteralAndSemanticDifferencesAreNotMerged()
    {
        var key = HlslPrettyPrinter.RecoveredVariantBodyKey(Body(1));
        Assert.NotEqual(key, HlslPrettyPrinter.RecoveredVariantBodyKey(Body(2, "2")));
        Assert.NotEqual(key, HlslPrettyPrinter.RecoveredVariantBodyKey(Body(2, semantic: "TEXCOORD0")));
    }

    [Fact]
    public void UnexpectedGeneratedIdentifierUsePreventsRenaming()
    {
        string a = Body(1).Replace("o.position = 1;", "o.position = program1Input.Load(0);");
        string b = Body(2).Replace("o.position = 1;", "o.position = program2Input.Load(0);");
        Assert.NotEqual(HlslPrettyPrinter.RecoveredVariantBodyKey(a), HlslPrettyPrinter.RecoveredVariantBodyKey(b));
    }

    [Fact]
    public void IdenticalFallbackEliminatesTheBranch()
    {
        var sb = new StringBuilder();
        Assert.Equal(1, HlslPrettyPrinter.WriteRecoveredVariantBodies(sb, [("defined(A)", Body(2))], Body(1)));
        Assert.DoesNotContain("#if", sb.ToString());
        Assert.Contains("program1Output vert", sb.ToString());
        Assert.DoesNotContain("program2Output", sb.ToString());
    }

    [Fact]
    public void AdjacentEqualBranchesShareBodyButRetainBothPredicates()
    {
        var sb = new StringBuilder();
        Assert.Equal(1, HlslPrettyPrinter.WriteRecoveredVariantBodies(sb,
            [("defined(A)", Body(2,"2")), ("defined(B)", Body(3,"2"))], Body(1)));
        Assert.Contains("#if (defined(A)) || (defined(B))", sb.ToString());
        Assert.Contains("#else", sb.ToString());
        Assert.Single(Regex.Matches(sb.ToString(), "o.position = 2;"));
    }

    [Fact]
    public void EarlyBaseEquivalentBranchStillShadowsLaterBranch()
    {
        var sb = new StringBuilder();
        Assert.Equal(1, HlslPrettyPrinter.WriteRecoveredVariantBodies(sb,
            [("defined(A) && defined(B)", Body(2)), ("defined(A)", Body(3,"2")), ("defined(B)", Body(4))], Body(1)));
        Assert.Contains("#if defined(A) && defined(B)", sb.ToString());
        Assert.Contains("#elif defined(A)", sb.ToString());
        Assert.DoesNotContain("#elif defined(B)", sb.ToString());
    }

    [Fact]
    public void NonAdjacentBodiesAreNotReordered()
    {
        var sb = new StringBuilder();
        Assert.Equal(0, HlslPrettyPrinter.WriteRecoveredVariantBodies(sb,
            [("defined(A)", Body(2,"2")), ("defined(B)", Body(3,"3")), ("defined(C)", Body(4,"2"))], Body(1)));
        Assert.Contains("#if defined(A)", sb.ToString());
        Assert.Contains("#elif defined(B)", sb.ToString());
        Assert.Contains("#elif defined(C)", sb.ToString());
    }

    private static HlslFunctionNode Stage(HlslShaderStage stage, string name, int id, string semantic, List<HlslStructNode> structs)
    {
        var input = new HlslStructNode { Name = $"program{id}Input" };
        input.Fields.Add(new HlslFieldNode { Name = "position", TypeHint = "float4", Semantic = "POSITION" });
        var output = new HlslStructNode { Name = $"program{id}Output" };
        output.Fields.Add(new HlslFieldNode { Name = "position", TypeHint = "float4", Semantic = semantic });
        structs.Add(input); structs.Add(output);
        return new HlslFunctionNode { Name = name, Stage = stage, InputStruct = input, OutputStruct = output };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PrinterEmitsOnePragmaPerStagePerPassAndPreservesKeywords(bool identical)
    {
        var shader = new HlslShaderNode { Name = "Test/VariantDedup" };
        var sub = new HlslSubShaderNode(); shader.SubShaders.Add(sub);
        for (int p = 0; p < 2; p++)
        {
            var pass = new HlslPassNode(); sub.Passes.Add(pass);
            pass.VertexFunction = Stage(HlslShaderStage.Vertex,"vert",1,"SV_POSITION",pass.Structs);
            pass.FragmentFunction = Stage(HlslShaderStage.Fragment,"frag",2,"SV_Target",pass.Structs);
            pass.FoldedKeywords.Add("TEST_ON");
            var v = new HlslPassVariant(); v.Keywords.Add("TEST_ON"); pass.Variants.Add(v);
            v.VertexFunction = Stage(HlslShaderStage.Vertex,"vert",3,"SV_POSITION",v.Structs);
            v.FragmentFunction = Stage(HlslShaderStage.Fragment,"frag",4,identical ? "SV_Target" : "SV_Target1",v.Structs);
        }
        string text = HlslPrettyPrinter.Print(shader, fuseTemps:false);
        Assert.Equal(2, Regex.Matches(text, "#pragma vertex vert").Count);
        Assert.Equal(2, Regex.Matches(text, "#pragma fragment frag").Count);
        Assert.Equal(2, Regex.Matches(text, "#pragma multi_compile _ TEST_ON").Count);
        Assert.Equal(identical ? 0 : 2, Regex.Matches(text, "#if defined\\(TEST_ON\\)").Count);
        Assert.Equal(identical ? 2 : 4, Regex.Matches(text, @"\bvert\(program").Count);
        Assert.All(sub.Passes, p => Assert.Single(p.Variants)); // no destructive AST dedup
    }
}
