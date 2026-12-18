"""Build a stage-aware dispatch plan from original JSON, blob and recovered metadata."""
import argparse
import json
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from libs.shader_json import load_shader_json
from libs.variant_manifest import build_manifest
from libs.variant_plan import build_plan, summary


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('shader_json', type=Path)
    p.add_argument('blob', type=Path)
    p.add_argument('--metadata', type=Path, help='defaults to metadata.json next to blob')
    p.add_argument('--out', required=True, type=Path)
    args = p.parse_args()
    metadata_path = args.metadata or args.blob.with_name('metadata.json')
    metadata = json.loads(metadata_path.read_text(encoding='utf-8-sig'))
    manifest = build_manifest(load_shader_json(args.shader_json), args.blob.read_bytes())
    plan = build_plan(manifest, metadata)
    plan['summary'] = summary(plan)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(plan, indent=2) + '\n', encoding='utf-8')
    print(json.dumps(plan['summary'], indent=2))
    print(f'Saved {args.out} (planning only; no HLSL emitted)')


if __name__ == '__main__':
    main()
