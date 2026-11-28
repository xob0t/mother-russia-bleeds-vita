"""The PS Vita texture rule: the memory-budget agent's tools/budget (rules.py, sheet.py; docs/memory.md) applied to
the export.

Per texture: sheet.texture_info's facts (rules.TextureInfo) -> rules.vita_texture_settings -> if the plan transforms
the image, sheet.transform_texture (pixel art reduced to one texel per art pixel and repacked, painted art halved,
padded to power-of-two sides for DXT) -> sheet.apply_settings (the PSP2 override) on the .meta.

The art-scale test behind TextureInfo takes ~20 minutes for all 4,080 images, so its facts are cached in
work/budget-texinfo.json (budget-texinfo-v<N>.json from CACHE_VERSION 2 on) by the image's size and date and the
.meta's hash. A miss is seeded from the budget agent's work/budget/artscale.json, the main checkout's, when its entry
has the image's size, else sheet.texture_info runs. Transformed
images are cached in work/budget-textures by the same key and the plan. At most 2 worker processes, at below-normal
priority (the PC is shared).
"""

import ctypes
import hashlib
import json
import os
import re
import sys
from concurrent.futures import ProcessPoolExecutor
from dataclasses import asdict, replace
from pathlib import Path

from PIL import Image

from . import game_sprites, progress
from .common import GAME, TOOLS, WORK, expect, game_data, log, walk

sys.path.insert(0, str(TOOLS / 'budget'))
import rules  # noqa: E402
import sheet  # noqa: E402

# Of INFO_CACHE: raise it when sheet.texture_info's facts change. One file per version, so trees on different
# versions (work/ is shared by the main checkout and its worktrees, docs/workflow.md) don't wipe each other's
# ~20 minutes of facts; version 1 keeps the file name it had before.
CACHE_VERSION = 1
INFO_CACHE = WORK / ('budget-texinfo.json' if CACHE_VERSION == 1 else f'budget-texinfo-v{CACHE_VERSION}.json')
# The main checkout's (WORK): a worktree's own artscan.py output (its LOCAL_WORK) never seeds the shared INFO_CACHE.
ARTSCALE = WORK / 'budget' / 'artscale.json'
TRANSFORMED = WORK / 'budget-textures'
WORKERS = 2
# Of TRANSFORMED's images: raise it when sheet.transform_texture's output changes. work/ is shared by the main
# checkout and its worktrees (docs/workflow.md), and the cache is keyed by the image and the plan, not by the code,
# so another tree's transform would otherwise be reused. Version 1 keeps the names the cache had before.
TRANSFORM_VERSION = 2  # 2: rect edges with a float tolerance (sheet.EDGE)
# Of the halved (painted) textures only: from 3 on, each sprite of a sheet is cut out on its own (sheet._per_sprite).
# 4: in place at the whole sheet's size / 2, always padded to a power of two. 7: repacked in 4-texel blocks with a
# gutter whenever that gives a smaller power of two, each sprite at its in-place phase within its blocks
# (sheet.block_pack; 5 and 6 were first tries)
PAINTED_VERSION = 7
# The game's sprite geometry the export loses (game_sprites.py), cached by the game's files and the export.
GAME_SPRITES = WORK / 'game-sprites.json'


def below_normal():
    if sys.platform == 'win32':
        kernel32 = ctypes.windll.kernel32
        kernel32.SetPriorityClass(kernel32.GetCurrentProcess(), 0x4000)  # BELOW_NORMAL_PRIORITY_CLASS


def geometry_key(entry):
    """The game's sprite geometry of a texture, for its transformed image's cache key ('' if the export's)."""
    return '' if entry is None else ' geometry ' + json.dumps(entry, sort_keys=True)


def fit_max_size(plan, size):
    """The plan for the transformed image as written: maxTextureSize at least its larger side, and vita_size and
    vita_bytes from its size (the rule's figures are estimates, an upper bound for the repacked pixel art).

    vita_texture_settings sets maxTextureSize from its estimate of the transformed size, but sheet.transform_texture
    keeps a pixel-art sheet in place when that is no bigger in power-of-two area than the packing the estimate
    assumed (Batte: 244x14 in place, 128x32 packed). The importer then scaled the image down again to the smaller
    maxTextureSize, and with it every sprite's rect and pixelsPerUnit (Batte 1/8 instead of 1/4, Rat_Course 1/12.8),
    rounding rects and blurring the art. The max size is raised for 21 textures; in master's build the audit found
    the sprites of 19 of them moved, up to 23 source pixels (tools/pipeline/sprite_audit.py, docs/memory.md).
    Returns None for an image above VITA_MAX_TEXTURE, which the importer would still scale."""
    if max(size) > rules.VITA_MAX_TEXTURE:
        return None
    max_size = max(plan.max_size, rules.pot(max(size)))
    vita = rules.texture_bytes(size[0], size[1], plan.vita_format)
    return replace(plan, max_size=max_size, vita_size=tuple(size), vita_bytes=vita)


