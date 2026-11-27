"""Per-pass cost of the lit sprite shaders in a PS Vita build, read from the compiled GXP programs.

    uv run tools/shaders/gxp_cost.py [<build dir>=work/lighttest/build/psp2] [--shaders "Sprites/Diffuse,..."]

For each SubShader (by LOD), pass (LightMode) and keyword set of the named shaders, the fragment and vertex
programs' USSE instruction counts: the primary program (run per pixel / per vertex) and the secondary program
(run once per draw: uniform-only work psp2cgc moved out), and the texture units read. Each USSE instruction
is one 8-byte word; that is the console's own instruction stream, closer to its cost than the Direct3D 9 counts.

The GXP header layout is Vita3K's SceGxmProgram (gxm/types.h): primary_program_instr_count at 0x3C,
primary_program_offset at 0x40 (from that field), secondary_program_instr_count at 0x44, secondary offset and
end at 0x48 / 0x4C, texunit_flags at 0x1C (4 bits per unit: 1 non-dependent, 2 dependent read).
"""

import argparse
import re
import struct
import sys
from collections import defaultdict
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))  # tools/: paths.py
import paths  # noqa: E402

sys.path.insert(0, str(HERE))

import blob  # noqa: E402

NAMES = ('Sprites/Diffuse', 'Sprites/Pixel-Tint - Diffuse')


def gxp(code: bytes):
    at = code.find(b'GXP\0')
    if at < 0:
        return None
    g = code[at:]
    size = struct.unpack_from('<I', g, 8)[0]
    tex0, tex1 = struct.unpack_from('<II', g, 0x1C)
    primary = struct.unpack_from('<I', g, 0x3C)[0]
    secondary = struct.unpack_from('<I', g, 0x44)[0]
    units = [(tex0 | tex1 << 32) >> (4 * i) & 0xF for i in range(16)]
    return {
        'size': size,
        'primary': primary,
        'secondary': secondary,
        'tex': sum(1 for u in units if u),
        'dependent': sum(1 for u in units if u & 2),
    }


def passes(script):
    """[(lod, lightmode, name, {'vp': [indices], 'fp': [indices]})] from a compiled 5.3 shader's text."""
    found = []
    lod = None
    for match in re.finditer(r'\bLOD (\d+)|\bPass \{', script):
        if match.group(1):
            lod = int(match.group(1))
            continue
        start = match.end()
        nxt = re.search(r'\n Pass \{|\nSubShader \{|\bLOD \d+', script[start:])
        body = script[start : start + nxt.start()] if nxt else script[start:]
        mode = re.search(r'"LIGHTMODE"="(\w+)"', body, re.I)
        name = re.search(r'Name "([^"]*)"', body)
        programs = {}
        vp_at, fp_at = body.find('Program "vp"'), body.find('Program "fp"')
        sections = {'vp': body[vp_at:fp_at] if vp_at >= 0 else '', 'fp': body[fp_at:] if fp_at >= 0 else ''}
        for kind, block in sections.items():
            programs[kind] = [int(i) for i in re.findall(r'SubProgram "psp2 " \{[^}]*?GpuProgramIndex (\d+)', block, re.S)]
        found.append((lod, mode.group(1) if mode else '-', name.group(1) if name else '', programs))
    return found


def main():
    parser = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    parser.add_argument('build', nargs='?', type=Path, default=paths.LOCAL_WORK / 'lighttest' / 'build' / 'psp2')
    parser.add_argument('--shaders', default=','.join(NAMES))
    args = parser.parse_args()
    import UnityPy

    wanted = args.shaders.split(',')
    seen = set()
    for path in sorted(args.build.rglob('*.assets')) + sorted(args.build.rglob('sharedassets*')):
        if path in seen or path.suffix in ('.resS', '.resource'):
            continue
        seen.add(path)
        for obj in UnityPy.load(str(path)).objects:
            if obj.type.name != 'Shader':
                continue
            tree = obj.read_typetree()
            name = re.match(r'\s*Shader "([^"]*)"', tree['m_Script']).group(1)
            if name not in wanted:
                continue
            subs = blob.subprograms(tree)
            print(f'== {name} ({path.name} path {obj.path_id})')
            for lod, mode, pass_name, programs in passes(tree['m_Script']):
                rows = defaultdict(dict)
                for kind in ('vp', 'fp'):
                    for index in programs[kind]:
                        sub = subs[index]
                        info = gxp(sub.code)
                        if info:
                            rows[' '.join(sorted(sub.keywords)) or '(none)'][kind] = info
                if not rows:
                    continue
                print(f'  LOD {lod} {mode} {pass_name}')
                for keywords, info in sorted(rows.items()):
                    fp, vp = info.get('fp'), info.get('vp')
                    text = f'    {keywords}:'
                    if fp:
                        text += f' fragment {fp["primary"]} instr (+{fp["secondary"]} per draw), {fp["tex"]} tex ({fp["dependent"]} dependent);'
                    if vp:
                        text += f' vertex {vp["primary"]} instr'
                    print(text)


if __name__ == '__main__':
    main()
