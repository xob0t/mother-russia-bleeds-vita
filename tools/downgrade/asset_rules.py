"""Project rules for Mother Russia Bleeds (tools/downgrade/pipeline.py Mrb.asset_rules)."""

import os
import re
import struct
import sys
from pathlib import Path

import common
import texture_rules
from vitakit.common import TOOLS, editor_data, expect, log, meta_of, require, walk
from vitakit.downgrade.rules import current_text, project

for _extra in (TOOLS / 'budget', TOOLS / 'shaders'):
    if str(_extra) not in sys.path:
        sys.path.append(str(_extra))

# ---------------------------------------------------------------- link.xml

PLATFORM_LINK_PRESERVE = {
    'vita': {
        'UnityEngine.PSVitaModule': [
            'UnityEngine.PSVita.Diagnostics',
            'UnityEngine.PSVita.PSVitaVideoPlayer',
        ],
    },
}


def link_xml(assemblies: list, platform: str):
    return project.link_xml(assemblies, platform, PLATFORM_LINK_PRESERVE)


# ---------------------------------------------------------------- shaders

SHADER_NAME = re.compile(r'\s*Shader "([^"]*)"')
GPU_SHADER_FILE_ID = 4800000


def _shader_data_files(data: Path):
    def order(path):
        stem = path.name.split('.')[0]
        return stem.rstrip('0123456789'), int(re.sub(r'\D', '', stem) or -1)

    return sorted([data / 'resources.assets', *data.glob('sharedassets*.assets')], key=order)


def _check_duplicate_shaders(exported: Path, game: Path, groups: dict, targets: dict):
    import UnityPy

    files = {file for entries in groups.values() if len(entries) > 1 for file, *_ in entries}
    checked = 0
    data = common.mrb_game_data(game)
    for file in sorted(files):
        wanted = {pid for (f, pid) in targets if f == file}
        env = UnityPy.load(str(data / file))
        for obj in env.objects:
            if obj.type.name != 'Material':
                continue
            material = obj.read()
            shader = material.m_Shader
            if shader.m_FileID != 0 or shader.m_PathID not in wanted:
                continue
            mats = list((exported / 'Assets').rglob(f'{material.m_Name}.mat'))
            if len(mats) != 1:
                continue
            used = re.search(r'm_Shader: \{fileID: (\d+), guid: ([0-9a-f]{32})', mats[0].read_text(encoding='utf-8'))
            meta = meta_of(exported / targets[(file, shader.m_PathID)]).read_text(encoding='utf-8')
            expected = re.search(r'^guid: ([0-9a-f]{32})', meta, re.MULTILINE)[1]
            if not used or int(used[1]) != GPU_SHADER_FILE_ID or used[2] != expected:
                sys.exit(
                    f'Shaders: {mats[0].name} uses {file} path {shader.m_PathID} in the game, but not '
                    f'{targets[(file, shader.m_PathID)].name} in the export'
                )
            checked += 1
    if files:
        log(f'Shaders: duplicate asset names checked against {checked} materials in {", ".join(sorted(files))}')


def shader_overlay(exported: Path, game: Path, version: str):
    """Translate MRB's 5.3 compiled shaders to 2018.2 ShaderLab/Cg + Vita lit/overdraw SubShaders."""
    import shaderlab
    import UnityPy
    import vita_gpu
    import vita_lit

    builtins = shaderlab.builtin_uniforms(editor_data(version) / 'CGIncludes')
    data = common.mrb_game_data(game)
    placeholders = {
        relative.stem: Path('Assets') / relative
        for relative, stat in walk(exported / 'Assets').items()
        if stat is not None and relative.suffix == '.shader'
    }
    groups = {}
    translated = {}
    variants = 0
    for path in _shader_data_files(data):
        for obj in UnityPy.load(str(path)).objects:
            if obj.type.name != 'Shader':
                continue
            tree = obj.read_typetree()
            asset = tree['m_Name']
            match = SHADER_NAME.match(tree['m_Script'])
            if not match:
                sys.exit(f'Shaders: {path.name} path {obj.path_id} has no Shader "<name>" header')
            name = match.group(1)
            result = shaderlab.shaderlab(tree, builtins)
            source = vita_lit.add_subshaders(name, asset, result.source)
            source = vita_gpu.add_subshaders(name, asset, source)
            key = (path.name, obj.path_id)
            translated[key] = (name, source.encode('utf-8'))
            variants += sum(len(p.variants) for p in result.passes)
            groups.setdefault(asset, []).append((path.name, obj.path_id))
    overlay, missing, mismatched, targets = {}, [], [], {}
    for asset, entries in groups.items():
        entries.sort()
        for position, (file, path_id) in enumerate(entries):
            stem = asset if position == 0 else f'{asset}_{position - 1}'
            target = placeholders.get(stem)
            name, source_bytes = translated[(file, path_id)]
            if target is None:
                missing.append(f'{asset} ({file}:{path_id}) -> {stem}')
                continue
            head = (exported / target).read_text(encoding='utf-8', errors='replace')[:400]
            found = SHADER_NAME.search(head)
            if not found or found[1] != name:
                got = found[1] if found else '?'
                mismatched.append(f'{asset}: placeholder {target.name} is {got!r}, expected {name!r}')
                continue
            overlay[target] = source_bytes
            targets[(file, path_id)] = target
    _check_duplicate_shaders(exported, game, groups, targets)
    if missing or mismatched:
        sys.exit(f'Shaders: missing {missing}; mismatched {mismatched}')
    log(f'Shaders: {len(overlay)} translated ({variants} pass variants) for Unity {version}')
    return overlay


