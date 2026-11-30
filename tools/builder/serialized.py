"""Read and write Unity 5.3 serialized files (format 15, no type trees), as the player loads them.

The builder starts from the game's own data files, which Unity 5.3.6p5 wrote for Windows, and writes them
again for the PS Vita: the same objects, with the platform's changes (docs/builder.md). A file is kept as
its parts: the header fields, the type table, the objects (path ID, class, raw bytes), the script types and
the external files. write() lays them out as Unity does: big-endian header, little-endian metadata, the
data from an offset aligned to 16 (at least 4096 bytes in, as Unity's own files), each object aligned to 8.

    sf = SerializedFile.read(path)
    sf.objects[path_id].data = new_bytes
    sf.platform = PSP2
    sf.write(out_path)

read() then write() of an unchanged file gives the same bytes (check_serialized.py checks the game's files).
"""

import struct
from dataclasses import dataclass, field
from pathlib import Path

PSP2 = 30  # BuildTarget.PSP2
STANDALONE_WINDOWS64 = 19


class Reader:
    def __init__(self, data: bytes, at=0):
        self.data, self.at = data, at

    def unpack(self, fmt):
        values = struct.unpack_from('<' + fmt, self.data, self.at)
        self.at += struct.calcsize('<' + fmt)
        return values if len(values) > 1 else values[0]

    def cstring(self):
        end = self.data.index(b'\0', self.at)
        value = self.data[self.at : end].decode('utf-8')
        self.at = end + 1
        return value

    def raw(self, n):
        value = self.data[self.at : self.at + n]
        self.at += n
        return value

    def align(self, n=4):
        self.at = (self.at + n - 1) // n * n


class Writer:
    def __init__(self):
        self.parts = []
        self.size = 0

    def pack(self, fmt, *values):
        self.put(struct.pack('<' + fmt, *values))

    def put(self, data: bytes):
        self.parts.append(data)
        self.size += len(data)

    def cstring(self, text: str):
        self.put(text.encode('utf-8') + b'\0')

    def align(self, n=4):
        pad = -self.size % n
        if pad:
            self.put(b'\0' * pad)

    def bytes(self):
        return b''.join(self.parts)


@dataclass
class SerializedType:
    class_id: int  # negative for a MonoBehaviour's script type (format < 16)
    script_id: bytes | None  # 16 bytes, scripts only
    old_type_hash: bytes  # 16 bytes


@dataclass
class Object:
    path_id: int
    type_id: int  # the SerializedType's class_id (format < 16)
    class_id: int  # the Unity class (114 for every MonoBehaviour)
    script_type_index: int  # -1 for no script
    stripped: int
    data: bytes


@dataclass
class External:
    temp_empty: str
    guid: bytes
    type: int
    path: str


@dataclass
class ScriptType:
    file_index: int
    path_id: int


