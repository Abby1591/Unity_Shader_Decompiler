using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.DXBC.Chunks;

namespace UnityShaderDecompiler.Core;

// Compact, source-derived 03B handoff. The source planner, not the C#
// emitter, decides whether serialized references are ambiguous.
internal sealed class ExactVariantPlan
{
    public ExactVariantPlan() { }
    public int SchemaVersion { get; set; }
    public string Shader { get; set; } = "";
    public string BlobSha256 { get; set; } = "";
    public string MetadataFileSha256 { get; set; } = "";
    public ExactPass[] Passes { get; set; } = [];

    internal static ExactVariantPlan Load(ShaderProject project, string path)
    {
        var plan = JsonSerializer.Deserialize<ExactVariantPlan>(File.ReadAllText(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Empty exact variant plan.");
        static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
        if (plan.SchemaVersion is not (1 or 2 or 3 or 4 or 5))
            throw new InvalidDataException($"Unsupported exact plan schema {plan.SchemaVersion}; expected 1–5 (03I59a).");
        if (plan.Shader != project.Metadata.Name)
            throw new InvalidDataException($"Exact plan shader mismatch: expected '{plan.Shader}', loaded '{project.Metadata.Name}'.");
        var actualBlobHash = Hash(project.Blob);
        if (!string.Equals(plan.BlobSha256, actualBlobHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Exact plan blob SHA256 mismatch: expected {plan.BlobSha256}, loaded {actualBlobHash}.");
        var actualMetadataHash = Hash(File.ReadAllBytes(Path.Combine(project.FolderPath, "metadata.json")));
        if (!string.Equals(plan.MetadataFileSha256, actualMetadataHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Exact plan metadata SHA256 mismatch: expected {plan.MetadataFileSha256}, loaded {actualMetadataHash}.");
        // Schema 4 is deliberately source-bound to the measured Leaves experiment.
        if (plan.SchemaVersion == 4 && (plan.Shader != "CTI/LOD Leaves" ||
            !string.Equals(plan.BlobSha256, "b8d2ef9e8053622dc2d43e6bc0094b34658bd672905f13d92ca7e52f48d827c8", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(plan.MetadataFileSha256, "94c2272fbb6f34299ca582bf710976b1c45a76172201a5d20c84335e5b5a1031", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Schema 4 requires the measured Leaves source.");
        foreach (var pass in plan.Passes)
            foreach (var item in pass.Cases)
                {
                _ = FragmentKeywords(plan.SchemaVersion, item);
                if (plan.SchemaVersion != 5 && (item.HullIndex.HasValue || item.DomainIndex.HasValue || item.GeometryIndex.HasValue))
                    throw new InvalidDataException("Advanced stages require schema 5.");
                if (plan.SchemaVersion == 5) ValidateAdvancedCase(item);
            }
        return plan;
    }

    // A donor is an inventory/signature witness, not an emitted function.
    // All cases (including those outside a probe) are still validated later.
    internal HashSet<int> RequiredProgramIndices(int? probe)
    {
        var result = new HashSet<int>();
        foreach (var pass in Passes)
            for (int i = 0; i < pass.Cases.Length; i++)
                if (probe is null || probe.Value == i)
                {
                    result.Add(pass.Cases[i].VertexIndex);
                    result.Add(pass.Cases[i].FragmentIndex);
                    foreach (var index in new[] { pass.Cases[i].HullIndex, pass.Cases[i].DomainIndex, pass.Cases[i].GeometryIndex })
                        if (index.HasValue) result.Add(index.Value);
                }
        return result;
    }

    internal static void ValidateAdvancedCase(ExactCase item)
    {
        if (item.ProjectedDonorVertexIndex.HasValue || item.ExplicitFragmentKeywords is not null ||
            item.HullIndex.HasValue != item.DomainIndex.HasValue ||
            (item.HullIndex.HasValue && item.GeometryIndex.HasValue) ||
            new int?[] { item.VertexIndex, item.FragmentIndex, item.HullIndex, item.DomainIndex, item.GeometryIndex }.Any(i => i.HasValue && i.Value < 0))
            throw new InvalidDataException("Invalid schema 5 stage chain.");
    }

    // Version 2 is a separate, explicitly experimental handoff. No general
    // keyword substitution and no fallback when an exact fragment exists.
    internal static string[] FragmentKeywords(int schemaVersion, ExactCase item)
    {
        if (item.ExplicitFragmentKeywords is { } explicitKeywords)
        {
            if (schemaVersion != 4 || item.ProjectedDonorVertexIndex is not int explicitDonor ||
                explicitDonor < 0 || explicitDonor == item.VertexIndex ||
                item.Keywords.Distinct(StringComparer.Ordinal).Count() != item.Keywords.Length ||
                explicitKeywords.Distinct(StringComparer.Ordinal).Count() != explicitKeywords.Length ||
                !new[] { "DIRECTIONAL", "SHADOWS_SCREEN", "VERTEXLIGHT_ON", "LIGHTMAP_SHADOW_MIXING" }
                    .All(k => item.Keywords.Contains(k, StringComparer.Ordinal)) ||
                item.Keywords.Any(k => k.StartsWith("STEREO_", StringComparison.Ordinal) ||
                    k is "UNITY_SINGLE_PASS_STEREO" or "PROCEDURAL_INSTANCING_ON" or "LIGHTPROBE_SH" or
                    "LIGHTMAP_ON" or "DIRLIGHTMAP_COMBINED" or "DYNAMICLIGHTMAP_ON" or "SHADOWS_SHADOWMASK") ||
                !explicitKeywords.ToHashSet(StringComparer.Ordinal).SetEquals(item.Keywords.Where(k =>
                    k is not ("VERTEXLIGHT_ON" or "LIGHTMAP_SHADOW_MIXING"))))
                throw new InvalidDataException("Invalid schema 4 native stage route.");
            return explicitKeywords;
        }
        if (item.ProjectedDonorVertexIndex is not int donor) return item.Keywords;
        if (schemaVersion is not (2 or 4) || donor < 0 || donor == item.VertexIndex ||
            !item.Keywords.Contains("VERTEXLIGHT_ON", StringComparer.Ordinal) ||
            item.Keywords.Any(k => k.StartsWith("STEREO_", StringComparison.Ordinal) ||
                k == "UNITY_SINGLE_PASS_STEREO"))
            throw new InvalidDataException("Invalid experimental stage-pair projection.");
        return item.Keywords.Where(k => k != "VERTEXLIGHT_ON").ToArray();
    }

    // Schema 3: experimental, conservative stage-domain projection. Only the
    // three explicitly supported stage-local keywords may differ. The domains
    // MUST come from the actual pass candidates, never from a supplied plan.
    internal static (string[] Vertex, string[] Fragment) StageDomainKeywords(
        ExactCase item, IEnumerable<string> vertexDomain, IEnumerable<string> fragmentDomain)
    {
        var vd = vertexDomain.ToHashSet(StringComparer.Ordinal);
        var fd = fragmentDomain.ToHashSet(StringComparer.Ordinal);
        var active = item.Keywords.ToHashSet(StringComparer.Ordinal);
        if (item.ProjectedDonorVertexIndex.HasValue || active.Count != item.Keywords.Length ||
            !active.IsSubsetOf(vd.Union(fd)) ||
            vd.Except(fd).Any(k => k != "VERTEXLIGHT_ON") ||
            fd.Except(vd).Any(k => k is not ("_EMISSION" or "_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A")) ||
            vd.Union(fd).Any(k => k.StartsWith("STEREO_", StringComparison.Ordinal) || k == "UNITY_SINGLE_PASS_STEREO"))
            throw new InvalidDataException("Invalid experimental stage-domain projection.");
        return (item.Keywords.Where(vd.Contains).ToArray(), item.Keywords.Where(fd.Contains).ToArray());
    }

    internal static bool IdenticalVertexOutputs(List<SignatureElement>? a, List<SignatureElement>? b)
    {
        if (a is null || b is null || a.Count == 0 || a.Count != b.Count) return false;
        static string Key(SignatureElement e) =>
            $"{e.SemanticName.ToUpperInvariant()}:{e.SemanticIndex}:{e.SystemValue}:{e.ComponentType}:{e.Register}:{e.Mask}:{e.ReadWriteMask}:{e.Stream}";
        return a.Select(Key).SequenceEqual(b.Select(Key), StringComparer.Ordinal);
    }

    internal static void ValidateNativeRouteEvidence(bool hasIntermediateFragment, bool identicalDxbc,
        bool identicalBinding, bool originalExactDonor)
    {
        if (hasIntermediateFragment || !identicalDxbc || !identicalBinding || !originalExactDonor)
            throw new InvalidDataException("Schema 4 native route lacks identical donor evidence.");
    }

    internal static void ValidateProjectionInventory(bool hasExactFragment, bool fragmentUsesVertexLight,
        bool identicalVertexOutputs)
    {
        if (hasExactFragment || fragmentUsesVertexLight || !identicalVertexOutputs)
            throw new InvalidDataException("Experimental projection lacks the required stage evidence.");
    }

    internal static string Guard(IEnumerable<string> active, IEnumerable<string> domain)
    {
        var enabled = active.ToHashSet(StringComparer.Ordinal);
        var all = domain.ToHashSet(StringComparer.Ordinal);
        if (!enabled.IsSubsetOf(all) || all.Any(k => !Regex.IsMatch(k, @"\A[A-Za-z_][A-Za-z0-9_]*\z")))
            throw new InvalidDataException("Invalid exact variant keyword domain.");
        return all.Count == 0 ? "1" : string.Join(" && ", all.OrderBy(k => k, StringComparer.Ordinal)
            .Select(k => (enabled.Contains(k) ? "" : "!") + $"defined({k})"));
    }

    // Same limited user-varying mask/type/register check as 03A/03B.
    // Does NOT prove system value or interpolation-mode compatibility.
    internal static bool UserVaryingsCompatible(List<SignatureElement>? outputs, List<SignatureElement>? inputs)
    {
        if (outputs is null || inputs is null) return false;
        foreach (var input in inputs.Where(e => e.SystemValue == 0))
        {
            int mask = 0;
            foreach (var output in outputs.Where(e => e.SystemValue == 0 &&
                string.Equals(e.SemanticName, input.SemanticName, StringComparison.OrdinalIgnoreCase) &&
                e.SemanticIndex == input.SemanticIndex && e.Register == input.Register &&
                e.ComponentType == input.ComponentType)) mask |= output.Mask;
            if ((input.Mask & ~mask) != 0) return false;
        }
        return true;
    }
}

internal sealed class ExactPass
{
    public ExactPass() { }
    public int SubShader { get; set; }
    public int PassIndex { get; set; }
    public string[] Domain { get; set; } = [];
    public int ObservedCount { get; set; }
    public ExactCase[] Cases { get; set; } = [];
}
internal sealed class ExactCase
{
    public ExactCase() { }
    public string[] Keywords { get; set; } = [];
    public string Guard { get; set; } = "";
    public int VertexIndex { get; set; }
    public int FragmentIndex { get; set; }
    public int? HullIndex { get; set; }
    public int? DomainIndex { get; set; }
    public int? GeometryIndex { get; set; }
    public int? ProjectedDonorVertexIndex { get; set; }
    public string[]? ExplicitFragmentKeywords { get; set; }
}