# ---------------------------------------------------------------- settings

SETTING_RULES = {
    'displayResolutionDialog': '0',
    'usePlayerLog': '1',
    # 5.3 used .NET 2.0 (Mono 3.5); 2018.2's rewritten assemblies target unityaot (.NET 4.x).
    'scriptingRuntimeVersion': '1',
    'apiCompatibilityLevel': '3',
}
PLATFORM_SETTING_RULES = {
    'vita': {'psp2PowerMode': '2', 'psp2SaveDataQuota': '10240'},
    # Distinct companyName isolates Windows test PlayerPrefs from Steam's "Le Cartel Studio" registry key
    # (DiagFlags.SharesSteamPrefs quits on -mrb-* flags if companyName is still "Le Cartel Studio").
    'windows': {'companyName': 'MRB Vita Port', 'productName': 'Mother Russia Bleeds 2018 port'},
}
BATCHING = '  m_BuildTargetBatching:\n  - m_BuildTarget: PSP2\n    m_StaticBatching: 1\n    m_DynamicBatching: 1\n'
PER_PLATFORM_QUALITY = re.compile(r'^  m_PerPlatformDefaultQuality:\n((?:    .*\n)*)', re.MULTILINE)
ASSET_TO_PREFAB = re.compile(r'^  m_AssetToPrefab:\n((?:    .*\n)*)', re.MULTILINE)
INPUT_AXIS_BLOCK = re.compile(r'^  - serializedVersion: \d+\n    m_Name: ([^\n]+)\n(?:    .*\n)*', re.MULTILINE)
VITA_JOY_AXIS = re.compile(r'^Joy([1-4])Axis([1-8])$')


