"""An index of the game's shipped data for the memory budget: every object's type and size, the details of
textures, sprites, audio clips, meshes and materials, each scene's preload list and the Resources table.

Read-only on the game folder. The index is cached in work/budget/index.pkl, keyed by the data files' names,
sizes and dates.
"""

from __future__ import annotations

import hashlib
import os
import pickle
import sys
from dataclasses import dataclass, field
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))  # tools/: paths.py
import paths

WORK = paths.WORK / 'budget'
DEFAULT_GAME = Path(r'C:\Program Files (x86)\Steam\steamapps\common\Mother Russia Bleeds')
DATA_NAME = 'Mother Russia Bleeds_Data'
SCENES = 49
INDEX_VERSION = 6

# A reference: (file name, path ID). File names are lower case, as in the externals tables.
Ref = tuple[str, int]


@dataclass
class Texture:
    name: str
    width: int
    height: int
    format: int  # TextureFormat: 3 RGB24, 4 RGBA32, 5 ARGB32, 10 DXT1, 12 DXT5, ...
    mips: int
    filter: int  # 0 point, 1 bilinear, 2 trilinear
    wrap: int
    readable: bool
    size: int  # bytes as shipped (m_CompleteImageSize)


@dataclass
class Sprite:
    name: str
    texture: Ref | None
    rect: tuple[float, float, float, float]
    texture_rect: tuple[float, float, float, float]
    pixels_to_units: float
    vertices: int


@dataclass
class Clip:
    name: str
    channels: int
    frequency: int
    length: float
    load_type: int  # 0 decompress on load, 1 compressed in memory, 2 streaming
    compression: int  # AudioCompressionFormat: 0 PCM, 1 Vorbis, 2 ADPCM, 3 MP3, ...
    preload: bool
    size: int  # bytes of the encoded data


@dataclass
class Mesh:
    name: str
    vertices: int
    size: int  # vertex data + index buffer bytes


@dataclass
class Index:
    # every object: (file, path ID) -> (type name, serialized bytes)
    objects: dict[Ref, tuple[str, int]] = field(default_factory=dict)
    textures: dict[Ref, Texture] = field(default_factory=dict)
    sprites: dict[Ref, Sprite] = field(default_factory=dict)
    clips: dict[Ref, Clip] = field(default_factory=dict)
    meshes: dict[Ref, Mesh] = field(default_factory=dict)
    material_textures: dict[Ref, list[Ref]] = field(default_factory=dict)
    # PPtrs of other objects, for the types whose references UnityPy reads (no MonoBehaviours: no type trees)
    references: dict[Ref, list[Ref]] = field(default_factory=dict)
    # MonoBehaviours: every 4-aligned (int32 file ID, int64 path ID) in the raw data that could be a PPtr.
    # A guess (no type trees); filter by the target's existence and type (mono_references).
    mono_candidates: dict[Ref, list[Ref]] = field(default_factory=dict)
    preload: dict[int, list[Ref]] = field(default_factory=dict)  # scene index -> PreloadData m_Assets
    scene_names: list[str] = field(default_factory=list)
    resources: dict[str, list[Ref]] = field(default_factory=dict)  # Resources path -> objects
    resource_dependencies: dict[Ref, list[Ref]] = field(default_factory=dict)


def data_dir(game: Path | None = None) -> Path:
    import paths

    game = Path(game or paths.find_game()[0] or DEFAULT_GAME)
    player = paths.game_player(game) or game  # GOG's windows_x64, or the folder itself
    return player / DATA_NAME


def data_files(data: Path) -> list[str]:
    names = ['globalgamemanagers', 'globalgamemanagers.assets', 'resources.assets']
    names += [f'level{i}' for i in range(SCENES)]
    names += [f'sharedassets{i}.assets' for i in range(SCENES)]
    return [n for n in names if (data / n).is_file()]


