"""Survey the game's lights and lit sprites, from the exported project (AssetRipper's YAML).

    uv run tools/shaders/light_survey.py [--project work/rip-5.3.6p5/ExportedProject] [--scenes "Level 5-5,Level 5-2"]

Per scene: each Light (type, render mode, intensity, range, spot angle, culling mask, active), and the
SpriteRenderers that draw with a lit sprite shader (Sprites/Diffuse, Pixel-Tint - Diffuse), counted by
layer and by shader. docs/lighting.md quotes it.
"""

import argparse
import re
import sys
from collections import Counter, defaultdict
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))  # tools/: paths.py
import paths

PROJECT = paths.WORK / 'rip-5.3.6p5' / 'ExportedProject'
TYPES = {0: 'spot', 1: 'directional', 2: 'point', 3: 'area'}
MODES = {0: 'auto', 1: 'important', 2: 'not-important'}
DOC = re.compile(r'^--- !u!(\d+) &(-?\d+)( stripped)?\s*$', re.M)


def documents(text):
    marks = list(DOC.finditer(text))
    for i, mark in enumerate(marks):
        end = marks[i + 1].start() if i + 1 < len(marks) else len(text)
        yield int(mark.group(1)), int(mark.group(2)), text[mark.end() : end]


def field(body, name, default=None):
    match = re.search(rf'^\s*{name}: (.*)$', body, re.M)
    return match.group(1).strip() if match else default


def layer_names(project):
    text = (project / 'ProjectSettings' / 'TagManager.asset').read_text(encoding='utf-8')
    block = text.split('layers:')[1].split('m_SortingLayers')[0]
    return [line.strip()[2:].strip() for line in block.splitlines() if line.strip().startswith('-')]


def lit_materials(project):
    """{material guid: shader name} for the materials that use a lit sprite shader."""
    shaders = {}
    for path in (project / 'Assets' / 'Shader').glob('*.shader'):
        head = path.read_text(encoding='utf-8', errors='replace')[:200]
        name = re.match(r'\s*Shader "([^"]*)"', head)
        if name and name.group(1) in ('Sprites/Diffuse', 'Sprites/Pixel-Tint - Diffuse'):
            guid = field(path.with_name(path.name + '.meta').read_text(encoding='utf-8'), 'guid')
            shaders[guid] = name.group(1)
    materials = {}
    for path in project.rglob('*.mat'):
        text = path.read_text(encoding='utf-8', errors='replace')
        match = re.search(r'm_Shader: \{fileID: \d+, guid: (\w+)', text)
        if match and match.group(1) in shaders:
            guid = field(path.with_name(path.name + '.meta').read_text(encoding='utf-8'), 'guid')
            materials[guid] = shaders[match.group(1)]
    return materials


def survey(path, layers, materials):
    objects, lights, sprites = {}, [], []
    for cls, fid, body in documents(path.read_text(encoding='utf-8', errors='replace')):
        if cls == 1:
            objects[fid] = (field(body, 'm_Name'), int(field(body, 'm_Layer', 0)), field(body, 'm_IsActive') == '1')
        elif cls == 108:
            go = int(re.search(r'm_GameObject: \{fileID: (-?\d+)', body).group(1))
            bits = re.search(r'm_CullingMask:\s*\n\s*serializedVersion: \d+\s*\n\s*m_Bits: (\d+)', body)
            lights.append((go, body, int(bits.group(1)) if bits else -1))
        elif cls == 212:
            go = int(re.search(r'm_GameObject: \{fileID: (-?\d+)', body).group(1))
            guids = re.findall(r'guid: (\w+)', body.split('m_Materials:')[1].split('m_')[0]) if 'm_Materials:' in body else []
            shader = next((materials[g] for g in guids if g in materials), None)
            if shader:
                sprites.append((go, shader, field(body, 'm_Enabled') == '1'))
    print(f'== {path.stem}')
    for go, body, mask in lights:
        name, layer, active = objects.get(go, ('?', 0, True))
        kind = TYPES.get(int(field(body, 'm_Type', 2)), '?')
        mode = MODES.get(int(field(body, 'm_RenderMode', 0)), '?')
        excluded = [layers[i] or str(i) for i in range(32) if mask >= 0 and not mask >> i & 1 and i < len(layers) and layers[i]]
        mask_text = 'all' if mask in (-1, 4294967295) else f'all but {",".join(excluded)}' if len(excluded) < 6 else (
            'only ' + ','.join(layers[i] or str(i) for i in range(32) if mask >> i & 1))
        print(
            f'  light {name!r}: {kind} {mode} I={field(body, "m_Intensity")} range={field(body, "m_Range")} '
            f'angle={field(body, "m_SpotAngle")} enabled={field(body, "m_Enabled")} active={active} mask={mask_text}'
        )
    by_layer, by_shader = Counter(), Counter()
    for go, shader, enabled in sprites:
        name, layer, active = objects.get(go, ('?', 0, True))
        by_layer[layers[layer] or str(layer)] += 1
        by_shader[shader] += 1
    print(f'  lit sprites: {len(sprites)} ({dict(by_shader)}); by layer: {dict(by_layer.most_common())}')
    return lights, sprites


def main():
    parser = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    parser.add_argument('--project', type=Path, default=PROJECT)
    parser.add_argument('--scenes', default='', help='comma-separated scene names (default: all)')
    args = parser.parse_args()
    layers = layer_names(args.project)
    materials = lit_materials(args.project)
    print(f'{len(materials)} lit sprite materials')
    wanted = [s for s in args.scenes.split(',') if s]
    totals = defaultdict(Counter)
    for path in sorted((args.project / 'Assets' / 'Scenes').glob('*.unity')):
        if wanted and path.stem not in wanted:
            continue
        lights, _ = survey(path, layers, materials)
        for _, body, _ in lights:
            totals[path.stem][(TYPES.get(int(field(body, 'm_Type', 2))), MODES.get(int(field(body, 'm_RenderMode', 0))))] += 1
    print('\n== light counts (type, mode) per scene')
    for scene, counter in totals.items():
        print(f'  {scene}: ' + ', '.join(f'{t}/{m} {n}' for (t, m), n in sorted(counter.items())))


if __name__ == '__main__':
    main()
