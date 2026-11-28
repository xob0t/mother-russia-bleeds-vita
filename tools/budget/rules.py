"""PS Vita import rules for the textures and audio clips, as the pipeline writes them into the .meta files.

art_scale(rgba array) -> (k, ox, oy, share)          run on each sprite texture's exported image
vita_texture_settings(TextureInfo) -> TextureSettings
vita_audio_settings(ClipInfo) -> AudioSettings

They take what the pipeline can read from the exported project (the .meta, the image, the clip's header, the
project's YAML references) and return the PSP2 override plus what the pipeline does to the source image first
(tools/budget/sheet.py transform_texture). vita_bytes is what the built texture or clip takes on the console, for
the budget (tools/budget/levels.py). docs/memory.md explains the rules.

Facts the rules rest on (probed with the 5.3.6p5 editor and its PS Vita module, work/budgettest):
- The PSP2 importer writes DXT1/DXT5 only for power-of-two textures; an NPOT one comes out ARGB32 (RGB24 for DXT1)
  whatever format is asked. The Vita can't sample NPOT block-compressed textures anyway (Unity's manual).
- Most of the game's sprites are pixel art drawn at a quarter of their texels: 4x4 blocks of one colour (art_scale).
  At 1/4 each art pixel is one texel, nothing is lost, and with Point filtering (3,975 of the 4,086 textures) it
  draws the same. On the Vita's 960x544 an art pixel is about 2x2 screen pixels.
- Unity's sprite rects count from the bottom-left. Scaling a sheet by 1/k scales its rects, borders, outlines and
  spritePixelsToUnits by 1/k, so every sprite keeps its size in the world; padding on the right and at the top
  moves nothing.
"""

from __future__ import annotations

import math
import re
from dataclasses import dataclass
from pathlib import Path

# TextureImporterFormat values (UnityEditor 5.3) used in the .meta's textureFormat.
AUTOMATIC_COMPRESSED = -1
AUTOMATIC_16BIT = -2
AUTOMATIC_TRUECOLOR = -3
ALPHA8 = 1
ARGB16 = 2  # ARGB 4444
RGB24 = 3
RGBA32 = 4
ARGB32 = 5
RGB16 = 7  # RGB 565
DXT1 = 10
DXT5 = 12
RGBA16 = 13  # RGBA 4444

VITA_MAX_TEXTURE = 4096
MIN_SIZE = 32  # the smallest maxTextureSize Unity offers
MIN_ART_K = 4  # pixel art scaled up at least this much is stored at one texel per art pixel
FULL_1X = 512  # 1x-art sprite textures up to this size on a side stay at full size (vita_texture_settings)

# Textures read as data (colour lookup tables, dither and gradient ramps): exact size and colours.
LOOKUP_DIRS = ('Resources/Instagram/', 'Resources/InstagramFast/', 'Resources/LoFiPalettes/', 'Resources/Misc/',
               'Resources/UI/')

# 1x art the owner wants at the PC game's own resolution although it is above FULL_1X (2026-11-28, once repacking the
# halved sheets had freed the memory): the wire fences and the blood. Exact stems. They keep their size and are
# compressed as 1x art up to FULL_1X is (rule 4); like the halved sheets, each sprite is cut out on whole texels and
# the sheet is repacked in DXT blocks when that gives a smaller power of two (sheet.py), else padded.
# Not listed: the fences and blood drawn as 4x or 2x art (Grillage01-03, 05, 06, Grillage_2, _3, Grillage07;
# TacheSang, the VomiSang sheets ...) are exact at 1/4 and 1/2 already, and the 1x ones up to FULL_1X
# (GouttePluieSang2, TitreSang_*) are at full size already.
FULL_RES = {'Grillage', 'Grillage_0', 'Grillage_1', 'Grillage04', 'Sang', 'SangLight', 'Sang_Impact'}

# Painted (not pixel art) sheets drawn big and briefly: explosions, fire, smoke, debris. Quarter size instead of
# half if a level needs it (vita_texture_settings quarter_fx, levels.py --quarter-fx). Names as in the game's data.
QUARTER_SIZE = {
    'Explosion', 'Explosion2', 'Molotov', 'TonneauxFeu', 'TasFlammes', 'TasDechets', 'ChuteDechets',
    'Table_Destruction', 'BossMachine1_Reflets', 'Anime_PluieVitres',
}


def pot(x: float) -> int:
    """The power of two at or above x."""
    return 1 << max(0, (math.ceil(x) - 1).bit_length())


