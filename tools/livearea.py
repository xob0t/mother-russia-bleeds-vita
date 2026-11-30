"""PS Vita LiveArea and boot art for the VPK, composed from the game's own menu textures.

    uv run tools/livearea.py [--force]

Unity's PC Hosted PS Vita build ships placeholders in sce_sys: the Unity logo on dark blue (icon0, pic0,
the LiveArea gate) and a plain dark blue LiveArea background. These replace them. The textures are read
with UnityPy from the installed game (read-only; MRB_GAME, as the pipeline, else the Steam folder), all
from sharedassets0.assets, the main menu scene:

  Fond                        1920x1080  the menus' red background with its vignette
  Logo_Titre                  1193x706   the title logo: the hammer, sickle and syringe, MOTHER RUSSIA BLEEDS
  Logo_Coin                   313x148    the emblem alone (the menus' corner logo)
  Cover_Story                 1394x498   the Story mode cover: the skull among the red tentacles
  Background_Level_7_TheArena 1920x1080  the level select's picture of the arena (bear's head, sickles)

Writes to work/livearea/ (no game files go into git):

  icon0.png     128x128   bubble: the emblem on the red background
  pic0.png      960x544   shown while the app starts: the title logo on the red background, as the
                          game's title screen
  bg0.png       840x500   LiveArea background: the arena
  gate.png      280x158   LiveArea start gate: the Steam library logo (MOTHER RUSSIA BLEEDS in black and red) on
                          transparency, so bg0's arena shows around it
  preview/      the four images plus the bubble and a mock-up of the LiveArea screen, to look at

The gate's logo is Steam's library art for the game (appcache/librarycache/361300/logo.png in the Steam folder,
a 640x360 RGBA logo with a transparent background; MRB_STEAM_LOGO overrides the path), read-only like the rest.

All are 8-bit indexed, as huntdown-vita's and the-drifter-vita's: the installer rejects a truecolor pic0
(promote error 0x8010113D), icon0 must not have an alpha channel, and the LiveArea bitmaps stay well under
their 1 MB (uncompressed) budget. Only the gate has transparency (a palette with alpha, tRNS). The outputs are
remade when this script, the game's sharedassets0 files or the Steam logo change (their sizes and dates). package_vpk.py puts them in
the VPK in place of Unity's (ARTWORK).
"""

import argparse
import hashlib
import json
import os
import shutil
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

sys.path.insert(0, str(Path(__file__).resolve().parent))
import paths

OUT = paths.WORK / 'livearea'
PREVIEW = OUT / 'preview'
GAME = paths.find_game()[0] or paths.STEAM_GAME  # MRB_GAME, Steam's install, else GOG's
STEAM_APP = '361300'
STEAM_LOGO = Path(os.environ.get('MRB_STEAM_LOGO') or paths.STEAM_GAME.parents[2] / 'appcache' / 'librarycache' / STEAM_APP / 'logo.png')
ASSETS = 'sharedassets0.assets'  # the main menu scene's assets; its textures' pixels are in the .resS
TEXTURES = ['Fond', 'Logo_Titre', 'Logo_Coin', 'Cover_Story', 'Background_Level_7_TheArena']
FILES = ['icon0.png', 'pic0.png', 'bg0.png', 'gate.png']
TRANSPARENT = {'gate.png'}  # the only one with an alpha palette
PALETTE_COLORS = 256  # 8-bit indexed

# The LiveArea screen (style a1), for the mock-up: bg0's place on the 960x544 screen, the gate's in bg0.
BG_ORIGIN = (60, 30)
GATE_IN_BG = (280, 151)


def log(message):
    print(f'[livearea] {message}', flush=True)


def data_folder():
    data = next((paths.game_player(GAME) or GAME).glob('*_Data'), None)
    if data is None:
        raise RuntimeError(f'no <name>_Data folder in {GAME} (set MRB_GAME)')
    return data


def source_files():
    data = data_folder()
    return [path for path in (data / ASSETS, data / (ASSETS + '.resS'), STEAM_LOGO) if path.exists()]


def stamp():
    """Key of the outputs: this script, and the names, sizes and dates of the game files read."""
    digest = hashlib.sha256(Path(__file__).read_bytes())
    for path in source_files():
        stat = path.stat()
        digest.update(f'{path.name} {stat.st_size} {stat.st_mtime_ns}\n'.encode())
    return digest.hexdigest()


