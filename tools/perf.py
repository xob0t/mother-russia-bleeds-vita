"""Console measuring runs for the performance work (docs/perf.md).

    uv run tools/perf.py run <name> --seconds S [--wait W] [--live T:FILE:TEXT ...] -- <flags...>
        Under one hold of the shared vita-device lock ("mrb-perf: <name>"): writes the flags to
        ux0:data/MRB/args.txt, launches MRBV00001, waits S seconds (less if the log stops: a crash), pulls
        ux0:data/MRB into work/perf/runs/<name>/pull, lists the crash dumps, quits the game and empties args.txt
        (and the live files it wrote). The lock is released when the run ends.
        --live T:FILE:TEXT writes TEXT (words; empty deletes the file) to ux0:data/MRB/FILE T seconds after the
        first level scene (not Menu) starts: lights.txt (PerfLights, docs/lighting.md) and perf.txt (PerfClock)
        are re-read every 2 s by the game, so one run measures several settings. The report splits each scene at
        the game's MRB_LIGHTS / MRB_CLOCK live lines.
    uv run tools/perf.py report <run dir or log.txt>... [--from S]
        One row per scene (and live setting) from the log's MRB_HB, MRB_PHASES and MRB_CENSUS lines (play only:
        heartbeats after the scene's MRB_START), plus MRB_MEM, MRB_LOAD, MRB_SWEEP, the hitches and the top scripts,
        and with -mrb-threads the CPUs' busy % and the busiest threads (% of one CPU, medians of the windows).
"""

import argparse
import os
import re
import subprocess
import sys
import time
from collections import defaultdict
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import paths

ROOT = paths.CHECKOUT
RUNS = paths.WORK / 'perf' / 'runs'
LIVE_FILES = ('lights.txt', 'perf.txt')


def vita(*args, check=True):
    result = subprocess.run(
        ['uv', 'run', str(ROOT / 'tools' / 'downgrade' / 'vita.py'), *args], cwd=ROOT, capture_output=True, text=True
    )
    if check and result.returncode:
        sys.exit(f'vita.py {" ".join(args)} failed ({result.returncode}):\n{result.stdout}{result.stderr}')
    return result.stdout + result.stderr


def put(name, text):
    """Writes (or with empty text deletes) ux0:data/mrb/<name> through vitakit's FTP helpers."""
    from vitakit.downgrade import vita as vita_module

    remote = vita_module.here('REMOTE')
    target = f'{remote}/{name}'
    with vita_module.ftp() as connection:
        if text.strip():
            vita_module.makedirs(connection, remote, set())
            vita_module.upload(connection, target, (text.strip() + '\n').encode('utf-8'))
        else:
            try:
                connection.delete(target)
            except Exception:  # noqa: BLE001 - not there
                pass


def pull(dest: Path, no_shots: bool, shots_with: list[str]):
    """Downloads ux0:data/mrb into dest over FTP, honoring --no-shots and --shots-with."""
    from vitakit.downgrade import vita as vita_module

    dest.mkdir(parents=True, exist_ok=True)
    remote = vita_module.here('REMOTE').rstrip('/')
    skip_shots = no_shots or bool(shots_with)

    def fetch(connection, folder: str, rel: str):
        for entry, facts in connection.mlsd(folder + '/', facts=['type']):
            if entry in ('.', '..'):
                continue
            rel_path = f'{rel}/{entry}' if rel else entry
            kind = facts.get('type', '')
            if kind == 'dir':
                if skip_shots and (rel_path == 'shots' or rel_path.startswith('pivot-')) and not shots_with:
                    continue
                fetch(connection, f'{folder}/{entry}', rel_path)
                continue
            if kind != 'file':
                continue
            if skip_shots and (rel_path.startswith('shots/') or rel_path.startswith('pivot-')):
                if not any(k in rel_path for k in shots_with):
                    continue
            target = dest / rel_path
            target.parent.mkdir(parents=True, exist_ok=True)
            with vita_module.transferring(rel_path), open(target, 'wb') as out:
                connection.retrbinary(f'RETR {folder}/{entry}', out.write)

    with vita_module.ftp() as connection:
        fetch(connection, remote, '')


