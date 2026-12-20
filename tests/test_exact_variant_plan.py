import copy
import hashlib
import unittest
from libs.exact_variant_plan import compact_plan


def state(ks, status='exact-user-varyings-compatible', vertex=1, fragment=2):
    from libs.variant_plan import guard
    return dict(keywords=ks, status=status, guard=guard(ks, ['A', 'B']),
                exactCandidates={'Vertex': [{'blobIndex': vertex}], 'Fragment': [{'blobIndex': fragment}]})


def source(*states):
    return dict(schemaVersion=1, shader='Test', blobSha256='123', emissionEnabled=False,
                passes=[dict(subShader=0, passIndex=0, observedKeywordDomain=['A','B'], observedStates=list(states))])


class ExactVariantPlanTests(unittest.TestCase):
    def test_only_exact_and_sorted(self):
        p = compact_plan(source(state(['A','B']), state(['B'], 'missing-stage'), state(['A']), state([])), b'raw')
        self.assertEqual([[], ['A'], ['A','B']], [c['keywords'] for c in p['passes'][0]['cases']])
        self.assertEqual(p['passes'][0]['observedCount'], 4)
        self.assertEqual(p['metadataFileSha256'], hashlib.sha256(b'raw').hexdigest())

    def test_no_projected_or_substitution_fallback(self):
        p = compact_plan(source(state(['A'], 'missing-stage'), state(['B'], 'ambiguous')), b'raw')
        self.assertEqual([], p['passes'][0]['cases'])

    def test_duplicate_rejected(self):
        with self.assertRaises(ValueError):
            compact_plan(source(state(['A']), state(['A'])), b'raw')

    def test_ambiguous_candidate_rejected(self):
        s = state(['A']); s['exactCandidates']['Vertex'].append({'blobIndex':3})
        with self.assertRaises(ValueError): compact_plan(source(s), b'raw')

    def test_forged_guard_rejected(self):
        s = state(['A']); s['guard'] = 'defined(A)'
        with self.assertRaises(ValueError): compact_plan(source(s), b'raw')

    def test_invalid_index_rejected(self):
        with self.assertRaises(ValueError): compact_plan(source(state(['A'], vertex=-1)), b'raw')

    def test_metadata_fingerprint_is_raw(self):
        self.assertNotEqual(compact_plan(source(), b'{}')['metadataFileSha256'],
                            compact_plan(source(), b'{}\n')['metadataFileSha256'])
