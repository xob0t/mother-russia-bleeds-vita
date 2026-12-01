"""The source-image side of the texture rule: scale a sprite texture down by its art scale (or halve it) and pad
it, and rewrite its .meta so every sprite keeps its file ID, its pivot's place in the world and its size in the world.

transform_texture(image, meta_text, plan, name) -> (image, meta_text)
apply_settings(meta_text, plan) -> meta_text          the PSP2 override (and nPOTScale) in the .meta

`plan` is rules.TextureSettings (.prescale, .canvas, .reason). The image is a PIL image as the export wrote it (rows
from the top); Unity's sprite rects count from the bottom-left, so the work is done bottom-up.

- Pixel art (plan.prescale = k > 1, 'pixel art' in plan.reason): each sprite is cut out on its own, because the
  frames of one sheet don't all sit on the same 4x4 grid. Its rect is widened to its own grid (less than k texels
  on each side, transparent where it was outside the rect), each k x k block becomes one texel (alpha-weighted
  mean; the blocks are uniform, so it is exact up to the PC data's DXT noise), and it goes back at its place / k.
  If two sprites would then overlap, or packing them in rows gives a smaller power of two, the sheet is repacked
  (best_pack). The new rect is the widened one / k, and the pivot moves so it stays on the same source texel.
- Painted art (prescale 2 or 4) in a sprite sheet: each sprite cut out on the texture's own k x k grid and box-
  filtered, at its place / k, or repacked in DXT blocks with a gutter when that is smaller (block_pack).
  A texture with no sprite rect: the whole image box-filtered by the prescale, rects / prescale.
- Both: spritePixelsToUnits / prescale, so rect / ppu (the sprite's size in the world) doesn't change; borders and
  outlines / prescale. Then, if plan.canvas is set (DXT), transparent padding on the right and at the top up to the
  next power of two of the result (plan.canvas is the rule's estimate; the result can be a little smaller).
- A single sprite (spriteMode 1) becomes spriteMode 2 with one sprite, named as the texture, at file ID 21300000:
  the ID Unity gives a single sprite, so references keep resolving.
"""

from __future__ import annotations

import math
import re

import numpy as np

NUM = r'-?[0-9.eE+-]+'
RECT_BLOCK = re.compile(
    r'(      rect:\n        serializedVersion: 2\n        x: )(' + NUM + r')(\n        y: )(' + NUM + r')'
    r'(\n        width: )(' + NUM + r')(\n        height: )(' + NUM + r')(\n      alignment: )(\d+)'
    r'(\n      pivot: \{x: )(' + NUM + r')(, y: )(' + NUM + r')(\})'
)
EDGE = 1e-3  # texels: a rect edge closer than this to a texel boundary is on it
BLOCK = 4  # DXT's block: a repacked halved sheet's sprites each start on one, and no block holds two (block_pack)
GUTTER = 1  # transparent texels at least between two repacked halved sprites: bilinear filtering's reach
MAX_TEXTURE = 4096  # rules.VITA_MAX_TEXTURE: block_pack makes nothing larger
ALIGNMENT_PIVOTS = {
    0: (0.5, 0.5), 1: (0, 1), 2: (0.5, 1), 3: (1, 1), 4: (0, 0.5), 5: (1, 0.5), 6: (0, 0), 7: (0.5, 0), 8: (1, 0),
}


def _fmt(v: float) -> str:
    return str(int(v)) if float(v).is_integer() else repr(round(v, 6))


def _scale_point_line(line: str, k: int) -> str:
    def repl(m):
        return f'{{x: {_fmt(float(m[1]) / k)}, y: {_fmt(float(m[2]) / k)}}}'

    return re.sub(rf'\{{x: ({NUM}), y: ({NUM})\}}', repl, line)


def _scale_border(line: str, k: int) -> str:
    def repl(m):
        return '{' + ', '.join(f'{a}: {_fmt(float(b) / k)}' for a, b in re.findall(rf'(\w): ({NUM})', m[0])) + '}'

    return re.sub(r'\{x: [^}]*\}', repl, line)


