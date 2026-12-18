import json
import tempfile
import unittest
from pathlib import Path
from libs.metadata import ShaderMetadata
from libs.parameter_blob import attach_parameter_metadata
from test_parameter_blob import ints, blob, record

class TypedBindingTests(unittest.TestCase):
    def test_buffers_are_separate_from_textures(self):
        p = {'m_NameIndices': {'vertices':2,'coordFlip':3,'bad':4,'other':5},
             'm_ProgVertex': {'m_CommonParameters': {'m_BufferParams':[
                {'m_NameIndex':2,'m_Index':0,'m_ArraySize':1},
                {'m_NameIndex':3,'m_Index':1,'m_ArraySize':1},
                {'m_NameIndex':4,'m_Index':2,'m_ArraySize':2},
                {'m_NameIndex':4,'m_Index':3,'m_ArraySize':1},
                {'m_NameIndex':5,'m_Index':3,'m_ArraySize':1},
                {'m_NameIndex':4,'m_Index':4,'m_ArraySize':1}]},
                'm_PlayerSubPrograms': [[dict(m_BlobIndex=1,m_GpuProgramType=16)]],
                'm_ParameterBlobIndices': [[0]]}}
        data=blob([record('_Tex',4,0),ints(202012090,16)])
        raw={'m_ParsedForm':{'m_SubShaders':[{'m_Passes':[p]}]}}
        meta={'subShaders':[{'passes':[{}]}]}
        self.assertEqual(attach_parameter_metadata(raw,meta,data),(1,0,1))
        entry=meta['subShaders'][0]['passes'][0]['programBindings']['Vertex']['1']
        self.assertEqual(entry['buffers'],[{'name':'vertices','slot':0},{'name':'coordFlip','slot':1}])
        self.assertEqual(entry['textures'][0]['name'],'_Tex')

    def test_common_vector_serialized_type_survives_both_readers(self):
        p={'m_NameIndices':{'$Globals':0,'currentAxis':1},'m_ProgVertex':{'m_CommonParameters':{
            'm_ConstantBufferBindings':[{'m_NameIndex':0,'m_Index':0}],
            'm_ConstantBuffers':[{'m_NameIndex':0,'m_Size':48,'m_VectorParams':[
                {'m_NameIndex':1,'m_OffsetInConstantBuffer':32,'m_Dim':1,'m_Type':1}]}]}}}
        with tempfile.TemporaryDirectory() as d:
            path=Path(d)/'test.json'
            path.write_text(json.dumps({'m_Name':'Test','m_ParsedForm':{'m_SubShaders':[{'m_Passes':[p]}]}}))
            obj=ShaderMetadata(path)
            self.assertEqual(obj._name_layouts([p])['$Globals'][0]['serializedType'],1)
            self.assertEqual(obj.build()['subShaders'][0]['passes'][0]['constantBuffers'][0]['variables'][0]['serializedType'],1)
