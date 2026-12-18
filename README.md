# Unity Shader Decompiler

[![CI](https://github.com/Abby1591/Unity_Shader_Decompiler/actions/workflows/ci-build-info.yml/badge.svg?branch=master)](https://github.com/Abby1591/Unity_Shader_Decompiler/actions/workflows/ci-build-info.yml)
[![Nightly](https://github.com/Abby1591/Unity_Shader_Decompiler/actions/workflows/nightly.yml/badge.svg?branch=master)](https://github.com/Abby1591/Unity_Shader_Decompiler/actions/workflows/nightly.yml)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Python](https://img.shields.io/badge/Python-3.10%2B-3776AB?logo=python&logoColor=white)](https://www.python.org/)
[![Unity](https://img.shields.io/badge/Unity-6000.3%20D3D11-black?logo=unity&logoColor=white)](https://unity.com/)

**Turn compiled Unity shaders back into readable ShaderLab and HLSL.**

Unity ships shaders as LZ4-compressed blobs of stripped D3D11 DXBC bytecode.
This project accepts `Shader` JSON exports from [AssetStudio](https://github.com/Perfare/AssetStudio)
or AssetRipper, recovers the serialized ShaderLab metadata, and
decompiles supported D3D11 GPU programs through a typed SSA IR into per-pass HLSL.

The checked-in golden corpus uses Unity 6 (6000.3 D3D11). Additional recovery
paths target serialized formats observed in Unity 2021.3, including segmented
blobs, program-local reflection metadata and experimental exact variant plans.
See [Unity 2021 recovery extensions](docs/unity-2021-recovery.md) for the
implementation, workflow, and validation boundaries.

> Not affiliated with, sponsored by, or endorsed by Unity Technologies.

## Features

- **Complete ShaderLab output** — shader name, properties and defaults,
  fallback, custom editor, tags, LOD, render state, subshaders, and passes.
- **Segmented D3D11 extraction** — select the D3D11 platform, validate LZ4
  segment bounds and relocate subprogram table entries into a flat blob.
- **Program-local metadata recovery** — recover available parameter records,
  texture/sampler and read-only buffer bindings, and supported typed cbuffer
  layouts without guessing slots from property order.
- **Readable HLSL** — cbuffers with `packoffset`, textures and samplers, input
  and output structs, vertex/fragment entry points, expressions, control flow,
  and intrinsics.
- **A real compiler pipeline** — typed IR, CFG, dominance, SSA, ~20
  optimization passes run to a fixed point, and matrix/vector/texture/loop
  pattern recognition.
- **Unity-aware reconstruction** — restores macros such as
  `UnityObjectToClipPos`, reconstructs matrix multiplies, and rewrites lit
  passes back to `#pragma surface` form when they match.
- **Word-accurate recovery** — preserve signed/unsigned opcode domains,
  immediate constants, masks, operand modifiers, explicit texture LOD, SSA
  merge placement, supported UAV/atomic and structured-buffer operations.
- **Experimental exact variant dispatch** — inventory observed states, validate
  stage chains and emit guarded cases with independent resource scopes;
  unresolved states are not silently substituted.
- **Verification tools** — recompile emitted passes with `d3dcompiler` and
  compare signatures and metadata with the shipped subprograms. A matching
  signature is not proof of GPU or source-level equivalence.
- **Debuggable** — dump the IR after every phase and write per-subprogram
  `.bin`, `.dxbc`, and disassembly artifacts.

## Example

`Toon/Basic`, decompiled from a stripped DXBC blob:

```hlsl
#pragma vertex vert
program2Output vert(program2Input i)
{
    program2Output o = (program2Output)0;
    #define UnityObjectToClipPos(v) mul(unity_MatrixVP, v)
    #define UnityObjectToWorldPos(v) mul(unity_ObjectToWorld, float4(v, 1.0))
    float4 worldPos_xyzw_4 = UnityObjectToWorldPos(i.position0.xyz);
    o.sv_Position0.xyzw = UnityObjectToClipPos(worldPos_xyzw_4);
    o.texcoord0.xy = (mad(i.texcoord0.xyxx, _MainTex_ST.xyxx, _MainTex_ST.zwzz)).xy;
    ...
}

#pragma fragment frag
program6Output frag(program6Input i)
{
    program6Output o = (program6Output)0;
    float4 r0_xyzw_1 = _ToonShade.Sample(sampler_ToonShade, i.texcoord1.xyz);
    float4 r1_xyzw_1 = _MainTex.Sample(sampler_MainTex, (i.texcoord0.xyxx).xy);
    float4 r1_xyzw_2 = (r1_xyzw_1 * _Color);
    o.sv_Target0.xyz = ((((r0_xyzw_1.xyzx + r0_xyzw_1.xyzx)).xyzx * r1_xyzw_2.xyzx)).xyz;
    o.sv_Target0.w = r1_xyzw_2.w;
    return o;
}
```

Forty-eight complete examples are checked in under
[`samples/`](samples). The matching AssetRipper JSON and dummy exports live in
`shaders_json/` and `shaders_dummy/` (Unity 6000.3.13f1, D3D11).

## Builds

- **CI** runs on every push and pull request. It builds on Windows, Linux, and
  macOS, runs the fast regression tier and the offline spec tests, but does not
  publish binaries.
- **Nightly** runs at 03:00 UTC and publishes
  `UnityShaderDecompiler-nightly-<date>-<os>` artifacts only when `master`
  received a commit in the previous 24 hours. It can also be triggered manually
  with the **force** option.

## Requirements

- **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)** — build
  and run the decompiler.
- **Python 3.10+** with [`lz4`](https://pypi.org/project/lz4/) — Stage 0,
  optional variant analysis and Python tests.
- **Windows** with `d3dcompiler_47.dll` — verification modes only.

The core pipeline is platform-neutral. Only `--disasm`,
`--recompile-verify`, `--recompile-verify-all`, `--verify-signatures`,
`--strip-survivors`, and `--faithfulness-test` call into the native D3D
compiler.

The core uses
[`Vortice.D3DCompiler`](https://github.com/amerkoleci/Vortice.Windows) 3.8.3;
the CLI uses `System.CommandLine` 3.0.0. Test dependencies are restored by .NET.
The Unity shader-blob reader is vendored AssetStudio code in
`src/UnityShaderDecompiler.Core/Unity/Blob/`.

## Getting started

```bash
git clone https://github.com/Abby1591/Unity_Shader_Decompiler.git
cd Unity_Shader_Decompiler

pip install lz4
python Extract.py "shaders_json/Corpus_01 Properties.json"
```

Extraction accepts legacy and current parameter-offset fields without rewriting
the source JSON. Missing or invalid offsets and conflicting schema aliases fail explicitly.

`Extract.py` writes `Output/Corpus_01 Properties/`:

| File | Contents |
| --- | --- |
| `blob.bin` | D3D11 bytes, base64-decoded and LZ4-decompressed; multiple segments flattened and table offsets relocated |
| `metadata.json` | flattened `m_ParsedForm`, program indices, supported parameter records, resource bindings and cbuffer layouts |
| `dummy.shader` | optional plain-text reference from `shaders_dummy/`, when a match exists |

Then build and run the decompiler:

```bash
dotnet build UnityShaderDecompiler.sln
dotnet run --project "src/UnityShaderDecompiler.Cli/UnityShaderDecompiler.Cli.csproj" -- "Output/Corpus_01 Properties"
```

The result is written to `src/UnityShaderDecompiler.Cli/Output/Corpus_01 Properties.shader`.

## Usage

`Shader Decompiler` accepts a Stage 0 output folder or a `blob.bin` with a
sibling `metadata.json`:

```bash
# Stage 0 output folder
dotnet run --project "src/UnityShaderDecompiler.Cli/UnityShaderDecompiler.Cli.csproj" -- "Output/Corpus_01 Properties"

# Bare blob.bin with metadata.json next to it
dotnet run --project "src/UnityShaderDecompiler.Cli/UnityShaderDecompiler.Cli.csproj" -- path/to/blob.bin

# Write output somewhere other than the project-local Output/
dotnet run --project "src/UnityShaderDecompiler.Cli/UnityShaderDecompiler.Cli.csproj" -- "Output/Corpus_01 Properties" --out-root ./decompiled

# Show help and all available options
dotnet run --project "src/UnityShaderDecompiler.Cli/UnityShaderDecompiler.Cli.csproj" -- --help
```

With no arguments, the decompiler looks for `Output/Corpus_01 Properties` in the working
directory and then one level up.

### Common options

| Option | Purpose |
| --- | --- |
| `--help` / `-h` / `-?` | Show help and all available options |
| `--out-root <dir>` | Write the `.shader` and subprogram artifacts to `<dir>` |
| `--compact-log` | Suppress large routine IR/instruction dumps while retaining progress and diagnostics |
| `--dump-stages` | Print the IR after every pipeline phase |
| `--save-subprograms` | Write per-subprogram `.bin`, `.dxbc`, and disassembly files |
| `--no-surface-shaders` | Emit raw HLSLPROGRAM passes instead of surface-shader form |
| `--keep-passes` | Keep original passes as comments when a surface shader is recognized |
| `--keep-register-bindings` | Keep explicit `register(tN)` / `register(bN)` bindings |

<details>
<summary><b>Full CLI reference</b></summary>

<br>

#### Stage 0 — `Extract.py`

| Argument | Default | Effect |
| --- | --- | --- |
| `json_path` (positional) | — | AssetStudio or AssetRipper Shader JSON export to process |
| `--dummy-dir` | `shaders_dummy` | Directory to search for the matching `.shader` reference |
| `--out-dir` | `Output` | Root output directory |
| `--flat` | off | Write the three files directly into `--out-dir` instead of a per-shader subfolder |

Folder names are sanitized for Windows (`/` and `\` become `_`, trailing dots
and spaces are stripped).

#### Stage 1 — `Shader Decompiler`

| Argument | Effect |
| --- | --- |
| `<folder>` / `<blob.bin>` (positional) | Stage 0 output folder, or a `blob.bin` with a sibling `metadata.json` |
| `--out-root <dir>` | Write `.shader` output and subprogram artifacts to `<dir>` instead of the project-local `Output/` |
| `--compact-log` | Omit routine full IR and instruction dumps; explicitly requested stage dumps remain available |
| `--exact-variant-plan <file>` | Experimental, hash-bound observed-state plan (C# reader supports schemas 1–5); see the recovery guide |
| `--exact-variant-probe <N>` | Requires a plan; emit the case at zero-based ordinal N in each nonempty pass, without guarded dispatch |
| `--exact-variant-full-scan` | Requires a plan; run the all-program IR/AST scan for diagnostic comparison |
| `--dump-stages` | Print a full IR snapshot after every pipeline phase and every optimization pass |
| `--dump-keywords` | Print each subprogram's global and local keyword sets |
| `--fail-on-error` | Stop as soon as a subprogram encounters a decompilation error |
| `--save-subprograms` | Also write per-subprogram `program{i}.bin`, `program{i}.dxbc`, and `program{i}.hlsl` (disassembly) |
| `--no-fuse-temps` | Disable temp fusion; keep every SSA copy as a separate statement |
| `--no-surface-shaders` | Disable surface-shader recognition; emit raw reconstructed HLSLPROGRAM passes |
| `--keep-passes` | When a pass is recognized as a surface shader, keep the original compiled passes as comments |
| `--keep-register-bindings` | Keep explicit `register(tN)` / `register(bN)` bindings (stripped by default) |
| `--faithfulness-test <folder>` | Decompile one folder, then verify recompiled signatures and metadata fidelity; exit code 0 on pass, 1 on failure |
| `--run-spec-tests` | Run the offline parser spec vectors and exit |
| `--verify-signatures [dir]` | Cross-check the ISGN parser against `d3dcompiler`'s `GetInputSignatureBlob` for every shipped subprogram in `dir` (default: the project-local `Output/`) |
| `--strip-survivors` | Compile synthetic shaders, run `D3DStripShader(flags=7)`, and record which DXBC chunks survive; also scans shipped bytecode |
| `--recompile-verify [file]` | Recompile the HLSLPROGRAM blocks of one `.shader` and match their signatures against shipped bytecode |
| `--recompile-verify-all [dir]` | Aggregate recompile verification over every decompiled `.shader` in `dir` |
| `--disasm [dir]` | Dump DXBC disassembly for every non-compute subprogram into sibling `<name>.disasm.txt` files |

</details>

### Experimental exact variants

The default path remains the recommended starting point. For an explicit
variant inventory and a single exact-case probe using the included corpus:

```bash
python Extract.py "shaders_json/Corpus_01 Properties.json"
python tools/prepare_exact_variants.py "shaders_json/Corpus_01 Properties.json" "Output/Corpus_01 Properties/blob.bin" --out "Output/Corpus_01 Properties/exact.json"
dotnet run -c Release --project "src/UnityShaderDecompiler.Cli/UnityShaderDecompiler.Cli.csproj" -- "Output/Corpus_01 Properties" --compact-log --exact-variant-plan "Output/Corpus_01 Properties/exact.json" --exact-variant-probe 0 --out-root "Output/ExactProbe"
```

Omit the probe option to emit guarded cases. A plan with no usable cases for
a nonempty pass is rejected; unmatched states in guarded output trigger a
preprocessor error. The plan does not recover the original Unity keyword
pragmas or enumerate all states that were never compiled. Do not edit the
blob or metadata after preparing the plan. See the [full variant workflow and
schema limits](docs/unity-2021-recovery.md#experimental-exact-variant-plans).

## How it works

```
AssetStudio / AssetRipper JSON export
  └─ Stage 0: base64 + LZ4 → blob.bin + metadata.json
       └─ Stage 1: DXBC → typed IR → SSA → optimize → HLSL AST → .shader
```

1. **Extract** the D3D11 segments, flatten their entry table, and flatten
   `m_ParsedForm` into `metadata.json`. Decode referenced parameter records
   and associate them with their pass, stage and program index.
2. **Parse** the DXBC container, its typed chunks, and the SM4/SM5 instruction
   stream.
3. **Rebuild** a typed SSA IR, optimize it to a fixed point, recognize shader
   patterns, and bind symbolic names from the shader metadata.
4. **Emit** the `.shader`: pair variants into passes, pretty-print the AST, and
   recognize Unity surface-shader boilerplate.

<details>
<summary><b>Pipeline details</b></summary>

<br>

Each subprogram goes through `IRPipeline` (`DXBC/IR/IRPipeline.cs`):

1. **Blob classification** — distinguish non-compute (`0x02` header), compute
   (u64 sentinel), raw-variant, and wire-frame payloads, then slice out the
   DXBC container.
2. **Container parse** — validate the `DXBC` magic and lengths; parse `ISGN`,
   `OSGN`, `OSG5`, `PSGN`, `PCON`, `SFI0`, `RDEF`, `STAT`, and the
   `SHDR`/`SHEX` shader chunk. Unknown chunks are preserved raw.
3. **Instruction decode** — decode every SM4/SM5 instruction and operand.
4. **IR build** — build flat, typed IR statements.
5. **CFG** — build basic blocks and edges.
6. **SSA** — dominators (CHK algorithm), dominance frontiers, phi insertion,
   and renaming.
7. **Optimization** — nine statement-level passes (constant folding, constant
   propagation, copy propagation, dead-code elimination, algebraic
   simplification, value numbering, strength reduction, loop-invariant code
   motion, sparse conditional constant propagation) plus a CFG inner loop
   (branch simplification, CFG cleanup, phi simplification), up to 50
   iterations.
8. **Pattern recognition** — fold shader idioms back into high-level IR with
   the matrix, vector, texture, loop, and shader-pattern recognizers.
9. **Leave SSA** — eliminate phis and coalesce copies.
10. **Metadata binding** — attach RDEF/ISGN/OSGN symbolic names to the IR.
11. **AST build** — one function node per subprogram; the
    Shader/SubShader/Pass shell comes from `metadata.json`.
12. **Pass and variant recovery** — the default `BuildVariantPasses` path
    groups programs and pairs vertex/fragment variants by interpolator
    hand-off signature. Experimental exact plans use serialized pass/stage
    references and validated keyword sets instead. Equivalent rendered bodies
    can share guards without changing default first-match ordering.
13. **Pretty print** — emit properties, tags, LOD, render state,
    `HLSLPROGRAM` blocks, structs, resources, and function bodies.
14. **Surface-shader recognition** — rewrite a pass to `#pragma surface` form
    when it carries the compiled signature of a surface shader.

`--dump-stages` labels snapshots with these phase names:

```
01-cfg (pre-SSA)
02-phi-insertion (pre-rename)
03-ssa-renamed (pre-optimize)
04-optimize-<pass>  (every pass, per iteration)
05-pattern-recognized
06-left-ssa
06b-copy-coalesced
07-metadata-bound
```

</details>

## Testing

The primary regression suite is a normal `dotnet test` project:

```bash
dotnet test UnityShaderDecompiler.sln
```

It runs in a few seconds and covers:

- offline blob-classifier and DXBC-container vectors,
- in-process decompilation of checked-in fixture blobs,
- metadata fidelity (name, properties, fallback, cbuffer slots),
- SSA validity, variant pairing, and deterministic output,
- Windows-only `d3dcompiler` round-trips under `Category=D3D`.

Every push and pull request runs the fast tier (everything except the native
D3D checks):

```bash
dotnet test UnityShaderDecompiler.sln --filter "Category!=D3D"
```

The self-contained Python unit tests cover Stage 0 schemas, segmented blobs,
parameter records, typed binding metadata, variant inventory, planning,
exact handoff and gap audits:

```bash
python -m pip install lz4
python -m unittest discover -s tests -p "test_*.py"
```

CI runs this Python discovery command in a separate job. These unit tests
do not launch Unity or require game files.

The end-to-end Python runners exercise Stage 0 plus the CLI:

```bash
# Every shader in the checked-in Unity 6 corpus (Stage 0 + CLI)
python tests/e2e/test_corpus_shaders.py

# Independent metadata/render-state comparison against the corpus source
python tests/e2e/test_source_fidelity.py

# Every extracted shader folder in Output/ (Windows + d3dcompiler)
python tests/e2e/test_faithfulness.py

# Narrow the faithfulness suite to one or more shaders
python tests/e2e/test_faithfulness.py --filter Corpus_05
```

The end-to-end runners default to the Debug CLI build
(`src/UnityShaderDecompiler.Cli/bin/Debug/net10.0/Shader Decompiler.exe`); pass
`--parser` to point somewhere else.

Additional verification modes live on the CLI. Run them from the repository
root, prefixing each with
`dotnet run --project "src/UnityShaderDecompiler.Cli/UnityShaderDecompiler.Cli.csproj" --`.

| Command | What it does |
| --- | --- |
| `--run-spec-tests` | Offline parser vectors (also run in CI as a smoke test) |
| `--verify-signatures` | Cross-check ISGN parsing against `d3dcompiler` |
| `--recompile-verify-all` | Recompile every emitted pass and match shipped signatures |
| `--strip-survivors` | Check which chunks survive `D3DStripShader(flags=7)` |
| `--faithfulness-test <folder>` | Decompile, recompile, and check metadata fidelity for one shader |

## Limitations

- The checked-in golden corpus is Unity 6 (6000.3), with additional recovery
  for Unity 2021.3 D3D11 export layouts. Support depends on actual serialized
  data and available metadata, not on the Unity version label alone.
- The flattened entry table uses the Unity 2019.3+ 12-byte entry format;
  earlier segmented layouts and unknown parameter record versions are not
  inferred.
- Vertex/fragment are the primary reconstruction targets. The default path
  also handles other supported stages, while experimental schema-5 plans
  support selected geometry or hull/domain chains. This is not a guarantee of
  general multistage or compute reconstruction.
- Exact plans deliberately omit unsupported or ambiguous states. Stage-domain
  projections, special cbuffer layouts and advanced stage chains require
  additional evidence. No general Vulkan, GLES, DXIL, Metal or Android shader
  conversion is provided.
- Original source names, comments, macros and eliminated computations may be
  unrecoverable. HLSL that recompiles with matching signatures is not proof
  of identical arithmetic, resources, rendering or runtime behavior.
- Surface-shader rewrites are gated on recompiled signature matches. Passes
  that do not match are emitted as HLSLPROGRAM.
- Passes declared in metadata with no compiled DX11 variants in the blob are
  emitted as empty shells; the decompiler does not fabricate program bodies.

## Documentation

- [`docs/shader_compiler_analysis.md`](docs/shader_compiler_analysis.md) —
  Ghidra walkthrough of `UnityShaderCompiler.exe`: IPC dispatch, source
  preparation, backend selection, FXC/DXC compile, reflection, stripping, and
  what that leaves in the bytecode this decompiler reads.
- [`docs/decomp/`](docs/decomp/) — the same pipeline as raw decompiler output,
  one file per stage, every function named and addressed.
- [`docs/shader_parser_spec.md`](docs/shader_parser_spec.md) —
  implementation-grade compiler/IPC parser spec with every fact labeled PROVEN,
  STRONGLY INFERRED, POSSIBLE, or UNKNOWN.
- [`docs/unity-2021-recovery.md`](docs/unity-2021-recovery.md) — player/export
  extraction, program-local metadata, DXBC/IR corrections, exact-plan workflow,
  supported layouts and validation checklist.
- [`docs/future_features.md`](docs/future_features.md) — deferred design work.

## Project layout

<details>
<summary><b>Repository map</b></summary>

<br>

```
.
├── UnityShaderDecompiler.sln        Solution (core + CLI + tests)
├── Extract.py                       Stage 0 orchestrator (Python)
├── libs/                            blob/metadata/dummy helpers
│   ├── blob.py                      m_CompressedBlob → raw bytes
│   ├── metadata.py                  m_ParsedForm → metadata.json
│   ├── dummy.py                     matching .shader reference lookup
│   ├── lz4util.py                   LZ4 decompression wrapper
│   ├── parameter_blob.py            program-local parameter record decoding
│   ├── variant_manifest.py          observed variant inventory
│   ├── variant_plan.py              stage-aware dry-run planning
│   ├── exact_variant_plan.py        compact schema-1 handoff
│   ├── variant_gap_audit.py         unresolved-state evidence
│   └── Reader.py                    little-endian BinaryReader
│
├── src/
│   ├── UnityShaderDecompiler.Core/  parsing, IR, optimization, HLSL emission
│   │   ├── Decompiler.cs            Reusable, in-process pipeline API
│   │   ├── Decompiler.ExactVariants.cs  exact case validation/attachment
│   │   ├── ExactVariantPlan.cs      plan loader and schema constraints
│   │   ├── Core/
│   │   │   ├── Analysis/            SSA, dominators, phi insertion, def-use
│   │   │   ├── Hlsl/                AST, pretty printer, surface recognition
│   │   │   └── Optimizations/       rewrite passes and pattern recognizers
│   │   ├── DXBC/
│   │   │   ├── Chunks/              ISGN/OSGN/PSGN/RDEF/SFI0/STAT
│   │   │   ├── Compilation/         native d3dcompiler wrapper
│   │   │   ├── Container/           DxbcFile and chunk parsing
│   │   │   ├── Disassembly/         Vortice-backed disassembler
│   │   │   ├── Extraction/          blob classifier
│   │   │   ├── Instructions/        opcodes, operands, ShdrParser
│   │   │   ├── IR/                  IR model, builders, IRPipeline
│   │   │   └── Metadata/            ShaderProject and metadata loading
│   │   └── Unity/Blob/              vendored AssetStudio blob reader
│   │
│   └── UnityShaderDecompiler.Cli/   entry point and verification harnesses
│       ├── Program.cs               CLI dispatch
│       └── Verification/            spec vectors, faithfulness, recompile checks
│
├── tools/                           variant inventory, planning and audit CLIs
├── tests/
│   ├── test_*.py                    self-contained Python unit tests
│   ├── UnityShaderDecompiler.Tests/ xUnit regression suite (`dotnet test`)
│   ├── e2e/                         Python end-to-end runners (Stage 0 + CLI)
│   └── Fixtures/                    checked-in blob.bin + metadata.json fixtures
│
├── docs/                            reverse-engineering notes and parser spec
├── samples/                         48 checked-in example decompilations
├── shaders_json/                    48 shader JSON exports
├── shaders_dummy/                   reference shaders and Source/
└── Output/                          generated Stage 0 output (not checked in)
```

</details>

## Contributing

Issues and pull requests are welcome.

- Add more real shader sources under `shaders_dummy/Source/` to grow the golden
  corpus.
- Fix decoder and optimizer correctness bugs.
- Improve the AST path for hull, geometry, domain, and compute stages.

If you change the pretty printer or surface-shader recognition, keep
`dotnet test` and `--recompile-verify-all` green. Run the Python unit tests
when changing extraction or planning. Add targeted regression coverage and
review golden differences against source/metadata/bytecode evidence rather
than updating samples merely to make assertions pass. Do not include raw
game assets, recovered third-party shader code, or generated output in a PR.

## Credits

- [AssetStudio](https://github.com/Perfare/AssetStudio) — the shader-blob reader
  in `src/UnityShaderDecompiler.Core/Unity/Blob/` is vendored from it.
- [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) — D3D compiler
  P/Invoke used for disassembly and recompilation.
- The reverse-engineering notes in `docs/` document the UnityShaderCompiler work
  this project is built on.

## License

Apache License 2.0 — see [LICENSE](LICENSE).
