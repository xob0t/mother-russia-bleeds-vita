"""Stage project: assemble work/mrb-5.3.6p5-vita, a Unity 5.3.6p5 project for the PS Vita, from the export.

The export is mirrored into the project with generated files (the overlay) written over it. Files that did
not change keep their timestamps, so the editor reimports only what changed (sync_tree, from butcher-vita).
Each rule below is a function returning {project path: bytes}; docs/pipeline.md lists them and why.
"""

import hashlib
import json
import os
import re
import shutil
import struct
import sys
from pathlib import Path

import paths

from . import progress
from .common import (
    CECIL,
    CSC,
    HERE,
    LOCAL_WORK,
    MANAGED_PATCHED,
    PROJECT,
    RENAMED,
    RIP,
    SHADER_NAME,
    SHADERS,
    STORE_SUFFIX,
    TOOLS,
    expect,
    folder_meta,
    game_data,
    game_identity,
    log,
    made_from,
    meta_of,
    require,
    run,
    stable_meta,
    walk,
)

# ---------------------------------------------------------------- sync (butcher-vita's sync_tree)


def sync_tree(source: Path, destination: Path, overlay: dict, excluded: set, step=None):
    """Mirror source into destination, with overlay's files (bytes, or a Path to copy) replacing or adding paths and excluded
    paths left out. Unchanged files keep their times. A .meta the editor generated for a file that has
    none in the source stays, so its GUID doesn't change between runs."""
    destination.mkdir(parents=True, exist_ok=True)
    present = walk(destination)
    wanted = set()
    files = walk(source)
    if step:
        step.update(0, total=len(files) + len(overlay))
    for relative, stat in files.items():
        if step:
            step.advance()
        if relative in excluded or relative in overlay:
            continue
        wanted.add(relative)
        if stat is None:
            if relative not in present:
                (destination / relative).mkdir(parents=True, exist_ok=True)
        elif not same_time(stat, present.get(relative)):
            (destination / relative).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(source / relative, destination / relative)
    for relative, content in overlay.items():
        if step:
            step.advance()
        target = destination / relative
        if isinstance(content, Path):  # a generated file to copy (padded textures), compared by size and time
            source_stat = content.stat()
            if not same_time((source_stat.st_size, source_stat.st_mtime_ns), present.get(relative)):
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(content, target)
        elif not (present.get(relative) and present[relative][0] == len(content) and target.read_bytes() == content):
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(content)
        wanted.add(relative)
        wanted.update(relative.parents)
    for relative in sorted(present, reverse=True):
        if relative in wanted or (relative.suffix == '.meta' and relative.with_suffix('') in wanted):
            continue
        path = destination / relative
        shutil.rmtree(path) if present[relative] is None else path.unlink()


def same_time(stat, other):
    return other is not None and stat[0] == other[0] and stat[1] // 10**9 == other[1] // 10**9


# ---------------------------------------------------------------- code: the game DLLs as plugins

# Unity reserves Assembly-CSharp(-firstpass) for a project's own scripts, so the game's are renamed (MRB.Game,
# MRB.Firstpass). The renamed DLLs keep their originals' .meta: assets reference a script in a DLL by the DLL's
# GUID and a fileID hashed from the class's namespace and name, never by the assembly name. Type names written
# with an assembly ("X, Assembly-CSharp") no longer resolve under these names.
# The code agent's tools/rewriter/assembly_names.py holds the names, the plugins left out and MrbCompat's GUID;
# this stage uses it. When tools/rewrite.py exists, its output (patched and renamed, plus MrbCompat.dll) is the
# plugins; until then RenameAssemblies.cs only renames the original DLLs.
sys.path.insert(0, str(TOOLS / 'rewriter'))
import assembly_names  # noqa: E402

RENAMES = assembly_names.RENAMED
PLUGINS = assembly_names.WRITTEN  # by their original names
DROPPED = assembly_names.DROPPED  # Assembly-UnityScript, Rewired_Windows_Lib, XInputDotNetPure, Sony*, AssetRipper's facades
REWRITE = TOOLS / 'rewrite.py'  # the code agent's CLI: rewrite.py <Managed dir> <out dir>
RENAMER = LOCAL_WORK / 'bin' / 'RenameAssemblies.exe'  # compiled from this checkout's RenameAssemblies.cs
# A 5.3 PluginImporter .meta for a DLL the export doesn't have (MrbCompat): every platform, as the export's.
PLUGIN_META = """fileFormatVersion: 2
guid: {guid}
PluginImporter:
  name:
  iconMap: {{}}
  executionOrder: {{}}
  isPreloaded: 0
  platformData:
    Any:
      enabled: 1
      settings: {{}}
    Editor:
      enabled: 0
      settings:
        DefaultValueInitialized: true
  output:
    pluginType: 0
  userData:
  assetBundleName:
  assetBundleVariant:
"""


