# Test and diagnostics harness

MrbCompat's `Diag*` files (`tools/compat/Diag*.cs`) and the rewriter's diag passes (`tools/rewriter/DiagPasses.cs`) let a run start a level, play it, measure it and photograph it with nobody at the pad.
They are in every build the rewriter makes, the PS Vita build included, and do nothing until a flag asks for them.
Prose here is one sentence per line.

## Where the flags come from

The PC player takes them on its command line.
On the PS Vita the player reads `ux0:data/MRB/args.txt`: one line, words split at whitespace, the same syntax as a command line (`Platform.Args`).
On the console `uv run tools/vita.py args <flags>` writes it, and `vita.py args` with no flags empties it (docs/vita.md); in Vita3K it is the instance's `ux0-data/MRB/args.txt`.
Scene names have spaces, so write them with `_` (`Level_3-2`), short (`3-2`, `s4` for Survival 4, `tutorial`) or as their build index (0-48, list below).
The file isn't consumed: every launch runs with it until it is emptied or deleted, which gives the game as shipped.
With no harness flag, `DiagFlags.Install` looks at the arguments once and returns; no object is made and no frame is touched.
The hooks the rewriter adds to the game's code each return at once, and the timing hooks are one static bool read per call.
With flags, the first lines in the log are `MRB_DIAG flags: ...` (everything given) and `MRB_DIAG running: ...`.
The log is `ux0:data/MRB/log.txt` on the PS Vita (`tools/compat/Log.cs`) and `Mother Russia Bleeds_Data/output_log.txt` in the PC copy.

## Flags

