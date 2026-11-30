"""Patch the game's assemblies for the PS Vita player of Unity 5.3.6p5.

    uv run tools/rewrite.py <game Managed dir> <out dir>

Compiles MrbCompat.dll (tools/compat/*.cs) with the 5.3.6p5 editor's own C# compiler against its UnityEngine.dll
and the Mono 2.0 class libraries, and the rewriter (tools/rewriter/*.cs) with the .NET Framework's csc against
Mono.Cecil; then runs the rewriter, which writes the patched assemblies under their new names
(tools/rewriter/assembly_names.py) and MrbCompat.dll into <out dir>, prints the sites each pass and rule changed,
and checks every reference against the PS Vita player's UnityEngine.dll. Exits non-zero, with the rewriter's
UNRESOLVED and NO MATCH lines, if a reference doesn't resolve there or a rule matched nothing.
docs/code.md describes the passes.
"""

import hashlib
import os
import shutil
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
sys.path.insert(0, str(HERE / 'rewriter'))
sys.path.insert(0, str(HERE))
import assembly_names  # noqa: E402
import paths  # noqa: E402

EDITOR = paths.unity_data()  # Unity's files: extracted by tools/setup.py, or an installed editor's
MONO = EDITOR / 'Mono'
CLASS_LIBRARIES = MONO / 'lib' / 'mono' / '2.0'
EDITOR_ENGINE = EDITOR / 'Managed' / 'UnityEngine.dll'
VITA_ENGINE = EDITOR / 'PlaybackEngines' / 'PSP2Player' / 'Managed'
UGUI = EDITOR / 'UnityExtensions' / 'Unity' / 'GUISystem'
CSC = Path(os.environ['WINDIR']) / 'Microsoft.NET' / 'Framework64' / 'v4.0.30319' / 'csc.exe'
CECIL = paths.EXTERNAL / 'mono.cecil-0.10.0-beta6' / 'Mono.Cecil.dll'
# Compiled from this checkout's sources: its own work/bin, also in a linked worktree (tools/paths.py).
BIN = paths.LOCAL_WORK / 'bin'


def run(command, what):
    result = subprocess.run([str(c) for c in command], capture_output=True, text=True, check=False)
    if result.returncode:
        sys.exit(f'{what} failed ({result.returncode}):\n{result.stdout}{result.stderr}')
    return result.stdout


def compile_compat(out: Path):
    """MrbCompat with Unity 5.3's gmcs (Mono 2.0 profile, the runtime version the PS Vita player loads)."""
    sources = sorted((HERE / 'compat').glob('*.cs'))
    run(
        [
            MONO / 'bin' / 'mono.exe',
            CLASS_LIBRARIES / 'gmcs.exe',
            '-nologo',
            '-target:library',
            '-warnaserror+',
            # gmcs's own profile is the 2.0 class libraries; -nostdlib with an explicit mscorlib made it see
            # two of each enum.
            '-r:System.dll',
            '-r:System.Core.dll',
            f'-r:{EDITOR_ENGINE}',
            f'-r:{UGUI / "UnityEngine.UI.dll"}',  # Menus (tools/compat/Menus.cs)
            f'-out:{out}',
            *sources,
        ],
        'Compiling MrbCompat',
    )