def compile_renamer():
    source = HERE / 'RenameAssemblies.cs'
    stamp = RENAMER.with_suffix('.stamp')
    digest = hashlib.sha256(source.read_bytes()).hexdigest()
    if RENAMER.exists() and stamp.exists() and stamp.read_text() == digest:
        return
    RENAMER.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(CECIL, RENAMER.parent / CECIL.name)
    run('Compiling RenameAssemblies', [CSC, '/nologo', '/target:exe', f'/r:{CECIL}', f'/out:{RENAMER}', source], 'csc-rename')
    stamp.write_text(digest)


def check_reused_code():
    """--reuse-code in a worktree: work/managed is the worktree's own (tools/paths.py), there only once this
    worktree's project stage has rewritten the code. The main checkout's is never borrowed, and in the main checkout
    nothing changes."""
    if paths.IN_WORKTREE and not MANAGED_PATCHED.is_dir():
        sys.exit(f'--reuse-code: no {MANAGED_PATCHED} in this worktree yet; run the project stage without --reuse-code')


def plugin_dlls(game: Path, reuse_code=False):
    """{original name: DLL to use}: tools/rewrite.py's output when it exists, else the renamed originals.
    tools/rewrite.py writes into work/managed.new, which replaces work/managed only when it succeeds, so a failed
    run leaves the last good DLLs. reuse_code (--reuse-code): skip rewrite.py and take work/managed as it is."""
    managed = game_data(game) / 'Managed'
    if REWRITE.exists():
        if reuse_code:
            check_reused_code()
            if made_from(MANAGED_PATCHED) not in (None, paths.game_identity(game)):
                sys.exit(f'--reuse-code: {MANAGED_PATCHED} was made from another release of the game than {game}; '
                         'run the project stage without --reuse-code')
            log(f'Code: reusing the last tools/rewrite.py output in {MANAGED_PATCHED} (--reuse-code)')
        else:
            fresh = MANAGED_PATCHED.with_name(MANAGED_PATCHED.name + '.new')
            if fresh.exists():
                shutil.rmtree(fresh)
            run('Patching the game DLLs (tools/rewrite.py)', ['uv', 'run', REWRITE, managed, fresh], 'rewrite')
            # The game the DLLs came from, which the builder checks (common.check_made_from)
            record = paths.stamp(game=paths.game_identity(game))
            (fresh / paths.STAMP).write_text(json.dumps(record, indent=1), encoding='utf-8', newline='\n')
            if MANAGED_PATCHED.exists():
                shutil.rmtree(MANAGED_PATCHED)
            fresh.rename(MANAGED_PATCHED)
        dlls = {assembly_names.original_name(p.stem): p for p in sorted(MANAGED_PATCHED.glob('*.dll'))}
        missing = [n for n in [*PLUGINS, assembly_names.COMPAT] if n not in dlls]
        if missing:
            sys.exit(f'tools/rewrite.py did not write {missing} into {MANAGED_PATCHED}')
        log('Code: patched by tools/rewrite.py: ' + ', '.join(p.name for p in dlls.values()))
        return dlls
    log('Code: tools/rewrite.py not there; the original DLLs, renamed only')
    compile_renamer()
    if RENAMED.exists():
        shutil.rmtree(RENAMED)
    run(
        'Renaming the game assemblies',
        [RENAMER, managed, RENAMED, ','.join(f'{a}={b}' for a, b in RENAMES.items()), ','.join(PLUGINS)],
        'rename',
    )
    return {name: RENAMED / f'{assembly_names.new_name(name)}.dll' for name in PLUGINS}


# The game's script execution orders (MonoScript.m_ExecutionOrder in globalgamemanagers) go into the
# plugins' .meta, as the editor writes a DLL's (butcher-vita: without them scripts ran in no fixed order).
# This game sets them for 2 classes in Assembly-CSharp, 2 in -firstpass and 1 in Rewired_Core (and 1 in uGUI,
# the editor's own DLL, which keeps its own).
EXECUTION_ORDER = re.compile(rb'^(  executionOrder:) \{\}\r?\n', re.MULTILINE)


