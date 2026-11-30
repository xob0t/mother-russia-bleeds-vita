"""Import an audio clip the way Unity 5.3.6p5's AudioImporter does for the PS Vita: FSBTool, the editor's own
encoder, with Sony's HEVAG library from the PS Vita module (vagconv2.dll), into an FSB5 bank, at the .meta's PSP2
override (the budget rules': docs/memory.md). The banks are byte for byte the editor's (check_audio.py).

    bank, fields = encode(path, meta_path)   # the FSB5 bytes and the AudioClip's own fields
"""

from __future__ import annotations

import hashlib
import math
import struct
import subprocess
import tempfile
from functools import cache
from pathlib import Path

import paths
import yaml

from builder import unity

CACHE = paths.WORK / 'builder' / 'audio'
CACHE_VERSION = 1
PSP2 = 18  # BuildTargetGroup.PSP2, the key of the .meta's platformSettingOverrides
HEVAG = 5
FORMATS = {0: 'pcm', 1: 'vorbis', 2: 'adpcm', 3: 'mp3', 4: 'psmvag', 5: 'hevag'}
FSB_RATES = {1: 8000, 2: 11000, 3: 11025, 4: 16000, 5: 22050, 6: 24000, 7: 32000, 8: 44100, 9: 48000}
BELOW_NORMAL = 0x4000
Loader = getattr(yaml, 'CSafeLoader', yaml.SafeLoader)


@cache
def importer(meta_path: Path):
    with open(meta_path, encoding='utf-8') as f:
        return yaml.load(f, Loader=Loader)['AudioImporter']


def settings(meta_path: Path):
    d = importer(meta_path)
    o = (d.get('platformSettingOverrides') or {}).get(PSP2) or d['defaultSettings']
    return {
        'load_type': int(o['loadType']),
        'rate_setting': int(o['sampleRateSetting']),
        'rate': int(o.get('sampleRateOverride') or 0),
        'format': int(o['compressionFormat']),
        'quality': float(o.get('quality') or 1.0),
        'mono': int(d.get('forceToMono', 0)),
        'preload': int(d.get('preloadAudioData', 1)),
        'background': int(d.get('loadInBackground', 0)),
        'legacy_3d': int(d.get('3D', 0)),
    }


def source_info(path: Path):
    """(frames, rate, channels) of the source file."""
    import soundfile

    info = soundfile.info(str(path))
    return info.frames, info.samplerate, info.channels


def fsb_info(bank: bytes):
    """(channels, rate, samples) of an FSB5 bank's first sample."""
    if bank[:4] != b'FSB5':
        raise ValueError('not an FSB5 bank')
    version = struct.unpack_from('<I', bank, 4)[0]
    header = 60 if version == 1 else 64
    (v,) = struct.unpack_from('<Q', bank, header)
    rate = FSB_RATES.get((v >> 1) & 0x0F)
    channels = ((v >> 5) & 1) + 1
    samples = (v >> 34) & 0x3FFFFFFF
    at, more = header + 8, v & 1
    while more:  # extra chunks: 1 channels, 2 frequency
        (c,) = struct.unpack_from('<I', bank, at)
        more, size, kind = c & 1, (c >> 1) & 0xFFFFFF, (c >> 25) & 0x7F
        if kind == 1:
            channels = bank[at + 4]
        elif kind == 2:
            (rate,) = struct.unpack_from('<I', bank, at + 4)
        at += 4 + size
    return channels, rate, samples


def command(source: Path, out: Path, s: dict, scratch: Path):
    fmt = FORMATS[s['format']]
    library = unity.PSP2_PLAYER / 'Tools' / 'FSBTool' / 'x86'  # FSBTool.exe is 32-bit
    args = [
        str(unity.FSBTOOL),
        '-i',
        str(source),
        '-o',
        str(out),
        '-l',
        str(library),
        '-h',
        str(scratch),
        '-c',
        fmt,
        '-C',
        'fsb',
    ]
    if s['mono']:
        args.append('-m')
    if s['rate_setting'] == 2 and s['rate']:
        args += ['-s', str(s['rate'])]
    elif s['rate_setting'] == 1:
        args.append('-r')
    args += ['-q', str(round(s['quality'] * 100))]
    return args


def encode(source: Path, meta_path: Path):
    """(FSB5 bank, AudioClip fields) of a clip; the bank cached in work/builder/audio."""
    s = settings(meta_path)
    if s['format'] != HEVAG:
        raise NotImplementedError(f'{source}: compression format {s["format"]} on the PS Vita')
    key = hashlib.sha1(source.read_bytes() + repr((CACHE_VERSION, sorted(s.items()))).encode()).hexdigest()
    cached = CACHE / f'{key}.fsb'
    if not cached.exists():
        CACHE.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=CACHE) as tmp:
            out = Path(tmp) / 'out.fsb'
            result = subprocess.run(
                command(source, out, s, Path(tmp)),
                capture_output=True,
                text=True,
                errors='replace',
                creationflags=BELOW_NORMAL,
                check=False,
            )
            if result.returncode or not out.exists():
                raise RuntimeError(f'FSBTool failed on {source} ({result.returncode}): {result.stdout}{result.stderr}')
            out.replace(cached)
    bank = cached.read_bytes()
    channels, rate, _ = fsb_info(bank)
    frames, source_rate, _ = source_info(source)
    out_frames = math.floor(frames * rate / source_rate) if rate != source_rate else frames
    fields = {
        'm_LoadType': s['load_type'],
        'm_Channels': channels,
        'm_Frequency': rate,
        'm_BitsPerSample': 16,
        'm_Length': out_frames / rate,
        'm_PreloadAudioData': bool(s['preload']),
        'm_LoadInBackground': bool(s['background']),
        'm_Legacy3D': bool(s['legacy_3d']),
        'm_CompressionFormat': s['format'],
    }
    return bank, fields