| Flag | What it does | Cost | File |
| --- | --- | --- | --- |
| `-mrb-heartbeat <s>` | Every s seconds `MRB_HB t= scene= fps= ms_avg= ms_max= frames_over_16.7= gc_count= mono_heap= used_heap= free_main= free_cdram= free_phys=`. Frame times are wall-clock between Updates; frames_over_16.7 counts frames over 17.7 ms (a missed vsync with 1 ms of jitter); gc_count is collections since the last line; sizes in MB: `Profiler.GetMonoHeapSize` (0 in a release player, PC or PS Vita), `GC.GetTotalMemory` (the managed heap in use), and the PS Vita's `UnityEngine.PSVita.Diagnostics.GetFreeMemoryLPDDR/CDRAM/PHYSCONT` (-1 elsewhere). Those three exist only in the PS Vita player's UnityEngine, and the player build strips them when only reflection reaches them (seen in Vita3K), so `AddVitaMemoryReaders` gives the game assembly a class `MrbDiagVita` that calls them directly. Also, with any harness flag: `MRB_LOAD scene= ms=` (GameManager.LoadLevel to the scene's GameManager.InitAwake), `MRB_START scene= s=` (to InitStart, play begins) and `MRB_HITCH t= scene= ms= loading=` for every frame over 100 ms. | A stopwatch read a frame; one log line per beat. | DiagHeartbeat.cs, DiagLevels.cs |
| `-mrb-level <scene>` | Starts that scene from the menu with player 1, the way the menu's story and survival modes do: `GameManager.ResetVariables`, PlayerPrefs `Player1` (character) and `Syringe1`, `Toolbox.difficulty`, `Menu.current_mode` and `current_level_index`, `FadeInOut.first_start`, `Init`, then `GameManager.LoadLevel`, through the Loading scene. It waits until the menu has run for 1.5 s. | Reflection once. | DiagLevels.cs |
| `-mrb-difficulty <1-3\|easy\|normal\|hard>` | The difficulty a jump or sweep plays at (the save's otherwise). | | DiagLevels.cs |
| `-mrb-char <1-4>` | Player 1's character: 1 Sergei (default), 2 Ivan, 3 Natasha, 4 Boris. | | DiagLevels.cs |
| `-mrb-sweep <s>` | Every playable scene in build order (1 Tutorial to 45 Survival 9), each for s seconds after it starts, back through the menu in between (`GameManager.LaunchReturnToMenu`, the pause menu's path). One `MRB_SWEEP` line per scene (below), then `MRB_SWEEP_DONE` and `Application.Quit` on the PC; the PS Vita player ignores `Application.Quit` (seen in Vita3K), so there it goes back to the menu and idles. | As the heartbeat, plus a memory read a second. | DiagLevels.cs |
| `-mrb-sweep-from <scene>`, `-mrb-sweep-to <scene>`, `-mrb-sweep-list <a,b,...>` | The sweep's range, or its list. | | DiagLevels.cs |
| `-mrb-sweep-stay` | Stay in the menu after the sweep instead of quitting. | | DiagLevels.cs |
| `-mrb-load-timeout <s>` | A swept scene that hasn't started s seconds after its launch is logged `status=load_timeout` and skipped (default 180). | | DiagLevels.cs |
| `-mrb-menu-settle <s>` | How long the menu runs before `-mrb-level` or a sweep launches its scene (default 1.5 s): a longer stay lets what the menu loads in the background finish first, as a player's would (docs/loading.md, `-mrb-load-resident boot`). | | DiagLevels.cs |
| `-mrb-autoplay` | The game's own co-op bot plays player 1 (`Player.UpdateAI`, what the menu's "add bot" plays: it fights, grabs, picks up weapons, dodges the snipers and mortars, samples and injects when low). The launch sets PlayerPrefs `Bot1`, and if the spawn didn't make player 1 a bot, the harness does what the game's debug key Keypad0 does (`is_bot = true; InitAI()`). With no enemy in sight a bot follows the first human player; alone it would follow itself, so `Player.FollowPlayer` walks it right instead, drifting up and down. When it hasn't got further right for 4 s it steps 0.8 s up or down the lane (turning at the lane's edge) and punches ahead for 2 s, with a jump every third try: the way on is often a Destructible the bot doesn't attack (Level 1-1's door, Level 5-2's slanted DoorWindow, which its camera checkpoint waits for). After three tries at one place it roams the middle of the screen for 8 s instead (an arena such as Level 8-5's throne room, where the final boss starts only then). When it has a target but neither gets closer nor hurts it for 6 s, the harness takes over for 4 s: a target off screen is dropped from the bot's targets for 15 s, otherwise it walks the bot into the target's lane and up to it and punches toward it (which also breaks Level 3-3's DealerBarricade). `MRB_AUTOPLAY scene= x= y= life= leading= targets= target= controls= started= waiting= ended= grounded= camera_locked= cinematic=` every 10 s, and a line for each drop or takeover. | Only bots run FollowPlayer; the takeover checks run every 0.1 s with the flag. | DiagAutoplay.cs |
| `-mrb-autoplay-stop <x>` | With `-mrb-autoplay`: from x on, the bot leads nowhere and stands (it still fights what comes), to watch one place for minutes: `-mrb-level 1-1 -mrb-autoplay -mrb-autoplay-stop 57` stands beside Level 1-1's sampling Freak (below). | | DiagAutoplay.cs |
| `-mrb-scene-timeout <s>` | With `-mrb-level` or `-mrb-autoplay`: a level scene still running s seconds after it first started (restarts after deaths count from the first start) is ended the way the game's debug key N ends it, `PlayerPrefs` `Init` and `GameManager.EndLevel(true)`, which loads its next level. For unattended play-throughs: the bot can't beat Level 3-4's boss (Boss3 has to be led into the crushing Machine, and the Machine kills even with `-mrb-god`). `MRB_LEVEL <scene> ran <s> s: ending it`. | | DiagLevels.cs |
| `-mrb-score-hold <s>` | While a level's score screen is up (the EndScore scene's `_ScoreManager`, after a boss, survival or versus level), the harness presses neither Start nor Next for s seconds, so the screen can be seen and photographed (`-mrb-skip off` alone isn't enough: the dialogs' Next presses go through it in about a second). Then the presses resume and the next level loads. `MRB_LEVEL score screen up: no presses for <s> s`. With `-mrb-scene-timeout` on a boss level (1-3) it gives a score screen in under a minute; the timeout doesn't end the level again while its score screen is up. | `GameObject.Find` every 0.25 s while the harness presses. | DiagLevels.cs |
| `-mrb-god` | The game's own `Cheats.invincible` (its F1 debug key): player characters lose no life to hits. Falls, the level's poison timer and scripted deaths still kill; a death restarts the checkpoint, as in the game. | | DiagLevels.cs |
| `-mrb-touch-test` | Proof that the front-touch zones (docs/code.md, Touch zones) heal and go berserk. At player 1's first read of Life or Berserk in a level, its life is set to half and its syringe filled (`drug_quantity` to `drug_max_quantity`), logged `MRB_TOUCHTEST primed: life 5/10, drug 40/40 (slot 10)`. Then, for 5 s after each read that a touch made true, every change of the Player's `injected`, `injection_type`, `current_life`, `berserk` and the syringe's `drug_quantity` is logged (`MRB_TOUCHTEST frame n: injected True injection_type life life 5 berserk False drug 40`). A heal shows as `injection_type life`, then life up and drug down by a slot; Berserk as `berserk True`. Not a harness flag: use it with `-mrb-level`, and touch with vitacompanion's `press front-touch 0 <x 0-1919> <y 0-1087>` / `release front-touch 0`. | Reflection, only with the flag. | DiagTouch.cs |
| `-mrb-skip off` | With `-mrb-level`, `-mrb-sweep` or `-mrb-autoplay`, `GameManager.IsStartPressed` answers true for one frame every 0.35 s of real time outside the Menu scene, which skips cinematics, camera travellings, the Level 1-Intro, Delirium and the score and credits screens. This keeps them. The loading screen's PRESS START and dialogs' next line (`IsNextPressed`, every 0.3 s) go on by themselves either way. (They were every 20th and 45th frame, which at Vita3K's 15-20 fps left Level 8-6's ending waiting on its dialogs.) | | DiagLevels.cs |
| `-mrb-cine-trace` | Every change of the cinematics' state, `MRB_CINE f=<frame> t=<scene time> <object> <field> <old> -> <new>`: each CinematicDialog (activated, launching, transition, skip, ended, text_index, sentence_ended, objects_checked), player 1 (the Player with `controller` 1: is_bot, started, waiting, ended, controls_activated, boxes_activated, grounded, punched, lock_next_input), the Train, the bosses, the camera's locks, the CameraCheckpoints left, GameManager's boss_death and scene_transition. | Reflection and `FindObjectsOfType` each frame: a test flag. | DiagCinematics.cs |
| `-mrb-skip-once <dialog>[:<s>],...` | One press of Start (`IsStartPressed` true for one frame), s seconds after the named CinematicDialog's object becomes activated: a player's single skip, at a chosen moment. Give `-mrb-skip off` with it. `MRB_CINE skip press for <dialog> at f= t=`. | As the trace. | DiagCinematics.cs |
| `-mrb-shots <s>` | A screenshot every s seconds, `<dir>/t<seconds>-<scene>.png`. A word that isn't a number is MenuTest's `-mrb-shots <dir>`. | ReadPixels and a PNG encode per shot. | DiagShots.cs |
| `-mrb-sweep-shots` | With `-mrb-sweep`, one screenshot as each scene's time ends, `<dir>/sweep-<index>-<scene>.png`. | | DiagShots.cs |
| `-mrb-shots-dir <dir>` | Where (default `ux0:data/MRB/shots` on the PS Vita, `mrb-shots` beside the PC exe). | | DiagShots.cs |
| `-mrb-shot-method capture\|read\|cameras` | `capture`: `Application.CaptureScreenshot` (the PC's default; it does write a file on the 5.3 PS Vita player). `read`: the frame read back at WaitForEndOfFrame and written as a PNG by MrbCompat (the PS Vita's default). `cameras`: every enabled camera rendered again into a render texture that is read back (no overlay canvases). In Vita3K all three write black PNGs (checked with a test build): use `vita3k shot`'s own screenshots there. On the console they are untested. | | DiagShots.cs |
| `-mrb-phases` | Where a frame's time goes (below), one `MRB_PHASES` line per heartbeat. Needs `-mrb-heartbeat`. | Off: one static bool read at each entry and return of 356 Unity messages. On: two timestamps per call. | DiagPhases.cs, DiagPasses.cs |
| `-mrb-phases` (exceptions) | Also: when Unity logs an uncaught exception, the timed Unity messages still open are where it came from, `MRB_PHASES thrown in <Type.Method> > ...: <message>` (or `outside every timed message`: a coroutine, a trigger, an event, MrbCompat). The first 24 distinct ones; the repeats in the next `MRB_PHASES` line (`thrown again`). | | DiagPhases.cs |
| `-mrb-exc-trace` | Only in a measurement build: `MRB_EXC_TRACE=1` in the environment of `pipeline.py all` (or `pc_test.py`) makes the rewriter wrap every method of Assembly-CSharp and -firstpass with a body (property accessors and static constructors left out, 7250 methods) in an enter/exit of a call stack. When Unity logs an uncaught exception, `MRB_EXC thrown in <outer> > ... > <innermost>: <message> (frame, scene)` gives the game's calls open at the throw: the managed stack the PS Vita's IL2CPP player doesn't log. MrbCompat code called from the innermost one isn't on it. The first 40 distinct stacks, then `MRB_EXC repeats since the first:` once a second. `-mrb-exc-test` throws one on purpose (GameManager.RemovePlayer(null), 5 s into the first level) to check it. Without the build variable it logs that nothing is traced. | Off (the variable unset): nothing added. In the build, flag off: a static bool read per call. On: a call per game call, so frame times say little. | DiagThrown.cs, DiagPasses.cs (TraceGameCalls) |
| `-mrb-scene-dump <s>` | Every s seconds and at each scene start, `MRB_DUMP` lines for what draws the frame, only what changed since the last dump (`+ key: state` new or changed, `- key` gone; everything after a scene change): each camera (depth, clear flags and background, culling mask, target texture, depthTextureMode, rect, orthographic size, HDR) and each MonoBehaviour on it, enabled or not, `fx` marking image effects (those with OnRenderImage); each active Light (type, enabled, intensity, range, render mode, colour, position to 1 unit); `RenderSettings` ambient mode, light and fog; each root canvas (render mode, sorting, camera), each UI Graphic covering a quarter of its canvas or more with alpha above 0 (colour, cover, the CanvasGroup alpha above it), each CanvasGroup with alpha above 0, and the game's FadeInOut (its fade group's alpha and fade image's colour). | FindObjectsOfType per dump, some ms. | DiagScene.cs |
| `-mrb-disable-fx <A,B,...\|all>` | Keeps these MonoBehaviour types on cameras disabled: each frame and before each camera culls, `enabled = false` on any of them (type names as in the dump, such as `SunshaftEffect` or `CameraZoom`; `all` is every camera behaviour with OnRenderImage). `MRB_FX disabled <camera>/<type>` once for each. For bisecting a view that renders wrong. | `GetComponents` on each camera per frame. | DiagScene.cs |
| `-mrb-cost <s>` | Every s seconds `MRB_COST t= scene= frames= <site>=<ms per frame>/<worst call ms>/<calls per s> ...`: each MrbCompat frame method (PerfLights.Update, PerfUi.Update, ...) and each search of the scene (`scan Light`, `collect Canvas`, ...), sorted by cost. MRB_PHASES times only the game's assemblies; this is the rest. With it PerfUi also logs `MRB_UI canvases: N active, M root camera-space` when the counts change. | Two timestamps per site. | PerfCost.cs |
| `-mrb-list-find check`, `-mrb-light-order-check`, `-mrb-spawn-log` | Tests of the registries that replace the searches of the scene (docs/perf.md, "Searches of the scene"): the list8 sprite scan run beside the registry, counting what it missed (in the list stats line, and `MRB_LIGHTS list find missed:` lines after a level starts); the lights' registry compared with `FindObjectsOfType<Light>`, order included (`MRB_LIGHTS order check: N checks, M differ`); every object the rewriter's spawn hooks see (`MRB_SPAWN`). | A scan a second; a log line per spawn. | PerfLightList.cs, PerfLights.cs, PerfSpawn.cs |
| `-mrb-census` | With the heartbeat, `MRB_CENSUS`: enabled and visible sprites, active and playing Animators, particle systems and emitting ones, 2D rigidbodies and awake ones, lights, cameras, root canvases, behaviours. | `FindObjectsOfType`, some ms per beat. | DiagHeartbeat.cs |
| `-mrb-fps <n>` | The frame rate capped at n (`vSyncCount` 0, `targetFrameRate`), to play a PC run at the emulator's pace: Vita3K runs the levels at 3-30 fps, and the bot fights much worse there (`-mrb-fps 8` on the PC shows the same). | | DiagHeartbeat.cs |
| `-mrb-quit-after <s>` | `Application.Quit` s seconds after the harness starts. The PC player quits; the PS Vita player ignores it. | | DiagHeartbeat.cs |
| `-mrb-fmv keep` | Not a harness flag: on the PS Vita, MrbCompat `VitaMemory` always hands the 26 MB of contiguous video memory to the heap before the first scene (`PSVitaVideoPlayer.TransferMemToHeap()`, through the game assembly's `MrbVitaMemory`, rewriter `AddFmvTransfer` in `VitaMemoryPasses.cs`) and logs `MRB_MEM transferred FMV memory to heap (returned ...): free main a -> b MB, phys c -> d MB`. This flag skips the transfer, to compare. Vita3K returns True but its free-memory counters don't show the move (main 314.1 -> 314.1 MB, phys 26.0 -> 25.0 MB); the console's numbers are the ones to check. | One reflection lookup at startup. | VitaMemory.cs |
| `-mrb-menu-press` | Frame times around each left/right page change in the main menu's paged screens (the achievements, the level select, the game modes): one line per press, `MRB_PRESS n= on=<selected object> dir= page= frames= ms=<the window's length> max=<ms> avg=<ms> first=<the window's first two frames, ms> before=<ms> rebuild_max= after_max= layouts_max= graphics_max= graphics=`. It watches the Menu's `transition` field: the window runs from the frame where it leaves 0 to 2 frames after it is 0 again (the slide's last render), at most 3 s. So real presses (Vita3K's `key`, vitacompanion's `press`) and MenuTest's `ach:<dir>` step both count. `before` is the average over the half second before. With `-mrb-canvas-time`, `rebuild_max`/`after_max` are the slowest frame's uGUI split, and `layouts_max`/`graphics_max` are the most elements queued for a layout or graphic rebuild in one frame, with `graphics=` grouped by path. (docs/perf.md, "The achievements screen") | A scene index read a frame; in the Menu scene one reflected field read a frame. With `-mrb-canvas-time`, while a press is measured, PerfCanvas also reads and groups uGUI's rebuild queues (strings and a dictionary a frame). | DiagMenuPress.cs |
| `-mrb-mute` | No sound (MenuTest.cs; off the PS Vita only). The harness calls it first, so it holds when the menus are skipped. | | MenuTest.cs |
| `-mrb-corpse-trace` | Dead enemies' sprites frame by frame. Every 0.5 s the objects tagged `DeadBody` (an Enemy from its death on) and `Corpse` are looked up; at the end of every frame each SpriteRenderer under their root (the Body, the shadow) is compared with the frame before, and each change is one line, `MRB_CORPSE f=<frame> id= <path> <field> <old> -> <new>`, for active, enabled, visible (`isVisible`, with the bounds against the camera's view: `inside`, `edge`, `out`), sprite, colour, sorting layer and order, position (once it is 0.001 from the position last logged, so a slow drift is a line per 0.001 and not one per frame), material and shader. A value back within 3 frames is logged `MRB_CORPSE flicker`. Every 1 s, other visible renderers with a dead body's sorting layer and order that overlap it, once a pair: `MRB_CORPSE tie`. `MRB_CORPSE stats` every 5 s. | Some string building per change. | DiagCorpses.cs |
| `-mrb-corpse-pixels` | The trace, and the pictures: each frame, for every dead body still since the frame before (sprite, colour, position) under a still camera, the middle of its screen rectangle (at most 96 x 64) is read back and every 3rd pixel of its rows and columns sampled with `GetPixel` into three buffers made once per body. When the frame before differs from both this frame and the one before it, and those two agree (A-B-A: drawn differently for one frame), `MRB_CORPSE pixel-flicker` with what overlaps it, and the three samples `px-f<frame>-<id>-a\|b\|c.png` in the shots folder (the first 12). A change in the camera's image effects at render time (a fatality's blur) is `pixel-change` instead. At most `-mrb-corpse-pixels-max <n>` (2) bodies are read back a frame; with more still bodies in view they take turns, 30 frames each. Made for a person playing too: put it in args.txt, play, pull. | At most 2 read-backs a frame (each waits for the GPU) and no garbage; see below. | DiagCorpses.cs |
| `-mrb-tie-test` | Whether sprites with equal sort keys keep their order: in each level, six pairs of overlapping squares, red and green, follow the camera along the top of the screen with equal sorting layer (Characters) and order, and each frame one row of pixels says which is on top; `MRB_TIE f= pair= red\|green (was ...)` at each change, `MRB_TIE stats` every 5 s. Pairs: 0 one shared unlit material, 1 a material each, 2 the lit Sprites/Diffuse each, 3 as 2 with green 0.25 right, 4 as 2 with green 0.25 lower, 5 as 2 with green 0.001 nearer (control). Debug only: the squares draw over the game. | A one-row read-back a frame. | DiagCorpses.cs |
| `-mrb-burst <s>`, `-mrb-burst-frames <n>` | Every s seconds, n (default 10) consecutive frames read back into textures kept in memory (1.5 MB each) and then written one a frame as `b<time>-f<frame>.png` in the shots folder: a flicker of a frame or two shows between them, which `-mrb-shots` (1-2 s apart) can't show. | A read-back each frame of the burst, then about 0.3-1 s a PNG. | DiagCorpses.cs |
| `-mrb-pivot-test` (`-mrb-pivot-left`) | The same pictures on the PC copy and the PS Vita of what the texture fixes change (docs/memory.md, Sprite pivots). In each level played with `-mrb-level` or `-mrb-sweep` and no autoplay, from 4 s in: player 1 takes the nearest free weapon with a held sprite (`ForceTakeWeapon`, `SetOwner`), shots `pivot-1-held` and, facing right (left), `pivot-2-held`; the camera rig moves to the level's breakable glass (a Destructible with broken sprites), it takes half its life and then the rest, 1 s apart, each shot (`pivot-3-door`, `pivot-4-hit`) of the frame the hit lands in (the shot pictures the end of that frame), then `pivot-5-broken` 1.5 s later; then to the nearest `MovableRat`, `pivot-6-rat`. `MRB_PIVOT` lines give each step and each sprite's screen rectangle. CameraFollowing stays off for the rest of the level. | Reflection, a few calls per level. | DiagPivot.cs |

