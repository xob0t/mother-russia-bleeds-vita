"""Where every sprite lands in the world: the game's own data against the PS Vita build (or the project).

The player puts a sprite's texel u at world x = (u - pivot) / pixelsPerUnit, where the pivot is the rect's centre
plus m_Offset (a 5.3 Sprite has no m_Pivot). For each Sprite the audit draws its texels (its texture rect, from the
decoded texture) that way twice, from the game's data (the Steam release, read only) and from the port's, on the
game's own texel grid, and finds the whole-pixel shift that lines the two up best (least squared alpha
difference). A shift of 0 means the port draws it within half a source pixel of the game's place; anything else is
listed. It also gives, at that shift, the share of the sprite's texels whose alpha differs by more than a quarter
(`differs`): a sprite drawn at the wrong scale, or with stray texels at its edge, shows there.

Every misplaced sprite gets a cause:
- `export: ...`: the export's .meta already has it elsewhere (rect, pivot or pixelsPerUnit against the game's),
- `importer shrank it`: the port's pixelsPerUnit is not the game's over a whole factor: the PSP2 maxTextureSize was
  below the image, and Unity scaled the texture again, rounding the sprites' rects,
- `texture rule`: the export has it right and the pipeline's transform moved it.

    uv run tools/pipeline/sprite_audit.py                     # game against builds/mrb-vita (the current build)
    uv run tools/pipeline/sprite_audit.py --build X.vpk       # against a VPK (its data is unpacked to work/)
    uv run tools/pipeline/sprite_audit.py --project           # against the texture overlay this checkout makes:
                                                              # its .metas and PNGs, as the importer reads them
    uv run tools/pipeline/sprite_audit.py --export            # against the export as AssetRipper wrote it

Writes work/sprite-audit/<target>.json (every sprite's numbers) and prints the summary by cause. The project run
needs no editor and no build lock; it runs the texture stage (cached) the way the project stage does.
"""

from __future__ import annotations

import argparse
import ctypes
import json
import math
import re
import sys
import zipfile
from collections import Counter, OrderedDict, defaultdict
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))

from pipeline.common import BUILD, RIP, WORK, game_data  # noqa: E402

OUT = WORK / 'sprite-audit'
NUM = r'-?[0-9.eE+-]+'
MAX_CANDIDATES = 6
# A halved texture has one texel for 2 x 2 source pixels: the best whole-pixel alignment of its point-sampled texels
# can be 1 source px either way without anything being misplaced.
REDRAWN_CAUSE = 'redrawn on purpose (rewriter/prompt_assets.py: PS Vita button art)'
HALVED = 'within the halving: 1 source px on 1/2 art, at 0 against the game halved the ideal way'
EXPLAINED = (HALVED, REDRAWN_CAUSE)
REDRAWN = {'L1', 'R1', 'L2', 'R2', 'Options', 'R3_0'}  # and EcranControls_PS4_*: prompt_assets.py
SEARCH = 3  # whole source pixels searched around the centres' difference
DIFFERS = 64  # alpha difference (of 255) that counts a texel as different
ALIGNMENT_PIVOTS = {
    0: (0.5, 0.5), 1: (0, 1), 2: (0.5, 1), 3: (1, 1), 4: (0, 0.5), 5: (1, 0.5), 6: (0, 0), 7: (0.5, 0), 8: (1, 0),
}


def below_normal():
    if sys.platform == 'win32':
        k = ctypes.windll.kernel32
        k.SetPriorityClass(k.GetCurrentProcess(), 0x4000)


def record(name, tex, handle, rect, offset, ppu, border, trect, file=None):
    pu = rect['x'] + rect['width'] / 2 + offset['x']
    pv = rect['y'] + rect['height'] / 2 + offset['y']
    return {'name': name, 'tex': tex, 'handle': handle, 'file': file, 'rect': rect, 'offset': offset, 'ppu': ppu,
            'border': border, 'trect': trect, 'pivot': (pu, pv)}


