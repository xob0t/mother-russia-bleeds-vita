"""What the builder reads from .NET assemblies (dnfile, no runtime): names, references, types, base classes and the
[RuntimeInitializeOnLoadMethod] methods. Adapted from huntdown-vita's tools/builder/il2cpp.py."""

from __future__ import annotations

from bisect import bisect_right
from dataclasses import dataclass, field
from functools import cache, cached_property
from pathlib import Path

import dnfile

SCRIPT_ROOTS = {'UnityEngine.MonoBehaviour', 'UnityEngine.ScriptableObject'}
RUNTIME_INITIALIZE = 'UnityEngine.RuntimeInitializeOnLoadMethodAttribute'
GENERICINST = 0x15


def table_name(index):
    return type(index.table).__name__


def compressed(data, pos):
    b = data[pos]
    if b & 0x80 == 0:
        return b, pos + 1
    if b & 0xC0 == 0x80:
        return ((b & 0x3F) << 8) | data[pos + 1], pos + 2
    return ((b & 0x1F) << 24) | (data[pos + 1] << 16) | (data[pos + 2] << 8) | data[pos + 3], pos + 4


def joined(ns, name):
    return f'{ns}.{name}' if ns else name


@dataclass
class Type:
    namespace: str
    name: str  # Outer/Inner for a nested type
    base: tuple | None  # (assembly name or None for this one, full name)
    flags: int
    generic: bool
    methods: list = field(default_factory=list)  # [(name, first method index)] read on demand
    initializers: list = field(default_factory=list)  # [(method name, load type)] with [RuntimeInitializeOnLoadMethod]

    @property
    def full(self):
        return joined(self.namespace, self.name)

    @property
    def abstract(self):
        return bool(self.flags & 0x80)

    @property
    def nested(self):
        return '/' in self.name


class Assembly:
    """An assembly's name and references, and (read on first use) its types."""

    def __init__(self, path: Path):
        self.path = path
        pe = dnfile.dnPE(data=Path(path).read_bytes(), clr_lazy_load=True)  # bytes: no mapping holds the file
        t = self.tables = pe.net.mdtables
        self.pe = pe
        self.name = str(t.Assembly[0].Name) if t.Assembly else path.stem
        self.references = [str(r.Name) for r in t.AssemblyRef or []]

    @cached_property
    def types(self) -> list[Type]:
        t = self.tables
        rows = list(t.TypeDef or [])
        outer = {n.NestedClass.row_index: n.EnclosingClass.row_index for n in t.NestedClass or []}

        def names(i):
            r = rows[i - 1]
            if i in outer:
                ns, name = names(outer[i])
                return ns, f'{name}/{r.TypeName}'
            return str(r.TypeNamespace or ''), str(r.TypeName)

        types = []
        for i, r in enumerate(rows, 1):
            ns, name = names(i)
            types.append(Type(ns, name, self.type_ref(r.Extends), r.struct.Flags, '`' in str(r.TypeName)))
        starts = [r.struct.MethodList_Index for r in rows]
        methods = list(t.MethodDef or [])
        for ca in t.CustomAttribute or []:
            if table_name(ca.Parent) != 'MethodDef' or not starts:
                continue
            ctor = ca.Type
            if not (table_name(ctor) == 'MemberRef' and table_name(ctor.row.Class) == 'TypeRef'):
                continue
            if self.typeref_name(ctor.row.Class.row)[1] != RUNTIME_INITIALIZE:
                continue
            index = ca.Parent.row_index
            blob = bytes(getattr(ca.Value, 'value', ca.Value) or b'')
            # prolog 0x0001, then the RuntimeInitializeLoadType argument when the constructor takes one
            load_type = int.from_bytes(blob[2:6], 'little') if len(blob) >= 6 else 1
            types[bisect_right(starts, index) - 1].initializers.append((str(methods[index - 1].Name), load_type))
        return types

    def typeref_name(self, row):
        name = joined(str(row.TypeNamespace or ''), str(row.TypeName))
        scope = row.ResolutionScope
        kind = table_name(scope) if scope is not None and scope.row_index else None
        if kind == 'TypeRef':
            assembly, outer = self.typeref_name(scope.row)
            return assembly, f'{outer}/{name}'
        return (str(scope.row.Name) if kind == 'AssemblyRef' else None), name

    def type_ref(self, index):
        """(assembly name or None, full name) of a TypeDefOrRef coded index; a generic instance names its generic
        type."""
        if index is None or not index.row_index:
            return None
        kind = table_name(index)
        if kind == 'TypeDef':
            r = index.row
            return None, joined(str(r.TypeNamespace or ''), str(r.TypeName))
        if kind == 'TypeRef':
            return self.typeref_name(index.row)
        sig = bytes(getattr(index.row.Signature, 'value', index.row.Signature) or b'')
        if len(sig) < 3 or sig[0] != GENERICINST:
            return None
        coded, _ = compressed(sig, 2)
        tag, row = coded & 3, coded >> 2
        if tag == 0:
            r = self.tables.TypeDef[row - 1]
            return None, joined(str(r.TypeNamespace or ''), str(r.TypeName))
        if tag == 1:
            return self.typeref_name(self.tables.TypeRef[row - 1])
        return None


@cache
def load(path: Path) -> Assembly:
    return Assembly(Path(path))


class Universe:
    """Assemblies resolving each other's base classes by full name."""

    def __init__(self, assemblies):
        self.assemblies = list(assemblies)
        self.types = {}
        for a in self.assemblies:
            for ty in a.types:
                self.types.setdefault((a.name, ty.full), (a, ty))
                self.types.setdefault((None, ty.full), (a, ty))

    def bases(self, assembly, ty):
        """The full names of ty's base classes, nearest first, as far as they resolve."""
        out = []
        for _ in range(64):
            if ty.base is None:
                break
            owner, full = ty.base
            out.append(full)
            found = self.types.get((owner or assembly.name, full)) or self.types.get((None, full))
            if found is None:
                break
            assembly, ty = found
        return out

    def derives(self, assembly, ty, roots=SCRIPT_ROOTS):
        return any(b in roots for b in self.bases(assembly, ty))


def closure(start: list[Path], folders: list[Path]) -> list[Path]:
    """start and every assembly they reference, found in folders (first match), in a stable order."""
    found, order = {}, []
    queue = list(start)
    while queue:
        path = queue.pop(0)
        a = load(path)
        if a.name in found:
            continue
        found[a.name] = path
        order.append(path)
        for ref in a.references:
            if ref in found:
                continue
            for folder in folders:
                candidate = folder / f'{ref}.dll'
                if candidate.exists():
                    queue.append(candidate)
                    break
    return order
