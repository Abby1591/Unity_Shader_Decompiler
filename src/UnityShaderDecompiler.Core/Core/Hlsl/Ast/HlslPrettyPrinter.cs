using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using UnityShaderDecompiler.Core.DXBC.Chunks;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Analysis;
using UnityShaderDecompiler.Core.DXBC.Metadata;

namespace UnityShaderDecompiler.Core.Hlsl.Ast;

// Stage 13 (statement/expression -> text formatting) + Stage 14 (ShaderLab
// wrapper) together — splitting them into separate files would mean
// threading a StringBuilder/indent state back and forth between two
// classes for no real benefit, since "print the pass" and "wrap the pass
// in Pass{HLSLPROGRAM...ENDHLSL}" are the same recursive walk.
//
// IMPORTANT — things this printer does NOT invent, and instead flags
// with a `/* TODO ... */` comment in the emitted text so it's visible
// in the output, not just buried in source comments:
//   - Range property bounds when the metadata carried no default value
//     (no slots → no min/max to recover; falls back to Float)
//   - The handful of TextureOperation kinds without a confirmed 1:1 HLSL
//     method mapping (Lod, ResInfo, SampleInfo, SamplePos, BufInfo)
//   - DistanceVector / MaskedSumOfAbsoluteDifferences intrinsics (no
//     standard HLSL builtin — DXBC-specific)
//
// SSA note: DXBC's SSA form means the same logical register (e.g. r0)
// can hold several genuinely different values across a function. HLSL
// has no SSA, so each distinct SSA "version" is emitted as its own
// declared local (name carries the version suffix, e.g. `r0_1`, or
// `worldPos_2` if Stage 12 recovered a name) rather than collapsing them
// onto one mutable variable — collapsing them would be a real semantic
// bug (later reads would see the wrong generation's value), not just a
// cosmetic one.
public static partial class HlslPrettyPrinter
{
    // Cap for Stage 13.5 temp fusion: a def is only inlined into its one
    // consumer when the resulting expression stays under this many IR
    // nodes. Keeps long transform chains readable instead of collapsing
    // into one giant nested expression.
    private const int MaxFuseNodes = 16;

    public static string Print(HlslShaderNode shader, bool fuseTemps = true, bool stripRegisterBindings = false)
    {
        var sb = new StringBuilder();
        sb.Append("Shader \"").Append(shader.Name).Append("\"\n{\n");

        PrintProperties(sb, shader.Properties);

        foreach (HlslSubShaderNode ss in shader.SubShaders)
            PrintSubShader(sb, ss, fuseTemps, stripRegisterBindings);

        if (!string.IsNullOrEmpty(shader.Fallback))
            sb.Append("    Fallback \"").Append(shader.Fallback).Append("\"\n");

        if (!string.IsNullOrEmpty(shader.CustomEditor))
            sb.Append("    CustomEditor \"").Append(shader.CustomEditor).Append("\"\n");

        foreach (string dep in shader.Dependencies)
            sb.Append("    Dependency \"").Append(dep).Append("\"\n");

        sb.Append("}\n");
        return sb.ToString();
    }

    // ---------- Stage 4: Properties ----------

    private static void PrintProperties(StringBuilder sb, List<HlslPropertyNode> props)
    {
        sb.Append("    Properties\n    {\n");
        foreach (HlslPropertyNode p in props)
        {
            foreach (string attr in p.Attributes)
                sb.Append("        [").Append(attr).Append("]\n");

            sb.Append("        ").Append(p.Name).Append(" (\"")
              .Append(p.Description ?? p.Name).Append("\", ")
              .Append(PropertyTypeText(p)).Append(") = ")
              .Append(PropertyDefaultText(p)).Append('\n');
        }
        sb.Append("    }\n");
    }

    private static string PropertyTypeText(HlslPropertyNode p) => p.Kind switch
    {
        HlslPropertyKind.Color => "Color",
        HlslPropertyKind.Vector => "Vector",
        HlslPropertyKind.Float => "Float",
        HlslPropertyKind.Range when p.Range is { } r => FormattableString.Invariant($"Range({r.Min}, {r.Max})"),
        // Range with no recovered bounds (metadata carried no default value,
        // so min/max slots are absent) — emit as Float rather than
        // fabricate a (0,1) that might be wrong.
        HlslPropertyKind.Range => "Float /* TODO: Range bounds not recovered */",
        HlslPropertyKind.Texture => p.TextureDimension switch
        {
            HlslTextureDimension.Tex3D => "3D",
            HlslTextureDimension.Cube => "Cube",
            HlslTextureDimension.Tex2DArray => "2DArray",
            HlslTextureDimension.CubeArray => "CubeArray",
            _ => "2D",
        },
        _ => "Float /* TODO: unknown property kind */",
    };

    private static string PropertyDefaultText(HlslPropertyNode p)
    {
        if (p.Kind == HlslPropertyKind.Texture)
            return $"\"{p.DefaultTextureName ?? ""}\" {{}}";

        // Typed default (Metadata layer, float[4] — the same {x,y,z,w} the
        // printer used to read out of the raw JsonElement below).
        if (p.DefaultComponents.Length == 4)
        {
            float x = p.DefaultComponents[0], y = p.DefaultComponents[1],
                  z = p.DefaultComponents[2], w = p.DefaultComponents[3];
            return p.Kind is HlslPropertyKind.Color or HlslPropertyKind.Vector
                ? FormattableString.Invariant($"({x},{y},{z},{w})")
                : x.ToString(CultureInfo.InvariantCulture);
        }

        if (p.DefaultValue is not { } dv || dv.ValueKind != JsonValueKind.Object)
            return "0";

        double X() => dv.TryGetProperty("x", out var x) ? x.GetDouble() : 0;
        double Y() => dv.TryGetProperty("y", out var y) ? y.GetDouble() : 0;
        double Z() => dv.TryGetProperty("z", out var z) ? z.GetDouble() : 0;
        double W() => dv.TryGetProperty("w", out var w) ? w.GetDouble() : 0;

        return p.Kind is HlslPropertyKind.Color or HlslPropertyKind.Vector
            ? FormattableString.Invariant($"({X()},{Y()},{Z()},{W()})")
            : X().ToString(CultureInfo.InvariantCulture);
    }

    // ---------- Stage 5: SubShader ----------

