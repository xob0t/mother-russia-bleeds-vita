# Building

The pipeline turns your copy of Mother Russia Bleeds into a PS Vita app, `builds/mrb-vita.vpk`.
By default the app is built without the Unity editor, by [the builder](builder.md): nothing of Unity is installed and no Unity license is needed.
`--unity` builds it with the Unity 5.3.6p5 editor instead, as the port did before.
The pipeline only reads the game. It writes to `work/` and `builds/`, and its logs to `work/logs/`.

## What you need

- Windows 10 or 11 on x64, with about 12 GB free.
- The game, from Steam or GOG (see [The game](#the-game)).
- [uv](https://docs.astral.sh/uv/) and Git.
- To play: a PS Vita on HENkaku or Ensō with VitaShell, or Vita3K.

Setup fetches everything else.

## The short version

```powershell
git clone <this repository> C:\mrb
cd C:\mrb
uv run build.py
```

`build.py` runs the setup, then the pipeline (below).
The VPK is `builds/mrb-vita.vpk`, with a dated copy beside it, `builds/mrb-vita-<date>-<time>-<sha8>.vpk`.
After a failure or a change, run it again: it skips what is installed and what is up to date.

| Option | Effect |
|---|---|
| `--unity` | Build with the Unity editor. Setup then installs the editor and its PS Vita module. |
| `--game <folder>` | The game's folder, if it isn't Steam's or GOG's default one. |
| `--development` | A development player. |
| `--skip-setup` | Go straight to the pipeline. |
| `--wait <s>` | How long to wait for another build to finish (the `vita-build` lock); 6 hours by default. |
| `--dry-run` | Print the commands and run nothing. |

## 1. Setup

```powershell
uv run tools/setup.py                 # what the editor-free build needs
uv run tools/setup.py --unity         # and the editor, for --unity builds
uv run tools/doctor.py                # check, change nothing (--unity: the editor's needs too)
```

In order, setup:
- syncs the Python packages (`uv sync`);
- downloads AssetRipper 2.0.0, the .NET 8 SDK and Mono.Cecil into `tools/external`;
- downloads Unity 5.3.6p5's editor installer (from Unity's CDN) and its PS Vita module installer (archive.org's copy of Unity's own). It checks each against its pinned hash and Unity's signature, then extracts the files the build reads, about 400 MB, into `tools/external/unity-5.3.6p5` with 7-Zip. Nothing is installed or run;
- finds the PS Vita SDK (`SCE_PSP2_SDK_DIR`, `C:\vitasdk\sdk`). If there is none, it downloads SDK 3.570 from archive.org into `C:\vitasdk` and patches it to 3.570.071. `--vita-sdk <archive or folder>` uses yours. It sets `SCE_PSP2_SDK_DIR` for your user;
- with `--unity`, installs the editor and its module into `%LOCALAPPDATA%\Unity\Editors\5.3.6p5`. Both installers ask for administrator rights;
- finds the game and prints the doctor's checklist. `--game <folder>` checks that folder instead. It is for this run only: setup saves nothing about the game.

The installers stay in `work/installers`. Every download is pinned in `tools/doctor.py`.
A shell opened before setup set `SCE_PSP2_SDK_DIR` doesn't see it. `build.py` reads it from the registry; for the other tools, open a new shell.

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
