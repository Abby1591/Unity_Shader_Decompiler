"""Run the full test suite and collect exact golden output; never rewrite samples."""
import argparse
import difflib
import os
from pathlib import Path
import re
import subprocess
import tempfile
import zipfile

FIXTURES = (
    'Corpus_01 Properties', 'Corpus_04 Vertex Fragment',
    'Corpus_05 Surface Standard', 'Corpus_14 Shadow Depth Meta Motion',
    'Corpus_18 Geometry Shader', 'Corpus_19 Hull Domain',
    'Corpus_20 Instancing', 'Corpus_26 Multiple Render Targets',
)
ENTRY = re.compile(r'^\s*#pragma\s+(?:vertex|fragment|geometry|hull|domain|kernel)\s+\w+\s*$')


def normalize(text):
    return text.replace('\r\n', '\n').rstrip()


def pragma_relocation_key(text):
    """Strictly compare only unconditional entry pragma relocation in each pass.

    Return None if any entry is conditional or repeated. This is diagnostic only:
    the original exact golden assertion remains unchanged.
    """
    lines, entries = [], []
    in_program = False
    depth = 0
    for line in normalize(text).split('\n'):
        s = line.strip()
        if s == 'HLSLPROGRAM':
            if in_program:
                return None
            in_program, depth, entries = True, 0, []
        elif s == 'ENDHLSL':
            if not in_program or depth:
                return None
            lines.append(tuple(sorted(entries)))
            in_program = False
        elif in_program:
            if re.match(r'^#\s*(if|ifdef|ifndef)\b', s):
                depth += 1
            elif re.match(r'^#\s*endif\b', s):
                depth -= 1
                if depth < 0:
                    return None
            if ENTRY.fullmatch(line):
                if depth or s in entries:
                    return None
                entries.append(s)
                continue
        lines.append(line)
    return None if in_program else lines


def classify(old, new):
    if normalize(old) == normalize(new):
        return 'MATCH'
    old_key, new_key = pragma_relocation_key(old), pragma_relocation_key(new)
    if old_key is not None and old_key == new_key:
        return 'PRAGMA RELOCATION ONLY'
    return 'REVIEW REQUIRED'


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--root', type=Path, default=Path(__file__).resolve().parents[1])
    p.add_argument('--golden-only', action='store_true', help='Only run GoldenMetadataTests')
    args = p.parse_args()
    root = args.root.resolve()
    project = root / 'tests/UnityShaderDecompiler.Tests/UnityShaderDecompiler.Tests.csproj'
    if not project.is_file():
        p.error('Run against the decompiler repository root.')
    recovered = root / 'Recovered'
    recovered.mkdir(exist_ok=True)
    report = Path(tempfile.mkdtemp(prefix='Golden02D6b_', dir=recovered))
    for sub in ('actual', 'expected', 'diffs'):
        (report/sub).mkdir()
    env = dict(os.environ, USD_GOLDEN_AUDIT_DIR=str(report/'actual'))
    cmd = ['dotnet', 'test', str(project), '-c', 'Release']
    if args.golden_only:
        cmd += ['--filter', 'FullyQualifiedName~GoldenMetadataTests']
    print('Running:', ' '.join(cmd), flush=True)
    try:
        with (report/'dotnet-test.log').open('wb') as log:
            result = subprocess.run(cmd, cwd=root, env=env, stdout=log, stderr=subprocess.STDOUT)
        status = result.returncode
    except OSError as e:
        (report/'dotnet-test.log').write_text(str(e), encoding='utf-8')
        status = 127
    summary = [f'dotnet exit code: {status}', 'No golden samples were modified.']
    for fixture in FIXTURES:
        expected = root/'samples'/(fixture+'.shader')
        actual = report/'actual'/(fixture+'.shader')
        if not expected.exists() or not actual.exists():
            summary.append(f'{fixture}: MISSING expected or actual; inspect test log')
            continue
        (report/'expected'/expected.name).write_bytes(expected.read_bytes())
        old, new = expected.read_text(encoding='utf-8-sig'), actual.read_text(encoding='utf-8-sig')
        summary.append(f'{fixture}: {classify(old, new)}')
        diff = '\n'.join(difflib.unified_diff(normalize(old).split('\n'), normalize(new).split('\n'),
                  fromfile='samples/'+expected.name, tofile='actual/'+actual.name, lineterm=''))
        (report/'diffs'/(fixture+'.diff')).write_text(diff+'\n' if diff else '', encoding='utf-8')
    (report/'summary.txt').write_text('\n'.join(summary)+'\n', encoding='utf-8')
    archive = report.with_suffix('.zip')
    with zipfile.ZipFile(archive, 'w', compression=zipfile.ZIP_DEFLATED) as z:
        for f in sorted(report.rglob('*')):
            if f.is_file():
                z.write(f, f.relative_to(report))
    print('\n'.join(summary))
    print('Audit archive:', archive)
    return status


if __name__ == '__main__':
    raise SystemExit(main())
