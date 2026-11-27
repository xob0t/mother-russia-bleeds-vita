"""Compile every variant of the translated shaders for Direct3D 9 and 11 with d3dcompiler_47.dll.

    uv run tools/shaders/check_d3d.py [--shaders work/shaders] [--editor <Editor dir>] [names...]

The 5.3.6p5 editor here has no Windows standalone support, so check_compile.py can't build a Windows
player; this compiles each CGPROGRAM the way Unity's compiler does for those APIs instead: the program
after HLSLSupport.cginc and UnityShaderVariables.cginc, with the platform's SHADER_API define and one
keyword combination of its multi_compile lines, as vs/ps 2.0 or 3.0 (the #pragma target) for Direct3D 9
and vs/ps 4.0 for Direct3D 11. Code adapted from butcher-vita's tools/builder/check_shader_compile.py.
"""

import argparse
import ctypes
import itertools
import os
import re
import shutil
import sys
import tempfile
from ctypes import wintypes
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))  # tools/: paths.py
import paths

EDITOR = Path(os.environ.get('LOCALAPPDATA', '')) / 'Unity' / 'Editors' / '5.3.6p5' / 'Editor'
# D3DCOMPILE_ENABLE_BACKWARDS_COMPATIBILITY, for Cg's sampler2D and tex2D; the standard include handler
# looks for includes next to the source's name, where CGIncludes is copied.
D3D_FLAGS = 1 << 12
STANDARD_INCLUDE = ctypes.c_void_p(1)
PROGRAM = re.compile(r'CGPROGRAM\n(.*?)ENDCG', re.DOTALL)
PRELUDE = '#include "HLSLSupport.cginc"\n#include "UnityShaderVariables.cginc"\n'


class Macro(ctypes.Structure):
    _fields_ = [('Name', ctypes.c_char_p), ('Definition', ctypes.c_char_p)]


def blob_text(blob):
    """An ID3DBlob's bytes as text (GetBufferPointer and GetBufferSize, its vtable's slots 3 and 4)."""
    if not blob:
        return ''
    table = ctypes.cast(blob, ctypes.POINTER(ctypes.POINTER(ctypes.c_void_p))).contents
    pointer = ctypes.WINFUNCTYPE(ctypes.c_void_p, ctypes.c_void_p)(table[3])(blob)
    size = ctypes.WINFUNCTYPE(ctypes.c_size_t, ctypes.c_void_p)(table[4])(blob)
    return ctypes.string_at(pointer, size).decode(errors='replace')


def compile_program(compiler, source, name, profile, entry, defines):
    macros = (Macro * (len(defines) + 1))()
    for index, define in enumerate(defines):
        key, _, value = define.partition('=')
        macros[index] = Macro(key.encode(), (value or '1').encode())
    data = source.encode()
    code, errors = ctypes.c_void_p(), ctypes.c_void_p()
    result = compiler.D3DCompile(
        data, ctypes.c_size_t(len(data)), str(name).encode(), macros, STANDARD_INCLUDE, entry.encode(),
        profile.encode(), wintypes.UINT(D3D_FLAGS), wintypes.UINT(0), ctypes.byref(code), ctypes.byref(errors),
    )  # fmt: skip
    return result == 0, blob_text(errors.value).strip()


def variants(body):
    lines = [line.split()[2:] for line in body.splitlines() if line.strip().startswith('#pragma multi_compile')]
    options = [[None if k in ('_', '__') else k for k in line] for line in lines]
    return [[k for k in combination if k] for combination in itertools.product(*options)]


def main():
    parser = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    parser.add_argument('--shaders', type=Path, default=paths.LOCAL_WORK / 'shaders')
    parser.add_argument('--editor', type=Path, default=EDITOR)
    parser.add_argument('names', nargs='*', help='only these .shader files (by stem)')
    args = parser.parse_args()
    compiler = ctypes.WinDLL('d3dcompiler_47.dll')
    shaders = sorted(p for p in args.shaders.glob('*.shader') if not args.names or p.stem in args.names)
    failures, count, skipped = [], 0, 0
    with tempfile.TemporaryDirectory() as temp:
        includes = Path(temp)
        shutil.copytree(args.editor / 'Data' / 'CGIncludes', includes, dirs_exist_ok=True)
        for path in shaders:
            text = path.read_text(encoding='utf-8')
            for number, match in enumerate(PROGRAM.finditer(text)):
                body = match.group(1)
                if re.search(r'#pragma surface ', body):
                    # A surface shader (the Vita tint SubShader, vita_lit.py): Unity generates its passes.
                    skipped += 1
                    continue
                entries = {
                    stage: (re.search(rf'#pragma {stage} (\w+)', body) or [None, default])[1]
                    for stage, default in (('vertex', 'vert'), ('fragment', 'frag'))
                }
                target = re.search(r'#pragma target (\d)\.(\d)', body)
                model = f'{target.group(1)}_{target.group(2)}' if target else '2_0'
                source = PRELUDE + '#line 1\n' + body
                excluded = re.search(r'#pragma exclude_renderers ([\w ]+)', body)
                excluded = excluded.group(1).split() if excluded else []
                for keywords in variants(body):
                    for api, vertex, pixel in (
                        ('SHADER_API_D3D9', f'vs_{model}', f'ps_{model}'),
                        ('SHADER_API_D3D11', 'vs_4_0', 'ps_4_0'),
                    ):
                        if api.split('_')[-1].lower() in excluded:
                            continue
                        defines = [api, 'SHADER_API_DESKTOP', f'SHADER_TARGET={model.replace("_", "")}',
                                   'UNITY_VERSION=536', *keywords]  # fmt: skip
                        for stage, profile in (('vertex', vertex), ('fragment', pixel)):
                            entry = entries[stage]
                            stage_define = 'SHADER_STAGE_VERTEX' if stage == 'vertex' else 'SHADER_STAGE_FRAGMENT'
                            count += 1
                            ok, log = compile_program(
                                compiler, source, includes / path.name, profile, entry, [*defines, stage_define]
                            )
                            if not ok:
                                failures.append(f'{path.name} program {number} {api} {stage} {keywords}:\n{log}')
    for failure in failures:
        print(failure)
    print(f'{len(shaders)} shaders, {count} programs compiled for Direct3D 9 and 11: {len(failures)} failures'
          + (f' ({skipped} surface shader programs left to Unity)' if skipped else ''))
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
