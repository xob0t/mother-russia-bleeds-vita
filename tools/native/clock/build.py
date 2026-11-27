"""Build the MrbClock native plugin for the PS Vita (clock.c, and prof.c: the thread profiler): work/native/clock/MrbClock.suprx and the
bootstrap module the editor would make for it (MrbClock.suprx.b.suprx). The 5.3.6p5 player's IL2CPP
(libil2cpp os/psp2 dlopen.cpp) loads app0:/Media/Plugins/<name>.suprx for [DllImport("<name>")], then
<name>.suprx.b.suprx, whose module_start registers each function's name and address with RegisterModule.
From huntdown-vita's tools/downgrade/native/clock/build.py (same author), linked against the 5.3.6p5
module's Il2CppAssemblies_stub_weak.a.

The SDK's libScePower_stub.a has no clock functions. Each function stub there is an object holding the
function's name and NID; a copy of scePowerSetConfigurationMode's (28 characters, as the ARM/GPU ones) or
scePowerGetBatteryRemainCapacity's (32, as the crossbar ones) with name and NID replaced imports them from
the firmware's user ScePower library.

    uv run tools/native/clock/build.py      # also run by tools/pipeline/build.py (copied to Media/Plugins)
"""

import hashlib
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parents[1]))
import paths  # noqa: E402

OUT = paths.LOCAL_WORK / 'native' / 'clock'  # built from this checkout's sources (tools/paths.py)
SDK = Path(os.environ.get('SCE_PSP2_SDK_DIR') or r'C:\vitasdk\sdk')
BIN = SDK / 'host_tools' / 'build' / 'bin'
MODULES = Path(os.environ['LOCALAPPDATA']) / 'Unity' / 'Editors' / '5.3.6p5' / 'Editor' / 'Data' / 'PlaybackEngines' / 'PSP2Player' / 'Data' / 'Modules'
SOURCES = [HERE / 'clock.c', HERE / 'prof.c']
NAME = 'MrbClock'
OUTPUTS = [f'{NAME}.suprx', f'{NAME}.suprx.b.suprx']
EXPORT = re.compile(r'^PRX_EXPORT int (\w+)\(', re.MULTILINE)

BASES = {
    28: (b'scePowerSetConfigurationMode', 0x3CE187B6),
    32: (b'scePowerGetBatteryRemainCapacity', 0x94F5A53F),
}
FUNCTIONS = {
    b'scePowerSetArmClockFrequency': 0x74DB5AE5,
    b'scePowerGetArmClockFrequency': 0xABC6F88F,
    b'scePowerSetGpuClockFrequency': 0x717DB06C,
    b'scePowerGetGpuClockFrequency': 0x1B04A1D6,
    b'scePowerGetBusClockFrequency': 0x478FE6F5,
    b'scePowerSetGpuXbarClockFrequency': 0xA7739DBE,
    b'scePowerGetGpuXbarClockFrequency': 0x0A750DEE,
}

BRIDGE = r"""#include <stddef.h>
#include <kernel.h>
#include <moduleinfo.h>
SCE_MODULE_INFO({name}_b, SCE_MODULE_ATTR_NONE, 1, 1);
{declarations}
typedef int (*EXTERNFUNCTION)();
static struct FunctionMap {{ const char* name; EXTERNFUNCTION address; }} s_FunctionNames[] = {{
{entries}
}};
extern "C" __declspec(dllimport) void RegisterModule(const char* module_name, void* exports,
  size_t exports_count, SceSize size, void* arg);
extern "C" int module_start(SceSize sz, const void* arg) {{
  RegisterModule("{name}", s_FunctionNames, sizeof(s_FunctionNames) / sizeof(s_FunctionNames[0]),
    sz, (void*)arg);
  return SCE_KERNEL_START_SUCCESS;
}}
"""


def bridge_source():
    names = [n for source in SOURCES for n in EXPORT.findall(source.read_text(encoding='utf-8'))]
    return BRIDGE.format(
        name=NAME,
        declarations='\n'.join(f'extern "C" int {n}();' for n in names),
        entries='\n'.join(f'  {{ "{n}", &{n} }},' for n in names),
    )


