"""ShaderLab source for one of the game's serialized shaders, from its Unity 5.3 form.

Unity 5.3 keeps a compiled shader's ShaderLab as text (m_Script): properties, tags, render state, with
each pass's programs replaced by `GpuProgramID n` and `Program "vp" { SubProgram "d3d9 " { GpuProgramIndex i }
... }` blocks that point into m_SubProgramBlob (blob.py). The text is kept as it is, apart from the tag
names (5.3 upper-cases the ones it knows) and the program blocks, which become a CGPROGRAM: every keyword
variant's Direct3D 9 vertex and pixel programs translated by d3d9.py, each under its own #if.

Adapted from butcher-vita's tools/downgrade/shader_rules.py, which read Unity 5.5's parsed form and
targeted 2018.2. Here the target is 5.3.6p5 itself, so Unity's built-in names (glstate_matrix_mvp,
_Object2World, unity_LightColor[8]...) stay as they are.
"""

import itertools
import re
from dataclasses import dataclass, field

import blob
import d3d9

# Unity 5.3's compiled text keeps the tags it knows upper-cased.
TAG_NAMES = {
    name.upper(): name
    for name in (
        'Queue', 'IgnoreProjector', 'RenderType', 'LightMode', 'PreviewType', 'CanUseSpriteAtlas', 'DisableBatching',
        'ForceNoShadowCasting', 'RequireOptions', 'ShadowSupport',
    )
}  # fmt: skip
# Unity 5.3's names for built-in matrices that Unity 2018.2 computes or names differently (from butcher-vita).
BUILTIN_RENAMES = {
    'glstate_matrix_mvp': 'UNITY_MATRIX_MVP',
    'glstate_matrix_modelview0': 'UNITY_MATRIX_MV',
    'glstate_matrix_invtrans_modelview0': 'UNITY_MATRIX_IT_MV',
    'glstate_matrix_transpose_modelview0': 'UNITY_MATRIX_T_MV',
    '_Object2World': 'unity_ObjectToWorld',
    '_World2Object': 'unity_WorldToObject',
}
# 2018.2's UNITY_MATRIX_MVP is the product of these two (UnityShaderVariables.cginc).
FUSED = {'UNITY_MATRIX_MVP': ('unity_MatrixVP', 'unity_ObjectToWorld')}

# Binding records' texture dimension (low byte of the record's last int): the sampler type.
SAMPLER_KINDS = {2: ('2d', 'sampler2D'), 3: ('volume', 'sampler3D'), 4: ('cube', 'samplerCUBE')}
UNIFORM_TYPE = r'(?:float|half|fixed|int|uint|bool)\w*'


class Failure(Exception):
    """A shader, pass or variant the translator can't write."""


# ---------------------------------------------------------------- the target's built-in uniforms


@dataclass
class Builtins:
    """Uniforms that Unity 5.3 declares in the includes every CGPROGRAM gets."""

    names: set  # plain uniforms
    arrays: set  # array uniforms (unity_LightColor[8]): the binding records name their elements X0, X1...
    macro_textures: dict  # {texture: '2D' or 'CUBE'} declared with UNITY_DECLARE_TEX*: sampled with the macros


def builtin_uniforms(cgincludes):
    declaration = re.compile(rf'^\s*(?:uniform\s+)?{UNIFORM_TYPE}\s+(\w+)\s*(\[[^\]]*\])?\s*;', re.MULTILINE)
    textures = re.compile(r'^\s*UNITY_DECLARE_TEX(2D|CUBE)(?:_NOSAMPLER)?\((\w+)\)', re.MULTILINE)
    names, arrays, macro_textures = set(), set(), {}
    for name in ('HLSLSupport.cginc', 'UnityShaderVariables.cginc'):
        source = (cgincludes / name).read_text(encoding='utf-8')
        for uniform, array in declaration.findall(source):
            (arrays if array else names).add(uniform)
        macro_textures.update({texture: kind for kind, texture in textures.findall(source)})
    # Declared several to a line in UnityShaderVariables ("half3 unity_LightColor0, unity_LightColor1, ...").
    for line in re.findall(rf'^\s*{UNIFORM_TYPE}\s+(\w+(?:\s*,\s*\w+)+)\s*;', source, re.MULTILINE):
        names.update(n.strip() for n in line.split(','))
    return Builtins(names, arrays, macro_textures)