def load_textures():
    """{name: RGBA image} of TEXTURES, read from the game's ASSETS."""
    import UnityPy

    env = UnityPy.load(str(data_folder() / ASSETS))
    found = {}
    for obj in env.objects:
        if obj.type.name != 'Texture2D':
            continue
        texture = obj.read()
        if texture.m_Name in TEXTURES:
            if texture.m_Name in found:
                raise RuntimeError(f'two textures named {texture.m_Name} in {ASSETS}')
            found[texture.m_Name] = texture.image.convert('RGBA')
    missing = [name for name in TEXTURES if name not in found]
    if missing:
        raise RuntimeError(f'textures not found in {ASSETS}: {", ".join(missing)}')
    if not STEAM_LOGO.exists():
        raise RuntimeError(f'no Steam library logo at {STEAM_LOGO} (set MRB_STEAM_LOGO)')
    found['steam_logo'] = Image.open(STEAM_LOGO).convert('RGBA')
    return found


def cover(image: Image.Image, size, box=None):
    """image (or its box) scaled to fill size, centred, the overflow cut off."""
    if box:
        image = image.crop(box)
    width, height = size
    scale = max(width / image.width, height / image.height)
    scaled = image.resize((round(image.width * scale), round(image.height * scale)), Image.LANCZOS)
    left, top = (scaled.width - width) // 2, (scaled.height - height) // 2
    return scaled.crop((left, top, left + width, top + height))


def on_background(background: Image.Image, logo: Image.Image, height, centre=None):
    """background with the logo (cut to what isn't transparent) scaled to height, centred (or at centre)."""
    out = background.convert('RGBA')
    logo = logo.crop(logo.getbbox())
    logo = logo.resize((round(logo.width * height / logo.height), height), Image.LANCZOS)
    cx, cy = centre or (out.width / 2, out.height / 2)
    out.alpha_composite(logo, (round(cx - logo.width / 2), round(cy - logo.height / 2)))
    return out.convert('RGB')


