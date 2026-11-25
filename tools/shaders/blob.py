"""Unity 5.3's m_SubProgramBlob: the compiled programs of a serialized shader, with their keywords and
binding records.

The blob is LZ4-compressed (decompressedSize). Decompressed, it holds a count, then an (offset, length) pair
per program, and the programs. A program entry (version 201509030 for 5.3) is:

    version, program type (ShaderGpuProgramType), ALU, TEX and flow statistics: five int32;
    keywords: count, then strings (int32 length, bytes, aligned to 4);
    the program's bytecode: int32 length, bytes, aligned;
    the vertex channels: source map int32, count, then (source, target) int32 pairs;
    the parameter groups: count; each group a name string, its used size, a parameter count, then per
        parameter: name, type (0 float, 1 int, 2 bool), rows, columns, is-matrix, array size, index;
        the first group (named after nothing) is the plain constants, the others constant buffers;
    the resource bindings: count; each a name, type (0 texture, 1 constant buffer, 2 buffer), index,
        and one more int (a texture's sampler index).

Unity 5.5 moved the binding records out of the blob into the parsed form; 5.3 keeps them here, and
keeps the ShaderLab structure as text in m_Script.
"""

import struct
from dataclasses import dataclass, field

import lz4.block


@dataclass
class Parameter:
    name: str
    type: int  # 0 float, 1 int, 2 bool
    rows: int
    columns: int
    matrix: bool
    array: int  # 0 or 1 for a single value
    index: int


@dataclass
class Resource:
    name: str
    type: int  # 0 texture, 1 constant buffer, 2 buffer
    index: int
    extra: int


@dataclass
class SubProgram:
    version: int
    type: int
    keywords: frozenset
    code: bytes
    channels: list
    groups: dict = field(default_factory=dict)  # {group name ('' for plain constants): [Parameter]}
    resources: list = field(default_factory=list)


class Reader:
    def __init__(self, data, at=0):
        self.data, self.at = data, at

    def int(self):
        (value,) = struct.unpack_from('<i', self.data, self.at)
        self.at += 4
        return value

    def bytes(self):
        length = self.int()
        value = self.data[self.at : self.at + length]
        self.at = (self.at + length + 3) & ~3
        return value

    def string(self):
        return self.bytes().decode()


def decompress(shader):
    blob = bytes(shader['m_SubProgramBlob'])
    return lz4.block.decompress(blob, uncompressed_size=shader['decompressedSize'])


def subprograms(shader):
    """[SubProgram] of a serialized shader's blob, by GpuProgramIndex."""
    data = decompress(shader)
    (count,) = struct.unpack_from('<I', data, 0)
    found = []
    for entry in range(count):
        offset, length = struct.unpack_from('<II', data, 4 + 8 * entry)
        r = Reader(data, offset)
        version, kind = r.int(), r.int()
        r.at += 12  # statistics
        keywords = frozenset(r.string() for _ in range(r.int()))
        code = r.bytes()
        r.int()  # source map
        channels = [(r.int(), r.int()) for _ in range(r.int())]
        program = SubProgram(version, kind, keywords, code, channels)
        for _ in range(r.int()):
            name, _used = r.string(), r.int()
            program.groups[name] = [
                Parameter(r.string(), r.int(), r.int(), r.int(), bool(r.int()), r.int(), r.int())
                for _ in range(r.int())
            ]
        for _ in range(r.int()):
            program.resources.append(Resource(r.string(), r.int(), r.int(), r.int()))
        if r.at != offset + length:
            raise ValueError(f'blob entry {entry}: read {r.at - offset} of {length} bytes')
        found.append(program)
    return found
