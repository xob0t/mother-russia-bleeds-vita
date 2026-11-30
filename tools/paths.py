"""Where the tools find sources and shared state, in the main checkout and in a linked git worktree (docs/workflow.md).

Sources (tools/compat, tools/rewriter, tools/unity, tools/shaders, docs, everything git tracks) always come from
the checkout the tool runs from, CHECKOUT. The state the agents share (work/: the export, the Unity project, the
locks, logs and console records; builds/; tools/external/: AssetRipper, Mono.Cecil, ...) lives in the main
checkout, SHARED: a worktree has none of it, and one Unity project with one lock serves every checkout.

SHARED is MRB_SHARED_ROOT when set, else the main checkout of this repository, read from git's files (.git,
gitdir, commondir: the parent of the common git dir, what `git rev-parse --git-common-dir` gives) without running
git. In the main checkout SHARED is CHECKOUT, so every path is as it was before worktrees. When a worktree's main
checkout can't be found, importing this module stops with an error: falling back to the worktree would give it
locks of its own.

LOCAL_WORK, CHECKOUT/work, holds what a checkout derives from its own sources: what tools compile for their own
use (MrbCompat.dll and the rewriter in work/bin, the native plugins in work/native) and the code and shaders the
project stage puts in the shared project (work/managed, work/shaders). Two checkouts never overwrite each other's.
In the main checkout it is WORK.
"""

import functools
import hashlib
import json
import os
import re
import subprocess
from pathlib import Path

CHECKOUT = Path(__file__).resolve().parents[1]


class SharedRootError(SystemExit):
    """The shared state can't be found: stop rather than fall back to this checkout, which would split the locks."""

    def __init__(self, message):
        super().__init__(f'tools/paths.py: {message}. Set MRB_SHARED_ROOT to the main checkout (docs/workflow.md).')


def _native(text: str, base: Path) -> Path:
    """A path from a git file as Windows has it: MSYS (/c/...) and Cygwin (/cygdrive/c/...) forms become C:/...,
    and a relative path is relative to base."""
    text = text.strip()
    found = re.match(r'^/(?:cygdrive/)?([a-zA-Z])(/.*)?$', text) if os.name == 'nt' else None
    if found:
        text = f'{found[1]}:{found[2] or "/"}'
    path = Path(text)
    return (path if path.is_absolute() else base / path).resolve()


def _git_dir(checkout: Path) -> Path:
    """The checkout's git dir: its .git directory, or the directory its .git file names ("gitdir: <dir>")."""
    dotgit = checkout / '.git'
    if dotgit.is_dir():
        return dotgit.resolve()
    try:
        text = dotgit.read_text(encoding='utf-8')
    except OSError as error:
        raise SharedRootError(f'{dotgit} is neither a git directory nor a readable gitdir file ({error})') from None
    found = re.match(r'gitdir:\s*(.+)', text.strip())
    if not found:
        raise SharedRootError(f'{dotgit} has no "gitdir:" line')
    gitdir = _native(found[1], checkout)
    if not gitdir.is_dir():
        raise SharedRootError(f'{dotgit} points at {gitdir}, which does not exist')
    return gitdir


def _common_dir(checkout: Path) -> Path:
    """The repository's common git dir (what `git rev-parse --git-common-dir` gives): a linked worktree's git dir
    names it in its commondir file; a main checkout's git dir is the common dir itself."""
    gitdir = _git_dir(checkout)
    commondir = gitdir / 'commondir'
    if not commondir.is_file():
        return gitdir
    try:
        return _native(commondir.read_text(encoding='utf-8'), gitdir)
    except OSError as error:
        raise SharedRootError(f"{commondir} can't be read ({error})") from None


def _main_checkout():
    """The main checkout of CHECKOUT's repository, read from git's own files without running git (git missing from
    PATH, "dubious ownership" or a timeout must not make a worktree look like the main checkout).

    CHECKOUT/.git a directory: CHECKOUT is the main checkout. A file ("gitdir: <dir>"): <dir> without a commondir
    file is a main checkout's separate git dir (--separate-git-dir), so CHECKOUT is the main checkout; <dir> with
    one is a linked worktree's, and commondir names the repository's .git, whose parent is the main checkout."""
    gitdir = _git_dir(CHECKOUT)
    common = _common_dir(CHECKOUT)
    if common == gitdir:
        return CHECKOUT
    main = common.parent
    if common.name != '.git' or not common.is_dir() or not main.is_dir():
        # A bare repository's or a separate git dir's worktree: git itself lists the git dir as the main tree.
        raise SharedRootError(f'the repository of {CHECKOUT} is {common}, which no main checkout holds as its .git')
    return main


