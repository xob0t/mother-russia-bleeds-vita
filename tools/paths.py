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
    return _native(commondir.read_text(encoding='utf-8'), gitdir) if commondir.is_file() else gitdir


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


def unfinished(record, what):
    """Why a build's record makes it unfit to send or package (still building, failed, killed), or None. No record
    (a build from before the records) is fine, as before."""
    if not record:
        return None
    state = record.get('state', 'built')
    if state == 'built':
        return None
    started = record.get('started', '?')
    return (
        f'{what} is {state!r}: a build from {record.get("checkout")} at {record.get("commit")} started {started} '
        'and has not finished (still running, failed or killed)'
    )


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


def describe():
    return {
        'CHECKOUT': CHECKOUT,
        'SHARED': SHARED,
        'IN_WORKTREE': IN_WORKTREE,
        'WORK': WORK,
        'BUILDS': BUILDS,
        'EXTERNAL': EXTERNAL,
        'LOCAL_WORK': LOCAL_WORK,
    }


if __name__ == '__main__':
    for name, value in describe().items():
        print(f'{name:11} {value}')
