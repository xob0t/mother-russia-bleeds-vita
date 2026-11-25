"""Which game assemblies go into the PS Vita project, and under which names.

Unity reserves Assembly-CSharp, Assembly-CSharp-firstpass and Assembly-UnityScript (and their -Editor forms)
for the assemblies it compiles from a project's scripts: a plugin of one of those names clashes with them. The
rewriter (MrbRewriter) renames the game's assemblies and every reference to them:

    Assembly-CSharp            -> MRB.Game
    Assembly-CSharp-firstpass  -> MRB.Firstpass

and writes them as MRB.Game.dll and MRB.Firstpass.dll (butcher-vita does the same with Recovered.*).

The project needs, in Assets/Plugins:
- MRB.Game.dll with the export's Assembly-CSharp.dll.meta (the same GUID: scenes and prefabs reference a
  script as {fileID: MD4 of its namespace and name, guid: the DLL's .meta GUID}, so neither changes);
- MRB.Firstpass.dll with Assembly-CSharp-firstpass.dll.meta;
- Rewired_Core.dll (patched, same name) with its exported .meta;
- MrbCompat.dll with a new .meta (COMPAT_GUID; nothing in the assets references it).
The other exported plugins go: Assembly-UnityScript (one script, Strobe, that no asset uses), Rewired_Windows_Lib
(Rewired loads it by name on Windows only), XInputDotNetPure, SonyNP and SonyPS4CommonDialog (no game assembly
references them; the rewriter's CheckNativeLibraries pass fails if one does), and AssetRipper's
System.Runtime.CompilerServices.Unsafe.dll and System.Runtime.InteropServices.dll. UnityEngine.UI and
UnityEngine.Networking are the editor's own.
"""

import hashlib

RENAMED = {
    'Assembly-CSharp': 'MRB.Game',
    'Assembly-CSharp-firstpass': 'MRB.Firstpass',
}
# The assemblies the rewriter writes, by their original names.
WRITTEN = ['Assembly-CSharp', 'Assembly-CSharp-firstpass', 'Rewired_Core']
DROPPED = [
    'Assembly-UnityScript',
    'Rewired_Windows_Lib',
    'XInputDotNetPure',
    'SonyNP',
    'SonyPS4CommonDialog',
    'System.Runtime.CompilerServices.Unsafe',
    'System.Runtime.InteropServices',
]
COMPAT = 'MrbCompat'
COMPAT_GUID = hashlib.md5(b'MrbCompat plugin').hexdigest()


def new_name(original: str) -> str:
    return RENAMED.get(original, original)


def original_name(written: str) -> str:
    """The exported plugin whose .meta a written assembly takes (MRB.Game -> Assembly-CSharp)."""
    return next((old for old, new in RENAMED.items() if new == written), written)


def rewriter_argument() -> str:
    """MrbRewriter's assembly list: Name or Name=NewName, comma-separated."""
    return ','.join(f'{name}={RENAMED[name]}' if name in RENAMED else name for name in WRITTEN)
