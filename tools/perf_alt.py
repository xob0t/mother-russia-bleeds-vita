"""Group a console log's heartbeats by -mrb-light-alt's (docs/lighting.md) or -mrb-crowd-alt's (docs/perf.md) state.

    uv run tools/perf_alt.py <run dir or log.txt>... [--settle 2.5]

-mrb-light-alt <s> (PerfLights) or -mrb-crowd-alt <s> (PerfCrowd) switches between two settings every s seconds in a level and logs `MRB_LIGHTS alt a` (`MRB_CROWD alt a`) /
`MRB_LIGHTS alt b` (with several variants `alt b1`, `alt b2`, ..., each between two a windows). Each MRB_HB beat covers the 2 s before it; a beat counts for a state when all of it falls in one
window and it ends more than --settle seconds after the switch (the switch's own frame rewrites every list). Prints,
per scene and state, the beats, the fps median and p10, missed vsyncs (1 - mean fps / 60) and the phase medians, then
the median of b - a over neighbouring windows, which the level's changing content affects least.
"""

import argparse
import re
import statistics
import sys
from pathlib import Path

TIME = re.compile(r'^(\d+),(\d+) ')
HB = re.compile(r'MRB_HB t=\S+ scene=(\S+) fps=([\d.]+)')
PHASES = ('frame', 'fixed', 'physics', 'update', 'anim', 'late', 'prerender', 'render')


def seconds(line):
    match = TIME.match(line)
    return float(f'{match.group(1)}.{match.group(2)}') if match else None


def beats(path, settle):
    switches = []  # (time, state)
    rows = []
    last = None
    for line in path.read_text(encoding='utf-8', errors='replace').splitlines():
        t = seconds(line)
        if t is None:
            continue
        alt = next((tag for tag in ('MRB_LIGHTS alt ', 'MRB_CROWD alt ') if tag in line), None)
        if alt:
            switches.append((t, line.split(alt)[1].split()[0]))
            continue
        if 'MRB_START scene=' in line:
            switches.append((t, '-'))  # a new scene: neither state until its first switch
            continue
        if 'MRB_LIGHTS ' in line and (' scene scene=' in line or ' live file' in line):
            switches.append((t, '-'))  # a scene change or a live file: neither state
            continue
        match = HB.search(line)
        if match:
            last = {'t': t, 'scene': match.group(1), 'fps': float(match.group(2))}
            rows.append(last)
            continue
        if 'MRB_PHASES frames=' in line and last is not None and 'frame' not in last:
            for key, value in re.findall(r'(\w+)=([\d.]+)', line.split(' top ')[0]):
                if key in PHASES:
                    last[key] = float(value)
    phased = any('frame' in r for r in rows)  # a run without -mrb-phases has only the heartbeats
    out = []
    for row in rows:
        before = [s for s in switches if s[0] <= row['t']]
        if not before:
            continue
        start, state = before[-1]
        if state == '-' or row['t'] - 2.0 < start or row['t'] - start < settle or (phased and 'frame' not in row):
            continue
        row['state'] = state
        row['window'] = start
        out.append(row)
    return out


def summary(rows):
    fps = sorted(r['fps'] for r in rows)
    p10 = fps[max(0, int(len(fps) * 0.1) - (1 if len(fps) >= 10 else 0))]
    text = f'beats={len(rows):3d} fps={statistics.median(fps):5.1f} p10={p10:5.1f} missed={1 - statistics.mean(fps) / 60:4.0%}'
    return text + ' ' + ' '.join(f'{k}={statistics.median(r[k] for r in rows if k in r):.2f}' for k in PHASES if any(k in r for r in rows))


def main():
    parser = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    parser.add_argument('paths', nargs='+')
    parser.add_argument('--settle', type=float, default=2.5)
    args = parser.parse_args()
    for name in args.paths:
        path = Path(name)
        if path.is_dir():
            path = path / 'pull' / 'log.txt'
        rows = beats(path, args.settle)
        print(f'== {path}')
        for scene in sorted({r['scene'] for r in rows}):
            group = [r for r in rows if r['scene'] == scene]
            states = sorted({r['state'] for r in group}, key=lambda x: (x != 'a', x))
            for state in states:
                chosen = [r for r in group if r['state'] == state]
                print(f'  {scene} {state:>2}: {summary(chosen)}')
            # neighbouring windows: the mean of each window, then b minus the mean of the a windows on either side
            windows = []
            for r in group:
                if not windows or windows[-1][0] != r['window']:
                    windows.append([r['window'], r['state'], []])
                windows[-1][2].append(r['fps'])
            for state in states:
                if state == 'a':
                    continue
                deltas = []
                for i, (_, kind, values) in enumerate(windows):
                    if kind != state:
                        continue
                    around = [statistics.mean(w[2]) for w in windows[max(0, i - 1):i + 2] if w[1] == 'a']
                    if around:
                        deltas.append(statistics.mean(values) - statistics.mean(around))
                if deltas:
                    print(f'  {scene} {state} - a over {len(deltas)} neighbouring windows: median {statistics.median(deltas):+.1f} fps, '
                          f'range {min(deltas):+.1f} to {max(deltas):+.1f}')


if __name__ == '__main__':
    sys.exit(main())
