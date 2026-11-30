"""Compile ShaderLab for the PS Vita the way Unity 5.3.6p5 does, without the editor: the shader agent's translated
shaders (work/shaders, tools/shaders/translate.py) into the serialized Shader the PS Vita player reads.

A 5.3 Shader keeps its ShaderLab as text (m_Script) with each program block replaced by a `GpuProgramID` and
`Program "vp"` / `Program "fp"` lists of `GpuProgramIndex` entries, and the compiled programs in m_SubProgramBlob
(LZ4; tools/shaders/blob.py reads it). What the editor's PS Vita build shows, and this module does:

- Each program block's variants are the product of its multi_compile lines, less those the PS Vita build strips
  (ETC1_EXTERNAL_ALPHA; SHADOWS_SCREEN without SHADOWS_NATIVE). Per pass, every variant's vertex program, then
  every variant's fragment program, each with the variant's keywords; the indices run on through the shader.
- psp2cgc compiles each with -fastmath, the source being HLSLSupport.cginc and UnityShaderVariables.cginc then the
  block (its #pragma lines commented out), with SHADER_API_PSP2, SHADER_API_MOBILE, SHADER_TARGET, UNITY_VERSION and
  the keywords defined. The GXP comes out as the editor's but for a 4-byte hash of the source file's name.
- The binding records come from the GXP's parameter table and psp2cgc's SDB: vertex channels in target order,
  uniforms in the reverse of the GXP's order (arrays one entry per element), samplers with their unit and dimension.
- Passes for the deferred path are left out; a pass whose program excludes the PS Vita keeps empty program lists.
  The known tag names are upper-cased and each pass carries its SubShader's tags after its own.

A SubShader written as a surface shader (#pragma surface) needs Unity's surface shader generator, which only the
editor runs; it is left out (docs/builder.md). Of the game's shaders that is only Pixel-Tint's `-mrb-lit tint`
SubShader (LOD 250), which falls back to the next SubShader.

check_shaders.py compares every program with the editor's build.
"""

from __future__ import annotations

import hashlib
import itertools
import os
import re
import shutil
import struct
import subprocess
import threading
import xml.etree.ElementTree as ET
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass, field
from pathlib import Path

import lz4.block
import paths

from builder import unity

VERSION = 201509030
VERTEX, FRAGMENT = 25, 26  # ShaderGpuProgramType: PSP2 vertex and fragment programs
CACHE = paths.WORK / 'builder' / 'shaders'
CACHE_VERSION = 2  # 2: compiled at a path that depends only on the program (the GXP hashes it)
JOBS = 4
BELOW_NORMAL = 0x4000
UPPER_TAGS = {'queue', 'ignoreprojector', 'lightmode', 'shadowsupport', 'forcenoshadowcasting', 'disablebatching',
              'requireoptions'}  # fmt: skip
TARGETS = {'2.0': 20, '2.5': 25, '3.0': 30, '3.5': 35, '4.0': 40, '4.5': 45, '5.0': 50}
# GXP attribute semantics -> (shader channel, vertex component) in Unity 5.3's numbering.
SEMANTICS = {11: (0, 0), 9: (1, 2), 6: (2, 1), 13: (7, 8)}  # POSITION, NORMAL, COLOR, TANGENT
TEXCOORD = 14  # TEXCOORDn -> (3 + n, 4 + n)
SAMPLER_DIMS = {'2d': 2, '3d': 3, 'cube': 4}
GXP_CATEGORIES = {0: 'attr', 1: 'uniform', 2: 'sampler', 3: 'aux', 4: 'ubuf'}


class SurfaceShader(Exception):
    """A program block the editor's surface shader generator would have to expand."""


# ------------------------------------------------------------------ ShaderLab text


KEYWORDS = re.compile(r'\b(CGPROGRAM|CGINCLUDE|HLSLPROGRAM|HLSLINCLUDE|SubShader|Pass|UsePass|GrabPass|Tags)\b')


