"""PS Vita LiveArea and boot art for Mother Russia Bleeds, loaded by vitakit.downgrade.livearea ([livearea] module).

Composes icon0.png, pic0.png, and bg0.png from the game's own sharedassets0.assets textures, and gate.png from
Steam's public CDN logo (so GOG installs without a local Steam client get the same gate art).
"""

import common
from PIL import Image
from vitakit.downgrade import livearea as kit_livearea

ASSETS = 'sharedassets0.assets'
TEXTURES = ('Fond', 'Logo_Titre', 'Logo_Coin', 'Background_Level_7_TheArena')
PALETTE_COLORS = 256

SOURCES = {
    'logo.png': (
        'https://cdn.akamai.steamstatic.com/steam/apps/361300/logo.png',
        'c3a7a3cac9ae01c2ce86644b9fd47020225026e5bc8e4a18d850bd1997524e27',
    ),
}


def inputs():
    data = common.mrb_game_data(common.default_game())
    return [path for path in (data / ASSETS, data / (ASSETS + '.resS')) if path.exists()]


def _load_game_textures():
    import UnityPy

    data = common.mrb_game_data(common.default_game())
    env = UnityPy.load(str(data / ASSETS))
    found = {}
    for obj in env.objects:
        if obj.type.name != 'Texture2D':
            continue
        texture = obj.read()
        if texture.m_Name in TEXTURES:
            found[texture.m_Name] = texture.image.convert('RGBA')
    missing = [name for name in TEXTURES if name not in found]
    if missing:
        raise RuntimeError(f'textures not found in {ASSETS}: {", ".join(missing)}')
    return found


def _on_background(background: Image.Image, logo: Image.Image, height: int, centre=None):
    out = background.convert('RGBA')
    logo = logo.crop(logo.getbbox())
    logo = logo.resize((round(logo.width * height / logo.height), height), Image.LANCZOS)
    cx, cy = centre or (out.width / 2, out.height / 2)
    out.alpha_composite(logo, (round(cx - logo.width / 2), round(cy - logo.height / 2)))
    return out.convert('RGB')


def _fitted(logo: Image.Image, size, margin: int, below: int = 0):
    logo = logo.crop(logo.getchannel('A').getbbox())
    width, height = size[0], size[1] - below
    scale = min((width - 2 * margin) / logo.width, (height - 2 * margin) / logo.height)
    logo = logo.resize((round(logo.width * scale), round(logo.height * scale)), Image.LANCZOS)
    out = Image.new('RGBA', size, (0, 0, 0, 0))
    out.alpha_composite(logo, ((width - logo.width) // 2, (height - logo.height) // 2))
    return out


def _indexed(image: Image.Image, alpha: bool = False):
    if alpha:
        seen = image.getchannel('A').point(lambda a: 255 if a else 0)
        clean = Image.composite(image, Image.new('RGBA', image.size, (0, 0, 0, 0)), seen)
        return clean.quantize(PALETTE_COLORS, method=Image.Quantize.FASTOCTREE, dither=Image.Dither.NONE)
    return image.convert('RGB').quantize(PALETTE_COLORS, method=Image.Quantize.MEDIANCUT, dither=Image.Dither.NONE)


def compose(paths):
    textures = _load_game_textures()
    red = textures['Fond']
    sickle = textures['Logo_Coin'].crop((60, 0, 253, 148))
    steam_logo = Image.open(paths['logo.png']).convert('RGBA')
    return {
        'icon0.png': _indexed(
            _on_background(kit_livearea.cover(red, (128, 128), (690, 270, 1230, 810)), sickle, 92, (66, 64))
        ),
        'pic0.png': _indexed(_on_background(kit_livearea.cover(red, (960, 544)), textures['Logo_Titre'], 353)),
        'bg0.png': _indexed(kit_livearea.cover(textures['Background_Level_7_TheArena'], (840, 500))),
        'gate.png': _indexed(_fitted(steam_logo, (280, 158), 8, 30), alpha=True),
    }


if __name__ == '__main__':
    kit_livearea.main()
