"""The game's own sprite geometry (rect and pivot), for what the export loses.

A 5.3 Sprite has no m_Pivot (it came in 5.4.2): its pivot is in m_Offset, the rect's centre less the pivot in
pixels, so pivot = 0.5 + m_Offset / rect size. AssetRipper 2.0.0 writes every single-sprite texture (spriteMode 1)
of this game as the whole image with `spritePivot: {x: 0.5, y: 0.5}`, which loses two things:

- the pivot (282 single sprites have another one: held weapons pivot at the handle, the 1-1 lab door glass and
  many props at the bottom, thrown heads, the characters' pick-up poses, ...);
- the rect, for the 20 textures the game's import scaled down to its maxTextureSize (Paralax, Voitures, Pont,
  Grillage, the Tunnel_Ventilo fans, PortesFermeesRefectoire, ...): their sprite is a fraction of a texel short of
  the texture (Paralax: 2041.69 of 2048 texels), so even a centred pivot sits up to 3 px off.

Sprite sheets (spriteMode 2) come out with the game's textureRect as their rect and the pivot moved to match, so they
land where the game draws them; this module checks that too, and gives any sheet sprite whose pivot differs the
game's.

`load(data, exported)` returns {export path: {'single': {'rect': [x, y, w, h] | None, 'pivot': [px, py]}} or
{'sheet': {sprite name: [px, py]}}} for every texture whose geometry isn't the game's. It reads the game with UnityPy
(sprites only, a few seconds; the textures of the few same-named, same-sized candidates are decoded to tell them
apart by their pixels) and caches the answer in work/game-sprites.json, keyed by the game's files and the export's
stamp. `apply(meta, entry, size, name)` puts an entry into a .meta. Replaces the hand-kept sprite_pivots.json.

    uv run tools/pipeline/game_sprites.py        # scan, print what differs, refresh the cache
"""

from __future__ import annotations

import hashlib
import json
import re
import sys
from collections import defaultdict
from pathlib import Path

HERE = Path(__file__).resolve().parent
NUM = r'-?[0-9.eE+-]+'
VERSION = 2  # 2: sprite names repeated in a texture are skipped and counted
PX = 0.01  # source pixels: a pivot or rect closer than this to the export's is the export's
ALIGNMENT_PIVOTS = {
    0: (0.5, 0.5), 1: (0, 1), 2: (0.5, 1), 3: (1, 1), 4: (0, 0.5), 5: (1, 0.5), 6: (0, 0), 7: (0.5, 0), 8: (1, 0),
}
PIVOT = re.compile(rf'^  spritePivot: \{{x: ({NUM}), y: ({NUM})\}}$', re.MULTILINE)
ALIGNMENT = re.compile(r'^  alignment: (\d+)$', re.MULTILINE)
SHEET_SPRITE = re.compile(
    r'(      name: (.*)\n      rect:\n        serializedVersion: 2\n        x: (' + NUM + r')\n        y: (' + NUM
    + r')\n        width: (' + NUM + r')\n        height: (' + NUM + r')\n      alignment: )(\d+)(\n      pivot: '
    r'\{x: )(' + NUM + r')(, y: )(' + NUM + r')(\})'
)


def _fmt(v: float) -> str:
    return str(int(v)) if float(v).is_integer() else repr(round(v, 6))


def base(name):
    return re.sub(r'_\d+$', '', name)


# ---------------------------------------------------------------- the game


def game_textures(data: Path):
    """{texture name: [{'size': (w, h), 'sprites': {name: (rect, pivot texel, ppu)}, 'count': sprites,
    'repeated': names more than one sprite of the texture has, 'obj': texture object}]}"""
    import UnityPy

    env = UnityPy.load(str(data))
    files = {f.name.lower(): f for f in env.assets}
    textures = {}
    for obj in env.objects:
        if obj.type.name != 'Sprite':
            continue
        d = obj.read_typetree()
        t = d['m_RD']['texture']
        af = obj.assets_file
        tf = af if t['m_FileID'] == 0 else files.get(af.externals[t['m_FileID'] - 1].path.split('/')[-1].lower())
        if tf is None or t['m_PathID'] not in tf.objects:
            continue
        key = (tf.name.lower(), t['m_PathID'])
        if key not in textures:
            tobj = tf.objects[t['m_PathID']]
            td = tobj.read_typetree()
            textures[key] = {'name': td['m_Name'], 'size': (td['m_Width'], td['m_Height']), 'sprites': {},
                             'count': 0, 'repeated': set(), 'obj': tobj}
        r, o = d['m_Rect'], d['m_Offset']
        pivot = (r['x'] + r['width'] / 2 + o['x'], r['y'] + r['height'] / 2 + o['y'])
        t = textures[key]
        t['count'] += 1
        if d['m_Name'] in t['sprites']:  # two sprites of one name in a texture: not matched by name (scan)
            t['repeated'].add(d['m_Name'])
        t['sprites'][d['m_Name']] = ((r['x'], r['y'], r['width'], r['height']), pivot, d['m_PixelsToUnits'])
    by_name = defaultdict(list)
    for t in textures.values():
        by_name[t['name']].append(t)
    return by_name