# ---------------------------------------------------------------- the m_Script text


@dataclass
class ProgramBlock:
    start: int  # the GpuProgramID line's start
    end: int  # after the last Program block
    stages: dict  # {'vp': [(platform, index)], 'fp': [...]}


def matching_brace(text, at):
    """The index after the } that closes the { at text[at]."""
    depth, quoted = 0, False
    for i in range(at, len(text)):
        c = text[i]
        if c == '"':
            quoted = not quoted
        elif not quoted and c == '{':
            depth += 1
        elif not quoted and c == '}':
            depth -= 1
            if depth == 0:
                return i + 1
    raise Failure('unbalanced braces in the shader text')


def program_blocks(script):
    blocks = []
    for match in re.finditer(r'^[ \t]*GpuProgramID \d+[ \t]*\n', script, re.MULTILINE):
        at, stages = match.end(), {}
        while True:
            program = re.compile(r'[ \t]*Program "(\w+)" \{').match(script, at)
            if not program:
                break
            end = matching_brace(script, program.end() - 1)
            body = script[program.end() : end - 1]
            stages[program.group(1)] = [
                (platform.strip(), int(index))
                for platform, index in re.findall(r'SubProgram "([^"]*)" \{\s*GpuProgramIndex (\d+)\s*\}', body)
            ]
            at = end
            while at < len(script) and script[at] == '\n':
                at += 1
        blocks.append(ProgramBlock(match.start(), at, stages))
    return blocks


def canonical_tags(script):
    def tags(match):
        return re.sub(r'"([^"]+)"=', lambda m: f'"{TAG_NAMES.get(m.group(1), m.group(1))}"=', match.group(0))

    return re.sub(r'Tags \{[^}\n]*\}', tags, script)


# ---------------------------------------------------------------- bindings


def bindings(sub: blob.SubProgram, builtins: Builtins, declarations):
    """d3d9.Bindings of a Direct3D 9 subprogram from its binding records; adds the uniforms it reads to
    declarations ({name: (kind, components, array size)}, kind None for the target's own)."""
    constants, rows, samplers, arrays, integers = {}, {}, {}, {}, {}

    def declare(name, kind, size, count=0):
        if name in builtins.names or name in builtins.arrays or name in builtins.macro_textures:
            kind = None
        previous = declarations.get(name, (kind, size, count))
        if previous[0] != kind or previous[2] != count:
            raise Failure(f'uniform {name} bound as {previous} and as {(kind, size, count)}')
        declarations[name] = (kind, max(size, previous[1]), count)

    groups = dict(sub.groups)
    plain = groups.pop('', [])
    if groups:
        raise Failure(f'a Direct3D 9 program with constant buffers {sorted(groups)}')
    for param in plain:
        name = param.name
        renamed = BUILTIN_RENAMES.get(name, name)
        element = re.fullmatch(r'(\w+?)(\d+)', name)
        if param.matrix:
            if param.array > 1:
                raise Failure(f'matrix array {name}')
            declare(renamed, None if name in BUILTIN_RENAMES else 'matrix', param.rows)
            for row in range(param.rows):
                rows[param.index + row] = (renamed, row)
            continue
        if param.type == 1:  # int (loop counters: unity_VertexLightParams)
            declare(name, 'int', param.columns)
            padding = ', 0' * (4 - param.columns)
            integers[param.index] = name if param.columns == 4 else f'int4({name}{padding})'
            continue
        if param.type != 0:
            raise Failure(f'bool uniform {name}')
        dim, count = param.columns, param.array if param.array > 1 else 0
        if element and element.group(1) in builtins.arrays:
            # unity_LightColor0..7: elements of the target's unity_LightColor[8].
            stem, index = element.group(1), int(element.group(2))
            declare(stem, None, 4, 0)
            value = f'{stem}[{index}]'
            constants[param.index] = value if dim == 4 else f'float4({value}.{"xyzw"[:dim]}{", 0" * (4 - dim)})'
            arrays[param.index] = (stem, index)
            continue
        declare(name, 'vector', dim, count)
        padding = ', 0' * (4 - dim)
        for item in range(max(count, 1)):
            value = f'{name}[{item}]' if count else name
            constants[param.index + item] = value if dim == 4 else f'float4({value}.{"xyzw"[:dim]}{padding})'
            if count:
                arrays[param.index + item] = (name, item)
    for resource in sub.resources:
        if resource.type != 0:
            raise Failure(f'a Direct3D 9 program with a buffer {resource.name}')
        dimension = resource.extra & 0xFF
        if dimension not in SAMPLER_KINDS:
            raise Failure(f'texture {resource.name} of dimension {dimension}')
        kind, sampler = SAMPLER_KINDS[dimension]
        declare(resource.name, sampler, 1)
        macro = builtins.macro_textures.get(resource.name)
        samplers[resource.index] = (resource.name, kind, macro)
    return d3d9.Bindings(constants, rows, samplers, FUSED, arrays, integers)