def is_halved(plan):
    return plan.prescale > 1 and 'pixel art' not in plan.reason


def transformed_target(path, key, plan, geometry_entry, painted_version=None):
    """The cached transformed image of a texture (its .meta beside it): keyed by the image, the plan, the transform's
    versions and the game's geometry. painted_version: another PAINTED_VERSION's image (repacktest.py compares)."""
    version = f' v{TRANSFORM_VERSION}' if TRANSFORM_VERSION > 1 else ''
    if is_halved(plan):
        version += f' painted v{painted_version or PAINTED_VERSION}'
    elif plan.reason.startswith('full resolution'):  # rules.FULL_RES: cut a sprite at a time, as the halved art
        version += f' full v{PAINTED_VERSION}'
    plan_key = f'{key} {plan.prescale} {plan.offset} {plan.canvas} {plan.reason}{version}{geometry_key(geometry_entry)}'
    return TRANSFORMED / f'{path}.{hashlib.sha256(plan_key.encode()).hexdigest()[:16]}.png'


def key_of(image: Path, meta_text: str):
    stat = image.stat()
    return f'{stat.st_size} {stat.st_mtime_ns} {hashlib.sha256(meta_text.encode()).hexdigest()[:16]}'


def info_from_artscale(path: str, image: Path, meta: str, entry):
    """TextureInfo's fields as texture_info would give them, from artscan's [k, ox, oy, share, w, h, sprites]; the
    alpha check (opaque) still reads the image."""
    import numpy as np
    from PIL import Image

    Image.MAX_IMAGE_PIXELS = None
    with Image.open(image) as im:
        width, height = im.size
        rgba = np.asarray(im.convert('RGBA'))
    k, ox, oy, _share, w, h, sprites = entry
    if (w, h) != (width, height):
        return None
    mode = int(re.search(r'^  spriteMode: (\d+)$', meta, re.M)[1])
    rects = [tuple(float(m[i]) for i in (2, 4, 6, 8)) for m in sheet.RECT_BLOCK.finditer(meta)] if mode == 2 else []
    if rects:
        k = min([k, *(s[4] for s in sprites)]) if sprites else k
    elif mode == 0:
        k = 1
    return dict(
        width=width, height=height,
        shipped_format=int(re.search(r'^  textureFormat: (-?\d+)$', meta, re.M)[1]),
        sprites=len(rects) or (1 if mode == 1 else 0),
        readable=bool(re.search(r'^  isReadable: 1$', meta, re.M)),
        mipmaps=bool(re.search(r'^    enableMipMap: 1$', meta, re.M)),
        opaque=bool((rgba[..., 3] == 255).all()),
        art_k=k, art_offset=list(rules.bottom_up_offset(k, ox, oy, height)) if k > 1 else [0, 0],
        sprite_sizes=[[w, h] for _, _, w, h in rects] or ([[width, height]] if mode == 1 else None),
    )


def info_job(job):
    """One cache miss: (path, image, meta text, artscale entry or None) -> (path, fields)."""
    path, image, meta, entry = job
    fields = info_from_artscale(path, image, meta, entry) if entry else None
    if fields is None:
        from PIL import Image

        Image.MAX_IMAGE_PIXELS = None
        with Image.open(image) as im:
            info = sheet.texture_info(path, im, meta, set())
        fields = {k: v for k, v in asdict(info).items() if k not in ('path', 'direct_use')}
    return path, fields


def transform_job(job):
    image, meta, plan, name, target = job
    from PIL import Image

    Image.MAX_IMAGE_PIXELS = None
    with Image.open(image) as im:
        out, new_meta = sheet.transform_texture(im, meta, plan, name)
    target.parent.mkdir(parents=True, exist_ok=True)
    out.save(target, compress_level=1)
    target.with_name(target.name + '.meta').write_text(new_meta, encoding='utf-8')
    return target


def pool():
    return ProcessPoolExecutor(WORKERS, initializer=below_normal)