def _override(value: str):
    """MRB_SHARED_ROOT: an absolute path (quotes allowed around it) to a checkout of this repository: it has
    tools/paths.py, and, when CHECKOUT's repository can be read, its git dir is that repository's common git dir
    (<root>/.git, or the separate git dir its .git file names). A typo pointing at another folder or repository
    would split the locks."""
    text = value.strip().strip('"\'')
    if not (Path(text).is_absolute() or re.match(r'^/(?:cygdrive/)?[a-zA-Z](/|$)', text)):
        raise SharedRootError(f'MRB_SHARED_ROOT={value!r} is not an absolute path')
    path = _native(text, CHECKOUT)
    if not path.is_dir() or not (path / 'tools' / 'paths.py').is_file():
        raise SharedRootError(f'MRB_SHARED_ROOT={value!r} is not a checkout of this repository (no tools/paths.py)')
    try:
        common = _common_dir(CHECKOUT)
    except (SharedRootError, OSError):
        return path  # this checkout's repository can't be read (the case the override is for): nothing to compare
    try:
        theirs = _git_dir(path)
    except SharedRootError:
        theirs = None
    if theirs != common:
        raise SharedRootError(
            f'MRB_SHARED_ROOT={value!r} is not the main checkout of {CHECKOUT}: its git dir is '
            f"{theirs or 'missing'}, the repository's is {common}"
        )
    return path


SHARED = _override(os.environ['MRB_SHARED_ROOT']) if os.environ.get('MRB_SHARED_ROOT') else _main_checkout()
IN_WORKTREE = SHARED != CHECKOUT
WORK = SHARED / 'work'
BUILDS = SHARED / 'builds'
EXTERNAL = SHARED / 'tools' / 'external'
LOCAL_WORK = CHECKOUT / 'work'


def record_of(path: Path) -> Path:
    """The record beside a build folder or a VPK of whose build it is: builds/mrb-vita.json, builds/<vpk>.json.
    Beside it, not in it: Unity wipes the build folder, and nothing in it may reach the app."""
    return path.with_name(path.name + '.json')


def read_record(path: Path):
    """(record, problem) of a build or VPK record. No file is (None, None): a build from before the records, which
    passes as before. A file that can't be read or isn't a complete record (truncated, locked, bad JSON) is
    (None, problem), which refuses: it can't vouch for the build."""
    try:
        text = path.read_text(encoding='utf-8')
    except FileNotFoundError:
        return None, None
    except OSError as error:
        return None, f"{path} can't be read ({error})"
    try:
        record = json.loads(text)
    except ValueError as error:
        return None, f'{path} is not a complete record ({error})'
    return (record, None) if isinstance(record, dict) else (None, f'{path} is not a record')


def file_sha256(path: Path):
    digest = hashlib.sha256()
    with path.open('rb') as file:
        for block in iter(lambda: file.read(1 << 20), b''):
            digest.update(block)
    return digest.hexdigest()


def check_record(target: Path):
    """(record, problems) for a build folder or a VPK, from the record beside it (record_of). Problems, each of
    which refuses unless --any-build: the record can't be read; the build isn't finished (still running, failed or
    killed); the folder isn't the one the record was written for (its inode changed: rebuilt or replaced by tools
    without records, or by hand); the VPK's sha256 isn't the record's (repackaged since, or packaging stopped part
    way). No record: (None, []), a build or VPK from before the records."""
    record, problem = read_record(record_of(target))
    if problem:
        return None, [problem]
    if record is None:
        return None, []
    problems = []
    state = record.get('state', 'built')
    if state != 'built':
        problems.append(
            f'{target} is {state!r}: a build from {record.get("checkout")} at {record.get("commit")} started '
            f'{record.get("started", "?")} that did not finish (still running, failed or killed)'
        )
    if 'inode' in record and target.is_dir() and target.stat().st_ino != record['inode']:
        problems.append(
            f'{target} is not the folder its record was written for (inode {target.stat().st_ino}, '
            f'record {record["inode"]}): something rebuilt or replaced it without a record'
        )
    if 'sha256' in record and target.is_file() and file_sha256(target) != record['sha256']:
        problems.append(f"{target}'s sha256 is not its record's: repackaged since, or the packaging stopped part way")
    return record, problems


def local_or_shared(*parts):
    """This checkout's work/<parts> when it has one, else the main checkout's: for outputs a worktree may remake
    for itself (artscan's artscale.json) that its analysis tools should then read."""
    local = LOCAL_WORK.joinpath(*parts)
    return local if local.exists() else WORK.joinpath(*parts)


