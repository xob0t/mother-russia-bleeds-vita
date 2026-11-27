"""The pivots of single-sprite textures, which the export loses.

AssetRipper 2.0.0 writes every single-sprite texture (spriteMode 1) of this 5.3 game with `spritePivot: {x: 0.5,
y: 0.5}`. A 5.3 Sprite stores no m_Pivot (it came in 5.4.2): the pivot is in m_Offset, the rect's centre less the
pivot in pixels, so pivot = 0.5 + m_Offset / rect size. Sprite sheets (spriteMode 2) come out right; single sprites
don't. 285 of the game's 1,883 single sprites have another pivot, and the PS Vita build drew them off their place:
- held weapons (`BatteTakenSprite`: pivot x 0.10, the handle, drawn from its middle: 77 px off),
- the 1-1 glass door's break stages (`Vitre1-3`), thrown heads (`*_TETE_Taken`),
- the characters' pick-up and ground-punched poses (`*_Ramasse*`, `*_Groundpunched*`), and more.

`uv run tools/pipeline/sprite_pivots.py` reads the installed game (UnityPy) and the export, and writes
sprite_pivots.json: {export path: [pivot x, pivot y]} for every single sprite whose pivot isn't the export's. The
project stage (textures.texture_overlay) puts those pivots into the .metas before the texture rule, so the budget
transform keeps them too. `--check` only compares the table with a fresh scan.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
TABLE = HERE / 'sprite_pivots.json'
NUM = r'-?[0-9.eE+-]+'
PIVOT = re.compile(rf'^  spritePivot: \{{x: ({NUM}), y: ({NUM})\}}$', re.M)
ALIGNMENT = re.compile(r'^  alignment: (\d+)$', re.M)
ALIGNMENT_PIVOTS = {
    0: (0.5, 0.5), 1: (0, 1), 2: (0.5, 1), 3: (1, 1), 4: (0, 0.5), 5: (1, 0.5), 6: (0, 0), 7: (0.5, 0), 8: (1, 0),
}
TOLERANCE = 1e-4  # of the normalized pivot: 0.02 px on a 192-px sprite


def load() -> dict[str, tuple[float, float]]:
    return {path: tuple(p) for path, p in json.loads(TABLE.read_text(encoding='utf-8')).items()}


def meta_pivot(meta: str) -> tuple[float, float] | None:
    """A single sprite's pivot as its .meta gives it (spriteMode 1), or None for anything else."""
    if not re.search(r'^  spriteMode: 1$', meta, re.M):
        return None
    alignment = int(ALIGNMENT.search(meta)[1])
    pivot = PIVOT.search(meta)
    return ALIGNMENT_PIVOTS.get(alignment, (float(pivot[1]), float(pivot[2])))


def apply(meta: str, pivot: tuple[float, float]) -> str:
    """The .meta with this pivot: custom alignment (9) and spritePivot."""
    if meta_pivot(meta) is None:
        raise ValueError('not a single-sprite .meta')
    meta = ALIGNMENT.sub('  alignment: 9', meta, count=1)
    return PIVOT.sub(f'  spritePivot: {{x: {_fmt(pivot[0])}, y: {_fmt(pivot[1])}}}', meta, count=1)


def _fmt(v: float) -> str:
    return str(int(v)) if float(v).is_integer() else repr(round(v, 6))


def game_single_sprites(data: Path):
    """{texture name: [(width, height, pivot, texture object)]} for the game's sprites that are their texture's only
    sprite under its name (a single sprite: sprite and texture share the name, the rect starts at 0, 0)."""
    import UnityPy

    env = UnityPy.load(str(data))
    sizes, out = {}, {}
    for obj in env.objects:
        if obj.type.name != 'Sprite':
            continue
        d = obj.read_typetree()
        tex = d['m_RD']['texture']
        if tex['m_PathID'] == 0:
            continue
        files = obj.assets_file.externals
        tfile = obj.assets_file if tex['m_FileID'] == 0 else None
        if tfile is None:
            name = files[tex['m_FileID'] - 1].path.split('/')[-1].lower()
            tfile = next((f for f in env.assets if f.name.lower() == name), None)
            if tfile is None:
                continue
        tobj = tfile.objects.get(tex['m_PathID'])
        if tobj is None:
            continue
        key = (tfile.name, tex['m_PathID'])
        if key not in sizes:
            t = tobj.read()
            sizes[key] = (t.m_Name, t.m_Width, t.m_Height)
        tname, tw, th = sizes[key]
        r, o = d['m_Rect'], d['m_Offset']
        if d['m_Name'] != tname or r['x'] != 0 or r['y'] != 0 or not r['width'] or not r['height']:
            continue
        pivot = (0.5 + o['x'] / r['width'], 0.5 + o['y'] / r['height'])
        out.setdefault(tname, []).append((tw, th, pivot, tobj))
    return out