def fingerprint(data: Path) -> str:
    h = hashlib.sha1(str(INDEX_VERSION).encode())
    for name in sorted(os.listdir(data)):
        p = data / name
        if p.is_file():
            st = p.stat()
            h.update(f'{name}|{st.st_size}|{int(st.st_mtime)}\n'.encode())
    return h.hexdigest()


def _rect(r):
    return (r['x'], r['y'], r['width'], r['height'])


def _pptrs(value, out):
    """Every PPtr in a type tree dict."""
    if isinstance(value, dict):
        if 'm_FileID' in value and 'm_PathID' in value and len(value) == 2:
            if value['m_PathID']:
                out.append((value['m_FileID'], value['m_PathID']))
            return
        for v in value.values():
            _pptrs(v, out)
    elif isinstance(value, (list, tuple)):
        for v in value:
            _pptrs(v, out)


# Types whose references matter for the closure check and whose trees UnityPy reads without trouble.
REFERENCE_TYPES = {
    'Material', 'Sprite', 'GameObject', 'SpriteRenderer', 'ParticleSystemRenderer', 'MeshRenderer',
    'MeshFilter', 'Animator', 'AnimatorController', 'AnimatorOverrideController', 'AnimationClip', 'AudioSource',
    'Font', 'CanvasRenderer', 'Prefab', 'Transform', 'RectTransform', 'TrailRenderer', 'LineRenderer',
}