    private static void PrintSubShader(StringBuilder sb, HlslSubShaderNode ss, bool fuseTemps, bool stripRegisterBindings)
    {
        sb.Append("    SubShader\n    {\n");
        PrintTags(sb, ss.Tags, indent: "        ");
        // m_LOD serializes 0 when the source sets no LOD (the default), so
        // only a positive value was written explicitly.
        if (ss.Lod is > 0)
            sb.Append("        LOD ").Append(ss.Lod.Value).Append('\n');

        foreach (HlslPassNode pass in ss.Passes)
        {
            // A GrabPass captures the screen into a named texture and carries
            // no program of its own.
            if (!string.IsNullOrEmpty(pass.GrabPassName))
            {
                sb.Append("        GrabPass { \"").Append(pass.GrabPassName).Append("\" }\n");
                continue;
            }
            // UsePass references a pass in another shader instead of carrying
            // its own program or state, so it is not wrapped in a Pass block.
            if (!string.IsNullOrEmpty(pass.UsePass))
            {
                sb.Append("        UsePass \"").Append(pass.UsePass).Append("\"\n");
                continue;
            }
            PrintPass(sb, pass, fuseTemps, stripRegisterBindings);
        }

        sb.Append("    }\n");
    }

    private static void PrintTags(StringBuilder sb, Dictionary<string, string> tags, string indent)
    {
        if (tags.Count == 0) return;
        sb.Append(indent).Append("Tags { ");
        foreach (var (k, v) in tags)
            sb.Append('"').Append(k).Append("\"=\"").Append(v).Append("\" ");
        sb.Append("}\n");
    }

    // ---------- Stage 6/14: Pass ----------

    private static void PrintPass(StringBuilder sb, HlslPassNode pass, bool fuseTemps, bool stripRegisterBindings)
    {
        sb.Append("        Pass\n        {\n");
        if (!string.IsNullOrEmpty(pass.Name))
            sb.Append("            Name \"").Append(pass.Name).Append("\"\n");

        PrintTags(sb, pass.Tags, indent: "            ");
        PrintRenderState(sb, pass.State);
        if (pass.ExactVariantCases.Count > 0)
        {
            PrintExactVariantProgram(sb, pass, fuseTemps, stripRegisterBindings);
            sb.Append("        }\n");
            return;
        }

        // A pass whose program is not in the blob (no decompiled functions)
        // keeps its name, tags, render state and index, but gets no HLSL:
        // anything emitted here would be invented code that matches nothing.
        bool hasAnyFunction = pass.VertexFunction is not null || pass.FragmentFunction is not null
            || pass.GeometryFunction is not null || pass.HullFunction is not null
            || pass.DomainFunction is not null || pass.ComputeFunction is not null;

        if (!hasAnyFunction)
        {
            sb.Append("        }\n");
            return;
        }

        if (pass.Variants.Count == 0 && pass.FoldedKeywords.Count > 0)
        {
            // Say what was lost: the keywords are declared so a re-import keeps
            // the interface, but every variant compiles the base body.
            sb.Append("            // Folded keyword variants (base state emitted): ")
              .Append(string.Join(", ", pass.FoldedKeywords)).Append('\n');
        }

        sb.Append("            HLSLPROGRAM\n");

        // The source `#pragma target` is not serialized; this is the floor
        // that compiles the attached bytecode.
        if (pass.Target != HlslShaderTarget.None)
        {
            int value = (int)pass.Target;
            sb.Append("            #pragma target ").Append(value / 10).Append('.').Append(value % 10).Append('\n');
        }

        PrintRecoveredEntryPragmas(sb, pass);

        if (pass.Variants.Count > 0)
        {
            // One group per keyword: a single multi_compile line would make
            // the keywords mutually exclusive and the branches below
            // unreachable.
            foreach (string keyword in pass.FoldedKeywords)
                sb.Append("            #pragma multi_compile _ ").Append(keyword).Append('\n');
        }
        else if (pass.FoldedKeywords.Count > 0)
        {
            // Unity can't tell shader_feature from multi_compile in the blob,
            // and the original grouping is lost, so declare the pass's
            // keywords as one multi_compile set: every keyword name survives
            // without inventing a variant count.
            // shortcut: shader_feature/_local declarations and their grouping
            // are not recovered; upgrade if variant stripping matters.
            sb.Append("            #pragma multi_compile _ ")
              .Append(string.Join(" ", pass.FoldedKeywords)).Append('\n');
        }

        // Build cross-stage cbuffer variable rename mapping: when vert and
        // frag have different variables at the same byte offset within a
        // merged cbuffer, one variable is declared and the other's references
        // in the function body are redirected.
        var cbufferRenames = BuildCbufferRenameMap(pass);

        foreach (HlslResourceNode res in pass.Resources)
            PrintResource(sb, res, stripRegisterBindings, cbufferRenames);

        // Each compiled permutation gets its own body, most keywords first so
        // a superset branch is never shadowed by its subset. The base body is
        // the fallback for keyword states the build did not compile.
        List<HlslPassVariant> variants = pass.Variants
            .OrderByDescending(v => v.Keywords.Count)
            .ThenBy(v => string.Join(" ", v.Keywords), StringComparer.Ordinal)
            .ToList();
        var renderedVariants = new List<(string Condition, string Body)>();
        foreach (var variant in variants)
        {
            var body = new StringBuilder();
            PrintVariantBody(body, variant, pass, fuseTemps, cbufferRenames);
            renderedVariants.Add((string.Join(" && ", variant.Keywords.Select(k => $"defined({k})")), body.ToString()));
        }
        var baseBody = new StringBuilder();
        PrintStageFunctions(baseBody,
            pass.VertexFunction, pass.FragmentFunction, pass.GeometryFunction,
            pass.HullFunction, pass.DomainFunction, pass.ComputeFunction,
            pass.Structs, pass, fuseTemps, cbufferRenames);
        WriteRecoveredVariantBodies(sb, renderedVariants, baseBody.ToString());

        sb.Append("            ENDHLSL\n");
        sb.Append("        }\n");
    }

    private static void PrintVariantBody(
        StringBuilder sb, HlslPassVariant variant, HlslPassNode pass,
        bool fuseTemps, Dictionary<string, string> cbufferRenames) =>
        PrintStageFunctions(sb,
            variant.VertexFunction, variant.FragmentFunction, variant.GeometryFunction,
            variant.HullFunction, variant.DomainFunction, variant.ComputeFunction,
            variant.Structs, pass, fuseTemps, cbufferRenames);

