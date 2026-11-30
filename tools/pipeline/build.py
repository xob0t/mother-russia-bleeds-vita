"""Stages build and package. The PS Vita IL2CPP player is built into builds/mrb-vita without the editor by
tools/builder (docs/builder.md), or with unity=True (--unity) by the 5.3.6p5 editor (tools/unity/MrbBuild.cs);
tools/package_vpk.py turns either into builds/mrb-vita.vpk."""

import json
import os
import re
import shutil
import subprocess
import sys
import time
from pathlib import Path

import paths

from . import progress
from .common import ARTIFACTS, BUILD, LOCAL_WORK, PROJECT, TITLE_ID, TOOLS, UNITY, VPK, editor_running_on, log
from .project import EDITOR_SCRIPTS, INPUTS

BUILD_LOG = ARTIFACTS / 'build-vita.log'
IL2CPP_ARGS = '--enable-array-bounds-check'
BELOW_NORMAL = 0x4000  # BELOW_NORMAL_PRIORITY_CLASS
# Lines of the editor log worth showing after a build.
ERROR_LINE = re.compile(
    r'(error CS\d+|^MRB_BUILD|Error building Player|BuildFailedException|il2cpp.*error|Exception:|Failed to|'
    r'error:|undefined reference|Compilation failed)',
    re.IGNORECASE,
)


def check_project_owner(project: Path):
    """Build only a project the project stage last assembled from this checkout. The project is shared by the main
    checkout and its worktrees (docs/workflow.md): after another tree's project stage it holds that tree's DLLs,
    shaders and overlay. A project stage that failed or was killed part way ("complete": false) leaves a mix of two
    trees: refused in every checkout, the main one included. A project from before the stamps builds in the main
    checkout, as before."""
    owner = paths.read_stamp(project / INPUTS)
    if owner and owner.get('complete') is False:
        sys.exit(f'{project} is half assembled: the project stage of {owner.get("checkout")} at {owner.get("commit")} '
                 'stopped before it finished. Run the project stage (uv run tools/pipeline.py all)')
    mine = paths.from_here(owner)
    if mine or (mine is None and not paths.IN_WORKTREE):
        return
    made = f'from {owner["checkout"]} at {owner.get("commit")}' if mine is False else 'with no record of its checkout'
    sys.exit(f'{project} was assembled {made}, not from {paths.CHECKOUT}: run the project stage first '
             '(uv run tools/pipeline.py all)')


def build(project: Path = PROJECT, output: Path = BUILD, development=False, scenes=None, unity=False):
    if not (project / 'Assets').exists():
        sys.exit(f'No project at {project}; run the project stage first')
    if unity:
        if not UNITY.exists():
            sys.exit(f'No Unity editor at {UNITY}: install it (docs/build.md, the --unity route), or build without '
                     'it (drop --unity)')
        if editor_running_on(project):
            sys.exit(f'A Unity editor has {project} open; close it first')
    elif scenes:
        sys.exit('--scenes is an editor build option (--unity)')
    check_project_owner(project)
    if not unity:  # a refused build leaves the last build and its record as they are
        from builder import make

        make.check_inputs()
    # Whose build the folder is, and that it isn't finished, before anything in it changes: a sync or a package
    # during the build, or after it failed or was killed, refuses it (vita.py check_owner). A killed build stays
    # "building", which refuses it the same way.
    owner = build_stamp(project)
    record = paths.record_of(output)
    write_record(record, {**owner, 'state': 'building'})
    try:
        if unity:
            build_player(project, output, development, scenes)
        else:
            for note in make.make(output, development):
                log(f'Note: {note}')
    except BaseException:
        write_record(record, {**owner, 'state': 'failed', 'ended': time.strftime('%Y-%m-%d %H:%M:%S')})
        raise
    # The folder's inode: a folder another tool rebuilt or replaced later (one without records, a manual build)
    # gets a new one, and sync and package refuse it (paths.check_record).
    write_record(record, {**owner, 'state': 'built', 'built': time.strftime('%Y-%m-%d %H:%M:%S'),
                          'inode': output.stat().st_ino})
    log(f'Build of {owner["checkout"]} at {owner["commit"]}: {record}')