def check_constant_table(program, binding, label):
    """The compiler's own record of the program's constants (CTAB) against Unity's binding records."""
    for (register_set, register), name in program.constants.items():
        if register_set == 3:
            bound = binding.samplers.get(register, (None,))[0]
        elif register_set == 1:
            bound = binding.integers.get(register)
            bound = bound and re.match(r'(?:int4\()?(\w+)', bound)[1]
        elif register_set == 2:
            bound = binding.rows.get(register, (None,))[0] or binding.constants.get(register)
            bound = bound and re.match(r'(?:float4\()?(\w+)', bound)[1]
        else:
            continue
        if BUILTIN_RENAMES.get(name, name) != bound:
            raise Failure(f'{label}: the program names register {register} {name}, the binding records {bound}')


# ---------------------------------------------------------------- programs


@dataclass
class PassResult:
    lines: list
    variants: list = field(default_factory=list)  # keyword sets translated
    skipped: list = field(default_factory=list)  # (keyword set, reason)


def stage_variants(entries, subs, builtins, declarations, label):
    """{keywords: (d3d9.Program, d3d9.Bindings)} of one stage's Direct3D 9 subprograms."""
    found = {}
    for platform, index in entries:
        if platform != 'd3d9':
            continue
        sub = subs[index]
        if sub.keywords in found:
            raise Failure(f'{label}: two Direct3D 9 programs for keywords {sorted(sub.keywords)}')
        program = d3d9.parse(sub.code)
        binding = bindings(sub, builtins, declarations.setdefault(sub.keywords, {}))
        check_constant_table(program, binding, label)
        found[sub.keywords] = (program, binding)
    if not found and entries:
        raise Failure(f'{label}: no Direct3D 9 program (platforms {sorted({p for p, _ in entries})})')
    return found


# ps_2_0 allows 64 arithmetic slots. Translations of programs with more instructions than this can go over.
PS20_NEAR_LIMIT = 40
TEXTURE_OPS = {'texld', 'texldl', 'texldd', 'texkill', 'dcl', 'def', 'defi', 'defb', 'nop'}


def arithmetic(program):
    """A program's arithmetic instruction count, roughly as Direct3D 9 counts slots."""
    return sum(i.name not in TEXTURE_OPS for i in program.instructions)


