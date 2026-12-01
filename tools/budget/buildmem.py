"""Texture memory of PS Vita builds, read from their data: per data file and per scene, one build against another.

uv run tools/budget/buildmem.py <before: build dir or VPK> <after: build dir or VPK> [--game DIR] [--csv FILE]

Every Texture2D of a build counts at its power-of-two size and its format, as the player allocates it
(rules.texture_bytes, docs/memory.md). The data-file table sums each file's textures once.

A scene's textures are levels.py's set (its level and sharedassets files, its PreloadData, the persistent set and
the Loading scene, from the installed game's index), each matched to the build's texture of the same name: the
export names a game texture by its name (Foo, or Foo_0, Foo_1 ... when names repeat), and the build keeps the
export's names. A game texture with no build texture of its name counts at the rule's estimate (listed as
unmatched). The scene's total adds levels.py's audio and other objects, so `headroom` is what is left of its
BUDGET_MB (250 MB of assets a scene).

A VPK's data is unpacked once to work/sprite-audit/vpk/<name> (sprite_audit.py's place).
"""

from __future__ import annotations

import argparse
import collections
import csv
import json
import re
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE.parent))

import gamedata as g  # noqa: E402
import levels  # noqa: E402
import rules  # noqa: E402

MB = 2**20
# TextureFormat (UnityEngine 5.3) -> rules.texture_bytes's name
FORMATS = {1: 'Alpha8', 2: 'RGBA16', 3: 'RGB24', 4: 'RGBA32', 5: 'ARGB32', 7: 'RGB16', 10: 'DXT1', 12: 'DXT5',
           13: 'RGBA16'}


def media(target: Path) -> Path:
    if target.suffix.lower() == '.vpk':
        import zipfile

        out = Path(__file__).resolve().parents[2] / 'work' / 'budget' / 'vpk' / target.stem
        media_dir = out / 'Media'
        if not media_dir.is_dir():
            out.mkdir(parents=True, exist_ok=True)
            with zipfile.ZipFile(target) as archive:
                for info in archive.infolist():
                    if info.filename.startswith('Media/'):
                        archive.extract(info, out)
        return media_dir
    return target / 'Media' if (target / 'Media').is_dir() else target


def build_textures(data: Path):
    """{data file: [(name, width, height, format, mips, bytes)]} of a build's Media folder."""
    import UnityPy

    out = {}
    for name in g.data_files(data):
        env = UnityPy.load(str(data / name))
        rows = []
        for obj in env.objects:
            if obj.type.name != 'Texture2D':
                continue
            t = obj.read_typetree()
            fmt = FORMATS.get(t['m_TextureFormat'])
            if fmt is None:
                raise SystemExit(f'{name}: texture {t["m_Name"]} has format {t["m_TextureFormat"]}, not in FORMATS')
            rows.append((t['m_Name'], t['m_Width'], t['m_Height'], fmt, t['m_MipCount'],
                         rules.texture_bytes(t['m_Width'], t['m_Height'], fmt, t['m_MipCount'] > 1)))
        out[name] = rows
    return out


def by_name(files):
    names = collections.defaultdict(set)
    for rows in files.values():
        for name, *_, size in rows:
            names[name].add(size)
    return names


def export_names():
    """{(game name, width, height): [export stems]} from the texture facts cache (every exported PNG's size)."""
    downgrade = str(Path(__file__).resolve().parents[1] / 'downgrade')
    if downgrade not in sys.path:
        sys.path.insert(0, downgrade)
    import texture_rules as textures

    cache = json.loads(textures.INFO_CACHE.read_text(encoding='utf-8'))['textures']
    out = collections.defaultdict(list)
    for path, c in cache.items():
        stem = Path(path).stem
        out[(stem, c['width'], c['height'])].append(stem)
        base = re.sub(r'_\d+$', '', stem)
        if base != stem:
            out[(base, c['width'], c['height'])].append(stem)
    return out