def fitted(logo: Image.Image, size, margin, below=0):
    """The logo (cut to what isn't transparent) scaled to fit size less margin on each side and the bottom
    `below` rows, centred in what is left, on a transparent image of size."""
    logo = logo.crop(logo.getchannel('A').getbbox())
    width, height = size[0], size[1] - below
    scale = min((width - 2 * margin) / logo.width, (height - 2 * margin) / logo.height)
    logo = logo.resize((round(logo.width * scale), round(logo.height * scale)), Image.LANCZOS)
    out = Image.new('RGBA', size, (0, 0, 0, 0))
    out.alpha_composite(logo, ((width - logo.width) // 2, (height - logo.height) // 2))
    return out


def indexed(image: Image.Image, alpha=False):
    if alpha:
        # A palette with alpha (tRNS); fully transparent texels share one entry.
        seen = image.getchannel('A').point(lambda a: 255 if a else 0)
        clean = Image.composite(image, Image.new('RGBA', image.size, (0, 0, 0, 0)), seen)
        return clean.quantize(PALETTE_COLORS, method=Image.Quantize.FASTOCTREE, dither=Image.Dither.NONE)
    return image.convert('RGB').quantize(PALETTE_COLORS, method=Image.Quantize.MEDIANCUT, dither=Image.Dither.NONE)


def compose(textures):
    red = textures['Fond']  # 1920x1080, the vignette's darkest at the edges
    logo = textures['Logo_Titre']
    emblem = textures['Logo_Coin']
    # The gate: Steam's logo alone on transparency, as large as fits above the bottom fifth, where the LiveArea
    # writes "Start" over the gate.
    # The bubble: the middle of the red background, the emblem's sickle and syringe without the stars,
    # which would sit under the round mask's edge.
    sickle = emblem.crop((60, 0, 253, 148))
    return {
        'icon0.png': on_background(cover(red, (128, 128), (690, 270, 1230, 810)), sickle, 92, (66, 64)),
        'pic0.png': on_background(cover(red, (960, 544)), logo, 353),
        'bg0.png': cover(textures['Background_Level_7_TheArena'], (840, 500)),
        'gate.png': fitted(textures['steam_logo'], (280, 158), 8, 30),
    }


def bubble(icon: Image.Image, diameter):
    """The icon at a diameter and the round mask the home screen shows it in."""
    scale = 4  # supersampled edge
    mask = Image.new('L', (diameter * scale,) * 2, 0)
    ImageDraw.Draw(mask).ellipse((0, 0, diameter * scale - 1, diameter * scale - 1), fill=255)
    mask = mask.resize((diameter, diameter), Image.LANCZOS)
    method = Image.LANCZOS if diameter < icon.width else Image.NEAREST
    return icon.convert('RGB').resize((diameter, diameter), method), mask


def mockup(images):
    """An approximation of the LiveArea screen with the final (indexed) images."""
    screen = Image.new('RGB', (960, 544), (24, 24, 32))
    screen.paste(images['bg0.png'].convert('RGB'), BG_ORIGIN)
    draw = ImageDraw.Draw(screen)
    draw.rectangle((0, 0, 959, BG_ORIGIN[1] - 1), fill=(8, 8, 12))
    icon, mask = bubble(images['icon0.png'], 76)
    screen.paste(icon, (480 - 38, BG_ORIGIN[1] + 8), mask)
    draw.ellipse((480 - 39, BG_ORIGIN[1] + 7, 480 + 38, BG_ORIGIN[1] + 84), outline=(240, 240, 240), width=2)
    title_font = ImageFont.load_default(20)
    for offset, colour in (((2, 2), (0, 0, 0)), ((0, 0), (250, 250, 250))):
        xy = (BG_ORIGIN[0] + 12 + offset[0], BG_ORIGIN[1] + 12 + offset[1])
        draw.text(xy, 'Mother Russia Bleeds', fill=colour, font=title_font)
    gx, gy = BG_ORIGIN[0] + GATE_IN_BG[0], BG_ORIGIN[1] + GATE_IN_BG[1]
    gate = images['gate.png'].convert('RGBA')
    screen.paste(gate, (gx, gy), gate)
    draw.rectangle((gx - 3, gy - 3, gx + 282, gy + 160), outline=(245, 245, 245), width=3)
    label = ImageFont.load_default(18)
    width = draw.textlength('Start', font=label)
    for offset, colour in (((1, 1), (0, 0, 0)), ((0, 0), (255, 255, 255))):
        draw.text((gx + 140 - width / 2 + offset[0], gy + 132 + offset[1]), 'Start', fill=colour, font=label)
    return screen


def previews(images):
    PREVIEW.mkdir(parents=True, exist_ok=True)
    for name in FILES:
        shutil.copyfile(OUT / name, PREVIEW / name)
    sheet = Image.new('RGB', (128 + 256 + 40, 296), (24, 24, 32))
    icon, mask = bubble(images['icon0.png'], 128)
    sheet.paste(icon, (10, 84), mask)
    big, mask = bubble(images['icon0.png'], 256)
    sheet.paste(big, (158, 20), mask)
    sheet.save(PREVIEW / 'bubble.png')
    mockup(images).save(PREVIEW / 'livearea-mockup.png')


def generate(force=False):
    """The artwork folder, made if missing or out of date."""
    key = stamp()
    marker = OUT / 'stamp.txt'
    if not force and marker.exists() and marker.read_text().strip() == key and all((OUT / f).exists() for f in FILES):
        return OUT
    OUT.mkdir(parents=True, exist_ok=True)
    marker.unlink(missing_ok=True)
    final = {}
    for name, image in compose(load_textures()).items():
        final[name] = indexed(image, alpha=name in TRANSPARENT)
        part = OUT / (name + '.part')
        final[name].save(part, format='PNG', optimize=True)
        part.replace(OUT / name)
    sizes = {name: [*final[name].size, (OUT / name).stat().st_size] for name in FILES}
    (OUT / 'sizes.json').write_text(json.dumps(sizes, indent=1))
    previews(final)
    marker.write_text(key + '\n')
    log(f'LiveArea art in {OUT} (previews in {PREVIEW})')
    return OUT


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--force', action='store_true', help='compose again even if the images are up to date')
    generate(parser.parse_args().force)
    sys.exit(0)