# ---------------------------------------------------------------- the export


def export_sprites(meta: str, size):
    """('single', rect, pivot texel, ppu) or ('sheet', {name: (rect, pivot texel)}, ppu), or None."""
    if not re.search(r'^  textureType: 8$', meta, re.MULTILINE):
        return None
    mode = int(re.search(r'^  spriteMode: (\d+)$', meta, re.MULTILINE)[1])
    ppu = float(re.search(rf'^  spritePixelsToUnits: ({NUM})$', meta, re.MULTILINE)[1])
    if mode == 1:
        p = PIVOT.search(meta)
        px, py = ALIGNMENT_PIVOTS.get(int(ALIGNMENT.search(meta)[1]), (float(p[1]), float(p[2])))
        return 'single', (0, 0, size[0], size[1]), (px * size[0], py * size[1]), ppu
    if mode != 2:
        return None
    sprites, repeated = {}, set()
    for m in SHEET_SPRITE.finditer(meta):
        x, y, w, h = (float(m[i]) for i in (3, 4, 5, 6))
        px, py = ALIGNMENT_PIVOTS.get(int(m[7]), (float(m[9]), float(m[11])))
        name = m[2].strip()
        if name in sprites:
            repeated.add(name)
        sprites[name] = ((x, y, w, h), (x + px * w, y + py * h))
    for name in repeated:  # matched by name only: a name two sprites share can't be told apart
        del sprites[name]
    return 'sheet', sprites, ppu, repeated


def _close(a, b, tol=PX):
    return all(abs(x - y) <= tol for x, y in zip(a, b, strict=True))


def _pixels_match(tobj, png: Path):
    import numpy as np
    from PIL import Image

    Image.MAX_IMAGE_PIXELS = None
    with Image.open(png) as im:
        mine = np.asarray(im.convert('RGBA'))
    return np.array_equal(np.asarray(tobj.read().image.convert('RGBA')), mine)


def scan(data: Path, assets: Path):
    """(table, report): see the module's docstring."""
    from PIL import Image

    Image.MAX_IMAGE_PIXELS = None
    game = game_textures(data)
    table = {}
    report = {'single': 0, 'sheet sprites': 0, 'pivots': 0, 'rects': 0, 'sheet pivots': 0, 'by pixels': 0,
              'repeated names': 0, 'unmatched': []}
    for meta_path in sorted(assets.rglob('*.png.meta')):
        meta = meta_path.read_text(encoding='utf-8')
        if 'TextureImporter:' not in meta:
            continue
        png = meta_path.with_suffix('')
        with Image.open(png) as im:
            size = im.size
        mine = export_sprites(meta, size)
        if mine is None:
            continue
        stem = png.name[: -len('.png')]
        path = png.relative_to(assets).as_posix()
        cands = [t for t in game.get(stem, []) + (game.get(base(stem), []) if base(stem) != stem else [])
                 if tuple(t['size']) == size]
        if mine[0] == 'single':
            report['single'] += 1
            cands = [t for t in cands if t['count'] == 1 and next(iter(t['sprites'])) in (stem, base(stem))]
            geoms = []
            for t in cands:
                g = next(iter(t['sprites'].values()))
                if not any(_close(g[0], h[0]) and _close(g[1], h[1]) for h, _ in geoms):
                    geoms.append((g, t))
            if len(geoms) > 1:  # same name and size, other geometry: the one whose pixels are the export's
                report['by pixels'] += 1
                geoms = [(g, t) for g, t in geoms if _pixels_match(t['obj'], png)]
            if len(geoms) != 1:
                report['unmatched'].append((path, len(cands), len(geoms)))
                continue
            (rect, pivot, ppu), _ = geoms[0]
            if abs(ppu - mine[3]) > 1e-3:
                report['unmatched'].append((path, 'ppu', ppu, mine[3]))
                continue
            full = _close(rect, mine[1])
            if full and _close(pivot, mine[2]):
                continue
            entry = {'rect': None if full else [round(v, 6) for v in rect],
                     'pivot': [round((pivot[0] - rect[0]) / rect[2], 8), round((pivot[1] - rect[1]) / rect[3], 8)]}
            report['pivots' if full else 'rects'] += 1
            table[path] = {'single': entry}
            continue
        # a sheet: the export's rect is the game's textureRect; the pivot texel must be the game's
        sprites = mine[1]
        report['sheet sprites'] += len(sprites)
        report['repeated names'] += len(mine[3])
        best = None
        for t in cands:
            if set(t['sprites']) >= set(sprites) | mine[3]:
                names = [n for n in sprites if n not in t['repeated']]
                report['repeated names'] += len(sprites) - len(names) if best is None else 0
                off = {n: t['sprites'][n] for n in names if not _close(t['sprites'][n][1], sprites[n][1])}
                if best is None or len(off) < len(best):
                    best = off
        if best is None:
            report['unmatched'].append((path, len(cands), 'sheet'))
            continue
        if best:
            report['sheet pivots'] += len(best)
            table[path] = {'sheet': {
                n: [round((g[1][0] - sprites[n][0][0]) / sprites[n][0][2], 8),
                    round((g[1][1] - sprites[n][0][1]) / sprites[n][0][3], 8)] for n, g in best.items()}}
    return table, report


