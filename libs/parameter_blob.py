# Modified for Project Frankenstein: recovery patch 02A.
"""Read the parameter-record layout observed in Unity 2021.3 D3D11 blobs.
Unknown layouts are rejected, not interpreted as GPU programs.  Buffer layouts
are preserved for diagnostics; the HLSL backend currently uses texture bindings.
"""
import re
import struct


class ParameterFormatError(ValueError):
    pass


class Reader:
    def __init__(self, data):
        self.data = memoryview(data)
        self.pos = 0

    def ints(self, n=1):
        if self.pos + n * 4 > len(self.data):
            raise ParameterFormatError('truncated integer fields')
        values = struct.unpack_from('<' + 'i' * n, self.data, self.pos)
        self.pos += n * 4
        return values

    def integer(self):
        return self.ints()[0]

    def count(self):
        n = self.integer()
        if not 0 <= n <= 65536:
            raise ParameterFormatError(f'invalid count {n}')
        return n

    def name(self):
        n = self.count()
        end = self.pos + ((n + 3) & ~3)
        if end > len(self.data):
            raise ParameterFormatError('truncated name')
        try:
            name = bytes(self.data[self.pos:self.pos + n]).decode('ascii')
        except UnicodeDecodeError as exc:
            raise ParameterFormatError('non-ASCII name') from exc
        if any(not 32 <= ord(ch) < 127 for ch in name):
            raise ParameterFormatError('non-printable name')
        self.pos = end
        return name


def read_variable(r):
    name = r.name()
    typ, rows, columns, matrix, array, offset = r.ints(6)
    if not (0 <= rows <= 4 and 0 <= columns <= 4 and matrix in (0, 1)
            and array >= 0 and offset >= 0):
        raise ParameterFormatError(f'invalid variable layout for {name}')
    return dict(name=name, serializedType=typ, rows=rows, columns=columns,
                isMatrix=bool(matrix), arraySize=array, offset=offset)


def parse_parameter_record(data):
    r = Reader(data)
    if r.integer() != 202012090:
        raise ParameterFormatError('unsupported parameter version')
    buffers = []
    for _ in range(r.count()):
        name, size = r.name(), r.count()
        variables = [read_variable(r) for _ in range(r.count())]
        if any(v['offset'] > size for v in variables):
            raise ParameterFormatError(f'variable outside buffer {name}')
        structures = []
        for _ in range(r.count()):
            struct_name = r.name()
            offset, array_size, stride = r.ints(3)
            if min(offset, array_size, stride) < 0:
                raise ParameterFormatError('invalid structure layout')
            structures.append(dict(name=struct_name, offset=offset,
                                   arraySize=array_size, stride=stride,
                                   variables=[read_variable(r) for _ in range(r.count())]))
        buffers.append(dict(name=name, size=size, variables=variables, structures=structures))
    textures, bindings, resource_buffers = [], [], []
    for _ in range(r.count()):
        name = r.name()
        kind, slot, extra = r.ints(3)
        if slot < 0:
            raise ParameterFormatError('negative resource slot')
        if kind == 0:
            dimension = r.integer()
            textures.append(dict(name=name, slot=slot, samplerSlot=extra, dimension=dimension))
        elif kind == 1:
            bindings.append(dict(name=name, slot=slot, extra=extra))
        elif kind == 2:
            if extra != 1 or not valid_name(name):
                raise ParameterFormatError('unsupported resource buffer binding')
            resource_buffers.append(dict(name=name, slot=slot))
        else:
            raise ParameterFormatError(f'unsupported resource kind {kind}')
    if r.pos != len(data):
        raise ParameterFormatError(f'unparsed record tail ({len(data)-r.pos} bytes)')
    slots = [x['slot'] for x in textures + resource_buffers]
    if len(slots) != len(set(slots)) and resource_buffers:
        raise ParameterFormatError('conflicting SRV slots')
    result = dict(textures=textures, constantBuffers=buffers, constantBufferBindings=bindings)
    if resource_buffers:
        result['resourceBuffers'] = resource_buffers
    return result


def blob_entry(blob, index):
    if len(blob) < 4:
        raise ParameterFormatError('missing program table')
    count, = struct.unpack_from('<i', blob)
    if not 0 <= index < count or 4 + 12 * count > len(blob):
        raise ParameterFormatError('invalid program index/table')
    offset, size, segment = struct.unpack_from('<iii', blob, 4 + index * 12)
    if segment != 0 or offset < 4 + count * 12 or size < 0 or offset + size > len(blob):
        raise ParameterFormatError('invalid flattened program entry')
    return memoryview(blob)[offset:offset+size]


def valid_name(name):
    return isinstance(name, str) and re.fullmatch(r'[A-Za-z_][A-Za-z_0-9]*', name) is not None


def common_cbuffer_bindings(common, names):
    """Preserve explicit scalar cbuffer bindings, including name-only layouts.

    Never infer a slot from definition order. Ambiguous names/slots and
    unsupported array bindings are excluded, not silently reassigned.
    """
    candidates = []
    for b in common.get('m_ConstantBufferBindings', []) or []:
        name, slot = names.get(b.get('m_NameIndex')), b.get('m_Index')
        if type(slot) is int and 0 <= slot < 14:
            candidates.append((name, slot, b.get('m_ArraySize', 1)))
    result = []
    for name, slot, count in candidates:
        if not (name == '$Globals' or valid_name(name)) or type(count) is not int or count != 1:
            continue
        if any(other_slot == slot and (other_name != name or other_count != 1)
               or other_name == name and other_slot != slot
               for other_name, other_slot, other_count in candidates):
            continue
        entry = dict(name=name, slot=slot)
        if entry not in result:
            result.append(entry)
    return sorted(result, key=lambda x: x['slot'])


