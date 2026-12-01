# Mother Russia Bleeds Vita

Mother Russia Bleeds on a PS Vita, built from your own copy of the game (Steam or GOG) using [vita-port-kit](https://github.com/xob0t/vita-port-kit) and Unity 2018.2.19f1.
The game originally shipped on Unity 5.3.6p5; the pipeline exports its assets, translates its shaders and assemblies to Unity 2018.2.19f1, and builds a PS Vita IL2CPP VPK (plus an optional Windows test player).

**Where it stands** (console, hard difficulty, [docs/perf.md](docs/perf.md)):

- All 45 playable scenes load and play on real PS Vita hardware.
- Existing Unity 5.3 `ux0:data/MRB/Savegame.nekro` saves migrate cleanly to Unity 2018.2 on load.
- The options menu has a 30 FPS LOCK row where FULLSCREEN was; VERSUS is hidden (single player).
- Licensed under GPL-3.0-or-later ([LICENSE](LICENSE)).

There are no game files in this repository: no game assets and no game code. You bring your own copy, and the pipeline only reads it.

## Building

You need Windows on x64, the game from Steam or GOG, [uv](https://docs.astral.sh/uv/), Git, and a PS Vita on HENkaku or Ensō with VitaShell.
From a clone of this repository:

```powershell
uv run build.py
```

`build.py` runs `tools/setup.py` (installing shared `vita-port-kit` tools, Unity 2018.2.19f1 with its PS Vita module, and the PS Vita SDK), then builds `builds/mrb-2018.2.19f1-vita.vpk`. Install it with VitaShell.

- `--game <folder>` reads the game from that folder (Steam and GOG default locations are auto-detected).
- `uv run tools/downgrade/pipeline.py quickcode` rebuilds C# / IL2CPP code changes onto an existing Vita build in ~90 seconds without re-running the Unity editor.

[docs/build.md](docs/build.md) covers setup, stages, and options; [docs/kit-migration.md](docs/kit-migration.md) covers the `vita-port-kit` / Unity 2018.2 migration.

## Working on the port

- [docs/workflow.md](docs/workflow.md): worktrees, shared `work/` and `builds/`, locks, builds, console workflow.
- [docs/pipeline.md](docs/pipeline.md): the project stage's rules.
- [docs/vita.md](docs/vita.md): the console (`tools/downgrade/vita.py`, `tools/downgrade/drive.py`, `tools/downgrade/lock.py`).

The other notes are in [docs/](docs/).
