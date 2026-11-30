"""Read and write MonoBehaviours: the type tree of a script's serialized fields, from its assembly.

typemodel/Program.cs (huntdown-vita's, adapted to 5.3) reads the assemblies with Mono.Cecil and writes, per class,
the fields Unity's serializer writes; release_tree() turns that into the release type tree, after the
MonoBehaviour's own fields (m_GameObject, m_Enabled, m_Script, m_Name), and objects.read / write use it. The
generator is built once with the pipeline's .NET 8 SDK (tools/external/dotnet) into work/builder/typemodel.

    scripts = Scripts(managed_folder)
    tree = scripts.tree('Assembly-CSharp.dll', 'GameManager')
    value = objects.read(114, data, tree)

check_monobehaviours.py reads every MonoBehaviour of the game and checks that each takes its object's bytes.
"""

from __future__ import annotations

import hashlib
import json
import os
import subprocess
from pathlib import Path

import paths
from pipeline import progress
from pipeline.common import CECIL
from UnityPy.helpers.TypeTreeNode import TypeTreeNode

from builder import objects

SOURCE = Path(__file__).resolve().parent / 'typemodel'
DOTNET = paths.EXTERNAL / 'dotnet' / 'dotnet.exe'
BUILD = paths.WORK / 'builder' / 'typemodel'
ALIGN = 0x4000
SUB4 = {'bool', 'UInt8', 'SInt8', 'short', 'SInt16', 'unsigned short', 'UInt16', 'char'}

# Engine types' serialized layouts in a 5.3 player: (type, name) leaves, or nested lists.
F = 'float'
ENGINE = {
    'UnityEngine.Vector2': ('Vector2f', [(F, 'x'), (F, 'y')]),
    'UnityEngine.Vector3': ('Vector3f', [(F, 'x'), (F, 'y'), (F, 'z')]),
    'UnityEngine.Vector4': ('Vector4f', [(F, 'x'), (F, 'y'), (F, 'z'), (F, 'w')]),
    'UnityEngine.Quaternion': ('Quaternionf', [(F, 'x'), (F, 'y'), (F, 'z'), (F, 'w')]),
    'UnityEngine.Color': ('ColorRGBA', [(F, 'r'), (F, 'g'), (F, 'b'), (F, 'a')]),
    'UnityEngine.Color32': ('ColorRGBA', [('unsigned int', 'rgba')]),
    'UnityEngine.Rect': ('Rectf', [(F, 'x'), (F, 'y'), (F, 'width'), (F, 'height')]),
    'UnityEngine.Bounds': ('AABB', [('Vector3f', 'm_Center', [(F, 'x'), (F, 'y'), (F, 'z')]),
                                    ('Vector3f', 'm_Extent', [(F, 'x'), (F, 'y'), (F, 'z')])]),
    'UnityEngine.Matrix4x4': ('Matrix4x4f', [(F, f'e{r}{c}') for r in range(4) for c in range(4)]),
    'UnityEngine.RectOffset': ('RectOffset', [('int', 'm_Left'), ('int', 'm_Right'), ('int', 'm_Top'),
                                              ('int', 'm_Bottom')]),
}  # fmt: skip


def generator():
    digest = hashlib.sha256(b''.join((SOURCE / n).read_bytes() for n in ('Program.cs', 'Gen.csproj'))).hexdigest()
    dll, stamp = BUILD / 'bin' / 'TypeModelGen.dll', BUILD / 'stamp'
    if dll.exists() and stamp.exists() and stamp.read_text() == digest:
        return dll
    BUILD.mkdir(parents=True, exist_ok=True)
    command = [
        DOTNET,
        'build',
        '-c',
        'Release',
        '--disable-build-servers',
        '-o',
        BUILD / 'bin',
        f'-p:BaseIntermediateOutputPath={BUILD / "obj"}/',
        f'-p:CecilPath={CECIL}',
        SOURCE / 'Gen.csproj',
    ]
    env = {
        **os.environ,
        'DOTNET_ROOT': str(DOTNET.parent),
        'DOTNET_CLI_TELEMETRY_OPTOUT': '1',
        'DOTNET_NOLOGO': '1',
        'DOTNET_SKIP_FIRST_TIME_EXPERIENCE': '1',
    }
    code = progress.run(
        'Building the script field reader (TypeModelGen)',
        [str(c) for c in command],
        BUILD / 'build.log',
        env=env,
        check=True,
    )
    if code:
        raise RuntimeError(f'TypeModelGen did not build; see {BUILD / "build.log"}')
    stamp.write_text(digest)
    return dll


def models(managed: Path, classes):
    """{(assembly file, full class name): entry} for classes, read from the assemblies in managed."""
    BUILD.mkdir(parents=True, exist_ok=True)
    key = hashlib.sha1(repr((str(managed), sorted(set(classes)))).encode()).hexdigest()[:12]
    requests, output = BUILD / f'requests-{key}.json', BUILD / f'models-{key}.json'
    requests.write_text(json.dumps([{'assembly': a, 'fullname': f} for a, f in sorted(set(classes))]), encoding='utf-8')
    dll = generator()
    env = {**os.environ, 'DOTNET_ROOT': str(DOTNET.parent)}
    r = subprocess.run(
        [str(DOTNET), str(dll), str(managed), str(requests), str(output)],
        capture_output=True,
        text=True,
        errors='replace',
        env=env,
        check=False,
    )
    if r.returncode:
        raise RuntimeError('TypeModelGen failed:\n' + '\n'.join((r.stdout + r.stderr).splitlines()[-30:]))
    return {(e['assembly'], e['fullname']): e for e in json.loads(output.read_text(encoding='utf-8'))}


