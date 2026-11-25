"""Direct3D 9 shader bytecode (vs/ps 2.0 and 3.0): a parser, a disassembler for the generated
source's comments, and a translator to HLSL/Cg that Unity 5.3.6p5 compiles for the PS Vita and Windows.

Copied from butcher-vita's tools/downgrade/d3d9.py (which targets Unity 2018.2) and extended for the
programs Mother Russia Bleeds has that Butcher's didn't: loop/endloop with aL, constants indexed by aL,
3D textures. Unity 5.3 keeps a d3d9 program for every variant of the game's shaders, and that format is plain:
a version token, then one token per instruction followed by its parameters (Microsoft's "Direct3D 9
shader codes" documentation, D3D9Types.h's D3DSHADER_* definitions).
The translator writes each instruction as one HLSL statement over float4 registers, so the result
reads like the disassembly it comes from.
"""

import math
import struct
from dataclasses import dataclass, field

# Register types (D3DSHADER_PARAM_REGISTER_TYPE).
TEMP, INPUT, CONST, ADDR, RASTOUT, ATTROUT, OUTPUT, CONSTINT, COLOROUT, DEPTHOUT, SAMPLER = range(11)
CONSTBOOL, LOOP, MISCTYPE, PREDICATE = 14, 15, 17, 19
TEXTURE = ADDR  # the pixel shaders' t# registers share the vertex shaders' a0 code

OPCODES = {
    0: 'nop', 1: 'mov', 2: 'add', 3: 'sub', 4: 'mad', 5: 'mul', 6: 'rcp', 7: 'rsq', 8: 'dp3', 9: 'dp4',
    10: 'min', 11: 'max', 12: 'slt', 13: 'sge', 14: 'exp', 15: 'log', 16: 'lit', 17: 'dst', 18: 'lrp',
    19: 'frc', 20: 'm4x4', 21: 'm4x3', 22: 'm3x4', 23: 'm3x3', 24: 'm3x2', 25: 'call', 26: 'callnz',
    27: 'loop', 28: 'ret', 29: 'endloop', 30: 'label', 31: 'dcl', 32: 'pow', 33: 'crs', 34: 'sgn',
    35: 'abs', 36: 'nrm', 37: 'sincos', 38: 'rep', 39: 'endrep', 40: 'if', 41: 'ifc', 42: 'else',
    43: 'endif', 44: 'break', 45: 'breakc', 46: 'mova', 47: 'defb', 48: 'defi', 64: 'texcoord',
    65: 'texkill', 66: 'texld', 78: 'expp', 79: 'logp', 80: 'cnd', 81: 'def', 88: 'cmp', 90: 'dp2add',
    91: 'dsx', 92: 'dsy', 93: 'texldd', 94: 'setp', 95: 'texldl', 96: 'breakp',
}  # fmt: skip
# Instructions whose first parameter is a destination; the others (if, rep, texkill's operand aside) have only sources.
NO_DESTINATION = {'nop', 'call', 'callnz', 'loop', 'ret', 'endloop', 'label', 'rep', 'endrep', 'if', 'ifc', 'else',
                  'endif', 'break', 'breakc', 'breakp'}  # fmt: skip
COMPARISONS = {1: '>', 2: '==', 3: '>=', 4: '<', 5: '!=', 6: '<='}
# Declaration usages (D3DDECLUSAGE) and the HLSL semantics they stand for.
USAGES = {0: 'POSITION', 1: 'BLENDWEIGHT', 2: 'BLENDINDICES', 3: 'NORMAL', 4: 'PSIZE', 5: 'TEXCOORD',
          6: 'TANGENT', 7: 'BINORMAL', 8: 'TESSFACTOR', 9: 'POSITIONT', 10: 'COLOR', 11: 'FOG', 12: 'DEPTH',
          13: 'SAMPLE'}  # fmt: skip
SAMPLER_TYPES = {2: '2d', 3: 'cube', 4: 'volume'}
COMPONENTS = 'xyzw'


class Unsupported(ValueError):
    """Bytecode the translator has no rule for: the shader stops the build rather than draw wrongly."""


