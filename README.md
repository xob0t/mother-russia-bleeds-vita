# Mother Russia Bleeds Vita

Mother Russia Bleeds on a PS Vita, as a port you build from your own Steam copy. A pipeline rebuilds the Steam release (Unity 5.3.6p5) as a Unity 5.3.6p5 project and builds it for the Vita. A rewriter patches the game's DLLs instead of decompiling them, and the pipeline converts the shaders, textures and audio.

**Where it stands.** Playtested by hand on a PS Vita (2026-11-27):

- The game runs on the console. In Vita3K sweeps all 45 playable scenes load and play.
- Some scenes hold 60 fps most of the time. Others, with snow, heavy lighting or crowds, still run at 22-53 fps and are being worked on.
- A level loaded from the menu freezes for 6-8 s on its first frame.
- The options menu has a 30 FPS LOCK row where FULLSCREEN was.

More in [docs/perf.md](docs/perf.md).

There are no game files in this repository: no game assets and no game code. You bring your own copy, and the pipeline only reads it.

## Building

There is no setup script yet. You need:

- Windows on x64, the game from Steam, Git and [uv](https://docs.astral.sh/uv/).
- The Unity 5.3.6p5 editor and its PS Vita Support module, in `%LOCALAPPDATA%\Unity\Editors\5.3.6p5`. [PLAN.md](PLAN.md) has the install details.
- The PS Vita SDK, in `C:\vitasdk\sdk` or wherever `SCE_PSP2_SDK_DIR` points.
- AssetRipper 2.0.0 and Mono.Cecil 0.10.0-beta6 in `tools/external/`.
- The .NET Framework 4 C# compiler, which ships with Windows.
- A console on HENkaku or Ensō with VitaShell.

From a clone of this repository, run:

```powershell
uv run tools/pipeline.py all
```

The VPK is `builds/mrb-vita.vpk`. Install it with VitaShell. A first build takes over an hour, and a rerun is faster.

`--game <folder>` reads the game from that folder, if it isn't in Steam's default folder. [docs/pipeline.md](docs/pipeline.md) covers the stages and the other options.

## Working on the port

- [docs/workflow.md](docs/workflow.md): worktrees, the shared `work/` and `builds/`, locks, builds, the console, pull requests. Read it first.
- [docs/pipeline.md](docs/pipeline.md): how the build is made.
- [docs/vita.md](docs/vita.md): the console, `tools/vita.py` and the console's lock.
- [PLAN.md](PLAN.md): the port's plan, and why it keeps Unity 5.3.6p5.

The other notes are in [docs/](docs/).
