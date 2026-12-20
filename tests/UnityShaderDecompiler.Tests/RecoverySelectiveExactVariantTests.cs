using System.Security.Cryptography;
using System.Text.Json;
using UnityShaderDecompiler.Cli;
using UnityShaderDecompiler.Core;
using UnityShaderDecompiler.Core.DXBC.Metadata;

namespace UnityShaderDecompiler.Tests;

public class RecoverySelectiveExactVariantTests
{
    // Real fixture: 16 VS + 8 PS, with a stage-local VERTEXLIGHT_ON.
    private const string Fixture = "Corpus_04 Vertex Fragment";
    private static readonly string[] Domain = ["DIRECTIONAL", "FOG_LINEAR", "LIGHTPROBE_SH", "SHADOWS_SCREEN", "VERTEXLIGHT_ON"];

    private static ExactCase Pair(int v, int f, string[] keywords, int? donor = null) => new()
    {
        VertexIndex = v, FragmentIndex = f, Keywords = keywords,
        Guard = ExactVariantPlan.Guard(keywords, Domain), ProjectedDonorVertexIndex = donor
    };

    private static string WritePlan(ShaderProject project, TempDirectory dir, int schema, ExactCase[] cases, int observed = 16)
    {
        var plan = new ExactVariantPlan
        {
            SchemaVersion = schema, Shader = project.Metadata.Name,
            BlobSha256 = Convert.ToHexString(SHA256.HashData(project.Blob)),
            MetadataFileSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(project.FolderPath, "metadata.json")))),
            Passes = [new ExactPass { SubShader = 0, PassIndex = 0, Domain = Domain,
                ObservedCount = observed, Cases = cases }]
        };
        string path = Path.Combine(dir.Path, "plan.json");
        File.WriteAllText(path, JsonSerializer.Serialize(plan));
        return path;
    }

    private static DecompilationResult Run(ShaderProject project, string path, bool full = false, int? probe = null, bool strict = true) =>
        Decompiler.Decompile(project, new DecompileOptions
        {
            ExactVariantPlanPath = path, ExactVariantFullScan = full, ExactVariantProbe = probe,
            Verbose = false, FailOnError = strict, CompactLog = true
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Schema1_FullAndSelectiveHaveIdenticalShaderText(bool probe)
    {
        using var dir = new TempDirectory();
        var project = ShaderProject.LoadFromFolder(TestPaths.FixtureFolder(Fixture));
        string path = WritePlan(project, dir, 1,
            [Pair(1,21,["DIRECTIONAL"]), Pair(2,22,["DIRECTIONAL","LIGHTPROBE_SH"])]);
        int? ordinal = probe ? 0 : null;
        var fast = Run(project, path, probe: ordinal);
        var full = Run(ShaderProject.LoadFromFolder(project.FolderPath), path, full: true, probe: ordinal);
        Assert.Equal(full.ShaderText, fast.ShaderText);
        Assert.Equal(24, full.InitialIrRuns);
        Assert.Equal(probe ? 2 : 4, fast.InitialIrRuns);
        Assert.Equal(probe ? 22 : 20, fast.InventoryOnlyPrograms);
        Assert.Equal(probe ? new[] {1,21} : new[] {1,2,21,22}, fast.Subprograms.Select(c => c.Index).ToArray());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void ProjectedPairDoesNotMaterializeItsInventoryOnlyDonor(int schema)
    {
        using var dir = new TempDirectory();
        var project = ShaderProject.LoadFromFolder(TestPaths.FixtureFolder(Fixture));
        string path = WritePlan(project, dir, schema,
            [Pair(5,21,["DIRECTIONAL","VERTEXLIGHT_ON"], schema == 2 ? 1 : null)]);
        var fast = Run(project, path);
        var full = Run(ShaderProject.LoadFromFolder(project.FolderPath), path, full: true);
        Assert.Equal(full.ShaderText, fast.ShaderText);
        Assert.Equal(2, fast.InitialIrRuns);
        Assert.Equal(22, fast.InventoryOnlyPrograms);
        Assert.Equal(new[] {5,21}, fast.Subprograms.Select(c => c.Index).ToArray());
        Assert.True(Assert.Single(Assert.Single(fast.Passes).ExactVariantCases).IsProjected);
    }

    [Fact]
    public void SharedFragmentStillIsolatesPerPair()
    {
        using var dir = new TempDirectory();
        var project = ShaderProject.LoadFromFolder(TestPaths.FixtureFolder(Fixture));
        string path = WritePlan(project, dir, 3,
            [Pair(1,21,["DIRECTIONAL"]), Pair(5,21,["DIRECTIONAL","VERTEXLIGHT_ON"])]);
        var fast = Run(project,path);
        var full = Run(ShaderProject.LoadFromFolder(project.FolderPath),path,full:true);
        Assert.Equal(full.ShaderText, fast.ShaderText);
        Assert.Equal(3, fast.InitialIrRuns);
        var cases = Assert.Single(fast.Passes).ExactVariantCases;
        Assert.Equal(2, cases.Count);
        Assert.NotSame(cases[0].Body.FragmentFunction, cases[1].Body.FragmentFunction);
    }

    [Fact]
    public void ProbeStillValidatesAnUnselectedCase()
    {
        using var dir = new TempDirectory();
        var project = ShaderProject.LoadFromFolder(TestPaths.FixtureFolder(Fixture));
        // VS3 has SHADOWS_SCREEN, not LIGHTPROBE_SH. It must not be hidden by probe 0.
        string path = WritePlan(project, dir, 1,
            [Pair(1,21,["DIRECTIONAL"]), Pair(3,22,["DIRECTIONAL","LIGHTPROBE_SH"])]);
        Assert.Contains("candidate mismatch", Assert.Throws<InvalidDataException>(() => Run(project,path,probe:0)).Message);
    }

    [Fact]
    public void InventoryOnlyKeywordsStillCountTowardsDomain()
    {
        using var dir = new TempDirectory();
        var project = ShaderProject.LoadFromFolder(TestPaths.FixtureFolder(Fixture));
        string path = WritePlan(project, dir, 1, [Pair(1,21,["DIRECTIONAL"])], observed: 1);
        Assert.Contains("domain mismatch", Assert.Throws<InvalidDataException>(() => Run(project,path)).Message);
    }

    [Fact]
    public void WrongInventoryOnlyDonorStillRejects()
    {
        using var dir = new TempDirectory();
        var project = ShaderProject.LoadFromFolder(TestPaths.FixtureFolder(Fixture));
        string path = WritePlan(project, dir, 2, [Pair(5,21,["DIRECTIONAL","VERTEXLIGHT_ON"],2)]);
        Assert.Contains("candidate mismatch", Assert.Throws<InvalidDataException>(() => Run(project,path)).Message);
    }

    [Fact]
    public void MalformedUnselectedDxbcStillRejectsInStrictMode()
    {
        using var dir = new TempDirectory();
        var project = ShaderProject.LoadFromFolder(TestPaths.FixtureFolder(Fixture));
        using var reader = new BinaryReader(new MemoryStream(project.Blob));
        var program = new AssetStudio.ShaderProgram(reader, [2022,3,62]);
        program.Read(reader, 0);
        var dxbc = UnityShaderDecompiler.Core.DXBC.Extraction.UnityShaderBlob.Parse(program.m_SubPrograms[2].m_ProgramCode).Dxbc;
        int start = project.Blob.AsSpan(program.entries[2].Offset, program.entries[2].Length).IndexOf(dxbc);
        Assert.True(start >= 0);
        int offset = program.entries[2].Offset + start;
        // First chunk pointer outside the container, even though VS2 is not emitted.
        BitConverter.GetBytes(BitConverter.ToUInt32(dxbc,24)).CopyTo(project.Blob, offset + 32);
        string path = WritePlan(project, dir, 1, [Pair(1,21,["DIRECTIONAL"])]);
        Assert.Throws<InvalidDataException>(() => Run(project,path));
    }

    [Fact]
    public void ExplicitStageDumpRetainsFullScan()
    {
        using var dir = new TempDirectory();
        var project = ShaderProject.LoadFromFolder(TestPaths.FixtureFolder(Fixture));
        string path = WritePlan(project, dir, 1, [Pair(1,21,["DIRECTIONAL"])]);
        var result = Decompiler.Decompile(project, new DecompileOptions
        {
            ExactVariantPlanPath = path, DumpStages = true, Verbose = false, CompactLog = true
        });
        Assert.Equal(24, result.InitialIrRuns);
        Assert.Equal(0, result.InventoryOnlyPrograms);
        Assert.All(result.Subprograms, c => Assert.NotEmpty(c.Pipeline.StageDumps));
    }

    [Fact]
    public void FullScanRequiresPlan()
    {
        Assert.NotEmpty(CliCommand.Create().Parse(["--exact-variant-full-scan"]).Errors);
        var project = ShaderProject.LoadFromFolder(TestPaths.FixtureFolder(Fixture));
        Assert.Throws<ArgumentException>(() => Decompiler.Decompile(project,
            new DecompileOptions { ExactVariantFullScan = true, Verbose = false }));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void FramingInventoryMatchesStrictOperandDecode(int schema)
    {
        using var dir = new TempDirectory();
        var project = ShaderProject.LoadFromFolder(TestPaths.FixtureFolder(Fixture));
        ExactCase item = schema == 1 ? Pair(1,21,["DIRECTIONAL"]) :
            Pair(5,21,["DIRECTIONAL","VERTEXLIGHT_ON"], schema == 2 ? 1 : null);
        string path = WritePlan(project, dir, schema, [item]);
        var lean = Run(project, path, strict: false);
        var strict = Run(project, path);
        Assert.Equal(strict.ShaderText, lean.ShaderText);
        Assert.Equal(2, lean.FullDxbcDecodes);
        Assert.Equal(22, lean.InventoryDxbcScans);
        Assert.Equal(24, strict.FullDxbcDecodes);
        Assert.Equal(0, strict.InventoryDxbcScans);
        Assert.Equal(2, lean.InitialIrRuns);
        Assert.Equal(22, lean.InventoryOnlyPrograms);
    }

    [Fact]
    public void FramingProbeStillValidatesUnselectedCase()
    {
        using var dir = new TempDirectory();
        var project = ShaderProject.LoadFromFolder(TestPaths.FixtureFolder(Fixture));
        string path = WritePlan(project, dir, 1,
            [Pair(1,21,["DIRECTIONAL"]), Pair(3,22,["DIRECTIONAL","LIGHTPROBE_SH"])]);
        Assert.Contains("candidate mismatch", Assert.Throws<InvalidDataException>(() =>
            Run(project, path, probe: 0, strict: false)).Message);
    }

    [Fact]
    public void SelectionDeduplicatesAcrossPassesAndDoesNotIncludeDonors()
    {
        var plan = new ExactVariantPlan { Passes = [
            new ExactPass { Cases = [Pair(5,21,["DIRECTIONAL","VERTEXLIGHT_ON"],1), Pair(2,22,["DIRECTIONAL","LIGHTPROBE_SH"])] },
            new ExactPass { Cases = [Pair(5,21,["DIRECTIONAL","VERTEXLIGHT_ON"],1), Pair(3,23,["DIRECTIONAL","SHADOWS_SCREEN"])] }
        ] };
        Assert.True(plan.RequiredProgramIndices(null).SetEquals([5,21,2,22,3,23]));
        Assert.True(plan.RequiredProgramIndices(0).SetEquals([5,21]));
        Assert.True(plan.RequiredProgramIndices(1).SetEquals([2,22,3,23]));
    }
}
