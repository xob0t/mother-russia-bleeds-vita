"""Check the repacked halved (painted) sheets against the same sheets in place: the same texels, only moved.

uv run tools/budget/repacktest.py [--names A,B,...]

For every halved texture the project stage writes (tools/pipeline/textures.py, sheet.transform_texture), each
sprite is cut from the repacked image at its new rect and compared with the same sprite cut from the in-place image
at its in-place rect. The in-place image is the one master's build imported before the repack (PAINTED_VERSION 4,
from work/budget-textures) when the cache still has it, else sheet.transform_texture(repack=False) run now. They
must match exactly, texel for texel, before compression: the rect's size, its pivot, border and outline too. Only
the rect's x and y may differ.

For the repacked sheets it also checks the padding the DXT compression and bilinear filtering need: every sprite
keeps its in-place place within its 4x4 blocks (so its blocks hold the same texels), no block holds texels of two
sprite boxes, there is at least sheet.GUTTER transparent
texel between any two, and every texel outside the sprites is transparent.

The full-resolution textures (rules.FULL_RES: the fences and the blood, 1x art cut a sprite at a time at full size)
are checked against the export itself: each sprite's texels in the transformed image must be the export's texels at
its cut.

Writes work/budget/repacktest.json and prints the summary. It runs the project stage's texture rule
(textures.texture_overlay), which writes any transform the shared cache lacks into work/budget-textures (and texture
facts into its INFO_CACHE), as a project stage would; nothing else is written. Runs at below-normal priority, the
missing transforms with the project stage's 2 workers. With --builds it also unpacks each VPK's data to
work/sprite-audit/vpk/<name> (sprite_audit.py's place).
"""

from __future__ import annotations

import argparse
import json
import math
import re
import sys
import zipfile
from collections import OrderedDict
from dataclasses import replace
from pathlib import Path

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'downgrade'))  # tools/downgrade/

import common
import sheet
import texture_rules as textures

WORK = common.WORK
RIP = WORK / f'rip-{common.TARGET}'

BEFORE = 4  # textures.PAINTED_VERSION of the in-place sheets
SPRITE = re.compile(r'^    - serializedVersion: 2\n      name: (.*)\n((?:      .*\n|        .*\n)*)', re.MULTILINE)


def sprites(meta: str):
    """[(name, x, y, w, h, the rest of the sprite's block without x and y)] in the .meta's order."""
    out = []
    for m in SPRITE.finditer(meta + '\n'):
        body = m[2]
        r = sheet.RECT_BLOCK.search('      rect:' + body.split('      rect:', 1)[1])
        rest = re.sub(r'\n        x: [^\n]*\n        y: [^\n]*', '', body)
        out.append((m[1].strip(), *(float(r[i]) for i in (2, 4, 6, 8)), rest))
    return out


def bottom_up(path):
    with Image.open(path) as im:
        return np.flipud(np.asarray(im.convert('RGBA')))