@dataclass
class Block:
    """A CGPROGRAM .. ENDCG block."""

    start: int  # of the line holding CGPROGRAM
    end: int  # past the line holding ENDCG
    body: str
    subshader: int
    pass_index: int | None  # None: directly in the SubShader (a surface shader)


@dataclass
class PassSpan:
    start: int
    end: int
    subshader: int
    tags_span: tuple | None = None


@dataclass
class SubShaderSpan:
    start: int
    end: int
    tags: str = ''
    tags_span: tuple | None = None


@dataclass
class Layout:
    blocks: list = field(default_factory=list)
    passes: list = field(default_factory=list)
    subshaders: list = field(default_factory=list)
    includes: list = field(default_factory=list)  # (start, end, body) of CGINCLUDE blocks


def line_start(text, i):
    return text.rfind('\n', 0, i) + 1


def line_end(text, i):
    j = text.find('\n', i)
    return len(text) if j < 0 else j + 1


def scan(text: str) -> Layout:
    out = Layout()
    i, n, depth = 0, len(text), 0
    stack = []  # (kind, depth at its '{', index)
    pending = None  # a SubShader/Pass keyword waiting for its '{'
    while i < n:
        c = text[i]
        if text.startswith('//', i):
            i = line_end(text, i)
            continue
        if text.startswith('/*', i):
            j = text.find('*/', i + 2)
            i = n if j < 0 else j + 2
            continue
        if c == '"':
            j = text.find('"', i + 1)
            i = n if j < 0 else j + 1
            continue
        if c == '{':
            depth += 1
            if pending:
                kind, start = pending
                if kind == 'SubShader':
                    out.subshaders.append(SubShaderSpan(start, -1))
                    stack.append(('SubShader', depth, len(out.subshaders) - 1))
                elif kind == 'Pass':
                    out.passes.append(PassSpan(start, -1, len(out.subshaders) - 1))
                    stack.append(('Pass', depth, len(out.passes) - 1))
                else:
                    stack.append((kind, depth, -1))
                pending = None
            else:
                stack.append(('{', depth, -1))
            i += 1
            continue
        if c == '}':
            kind, _, index = stack.pop()
            if kind == 'SubShader':
                out.subshaders[index].end = i + 1
            elif kind == 'Pass':
                out.passes[index].end = i + 1
            depth -= 1
            i += 1
            continue
        m = (
            KEYWORDS.match(text, i)
            if c.isalpha() and (i == 0 or not (text[i - 1].isalnum() or text[i - 1] == '_'))
            else None
        )
        if not m:
            i += 1
            continue
        k = m.group(1)
        inside = stack[-1][0] if stack else None
        if k in ('CGPROGRAM', 'CGINCLUDE', 'HLSLPROGRAM', 'HLSLINCLUDE'):
            end_word = 'ENDCG' if k.startswith('CG') else 'ENDHLSL'
            j = text.index(end_word, m.end())
            body = text[m.end() : j]
            span = (line_start(text, i), line_end(text, j))
            if k.endswith('INCLUDE'):
                out.includes.append((*span, body))
            else:
                passes = [p for p in out.passes if p.end == -1]
                pass_index = len(out.passes) - 1 if inside == 'Pass' and passes else None
                out.blocks.append(Block(span[0], span[1], body, len(out.subshaders) - 1, pass_index))
            i = j + len(end_word)
            continue
        if k == 'SubShader':
            pending = ('SubShader', line_start(text, i))
        elif k in ('Pass', 'GrabPass', 'UsePass') and inside == 'SubShader':
            pending = ('Pass', line_start(text, i)) if k == 'Pass' else (k, line_start(text, i))
        elif k == 'Tags':
            j = text.index('}', m.end())
            span = (line_start(text, i), line_end(text, j))
            if inside == 'Pass':
                out.passes[stack[-1][2]].tags_span = span
            elif inside == 'SubShader':
                out.subshaders[stack[-1][2]].tags = text[text.index('{', m.end()) + 1 : j]
                out.subshaders[stack[-1][2]].tags_span = (i, j + 1)
        i = m.end()
    return out


