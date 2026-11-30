"""Compare the builder's PS Vita shaders (shaders.py, from the translated sources in work/shaders) with the editor's
build: the text, and each program's keywords, GXP (but for its 4-byte source hash), uniforms, channels and samplers.

    uv run tools/lock.py run vita-build "<you>: <why>" --wait 3600 -- uv run tools/builder/check_shaders.py
        <editor build's Media folder> [<shader name>...]

It compiles into the builds' shader cache (work/builder/shaders), so it runs under the vita-build lock.
"""

import collections
import json
import struct
import sys
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'shaders'))

import blob as blob_reader
from pipeline.common import SHADERS

from builder import objects, shaders
from builder.serialized import SerializedFile


def reference(media: Path):
    out = {}
    for p in sorted(media.rglob('*')):
        if not p.is_file() or p.suffix in ('.resS', '.resource', '.xml', '.dat') or 'Modules' in p.parts:
            continue
        d = p.read_bytes()
        if d[8:12] != b'\0\0\0\x0f':
            continue
        sf = SerializedFile.read(p, d)
        for o in sf.by_class(48):
            t = objects.read(48, o.data)
            out[t['m_Name']] = t
    return out


def programs(tree):
    if not tree['m_SubProgramBlob']:
        return []
    return blob_reader.subprograms(tree)


def norm_gxp(code):
    _, n, _ = struct.unpack_from('<III', code)
    g = bytearray(code[12 : 12 + n])
    g[16:20] = b'\0\0\0\0'
    return bytes(g), code[12 + n :]


def main():
    import lock

    # it compiles into work/builder/shaders, the builds' shader cache and compile folders
    lock.require_build_lock('tools/builder/check_shaders.py', "compiles into the builds' shader cache")
    media = Path(sys.argv[1])
    wanted = set(sys.argv[2:])
    ref = reference(media)
    folder = SHADERS
    index = json.loads((folder / 'index.json').read_text(encoding='utf-8'))
    stats = collections.Counter()
    notes = collections.defaultdict(list)
    with ThreadPoolExecutor(shaders.JOBS) as pool:
        for file_name, info in sorted(index.items()):
            if wanted and info['shader'] not in wanted and info['asset'] not in wanted:
                continue
            text = (folder / file_name).read_text(encoding='utf-8')
            compiled = shaders.compile_shader(text, info['shader'], folder, pool)
            r = ref.get(info['asset']) or ref.get(file_name[: -len('.shader')])
            if r is None:
                stats['no reference'] += 1
                continue
            mine = (
                blob_reader.subprograms({'m_SubProgramBlob': compiled.blob, 'decompressedSize': compiled.size})
                if compiled.blob
                else []
            )
            theirs = programs(r)
            if compiled.script == r['m_Script']:
                stats['text identical'] += 1
            else:
                stats['text differs'] += 1
                a, b = compiled.script.splitlines(), r['m_Script'].splitlines()
                diff = next((i for i, (x, y) in enumerate(zip(a, b)) if x != y), min(len(a), len(b)))
                notes['text'].append((info['asset'], diff, a[diff : diff + 2], b[diff : diff + 2], len(a), len(b)))
            if len(mine) != len(theirs):
                stats['program count differs'] += 1
                notes['count'].append((info['asset'], len(mine), len(theirs)))
                continue
            for i, (x, y) in enumerate(zip(mine, theirs)):
                checks = {
                    'type': x.type == y.type,
                    'keywords': x.keywords == y.keywords,
                    'gxp': norm_gxp(x.code)[0] == norm_gxp(y.code)[0],
                    'extra': norm_gxp(x.code)[1] == norm_gxp(y.code)[1],
                    'channels': x.channels == y.channels,
                    'uniforms': x.groups == y.groups,
                    'samplers': x.resources == y.resources,
                }
                bad = [k for k, ok in checks.items() if not ok]
                if bad:
                    stats['program differs'] += 1
                    notes[tuple(bad)].append((info['asset'], i, sorted(x.keywords), sorted(y.keywords)))
                else:
                    stats['program identical'] += 1
    for k, v in sorted(stats.items()):
        print(f'{v:6d} {k}')
    for k, v in notes.items():
        print(k, len(v))
        for e in v[:4]:
            print('   ', e)


if __name__ == '__main__':
    main()