def run(*command, cwd=OUT):
    result = subprocess.run([str(c) for c in command], cwd=cwd, capture_output=True, text=True, check=False)
    if result.returncode:
        sys.exit(f'{Path(command[0]).name} failed ({result.returncode}):\n{result.stdout}{result.stderr}')
    return result.stdout


def patch(data: bytes, name: bytes, nid: int, mangle: bytes | None = None) -> bytes:
    base_name, base_nid = BASES[len(name)]
    old, new = base_nid.to_bytes(4, 'little'), nid.to_bytes(4, 'little')
    if data.count(old) < 1 or base_name not in data:
        sys.exit('libScePower_stub.a is not the one this script knows')
    data = data.replace(base_name, name).replace(old, new)
    if mangle:
        data = data.replace(b'_NID_', mangle).replace(mangle + name, b'_NID_' + name)
    return data


def stub_library(folder: Path) -> Path:
    stub = SDK / 'target' / 'lib' / 'libScePower_stub.a'
    extract = folder / 'power'
    shutil.rmtree(extract, ignore_errors=True)
    extract.mkdir(parents=True)
    run(BIN / 'psp2snarl.exe', 'x', stub, cwd=extract)
    head = extract / '_ScePower-0001_head.o'
    nids = (extract / '_ScePower-0001_NIDS.o').read_bytes()
    functions = {n: (extract / f'_ScePower-0001_F00_{nid:08x}.o').read_bytes() for n, (_, nid) in BASES.items()}
    members = [head]
    for index, (name, nid) in enumerate(FUNCTIONS.items()):
        f = extract / f'_ScePower-0001_F00_{nid:08x}.o'
        f.write_bytes(patch(functions[len(name)], name, nid))
        n = extract / f'_ScePower-0001_NIDS_{index}.o'
        n.write_bytes(patch(nids, name, nid, b'_N%d__' % index))
        members += [f, n]
    library = folder / 'libMrbPower_stub.a'
    library.unlink(missing_ok=True)
    run(BIN / 'psp2snarl.exe', 'crs', library, *members)
    return library


def main():
    if not (BIN / 'psp2snc.exe').exists():
        sys.exit(f'No psp2snc in {BIN}; set SCE_PSP2_SDK_DIR')
    digest = hashlib.sha256()
    for path in [*SOURCES, Path(__file__), BIN / 'psp2snc.exe', MODULES / 'Il2CppAssemblies_stub_weak.a']:
        digest.update(f'{path.name} {path.stat().st_size} '.encode() + hashlib.sha256(path.read_bytes()).digest())
    stamp = OUT / 'build.stamp'
    if stamp.exists() and stamp.read_text() == digest.hexdigest() and all((OUT / o).exists() for o in OUTPUTS):
        print(f'{OUT / OUTPUTS[0]}: up to date')
        return
    stamp.unlink(missing_ok=True)
    OUT.mkdir(parents=True, exist_ok=True)
    library = stub_library(OUT)
    objects = []
    for source in SOURCES:
        objects.append(OUT / (source.stem + '.o'))
        run(BIN / 'psp2snc.exe', '-O2', '-Xmserrors', '-c', source, '-o', objects[-1])
    stubs = OUT / 'stubs'
    shutil.rmtree(stubs, ignore_errors=True)
    stubs.mkdir()
    run(BIN / 'psp2snc.exe', '-Wl,--oformat=prx', f'-Wl,--prx-stub-output-dir={stubs}', *objects, library,
        SDK / 'target' / 'lib' / 'libSceKernel_stub.a', f'-Wl,-Map={OUT / (NAME + ".map")}', '-o', OUT / OUTPUTS[0])
    bridge = OUT / 'bridge.cpp'
    bridge.write_text(bridge_source(), encoding='utf-8')
    run(BIN / 'psp2snc.exe', '-O2', '-Xmserrors', '-c', bridge, '-o', OUT / 'bridge.o')
    run(BIN / 'psp2snc.exe', '-Wl,--oformat=prx', '-Wl,--disable-warning=0431', OUT / 'bridge.o', stubs / f'{NAME}_stub.a',
        MODULES / 'Il2CppAssemblies_stub_weak.a', '-o', OUT / OUTPUTS[1])
    stamp.write_text(digest.hexdigest())
    print(f'{OUT / OUTPUTS[0]}; stubs: {", ".join(sorted(p.name for p in stubs.iterdir()))}')


if __name__ == '__main__':
    main()