TAG = re.compile(r'"([^"]+)"\s*=\s*"([^"]*)"')


def tag_pairs(text):
    return TAG.findall(text)


def format_tags(pairs):
    return 'Tags { ' + ' '.join(f'"{k.upper() if k.lower() in UPPER_TAGS else k}"="{v}"' for k, v in pairs) + ' }'


def light_mode(text, span):
    if span is None:
        return None
    for k, v in tag_pairs(text[span[0] : span[1]]):
        if k.lower() == 'lightmode':
            return v
    return None


# ------------------------------------------------------------------ pragmas and variants

PRAGMA = re.compile(r'^[ \t]*#pragma[ \t]+(\w+)([^\n\r]*)', re.MULTILINE)


@dataclass
class Snippet:
    vertex: str
    fragment: str
    target: int
    keyword_sets: list  # [[keyword, ...]] in Unity's order
    excluded: bool  # no PS Vita programs


def snippet(body: str) -> Snippet:
    vertex = fragment = None
    target = 25
    groups = []
    excluded = False
    for name, args in PRAGMA.findall(body):
        words = args.split('//')[0].split()
        if name == 'surface':
            raise SurfaceShader
        if name == 'vertex':
            vertex = words[0]
        elif name == 'fragment':
            fragment = words[0]
        elif name == 'target':
            target = TARGETS.get(words[0], target)
        elif name in ('multi_compile', 'shader_feature'):
            groups.append([None if re.fullmatch(r'_+', w) else w for w in words])
        elif (name == 'exclude_renderers' and 'psp2' in words) or (name == 'only_renderers' and 'psp2' not in words):
            excluded = True
    sets = []
    for combo in itertools.product(*groups) if groups else [()]:
        keywords = sorted(k for k in combo if k)
        if stripped(keywords):
            continue
        sets.append(keywords)
    return Snippet(vertex, fragment, target, sets, excluded or vertex is None or fragment is None)


def stripped(keywords):
    """The variants the editor's PS Vita build leaves out."""
    if 'ETC1_EXTERNAL_ALPHA' in keywords:
        return True
    return 'SHADOWS_SCREEN' in keywords and 'SHADOWS_NATIVE' not in keywords


# ------------------------------------------------------------------ psp2cgc


def source_text(body: str, includes: list) -> str:
    text = '#include "HLSLSupport.cginc"\n#include "UnityShaderVariables.cginc"\n'
    for _, _, inc in includes:
        text += inc.replace('#pragma', '//#pragma')
    return text + body.replace('#pragma', '//#pragma')


AMBIGUOUS = re.compile(
    r"program\.cg\((\d+),(\d+)\) : error D5476: ambiguous call to '(\w+)'.*?could be: [\w ]+?\b\3\(([^)]*)\)", re.DOTALL
)


def call_arguments(text, open_paren):
    """[(start, end)] of the arguments of the call whose '(' is at open_paren, and the index of its ')'."""
    depth, start, out = 0, open_paren + 1, []
    for i in range(open_paren, len(text)):
        c = text[i]
        if c in '([':
            depth += 1
        elif c in ')]':
            depth -= 1
            if depth == 0:
                out.append((start, i))
                return out, i
        elif c == ',' and depth == 1:
            out.append((start, i))
            start = i + 1
    raise ValueError('unbalanced call')


def resolve_ambiguity(text, message):
    """The source with the ambiguous call psp2cgc names cast to its first candidate's parameter types, as the
    editor's build of the same source resolves it (its program is the first candidate's, byte for byte); None if the
    message names no such call."""
    m = AMBIGUOUS.search(message)
    if not m:
        return None
    line, col, name = int(m[1]), int(m[2]), m[3]
    types = [
        t.strip().split()[-1] if t.strip().split()[0] in ('in', 'out', 'inout', 'uniform') else t.strip()
        for t in m[4].split(',')
    ]
    types = [t.split()[0] for t in types]
    lines = text.split('\n')
    offset = sum(len(x) + 1 for x in lines[: line - 1]) + col - 1
    at = text.index(name, offset)
    paren = text.index('(', at + len(name))
    args, close = call_arguments(text, paren)
    if len(args) != len(types):
        return None
    new = name + '(' + ', '.join(f'({t})({text[a:b].strip()})' for (a, b), t in zip(args, types, strict=True)) + ')'
    return text[:at] + new + text[close + 1 :]


