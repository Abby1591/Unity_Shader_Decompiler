import struct
import unittest
from libs.variant_manifest import build_manifest, pair_candidates, interpolator_check, read_program, summary


def words(*values):
    return struct.pack('<' + 'I' * len(values), *values)


def signature(mask=15, register=0, component_type=3):
    return words(1, 8, 32, 0, 0, component_type, register) + bytes([mask, mask, 0, 0]) + b'TEXCOORD\0'


def program(stage, keywords=(), local=None, mask=15):
    def strings(values):
        b = words(len(values))
        for value in values:
            raw = value.encode('ascii')
            b += words(len(raw)) + raw + b'\0' * (-len(raw) % 4)
        return b
    typ = 16 if stage == 'Vertex' else 18
    shader_type = 1 if stage == 'Vertex' else 0
    sig = signature(mask)
    chunks = [b'ISGN' + words(len(sig)) + sig, b'OSGN' + words(len(sig)) + sig,
              b'SHEX' + words(8) + words((shader_type << 16) | 0x50, 2)]
    offsets = []
    pos = 32 + 4 * len(chunks)
    for c in chunks:
        offsets.append(pos)
        pos += len(c)
    dxbc = b'DXBC' + b'\0' * 16 + words(1, pos, len(chunks), *offsets) + b''.join(chunks)
    code = b'\x02' + b'\0' * 37 + dxbc
    version = 202012090 if local is None else 201806140
    return words(version, typ, 0, 0, 0, 0) + strings(keywords) + (strings(local) if local is not None else b'') + words(len(code)) + code


def blob(*entries):
    pos = 4 + 12 * len(entries)
    table = words(len(entries))
    for e in entries:
        table += words(pos, len(e), 0)
        pos += len(e)
    return table + b''.join(entries)


def row(i, keywords, agreement=True):
    s = dict(semantic='TEXCOORD', index=0, type=3, register=0, system=0, mask=15)
    return dict(blobIndex=i, reference=['player', 3, i], keywords=sorted(keywords),
                keywordAgreement=agreement, inputSignature=[s], outputSignature=[s])


def source(v, f, names=('A','V')):
    def stage(typ, entries):
        return {'m_PlayerSubPrograms':[[],[],[],[dict(m_BlobIndex=i, m_GpuProgramType=typ, m_KeywordIndices=ks) for i,ks in entries]],
                'm_ParameterBlobIndices':[[],[],[],[10+i for i,_ in entries]]}
    return {'m_Name':'Test/Variants', 'm_ParsedForm':{'m_KeywordNames':list(names),
        'm_SubShaders':[{'m_Passes':[{'m_ProgVertex':stage(16,v),'m_ProgFragment':stage(18,f)}]}]}}


class VariantManifestTests(unittest.TestCase):
    def test_exact(self):
        r = pair_candidates([row(0,['A'])],[row(1,['A'])])['rows'][0]
        self.assertEqual(r['mode'],'exact')
        self.assertEqual(r['candidates'][0]['interpolators'],'user-varyings-compatible')

    def test_stage_projection_and_missing(self):
        r = pair_candidates([row(0,[]),row(1,['A','V']),row(2,['A','B','V'])],
                            [row(3,[]),row(4,['A']),row(5,['B'])])
        self.assertEqual(r['vertexOnlyKeywords'],['V'])
        self.assertEqual([x['mode'] for x in r['rows']],['exact','projection','missing'])

    def test_duplicate_keyword_references_are_not_picked_by_order(self):
        r=pair_candidates([row(0,['A'])],[row(1,['A']),row(2,['A'])])['rows'][0]
        self.assertTrue(r['ambiguous'])
        self.assertEqual(len(r['candidates']),2)

    def test_header_mismatch_excluded(self):
        r=pair_candidates([row(0,['A'],False)],[row(1,['A'])])
        self.assertEqual(r['rows'],[])

    def test_varying_mask_and_register(self):
        v,p=row(0,[]),row(1,[])
        v['outputSignature'][0]['mask']=3
        self.assertEqual(interpolator_check(v,p),'mismatch')
        v['outputSignature'][0]['mask']=15
        v['outputSignature'][0]['register']=2
        self.assertEqual(interpolator_check(v,p),'mismatch')

    def test_system_values_not_claimed_as_user_varyings(self):
        v,p=row(0,[]),row(1,[])
        p['inputSignature'][0]['system']=1
        v['outputSignature']=[]
        self.assertEqual(interpolator_check(v,p),'user-varyings-compatible')
        v['outputSignature']=None
        self.assertEqual(interpolator_check(v,p),'unknown')

    def test_manifest_binary_metadata_and_parameter_index(self):
        m=build_manifest(source([(0,[0])],[(1,[0])]),blob(program('Vertex',['A']),program('Fragment',['A'])))
        p=m['passes'][0]
        r=p['stages']['Vertex']['programs'][0]
        self.assertTrue(r['keywordAgreement'])
        self.assertEqual(r['parameterIndex'],10)
        self.assertEqual(r['reference'],['player',3,0])
        self.assertEqual(summary(m)[0]['pairing']['exact'],1)

    def test_header_local_keywords(self):
        r=read_program(blob(program('Vertex',['A'],local=['V'])),0,'Vertex',16)
        self.assertEqual(r['headerKeywords'],['A'])
        self.assertEqual(r['headerLocalKeywords'],['V'])

    def test_invalid_keyword_indices_reported_not_used(self):
        m=build_manifest(source([(0,[99])],[(1,[])]),blob(program('Vertex'),program('Fragment')))
        v=m['passes'][0]['stages']['Vertex']
        self.assertEqual(v['programs'],[])
        self.assertIn('invalid serialized keyword indices',v['rejected'][0]['error'])

    def test_stage_mismatch_rejected(self):
        with self.assertRaises(ValueError):
            read_program(blob(program('Fragment')),0,'Vertex',16)

    def test_same_dxbc_different_parameter_record_not_collapsed(self):
        m=build_manifest(source([(0,[]),(1,[])],[]),blob(program('Vertex'),program('Vertex')))
        s=summary(m)[0]['stages']['Vertex']
        self.assertEqual(s['uniqueDxbc'],1)
        self.assertEqual(s['uniqueDxbcParameterKeys'],2)

    def test_intermediate_stage_prevents_direct_pairing(self):
        data=source([(0,[])],[(1,[])])
        data['m_ParsedForm']['m_SubShaders'][0]['m_Passes'][0]['m_ProgGeometry']={'m_SubPrograms':[dict(m_BlobIndex=2,m_GpuProgramType=20,m_KeywordIndices=[])]}
        m=build_manifest(data,blob(program('Vertex'),program('Fragment'),program('Fragment')))
        self.assertNotIn('pairCandidates',m['passes'][0])


if __name__ == '__main__':
    unittest.main()
