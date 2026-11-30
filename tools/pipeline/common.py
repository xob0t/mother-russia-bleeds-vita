"""Paths, constants and small helpers shared by the pipeline's stages (tools/pipeline.py)."""

import hashlib
import os
import re
import subprocess
import sys
import time
from pathlib import Path

import paths
from rich.text import Text

from . import progress

# Sources from this checkout; work/, builds/ and tools/external/ from the main checkout (tools/paths.py).
ROOT = paths.CHECKOUT
TOOLS = ROOT / 'tools'
HERE = Path(__file__).resolve().parent
EXTERNAL = paths.EXTERNAL
WORK = paths.WORK
BUILDS = paths.BUILDS
LOCAL_WORK = paths.LOCAL_WORK  # what this checkout derives from its own sources (WORK in the main checkout)
ARTIFACTS = WORK / 'logs'

VERSION = '5.3.6p5'  # the game's own Unity; the port keeps it (PLAN.md, route B)
# The game: MRB_GAME, else Steam's install, else GOG's (tools/paths.py find_game; --game overrides). Read only.
GAME = paths.find_game()[0] or paths.STEAM_GAME
EDITOR = Path(os.environ['LOCALAPPDATA']) / 'Unity' / 'Editors' / VERSION / 'Editor'
UNITY = EDITOR / 'Unity.exe'
EDITOR_DATA = EDITOR / 'Data'

ASSETRIPPER = EXTERNAL / 'assetripper-2.0.0' / 'AssetRipper.GUI.Free.exe'
CECIL = EXTERNAL / 'mono.cecil-0.10.0-beta6' / 'Mono.Cecil.dll'
CSC = Path(os.environ['WINDIR']) / 'Microsoft.NET' / 'Framework64' / 'v4.0.30319' / 'csc.exe'

SOURCE = paths.game_source(GAME)  # 'Steam', 'GOG' or 'a copy', by the game's code (tools/paths.py)
# Each release has its own export, project, patched code and translated shaders: '' for Steam's, '-gog' for GOG's
# (paths.store_suffix). Switching between them redoes neither's, and the builder never mixes one's with the other's.
STORE_SUFFIX = paths.store_suffix(GAME)
RIP = WORK / f'rip-{VERSION}{STORE_SUFFIX}'
PROJECT = WORK / f'mrb-{VERSION}-vita{STORE_SUFFIX}'
# This checkout's own, so a worktree's project stage never replaces the main checkout's (tools/paths.py).
MANAGED_PATCHED = LOCAL_WORK / f'managed{STORE_SUFFIX}'  # tools/rewrite.py's output (the code agent's patched DLLs)
RENAMED = LOCAL_WORK / f'managed-renamed{STORE_SUFFIX}'  # the game DLLs as project plugins (rename stage)
SHADERS = LOCAL_WORK / f'shaders{STORE_SUFFIX}'  # the shader agent's translated .shader files
BUILD = BUILDS / 'mrb-vita'
VPK = BUILDS / 'mrb-vita.vpk'

TITLE_ID = 'MRBV00001'
CONTENT_ID = f'IV0000-{TITLE_ID}_00-0000000000000000'


def game_data(game: Path = GAME) -> Path:
    """The game's <name>_Data folder: in the folder itself (Steam, a copy) or in GOG's windows_x64."""
    player = paths.game_player(game)
    data = next(player.glob('*_Data'), None) if player else None
    if data is None:
        sys.exit(f'No <name>_Data folder in {game} (nor in its windows_x64): set MRB_GAME or pass --game')
    return data


def game_identity():
    """The game's identity (paths.game_identity): what outputs made from it record."""
    return paths.game_identity(GAME)


def made_from(folder: Path):
    """The game identity an output folder's stamp records, or None."""
    return (paths.read_stamp(folder / paths.STAMP) or {}).get('game')