    // Structs and entry points of one body. The interpolator hand-off map is
    // per body: each variant's vertex stage seeds its own fragment stage.
    private static void PrintStageFunctions(
        StringBuilder sb,
        HlslFunctionNode? vertex, HlslFunctionNode? fragment,
        HlslFunctionNode? geometry, HlslFunctionNode? hull,
        HlslFunctionNode? domain, HlslFunctionNode? compute,
        List<HlslStructNode> structs, HlslPassNode pass,
        bool fuseTemps, Dictionary<string, string> cbufferRenames)
    {
        // Interpolator hand-off map: the vertex stage records which semantic
        // fields carry named values (worldPos, worldNormal, ...) so the
        // fragment stage can seed the matching input registers.
        var stageInterpolators = new Dictionary<string, string>();

        foreach (HlslStructNode s in structs)
        {
            // Integer varyings between rasterizing stages and a fragment
            // shader must not be interpolated. Do not mark vertex inputs or
            // fragment render-target outputs as varying fields.
            bool varying = s.Name == vertex?.OutputStruct?.Name || s.Name == fragment?.InputStruct?.Name
                || s.Name == geometry?.OutputStruct?.Name || s.Name == domain?.OutputStruct?.Name;
            PrintStruct(sb, s, varying);
        }

        if (vertex is not null)
        {
            PrintFunction(sb, vertex, pass.CbuffersFor(vertex), fuseTemps, stageOutputs: stageInterpolators, resources: pass.ResourcesFor(vertex), cbufferRenames: cbufferRenames);
        }
        if (fragment is not null)
        {
            PrintFunction(sb, fragment, pass.CbuffersFor(fragment), fuseTemps, stageInputs: stageInterpolators, resources: pass.ResourcesFor(fragment), cbufferRenames: cbufferRenames);
        }
        if (geometry is not null)
        {
            PrintFunction(sb, geometry, pass.CbuffersFor(geometry), fuseTemps, resources: pass.ResourcesFor(geometry), cbufferRenames: cbufferRenames);
        }
        if (hull is not null)
        {
            // The patch-constant program must be defined before the hull
            // entry point that names it in [patchconstantfunc].
            if (hull.PatchConstantFunction is { } patchConstant)
                PrintFunction(sb, patchConstant, pass.CbuffersFor(patchConstant), fuseTemps, resources: pass.ResourcesFor(patchConstant), cbufferRenames: cbufferRenames);
            PrintFunction(sb, hull, pass.CbuffersFor(hull), fuseTemps, resources: pass.ResourcesFor(hull), cbufferRenames: cbufferRenames);
        }
        if (domain is not null)
        {
            PrintFunction(sb, domain, pass.CbuffersFor(domain), fuseTemps, resources: pass.ResourcesFor(domain), cbufferRenames: cbufferRenames);
        }
        if (compute is not null)
        {
            PrintFunction(sb, compute, pass.CbuffersFor(compute), fuseTemps, resources: pass.ResourcesFor(compute), cbufferRenames: cbufferRenames);
        }
    }

    private static void PrintRenderState(StringBuilder sb, HlslRenderState s)
    {
        sb.Append("            Cull ")
          .Append(StateValue(s, "cull", s.Cull.ToString())).Append('\n');
        sb.Append("            ZTest ")
          .Append(StateValue(s, "zTest", ZTestText(s.ZTest))).Append('\n');
        sb.Append("            ZWrite ")
          .Append(StateValue(s, "zWrite", s.ZWrite ? "On" : "Off")).Append('\n');
        if (!s.ZClip || s.PropertyRefs.ContainsKey("zClip"))
            sb.Append("            ZClip ")
              .Append(StateValue(s, "zClip", s.ZClip ? "On" : "Off")).Append('\n');

        if (s.Lighting)
            sb.Append("            Lighting On\n");

        if (s.AlphaToMask || s.PropertyRefs.ContainsKey("alphaToMask"))
            sb.Append("            AlphaToMask ")
              .Append(StateValue(s, "alphaToMask", s.AlphaToMask ? "On" : "Off")).Append('\n');

        if (s.OffsetFactor != 0 || s.OffsetUnits != 0
            || s.PropertyRefs.ContainsKey("offsetFactor")
            || s.PropertyRefs.ContainsKey("offsetUnits"))
            sb.Append("            Offset ")
              .Append(StateValue(s, "offsetFactor", s.OffsetFactor.ToString(CultureInfo.InvariantCulture)))
              .Append(", ")
              .Append(StateValue(s, "offsetUnits", s.OffsetUnits.ToString(CultureInfo.InvariantCulture))).Append('\n');

        if (s.Blend.SrcBlend != HlslBlendMode.One || s.Blend.DstBlend != HlslBlendMode.Zero
            || s.PropertyRefs.ContainsKey("blend.srcBlend")
            || s.PropertyRefs.ContainsKey("blend.dstBlend"))
        {
            sb.Append("            Blend ")
              .Append(StateValue(s, "blend.srcBlend", s.Blend.SrcBlend.ToString())).Append(' ')
              .Append(StateValue(s, "blend.dstBlend", s.Blend.DstBlend.ToString()));
            if (s.Blend.SrcBlendAlpha != s.Blend.SrcBlend || s.Blend.DstBlendAlpha != s.Blend.DstBlend
                || s.PropertyRefs.ContainsKey("blend.srcBlendAlpha")
                || s.PropertyRefs.ContainsKey("blend.dstBlendAlpha"))
                sb.Append(", ")
                  .Append(StateValue(s, "blend.srcBlendAlpha", s.Blend.SrcBlendAlpha.ToString())).Append(' ')
                  .Append(StateValue(s, "blend.dstBlendAlpha", s.Blend.DstBlendAlpha.ToString()));
            sb.Append('\n');
        }

        if (s.Blend.BlendOp != HlslBlendOp.Add || s.Blend.BlendOpAlpha != HlslBlendOp.Add
            || s.PropertyRefs.ContainsKey("blend.blendOp")
            || s.PropertyRefs.ContainsKey("blend.blendOpAlpha"))
        {
            sb.Append("            BlendOp ")
              .Append(StateValue(s, "blend.blendOp", s.Blend.BlendOp.ToString()));
            if (s.Blend.BlendOpAlpha != s.Blend.BlendOp
                || s.PropertyRefs.ContainsKey("blend.blendOpAlpha"))
                sb.Append(", ")
                  .Append(StateValue(s, "blend.blendOpAlpha", s.Blend.BlendOpAlpha.ToString()));
            sb.Append('\n');
        }

        // Unity's m_ColMask: Red=8, Green=4, Blue=2, Alpha=1; 15 is the
        // default and 0 means "write nothing".
        if (s.Blend.ColorMask is int mask && mask != 15
            || s.PropertyRefs.ContainsKey("blend.colorMask"))
            sb.Append("            ColorMask ")
              .Append(StateValue(s, "blend.colorMask",
                  ColorMaskText(s.Blend.ColorMask ?? 15))).Append('\n');

        // shortcut: only the single-face Stencil form is emitted; Front/Back
        // blocks need the separate-face state that the shipped blob does not
        // decode yet.
        if (StencilNonDefault(s))
        {
            sb.Append("            Stencil\n            {\n");
            if (s.StencilRef != 0 || s.PropertyRefs.ContainsKey("stencilRef"))
                sb.Append("                Ref ")
                  .Append(StateValue(s, "stencilRef",
                      s.StencilRef.ToString())).Append('\n');
            if (s.StencilReadMask != 255 || s.PropertyRefs.ContainsKey("stencilReadMask"))
                sb.Append("                ReadMask ")
                  .Append(StateValue(s, "stencilReadMask",
                      s.StencilReadMask.ToString())).Append('\n');
            if (s.StencilWriteMask != 255 || s.PropertyRefs.ContainsKey("stencilWriteMask"))
                sb.Append("                WriteMask ")
                  .Append(StateValue(s, "stencilWriteMask",
                      s.StencilWriteMask.ToString())).Append('\n');
            sb.Append("                Comp ")
              .Append(StateValue(s, "stencilComp", ZTestText(s.StencilFront.Comp))).Append('\n');
            sb.Append("                Pass ")
              .Append(StateValue(s, "stencilPass",
                  StencilOpText(s.StencilFront.Pass))).Append('\n');
            sb.Append("                Fail ")
              .Append(StateValue(s, "stencilFail",
                  StencilOpText(s.StencilFront.Fail))).Append('\n');
            sb.Append("                ZFail ")
              .Append(StateValue(s, "stencilZFail",
                  StencilOpText(s.StencilFront.ZFail))).Append('\n');
            sb.Append("            }\n");
        }
    }

