"""Build Mother Russia Bleeds for the PS Vita with its own Unity, 5.3.6p5 (PLAN.md, route B).

    uv run tools/pipeline.py all [--development] [--unity]
    uv run tools/pipeline.py rip|project|build|package [options]

Stages (docs/pipeline.md, docs/build.md):
  rip      AssetRipper exports the game as a 5.3.6p5 project into work/rip-5.3.6p5 (cached).
  project  Assemble work/mrb-5.3.6p5-vita from the export: game DLLs as plugins, Vita settings,
           texture and audio import rules, translated shaders, the editor build script.
  build    Build the PS Vita IL2CPP player into builds/mrb-vita: without the editor (tools/builder,
           docs/builder.md), or with --unity the 5.3.6p5 editor in batch mode.
  package  builds/mrb-vita.vpk (tools/package_vpk.py).
  all      All four in order.
"""

import argparse
import os
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import paths


def stage_rip(args):
    from pipeline import rip

    rip.rip(Path(args.game), force=args.force_rip)


def stage_project(args):
    from pipeline import project

    project.assemble(Path(args.game), reuse_code=args.reuse_code)


def stage_build(args):
    from pipeline import build

    build.build(development=args.development, scenes=args.scenes, unity=args.unity)


def stage_package(args):
    from pipeline import build

    build.package(any_build=args.any_build)


STAGES = {'rip': stage_rip, 'project': stage_project, 'build': stage_build, 'package': stage_package}


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('stage', choices=[*STAGES, 'all'])
    parser.add_argument('--game', help="the game's folder, Steam's or GOG's (read only; default MRB_GAME, Steam's "
                        "install, else GOG's)")
    parser.add_argument('--development', action='store_true', help='a development player (Debug.Log reaches the log)')
    parser.add_argument('--force-rip', action='store_true', help='export again even if the cached export is current')
    parser.add_argument('--reuse-code', action='store_true', help="project: use work/managed as it is, without tools/rewrite.py")
    parser.add_argument('--any-build', action='store_true', help='package: a build still running, failed or killed')
    parser.add_argument('--scenes', type=int, default=None, help='--unity: build only the first N scenes (a test build)')
    parser.add_argument('--unity', action='store_true', help='build with the Unity editor instead of tools/builder')
    args = parser.parse_args()
    # One game for every stage and the tools they start (the builder, translate.py, livearea.py): --game wins. Set
    # before pipeline.common is imported: its export and project folders depend on the game's source.
    if args.game:
        os.environ['MRB_GAME'] = str(Path(args.game))
    from pipeline import common
    from pipeline.common import log

    args.game = str(common.GAME)
    os.environ['MRB_GAME'] = args.game
    log(f'Game: {common.GAME} ({common.SOURCE}); export {common.RIP.name}, project {common.PROJECT.name}')
    stages = list(STAGES) if args.stage == 'all' else [args.stage]
    if {'build', 'package'} & set(stages):
        import lock

        # builds/ and the builder's caches in work/builder are shared by every checkout: one build at a time
        lock.require_build_lock(f'tools/pipeline.py {args.stage}', 'writes builds/ and the shared build caches')
    for name in stages:
        log(f'== {name}')
        STAGES[name](args)
    common.progress.done('Done: ' + ', '.join(stages))


if __name__ == '__main__':
    main()
