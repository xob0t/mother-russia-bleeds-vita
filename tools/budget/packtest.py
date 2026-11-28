"""Tests of sheet.py's cut and packing on small made-up sheets (no game data, a second or two).

uv run tools/budget/packtest.py

- Two rects that widen to the same 2x2 box but start on another source column keep their own texels.
- block_pack gives None when nothing fits in MAX_TEXTURE, and skips packings over it.
- A halved sheet with no packing that fits stays in place.
- rules.vita_texture_settings estimates a halved sheet whose sprites can't be packed (in place), and a single-sprite
  sheet's packed size as sheet.py makes it.
"""

from __future__ import annotations

import re
import sys
from pathlib import Path

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))

import rules
import sheet

HEADER = """fileFormatVersion: 2
guid: 0123456789abcdef0123456789abcdef
TextureImporter:
  fileIDToRecycleName: {{}}
  serializedVersion: 2
  mipmaps:
    enableMipMap: 0
  spriteMode: 2
  spritePixelsToUnits: 100
  spriteSheet:
    serializedVersion: 2
    sprites:
{sprites}    outline: []
  buildTargetSettings: []
"""
SPRITE = """    - serializedVersion: 2
      name: {name}
      rect:
        serializedVersion: 2
        x: {x}
        y: {y}
        width: {w}
        height: {h}
      alignment: 9
      pivot: {{x: 0.5, y: 0.5}}
      border: {{x: 0, y: 0, z: 0, w: 0}}
      outline: []
"""


def meta(rects):
    return HEADER.format(sprites=''.join(SPRITE.format(name=f's{i}', x=x, y=y, w=w, h=h)
                                         for i, (x, y, w, h) in enumerate(rects)))


def halve(image, text, repack=None):
    plan = rules.TextureSettings(4096, rules.DXT5, 2, (0, 0), None, None, (0, 0), 'DXT5', 0, '1/2, padded to POT')
    out, new = sheet.transform_texture(image, text, plan, 'test', repack=repack)
    rects = [tuple(int(float(m[i])) for i in (2, 4, 6, 8)) for m in sheet.RECT_BLOCK.finditer(new)]
    return np.flipud(np.asarray(out)), rects  # rows from the bottom, as the rects count


def test_same_box_other_columns():
    """Review of PR #15: rect A x=10 w=10 and rect B x=11 w=9 both widen to the box 10..20. Keyed on the box, they
    shared one place and B's cut overwrote A's: A's first column came out at alpha 128 where it is 255."""
    image = Image.new('RGBA', (32, 8), (200, 100, 50, 255))  # opaque
    for repack in (None, True, False):
        a, rects = halve(image, meta([(10, 0, 10, 8), (11, 0, 9, 8)]), repack)
        (ax, ay, aw, ah), (bx, by, bw, bh) = rects
        assert (aw, ah) == (bw, bh) == (5, 4), rects
        assert (ax, ay) != (bx, by), f'repack={repack}: A and B share a place: {rects}'
        first_a, first_b = a[ay : ay + ah, ax, 3], a[by : by + bh, bx, 3]
        assert (first_a == 255).all(), f'repack={repack}: A first column alpha {first_a}'
        assert (first_b == 128).all(), f'repack={repack}: B first column alpha {first_b}'
        assert (a[ay : ay + ah, ax + 1 : ax + aw, 3] == 255).all()
        assert (a[by : by + bh, bx + 1 : bx + bw, 3] == 255).all()


def test_shared_rect_one_place():
    """Frames with the same rect still share one place."""
    image = Image.new('RGBA', (64, 64), (0, 0, 0, 0))
    image.paste((255, 0, 0, 255), (2, 2, 20, 20))
    _, rects = halve(image, meta([(2, 44, 18, 18), (2, 44, 18, 18), (40, 0, 10, 10)]), repack=True)
    assert rects[0] == rects[1] and rects[2] != rects[0], rects


def test_block_pack_limits():
    assert sheet.block_pack([(2049, 2049)] * 4) is None  # two a side need 4100 texels
    pos, ext = sheet.block_pack([(2000, 2000)] * 4)
    assert max(ext) <= sheet.MAX_TEXTURE, ext
    pos, ext = sheet.block_pack([(4096, 10), (4096, 10)])  # in rows only: side by side would be 8196 wide
    assert ext[0] == 4096 and len({p[1] for p in pos}) == 2, (pos, ext)


def test_no_packing_stays_in_place():
    image = Image.new('RGBA', (64, 16), (10, 20, 30, 255))
    text = meta([(0, 0, 30, 16), (32, 0, 30, 16)])
    limit = sheet.MAX_TEXTURE
    try:
        sheet.MAX_TEXTURE = 16  # nothing fits: two 15 x 8 boxes need 15 + 4 + 15 texels
        a, rects = halve(image, text, repack=True)
    finally:
        sheet.MAX_TEXTURE = limit
    assert rects == [(0, 0, 15, 8), (16, 0, 15, 8)], rects
    assert a.shape[:2] == (8, 32), a.shape


def test_rules_estimate():
    huge = rules.TextureInfo('Texture2D/Huge.png', 8192, 8192, rules.DXT5, sprites=2, opaque=False,
                             sprite_sizes=[(8190, 8190), (8190, 8190)])
    plan = rules.vita_texture_settings(huge)  # used to raise: no packing in 4 .. 4096
    assert plan.vita_size == (4096, 4096), plan.vita_size
    single = rules.TextureInfo('Texture2D/Single.png', 2048, 1024, rules.DXT5, sprites=1, opaque=False,
                               sprite_sizes=[(300, 200)])
    plan = rules.vita_texture_settings(single)
    image = Image.new('RGBA', (2048, 1024), (0, 0, 0, 0))
    image.paste((255, 255, 255, 255), (100, 100, 400, 300))
    a, _ = halve(image, meta([(100, 724, 300, 200)]))
    made = (rules.pot(a.shape[1]), rules.pot(a.shape[0]))
    assert plan.vita_size == made == (256, 128), (plan.vita_size, made)


def main():
    tests = [(name, f) for name, f in globals().items() if name.startswith('test_')]
    for name, f in tests:
        f()
        print(f'ok  {name}')
    print(f'{len(tests)} tests passed')


if __name__ == '__main__':
    assert re.search(r'^  spriteMode: 2$', meta([(0, 0, 1, 1)]), re.MULTILINE)
    main()
