# Unity 2021 D3D11 recovery extensions

This branch extends extraction and DXBC decompilation for serialized shaders
observed in Unity 2021.3. It retains the existing Unity 6 corpus and upstream
workflow. Generated shaders and game-specific recovery artifacts are not part of
the core contribution.

## Changes

- Flatten multi-segment D3D11 blobs and validate boundaries before allocation.
- Recover parameter records, resource bindings and typed constant-buffer members.
- Preserve integer words, operand modifiers, conditional masks, SSA merge copies,
  atomics, structured loads, explicit texture LOD and numeric domains.
- Preserve the exact lane count of dot products and simultaneous sincos operands.
- Inventory serialized keyword states and optionally emit validated exact-stage
  pairs with independent resource scopes and conservative cbuffer layout proofs.

## Experimental exact variants

The existing default decompilation path is retained. The experimental exact
variant plan path requires a compatible plan bound to the exact blob and metadata
hashes, generated from observed keyword states. Example:

```powershell
python tools/plan_variants.py --help
python tools/prepare_exact_variants.py --help
dotnet run -c Release --project src/UnityShaderDecompiler.Cli -- "Output/MyShader/blob.bin" --compact-log --exact-variant-plan plan.json
```

Use `--exact-variant-probe N` to select one observed case, or
`--exact-variant-full-scan` to compare with the all-program decode path.
No claim of complete variant reconstruction, cross-platform or GPU equivalence
follows from successful emission alone.

## Verification

```powershell
python -m pip install lz4
python -m unittest discover -s tests -p "test_*.py"
dotnet test UnityShaderDecompiler.sln --filter "Category!=D3D" -c Release
dotnet run --project src/UnityShaderDecompiler.Cli -c Release -- --run-spec-tests
```

The Python unit tests in the core branch are self-contained. Run the normal
upstream Windows D3D verification and golden tests separately. The new history
was reconstructed from archived patches and the final source snapshot; the
intermediate commits and .NET/Unity round-trips still need validation on an
appropriately equipped machine.