def trect_box(r):
    """The drawn rect's box in world units."""
    t, (pu, pv), ppu = r['trect'], r['pivot'], r['ppu']
    return [(t['x'] - pu) / ppu, (t['y'] - pv) / ppu, (t['x'] + t['width'] - pu) / ppu,
            (t['y'] + t['height'] - pv) / ppu]


# ---------------------------------------------------------------- sources: a player's data, or .metas and PNGs


class Images:
    """Decoded textures (RGBA, rows from the bottom), a few at a time."""

    def __init__(self, load, keep=6):
        self.load, self.keep, self.cache = load, keep, OrderedDict()

    def __call__(self, handle):
        import numpy as np

        if handle in self.cache:
            self.cache.move_to_end(handle)
            return self.cache[handle]
        image = np.ascontiguousarray(np.flipud(np.asarray(self.load(handle).convert('RGBA'))))
        self.cache[handle] = image
        while len(self.cache) > self.keep:
            self.cache.popitem(last=False)
        return image


def player_source(data: Path):
    """(records, images) for every Sprite of a player data folder (the game's or a build's)."""
    import UnityPy

    env = UnityPy.load(str(data))
    files = {f.name.lower(): f for f in env.assets}
    names, records = {}, []
    for obj in env.objects:
        if obj.type.name != 'Sprite':
            continue
        d = obj.read_typetree()
        rd, t = d['m_RD'], d['m_RD']['texture']
        af = obj.assets_file
        tf = af if t['m_FileID'] == 0 else files.get(af.externals[t['m_FileID'] - 1].path.split('/')[-1].lower())
        if tf is None or t['m_PathID'] not in tf.objects:
            continue
        handle = (tf.name.lower(), t['m_PathID'])
        if handle not in names:
            names[handle] = tf.objects[t['m_PathID']].read_typetree()['m_Name']
        records.append(record(d['m_Name'], names[handle], handle, d['m_Rect'], d['m_Offset'], d['m_PixelsToUnits'],
                              d['m_Border'], rd['textureRect'], af.name))
    return records, Images(lambda h: files[h[0]].objects[h[1]].read().image)


def meta_sprites(meta: str, size, stem: str):
    """[(name, rect, pivot, ppu, border)] as the 5.3 importer makes them from a .meta, for an image of `size`."""
    if not re.search(r'^  textureType: 8$', meta, re.M):
        return []
    mode = int(re.search(r'^  spriteMode: (\d+)$', meta, re.M)[1])
    ppu = float(re.search(rf'^  spritePixelsToUnits: ({NUM})$', meta, re.M)[1])
    if mode == 1:
        alignment = int(re.search(r'^  alignment: (\d+)$', meta, re.M)[1])
        p = re.search(rf'^  spritePivot: \{{x: ({NUM}), y: ({NUM})\}}$', meta, re.M)
        b = re.search(rf'^  spriteBorder: \{{x: ({NUM}), y: ({NUM}), z: ({NUM}), w: ({NUM})\}}$', meta, re.M)
        rect = {'x': 0.0, 'y': 0.0, 'width': float(size[0]), 'height': float(size[1])}
        pivot = ALIGNMENT_PIVOTS.get(alignment, (float(p[1]), float(p[2])))
        return [(stem, rect, pivot, ppu, [float(b[i]) for i in range(1, 5)])]
    if mode != 2:
        return []
    block = re.compile(
        r'      name: (.*)\n      rect:\n        serializedVersion: 2\n        x: (' + NUM + r')\n        y: (' + NUM
        + r')\n        width: (' + NUM + r')\n        height: (' + NUM + r')\n      alignment: (\d+)\n      pivot: '
        r'\{x: (' + NUM + r'), y: (' + NUM + r')\}\n      border: \{x: (' + NUM + r'), y: (' + NUM + r'), z: ('
        + NUM + r'), w: (' + NUM + r')\}'
    )
    out = []
    for m in block.finditer(meta):
        rect = dict(zip(('x', 'y', 'width', 'height'), (float(m[i]) for i in range(2, 6)), strict=True))
        pivot = ALIGNMENT_PIVOTS.get(int(m[6]), (float(m[7]), float(m[8])))
        out.append((m[1].strip(), rect, pivot, ppu, [float(m[i]) for i in range(9, 13)]))
    return out