def attach_parameter_metadata(raw, metadata, blob):
    """Associate records only with matching DX11 program indices in the selected blob.

    Store shared records once and preserve each pass's stage/program association.
    Old exports with no supported records can still contribute explicit common
    texture parameters. No guesses based on material property order are made.
    """
    records, failures = {}, {}
    parsed = raw.get('m_ParsedForm', raw)
    refs = 0
    for source_ss, dest_ss in zip(parsed.get('m_SubShaders', []), metadata['subShaders']):
        for source_pass, dest_pass in zip(source_ss.get('m_Passes', []), dest_ss['passes']):
            names = {v: k for k, v in (source_pass.get('m_NameIndices') or {}).items()}
            pass_maps = {}
            common_cb_maps = {}
            for stage in ('Vertex','Fragment','Geometry','Hull','Domain'):
                prog = source_pass.get('m_Prog' + stage) or {}
                common = []
                common_cb = common_cbuffer_bindings(prog.get('m_CommonParameters') or {}, names)
                for t in (prog.get('m_CommonParameters') or {}).get('m_TextureParams', []) or []:
                    name, slot = names.get(t.get('m_NameIndex')), t.get('m_Index')
                    if valid_name(name) and type(slot) is int and slot >= 0:
                        common.append(dict(name=name, slot=slot, samplerSlot=t.get('m_SamplerIndex',-1)))
                # Read-only buffer names occupy t-registers but are not textures.
                # No sampler inference, no UAV inference, no array expansion.
                buffer_candidates = {}
                for b in (prog.get('m_CommonParameters') or {}).get('m_BufferParams', []) or []:
                    name, slot = names.get(b.get('m_NameIndex')), b.get('m_Index')
                    if valid_name(name) and type(slot) is int and slot >= 0 and b.get('m_ArraySize', 1) == 1:
                        buffer_candidates.setdefault(slot, set()).add(name)
                common_buffers = [dict(name=next(iter(values)), slot=slot)
                                  for slot, values in sorted(buffer_candidates.items()) if len(values) == 1]
                subgroups = prog.get('m_PlayerSubPrograms') or []
                paramgroups = prog.get('m_ParameterBlobIndices') or []
                if not any(subgroups):
                    subgroups = [prog.get('m_SubPrograms') or []]
                    paramgroups = []
                stage_map = {}
                for gi, group in enumerate(subgroups):
                    if not isinstance(group, list):
                        continue
                    params = paramgroups[gi] if gi < len(paramgroups) else []
                    aligned = isinstance(params,list) and len(group) == len(params)
                    for j, sub in enumerate(group):
                        if not isinstance(sub, dict):
                            continue
                        i, typ = sub.get('m_BlobIndex'), sub.get('m_GpuProgramType')
                        if type(i) is not int or typ not in range(13,23):
                            continue
                        try:
                            gpu = blob_entry(blob,i)
                            if len(gpu) < 8 or struct.unpack_from('<i',gpu,4)[0] != typ:
                                continue
                        except ParameterFormatError:
                            continue
                        pid = params[j] if aligned else None
                        if type(pid) is int and pid >= 0 and pid not in records and pid not in failures:
                            try:
                                records[pid] = parse_parameter_record(blob_entry(blob,pid))
                            except ParameterFormatError as exc:
                                failures[pid] = str(exc)
                        # Merge common and per-program names by explicit slot,
                        # preferring the per-program record if both are present.
                        local = records.get(pid, {}) if type(pid) is int else {}
                        bindings = {t['slot']: t for t in common}
                        bindings.update({t['slot']: t for t in local.get('textures',[]) if valid_name(t['name'])})
                        local_buffers = {b['slot']: b for b in local.get('resourceBuffers', [])}
                        # Per-program SRV bindings override common bindings in the same slot.
                        for slot in local_buffers:
                            bindings.pop(slot, None)
                        merged_buffers = {b['slot']: b for b in common_buffers if b['slot'] not in bindings}
                        merged_buffers.update(local_buffers)
                        entry = dict(parameterIndex=pid if type(pid) is int and pid in records else None,
                                     textures=list(bindings.values()),
                                     buffers=list(merged_buffers.values()))
                        key = str(i)
                        if key in stage_map and stage_map[key] != entry:
                            # Ambiguous program binding: omit rather than choose arbitrarily.
                            stage_map[key] = None
                        else:
                            stage_map[key] = entry
                stage_map = {k:v for k,v in stage_map.items() if v is not None}
                if stage_map:
                    pass_maps[stage] = stage_map
                    refs += len(stage_map)
                    if common_cb:
                        common_cb_maps[stage] = common_cb
            dest_pass['programBindings'] = pass_maps
            if common_cb_maps:
                dest_pass['commonConstantBufferBindings'] = common_cb_maps
            else:
                dest_pass.pop('commonConstantBufferBindings', None)
    metadata['parameterRecords'] = records
    metadata['parameterRecordFailures'] = failures
    return len(records), len(failures), refs
