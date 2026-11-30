"""Check what the build needs, and say how to get what is missing. Changes nothing.

    uv run tools/doctor.py              # the editor-free build (the default)
    uv run tools/doctor.py --unity      # the editor's build (pipeline.py --unity) too

Exits with 1 when a required item is missing. tools/setup.py installs them and runs this at the end. The pins of
every download (URLs and hashes) are here, for setup.py.
"""

from __future__ import annotations

import argparse
import hashlib
import os
import re
import shutil
import sys
from dataclasses import dataclass
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import paths
from rich.text import Text

SETUP = 'uv run tools/setup.py'
UNITY_VERSION = paths.UNITY_VERSION
# Unity 5.3.6p5's installers: the editor from Unity's CDN; the PS Vita module, which Unity no longer serves, from
# archive.org's copy of Unity's own signed installer (PLAN.md). setup.py checks the hash and Unity's signature.
INSTALLERS = {
    'editor': (
        'https://download.unity3d.com/download_unity/d64ba7d31ce9/Windows64EditorInstaller/UnitySetup64-5.3.6p5.exe',
        '20447bd6bc4265815e543cda823e62b076bf7957fce438b4bd3aae2765fc06bd',
    ),
    'vita': (
        'https://archive.org/download/unitypsvitasupport/UnitySetup-Playstation-Vita-Support-for-Editor-5.3.6p5.exe',
        'b4854df9353533751565c3c2cd6731c8f92142aac6360f52fbd9e8cd346ca09f',
    ),
}
# What setup.py extracts from them with 7-Zip (nothing installed, nothing run) into tools/external/unity-5.3.6p5:
# what the builder, the rewriter (tools/rewrite.py), the shader translator and the native plugin's build read.
UNITY_FILES = {
    'editor': [
        r'Editor\Data\CGIncludes',
        r'Editor\Data\Managed',
        r'Editor\Data\Mono',
        r'Editor\Data\MonoBleedingEdge\lib\mono\2.0',  # il2cpp.exe looks for this install
        r'Editor\Data\il2cpp',
        r'Editor\Data\Tools\UnusedByteCodeStripper2',
        r'Editor\Data\Tools\MapFileParser',
        r'Editor\Data\Tools\FSBTool',
        r'Editor\Data\UnityExtensions\Unity',
    ],
    'vita': ['$INSTDIR$_46_'],
}
UNITY_FILES_VITA_FOLDER = '$INSTDIR$_46_'  # the module's PlaybackEngines/PSP2Player in its installer
UNITY_FILES_GB = 2  # free space the extraction needs, the installers included
UNITY_FILES_CHECKED = [
    'CGIncludes/UnityCG.cginc',
    'Managed/UnityEngine.dll',
    'Mono/bin/mono.exe',
    'Mono/lib/mono/2.0/gmcs.exe',
    'Mono/lib/mono/2.0/mscorlib.dll',
    'MonoBleedingEdge/lib/mono/2.0/mscorlib.dll',
    'il2cpp/build/il2cpp.exe',
    'Tools/UnusedByteCodeStripper2/UnusedBytecodeStripper2.exe',
    'Tools/MapFileParser/MapFileParser.exe',
    'Tools/FSBTool/FSBTool.exe',
    'UnityExtensions/Unity/GUISystem/Standalone/UnityEngine.UI.dll',
    'PlaybackEngines/PSP2Player/PSP2Player_Il2cpp.self',
    'PlaybackEngines/PSP2Player/Tools/FSBTool/x86/vagconv2.dll',
    'PlaybackEngines/PSP2Player/Tools/il2cpp/libil2cpp/lib/libil2cpp_m.a',
    'PlaybackEngines/PSP2Player/Variations/il2cpp/Managed/UnityEngine.dll',
]
EDITOR = Path(os.environ.get('LOCALAPPDATA', '')) / 'Unity' / 'Editors' / UNITY_VERSION
# 7-Zip reads NSIS installers; where none is installed, setup.py unpacks 7-Zip's package with 7zr.
SEVEN_ZIP = {
    '7zr': (
        'https://github.com/ip7z/7zip/releases/download/26.04/7zr.exe',
        '256feca8e274e5da655e2a284fabafd9f554365eb164862089dacd4e8276d282',
    ),
    'package': (
        'https://github.com/ip7z/7zip/releases/download/26.04/7z2604-x64.exe',
        'd54bf805f9f3704d1e8db2fa3498ae7ef2df0312b40b558e7c71c734430a665d',
    ),
}
ASSETRIPPER_ZIP = (
    'https://github.com/AssetRipper/AssetRipper/releases/download/2.0.0/AssetRipper_win_x64.zip',
    '9a7ef0e7c5c3ea5b90b4e6d855e2d98d5f7ec8c3f9e26fccbc194c6a7b01baf7',
)
ASSETRIPPER = paths.EXTERNAL / 'assetripper-2.0.0' / 'AssetRipper.GUI.Free.exe'
# The .NET 8 SDK the builder builds its script field reader with (tools/builder/typemodel), pinned to the SHA-512
# in Microsoft's release metadata.
DOTNET_VERSION = '8.0.425'
DOTNET_ZIP = (
    f'https://builds.dotnet.microsoft.com/dotnet/Sdk/{DOTNET_VERSION}/dotnet-sdk-{DOTNET_VERSION}-win-x64.zip',
    'f0b6f15bf6f1a0507205c0cb102ab99e1dee875c4682c8ed94665be1d580186a06b21455e83b3a01a0ff7f4cd887b67420f2e2fe09ed98553'
    '4a4cea488ae1af9',
)
DOTNET = paths.EXTERNAL / 'dotnet' / 'dotnet.exe'
CECIL_VERSION = '0.10.0-beta6'
CECIL_NUPKG = (
    f'https://api.nuget.org/v3-flatcontainer/mono.cecil/{CECIL_VERSION}/mono.cecil.{CECIL_VERSION}.nupkg',
    'fcfeb1c90073641fc56c21409af5d6499d28be691bf19c87bb9b90afe6d015cb',
)
CECIL = paths.EXTERNAL / f'mono.cecil-{CECIL_VERSION}' / 'Mono.Cecil.dll'
CSC = Path(os.environ.get('WINDIR', r'C:\Windows')) / 'Microsoft.NET' / 'Framework64' / 'v4.0.30319' / 'csc.exe'
# The PS Vita SDK: the tools the builder runs (psp2snc, psp2ld: the code; psp2cgc: the shaders), under
# SCE_PSP2_SDK_DIR. With none on the machine setup.py downloads SDK 3.570 from archive.org's copy of the DevNet
# release (pinned to the item's SHA-1s) and patches it to 3.570.071.
VITA_SDK_FOLDER = Path(r'C:\vitasdk')
SDK_TOOLS = (
    'host_tools/build/bin/psp2snc.exe',
    'host_tools/build/bin/psp2ld.exe',
    'host_tools/bin/psp2cgc.exe',
    'target/include/np.h',
    'target/sce_module/libc.suprx',
)
SDK_VERSION_FILE = 'target/include/sdk_version.h'
MIN_SDK = (3, 570)
VITA_SDK_ITEM = 'https://archive.org/download/psvita-sdk-3.570-devnet-full/SDK%20Software'
VITA_SDK_ZIP = (f'{VITA_SDK_ITEM}/PSVITA.zip', 'fbb3a9dfa24bc886eff02805e3005abdec755cb8')
VITA_SDK_DOWNLOADED = VITA_SDK_FOLDER / 'PSVITA' / 'sdk'
VITA_SDK_PATCHED = (3, 570, 71)
_PATCHES = f'{VITA_SDK_ITEM}/Tools/Plugins%20-%20Addons/SDK%20Patches/%5BSDK%5D%20SDK%203.570%20Patch%20-%20'
VITA_SDK_PATCHES = (
    (f'{_PATCHES}psp2cgc-3.570.021/SDK-3_570_021-patch.zip', '5ecc5d6cefbeaa527a139a331d65d048d2238185'),
    (f'{_PATCHES}libc-3.570.071/SDK-3_570_071-P03460462-patch.zip', 'bd76d99979ba2d4881b533ca20c48a12edc01a2d'),
)
# The editor's PS Vita build (--unity) also runs these, from the SDK's Target Manager Server and Publishing Tools.
SCE_TOOLS = (
    'PSP2/Tools/Target Manager Server/bin/psp2ctrl.exe',
    'PSP2/Tools/Target Manager Server/bin/psp2run.exe',
    'PSP2/Tools/Publishing Tools/bin/psp2pubcmd.exe',
)
# The game: Steam's, app 361300, build 1390163 (Unity 5.3.6p5), by its Assembly-CSharp.dll.
STEAM_APP_ID = '361300'
GAME_EXE = 'Mother Russia Bleeds.exe'
GAME_CODE = {'903b5fb5378c6a09da97263436c344cd111b28511053698579367be62fb41390': 'Steam build 1390163'}
FREE_GB = 12  # a first build: the export 1.2 GB, the project 3 GB (3 more with the editor's Library), the caches, the build