def editor_source(textures):
    """(records, images) from (stem, PNG, .meta text) triples, as the importer makes the sprites."""
    from PIL import Image

    Image.MAX_IMAGE_PIXELS = None
    records = []
    for stem, png, meta in textures:
        if 'textureType: 8' not in meta:
            continue
        with Image.open(png) as im:
            size = im.size
        for name, rect, pivot, ppu, border in meta_sprites(meta, size, stem):
            offset = {'x': (pivot[0] - 0.5) * rect['width'], 'y': (pivot[1] - 0.5) * rect['height']}
            records.append(record(name, stem, str(png), rect, offset, ppu, dict(zip('xyzw', border, strict=True)),
                                  rect))
    return records, Images(Image.open)


def export_textures():
    assets = RIP / 'ExportedProject' / 'Assets'
    for meta_path in sorted(assets.rglob('*.png.meta')):
        png = meta_path.with_suffix('')
        yield png.name[: -len('.png')], png, meta_path.read_text(encoding='utf-8')


def project_textures():
    """What this checkout's project stage writes for every texture (textures.texture_overlay): PNG and .meta."""
    from pipeline import textures

    exported = RIP / 'ExportedProject'
    assets = exported / 'Assets'
    overlay = textures.texture_overlay(exported)
    out = []
    for stem, png, meta in export_textures():
        relative = Path('Assets') / png.relative_to(assets)
        new_meta = overlay.get(relative.with_name(relative.name + '.meta'))
        out.append((stem, overlay.get(relative, png), new_meta.decode('utf-8') if new_meta else meta))
    return out


def unpack_vpk(vpk: Path) -> Path:
    dest = OUT / 'vpk' / vpk.stem
    if not (dest / '.unpacked').exists():
        with zipfile.ZipFile(vpk) as z:
            for i in z.infolist():
                if i.filename.startswith('Media/') and not i.filename.startswith(('Media/Managed/', 'Media/Modules/')):
                    z.extract(i, dest)
        (dest / '.unpacked').write_text(vpk.name)
    return dest / 'Media'


# ---------------------------------------------------------------- pairing


def base(name):
    return re.sub(r'_\d+$', '', name)


def pair(game, port):
    """[(game record, port record)] matched by texture and sprite name, and the unmatched port records. The export
    names textures that share a name Foo, Foo_0, Foo_1 ..., and a single sprite after its texture, so the port's
    (Foo_0, Foo_0) is the game's (Foo, Foo_0) or (Foo, Foo). A name that repeats goes to the game sprite whose
    drawn rect has the same size in the world and the closest place; when several do (the same name in several
    files: other art), the audit compares each and keeps the one that lines up best."""
    g = defaultdict(list)
    for r in game:
        g[(r['tex'], r['name'])].append(r)
    pairs, alone = [], []
    for r in port:
        keys = [(r['tex'], r['name']), (base(r['tex']), r['name'])]
        if r['name'] == r['tex']:
            keys.append((base(r['tex']), base(r['name'])))
        cands = [c for k in keys for c in g.get(k, [])]
        if not cands:
            alone.append(r)
            continue
        pb = trect_box(r)

        def distance(c, pb=pb):
            cb = trect_box(c)
            size = abs((cb[2] - cb[0]) - (pb[2] - pb[0])) + abs((cb[3] - cb[1]) - (pb[3] - pb[1]))
            return (round(size * c['ppu']) > 4, sum(abs(a - b) for a, b in zip(cb, pb, strict=True)))

        cands.sort(key=distance)
        pairs.append((cands[:MAX_CANDIDATES], r))
    return pairs, alone


# ---------------------------------------------------------------- the measure


def region(r, image):
    t = r['trect']
    h, w = image.shape[:2]
    return (max(0, math.floor(t['x'] + 1e-3)), max(0, math.floor(t['y'] + 1e-3)),
            min(w, math.ceil(t['x'] + t['width'] - 1e-3)), min(h, math.ceil(t['y'] + t['height'] - 1e-3)))


