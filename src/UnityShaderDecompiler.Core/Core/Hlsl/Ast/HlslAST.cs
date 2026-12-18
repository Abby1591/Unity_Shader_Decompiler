using System.Text.Json;
using UnityShaderDecompiler.Core.DXBC.Metadata;

using UnityShaderDecompiler.Core.DXBC.IR;
namespace UnityShaderDecompiler.Core.Hlsl.Ast;

// Stage 2 — Build HLSL AST.
//
// This is a tree, not text: Shader -> SubShaders -> Pass -> {VertexFunction,
// FragmentFunction, Resources, Structs, States}. Nothing here renders
// itself; the Pretty Printer (Stage 13) is the only thing allowed to turn
// this into source text. Everything below Stage 3 (header) through
// Stage 12 (name recovery) works by populating/mutating this tree, not by
// building strings directly.
//
// HlslFunctionNode.Body is intentionally still IR statements at this
// stage — lowering IRStatement/IRExpression into real
// HlslStatementNode/HlslExpressionNode trees is Stage 10/11's job, not
// Stage 2's. Everything else here (shell, structs, resources, functions
// as named slots) is real Stage 2 structure.

public sealed class HlslShaderNode
{
    public string Name { get; init; } = "";
    public List<HlslPropertyNode> Properties { get; } = new();
    public List<HlslSubShaderNode> SubShaders { get; } = new();
    public string Fallback { get; init; } = "";
    public string CustomEditor { get; init; } = "";
    public List<string> Dependencies { get; } = new();
}

// Mirrors Unity's serialized shader property type enum
// (m_Type: Color=0, Vector=1, Float=2, Range=3, Texture=4).
public enum HlslPropertyKind
{
    Color = 0,
    Vector = 1,
    Float = 2,
    Range = 3,
    Texture = 4,
    Unknown = -1,
}

// Mirrors UnityEngine.Rendering.TextureDimension for m_DefTexture.m_TexDim.
// Only meaningful when Kind == Texture.
public enum HlslTextureDimension
{
    Unknown = -1,
    None = 0,
    Any = 1,
    Tex2D = 2,
    Tex3D = 3,
    Cube = 4,
    Tex2DArray = 5,
    CubeArray = 6,
}

public sealed class HlslPropertyNode
{
    public string Name { get; init; } = "";
    public string? Description { get; init; }

    // Kept for backward compat with earlier callers reading the raw
    // metadata.json numeric type as a string.
    public string? Type { get; init; }

    public HlslPropertyKind Kind { get; init; } = HlslPropertyKind.Unknown;
    public HlslTextureDimension TextureDimension { get; init; } = HlslTextureDimension.Unknown;

    // Texture default name from m_DefTexture.m_DefaultName ("white", "black",
    // "bump", or "" when the property declared no default).
    public string? DefaultTextureName { get; init; }

    // Raw attribute strings as Unity stored them (e.g. "HDR", "Toggle",
    // "NoScaleOffset") — not re-parsed/validated here, just carried
    // through for Stage 4's printer to emit as [Attr] before the property.
    public List<string> Attributes { get; init; } = new();

    public JsonElement? DefaultValue { get; init; }

    // Typed default from the Metadata layer (float[4]; components unused by
    // a Float/Range default are just zeros). Prefer this over DefaultValue.
    public float[] DefaultComponents { get; init; } = Array.Empty<float>();

    // Only populated for Kind == Range. Unity serializes a Range property's
    // min/max into the metadata DefaultValue slots {x:default, y:min, z:max}
    // (m_Type==3), so bounds = (DefaultComponents[1], DefaultComponents[2]).
    // Null when the metadata carried no default — then no bounds are known.
    public (float Min, float Max)? Range { get; init; }
}

public sealed class HlslSubShaderNode
{
    public Dictionary<string, string> Tags { get; } = new();
    public int? Lod { get; init; }
    public List<HlslPassNode> Passes { get; } = new();
}

// Mirrors UnityEngine.Rendering.CullMode.
public enum HlslCullMode { Off = 0, Front = 1, Back = 2 }

// Mirrors UnityEngine.Rendering.CompareFunction — used for both ZTest and
// stencil comparison.
public enum HlslCompareFunction
{
    Disabled = 0, Never = 1, Less = 2, Equal = 3, LessEqual = 4,
    Greater = 5, NotEqual = 6, GreaterEqual = 7, Always = 8,
}

