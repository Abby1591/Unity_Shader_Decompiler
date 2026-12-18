# Unity 2021 D3D11 recovery extensions

The recovery paths described here extend the original decompiler for serialized
D3D11 shader data observed in Unity 2021.3, while retaining the Unity 6 golden
corpus and default CLI workflow. The compiler/IPC reverse-engineering
specification in [shader_parser_spec.md](shader_parser_spec.md) describes a
different layer (Unity 2022.3 compiler responses); it is not a complete
description of serialized player assets. This guide describes **the current
implementation and its observed inputs**, not a universal Unity binary format.

## Supported inputs and boundaries

| Input or operation | Scope |
| --- | --- |
| Shader JSON exported by AssetStudio or AssetRipper | Supported schema aliases are normalized by the existing JSON loader. D3D11 is selected explicitly. |
| Multi-segment serialized shader blobs | Flatten the 2019.3+ entry layout (count followed by 12-byte entries); preserve indices and payload bytes. |
| Program-local parameter records | Recognize the observed version `202012090` layout. Unsupported layouts are recorded as failures. |
| D3D11 SM4/SM5 DXBC | Use the existing compiler pipeline with declaration, operand and IR corrections. |
| Exact VS/PS variants | Experimental schema-1 handoff generated from source exports, with strict pass, keyword and user-varying checks. |
| Projected or advanced stage chains | Experimental schemas 2–5; stricter, schema-specific constraints apply. Not a general keyword reconstruction or conversion mechanism. |
| Other backends and engine versions | No claim of general support, including Vulkan, GLES, Metal, DXIL or Android runtime compatibility. |

Names, layouts or state not carried by the export or DXBC cannot be reconstructed
reliably merely from the original shader's name, property order, resource
extents, or the presence of a keyword.

## Stage 0 — extraction and metadata

Source: [Extract.py](../Extract.py), [libs/blob.py](../libs/blob.py),
[libs/parameter_blob.py](../libs/parameter_blob.py), and
[libs/metadata.py](../libs/metadata.py).

1. Decode `m_CompressedBlob` from base64 and select platform identifier 4
   (D3D11) in `m_Platforms`. Select the corresponding offsets, compressed
   lengths and decompressed lengths.
2. Decompress each LZ4 segment, validating the parallel arrays, offset/size
   ranges, and returned byte lengths.
3. For multiple segments, read the first segment's serialized program table:
   a signed little-endian 32-bit count followed by entries of three signed
   32-bit fields, `offset`, `length`, `segment`. Check the table size and
   each entry against its original segment. Concatenate segments and rewrite
   each entry to `offset = segmentBase + originalOffset`, with segment 0.
   The entry index, length and referenced payload remain unchanged. Single
   segments are returned without relocation.
4. Build the ShaderLab metadata from `m_ParsedForm`, and associate supported
   parameter records with the D3D11 programs referenced by each pass.
5. Write `blob.bin`, `metadata.json` and an optional matching dummy shader.
   Source JSON is not rewritten. If metadata extraction fails, treat an
   already-written blob as incomplete output until extraction succeeds.

The parameter-record reader recognizes the following observed sequence:

```text
i32 version (202012090)
buffer count
  buffer name, size
  variable count and variable records
  structure count, structure layout and variable records
resource count
  resource name, kind, slot, kind-specific fields
```

Names use length-prefixed ASCII with four-byte alignment. Variable records
carry a serialized type, rows, columns, matrix flag, array count, and byte
offset. This is a bounded parser for the observed layout, not a decoder of
arbitrary Unity parameter formats. Unrecognized kinds, invalid layouts and
unparsed record tails are rejected.

### Additional metadata fields

These augment the legacy `metadata.json` shell; they are not HLSL source.

| Field | Location and interpretation |
| --- | --- |
| `parameterRecords` | Root object keyed by serialized entry index. Holds decoded `constantBuffers`, `constantBufferBindings`, `textures` and, when present, `resourceBuffers`. |
| `parameterRecordFailures` | Root object keyed by unsupported or invalid referenced entry index, with a diagnostic reason. |
| `programBindings` | Per-pass maps of stage name to program-index keys. Each entry contains a nullable `parameterIndex`, textures and read-only buffers. |
| `commonConstantBufferBindings` | Per-pass, per-stage explicit shared cbuffer binding names and slots, when available. |

The association uses aligned `m_PlayerSubPrograms` and
`m_ParameterBlobIndices` groups; the referenced GPU entry must agree with the
serialized program type. Legacy exports may still contribute supported common
bindings. Per-program SRV evidence takes precedence over conflicting common
bindings. An ambiguous association is not deliberately resolved by material
property or declaration order. Unknown parameter records are not full
reflection data, and missing records can leave resources or layouts unresolved.

