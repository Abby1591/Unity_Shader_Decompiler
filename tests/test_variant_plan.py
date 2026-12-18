import itertools
import re
import unittest
from copy import deepcopy

from libs.variant_manifest import build_manifest
from libs.variant_plan import build_plan, guard, summary
from test_variant_manifest import blob, program, source


def inputs(v, f, names=('A','B'), light_mode='FORWARDBASE'):
    entries = v + f
    data = source([(i, [names.index(k) for k in ks]) for i, ks in enumerate(v)],
                  [(i + len(v), [names.index(k) for k in ks]) for i, ks in enumerate(f)], names)
    sp = data['m_ParsedForm']['m_SubShaders'][0]['m_Passes'][0]
    sp['m_State'] = {'m_Tags': {'m_Tags': {'LIGHTMODE': light_mode}}}
    # Distinct blob indices, same metadata record, same DXBC where possible.
    for stage in ('Vertex','Fragment'):
        g = sp['m_Prog' + stage]
        g['m_ParameterBlobIndices'][3] = [0] * len(g['m_PlayerSubPrograms'][3])
    m = build_manifest(data, blob(*(program('Vertex' if i < len(v) else 'Fragment', ks)
                                    for i, ks in enumerate(entries))))
    mp = dict(tags={'LIGHTMODE': light_mode}, programs={}, programBindings={})
    for stage, s in m['passes'][0]['stages'].items():
        indices = [r['blobIndex'] for r in s['programs']]
        mp['programs'][stage] = {'blobIndices': indices}
        mp['programBindings'][stage] = {str(i): dict(parameterIndex=0, textures=[], buffers=[]) for i in indices}
    return m, dict(name=m['shader'], subShaders=[dict(passes=[mp])], parameterRecords={'0': {}})


def run(v, f, **kw):
    m, md = inputs(v, f, **kw)
    return build_plan(m, md)['passes'][0]


def matches(condition, active):
    if condition == '1':
        return True
    return all((name in active) != bool(negative) for negative, name in
               re.findall(r'(!?)defined\(([A-Za-z_][A-Za-z0-9_]*)\)', condition))