// Mirrors UnityEngine.Rendering.BlendMode.
public enum HlslBlendMode
{
    Zero = 0, One = 1, DstColor = 2, SrcColor = 3, OneMinusDstColor = 4,
    SrcAlpha = 5, OneMinusSrcColor = 6, DstAlpha = 7, OneMinusDstAlpha = 8,
    SrcAlphaSaturate = 9, OneMinusSrcAlpha = 10,
}

// Mirrors UnityEngine.Rendering.BlendOp.
public enum HlslBlendOp { Add = 0, Subtract = 1, ReverseSubtract = 2, Min = 3, Max = 4 }

// Mirrors UnityEngine.Rendering.StencilOp.
public enum HlslStencilOp
{
    Keep = 0, Zero = 1, Replace = 2, IncrementSaturate = 3,
    DecrementSaturate = 4, Invert = 5, IncrementWrap = 6, DecrementWrap = 7,
}

// Unity's compiled m_FogMode: 0 means "not set" in practice (fog block
// wasn't authored), rather than a real mode — everything else matches
// UnityEngine.FogMode.
public enum HlslFogMode { None = 0, Linear = 1, Exp2 = 2, Exp = 3 }

public sealed class HlslBlendState
{
    public HlslBlendMode SrcBlend { get; init; } = HlslBlendMode.One;
    public HlslBlendMode DstBlend { get; init; } = HlslBlendMode.Zero;
    public HlslBlendMode SrcBlendAlpha { get; init; } = HlslBlendMode.One;
    public HlslBlendMode DstBlendAlpha { get; init; } = HlslBlendMode.Zero;
    public HlslBlendOp BlendOp { get; init; } = HlslBlendOp.Add;
    public HlslBlendOp BlendOpAlpha { get; init; } = HlslBlendOp.Add;

    // Raw ColorWriteMask bit flags (Red=8,Green=4,Blue=2,Alpha=1, All=15);
    // null means "not specified" (defaults to All), distinct from 0
    // ("write nothing") which Unity does allow.
    public int? ColorMask { get; init; }
}

public sealed class HlslStencilFaceState
{
    public HlslCompareFunction Comp { get; init; } = HlslCompareFunction.Always;
    public HlslStencilOp Fail { get; init; } = HlslStencilOp.Keep;
    public HlslStencilOp ZFail { get; init; } = HlslStencilOp.Keep;
    public HlslStencilOp Pass { get; init; } = HlslStencilOp.Keep;
}

public sealed class HlslRenderState
{
    public HlslCullMode Cull { get; init; } = HlslCullMode.Back;
    public HlslCompareFunction ZTest { get; init; } = HlslCompareFunction.LessEqual;
    public bool ZWrite { get; init; } = true;
    public bool ZClip { get; init; } = true;
    public bool Lighting { get; init; }
    public HlslFogMode FogMode { get; init; } = HlslFogMode.None;
    public bool AlphaToMask { get; init; }
    public float OffsetFactor { get; init; }
    public float OffsetUnits { get; init; }
    public bool Conservative { get; init; }

    public int StencilRef { get; init; }
    public int StencilReadMask { get; init; } = 255;
    public int StencilWriteMask { get; init; } = 255;
    public HlslStencilFaceState StencilFront { get; init; } = new();
    public HlslStencilFaceState StencilBack { get; init; } = new();

    public bool SeparateBlend { get; init; }
    public HlslBlendState Blend { get; init; } = new();
    // Only meaningful when SeparateBlend is true (MRT blending) — index 0
    // duplicates Blend for the common single-target case.
    public List<HlslBlendState> BlendTargets { get; } = new();

    // ShaderLab [Property] references, keyed by field path ("zTest",
    // "blend.srcBlend", "stencilComp", ...). The serialized state only holds
    // the unresolved placeholder value, so these are what to print.
    public Dictionary<string, string> PropertyRefs { get; } = new();
}

public sealed class HlslPassNode
{
    public string Name { get; init; } = "";
    public string UsePass { get; init; } = "";
    // GrabPass texture name (Unity defaults to _GrabTexture); empty for a
    // normal pass. A grab pass has no programs of its own.
    public string GrabPassName { get; init; } = "";
    public Dictionary<string, string> Tags { get; } = new();