def execution_orders(game: Path):
    import UnityPy

    data = game_data(game)
    env = UnityPy.load(str(data / 'globalgamemanagers'), str(data / 'globalgamemanagers.assets'))
    orders = {}
    for obj in env.objects:
        if obj.type.name != 'MonoScript':
            continue
        script = obj.read()
        if script.m_ExecutionOrder:
            name = f'{script.m_Namespace}.{script.m_ClassName}' if script.m_Namespace else script.m_ClassName
            orders.setdefault(script.m_AssemblyName.removesuffix('.dll'), {})[name] = script.m_ExecutionOrder
    return orders


def with_execution_order(meta: bytes, orders: dict, name: str):
    if not orders:
        return meta
    lines = b''.join(f'    {cls}: {order}\n'.encode() for cls, order in sorted(orders.items()))
    meta, count = EXECUTION_ORDER.subn(lambda m: m[1] + b'\n' + lines, meta, count=1)
    if not count:
        sys.exit(f'{name}.dll.meta has no empty executionOrder for the script orders')
    return meta


def plugin_overlay(exported: Path, game: Path, reuse_code=False):
    """The plugins in Assets/Plugins, each renamed one with the export's .meta of its original and MrbCompat with
    COMPAT_GUID; and the exported plugin files they replace or that are left out (DROPPED). Native Windows
    plugins: the export has none (CSteamworks, XInputInterface and steam_api64 stay in the game folder)."""
    plugins = exported / 'Assets' / 'Plugins'
    relative = Path('Assets') / 'Plugins'
    excluded = {relative / p.name for p in plugins.iterdir() if p.is_file()}
    known = {p.stem for p in plugins.glob('*.dll')}
    unexpected = known - set(PLUGINS) - set(DROPPED)
    if unexpected or [p for p in plugins.iterdir() if p.is_dir()]:
        sys.exit(f'The export has plugins the pipeline has no rule for: {sorted(unexpected)} (assembly_names)')
    orders = execution_orders(game)
    overlay = {}
    for original, dll in plugin_dlls(game, reuse_code).items():
        if original == assembly_names.COMPAT:
            meta = PLUGIN_META.format(guid=assembly_names.COMPAT_GUID).encode()
        else:
            meta = with_execution_order(meta_of(plugins / f'{original}.dll').read_bytes(), orders.get(original, {}), original)
        overlay[relative / dll.name] = dll.read_bytes()
        overlay[meta_of(relative / dll.name)] = meta
    names = sorted(p.stem for p in overlay if p.suffix == '.dll')
    log(f'Plugins: {", ".join(names)}; left out {", ".join(sorted(known & set(DROPPED)))}')
    log('Script execution orders: ' + ', '.join(f'{n} {len(c)}' for n, c in sorted(orders.items())))
    return overlay, excluded, names


def link_xml(assemblies):
    """IL2CPP's linker keeps the game's assemblies whole: scripts are found by name from the data."""
    lines = ['<linker>', *(f'  <assembly fullname="{name}" preserve="all"/>' for name in sorted(assemblies)), '</linker>', '']
    path = Path('Assets') / 'link.xml'
    return {path: '\n'.join(lines).encode(), meta_of(path): stable_meta('asset', 'link.xml', 'TextScriptImporter').encode()}


# ---------------------------------------------------------------- textures

# The memory-budget agent's rules (tools/budget, docs/memory.md), applied by textures.py. They replace this stage's
# first rule (POT padding of DXT sprite sheets, halved): pixel art is reduced to one texel per art pixel, painted art
# halved, both padded to power-of-two sides for DXT (the 5.3 PSP2 importer gives NPOT textures ARGB32).
from .textures import texture_overlay  # noqa: E402

# ---------------------------------------------------------------- audio

# PS Vita overrides in every AudioImporter .meta (platformSettingOverrides, keyed by BuildTargetGroup.PSP2 = 18,
# probed with the editor): HEVAG (5), the Vita's hardware ADPCM; clips of STREAM_SECONDS or longer stream (2),
# the rest stay compressed in memory (1) and decode at little cost (as Butcher's and Huntdown's ports measured).
STREAM_SECONDS = 30
PSP2_GROUP = 18
OVERRIDES = re.compile(r'^  platformSettingOverrides:(?: \{\})?\n((?:    .*\n)*)', re.MULTILINE)


def clip_info(path: Path):
    import soundfile

    try:
        info = soundfile.info(str(path))
        return info.duration, info.channels, info.samplerate
    except RuntimeError:
        return 0.0, 1, 0


def audio_overlay(exported: Path):
    """The PSP2 override of every AudioImporter .meta, from the budget rules (rules.vita_audio_settings): HEVAG;
    30 s or longer streamed, the rest compressed in memory at 32 kHz at most."""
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
        seconds, channels, frequency = clip_info(clip)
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