## Stage 1 — bounded program and DXBC inventory

Source: [ShaderProgram.cs](../src/UnityShaderDecompiler.Core/Unity/Blob/ShaderProgram.cs),
[ShaderSubProgram.cs](../src/UnityShaderDecompiler.Core/Unity/Blob/ShaderSubProgram.cs),
[UnityShaderBlob.cs](../src/UnityShaderDecompiler.Core/DXBC/Extraction/UnityShaderBlob.cs),
[DxbcFile.cs](../src/UnityShaderDecompiler.Core/DXBC/Container/DxbcFile.cs), and
[ShdrParser.cs](../src/UnityShaderDecompiler.Core/DXBC/Instructions/ShdrParser.cs).

The serialized entry table contains both GPU programs and parameter records.
Known decoded or unsupported parameter indices from metadata are excluded from
GPU-program loading; conflicting parameter/program references are rejected.
Program reads are bounded by the individual entry length, not only the outer
blob length. Invalid entries are left unresolved rather than used as an
allocation size. DXBC container parsing validates the container and chunk
table. In inventory-only mode, shader token framing is checked without
allocating full instruction objects for unselected candidates.

The compiler IPC header's texture, sampler, cbuffer and UAV values are
**extents**, not counts of actually bound resources. Stripped or missing
reflection chunks do not authorize synthesis of resources from those extents.

One DXBC correction concerns [SFI0](../src/UnityShaderDecompiler.Core/DXBC/Chunks/SFI0%20Chunk.cs):
the implementation reads an eight-byte little-endian feature mask, retaining
unknown bits; the viewport/render-target array-index flag is represented as
`0x2000`. It does not interpret SFI0 as a statistics array. Temp counts and
thread-group declarations come from the shader instruction stream. Tests in
`BlobAndDxbcTests` and the offline spec vectors cover this representation.

## IR, SSA and HLSL recovery

The core pipeline continues to build IR, CFG and SSA, optimize, leave SSA,
bind metadata, and emit the HLSL AST. Recovery changes are distributed through
[DXBC/IR](../src/UnityShaderDecompiler.Core/DXBC/IR/),
[Core/Analysis](../src/UnityShaderDecompiler.Core/Core/Analysis/),
[Core/Optimizations](../src/UnityShaderDecompiler.Core/Core/Optimizations/) and
[Core/Hlsl/Ast](../src/UnityShaderDecompiler.Core/Core/Hlsl/Ast/).

| Recovery area | Intended behavior |
| --- | --- |
| Integer and raw-word semantics | Distinguish signed, unsigned and floating operations. Preserve bit patterns through explicit casts, typed immediates, masks, comparison/select operations, and proven SSA-local typing. Avoid guessing a numeric interpretation from a word's magnitude. |
| Control flow | Preserve nested phi copies at merged `endif` locations and conservative merge typing. |
| Opcode semantics | Preserve explicit texture mip levels, exact dot-product arity, simultaneous `sincos` operands, and typed operand modifiers. |
| Resource operations | Recover supported UAV declarations, atomic operations, structured loads, read-only buffer names and immediate constant-buffer declarations. |
| HLSL emission | Emit entry pragmas once per pass; use invariant formatting and conservative generated-identifier canonicalization. Preserve differing literal values, semantics, resource names and unknown uses. |

The default variant deduplicator preserves original first-match ordering:
adjacent equal bodies can share a guard, and only the trailing run equal to
the fallback can be removed. Generated struct identifier normalization is
limited to recognized syntactic positions. CRLF is normalized for the
comparison key only; emitted HLSL and raw fallback keys retain their original
text. See `RecoveryVariantDedupTests` for line-ending and ordering regressions.

### Program-local constant buffer recovery

Source: [CbufferRecovery.cs](../src/UnityShaderDecompiler.Core/DXBC/Metadata/CbufferRecovery.cs)
and [CbufferRecovery.Structures.cs](../src/UnityShaderDecompiler.Core/DXBC/Metadata/CbufferRecovery.Structures.cs).

A register slot is meaningful only in the associated stage/program. The
resolved layout is attached to each pass by `(stage, programIndex)`. A shared
parameter record may be cached by stage, but does not make different stages
share a register layout.

- Prefer explicit binary-record bindings and matching definitions. Explicit
  common bindings may fill unclaimed names/slots when the matching local
  definition is unambiguous. Common layout members are accepted only with
  suitable name, size, offset and non-overlap evidence. `$Globals` inference
  at b0 is deliberately restricted to corroborated common metadata.