    // Raw render-state JSON, kept for anything Stage 6's typed parse
    // doesn't cover yet (or as a fallback if parsing throws on an
    // unexpected shape) — State below is what Stage 13 should actually
    // print from.
    public JsonElement RenderStateRaw { get; init; }
    public HlslRenderState State { get; set; } = new();

    public HlslFunctionNode? VertexFunction { get; set; }
    public HlslFunctionNode? FragmentFunction { get; set; }
    public HlslFunctionNode? GeometryFunction { get; set; }
    public HlslFunctionNode? HullFunction { get; set; }
    public HlslFunctionNode? DomainFunction { get; set; }
    public HlslFunctionNode? ComputeFunction { get; set; }

    public List<HlslResourceNode> Resources { get; } = new();
    public List<HlslStructNode> Structs { get; } = new();

    // Keywords of the compiled variants this pass was folded from, beyond the
    // base state. Declared with #pragma multi_compile; the bodies live in
    // Variants when that list is non-empty.
    public List<string> FoldedKeywords { get; } = new();

    // Compiled keyword permutations that carry their own body (each Keyword
    // is one this variant enables that the base body does not). Empty when
    // the pass has too many permutations to re-emit, in which case the base
    // body covers every keyword state.
    public List<HlslPassVariant> Variants { get; } = new();

    // Independent resource/declaration scope per exact matched pair (03C).
    public List<HlslExactVariantCase> ExactVariantCases { get; } = new();
    public int? ExactVariantProbe { get; set; }

    // Lowest Unity shader target that compiles the attached bytecode. The
    // original #pragma target is not serialized, so this is inferred from the
    // shader models of the programs themselves.
    public HlslShaderTarget Target { get; set; } = HlslShaderTarget.None;

    // Cbuffer layout recovered from the ShaderLab metadata (per-pass
    // replacement for the stripped RDEF chunk), keyed by (register slot,
    // stage). Stages bind their own tables, so a slot number alone is
    // ambiguous — UnityPerDraw and $Globals can both occupy b0 in one
    // pass, just in different stages. Stage "" is a buffer shared by all
    // stages. Stage 13 uses it to render cbN[slot] reads as the real
    // variable names instead of opaque cbN_values arrays.
    public Dictionary<(int Slot, string Stage), CbufferMetadata> Cbuffers { get; } = new();

    // Stage name -> indices into the blob's flat subprogram array, from the
    // ShaderLab serialization. Empty when the pass has no own programs (a
    // UsePass reference, or a GrabPass shell).
    public Dictionary<string, List<int>> ProgramIndices { get; } = new();
    public Dictionary<(string Stage, int Index), List<TextureBindingMetadata>> ProgramTextureBindings { get; } = new();
    public Dictionary<(string Stage, int Index), List<TextureBindingMetadata>> ProgramBufferBindings { get; } = new();
    public Dictionary<(string Stage, int Index), List<CbufferMetadata>> ProgramConstantBuffers { get; } = new();
    public bool UsesRecoveredCbuffers => ProgramConstantBuffers.Count > 0;
    public Dictionary<HlslFunctionNode, Dictionary<(int Slot, string Stage), CbufferMetadata>> FunctionCbuffers { get; } = new();
    public Dictionary<(int Slot, string Stage), CbufferMetadata> CbuffersFor(HlslFunctionNode function) =>
        FunctionCbuffers.TryGetValue(function, out var local) ? local : Cbuffers;

    // Register slots are local to a program. Keep stage/variant lookups apart
    // from the pass-wide union of resource declarations.
    public Dictionary<HlslFunctionNode, List<HlslResourceNode>> FunctionResources { get; } = new();
    public List<HlslResourceNode> ResourcesFor(HlslFunctionNode function) =>
        FunctionResources.TryGetValue(function, out var local) ? local : Resources;

    public IEnumerable<HlslFunctionNode> Functions()
    {
        foreach (var f in new[]
                 {
                     VertexFunction, FragmentFunction, GeometryFunction,
                     HullFunction, DomainFunction, ComputeFunction,
                 })
        {
            if (f is not null)
                yield return f;
        }
    }
}

