"""Per-sheet DXT gate for the pixel art the 'art' rule keeps uncompressed (4x art at one texel per art pixel: ARGB32,
or RGB24 when opaque), after hld-vita's texture bundle: encode each sheet, decode it, keep it exact when the error is
over a limit. Reports how many sheets pass each gate and the memory and load bytes saved per scene.

uv run tools/budget/dxtgate.py [--encoder DLL] [--limit N]

Reads the project the pipeline built (work/mrb-5.3.6p5-vita/Assets: the 1/4 images as the importer gets them), pads
each to power-of-two sides as the DXT rule does (transparent texels on the right and at the top), and encodes it with
stb_dxt at its high-quality setting (deps: gcc -O2 -shared stb's encode.c -> work/scratch/dxtgate/bc3-stb.dll). On
the budget test's sheets stb_dxt-hq lands close to Unity 5.3's PSP2 encoder and slightly worse (Kozli_FatalityNatasha1:
8.8% of art pixels off by >24 for Unity, 10.0% for stb, 14.5% for etcpak, which dxtquality.py used), so the gate is a
little pessimistic.

Per sheet (over drawn texels, alpha > 8; colour errors premultiplied by the reference alpha, as dxtquality.py):
- mae: hld-vita's visible mean error, sum(|d rgb| * alpha) / (sum(alpha) * 3); amae: mean alpha error over all texels;
- off24 / off48: share of drawn texels with a channel off by more than 24 / 48 levels; psnr.
Cached in work/budget/dxtgate.json by image size, date and encoder. At most 2 worker processes, below-normal priority.
"""

from __future__ import annotations

import argparse
import collections
import ctypes
import json
import re
import sys
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))  # tools/: paths.py
import paths

PROJECT = paths.WORK / 'mrb-5.3.6p5-vita' / 'Assets'
EXPORT = paths.WORK / 'rip-5.3.6p5' / 'ExportedProject' / 'Assets'
DEFAULT_ENCODER = paths.WORK / 'scratch' / 'dxtgate' / 'bc3-stb.dll'
CACHE = paths.WORK / 'budget' / 'dxtgate.json'
MB = 2**20
GATES = {  # name: (max mae, max amae, max off24)
    'hld': (6.0, 1.0, 1.0),
    'hld+off24<=2%': (6.0, 1.0, 0.02),
    'hld+off24<=0.5%': (6.0, 1.0, 0.005),
    'off24==0': (6.0, 1.0, 0.0),
}

_encoder = None


def init(encoder_path: str):
    global _encoder
    if sys.platform == 'win32':
        ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), 0x4000)
    _encoder = ctypes.CDLL(encoder_path)
    _encoder.encode.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_int, ctypes.c_int]


def pot(x: int) -> int:
    return 1 << max(0, (x - 1).bit_length())


def roundtrip(a: np.ndarray) -> np.ndarray:
    import texture2ddecoder

    h, w = a.shape[:2]
    out = ctypes.create_string_buffer(w * h)
    _encoder.encode(np.ascontiguousarray(a).tobytes(), out, w, h)
    b = np.frombuffer(texture2ddecoder.decode_bc3(out.raw, w, h), np.uint8).reshape(h, w, 4)
    return b[..., [2, 1, 0, 3]]


def measure(job):
    rel, opaque = job
    from PIL import Image

    Image.MAX_IMAGE_PIXELS = None
    with Image.open(PROJECT / rel) as im:
        a = np.asarray(im.convert('RGBA'))
    h, w = a.shape[:2]
    ph, pw = pot(max(h, 4)), pot(max(w, 4))
    ref = np.zeros((ph, pw, 4), np.uint8)
    ref[ph - h:, :w] = a  # transparent on the right and at the top: rects count from the bottom-left
    if opaque:
        ref[..., 3] = 255
    got = roundtrip(ref)
    alpha = ref[..., 3].astype(np.int64)
    d = np.abs(ref.astype(np.int32) - got.astype(np.int32))
    mae = float((d[..., :3] * alpha[..., None]).sum() / max(1, alpha.sum() * 3))
    amae = float(d[..., 3].mean())
    drawn = ref[..., 3] > 8
    dp = d.copy()
    dp[..., :3] = dp[..., :3] * ref[..., 3:4] // 255
    m = dp.max(-1)[drawn]
    mse = float((dp[drawn].astype(float) ** 2).mean()) if m.size else 0.0
    return rel, dict(
        w=w, h=h, pw=pw, ph=ph, mae=round(mae, 3), amae=round(amae, 3),
        off24=round(float((m > 24).mean()), 5) if m.size else 0.0,
        off48=round(float((m > 48).mean()), 5) if m.size else 0.0,
        psnr=round(99.0 if mse == 0 else float(10 * np.log10(255**2 / mse)), 2),
    )


PSP2_FORMAT = re.compile(r'- buildTarget: PSP2\n    maxTextureSize: \d+\n    textureFormat: (-?\d+)')


def candidates() -> dict[str, bool]:
    """Project-relative PNG -> opaque, for every sheet the rule leaves uncompressed (PSP2 AutomaticTruecolor) that
    is pixel art (it was scaled: the project image is smaller than the export's)."""
    from PIL import Image

    out = {}
    for meta in PROJECT.rglob('*.png.meta'):
        m = PSP2_FORMAT.search(meta.read_text(encoding='utf-8'))
        if not m or int(m[1]) != -3:
            continue
        png = meta.with_suffix('')
        rel = png.relative_to(PROJECT).as_posix()
        src = EXPORT / rel
        if not src.is_file():
            continue
        with Image.open(png) as im, Image.open(src) as ex:
            if im.size[0] * 3 > ex.size[0]:  # not reduced by 4x or more: not the 4x art
                continue
            opaque = im.mode == 'RGB' or (im.mode == 'RGBA' and im.getextrema()[3][0] == 255)
        out[rel] = opaque
    return out


