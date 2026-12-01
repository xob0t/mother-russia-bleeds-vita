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

The pipeline reads the game from, in order: `--game`, `MRB_GAME`, Steam's install (any Steam library), then GOG's (`C:\GOG Games\Mother Russia Bleeds`, or where GOG Galaxy recorded it).
The release is told by its code (the hash of `Assembly-CSharp.dll`), so a copy of GOG's install counts as GOG's. The doctor says which one it found and names the other if both are there.
To pick GOG when Steam's install is also there: `uv run build.py --game "C:\GOG Games\Mother Russia Bleeds"`, or set `MRB_GAME` to that folder.

| | Steam (build 1390163) | GOG |
|---|---|---|
| Where the player is | the game folder | `windows_x64` in it (the pipeline reads that one, never `windows_x86`) |
| Code | | 9 methods differ from Steam's (Enemy.Update and Activate, GameManager.Start and InitAwake, Boss2.Activate, ...) and one fewer; the rewriter's passes all match it |
| Data | | every level and `globalgamemanagers` differ; Credits and Loading swap places at the end of the scene list; textures, sounds and shaders are the same files |
| Steam | `steam_api64.dll`; the game's Steamworks calls fail quietly | no `steam_api64.dll`, and the same quiet failure |

Each release gets its own export, project, patched DLLs and translated shaders, `work/rip-5.3.6p5[-gog]`, `work/mrb-5.3.6p5-vita[-gog]`, `work/managed[-gog]` and `work/shaders[-gog]`, so switching doesn't redo the other's. The DLLs and shaders record the game they were made from, and the builder stops rather than mix one release's with the other's: run the project stage (or `all`) with the same `--game`.
A first build from either exports the game (about 80 s). With `--unity`, the editor's first import of a project takes about an hour.
Both releases have the same company and product, so their PlayerPrefs are the same registry key.
The PC test-copy tools (`tools/pc_copy.py`, `tools/rewriter/pc_test.py`, `tools/run_player.py`) refuse to touch or run either install.

## 2. The build

```powershell
uv run tools/pipeline.py all [--unity] [--game <folder>] [--development]
uv run tools/pipeline.py rip|project|build|package
```

`build.py` runs `pipeline.py all` under the `vita-build` lock (`tools/lock.py`). Run the stages yourself the same way: `build`, `package` and `all` refuse to run outside the lock.

```powershell
uv run tools/lock.py run vita-build "me: what for" --wait 3600 -- uv run tools/pipeline.py all
```

| Stage | What it does | Time |
|---|---|---|
| `rip` | AssetRipper exports the game as a 5.3.6p5 project (skipped while the export matches the game, AssetRipper and its settings). | 80 s, else 0 |
| `project` | Assembles the Unity project from the export: the rewritten game DLLs (`tools/rewrite.py`), the budget rules' textures and audio settings, the translated shaders (`tools/shaders`), the scene rules. [pipeline.md](pipeline.md) lists them. | about 1 min; 35-55 min after a new export, while it converts the 3,922 textures once (cached in `work/`) |
| `build` | The builder makes the player folder `builds/mrb-vita` from the game's data and the project ([builder.md](builder.md)). With `--unity`, the editor imports the project and builds it. | builder: 2-3 min (12 min the first time); editor: 13 min, an hour for a first import |
| `package` | `builds/mrb-vita.vpk` and its dated copy, with the LiveArea art. | 1 min |

Every step prints what it is on. In a terminal a bar shows the count, the elapsed time and the time left. In a log or a pipe a line comes every 30 s with the count, the percentage and the time so far:
- the export and the rewriter;
- the shader translation and compiles;
- the textures, sprites and audio clips;
- `il2cpp.exe`, with the C++ files and MB it has written;
- the C++ compiles;
- the link, with the MB written;
- the package.

The tools' own output goes to `work/logs/tools/` and `work/builder/il2cpp/logs/`.

### Options