# AssetRipper writes 89 of the 147 PCM clips with 0 for the RIFF and data chunk sizes (the samples follow).
# The 5.3 importer's FSBTool then fails ("Failed decoding audio clip") and the clip imports empty. The sizes are
# set from the file's length; nothing else changes.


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


# ---------------------------------------------------------------- audio mixers
# FMOD mixes in software on the PS Vita, and its mixer thread kept CPU 2 at 89% in Level 0-1 with 4-9 sounds
# playing (MRB_THREADS, docs/perf.md "Sound crackle"). The game's 14 mixers hold DSP effects (the Master mixer, always
# running, has a compressor, two ParamEQs, two SFX Reverbs, a Pitch Shifter, a Chorus and filters). MIXER_BYPASS names
# the effects (m_EffectName) whose controllers get m_Bypass: 1; MRB_MIXER_BYPASS (comma-separated names, "none" for
# none) overrides it for a measurement build.
# Measured (docs/perf.md "Sound crackle"): bypassing the reverbs and the modulation effects takes the mixer thread from
# 89-90% (saturated: it crackles) to 48-51% of a CPU in Level 0-1. The EQs, compressor, filters and pitch shifter
# stay: together they cost little once the mixer has headroom.
MIXER_BYPASS: tuple = ('SFX Reverb', 'Chorus', 'Echo', 'Flange', 'Distortion')
SEPARATOR = '\n--- '  # between a Unity YAML file's objects


def mixer_overlay(exported: Path):
    names = MIXER_BYPASS
    value = os.environ.get('MRB_MIXER_BYPASS')
    if value is not None:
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


# ---------------------------------------------------------------- shaders (the shader agent's hook)


# work/shaders/index.json maps each translated file to its shader's name, asset name, source file and path ID.
# AssetRipper names each exported shader after its asset; assets of one name get _0, _1, ... in path ID order
# (checked: resources.assets' two "Sprites-Diffuse", path 449 -> Sprites-Diffuse.shader, 520 -> Sprites-Diffuse_0,
# by the materials that use each). Shader names repeat (three objects are "Sprites/Diffuse", one of them the asset
# NegativeShader), so placeholders are matched by asset name and path ID, never by the Shader "<name>" line alone.
# A placeholder stays where the export put it: the 2dxFX shaders are under Assets/Resources, as Shader.Find needs.
GPU_SHADER_FILE_ID = 4800000  # a .shader asset's main object in a material's m_Shader


def current_shaders(game: Path):
    """Translate the shaders into this checkout's work/shaders[-gog] when they are missing, made from another release
    of the game, or (in a worktree) from other sources: the stamp (translate.py's .mrb-source.json) holds the hash of
    the sources and the game it read, and a partial run (shader names given) doesn't count. About 5-10 s. The main
    checkout's Steam work/shaders, the shader agent's last published translation, is used as it is unless it records
    another game."""
    sys.path.insert(0, str(TOOLS / 'shaders'))
    import translate

    record = paths.read_stamp(SHADERS / paths.STAMP)
    current = game_identity()
    other_game = bool(record and record.get('game')) and made_from(SHADERS) != current
    if not paths.IN_WORKTREE and SHADERS.is_dir() and not other_game and (record or not STORE_SUFFIX):
        return
    fresh_enough = record and record.get('game') and record.get('digest') == translate.source_digest()
    if fresh_enough and not other_game and not record.get('names'):
        return
    if other_game:
        why = f'made from the {record["game"].get("source")} release'
    else:
        why = 'from other sources' if record else 'missing or unstamped'
    log(f"Shaders: {SHADERS} is {why}; translating this checkout's tools/shaders")
    fresh = SHADERS.with_name(SHADERS.name + '.new')
    if fresh.exists():
        shutil.rmtree(fresh)
    data = game_data(game)
    run(
        'Translating the shaders (tools/shaders/translate.py)',
        ['uv', 'run', TOOLS / 'shaders' / 'translate.py', '--game', data, '--out', fresh],
        'translate',
    )
    if SHADERS.exists():
        shutil.rmtree(SHADERS)
    fresh.rename(SHADERS)