def level_table(results: dict, passed: dict[str, set[str]]):
    import gamedata as g
    import levels

    ix = g.load_index()
    by_name = collections.defaultdict(list)
    from PIL import Image

    for rel in results:
        with Image.open(EXPORT / rel) as ex:
            w, h = ex.size
        stem = Path(rel).stem
        by_name[(stem, w, h)].append(rel)
        base = re.sub(r'_\d+$', '', stem)
        if base != stem:
            by_name[(base, w, h)].append(rel)
    key_rel = {}
    for key, t in ix.textures.items():
        found = by_name.get((t.name, t.width, t.height))
        if found:
            key_rel[key] = found[0]
    sets = levels.scene_sets(ix)
    persistent = levels.persistent_set(ix)
    loading = sets[levels.LOADING_SCENE]

    def mem(r, fmt):  # bytes on the Vita: NPOT textures are allocated at power-of-two sides
        bpp = {'ARGB32': 4, 'RGB24': 3, 'DXT5': 1, 'DXT1': 0.5}[fmt]
        return r['pw'] * r['ph'] * bpp

    def file_bytes(r, fmt):
        return r['w'] * r['h'] * {'ARGB32': 4, 'RGB24': 3}[fmt] if fmt in ('ARGB32', 'RGB24') else mem(r, fmt)

    rows = []
    for scene, name in [(-1, 'persistent'), *enumerate(ix.scene_names)]:
        if scene == -1:
            objs = persistent
        else:
            objs = sets[scene] | persistent | (loading if scene not in (0, levels.LOADING_SCENE) else set())
        rels = {key_rel[k] for k in objs if k in key_rel}
        row = {'scene': scene, 'name': name, 'sheets': len(rels)}
        cur = {rel: ('RGB24' if results[rel]['opaque'] else 'ARGB32') for rel in rels}
        row['now_mb'] = sum(mem(results[r], cur[r]) for r in rels) / MB
        row['now_file_mb'] = sum(file_bytes(results[r], cur[r]) for r in rels) / MB
        for gate, ok in passed.items():
            new = {r: (('DXT1' if results[r]['opaque'] else 'DXT5') if r in ok else cur[r]) for r in rels}
            row[f'{gate}_n'] = sum(r in ok for r in rels)
            row[f'{gate}_save_mb'] = row['now_mb'] - sum(mem(results[r], new[r]) for r in rels) / MB
            row[f'{gate}_file_save_mb'] = row['now_file_mb'] - sum(file_bytes(results[r], new[r]) for r in rels) / MB
        rows.append(row)
    return rows


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--encoder', type=Path, default=DEFAULT_ENCODER)
    ap.add_argument('--limit', type=int, default=0)
    args = ap.parse_args()

    cands = candidates()
    print(f'{len(cands)} uncompressed pixel-art sheets ({sum(cands.values())} opaque)', flush=True)
    cache = json.loads(CACHE.read_text()) if CACHE.is_file() else {}
    enc_id = f'{args.encoder.name} {args.encoder.stat().st_size}'

    def key(rel):
        st = (PROJECT / rel).stat()
        return f'{st.st_size} {st.st_mtime_ns} {enc_id}'

    todo = [rel for rel in sorted(cands) if cache.get(rel, {}).get('key') != key(rel)]
    if args.limit:
        todo = todo[: args.limit]
    print(f'{len(todo)} to encode', flush=True)
    with ProcessPoolExecutor(2, initializer=init, initargs=(str(args.encoder),)) as pool:
        for i, (rel, r) in enumerate(pool.map(measure, [(rel, cands[rel]) for rel in todo], chunksize=8), 1):
            cache[rel] = {**r, 'opaque': cands[rel], 'key': key(rel)}
            if i % 200 == 0:
                print(f'  {i}/{len(todo)}', flush=True)
                CACHE.write_text(json.dumps(cache))
    CACHE.write_text(json.dumps(cache))

    results = {rel: cache[rel] for rel in cands if rel in cache}
    passed = {
        gate: {rel for rel, r in results.items() if r['mae'] <= mae and r['amae'] <= amae and r['off24'] <= off}
        for gate, (mae, amae, off) in GATES.items()
    }
    n = len(results)
    off24 = np.array([r['off24'] for r in results.values()])
    print(f'\n{n} sheets; art pixels off by >24: median {np.median(off24):.1%}, p90 {np.percentile(off24, 90):.1%}, '
          f'max {off24.max():.1%}; hld mae median {np.median([r["mae"] for r in results.values()]):.2f}')
    for gate, ok in passed.items():
        print(f'  {gate:18} {len(ok):5} pass ({len(ok) / n:.0%})')

    rows = level_table(results, passed)
    out = paths.WORK / 'budget' / 'dxtgate.csv'
    with out.open('w', encoding='utf-8') as f:
        f.write(','.join(rows[0]) + '\n')
        for r in rows:
            f.write(','.join(f'{v:.1f}' if isinstance(v, float) else str(v) for v in r.values()) + '\n')
    gates = list(GATES)
    print(f'\nMB saved per scene (memory / file bytes read at load), art sheets only; written {out}')
    print(f'{"#":>3} {"scene":<16} {"sheets":>6} {"now":>6} ' + ' '.join(f'{g[:16]:>16}' for g in gates))
    for r in rows:
        print(f'{r["scene"]:>3} {r["name"][:16]:<16} {r["sheets"]:>6} {r["now_mb"]:>6.1f} '
              + ' '.join(f'{r[f"{g}_save_mb"]:>7.1f}/{r[f"{g}_file_save_mb"]:<8.1f}' for g in gates))


if __name__ == '__main__':
    main()