| Option | Effect |
|---|---|
| `--unity` | Build with the editor. `--scenes N` (a test build of the first N scenes) is the editor's only. |
| `--game <folder>` | The game to read; see [The game](#the-game). |
| `--development` | A development player. |
| `--force-rip` | Export again even if the export is current. |
| `--reuse-code` | Take `work/managed[-gog]` as it is, without `tools/rewrite.py`. |
| `--any-build` | `package`: a build that is still running, failed or was killed. |

`MRB_UNITY_DATA` names another Unity `Data` folder for the builder (an installed editor's also works). `MRB_MIXER_BYPASS` changes the mixer effects the build bypasses.

## 3. Install

**On the console.** Copy the dated VPK to the console and install it with VitaShell.
For the port's own console, `tools/vita.py` does it under the `vita-device` lock ([vita.md](vita.md)):

```powershell
uv run tools/vita.py install builds/mrb-vita-<date>-<time>-<sha8>.vpk
```

**In Vita3K.** Install the VPK. Vita3K's file system is case-sensitive, so in the installed app's `Media/Modules` link `Il2CppAssemblies.suprx` to `il2CppAssemblies.suprx`. Do that again after each reinstall.
On green ([diag.md](diag.md), "A sweep in Vita3K"):

```
scp builds/mrb-vita-<...>.vpk green:/opt/vita3k/apps/mrb-vita.vpk
ssh green 'rm -rf /opt/vita3k/data/Vita3K/ux0/app/MRBV00001'        # the old install, so no stale file stays
ssh green 'vita3k -n 31 shot /opt/vita3k/apps/mrb-vita.vpk 240 1'   # installs, then runs
ssh green 'find /opt/vita3k/data/Vita3K/ux0/app/MRBV00001 -type f -printf "%s\n" | awk "{s+=\$1} END {print s}"'
python -c "import zipfile; print(sum(i.file_size for i in zipfile.ZipFile('builds/mrb-vita-<...>.vpk').infolist()))"
ssh green 'cd /opt/vita3k/data/Vita3K/ux0/app/MRBV00001/Media/Modules && ln -sf il2CppAssemblies.suprx Il2CppAssemblies.suprx'
ssh green 'VITA3K_IMG=vita3k-headless-rw vita3k -n 31 shot MRBV00001 60 4'
```

Remove the old app folder first. Give the install run a few minutes: a short run can stop the install part-way and leave files cut short. Then compare the installed files' total size (the `find` line) with the VPK's unpacked size (the `python` line): they must be equal. If they aren't, remove the folder and install again.

## When something fails

The pipeline stops at the first failure and says which step failed, with the end of its log.

- **Doctor or setup:** a `MISSING` line says what to run. A download whose hash doesn't match is deleted; run setup again.
- **"No Unity editor"** with `--unity`: run `uv run tools/setup.py --unity`, or build without `--unity`.
- **`rip`:** an unexpected `== rip` that exports again, with no game update and no switch between Steam and GOG, means a bad stamp. Stop and report it.
- **`project`:** a rewriter failure lists what doesn't resolve (`work/logs/tools/rewrite.log`). "expected at least ..." means a rule matched less than before: another release of the game.
- **`build` with the builder:**
  - "... was made from Steam (...), and this build reads GOG (...)" (or the other way): the patched DLLs or shaders are another release's. Run the project stage with the same `--game` as the build.
  - `il2cpp.exe failed` or `psp2snc failed` names its log in `work/builder/il2cpp/logs/`.
  - `psp2cgc ...: error` names the shader and variant.
  - "No PS Vita player at ..." means Unity's files are missing: run setup.
  - Each step's caches are in `work/builder`. Deleting one only makes that step slower.
- **`build` with the editor:** the editor's log is `work/logs/build-vita.log`. A good build logs `MRB_BUILD Succeeded`. "A Unity editor has ... open" means one still has the project open.
- **Locks:** "held by another run" means another build holds `vita-build`. `uv run tools/lock.py status` shows who.
- **Vita3K boots to `PC is 0x0`:** the `Il2CppAssemblies.suprx` link above is missing.