def in_place_phases(meta, k):
    """Each sprite's place within its 4x4 blocks in the in-place layout: its cut box's corner / k, mod BLOCK."""
    if re.search(r'^  spriteMode: 1$', meta, re.MULTILINE):
        return [(0, 0)]
    out = []
    for m in sheet.RECT_BLOCK.finditer(meta):
        x0, y0 = (max(0, math.floor(float(m[i]) + sheet.EDGE)) for i in (2, 4))
        out.append(((x0 - x0 % k) // k % sheet.BLOCK, (y0 - y0 % k) // k % sheet.BLOCK))
    return out


def check_padding(img, rects, phases):
    """Problems with a repacked sheet's padding: phases in the blocks, shared blocks, gutters, stray texels."""
    for (x, y, *_), phase in zip(rects, phases, strict=True):
        if (int(x) % sheet.BLOCK, int(y) % sheet.BLOCK) != phase:
            return [f'box at {int(x)},{int(y)} not at its in-place phase {phase} in its blocks']
    problems, boxes = [], sorted({(int(x), int(y), int(w), int(h)) for x, y, w, h in rects})
    owner = np.full((-(-img.shape[0] // 4), -(-img.shape[1] // 4)), -1, np.int32)
    covered = np.zeros(img.shape[:2], bool)
    for i, (x, y, w, h) in enumerate(boxes):
        blocks = owner[y // 4 : -(-(y + h) // 4), x // 4 : -(-(x + w) // 4)]
        if (blocks >= 0).any():
            problems.append(f'box at {x},{y} shares a block')
        blocks[:] = i
        covered[y : y + h, x : x + w] = True
    for i, (x, y, w, h) in enumerate(boxes):  # a gutter: no other box within GUTTER texels
        for x2, y2, w2, h2 in boxes[i + 1 :]:
            g = sheet.GUTTER
            if x < x2 + w2 + g and x2 < x + w + g and y < y2 + h2 + g and y2 < y + h + g:
                problems.append(f'boxes at {x},{y} and {x2},{y2} closer than {g}')
    if img[~covered].any():
        problems.append(f'{int((img[~covered][:, 3] > 0).sum())} drawn texels outside the sprites')
    return problems


def check_full(path, image, meta, new):
    """A rules.FULL_RES texture (1x, full size, cut a sprite at a time): each sprite's texels in the transformed
    image against the export's texels at its cut, which must be the same. Returns (path, sprites, exact, problems)."""
    with Image.open(image) as im:
        src = np.flipud(np.asarray(im.convert('RGBA')))
    if re.search(r'^  spriteMode: 1$', meta, re.MULTILINE):
        meta = sheet._single_to_multiple(meta, src.shape[1], src.shape[0], Path(path).stem)  # noqa: SLF001
    a = bottom_up(new)
    new_meta = new.with_name(new.name + '.meta').read_text(encoding='utf-8')
    cuts = list(sheet.RECT_BLOCK.finditer(meta))
    rects = sprites(new_meta)
    exact, problems = 0, []
    if len(cuts) != len(rects):
        return path, len(rects), 0, ['sprite count differs']
    h, w = src.shape[:2]
    for m, (name, *rect, _) in zip(cuts, rects, strict=True):
        x0, y0 = (max(0, math.floor(float(m[i]) + sheet.EDGE)) for i in (2, 4))
        x1 = min(w, math.ceil(float(m[2]) + float(m[6]) - sheet.EDGE))
        y1 = min(h, math.ceil(float(m[4]) + float(m[8]) - sheet.EDGE))
        x, y, rw, rh = (int(v) for v in rect)
        if (rw, rh) != (x1 - x0, y1 - y0):
            problems.append(f'{name}: rect {rw}x{rh}, cut {x1 - x0}x{y1 - y0}')
        elif np.array_equal(a[y : y + rh, x : x + rw], src[y0:y1, x0:x1]):
            exact += 1
        else:
            problems.append(f'{name}: texels differ')
    return path, len(rects), exact, problems


def main():
    ap = argparse.ArgumentParser(description=__doc__.split('\n\n')[0])
    ap.add_argument('--names', help='only these textures (stems, comma-separated)')
    ap.add_argument('--game', type=Path, help='game install folder (default: Steam or GOG autodetect)')
    ap.add_argument('--builds', nargs=2, type=Path, metavar=('BEFORE', 'AFTER'),
                    help='also compare the repacked sprites as built (DXT): two build folders or VPKs')
    args = ap.parse_args()
    game = common.game_player(args.game or common.DEFAULT_GAME)
    textures.below_normal()
    plans = {}
    textures.texture_overlay(RIP / 'ExportedProject', game, plans=plans)  # makes any transform the cache lacks
    geometry = textures.game_sprites.load(common.mrb_game_data(game), RIP / 'ExportedProject',
                                          textures.GAME_SPRITES)[0]
    only = set(args.names.split(',')) if args.names else None
    rows, totals = [], {'textures': 0, 'repacked': 0, 'sprites': 0, 'exact': 0, 'reference: master cache': 0,
                        'reference: in place now': 0, 'bytes in place': 0, 'bytes now': 0}
    full = []
    for path, (image, meta, key, info, plan) in sorted(plans.items()):
        if only and Path(path).stem not in only:
            continue
        if plan.reason.startswith('full resolution'):
            full.append(check_full(path, image, meta, textures.transformed_target(path, key, plan, geometry.get(path))))
            continue
        if not textures.is_halved(plan):
            continue
        new = textures.transformed_target(path, key, plan, geometry.get(path))
        old_plan = textures.rules.vita_texture_settings(replace(info, sprite_sizes=None))  # master's estimate
        old = textures.transformed_target(path, key, old_plan, geometry.get(path), painted_version=BEFORE)
        a = bottom_up(new)
        new_meta = new.with_name(new.name + '.meta').read_text(encoding='utf-8')
        if old.exists() and old.with_name(old.name + '.meta').exists():
            b = bottom_up(old)
            old_meta = old.with_name(old.name + '.meta').read_text(encoding='utf-8')
            totals['reference: master cache'] += 1
            reference = str(old)
        else:
            Image.MAX_IMAGE_PIXELS = None
            with Image.open(image) as im:
                out, old_meta = sheet.transform_texture(im, meta, plan, Path(path).stem, repack=False)
            b = np.flipud(np.asarray(out))
            totals['reference: in place now'] += 1
            reference = None
        sn, so = sprites(new_meta), sprites(old_meta)
        row = {'path': path, 'size': [a.shape[1], a.shape[0]], 'in place': [b.shape[1], b.shape[0]],
               'sprites': len(sn), 'exact': 0, 'moved': 0, 'problems': [], 'reference': reference}
        if [s[0] for s in sn] != [s[0] for s in so]:
            row['problems'].append('sprite names or order differ')
            so = sn = []
        for (name, *rect, rest), (_, *orect, orest) in zip(sn, so, strict=True):
            if rect[2:] != orect[2:] or rest != orest:
                row['problems'].append(f'{name}: size, pivot, border or outline differ')
                continue
            x, y, w, h = (int(v) for v in rect)
            ox, oy = (int(v) for v in orect[:2])
            row['moved'] += (x, y) != (ox, oy)
            if np.array_equal(a[y : y + h, x : x + w], b[oy : oy + h, ox : ox + w]):
                row['exact'] += 1
            else:
                d = np.abs(a[y : y + h, x : x + w].astype(int) - b[oy : oy + h, ox : ox + w])
                row['problems'].append(f'{name}: {int((d.max(-1) > 0).sum())} texels differ (max {int(d.max())})')
        if row['moved']:
            totals['repacked'] += 1
            row['problems'] += check_padding(a, [s[1:5] for s in sn], in_place_phases(meta, plan.prescale))
        fmt = plan.vita_format
        row['MB'] = [textures.rules.texture_bytes(b.shape[1], b.shape[0], fmt) / 2**20,
                     textures.rules.texture_bytes(a.shape[1], a.shape[0], fmt) / 2**20]
        totals['bytes in place'] += row['MB'][0]
        totals['bytes now'] += row['MB'][1]
        totals['textures'] += 1
        totals['sprites'] += row['sprites']
        totals['exact'] += row['exact']
        rows.append(row)
    out = WORK / 'budget' / 'repacktest.json'
    out.write_text(json.dumps({'totals': totals, 'rows': rows}, indent=1), encoding='utf-8')
    bad = [r for r in rows if r['problems']]
    for path, n, exact, problems in full:
        print(f'full resolution {path}: {exact} of {n} sprites the same as the source texels; '
              f'{problems or "no problems"}')
        if problems:
            bad.append({'path': path, 'problems': problems})
    print(f"{totals['textures']} halved textures, {totals['repacked']} repacked; {totals['sprites']} sprites, "
          f"{totals['exact']} texel for texel the same as in place ({totals['sprites'] - totals['exact']} not)")
    print(f"in-place reference: {totals['reference: master cache']} from master's cache, "
          f"{totals['reference: in place now']} made now")
    print(f"at power-of-two size: {totals['bytes in place']:.1f} MB in place, {totals['bytes now']:.1f} MB now")
    big = sorted(rows, key=lambda r: r['MB'][1] - r['MB'][0])[:12]
    for r in big:
        print(f"  {r['MB'][0]:6.2f} -> {r['MB'][1]:5.2f} MB  {r['path']} {r['in place']} -> {r['size']}")
    print(f'{len(bad)} textures with problems')
    for r in bad[:20]:
        print(f"  {r['path']}: {r['problems'][:4]}")
    if args.builds:
        totals['built'] = compare_builds(*args.builds, [r for r in rows if r['moved'] and r['reference']])
        out.write_text(json.dumps({'totals': totals, 'rows': rows}, indent=1), encoding='utf-8')
    print(f'wrote {out}')
    return 1 if bad else 0


class _Images:
    """Decoded textures (RGBA, rows from the bottom), a few at a time."""

    def __init__(self, load, keep=6):
        self.load, self.keep, self.cache = load, keep, OrderedDict()

    def __call__(self, handle):
        if handle in self.cache:
            self.cache.move_to_end(handle)
            return self.cache[handle]
        image = np.ascontiguousarray(np.flipud(np.asarray(self.load(handle).convert('RGBA'))))
        self.cache[handle] = image
        while len(self.cache) > self.keep:
            self.cache.popitem(last=False)
        return image


def _unpack_vpk(vpk: Path) -> Path:
    dest = WORK / 'sprite-audit' / 'vpk' / vpk.stem
    if not (dest / '.unpacked').exists():
        with zipfile.ZipFile(vpk) as z:
            for info in z.infolist():
                if info.filename.startswith('Media/') and not info.filename.startswith(('Media/Managed/', 'Media/Modules/')):
                    z.extract(info, dest)
        (dest / '.unpacked').write_text(vpk.name, encoding='utf-8')
    return dest / 'Media'


def _player_source(data: Path):
    """(records, images) for every Sprite of a player data folder."""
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
        records.append({'name': d['m_Name'], 'tex': names[handle], 'handle': handle, 'rect': d['m_Rect'], 'trect': rd['textureRect']})
    return records, _Images(lambda h: files[h[0]].objects[h[1]].read().image)


def _region(rec, image):
    t = rec['trect']
    h, w = image.shape[:2]
    return (
        max(0, math.floor(t['x'] + 1e-3)),
        max(0, math.floor(t['y'] + 1e-3)),
        min(w, math.ceil(t['x'] + t['width'] - 1e-3)),
        min(h, math.ceil(t['y'] + t['height'] - 1e-3)),
    )


def compare_builds(before: Path, after: Path, repacked):
    """The repacked sprites as the two builds hold them (decoded DXT): each sprite's texels in the after build
    against the same sprite's in the before build, and each against the uncompressed in-place sheet (DXT's error,
    in either layout). Texels that count are those the uncompressed sprite draws (alpha > 8)."""
    stems = {Path(r['path']).stem: r for r in repacked}
    sources = []
    for target in (before, after):
        data = _unpack_vpk(target) if target.suffix.lower() == '.vpk' else target / 'Media'
        records, images = _player_source(data)
        sources.append(({(r['tex'], r['name']): r for r in records if r['tex'] in stems}, images))
    (old, old_images), (new, new_images) = sources
    stats = {'sprites': 0, 'missing': 0, 'size differs': 0, 'identical': 0, 'drawn texels': 0,
             'differ before/after': 0, 'off >24 before': 0, 'off >24 after': 0, 'abs err before': 0.0,
             'abs err after': 0.0}
    for stem, row in sorted(stems.items()):
        ref = bottom_up(row['reference'])
        ref_rects = {s[0]: s[1:5] for s in sprites(Path(row['reference'] + '.meta').read_text(encoding='utf-8'))}
        for (tex, name), o in sorted(old.items()):
            if tex != stem:
                continue
            n = new.get((tex, name))
            if n is None or name not in ref_rects:
                stats['missing'] += 1
                continue
            stats['sprites'] += 1
            cut, inner = [], []
            for rec, images in ((o, old_images), (n, new_images)):
                # the texels the sprite draws: its texture rect (a Sprite's is the bounds of its tight mesh, inside
                # its rect and often smaller), placed relative to the rect
                image = images(rec['handle'])
                u0, v0, u1, v1 = _region(rec, image)
                cut.append(image[v0:v1, u0:u1].astype(np.int16))
                inner.append((u0 - round(rec['rect']['x']), v0 - round(rec['rect']['y'])))
            rx, ry = (int(v) for v in ref_rects[name][:2])
            h, w = cut[0].shape[:2]
            r = ref[ry + inner[0][1] : ry + inner[0][1] + h, rx + inner[0][0] : rx + inner[0][0] + w].astype(np.int16)
            if cut[0].shape != cut[1].shape or cut[0].shape != r.shape or inner[0] != inner[1]:
                stats['size differs'] += 1
                continue
            drawn = r[..., 3] > 8
            stats['identical'] += bool(np.array_equal(cut[0], cut[1]))
            stats['drawn texels'] += int(drawn.sum())
            stats['differ before/after'] += int((np.abs(cut[0] - cut[1]).max(-1) > 0)[drawn].sum())
            for label, c in (('before', cut[0]), ('after', cut[1])):
                d = np.abs(c - r).max(-1)[drawn]
                stats[f'off >24 {label}'] += int((d > 24).sum())
                stats[f'abs err {label}'] += float(np.abs(c - r)[drawn].sum())
    texels = max(1, stats['drawn texels'])
    for label in ('before', 'after'):
        stats[f'abs err {label}'] = round(stats[f'abs err {label}'] / texels / 4, 3)
    print(f"as built (DXT): {stats['sprites']} repacked sprites compared ({stats['missing']} not found, "
          f"{stats['size differs']} of another size); {stats['identical']} identical to the in-place build's; "
          f"{stats['differ before/after']} of {stats['drawn texels']} drawn texels differ between the builds")
    print(f"  against the uncompressed sprite: mean abs error per channel {stats['abs err before']} in place, "
          f"{stats['abs err after']} repacked; texels off by >24 in a channel {stats['off >24 before']} in place, "
          f"{stats['off >24 after']} repacked")
    return stats


if __name__ == '__main__':
    sys.exit(main())
