# Lighting cost on the PS Vita

The game lights its sprites with `Sprites/Diffuse` (three shader objects of that name, one of them the asset `NegativeShader`) and `Sprites/Pixel-Tint - Diffuse`.
Both are forward surface shaders: a base pass, then one ForwardAdd draw per pixel light on every sprite it reaches, and Unity 5.3 doesn't batch add passes.
The PSP2 build uses the PC's Fantastic quality level (4 pixel lights), and nearly all of the game's point and spot lights are Important, which keeps them per pixel whatever the count (`tools/shaders/light_survey.py`):

- Level 5-2: 31 Important spots and 68 Important points (the `SpotHaut` pairs: one light for every layer but Body, one for Body only).
- Level 7-3: 28 Important spots. 2-2: 14 spots and 15 points. 6-1 and 6-2: 15-16 spots. 8-1: 24 points.
- Level 5-5's boss phase: four Auto spots over the whole room.
- Culling masks matter: every level splits its world light into `World Light` (all but Background) and `World Light - Background` (Background only), and 5-2's point lights come in Body / not-Body pairs.

This page lists the cheaper options, all switchable at run time, with their look and cost, and first a bug fix that every level needs.
On the PS Vita the defaults are the bug fix (`-mrb-light-baked off`), the zero-intensity skip and the one-pass shader (`-mrb-lit onepass`); `-mrb-lit game` gives the game's own passes back.

## The black boss phase: baked Mixed lights at shadow distance 0 (fixed by `-mrb-light-baked off`, the default)

Level 5-5's boss phase drew black (only the HUD) in Vita3K and on the console, while the PC lights it.
In the full game, the spots lit nothing per pixel: `-mrb-lit game` and `tint` were black, `-mrb-lit onepass`, `-mrb-lit vertex` and `-mrb-light-mode vertex` (the same spots as vertex lights) were lit (`work/scratch/bisect55/sheet.png`, instance 35, build 13).

The cause is two settings of the game's data together, reproduced in `TestPerfLights.cs` (scene `PerfBoss55Fantastic`, `work/lighttest/shots/run16/`):

- Every light in the game is Mixed (`m_Lightmapping: 1`, 457 of the 465 in the scenes), and each scene's `LightingData.asset` lists all its lights in `m_Lights` (baked), with no lightmaps. Unity marks such lights `Light.alreadyLightmapped`.
- The PSP2 build runs the game's Fantastic quality level, whose shadow distance is 0.

On the PS Vita player, a Mixed light marked lightmapped then gives no per-pixel light (its add passes draw nothing), while the vertex-light paths still use it.
In the repro, with the boss lights Mixed and the Fantastic values:

- marked lightmapped at shadow distance 0: black (`game`); `onepass` lit, as in the full game;
- marked lightmapped at shadow distance 150: lit;
- not marked lightmapped: lit.

The directional world lights still lit the level starts, so the loss showed only where point and spot lights do the lighting: Level 5-5's boss phase goes black, and every other level loses its point and spot pools.
The PC player keeps them, so this is the PS Vita player's handling of Mixed lights.

The fix is `-mrb-light-baked off` (PerfLights, default on the PS Vita): every light's `alreadyLightmapped` set to false at each scene load and within a second for new lights.
The scenes have no lightmaps, so nothing gets lit twice.
`-mrb-light-baked game` keeps Unity's flag (to compare); `on` sets it everywhere.
`-mrb-shadow-distance <d>` (QualitySettings.shadowDistance) was the other way to fix it in the repro; it is a test switch only.
A pipeline alternative would be a shadow distance above 0 for the PS Vita's quality level (`quality_overlay`), but the run-time flag changes nothing else.

`tools/compat/DiagLights.cs` holds the probes used to find it, all switchable through `lights.txt` like PerfLights: `-mrb-light-probe <s>` (`MRB_LPROBE` lines: the main camera, quality, every enabled light with `lightmapped=`, the 12 largest visible renderers), `-mrb-light-clone on` (fresh copies of the selected lights), `-mrb-light-cookie white|none`, `-mrb-renderer-reset on`, `-mrb-camera-reset on`.
Things ruled out in the repro first: the zero-intensity directional lights, the default spot cookie (the exported scenes point `m_SpotCookie` at `{fileID: 10001, guid: 0000000000000000e000000000000000}`, `unity_builtin_extra`, where 5.3.6p5 has no object 10001; its Soft cookie is 10001 in `unity default resources`; but with no cookie the spot still lights), the letterboxed camera rect (height 540/544), BlinkingLight's per-frame writes, and the dump's light positions.

## Switching

`tools/compat/PerfLights.cs` (MrbCompat) reads its flags from `ux0:data/MRB/args.txt` at start, and from `ux0:data/MRB/lights.txt`, which it reads again every 2 s.
The flags in `lights.txt` win over `args.txt`, and deleting the file goes back to `args.txt`.
So a setting can be changed while the game runs, with no restart: write the file over FTP or with `vita.py`.
Checked in Vita3K: game, onepass, vertex, tint, then the file deleted, each change showing within 2 s (`work/lighttest/shots/compare/live-switch.png`).
Each change and each scene start logs one line: `MRB_LIGHTS <why> scene=... lit=... pixel_lights=... light_mode=... min=... baked=... pixelLightCount=... shadowDistance=... lit_shaders=... lights=... (spot, directional, point; important, vertex, lightmapped) changed=...`.
Off the PS Vita PerfLights does nothing.