public sealed record HlslExactVariantCase(int Ordinal, string Guard, string[] Keywords,
    int VertexIndex, int FragmentIndex, HlslPassNode Body)
{
    public bool IsProjected { get; init; }
}

// A compiled keyword permutation of a pass, beyond the base body. Keywords
// are the ones it enables that the base body does not.
public sealed class HlslPassVariant
{
    public List<string> Keywords { get; } = new();
    public HlslFunctionNode? VertexFunction { get; set; }
    public HlslFunctionNode? FragmentFunction { get; set; }
    public HlslFunctionNode? GeometryFunction { get; set; }
    public HlslFunctionNode? HullFunction { get; set; }
    public HlslFunctionNode? DomainFunction { get; set; }
    public HlslFunctionNode? ComputeFunction { get; set; }
    public List<HlslStructNode> Structs { get; } = new();
}

// Unity "#pragma target" levels the emitted bytecode needs: SM4.0 is target
// 3.5, SM5.0 is 4.5, and hull/domain need 5.0. Values are tenths (35 = 3.5).
public enum HlslShaderTarget { None = 0, Sm35 = 35, Sm45 = 45, Sm50 = 50 }

public enum HlslShaderStage
{
    Vertex,
    Fragment,
    Geometry,
    Hull,
    Domain,
    Compute,
}

public sealed class HlslFunctionNode
{
    // Canonical per-stage name (Stage 9): vert/frag/geom/hull/domain/comp.
    // No collision risk between passes — each Pass has its own function
    // slots, so every pass's vertex function is just called "vert".
    public string Name { get; init; } = "";

    // Original per-subprogram label (e.g. "program3") this was built
    // from — kept for cross-referencing Program.cs's debug output /
    // program{i}.hlsl / program{i}.dxbc against the AST.
    public string SourceName { get; init; } = "";

    public HlslShaderStage Stage { get; init; }

    public uint[]? ImmediateConstantWords { get; init; }

    public HlslStructNode? InputStruct { get; set; }
    public HlslStructNode? OutputStruct { get; set; }

    // Hull/domain entry-point metadata recovered from the dcl_* declarations.
    // These were compile directives in the source, so only the values that
    // survive in the bytecode can be reproduced.
    public string? TessellationDomain { get; set; }            // tri/quad/isoline
    public string? TessellationPartitioning { get; set; }      // integer/pow2/fractional_odd/fractional_even
    public string? TessellationOutputTopology { get; set; }    // point/line/triangle_cw/triangle_ccw
    public int TessellationInputControlPoints { get; set; }
    public int TessellationOutputControlPoints { get; set; }
    public float? TessellationMaxFactor { get; set; }

    // dcl_thread_group for compute entry points.
    public uint ThreadGroupX { get; set; }
    public uint ThreadGroupY { get; set; }
    public uint ThreadGroupZ { get; set; }

    // A hull program with only a fork phase has no control-point program to
    // decompile; the entry point is emitted as a pass-through of the
    // matching fields instead.
    public bool SynthesizedControlPointPhase { get; set; }

    // The patch-constant program of a hull shader (fork/join phase), emitted
    // as the function named by [patchconstantfunc(...)].
    public HlslFunctionNode? PatchConstantFunction { get; set; }
    public HlslStructNode? PatchConstantStruct { get; set; }
    public bool IsPatchConstantFunction { get; set; }
    public int ForkInstanceCount { get; set; } = 1;

    // Output-register index -> patch-constant struct field, so fork/join
    // writes land in `edges[i]` / `inside` instead of the control-point
    // output fields of the same register numbers.
    public Dictionary<uint, HlslPatchConstantField> PatchConstantFields { get; } = new();

    // Geometry stage entry-point metadata, recovered from the declaration
    // stream (dcl_inputprimitive / dcl_maxout / dcl_outputtopology).
    // SFI0 only holds feature flags, not these geometry declarations.
    public string? GeometryInputPrimitive { get; set; }   // point/line/triangle/lineadj/triangleadj
    public int GeometryInputVertexCount { get; set; }
    public int GeometryMaxOutputVertices { get; set; }
    public string GeometryOutputStream { get; set; } = "TriangleStream";

    // dcl_stream slots; stream 0 is the default when the shader declares none.
    public List<uint> GeometryStreams { get; } = new();