def run(options):
    held = [x for x in os.environ.get('MRB_LOCKS', '').split(',') if x]
    if 'vita-device' not in held and os.environ.get('MRB_LOCK') != 'vita-device':
        command = [
            'uv', 'run', str(ROOT / 'tools' / 'downgrade' / 'lock.py'), 'run', 'vita-device',
            f'mrb-perf: {options.name}', '--wait', str(options.wait), '--',
            sys.executable, str(Path(__file__).resolve()), *sys.argv[1:],
        ]
        sys.exit(subprocess.run(command, cwd=ROOT).returncode)
    out = RUNS / options.name
    out.mkdir(parents=True, exist_ok=True)
    flags = [f for f in options.flags if f != '--']
    live = []
    for item in options.live:
        t, name, text = item.split(':', 2)
        live.append([float(t), name, text, False])
    (out / 'args.txt').write_text(' '.join(flags) + '\n' + ''.join(f'live {l[0]:g}s {l[1]}: {l[2]}\n' for l in live), encoding='utf-8')
    print(f'[{time.strftime("%H:%M:%S")}] {options.name}: {" ".join(flags)} for {options.seconds} s', flush=True)
    try:
        vita('do', 'quit all; wait 3s', check=False)
        for name in LIVE_FILES:
            put(name, '')
        vita('args', *(['--', *flags] if flags else []))
        vita('launch')
        start = time.time()
        level_start = None
        last, still, next_perf = None, 0, 30
        with open(out / 'perf.txt', 'w', encoding='utf-8') as perf:
            while time.time() - start < options.seconds:
                time.sleep(10 if live else 20)
                now = time.time() - start
                if now >= next_perf:
                    next_perf = now + 60
                    perf.write(f'--- t={now:.0f}\n' + vita('perf', check=False))
                    perf.flush()
                log_args = ['log', '--missing-ok']
                if not (level_start is None and live):
                    log_args += ['--tail', '2']
                tail = vita(*log_args, check=False).strip().splitlines()
                # Only this launch's log: until the game opens a new one, log.txt is the last run's.
                fresh = bool(tail) and any(f'args:  {" ".join(flags)}' in line or f'args: {" ".join(flags)}' in line for line in tail[:2])
                if level_start is None and fresh and any(re.search(r'MRB_START scene=(?!Menu|Loading)', line) for line in tail):
                    level_start = time.time()
                    print(f'[{time.strftime("%H:%M:%S")}] level started', flush=True)
                if level_start is not None:
                    for event in live:
                        if not event[3] and time.time() - level_start >= event[0]:
                            put(event[1], event[2])
                            event[3] = True
                            print(f'[{time.strftime("%H:%M:%S")}] live {event[1]}: {event[2] or "(deleted)"}', flush=True)
                # A game that died (a crash leaves no running app, and the log stops) ends the run early: the
                # heartbeat writes every few seconds, and a level load stays under 90 s.
                still = still + 1 if tail[-1:] == last and now > 60 else 0
                last = tail[-1:]
                if still * (10 if live else 20) >= 100:
                    print(f'[{time.strftime("%H:%M:%S")}] {options.name}: the log stopped at {last}; ending the run', flush=True)
                    break
        # --no-shots: the shots folder holds every run's pictures (other agents' too) and takes 20 minutes at 1.7 MB/s
        pull(out / 'pull', options.no_shots, options.shots_with)
        crashes = vita('crashes', check=False).strip().splitlines()
        (out / 'crashes.txt').write_text('\n'.join(crashes) + '\n', encoding='utf-8')
        print('crash dumps, newest: ' + ' | '.join(c for c in crashes[-2:]), flush=True)
    finally:
        vita('do', 'quit all; wait 3s', check=False)
        vita('args', check=False)
        for name in LIVE_FILES:
            put(name, '')
    log = out / 'pull' / 'log.txt'
    print(f'[{time.strftime("%H:%M:%S")}] {options.name}: {log}', flush=True)
    if log.exists():
        report_logs([log], 0)


HB = re.compile(r'MRB_HB t=(\S+) scene=(\S+) fps=(\S+) ms_avg=(\S+) ms_max=(\S+) frames_over_16.7=(\d+) gc_count=(\d+)'
                r'.* used_heap=(\S+) free_main=(\S+) free_cdram=(\S+) free_phys=(\S+)')