@dataclass
class Check:
    name: str
    ok: bool
    detail: str
    fix: str = ''
    required: bool = True


def env(name):
    """(value, stale): the variable from this process, else from the user's registry (set after this shell)."""
    value = os.environ.get(name)
    if value:
        return value, False
    if os.name == 'nt':
        import winreg

        try:
            with winreg.OpenKey(winreg.HKEY_CURRENT_USER, 'Environment') as key:
                return winreg.QueryValueEx(key, name)[0], True
        except OSError:
            pass
    return None, False


def missing(root: Path, relatives):
    return [r for r in relatives if not (root / r).exists()]


def sdk_version(sdk: Path):
    try:
        text = (sdk / SDK_VERSION_FILE).read_text(encoding='utf-8', errors='replace')
    except OSError:
        return None
    m = re.search(r'SCE_PSP2_SDK_VERSION\s+0x([0-9a-fA-F]{8})', text)
    if not m:
        return None
    v = m[1]
    return int(v[0:2]), int(v[2:5]), int(v[5:8])


def format_sdk_version(v):
    return f'{v[0]}.{v[1]:03d}.{v[2]:03d}'


def find_sdk_root(folder: Path, depth=4):
    folder = Path(folder)
    if (folder / SDK_TOOLS[0]).exists():
        return folder
    if depth == 0 or not folder.is_dir():
        return None
    try:
        children = sorted(p for p in folder.iterdir() if p.is_dir())
    except OSError:
        return None
    for child in children:
        found = find_sdk_root(child, depth - 1)
        if found:
            return found
    return None