def shader_overlay(exported: Path, game: Path):
    """work/shaders/*.shader (the shader agent's translations) over the AssetRipper placeholders they translate;
    each placeholder's .meta (its GUID, which the materials reference) stays."""
    current_shaders(game)
    index_path = SHADERS / 'index.json'
    if not index_path.exists():
        log('Shaders: work/shaders/index.json not there yet; AssetRipper placeholders stay')
        return {}
    index = json.loads(index_path.read_text(encoding='utf-8'))
    placeholders = {
        relative.stem: Path('Assets') / relative
        for relative, stat in walk(exported / 'Assets').items()
        if stat is not None and relative.suffix == '.shader'
    }
    groups = {}
    for name, entry in index.items():
        groups.setdefault(entry['asset'], []).append((entry['file'], entry['pathID'], name, entry))
    overlay, missing, mismatched, targets = {}, [], [], {}
    for asset, entries in groups.items():
        entries.sort()
        for position, (file, path_id, name, entry) in enumerate(entries):
            stem = asset if position == 0 else f'{asset}_{position - 1}'
            target = placeholders.get(stem)
            source = SHADERS / name
            if target is None or not source.exists():
                missing.append(f'{name} -> {stem}')
                continue
            head = (exported / target).read_text(encoding='utf-8', errors='replace')[:400]
            found = SHADER_NAME.search(head)
            if not found or found[1] != entry['shader']:
                mismatched.append(f'{name}: placeholder {target.name} is {found[1] if found else "?"!r}')
                continue
            overlay[target] = source.read_bytes()
            targets[(file, path_id)] = target
    check_duplicate_shaders(exported, game, groups, targets)
    if missing or mismatched:
        sys.exit(f'Shaders: no placeholder for {missing}; wrong name {mismatched}')
    unused = sorted(p.name for p in SHADERS.glob('*.shader') if p.name not in index)
    log(f'Shaders: {len(overlay)} translated over placeholders' + (f'; not in index.json: {unused}' if unused else ''))
    return overlay


def check_duplicate_shaders(exported: Path, game: Path, groups: dict, targets: dict):
    """For asset names that repeat, check the path ID order rule with the game's materials in the same file:
    a material that uses path ID p in the game must use the placeholder chosen for p in the export."""
    import UnityPy

    files = {file for entries in groups.values() if len(entries) > 1 for file, *_ in entries}
    checked = 0
    for file in sorted(files):
        wanted = {pid for (f, pid) in targets if f == file}
        env = UnityPy.load(str(game_data(game) / file))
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
                sys.exit(f'Shaders: {mats[0].name} uses {file} path {shader.m_PathID} in the game, but not '
                         f'{targets[(file, shader.m_PathID)].name} in the export: the duplicate naming rule is wrong')
            checked += 1
    if files:
        log(f'Shaders: duplicate asset names checked against {checked} materials in {", ".join(sorted(files))}')


# ---------------------------------------------------------------- settings and editor scripts

EDITOR_SCRIPTS = Path('Assets') / 'Editor' / 'MrbPipeline'


def editor_scripts():
    overlay = folder_meta(EDITOR_SCRIPTS)
    for source in sorted((TOOLS / 'unity').glob('*.cs')):
        overlay[EDITOR_SCRIPTS / source.name] = source.read_bytes()
        overlay[meta_of(EDITOR_SCRIPTS / source.name)] = stable_meta('script', source.name, 'MonoImporter').encode()
    return overlay


# Unity's own settings the Vita needs, in ProjectSettings.asset. The build script (tools/unity/MrbBuild.cs)
# sets the rest through the API (content ID, short title, memory expansion, IL2CPP), which it must do anyway.
SETTING_RULES = {
    # The export's save data quota is 0, which the Vita build refuses; 10 MB as Huntdown's port has.
    'psp2SaveDataQuota': '10240',
    # Mode C: a faster GPU clock, giving up the camera (The Drifter's port).
    'psp2PowerMode': '2',
    # .NET 2.0, not Subset: the saves use BinaryFormatter (docs/code.md). The export already has 1; kept explicit.
    'apiCompatibilityLevel': '1',
}


def settings_overlay(exported: Path):
    relative = Path('ProjectSettings') / 'ProjectSettings.asset'
    text = (exported / relative).read_text(encoding='utf-8')
    for key, value in SETTING_RULES.items():
        text, count = re.subn(rf'^(  {key}:).*$', rf'\g<1> {value}', text, flags=re.MULTILINE)
        if count != 1:
            sys.exit(f'ProjectSettings has {count} entries for {key}')
    text = batching_rule(text, relative)
    return {relative: text.encode('utf-8'), **network_manager_overlay(exported), **quality_overlay(exported)}


# Static and dynamic batching for PSP2, as the PC game has them (its BuildSettings: enableDynamicBatching 1).
# AssetRipper exports `m_BuildTargetBatching: []`, so the PSP2 build fell back to Unity's default with dynamic
# batching off, and every sprite was its own draw with its own material setup: on the console 30 of Level 4-3's
# 37 ms of "prerender" was that per-renderer work. The entry is what the 5.3.6p5 editor writes for
# PlayerSettings.SetBatchingForPlatform(BuildTarget.PSP2, 1, 1) (probed in a throwaway project). Dynamic batching
# only merges consecutive draws with the same material and sorting, so the picture doesn't change.
BATCHING = '  m_BuildTargetBatching:\n  - m_BuildTarget: PSP2\n    m_StaticBatching: 1\n    m_DynamicBatching: 1\n'