def check_made_from(folder: Path, what: str, legacy_ok: bool = False):
    """Stop unless folder (patched code, translated shaders) was made from this game: its stamp's game identity
    must be GAME's. legacy_ok: a stamp without one (made before the stamps had it) passes, for Steam's folders."""
    if not folder.is_dir():
        progress.fail(
            f'{what}: no {folder}. Run the project stage for this game first: '
            f'uv run tools/pipeline.py project --game "{GAME}"'
        )
    recorded = made_from(folder)
    if recorded is None:
        if legacy_ok and not STORE_SUFFIX:
            return
        progress.fail(
            f'{what}: {folder} has no record of the game it was made from. Run the project stage again: '
            f'uv run tools/pipeline.py project --game "{GAME}"'
        )
    current = game_identity()
    if {k: recorded.get(k) for k in ('code', 'managers')} != {k: current[k] for k in ('code', 'managers')}:
        progress.fail(
            f'{what}: {folder} was made from {recorded.get("source")} ({recorded.get("release") or "another release"}),'
            f' and this build reads {current["source"]} ({current["release"] or "another release"}) at {GAME}. Run '
            f'the project stage for it first: uv run tools/pipeline.py project --game "{GAME}"'
        )


def log(message):
    progress.console.print(Text.assemble((time.strftime('[%H:%M:%S]'), 'dim'), ' ', str(message)))


def run(name, command, log_name=None, cwd=None, check=True):
    """Run a tool under a progress step; its output goes to work/logs/tools/<log_name>.log."""
    log_path = ARTIFACTS / 'tools' / f'{log_name or Path(str(command[0])).stem}.log'
    return progress.run(name, command, log_path, cwd=cwd, check=check)


def file_hash(path: Path, algorithm='sha256'):
    digest = hashlib.new(algorithm)
    with path.open('rb') as handle:
        while chunk := handle.read(1 << 20):
            digest.update(chunk)
    return digest.hexdigest()


def meta_of(path: Path) -> Path:
    """The .meta of an asset or folder (with_suffix would cut a name with dots)."""
    return path.with_name(path.name + '.meta')


def guid_for(kind, name):
    """A GUID that is the same on every run, for a generated asset of a kind and name."""
    return hashlib.md5(f'{kind}:{name}'.encode()).hexdigest()


def stable_meta(kind, name, importer):
    folder = 'folderAsset: yes\n' if kind == 'folder' else ''
    return f'fileFormatVersion: 2\nguid: {guid_for(kind, name)}\n{folder}{importer}:\n  userData:\n'


def folder_meta(folder: Path):
    return {meta_of(folder): stable_meta('folder', folder.as_posix(), 'DefaultImporter').encode()}


def walk(folder: Path):
    """{relative path: (size, mtime ns) for a file, None for a folder} of everything under folder."""
    found, folders = {}, [Path()]
    if not folder.exists():
        return found
    while folders:
        relative = folders.pop()
        with os.scandir(folder / relative) as entries:
            for entry in entries:
                path = relative / entry.name
                if entry.is_dir(follow_symlinks=False):
                    found[path] = None
                    folders.append(path)
                else:
                    stat = entry.stat(follow_symlinks=False)
                    found[path] = (stat.st_size, stat.st_mtime_ns)
    return found


def expect(count: int, minimum: int, what: str):
    """Stop when a rule that must apply matched fewer than minimum: the export changed under it."""
    if count < minimum:
        sys.exit(f'{what}: {count}, expected at least {minimum}. The export changed or the rule no longer matches.')


SHADER_NAME = re.compile(r'^\s*Shader\s+"([^"]+)"')


def editor_running_on(project: Path):
    """Whether a Unity editor has the project open (its lockfile held, or a Unity.exe with its path)."""
    lockfile = project / 'Temp' / 'UnityLockfile'
    if lockfile.exists():
        try:
            with lockfile.open('a'):
                pass
        except PermissionError:
            return True
    result = subprocess.run(
        [
            'powershell',
            '-NoProfile',
            '-Command',
            'Get-CimInstance Win32_Process -Filter "Name=\'Unity.exe\'" | ForEach-Object { $_.CommandLine }',
        ],
        capture_output=True,
        text=True,
        check=False,
    )
    opened = (re.search(r'-projectPath\s+("[^"]+"|\S+)', line, re.IGNORECASE) for line in result.stdout.splitlines())
    return any(Path(found[1].strip('"')).resolve() == project.resolve() for found in opened if found)


def require(match, path, what):
    """match, or stop naming the file when a rule's pattern found nothing in it."""
    if match is None:
        sys.exit(f'{path}: no {what}; the export changed, or the rule reads this file wrong')
    return match