def texture_overlay(exported: Path, game: Path = GAME, plans: dict | None = None):
    """{project path: bytes or cached image} for every texture's PNG and .meta. plans, if given, gets
    {path: (export image, .meta with the game's geometry, cache key, TextureInfo, plan)} (repacktest.py)."""
    assets = exported / 'Assets'
    direct = rules.direct_texture_guids(assets)
    try:
        cache = json.loads(INFO_CACHE.read_text(encoding='utf-8'))
        cache = cache['textures'] if cache.get('version') == CACHE_VERSION else {}
    except (OSError, ValueError):
        cache = {}
    try:
        artscale = json.loads(ARTSCALE.read_text(encoding='utf-8'))['textures']
    except (OSError, ValueError, KeyError):
        artscale = {}
    geometry, report = game_sprites.load(game_data(game), exported, GAME_SPRITES)
    if report['unmatched']:
        log(f"Sprites: {len(report['unmatched'])} of the export's textures not matched to the game's: "
            f"{report['unmatched'][:5]}")
    textures, misses, fixed = [], [], 0
    for relative, stat in walk(assets).items():
        if stat is None or relative.suffix != '.meta' or relative.with_suffix('').suffix.lower() != '.png':
            continue
        meta = (assets / relative).read_text(encoding='utf-8')
        if 'TextureImporter:' not in meta:
            continue
        image = assets / relative.with_suffix('')
        path = relative.with_suffix('').as_posix()
        key = key_of(image, meta)  # of the export's .meta: the facts don't depend on the pivot
        if cache.get(path, {}).get('key') != key:
            misses.append((path, image, meta, artscale.get(path)))
        if path in geometry:  # the game's pivot (and rect), which the export lost (game_sprites.py)
            with Image.open(image) as im:
                size = im.size
            meta = game_sprites.apply(meta, geometry[path], size, image.name[: -len('.png')])
            fixed += 1
        textures.append((path, image, meta, key))
    if misses:
        with progress.step('Texture facts (art scale, alpha)', total=len(misses), eta=True) as step, pool() as workers:
            keys = {path: key for path, _, _, key in textures}
            for path, fields in workers.map(info_job, misses, chunksize=4):
                cache[path] = {'key': keys[path], **fields}
                step.advance()
        INFO_CACHE.write_text(json.dumps({'version': CACHE_VERSION, 'textures': cache}), encoding='utf-8')
    overlay, jobs, counts, vita_bytes = {}, [], {}, 0
    for path, image, meta, key in textures:
        fields = {k: v for k, v in cache[path].items() if k != 'key'}
        fields['art_offset'] = tuple(fields['art_offset'])
        if fields.get('sprite_sizes'):
            fields['sprite_sizes'] = [tuple(s) for s in fields['sprite_sizes']]
        guid = re.search(r'^guid: ([0-9a-f]{32})$', meta, re.M)[1]
        info = rules.TextureInfo(path=path, direct_use=guid in direct, **fields)
        plan = rules.vita_texture_settings(info)
        if plans is not None:
            plans[path] = (image, meta, key, info, plan)
        counts[plan.vita_format] = counts.get(plan.vita_format, 0) + 1
        vita_bytes += plan.vita_bytes
        relative = Path('Assets') / path
        if plan.transforms_image:
            counts['transformed'] = counts.get('transformed', 0) + 1
            target = transformed_target(path, key, plan, geometry.get(path))
            if not (target.exists() and target.with_name(target.name + '.meta').exists()):
                jobs.append((image, meta, plan, Path(path).stem, target))
            overlay[relative] = target
            overlay[relative.with_name(relative.name + '.meta')] = (target, plan)
        else:
            overlay[relative.with_name(relative.name + '.meta')] = sheet.apply_settings(meta, plan).encode('utf-8')
    if jobs:
        with progress.step('Transforming textures (budget rules)', total=len(jobs), eta=True) as step, pool() as workers:
            for _ in workers.map(transform_job, jobs, chunksize=4):
                step.advance()
    fitted, too_big, npot = [], [], []
    for relative, value in list(overlay.items()):
        if isinstance(value, tuple):  # the transformed .meta, with the PSP2 override
            target, plan = value
            meta = target.with_name(target.name + '.meta').read_text(encoding='utf-8')
            with Image.open(target) as im:
                size = im.size
            fit = fit_max_size(plan, size)
            if fit is None:
                too_big.append(f'{relative.stem} {size[0]}x{size[1]}')
                fit = plan
            if fit.max_size != plan.max_size:
                fitted.append(relative.stem)
            if fit.vita_format.startswith('DXT') and not (rules.is_pot(size[0]) and rules.is_pot(size[1])):
                npot.append(f'{relative.stem} {size[0]}x{size[1]}')
            vita_bytes += fit.vita_bytes - plan.vita_bytes
            overlay[relative] = sheet.apply_settings(meta, fit).encode('utf-8')
    if too_big or npot:  # the importer would scale these, or write them uncompressed at 4-8 times the memory
        sys.exit(f'Transformed textures the importer would change: above {rules.VITA_MAX_TEXTURE}: {too_big}; '
                 f'meant for DXT but not power-of-two: {npot}')
    expect(len(textures), 3900, 'textures given PS Vita import settings')
    expect(fixed, 290, "textures given the game's sprite geometry (game_sprites.py)")
    log(f"Sprites: the game's geometry for {fixed} textures ({report['pivots']} single-sprite pivots, "
        f"{report['rects']} rects, {report['sheet pivots']} sheet pivots); maxTextureSize raised to the image for "
        f'{len(fitted)} transformed textures')
    log(f'Textures: {len(textures)} by the budget rules: {counts}; {vita_bytes / 2**20:.0f} MB on the Vita if all were '
        f'loaded ({len(misses)} facts and {len(jobs)} images computed this run)')
    return overlay
