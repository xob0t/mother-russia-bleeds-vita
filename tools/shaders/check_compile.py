"""Compile every translated shader with the Unity 2018.2.19f1 editor, the way the port's build will.

    uv run tools/shaders/check_compile.py [--targets psp2] [--shaders work/shaders] [--editor <Editor dir>]

Sets up a throwaway project in work/shadertest (the translated shaders in Assets/Shaders, the editor
scripts from tools/shaders/unity), then for each target runs the editor in batch mode: ShaderTest.Run
makes a material per shader under Resources, so that the build includes every variant, and builds a
player. Building for the PS Vita compiles each variant with psp2cgc. (Target `windows` builds for
Direct3D 9 and 11, but needs the editor's Windows standalone support, which this install lacks:
check_d3d.py compiles those without the editor.) The script reads the editor's log for shader errors
and the build's result, lists the programs the build holds, and writes work/shadertest/results.txt.
The PS Vita player (work/shadertest/build/psp2) has a test scene: see unity/TestScene.cs.
"""

import argparse
import os
import re
import shutil
import subprocess
import sys
from collections import defaultdict
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))  # tools/: paths.py
import paths

ROOT = Path(__file__).resolve().parents[2]
HERE = Path(__file__).resolve().parent
EDITOR = Path(os.environ.get('LOCALAPPDATA', '')) / 'Unity' / 'Editors' / '2018.2.19f1' / 'Editor'
PROJECT = paths.LOCAL_WORK / 'shadertest'
SCRIPTS = {
    'ShaderTest.cs': 'Editor', 'TestScene.cs': 'Editor', 'TestLights.cs': 'Editor', 'TestLevelLights.cs': 'Editor',
    'TestImageEffect.cs': 'Scripts', 'TestMover.cs': 'Scripts', 'TestLightSetup.cs': 'Scripts',
    'SpritesDiffuseSource.shader': 'TestShaders', 'DebugSpot.shader': 'TestShaders',
    'DebugSpotUnity.shader': 'TestShaders', 'TestPerfLights.cs': 'Editor', 'TestPerfCycle.cs': 'Scripts',
    'TestPerfGpu.cs': 'Editor', 'TestGpuCycle.cs': 'Scripts', 'TestBcg.cs': 'Scripts', 'TestBerserk.cs': 'Scripts',
}  # fmt: skip
# MrbCompat's lighting switches, compiled into the test player (the perf scene drives them).
COMPAT = {
    'PerfLights.cs': 'Scripts', 'PerfLightList.cs': 'Scripts', 'PerfSpriteTiles.cs': 'Scripts',
    'DiagLights.cs': 'Scripts', 'Platform.cs': 'Scripts', 'ProbeFiles.cs': 'Scripts',
    'Diag.cs': 'Scripts',
}
# Rendered vita-port-kit compat sources needed by Platform.cs / ProbeFiles.cs / Diag.cs.
KIT_COMPAT = (
    'kit:compat/ProbeFiles.cs', 'kit:compat/Helpers.cs', 'kit:compat/Diag.cs', 'kit:compat/Phases.cs',
    'kit:compat/Settings.cs', 'kit:compat/Window.cs', 'kit:compat/Saves.cs', 'kit:compat/Clock.cs',
    'kit:compat/PowerWatch.cs', 'kit:compat/Gc.cs',
)
# MrbCompat's GPU switches (docs/gpu.md), driven by the gpu scene.
COMPAT.update({name: 'Scripts' for name in ('PerfGpu.cs', 'PerfGpuRes.cs', 'PerfGpuOverdraw.cs', 'PerfGpuProbe.cs', 'PerfGpuBerserk.cs', 'PerfGpuHeal.cs',
                                          'PerfGpuKeepRt.cs', 'PerfGpuDelirium.cs')})
# What those reference in MrbCompat (the scene registries PerfFind/PerfSpawn, the test harnesses' flags, shots and
# heartbeat, and what they reference in turn), found by compiling the set with gmcs until nothing is missing.
COMPAT.update({name: 'Scripts' for name in ('PerfSpawn.cs', 'DiagShots.cs', 'PerfCost.cs', 'PerfGpuBerserkTest.cs', 'PerfSnow.cs', 'DiagFlags.cs',
                                          'PerfCache.cs', 'DiagHeartbeat.cs', 'DiagLevels.cs', 'MenuTest.cs', 'DiagAutoplay.cs', 'DiagCorpses.cs',
                                          'DiagPhases.cs', 'DiagPivot.cs', 'DiagScene.cs', 'DiagThrown.cs', 'PerfLoad.cs', 'Characters.cs',
                                          'PerfLoadIo.cs', 'PerfLoadTable.cs', 'PerfLoadTimes.cs', 'DiagCinematics.cs',
                                          'DiagMenuPress.cs', 'PerfCanvas.cs')})