@dataclass
class Param:
    """A register operand: for a destination, mask is its write mask; for a source, swizzle the four
    components it reads, in order."""

    kind: int
    number: int
    mask: str = 'xyzw'
    swizzle: str = 'xyzw'
    modifier: int = 0  # source modifier (D3DSPSM_*), or destination modifier bits (1 saturate, 2 partial, 4 centroid)
    relative: 'Param | None' = None  # the address register of a relative operand (c[a0.x + n])

    @property
    def saturate(self):
        return bool(self.modifier & 1)


@dataclass
class Instruction:
    name: str
    controls: int  # the opcode token's bits 16-23: texld's project/bias flag, ifc's comparison
    dst: Param | None = None
    srcs: list = field(default_factory=list)
    predicate: Param | None = None
    usage: str | None = None  # dcl: the semantic, with its index
    sampler: str | None = None  # dcl of a sampler: 2d, cube or volume
    values: tuple = ()  # def, defi, defb: the constant


@dataclass
class Program:
    pixel: bool
    major: int
    minor: int
    instructions: list
    constants: dict  # the CTAB comment's {register set and index: name}, Unity's own record aside

    @property
    def profile(self):
        return f'{"ps" if self.pixel else "vs"}_{self.major}_{self.minor}'


def register_type(token):
    return ((token >> 28) & 7) | ((token >> 8) & 0x18)


