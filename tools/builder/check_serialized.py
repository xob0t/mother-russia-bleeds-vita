"""Check that serialized.py reads and writes the game's data files (and a build's) byte for byte.

uv run tools/builder/check_serialized.py [<Data folder>...]
"""

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from pipeline.common import GAME, game_data

from builder.serialized import SerializedFile

SKIP = ('.resS', '.resource', '.txt', '.dat', '.xml', '.suprx', '.dll', '.exe')


def data_files(folder: Path):
    for path in sorted(folder.rglob('*')):
        if path.is_file() and not path.name.endswith(SKIP) and 'Managed' not in path.parts:
            yield path


def main():
    folders = [Path(a) for a in sys.argv[1:]] or [game_data(GAME)]
    bad = 0
    for folder in folders:
        count = 0
        for path in data_files(folder):
            data = path.read_bytes()
            if data[8:12] != b'\0\0\0\x0f':
                continue
            sf = SerializedFile.read(path, data)
            meta_end = 20 + len(sf.metadata().bytes())
            again = sf.write_bytes()
            count += 1
            if again != data:
                bad += 1
                first = next(
                    (i for i, (a, b) in enumerate(zip(again, data, strict=False)) if a != b), min(len(again), len(data))
                )
                print(
                    f'DIFFERS {path}: {len(again)} vs {len(data)} bytes, first at {first}; data offset '
                    f'{sf.layout["data_offset"]}, metadata ends past {meta_end}'
                )
        print(f'{folder}: {count} files read and written again')
    sys.exit(1 if bad else 0)


if __name__ == '__main__':
    main()
