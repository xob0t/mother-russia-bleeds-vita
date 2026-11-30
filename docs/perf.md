# Performance on the PS Vita

Frame rates and where the time goes on the real console, and what the port changes to reach 60 fps.
Vita3K's frame rates say nothing here; every number below is from the console (192.168.1.139) unless marked.
Prose here is one sentence per line.

## How it is measured

`tools/perf.py run <name> --seconds S -- <flags>` holds the shared device lock for one run: it writes `ux0:data/MRB/args.txt`, launches MRBV00001, waits, pulls `ux0:data/MRB` into `work/perf/runs/<name>/pull`, quits everything (`quit all`: vitacompanion's `perf` never names this title, so `vita.py quit` can't see it) and empties args.txt.
`tools/perf.py report <run>` turns the log's `MRB_HB`, `MRB_PHASES` and `MRB_CENSUS` lines (docs/diag.md) into one row per scene, counting only heartbeats after the scene's `MRB_START`.

Level runs use the diag harness: `-mrb-sweep 90 -mrb-sweep-list ... -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-census 10` (the bot plays player 1, invincible, 90 s a scene).
`-mrb-census` costs some ms in the frame of each heartbeat; `-mrb-probe <s>` (PerfProbe.cs) logs particle counts, visible sprites by shader, lights and camera effects the same way.

The phase split (docs/diag.md, MRB_PHASES) is main-thread time.
The player renders on a worker thread (`UnityGfxDeviceWorker`); when the GPU or that worker falls behind, the main thread waits at the next frame's rendering or present, which shows up in `render`, `prerender` or `frame_start`.
To tell CPU from GPU, change one clock: `-mrb-cpu-mhz` moves a CPU-bound frame, `-mrb-gpu-mhz` a GPU-bound one.

## Baseline (build 8, 2026-11-24)