def write_record(path: Path, record: dict):
    """Replace the record at once (a reader never sees half a file)."""
    path.parent.mkdir(parents=True, exist_ok=True)
    fresh = path.with_name(path.name + '.new')
    fresh.write_text(json.dumps(record, indent=1), encoding='utf-8')
    os.replace(fresh, path)


def build_player(project: Path, output: Path, development, scenes):
    # The build script as this run has it, even if only build reruns (the .meta files stay as project wrote them).
    for source in (TOOLS / 'unity').glob('*.cs'):
        target = project / EDITOR_SCRIPTS / source.name
        if not target.exists() or target.read_bytes() != source.read_bytes():
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(source.read_bytes())
    shutil.rmtree(project / 'Temp', ignore_errors=True)
    if output.exists():
        shutil.rmtree(output)
    output.parent.mkdir(parents=True, exist_ok=True)
    ARTIFACTS.mkdir(parents=True, exist_ok=True)
    log_path = BUILD_LOG
    log_path.unlink(missing_ok=True)
    command = [
        str(UNITY),
        '-batchmode',
        '-quit',
        '-nographics',
        # The import target from the start: without it the first import is for Standalone and the switch to
        # PSP2 imports every texture and clip again.
        '-buildTarget',
        'psp2',
        '-projectPath',
        str(project),
        '-logFile',
        str(log_path),
        '-executeMethod',
        'MrbBuild.Vita',
        '-buildOutput',
        str(output),
        '-titleId',
        TITLE_ID,
        *(['-development'] if development else []),
        *(['-sceneCount', str(scenes)] if scenes else []),
    ]
    # Array bounds checks in the IL2CPP code. The 5.3 PSP2 build passes --enable-array-bounds-check only to script
    # debugging builds, and IL2CPP adds IL2CPP_ADDITIONAL_ARGS to its command line. Without them an index past the
    # end reads or writes whatever follows the array, where Mono (the PC game) throws IndexOutOfRangeException.
    # Null checks: MrbBuild.cs sets EditorUserBuildSettings.explicitNullChecks.
    env = {**os.environ, 'IL2CPP_ADDITIONAL_ARGS': IL2CPP_ARGS}
    log('Unity: ' + subprocess.list2cmdline(command) + f' (IL2CPP_ADDITIONAL_ARGS={IL2CPP_ARGS})')
    started = time.time()
    with progress.following('Unity: importing and building the PS Vita player', log_path):
        # Below-normal priority: the PC is shared. The editor's tools (IL2CPP, the compilers) inherit the class.
        code = subprocess.run(command, check=False, creationflags=BELOW_NORMAL, env=env).returncode
    elapsed = time.time() - started
    log(f'Unity exited {code} after {elapsed / 60:.1f} min; log {log_path}')
    text = log_path.read_text(encoding='utf-8', errors='replace') if log_path.exists() else ''
    shown = [line for line in text.splitlines() if ERROR_LINE.search(line)]
    for line in dict.fromkeys(shown[:60]):  # unique, in order
        log('  ' + line[:200])
    player = next(output.glob('*.self'), None) if output.exists() else None
    if code != 0 or player is None or 'MRB_BUILD Succeeded' not in text:
        sys.exit(f'The PS Vita build failed (exit {code}); see {log_path}')
    il2cpp = [line for line in text.splitlines() if 'Invoking il2cpp' in line]
    flags = ('--emit-null-checks', '--enable-array-bounds-check')
    checks = {flag: any(flag in line for line in il2cpp) for flag in flags}
    log('IL2CPP safety checks: ' + ', '.join(f'{flag} {"on" if on else "MISSING"}' for flag, on in checks.items()))
    log(f'Player: {player} ({sum(p.stat().st_size for p in output.rglob("*") if p.is_file()) / 2**20:.0f} MB)')
    native_plugins(output)


def build_stamp(project: Path):
    """Whose build this is, for package and vita.py sync and install (builds/ is shared by every checkout): the
    checkout and commit the project was assembled from (check_project_owner made sure that is this checkout), else
    this checkout's. It goes in builds/mrb-vita.json (paths.record_of), outside the folder Unity wipes and never in
    the app."""
    owner = paths.read_stamp(project / INPUTS) or {}
    record = {key: owner[key] for key in ('checkout', 'commit') if key in owner} or paths.stamp()
    return {**record, 'started': time.strftime('%Y-%m-%d %H:%M:%S')}