def batching_rule(text: str, relative: Path):
    text, count = re.subn(r'^  m_BuildTargetBatching: \[\]\n', BATCHING, text, flags=re.MULTILINE)
    if count != 1:
        sys.exit(f"{relative}: m_BuildTargetBatching is not the export's empty list; the batching rule needs a look")
    log('Batching: PSP2 static and dynamic batching on')
    return text


# The export's QualitySettings give PSP2 Unity's stock default for a new platform, level 2 ("Simple": 1 pixel
# light, no vsync), while the PC game runs Standalone's level 5 ("Fantastic": 4 pixel lights, vsync), as its PS4
# build did. The game never sets a quality level. With 1 pixel light, the scenes' other Auto lights fall to
# vertex and SH lighting, which on a sprite quad lights only its 4 corners: lit scenes (Level 7-1's two world
# lights) drew washed out in Vita3K. The PS Vita takes Standalone's level.
PER_PLATFORM_QUALITY = re.compile(r'^  m_PerPlatformDefaultQuality:\n((?:    .*\n)*)', re.MULTILINE)


def quality_overlay(exported: Path):
    relative = Path('ProjectSettings') / 'QualitySettings.asset'
    text = (exported / relative).read_text(encoding='utf-8')
    block = require(PER_PLATFORM_QUALITY.search(text), relative, 'm_PerPlatformDefaultQuality')
    standalone = require(re.search(r'^    Standalone: (\d+)$', block[1], re.MULTILINE), relative, 'Standalone quality')[1]
    new_block, count = re.subn(r'^(    PSP2:) \d+$', rf'\g<1> {standalone}', block[1], flags=re.MULTILINE)
    if count != 1:
        sys.exit(f'{relative}: {count} PSP2 entries in m_PerPlatformDefaultQuality')
    log(f'Quality: PSP2 default quality level set to Standalone\'s ({standalone})')
    return {relative: (text[: block.start(1)] + new_block + text[block.end(1) :]).encode('utf-8')}


# The export's NetworkManager.asset (legacy networking) lists 196 of the game's prefabs in m_AssetToPrefab, the
# Network.Instantiate registry; no prefab or scene has a NetworkView and the PC build's globalgamemanagers.assets
# is 82 KB. The build makes everything a global manager references part of globalgamemanagers.assets, which the
# player loads whole at boot: 2130 textures (555 MB), 1099 clips and 1689 GameObjects, and the Vita ran out of
# memory ~1 s after opening it (ksceKernelAllocMemBlock SCE_KERNEL_ERROR_NO_MEMORY). The table is emptied.
ASSET_TO_PREFAB = re.compile(r'^  m_AssetToPrefab:\n((?:    .*\n)*)', re.MULTILINE)


def network_manager_overlay(exported: Path):
    relative = Path('ProjectSettings') / 'NetworkManager.asset'
    text = (exported / relative).read_text(encoding='utf-8')
    match = require(ASSET_TO_PREFAB.search(text), relative, 'm_AssetToPrefab table')
    log(f'NetworkManager: {len(match[1].splitlines())} prefabs dropped from m_AssetToPrefab')
    return {relative: (text[: match.start()] + '  m_AssetToPrefab: {}\n' + text[match.end() :]).encode('utf-8')}


# ---------------------------------------------------------------- duplicate fileIDs in prefabs

# AssetRipper gives a prefab's objects IDs of the form class * 100000 + n, and in GlobalObject.prefab two pairs
# of MonoBehaviours got the same ID (two YAML documents with one anchor). Unity then lists the component under
# two GameObjects, flags it HideAndDontSave, and the build stops ("An asset is marked with HideFlags.DontSave but
# is included in the build", "unsupported data on target platform"). The second document of a pair gets a new
# ID, and each reference to the old one is given to the document it meant: the one on the referrer's own
# GameObject; else the one of the expected kind (Selectable navigation -> not a Text, Graphic/text fields -> a
# Text); else the one whose GameObject's name shares a word with the field's name (text_label_down -> "4-Down").
# A reference none of these settles stops the stage.
UI_TEXT_SCRIPT = 'fileID: 708705254, guid: f5f67c52d1564df4a8936ccd202a3bd8'  # UnityEngine.UI.Text in the export
DOC = re.compile(r'^--- !u!(\d+) &(-?\d+)( stripped)?\n', re.MULTILINE)


