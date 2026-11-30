# Fixed steps, physics and the crowd

What a fixed step costs on the PS Vita, why Level 5-5 spirals down to 5-7 fps, what else in its frame scales with its 33 characters, and the flags that cut it.
Code: `tools/compat/PerfPhysicsStep.cs`, `tools/compat/PerfPhysicsCrowd.cs`, `tools/rewriter/PerfPhysicsPasses.cs`.
(`tools/compat/PerfPhysics.cs` is the perf lead's camera-rig colliders, docs/perf.md.)
Prose here is one sentence per line.

## The game's settings

- `ProjectSettings/TimeManager.asset`: Fixed Timestep 0.02 (50 Hz), Maximum Allowed Timestep 0.33333334, time scale 1.
  The pipeline writes it as exported; no code in the game sets `Time.fixedDeltaTime` or `Time.maximumDeltaTime` (it only reads `fixedDeltaTime`, in Character, Weapon, Helicopter, CameraFollowing and Parallax).
  The game changes `Time.timeScale` for its slow motions (bosses' deaths, CameraZoom).
- `Physics2DSettings.asset`: gravity -30, 8 velocity and 3 position iterations.
- Unity runs as many fixed steps in a frame as the frame's time needs, and clamps that time (and `Time.deltaTime`) at the maximum: with 0.333 s that is up to 16 steps a frame.

## Level 5-5: why it spirals

The boss arena holds 33 characters: the Butcher and 32 "cramps" (`CrampPrefab`, `Enemy` with `ai_type` CRAMP, tag Neutral, every behaviour state CAMP).
The cramps are spectators: their AI does nothing but walk back to where they started when pushed more than 0.6 away; the player and the boss can hit, throw and kill them.
Each character is two dynamic rigidbodies (`Body` and `GroundHitbox`, the ground box set to NeverSleep, mass 10^6) held by a SpringJoint2D, plus four box colliders (two of them triggers).

The perf lead's console run `lb21-5-5` (build 21, ARM 444 / GPU 222, docs/perf.md) once the crowd is active, ms per frame:

| t (s) | frame | fixed | physics | Character.FixedUpdate (calls/frame) | Character.LateUpdate | Enemy.Update | update | prerender |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 104 | 77 | 39 | 4.4 | 21.4 (128) | 10.3 | 2.5 | 9.4 | 5.0 |
| 115 | 302 | 196 | 6.1 | 100.0 (540) | 12.2 | 5.5 | 30.1 | 39.9 |
| 143 | 152 | 94 | 5.7 | 49.3 (268) | 11.7 | 3.6 | 19.3 | 7.8 |

540 calls a frame is 35 characters times about 15 steps.
Per step that is about 0.18 ms of Character.FixedUpdate per character (6.5 ms for the crowd), and about 6 ms more in the engine's step (Box2D for 66 awake bodies and the transforms written back), so about 13 ms a fixed step.
The rest of the frame (Update, LateUpdate, Animators, uGUI, rendering) is 60-100 ms.
A frame of F ms outside the fixed steps then settles where frame = F + 13 x frame / 20, which for F = 70 gives 200 ms: the 5 fps seen.

### What Character.FixedUpdate does for each character in each step

Decompiled (`work/decomp/acs/Character.cs`, line 1099):
- `UpdateBoxes`: up to 8 transform position reads and writes (the Body's x set to the ground box's every step, a teleport for Box2D even when nothing moved), Camera.main and a ViewportToWorldPoint when airborne, the lerps of a pending ground move.
- `CheckFreeze`, then a speed clamp for enemies (a WorldToViewportPoint).
- `CheckBottom` (landing; a CameraBorder linecast when airborne) and `CheckWalls` (a linecast whenever the Body moves).
- `transform.FindChild("Impact1")` twice every step (a native search by name, with the string marshalled each time), and four more lookups while the hit effect shows.
- Two "security" linecasts (WallTop below, then WallBottom above) for every character with controls, which put a character found inside a wall back on top of it.

For a cramp standing in the crowd, all of this rewrites the transforms with the values they have and casts two linecasts that find nothing.

## Flags

All in `ux0:data/MRB/args.txt`; all nine settings also switch live through `ux0:data/MRB/perf.txt` (read every 2 s; one `MRB_PHYS live (perf.txt): steps= hz= iter= idle= cache= sleep= late= anim= update=` line, which `tools/perf.py report` uses to split its rows).
Off the PS Vita nothing changes unless a flag is given.

| Flag | PS Vita default | game | What it does |
|---|---|---|---|
| `-mrb-max-steps <n>` | 3 | `game` (0.333 s, 16 steps) | `Time.maximumDeltaTime` = n x the fixed step: at most n steps a frame. Below 50/n fps the game's clock slows instead of spiralling (Time.deltaTime is clamped the same way, so the whole game slows evenly). |
| `-mrb-fixed-hz <hz>` | `game` (50) | 50 | `Time.fixedDeltaTime` = 1/hz. |
| `-mrb-physics-iter <v>,<p>` | `game` (8,3) | 8,3 | Box2D's velocity and position iterations. |
| `-mrb-fixed-idle <n>` | 4 | `game` | An idle character runs Character.FixedUpdate one step in n. |
| `-mrb-fixed-cache on` | on | `game` | Character.FixedUpdate's `FindChild` answered from a cache. |
| `-mrb-idle-sleep on` | `game` | `game` (every ground box NeverSleep) | An idle character's ground box may sleep. Measured useless so far (below). |
| `-mrb-late-idle <n>` | 4 | `game` | An idle character runs Character.LateUpdate one frame in n; in the others its shadow takes the Body's sprite. |
| `-mrb-update-idle <n>` | 4 | `game` | An idle CAMP spectator runs Enemy.Update one frame in n, the skipped frames' time given to the next. |
| `-mrb-anim-idle <n>` | `game` | `game` | An idle character's Animator steps one frame in n. Saves nothing measurable (below). |
| `-mrb-fixed-profile` | off | | Every 2 s an `MRB_PHYS` line (below). |

### `-mrb-fixed-idle`: idle characters

The rewriter adds to `Character` a method `bool MrbQuiet()` and two fields `mrb_idle` and `mrb_rest` (NotSerialized, so the scenes' serialized layout stays the game's), and starts `Character.FixedUpdate` with
`if (PerfPhysicsGate.Idle && PerfPhysicsCrowd.SkipStep(MrbQuiet(), ref mrb_idle, ref mrb_rest, ground_box_rigidbody2D)) return;`.
`MrbQuiet` is true for a character that is:
- an AI character (`enemy_script` set, `char_name` IA_*), never a player or a boss (`IsBoss()`, which includes Boss6);
- grounded, its spring joint enabled at 0.02 or less;
- alive, and not punched, struck, hit, hard-punched, ejected, bouncing, caught or catching, grabbing, sliding, slashing, crushed, spawn-attacking, jumping, landing, pre-falling, hit in the balls, frozen, in a fatality, throwing or dashing;
- with no slide, slash, slide-back, freeze, attack freeze, pending throw damage or body vibration;
- with no pending ground move (`enemy_ground_pos`, `destination_position`);
- with its ground box not moving: either its velocity is exactly 0 (the AI's Move sets it, 0 when it stands), or the last physics step didn't move it by more than 0.002 (blocked: below);
- in a level with no boss suction or force field (Level 8-5's, which move every character in FixedUpdate).

Blocked walkers: below 30 fps or so most of the 5-5 cramps keep a vertical ground-box velocity, because the CAMP AI walks them back toward the spot they started on and something stops them (on the PC at 20 fps, 60-90 such tests a frame), so they walk in place.
`MrbStepPos()`, called in Character.FixedUpdate's hook only, records the ground box's position before each step while it has a velocity, and MrbQuiet counts such a character as standing when the position hasn't moved since: its FixedUpdate, LateUpdate and Update then do the same things every frame (the Walk animation keeps playing through the Animator, which isn't gated).
Without this, the idle share in 5-5 fell from about 90% to about 30% at low frame rates, exactly where it is needed.
The Body's own velocity is not tested: it hangs on the spring joint under gravity and is never exactly 0, and in FixedUpdate it only decides whether CheckWalls casts, which for such a character changes nothing.
Each idle character runs its full step once in n steps, each on a step of its own (staggered), and every step again from the first step it isn't idle, so a hit, a throw or a push is handled at once; the security linecasts and the hit-effect placement of an idle character run at 1/n rate.
Measured on the PC copy in 5-5 (full speed, the bot fighting the Butcher): 88% of character steps are idle, 66% skipped with n = 4; the bot beat the Butcher and the level went on to 6-1, with cramps hit and killed along the way, and no exception.

### `-mrb-late-idle`: Character.LateUpdate

Character.LateUpdate costs 0.33 ms per character a frame on the console (11-12 ms in 5-5). For a standing character it sets about 35 Animator parameters by name, the sorting order from its ground position, the shadow (ShadowMaker.Animate: the Body's current sprite, flip, position, rotation), the facing (localScale), and rounds both positions to the pixel grid.
While it stands, all of that writes the values already there, except the shadow's sprite, which follows the Body's animation.
The rewriter adds `bool Character.MrbLateQuiet()`: MrbQuiet, and no Animator parameter source active (punch, combo, focus, block, special, charge, pick, run, berserk, invulnerability), no weapon (its sorting follows the animation), no looping particle emitter, no material fade (`temp_material_smooth`), no pending flip (`do_flip`), no breath object, `transform.localScale.x == dir_x * start_scale.x` (facing already applied), and Animator, shadow and sprite renderer present.
`ShadowMaker.MrbSprite(Sprite)` (also added) sets the shadow's sprite and Level 8-1/8-2's reflection's, nothing else.
Character.LateUpdate starts with
`if (PerfPhysicsGate.Late && PerfPhysicsCrowd.SkipLate(MrbLateQuiet(), ref mrb_late, ref mrb_anim, ref mrb_anim_dt, anim)) { shadow_maker.MrbSprite(sprite_renderer.sprite); return; }`:
an idle character runs it fully one frame in n (staggered across characters), and every frame from the first frame it isn't idle; Enemy.LateUpdate's own part (hint sorting, trail, explosion tint) always runs.
What can lag: `anim_info` (the Animator state the game reads) refreshes one frame in n for an idle character; a character that turns (dir_x changes) fails the facing test and runs that frame.

### `-mrb-update-idle`: Enemy.Update

For a CAMP spectator, Enemy.Update (with Character.Update) counts down its timers, re-picks a target every 1-1.5 s, turns to face it and walks back toward its starting spot: 0.13-0.16 ms per character on the console (4-5 ms in 5-5).
`bool Enemy.MrbCampIdle()`: MrbLateQuiet, the AI in its CAMP state, not human-driven, not dead, fading, cinematic-only or waiting to spawn, no weapon sought, no destination, no explosion counting down, no scene transition.
Enemy.Update starts with `if (PerfPhysicsGate.Update && PerfPhysicsCrowd.SkipUpdate(MrbCampIdle(), ref mrb_upd, ref mrb_upd_dt, ref GameManager.delta)) return;`, and each of its 18 returns passes `PerfPhysicsCrowd.UpdateDone(ref GameManager.delta)`.
Every timer and cooldown in Character.Update, Enemy.Update, UpdateAI and AI counts `GameManager.delta` (none reads Time.deltaTime), so a skipped frame's delta is owed and added to `GameManager.delta` for the next full call, then the frame's own value is put back; if that call ends in an exception before its return, the next gate call puts it back.
So the timers keep their total time; a spectator turns to face its target, or starts walking back, up to n-1 frames late.
Berserk characters are excluded (MrbLateQuiet): Character.Update stops their berserk timer in a frame whose delta exceeds 0.2 s.

### `-mrb-anim-idle`: Animators

The Animators are culled already (`cullingMode` CullUpdateTransforms on the cramps, so off-screen ones skip their transforms) and nothing in the game toggles `Animator.enabled`.
With n > 1 an idle character's Animator is disabled and stepped by `Animator.Update(time)` one frame in n, then enabled again (caught up to the frame) the first frame the character isn't idle. The cramps' Idle clip changes sprite every 0.117 s, so n = 2 moves a sprite change by at most a frame.
In Vita3K it saved nothing: the engine's "anim" phase fell from 1.83 to 1.00 ms, and the manual steps took 1.0 ms in LateUpdate, so one manual step costs as much as the engine's batched update of the same Animator. It stays at `game`; the console can confirm (A/B below).
`-mrb-anim-batch <n>` (docs/perf.md, "Crowds, round 3") replaces it: the same idle Animators run in the engine's batched update one frame in n, their speed raised for that frame by the time they missed, and no manual step. When it is on, it takes over the same hook (PerfPhysicsCrowd.BatchLate).

### What else scales with the crowd

Per cramp: Enemy (Character's FixedUpdate, Update, LateUpdate), AudioManager (an Update of three timers: 0.07 ms for 34 on the console), ShadowMaker (no per-frame method; driven by Animate), FallDetectionZone (OnTriggerStay2D only), two SpriteRenderers, an Animator, two rigidbodies, four colliders, an AudioSource.
In lb21-5-5 the frame's non-script parts also grow with the fixed steps: at 15 steps a frame `update` was 30 ms with 9.5 ms of scripts and `prerender` 40 ms, against 9.4 / 5.1 and 5 ms at 4 steps; what that is isn't known yet (a stall sample in `update` would tell), and `-mrb-max-steps` bounds it.

### `-mrb-fixed-cache`

`PerfPhysicsCrowd.FindChild(parent, name)`: a child found is used while it exists; a name not found is looked up again after a second (the game never creates "Impact1" at run time: it is part of the prefab or absent).
Since 2026-11-28 (the crowds work, docs/perf.md) the call right after one for the same parent and name, in the same frame, gets the same answer without the tables: Character.FixedUpdate asks `FindChild("Impact1") != null && FindChild("Impact1").gameObject.activeSelf`, and the tables cost 10 us a call on the console.

### The crowd flags beside these (docs/perf.md, Crowds)

`-mrb-cast-reuse` answers Character.FixedUpdate's two security linecasts from the last cast while the character hasn't moved. Its bound is in fixed time (n-1 steps since the last real cast), not in calls, because the idle gate here (`-mrb-fixed-idle`) runs an idle character's FixedUpdate one step in n: counted in calls, 3 reused answers would have covered about 12 steps. With the bound, an idle character whose full step comes every 4th step casts again at each full step. A level whose wall colliders can move or switch gets no reuse; what the scan can't see is found at most n-1 steps late.

### `-mrb-idle-sleep`

The game makes every ground box NeverSleep, so Box2D steps all 66 bodies of the arena every step.
With `on`, an idle character's ground box is set to StartAwake (only if it was NeverSleep), and back to NeverSleep (which wakes it) the first step the character isn't idle, or when the flag goes off.
On the PC copy in 5-5 only about 5% of those ground boxes ever fell asleep (`asleep=` against `resting=`; the census showed 41-75 of 53-77 rigidbodies awake): the game rewrites both of a character's transforms every frame (LateUpdate's pixel snapping while the Idle animation plays), and the Body hangs on its joint under gravity, which keeps the islands awake.
So it stays off; letting the crowd sleep would mean skipping those transform writes too.

### `-mrb-fixed-profile`: the MRB_PHYS line

`MRB_PHYS t= scene= frames= steps_per_frame= steps_max= speed= fixed_dt= char_steps= quiet= skipped= resting= asleep= blocked= late= late_quiet= late_skipped= anim_skipped= upd= upd_quiet= upd_skipped= fu= quiet= boxes= freeze= bottom= walls= linecast= findchild= viewport= late_test= late_gate= upd_test= busy=`
- `steps_per_frame`, `steps_max`: fixed steps (counted in a FixedUpdate of MrbCompat's own);
- `speed`: game time over real time (1.00 at full speed, less when `-mrb-max-steps` slows the clock; the game's own slow motions are left out);
- `char_steps`, `quiet`, `skipped`: per frame, Character.FixedUpdate calls, idle ones, skipped ones; `resting`, `asleep`: steps of characters whose ground box `-mrb-idle-sleep` let sleep, and of those found asleep;
- the sections, as `ms per frame/calls per frame`: `fu` the whole method, `quiet` the MrbQuiet test, then the calls in its body (`boxes` UpdateBoxes, `freeze` CheckFreeze, `bottom` CheckBottom, `walls` CheckWalls, `linecast` the security linecasts, `findchild`, `viewport` the camera projections);
- `blocked`: MrbQuiet tests (from all three hooks) that found a walker the last step didn't move; `late`, `late_quiet`, `late_skipped`, `anim_skipped`, `upd`, `upd_quiet`, `upd_skipped`: per frame, the LateUpdate and Update gates' calls, idle ones, skipped ones, and Animator frames skipped;
- `late_test`, `late_gate`, `upd_test`: the gates' own time (MrbLateQuiet, SkipLate with the Animator steps it makes, MrbCampIdle);
- `busy`: the tests that kept characters from being idle, most frequent first, per frame; `late:` and `update:` prefixes are the LateUpdate and Update tests' own (`late:busy` is MrbQuiet failing inside them).

The profile hooks cost one static bool read per call when off; on, two timestamps per call.

## Measurements

Vita3K runs Level 5-5's crowd at 30-60 fps (its CPU is far faster than the console's), with about 0.85 fixed steps a frame, so it never spirals and its frame rates say nothing here.
Its times are only relative: they show which part of a step each change removes.
Runs on instance 33 (title MRBC00001: the integrator's builds 24 and 25 and my test build p2, retitled), `-mrb-level 5-5 -mrb-autoplay -mrb-god -mrb-difficulty 3 -mrb-heartbeat 4 -mrb-phases -mrb-fixed-profile`, settings switched live through perf.txt every 25-30 s during the boss fight (logs in `work/physics/v3k/`; `work/physics/scratch/ab.py` makes the tables).

### Where a step goes (Vita3K, every flag at `game`: build 21's behaviour)

Character.FixedUpdate by section: the two security linecasts 35%, UpdateBoxes 16%, CheckWalls 14%, CheckFreeze 7%, FindChild 7%, CheckBottom 4%, the rest inline (the speed clamp, the scene-name tests).
The whole fixed step is about 1/3 the game's scripts and 2/3 the engine (Box2D for the awake bodies and the transforms it writes back) in Vita3K, against about half and half on the console (lb21-5-5 at t=115: 104 ms of scripts in 202 ms of fixed + physics).

### Idle characters and the cache (Vita3K, build 25, `work/physics/v3k/b-b25`)

Each setting held 25-50 s while the bot fought the Butcher; the crowd thins as cramps die, so the script time is given per 100 character steps:

| setting | characters | idle | skipped | Character.FixedUpdate per 100 character steps | fixed + physics per step | engine per step |
|---|--:|--:|--:|--:|--:|--:|
| idle game, cache game (build 21) | 34 | 89% | 0% | 4.0 ms | 3.83 ms | 2.31 ms |
| idle game, cache on | 24 | 89% | 0% | 3.4 ms (-15%) | 2.79 ms | 1.81 ms |
| idle 4, cache on (the defaults) | 26 | 90% | 67% | 2.3 ms (-43%) | 2.69 ms | 1.93 ms |
| idle 8, cache on | 24 | 91% | 79% | 1.7 ms (-57%) | 2.37 ms | 1.77 ms |

The engine's time per step hardly moves: it scales with the bodies, which stay awake whatever the scripts do.
On build 24 (`work/physics/v3k/a-b24`, where the idle test still required a Body at rest and so almost never held): `-mrb-physics-iter 4,2` cut the engine's time per step by 5%; `-mrb-fixed-hz 30` ran 0.50 steps a frame against 0.84 at the same cost per step, 40% less fixed-step time per frame.

### The step cap (PC copy)

At 8 fps (`-mrb-fps 8`, 125 ms frames) with `-mrb-max-steps 3`: 3.00 steps in every frame and `speed=0.48`, as computed (3 x 20 ms of game time per 125 ms).
At 20 fps the cap doesn't bite (2.5 steps a frame, speed 1.00).

### The per-frame gates (Vita3K, test builds p3 and p4)

`work/physics/v3k/d-p3`, `e-p4`, `f-p4`; the settings switched live every 20-25 s during the boss fight at difficulty 3. Per character (the crowd thins as cramps die), ms per call:

| setting (p4, `f-p4`) | characters | Character.LateUpdate | Enemy.Update + Character.Update | late phase per frame |
|---|--:|--:|--:|--:|
| late game, update game | 29 | 0.106 | 0.020 | 3.62 |
| late 4, update 4 (the defaults) | 23 | 0.050 (-53%) | 0.017 (-14%) | 1.66 |
| late 8, update 8 | 28 | 0.042 (-60%) | 0.016 (-22%) | 1.85 |

- About 87% of the LateUpdate calls and 75-88% of the Update calls in the fight are idle; with n = 4, 66-75% are skipped.
- The tests cost 0.003 ms per call (MrbLateQuiet) in Vita3K; the gate call 0.0003 ms when it only decides.
- The Update gate gains little: an idle spectator's Update is already cheap (0.016 ms in Vita3K) and its test is a fifth of that.
- `-mrb-anim-idle 2` (`e-p4`): anim phase 1.83 -> 1.00 ms, but 1.0 ms of manual Animator steps in LateUpdate: no gain.
- p3, before the blocked-walker test, ran at 20-25 fps in Vita3K and found only about a third of the crowd idle (`d-p3`): the reason for that test.

### What to expect on the console

From lb21-5-5 (13 ms a step: 6.5 ms of Character.FixedUpdate for 35 characters and 6 ms of engine) and the shares above:
- idle 4 + cache: the scripts' half of each step 40-45% lower, about 10 ms a step;
- the cap of 3: with the rest of the frame at 70 ms, a frame of 70 + 3 x 10 = 100 ms (10 fps) at 60% game speed, against 200 ms (5 fps) at full speed now;
- LateUpdate and Update gates: Character.LateUpdate 12 ms -> about 5-6 ms, Enemy.Update + Character.Update 6 ms -> about 5 ms (Vita3K's ratios applied to lb21-5-5), so the rest of the frame about 63 ms instead of 70;
- 30 Hz with the cap (0.1 s, 3 steps): the same 100 ms frame at full speed, if 30 Hz proves safe.

60 fps in 5-5 needs more than the crowd's scripts: after these gates the biggest parts are the `update` and `prerender` time outside the game's scripts (20-40 ms each in the spiral, unexplained so far), uGUI (docs/perf.md) and the engine's physics step (about 6 ms a step).

### Gameplay checks

- PC copy, 5-5 at full speed with `-mrb-fixed-idle 4 -mrb-fixed-cache on -mrb-max-steps 3` (and again with `-mrb-idle-sleep on`): the bot beat the Butcher and went on to 6-1; cramps were hit, thrown and killed; no exception, no serialization warning.
- Vita3K, build 25 with the defaults (`work/physics/v3k/b-b25`): the Butcher's life went from 200 to 0 with the settings switching live, the level ended and 6-1 loaded and played; no exception; the screenshots show the cramps standing in their line on the floor during the fight (`shot2.png`).
- Vita3K, test build p2 (`work/physics/mrb-physics-p2.vpk`, the final code; `work/physics/v3k/c-p2`): the defaults, `-mrb-idle-sleep on`, every flag at `game` and the defaults again, switched live: no exception, the Butcher at 22 of 200 (hard) when the run ended. Sleep again kept only 2% of the resting ground boxes asleep (the census: 65-77 of 69-79 rigidbodies awake).
- At 20 fps the PC bot doesn't trigger the boss in 5-5 with any setting (it loops at x 24 both with the defaults and with every flag at `game`): a limit of the bot, not of these changes.
- PC copy, 5-5 with the per-frame gates too (`-mrb-late-idle 4 -mrb-anim-idle 2 -mrb-update-idle 4`, `work/physics/pcruns/p8`, `p10`): the bot beat the Butcher in one run and had him at 4 of 200 when the other ended; no exception; the screenshots show the crowd standing and fighting as before (`work/physics/pc/mrb-shots`).
- Vita3K, p4 (`e-p4`, `f-p4`): no exception; the Butcher beaten in `e-p4`; the cramps stand in their line, shadows under them (`shot*.png`).
- Not checked: `-mrb-fixed-hz` below 50 for tunnelling. At 30 Hz a thrown character (up to 20 units/s) moves 0.67 a step, more than CheckWalls' 0.5 reach, so a thin wall could be crossed; that is why it stays at `game`.

## Console A/B for the perf lead

Any build from build 25 on has the defaults above; `-mrb-idle-sleep` comes with the next build after 25.
ARM 444 / GPU 222 as in docs/perf.md; `-mrb-difficulty 3` keeps the Butcher alive through the switches.
`perf.py report` splits the rows at the `MRB_PHYS live` lines; `grep MRB_PHYS` in the pulled log gives the steps per frame, the game speed and the idle counts per 2 s.

```
# 1. The defaults (cap 3, idle 4, cache on) against the game, then other caps
uv run tools/perf.py run ph1-55-steps --seconds 330 --live "30:perf.txt:-mrb-max-steps game -mrb-fixed-idle game -mrb-fixed-cache game" --live "80:perf.txt:-mrb-max-steps game -mrb-fixed-idle 4 -mrb-fixed-cache on" --live "130:perf.txt:-mrb-max-steps 3" --live "180:perf.txt:-mrb-max-steps 2" --live "230:perf.txt:-mrb-max-steps 5" -- -mrb-level 5-5 -mrb-autoplay -mrb-god -mrb-difficulty 3 -mrb-heartbeat 2 -mrb-phases -mrb-cpu-mhz 444 -mrb-gpu-mhz 222 -mrb-fixed-profile
# 2. The idle rate and the cache alone, at the cap of 3
uv run tools/perf.py run ph2-55-idle --seconds 330 --live "30:perf.txt:-mrb-fixed-idle game -mrb-fixed-cache game" --live "80:perf.txt:-mrb-fixed-idle game -mrb-fixed-cache on" --live "130:perf.txt:-mrb-fixed-idle 4" --live "180:perf.txt:-mrb-fixed-idle 8" --live "230:perf.txt:-mrb-fixed-idle 4 -mrb-idle-sleep on" -- -mrb-level 5-5 -mrb-autoplay -mrb-god -mrb-difficulty 3 -mrb-heartbeat 2 -mrb-phases -mrb-cpu-mhz 444 -mrb-gpu-mhz 222 -mrb-fixed-profile
# 3. The fixed rate and Box2D's iterations (look at the shots for characters crossing walls at 30 and 25 Hz)
uv run tools/perf.py run ph3-55-hz --seconds 330 --live "30:perf.txt:-mrb-fixed-hz game" --live "80:perf.txt:-mrb-fixed-hz 30" --live "130:perf.txt:-mrb-fixed-hz 25" --live "180:perf.txt:-mrb-fixed-hz game -mrb-physics-iter 4,2" --live "230:perf.txt:-mrb-physics-iter game" -- -mrb-level 5-5 -mrb-autoplay -mrb-god -mrb-difficulty 3 -mrb-heartbeat 2 -mrb-phases -mrb-cpu-mhz 444 -mrb-gpu-mhz 222 -mrb-fixed-profile -mrb-shots 20
# 4. The defaults against the game in another crowded level (4-3: fixed 5-9 ms a frame), for regressions
uv run tools/perf.py run ph4-43 --seconds 240 --live "30:perf.txt:-mrb-max-steps game -mrb-fixed-idle game -mrb-fixed-cache game" --live "120:perf.txt:-mrb-max-steps 3 -mrb-fixed-idle 4 -mrb-fixed-cache on" -- -mrb-level 4-3 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-cpu-mhz 444 -mrb-gpu-mhz 222 -mrb-fixed-profile
# 5. The per-frame crowd gates (LateUpdate, Update, Animator): any build whose log has "late=" in its MRB_PHYS settings line (the next integrator build, or work/physics/mrb-physics-p4.vpk retitled back)
uv run tools/perf.py run ph5-55-late --seconds 330 --live "30:perf.txt:-mrb-late-idle game -mrb-update-idle game -mrb-anim-idle game" --live "80:perf.txt:-mrb-late-idle 4 -mrb-update-idle 4" --live "130:perf.txt:-mrb-late-idle 8 -mrb-update-idle 8" --live "180:perf.txt:-mrb-late-idle 4 -mrb-update-idle 4 -mrb-anim-idle 2" --live "230:perf.txt:-mrb-anim-idle game" -- -mrb-level 5-5 -mrb-autoplay -mrb-god -mrb-difficulty 3 -mrb-heartbeat 2 -mrb-phases -mrb-cpu-mhz 444 -mrb-gpu-mhz 222 -mrb-fixed-profile -mrb-shots 20
```

For run 5, read `late`, `anim` and `update` and Character.LateUpdate / Enemy.Update in the report rows, and look at the shots for shadows that don't follow their character.

What to read: fps, frame, fixed and physics per setting; from MRB_PHYS, `steps_per_frame`, `speed` (the price of the cap), `skipped`, `fu` and `busy`.
If the cap's slow-down shows (speed well under 1 in 5-5), `-mrb-max-steps 4` or `5` trades some of the frame rate back.

## Status: paused (2026-11-25 ~09:45, user pause)

Work stopped in the middle of the 30 Hz correctness task (the coordinator's request after the build-28 console A/B: ph3 gave 27.6 fps at 30 Hz and 31.3 at 25 Hz in 5-5, against 17.5 at 50 Hz).
Done, in the tree, compiling (`uv run tools/rewrite.py` exit 0), not yet in any Vita build or test build:
- `-mrb-fixed-hz <hz>|game` now applies only in the scenes of `-mrb-fixed-hz-scenes <a,b,...>|all` (PS Vita defaults: 30 Hz, scenes `5-5`; off the PS Vita: game, all). The rate is set again at each scene load (`MRB_PHYS scene ...: fixed step` line).
- Rewriter pass `ScaleStepDelta`: the game's six per-step uses of the frame's delta (Character.UpdateBoxes: the hit shake's `body_vibration_time` and three pull lerps; Character.CheckFreeze's lerp; Corpse.FixedUpdate's slide friction) go through `PerfPhysicsStep.StepDelta`, scaled by fixed step / 0.02 (exactly 1 at 50 Hz).
- `-mrb-knock-test <s>` (`tools/compat/PerfPhysicsKnock.cs`): knocks an idle AI character every s seconds with the game's `Character.HurtHard` ((12,12) and (20,8) in turn) and logs `MRB_KNOCK` distance, air time, recovery and peak.

Audit findings so far (from the decompiled code):
- Per step and rate-safe (they scale by Time.fixedDeltaTime): Character.FixedUpdate's friction, slash and slide-back decay, wind and suction; Weapon.FixedUpdate; Helicopter (AddForce, damping); Parallax and CameraFollowing lerps (per-second rate nearly equal).
- Per step and rate-dependent: the six reads above (compensated). The game's OnTriggerStay2D damage (Machine, Train, Wave) is gated to once per overlap.
- No Rigidbody2D interpolation on characters (only static floors and walls), and CameraFollowing moves the camera in FixedUpdate: at 30 Hz the picture moves 30 times a second, which shows only above 30 fps; hence the per-scene scope (5-5 runs below 30 fps; its crowd of 32-37 characters is unique: elsewhere at most 9 in the console logs).
- Tunnelling: ejections set the Body's velocity directly, at most 20 units/s for characters and 30 for weapons; CheckWalls' linecast windows (1.0 and 1.5 units) still overlap from step to step at 30 Hz (0.67 and 1.0 units a step).

Not done: the analysis of the two PC knock runs (`work/physics/pcruns/k50-output.txt`, `k30-output.txt`: 99 knocks each at 30 fps, no exception), a Vita3K check of a build with these changes, and the 5-5 fight at 30 Hz end to end; then the write-up and the console A/B list for the per-scene rate.