    private static string StateValue(HlslRenderState s, string field, string literal) =>
        s.PropertyRefs.TryGetValue(field, out string? name) ? $"[{name}]" : literal;

    private static bool StencilNonDefault(HlslRenderState s) =>
        s.StencilRef != 0 || s.StencilReadMask != 255 || s.StencilWriteMask != 255
        || s.StencilFront.Comp != HlslCompareFunction.Always
        || s.StencilFront.Pass != HlslStencilOp.Keep
        || s.StencilFront.Fail != HlslStencilOp.Keep
        || s.StencilFront.ZFail != HlslStencilOp.Keep
        || s.PropertyRefs.Keys.Any(k => k.StartsWith("stencil"));

    private static string ColorMaskText(int mask)
    {
        if (mask == 0) return "0";
        var sb = new StringBuilder();
        if ((mask & 8) != 0) sb.Append('R');
        if ((mask & 4) != 0) sb.Append('G');
        if ((mask & 2) != 0) sb.Append('B');
        if ((mask & 1) != 0) sb.Append('A');
        return sb.ToString();
    }

    // ShaderLab abbreviates the Saturate/Wrap stencil ops.
    private static string StencilOpText(HlslStencilOp op) => op switch
    {
        HlslStencilOp.IncrementSaturate => "IncrSat",
        HlslStencilOp.DecrementSaturate => "DecrSat",
        HlslStencilOp.IncrementWrap => "IncrWrap",
        HlslStencilOp.DecrementWrap => "DecrWrap",
        _ => op.ToString(),
    };

    // Unity's ShaderLab spells the "always pass" compare function
    // "Always" like the others, but LessEqual is written "LEqual" and
    // GreaterEqual is "GEqual" — the one irregularity in an otherwise
    // 1:1 name mapping.
    private static string ZTestText(HlslCompareFunction f) => f switch
    {
        HlslCompareFunction.LessEqual => "LEqual",
        HlslCompareFunction.GreaterEqual => "GEqual",
        _ => f.ToString(),
    };

    // ---------- Stage 7: Resources ----------

    // When vert and frag have different variables at the same byte offset
    // within a merged cbuffer, one must be declared and the other's
    // references redirected.  Returns a map from the dropped variable name
    // to the declared variable name (possibly with an array index for
    // matrix-row renames).
    private static Dictionary<string, string> BuildCbufferRenameMap(HlslPassNode pass)
    {
        var renames = new Dictionary<string, string>();
        if (pass.UsesRecoveredCbuffers) return renames;

        // Collect all variables per slot with their full metadata.
        // key = slot, value = list of (name, offset, sizeBytes, stage, isMatrix)
        var bySlot = new Dictionary<int, List<(string Name, int Offset, int SizeBytes, string Stage, bool IsMatrix)>>();
        foreach (var (key, cb) in pass.Cbuffers)
        {
            if (!bySlot.TryGetValue(key.Slot, out var list))
            {
                list = new List<(string, int, int, string, bool)>();
                bySlot[key.Slot] = list;
            }
            foreach (var v in cb.Variables)
                list.Add((v.Name, v.Offset, v.SizeBytes, key.Stage, v.IsMatrix));
        }

        bool IsMatrixName(string name) =>
            name.Contains("ObjectToWorld") || name.Contains("WorldToObject") ||
            name.Contains("MatrixVP") || name.Contains("MatrixV") ||
            name.Contains("MatrixMVP");

        foreach (var (_, vars) in bySlot)
        {
            // ---- Pass 1: exact-offset collisions (two names at same offset) ----
            var byOffset = vars.GroupBy(v => v.Offset);
            foreach (var og in byOffset)
            {
                var uniqueNames = og.Select(v => v.Name).Distinct().ToList();
                if (uniqueNames.Count <= 1) continue;

                bool hasMatrix = og.Any(v => v.IsMatrix || IsMatrixName(v.Name));
                string kept;
                if (hasMatrix)
                    kept = og.First(v => v.IsMatrix || IsMatrixName(v.Name)).Name;
                else if (og.Any(v => v.Stage == "Fragment"))
                    kept = og.First(v => v.Stage == "Fragment").Name;
                else
                    kept = uniqueNames[0];

                foreach (string removed in uniqueNames.Where(n => n != kept))
                {
                    bool keptIsMatrix = og.First(v => v.Name == kept).IsMatrix || IsMatrixName(kept);
                    string target = keptIsMatrix ? $"{kept}[0]" : kept;
                    renames[removed] = target;
                }
            }

            // ---- Pass 2: range overlaps (non-matrix var inside matrix span) ----
            var matrices = vars.Where(v => v.IsMatrix || IsMatrixName(v.Name))
                               .GroupBy(v => v.Name)
                               .Select(g => g.First())
                               .ToList();
            var nonMatrices = vars.Where(v => !(v.IsMatrix || IsMatrixName(v.Name))).ToList();

            foreach (var nv in nonMatrices)
            {
                if (renames.ContainsKey(nv.Name)) continue; // already handled
                foreach (var mv in matrices)
                {
                    if (nv.Offset >= mv.Offset && nv.Offset < mv.Offset + mv.SizeBytes)
                    {
                        int row = (nv.Offset - mv.Offset) / 16;
                        renames[nv.Name] = $"{mv.Name}[{row}]";
                        break;
                    }
                }
            }
        }

        return renames;
    }

