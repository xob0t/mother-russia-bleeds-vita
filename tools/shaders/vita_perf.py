"""Compile the Vita lit-sprite programs with the SDK's psp2cgc and estimate their cost with psp2shaderperf,
without a Unity build (seconds instead of minutes).

    uv run tools/shaders/vita_perf.py [--defines MRB_TINT] [--disasm]

Builds the one-pass vertex and fragment programs of vita/MrbLit.cginc (Unity 5.3.6p5's CGIncludes, as the
editor compiles them for the PS Vita) for each pixel-light variant, and prints psp2shaderperf's estimated
cycles, registers and instruction counts. The SDK is $SCE_PSP2_SDK_DIR (host_tools/bin). gxp_cost.py reads
the programs of a real build instead.
"""

import argparse
import os
import re
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
EDITOR = Path(os.environ.get('LOCALAPPDATA', '')) / 'Unity' / 'Editors' / '5.3.6p5' / 'Editor'
SDK = Path(os.environ.get('SCE_PSP2_SDK_DIR', r'C:\vitasdk\sdk')) / 'host_tools' / 'bin'
UNITY_DEFINES = ['SHADER_API_PSP2', 'SHADER_TARGET=30', 'UNITY_VERSION=536', 'UNITY_NO_LINEAR_COLORSPACE']


def compile_and_measure(source: str, profile: str, entry: str, defines, disasm=False):
    with tempfile.TemporaryDirectory() as tmp:
        cg = Path(tmp) / 'program.cg'
        cg.write_text(source, encoding='utf-8')
        out = Path(tmp) / 'program.gxp'
        command = [str(SDK / 'psp2cgc.exe'), '-profile', profile, '-entry', entry, '-o', str(out),
                   f'-I{EDITOR / "Data" / "CGIncludes"}', *[f'-D{d}' for d in UNITY_DEFINES + defines], str(cg)]  # fmt: skip
        result = subprocess.run(command, capture_output=True, text=True)
        if result.returncode or not out.exists():
            return f'COMPILE FAILED\n{result.stdout}{result.stderr}'
        perf = subprocess.run([str(SDK / 'psp2shaderperf.exe'), '-stats', *(['-disasm'] if disasm else []), str(out)],
                              capture_output=True, text=True).stdout  # fmt: skip
        if disasm:
            return perf
        cost = re.search(r'cost: ([\d.]+) cycles', perf)
        regs = re.search(r'Register count: (.*)', perf)
        alu = re.search(r'alu ops: (\d+)', perf)
        return f'{cost.group(1) if cost else "?"} cycles, {alu.group(1) if alu else "?"} alu ops, {regs.group(1).strip() if regs else ""}'


def main():
    parser = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    parser.add_argument('--defines', default='', help='extra defines, comma-separated (MRB_TINT, MRB_NEGATIVE)')
    parser.add_argument('--variants', default='MRB_LIT_PIXEL0,,MRB_LIT_LIST,MRB_LIT_LIST8', help='pixel-light variants ("" = 4)')
    parser.add_argument('--disasm', action='store_true')
    parser.add_argument('--stage', default='fp,vp')
    args = parser.parse_args()
    body = (HERE / 'vita' / 'MrbLit.cginc').read_text(encoding='utf-8')
    source = '#include "UnityCG.cginc"\n' + body
    extra = [d for d in args.defines.split(',') if d]
    for variant in args.variants.split(','):
        for stage in args.stage.split(','):
            profile, entry = ('sce_fp_psp2', 'mrb_frag') if stage == 'fp' else ('sce_vp_psp2', 'mrb_vert')
            defines = extra + ([variant] if variant else [])
            print(f'{stage} {variant or "4 per pixel"} {" ".join(extra)}: '
                  f'{compile_and_measure(source, profile, entry, defines, args.disasm)}', flush=True)  # fmt: skip


if __name__ == '__main__':
    sys.exit(main())
