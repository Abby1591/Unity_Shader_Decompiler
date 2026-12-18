"""Conservative, read-only inventory of Unity D3D11 serialized variants.
No inferred pair is a promise of runtime equivalence. Never modifies HLSL.
"""
import collections
import hashlib
import struct

from .parameter_blob import blob_entry, ParameterFormatError

STAGE_TYPES = {'Vertex': {15, 16}, 'Fragment': {17, 18},
               'Geometry': {19, 20}, 'Hull': {21}, 'Domain': {22}}
STAGE_DXBC = {'Vertex': 1, 'Fragment': 0, 'Geometry': 2, 'Hull': 3, 'Domain': 4}


def u32(data, pos):
    if pos < 0 or pos + 4 > len(data):
        raise ValueError('truncated DWORD')
    return struct.unpack_from('<I', data, pos)[0]


def read_program(blob, index, stage, program_type):
    """Use the same serialized header and non-compute offsets as the C# reader."""
    entry = blob_entry(blob, index)
    version, typ = u32(entry, 0), u32(entry, 4)
    if typ != program_type or typ not in STAGE_TYPES[stage]:
        raise ValueError('GPU program type does not match stage/reference')
    pos = 24 if version >= 201608170 else 20

    def strings():
        nonlocal pos
        count = u32(entry, pos)
        pos += 4
        if count > (len(entry) - pos) // 4:
            raise ValueError('invalid keyword count')
        result = []
        for _ in range(count):
            size = u32(entry, pos)
            pos += 4
            end = pos + ((size + 3) & ~3)
            if end > len(entry):
                raise ValueError('truncated keyword')
            result.append(bytes(entry[pos:pos + size]).decode('utf-8'))
            pos = end
        return result

    keywords = strings()
    local = strings() if 201806140 <= version < 202012090 else []
    size = u32(entry, pos)
    pos += 4
    if pos + size > len(entry):
        raise ValueError('truncated program code')
    code = bytes(entry[pos:pos + size])
    if code[:1] == b'\x02' and code[38:42] == b'DXBC':
        dxbc = code[38:]
    elif code[:5] == b'\x00DXBC':
        dxbc = code[1:]
    else:
        raise ValueError('unsupported DXBC wrapper')
    if len(dxbc) < 32 or u32(dxbc, 20) != 1:
        raise ValueError('invalid DXBC header')
    total, count = u32(dxbc, 24), u32(dxbc, 28)
    if total > len(dxbc) or 32 + 4 * count > total:
        raise ValueError('invalid DXBC size/table')
    dxbc = dxbc[:total]
    chunks = {}
    for i in range(count):
        off = u32(dxbc, 32 + 4 * i)
        length = u32(dxbc, off + 4)
        if off < 32 + 4 * count or off + 8 + length > total:
            raise ValueError('invalid chunk extent')
        tag = dxbc[off:off + 4]
        if tag in chunks:
            raise ValueError('duplicate chunk tag')
        chunks[tag] = dxbc[off + 8:off + 8 + length]
    tokens = chunks.get(b'SHEX', chunks.get(b'SHDR', b''))
    if u32(tokens, 0) >> 16 != STAGE_DXBC[stage]:
        raise ValueError('DXBC stage mismatch')

    def signature(tags):
        for tag in tags:
            if tag not in chunks:
                continue
            data = chunks[tag]
            count = u32(data, 0)
            stride = 28 if tag == b'OSG5' else 24
            if 8 + count * stride > len(data):
                raise ValueError('invalid signature table')
            rows = []
            for i in range(count):
                off = 8 + i * stride + (4 if tag == b'OSG5' else 0)
                name, index, system, typ, register = struct.unpack_from('<5I', data, off)
                if name < 8 + count * stride or name >= len(data):
                    raise ValueError('invalid signature name')
                end = data.find(b'\0', name)
                if end < 0:
                    raise ValueError('unterminated signature name')
                rows.append(dict(semantic=data[name:end].decode('ascii'), index=index,
                                 system=system, type=typ, register=register,
                                 mask=data[off + 20], readWriteMask=data[off + 21]))
            return rows
        return None

    return dict(headerKeywords=keywords, headerLocalKeywords=local,
                dxbcSha256=hashlib.sha256(dxbc).hexdigest(),
                inputSignature=signature([b'ISGN']),
                outputSignature=signature([b'OSGN', b'OSG5']))


def interpolator_check(vs, ps):
    """Check user varyings only; rasterizer/system semantics need separate review."""
    outputs, inputs = vs.get('outputSignature'), ps.get('inputSignature')
    if outputs is None or inputs is None:
        return 'unknown'
    def key(r):
        return (r['semantic'].upper(), r['index'], r['type'], r['register'])
    masks = collections.defaultdict(int)
    for r in outputs:
        if not r['system']:
            masks[key(r)] |= r['mask']
    for r in inputs:
        if not r['system'] and r['mask'] & ~masks[key(r)]:
            return 'mismatch'
    return 'user-varyings-compatible'