    private static void PrintResource(StringBuilder sb, HlslResourceNode res, bool stripRegisterBindings, Dictionary<string, string>? cbufferRenames = null, HlslCBufferVariable? extentPadding = null)
    {
        // Unity standard cbuffers are assigned to per-stage slots by Unity's
        // compiler from the cbuffer NAME alone — an explicit register binding
        // would conflict when vertex and fragment map the same name to
        // different slots (e.g. UnityPerCamera at b0 in vertex, b1 in
        // fragment).  Only emit register(bN) for non-Unity cbuffers.
        string reg = res.RecoveryAutoBind ? "" : stripRegisterBindings && res.Kind is HlslResourceKind.Texture or HlslResourceKind.Sampler
            ? ""
            : (res.Kind == HlslResourceKind.ConstantBuffer && IsUnityCbuffer(res.Name))
                ? ""
                : RegisterBinding(res);
        string regSuffix = string.IsNullOrEmpty(reg) ? "" : " : " + reg;

        switch (res.Kind)
        {
            case HlslResourceKind.ConstantBuffer:
                // Unity's shader compilation pipeline auto-injects standard
                // cbuffers (UnityPerDraw, UnityPerFrame, UnityPerCamera, etc.)
                // before our HLSLPROGRAM code runs. Re-declaring them with the
                // same name causes "Duplicate constant buffer declaration".
                // Rename them while keeping ALL variables and the register
                // binding so the bytecode still reads from the correct slot.
                string cbufferName = !res.RecoveryAutoBind && IsUnityCbuffer(res.Name)
                    ? $"_{res.Name.TrimStart('_')}CB_b{res.Slot}"
                    : res.Name;

                // 03C.4: these types are synthetic names, but member names,
                // declaration order, stride and array extent are binary-backed.
                foreach (var v in res.Variables.Where(v => v.StructureArray is not null))
                {
                    var structure = v.StructureArray!;
                    sb.Append("            struct ").Append(structure.TypeName).Append("\n            {\n");
                    for (int field = 0; field < structure.Fields.Length; field++)
                        sb.Append("                ").Append(structure.MatrixAt(field) ? "column_major " : "").Append(structure.FieldTypeAt(field)).Append(" ").Append(structure.Fields[field]).Append(";\n");
                    sb.Append("            };\n");
                }
                if (res.RecoveryFallback)
                    sb.Append("            // WARNING: unresolved cbuffer reads; placeholder, not original runtime data.\n");
                sb.Append("            cbuffer ").Append(cbufferName);
                if (!string.IsNullOrEmpty(reg))
                    sb.Append(" : ").Append(reg);
                sb.Append("\n            {\n");
                // Emit packoffset for all non-synthetic variables.  When two
                // variables from different stages collide at the same register,
                // keep only the one that IS the rename target (the other stage's
                // references are redirected via CbufferVarRenames).
                var orderedAll = res.Variables
                    .OrderBy(v => v.Name == $"cb{res.Slot}_values" ? 1 : 0)
                    .ThenBy(v => v.Offset)
                    .ToList();

                bool hasSynthetic = orderedAll.Any(v =>
                    v.Name.StartsWith("cb") && v.Name.Contains("_values"));

                // Collect the set of names that are rename TARGETS — these
                // are the ones we keep when a collision happens.
                var renameTargets = new HashSet<string>();
                if (cbufferRenames is not null)
                    foreach (string target in cbufferRenames.Values)
                        renameTargets.Add(target);

                // Build the set of variable names to SKIP (the ones that
                // were renamed away).  A variable is skipped when:
                //  (a) it appears as a KEY in the rename map, AND
                //  (b) its target is also declared in this cbuffer.
                var skipNames = new HashSet<string>();
                if (cbufferRenames is not null)
                {
                    var declaredNames = new HashSet<string>(orderedAll.Select(v => v.Name));
                    foreach (var (old, target) in cbufferRenames)
                    {
                        string bareTarget = target.Contains('[') ? target[..target.IndexOf('[')] : target;
                        if (declaredNames.Contains(old) && declaredNames.Contains(bareTarget))
                            skipNames.Add(old);
                    }
                }

                // Emit packoffset for all non-synthetic cbuffers so each
                // variable lands at the byte offset the DXBC expects.
                // The overlap check below disables it when variables from
                // different physical cbuffers would collide (e.g. PicaVoxel
                // $Globals merged with UnityPerDraw at the same slot).
                bool needPackoffset = !hasSynthetic;
                if (needPackoffset)
                {
                    // Check for overlapping packoffset ranges among the
                    // non-skipped, non-synthetic variables.
                    var poRanges = new List<(uint start, uint end, string name)>();
                    foreach (HlslCBufferVariable v in orderedAll)
                    {
                        if (skipNames.Contains(v.Name) || (v.Name.StartsWith("cb") && v.Name.Contains("_values")))
                            continue;
                        bool isScalar = (v.TypeName == "float" || v.TypeName == "int" || v.TypeName == "uint")
                                        && v.Size <= 4 && v.ArraySize is null;
                        uint vSize = isScalar ? 4u : v.Size;
                        if (vSize == 0) vSize = 16;
                        uint start = v.Offset;
                        uint end = start + vSize;
                        foreach (var (ps, pe, pn) in poRanges)
                        {
                            if (start < pe && end > ps)
                            {
                                needPackoffset = false;
                                break;
                            }
                        }
                        if (!needPackoffset) break;
                        poRanges.Add((start, end, v.Name));
                    }
                }

                // Track which packoffset values are already taken to avoid
                // duplicate packoffset annotations.
                var usedPackOffsets = new HashSet<string>();

                foreach (HlslCBufferVariable v in orderedAll)
                {
                    if (skipNames.Contains(v.Name))
                        continue;
                    if (v.Name.StartsWith("cb") && v.Name.Contains("_values"))
                    {
                        // Synthetic fallback — no packoffset.
                        sb.Append("                ").Append(v.TypeName).Append(' ').Append(v.Name);
                        if (v.ArraySize is { } n)
                            sb.Append('[').Append(n).Append(']');
                        sb.Append(";\n");
                        continue;
                    }

                    sb.Append("                ").Append(v.PhysicalMatrixColumns ? "column_major " : "").Append(v.TypeName).Append(' ').Append(v.Name);
                    if (v.ArraySize is { } arrLen)
                        sb.Append('[').Append(arrLen).Append(']');

                    if (needPackoffset)
                    {
                        uint cReg = v.Offset / 16;
                        uint withinReg = v.Offset % 16;
                        bool isScalar = (v.TypeName == "float" || v.TypeName == "int" || v.TypeName == "uint")
                                        && v.Size <= 4 && v.ArraySize is null;
                        string po;
                        if (withinReg > 0 || isScalar)
                        {
                            string comp = (withinReg / 4) switch
                            {
                                1 => ".y",
                                2 => ".z",
                                3 => ".w",
                                _ => ".x"
                            };
                            po = $"c{cReg}{comp}";
                        }
                        else
                        {
                            po = $"c{cReg}";
                        }

                        if (usedPackOffsets.Add(po))
                            sb.Append(" : packoffset(").Append(po).Append(')');
                    }
                    sb.Append(";\n");
                }
                // 03C.3a: the exact-pair stereo extent is a declaration-only
                // reservation, not a recovered member or an operand target.
                // Do not emit it if explicit offsets were abandoned or if
                // member renaming dropped any declarations.
                if (extentPadding is { ArraySize: { } paddingCount } && needPackoffset && skipNames.Count == 0)
                {
                    sb.Append("                // Recovery 03C.3a: preserve binary-declared cbuffer extent; unused reserved tail.\n");
                    sb.Append("                float4 ").Append(extentPadding.Name).Append('[').Append(paddingCount)
                        .Append("] : packoffset(c").Append(extentPadding.Offset / 16).Append(");\n");
                }
                sb.Append("            };\n");
                break;

            case HlslResourceKind.Texture:
                sb.Append("            ").Append(res.TypeHint ?? "Texture2D").Append(' ').Append(res.Name).Append(regSuffix).Append(";\n");
                break;

            case HlslResourceKind.Sampler:
                // TypeHint distinguishes a comparison sampler (used by
                // SampleCmp/GatherCmp) from a regular one.
                sb.Append("            ").Append(res.TypeHint ?? "SamplerState").Append(' ').Append(res.Name).Append(regSuffix).Append(";\n");
                break;

            case HlslResourceKind.Uav:
                if (res.UavRecoveryDiagnostic is { } diagnostic)
                    sb.Append("            // UAV u").Append(res.Slot).Append(": ").Append(diagnostic).Append('\n');
                if (res.TypeHint is null)
                    break; // No guessed texture for an unknown layout.
                sb.Append("            ");
                if (res.UavGloballyCoherent) sb.Append("globallycoherent ");
                sb.Append(res.TypeHint).Append(' ').Append(res.Name)
                    .Append(" : register(u").Append(res.Slot).Append(");\n");
                break;
        }
    }