def is_pot(x: int) -> bool:
    return x > 0 and x & (x - 1) == 0


# ------------------------------------------------------------------------------------------------ art scale

ART_TOLERANCE = 12  # per channel, max - min inside a block: the PC data's DXT noise
ART_UNIFORM = 0.98  # share of the drawn blocks that must be uniform


def art_scale(rgba) -> tuple[int, int, int, float]:
    """Pixel art scaled up by k: the largest k in (4, 2) whose k x k blocks, starting at column ox and row oy of the
    image (rows from the top, as PIL gives them), are uniform in ART_UNIFORM of the blocks with any alpha.
    Returns (k, ox, oy, share), or (1, 0, 0, share of 2x2 blocks) for painted art.
    TextureInfo.art_offset wants the offset from the bottom-left: bottom_up_offset()."""
    import numpy as np

    a = np.asarray(rgba)

    def share(k, ox, oy):
        b = a[oy:, ox:]
        h, w = (b.shape[0] // k) * k, (b.shape[1] // k) * k
        if h == 0 or w == 0:
            return 0.0
        blk = b[:h, :w].reshape(h // k, k, w // k, k, 4)
        drawn = blk[..., 3].max(axis=(1, 3)) > 8
        n = int(drawn.sum())
        if n == 0:
            return 0.0
        spread = blk.max(axis=(1, 3)).astype(np.int16) - blk.min(axis=(1, 3))
        uniform = (spread <= ART_TOLERANCE).all(axis=-1) & drawn
        return float(uniform.sum()) / n

    best2 = max((share(2, ox, oy), ox, oy) for oy in range(2) for ox in range(2))
    if best2[0] < ART_UNIFORM:
        return 1, 0, 0, best2[0]
    best4 = max((share(4, ox, oy), ox, oy) for oy in (best2[2], best2[2] + 2) for ox in (best2[1], best2[1] + 2))
    if best4[0] >= ART_UNIFORM:
        return 4, best4[1], best4[2], best4[0]
    return 2, best2[1], best2[2], best2[0]


def bottom_up_offset(k: int, ox: int, oy_top: int, height: int) -> tuple[int, int]:
    """art_scale's (ox, oy from the top) as (ox, oy from the bottom), Unity's sprite coordinates."""
    return ox % k, (height - oy_top) % k


# ------------------------------------------------------------------------------------------------ textures


@dataclass
class TextureInfo:
    """What the pipeline knows about a texture. `path` is relative to Assets/, with '/' separators."""

    path: str
    width: int  # the source image's size (the export's PNG)
    height: int
    shipped_format: int  # the export's textureFormat (TextureImporterFormat; the PC game's format)
    sprites: int = 0  # sprite count (spriteMode 1 counts 1; 0 for a plain texture)
    direct_use: bool = False  # referenced as a texture (fileID 2800000): material, RawImage, script field...
    readable: bool = False
    mipmaps: bool = False
    opaque: bool | None = None  # every alpha 255, if the pipeline checked the image; None if unknown
    art_k: int = 1  # art_scale's k
    art_offset: tuple[int, int] = (0, 0)  # bottom_up_offset() of art_scale's offset
    sprite_sizes: list | None = None  # the sprites' rect (width, height), for the packed size of a pixel-art sheet

    @property
    def name(self) -> str:
        return Path(self.path).stem


@dataclass
class TextureSettings:
    max_size: int  # PSP2 maxTextureSize
    format: int  # PSP2 textureFormat (TextureImporterFormat)
    prescale: int  # the pipeline divides the image by this first (1: leave it); sheet.transform_texture
    offset: tuple[int, int]  # the art grid's start from the bottom-left, for prescale
    canvas: tuple[int, int] | None  # after prescale, pad to this POT size (right and top); None: no padding
    npot_scale: int | None  # importer nPOTScale for a plain texture (1 ToNearest); None: leave it
    vita_size: tuple[int, int]  # the built texture's size
    vita_format: str  # 'DXT1', 'DXT5', 'ARGB32', 'RGB24'
    vita_bytes: int
    reason: str

    @property
    def transforms_image(self) -> bool:
        return self.prescale > 1 or self.canvas is not None

    def meta_entry(self) -> str:
        """The buildTargetSettings entry for the .meta (TextureImporter serializedVersion 2, as 5.3 writes it)."""
        return (
            f'  - buildTarget: PSP2\n    maxTextureSize: {self.max_size}\n    textureFormat: {self.format}\n'
            '    compressionQuality: 50\n    allowsAlphaSplitting: 0\n'
        )


def texture_bytes(width: int, height: int, fmt: str, mips: bool = False) -> int:
    """What the texture takes in the Vita player's memory. The 5.3 player allocates every texture at its
    power-of-two size: a 736x590 ARGB32 sprite sheet took 4.00 MB (1024x1024x4) of CDRAM, a 1024x576 RGB24 one
    3.00 MB (1024x1024x3), measured with Profiler.GetRuntimeMemorySize and the free CDRAM in Vita3K
    (tools/budget/budgettest.py, docs/memory.md). The file holds only width x height."""
    per = {'DXT1': 0.5, 'DXT5': 1, 'ARGB32': 4, 'RGBA32': 4, 'RGB24': 3, 'RGBA16': 2, 'RGB16': 2, 'Alpha8': 1}[fmt]
    total, w, h = 0, pot(width), pot(height)
    while True:
        if fmt.startswith('DXT'):
            total += max(1, math.ceil(w / 4)) * max(1, math.ceil(h / 4)) * int(per * 16)
        else:
            total += int(w * h * per)
        if not mips or (w == 1 and h == 1):
            return total
        w, h = max(1, w // 2), max(1, h // 2)


def imported_size(width: int, height: int, max_size: int) -> tuple[int, int]:
    """Unity's maxTextureSize: scale so the larger side fits, keeping the aspect (rounded)."""
    if max(width, height) <= max_size:
        return width, height
    scale = max_size / max(width, height)
    return max(1, round(width * scale)), max(1, round(height * scale))


def _nearest_pot(x: float) -> int:
    p = pot(x)
    return max(4, p if p - x <= x - p // 2 else p // 2)


# Policies for the sprite textures, compared in levels.py. 'art' is the proposed rule.
POLICIES = ('art', 'art-dxt', 'half-dxt', 'half-npot')


def vita_texture_settings(info: TextureInfo, policy: str = 'art', quarter_fx: bool = False) -> TextureSettings:
    """The PS Vita import settings for a texture.

    'art' (proposed): a sprite texture drawn as k x k pixel art is divided by k (lossless) and stays NPOT and
    uncompressed (ARGB32, RGB24 if opaque); a painted one is halved, padded to POT and DXT-compressed as the PC game
    had it. 'art-dxt': the pixel art is also padded and DXT-compressed (a quarter of the memory, with DXT's colour
    errors on one-texel art pixels). 'half-dxt': every sprite texture halved, padded, DXT. 'half-npot': halved by
    maxTextureSize and left NPOT, what the 5.3 importer gives the pipeline's current overrides (ARGB32).
    quarter_fx: the QUARTER_SIZE sheets at 1/4 instead of 1/2.
    """
    w, h = info.width, info.height
    opaque = info.shipped_format in (DXT1, RGB24) or info.opaque is True
    block, block_format = ('DXT1', DXT1) if opaque else ('DXT5', DXT5)
    true_name = 'RGB24' if opaque else 'ARGB32'

    # 1. Lookup tables and textures scripts read: as shipped, exact.
    if info.readable or info.path.lower().startswith(tuple(d.lower() for d in LOOKUP_DIRS)):
        size = min(VITA_MAX_TEXTURE, max(MIN_SIZE, pot(max(w, h))))
        if is_pot(w) and is_pot(h) and info.shipped_format in (DXT1, DXT5):
            fmt, name = info.shipped_format, 'DXT1' if info.shipped_format == DXT1 else 'DXT5'
        else:
            fmt, name = AUTOMATIC_TRUECOLOR, 'RGB24' if info.shipped_format == RGB24 else 'ARGB32'
        return TextureSettings(size, fmt, 1, (0, 0), None, None, (w, h), name,
                               texture_bytes(w, h, name, info.mipmaps), 'lookup/readable: as shipped')

    # 2. Used as a whole texture (materials, particles, RawImage): its UVs cover the image, so no padding and no
    #    pipeline scaling. POT: halved, compressed. A plain NPOT texture: the importer scales it to the nearest POT
    #    (UVs unchanged), halved, compressed. An NPOT sprite texture also used directly: halved, uncompressed.
    if info.direct_use:
        if is_pot(w) and is_pot(h):
            size = max(MIN_SIZE, min(VITA_MAX_TEXTURE, max(w, h) // 2))
            vw, vh = imported_size(w, h, size)
            return TextureSettings(size, block_format, 1, (0, 0), None, None, (vw, vh), block,
                                   texture_bytes(vw, vh, block, info.mipmaps), 'direct POT: 1/2, compressed')
        if info.sprites == 0:
            pw, ph = _nearest_pot(w / 2), _nearest_pot(h / 2)
            size = max(MIN_SIZE, max(pw, ph))
            return TextureSettings(size, block_format, 1, (0, 0), None, 1, (pw, ph), block,
                                   texture_bytes(pw, ph, block, info.mipmaps), 'direct NPOT: nearest POT, compressed')
        size = max(MIN_SIZE, min(VITA_MAX_TEXTURE, pot(max(w, h)) // 2))
        vw, vh = imported_size(w, h, size)
        return TextureSettings(size, AUTOMATIC_TRUECOLOR, 1, (0, 0), None, None, (vw, vh), true_name,
                               texture_bytes(vw, vh, true_name), 'direct NPOT sprite: 1/2, uncompressed')

    # 3. Sprites only.
    if policy == 'half-npot':
        size = max(MIN_SIZE, min(VITA_MAX_TEXTURE, pot(max(w, h)) // 2))
        vw, vh = imported_size(w, h, size)
        name = block if is_pot(w) and is_pot(h) else true_name
        return TextureSettings(size, block_format, 1, (0, 0), None, None, (vw, vh), name,
                               texture_bytes(vw, vh, name), 'half by maxTextureSize, NPOT stays uncompressed')
    # 2x pixel art goes the painted way: at 1/2 it is one texel per art pixel either way, and uncompressed would cost
    # 4-6 times DXT for no gain over the PC game, which had it as DXT at 2x.
    k = info.art_k if policy in ('art', 'art-dxt') and info.art_k >= MIN_ART_K else 1
    if max(w, h) <= 16:  # tiny ones (single pixels, dots): leave them
        k = 1
    if k > 1:
        # sheet.py cuts each sprite out on its own grid (widened by less than k texels) and repacks the sheet when
        # that gives a smaller power of two; this estimate is an upper bound of what it makes.
        sw, sh = -(-w // k) + 1, -(-h // k) + 1
        if info.sprite_sizes:
            import sheet

            _, (pw, ph) = sheet.best_pack([(math.ceil(a / k) + 1, math.ceil(b / k) + 1) for a, b in info.sprite_sizes])
            if pot(pw) * pot(ph) < pot(sw) * pot(sh):
                sw, sh = pw, ph
        if policy == 'art':
            size = max(MIN_SIZE, min(VITA_MAX_TEXTURE, pot(max(sw, sh))))
            return TextureSettings(size, AUTOMATIC_TRUECOLOR, k, info.art_offset, None, None, (sw, sh), true_name,
                                   texture_bytes(sw, sh, true_name), f'{k}x pixel art: 1/{k}, NPOT, uncompressed')
        cw, ch = max(4, pot(sw)), max(4, pot(sh))
        return TextureSettings(max(MIN_SIZE, max(cw, ch)), block_format, k, info.art_offset, (cw, ch), None, (cw, ch),
                               block, texture_bytes(cw, ch, block), f'{k}x pixel art: 1/{k}, padded to POT, compressed')
    prescale = 4 if quarter_fx and info.name in QUARTER_SIZE else 2
    if max(w, h) <= 16:
        prescale = 1
    # 1x art (one texel per pixel on the PC: art_scale found no 2x2 blocks) loses real pixels when halved, and the
    # smaller sprites show it most: the rats, thrown heads, small props. Up to FULL_1X on a side they keep their
    # size, as DXT like the PC game had them.
    if info.art_k == 1 and info.sprites and max(w, h) <= FULL_1X:
        prescale = 1
    full = info.art_k == 1 and bool(info.sprites) and info.name in FULL_RES  # the fences and blood, as the PC has them
    if full:
        prescale = 1
    sw, sh = -(-w // prescale), -(-h // prescale)
    if (prescale > 1 or full) and info.sprite_sizes and not info.mipmaps:
        # sheet.py repacks a halved sheet in 4-texel blocks when that gives a smaller power of two (each sprite cut
        # on the 2x2 grid, widened by at most a texel a side once halved, up to 3 texels into its first block); an
        # upper bound, like the pixel art's
        import sheet

        boxes = [(math.ceil(a / prescale) + 1, math.ceil(b / prescale) + 1) for a, b in info.sprite_sizes]
        packed = sheet.block_pack(boxes, [(sheet.BLOCK - 1, sheet.BLOCK - 1)] * len(boxes))
        if packed and pot(packed[1][0]) * pot(packed[1][1]) < pot(sw) * pot(sh):  # None: no packing fits
            sw, sh = packed[1]
    cw, ch = max(4, pot(sw)), max(4, pot(sh))
    size = max(MIN_SIZE, min(VITA_MAX_TEXTURE, max(cw, ch)))
    canvas = None if (cw, ch) == (sw, sh) else (cw, ch)
    reason = 'full resolution (FULL_RES), cut a sprite at a time' if full else f'1/{prescale}'
    return TextureSettings(size, block_format, prescale, (0, 0), canvas, None, (cw, ch), block,
                           texture_bytes(cw, ch, block), f'{reason}, padded to POT, compressed')


# ------------------------------------------------------------------------------------------------ audio

# AudioImporter values (5.3): loadType 0 DecompressOnLoad, 1 CompressedInMemory, 2 Streaming;
# compressionFormat (AudioCompressionFormat) 0 PCM, 1 Vorbis, 2 ADPCM, 3 MP3, 4 VAG, 5 HEVAG.
DECOMPRESS_ON_LOAD, COMPRESSED_IN_MEMORY, STREAMING = 0, 1, 2
PCM, VORBIS, ADPCM, MP3, VAG, HEVAG = 0, 1, 2, 3, 4, 5
PSP2_GROUP = 18  # BuildTargetGroup.PSP2, the key of platformSettingOverrides
STREAM_SECONDS = 30.0  # music and long ambiences
SFX_RATE = 32000  # sample rate of the clips kept in memory (sampleRateSetting 2, override)
STREAM_BUFFER = 64 * 1024  # FMOD's buffer per playing streamed clip, about


@dataclass
class ClipInfo:
    path: str
    seconds: float
    channels: int
    frequency: int


@dataclass
class AudioSettings:
    load_type: int
    compression: int
    quality: float  # ignored for HEVAG; kept for the .meta
    sample_rate: int | None  # sampleRateOverride with sampleRateSetting 2; None: preserve
    vita_bytes: int  # in memory once loaded (a streamed clip: its stream buffer while it plays)
    reason: str

    def meta_entry(self) -> str:
        """The platformSettingOverrides entry for the .meta (AudioImporter, 5.3)."""
        rate_setting, rate = (2, self.sample_rate) if self.sample_rate else (0, 44100)
        return (
            f'    {PSP2_GROUP}:\n      loadType: {self.load_type}\n      sampleRateSetting: {rate_setting}\n'
            f'      sampleRateOverride: {rate}\n      compressionFormat: {self.compression}\n'
            f'      quality: {self.quality}\n      conversionMode: 0\n'
        )


def hevag_bytes(seconds: float, channels: int, rate: int) -> int:
    """HEVAG: 16-byte frames of 28 samples per channel."""
    return math.ceil(seconds * rate / 28) * 16 * max(1, channels)


def vita_audio_settings(info: ClipInfo) -> AudioSettings:
    """HEVAG everywhere (the 5.3 Vita FMOD's hardware-decoded ADPCM; the importer encodes every PSP2 clip as HEVAG
    whatever is asked). STREAM_SECONDS or longer: streamed. Shorter: compressed in memory, at SFX_RATE at most."""
    if info.seconds >= STREAM_SECONDS:
        return AudioSettings(STREAMING, HEVAG, 1.0, None, STREAM_BUFFER, f'{STREAM_SECONDS:.0f} s or longer: streamed')
    rate = min(info.frequency, SFX_RATE) if info.frequency else SFX_RATE
    return AudioSettings(
        COMPRESSED_IN_MEMORY, HEVAG, 1.0, rate if rate != info.frequency else None,
        hevag_bytes(info.seconds, info.channels, rate), 'short: compressed in memory',
    )


# ------------------------------------------------------------------------------------------------ project scan

DIRECT_TEXTURE_REF = re.compile(r'fileID: 2800000, guid: ([0-9a-f]{32})')
YAML_SUFFIXES = ('.mat', '.prefab', '.unity', '.asset', '.anim', '.controller', '.overrideController', '.guiskin',
                 '.fontsettings', '.flare', '.physicsMaterial2D')


def direct_texture_guids(assets: Path) -> set[str]:
    """GUIDs of the textures the project uses as whole textures (a texture reference, fileID 2800000, not a
    sprite's 213xxxxx) anywhere in its YAML: materials, RawImages, script fields, fonts."""
    found: set[str] = set()
    for path in assets.rglob('*'):
        if path.suffix in YAML_SUFFIXES and path.is_file():
            found.update(DIRECT_TEXTURE_REF.findall(path.read_text(encoding='utf-8', errors='ignore')))
    return found
