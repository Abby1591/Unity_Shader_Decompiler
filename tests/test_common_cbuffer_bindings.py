import unittest
from libs.parameter_blob import common_cbuffer_bindings, attach_parameter_metadata
from test_parameter_blob import blob, ints, name

class CommonCbufferBindingTests(unittest.TestCase):
    def test_name_only_and_stage_local_bindings(self):
        rec = (ints(202012090, 1) + name('UnityPerCamera') + ints(144, 0, 0, 0))
        data = blob([rec, ints(202012090,16), ints(202012090,18)])
        p = {'m_NameIndices': {'UnityPerCamera': 1}}
        for stage, index, typ, slot in [('Vertex',1,16,1),('Fragment',2,18,2)]:
            p['m_Prog'+stage] = {'m_CommonParameters': {'m_ConstantBufferBindings': [
                {'m_NameIndex':1,'m_Index':slot,'m_ArraySize':1}]},
                'm_PlayerSubPrograms': [[dict(m_BlobIndex=index,m_GpuProgramType=typ)]],
                'm_ParameterBlobIndices': [[0]]}
        raw = {'m_ParsedForm': {'m_SubShaders': [{'m_Passes':[p]}]}}
        meta = {'subShaders':[{'passes':[{}]}]}
        self.assertEqual(attach_parameter_metadata(raw,meta,data),(1,0,2))
        self.assertEqual(meta['subShaders'][0]['passes'][0]['commonConstantBufferBindings'],
                         {'Vertex':[dict(name='UnityPerCamera',slot=1)],
                          'Fragment':[dict(name='UnityPerCamera',slot=2)]})

    def test_reject_conflicts_arrays_unknown_names_and_invalid_slots(self):
        pairs = [(1,0,1),(2,1,1),(3,1,1),(4,2,2),(5,3,1),(5,4,1),
                 (6,5,1),(99,5,1),(7,14,1),(8,-1,1),(1,0,1)]
        cp = {'m_ConstantBufferBindings':[dict(m_NameIndex=n,m_Index=s,m_ArraySize=a) for n,s,a in pairs]}
        names = {1:'$Globals',2:'A',3:'B',4:'C',5:'D',6:'E',7:'F',8:'G'}
        self.assertEqual(common_cbuffer_bindings(cp,names),[dict(name='$Globals',slot=0)])