def compile_program(text: str, stage: str, entry: str, target: int, keywords, include_dir: Path):
    """(GXP bytes, SDB XML text) of one program, cached in work/builder/shaders by its input."""
    defines = ['SHADER_API_PSP2=1', 'SHADER_API_MOBILE=1', f'SHADER_TARGET={target}', 'UNITY_VERSION=536']
    defines += [f'{k}=1' for k in keywords]
    profile = 'sce_vp_psp2' if stage == 'vp' else 'sce_fp_psp2'
    key = hashlib.sha1(repr((CACHE_VERSION, text, stage, entry, defines, str(include_dir))).encode()).hexdigest()
    gxp, sdb = CACHE / f'{key}.gxp', CACHE / f'{key}.sdb.xml'
    if gxp.exists() and sdb.exists():
        return gxp.read_bytes(), sdb.read_text(encoding='utf-8')
    CACHE.mkdir(parents=True, exist_ok=True)
    source = text
    # psp2cgc writes a hash of the source file's path into the GXP: a path that depends only on the program (not on
    # a random temporary name, nor on the include folder) gives the same bytes on every build and from either store.
    name = hashlib.sha1(repr((text, stage, entry, defines)).encode()).hexdigest()[:16]
    with _source_lock(name):
        tmp = CACHE / 'src' / name
        shutil.rmtree(tmp, ignore_errors=True)
        tmp.mkdir(parents=True)
        try:
            gxp_bytes, sdb_text = _compile_in(tmp, source, stage, entry, profile, defines, include_dir)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)
    # Each written whole, then renamed into place: a killed build leaves no cut-off cache entry
    tag = f'{os.getpid()}.{threading.get_ident()}.tmp'
    for path, data in ((sdb, sdb_text.encode('utf-8')), (gxp, gxp_bytes)):
        fresh = path.with_name(f'{path.name}.{tag}')
        fresh.write_bytes(data)
        os.replace(fresh, path)
    return gxp_bytes, sdb_text


_locks: dict = {}
_locks_guard = threading.Lock()


def _source_lock(name):
    with _locks_guard:
        return _locks.setdefault(name, threading.Lock())


def _compile_in(tmp: Path, source, stage, entry, profile, defines, include_dir):
    """psp2cgc on source in the folder tmp: (GXP bytes, SDB XML text)."""
    src, out, out_sdb = tmp / 'program.cg', tmp / 'out.gxp', tmp / 'out.sdb.xml'
    for _ in range(16):
        src.write_text(source, encoding='utf-8')
        command = [
            str(unity.PSP2CGC),
            str(src),
            '-profile',
            profile,
            '-entry',
            entry,
            '-fastmath',
            '-o',
            str(out),
            '-xmlsdb',
            str(out_sdb),
            *(f'-D{d}' for d in defines),
            f'-I{include_dir}',
            f'-I{unity.CGINCLUDES}',
        ]
        r = subprocess.run(
            command,
            capture_output=True,
            text=True,
            errors='replace',
            env=unity.environment(),
            creationflags=BELOW_NORMAL,
            check=False,
        )
        if r.returncode == 0 and out.exists():
            return out.read_bytes(), out_sdb.read_text(encoding='utf-8')
        # psp2cgc stops at a call two overloads fit equally; the editor's build of the same source gets the first
        # one's program, which an explicit cast to its parameter types gives (LensDistortionBlur's Berserk pass:
        # lerp(half2, float2, float)).
        fixed = resolve_ambiguity(source, r.stdout + r.stderr)
        if fixed is None or fixed == source:
            raise RuntimeError(f'psp2cgc {stage} {entry} {defines[4:]}: {r.stdout}{r.stderr}'[-3000:])
        source = fixed
    raise RuntimeError(f'psp2cgc {stage} {entry} {defines[4:]}: too many ambiguous calls')