@dataclass
class SerializedFile:
    version: int
    unity_version: str
    platform: int
    types: list
    objects: dict  # {path ID: Object}, in the file's order
    script_types: list
    externals: list
    user_information: str
    name: str = ''
    data_alignment: int = 16
    first_object_offset: int = 4096  # Unity puts the data at least this far in
    trailing: bytes = b''  # bytes after the last object, if any
    reserved: bytes = b'\0\0\0'
    layout: dict = field(default_factory=dict)  # what read() saw, for the round-trip check
    data_order: list = field(default_factory=list)  # path IDs in the order of their data (Unity's table order differs)

    # ------------------------------------------------------------------ read

    @classmethod
    def read(cls, path, data: bytes | None = None):
        data = Path(path).read_bytes() if data is None else data
        metadata_size, file_size, version, data_offset = struct.unpack_from('>IIII', data, 0)
        endian, reserved = data[16], data[17:20]
        if version != 15 or endian != 0:
            raise ValueError(f'{path}: format {version}, endianness {endian}; the builder reads 5.3 files (15, little)')
        if file_size != len(data):
            raise ValueError(f'{path}: header says {file_size} bytes, file has {len(data)}')
        r = Reader(data, 20)
        unity_version = r.cstring()
        platform = r.unpack('i')
        if r.unpack('B'):
            raise ValueError(f'{path}: has type trees; the player files the builder reads have none')
        types = []
        for _ in range(r.unpack('i')):
            class_id = r.unpack('i')
            script_id = r.raw(16) if class_id < 0 else None
            types.append(SerializedType(class_id, script_id, r.raw(16)))
        objects = {}
        offsets = []
        for _ in range(r.unpack('i')):
            r.align(4)
            path_id, start, size, type_id, class_id, script_index, stripped = r.unpack('qIIiHhB')
            body = data[data_offset + start : data_offset + start + size]
            objects[path_id] = Object(path_id, type_id, class_id, script_index, stripped, body)
            offsets.append((start, size))
        script_types = []
        for _ in range(r.unpack('i')):
            file_index = r.unpack('i')
            r.align(4)
            script_types.append(ScriptType(file_index, r.unpack('q')))
        externals = []
        for _ in range(r.unpack('i')):
            temp = r.cstring()
            guid = r.raw(16)
            kind = r.unpack('i')
            externals.append(External(temp, guid, kind, r.cstring()))
        user_information = r.cstring()
        if r.at - 20 != metadata_size:
            raise ValueError(f'{path}: metadata is {metadata_size} bytes, read {r.at - 20}')
        end = max((s + n for s, n in offsets), default=0)
        sf = cls(
            version,
            unity_version,
            platform,
            types,
            objects,
            script_types,
            externals,
            user_information,
            name=Path(path).name,
            trailing=data[data_offset + end :],
            reserved=reserved,
        )
        sf.layout = {'data_offset': data_offset, 'offsets': offsets}
        sf.data_order = [pid for _, pid in sorted(zip(offsets, objects, strict=True))]
        sf.first_object_offset = data_offset
        return sf

    # ------------------------------------------------------------------ write

    def metadata(self):
        w = Writer()
        w.cstring(self.unity_version)
        w.pack('i', self.platform)
        w.pack('B', 0)
        w.pack('i', len(self.types))
        for t in self.types:
            w.pack('i', t.class_id)
            if t.class_id < 0:
                w.put(t.script_id)
            w.put(t.old_type_hash)
        return w

    def write_bytes(self):
        """The file's bytes. Objects are laid out in order, each aligned to 8, as Unity writes them."""
        objects = list(self.objects.values())
        known = [pid for pid in self.data_order if pid in self.objects]
        placed = set(known)
        order = known + [o.path_id for o in objects if o.path_id not in placed]
        start_of, at = {}, 0
        for pid in order:
            at = (at + 7) // 8 * 8
            start_of[pid] = at
            at += len(self.objects[pid].data)
        offsets = [start_of[o.path_id] for o in objects]
        w = self.metadata()
        # the header is 20 bytes; the object table is aligned relative to the file start
        base = 20
        w.pack('i', len(objects))
        for o, start in zip(objects, offsets, strict=True):
            pad = -(base + w.size) % 4
            if pad:
                w.put(b'\0' * pad)
            w.pack('qIIiHhB', o.path_id, start, len(o.data), o.type_id, o.class_id, o.script_type_index, o.stripped)
        w.pack('i', len(self.script_types))
        for s in self.script_types:
            w.pack('i', s.file_index)
            pad = -(base + w.size) % 4
            if pad:
                w.put(b'\0' * pad)
            w.pack('q', s.path_id)
        w.pack('i', len(self.externals))
        for e in self.externals:
            w.cstring(e.temp_empty)
            w.put(e.guid)
            w.pack('i', e.type)
            w.cstring(e.path)
        w.cstring(self.user_information)
        metadata = w.bytes()
        data_offset = base + len(metadata)
        data_offset = max(
            (data_offset + self.data_alignment - 1) // self.data_alignment * self.data_alignment,
            self.first_object_offset if self.first_object_offset >= data_offset else 0,
        )
        body = bytearray()
        for pid in order:
            body.extend(b'\0' * (start_of[pid] - len(body)))
            body.extend(self.objects[pid].data)
        body.extend(self.trailing)
        size = data_offset + len(body)
        header = struct.pack('>IIII', len(metadata), size, self.version, data_offset) + b'\0' + self.reserved
        return header + metadata + b'\0' * (data_offset - base - len(metadata)) + bytes(body)

    def write(self, path):
        Path(path).write_bytes(self.write_bytes())

    # ------------------------------------------------------------------ helpers

    def external_index(self, path: str, add=True):
        """The fileID (1-based) of an external file by its path, added when missing."""
        for i, e in enumerate(self.externals):
            if e.path == path:
                return i + 1
        if not add:
            return None
        self.externals.append(External('', b'\0' * 16, 0, path))
        return len(self.externals)

    def file_name(self, file_id: int):
        """The file a PPtr's fileID names: '' for this file."""
        return '' if file_id == 0 else self.externals[file_id - 1].path

    def by_class(self, class_id: int):
        return [o for o in self.objects.values() if o.class_id == class_id]