def words(name: str):
    return {w for w in re.split(r'[^a-z]+', re.sub(r'([a-z])([A-Z])', r'\1 \2', name).lower()) if len(w) > 2}


def fix_duplicate_ids(text: str, name: str):
    heads = list(DOC.finditer(text))
    docs = [(m[1], m[2], m.start(), heads[i + 1].start() if i + 1 < len(heads) else len(text)) for i, m in enumerate(heads)]
    seen, duplicates = {}, {}
    for cls, anchor, start, end in docs:
        if anchor in seen:
            duplicates.setdefault(anchor, [seen[anchor]]).append((cls, start, end))
        else:
            seen[anchor] = (cls, start, end)
    if not duplicates:
        return text, 0
    used = {int(a) for _, a, _, _ in docs}
    owner = {}  # doc start -> its m_GameObject
    names = {}  # GameObject anchor -> m_Name
    for cls, anchor, start, end in docs:
        body = text[start:end]
        if go := re.search(r'^  m_GameObject: \{fileID: (-?\d+)\}', body, re.MULTILINE):
            owner[start] = go[1]
        if cls == '1' and (n := re.search(r'^  m_Name: (.*)$', body, re.MULTILINE)):
            names[anchor] = n[1]
    edits = []  # (start, end, replacement) in the original text
    for anchor, candidates in duplicates.items():
        new_ids = [anchor]
        for cls, start, _end in candidates[1:]:
            fresh = int(anchor) + 1
            while fresh in used:
                fresh += 1
            used.add(fresh)
            new_ids.append(str(fresh))
            edits.append((start, start + len(DOC.match(text, start)[0]), f'--- !u!{cls} &{fresh}\n'))
        info = [(new, owner[start], UI_TEXT_SCRIPT in text[start:end]) for new, (_c, start, end) in zip(new_ids, candidates)]
        for ref in re.finditer(rf'\{{fileID: {anchor}\}}', text):
            doc = next(d for d in docs if d[2] <= ref.start() < d[3])
            line = text[text.rfind('\n', 0, ref.start()) + 1 : ref.start()]
            if doc[0] == '1':  # a GameObject's component list: the component that names it as its GameObject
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
                    choice = [i for i in choice if words(field) & words(names.get(i[1], ''))]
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
        new, count = fix_duplicate_ids(text, relative.name)
        if count:
            overlay[path] = new.encode('utf-8')
            fixed.append(f'{relative.name} {count}')
    log(f'Prefabs: duplicate object IDs renumbered in {", ".join(fixed) or "none"}')
    return overlay


# ---------------------------------------------------------------- Rewired joystick maps (the code agent's rule)


def rewired_overlay(exported: Path, overlay: dict):
    """The Input Manager prefab with a PS Vita copy of each template joystick map
    (tools/rewriter/rewired_assets.py, docs/code.md), applied to the export's text so a rerun regenerates it."""
    import rewired_assets

    relative = rewired_assets.INPUT_MANAGER
    text = overlay[relative].decode('utf-8') if relative in overlay else (exported / relative).read_text(encoding='utf-8')
    new = rewired_assets.rewired_vita_maps(text)
    if new is None:
        sys.exit(f'{relative}: no Rewired template joystick maps for the PS Vita copies')
    log(f'Rewired: PS Vita joystick maps added to {relative.name}')
    return {relative: new.encode('utf-8')}


# ---------------------------------------------------------------- cameras that never clear

# Two scenes' main cameras clear nothing (m_ClearFlags 4, "Don't Clear"): Level 4-4 and Level 7-2. Every other
# scene's camera clears to solid black (2). On the PS Vita those two scenes drew a black screen, HUD included,
# from their first frame to their last, while the game ran (Vita3K, every build). The camera renders into a
# temporary target for its image effects, and on the Vita that target's depth starts with whatever it held, so the
# sprites fail the depth test. The PC's frame buffer starts cleared once. The sprites and particles don't write
# depth and the backgrounds cover the screen, so clearing to the camera's black background each frame changes
# nothing the PC game shows.
CLEAR_NOTHING = re.compile(r'^(  m_ClearFlags:) 4$', re.MULTILINE)
CLEAR_NOTHING_SCENES = {'Level 4-4', 'Level 7-2'}