# ---------------------------------------------------------------- cache and apply


def cache_key(data: Path, exported: Path):
    h = hashlib.sha256(f'v{VERSION}\n'.encode())
    for p in sorted(data.iterdir()):
        if p.is_file() and p.name != 'output_log.txt':
            s = p.stat()
            h.update(f'{p.name} {s.st_size} {s.st_mtime_ns}\n'.encode())
    stamp = exported.parent / 'mrb-rip.txt'
    h.update(stamp.read_bytes() if stamp.exists() else b'no stamp')
    return h.hexdigest()[:20]


def load(data: Path, exported: Path, cache: Path):
    """(table, report) for the game at `data` and the export at `exported` (its ExportedProject), cached."""
    key = cache_key(data, exported)
    try:
        cached = json.loads(cache.read_text(encoding='utf-8'))
        if cached.get('key') == key:
            return cached['table'], cached['report']
    except (OSError, ValueError):
        pass
    table, report = scan(data, exported / 'Assets')
    cache.write_text(json.dumps({'key': key, 'table': table, 'report': report}), encoding='utf-8')
    return table, report


def apply(meta: str, entry: dict, size, name: str) -> str:
    """The .meta with the game's geometry: a single sprite's pivot (alignment 9), or its rect too (then it becomes
    spriteMode 2 with one sprite at file ID 21300000, as the texture rule makes every single sprite), or a sheet's
    pivots."""
    if 'single' in entry:
        e = entry['single']
        if not re.search(r'^  spriteMode: 1$', meta, re.MULTILINE):
            raise ValueError('not a single-sprite .meta')
        meta = ALIGNMENT.sub('  alignment: 9', meta, count=1)
        meta = PIVOT.sub(f"  spritePivot: {{x: {_fmt(e['pivot'][0])}, y: {_fmt(e['pivot'][1])}}}", meta, count=1)
        if e['rect'] is not None:
            sys.path.insert(0, str(HERE.parent / 'budget'))
            import sheet

            meta = sheet._single_to_multiple(meta, size[0], size[1], name, rect=e['rect'])  # noqa: SLF001
        return meta
    pivots = entry['sheet']

    def repl(m):
        p = pivots.get(m[2].strip())
        if p is None:
            return m[0]
        return ''.join([m[1], '9', m[8], _fmt(p[0]), m[10], _fmt(p[1]), m[12]])

    return SHEET_SPRITE.sub(repl, meta)


def main():
    import common

    common.normalize_game_cli()
    table, report = load(
        common.mrb_game_data(common.default_game()),
        common.WORK / f'rip-{common.TARGET}' / 'ExportedProject',
        common.WORK / 'game-sprites.json',
    )
    print(f"{report['single']} single sprites and {report['sheet sprites']} sheet sprites in the export: "
          f"{report['pivots']} single sprites get the game's pivot, {report['rects']} its rect and pivot, "
          f"{report['sheet pivots']} sheet sprites its pivot; {report['by pixels']} told apart by their pixels, "
          f"{report['repeated names']} sheet sprites skipped for a name repeated in their texture, "
          f"{len(report['unmatched'])} not matched")
    for u in report['unmatched']:
        print('  not matched:', u)
    for path, e in sorted(table.items()):
        if ('single' in e and e['single']['rect'] is not None) or 'sheet' in e:
            print(' ', path, e)


if __name__ == '__main__':
    main()
