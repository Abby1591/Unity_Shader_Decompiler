import json
import unittest
from libs.variant_gap_audit import audit
from libs.variant_plan import build_plan
from libs.exact_variant_plan import compact_plan
from test_variant_plan import inputs

D='DIRECTIONAL'; V='VERTEXLIGHT_ON'; S='SHADOWS_SCREEN'; L='LIGHTPROBE_SH'; M='LIGHTMAP_SHADOW_MIXING'; I='INSTANCING_ON'
N=(D,V,S,L,M,I)


def fixture(ambiguous=False):
    # Missing D,S,M,V: only an SH replacement or dropping M exists.
    v=[[D,S],[D,S,L,M],[D,S,M,V]]
    f=[[D,S],[D,S,L,M]]
    manifest,md=inputs(v,f,names=N)
    if ambiguous:
        mp=md['subShaders'][0]['passes'][0]
        mp['programBindings']['Fragment']['4']['buffers']=[dict(slot=0,name='different')]
    return manifest,md


def run(m,md,exact=None):
    return audit(m,json.dumps(md).encode(),exact)


class VariantGapAuditTests(unittest.TestCase):
    def test_projection_identical_vertex(self):
        m,md=inputs([[D],[D,V]],[[D]],names=N)
        g=run(m,md)['passes'][0]['gaps'][0]
        self.assertEqual(g['classification'],'projection-identical-vertex-witness')
        self.assertTrue(g['projectedCandidates'][0]['sameVertexIdentity'])
        self.assertIsNone(g['selectedFragment'])

    def test_projection_different_vertex_binding(self):
        m,md=inputs([[D],[D,V]],[[D]],names=N)
        md['subShaders'][0]['passes'][0]['programBindings']['Vertex']['1']['buffers']=[dict(slot=0,name='different')]
        self.assertEqual(run(m,md)['passes'][0]['gaps'][0]['classification'],'projection-needs-proof')

    def test_projection_different_vertex_dxbc(self):
        m,md=inputs([[D],[D,V]],[[D]],names=N)
        m['passes'][0]['stages']['Vertex']['programs'][1]['dxbcSha256']='different'
        self.assertEqual(run(m,md)['passes'][0]['gaps'][0]['classification'],'projection-needs-proof')

    def test_convergent_family(self):
        m,md=fixture(); g=run(m,md)['passes'][0]['gaps'][0]
        self.assertEqual(g['classification'],'family-convergent-identical-bindings')
        self.assertEqual(len(g['familyCandidates']),2)
        self.assertEqual(g['supportedFamilyIdentityCount'],1)
        self.assertEqual(len(g['substitutionCandidates']),1)
        self.assertFalse(g['projectedCandidates'])

    def test_conflicting_fragment_bindings(self):
        m,md=fixture(True); g=run(m,md)['passes'][0]['gaps'][0]
        self.assertEqual(g['classification'],'family-conflicting-fragments')
        self.assertEqual(g['supportedFamilyIdentityCount'],2)
        self.assertIsNone(g['selectedFragment'])

    def test_family_does_not_cross_instancing(self):
        m,md=inputs([[D,S],[D,S,I],[D,S,M,V]],[[D,S],[D,S,I]],names=N)
        g=run(m,md)['passes'][0]['gaps'][0]
        self.assertEqual(len(g['familyCandidates']),1)
        self.assertNotIn(I,g['familyCandidates'][0]['keywords'])

    def test_family_missing_binding_blocks_convergence(self):
        m,md=fixture(); md['subShaders'][0]['passes'][0]['programBindings']['Fragment'].pop('4')
        g=run(m,md)['passes'][0]['gaps'][0]
        self.assertEqual(g['classification'],'missing-stage-needs-proof')
        self.assertFalse(g['allFamilyCandidatesSupported'])

    def test_duplicate_fragment_not_selected(self):
        m,md=inputs([[D],[D,V]],[[D],[D]],names=N)
        g=next(g for g in run(m,md)['passes'][0]['gaps'] if V in g['keywords'])
        self.assertEqual(g['classification'],'projection-needs-proof')
        self.assertEqual(len(g['projectedCandidates']),2)

    def test_signature_mismatch_blocks_witness(self):
        m,md=inputs([[D],[D,V]],[[D]],names=N)
        m['passes'][0]['stages']['Vertex']['programs'][1]['outputSignature'][0]['mask']=1
        g=run(m,md)['passes'][0]['gaps'][0]
        self.assertEqual(g['classification'],'projection-needs-proof')
        self.assertEqual(g['projectedCandidates'][0]['userVaryings'],'mismatch')

    def test_existing_plan_checked_and_not_mutated(self):
        m,md=fixture(); raw=json.dumps(md).encode(); plan=compact_plan(build_plan(m,md),raw)
        before=json.dumps(plan)
        r=audit(m,raw,plan)
        self.assertTrue(r['exactPlanChecked']); self.assertFalse(r['emissionEnabled']); self.assertEqual(json.dumps(plan),before)
        plan['passes'][0]['cases'][0]['fragmentIndex']=999
        with self.assertRaisesRegex(ValueError,'does not match'):
            audit(m,raw,plan)

    def test_other_pass_not_inferred(self):
        m,md=inputs([[D],[D,V]],[[D]],names=N,light_mode='FORWARDADD')
        r=run(m,md)['passes'][0]
        self.assertEqual(r['exactStates'],1); self.assertFalse(r['gaps'])

    def test_incomplete_inventory_not_inferred(self):
        m,md=fixture(); m['passes'][0]['stages']['Vertex']['programs'][0]['keywordAgreement']=False
        self.assertTrue(all(g['classification']=='not-a-unique-vertex-gap' for g in run(m,md)['passes'][0]['gaps']))

if __name__=='__main__':unittest.main()