Build 8: IL2CPP with null and bounds checks, Rewired's keyboard disabled in its data, the garbage collector held (PerfGc, below), the game's lighting (Fantastic quality, 4 pixel lights), stock clocks: the power mode leaves the ARM at 333 MHz and the GPU at 222 MHz (`-mrb-cpu-mhz 0 -mrb-gpu-mhz 0`).
`-mrb-sweep 90 -mrb-sweep-list tutorial,1-1,2-1,3-2,4-3,5-2,6-1,7-1,8-1,s4 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-census 10`, run `work/perf/runs/b8-sweep`.
fps is the median of the 2-s beats in play (p10-p90 after it); the phases are medians of the beats, in ms per frame.
The menu row is from the 18:49 build (`b0-menu`, Rewired's keyboard still polled).

| Scene | fps median (p10-p90) | frame ms | prerender | render | fixed+physics | update | anim | late | scripts (all) | visible sprites (max) | free main MB (min) |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| Menu | 27 (26-27) | 37.6 | 19.5 | 1.1 | 1.1 | 4.3 | 9.9 | 0.0 | 3.8 | 0 | 189 |
| Tutorial | 24.5 (4-32) | 40.9 | 18.5 | 2.8 | 3.8 | 5.8 | 3.3 | 1.4 | 6.1 | 22 | 130 |
| Level 1-1 | 19.7 (2-35) | 51.0 | 16.2 | 3.6 | 6.2 | 8.5 | 3.3 | 1.5 | 9.5 | 37 | 123 |
| Level 2-1 | 25.2 (16-26) | 39.6 | 13.8 | 2.4 | 6.6 | 9.1 | 3.0 | 2.7 | 11.9 | 10 | 110 |
| Level 3-2 | 10.6 (9-12) | 93.7 | 49.4 | 8.8 | 8.5 | 12.1 | 3.0 | 7.6 | 16.1 | 33 | 135 |
| Level 4-3 | 10.4 (9-11) | 95.5 | 55.7 | 3.3 | 17.9 | 9.4 | 3.0 | 1.9 | 16.8 | 30 | 107 |
| Level 5-2 | 20.8 (10-33) | 48.2 | 17.3 | 6.6 | 5.5 | 8.2 | 3.0 | 1.6 | 8.2 | 22 | 121 |
| Level 6-1 | 21.3 (10-32) | 46.8 | 17.0 | 4.2 | 5.7 | 6.7 | 3.0 | 2.7 | 8.7 | 36 | 104 |
| Level 7-1 | 18.5 (11-27) | 54.8 | 24.4 | 4.2 | 8.4 | 6.7 | 2.8 | 3.0 | 10.4 | 34 | 126 |

Not reached in the sweep's 25 minutes: Level 8-1 and Survival 4 (the loads, below, took the time).
No crash in build 8 (the 18:49 build crashed at the menu in RewiredTrim and at every level launch in GameLoader.GetRandomTip; both were null reads that Vita3K answers with 0).

### Where the time goes

- **prerender** (the last LateUpdate to the first camera's cull) is the largest part everywhere: 14-19 ms in most levels and 49-56 ms in Level 3-2 and 4-3, with only 20-40 sprites visible. The game's scripts do nothing there. The player renders on its own thread (`UnityGfxDeviceWorker`), and the main thread waits at the start of the next frame's rendering when that thread or the GPU is still busy, so this is mostly GPU time showing up on the main thread. 3-2 and 4-3 are lit by Important spots (and 4-3 by six directional lights): each pixel light is another draw of every lit sprite it reaches.
- **The game's scripts** take 6-17 ms: Rewired's InputManager_Base.Update 1.4-1.6 ms (3.4 ms before its keyboard was disabled), Character.FixedUpdate and LateUpdate 1-2.5 ms each, Weapon.FixedUpdate up to 1.9, SpriteManager.Update up to 1.7, and two scene-specific ones: ParticleCheck.LateUpdate 5.0 ms in 3-2 and CameraFollowing.FixedUpdate 6.7 ms in 4-3.
- **Animators** ("anim") about 3 ms in levels, 10 ms in the menu (58 UI Animators playing).
- **Physics** 1-2 ms; the fixed step is 50 Hz (0.02 s), so about 0.8 steps a frame at 60 fps.
- **Camera submission** ("render") 2-9 ms.
- frame_start (present and the vsync wait) is about 1 ms: no frame waits for vsync, nothing is close to 16.7 ms.

### Loads and memory

- Level loads (`MRB_LOAD`) take 57-71 s on the console, the menu 22-24 s, plus one frame of about 9 s when each level starts. In Vita3K they were 5-15 s. The load-time agent owns this (`-mrb-load-priority`).
- free main memory: 104-136 MB at its lowest in levels, CDRAM full (0 MB free), managed heap 22-28 MB.
- `MRB_MEM`: `PSVitaVideoPlayer.TransferMemToHeap()` returns True on the console, but free main and free physically contiguous memory read the same before and after (222 -> 222 MB, 26 -> 26 MB), as in Vita3K. free_phys then falls to 11-15 MB in levels, so the player does allocate from that pool.

## Clocks

The power mode (psp2PowerMode 2, mode C) starts a fresh launch at ARM 333 MHz and GPU 166 MHz, bus 222, crossbar 166 (MRB_CLOCK start).
The clocks persist across launches: an app (or an earlier run with MrbClock) can leave the GPU at 222, so `-mrb-gpu-mhz 0` ("leave it") is not a fixed baseline. Every A/B run below sets both clocks explicitly.
An application may set the GPU to 111 or 166 lower than 222 in principle, but `-mrb-gpu-mhz 111` left it at 222 on the console (MrbClock's set returned 0 and the clock didn't change), so lowering the GPU clock can't be used to probe GPU-boundness.

`PerfClock` (MrbClock plugin, `tools/native/clock`, Media/Plugins) sets ARM 444 and GPU 222 at start and keeps them (a thread checks every 2 s). Flags `-mrb-cpu-mhz <n>` and `-mrb-gpu-mhz <n>`, 0 to leave a clock alone; the same flags in `ux0:data/MRB/perf.txt` switch them live (build 11 on).

| Level 4-3, build 10, lighting `game` | fps median (p10-p90) | frame ms | prerender | fixed | CameraFollowing.FixedUpdate | update |
|---|--:|--:|--:|--:|--:|--:|
| ARM 333 / GPU 222 (`c1-43-gpu111`, the 111 didn't take) | 10.4 (8.9-12.2) | 95.9 | 48.2 | 26.4 | 17.0 | 8.1 |
| ARM 444 / GPU 222 (`c2-43-cpu444`) | 13.3 (12.1-14.1) | 75.4 | 38.5 | 20.8 | 13.6 | 6.2 |

ARM 444 is a 28% frame rate gain in 4-3, and loads are 1.57 times faster (the load-time agent's runs: menu to 1-1 41.5 s against 65.9 s, level to level 23-25 s against 36 s).
prerender shrank by the clock ratio (x0.80 for x0.75), so it is main-thread CPU work, not a wait for the GPU.
Visual cost: none. Battery: higher clocks draw more power (not measured).

## Lighting (the lighting agent's PerfLights, docs/lighting.md)

Level 4-3, build 10, ARM 333 / GPU 222, switched live through `lights.txt` (`l1-43`, `l2-43`):

| `-mrb-lit` | fps median | frame ms | prerender | render |
|---|--:|--:|--:|--:|
| game | 9.9 | 101.5 | 50.8 | 3.3 |
| onepass | 9.8 | 102.3 | 48.2 | 4.2 |
| vertex | 10.1 | 99.4 | 48.4 | 4.2 |
| tint | 8.9 | 112.1 | 55.1 | 3.2 |

**These lighting numbers don't measure lighting.** The lighting agent found later that, in builds up to these, per-pixel point and spot lights didn't draw at all on the PS Vita: 457 of the 465 lights are Mixed and listed as baked in each scene's lighting data (with no lightmaps), and with the quality level's shadow distance 0 the player skipped their per-pixel passes. That is why `-mrb-lit` made no difference in 4-3 and why Level 5-5's boss phase drew black. Its fix, `-mrb-light-baked off` (the PS Vita's default in PerfLights.cs, docs/lighting.md), makes the game's per-pixel passes really draw, so expect a higher GPU cost than every measurement in this file, most in the spot-heavy scenes (5-2, 5-5, 3-2), and `onepass` may now matter a lot. The baseline table above and the 4-3 numbers so far were all taken without per-pixel point and spot lights.
To measure on build 20 (c9db9d4c: build 19, the first with `-mrb-light-baked off` as the default and the code agent's on-demand characters, about 41 MB less memory in a solo level, plus a reload-test fix and `-mrb-gpu-bcg game` as the new default) when the console resumes (`work/perf/session-lights.sh`, which syncs `work/perf/build-b20`; free_main is in every report row). All A/B runs pass `-mrb-gpu-bcg game` explicitly: in 4-3, 5-2 and 5-5, `-mrb-light-baked game` against `off`, then with `off`, `-mrb-lit game`, `onepass` and `tint`, switched live, with screenshots. The batching A/B passes `-mrb-light-baked off` explicitly so builds 17, 17b and 18 compare alike.

## Optimizations

Each is a flag read from `ux0:data/MRB/args.txt`, on by default on the PS Vita and off elsewhere, with a value that turns it off.

### Colliders on the camera rig (`-mrb-rig-colliders kinematic|game`, PerfPhysics.cs)

CameraFollowing moves the camera rig in every FixedUpdate. In Level 4-3 (the train roof) the rig carries a foreground of 108 transforms: 60 sprites, six lights and the girders `Striker1` and `Striker2`, whose trigger PolygonCollider2Ds have no Rigidbody2D. Box2D treats a collider without a body as static, and moving a static collider rebuilds its shape and broad-phase entry every step.
`kinematic` gives each such collider a kinematic Rigidbody2D when the scene's camera appears (MRB_RIG line).
Behaviour: StrikerDecor's only callback is OnTriggerEnter2D against a Character, and the characters' bodies are dynamic, so the trigger reports as before; Player's raycasts find the girders the same way. `-mrb-rig-log` logs each trigger entry (MRB_RIG_HIT) in either mode to compare; in two 2-minute runs the bot reached no girder in either mode, so that check is still open.

| Level 4-3, build 11, ARM 444 / GPU 222 | fps median (p10-p90) | frame ms | fixed | CameraFollowing.FixedUpdate | prerender |
|---|--:|--:|--:|--:|--:|
| `game` (`r2-43-game`) | 15.4 (12.3-16.9) | 65.1 | 8.9 | 4.1 | 40.3 |
| `kinematic` (`r1-43-kinematic`) | 16.8 (14.6-18.1) | 60.2 | 5.6 | 1.6 | 40.6 |

Visual cost: none.
The same scene on build 10 at ARM 444 ran CameraFollowing.FixedUpdate at 13.6 ms; build 11's other changes (the GPU agent's and the load agent's) account for the rest of that difference.
4-3's remaining cost is `prerender`, 40 ms, with 20-40 sprites and 50-500 particles visible and no image effect on the camera (build 11).

### What "prerender" is: uGUI rebuilding the HUD every frame

`-mrb-canvas-time` (PerfCanvas.cs, build 13) times uGUI's `Canvas.willRenderCanvases` from inside: one handler registered before the first scene (so before uGUI's CanvasUpdateRegistry) and one after, and the gap from the last to the first camera's `onPreCull`.

| build 13, ARM 444 / GPU 222 | prerender | uGUI rebuild | after (batching, renderer updates) | root canvases / graphics |
|---|--:|--:|--:|--:|
| Level 4-3 (`k1-43-canvas`) | 38.6 | 25.5 | 7.5 | 10 / 149 |
| Level 5-5 (`s1-55-shots`) | 26.8 | 9.5-15.6 | 3.2-4.6 | 8 / 151 |

uGUI marks a Graphic dirty in every frame an Animator applies to it (`Graphic.OnDidApplyAnimationProperties` calls `SetAllDirty`), and a dirty Graphic makes its canvas batch again.
The HUD prefab (`PlayerUI`, 116 objects) has 17 Animators: each player slot's Background, Avatar, LifeGauge, Syringue (and its nine variants) and ScoreReal; every character also carries a `BubbleHint` canvas with two Animators.
So most of every level's prerender is the HUD's animation, rebuilt and re-batched on the CPU each frame.

### HUD Animators (`-mrb-ui-anim hidden,nest|rate<n>|off|game`, PerfUi.cs)

Outside the menu, every 0.25 s, each Animator on a UI element is checked:
- `hidden`: paused while a CanvasGroup above it is at alpha 0 (an Animator never animates its own ancestors, so it can't be what shows it again); it resumes where it was.
- `nest`: the animated object gets a Canvas of its own, so its per-frame rebuild re-batches only itself instead of the whole HUD canvas.
- `rate<n>`: the UI Animators are stepped every n frames (`Animator.Update` with n frames of time): their animation runs at 60/n Hz and their rebuilds happen in one frame of n.
- `off`: all UI Animators off outside the menu (measurement only: the HUD's animations freeze).
Only Animators PerfUi itself paused are started again. The flag in `perf.txt` switches the modes live.
Default on the PS Vita: `hidden,nest`. Console measurement pending (the console was paused before the A/B ran).
Visual cost expected: none for `hidden` and `nest`; `rate2` halves the HUD's animation rate.

### Main menu Animators (`-mrb-menu-anim hidden|off|game`, PerfMenu.cs)

The Menu scene keeps about 58 UI Animators playing (every sub-menu's arrows, the level images, the player slots) whether their panel shows or not.
`hidden` (default) pauses, every 0.2 s, a leaf UI Animator while a CanvasGroup above it is at alpha 0 or its rect is wholly off screen.
On the console it pauses 52-53 of 55 (MRB_MENU_ANIM), and the menu's Animator time went from 9.9 ms (b0-menu, ARM 333) to 2.7 ms (ARM 444, `c2-43-cpu444` menu beats). A clean menu-only A/B is still to run.
A paused (disabled) Animator keeps its state: on the console every resume found the state and time it was paused in. But the game's Play and SetTrigger on it while it is disabled are lost.
That hid the STORY level select's arrows (`levels_left_arrow`, `levels_right_arrow`) at every level: an arrow at the end of its Disappear is off screen, so it stayed paused, and the game's `Play("Idle")` at the end of each level change never reached it (console shots `work/sp/shots-base-hidden` against `-mrb-menu-anim game`'s `work/sp/shots-base-game`).
So the rewriter (PerfPasses.cs HookMenuAnimators) sends the game's every `GetComponent<Animator>()` (169 in Menu, 42 elsewhere) through `PerfMenu.Wake`: in the Menu scene a paused Animator is enabled and updated (`Update(0)`) before the game's call, and none the game called is paused for 1 s, so a trigger or Play it gets plays out.
A first version enabled the Animator and played its saved state back right before the game's call, without the update: after Left the right arrow stayed hidden (the game's Play didn't take).

### Blood particle check (`-mrb-particle-check skip|game`, PerfParticles.cs + rewriter HookParticleCheck)

The game's ParticleCheck.LateUpdate copies every live blood particle out and back in each frame (GetParticles/SetParticles, up to 1000 a system, stains living 60-100 s) to place the ones in their first second.
`skip` skips a system's frame when it hasn't emitted for 1.1 s, with a full pass every 0.25 s for the pruning of old stains.
Measured: ParticleCheck.LateUpdate 5.0 ms in Level 3-2 (b8 sweep, ARM 333); 0.17-0.54 ms in 4-3 on build 11 with `skip` (fewer particles there; a same-scene A/B is pending). Visual cost: none expected (the integrator saw stains and bodies stay in Vita3K).

### Decor activation (`-mrb-decor-check <n>|game`, PerfThrottle.cs + rewriter HookDecorCheck)

SpriteManager.Update looks, every frame, at every scenery sprite not yet shown (bounds, Camera.main, a projection) to show it once within two screens ahead: 0.5-1.7 ms a frame at ARM 333. With `4` (default) it runs every 4th frame; a decor two screens ahead shows up to 3 frames later, still off screen. Same-scene A/B pending; no pop-in seen in Vita3K (integrator).

### Garbage collector held (`-mrb-gc held|game`, PerfGc.cs + rewriter HookGcPoints)

From huntdown-vita's Gc.cs: Boehm's collector is disabled (GC_disable) and collects only at a scene start (GameManager.InitStart, behind the loading screen or a checkpoint fade) with 1 MB or more of garbage, when the pause menu opens with 4 MB or more, or at 24 MB of garbage anywhere.
In every build-8 and later run each level showed exactly one collection, at its start (MRB_GC scene: 127-152 ms behind the load, 6.8-10.4 MB collected); none during play. A collection costs 127-152 ms on the console, so without the hold each one during play is a visible hitch; how often that happens without it (`-mrb-gc game`) is still to be measured on the console.

### Rewired without its frame (`-mrb-rewired-direct on|off|check`, PerfInput.cs + rewriter SkipRewiredFrame, AnswerRewiredDirect)

Rewired's InputManager_Base.Update costs 1.2-1.6 ms of every frame on the console even with its keyboard off.
With `on`, once Rewired's Player1 has the PS Vita pad and no other player has a joystick, Rewired's Update returns at once and the game's 229 reads through Rewired.Player (GetButton, GetButtonDown, GetButtonUp, GetNegativeButtonDown, GetAxis, GetAxisRaw by action name) are answered from Unity's pad state, mapped as Rewired's SonyPlaystationVita hardware map and the game's PS Vita joystick map map them.
Default off until a console `check` run (Rewired answers, each answer compared, MRB_DIRECT lines) shows them agreeing.
The check on build 20261126-1406 (`dir4-11-check`, Level 1-1 with vitacompanion presses) found 0 differences in 95,920 answers, so `on` is the PS Vita's default from then on (`-mrb-rewired-direct off` gives Rewired back).

## Results from the other agents

### GPU (the GPU agent; details in docs/gpu.md)

- Level 4-3 and 3-2 are not GPU-bound: in 4-3, GPU 111 vs 222 MHz gives 19.8 vs 19.7 fps; rendering at 480x270, 18.9; the background hidden, 19.6; every light's culling mask 0, 19.6. In 3-2, 29.9 fps at GPU 111 against 30.1.
- Every renderer drawn with one shared unlit material: 4-3 49.5 fps with prerender 37 -> 8 ms; 3-2 30.1 -> 34.8 fps. (To be reconciled with the uGUI split above: a combined A/B is planned.)
- `-mrb-gpu-bcg auto` (skip BrightnessContrastGamma when it is an identity pass at GAMMA 100) saves about 2 ms in 4-3. Build 15 has a bug where it never re-enables below 100 after passing 100; fixed in build 16.
- Overdraw is 1.3-3.6 screen layers everywhere except Level 6-1 (12.6: rain and smoke particles).
- The CRT filter (Options > DISPLAY) costs about 10 ms of GPU a frame when on.
- The Vita build had dynamic and static batching off (`enableDynamicBatching 0`: the export left m_BuildTargetBatching empty, so PSP2 took the default); the PC game has it on. Builds up to 17 still have it off (checked in build 17's globalgamemanagers); the pipeline rule that turns it on for PSP2 is coming in build 18.

### Loads (the load-time agent)

- Loads are CPU-bound: at ARM 444 menu to 1-1 41.5 s, level to level 23.0-24.6 s; at 333, 65.9 and 35.9-36.1 s (1.57 times slower).
- A load is a few main-thread stalls of 3-19 s, an activation frame of 9-11 s and a stretch of normal frames; a level load reads 65-116 MB, about 95% textures.
- Its flags from build 11 on: `-mrb-load-priority high`, `-mrb-load-keep table` (textures shared with the next level stay resident across the load), `-mrb-load-resident` (3 MB of player UI, blood and body prefabs kept), and from build 12 an upload time slice and buffer (16 ms / 16 MB during loads).

### Dynamic batching A/B (prepared)

Build 18 differs from build 17 in more than batching (a file-by-file diff of the two builds: 18 of 218 files, 101 MB): globalgamemanagers (two bytes: BuildSettings.enableDynamicBatching 0 -> 1, and GraphicsSettings useScreenSpaceShadows 1 -> 0, which nothing uses), the code (global-metadata.dat and il2CppAssemblies.suprx: the code agent's on-demand character loading, Characters.cs and the rewriter's LoadCharactersOnDemand, and the lighting agent's DiagLights probes), resources.assets, unity_builtin_extra and seven sharedassets files (0, 1, 2, 4, 8, 23, 34), and the LiveArea art.
So the clean A/B is build 17 against `work/perf/build-b17b`: build 17 with the single byte of enableDynamicBatching set to 1 (a one-file sync). `work/perf/session-batching.sh` runs Level 4-3 on 17, 17b and 18 with the same flags and clocks (ARM 444 / GPU 222, `-mrb-canvas-time`), switching `-mrb-ui-anim` live between game and hidden,nest.

### Dynamic batching A/B (measured, console .151)

Level 4-3, ARM 444 / GPU 222, `-mrb-light-baked off -mrb-gpu-bcg game -mrb-canvas-time`, `-mrb-ui-anim` switched live (`bat-43-b17`, `bat-43-b17b`). Build 17 against build 17b, which differs from it by the one byte of `enableDynamicBatching`:

| `-mrb-ui-anim` | build 17 (batching off) fps / frame ms / uGUI rebuild | build 17b (batching on) |
|---|--:|--:|
| game | 15.1 / 67.3 / 24.0 | 15.9 / 63.6 / 21.7 |
| hidden,nest | 14.7 / 68.2 / 24.3 | 15.9 / 63.0 / 21.9 |
| off | 16.7 / 60.0 / 18.2 | 16.4 / 61.2 / 21.5 |

Dynamic batching is worth at most about 1 fps in 4-3 (the camera submission, "render", stays 2.8-3.6 ms either way); it is on from build 18.
The HUD Animators are **not** what keeps uGUI busy: with every UI Animator off, uGUI still rebuilds for 18-22 ms a frame. Something else dirties the 115 graphics of the `_Global` canvas (and the 17 of Player1UI) every frame; a stall sample inside the rebuild is next. `-mrb-ui-anim hidden,nest` gains nothing measurable here.
The build 18 run of this A/B was skipped: 17b already isolates batching, and 18 also differs in code and assets.

### Lighting with per-pixel lights drawing (build 21, console .151)

ARM 444 / GPU 222, `-mrb-gpu-bcg game -mrb-canvas-time`, lights.txt switched live every 30 s (`lb21-4-3`, `lb21-5-2`, `lb21-5-5`); fps median (p10-p90), frame / prerender / render in ms:

| Scene | baked game (lights skipped, as before) | baked off, lit game (the game's look) | baked off, onepass | baked off, tint |
|---|--:|--:|--:|--:|
| 4-3 | 15.7 (15.4-16.3), 63 / 39 / 2.7 | 15.4 (14.6-16.4), 65 / 39 / 2.8 | 16.3 (14.3-17.3), 62 / 39 / 2.9 | 15.1 (13.3-15.7), 66 / 39 / 3.2 |
| 5-2 | 27.5 (15.7-33.7), 37 / 13 / 9.1 | 16.4 (7.9-24.8), 62 / 30 / 8.4 | **29.2 (18.9-37.5), 34 / 13 / 4.3** | 9.7 (8.2-10.2), 103 / 66 / 8.0 |
| 5-5 | 5.3 (3.3-27.8) | 6.0 (3.3-50.3) | 7.1 (3.8-10.7) | 6.0 (5.6-7.3) |

- **5-2 (31 Important spots, 68 points):** drawing the game's per-pixel lights costs 11 fps (27.5 -> 16.4) and the waits land in prerender (13 -> 30 ms): the main thread waits for the GPU there. `onepass` gives 29.2 fps, faster than with the lights skipped, and keeps them lit. `tint` (the game's passes with a cheaper colour replacement) is far slower (9.7).
- **4-3:** lighting makes no difference; the frame is CPU-bound (uGUI layout, above).
- **5-5:** CPU-bound by its fixed steps (Character.FixedUpdate 22-73 ms a frame: the boss arena's crowd of about 30 characters stepping several fixed steps a frame at 5-7 fps), whatever the lighting. Its boss phase now draws lit on the console with `-mrb-light-baked off` (screenshots `lb21-5-5/pull/shots/t0174`, `t0204`), where it drew black before.
- Recommendation: `-mrb-lit onepass` as the PS Vita default (the lighting agent's call: a one-word change in PerfLights). Visual cost (docs/lighting.md): spots keep their cones; a sprite with more than four lights loses the weakest ones; 5-2's look stays close to the game's.

### Layout groups and the shaking camera (build 22, console .151)

`-mrb-ui-anim hidden,nest` plus `layout-off` / `layout4` / `layout8`, switched live (`ly22-4-3`, `ly22-2-1`), ARM 444 / GPU 222, fps median and uGUI rebuild ms:

| Scene | hidden,nest | + layout-off | + layout4 | + layout8 |
|---|--:|--:|--:|--:|
| 4-3 | 16.4 / 21.0 | 16.8 / 17.3 | 13.3 / 30.6 | 14.1 / 24.0 |
| 2-1 | 36.8 / 7.0 | 38.3 / 2.3 | 25.8 / 16.9 | 34.8 / 9.0 |

- In 2-1 the layout groups are most of uGUI's rebuild (7.0 -> 2.3 ms with them off); 2-1 now runs 36-38 fps.
- Throttling them (`layout<n>`) is worse than leaving them alone: switching a layout group off and on marks its whole tree for rebuild.
- In 4-3 they are only 4 ms of the 21: the rest comes from CameraShake moving Level 4-3's camera every frame (the train) while the HUD canvases are Screen Space - Camera (PlayerGUI, the global UI, the score and the hints set `worldCamera = Camera.main`), so the whole HUD is re-aligned and rebuilt every frame. Build 23 adds `overlay` (camera-space root canvases drawn as Screen Space - Overlay) to measure that; its visual cost is that the HUD stops going through the camera's image effects (gamma, the CRT filter) and always draws above the world.

### The HUD as overlay canvases (`-mrb-ui-anim ...,overlay`, build 23, console .151)

Live A/B (`ov23-4-3`, `ov23-2-1`), ARM 444 / GPU 222, `-mrb-lit onepass` (build 23's default), fps median (p10-p90) and uGUI rebuild / after ms:

| Scene | hidden,nest | + overlay | + overlay, layout-off |
|---|--:|--:|--:|
| 4-3 | 15.9 (11.5-17.2), 21.1 / 7.1 | **47.9 (33.8-54.4), 3.1 / 1.6** | 47.8 (33.4-58.4), 1.2 / 3.5 |
| 2-1 | 37.9 (22.3-39.3), 7.1 / 1.9 | 40.5 (28.8-41.2), 7.1 / 1.3 | **56.8 (31.5-57.7), 1.1 / 1.4** |

- `overlay` turns the HUD's 10 camera-space root canvases into Screen Space - Overlay (MRB_UI overlay). In 4-3, where CameraShake moves the camera every frame, that takes uGUI from 28 to under 5 ms a frame and the level from 16 to 48 fps.
- Visual: the HUD draws in the same place (screenshots `ov23-4-3/pull/shots/t0116` before and `t0145`, `t0176` after: timer, avatar, life gauge and hit counter look the same). Its cost: the HUD no longer goes through the camera's image effects, so the gamma option, the CRT filter and the flashbang wash-out no longer apply to the HUD, and the HUD always draws above the world.
- `layout-off` adds 16 fps in 2-1 (its remaining 6 ms of layout rebuilds), but freezes every layout group and size fitter, including the dialog bubbles' and the pause menu's; it stays an option until the costly group is found and only that one is frozen.
- Default from the next build: `hidden,nest,overlay`.

### Level 4-3 on build 24's defaults (console .151)

Build 24 (4984366f): `-mrb-ui-anim hidden,nest,overlay`, `-mrb-lit onepass`, `-mrb-light-baked off`, the physics agent's `-mrb-max-steps 3 -mrb-fixed-idle 4 -mrb-fixed-cache on` (MRB_PHYS settings), batching on, GC held, rig colliders kinematic, particle/decor/lookup on; only the clocks pinned (444/222). Run `d24-43-defaults`:

| | fps median (p10-p90) | frame ms | prerender | uGUI rebuild / after | fixed | update | render | free main MB |
|---|--:|--:|--:|--:|--:|--:|--:|--:|
| Level 4-3, build 24 | **54.8 (42.4-58.6)** | 18.3 | 4.6 | 2.9 / 1.5 | 1.1 | 4.3 | 2.2 | 161 |
| Level 4-3, build 8 (baseline, ARM 333) | 10.4 (9-11) | 95.5 | 55.7 | - | 17.9 | 9.4 | 3.3 | 107 |

The main thread now spends about 4.3 ms in Updates (Rewired 1.0, Character.LateUpdate 0.9), 2.2 submitting the camera, 4.6 before it (uGUI 4.4 of that), 1.1 + 1.1 in fixed steps and physics: 18.3 ms, just over the 16.7 of 60 fps.

Load times on build 24 (the load agent's S/T runs, `-mrb-menu-settle 20`): menu to Level 1-1 12.6 s with `-mrb-load-resident boot` against 24.7 s with `on`; level to level 13-16 s. `boot` is the PS Vita default from build 25 (docs/loading.md).

### Lighting modes on build 25 (the lighting agent's list/list8; console .151)

ARM 444 / GPU 222, one launch per mode, `-mrb-scene-lit -` plus the given `-mrb-lit` (runs `l52-*`, `l43-*`; docs/lighting.md). fps median (p10-p90), frame / late / prerender / render ms:

| Run | fps | frame | late | prerender | render | valid? |
|---|--:|--:|--:|--:|--:|---|
| l52-game (the game's look) | 25.8 (15.0-36.6) | 38.8 | 2.5 | 17.4 | 4.9 | yes |
| l52-onepass | 46.6 (25.9-51.9) | 21.5 | 2.1 | 5.1 | 2.8 | yes |
| l52-list-t0 (`list`, tiles 0) | 42.7 (24.7-47.9) | 23.6 | 4.1 | 5.7 | 2.5 | yes |
| l52-list8-t0 (`list8`, tiles 0) | 39.9 (19.3-43.8) | 25.3 | 4.4 | 5.2 | 3.7 | yes |
| l52-list (tiles 6) | 46.7 | 21.6 | 3.1 | 4.9 | 2.4 | no: tiling threw "Sprite is not packed" (most sprites unlit) |
| l52-list8 (tiles 6) | 43.9 | 24.0 | 3.4 | 5.2 | 2.6 | no: 50 "not packed" errors |
| l52-default | 47.3 (26.5-56.0) | 21.3 | 1.9 | 6.0 | 2.7 | runs onepass: the scene override never applied (fixed for build 27) |
| l43-onepass | 54.4 (35.7-59.0) | 18.4 | 1.8 | 5.0 | 2.1 | yes |
| l43-list8 (tiles 6) | 50.8 (36.9-56.7) | 20.4 | 2.6 | 4.6 | 2.2 | partly: 57 "not packed" errors |

- In 5-2, `list8` without tiles costs about 7 fps against `onepass` (39.9 against 46.6), the ranking in `late` about 2.3 ms, and is still 14 fps faster than the game's own passes (25.8).
- Look, 5-2 at 0:23 (`l52-game/pull/shots/t0108`, `l52-list8-t0/pull/shots/t0108`, `l52-onepass/pull/shots/t0107`): `list8` keeps the floor's spot pools and the room's pink-purple light as in the game, a little darker around the chandelier; `onepass` leaves much of the room dark.
- In 4-3 (lighting doesn't matter there), the ranking costs `list8` about 0.8 ms of `late` and 3.6 fps against `onepass`.

## The second console (192.168.1.151, from 2026-11-25)

From 2026-11-25 02:50 the port has its own PS Vita at 192.168.1.151 (lock `~/.t3/vita-device-151.lock`); the earlier results are from the shared one at .139. The new unit runs PSVshell, which starts the shell at ARM 500 / GPU 111; in the game MrbClock's targets apply: MRB_CLOCK start 333/166/222/166 (ARM/GPU/bus/crossbar), set 444/222, and vitacompanion's `perf` during play reads cpu=444, gpu_core=222, gpu_xbar=166 (`work/perf/runs/n1-43-b20-defaults/perf.txt`). vitacompanion's `perf` also sees the game on this unit (app fps 14-18 in 4-3), which it never did on .139.

Build 20 with its defaults (light-baked off, ui-anim hidden,nest, bcg game, batching off, GC held, rig colliders kinematic, particle/decor/lookup on), ARM 444 / GPU 222, Level 4-3 (`n1-43-b20-defaults`):

| | fps median (p10-p90) | frame ms | prerender | uGUI rebuild | after | fixed | update | free main MB (min) |
|---|--:|--:|--:|--:|--:|--:|--:|--:|
| build 20, .151 | 16.5 (15.6-17.9) | 60.9 | 37.7 | 21.0 | 7.0 | 5.7 | 7.3 | 149 |
| build 21, .151 (`d1-43-b21-defaults`: build 20 with `-mrb-gpu-bcg auto` back as the default) | 16.1 (15.2-17.2) | 62.0 | 38.3 | 21.2 | 7.1 | 5.2 | 6.9 | 164 |
| build 11, .139 (`r1-43-kinematic`, for comparison) | 16.8 (14.6-18.1) | 60.2 | 40.6 | - | - | 5.6 | 5.4 | 106 |

free main memory at its lowest in 4-3 rose from 106 MB (build 11) to 149 MB (build 20: the on-demand characters and the load agent's changes).
MRB_CANVAS by root canvas in 4-3: `_Global` 115 graphics (1 Animator), `Player1UI` 17 graphics (5 Animators, each now with its own canvas), `_Game` 15, the rest empty; uGUI still rebuilds for 21 ms with `hidden,nest`, so nesting the animated objects is not enough. The next runs switch `-mrb-ui-anim` between game, hidden,nest and off to see whether the Animators are the cause at all.

### What keeps uGUI busy: a layout rebuild every frame (stall sample, build 21)

`-mrb-stall-sample 12` in Level 4-3 (`st1-43-prerender`, dump `psp2core-1795569772-0x0000123ae1`, read with `tools/perf_stack.py --build work/perf/build-b21`) caught the main thread 12 ms into prerender in:
`Canvas.SendWillRenderCanvases` -> `CanvasUpdateRegistry.PerformUpdate` -> `LayoutRebuilder.Rebuild` -> `PerformLayoutControl` -> `HorizontalLayoutGroup.SetLayoutHorizontal` -> `SetChildrenAlongAxis` -> `LayoutUtility.GetLayoutProperty` -> `Component.GetComponents` (native `GetComponentsImplementation`).
The render thread was idle, waiting for commands (`GfxDeviceWorker::RunCommand` -> `HandleReadOverflow`), so this is pure main-thread uGUI layout work, re-done every frame.
The HUD's horizontal layout groups are PlayerUI's `Background/Score` (the score and gray-score texts) and `Background/Buttons`; BubbleTaunt and the cinematic texts have nested layout groups and fitters; GlobalObject's pause-menu controls panel has three vertical ones. Something marks one of them for rebuild every frame even with every UI Animator off.
Build 22 adds `-mrb-ui-anim layout-off` (every LayoutGroup and ContentSizeFitter off outside the menu, keeping their last layout: measurement) and `layout<n>` (on for one frame in n) to measure and then cap it.

### Which build has what (console .151 runs)

| Build | VPK | What it adds for these measurements |
|---|---|---|
| 17 | eee84c9c | PerfInput (Rewired direct, off), PerfCache, PerfUi fixes, PerfStall fixed mode; dynamic batching off |
| 17b | (local) | build 17 with only `enableDynamicBatching` set |
| 18 | d67f6545 | dynamic batching on, on-demand characters (code only), DiagLights |
| 19 | b0b25509 | `-mrb-light-baked off` default, on-demand characters (assets) |
| 20 | c9db9d4c | reload-test fix, `-mrb-gpu-bcg game` default |
| 21 | 9b75c38a | `-mrb-gpu-bcg auto` default again |
| 22 | 7ed080e1 | PerfUi `layout-off` / `layout<n>`, the load agent's async resident boot |
| 23 | d48b516a | PerfUi `overlay`. Rewrite ran at 04:58, so it has none of the physics agent's PerfPhysicsPasses.cs / PerfPhysicsStep.cs (05:01), nor its serialized `Character.mrb_idle` field (checked: absent from the metadata) |

### `-mrb-gpu-depth` back to `game` (from build 28; passed explicitly on build 27)

The GPU agent's `-mrb-gpu-depth auto` (the PS Vita default from build 11 to 27) cleared a camera's `depthTextureMode` while its SunshaftEffect was off. The load agent's audit found it likely frees the depth texture that the sun-shaft composite samples when the game turns the effect on again for a pulse (fatalities, endings): the integrator's `sceGxmTextureGetData` crash on the graphics thread. The default is `game` from build 28, and every build-27 run here passes `-mrb-gpu-depth game`.
What it costs: after the first sun-shaft pulse in a scene, every later frame renders a depth texture again (one more render target and pass a frame; sprites write no depth, so it is empty). None of the measurements in this file isolate it: the runs above played no fatality or ending before their beats, so their numbers don't include that cost either way.

### Build 27 check session (console .151, `-mrb-gpu-depth game`)

- **4-3 on the defaults: 29.1 fps** (p10 25.5, p90 32.4; `c26-43-defaults`), against 54.8 on build 24: uGUI rebuild 10.8 ms against 2.9. The red-line fix had left the level's `_Game` canvas in camera space, and in 4-3 the shaking camera rebuilds it every frame. The tree (for build 28) converts `_Game` again and stretches its full-screen children (the chapter Title card and the Fade, 2000x1200 rects on a camera-sized canvas) to the canvas, which removes the edge that was the red line.
- **Rewired direct, `check` mode** (`dir2-11-check`, Level 1-1 played through vitacompanion presses): it engaged (`Player1's pad: Sony Playstation Vita in slot 1, read directly`), and Player1's answers matched Rewired's in all 176,974 compared. All 487 differences were Rewired's System player (id 0), which reads every controller: its GetButton(Right/Left/Up/Down/Grab/Punch) and GetButtonDown(Jump/Select) follow the pad. The tree answers System as Player1; the default stays `off` until a clean check on the next build.
- **Death reload** (`c26-21-reload`, `-mrb-load-reload 30`, the game's own `GameManager.MissionFailed` restart): three reloads of 2-1 in 3.5-3.7 s each, the level replays, free main memory 172 MB after the third, no exception and no crash dump.

### Lighting modes on build 27 (console .151, `-mrb-gpu-depth game`)

Same runs as build 25, suffix `-b27`. All numbers here are about 3-5 fps (and 2.5 ms of prerender) lower than they'd be on build 28: build 27 left the `_Game` canvas in camera space (above).

| Run | fps (p10-p90) | frame | late | prerender | render |
|---|--:|--:|--:|--:|--:|
| l52-game | 22.8 (12.5-30.5) | 44.3 | 2.6 | 17.9 | 5.1 |
| l52-onepass | 41.6 (22.2-55.5) | 24.0 | 2.2 | 7.7 | 2.6 |
| l52-list | 35.1 (17.5-48.9) | 29.1 | 4.7 | 7.6 | 2.9 |
| l52-list8 | 36.0 (17.5-44.3) | 27.9 | 4.4 | 7.3 | 3.6 |
| l52-list8-t6 (tiles 6) | 31.3 (15.9-38.4) | 32.4 | 5.1 | 8.4 | 3.6 |
| l52-default (list8 by the scene list) | 32.5 (15.0-43.2) | 30.8 | 4.7 | 8.0 | 3.6 |
| l43-onepass | 28.4 (18.4-30.3) | 35.2 | 2.7 | 15.8 | 2.2 |
| l43-list8 | 26.8 (18.0-29.4) | 37.3 | 3.9 | 15.8 | 2.8 |

- The scene list now applies: l52-default logs `scene_mode=list8` and `list engaged: 8 lights per sprite, 45 sprites (0 of them tiles), 92 point and spot lights` at Level 5-2's start. No "not packed" error in the tiles run.
- Tiles (`-mrb-light-tiles 6`) cost about 5 fps in 5-2 over list8 without them.
- list8 in 5-2: about 13 fps above the game's own passes, 5-9 below onepass; the integrator's Vita3K check finds it looks like the game in 5-2, 8-1, 7-3 and 2-2.

### Build 28 check (console .151)

- Level 4-3 on the defaults (`c28-43-defaults`): **50.5 fps** (p10 38.2, p90 57.4), frame 19.9 ms, uGUI 3.1 + 1.6 ms. `MRB_UI overlay: ... Player1UI, _Game (2 fitted)` and `_Global (3 fitted)`: the HUD and the level's `_Game` canvas are overlays again, their full-screen children fitted to the screen.
- Rewired direct, `check` (`dir3-11-check`): Player1 matched Rewired in every answer again; the System player still differed in 493 of 176,961, because Rewired reports its reads as id 0 while the asset gives it 9999999. The tree (build 29) counts id 0 as the System player and logs the id it finds. Default stays `off` until a clean check.

## Current state: build 28 sweep (console .151, 2026-11-25)

Build 28 (64602341) with every default as shipped (overlay HUD with `_Game` fitted, onepass and list8 in 5-2/7-3/2-2/8-1, light-baked off, physics max-steps 3 / idle 4 / cache, batching, GC held, resident boot, depth game), clocks 444/222 pinned. `-mrb-sweep 90` with `-mrb-autoplay -mrb-god`, runs `sw28-a`, `sw28-b`; fps median (p10-p90), main-thread ms per frame.

| Scene | build 8 baseline (ARM 333) | **build 28** | frame | fixed | update | late | prerender | render | free main MB (min) | load s |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| Tutorial | 24.5 | **59.4** (33.9-59.9) | 16.9 | 0.6 | 3.9 | 1.5 | 5.8 | 1.8 | 174 | 21.7 |
| Level 0-1 | - | **59.4** (35.7-60.1) | 17.0 | 0.5 | 4.0 | 1.6 | 5.8 | 1.9 | 175 | - |
| Level 1-1 | 19.7 | **46.3** (25.4-57.8) | 21.4 | 0.8 | 5.3 | 1.9 | 5.4 | 2.2 | 165 | 12.1 |
| Level 2-1 | 25.2 | **40.4** (26.7-47.0) | 24.8 | 1.8 | 6.1 | 2.7 | 8.4 | 1.5 | 152 | 16.4 |
| Level 3-2 | 10.6 | **42.8** (21.7-44.2) | 23.3 | 0.9 | 5.6 | 3.2 | 4.3 | 5.6 | 163 | 12.1 |
| Level 4-3 | 10.4 | **48.5** (34.0-55.6) | 20.6 | 1.3 | 4.8 | 2.2 | 5.1 | 2.1 | 148 | 18.5 |
| Level 5-2 (list8) | 20.8 | **38.5** (25.5-45.4) | 26.1 | 1.0 | 6.2 | 4.5 | 5.7 | 3.5 | 160 | 15.9 |
| Level 5-5 | 5.3 (build 21) | **18.0** (13.8-58.8) | 55.6 | 18.7 | 9.4 | 9.1 | 4.7 | 4.1 | 176 | 25.0 |
| Level 6-1 | 21.3 | **40.6** (23.5-52.6) | 24.7 | 1.2 | 5.2 | 2.8 | 6.3 | 3.1 | 150 | 18.5 |
| Level 7-1 | 18.5 | **47.7** (27.4-58.9) | 21.3 | 1.3 | 4.4 | 2.7 | 4.6 | 2.7 | 162 | 12.2 |
| Level 8-1 (list8) | - | **40.6** (23.7-44.3) | 24.6 | 1.3 | 5.5 | 4.2 | 6.1 | 2.7 | 143 | 19.7 |
| Level 8-5 | - | **33.8** (21.9-40.7) | 29.8 | 1.6 | 7.7 | 2.8 | 6.4 | 5.2 | 155 | 24.2 |
| Survival 4 | - | **47.4** (29.4-54.4) | 21.0 | 1.6 | 4.7 | 2.0 | 5.0 | 3.0 | 143 | 18.3 |

No crash, no hang, no exception-storm in either sweep. Loads (MRB_LOAD) are 12-25 s, against 57-71 s in the baseline.
60 fps holds in the Tutorial and Level 0-1. The levels run 34-48 fps median with dips to 22-34; 5-5's boss arena (33 characters) is still CPU-bound in its fixed steps at 18 fps (the physics agent's work). Nothing reaches a steady 60 in a fight: the remaining main-thread time is spread over the game's Updates (4-8 ms, Rewired about 1 of it), LateUpdates (2-4.5; list8's light lists in 5-2 and 8-1), uGUI and renderer updates (4-8), camera submission (1.5-5.6) and physics (1-2).

### Long memory and screenshot run (build 28, console .151)

One continuous `-mrb-sweep 60` over 15 scenes (1-1, 1-2, 1-3, 2-1, 2-2, 2-3, 3-1, 3-2, 3-3, 4-1, 4-2, 8-1, 8-2, 8-4 as the 14th, Survival 2), autoplay and god mode, a screenshot every 10 s (415 shots; each stalls about 1 s, so the fps below are 10-15% low), run `long28`:

| Scene | load s | fps (whole 60 s) | free main MB (min) | free CDRAM MB (min) |
|---|--:|--:|--:|--:|
| 1-1 | 17.9 | 39.3 | 166 | 0.0 |
| 1-2 | 13.2 | 24.2 | 174 | 0.1 |
| 1-3 | 15.0 | 34.5 | 178 | 0.6 |
| 2-1 | 16.9 | 33.3 | 162 | 0.0 |
| 2-2 (list8) | 14.9 | 12.5 | 139 | 0.0 |
| 2-3 | 12.4 | 36.8 | 163 | 4.1 |
| 3-1 | 13.1 | 24.5 | 145 | 0.0 |
| 3-2 | 11.1 | 32.7 | 163 | 9.7 |
| 3-3 | 11.9 | 28.5 | 161 | 1.9 |
| 4-1 | 9.6 | 36.7 | 161 | 22.5 |
| 4-2 | 12.6 | 35.5 | 156 | 0.1 |
| 8-1 (list8) | 19.9 | 31.8 | 139 | 0.0 |
| 8-2 | 13.6 | 28.8 | 153 | 0.0 |
| 8-4 | 13.6 | 33.2 | 148 | 0.1 |
| Survival 2 | 12.9 | 39.3 | 160 | 2.2 |

- Memory: free main memory stays between 139 and 178 MB over 40 minutes and 15 loads with no downward trend; `-mrb-load-keep` doesn't push it down.
- No vanishing texture: 8-4's top-left room tile and Survival 2's background draw in every shot (`long28/pull/shots/t1401`-`t1471-Level_8-4`, `t1502`-`t1532-Survival_2`).
- One NullReferenceException in 15 scenes (8-4, at 1461 s); no crash.
- Level 2-2 at 12.5 fps (list8 in the scene list) and 1-2/3-1 at 24 fps are the slowest scenes here; neither was in the measured sweeps, and they are the next to look at.

### The physics agent's 5-5 A/B (build 28, console .151; docs/physics.md)

Live-switched through perf.txt, `-mrb-difficulty 3`, ARM 444 / GPU 222, depth game (runs `ph1-55-steps`, `ph2-55-idle`, `ph3-55-hz`, `ph4-43`). fps median, fixed-step ms, steps a frame and game speed (MRB_PHYS medians):

| Run / setting | fps | fixed ms | steps/frame | speed |
|---|--:|--:|--:|--:|
| ph1 5-5, all game (no cap, no idle, no cache) | 11.5 | 46.2 | 4.29 | 1.00 |
| ph1, idle 4 + cache | 19.8 | 17.2 | 2.55 | 1.00 |
| ph1, + max-steps 3 (the default) | 21.1 | 14.2 | 2.33 | 0.99 |
| ph1, max-steps 2 | 24.9 | 9.7 | 1.84 | 0.93 |
| ph2, cache only | 18.4 | 22.5 | 2.62 | 0.96 |
| ph2, idle 4 + cache | 16.9 | 22.8 | 2.82 | 0.94 |
| ph2, idle 8 | 16.3 | 22.6 | 2.84 | 0.91 |
| ph2, idle 4 + sleep | 15.5 | 22.6 | 2.85 | 0.88 (min 0.24) |
| ph3, 50 Hz (default) | 17.5 | 20.2 | 2.72 | 0.95 |
| ph3, 30 Hz | 27.6 | 3.5 | 1.09 | 1.00 |
| ph3, 25 Hz | 31.3 | 2.2 | 0.80 | 1.00 |
| ph3, iterations 4,2 | 20.3 | 6.8 | 1.92 | 0.90 |
| ph4 4-3, all game | 47.4 | 1.6 | 1.05 | 1.00 |
| ph4 4-3, defaults | 58.3 (6 beats) | 1.0 | 0.86 | 1.00 |

- The fight's phase changes between segments (the crowd, the Butcher's attacks), so segments of one run differ by a few fps on their own; ph1's idle + cache step (11.5 -> 19.8) is the clear one.
- 30 Hz or 25 Hz fixed steps nearly double 5-5's frame rate (17.5 -> 27.6 / 31.3) and keep game speed at 1.0. In ph3's screenshots at 30 and 25 Hz (`ph3-55-hz/pull/shots/t0212`, `t0272`) nobody stands outside the arena's walls; a longer play check is still needed before changing the game's physics rate.
- `-mrb-max-steps 2` buys 3-4 fps for 7% game slowdown in the heaviest seconds.
- 4-3 isn't affected by the physics settings (about 1 fixed step a frame there).

## Paused (2026-11-25 09:40, by the user)

Console .151 left clean: game quit, `args.txt` empty, `perf.txt` and `lights.txt` removed, device lock released.
Build 30 (23930cbf, copy in `work/perf/build-b30` with `il2cpp_b30.elf` as its symbols) is installed on the console.

The build-30 session (`work/perf/session-b30.sh`) was stopped part-way:
- done: sync; `ph5-55-late` (the physics agent's LateUpdate/Update/anim idle gates; log in `work/perf/runs/ph5-55-late`, not yet read out for the physics agent);
- interrupted: `st30-55-update`, the 5-5 stall sample in the Update phase. The sample itself fired (a new dump on the console, `psp2core-1795588722-0x00031e3227-eboot.bin.psp2dmp`, 09:38:59 local), but it wasn't pulled: `uv run tools/vita.py crashes --pull --name psp2core-1795588722-0x00031e3227-eboot.bin.psp2dmp --build work/perf/build-b30`, then `uv run tools/perf_stack.py work/vita/dumps/<dump> --build work/perf/build-b30`;
- not run: `st30-55-prerender` (the second 5-5 stall sample) and the Rewired direct re-check (`TAG=4 bash work/perf/session-direct.sh`; if clean, make `-mrb-rewired-direct on` the PS Vita default in tools/compat/PerfInput.cs).

Still to do after that: the 2-2 lighting A/B and the 5-2/8-1 list-cost runs on build 31 (docs/lighting.md: l22-game, l22-onepass, l22-list, l22-list8, l22-onepass-nofx, plus 5-2 and 8-1 on defaults).

## Status (2026-11-24 22:40, console paused by the user)

Where the frame goes now, Level 4-3 at ARM 444 / GPU 222 on build 13: about 62 ms (16 fps). uGUI's per-frame HUD rebuild and batching are 33 ms of it, the rest is the game's scripts (about 8 ms), the fixed steps (about 6 ms at this frame rate), camera submission (3 ms), Animators (2 ms) and the engine's renderer updates.

| Scene | baseline (build 8, ARM 333) | best measured so far | what changed |
|---|--:|--:|---|
| Level 4-3 | 10.4 fps | 16.8 fps (build 11, ARM 444, rig colliders kinematic) | ARM 444 (+28%), rig colliders kinematic (+9%) |
| other scenes | 10.6-25 fps | not re-measured since build 8 | |

Not reached: 60 fps anywhere in play. All numbers so far were taken with per-pixel point and spot lights not drawing (see Lighting); with them drawing, the GPU cost rises. The main menu was 27 fps (ARM 333) before PerfMenu.

Ready in build 18 (d67f6545: build 17 plus dynamic batching on for PSP2; copy in work/perf/build-b18) and waiting for the console:
1. The HUD A/B in 4-3 (`-mrb-ui-anim` game / hidden,nest / rate2 / off, live through perf.txt) with `-mrb-canvas-time`, and the GPU agent's counting material with UI on, to split the 33 ms between Animator-driven rebuilds and per-graphic material work; on build 18, also with dynamic batching on.
2. Level 5-5's fixed steps (Character.FixedUpdate 25.6 ms, LateUpdate 8.2 ms at about 5.6 fixed steps a frame): `-mrb-stall-sample 10 -mrb-stall-from fixed`, then `tools/perf_stack.py` on the dump.
3. The Rewired direct check run (`-mrb-rewired-direct check` with buttons pressed through vitacompanion), then `on` and its gain.
4. The lookup cache (`-mrb-lookup-cache`), particle skip and decor check A/Bs in 3-2 and 2-1.
5. A full sweep on the final defaults (every chapter, Survival 4, the 8-5 boss), the memory sweep with `-mrb-shots` the integrator asked for (texture vanishing, 8-4's tile, free_main at each load's low point), and a checkpoint reload.
If 60 can't be held in the heavy scenes after these, the fallback is a fixed 30 fps (`-mrb-vsync 2`), reported per scene rather than applied silently.

## Fixed: black loading screen from the menus (found 2026-11-25 22:40 in builds 28-30 and ff242b04; fixed in 20261126-1006-8a705c55)

After a level loads from the real menus, GameLoader waits on its loading screen for START. The screen was black: the loader's canvas (`_Loader/Canvas`) is camera-space on Camera.main, and PerfUi's `overlay` mode draws `_Game` (with its full-screen Fade, fitted) as an overlay on top of it.
The sweeps never saw it because `-mrb-level` / `-mrb-sweep` skip the wait.
Fix: `PerfUi.LoaderOverlay` converts the root canvas under `_Loader` to an overlay, sorted above every other overlaid canvas, once its camera is Camera.main or gone (until then LoadingCamera draws it with the CRT filter). Log: `MRB_UI overlay: 1 camera-space canvases drawn as overlay: _Loader/Canvas (order 4000, 3 fitted)`.
The earlier workaround flags (`overlay=...+Canvas`) are no longer needed; args.txt on .151 is empty again.

The ~11 s freeze after START (`Characters.Load` reading the fighter synchronously: SergueiPrefab in 10661-11552 ms) is gone too: `Characters.Preload`, called from `PerfLoad.LoaderAwake`, starts `Resources.LoadAsync` of each chosen character's prefab and spawn prefab when the Loading scene starts, and `Load` takes the result (`-mrb-chars-preload off` turns it off).
Verified on .151 (2026-11-26, menus -> Tutorial with Sergei): the loading screen showed PRESS START, `MRB_CHARACTERS loaded SergueiPrefab in 29 ms (preloaded)`, and the level started at once after START. The Tutorial's load (`MRB_LOAD`) took 30.1 s with the preload in it, with `-mrb-shots 5` stalling about 1.2 s every 5 s.

## Fixed: black score screen after a boss level (found 2026-11-27 by the user on .151, story mode, Level 1-3)

The score screen at the end of a boss, survival or versus level (`GameManager.EndLevel` loads the EndScore scene additively and merges it into the level: `MRB_LIGHTS scene scene=Level 1-3+EndScore`) was black.
Same cause as the loading screen above: EndLevel fades the level to black first (`FadeInOut.ForceEndScene`, `_Game`'s full-screen Fade at alpha 1), and the score's root canvas (`_ScoreManager/Canvas`, order 1000) is camera-space (`GameScore.Awake` gives it Camera.main). In camera space it draws above the Fade; with `_Game` an overlay (`-mrb-ui-anim ...,overlay`) the Fade covered it.
The sweeps never saw it: the harness's Start and Next presses go through the score screen in about a second.
Fix: `PerfUi` converts that canvas to an overlay as well, sorted above every other overlaid canvas (its own 1000 is already above them). Log: `MRB_UI overlay: 1 camera-space canvases drawn as overlay: _ScoreManager/Canvas (order 1000, 1 fitted)`. No cost: the canvas exists only on the score screen, and it is found in the overlay mode's existing scan every 0.25 s. `-mrb-ui-anim hidden,nest` (no overlay) is the fallback, as before.
Reproduce: `-mrb-level 1-3 -mrb-autoplay -mrb-god -mrb-scene-timeout 15 -mrb-skip off -mrb-score-hold 8 -mrb-shots 1` (docs/diag.md).
PC copy with the PS Vita's UI modes (`-mrb-script-pc-ui -mrb-ui-anim hidden,nest,overlay`): before, every shot of the 9 s score screen was black (brightest pixel 0); after, it matches the game's own (no PerfUi). Console .151, build `mrb-vita-20261127-1326-16fa04b3.vpk`: `_ScoreManager/Canvas (order 1000, 1 fitted)` converted at 110.07 s, and the score screen (FINAL SCORE, the player, the counts, PRESS START TO SKIP) in every shot from 110 to 126 s; the shots between the level's end at 100.4 s and 108 s are the game's own fade to black and the EndScore load.
The game's other camera-space canvases (cinematic dialogs, skip prompts) stay camera-space; whether any of them is meant to draw over a black Fade was not checked here.

## Thread profiler (`-mrb-threads <s>`, PerfThreads.cs + tools/native/clock/prof.c; 2026-11-26)

MRB_PHASES only sees the main thread, and vitacompanion's per-CPU load doesn't say which thread keeps a CPU busy.
`-mrb-threads 5` logs every 5 s:
- `MRB_THREADS t= scene= fps= window= cpuN busy=..% (game ..% sys ..% idle ..% n=..)`: each CPU's busy time from its idle clock (`sceKernelGetSystemInfo`), and the share of samples in which it ran this process, another process or nothing (`sceKernelGetThreadRunStatus`, one sample a frame from the main thread; the main thread's own CPU shows as "sampler").
- `MRB_THREADS_TOP <name>#<uid> (main|audio) <%> cpuN mask prio pre/s intr/s yield/s`, for each of the game's threads that ran 0.5% or more of a CPU: its exact run time over the window (`sceKernelGetThreadInfo` runClocks), its CPU and affinity, priority, preemptions by threads and interrupts, and how often it gave up the CPU itself (a thread that does real work in blocks yields once per block; a busy loop yields rarely).
Threads are found by the samples, so one that never runs when a frame starts goes unseen until it does.
`-mrb-threads-us <n>` samples from a thread of its own every n µs instead; creating that thread made the player's texture upload run out of heap at the menu in 2 of 3 runs, so it is off by default.
The player's threads (Level 0-1, 30 fps lock): `Unity_main_thread` on CPU 0, `UnityGfxDeviceWorker` on CPU 1, `FMOD mixer thread`, `FMOD NGS update/output thread`, `UnityPreload` and `SceFiosIO` on CPU 2, `AsyncReadManager` and two `Worker Thread`s float over 0-2; CPU 3 is the system's.

## Sound crackle: the FMOD mixer thread (2026-11-26)

The user heard heavy crackle in the Tutorial and Level 0-1.
The thread profiler showed `FMOD mixer thread` at 89-90% of CPU 2 in Level 0-1 with 4-9 sounds playing (73% in the menu's loading), yielding only 33 times a second: it mixes several 512-sample blocks per wake-up and barely keeps up, so any extra sound underruns the output.
Not the cause: the DSP buffer (`AudioSettings.Reset` with 1024 or 2048 returns True but the PS Vita player keeps 512 x 4), the clips (1-9 playing).
The game's AudioMixers hold software effects; the Master mixer, which never suspends (music and ambience go through it), has a Compressor, two ParamEQs, an SFX Reverb on SFX and, on the "Aux Crisis Player" group, another SFX Reverb, a Pitch Shifter (FFT 256), a Chorus and filters, which run whatever is sent to them.
Builds with effects bypassed in the mixer assets (`MRB_MIXER_BYPASS`, `tools/pipeline/project.py` mixer_overlay), Level 0-1, mixer thread % of a CPU:

| Bypassed | FMOD mixer thread | yields/s |
|---|--:|--:|
| none | 89-90% | 33 |
| every effect (Chorus, Compressor, Distortion, Echo, Flange, filters, ParamEQ, Pitch Shifter, SFX Reverb) | 41-44% | 176-185 |
| Pitch Shifter | 89-90% | 33 |
| SFX Reverb (6) | 69-70% | 94-99 |
| Chorus, Echo, Flange, Distortion (20) | 86% | 43 |
| ParamEQ, Compressor, filters (12) | 88-89% | 37 |
| SFX Reverb, Chorus, Echo, Flange, Distortion (26) | 48-51% | 156-166 |

At 89-90% the thread is saturated (it needs more than the CPU gives it), so a variant that removes only part of the cost still reads about 89% until the rest fits: the rows don't add up. Only the reverbs alone (69%) and the reverbs with the modulation effects (48-51%) bring it under.
The default from 2026-11-26 (`project.MIXER_BYPASS`): SFX Reverb, Chorus, Echo, Flange and Distortion bypassed in every mixer. The sound loses its reverb and the modulation colour (character and berserk snapshots), keeps its EQ, compressor, filters, pitch shifter and ducking. `MRB_MIXER_BYPASS=none` (or other names) at build time overrides it.
A crackle detector on the mixed output (OnAudioFilterRead on the AudioListener) crashed the player at the menu in 3 of 3 runs (the render thread's texture upload out of heap) and was removed.
The PS Vita's crash dialog ("C2-12828-1") doesn't take vitacompanion's confirm button; `vita.py do "quit all"` closes it.

## Unlocked sweep with the thread profiler (2026-11-26, console .151)

`-mrb-sweep 60 -mrb-sweep-list 1-1,3-2,4-3 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-threads 5 -mrb-fps-lock off`; `perf.py report` now prints a `threads` row per scene.

| Run | Level 1-1 fps (p10) | Level 3-2 fps (p10) | Level 4-3 fps (p10) | Rewired (InputManager_Base.Update) |
|---|--:|--:|--:|--:|
| `thr-sweep1` (mixer fix, Rewired direct off) | 59.2 (42.7) | 52.0 (43.5) | 59.5 (55.6) | 1.0 ms |
| `thr-sweep2` (Rewired direct on) | 59.5 (45.7) | 54.2 (45.5) | 59.4 (34.9) | 0.17 ms |

Threads in play: the main thread 73-80% of CPU 0 (CPU 0 busy 78-89%), `UnityGfxDeviceWorker` 19-33% of CPU 1, `FMOD mixer thread` 48-52% of CPU 2. The main thread is what limits the frame rate.
What's left on it (medians, ms): Level 3-2 render (camera submission) 6.8, update 4.0, late 2.75 (ParticleCheck.LateUpdate 1.05); 1-1 and 4-3 prerender 4.6-4.9, update 3.4-4.0, render 2.6.
Next: 3-2's 6.8 ms of submission (its lit sprites and spots: docs/lighting.md), ParticleCheck in 3-2, and the dips (p10 35-46).

## Starting a game from the menus (2026-11-27, console .151)

The user found starting a game awful: loads froze the screen, and a game started with two fighters on the one pad.
Runs `work/sp/flow*.log` (`work/sp/flow.sh`: title START, STORY, Tutorial, join, fighter, syringe, START, as a player does; `-mrb-heartbeat 1 -mrb-load-trace`, no screenshots, which cost 1-2 s each) and `work/sp/t0.log`, `t5.log` (`work/sp/title.sh`).

- **Two fighters on one pad.** Rewired numbers its players from 0 at runtime (`ids Player1=0 Player2=1 ... System=9999999`). The direct pad reads (`PerfInput`, on since 2026-11-26) answered ids 0 and 1, so Player2 read the pad too, and Cross on the player selection screen added it. They now answer the ids read from Player1 and System. The menus are one player too (docs/menus.md "Players": bots only in VERSUS).
- **9 s before the loading screen.** The fighter preload (`Characters.Preload`) was queued in GameLoader.Awake, while the Loading scene's own synchronous load was still running, and a synchronous load waits for every queued async one: `gap ms=8977 after=<GameLoader.Awake before=>GameLoader.Start`, the loading screen up 10.2 s after START. Queued right after the level's `LoadSceneAsync` (`PerfLoad.Track`) instead: up 1.2 s after START (`flow2`), and the fighter still ready at PRESS START (`loaded SergueiPrefab in 28 ms (preloaded)`).
- **8.5 s frozen title screen.** `-mrb-load-resident boot` started its six loads on the menu's second frame; something there loads synchronously and waited for PlayerUI (8.5-8.9 s of the 12 s). `-mrb-load-resident-delay 5` (now the default) starts them 5 s later: no menu frame over 100 ms while they load, START and STORY pressed meanwhile (`t5` against `t0`).
- **Menu to Tutorial** (`flow2`, before the delay default): request to awake 14.5 s (20.9 s in the first run, with the 9 s wait and screenshots). The loading screen still draws only a few frames: 0.9 s for the Single load, then frames of 6.8, 3.1, 1.3, 0.8 and 0.7 s while Unity integrates the level (no script in them), then 1.2 s after the awake. Those are the engine's; less to load (textures) is what shortens them.
- PlayerUI alone takes 8.5-8.9 s to load in the background: a lead for the HUD's textures.

## Sweep and ranking toward 60 fps (2026-11-27, console .151)

Measurement only, no code change.
Every run is uncapped (`-mrb-fps-lock off`: the save on .151 has the 30 FPS LOCK on), at the defaults as shipped, ARM 444 / GPU 222 / crossbar 166, with `-mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-threads 5` and no screenshots.
The build each run measured was read on the console at the start of the run's lock hold (`work/perf/sw-1127/which_build.py` compares the console's global-metadata.dat with each VPK's); no run straddles an install:
- `sw1127-a`: 20261127-0432-edc14e01;
- `sw1127-b`, `ab1127-32`, `ab1127-22`, `st1127-11-load`: 20261127-0514-f4b1c9b8 (installed by the flicker agent at 05:14);
- `ab1127-32b`, `ab1127-52`, `ab1127-22hz`, `st1127-sw2`, `ab1127-31`, `ab1127-85`, `ab1127-85g`: 20261127-0539-14ccd93c (installed between 06:32 and 06:33).

f4b1c9b8 and 14ccd93c only add flag-gated diagnostics to edc14e01 (DiagCorpses: `-mrb-corpse-trace`, `-mrb-burst`).
Level 3-2, measured on all three builds, agrees within 1 fps.
Scripts and logs are in `work/perf/sw-1127/`: `analyze.py` gives each scene's distribution and its slow beats, `segments.py` the medians of the live-switched windows. The runs are in `work/perf/runs/<name>`.

### Per level

`sw1127-a` (`-mrb-sweep 75`: Tutorial, 1-1, 2-1, 3-2, 4-3, 5-2) and `sw1127-b` (5-5, 6-1, 7-1, 8-1, 8-5, 2-2, 3-1), both with `-mrb-load-trace`.
The columns:
- fps: the median (p10) of the 2-s beats from 4 s after the start;
- missed vsyncs: 1 - frames / (60 x play time);
- p95: MRB_SWEEP's frame-time p95 (1 ms steps);
- main: Unity_main_thread's share of CPU 0 (MRB_THREADS, median of the 5-s windows);
- the phases: ms, medians of the beats.

| Scene | build 28 | 2026-11-26 | **now** fps (p10) | missed vsyncs | p95 ms | main % | fixed+physics | update | late | prerender | render | limited by |
|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|---|
| Tutorial | 59.4 | - | **59.9** (59.7) | 6% | 22 | 62 | 1.1 | 2.7 | 1.6 | 7.3 | 2.1 | - |
| Level 1-1 | 46.3 | 59.5 (45.7) | **59.0** (47.7) | 7% | 31 | 84 | 1.4 | 4.2 | 1.9 | 4.7 | 2.7 | CPU in fights |
| Level 2-1 | 40.4 | - | **59.8** (58.9) | 2% | 28 | 80 | 2.0 | 4.1 | 2.0 | 4.3 | 1.7 | - |
| Level 2-2 | 12.5 (long28, shots) | - | **22.2** (17.5) | 59% | 68 | 98 | 14.5 | 9.1 | 6.5 | 2.6 | 4.0 | CPU: crowd |
| Level 3-1 | 24.5 (long28, shots) | - | **40.1** (35.3) | 31% | 39 | 72 | 2.5 | 3.9 | 4.8 | 1.5 | 8.1 | snow |
| Level 3-2 | 42.8 | 54.2 (45.5) | **53.4** (52.2) | 12% | 29 | 72 | 1.6 | 4.1 | 2.7 | 1.2 | 6.9 | snow |
| Level 4-3 | 48.5 | 59.4 (34.9) | **59.5** (58.5) | 2% | 27 | 82 | 1.8 | 3.4 | 1.8 | 4.9 | 2.5 | - |
| Level 5-2 (list8) | 38.5 | - | **45.2** (42.6) | 24% | 36 | 82 | 1.7 | 4.5 | 4.6 | 4.1 | 4.4 | list8 lighting |
| Level 5-5 (30 Hz) | 18.0 | - | **27.6** (24.6) | 42% | 50 | 97 | 13.0 | 6.1 | 6.0 | 1.6 | 4.0 | CPU: 35 characters |
| Level 6-1 | 40.6 | - | **55.4** (51.9) | 9% | 33 | 77 | 1.7 | 3.4 | 2.4 | 4.8 | 3.4 | not split |
| Level 7-1 | 47.7 | - | **59.4** (57.0) | 3% | 26 | 78 | 1.8 | 2.8 | 2.1 | 5.2 | 2.6 | - |
| Level 8-1 (list8) | 40.6 | - | **45.4** (43.9) | 24% | 36 | 76 | 1.8 | 4.2 | 3.3 | 6.7 | 3.2 | list8 (waiting, not computing) |
| Level 8-5 | 33.8 | - | **37.9** (33.9) | 35% | 49 | 85 | 2.7 | 6.3 | 2.6 | 5.7 | 5.7 | GPU (pixels) |
| Menu | - | 54.4 | **54.5** | - | - | 52 | 0.5 | 1.2 | 0.0 | 12.4 | 0.9 | uGUI |

- **Better since build 28.** Every level gained 5-19 fps. 2-1, 4-3, 7-1, 1-1 and the Tutorial now hold 60 most of the time: 90% of 2-1's beats are at 58 fps or more, 92% of 4-3's, 77% of 7-1's and 62% of 1-1's.
- **Against the 2026-11-26 unlocked sweep** (same flags, 60 s scenes), 1-1, 3-2 and 4-3 are within 1 fps. Their p10 is higher now (4-3: 58.5 against 34.9), which comes from the bot's path more than from the build.
- **Worse: nothing in play.** One thing is new in the sweeps: after a load from the menu, each level's first frame takes 6.2-8.0 s (MRB_SWEEP `ms_max`; see Loads below). It falls in the scene's first beat, which the medians above skip.
- **"over_16.7" doesn't count missed frames.** The Tutorial, at a steady 60.0 fps, still counts 29 frames a beat over 17.7 ms. The wall-clock time between two Updates jitters around 16.7 ms while the display queue lets the main thread run ahead, and a short frame follows each long one. The honest figure is missed vsyncs (the frame count against 60 a second), and the table uses it.
- **Where the time goes in the 60-fps scenes.** The main thread uses 78-84% of CPU 0, 13-14 ms of the 16.7:
  - update 2.8-4.2 ms (Character.LateUpdate 0.6-0.8, AnimatedSprite.Update 0.1-0.4, Rewired 0.17);
  - late 1.6-2.1;
  - prerender 4.3-5.2 (uGUI, renderer and particle updates);
  - render 1.7-2.7;
  - fixed + physics 1.1-2.0.
- **The other threads.** `UnityGfxDeviceWorker` takes 14-21% of CPU 1. `FMOD mixer thread` takes 48-55% of CPU 2: the mixer fix holds in fights, and the mixer never limits the frame. `Worker Thread` takes 3-5%, 16-20% in the snow scenes.
- **GC.** One collection per level at its start (120-135 ms, behind the load), none in play (`gc=0` in every MRB_SWEEP).
- **The dips in fights are CPU.** 1-1's beats at 45-58 fps, against its 60-fps beats: Character.LateUpdate 1.07 against 0.66 ms, Character.FixedUpdate 0.53 against 0.33, Enemy.Update 0.28 against 0.17, frame 19.0 against 16.7. What grows is the cost per character; 2-2 and 5-5 are the same thing at 14 and 35 characters.

### A/B runs

**Snow (3-1, 3-2).** Switched live through lights.txt (`ab1127-32`, `ab1127-32b`, `ab1127-31`). fps is the median of the window; render and late in ms; gfx worker and worker are `UnityGfxDeviceWorker` and `Worker Thread`, in % of a CPU:

| Run | setting | fps | render | late | gfx worker | worker | ParticleCheck.LateUpdate |
|---|---|--:|--:|--:|--:|--:|--:|
| 3-2 | default (4 windows) | 53.2-53.8 | 6.9-7.2 | 2.6-2.7 | 33 | 16 | 1.09-1.11 |
| 3-2 | the 4 snow renderers hidden (`-mrb-gpu-hide Snow`) | **59.4** | 2.1 | 2.8 | 17 | 8 | 1.05 |
| 3-2 | snow emission 0 (`-mrb-gpu-particles 0 -mrb-gpu-particle-names Snow`) | **59.9** | 2.1 | 1.7 | 17 | 3 | gone |
| 3-2 | snow drawn with an unlit material (`-mrb-gpu-overdraw 0 -mrb-gpu-overdraw-only Snow`) | 56.7 | 5.8 | 3.0 | 34 | 16 | 1.08 |
| 3-2 | snow emission halved (`-mrb-gpu-particles 0.5`, Snow) | 55.7 | 5.9 | 2.8 | 32 | 15 | 1.00 |
| 3-2 | ARM 333 instead of 444 (perf.txt) | 44.2 | 7.3 | 3.8 | 36 | 16 | 1.61 |
| 3-1 | default (2 windows) | 43.4-45.7 | 8.1-8.2 | 4.3-4.5 | 35-36 | 0-19 | 2.37-2.50 |
| 3-1 | the 4 snow renderers hidden | **55.9** | 3.0 | 5.0 | 17 | 14 | 2.25 |

- Drawing the snow costs about 5 ms of `render` in both levels: 3-2 goes from 53 to 59 fps without it, 3-1 from 44 to 56. 3-2 has 2 x 1000 + 2 x 200 live flakes in Sprites/Diffuse, 3-1 2 x 2000 + 2 x 320.
- Those 5 ms don't scale with the CPU clock (7.2 ms at 444 MHz, 7.3 at 333, while the other phases grow). The main thread waits there for the render thread, which drops from 33% to 17% of CPU 1 without the snow. Of the 5 ms, the lit material is about 1.3 and half the flakes about 1.2.
- ParticleCheck.LateUpdate also runs on the snow systems: with snow emission 0 it drops out of 3-2's top methods and `late` falls by 1.0 ms. The snow emits all the time, so `-mrb-particle-check skip` never skips those systems, and each flake in its first second gets the game's two Linecasts every frame. That is about 200 new flakes a second in 3-2 and 880 in 3-1, where ParticleCheck takes 2.4 ms.

**List8 lighting against onepass in 5-2** (`ab1127-52`; `-mrb-scene-lit - -mrb-lit onepass` switched live, twice each way):

| Window | fps | frame | late | prerender | render | main % |
|---|--:|--:|--:|--:|--:|--:|
| list8 (the default for 5-2) | 44.4 / 34.7 | 22.5 / 28.9 | 4.7 / 7.4 | 4.5 / 5.2 | 4.4 / 4.5 | 82 / 89 |
| onepass | **55.5 / 55.1** | 18.0 / 18.2 | 2.3 / 2.6 | 2.0 / 2.1 | 4.3 / 3.8 | 93 / 94 |

- list8 costs 11-20 fps in 5-2; the second window is in a part of the level with more lights in range. Of that, 2.4-4.8 ms is `late` (its per-sprite light ranking) and 2.5-3 ms is `prerender` (the main thread waiting for the render thread or the GPU).
- 8-1 also runs list8: 45 fps, prerender 6.7 ms, and the main thread at 76%, so it is waiting, not computing.
- With onepass, 5-2 is bound by the main thread (93-94%), with RotatingSpot.Update at 0.9-1.1 ms.

**Fixed rate in 2-2** (`ab1127-22` switched live; `ab1127-22hz` with `-mrb-fixed-hz-scenes 5-5,2-2` from the start). The bot moves through the level, so only the first minute (the crowd at the start: 8-10 characters and 10-29 weapons) compares across launches:

| 2-2, first 56 s | fps | frame | fixed | physics | update | late | main % |
|---|--:|--:|--:|--:|--:|--:|--:|
| 50 Hz (default) | 28.8 | 34.6 | 7.0 | 2.7 | 7.1 | 5.5 | 95 |
| 30 Hz | 33.0 | 30.3 | 4.7 | 2.3 | 6.1 | 4.4 | 94 |

- 30 Hz is worth 4 fps there. 2-2 stays CPU-bound, with the main thread at 94-98% in every window. The costs:
  - Character.LateUpdate: 0.24 ms per character per frame (2.2 ms for 9);
  - Weapon.FixedUpdate: 0.08 ms per weapon per step (1.2-2.3 ms for the 15-29 weapons lying about);
  - Enemy.Update: 1.0-1.5 ms;
  - Character.FixedUpdate: 1.7-2.6 ms.
- The game's Weapon.FixedUpdate (work/decomp/acs/Weapon.cs) runs UpdateBoxes, CheckBottom and one or two Linecasts (each calling `LayerMask.NameToLayer`) every step, for every weapon on the ground, at rest or not.

**8-5 is GPU-bound** (`ab1127-85`, `ab1127-85g`, switched live):

| 8-5 window | fps | frame | prerender | render | main % |
|---|--:|--:|--:|--:|--:|
| default (5 windows) | 33.3-39.0 | 25.7-30.1 | 5.1-9.7 | 5.7-5.8 | 73-87 |
| ARM 333 | 32.7 | 30.6 | 6.1 | 6.8 | 86 |
| GPU 166 instead of 222 | **24.6** | 40.8 | 14.2 | 6.1 | 69 |
| rendering at 720x405 (`-mrb-gpu-res 0.75`) | **43.2** | 23.2 | 2.1 | 7.0 | 90 |
| the rain hidden (`-mrb-gpu-hide Rain`) | 33.2 | 30.2 | 9.5 | 5.5 | 75 |

- The frame follows the GPU clock and the pixel count, not the ARM clock. 8-5, an unzoomed scene (camera size 6.75), is limited by the GPU's per-pixel work, and the rain isn't it.
- On .151 the GPU clock does move (`MRB_CLOCK reset: 444/222/222/166 -> 444/166/222/166`), unlike `-mrb-gpu-mhz 111` on .139.

### Loads (`-mrb-load-trace`, harness launches)

| Load | request to play (MRB_START s=) | async (frames of 0.75 s at most) | activation | after the awake |
|---|--:|--:|--:|--:|
| first load after boot (Tutorial, 5-5, `-mrb-level` 1-1 and 2-1) | 29.4-32.5 s | 17-20 s, with frames of 6.5-11.2 s | 6.7-9.9 s | 1.3-1.5 s |
| menu to a level, later loads (11 levels) | 16.0-19.7 s | 6.0-10.3 s | 0.7-2.6 s | 5.0-6.3 s: one frame of 4.2-5.6 s, then 1.6-2.2 s waiting for the fighter |
| level to level in story (Tutorial -> 0-1) | 7.6 s | 4.4 s | 1.6 s | 0.6 s |
| a level back to the menu | 5.2-5.5 s | 3.6-4.1 s | 0.1 s | 0.1 s |

**The 4.2-5.6 s frame after each later load** shows in all 11 later loads as `gap ms=5200 after=late before=canvases`.
- It is the main thread blocked on Unity's PersistentManager lock. Stall sample `st1127-sw2` (dump `work/vita/dumps/psp2core-1795752446-0x000f173e53-eboot.bin.psp2dmp`, read with `perf_stack.py --build work/perf/sw-1127/build-14ccd93c`): `PlayerLoop` -> `UI::Canvas::UpdateCanvasRectTransform` -> `PPtr<Camera>::operator Camera*` -> `ReadObjectFromPersistentManager` -> `PersistentManager::ReadObject` -> `Mutex::Lock`. The render thread is idle (`GfxDeviceWorker::RunCommand`, waiting for commands).
- The lock is held by the background load still running at that point: the fighter's preload (`Characters.Preload`), queued behind the level's LoadSceneAsync. Right after the frame, the log shows `loaded SergueiPrefab in 2089 ms (preload still running: waited)`.
- Going back to the menu drops the fighter (`MRB_CHARACTERS released 1 prefabs`), so every menu-to-level load reads it again. A level-to-level load keeps it and takes 7.6 s in all.
- The harness skips PRESS START, so it pays this after the awake. A player who presses START quickly pays it with a frozen screen.

**The first load after boot** overlaps `-mrb-load-resident boot`'s background loads in these runs, because the harness launches the level 1.5 s after the menu appears.
- The resident loads log `PlayerUI 18283-19874 ms`, against 8.5-8.9 s with nothing else loading (the 2026-11-27 title runs).
- The level's own load shows frames of 6.5-8.6 s (`after=camera before=frame_end`, `after=late before=canvases`), 2.9 s from `GameManager.Awake` to `PlayerGUI.Awake`, and 2.0-2.5 s from `PlayerInput.Awake` to `ParticleCheck.Awake`.
- A player who stays at the title for more than about 15 s (the 5 s delay plus PlayerUI's 9 s) doesn't hit the overlap. The menu-to-Tutorial flow (`work/sp/flow.sh`) wasn't re-run.

### Ranked targets

Ranked by the expected fps gain where the frame is short of 60, against effort and risk.

**1. Snow in 3-1 and 3-2.**
- Gain: +6 fps in 3-2 (to 59), +12 or more in 3-1. Effort low, risk low.
- Evidence: the snow A/B above. Render goes from 7.2 to 2.1 ms without the snow; ParticleCheck spends 1.1 ms (3-2) and 2.4 ms (3-1) on the snow systems.
- Cause: four always-emitting lit particle systems of 1000-2000 flakes each. They cost about 5 ms of render-thread work that the main thread waits for, plus the game's ParticleCheck Linecasts on every new flake.
- Plan:
  - In `PerfParticles` (rewriter HookParticleCheck), run ParticleCheck on looping systems that never stop emitting one frame in 4. A new flake is then checked about 15 times in its first second instead of 60, and one behind a wall shows for at most 3 more frames.
  - In `PerfGpu`, add a scene-scoped snow setting that cuts the flake count; `-mrb-gpu-particles 0.5 -mrb-gpu-particle-names Snow` is already the A/B.
  - Separately, a visual call for the lighting agent: the snow on an unlit material (+3.5 fps on its own).
  - Then find out why 1000 small flakes cost the render thread about 1.2 ms a system, with a stall sample in 3-2 (`-mrb-stall-from render`), which this session didn't take.
- A/B: `-mrb-particle-check skip|game` plus the new mode; the flake count live through lights.txt.

**2. list8 lighting in 5-2 and 8-1.** (Worked on 2026-11-27/28: see "Cheaper list8 lighting" below. 8-1 reaches 57 fps with the same look. 5-2 now runs the 4 strongest lights (`list`, the owner's choice), at 50-53 fps.)
- Gain: +11-20 fps in 5-2, probably similar in 8-1. Effort low as a setting change (a visual trade), medium to make list8 itself cheaper.
- Evidence: `ab1127-52`.
- Cause: list8's per-sprite light ranking in LateUpdate (2.4-4.8 ms), and the GPU or render-thread cost of up to 8 lights per sprite (prerender +2.5-3 ms; 8-1's main thread at 76%).
- Plan, for the lighting agent: rank lights every few frames, or only for sprites whose light set can change (most decor is static), and cap the lights per sprite at 4 where 8 isn't visibly different. Or use onepass in 8-1 if its look holds.
- A/B: lights.txt `-mrb-scene-lit -` live against the default, per scene, in 5-2 and 8-1.

**3. Crowds: script cost per character and per weapon.** (Worked on 2026-11-28: see "Crowds: the cost per character and per weapon" below. 2-2's opening crowd +5.5 fps, 5-5 +4.3 against the game's code.)
- Gain: 2-2 runs at 22 fps, 5-5 at 28, and these costs cause 1-1's dips. Effort medium, risk medium.
- Evidence: in 2-2 the main thread is at 94-98%. Character.LateUpdate costs 0.24 ms per character per frame, and Weapon.FixedUpdate 0.08 ms per weapon per step with 15-29 weapons on the ground. In 5-5, fixed + physics take 13 ms with 35 characters.
- Plan:
  - (a) Add 2-2 to `-mrb-fixed-hz-scenes`: +4 fps measured, and 2-2 runs under 30 fps, which is the physics agent's condition for 30 Hz.
  - (b) A rest gate for Weapon.FixedUpdate in the rewriter, like the physics agent's idle gate for characters. A weapon with no owner that is grounded, not bouncing and hasn't moved since its last full step runs its checks only every 4th step; the layer masks are cached.
  - (c) A stall sample in Character.LateUpdate, to see where its 0.24 ms per character go. `-mrb-stall-from update` stops before LateUpdate, so this needs a `late` mode in PerfStall.
- A/B: perf.txt `-mrb-fixed-hz-scenes`, and the new gate's flag live.

**4. 8-5 is GPU-bound.**
- Gain: +4-8 fps by rendering fewer pixels. Effort low, visual risk.
- Evidence: `ab1127-85g`. GPU 166 gives 24.6 fps and 720x405 gives 43.2; ARM 333 changes nothing.
- Plan, for the GPU agent:
  - Try `-mrb-gpu-res pixel` (0.625, point-sampled: one texel per art pixel in the unzoomed scenes) for 8-5, and check the other unzoomed scenes (2-3, 6-3, 7-3, 8-3, Survival 6-8) the same way.
  - Then bisect what fills 8-5 (`-mrb-gpu-overdraw 5`, `-mrb-gpu-hide Background`/`Parallax`, the lights), for a fix that keeps the full resolution.
- A/B: lights.txt `-mrb-gpu-res pixel` live.

**5. The fighter reload on every menu-to-level load.**
- Gain: 4-7 s off each later load; no fps change. Effort low, risk low.
- Evidence: the stall sample above, and the `after` frames of the 11 loads.
- Plan: in `Characters`, keep the last chosen fighter's prefab (and spawn prefab) when going back to the menu, and release it only when another fighter is chosen or memory runs short. Start `Preload` at the character selection instead of after LoadSceneAsync.
- A/B: a flag `-mrb-chars-keep on|off`, over a two-scene sweep (`-mrb-sweep 15 -mrb-sweep-list 2-1,1-1 -mrb-load-trace`), comparing the second load's `after_ms`.
- Done 2026-11-28: see "Starting a level from the menu without the frozen frame" below.

Not ranked higher:
- the Menu's 12.4 ms of prerender (54.5 fps, but only in the menus);
- Rewired (0.17 ms);
- the audio thread, which never limits the frame;
- 6-1 (55 fps; not split in this session).

At the end of the session the console was left with the game closed, args.txt empty, lights.txt and perf.txt removed (perf.py does this) and the device lock released.

## Cheaper list8 lighting (2026-11-27/28, console .151)

Target 2 above. Details, flags and the shader costs: docs/lighting.md, "Cheaper lists".
- **Method.** Every A/B ran with `-mrb-light-alt 6`, which switches the setting every 6 s over the whole level, so both settings see the same stretches. `tools/perf_alt.py` groups the beats and gives the median difference over neighbouring windows.
- **Builds and flags.** Build 0a4f8dc (`mrb-vita-20261127-1427-c35c33ac.vpk`), uncapped, ARM 444 / GPU 222, `-mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-threads 5`.

| Level | Setting | fps median (p10) | missed vsyncs | late ms | prerender ms |
|---|---|--:|--:|--:|--:|
| 8-1 | list8, new (default) | **57.0** (46.5) | 11% | 2.94 | 4.23 |
| 8-1 | list8, first version | 46.0 (36.5) | 26% | 3.48 | 6.80 |
| 8-1 | onepass (same picture there) | 51.8 (40.1), against 52.6 for list8 in that run | 13% | 2.19 | 5.76 |
| 5-2 | list8, new (default) | 33.5 (29.7) | 37% | 6.08 | 6.52 |
| 5-2 | list8, first version | 33.4 (30.0) | 40% | 6.38 | 8.05 |
| 5-2 | `list` (4 lights; floor pools lost) | 47.2 (39.4), against 32.5 | 19% | 5.62 | 2.33 |
| 5-2 | onepass (much darker) | 57.4 (49.1), against 33.7 | 7% | 2.15 | 2.95 |
| 7-3 | list8 | 29.4 (15.6) | 54% | 6.76 | 4.80 |
| 7-3 | onepass (light falls differently) | 29.2 (19.0) | 45% | 4.21 | 4.79 |

- **The sweep's 45 fps for 5-2** measured only its first 75 s. Past the light opening, the room with its 24 moving spots runs ~30 ms frames with list8, old or new.
- **The exact changes don't move 5-2's frame rate.** They save 1.5 ms of GPU wait and 0.3 ms of `late` there, but don't get its ~23 ms of work under one vsync.
- **7-3 isn't held back by its lighting.** Render takes 7 ms and update 6.8 ms there.
- **The sprite scan** (`FindObjectsOfType<SpriteRenderer>`, once a second) takes 7.5-8.5 ms in every list level: one long frame a second. (Replaced 2026-11-28 by a registry: "Searches of the scene" below.)
- **Same-picture checks.**
  - `-mrb-list-verify` found 0 differing lists in 111 657 checks.
  - `-mrb-light-ab` frozen-moment pairs, new against old, differ by at most 1/255 (`docs/img/list8/`).
- **Cheaper options with a different look** (build 05af2ed; docs/lighting.md has the table).
  - In 5-2, `list` (the strongest 4) gives +10.8 fps (51-53 fps) but loses the floor pools.
  - onepass gives +19 fps but is much darker.
  - Neither is a default. `-mrb-list-slice 3` saves 1 ms of CPU but no fps, since 5-2 is limited by the pixels.
  - In 8-1 every option is within noise of list8.
- **The owner chose `list` for 5-2** (2026-11-28). The default is now `-mrb-scene-lit 5-2=list,7-3=list8,8-1=list8`; before and after at the same moment: `docs/img/list8/52-list8-vs-list.jpg`.
- **The final defaults on the console** (build 46500a0, `mrb-vita-20261128-0249-492f7b95.vpk`, `l8fin-sweep`: `-mrb-sweep 170 -mrb-sweep-list 5-2,8-1`, uncapped; the whole levels, not only their openings):

  | Level | Mode | fps median (p10) | missed vsyncs | late ms | prerender ms |
  |---|---|--:|--:|--:|--:|
  | 5-2 | `list` | 49.8 (37.4) | 16% | 4.70 | 2.48 |
  | 8-1 | `list8` | 52.1 (45.8) | 12% | 3.18 | 4.66 |

  - This run follows another path of the bot than the A/B runs above. In those, `list` gave 51.2-52.7 fps in 5-2 and the new `list8` 54.8-57.0 in 8-1.
  - 8-1's missed vsyncs include a 6.9 s frame at its load.
- **Review fixes in that build.**
  - A change of `-mrb-list-min`, `-mrb-list-rel` or the lights per sprite ranks every sprite again. Verified in Vita3K across those switches: 251 954 checks, 0 differences.
  - A property block cleared from outside is written whole.
  - Unlit sprites are rechecked every second again, since the game swaps materials.
- **Weak lights, again.** With the re-rank fix, dropping weak lights 5-8 (`-mrb-list-rel 0.25/0.5`, `-mrb-list-min 0.05/0.2`) still changed at most 0.1% of the pixels in 12 same-moment pairs (Vita3K). So it is no middle option between `list8` and `list`.
- **Runs.** `l8fin-sweep`, `l8v-52var`, `l8v-81var`, and `work/perf/runs/l8e-52alt`, `l8f-52one`, `l8g-81alt`, `l8h-81one`, `l8i-52list`, `l8j-73one`, and the shot runs `l8s1`-`l8s5`.

## Starting a level from the menu without the frozen frame (2026-11-28, console .151)

Ranked target 5. Every START from the menu froze the screen for 7-10 s, and a return to the menu read the fighter again from the memory card.
Four PS Vita defaults, each with `game` for the original behavior (PerfLoad.cs, Characters.cs):
- `-mrb-chars-keep on`: the chosen fighters' prefabs stay over the menu. A level started from the menu drops only the ones no player chose (`Characters.Trim`), before its Single load unloads them. Before, `Release` dropped them at the menu's awake, but the assets stayed in memory until START's Single load anyway, so the menu holds no more than before for the same fighter.
- `-mrb-chars-early on`: the preload starts when a fighter is confirmed (`Menu.ValidatePlayer`, bots too), so it reads while the player picks a syringe.
  Budget: what a request reads stays in memory until the next Single load, so confirming and cancelling fighters adds them up. At most 3 fighters may be in memory on the menu, counting the new one (`-mrb-chars-early-max`), and an early preload needs 120 MB of free main memory (`-mrb-chars-early-free`). Over either limit the fighter loads behind the level, as with `game` (`MRB_CHARACTERS early preload of ... skipped: ...`). Each preload line logs the free main memory and CDRAM.
  A finished `ResourceRequest` doesn't keep its asset through `UnloadUnusedAssets`. The first build without the fix unloaded the preloaded fighter at START and read it again synchronously at PRESS START (`loaded SergueiPrefab in 8743 ms`). `Characters.Settle` now moves finished preloads to the loaded prefabs before `LoadLevel`'s Single load.
- `-mrb-load-hold on`: `GameManager.LoadLevel` waits, with frames running, while the port's own background loads still read (the fighters' preloads, boot's resident loads), then makes the game's call again (`PerfLoad.Hold`, at most 30 s). START's synchronous load of the Loading scene would otherwise wait for them with the menu frozen. The load's times count from the game's first call, the harness's MRB_LOAD and MRB_START too. While held, `Menu.Update` returns at once (`PerfLoad.MenuHeld`): the menu reads the pad itself, and Circle (unselect: PlayerPrefs `Player<n>` = -1), BACK or Triangle (add a bot) would otherwise change the choice under the load. The held call drops the unchosen fighters again. `-mrb-load-hold-min <s>` is a test that holds every LoadLevel from the menu at least s seconds.
- `-mrb-load-cams on`: a camera-space canvas whose camera was destroyed makes Unity look the camera up in the PersistentManager every frame. That lookup waits for the loading lock (the 2026-11-27 stall sample: `UI::Canvas::UpdateCanvasRectTransform -> PPtr<Camera> -> PersistentManager::ReadObject -> Mutex::Lock`). Such references become null on the Loading scene's Awake and when GameLoader destroys `LoadingCamera` (`SkipPanel` and `LoadingPanel` let go of it). A canvas with a null or a destroyed camera draws as an overlay either way, so nothing on screen changes.
- Measurement aid `-mrb-load-press`: the loading screen's PRESS START goes by as soon as it shows, so START-to-control leaves out the tester's reaction. `-mrb-stall-from loading` samples a long loading-screen frame.

Measured on build 574822f (`mrb-vita-20261127-1057-ee9934c2.vpk`, from before master's 2026-11-27 afternoon merges), ARM 444, no screenshots.
Each run uses the real menu flow by presses (`work/sp/keep/flowS.sh`): boot, title START, STORY, Tutorial, join, fighter, syringe, START. Then about 35 s of play, pause, RETURN TO MENU, YES, and the level select again; four starts per run. Start 1 is the first after boot, start 2 has the same fighter, start 3 switches to Boris, and start 4 goes back to Serguei.
"Control" is the level's `MRB_START` (InitStart), timed from the game's `LoadLevel` call (the menu's START is 0.5 s earlier: `Menu.LaunchGame` waits that long). "Frozen" is the longest frame (MRB_HITCH) from the call to 2 s after control.
`work/sp/keep/analyze.py` reads the logs.

| Run | flags | start 1 control / frozen | start 2 (same fighter) | start 3 (other fighter) | start 4 (back) |
|---|---|--:|--:|--:|--:|
| sg1 | all four `game` | 17.3 / 9.8 | 15.9 / 7.1 | 16.4 / 7.8 | 15.9 / 7.1 |
| sg2 | all four `game` | 17.3 / 9.9 | 15.9 / 7.2 | 16.4 / 7.5 | 15.9 / 7.2 |
| sd1 | defaults | 9.4 / 2.2 | 8.5 / 2.3 | 8.8 / 2.1 | 8.5 / 2.2 |
| sd2 | defaults | 9.4 / 2.2 | 8.4 / 2.3 | 8.9 / 2.3 | 8.4 / 2.1 |

- START to control: 15.9-17.3 s before, 8.4-9.4 s after. The longest frozen frame: 7.1-9.9 s before, 2.1-2.3 s after.
- Before, every later start loaded the fighter behind the level and froze 7-8 s at control (`loaded SergueiPrefab in 1805 ms (preload still running: waited)` after the lock wait). After, the fighter was preloaded at selection and finished before START, so `LoadLevel` never had to hold. The fighter not chosen was dropped before the load (`dropped SergueiPrefab, SergeiSpawnPrefab (not chosen)`).
- Memory: the lowest free memory on the menu was 175-185 MB main / 41-44 MB CDRAM before. After, it was 169-181 MB main / 10-30 MB CDRAM; the lowest figure is when the old and the new fighter are both loaded on the menu, until START. In the level's first 20 s it was 177-188 MB main after, against 177-186 MB before.
- What is left: two frames of about 2.2 s per load on the loading screen, both between one frame's end and the next Update, so no script runs in them. In the first, progress jumps from about 0.45 to 0.9 as Unity integrates the scene's objects. In the second, free CDRAM drops from about 24 to 5 MB: the level's textures are created on the main thread. The load's scripts take 0.6 s in all (`GameManager.Awake` 592 ms). Only less to load (textures) shortens those frames.
- With a bot (`work/sp/keep/flowB.sh`, `-mrb-players coop`: Sergei and an Ivan bot added with Triangle, started twice): before (`bg1`), 25.5 s and 21.8 s to control with frozen frames of 15.4 s and 13.0 s. After (`bd1`), 9.5 s and 8.5 s with 2.3 s and 2.2 s, and the census showed `players=SERGEI,IVAN(bot)` with only those two fighters' textures. The level's lowest free main memory with the two fighters was 161-172 MB before and 164-165 MB after; the menu's CDRAM went down to 9.7 MB with both preloaded.
- Vita3K (instance 35, the build retitled MRBK00001), driven by presses:
  - Sergei with an Ivan bot (`-mrb-players coop`): `players=SERGEI,IVAN(bot)`, both HUDs, only the two fighters' textures loaded.
  - After a return, Natasha with a Sergei bot: Ivan dropped (`IVAN=0/0.0MB` in the census), Sergei kept, Natasha preloaded at selection.
  - The hold, with START timed into the resident loads (`-mrb-load-resident-delay 90`): `hold Menu -> Tutorial: waiting for the resident loads`, `hold done after 1761 ms`. The menu ran at about 30 fps meanwhile (frames of 73 ms at most), then the level loaded and started.
  - No exception, no second player, no missing asset in any run.
- VERSUS can't be reached on the mode carousel by presses: the shipped `Menu.SwitchGameMode` moves two places per press (a loop of 2 in its IL), and `game_modes` has 4 entries. So right and left from STORY both give SURVIVAL, and VERSUS (index 1) is never selected. That is the game's code, not changed here. The bot runs use `-mrb-players coop` in STORY.

Review fixes (build d694d29, Vita3K instance 35, title MRBK00001):
- Input while held: with `-mrb-load-hold-min 8`, Circle, Triangle, Circle, Circle pressed during the hold changed nothing. The ready screen stayed (Sergei, READY, no bot), the menu ran at 60 fps throughout (frames of 26 ms at most), and the level started with `players=SERGEI`. `MRB_START s=10.9` includes the 8 s hold.
- The budget, worst case: Sergei, Natasha and Boris confirmed and cancelled one after another, then Ivan. Free memory on the menu (Vita3K): none 233.9 MB main / 27.6 MB CDRAM; Sergei 232.9 / 11.9; Natasha 224.7 / 0.2; Boris 208.7 / 0.0. A fighter is 16-20 MB, and CDRAM is full after two; the rest spills to main memory. Ivan, the fourth, was skipped (`4 fighters would be in memory on the menu (at most 3)`), and at START the three unchosen ones were dropped and Ivan loaded behind the level (`players=IVAN`). On the console the menu starts at about 185 MB main / 44 MB CDRAM, so three fighters leave about 150-160 MB main: the count binds before the 120 MB floor does.
- `Characters.TestBot` (`-mrb-chars-bot`, `-mrb-chars-cycle`) now runs from `PerfLoad.Hold`, before Trim reads the PlayerPrefs; the list of preloads still reading is pruned at each preload, so it doesn't grow on the PC or with `-mrb-load-hold game`.
- Console .151, build d694d29 (`mrb-vita-20261128-0502-43fefd10.vpk`, after master's merges), one `flowS` run with the defaults (`sd4`): control 9.6 / 8.6 / 9.0 / 8.7 s, longest frozen frame 2.3 / 2.2 / 2.2 / 2.2 s, as `sd1` and `sd2`. Free memory on the menu: 185.0 MB main / 38.0 MB CDRAM before the first preload, 177.0 / 18.0 with Serguei, 171-172 MB / 1.7 MB lowest with Serguei and Boris both loaded; in the level's first 20 s 170-180 MB main.

Console installs and syncs for these runs (every run syncs the build first from a copy of `builds/mrb-vita`, since other agents install between runs):
- 2026-11-27 09:27-09:29 sync, then 09:43-09:56 install of 3af4456 (`mrb-vita-20261127-0909-62f7d3d3.vpk`): the exploration runs, which found the Settle bug.
- Syncs of 574822f (`mrb-vita-20261127-1057-ee9934c2.vpk`): 11:03-11:05, 11:42, 13:39-13:41, 17:11-17:16 (sg1), 21:11-21:18 (sd1), 23:09-23:15 (sd2), 2026-11-28 00:30-00:37 (sg2), 02:21-02:28 (bd1), 03:38-03:44 (bg1).
- 2026-11-28 05:08-05:10 sync of d694d29 (`mrb-vita-20261128-0502-43fefd10.vpk`): sd4.
At the end the console was left with the game closed, args.txt empty and the device lock released.

## Snow in Levels 3-1 and 3-2 (2026-11-28, console .151)

Target 1 of the ranking above. PerfSnow.cs; flags `-mrb-snow tiles<w>|game`, `-mrb-snow-amount <f>`, `-mrb-snow-unlit on|off`, all switchable live through lights.txt.

**Why the snow cost 5 ms.** The snow is the four GameObjects with the game's ParticleSnow script ("Snow": 0.1-unit flakes, "Snow Foreground": 0.4-unit flakes): static Box emitters 50-52 units wide, simulated in world space, lit by Sprites/Diffuse, 1000-2000 flakes each and always at their particle cap. The camera sees 19.2 units (orthographic size 5.4). Unity culls a particle system only as a whole, by the bounds of all its flakes, so every frame built and drew every flake of each system the view touched: 2400 of 2400 in 3-2 and 2320 of 4640 in 3-1, 60-80% of them off screen. The cost doesn't follow the CPU clock (docs above), which fits writing the flakes' vertices, not computing them.

**ParticleCheck isn't on the snow.** The snow GameObjects carry only ParticleSnow (which sets the sorting layer). ParticleCheck is on BloodEmitter's stain sub-systems and BloodGround. What it costs in 3-2 (1.0-1.4 ms with every checked system empty, `-mrb-particle-log 10`: 0 passes run) is its `particleCount` read waiting for the frame's particle jobs, which Unity starts just before LateUpdate: every system's, the snow's included. That is why it shrank with the snow's emission at 0 in the sweep, not because it checks the flakes. Reading the counts in Update instead (tried, runs `pc-32`, `pc-31`) moved the wait into prerender: 16.96-16.98 ms a frame either way. That change was dropped; `-mrb-particle-log <s>` (MRB_PARTICLES) stays as a probe.

**The change.**
- `tiles<w>` splits each snow system, at the scene's start, into boxes at most w units wide side by side, each with its share of the box, the emission rate and the particle cap, so the snow falls with the same density. Unity then culls the tiles off screen. The systems restart prewarmed, as the game starts them, in the level's first frames (behind the load).
- `-mrb-snow-amount f` scales the emission rate and the cap: fewer flakes.
- `-mrb-snow-unlit on` draws the snow with Sprites/Default instead of Sprites/Diffuse.
- PS Vita default: `tiles8` with amount 0.5. `-mrb-snow game` restores the game's systems (amount 1).
- Each tile gets a random seed of its own: Instantiate copies the seed the source drew on awake, so without one every tile would fall in step with the source, the same layout every tile width. In Vita3K (instance 36) the source and the copies all read `randomSeed` 0, and the screenshots of the build before the fix show no repeat at the tile width (two shots 3 s apart, their changed pixels compared with themselves shifted 340-390 px: correlation 0.001-0.009 in 3-1, as with the game's snow), so the tiles most likely weren't in step; the seeds now make sure.
- A split source is never split again (the scans skip every system already looked at, and a scene change drops only the groups whose source is gone), and PerfGpu's `-mrb-gpu-particles` leaves PerfSnow's systems alone (`-mrb-snow game` first, to scale the game's snow).
- The lighting changes slightly: under onepass Unity gives each renderer up to 8 lights chosen by its bounds, so a tile 7.4 units wide can get a nearby light that the 52-unit system had dropped, and lose one far away. Kept: on the console's screenshots the snow looks the same.

**Tile width** (3-2 `snow-32-w`, 3-1 `snow-31-w`, live windows, fps median, missed vsyncs, render ms):

| | game | tiles2 | tiles4 | tiles6 | tiles8 | tiles12 |
|---|--:|--:|--:|--:|--:|--:|
| 3-2 | 53.2-53.8, 10-11%, 7.5 | 55.2-55.9, 7-8%, 4.6 | 58.8-59.3, 2.4%, 4.4 | - | 58.9-59.5, 1-2%, 4.3 | - |
| 3-1 (calm) | 53.5, 11%, 7.6 | - | - | 59.1, 1.9%, 4.2 | 59.4, 1.2%, 4.3 | 59.4, 1.1%, 4.2 |

tiles2 is too many draws (the main thread at 91%). From 4 to 12 units the frame is the same; 8 has the fewest draws for the same gain.

**Downgrades on top of tiles8.** 3-2 from `snow-var` (two calm cycles of 30-s windows; pooled), 3-1 from `snow-31x` (Level 3-1 played three times with the bot fighting throughout, the modes cycled every 15 s, so each saw the same mix of fights; pooled, beats under 20 fps dropped):

| Variant | 3-2 fps median (p10) | 3-2 missed | 3-2 render ms | 3-1 fps median (p10) | 3-1 missed | 3-1 render ms | 3-1 frame ms |
|---|--:|--:|--:|--:|--:|--:|--:|
| game | 54.8 (53.7) | 10.2% | 7.3 | 43.8 (38.5) | 28.3% | 8.3 | 23.0 |
| tiles8 | 59.4 (54.8) | 3.6% | 4.2 | 51.0 (43.7) | 17.5% | 5.0 | 19.6 |
| tiles8, amount 0.75 | 58.9 | - | 4.0 | 53.8 (42.6) | 14.8% | 4.7 | 18.7 |
| **tiles8, amount 0.5** | 59.4 | - | 3.7 | **56.4 (49.4)** | **8.3%** | 4.3 | 17.7 |
| tiles8, unlit | 59.7 (58.8) | 0.9% | 4.3 | - | - | - | - |
| tiles8, amount 0.5, unlit | 59.9 (59.5) | 0.7% | 3.6 | - | - | - | - |

- Halving the flakes gains 5 fps in 3-1's fights over tiles8 alone (17.7 against 19.6 ms a frame: the particle jobs shrink too, not only the drawing). In 3-2, which tiles8 already holds at 59-60, it changes little.
- Unlit gains nothing measurable on top of the tiles (render 4.3 against 4.2 ms); it stays an option, off.
- Look (console screenshots of the same standing scene, `snow-var-shots`; Vita3K shots on instance 36 the same): the flakes are a few pixels each, and at the screen's size the variants can't be told apart; at 2x, half the flakes is a little sparser. Pictures: `docs/img/snow/`.

**On the defaults** (`snow-final`: the PR's build, 20261128-0354-d5e006d4; Level 3-2, then 3-1 twice, the bot playing, `-mrb-snow game` and the defaults switched live every 20 s; pooled):

| Scene, setting | fps median (p10) | missed vsyncs | render ms | frame ms |
|---|--:|--:|--:|--:|
| 3-2, game | 52.8 (51.8) | 12.9% | 7.07 | 18.96 |
| **3-2, default** | **59.5 (53.8)** | **3.2%** | 3.67 | 16.81 |
| 3-1, game | 41.5 (36.4) | 30.9% | 8.22 | 24.13 |
| **3-1, default** | **56.6 (49.9)** | **7.8%** | 4.17 | 17.67 |

No exception and no crash dump in any run. In Vita3K (build 20261128-0539-ab991c96, the review fixes), three death restarts of 3-1 (`-mrb-load-reload 25`), a live switch to `game` and back, and the bot's continue into 3-2 each split the snow once (one `MRB_SNOW ... as 28 systems` line per load), with no exception. What's left in 3-1 is its fights: the frame is 17.7 ms there with the main thread at 85-88%, the same per-character cost as target 3 above.
The work used Vita3K instance 36 (title MRBW00001, a retitled copy) to check each variant for errors and to compare looks before the console runs.

## Searches of the scene, Level 7-3 and Level 8-5 (2026-11-28, console .151)

Three targets from the cheaper-list8 work: the list8 sprite scan, Level 7-3 (about 29 fps) and Level 8-5 (about 38 fps, GPU-bound).
Every console number here is from the bot (`-mrb-autoplay -mrb-god`), uncapped (`-mrb-fps-lock off`), ARM 444 / GPU 222. Unless a run says otherwise, the A/Bs switch with `-mrb-light-alt` over the same stretch of a level (`tools/perf_alt.py`, median over neighbouring windows), and PerfGpu now follows those switches too (`-mrb-gpu-*` flags in `-mrb-light-alt-b`).

### What MrbCompat's own searches cost (`-mrb-cost <s>`, PerfCost.cs)

MRB_PHASES times only the game's assemblies, so MrbCompat's Updates and its searches of the scene were invisible.
`-mrb-cost 10` logs, every 10 s, each MrbCompat frame method and each search as ms per frame / worst single call / calls per second (`MRB_COST`).
Each `FindObjectsOfType` or `Resources.FindObjectsOfTypeAll` costs about the same whatever the type asked for, 5-13 ms a call on the console in a level (0.9 ms in the menu): it walks every object Unity has loaded, assets included.
Before this change, in every level (console, `s1-*` and `s2-*` runs, the old searches' windows):

| Search | Who | How often | ms a call (console) |
|---|---|---|--:|
| `FindObjectsOfType<SpriteRenderer>` | PerfLightList (list levels: 5-2, 7-3, 8-1) | 1/s | 7.5-8.9 |
| `FindObjectsOfType<Light>` | PerfLights, every level | 1/s | 6.6-8.6 |
| `Resources.FindObjectsOfTypeAll<Shader>` | PerfLights, every level | 1/s | 6.7-8.2 |
| `Resources.FindObjectsOfTypeAll(BrightnessContrastGamma)` | PerfGpu (`-mrb-gpu-bcg auto`), every level | 4/s | 11-13 |
| `FindObjectsOfType<Canvas>`, `<Animator>` | PerfUi (overlay HUD, UI Animators), every level | 4/s each | 6.7-8.4, 4.7-5.9 |
| PerfUi's overlay pass itself (each camera-space root canvas's name against the overlay names, culture-aware `StartsWith`/`EndsWith`) | PerfUi, every level | 4/s | 6-9 in 7-3 (13-20 such canvases), 0.5-2 in 8-1 |
| `FindObjectsOfType<CanvasGroup>` | PerfScriptUi | 0.5/s | 7.9-8.3 |

So PerfLights.Update alone made a 16-20 ms frame once a second in every level, and PerfGpu, PerfUi and PerfScriptUi added 6-13 ms frames several times a second.

### The change: registries instead of searches (`-mrb-list-find`, `-mrb-scans`; PerfSpawn.cs)

- **Hooks.** The rewriter (`HookSpawns`, PerfPasses.cs) follows each of the game's 105 `Object.Instantiate` calls with `PerfSpawn.Instantiated(result)` and its 3 `GameObject.AddComponent` calls that can add a SpriteRenderer or a Light with `PerfSpawn.Added(result)` (`dup; call`: the value stays on the stack for the game; an `Instantiate<T>` of an open generic `T`, Rewired's ControlMapper, gets a `box` first).
  `Instantiated` takes the clone's components there and then (`GetComponentsInChildren<Component>(true)`): the game moves parts of a clone right after it (an enemy's weapon goes under its hand), so a walk of the clone a frame later missed them. PerfUi reports the canvases it adds itself (`nest`).
  A consumer opens a feed and queues what the game makes while it runs.
- **PerfFind** (a registry of one component type): one `Resources.FindObjectsOfTypeAll` when the loaded scenes change or a level starts (`GameManager.InitStart` through PerfGc.SceneStart: a level's objects arrive over several frames of its load), then the components of what the hooks report. It holds inactive objects and those kept over loads; a consumer that wants only active ones tests `activeInHierarchy`, as `FindObjectsOfType` did.
  In Unity 5.3 an object kept over loads (DontDestroyOnLoad) reports no valid scene (`scene ''`, `IsValid false`: `_Global` after the first load, in Vita3K), as an asset does, so `FindObjectsOfTypeAll` filtered by scene left out `_Global`'s canvases, Animators and CanvasGroups at every collect (found by the review of this work). A collect now adds the active ones `FindObjectsOfType` gives with no valid scene, and every component under their roots (their inactive children); the roots seen are kept for every type (`PerfFind.SceneComponents`).
- **list8 sprites** (`-mrb-list-find hooks|scan|check`, PerfLightList.cs; default `hooks`): every SpriteRenderer of the loaded scenes is collected at a scene change or level start, and the sprites of what the game makes are taken each frame. A registered sprite that isn't lit by a list yet is looked at again once a second, a share of them each frame, and becomes a target exactly as the scan made it (active in the hierarchy, a lit material: the game swaps materials). So a sprite gets its list no later than with the scan, and a new one from its first frame. `scan` is the first version; `check` runs both and counts what the registry missed.
- **Lights** (`-mrb-scans cached|game`, PerfLights.cs): from a Light registry, filtered to active GameObjects and sorted by instance id. The order matters: it breaks ties in the list ranking. `-mrb-light-order-check` runs both and compares: 560 checks over 5-2, 7-3 and 8-1 in Vita3K, 0 differed, so `FindObjectsOfType<Light>` gives instance-id order and the lists see the same lights in the same order.
- **Lit shaders**: searched only when one may have come (a scene change, a level start, or an object the game made that renders with a lit shader not seen yet), not every second.
- **PerfGpu** (BrightnessContrastGamma), **PerfUi** (Animators, Canvases, and the loading screen's canvases from the canvas pass instead of `GameObject.Find("_Loader")`) and **PerfScriptUi** (CanvasGroups) take their components from registries.
- **PerfUi's overlay pass** tests the canvas names ordinally: the culture-aware `EndsWith("*")`/`StartsWith` took 0.2-0.3 ms a canvas under IL2CPP (Vita3K, cost sites on each step of the loop), most of the pass. In Vita3K the name test went from 0.17-0.30 to 0.01-0.04 ms a frame in 7-3, and the pass from 0.22-0.32 to 0.06-0.08. The GameScore check is kept per canvas, and Camera.main read once a frame (PerfCache).
- `-mrb-scans game` and `-mrb-list-find scan` give the searches back. With either, nothing else changes.
- What it costs: the sprite registry 0.03-0.06 ms a frame (`find hooks (..., 0.03 ms/frame)` in the stats line), and a collect of 2-10 ms per type at a scene change or level start, behind the load or the level's first frame.

**Same lists.** Vita3K, build 20261128-1136-67207abd, `-mrb-list-find check -mrb-list-verify on -mrb-list-values-hz 0` over 5-2, 8-1, 7-3, 8-5 and 2-2 (110 s each): 449 286 lists ranked again from scratch and compared, 0 with other lights and 0 with other values; 0 lit sprites that the scan found and the registry had never seen after a level started (45 during loads, before the level-start collect). One case the check found on the way: the Body of Level 5-2's champagne bottle (an enemy's weapon) was not under the clone a frame after its `Instantiate` (the enemy had taken it in hand), so it stayed lit by Unity's lights until the check found it; the components are now taken at the `Instantiate` itself.
After the review fixes (Vita3K, build 20261128-1626-c2a425a8, a sweep of 1-1, 5-2, 7-3 and 8-1 with `-mrb-scans check -mrb-list-find check -mrb-list-verify on -mrb-light-order-check`): 407 617 lists compared, 0 differed; 0 lit sprites missed after a level started; the lights 300 order checks, 0 differed (between a scene change and the level's start the lights come from the search again, as the level's lights arrive after the collect); BrightnessContrastGamma 0 missing in 2060 checks, CanvasGroup 0 in 180, Canvas 1 and Animator 3 in 1560, all four in one check during 5-2's load, before its level-start collect; no exception.

**Console, new against old** (build 20261128-1136-67207abd; runs with only the heartbeat, `-mrb-light-alt 6`; the worst frame of each 2-s beat, MRB_HB `ms_max`):

| Level, run | setting | fps median | worst frame a beat: median / p90 ms | beats with a frame over 25 ms |
|---|---|--:|--:|--:|
| 4-3, `s3-43-clean` | registries (default) | **59.9** | **20.9** / - | **3 of 9** |
| 4-3 | `-mrb-scans game` (the searches) | 57.4 | 35.2 / 267 | 9 of 9 |
| 8-1, `s3-81-clean` | registries (default) | 44.5 | **37.8 / 42.2** | 11 of 11 |
| 8-1 | `-mrb-list-find scan -mrb-scans game` | 44.2 | 43.2 / 60.1 | 10 of 10 |

- In 4-3, a 60-fps level, the searches made the only long frames: with the registries, two beats in three have none.
- In 8-1 (list8, 44-50 fps in these runs) the frames are long anyway. The searches' 16-20 ms frame shows in the worst frame (p90 60 -> 42 ms), not in the median fps.
- In 7-3 (`s1-73-var`, build 20261128-0802-5ee05363, 8-s windows) the searches cost about 2.5-3 fps: `-mrb-scans game` -2.4 fps and `-mrb-list-find scan` -2.9 fps against the defaults, over neighbouring windows.
- MRB_COST on the defaults: the sprite registry costs 0.03-0.06 ms a frame and the light registry under 0.01. PerfUi's overlay pass still cost 0.9-1.3 ms a frame in 7-3 with the registries in (`s2-73-clock`, `s3-73-gpu`: about 9.5 ms a call, 4 a second), from its name tests (above).

### Level 8-5: four lights per pixel over the whole room (`-mrb-lit-far`, MrbLit.cginc)

8-5 (Nekro's throne room, camera 6.75) is GPU-bound: the frame follows the GPU clock and the pixel count (2026-11-27). Bisected on the console (`s1-85-gpu`, build 20261128-0802-5ee05363, 8-s windows, each against the defaults):

| 8-5 window | fps | against the defaults | frame | prerender (waiting for the GPU) |
|---|--:|--:|--:|--:|
| defaults (onepass) | 37.2 | | 26.9 | 7.6 |
| every light per vertex (`-mrb-lit vertex`) | 54.5 | +17.0 | 19.7 | 2.4 |
| every renderer one unlit material (`-mrb-gpu-overdraw 0`: the GPU floor) | 59.2 | +22.6 | 17.7 | 3.1 |
| the Background layer hidden | 50.3 | +13.9 | 21.0 | 3.4 |
| rendering at 720x405 (`-mrb-gpu-res 0.75`) | 44.1 | +9.2 | 22.9 | 2.8 |
| the old searches (`-mrb-scans game`) | 35.9 | -0.4 | 27.5 | 6.4 |

So most of 8-5's GPU time is the per-pixel lighting. The room has 118 lit sprites (Sprites/Diffuse), 2-4 layers of them over the screen, and in onepass every one of their pixels evaluates four point lights.
The room's lights (`light_survey.py`) are four `FireLight 5` (range 100, intensity 1.95) and three `FireLight` (range 16, intensity 5-5.6), all Important. A light of range 100 reaches every sprite in the room, so no pixel skips the lighting.
Its falloff over a sprite is gentle, so lighting it per vertex (as Unity's own vertex lights are) changes the picture little.

`-mrb-lit-far <range>|<scene=range,...>|off` (PerfLights.cs; the vertex program in MrbLit.cginc, `_MrbFarK`): under onepass, a point or spot light whose range is past this is lit per vertex instead of per pixel. A sprite with no nearer light among its first four skips the per-pixel lighting altogether.
The PS Vita default is `8-5=20`, which applies only in 8-5: the four range-100 lights go per vertex, and the range-16 ones stay per pixel. `-mrb-lit-far off` puts every light back per pixel.

| 8-5, console | fps (median of windows) | against all per pixel |
|---|--:|--:|
| `s2-85-far` (build 20261128-1025-0f5bc2c9): all per pixel | 33.7 | |
| `-mrb-lit-far 50` | 51.1 | +14.6 |
| `-mrb-lit-far 20` | 53.1 | +18.1 |
| every light per vertex | 52.4 | +17.1 |
| `s3-85-def` (build 20261128-1136-67207abd): the new default | **50.0** (p10 37.2), missed 22% | +12.4 |
| `-mrb-lit-far off` | 34.5 (p10 33.6), missed 39% | |

The look, from console same-moment pairs (`s2-85-shots`, `-mrb-light-ab 25`, time stopped, 4 pairs):
- With `-mrb-lit-far`, 2-9.5% of the pixels change by more than 8/255 (under 1.2% by more than 24), and the mean brightness drops by 0.8-1.4 levels: the floor's glow near the pillars is a little weaker.
- With every light per vertex, 8-17% of the pixels change (mean -1 to -2.3 levels).
- Pictures: `docs/img/scan73/85-03-onepass-vs-far.jpg` and `85-04-...` (left the game's onepass, right `-mrb-lit-far`), and `85-03-onepass-vs-vertex.jpg`.
- 50 and 20 give the same picture in 8-5: no light there has a range between 20 and 50.

That is a slight downgrade for +12-18 fps, so by the owner's rule it is the default; 8-5 now runs at about 50 fps.

### Level 7-3: the arena's crowd of spectators, and the fighters

7-3 (Boss7's arena; list8 by the scene list) ran at 29-34 fps. What its frame is made of (`s1-73-var`, `s2-73-clock`, `s3-73-gpu`):
- **Both clocks matter.** In `s2-73-clock` (build 20261128-1025-0f5bc2c9) the defaults ran 38.7 fps, GPU 166 MHz 25.8 (prerender 7 -> 12 ms), and ARM 333 25.8. The windows follow the bot's fights, so read them as a direction, not a size.
- **Not the lighting**, as the cheaper-list8 work found: every light per vertex +0.3 fps, onepass instead of list8 -0.4 (`s3-73-gpu`).
- **The arena's spectators.** The Background sorting layer holds 174 `AnimatedDecor` spectators (animated and lit, with several tint materials) and 17 `Public` crowd sprites, with 109 shadows on the Shadows layer. Hiding the Background layer gives +9.6 fps (`s3-73-gpu`, render 7.5 -> 5.3 ms, prerender 6.0 -> 4.7). Every renderer drawn with one unlit material gives +6.8, and 720x405 +5.9.
- **The fighters.** In the heavy beats, 12-14 characters fight with 13-14 bodies on the floor: Character.FixedUpdate and LateUpdate take 3-5 ms and Enemy.Update 1-1.7 ms, at 3 fixed steps a frame. That is the crowds agent's area (target 3 of the 2026-11-27 ranking).
- **The searches** cost 2.5-3 fps (above); they are gone now.
- **Bodies at rest** (`-mrb-corpse-rest on|game`, PerfCorpse.cs, rewriter `HookCorpseRest`):
  - A dead enemy's body (`Corpse`) runs its fixed step and LateUpdate for the rest of the level, and in the arena the bodies pile up.
  - At rest (not ejected, no slide, its ground body still, and the body already where the step would put it), a step writes the values the objects already hold and casts its wall line from the same place again.
  - With `on`, such a step runs for the first 2 steps at rest and then every 4th. A LateUpdate whose sorting order and ground-body scale already hold what it would write is skipped.
  - On the console 75% of the steps were skipped (`MRB_CORPSE_REST`), and Corpse.FixedUpdate went from 0.85 to 0.44 ms a frame (median of the beats, `s1-73-var`). No fps difference showed against the noise of the fights. Default `on`.

7-3 now runs 43.3 fps median on the final defaults (`s4-sweep`, below; 38.7 in `s2-73-clock`'s first 70 s), against 29.4 (`l8j-73one`) before. The runs follow different fights, so only the A/Bs above compare like with like.
**Not done, for the owner:** the spectators are the largest single item left. The candidates are all visible changes and need same-moment pictures and a decision: their shadows off, fewer of them animated or at a lower rate, or an unlit material for them. Each needs a console A/B; `-mrb-gpu-hide AnimatedDecor` measures the most there is to gain.

### On the final defaults (build 20261128-1327-0ab4edae, `s4-sweep`)

`-mrb-sweep 100 -mrb-sweep-list 8-1,7-3,8-5,5-2,4-3 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-threads 5 -mrb-fps-lock off`, the same flags as the 2026-11-27 sweep. fps is the median (p10) of the 2-s beats in play:

| Level | 2026-11-27 sweep, or the run named | **now** | what changed it here |
|---|--:|--:|---|
| 8-5 | 37.9 (33.5) | **53.0** (45.9) | `-mrb-lit-far 8-5=20` |
| 7-3 | 29.4 (15.6) (`l8j-73one`, list8) | **43.3** (37.3) | the searches gone; the bot's fights differ between runs |
| 8-1 | 45.4 (43.3) | 46.4 (40.9) | the searches gone (the worst frames; see above) |
| 5-2 | 45.2 (40.0) with list8; 49.8 with `list` (`l8fin-sweep`) | 52.8 (37.3) | the searches gone, on top of `list` |
| 4-3 | 59.5 (57.9) | 55.6 (47.4) | this run's fights: the main thread at 96% against 82%, Character.LateUpdate 0.79 against 0.62 ms |

- The sweep follows the bot, so like-for-like numbers are the A/Bs above. In 4-3, the A/Bs on these builds gave 59.8-59.9 fps with the registries and 57.4-59.4 with the searches (`s2-43-scans`, `s3-43-clean`).
- At 60 fps the time the registries save turns into waiting: with them, 4-3's `update` and `late` drop by 0.5-0.7 ms each and `prerender` (the wait for the render thread) grows by 0.9, with the same 16.8-17.0 ms frame.
- PerfUi's overlay pass on the console in 7-3 (`s4-73-ui`, MRB_COST): its canvas loop 0.12-0.22 ms a frame, against 0.7-1.9 before the ordinal names (`s3-73-gpu`). Its A/B against `-mrb-scans game` was within the fights' noise in fps (-0.2, 10 windows).
- No exception and no crash dump in session 4. Install: 2026-11-28 13:27:24-13:41:09 `mrb-vita-20261128-1327-0ab4edae.vpk`.

### Vita3K notes

- **Install the VPK whole.** `vita3k shot <vpk> 5 1` cut the install short, because the install runs inside the shot's 5 s. The files were truncated, and the game then drew magenta particles and no background in 8-5, failed to load FMOD sounds, and threw "The thing you want to instantiate is null" many times a second. For a while those looked like bugs of this work. Install with a long first run (`shot <vpk> 90 1`), and compare the app folder's size with the VPK's before trusting a run.
- `-mrb-list-verify` sometimes counts a few lists whose values differ (never their lights) in a 10-s window. It does so with the first version's scan (`-mrb-list-find scan`) as well, so it doesn't come from this change.
- One NullReferenceException shows at 8-5's start in Vita3K (twice); the master build's console run `ab1127-85` has one too.

### Tools

- `tools/perf.py run --no-shots` leaves out `ux0:data/MRB/shots` and the pivot folders when it pulls. The shots folder holds every agent's pictures, and pulling it took 20 minutes a run. `--shots-with <text>` pulls only the shots whose path contains the text. `tools/vita.py pull --skip <prefix> --keep <text>` does the same.
- `-mrb-cost <s>` (PerfCost.cs), `-mrb-light-order-check`, `-mrb-list-find check` and `-mrb-spawn-log` (every object the spawn hooks see, MRB_SPAWN) are test switches (docs/diag.md).

### Runs and installs

Runs (`work/perf/runs/`): `s1-81-find`, `s1-73-var`, `s1-85-gpu`, `s1-43-scans` (cut short), `s2-81-find`, `s2-43-scans`, `s2-85-far`, `s2-85-shots`, `s2-73-clock`, `s3-73-gpu`, `s3-81-clean`, `s3-43-clean`, `s3-85-def`, `s4-73-ui`, `s4-sweep`. Scripts: `work/scan73/session1-4.sh`, `hbstate.py` (the worst frame by alt state) and `bystate.py` (phase and method medians by alt state).
`s1-81-find-wrongbuild` ran on another agent's build and doesn't count: the install was refused, because the build came from another checkout.
Console installs (each with `tools/vita.py install`, the versioned VPK):
- 2026-11-28 08:21:42-08:35:03 `mrb-vita-20261128-0802-5ee05363.vpk` (session 1);
- 10:42:01-10:55:48 `mrb-vita-20261128-1025-0f5bc2c9.vpk` (session 2);
- 11:54:55-12:08:26 `mrb-vita-20261128-1136-67207abd.vpk` (session 3);
- 13:27:24-13:41:09 `mrb-vita-20261128-1327-0ab4edae.vpk` (session 4).

At the end of each session the game was closed, args.txt was empty, the live files were removed (perf.py), and the device lock was released.
Vita3K: instance 37, title MRBP00001 (retitled copies, `work/scan73/retitle.py`).

## Crowds: the cost per character and per weapon (2026-11-28, console .151)

Target 3 of the ranking above: Level 2-2 ran at about 22 fps and 5-5 at 28 on the console, and the rest of 3-1's gap to 60 in fights was the same per-character cost.
Code: `tools/compat/PerfCrowd*.cs` and `tools/rewriter/PerfCrowdPasses.cs`; the flags under "The changes" below.

**Where the time goes.** A measurement build (`MRB_CROWD_PROFILE=1` for the rewriter, `mrb-vita-20261128-0657-aa57df40.vpk`) times every engine and class-library call made from the characters', AI's, weapons', shadows' and corpses' code by caller and callee, and every physics callback (`-mrb-crowd-profile <s>`, MRB_CROWD_PROF; `work/crowd/prof.py` sums the windows).
Run `cr1-prof` (2-2 and 5-5, 110 s each, the bot, uncapped; the timer's own 0.94 us a call taken off), per call on the console. That build already had `-mrb-anim-hash`, `-mrb-weapon-rest` and `-mrb-xf-same` on (the first three changes below), so the Animator and transform rows are their costs after those:

| Call | 2-2 ms/frame (calls) | 5-5 ms/frame (calls) | us a call |
|---|--:|--:|--:|
| Transform.position set from Character (the Body over its ground box, the pixel snap) | 0.68 (18.5) | 0.59 (25.4) | 23-37 on average; about 100-150 for a write that changes the value, from the share written (most calls here were already skipped as no-ops, below) |
| Physics2D linecast (Character's two "security" casts a step, CheckWalls) | 0.17 + 1.0-3.5 in MRB_PHYS's sections | | 38-50 |
| Weapon.FixedUpdate's linecasts and position writes | 0.20 + 0.24 | | 20-26 |
| SpriteRenderer.sprite set (ShadowMaker: every shadow, every frame) | 0.13 (25.6) | 0.27 (20.3) | 5-13 |
| Object.name read (Character, Weapon, Enemy) | 0.26 | 0.02 | 15-27 |
| PerfPhysicsCrowd.FindChild (the physics agent's cache of "Impact1") | 0.15 | 0.15 | 10 |
| PerfCache.NameToLayer (the perf lead's cache) | 0.20 | 0.16 | 3.75 |
| Animator.SetBool/SetFloat/SetInteger by name (through PerfCrowdAnim, by hash) | 0.31 (253) | 0.26 (210) | 1.2-1.3 |
| FallDetectionZone.OnTriggerStay2D | 0.13 (42) | | 3.1 |
| Enemy's LinecastAll and OverlapAreaAll (AI sight) | 0.24 | 0.20 | 87-114 |

- The engine calls are about 7.6 ms of 2-2's 17 ms of the game's scripts a frame and 5.4 ms of 5-5's 22 (with the profile's own cost).
- Writing the transform of an object with a Rigidbody2D is the most expensive single thing the game does per character: Unity teleports the body in Box2D and its colliders follow. Most of those writes give the transform the value it has.
- A linecast costs about 45 us: each active character casts two per fixed step that find nothing, at up to 3 steps a frame.

**The changes.** All are on by default on the PS Vita, switchable live through perf.txt, and `game` restores the game's code:
- `-mrb-anim-hash on|game` (PerfCrowdAnim.cs): the game's 792 Animator calls by name (SetBool/SetFloat/SetInteger/SetTrigger/ResetTrigger/GetBool, Play, and AnimatorStateInfo.IsName) go to the id overloads with the name's hash kept per call site. Unity's named overloads end in the same id calls (IsName is `h == fullPathHash || h == shortNameHash || h == nameHash` in the PS Vita player's UnityEngine), so the answers are the same. Character.Animate sets about 35 parameters a character a frame and asks IsName a dozen times or more.
- `-mrb-xf-same on|game` (PerfCrowdXf.cs): Transform.position, localPosition, rotation, localRotation and localScale writes in Character and its subclasses, Weapon, ShadowMaker and Corpse (279 sites), and SpriteRenderer.sprite sets there and in AnimatedSprite, skip a value the object already has (compared float by float, so the transform ends exactly where the write would leave it). On the console 70-80% of these writes are skipped in a 2-2 fight (`MRB_CROWD xf-same ... written=23.3 skipped=76.3`).
- `-mrb-cast-reuse <n>|game` (PerfCrowdCast.cs): Character.FixedUpdate's two security linecasts that found nothing are answered 0 without casting while the character's ground box is exactly where it was, at most n-1 times and only while the last real cast is at most n-1 fixed steps old (`Time.fixedTime`, so the bound holds when `-mrb-fixed-idle` or a character with its controls off skips Character.FixedUpdate in between; n = 4: 60 ms at 50 Hz). A cast that found a wall is never reused.
  - A level with a WallTop or WallBottom collider that can move or switch gets no reuse, and `-mrb-weapon-rest` doesn't skip weapons' steps there either: at each change of the active scene (reloads included) PerfCrowdCast scans every loaded collider on those layers, inactive ones too, for an Animator, an Animation, a Rigidbody2D that isn't kinematic, or a script other than the walls' own Diagonal above it, and logs `MRB_CROWD cast-reuse off in Level_3-4: a wall can move (DiagonalPrefab (Animator))` (3-4's crushing Machine; 8-1's Delirium walls).
  - What the scan can't see: a wall in a prefab spawned later, a wall collider enabled or moved by a script that isn't above it, an additively loaded scene. None was found in the game's code (RiotManager's `camera_checkpoint_end_crs_wall` in 6-2, which it moves and activates, is on the Checkpoint layer, not a wall), and any such case is found at most n-1 fixed steps late.
  - About 20-30% of the casts are reused in 2-2's fights.
- `-mrb-weapon-rest <n>|game` (PerfCrowdWeapon.cs): a weapon lying still (no owner, grounded on its joint, not bouncing or ejected, both bodies' velocity exactly 0 and their positions where the last step left them) runs Weapon.FixedUpdate one step in n (staggered) and Weapon.LateUpdate one frame in n (the LateUpdate gate also needs no owner and the weapon grounded, so a weapon picked up or hit runs it at once); in the skipped frames its shadow takes the sprite LateUpdate would give it. A pick-up, hit or push makes it run every step again at once. What can lag by up to n-1 frames: the hint bubble's sorting order and its hiding during the Delirium.
- PerfCache.NameToLayer and PerfPhysicsCrowd.FindChild answer by string reference before their dictionaries (the game passes literals; FindChild("Impact1") is asked twice in a row).

**Gameplay.** None of the four changes what a character or weapon does: the Animator change gives the engine the same calls; the transform change leaves out writes of the value already there; the weapon gate only skips steps that rewrite a resting weapon's values and recast its two casts; the cast reuse only answers a cast whose answer can't have changed unless a wall moved, is off where the scan finds one that can, and is bounded to n-1 fixed steps elsewhere.
- Sleeping bodies (the reviewer's question: docs/physics.md says the game's per-frame transform writes keep the characters' islands awake, so leaving out the ones that change nothing could let weapons or corpses fall asleep where the game's code didn't). `-mrb-crowd-sleep 5` (PerfCrowdSleep.cs) counts the 2D rigidbodies asleep by owner. PC copy, 2-2 with the bot, the four flags against all four at `game` every 10 s (`work/pcruns/p9.out` in the worktree): weapons lying on the ground fall asleep the same way with the game's code (asleep/total 12/16 and 22/25 in `game` windows, 14/21 and 25/27 in the defaults' at the same stretch), the characters stay awake (0-4 of 4-25 in both), the corpses stay awake (0 of 1-3 in both). The weapons sleep because nothing moves them; a sleeping body still wakes on a contact or a force (a hit, a pick-up's SetOwner).
  Vita3K (instance 36, build ba6b19f, the same switch every 10 s, `-mrb-crowd-sleep 10`): 2-2's weapons 2/5, 10/11, 14/17, 22/23 asleep at the end of `game` windows and 6/8, 12/14, 18/19, 24/24 at the end of the defaults' between them; characters 0-1 asleep of 3-19 and corpses 0 in both; 5-5's 35 characters and 28-32 cramps 0-2 asleep. So `-mrb-xf-same` doesn't change which bodies sleep, and "the engine gets the same values" holds for what sleeps too.

**Console A/B** (build d1c890d, `mrb-vita-20261128-0813-725c7d37.vpk`; ARM 444 / GPU 222, uncapped, the bot, god mode, difficulty 3, `-mrb-phases -mrb-threads 5`).
`-mrb-crowd-alt 6 -mrb-crowd-alt-b "<all four at game>|xf-same game|cast-reuse game|anim-hash game"` switches every 6 s between the defaults (a) and one variant, so every variant sees the same fights; `tools/perf_alt.py` (which now reads `MRB_CROWD alt` lines too) groups the 2-s beats.
2-2 is its opening crowd replayed five times (`-mrb-sweep 55 -mrb-sweep-list 2-2,2-2,...`, run `cr3-alt`), 5-5 the Butcher's arena until the bot won (`cr4-55`).
fps median of the beats, frame and phases ms medians, and the last column the median of each window's fps minus its neighbouring default windows':

| Level | Setting | fps | frame | fixed | update | late | against the defaults |
|---|---|--:|--:|--:|--:|--:|--:|
| 2-2 opening | **defaults** | **30.5** | **32.6** | 6.7 | 7.7 | 3.8 | |
| 2-2 opening | all four `game` | 25.5 | 39.4 | 7.8 | 8.4 | 6.9 | **-5.5** |
| 2-2 opening | `-mrb-anim-hash game` | 29.2 | 34.2 | 6.8 | 7.2 | 5.3 | -5.1 |
| 2-2 opening | `-mrb-cast-reuse game` | 20.5 | 48.8 | 9.0 | 7.8 | 4.0 | -4.5 |
| 2-2 opening | `-mrb-xf-same game` | 20.8 | 48.2 | 8.4 | 9.2 | 4.3 | -3.0 |
| 5-5 | **defaults** | **40.0** | **25.0** | 3.3 | 4.8 | 3.2 | |
| 5-5 | all four `game` | 33.9 | 29.5 | 4.9 | 5.1 | 4.8 | **-4.3** |
| 5-5 | `-mrb-anim-hash game` | 34.2 | 29.2 | 4.3 | 5.7 | 4.9 | -5.6 |
| 5-5 | `-mrb-cast-reuse game` | 38.9 | 25.8 | 3.3 | 5.2 | 3.1 | +0.3 |
| 5-5 | `-mrb-xf-same game` | 39.7 | 25.2 | 3.1 | 4.5 | 3.3 | -0.2 |

- Together the four save 4.5-7 ms a frame in these crowds: +4 to +6 fps, the most in LateUpdate (Character.Animate's named Animator calls).
- The single-flag rows overlap and are noisy (2-2's fights change from window to window: the cast-reuse and xf-same rows' prerender medians, 9-14 ms, are hitches that fell in their few windows). Read them as: anim-hash matters everywhere; cast-reuse and xf-same matter where characters fight on the move (2-2), not in 5-5's standing crowd, which the physics agent's idle gates already thin.
- The first A/B on the profile build (`cr2-alt`, 8-s windows, the bot playing 2-2, 5-5 and 3-1 through) gave the same direction: the first three flags off cost 4.0 fps in 2-2, 2.5 in 5-5 and 2.9 in 3-1.
- `-mrb-weapon-rest` is within noise in every run (2-2's weapons skip 75% of their steps, `MRB_CROWD weapons ... rest=16.1 skipped=12.1`; 0.06-0.08 ms a step each before).

**Checks.**
- Vita3K (instance 36, the builds retitled MRBQ00001): the profile build in 2-2 with every flag switching every 10 s, 480 s: no exception, the bot finished 2-2 and went on into 2-3. Build d1c890d over 5-5 (difficulty 3), 3-4 and 2-2 with cast-reuse and xf-same switching every 10 s: no exception, `cast-reuse off in Level_3-4`, the cramps standing in their line with their shadows, the bot through each level's 150 s.
- PC copy (`tools/run_player.py`): 2-2 and a sweep of 2-2, 3-4, 8-1, 2-1, 5-5, 1-1 with the flags on and alternating: no exception; reuse off in 3-4 and 8-1 only.
- After the review fixes (build ba6b19f, `mrb-vita-20261128-1401-9f2a0137.vpk`, Vita3K only; the fixes change no measured cost, so no console run): 2-2, 3-4, 8-1 and 5-5 at difficulty 3 for 120 s each with all four flags switching every 10 s: no exception, `cast-reuse off` in 3-4 and 8-1 (logged again each time the switch turns reuse back on), none elsewhere. PC copy, a 14-level sweep (1-1 to 8-5): reuse off in 3-4 and 8-1 only. Its only exceptions are CinematicDialog's coroutine (IndexOutOfRange, NullReference) in 3-1, 5-5 and 6-1, which the same sweep with every crowd flag at `game` throws too: the game's dialogs under the harness's 8-s scenes.
- Console: no exception and no crash dump in `cr1-prof`, `cr2-alt`, `cr3-alt`, `cr4-55`; in `cr2-alt` and `cr4-55` the bot cleared 2-2, 3-1 and 5-5 (the Butcher beaten at difficulty 3) and went on.
- Look: nothing should change on screen, and nothing did in the Vita3K and PC screenshots (`work/crowd/v3k-1`, `v3k-2` in the worktree): the changes give the engine the values it already has, or skip what a resting weapon would redo. So there are no before/after pictures.

**What is left in a crowd** (5-5 on the defaults, `cr4-55` a windows, ms a frame): fixed steps 3.3, Box2D's last step 3.8, Updates 4.8, Animators 2.3, LateUpdates 3.2, the cameras 4.2.
- The engine's own share is now the larger one: Box2D for about 70 awake bodies (the ground boxes are NeverSleep), the Animators, and the cameras.
- What the game's code still pays for per character, each a behaviour or engine question rather than a cache: a transform write that moves a Body (about 100-150 us), a linecast for a character on the move (about 45 us), the AI's LinecastAll/OverlapAreaAll (90-115 us, a few a frame), `Object.name` and `GameObject.tag` reads in the team tests (4-27 us).
- `-mrb-fixed-hz-scenes 5-5,2-2` (30 Hz fixed steps in 2-2) stays off: 2-2 now plays well above 30 fps, and 30 Hz makes the motion coarser at 60 fps.

**The sweep on the defaults** (`cr5-sweep`, build d1c890d, the 2026-11-27 sweep's flags: `-mrb-sweep 75`, the bot, god mode, the save's difficulty, uncapped; fps median (p10) of the 2-s beats, missed vsyncs from the mean):

| Scene | 2026-11-27 sweep (edc14e01-14ccd93c) | **now** (d1c890d) | missed vsyncs | frame ms | fixed | update | late |
|---|--:|--:|--:|--:|--:|--:|--:|
| Level 2-2 | 22.2 (17.5) | **34.3** (22.5) | 42% | 28.9 | 4.0 | 6.1 | 3.5 |
| Level 5-5 | 27.6 (24.6) | **33.5** (28.1) | 36% | 29.9 | 4.9 | 5.5 | 3.9 |
| Level 3-1 | 40.1 (35.3) | **56.9** (48.4) | 10% | 17.6 | 0.6 | 3.3 | 2.7 |
| Level 1-1 | 59.0 (47.7) | **58.7** (47.8) | 8% | 17.0 | 0.7 | 4.2 | 1.6 |

- These rows hold everything merged since 2026-11-27 (the snow in 3-1 above all, list8, the level-start load) as well as this work; the A/B above is this work's share. The bot's path differs from run to run (2-2's 75 s here stay in the opening crowd).
- 5-5 here is at the save's difficulty; `cr4-55` above is the same arena at difficulty 3 until the Butcher fell (about 300 s).
- No exception and no new crash dump.

**Runs, installs and builds.** Runs in `work/perf/runs/`: `cr1-prof` (profile build), `cr2-alt` (profile build, flags off in the A/B windows), `cr3-alt`, `cr4-55`, `cr5-sweep` (build d1c890d).
- `mrb-vita-20261128-0657-aa57df40.vpk` (dc0836e, `MRB_CROWD_PROFILE=1`: the profiler compiled in, off unless asked): installed 07:03-07:17.
- `mrb-vita-20261128-0813-725c7d37.vpk` (d1c890d, the PR's code): installed 10:03-10:17, 11:16-11:30 (another agent had installed theirs in between), and 12:37-12:50 after a reinstall at 12:25 failed part way (file 89 of 200: the console reset the FTP connection; it answered again minutes later).
- `cr3-alt`'s sixth 2-2 replay was cut: the 2 h limit on the job that waited for the console stopped its shell, and perf.py could no longer pull; the log was pulled by hand under the lock, the game quit and args.txt emptied. Five replays are complete.
- At the end the console was left with the game closed, args.txt empty and the device lock released.

## Crowds, round 2: what is left in a crowd frame (2026-11-28, console .151)

After the crowds work above (PR #13), 2-2 ran at about 34 fps and 5-5 at about 33.5 in the defaults sweep. This round splits what is left, tries the candidates, and brings two visual or timing options to the owner. No new default comes out of it: none of the candidates that keep the look and the gameplay saves time on the console.
Code: `tools/compat/PerfCrowd*.cs` (PerfCrowdKo.cs, PerfCrowdCast.cs, PerfCrowd.cs) and `PerfPhysicsStep.ForceHz`.

**The measurement harness costs about 4 ms a frame.** Level 5-5 at difficulty 3, the bot, uncapped, build 2a8073a (`mrb-vita-20261128-1708-d9095175.vpk`): with `-mrb-phases -mrb-threads 5` 29.2 fps median (mean 33.6, `hc1-55-full`), with neither 36.1 (mean 38.7, `hc3-55-bare`). DiagPhases' two timestamps around every one of the game's Unity messages and the thread sampler's frame sample are most of the "update outside the game's code" in the phase tables (2.5-3.5 ms in every level). Every fps figure in this file taken with `-mrb-phases` is low by that much; A/B differences within one run are not affected.

**Where a crowd frame goes now** (defaults, 5-5 at difficulty 3, ms of a 23-27 ms frame, the default windows of `cr4-55`, `ko1`):
- fixed steps 2-4 (the game's scripts 1.4) and Box2D's last step 3.4-4.1;
- Updates 4.6-5 (the game's 1.8; the rest is mostly the harness, above);
- Animators 2.2-2.6, LateUpdates 2.8-3.5 (the game's 1.6), the cameras 4.1-4.2, prerender 1.3-1.6.
In 2-2's opening crowd the fixed steps are the largest part: 7.4-9.4 ms a frame (scripts 4.3; about 3 steps a frame below 30 fps).

**Knock-outs.** `-mrb-crowd-ko <part+part>` (PerfCrowdKo.cs, measurement only: it breaks the look and the behaviour) switches parts off in `-mrb-crowd-alt` windows. Console, 5-5 at difficulty 3 (`ko1`, build b743787, 6-s windows, median over the neighbouring default windows):

| Off | fps | what moved |
|---|--:|---|
| the characters' Animators | +3.0 | anim 2.55 -> 0.64 ms |
| the shadows (ShadowMaker renderers) | +2.4 | render 4.15 -> 3.45 ms |
| the characters' sprites | +0.3 | render -1.0 ms |
| uGUI's EventSystem and GraphicRaycasters | +1.1 | update unchanged: uGUI's input is not the missing Update time |
| the hint bubbles' canvases | -3.1 | nothing |

In 2-2 (`hz1-22`, build b8877fd) the animated decor's behaviours and the AudioManagers off changed nothing.

**Candidates tried, kept at the game's.**
- *Animators of idle spectators one frame in 4* (the physics agent's `-mrb-anim-idle 4`, live through perf.txt, `ai1-55`): anim 2.58 -> 1.26 ms, LateUpdate 3.42 -> 4.65 ms for the manual steps: 38.3 against 38.9 fps. A manual Animator.Update costs what the engine's batched one does, as the physics agent found in Vita3K; no gain at n = 4 either.
- *Letting the crowd sleep* (`-mrb-idle-sleep on`, now that `-mrb-xf-same` leaves out the no-op transform writes): PC copy, 5-5, census (`-mrb-crowd-sleep`): 0-3 of 31 cramps asleep with xf-same on or off. Their AI keeps the ground boxes moving (the blocked walkers), so the islands never rest.
- *Off-screen Animator culling*: the crowds are on screen, and CullCompletely would stop the animation events that land the hits off screen.
- *AI sight casts* (Enemy's LinecastAll and OverlapAreaAll): 0.2-0.24 ms a frame in 2-2 and 5-5 (cr1-prof); caching them would change what the AI sees between casts. Not worth the risk.

**Options for the owner** (not defaults):
1. **No shadows** (`-mrb-crowd-ko shadows` shows it): +2.4 fps in 5-5's crowd, render -0.7 ms. Same-moment shots, the game left and no shadows right (`sh1-shots`, console, build 2a8073a, `-mrb-crowd-ab 20 -mrb-crowd-ab-b -mrb-crowd-ko,shadows`): `docs/img/crowds/22-shadows-on-off.jpg`, `docs/img/crowds/55-shadows-on-off.jpg`. The characters lose the dark patch under their feet; in 5-5's dark arena it is hard to see, in 2-2's lit corridor it shows. Shipping it would mean switching the ShadowMaker renderers off where they are made rather than this measurement's scan.
2. **Fewer fixed steps under load** (`-mrb-crowd-hz-load <fps>`, default `game`): the fixed step runs at 30 Hz while a level stays below fps (a 1-s average for 1 s, after the level's first 3 s), back to the scene's rate after 3 s above 55 fps, at most one change in 5 s. The game's per-step uses of the frame's delta are scaled as for 5-5's 30 Hz (docs/physics.md). In 2-2's opening crowd the fixed steps drop from 9.3-9.4 to 2.5-5.2 ms a frame, but the frame rate didn't follow clearly: 30 Hz throughout (`-mrb-crowd-hz 30`, `hz1-22`) gave 35.1 against 22.8 fps median (median over neighbouring windows +2.2, range -4.8 to +18.8); `-mrb-crowd-hz-load 45` (`hl1-22`, 10-s windows) 21.1 against 22.2 (-3.4, range -11.4 to +21.1), with prerender up 1.9 ms. Physics timing changes with the rate (thrown bodies move further per step, docs/physics.md's tunnelling note), so it is a gameplay question as well; it would need a longer A/B before anyone relies on it.

**Walls made during play** (the cast-reuse scan's prefab gap, with PR #14's PerfSpawn): PerfCrowdCast opens a spawn feed in levels. A WallTop or WallBottom collider in any clone the game makes during play makes every character cast again for the next n steps, and turns reuse off for the scene when it can move or switch (the same tests as the scan). The scan itself runs at each change of the active scene and at each level start or checkpoint restart (PerfFind.LevelEpoch), and when cast-reuse or the weapon gate is switched on live; `-mrb-crowd-sleep` and `-mrb-crowd-ko` scan only with their measurement flags. PC copy, a sweep of 1-2, 2-2, 3-4, 8-1, 5-5 with the flags on: no exception, reuse off in 3-4 and 8-1, no wall made in play in those levels (`walls_made=0` in the MRB_CROWD cast-reuse lines).

**Tools added**: `-mrb-crowd-ko`, `-mrb-crowd-hz <hz>` (a fixed rate for an A/B, through `PerfPhysicsStep.ForceHz`), `-mrb-crowd-hz-load`, `-mrb-crowd-ab <s> -mrb-crowd-ab-b <variants>` (same-moment screenshots with time stopped, as `-mrb-light-ab`).

**Runs and installs** (`work/perf/runs/`): `ko1` (b743787, `mrb-vita-20261128-1441-c829bf8b.vpk`, installed 14:42-14:55), `hz1-22`, `ai1-55` (b8877fd, `mrb-vita-20261128-1542-3cadff2f.vpk`, installed 15:43-15:57), `hl1-22`, `sh1-shots`, `hc1-55-full`, `hc3-55-bare` (2a8073a, `mrb-vita-20261128-1708-d9095175.vpk`, installed 17:16-17:29). No exception and no new crash dump in any. Vita3K (instance 36, MRBQ00001, full installs checked by size): 2a8073a with hz-load 45 and the A/B shots in 2-2, 3-4 and 5-5 at difficulty 3: no exception; the knock-outs and the A/B shots were checked on the PC copy. At the end the console was left with the game closed, args.txt empty and the lock released.
- The branch's last build (d64eac1, `mrb-vita-20261128-1910-df0cd66e.vpk`: master with PR #14 merged, the spawn-hook wall watch) on the defaults in Vita3K (instance 36), 2-2, 3-4, 8-1 and 5-5 at difficulty 3, 120 s each: no exception, cast reuse off in 3-4 and 8-1 only (logged at the scene change and again at the level start), `walls_made=0`. It was not run on the console: its changes against 2a8073a are the wall watch (a feed taken once a frame in levels) and hz-load's first 3 s.

## Level 7-3's background: the bear-door wall and the blood (2026-11-28, console .151; nothing on by default)

Splits the +7.6 to +9.6 fps that hiding 7-3's whole Background sorting layer gave (`s3-73-gpu`, `s6-73-hide`). Measuring aids added: `-mrb-gpu-probe` reports fill per sorting layer (`layers=`), the largest renderers as `name[shader(,particles),v<vertices>,t<texture>/layer]` and `-mrb-gpu-probe-top <n>`. `-mrb-list-cap <name=n,...>` and `-mrb-list-off <name,...>` give named sprites at most n list lights, or none (Unity's per-vertex lights), both empty by default. `-mrb-gpu-hide` takes its renderers from the registry, so its variant no longer pays a search every 0.5 s. In `-mrb-light-alt` variants, `+` separates a list's entries.

**Where the fill is** (Vita3K instance 37, build g3, 213 probes of 7-3 every 3 s, mean screens): the four Default-layer backdrop pieces 1.00, Background 0.82, Particles 0.40 (the lit blood `SubEmitter` 0.34), Characters 0.33. On the Background layer, the bear-door wall `MasquePorteOurs` (0.21) and its two doors `PorteOursGauche`/`Droite` (0.045 each) are on screen in every probe. `MurDroite` is on screen in 26% of probes (0.04), and the 17 painted `Public` crowd sprites together cover 0.05. Every one is a small mesh (4-8 vertices) with a small texture (448x109 for the wall).

**Console**, each option's fps median over the neighbouring windows against the game's look (8-s windows, 7-3 with the bot):

| Option | Session 6 | Session 7 (a / b) | Session 8 (a / b, opposite orders) |
|---|--:|--:|--:|
| placebo (`-mrb-gpu-hide NoSuchRenderer`) | | | -0.4 / +1.4 |
| hide the whole Background layer | +7.6 | | |
| hide the wall and doors (`PorteOurs`) | +3.8 | +3.3 / +5.2 | +2.2 / +1.8 |
| hide only the wall (`MasquePorteOurs`) | | | +2.1 / +3.3 |
| hide only the two doors | | | +1.2 / +2.9 |
| the wall and doors drawn with the overdraw-count shader (a flat additive shader, the ceiling for a cheaper material) | | | +4.7 / +2.1 |
| hide `MurDroite` | +0.4 | | +2.1 / +0.4 |
| hide `Public` | -2.0 | | |
| hide `Degrade` / `Ascenseur` | +0.7 / +0.8 | | |
| wall and doors with at most 4 list lights | | -1.9 / -1.4 | |
| wall and doors without list lights (per-vertex) | | +1.5 / -1.4 | |
| wall alone with at most 4 list lights | | +0.4 / +0.4 | |
| hide the blood (`SubEmitter`) | +1.4 | | |
| blood at half the particles | -0.3 | | |
| blood on the overdraw shader | -0.6 | | |

- With the placebo at -0.4 / +1.4, the window-to-window noise is about 2 fps. On that scale, the wall and its doors are worth about 2-3 fps (earlier runs gave 3-5). The flat shader recovers about as much as hiding them, but the lighting mode doesn't: neither 4 list lights nor per-vertex lighting gains anything.
- Fewer list lights make the red wall clearly darker (Vita3K same-moment pairs, `work/scan73/ab73wall`: 6.6% of the pixels change by more than 24/255). Per-vertex lighting changes at most 0.6% of the pixels.
- The blood isn't worth chasing: hiding all of it gains at most +1.4, and fewer particles or a flat material gain nothing.
- No option here is a slight-or-no look change with a gain above the noise. The candidates left would be visible: an unlit wall, or a wall baked with the arena's light. Those go to the owner first.
- Runs: `s6-73-hide`, `s6-73-cheap` (build 20261128-1754-e37964f7, install 19:01:45-19:14:20), `s7-73-wall-a/b` (20261128-1940-07622a79, install 19:48:47-20:01:09), `s8-73-door-a/b` (20261128-2054-d218a685, install 21:11:15-21:24:12). No exceptions. Afterwards the game was closed and args.txt was empty.

## No character shadows in crowds (2026-11-29, console .151)

An option: no shadows in crowds only, normal fights keep theirs. `-mrb-crowd-shadows <hide>:<show>|game` (PerfCrowdShadow.cs, rewriter HookShadows); `8:5` turns it on, `game` (the default everywhere, the PS Vita included) keeps the game's shadows.
**Default off.** The owner saw the console A/B and the pictures below and kept the shadows: the gain is +1.9 fps in 2-2's opening crowd (noisy: the window differences range from -13.8 to +18.4) and +0.6 in 5-5, within noise. Off, the hooks are one static bool read each (ShadowMaker.Animate, ShadowMaker.MrbSprite, Character.LateUpdate) and nothing is counted.
- **When.** Character.LateUpdate starts with a count: each living character (current_life > 0) whose Body is in the main camera's view (1-unit margin) counts once a frame, the idle spectators too (the count comes before the physics agent's LateUpdate gate), the bodies on the floor not. With 8 or more on screen for 0.5 s the characters' shadows go; with 5 or fewer for 2 s they come back. Each level start and checkpoint restart starts shown. The thresholds: 2-2's opening crowd has 8-16 living characters on screen, 5-5's arena 17-19, a normal fight in 1-1 3-6 (it went over 8 for 8 s in 150 s).
- **Which.** ShadowMaker's CHARACTER shadows; not the weapons', the decor's, nor the mirror-floor shadows of 8-1/8-2 (their reflection follows the same calls).
- **How.** The shadow's sprite is set to null once (nothing to draw); while hidden, ShadowMaker.Animate returns at once, so its sprite, flip, position and rotation writes are skipped too. The game's Activate/Deactivate (renderer.enabled), SetAlpha and ChangeReflection are left alone.
- **Back.** On one frame, without a fade (the shadow's colour is the game's own: SetAlpha fades it with a dying body). A shadow stays hidden until its next full Animate, which sets its sprite, flip, position and rotation from that frame: ShadowMaker.MrbSprite (the sprite-only update of an idle character's skipped LateUpdate) doesn't bring it back, so a character that moved while hidden never shows its shadow in the old place. An idle spectator's shadow comes back up to 3 frames after the others.

**Look.** Same-moment pairs on the console (`cs3-shots`, `-mrb-crowd-ab 15 -mrb-crowd-ab-b -mrb-crowd-shadows,game`: left `8:5` in a crowd (the build's default then), right the game's), the shadows back under the right feet in the right shots: `docs/img/crowds/22-crowd-shadows.jpg`, `docs/img/crowds/55-crowd-shadows.jpg`.

**Switching.** Vita3K (instance 36), 150 s each at difficulty 3: in 2-2 the shadows went and came back about once every 30 s as the crowd came and went (hidden at 8-14 characters on screen, back at 2-5); in 5-5 hidden throughout once the spectators gathered; in 1-1 shown except for 8 s with 8 enemies on screen. No flicker at the threshold (the 0.5-s and 2-s holds and the 8/5 gap).

**Console A/B** (build 7840628, `mrb-vita-20261129-0037-2b15b58a.vpk`, installed 00:37-00:50; difficulty 3, the bot, uncapped, no `-mrb-phases`/`-mrb-threads`; `-mrb-crowd-alt 10 -mrb-crowd-alt-b -mrb-crowd-shadows,game`):

| Level | `8:5` (shadows hidden in crowds) fps median (p10) | `game` | median of the neighbouring-window differences |
|---|--:|--:|--:|
| 2-2 opening, three replays (`cs1-22`) | 33.4 (19.1) | 28.4 (17.4) | +1.9 (range -13.8 to +18.4) |
| 5-5 until the Butcher fell (`cs2-55`) | 45.7 (37.5) | 45.6 (37.7) | +0.6 (range -8.4 to +8.4) |

- The gain is small: about 1-2 fps where the crowd is. The round-2 knock-out (`ko1`, +2.4 fps in 5-5) switched off every ShadowMaker renderer, the weapons' too, and ran with the phase timing on; without it 5-5 now runs at 45 fps, where the same 0.7 ms of render is worth less than at 37.
- No exception and no new crash dump in `cs1-22`, `cs2-55`, `cs3-shots`, nor in Vita3K (2-2, 5-5, 1-1). At the end the console was left with the game closed, args.txt empty and the lock released.

## Sweep of every scene on master's defaults (2026-11-29, console .151, hard difficulty): invalidated

**Invalidated by the registry fault** ("Empty registries after a level change", below): most of its rows ran with empty registries, so they are low by the fault, not by hard difficulty.
The rerun on the fixed build replaces it: "Sweep of every scene, again, on healthy registries", at the end.

Measurement only, no code change. Build `mrb-vita-20261129-0048-0a43de5b.vpk` (master b46de9e, with PR #17), installed 01:56:55-02:09:32. Uncapped (`-mrb-fps-lock off`), ARM 444 / GPU 222. `-mrb-sweep 75 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-load-trace`, the 2026-11-27 sweep's flags without `-mrb-phases -mrb-threads 5`, which cost about 4 ms a frame (crowds round 2, above). These are real frame rates. Every scene in build order, 1-45, in three runs: `sw1129-a` (1-15), `sw1129-b` (16-30) and `sw1129-c` (31-45).

**Difficulty: hard, not the 11-27 sweep's easy.** A sweep without `-mrb-difficulty` plays at the save's difficulty. The save on .151 held 1 (easy) on 11-27 and 3 (hard) now: the crowds agents' `-mrb-difficulty 3` runs were saved (read from `Savegame.nekro`, the int after the version string). Hard brings more and tougher enemies. The fight levels therefore don't compare directly with 11-27; the scenes without big fights do.

The columns (`work/perf/sw-1129/sweep.py`, from MRB_HB alone):
- fps: median (p10) of the 2-s beats from 4 s after the scene's start up to the sweep's end of it. The 11-27 column is recomputed the same way from `sw1127-a/-b`, which had `-mrb-phases -mrb-threads 5`.
- missed vsyncs: 1 - frames / (60 x play time).
- worst frame: the largest frame in those beats, then the median beat's largest.
- load: MRB_SWEEP load_ms.

A scene marked "into" is one the game leaves for the next by itself within the 75 s (a short beat count).

| Scene | 2026-11-27 (easy) | **now (hard)** fps (p10) | missed vsyncs | worst frame ms (median beat) | load s |
|---|--:|--:|--:|--:|--:|
| Tutorial (into Level 0-1) | 59.9 (59.7) | **59.9** (59.9) | 7% | 3743 (22) | 25.7 |
| Level 0-1 | 59.9 (34.8) | **31.4** (21.6) | 39% | 807 (60) | 6.5 |
| Level 1-Intro (into Level 1-1) | - | **56.0** (13.2) | 29% | 1700 (78) | 2.2 |
| Level 1-1 | 59.4 (50.0) | **43.8** (29.4) | 28% | 949 (53) | 7.3 |
| Level 1-2 | - | **17.5** (12.9) | 68% | 197 (83) | 8.3 |
| Level 1-3 | - | **29.9** (19.6) | 50% | 128 (65) | 7.0 |
| Level 2-1 | 59.8 (59.4) | **46.0** (27.3) | 31% | 70 (38) | 9.3 |
| Level 2-2 | 22.8 (17.5) | **14.1** (13.3) | 76% | 191 (83) | 9.4 |
| Level 2-3 | - | **20.6** (18.9) | 63% | 137 (65) | 6.5 |
| Level 3-1 | 40.5 (36.2) | **40.9** (36.5) | 32% | 140 (42) | 10.1 |
| Level 3-2 | 53.5 (52.9) | **32.8** (24.1) | 45% | 164 (55) | 7.6 |
| Level 3-3 | - | **23.3** (18.5) | 61% | 100 (69) | 8.4 |
| Level 3-4 | - | **38.9** (23.9) | 36% | 66 (54) | 8.4 |
| Level 4-1 | - | **26.5** (18.1) | 55% | 88 (66) | 6.2 |
| Level 4-2 | - | **31.7** (19.6) | 46% | 86 (63) | 8.4 |
| Level 4-3 | 59.5 (58.6) | **59.9** (59.0) | 1% | 39 (26) | 28.4 |
| Level 4-4 | - | **28.2** (19.3) | 45% | 72 (53) | 7.8 |
| Level 5-1 | - | **59.9** (59.8) | 0% | 43 (25) | 4.7 |
| Level 5-2 | 45.3 (43.5) | **59.9** (56.0) | 2% | 33 (26) | 9.2 |
| Level 5-3 (into Level 5-4) | - | **30.0** (29.5) | 51% | 1710 (41) | 8.4 |
| Level 5-4 | - | **30.0** (22.4) | 41% | 954 (65) | 7.8 |
| Level 5-5 | 27.7 (25.5) | **14.8** (12.8) | 61% | 191 (88) | 7.9 |
| Level 6-1 | 55.6 (52.2) | **31.9** (25.0) | 46% | 82 (62) | 10.4 |
| Level 6-2 | - | **24.4** (19.2) | 58% | 134 (51) | 9.8 |
| Level 6-3 | - | **30.0** (19.9) | 50% | 198 (66) | 7.3 |
| Level 7-1 | 59.5 (57.8) | **43.0** (21.9) | 31% | 95 (56) | 7.5 |
| Level 7-2 (into Level 7-3) | - | **22.2** (1.7) | 65% | 6338 (371) | 4.1 |
| Level 7-3 | - | **19.0** (13.9) | 68% | 1051 (82) | 9.5 |
| Level 7-4 (into Level 8-1) | - | **59.9** (1.9) | 27% | 6353 (30) | 3.1 |
| Level 8-1 | 45.5 (44.1) | **18.2** (14.5) | 68% | 1391 (83) | 11.2 |
| Level 8-2 | - | **59.9** (56.1) | 3% | 62 (37) | 29.3 |
| Level 8-3 | - | **54.9** (28.3) | 22% | 160 (37) | 7.7 |
| Level 8-4 | - | **59.9** (54.3) | 2% | 56 (26) | 10.3 |
| Level 8-5 | 37.9 (34.1) | **58.4** (52.8) | 5% | 61 (29) | 10.2 |
| Level 8-6 (into Menu) | - | **59.9** (58.4) | 8% | 3200 (34) | 2.6 |
| Survival 0 | - | **41.1** (33.6) | 30% | 64 (44) | 7.6 |
| Survival 1 | - | **39.8** (24.1) | 35% | 85 (63) | 8.3 |
| Survival 2 | - | **28.9** (20.1) | 51% | 76 (65) | 8.2 |
| Survival 3 | - | **42.9** (36.9) | 31% | 54 (37) | 7.1 |
| Survival 4 | - | **20.5** (17.5) | 65% | 97 (68) | 9.4 |
| Survival 5 | - | **49.2** (39.7) | 19% | 73 (56) | 8.4 |
| Survival 6 | - | **19.8** (15.4) | 63% | 140 (75) | 8.0 |
| Survival 7 | - | **34.1** (18.2) | 41% | 88 (61) | 6.8 |
| Survival 8 | - | **27.9** (17.2) | 48% | 89 (70) | 7.4 |
| Survival 9 | - | **49.7** (36.8) | 19% | 69 (52) | 6.3 |

- **No fight, no change.** 4-3, 5-1, 5-2, 8-2, 8-4, 8-5 and 8-6 hold 58-60 fps on hard. 5-2 went from 45.3 to 59.9 (list8 work) and 8-5 from 37.9 to 58.4 (`-mrb-lit-far`). 3-1 stays at 40.9 against 40.5: its snow is GPU work and doesn't care about the difficulty.
- **The fight levels fell** on hard, against easy: 0-1 59.9 -> 31.4, 1-1 59.4 -> 43.8, 2-1 59.8 -> 46.0, 6-1 55.6 -> 31.9, 5-5 27.7 -> 14.8, 2-2 22.8 -> 14.1. The bot plays 1-1 the same way (MRB_AUTOPLAY positions), and its fights run at 25-40 fps against 45-58 before. The 11-27 sweep found that the dips in fights are CPU, the cost per character.
- **Exceptions, new since 11-27.** NullReferenceExceptions, with no stack trace in the console's log:
  - in play: about 30-40 a second in 7-3 (about 2600 in its 75 s) and about 2300 in 8-1;
  - on the way back to the menu: about 1250;
  - otherwise: 12-63 per scene, most of them during its load.
  The 11-27 sweep had none, and neither did `s8-73-door-a/-b` in 7-3 on hard (2026-11-28 21:11, a base from before PR #17). So they came with master after 95dc399. In 7-3 and 8-1 they may cost frame time of their own.
  - **Each visit, then gone.** They come with each visit to 7-3 (1221 entered from 7-2 by the game, 1407 loaded from the menu by the sweep) and to 8-1 (878 from 7-4, 1437 from the menu), and stop in the menu (2).
  - **Not in Vita3K.** The playtest build (master ede51ff, `mrb-vita-20261129-0319-a5c57f70.vpk`) had none in Vita3K (instance 37, `-mrb-sweep 70 -mrb-sweep-list 7-3,8-1 -mrb-difficulty 3`, full install). So the trigger needs the console, or something in the console's run. Traced since: "Empty registries after a level change" below. The sweep had left 5-3 for 5-4 by itself and then loaded the menu, and Vita3K breaks the same way on that path.
- **Loads.** 7-2, 7-4, 8-6 and 1-Intro are short passages into the next level: their worst frames (3-6 s) are that load, and their medians aren't play. The longest loads are 25-29 s: the Tutorial, 4-3 and 8-2.

**Under 55 fps, slowest first.** The limit is **a guess from the sweep's numbers alone**: no phases were taken here, only the earlier profiled runs named.

| Scene | fps | likely limit (guess) |
|---|--:|---|
| 2-2 | 14.1 | CPU: the opening crowd's fixed steps and characters (crowds rounds 1-2) |
| 5-5 | 14.8 | CPU: 35 characters (crowds rounds 1-2) |
| 1-2 | 17.5 | CPU: fights on hard (not profiled) |
| 8-1 | 18.2 | CPU: list8 waits (11-27) and the exception storm |
| 7-3 | 19.0 | CPU in the arena fights, the exception storm; the background fill is 2-3 fps of it (GPU) |
| Survival 6, 4 | 19.8, 20.5 | CPU: survival waves on hard |
| 2-3, 3-3, 6-2, 4-1 | 20.6-26.5 | CPU: fights (not profiled) |
| Survival 8, 2 | 27.9, 28.9 | CPU: waves |
| 4-4, 1-3, 5-3, 5-4, 6-3 | 28.2-30.0 | CPU: fights (frames between 16.7 and 33 ms show as 30 under vsync) |
| 0-1 | 31.4 | CPU: the prologue fight (59.9 on easy) |
| 4-2, 6-1 | 31.7, 31.9 | CPU: fights |
| 3-2 | 32.8 | GPU: snow (about 5 ms, 11-27) plus fights |
| Survival 7 | 34.1 | CPU: waves |
| 3-4 | 38.9 | CPU: fights |
| Survival 1 | 39.8 | CPU: waves |
| 3-1 | 40.9 | GPU: snow (11-27: 56 fps with the snow hidden) |
| Survival 0, 3 | 41.1, 42.9 | CPU: waves |
| 7-1, 1-1, 2-1 | 43.0-46.0 | CPU: fights (60 between them) |
| Survival 5, 9 | 49.2, 49.7 | CPU: waves |
| 8-3 | 54.9 | CPU: one fight (p10 28.3) |

- **Next.**
  - Run the same sweep at `-mrb-difficulty 1`, so it compares with 11-27.
  - Do a profiled pass (`-mrb-phases -mrb-threads 5`) of the slowest ten, to replace the guesses.
  - ~~Find where the NullReferenceExceptions come from.~~ Done: "Empty registries after a level change" below. **Most of this sweep ran with empty registries**: in `sw1129-a` from Level 0-1 on (the Tutorial leads into it), in `sw1129-b` from 5-4 on (5-3 leads into it), in `sw1129-c` from Survival 0 on (8-6 leads into the menu). Only the Tutorial, 4-3 to 5-3 and 8-2 to 8-6 ran healthy. The other rows are low by the fault, so they don't show what hard difficulty costs. The sweep needs a rerun on the fixed build.
- **Runs.** `work/perf/runs/sw1129-a`, `-b`, `-c`; scripts in `work/perf/sw-1129/`. No crash. Afterwards the console got the playtest build (master ede51ff), with args.txt empty and the game closed.

## The syringe's light and pulse (2026-11-29, console .151)

The user's playtest (build `mrb-vita-20261129-0319-a5c57f70`, master ede51ff) found that healing drops the frame rate a lot.
**The cause: a stall of a quarter of a second at each heal.** The visible effects cost little.
Fix: `-mrb-gpu-keep-rt` (PerfGpuKeepRt.cs) removes the stall, and `-mrb-gpu-heal` (PerfGpuHeal.cs, rewriter `HookHealPulse`) trims what is left. Both are on by default on the PS Vita.

**What a heal does** (Player.LaunchInject to EndInject, about 0.55 s for Serguei's heal; a sampling does the same for as long as it drains):
- **The light.** The player's `ActionPoint/Light` is switched on, tinted by the syringe: a point light of intensity 8, range 1, culling mask everything.
  - Under onepass, a lit sprite with a point light among its first four draws the per-pixel lighting over its whole area: 39 cycles a pixel against about 5.
  - Measured with `-mrb-heal-test`'s `reach`: the light's sphere touches 1.0-1.6 screens of background sprites in Level 1-2 that no other light reaches. In 2-2, 5-2, 7-3 and 8-1 other lights already reach them (`new_fill` 0-0.15).
- **The pulse.** `CameraZoom.Pulse(player)` at the injection: a zoom with SunshaftEffect (5 passes at half size), Blur, FisheyeEffect and, where a scene has it, LoFiPalette, for about 0.22 s.
  - The sun shafts turn on the camera's depth texture, and nothing turns it off (`-mrb-gpu-depth game`). So every frame after the first heal of a scene renders one.
- **Nothing else.** No particles, no change of time scale, no shader swap.

**Where the time went** (build `mrb-vita-20261129-0638-aed6cdf0`; `-mrb-heal-test 8`: every 8 s player 1 heals by the game's own LaunchInject, logging the frames of each phase; median per heal, bot, uncapped):

| Level 1-1, the pulse's frames | frames | mean ms | worst ms |
|---|--:|--:|--:|
| the game's pulse (`-mrb-gpu-heal game`) | 5 | 90 | 282 |
| without sun shafts (`lite`) | 10 | 39 | 237 |
| `lite`, Blur kept off (`-mrb-disable-fx Blur`) | 10 | 28 | 154 |
| `lite`, Fisheye kept off | 10 | 30 | 158 |
| `lite`, both kept off | 13 | 16.8 | 21 |

- **The stall.** The light's phase runs at 16.7 ms in 1-1 either way. The stall is the image effects' render textures.
  - With `-mrb-gpu-bcg auto` (the default), the camera has no image effect between bursts and draws straight to the screen.
  - A burst makes it render into a temporary texture, and each effect after the first needs one more. Unity's pool frees them a few frames after the burst.
  - So every burst created them again, which costs about 150 ms for the first and 80 ms for the next on the console (CDRAM is full: 0-2 MB free).
  - The same goes for every other burst: explosions and mortars (`Pulse(null)`), each fatality's Blur, a death's Grayscale, Berserk.
- **The light** costs little on the console: in 1-2, `lite` against `shafts` (the light on every layer) gives 17.0 against 21.4 ms during the light (`heal-ab2`).

**The switches** (`-mrb-gpu-*`, live through lights.txt like the others):
- `-mrb-gpu-keep-rt on|game` (PS Vita default on).
  - Every frame, each render texture descriptor seen in use is taken from Unity's pool and given back. That counts as a use, so the textures stay; nothing is drawn.
  - **Learning.** Every frame it checks which image effects the main camera has enabled.
    - When that set changes to one not learned yet, it reads the temporary textures on the set's next two frames, from `Resources.FindObjectsOfTypeAll<RenderTexture>()` (names `ImageEffects Temp` and `TempBuffer`). The set counts as learned at the first read, so a set that lasts one frame is read only once.
    - A set that is always on costs those two reads once: BrightnessContrastGamma with GAMMA off 100, or AnalogTV with the CRT option. The pulse on top of it is a set of its own, learned at its first burst.
    - Reading stops at 6 descriptors or 32 sets. Each read logs its time: 0.4-13 ms on the PC and in Vita3K, 9-25 ms on the console (two reads per new set, so two to six a run).
    - The first burst of each new set still creates its textures.
  - **Resolution changes.** When the camera's render size changes (`-mrb-gpu-res`, live or not), it lets go of everything and learns again. It doesn't relearn the descriptors it just let go, which the pool still holds for a few frames.
    - Checked in Vita3K: native, then 0.75 (720x405 learned), then native (960x540 learned, no stale 720x405).
  - **Only in a running level.** It takes and gives back the textures only from 1 s after a level's play began (`PerfFind.LevelEpoch`, at `GameManager.InitStart`), while that scene stays active. A checkpoint restart in the same scene keeps them.
    - In the Menu and during loads it lets go (`MRB_GPU keep-rt let go`), so the pool frees them.
  - **Loads.** A level load empties Unity's pool anyway, and `GetTemporary` then hands back textures with no memory until they are first drawn into, which would be the next burst.
    - So when holding starts in the next level, each kept texture whose memory is gone is made again (`RenderTexture.Create`): 0.3-0.8 ms for two to four (`MRB_GPU keep-rt made`).
    - Without that (build `0950-5d5cff62`), the first heal after a load still stalled: 211 ms in 8-1 reached from 1-1 (`heal-m-on`).
    - Build `1029-96b994ae` made them again in the Loading scene, which held about 15 MB through the load's low point and the Menu. Build `1125-f1360bdf` waits for the level.
  - **Memory.** At most 6 descriptors and 12 MB by its own count: the format's bytes per pixel (4 for ARGB32), plus 4 for a 24-bit depth buffer.
    - The console learns five: 960x540 with depth 24, 960x540 twice, 480x270 (the sun shafts, under `game`) and 240x135 (Blur). That counts 8.5 MB; under `lite` it is four, 8.0 MB.
    - **The console's render targets take more than that count.** Once they are learned, free main memory reads about 15 MB lower and free CDRAM 2 MB lower: in 1-1 165 MB with it against 179 MB without, in 8-1 140 against 155 (`heal-m-on`/`heal-m-off`).
    - **They are held only while a level runs.** Loads and the Menu get the memory back. Build `1125-f1360bdf`, the same hold, keep-rt on against off (`heal-m-on3`/`heal-m-off3`):
      - the end of the 8-1 load, its low point: 156.0 against 156.0 MB free main, CDRAM 0 both;
      - the Menu's: 178 against 179 MB;
      - in 8-1's play, the lowest heartbeat: 140 against 140 MB (without it, each burst takes the memory for its frames).
    - Build `1029-96b994ae`, which held them through loads, read 140 against 155 MB at the end of the same load.
- `-mrb-gpu-heal game|light|shafts|lite|off` (PS Vita default `lite`).
  - `light`: the light reaches only `-mrb-gpu-heal-layers` (default `Body`; `!Background` means every layer but Background). It is set on each player's light as its culling mask, and the game's own mask comes back with `game`.
  - `shafts`: a player's pulse runs without its player, like the game's own pulse for explosions: no sun shafts and no depth texture after it. Zoom, blur, fisheye and palette stay.
    - This takes in the Moscow Mule fatality (`Character.Fatality`: `Pulse(player, hard: true)` with that syringe), the game's biggest sun-shaft moment. It loses its rays too.
    - Keeping them there would bring back the depth texture for the rest of the level. Turning it off again after that pulse is what `-mrb-gpu-depth auto` does, which is still unchecked on the console after a suspected use-after-free (docs/loading.md, "Texture lifetimes"). So `lite` drops them there as well.
    - Nekro's ending (8-5/8-6) turns its sun shafts on without `Pulse` and keeps them.
  - `lite`: both. `off`: no light at all, for measuring.
  - Under `game` the hook costs one static read per pulse.

**On the console**, first round (build `mrb-vita-20261129-0754-706c3493`, installed 07:59-08:12; each heal's pulse frames, the first heal of each run left out).
In this build keep-rt read the textures in every frame with an effect on, and the heal test listed them at the pulse's peak; both searches fell inside the measured pulse frames:

| Level | setting | mean ms | worst ms |
|---|---|--:|--:|
| 1-1 | `game` heal, keep-rt off (as the playtest build) | 90 | 285 |
| 1-1 | `lite`, keep-rt off | 40 | 239 |
| 1-1 | `game` heal, keep-rt on | 41 | 45-51 |
| 1-1 | **`lite`, keep-rt on (default)** | **36** | **36-45** |
| 7-3 | `game` heal, keep-rt on | 66 | 88-122 |
| 7-3 | **`lite`, keep-rt on** | **45** | **41-57** |
| 1-2 | `game` heal, keep-rt on | 55 | 61-63 |
| 1-2 | **`lite`, keep-rt on** | **45** | **43-54** |

**On the console, after the review** (master with #23; keep-rt learning per set, two reads; the textures made again after loads; levels loaded from the menu):

| Level | setting | build | mean ms | worst ms |
|---|---|---|--:|--:|
| 1-1 | **`lite`, keep-rt on (default)** | `0950-5d5cff62` (`heal-s1`) | **18.9** | **29-36** |
| 1-1 | **`lite`, keep-rt on (default)** | `1029-96b994ae` (`heal-s3`) | **18.7** | **25-37** |
| 1-1 | `game` heal, keep-rt on | `0950` / `1029` | 49 / 44 | 40-71 / 40-50 |
| 7-3 | **`lite`, keep-rt on** | `0950` (`heal-s2`) | 33 | 37-56 |
| 7-3 | `game` heal, keep-rt on | `0950` | 63 | 92-119 |
| 8-1, the first heal after the load from 1-1 | `lite`, keep-rt on | `0950` / `1029` / **`1125`** | 56 / 24.5 / **29.0** | 211 / 36 / **35** |
| 8-1, the first heal after the load from 1-1 | `lite`, keep-rt off | `1125` (`heal-m-off3`) | 62.3 | 275 |
| 8-1, the heals after | **`lite`, keep-rt on** | `1125` | **29** | **36-39** |
| 1-1 | `lite`, keep-rt off (`-mrb-gpu-keep-rt game`) | `0950` (`heal-m-off`) | 35 | 213-229 |

- **A heal now costs 10-12 frames of about 19 ms in 1-1,** against one frame of 240-300 ms. In 7-3, whose frames are already about 26-30 ms, it is 8 frames of about 33 ms.
- **What is left** is the effects' own passes (Blur, Fisheye and the camera's copy) and, under `game`, the sun shafts.
- **Learning still costs one stall per set.** The first burst after boot is still 204-234 ms while keep-rt learns, and so is the first burst of each new set of effects (`game`'s pulse with sun shafts: 113-134 ms).
- **No problems.** No exception and no new crash dump in `heal-ab1`-`4`, `heal-fx-*`, `heal-k1`-`4`, `heal-s1`-`3` or `heal-m-*`.

**Look.** Same-moment pairs in Vita3K: left `game`, right `lite`.
- `docs/img/heal/12-light-game-vs-lite.jpg`: the green glow at the syringe stays on the characters. A faint halo on the floor behind is lost; 0.04-0.29% of the pixels differ by more than 16 levels.
- `docs/img/heal/12-pulse-game-vs-lite.jpg`: the sun shafts' soft glow around the hand is gone; 0.8-1.1% of the pixels differ.
- The PC copy gives the same: 0.04-0.12% during the light, 0.2-1.9% at the pulse's peak (`work/healpc/cmp/`).

**Tools.**
- `-mrb-heal-test <s>` (`-mrb-heal-test-b <mode>` for every second heal, `-mrb-heal-hold <s>` for same-moment pictures) logs `MRB_HEAL n= mode= before= light= pulse= after= pulse_at_s= light_on_s= reach= reach_fill= new_fill= fx= rts= depth=`.
- In Vita3K the holds are photographed from outside (`work/healpc/scripts/v3k-holds.sh`; a retitled VPK, MRBE00001, so other sessions' MRBV00001 install stays).
- **Runs.** `work/perf/runs/heal-ab1`-`4`, `heal-fx-none`, `heal-fx-noblur`, `heal-fx-nofish`, `heal-k1`-`4`, `heal-s1`-`3`, `heal-m-on`, `heal-m-off`, `heal-m-on2`, `heal-m-on3`, `heal-m-off3`; installs logged in `work/healpc/console*.log`.
- **Vita3K** (MRBE00001, instance 35):
  - `heal-r4`/`heal-r5`: `-mrb-gpu-res 0.75` and back, live.
  - `heal-sw7`: a sweep 1-1 -> 1-2 on `1029`, the textures made again in the Loading scene.
  - `heal-sw8`: the same on `1125`. They are let go when the Loading scene starts and made again 1 s after 1-2's start; heals there run at 16.6-19.7 ms.

## Empty registries after a level change (2026-11-29, console .151)

The user's playtest (build `mrb-vita-20261129-0319-a5c57f70.vpk`, master ede51ff) dropped from 60 to about 48 fps after a death and stayed there.
The cause was the registries that replaced the searches of the scene (PerfFind, PerfSpawn.cs, "Searches of the scene" above): after some loads they stayed empty for the rest of the session.
The same fault made the 11-29 sweep's NullReferenceException storms in 7-3 and 8-1.

**What the playtest left on the console** (the running game, pulled before it was closed: `work/respawn/console-playtest*`):
- Level 3-2, reached from 3-1 by walking on. The player died at 411 s, and the checkpoint reload (GameManager.ReloadLevel) ran.
- 16 NullReferenceExceptions without a message during the reload (412-417 s), then none.
- From then on PerfUi logged `Level 3-2: 0 UI animators active, 0 paused as hidden`, against 13-14 active and 5 paused before the death. The HUD canvases were no longer drawn as overlay.
- PerfGpu no longer logged `bcg off`, and its probe showed the neutral BrightnessContrastGamma pass running (`fx=Main_Camera:BrightnessContrastGamma`).
- PerfLights listed `lights=0`.
- The scene stood still for 25 minutes at 44-48 fps. It was CPU-bound: the ARM moved live from 444 to 333 MHz (perf.txt) took it to 36 fps.

**Why.**
- `PerfFind.SceneComponents` keeps the roots of the objects kept over loads, so that their inactive children are found too.
- After a level that the game leaves for the next one by itself (3-1 into 3-2, 5-3 into 5-4), two of those roots are `Player1` and `AllyOld`, the ally that GameManager carries into the next level (renamed AllyOld, DontDestroyOnLoad).
- The next load (the death's reload in the playtest, the way back to the menu in the sweep) destroys them. On the PS Vita player their Transforms' instance id then reads 0.
- `UnityEngine.Object` hashes by its instance id, so the `HashSet<Transform>` holding the roots looked in the wrong bucket and never removed them. MonoPSP2's `RemoveWhere` calls `Remove`, which hashes again.
- Every later collect called `GetComponentsInChildren` on the dead roots and threw a NullReferenceException with no message. Every collect of every type then failed for the rest of the session.
- PerfFind sets its scene signature before it collects, so a registry that threw stayed empty until the next scene change, where it threw again.
- The first version of the fix (below, builds f0b2501b and 7f963154) read this as roots that aren't `== null` but throw. The review of PR #23 found the hash. Build 9ae36ffc's log shows what really happens: `MRB_SCANS removed a destroyed kept root: Player1 (-15950), id now 0` and `AllyOld (24572), id now 0`, both at the 5-4 → menu load, once each, then nothing.
- Every consumer lost its objects: PerfUi's Animators and Canvases, PerfScriptUi's CanvasGroups, PerfGpu's BrightnessContrastGamma and Renderers, and PerfLights' Lights.
- PerfLightList (list8 in 7-3 and 8-1) collects again every frame until a collect succeeds, so there the exception came every frame: the sweep's 30-40 a second.
- No plain reload does this. On the same build, three `-mrb-load-reload` reloads of 3-2 started from the menu stayed healthy at 59.9 fps (`rs1-32-reload`). In Vita3K, an idle 3-1 → 3-4 by `-mrb-scene-timeout` stayed healthy, and so did the bot's death and reload in 3-1.
- It takes a level the game leaves for the next one (3-1 into 3-2, 5-3 into 5-4), then another load: the death's reload in the playtest, the way back to the menu in the sweep.
- The 11-29 sweep's "not in Vita3K" only meant that its Vita3K check loaded 7-3 and 8-1 from the menu. In Vita3K, `-mrb-sweep 200 -mrb-sweep-list 5-3,1-1 -mrb-autoplay -mrb-god` breaks the playtest build every time at the 5-4 → menu load.

**The fix** (PerfSpawn.cs):
- The kept roots are compared by reference (`RuntimeHelpers.GetHashCode`), so a destroyed root leaves the set. A destroyed root whose id reads 0 is reported once (`MRB_SCANS removed a destroyed kept root`).
- A root whose id reads 0 is never called natively. That id is a managed field, never 0 for a live object. Such a root is not kept, and a kept root that turns that way, or whose `GetComponentsInChildren` throws, is dropped (`MRB_SCANS dropped ...`).
- A component whose GameObject can't be read is skipped.
- Each of these logs an `MRB_SCANS` line.
- A collect that throws anyway is tried again a second later, instead of leaving the registry empty for the scene.
- PerfLightList's own collect (it calls `SceneComponents` directly) gets the same 1-s retry, so nothing left there can throw every frame again.
- Nothing else changes: with healthy registries every consumer works as before.

**Counts in Vita3K** (Level 1-1 after the 5-3 → 5-4 → menu path, `-mrb-census -mrb-probe 10`):

| | old build, broken | fixed build | old build, 1-1 from the menu (healthy) |
|---|---|---|---|
| exceptions from the 5-4 → menu load on | 12-16 per load, every load | 0 | 0 |
| PerfUi | `0 UI animators active, 0 paused` | `12 UI animators active, 5 paused as hidden, 5 more given a canvas` | the same |
| Animators playing (census) | 18-20 | 12-13 | 14-15 |
| main camera's image effects (probe) | BrightnessContrastGamma | none | none |
| log | | `MRB_SCANS dropped a kept root that can no longer be read: id 0` while collecting in Loading | |

**Look.** Vita3K, the same moment of 1-1 (3.5 s after its start), healthy, fixed and broken from left to right: `docs/img/respawn/11-healthy-fixed-broken.jpg`. Fixed against healthy, 0.25% of the pixels differ, all on the idle player's animation frame. The fix brings back the defaults' picture, which is the game's.

**Console, before and after** (the same path: `-mrb-sweep 75 -mrb-sweep-list 5-3,7-3,8-1,3-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-fps-lock off`, so 5-3 leads into 5-4 and every later scene comes after the break; hard difficulty from the save; fps median (p10) of the 2-s beats, from `perf.py report`):

| Scene | broken (`rs2-fix-sweep`, which ran on another agent's master-based build: master's bug) | **fixed** (`rs3-fix-sweep`, build `mrb-vita-20261129-0735-7f963154.vpk`) | 11-29 sweep (broken) |
|---|--:|--:|--:|
| 5-4, entered from 5-3 (before the break) | 59.9 (32.0) | 59.9 (58.0) | 30.0 (but loaded from the menu after the break) |
| 7-3 | 19.0 (17.1) | **44.0** (31.5) | 19.0 |
| 8-1 | 18.3 (15.3) | **46.0** (43.3) | 18.2 |
| 3-2 | 30.1 (20.3) | **59.9** (56.3) | 32.8 |
| exceptions in the run | 290 | **0** | thousands |

- In the fixed run (build 7f963154) the registries recovered, but the stale root wasn't really removed: the set hashed it by its id, which had changed to 0. `dropped a kept root ... id 0` repeats at the next five collects of the 5-4 → menu load (`rs3-fix-sweep/pull/log.txt`). The lines stop with the log cap (10) not reached, so by then the wrapper read as null and the null test removed it. Each of those collects called `GetComponentsInChildren` on the dead wrapper and caught the throw. That could have crashed once the memory was reused. Fixed after review (reference comparer, the id-0 test first; Vita3K check below).
- 7-3 and 8-1 are back where the registries work had left them (43.3 and 46.4 in `s4-sweep`, 2026-11-28). 3-2 holds 60.
- The playtest's 3-2 after the death (44-48 fps standing still, broken) and the reload test on the same build (59.9, healthy) agree with this.
- The bot's fights differ between runs, so the rows compare like for like only roughly. The scale of the difference (+25 fps in 7-3 and 8-1) is far outside that.

**Which sweep rows were broken.** Every scene after a level the game leaves for the next one by itself:
- `sw1129-a`: from Level 0-1 on (the Tutorial leads into it);
- `sw1129-b`: from 5-4 on;
- `sw1129-c`: from Survival 0 on (8-6 leads into the menu).

So the 11-29 sweep's "fight levels fell on hard" is mostly this fault. It needs a rerun on the fixed build.

**Runs and installs.**
- Console, the playtest's state: `work/respawn/console-playtest`, `console-playtest-2` (pulled with the game running, then closed). The live A/Bs went through `work/respawn/live.py` (perf.txt and lights.txt switches, vitacompanion's fps).
- Console runs: `rs1-32-reload` (playtest build), `rs2-fix-sweep` (another agent's build, see above), `rs3-fix-sweep`.
- Installs on .151:
  - `mrb-vita-20261129-0629-f0b2501b.vpk` 06:34:27-06:46:58 (overwritten by another agent's install before its test ran);
  - `mrb-vita-20261129-0735-7f963154.vpk` 07:35:46-07:48:22, then `rs3-fix-sweep` in the same lock hold.
- Vita3K: instances 33 and 34. The playtest build is retitled MRBR00001, the fix MRBR00002 (`work/respawn/retitle.py`). Runs and screenshots are in `/opt/vita3k/out/rs-*` on green and in `work/respawn/shots`.
- After the review:
  - build `mrb-vita-20261129-0851-fdfd0608.vpk` (reference comparer, id-0 test) was installed 08:51:49-09:04:26, and `rs4-fix4-32` (5-3 into 5-4, then 3-2 from the menu) ran in the same lock hold: 3-2 59.9 fps (p10 57.0), 0 exceptions, no MRB_SCANS line (the destroyed roots went quietly through the null test);
  - in Vita3K, build `mrb-vita-20261129-0918-9ae36ffc.vpk` (the same, plus the report line) logs the two removals above, once each. After the 5-4 → menu load it has 0 exceptions, `12 UI animators active, 5 paused as hidden, 5 more given a canvas` in 1-1, and no image effect on the main camera.
- At the end the console was left with the game closed and args.txt empty.

## Sweep of every scene, again, on healthy registries (2026-11-29 afternoon, console .151, hard difficulty)

Measurement only, no code change.
This repeats the morning's sweep (above, invalidated) on a build with the registry fix ("Empty registries after a level change"), so every scene runs with working registries.

- **Build.** `mrb-vita-20261129-1209-92c4836f.vpk`, master b85feb4 (with #22 and #23), installed 12:09:47-12:20:31.
- **Flags.** The morning's, plus an explicit difficulty: `-mrb-sweep 75 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-fps-lock off -mrb-load-trace -mrb-difficulty 3`. No `-mrb-phases`, no `-mrb-threads`. ARM 444 / GPU 222.
- **Runs.** The scenes in build order, 1-45: `sw1129b-a` (1-15) and `sw1129b-b` (16-30) in the install's lock hold, then `sw1129b-c` (31-45).
- **Which build ran.** The console's install record (`work/vita/synced-MRBV00001.json`) was last written at 12:20:30, by this install. `which_build.py` can't tell this build from `1125-f1360bdf`: their global-metadata.dat is the same.
- **Columns.** The same as the morning's (`work/perf/sw-1129/sweep.py`): fps median (p10) of the 2-s beats from 4 s after the start, missed vsyncs, worst frame (median beat's), load.
- **Easy pass.** `sw1129b-e1` repeats the scenes under 55 fps (all but 7-2, a short passage) at `-mrb-difficulty 1`.
- **Survival ignores the difficulty.** `Survival.Start` sets `Toolbox.difficulty = 2`, so every Survival row is at normal, in this sweep and the morning's. The easy pass's Survival rows are repeats at the same setting.

| Scene | 11-27 (easy) | 11-29 morning (hard; † empty registries) | **now, hard** fps (p10) | missed vsyncs | worst frame ms (median beat) | load s | now, easy |
|---|--:|--:|--:|--:|--:|--:|--:|
| Tutorial (into 0-1) | 59.9 | 59.9 | **59.9** (59.8) | 7% | 2797 (24) | 25.9 | |
| Level 0-1 | 59.9 | 31.4 † | **59.9** (59.9) | 4% | 1394 (22) | 6.4 | |
| Level 1-Intro (into 1-1) | - | 56.0 † | **58.0** (13.2) | 28% | 1678 (61) | 2.2 | |
| Level 1-1 | 59.4 | 43.8 † | **59.9** (57.4) | 3% | 1376 (24) | 7.0 | |
| Level 1-2 | - | 17.5 † | **59.0** (42.8) | 10% | 85 (30) | 8.5 | |
| Level 1-3 | - | 29.9 † | **59.9** (57.5) | 1% | 75 (26) | 6.7 | |
| Level 2-1 | 59.8 | 46.0 † | **59.9** (59.9) | 0% | 52 (19) | 9.1 | |
| Level 2-2 | 22.8 | 14.1 † | **48.8** (19.3) | 24% | 78 (38) | 8.9 | 40.8 (21.7) |
| Level 2-3 | - | 20.6 † | **43.9** (40.6) | 25% | 106 (37) | 6.3 | 44.9 (42.5) |
| Level 3-1 | 40.5 | 40.9 † | **59.9** (56.6) | 2% | 73 (24) | 9.9 | |
| Level 3-2 | 53.5 | 32.8 † | **59.9** (59.9) | 0% | 38 (19) | 7.5 | |
| Level 3-3 | - | 23.3 † | **55.5** (51.4) | 7% | 67 (37) | 8.2 | |
| Level 3-4 | - | 38.9 † | **59.9** (59.9) | 0% | 32 (20) | 8.1 | |
| Level 4-1 | - | 26.5 † | **46.5** (44.2) | 18% | 52 (38) | 6.0 | 46.0 (44.5) |
| Level 4-2 | - | 31.7 † | **59.9** (59.9) | 0% | 44 (21) | 8.2 | |
| Level 4-3 | 59.5 | 59.9 | **59.9** (59.5) | 0% | 39 (27) | 29.6 | |
| Level 4-4 | - | 28.2 | **45.0** (31.4) | 26% | 93 (39) | 7.7 | 29.4 (20.9) |
| Level 5-1 | - | 59.9 | **59.9** (59.8) | 0% | 48 (28) | 4.7 | |
| Level 5-2 | 45.3 | 59.9 | **59.9** (55.5) | 3% | 42 (28) | 9.0 | |
| Level 5-3 (into 5-4) | - | 30.0 | **30.0** (29.5) | 52% | 2356 (40) | 8.6 | 30.2 (4.0) |
| Level 5-4 | - | 30.0 † | **59.9** (59.4) | 3% | 1092 (24) | 7.7 | |
| Level 5-5 | 27.7 | 14.8 † | **38.0** (31.7) | 32% | 188 (44) | 7.7 | 40.9 (34.1) |
| Level 6-1 | 55.6 | 31.9 † | **56.0** (53.5) | 7% | 71 (37) | 10.2 | |
| Level 6-2 | - | 24.4 † | **52.9** (30.4) | 19% | 67 (38) | 9.6 | 55.0 (31.6) |
| Level 6-3 | - | 30.0 † | **58.0** (27.8) | 17% | 143 (36) | 7.3 | |
| Level 7-1 | 59.5 | 43.0 † | **59.9** (55.4) | 3% | 64 (29) | 7.4 | |
| Level 7-2 (into 7-3) | - | 22.2 † | **33.4** (0.2) | 47% | 4415 (812) | 4.0 | |
| Level 7-3 | - | 19.0 † | **43.6** (42.5) | 28% | 1063 (37) | 9.1 | 40.8 (38.2) |
| Level 7-4 (into 8-1) | - | 59.9 † | **59.9** (2.5) | 31% | 4343 (22) | 3.0 | |
| Level 8-1 | 45.5 | 18.2 † | **43.6** (42.5) | 27% | 1258 (38) | 10.8 | 48.5 (45.5) |
| Level 8-2 | - | 59.9 | **59.4** (53.4) | 3% | 361 (35) | 29.8 | |
| Level 8-3 | - | 54.9 | **40.4** (14.0) | 40% | 186 (46) | 7.6 | 48.1 (34.0) |
| Level 8-4 | - | 59.9 | **59.9** (58.4) | 1% | 37 (27) | 10.1 | |
| Level 8-5 | 37.9 | 58.4 | **59.0** (53.3) | 4% | 58 (31) | 10.1 | |
| Level 8-6 (into Menu) | - | 59.9 | **59.9** (59.6) | 5% | 2175 (35) | 2.6 | |
| Survival 0 | - | 41.1 † | **59.9** (59.9) | 0% | 64 (21) | 6.9 | |
| Survival 1 | - | 39.8 † | **59.9** (58.6) | 1% | 368 (26) | 8.4 | |
| Survival 2 | - | 28.9 † | **54.0** (48.0) | 12% | 42 (36) | 8.1 | 55.9 (55.4), same difficulty |
| Survival 3 | - | 42.9 † | **56.0** (53.5) | 6% | 41 (36) | 7.3 | |
| Survival 4 | - | 20.5 † | **59.9** (59.9) | 0% | 51 (23) | 9.3 | |
| Survival 5 | - | 49.2 † | **59.9** (59.4) | 1% | 49 (27) | 8.1 | |
| Survival 6 | - | 19.8 † | **39.1** (38.5) | 28% | 56 (38) | 7.8 | 23.0 (16.8), same difficulty |
| Survival 7 | - | 34.1 † | **59.9** (59.2) | 1% | 44 (25) | 6.5 | |
| Survival 8 | - | 27.9 † | **59.9** (59.9) | 0% | 59 (25) | 7.2 | |
| Survival 9 | - | 49.7 † | **59.9** (59.9) | 0% | 46 (21) | 6.0 | |

The morning's 4-4 and 8-3 rows carry no † but differ by 15-17 fps. The bot's fights differ between runs, and the easy pass shows by how much (below).

**What the fault cost.** With working registries, 32 of the 45 scenes hold 55 fps or more on hard, against 10 in the morning.
- 0-1, 1-1, 1-2, 1-3, 2-1, 3-2, 3-4, 4-2, 7-1, Survival 0, 1, 4, 5, 7, 8 and 9 hold 59-60.
- 3-1 holds 59.9 as well, against 40.9 in the morning. Both builds have the snow work of 11-28, so the morning's 3-1 was the fault too.
- The scenes that ran healthy in the morning (the Tutorial, 4-3 to 5-3, 8-2, 8-4 to 8-6) agree within 1 fps, except 4-4 and 8-3 (the bot's fights, below).
- So the morning's "the fight levels fell on hard" was the fault. Hard costs fps only where crowds gather, in 2-2, 5-5 and 8-3.

**Registries after every transition.** `work/perf/sw-1129b/health.py` splits each log at MRB_START.
- In every level of every run, PerfUi found 12-16 UI animators (4 in the 1-Intro passage) (`N UI animators active, M paused as hidden`; never the fault's `0 active, 0 paused`).
- PerfGpu turned the neutral BrightnessContrastGamma off (`MRB_GPU bcg off`), and PerfLights found the scene's lights (2-94).
- That holds after the game's own transitions too: Tutorial → 0-1, 1-Intro → 1-1, 5-3 → 5-4, 7-2 → 7-3, 7-4 → 8-1, and 8-6 → Menu, each followed by another load.

**MRB_SCANS lines,** one at each stale kept root, once each, then nothing:

| Run | at | line |
|---|---|---|
| `sw1129b-a` | 144.6 s, in Level 0-1 (after the Tutorial → 0-1 → menu loads) | `removed a destroyed kept root: Player1 (-15948), id now 0 (collecting BrightnessContrastGamma in Level 0-1; 1 kept roots left)` |
| `sw1129b-b` | 517.2 s, 5-4 → menu | `Player1 (-42350)` and `AllyOld (68266)`, `collecting CanvasGroup in Loading` |
| `sw1129b-b` | 1163.7 s, 7-3 → menu | `Player1 (-91704)` |
| `sw1129b-b` | 1345.1 s, 8-1 → menu | `Player1 (-107540)` |
| `sw1129b-c` | 485.6 s, 8-6 → menu | `Player1 (-59586)`, `collecting BrightnessContrastGamma in Menu` |
| `sw1129b-e1` | 515.8 s, 5-4 → menu | `Player1 (-48460)` and `AllyOld (70928)` |

No `MRB_SCANS dropped ...` line, so no collect threw.

**Exceptions** (repeats counted from the log's `(the line above N more times)`):

| Run | morning (`sw1129-*`) | **now** |
|---|--:|--:|
| a (1-15) | 380 message-less + 59 null checks | **148 null checks** (0-1: 5; 4-1: 143) |
| b (16-30) | 6185 message-less | **0** |
| c (31-45) | 260 message-less + 1 null check | **1 null check** (Survival 7) |
| e1 (easy pass) | - | 144 null checks (4-1); 6 message-less (the end of 2-3) |

- **The fault's exceptions are gone.** It threw `NullReferenceException` with no message, every frame in 7-3 and 8-1. In b and c there are none.
- **"Null checks"** are IL2CPP's own (`NullReferenceException: A null value was found where an object instance was required.`), from game or port code. They come with the morning's sweep and with the 11-27 sweep (`sw1127-a`: 4 in 0-1), so they predate the registries.
  - **4-1:** a burst of 143-144 over 3 s, 5.4 s after the level starts, in the frame the bot takes player 1 (`MRB_AUTOPLAY leading Player1`). It happens in every run that visits 4-1: `sw1129b-a`, `sw1129b-e1`, and the morning's `sw1129-a` (51). Not traced; no stack in the console's log.
  - **0-1:** 5 at 128-131 s, just after the Tutorial leads into it; 4 in `sw1127-a` at the same point.
  - **Survival 7:** one.
- **The 6 message-less ones in the easy pass** come at 238.1-238.9 s. That is the sweep's end of 2-3, in the Boss2 fight (the bot's `controls=False`), as the sweep loads the menu. PerfUi had just counted 9 UI animators, and the next level was healthy, so this isn't the registry fault. They came once, and not in the hard run's 2-3.
- No new crash dump (newest still 2026-11-27 04:07).

**The easy pass: the bot's path matters more than the difficulty.**
- 2-2 (48.8 hard, 40.8 easy) and 4-4 (45.0, 29.4) ran slower on easy.
- Survival 6, at the same difficulty both times, gave 39.1 and 23.0.
- Only 8-1 (+4.9) and 8-3 (+7.7) rose clearly: 8-3 on easy had up to 15 enemies near the bot, against 32 on hard.
- One 75-s pass of the bot can move a fight scene by 15 fps. Scenes within 5 fps of each other below don't rank firmly.

**Under 55 fps on hard, slowest first.** Two kinds of evidence:
- **Enemies.** `work/perf/sw-1129b/crowd.py` sorts each scene's beats by the bot's enemy count (MRB_AUTOPLAY `targets=`, every 10 s). A scene at 60 with none near and slow in fights is limited by its fights. One slow with none near is limited by the scene.
- **Earlier profiles.** The 2026-11-27/28 profiled runs named, for the scenes they covered.

Nothing here was profiled (no `-mrb-phases`). perf.txt's CPU samples are single moments, and the main thread moves between cores, so they aren't used.

| # | Scene | morning | **now** | easy | fps, none near / 1-3 / 4+ | most enemies | likely limit |
|--:|---|--:|--:|--:|---|--:|---|
| 1 | 5-3 | 30.0 | **30.0** | 30.2 | 30.5 / 30.0 / - | 3 | **The scene, not the fight.** A flat 33 ms frame for the whole Delirium sequence: two 2-s beats at 49 fps, then 29.5-30.8 to the end. The same healthy in the morning and on easy. keep-rt learned two sets of image effects in its first 3 s (11 temporary textures, some 960x960). Likely the GPU and the effects; to profile first. |
| 2 | 5-5 | 14.8 † | **38.0** | 40.9 | 59.4 / 33.7 / - | 1 near (35 in the level) | CPU: the crowd, 35 characters (11-27, crowds rounds 1-2) |
| 3 | Survival 6 | 19.8 † | **39.1** | 23.0 (same difficulty) | 53.5 / 39.1 / - | 3 | CPU in the waves (slow with enemies near). An unzoomed scene (11-27's list), so the GPU may share it. |
| 4 | 8-3 | 54.9 | **40.4** | 48.1 | 59.9 / 41.6 / 24.9 | 32 | **CPU: crowd size.** The one scene where the bot met 15-32 enemies at once. The morning's run met fewer. |
| 5 | 7-3 | 19.0 † | **43.6** | 40.8 | 44.5 / 43.6 / - | 3-5 | **The scene.** The same 44 with no enemy near and on easy: the arena's spectators (CPU, 11-28) and the background fill (2-3 fps, GPU). 43.3 in `s4-sweep` (11-28). |
| 6 | 8-1 | 18.2 † | **43.6** | 48.5 | 55.0 / 43.5 / 43.5 | 6 | list8 lighting: the main thread waits for the render thread (11-27, prerender 6.7 ms), plus the fights. 46.0 in `rs3-fix-sweep`. |
| 7 | 2-3 | 20.6 † | **43.9** | 44.9 | 46.5 / 43.4 / - | 2 | **The scene.** 46 with none near, the same on easy. An unzoomed scene, like 8-5, which was GPU-bound by its pixels (11-27). A guess: GPU. |
| 8 | 4-4 | 28.2 | **45.0** | 29.4 | 52.5 / 41.9 / - | 3-4 | Fights (slower with enemies near); 29.4 on the easy pass, so the bot's path. Not profiled. |
| 9 | 4-1 | 26.5 † | **46.5** | 46.0 | 59.8 / 46.3 / 43.6 | 5 | CPU in fights (60 with none near) |
| 10 | 2-2 | 14.1 † | **48.8** | 40.8 | 47.0 / 56.0 / 49.5 | 8 (12 easy) | CPU: the opening crowd's characters and weapons (11-27: main thread 94-98%; crowds rounds 1-2) |
| 11 | 6-2 | 24.4 † | **52.9** | 55.0 | 53.5 / 46.2 / - | 1 | Mostly the scene (53.5 with none near), lower in fights. Not profiled. |
| 12 | Survival 2 | 28.9 † | **54.0** | 55.9 (same difficulty) | 55.4 / 54.0 / - | 3 | Near the line: the scene (55 with none near) |

7-2 (33.4) is a 4-s passage into 7-3; its beats are the load, not play.

**Next.**
- **A profiled pass** (`-mrb-phases -mrb-threads 5`, and a GPU-clock A/B, `-mrb-gpu-mhz`) of 5-3, 2-3, 7-3 and 6-2, the scenes slow without a fight, to settle CPU against GPU.
  - 5-3 first: it runs a steady 30 whatever happens, so one A/B of the clock or `-mrb-disable-fx` should show what holds it.
- **8-3 and 5-5:** the crowd cost per character (crowds rounds 1-2), now the main limit in fights on hard.
- **4-1's burst** of null checks when the bot takes player 1: trace it in Vita3K.
- **A second pass** of the fight scenes, to average out the bot's path before ranking them closely.

**The save.** The easy pass saved `difficulty` 1 into `Savegame.nekro` (byte 0x570), at the 5-3 → 5-4 unlock (Toolbox.UnlockLevel saves).
- A sweep without `-mrb-difficulty` plays at the save's value. So `sw1129b-d3b` (`-mrb-sweep 75 -mrb-sweep-list 5-3 -mrb-difficulty 3`, 14:39-14:44) saved 3 again, and its pull reads 03.
- A 20-s 5-1 run before it (`sw1129b-d3`, no unlock) left it at 1.

**Runs and install.**
- Install on .151: `mrb-vita-20261129-1209-92c4836f.vpk` 12:09:47-12:20:31, then `sw1129b-a` and `-b` in the same lock hold (to 13:25:59).
- Later holds, without a reinstall: `sw1129b-c` 13:26-13:59, `sw1129b-e1` 13:59-14:33, `sw1129b-d3` and `-d3b` 14:34-14:44.
- Runs: `work/perf/runs/sw1129b-*`. Scripts (`hold1-3.sh`, `health.py`, `crowd.py`, `cpu.py`) and outputs: `work/perf/sw-1129b/`.
- No crash. At the end the console has this build installed, the game closed and args.txt empty.

## Crowds, round 3: idle Animators, wall casts and the enemy count (2026-11-29, console .151, hard difficulty)

On hard, after the registry fix, the fight scenes are CPU-bound in big crowds: 5-5 38.0 fps (59 with no enemy near), Survival 6 39.1, 8-3 40.4, 4-4 45.0, 4-1 46.5, 2-2 48.8 (the sweep above).
Code: `tools/compat/PerfCrowdWall.cs`, `PerfCrowdEnemies.cs`, `PerfPhysicsCrowd.cs` (BatchLate), `PerfCrowd.cs` (the flags), `PerfCrowdAnim.cs` (the wake), rewriter `PerfCrowdPasses.cs` (HookWallCasts, HookEnemyCount).

**Where a crowd frame goes now** (`cc1-prof`, master b85feb4, `mrb-vita-20261129-1209-92c4836f.vpk`; the bot, god mode, uncapped, `-mrb-difficulty 3 -mrb-phases -mrb-threads 5 -mrb-cost 10 -mrb-fixed-profile`, 150 s each of 5-5, 8-3, 2-2 and 4-1, `-mrb-crowd-alt 8` with two knock-outs; ms a frame, the medians of the default windows; `work/perf/cc2/prof.py`):

| Scene | fps | frame | fixed | Box2D's last step | update | anim | late | render | biggest scripts |
|---|--:|--:|--:|--:|--:|--:|--:|--:|---|
| 5-5 (35 characters) | 47.9 | 20.9 | 1.7 | 3.7 | 3.8 | 2.7 | 2.9 | 3.8 | Character.LateUpdate 2.1 (34 calls), Character.FixedUpdate 1.6 (23), Enemy.Update 1.4 (33) |
| 8-3 (up to 32 enemies) | 32.5 | 30.7 | 5.2 | 4.0 | 5.6 | 2.6 | 2.8 | 4.2 | Character.FixedUpdate 3.5 (30), Enemy.Update 2.0 (16), Character.LateUpdate 1.6 (17), **SpawnCheckpoint.Update 1.1** (4) |
| 2-2 opening | 52.9 | 18.9 | 2.1 | 2.1 | 4.3 | 1.4 | 2.0 | 3.8 | Character.FixedUpdate 1.7, Enemy.Update 1.2, Weapon.FixedUpdate 0.9 (27 weapons) |
| 4-1 | 47.7 | 21.0 | 1.4 | 1.3 | 3.1 | 1.5 | 1.2 | 4.1 | prerender 7.0: the main thread waits for the GPU (not crowd-bound in this run) |

- The main thread runs 95-97% of CPU 0 in 5-5's crowd (MRB_THREADS), so that crowd is CPU-bound, as the sweep said.
- Knock-outs, the median of each window minus its neighbouring default windows (range):

| Off | 5-5 | 8-3 | 2-2 | 4-1 |
|---|--:|--:|--:|--:|
| the characters' Animators (`-mrb-crowd-ko anims`) | **+9.5** (+9.4 to +10.5); anim 2.67 -> 0.52 ms | +2.2 (-16.2 to +15.1) | +0.2 (-1.5 to +6.4) | -0.3 |
| fixed steps at 25 Hz (`-mrb-crowd-hz 25`) | +2.2 (+2.1 to +3.5) | +0.3 | +4.8 (-1.5 to +9.7) | -0.1 |

- In 5-5 the Animators are the largest single cost, about 2 ms a frame for 35 characters, and 70-75% of them belong to idle spectators (MRB_PHYS: 24.8 of 35 LateUpdates a frame skipped by the idle gate).
  The physics agent's `-mrb-anim-idle 4` stepped those by hand (`Animator.Update`) and saved nothing: a manual step costs what the engine's batched update costs.
- The wall linecasts (the `linecast` and `walls` sections of `-mrb-fixed-profile`: Character.FixedUpdate's security casts and CheckWalls) cost 0.65-0.8 ms a frame in 5-5 and 8-3, and almost all of them find nothing.
- SpawnCheckpoint.Update: each of 8-3's four checkpoints calls GameManager.ForceCheckEnemies every frame while it waits for the fight to thin out (two FindGameObjectsWithTag and a GetComponentInChildren per enemy), and all four ask the same question in the same frame.

**The changes.** All are switchable live through perf.txt and in `-mrb-crowd-alt` variants; `game` restores the game's code.
- `-mrb-anim-batch <n>|game` (default `game` everywhere since the console A/B below, where it cost fps; it was 4 on the PS Vita in the builds tested; PerfPhysicsCrowd.BatchLate): an idle character's Animator (the late gate's idle set, MrbLateQuiet), while it is in its Idle or Walk state and not in a transition, is disabled n-1 frames in n and runs in the nth in the engine's own batched update. For that frame its speed is raised to (owed time + last frame's time) / last frame's time, so it catches up the frames it missed.
  - The raised speed is set only in a frame whose LateUpdate the late gate skips (a full LateUpdate's Animate sets the speed back to 1), only for an Animator at speed 1, and only at time scale 1. It is put back to 1 in the next LateUpdate. So nothing is held while the late gate is off (`-mrb-late-idle game` or 1): a held Animator would never get a frame to run in.
  - Not taken either: an Animator whose character has its controls off (Character.Reset plays Idle with the controls off, and Character.Update releases the character once Idle's normalizedTime reaches 0.1: batching would delay a fresh enemy's release), and one that a Play, SetTrigger or ResetTrigger by name touched in this frame. An animation event runs in the engine's Animator update, after that Animator may have run: Enemy.GiveOrder's ReceiveOrder plays "ReceiveOrder" on a COP standing in Idle, and the COP stays quiet, so without the frame test its LateUpdate would take it before the Play was evaluated.
  - The set of held Animators survives OnLevelWasLoaded, which also comes for the additive EndScore load over a finished level (and with an ally kept over the load); only destroyed Animators leave it.
  - The state test is taken at each of its frames. MrbLateQuiet is the character's state, not the Animator's: a character that mocks (LockControls and Play("Mock")), talks, gives or waits for an order stays quiet while its Animator plays something else, and such an Animator is never held. Walk is allowed for the blocked walkers MrbQuiet counts as standing (5-5's spectators walking in place).
  - The first frame the character isn't idle, its Animator is enabled again. A Play, SetTrigger or ResetTrigger by name on an Animator held disabled (each such call goes through PerfCrowdAnim) enables it first, and that frame is left to the game. On an Animator in its catch-up frame (enabled with its speed raised, from one LateUpdate to the next: the next frame's FixedUpdate and Update run in between) such a call puts the speed back to 1 first, so the state played then runs at its own speed (Enemy.ReceiveOrder's Play, the KOZLI kick, a fatality's victim).
  - What changes: an idle character's sprite changes up to n-1 frames late (an Idle clip changes sprite every 0.117 s); its Animator's time-based transitions and events come up to n-1 frames late; the catch-up uses the last frame's length, so a frame longer or shorter than that one moves the animation slightly less or more.
- `-mrb-wall-cast on|check|game` (PS Vita default on; PerfCrowdWall.cs): the game's 30 `Physics2D.LinecastNonAlloc` calls (Character's security casts, CheckWalls and CheckBottom, Weapon's, ParticleCheck's, Player's, the bosses', ...) go to PerfCrowdWall.Linecast. A cast whose mask holds only WallTop, WallBottom and Destructible is answered 0 without casting when no collider on those layers has its box (Collider2D.bounds, grown by 0.05) near the line. For a BoxCollider2D its own turned rectangle is tested too: 5-5's diagonal walls are boxes turned 45 degrees, whose bounds cover much of the band.
  - The colliders: every loaded Collider2D on those layers, inactive ones and those kept over loads included (PerfFind.SceneComponents), collected at each scene change and level start, plus those in what the game makes (PerfSpawn, taken as soon as PerfSpawn.Made moves). Their boxes are read again each frame. One with a Rigidbody2D (kinematic too), an Animator or an Animation above it is also checked at each cast when its last box, grown by 4 units (more than a body moves in a frame of at most 3 fixed steps), is near the line: its bounds (one call) are compared with those last read, and only if they moved is it read again in full, so a moving prop's box is never a step old. The bounds miss one case: a box centred on its pivot, turned from +θ to −θ or to 180°−θ, keeps the same bounds while its turned rectangle changes, so its rectangle would stay the old one until the next frame's read. It is theoretical: nothing in the checked levels moves (`reread=0.0` below). A level start logs which colliders get that check (`MRB_CROWD wall-cast <scene>: N colliders, checked at casts: ...`). One that was inactive or disabled at the frame's read is tested again at every cast.
  - No cast is skipped before a level's start (its objects arrive over several frames of the load), nor in a scene where PerfCrowdCast's scan finds a wall that can move (3-4, 8-1), nor outside levels.
  - What it doesn't cover: a collider with no Rigidbody2D, Animator or Animation above it, moved by a script between the frame's read and a cast in the same frame (seen from the next frame on; PerfCrowdCast's scan turns the scene off for walls with a script above them, and no game code moves a wall or a Destructible otherwise), and a moving body teleported more than 4 units within a frame.
  - `check` casts every skipped cast as well and counts each skipped one that found something (`MRB_CROWD wall-cast check` lines, `check_missed=` in the stats line).
- `-mrb-enemy-count cache|game` (PS Vita default cache; PerfCrowdEnemies.cs, rewriter HookEnemyCount): in GameManager.GetEnemiesObject and GetBerserksObject (ForceCheckEnemies' two halves), `gameObject.transform.parent.GetComponentInChildren<Enemy>()` goes to PerfCrowdEnemies.EnemyIn, which keeps the Enemy found under each character root while it exists. The tag searches, the life, ground-box, activeInHierarchy and AI-type tests run at every call as the game's do, so the count is the game's: a kill, a tag change (passive to Enemy, a PIG turning berserk) or an object switched on counts at once. Only a found Enemy is kept, so a root whose Enemy the game's call doesn't see is searched each time; a kept Enemy on an object switched off is left out by the count's own activeInHierarchy test.
  - The review of the first version (a count reused for the rest of the frame) found that a stale count could hold a SpawnCheckpoint off for its 0.5-s check and CameraCheckpoint for its 0.2-s retry, and that tag changes and SetActive don't move PerfSpawn.Made; that version is gone.
- New `MRB_CROWD` lines every 10 s: `wall-cast <scene>: per frame cast= skipped= colliders=`, `anim-batch <scene>: per frame held= run= taken= woken=`, and the wall-cast line's `checked=` (moving colliders' bounds compared at casts), `reread=` (boxes read again in full at casts), `frame_reads=` and `boxes=` (the once-a-frame reads): the registry's own cost, a call or a few each, `enemy-count <scene>: per frame searched= kept=`. `-mrb-anim-batch-trace` logs, for the first 60 holds, an Animator's state time when it is taken and after its next frame (`MRB_CROWD anim-batch trace`).

**Gameplay.** wall-cast and enemy-count give the game's answers (checked below). anim-batch changes timing only for idle characters (standing, nothing in progress, not hit, no weapon, controls on: the late gate's set) whose Animator is in Idle or Walk, wherever they stand, the player's side included:
- while one is held, its sprite changes, its Animator's time-based transitions and events, and the `anim_info` the game reads (Character.Animate's GetCurrentAnimatorStateInfo, in its full LateUpdates) can be up to n-1 frames behind;
- a held walker that leaves Walk (the character stops being idle) gets its Animator back at once, and the walk time it was owed (at most n-1 frames) is dropped;
- the character's own actions are not delayed: any action makes it non-idle (its Animator is given back in that frame's LateUpdate, before the Animator next runs), and a Play, trigger or animation-event order is never held over (above). An Animator playing anything but Idle or Walk (a mock next to the player, an order, a talk) runs at full rate.

**Vita3K** (instances 33 and 34, the builds retitled MRBZ00001 with `work/perf/cc2/retitle.py`; difficulty 3, the bot, god mode):
- Build a6d4ee7 (`mrb-vita-20261129-1729-90f76504.vpk`): 5-5 for 150 s with `-mrb-wall-cast check`, and a sweep of 8-3, 2-2, 3-4 and 4-1. No exception, and no skipped cast that would have found something. In 3-4 cast reuse and wall-cast stay off (`cast-reuse off in Level_3-4: a wall can move`).
- Build 34525b3 (`mrb-vita-20261129-1755-1ade86fe.vpk`, with the turned-box test): 5-5 for 200 s, and a sweep of 2-3, 6-2, Survival 6, 8-1 and 7-3, all with `-mrb-wall-cast check`. No skipped cast would have found something. wall-cast skips 90-100% of these casts in 8-3, 2-2, 2-3, 4-1, 6-2, 7-3 and Survival 6, about 55% in 5-5 (characters near the diagonal walls), and none in 8-1 (its Delirium walls can move).
- anim-batch holds 19-25 of 5-5's spectators' Animators at a time, and 8-11 in 8-3's fight. The cramps stand in their line with their shadows (`/opt/vita3k/out/cc2-55a-end.png` on green).
- One message-less NullReferenceException came at a sweep's Survival 6 -> Menu transition (`cc2-sw2`). It also comes with all three flags at `game` (`cc2-s6g`: three Survival 6 passes, one exception at the third transition), so these changes don't cause it.

**After the second review**: Animators touched by a Play or trigger in the frame and characters with their controls off are not taken; the held set survives additive loads; the wall-cast stats count the registry's re-reads.
- Build bc0ce2c (`mrb-vita-20261129-2126-2ef7a65a.vpk`), Vita3K, 5-5, 8-3, 6-1, 6-2 and 6-3 with `-mrb-wall-cast check`: no exception, no skipped cast that would have found something. But the new counts showed the moving colliders' full re-reads at casts nearly as many as the casts skipped (8-3: 74.6 re-reads a frame for 89.8 skipped), so a skipped cast saved a 40-50-us cast for several calls of reading. A moving collider is now first compared by its bounds (one call) and read in full only when they changed:
- Build 947bdc8 (`mrb-vita-20261129-2153-b1234305.vpk`), Vita3K, 5-5, 8-3, 6-2 and 2-2 with `-mrb-wall-cast check`: no exception, no skipped cast that would have found something. Every wall collider in these levels sits under a kinematic Rigidbody2D (`checked at casts: Ground-0 (kinematic body), Diagonal-0 (kinematic body), ...`), so all get the check, and none moved: `reread=0.0` throughout, with about one bounds read per skipped cast (8-3: `skipped=45.9 checked=33.6`; 2-2: `skipped=54.8 checked=36.2`), against a 40-50-us cast saved.

**After the review fixes** (build 0bffeab, `mrb-vita-20261129-2027-7f17667d.vpk`, Vita3K instances 33 and 34, difficulty 3):
- 5-5, 8-3 and 2-2 for 150 s each with `-mrb-wall-cast check -mrb-anim-batch-trace`: no exception; no skipped cast that would have found something; anim-batch holds 20-25 of 5-5's Animators, 0-6 in 8-3 and 0 in 2-2's fights; enemy-count searches no hierarchy once each character's Enemy is kept (8-3: `searched=0.0 kept=25-90` a frame).
- **A re-enabled Animator goes on where it was** (the review's open question for Unity 5.3): the trace gives each held Animator's state time (normalizedTime) when it is taken and after its next frame. Each next take starts at the time the last frame left (`0.050 -> 0.122`, then `0.122 -> 0.258`, `0.258 -> 0.415`, ... for one spectator), and the time keeps growing through the loops (1.58 after 0.7 s of a 0.5-s Idle clip), so the state isn't restarted. Each catch-up frame advances it by 0.13-0.16 of the clip for 0.067 s owed plus the frame itself, about what the clock gives.
- 5-5 with `-mrb-late-idle game` and anim-batch 4: no Animator is held (no `anim-batch` stats line in 120 s), no exception.

**Third check** (1c1184b): a moving collider destroyed earlier in the frame (a Destructible's StartDestroy) is skipped before its bounds are read; anim-batch's touched set holds only the current frame's Animators. Build 6b38d4f (master merged), Vita3K, 5-5, 8-3, 2-2 and 4-1 for 120 s each with `-mrb-wall-cast check`: no exception (4-1's null checks are gone with master's fix), no skipped cast that would have found something, `reread=0.0`.

**Console A/B** (`cc2-ab1`, build 6b38d4f, `mrb-vita-20261129-2233-c041cded.vpk` installed 02:07:10-02:20:35 on 2026-11-30 and run in the same hold; the bot, god mode, difficulty 3, uncapped, no phase timing; 150 s each of 5-5 three times, 2-2 twice, 8-3 twice, Survival 6, 7-3 and 8-1; `-mrb-crowd-alt 10` between the defaults of that build (anim-batch 4, wall-cast on, enemy-count cache) and four variants: each change at `game`, and all three at `game`).
fps median of the default windows, then each variant's window minus its neighbouring default windows (median, range; `tools/perf_alt.py`). **A positive number means the game's code was faster, so the change costs fps; a negative one means the change gains.**

| Scene | defaults fps | anim-batch `game` | wall-cast `game` | enemy-count `game` | all three `game` |
|---|--:|--:|--:|--:|--:|
| 5-5 (6 / 6 / 6 / 3 windows) | 43.5 | **+3.9** (-5.3 to +15.4) | **-4.3** (-6.3 to -1.3) | +1.9 (-0.6 to +5.0) | +1.0 (-1.3 to +2.1) |
| 8-3 (4 / 4 / 4 / 2) | 33.2 | +1.7 (+0.3 to +22.4) | **-6.1** (-20.7 to -0.2) | -1.3 (-13.1 to +1.7) | -2.3 (-13.4 to +8.8) |
| Survival 6 (2 / 2 / 2 / 1) | 38.0 | +1.7 (-0.5 to +4.0) | -0.9 (-3.6 to +1.9) | -1.0 | +0.4 |
| 2-2 opening (4 / 4 / 4 / 2) | 55.8 | -2.3 (-24.1 to +4.0) | +1.4 (-21.5 to +3.2) | +1.0 (0.0 to +8.9) | +5.0 (-11.9 to +21.9) |
| 7-3 (2 / 2 / 2 / 1) | 33.8 | -0.8 (-2.4 to +0.7) | -0.2 | +1.5 (+0.1 to +2.9) | +0.2 |
| 8-1 (2 / 2 / 2 / 1) | 54.4 | -0.9 (-3.5 to +1.7) | +0.7 (wall-cast is off in 8-1 anyway) | -1.2 | -9.6 (one window) |

- **wall-cast gains**: +4.3 fps in 5-5, every window positive (+1.3 to +6.3), and +6.1 in 8-3 (every window positive, +0.2 to +20.7). More than the profile's 0.65-0.8 ms of Character casts: Weapon's, ParticleCheck's and the other sites are in it too. Nothing in Survival 6, 7-3 or 2-2 beyond the noise; 8-1 has it off (movable walls).
- **anim-batch costs fps**: 5-5 ran 3.9 fps faster with it at `game` (four of six windows), 8-3 and Survival 6 +1.7. The all-three column agrees: in 5-5 it gives +1.0, about wall-cast's -4.3 plus anim-batch's +3.9 and enemy-count's +1.9. The Animators' own work saved in 3 frames of 4 (about 1.5 ms by the knock-out) is less than what disabling and enabling an Animator component every few frames costs the engine (about 12 switches a frame in 5-5's crowd). Why a switch costs that much wasn't measured; the likely part is the player's own work at OnEnable/OnDisable (adding the Animator back to its update list and binding it). **Its default is now `game` everywhere** (this commit; not rebuilt: the flag at `game` is the code the A/B's b1 windows ran).
- **enemy-count** is within the noise everywhere (-1.3 to +1.9, ranges across 0). It gives the game's answers and stays on; 8-3's spawn waits were not long enough in these passes to show the 1.1 ms.
- The 4-variant rotation leaves 2-6 windows per variant and scene; Survival 6, 7-3 and 8-1 had one pass each, so their rows are rough. No exception in the run; at the end the save's difficulty byte (Savegame.nekro 0x570) reads 3, args.txt is empty and the game is closed.

**Runs, installs and builds.**
- `cc1-prof`: install of `mrb-vita-20261129-1209-92c4836f.vpk` (master b85feb4) 16:39:35-16:52:06, run 16:52-17:04 in the same hold.
- Builds: a6d4ee7 `mrb-vita-20261129-1729-90f76504.vpk`, 34525b3 `mrb-vita-20261129-1755-1ade86fe.vpk`, 0bffeab (review fixes) `mrb-vita-20261129-2027-7f17667d.vpk`, bc0ce2c (second review) `mrb-vita-20261129-2126-2ef7a65a.vpk`, 947bdc8 (wall-cast bounds check) `mrb-vita-20261129-2153-b1234305.vpk`, 6b38d4f (third check, master merged) `mrb-vita-20261129-2233-c041cded.vpk`. The install of the second at 18:09 stopped when the console's FTP timed out; nothing ran on it.
- Vita3K runs: `/opt/vita3k/out/cc2-*` on green. Scripts: `work/perf/cc2/` (`hold1.sh`, `hold2.sh`, `prof.py`, `retitle.py`).

## The null checks in 4-1 and 0-1 (2026-11-29 evening, console .151)

The healthy re-sweep (above) still logged IL2CPP null checks ("A null value was found where an object instance was required."): 143-144 in Level 4-1 over 3 s, from the frame the bot first leads, 5 in Level 0-1 (4 in the 11-27 sweep), and 1 in Survival 7. The PS Vita player logs them with no stack.

**Where they come from.** A measurement build (`MRB_EXC_TRACE=1`, docs/diag.md `-mrb-exc-trace`) keeps a stack of the game's open calls, so the log names the throw site. Build `mrb-vita-20261129-1712-1f32424d.vpk` (master a486df6 plus the trace), run `exc41-t1` (`-mrb-sweep 90 -mrb-sweep-list 1,14`, Tutorial into 0-1, then 4-1, the re-sweep's other flags, `-mrb-exc-trace`):

| Scene | exceptions | thrown in |
|---|--:|---|
| Level 4-1 | 145 | `Player.Update > Player.UpdateAI > Player.DetectTarget`, one a frame |
| Level 0-1 | 4 | `Character+<Punch>c__Iterator13.MoveNext` (the `Punch` coroutine) |

Both are the game's own code. The only reads in them that can be null are `collider.transform.parent.GetComponentInChildren<T>()` of a hit collider:
- `Player.DetectTarget` is the bot's look ahead. With no target, `UpdateAI` calls it every frame after `FollowPlayer`, and it linecasts ahead (GroundHitbox, Destructible and Interactible layers, and GroundHitbox along the move). Each hit that `IsEnemy` accepts is looked up in its parent: `collider.transform.parent.GetComponentInChildren<Enemy>()`, and `<Player>` for the move. A hit with no parent throws, and the rest of the look ahead (`target_near`, the weapon search) is skipped that frame. In 4-1 that lasts from the bot's first lead until the camera lock at x 18 turns its controls off, the 3 s of the burst.
- `Character.Punch` does the same for a weapon it touches and for the gun path. It has its own test (`else if (collider.transform.parent == null) continue;`), but only on the enemy path. So the game's authors knew such hits exist.
- The rewritten `DetectTarget` calls no port code that could be null (only `PerfCache.NameToLayer`), and the trace leaves no game call inside it open.

Only an AI player runs `DetectTarget` (`InitAI`, `UpdateAI`, `ManageAI`): the test bot, or a co-op bot added at PLAYER SELECTION. `Punch` runs for every character.

**Not reproduced off the console.** The PC copy (`-mrb-level 4-1`, `-mrb-sweep-list 2,14`) and Vita3K (instance 37: `-mrb-level 4-1`, `-mrb-sweep-list 2-3,4-1`, and 4-1 with the re-sweep's exact flags) threw none. The 11-25 console run `long28` took the bot down the same path in 4-1 (leading at +6.1 s, the camera lock at x 18) with none either. So it depends on something the console has and they lack; the `MRB_GUARD parentless` lines below name the object.

**The fix** (`GuardGameNulls` in tools/rewriter/Passes.cs, with `Guards.InParent` in tools/compat/Guards.cs):
- Three of the four reads go through `Guards.InParent<T>(transform, site)`: both in `DetectTarget`, and `Punch`'s weapon touch. It returns the parent's component as before, and null for a collider with no parent. Each caller skips a null: `DetectTarget` continues on a null `Enemy` or `Player`, and `CheckWeaponTouched` returns on a null weapon.
- `Punch`'s `char_script` read is not guarded, because a null there isn't skipped: it falls into the loop's last `else`, which shakes the camera and calls `char_script.HurtReal(...)`. Instead the gun path (a non-enemy hit by an enemy holding a gun), which branched past the game's own `parent == null` test, now branches to that test. A parentless hit then continues on both paths, as the game does for an enemy hit.
- A guarded hit counts as `MRB_GUARD first <site> parentless hit`, and the first hit of each object at each site logs what it is: `MRB_GUARD parentless <site>: <name> tag= layer= scene= at x,y children= components=`. The gun path's parentless hits aren't logged: they take the game's test.
- A hit collider whose parent exists but has no `Character` still reaches `HurtReal` on null on either path, as in the game; that wasn't seen and isn't changed.

**Also:**
- with `-mrb-phases`, an uncaught exception now names the Unity message it left (`MRB_PHASES thrown in ...`);
- `MRB_EXC_TRACE=1` / `-mrb-exc-trace` gives the full managed stack in a measurement build.

**Survival 7's one** was not traced; it came once in `sw1129b-c` (1186.9 s, in a fight), and the confirmation run below includes Survival 7.

**Runs and installs.**
- Trace build `mrb-vita-20261129-1712-1f32424d.vpk` (a486df6 + the trace, `MRB_EXC_TRACE=1`), installed on .151 in the hold of `exc41-t1` (17:1x-17:31).
- Fix build `mrb-vita-20261129-2009-f526a728.vpk` (5cfb074, no trace; a copy in `work/exc41/`). The first fix build, `1747-42fdc99c` (608927c), guarded Punch's `char_script` read too and was never installed.
- Vita3K: the re-sweep's build (`92c4836f`) as MRBZ00001, instance 37 (runs `out/exc41-v1..v3.log` on green).
- PC copy: `work/exc41/pc` (hard links of `work/pcgame/mrb`, with its own Managed, globalgamemanagers and save).
- Scripts and logs: `work/exc41/`.

**Confirmation on the console: not run yet.** The first fix build's install and run (`exc41-f1`: Tutorial into 0-1, 4-1, Survival 7, the re-sweep's flags) got the device lock three times from 18:05 to 18:46, and each time the install stopped at connect: vitacompanion answered neither FTP (1337) nor commands (1338). From 18:49 to 19:41 `vita.py status` gave `FTP 1337 answers; commands 1338: no answer` every 4 minutes. Nothing was installed, so the console still has the trace build `1f32424d`, the game closed, and args.txt empty (written in `exc41-t1`'s hold). At 20:1x it still answered no commands. The after-counts and the `MRB_GUARD parentless` lines need that run (`work/exc41/scripts/hold2.sh`, now with build `2009-f526a728`), once vitacompanion is restarted on the console.

## Level 5-3's Delirium (2026-11-29 evening, console .151 and Vita3K)

5-3 was the 11-29 sweep's slowest scene. It held a flat 33 ms frame (30.0 fps) through the whole Delirium sequence, with or without a fight, on hard and on easy.
**The cause: Colorful's Wiggle effect in its Complex mode, a full-screen pass of 142 GPU cycles a pixel.**
The fix, `-mrb-gpu-delirium merged` (PerfGpuDelirium.cs, on by default on the PS Vita), draws Delirium's effects as one pass of 4 cycles a pixel. **On the console 5-3 now holds 59.9 fps through Delirium**, against 30.0.

**What Delirium draws.** `Delirium` (the game's script) turns on two image effects on the main camera for the whole sequence.
- **Grayscale** at Amount 0.5: 7 cycles a pixel.
- **Wiggle**, Complex mode, Frequency 12, Amplitude 0.01: each pixel reads the frame at uv plus a wave offset.
  - psp2shaderperf: 142 cycles a pixel. The offset takes eight sines and cosines, and the texture read depends on it.
  - At about 0.15 ms per cycle a pixel over the screen (docs/gpu.md), that is about 20 ms of GPU a frame for this one pass.
- Delirium also fades in four full-screen "FrigoCrise" backgrounds over the level's own (`-mrb-gpu-probe`: fill 1.4 → 2.6 screens).
- The same script runs Level 8-2's Delirium.

**Where the time goes.**
- Console .151, build `mrb-vita-20261129-1703-470c819f` with `-mrb-gpu-delirium game` (master's behaviour).
- Flags: `-mrb-level 5-3 -mrb-autoplay -mrb-god -mrb-heartbeat 1 -mrb-fps-lock off -mrb-difficulty 3 -mrb-phases`.
- Beats from 6 s after the start to the end of the fight: 25-44 s a run (`work/scene53/delirium.py`).

| Run | setting | fps median (p10) | frame ms | prerender ms | render ms |
|---|---|--:|--:|--:|--:|
| `s53-g0` | the game's (with `-mrb-threads 5 -mrb-gpu-probe 10`) | **30.0** (29.5) | 33.4 | 19.2 | 3.9 |
| `s53-gN` | the game's, no profiling | 30.0 (29.5) | | | |
| `s53-g1` | Wiggle kept off (`-mrb-disable-fx Wiggle`) | **59.9** (59.9) | 16.7 | 5.6 | 3.3 |
| `s53-g2` | Grayscale kept off | 31.4 (30.4) | 31.8 | 15.2 | 7.0 |
| `s53-g3` | both kept off | 59.9 (59.9) | 16.7 | 5.7 | 3.1 |
| `s53-g4` | ARM 333 instead of 444 (`-mrb-cpu-mhz 333`) | 29.6 (29.4) | 33.8 | 15.1 | 6.7 |
| `s53-g5` | GPU 166 instead of 222 (`-mrb-gpu-mhz 166`) | 22.7 (22.1) | 44.1 | 27.5 | 4.6 |
| `s53-g6` | the FrigoCrise backgrounds hidden (`-mrb-gpu-hide FrigoCrise`) | 31.9 (31.2) | 31.4 | 15.1 | 5.5 |

- **GPU-bound.** The main thread waits 15-19 ms of each frame in prerender for the render thread.
  - Slowing the ARM by a quarter changes nothing.
  - Slowing the GPU by a quarter stretches the frame by a third (33 → 44 ms), as the clocks predict.
- **No vsync cliff.** At GPU 166 the frame is 44 ms, so at 222 the GPU needs about 33 ms. The flat 30 fps is the GPU's real time, not a frame just over 16.7 ms rounded up.
- **All of it is Wiggle.**
  - Without Wiggle the frame is 16.7 ms, with Grayscale still on.
  - Without Grayscale it stays at 30 fps.
  - The second background costs little: 31.9 fps with it hidden.

**The change: `-mrb-gpu-delirium game|merged|pixel`.**
- PerfGpuDelirium.cs. PerfGpu.cs reads the flag, also live from lights.txt. The PS Vita default is `merged`.
- **One pass.** Just before the main camera culls, while the game has Wiggle enabled, PerfGpuDelirium disables Wiggle and Grayscale for that render. It then draws one pass from their current settings.
  - At the end of the frame their enabled flags are put back, so Delirium's script and Wiggle's own timer see the game's state. PerfGpuBerserk works the same way.
- **The wave at a grid's vertices.** The offset is a smooth function of uv, about two waves across the screen. So the pass draws a 40 x 22 grid over the screen and computes the game's offset at its vertices.
  - Each pixel then does one plain texture read and the grayscale mix.
  - Cost: 4 cycles a pixel, against 7 + 142 for the game's two passes, and one render target less.
  - Accuracy: the interpolated wave is off by at most 0.6 px against the game's per-pixel one. Computed over the screen at 9 moments, it is 0.57 px at most per axis, 0.62 px p99 for both axes together.
  - A 32-column grid would be off by 0.8 px and a 48-column one by 0.4 px. `-mrb-gpu-delirium-grid <columns>` sets it.
  - `pixel` computes the wave per pixel in the same single pass (136 cycles), for comparing.
- **BrightnessContrastGamma.** With the GAMMA option off 100 that effect is on too, after Wiggle on every camera. The pass applies it last, as the game does (20 cycles a pixel with it).
- **Other effects.** The main camera's effects come in the same order in every scene. Read from the scenes with `work/scene53/camorder.py`:
  - SunshaftEffect, Blur, FisheyeEffect, GlitchEffect, ColorCorrectionRamp, (Pixelate), Grayscale, Levels, Wiggle, Colorful's Glitch, RGBSplit, BrightnessContrastGamma, AnalogTV, LensDistortionBlur; LoFiPalette after them in 8-5.
  - The merged pass runs last. The effects before Grayscale (a pulse's sun shafts, Blur and Fisheye) keep their place, so a pulse during Delirium stays merged.
  - Any other effect between or after them that is on leaves the frame to the game's passes, so their order stays the game's. `MRB_GPU delirium: <type> is on after Wiggle ...` logs it once per type. These are:
    - Levels (a flashbang);
    - RGBSplit (Nekro's ending);
    - LensDistortionBlur and PerfGpuBerserk's pass (Berserk);
    - AnalogTV, the CRT option.
  - **CRT.** A player with DISPLAY at CRT keeps the game's passes, and 30 fps, through Delirium.
    - AnalogTV comes last but for LensDistortionBlur, and it is a pass of its own of 72 cycles a pixel (docs/gpu.md), so merging the rest under it would still leave a heavy pass.
    - It could be added to the merged pass as BrightnessContrastGamma was. That is not done here: it isn't a few lines.
- **The shader.** The pass is a third Pass in the game's own SubShader of `Hidden/Colorful/Wiggle` (`tools/shaders/vita_gpu.py`). The game's two passes are untouched.
  - It is drawn with `SetPass(2)` in GL's immediate mode, as Blit draws its quad.
  - One material per camera, destroyed with the camera.
- **If the pass can't be drawn on a camera** (SetPass fails, or anything throws while taking over or drawing), the frame is copied as it is. That camera then goes back to the game's passes for the rest of the scene, and a new camera in the next scene tries again. `MRB_GPU delirium failed on <camera> ...` logs it once.
  - A build whose Wiggle shader lacks the pass turns the switch to `game` for the session, until lights.txt sets it again.
- **Reflection.** The settings the game animates are read every frame: Wiggle's Timer, Frequency and Amplitude, and Grayscale's Amount.
  - Wiggle's own Update advances Timer, Delirium fades Frequency, and CameraZoom lowers Amplitude by 0.1/s through the bad ending's final death.
  - The others are read every 30 frames, at a take-over's start and when BrightnessContrastGamma comes on: four boxed values a frame instead of about thirteen.
- **What didn't work.**
  - Each was seen in Vita3K; the first also on the PC copy.
  - The PC checks used `-mrb-gpu-delirium-test-shader`, a test aid that draws the grid with another shader's pass 0.
  - `Graphics.DrawMeshNow` of a grid mesh drew nothing on the screen: it ignores `GL.LoadOrtho` and uses the camera's matrices.
  - Taking the uv from the vertex position in the shader gave a screen of one colour: the PS Vita's immediate mode hands the vertex program other coordinates. The grid now carries texture coordinates.
  - The pass as a SubShader of its own at LOD 100, chosen with `Shader.maximumLOD` as PerfGpuBerserk does, drew a plain copy: no wave, no grayscale. Keeping the LOD lowered from the take-over to the end of the frame didn't change that.
  - Computing the wave on the CPU and passing every setting as vertex attributes drew the wave and the grayscale. But with BrightnessContrastGamma on, the screen was white. It was dropped once the material route worked.

**Look.**
- The game's two passes against the merged pass, in Vita3K.
  - Build `mrb-vita-20261129-1902-8c159ad3`, which has the final build's shader.
  - Screenshots are taken from outside, a few seconds apart.
- `docs/img/delirium/53-v3k-game-vs-merged.jpg` and `-2.jpg`: the same colours and the same ripple.
  - Mean saturation over the play area: game 22-27, merged 21-26, `pixel` 22-23.
  - The broken versions above, which drew no grayscale, read 45-54.
- `docs/img/delirium/53-v3k-wave-crop.jpg`: the background at 2x, game left, merged right.
- `docs/img/delirium/53-v3k-gamma70-game-vs-merged.jpg`: game and merged at GAMMA 70 (BrightnessContrastGamma on). Mean colour (R, G, B), game (7-10, 7-10, 15-18) against merged (5-14, 6-10, 13-17).
- `docs/img/delirium/53-pc-vs-v3k-merged.jpg`: the PC game (the reference, `tools/run_player.py`) and the merged pass in Vita3K.
- Build `mrb-vita-20261129-2036-bc4e8220` (0eb997d, after the review: fallback, settings cache, full-precision texcoords) was checked again in Vita3K (`s53-t7`). Merged, game and `pixel` alternate with the same saturation (merged 23.4-27.8, game 24.1-26.2, pixel 22.5-25.3).
  - At GAMMA 70, merged with BrightnessContrastGamma in the pass reads 14.6-14.8, game 12.1-15.0.
  - No exception, no `delirium failed` line.
- The final build, `mrb-vita-20261129-2116-8bd5e9cf` (e713b57: Amplitude read every frame, the pass component disabled until a take-over, master's #25 merged in), was checked in Vita3K too (`s53-t8`). Merged reads 23.5-27.4 and game 22.3-24.3, with no exception.

**On the console (2026-11-30, .151).**
- Build: `mrb-vita-20261129-2116-8bd5e9cf` (e713b57), installed 02:53:46-03:06:09.
- Runs in the same lock hold, to 03:27:24. Same flags and window as the table above.

| Run | setting | fps median (p10) | frame ms | prerender ms | render ms | postrender ms |
|---|---|--:|--:|--:|--:|--:|
| `s53-m0` | **merged** (the default; with `-mrb-threads 5 -mrb-gpu-probe 10`) | **59.9** (59.8) | 16.7 | 3.6 | 3.8 | 2.2 |
| `s53-mN` | merged, no profiling | **59.9** (56.9) | | | | |
| `s53-mN2` | merged, no profiling, again | 59.9 (59.5) | | | | |
| `s53-gN2` | the game's passes (`-mrb-gpu-delirium game`), no profiling | 30.0 (29.8) | | | | |
| `s53-m5` | merged at GPU 166 | 60.0 (59.8) | 16.7 | 4.3 | 2.9 | 2.2 |
| `s53-mB` | merged at GAMMA 90 (BrightnessContrastGamma in the pass) | 59.9 (59.8) | 16.7 | 3.8 | 3.7 | 2.2 |
| `s53-gB` | the game's passes at GAMMA 90 | 27.0 (26.9) | 37.0 | 4.8 | 16.2 | 0.4 |
| `s53-mP` | `pixel` (the wave per pixel, one pass) | 19.7 | | | | |

- **5-3 holds 60 fps through Delirium**, against 30.0 with the game's passes in the same hold.
- **GPU headroom.** At GPU 166 the frame stays at 16.7 ms, so the pass and the scene leave room on the GPU.
- **GAMMA 90.** With the option off 100 it is 59.9 against 27.0: BrightnessContrastGamma's own pass costs the game a further 3 fps.
- **`pixel` is slower than the game's two passes** (19.7 against 30.0), so psp2shaderperf's cycle counts don't rank these two exactly. `pixel` is for comparing only.
- **No exception** in any run, no `delirium failed` line, and no new crash dump. The newest dump is still 2026-11-25.
- `MRB_GPU delirium merged on Main Camera ... SetPass True` in each merged run, `merged off` at Delirium's end.
- At GAMMA 90 the pass switched to its BrightnessContrastGamma variant and back at GAMMA 100: `brightness-contrast-gamma True`, then `False`.
- **The save.** GAMMA went back to 100 before the 5-3 → 5-4 unlock saved it (`gamma test -> 100` at 98 s, `state ... option=100`). Every run passed `-mrb-difficulty 3`.
- **No console screenshots.**
  - vitacompanion answered every `screenshot` with "Error: out of memory." while the game ran, 16 times in `s53-mS`.
  - That run's live game/merged switches also landed in the Menu and Loading scenes: perf.py took the previous run's `MRB_START` line for this run's level start. Nothing in that run is used.
  - The looks are from Vita3K (above).

**Runs and installs.**
- Console, the playtest's state: `work/respawn/console-playtest`, `console-playtest-2` (pulled with the game running, then closed). The live A/Bs went through `work/respawn/live.py` (perf.txt and lights.txt switches, vitacompanion's fps).
- Console runs: `rs1-32-reload` (playtest build), `rs2-fix-sweep` (another agent's build, see above), `rs3-fix-sweep`.
- Installs on .151:
  - `mrb-vita-20261129-0629-f0b2501b.vpk` 06:34:27-06:46:58 (overwritten by another agent's install before its test ran);
  - `mrb-vita-20261129-0735-7f963154.vpk` 07:35:46-07:48:22, then `rs3-fix-sweep` in the same lock hold.
- Vita3K: instances 33 and 34. The playtest build is retitled MRBR00001, the fix MRBR00002 (`work/respawn/retitle.py`). Runs and screenshots are in `/opt/vita3k/out/rs-*` on green and in `work/respawn/shots`.
- After the review:
  - build `mrb-vita-20261129-0851-fdfd0608.vpk` (reference comparer, id-0 test) was installed 08:51:49-09:04:26, and `rs4-fix4-32` (5-3 into 5-4, then 3-2 from the menu) ran in the same lock hold: 3-2 59.9 fps (p10 57.0), 0 exceptions, no MRB_SCANS line (the destroyed roots went quietly through the null test);
  - in Vita3K, build `mrb-vita-20261129-0918-9ae36ffc.vpk` (the same, plus the report line) logs the two removals above, once each. After the 5-4 → menu load it has 0 exceptions, `12 UI animators active, 5 paused as hidden, 5 more given a canvas` in 1-1, and no image effect on the main camera.
- At the end the console was left with the game closed and args.txt empty.

## Sweep of every scene, again, on healthy registries (2026-11-29 afternoon, console .151, hard difficulty)

Measurement only, no code change.
This repeats the morning's sweep (above, invalidated) on a build with the registry fix ("Empty registries after a level change"), so every scene runs with working registries.

- **Build.** `mrb-vita-20261129-1209-92c4836f.vpk`, master b85feb4 (with #22 and #23), installed 12:09:47-12:20:31.
- **Flags.** The morning's, plus an explicit difficulty: `-mrb-sweep 75 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-fps-lock off -mrb-load-trace -mrb-difficulty 3`. No `-mrb-phases`, no `-mrb-threads`. ARM 444 / GPU 222.
- **Runs.** The scenes in build order, 1-45: `sw1129b-a` (1-15) and `sw1129b-b` (16-30) in the install's lock hold, then `sw1129b-c` (31-45).
- **Which build ran.** The console's install record (`work/vita/synced-MRBV00001.json`) was last written at 12:20:30, by this install. `which_build.py` can't tell this build from `1125-f1360bdf`: their global-metadata.dat is the same.
- **Columns.** The same as the morning's (`work/perf/sw-1129/sweep.py`): fps median (p10) of the 2-s beats from 4 s after the start, missed vsyncs, worst frame (median beat's), load.
- **Easy pass.** `sw1129b-e1` repeats the scenes under 55 fps (all but 7-2, a short passage) at `-mrb-difficulty 1`.
- **Survival ignores the difficulty.** `Survival.Start` sets `Toolbox.difficulty = 2`, so every Survival row is at normal, in this sweep and the morning's. The easy pass's Survival rows are repeats at the same setting.

| Scene | 11-27 (easy) | 11-29 morning (hard; † empty registries) | **now, hard** fps (p10) | missed vsyncs | worst frame ms (median beat) | load s | now, easy |
|---|--:|--:|--:|--:|--:|--:|--:|
| Tutorial (into 0-1) | 59.9 | 59.9 | **59.9** (59.8) | 7% | 2797 (24) | 25.9 | |
| Level 0-1 | 59.9 | 31.4 † | **59.9** (59.9) | 4% | 1394 (22) | 6.4 | |
| Level 1-Intro (into 1-1) | - | 56.0 † | **58.0** (13.2) | 28% | 1678 (61) | 2.2 | |
| Level 1-1 | 59.4 | 43.8 † | **59.9** (57.4) | 3% | 1376 (24) | 7.0 | |
| Level 1-2 | - | 17.5 † | **59.0** (42.8) | 10% | 85 (30) | 8.5 | |
| Level 1-3 | - | 29.9 † | **59.9** (57.5) | 1% | 75 (26) | 6.7 | |
| Level 2-1 | 59.8 | 46.0 † | **59.9** (59.9) | 0% | 52 (19) | 9.1 | |
| Level 2-2 | 22.8 | 14.1 † | **48.8** (19.3) | 24% | 78 (38) | 8.9 | 40.8 (21.7) |
| Level 2-3 | - | 20.6 † | **43.9** (40.6) | 25% | 106 (37) | 6.3 | 44.9 (42.5) |
| Level 3-1 | 40.5 | 40.9 † | **59.9** (56.6) | 2% | 73 (24) | 9.9 | |
| Level 3-2 | 53.5 | 32.8 † | **59.9** (59.9) | 0% | 38 (19) | 7.5 | |
| Level 3-3 | - | 23.3 † | **55.5** (51.4) | 7% | 67 (37) | 8.2 | |
| Level 3-4 | - | 38.9 † | **59.9** (59.9) | 0% | 32 (20) | 8.1 | |
| Level 4-1 | - | 26.5 † | **46.5** (44.2) | 18% | 52 (38) | 6.0 | 46.0 (44.5) |
| Level 4-2 | - | 31.7 † | **59.9** (59.9) | 0% | 44 (21) | 8.2 | |
| Level 4-3 | 59.5 | 59.9 | **59.9** (59.5) | 0% | 39 (27) | 29.6 | |
| Level 4-4 | - | 28.2 | **45.0** (31.4) | 26% | 93 (39) | 7.7 | 29.4 (20.9) |
| Level 5-1 | - | 59.9 | **59.9** (59.8) | 0% | 48 (28) | 4.7 | |
| Level 5-2 | 45.3 | 59.9 | **59.9** (55.5) | 3% | 42 (28) | 9.0 | |
| Level 5-3 (into 5-4) | - | 30.0 | **30.0** (29.5) | 52% | 2356 (40) | 8.6 | 30.2 (4.0) |
| Level 5-4 | - | 30.0 † | **59.9** (59.4) | 3% | 1092 (24) | 7.7 | |
| Level 5-5 | 27.7 | 14.8 † | **38.0** (31.7) | 32% | 188 (44) | 7.7 | 40.9 (34.1) |
| Level 6-1 | 55.6 | 31.9 † | **56.0** (53.5) | 7% | 71 (37) | 10.2 | |
| Level 6-2 | - | 24.4 † | **52.9** (30.4) | 19% | 67 (38) | 9.6 | 55.0 (31.6) |
| Level 6-3 | - | 30.0 † | **58.0** (27.8) | 17% | 143 (36) | 7.3 | |
| Level 7-1 | 59.5 | 43.0 † | **59.9** (55.4) | 3% | 64 (29) | 7.4 | |
| Level 7-2 (into 7-3) | - | 22.2 † | **33.4** (0.2) | 47% | 4415 (812) | 4.0 | |
| Level 7-3 | - | 19.0 † | **43.6** (42.5) | 28% | 1063 (37) | 9.1 | 40.8 (38.2) |
| Level 7-4 (into 8-1) | - | 59.9 † | **59.9** (2.5) | 31% | 4343 (22) | 3.0 | |
| Level 8-1 | 45.5 | 18.2 † | **43.6** (42.5) | 27% | 1258 (38) | 10.8 | 48.5 (45.5) |
| Level 8-2 | - | 59.9 | **59.4** (53.4) | 3% | 361 (35) | 29.8 | |
| Level 8-3 | - | 54.9 | **40.4** (14.0) | 40% | 186 (46) | 7.6 | 48.1 (34.0) |
| Level 8-4 | - | 59.9 | **59.9** (58.4) | 1% | 37 (27) | 10.1 | |
| Level 8-5 | 37.9 | 58.4 | **59.0** (53.3) | 4% | 58 (31) | 10.1 | |
| Level 8-6 (into Menu) | - | 59.9 | **59.9** (59.6) | 5% | 2175 (35) | 2.6 | |
| Survival 0 | - | 41.1 † | **59.9** (59.9) | 0% | 64 (21) | 6.9 | |
| Survival 1 | - | 39.8 † | **59.9** (58.6) | 1% | 368 (26) | 8.4 | |
| Survival 2 | - | 28.9 † | **54.0** (48.0) | 12% | 42 (36) | 8.1 | 55.9 (55.4), same difficulty |
| Survival 3 | - | 42.9 † | **56.0** (53.5) | 6% | 41 (36) | 7.3 | |
| Survival 4 | - | 20.5 † | **59.9** (59.9) | 0% | 51 (23) | 9.3 | |
| Survival 5 | - | 49.2 † | **59.9** (59.4) | 1% | 49 (27) | 8.1 | |
| Survival 6 | - | 19.8 † | **39.1** (38.5) | 28% | 56 (38) | 7.8 | 23.0 (16.8), same difficulty |
| Survival 7 | - | 34.1 † | **59.9** (59.2) | 1% | 44 (25) | 6.5 | |
| Survival 8 | - | 27.9 † | **59.9** (59.9) | 0% | 59 (25) | 7.2 | |
| Survival 9 | - | 49.7 † | **59.9** (59.9) | 0% | 46 (21) | 6.0 | |

The morning's 4-4 and 8-3 rows carry no † but differ by 15-17 fps. The bot's fights differ between runs, and the easy pass shows by how much (below).

**What the fault cost.** With working registries, 32 of the 45 scenes hold 55 fps or more on hard, against 10 in the morning.
- 0-1, 1-1, 1-2, 1-3, 2-1, 3-2, 3-4, 4-2, 7-1, Survival 0, 1, 4, 5, 7, 8 and 9 hold 59-60.
- 3-1 holds 59.9 as well, against 40.9 in the morning. Both builds have the snow work of 11-28, so the morning's 3-1 was the fault too.
- The scenes that ran healthy in the morning (the Tutorial, 4-3 to 5-3, 8-2, 8-4 to 8-6) agree within 1 fps, except 4-4 and 8-3 (the bot's fights, below).
- So the morning's "the fight levels fell on hard" was the fault. Hard costs fps only where crowds gather, in 2-2, 5-5 and 8-3.

**Registries after every transition.** `work/perf/sw-1129b/health.py` splits each log at MRB_START.
- In every level of every run, PerfUi found 12-16 UI animators (4 in the 1-Intro passage) (`N UI animators active, M paused as hidden`; never the fault's `0 active, 0 paused`).
- PerfGpu turned the neutral BrightnessContrastGamma off (`MRB_GPU bcg off`), and PerfLights found the scene's lights (2-94).
- That holds after the game's own transitions too: Tutorial → 0-1, 1-Intro → 1-1, 5-3 → 5-4, 7-2 → 7-3, 7-4 → 8-1, and 8-6 → Menu, each followed by another load.

**MRB_SCANS lines,** one at each stale kept root, once each, then nothing:

| Run | at | line |
|---|---|---|
| `sw1129b-a` | 144.6 s, in Level 0-1 (after the Tutorial → 0-1 → menu loads) | `removed a destroyed kept root: Player1 (-15948), id now 0 (collecting BrightnessContrastGamma in Level 0-1; 1 kept roots left)` |
| `sw1129b-b` | 517.2 s, 5-4 → menu | `Player1 (-42350)` and `AllyOld (68266)`, `collecting CanvasGroup in Loading` |
| `sw1129b-b` | 1163.7 s, 7-3 → menu | `Player1 (-91704)` |
| `sw1129b-b` | 1345.1 s, 8-1 → menu | `Player1 (-107540)` |
| `sw1129b-c` | 485.6 s, 8-6 → menu | `Player1 (-59586)`, `collecting BrightnessContrastGamma in Menu` |
| `sw1129b-e1` | 515.8 s, 5-4 → menu | `Player1 (-48460)` and `AllyOld (70928)` |

No `MRB_SCANS dropped ...` line, so no collect threw.

**Exceptions** (repeats counted from the log's `(the line above N more times)`):

| Run | morning (`sw1129-*`) | **now** |
|---|--:|--:|
| a (1-15) | 380 message-less + 59 null checks | **148 null checks** (0-1: 5; 4-1: 143) |
| b (16-30) | 6185 message-less | **0** |
| c (31-45) | 260 message-less + 1 null check | **1 null check** (Survival 7) |
| e1 (easy pass) | - | 144 null checks (4-1); 6 message-less (the end of 2-3) |

- **The fault's exceptions are gone.** It threw `NullReferenceException` with no message, every frame in 7-3 and 8-1. In b and c there are none.
- **"Null checks"** are IL2CPP's own (`NullReferenceException: A null value was found where an object instance was required.`), from game or port code. They come with the morning's sweep and with the 11-27 sweep (`sw1127-a`: 4 in 0-1), so they predate the registries.
  - **4-1:** a burst of 143-144 over 3 s, 5.4 s after the level starts, in the frame the bot takes player 1 (`MRB_AUTOPLAY leading Player1`). It happens in every run that visits 4-1: `sw1129b-a`, `sw1129b-e1`, and the morning's `sw1129-a` (51). Not traced; no stack in the console's log.
  - **0-1:** 5 at 128-131 s, just after the Tutorial leads into it; 4 in `sw1127-a` at the same point.
  - **Survival 7:** one.
- **The 6 message-less ones in the easy pass** come at 238.1-238.9 s. That is the sweep's end of 2-3, in the Boss2 fight (the bot's `controls=False`), as the sweep loads the menu. PerfUi had just counted 9 UI animators, and the next level was healthy, so this isn't the registry fault. They came once, and not in the hard run's 2-3.
- No new crash dump (newest still 2026-11-27 04:07).

**The easy pass: the bot's path matters more than the difficulty.**
- 2-2 (48.8 hard, 40.8 easy) and 4-4 (45.0, 29.4) ran slower on easy.
- Survival 6, at the same difficulty both times, gave 39.1 and 23.0.
- Only 8-1 (+4.9) and 8-3 (+7.7) rose clearly: 8-3 on easy had up to 15 enemies near the bot, against 32 on hard.
- One 75-s pass of the bot can move a fight scene by 15 fps. Scenes within 5 fps of each other below don't rank firmly.

**Under 55 fps on hard, slowest first.** Two kinds of evidence:
- **Enemies.** `work/perf/sw-1129b/crowd.py` sorts each scene's beats by the bot's enemy count (MRB_AUTOPLAY `targets=`, every 10 s). A scene at 60 with none near and slow in fights is limited by its fights. One slow with none near is limited by the scene.
- **Earlier profiles.** The 2026-11-27/28 profiled runs named, for the scenes they covered.

Nothing here was profiled (no `-mrb-phases`). perf.txt's CPU samples are single moments, and the main thread moves between cores, so they aren't used.

| # | Scene | morning | **now** | easy | fps, none near / 1-3 / 4+ | most enemies | likely limit |
|--:|---|--:|--:|--:|---|--:|---|
| 1 | 5-3 | 30.0 | **30.0** | 30.2 | 30.5 / 30.0 / - | 3 | **The scene, not the fight.** A flat 33 ms frame for the whole Delirium sequence: two 2-s beats at 49 fps, then 29.5-30.8 to the end. The same healthy in the morning and on easy. keep-rt learned two sets of image effects in its first 3 s (11 temporary textures, some 960x960). Likely the GPU and the effects; to profile first. |
| 2 | 5-5 | 14.8 † | **38.0** | 40.9 | 59.4 / 33.7 / - | 1 near (35 in the level) | CPU: the crowd, 35 characters (11-27, crowds rounds 1-2) |
| 3 | Survival 6 | 19.8 † | **39.1** | 23.0 (same difficulty) | 53.5 / 39.1 / - | 3 | CPU in the waves (slow with enemies near). An unzoomed scene (11-27's list), so the GPU may share it. |
| 4 | 8-3 | 54.9 | **40.4** | 48.1 | 59.9 / 41.6 / 24.9 | 32 | **CPU: crowd size.** The one scene where the bot met 15-32 enemies at once. The morning's run met fewer. |
| 5 | 7-3 | 19.0 † | **43.6** | 40.8 | 44.5 / 43.6 / - | 3-5 | **The scene.** The same 44 with no enemy near and on easy: the arena's spectators (CPU, 11-28) and the background fill (2-3 fps, GPU). 43.3 in `s4-sweep` (11-28). |
| 6 | 8-1 | 18.2 † | **43.6** | 48.5 | 55.0 / 43.5 / 43.5 | 6 | list8 lighting: the main thread waits for the render thread (11-27, prerender 6.7 ms), plus the fights. 46.0 in `rs3-fix-sweep`. |
| 7 | 2-3 | 20.6 † | **43.9** | 44.9 | 46.5 / 43.4 / - | 2 | **The scene.** 46 with none near, the same on easy. An unzoomed scene, like 8-5, which was GPU-bound by its pixels (11-27). A guess: GPU. |
| 8 | 4-4 | 28.2 | **45.0** | 29.4 | 52.5 / 41.9 / - | 3-4 | Fights (slower with enemies near); 29.4 on the easy pass, so the bot's path. Not profiled. |
| 9 | 4-1 | 26.5 † | **46.5** | 46.0 | 59.8 / 46.3 / 43.6 | 5 | CPU in fights (60 with none near) |
| 10 | 2-2 | 14.1 † | **48.8** | 40.8 | 47.0 / 56.0 / 49.5 | 8 (12 easy) | CPU: the opening crowd's characters and weapons (11-27: main thread 94-98%; crowds rounds 1-2) |
| 11 | 6-2 | 24.4 † | **52.9** | 55.0 | 53.5 / 46.2 / - | 1 | Mostly the scene (53.5 with none near), lower in fights. Not profiled. |
| 12 | Survival 2 | 28.9 † | **54.0** | 55.9 (same difficulty) | 55.4 / 54.0 / - | 3 | Near the line: the scene (55 with none near) |

7-2 (33.4) is a 4-s passage into 7-3; its beats are the load, not play.

**Next.**
- **A profiled pass** (`-mrb-phases -mrb-threads 5`, and a GPU-clock A/B, `-mrb-gpu-mhz`) of 5-3, 2-3, 7-3 and 6-2, the scenes slow without a fight, to settle CPU against GPU.
  - 5-3 first: it runs a steady 30 whatever happens, so one A/B of the clock or `-mrb-disable-fx` should show what holds it.
- **8-3 and 5-5:** the crowd cost per character (crowds rounds 1-2), now the main limit in fights on hard.
- **4-1's burst** of null checks when the bot takes player 1: trace it in Vita3K.
- **A second pass** of the fight scenes, to average out the bot's path before ranking them closely.

**The save.** The easy pass saved `difficulty` 1 into `Savegame.nekro` (byte 0x570), at the 5-3 → 5-4 unlock (Toolbox.UnlockLevel saves).
- A sweep without `-mrb-difficulty` plays at the save's value. So `sw1129b-d3b` (`-mrb-sweep 75 -mrb-sweep-list 5-3 -mrb-difficulty 3`, 14:39-14:44) saved 3 again, and its pull reads 03.
- A 20-s 5-1 run before it (`sw1129b-d3`, no unlock) left it at 1.

**Runs and install.**
- Install on .151: `mrb-vita-20261129-1209-92c4836f.vpk` 12:09:47-12:20:31, then `sw1129b-a` and `-b` in the same lock hold (to 13:25:59).
- Later holds, without a reinstall: `sw1129b-c` 13:26-13:59, `sw1129b-e1` 13:59-14:33, `sw1129b-d3` and `-d3b` 14:34-14:44.
- Runs: `work/perf/runs/sw1129b-*`. Scripts (`hold1-3.sh`, `health.py`, `crowd.py`, `cpu.py`) and outputs: `work/perf/sw-1129b/`.
- No crash. At the end the console has this build installed, the game closed and args.txt empty.

## The null checks in 4-1 and 0-1 (2026-11-29 evening, console .151)

The healthy re-sweep (above) still logged IL2CPP null checks ("A null value was found where an object instance was required."): 143-144 in Level 4-1 over 3 s, from the frame the bot first leads, 5 in Level 0-1 (4 in the 11-27 sweep), and 1 in Survival 7. The PS Vita player logs them with no stack.

**Where they come from.** A measurement build (`MRB_EXC_TRACE=1`, docs/diag.md `-mrb-exc-trace`) keeps a stack of the game's open calls, so the log names the throw site. Build `mrb-vita-20261129-1712-1f32424d.vpk` (master a486df6 plus the trace), run `exc41-t1` (`-mrb-sweep 90 -mrb-sweep-list 1,14`, Tutorial into 0-1, then 4-1, the re-sweep's other flags, `-mrb-exc-trace`):

| Scene | exceptions | thrown in |
|---|--:|---|
| Level 4-1 | 145 | `Player.Update > Player.UpdateAI > Player.DetectTarget`, one a frame |
| Level 0-1 | 4 | `Character+<Punch>c__Iterator13.MoveNext` (the `Punch` coroutine) |

Both are the game's own code. The only reads in them that can be null are `collider.transform.parent.GetComponentInChildren<T>()` of a hit collider:
- `Player.DetectTarget` is the bot's look ahead. With no target, `UpdateAI` calls it every frame after `FollowPlayer`, and it linecasts ahead (GroundHitbox, Destructible and Interactible layers, and GroundHitbox along the move). Each hit that `IsEnemy` accepts is looked up in its parent: `collider.transform.parent.GetComponentInChildren<Enemy>()`, and `<Player>` for the move. A hit with no parent throws, and the rest of the look ahead (`target_near`, the weapon search) is skipped that frame. In 4-1 that lasts from the bot's first lead until the camera lock at x 18 turns its controls off, the 3 s of the burst.
- `Character.Punch` does the same for a weapon it touches and for the gun path. It has its own test (`else if (collider.transform.parent == null) continue;`), but only on the enemy path. So the game's authors knew such hits exist.
- The rewritten `DetectTarget` calls no port code that could be null (only `PerfCache.NameToLayer`), and the trace leaves no game call inside it open.

Only an AI player runs `DetectTarget` (`InitAI`, `UpdateAI`, `ManageAI`): the test bot, or a co-op bot added at PLAYER SELECTION. `Punch` runs for every character.

**Not reproduced off the console.** The PC copy (`-mrb-level 4-1`, `-mrb-sweep-list 2,14`) and Vita3K (instance 37: `-mrb-level 4-1`, `-mrb-sweep-list 2-3,4-1`, and 4-1 with the re-sweep's exact flags) threw none. The 11-25 console run `long28` took the bot down the same path in 4-1 (leading at +6.1 s, the camera lock at x 18) with none either. So it depends on something the console has and they lack; the `MRB_GUARD parentless` lines below name the object.

**The fix** (`GuardGameNulls`, Guards.cs):
- Three of the four reads go through `Guards.InParent<T>(transform, site)`: both in `DetectTarget`, and `Punch`'s weapon touch. It returns the parent's component as before, and null for a collider with no parent. Each caller skips a null: `DetectTarget` continues on a null `Enemy` or `Player`, and `CheckWeaponTouched` returns on a null weapon.
- `Punch`'s `char_script` read is not guarded, because a null there isn't skipped: it falls into the loop's last `else`, which shakes the camera and calls `char_script.HurtReal(...)`. Instead the gun path (a non-enemy hit by an enemy holding a gun), which branched past the game's own `parent == null` test, now branches to that test. A parentless hit then continues on both paths, as the game does for an enemy hit.
- A guarded hit counts as `MRB_GUARD first <site> parentless hit`, and the first hit of each object at each site logs what it is: `MRB_GUARD parentless <site>: <name> tag= layer= scene= at x,y children= components=`. The gun path's parentless hits aren't logged: they take the game's test.
- A hit collider whose parent exists but has no `Character` still reaches `HurtReal` on null on either path, as in the game; that wasn't seen and isn't changed.

**Also:**
- with `-mrb-phases`, an uncaught exception now names the Unity message it left (`MRB_PHASES thrown in ...`);
- `MRB_EXC_TRACE=1` / `-mrb-exc-trace` gives the full managed stack in a measurement build.

**Survival 7's one** was not traced; it came once in `sw1129b-c` (1186.9 s, in a fight), and the confirmation run below includes Survival 7.

**Runs and installs.**
- Trace build `mrb-vita-20261129-1712-1f32424d.vpk` (a486df6 + the trace, `MRB_EXC_TRACE=1`), installed on .151 in the hold of `exc41-t1` (17:1x-17:31).
- Fix build `mrb-vita-20261129-2009-f526a728.vpk` (5cfb074, no trace; a copy in `work/exc41/`). The first fix build, `1747-42fdc99c` (608927c), guarded Punch's `char_script` read too and was never installed.
- Vita3K: the re-sweep's build (`92c4836f`) as MRBZ00001, instance 37 (runs `out/exc41-v1..v3.log` on green).
- PC copy: `work/exc41/pc` (hard links of `work/pcgame/mrb`, with its own Managed, globalgamemanagers and save).
- Scripts and logs: `work/exc41/`.

**Confirmation on the console: not run yet.** The first fix build's install and run (`exc41-f1`: Tutorial into 0-1, 4-1, Survival 7, the re-sweep's flags) got the device lock three times from 18:05 to 18:46, and each time the install stopped at connect: vitacompanion answered neither FTP (1337) nor commands (1338). From 18:49 to 19:41 `vita.py status` gave `FTP 1337 answers; commands 1338: no answer` every 4 minutes. Nothing was installed, so the console still has the trace build `1f32424d`, the game closed, and args.txt empty (written in `exc41-t1`'s hold). At 20:1x it still answered no commands. The after-counts and the `MRB_GUARD parentless` lines need that run (`work/exc41/scripts/hold2.sh`, now with build `2009-f526a728`), once vitacompanion is restarted on the console.

## Level 5-3's Delirium (2026-11-29 evening, console .151 and Vita3K)

5-3 was the 11-29 sweep's slowest scene. It held a flat 33 ms frame (30.0 fps) through the whole Delirium sequence, with or without a fight, on hard and on easy.
**The cause: Colorful's Wiggle effect in its Complex mode, a full-screen pass of 142 GPU cycles a pixel.**
The fix, `-mrb-gpu-delirium merged` (PerfGpuDelirium.cs, on by default on the PS Vita), draws Delirium's effects as one pass of 4 cycles a pixel.

**What Delirium draws.** `Delirium` (the game's script) turns on two image effects on the main camera for the whole sequence.
- **Grayscale** at Amount 0.5: 7 cycles a pixel.
- **Wiggle**, Complex mode, Frequency 12, Amplitude 0.01: each pixel reads the frame at uv plus a wave offset.
  - psp2shaderperf: 142 cycles a pixel. The offset takes eight sines and cosines, and the texture read depends on it.
  - At about 0.15 ms per cycle a pixel over the screen (docs/gpu.md), that is about 20 ms of GPU a frame for this one pass.
- Delirium also fades in four full-screen "FrigoCrise" backgrounds over the level's own (`-mrb-gpu-probe`: fill 1.4 → 2.6 screens).
- The same script runs Level 8-2's Delirium.

**Where the time goes.**
- Console .151, build `mrb-vita-20261129-1703-470c819f` with `-mrb-gpu-delirium game` (master's behaviour).
- Flags: `-mrb-level 5-3 -mrb-autoplay -mrb-god -mrb-heartbeat 1 -mrb-fps-lock off -mrb-difficulty 3 -mrb-phases`.
- Beats from 6 s after the start to the end of the fight: 25-44 s a run (`work/scene53/delirium.py`).

| Run | setting | fps median (p10) | frame ms | prerender ms | render ms |
|---|---|--:|--:|--:|--:|
| `s53-g0` | the game's (with `-mrb-threads 5 -mrb-gpu-probe 10`) | **30.0** (29.5) | 33.4 | 19.2 | 3.9 |
| `s53-gN` | the game's, no profiling | 30.0 (29.5) | | | |
| `s53-g1` | Wiggle kept off (`-mrb-disable-fx Wiggle`) | **59.9** (59.9) | 16.7 | 5.6 | 3.3 |
| `s53-g2` | Grayscale kept off | 31.4 (30.4) | 31.8 | 15.2 | 7.0 |
| `s53-g3` | both kept off | 59.9 (59.9) | 16.7 | 5.7 | 3.1 |
| `s53-g4` | ARM 333 instead of 444 (`-mrb-cpu-mhz 333`) | 29.6 (29.4) | 33.8 | 15.1 | 6.7 |
| `s53-g5` | GPU 166 instead of 222 (`-mrb-gpu-mhz 166`) | 22.7 (22.1) | 44.1 | 27.5 | 4.6 |
| `s53-g6` | the FrigoCrise backgrounds hidden (`-mrb-gpu-hide FrigoCrise`) | 31.9 (31.2) | 31.4 | 15.1 | 5.5 |

- **GPU-bound.** The main thread waits 15-19 ms of each frame in prerender for the render thread.
  - Slowing the ARM by a quarter changes nothing.
  - Slowing the GPU by a quarter stretches the frame by a third (33 → 44 ms), as the clocks predict.
- **No vsync cliff.** At GPU 166 the frame is 44 ms, so at 222 the GPU needs about 33 ms. The flat 30 fps is the GPU's real time, not a frame just over 16.7 ms rounded up.
- **All of it is Wiggle.**
  - Without Wiggle the frame is 16.7 ms, with Grayscale still on.
  - Without Grayscale it stays at 30 fps.
  - The second background costs little: 31.9 fps with it hidden.

**The change: `-mrb-gpu-delirium game|merged|pixel`.**
- PerfGpuDelirium.cs. PerfGpu.cs reads the flag, also live from lights.txt. The PS Vita default is `merged`.
- **One pass.** Just before the main camera culls, while the game has Wiggle enabled, PerfGpuDelirium disables Wiggle and Grayscale for that render. It then draws one pass from their current settings.
  - At the end of the frame their enabled flags are put back, so Delirium's script and Wiggle's own timer see the game's state. PerfGpuBerserk works the same way.
- **The wave at a grid's vertices.** The offset is a smooth function of uv, about two waves across the screen. So the pass draws a 40 x 22 grid over the screen and computes the game's offset at its vertices.
  - Each pixel then does one plain texture read and the grayscale mix.
  - Cost: 4 cycles a pixel, against 7 + 142 for the game's two passes, and one render target less.
  - Accuracy: the interpolated wave is off by at most 0.6 px against the game's per-pixel one. Computed over the screen at 9 moments, it is 0.57 px at most per axis, 0.62 px p99 for both axes together.
  - A 32-column grid would be off by 0.8 px and a 48-column one by 0.4 px. `-mrb-gpu-delirium-grid <columns>` sets it.
  - `pixel` computes the wave per pixel in the same single pass (136 cycles), for comparing.
- **BrightnessContrastGamma.** With the GAMMA option off 100 that effect is on too, after Wiggle on every camera. The pass applies it last, as the game does (20 cycles a pixel with it).
- **Other effects.** The main camera's effects come in the same order in every scene. Read from the scenes with `work/scene53/camorder.py`:
  - SunshaftEffect, Blur, FisheyeEffect, GlitchEffect, ColorCorrectionRamp, (Pixelate), Grayscale, Levels, Wiggle, Colorful's Glitch, RGBSplit, BrightnessContrastGamma, AnalogTV, LensDistortionBlur; LoFiPalette after them in 8-5.
  - The merged pass runs last. The effects before Grayscale (a pulse's sun shafts, Blur and Fisheye) keep their place, so a pulse during Delirium stays merged.
  - Any other effect between or after them that is on leaves the frame to the game's passes, so their order stays the game's. `MRB_GPU delirium: <type> is on after Wiggle ...` logs it once per type. These are:
    - Levels (a flashbang);
    - RGBSplit (Nekro's ending);
    - LensDistortionBlur and PerfGpuBerserk's pass (Berserk);
    - AnalogTV, the CRT option.
  - **CRT.** A player with DISPLAY at CRT keeps the game's passes, and 30 fps, through Delirium.
    - AnalogTV comes last but for LensDistortionBlur, and it is a pass of its own of 72 cycles a pixel (docs/gpu.md), so merging the rest under it would still leave a heavy pass.
    - It could be added to the merged pass as BrightnessContrastGamma was. That is not done here: it isn't a few lines.
- **The shader.** The pass is a third Pass in the game's own SubShader of `Hidden/Colorful/Wiggle` (`tools/shaders/vita_gpu.py`). The game's two passes are untouched.
  - It is drawn with `SetPass(2)` in GL's immediate mode, as Blit draws its quad.
  - One material per camera, destroyed with the camera.
- **If the pass can't be drawn on a camera** (SetPass fails, or anything throws while taking over or drawing), the frame is copied as it is. That camera then goes back to the game's passes for the rest of the scene, and a new camera in the next scene tries again. `MRB_GPU delirium failed on <camera> ...` logs it once.
  - A build whose Wiggle shader lacks the pass turns the switch to `game` for the session, until lights.txt sets it again.
- **Reflection.** The settings the game animates are read every frame: Wiggle's Timer, Frequency and Amplitude, and Grayscale's Amount.
  - Wiggle's own Update advances Timer, Delirium fades Frequency, and CameraZoom lowers Amplitude by 0.1/s through the bad ending's final death.
  - The others are read every 30 frames, at a take-over's start and when BrightnessContrastGamma comes on: four boxed values a frame instead of about thirteen.
- **What didn't work.**
  - Each was seen in Vita3K; the first also on the PC copy.
  - The PC checks used `-mrb-gpu-delirium-test-shader`, a test aid that draws the grid with another shader's pass 0.
  - `Graphics.DrawMeshNow` of a grid mesh drew nothing on the screen: it ignores `GL.LoadOrtho` and uses the camera's matrices.
  - Taking the uv from the vertex position in the shader gave a screen of one colour: the PS Vita's immediate mode hands the vertex program other coordinates. The grid now carries texture coordinates.
  - The pass as a SubShader of its own at LOD 100, chosen with `Shader.maximumLOD` as PerfGpuBerserk does, drew a plain copy: no wave, no grayscale. Keeping the LOD lowered from the take-over to the end of the frame didn't change that.
  - Computing the wave on the CPU and passing every setting as vertex attributes drew the wave and the grayscale. But with BrightnessContrastGamma on, the screen was white. It was dropped once the material route worked.

**Look.**
- The game's two passes against the merged pass, in Vita3K.
  - Build `mrb-vita-20261129-1902-8c159ad3`, which has the final build's shader.
  - Screenshots are taken from outside, a few seconds apart.
- `docs/img/delirium/53-v3k-game-vs-merged.jpg` and `-2.jpg`: the same colours and the same ripple.
  - Mean saturation over the play area: game 22-27, merged 21-26, `pixel` 22-23.
  - The broken versions above, which drew no grayscale, read 45-54.
- `docs/img/delirium/53-v3k-wave-crop.jpg`: the background at 2x, game left, merged right.
- `docs/img/delirium/53-v3k-gamma70-game-vs-merged.jpg`: game and merged at GAMMA 70 (BrightnessContrastGamma on). Mean colour (R, G, B), game (7-10, 7-10, 15-18) against merged (5-14, 6-10, 13-17).
- `docs/img/delirium/53-pc-vs-v3k-merged.jpg`: the PC game (the reference, `tools/run_player.py`) and the merged pass in Vita3K.
- Build `mrb-vita-20261129-2036-bc4e8220` (0eb997d, after the review: fallback, settings cache, full-precision texcoords) was checked again in Vita3K (`s53-t7`). Merged, game and `pixel` alternate with the same saturation (merged 23.4-27.8, game 24.1-26.2, pixel 22.5-25.3).
  - At GAMMA 70, merged with BrightnessContrastGamma in the pass reads 14.6-14.8, game 12.1-15.0.
  - No exception, no `delirium failed` line.
- The final build, `mrb-vita-20261129-2116-8bd5e9cf` (e713b57: Amplitude read every frame, the pass component disabled until a take-over, master's #25 merged in), was checked in Vita3K too (`s53-t8`). Merged reads 23.5-27.4 and game 22.3-24.3, with no exception.

**On the console: pending.** The console stopped answering at 19:17, before the final build could be installed. vitacompanion and FTP time out, and it needs a restart by hand.
- **What to expect.** The merged pass costs less than Grayscale's own pass: 4 cycles against 7, with one render target either way. With Wiggle off and Grayscale on, the frame is 16.7 ms (`s53-g1`, 59.9 fps). So 5-3 should hold about 60 fps through Delirium.
- **The session is ready as one lock hold:** `bash work/scene53/console/run-hold2.sh`. It installs `work/scene53/vpk/mrb-vita-20261129-2116-8bd5e9cf.vpk`, then runs:
  - merged, profiled and plain;
  - the game's passes;
  - `pixel`;
  - merged at GPU 166;
  - merged and game at GAMMA 90, set back to 100 before the 5-3 → 5-4 unlock saves the option.
  - It then prints the table (`work/scene53/delirium.py`).

**Runs and installs.**
- **Install on .151:** `mrb-vita-20261129-1703-470c819f.vpk` (da3886e), 17:31:40-17:44:19.
  - This is an early version whose merged pass drew nothing, so every run used `-mrb-gpu-delirium game`.
  - `s53-g0`-`g6` and `gN` ran in the same lock hold, to 18:03:45.
  - At the end the game was closed and args.txt empty.
- **Attempted install** of `mrb-vita-20261129-1902-8c159ad3.vpk` at 19:17:10: the console didn't answer, and nothing was sent.
- **Install on .151:** `mrb-vita-20261129-2116-8bd5e9cf.vpk` (e713b57), 2026-11-30 02:53:46-03:06:09.
  - `s53-m0`, `mN`, `gN2`, `mP`, `m5`, `mB`, `gB`, `mN2` and `mS` ran in the same lock hold, to 03:27:24 (`work/scene53/console/run-hold2.sh`, log `console/hold2.log`).
  - At the end the game was closed, args.txt empty and the lock released.
- **The console's save is unchanged.** Every run passed `-mrb-difficulty 3`. The GAMMA runs set the option back to 100 before the unlock saved it.
- **Files.**
  - Runs: `work/perf/runs/s53-*`.
  - Scripts and pictures: `work/scene53/`. That is `console/hold1.sh`, `hold2.sh` and `run-hold2.sh`, `delirium.py`, `v3k-live.sh` for the live Vita3K A/Bs, and the folders `v3k/` and `pcruns/`.
- **Vita3K:** instance 31, with the builds retitled MRBY00001 (`work/scene53/retitle.py`). Runs are in `/opt/vita3k/out/s53-*` on green.

## Berserk at about 25 fps, and the merged pass that never drew (2026-11-29; console numbers pending)

The user's playtest (build `mrb-vita-20261129-1209-92c4836f`, master b85feb4) dropped to about 25 fps in Berserk, in Levels 3-1 and 3-2. The log shows `MRB_GPU berserk merged on` for each of the two Berserks there (t=219.6 s and t=496.3 s, 10 s each).

**What Berserk turns on** (`GameManager.ActiveBerserk`, `CameraZoom.ActiveBerserk`, `Player.ActivateBerserk`):
- **Three camera effects:** GlitchEffect, ColorCorrectionRamp (the FxColorRamp grade) and LensDistortionBlur, whose Distortion swings between 0 and -0.2.
  - The PS Vita default `-mrb-gpu-berserk merged` (PerfGpuBerserk.cs, docs/gpu.md) was meant to draw them as one pass of about 37 cycles a pixel.
  - Either way, the camera renders into a texture, and a full-screen pass covers every pixel in every frame: about 5-7 ms of GPU by docs/gpu.md's estimate.
  - In 3-1 and 3-2, whose frames already take 25-33 ms, that is the step to about 25 fps.
- **The merged pass never drew on the PS Vita.** It was a SubShader of its own at LOD 100 of `Hidden/Colorful/LensDistortionBlur`, chosen with `Shader.maximumLOD`. The PS Vita player didn't select it: `Graphics.Blit` took the game's SubShader, so `merged` (and `lite`) drew the game's lens blur with the merged pass's parameters, without the ramp or the glitch.
  - Vita3K shows it: no red grade in `merged` or `lite`, the green channel as high as with no effect at all (`docs/img/berserk/12-v3k-merged-before-after-fix.jpg`, left).
  - PR #28 found the same route drawing a plain copy for Delirium (the memory note on custom passes).
  - So master's Berserk on the console has most likely been the lens blur alone: no red, no glitch, at about the blur's cost. The playtest's 25 fps was that blur pass and the camera's copy.
  - **Fixed here.** The merged pass is now a second Pass (pass 1) of the game's own SubShader, drawn with `Graphics.Blit(..., 1)`.
  - **The game's own blur is pinned to pass 0.** `Colorful.LensDistortionBlur.OnRenderImage` blits without a pass index, which draws every pass of the shader. With the passes appended it drew the 8-tap blur, then the 3-tap merged pass over it, then the tint, so `game` mode (and every fallback to it) changed and cost about three passes (Vita3K, build `2018-744877bf`: 33.1 fps). The rewriter's `PinLensBlurPass` (PerfGpuPasses.cs) gives that call pass 0.
  - **Order.** The merged pass runs last on the camera, after BrightnessContrastGamma and AnalogTV, where the game runs the ramp and glitch before them. While BrightnessContrastGamma changes the picture (GAMMA off 100) or AnalogTV is on (the CRT option), `merged` and `lite` keep the game's passes (`MRB_GPU berserk merged: ... is on, the game's passes this Berserk`). `tint` draws before every image effect, as the ramp does, so it stays.
- **Smaller costs:**
  - three afterimage sprites per player (`TrailEffect`, a coroutine a frame);
  - the audio low-pass filter (`Toolbox.ActiveBerserk`) and the mixer snapshot;
  - the characters' animation speed and tint.
- No lights, particles or change of time scale.

**The new modes** (`-mrb-gpu-berserk game|merged|lite|tint|off`, PerfGpuBerserk.cs; **the PS Vita default stays `merged`** until `tint` is checked on the console):
- **`tint`** draws none of the three effects, so the camera keeps drawing straight to the screen (no render texture, no copy).
  - After the camera renders (`Camera.onPostRender`), one full-screen quad multiplies the frame by a constant colour.
  - The colour is `-mrb-gpu-berserk-tint r,g,b`, default 0.99,0.76,0.79: the ramp fitted by least squares over ten game frames, within 3-4 levels a channel on average (8 for green without it).
  - The quad's shader is a third Pass (pass 2) of the game's SubShader of `Hidden/Colorful/LensDistortionBlur` (`tools/shaders/vita_gpu.py`), with `Blend Zero SrcColor` and the colour from `_MrbTint`. It is drawn as a GL triangle strip (`Graphics.DrawMeshNow` draws nothing on the PS Vita player, PR #28), only when `SetPass` succeeds. Where the pass is missing, it falls back to `merged`, and where that is missing too (the PC copy), to `game`.
  - **What `tint` loses:** the glitch's red/blue shift and the lens blur's pulsing zoom.
- **`off`** draws none of the three effects and no tint: a measuring aid.

**Test harness.** `-mrb-berserk-test <s>` makes player 1 go Berserk through the game's own `LaunchInject` every s seconds (at least 20) and logs `MRB_BERSERK n= mode= before= berserk= after= fps_before= fps_berserk= length_s= fx=`.
- `-mrb-berserk-test-modes a,b,...` cycles the modes, one per Berserk (lower-cased; unknown names dropped).
  - keep-rt sees the same set of effects in every mode (the game's flags stay on), so it learns only the first Berserk's textures. Put `game`, the mode with the most textures, first; otherwise that mode pays its texture stall each time.
- `-mrb-berserk-hold <s>` freezes the moment 3 s in, once per mode, for same-moment pictures (`MRB_BERSERK hold`; Vita3K screenshots are taken from outside).

**Look so far.**
- **PC copy** (the `game` frame against `tint` through Unity's `Hidden/Internal-Colored` with the same multiply; `work/healpc/cmp/pc-berserk-game-tint-off.png`):
  - `tint` keeps the red-brown grade: channel means (36.9, 31.8, 23.4) against `game`'s (36.6, 29.7, 22.0), with a mean difference of 4.8-6.2, against 7.5-10.1 without any effect.
  - What differs is the zoom pulse.
- **Vita3K, the LOD route** (build `1720-53e4e107`): `tint` drew black (the game's lens-blur pass with no `_MainTex`), and `merged` and `lite` had no red grade.
- **Vita3K, the passes, before the pass-0 pin** (build `2018-744877bf`): every mode showed the grade, but `game` itself drew three passes then, so that comparison was against a changed `game`.
- **Vita3K, the passes with the game's blur pinned to pass 0** (build `2134-8c030d93`, head 6c22e41; instance 35, GAMMA set to 100 with `-mrb-gpu-gamma-test 3:100` so BrightnessContrastGamma is off; four same-moment sets in 1-2; `docs/img/berserk/12-v3k-game-merged-lite-tint-off.jpg`, left to right and down: game, merged, lite, tint, off):

  | Mode | mean difference from `game` | channel means (set 2; `game` 39.1, 29.6, 20.0) |
  |---|--:|---|
  | `merged` | 1.6-3.9 | 38.7, 29.3, 20.0 |
  | `lite` | 1.5-6.2 | 38.8, 29.4, 20.1 |
  | `tint` | 6.0-12.0 | 36.7, 29.7, 19.7 (no zoom, no glitch: every pixel shifts) |
  | `off` | 8.8-14.8 | 36.8, 38.8, 24.9 |

  - With GAMMA off 100 (instance 35's own save, build `2107-d4c51136`), `merged`, `lite` and `off` kept the game's passes as intended and matched `game` to 0.1-0.3; `tint` was the only one drawn.

**Vita3K timings** (software rendering, relative only). Berserk in 1-2 ran at, in fps:

| Mode | LOD route (`1720`; GAMMA off 100) | passes, game unpinned (`2018`; GAMMA off 100) | passes, game pinned (`2134`; GAMMA 100) |
|---|--:|--:|--:|
| `game` | 40.9-45.3 | 33.1 (three passes) | 43.5 |
| `merged` | 53.7-55.7 (the game's blur) | 57.2 | 58.8 |
| `lite` | 56.7 | - | 59.7 |
| `tint` | 59.8 (black) | - | 59.9 |
| `off` | - | - | 59.9 |

**Pending (the console went down at 18:54-19:47 and needs a restart):**
- Console screenshots of each mode at the same moment. The default stays `merged`, now the real merged pass; `tint` becomes the default only if the console shows it close to `game` and cheaper.
- The A/B in 3-2 and 1-1. The fixed `merged` is 3 blur taps, 1 glitch tap and 3 ramp reads a pixel, against the game's 8-tap blur loop that master actually drew; it needs its own numbers either way.
- A standing-still run in 3-2 for the playtest's low-fps stretch (below).
- The session is ready: `work/healpc/scripts/console-bz.sh <vpk>`, one lock hold, with the VPK kept at `work/healpc/vpk/mrb-vita-20261129-2134-8c030d93.vpk` (6c22e41: the review fixes; code-identical to the head apart from docs). Its modes run with `game` first (keep-rt).
- Three earlier attempts failed on the console's side or because the VPK was pruned from `builds/`, never in a run.

**After merging master with #28 (Delirium)** (build `mrb-vita-20261130-0352-c521d8bf`, db1625b; Vita3K only, no console):
- **One route.** Berserk and Delirium are both passes appended to the game's own SubShader (`vita_gpu.add_pass_to_game`). Nothing goes through `add_after_game`'s LOD route except the overdraw view.
- **`check_compile.py`:** 103 of 103 shaders, 0 errors, 560 programs.
  - Its test project needed the compat files the GPU switches reference (PerfFind/PerfSpawn, the harness), and `-buildTarget psp2`. It had been failing before importing any shader.
- **Berserk in 1-2** (seven same-moment sets, GAMMA 100). Against `game`, the mean differences are unchanged:

  | Mode | mean difference from `game` |
  |---|--:|
  | `merged` | 1.4-2.5 |
  | `lite` | 1.4-3.1 |
  | `tint` | 6.3-8.8 |
  | `off` | 9.2-11.8 |

  Vita3K fps in Berserk: `game` 43.0-46.9, `merged` 57.0-59.8, the others 60.
- **Delirium in 5-3** (`-mrb-light-alt 8` between `merged` and `game`, Berserk on top):
  - The merged pass takes over (`SetPass True`, grid 40x22).
  - While Berserk's merged pass is on, it stands aside (`PerfGpuBerserk is on after Wiggle ...; the game's passes while it is`), so the game's Wiggle and Grayscale run before Berserk's pass, in the game's order.
  - The frames show no black or broken output.
  - No exceptions.

**The playtest's low-fps stretch** (the same session, Level 3-2, about t=413-495 s, the player standing still before the Berserk at 496 s):
- **The log can't show it.** The playtest ran with empty args, so there are no heartbeats or phases.
- **Nothing else is logged in that window** apart from the 10-second crowd and script reports:
  - no exception or guard line, no GC (held), no load, no clock change;
  - no keep-rt read or remake;
  - BCG off and the UI animator counts normal, so not the empty-registry state of #23.
- **3-2's timed elements** are 4 RotatingSpotlights and the snow (4 systems as 28 tiles); it has no `Storm` (only 8-1 and 8-2 do).
- **The guess, unproven:** 3-2's own GPU load, 32.8 fps on hard in the 11-29 sweep. The pending `lf-32` run (`-mrb-level 3-2 -mrb-god -mrb-heartbeat 1 -mrb-gpu-probe 10`, standing still) gives the per-second fps and the probe's fill to check it.