def camera_clear_overlay(exported: Path, overlay: dict):
    result = {}
    for scene in sorted((exported / 'Assets' / 'Scenes').glob('*.unity')):
        relative = scene.relative_to(exported)
        text = overlay[relative].decode('utf-8') if relative in overlay else scene.read_text(encoding='utf-8')
        new, count = CLEAR_NOTHING.subn(r'\g<1> 2', text)
        if count:
            result[relative] = new.encode('utf-8')
    found = {p.stem for p in result}
    if found != CLEAR_NOTHING_SCENES:
        sys.exit(f'Cameras that clear nothing: {sorted(found)}, expected {sorted(CLEAR_NOTHING_SCENES)}')
    log(f'Cameras: "Don\'t Clear" set to solid colour in {", ".join(sorted(found))}')
    return result


# ---------------------------------------------------------------- left out of the project

# The splash videos (Ogg Theora MovieTextures). The PS Vita player has no MovieTexture; the rewriter's
# ReplaceMovieTexture skips their playback there, and with the assets gone SplashScreen's movies are null and it
# goes straight to the menu (its own check). Showing them would need PSVitaVideoPlayer and MP4 copies.
MOVIES = Path('Assets') / 'MovieTexture'


def excluded_assets(exported: Path):
    files = {MOVIES / p.name for p in (exported / MOVIES).iterdir()} if (exported / MOVIES).exists() else set()
    expect(len(files), 4, 'splash video files left out')
    return files | {MOVIES, meta_of(MOVIES)}


# ---------------------------------------------------------------- assemble

INPUTS = '.mrb-inputs.json'


def assemble(game: Path, project: Path = PROJECT, reuse_code=False):
    exported = RIP / 'ExportedProject'
    if not (exported / 'ProjectSettings' / 'ProjectVersion.txt').exists():
        sys.exit(f'No export at {exported}; run the rip stage first')
    plugins, excluded, assemblies = plugin_overlay(exported, game, reuse_code)
    overlay = {**plugins, **link_xml(assemblies)}
    excluded |= excluded_assets(exported)
    rule_list = (texture_overlay, audio_overlay, wav_overlay, mixer_overlay, shader_overlay, settings_overlay, duplicate_id_overlay)
    with progress.step('Asset rules', total=len(rule_list) + 1) as rules:
        for rule in rule_list:
            rules.note(rule.__name__)
            overlay.update(rule(exported, game) if rule in (shader_overlay, texture_overlay) else rule(exported))
            rules.advance()
        overlay.update(rewired_overlay(exported, overlay))  # after duplicate_id_overlay: both edit GlobalObject.prefab
        overlay.update(camera_clear_overlay(exported, overlay))
        # On-demand characters (the code agent's tools/rewriter/character_assets.py, docs/code.md): the 8 character
        # and spawn prefabs move to Resources/MrbPlayers (same GUIDs) and the 45 level scenes' GameManager drops its
        # references to them, so only the played characters load. Last among the scene rules: it takes their text.
        import character_assets

        cleared = character_assets.add_to(exported, overlay, excluded)
        log(f'Characters: 8 prefabs to Resources/MrbPlayers, {cleared} scenes cleared')
    overlay.update(editor_scripts())
    # Which checkout's sources the project holds, written before the first change to it: a stage that fails or is
    # killed from here on leaves "complete": false naming this checkout, which the build stage refuses in every
    # checkout, instead of the last owner's record over a half-synchronized project.
    inputs = {'overlay files': len(overlay), **paths.stamp()}
    write_inputs(project, {**inputs, 'complete': False})
    log(f'Synchronizing {project}')
    with progress.step(f'Synchronizing {project.name}') as step:
        for part in ('Assets', 'ProjectSettings'):
            step.note(part)
            sync_tree(
                exported / part,
                project / part,
                {k.relative_to(part): v for k, v in overlay.items() if k.parts[0] == part},
                {k.relative_to(part) for k in excluded if k.parts[0] == part},
                step,
            )
    # PS Vita prompt art (the code agent's tools/rewriter/prompt_assets.py): 13 textures redrawn in the synced
    # project, in place (the sync restores the export's copies first, so every run redraws them).
    import prompt_assets

    written = prompt_assets.apply(project, exported)
    log(f'Prompts: {len(written)} textures redrawn with PS Vita glyphs')
    # The project now holds this checkout's sources; the build stage builds it only for this checkout.
    write_inputs(project, {**inputs, 'complete': True})
    log(f'Project ready: {project}')


def write_inputs(project: Path, record: dict):
    """Replace the project's record at once (a reader never sees half a file)."""
    project.mkdir(parents=True, exist_ok=True)
    fresh = project / (INPUTS + '.new')
    fresh.write_text(json.dumps(record, indent=1), encoding='utf-8')
    os.replace(fresh, project / INPUTS)
