# Loading

How Mother Russia Bleeds loads a level on the PS Vita, where the time goes, and what the port changes to shorten it.
Every time below is from the console (192.168.1.139) unless marked; Vita3K's loads (0.6-21 s) say little, its file reads and its threads behave differently.
Prose here is one sentence per line.
Code: `tools/compat/PerfLoad.cs` (flags, hooks, keep, trace), `PerfLoadTimes.cs` (Awake/OnEnable/Start timing), `PerfLoadIo.cs` (read speed test), `PerfLoadTable.cs` (generated), `tools/rewriter/PerfLoadPasses.cs` (hooks); the table's generator and the byte counts are in `work/loading/` (`make_table.py`, `scene_bytes.py`, `scene_bytes.csv/json`).

## How the game loads a level

- `GameManager.LoadLevel(name)` sets `GameLoader.next_level` and loads the small `Loading` scene (build index 48, 96 objects, 6 MB of tip images) with `SceneManager.LoadScene`, Single mode.
  The three cinematics (Level 1-Intro, 7-4, 8-6) load the same way but directly, without the Loading scene.
- The Single load destroys the old scene (everything but the DontDestroyOnLoad objects: `_Global` (GlobalObject), `_Soundbank`, the players in story mode and the weapons they hold) and then runs `Resources.UnloadUnusedAssets` by itself.
  The game never calls `UnloadUnusedAssets` or `GC.Collect` itself.
- The Loading scene's `GameLoader.Start` runs the coroutine `LoadNewScene`: one frame later `SceneManager.LoadSceneAsync(level, Additive)` with `allowSceneActivation = false`; the loading text and a random tip on the first frames; `allowSceneActivation = true` once `progress` reaches 0.9; when the operation is done, `SceneManager.MergeScenes(Loading, level)`.
  For the menu it ends there.
  For a level it shows PRESS START (two 0.25 s waits and a sound), waits for the level's `_Game` object, and waits for Start (or Return) before calling `GameManager.InitStart`, which begins play.
- The activation (the frame after `allowSceneActivation`) wakes every object of the scene at once: Unity integrates them and calls every Awake and OnEnable; the Starts run the frame after.
  `GameManager.Awake` (`InitAwake`) instantiates four `PlayerUI` and one `BloodEmitter` from `Resources` in every level (the Menu destroys them).
- A death goes back to the checkpoint by `LoadLevel(current_scene)`: the whole level loads again through the Loading scene.
- The end of a boss or survival level loads `EndScore` additively and asynchronously, then `LoadLevel(next_level)`.
- Other `Resources.Load` calls: `GroundImpact` and `Bodies/*` on hits (Character), the 2dxFX effects' textures on enable, `Traduction` (Language, once), `GlobalObject` and `Soundbank` (once, at boot).
- `Application.backgroundLoadingPriority` is never set by the game: it stays at Unity's default, BelowNormal (4 ms of main-thread integration per frame).

## What a load reads

The build's serialized files, read with UnityPy (`work/loading/scene_bytes.py`; all 105,007 objects read, no failures).
A scene's set is its level file, its own sharedassets file, and what its PreloadData lists in other files.

- A level reads 65-116 MB: textures are 93-95% of it, the scene and other serialized objects 3-5 MB, in-memory audio 0.2-2.4 MB.
- Almost none of it is already in memory when a level loads: 0.1-0.7 MB.
  The persistent set (GlobalObject, Soundbank, PlayerUI, BloodEmitter, GroundImpact, Bodies) is about 61 MB, 36 MB of it the Soundbank's HEVAG clips, and levels share almost none of it.
