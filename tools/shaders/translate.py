"""Rebuild the game's shaders as ShaderLab/Cg source that Unity 5.3.6p5 compiles for the PS Vita.

    uv run tools/shaders/translate.py [--game <Data dir>] [--out work/shaders] [--editor <Editor dir>]

Writes one .shader per serialized shader in the game's resources.assets and sharedassets*.assets, each
starting with the original `Shader "<name>"`, named after the shader asset (m_Name; a second asset of the
same name gets its file and path ID appended). Also writes report.txt (per shader: the variants translated
and skipped, and why), index.json (file -> shader name, asset name, source file and path ID) and, except in
the main checkout's own work/shaders, .mrb-source.json: the checkout, commit and hash of the sources
(source_digest) that wrote them, which a worktree's project stage compares with its tools/shaders
(docs/workflow.md). --out defaults to this checkout's work/shaders, the one its project stage reads.
"""

import argparse
import json
import re
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import d3d9
import shaderlab
import vita_gpu
import vita_lit

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))  # tools/: paths.py
import paths

GAME = (paths.game_player(paths.find_game()[0] or paths.STEAM_GAME) or paths.STEAM_GAME) / 'Mother Russia Bleeds_Data'
EDITOR = paths.unity_data().parent  # Unity's Editor folder: the extracted files' or an installed editor's
# Shaders that Unity 5.3.6p5 has built in under the same name. The game carries its own copies (compiled
# from the built-in source of its time); see docs/shaders.md for which to use.
BUILTIN = {
    'Sprites/Default', 'Sprites/Diffuse', 'Legacy Shaders/Transparent/VertexLit', 'Particles/Additive (Soft)',
    'Particles/Alpha Blended', 'Particles/Alpha Blended Premultiply',
}  # fmt: skip


def data_files(game: Path):
    def order(path):
        stem = path.name.split('.')[0]
        return stem.rstrip('0123456789'), int(re.sub(r'\D', '', stem) or -1)

    return sorted([game / 'resources.assets', *game.glob('sharedassets*.assets')], key=order)


def game_shaders(game: Path):
    """[(data file name, path ID, type tree)] of every Shader object in the game's asset files."""
    import UnityPy

    return [
        (path.name, obj.path_id, obj.read_typetree())
        for path in data_files(game)
        for obj in UnityPy.load(str(path)).objects
        if obj.type.name == 'Shader'
    ]


def safe(name):
    return re.sub(r'[^\w\-. ]', '_', name)


HERE = Path(__file__).resolve().parent
STAMP = paths.STAMP


# The modules the translation runs (this one and what it imports from tools/shaders), and the .cginc files
# vita_lit inlines. Not check_*.py, gxp_cost.py, vita_perf.py, ...: changing those changes no translated shader.
MODULES = ('translate', 'shaderlab', 'd3d9', 'blob', 'vita_gpu', 'vita_lit')


def source_files():
    """What the translation is made from in this checkout."""
    return [*(HERE / f'{name}.py' for name in MODULES), *sorted((HERE / 'vita').glob('*.cginc'))]


def source_digest():
    return paths.digest(source_files())


def keywords(variant):
    return ' '.join(sorted(variant)) or '(none)'


def main():
    parser = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    parser.add_argument('--game', type=Path, default=GAME, help='the game\'s "Mother Russia Bleeds_Data" folder')
    parser.add_argument('--out', type=Path, default=paths.LOCAL_WORK / 'shaders')
    parser.add_argument('--editor', type=Path, default=EDITOR, help='the Unity 5.3.6p5 Editor folder')
    parser.add_argument('names', nargs='*', help='only these shaders (by shader name or asset name)')
    args = parser.parse_args()
    builtins = shaderlab.builtin_uniforms(args.editor / 'Data' / 'CGIncludes')
    args.out.mkdir(parents=True, exist_ok=True)
    report, index, files = [], {}, set()
    counts = {'shaders': 0, 'translated': 0, 'failed': 0, 'variants': 0, 'skipped': 0}
    for data_file, path_id, tree in game_shaders(args.game):
        asset = tree['m_Name']
        name = re.match(r'\s*Shader "([^"]*)"', tree['m_Script']).group(1)
        if args.names and name not in args.names and asset not in args.names:
            continue
        counts['shaders'] += 1
        file_name = safe(asset) + '.shader'
        if file_name.lower() in files:
            file_name = f'{safe(asset)}_{data_file.split(".")[0]}_{path_id}.shader'
        files.add(file_name.lower())
        header = f'{file_name}: "{name}" ({data_file} path ID {path_id})'
        if name in BUILTIN:
            header += ' [Unity 5.3 has a built-in shader of this name]'
        try:
            result = shaderlab.shaderlab(tree, builtins)
        except (shaderlab.Failure, d3d9.Unsupported, ValueError) as error:
            counts['failed'] += 1
            report += [header, f'    FAILED: {error}', '']
            continue
        # The PS Vita's cheaper lit-sprite SubShaders (vita_lit.py, docs/lighting.md).
        source = vita_lit.add_subshaders(name, asset, result.source)
        if source != result.source:
            header += ' [+ Vita lit SubShaders]'
        # The overdraw counting SubShader in the game's Sprites/Default (vita_gpu.py, docs/gpu.md).
        counted = vita_gpu.add_subshaders(name, asset, source)
        if counted != source:
            header += ' [+ overdraw counting SubShader]'
        source = counted
        (args.out / file_name).write_text(source, encoding='utf-8', newline='\n')
        index[file_name] = {'shader': name, 'asset': asset, 'file': data_file, 'pathID': path_id}
        counts['translated'] += 1
        report.append(header)
        for number, pass_ in enumerate(result.passes):
            counts['variants'] += len(pass_.variants)
            counts['skipped'] += len(pass_.skipped)
            listed = '; '.join(map(keywords, pass_.variants))
            report.append(f'    pass {number}: {len(pass_.variants)} variants: {listed}')
            for variant, reason in pass_.skipped:
                report.append(f'        skipped {keywords(variant)}: {reason}')
            if pass_.extra:
                report.append(
                    f'        {len(pass_.extra)} keyword combinations without a program of their own take the '
                    f'closest variant: {"; ".join(map(keywords, pass_.extra))}'
                )
        report.append('')
    summary = (
        f'{counts["shaders"]} shaders: {counts["translated"]} translated, {counts["failed"]} failed; '
        f'{counts["variants"]} pass variants translated, {counts["skipped"]} skipped'
    )
    (args.out / 'report.txt').write_text('\n'.join([summary, '', *report]), encoding='utf-8', newline='\n')
    (args.out / 'index.json').write_text(json.dumps(index, indent=1), encoding='utf-8', newline='\n')
    # The stamp: what the project stage's current_shaders checks in a worktree (the sources' digest), and the game
    # the shaders were read from, which the builder checks (pipeline.common.check_made_from).
    game = paths.game_identity(args.game.resolve().parent)
    record = paths.stamp(digest=source_digest(), names=args.names, failed=counts['failed'], game=game)
    (args.out / STAMP).write_text(json.dumps(record, indent=1), encoding='utf-8', newline='\n')
    print(summary)
    print(f'Wrote {args.out}')
    sys.exit(1 if counts['failed'] else 0)


if __name__ == '__main__':
    main()
