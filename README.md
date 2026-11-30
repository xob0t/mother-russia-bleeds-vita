# Mother Russia Bleeds Vita

Mother Russia Bleeds on a PS Vita, as a port you build from your own copy of the game, from Steam or GOG.
The game is a Unity 5.3.6p5 game, and the port keeps that version, the last one with a PS Vita target.
A rewriter patches the game's DLLs instead of decompiling them, and the pipeline converts the shaders, textures and audio for the Vita.

**Where it stands** (console, hard difficulty, docs/perf.md):

- All 45 playable scenes load and play, on the console and in Vita3K.
- About two thirds of the scenes hold 58-60 fps. Level 5-3's Delirium now holds 59.9 (it was 30), and Berserk holds 58-60 with its tint.
- The big crowds are slower: Level 5-5 runs at about 44 fps, Survival 6 at 38 and Levels 7-3 and 8-3 at about 33. Levels 2-2, 2-3, 4-1, 4-4 and 8-1 run at 44-49.
- The exceptions Level 4-1 threw are fixed.
- The options menu has a 30 FPS LOCK row where FULLSCREEN was. VERSUS is hidden; the game is single player.

There are no game files in this repository: no game assets and no game code. You bring your own copy, and the pipeline only reads it.

## Building

You need Windows on x64, the game from Steam or GOG, [uv](https://docs.astral.sh/uv/), Git, and a console on HENkaku or Ensō with VitaShell.
From a clone of this repository:

```powershell
uv run build.py
```

It sets everything up (Unity's files from its installers, the PS Vita SDK, AssetRipper), then builds `builds/mrb-vita.vpk`. Install it with VitaShell.
It installs no Unity editor and needs no Unity license. A first build takes about an hour, most of it converting the textures once, and a rebuild takes 3-4 minutes.

- `--game <folder>` reads the game from that folder: Steam's and GOG's default folders are found by themselves.
- `--unity` builds with the Unity 5.3.6p5 editor instead, which setup then installs.

[docs/build.md](docs/build.md) covers setup, the stages and the options; [docs/builder.md](docs/builder.md) the editor-free builder.

## Working on the port

- [docs/workflow.md](docs/workflow.md): worktrees, the shared `work/` and `builds/`, locks, builds, the console, pull requests. Read it first.
- [docs/pipeline.md](docs/pipeline.md): the project stage's rules.
- [docs/vita.md](docs/vita.md): the console, `tools/vita.py` and the console's lock.
- [PLAN.md](PLAN.md): the port's plan, and why it keeps Unity 5.3.6p5.

The other notes are in [docs/](docs/).