- Consecutive story levels share 61-85 MB, 66-97% of the second level; every story level from index 2 to 35 reads the same 298 textures (58 MB), almost all from `sharedassets1` (the Tutorial's file, where the build put everything the Tutorial uses first).
  Some of that stays loaded through the players (DontDestroyOnLoad), the rest is unloaded by the Single load and read again.
- The Menu shares 0.9 MB with any level.
- Audio: all 1,211 clips are HEVAG (checked in each clip's FSB5 header), 1,155 compressed in memory and 56 streamed; none is DecompressOnLoad, Vorbis, MP3 or ADPCM, so no load decodes audio on the CPU.
- Unity 5.3.6p5 has no player data compression (`BuildOptions.CompressWithLz4` came later), so the bytes on the card are the bytes read.

## Where the time goes

### Build 8 and the installed build, args only

The perf lead's baseline (build 8, `b8-sweep`) ran the ARM at the power mode's 333 MHz (`-mrb-cpu-mhz 0`) with `-mrb-census` and `-mrb-phases`: level loads 57-71 s, the menu 22-24 s.
The game's own default is 444 MHz (PerfClock).

`work/perf/runs/load-a444` and `load-b333`: `-mrb-level 1-1 -mrb-scene-timeout 12 -mrb-autoplay -mrb-god -mrb-heartbeat 1`, the first at 444 MHz, the second with `-mrb-cpu-mhz 0` (333 MHz).
`MRB_LOAD` is LoadLevel to the end of the new scene's `GameManager.InitAwake`, so it holds most of the activation frame.

| Load | 444 MHz | 333 MHz | ratio | activation frame 444 / 333 |
|---|--:|--:|--:|--:|
| Menu -> Level 1-1 | 41.5 s | 65.9 s | 1.59 | 10.0 / 10.9 s |
| Level 1-1 -> 1-2 | 23.0 s | 35.9 s | 1.56 | 9.3 / 10.4 s |
| Level 1-2 -> 1-3 | 22.9 s | 36.1 s | 1.58 | 8.3 / 8.9 s |
| Level 1-3 -> 2-1 | 24.6 s | | | 8.5 s |

- Loads are CPU-bound, not bound by the memory card: a third less clock makes them 1.56-1.59 times longer (more than the clock's 1.33).
- The async part (the Loading scene's frames up to activation) scales with the clock (1-1 -> 1-2: 15.3 s at 444 MHz, 27 s at 333), and it is not a trickle: most of it is a few main-thread frames of 1.4-11 s each (MRB_HITCH loading=1), with short runs of normal frames between.
- The activation frame, 8-10 s, barely moves with the ARM clock.
  It doesn't move with the GPU clock or the GPU crossbar either (`load-c-gpu111`: the GPU at 166 MHz instead of 222, activation 10.2 / 9.6 / 8.4 s; `load-d-xbar111`: the crossbar at 111 MHz instead of 166, 9.0 / 8.9 / 7.9 s; loads within a second of 444 MHz's).
- A load from the menu costs about 18 s more than a level-to-level load: the players don't exist yet, so everything they use is read too.

### Build 11 with -mrb-load-trace

`work/perf/runs/load-f-b11-game` (the game's behaviour: `-mrb-load-priority game -mrb-load-keep off -mrb-load-resident off`) and `load-e-b11-defaults` (build 11's PS Vita defaults: priority high, keep table, resident on; this run also had `-mrb-load-iotest`, which ran during its first load), both `-mrb-level 1-1 -mrb-scene-timeout 8 -mrb-autoplay -mrb-god -mrb-heartbeat 1 -mrb-load-trace`, 444 MHz.
`work/loading/report.py <run>` prints the steps, the largest gaps and the scripts per load.

The memory card (MRB_IOTEST, read while a level loaded): 7.2-10.9 MB/s sequential with 16 KB to 1 MB reads, 4.4 ms per random 16 KB read, 14.4 ms per random 128 KB read.

Where a load's time goes, the game's behaviour (F), ms:

| Load | total (MRB_LOAD) | Single load (old scene out, Loading in) | Loading.Start to LoadSceneAsync | async to progress 0.9 | activation to InitAwake | of which GameManager.Awake | stalls at frame start (progress 0.9) |
|---|--:|--:|--:|--:|--:|--:|--:|
| Menu -> 1-1 | 42,142 | 1,515 | 357 | 11,985 | 28,284 | 10,526 | 9,603 + 6,835 + 1,710 |
| 1-1 -> 1-2 | 22,796 | 576 | 705 | 4,232 | 17,283 | 9,567 | 6,044 + 1,314 |
| 1-2 -> 1-3 | 23,788 | 671 | 732 | 3,241 | 19,142 | 9,623 | 7,771 + 1,352 |

- The async read of the scene's objects is short (3-5 s level to level, 12 s from the menu, where the four characters come in too).
- After `allowSceneActivation`, the main thread stops for 6-10 s at the start of a frame (between the last frame's end and the first Update: the engine's integration of the loaded objects), then the activation frame wakes the scene.
- `GameManager.Awake` takes 9.6-10.5 s, all but a few ms of it a 7-8 s gap between its start and the next script (`>GameManager.Awake` to `>PlayerGUI.Awake`): its `Resources.Load("PlayerUI")` is a synchronous load, and a synchronous load waits for everything the async load still has pending, which is the textures' data from the .resS files at the memory card's 7-11 MB/s.
  This is the "9 s first frame": it doesn't move with the ARM, GPU or crossbar clock because it waits for the memory card.
- Engine work between two scripts' Awakes (`<PlayerInput.Awake` to `>ParticleCheck.Awake`) is another 1.6-2.2 s: integrating the rest of the scene's objects.
- The game's own Awake, OnEnable and Start, GameManager.Awake aside, come to about 60 ms a load (CinematicDialog.Awake 26 ms, Enemy.Start 5 ms, ...).
- Play's first frame takes about 240 ms either way (PerfGc's collection at InitStart is 120-140 ms of it); no hitch follows, so there is nothing for a shader warmup to move.

With build 11's defaults (E):

| Load | game (F) | defaults (E) | activation to InitAwake F / E | kept |
|---|--:|--:|--:|--:|
| Menu -> 1-1 | 42.1 s | (44.3 s, with the read test running) | 28.3 / 21.7 s | 65 textures, 1.3 MB |
| 1-1 -> 1-2 | 22.8 s | 10.1 s | 17.3 / 1.3 s | 559 textures, 73.4 MB |
| 1-2 -> 1-3 | 23.8 s | 12.9 s | 19.1 / 0.75 s | 414 textures, 63.8 MB |

- Level to level, the load takes less than half as long: the kept textures aren't read or uploaded again, and with `resident` GameManager.Awake no longer waits (0.61-0.62 s, its four PlayerUI and the BloodEmitter instantiated).
- The kept set is exact: the console kept 559, 414 and 362 textures, and the build's data says the next scene uses 556, 411 and 359 of them (`work/loading/keep_waste.py`: no kept texture unused by the next scene, at any of nine story transitions; the 3 more are runtime textures such as fonts).
- From the menu nothing can be kept, and resident isn't held yet, so the first level of a session still takes about 42 s.

Memory (free main memory, median of the play heartbeats, MB):

| Level | game (F) | defaults (E) |
|---|--:|--:|
| 1-1 | 150 | 142 |
| 1-2 | 137 | 126 |
| 1-3 | 145 | 126 |

E was already 8 MB lower in Level 1-1, before any level-to-level keep: resident holds about 3 MB, and the read test's buffers grew the held managed heap (21.4-22.0 MB against 19.1-19.6 MB; the collector never gives heap memory back).
The rest of the gap in 1-2 and 1-3 is not explained by what is kept (exact, above); the clean A/B is build 13's, below.

### Build 13: the flags one at a time

`work/perf/runs/load-g-b13-defaults` (build 13's defaults then: priority high, keep table, resident on, upload 16 ms / 16 MB) and `load-h-b13-keepoff` (the same with `-mrb-load-keep off`), both `-mrb-level 1-1 -mrb-scene-timeout 8 -mrb-autoplay -mrb-god -mrb-heartbeat 1 -mrb-load-trace`, 444 MHz, nine loads each from the menu through Level 3-3.
F and E are build 11's runs above (F the game's behaviour); builds 11 and 13 differ only in other agents' work.

| Load (MRB_LOAD, s) | game (F, b11) | priority high, keep table, resident on (E, b11) | + upload 16/16 (G, b13) | the same, keep off (H, b13) |
|---|--:|--:|--:|--:|
| Menu -> 1-1 | 42.1 | (44.3, read test running) | 40.2 | 38.4 |
| 1-1 -> 1-2 | 22.8 | 10.1 | 10.0 | 13.2 |
| 1-2 -> 1-3 | 23.8 | 12.9 | 13.3 | 14.0 |
| 1-3 -> 2-1 | | | 14.6 | 15.7 |
| 2-1 -> 2-2 | | | 6.4 | 9.7 |
| 2-2 -> 2-3 | | | 10.3 | 11.8 |
| 2-3 -> 3-1 | | | 16.1 | 13.8 |
| 3-1 -> 3-2 | | | 7.2 | 10.7 |
| 3-2 -> 3-3 | | | 9.7 | 13.0 |

Free main memory in play (MB, median / lowest heartbeat):

| Level | game (F, b11) | keep table (G, b13) | keep off (H, b13) |
|---|--:|--:|--:|
| 1-1 | 150 / 130 | 142 / 115 | 150 / 120 |
| 1-2 | 137 / 137 | 125 / 111 | 135 / 126 |
| 1-3 | 145 / 129 | 123 / 105 | 138 / 113 |
| 2-1 | | 121 / 108 | 129 / 116 |
| 2-2 | | 124 / 104 | 132 / 132 |
| 2-3 | | 127 / 114 | 143 / 122 |
| 3-1 | | 128 / 111 | 135 / 135 |
| 3-2 | | 126 / 109 | 150 / 124 |

What each flag does, from these runs:

- **resident** is the big one. With it, `GameManager.Awake` takes 0.59-0.67 s instead of 9.6-10.5 s at every level-to-level load (E, G and H alike), and a level-to-level load drops from 23 s to 13 s without any keep (H).
  The 7-8 s wait inside its `Resources.Load` doesn't move elsewhere: it is gone.
  It can't help the first level after the menu, where nothing is held yet (`GameManager.Awake` 10.5-14.1 s there); `boot` is for that (not measured on the console: the tests were paused before build 16).
- **keep table** shortens level-to-level loads by 14% (eight loads: 87.6 s against 101.9 s) and costs 8-24 MB of free main memory in every level (lows 104-115 MB against 113-135).
  The kept set is exact, so the loss is most likely placement: kept textures stay where they were in CDRAM, and more of the new level's textures spill to main memory.
  It is not the default; `same` is (a reload of the running level, where every texture is kept and nothing new is allocated).
- **upload 16 ms / 16 MB**: no measurable change (1-1 -> 1-2 10.0 s with it, 10.1 s without; 1-2 -> 1-3 13.3 / 12.9 s), and the bigger ring buffer is 12 MB more at the load's lowest free memory (105 MB in G). Default: the game's 2 ms / 4 MB.
- **priority high**: not separated (its run was stopped by the pause). The PS Vita player reads the property back as 74 or 96, not a ThreadPriority, so it may not implement it. It costs nothing; default high until measured.
- **keep same** with the test flag `-mrb-load-reload` works on the PC copy (965 textures kept; reloads 103-115 ms against 174-195 ms with keep off; the direct `LoadLevel` threw NullReferenceExceptions from the players' weapons either way, since it skipped the game's restart cleanup). The test now restarts through `GameManager.MissionFailed`. Three reloads of 2-2 with a bot then threw none on the PC copy, with keep off or same and with the characters loaded on demand. Not measured on the console.

What is left in a level-to-level load with the defaults (H, 1-1 -> 1-2, 13.2 s): the Single load 0.5-0.9 s; Loading's Start to `LoadSceneAsync` 0.5-0.8 s; the async read 3.5 s; one 5-8 s stall at the start of a frame with progress at 0.9 (the engine integrating the loaded objects on the main thread, no script runs in it); the activation, 0.6 s of it GameManager.Awake (four PlayerUI and a BloodEmitter instantiated); 0.4 s to PRESS START.

### Build 20 on the second console (192.168.1.151)

From 2026-11-25 the port has its own PS Vita (192.168.1.151, another memory card); everything above is from the first (192.168.1.139).
Runs `work/perf/runs/load-l-b20-defaults` (the defaults: priority high, keep same, resident on, upload the game's), `load-m-b20-boot` (`-mrb-load-resident boot`, the synchronous version), `load-n-b20-prioritygame`, all `-mrb-level 1-1 -mrb-scene-timeout 8 -mrb-autoplay -mrb-god -mrb-heartbeat 1 -mrb-load-trace`, and `load-o-b20-reload-same` (`-mrb-level 1-1 -mrb-load-reload 10`: three reloads of the running level, as a death does), 444 MHz.

| Load (MRB_LOAD, s) | defaults (L) | resident boot (M) | priority game (N) |
|---|--:|--:|--:|
| Menu -> 1-1 | 24.1 | 12.7 | 26.3 |
| 1-1 -> 1-2 | 13.0 | 13.0 | 13.9 |
| 1-2 -> 1-3 | 13.9 | 14.0 | 14.4 |

- The menu-to-level load is 24 s here against 38-42 s on the first console (a faster card); level to level is the same 13-14 s.
- **priority high** is faster on all three loads, by 0.5-2.2 s (4-9%). It stays the default.
- **keep same**: a reload of Level 1-1 takes 3.6-3.8 s (three reloads: 3,762 / 3,640 / 3,588 ms; 964 textures, 104.5 MB, kept), against 13-14 s for a level-to-level load. Free main memory stayed at 148-151 MB, the same as before the reloads, and no exception was logged.
  With `-mrb-load-keep off` the same reloads take 10.8-10.9 s (`load-p3-reload-off`: 10,865 / 10,886 / 10,806 ms; free main 186-189 MB): `same` makes a death reload three times shorter.
  The first try at that run (`load-p-b20-reload-off`) stopped 37.5 s in, during its first menu-to-level load, with the console's FTP server hung and one core at 100% and no crash dump; the rerun after a restart passed, so keep off didn't cause it.
  The keep-off reruns logged four NullReferenceExceptions without a stack, two a few seconds into play after each of two reloads (the PC copy shows the same from the test's direct `LoadLevel`, which skips the game's restart cleanup, with keep on or off); the `same` run logged none.
- **resident boot** took the first level's wait away (`GameManager.Awake` 11.8 s -> 0.55 s, menu -> 1-1 24.1 -> 12.7 s), but its synchronous `Resources.Load` in the menu's `InitAwake` waited 10.3 s for the menu's own pending loads, so the menu came up 10 s later (`MRB_START scene=Menu` at 47.6 s against 37.7 s) and a session's first load gained nothing.
  `boot` then became background loads (`Resources.LoadAsync`).
  Build 22 (perf lead's session, `load-q-b22-boot` against `load-r-b22-on`): the menu comes up at the same time (`MRB_START scene=Menu` 37.48 s against 37.54 s), but the harness launches the level 1.5 s after the menu starts (DiagLevels' `MenuSettle`), before the background loads had begun (they started 2 s in and took 15.6 s alongside the level's own load), so the first level still waited: menu -> 1-1 26.1 s against 23.6 s with `on`; level to level unchanged (14.0 / 14.3 s against 13.2 / 13.9 s).
  A player spends far longer than 1.5 s in the menu, so the loads now start on the menu's first frame, and DiagLevels got `-mrb-menu-settle <s>` (the menu's stay before a jump launches; default 1.5).
  Build 24 (`load-s-boot-settle20` against `load-t-on-settle20`, both `-mrb-menu-settle 20`): the menu up at the same time (38.01 s against 38.02 s); the six prefabs held in the background 13.8 s after the menu started, 6 s before the launch; menu -> 1-1 **12.6 s against 24.7 s**; 1-1 -> 1-2 13.5 s against 13.8 s, 1-2 -> 1-3 15.4 s against 16.2 s; free main memory the same at the request (186 MB).
  A launch within about 14 s of the menu's start still waits for those loads (build 22's 26.1 s against 23.6 s).
  The six roots held (against `on`'s 51 objects from `LoadAll`) keep the same prefabs and their dependencies.
- Free main memory in these runs is higher than in build 13's (182-188 MB in 1-1 and 1-2, 164-170 MB in 1-3), from other agents' memory work.

### Every level loads all four playable characters

Every story level loads the same 298 textures (58 MB), and 271 of them are the four playable characters' sprite sheets: Serguei 71 textures (13.5 MB), Ivan 67 (15.4 MB), Natasha 64 (10.8 MB), Boris (`J4_*`) 68 (15.3 MB), all in `sharedassets1` (`work/loading/char_bytes.py`, `core_names.py`).
Each level's `_Game` (GameManager) holds `player_prefabs`, all four characters' prefabs, so Unity loads all four with the scene whoever plays.
A one-player game loads about 41 MB of textures (plus their sprites and animation clips) that nothing draws, in every level: read and uploaded at each load, and held in memory where CDRAM is already full.

## Changes (flags in ux0:data/MRB/args.txt)

| Flag | What | PS Vita default |
|---|---|---|
| `-mrb-load-priority low\|belownormal\|normal\|high\|game` | `Application.backgroundLoadingPriority` from LoadLevel to InitStart, then the game's value again (main-thread integration per frame: 2, 4, 10, 50 ms). The PS Vita player reads the property back as 74 or 96, not a ThreadPriority; PerfLoad then restores BelowNormal, Unity's default. Effect not separated yet. | high |
| `-mrb-load-upload-slice <ms>\|game`, `-mrb-load-upload-buffer <MB>\|game` | `QualitySettings.asyncUploadTimeSlice` and `asyncUploadBufferSize` from LoadLevel to InitStart, then the game's (2 ms and 4 MB in every quality level of the project). Unity 5.3 reads a loading scene's textures from the .resS files through a ring buffer of that size and uploads at most that many ms of them a frame. 16 / 16 changed nothing measurable. | game |
| `-mrb-load-keep off\|same\|table\|all` | Textures the next scene uses stay loaded through the Single load's UnloadUnusedAssets (`same`: a reload of the running scene, every loaded texture; `table`: that, and for another scene the loaded textures `PerfLoadTable` lists for it; `all`: every object, an experiment that holds two scenes at once). The kept references go once the new scene has woken. | same |
| `-mrb-load-resident on\|boot\|off` | PlayerUI, BloodEmitter, GroundImpact and Bodies/* (1,200 objects, 3 MB) stay loaded once a level has used them (`boot`: loaded in the background from the menu's first frame, so the first level's GameManager.Awake doesn't wait either). | boot |
| `-mrb-load-reload <s>` | A test: s seconds into a level, the game's death restart (`GameManager.MissionFailed`: `ReloadLevel` drops the players' weapons, locks their controls, fades for 1 s, then `LoadLevel(current_scene)`; 3 times a run at most), to time a reload with `same`. A bare `LoadLevel(current_scene)`, which it did before, skips that cleanup. The players survive the load with the old scene's weapons, and `Weapon.LateUpdate` throws for seconds after: 1,138 NullReferenceExceptions on the PC copy, 21 in Vita3K build 19. | off |
| `-mrb-load-warmup on\|off` | `Shader.WarmupAllShaders()` at the new scene's InitAwake, behind the loading screen. | off |
| `-mrb-load-trace` | MRB_LOADT lines (below). | off |
| `-mrb-load-iotest` | The memory card's read speed, 3 s after the start (MRB_IOTEST). | off |

`table` keeps only textures the new scene loads anyway, and the Single load still unloads everything else of the old scene, so in principle it adds nothing; on the console it still left 8-24 MB less free main memory (build 13, above).
`PerfLoadTable.cs` lists, per scene, the 2,174 textures that two or more scenes load (260 MB), by name; one name is on two textures.
It is generated from the build's files (`uv run python -I work/loading/make_table.py` after extracting the build's Media into `work/loading/media`, as `scene_bytes.py` does) and has to be regenerated when the texture rules change which textures exist.
A texture missing from the table is only read again, as without the flag.

On the PC copy (`work/loading/pc`, 4.5 GHz, so only the logic counts): `table` kept 360-560 textures at each level-to-level load, and `resident` cut `GameManager.Awake` from 70-80 ms to 11-14 ms.

### MRB_LOADT (with -mrb-load-trace)

- `request <from> -> <to>`, `loading_scene <ms>` (the old scene gone, unused assets unloaded, the Loading scene up), `async_started`, `progress <p> at <ms>` (each 0.1), `activation_allowed`, `awake <scene>` (InitAwake), each with free main and CDRAM memory.
- `frame ms= step= progress=a->b`: each frame of 100 ms or more while loading, and the three frames after the activation.
- `gap ms= after=<mark> before=<mark> progress=`: 250 ms or more on the main thread between two marks: the frame's parts (`update`, `coroutines`, `late`, `camera`, `frame_end`) and the entry (`>`) and exit (`<`) of every Awake, OnEnable and Start of the game's behaviours, so a gap says which part of the frame, or which scripts it fell between.
- `summary`: each step's time (`unload_ms` request to the Loading scene, `async_ms` to the activation, `activation_ms` to InitAwake, `after_ms` to InitStart), frames, hitches and the worst frame per step.
- `scripts awake=<ms>/<calls> onenable= start= top <Type.Method>=<ms>/<calls>`: the game's own Awake, OnEnable and Start while loading.

## Texture lifetimes (audit for the GXM SetTextures crash)

The crash (builds 11, 13, 18, 19, 25; none in builds 1-10): Unity's graphics thread in `GfxDeviceGXM::SetTextures` -> `sceGxmTextureGetData` on a texture whose GXM data is gone, minutes into play or at teardown, twice in Level 5-5.
Build 11 brought PerfLoad and PerfGpu, so both were read for anything that ends a texture's, material's or sprite's life while something may still draw it.

**PerfLoad (`tools/compat/PerfLoad*.cs`) never frees anything.**
- `keep` (`same`, `table`, `all`) only holds references in a static list across the Single load, so Unity's own `UnloadUnusedAssets` there leaves those objects alone; `Release` only drops the list. What it held is then freed at the next scene change, by the same `UnloadUnusedAssets` the game always ran, and only if no live object uses it. Holding a reference can extend an asset's life, never shorten it.
- `all` used to call `Resources.UnloadUnusedAssets()` itself, in the new scene's InitAwake (the activation frame). It was never a default, but it was the one unload PerfLoad made: it is gone, so `all` now only drops its references like the others.
- `resident` (`on`, `boot`) loads PlayerUI, BloodEmitter, GroundImpact and Bodies/* (`Resources.Load`, `LoadAll`, `LoadAsync`) and holds them for the whole run; it never releases them. The game only instantiates these prefabs and never writes into their assets (checked in the decompiled code: no `sharedMaterial`, `mainTexture` or `SetTexture` write on them), so nothing of one level stays attached to them.
- The trace, the read test and `-mrb-load-reload` only read (`FindObjectsOfTypeAll`, `AsyncOperation.progress`) or call the game's own `LoadLevel`.
- In the integrator's sweeps (`-mrb-god`, through the menu between levels) `keep same` never acts (no reload of the running scene), so only `resident` was active there.

**PerfGpu: `-mrb-gpu-depth auto` is a likely cause, and is no longer the default.**
- With it, PerfGpu cleared `DepthTextureMode.Depth` on a camera whose SunshaftEffect was disabled, and Unity released that camera's depth texture.
- The game enables SunshaftEffect again for brief pulses (CameraZoom: a Moscow Mule fatality, Nekro's ending), and the effect sets `depthTextureMode |= Depth` only in its own `OnRenderImage`, after that frame's camera has rendered without a depth texture.
- Its SunShaftsComposite shader samples `_CameraDepthTexture` (`useDepthTexture`). In that first frame the global still names the texture released earlier: a texture whose GXM data is gone, at a moment minutes into play.
- The game's soft-particle shaders also sample `_CameraDepthTexture`, but the PS Vita's quality level (Fantastic) has `softParticles: 0`, so they don't.
- The default is now `game` (`tools/compat/PerfGpu.cs`, docs/gpu.md): the camera keeps the depth texture once the effect has made it, as the game does. `-mrb-gpu-depth auto` still works, for an A/B.

**Other new code, checked and not changed:**
- `-mrb-gpu-bcg auto` toggles `BrightnessContrastGamma.enabled` every 0.25 s; the effect makes and destroys only its own material, on the main thread.
- `PerfGpuRes` (`-mrb-gpu-res`, off by default) releases its own render texture after taking it off the camera.
- `PerfGpuOverdraw` is a debug view, off by default.
- `PerfSpriteTiles` (`-mrb-light-tiles`, off by default) creates sprites over existing textures and destroys only its own tile objects.
- `Characters` (on demand player prefabs) drops its references at the menu and leaves unloading to the Single load. Since 2026-11-27 it keeps the chosen fighters over the menu (`-mrb-chars-keep`, docs/perf.md "Starting a level from the menu without the frozen frame").

To confirm: an A/B of `-mrb-gpu-depth game` (the new default) against `auto` in a scene with a Moscow Mule fatality or Level 5-5. The integrator's `-mrb-load-keep off -mrb-load-resident off` A/B tells whether PerfLoad matters at all.

## Recommended PS Vita defaults (in PerfLoad.cs)

- `-mrb-load-resident boot`: the first level after the menu in 12.6 s instead of 24.7 s (build 24), the menu up as early.
- `-mrb-load-keep same`: a death reload in 3.6-3.8 s against 10.8-10.9 s without (build 20). `table` only for a level with memory to spare.
- `-mrb-load-priority high`: 4-9% faster than the game's (build 20).
- `-mrb-load-upload-slice` and `-buffer`: the game's values.
- `-mrb-load-warmup off`: play's first frame is 240 ms either way and nothing follows it.
- The ARM at 444 MHz during loads: PerfClock's default already. At the power mode's 333 MHz every load is 1.56-1.59 times longer.

Measured, the game's behaviour against the defaults of the time (444 MHz): level to level 22.8-23.8 s -> 9.7-15.7 s with resident and keep off (H), 6.4-16.1 s with keep table (G); menu to the first level 42.1 s -> 38.4-40.2 s (`boot` pending).

## For the integrator and the code agent (not done here)

- **Load only the characters in play.** Every story level loads all four playable characters (271 textures, 55 MB, in `sharedassets1`) through `GameManager.player_prefabs` and `player_spawn_prefabs` in its `_Game`, and the static `current_player_prefabs` / `current_player_spawn_prefabs` (cloned from them at the first level) keep the three unplayed ones loaded until the menu.
  A one-player game holds about 41 MB of textures, and their sprites and clips, that nothing draws, in levels where CDRAM is full and free main memory is 104-150 MB; and the first level after the menu reads them (part of its extra 18 s over a level-to-level load).
  The change: the project stage moves the four character prefabs and the four spawn prefabs under `Assets/Resources/MrbPlayers/` (with their .meta files, so their GUIDs and every other reference hold) and sets the eight array entries in each scene's GameManager to `{fileID: 0}`; a rewriter pass sends every element read of the four arrays through a rule that loads the missing prefab by name (`Resources.Load("MrbPlayers/<name>")`) the first time it is asked for.
  Careful: `SelectPlayer` and `ReAddPlayer` use null in the `current_*` arrays to mean "taken", and `SpawnNewPlayer` tests it, so the rule needs a "not loaded yet" marker distinct from null (an index table rather than nulls in the arrays). A second player joining mid-level then reads that character (about 3 s at the card's speed, behind the player-select screen).
- **QualitySettings**: no change (asyncUploadTimeSlice and asyncUploadBufferSize made no difference).
- **Player data compression**: not available in 5.3.6p5 (no `BuildOptions.CompressWithLz4`). Loads are CPU- and integration-bound, apart from the forced wait that `resident` removes.
- **Fewer bytes per texture** would shorten every load roughly in proportion: the 4x pixel art is ARGB32 at a quarter (13-40 MB a level). RGBA4444 would halve it at a visible colour cost; docs/memory.md's DXT5-at-a-quarter option quarters it with the errors measured there. Not recommended for load time alone.
- **The table** (`PerfLoadTable.cs`) has to be regenerated (`work/loading/make_table.py`) if the texture rules add, drop or rename textures; only `-mrb-load-keep table` uses it.

## Open

- `resident boot` is measured (build 24); nothing open there.
- The 5-8 s main-thread stall at frame start after progress 0.9 (engine integration, no script in it) is now the largest part of a level-to-level load. Keep `table` shrinks it (4.9 s against 6.5 s in 1-1 -> 1-2), so textures are part of it.
