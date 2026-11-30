"""The installed game's data files, which the builder starts from (read only).

    game = GameData()                          # MRB_GAME or Steam's folder
    game.files['level3']                       # a SerializedFile
    for name, obj in game.objects_of(28): ...  # every Texture2D, with its file's name
    game.image_data(name, texture_dict)        # a texture's pixels, inline or from its .resS
    game.resource(name, offset, size)          # bytes of a .resS / .resource
"""

from __future__ import annotations

import hashlib
import re
from functools import cached_property
from pathlib import Path

from pipeline.common import game_data

from builder.serialized import SerializedFile

SKIP = ('.resS', '.resource', '.txt', '.dll', '.exe', '.dat', '.xml')


def file_order(name: str):
    """globalgamemanagers, globalgamemanagers.assets, level0..N, resources.assets, sharedassets0..N, then the rest."""
    stem = name.split('.', maxsplit=1)[0]
    head = stem.rstrip('0123456789')
    number = int(stem[len(head) :] or -1)
    rank = {'globalgamemanagers': 0, 'level': 1, 'resources': 2, 'sharedassets': 3}.get(head, 4)
    return rank, head, number, name


class GameData:
    def __init__(self, game: Path | None = None):
        from pipeline import common

        self.folder = game_data(game or common.GAME)  # the pipeline's --game, MRB_GAME, Steam's, else GOG's
        self._resources = {}

    @cached_property
    def names(self):
        out = []
        for p in self.folder.rglob('*'):
            if not p.is_file() or p.name.endswith(SKIP) or 'Managed' in p.parts or 'Mono' in p.parts:
                continue
            if p.name == 'output_log.txt' or 'Plugins' in p.parts:
                continue
            with p.open('rb') as f:
                head = f.read(12)
            if head[8:12] == b'\0\0\0\x0f':
                out.append(p.relative_to(self.folder).as_posix())
        return sorted(out, key=file_order)

    @cached_property
    def files(self) -> dict[str, SerializedFile]:
        return {n: SerializedFile.read(self.folder / n) for n in self.names}

    def objects_of(self, class_id):
        for name, sf in self.files.items():
            for o in sf.objects.values():
                if o.class_id == class_id:
                    yield name, o

    def resource(self, file_name: str, offset: int, size: int) -> bytes:
        path = self.folder / file_name
        if file_name not in self._resources:
            self._resources[file_name] = path.read_bytes()
        return self._resources[file_name][offset : offset + size]

    def image_data(self, file: str, tex: dict) -> bytes:
        if tex['image data']:
            return bytes(tex['image data'])
        sd = tex['m_StreamData']
        folder = str(Path(file).parent).replace('\\', '/')
        name = sd['path'] if folder in ('', '.') else f'{folder}/{sd["path"]}'
        return self.resource(name, sd['offset'], sd['size'])

    def stamp(self):
        """The game's data files by name, size and date (output_log.txt left out: every PC run rewrites it)."""
        h = hashlib.sha256()
        for p in sorted(self.folder.rglob('*')):
            if p.is_file() and p.name != 'output_log.txt' and not re.search(r'\.(dll|exe)$', p.name):
                s = p.stat()
                h.update(f'{p.relative_to(self.folder).as_posix()} {s.st_size} {s.st_mtime_ns}\n'.encode())
        return h.hexdigest()