def keyword_groups(variants):
    """[(keywords, whether none of them is a variant too)]: multi_compile lines whose combinations
    include every variant; keywords that no variant has together share a line. Returns the lines and
    the combinations they make that aren't variants."""
    keywords = sorted(set().union(*variants))
    groups = []
    for keyword in keywords:
        for group in groups:
            if not any({keyword, other} <= variant for other in group for variant in variants):
                group.append(keyword)
                break
        else:
            groups.append([keyword])
    groups = [(group, any(not set(group) & variant for variant in variants)) for group in groups]
    options = [([None] if off else []) + group for group, off in groups]
    made = {frozenset(k for k in combination if k) for combination in itertools.product(*options)}
    return groups, made - set(variants)


def condition(variant, groups):
    parts = []
    for group, _off in groups:
        present = [k for k in group if k in variant]
        parts += [f'defined({present[0]})'] if present else [f'!defined({k})' for k in group]
    return ' && '.join(parts) or '1'


def nearest(combination, variants):
    """The variant Unity would pick for a keyword set that has none of its own: the one that shares
    the most keywords with it, then the one with the fewest others."""
    return max(variants, key=lambda v: (len(v & combination), -len(v - combination), sorted(v)))


def subset_match(keywords, programs):
    """The keyword set of the program that a stage runs for keywords: the same set, or else the largest
    that keywords contain."""
    if keywords in programs:
        return keywords
    inside = [k for k in programs if k <= keywords]
    return max(inside, key=lambda k: (len(k), sorted(k))) if inside else None


def struct_lines(name, fields, vertex_input=False):
    lines = [f'struct {name} {{']
    lines += [f'    float4 {d3d9.field_name(s)} : {d3d9.struct_semantic(s, vertex_input)};' for s in fields]
    return [*lines, '};']


def variant_source(vertex, pixel, label):
    vs, ps = d3d9.translate(*vertex), d3d9.translate(*pixel)
    missing = set(ps.inputs) - set(vs.outputs)
    if missing:
        raise Failure(f'{label}: the pixel program reads {sorted(missing)}, which the vertex program does not write')
    outputs = sorted(vs.outputs, key=lambda s: (s != 'POSITION0', s))
    lines = struct_lines('mrb_appdata', sorted(vs.inputs), vertex_input=True) + struct_lines('mrb_v2f', outputs)
    lines += ['mrb_v2f vert(mrb_appdata i)', '{', '    mrb_v2f o;']
    lines += [f'    o.{d3d9.field_name(s)} = 0;' for s in outputs]
    lines += [*vs.lines, '    return o;', '}']
    targets = sorted(ps.outputs)
    if targets in ([], ['COLOR0']):
        lines += ['float4 frag(mrb_v2f i) : SV_Target', '{', *ps.lines, '    return oC0;', '}']
        return lines
    # Several render targets (the deferred passes' G-buffer).
    lines += ['struct mrb_targets {', *(f'    float4 {s.lower()} : SV_Target{s[5:]};' for s in targets), '};']
    lines += ['mrb_targets frag(mrb_v2f i)', '{', *ps.lines, '    mrb_targets t;']
    lines += [*(f'    t.{s.lower()} = {ps.outputs[s]};' for s in targets), '    return t;', '}']
    return lines


def declaration(name, kind, size, count):
    if kind == 'vector':
        return f'{"float" if size == 1 else f"float{size}"} {name}{f"[{count}]" if count else ""};'
    if kind == 'int':
        return f'{"int" if size == 1 else f"int{size}"} {name};'
    if kind == 'matrix':
        return 'float4x4 ' + name + ';'
    return f'{kind} {name};'