GAME = (paths.game_player(paths.find_game()[0] or paths.STEAM_GAME) or paths.STEAM_GAME) / 'Mother Russia Bleeds_Data'
# The game's RainDistortion particles (levels 6-1, 6-2, Survival 6) draw this texture with Custom/Distortion.
RAIN_TEXTURE = ('sharedassets16.assets', 104)
BELOW_NORMAL_PRIORITY_CLASS = 0x4000
ERROR = re.compile(r"^Shader (error|warning) in '([^']*)': (.*)$")


def export_rain_texture(game: Path, destination: Path):
    """The RainDistortion texture, for the test scene (unity/TestScene.cs)."""
    if destination.exists() or not (game / RAIN_TEXTURE[0]).exists():
        return
    import UnityPy

    for obj in UnityPy.load(str(game / RAIN_TEXTURE[0])).objects:
        if obj.path_id == RAIN_TEXTURE[1]:
            destination.parent.mkdir(parents=True, exist_ok=True)
            obj.read().image.save(destination)


def grabpass_control(shaders: Path, destination: Path):
    """Custom/Distortion as the GrabPass SubShader alone, renamed: the test scene draws it to show what the
    PS Vita player does with a GrabPass (draws it, or falls back to the default shader)."""
    source = (shaders / 'DistortionShader.shader').read_text(encoding='utf-8')
    source = source.replace('Shader "Custom/Distortion"', 'Shader "Test/GrabPass Distortion"', 1)
    source = source.replace('  #pragma exclude_renderers psp2\n', '')
    source = source[: source.index('\nSubShader {', source.index(' GrabPass {'))] + '\n}\n'
    destination.parent.mkdir(parents=True, exist_ok=True)
    if not destination.exists() or destination.read_text(encoding='utf-8') != source:
        destination.write_text(source, encoding='utf-8', newline='\n')


def setup(shaders: Path, game: Path):
    assets = PROJECT / 'Assets'
    export_rain_texture(game, assets / 'Gen' / 'RainDistortion_leaf.png')
    grabpass_control(shaders, assets / 'TestShaders' / 'GrabPassDistortion.shader')
    target = assets / 'Shaders'
    target.mkdir(parents=True, exist_ok=True)
    wanted = {p.name for p in shaders.glob('*.shader')}
    for old in target.glob('*.shader'):
        if old.name not in wanted:
            old.unlink()
            old.with_name(old.name + '.meta').unlink(missing_ok=True)
    for path in shaders.glob('*.shader'):
        destination = target / path.name
        if not destination.exists() or destination.read_bytes() != path.read_bytes():
            shutil.copyfile(path, destination)
    from vitakit.downgrade import pipeline as kit_pipeline

    for name, folder in {**SCRIPTS, **COMPAT}.items():
        (assets / folder).mkdir(exist_ok=True)
        source = (HERE / 'unity' / name).read_bytes() if name in SCRIPTS else (ROOT / 'tools' / 'downgrade' / 'compat' / name).read_bytes()
        destination = assets / folder / name
        if not destination.exists() or destination.read_bytes() != source:
            destination.write_bytes(source)
    (assets / 'Scripts').mkdir(exist_ok=True)
    for spec in KIT_COMPAT:
        rendered = kit_pipeline.source(spec)
        destination = assets / 'Scripts' / f'Kit{rendered.name}'
        source = rendered.read_bytes()
        if not destination.exists() or destination.read_bytes() != source:
            destination.write_bytes(source)
    return len(wanted)


def run_editor(editor: Path, target: str, development: bool, scene: str):
    log = PROJECT / f'{target}.log'
    out = PROJECT / 'build' / target
    if out.exists():
        shutil.rmtree(out)
    out.mkdir(parents=True)
    command = [
        str(editor / 'Unity.exe'), '-batchmode', '-quit', '-nographics', '-projectPath', str(PROJECT),
        '-logFile', str(log), '-executeMethod', 'ShaderTest.Run', '-target', target, '-out', str(out),
    ]  # fmt: skip
    # The scripts compile for the target's profile from the start (the pipeline's build does the same), not first for the
    # editor's default web profile, whose mscorlib lacks File.WriteAllBytes (MrbCompat's DiagShots, DiagCorpses).
    build_target = {'psp2': 'psp2', 'windows': 'win64'}.get(target)
    if build_target:
        command[1:1] = ['-buildTarget', build_target]
    if development:
        command.append('-development')
    command += ['-scene', scene]
    print(f'{target}: running the editor (log {log})', flush=True)
    # Below normal priority: the PC is shared. The editor's shader compilers inherit it.
    code = subprocess.run(command, check=False, creationflags=BELOW_NORMAL_PRIORITY_CLASS).returncode
    return code, log.read_text(encoding='utf-8', errors='replace')


