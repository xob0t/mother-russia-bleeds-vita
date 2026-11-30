"""Build the PS Vita player without the Unity editor: the whole build folder, and with --vpk its VPK.

    uv run tools/builder/make.py [--out builds/mrb-vita] [--development] [--vpk <file>]

The project stage (tools/pipeline.py project) must have run: the builder reads its textures, audio and import
settings, the translated shaders (work/shaders) and the patched DLLs (work/managed), and the installed game's data
files. docs/builder.md describes how.

The folder is the editor's PC Hosted layout, which tools/package_vpk.py packages:
    mrb-vita.self                  the PS Vita IL2CPP player
    Media/                         data files, Modules (il2CppAssemblies.suprx, pthread.suprx), Metadata, Resources,
                                   Plugins (MrbClock), SymbolMap
    sce_module/                    the SDK's libc, libfios2, ... as Unity copies them
    sce_sys/                       param.sfo, icon0, pic0, LiveArea
"""

from __future__ import annotations

import argparse
import shutil
import struct
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import paths
from pipeline import progress
from pipeline.common import CONTENT_ID, TITLE_ID, TOOLS, log

from builder import data, il2cpp, unity

TITLE = 'Mother Russia Bleeds'
SHORT_TITLE = 'MR Bleeds'
SAVEDATA_QUOTA = 10240  # project.py's psp2SaveDataQuota
MEMORY_EXPANSION_109 = 12  # ATTRIBUTE2: the +109 MB mode MrbBuild.cs sets
NATIVE_PLUGINS = {'clock': ['MrbClock.suprx', 'MrbClock.suprx.b.suprx']}


def param_sfo():
    """sce_sys/param.sfo as Unity's psp2pubcmd writes it from the player settings (the editor build's, key for key)."""
    entries = [  # key, value, max length (0: an int)
        ('APP_VER', '01.00', 8), ('ATTRIBUTE', 0, 0), ('ATTRIBUTE2', MEMORY_EXPANSION_109, 0),
        ('ATTRIBUTE_MINOR', 0, 0), ('CATEGORY', 'gd', 4), ('CONTENT_ID', CONTENT_ID, 48), ('GC_RO_SIZE', 0, 0),
        ('GC_RW_SIZE', 0, 0), ('PARENTAL_LEVEL', 0, 0), ('PSP2_DISP_VER', '00.000', 8), ('PSP2_SYSTEM_VER', 0, 0),
        ('REGION_DENY', 0, 0), ('SAVEDATA_MAX_SIZE', SAVEDATA_QUOTA, 0), ('STITLE', SHORT_TITLE, 52),
        ('TITLE', TITLE, 128), ('TITLE_ID', TITLE_ID, 12), ('VERSION', '01.00', 8),
    ]  # fmt: skip
    keys, values, table = b'', b'', b''
    for key, value, size in entries:
        if isinstance(value, int):
            fmt, raw, length, size = 0x0404, struct.pack('<I', value), 4, 4
        else:
            raw = value.encode() + b'\0'
            fmt, length = 0x0204, len(raw)
            raw = raw + b'\0' * (size - len(raw))
        table += struct.pack('<HHIII', len(keys), fmt, length, size, len(values))
        keys += key.encode() + b'\0'
        values += raw
    keys += b'\0' * (-len(keys) % 4)
    key_offset = 20 + len(table)
    return (
        struct.pack('<4sIIII', b'\0PSF', 0x0101, key_offset, key_offset + len(keys), len(entries))
        + table
        + keys
        + values
    )


def layout(out: Path, development: bool):
    """The player, its modules and sce_sys, as the editor's PostProcessPSP2Player puts them."""
    player = unity.PSP2_PLAYER / ('PSP2PlayerDevelopment_Il2cpp.self' if development else 'PSP2Player_Il2cpp.self')
    shutil.copyfile(player, out / f'{out.name}.self')
    modules = out / 'sce_module'
    modules.mkdir(exist_ok=True)
    for p in sorted((unity.SDK / 'target' / 'sce_module').glob('*.suprx')):
        shutil.copyfile(p, modules / p.name)
    sys_dir = out / 'sce_sys'
    (sys_dir / 'livearea' / 'contents').mkdir(parents=True, exist_ok=True)
    for name in ('icon0.png', 'pic0.png'):
        shutil.copyfile(unity.PSP2_PLAYER / 'sce_sys' / name, sys_dir / name)
    for p in (unity.PSP2_PLAYER / 'sce_sys' / 'livearea' / 'contents').iterdir():
        shutil.copyfile(p, sys_dir / 'livearea' / 'contents' / p.name)
    (sys_dir / 'param.sfo').write_bytes(param_sfo())
    (out / 'savedata' / 'persistentdata').mkdir(parents=True, exist_ok=True)
    resources = out / 'Media' / 'Resources'
    resources.mkdir(parents=True, exist_ok=True)


def native_plugins(out: Path):
    folder = out / 'Media' / 'Plugins'
    folder.mkdir(parents=True, exist_ok=True)
    for name, files in NATIVE_PLUGINS.items():
        code = progress.run(
            f'Native plugin {name}: building',
            [sys.executable, str(TOOLS / 'native' / name / 'build.py')],
            paths.WORK / 'builder' / 'logs' / f'native-{name}.log',
            check=False,
        )
        if code:
            progress.fail(f'tools/native/{name}/build.py failed; see work/builder/logs/native-{name}.log')
        for file in files:
            shutil.copyfile(paths.LOCAL_WORK / 'native' / name / file, folder / file)
    log(f'Native plugins in {folder}: {", ".join(f for files in NATIVE_PLUGINS.values() for f in files)}')


def make(out: Path, development=False, force_code=False):
    """The build folder out (emptied first). Returns the notes of what differs from the editor's build."""
    started = time.time()
    if out.exists():
        shutil.rmtree(out)
    (out / 'Media').mkdir(parents=True)
    log(f'Builder: Unity files from {unity.DATA}, PS Vita SDK {unity.SDK}')
    for what, path in (
        ('PS Vita player', unity.PSP2_PLAYER / 'PSP2Player_Il2cpp.self'),
        ('IL2CPP', il2cpp.IL2CPP_EXE),
        ('FSBTool', unity.FSBTOOL),
        ('psp2snc', unity.PSP2SNC),
        ('psp2cgc', unity.PSP2CGC),
    ):
        if not path.exists():
            progress.fail(f'No {what} at {path}: run uv run tools/setup.py (docs/build.md)')
    with progress.display():
        notes = data.Data(out / 'Media').build()
        layout(out, development)
        native_plugins(out)
        il2cpp.build(out, development, file_count=data.file_count(out / 'Media'), force=force_code)
    log(f'Builder: {out} in {(time.time() - started) / 60:.1f} min')
    return notes


def main():
    parser = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    parser.add_argument('--out', type=Path, default=paths.BUILDS / 'mrb-vita')
    parser.add_argument('--development', action='store_true')
    parser.add_argument('--vpk', type=Path, help='also package the folder into this VPK')
    parser.add_argument('--force-code', action='store_true', help='run the stripper and il2cpp.exe again')
    args = parser.parse_args()
    notes = make(args.out, args.development, args.force_code)
    for n in notes:
        log(f'Note: {n}')
    if args.vpk:
        subprocess.run([sys.executable, str(TOOLS / 'package_vpk.py'), str(args.out), str(args.vpk)], check=True)
    progress.done(f'Done: {args.out}')


if __name__ == '__main__':
    main()