def sdk_candidates():
    value, _ = env('SCE_PSP2_SDK_DIR')
    out = [Path(value)] if value else []
    return out + [VITA_SDK_FOLDER / 'sdk', VITA_SDK_DOWNLOADED]


def sdk_status(sdk: Path):
    gaps = missing(sdk, SDK_TOOLS)
    version = sdk_version(sdk)
    shown = format_sdk_version(version) if version else f'unknown, no {SDK_VERSION_FILE}'
    if gaps:
        return f'{sdk} lacks ' + ', '.join(gaps), shown
    if version and version[:2] < MIN_SDK:
        return f'{sdk}: version {shown}; the PS Vita build needs 3.570 or later', shown
    return None, shown


def sce_root():
    value, _ = env('SCE_ROOT_DIR')
    candidates = [Path(value)] if value else []
    candidates += [Path(os.environ[v]) / 'SCE' for v in ('ProgramFiles(x86)', 'ProgramFiles') if os.environ.get(v)]
    return next((c for c in candidates if not missing(c, SCE_TOOLS)), None)


def file_hash(path: Path, algorithm='sha256'):
    h = hashlib.new(algorithm)
    with path.open('rb') as f:
        for block in iter(lambda: f.read(1 << 20), b''):
            h.update(block)
    return h.hexdigest()


def steam_libraries():
    roots = [Path(r'C:\Program Files (x86)\Steam')]
    if os.name == 'nt':
        import winreg

        for key, sub, name in ((winreg.HKEY_CURRENT_USER, r'Software\Valve\Steam', 'SteamPath'),
                               (winreg.HKEY_LOCAL_MACHINE, r'SOFTWARE\WOW6432Node\Valve\Steam', 'InstallPath')):
            try:
                with winreg.OpenKey(key, sub) as handle:
                    roots.append(Path(winreg.QueryValueEx(handle, name)[0]))
            except OSError:
                pass
    libraries = []
    for root in roots:
        libraries.append(root)
        vdf = root / 'steamapps' / 'libraryfolders.vdf'
        if vdf.exists():
            libraries += [Path(p.replace('\\\\', '\\')) for p in re.findall(r'"path"\s+"([^"]+)"',
                                                                            vdf.read_text(errors='replace'))]
    return list(dict.fromkeys(libraries))


def find_game():
    value, _ = env('MRB_GAME')
    if value and (Path(value) / GAME_EXE).exists():
        return Path(value)
    for lib in steam_libraries():
        candidate = lib / 'steamapps' / 'common' / 'Mother Russia Bleeds'
        if (candidate / GAME_EXE).exists():
            return candidate
    return None


def free_gb(path: Path):
    return shutil.disk_usage(path.anchor or path).free / 2**30


def seven_zip():
    local = paths.EXTERNAL / '7-zip' / '7z.exe'
    if local.exists():
        return str(local)
    found = shutil.which('7z')
    if found:
        return found
    for variable in ('ProgramFiles', 'ProgramFiles(x86)'):
        candidate = Path(os.environ.get(variable, '')) / '7-Zip' / '7z.exe'
        if candidate.exists():
            return str(candidate)
    return None


# ---------------------------------------------------------------- the checklist