def summarize(target, code, text, count):
    lines = text.splitlines()
    shaders = [line.split(' name=')[0].split('SHADERTEST shader ')[1] for line in lines if 'SHADERTEST shader ' in line]
    imports = [line for line in lines if line.startswith('SHADERTEST import-error') and 'warning=1' not in line]
    import_warnings = [line for line in lines if line.startswith('SHADERTEST import-error') and 'warning=1' in line]
    problems = defaultdict(list)
    for index, line in enumerate(lines):
        match = ERROR.match(line)
        if match:
            # The compiler's message spans the next lines, up to a blank one.
            detail = [match.group(3)]
            for follow in lines[index + 1 : index + 6]:
                if not follow.strip() or follow.startswith(('(Filename', 'Shader ')):
                    break
                detail.append(follow.strip())
            problems[(match.group(2), match.group(1))].append(' '.join(detail))
    succeeded = any('SHADERTEST Succeeded' in line for line in lines)
    errors = {name for name, kind in problems if kind == 'error'}
    report = [
        (
            f'{target}: editor exit code {code}, build {"succeeded" if succeeded else "FAILED"}; '
            f'{len(shaders)} of {count} shaders imported, {len(errors)} with errors, {len(imports)} import errors'
        ),
    ]
    if succeeded:
        report += built_programs(target)
    for (name, kind), messages in sorted(problems.items()):
        unique = sorted(set(messages))
        report.append(f'  {kind} in "{name}" ({len(messages)}x): {unique[0]}')
        report += [f'      {m}' for m in unique[1:5]]
    report += ['  ' + line for line in imports]
    # The editor runs with -nographics, so it has no GPU to check a shader against: a warning only.
    report += ['  (warning) ' + line for line in import_warnings]
    report += ['  ' + line for line in lines if 'SHADERTEST Failed' in line or 'SHADERTEST missing' in line]
    ok = succeeded and not errors and not imports and len(shaders) == count
    return ok, report


PLATFORMS = {'psp2': ['psp2'], 'windows': ['d3d9', 'd3d11']}


def built_programs(target):
    """What the build holds: per platform, the shaders and programs the editor compiled, and the shaders
    with an empty program (a variant that failed)."""
    import UnityPy

    sys.path.insert(0, str(HERE))
    import blob

    build = PROJECT / 'build' / target
    totals, empty = defaultdict(lambda: [0, 0]), []
    for path in sorted(build.rglob('*.assets')):
        for obj in UnityPy.load(str(path)).objects:
            if obj.type.name != 'Shader':
                continue
            tree = obj.read_typetree()
            name = re.match(r'\s*Shader "([^"]*)"', tree['m_Script']).group(1)
            subs = blob.subprograms(tree)
            seen = set()
            programs = re.findall(r'SubProgram "([^" ]*) ?" \{\s*GpuProgramIndex (\d+)', tree['m_Script'])
            for platform, index in programs:
                if platform not in PLATFORMS[target]:
                    continue
                if platform not in seen:
                    totals[platform][0] += 1
                    seen.add(platform)
                totals[platform][1] += 1
                if not subs[int(index)].code:
                    empty.append(f'{name} ({platform})')
    lines = [f'  built: {api}: {shaders} shaders, {count} programs' for api, (shaders, count) in totals.items()]
    if empty:
        lines.append(f'  empty programs: {", ".join(sorted(set(empty)))}')
    return lines


def main():
    global PROJECT
    parser = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    parser.add_argument('--targets', default='psp2')
    parser.add_argument('--shaders', type=Path, default=paths.LOCAL_WORK / 'shaders')
    parser.add_argument('--editor', type=Path, default=EDITOR)
    parser.add_argument('--game', type=Path, default=GAME, help='the game data folder, for the test scene texture')
    parser.add_argument('--development', action='store_true', help='a development player, which prints its log')
    parser.add_argument('--scene', choices=['grid', 'lights', 'levels', 'perf', 'gpu', 'berserk'], default='grid', help='the PS Vita test scene')
    parser.add_argument('--project', type=Path, default=PROJECT, help='the throwaway project (default work/shadertest)')
    args = parser.parse_args()
    PROJECT = args.project.resolve()
    from vitakit.downgrade import lock

    lock.require_ours('vita-build', 'tools/shaders/check_compile.py')  # before setup, which replaces the project
    count = setup(args.shaders, args.game)
    if not count:
        sys.exit(f'No shaders in {args.shaders}: run tools/shaders/translate.py first')
    report, ok = [], True
    for target in args.targets.split(','):
        code, text = run_editor(args.editor, target, args.development, args.scene)
        target_ok, lines = summarize(target, code, text, count)
        ok &= target_ok
        report += lines
        print('\n'.join(lines), flush=True)
    (PROJECT / 'results.txt').write_text('\n'.join(report) + '\n', encoding='utf-8')
    sys.exit(0 if ok else 1)


if __name__ == '__main__':
    main()
