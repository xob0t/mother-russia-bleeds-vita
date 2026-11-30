"""Where the builder finds Unity's files and the PS Vita SDK.

The builder needs no Unity editor install: tools/setup.py extracts the files it reads (the PS Vita player and
module, IL2CPP, the class libraries, the C# compiler's UnityEngine.dll, FSBTool, CGIncludes) from Unity's two
installers into tools/external/unity-5.3.6p5/Editor/Data, the same layout as an installed editor's Data folder.
An installed editor (%LOCALAPPDATA%/Unity/Editors/5.3.6p5) works too: MRB_UNITY_DATA names another Data folder.
"""

import os
from pathlib import Path

import paths

VERSION = '5.3.6p5'
EXTRACTED = paths.EXTERNAL / f'unity-{VERSION}' / 'Editor' / 'Data'
INSTALLED = Path(os.environ.get('LOCALAPPDATA', '')) / 'Unity' / 'Editors' / VERSION / 'Editor' / 'Data'
SDK_DEFAULT = Path(r'C:\vitasdk\sdk')


def data_dir() -> Path:
    """Unity's Data folder (tools/paths.py unity_data: MRB_UNITY_DATA, the extracted files, else an installed
    editor's)."""
    return paths.unity_data()


def sdk_dir() -> Path:
    """The PS Vita SDK: SCE_PSP2_SDK_DIR (setup sets it for the user; read from the registry when this shell
    predates it), else C:\\vitasdk\\sdk."""
    value = os.environ.get('SCE_PSP2_SDK_DIR') or user_variable('SCE_PSP2_SDK_DIR')
    return Path(value) if value else SDK_DEFAULT


def user_variable(name):
    if os.name != 'nt':
        return None
    import winreg

    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, 'Environment') as key:
            return winreg.QueryValueEx(key, name)[0]
    except OSError:
        return None


DATA = data_dir()
PSP2_PLAYER = DATA / 'PlaybackEngines' / 'PSP2Player'
IL2CPP = DATA / 'il2cpp'
CLASS_LIBRARIES = DATA / 'Mono' / 'lib' / 'mono' / '2.0'  # .NET 2.0 (apiCompatibilityLevel 1)
EXTENSIONS = DATA / 'UnityExtensions' / 'Unity'
TOOLS = DATA / 'Tools'
FSBTOOL = TOOLS / 'FSBTool' / 'FSBTool.exe'
CGINCLUDES = DATA / 'CGIncludes'
SDK = sdk_dir()
SDK_BIN = SDK / 'host_tools' / 'build' / 'bin'
PSP2SNC = SDK_BIN / 'psp2snc.exe'
PSP2LD = SDK_BIN / 'psp2ld.exe'
PSP2CGC = SDK / 'host_tools' / 'bin' / 'psp2cgc.exe'


def environment():
    """The environment the SDK's tools run in: SCE_PSP2_SDK_DIR set, as psp2snc needs for its headers."""
    return {**os.environ, 'SCE_PSP2_SDK_DIR': str(SDK)}
