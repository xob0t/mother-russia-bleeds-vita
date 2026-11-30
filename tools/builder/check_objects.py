"""Check that objects.py reads and writes every object of the game's data files byte for byte, per class.

    uv run tools/builder/check_objects.py [<Data folder>] [--class <id>...]

MonoBehaviours (114) have no release tree of their own (their fields are the script's) and are skipped.
"""

import argparse
import collections
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from pipeline.common import GAME, game_data

from builder import objects
from builder.check_serialized import data_files
from builder.serialized import SerializedFile


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('folder', nargs='?', type=Path, default=None)
    parser.add_argument('--class', dest='classes', type=int, nargs='*')
    args = parser.parse_args()
    folder = args.folder or game_data(GAME)
    good, bad, seconds = collections.Counter(), collections.Counter(), collections.Counter()
    first_bad = {}
    for path in data_files(folder):
        data = path.read_bytes()
        if data[8:12] != b'\0\0\0\x0f':
            continue
        sf = SerializedFile.read(path, data)
        for o in sf.objects.values():
            if o.class_id == 114 or (args.classes and o.class_id not in args.classes):
                continue
            started = time.perf_counter()
            ok = objects.roundtrip(o.class_id, o.data)
            seconds[o.class_id] += time.perf_counter() - started
            (good if ok else bad)[o.class_id] += 1
            if not ok and o.class_id not in first_bad:
                first_bad[o.class_id] = (path.name, o.path_id)
    for cid in sorted(set(good) | set(bad)):
        print(f'{cid:5d} ok {good[cid]:6d} bad {bad[cid]:5d} {seconds[cid]:7.2f} s  {first_bad.get(cid, "")}')
    sys.exit(1 if bad else 0)


if __name__ == '__main__':
    main()
