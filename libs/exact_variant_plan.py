"""Compact 03C handoff: only unique, exact, user-varying-compatible states."""
import hashlib
from .variant_plan import guard


def compact_plan(plan, metadata_bytes):
    if plan['schemaVersion'] != 1 or plan['emissionEnabled'] is not False:
        raise ValueError('expected 03B dry-run plan')
    result = dict(schemaVersion=1, shader=plan['shader'], blobSha256=plan['blobSha256'],
                  metadataFileSha256=hashlib.sha256(metadata_bytes).hexdigest(), passes=[])
    for p in plan['passes']:
        domain = p['observedKeywordDomain']
        states = p['observedStates']
        cases = []
        seen = set()
        for state in states:
            if state['status'] != 'exact-user-varyings-compatible':
                continue
            ks = tuple(state['keywords'])
            if len(set(ks)) != len(ks) or tuple(sorted(ks)) != ks or ks in seen:
                raise ValueError('invalid or duplicate exact keyword set')
            seen.add(ks)
            g = guard(ks, domain)
            if g != state['guard']:
                raise ValueError('guard mismatch')
            candidates = state['exactCandidates']
            if set(candidates) != {'Vertex', 'Fragment'} or any(len(v) != 1 for v in candidates.values()):
                raise ValueError('nonunique exact candidate')
            indices = {k: v[0]['blobIndex'] for k, v in candidates.items()}
            if any(type(i) is not int or i < 0 for i in indices.values()):
                raise ValueError('invalid blob index')
            cases.append(dict(keywords=list(ks), guard=g, vertexIndex=indices['Vertex'], fragmentIndex=indices['Fragment']))
        cases.sort(key=lambda c: (len(c['keywords']), c['keywords']))
        result['passes'].append(dict(subShader=p['subShader'], passIndex=p['passIndex'], domain=domain,
                                     observedCount=len(states), cases=cases))
    return result