class VariantPlanTests(unittest.TestCase):
    def test_complete_guard_truth_table(self):
        domain = ['A','B','C','D']
        states = [set(k for k, bit in zip(domain, bits) if bit) for bits in itertools.product((0,1), repeat=4)]
        for selected in states:
            condition = guard(selected, domain)
            self.assertEqual([s for s in states if matches(condition, s)], [selected])

    def test_empty_guard_and_invalid_names(self):
        self.assertEqual(guard([], []), '1')
        self.assertEqual(guard([], ['A']), '!defined(A)')
        with self.assertRaises(ValueError):
            guard(['A'], ['B'])
        with self.assertRaises(ValueError):
            guard([], ['A || B'])

    def test_mutually_exclusive_states_no_base_fallback(self):
        p = run([['A'],['B']], [['A'],['B']])
        self.assertEqual([s['guard'] for s in p['observedStates']], ['defined(A) && !defined(B)', '!defined(A) && defined(B)'])
        self.assertTrue(all(s['status']=='exact-user-varyings-compatible' for s in p['observedStates']))
        for active in (set(), {'A','B'}):
            self.assertFalse(any(matches(s['guard'], active) for s in p['observedStates']))
        self.assertEqual(p['unknownStatePolicy'], 'unresolved-no-fallback')

    def test_stage_projection_not_selected(self):
        p = run([['A'],['A','B']], [['A']])
        self.assertEqual(p['stagePlans']['Fragment']['observedKeywordDomain'], ['A'])
        self.assertFalse(p['stagePlans']['Fragment']['domainProven'])
        s = next(s for s in p['observedStates'] if s['keywords']==['A','B'])
        self.assertEqual(s['status'], 'missing-stage')
        self.assertEqual(s['exactCandidates']['Fragment'], [])
        self.assertEqual(p['pairingEvidence']['rows'][1]['mode'], 'projection')

    def test_fragment_only_state_preserved(self):
        p = run([['A']], [['A'],['A','B']])
        self.assertEqual(len(p['observedStates']), 2)
        self.assertEqual(p['observedStates'][1]['status'], 'missing-stage')
        self.assertEqual(p['observedStates'][1]['exactCandidates']['Vertex'], [])

    def test_duplicate_reference_not_selected_even_same_body(self):
        p = run([['A']], [['A'],['A']])
        self.assertEqual(p['observedStates'][0]['status'], 'ambiguous')
        self.assertEqual(len(p['observedStates'][0]['exactCandidates']['Fragment']), 2)
        self.assertEqual(len(p['stagePlans']['Fragment']['bodyGroups']), 1)

    def test_hash_and_binding_candidate_grouping(self):
        p = run([['A'],['B']], [['A'],['B']])
        s = p['stagePlans']['Vertex']
        self.assertEqual(len(s['bodyGroups']), 1)
        self.assertEqual(len(s['bodyGroups'][0]['members']), 2)
        self.assertEqual(s['bodyGroups'][0]['status'], 'binding-candidate')

    def test_distinct_bindings_not_grouped(self):
        m, md = inputs([['A'],['B']], [['A'],['B']])
        md['subShaders'][0]['passes'][0]['programBindings']['Vertex']['1']['buffers'] = [{'slot':0,'name':'different'}]
        self.assertEqual(len(build_plan(m,md)['passes'][0]['stagePlans']['Vertex']['bodyGroups']), 2)

    def test_distinct_parameter_records_not_grouped(self):
        m, md = inputs([['A'],['B']], [['A'],['B']])
        m['passes'][0]['stages']['Vertex']['programs'][1]['parameterIndex']=1
        md['subShaders'][0]['passes'][0]['programBindings']['Vertex']['1']['parameterIndex']=1
        md['parameterRecords']['1']={}
        self.assertEqual(len(build_plan(m,md)['passes'][0]['stagePlans']['Vertex']['bodyGroups']), 2)

    def test_missing_binding_not_grouped(self):
        m, md = inputs([['A'],['B']], [['A'],['B']])
        md['subShaders'][0]['passes'][0]['programBindings'].pop('Vertex')
        s=build_plan(m,md)['passes'][0]['stagePlans']['Vertex']
        self.assertEqual([g['status'] for g in s['bodyGroups']], ['unbound','unbound'])

    def test_requirements_and_tier_not_grouped(self):
        for field in ('hardwareTierRaw','requirementsRaw','gpuProgramType'):
            m,md=inputs([['A'],['B']], [['A'],['B']])
            m['passes'][0]['stages']['Vertex']['programs'][1][field]=123
            self.assertEqual(len(build_plan(m,md)['passes'][0]['stagePlans']['Vertex']['bodyGroups']),2)

    def test_binding_index_mismatch_unbound(self):
        m,md=inputs([['A']], [['A']])
        md['subShaders'][0]['passes'][0]['programBindings']['Vertex']['0']['parameterIndex']=9
        self.assertEqual(build_plan(m,md)['passes'][0]['stagePlans']['Vertex']['bodyGroups'][0]['status'],'unbound')

    def test_stale_metadata_rejected(self):
        m,md=inputs([['A']], [['A']])
        md['subShaders'][0]['passes'][0]['programs']['Vertex']['blobIndices']=[99]
        with self.assertRaisesRegex(ValueError,'blob index mismatch'):
            build_plan(m,md)

    def test_unlisted_stage_rejected(self):
        m,md=inputs([['A']], [['A']])
        md['subShaders'][0]['passes'][0]['programs']['Geometry']={'blobIndices':[99]}
        with self.assertRaisesRegex(ValueError,'stage inventory mismatch'):
            build_plan(m,md)

    def test_parameter_record_failure_unbound(self):
        m,md=inputs([['A']], [['A']])
        md['parameterRecordFailures']={'0':'bad record'}
        self.assertEqual(build_plan(m,md)['passes'][0]['stagePlans']['Vertex']['bodyGroups'][0]['status'],'unbound')

    def test_incomplete_inventory_never_marked_exact(self):
        m,md=inputs([['A'],['B']], [['A'],['B']])
        m['passes'][0]['stages']['Vertex']['programs'][1]['keywordAgreement']=False
        self.assertTrue(all(s['status']=='incomplete-inventory' for s in build_plan(m,md)['passes'][0]['observedStates']))

    def test_signature_mismatch_not_marked_compatible(self):
        m,md=inputs([['A']], [['A']])
        m['passes'][0]['stages']['Vertex']['programs'][0]['outputSignature'][0]['mask']=1
        self.assertEqual(build_plan(m,md)['passes'][0]['observedStates'][0]['status'],'exact-mismatch')

    def test_keyword_substitution_is_evidence_only(self):
        names=('DIRECTIONAL','SHADOWS_SCREEN','VERTEXLIGHT_ON','LIGHTPROBE_SH')
        # LIGHTPROBE_SH must appear in both stages to prevent projection matching.
        v=[list(names[:3]),['DIRECTIONAL','LIGHTPROBE_SH']]
        f=[['DIRECTIONAL','SHADOWS_SCREEN','LIGHTPROBE_SH'],['DIRECTIONAL','LIGHTPROBE_SH']]
        p=run(v,f,names=names)
        self.assertEqual(len(p['substitutionEvidence']),1)
        self.assertEqual(p['substitutionEvidence'][0]['status'],'unverified-keyword-substitution')
        self.assertEqual(len(p['substitutionEvidence'][0]['candidates']),1)
        s=next(s for s in p['observedStates'] if 'VERTEXLIGHT_ON' in s['keywords'])
        self.assertEqual(s['exactCandidates']['Fragment'],[])
        self.assertEqual(s['status'],'missing-stage')
        self.assertEqual(run(v,f,names=names,light_mode='FORWARDADD')['substitutionEvidence'],[])

    def test_intermediate_stage_not_directly_paired(self):
        m,md=inputs([['A']], [['A']])
        p=m['passes'][0]
        p['stages']['Geometry']=deepcopy(p['stages']['Fragment'])
        mp=md['subShaders'][0]['passes'][0]
        mp['programs']['Geometry']=deepcopy(mp['programs']['Fragment'])
        r=build_plan(m,md)['passes'][0]
        self.assertIsNone(r['pairingEvidence'])
        self.assertEqual(r['observedStates'][0]['status'],'unvalidated-pipeline')

    def test_deterministic_plan_and_emission_disabled(self):
        m,md=inputs([['A'],['B']], [['A'],['B']])
        a,b=build_plan(m,md),build_plan(m,md)
        self.assertEqual(a,b)
        self.assertFalse(a['emissionEnabled'])
        self.assertEqual(summary(a)[0]['states'],2)


if __name__ == '__main__':
    unittest.main()
