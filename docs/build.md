# Building

The pipeline uses [vita-port-kit](https://github.com/xob0t/vita-port-kit) (`port.toml` + `tools/downgrade/pipeline.py`) to turn your copy of Mother Russia Bleeds (Unity 5.3.6p5) into a Unity 2018.2.19f1 PS Vita app, `builds/mrb-2018.2.19f1-vita.vpk`.
The pipeline only reads the game. It writes to `work/`, `builds/`, and `artifacts/`.

## What you need

- Windows 10 or 11 on x64, with about 15 GB free.
- The game, from Steam or GOG (see [The game](#the-game)).
- [uv](https://docs.astral.sh/uv/) and Git.
- To play: a PS Vita on HENkaku or Ensō with VitaShell, or Vita3K.

Setup fetches everything else into `%LOCALAPPDATA%\vita-port-kit` (shared across `vita-port-kit` ports) and installs Unity 2018.2.19f1 with its PS Vita module.

## The short version

```powershell
git clone <this repository> C:\mrb
cd C:\mrb
uv run build.py
```

`build.py` runs `tools/setup.py`, then the pipeline (`rip` → `project` → `build` → `package`).
The VPK is `builds/mrb-2018.2.19f1-vita.vpk`.
After a failure or a change, run it again: it skips what is installed and what is up to date.

## 1. Setup

```powershell
uv run tools/setup.py                  # install shared tools, Unity 2018.2.19f1 + Vita module, Vita SDK
uv run tools/setup.py doctor           # check everything, change nothing
uv run tools/setup.py doctor --license # also verify batch-mode Unity license
```

## 2. Stages & fast rebuilds

```powershell
uv run tools/downgrade/pipeline.py rip
uv run tools/downgrade/pipeline.py code --platform vita
uv run tools/downgrade/pipeline.py link --platform vita
uv run tools/downgrade/pipeline.py project --platform vita
uv run tools/downgrade/pipeline.py build --platform vita
uv run tools/downgrade/pipeline.py package --platform vita
uv run tools/downgrade/pipeline.py quickcode                 # C# / IL2CPP rebuild onto builds/mrb-2018.2.19f1-vita (~90 s)
```

| Stage | What it does |
|---|---|
| `rip` | AssetRipper 2.0.0 exports the game as a Unity 5.3.6p5 project (`work/rip-2018.2.19f1`). |
| `code` | Compiles `MrbCompat.dll` and rewrites `Assembly-CSharp` (`MRB.Game`), `Assembly-CSharp-firstpass` (`Recovered.Firstpass`), and `Rewired_Core` for Unity 2018.2.19f1. |
| `link` | Dry-runs UnityLinker + IL2CPP conversion without invoking the Unity Editor. |
| `project` | Assembles `work/mrb-2018.2.19f1-vita` (rewritten DLLs, 2018.2 shaders, budget textures & HEVAG audio, sprite pivots, Rewired Vita maps, camera clears, on-demand character prefabs, Vita prompt glyphs). |
| `build` | Runs Unity 2018.2.19f1 in batch mode to produce `builds/mrb-2018.2.19f1-vita`, builds `MrbClock.suprx`, writes `boot.config`, and stages `work/vita-code-stage` for `quickcode`. |
| `package` | Composes the LiveArea from `sharedassets0.assets` + Steam CDN logo and packs `builds/mrb-2018.2.19f1-vita.vpk`. |
| `quickcode` | Recompiles `MrbCompat.dll`, rewrites game DLLs, and updates `il2CppAssemblies.suprx` + `global-metadata.dat` in `builds/mrb-2018.2.19f1-vita` in ~90 s. |

### The game

The pipeline reads the game from, in order: `--game`, `MRB_GAME`, Steam's install, then GOG's (`C:\GOG Games\Mother Russia Bleeds\windows_x64`).
Passing GOG's outer folder (`--game "C:\GOG Games\Mother Russia Bleeds"`) or its `windows_x64` subfolder both work — `tools/setup.py`, `build.py`, and `tools/downgrade/pipeline.py` normalize the outer folder automatically.
The release is validated by the export stamp (`work/rip-2018.2.19f1`) and release digest (`Assembly-CSharp.dll` + `globalgamemanagers`); `project` and `quickcode` refuse to mix Steam and GOG builds — re-run `rip`, `project`, and `build` with the same `--game` when switching releases.

| | Steam (build 1390163) | GOG |
|---|---|---|
| Where the player is | the game folder | `windows_x64` in it (`windows_x86` is not used) |
| Code | | 9 methods differ from Steam's; all rewriter passes match both |
| Data | | levels and `globalgamemanagers` differ; textures, sounds, and shaders match |
| Steam | `steam_api64.dll` (Steamworks calls fail quietly) | no `steam_api64.dll` (same quiet failure) |

Each checkout keeps its own `work/`, `builds/`, and `artifacts/` directories (shared downloads live in `%LOCALAPPDATA%\vita-port-kit`).
Windows test builds use a separate `companyName` (`MRB Vita Port`) so their PlayerPrefs never collide with Steam's `Le Cartel Studio` registry key.

## 3. Install

**On the console.** Copy `builds/mrb-2018.2.19f1-vita.vpk` to the console and install it with VitaShell, or use `tools/downgrade/vita.py` ([vita.md](vita.md)):

```powershell
$env:MRB_VITA_HOST='192.168.1.151'
$env:VITA_DEVICE_LOCK="$env:USERPROFILE\.t3\vita-device-151.lock"
uv run tools/downgrade/vita.py install builds/mrb-2018.2.19f1-vita.vpk
uv run tools/downgrade/vita.py sync
```

**In Vita3K.** Install the VPK, then link `Il2CppAssemblies.suprx` → `il2CppAssemblies.suprx` in `Media/Modules` (Linux is case-sensitive).

## When something fails

- **Setup / doctor**: run `uv run tools/setup.py doctor --license` to check all prerequisites.
- **Release mismatch**: `project` or `quickcode` refusing to proceed means `work/rip-2018.2.19f1` or `work/vita-code-stage` came from the other release (Steam vs GOG); re-run `rip`, `project`, and `build` with the same `--game`.
- **Logs**: rewriter, linker, and editor build logs live in `artifacts/downgrade/`.
- **Locks**: `uv run tools/downgrade/lock.py status` shows `vita-device`, `vita-build`, and `pc-build` lock holders.
