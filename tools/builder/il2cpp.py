"""The game code: the IL2CPP step of Unity 5.3.6p5's PS Vita build, run without the editor.

    uv run tools/builder/il2cpp.py [--out <build folder>] [--development] [--force]

What the editor's PSP2 build does (UnityEditor.PSP2.Extensions PostProcessPSP2Player.BuildIL2CPPScript and
UnityEditor's IL2CPPBuilder, AssemblyStripper and PSP2Compiler, read from the 5.3.6p5 assemblies), step by step:

1. The Managed folder: the game's patched DLLs (tools/rewrite.py), the PS Vita IL2CPP UnityEngine.dll, the runtime
   UnityEngine.UI and UnityEngine.Networking, and the .NET 2.0 class libraries they reference.
2. UnusedBytecodeStripper2 strips them, with the platform's whitelists, Unity's linker descriptors, the project's
   link.xml and two generated lists: the classes deriving from MonoBehaviour and ScriptableObject
   (preserved_derived_types.xml) and the methods UI events call (methods_pointedto_by_uievents.xml).
3. il2cpp.exe turns them into C++ (with --emit-null-checks and --enable-array-bounds-check, the port's IL2CPP
   safety checks, docs/pipeline.md), and writes global-metadata.dat and the class libraries' -resources.dat.
4. psp2snc compiles each C++ file with the PSP2Compiler's flags, and ApplicationInfo.cpp (the title ID and NP IDs
   the player reads) with the editor's; psp2ld links them with libil2cpp, bdwgc and the SDK's stubs into
   Il2CppAssemblies.suprx, and MapFileParser turns the link map into SymbolMap.

Compiled objects are cached in work/builder/il2cpp/objects by the hash of their source and flags, so a rebuild
compiles only the C++ files that changed; il2cpp.exe itself runs again only when its inputs change.
"""

import argparse
import hashlib
import os
import shutil
import subprocess
import sys
import threading
import time
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import paths
from pipeline import progress
from pipeline.common import MANAGED_PATCHED, TITLE_ID, check_made_from, log

from builder import assemblies, unity

