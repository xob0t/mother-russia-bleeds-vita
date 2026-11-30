"""Stage rip: AssetRipper 2.0.0 exports the game as a Unity 5.3.6p5 project (work/rip-5.3.6p5).

Taken from butcher-vita's pipeline.rip. AssetRipper runs headless; the pipeline drives its web API.
The export is cached: work/rip-<version>/mrb-rip.txt holds a hash of the game's data files (names,
sizes, dates), AssetRipper's executable and the settings, and a rerun with the same hash does nothing.
"""

import hashlib
import shutil
import socket
import subprocess
import time
import urllib.parse
import urllib.request
from pathlib import Path

from . import progress
import paths

from .common import ARTIFACTS, ASSETRIPPER, RIP, VERSION, game_data, log

RIP_SETTINGS = {
    'DefaultVersion': '0.0.0a0',
    'BundledAssetsExportMode': 'DirectExport',
    'ScriptContentLevel': 'Level2',
    'AudioExportFormat': 'Default',
    'ImageExportFormat': 'Png',
    'LightmapTextureExportFormat': 'Yaml',
    # Sprites stay in their texture's importer settings (sprite sheets), as Unity keeps them: the game can
    # load sheets with LoadAll<Sprite> and index them by position.
    'SpriteExportMode': 'Native',
    # Placeholder shaders; the shader agent's translations replace them (project stage, shader_overlay).
    'ShaderExportMode': 'Dummy',
    'TextExportMode': 'Parse',
    'ScriptLanguageVersion': 'AutoSafe',
    # The game's DLLs, not decompiled scripts: the project uses them as plugins.
    'ScriptExportMode': 'DllExportWithoutRenaming',
    'PreferOriginalTextureExtension': '',
    # No downgrade: the export is serialized for the game's own version.
    'TargetVersion': VERSION,
}
STAMP = 'mrb-rip.txt'
STARTUP_POLLS, POLL_SECONDS = 120, 0.5
REQUEST_SECONDS = 4 * 3600
EXPORT_COUNT = r'^ExportProgress : \((\d+)/(\d+)\) (?:Exporting )?'
# Files the game itself writes into its Data folder at runtime, not game data. Unity 5.3's player rewrites
# output_log.txt on every PC run (tools/run_player.py); hashing it would re-export after every run, and the
# re-export's new file dates force a full editor reimport. (Saves and crash dumps go next to the exe, and
# PlayerPrefs to the registry, so they are outside the hashed folder.)
STAMP_IGNORE = {'output_log.txt'}


def stamp_of(game: Path):
    data = game_data(game)
    files = sorted(p for p in data.rglob('*') if p.is_file() and p.relative_to(data).as_posix() not in STAMP_IGNORE)
    lines = [f'{p.relative_to(data).as_posix()} {p.stat().st_size} {p.stat().st_mtime_ns}' for p in files]
    lines.append(f'{ASSETRIPPER.name} {ASSETRIPPER.stat().st_size} {ASSETRIPPER.stat().st_mtime_ns}')
    lines.append(repr(sorted(RIP_SETTINGS.items())))
    return hashlib.sha256('\n'.join(lines).encode()).hexdigest()


def is_current(game: Path, out: Path = RIP):
    stamp = out / STAMP
    return stamp.exists() and stamp.read_text(encoding='utf-8').strip() == stamp_of(game)


def post(base, path, fields):
    data = urllib.parse.urlencode(fields).encode()
    request = urllib.request.Request(base + path, data=data, method='POST')
    with urllib.request.urlopen(request, timeout=REQUEST_SECONDS) as response:
        response.read()


def rip(game: Path, out: Path = RIP, force=False):
    if not force and is_current(game, out):
        log(f'Export is current: {out}')
        return
    stamp = stamp_of(game)
    with socket.socket() as s:
        s.bind(('127.0.0.1', 0))
        port = s.getsockname()[1]
    base = f'http://127.0.0.1:{port}'
    ARTIFACTS.mkdir(parents=True, exist_ok=True)
    server_log = ARTIFACTS / 'assetripper.log'
    started = time.time()
    with open(server_log, 'w', encoding='utf-8') as log_file:
        server = subprocess.Popen(
            [str(ASSETRIPPER), '--headless', '--port', str(port), '--log-path', str(ARTIFACTS / 'assetripper-file.log')],
            stdout=log_file,
            stderr=subprocess.STDOUT,
        )
        try:
            with progress.step('AssetRipper: starting'):
                for _ in range(STARTUP_POLLS):
                    try:
                        urllib.request.urlopen(base + '/', timeout=2)
                        break
                    except OSError:
                        time.sleep(POLL_SECONDS)
                else:
                    raise RuntimeError('AssetRipper did not start')
            post(base, '/Settings/Update', RIP_SETTINGS)
            settings = urllib.request.urlopen(base + '/Settings/Edit').read().decode()
            if f'name="TargetVersion" value="{VERSION}"' not in settings:
                raise RuntimeError('AssetRipper rejected the target version setting')
            if out.exists():
                with progress.step('Removing the last export'):
                    shutil.rmtree(out)
            # The player's folder: the game's own for Steam's, windows_x64 for GOG's (whose folder also holds the
            # x86 player: loading both would export every asset twice)
            player = paths.game_player(game) or game
            log(f'AssetRipper: loading {player}')
            with progress.following('AssetRipper: loading', server_log):
                post(base, '/LoadFolder', {'path': str(player)})
            log(f'AssetRipper: exporting to {out}')
            with progress.following('AssetRipper: exporting', server_log, pattern=EXPORT_COUNT):
                post(base, '/Export/UnityProject', {'path': str(out)})
            version_file = out / 'ExportedProject' / 'ProjectSettings' / 'ProjectVersion.txt'
            if not version_file.exists():
                raise RuntimeError(f'AssetRipper export produced no project; see {server_log}')
            log('Exported project: ' + version_file.read_text().strip() + f' in {time.time() - started:.0f}s')
            (out / STAMP).write_text(stamp + '\n', encoding='utf-8')
        finally:
            server.kill()
