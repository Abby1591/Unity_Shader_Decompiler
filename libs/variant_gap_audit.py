"""03D: evidence-only ForwardBase gap analysis. Never author a dispatch plan."""
from collections import Counter, defaultdict
import hashlib
import json
from .variant_plan import build_plan, binding_identity, guard, key, ref
from .variant_manifest import interpolator_check
from .exact_variant_plan import compact_plan

LIGHT_FAMILY = frozenset({'VERTEXLIGHT_ON', 'LIGHTPROBE_SH', 'LIGHTMAP_SHADOW_MIXING', 'SHADOWS_SHADOWMASK'})


def audit(manifest, metadata_bytes, exact_plan=None):
    metadata = json.loads(metadata_bytes.decode('utf-8-sig'))
    plan = build_plan(manifest, metadata)
    expected = compact_plan(plan, metadata_bytes)
    if exact_plan is not None and exact_plan != expected:
        raise ValueError('existing exact plan does not match reconstructed source')
    result = dict(schemaVersion=1, shader=manifest['shader'], blobSha256=manifest['blobSha256'],
                  metadataFileSha256=hashlib.sha256(metadata_bytes).hexdigest(),
                  exactPlanChecked=exact_plan is not None, emissionEnabled=False, passes=[])
    for p, q in zip(manifest['passes'], plan['passes']):
        si, pi = p['subShader'], p['passIndex']
        mp = metadata['subShaders'][si]['passes'][pi]
        counts = Counter(s['status'] for s in q['observedStates'])
        r = dict(subShader=si, passIndex=pi, lod=p['lod'], lightMode=q['lightMode'],
                 observedStates=len(q['observedStates']), exactStates=counts['exact-user-varyings-compatible'],
                 statusCounts=dict(counts), gaps=[], policy='unresolved-no-fallback')
        result['passes'].append(r)
        if str(q['lightMode']).upper() != 'FORWARDBASE' or set(p['stages']) != {'Vertex','Fragment'}:
            continue
        tables = {stage: defaultdict(list) for stage in p['stages']}
        ids = {}
        for stage, source in p['stages'].items():
            for row in source['programs']:
                if row.get('keywordAgreement') is True:
                    tables[stage][key(row)].append(row)
                    ids[stage, tuple(row['reference'])] = binding_identity(row, stage, mp, metadata)
        def identity(stage, row):
            return ids[stage, tuple(row['reference'])]
        exact = {tuple(s['keywords']) for s in q['observedStates'] if s['status']=='exact-user-varyings-compatible'}
        vd = set(q['stagePlans']['Vertex']['observedKeywordDomain'])
        fd = set(q['stagePlans']['Fragment']['observedKeywordDomain'])
        shared = vd & fd
        for state in q['observedStates']:
            if state['status']=='exact-user-varyings-compatible':
                continue
            k = tuple(state['keywords']); ks = set(k)
            gap = dict(keywords=list(k), guard=guard(k,q['observedKeywordDomain']),
                       originalStatus=state['status'], classification='not-a-unique-vertex-gap',
                       projectedCandidates=[], familyCandidates=[], selectedFragment=None)
            r['gaps'].append(gap)
            vs = tables['Vertex'].get(k,[])
            if state['status']!='missing-stage' or len(vs)!=1 or tables['Fragment'].get(k):
                continue
            v=vs[0]; vi=identity('Vertex',v)
            gap.update(vertex=ref(v), vertexIdentity=vi, vertexDxbcSha256=v['dxbcSha256'])
            def evidence(target, f):
                donor=tables['Vertex'].get(target,[])
                d=donor[0] if len(donor)==1 and target in exact else None
                fi=identity('Fragment',f)
                return dict(fragment=ref(f), keywords=list(target),
                            removedKeywords=sorted(ks-set(target)), addedKeywords=sorted(set(target)-ks),
                            fragmentIdentity=fi, fragmentDxbcSha256=f['dxbcSha256'],
                            exactDonorVertex=ref(d) if d else None,
                            sameVertexIdentity=bool(d and vi and vi==identity('Vertex',d)),
                            userVaryings=interpolator_check(v,f))
            projected=[]; family=[]
            for target, fs in sorted(tables['Fragment'].items()):
                ts=set(target)
                if ks & shared == ts & shared:
                    projected.extend(evidence(target,f) for f in fs)
                if ks - LIGHT_FAMILY == ts - LIGHT_FAMILY:
                    family.extend(evidence(target,f) for f in fs)
            gap['projectedCandidates']=projected; gap['familyCandidates']=family
            def supported(c):
                return c['sameVertexIdentity'] and c['fragmentIdentity'] is not None and c['userVaryings']=='user-varyings-compatible'
            # Full candidate inventory, not merely those which happen to support a hypothesis.
            groups={c['fragmentIdentity'] for c in family if supported(c)}
            gap['supportedFamilyIdentityCount']=len(groups)
            gap['allFamilyCandidatesSupported']=bool(family) and all(supported(c) for c in family)
            gap['substitutionCandidates']=[c['fragment'] for c in family if
                set(c['removedKeywords'])=={'VERTEXLIGHT_ON'} and set(c['addedKeywords'])=={'LIGHTPROBE_SH'}]
            if len(projected)==1 and supported(projected[0]):
                gap['classification']='projection-identical-vertex-witness'
            elif projected:
                gap['classification']='projection-needs-proof'
            elif gap['allFamilyCandidatesSupported'] and len(groups)==1:
                gap['classification']='family-convergent-identical-bindings'
            elif len(groups)>1:
                gap['classification']='family-conflicting-fragments'
            else:
                gap['classification']='missing-stage-needs-proof'
        r['gapClassifications']=dict(Counter(g['classification'] for g in r['gaps']))
    result['summary']=dict(observedStates=sum(p['observedStates'] for p in result['passes']),
                           exactStates=sum(p['exactStates'] for p in result['passes']),
                           gapClassifications=dict(Counter(g['classification'] for p in result['passes'] for g in p['gaps'])))
    return result
