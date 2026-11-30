"""A PC copy of the game keeps its PlayerPrefs apart from the Steam game's (docs/diag.md, "On the PC copy").

The Windows player keeps PlayerPrefs in HKCU\\Software\\<company>\\<product>, from PlayerSettings in the data folder's
globalgamemanagers. A copy with the game's company, "Le Cartel Studio", shares the Steam game's key: a harness run
writes Bot1, Player1, Syringe1, Init, Life1, scores and the window size there, and the copy's menu deletes
Player1-4 and Bot1-4, under a Steam game that may be being played. The Steam game reads Bot1 at every level spawn,
so its player 1 turned into the co-op bot (2026-11-30).

    uv run tools/pc_copy.py check <copy exe or folder>...    says which copies have PlayerPrefs of their own
    uv run tools/pc_copy.py rename <copy exe or folder>...   gives them COPY_COMPANY (in place, idempotent)

tools/run_player.py starts only a copy whose globalgamemanagers has COPY_COMPANY (refuse_shared), and
tools/rewriter/pc_test.py renames every copy it patches (separate_prefs) before it writes anything else there.
Both refuse the store installs (Steam's and GOG's: the same company, so the same PlayerPrefs key); the rename also
refuses a file hard-linked to one of their files.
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
DEFAULT_GAME = r'C:\Program Files (x86)\Steam\steamapps\common\Mother Russia Bleeds'


def store_managers() -> list[Path]:
    """The globalgamemanagers of every player of every store install on this machine (Steam's; GOG's windows_x64
    and windows_x86; any other below the folder), and MRB_GAME's: GOG's release has the same company and product,
    so the same PlayerPrefs key as Steam's."""
    import paths

    folders = list(paths.game_installs())
    if os.environ.get('MRB_GAME'):
        folders.append(Path(os.environ['MRB_GAME']))
    if not folders:
        folders.append(Path(DEFAULT_GAME))
    out = []
    for folder in dict.fromkeys(folders):
        found = [*folder.glob('*_Data/globalgamemanagers'), *folder.glob('*/*_Data/globalgamemanagers')]
        out += found or [(paths.game_player(folder) or folder) / 'Mother Russia Bleeds_Data' / 'globalgamemanagers']
    return list(dict.fromkeys(out))


def data_folder(path: Path) -> Path:
    """The <name>_Data folder of a player exe, of a copy's folder, or the data folder itself."""
    path = Path(path)
    if path.suffix.lower() == '.exe':
        return path.with_name(path.stem + '_Data')
    if (path / 'globalgamemanagers').exists():
        return path
    found = sorted(path.glob('*_Data'))
    return found[0] if found else path / 'Mother Russia Bleeds_Data'


def has_own_prefs(path: Path) -> bool:
    """Whether this copy's globalgamemanagers holds the company COPY_COMPANY exactly once and not the game's: its
    PlayerPrefs are its own. False when the file is missing or unreadable (fail closed)."""
    try:
        blob = (data_folder(path) / 'globalgamemanagers').read_bytes()
    except OSError:
        return False
    return blob.count(COPY_FIELD) == 1 and GAME_FIELD not in blob


def refuse_shared(exe: Path) -> Path:
    """The player exe run_player.py may start, resolved; stops (SystemExit) otherwise. Like CreateProcess, a name
    without .exe gets it. Only a copy with PlayerPrefs of its own is started (has_own_prefs): one that still has
    the game's company, or whose globalgamemanagers can't be found or read, is refused."""
    path = Path(exe)
    if path.suffix.lower() != '.exe':
        path = path.with_name(path.name + '.exe')
    if not path.is_file():
        sys.exit(f'{exe}: no such player ({path} is not a file)')
    path = path.resolve()
    if has_own_prefs(path):
        return path
    managers = data_folder(path) / 'globalgamemanagers'
    if not managers.is_file():
        sys.exit(f"{path}: refused: {managers} is missing, so it isn't a game copy whose PlayerPrefs are known to be "
                 'its own (docs/diag.md, "On the PC copy").')
    why = (f'its company is not "{COPY_COMPANY.decode()}" (still "{GAME_COMPANY.decode()}"?), so its PlayerPrefs may be '
           "the Steam game's registry key (a run would write Bot1, Player1, ... under the user's game)")
    sys.exit(f'{path}: refused: {why}. Rename it first: uv run tools/pc_copy.py rename "{path}" (or rerun '
             f'tools/rewriter/pc_test.py on it). docs/diag.md, "On the PC copy".')


def refuse_steam(data: Path) -> Path:
    """The copy's globalgamemanagers, if this tool may write it; stops (SystemExit) when it is the Steam install's
    or a hard link of it (copies are often hard-linked to each other, and a write changes every name of the file),
    and when the Steam install's file can't be found to compare with (set MRB_GAME)."""
    path = data_folder(data) / 'globalgamemanagers'
    if not path.is_file():
        sys.exit(f'{path} is missing: not a game copy')
    import paths

    resolved = path.resolve()
    if 'steamapps' in str(resolved).lower():
        sys.exit(f'{path} looks like the Steam install; point this at a copy')
    for install in paths.game_installs():
        if resolved.is_relative_to(install.resolve()):
            sys.exit(f'{path} is in the {paths.game_source(install)} install ({install}); point this at a copy')
    stores = [m for m in store_managers() if m.is_file()]
    if not stores:
        sys.exit(f"no store install's globalgamemanagers found: can't check that {path} isn't a hard link of one. "
                 'Set MRB_GAME to the game install folder.')
    for store in stores:
        if os.path.samefile(path, store):
            sys.exit(f"{path} is a hard link of the store install's {store}; give the copy a file of its own first")
    return path


def separate_prefs(data: Path) -> bool:
    """Gives the copy in data (its _Data folder, exe or folder) the company COPY_COMPANY in place. Returns whether
    it changed anything; stops when refuse_steam does, or when the file holds neither name exactly once."""
    path = refuse_steam(data)
    blob = bytearray(path.read_bytes())
    if blob.count(COPY_FIELD) == 1 and GAME_FIELD not in blob:
        return False
    if blob.count(GAME_FIELD) != 1 or COPY_FIELD in blob:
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
            own = has_own_prefs(data)
            shared |= not own
            print(f'{data}: {"own PlayerPrefs" if own else "NOT its own PlayerPrefs (the Steam game's, or unknown)"}')
    sys.exit(1 if shared else 0)


if __name__ == '__main__':
    main()