def head():
    """This checkout's commit (with "+changes" when its tracked files differ from it), or None without git."""
    try:
        commit = subprocess.run(
            ['git', '-C', str(CHECKOUT), 'rev-parse', 'HEAD'], capture_output=True, text=True, check=True, timeout=30
        ).stdout.strip()
        dirty = subprocess.run(
            ['git', '-C', str(CHECKOUT), 'status', '--porcelain', '--untracked-files=no'],
            capture_output=True,
            text=True,
            check=True,
            timeout=60,
        ).stdout.strip()
    except (OSError, subprocess.SubprocessError):
        return None
    return commit + ('+changes' if dirty else '')


STAMP = '.mrb-source.json'  # the file a shared output keeps its stamp in


def stamp(**extra):
    """What a shared output records about the checkout that made it (from_here reads it back)."""
    return {'checkout': str(CHECKOUT), 'commit': head(), **extra}


def read_stamp(path: Path):
    """A stamp written with stamp(), or None when there is none (or it can't be read)."""
    try:
        record = json.loads(path.read_text(encoding='utf-8'))
    except (OSError, ValueError):
        return None
    return record if isinstance(record, dict) else None


def from_here(record):
    """Whether a stamp names this checkout: True, False, or None for an output stamped before worktrees (none)."""
    if not record or 'checkout' not in record:
        return None
    return Path(record['checkout']).resolve() == CHECKOUT


def digest(files):
    """A hash of files' paths (relative to CHECKOUT) and contents: which sources an output was made from."""
    total = hashlib.sha256()
    for path in sorted(files):
        total.update(
            path.relative_to(CHECKOUT).as_posix().encode() + b'\0' + hashlib.sha256(path.read_bytes()).digest()
        )
    return total.hexdigest()


UNITY_VERSION = '5.3.6p5'


def unity_data() -> Path:
    """Unity 5.3.6p5's Data folder, for the files the tools read from it (the PS Vita player and module, IL2CPP, the
    class libraries and UnityEngine.dll, FSBTool, CGIncludes): MRB_UNITY_DATA, else the files tools/setup.py extracts
    from Unity's installers (tools/external/unity-5.3.6p5/Editor/Data, no editor install), else an installed editor's
    (%LOCALAPPDATA%/Unity/Editors/5.3.6p5/Editor/Data). docs/build.md."""
    if os.environ.get('MRB_UNITY_DATA'):
        return Path(os.environ['MRB_UNITY_DATA'])
    extracted = EXTERNAL / f'unity-{UNITY_VERSION}' / 'Editor' / 'Data'
    installed = Path(os.environ.get('LOCALAPPDATA', '')) / 'Unity' / 'Editors' / UNITY_VERSION / 'Editor' / 'Data'
    for folder in (extracted, installed):
        if (folder / 'PlaybackEngines' / 'PSP2Player' / 'PSP2Player_Il2cpp.self').exists():
            return folder
    return extracted


# The game: Steam's (app 361300) or GOG's (game 1230154140), read only. MRB_GAME (or a tool's --game) names another
# folder. GOG keeps the player in windows_x64 (and windows_x86) under its folder.
STEAM_GAME = Path(r'C:\Program Files (x86)\Steam\steamapps\common\Mother Russia Bleeds')
GOG_GAME = Path(r'C:\GOG Games\Mother Russia Bleeds')
GOG_ID = '1230154140'
GAME_EXE = 'Mother Russia Bleeds.exe'


def _steam_libraries():
    roots = [STEAM_GAME.parents[2]]
    if os.name == 'nt':
        import winreg

        for key, sub, name in ((winreg.HKEY_CURRENT_USER, r'Software\Valve\Steam', 'SteamPath'),
                               (winreg.HKEY_LOCAL_MACHINE, r'SOFTWARE\WOW6432Node\Valve\Steam', 'InstallPath')):
            try:
                with winreg.OpenKey(key, sub) as handle:
                    roots.append(Path(winreg.QueryValueEx(handle, name)[0]))
            except OSError:
                pass
    libraries = []
    for root in roots:
        libraries.append(root)
        vdf = root / 'steamapps' / 'libraryfolders.vdf'
        try:
            text = vdf.read_text(errors='replace')
        except OSError:
            continue
        libraries += [Path(p.replace('\\\\', '\\')) for p in re.findall(r'"path"\s+"([^"]+)"', text)]
    return list(dict.fromkeys(libraries))


def _gog_folders():
    folders = []
    if os.name == 'nt':
        import winreg

        for sub in (rf'SOFTWARE\WOW6432Node\GOG.com\Games\{GOG_ID}', rf'SOFTWARE\GOG.com\Games\{GOG_ID}'):
            try:
                with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, sub) as handle:
                    folders.append(Path(winreg.QueryValueEx(handle, 'path')[0]))
            except OSError:
                pass
    return [*folders, GOG_GAME]


