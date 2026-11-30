"""The game's Sprite objects moved onto the project stage's textures.

The budget rules (docs/memory.md) give many textures another size: pixel art at one texel per art pixel, painted art
halved and repacked, padded to powers of two. The .meta then holds each sprite's new rect, pivot, border and pixels
per unit. A 5.3 Sprite keeps its mesh in world units around its pivot (m_RD.vertices) and maps it onto the texture
through m_RD.uvTransform (pixels per unit and the pivot's texel); so the game's own mesh, built from the full-size
image, stays, and only the rects, the offset, the border, the pixels per unit and the UV transform follow the .meta.
check_sprites.py compares the result with the editor's build.

    sprite = moved(game_sprite, entry, ppu, extrude)   # entry: the .meta's {name, rect, pivot, border}
"""

from __future__ import annotations

import re
from pathlib import Path

from builder import textures

ALIGNMENTS = [(0.5, 0.5), (0, 1), (0.5, 1), (1, 1), (0, 0.5), (1, 0.5), (0, 0), (0.5, 0), (1, 0)]


def _pivot(alignment, pivot):
    alignment = int(alignment)
    if alignment < len(ALIGNMENTS):
        return ALIGNMENTS[alignment]
    return float(pivot['x']), float(pivot['y'])


def meta_sprites(meta_path: Path, size):
    """[{name, rect (x, y, w, h), pivot (x, y), border (l, b, r, t)}] of a texture's .meta, the sheet's in order, and
    its pixels per unit and extrude; None if it isn't a sprite texture."""
    s = textures.importer(meta_path)
    if int(s.get('textureType', 0)) != textures.SPRITE:
        return None
    ppu = float(s.get('spritePixelsToUnits', 100))
    extrude = int(s.get('spriteExtrude', 1))
    mode = int(s.get('spriteMode', 1))
    if mode == 1:
        b = s.get('spriteBorder') or {}
        return (
            [
                {
                    'name': meta_path.name[: -len('.png.meta')],
                    'rect': (0.0, 0.0, float(size[0]), float(size[1])),
                    'pivot': _pivot(s.get('alignment', 0), s.get('spritePivot') or {'x': 0.5, 'y': 0.5}),
                    'border': tuple(float(b.get(k, 0)) for k in 'xyzw'),
                }
            ],
            ppu,
            extrude,
        )
    out = []
    for e in (s.get('spriteSheet') or {}).get('sprites') or []:
        r, b = e['rect'], e.get('border') or {}
        out.append(
            {
                'name': str(e['name']),
                'rect': (float(r['x']), float(r['y']), float(r['width']), float(r['height'])),
                'pivot': _pivot(e.get('alignment', 0), e.get('pivot') or {'x': 0.5, 'y': 0.5}),
                'border': tuple(float(b.get(k, 0)) for k in 'xyzw'),
            }
        )
    return out, ppu, extrude


def f32(v):
    import struct

    return struct.unpack('<f', struct.pack('<f', v))[0]


def trimmed(alpha, rect):
    """The sprite's rect less its fully transparent border rows and columns (the textureRect the importer gives a
    tight sprite), from the texture's alpha (bottom row first)."""
    import math

    import numpy as np

    x, y, w, h = rect
    ix0, iy0 = max(0, math.floor(x)), max(0, math.floor(y))
    ix1, iy1 = min(alpha.shape[1], math.ceil(x + w)), min(alpha.shape[0], math.ceil(y + h))
    block = alpha[iy0:iy1, ix0:ix1] > 0
    if block.size == 0 or not block.any():
        return rect
    cols, rows = np.flatnonzero(block.any(0)), np.flatnonzero(block.any(1))
    tx0, tx1 = max(x, ix0 + cols[0]), min(x + w, ix0 + cols[-1] + 1)
    ty0, ty1 = max(y, iy0 + rows[0]), min(y + h, iy0 + rows[-1] + 1)
    return tx0, ty0, tx1 - tx0, ty1 - ty0


def moved(sprite: dict, entry: dict, ppu: float, extrude: int, alpha) -> dict:
    """The game's Sprite (UnityPy dict) with the .meta entry's geometry, on a texture whose alpha (bottom row first)
    is given."""
    x, y, w, h = entry['rect']
    px, py = entry['pivot']
    rd = dict(sprite['m_RD'])
    # The editor's build gives the textureRect the whole rect (no trim); the UV transform is the pixels per unit and
    # the pivot's texel. The game's mesh (world units around the same pivot: the project stage keeps the game's
    # pivots, game_sprites.py) maps through it onto the moved, scaled texels.
    rd['textureRect'] = {'x': f32(x), 'y': f32(y), 'width': f32(w), 'height': f32(h)}
    rd['textureRectOffset'] = {'x': 0.0, 'y': 0.0}
    rd['uvTransform'] = {'x': f32(ppu), 'y': f32(x + px * w), 'z': f32(ppu), 'w': f32(y + py * h)}
    left, bottom, right, top = entry['border']
    return {
        **sprite,
        'm_Rect': {'x': f32(x), 'y': f32(y), 'width': f32(w), 'height': f32(h)},
        'm_Offset': {'x': f32((px - 0.5) * w), 'y': f32((py - 0.5) * h)},
        'm_Border': {'x': f32(left), 'y': f32(bottom), 'z': f32(right), 'w': f32(top)},
        'm_PixelsToUnits': f32(ppu),
        'm_Extrude': extrude,
        'm_RD': rd,
    }


SUFFIX = re.compile(r'_\d+$')


def match(game_sprites, entries, rip_entries=None):
    """{index in game_sprites: entry}: each of the game's sprites of a texture to its .meta sprite. By name when the
    name is the texture's only sprite of that name; repeated names in the order the rip's .meta lists them (the
    project's transform keeps the order), by the game's rect against the rip's."""
    by_name = {}
    for i, e in enumerate(entries):
        by_name.setdefault(e['name'], []).append(i)
    out = {}
    if len(game_sprites) == 1 and len(entries) == 1:
        return {0: entries[0]}
    for gi, s in enumerate(game_sprites):
        idx = by_name.get(s['m_Name'], [])
        if len(idx) == 1:
            out[gi] = entries[idx[0]]
        elif len(idx) > 1 and rip_entries is not None and len(rip_entries) == len(entries):
            r = s['m_Rect']
            for i in idx:
                rx, ry, rw, rh = rip_entries[i]['rect']
                if abs(rx - r['x']) < 0.01 and abs(ry - r['y']) < 0.01 and abs(rw - r['width']) < 0.01:
                    out[gi] = entries[i]
                    break
    return out
