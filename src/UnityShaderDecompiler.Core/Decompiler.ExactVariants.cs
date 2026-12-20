using System.Text.Json;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using UnityShaderDecompiler.Core.DXBC;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.DXBC.Chunks;
using UnityShaderDecompiler.Core.Analysis;

namespace UnityShaderDecompiler.Core;

public static partial class Decompiler
{
    // No instruction graph or AST is kept for inventory-only candidates.
    private sealed record ExactVariantCandidate(int Index, HlslShaderStage Stage,
        string[] Keywords, string[] LocalKeywords,
        List<SignatureElement>? InputSignature, List<SignatureElement>? OutputSignature, string? DxbcHash);

    private static void BuildExactVariantPasses(HlslShaderNode shader,
        List<DecompiledSubprogram> candidates, IReadOnlyDictionary<int, ExactVariantCandidate> inventory,
        ExactVariantPlan plan, ShaderMetadata metadata, int? probe, TextWriter log)
    {
        var byIndex = candidates.ToDictionary(c => c.Index);
        var attached = new HashSet<int>();
        DecompiledSubprogram Isolate(DecompiledSubprogram c, IReadOnlyDictionary<IRStorageLocation,uint[]>? linkedInputs = null)
        {
            if (linkedInputs is null && attached.Add(c.Index)) return c;
            // Naming and fusion mutate the AST (including registers). A shared
            // blob index used by another pass must have a fresh IR and AST.
            var dxbc = new DxbcFile();
            dxbc.Load(c.DxbcBytes);
            var pipeline = linkedInputs is null ? IRPipeline.Run(dxbc, false, true)
                : IRPipeline.RunWithLinkedInputs(dxbc, linkedInputs);
            var function = HlslAstBuilder.BuildFunction($"program{c.Index}", c.ProgramType,
                pipeline.Program.Declarations, pipeline.Blocks, dxbc.InputSignature,
                dxbc.OutputSignature, dxbc.PatchConstantSignature)
                ?? throw new InvalidDataException("Unable to isolate shared variant function.");
            return new DecompiledSubprogram { Index = c.Index, Stage = c.Stage, Function = function,
                Pipeline = pipeline, Dxbc = dxbc, DxbcBytes = c.DxbcBytes, Header = c.Header,
                InputSignature = c.InputSignature, OutputSignature = c.OutputSignature,
                InputInterpolators = c.InputInterpolators, OutputInterpolators = c.OutputInterpolators,
                Keywords = c.Keywords, LocalKeywords = c.LocalKeywords, ProgramType = c.ProgramType };
        }
        var shells = shader.SubShaders.SelectMany((ss, si) => ss.Passes.Select((p, pi) => (si, pi, p))).ToArray();
        if (shells.Length != plan.Passes.Length || (plan.SchemaVersion != 5 && shells.Any(s => !string.IsNullOrEmpty(s.p.GrabPassName))))
            throw new InvalidDataException("03C requires matching pass inventory without GrabPass.");
        for (int i = 0; i < shells.Length; i++)
        {
            var (si, pi, pass) = shells[i];
            var pp = plan.Passes[i];
            if (pp.SubShader != si || pp.PassIndex != pi || pp.ObservedCount < pp.Cases.Length || pp.Domain.Distinct().Count() != pp.Domain.Length)
                throw new InvalidDataException("Invalid exact variant pass inventory.");
            if (pass.ProgramIndices.Values.All(v => v.Count == 0) && pp.ObservedCount == 0 && pp.Cases.Length == 0)
                continue;
            if (pp.Cases.Length == 0 || !string.IsNullOrEmpty(pass.UsePass) ||
                pass.ProgramIndices.Where(kv => kv.Value.Count > 0).Any(kv => (plan.SchemaVersion != 5 ? kv.Key is not ("Vertex" or "Fragment") : kv.Key is not ("Vertex" or "Fragment" or "Hull" or "Domain" or "Geometry"))))
                throw new InvalidDataException($"03C cannot emit pass {si}/{pi} without exact VS/PS pairs.");
            if (probe is { } ordinal && ordinal >= pp.Cases.Length)
                throw new InvalidDataException($"Probe {ordinal} not present in pass {si}/{pi} ({pp.Cases.Length} exact states).");
            var all = pass.ProgramIndices.SelectMany(kv => kv.Value.Distinct().Select(index => (kv.Key, index)))
                .Select(r => inventory.TryGetValue(r.index, out var c) && c.Stage.ToString() == r.Key
                    ? c : throw new InvalidDataException($"Missing or wrong-stage candidate {r.index} in pass {si}/{pi}.")).ToArray();
            string[] Keywords(ExactVariantCandidate c) => c.Keywords.Concat(c.LocalKeywords).Distinct(StringComparer.Ordinal).ToArray();
            var keys = all.ToDictionary(c => c.Index, c => KeywordKey(Keywords(c)));
            var groups = all.GroupBy(c => (c.Stage, keys[c.Index])).ToDictionary(g => g.Key, g => g.Count());
            if (keys.Values.Distinct(StringComparer.Ordinal).Count() != pp.ObservedCount ||
                !all.SelectMany(Keywords).ToHashSet(StringComparer.Ordinal).SetEquals(pp.Domain))
                throw new InvalidDataException($"Exact variant domain mismatch in pass {si}/{pi}.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            bool fragmentUsesVertexLight = all.Any(c => c.Stage.ToString() == "Fragment" &&
                Keywords(c).Contains("VERTEXLIGHT_ON", StringComparer.Ordinal));
            var vertexDomain = all.Where(c => c.Stage.ToString() == "Vertex").SelectMany(Keywords).Distinct(StringComparer.Ordinal).ToArray();
            var fragmentDomain = all.Where(c => c.Stage.ToString() == "Fragment").SelectMany(Keywords).Distinct(StringComparer.Ordinal).ToArray();
            for (int k = 0; k < pp.Cases.Length; k++)
            {
                var item = pp.Cases[k];
                string guard = ExactVariantPlan.Guard(item.Keywords, pp.Domain);
                if (item.Guard != guard || item.Keywords.Distinct().Count() != item.Keywords.Length ||
                    !seen.Add(guard)) throw new InvalidDataException($"Invalid or duplicate exact guard in pass {si}/{pi}.");
                ExactVariantCandidate Pick(string stage, int index, string[] expectedKeywords)
                {
                    if (!pass.ProgramIndices.TryGetValue(stage, out var indices) || !indices.Contains(index) ||
                        !inventory.TryGetValue(index, out var c) || c.Stage.ToString() != stage ||
                        keys[c.Index] != KeywordKey(expectedKeywords) ||
                        groups[(c.Stage, keys[c.Index])] != 1)
                        throw new InvalidDataException($"Exact variant candidate mismatch in pass {si}/{pi}, {stage} {index}.");
                    return c;
                }
                bool projected = item.ProjectedDonorVertexIndex.HasValue;
                string[] fragmentKeywords = ExactVariantPlan.FragmentKeywords(plan.SchemaVersion, item);
                string[] vertexKeywords = item.Keywords;
                if (plan.SchemaVersion == 3)
                {
                    (vertexKeywords, fragmentKeywords) = ExactVariantPlan.StageDomainKeywords(item, vertexDomain, fragmentDomain);
                    projected = vertexKeywords.Length != item.Keywords.Length || fragmentKeywords.Length != item.Keywords.Length;
                }
                var vs = Pick("Vertex", item.VertexIndex, vertexKeywords);
                var ps = Pick("Fragment", item.FragmentIndex, fragmentKeywords);
                if (item.ProjectedDonorVertexIndex is int donorIndex)
                {
                    if (!pass.Tags.Any(t => string.Equals(t.Key, "LightMode", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(t.Value, "ForwardBase", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("Experimental projection is limited to ForwardBase.");
                    var donor = Pick("Vertex", donorIndex, fragmentKeywords);
                    ExactVariantPlan.ValidateProjectionInventory(
                        groups.ContainsKey((ps.Stage, KeywordKey(item.Keywords))),
                        fragmentUsesVertexLight,
                        ExactVariantPlan.IdenticalVertexOutputs(vs.OutputSignature,
                            donor.OutputSignature));
                    if (item.ExplicitFragmentKeywords is not null)
                    {
                        if (si != 0 || pi != 0)
                            throw new InvalidDataException("Schema 4 native routing is limited to Leaves pass 0/0.");
                        var bindings = metadata.Raw.GetProperty("subShaders")[si].GetProperty("passes")[pi]
                            .GetProperty("programBindings").GetProperty("Vertex");
                        var targetBinding = bindings.GetProperty(vs.Index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        var donorBinding = bindings.GetProperty(donor.Index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        var parameterIndex = targetBinding.GetProperty("parameterIndex").GetInt32();
                        bool bindingEqual = JsonElement.DeepEquals(targetBinding, donorBinding) &&
                            parameterIndex >= 0 && metadata.Raw.GetProperty("parameterRecords").TryGetProperty(
                                parameterIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), out _);
                        ExactVariantPlan.ValidateNativeRouteEvidence(
                            groups.ContainsKey((ps.Stage, KeywordKey(item.Keywords.Where(k => k != "VERTEXLIGHT_ON").ToArray()))),
                            vs.DxbcHash is not null && vs.DxbcHash == donor.DxbcHash,
                            bindingEqual,
                            pp.Cases.Any(c => c.ProjectedDonorVertexIndex is null && c.VertexIndex == donorIndex &&
                                c.FragmentIndex == ps.Index && KeywordKey(c.Keywords) == KeywordKey(fragmentKeywords)));
                    }
                    if (!ExactVariantPlan.UserVaryingsCompatible(donor.OutputSignature,
                        ps.InputSignature))
                        throw new InvalidDataException("Projected donor is not an exact compatible pair.");
                }
                var chain = new List<ExactVariantCandidate> { vs };
                if (item.HullIndex is int hs && item.DomainIndex is int ds)
                {
                    chain.Add(Pick("Hull", hs, item.Keywords));
                    chain.Add(Pick("Domain", ds, item.Keywords));
                }
                if (item.GeometryIndex is int gs) chain.Add(Pick("Geometry", gs, item.Keywords));
                chain.Add(ps);
                if (!chain.Select(c => c.Stage.ToString()).ToHashSet().SetEquals(pass.ProgramIndices.Where(kv => kv.Value.Count > 0).Select(kv => kv.Key)))
                    throw new InvalidDataException("Stage chain does not match pass.");
                if (chain.Zip(chain.Skip(1), (a,b) => ExactVariantPlan.UserVaryingsCompatible(a.OutputSignature,b.InputSignature)).Any(ok => !ok))
                    throw new InvalidDataException($"User-varying mismatch in pass {si}/{pi}, case {k}.");
                if (probe is { } selected && selected != k) continue;
                if (!byIndex.TryGetValue(vs.Index, out var vsProgram) ||
                    !byIndex.TryGetValue(ps.Index, out var psProgram))
                    throw new InvalidDataException($"Missing materialized stage in pass {si}/{pi}, case {k}.");
                // Attach into a fresh scope; do not union resources across variants.
                var body = new HlslPassNode { Name = pass.Name, State = pass.State, RenderStateRaw = pass.RenderStateRaw };
                foreach (var (key, cb) in pass.Cbuffers) body.Cbuffers[key] = cb;
                foreach (var c in chain)
                {
                    var key = (c.Stage.ToString(), c.Index);
                    if (pass.ProgramTextureBindings.TryGetValue(key, out var t)) body.ProgramTextureBindings[key] = t;
                    if (pass.ProgramBufferBindings.TryGetValue(key, out var b)) body.ProgramBufferBindings[key] = b;
                    if (pass.ProgramConstantBuffers.TryGetValue(key, out var cb)) body.ProgramConstantBuffers[key] = cb;
                }
                // Keep recovered-cbuffer mode even if this pair has no named layout.
                // A missing binding must not silently fall back to another variant.
                if (pass.UsesRecoveredCbuffers && !body.UsesRecoveredCbuffers)
                    body.ProgramConstantBuffers[("Vertex", vs.Index)] = new();
                CbufferRecovery.EnableStaticStructureArrays(body.ProgramConstantBuffers, (key, cb) =>
                    byIndex.TryGetValue(key.Index, out var candidate) && candidate.Stage.ToString() == key.Stage &&
                    candidate.Dxbc.Shader is { } parser && CbufferRecovery.MatchesDynamicStructureExtent(cb, parser.Instructions),
                    declaredDynamicSlots: (key, cb) =>
                        byIndex.TryGetValue(key.Index, out var candidate) && candidate.Stage.ToString() == key.Stage &&
                        candidate.Dxbc.Shader is { Warnings.Count: 0 } parser
                            ? CbufferRecovery.DeclaredDynamicStructureSlots(cb, parser.Instructions) : 0,
                    instancingProgram: key => byIndex.TryGetValue(key.Index, out var candidate) &&
                        candidate.Stage.ToString() == key.Stage && candidate.Keywords.Concat(candidate.LocalKeywords)
                            .Contains("INSTANCING_ON", StringComparer.Ordinal));
                AttachPassProgram(body, Isolate(vsProgram), log);
                // Scope imported input domains to this validated exact pair only.
                // Never annotate a shared candidate or a projected/default pair.
                if (chain.Count > 2)
                {
                    foreach (var stage in chain.Skip(1))
                        AttachPassProgram(body, Isolate(byIndex[stage.Index]), log);
                    if (body.HullFunction is not null && body.HullFunction.PatchConstantFunction is null)
                        throw new InvalidDataException("Missing hull patch constant function.");
                }
                else if (projected)
                    AttachPassProgram(body, Isolate(psProgram), log);
                else
                {
                    var linkedInputs = StereoStageLinkProof.Prove(vsProgram.Dxbc, psProgram.Dxbc);
                    AttachPassProgram(body, Isolate(psProgram, linkedInputs.Count == 0 ? null : linkedInputs), log);
                }
                if (plan.SchemaVersion == 5)
                    log.WriteLine($"03I59 chain {si}/{pi} case {k}: {string.Join(" ", chain.Select(c => $"{c.Stage}={c.Index}"))}");
                pass.Target = (HlslShaderTarget)Math.Max((int)pass.Target, (int)body.Target);
                pass.ExactVariantCases.Add(new HlslExactVariantCase(k, guard, item.Keywords,
                    vs.Index, ps.Index, body) { IsProjected = projected });
                log.WriteLine($"{(projected ? (plan.SchemaVersion == 3 ? "03H6 stage-domain projected" : "03F8 projected") : "03C exact")} pass {si}/{pi} case {k}: VS={vs.Index} PS={ps.Index} [{string.Join(" ", item.Keywords)}]");
            }
            pass.ExactVariantProbe = probe;
            if (plan.SchemaVersion == 3)
                log.WriteLine($"03H6 stage-domain experiment pass {si}/{pi}: {pp.Cases.Length} selected union states; {pass.ExactVariantCases.Count} bodies attached; not a coverage claim.");
            else if (plan.SchemaVersion is 2 or 4)
                log.WriteLine($"03F8 experiment pass {si}/{pi}: {pp.Cases.Length} selected states; {pass.ExactVariantCases.Count} bodies attached; not a coverage claim.");
            else
                log.WriteLine($"03C pass {si}/{pi}: {pp.Cases.Length}/{pp.ObservedCount} exact states, {pp.ObservedCount - pp.Cases.Length} unresolved; {pass.ExactVariantCases.Count} bodies attached.");
        }
    }
}