def game_player(folder: Path):
    """The folder of a game install that holds the player exe and its _Data folder: the folder itself (Steam, a
    copy), or GOG's windows_x64 (then windows_x86) below it. None if neither has one."""
    folder = Path(folder)
    for candidate in (folder, folder / 'windows_x64', folder / 'windows_x86'):
        if any(candidate.glob('*_Data')):
            return candidate
    return None


# The releases the rules were written for, by the sha256 of their Assembly-CSharp.dll: (store, release).
GAME_RELEASES = {
    '903b5fb5378c6a09da97263436c344cd111b28511053698579367be62fb41390': ('Steam', 'Steam build 1390163'),
    'c951810b75ed6b14e40fc31ca7d7f762c081319dd0fb4324969872e32d15661f': ('GOG', 'GOG'),
}


def game_data_folder(folder: Path):
    """The <name>_Data folder of a game install (game_player's), or None."""
    player = game_player(folder)
    return next(player.glob('*_Data'), None) if player else None


@functools.cache
def _cached_sha256(path: str, size: int, mtime: float):  # noqa: ARG001 (the key: a changed file is hashed again)
    return file_sha256(Path(path))


def cached_sha256(path: Path):
    """A file's sha256, hashed once per process for each size and time."""
    st = Path(path).stat()
    return _cached_sha256(str(Path(path).resolve()), st.st_size, st.st_mtime)


def game_identity(folder: Path):
    """What the game's own files are, by content: {'source', 'release', 'code', 'managers'}, the last two the
    sha256 of Managed/Assembly-CSharp.dll and globalgamemanagers. A tool's outputs made from the game record it, and
    the builder refuses outputs made from another release (Steam's against GOG's, or before a game update)."""
    data = game_data_folder(folder)
    if data is None:
        return None
    code = data / 'Managed' / 'Assembly-CSharp.dll'
    managers = data / 'globalgamemanagers'
    code_hash = cached_sha256(code) if code.exists() else None
    store, release = GAME_RELEASES.get(code_hash, (None, None))
    if store is None:  # another release: the folder's markers say which store it came from
        if any(Path(folder).glob('goggame-*.info')) or any(Path(folder).parent.glob('goggame-*.info')):
            store = 'GOG'
        elif 'steamapps' in str(folder).lower() or (game_player(folder) / 'steam_api64.dll').exists():
            store = 'Steam'
        else:
            store = 'a copy'
    return {
        'source': store,
        'release': release,
        'code': code_hash,
        'managers': cached_sha256(managers) if managers.exists() else None,
    }


def game_source(folder: Path):
    """'GOG', 'Steam' or 'a copy' for a game folder: by its Assembly-CSharp.dll when it is a release the rules know
    (a copy of GOG's install is GOG's), else by the store's files in the folder."""
    identity = game_identity(folder)
    return identity['source'] if identity else 'a copy'


def store_suffix(folder: Path):
    """The suffix of the work folders made from this game (export, project, patched code, shaders): '' for Steam's
    release, '-gog' for GOG's, '-<8 hex>' of the code for any other, so each release keeps its own."""
    identity = game_identity(folder)
    if identity is None or identity['release'] is None:
        return f'-{(identity or {}).get("code") or "unknown"}'[:9]
    return '' if identity['source'] == 'Steam' else '-gog'


def find_game():
    """(folder, how it was found): MRB_GAME, else Steam's install (any library), else GOG's. (None, reason) when
    there is none."""
    value = os.environ.get('MRB_GAME')
    if value:
        return Path(value), 'MRB_GAME'
    for library in _steam_libraries():
        candidate = library / 'steamapps' / 'common' / 'Mother Russia Bleeds'
        if game_player(candidate) and (game_player(candidate) / GAME_EXE).exists():
            return candidate, 'Steam'
    for candidate in _gog_folders():
        if game_player(candidate) and (game_player(candidate) / GAME_EXE).exists():
            return candidate, 'GOG'
    return None, "not found in a Steam library or GOG's folder (set MRB_GAME or pass --game)"


def game_installs():
    """The store installs on this machine (Steam's, GOG's), which tools must never write or run: [folder]."""
    found = [lib / 'steamapps' / 'common' / 'Mother Russia Bleeds' for lib in _steam_libraries()]
    found += _gog_folders()
    return [f for f in dict.fromkeys(found) if f.exists()]


def describe():
    return {
        'CHECKOUT': CHECKOUT,
        'SHARED': SHARED,
        'IN_WORKTREE': IN_WORKTREE,
        'WORK': WORK,
        'BUILDS': BUILDS,
        'EXTERNAL': EXTERNAL,
        'LOCAL_WORK': LOCAL_WORK,
        'UNITY_DATA': unity_data(),
        'GAME': '{} ({})'.format(*find_game()),
    }


if __name__ == '__main__':
    for name, value in describe().items():
        print(f'{name:11} {value}')
