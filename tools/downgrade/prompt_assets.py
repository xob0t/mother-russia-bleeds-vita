"""PS Vita button prompt art, in the game's own glyph style, for the assembled project.

The game shows prompts from Iconbank's Sony set (its PS4 release's art). On the PS Vita every prompt asks Iconbank
for one of these keys (MrbCompat Prompts.ButtonName, tools/compat/Game.cs), and this module redraws the textures
behind them:

    Sony key             texture          PS4 art          PS Vita art
    L1 (Sample)          L1.png           L1 shoulder      L shoulder
    R1 (Dash)            R1.png           R1 shoulder      R shoulder
    L2 + (Life)          L2.png           L2 trigger       the console, left half of its screen lit (front touch)
    R2 + (Berserk)       R2.png           R2 trigger       the console, right half lit
    Options (Start)      Options.png      OPTIONS          START button
    Right Stick Button   R3_0.png         R3 stick         SELECT button
    (Select, the taunt)

Cross, Circle, Square, Triangle and the d-pad are the same on both. The art is drawn on the game's art grid (its
glyphs are pixel art at 4 texels per art pixel; the pipeline's texture rule keeps 1), with its palette: body
(43, 44, 43), light edge (96, 98, 101), black outline and shadows, white letters with a black shadow one art
pixel below. Each texture keeps its size, so the .meta (sprite rect, pivot, pixels per unit) stays valid.

The move list (Options > Controls; Menu and PauseMenu show EcranControls_PS4_<language>.png, 7 languages) has
the PS4 glyphs painted in: 5 R1 (dash), L1, L2, R2 (the syringe) and R3 (taunt). Each is found in the export's
original 1920x1080 image by template matching, cleared to the background around it, and the PS Vita glyph drawn
centered in its place, at the scale of the project's copy (the texture rule halves it into a 1024x1024 texture,
its sprite rect in the .meta).

    apply(project, exported)  redraw them in project/Assets/Texture2D (in place; run it again after each
                              sync of the project, which restores the textures)
"""

import io
import re
import sys
from pathlib import Path

import numpy as np
from PIL import Image

TEXTURES = Path('Assets') / 'Texture2D'

PALETTE = {
    '.': (0, 0, 0, 0),
    '#': (0, 0, 0, 255),
    'd': (43, 44, 43, 255),
    'g': (96, 98, 101, 255),
    'W': (255, 255, 255, 255),
    'k': (21, 22, 21, 255),
    'm': (71, 71, 74, 255),
}

# The game's letters on the art grid: 5 wide in the shoulder glyphs (its L1, R1), 3 or 2 wide in words (its
# OPTIONS). X is a letter pixel; its shadow is drawn below it.
SHOULDER_LETTERS = {
    'L': ['X....', 'X....', 'X....', 'X....', 'XXXXX'],
    'R': ['XXXX.', 'X...X', 'XXXXX', 'X..X.', 'X...X'],
}
WORD_LETTERS = {
    'S': ['XX', 'X.', 'XX', '.X', 'XX'],
    'T': ['XXX', '.X.', '.X.', '.X.', '.X.'],
    'A': ['XXX', 'X.X', 'XXX', 'X.X', 'X.X'],
    'R': ['XXX', 'X.X', 'XX.', 'X.X', 'X.X'],
    'E': ['XX', 'X.', 'XX', 'X.', 'XX'],
    'L': ['X.', 'X.', 'X.', 'X.', 'XX'],
    'C': ['XX', 'X.', 'X.', 'X.', 'XX'],
}

# The game's L1 and R1 without their labels (from L1.png and R1.png): the left one lit on the right, the right
# one on the left.
SHOULDER_L = [
    '.ggggggggggggggggggg.',
    '#dddddddddddddddddddg',
    '#dddddddddddddddddddg',
    '#dddddddddddddddddddg',
    '#dddddddddddddddddddg',
    '#dddddddddddddddddddg',
    '##dddddddddddddddddg#',
    '##dddddddddddddddddg#',
    '###dddddddddddddddg##',
    '.###dddddddddddddg##.',
    '.#####dddddddddg####.',
    '..#################..',
    '...###############...',
    '.....###########.....',
]
SHOULDER_R = [
    '.ggggggggggggggggggg.',
    'gddddddddddddddddddd#',
    'gddddddddddddddddddd#',
    'gddddddddddddddddddd#',
    'gddddddddddddddddddd#',
    'gddddddddddddddddddd#',
    '#gddddddddddddddddd##',
    '#gddddddddddddddddd##',
    '##gddddddddddddddd###',
    '.##gddddddddddddd###.',
    '.####gddddddddd#####.',
    '..#################..',
    '...###############...',
    '.....###########.....',
]


