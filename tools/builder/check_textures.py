"""Compare the builder's texture import (textures.import_texture) with the editor's PS Vita build, texture by texture.

    uv run tools/builder/check_textures.py <editor build's Media folder> [--limit N] [--name <stem>...]

Reports per format: identical pixels, the same fields with other bytes (DXT: another encoder), and fields that
differ, with the first few of each.
"""

import argparse
import collections
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import numpy as np
from pipeline.common import PROJECT

from builder import objects, textures
from builder.check_serialized import data_files
from builder.serialized import SerializedFile

FIELDS = [
    'm_Width',
    'm_Height',
    'm_TextureFormat',
    'm_MipCount',
    'm_CompleteImageSize',
    'm_IsReadable',
    'm_TextureSettings',
    'm_LightmapFormat',
]


def reference_textures(media: Path):
    out = collections.defaultdict(list)
    blobs = {}
    for path in data_files(media):
        data = path.read_bytes()
        if data[8:12] != b'\0\0\0\x0f':
            continue
        sf = SerializedFile.read(path, data)
        for o in sf.by_class(28):
            t = objects.read(28, o.data)
            if t['image data']:
                pixels = bytes(t['image data'])
            elif not t['m_StreamData']['path']:
                pixels = b''
            else:
                sd = t['m_StreamData']
                res = path.parent / sd['path']
                if res not in blobs:
                    blobs[res] = res.read_bytes()
                pixels = blobs[res][sd['offset'] : sd['offset'] + sd['size']]
            out[t['m_Name']].append((t, pixels))
    return out


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('media', type=Path)
    parser.add_argument('--limit', type=int, default=0)
    parser.add_argument('--name', nargs='*')
    args = parser.parse_args()
    ref = reference_textures(args.media)
    stats = collections.Counter()
    examples = collections.defaultdict(list)
    metas = sorted((PROJECT / 'Assets').rglob('*.png.meta'))
    if args.name:
        metas = [m for m in metas if m.name[: -len('.png.meta')] in args.name]
    if args.limit:
        metas = metas[: args.limit]
    for meta in metas:
        png = meta.with_suffix('')
        stem = png.name[: -len('.png')]
        cands = ref.get(stem, [])
        fields, data = textures.import_texture(png, meta)
        cands = [c for c in cands if c[0]['m_Width'] == fields['m_Width'] and c[0]['m_Height'] == fields['m_Height']]
        if len(cands) != 1:
            stats['no single reference'] += 1
            continue
        t, pixels = cands[0]
        fmt = t['m_TextureFormat']
        diff = [k for k in FIELDS if t[k] != fields[k]]
        if diff:
            stats[f'fields differ (format {fmt})'] += 1
            examples['fields'].append((stem, {k: (fields[k], t[k]) for k in diff}))
        elif pixels == data:
            stats[f'identical (format {fmt})'] += 1
        else:
            a = np.frombuffer(data, np.uint8).astype(int)
            b = np.frombuffer(pixels, np.uint8).astype(int)
            stats[f'pixels differ (format {fmt})'] += 1
            if len(a) == len(b):
                examples[f'pixels {fmt}'].append((stem, float(np.abs(a - b).mean()), int((a != b).sum())))
            else:
                examples[f'pixels {fmt}'].append((stem, 'size', len(a), len(b)))
    for k, v in sorted(stats.items()):
        print(f'{v:6d} {k}')
    for k, v in examples.items():
        print(k, v[:8])


if __name__ == '__main__':
    main()
