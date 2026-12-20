"""Read-only stage-aware dispatch plan. No inferred pairing is emitted as HLSL."""
import collections
import hashlib
import json
import re

from .variant_manifest import interpolator_check, pair_candidates


def digest(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True, separators=(',', ':'),
                                     ensure_ascii=True).encode('ascii')).hexdigest()


def key(row):
    return tuple(sorted(set(row['keywords'])))


def guard(active, universe):
    """Complete Boolean condition over the supplied *observed* vocabulary."""
    enabled, domain = set(active), set(universe)
    if not enabled <= domain:
        raise ValueError('active keyword outside guard domain')
    if any(not isinstance(k, str) or not re.fullmatch(r'[A-Za-z_][A-Za-z0-9_]*', k)
           for k in domain):
        raise ValueError('keyword is not a preprocessor identifier')
    return ' && '.join(('' if k in enabled else '!') + f'defined({k})'
                       for k in sorted(domain)) or '1'


def ref(row):
    return dict(blobIndex=row['blobIndex'], reference=row['reference'])


def binding_identity(row, stage, mp, metadata):
    """Conservative candidate identity, not proof of recovered HLSL equivalence.

    Keep parameter indices distinct even if records appear identical. Missing
    metadata never permits grouping different references.
    """
    idx = row.get('parameterIndex')
    binding = mp.get('programBindings', {}).get(stage, {}).get(str(row['blobIndex']))
    record = metadata.get('parameterRecords', {}).get(str(idx))
    if (type(idx) is not int or not isinstance(binding, dict)
            or binding.get('parameterIndex') != idx or not isinstance(record, dict)
            or str(idx) in metadata.get('parameterRecordFailures', {})
            or not isinstance(binding.get('textures'), list)
            or not isinstance(binding.get('buffers'), list)):
        return None
    # Pass/stage scope is enforced by the caller. Include raw binding records;
    # all pass-common declarations and name maps are held fixed in that scope.
    return digest(dict(dxbc=row['dxbcSha256'], parameterIndex=idx, record=record,
                       binding=binding, gpuProgramType=row['gpuProgramType'],
                       hardwareTier=row.get('hardwareTierRaw'),
                       requirements=row.get('requirementsRaw')))


def plan_stage(stage, source, mp, metadata):
    rows = source['programs']
    usable = [r for r in rows if r.get('keywordAgreement') is True]
    universe = sorted({k for r in usable for k in key(r)})
    by_key, by_group = collections.defaultdict(list), collections.defaultdict(list)
    for r in usable:
        identity = binding_identity(r, stage, mp, metadata)
        # Unbound references remain distinct. Do not select among duplicates.
        group_key = ('binding-candidate', identity) if identity else ('unbound', tuple(r['reference']))
        by_group[group_key].append(r)
        by_key[key(r)].append(r)
    groups, locations = [], {}
    for i, (g, members) in enumerate(by_group.items()):
        group_id = f'{stage}:{i}'
        groups.append(dict(id=group_id, status=g[0],
                           bindingIdentity=g[1] if g[0] == 'binding-candidate' else None,
                           members=[ref(r) for r in members]))
        for r in members:
            locations[tuple(r['reference'])] = group_id
    cases = [dict(keywords=list(ks), guard=guard(ks, universe),
                  candidates=[dict(**ref(r), bodyGroup=locations[tuple(r['reference'])]) for r in rs],
                  status='unique' if len(rs) == 1 else 'ambiguous')
             for ks, rs in sorted(by_key.items())]
    return dict(observedKeywordDomain=universe, domainProven=False,
                cases=cases, bodyGroups=groups,
                rejected=source['rejected'],
                keywordMismatches=[ref(r) for r in rows if r.get('keywordAgreement') is not True]), by_key


def alias_candidates(p, vertices, fragments, pairing):
    """ForwardBase-specific investigation only. Never selects a candidate."""
    if str(p['tags'].get('LIGHTMODE', '')).upper() != 'FORWARDBASE':
        return []
    result = []
    vmap = {tuple(v['reference']): v for vs in vertices.values() for v in vs}
    for pair in pairing['rows']:
        if pair['mode'] != 'missing':
            continue
        v = vmap[tuple(pair['reference'])]
        ks = set(key(v))
        if not {'DIRECTIONAL', 'SHADOWS_SCREEN', 'VERTEXLIGHT_ON'} <= ks or 'LIGHTPROBE_SH' in ks:
            continue
        target = tuple(sorted((ks - {'VERTEXLIGHT_ON'}) | {'LIGHTPROBE_SH'}))
        candidates = fragments.get(target, [])
        result.append(dict(vertex=ref(v), vertexKeywords=sorted(ks),
                           hypotheticalFragmentKeywords=list(target),
                           candidates=[dict(**ref(f), interpolators=interpolator_check(v, f)) for f in candidates],
                           status='unverified-keyword-substitution'))
    return result