class Builder:
    """Script fields as the player reads them. A 1- or 2-byte field is padded to 4 bytes after it."""

    def __init__(self):
        self.out = []

    def add(self, level, typ, name, size, meta=0, version=1):
        self.out.append(
            {
                'm_Level': level,
                'm_Type': typ,
                'm_Name': name,
                'm_ByteSize': size,
                'm_Version': version,
                'm_MetaFlag': meta,
            }
        )

    def copy(self, node, level):
        self.add(level, node.m_Type, node.m_Name, node.m_ByteSize, node.m_MetaFlag or 0, node.m_Version)
        for c in node.m_Children:
            self.copy(c, level + 1)

    def leaves(self, items, level):
        for item in items:
            if len(item) == 3:
                self.add(level, item[0], item[1], -1)
                self.leaves(item[2], level + 1)
            else:
                self.add(level, item[0], item[1], 4)

    def value(self, m, level, name, element=False):
        k = m['k']
        if k == 'prim':
            pad = m['t'] in SUB4 and m['size'] < 4 and not element
            kind = 'UInt16' if m['t'] == 'char' else m['t']
            self.add(level, kind, name, m['size'], ALIGN if pad else 0)
        elif k == 'string':
            self.add(level, 'string', name, -1, 0x8000)
            self.add(level + 1, 'Array', 'Array', -1, ALIGN | 0x8000)
            self.add(level + 2, 'int', 'size', 4)
            self.add(level + 2, 'char', 'data', 1)
        elif k == 'pptr':
            self.add(level, f'PPtr<{m["t"]}>', name, 12)
            self.add(level + 1, 'int', 'm_FileID', 4)
            self.add(level + 1, 'SInt64', 'm_PathID', 8)
        elif k == 'bitfield':
            self.add(level, 'BitField', name, 4, 0, 2)
            self.add(level + 1, 'unsigned int', 'm_Bits', 4)
        elif k == 'curve':
            self.add(level, 'AnimationCurve', name, -1)
            self.add(level + 1, 'vector', 'm_Curve', -1, 0x8000)
            self.add(level + 2, 'Array', 'Array', -1, ALIGN | 0x8000)
            self.add(level + 3, 'int', 'size', 4)
            self.add(level + 3, 'Keyframe', 'data', 16)
            for n in ('time', 'value', 'inSlope', 'outSlope'):
                self.add(level + 4, 'float', n, 4)
            for n in ('m_PreInfinity', 'm_PostInfinity', 'm_RotationOrder'):
                self.add(level + 1, 'int', n, 4)
        elif k == 'engine':
            if m['t'] == 'UnityEngine.Gradient':
                self.add(level, 'Gradient', name, -1)
                for i in range(8):
                    self.add(level + 1, 'ColorRGBA', f'key{i}', 16)
                    self.leaves([(F, 'r'), (F, 'g'), (F, 'b'), (F, 'a')], level + 2)
                for i in range(8):
                    self.add(level + 1, 'UInt16', f'ctime{i}', 2)
                for i in range(8):
                    self.add(level + 1, 'UInt16', f'atime{i}', 2)
                self.add(level + 1, 'UInt8', 'm_NumColorKeys', 1)
                self.add(level + 1, 'UInt8', 'm_NumAlphaKeys', 1, ALIGN)
                return
            if m['t'] not in ENGINE:
                raise ValueError(f'engine type {m["t"]} has no layout here')
            typ, items = ENGINE[m['t']]
            self.add(level, typ, name, -1)
            self.leaves(items, level + 1)
        elif k == 'array':
            self.add(level, 'vector', name, -1, 0x8000)
            self.add(level + 1, 'Array', 'Array', -1, ALIGN | 0x8000)
            self.add(level + 2, 'int', 'size', 4)
            self.value(m['e'], level + 2, 'data', element=True)
        elif k == 'struct':
            self.add(level, m['t'], name, -1)
            self.fields(m['fields'], level + 1)
        else:
            raise ValueError(f'unsupported field {name}: {m}')

    def fields(self, fields, level):
        for f in fields:
            if 'node' in f and serialized(f['node']):
                self.value(f['node'], level, f['n'])


def serialized(m):
    """Whether Unity writes a field of this model: of the engine's structs only those it knows (AnimatorStateInfo,
    RaycastHit, ... are skipped like any non-serializable struct)."""
    if m['k'] == 'engine':
        return m['t'] in ENGINE or m['t'] == 'UnityEngine.Gradient'
    if m['k'] == 'array':
        return serialized(m['e'])
    return True


def release_tree(model):
    """The release type tree of a MonoBehaviour with this script model (None: the base fields only)."""
    b = Builder()
    b.copy(objects.node(114), 0)
    if model:
        b.fields(model['fields'], 1)
    return TypeTreeNode.from_list(b.out)


class Scripts:
    """Field models of the classes in a Managed folder, loaded in batches."""

    def __init__(self, managed: Path):
        self.managed = Path(managed)
        self.entries = {}
        self.trees = {}

    def load(self, classes):
        want = set(classes) - set(self.entries)
        if want:
            self.entries.update(models(self.managed, want))

    def tree(self, assembly, full_name):
        key = (assembly, full_name)
        if key not in self.trees:
            self.load([key])
            entry = self.entries.get(key) or {}
            if 'error' in entry:
                raise ValueError(f'{assembly} {full_name}: {entry["error"]}')
            self.trees[key] = release_tree(entry.get('model'))
        return self.trees[key]