def settings_overlay(exported: Path, platform: str):
    """ProjectSettings (productGUID, .NET 4.x, PSP2 settings), empty NetworkManager, QualitySettings."""
    relative = Path('ProjectSettings') / 'ProjectSettings.asset'
    text = project.product_guid((exported / relative).read_text(encoding='utf-8'))
    rules = {**SETTING_RULES, **PLATFORM_SETTING_RULES.get(platform, {})}
    text = project.set_keys(text, rules, 'ProjectSettings', missing='append')
    if platform == 'vita':
        text, count = re.subn(r'^  m_BuildTargetBatching: \[\]\n', BATCHING, text, flags=re.MULTILINE)
        if count != 1:
            sys.exit(f'{relative}: m_BuildTargetBatching is not the export\'s empty list')
        log('Batching: PSP2 static and dynamic batching on')
    overlay = {relative: text.encode('utf-8')}

    # Empty legacy NetworkManager.asset (drops 196 prefabs that caused a 555 MB boot OOM).
    net_rel = Path('ProjectSettings') / 'NetworkManager.asset'
    net_text = (exported / net_rel).read_text(encoding='utf-8')
    match = require(ASSET_TO_PREFAB.search(net_text), net_rel, 'm_AssetToPrefab table')
    log(f'NetworkManager: {len(match[1].splitlines())} prefabs dropped from m_AssetToPrefab')
    overlay[net_rel] = (net_text[: match.start()] + '  m_AssetToPrefab: {}\n' + net_text[match.end() :]).encode('utf-8')

    # QualitySettings: give PSP2 Standalone's level (5, Fantastic: 4 pixel lights, vsync).
    q_rel = Path('ProjectSettings') / 'QualitySettings.asset'
    q_text = (exported / q_rel).read_text(encoding='utf-8')
    block = require(PER_PLATFORM_QUALITY.search(q_text), q_rel, 'm_PerPlatformDefaultQuality')
    standalone = require(re.search(r'^    Standalone: (\d+)$', block[1], re.MULTILINE), q_rel, 'Standalone quality')[1]
    new_block, count = re.subn(r'^(    PSP2:) \d+$', rf'\g<1> {standalone}', block[1], flags=re.MULTILINE)
    if count != 1:
        sys.exit(f'{q_rel}: {count} PSP2 entries in m_PerPlatformDefaultQuality')
    log(f"Quality: PSP2 default quality level set to Standalone's ({standalone})")
    overlay[q_rel] = (q_text[: block.start(1)] + new_block + q_text[block.end(1) :]).encode('utf-8')

    # InputManager.asset: Rewired defines 389 axes (11 joysticks x 29 axes + Joy9..11 buttons + 10 mouse axes/buttons).
    # Unity's EarlyUpdate.UpdateInputManager updates every axis each frame (0.36 ms on Vita) and Input.GetAxisRaw scans
    # all axes linearly by name (0.17 ms). On Vita/PSTV only 4 joysticks x 8 axes (Joy1Axis1..Joy4Axis8) are ever polled
    # (RewiredInput.Polled + SkipUnityMouse + PerfInput); dropping the other 357 axes trims the manager 12x.
    if platform == 'vita':
        in_rel = Path('ProjectSettings') / 'InputManager.asset'
        in_text = (exported / in_rel).read_text(encoding='utf-8')
        kept = [0]
        dropped = [0]

        def keep_vita_axis(m):
            if VITA_JOY_AXIS.match(m.group(1).strip()):
                kept[0] += 1
                return m.group(0)
            dropped[0] += 1
            return ''

        trimmed = INPUT_AXIS_BLOCK.sub(keep_vita_axis, in_text)
        if kept[0] != 32:
            sys.exit(f'{in_rel}: expected 32 Vita joystick axes (Joy1..4Axis1..8), found {kept[0]}')
        log(f'InputManager: kept {kept[0]} Vita axes, dropped {dropped[0]} unused Rewired/mouse axes')
        overlay[in_rel] = trimmed.encode('utf-8')
    return overlay


def project_version_overlay(version: str):
    """Stamp ProjectVersion.txt at 2018.2 so the editor doesn't add default Package Manager packages."""
    return {Path('ProjectSettings') / 'ProjectVersion.txt': f'm_EditorVersion: {version}\n'.encode()}


# ---------------------------------------------------------------- textures & prompts


def texture_overlay(exported: Path, game: Path):
    return texture_rules.texture_overlay(exported, game)


def sprite_geometry_overlay(exported: Path, game: Path):
    return texture_rules.sprite_geometry_overlay(exported, game)


def prompt_overlay(exported: Path, overlay: dict):
    import prompt_assets

    written = prompt_assets.overlay_for(exported, overlay)
    log(f'Prompts: {len(written)} textures redrawn with PS Vita glyphs')
    return written


# ---------------------------------------------------------------- audio, wav headers, mixers

OVERRIDES = re.compile(r'^  platformSettingOverrides:(?: \{\})?\n((?:    .*\n)*)', re.MULTILINE)
MIXER_BYPASS: tuple = ('SFX Reverb', 'Chorus', 'Echo', 'Flange', 'Distortion')
SEPARATOR = '\n--- '


def _clip_info(path: Path):
    import soundfile

    try:
        info = soundfile.info(str(path))
    except RuntimeError:
        return 0.0, 1, 0
    return info.duration, info.channels, info.samplerate


def audio_overlay(exported: Path):
    import rules

    overlay, streamed = {}, 0
    for relative, stat in walk(exported / 'Assets').items():
        if stat is None or relative.suffix != '.meta':
            continue
        clip = exported / 'Assets' / relative.with_suffix('')
        if clip.suffix.lower() not in ('.ogg', '.wav', '.mp3', '.aif', '.aiff'):
            continue
        text = (exported / 'Assets' / relative).read_text(encoding='utf-8')
        if 'AudioImporter:' not in text:
            continue
        seconds, channels, frequency = _clip_info(clip)
        settings = rules.vita_audio_settings(rules.ClipInfo(clip.name, seconds, channels, frequency))
        streamed += settings.load_type == 2
        match = OVERRIDES.search(text)
        if not match:
            sys.exit(f'{relative}: an AudioImporter without platformSettingOverrides')
        text = text[: match.start()] + '  platformSettingOverrides:\n' + settings.meta_entry() + text[match.end() :]
        overlay[Path('Assets') / relative] = text.encode('utf-8')
    expect(len(overlay), 1200, 'audio clips given PS Vita import settings')
    log(f'Audio: {len(overlay)} clips by the budget rules (HEVAG), {streamed} streamed')
    return overlay