def program_source(block, subs, builtins, label):
    """A pass's CGPROGRAM, and the variants it holds."""
    declarations = {}  # {keywords: {uniform: (kind, size, count)}}
    vertices = stage_variants(block.stages.get('vp', []), subs, builtins, declarations, label + ' vp')
    pixels = stage_variants(block.stages.get('fp', []), subs, builtins, declarations, label + ' fp')
    if not vertices or not pixels:
        raise Failure(f'{label}: a pass without both a vertex and a pixel program')
    result = PassResult([])
    variants = []
    for keywords in sorted(set(vertices) | set(pixels), key=lambda v: (-len(v), sorted(v))):
        # Unity 5.3 leaves out a stage's program for a keyword that only the other stage reads
        # (VERTEXLIGHT_ON has vertex programs only): that stage runs its program for the other keywords.
        vertex, pixel = subset_match(keywords, vertices), subset_match(keywords, pixels)
        if vertex is None or pixel is None:
            result.skipped.append((keywords, f'no {"vertex" if vertex is None else "pixel"} program for it'))
            continue
        try:
            source = variant_source(vertices[vertex], pixels[pixel], label)
        except (d3d9.Unsupported, Failure) as error:
            result.skipped.append((keywords, str(error)))
            continue
        variants.append((keywords, source))
    if not variants:
        reasons = '; '.join(f'{sorted(k)}: {r}' for k, r in result.skipped)
        raise Failure(f'{label}: no variant translated ({reasons})')
    keyword_sets = [k for k, _ in variants]
    # A uniform the variants declare alike is declared once (as wide as the widest); one they declare
    # differently (_LightTexture0: a cube map for POINT_COOKIE, a 2D texture for SPOT) in each variant.
    shared, differing = {}, set()
    for keywords in keyword_sets:
        for name, (kind, size, count) in declarations[keywords].items():
            previous = shared.setdefault(name, (kind, size, count))
            if (previous[0], previous[2]) != (kind, count):
                differing.add(name)
            shared[name] = (kind, max(size, previous[1]), count)
    groups, extra = keyword_groups(keyword_sets)
    model = max(p.major for p, _ in [*vertices.values(), *pixels.values()])
    if model == 2 and any(arithmetic(p) > PS20_NEAR_LIMIT for p, _ in pixels.values()):
        # The translation can take more instruction slots than the game's program did (47 became 65), and
        # ps_2_0 has 64: such programs get shader model 3 on Direct3D 9. The PS Vita has no such limit.
        model = 3
    lines = ['CGPROGRAM', '#pragma vertex vert', '#pragma fragment frag', f'#pragma target {model}.0']
    if any('struct mrb_targets {' in source for _, source in variants):
        # Several render targets (the surface shaders' Deferred pass). Unity's generated source leaves this
        # pass out where there are none (exclude_renderers nomrt), and the PS Vita has none.
        lines.append('#pragma exclude_renderers psp2')
    lines += [f'#pragma multi_compile {"__ " if off else ""}{" ".join(group)}' for group, off in groups]
    volumes = [name for name, found in sorted(shared.items()) if found[0] == 'sampler3D']
    if volumes:
        # The PS Vita has no 3D textures (psp2cgc: "does not support '3D' samplers"). There a 3D lookup
        # returns its coordinate, as an identity lookup table would: the Colorful LUT effect does nothing.
        lines += ['#if defined(SHADER_API_PSP2)', '#define MRB_TEX3D(t, c) float4((c).xyz, 1.0)', '#else']
        lines += [f'sampler3D {name};' for name in volumes]
        lines += ['#define MRB_TEX3D(t, c) tex3D(t, c)', '#endif']
    lines += [
        declaration(name, *found)
        for name, found in sorted(shared.items())
        if found[0] not in (None, 'sampler3D') and name not in differing
    ]
    # Combinations of the multi_compile lines that the game had no program for (Unity skipped them, or
    # the translator did): they take the closest variant's program.
    fallback = {}
    for combination in sorted(extra, key=sorted):
        fallback.setdefault(nearest(combination, keyword_sets), []).append(combination)
    for index, (keywords, source) in enumerate(variants):
        if len(variants) > 1:
            tests = [condition(keywords, groups), *(condition(c, groups) for c in fallback.get(keywords, []))]
            test = ' || '.join(f'({t})' for t in tests) if len(tests) > 1 else tests[0]
            lines.append(f'#{"if" if index == 0 else "elif"} {test}')
        lines += [
            declaration(name, *found)
            for name, found in sorted(declarations[keywords].items())
            if found[0] is not None and name in differing
        ]
        lines += source
    if len(variants) > 1:
        lines.append('#endif')
    result.lines = [*lines, 'ENDCG']
    result.variants = keyword_sets
    result.extra = sorted(extra, key=sorted)
    return result