def centre(r, image):
    """The alpha-weighted centre of a sprite's drawn texels in world units, or None if it draws nothing."""
    import numpy as np

    u0, v0, u1, v1 = region(r, image)
    if u1 <= u0 or v1 <= v0:
        return None
    a = image[v0:v1, u0:u1, 3].astype(np.float64)
    mass = a.sum()
    if mass <= 0:
        return None
    pu, pv = r['pivot']
    return (float((a.sum(axis=0) * (np.arange(u0, u1) + 0.5 - pu)).sum() / mass / r['ppu']),
            float((a.sum(axis=1) * (np.arange(v0, v1) + 0.5 - pv)).sum() / mass / r['ppu']))


def premultiplied(rgba):
    import numpy as np

    out = rgba.astype(np.float32)
    out[..., :3] *= out[..., 3:4] / 255
    return out


def bands(n, width=16, budget=500):
    """Indices 0..n-1, or bands of `width` of them spread over n when n is more than `budget`."""
    import numpy as np

    idx = np.arange(n)
    if n <= budget:
        return idx
    every = math.ceil(n / budget)
    return idx[(idx // width) % every == 0]


def compare(g, gi, p, pi):
    """{'shift': [dx, dy] source px, 'differs': share, 'centre': [dx, dy]} for a game sprite g (image gi) and the
    port's p (image pi)."""
    import numpy as np

    gc, pc = centre(g, gi), centre(p, pi)
    if gc is None or pc is None:
        return {'empty': [gc is None, pc is None]}
    ppu = g['ppu']
    coarse = [round((pc[i] - gc[i]) * ppu) for i in (0, 1)]
    u0, v0, u1, v1 = region(g, gi)
    m = SEARCH
    # premultiplied colour and alpha: alpha alone can't place an opaque background
    a = np.zeros((v1 - v0 + 2 * m, u1 - u0 + 2 * m, 4), np.float32)
    a[m:-m, m:-m] = premultiplied(gi[v0:v1, u0:u1])
    # the port, sampled at the game's texel centres moved by coarse, over the game's region and SEARCH around it
    pu, pv = g['pivot']
    xs = (np.arange(u0 - 2 * m, u1 + 2 * m) + 0.5 - pu + coarse[0]) / ppu
    ys = (np.arange(v0 - 2 * m, v1 + 2 * m) + 0.5 - pv + coarse[1]) / ppu
    qu = np.floor(xs * p['ppu'] + p['pivot'][0]).astype(np.int64)
    qv = np.floor(ys * p['ppu'] + p['pivot'][1]).astype(np.int64)
    r0, s0, r1, s1 = region(p, pi)
    okx, oky = (qu >= r0) & (qu < r1), (qv >= s0) & (qv < s1)
    b = premultiplied(pi[np.ix_(np.clip(qv, 0, pi.shape[0] - 1), np.clip(qu, 0, pi.shape[1] - 1))])
    b *= (oky[:, None] & okx[None, :])[..., None]
    h, w = a.shape[:2]
    # inside the game's rect only: the texture rule may grow a sprite by less than k texels at its edges (rule 3
    # widens each sprite to its own grid), which is not a shift; that growth is measured below as 'grows'. A big
    # sprite is compared on bands 16 texels wide (whole texels: a stride would make the shifts within it tie).
    rows, cols = bands(h - 2 * m), bands(w - 2 * m)
    dx, dy = best_shift(a[m:-m, m:-m][np.ix_(rows, cols)], b, rows, cols, m)
    ideal = None
    if abs(ppu / p['ppu'] - 2) < 1e-3:
        # Halved art lines up best 1 source px either way more often than not: one of its texels is 2 x 2 source
        # pixels. The game's own texels halved the ideal way (2 x 2 box filter on the texture's grid, nothing from
        # outside the sprite's rect), point-sampled back, are what a correct port draws: the port has to line up
        # with that at 0 for a 1-px shift to be the halving's and not a misplacement.
        e0, f0 = u0 - u0 % 2, v0 - v0 % 2
        e1, f1 = u1 + u1 % 2, v1 + v1 % 2
        box = np.zeros((f1 - f0, e1 - e0, 4), np.float32)
        box[v0 - f0 : v1 - f0, u0 - e0 : u1 - e0] = premultiplied(gi[v0:v1, u0:u1])
        half = box.reshape((f1 - f0) // 2, 2, (e1 - e0) // 2, 2, 4).mean(axis=(1, 3))
        back = half.repeat(2, axis=0).repeat(2, axis=1)[v0 - f0 : v1 - f0, u0 - e0 : u1 - e0]
        ideal = best_shift(back[np.ix_(rows, cols)], b, rows, cols, m)
        ideal = [coarse[0] + ideal[0], coarse[1] + ideal[1]]
    aa, bb = a[..., 3], b[m + dy : m + dy + h, m + dx : m + dx + w, 3]
    drawn = (aa > DIFFERS) | (bb > DIFFERS)
    differs = float((np.abs(aa - bb) > DIFFERS).sum() / max(1, drawn.sum()))
    grows = [0, 0, 0, 0]  # source px the port draws (alpha >= 128) beyond the game's outline: left, bottom, right, top
    ga, pa = aa >= 128, bb >= 128
    if ga.any() and pa.any():
        gc_, gr_ = np.flatnonzero(ga.any(axis=0)), np.flatnonzero(ga.any(axis=1))
        pc_, pr_ = np.flatnonzero(pa.any(axis=0)), np.flatnonzero(pa.any(axis=1))
        grows = [int(gc_[0] - pc_[0]), int(gr_[0] - pr_[0]), int(pc_[-1] - gc_[-1]), int(pr_[-1] - gr_[-1])]
    out = {'shift': [coarse[0] + dx, coarse[1] + dy], 'differs': round(differs, 4), 'grows': grows,
           'centre': [round((pc[i] - gc[i]) * ppu, 2) for i in (0, 1)]}
    if ideal is not None:
        out['ideal_shift'] = ideal
    return out


def best_shift(sa, b, rows, cols, m):
    """The (dx, dy) within m of 0 that lines b (the port, sampled with a 2m margin) up best with sa."""
    import numpy as np

    best = None
    for dy in range(-m, m + 1):
        for dx in range(-m, m + 1):
            bb = b[np.ix_(rows + 2 * m + dy, cols + 2 * m + dx)]
            cost = float(((sa - bb) ** 2).sum())
            if best is None or cost < best[0] or (cost == best[0] and abs(dx) + abs(dy) < abs(best[1]) + abs(best[2])):
                best = (cost, dx, dy)
    return best[1], best[2]


def cause(g, p, exp, shift, ideal=None):
    """Why a sprite is misplaced: the export's .meta against the game's data, then the port's scale."""
    if p['tex'] in REDRAWN or p['tex'].startswith('EcranControls_PS4_'):
        return REDRAWN_CAUSE
    if exp is not None:  # the export's PNG is the game's texture: the same texel must be the pivot
        if abs(exp['ppu'] - g['ppu']) > 1e-3:
            return 'export: pixelsPerUnit'
        if max(abs(a - b) for a, b in zip(exp['pivot'], g['pivot'], strict=True)) > 0.5:
            if exp['rect']['x'] == 0 and exp['rect']['y'] == 0 and exp['name'] == exp['tex']:
                return 'export: single sprite pivot or rect lost (m_Offset, maxTextureSize)'
            return 'export: sheet sprite rect or pivot'
    k = g['ppu'] / p['ppu']
    if not any(abs(k - f) < 1e-3 for f in (1, 2, 4)):  # the texture rule scales by 1, 2 or 4 only
        return 'importer shrank it (maxTextureSize below the image)'
    if abs(k - 2) < 1e-3 and max(map(abs, shift)) <= 1 and ideal == [0, 0]:
        return HALVED
    return 'texture rule' if exp is not None else 'texture rule (not in the export)'


def run(target, port_source, game_source, export):
    game, game_images = game_source
    port, port_images = port_source
    pairs, alone = pair(game, port)
    exp_index = {}
    for r in export:
        exp_index.setdefault((r['tex'], r['name']), r)
    pairs.sort(key=lambda gp: (gp[0][0]['handle'], gp[1]['handle']))
    from pipeline import progress

    rows, causes = [], Counter()
    with progress.step(f'Comparing sprites with {target}', total=len(pairs), eta=True) as step:
        for cands, p in pairs:
            tried = []
            for g in cands:
                res = compare(g, game_images(g['handle']), p, port_images(p['handle']))
                tried.append((max(map(abs, res['shift'])) if 'shift' in res else 1e9, res.get('differs', 1), g, res))
                if tried[-1][0] == 0 and tried[-1][1] < 0.05:
                    break
            _, _, g, res = min(tried, key=lambda t: t[:2])
            row = {'tex': p['tex'], 'name': p['name'], 'file': p['file'], 'game_tex': g['tex'], 'game_file': g['file'],
                   'ppu': [g['ppu'], p['ppu']], **res}
            if res.get('shift') and max(map(abs, res['shift'])):
                row['cause'] = cause(g, p, exp_index.get((p['tex'], p['name'])), res['shift'], res.get('ideal_shift'))
                causes[row['cause']] += 1
            rows.append(row)
            step.advance()
    off = [r for r in rows if r.get('cause')]
    off.sort(key=lambda r: -max(map(abs, r['shift'])))
    OUT.mkdir(parents=True, exist_ok=True)
    report = OUT / f'{target}.json'
    report.write_text(json.dumps({'rows': rows, 'alone': [(r['tex'], r['name']) for r in alone]}), encoding='utf-8')
    empty = sum(1 for r in rows if 'empty' in r)
    explained = sum(1 for r in off if r['cause'] in EXPLAINED)
    print(f'{len(rows)} sprites compared ({len(alone)} of {target} not found in the game, {empty} empty); '
          f"{len(off)} drawn more than half a source pixel from the game's place, {len(off) - explained} of them "
          'not explained')
    halved = [r['shift'] for r in off if r['cause'] == HALVED]
    if halved:
        signs = {f'{axis}{sign}': sum(1 for sh in halved if sh[i] == v)
                 for i, axis in enumerate('xy') for sign, v in (('-1', -1), ('+1', 1))}
        print(f'  the {len(halved)} 1-px shifts on 1/2 art by axis and sign (a bias would show here): {signs}')
    hist = Counter(min(max(map(abs, r['shift'])), 33) for r in off)
    print('  by distance in source px (33: more):', dict(sorted(hist.items())))
    for name, n in causes.most_common():
        print(f'  {n:6d}  {name}')
        for r in [r for r in off if r['cause'] == name][:15]:
            print(f"          shift {r['shift']}  differs {r['differs']:.2f}  {r['tex']}/{r['name']} ({r['file']})")
    differ = sorted((r for r in rows if r.get('differs', 0) > 0.05 and not r.get('cause')), key=lambda r: -r['differs'])
    print(f'  {len(differ)} in place but with more than 5% of their texels different (scale, edges):')
    for r in differ[:15]:
        print(f"          differs {r['differs']:.2f}  {r['tex']}/{r['name']} ({r['file']}) ppu {r['ppu']}")
    print(f'wrote {report}')
    return rows


def main():
    parser = argparse.ArgumentParser(description=__doc__.split('\n\n')[0])
    target = parser.add_mutually_exclusive_group()
    target.add_argument('--build', type=Path, help='a build folder (with Media/) or a VPK; default builds/mrb-vita')
    target.add_argument('--project', action='store_true', help="this checkout's texture overlay, without a build")
    target.add_argument('--export', action='store_true', help='the export as AssetRipper wrote it')
    args = parser.parse_args()
    below_normal()

    game = player_source(game_data())
    export_records, export_images = editor_source(list(export_textures()))
    if args.export:
        run('export', (export_records, export_images), game, export_records)
    elif args.project:
        run('project', editor_source(project_textures()), game, export_records)
    else:
        build = args.build or BUILD
        media = unpack_vpk(build) if build.suffix.lower() == '.vpk' else build / 'Media'
        run(f'build-{build.stem}', player_source(media), game, export_records)


if __name__ == '__main__':
    main()
