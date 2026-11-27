"""Check the texture rule with the real 5.3.6p5 editor: a throwaway project, work/budgettest, with a few of the
game's textures under each policy of rules.POLICIES, built for the PS Vita; then the built textures' formats and
sizes read back with UnityPy.

uv run tools/budget/budgettest.py project     write work/budgettest from the AssetRipper export
uv run tools/budget/budgettest.py build       run the editor (batch mode) -> work/budgettest-build, ~5 min
uv run tools/budget/budgettest.py check       read the build's textures, compare with rules.vita_texture_settings
uv run tools/budget/budgettest.py vpk         package work/budgettest-build -> work/budgettest-build.vpk (MRBB00001)
uv run tools/budget/budgettest.py audio       a second project, work/budgettest-audio: one SFX clip asked as each
                                              AudioCompressionFormat and load type on PSP2, built, read back

The player (BudgetProbe.cs) loads each policy's folder from Resources in turn and logs the free main and video
memory before and after (ux0:data/MRBB/budget.txt), then shows the same sprite under the four policies side by
side, one camera per policy at the game's scale (an art pixel is 2x2 screen pixels), and at 2x, a page per sample.
"""

from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import sys
import uuid
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import rules  # noqa: E402
import sheet  # noqa: E402

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))  # tools/: paths.py
import paths

ROOT = Path(__file__).resolve().parents[2]
EXPORT = paths.WORK / 'rip-5.3.6p5' / 'ExportedProject' / 'Assets'
PROJECT = paths.WORK / 'budgettest'
BUILD = paths.WORK / 'budgettest-build'
LOG = paths.WORK / 'budget' / 'budgettest-build.log'
UNITY = Path(os.environ.get('LOCALAPPDATA', '')) / 'Unity' / 'Editors' / '5.3.6p5' / 'Editor' / 'Unity.exe'
TITLE_ID = 'MRBB00001'
BELOW_NORMAL = 0x4000  # BELOW_NORMAL_PRIORITY_CLASS: the editor and its compilers yield to the user's work


def run_unity(cmd):
    return subprocess.call(cmd, creationflags=BELOW_NORMAL if sys.platform == 'win32' else 0)

SAMPLES = [
    'Chimiste_Idle1',  # an enemy's idle sheet: 4x pixel art, shipped DXT5
    'Kozli_FatalityNatasha1',  # a fatality sheet: 4x pixel art, shipped ARGB32
    'Molotov',  # a fire effect: 4x pixel art, shipped DXT5
    'Explosion',  # the largest texture: painted, shipped DXT5, 6020x3324
    'Background_Level_0_Tutorial',  # a background: painted, shipped DXT1
    'Level4_Frigo1',  # a background: painted, shipped RGB24
]

SPRITE_MODE = re.compile(r'^  spriteMode: (\d+)$', re.M)
TEXTURE_FORMAT = re.compile(r'^  textureFormat: (-?\d+)$', re.M)
BUILD_TARGETS = re.compile(r'^  buildTargetSettings:(?: \[\])?\n((?:  - .*\n(?:    .*\n)*)*)', re.M)
VITA_TARGET = re.compile(r'^  - buildTarget: PSP2\n(?:    .*\n)*', re.M)


def sample_info(name: str, image, meta: str) -> rules.TextureInfo:
    import numpy as np

    rgba = np.asarray(image.convert('RGBA'))
    k, ox, oy, _ = rules.art_scale(rgba)
    mode = int(SPRITE_MODE.search(meta)[1])
    rects = [(float(m[6]), float(m[8])) for m in sheet.RECT_BLOCK.finditer(meta)] if mode == 2 else []
    return rules.TextureInfo(
        path=f'Texture2D/{name}.png', width=image.width, height=image.height,
        shipped_format=int(TEXTURE_FORMAT.search(meta)[1]), sprites=len(rects) or 1, art_k=k,
        art_offset=rules.bottom_up_offset(k, ox, oy, image.height) if k > 1 else (0, 0),
        opaque=bool((rgba[..., 3] == 255).all()), sprite_sizes=rects or [(image.width, image.height)],
    )


