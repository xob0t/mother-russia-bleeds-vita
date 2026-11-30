"""Put the patched assemblies into a copy of the PC game, to try MrbCompat's rules there.

    uv run tools/rewriter/pc_test.py <game Managed dir> <copy's Managed dir>

The copy is a copy of the Steam folder without steam_api64.dll (the game then runs in its Steam-free mode, as on
the PS Vita). Never point this at the Steam install: the copy is the one changed.
- The Windows player loads its scripts from Assembly-CSharp.dll and Assembly-CSharp-firstpass.dll by name, so
  this runs the rewriter (compiled by tools/rewrite.py) without the PS Vita project's renames (assembly_names.py)
  and writes Assembly-CSharp, Assembly-CSharp-firstpass, Rewired_Core and MrbCompat into the copy's Managed
  folder. The rules check Application.platform, so the copy runs the game's own behaviour unless a test flag
  forces a rule on (-mrb-vita-menus: tools/compat/Menus.cs).
- The copy's audio is off in its globalgamemanagers (AudioManager m_DisableAudio, m_Volume 0): a test run makes no
  sound from its first frame, whatever -mrb-mute and run_player.py's session mute catch.
- The copy's company name in its globalgamemanagers (PlayerSettings) is COPY_COMPANY instead of the game's
  "Le Cartel Studio", so its PlayerPrefs live in their own registry key (HKCU, Software, "MRB PC Test Copy", "Mother
  Russia Bleeds") and its persistent data path in its own folder. With the game's name the copy and the Steam game
  shared one key: a harness run wrote Bot1, Player1, Syringe1 and Init there (DiagLevels), and the copy's menu
  deleted Player1-4 and Bot1-4, under a Steam game being played. The Steam game reads Bot1 at every level spawn
  (Player's spawn coroutine), so its player 1 turned into the co-op bot (docs/diag.md, "On the PC copy").
- The copy gets a Savegame.nekro that is windowed at 960x544 (the game's default save is full screen at the
  desktop's size, and Toolbox applies it over -screen-fullscreen 0); everything else in it is the game's default.
Run the copy only through tools/run_player.py (its own desktop, muted, with a timeout); docs/menus.md.
"""

import shutil
import struct
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
import assembly_names  # noqa: E402
import paths  # noqa: E402
import rewrite  # noqa: E402

# A SaveData that SaveData(SerializationInfo, StreamingContext) reads: each value it lacks is logged and left at
# the game's default.
SAVE_WRITER = r"""
using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;

[Serializable]
class Save : ISerializable
{
    public void GetObjectData(SerializationInfo info, StreamingContext context)
    {
        info.FullTypeName = "SaveData";
        info.AssemblyName = "Assembly-CSharp, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null";
        info.AddValue("version", "1.0.4");
        info.AddValue("fullscreen", false);
        info.AddValue("width", 960);
        info.AddValue("height", 544);
    }

    static void Main(string[] args)
    {
        using (Stream s = File.Create(args[0])) new BinaryFormatter().Serialize(s, new Save());
    }
}
"""


def disable_audio(data: Path):
    import UnityPy

    path = data / 'globalgamemanagers'
    env = UnityPy.load(str(path))
    manager = next(o for o in env.objects if o.type.name == 'AudioManager')
    start, raw = manager.byte_start, manager.get_raw_data()
    tree = manager.read_typetree()
    del env
    if tree['m_DisableAudio'] and tree['m_Volume'] == 0:
        return
    # 5.3's AudioManager: m_Volume (float) first, an empty m_SpatializerPlugin ends at 36, then m_DisableAudio.
    if len(raw) != 40 or tree['m_SpatializerPlugin']:
        sys.exit(f'AudioManager in {path} is not laid out as expected')
    blob = bytearray(path.read_bytes())
    blob[start : start + 4] = struct.pack('<f', 0.0)
    blob[start + 36] = 1
    path.write_bytes(blob)
    print(f'audio off in {path}')


GAME_COMPANY = b'Le Cartel Studio'
COPY_COMPANY = b'MRB PC Test Copy'  # the same length: the string is replaced in place


def separate_prefs(data: Path):
    """Gives the copy a company name of its own, so its PlayerPrefs (the registry) aren't the Steam game's."""
    import UnityPy

    path = data / 'globalgamemanagers'
    env = UnityPy.load(str(path))
    settings = next(o for o in env.objects if o.type.name == 'PlayerSettings')
    start, raw = settings.byte_start, settings.get_raw_data()
    del env
    if raw.count(struct.pack('<i', len(COPY_COMPANY)) + COPY_COMPANY) == 1:
        return
    old = struct.pack('<i', len(GAME_COMPANY)) + GAME_COMPANY
    if raw.count(old) != 1:
        sys.exit(f'PlayerSettings in {path} has no company name "{GAME_COMPANY.decode()}" to replace')
    at = start + raw.index(old) + 4
    blob = bytearray(path.read_bytes())
    blob[at : at + len(COPY_COMPANY)] = COPY_COMPANY
    path.write_bytes(blob)
    print(f'company name "{COPY_COMPANY.decode()}" in {path}: PlayerPrefs apart from the Steam game\'s')


def windowed_save(game: Path):
    save = game / 'Savegame.nekro'
    if save.exists():
        return
    source = rewrite.BIN / 'PcSave.cs'
    exe = rewrite.BIN / 'PcSave.exe'
    source.write_text(SAVE_WRITER)
    rewrite.run([rewrite.CSC, '/nologo', f'/out:{exe}', source], 'Compiling the save writer')
    rewrite.run([exe, save], 'Writing the save')
    print(f'wrote {save} (windowed, 960x544)')


def main():
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    managed, target = Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve()
    if 'steamapps' in str(target).lower():
        sys.exit(f'{target} looks like the Steam install; point this at a copy')
    if not (target / 'Assembly-CSharp.dll').exists():
        sys.exit(f'{target} is not a game Managed folder')
    if (target.parent.parent / 'steam_api64.dll').exists():
        sys.exit(f'{target.parent.parent} has steam_api64.dll: the copy runs without Steam')
    rewrite.BIN.mkdir(parents=True, exist_ok=True)
    disable_audio(target.parent)
    separate_prefs(target.parent)
    windowed_save(target.parent.parent)
    compat = rewrite.BIN / f'{assembly_names.COMPAT}.dll'
    rewriter = rewrite.BIN / 'MrbRewriter.exe'
    rewrite.compile_compat(compat)
    rewrite.compile_rewriter(rewriter)
    out = paths.LOCAL_WORK / 'pc-test-out'  # this checkout's patched DLLs
    if out.exists():
        shutil.rmtree(out)
    out.mkdir(parents=True)
    verify = ';'.join(str(p) for p in (rewrite.VITA_ENGINE, rewrite.UGUI, rewrite.CLASS_LIBRARIES))
    result = subprocess.run(
        [str(rewriter), str(managed), str(out), str(compat), ','.join(assembly_names.WRITTEN), verify],
        capture_output=True,
        text=True,
        check=False,
    )
    print(result.stdout, end='')
    print(result.stderr, end='', file=sys.stderr)
    if result.returncode:
        sys.exit(f'rewriter failed ({result.returncode})')
    shutil.copy2(compat, out / compat.name)
    for dll in sorted(out.glob('*.dll')):
        shutil.copy2(dll, target / dll.name)
    print('copied ' + ', '.join(p.name for p in sorted(out.glob('*.dll'))) + f' to {target}')


if __name__ == '__main__':
    main()