# ---------------------------------------------------------------- the shader


@dataclass
class ShaderResult:
    name: str
    source: str
    passes: list  # [PassResult]


def shaderlab(tree, builtins):
    """ShaderLab source of a serialized Unity 5.3 shader (UnityPy's type tree)."""
    script = tree['m_Script']
    match = re.match(r'\s*Shader "([^"]*)"', script)
    if not match:
        raise Failure('m_Script does not start with Shader "<name>"')
    name = match.group(1)
    subs = blob.subprograms(tree)
    pieces, at, passes = [], 0, []
    for number, block in enumerate(program_blocks(script)):
        pieces.append(script[at : block.start])
        indent = re.match(r'[ \t]*', script[block.start :]).group(0)
        result = program_source(block, subs, builtins, f'{name} pass {number}')
        pieces.append(''.join(indent + line + '\n' for line in result.lines))
        passes.append(result)
        at = block.end
    pieces.append(script[at:])
    source = vita_without_grabpass(canonical_tags(''.join(pieces)))
    if 'GpuProgramIndex' in source:
        raise Failure('program blocks left in the text')
    return ShaderResult(name, source, passes)


# The PS Vita SubShader that stands in for one with a GrabPass. Every vertex lands outside the clip volume,
# so the GPU clips the whole draw: it costs a vertex program per vertex and no pixels.
VITA_INVISIBLE = """SubShader {{
{header} // PS Vita: Unity 5.3's PS Vita player rejects the GrabPass SubShader above ("Shader Unsupported ...
 // Setting to default shader"), and a framebuffer copy per draw is too slow there anyway. This one draws
 // nothing (see docs/shaders.md: the game's only use, Custom/Distortion's rain, moves pixels by one or less).
 Pass {{
  ZWrite Off
  ColorMask 0
  CGPROGRAM
  #pragma vertex vert
  #pragma fragment frag
  float4 vert(float4 position : POSITION) : SV_POSITION {{ return float4(2.0, 2.0, 2.0, 1.0); }}
  float4 frag() : SV_Target {{ return 0; }}
  ENDCG
 }}
}}
"""


def vita_without_grabpass(source):
    """SubShaders with a GrabPass are left out of the PS Vita build (exclude_renderers psp2), and a
    SubShader that draws nothing follows each. Unity runs the first SubShader a platform supports: Direct3D
    keeps the GrabPass, the PS Vita gets the second. The second compiles everywhere, so that an editor
    without a GPU (-nographics) has one it supports too, instead of warning "Shader Unsupported"."""
    pieces, at = [], 0
    for match in re.finditer(r'^SubShader \{', source, re.MULTILINE):
        if match.start() < at:
            continue
        end = matching_brace(source, match.end() - 1)
        block = source[match.start() : end]
        if not re.search(r'^\s*GrabPass \{', block, re.MULTILINE):
            continue
        block = re.sub(r'^([ \t]*)CGPROGRAM\n', r'\g<0>\1#pragma exclude_renderers psp2\n', block, flags=re.MULTILINE)
        first = re.search(r'^\s*(?:Pass|GrabPass|UsePass)\b', block, re.MULTILINE)
        header = ''.join(
            line + '\n' for line in block[: first.start()].splitlines() if re.match(r'\s*(?:LOD|Tags)\b', line)
        )
        pieces += [source[at : match.start()], block, '\n', VITA_INVISIBLE.format(header=header)]
        at = end + (1 if source[end : end + 1] == '\n' else 0)
    pieces.append(source[at:])
    return ''.join(pieces)