    // System values that belong to the whole primitive (SV_PrimitiveID)
    // rather than each vertex. HLSL requires them as separate GS parameters,
    // so they are kept out of InputStruct.
    public List<HlslFieldNode> PerPrimitiveInputs { get; } = new();

    // ISGN/OSGN elements grouped by register index. A register can be
    // split across two elements with disjoint masks (packed attributes —
    // e.g. TEXCOORD0.xy + TEXCOORD1.zw sharing register o1), and the struct
    // already declares one field per element. The printer consults this map
    // to route a component write/read to the element whose mask covers it,
    // so `o1.zw` becomes `o.texcoord1.xy`, not the invalid `o.texcoord0.zw`.
    public Dictionary<uint, List<UnityShaderDecompiler.Core.DXBC.Chunks.SignatureElement>> InputElementsByRegister { get; } = new();
    public Dictionary<uint, List<UnityShaderDecompiler.Core.DXBC.Chunks.SignatureElement>> OutputElementsByRegister { get; } = new();

    // Populated verbatim from the IR pipeline's output for this
    // subprogram — kept for anything that wants the flat original-order
    // list (debug dumps, cross-checking). Statements below (Stage 10) is
    // the real structured tree; prefer that for anything doing actual
    // codegen.
    public List<UnityShaderDecompiler.Core.DXBC.IR.IRStatement> Body { get; } = new();

    // Stage 10 — If/Loop/Switch/etc as real nested nodes instead of a
    // flat list with begin/end markers you have to track by hand.
    public HlslBlockStatement Statements { get; set; } = new();
}

public enum HlslResourceKind
{
    ConstantBuffer,
    Texture,
    Sampler,
    Uav,
}

public sealed class HlslCBufferVariable
{
    public string Name { get; init; } = "";
    public string TypeName { get; init; } = "float4"; // reconstructed from RDEF's TypeClass/TypeKind/dims
    public uint Offset { get; init; }
    public uint Size { get; init; }
    internal CbufferStructureArray? StructureArray { get; init; }
    internal bool PhysicalMatrixColumns { get; init; }

    // When non-null, this variable is a synthesized float4 array (an RDEF-less
    // cbuffer fallback: one element per accessed 16-byte slot, so the cbN[slot]
    // references in the body resolve). The printer emits it as `float4 Name[N];`.
    public int? ArraySize { get; init; }
}

public sealed class HlslResourceNode
{
    public string Name { get; set; } = "";
    public HlslResourceKind Kind { get; init; }
    public uint Slot { get; init; }
    public bool RecoveryAutoBind { get; set; }
    public bool RecoveryFallback { get; set; }
    public uint? UavStructureStride { get; init; }
    public bool UavGloballyCoherent { get; init; }
    public string? UavRecoveryDiagnostic { get; init; }

    // e.g. "Texture2D", "TextureCube", "SamplerState" — filled in where
    // IRDeclaration carries enough info (ResourceDimension); left null
    // otherwise rather than guessing.
    public string? TypeHint { get; init; }

    // Only populated for Kind == ConstantBuffer, from RDEF (the actual
    // member layout Unity's compiler produced) — empty if no RDEF match
    // was found, not an error, just means Stage 7's CBUFFER_START/END
    // body will come out empty for that buffer.
    public List<HlslCBufferVariable> Variables { get; } = new();
}

public sealed class HlslStructNode
{
    public string Name { get; init; } = "";
    public List<HlslFieldNode> Fields { get; } = new();
}

public sealed class HlslFieldNode
{
    public string Name { get; init; } = "";
    public string Semantic { get; init; } = "";

    // Type recovery for scalar/vector width isn't reliable from a single
    // dcl_input/dcl_output alone (mask tells you component count, not
    // float vs int vs uint) — left as a hint for Stage 8 to firm up, not
    // invented here.
    public string TypeHint { get; init; } = "float4";

    // Non-zero for an array field such as the tess-factor array
    // `float edges[3] : SV_TessFactor`.
    public int ArraySize { get; init; }
}

// One patch-constant output chunk: the field it writes plus, for array
// fields (SV_TessFactor), the element it starts at.
public readonly record struct HlslPatchConstantField(string Field, bool IsArray, int Index);