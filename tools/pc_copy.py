"""A PC copy of the game keeps its PlayerPrefs apart from the Steam game's (docs/diag.md, "On the PC copy").

The Windows player keeps PlayerPrefs in HKCU\\Software\\<company>\\<product>, from PlayerSettings in the data folder's
globalgamemanagers. A copy with the game's company, "Le Cartel Studio", shares the Steam game's key: a harness run
writes Bot1, Player1, Syringe1, Init, Life1, scores and the window size there, and the copy's menu deletes
Player1-4 and Bot1-4, under a Steam game that may be being played. The Steam game reads Bot1 at every level spawn,
so its player 1 turned into the co-op bot (2026-11-30).

    uv run tools/pc_copy.py check <copy exe or folder>...    says which copies still have the game's company
    uv run tools/pc_copy.py rename <copy exe or folder>...   gives them COPY_COMPANY (in place, idempotent)

tools/run_player.py refuses to start a copy that still has the game's company (refuse_shared), and
tools/rewriter/pc_test.py renames every copy it patches (separate_prefs). Never point this at the Steam install.
"""

import os
import struct
import sys
from pathlib import Path

GAME_COMPANY = b'Le Cartel Studio'
COPY_COMPANY = b'MRB PC Test Copy'  # the same length: the string is replaced in place
assert len(GAME_COMPANY) == len(COPY_COMPANY)
GAME_FIELD = struct.pack('<i', len(GAME_COMPANY)) + GAME_COMPANY  # a serialized string: its length, then the bytes
COPY_FIELD = struct.pack('<i', len(COPY_COMPANY)) + COPY_COMPANY
STEAM_DATA = Path(os.environ.get('MRB_GAME') or r'C:\Program Files (x86)\Steam\steamapps\common\Mother Russia Bleeds') / 'Mother Russia Bleeds_Data'


def data_folder(path: Path) -> Path:
    """The <name>_Data folder of a player exe, of a copy's folder, or the data folder itself."""
    path = Path(path)
    if path.suffix.lower() == '.exe':
        return path.with_name(path.stem + '_Data')
    if (path / 'globalgamemanagers').exists():
        return path
    found = sorted(path.glob('*_Data'))
    return found[0] if found else path / 'Mother Russia Bleeds_Data'


def shares_steam_prefs(path: Path) -> bool:
    """Whether this copy's globalgamemanagers still holds the game's company name (its PlayerPrefs are the Steam
    game's). A player without globalgamemanagers, or with another company, is not this game's copy: False."""
    managers = data_folder(path) / 'globalgamemanagers'
    try:
        return GAME_FIELD in managers.read_bytes()
    except FileNotFoundError:
        return False


def refuse_shared(exe: Path):
    """Stops (SystemExit) before a run of a copy that shares the Steam game's PlayerPrefs."""
    if shares_steam_prefs(exe):
        sys.exit(
            f'{exe}: this copy still has the company name "{GAME_COMPANY.decode()}", so its PlayerPrefs are the Steam '
            f"game's registry key (a run would write Bot1, Player1, ... under the user's game). Rename it first: "
            f'uv run tools/pc_copy.py rename "{exe}" (or rerun tools/rewriter/pc_test.py on it). docs/diag.md, '
            f'"On the PC copy".'
        )


def separate_prefs(data: Path) -> bool:
    """Gives the copy in data (its _Data folder) the company COPY_COMPANY in place. Returns whether it changed
    anything; stops when the file is the Steam install's or holds neither name exactly once."""
    data = data_folder(data)
    path = data / 'globalgamemanagers'
    if 'steamapps' in str(path.resolve()).lower():
        sys.exit(f'{path} looks like the Steam install; point this at a copy')
    # Copies are often made with hard links (several copies share one globalgamemanagers, which is fine), and the
    # write below changes every name of the file: never one that is also the Steam install's.
    steam = STEAM_DATA / 'globalgamemanagers'
    if steam.exists() and os.path.samefile(path, steam):
        sys.exit(f"{path} is a hard link of the Steam install's {steam}; give the copy a file of its own first")
    blob = bytearray(path.read_bytes())
    if blob.count(COPY_FIELD) == 1 and GAME_FIELD not in blob:
        return False
    if blob.count(GAME_FIELD) != 1:
        sys.exit(f'{path} has no single company name "{GAME_COMPANY.decode()}" to replace')
    at = blob.index(GAME_FIELD) + 4
    blob[at : at + len(COPY_COMPANY)] = COPY_COMPANY
    path.write_bytes(blob)
    return True


def main():
    if len(sys.argv) < 3 or sys.argv[1] not in ('check', 'rename'):
        sys.exit(__doc__)
    shared = False
    for word in sys.argv[2:]:
        data = data_folder(Path(word))
        if sys.argv[1] == 'rename':
            changed = separate_prefs(data)
            print(f'{data}: {"renamed to" if changed else "already"} "{COPY_COMPANY.decode()}"')
        else:
            here = shares_steam_prefs(data)
            shared |= here
            print(f'{data}: {"SHARES the Steam game PlayerPrefs" if here else "own PlayerPrefs"}')
    sys.exit(1 if shared else 0)


if __name__ == '__main__':
    main()