- Supported local members include float and signed-int scalar/vector values,
  certain arrays and 4x4 float matrices. Recover byte offsets and packing;
  do not infer unsupported types, overlapping members or layouts that exceed
  a buffer. Physical matrix columns are tracked for suitable binary-backed
  layouts instead of assuming row-vector indexing.
- Some complete structure arrays (homogeneous float4 or float4x4 members,
  verified packed members, and specific known mixed instancing layouts) can
  be enabled within a fresh exact case. Schema compatibility, field offsets,
  stride, declaration extent, stage and keyword evidence constrain the
  conversion. Arbitrary nested or mixed structures are not generalized.
- Finite relative-index domains or alignment facts can be established while
  SSA definitions are available. An exact VS/PS linkage can contribute a
  narrowly proven stereo input domain, without annotating shared candidates
  or projected pairs. Unknown addressing remains unresolved rather than
  inventing a named member. Known flexible-layout exceptions are deliberately
  restricted to specific buffer/member layouts and declarations.

Packed scalar access, matrix orientation, dynamic addressing, cbuffer extents
and structure arrays have separate targeted regression cases. A named cbuffer
is not itself proof that Unity will bind the same layout at runtime.

## Experimental exact variant plans

The default decompilation path is unchanged by the presence of the planning
tools. Exact mode is opt-in via `--exact-variant-plan <file>`.

### Reproducible workflow

Run from the repository root with Python 3.10+, `lz4`, and .NET 10. The
following example uses the shipped corpus rather than private shader assets.

```bash
python -m pip install lz4
python Extract.py "shaders_json/Corpus_01 Properties.json"

python tools/audit_variants.py "shaders_json/Corpus_01 Properties.json" "Output/Corpus_01 Properties/blob.bin" --out "Output/Corpus_01 Properties/inventory.json"
python tools/plan_variants.py "shaders_json/Corpus_01 Properties.json" "Output/Corpus_01 Properties/blob.bin" --out "Output/Corpus_01 Properties/plan.json"
python tools/prepare_exact_variants.py "shaders_json/Corpus_01 Properties.json" "Output/Corpus_01 Properties/blob.bin" --out "Output/Corpus_01 Properties/exact.json"
python tools/audit_variant_gaps.py "shaders_json/Corpus_01 Properties.json" "Output/Corpus_01 Properties/blob.bin" --exact-plan "Output/Corpus_01 Properties/exact.json" --out "Output/Corpus_01 Properties/gaps.json"
```

For this corpus export the Python workflow reports one observed state, one
compatible exact VS/PS pair and zero gap classifications. The inventory, dry
run plan and gap audit are optional diagnostics. `prepare_exact_variants.py`
rebuilds the dry run plan directly from the original export, flattened blob
and sibling metadata, then writes a *different*, compact, schema-1 handoff.
Do not pass the dry run `plan.json` as the CLI's exact plan.

| Tool | Purpose |
| --- | --- |
| [audit_variants.py](../tools/audit_variants.py) | Inventory original pass/stage references; report rejected references, keyword states and pairing evidence. |
| [plan_variants.py](../tools/plan_variants.py) | Dry run only; group stage candidates and classify observed states. Optional `--metadata` overrides the adjacent metadata file. |
| [prepare_exact_variants.py](../tools/prepare_exact_variants.py) | Emit only unique compatible exact VS/PS cases (schema 1), fingerprinted to the actual blob and metadata file bytes. |
| [audit_variant_gaps.py](../tools/audit_variant_gaps.py) | Evidence-only gap analysis for missing ForwardBase states; optional `--exact-plan` checks the supplied handoff. Does not select replacements. |

All four tools take source JSON and blob as positional arguments and require
`--out <file>`. Inventory and plans are generated artifacts. Keep them under
`Output/` or another ignored local output directory.

Run a probe (ordinal 0 is the first compatible case in each nonempty pass):

```bash
dotnet run -c Release --project "src/UnityShaderDecompiler.Cli/UnityShaderDecompiler.Cli.csproj" -- "Output/Corpus_01 Properties" --compact-log --exact-variant-plan "Output/Corpus_01 Properties/exact.json" --exact-variant-probe 0 --out-root "Output/ExactProbe"
```

Then emit the guarded version, if wanted:

```bash
dotnet run -c Release --project "src/UnityShaderDecompiler.Cli/UnityShaderDecompiler.Cli.csproj" -- "Output/Corpus_01 Properties" --compact-log --exact-variant-plan "Output/Corpus_01 Properties/exact.json" --out-root "Output/ExactDispatch"
```

Probes emit one selected body per nonempty pass without the keyword guards.
The ordinal must exist in **every** nonempty pass, not just the first one.
The guarded version groups equivalent complete rendered bodies, including
resources, and retains their state guards. It intentionally emits
`#error RECOVERY_03C_UNRESOLVED_KEYWORD_STATE` for unmatched states. Exact
mode does not reconstruct the original `multi_compile` / `shader_feature`
pragmas. It is not a ready-to-import replacement for every runtime state.

### Plan format and validation

Source: [ExactVariantPlan.cs](../src/UnityShaderDecompiler.Core/ExactVariantPlan.cs)
and [Decompiler.ExactVariants.cs](../src/UnityShaderDecompiler.Core/Decompiler.ExactVariants.cs).

A compact plan records:

- `schemaVersion`, `shader`, `blobSha256`, and `metadataFileSha256`;
- `passes[]`: serialized `subShader` and `passIndex`, the observed keyword
  `domain`, `observedCount`, and selected `cases[]`;
- each case's active `keywords`, full Boolean `guard`, `vertexIndex` and
  `fragmentIndex`; optional fields are permitted only by the relevant schema.

The guard explicitly enables or excludes each keyword in the observed domain.
An empty domain uses the guard `1`. Re-extracting, changing line endings in the
metadata file, or editing the blob invalidates the plan fingerprint: regenerate
the plan from the matching original inputs. Do not alter hashes to bypass the
check.

The C# loader and dispatcher check hashes, shader identity, matching pass and
stage inventories, keyword domains, canonical guards, duplicate states,
unique candidate references, and the stage chain. User-varying compatibility
checks semantic name/index, register, component type and mask coverage for
non-system inputs. It does **not** prove interpolation-mode, system-value,
numeric or runtime equivalence. A nonempty pass with no acceptable cases, a
missing required stage, or an incompatible selected chain is an error.

| Schema | Implemented scope |
| --- | --- |
| 1 | Unique exact VS/PS pairs from the public Python handoff generator. |
| 2 | Restricted experimental `VERTEXLIGHT_ON` projection with a donor vertex, ForwardBase, matching output signatures and no exact fragment. Not general keyword substitution. |
| 3 | Conservative stage-domain projection using actual stage inventories; only specified stage-local keyword differences are admitted; stereo domains are rejected. |
| 4 | Source/hash-bound measured CTI/LOD Leaves experiment, with specific donor and native route validations. Not a general-purpose schema. |
| 5 | Exact VS/PS + geometry or paired hull/domain stage chains; no projection, no combined geometry+tessellation in this schema. A required hull patch-constant function must be present. |

The public core Python generator produces **schema 1 only**. More specialized
experimental plans are not promised by the core generator. Do not fabricate
a plan by treating an unresolved or projected state as equivalent merely
because the shader compiles.

### Selective decoding and diagnostics

With an exact plan, the default optimized scan inventories all candidates
but materializes full IR/AST only for the required program indices. An
unselected candidate still undergoes serialized-entry, DXBC framing, stage,
keyword and signature checks. With `--fail-on-error`, unselected candidates
receive full DXBC operand decoding, but are still not materialized into IR/AST
unless required. `--exact-variant-full-scan`, `--dump-stages`, or
`--save-subprograms` restore the all-program scope for diagnostics and
artifacts. They can require substantially more memory.

Each exact case gets a fresh resource scope including only its attached
programs. Shared functions are isolated as needed because naming/fusion can
mutate the AST. Equivalence of complete rendered text is assessed only after
rendering the resources and functions; an input hash alone does not establish
equivalent output HLSL.

For performance comparisons, use the same input hashes, plan, options and
configuration. The `PROFILE` diagnostics distinguish wall time, process
working set, managed memory estimates and cumulative allocation traffic.
The reported initial IR runs and full DXBC decodes exclude later per-case
isolation/re-linking work. Do not compare allocation traffic with peak live
process memory. No general performance guarantee is made.

## Troubleshooting