def checks(unity=False):
    out = []
    uv = shutil.which('uv')
    out.append(Check('uv', bool(uv), uv or 'not on PATH', 'install uv: https://docs.astral.sh/uv/'))
    out.append(Check('AssetRipper 2.0.0', ASSETRIPPER.exists(), str(ASSETRIPPER.parent), SETUP))
    out.append(Check('.NET 8 SDK', DOTNET.exists(), str(DOTNET.parent), SETUP))
    out.append(Check('Mono.Cecil ' + CECIL_VERSION, CECIL.exists(), str(CECIL), SETUP))
    out.append(Check('C# compiler (.NET Framework 4)', CSC.exists(), str(CSC), 'comes with Windows'))
    data = paths.unity_data()
    gaps = missing(data, UNITY_FILES_CHECKED)
    source = ('extracted' if data == paths.EXTERNAL / f'unity-{UNITY_VERSION}' / 'Editor' / 'Data'
              else 'MRB_UNITY_DATA' if os.environ.get('MRB_UNITY_DATA') else 'an installed editor\'s')
    out.append(Check(f"Unity {UNITY_VERSION}'s files", not gaps,
                     f'{data} ({source})' if not gaps else f'{data} lacks {", ".join(gaps[:3])}', SETUP))
    sdk = next((c for c in sdk_candidates() if (c / SDK_TOOLS[0]).exists()), None)
    if sdk is None:
        out.append(Check('PS Vita SDK', False, 'not found (SCE_PSP2_SDK_DIR, C:\\vitasdk\\sdk)', SETUP))
    else:
        problem, shown = sdk_status(sdk)
        value, stale = env('SCE_PSP2_SDK_DIR')
        detail = f'{sdk}, {shown}' + (' (SCE_PSP2_SDK_DIR set after this shell: open a new one)' if stale else '')
        out.append(Check('PS Vita SDK', problem is None, problem or detail, SETUP))
    game = find_game()
    if game is None:
        out.append(Check('the game', False, 'Mother Russia Bleeds not found in a Steam library (MRB_GAME)',
                         f'{SETUP} --game <folder>'))
    else:
        code = game / 'Mother Russia Bleeds_Data' / 'Managed' / 'Assembly-CSharp.dll'
        release = GAME_CODE.get(file_hash(code)) if code.exists() else None
        out.append(Check('the game', True, f'{game} ({release or "another release than the rules were written for"})'))
        if release is None:
            out.append(Check('the game release', False, 'not Steam build 1390163: it may build, a rule may stop',
                             'update the game, or have Steam verify its files', required=False))
    seven = seven_zip()
    out.append(Check('7-Zip', bool(seven), seven or 'not found (setup unpacks its own)', SETUP, required=False))
    gb = free_gb(paths.SHARED)
    out.append(Check('Free space', gb >= FREE_GB, f'{gb:.0f} GB on {paths.SHARED.anchor} (a first build wants about '
                     f'{FREE_GB})', 'free some space'))
    if unity:
        editor = EDITOR / 'Editor' / 'Unity.exe'
        out.append(Check(f'Unity {UNITY_VERSION} editor (--unity)', editor.exists(), str(editor),
                         f'{SETUP} --unity'))
        module = EDITOR / 'Editor' / 'Data' / 'PlaybackEngines' / 'PSP2Player' / 'PSP2Player_Il2cpp.self'
        out.append(Check('its PS Vita module (--unity)', module.exists(), str(module.parent), f'{SETUP} --unity'))
        root = sce_root()
        out.append(Check('Target Manager Server, Publishing Tools (--unity)', root is not None,
                         str(root) if root else 'psp2ctrl, psp2run, psp2pubcmd not under SCE_ROOT_DIR',
                         "install them from the SDK's TMServer and PublishingTools .msi files"))
    return out


STYLES = {'ok': 'green', 'MISSING': 'bold red', 'optional': 'yellow'}


def report(items, console=None):
    from pipeline import progress

    console = console or progress.console
    width = max(len(c.name) for c in items)
    failed = 0
    for c in items:
        status = 'ok' if c.ok else ('MISSING' if c.required else 'optional')
        failed += not c.ok and c.required
        line = Text(f'  [{status:^8}] {c.name:<{width}}  {c.detail}')
        line.stylize(STYLES[status], 2, 12)
        console.print(line)
        if not c.ok and c.fix:
            console.print(Text(f'  {"":10} {"":<{width}}  fix: {c.fix}'))
    return failed


def main():
    parser = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    parser.add_argument('--unity', action='store_true', help="also what the editor's build (--unity) needs")
    args = parser.parse_args()
    failed = report(checks(args.unity))
    sys.exit(1 if failed else 0)


if __name__ == '__main__':
    main()
