import base64
import json
import struct
import tempfile
import unittest
from pathlib import Path

import lz4.block
from libs.blob import ShaderBlob


class SegmentRecoveryTests(unittest.TestCase):
    def extract(self, segments, platforms=(4,), prefix=b''):
        blocks = [lz4.block.compress(s, store_size=False) for s in segments]
        offsets = []
        data = bytearray(prefix)
        for block in blocks:
            offsets.append(len(data))
            data.extend(block)
        d = {'m_Name': 'Test/Segment', 'm_Platforms': list(platforms),
             'm_CompressedBlob': base64.b64encode(data).decode('ascii'),
             'm_Offsets': ([[]] if len(platforms) == 2 else []) + [offsets],
             'm_CompressedLengths': ([[]] if len(platforms) == 2 else []) + [[len(b) for b in blocks]],
             'm_DecompressedLengths': ([[]] if len(platforms) == 2 else []) + [[len(b) for b in segments]]}
        with tempfile.TemporaryDirectory() as tmp:
            p = Path(tmp) / 'shader.json'
            p.write_text(json.dumps(d), encoding='utf-8')
            return ShaderBlob(str(p)).get_blob()

    def test_single_segment_with_nonzero_offset(self):
        self.assertEqual(self.extract([b'payload'], platforms=(5, 4), prefix=b'padding'), b'payload')

    def test_relocation_preserves_indices_and_payload(self):
        table = struct.pack('<iiiiiii', 2, 0, 4, 1, 2, 3, 2)
        data = self.extract([table, b'ABCD', b'xxEFG'])
        self.assertEqual(struct.unpack_from('<iiiiiii', data), (2, 28, 4, 0, 34, 3, 0))
        self.assertEqual(data[28:32], b'ABCD')
        self.assertEqual(data[34:37], b'EFG')

    def test_invalid_segment_is_rejected(self):
        table = struct.pack('<iiii', 1, 0, 4, 2)
        with self.assertRaises(ValueError):
            self.extract([table, b'ABCD'])

    def test_invalid_length_is_rejected(self):
        table = struct.pack('<iiii', 1, 1, 4, 1)
        with self.assertRaises(ValueError):
            self.extract([table, b'ABCD'])

    def test_no_d3d11_is_rejected(self):
        with self.assertRaisesRegex(ValueError, 'No Direct3D11'):
            self.extract([b'payload'], platforms=(5,))
