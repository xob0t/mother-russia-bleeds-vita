# The game's other per-frame scripts

What the game's per-frame scripts cost on the PS Vita outside the characters (docs/physics.md), the lights (docs/lighting.md) and Rewired (docs/perf.md), what keeps uGUI rebuilding in every level, and the switches that cut it.
Code: `tools/compat/PerfScript*.cs`, `tools/rewriter/PerfScriptPasses.cs`.
Console numbers are from the perf lead's build-28 sweep (`work/perf/runs/sw28-a`, `sw28-b`, ARM 444 / GPU 222); Vita3K and the PC copy only show what runs and how often, their timings are relative.
Prose here is one sentence per line.

## Where the main thread goes (build 28, console)

Medians of the 2-s beats, ms per frame (`work/script/scratch/phases.py` over the two sweep logs).
`update` is the first Update to the last; `scripts_update` is the game's own Update time inside it (DiagPhases' wrapped methods, Rewired included).

| Scene | frame | update | scripts_update | late | scripts_late | prerender | render |
|---|--:|--:|--:|--:|--:|--:|--:|
| Tutorial | 16.9 | 3.9 | 2.0 | 1.4 | 0.8 | 5.4 | 1.8 |
| Level 1-1 | 21.2 | 5.3 | 2.8 | 1.9 | 0.8 | 5.2 | 2.2 |
| Level 2-1 | 24.8 | 6.0 | 3.3 | 2.7 | 1.3 | 8.4 | 1.5 |
| Level 3-2 | 23.3 | 5.6 | 2.6 | 3.2 | 2.2 | 4.3 | 5.6 |
| Level 4-3 | 20.5 | 4.8 | 2.5 | 2.2 | 1.2 | 5.1 | 2.1 |
| Level 5-2 | 26.1 | 6.2 | 3.3 | 4.5 | 0.7 | 5.6 | 3.5 |
| Level 6-1 | 24.5 | 5.1 | 2.3 | 2.8 | 1.7 | 6.2 | 3.1 |
| Level 7-1 | 21.1 | 4.4 | 2.1 | 2.7 | 1.8 | 4.6 | 2.6 |
| Level 8-1 | 24.5 | 5.5 | 2.8 | 4.2 | 1.6 | 6.1 | 2.7 |
| Level 8-5 | 29.6 | 7.7 | 2.7 | 2.8 | 1.2 | 6.3 | 5.2 |
| Survival 4 | 21.0 | 4.6 | 2.3 | 2.0 | 1.0 | 5.0 | 3.0 |

- The game's own Update code is only 2-3.3 ms of the 4-8 ms `update` phase, and Rewired's InputManager_Base.Update is 1.0-1.1 ms of that.
  The other 2-5 ms between the first and the last Update are not the game's: the engine's call into each behaviour, MrbCompat's own behaviours (PerfUi, PerfGpu, PerfLights, the harness) and the phase timing's two timestamps per call.
  See "Not done" for what would split it.
