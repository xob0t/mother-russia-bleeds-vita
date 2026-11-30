"""The PS Vita player's data files, made from the game's own (docs/builder.md).

Mother Russia Bleeds was built with Unity 5.3.6p5, the version the port keeps, and every built-in class serializes
the same on Windows and on the PS Vita (the same type hashes in the game's files and in the editor's PS Vita
build). So the builder takes the game's data files object for object and changes what the platform or the port's
rules change:

- the header's platform (PSP2);
- textures: the project stage's images and PS Vita import settings (the budget rules), imported as the editor does
  (textures.py), and each sprite moved onto its texture's new rect (sprites.py);
- audio: HEVAG banks made by the editor's own FSBTool (audio.py);
- shaders: the translated ShaderLab compiled for the PS Vita (shaders.py);
- scripts: the renamed assemblies in the MonoScripts, MrbCompat's scripts and RuntimeInitializeOnLoad methods
  added, MonoManager listing them;
- the project's rules: the splash videos left out, the cameras that never clear set to clear, the characters loaded
  on demand from Resources/MrbPlayers, the PS Vita Rewired maps, the bypassed mixer effects;
- the managers: PSP2 power mode, graphics API, no screen-space shadows.

    Data(out_media, development=False).build()
"""

from __future__ import annotations

import copy
import hashlib
import json
import os
import shutil
import struct
import sys
import time
from collections import defaultdict
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path

import paths
from pipeline import progress
from pipeline.common import MANAGED_PATCHED, PROJECT, RIP, SHADERS, TOOLS, log

from builder import assemblies, assetmap, audio, monobehaviour, objects, shaders, sprites, textures, unity
from builder.gamedata import GameData
from builder.serialized import PSP2, Object, ScriptType, SerializedFile

sys.path.insert(0, str(TOOLS / 'rewriter'))
sys.path.insert(0, str(TOOLS / 'shaders'))

import assembly_names
import character_assets
import rewired_assets

TEXTURE, SPRITE, AUDIO_CLIP, SHADER, MONO_SCRIPT, MONO_BEHAVIOUR = 28, 213, 83, 48, 115, 114
MOVIE_TEXTURE, CAMERA, MIXER, PRELOAD, GAME_OBJECT = 152, 20, 241, 150, 1
PLAYER_SETTINGS, BUILD_SETTINGS, GRAPHICS_SETTINGS, MONO_MANAGER, RESOURCE_MANAGER, RUNTIME_INIT = (
    129, 141, 30, 116, 147, 300)  # fmt: skip
PSP2_POWER_MODE_OFFSET = 244  # PlayerSettings.psp2PowerMode in the 5.3.6p5 release layout (the one PSP2 byte)
PSP2_GRAPHICS_APIS = [12]  # GfxDeviceRenderer PSP2 (the editor's PS Vita build)
# The effects the project's mixer rule bypasses (project.MIXER_BYPASS) and their runtime effect types in
# AudioMixerConstant.effects (from the game's mixers against the export's: Distortion 8, SFX Reverb 17, ...).
EFFECT_TYPES = {'Echo': 6, 'Flange': 7, 'Distortion': 8, 'Chorus': 12, 'SFX Reverb': 17}
CLEAR_NOTHING_SCENES = {'Level 4-4', 'Level 7-2'}
JOBS = 4


def pptrs(value, out):
    """Every PPtr (m_FileID, m_PathID) in a read object, into out."""
    if isinstance(value, dict):
        if 'm_FileID' in value and 'm_PathID' in value and len(value) == 2:
            if value['m_PathID']:
                out.append(value)
            return
        for v in value.values():
            pptrs(v, out)
    elif isinstance(value, list) or isinstance(value, tuple):
        for v in value:
            pptrs(v, out)


def persistent_calls(value):
    """The persistent calls of every UnityEvent in a read object: [{'m_Target', 'm_MethodName', ...}]."""
    found = []
    todo = [value]
    while todo:
        v = todo.pop()
        if isinstance(v, dict):
            group = v.get('m_PersistentCalls')
            if isinstance(group, dict) and isinstance(group.get('m_Calls'), list):
                found += [c for c in group['m_Calls'] if isinstance(c, dict) and 'm_Target' in c]
            todo += v.values()
        elif isinstance(v, (list, tuple)):
            todo += v
    return found