# ------------------------------------------------------------------ bindings


def gxp_params(g: bytes):
    """The GXP's parameter table (layout from Vita3K's gxm types; huntdown-vita's gxp.py)."""
    count, off = struct.unpack_from('<II', g, 0x24)
    base = 0x28 + off
    out = []
    for i in range(count):
        p = base + 16 * i
        name_off, bits, sem, semidx, arr, res = struct.unpack_from('<iHBBIi', g, p)
        e = g.index(b'\0', p + name_off)
        out.append({
            'name': g[p + name_off : e].decode(),
            'cat': GXP_CATEGORIES[bits & 15],
            'comps': (bits >> 8) & 15,
            'sem': sem,
            'semidx': semidx & 15,
            'arr': arr,
            'res': res,
        })  # fmt: skip
    return out


def sdb_types(sdb: str):
    """(uniform name -> declared type, sampler name -> dimension) from psp2cgc's XML SDB."""
    root = ET.fromstring(sdb)

    def strip(t):
        return t.split('}')[-1]

    decls = {
        el.get('declID'): el for el in root.iter() if strip(el.tag) in ('paramdecl', 'vardecl') and el.get('declID')
    }
    types, dims = {}, {}
    for el in root.iter():
        tag = strip(el.tag)
        if tag == 'uniform' and el.get('symbolName'):
            d = decls.get(el.get('declID'))
            if d is not None:
                types[el.get('symbolName')] = d.get('type', '')
        elif tag == 'sampler' and el.get('symbolName'):
            dims[el.get('symbolName')] = SAMPLER_DIMS.get(el.get('samplerClass'), 2)
    return types, dims


