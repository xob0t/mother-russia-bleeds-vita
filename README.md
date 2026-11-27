<img src="assets/icon.svg" width="64" height="64" alt="">

# Mother Russia Bleeds Vita

Mother Russia Bleeds on a PS Vita, as a port you build from your own copy. A pipeline takes the Steam release (Unity 5.3.6p5, Mono) and rebuilds it as a Unity 5.3.6p5 project. That Unity version still has a PS Vita build module, so the game keeps its own version and nothing is downgraded. The 5.3.6p5 editor then builds the project for the Vita with IL2CPP.

The game ships its code as ordinary .NET assemblies, so nothing has to be decompiled. The game's DLLs go into the project as plugins. A Mono.Cecil rewriter (`tools/rewriter`) patches them for the Vita and sends the calls that need a Vita version through MrbCompat (`tools/compat`), a small library of rules that check the platform, so a Windows build keeps the game's behaviour. The shaders are stored compiled only, so they are rewritten as source from their Direct3D 9 programs (`tools/shaders`). Textures are resized and compressed to fit the Vita's memory, and the audio is re-encoded to HEVAG.

**Where it stands.** Playtested by hand on a PS Vita (2026-11-27):

- The game runs on the console. In Vita3K sweeps all 45 playable scenes load and play.
- Fixed lately: the black score screen after a boss level, sprites drawn off their place (held weapons, Level 1-1's glass door), and the rats and other small 1x art, which are now kept at full resolution.
- A dying Freak in Level 1-1 flickered on the console and not on PC. One of its frames had lost its pivot, the same fault as the held weapons, so that fix should cover it too; it hasn't been rechecked on the console yet. The body sliding down the screen as it dies is the game's own and happens on PC too.
- The options menu has a 30 FPS LOCK row where FULLSCREEN was.
- Of the 13 scenes measured, the Tutorial, 1-1, 2-1, 4-3 and 7-1 hold 60 fps most of the time. Work in progress: the snow in 3-1 and 3-2 (40 and 53 fps), the 8-light lighting in 5-2 and 8-1 (45), the crowds in 2-2 and 5-5 (22 and 28), 8-5, whose GPU limits it (38), and a 6-8 s freeze on the first frame of a level loaded from the menu.

More in [docs/perf.md](docs/perf.md) and [PLAN.md](PLAN.md).

There are no game files in this repository: no game assets and no game code. You bring your own copy, and the pipeline only reads it.

## Building

There is no setup script yet. You install the tools yourself. You need:

- Windows on x64, the game from Steam, Git, and [uv](https://docs.astral.sh/uv/).
- The Unity 5.3.6p5 editor and its PS Vita Support module, installed in `%LOCALAPPDATA%\Unity\Editors\5.3.6p5`. The editor installer is still on Unity's CDN, and the module is on archive.org ([unitypsvitasupport](https://archive.org/details/unitypsvitasupport)). PLAN.md has the URLs, sizes and hashes. Both installers need admin rights. The editor has to run in batch mode with a license, and the port's builds run with a Pro one.
- The PS Vita SDK, in `C:\vitasdk\sdk` or wherever `SCE_PSP2_SDK_DIR` points. The build stage uses it for the port's native plugin (`tools/native/clock`).
- AssetRipper 2.0.0 and Mono.Cecil 0.10.0-beta6 in `tools/external/` (`assetripper-2.0.0/AssetRipper.GUI.Free.exe`, `mono.cecil-0.10.0-beta6/Mono.Cecil.dll`).
- The .NET Framework 4 C# compiler, which ships with Windows.
- A console on HENkaku or Ensō with VitaShell.

From a clone of this repository, run:

```powershell
uv run tools/pipeline.py all
```

The VPK is `builds/mrb-vita.vpk`, with a copy under a versioned name (`builds/mrb-vita-<date>-<time>-<sha8>.vpk`). Install it with VitaShell. The VPK is about 850 MB and unpacks to about 4.6 GB on the console.

The pipeline has four stages, `rip`, `project`, `build` and `package`, and `all` runs them in order. Each stage can also run alone (`uv run tools/pipeline.py build`). A first build takes over an hour: the editor's first import of the project takes about 60 minutes. A rerun is faster. The export is cached, and the editor reimports only the files that changed. The export takes 1.2 GB and the Unity project's Library 1.9 GB, in `work/`.

- `--game <folder>` (or `MRB_GAME`) reads the game from that folder, if it isn't in Steam's default folder.
- `--development` builds a development player.
- `--scenes N` builds only the first N scenes, for a quick test build.
- `--force-rip` exports the game again even when the cached export is current.

[docs/pipeline.md](docs/pipeline.md) covers the stages and the options.

## Working on the port

- [docs/workflow.md](docs/workflow.md): worktrees, the shared `work/` and `builds/`, locks, builds, the console, pull requests. Read it first.
- [docs/pipeline.md](docs/pipeline.md): how the build is made.
- [docs/vita.md](docs/vita.md): the console, `tools/vita.py` and the console's lock.
- [PLAN.md](PLAN.md): the port's plan, and why it keeps Unity 5.3.6p5.

The other docs:

- [docs/code.md](docs/code.md): the rewriter's passes and MrbCompat's rules.
- [docs/shaders.md](docs/shaders.md): rebuilding the shaders from their Direct3D 9 programs.
- [docs/memory.md](docs/memory.md): each scene's memory budget and the texture and audio rules.
- [docs/perf.md](docs/perf.md): frame rates on the console and where the time goes.
- [docs/gpu.md](docs/gpu.md): GPU cost other than lighting.
- [docs/lighting.md](docs/lighting.md): the cost of the lit sprites and the lighting modes.
- [docs/physics.md](docs/physics.md): fixed steps, physics and the crowds.
- [docs/script.md](docs/script.md): the game's other per-frame scripts and uGUI.
- [docs/loading.md](docs/loading.md): where a level's load time goes.
- [docs/menus.md](docs/menus.md): the menu changes for the Vita, the 30 FPS LOCK and saves.
- [docs/diag.md](docs/diag.md): the test and diagnostics flags.
- [docs/levels.md](docs/levels.md): what each scene does in Vita3K.