def _same(a, b):
    return abs(a[0] - b[0]) <= TOLERANCE and abs(a[1] - b[1]) <= TOLERANCE


def scan(data: Path, assets: Path):
    """(table, report): the export's single sprites whose game pivot differs from their .meta's."""
    import numpy as np
    from PIL import Image

    Image.MAX_IMAGE_PIXELS = None
    game = game_single_sprites(data)
    table, report = {}, {'single sprites': 0, 'unmatched': [], 'by pixels': 0}
    for meta_path in sorted(assets.rglob('*.png.meta')):
        meta = meta_path.read_text(encoding='utf-8')
        if 'TextureImporter:' not in meta or not re.search(r'^  textureType: 8$', meta, re.M):
            continue
        current = meta_pivot(meta)
        if current is None:
            continue
        report['single sprites'] += 1
        image = meta_path.with_suffix('')
        stem = image.name[: -len('.png')]
        with Image.open(image) as im:
            size = im.size
        cands = game.get(stem) or (game.get(re.sub(r'_\d+$', '', stem)) if re.search(r'_\d+$', stem) else None) or []
        cands = [c for c in cands if (c[0], c[1]) == size]
        pivots = []
        for c in cands:
            if not any(_same(c[2], p) for p in pivots):
                pivots.append(c[2])
        if len(pivots) > 1:  # same name and size, other pivots: the one whose pixels are the export's
            with Image.open(image) as im:
                mine = np.asarray(im.convert('RGBA'))
            hits = [c[2] for c in cands if np.array_equal(np.asarray(c[3].read().image.convert('RGBA')), mine)]
            pivots = [p for i, p in enumerate(hits) if not any(_same(p, q) for q in hits[:i])]
            report['by pixels'] += 1
        if len(pivots) != 1:
            report['unmatched'].append((stem, size, len(cands), len(pivots)))
            continue
        if not _same(pivots[0], current):
            table[meta_path.relative_to(assets).as_posix()[: -len('.meta')]] = [round(v, 6) for v in pivots[0]]
    return table, report


def main():
    sys.path.insert(0, str(HERE.parent))
    from pipeline.common import RIP, game_data

    parser = argparse.ArgumentParser(description=__doc__.split('\n\n')[0])
    parser.add_argument('--check', action='store_true', help="compare the table with a fresh scan; don't write")
    args = parser.parse_args()
    table, report = scan(game_data(), RIP / 'ExportedProject' / 'Assets')
    print(f"{report['single sprites']} single sprites in the export, {len(table)} with another pivot in the game, "
          f"{report['by pixels']} told apart by their pixels, {len(report['unmatched'])} not matched")
    for stem, size, n, m in report['unmatched']:
        print(f'  not matched: {stem} {size[0]}x{size[1]} ({n} game sprites of that name and size, {m} pivots)')
    if args.check:
        old = load()
        diff = sorted(set(old) ^ set(table)) + sorted(p for p in set(old) & set(table) if not _same(old[p], table[p]))
        print('table current' if not diff else f'table differs: {diff[:20]}')
        sys.exit(1 if diff else 0)
    lines = [f' {json.dumps(path)}: {json.dumps(pivot)}' for path, pivot in sorted(table.items())]
    TABLE.write_text('{\n' + ',\n'.join(lines) + '\n}\n', encoding='utf-8')
    print(f'wrote {TABLE}')


if __name__ == '__main__':
    main()