BUILD = paths.WORK / 'builder' / 'il2cpp'
OBJECTS = BUILD / 'objects'
PSP2_TOOLS = unity.PSP2_PLAYER / 'Tools'
WHITELISTS = unity.PSP2_PLAYER / 'Whitelists'
ENGINE = unity.PSP2_PLAYER / 'Variations' / 'il2cpp' / 'Managed' / 'UnityEngine.dll'
STRIPPER = unity.TOOLS / 'UnusedByteCodeStripper2' / 'UnusedBytecodeStripper2.exe'
IL2CPP_EXE = unity.IL2CPP / 'build' / 'il2cpp.exe'
MAP_FILE_PARSER = unity.TOOLS / 'MapFileParser' / 'MapFileParser.exe'
NATIVE_LINK = PSP2_TOOLS / 'native_link.xml'
EXTENSIONS = ['UnityEngine.UI', 'UnityEngine.Networking']  # the runtime extension DLLs the build copies
# The project's plugins (tools/rewrite.py's output); the class registry marks these used, with UnityEngine.UI.
PLUGINS = ['MRB.Firstpass.dll', 'MRB.Game.dll', 'Rewired_Core.dll', 'MrbCompat.dll']
USED = ['UnityEngine.UI.dll', 'MRB.Firstpass.dll', 'MRB.Game.dll', 'Rewired_Core.dll']  # stripper -a, il2cpp first
LINK_XML = {  # the project's link.xml (tools/pipeline/project.py link_xml): the game's code is kept whole
    'MRB.Firstpass',
    'MRB.Game',
    'MrbCompat',
    'Rewired_Core',
}
# The safety checks the port builds with (docs/pipeline.md, build): MrbBuild.cs's explicitNullChecks and the
# pipeline's IL2CPP_ADDITIONAL_ARGS.
IL2CPP_FLAGS = ['--emit-null-checks', '--enable-array-bounds-check']
DEFINES = ['SN_TARGET_PSP2', '__SNC__', '__arm__', 'GC_NO_DLOPEN', 'GC_NO_PTHREAD_SIGMASK', '__STDC_LIMIT_MACROS']
STD_LIBS = [
    'libSceAppUtil_stub.a', 'libSceDbg_stub.a', 'libSceNet_stub_weak.a', 'libSceNetCtl_stub.a', 'libSceRtc_stub.a',
    'libSceSfmt607.a',
]  # fmt: skip
BELOW_NORMAL = 0x4000  # BELOW_NORMAL_PRIORITY_CLASS: the PC is shared
JOBS = max(1, min(6, (os.cpu_count() or 4) // 3))  # psp2snc processes at once: modest, the PC is shared


def flags(development):
    """psp2snc's flags for the IL2CPP output (PSP2Compiler.GetCompilerFlags)."""
    base = ['-Xc+=exceptions', '-Xstd=cpp11', '-Xthumb=1', '-Xmserrors', '-w']
    return base + (['-O0', '-g'] if development else ['-O3'])


def library_suffix(development):
    return '_r' if development else '_m'  # PSP2CompilerSettings.LibPaths


def digest(*parts):
    h = hashlib.sha256()
    for p in parts:
        h.update(p if isinstance(p, bytes) else str(p).encode())
        h.update(b'\0')
    return h.hexdigest()


# ------------------------------------------------------------------ inputs


def runtime_extension(name):
    """The runtime variant of a player extension: the one built without UnityEditor (Standalone/; the DLL beside
    ivy.xml is the editor's)."""
    folder = unity.EXTENSIONS / ('GUISystem' if name == 'UnityEngine.UI' else name.split('.')[-1])
    for path in (folder / 'Standalone' / f'{name}.dll', folder / f'{name}.dll'):
        if path.exists() and 'UnityEditor' not in assemblies.load(path).references:
            return path
    raise FileNotFoundError(f'no runtime {name}.dll under {folder}')


def managed_inputs(managed: Path):
    """{file name: source} of the Managed folder Unity stages."""
    plugins = [managed / p for p in PLUGINS]
    for p in plugins:
        if not p.exists():
            sys.exit(f'{p} is missing: run tools/rewrite.py (the project stage does)')
    sources = [*plugins, ENGINE, *(runtime_extension(n) for n in EXTENSIONS)]
    folders = [managed, ENGINE.parent, *(s.parent for s in sources[len(plugins) + 1 :]), unity.CLASS_LIBRARIES]
    files = assemblies.closure(sources, folders)
    return {p.name: p for p in files}


def derived_types_xml(managed: Path):
    """preserved_derived_types.xml: every type deriving from MonoBehaviour or ScriptableObject, or with a
    [RuntimeInitializeOnLoadMethod], in the used assemblies and what they reference
    (MonoAssemblyStripping.GenerateLinkXmlToPreserveDerivedTypes), UnityEngine left out."""
    loaded = [assemblies.load(p) for p in sorted(managed.glob('*.dll'))]
    universe = assemblies.Universe(loaded)
    lines = ['<linker>']
    for a in loaded:
        if a.name == 'UnityEngine' or a.name not in reachable(managed):
            continue
        kept = [ty for ty in a.types if universe.derives(a, ty) or ty.initializers]
        if not kept:
            continue
        lines.append(f'<assembly fullname="{a.name}">')
        lines += [f'<type fullname="{ty.full}" preserve="all"/>' for ty in kept]
        lines.append('</assembly>')
    lines.append('</linker>')
    return '\n'.join(lines) + '\n'


def reachable(managed: Path):
    names, queue = set(), [managed / u for u in USED]
    while queue:
        a = assemblies.load(queue.pop())
        if a.name in names:
            continue
        names.add(a.name)
        queue += [managed / f'{r}.dll' for r in a.references if (managed / f'{r}.dll').exists()]
    return names


def uievent_methods_xml(methods):
    """methods_pointedto_by_uievents.xml from {assembly: {type: [method]}} (the UnityEvent persistent calls of the
    game's data, data.Data.ui_event_methods)."""
    lines = ['<linker>']
    for assembly, types in sorted(methods.items()):
        lines.append(f'\t<assembly fullname="{assembly}">')
        for type_name, names in sorted(types.items()):
            lines.append(f'\t\t<type fullname="{type_name}">')
            lines += [f'\t\t\t<method name="{m}"/>' for m in sorted(set(names))]
            lines.append('\t\t</type>')
        lines.append('\t</assembly>')
    lines.append('</linker>')
    return '\n'.join(lines) + '\n'


def link_xml():
    return (
        '<linker>\n'
        + ''.join(f'  <assembly fullname="{n}" preserve="all"/>\n' for n in sorted(LINK_XML))
        + '</linker>\n'
    )


def application_info(title_id, file_count):
    """ApplicationInfo.cpp as PostProcessPSP2Player.CreateApplicationInfoCPP writes it with no NP settings (Unity's
    dummy IDs)."""
    comms = 'DCBA54321_00'
    passphrase = ','.join(['0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00'] * 16)
    signature = ','.join(['0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00'] * 20)
    service = f'IV0000-{title_id}_00'
    chars = ','.join(f"'{c}'" for c in comms[:9])
    return '\n'.join([
        '#include <stdio.h>',
        '#include <np.h>',
        '#define STORAGE_CLASS  __declspec(dllexport)',
        'STORAGE_CLASS SceNpCommunicationId g_PSP2TitleNPCommsId = {',
        '{ ' + chars + ' },',
        "'\\0',",
        comms[10:] + ', 0',
        '};\n',
        'STORAGE_CLASS SceNpCommunicationPassphrase g_PSP2TitleNPCommsPassphrase = {',
        passphrase + '};\n',
        'STORAGE_CLASS SceNpCommunicationSignature g_PSP2TitleNPCommsSig = {',
        signature + '};\n',
        'STORAGE_CLASS bool g_PSP2TitleNPHasTrophyPack = false;',
        'STORAGE_CLASS int g_PSP2TitleNPAgeRating = 12;',
        f'STORAGE_CLASS const char* g_PSP2TitleNPServiceId = "{service}";',
        f'STORAGE_CLASS const char* g_PSP2TitleId = "{title_id}";',
        'STORAGE_CLASS bool g_PSP2TitleTrial = false;',
        'STORAGE_CLASS bool g_PSP2HasPSArc = false;',
        f'STORAGE_CLASS int g_PSP2FileCount = {file_count};',
    ]) + '\n'  # fmt: skip


# ------------------------------------------------------------------ running tools


def run(name, command, log_name, cwd=None):
    """A tool under a progress step with a heartbeat: its log's last line and the elapsed time."""
    log_path = BUILD / 'logs' / f'{log_name}.log'
    code = progress.run(name, command, log_path, cwd=cwd, env=None, check=False)
    if code:
        tail = log_path.read_text(encoding='utf-8', errors='replace').splitlines()[-20:]
        progress.fail(f'{name} failed (exit {code}); the end of {log_path}:\n' + '\n'.join(tail))
    return log_path


def compile_all(sources, out_dir: Path, extra_flags, includes, label):
    """Compile sources with psp2snc, JOBS at a time, from the object cache when the source and flags are the same.
    Returns [object path] in the sources' order."""
    OBJECTS.mkdir(parents=True, exist_ok=True)
    out_dir.mkdir(parents=True, exist_ok=True)
    defines = [f'-D{d}' for d in DEFINES] + [f'-D{"_DEBUG" if "-g" in extra_flags else "NDEBUG"}']
    include_args = [f'-I{i}' for i in includes]
    compiler_key = digest(unity.PSP2SNC.stat().st_size, *extra_flags, *defines, *include_args)
    jobs, objects = [], []
    for src in sources:
        key = digest(compiler_key, src.read_bytes())
        cached = OBJECTS / f'{key}.o'
        obj = out_dir / (src.stem + '.o')
        objects.append(obj)
        jobs.append((src, obj, cached))
    todo = [j for j in jobs if not j[2].exists()]
    reused = len(jobs) - len(todo)
    errors = []
    started = time.time()
    with progress.step(f'{label}: compiling C++ ({reused} from the cache)', total=len(todo), eta=True) as step:

        def one(src, obj, cached):
            tmp = cached.with_name(f'{cached.stem}.{threading.get_ident()}.tmp.o')  # psp2snc writes assembly unless .o
            command = [str(unity.PSP2SNC), *defines, *include_args, *extra_flags, '-c', f'-o{tmp}', str(src)]
            r = subprocess.run(
                command,
                capture_output=True,
                text=True,
                errors='replace',
                env=unity.environment(),
                creationflags=BELOW_NORMAL,
                check=False,
            )
            if r.returncode or not tmp.exists():
                return src, (r.stdout + r.stderr)[-3000:]
            for attempt in range(20):  # a scanner can hold the new file a moment
                try:
                    os.replace(tmp, cached)
                    break
                except PermissionError:
                    if attempt == 19:
                        raise
                    time.sleep(0.25)
            return src, None

        with ThreadPoolExecutor(JOBS) as pool:
            futures = [pool.submit(one, *j) for j in todo]
            for f in as_completed(futures):
                src, err = f.result()
                step.note(src.name)
                step.advance()
                if err:
                    errors.append((src, err))
    if errors:
        src, err = errors[0]
        progress.fail(f'psp2snc failed on {len(errors)} files; the first, {src}:\n{err}')
    for src, obj, cached in jobs:
        shutil.copyfile(cached, obj)
    log(f'{label}: {len(todo)} C++ files compiled, {reused} from the cache, in {time.time() - started:.0f} s')
    return objects


# ------------------------------------------------------------------ the step


def build(out: Path, development=False, ui_methods=None, file_count=200, force=False, managed=MANAGED_PATCHED):
    """Write the code module and its data into the build folder out: Media/Modules/il2CppAssemblies.suprx and
    pthread.suprx, Media/Metadata/global-metadata.dat, Media/Resources/*-resources.dat, Media/SymbolMap and the
    linker lists Unity leaves in Media. Returns the files written."""
    started = time.time()
    inputs = managed_inputs(managed)
    stage = BUILD / 'stage'
    data = stage / 'Data'
    managed_dir = data / 'Managed'
    cpp = stage / 'il2cppOutput'
    ui_xml = uievent_methods_xml(ui_methods or {})
    key = digest(
        Path(__file__).read_bytes(),
        *(f'{n}:{hashlib.sha256(p.read_bytes()).hexdigest()}' for n, p in sorted(inputs.items())),
        ui_xml,
        development,
        *IL2CPP_FLAGS,
    )
    stamp = BUILD / 'il2cpp.stamp'
    if force or not stamp.exists() or stamp.read_text() != key or not (cpp / 'Data' / 'Metadata').exists():
        if stage.exists():
            shutil.rmtree(stage)
        managed_dir.mkdir(parents=True)
        for name, src in inputs.items():
            shutil.copyfile(src, managed_dir / name)
        shutil.copyfile(NATIVE_LINK, data / 'platform_native_link.xml')
        (data / 'methods_pointedto_by_uievents.xml').write_text(ui_xml, encoding='utf-8')
        (data / 'preserved_derived_types.xml').write_text(derived_types_xml(managed_dir), encoding='utf-8')
        (stage / 'link.xml').write_text(link_xml(), encoding='utf-8')
        log(f'Code: {len(inputs)} assemblies staged; stripping with UnusedBytecodeStripper2')
        whitelists = sorted(WHITELISTS.glob('*.xml'), key=lambda p: p.name.upper())
        temp_strip = managed_dir / 'tempStrip'
        command = [
            STRIPPER, '-out', temp_strip, '-l', 'none', '-c', 'link', '-b', str(development),
            '-x', WHITELISTS / 'Core.xml', '-f', unity.IL2CPP / 'LinkerDescriptors',
            '-x', data / 'platform_native_link.xml', '-x', data / 'methods_pointedto_by_uievents.xml',
            '-x', data / 'preserved_derived_types.xml',
            *(a for w in whitelists for a in ('-x', w)),
            '-x', stage / 'link.xml', '-d', managed_dir,
            *(a for u in USED for a in ('-a', managed_dir / u)),
        ]  # fmt: skip
        run('Code: stripping the assemblies (UnusedBytecodeStripper2)', command, 'stripper', cwd=managed_dir)
        unstripped = managed_dir / 'tempUnstripped'
        unstripped.mkdir()
        for p in list(managed_dir.iterdir()):
            if p.is_file() and p.suffix.lower() in ('.dll', '.mdb'):
                shutil.move(p, unstripped / p.name)
        for p in temp_strip.iterdir():
            shutil.move(p, managed_dir / p.name)
        temp_strip.rmdir()
        converted = [*USED, 'UnityEngine.dll', *(p for p in PLUGINS if p not in USED)]
        command = [
            IL2CPP_EXE, '--convert-to-cpp', *IL2CPP_FLAGS[:1],
            f'--extra-types.file={unity.IL2CPP / "il2cpp_default_extra_types.txt"}', *IL2CPP_FLAGS[1:],
            *(f'--assembly={managed_dir / a}' for a in converted), f'--generatedcppdir={cpp}',
        ]  # fmt: skip
        log_path = BUILD / 'logs' / 'il2cpp.log'
        with progress.step('Code: il2cpp.exe converting to C++') as step:
            log_path.parent.mkdir(parents=True, exist_ok=True)
            with open(log_path, 'w', encoding='utf-8', errors='replace') as out_log:
                out_log.write(subprocess.list2cmdline([str(c) for c in command]) + '\n\n')
                out_log.flush()
                proc = subprocess.Popen(
                    [str(c) for c in command],
                    cwd=managed_dir,
                    stdout=out_log,
                    stderr=subprocess.STDOUT,
                    creationflags=BELOW_NORMAL,
                )
                while proc.poll() is None:
                    files = list(cpp.glob('*.cpp')) if cpp.exists() else []
                    size = sum(f.stat().st_size for f in files) if files else 0
                    step.note(f'{len(files)} C++ files, {size / 2**20:.0f} MB written')
                    time.sleep(1)
        if proc.returncode or not (cpp / 'Data' / 'Metadata' / 'global-metadata.dat').exists():
            tail = log_path.read_text(encoding='utf-8', errors='replace').splitlines()[-20:]
            progress.fail(f'il2cpp.exe failed (exit {proc.returncode}); {log_path}:\n' + '\n'.join(tail))
        stamp.write_text(key)
        log(f'Code: il2cpp.exe wrote {len(list(cpp.glob("*.cpp")))} C++ files')
    else:
        log('Code: the assemblies are unchanged; reusing the C++ from the last run')

    # compile and link
    sources = sorted(p for p in cpp.iterdir() if p.suffix in ('.cpp', '.c'))
    includes = [PSP2_TOOLS / 'il2cpp' / 'bdwgc' / 'include', PSP2_TOOLS / 'il2cpp' / 'libil2cpp' / 'include', cpp]
    objects = compile_all(sources, BUILD / 'obj', flags(development), includes, 'Code')
    misc = BUILD / 'MiscCPP'
    misc.mkdir(parents=True, exist_ok=True)
    (misc / 'ApplicationInfo.cpp').write_text(application_info(TITLE_ID, file_count), encoding='utf-8')
    app_obj = BUILD / 'ApplicationInfo.o'
    command = [
        unity.PSP2SNC,
        '-DNDEBUG',
        '-DSN_TARGET_PSP2=1',
        '-O3',
        '-Xc-=exceptions',
        '-Xc-=rtti',
        '-Xthumb=0',
        '-Xblxcall=1',
        '-c',
        'ApplicationInfo.cpp',
        '-o',
        app_obj,
    ]
    code = progress.run(
        'Code: compiling ApplicationInfo.cpp',
        [str(c) for c in command],
        BUILD / 'logs' / 'applicationinfo.log',
        cwd=misc,
        env=unity.environment(),
        check=False,
    )
    if code:
        progress.fail(f'ApplicationInfo.cpp did not compile; see {BUILD / "logs" / "applicationinfo.log"}')
    native = BUILD / 'Native'
    native.mkdir(parents=True, exist_ok=True)
    module = native / 'Il2CppAssemblies.suprx'
    map_file = native / 'Il2CppAssemblies.map'
    module.unlink(missing_ok=True)
    stubs = BUILD / 'Temp'
    stubs.mkdir(exist_ok=True)
    suffix = library_suffix(development)
    library_paths = [
        PSP2_TOOLS / 'il2cpp' / 'bdwgc' / 'lib', PSP2_TOOLS / 'il2cpp' / 'libil2cpp' / 'lib',
        unity.PSP2_PLAYER / 'Data' / 'Modules', unity.SDK / 'target' / 'lib', PSP2_TOOLS,
    ]  # fmt: skip
    response = ' '.join(f'-L"{p}"' for p in library_paths) + ' '
    response += ' '.join(
        f'"{lib}"' for lib in [*STD_LIBS, f'bdwgc{suffix}.a', f'libil2cpp{suffix}.a', 'pthread_stub.a']
    )
    response += ' -Wl,--disable-warning=431 -Wl,--disable-warning=93 '
    if development:
        response += '--verbose '
    response += f' --warn-once --oformat=prx --prx-loose-stub --prx-stub-output-dir="{stubs}" --Map="{map_file}"'
    response += f' -o"{module}" ' + ' '.join(f'"{o}"' for o in [*objects, app_obj]) + ' '
    rsp = BUILD / 'link.rsp'
    rsp.write_text(response, encoding='utf-8')
    with progress.step('Code: linking Il2CppAssemblies.suprx (psp2ld)') as step:
        log_path = BUILD / 'logs' / 'psp2ld.log'
        with open(log_path, 'w', encoding='utf-8', errors='replace') as out_log:
            proc = subprocess.Popen(
                [str(unity.PSP2LD), f'@{rsp}'],
                cwd=BUILD,
                stdout=out_log,
                stderr=subprocess.STDOUT,
                env=unity.environment(),
                creationflags=BELOW_NORMAL,
            )
            while proc.poll() is None:
                size = module.stat().st_size if module.exists() else 0
                step.note(f'{size / 2**20:.1f} MB written')
                time.sleep(1)
    if proc.returncode or not module.exists():
        tail = log_path.read_text(encoding='utf-8', errors='replace').splitlines()[-20:]
        progress.fail(f'psp2ld failed (exit {proc.returncode}); {log_path}:\n' + '\n'.join(tail))
    symbol_map = BUILD / 'SymbolMap'
    run(
        'Code: writing SymbolMap (MapFileParser)',
        [MAP_FILE_PARSER, '-format=SNC', map_file, symbol_map],
        'mapfileparser',
    )

    # into the build folder
    media = out / 'Media'
    written = {
        media / 'Modules' / 'il2CppAssemblies.suprx': module,
        media / 'Modules' / 'pthread.suprx': unity.PSP2_PLAYER / 'Data' / 'Modules' / 'pthread.suprx',
        media / 'Metadata' / 'global-metadata.dat': cpp / 'Data' / 'Metadata' / 'global-metadata.dat',
        media / 'SymbolMap': symbol_map,
        media / 'platform_native_link.xml': NATIVE_LINK,
    }
    for res in sorted((cpp / 'Data' / 'Resources').glob('*-resources.dat')):
        written[media / 'Resources' / res.name] = res
    for target, source in written.items():
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source, target)
    (media / 'methods_pointedto_by_uievents.xml').write_text(ui_xml, encoding='utf-8')
    shutil.copyfile(data / 'preserved_derived_types.xml', media / 'preserved_derived_types.xml')
    log(
        f'Code: Il2CppAssemblies.suprx {module.stat().st_size / 2**20:.1f} MB, global-metadata.dat '
        f'{written[media / "Metadata" / "global-metadata.dat"].stat().st_size / 2**20:.1f} MB, '
        f'in {time.time() - started:.0f} s'
    )
    return list(written)


def main():
    parser = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    parser.add_argument('--out', type=Path, default=paths.WORK / 'builder' / 'code-test')
    parser.add_argument('--development', action='store_true')
    parser.add_argument('--force', action='store_true', help='run the stripper and il2cpp.exe even if nothing changed')
    parser.add_argument('--managed', type=Path, default=MANAGED_PATCHED)
    args = parser.parse_args()
    import lock

    lock.require_build_lock('tools/builder/il2cpp.py', 'builds the code in the shared work/builder/il2cpp')
    if args.managed == MANAGED_PATCHED:
        check_made_from(MANAGED_PATCHED, 'Code', legacy_ok=True)
    from builder import data

    with progress.display():
        build(args.out, args.development, ui_methods=data.game_ui_methods(), force=args.force, managed=args.managed)
    progress.done(f'Done: {args.out}')


if __name__ == '__main__':
    main()