- In `late`, 5-2 and 8-1 spend 3.5 and 2.6 ms outside the game's code: PerfLightList's ranking (the lighting agent's).
- `prerender` is uGUI's rebuild and batching plus the renderer and particle updates; it is where the hidden UI animators below land.

## Hot list

### The game's per-frame scripts (build 28, console, ms per frame, calls per frame)

Means over each scene's beats of DiagPhases' top 14 (`work/script/scratch/tops.py`); outside my scope in brackets.

| Method | Where | ms | calls | What it does every frame |
|---|---|--:|--:|---|
| [InputManager_Base.Update] | everywhere | 1.0-1.1 | 1 | Rewired (perf lead, `-mrb-rewired-direct`) |
| [Character.LateUpdate, FixedUpdate] | everywhere | 0.5-1.2, 0.2-0.8 | 2-6 | physics agent |
| ParticleCheck.LateUpdate | 3-2 | 1.21 | 8 | blood particles' placement (perf lead's `-mrb-particle-check skip` already on) |
| RotatingSpot.Update | 5-2 (31 in the scene), 7-3 (28) | 0.85 | 24 | aims a swinging spotlight: LookAt, two Euler conversions, two rotation writes |
| AnimatedSprite.Update | 1-1, 2-1, 3-2, 8-5 (84-200 in a scene) | 0.39-0.56 | 25-49 | animated decor: sets the frame's sprite and its shadow's, every frame, on screen or not |
| CameraFollowing.FixedUpdate | 4-3, Survival 4 | 0.54-0.71 | 1 | moves the camera rig (two position writes a step; the rig carries 108 transforms in 4-3) |
| Weapon.FixedUpdate / LateUpdate | 2-1, 7-1, 8-5 | 0.39-0.50 / 0.12-0.19 | 4-7 | each weapon's step: box sync, two "security" linecasts for a grounded weapon; its shadow |
| SpriteManager.Update | 2-1, 8-1 | 0.28-0.30 | 1 | decor activation (perf lead's `-mrb-decor-check 4` already on) |
| Twilight.Update | 4-3, Survival 4 | 0.27 | 1 | the train's shake timer |
| Player.Update | everywhere | 0.15-0.30 | 1 | (gameplay; PlayerGUI.Refresh's writes are no-ops when unchanged) |
| WiggleObject.Update | 1-1, 2-1, 3-2 (36-99 in a scene) | 0.11-0.13 | 15-22 | flies: a random walk, two position writes |
| GameManager.Update | everywhere | 0.10 | 1 | |
| PlayerScore.Update | everywhere | 0.02-0.05 | 4 | builds `GetScore() + ""` to compare with the score text (garbage only; the Text setter itself ignores equal strings) |

### What uGUI rebuilds every frame (PC copy, `-mrb-script-trace`)

`-mrb-script-trace 10` (PerfScriptTrace.cs) reads uGUI's layout and graphic rebuild queues just before uGUI empties them, and the RectTransforms that changed, every frame.
PC copy (`work/script/pc`, the PS Vita's HUD modes forced with `-mrb-script-pc-ui -mrb-ui-anim hidden,nest,overlay`), autoplay, 60 fps; logs `work/script/pcruns/t3-21-output.txt` (2-1) and `t4-sweep-output.txt` (1-1, 3-2, 4-3, 5-2, 6-1, 7-1, 8-1, 8-5, Survival 4).
In every level, in 100% of frames:

- `Canvas/BubbleHint` (LayoutRebuilder) and its two Images, **hidden** (its own CanvasGroup at alpha 0): the hint bubble every weapon and character carries (PlayerHint), 1-3 of them at a time. PlayerHint hides it by its CanvasGroup's alpha, and its Animator (controller BubbleHint, one looping clip that pulses the Images' colours) goes on animating it, which dirties both Images and the bubble's layout group in every frame.
- In 2-1 (and 1-x, 3-2 during dialogs), `CinematicText/Layout` (LayoutRebuilder): the in-level dialog box. Its `SkipArrow` (controller DialogArrow, one looping clip that bobs it) sits hidden at alpha 0 (CinematicDialog.Start sets it for dialogs that don't wait for a press) and animates anyway; the arrow's Image and its LayoutElement (ignoreLayout) mark the whole dialog's layout for a rebuild every frame.

So 2-1 rebuilds two layout roots and two graphics in every frame, the other levels one layout root and two graphics.
Everything else was occasional: the score text while it counts (12-48% of frames in a fight: its own Animator and its changing text, legitimate), the timer's seconds (1%).
This fits the console: in 2-1 only `-mrb-ui-anim layout-off` (every layout group off) took uGUI's rebuild from 7 to 1 ms (docs/perf.md, "The HUD as overlay canvases").
PerfUi's `hidden` doesn't catch these two because it looks for an alpha-0 CanvasGroup above the animated object, not on it (on it, the Animator might be what fades it in).

### Renderer counts

Build 8's census (`b8-sweep`, the last before the census was dropped from the sweeps): 53-143 enabled SpriteRenderers (10-37 visible), 17-29 Animators (17 of them the HUD's), 32-42 particle systems of which 0-7 emit, 400-530 behaviours.
The probe in 4-3 (`MRB_PROBE`) counts 5-206 live particles.
Particle systems and scene Animators are too few to matter; nothing here was changed for them.

## Switches

Read from `ux0:data/MRB/args.txt` at start and from `ux0:data/MRB/perf.txt` every 2 s (live); `MRB_SCRIPT settings:` / `MRB_SCRIPT live (perf.txt):` lines say what is set.
Off the PS Vita nothing changes unless a flag is given.

| Flag | PS Vita default | `game` | What it does |
|---|---|---|---|
| `-mrb-script-ui-hidden on` | on | the game's | PerfScriptUi.cs. Pauses a UI Animator while its own CanvasGroup is at alpha 0, and switches off a Canvas on that same object (nothing under it can show); resumes both in the frame the alpha rises. Only for controllers with one state, one looping clip, no parameters and no curve on a CanvasGroup's alpha or an active/enabled state (from the game's AnimatorControllers: ArrowDown, ArrowUp, BubbleHint, DialogArrow, Loading, PlayerArrowLeft, PlayerArrowRight), so no script can ask such an Animator for anything but its loop. UI Animators are looked up every 2 s (`FindObjectsOfType<CanvasGroup>`), checked every frame in LateUpdate. Logs `MRB_SCRIPT ui-hidden pauses <path> (<controller>)` the first time each pauses. |
| `-mrb-script-offscreen on` | on | the game's | PerfScriptDecor.cs + rewriter HookOffscreenDecor. RotatingSpot.Update skips its aim while its light's range can't reach the view (its clock and swing choice still run, so it is where the game's would be once in reach); AnimatedSprite.Update skips setting the frame's sprite (and its shadow's) while the renderer is more than 2 units outside the view, never for a moving one (its clock, fades, end and pause still run); WiggleObject.Update (flies) is skipped while 2 units outside the view, never for one that follows an object. The view is the main camera's orthographic rectangle, once a frame. `MRB_SCRIPT offscreen <scene>: skipped per frame spots= sprites= wiggles=` every 10 s. |
| `-mrb-script-trace <s>` | off | | Measuring aid (above): `MRB_SCRIPT_UI` every s seconds. Reflection and a walk over every RectTransform each frame: some ms a frame. |
| `-mrb-script-pc-ui` | | | PC copy only: installs PerfUi too (its RuntimeInitializeOnLoadMethod doesn't run there), so a PC run has the PS Vita's HUD modes. |

Behaviour checks:
- ui-hidden, PC copy (`work/script/pcruns/v1-21-output.txt`, `v3-52-output.txt`): in 2-1 the per-frame layout rebuilds went from 2.00 to 0.00 and graphic rebuilds from 2.02 to 0.02 a frame; in 5-2 from 1.0 / 2.0 to 0.06-0.40 / 0.13-0.53 (the rest is the score counting). It paused the bubbles of Player1, the bat, the extinguisher and the loading panel's loop; the hint bubbles and the dialog's text show as before (screenshots `work/script/pc/mrb-shots`). No exception.
- offscreen, PC copy: 2-1 skips 37.7 of its AnimatedSprite frames and 17 flies a frame; 5-2 skips 8-14 of its 24 spot aims and 4-9 sprites a frame. The bot played the same both ways; screenshots in 5-2 show the spots lighting the room as in the game.

## Vita3K (instance 36, title MRBX00001, test build s1)

RESULTS_PLACEHOLDER

## Console A/B for the perf lead

Any build with PerfScript (test build s1, or the next integrator build after it).
ARM 444 / GPU 222 pinned; `-mrb-canvas-time` gives uGUI's share (`MRB_CANVAS rebuild= after=`); `tools/perf.py report` doesn't split rows at `MRB_SCRIPT live` lines, so either compare whole runs (1, 3) or split a live run with `uv run python work/script/scratch/split.py work/perf/runs/<run>` (2, 4, 5).

```
# 1. Level 2-1, the biggest expected gain (hidden bubble + dialog arrow: ~5-6 ms of uGUI layout): game vs on, one launch each
uv run tools/perf.py run sc1-21-game --seconds 150 -- -mrb-level 2-1 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-canvas-time -mrb-cpu-mhz 444 -mrb-gpu-mhz 222 -mrb-script-ui-hidden game -mrb-script-offscreen game
uv run tools/perf.py run sc1-21-on   --seconds 150 -- -mrb-level 2-1 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-canvas-time -mrb-cpu-mhz 444 -mrb-gpu-mhz 222
# 2. The same, switched live every 30 s (one launch, same fight): game, ui-hidden only, both, offscreen only
uv run tools/perf.py run sc2-21-live --seconds 200 --live "40:perf.txt:-mrb-script-ui-hidden game -mrb-script-offscreen game" --live "70:perf.txt:-mrb-script-ui-hidden on -mrb-script-offscreen game" --live "100:perf.txt:-mrb-script-ui-hidden on -mrb-script-offscreen on" --live "130:perf.txt:-mrb-script-ui-hidden game -mrb-script-offscreen on" --live "160:perf.txt:-mrb-script-ui-hidden on -mrb-script-offscreen on" -- -mrb-level 2-1 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-canvas-time -mrb-cpu-mhz 444 -mrb-gpu-mhz 222
# 3. Level 5-2 (31 swinging spots, list8 lighting): game vs on
uv run tools/perf.py run sc3-52-game --seconds 150 -- -mrb-level 5-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-canvas-time -mrb-cpu-mhz 444 -mrb-gpu-mhz 222 -mrb-script-ui-hidden game -mrb-script-offscreen game
uv run tools/perf.py run sc3-52-on   --seconds 150 -- -mrb-level 5-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-canvas-time -mrb-cpu-mhz 444 -mrb-gpu-mhz 222
# 4. A sweep with the defaults against build 28's (sw28-a/b), for every level's change and regressions
uv run tools/perf.py run sc4-sweep-a --seconds 900 -- -mrb-sweep 90 -mrb-sweep-list tutorial,1-1,2-1,3-2,4-3,5-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-canvas-time -mrb-cpu-mhz 444 -mrb-gpu-mhz 222 -mrb-shots 30
uv run tools/perf.py run sc4-sweep-b --seconds 900 -- -mrb-sweep 90 -mrb-sweep-list 6-1,7-1,7-3,8-1,8-5,s4 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-canvas-time -mrb-cpu-mhz 444 -mrb-gpu-mhz 222 -mrb-shots 30
# 5. Level 7-3 (28 spots, 200 animated decor) and 4-3 (hidden bubble only), live game/on
uv run tools/perf.py run sc5-73-live --seconds 160 --live "40:perf.txt:-mrb-script-ui-hidden game -mrb-script-offscreen game" --live "90:perf.txt:-mrb-script-ui-hidden on -mrb-script-offscreen on" -- -mrb-level 7-3 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-canvas-time -mrb-cpu-mhz 444 -mrb-gpu-mhz 222
uv run tools/perf.py run sc5-43-live --seconds 160 --live "40:perf.txt:-mrb-script-ui-hidden game -mrb-script-offscreen game" --live "90:perf.txt:-mrb-script-ui-hidden on -mrb-script-offscreen on" -- -mrb-level 4-3 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-canvas-time -mrb-cpu-mhz 444 -mrb-gpu-mhz 222
```

What to read: fps, `prerender` and MRB_CANVAS `rebuild`/`after` for ui-hidden (expected: 2-1's rebuild from about 7 to 1-2 ms, the others 0.5-2 ms lower); `update` and the methods AnimatedSprite.Update, WiggleObject.Update, RotatingSpot.Update in `top` for offscreen (expected: 5-2's RotatingSpot 0.85 ms about halved, 2-1's AnimatedSprite and WiggleObject about two thirds lower).
Look at the shots for hint bubbles that don't show (pick up a weapon prompt), a dialog's skip arrow that doesn't bob when a line waits, decor caught on a wrong frame at the screen's edge, and spotlights pointing the wrong way as they enter.

## Not done (candidates, with what they'd need)

- **The 2-5 ms of `update` outside the game's code.** To split it: the console's `update` with and without `-mrb-phases` (the timing's own cost, two timestamps per call on a few hundred calls), and a stall sample from `update` (`-mrb-stall-sample <ms> -mrb-stall-from update`, the perf lead's PerfStall).
- **MrbCompat's own periodic scans.** Every 0.25 s PerfUi calls `FindObjectsOfType<Animator>` (plus a GetComponentInParent per UI Animator) and `FindObjectsOfType<Canvas>`, and PerfGpu calls `Resources.FindObjectsOfTypeAll` on BrightnessContrastGamma's type (every loaded behaviour of the type, assets included); PerfLights scans the lights every second. Each is a spike in one frame of 15; their owners could time them once (Stopwatch around the call, a log line every 10 s) to see whether they feed the dips (p10 22-34 fps).
- **Weapon.FixedUpdate for weapons lying still** (0.4-0.5 ms in 2-1, 7-1, 8-5): the same idle-step test as the physics agent's characters (grounded, joint at rest, no owner, no velocity) would run it one step in n. Not done: a grounded weapon's body is kinematic and slides after landing (`slide_speed`), so the rest test needs checking against Weapon.Update first.
- **CameraFollowing.RefreshPosition** writes the rig's position twice a step (the lerp, then the same rounded to 0.01): one write would halve the rig's transform propagation (108 transforms in 4-3; 0.54 ms there). Small.
- **PlayerScore.Update** allocates two strings a frame (`GetScore() + ""`) only to compare: with the collector held (PerfGc) that is garbage toward its 24 MB cap, not time.

## Files

- `tools/compat/PerfScript.cs` (install, live perf.txt), `PerfScriptSettings.cs` (the switches, the MRB_SCRIPT lines), `PerfScriptUi.cs` (ui-hidden), `PerfScriptDecor.cs` (offscreen), `PerfScriptTrace.cs` (the trace).
- `tools/rewriter/PerfScriptPasses.cs`: `HookPerfScriptInstall` (GameManager.Awake, Toolbox.Awake: 2 sites), `HookOffscreenDecor` (RotatingSpot.Update, AnimatedSprite.Update, WiggleObject.Update: 1 each); registered in `MrbRewriter.cs`.
- Scratch (`work/script/scratch`): `tops.py`, `phases.py` (the tables above from a console log), `split.py` (a live run split at its MRB_SCRIPT lines), `ctrl.py` (which AnimatorControllers animate visibility), `tree.py` (a scene object's hierarchy), `pcrun.sh` (patch and run the PC copy), `build.sh`, `package.py` (snapshot and MRBX00001 VPK).