def _downscale(img, k, inside=None):
    """(h, w, 4) uint8 with h, w multiples of k -> (h/k, w/k, 4): alpha-weighted colour, alpha averaged over the
    texels inside the sprite (inside: bool mask, or None for all)."""
    h, w = img.shape[:2]
    b = img.reshape(h // k, k, w // k, k, 4).astype(np.float32)
    if inside is None:
        m = np.ones((h // k, k, w // k, k, 1), np.float32)
    else:
        m = inside.reshape(h // k, k, w // k, k, 1).astype(np.float32)
    alpha = b[..., 3:4] * m
    wsum = alpha.sum(axis=(1, 3))
    cnt = np.maximum(m.sum(axis=(1, 3)), 1)
    rgb = np.where(wsum > 0, (b[..., :3] * alpha).sum(axis=(1, 3)) / np.maximum(wsum, 1e-6),
                   (b[..., :3] * m).sum(axis=(1, 3)) / cnt)
    out = np.concatenate([rgb, alpha.sum(axis=(1, 3)) / cnt], axis=-1)
    return np.clip(np.rint(out), 0, 255).astype(np.uint8)


def _grid_offset(sub, k):
    """The (ox, oy), from the bottom-left of sub (rows bottom-up), where k x k blocks are most often uniform."""
    best = (-1.0, 0, 0)
    for oy in range(k):
        for ox in range(k):
            b = sub[oy:, ox:]
            h, w = (b.shape[0] // k) * k, (b.shape[1] // k) * k
            if h == 0 or w == 0:
                continue
            blk = b[:h, :w].reshape(h // k, k, w // k, k, 4)
            drawn = blk[..., 3].max(axis=(1, 3)) > 8
            n = int(drawn.sum())
            if n == 0:
                continue
            spread = blk.max(axis=(1, 3)).astype(np.int16) - blk.min(axis=(1, 3))
            share = float(((spread <= 12).all(axis=-1) & drawn).sum()) / n
            if share > best[0]:
                best = (share, ox, oy)
    return best[1], best[2]


def _pot(x):
    return 1 << max(0, (int(math.ceil(x)) - 1).bit_length())


def _shelf(sizes, width, gap=1):
    order = sorted(range(len(sizes)), key=lambda i: (-sizes[i][1], -sizes[i][0]))
    pos = [None] * len(sizes)
    x = y = row = used = 0
    for i in order:
        w, h = sizes[i]
        if x + w > width:
            y, x, row = y + row, 0, 0
        pos[i] = (x, y)
        x, row = x + w + gap, max(row, h + gap)
        used = max(used, x - gap)
    return pos, (used, y + row)


def best_pack(sizes):
    """Shelf packing of (w, h) boxes, one texel apart, at the width whose power-of-two extent is smallest (the
    Vita player allocates textures at power-of-two sizes). Returns (positions, (width, height))."""
    best = None
    for p in range(4, 13):
        width = 1 << p
        if width < max(w for w, _ in sizes):
            continue
        pos, (w, h) = _shelf(sizes, width)
        key = (_pot(w) * _pot(h), max(_pot(w), _pot(h)))  # smallest, then squarest
        if best is None or key < best[0]:
            best = (key, pos, (w, h))
    if best is None:
        pos, ext = _shelf(sizes, max(w for w, _ in sizes))
        return pos, ext
    return best[1], best[2]


def _up(v):
    return -(-v // BLOCK) * BLOCK


def _block_shelf(sizes, order, width):
    """Shelf packing in texels: each box starts on a block, the next one at least GUTTER past it, on the next
    block; a box fits a row when it ends within `width`."""
    pos = [None] * len(sizes)
    x = y = row = 0
    for i in order:
        w, h = sizes[i]
        if x and x + w > width:
            y, x, row = _up(y + row + GUTTER), 0, 0
        pos[i] = (x, y)
        x, row = _up(x + w + GUTTER), max(row, h)
    return pos


def _orders(sizes):
    """The box orders block_pack tries: by height, by width, by area (largest first), without repeats."""
    keys = ((lambda s: (-s[1], -s[0])), (lambda s: (-s[0], -s[1])), (lambda s: (-s[0] * s[1], -s[1])))
    return sorted({tuple(sorted(range(len(sizes)), key=lambda i, k=k: k(sizes[i]))) for k in keys})


def block_pack(sizes, offsets=None):
    """Shelf packing for DXT sheets (the halved painted art). Each (w, h) box goes at a BLOCK-texel boundary plus
    its offset (ox, oy) in 0..BLOCK-1, and the next box's boundary is the first one at least GUTTER texels past its
    end. So no DXT block holds texels of two boxes, and between two boxes there are at least GUTTER transparent
    texels (bilinear filtering reads half a texel past a rect's edge). The offset keeps a sprite where it sat in its
    4x4 blocks in place: the halved painted art still holds the 2x2 blocks of the PC game's own DXT (4x4 there),
    and a sprite moved by an odd number of texels is cut across them by the new blocks. That gave 12% more DXT error
    than in place (Unity's compressor and etcpak alike); kept on its own block phase, each block holds the same
    texels as in place.
    Tried in rows and in columns, in three orders (by height, width, area), at each power-of-two width: the one whose
    power-of-two extent is smallest, then squarest. Returns (positions, (width, height)), the extent the boxes' own
    (no gutter past the last ones: the texture's edge clamps), or None when no packing fits in VITA_MAX_TEXTURE on
    both sides: the caller keeps the sheet in place."""
    offsets = offsets or [(0, 0)] * len(sizes)
    cells = [(ox + w, oy + h) for (w, h), (ox, oy) in zip(sizes, offsets, strict=True)]
    best = None
    for transposed in (False, True):
        ss = [(h, w) for w, h in cells] if transposed else cells
        for order in _orders(ss):
            for p in range(2, 13):  # 4 .. 4096 texels
                width = 1 << p
                if width < max(w for w, _ in ss):
                    continue
                pos = _block_shelf(ss, order, width)
                if transposed:
                    pos = [(y, x) for x, y in pos]
                ext = (max(x + w for (x, _), (w, _) in zip(pos, cells, strict=True)),
                       max(y + h for (_, y), (_, h) in zip(pos, cells, strict=True)))
                if max(ext) > MAX_TEXTURE:  # the importer would scale it down
                    continue
                key = (_pot(ext[0]) * _pot(ext[1]), max(_pot(ext[0]), _pot(ext[1])), ext[0] * ext[1])
                if best is None or key < best[0]:
                    best = (key, pos, ext)
    if best is None:
        return None
    pos = [(x + ox, y + oy) for (x, y), (ox, oy) in zip(best[1], offsets, strict=True)]
    return pos, best[2]


def transform_texture(image, meta: str, plan, name: str | None = None, repack: bool | None = None):
    """repack: for a halved (painted) sheet, None repacks it when that gives a smaller power-of-two texture (or two
    widened rects would overlap); False keeps it in place unless they overlap (the layout before 2026-11-28, which
    tools/budget/repacktest.py compares the repacked sheets with); True always repacks."""
    from PIL import Image

    k = plan.prescale
    a = np.flipud(np.asarray(image.convert('RGBA')))  # rows from the bottom
    h, w = a.shape[:2]
    if int(re.search(r'^  spriteMode: (\d+)$', meta, re.M)[1]) == 1:
        meta = _single_to_multiple(meta, w, h, name)
    # rules.FULL_RES (the fences and blood): 1x art at full size, cut a sprite at a time as the halved art is (k 1)
    full = k == 1 and plan.reason.startswith('full resolution')
    if k > 1 and 'pixel art' in plan.reason:
        small, meta = _per_sprite(a, meta, k)
    elif (k > 1 or full) and RECT_BLOCK.search(meta):
        if repack is None:
            # a mipmapped texture's smaller levels would blend a neighbour across the gutter: in place
            repack = None if not re.search(r'^    enableMipMap: 1$', meta, re.M) else False
        small, meta = _per_sprite(a, meta, k, painted=True, extent=(-(-w // k), -(-h // k)), repack=repack)
    elif k > 1:
        gh, gw = -(-h // k) * k, -(-w // k) * k
        grid = np.zeros((gh, gw, 4), np.uint8)
        grid[:h, :w] = a
        inside = np.zeros((gh, gw), bool)
        inside[:h, :w] = True
        small = _downscale(grid, k, inside)
        meta = _scale_rects(meta, k)
    else:
        small = a
    sh, sw = small.shape[:2]
    # plan.canvas: pad to a power of two. Halved (painted) art is always meant for DXT, which the PSP2 importer
    # gives only to power-of-two textures, so its cut sheet is padded too even when the rule saw no need (a
    # power-of-two sheet halves to a power of two, but a repacked one needn't)
    pad = plan.canvas or full or (k > 1 and 'pixel art' not in plan.reason)
    cw, ch = (_pot(sw), _pot(sh)) if pad else (sw, sh)
    out = np.zeros((max(ch, sh), max(cw, sw), 4), np.uint8)
    out[:sh, :sw] = small
    if k > 1:
        meta = _scale_common(meta, k)
    return Image.fromarray(np.ascontiguousarray(np.flipud(out)), 'RGBA'), meta


def _per_sprite(a, meta, k, painted=False, extent=None, repack=None):
    """Each sprite cut out on its own and reduced by k, in place or repacked.

    Pixel art: on its own k x k grid (_grid_offset), each block one texel, alpha over the texels inside the rect.
    Painted art (painted=True): on the texture's own grid (blocks from its origin), and texels outside the rect are
    transparent before the box filter, so the rect's edge texels hold its coverage. Halving the whole sheet instead
    left rects at half texels (a rect at an odd x), which the importer rounds outward into the neighbouring frame:
    a line of another frame's texels along the sprite's edge (a 5-4 door, pipe smoke, blood) and the sprite up to a
    source pixel off.

    Either is repacked when that gives a smaller power-of-two texture, or when two widened rects would overlap;
    otherwise it stays in place (a painted sheet at the whole sheet's size / k, `extent`). Painted sheets are DXT, so
    they are repacked in 4-texel blocks with a gutter (block_pack): no block or bilinear tap reaches a neighbour,
    and each sprite keeps its place within its blocks, so its blocks hold the same texels as in place.
    Sprites cut from the same source texels (frames that share a rect) share one place in the packing. A repacked
    sprite's texels are the same as in place, only its rect's x and y move: the rect's size, the pivot (a fraction
    of it), borders and outlines (relative to the rect) are the same either way. When no packing fits in
    MAX_TEXTURE, the sheet stays in place (or, if rects overlap there, takes the 1-texel packing). repack (painted
    only): None as above, False only on overlap, True always."""
    h, w = a.shape[:2]
    pieces = []
    for m in RECT_BLOCK.finditer(meta):
        x, y, sw, sh = (float(m[i]) for i in (2, 4, 6, 8))
        # the export's rects are floats (161.07613 + 521.9239 = 683.00003): without the tolerance a rect's edge
        # takes in the next texel row, another frame's (Level 5-4's door Portes_4 got a green line on top)
        x0, y0 = max(0, math.floor(x + EDGE)), max(0, math.floor(y + EDGE))
        x1, y1 = min(w, math.ceil(x + sw - EDGE)), min(h, math.ceil(y + sh - EDGE))
        sub = a[y0:y1, x0:x1]
        if painted:
            px, py = x0 % k, y0 % k
        else:
            ox, oy = _grid_offset(sub, k) if sub.size else (0, 0)
            px, py = (k - ox) % k, (k - oy) % k  # transparent texels added on the left and at the bottom
        bw, bh = -(-(x1 - x0 + px) // k) * k, -(-(y1 - y0 + py) // k) * k
        box = np.zeros((bh, bw, 4), np.uint8)
        inside = np.zeros((bh, bw), bool)
        box[py : py + y1 - y0, px : px + x1 - x0] = sub
        inside[py : py + y1 - y0, px : px + x1 - x0] = True
        small = _downscale(box, k, None if painted else inside)
        pieces.append({'m': m, 'x0': x0 - px, 'y0': y0 - py, 'cut': (x0, y0, x1, y1), 'small': small, 'w': bw, 'h': bh,
                       'pivot': (float(m[12]), float(m[14])), 'rect': (x, y, sw, sh)})
    boxes = []
    for p in pieces:  # in place, / k
        nx, ny = max(0, round(p['x0'] / k)), max(0, round(p['y0'] / k))
        boxes.append((nx, ny, nx + p['w'] // k, ny + p['h'] // k))
    # painted: one place per distinct cut, as frames cut from the same source texels hold the same texels. The key is
    # the cut, not the widened box: two rects that widen to the same box but start or end on another source column
    # hold other texels (one's edge column is half covered, the other's whole). The pixel art keeps one place per
    # sprite, as it had: its grid is the sprite's own, and its packing is unchanged.
    index, slot_of, sizes, distinct = {}, [], [], []
    for i, p in enumerate(pieces):
        key = p['cut'] if painted else i
        if key not in index:
            index[key] = len(sizes)
            sizes.append((p['w'] // k, p['h'] // k))
            distinct.append(boxes[i])
        slot_of.append(index[key])
    phases = [(b[0] % BLOCK, b[1] % BLOCK) for b in distinct]  # each box's place in its blocks, in place
    overlap = any(
        b[0] < c[2] and c[0] < b[2] and b[1] < c[3] and c[1] < b[3]
        for i, b in enumerate(distinct) for c in distinct[i + 1 :]
    )
    in_w, in_h = max(b[2] for b in boxes), max(b[3] for b in boxes)
    if extent:
        in_w, in_h = max(in_w, extent[0]), max(in_h, extent[1])
    packed = block_pack(sizes, phases) if painted else best_pack(sizes)
    if packed is None and overlap:  # nothing fits in blocks: the 1-texel packing, as before 2026-11-28
        packed = best_pack(sizes)
    if packed is None:  # no packing fits in MAX_TEXTURE: in place
        repacked = False
    else:
        pos, (pw, ph) = packed
        smaller = _pot(pw) * _pot(ph) < _pot(in_w) * _pot(in_h)
        repacked = overlap or (smaller if repack is None or not painted else repack)
    if repacked:
        boxes = [(pos[s][0], pos[s][1], pos[s][0] + p['w'] // k, pos[s][1] + p['h'] // k)
                 for s, p in zip(slot_of, pieces, strict=True)]
    ow, oh = max((b[2] for b in boxes), default=1), max((b[3] for b in boxes), default=1)
    if extent and not repacked:  # in place: the whole sheet's size / k, as halving it whole gave
        ow, oh = max(ow, extent[0]), max(oh, extent[1])
    out = np.zeros((oh, ow, 4), np.uint8)
    edits = []
    for p, (nx, ny, nx1, ny1) in zip(pieces, boxes, strict=True):
        out[ny:ny1, nx:nx1] = p['small']
        x, y, sw, sh = p['rect']
        pvx = (x - p['x0'] + p['pivot'][0] * sw) / p['w']  # the pivot's source texel, in the widened box
        pvy = (y - p['y0'] + p['pivot'][1] * sh) / p['h']
        m = p['m']
        edits.append((m.start(), m.end(), ''.join([
            m[1], _fmt(nx), m[3], _fmt(ny), m[5], _fmt(p['w'] // k), m[7], _fmt(p['h'] // k), m[9], '9', m[11],
            _fmt(round(pvx, 6)), m[13], _fmt(round(pvy, 6)), m[15]])))
    for start, end, text in sorted(edits, reverse=True):
        meta = meta[:start] + text + meta[end:]
    return out, meta


def _scale_rects(meta, k):
    def repl(m):
        return ''.join([m[1], _fmt(float(m[2]) / k), m[3], _fmt(float(m[4]) / k), m[5], _fmt(float(m[6]) / k), m[7],
                        _fmt(float(m[8]) / k), *m.groups()[8:]])

    return RECT_BLOCK.sub(repl, meta)


def _scale_common(meta, k):
    """spritePixelsToUnits, borders and outline points / k."""
    out = []
    for line in meta.split('\n'):
        if line.startswith('  spritePixelsToUnits:'):
            line = f'  spritePixelsToUnits: {_fmt(float(line.split(":")[1]) / k)}'
        elif line.startswith(('  spriteBorder:', '      border:')):
            line = _scale_border(line, k)
        elif re.match(r'^ {6,}(- )+\{x:', line):
            line = _scale_point_line(line, k)
        out.append(line)
    return '\n'.join(out)


def _single_to_multiple(meta: str, w: int, h: int, name: str | None, rect=None) -> str:
    """A single sprite's .meta as spriteMode 2 with one sprite at file ID 21300000 (the ID Unity gives a single
    sprite). rect: (x, y, width, height) when the sprite isn't the whole image (the game's import scaled a texture
    above maxTextureSize, so its rect is a fraction of a texel short of the texture); else the whole image."""
    name = name or 'sprite'
    x, y, w, h = rect or (0, 0, w, h)
    alignment = int(re.search(r'^  alignment: (\d+)', meta, re.M)[1])
    pivot = re.search(rf'^  spritePivot: \{{x: ({NUM}), y: ({NUM})\}}', meta, re.M)
    px, py = ALIGNMENT_PIVOTS.get(alignment, (float(pivot[1]), float(pivot[2])))
    border = re.search(r'^  spriteBorder: (\{.*\})', meta, re.M)[1]
    sheet = re.search(r'^  spriteSheet:\n((?:    .*\n)*)', meta + '\n', re.M)
    outline = ''
    m = re.search(r'^    outline:\n((?:    [ -].*\n)*)', sheet[1], re.M)
    if m:
        outline = ''.join('  ' + ln + '\n' for ln in m[1].splitlines())
    entry = (
        '  spriteSheet:\n    serializedVersion: 2\n    sprites:\n    - serializedVersion: 2\n'
        f'      name: {name}\n      rect:\n        serializedVersion: 2\n        x: {_fmt(x)}\n        y: {_fmt(y)}\n'
        f'        width: {_fmt(w)}\n        height: {_fmt(h)}\n      alignment: 9\n'
        f'      pivot: {{x: {_fmt(px)}, y: {_fmt(py)}}}\n'
        f'      border: {border}\n' + ('      outline:\n' + outline if outline else '      outline: []\n')
        + '    outline: []\n'
    )
    meta = meta[: sheet.start()] + entry + meta[sheet.end() :]
    meta = re.sub(r'^  spriteMode: 1$', '  spriteMode: 2', meta, flags=re.M)
    return re.sub(r'^  fileIDToRecycleName: \{\}$', f'  fileIDToRecycleName:\n    21300000: {name}', meta,
                  flags=re.M)


BUILD_TARGETS = re.compile(r'^  buildTargetSettings:(?: \[\])?\n((?:  - .*\n(?:    .*\n)*)*)', re.M)
VITA_TARGET = re.compile(r'^  - buildTarget: PSP2\n(?:    .*\n)*', re.M)
SPRITE_OUTLINE_6 = re.compile(r'^      outline:\n(?:      [ -].*\n)+', re.MULTILINE)
SPRITE_OUTLINE_4 = re.compile(r'^    outline:\n(?:    [ -].*\n)+', re.MULTILINE)


def strip_outlines(meta: str) -> str:
    """Clear AssetRipper's reconstructed sprite outline polygons so Unity 2018.2 regenerates tight meshes
    from the alpha channel (as Unity 5.3 did; AssetRipper's outlines collapse ~600 sprites to tiny specks
    and inflate others to 300-500 vertices)."""
    meta = SPRITE_OUTLINE_6.sub('      outline: []\n', meta)
    return SPRITE_OUTLINE_4.sub('    outline: []\n', meta)


def apply_settings(meta: str, plan) -> str:
    """The PSP2 buildTargetSettings entry (replacing any), nPOTScale when the plan sets it, and clean outlines."""
    targets = BUILD_TARGETS.search(meta)
    if not targets:
        raise ValueError('a TextureImporter .meta without buildTargetSettings')
    body = VITA_TARGET.sub('', targets[1]) + plan.meta_entry()
    meta = meta[: targets.start()] + '  buildTargetSettings:\n' + body + meta[targets.end() :]
    if plan.npot_scale is not None:
        meta = re.sub(r'^  nPOTScale: \d+$', f'  nPOTScale: {plan.npot_scale}', meta, flags=re.M)
    return strip_outlines(meta)


def texture_info(path: str, image, meta: str, direct_guids: set[str]):
    """rules.TextureInfo for one exported texture: path relative to Assets/ ('/' separators), the PIL image, its
    .meta text, and rules.direct_texture_guids() of the project. Runs the art-scale test on the whole image and on
    each sprite rect (each on its own grid); the sheet's k is the smallest. About 0.1-2 s an image."""
    import rules

    rgba = np.asarray(image.convert('RGBA'))
    guid = re.search(r'^guid: ([0-9a-f]{32})$', meta, re.M)[1]
    mode = int(re.search(r'^  spriteMode: (\d+)$', meta, re.M)[1])
    rects = [tuple(float(m[i]) for i in (2, 4, 6, 8)) for m in RECT_BLOCK.finditer(meta)] if mode == 2 else []
    k, ox, oy, _ = rules.art_scale(rgba)
    if rects:
        up = np.flipud(rgba)
        for x, y, w, h in rects:
            sub = up[max(0, int(y)) : math.ceil(y + h), max(0, int(x)) : math.ceil(x + w)]
            k = min(k, rules.art_scale(np.flipud(sub))[0] if sub.size else 1)
            if k == 1:
                break
    elif mode == 0:
        k = 1  # not a sprite: no transform
    return rules.TextureInfo(
        path=path, width=image.width, height=image.height,
        shipped_format=int(re.search(r'^  textureFormat: (-?\d+)$', meta, re.M)[1]),
        sprites=len(rects) or (1 if mode == 1 else 0), direct_use=guid in direct_guids,
        readable=bool(re.search(r'^  isReadable: 1$', meta, re.M)),
        mipmaps=bool(re.search(r'^    enableMipMap: 1$', meta, re.M)),
        opaque=bool((rgba[..., 3] == 255).all()),
        art_k=k, art_offset=rules.bottom_up_offset(k, ox, oy, image.height) if k > 1 else (0, 0),
        sprite_sizes=[(w, h) for _, _, w, h in rects] or ([(image.width, image.height)] if mode == 1 else None),
    )