def pair_candidates(vertices, fragments):
    """Exact keyword identity first. Projection is evidence only, not a fallback.
    Duplicates are retained rather than resolved by serialized order.
    """
    def usable(rows):
        return [r for r in rows if r.get('keywordAgreement') is True]
    vs, ps = usable(vertices), usable(fragments)
    vk = set().union(*(set(r['keywords']) for r in vs))
    pk = set().union(*(set(r['keywords']) for r in ps))
    common = vk & pk
    exact = collections.defaultdict(list)
    projected = collections.defaultdict(list)
    for r in ps:
        exact[tuple(r['keywords'])].append(r)
        projected[tuple(sorted(set(r['keywords']) & common))].append(r)
    result = []
    for v in vs:
        matches = exact[tuple(v['keywords'])]
        mode = 'exact'
        if not matches:
            matches = projected[tuple(sorted(set(v['keywords']) & common))]
            mode = 'projection' if matches else 'missing'
        candidates = [dict(blobIndex=p['blobIndex'], reference=p['reference'],
                           interpolators=interpolator_check(v, p)) for p in matches]
        result.append(dict(vertex=v['blobIndex'], reference=v['reference'],
                           mode=mode, candidates=candidates,
                           ambiguous=len(matches) > 1))
    return dict(vertexOnlyKeywords=sorted(vk - pk), fragmentOnlyKeywords=sorted(pk - vk),
                rows=result)


def build_manifest(data, blob):
    parsed = data.get('m_ParsedForm', data)
    names = parsed.get('m_KeywordNames', []) or []
    result = dict(schemaVersion=1, shader=data.get('m_Name') or parsed.get('m_Name'),
                  blobSha256=hashlib.sha256(blob).hexdigest(), keywordNames=names,
                  keywordFlagsRaw=parsed.get('m_KeywordFlags'), passes=[])
    for si, ss in enumerate(parsed.get('m_SubShaders', [])):
        for pi, p in enumerate(ss.get('m_Passes', [])):
            stages = {}
            record = dict(subShader=si, passIndex=pi, lod=ss.get('m_LOD'),
                          name=p.get('m_Name'), tags=p.get('m_State', {}).get('m_Tags', {}).get('m_Tags', {}),
                          keywordStateMaskRaw=p.get('m_SerializedKeywordStateMask'), stages=stages)
            for stage, types in STAGE_TYPES.items():
                g = p.get('m_Prog' + stage, {}) or {}
                groups = g.get('m_PlayerSubPrograms') or []
                params = g.get('m_ParameterBlobIndices') or []
                source = 'player'
                if not any(groups):
                    groups = [g.get('m_SubPrograms') or []]
                    params = []
                    source = 'editor'
                rows, rejected = [], []
                for gi, group in enumerate(groups):
                    if not isinstance(group, list):
                        raise ValueError('unsupported program group')
                    pg = params[gi] if gi < len(params) else []
                    for j, sub in enumerate(group):
                        typ, i = sub.get('m_GpuProgramType'), sub.get('m_BlobIndex')
                        if typ not in types:
                            continue
                        ref = [source, gi, j]
                        row = dict(blobIndex=i, reference=ref, gpuProgramType=typ,
                                   keywordIndicesRaw=sub.get('m_KeywordIndices'),
                                   hardwareTierRaw=sub.get('m_ShaderHardwareTier', sub.get('m_HardwareTier')),
                                   requirementsRaw=sub.get('m_ShaderRequirements'),
                                   parameterIndex=pg[j] if len(pg) == len(group) else None)
                        try:
                            if type(i) is not int:
                                raise ValueError('invalid blob index')
                            info = read_program(blob, i, stage, typ)
                            row.update(info)
                            ids = row['keywordIndicesRaw']
                            if not isinstance(ids, list) or any(type(k) is not int or not 0 <= k < len(names) for k in ids):
                                raise ValueError('missing or invalid serialized keyword indices')
                            row['keywords'] = sorted({names[k] for k in ids})
                            row['keywordAgreement'] = row['keywords'] == sorted(set(info['headerKeywords'] + info['headerLocalKeywords']))
                        except (ValueError, ParameterFormatError, struct.error) as exc:
                            row['error'] = str(exc)
                            rejected.append(row)
                            continue
                        rows.append(row)
                if rows or rejected:
                    stages[stage] = dict(programs=rows, rejected=rejected,
                                         keywordStateMaskRaw=g.get('m_SerializedKeywordStateMask'))
            # Never bypass intermediate graphics stages.
            if set(stages) == {'Vertex', 'Fragment'}:
                record['pairCandidates'] = pair_candidates(stages['Vertex']['programs'], stages['Fragment']['programs'])
            result['passes'].append(record)
    return result


def summary(manifest):
    result = []
    for p in manifest['passes']:
        stages = {}
        for name, s in p['stages'].items():
            rows = s['programs']
            stages[name] = dict(references=len(rows), rejected=len(s['rejected']),
                                keywordMismatches=sum(not r['keywordAgreement'] for r in rows),
                                keywordSets=len({tuple(r['keywords']) for r in rows}),
                                uniqueDxbc=len({r['dxbcSha256'] for r in rows}),
                                uniqueDxbcParameterKeys=len({(r['dxbcSha256'], r['parameterIndex']) for r in rows}))
        counts = collections.Counter()
        for r in p.get('pairCandidates', {}).get('rows', []):
            counts[r['mode']] += 1
            if r['ambiguous']:
                counts['ambiguous'] += 1
            if len(r['candidates']) == 1:
                counts[r['candidates'][0]['interpolators']] += 1
        result.append(dict(subShader=p['subShader'], passIndex=p['passIndex'], lod=p['lod'],
                           lightMode=p['tags'].get('LIGHTMODE'), stages=stages, pairing=dict(counts)))
    return result
