"""Art scale of every exported texture, whole and per sprite -> work/budget/artscale.json.

uv run tools/budget/artscan.py [--jobs N]

For each PNG with a TextureImporter .meta: path -> [k, ox, oy, share, width, height, sprites], where k, ox, oy, share
are rules.art_scale of the whole image (offset from the top-left), and sprites is a list of
[x, y, w, h, k, ox, oy] per sprite rect of the .meta (bottom-left coordinates as in the .meta; ox, oy from the
rect's bottom-left), or [] for spriteMode 1 / no sprites. --jobs worker processes (default 2) at below-normal
priority; about 20 minutes with 2. Resumes from what an earlier run saved.
"""

import argparse
import collections
import ctypes
import json
import os
import re
import sys
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))  # tools/: paths.py
import paths

EXPORT = paths.WORK / 'rip-5.3.6p5' / 'ExportedProject' / 'Assets'
# This checkout's own: in a worktree, its artscan never replaces the main checkout's, which seeds the build's
# texture facts (tools/pipeline/textures.py ARTSCALE).
OUT = paths.LOCAL_WORK / 'budget' / 'artscale.json'
VERSION = 2
RECT = re.compile(r'      rect:\n        serializedVersion: 2\n        x: ([-\d.e]+)\n        y: ([-\d.e]+)\n'
                  r'        width: ([-\d.e]+)\n        height: ([-\d.e]+)')


def sprite_rects(meta: str):
    if re.search(r'^  spriteMode: 2$', meta, re.M):
        return [tuple(float(v) for v in m) for m in RECT.findall(meta)]
    return []


def _below_normal():
    if sys.platform == 'win32':
        kernel32 = ctypes.windll.kernel32
        kernel32.SetPriorityClass(kernel32.GetCurrentProcess(), 0x4000)  # BELOW_NORMAL_PRIORITY_CLASS
    else:
        os.nice(5)


def one(path):
    import numpy as np
    from PIL import Image

    import rules

    Image.MAX_IMAGE_PIXELS = None
    im = Image.open(path).convert('RGBA')
    a = np.asarray(im)
    k, ox, oy, s = rules.art_scale(a)
    up = np.flipud(a)  # rows from the bottom, as the rects
    sprites = []
    for x, y, w, h in sprite_rects(Path(str(path) + '.meta').read_text(encoding='utf-8')):
        x0, y0 = max(0, int(x)), max(0, int(y))
        sub = up[y0 : int(y + h), x0 : int(x + w)]
        if sub.size == 0:
            sprites.append([x, y, w, h, 1, 0, 0])
            continue
        sk, sox, soy, _ = rules.art_scale(np.flipud(sub))
        # art_scale's oy counts from the sub-image's top; from its bottom:
        sprites.append([x, y, w, h, sk, sox % sk, (sub.shape[0] - soy) % sk if sk > 1 else 0])
    return path.relative_to(EXPORT).as_posix(), [k, ox, oy, round(s, 4), im.width, im.height, sprites]


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--jobs', type=int, default=2)
    jobs = max(1, ap.parse_args().jobs)
    files = [p for p in EXPORT.rglob('*.png') if (p.parent / (p.name + '.meta')).exists()]
    done = {}
    if OUT.exists():
        stored = json.loads(OUT.read_text())
        if stored.get('version') == VERSION:
            done = stored['textures']
    todo = [p for p in files if p.relative_to(EXPORT).as_posix() not in done]
    print(len(files), 'images,', len(todo), 'to scan', flush=True)
    with ProcessPoolExecutor(max_workers=jobs, initializer=_below_normal) as ex:
        for i, (key, value) in enumerate(ex.map(one, todo, chunksize=4)):
            done[key] = value
            if i % 500 == 0:
                print(i, flush=True)
                OUT.write_text(json.dumps({'version': VERSION, 'textures': done}))
    OUT.write_text(json.dumps({'version': VERSION, 'textures': done}))
    print('whole-image k:', collections.Counter(v[0] for v in done.values()))
    print('per-sprite min k:', collections.Counter(min((s[4] for s in v[6]), default=v[0]) for v in done.values()))


if __name__ == '__main__':
    main()