def blank(width, height):
    return [['.'] * width for _ in range(height)]


def paste(canvas, rows, left, top):
    for y, row in enumerate(rows):
        for x, c in enumerate(row):
            if c != '.':
                canvas[top + y][left + x] = c


def letters(canvas, word, table, left, top, gap=1):
    """White letters with the game's shadow: a black pixel under each letter pixel that isn't a letter."""
    x = left
    for ch in word:
        glyph = table[ch]
        for y, row in enumerate(glyph):
            for dx, c in enumerate(row):
                if c == 'X':
                    canvas[top + y][x + dx] = 'W'
        for y, row in enumerate(glyph):
            for dx, c in enumerate(row):
                below = glyph[y + 1][dx] if y + 1 < len(glyph) else '.'
                if c == 'X' and below != 'X':
                    canvas[top + y + 1][x + dx] = '#'
        x += len(glyph[0]) + gap
    return x - gap - left


def word_width(word, table, gap=1):
    return sum(len(table[ch][0]) for ch in word) + gap * (len(word) - 1)


def shoulder(letter):
    """The game's shoulder button with one letter (L or R) in the middle of its face."""
    rows = SHOULDER_L if letter == 'L' else SHOULDER_R
    canvas = [list(row) for row in rows]
    letters(canvas, letter, SHOULDER_LETTERS, 8, 3)
    return canvas


def rounded(canvas, left, top, width, height, radius):
    """A rounded box in the game's shading: body, the top row and right edge lit, the left edge and a row of
    shadow under it black."""

    def inside(x, y):
        if not (0 <= x < width and 0 <= y < height):
            return False
        cx = min(max(x, radius), width - 1 - radius)
        cy = min(max(y, radius), height - 1 - radius)
        return (x - cx) ** 2 + (y - cy) ** 2 <= radius * radius + radius

    for y in range(height):
        xs = [x for x in range(width) if inside(x, y)]
        for x in xs:
            canvas[top + y][left + x] = 'd'
        canvas[top + y][left + xs[0]] = '#'
        canvas[top + y][left + xs[-1]] = 'g'
        if y == 0:
            for x in xs[1:]:
                canvas[top + y][left + x] = 'g'
    for x in range(width):
        if inside(x, height - 1):
            canvas[top + height][left + x] = '#'


def touch(side, width=21, height=23):
    """The PS Vita from the front, the touched half of its screen lit: Life (left) and Berserk (right)."""
    canvas = blank(width, height)
    body_w, body_h = 21, 11
    top = (height - body_h - 1) // 2
    rounded(canvas, 0, top, body_w, body_h, 3)
    # The screen: black frame, dark glass, the touched half white.
    for y in range(top + 2, top + 9):
        for x in range(5, 16):
            frame = y in (top + 2, top + 8) or x in (5, 15)
            lit = (x <= 10) if side == 'left' else (x >= 10)
            canvas[y][x] = '#' if frame else ('W' if lit else 'k')
    # The sticks and the buttons.
    canvas[top + 3][2] = canvas[top + 3][18] = 'g'
    canvas[top + 6][2] = canvas[top + 6][18] = 'm'
    return canvas