def project():
    from PIL import Image

    Image.MAX_IMAGE_PIXELS = None
    if PROJECT.exists():
        shutil.rmtree(PROJECT)
    (PROJECT / 'Assets' / 'Editor').mkdir(parents=True)
    shutil.copytree(paths.WORK / 'test53' / 'ProjectSettings', PROJECT / 'ProjectSettings')
    here = Path(__file__).resolve().parent
    shutil.copy(here / 'BudgetTest.cs', PROJECT / 'Assets' / 'Editor' / 'BudgetTest.cs')
    shutil.copy(here / 'BudgetProbe.cs', PROJECT / 'Assets' / 'BudgetProbe.cs')
    expected = {}
    for name in SAMPLES:
        image = Image.open(EXPORT / 'Texture2D' / f'{name}.png')
        meta = (EXPORT / 'Texture2D' / f'{name}.png.meta').read_text(encoding='utf-8')
        info = sample_info(name, image, meta)
        for policy in rules.POLICIES:
            plan = rules.vita_texture_settings(info, policy)
            out_dir = PROJECT / 'Assets' / 'Resources' / policy
            out_dir.mkdir(parents=True, exist_ok=True)
            img, text = (sheet.transform_texture(image, meta, plan, name) if plan.transforms_image
                         else (image, meta))
            text = sheet.apply_settings(text, plan)
            text = re.sub(r'^guid: [0-9a-f]{32}$', f'guid: {uuid.uuid4().hex}', text, count=1, flags=re.M)
            img.save(out_dir / f'{name}.png')
            (out_dir / f'{name}.png.meta').write_text(text, encoding='utf-8')
            expected[f'{policy}/{name}'] = {
                'size': [img.width, img.height] if plan.transforms_image else list(plan.vita_size), 'format': plan.vita_format, 'bytes': plan.vita_bytes,
                'source': [img.width, img.height], 'prescale': plan.prescale, 'reason': plan.reason,
                'art_k': info.art_k,
            }
            print(f'{policy:10} {name:28} {img.width}x{img.height} -> {plan.vita_size} {plan.vita_format} '
                  f'{plan.vita_bytes / 2**20:.2f} MB ({plan.reason})')
    (PROJECT / 'expected.json').write_text(json.dumps(expected, indent=1))


def build():
    if BUILD.exists():
        shutil.rmtree(BUILD)
    LOG.parent.mkdir(parents=True, exist_ok=True)
    cmd = [str(UNITY), '-batchmode', '-quit', '-nographics', '-buildTarget', 'psp2', '-projectPath', str(PROJECT),
           '-executeMethod', 'BudgetTest.Vita', '-out', str(BUILD), '-logFile', str(LOG)]
    print(' '.join(cmd))
    code = run_unity(cmd)
    lines = [ln for ln in LOG.read_text(encoding='utf-8', errors='replace').splitlines() if 'BUDGET_' in ln]
    print('\n'.join(lines))
    sys.exit(code)


FORMATS = {3: 'RGB24', 4: 'RGBA32', 5: 'ARGB32', 7: 'RGB565', 10: 'DXT1', 12: 'DXT5', 13: 'RGBA4444'}


def check():
    """Every built texture's size and format against the rule's, matched by name (the policies' copies share it)."""
    import UnityPy

    expected = json.loads((PROJECT / 'expected.json').read_text())
    left = {}
    for key, v in expected.items():
        policy, name = key.split('/')
        left.setdefault(name, []).append((policy, v))
    env = UnityPy.load(str(BUILD / 'Media' / 'resources.assets'))
    ok = True
    for obj in env.objects:
        if obj.type.name != 'Texture2D':
            continue
        d = obj.read_typetree()
        got = (d['m_Width'], d['m_Height'], FORMATS.get(d['m_TextureFormat'], d['m_TextureFormat']))
        cands = left.get(d['m_Name'], [])
        hit = next((c for c in cands if (*c[1]['size'], c[1]['format']) == got), None)
        if hit:
            cands.remove(hit)
        ok &= hit is not None
        print(f"{d['m_Name']:28} built {got[0]}x{got[1]} {got[2]:7} file {d['m_CompleteImageSize'] / 2**20:6.2f} MB  "
              + (f"= rule's {hit[0]} (on the Vita {hit[1]['bytes'] / 2**20:.2f} MB)" if hit else 'NOT AS THE RULE SAYS'))
    print('all as the rule says' if ok and not any(left.values()) else f'differences; unmatched: {left}')


def vpk():
    subprocess.check_call([sys.executable, str(ROOT / 'tools' / 'package_vpk.py'), str(BUILD),
                           str(BUILD.with_suffix('.vpk'))])