def main():
    ap = argparse.ArgumentParser(description=__doc__.split('\n\n')[0])
    ap.add_argument('before', type=Path)
    ap.add_argument('after', type=Path)
    ap.add_argument('--game', type=Path)
    ap.add_argument('--csv', type=Path, help='write the per-scene table here')
    args = ap.parse_args()
    builds = {}
    for label, target in (('before', args.before), ('after', args.after)):
        builds[label] = build_textures(media(target))
        print(f'{label}: {target.name}, {sum(len(r) for r in builds[label].values())} textures')

    print('\nper data file (each texture once, at its power-of-two size), MB:')
    print(f'{"file":<28} {"textures":>8} {"before":>8} {"after":>8} {"freed":>7}')
    totals = [0, 0]
    for name in builds['before']:
        b = sum(r[-1] for r in builds['before'][name]) / MB
        a = sum(r[-1] for r in builds['after'].get(name, ())) / MB
        totals[0] += b
        totals[1] += a
        if b or a:
            print(f'{name:<28} {len(builds["after"].get(name, ())):>8} {b:>8.1f} {a:>8.1f} {b - a:>7.1f}')
    print(f'{"all":<28} {"":>8} {totals[0]:>8.1f} {totals[1]:>8.1f} {totals[0] - totals[1]:>7.1f}')

    ix = g.load_index(args.game)
    infos = levels.texture_infos(ix)
    estimate = {k: rules.vita_texture_settings(i).vita_bytes for k, i in infos.items()}
    stems = export_names()
    names = {label: by_name(files) for label, files in builds.items()}
    unmatched, ambiguous = set(), set()

    def size_of(label, key):
        t = ix.textures[key]
        found = set()
        for stem in stems.get((t.name, t.width, t.height), ()):
            found |= names[label].get(stem, set())
        if not found:
            unmatched.add(key)
            return estimate[key]
        if len(found) > 1:
            ambiguous.add(key)
        return max(found)

    clip_vita = {k: rules.vita_audio_settings(rules.ClipInfo(c.name, c.length, c.channels, c.frequency))
                 for k, c in ix.clips.items()}
    sets, persistent = levels.scene_sets(ix), levels.persistent_set(ix)
    loading = sets[levels.LOADING_SCENE]
    rows = []
    for scene, name in enumerate(ix.scene_names):
        objs = sets[scene] | persistent | (loading if scene not in (0, levels.LOADING_SCENE) else set())
        texs = [k for k in objs if k in ix.textures]
        audio = sum(clip_vita[k].vita_bytes for k in objs
                    if k in ix.clips and clip_vita[k].load_type != rules.STREAMING) / MB
        other = sum(ix.objects[k][1] for k in objs
                    if k in ix.objects and k not in ix.textures and k not in ix.clips) / MB
        before = sum(size_of('before', k) for k in texs) / MB
        after = sum(size_of('after', k) for k in texs) / MB
        total = after + audio + other
        rows.append({'scene': scene, 'name': name, 'textures': len(texs), 'before_mb': round(before, 1),
                     'after_mb': round(after, 1), 'freed_mb': round(before - after, 1), 'audio_mb': round(audio, 1),
                     'other_mb': round(other, 1), 'total_mb': round(total, 1),
                     'headroom_mb': round(levels.BUDGET_MB - total, 1)})
    print(f'\nper scene: textures as levels.py counts them, from the builds; total = textures after + audio + '
          f'other; headroom = {levels.BUDGET_MB} MB - total')
    print(f'{"#":>2} {"scene":<13} {"tex":>5} {"before":>7} {"after":>7} {"freed":>6} {"audio":>6} {"other":>6} '
          f'{"total":>6} {"headroom":>8}')
    for r in rows:
        print(f'{r["scene"]:>2} {r["name"]:<13} {r["textures"]:>5} {r["before_mb"]:>7.1f} {r["after_mb"]:>7.1f} '
              f'{r["freed_mb"]:>6.1f} {r["audio_mb"]:>6.1f} {r["other_mb"]:>6.1f} {r["total_mb"]:>6.1f} '
              f'{r["headroom_mb"]:>8.1f}')
    print(f'{len(unmatched)} game textures matched no build texture (counted at the rule estimate), '
          f'{len(ambiguous)} matched several of different size (counted at the largest)')
    if args.csv:
        with args.csv.open('w', newline='', encoding='utf-8') as f:
            w = csv.DictWriter(f, fieldnames=list(rows[0]))
            w.writeheader()
            w.writerows(rows)
        print(f'wrote {args.csv}')


if __name__ == '__main__':
    main()