def bindings(gxp: bytes, sdb: str):
    """The 5.3 PS Vita binding records of a program: (source map, channels, uniforms, samplers), uniforms as
    [(record name, GXP name, rows, columns, is matrix, array element)] in index order."""
    params = gxp_params(gxp)
    types, dims = sdb_types(sdb)
    channels = {}
    for p in params:
        if p['cat'] != 'attr':
            continue
        if p['sem'] == TEXCOORD:
            pair = (3 + p['semidx'], 4 + p['semidx'])
        elif p['sem'] in SEMANTICS:
            pair = SEMANTICS[p['sem']]
        else:
            raise ValueError(f'vertex input {p["name"]} with GXP semantic {p["sem"]}')
        channels[pair[1]] = pair
    pairs = [channels[t] for t in sorted(channels)]
    source_map = sum(1 << s for s in {s for s, _ in pairs})
    uniforms = []  # (record name, extra-list name, rows, columns, matrix)
    for p in reversed([p for p in params if p['cat'] == 'uniform']):
        declared = re.sub(r'\[.*', '', types.get(p['name'], ''))
        matrix = bool(re.search(r'\dx\d$', declared)) or (
            not declared
            and p['comps'] == 4
            and p['arr'] % 4 == 0
            and p['arr'] >= 4
            and p['name'].startswith(('glstate', '_Object', '_World', 'unity_World', 'unity_Matrix', '_Camera'))
        )
        if matrix:
            count = max(1, p['arr'] // 4)
            for k in range(count):
                uniforms.append((p['name'] + (str(k) if count > 1 else ''), p['name'], 4, 4, True, k))
        else:
            count = p['arr']
            cols = 1 if p['comps'] == 1 else p['comps']
            for k in range(count):
                uniforms.append((p['name'] + (str(k) if count > 1 else ''), p['name'], 1, cols, False, k))
    samplers = [(p['res'], p['name'], dims.get(p['name'], 2)) for p in reversed(params) if p['cat'] == 'sampler']
    return source_map, pairs, uniforms, samplers


# ------------------------------------------------------------------ the blob


def lstr(s: str) -> bytes:
    b = s.encode()
    return struct.pack('<I', len(b)) + b + b'\0' * (-len(b) % 4)


def entry_bytes(kind: int, keywords, gxp: bytes, sdb: str) -> bytes:
    source_map, pairs, uniforms, samplers = bindings(gxp, sdb)
    extra = b''.join(struct.pack('<II', u[5], len(u[1]) + 1) + u[1].encode() + b'\0' for u in uniforms)
    code = struct.pack('<III', source_map, len(gxp), len(extra)) + gxp + extra
    out = struct.pack('<5i', VERSION, kind, 0, 0, 0)
    out += struct.pack('<I', len(keywords)) + b''.join(lstr(k) for k in keywords)
    out += struct.pack('<I', len(code)) + code + b'\0' * (-len(code) % 4)
    out += (
        struct.pack('<I', source_map) + struct.pack('<I', len(pairs)) + b''.join(struct.pack('<ii', *p) for p in pairs)
    )
    indexed = list(enumerate(uniforms))
    ordered = [x for x in indexed if not x[1][4]] + [x for x in indexed if x[1][4]]  # vectors, then matrices
    out += struct.pack('<I', 1) + lstr('') + struct.pack('<I', 0) + struct.pack('<I', len(ordered))
    for index, (name, _, rows, cols, matrix, _) in ordered:
        out += lstr(name) + struct.pack('<6i', 0, rows, cols, int(matrix), 1, index)
    out += struct.pack('<I', len(samplers))
    for res, name, dim in samplers:
        out += lstr(name) + struct.pack('<3i', 0, res, (res << 8) | dim)
    return out


def blob(entries: list[bytes]):
    """(LZ4 bytes, decompressed size) of a shader's programs."""
    header = 4 + 8 * len(entries)
    table, data, at = [], [], header
    for e in entries:
        table.append(struct.pack('<II', at, len(e)))
        data.append(e)
        at += len(e)
    raw = struct.pack('<I', len(entries)) + b''.join(table) + b''.join(data)
    if not entries:
        return b'', 4
    return lz4.block.compress(raw, mode='high_compression', store_size=False), len(raw)


# ------------------------------------------------------------------ a shader


@dataclass
class Compiled:
    script: str
    blob: bytes
    size: int
    programs: int
    left_out: list  # what couldn't be compiled (surface shaders)


def program_list(stage, indices):
    lines = [f'Program "{stage}" {{']
    for i in indices:
        lines += ['SubProgram "psp2 " {', f'GpuProgramIndex {i}', '}']
    lines.append('}')
    return '\n'.join(lines) + '\n'


def compile_shader(text: str, name: str, include_dir: Path, pool: ThreadPoolExecutor | None = None) -> Compiled:
    layout = scan(text)
    left_out = []
    # what each block compiles to
    jobs = []  # (block index, variant, stage)
    plans = {}
    dropped_subshaders, dropped_passes = set(), set()
    for bi, block in enumerate(layout.blocks):
        if block.pass_index is None:
            try:
                snippet(block.body)
            except SurfaceShader:
                left_out.append(f'SubShader {block.subshader} (a surface shader)')
                dropped_subshaders.add(block.subshader)
                continue
            raise ValueError(f'{name}: a program block outside a Pass')
        p = layout.passes[block.pass_index]
        if (light_mode(text, p.tags_span) or '').lower() == 'deferred':
            dropped_passes.add(block.pass_index)
            continue
        s = snippet(block.body)
        plans[bi] = s
        if s.excluded:
            continue
        src = source_text(block.body, layout.includes)
        for keywords in s.keyword_sets:
            for stage in ('vp', 'fp'):
                jobs.append((bi, tuple(keywords), stage, src, s))

    def run(job):
        bi, keywords, stage, src, s = job
        return job, compile_program(
            src, stage, s.vertex if stage == 'vp' else s.fragment, s.target, keywords, include_dir
        )

    results = {}
    mapped = (pool.map if pool else map)(run, jobs)
    for (bi, keywords, stage, _, _), out in mapped:
        results[(bi, keywords, stage)] = out
    entries, replacement = [], {}
    for bi in sorted(plans):
        s = plans[bi]
        lists = {}
        for stage, kind in (('vp', VERTEX), ('fp', FRAGMENT)):
            indices = []
            if not s.excluded:
                for keywords in s.keyword_sets:
                    gxp, sdb = results[(bi, tuple(keywords), stage)]
                    indices.append(len(entries))
                    entries.append(entry_bytes(kind, keywords, gxp, sdb))
            lists[stage] = indices
        gpu_id = int(hashlib.sha1(f'{name}:{bi}'.encode()).hexdigest()[:5], 16) % 300000 + 1
        block = layout.blocks[bi]
        indent = re.match(r'[ \t]*', text[block.start :]).group(0)
        replacement[bi] = (
            f'{indent}GpuProgramID {gpu_id}\n' + program_list('vp', lists['vp']) + program_list('fp', lists['fp'])
        )
    # the text: cut and replace from the end back, so earlier offsets hold
    edits = []  # (start, end, new text)
    for start, end, _ in layout.includes:
        edits.append((start, end, ''))
    for si in dropped_subshaders:
        sub = layout.subshaders[si]
        edits.append((sub.start, line_end(text, sub.end - 1), ''))
    for pi in dropped_passes:
        p = layout.passes[pi]
        edits.append((p.start, line_end(text, p.end - 1), ''))
    for bi, new in replacement.items():
        b = layout.blocks[bi]
        edits.append((b.start, b.end, new))
    for pi, p in enumerate(layout.passes):
        if pi in dropped_passes or p.subshader in dropped_subshaders:
            continue
        own = tag_pairs(text[p.tags_span[0] : p.tags_span[1]]) if p.tags_span else []
        inherited = tag_pairs(layout.subshaders[p.subshader].tags) if p.subshader >= 0 else []
        keys = {k.lower() for k, _ in own}
        merged = own + [(k, v) for k, v in inherited if k.lower() not in keys]
        if not merged:
            continue
        if p.tags_span:
            indent = re.match(r'[ \t]*', text[p.tags_span[0] :]).group(0)
            edits.append((p.tags_span[0], p.tags_span[1], f'{indent}{format_tags(merged)}\n'))
        else:  # after the pass's Name, where the editor writes its tags
            at = line_end(text, p.start)
            name = re.match(r'[ \t]*Name "[^"]*"[^\n]*\n', text[at:])
            at += name.end() if name else 0
            edits.append((at, at, f'  {format_tags(merged)}\n'))
    for si, sub in enumerate(layout.subshaders):
        if si in dropped_subshaders or not sub.tags_span:
            continue
        edits.append((*sub.tags_span, format_tags(tag_pairs(sub.tags))))
    out = text
    for start, end, new in sorted(edits, key=lambda e: (e[0], e[1]), reverse=True):
        out = out[:start] + new + out[end:]
    # as the editor writes the text: no comment lines, and 'SubShader { '
    out = re.sub(r'^[ \t]*//[^\n]*\n', '', out, flags=re.MULTILINE)
    out = re.sub(r'^SubShader \{[ \t]*$', 'SubShader { ', out, flags=re.MULTILINE)
    data, size = blob(entries)
    return Compiled(out, data, size, len(entries), left_out)


def strip_programs(script: str) -> str:
    """A compiled 5.3 text with every program list emptied (a shader whose programs can't be made for the PS Vita:
    its passes then run nowhere and the player falls back past it)."""
    out, i = [], 0
    for m in re.finditer(r'Program "(vp|fp)" \{', script):
        if m.start() < i:
            continue
        depth, j = 0, m.end() - 1
        while True:
            if script[j] == '{':
                depth += 1
            elif script[j] == '}':
                depth -= 1
                if depth == 0:
                    break
            j += 1
        out.append(script[i : m.start()] + f'Program "{m.group(1)}" {{\n}}')
        i = j + 1
    out.append(script[i:])
    return ''.join(out)
