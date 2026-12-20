"""Rebuild original variant inventory and audit missing ForwardBase states (03D)."""
import argparse
import json
from pathlib import Path
import sys
sys.path.insert(0,str(Path(__file__).resolve().parents[1]))
from libs.shader_json import load_shader_json
from libs.variant_manifest import build_manifest
from libs.variant_gap_audit import audit


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('shader_json',type=Path)
    p.add_argument('blob',type=Path)
    p.add_argument('--exact-plan',type=Path)
    p.add_argument('--out',required=True,type=Path)
    a=p.parse_args()
    r=audit(build_manifest(load_shader_json(a.shader_json),a.blob.read_bytes()),
            a.blob.with_name('metadata.json').read_bytes(),
            json.loads(a.exact_plan.read_text(encoding='utf-8-sig')) if a.exact_plan else None)
    a.out.parent.mkdir(parents=True,exist_ok=True)
    a.out.write_text(json.dumps(r,indent=2)+'\n',encoding='utf-8')
    print(json.dumps(r['summary'],indent=2))
    print(f'Saved {a.out}; evidence only, no variants selected.')

if __name__=='__main__':main()
