"""Where the tools find sources and shared state, in the main checkout and in a linked git worktree (docs/workflow.md).

Sources (tools/compat, tools/rewriter, tools/unity, tools/shaders, docs, everything git tracks) always come from
the checkout the tool runs from, CHECKOUT. The state the agents share (work/: the export, the Unity project, the
locks, logs and console records; builds/; tools/external/: AssetRipper, Mono.Cecil, ...) lives in the main
checkout, SHARED: a worktree has none of it, and one Unity project with one lock serves every checkout.

SHARED is MRB_SHARED_ROOT when set, else the main checkout of this repository (the parent of
`git rev-parse --git-common-dir`), else CHECKOUT. In the main checkout SHARED is CHECKOUT, so every path is as it
was before worktrees.

LOCAL_WORK, CHECKOUT/work, holds what tools compile from this checkout's sources for their own use (MrbCompat.dll
and the rewriter in work/bin, the native plugins in work/native): two checkouts never overwrite each other's. In
the main checkout it is WORK.
"""

import hashlib
import json
import os
import subprocess
from pathlib import Path

CHECKOUT = Path(__file__).resolve().parents[1]


def _main_checkout():
    """The main checkout of the repository CHECKOUT belongs to, or None (no git, not a repository, a bare one)."""
    try:
        result = subprocess.run(
            ['git', '-C', str(CHECKOUT), 'rev-parse', '--git-common-dir'],
            capture_output=True,
            text=True,
            check=False,
            timeout=30,
        )
    except (OSError, subprocess.TimeoutExpired):
        return None
    if result.returncode or not result.stdout.strip():
        return None
    common = (CHECKOUT / result.stdout.strip()).resolve()  # relative (".git") in the main checkout
    if common.name != '.git':  # a bare repository's worktree: no main checkout holds the state
        return None
    return common.parent


SHARED = (
    Path(os.environ['MRB_SHARED_ROOT']).resolve() if os.environ.get('MRB_SHARED_ROOT') else _main_checkout() or CHECKOUT
)
IN_WORKTREE = SHARED != CHECKOUT
WORK = SHARED / 'work'
BUILDS = SHARED / 'builds'
EXTERNAL = SHARED / 'tools' / 'external'
LOCAL_WORK = CHECKOUT / 'work'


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
