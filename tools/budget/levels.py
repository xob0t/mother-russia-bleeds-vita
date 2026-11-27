"""Memory budget per scene: what each scene holds in memory, as shipped and on the PS Vita under tools/budget/rules.py.

uv run tools/budget/levels.py [--game DIR] [--quarter-fx]

Writes work/budget/levels.csv (one row per scene, plus the persistent set) and work/budget/textures.csv (every
texture under the proposed rule), and prints a summary. Read-only on the game folder. Needs
work/budget/artscale.json (tools/budget/artscan.py, from the AssetRipper export) for the pixel-art scale; without
it every texture counts as painted.

What a scene holds:
- its level file and its own sharedassetsN (Unity puts an asset in the sharedassets file of the first scene in
  build order that uses it, so all of sharedassetsN is used by scene N);
- the assets its PreloadData (in sharedassetsN) lists in other files: earlier sharedassets, resources.assets;
- the persistent set, loaded at start-up and kept: GameManager instantiates Resources/GlobalObject and keeps it
  (DontDestroyOnLoad), Toolbox the Soundbank (1,097 of the game's clips, in sharedassets0), and every level
  PlayerUI, BloodEmitter, GroundImpact, Bodies/*. Their closure follows MonoBehaviour fields by a raw PPtr scan
  (no type trees), so it may count a few objects too many;
- the Loading scene, which loads the level additively and merges with it (every scene but Menu and Loading).
Not counted: what the game loads later by name (Resources.Load of the Colorful LUTs, a few KB each), managed heap,
code, render targets.
"""

from __future__ import annotations

import argparse
import collections
import csv
import json
import re
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

# gamedata also puts tools/ on the path, for paths.py.
import gamedata as g  # noqa: E402
import paths
import rules  # noqa: E402

MB = 2**20
PERSISTENT_RESOURCES = (
    'globalobject', 'soundbank', 'playerui', 'bloodemitter', 'traduction', 'groundimpact',
    'bodies/handprefab', 'bodies/legprefab', 'bodies/bodyprefab', 'misc/ditherpattern',
)
LOADING_SCENE = 48
ARTSCALE = paths.local_or_shared('budget', 'artscale.json')  # this worktree's artscan output, else the main's

# What one scene's assets (textures + audio in memory + other objects) may take on the console, MB.
# Derived in docs/memory.md from the empty player measured in Vita3K and the sibling ports' heaps.
BUDGET_MB = 250


def art_scales(ix: g.Index) -> dict:
    """index key -> (k, bottom-up offset), matching the export's PNGs by name and size."""
    if not ARTSCALE.is_file():
        print(f'no {ARTSCALE}: run tools/budget/artscan.py; counting every texture as painted', file=sys.stderr)
        return {}
    scanned = json.loads(ARTSCALE.read_text())['textures']
    by_name = collections.defaultdict(list)
    for rel, (k, ox, oy, _share, w, h, sprites) in scanned.items():
        if not rel.startswith(('Texture2D/', 'Resources/')):
            continue
        stem = Path(rel).stem
        if sprites:  # a sheet: the smallest of its sprites' scales (each sprite on its own grid, sheet.py)
            k = min(s[4] for s in sprites)
        sizes = [(sp[2], sp[3]) for sp in sprites] or None
        entry = (k, rules.bottom_up_offset(k, ox, oy, h) if k > 1 else (0, 0), sizes)
        by_name[(stem, w, h)].append(entry)
        base = re.sub(r'_\d+$', '', stem)
        if base != stem:
            by_name[(base, w, h)].append(entry)
    out = {}
    for key, t in ix.textures.items():
        found = by_name.get((t.name, t.width, t.height))
        if found:
            # several exports of one name and size: the smallest scale, to be safe
            out[key] = min(found, key=lambda e: e[0])
    return out


def texture_infos(ix: g.Index) -> dict:
    """rules.TextureInfo for every texture, from the index. Direct use (as a whole texture): a material's, or a
    MonoBehaviour field's by the raw scan; a sprite texture a MonoBehaviour seems to point at is not counted (the
    scan guesses); the pipeline decides from the project's YAML (rules.direct_texture_guids)."""
    sprites = collections.Counter(s.texture for s in ix.sprites.values() if s.texture)
    direct = {t for ts in ix.material_textures.values() for t in ts}
    for key in ix.mono_candidates:
        direct.update(r for r in g.mono_references(ix, key) if r in ix.textures and not sprites.get(r))
    resource_paths = {}
    for path, refs in ix.resources.items():
        for r in refs:
            resource_paths[r] = 'Resources/' + path
    scales = art_scales(ix)
    infos = {}
    for key, t in ix.textures.items():
        k, offset, sizes = scales.get(key, (1, (0, 0), None))
        infos[key] = rules.TextureInfo(
            path=resource_paths.get(key, f'{key[0]}/{t.name}'),
            width=t.width, height=t.height, shipped_format=t.format, sprites=sprites.get(key, 0),
            direct_use=key in direct, readable=t.readable, mipmaps=t.mips > 1, art_k=k, art_offset=offset,
            sprite_sizes=sizes,
        )
    return infos


