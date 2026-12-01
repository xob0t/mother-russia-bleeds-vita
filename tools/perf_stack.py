"""Name the stacks of several threads in a PS Vita crash dump (docs/perf.md, -mrb-stall-sample).

    uv run tools/perf_stack.py <dump> [--build DIR] [--threads Unity_main_thread,UnityGfxDeviceWorker] [--words N]

vita.py crashes names only the crashed thread; a stall sample crashes a watchdog thread on purpose, and the threads
worth reading are the main thread and the render thread. For each, the PC, LR and every Thumb return address in
the first N stack words that falls in the player (.self) or the IL2CPP module, named with psp2bin from the build's
SymbolFiles (default builds/mrb-vita). Stack scanning also finds stale return addresses; read it top-down.
"""

import argparse
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'tools' / 'downgrade'))
import common  # noqa: E402
from vitakit.downgrade import vita  # noqa: E402


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('dump')
    parser.add_argument('--build', default=str(common.BUILDS / f'mrb-{common.TARGET}-vita'))
    parser.add_argument('--threads', default='Unity_main_thread,UnityGfxDeviceWorker')
    parser.add_argument('--words', type=int, default=400)
    options = parser.parse_args()
    build = Path(options.build)
    core = vita.parse_core(Path(options.dump))
    modules = {m.name: m for m in core.modules}
    symbols = {}
    for name in ('LIBIL2CPP_PRX', 'Il2CppAssemblies'):
        if name in modules:
            symbols[name] = build / 'SymbolFiles' / 'il2CppAssemblies.suprx'
    engine = next((n for n in modules if n.startswith(('UnityPlayer', 'PSP2Player'))), None)
    players = sorted((build / 'SymbolFiles').glob('*.self'))
    if engine and players:
        symbols[engine] = players[0]

    def locate(address):
        for name, module in modules.items():
            for segment in module.segments[:1]:
                if segment.start <= address < segment.start + segment.size:
                    return name, vita.ENGINE_BASE + address - segment.start
        return None, None

    wanted = options.threads.split(',')
    for thread in core.threads:
        if not any(w in thread.name for w in wanted):
            continue
        frames = [('PC', *locate(thread.pc)), ('LR', *locate(thread.regs.gpr[14]))]
        sp = thread.regs.gpr[13]
        for k in range(options.words):
            try:
                value = int.from_bytes(core.read_vaddr(sp + 4 * k, 4), 'little')
            except Exception:  # noqa: BLE001
                break
            name, link = locate(value)
            if name in symbols and value & 1:
                frames.append((f'sp+{4 * k:x}', name, link))
        names = {}
        for name, binary in symbols.items():
            addresses = sorted({link & ~1 for _, n, link in frames if n == name and link is not None})
            for address, symbol in vita.addr2line(binary, addresses).items():
                names[name, address] = symbol
        print(f'== {thread.name} (stop reason 0x{thread.stop_reason:x})')
        last = None
        for where, name, link in frames:
            if not name:
                print(f'{where:>8} (outside every module)')
                continue
            symbol = names.get((name, link & ~1), '?')
            if symbol == last:
                continue
            last = symbol
            print(f'{where:>8} {name[:16]:16} {symbol[:170]}')


if __name__ == '__main__':
    main()
