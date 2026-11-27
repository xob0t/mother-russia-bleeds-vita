"""DXT's error on the game's pixel art at the Vita's sizes: for a sample of the 4x pixel-art sheets, the exact 1/4
image (one texel per art pixel, the 'art' rule) against DXT5 of it ('art-dxt') and DXT5 of the 1/2 image
('half-dxt'), both compared at the 1/4 grid. Prints PSNR and the share of art pixels off by more than 8 or 24 levels
(in any channel, over drawn pixels).

uv run tools/budget/dxtquality.py [count]
"""

import json
import random
import sys
from pathlib import Path

import etcpak
import numpy as np
import texture2ddecoder
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))  # tools/: paths.py
import paths

EXPORT = paths.WORK / 'rip-5.3.6p5' / 'ExportedProject' / 'Assets'


def dxt5_roundtrip(a):
    h, w = a.shape[:2]
    ph, pw = -(-h // 4) * 4, -(-w // 4) * 4
    pad = np.zeros((ph, pw, 4), np.uint8)
    pad[:h, :w] = a
    data = etcpak.compress_bc3(pad.tobytes(), pw, ph)
    out = texture2ddecoder.decode_bc3(data, pw, ph)  # BGRA
    b = np.frombuffer(out, np.uint8).reshape(ph, pw, 4)[:h, :w]
    return b[..., [2, 1, 0, 3]]


def errors(ref, test):
    drawn = ref[..., 3] > 8
    d = np.abs(ref.astype(int) - test.astype(int))
    # premultiplied comparison: colour errors under low alpha matter less
    d[..., :3] = (d[..., :3] * ref[..., 3:4] / 255).astype(int)
    m = d.max(-1)[drawn]
    mse = (d[drawn].astype(float) ** 2).mean() if m.size else 0
    psnr = 99 if mse == 0 else 10 * np.log10(255**2 / mse)
    return psnr, float((m > 8).mean()) if m.size else 0, float((m > 24).mean()) if m.size else 0


def main():
    count = int(sys.argv[1]) if len(sys.argv) > 1 else 80
    scanned = json.loads(paths.local_or_shared('budget', 'artscale.json').read_text())
    art = sorted(p for p, v in scanned.items() if v[0] == 4 and p.startswith('Texture2D/'))
    random.seed(1)
    pick = random.sample(art, min(count, len(art)))
    rows = []
    for rel in pick:
        k, ox, oy, _s, w, h = scanned[rel]
        a = np.asarray(Image.open(EXPORT / rel).convert('RGBA'))[oy:, ox:]
        hh, ww = (a.shape[0] // 4) * 4, (a.shape[1] // 4) * 4
        a = a[:hh, :ww]
        if hh < 8 or ww < 8:
            continue
        exact = a.reshape(hh // 4, 4, ww // 4, 4, 4).mean(axis=(1, 3)).round().astype(np.uint8)
        art_dxt = dxt5_roundtrip(exact)
        half = a.reshape(hh // 2, 2, ww // 2, 2, 4).mean(axis=(1, 3)).round().astype(np.uint8)
        half_dxt = dxt5_roundtrip(half).reshape(hh // 4, 2, ww // 4, 2, 4)
        # each art pixel is a 2x2 at 1/2: count its worst texel
        hd = np.abs(half_dxt.astype(int) - exact[:, None, :, None].astype(int)).max(axis=(1, 3))
        half_worst = np.clip(exact.astype(int) + hd * np.sign(1), 0, 255).astype(np.uint8)
        rows.append((rel, errors(exact, art_dxt), errors(exact, half_worst)))
    for name, idx in (('art-dxt (DXT5 at 1/4)', 1), ('half-dxt (DXT5 at 1/2, worst texel per art pixel)', 2)):
        ps = np.array([r[idx][0] for r in rows])
        o8 = np.array([r[idx][1] for r in rows])
        o24 = np.array([r[idx][2] for r in rows])
        print(f'{name}: {len(rows)} sheets; PSNR median {np.median(ps):.1f} dB (min {ps.min():.1f}); '
              f'art pixels off by >8: median {np.median(o8):.1%}, >24: median {np.median(o24):.1%} '
              f'(worst sheet {o24.max():.1%})')
    worst = sorted(rows, key=lambda r: -r[1][2])[:5]
    print('worst under art-dxt:', [(Path(r[0]).stem, f'{r[1][2]:.1%}') for r in worst])


if __name__ == '__main__':
    main()