def build_plan(manifest, metadata):
    if manifest.get('schemaVersion') != 1 or manifest['shader'] != metadata.get('name'):
        raise ValueError('manifest/metadata schema or shader mismatch')
    actual_passes = [(si, pi) for si, ss in enumerate(metadata['subShaders'])
                     for pi, _ in enumerate(ss['passes'])]
    if [(p['subShader'], p['passIndex']) for p in manifest['passes']] != actual_passes:
        raise ValueError('manifest/metadata pass structure mismatch')
    result = dict(schemaVersion=1, shader=manifest['shader'], blobSha256=manifest['blobSha256'],
                  metadataSha256=digest(metadata), emissionEnabled=False, passes=[])
    for p in manifest['passes']:
        si, pi = p['subShader'], p['passIndex']
        mp = metadata['subShaders'][si]['passes'][pi]
        if p['tags'].get('LIGHTMODE') != mp.get('tags', {}).get('LIGHTMODE'):
            raise ValueError(f'pass {si}/{pi} light mode mismatch')
        if p['lod'] != metadata['subShaders'][si].get('lod'):
            raise ValueError(f'pass {si}/{pi} LOD mismatch')
        metadata_stages = {stage for stage, info in mp.get('programs', {}).items()
                           if info.get('blobIndices')}
        if metadata_stages != set(p['stages']):
            raise ValueError(f'pass {si}/{pi} stage inventory mismatch')
        stage_plans, tables = {}, {}
        for stage, source in p['stages'].items():
            actual = {r['blobIndex'] for r in source['programs'] + source['rejected']}
            expected = set(mp.get('programs', {}).get(stage, {}).get('blobIndices', []))
            if actual != expected:
                raise ValueError(f'pass {si}/{pi} {stage} blob index mismatch')
            stage_plans[stage], tables[stage] = plan_stage(stage, source, mp, metadata)
        universe = sorted({k for s in stage_plans.values() for k in s['observedKeywordDomain']})
        states = sorted({ks for t in tables.values() for ks in t})
        is_vf = set(tables) == {'Vertex', 'Fragment'}
        incomplete = any(s['rejected'] or s['keywordMismatches'] for s in stage_plans.values())
        full = []
        for ks in states:
            matches = {stage: t.get(ks, []) for stage, t in tables.items()}
            if incomplete:
                status = 'incomplete-inventory'
            elif any(len(rs) > 1 for rs in matches.values()):
                status = 'ambiguous'
            elif any(not rs for rs in matches.values()):
                status = 'missing-stage'
            elif not is_vf:
                status = 'unvalidated-pipeline'
            else:
                link = interpolator_check(matches['Vertex'][0], matches['Fragment'][0])
                status = 'exact-user-varyings-compatible' if link == 'user-varyings-compatible' else 'exact-' + link
            full.append(dict(keywords=list(ks), guard=guard(ks, universe),
                             exactCandidates={stage: [ref(r) for r in rs] for stage, rs in matches.items()},
                             status=status))
        pairing = None
        aliases = []
        if is_vf:
            pairing = pair_candidates(p['stages']['Vertex']['programs'], p['stages']['Fragment']['programs'])
            aliases = alias_candidates(p, tables['Vertex'], tables['Fragment'], pairing)
        result['passes'].append(dict(subShader=si, passIndex=pi, lod=p['lod'],
                                     lightMode=p['tags'].get('LIGHTMODE'),
                                     observedKeywordDomain=universe, stagePlans=stage_plans,
                                     observedStates=full, pairingEvidence=pairing,
                                     substitutionEvidence=aliases, unknownStatePolicy='unresolved-no-fallback'))
    return result


def summary(plan):
    out = []
    for p in plan['passes']:
        stages = {}
        for name, s in p['stagePlans'].items():
            stages[name] = dict(cases=len(s['cases']), bodyGroups=len(s['bodyGroups']),
                                unboundGroups=sum(g['status'] == 'unbound' for g in s['bodyGroups']),
                                ambiguousCases=sum(c['status'] == 'ambiguous' for c in s['cases']))
        aliases = p['substitutionEvidence']
        out.append(dict(subShader=p['subShader'], passIndex=p['passIndex'], lightMode=p['lightMode'],
                        states=len(p['observedStates']), status=dict(collections.Counter(s['status'] for s in p['observedStates'])),
                        stages=stages, substitutionRows=len(aliases),
                        uniqueCompatibleSubstitutions=sum(len(a['candidates']) == 1 and a['candidates'][0]['interpolators'] == 'user-varyings-compatible' for a in aliases)))
    return out
