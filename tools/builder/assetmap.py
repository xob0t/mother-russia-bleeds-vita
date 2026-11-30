"""Which exported asset each of the game's objects became: the game's Texture2D and AudioClip objects -> the files
AssetRipper wrote (Assets/.../<name>.png, .wav, .ogg) and the project stage then transformed.

AssetRipper names an asset after its m_Name, and same-named assets <name>_0, <name>_1, ... . A name and size (a
clip's name and length) that only one file has decides; the rest are told apart by their pixels (a texture's
decoded image against the export's PNG) or by their samples' length. The answer is cached in
work/builder/assetmap.json by the game's files and the export's stamp (the rip stage's mrb-rip.txt).

    uv run tools/builder/assetmap.py     # build the map, print what didn't match
"""

from __future__ import annotations

import hashlib
import json
import re
import sys
from collections import defaultdict
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import paths
from pipeline.common import RIP

from builder import objects
from builder.gamedata import GameData

CACHE = paths.WORK / 'builder' / 'assetmap.json'
VERSION = 5
SUFFIX = re.compile(r'^(.*)_\d+$')
IMAGE = ('.png',)
AUDIO = ('.wav', '.ogg', '.mp3', '.aif', '.aiff')


UNSAFE = re.compile(r'[,\/:*?"<>|]')


def safe(name):
    """An asset name as AssetRipper writes it in a file name."""
    return UNSAFE.sub('_', name)


def stem_base(stem):
    m = SUFFIX.match(stem)
    return m[1] if m else None


def exported_files(assets: Path, suffixes):
    """{name: [relative path]} of the export's files with these suffixes, under their own name and, for a _N name,
    the name without it too."""
    out = defaultdict(list)
    for p in assets.rglob('*'):
        if p.suffix.lower() in suffixes and p.is_file():
            rel = p.relative_to(assets.parent).as_posix()
            out[p.stem].append(rel)
            base = stem_base(p.stem)
            if base:
                out[base].append(rel)
    return out


def png_size(path: Path):
    with path.open('rb') as f:
        head = f.read(24)
    return int.from_bytes(head[16:20], 'big'), int.from_bytes(head[20:24], 'big')


def decode(game: GameData, file, tex):
    """The game texture's image, top row first (as the PNG)."""
    from UnityPy.enums import BuildTarget
    from UnityPy.export.Texture2DConverter import parse_image_data

    data = game.image_data(file, tex)
    return parse_image_data(
        data, tex['m_Width'], tex['m_Height'], tex['m_TextureFormat'], (5, 3, 6, 0), BuildTarget.StandaloneWindows64
    ).convert('RGBA')


def same_pixels(image, png: Path, tolerance=6.0):
    import numpy as np
    from PIL import Image

    Image.MAX_IMAGE_PIXELS = None
    with Image.open(png) as im:
        mine = np.asarray(im.convert('RGBA'), dtype=np.int16)
    theirs = np.asarray(image, dtype=np.int16)
    if mine.shape != theirs.shape:
        return float('inf')
    return float(np.abs(mine - theirs).mean())


def cache_key(game: GameData, exported: Path):
    h = hashlib.sha256(f'v{VERSION}\n'.encode())
    h.update(game.stamp().encode())
    stamp = exported.parent / 'mrb-rip.txt'
    h.update(stamp.read_bytes() if stamp.exists() else b'no stamp')
    return h.hexdigest()[:24]


def build_map(game: GameData, exported: Path, step=None):
    assets = exported / 'Assets'
    images = exported_files(assets, IMAGE)
    textures = {}  # 'file:pathID' -> project-relative path
    unmatched = []
    by_pixels = 0
    candidates_used = defaultdict(set)
    items = list(game.objects_of(28))
    if step:
        step.update(0, total=len(items))
    groups = defaultdict(list)
    for file, o in items:
        t = objects.read(28, o.data)
        groups[t['m_Name']].append((file, o, t))
    for name, members in groups.items():
        files = sorted(set(images.get(safe(name), [])))
        sized = defaultdict(list)
        for rel in files:
            sized[png_size(exported / rel)].append(rel)
        for file, o, t in members:
            if step:
                step.advance()
            key = f'{file}:{o.path_id}'
            cands = [
                r
                for r in sized.get((t['m_Width'], t['m_Height']), [])
                if Path(r).stem == safe(name) or stem_base(Path(r).stem) == safe(name)
            ]
            if len(cands) == 1 and len(members) == 1:
                textures[key] = cands[0]
                continue
            if not cands:
                unmatched.append((key, name, t['m_Width'], t['m_Height']))
                continue
            try:
                image = decode(game, file, t)
            except Exception as error:
                unmatched.append((key, name, f'decode: {error}'))
                continue
            scored = sorted((same_pixels(image, exported / r), r) for r in cands)
            free = [(s, r) for s, r in scored if r not in candidates_used[name]]
            best = (free or scored)[0]
            if best[0] > 6.0:
                unmatched.append((key, name, f'closest {best[1]} differs by {best[0]:.1f}'))
                continue
            by_pixels += 1
            candidates_used[name].add(best[1])
            textures[key] = best[1]
    clips, clips_unmatched = {}, []
    sounds = exported_files(assets, AUDIO)
    for file, o in game.objects_of(83):
        c = objects.read(83, o.data)
        cands = sorted(set(sounds.get(safe(c['m_Name']), [])))
        cands = [r for r in cands if Path(r).stem == safe(c['m_Name'])] or cands
        if len(cands) == 1:
            clips[f'{file}:{o.path_id}'] = cands[0]
        else:
            clips_unmatched.append((f'{file}:{o.path_id}', c['m_Name'], len(cands)))
    return {
        'textures': textures,
        'unmatched textures': unmatched,
        'by pixels': by_pixels,
        'clips': clips,
        'unmatched clips': clips_unmatched,
    }


def load(game: GameData, exported: Path = RIP / 'ExportedProject', step=None):
    key = cache_key(game, exported)
    try:
        cached = json.loads(CACHE.read_text(encoding='utf-8'))
        if cached.get('key') == key:
            return cached['map']
    except (OSError, ValueError):
        pass
    result = build_map(game, exported, step)
    CACHE.parent.mkdir(parents=True, exist_ok=True)
    CACHE.write_text(json.dumps({'key': key, 'map': result}, indent=0), encoding='utf-8')
    return result


def main():
    from pipeline import progress

    game = GameData()
    with progress.step('Matching the game textures to the export') as step:
        result = load(game, step=step)
    print(
        f'{len(result["textures"])} textures matched ({result["by pixels"]} by their pixels), '
        f'{len(result["unmatched textures"])} not matched'
    )
    for u in result['unmatched textures']:
        print('  ', u)
    print(f'{len(result["clips"])} clips matched, {len(result["unmatched clips"])} not')
    for u in result['unmatched clips']:
        print('  ', u)


if __name__ == '__main__':
    main()
