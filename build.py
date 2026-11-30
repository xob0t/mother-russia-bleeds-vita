"""Build Mother Russia Bleeds for the PS Vita from your copy of the game: set up, then run the pipeline.

    uv run build.py                 # builds/mrb-vita.vpk, built without the Unity editor
    uv run build.py --unity         # the same, built by the Unity 5.3.6p5 editor
    uv run build.py --dry-run       # print the setup and pipeline commands, run nothing

Runs tools/setup.py (it installs what is missing and skips what is there), then tools/pipeline.py all under the
vita-build lock (tools/lock.py), waiting for another build to finish first. docs/build.md has the details.
"""

import argparse
import os
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT / 'tools'))

from pipeline import progress  # noqa: E402

LOCK_NOT_TAKEN = 75  # lock.py run's exit code when the lock stayed held


def environment():
    """This process's variables, with the SDK's that setup has just set for the user winning over this shell's.
    The game is never taken from there: --game (passed to the pipeline) or this shell's MRB_GAME pick it."""
    env = dict(os.environ)
    if os.name == 'nt':
        import winreg

        for name in ('SCE_PSP2_SDK_DIR', 'SCE_ROOT_DIR'):
            try:
                with winreg.OpenKey(winreg.HKEY_CURRENT_USER, 'Environment') as key:
                    env[name] = winreg.QueryValueEx(key, name)[0]
            except OSError:
                pass
    return env


def main():
    parser = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    parser.add_argument('--unity', action='store_true', help='build with the Unity editor (setup installs it)')
    parser.add_argument('--game', help="the game's folder (default MRB_GAME, Steam's install, else GOG's)")
    parser.add_argument('--development', action='store_true', help='a development player')
    parser.add_argument('--skip-setup', action='store_true', help='go straight to the pipeline')
    parser.add_argument('--wait', type=int, default=6 * 3600, help='how long to wait for the build lock (s)')
    parser.add_argument('--dry-run', action='store_true', help='print the commands, run nothing')
    args = parser.parse_args()
    setup = [
        sys.executable,
        str(ROOT / 'tools' / 'setup.py'),
        *(['--unity'] if args.unity else []),
        *(['--game', args.game] if args.game else []),
    ]
    pipeline = [
        sys.executable,
        str(ROOT / 'tools' / 'pipeline.py'),
        'all',
        *(['--unity'] if args.unity else []),
        *(['--development'] if args.development else []),
        *(['--game', args.game] if args.game else []),
    ]
    locked = [
        sys.executable,
        str(ROOT / 'tools' / 'lock.py'),
        'run',
        'vita-build',
        'build.py: a full build',
        '--wait',
        str(args.wait),
        '--',
        *pipeline,
    ]
    if args.dry_run:
        if not args.skip_setup:
            print(subprocess.list2cmdline(setup))
        print(subprocess.list2cmdline(locked))
        return
    if not args.skip_setup:
        code = subprocess.run(setup, check=False).returncode
        if code:
            progress.fail('build.py: setup found something missing (above). Fix it and run uv run build.py again.')
    code = subprocess.run(locked, env=environment(), check=False).returncode
    if code == LOCK_NOT_TAKEN:
        progress.fail(
            f'build.py: another build held the vita-build lock for {args.wait} s (uv run tools/lock.py status)'
        )
    if code:
        progress.fail(
            f'build.py: the pipeline stopped (exit {code}). Fix what it says above and run it again: '
            'it picks up where it stopped.'
        )
    progress.done('Done: builds/mrb-vita.vpk (and its versioned copy, builds/mrb-vita-<date>-<time>-<sha8>.vpk)')


if __name__ == '__main__':
    main()
