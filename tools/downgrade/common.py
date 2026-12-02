"""Mother Russia Bleeds' build switches and GOG player-folder lookup; everything else comes from vitakit.common."""

import os
import sys
from pathlib import Path

from vitakit import common as _kit
from vitakit.common import *  # noqa: F403
from vitakit.common import Switch, add_switches


def __getattr__(name):
    return getattr(_kit, name)


def game_player(folder: Path) -> Path:
    """The folder of a game install holding the exe and *_Data: Steam puts them at the root, GOG under windows_x64."""
    folder = Path(folder)
    for candidate in (folder, folder / 'windows_x64', folder / 'windows_x86'):
        if any(candidate.glob('*_Data')):
            return candidate
    return folder


def normalize_game_cli(argv: list[str] | None = None) -> None:
    """Normalize GOG outer-folder paths in MRB_GAME and --game args before vitakit parses or validates them."""
    if env_game := os.environ.get('MRB_GAME'):
        os.environ['MRB_GAME'] = str(game_player(Path(env_game)))
    args = sys.argv if argv is None else argv
    for i, arg in enumerate(args):
        if arg == '--game' and i + 1 < len(args):
            args[i + 1] = str(game_player(Path(args[i + 1])))
        elif arg.startswith('--game='):
            args[i] = '--game=' + str(game_player(Path(arg.split('=', 1)[1])))


def mrb_game_data(folder: Path) -> Path:
    """game_data() supporting GOG's windows_x64/ layout."""
    return _kit.game_data(game_player(folder))


add_switches(
    {
        # 1: trace game calls and uncaught exceptions in a measurement build (DiagPasses.TraceGameCalls).
        'MRB_EXC_TRACE': Switch('code', '0 1', '0', '0'),
        # 1: instrument crowd hot paths for per-call timing (PerfCrowdPasses.ProfileCrowdCalls).
        'MRB_CROWD_PROFILE': Switch('code', '0 1', '0', '0'),
    },
    before='MRB_GFX_JOBS',
)
add_switches(
    {
        # Comma-separated AudioMixer effect names to bypass on the PS Vita ("none" for none; empty = default list).
        'MRB_MIXER_BYPASS': Switch('project', '', '', '', ('vita',)),
    }
)
# On Unity 2018.2 PSP2, gfx-enable-gfx-jobs=1 disables the dedicated render thread (gfxMT=False) and adds ~1 ms/frame
# to FinishFrameRendering; defaulting MRB_GFX_JOBS=off re-enables UnityGfxDeviceWorker (gfxMT=True).
_kit.BUILD_SWITCHES['MRB_GFX_JOBS'] = Switch('player', 'on off', 'off', 'off', ('vita',))