| Diagnostic | What to check |
| --- | --- |
| `No Direct3D11 platform (4)` | The export does not contain the D3D11 platform expected by the extractor. Use a matching D3D11 build/export, not another graphics API disguised as DXBC. |
| Invalid/truncated segment, entry or chunk | Check that the input is complete and matches the supported layout. Do not repair offsets by guessing. |
| `Parameter metadata: ... unsupported` | Read `parameterRecordFailures` in the extracted metadata. The unsupported records are not decoded as GPU programs. Some resources may remain unnamed. |
| Exact plan SHA256 or shader mismatch | Regenerate the plan from the matching JSON, blob and metadata bytes. |
| Invalid/missing exact candidate or user-varying mismatch | Inspect the inventory/dry run and pass-stage references. Do not change the guard to select a different program merely to satisfy validation. |
| Probe ordinal not present | Pick a valid shared ordinal across all nonempty passes, or inspect the plan's case counts. |
| `RECOVERY_03C_UNRESOLVED_KEYWORD_STATE` | An observed or unobserved state is outside the emitted plan. Inspect guard coverage and test a supported probe; do not remove the intentional error fallback. |
| SSA or suspected semantic regression | Reproduce with `--fail-on-error`, `--dump-stages`, and the same inputs. `--no-surface-shaders` and `--keep-register-bindings` can help inspect raw reconstructed passes and binding layouts. |

## Validation and contribution checklist

Run from the repository root:

```bash
python -m pip install lz4
python -m unittest discover -s tests -p "test_*.py"
dotnet test UnityShaderDecompiler.sln -c Release --filter "Category!=D3D"
dotnet run -c Release --project "src/UnityShaderDecompiler.Cli/UnityShaderDecompiler.Cli.csproj" -- --run-spec-tests
```

On Windows, with the native D3D compiler available, also run the complete
solution tests and relevant end-to-end verification (build the Debug CLI
before the end-to-end scripts, or use their `--parser` override):

```bash
dotnet test UnityShaderDecompiler.sln -c Release
dotnet build UnityShaderDecompiler.sln
python tests/e2e/test_corpus_shaders.py
python tests/e2e/test_source_fidelity.py
python tests/e2e/test_faithfulness.py --filter Corpus_05
dotnet run -c Release --project "src/UnityShaderDecompiler.Cli/UnityShaderDecompiler.Cli.csproj" -- --recompile-verify-all
```

The faithfulness runner needs the matching extracted shader folders in
`Output/`; generate them with Stage 0 first if needed. The recompile-all CLI
checks shaders in its verification input directory; decompile the desired
corpus before running it.

| Test area | Regression coverage examples |
| --- | --- |
| Extraction/metadata | `test_segment_recovery.py`, `test_parameter_blob.py`, `test_typed_bindings.py`, `test_common_cbuffer_bindings.py` |
| Container/instruction validity | `RecoveryBoundedSubprogramTests`, `RecoveryInventoryDxbcTests`, `BlobAndDxbcTests` |
| IR correctness | `RecoveryNestedPhiTests`, `RecoveryWordMaskTests`, `RecoverySplitMinMaxTests`, `RecoveryNumericDomainTests`, `RecoveryExplicitLodTests`, `RecoverySincosParallelTests` |
| Resource/layout recovery | `RecoveryResourceTests`, `RecoveryAtomicTests`, `RecoveryCbufferTests`, `RecoveryMatrixOrientationTests`, `RecoveryDynamicStructureArrayTests` |
| Variant planning/emission | `test_variant_manifest.py`, `test_variant_plan.py`, `test_exact_variant_plan.py`, `RecoveryExactVariantTests`, `RecoverySelectiveExactVariantTests`, `RecoveryVariantDedupTests`, `RecoveryNativeStageRouteTests` |

The clean reconstructed branch was tested on Windows with .NET 10
(December 18, 2026): **629 xUnit tests passed**, no failures or skips, and
**75 Python unit tests passed**. The build had 13 warnings. The Python
extraction/inventory/planning/compact-plan/gap-audit walkthrough above was
also exercised against the included corpus. This is a branch-level
regression result, not a claim that every intermediate commit builds, every
shader round-trips, or Unity rendering matches. The documentation-only
changes do not alter the code/tests.

For a real shader, keep the exact original blob, extracted metadata,
generated output, compiler diagnostics and matching variant identifiers.
Review bytecode operations, signatures, layouts and rendering at the intended
platform. Report the scope of any checks that were not performed. Recompile
and test against Unity where runtime behavior matters.

Do not rewrite golden references just to silence failed assertions.
`python tools/audit_golden_02D6b.py --golden-only` can collect actual,
expected and diff output for the checked-in fixtures in the ignored
`Recovered/` directory, without modifying the samples. Review differences
against the original source or serialized evidence before updating expected
outputs.

Keep local recovery reports, generated shader bodies, raw game assets and
project-specific experiments out of the public contribution. The optional
local tooling branch is not part of this core workflow.