    // Explicit register slot for a resource, recovered from the bytecode's
    // dcl_constantbuffer/dcl_resource/dcl_sampler (or the metadata slot map
    // for cbuffers): register(b0), register(t1), register(s2), ...
    private static string RegisterBinding(HlslResourceNode res) => res.Kind switch
    {
        HlslResourceKind.ConstantBuffer => $"register(b{res.Slot})",
        HlslResourceKind.Texture => $"register(t{res.Slot})",
        HlslResourceKind.Sampler => $"register(s{res.Slot})",
        HlslResourceKind.Uav => $"register(u{res.Slot})",
        _ => "",
    };

    // Unity auto-injects these standard cbuffers into HLSLPROGRAM blocks.
    // Re-declaring them causes "Duplicate constant buffer declaration".
    // $Globals (sanitized to _Globals) is Unity's per-material block that
    // is also auto-injected.
    private static bool IsUnityCbuffer(string name) =>
        name.StartsWith("Unity", StringComparison.Ordinal) || name == "_Globals";

    // ---------- Stage 8: Structs ----------

    private static void PrintStruct(StringBuilder sb, HlslStructNode s, bool varying)
    {
        sb.Append("            struct ").Append(s.Name).Append("\n            {\n");
        foreach (HlslFieldNode f in s.Fields)
        {
            sb.Append("                ");
            if (varying && IsIntegerUserVarying(f)) sb.Append("nointerpolation ");
            sb.Append(f.TypeHint).Append(' ').Append(f.Name);
            if (f.ArraySize > 0)
                sb.Append('[').Append(f.ArraySize).Append(']');
            sb.Append(" : ").Append(f.Semantic).Append(";\n");
        }
        sb.Append("            };\n");
    }

    // ---------- Stage 9/10/11: Functions, statements, expressions ----------

    // Per-function mutable state the printer threads through recursion:
    // which (identifier) names have already been declared (so re-writes
    // to the same SSA generation don't re-declare).
    private sealed class PrintContext
    {
        public HashSet<string> Declared { get; } = new();
        // Per-function identifiers: semantic labels are hints, not storage identities.
        public Dictionary<(IRStorageLocation Location, string Lanes, int? Version), string> TempIdentifiers { get; } = new();
        public Dictionary<string, (IRStorageLocation Location, string Lanes, int? Version)> TempIdentifierOwners { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, IRValueType> IntegerLocals { get; } = new();
        public HashSet<string> RecoveredMergeLocals { get; } = new();
        public Dictionary<(IRStorageLocation Location, int Version), IRValueType> IntegerLanes { get; } = new();

        // Cbuffer layout from the ShaderLab metadata (slot -> buffer),
        // used to render RDEF-less cbN[slot] reads as real variable names.
        public Dictionary<int, CbufferMetadata> Cbuffers { get; set; } = new();

        // Identifier each defining instruction actually declared for a
        // value, keyed by the value's structural identity (storage location
        // + SSA version), NOT by its rendered name string. Reads resolve
        // against this so a component that was written as part of a vector
        // renders as a swizzle off the DECLARED vector name (r0_xyz_5.x),
        // never as a view string that was never declared. Keying by
        // location rather than BaseIdentifier is essential: synthesized
        // registers (phi operands/destinations from IRStorageLocation
        // .ToRegister()) carry no SymbolicName, and name recovery can name
        // one instance differently from another — a string key would miss
        // and emit the raw temp name as a phantom identifier. "Same version
        // number" is NOT enough to infer co-write either: versions are
        // per-component counters (see IRSsaRenaming), so x and y can
        // independently reach the same version via separate writes.
        public Dictionary<(IRStorageLocation Location, int Version), (string Name, List<int> ActiveComponents)> DeclaredViews { get; } = new();

        // Shader stage of the function being printed — needed for
        // stage-sensitive HLSL (e.g. implicit-LOD Sample is invalid in a
        // vertex shader, which must use SampleLevel(..., 0)).
        public HlslShaderStage Stage { get; init; }

        // ISGN/OSGN elements grouped by register index, used to route
        // input/output component accesses to the correct struct field when
        // a register is packed with multiple disjoint-mask elements.
        public Dictionary<uint, List<SignatureElement>> InputElements { get; init; } = new();
        public Dictionary<uint, List<SignatureElement>> OutputElements { get; init; } = new();

        // Patch-constant output routing: the same output register numbers
        // carry tess factors in a hull fork/join phase, not the control-point
        // output fields named by OSGN.
        public Dictionary<uint, HlslPatchConstantField> PatchConstantFields { get; init; } = new();
        public bool IsPatchConstantFunction { get; init; }
        public int ImmediateConstantCount { get; init; }

        // Unity source macros whose recognized bytecode idioms were reverted
        // to macro calls (e.g. UnityObjectToClipPos). The printer emits a
        // #define for each before the function body so the pass still
        // compiles standalone. The define body is chosen to reproduce the
        // bytecode exactly, not a convenience approximation.
        public HashSet<string> Macros { get; } = new();

        // Texture resource type by register slot (e.g. "Texture2D",
        // "TextureCube"), so a texture op can render its coordinate with the
        // component count the intrinsic demands.
        public Dictionary<int, string> TextureTypeBySlot { get; } = new();

        // Sampler variable name by register slot — used so RenderRegisterRead
        // emits the same name the declaration used (Unity-recognised inline
        // names like "sampler_linear_clamp" instead of bare "s0").
        public Dictionary<int, string> SamplerNameBySlot { get; } = new();
        public Dictionary<int, string> UavNameBySlot { get; } = new();
        public Dictionary<int, HlslResourceNode> UavResourceBySlot { get; } = new();
        public int AtomicSequence { get; set; }
        public Dictionary<int, string> CbufferFallbackNames { get; } = new();

        // Texture variable name by register slot — used so RenderRegisterRead
        // emits the Property-matched name (e.g. "_MainTex") instead of "t0".
        public Dictionary<int, string> TextureNameBySlot { get; } = new();

        // Cross-stage cbuffer variable renames: when vert and frag have
        // different variables at the same packoffset within a merged
        // cbuffer, one variable is declared and the other's references in
        // the function body are redirected here.
        public Dictionary<string, string> CbufferVarRenames { get; } = new();
    }