def pill(word, width, height, pill_w=21):
    """A PS Vita Start/Select button: a pill with the word in the game's letters, centered in the canvas."""
    canvas = blank(width, height)
    pill_h = 8
    left, top = (width - pill_w) // 2, (height - pill_h - 1) // 2
    rounded(canvas, left, top, pill_w, pill_h, 2)
    text_w = word_width(word, WORD_LETTERS)
    letters(canvas, word, WORD_LETTERS, left + (pill_w - text_w) // 2, top + 1)
    return canvas


# Texture -> (art, its size on the art grid). Sizes are the game's textures' (4 texels per art pixel there).
GLYPHS = {
    'L1': (lambda: shoulder('L'), (21, 14)),
    'R1': (lambda: shoulder('R'), (21, 14)),
    'L2': (lambda: touch('left'), (21, 23)),
    'R2': (lambda: touch('right'), (21, 23)),
    'Options': (lambda: pill('START', 25, 23, 23), (25, 23)),
    'R3_0': (lambda: pill('SELECT', 21, 22), (21, 22)),
}


def to_image(canvas, scale):
    rows = np.array([[PALETTE[c] for c in row] for row in canvas], dtype=np.uint8)
    rows = np.repeat(np.repeat(rows, scale, 0), scale, 1)
    return Image.fromarray(rows, 'RGBA')


def save(image: Image.Image, path: Path):
    image.save(path, format='PNG', optimize=False)


# ---- the move list ------------------------------------------------------------------------------------------

LANGUAGES = ['US', 'GE', 'ES', 'FR', 'PL', 'BR', 'RU']
# The PS4 glyphs in EcranControls_PS4_US.png (x0, y0, x1, y1 in its 1920x1080 pixels): the template (the glyph's
# pixels brighter than the background), the box cleared around it (with its black outline and shadow, darker than
# the background), the art that replaces it, and how many each language's image has.
PANEL_GLYPHS = {
    'R1': ((616, 384, 696, 428), (612, 380, 700, 440), lambda: shoulder('R'), 5),
    'L1': ((1024, 972, 1104, 1016), (1020, 968, 1108, 1028), lambda: shoulder('L'), 1),
    'L2': ((1200, 844, 1280, 924), (1196, 840, 1284, 936), lambda: touch('left', 21, 13), 1),
    'R2': ((1424, 844, 1504, 924), (1420, 840, 1508, 936), lambda: touch('right', 21, 13), 1),
    'R3': ((1536, 640, 1624, 720), (1528, 632, 1632, 728), lambda: pill('SELECT', 23, 10), 1),
}
PANEL_SIZE = (1920, 1080)
ART_PIXEL = 4  # texels per art pixel in the 1920x1080 image
MATCH_LIMIT = 4000.0  # mean squared difference per pixel (of R+G+B) under which a template matches: the
# matches score 0-836 (the languages' glyphs differ by a few pixels), anything else 17000 or more
BRIGHT = 35  # a glyph's pixels are brighter than this (max of R, G, B); the background is darker


def gray(image: Image.Image):
    return np.asarray(image.convert('RGB'), dtype=np.float64).sum(axis=2)


def find(image, template, mask, limit=MATCH_LIMIT):
    """Top-left corners where template matches image (mean squared difference over mask under limit), best first,
    each at least a template away from the others."""
    h, w = template.shape
    shape = (image.shape[0] + h, image.shape[1] + w)
    fi, fi2 = np.fft.rfft2(image, shape), np.fft.rfft2(image * image, shape)

    def corr(f, kernel):
        k = np.fft.rfft2(kernel[::-1, ::-1], shape)
        return np.fft.irfft2(f * k, shape)[h - 1 : image.shape[0], w - 1 : image.shape[1]]

    count = mask.sum()
    ssd = (corr(fi2, mask) - 2 * corr(fi, mask * template) + (mask * template * template).sum()) / count
    found = []
    while True:
        y, x = np.unravel_index(np.argmin(ssd), ssd.shape)
        if ssd[y, x] > limit:
            return found
        found.append((int(x), int(y)))
        ssd[max(0, y - h) : y + h, max(0, x - w) : x + w] = np.inf


def panel_positions(original: Image.Image, templates):
    """{glyph: [its cleared box (x0, y0, x1, y1) in 1920x1080 pixels]} for one language's image."""
    image = gray(original)
    positions = {}
    for name, (template, mask) in templates.items():
        (tx, ty, _, _), (cx0, cy0, cx1, cy1) = PANEL_GLYPHS[name][:2]
        positions[name] = [
            (x + cx0 - tx, y + cy0 - ty, x + cx1 - tx, y + cy1 - ty) for x, y in find(image, template, mask)
        ]
    return positions


def panel_templates(exported: Path):
    us = Image.open(exported / TEXTURES / 'EcranControls_PS4_US.png')
    rgb = np.asarray(us.convert('RGB'), dtype=np.float64)
    templates = {}
    for name, (box, _, _, _) in PANEL_GLYPHS.items():
        x0, y0, x1, y1 = box
        templates[name] = (rgb[y0:y1, x0:x1].sum(axis=2), (rgb[y0:y1, x0:x1].max(axis=2) >= BRIGHT).astype(np.float64))
    return templates


SPRITE_RECT = re.compile(
    r'rect:\n\s+serializedVersion: 2\n\s+x: (\S+)\n\s+y: (\S+)\n\s+width: (\S+)\n\s+height: (\S+)', re.MULTILINE
)


def content_rect(image: Image.Image, meta: Path):
    """(left, top, width, height) of the move list in the project's image, in its pixels from the top left: the
    single sprite's rect in the .meta when the texture rule repacked it, else the whole image."""
    text = meta.read_text(encoding='utf-8') if meta.exists() else ''
    rects = SPRITE_RECT.findall(text) if 'spriteMode: 2' in text else []
    if len(rects) == 1:
        x, y, w, h = (round(float(v)) for v in rects[0])
        return x, image.height - y - h, w, h
    return 0, 0, image.width, image.height


def redraw_panel(target: Path, positions):
    image = Image.open(target).convert('RGBA')
    left, top, width, height = content_rect(image, target.with_name(target.name + '.meta'))
    factor = width / PANEL_SIZE[0]
    if abs(height / PANEL_SIZE[1] - factor) > 1e-3 or (ART_PIXEL * factor) % 1:
        raise ValueError(f'{target}: move list at {width}x{height}, not a whole-pixel scale of 1920x1080')
    unit = int(ART_PIXEL * factor)
    pixels = np.asarray(image).copy()
    for name, boxes in positions.items():
        art = PANEL_GLYPHS[name][2]()
        art_w, art_h = len(art[0]) * unit, len(art) * unit
        for x0, y0, x1, y1 in boxes:
            # The old glyph's box and the new one's, centered on it, in the project image's pixels.
            cx, cy = left + (x0 + x1) / 2 * factor, top + (y0 + y1) / 2 * factor
            ax, ay = round(cx - art_w / 2), round(cy - art_h / 2)
            bx0 = min(ax, round(left + x0 * factor))
            by0 = min(ay, round(top + y0 * factor))
            bx1 = max(ax + art_w, round(left + x1 * factor))
            by1 = max(ay + art_h, round(top + y1 * factor))
            # The background: each column from the row above the box to the row below it.
            above, below = pixels[by0 - 1, bx0:bx1].astype(np.float64), pixels[by1, bx0:bx1].astype(np.float64)
            for row in range(by0, by1):
                t = (row - by0 + 1) / (by1 - by0 + 1)
                pixels[row, bx0:bx1] = np.round(above * (1 - t) + below * t).astype(np.uint8)
            glyph = np.asarray(to_image(art, unit))
            region = pixels[ay : ay + art_h, ax : ax + art_w]
            opaque = glyph[:, :, 3] > 0
            region[opaque] = glyph[opaque]
    save(Image.fromarray(pixels, 'RGBA'), target)


def _png_bytes(image: Image.Image) -> bytes:
    buf = io.BytesIO()
    image.save(buf, format='PNG', optimize=False)
    return buf.getvalue()


def _redraw_panel_image(image: Image.Image, meta_text: str, positions, label: str) -> Image.Image:
    rects = SPRITE_RECT.findall(meta_text) if 'spriteMode: 2' in meta_text else []
    if len(rects) == 1:
        x, y, w, h = (round(float(v)) for v in rects[0])
        left, top, width, height = x, image.height - y - h, w, h
    else:
        left, top, width, height = 0, 0, image.width, image.height
    factor = width / PANEL_SIZE[0]
    if abs(height / PANEL_SIZE[1] - factor) > 1e-3 or (ART_PIXEL * factor) % 1:
        raise ValueError(f'{label}: move list at {width}x{height}, not a whole-pixel scale of 1920x1080')
    unit = int(ART_PIXEL * factor)
    pixels = np.asarray(image.convert('RGBA')).copy()
    for name, boxes in positions.items():
        art = PANEL_GLYPHS[name][2]()
        art_w, art_h = len(art[0]) * unit, len(art) * unit
        for x0, y0, x1, y1 in boxes:
            cx, cy = left + (x0 + x1) / 2 * factor, top + (y0 + y1) / 2 * factor
            ax, ay = round(cx - art_w / 2), round(cy - art_h / 2)
            bx0 = min(ax, round(left + x0 * factor))
            by0 = min(ay, round(top + y0 * factor))
            bx1 = max(ax + art_w, round(left + x1 * factor))
            by1 = max(ay + art_h, round(top + y1 * factor))
            above, below = pixels[by0 - 1, bx0:bx1].astype(np.float64), pixels[by1, bx0:bx1].astype(np.float64)
            for row in range(by0, by1):
                t = (row - by0 + 1) / (by1 - by0 + 1)
                pixels[row, bx0:bx1] = np.round(above * (1 - t) + below * t).astype(np.uint8)
            glyph = np.asarray(to_image(art, unit))
            region = pixels[ay : ay + art_h, ax : ax + art_w]
            opaque = glyph[:, :, 3] > 0
            region[opaque] = glyph[opaque]
    return Image.fromarray(pixels, 'RGBA')


def _open_overlay_image(exported: Path, overlay: dict, relative: Path) -> Image.Image:
    value = overlay.get(relative)
    if isinstance(value, Path):
        return Image.open(value)
    if isinstance(value, bytes):
        return Image.open(io.BytesIO(value))
    return Image.open(exported / relative)


def _overlay_text(exported: Path, overlay: dict, relative: Path) -> str:
    value = overlay.get(relative)
    if isinstance(value, Path):
        return value.read_text(encoding='utf-8')
    if isinstance(value, bytes):
        return value.decode('utf-8')
    path = exported / relative
    return path.read_text(encoding='utf-8') if path.exists() else ''


def overlay_for(exported: Path, overlay: dict) -> dict:
    """Return {project relative Path: PNG bytes} for the 13 PS Vita prompt and move-list textures."""
    result = {}
    for name, (art, (art_w, art_h)) in GLYPHS.items():
        relative = TEXTURES / f'{name}.png'
        with _open_overlay_image(exported, overlay, relative) as current:
            width, height = current.size
        scale = width // art_w
        if scale < 1 or (width, height) != (art_w * scale, art_h * scale):
            raise ValueError(f'{relative}: {width}x{height}, not a whole scale of the art grid {art_w}x{art_h}')
        result[relative] = _png_bytes(to_image(art(), scale))
    templates = panel_templates(exported)
    for language in LANGUAGES:
        name = f'EcranControls_PS4_{language}.png'
        relative = TEXTURES / name
        with Image.open(exported / relative) as original:
            positions = panel_positions(original, templates)
        counts = {glyph: len(boxes) for glyph, boxes in positions.items()}
        expected = {glyph: entry[3] for glyph, entry in PANEL_GLYPHS.items()}
        if counts != expected:
            raise ValueError(f'{name}: PS4 glyphs found {counts}, expected {expected}')
        meta_rel = relative.with_name(relative.name + '.meta')
        meta_text = _overlay_text(exported, overlay, meta_rel)
        with _open_overlay_image(exported, overlay, relative) as current:
            redrawn = _redraw_panel_image(current, meta_text, positions, str(relative))
        result[relative] = _png_bytes(redrawn)
    return result


def apply(project: Path, exported: Path):
    """Redraw the prompt glyphs and the move list's glyphs in project/Assets/Texture2D, in place. The move list's
    glyphs are found in exported's (the AssetRipper export's) original images. Returns the files written."""
    project, exported = Path(project), Path(exported)
    if project.resolve() == exported.resolve():
        raise ValueError('apply() redraws the assembled project; the export keeps the originals it searches')
    written = []
    for name, (art, (art_w, art_h)) in GLYPHS.items():
        path = project / TEXTURES / f'{name}.png'
        with Image.open(path) as current:
            width, height = current.size
        scale = width // art_w
        if scale < 1 or (width, height) != (art_w * scale, art_h * scale):
            raise ValueError(f'{path}: {width}x{height}, not a whole scale of the art grid {art_w}x{art_h}')
        save(to_image(art(), scale), path)
        written.append(path)
    templates = panel_templates(exported)
    for language in LANGUAGES:
        name = f'EcranControls_PS4_{language}.png'
        with Image.open(exported / TEXTURES / name) as original:
            positions = panel_positions(original, templates)
        counts = {glyph: len(boxes) for glyph, boxes in positions.items()}
        expected = {glyph: entry[3] for glyph, entry in PANEL_GLYPHS.items()}
        if counts != expected:
            raise ValueError(f'{name}: PS4 glyphs found {counts}, expected {expected}')
        redraw_panel(project / TEXTURES / name, positions)
        written.append(project / TEXTURES / name)
    return written


if __name__ == '__main__':
    for path in apply(Path(sys.argv[1]), Path(sys.argv[2])):
        print(path)