class Data:
    def __init__(
        self,
        out_media: Path,
        project: Path = PROJECT,
        managed: Path = MANAGED_PATCHED,
        shaders_dir: Path = SHADERS,
    ):
        self.out = out_media
        self.project = project
        self.managed = managed
        self.shaders_dir = shaders_dir
        self.game = GameData()
        self.files: dict[str, SerializedFile] = {}
        self.streams = defaultdict(bytearray)  # .resS name -> bytes
        self.resources = defaultdict(bytearray)  # .resource name -> bytes
        self.notes = []
        self.scripts = None
        self._read = {}
        self.ui_methods = {}  # {assembly: {type: [method]}}, ui_event_methods
        self.reference_graph = None

    # ------------------------------------------------------------------ helpers

    def file_named(self, name: str):
        """The game file an external path names ('library/unity default resources' -> 'Resources/...')."""
        if not hasattr(self, '_by_base'):
            self._by_base = {n.lower().split('/')[-1]: n for n in self.game.names}
        return self._by_base.get(name.lower().replace('\\', '/').split('/')[-1])

    def target(self, file: str, ref: dict):
        """(file, path ID) a PPtr in file points at."""
        if ref['m_FileID'] == 0:
            return file, ref['m_PathID']
        return self.file_named(self.files[file].externals[ref['m_FileID'] - 1].path), ref['m_PathID']

    def script_of(self, file: str, data: bytes):
        """(assembly, full class name) of a MonoBehaviour's script."""
        n = int.from_bytes(data[28:32], 'little')
        base = objects.read(MONO_BEHAVIOUR, data[: 32 + (n + 3) // 4 * 4], monobehaviour.release_tree(None))
        tf, pid = self.target(file, base['m_Script'])
        if tf is None or pid not in self.game.files[tf].objects:
            return None
        t = objects.read(MONO_SCRIPT, self.game.files[tf].objects[pid].data)
        return t['m_AssemblyName'], f'{t["m_Namespace"]}.{t["m_ClassName"]}' if t['m_Namespace'] else t['m_ClassName']

    def read(self, file, o):
        """An object of the game as UnityPy's dict (MonoBehaviours through their script's tree)."""
        key = (file, o.path_id)
        if key not in self._read:
            if o.class_id == MONO_BEHAVIOUR:
                script = self.script_of(file, o.data)
                tree = self.scripts.tree(*script) if script else monobehaviour.release_tree(None)
                try:
                    self._read[key] = objects.read(MONO_BEHAVIOUR, o.data, tree)
                except Exception:
                    self._read[key] = None
            elif o.class_id == PLAYER_SETTINGS:
                self._read[key] = None
            else:
                self._read[key] = objects.read(o.class_id, o.data)
        return self._read[key]

    def write_object(self, file, o, value):
        tree = None
        if o.class_id == MONO_BEHAVIOUR:
            script = self.script_of(file, o.data)
            tree = self.scripts.tree(*script)
        o.data = objects.write(o.class_id, value, tree)
        self._read[(file, o.path_id)] = value

    # ------------------------------------------------------------------ steps

    def build(self):
        started = time.time()
        self.load()
        self.textures_and_sprites()
        self.audio()
        self.shaders()
        self.movies()
        self.cameras()
        self.rewired()
        self.mixers()
        self.characters()
        self.ui_event_methods()
        self.scripts_and_managers()
        self.write()
        log(f'Data: {len(self.files)} files in {time.time() - started:.0f} s')
        return self.notes

    def load(self):
        with progress.step('Data: reading the game files', total=len(self.game.names)) as step:
            for name in self.game.names:
                step.note(name)
                sf = copy.deepcopy(self.game.files[name])
                sf.platform = PSP2
                self.files[name] = sf
                step.advance()
        self.scripts = monobehaviour.Scripts(self.game.folder / 'Managed')
        log(
            f'Data: {len(self.files)} files of {self.game.folder}, {sum(len(f.objects) for f in self.files.values())} '
            'objects'
        )

    def textures_and_sprites(self):
        amap = assetmap.load(self.game)
        textures_map = amap['textures']
        items = [
            (f, o)
            for f, sf in self.files.items()
            for o in sf.by_class(TEXTURE)
            if f != 'Resources/unity default resources'
        ]
        imported = {}
        hits = sum(1 for f, o in items if f'{f}:{o.path_id}' in textures_map)
        with progress.step(f'Textures: importing {hits} images', total=len(items), eta=True) as step:

            def one(item):
                f, o = item
                rel = textures_map.get(f'{f}:{o.path_id}')
                if rel is None:
                    return item, None
                png = self.project / rel
                return item, (rel, *textures.import_texture(png, Path(str(png) + '.meta')))

            with ThreadPoolExecutor(JOBS) as pool:
                for future in as_completed([pool.submit(one, i) for i in items]):
                    (f, o), result = future.result()
                    imported[(f, o.path_id)] = result
                    step.note(f'{f} {o.path_id}')
                    step.advance()
        kept = 0
        for f, sf in self.files.items():
            for o in sf.by_class(TEXTURE):
                if f == 'Resources/unity default resources':
                    continue
                t = self.read(f, o)
                result = imported.get((f, o.path_id))
                if result is None:  # the game's own (font textures, a built-in particle): its pixels as they are
                    kept += 1
                    data = (
                        bytes(t['image data'])
                        if t['image data']
                        else (self.game.image_data(f, t) if t['m_StreamData']['path'] else b'')
                    )
                    fields = {}
                else:
                    _, fields, data = result
                t = {**t, **{k: v for k, v in fields.items() if k in t}}
                readable = t['m_IsReadable']
                if readable or not data:
                    t['image data'] = data
                    t['m_StreamData'] = {'offset': 0, 'size': 0, 'path': ''}
                else:
                    t['image data'] = b''
                    t['m_StreamData'] = self.stream(f, data)
                t['m_ReadAllowed'] = True
                self.write_object(f, o, t)
        log(f'Textures: {len(imported) - kept} imported from the project, {kept} kept as the game has them')
        # sprites
        moved = unmatched = 0
        by_texture = defaultdict(list)
        for f, sf in self.files.items():
            for o in sf.by_class(SPRITE):
                s = self.read(f, o)
                by_texture[self.target(f, s['m_RD']['texture'])].append((f, o, s))
        with progress.step('Sprites: moving the game sprites onto the new textures', total=len(by_texture)) as step:
            for (tf, tpid), group in by_texture.items():
                step.advance()
                result = imported.get((tf, tpid))
                if result is None:
                    continue
                rel, fields, _ = result
                png = self.project / rel
                meta = Path(str(png) + '.meta')
                found = sprites.meta_sprites(meta, (fields['m_Width'], fields['m_Height']))
                if found is None:
                    unmatched += len(group)
                    continue
                entries, ppu, extrude = found
                rip_meta = Path(str(RIP / 'ExportedProject' / rel) + '.meta')
                rip = sprites.meta_sprites(rip_meta, (1, 1)) if rip_meta.exists() else None
                matched = sprites.match([s for _, _, s in group], entries, rip[0] if rip else None)
                alpha = textures.load_rgba(png)[..., 3]
                for gi, (f, o, s) in enumerate(group):
                    if gi not in matched:
                        unmatched += 1
                        continue
                    self.write_object(f, o, sprites.moved(s, matched[gi], ppu, extrude, alpha))
                    moved += 1
        log(f'Sprites: {moved} moved onto their textures, {unmatched} without a .meta entry (kept)')
        if unmatched:
            self.notes.append(f'{unmatched} sprites kept as the game has them (no .meta entry)')

    def stream(self, file, data):
        name = Path(file).name + '.resS'
        buf = self.streams[(str(Path(file).parent), name)]
        buf.extend(b'\0' * (-len(buf) % 16))
        offset = len(buf)
        buf.extend(data)
        return {'offset': offset, 'size': len(data), 'path': name}

    def audio(self):
        clips_map = assetmap.load(self.game)['clips']
        items = [(f, o) for f, sf in self.files.items() for o in sf.by_class(AUDIO_CLIP)]
        encoded = {}
        with progress.step(
            f'Audio: encoding {len(items)} clips to HEVAG (FSBTool)', total=len(items), eta=True
        ) as step:

            def one(item):
                f, o = item
                rel = clips_map.get(f'{f}:{o.path_id}')
                if rel is None:
                    return item, None
                src = self.project / rel
                return item, audio.encode(src, Path(str(src) + '.meta'))

            with ThreadPoolExecutor(JOBS) as pool:
                for future in as_completed([pool.submit(one, i) for i in items]):
                    (f, o), result = future.result()
                    encoded[(f, o.path_id)] = result
                    step.note(f'{f} {o.path_id}')
                    step.advance()
        kept = 0
        for f, sf in self.files.items():
            for o in sf.by_class(AUDIO_CLIP):
                c = self.read(f, o)
                result = encoded.get((f, o.path_id))
                if result is None:
                    kept += 1
                    r = c['m_Resource']
                    bank = self.game.resource(r['m_Source'], r['m_Offset'], r['m_Size']) if r['m_Source'] else b''
                    fields = {}
                else:
                    bank, fields = result
                c = {**c, **fields}
                if bank:
                    name = Path(f).name.split('.')[0] + '.resource'
                    buf = self.resources[name]
                    buf.extend(b'\0' * (-len(buf) % 32))
                    c['m_Resource'] = {'m_Source': name, 'm_Offset': len(buf), 'm_Size': len(bank)}
                    buf.extend(bank)
                self.write_object(f, o, c)
        log(f'Audio: {len(items) - kept} clips encoded to HEVAG, {kept} kept (no exported clip)')

    def shaders(self):
        folder = self.shaders_dir
        index = json.loads((folder / 'index.json').read_text(encoding='utf-8'))
        by_object = {(v['file'], v['pathID']): (k, v) for k, v in index.items()}
        work = []
        for f, sf in self.files.items():
            for o in sf.by_class(SHADER):
                if f == 'Resources/unity default resources':
                    continue
                work.append((f, o))
        compiled = left_out = stripped = 0
        include = folder
        with (
            ThreadPoolExecutor(shaders.JOBS) as pool,
            progress.step('Shaders: compiling for the PS Vita (psp2cgc)', total=len(work), eta=True) as step,
        ):
            for f, o in work:
                t = self.read(f, o)
                step.note(t['m_Name'])
                step.advance()
                entry = by_object.get((f, o.path_id))
                if entry is not None:
                    text = (folder / entry[0]).read_text(encoding='utf-8')
                else:  # Resources/unity_builtin_extra: translated here from the game's Direct3D 9 programs
                    text = self.translate_builtin(t)
                if text is None:
                    c = None
                else:
                    try:
                        c = shaders.compile_shader(text, t['m_Name'], include, pool)
                    except RuntimeError as error:
                        if entry is not None:  # a translated game shader must compile
                            raise
                        # a built-in one the translation doesn't fit (the deferred and prepass lighting shaders,
                        # which the PS Vita's forward rendering never uses): no PS Vita programs
                        self.notes.append(
                            f'Shader {t["m_Name"]} (unity_builtin_extra): no PS Vita programs '
                            f'({str(error).splitlines()[0][:120]})'
                        )
                        c = None
                if c is None:
                    if t['m_SubProgramBlob']:
                        t = {
                            **t,
                            'm_Script': shaders.strip_programs(t['m_Script']),
                            'm_SubProgramBlob': b'',
                            'decompressedSize': 4,
                        }
                    stripped += 1
                else:
                    t = {**t, 'm_Script': c.script, 'm_SubProgramBlob': c.blob, 'decompressedSize': c.size}
                    compiled += 1
                    if c.left_out:
                        left_out += 1
                        self.notes.append(f'Shader {t["m_Name"]}: left out {", ".join(c.left_out)}')
                self.write_object(f, o, t)
        log(
            f'Shaders: {compiled} compiled for the PS Vita, {stripped} without programs, {left_out} with a SubShader '
            'left out (a surface shader)'
        )

    def translate_builtin(self, t):
        import d3d9
        import shaderlab
        import translate
        import vita_gpu
        import vita_lit

        if not t['m_SubProgramBlob']:
            return None
        try:
            builtins = shaderlab.builtin_uniforms(unity.CGINCLUDES)
            result = shaderlab.shaderlab(t, builtins)
        except (shaderlab.Failure, d3d9.Unsupported, ValueError, Exception):
            return None
        name = result.source.split('"')[1]
        source = vita_lit.add_subshaders(name, t['m_Name'], result.source)
        source = vita_gpu.add_subshaders(name, t['m_Name'], source)
        del translate
        return source

    def movies(self):
        """The splash videos left out: the PS Vita player has no MovieTexture (project.py MOVIES); references to them
        become empty, which SplashScreen takes as no movie."""
        removed = set()
        for f, sf in self.files.items():
            for o in sf.by_class(MOVIE_TEXTURE):
                removed.add((f, o.path_id))
        for f, pid in removed:
            del self.files[f].objects[pid]
        for f, sf in self.files.items():
            sf.types = [t for t in sf.types if t.class_id != MOVIE_TEXTURE]
            for o in list(sf.objects.values()):
                if o.class_id in (MOVIE_TEXTURE, PLAYER_SETTINGS):
                    continue
                value = self.read(f, o)
                if value is None:
                    continue
                refs = []
                pptrs(value, refs)
                hits = [r for r in refs if self.target(f, r) in removed]
                if not hits:
                    continue
                if o.class_id == PRELOAD:
                    value['m_Assets'] = [a for a in value['m_Assets'] if self.target(f, a) not in removed]
                else:
                    for r in hits:
                        r['m_FileID'], r['m_PathID'] = 0, 0
                self.write_object(f, o, value)
        log(f'Movies: {len(removed)} MovieTextures left out, their references emptied')

    def cameras(self):
        scenes = self.scene_names()
        found = set()
        for f, sf in self.files.items():
            for o in sf.by_class(CAMERA):
                c = self.read(f, o)
                if c['m_ClearFlags'] == 4:
                    c['m_ClearFlags'] = 2
                    self.write_object(f, o, c)
                    found.add(scenes.get(f, f))
        if found != CLEAR_NOTHING_SCENES:
            progress.fail(f'Cameras that clear nothing: {sorted(found)}, expected {sorted(CLEAR_NOTHING_SCENES)}')
        log(f'Cameras: "Don\'t Clear" set to solid colour in {", ".join(sorted(found))}')

    def scene_names(self):
        """{levelN: scene name} from BuildSettings."""
        bs = next(o for o in self.files['globalgamemanagers'].objects.values() if o.class_id == BUILD_SETTINGS)
        levels = objects.read(BUILD_SETTINGS, bs.data)['scenes']
        return {f'level{i}': Path(p).stem for i, p in enumerate(levels)}

    def mono_behaviours(self, full_name):
        for f, sf in self.files.items():
            for o in sf.by_class(MONO_BEHAVIOUR):
                s = self.script_of(f, o.data)
                if s and s[1] == full_name:
                    yield f, o

    def rewired(self):
        """The PS Vita joystick maps and keyboard switch of tools/rewriter/rewired_assets.py, on the InputManager's
        data instead of its YAML."""
        done = 0
        for f, o in self.mono_behaviours('Rewired.InputManager'):
            value = self.read(f, o)
            ud = value['_userData']
            maps = ud['joystickMaps']
            if any(m['hardwareGuidString'] == rewired_assets.VITA for m in maps):
                continue
            next_id = max(m['id'] for m in maps) + 1
            added = []
            for m in maps:
                if m['hardwareGuidString'] != rewired_assets.TEMPLATE:
                    continue
                kept, seen, mapped = [], set(), set()
                for e in m['actionElementMaps']:
                    action, element = e['_actionId'], e['_elementIdentifierId']
                    if action < 0 or element not in rewired_assets.ELEMENTS:
                        continue
                    vita, kind, axis_range = rewired_assets.ELEMENTS[element]
                    if e['_elementType'] != kind and kind == rewired_assets.BUTTON:
                        progress.fail(f'Rewired: template element {element} is mapped as an axis')
                    key = (action, vita, kind, axis_range)
                    if key in seen:
                        continue
                    seen.add(key)
                    mapped.add(action)
                    n = {**e, '_elementIdentifierId': vita, '_elementType': kind}
                    if axis_range != rewired_assets.FULL:
                        n['_axisRange'], n['_axisContribution'] = axis_range, 0
                    kept.append(n)
                missing = sorted(set(rewired_assets.ACTIONS) - mapped)
                if missing:
                    progress.fail(f'Rewired: PS Vita joystick map lacks {[rewired_assets.ACTIONS[a] for a in missing]}')
                added.append({**m, 'id': next_id, 'hardwareGuidString': rewired_assets.VITA, 'actionElementMaps': kept})
                next_id += 1
            if not added:
                progress.fail('Rewired: no template joystick maps in the Input Manager')
            maps.extend(added)
            ud['configVars']['platformVars_psVita']['disableKeyboard'] = True
            self.write_object(f, o, value)
            done += 1
        if done != 1:
            progress.fail(f'Rewired: {done} Input Managers changed, expected 1')
        log('Rewired: PS Vita joystick maps added, the PS Vita keyboard disabled')

    def mixers(self):
        names = ('SFX Reverb', 'Chorus', 'Echo', 'Flange', 'Distortion')
        value = os.environ.get('MRB_MIXER_BYPASS')
        if value is not None:
            names = tuple(n.strip() for n in value.split(',') if n.strip() and n.strip() != 'none')
        unknown = [n for n in names if n not in EFFECT_TYPES]
        if unknown:
            progress.fail(f'MRB_MIXER_BYPASS: no runtime effect type known for {unknown}')
        types = {EFFECT_TYPES[n] for n in names}
        count = mixers = 0
        for f, sf in self.files.items():
            for o in sf.by_class(MIXER):
                m = self.read(f, o)
                hit = 0
                for e in m['m_MixerConstant']['effects']:
                    if e['type'] in types and not e['bypass']:
                        e['bypass'] = True
                        hit += 1
                if hit:
                    self.write_object(f, o, m)
                    count += hit
                    mixers += 1
        log(f'Mixers: {count} effects bypassed in {mixers} mixers ({", ".join(names) or "none"})')

    def characters(self):
        """Characters on demand (tools/rewriter/character_assets.py): the GameManager's eight character references
        emptied in every level, the prefabs listed in ResourceManager under mrbplayers/<name>, and what only the
        characters use left out of the levels' preload lists."""
        prefabs = {}  # name -> (file, path ID) of its root GameObject
        cleared = 0
        roots = []
        for f, o in self.mono_behaviours('GameManager'):
            value = self.read(f, o)
            if 'player_prefabs' not in value or not any(value[f] for f in character_assets.FIELDS):
                continue  # the menu's GameManager has no characters
            changed = False
            for column, field in enumerate(character_assets.FIELDS):
                entries = value[field]
                if len(entries) != 4:
                    progress.fail(f'{f}: GameManager.{field} has {len(entries)} entries, not 4')
                for index, ref in enumerate(entries):
                    if not ref['m_PathID']:
                        continue
                    target = self.target(f, ref)
                    name = character_assets.CHARACTERS[index][column]
                    if prefabs.setdefault(name, target) != target:
                        progress.fail(f'{f}: {field}[{index}] is another prefab than in the other levels')
                    ref['m_FileID'], ref['m_PathID'] = 0, 0
                    changed = True
            if changed:
                self.write_object(f, o, value)
                cleared += 1
                roots.append(f)
        if cleared != character_assets.EXPECTED_SCENES or len(prefabs) != 8:
            progress.fail(
                f'Characters: {cleared} levels and {len(prefabs)} prefabs, expected '
                f'{character_assets.EXPECTED_SCENES} and 8'
            )
        for name, (f, pid) in prefabs.items():
            go = objects.read(GAME_OBJECT, self.files[f].objects[pid].data)
            if go['m_Name'] != name:
                progress.fail(f'Characters: {name} is a GameObject named {go["m_Name"]}')
        self.character_prefabs = prefabs
        self.prune_preloads(prefabs)
        log(f'Characters: 8 prefabs to Resources/MrbPlayers, {cleared} levels cleared')

    def graph(self):
        """{(file, path ID): [(file, path ID)]} of every object's references."""
        out = {}
        with progress.step('Characters: following every reference', total=len(self.files)) as step:
            for f, sf in self.files.items():
                step.note(f)
                step.advance()
                for o in sf.objects.values():
                    if o.class_id == PRELOAD:
                        continue
                    value = self.read(f, o)
                    refs = []
                    if value is not None:
                        pptrs(value, refs)
                    out[(f, o.path_id)] = [self.target(f, r) for r in refs]
        return out

    def closure(self, graph, start):
        seen, todo = set(), list(start)
        while todo:
            node = todo.pop()
            if node in seen or node[0] is None:
                continue
            seen.add(node)
            todo.extend(graph.get(node, ()))
        return seen

    def prune_preloads(self, prefabs):
        graph = self.reference_graph = self.graph()
        characters = self.closure(graph, prefabs.values())
        removed = 0
        for f, sf in self.files.items():
            if not f.startswith('sharedassets') or f not in self.files:
                continue
            level = 'level' + f[len('sharedassets') :].split('.')[0]
            if level not in self.files:
                continue
            scene = self.closure(graph, [(level, pid) for pid in self.files[level].objects])
            for o in sf.by_class(PRELOAD):
                value = self.read(f, o)
                keep = [
                    a
                    for a in value['m_Assets']
                    if not (self.target(f, a) in characters and self.target(f, a) not in scene)
                ]
                if len(keep) != len(value['m_Assets']):
                    removed += len(value['m_Assets']) - len(keep)
                    value['m_Assets'] = keep
                    self.write_object(f, o, value)
        log(f'Characters: {removed} preload entries the levels kept only for the characters left out')

    # ------------------------------------------------------------------ scripts and managers

    def scripts_and_managers(self):
        ggm, gga = self.files['globalgamemanagers'], self.files['globalgamemanagers.assets']
        # MonoScripts: the renamed assemblies
        renamed = 0
        dropped = set(assembly_names.DROPPED)
        existing = {}
        for o in gga.by_class(MONO_SCRIPT):
            t = self.read('globalgamemanagers.assets', o)
            stem = t['m_AssemblyName'][: -len('.dll')]
            if stem in assembly_names.RENAMED:
                t['m_AssemblyName'] = assembly_names.new_name(stem) + '.dll'
                self.write_object('globalgamemanagers.assets', o, t)
                renamed += 1
            existing[(t['m_AssemblyName'], t['m_Namespace'], t['m_ClassName'])] = o.path_id
        # MrbCompat's MonoBehaviours and ScriptableObjects: a MonoScript each, as the editor's build has
        loaded = [assemblies.load(p) for p in sorted(self.managed.glob('*.dll'))]
        engine = assemblies.load(unity.PSP2_PLAYER / 'Variations' / 'il2cpp' / 'Managed' / 'UnityEngine.dll')
        universe = assemblies.Universe([*loaded, engine])
        compat = next(a for a in loaded if a.name == assembly_names.COMPAT)
        template = next(o for o in gga.by_class(MONO_SCRIPT))
        next_id = max(gga.objects) + 1
        added = []
        for ty in compat.types:
            if ty.nested or ty.generic or not universe.derives(compat, ty):
                continue
            key = (f'{compat.name}.dll', ty.namespace, ty.name)
            if key in existing:
                continue
            value = {
                **self.read('globalgamemanagers.assets', template),
                'm_Name': ty.name,
                'm_ExecutionOrder': 0,
                'm_ClassName': ty.name,
                'm_Namespace': ty.namespace,
                'm_AssemblyName': key[0],
                'm_IsEditorScript': False,
            }
            value['m_PropertiesHash'] = {f'bytes[{i}]': 0 for i in range(16)}
            o = Object(next_id, template.type_id, MONO_SCRIPT, -1, 0, objects.write(MONO_SCRIPT, value))
            gga.objects[next_id] = o
            gga.data_order.append(next_id)
            added.append(next_id)
            next_id += 1
        # MonoManager: every MonoScript, and the assemblies
        gga_index = ggm.external_index('globalgamemanagers.assets')
        for o in ggm.objects.values():
            if o.class_id == MONO_MANAGER:
                mm = self.read('globalgamemanagers', o)
                mm['m_Scripts'] += [{'m_FileID': gga_index, 'm_PathID': pid} for pid in added]
                # the player's assemblies: the game's, renamed, less those the port leaves out, and MrbCompat
                names = []
                for n in mm['m_AssemblyNames']:
                    stem = n.removesuffix('.dll')
                    if stem in dropped:
                        continue
                    n = assembly_names.new_name(stem) + '.dll' if n.endswith('.dll') else n
                    if n not in names or n == '':
                        names.append(n)
                names.append(f'{compat.name}.dll')
                mm['m_AssemblyNames'] = names
                # and the MonoScripts of the assemblies left out dropped from its list (no asset uses them)
                keep = []
                for ref in mm['m_Scripts']:
                    tf, pid = self.target('globalgamemanagers', ref)
                    ms = self.files[tf].objects.get(pid)
                    if ms is not None and tf == 'globalgamemanagers.assets':
                        stem = self.read(tf, ms)['m_AssemblyName'][: -len('.dll')]
                        if stem in dropped:
                            continue
                    keep.append(ref)
                mm['m_Scripts'] = keep
                self.write_object('globalgamemanagers', o, mm)
            elif o.class_id == RUNTIME_INIT:
                self.write_object(
                    'globalgamemanagers', o, self.runtime_initialize(self.read('globalgamemanagers', o), loaded)
                )
            elif o.class_id == BUILD_SETTINGS:
                bs = self.read('globalgamemanagers', o)
                bs['m_GraphicsAPIs'] = PSP2_GRAPHICS_APIS
                self.write_object('globalgamemanagers', o, bs)
            elif o.class_id == GRAPHICS_SETTINGS:
                gs = self.read('globalgamemanagers', o)
                gs['useScreenSpaceShadows'] = False
                self.write_object('globalgamemanagers', o, gs)
            elif o.class_id == PLAYER_SETTINGS:
                data = bytearray(o.data)
                if len(data) != 413 or data[PSP2_POWER_MODE_OFFSET : PSP2_POWER_MODE_OFFSET + 4] != b'\0\0\0\0':
                    progress.fail('PlayerSettings: not the 5.3.6p5 layout the builder knows (psp2PowerMode)')
                data[PSP2_POWER_MODE_OFFSET : PSP2_POWER_MODE_OFFSET + 4] = struct.pack('<i', 2)  # power mode C
                o.data = bytes(data)
            elif o.class_id == RESOURCE_MANAGER:
                rm = self.read('globalgamemanagers', o)
                for name, (f, pid) in sorted(self.character_prefabs.items()):
                    index = ggm.external_index(f)
                    rm['m_Container'].append((f'mrbplayers/{name.lower()}', {'m_FileID': index, 'm_PathID': pid}))
                rm['m_Container'].sort(key=lambda e: e[0])
                added_dependencies = self.character_dependencies(rm, ggm)
                self.write_object('globalgamemanagers', o, rm)
                log(f'Characters: {added_dependencies} objects of theirs listed in ResourceManager with what they load')
        log(f'Scripts: {renamed} MonoScripts renamed to MRB.Game/MRB.Firstpass, {len(added)} added for MrbCompat')

    def external(self, sf, file: str):
        """The fileID in sf of the game file file (by its name, as the file's own externals spell it)."""
        for i, e in enumerate(sf.externals):
            if self.file_named(e.path) == file:
                return i + 1
        return sf.external_index(file)

    def character_dependencies(self, rm, ggm):
        """ResourceManager.m_DependentAssets for the character prefabs, as Unity lists a Resources asset's: every
        object they reach that references others gets an entry with the objects it references, in order, once each
        (the game's own 2,530 entries follow this rule). Resources.Load reads them to load a prefab's objects
        together. Returns the entries added."""
        listed = {
            (self.file_named(ggm.externals[d['m_Object']['m_FileID'] - 1].path), d['m_Object']['m_PathID'])
            for d in rm['m_DependentAssets']
            if d['m_Object']['m_FileID']
        }
        graph = self.reference_graph
        reached = self.closure(graph, self.character_prefabs.values())
        order = {f: i for i, f in enumerate(self.files)}
        added = 0
        for node in sorted(reached, key=lambda n: (order.get(n[0], 1 << 30), n[1])):
            if node in listed or node[0] == 'globalgamemanagers':
                continue
            refs = [t for t in dict.fromkeys(graph.get(node, ())) if t[0] is not None and t != node]
            if not refs:
                continue
            pptr = lambda n: {'m_FileID': self.external(ggm, n[0]), 'm_PathID': n[1]}  # noqa: E731
            rm['m_DependentAssets'].append({'m_Object': pptr(node), 'm_Dependencies': [pptr(t) for t in refs]})
            added += 1
        return added

    def ui_event_methods(self):
        """The methods the game's UnityEvents call by name (their persistent calls: a button's OnClick, ...), as
        {assembly: {type: [method]}}. They go into methods_pointedto_by_uievents.xml, which keeps the stripper from
        removing them, as the editor's build does (it lists Menu's, CanvasGroup.set_alpha, Animator.SetTrigger and
        EventSystem.SetSelectedGameObject)."""
        from UnityPy.enums import ClassIDType

        out = defaultdict(lambda: defaultdict(list))
        calls = 0
        for (f, _), value in list(self._read.items()):
            if value is None:
                continue
            for call in persistent_calls(value):
                method = call.get('m_MethodName')
                file, pid = self.target(f, call['m_Target'])
                if not method or file is None or pid not in self.files[file].objects:
                    continue
                o = self.files[file].objects[pid]
                if o.class_id == MONO_BEHAVIOUR:
                    script = self.script_of(file, o.data)
                    if script is None:
                        continue
                    assembly = assembly_names.new_name(script[0].removesuffix('.dll'))
                    out[assembly][script[1]].append(method)
                else:
                    out['UnityEngine'][f'UnityEngine.{ClassIDType(o.class_id).name}'].append(method)
                calls += 1
        self.ui_methods = {a: dict(t) for a, t in out.items()}
        log(f'Code: {calls} UnityEvent calls by name, {sum(len(t) for t in out.values())} types kept for them')

    def runtime_initialize(self, value, loaded):
        """The [RuntimeInitializeOnLoadMethod] methods of the player's assemblies (MrbCompat's), after the game's."""
        found = []
        for a in loaded:
            for ty in a.types:
                for method, load_type in ty.initializers:
                    found.append((a.name, ty.namespace, ty.name, method, load_type))
        assemblies_list, namespaces = list(value['m_AssemblyNames']), list(value['m_NamespaceNames'])
        classes, methods = list(value['m_ClassInfos']), list(value['m_ClassMethodInfos'])
        before, after = list(value['m_BeforeMethodExecutionOrders']), list(value['m_AfterMethodExecutionOrders'])
        for assembly, namespace, cls, method, load_type in found:
            if assembly not in assemblies_list:
                assemblies_list.append(assembly)
            if namespace not in namespaces:
                namespaces.append(namespace)
            ai, ni = assemblies_list.index(assembly), namespaces.index(namespace)
            ci = next(
                (
                    i
                    for i, c in enumerate(classes)
                    if c['m_AssemblyNameIndex'] == ai and c['m_NamespaceIndex'] == ni and c['m_ClassName'] == cls
                ),
                None,
            )
            if ci is None:
                classes.append(
                    {
                        'm_AssemblyNameIndex': ai,
                        'm_NamespaceIndex': ni,
                        'm_ClassName': cls,
                        'm_NumOfMethods': 0,
                        'm_MethodIndex': len(methods),
                        'm_IsUnityClass': False,
                    }
                )
                ci = len(classes) - 1
            classes[ci]['m_NumOfMethods'] += 1
            methods.append({'m_ClassIndex': ci, 'm_MethodName': method, 'm_OrderNumber': 0})
            (before if load_type == 1 else after).append(len(methods) - 1)
        return {
            **value,
            'm_AssemblyNames': assemblies_list,
            'm_NamespaceNames': namespaces,
            'm_ClassInfos': classes,
            'm_ClassMethodInfos': methods,
            'm_BeforeMethodExecutionOrders': before,
            'm_AfterMethodExecutionOrders': after,
        }

    # ------------------------------------------------------------------ write

    def write(self):
        self.out.mkdir(parents=True, exist_ok=True)
        total = sum(len(v) for v in self.streams.values()) + sum(len(v) for v in self.resources.values())
        with progress.step(
            'Data: writing the files', total=len(self.files) + len(self.streams) + len(self.resources)
        ) as step:
            for name, sf in self.files.items():
                step.note(name)
                path = self.out / name
                path.parent.mkdir(parents=True, exist_ok=True)
                if name == 'Resources/unity default resources':
                    shutil.copyfile(unity.PSP2_PLAYER / 'Data' / 'Resources' / 'unity default resources', path)
                else:
                    sf.write(path)
                step.advance()
            for (folder, name), data in self.streams.items():
                (self.out / folder / name).write_bytes(bytes(data))
                step.advance()
            for name, data in self.resources.items():
                (self.out / name).write_bytes(bytes(data))
                step.advance()
        log(f'Data: written to {self.out} ({total / 2**20:.0f} MB of texture and audio streams)')


def game_ui_methods():
    """The UI-event methods of the game's data ({assembly: {type: [method]}}, Data.ui_event_methods), for il2cpp.py
    run alone: the list make.py passes it. Reads the game's MonoBehaviours, about a minute; writes nothing."""
    d = Data(paths.WORK / 'builder' / 'ui-methods-unused')
    d.load()
    with progress.step('Code: reading the UnityEvents', total=len(d.files)) as step:
        for f, sf in d.files.items():
            step.note(f)
            step.advance()
            for o in sf.by_class(MONO_BEHAVIOUR):
                d.read(f, o)
    d.ui_event_methods()
    return d.ui_methods


def file_count(media: Path):
    return sum(1 for p in media.rglob('*') if p.is_file())


__all__ = ['Data', 'ScriptType', 'file_count', 'hashlib']
