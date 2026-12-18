# Modified for Project Frankenstein: recovery patch 01.
"""Extract D3D11 shader blobs, including Unity 2019.3+ segmented blobs."""
import base64
import struct

from .lz4util import decompress
from .shader_json import load_shader_json


class ShaderBlob:
    def __init__(self, json_path):
        self.json_path = json_path
        self.data = load_shader_json(json_path)

    @property
    def name(self):
        return self.data["m_Name"]

    def get_blob(self):
        compressed = base64.b64decode(self.data["m_CompressedBlob"], validate=True)
        platforms = self.data["m_Platforms"]
        if 4 not in platforms:
            raise ValueError(f"No Direct3D11 platform (4) in {platforms}")
        platform = platforms.index(4)
        offsets = self.data["m_Offsets"][platform]
        sizes = self.data["m_CompressedLengths"][platform]
        lengths = self.data["m_DecompressedLengths"][platform]
        if not offsets or not len(offsets) == len(sizes) == len(lengths):
            raise ValueError("Invalid D3D11 segment arrays")
        segments = []
        for offset, size, length in zip(offsets, sizes, lengths):
            if min(offset, size, length) < 0 or offset + size > len(compressed):
                raise ValueError("D3D11 compressed segment is outside blob")
            block = decompress(compressed[offset:offset + size], size, length)
            if len(block) != length:
                raise ValueError("D3D11 decompressed size mismatch")
            segments.append(block)
        if len(segments) == 1:
            return segments[0]

        # C# expects a single blob and Unity 2019.3+ 12-byte entries.
        # Preserve indices and bytes; only relocate entry offsets/segments.
        table = segments[0]
        if len(table) < 4:
            raise ValueError("Truncated program table")
        count, = struct.unpack_from("<i", table)
        table_end = 4 + 12 * count
        if count < 0 or table_end > len(table):
            raise ValueError("Invalid program count/table size")
        bases = []
        total = 0
        for segment in segments:
            bases.append(total)
            total += len(segment)
        if total > 0x7fffffff:
            raise ValueError("Flattened blob exceeds signed 32-bit offset range")
        output = bytearray(b"".join(segments))
        for i in range(count):
            at = 4 + 12 * i
            offset, length, segment = struct.unpack_from("<iii", table, at)
            if (min(offset, length, segment) < 0 or segment >= len(segments)
                    or offset + length > len(segments[segment])
                    or (segment == 0 and length and offset < table_end)):
                raise ValueError(f"Invalid subprogram {i}: {offset}, {length}, {segment}")
            struct.pack_into("<iii", output, at, bases[segment] + offset, length, 0)
        print(f"Flattened {len(segments)} D3D11 segments; {count} subprograms; {total} bytes")
        return bytes(output)