KV = re.compile(r'(\w[\w.]*)=([-\d.]+)')
# The game's lines that start a new live setting: PerfLights' settings, PerfClock's live targets.
LIGHTS = re.compile(r'MRB_LIGHTS .*?(lit=\S+ pixel_lights=\S+ light_mode=\S+(?: scenes=\S+)?(?: names=\S+)? types=\S+(?: cull=\S+)?)(?: min=\S+)?( baked=\S+)?')
CLOCK = re.compile(r'MRB_CLOCK live \(perf.txt\): targets (arm \d+ gpu \d+)')
UI = re.compile(r'MRB_UI live \(perf.txt\): anim modes (\S+)')
# PerfPhysicsStep's live settings (docs/physics.md).
PHYS = re.compile(r'MRB_PHYS live \(perf.txt[^)]*\): (steps=\S+ hz=\S+ iter=\S+ idle=\S+ cache=\S+(?: sleep=\S+)?(?: late=\S+ anim=\S+ update=\S+)?)')


def report_logs(paths, skip):
    for path in paths:
        path = Path(path)
        if path.is_dir():
            path = path / 'pull' / 'log.txt' if (path / 'pull' / 'log.txt').exists() else path / 'log.txt'
        text = path.read_text(encoding='utf-8', errors='replace').splitlines()
        print(f'== {path}')
        started = {}
        scenes = defaultdict(lambda: {'hb': [], 'ph': [], 'census': [], 'top': defaultdict(float), 'hitch': [], 'probe': [], 'canvas': []})
        current = None
        lights = clock = ui = phys = ''
        # -mrb-threads (PerfThreads.cs): per scene, each window's CPU busy % and each thread's % of a CPU.
        threads = defaultdict(lambda: {'busy': defaultdict(list), 'thread': defaultdict(list), 'windows': 0})
        thread_scene = None
        seen_windows = defaultdict(int)
        for line in text:
            if any(k in line for k in ('MRB_MEM', 'MRB_SWEEP ', 'MRB_LOAD', 'MRB_CLOCK', 'MRB_PERF', 'MRB_GC ', 'MRB_LIGHTS', 'MRB_MENU_ANIM')):
                print('  ' + line.strip()[:240])
            m = LIGHTS.search(line)
            if m:
                lights = m.group(1) + (m.group(2) or '')
            m = CLOCK.search(line)
            if m:
                clock = m.group(1)
            m = UI.search(line)
            if m:
                ui = 'ui=' + m.group(1)
            m = PHYS.search(line)
            if m:
                phys = m.group(1)
            setting = ' '.join(x for x in (lights, clock, ui, phys) if x)
            m = re.search(r'MRB_START scene=(\S+)', line)
            if m:
                started[m.group(1)] = True
            m = re.search(r'MRB_THREADS t=\S+ scene=(\S+) fps=(\d+)', line)
            if m:
                thread_scene = None
                scene = m.group(1)
                if scene in started:
                    seen_windows[scene] += 1
                    if seen_windows[scene] > 1:  # the first window after the start still holds the load
                        thread_scene = scene
                        threads[scene]['windows'] += 1
                        for cpu, busy in re.findall(r'cpu(\d) busy=(-?\d+)%', line):
                            threads[scene]['busy'][int(cpu)].append(float(busy))
                continue
            m = re.search(r'MRB_THREADS_TOP (?:[0-9A-F]{8}_)?(\S+?)#\S+(?: \((\w+)\))? ([\d.,]+)% cpu(\d)', line)
            if m and thread_scene:
                name = m.group(1) + ('(' + m.group(2) + ')' if m.group(2) else '')
                threads[thread_scene]['thread'][name].append(float(m.group(3).replace(',', '.')))
                continue
            m = HB.search(line)
            if m:
                t, scene = float(m.group(1)), m.group(2)
                key = scene + (' | ' + setting if setting else '')
                if scene in started and t >= skip:
                    scenes[key]['hb'].append([float(x) for x in m.groups()[2:]])
                    current = key
                else:
                    current = None
                continue
            if 'MRB_PHASES' in line and current:
                head, _, top = line.partition(' top ')
                scenes[current]['ph'].append({k: float(v) for k, v in KV.findall(head)})
                for name, ms in re.findall(r'(\S+?)=([\d.]+)/', top):
                    scenes[current]['top'][name] += float(ms)
            if 'MRB_CENSUS' in line and current:
                scenes[current]['census'].append({k: float(v) for k, v in KV.findall(line)})
            if 'MRB_CANVAS' in line and current:
                scenes[current]['canvas'].append({k: float(v) for k, v in KV.findall(line.split(' roots=')[0])})
            if 'MRB_PROBE' in line and current:
                scenes[current]['probe'].append(line.split('MRB_PROBE', 1)[1].strip())
            m = re.search(r'MRB_HITCH t=\S+ scene=(\S+) ms=(\d+) loading=0', line)
            if m and m.group(1) in started:
                scenes[m.group(1) + (' | ' + setting if setting else '')]['hitch'].append(int(m.group(2)))
        for scene, d in scenes.items():
            hb = d['hb']
            if not hb:
                continue
            n = len(hb)
            frames = sum(h[0] for h in hb) or 1
            fps = sum(h[0] for h in hb) / n
            ms_avg = sum(h[0] * h[1] for h in hb) / frames
            over = sum(h[3] for h in hb)
            fpss = sorted(h[0] for h in hb)
            print(f'  {scene}: beats={n} fps median={fpss[n // 2]:.1f} p10={fpss[n // 10]:.1f} p90={fpss[(9 * n) // 10]:.1f} mean={fps:.1f} '
                  f'ms_avg={ms_avg:.2f} ms_max={max(h[2] for h in hb):.0f} over16.7/beat={over / n:.0f} gc={sum(h[4] for h in hb):.0f} '
                  f'heap={max(h[5] for h in hb):.1f} free_main={min(h[6] for h in hb):.1f} cdram={min(h[7] for h in hb):.1f} '
                  f'phys={min(h[8] for h in hb):.1f} hitches={len(d["hitch"])} {sorted(d["hitch"])[-3:]}')
            if d['ph']:
                keys = ['frame', 'frame_start', 'fixed', 'physics', 'update', 'anim', 'late', 'prerender', 'render', 'postrender',
                        'scripts_fixed', 'scripts_update', 'scripts_late', 'scripts_render']
                # Medians over the beats: a beat with a load or a long hitch would swamp an average.
                avg = {k: sorted(p.get(k, 0) for p in d['ph'])[len(d['ph']) // 2] for k in keys}
                print('    phases (median of beats) ' + ' '.join(f'{k}={avg[k]:.2f}' for k in keys))
                top = sorted(d['top'].items(), key=lambda kv: -kv[1])[:10]
                print('    top ' + ' '.join(f'{k}={v / len(d["ph"]):.2f}' for k, v in top))
            if d['census']:
                keys = ['visible', 'sprites', 'playing', 'emitting', 'awake', 'rigidbodies2d', 'lights', 'cameras', 'behaviours']
                print('    census max ' + ' '.join(f'{k}={max(c.get(k, 0) for c in d["census"]):.0f}' for k in keys))
            if d['canvas']:
                c = d['canvas']
                print('    canvas (median) ' + ' '.join(f'{k}={sorted(x.get(k, 0) for x in c)[len(c) // 2]:.2f}' for k in ('rebuild', 'after', 'canvases', 'graphics')))
            for probe in d['probe'][-2:]:
                print('    probe ' + probe[:400])
            t = threads.get(scene.split(' | ')[0])
            if t and t['windows']:
                n = t['windows']
                med = lambda xs: sorted(xs)[len(xs) // 2]
                busy = ' '.join(f'cpu{c}={med(v):.0f}%' for c, v in sorted(t['busy'].items()))
                # A thread missing from a window ran under 0.5% there: count it as 0.
                rows = sorted(((name, med(v + [0.0] * (n - len(v)))) for name, v in t['thread'].items()), key=lambda kv: -kv[1])
                print(f'    threads (median of {n} windows) busy {busy}; ' + ' '.join(f'{k}={v:.0f}%' for k, v in rows[:8] if v >= 1))


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest='command', required=True)
    r = sub.add_parser('run')
    r.add_argument('name')
    r.add_argument('--seconds', type=int, default=120)
    r.add_argument('--wait', type=int, default=3600)
    r.add_argument('--live', action='append', default=[])
    r.add_argument('--no-shots', action='store_true', help="don't pull ux0:data/MRB/shots (and the pivot test folders)")
    r.add_argument('--shots-with', action='append', default=[], help='pull only the shots whose path contains this; repeatable')
    p = sub.add_parser('report')
    p.add_argument('paths', nargs='+')
    p.add_argument('--from', dest='skip', type=float, default=0)
    argv = sys.argv[1:]
    flags = argv[argv.index('--') + 1:] if '--' in argv else []
    options = parser.parse_args(argv[:argv.index('--')] if '--' in argv else argv)
    options.flags = flags
    if options.command == 'run':
        run(options)
    else:
        report_logs(options.paths, options.skip)


if __name__ == '__main__':
    main()