    private static string StreamName(uint stream) => stream == 0 ? "stream" : $"stream{stream}";

    private static void PrintFunction(
        StringBuilder sb,
        HlslFunctionNode fn,
        Dictionary<(int Slot, string Stage), CbufferMetadata> allCbuffers,
        bool fuseTemps,
        Dictionary<string, string>? stageInputs = null,
        Dictionary<string, string>? stageOutputs = null,
        List<HlslResourceNode>? resources = null,
        Dictionary<string, string>? cbufferRenames = null)
    {
        string outType = fn.OutputStruct?.Name ?? "void";
        string inType = fn.InputStruct?.Name ?? "";

        if (fn.Stage == HlslShaderStage.Geometry)
        {
            var parameters = new List<string>();
            if (fn.InputStruct is not null)
                parameters.Add($"{fn.GeometryInputPrimitive} {inType} i[{fn.GeometryInputVertexCount}]");
            // SV_PrimitiveID and friends are whole-primitive values and HLSL
            // only accepts them as separate entry-point parameters.
            foreach (HlslFieldNode field in fn.PerPrimitiveInputs)
                parameters.Add($"{field.TypeHint} {field.Name} : {field.Semantic}");
            foreach (uint stream in fn.GeometryStreams)
                parameters.Add($"inout {fn.GeometryOutputStream}<{outType}> {StreamName(stream)}");

            sb.Append("            [maxvertexcount(").Append(fn.GeometryMaxOutputVertices).Append(")]\n");
            sb.Append("            void ").Append(fn.Name).Append('(')
              .Append(string.Join(", ", parameters)).Append(")\n            {\n");
        }
        else if (fn.IsPatchConstantFunction)
        {
            sb.Append("            ").Append(outType).Append(' ').Append(fn.Name)
              .Append("(InputPatch<").Append(inType).Append(", ")
              .Append(Math.Max(1, fn.TessellationInputControlPoints)).Append("> patch)\n            {\n");
        }
        else if (fn.Stage == HlslShaderStage.Hull)
        {
            if (fn.TessellationDomain is { } domainName)
                sb.Append("            [domain(\"").Append(domainName).Append("\")]\n");
            if (fn.TessellationPartitioning is { } partitioning)
                sb.Append("            [partitioning(\"").Append(partitioning).Append("\")]\n");
            if (fn.TessellationOutputTopology is { } topology)
                sb.Append("            [outputtopology(\"").Append(topology).Append("\")]\n");
            sb.Append("            [outputcontrolpoints(")
              .Append(Math.Max(1, fn.TessellationOutputControlPoints)).Append(")]\n");
            if (fn.TessellationMaxFactor is { } maxFactor)
                sb.Append("            [maxtessfactor(")
                  .Append(maxFactor.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture))
                  .Append(")]\n");
            if (fn.PatchConstantFunction is { } patchConstant)
                sb.Append("            [patchconstantfunc(\"").Append(patchConstant.Name).Append("\")]\n");
            sb.Append("            ").Append(outType).Append(' ').Append(fn.Name)
              .Append("(InputPatch<").Append(inType).Append(", ")
              .Append(Math.Max(1, fn.TessellationInputControlPoints))
              .Append("> patch, uint id : SV_OutputControlPointID)\n            {\n");
        }
        else if (fn.Stage == HlslShaderStage.Domain)
        {
            if (fn.TessellationDomain is { } domainName)
                sb.Append("            [domain(\"").Append(domainName).Append("\")]\n");
            var parameters = new List<string>();
            if (fn.PatchConstantStruct is { } patchConstant)
                parameters.Add($"{patchConstant.Name} CONST");
            parameters.Add($"OutputPatch<{inType}, {Math.Max(1, fn.TessellationInputControlPoints)}> patch");
            parameters.Add("float3 bary : SV_DomainLocation");
            sb.Append("            ").Append(outType).Append(' ').Append(fn.Name).Append('(')
              .Append(string.Join(", ", parameters)).Append(")\n            {\n");
        }
        else
        {
            var parameters = new List<string>();
            if (fn.InputStruct is not null)
                parameters.Add($"{inType} i");
            foreach (HlslFieldNode field in fn.PerPrimitiveInputs)
                parameters.Add(field.Semantic.Length == 0
                    ? $"{field.TypeHint} {field.Name}"
                    : $"{field.TypeHint} {field.Name} : {field.Semantic}");
            if (fn.Stage == HlslShaderStage.Compute)
                sb.Append("            [numthreads(").Append(fn.ThreadGroupX).Append(", ")
                  .Append(fn.ThreadGroupY).Append(", ").Append(fn.ThreadGroupZ).Append(")]\n");
            sb.Append("            ").Append(outType).Append(' ').Append(fn.Name).Append('(')
              .Append(string.Join(", ", parameters)).Append(")\n            {\n");
        }

        // Filter the pass-wide cbuffer table down to the ones this stage
        // actually binds (its own stage, plus any shared "" entries) —
        // different stages can bind different buffers to the same slot.
        string stage = fn.Stage.ToString();
        var cbuffers = new Dictionary<int, CbufferMetadata>();
        foreach (var (key, cb) in allCbuffers)
            if (key.Stage == stage || key.Stage == "")
                cbuffers[key.Slot] = cb;

