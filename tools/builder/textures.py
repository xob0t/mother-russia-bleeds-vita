"""Import a texture the way Unity 5.3.6p5's TextureImporter does for the PS Vita, from the project stage's image and
.meta (the budget rules' transform and PSP2 override, docs/memory.md). Adapted from huntdown-vita's builder.

What the editor's build shows (check_textures.py compares every texture with it):
- Format: the .meta's PSP2 override, else its default. Automatic truecolor (-3) is ARGB32 for an image with
  transparent texels, RGB24 otherwise. The PS Vita compresses only power-of-two textures: DXT5 on any other size
  falls back to ARGB32, DXT1 to RGB24, as does one with a side under 4 texels.
- Pixels are stored bottom row first, linear (not swizzled); ARGB32 as A, R, G, B bytes. With "alpha is
  transparency" the RGB of fully transparent texels is the nearest visible texel's (dilate()).
- Mipmaps (enableMipMap): Unity's box filter, each level from the one before, in gamma space (the project is gamma).
- Readable textures keep their pixels in the object; the others stream them from <file>.resS.
- m_LightmapFormat is 6 for sprites (textureType 8), 0 otherwise.
"""

from __future__ import annotations

import hashlib
from functools import cache
from pathlib import Path

import numpy as np
import paths
import yaml
from PIL import Image

ALPHA8, ARGB4444, RGB24, RGBA32, ARGB32, RGB565, DXT1, DXT5 = 1, 2, 3, 4, 5, 7, 10, 12
COMPRESSED_FALLBACK = {DXT1: RGB24, DXT5: ARGB32}
AUTOMATIC = {-1, -2, -3, -5}
SPRITE = 8
CACHE = paths.WORK / 'builder' / 'textures'
CACHE_VERSION = 1
FAR = 1 << 30
Loader = getattr(yaml, 'CSafeLoader', yaml.SafeLoader)


@cache
def importer(meta_path: Path):
    with open(meta_path, encoding='utf-8') as f:
        return yaml.load(f, Loader=Loader)['TextureImporter']


def platform(settings, target='PSP2'):
    for p in settings.get('buildTargetSettings') or []:
        if p.get('buildTarget') == target:
            return p
    return None


def is_pot(n):
    return n > 0 and n & (n - 1) == 0


def has_alpha(rgba):
    return bool((rgba[..., 3] < 255).any())


def texture_format(settings, width, height, alpha):
    override = platform(settings)
    fmt = int(override['textureFormat']) if override else int(settings.get('textureFormat', -1))
    if fmt in AUTOMATIC:
        default = int(settings.get('textureFormat', -1))
        if fmt == -3 or default in AUTOMATIC:
            fmt = ARGB32 if alpha else RGB24 if fmt == -3 else (DXT5 if alpha else DXT1)
        else:
            fmt = default
    if fmt in COMPRESSED_FALLBACK and not (is_pot(width) and is_pot(height) and min(width, height) >= 4):
        fmt = COMPRESSED_FALLBACK[fmt]
    return fmt


def max_size(settings):
    override = platform(settings)
    return int((override or {}).get('maxTextureSize') or settings.get('maxTextureSize', 2048))


def dilate(rgba):
    """Fill the RGB of fully transparent texels as "alpha is transparency" does: each takes the colour of the visible
    texel nearest to it in Manhattan distance, ties to the lowest row (rows are bottom-up), then the leftmost
    (huntdown-vita's, exact against Unity 2018.2's)."""
    visible = rgba[..., 3] != 0
    if visible.all() or not visible.any():
        return rgba
    h, w = visible.shape
    cols = np.arange(w)
    left = np.maximum.accumulate(np.where(visible, cols, -1), axis=1)
    right = np.minimum.accumulate(np.where(visible, cols, FAR)[:, ::-1], axis=1)[:, ::-1]
    to_left = np.where(left >= 0, cols - left, FAR)
    to_right = np.where(right < FAR, right - cols, FAR)
    use_left = to_left <= to_right
    distance = np.where(use_left, to_left, to_right)
    source_x = np.where(use_left, left, right)
    rows = np.broadcast_to(np.arange(h)[:, None], (h, w))

    def sweep(order, keep_tie):
        d, sy, sx = distance.copy(), rows.copy(), source_x.copy()
        for prev, y in order:
            carried = d[prev] + 1
            take = carried <= d[y] if keep_tie else carried < d[y]
            d[y] = np.where(take, carried, d[y])
            sy[y] = np.where(take, sy[prev], sy[y])
            sx[y] = np.where(take, sx[prev], sx[y])
        return d, sy, sx

    up_d, up_y, up_x = sweep([(y - 1, y) for y in range(1, h)], True)
    down_d, down_y, down_x = sweep([(y + 1, y) for y in range(h - 2, -1, -1)], False)
    use_up = up_d <= down_d
    source_y = np.where(use_up, up_y, down_y)
    source_x = np.where(use_up, up_x, down_x)
    out = rgba.copy()
    hidden = ~visible
    out[hidden, :3] = rgba[source_y[hidden], source_x[hidden], :3]
    return out