def wav_overlay(exported: Path):
    overlay = {}
    for path in (exported / 'Assets').rglob('*.wav'):
        data = bytearray(path.read_bytes())
        if data[:4] != b'RIFF' or data[8:12] != b'WAVE':
            continue
        fixed = False
        if struct.unpack_from('<I', data, 4)[0] != len(data) - 8:
            struct.pack_into('<I', data, 4, len(data) - 8)
            fixed = True
        at = 12
        while at + 8 <= len(data):
            chunk, size = data[at : at + 4], struct.unpack_from('<I', data, at + 4)[0]
            if chunk == b'data':
                if size == 0 or at + 8 + size > len(data):
                    struct.pack_into('<I', data, at + 4, len(data) - at - 8)
                    fixed = True
                break
            at += 8 + size + (size & 1)
        if fixed:
            overlay[path.relative_to(exported)] = bytes(data)
    log(f'Audio: {len(overlay)} wav headers repaired')
    return overlay


def mixer_overlay(exported: Path):
    names = MIXER_BYPASS
    value = os.environ.get('MRB_MIXER_BYPASS')
    if value is not None and value.strip():
        names = tuple(n.strip() for n in value.split(',') if n.strip() and n.strip() != 'none')
    overlay, counts = {}, {}
    if not names:
        log('Mixers: no effect bypassed')
        return overlay
    for path in (exported / 'Assets').rglob('*.mixer'):
        text = path.read_text(encoding='utf-8')
        blocks = text.split(SEPARATOR)
        changed = False
        for i, block in enumerate(blocks):
            if 'AudioMixerEffectController:' not in block:
                continue
            match = re.search(r'^  m_EffectName: (.+)$', block, re.MULTILINE)
            if not match or match.group(1).strip() not in names or '  m_Bypass: 0' not in block:
                continue
            blocks[i] = block.replace('  m_Bypass: 0', '  m_Bypass: 1')
            counts[match.group(1).strip()] = counts.get(match.group(1).strip(), 0) + 1
            changed = True
        if changed:
            overlay[path.relative_to(exported)] = SEPARATOR.join(blocks).encode('utf-8')
    log(f'Mixers: bypassed in {len(overlay)} mixers: ' + ', '.join(f'{n} x{c}' for n, c in sorted(counts.items())))
    return overlay


# ---------------------------------------------------------------- duplicate IDs, Rewired, cameras, characters, movies

UI_TEXT_SCRIPT = 'fileID: 708705254, guid: f5f67c52d1564df4a8936ccd202a3bd8'
DOC = re.compile(r'^--- !u!(\d+) &(-?\d+)( stripped)?\n', re.MULTILINE)


def _words(name: str):
    return {w for w in re.split(r'[^a-z]+', re.sub(r'([a-z])([A-Z])', r'\1 \2', name).lower()) if len(w) > 2}