| Flag | What it does |
| --- | --- |
| `-mrb-lit game` | The game's passes. |
| `-mrb-lit tint` | Pixel-Tint with a cheaper colour replacement, same passes and look. `Sprites/Diffuse` stays the game's. |
| `-mrb-lit onepass` | One draw per sprite, no add passes; see below. Default on the PS Vita. |
| `-mrb-lit vertex` | The same pass with every light per vertex. |
| `-mrb-lit list`, `list8` | One pass with the point and spot lights chosen by MrbCompat per sprite, 4 or 8 per pixel; for rooms of many lights. See "Rooms with many lights". |
| `-mrb-light-tiles <units>` | With `list`/`list8`: lit sprites larger than this are drawn as tiles of at most this size, each with its own lights. Default 0 (off); 6 to try. |
| `-mrb-list-update lazy\|lazy-full\|game` | With `list`/`list8`: when a sprite's list is ranked and written again. `lazy` (default) and `lazy-full`: see "Cheaper lists"; `game`: the first version. |
| `-mrb-list-skip on\|game` | With `list`/`list8`: `on` (default) lays each list out by kind and place, and the shader skips a group of 4 lights where none reaches the pixel and the cone for a group of point lights; `game`: rank order, the full math everywhere. |
| `-mrb-list-values-hz <hz>` | `lazy`: how often a light's new colour, intensity or range is passed on (15, as before; 0 every frame). |
| `-mrb-list-verify on` | `lazy`: every visible sprite's list checked each frame against a ranking from scratch; counts in `MRB_LIGHTS list stats` (a test switch: it costs a full ranking). |
| `-mrb-list-slice <n>` | `lazy`: a sprite whose list changes only because lights moved is updated on every n-th frame, round robin (1, the default: every frame). Moving pools lag by up to n - 1 frames. |
| `-mrb-list-refresh <s>` | How often the scene is searched for new lit sprites (1 s; the search takes 7.5-8.5 ms on the console). |
| `-mrb-list-min <score>`, `-mrb-list-rel <fraction>` | Experiments, off by default: a floor on a light's score, and lights after the 4th only above this fraction of the first's score. |
| `-mrb-light-alt <s> -mrb-light-alt-b <flag,value,...>` | In a level, every s seconds between the settings in force and these flags added (commas for spaces), logging `MRB_LIGHTS alt a\|b`: an A/B over the same stretch of a level. Several variants separated by `\|` go a, b1, a, b2, ... `tools/perf_alt.py` groups the heartbeats. |
| `-mrb-light-ab <s> -mrb-light-ab-b <flag,value,...>` | Every s seconds in a level, time stopped (`Time.timeScale` 0) and two screenshots of the same moment, `ab-<n>-a-<scene>.png` with the settings in force and `ab-<n>-b-...` with these flags added. Several variants separated by `\|` give one shot each (`-b1-`, `-b2-`). `-mrb-light-ab-hold <s>` holds each state s seconds and logs `MRB_LIGHTS ab hold`, for Vita3K's own screenshots (its game-side shots are black). |
| `-mrb-scene-lit <scene=mode,...>` | Another `-mrb-lit` in scenes whose name contains `scene`. Default on the PS Vita `5-2=list,7-3=list8,8-1=list8` (5-2 on the 4 strongest lights since 2026-11-28, the owner's choice; `list8` before); `-` for none. It wins over `-mrb-lit`, so `-mrb-lit game -mrb-scene-lit -` is the game's look everywhere. |
| `-mrb-pixel-lights <n>` | `QualitySettings.pixelLightCount`. |
| `-mrb-light-mode game\|auto\|vertex\|pixel` | Point and spot lights' render mode: `auto` turns Important into Auto, `vertex` forces vertex lighting. |
| `-mrb-light-scenes <a,b>` | Only in scenes whose name contains one of these (`5-2`, `Survival`). |
| `-mrb-light-names <a,b>` | Only lights whose name contains one of these (`Spotlight`, `SpotHaut`). |
| `-mrb-light-types spot\|point\|spot,point` | Only these types (default both). |
| `-mrb-light-cull <layer,...>` | Takes these layers (names or numbers, `Background`) out of every point and spot light's culling mask, with the same filters. |
| `-mrb-light-min <i>` | A light whose intensity (times its brightest colour channel) is below i gets culling mask 0 until it rises again. Default 0.001 on the PS Vita, which only catches lights faded to nothing; `0` turns it off. |
| `-mrb-light-baked off\|game\|on` | `Light.alreadyLightmapped` on every light. Default `off` on the PS Vita: the fix above. |
| `-mrb-shadow-distance <d>` | `QualitySettings.shadowDistance` (test switch). |
| `-mrb-light-probe <s>` and the other DiagLights switches | Probes and experiments (above). |

PerfLights picks the shader option through `Shader.maximumLOD` on every loaded lit sprite shader (at each scene load and every second while an option other than `game` is on), and `vertex` sets the global keyword `MRB_LIT_PIXEL0`.
It changes lights (render mode, culling mask) only at run time and puts the originals back when the settings change.
New lights (spawned, activated) get the settings within a second.

## The options

### 1. Fewer pixel lights, render modes, culling masks (`-mrb-pixel-lights`, `-mrb-light-mode`, `-mrb-light-cull`)

The pixel light count alone does little here, because Important lights ignore it.
`-mrb-light-mode auto -mrb-pixel-lights 1` (Important to Auto, one pixel light) leaves one add pass at most, and the other lights become Unity 5.3's forward vertex lights: per corner, as points (`Shade4PointLights` has no spot cone), so a spot over a large sprite becomes a corner gradient and lights the whole sprite.
In the repro scenes that washes 5-2 and 5-5 out (screenshots below).
`-mrb-light-cull Background` keeps point and spot lights off the Background layer: the large far sprites lose their add passes and the spots' pools on them.

### 2. One pass (`-mrb-lit onepass`, `-mrb-lit vertex`)

`tools/shaders/vita/MrbLit.cginc`, added by `tools/shaders/vita_lit.py` as a SubShader at LOD 200.
Its single pass is a LightMode `Vertex` pass.
Forward rendering draws a shader without forward passes with that pass, once, and gives it up to 8 of the object's lights in Unity's own per-object choice: range, culling masks and Important lights are respected, most important first, spots with their direction and angle (`unity_LightPosition`, `unity_LightAtten`, `unity_SpotDirection`, `unity_LightColor`, `unity_VertexLightParams.x`).
Unity 5.3's forward base pass gives its vertex lights no spot direction; the Vertex pass does.

- Of the first four lights, point and spot lights are evaluated per pixel; the rest, and every directional light (exact per vertex on a flat sprite), per vertex.
- Each light follows Unity's per-pixel forward lights: the attenuation texture's curve `1/(1 + 25 d²/r²)` faded to 0 between 0.8 r and r, Lambert N.L, and a fit to Unity's default spot cookie (`Soft` in `unity default resources`: 1 out to tan-space radius 0.65, 0 at the edge), within 0.05 for 20-120 degree spots.
  A numpy model of the shader's math against Unity's spot over the 5-5 boss geometry agrees to 0.1% in mean brightness (`work/scratch/sim_onepass.py`).
- Pixel-Tint's colour replacement runs once per pixel, its four colours tested at once (one per vector lane), with the game's order and match rule.
- `NegativeShader`'s albedo (1 - texture × tint) is kept.
- The game's pixel snap (object-space, Direct3D 9 half-pixel offset) is kept.
- Ambient is `UNITY_LIGHTMODEL_AMBIENT`; the scenes use flat ambient.

The per-pixel part is written for the Vita's USSE, as psp2cgc compiles it: float math runs a lane at a time but half math four lanes at once, and psp2cgc doesn't move conditional uniform work into the once-per-draw secondary program.
So the vertex shader prepares each light in one lane of half4 varyings: the vector to the light in a frame around the normal, scaled by 5/range (its squared length is then what the distance curve takes), the spot axis's dot product with it scaled into the cone's units, and the cone's offset.
All are linear in position over a flat sprite, so interpolation is exact.
The pixel shader does only 4-wide half math on them, and skips it when the sprite's first four lights have no point or spot light (the same answer for the whole draw).

`-mrb-lit vertex` is the same pass with every light per vertex: cheapest, but a spot over a large sprite becomes a corner gradient.

**Limits.**

- Only lights 0-3 in Unity's order can be per pixel; a directional light among them still takes its slot.
  Where a sprite has more than four strong lights (the 5-2-like scene), lights 4-7 are per vertex and the picture is darker than the game's, which keeps every Important light per pixel.
- Lights past 8 per object go nowhere (the game's forward path puts them in SH or vertex lights).

**A Vita3K limit.**
A variant that moved the four most important *point and spot* lights into the lanes, skipping directional ones and passing the colours as three more varyings (10 TEXCOORDs and a COLOR), rendered wrong in Vita3K: the skip flag in a varying's w was lost, sprites vanished and cones came out with hard straight edges.
The same math in numpy was right, and the 7-TEXCOORD version renders right, so Vita3K drops or mixes varyings past seven TEXCOORDs.
That variant is kept in `work/scratch/MrbLit.compacted.cginc` (with the skip flag removed and a float lane counter) as a console-only experiment: it would light 5-2-like scenes closer to the game, at the same pixel cost (37 cycles), if the console draws it right.
To try it, put it in place of `tools/shaders/vita/MrbLit.cginc`, rerun `translate.py`, and compare on the console.

### 3. Pixel-Tint's colour replacement (`-mrb-lit tint`)

The replacement can't leave the add passes in a multi-pass shader: each add pass adds light × albedo, and the replaced albedo is nowhere else (no render targets beside the frame, and the frame holds the composite, not the albedo).
The one-pass shader does it once.
For the multi-pass look, `tools/shaders/vita/TintSurface.cginc` (SubShader at LOD 250, Pixel-Tint only) is the same shader as a Unity 5.3 surface shader with the replacement vectorized: the game's passes and look, cheaper passes.

### 4. Zero-intensity lights (`-mrb-light-min`, on by default)

A light faded to 0 still takes a pixel light's slot, and an add pass on every sprite it reaches, or the base pass's main-light place.
Level 5-5's boss phase keeps `WorldLight` (Important) and `World Light - Background` at 0.00, and `BackgroundEnd` at 0.04.
With the default 0.001 those at 0 light nothing until they rise again; the picture doesn't change (`boss55-lightmin.png`).

## Cost

Estimated cycles per pixel from `psp2shaderperf` on the compiled programs (`tools/shaders/vita_perf.py` compiles `MrbLit.cginc` with the SDK's psp2cgc in seconds; `tools/shaders/gxp_cost.py` reads the programs of a Unity build):

| Pass | Sprites/Diffuse | Pixel-Tint |
| --- | --- | --- |
| game: base pass | 11 | 57 |
| game: add pass, point / spot | 21 / 32 | 71 / 81 |
| game: under 4 spots | 139, 5 draws | 381, 5 draws |
| tint: base pass | (game) | 38 |
| tint: add pass, point / spot | (game) | 33 / 42 |
| tint: under 4 spots | (game) | 206, 5 draws |
| onepass: up to 4 point or spot lights | 39, 1 draw | 56, 1 draw |
| onepass: no point or spot light among the first 4 | about 5 | about 22 |
| vertex | 3 | 20 |

Each texture read is one per pass: the game's spot add passes read 3 textures (the sprite, the cookie, the attenuation), the one pass reads only the sprite.
The one-pass vertex program is 227 cycles (the vertex-only variant 106), for 4 vertices per sprite.
Every add pass also blends over the frame again, and the game draws 1 + (pixel lights) draws per lit sprite: in the 5-5 boss repro about 5 draws per sprite, against 1 with `onepass` or `vertex`.

Vita3K frame rates (software rendering on a loaded host; relative only, and Vita3K's cost model is not the GPU's):

| Scene | game | tint | onepass | vertex | auto, 1 pixel light |
| --- | --- | --- | --- | --- | --- |
| 5-5 boss | 13.9 | 13.4 | 21.3 | 28.0 | 22.6 |
| 5-5 boss + 300 sprites | 2.7 | 2.0 | 3.9 | 8.7 | 6.1 |
| 5-5, the dump's light positions | 19.3 | 18.1 | 25.6 | 34.0 | 25.1 |
| 5-2-like spots | 3.3 | 3.0 | 17.7 | 30.6 | 12.5 |
| 1-3-like points | 3.2 | 3.5 | 9.8 | 25.4 | 6.5 |

## Screenshots

`work/lighttest/shots/compare/` (Vita3K instance 32, title MRBS00001), each grid: game, tint, onepass on top; vertex, `-mrb-light-mode auto -mrb-pixel-lights 1`, `-mrb-light-cull Background` below.
The test project has no layer named Background, so its last cell equals the game's; in the game, layer 18 is Background.

- `boss55.png`: Level 5-5's boss lights (four Auto spots 14 units up, 84-100 degrees, the 0 / 0 / 0.04 directional lights, black ambient). onepass matches the game; vertex loses the pool; auto lights the whole wall.
- `boss55-floor.png`: the same lights where the Vita dump puts them, (10, 14, -1), over sprites 15-18 units below (N.L about 0.05). All lit.
- `boss55-stress.png`: the boss scene with 300 more sprites.
- `spots52.png`: Level 5-2-like Important spots and SpotHaut pairs. onepass is darker where a sprite has more than four lights; auto washes it out.
- `points13.png`: Level 1-3-like Important points. onepass matches the game.
- `boss55-lightmin.png`: `-mrb-light-min 0` against the default: the same picture.
- `live-switch.png`: switching through `lights.txt` while the player runs.

All shots of the run: `work/lighttest/shots/run9/` (`labels.png` lists the option in each).

## Level 5-5's boss lights in isolation (before the cause was found)

With Realtime lights (the editor's default) the repro never went black; see the top of this page for the cause.
The repro (`TestPerfLights.cs`: Boss55, Boss55Floor) has the dump's lights: Important `WorldLight` at 0, `World Light - Background` at 0 and `BackgroundEnd` at 0.04 for Background only, four Auto spots at 5-8, flat black ambient, 4 pixel lights.
On the PSP2 player in Vita3K it is lit, at the original spot position and at the dump's, with and without the zero lights skipped.
So the zero lights taking the main-light slot, the default spot cookie and attenuation textures, and precision at N.L ≈ 0.05 don't make it black there.
BrightnessContrastGamma is on from the menu onwards, so it isn't specific to the boss phase either.

## Rooms with many lights: `list`, `list8` and tiles

onepass takes Unity's own per-object light choice: a Vertex pass gets at most 8 lights per object, ranked from the object's centre.
In Level 5-2 that isn't enough.
A probe of the room (`-mrb-light-probe`, the installed build, `work/scratch/probe52/log.txt`, counted by `work/scratch/count_lights.py`) gives the lights that reach each large sprite:

| Sprite | Size (units) | Point and spot lights reaching it |
| --- | --- | --- |
| Level4_Nightclub3 (background) | 19.2 x 10.8 | 24 (10 spots, 14 points) |
| Level4_Nightclub4 (background) | 19.2 x 10.8 | 16 |
| SubEmitter (floor) | 14.8 x 3.2 | 24 |
| Back, Front (pillars) | 4.0 x 10.8 | 14 each |
| characters (Body) | 2-4 | 10-13 |

The lights at the sides of a screen-wide wall lose to those near its centre, and with 8 Important point lights around a sprite even the directional world light drops out of Unity's 8 (onepass's 5-2 repro is darker than the game's even where no pool is).
So the left half of 5-2 went dark.

`-mrb-lit list` / `list8` (MrbCompat `PerfLightList.cs`, shader variants `MRB_LIT_LIST`/`MRB_LIT_LIST8`) choose the lights in MrbCompat instead:

- Every frame, for each visible lit sprite, each point and spot light is scored by what it gives at the sprite's bounds: the distance curve at the bounds' nearest point, times the spot cone at the best of that point, the bounds' centre and where the spot's axis meets the sprite's plane, times its intensity, if its culling mask has the sprite's layer.
  The best 4 (`list`) or 8 (`list8`) go into the sprite's MaterialPropertyBlock, already laid out one light per lane in view space with the cone and distance constants worked out, so the pixel shader reads them as they are.
  The two brightest directional lights for the sprite's layer go in too (evaluated per vertex); Unity's own lights give only the ambient.
- What it costs on the CPU (the ranking, sprites x lights, and the property block writes) happens only when needed (this is the first version, `-mrb-list-update game`; the default since 2026-11-27 is `lazy`, see "Cheaper lists" below): positions are world space relative to an origin written with the list (the sprite's position then), so the camera's moves change nothing; a sprite is ranked again when it moved, when a light moved, turned or came and went, and every 0.25 s otherwise; between rankings, a sprite whose chosen lights changed colour, intensity or range gets the new values at most 15 times a second, and a ranking that picks the same unchanged lights writes nothing.
  `MRB_LIGHTS list stats: N sprites, M lights, ranked R/s, written W/s, last frame T ms` every 10 s shows it (the repro with a swaying camera: 22 sprites, ranked 83/s, written 0/s, 0.3-0.6 ms in Vita3K).
  Until build 28 the lists were in view space, so every camera move (scrolling, shake) rewrote every sprite every frame, and a flickering light (Level 2-2's eight fires: `BlinkingLight` with a random intensity and range every frame) re-ranked all of them every frame.
- `-mrb-light-tiles 6` (off by default, see below): a lit sprite larger than 6 units is drawn as tiles of at most 6 units (`PerfSpriteTiles.cs`: children made with `Sprite.Create` over sub-rectangles of the same texture, so every texel lands where it did; the sprite itself stops drawing).
  Each tile gets its own list, so each part of a wall gets the lights near it.
  The tiles follow the sprite's colour, material and sorting every frame; animated (Animator), flipped, tightly packed and rotated sprites aren't tiled, and a sprite that changes (another sprite, a flip) goes back to drawing itself.
  A screen-wide background becomes 4 x 2 tiles: 7 more draws each.

Cost per pixel (psp2shaderperf; with Pixel-Tint's colour replacement in brackets):

| Mode | Fragment | Vertex |
| --- | --- | --- |
| onepass, 4 lights | 39 (56) | 227 |
| list, 4 lights | 51 (68); with `-mrb-list-skip on` 57 at most, see "Cheaper lists" | 133 |
| list8, 8 lights | 97 (114); with `-mrb-list-skip on` 108 at most, about 80 for two groups of point lights, about 38 where neither group reaches the pixel | 133 |
| game, under 4 spots | 139 (381), 5 draws | |
| game in 5-2 (10-24 lights per sprite) | 11 + 32 per light, one draw per light | |

On the CPU, `list`/`list8` score every light against every visible lit sprite (or tile) whose bounds or lights changed, and write its property block: in 5-2, about 100 sprites and tiles against 92 lights, mostly skipped while nothing moves.
The console has to tell what that costs; `MRB_PHASES` shows it in `late` (PerfLights.LateUpdate).
A variant `onepass8` (lights 4-7 per pixel from Unity's uniforms) cost 149 cycles, because psp2cgc gathers the uniforms per pixel; it was dropped.
(The vertex program is 133 cycles in `vita_perf.py`, before and after the 2026-11-27 changes; the 29 here earlier was stale. It runs for 4 vertices a sprite.)

### Cheaper lists (2026-11-27, console .151)

Why `list8` was slow in 5-2: its 24 spots (`RotatingSpot`, moved along a curve every frame) changed the single sum over every light's position that the first version compared, so every visible lit sprite was ranked and its property block rewritten every frame (`ranked` equal to `written`, 500-900/s).
Under IL2CPP on the console each ranking was some 2.5 us a light, and each write some 75 us.

What changed, each with its flag (`game` gives the first version back):

- **`-mrb-list-update lazy`** (default). Each light is a record compared with its last frame on its own: geometry (position, direction, cone, mask) and values (colour, intensity, range).
  - A sprite is ranked from scratch when it moved (its bounds), changed layer, came back into view, or the set of lights changed.
  - It is ranked again over the lights that reached it at its last ranking, plus those that changed since, when a light that changed this frame reaches it now or is one of its lights. A light that doesn't reach it scored at most the floor then and hasn't changed, so the result is the full ranking's, in the same order.
  - A light whose values alone changed counts at most `-mrb-list-values-hz` times a second (15, as before).
  - A write sets only the values that differ from the last one, and nothing when none does.
  - The scoring and the lanes are plain float arithmetic. IL2CPP calls each Vector3, Vector4 and Mathf operation as a method.
  - Every sprite that isn't a target yet is looked at again at each refresh (1 s), as before. The game swaps materials on its sprites (Character, Enemy, Weapon and ShadowMaker set flash and berserk materials), so a sprite unlit now may be lit later. (A version that rechecked unlit sprites a fifth at a time let such a sprite wait up to 5 s for its list.)
  - `lazy-full` ranks over every light instead of the reach lists, to compare.
- **`-mrb-list-skip on`** (default; shader and CPU).
  - Each list is laid out by kind and place: spots first, then along x or y, whichever the lights spread over more. So the first group of 4 holds the spots and one side, and the second the rest.
  - Empty lanes sit 200 units away.
  - `MrbLit.cginc` skips a group where none of its 4 distance fades is above 0 at the pixel. Those lights add exactly 0 there, since the fade multiplies everything they give.
  - A group without a spot skips the cone math (`_MrbSpots`). The cone is 1 for point lights.
  - The diffuse term is now `max(N.L, 0)` instead of `saturate`: a cosine can't pass 1 but by rounding.
  - `game` keeps rank order and evaluates everything (`_MrbReachFloor` -60000, `_MrbSpots` 1, 1).

The lists are the same: `-mrb-list-verify on` ranked every visible sprite from scratch each frame and compared. 0 lists differed and 0 values differed, over 28 000 checks in 5-2 (build 5c80c7c, `l8a-52`), and over 111 657 with the reach lists and float scoring (build 0a4f8dc, `l8s1-52same`, `-mrb-list-values-hz 0`).
And the picture is the same: `-mrb-light-ab` screenshots of the same frozen moment, new against the first version (`-mrb-list-update game -mrb-list-skip game`), differ by at most 1/255 in 10 pairs in 5-2 (`docs/img/list8/52-new-vs-old.jpg`).

**Console, build 0a4f8dc** (`mrb-vita-20261127-1427-c35c33ac.vpk`, ARM 444 / GPU 222, the bot, uncapped). `-mrb-light-alt 6` switched between the two settings every 6 s over the whole level, so both see the same stretches. fps is the median (p10) of the 2-s beats, missed is 1 - mean fps / 60, and the phases are medians in ms:

| Level | Setting | fps | missed | frame | late | prerender |
| --- | --- | --: | --: | --: | --: | --: |
| 8-1 (`l8g-81alt`) | new (lazy, skip) | **57.0** (46.5) | 11% | 17.6 | 2.94 | 4.23 |
| 8-1 | first version (`-mrb-list-update game -mrb-list-skip game`) | 46.0 (36.5) | 26% | 21.8 | 3.48 | 6.80 |
| 8-1 (`l8h-81one`) | new | 52.6 (43.9) | 15% | 19.0 | 3.24 | 4.36 |
| 8-1 | onepass | 51.8 (40.1) | 13% | 19.3 | 2.19 | 5.76 |
| 5-2 (`l8e-52alt`) | new | 33.5 (29.7) | 37% | 29.9 | 6.08 | 6.52 |
| 5-2 | first version | 33.4 (30.0) | 40% | 30.0 | 6.38 | 8.05 |
| 5-2 (`l8f-52one`) | new | 33.7 (29.2) | 35% | 29.7 | 5.85 | 5.60 |
| 5-2 | onepass | 57.4 (49.1) | 7% | 17.4 | 2.15 | 2.95 |
| 5-2 (`l8i-52list`) | new | 32.5 (29.9) | 35% | 30.8 | 6.23 | 5.60 |
| 5-2 | `list` (4 lights) | 47.2 (39.4) | 19% | 21.2 | 5.62 | 2.33 |

- **8-1** gains 11 fps, the median over neighbouring windows. onepass gives the same picture there: 11 same-moment pairs differ by at most 2/255, but for one where an enemy's animation frame moved between the two shots (`l8s2-81one`, `docs/img/list8/81-list8-vs-onepass.jpg`). Most of it is GPU: its 24 point lights skip the cone, and groups beyond reach are skipped. `list8` now costs what onepass does there (+1.9 fps for onepass over neighbouring windows, within the noise), so 8-1 keeps `list8` and its look.
- **5-2** saves 1.5 ms of GPU wait and 0.3 ms of `late`, but past its light opening the frame is about 30 ms either way. With vsync that is 2 vsyncs, and the gain doesn't show. The 45 fps of the 2026-11-27 sweep was its first 75 s.
  - Two cheaper settings, both a visible change, so neither is a default; `-mrb-scene-lit 5-2=<mode>,7-3=list8,8-1=list8` picks one.
    - onepass runs 57 fps there (+19 over neighbouring windows). It is much darker: in 13 same-moment pairs (`l8s4-52one`) the mean brightness falls from about 42 to 31 out of 255 in the room's lit stretches, and two thirds of the pixels change by more than 8/255 (`docs/img/list8/52-list8-vs-onepass.jpg`; "What onepass changes, level by level" above).
    - `list` (4 lights) runs 47 fps (+8 over neighbouring windows): the GPU wait goes, the CPU cost stays. It is dimmer between the pools: 1-3 levels darker on average, 8-18% of the pixels off by more than 8/255 in most pairs (`l8s3-52list`, `docs/img/list8/52-list8-vs-list.jpg`).
  - What keeps `list8` at 30 ms: every sprite that a moving spot reaches is ranked and written again every frame (700-800 a second). Ranking, writing and reading the 94 lights are each about 0.8 ms, and the per-sprite checks about 1 ms more. The GPU's 8 lights per pixel cost about 2.7 ms over onepass.
  - Getting there with the same look would need the moving spots' data out of the per-sprite blocks, for example in a per-frame table that the vertex program reads. Not done here.
- **Cheaper options with a different look** (2026-11-28, build 05af2ed, `mrb-vita-20261128-0005-282f15f0.vpk`). `-mrb-light-alt 6 -mrb-light-alt-b "v1|v2|v3"` went a, v1, a, v2, ... over the whole level; the last column is the median over neighbouring windows against list8:

  | Level | Setting | fps (p10) | missed | late | prerender | against list8 |
  | --- | --- | --: | --: | --: | --: | --: |
  | 5-2 (`l8v-52var`) | list8 (default) | 40.0 (29.5) | 32% | 5.04 | 5.66 | |
  | 5-2 | `list` (strongest 4) | 51.2 (35.3) | 16% | 4.89 | 2.03 | +10.8 |
  | 5-2 | `list` + `-mrb-list-slice 3` | 52.7 (40.9) | 15% | 3.99 | 2.43 | +10.8 |
  | 5-2 | list8 + `-mrb-list-slice 3` | 41.0 (29.5) | 27% | 3.98 | 5.93 | +0.9 |
  | 8-1 (`l8v-81var`) | list8 (default) | 54.8 (48.3) | 12% | 3.18 | 4.26 | |
  | 8-1 | `list` | 58.4 (46.3) | 8% | 3.11 | 4.15 | +2.6 |
  | 8-1 | `list` + slice 3 | 55.0 (50.4) | 8% | 3.31 | 3.89 | +1.9 |
  | 8-1 | list8 + slice 3 | 54.4 (47.4) | 10% | 3.00 | 4.54 | -0.8 |

  - 5-2 is limited by the pixels: slice takes 1 ms of `late` and no fps. The fps is in the number of lights per pixel.
  - `list` drops the room's floor pools and the neon's glow on the wall. In Vita3K's same-moment shots (instance 37, `docs/img/list8/52-list8-vs-list-vita3k.jpg`) 32% of the pixels change by more than 8/255. On the console 8-18% do (`52-list8-vs-list.jpg`). That is a clear change, so `list` isn't a default.
  - Dropping weak lights 5-8 (`-mrb-list-rel 0.1`, `0.25`, `-mrb-list-min 0.05`) changed nothing visible and almost no lists in 5-2: there, lights 5-8 are rarely weak. That first check ran with a bug: lazy didn't rank again when those flags changed. Repeated with the fix (build 46500a0; `-mrb-list-rel 0.25`, `0.5`, `-mrb-list-min 0.05`, `0.2`), at most 0.1% of the pixels changed in 12 pairs each, and `-mrb-list-verify` found 0 differences in 251 954 checks across the switches.
  - Tiles (`-mrb-light-tiles 6` or `4`, which give each part of a wall its own 4) render wrong in Vita3K: the chandelier and the neon sign blow out, with list8 as well. Left off.
  - In 8-1 every option is within the noise.
  - **The owner chose `list` for 5-2** (2026-11-28): `-mrb-scene-lit 5-2=list,7-3=list8,8-1=list8` is the default. It runs 51-53 fps against 40 with `list8` in the same stretches, and 49.8 (p10 37.4, 16% missed) over 170 s of the level on another run of the bot (`l8fin-sweep`). Before (list8) and after (`list`) at the same moment: `docs/img/list8/52-list8-vs-list.jpg`. 7-3 and 8-1 stay on `list8`. onepass (about +19 fps, much darker) stays an option.
- **The sprite scan.** `FindObjectsOfType<SpriteRenderer>` takes 7.5-8.5 ms once a second in both levels and both versions (`refresh max ... (find ...)` in the stats line): one long frame a second. Done 2026-11-28: `-mrb-list-find hooks` (the default) keeps a registry of the scene's sprites, fed by the rewriter's hooks on the game's `Instantiate` and `AddComponent`, with the same lists (docs/perf.md, "Searches of the scene").

**Look** (Vita3K, the repro's 5-2-like room: a screen-wide wall with 10 Important point-light pairs and 5 spots; `work/lighttest/shots/compare/list-spots52.png`: game, onepass / list8, list, all with tiles 6):

- `list8` with tiles: close to the game: the row of pools along the wall, the spots' washes, the lower wall and the characters lit as in the game.
- `list` with tiles: the same pools, dimmer between them (4 lights per tile).
- onepass: the pools mostly gone and the wall dark (Unity's 8 per object, and the directional light pushed out).
- Without the directional lights in the list (`list-spots52-before-directionals.png`), the lower wall was dark as in onepass.
- In the points (1-3-like) and 5-5 boss scenes, `list` and `list8` look like the game (`list-points13.png`).

The levels with the most point and spot lights (from the export, `light_survey.py`), the candidates for `-mrb-scene-lit`:

| Level | Point and spot lights (Important) |
| --- | --- |
| 5-2 | 99 (99) |
| 7-3 | 33 (32) |
| 2-2 | 29 (29) |
| 8-1 | 24 (24) |
| 6-2 | 18 (18) |
| 6-1 | 15 (15) |
| 2-3, 1-3 | 13 (13) |
| Survival 2 | 9 (9) |
| others | 7 or fewer |

The PS Vita default `-mrb-scene-lit` gives `list8` to 7-3 and 8-1 and `list` (the 4 strongest) to 5-2 (`list8` there until 2026-11-28, see "Cheaper lists"); 6-2 and 6-1 are the next to look at.

**Level 2-2** was in the list until build 28 and was the slowest scene of the console's long run (12.5 fps over 60 s, against 38.5 for 5-2 and 40.6 for 8-1 with `list8` in the same sweep).
Three causes, found offline and in Vita3K:

- The lights don't need the list there: a probe of the room gives at most 9 point and spot lights per sprite (the backgrounds 2-9, the cell bars 1-5), which onepass's 8 per object nearly covers, and onepass looks like the game there (`work/lighttest/shots/compare/real22-game-onepass-list-list8.png`: game, onepass / list, list8, the same spot in Vita3K).
  So 2-2 is out of the default scene list: onepass.
- The list's CPU cost was at its worst there: 89 lit sprites (5-2 has 45) and eight fire lights that flicker every frame (`BlinkingLight`, `time_off` 999 s: a random intensity 4-6 and range 6-8 each frame), so every sprite was ranked and rewritten every frame, besides the camera's moves. Fixed for all levels (above).
- The Berserk camera effects: the bot goes berserk often in this crowded riot, and `CameraZoom.ActiveBerserk` turns on GlitchEffect, ColorCorrectionRamp and LensDistortionBlur on the main camera (three full-screen passes, and a depth texture; `MRB_GPU ... fx=Main_Camera:GlitchEffect+ColorCorrectionRamp+LensDistortionBlur; depth=1 passes=3` in Vita3K), as the console's shots at 1:03, 1:19 and 1:26 show (`console22-b28-berserk.png`). That isn't lighting: it is the GPU agent's area (docs/gpu.md), and it costs a human player the same.

Console A/B for 2-2 (each without and with the bot's Berserk; `-mrb-disable-fx` keeps the three effects off, to separate their cost):

```
uv run tools/perf.py run l22-game     --seconds 150 -- -mrb-level 2-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-gpu-probe 10 -mrb-shots 20 -mrb-scene-lit - -mrb-lit game
uv run tools/perf.py run l22-onepass  --seconds 150 -- -mrb-level 2-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-gpu-probe 10 -mrb-shots 20 -mrb-scene-lit - -mrb-lit onepass
uv run tools/perf.py run l22-list     --seconds 150 -- -mrb-level 2-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-gpu-probe 10 -mrb-shots 20 -mrb-scene-lit - -mrb-lit list
uv run tools/perf.py run l22-list8    --seconds 150 -- -mrb-level 2-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-gpu-probe 10 -mrb-shots 20 -mrb-scene-lit - -mrb-lit list8
uv run tools/perf.py run l22-onepass-nofx --seconds 150 -- -mrb-level 2-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-gpu-probe 10 -mrb-shots 20 -mrb-scene-lit - -mrb-lit onepass -mrb-disable-fx GlitchEffect,ColorCorrectionRamp,LensDistortionBlur
uv run tools/perf.py report l22-game     # and the others
```

`-mrb-light-tiles` is 0 by default from build 26 on; the list runs log `MRB_LIGHTS list stats` every 10 s (with the next build).

**In the full game (build 25, Vita3K)** two bugs showed, both fixed for the next build:

- The scene override never applied: the game loads a level additively under its Loading scene and merges the two (`GameLoader.LoadNewScene`: `LoadSceneAsync(..., Additive)`, `MergeScenes`), which sends no `OnLevelWasLoaded`, so PerfLights stayed on the Loading scene's mode (`scene=Loading ... scene_mode=onepass`, no line for the level).
  PerfLights now polls the loaded scenes' names every 0.5 s and applies the settings again when they change; the `MRB_LIGHTS scene scene=Level 5-2 ... scene_mode=list8` line shows it, and `MRB_LIGHTS list engaged: 8 lights per sprite, N sprites (M of them tiles), K point and spot lights` follows once the lists are written.
- With tiles on, everything but the characters went black: `PerfSpriteTiles` read `Sprite.packingRotation` on sprites that aren't packed, which throws in 5.3 ("Sprite is not packed"), and the exception stopped the whole refresh, so most sprites never got a list; in list mode a sprite without one had only the ambient.
  The read is guarded, a sprite that fails to tile gets its list untiled, and a lit renderer without a list (a particle system with a sprite material, one not reached yet) is now lit by Unity's 8 lights per vertex.

`list8` without tiles (`-mrb-lit list8 -mrb-light-tiles 0`, which never reaches the tiling) on build 25 lights the real Level 5-2 close to the game: the KPA neon, the posters, the floor pools and the shop, the far wall slightly dimmer (`work/lighttest/shots/compare/real52-game-onepass-list8.png`: game, onepass, list8).
So tiles are off by default; `-mrb-light-tiles 6` is there to measure.

**Console, build 25** (192.168.1.151, ARM 444 / GPU 222 MHz, the bot, `work/perf/runs/<run>/pull`; fps median with p10-p90, frame and `late` ms):

| Run | fps | frame ms | late ms | Look (shots at 0:23) |
| --- | --- | --- | --- | --- |
| l52-game | 25.8 (15.0-36.6) | 38.8 | 2.5 | the game's |
| l52-onepass | 46.6 (25.9-51.9) | 21.5 | 2.1 | much darker |
| l52-list-t0 (`list`, tiles 0) | 42.7 (24.7-47.9) | 23.6 | 4.1 | |
| l52-list8-t0 (`list8`, tiles 0) | 39.9 (19.3-43.8) | 25.3 | 4.4 | close to the game: the floor's spot pools and the pink-purple light kept, a bit darker around the chandelier |
| l43-onepass | 54.4 | 18.4 | 1.8 | |
| l43-list8 (tiles on, broken) | 50.8 | 20.4 | 2.6 | |

So in 5-2 `list8` costs about 4 ms a frame over onepass (2.3 of them on the CPU, in `late`: the lists) and keeps the room's look, at 40 fps against the game's 26.
The runs with tiles on (`l52-list8`, `l52-list`, `l43-list8`) hit the tiling bug and don't count; `l52-default` was onepass (the override bug).

**Console, build 27** (the same set with the fixes; `work/perf/runs/*-b27`). Build 27 left the `_Game` canvas camera-space (fixed in 28), which costs every run 3-5 fps, so compare within the set (fps medians):

| Run | Level 5-2 | Level 4-3 |
| --- | --- | --- |
| game | 22.8 | |
| onepass | 41.6 | 28.4 |
| list | 35.1 | |
| list8 | 36.0 | 26.8 |
| list8, tiles 6 | 31.3 | |
| default (onepass; `list8` in 5-2 by the scene list) | 32.5 (`late` 4.7 ms) | |

The fixes hold on the console: `l52-default` logs `scene_mode=list8` and `list engaged: 8 lights per sprite, 45 sprites (0 of them tiles), 92 point and spot lights`, and the tiles run has no "not packed" error.
Tiles cost about 5 fps in 5-2, so they stay off by default.

### Console A/B (5-2 and 4-3)

Each run: the level, the bot, 120 s, heartbeats, phases, a screenshot every 20 s (`-mrb-shots 20`, written by MrbCompat on the console).
`-mrb-scene-lit -` keeps the per-scene default out of the runs that compare one mode.

```
uv run tools/perf.py run l52-game     --seconds 150 -- -mrb-level 5-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-shots 20 -mrb-scene-lit - -mrb-lit game
uv run tools/perf.py run l52-onepass  --seconds 150 -- -mrb-level 5-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-shots 20 -mrb-scene-lit - -mrb-lit onepass
uv run tools/perf.py run l52-list     --seconds 150 -- -mrb-level 5-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-shots 20 -mrb-scene-lit - -mrb-lit list
uv run tools/perf.py run l52-list8    --seconds 150 -- -mrb-level 5-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-shots 20 -mrb-scene-lit - -mrb-lit list8
uv run tools/perf.py run l52-list8-t6 --seconds 150 -- -mrb-level 5-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-shots 20 -mrb-scene-lit - -mrb-lit list8 -mrb-light-tiles 6
uv run tools/perf.py run l52-default  --seconds 150 -- -mrb-level 5-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-shots 20
uv run tools/perf.py run l43-onepass  --seconds 150 -- -mrb-level 4-3 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-shots 20 -mrb-scene-lit - -mrb-lit onepass
uv run tools/perf.py run l43-list8    --seconds 150 -- -mrb-level 4-3 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-shots 20 -mrb-scene-lit - -mrb-lit list8
uv run tools/perf.py report l52-game     # and the others
```

`-mrb-light-baked off` is the default in all of them.
`l52-default` is what ships (onepass, `list8` in 5-2 by the scene list, no tiles); `l52-list8-t6` tells what the tiles add.
On build 25 the list runs need `-mrb-light-tiles 0` (its tiles default to 6 and hit the bug above), and `l52-default` stays onepass there (the override bug).
4-3 has few point and spot lights; its runs show the CPU cost of the list and tiles where the lighting itself changes nothing.

## Defaults, from the console measurements

Console, build 21, ARM 444 / GPU 222 MHz, Level 5-2 (frames per second):

| Setting | fps | |
| --- | --- | --- |
| `-mrb-light-baked game -mrb-lit game` (the bug: point and spot lights skipped) | 27.5 | |
| `-mrb-light-baked off -mrb-lit game` (the game's look) | 16.4 | prerender 13 → 30 ms, waiting on the GPU |
| `-mrb-light-baked off -mrb-lit onepass` | 29.2 | render 9 → 4 ms |
| `-mrb-lit tint` | 9.7 | |

In Level 4-3 the lighting makes no difference (CPU-bound, uGUI layout), and 5-5 stays at 5-7 fps whatever the lighting (CPU-bound by fixed steps).
So the PS Vita defaults are `-mrb-lit onepass`, `-mrb-light-baked off` and `-mrb-light-min 0.001`, with `-mrb-scene-lit 5-2=list,7-3=list8,8-1=list8` for the rooms of many lights (`5-2=list8` until 2026-11-28) (above), tiles off.
`-mrb-lit game` (with baked off) is the game's look at the game's cost.
In Level 8-5 onepass also lights its four range-100 lights per vertex (`-mrb-lit-far 8-5=20`, from 2026-11-28; `off` gives them their per-pixel lighting back): docs/perf.md, "Level 8-5".

**What onepass changes, level by level** (Vita3K, the installed full game, baked off, `game` and `onepass` switched live through `lights.txt` a few seconds apart; `work/lighttest/shots/levels/<level>/ab.png`, `game` left and `onepass` right, two pairs each):

- **4-3** (train, directional world lights): no visible difference.
- **4-4** (rails, a lamp): no visible difference.
- **5-5, boss phase** (four spots): lit in both; onepass's pool is very close to the game's.
- **7-2 → 7-3** (the bot finished 7-2, so the shots are 7-3's arena: 8 spots, 5 points): close; the pools on the floor and walls match.
- **5-2** (95 lights: 69 Important points and 24 spots): **clearly darker.** The wall, the floor pools, the neon and posters on the left and the characters lose most of their light.
  A sprite there is reached by many more lights than the one pass can take: Unity gives a Vertex pass 8 lights per object, onepass lights the first 4 per pixel and the next 4 per vertex (on a large wall or floor sprite that is almost nothing), and drops the rest, while the game's passes keep every Important light per pixel.

So onepass is a visible downgrade in 5-2-like rooms (many small Important point lights over large sprites) and none to slight elsewhere.
In 5-2 the choice is between the game's look at 16.4 fps and a darker room at 29.2.
That is what `list8` and tiles, given to such rooms by `-mrb-scene-lit`, are for (above).

Other switches: measure `-mrb-light-cull Background` separately (it changes the look of every spot-lit level); `-mrb-pixel-lights` and `-mrb-light-mode` matter little with the game's Important lights.

## Files and checks

- `tools/shaders/vita/MrbLit.cginc`, `TintSurface.cginc`, `tools/shaders/vita_lit.py`: the Vita SubShaders. `translate.py` adds them to `Sprites/Diffuse` (all three) and `Sprites/Pixel-Tint - Diffuse`, inlined, after the game's SubShader, which gets `LOD 300` and stays first. The one-pass SubShader excludes Direct3D 9 (ten varyings and a colour are more than ps_3_0 takes).
- `tools/compat/PerfLights.cs`: the switches. `PerfLightList.cs`: the per-sprite light lists. `PerfSpriteTiles.cs`: the tiles. `DiagLights.cs`: probes.
- `tools/shaders/unity/TestPerfLights.cs`, `TestPerfCycle.cs`: the repro scenes (`check_compile.py --scene perf --project work/lighttest`), which cycle through the options with a label, or show `lights.txt`'s settings when `ux0:data/MRB/perftest-live` exists.
- `tools/shaders/light_survey.py`: lights and lit sprites per scene, from the export.
- `tools/shaders/vita_perf.py`, `gxp_cost.py`: the costs above.
- `check_compile.py` (PS Vita, `work/shaders`): 103 of 103 shaders, 0 errors. `check_d3d.py`: 1152 programs, 0 failures (the tint surface shader is left to Unity). `tools/rewrite.py` with PerfLights: no NO MATCH or UNRESOLVED.
- No pipeline change is needed: the pipeline copies the `.shader` files, which stand alone, and MrbCompat compiles `tools/compat/*.cs`.