def reproducible_assembly(path: Path):
    """gmcs has no deterministic mode: two compiles of the same sources differ only in the PE time stamp and the
    module version ID (MVID), so MrbCompat.dll changed on every run and the editor reimported everything that
    references it. Both are set here from a hash of the rest of the file, as Roslyn's /deterministic does
    (butcher-vita's pipeline.reproducible_assembly, which also handles csc's <PrivateImplementationDetails>{GUID}
    name; gmcs writes none). The same sources then give the same bytes."""
    data = bytearray(path.read_bytes())

    def u16(at):
        return int.from_bytes(data[at : at + 2], 'little')

    def u32(at):
        return int.from_bytes(data[at : at + 4], 'little')

    coff = u32(0x3C) + 4
    optional = coff + 20
    directories = optional + (96 if u16(optional) == 0x10B else 112)
    sections = [optional + u16(coff + 16) + 40 * i for i in range(u16(coff + 2))]

    def offset(rva):
        for s in sections:
            if u32(s + 12) <= rva < u32(s + 12) + max(u32(s + 8), u32(s + 16)):
                return rva - u32(s + 12) + u32(s + 20)
        sys.exit(f'{path}: RVA {rva:#x} is in no section')

    cli = offset(u32(directories + 14 * 8))
    metadata = offset(u32(cli + 8))
    at = metadata + 16 + u32(metadata + 12)  # past the version string: flags, then the stream count
    streams, count = {}, u16(at + 2)
    at += 4
    for _ in range(count):
        start, size = u32(at), u32(at + 4)
        end = data.index(0, at + 8)
        streams[data[at + 8 : end].decode()] = (metadata + start, size)
        at = at + 8 + ((end - at - 8) // 4 + 1) * 4  # the name with its 0, padded to 4 bytes
    mvid, guids = streams['#GUID']
    if guids != 16:
        sys.exit(f'{path}: {guids // 16} GUIDs in #GUID, expected only the MVID')
    data[coff + 4 : coff + 8] = bytes(4)
    data[mvid : mvid + 16] = bytes(16)
    digest = hashlib.sha256(data).digest()
    data[coff + 4 : coff + 8] = (int.from_bytes(digest[16:20], 'little') & 0x7FFFFFFF).to_bytes(4, 'little')
    data[mvid : mvid + 16] = digest[:16]
    path.write_bytes(data)


def compile_compat_reproducibly(out: Path):
    """compile_compat, made reproducible; out is rewritten only when its bytes change, so its time stamp stays too.
    The compile goes to a folder of its own under out's name: gmcs names the assembly after its file."""
    fresh = out.parent / f'compat.new.{os.getpid()}' / out.name  # this run's own: two runs at once don't collide
    fresh.parent.mkdir(parents=True, exist_ok=True)
    try:
        compile_compat(fresh)
        reproducible_assembly(fresh)
        if not (out.exists() and out.read_bytes() == fresh.read_bytes()):
            fresh.replace(out)
    finally:
        shutil.rmtree(fresh.parent, ignore_errors=True)


def compile_rewriter(out: Path):
    """The rewriter at out, compiled when its sources changed; returns the exe to run. Two runs at once don't
    collide: each compiles to a file of its own and renames it into place, and when the other run's rewriter is
    running from out (Windows keeps it open), this run uses its own file."""
    sources = sorted((HERE / 'rewriter').glob('*.cs'))
    cecil = out.parent / CECIL.name  # beside the rewriter, which loads it at run time
    if not cecil.exists() or cecil.read_bytes() != CECIL.read_bytes():
        fresh_cecil = cecil.with_name(f'{cecil.name}.{os.getpid()}.tmp')
        shutil.copy2(CECIL, fresh_cecil)
        os.replace(fresh_cecil, cecil)
    digest = hashlib.sha256(b''.join(p.name.encode() + p.read_bytes() for p in sources)).hexdigest()
    stamp = out.with_name(out.name + '.sources')
    if out.exists() and stamp.exists() and stamp.read_text(encoding='utf-8') == digest:
        return out
    fresh = out.with_name(f'{out.stem}.{os.getpid()}.exe')
    run([CSC, '/nologo', '/warnaserror+', f'/r:{CECIL}', f'/out:{fresh}', *sources], 'Compiling the rewriter')
    try:
        os.replace(fresh, out)
    except PermissionError:
        return fresh
    stamp.write_text(digest, encoding='utf-8')
    return out


def main():
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    managed, out = Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve()
    for path in (MONO / 'bin' / 'mono.exe', EDITOR_ENGINE, VITA_ENGINE / 'UnityEngine.dll', CSC, CECIL):
        if not path.exists():
            sys.exit(f'missing {path}')
    BIN.mkdir(parents=True, exist_ok=True)
    compat = BIN / f'{assembly_names.COMPAT}.dll'
    rewriter = BIN / 'MrbRewriter.exe'
    compile_compat_reproducibly(compat)
    rewriter = compile_rewriter(rewriter)
    if out.exists():
        shutil.rmtree(out)
    out.mkdir(parents=True)
    # What the PS Vita build links the assemblies with: its player's UnityEngine (not the editor's, which has
    # APIs the PS Vita lacks), uGUI, the Mono 2.0 class libraries.
    verify = ';'.join(str(p) for p in (VITA_ENGINE, UGUI, CLASS_LIBRARIES))
    result = subprocess.run(
        [str(rewriter), str(managed), str(out), str(compat), assembly_names.rewriter_argument(), verify],
        capture_output=True,
        text=True,
        check=False,
    )
    if rewriter.name != 'MrbRewriter.exe':  # this run's own compile (the shared one was in use)
        rewriter.unlink(missing_ok=True)
    print(result.stdout, end='')
    print(result.stderr, end='', file=sys.stderr)
    if result.returncode:
        sys.exit(f'rewriter failed ({result.returncode}): see the UNRESOLVED and NO MATCH lines above')
    shutil.copy2(compat, out / compat.name)
    print('wrote ' + ', '.join(sorted(p.name for p in out.glob('*.dll'))) + f' to {out}')


if __name__ == '__main__':
    main()