def _fix_duplicate_ids(text: str, name: str):
    heads = list(DOC.finditer(text))
    docs = [
        (m[1], m[2], m.start(), heads[i + 1].start() if i + 1 < len(heads) else len(text))
        for i, m in enumerate(heads)
    ]
    seen, duplicates = {}, {}
    for cls, anchor, start, end in docs:
        if anchor in seen:
            duplicates.setdefault(anchor, [seen[anchor]]).append((cls, start, end))
        else:
            seen[anchor] = (cls, start, end)
    if not duplicates:
        return text, 0
    used = {int(a) for _, a, _, _ in docs}
    owner, names = {}, {}
    for cls, anchor, start, end in docs:
        body = text[start:end]
        if go := re.search(r'^  m_GameObject: \{fileID: (-?\d+)\}', body, re.MULTILINE):
            owner[start] = go[1]
        if cls == '1' and (n := re.search(r'^  m_Name: (.*)$', body, re.MULTILINE)):
            names[anchor] = n[1]
    edits = []
    for anchor, candidates in duplicates.items():
        new_ids = [anchor]
        for cls, start, _end in candidates[1:]:
            fresh = int(anchor) + 1
            while fresh in used:
                fresh += 1
            used.add(fresh)
            new_ids.append(str(fresh))
            edits.append((start, start + len(DOC.match(text, start)[0]), f'--- !u!{cls} &{fresh}\n'))
        info = [
            (new, owner[start], UI_TEXT_SCRIPT in text[start:end])
            for new, (_c, start, end) in zip(new_ids, candidates, strict=True)
        ]
        for ref in re.finditer(rf'\{{fileID: {anchor}\}}', text):
            doc = next(d for d in docs if d[2] <= ref.start() < d[3])
            line = text[text.rfind('\n', 0, ref.start()) + 1 : ref.start()]
            if doc[0] == '1':
                choice = [i for i in info if i[1] == doc[1]]
            else:
                field = re.match(r'\s*-?\s*([\w.]+):', line)
                field = field[1] if field else ''
                choice = [i for i in info if i[1] == owner.get(doc[2])]
                if len(choice) != 1:
                    if field.startswith('m_SelectOn'):
                        choice = [i for i in info if not i[2]]
                    elif field == 'm_TargetGraphic' or 'text' in field.lower() or 'label' in field.lower():
                        choice = [i for i in info if i[2]]
                    else:
                        choice = info
                if len(choice) > 1:
                    choice = [i for i in choice if _words(field) & _words(names.get(i[1], ''))]
            if len(choice) != 1:
                sys.exit(f'{name}: cannot tell which of the documents with ID {anchor} "{line.strip()}" means')
            if choice[0][0] != anchor:
                edits.append((ref.start(), ref.end(), f'{{fileID: {choice[0][0]}}}'))
    for start, end, replacement in sorted(edits, reverse=True):
        text = text[:start] + replacement + text[end:]
    return text, len(duplicates)


def duplicate_id_overlay(exported: Path):
    overlay, fixed = {}, []
    for relative, stat in walk(exported / 'Assets').items():
        if stat is None or relative.suffix not in ('.prefab', '.unity'):
            continue
        path = Path('Assets') / relative
        text = (exported / path).read_text(encoding='utf-8')
        new, count = _fix_duplicate_ids(text, relative.name)
        if count:
            overlay[path] = new.encode('utf-8')
            fixed.append(f'{relative.name} {count}')
    log(f'Prefabs: duplicate object IDs renumbered in {", ".join(fixed) or "none"}')
    return overlay


def rewired_overlay(exported: Path, overlay: dict):
    import rewired_assets

    relative = rewired_assets.INPUT_MANAGER
    text = current_text(exported, overlay, relative)
    new = rewired_assets.rewired_vita_maps(text)
    if new is None:
        sys.exit(f'{relative}: no Rewired template joystick maps for the PS Vita copies')
    log(f'Rewired: PS Vita joystick maps added to {relative.name}')
    return {relative: new.encode('utf-8')}


CLEAR_NOTHING = re.compile(r'^(  m_ClearFlags:) 4$', re.MULTILINE)
CLEAR_NOTHING_SCENES = {'Level 4-4', 'Level 7-2'}


def camera_clear_overlay(exported: Path, overlay: dict):
    result = {}
    for scene in sorted((exported / 'Assets' / 'Scenes').glob('*.unity')):
        relative = scene.relative_to(exported)
        text = current_text(exported, overlay, relative)
        new, count = CLEAR_NOTHING.subn(r'\g<1> 2', text)
        if count:
            result[relative] = new.encode('utf-8')
    found = {p.stem for p in result}
    if found != CLEAR_NOTHING_SCENES:
        sys.exit(f'Cameras that clear nothing: {sorted(found)}, expected {sorted(CLEAR_NOTHING_SCENES)}')
    log(f'Cameras: "Don\'t Clear" set to solid colour in {", ".join(sorted(found))}')
    return result


def character_overlay(exported: Path, overlay: dict, excluded: set):
    import character_assets

    # character_assets.add_to mutates overlay and excluded in place; return empty additions.
    cleared = character_assets.add_to(exported, overlay, excluded)
    log(f'Characters: 8 prefabs to Resources/MrbPlayers, {cleared} scenes cleared')
    return {}


MOVIES = Path('Assets') / 'MovieTexture'


def excluded_assets(exported: Path):
    files = {MOVIES / p.name for p in (exported / MOVIES).iterdir()} if (exported / MOVIES).exists() else set()
    expect(len(files), 4, 'splash video files left out')
    return files | {MOVIES, meta_of(MOVIES)}
