"""Compare the builder's sprites (the game's, moved onto the project's textures: sprites.py) with the editor's build.

uv run tools/builder/check_sprites.py <editor build's Media folder>
"""

import collections
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from pipeline.common import PROJECT, RIP

from builder import assetmap, objects, sprites, textures
from builder.check_serialized import data_files
from builder.gamedata import GameData
from builder.serialized import SerializedFile

FIELDS = ['m_Rect', 'm_Offset', 'm_Border', 'm_PixelsToUnits']
RD_FIELDS = ['textureRect', 'textureRectOffset', 'uvTransform']


def close(a, b, tol=0.02):
    if isinstance(a, dict):
        return all(close(a[k], b[k], tol) for k in a)
    return abs(a - b) <= tol * max(1, abs(b) * 0.001)


def reference_sprites(media: Path):
    out = collections.defaultdict(list)
    for path in data_files(media):
        data = path.read_bytes()
        if data[8:12] != b'\0\0\0\x0f':
            continue
        sf = SerializedFile.read(path, data)
        names = {o.path_id: objects.read(28, o.data)['m_Name'] for o in sf.by_class(28)}
        for o in sf.by_class(213):
            s = objects.read(213, o.data)
            t = s['m_RD']['texture']
            tex = names.get(t['m_PathID']) if t['m_FileID'] == 0 else None
            out[(tex, s['m_Name'])].append(s)
    return out


def main():
    media = Path(sys.argv[1])
    game = GameData()
    amap = assetmap.load(game)['textures']
    ref = reference_sprites(media)
    stats = collections.Counter()
    bad = collections.defaultdict(list)
    by_texture = collections.defaultdict(list)
    for file, o in game.objects_of(213):
        s = objects.read(213, o.data)
        t = s['m_RD']['texture']
        sf = game.files[file]
        tex_file = file if t['m_FileID'] == 0 else sf.file_name(t['m_FileID'])
        by_texture[(tex_file, t['m_PathID'])].append(s)
    for (tex_file, pid), group in by_texture.items():
        rel = amap.get(f'{tex_file}:{pid}')
        if rel is None:
            stats['texture not mapped'] += len(group)
            continue
        png = PROJECT / rel
        meta = Path(str(png) + '.meta')
        fields, _ = textures.import_texture(png, meta)
        alpha = textures.load_rgba(png)[..., 3]
        found = sprites.meta_sprites(meta, (fields['m_Width'], fields['m_Height']))
        if found is None:
            stats['not a sprite texture'] += len(group)
            continue
        entries, ppu, extrude = found
        rip_meta = Path(str(RIP / 'ExportedProject' / rel) + '.meta')
        rip = sprites.meta_sprites(rip_meta, (1, 1)) if rip_meta.exists() else None
        matched = sprites.match(group, entries, rip[0] if rip else None)
        stats['unmatched in .meta'] += len(group) - len(matched)
        for gi, entry in matched.items():
            mine = sprites.moved(group[gi], entry, ppu, extrude, alpha)
            theirs = ref.get((Path(rel).stem, entry['name']), [])
            if len(theirs) != 1:
                stats['no single reference'] += 1
                continue
            r = theirs[0]
            diff = [k for k in FIELDS if not close(mine[k], r[k])] + [
                k for k in RD_FIELDS if not close(mine['m_RD'][k], r['m_RD'][k])
            ]
            if diff:
                stats['differ'] += 1
                bad[tuple(diff)].append(
                    (
                        rel,
                        entry['name'],
                        {k: (mine.get(k, mine['m_RD'].get(k)), r.get(k, r['m_RD'].get(k))) for k in diff},
                    )
                )
            else:
                stats['same'] += 1
            same_mesh = len(mine['m_RD']['vertices']) == len(r['m_RD']['vertices'])
            stats['mesh same size' if same_mesh else 'mesh differs'] += 1
    for k, v in sorted(stats.items()):
        print(f'{v:6d} {k}')
    for k, v in bad.items():
        print(len(v), k)
        for e in v[:3]:
            print('   ', e)


if __name__ == '__main__':
    main()
