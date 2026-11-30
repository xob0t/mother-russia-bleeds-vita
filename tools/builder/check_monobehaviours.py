"""Read every MonoBehaviour of the game through its script's type tree (monobehaviour.py) and check that it takes
exactly the object's bytes and writes them back the same.

    uv run tools/builder/check_monobehaviours.py [--class <name>...]
"""

import argparse
import collections
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from builder import monobehaviour, objects
from builder.gamedata import GameData


def script_of(game, file, o):
    base = objects.read(114, o.data[: base_length(o.data)], monobehaviour.release_tree(None))
    ref = base['m_Script']
    sf = game.files[file]
    target = file if ref['m_FileID'] == 0 else sf.file_name(ref['m_FileID'])
    target = next(
        (n for n in game.files if n.lower() == target.lower() or n.lower().endswith('/' + target.lower())), target
    )
    ms = game.files[target].objects.get(ref['m_PathID'])
    if ms is None:
        return None
    t = objects.read(115, ms.data)
    full = f'{t["m_Namespace"]}.{t["m_ClassName"]}' if t['m_Namespace'] else t['m_ClassName']
    return t['m_AssemblyName'], full


def base_length(data):
    # m_GameObject 12, m_Enabled 1 (+3), m_Script 12, m_Name (4 + n, aligned)
    n = int.from_bytes(data[28:32], 'little')
    return 32 + (n + 3) // 4 * 4


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--class', dest='classes', nargs='*')
    args = parser.parse_args()
    game = GameData()
    scripts = monobehaviour.Scripts(game.folder / 'Managed')
    items = []
    for file, o in game.objects_of(114):
        items.append((file, o, script_of(game, file, o)))
    scripts.load({s for _, _, s in items if s})
    stats, bad = collections.Counter(), collections.defaultdict(list)
    for file, o, s in items:
        if s is None:
            stats['no script'] += 1
            continue
        if args.classes and s[1] not in args.classes:
            continue
        try:
            tree = scripts.tree(*s)
            value = objects.read(114, o.data, tree)
            again = objects.write(114, value, tree)
            ok = again == o.data
        except Exception as error:
            ok, value = False, str(error)[:120]
        stats['ok' if ok else 'bad'] += 1
        if not ok:
            bad[s].append((file, o.path_id, len(o.data), value if isinstance(value, str) else ''))
    print(dict(stats))
    for s, v in sorted(bad.items(), key=lambda x: -len(x[1]))[:40]:
        print(len(v), s, v[:2])


if __name__ == '__main__':
    main()