# The perf work's native plugins (docs/perf.md): MrbClock (tools/native/clock), which the player loads from
# Media/Plugins for MrbCompat's [DllImport("MrbClock")], with its bootstrap module. Copied in after the editor's
# build, as huntdown-vita does, so the editor never has to know the plugin.
NATIVE_PLUGINS = {'clock': ['MrbClock.suprx', 'MrbClock.suprx.b.suprx']}


def native_plugins(output: Path):
    folder = output / 'Media' / 'Plugins'
    folder.mkdir(parents=True, exist_ok=True)
    for name, files in NATIVE_PLUGINS.items():
        subprocess.run([sys.executable, str(TOOLS / 'native' / name / 'build.py')], check=True)
        for file in files:
            shutil.copy2(LOCAL_WORK / 'native' / name / file, folder / file)  # this checkout's build.py output
    log(f'Native plugins in {folder}: {", ".join(f for files in NATIVE_PLUGINS.values() for f in files)}')


# Each package also gets a versioned name, builds/mrb-vita-<date>-<time>-<sha8>.vpk, a hard link to the same file,
# and the newest VERSIONS_KEPT stay. Uploads and installs copy the versioned file, never builds/mrb-vita.vpk: the
# next build replaces that one, and once replaced an upload still reading it came out mixed (two builds in one
# file). The VPK is written to a temporary name and renamed over builds/mrb-vita.vpk, so the versioned links keep
# their own file (a new inode each build).
VERSIONS_KEPT = 6


def package(build_dir: Path = BUILD, vpk: Path = VPK, any_build=False):
    if not any(build_dir.glob('*.self')):
        sys.exit(f'No PS Vita build in {build_dir}; run the build stage first')
    # Refused unless --any-build: a build still running, failed or killed, a record that can't be read, a folder
    # replaced since its record (paths.check_record). One from before the records (no builds/mrb-vita.json) is
    # packaged as before.
    owner, problems = paths.check_record(build_dir)
    if problems and not any_build:
        sys.exit('; '.join(problems) + '. Build again, or pass --any-build to package it anyway')
    fresh = vpk.with_name(vpk.stem + '.new.vpk')
    fresh.unlink(missing_ok=True)
    result = subprocess.run([sys.executable, str(TOOLS / 'package_vpk.py'), str(build_dir), str(fresh)], check=False)
    if result.returncode:
        sys.exit(result.returncode)
    # Hashed before it takes the name: from the rename on, the record beside the name either describes this file
    # or names another sha256, which install refuses.
    sha256 = paths.file_sha256(fresh)
    os.replace(fresh, vpk)
    versioned = vpk.with_name(f'{vpk.stem}-{time.strftime("%Y%m%d-%H%M")}-{sha256[:8]}.vpk')
    versioned.unlink(missing_ok=True)
    os.link(vpk, versioned)
    # Whose build the VPK holds, beside each name (vita.py install reads it): the build's record, which names the
    # checkout that built it, not this one that packages it. A build packaged past its problems (--any-build) is
    # recorded "unverified", which install refuses in its turn unless --any-build.
    record = {key: value for key, value in (owner or {}).items() if key != 'inode'}
    if problems:
        record.update(state='unverified', problems=problems)
    for packaged in (vpk, versioned):
        sidecar = paths.record_of(packaged)
        if record:
            write_record(sidecar, {**record, 'sha256': sha256})
        else:
            sidecar.unlink(missing_ok=True)
    for old in sorted(vpk.parent.glob(f'{vpk.stem}-*-*-*.vpk'))[:-VERSIONS_KEPT]:
        old.unlink()
        old.with_name(old.name + '.json').unlink(missing_ok=True)
    built = f'built from {owner.get("checkout")} at {owner.get("commit")}' if owner else 'build without a record'
    log(f'VPK: {vpk} (sha256 {sha256}), versioned copy {versioned.name}, {built}'
        + (f', packaged past: {"; ".join(problems)}' if problems else ''))
