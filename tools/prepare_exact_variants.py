"""Rebuild the 03B plan from source and write the compact 03C exact handoff."""
import argparse
import json
from pathlib import Path
import sys
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from libs.shader_json import load_shader_json
from libs.variant_manifest import build_manifest
from libs.variant_plan import build_plan
from libs.exact_variant_plan import compact_plan


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('shader_json', type=Path)
    p.add_argument('blob', type=Path)
    p.add_argument('--out', required=True, type=Path)
    a = p.parse_args()
    raw = a.blob.with_name('metadata.json').read_bytes()
    plan = build_plan(build_manifest(load_shader_json(a.shader_json), a.blob.read_bytes()), json.loads(raw.decode('utf-8-sig')))
    result = compact_plan(plan, raw)
    a.out.parent.mkdir(parents=True, exist_ok=True)
    a.out.write_text(json.dumps(result, indent=2)+'\n', encoding='utf-8')
    for p in result['passes']:
        print(f"Pass {p['subShader']}/{p['passIndex']}: {len(p['cases'])}/{p['observedCount']} exact states")
        if p['cases']:
            print('  probe 0:', p['cases'][0])
    print(f'Saved {a.out}')


if __name__ == '__main__':
    main()