def scene_sets(ix: g.Index) -> dict[int, set]:
    by_file = collections.defaultdict(set)
    for key in ix.objects:
        by_file[key[0]].add(key)
    return {
        scene: by_file[f'level{scene}'] | by_file[f'sharedassets{scene}.assets'] | set(ix.preload.get(scene, ()))
        for scene in range(len(ix.scene_names))
    }


def persistent_set(ix: g.Index) -> set:
    return g.closure(ix, [r for p in PERSISTENT_RESOURCES for r in ix.resources.get(p, ())])


STORY = {
    '0-1': 'prologue arena (fight club)', '1-Intro': 'chapter 1 intro (cutscene)', '1-3': 'chapter 1 boss',
    '2-3': 'chapter 2 bosses', '3-4': 'chapter 3 boss (pool)', '4-4': 'chapter 4 boss (train)',
    '5-5': 'chapter 5 boss (butcher)', '6-3': 'chapter 6 boss (tyrant)', '7-3': 'chapter 7 arena + boss',
    '7-4': 'chapter 7 ending (cutscene)', '8-5': 'chapter 8 Nekro room', '8-6': 'ending (cutscene)',
}


def scene_kind(name: str) -> str:
    if name.startswith('Level '):
        part = name.split(' ', 1)[1]
        return STORY.get(part, f'chapter {part.split("-")[0]} stage {part.split("-")[1]}')
    if name.startswith('Survival'):
        return f'survival arena {name.split()[1]}'
    return {'Menu': 'main menu', 'Tutorial': 'tutorial', 'EndScore': 'score screen (additive)',
            'Credits': 'credits', 'Loading': 'loading screen (stays, merged)'}.get(name, name)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--game', type=Path)
    ap.add_argument('--quarter-fx', action='store_true', help='rules.QUARTER_SIZE sheets at quarter size')
    args = ap.parse_args()
    ix = g.load_index(args.game)
    infos = texture_infos(ix)
    tex = {p: {k: rules.vita_texture_settings(i, p, args.quarter_fx) for k, i in infos.items()}
           for p in rules.POLICIES}
    clip_vita = {
        k: rules.vita_audio_settings(rules.ClipInfo(c.name, c.length, c.channels, c.frequency))
        for k, c in ix.clips.items()
    }
    sets = scene_sets(ix)
    persistent = persistent_set(ix)
    loading = sets[LOADING_SCENE]

    def pcm(c):
        return c.length * c.frequency * c.channels * 2

    def measure(objs):
        texs = [k for k in objs if k in ix.textures]
        clips = [k for k in objs if k in ix.clips]
        in_mem = [k for k in clips if clip_vita[k].load_type != rules.STREAMING]
        row = {
            'textures': len(texs),
            'sprites': sum(1 for k in objs if k in ix.sprites),
            'tex_pc_mb': sum(ix.textures[k].size for k in texs) / MB,
        }
        for p in rules.POLICIES:
            row[f'tex_{p}_mb'] = sum(tex[p][k].vita_bytes for k in texs) / MB
        row['tex_art_uncompressed_mb'] = sum(
            tex['art'][k].vita_bytes for k in texs if not tex['art'][k].vita_format.startswith('DXT')) / MB
        row |= {
            'clips': len(clips),
            'audio_pcm_mb': sum(pcm(ix.clips[k]) for k in clips) / MB,
            # as the PC game has them: decompress-on-load as PCM, compressed in memory as their data, streams 0
            'audio_pc_mb': sum(pcm(c) if c.load_type == 0 else c.size if c.load_type == 1 else 0
                               for c in (ix.clips[k] for k in clips)) / MB,
            'audio_vita_mb': sum(clip_vita[k].vita_bytes for k in in_mem) / MB,
            'streamed': len(clips) - len(in_mem),
            'other_mb': sum(ix.objects[k][1] for k in objs
                            if k in ix.objects and k not in ix.textures and k not in ix.clips) / MB,
        }
        row['total_mb'] = row['tex_art_mb'] + row['audio_vita_mb'] + row['other_mb']
        return row

    rows = [{'scene': '-', 'name': 'persistent', 'kind': 'GlobalObject, Soundbank, PlayerUI, ...', 'music': '',
             **measure(persistent)}]
    for scene, name in enumerate(ix.scene_names):
        objs = sets[scene] | persistent | (loading if scene not in (0, LOADING_SCENE) else set())
        music = sorted((ix.clips[k] for k in sets[scene] if k in ix.clips and k not in persistent
                        and ix.clips[k].length >= rules.STREAM_SECONDS), key=lambda c: -c.length)
        rows.append({'scene': scene, 'name': name, 'kind': scene_kind(name),
                     'music': '; '.join(c.name for c in music[:2]), **measure(objs)})

    out = g.WORK / ('levels-quarter-fx.csv' if args.quarter_fx else 'levels.csv')
    with out.open('w', newline='', encoding='utf-8') as f:
        w = csv.DictWriter(f, fieldnames=list(rows[0]))
        w.writeheader()
        for r in rows:
            w.writerow({k: round(v, 1) if isinstance(v, float) else v for k, v in r.items()})
    with (g.WORK / 'textures.csv').open('w', newline='', encoding='utf-8') as f:
        w = csv.writer(f)
        w.writerow(['file', 'path_id', 'name', 'width', 'height', 'pc_format', 'pc_mb', 'sprites', 'direct_use',
                    'art_k', 'prescale', 'canvas', 'vita_w', 'vita_h', 'vita_format', 'max_size', 'vita_mb',
                    'reason'])
        for k, t in sorted(ix.textures.items(), key=lambda kv: -kv[1].size):
            v, i = tex['art'][k], infos[k]
            w.writerow([k[0], k[1], t.name, t.width, t.height, t.format, round(t.size / MB, 3), i.sprites,
                        int(i.direct_use), i.art_k, v.prescale, 'x'.join(map(str, v.canvas)) if v.canvas else '',
                        *v.vita_size, v.vita_format, v.max_size, round(v.vita_bytes / MB, 3), v.reason])

    print(f'budget: {BUDGET_MB} MB of assets a scene (docs/memory.md). Texture MB: PC as shipped, then the Vita '
          'under each policy (art = proposed). Audio MB: PC (decompressed on load), Vita (HEVAG in memory).')
    print(f'{"#":>2} {"scene":<13} {"kind":<28} {"tex":>4} {"PC":>6} {"art":>6} {"artdxt":>6} {"hlfdxt":>6} '
          f'{"hlfnpt":>6} {"audPC":>6} {"audV":>5} {"str":>3} {"other":>5} {"total":>6}')
    for r in rows:
        flag = ' OVER' if r['total_mb'] > BUDGET_MB else ''
        print(f'{r["scene"]!s:>2} {r["name"][:13]:<13} {r["kind"][:28]:<28} {r["textures"]:>4} '
              f'{r["tex_pc_mb"]:>6.1f} {r["tex_art_mb"]:>6.1f} {r["tex_art-dxt_mb"]:>6.1f} '
              f'{r["tex_half-dxt_mb"]:>6.1f} {r["tex_half-npot_mb"]:>6.1f} {r["audio_pc_mb"]:>6.1f} '
              f'{r["audio_vita_mb"]:>5.1f} {r["streamed"]:>3} {r["other_mb"]:>5.1f} {r["total_mb"]:>6.1f}{flag}')
    levels = rows[1:]
    worst = max(levels, key=lambda r: r['total_mb'])
    print(f'\nworst: {worst["name"]} {worst["total_mb"]:.1f} MB; over budget: '
          f'{sum(r["total_mb"] > BUDGET_MB for r in levels)} scenes. Written {out}')
    art = tex['art']
    print('textures on the Vita (art):', dict(collections.Counter(v.vita_format for v in art.values())))
    print('by rule:', dict(collections.Counter(re.sub(r'^\dx', 'kx', v.reason) for v in art.values())))
    for p in rules.POLICIES:
        print(f'  all textures under {p}: {sum(v.vita_bytes for v in tex[p].values()) / MB:.0f} MB '
              f'(PC {sum(t.size for t in ix.textures.values()) / MB:.0f} MB)')


if __name__ == '__main__':
    main()