def _raw_pptrs(raw: bytes, own: str, externals: list[str]) -> list[Ref]:
    import numpy as np

    n = (len(raw) - 12) // 4 + 1
    if n <= 0:
        return []
    words = np.frombuffer(raw[: (len(raw) // 4) * 4], dtype='<i4')
    fid = words[: n]
    lo = words[1 : n + 1].astype(np.int64) & 0xFFFFFFFF
    hi = words[2 : n + 2]
    ok = (fid >= 0) & (fid <= len(externals)) & (hi == 0) & (lo > 0) & (lo < 1 << 24)
    return [(own if f == 0 else externals[f - 1], int(p)) for f, p in zip(fid[ok], lo[ok], strict=True)]


# What a MonoBehaviour field can point at, for the guess above.
MONO_TARGETS = {
    'Texture2D', 'Sprite', 'AudioClip', 'Material', 'GameObject', 'AnimationClip', 'AnimatorController',
    'AnimatorOverrideController', 'Font', 'MonoBehaviour', 'AudioMixerController', 'AudioMixerGroupController',
    'AudioMixerSnapshotController', 'Shader', 'TextAsset', 'Mesh', 'RuntimeAnimatorController',
}


def mono_references(index: Index, key: Ref) -> list[Ref]:
    out = []
    for r in index.mono_candidates.get(key, ()):
        t = index.objects.get(r)
        if t and t[0] in MONO_TARGETS and r != key:
            out.append(r)
    return out


def references_of(index: Index, key: Ref) -> list[Ref]:
    return index.references.get(key, []) + mono_references(index, key) + index.resource_dependencies.get(key, [])


def closure(index: Index, start) -> set[Ref]:
    seen = set(start)
    stack = list(seen)
    while stack:
        for r in references_of(index, stack.pop()):
            if r not in seen:
                seen.add(r)
                stack.append(r)
    return seen


def build_index(data: Path) -> Index:
    import UnityPy

    index = Index()
    for name in data_files(data):
        env = UnityPy.load(str(data / name))
        (sf,) = env.files.values()
        externals = [Path(e.path).name.lower() for e in sf.externals]
        own = name.lower()

        def ref(pptr, externals=externals, own=own):
            fid, pid = (pptr['m_FileID'], pptr['m_PathID']) if isinstance(pptr, dict) else pptr
            if not pid:
                return None
            return (own if fid == 0 else externals[fid - 1], pid)

        for obj in sf.objects.values():
            t = obj.type.name
            key = (own, obj.path_id)
            index.objects[key] = (t, obj.byte_size)
            try:
                if t == 'Texture2D':
                    d = obj.read_typetree()
                    s = d['m_TextureSettings']
                    index.textures[key] = Texture(
                        d['m_Name'], d['m_Width'], d['m_Height'], d['m_TextureFormat'], d['m_MipCount'],
                        s['m_FilterMode'], s['m_WrapMode'], bool(d['m_IsReadable']), d['m_CompleteImageSize'],
                    )
                elif t == 'Sprite':
                    d = obj.read_typetree()
                    rd = d['m_RD']
                    index.sprites[key] = Sprite(
                        d['m_Name'], ref(rd['texture']), _rect(d['m_Rect']), _rect(rd['textureRect']),
                        d['m_PixelsToUnits'], len(rd.get('vertices', [])),
                    )
                elif t == 'AudioClip':
                    d = obj.read_typetree()
                    index.clips[key] = Clip(
                        d['m_Name'], d['m_Channels'], d['m_Frequency'], d['m_Length'], d['m_LoadType'],
                        d['m_CompressionFormat'], bool(d['m_PreloadAudioData']), d['m_Resource']['m_Size'],
                    )
                elif t == 'Mesh':
                    d = obj.read_typetree()
                    vd = d.get('m_VertexData', {})
                    vsize = vd.get('m_DataSize', 0)
                    vsize = len(vsize) if isinstance(vsize, (bytes, bytearray, list)) else int(vsize or 0)
                    index.meshes[key] = Mesh(d['m_Name'], vd.get('m_VertexCount', 0), vsize + len(d.get('m_IndexBuffer', [])))
                elif t == 'PreloadData' and own.startswith('sharedassets'):
                    d = obj.read_typetree()
                    scene = int(own[len('sharedassets') : -len('.assets')])
                    # The scene's references into other files; its own sharedassets file is loaded whole.
                    index.preload[scene] = [r for r in (ref(p) for p in d['m_Assets']) if r]
                elif t == 'BuildSettings':
                    index.scene_names = [Path(s).stem for s in obj.read_typetree()['scenes']]
                elif t == 'ResourceManager':
                    d = obj.read_typetree()
                    for path, pptr in d['m_Container']:
                        r = ref(pptr)
                        if r:
                            index.resources.setdefault(path, []).append(r)
                    for dep in d.get('m_DependentAssets', []):
                        r = ref(dep['m_Object'])
                        if r:
                            index.resource_dependencies[r] = [x for x in (ref(p) for p in dep['m_Dependencies']) if x]
                if t == 'Material':
                    d = obj.read_typetree()
                    texs = []
                    for _, env_ in d['m_SavedProperties']['m_TexEnvs']:
                        r = ref(env_['m_Texture'])
                        if r:
                            texs.append(r)
                    index.material_textures[key] = texs
                if t == 'MonoBehaviour':
                    index.mono_candidates[key] = _raw_pptrs(obj.get_raw_data(), own, externals)
                if t in REFERENCE_TYPES:
                    found = []
                    _pptrs(obj.read_typetree(), found)
                    index.references[key] = [r for r in (ref(p) for p in found) if r]
            except Exception as e:  # noqa: BLE001 - count what UnityPy can't read, don't stop
                print(f'  {name} {obj.path_id} {t}: {type(e).__name__}: {e}', file=sys.stderr)
        print(f'  indexed {name}', file=sys.stderr)
    return index


def load_index(game: Path | None = None) -> Index:
    data = data_dir(game)
    if not data.is_dir():
        sys.exit(f'no game data at {data} (set MRB_GAME)')
    WORK.mkdir(parents=True, exist_ok=True)
    cache = WORK / 'index.pkl'
    key = fingerprint(data)
    if cache.is_file():
        with cache.open('rb') as f:
            stored_key, index = pickle.load(f)  # noqa: S301 - our own cache
        if stored_key == key:
            return index
    print('indexing the game data (a few minutes)...', file=sys.stderr)
    index = build_index(data)
    with cache.open('wb') as f:
        pickle.dump((key, index), f)
    return index
