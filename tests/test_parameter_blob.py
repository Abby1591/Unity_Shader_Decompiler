import struct
import unittest
from libs.parameter_blob import parse_parameter_record, attach_parameter_metadata, ParameterFormatError


def ints(*values):
    return struct.pack('<' + 'i' * len(values), *values)


def name(s):
    v = s.encode('ascii')
    return ints(len(v)) + v + b'\0' * (-len(v) % 4)


def record(texture_name, slot, sampler):
    return (ints(202012090, 1) + name('$Globals') + ints(32, 1)
            + name('_Color') + ints(0, 1, 4, 0, 0, 16) + ints(0)
            + ints(2) + name(texture_name) + ints(0, slot, sampler, 4)
            + name('$Globals') + ints(1, 0, 0))


def blob(entries):
    pos = 4 + 12 * len(entries)
    headers = []
    for e in entries:
        headers.append(ints(pos, len(e), 0))
        pos += len(e)
    return ints(len(entries)) + b''.join(headers) + b''.join(entries)


class ParameterBlobTests(unittest.TestCase):
    def test_texture_sampler_and_cbuffer(self):
        p = parse_parameter_record(record('_OcclusionMap', 3, 5))
        self.assertEqual(p['textures'], [dict(name='_OcclusionMap', slot=3, samplerSlot=5, dimension=4)])
        self.assertEqual(p['constantBuffers'][0]['variables'][0]['offset'], 16)
        self.assertEqual(p['constantBufferBindings'][0]['slot'], 0)

    def test_reject_truncation_or_tail(self):
        data = record('_MainTex', 0, 2)
        for broken in (data[:-1], data + b'\0', ints(123) + data[4:]):
            with self.assertRaises(ParameterFormatError):
                parse_parameter_record(broken)

    def test_program_specific_slots(self):
        data = blob([record('_MainTex', 0, 2), record('_NormalMap', 0, 1),
                     ints(202012090, 16), ints(202012090, 18)])
        p = {'m_ProgVertex': {'m_PlayerSubPrograms': [[dict(m_BlobIndex=2, m_GpuProgramType=16)]],
                               'm_ParameterBlobIndices': [[0]]},
             'm_ProgFragment': {'m_PlayerSubPrograms': [[dict(m_BlobIndex=3, m_GpuProgramType=18)]],
                                 'm_ParameterBlobIndices': [[1]]}}
        raw = {'m_ParsedForm': {'m_SubShaders': [{'m_Passes': [p]}]}}
        meta = {'subShaders': [{'passes': [{}]}]}
        self.assertEqual(attach_parameter_metadata(raw,meta,data), (2,0,2))
        maps = meta['subShaders'][0]['passes'][0]['programBindings']
        self.assertEqual(maps['Vertex']['2']['textures'][0]['name'], '_MainTex')
        self.assertEqual(maps['Fragment']['3']['textures'][0]['name'], '_NormalMap')

    def test_do_not_guess_on_bad_program_type(self):
        data = blob([record('_MainTex', 0, 2), ints(202012090,16)])
        p = {'m_ProgFragment': {'m_PlayerSubPrograms': [[dict(m_BlobIndex=1,m_GpuProgramType=18)]],
                                 'm_ParameterBlobIndices': [[0]]}}
        raw = {'m_ParsedForm': {'m_SubShaders': [{'m_Passes': [p]}]}}
        meta = {'subShaders': [{'passes': [{}]}]}
        self.assertEqual(attach_parameter_metadata(raw,meta,data), (0,0,0))
        self.assertEqual(meta['subShaders'][0]['passes'][0]['programBindings'], {})
