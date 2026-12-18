"""Create a JSON variant inventory from original export + flattened D3D11 blob."""
import argparse
import json
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from libs.shader_json import load_shader_json
from libs.variant_manifest import build_manifest, summary


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('shader_json', type=Path)
    p.add_argument('blob', type=Path)
    p.add_argument('--out', required=True, type=Path)
    args = p.parse_args()
    m = build_manifest(load_shader_json(args.shader_json), args.blob.read_bytes())
    m['summary'] = summary(m)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(m, indent=2) + '\n', encoding='utf-8')
    print(json.dumps(m['summary'], indent=2))
    print(f'Saved {args.out}')


if __name__ == '__main__':
    main()