def parse(code: bytes) -> Program:
    words = struct.unpack(f'<{len(code) // 4}I', code[: len(code) // 4 * 4])
    version = words[0]
    if version >> 16 not in (0xFFFE, 0xFFFF):
        raise Unsupported(f'not Direct3D 9 bytecode (version token {version:#x})')
    pixel, major, minor = version >> 16 == 0xFFFF, (version >> 8) & 0xFF, version & 0xFF
    if major < 2:
        raise Unsupported(f'shader model {major}.{minor}: the translator reads 2.0 and up')
    instructions, constants = [], {}
    at = 1
    while at < len(words):
        token = words[at]
        opcode = token & 0xFFFF
        if opcode == 0xFFFF:
            break
        if opcode == 0xFFFE:
            length = (token >> 16) & 0x7FFF
            comment = code[(at + 1) * 4 : (at + 1 + length) * 4]
            if comment[:4] == b'CTAB':
                constants.update(constant_table(comment[4:]))
            at += 1 + length
            continue
        length = (token >> 24) & 0xF
        body = words[at + 1 : at + 1 + length]
        at += 1 + length
        name = OPCODES.get(opcode)
        if name is None:
            raise Unsupported(f'unknown opcode {opcode} in {"ps" if pixel else "vs"}_{major}_{minor}')
        instruction = Instruction(name, (token >> 16) & 0xFF)
        instructions.append(instruction)
        index = 0
        if name == 'dcl':
            usage = body[0]
            instruction.dst = destination(body[1])
            kind, number = instruction.dst.kind, instruction.dst.number
            if kind == SAMPLER:
                instruction.sampler = SAMPLER_TYPES.get((usage >> 27) & 0xF, '2d')
            elif pixel and major < 3:  # ps_2_0's declarations have no usage: v# are colors, t# texture coordinates
                instruction.usage = f'{"COLOR" if kind == INPUT else "TEXCOORD"}{number}'
            else:
                instruction.usage = f'{USAGES[usage & 0x1F]}{(usage >> 16) & 0xF}'
            continue
        if name in ('def', 'defi', 'defb'):
            instruction.dst = destination(body[0])
            raw = body[1:]
            if name == 'def':
                instruction.values = struct.unpack('<4f', struct.pack('<4I', *raw))
            elif name == 'defi':
                instruction.values = struct.unpack('<4i', struct.pack('<4I', *raw))
            else:
                instruction.values = (raw[0],)
            continue
        if name not in NO_DESTINATION:
            instruction.dst = destination(body[0])
            index = 1
            if (body[0] >> 13) & 1:
                raise Unsupported('relative addressing of a destination')
        if token & (1 << 28):  # predicated: the predicate register comes first among the sources
            instruction.predicate, index = source(body, index)
        while index < len(body):
            param, index = source(body, index, vertex_relative=not pixel)
            instruction.srcs.append(param)
    return Program(pixel, major, minor, instructions, constants)


def destination(token):
    mask = ''.join(c for i, c in enumerate(COMPONENTS) if token & (1 << (16 + i)))
    return Param(register_type(token), token & 0x7FF, mask=mask, modifier=(token >> 20) & 0xF)


def source(body, index, vertex_relative=True):
    token = body[index]
    swizzle = ''.join(COMPONENTS[(token >> (16 + 2 * i)) & 3] for i in range(4))
    param = Param(register_type(token), token & 0x7FF, swizzle=swizzle, modifier=(token >> 24) & 0xF)
    index += 1
    if (token >> 13) & 1:
        if vertex_relative:
            # SM2+ relative addressing: the address register follows as a token of its own.
            address = body[index]
            param.relative = Param(register_type(address), address & 0x7FF, swizzle=COMPONENTS[(address >> 16) & 3] * 4)
            index += 1
        else:
            param.relative = Param(LOOP, 0, swizzle='xxxx')  # ps_3_0: only aL
    return param, index


def constant_table(data):
    """The CTAB comment (D3DXSHADER_CONSTANTTABLE): {(register set, register): name}."""
    _size, _creator, _version, count, info = struct.unpack_from('<5I', data, 0)
    found = {}
    for i in range(count):
        name, register_set, register, _count = struct.unpack_from('<IHHH', data, info + i * 20)
        end = data.index(b'\0', name)
        found[(register_set, register)] = data[name:end].decode('ascii')
    return found


# ---------------------------------------------------------------- disassembly

REGISTER_NAMES = {TEMP: 'r', INPUT: 'v', CONST: 'c', CONSTINT: 'i', CONSTBOOL: 'b', SAMPLER: 's', LOOP: 'aL',
                  PREDICATE: 'p', COLOROUT: 'oC', DEPTHOUT: 'oDepth', ATTROUT: 'oD'}  # fmt: skip
SOURCE_MODIFIERS = {0: '{}', 1: '-{}', 2: '{}_bias', 3: '-{}_bias', 4: '{}_bx2', 5: '-{}_bx2', 6: '1-{}',
                    7: '{}_x2', 8: '-{}_x2', 9: '{}_dz', 10: '{}_dw', 11: '{}_abs', 12: '-{}_abs',
                    13: '!{}'}  # fmt: skip


def register_name(param, program):
    kind, number = param.kind, param.number
    if kind == ADDR:
        return f't{number}' if program.pixel else 'a0'
    if kind == RASTOUT:
        return ('oPos', 'oFog', 'oPts')[number]
    if kind == OUTPUT:
        return f'o{number}' if program.major >= 3 else f'oT{number}'
    if kind == MISCTYPE:
        return ('vPos', 'vFace')[number]
    if kind in (LOOP, DEPTHOUT):
        return REGISTER_NAMES[kind]
    name = f'{REGISTER_NAMES[kind]}{number}'
    if param.relative is not None:
        name = (
            f'{REGISTER_NAMES[kind]}[{register_name(param.relative, program)}.{param.relative.swizzle[0]} + {number}]'
        )
    return name


def disassemble_param(param, program, dst=False):
    name = register_name(param, program)
    if dst:
        suffix = '_sat' if param.modifier & 1 else ''
        suffix += '_pp' if param.modifier & 2 else ''
        suffix += '_centroid' if param.modifier & 4 else ''
        return name + ('' if param.mask == 'xyzw' else '.' + param.mask), suffix
    swizzle = param.swizzle
    if swizzle == 'xyzw':
        swizzle = ''
    elif len(set(swizzle)) == 1:
        swizzle = swizzle[0]
    return SOURCE_MODIFIERS[param.modifier].format(name + ('.' + swizzle if swizzle else ''))


def disassemble(instruction, program):
    name = instruction.name
    if name == 'dcl':
        kind = instruction.sampler or (instruction.usage or '').lower()
        return f'dcl_{kind} {disassemble_param(instruction.dst, program, dst=True)[0]}'
    if name in ('def', 'defi', 'defb'):
        values = ', '.join(f'{v:g}' if isinstance(v, float) else str(v) for v in instruction.values)
        return f'{name} {disassemble_param(instruction.dst, program, dst=True)[0]}, {values}'
    if name in ('ifc', 'breakc', 'setp'):
        name += '_' + {1: 'gt', 2: 'eq', 3: 'ge', 4: 'lt', 5: 'ne', 6: 'le'}[instruction.controls]
    if name == 'texld' and instruction.controls:
        name = {1: 'texldp', 2: 'texldb'}[instruction.controls]
    operands = []
    if instruction.dst is not None:
        text, suffix = disassemble_param(instruction.dst, program, dst=True)
        name += suffix
        operands.append(text)
    operands += [disassemble_param(src, program) for src in instruction.srcs]
    predicate = f'({disassemble_param(instruction.predicate, program)}) ' if instruction.predicate else ''
    return predicate + name + (' ' + ', '.join(operands) if operands else '')


def listing(program):
    return [program.profile] + [disassemble(i, program) for i in program.instructions]


# ---------------------------------------------------------------- translation


@dataclass
class Bindings:
    """What a program's constant and sampler registers hold, from Unity's binding records."""

    constants: dict  # c register: its value as an HLSL float4 expression
    rows: dict  # c register: (matrix, row), for the registers that hold a row of a matrix
    # s register: (texture name, kind: 2d, cube or volume, and '2D'/'CUBE' for a texture the target declares
    # with UNITY_DECLARE_TEX*, which is sampled with UNITY_SAMPLE_TEX* so that Direct3D 11 compiles it too)
    samplers: dict
    # {matrix: (outer, inner)}: a matrix the target computes as a product, mul(outer, inner) (Unity 2018's
    # UNITY_MATRIX_MVP). A dp4 with one of its rows is written as dot(outer[row], mul(inner, x)), as Unity's own
    # UnityObjectToClipPos computes it, instead of making the whole product for every vertex.
    fused: dict
    arrays: dict = field(default_factory=dict)  # c register: (array uniform, element), for c[aL + n]
    integers: dict = field(default_factory=dict)  # i register: its value as an int4 expression


@dataclass
class Translation:
    lines: list  # the function body, without its signature and braces
    inputs: dict  # {semantic: field} the program reads from its input struct
    outputs: dict  # {semantic: field} the program writes to its output struct (vertex programs)


# Unity's Direct3D 9 vertex programs end with "mad oPos.xy, r.w, c255, r": the half-pixel offset that Unity
# sets in c255 so Direct3D 9 rasterizes as the other APIs do. Other APIs don't need it: c255 reads as zero.
HALF_PIXEL_REGISTER = 255
# Vertex inputs Unity binds by their semantic without an index.
UNINDEXED_INPUTS = {'POSITION0', 'NORMAL0', 'TANGENT0', 'COLOR0'}
SOURCE_FORMS = {0: '{}', 1: '-{}', 2: '({} - 0.5)', 3: '-({} - 0.5)', 4: '({} * 2.0 - 1.0)', 5: '-({} * 2.0 - 1.0)',
                6: '(1.0 - {})', 7: '({} * 2.0)', 8: '-({} * 2.0)', 11: 'abs({})', 12: '-abs({})',
                13: '!{}'}  # fmt: skip


def struct_semantic(semantic, vertex_input=False):
    if semantic == 'POSITION0' and not vertex_input:
        return 'SV_POSITION'
    if vertex_input and semantic in UNINDEXED_INPUTS:
        return semantic[:-1]
    return semantic


def field_name(semantic):
    return 'position' if semantic == 'POSITION0' else semantic.lower()


def number(value):
    """A float literal that reads back as the same 32-bit float."""
    if not math.isfinite(value):
        raise Unsupported(f'non-finite constant {value}')
    text = f'{value:.9g}'
    return text if any(c in text for c in '.e') else text + '.0'


class Translator:
    def __init__(self, program: Program, bindings: Bindings):
        self.program, self.bindings = program, bindings
        self.inputs, self.outputs, self.locals, self.body = {}, {}, {}, []
        self.matrices = {}  # matrix expression: the local that holds it
        self.declared = {}  # (register type, number): semantic, from the dcl instructions
        self.indent = 1
        self.loop_steps = []

    # ---- operands

    def register(self, param, write=False):
        """The HLSL name of a register (no swizzle)."""
        kind, n, program = param.kind, param.number, self.program
        if param.relative is not None:
            return self.relative(param)
        if kind == TEMP:
            self.locals.setdefault(f'r{n}', f'float4 r{n} = 0;')
            return f'r{n}'
        if kind == CONST:
            return self.constant(n)
        if kind in (CONSTINT, CONSTBOOL):
            name = f'{"i" if kind == CONSTINT else "b"}{n}'
            if name not in self.locals and kind == CONSTINT and n in self.bindings.integers:
                self.locals[name] = f'int4 {name} = {self.bindings.integers[n]};'
            if name not in self.locals:
                raise Unsupported(f'{name} is not defined in the program')
            return name
        if kind == INPUT or (program.pixel and kind == TEXTURE):
            semantic = self.declared.get((kind, n))
            if semantic is None:
                raise Unsupported(f'input {register_name(param, program)} without a declaration')
            self.inputs[semantic] = field_name(semantic)
            return f'i.{field_name(semantic)}'
        if not program.pixel and kind in (RASTOUT, ATTROUT, OUTPUT):
            if kind == RASTOUT:
                if n != 0:
                    raise Unsupported(f'vertex output {register_name(param, program)}')
                semantic = 'POSITION0'
            elif kind == ATTROUT:
                semantic = f'COLOR{n}'
            elif program.major >= 3:
                semantic = self.declared[(kind, n)]
            else:
                semantic = f'TEXCOORD{n}'
            self.outputs[semantic] = field_name(semantic)
            return f'o.{field_name(semantic)}'
        if program.pixel and kind == COLOROUT and n < 4 and write:
            self.locals.setdefault(f'oC{n}', f'float4 oC{n} = 0;')
            self.outputs[f'COLOR{n}'] = f'oC{n}'
            return f'oC{n}'
        raise Unsupported(f'register {register_name(param, program)}')

    def constant(self, n):
        name = f'c{n}'
        if name in self.locals:
            return name
        if n in self.bindings.rows:
            matrix, row = self.bindings.rows[n]
            self.locals[name] = f'float4 {name} = {self.matrix(matrix)}[{row}];'
        elif n in self.bindings.constants:
            self.locals[name] = f'float4 {name} = {self.bindings.constants[n]};'
        elif n == HALF_PIXEL_REGISTER and not self.program.pixel:
            self.locals[name] = f"float4 {name} = 0;  // Direct3D 9's half-pixel offset"
        else:
            raise Unsupported(f'constant register c{n} is neither defined nor bound')
        return name

    def relative(self, param):
        """c[aL + n]: an element of the array uniform bound at c(n)."""
        if param.kind != CONST or param.relative.kind != LOOP:
            raise Unsupported(f'relative addressing of {register_name(param, self.program)}')
        if param.number not in self.bindings.arrays:
            raise Unsupported(f'c[aL + {param.number}] is not an element of an array uniform')
        array, element = self.bindings.arrays[param.number]
        return f'{array}[aL + {element}]'

    def matrix(self, expression):
        """A local copy of a matrix expression (Unity 2018's UNITY_MATRIX_MVP is a product of two)."""
        if expression not in self.matrices:
            local = f'm{len(self.matrices)}'
            self.matrices[expression] = local
            self.locals[local] = f'float4x4 {local} = {expression};'
        return self.matrices[expression]

    def src(self, param, positions):
        """A source operand as an HLSL expression of len(positions) components: the components of its
        swizzle at those positions (a write mask's, or xyz for dp3), with its modifier."""
        swizzle = ''.join(param.swizzle[COMPONENTS.index(c)] for c in positions)
        name = self.register(param)
        if param.modifier not in SOURCE_FORMS:
            raise Unsupported(f'source modifier {param.modifier}')
        return SOURCE_FORMS[param.modifier].format(name if swizzle == 'xyzw' else f'{name}.{swizzle}')

    def scalar(self, param, position='w'):
        """A scalar operand: the component of its replicate swizzle (w when it has none, as Direct3D reads it)."""
        return self.src(param, position)

    # ---- statements

    def emit(self, line, comment=None):
        self.body.append('    ' * self.indent + line + (f'  // {comment}' if comment else ''))

    def assign(self, dst, expression, width, comment):
        target = self.register(dst, write=True)
        mask = dst.mask
        if width == 1 and len(mask) > 1:
            expression = f'({expression}).{"x" * len(mask)}'
        elif width not in (1, len(mask)):
            raise Unsupported(f'{width}-component result for a {len(mask)}-component mask')
        if dst.saturate:
            expression = f'saturate({expression})'
        self.emit(f'{target}{"" if mask == "xyzw" else "." + mask} = {expression};', comment)

    def declarations(self):
        for instruction in self.program.instructions:
            name, dst = instruction.name, instruction.dst
            if name == 'dcl' and instruction.usage is not None:
                self.declared[(dst.kind, dst.number)] = instruction.usage
            elif name == 'def':
                values = ', '.join(number(v) for v in instruction.values)
                self.locals[f'c{dst.number}'] = f'const float4 c{dst.number} = float4({values});'
            elif name == 'defi':
                values = ', '.join(map(str, instruction.values))
                self.locals[f'i{dst.number}'] = f'const int4 i{dst.number} = int4({values});'
            elif name == 'defb':
                self.locals[f'b{dst.number}'] = (
                    f'const bool b{dst.number} = {str(bool(instruction.values[0])).lower()};'
                )

    def run(self):
        self.declarations()
        loops = 0
        for instruction in self.program.instructions:
            name, dst, srcs = instruction.name, instruction.dst, instruction.srcs
            if name in ('dcl', 'def', 'defi', 'defb', 'nop'):
                continue
            if instruction.predicate is not None:
                raise Unsupported('predicated instructions')
            comment = disassemble(instruction, self.program)
            if name in ('if', 'ifc', 'breakc'):
                if name == 'if':
                    condition = self.register(srcs[0])
                else:
                    operator = COMPARISONS[instruction.controls]
                    condition = f'{self.scalar(srcs[0], "x")} {operator} {self.scalar(srcs[1], "x")}'
                if name == 'breakc':
                    self.emit(f'if ({condition}) break;', comment)
                else:
                    self.emit(f'if ({condition}) {{', comment)
                    self.indent += 1
            elif name == 'else':
                self.indent -= 1
                self.emit('} else {', comment)
                self.indent += 1
            elif name in ('endif', 'endrep'):
                self.indent -= 1
                self.emit('}', comment)
            elif name == 'loop':
                # loop aL, i#: i#.x iterations, aL from i#.y in steps of i#.z.
                counter = self.register(srcs[1])
                self.locals.setdefault('aL', 'int aL = 0;')
                self.emit(f'aL = {counter}.y;', comment)
                self.emit(f'for (int loop{loops} = 0; loop{loops} < {counter}.x; loop{loops}++) {{')
                self.loop_steps.append(f'{counter}.z')
                loops += 1
                self.indent += 1
            elif name == 'endloop':
                self.emit(f'aL += {self.loop_steps.pop()};')
                self.indent -= 1
                self.emit('}', comment)
            elif name == 'rep':
                count = f'{self.register(srcs[0])}.x'
                self.emit(f'for (int rep{loops} = 0; rep{loops} < {count}; rep{loops}++) {{', comment)
                loops += 1
                self.indent += 1
            elif name == 'break':
                self.emit('break;', comment)
            elif name == 'texkill':
                self.emit(f'clip({self.register(dst)}{"" if dst.mask == "xyzw" else "." + dst.mask});', comment)
            elif name in ('texld', 'texldl', 'texldd'):
                self.texture(instruction, comment)
            else:
                expression, width = self.operation(name, dst, srcs)
                self.assign(dst, expression, width, comment)
        if self.indent != 1:
            raise Unsupported('unbalanced control flow')
        if not self.program.pixel and self.program.major < 3:
            # vs_2_0 clamps its color outputs (oD#) to [0, 1]; the target's interpolators don't.
            for semantic, field in self.outputs.items():
                if semantic.startswith('COLOR'):
                    self.emit(f'o.{field} = saturate(o.{field});')
        return Translation([*('    ' + line for line in self.locals.values()), *self.body], self.inputs, self.outputs)

    @staticmethod
    def select(a, b, c, mask):
        """cmp: per component, b where a >= 0, else c. Written as one scalar ?: per component: on the PS Vita
        a vector ?: (`(-r1.zzz >= 0.0 ? c6.zzz : r0.xyz)`, the spot lights' "in front of the light" test)
        returned zero where it should have returned r0, so spot lights added nothing."""
        parts = [f'({a(p)} >= 0.0 ? {b(p)} : {c(p)})' for p in mask]
        return parts[0] if len(parts) == 1 else f'float{len(parts)}({", ".join(parts)})'

    def operation(self, name, dst, srcs):
        """(expression, number of components) of an arithmetic instruction."""
        if dst is None:  # loop, call, ...
            raise Unsupported(f'instruction {name}')
        mask = dst.mask
        n = len(mask)

        def a(positions=mask):
            return self.src(srcs[0], positions)

        def b(positions=mask):
            return self.src(srcs[1], positions)

        def c(positions=mask):
            return self.src(srcs[2], positions)

        componentwise = {
            'mov': a,
            'add': lambda: f'{a()} + {b()}',
            'sub': lambda: f'{a()} - {b()}',
            'mul': lambda: f'{a()} * {b()}',
            'mad': lambda: f'{a()} * {b()} + {c()}',
            'min': lambda: f'min({a()}, {b()})',
            'max': lambda: f'max({a()}, {b()})',
            'frc': lambda: f'frac({a()})',
            'abs': lambda: f'abs({a()})',
            'sgn': lambda: f'sign({a()})',
            'sge': lambda: f'step({b()}, {a()})',
            'slt': lambda: f'(1.0 - step({b()}, {a()}))',
            'cmp': lambda: self.select(a, b, c, mask),
            'lrp': lambda: f'lerp({c()}, {b()}, {a()})',
            'dsx': lambda: f'ddx({a()})',
            'dsy': lambda: f'ddy({a()})',
            'nrm': lambda: f'{a()} * rsqrt(dot({a("xyz")}, {a("xyz")}))',
            'crs': lambda: f'cross({a("xyz")}, {b("xyz")}).{mask}',
            'lit': lambda: f'lit({a("x")}, {a("y")}, {a("w")}).{mask}',
            'dst': lambda: f'float4(1.0, {a("y")} * {b("y")}, {a("z")}, {b("w")}).{mask}',
        }
        if name in componentwise:
            return componentwise[name](), n
        scalar = {
            'rcp': lambda: f'1.0 / {self.scalar(srcs[0])}',
            'rsq': lambda: f'rsqrt(abs({self.scalar(srcs[0])}))',
            'exp': lambda: f'exp2({self.scalar(srcs[0])})',
            'expp': lambda: f'exp2({self.scalar(srcs[0])})',
            'log': lambda: f'log2(abs({self.scalar(srcs[0])}))',
            'logp': lambda: f'log2(abs({self.scalar(srcs[0])}))',
            'pow': lambda: f'pow(abs({self.scalar(srcs[0])}), {self.scalar(srcs[1])})',
            'dp3': lambda: f'dot({a("xyz")}, {b("xyz")})',
            'dp2add': lambda: f'dot({a("xy")}, {b("xy")}) + {self.scalar(srcs[2], "x")}',
            'dp4': lambda: self.dp4(srcs),
        }
        if name in scalar:
            return scalar[name](), 1
        if name == 'sincos':
            angle = self.scalar(srcs[0])
            parts = {'x': f'cos({angle})', 'y': f'sin({angle})'}
            if any(component not in parts for component in mask):
                raise Unsupported(f'sincos to .{mask}')
            return (parts[mask] if n == 1 else f'float2({parts["x"]}, {parts["y"]})'), n
        if name in ('m4x4', 'm4x3', 'm3x4', 'm3x3', 'm3x2'):
            width = 'xyzw' if name[1] == '4' else 'xyz'
            rows = []
            for component in mask:
                row = Param(srcs[1].kind, srcs[1].number + COMPONENTS.index(component), swizzle=srcs[1].swizzle)
                rows.append(f'dot({a(width)}, {self.src(row, width)})')
            return (rows[0] if n == 1 else f'float{n}({", ".join(rows)})'), n
        raise Unsupported(f'instruction {name}')

    def dp4(self, srcs):
        for row, other in ((srcs[0], srcs[1]), (srcs[1], srcs[0])):
            if row.kind != CONST or row.modifier or row.swizzle != 'xyzw' or row.number not in self.bindings.rows:
                continue
            matrix, index = self.bindings.rows[row.number]
            if matrix in self.bindings.fused:
                outer, inner = self.bindings.fused[matrix]
                return f'dot({outer}[{index}], mul({inner}, {self.src(other, "xyzw")}))'
        return f'dot({self.src(srcs[0], "xyzw")}, {self.src(srcs[1], "xyzw")})'

    def texture(self, instruction, comment):
        dst, (coordinates, sampler) = instruction.dst, instruction.srcs[:2]
        if sampler.number not in self.bindings.samplers:
            raise Unsupported(f'sampler s{sampler.number} is not bound')
        texture, kind, macro = self.bindings.samplers[sampler.number]
        suffix, positions = {'2d': ('2D', 'xy'), 'cube': ('CUBE', 'xyz'), 'volume': ('3D', 'xyz')}[kind]
        name = instruction.name
        if macro and name == 'texld' and instruction.controls == 0:
            call = f'UNITY_SAMPLE_TEX{macro}({texture}, {self.src(coordinates, positions)})'
        elif macro == 'CUBE' and (name == 'texldl' or (name == 'texld' and instruction.controls == 2)):
            lod = self.src(coordinates, 'w')
            call = f'UNITY_SAMPLE_TEXCUBE_LOD({texture}, {self.src(coordinates, positions)}, {lod})'
        elif macro:
            raise Unsupported(f'{disassemble(instruction, self.program)} of {texture}')
        elif kind == 'volume':
            # The PS Vita has no 3D textures: shaderlab.py defines MRB_TEX3D per platform.
            if name != 'texld' or instruction.controls:
                raise Unsupported(f'{disassemble(instruction, self.program)} of a 3D texture')
            call = f'MRB_TEX3D({texture}, {self.src(coordinates, positions)})'
        elif name == 'texld' and instruction.controls == 0:
            call = f'tex{suffix}({texture}, {self.src(coordinates, positions)})'
        elif name == 'texld':
            function = {1: 'proj', 2: 'bias'}[instruction.controls]
            call = f'tex{suffix}{function}({texture}, {self.src(coordinates, "xyzw")})'
        elif name == 'texldl':
            call = f'tex{suffix}lod({texture}, {self.src(coordinates, "xyzw")})'
        else:
            dx, dy = (self.src(p, positions) for p in instruction.srcs[2:4])
            call = f'tex{suffix}grad({texture}, {self.src(coordinates, positions)}, {dx}, {dy})'
        swizzle = ''.join(sampler.swizzle[COMPONENTS.index(c)] for c in dst.mask)
        self.assign(dst, call if swizzle == 'xyzw' else f'{call}.{swizzle}', len(dst.mask), comment)


def translate(program: Program, bindings: Bindings) -> Translation:
    return Translator(program, bindings).run()