        var ctx = new PrintContext
        {
            Cbuffers = cbuffers,
            Stage = fn.Stage,
            InputElements = fn.InputElementsByRegister,
            OutputElements = fn.OutputElementsByRegister,
            PatchConstantFields = fn.PatchConstantFields,
            IsPatchConstantFunction = fn.IsPatchConstantFunction,
            ImmediateConstantCount = (fn.ImmediateConstantWords?.Length ?? 0) / 4,
        };
        if (cbufferRenames is not null)
            foreach (var (old, fresh) in cbufferRenames)
                ctx.CbufferVarRenames[old] = fresh;
        if (resources is not null)
            foreach (HlslResourceNode res in resources)
            {
                if (res.RecoveryFallback && res.Variables.Count == 1)
                    ctx.CbufferFallbackNames[(int)res.Slot] = res.Variables[0].Name;
                if (res.Kind == HlslResourceKind.Texture)
                {
                    ctx.TextureTypeBySlot[(int)res.Slot] = res.TypeHint ?? "Texture2D";
                    ctx.TextureNameBySlot[(int)res.Slot] = res.Name;
                }
                if (res.Kind == HlslResourceKind.Sampler)
                    ctx.SamplerNameBySlot[(int)res.Slot] = res.Name;
                if (res.Kind == HlslResourceKind.Uav)
                {
                    ctx.UavNameBySlot[(int)res.Slot] = res.Name;
                    ctx.UavResourceBySlot[(int)res.Slot] = res;
                }
            }

        if (fn.OutputStruct is not null)
            sb.Append("                ").Append(outType).Append(" o = (").Append(outType).Append(")0;\n");

        PrintImmediateConstantBuffer(sb, fn.ImmediateConstantWords);

        HlslSemanticNaming.Apply(fn.Statements, cbuffers, stageInputs, stageOutputs);

        if (fuseTemps)
            HlslFuseTemps.Apply(fn.Statements, MaxFuseNodes);

        RecoverIntegerLocals(fn.Statements, ctx);

        // Buffer the body so the Unity macro defines collected during
        // printing (ctx.Macros) can be emitted ahead of the statements that
        // use them. Preprocessor directives are legal anywhere in a
        // function body, so the standalone-compile contract is preserved.
        var body = new StringBuilder();
        if (fn.SynthesizedControlPointPhase && fn.InputStruct is not null && fn.OutputStruct is not null)
        {
            // No control-point phase in the bytecode: the original entry point
            // copied the patch through unchanged, so replay that per field.
            foreach (HlslFieldNode field in fn.OutputStruct.Fields)
                if (fn.InputStruct.Fields.Any(f => f.Name == field.Name))
                    body.Append("                o.").Append(field.Name)
                        .Append(" = patch[id].").Append(field.Name).Append(";\n");
        }
        else if (fn.IsPatchConstantFunction)
        {
            // The fork phase runs once per fork instance; the instance ID is
            // the loop counter the body's relative output index reads.
            body.Append("                for (uint forkID = 0; forkID < ")
                .Append(Math.Max(1, fn.ForkInstanceCount)).Append("; forkID++)\n");
            body.Append("                {\n");
            PrintBlock(body, fn.Statements, indent: 5, ctx);
            body.Append("                }\n");
        }
        else
        {
            PrintBlock(body, fn.Statements, indent: 4, ctx);
        }

        // DXBC functions return through a `ret` instruction; a switch (or an
        // if whose merge tail got attached to the last case) can leave the
        // printer's last case holding the return, so the function falls
        // through. A trailing return is harmless when unreachable. Geometry
        // entry points are void and emit through the stream instead.
        if (fn.Stage != HlslShaderStage.Geometry
            && fn.OutputStruct is not null
            && (fn.Statements.Statements.Count == 0 || fn.Statements.Statements[^1] is not HlslReturnStatement))
            body.Append("                return o;\n");

        foreach (string name in ctx.Macros.OrderBy(n => n))
            sb.Append("                ").Append(MacroDefine(name)).Append('\n');

        // Whole-function passes. First scalar lane splits whose uses are all
        // clean collapse back into vector swizzle uses (CollapseScalarLanes),
        // then 4x4 outer-product accumulation blocks rebuild into matrix
        // multiplies (CollapseMatrixMul), then common math idioms (normalize,
        // dot, lerp, vector-by-matrix mul) simplify. Must run after
        // PrintBlock so every use in the body is visible.
        sb.Append(HlslMathSimplify.Simplify(body.ToString()));
        sb.Append("            }\n");
    }

    // The #define for a recognized source macro. The body is the bytecode's
    // exact computation — UnityObjectToClipPos expands to mul(UNITY_MATRIX_MVP,
    // v), and the shipped D3D bytecode (and this decompiled output) uses
    // unity_MatrixVP, so mul(unity_MatrixVP, v) reproduces the instructions.
    // UnityObjectToWorldPos appends w=1, which is exactly what the bytecode's
    // bare `+ unity_ObjectToWorld[3]` translation tail implies.
    private static string MacroDefine(string name) => name switch
    {
        "UnityObjectToClipPos" => "#define UnityObjectToClipPos(v) mul(unity_MatrixVP, v)",
        "UnityObjectToWorldPos" => "#define UnityObjectToWorldPos(v) mul(unity_ObjectToWorld, float4(v, 1.0))",
        "LinearEyeDepth" => "#define LinearEyeDepth(d) (1.0 / (_ZBufferParams.z * (d) + _ZBufferParams.w))",
        "Linear01Depth" => "#define Linear01Depth(d) (1.0 / (_ZBufferParams.x * (d) + _ZBufferParams.y))",
        _ => $"#define {name}(v) /* TODO: unrecognized macro {name} */ (v)",
    };

    private static void PrintBlock(StringBuilder sb, HlslBlockStatement block, int indent, PrintContext ctx)
    {
        string pad = new(' ', indent * 4);
        List<HlslStatementNode> stmts = block.Statements;
        int i = 0;
        while (i < stmts.Count)
        {
            // Runs of consecutive assignment statements are rendered together
            // so consecutive single-component extracts off the same full
            // expression can be collapsed into one vector temp (see
            // CollapseExtractChains) — the bytecode computes the value once
            // into a register, and re-rendering the RHS per lane multiplies
            // both the fetch cost and the output size.
            if (stmts[i] is HlslAssignmentStatement or HlslMultiAssignmentStatement)
            {
                int j = i;
                while (j < stmts.Count && stmts[j] is HlslAssignmentStatement or HlslMultiAssignmentStatement)
                    j++;

                var lines = new List<string>();
                for (int k = i; k < j; k++)
                    lines.AddRange(RenderStatementLines(stmts[k], ctx));

                foreach (string line in CollapseExtractChains(RevertUnityMacros(lines, ctx), ctx))
                    sb.Append(pad).Append(line).Append('\n');
                i = j;
            }
            else
            {
                PrintStatement(sb, stmts[i], indent, ctx);
                i++;
            }
        }
    }

    private static IEnumerable<string> RenderStatementLines(HlslStatementNode stmt, PrintContext ctx) => stmt switch
    {
        HlslAssignmentStatement a => RenderAssignmentLines(a.Destination, a.Expression, ctx),
        HlslMultiAssignmentStatement ma => ma.Destinations
            .Zip(ma.Expressions)
            .Where(p => p.First is not null)
            .SelectMany(p => RenderAssignmentLines(p.First!, p.Second, ctx)),
        _ => throw new InvalidOperationException($"not an assignment: {stmt.GetType().Name}"),
    };

}