def mip_chain(rgba):
    """The image and its mip levels down to 1x1: a 2x2 box filter in gamma space, each level averaged from the
    unrounded one before (Unity keeps the chain in floats; rounding each level drifts), rounded to the nearest."""
    levels = [rgba]
    a = rgba.astype(np.float32)
    while max(a.shape[:2]) > 1:
        a = a[: max(1, a.shape[0] // 2 * 2), : max(1, a.shape[1] // 2 * 2)]  # an odd row or column drops out
        a = (a[0::2] + a[1::2]) / 2 if a.shape[0] > 1 else a
        a = (a[:, 0::2] + a[:, 1::2]) / 2 if a.shape[1] > 1 else a
        levels.append(np.floor(a + 0.5).astype(np.uint8))
    return levels


@cache
def _encoders():
    import quicktex
    from quicktex.s3tc import bc1, bc3

    encoders = {DXT1: bc1.BC1Encoder(18, bc1.BC1Encoder.ColorMode.FourColor), DXT5: bc3.BC3Encoder(5)}

    def encode(rgba, fmt):
        h, w = rgba.shape[:2]
        if w % 4 or h % 4:  # whole blocks: pad with the edge texels
            rgba = np.pad(rgba, ((0, -h % 4), (0, -w % 4), (0, 0)), mode='edge')
            h, w = rgba.shape[:2]
        return encoders[fmt].encode(quicktex.RawTexture.frombytes(np.ascontiguousarray(rgba).tobytes(), w, h)).tobytes()

    return encode


def encode_level(rgba, fmt):
    if fmt == ARGB32:
        return np.ascontiguousarray(rgba[..., [3, 0, 1, 2]]).tobytes()
    if fmt == RGBA32:
        return np.ascontiguousarray(rgba).tobytes()
    if fmt == RGB24:
        return np.ascontiguousarray(rgba[..., :3]).tobytes()
    if fmt == ALPHA8:
        return np.ascontiguousarray(rgba[..., 3]).tobytes()
    if fmt == ARGB4444:
        a = (rgba.astype(np.uint16) * 15 + 127) // 255
        v = (a[..., 3] << 12) | (a[..., 0] << 8) | (a[..., 1] << 4) | a[..., 2]
        return v.astype('<u2').tobytes()
    if fmt == RGB565:
        r = (rgba[..., 0].astype(np.uint16) * 31 + 127) // 255
        g = (rgba[..., 1].astype(np.uint16) * 63 + 127) // 255
        b = (rgba[..., 2].astype(np.uint16) * 31 + 127) // 255
        return ((r << 11) | (g << 5) | b).astype('<u2').tobytes()
    if fmt in (DXT1, DXT5):
        return _encoders()(rgba, fmt)
    raise NotImplementedError(f'texture format {fmt}')


def load_rgba(path: Path):
    """The image as RGBA, bottom row first."""
    Image.MAX_IMAGE_PIXELS = None
    with Image.open(path) as img:
        return np.ascontiguousarray(np.asarray(img.convert('RGBA'))[::-1])


def import_texture(image_path: Path, meta_path: Path):
    """(fields, image bytes) of the Texture2D the importer makes of image_path for the PS Vita: fields are the
    Texture2D's own (m_Width, m_Height, m_TextureFormat, m_MipCount, m_CompleteImageSize, m_IsReadable,
    m_TextureSettings, m_LightmapFormat), the bytes its pixels. Cached in work/builder/textures by the image, .meta
    and this module."""
    settings = importer(meta_path)
    key = hashlib.sha1(
        image_path.read_bytes() + meta_path.read_bytes() + f'v{CACHE_VERSION}'.encode() + _SOURCE
    ).hexdigest()
    cached = CACHE / f'{key}.npz'
    if cached.exists():
        with np.load(cached, allow_pickle=False) as z:
            fields = {k: int(z[k]) for k in z.files if k != 'data'}
            data = z['data'].tobytes()
        return _with_settings(fields, settings), data
    rgba = load_rgba(image_path)
    h, w = rgba.shape[:2]
    limit = max_size(settings)
    if max(w, h) > limit:  # the importer's downscale: the larger side to the limit, aspect kept
        scale = limit / max(w, h)
        w2, h2 = max(1, round(w * scale)), max(1, round(h * scale))
        rgba = np.asarray(Image.fromarray(rgba).resize((w2, h2), Image.Resampling.LANCZOS))
        h, w = rgba.shape[:2]
    fmt = texture_format(settings, w, h, has_alpha(rgba))
    if int(settings.get('alphaIsTransparency', 0)) and fmt in (ARGB32, RGBA32, ARGB4444, DXT5):
        rgba = dilate(rgba)
    # The Image type (textureType 0, the "Texture" preset) always has mipmaps; the others follow the .meta.
    mips = int(settings.get('textureType', 0)) == 0 or int(settings['mipmaps'].get('enableMipMap', 0))
    levels = mip_chain(rgba) if mips else [rgba]
    data = b''.join(encode_level(level, fmt) for level in levels)
    fields = {
        'm_Width': w,
        'm_Height': h,
        'm_TextureFormat': fmt,
        'm_MipCount': len(levels),
        'm_CompleteImageSize': len(data),
    }
    CACHE.mkdir(parents=True, exist_ok=True)
    tmp = cached.with_suffix('.tmp.npz')
    np.savez(tmp, data=np.frombuffer(data, np.uint8), **fields)
    tmp.replace(cached)
    return _with_settings(fields, settings), data


_SOURCE = hashlib.sha1(Path(__file__).read_bytes()).digest()


def _with_settings(fields, settings):
    t = settings.get('textureSettings') or {}
    filter_mode, aniso, wrap = int(t.get('filterMode', -1)), int(t.get('aniso', -1)), int(t.get('wrapMode', -1))
    return {
        **fields,
        'm_IsReadable': bool(int(settings.get('isReadable', 0))),
        'm_TextureSettings': {
            'm_FilterMode': 1 if filter_mode < 0 else filter_mode,
            'm_Aniso': 1 if aniso < 0 else aniso,
            'm_MipBias': float(t.get('mipBias', 0)),
            'm_WrapMode': max(wrap, 0),
        },
        'm_LightmapFormat': 6 if int(settings.get('textureType', 0)) == SPRITE else 0,
    }