AUDIO_PROJECT = paths.WORK / 'budgettest-audio'
AUDIO_BUILD = paths.WORK / 'budgettest-audio-build'
AUDIO_SAMPLE = 'Any_Hurt_Burn.ogg'  # 10.6 s, stereo, 48 kHz
AUDIO_VARIANTS = {  # name: (loadType, compressionFormat, sampleRateSetting, rate)
    'pcm': (1, rules.PCM, 0, 0), 'vorbis': (1, rules.VORBIS, 0, 0), 'adpcm': (1, rules.ADPCM, 0, 0),
    'mp3': (1, rules.MP3, 0, 0), 'vag': (1, rules.VAG, 0, 0), 'hevag': (1, rules.HEVAG, 0, 0),
    'hevag32k': (1, rules.HEVAG, 2, 32000), 'hevag_decomp': (0, rules.HEVAG, 0, 0),
    'hevag_stream': (2, rules.HEVAG, 0, 0), 'vorbis_stream': (2, rules.VORBIS, 0, 0),
}
COMPRESSION_NAMES = {0: 'PCM', 1: 'Vorbis', 2: 'ADPCM', 3: 'MP3', 4: 'VAG', 5: 'HEVAG', 6: 'XMA', 7: 'AAC',
                     8: 'GCADPCM', 9: 'ATRAC9'}


def audio():
    import UnityPy

    if AUDIO_PROJECT.exists():
        shutil.rmtree(AUDIO_PROJECT)
    (AUDIO_PROJECT / 'Assets' / 'Editor').mkdir(parents=True)
    (AUDIO_PROJECT / 'Assets' / 'Resources').mkdir()
    shutil.copytree(paths.WORK / 'test53' / 'ProjectSettings', AUDIO_PROJECT / 'ProjectSettings')
    shutil.copy(Path(__file__).resolve().parent / 'BudgetTest.cs', AUDIO_PROJECT / 'Assets' / 'Editor')
    shutil.copy(Path(__file__).resolve().parent / 'BudgetProbe.cs', AUDIO_PROJECT / 'Assets')
    src = EXPORT / 'AudioClip' / AUDIO_SAMPLE
    meta = (EXPORT / 'AudioClip' / f'{AUDIO_SAMPLE}.meta').read_text(encoding='utf-8')
    for name, (load, fmt, rate_setting, rate) in AUDIO_VARIANTS.items():
        entry = (f'  platformSettingOverrides:\n    {rules.PSP2_GROUP}:\n      loadType: {load}\n'
                 f'      sampleRateSetting: {rate_setting}\n      sampleRateOverride: {rate or 44100}\n'
                 f'      compressionFormat: {fmt}\n      quality: 0.7\n      conversionMode: 0\n')
        text = meta.replace('  platformSettingOverrides: {}\n', entry)
        text = re.sub(r'^guid: [0-9a-f]{32}$', f'guid: {uuid.uuid4().hex}', text, count=1, flags=re.M)
        shutil.copy(src, AUDIO_PROJECT / 'Assets' / 'Resources' / f'{name}.ogg')
        (AUDIO_PROJECT / 'Assets' / 'Resources' / f'{name}.ogg.meta').write_text(text, encoding='utf-8')
    if AUDIO_BUILD.exists():
        shutil.rmtree(AUDIO_BUILD)
    log = LOG.with_name('budgettest-audio-build.log')
    code = run_unity([str(UNITY), '-batchmode', '-quit', '-nographics', '-buildTarget', 'psp2', '-projectPath',
                            str(AUDIO_PROJECT), '-executeMethod', 'BudgetTest.Vita', '-out', str(AUDIO_BUILD),
                            '-logFile', str(log)])
    if code:
        sys.exit(f'build failed ({code}), see {log}')
    env = UnityPy.load(str(AUDIO_BUILD / 'Media' / 'resources.assets'))
    for obj in env.objects:
        if obj.type.name == 'AudioClip':
            d = obj.read_typetree()
            res = d['m_Resource']
            print(f'{d["m_Name"]:14} asked {AUDIO_VARIANTS[d["m_Name"]]} -> loadType {d["m_LoadType"]} '
                  f'{COMPRESSION_NAMES.get(d["m_CompressionFormat"])} {d["m_Frequency"]} Hz {d["m_Channels"]} ch, '
                  f'{res["m_Size"]} bytes in {res["m_Source"]}')


if __name__ == '__main__':
    if sys.argv[1:2] in (['build'], ['audio']):  # the two that start the editor
        import lock

        lock.require_build_lock('tools/budget/budgettest.py')
    {'project': project, 'build': build, 'check': check, 'vpk': vpk, 'audio': audio}[sys.argv[1]]()
