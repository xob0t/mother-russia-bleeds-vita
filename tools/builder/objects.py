"""Read and write the objects of a 5.3.6p5 player file through their release type trees.

The player files carry no type trees; UnityPy's TPK has every class's release tree for 5.3.6p5, and they match the
game's: every built-in class has the same OldTypeHash in the game's Windows files as in the editor's PS Vita build
(docs/builder.md), so one tree serves both. read() gives UnityPy's dict form, write() the bytes back.
check_objects.py checks that write(read(bytes)) is the same bytes for every object of the game.
"""

from __future__ import annotations

import io
from functools import cache

from UnityPy.helpers import TypeTreeHelper
from UnityPy.helpers.Tpk import get_typetree_node
from UnityPy.helpers.UnityVersion import UnityVersion
from UnityPy.streams import EndianBinaryReader, EndianBinaryWriter

VERSION = UnityVersion.from_str('5.3.6p5')


@cache
def node(class_id: int):
    return get_typetree_node(class_id, VERSION)


class _File:
    """What UnityPy's readers ask of the file an object is in."""

    def __init__(self):
        self.version = VERSION
        self.unity_version = '5.3.6p5'
        self.header = None


def read(class_id: int, data: bytes, tree=None):
    reader = EndianBinaryReader(data, '<')
    return TypeTreeHelper.read_typetree(tree or node(class_id), reader, as_dict=True, byte_size=len(data),
                                        check_read=True)


def write(class_id: int, value: dict, tree=None) -> bytes:
    writer = EndianBinaryWriter(b'', '<')
    TypeTreeHelper.write_typetree(value, tree or node(class_id), writer)
    return writer.bytes


def roundtrip(class_id: int, data: bytes) -> bool:
    try:
        return write(class_id, read(class_id, data)) == data
    except Exception:
        return False


__all__ = ['io', 'node', 'read', 'roundtrip', 'write']