### Bosses with the autoplay (PC copy, full speed, -mrb-god)

Beaten within 7 minutes: 1-3, 2-3, 4-4, 5-5, 6-3 (the tank, by punches once its soldiers are dead).
7-3 (Boss7) and 8-5 (Nekro) are fought and lose life steadily but take longer than 7 minutes.
3-4 isn't beaten: Boss3 has to be led into the crushing Machine, which the bot doesn't do, and the Machine kills the player even with `-mrb-god` (two checkpoint restarts in 7 minutes). Use `-mrb-scene-timeout` to go on past it.
The bot fights much worse at low frame rates (Vita3K's 3-20 fps, or `-mrb-fps 8` on the PC): levels progress there, but slowly.

### MRB_SWEEP

`MRB_SWEEP i= scene= status=ok|load_timeout load_ms= start_s= frames= fps= ms_avg= ms_p95= ms_max= over_16.7= hitches= gc= mono_heap_max= used_heap_max= free_main_min= free_cdram_min= free_phys_min= reloads= reached=`

- `load_ms`: LoadLevel to the scene's GameManager.InitAwake. `start_s`: the launch to InitStart (the loading screen, its auto-pressed Start).
- The frame figures cover the s seconds of play only. `ms_p95` has 1 ms steps.
- `reloads`: checkpoint restarts (deaths). `reached`: the scene at the end, which differs when the bot finished the scene and the next one loaded.

### MRB_PHASES

Unity 5.3 has no PlayerLoop API, and a release player has no profiler.
`TimeUpdateRoots` wraps every FixedUpdate, Update, LateUpdate, OnPreCull, OnPreRender, OnPostRender, OnRenderImage and OnWillRenderObject of every MonoBehaviour in MRB.Game (300), MRB.Firstpass (49) and Rewired_Core (7) with `DiagPhases.Enter(id)` and `Exit(id)` behind `DiagPhaseGate.On`.
Each method gets its own time without the wrapped calls inside it.
The frame is cut at the first and last call of each kind, at `Camera.onPreCull` and `onPostRender`, and at WaitForEndOfFrame, into ms per frame:

- `frame_start`: the last frame's end to the first FixedUpdate (present, vsync wait, input);
- `fixed`: the FixedUpdates and all but the last physics step;
- `physics`: the last physics step and the engine's early update;
- `update`: the first Update to the last;
- `anim`: the last Update to the first LateUpdate (coroutines, Animators);
- `late`: the LateUpdates;
- `prerender`: to the first camera (particles, renderer and canvas updates);
- `render`: the cameras;
- `postrender`: the overlay canvases and the last image effects.

A kind with no call that frame folds into the part before it.
Then `scripts_fixed/update/late/render`, the game's own script time of each kind, and `top`, the 14 methods that took the most, as `Type.Method=<ms>/<calls per frame>`.

## Corpse flicker hunt (2026-11-27, console .151)

The user saw sprites flicker on the console, "like enemy corpses appearing/reappearing" (build 20261127-0432-edc14e01).
Not reproduced in these runs (autoplay, god mode, the FPS lock's vsync 2 from the console's saved options, the PS Vita defaults):

| Run | Scene | What | Result |
| --- | --- | --- | --- |
| `cf1-11-trace` | 1-1 | trace, 3 bursts of 12 frames | 9 bodies tracked; every change is the game's: the death fade to grey 0.5 (and its 0.47 -> 0.50 step at the end), a Freak hit on the ground and a convulsing (vomiting) body switching two sprites every 4 frames, bodies culled as they leave the view. No corpse vanishes in the bursts. |
| `cf3-s4-trace` | Survival 4 | trace with the view, 3 bursts | 5 bodies; every `visible` change is at the view's edge or outside it, none inside. |
| `cf4-s4-px`, `cf4-11-px` | Survival 4, 1-1 | pixel check | 374 + 1748 still-corpse frames read back, 0 A-B-A. |
| `cf5-11-tie` | 1-1 | tie test, pixel check | Equal-key pairs at the same place (0, 1, 2) keep their order except when something passes over the row (the control pair 5 changes then too); the offset pair 3 changes often, the same on the PC copy. 2158 corpse frames, 0 A-B-A. |
| `cf6-73-px`, `cf6-52-px` | 7-3, 5-2 (list8 lighting) | pixel check, bursts | 45 + 31 bodies, 834 + 1059 still-corpse frames, 1 A-B-A (the player walking over a body). |

The PC copy (`work/scratch/flicker/pc-*`) gives the same: the same convulsion sprites at the same rate, the same tie-test pattern, and its only A-B-A frames are a one-frame blur over the whole picture (the game's own) and grenade smoke passing over a body.
So neither the culling, the sorting of equal keys (dynamic batching and the one-pass lighting included), the death fade nor the lighting of still bodies differs from the PC in what was played.
What's still open: a flicker that lasts 2-3 frames (the pixel check only takes one-frame ones), a flicker while the camera moves, and scenes not played here. `-mrb-corpse-pixels` in args.txt while playing by hand, then `vita.py pull`, catches the one-frame kind with pictures.

### The sampling Freak that convulses and sinks (2026-11-27, the game's own)

Played by hand on .151 with `-mrb-corpse-pixels` (build 20261127-1004-21faf00c, pulled log `work/vita/pull/20261127-122714`), the user saw a dead Freak "flicker or bug out" and slowly sink toward the bottom of the screen.
It was Level 1-1, not the Tutorial: the body at x 63 is the level's pre-placed Freak that convulses on the floor until the player samples it (the syringe lesson).
Both things are the game's, and the PC copy does the same:

- **The flicker.** The trace's `Freak_Chute3_2` / `Freak_GroundPunched3` swap every 3-4 frames is the Freak controller's `Dying` state: the clip `Dying` (`AnimationClip/Dying_7.anim`) loops every 0.25 s, Chute3_2 for its first 0.117 s and GroundPunched3 for the rest, with the event `CheckDeath` at 0.083 s.
  `Enemy.CheckDeath` ends it only when the body is sampled (`drug_quantity <= 0`) or `sample_time` runs out: 10 s for an ordinary body, `Global.sample_time` x 10 for a body that vomits by force and x 100 for an `AI.Type.DEAD_BODY` (`Enemy.LaunchVomit`).
  In the user's log it looped 758 times in 197 s (t 564-761), one body only.
- **The sinking.** The Body (mass 1, gravity 1) hangs on a SpringJoint2D (30 Hz, distance 0.005) from its GroundHitbox (mass 10^6, gravity 0, drag 0).
  While the body lies there, `Character.UpdateBoxes` zeroes the Body's velocity every step but nothing touches the ground box's, so the spring's pull (30 N on 10^6) speeds the ground box up for as long as the body exists: y falls as 1.5e-5 x t^2, 0.01 in 25 s, 0.6 in 200 s, 1.1 in 270 s.
  The sorting order (`-ground y x 100`) climbs with it (240 -> 265 in the user's log).
  An ordinary corpse is gone (`DoDestroy` removes its rigidbodies) a few seconds after it dies, so only the long-lived sampling bodies sink visibly.
- **The PC copy, as shipped** (every flag at `game`, `-mrb-level 1-1 -mrb-autoplay -mrb-autoplay-stop 57 -mrb-god -mrb-corpse-trace -mrb-fps 30`, run `work/runs/pcE` in the agent's worktree): the same Freak loops the same two sprites, and its Body goes from y -2.406 to -3.500 in 269 s, the console's curve (-2.406 -> -2.980 in 197 s).
  Shorter PC runs with the PS Vita's physics defaults (`-mrb-max-steps 3 -mrb-fixed-idle 4 -mrb-fixed-cache on -mrb-late-idle 4 -mrb-update-idle 4`) and its other defaults (rig colliders, lookup cache, particle and decor checks, script and UI settings) drift the same (order 240 -> 241 25 s after the body appears, -> 242 about 10 s later, as with the flags at `game`).
  On the PC nobody waits by the body for minutes: the hint says to sample it.
- **The console, reproduced** (build 20261127-1316-72959840, `-mrb-level 1-1 -mrb-autoplay -mrb-autoplay-stop 57 -mrb-god`, runs `work/perf/runs/cc1-11-pixels` and `cc3-11-shots`): the same Freak appears at 110-112 s, loops `Dying` 835 times and sinks from -2.406 to -3.107 in 218 s (cc1) and to -3.087 in 218 s (cc3), the same curve.
- Not changed: keeping the body in place would mean zeroing the ground box's vertical velocity of a lying dead enemy in `Character.FixedUpdate`, a change to the game's own behaviour, left to a decision.

### What the pixel check costs

Until 2026-11-27 each read-back made a 24 KB array (`GetPixels32`, which in 5.3 has no overload that fills an array) and a copy of it, for every still body in every frame: about 100 a second on the console, 29 MB of garbage every 5.5 s, so a 110 ms collection (`MRB_GC cap`) and a 170-200 ms hitch every 5.5 s.
Now it samples every 3rd pixel with `GetPixel` into three buffers made once per body, at most `-mrb-corpse-pixels-max` (2) bodies a frame, so it makes no garbage of its own.
On the PC copy at 30 fps by the sampling Freak (11 bodies tracked), the managed heap grew as fast as in a run without the check (a collection every 15-25 s, the game's own), against three collections every 5 s with the old code.
On the console (build 20261127-1316-72959840, Level 1-1 by the sampling Freak, `-mrb-fps-lock off`, from 130 s on, 9 bodies tracked, about one read-back a frame):

| Run | fps median | p10 | ms per frame | `MRB_GC cap` |
| --- | --: | --: | --: | --- |
| `cc2-11-off`: no corpse flag | 59.9 | 59.2 | 16.8 | 211, 265, 305 s |
| `cc3-11-shots`: `-mrb-corpse-trace` (and 2 shots) | 59.6 | 57.4 | 17.2 | |
| `cc1-11-pixels`: `-mrb-corpse-pixels` | 36.9 | 32.0 | 27.5 | 201, 257, 299 s |

So the garbage is gone (the collections come when the game's own 24 MB is reached, as without the flag; the user's log had one every 5.5 s), and the trace costs nothing measurable.
What is left is the read-back's wait for the GPU: about 10 ms a frame with one body read a frame, 60 fps down to 37 uncapped.
Under the 30 FPS LOCK (vsync 2, 33 ms a frame) that may fit in the frame; not measured.
Reading a corpse only in some frames (3 in a row every n) would cut it further, at the price of catching only some one-frame flickers.
The trace's own cost is a log line per change; a convulsing body is about 8 lines a second (Body and shadow).

## A sweep in Vita3K

Instance 34 on green, once the installed MRBV00001 has the harness (a pipeline build after these files):

```
ssh green 'mkdir -p /opt/vita3k/inst/34/ux0-data/MRB && echo "-mrb-sweep 60 -mrb-autoplay -mrb-god -mrb-heartbeat 10" > /opt/vita3k/inst/34/ux0-data/MRB/args.txt'
ssh green 'VITA3K_IMG=vita3k-headless-rw vita3k -n 34 shot MRBV00001 4200 1'
ssh green 'grep -a "MRB_SWEEP\|MRB_LOAD\|MRB_HITCH" /opt/vita3k/out/<run>/ux0-data/MRB/log.txt'
```

45 scenes at 60 s each, plus loads and the menu in between, take about an hour in the emulator.
Vita3K plays many levels at 3-20 fps, so 60 s there is little play: give scenes that must progress (for example to reach their end) several minutes.
Give `shot` a duration past the sweep (`MRB_SWEEP_DONE` in the log); the player then idles in the menu until `shot` stops it.
`shot` copies the instance's ux0:data to `out/<run>/ux0-data/`, so the log and screenshots are there.
Empty or delete `args.txt` afterwards.
A partial sweep: `-mrb-sweep 30 -mrb-sweep-from 4 -mrb-sweep-to 6`.
One level, played: `-mrb-level 3-2 -mrb-autoplay -mrb-god -mrb-heartbeat 5 -mrb-phases`.

On the console (under the device lock, docs/vita.md):

```
uv run tools/vita.py args -mrb-level 3-2 -mrb-autoplay -mrb-god -mrb-heartbeat 5 -mrb-phases
uv run tools/vita.py launch
uv run tools/vita.py log 80        # or: vita.py pull, for the log and shots/
uv run tools/vita.py quit
uv run tools/vita.py args          # empty: the game as shipped
```

## On the PC copy

`uv run tools/rewriter/pc_test.py <Steam Managed> <copy>/Mother Russia Bleeds_Data/Managed`, then only through `tools/run_player.py` (its own desktop, muted, with a timeout; docs/menus.md):

```
uv run tools/run_player.py "<copy>/Mother Russia Bleeds.exe" work/diagpc/runs/run.log --timeout 300 -- -mrb-level 4 -mrb-autoplay -mrb-god -mrb-heartbeat 10 -mrb-phases -mrb-shots 20 -mrb-quit-after 250
```

The PC player runs no `RuntimeInitializeOnLoadMethod` of MrbCompat, so `HookDiagInstall` starts the harness from `GameManager.Awake` and `Toolbox.Awake`.
The PC player's frames aren't synchronized on run_player's desktop (900 fps), so its frame times say nothing about the PS Vita; its use is checking that the flags work.
The PC copy keeps its PlayerPrefs (the registry) apart from the Steam game's: `pc_test.py` renames the company in the copy's `globalgamemanagers` (PlayerSettings) from `Le Cartel Studio` to `MRB PC Test Copy`, so its key is `HKCU\Software\MRB PC Test Copy\Mother Russia Bleeds` (and its persistent data path is its own folder too). The copy's menu deletes `Player1`-`4` and `Bot1`-`4` when it starts.

### Why: the Steam game's player turned into the bot (2026-11-30)

The user played the Steam game (4-3, then 4-4) while another agent's PC copy ran `-mrb-sweep ... -mrb-autoplay` (03:53-03:56).
In Level 4-4 the user's character dodged the trains by itself, and the pad did nothing.
It looked like a broken cutscene skip, but the cause was that the copy and the Steam game used the same PlayerPrefs:

- Before 2026-11-30 every copy had the game's company name, so both games read and wrote `HKCU\Software\Le Cartel Studio\Mother Russia Bleeds`.
- The harness's launch (`DiagLevels`, `-mrb-level`, `-mrb-sweep`) writes `Player1`, `Syringe1` and `Init` there, and `Bot1` = 1 with `-mrb-autoplay` (it deletes `Bot1` without it).
- The copy's menu deletes `Player1`-`4`, `Bot1`-`4` and `Syringe1`-`4`.
- The copy's level ends write `Life1`, `Drug1`, the score keys and `BestScoreSTORY_<n>`, and its start writes the 960x544 window size.
- The game reads `Bot<controller>` in Player's spawn coroutine at every level start, menu or not (`work/decomp/acs/Player.cs:3512`: `if (PlayerPrefs.GetInt(Global.string_bot + controller, 0) == 1) { is_bot = true; InitAI(); }`).
  So the Steam game's next level, 4-4, spawned player 1 as the co-op bot. In 4-4 the bot runs `Player.CheckTrain`, which dodges the trains, and a bot ignores the pad.
  The registry still held `Bot1` = 1 afterwards. The user's PC log (`output_log.txt` of the Steam game) has no exception.

Repro (PC copy, `work/cskip` in the agent's worktree):

- `-mrb-level 4-3 -mrb-scene-timeout 25 -mrb-cine-trace`, no `-mrb-autoplay`; 18 s into 4-3 another process sets `Bot1` = 1 in the copy's key.
- At 4-4's spawn: `MRB_CINE ... Player1 is_bot False -> True`. That is the user's case, with `reg add` standing in for the other agent's run.
- With the renamed copy, harness runs leave the Steam game's key as it was (`reg query` before and after: equal). The copy's own key gets `Bot1`, `Player1`, `Life1`, the scores and the window size.

The rename is the protection. Three checks keep a run, or a write, away from the Steam game's files:

- `tools/run_player.py` starts only a copy whose `globalgamemanagers` has `MRB PC Test Copy` exactly once and not `Le Cartel Studio` (`tools/pc_copy.py`, `refuse_shared`). It fails closed: a copy with the game's company, a missing or unreadable `globalgamemanagers`, or a player that isn't there is refused with a message and nothing is started. As CreateProcess does, a name without `.exe` gets it before the check. This covers copies with an old MrbCompat and copies made by an old branch's `pc_test.py`, when the run goes through this `run_player.py` or a later one.
- `pc_test.py` renames first (`pc_copy.separate_prefs`), before `disable_audio` or anything else writes the copy, and replaces each DLL with a file of its own (unlink, then copy) rather than writing through a hard link.
- The rename (`separate_prefs`, `refuse_steam`) refuses the Steam install, a file hard-linked to the Steam install's `globalgamemanagers` (copies are often hard-linked to each other, and a write in place changes every link), and a run where the Steam install's file isn't at `MRB_GAME` or Steam's default folder, since the hard-link check can't be made then.

`DiagFlags.SharesSteamPrefs` (also called by `MenuTest.Install`) is a late fourth check, in a copy with the new MrbCompat but without the rename. On the PC, with any `-mrb-` flag and the company still `Le Cartel Studio`, it logs `MRB_DIAG this PC copy shares the Steam game's PlayerPrefs ...` and calls `Application.Quit` before the harness or MenuTest starts. That quit is late: the frame goes on, and Unity writes its window keys (`Screenmanager ...`) to the registry as it quits.

`uv run tools/pc_copy.py check|rename <copy exe or folder>...` says which copies have PlayerPrefs of their own and renames the others, in place (16 bytes; a second rename changes nothing).
On 2026-11-30 every existing copy under the main checkout's `work/` and the worktrees' `work/` was renamed once (21 copies, some sharing one file by hard links, while no player was running). The Steam install's file still has `Le Cartel Studio`.

### Cinematic skips (checked with the trace)

How a skip works in the game (`work/decomp/acs/CinematicDialog.cs`):

- A press of Start (`GameManager.IsStartPressed`) or Escape in an active dialog with `manage_skip` and no `skip_wait_destroy` left calls `EndRecursive`.
- `EndRecursive` ends this dialog (`EndCinematic`, then `LaunchEnd`: the player's `DoEndCinematic`, its `activate_objects`, `deactivate_objects` and `destroy_objects`, `EndWait`) and sets `skip` on every `next_cinematic` after it.
- Each of those then launches with `skip` set: it locks the player, runs its objects-on-start, and ends at once (`Launch`: `if (skip) { EndCinematic(); yield break; }`). Its `LaunchEnd` runs the same object lists as when it is watched.
- A dialog whose `skip_wait_destroy` object still exists ends only once that object is gone (`WaitLaunchEnd`).

The other skips are smaller and set no state of their own:

- `CameraFollowing` (a travelling: it runs at 20 times the speed).
- `Delirium` (10 times the transition speed).
- `Level1Intro` (`EndLevel`).
- `GameScore` and `Credits`.

PC copy, Level 4-4, autoplay, `-mrb-skip off`, one press with `-mrb-skip-once`, `-mrb-cine-trace` (both in the Flags table):

- The boss intro skipped at its first line (`DialogBubblePrefab:1`), at Vlad's (`DialogBubblePrefab2:0.5`) and at the ninja's last (`DialogBubblePrefab3:0.3`): the four dialogs end in 1-2 frames each. The Train, Boss4, LeaderBoss, the soldiers and CameraCheckpoint6 are activated as in the watched intro. The player is released and the fight is played.
- The ending skipped 0.3 s and 4 s into `EndDialog1`: EndDialog2 to 7 end in a frame each, `CinematicEnd` runs, and 5-1 loads.
- The harness's repeated skips (a press every 0.35 s): 4-4 is played through to 5-1.

No skip left a dialog, the player or the train half-set.

## Build indices

0 Menu, 1 Tutorial, 2 Level 0-1, 3 Level 1-Intro, 4-6 Level 1-1 to 1-3, 7-9 Level 2-1 to 2-3, 10-13 Level 3-1 to 3-4, 14-17 Level 4-1 to 4-4, 18-22 Level 5-1 to 5-5, 23-25 Level 6-1 to 6-3, 26-29 Level 7-1 to 7-4, 30-35 Level 8-1 to 8-6, 36-45 Survival 0-9, 46 EndScore, 47 Credits, 48 Loading.

## Hooks in the game's code (DiagPasses.cs)

- `HookDiagInstall`: `GameManager.Awake` and `Toolbox.Awake` start with `DiagFlags.Install()`.
- `HookLevelEvents`: `GameManager.LoadLevel` starts with `DiagLevels.LoadStarted(name)`; `InitAwake` and `InitStart` end with `SceneAwake` and `LevelStarted(current_scene)`; `IsStartPressed` and `IsNextPressed` start with `if (DiagLevels.SkipPressed/NextPressed(current_scene)) return true;`; GameLoader's wait for Start passes its answer through `DiagLevels.ContinueLoading`.
- `PatchAutoplayLead`: `Player.FollowPlayer` starts with `if (DiagAutoplay.Leads(this)) { Move(LeadX(), LeadY(), 1f); return; }`.
- `AddVitaMemoryReaders`: the class `MrbDiagVita` above (its methods are only ever called on the PS Vita).
- `TimeUpdateRoots`: the phase timing above, and a class `MrbDiagPhaseNames` in each assembly that names the ids.
- `TraceGameCalls` (only with `MRB_EXC_TRACE=1`): `-mrb-exc-trace` above, and a class `MrbDiagTraceNames` in each traced assembly that names the ids.
