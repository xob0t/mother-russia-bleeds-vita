# GPU cost on the PS Vita (other than lighting)

What the frame costs the GPU besides the lit sprite shaders ([lighting.md](lighting.md)), how to measure it, and the switches that cut it.
Prose here is one sentence per line.
Console numbers are from builds 11 and 13 (ARM 444 / GPU 222 by PerfClock's defaults), run with `tools/perf.py`; Vita3K numbers are only a rough signal.

## The main finding: the levels measured aren't GPU-bound

On the console, in Level 4-3 and Level 3-2, nothing that changes the GPU's load moves the frame time:

| Level 4-3, build 11, no bot (`gpu-43`) | fps (median of 2-s beats) | frame ms | prerender ms |
|---|--:|--:|--:|
| BrightnessContrastGamma on (`-mrb-gpu-bcg game`) | 19.0 | 52.9 | 37.2 |
| BrightnessContrastGamma off (`auto`) | 19.7 | 50.7 | 37.0 |
| GPU clock 111 MHz instead of 222 (`perf.txt -mrb-gpu-mhz 111`) | 19.8 | 50.5 | 37.2 |
| render at 480x270, point upscale (`-mrb-gpu-res 0.5 -mrb-gpu-res-filter point`), 1/4 of the pixels | 18.9 | 52.8 | 36.9 |
| render at 720x405, bilinear (`-mrb-gpu-res 0.75`) | 18.7 | 53.6 | 37.1 |
| the whole Background layer hidden (`-mrb-gpu-hide Background`: 51 renderers, fill 3.7 -> 0.04 screens) | 19.6 | 51.1 | 37.1 |
| every renderer one unlit additive material, canvases off (`-mrb-gpu-overdraw 4`) | 54.2 | 18.6 | 7.8 |

| Level 3-2, build 11, no bot (`gpu-32`) | fps | frame ms | prerender ms |
|---|--:|--:|--:|
| defaults (BrightnessContrastGamma off) | 30.1 | 33.2 | 10.1 |
| GPU clock 111 MHz | 29.9 | 33.5 | 10.2 |
| 480x270, point | 28.2 | 35.5 | 10.1 |
| one unlit material, canvases off (`-mrb-gpu-overdraw 4`) | 34.8 | 29.0 | 8.8 |
| one unlit material, canvases counted too (`-mrb-gpu-overdraw 4 -mrb-gpu-overdraw-ui`) | 34.0 | 29.7 | 8.8 |

| Level 4-3, build 13, no bot (`gpu-43b`, second session) | fps | frame ms | prerender ms |
|---|--:|--:|--:|
| defaults | 19.7 | 50.8 | 37.4 |
| one unlit material, canvases off | 49.5 | 16.8 | 7.9 |
| one unlit material, canvases counted too | 49.4 | 20.3 | 7.7 |
| every light's culling mask 0 (`-mrb-light-min 100`: nothing lit) | 19.6 | 51.0 | 37.2 |
| `-mrb-gpu-res pixel` (480x270 point) | 18.6 | 53.9 | 37.5 |
| `-mrb-gpu-particles 0.5` (32 systems) | 18.9 | 53.0 | 37.6 |

So, plainly:

- Halving the GPU clock changes nothing, and neither does drawing a quarter of the pixels or taking away the largest layers.
  The GPU finishes its work well inside the frame in both levels; the frame waits on the CPU side.
- 4-3's 37 ms "prerender" (the main thread waiting at the next frame's rendering) is not GPU time.
  It goes from 37 ms to 8 ms when every renderer draws one unlit material: it is CPU-side work per lit draw (Unity's per-object light setup, the forward passes, draw call submission on the render thread), not pixels.
  The UI is not it: the overdraw view gives the same frame with and without the canvases, in 3-2 and in 4-3.
  The lights are not it either: with every light's culling mask at 0 (nothing lit, no add passes) 4-3 stays at 19.6 fps.
  What the overdraw view changes is the materials: every renderer then draws one shared, unlit, single-pass material (which also batches).
  So the 30 ms are tied to the sprites' own materials on the CPU side, not to lights, pixels or the UI.
  `-mrb-gpu-overdraw 0 -mrb-gpu-overdraw-only <shader or name words>` swaps only matching renderers, to bisect which materials (4-3 draws 113 Sprites/Diffuse renderers and 4 Sprites/Default) carry it; that is for the perf lead's next console session.
- The full-screen copy that BrightnessContrastGamma costs is the only GPU-side item here that shows: about 2 ms of frame in 4-3, mostly the render-target switch and the copy's submission.
- The resolution switch costs about 1-2 ms there (one more render target and pass) and gains nothing while the GPU is idle.
  It is for scenes or settings where the GPU does become the limit (the game's multi-pass lighting under many spots, the rain and smoke scenes below, the CRT option); keep it off by default.

The perf lead's own runs agree: in 4-3 the lighting mode (game, onepass, vertex) changed nothing, while the ARM clock (333 -> 444) took it from 10.4 to 13.3 fps.

## Switches

`tools/compat/PerfGpu.cs` (with `PerfGpuRes.cs`, `PerfGpuOverdraw.cs`, `PerfGpuProbe.cs`) reads its flags from `ux0:data/MRB/args.txt` at start and from `ux0:data/MRB/lights.txt` every 2 s, like PerfLights, so a setting changes without a restart (`tools/perf.py run ... --live T:lights.txt:<flags>`).
Each change logs `MRB_GPU_SETTINGS <why> scene=... bcg= depth= res= particles= ...`.
Off the PS Vita nothing runs unless a `-mrb-gpu-*` flag is given (the PC copy, for testing); the rewriter's `HookPerfGpuInstall` (`tools/rewriter/PerfGpuPasses.cs`) calls `PerfGpu.Install()` from `GameManager.Awake` and `Toolbox.Awake`, because the PC player runs no `RuntimeInitializeOnLoadMethod` of MrbCompat.

| Flag | PS Vita default | What it does | Visual cost |
|---|---|---|---|
| `-mrb-gpu-bcg game\|auto` | auto on the PS Vita (passed the menu check in Vita3K, build 20) | Disables Colorful's BrightnessContrastGamma on a camera while it is neutral (Brightness 0, Contrast 0, Gamma 1: the GAMMA option at 100, the default), and enables it again within 0.25 s when the option moves. | None: neutral, its OnRenderImage is a plain `Graphics.Blit` copy. |
| `-mrb-gpu-depth game\|auto` | game (was auto until build 25) | Clears the camera's `depthTextureMode` while its SunshaftEffect is disabled. | None to the picture, but suspected of a texture use-after-free when the effect comes back (docs/loading.md, "Texture lifetimes"). |
| `-mrb-gpu-delirium game\|merged\|pixel`, `-mrb-gpu-delirium-grid <columns>` | merged, 40 columns (PerfGpuDelirium.cs) | Delirium's Grayscale and Wiggle (Levels 5-3 and 8-2), and BrightnessContrastGamma when the GAMMA option isn't 100, drawn as one pass: the wave is computed at the vertices of a 40 x 22 grid instead of at each pixel (4 cycles a pixel against Wiggle's 142). `pixel`: the same pass with the wave per pixel. docs/perf.md, "Level 5-3's Delirium". | The wave is off by at most 0.6 px against the game's. With Levels, RGBSplit, Berserk or the CRT option (AnalogTV) on, the game's passes run. |
| `-mrb-gpu-res native\|pixel\|<w>x<h>\|<scale>` | native | The main camera renders into a smaller texture; a presenting camera draws it over the screen. | See below. |
| `-mrb-gpu-res-filter bilinear\|point` | bilinear (point with `pixel`) | How the upscale samples. | |
| `-mrb-gpu-particles <f>`, `-mrb-gpu-particle-names <a,b>` | 1 (game) | Emission rate and bursts of every particle system (or those whose name contains a word) times f; the originals come back when f is 1 again. | Thinner rain, snow, smoke, blood. |
| `-mrb-gpu-hide <a,b>` | - | Measuring aid: renderers whose sorting layer or name contains a word aren't drawn. | Debug only. |
| `-mrb-gpu-overdraw [<s>]`, `-mrb-gpu-overdraw-ui`, `-mrb-gpu-overdraw-only <a,b>` | off | Debug view: every renderer draws a counting material (additive 8/255 per draw, no depth test), canvases off (or counted with `-ui`); with s, `MRB_GPU_OVERDRAW mean= p50= p90= p99= hist=` every s seconds from the frame read back. With `-only`, just the renderers whose shader or name contains a word switch (canvases stay), for bisecting. | Debug only. |
| `-mrb-gpu-gamma-test <t:v,...>` | - | Test aid: sets the GAMMA option to v at t seconds the way the options menus do, and logs the effect's state 1 s later. | |
| `-mrb-gpu-probe <s>` | off | `MRB_GPU` every s seconds: cameras, image effects, full-screen passes, depth textures, the visible renderers' screen fill (rects), opaque-texture fill, lit fill, particle count and fill, UI fill, the largest renderers. FindObjectsOfType: some ms in that frame. | |

## 1. Full-screen passes

Every scene has one camera, `Main Camera`, drawing to the screen; no camera renders to a texture, and every canvas is ScreenSpaceCamera on that camera (`-mrb-scene-dump`, PC and console).
Unity 5.3 renders a camera with any enabled OnRenderImage behaviour into a temporary render texture and copies it to the screen at the end, so each enabled image effect is a full-screen pass plus that detour.
Costs per pass are psp2shaderperf's estimate of the PS Vita programs (`work/scratch/gpu/fx_cost.py` over the shader test build); one cycle per pixel over 960x544 is about 0.15 ms if the SGX543MP4's 16 pipes are all busy, so read them as ratios.

| Effect | When it is on | Passes at 960x544 | Fragment cycles |
|---|---|---|---|
| BrightnessContrastGamma | Always, from the Menu on (all 45 scenes have it enabled; Brightness 0, Contrast 0, Gamma 1 in every scene file) | 1 (a plain copy when neutral) | BlitCopy about 2; with GAMMA != 100, 21 |
| AnalogTV | The DISPLAY option (CRT), from CameraZoom.Start | 1 | 72-73 (about 10 ms of GPU at full occupancy) |
| Levels | 0.57 s after a flashbang | 1 | 16 |
| Grayscale | A player's death (1.2 s up, then down) | 1 | 7 |
| Glitch + ColorCorrectionRamp + LensDistortionBlur | Berserk (several seconds) | 3 | 17 (GlitchEffect) + ramp + 33 |
| SunshaftEffect + Blur + FisheyeEffect + LoFiPalette | `CameraZoom.Pulse` (drug explosions, Moscow Mule fatalities): about 0.2 s | sun shafts at 1/2 size (5 passes) + blur + 2 | 7-23 per pass |
| Blur | 0.6 s of every fatality | downsample + iterations | 7 |
| RGBSplit, Glitch, Wiggle | Nekro's ending (8-5/8-6) | 3 | 19, 46-123, 38-142 |
| LookupFilter3D | Level 8-5 only, disabled in the scene | - | - |

Per scene, then: one full-screen pass in every scene and frame (BrightnessContrastGamma), two with the CRT option, and short bursts during the events above.
`MRB_GPU ... fx=Main_Camera:BrightnessContrastGamma; passes=1` in every probe line of the game's defaults confirms it on the console; with `-mrb-gpu-bcg auto` it reads `fx=none passes=0`.

- **BrightnessContrastGamma (`-mrb-gpu-bcg auto`; the PS Vita default since build 20's Vita3K check).** With GAMMA at 100 it copies the frame and changes nothing.
  Disabling it saves the render texture, the switch to it, the copy and one full-screen read and write a frame: measured 2 ms of frame in 4-3 (52.9 -> 50.7 ms).
  The game never sets its `enabled`, so taking it over is safe; CameraZoom.UpdateGamma only writes `Gamma`, which the switch checks every 0.25 s.
  It counts as neutral only when the effect's own values are neutral and the option itself (`Toolbox.gamma`) is 100.
  Build 11 had a bug: the list of effects it had disabled was cleared at a scene change, so an effect disabled before one stayed off at any GAMMA (the integrator saw GAMMA 83 look like 100). Build 19 still failed once in Vita3K: in the menu GAMMA 100, 101, 100 switched it on and off, then 99 and 90 left it off. The PC copy didn't reproduce that, and the cause wasn't found by reading the code. The switch is now stateless: every 0.25 s each BrightnessContrastGamma in a loaded scene, enabled or not (`Resources.FindObjectsOfTypeAll`), is set to "not neutral", with no list of what it disabled; `MRB_GPU bcg check ... enabled= option= Gamma=` logs each change of the option while it is managed, so a failure shows what it read. The option is read directly (`Toolbox.gamma`) as well as the effect's values. Checked on the PC copy with `-mrb-gpu-gamma-test` (`work/gpupc/runs/gammamenu`, `gammalevel`): in the menu 105, 100, 95, 83, 100, 120 switch it on, off, on, on, off, on, and the integrator's exact sequence 100, 101, 100, 99, 90 (then 100, 90) switches it off, on, off, on, on (`gammaseq`) within 0.25 s and the picture's mean grey follows (59 at 95, 56 at 83, 60 at 100, 65 at 120); GAMMA 83 set before a level keeps the level's effect on (as a save with GAMMA 83 does at start); 100, 95, 100 in the level switch it off, on, off.
  Checked in Vita3K (`work/gputest/shots/r2`): with gamma 1.3 the effect comes back on and the frame brightens.
- **Depth texture (`-mrb-gpu-depth auto`, default).** SunshaftEffect sets `depthTextureMode |= Depth` in its OnRenderImage (`useDepthTexture` is on) and nothing clears it, so after the first pulse with a player (Moscow Mule) or Nekro's ending, every later frame of the scene renders a depth texture: one more render target and scene a frame. The switch clears it while the effect is off. Sprites don't write depth, so the depth texture was empty anyway.
- **The CRT option.** AnalogTV is the most expensive pass in the game (72 cycles a pixel). It isn't switched by default: it's the player's choice. Suggestion for the menus: hide DISPLAY on the PS Vita, or label it as costly.
- **GAMMA option.** Away from 100, BrightnessContrastGamma runs its real shader (21 cycles a pixel).

## 2. Overdraw and blending

`-mrb-gpu-overdraw` counts the draws covering each pixel.
On the PS Vita the counting material is a SubShader of the game's translated `Sprites/Default` at LOD 100 (`tools/shaders/vita_gpu.py`; the game's SubShader is pinned at LOD 300 and stays first), so it needs no new asset; on the PC copy it is Unity's `Hidden/Internal-Colored`, which multiplies by the vertex colour, so tinted particles count low there.
It counts geometry (each draw once), not the lit shaders' extra passes.

Overdraw without the UI, PC copy at 960x544, bot playing, 40 s a scene (`work/gpupc/runs/sweepod`); "rect fill" is the probe's sum of the visible renderers' screen rectangles, an upper bound because the game's sprites use tight meshes:

| Scene | mean | p90 | p99 | rect fill | particles (count / fill) |
|---|--:|--:|--:|--:|--:|
| Tutorial | 1.65 | 3 | 3 | 1.87 | 3 / 0.01 |
| Level 1-1 | 1.62 | 3 | 4 | 2.13 | 0 |
| Level 2-1 | 1.29 | 2 | 3 | 1.42 | 0 |
| Level 2-3 | 2.31 | 3 | 8 | 2.46 | 63 / 0.19 |
| Level 3-1 | 1.43 | 2 | 4 | 1.58 | 2331 / 0.26 |
| Level 3-2 | 1.65 | 3 | 3 | 2.20 | 2399 / 0.23 |
| Level 4-2 | 3.57 | 5 | 7 | 4.63 | 170 / 0.09 |
| Level 4-3 | 3.04 | 5 | 7 | 3.88 | 26 / 0.08 |
| Level 5-2 | 1.29 | 2 | 3 | 1.64 | 0 |
| Level 5-5 | 1.43 | 2 | 4 | 1.59 | 0 |
| Level 6-1 | **12.55** | 18 | 21 | 3.39 | 408 / **5.95** |
| Level 6-2 | 3.34 | 5 | 8 | 3.17 | 382 / 1.63 |
| Level 6-3 | 1.55 | 3 | 5 | 2.12 | 2 / 0.01 |
| Level 7-1 | 3.21 | 4 | 5 | 3.71 | 30 / 0.06 |
| Level 8-1 | 2.79 | 5 | 7 | 3.25 | 1 / 0.00 |
| Level 8-2 | 3.16 | 5 | 7 | 3.66 | 46 / 0.11 |
| Level 8-5 | 2.13 | 3 | 5 | 4.01 | 142 / 0.31 |
| Survival 4 | 3.07 | 5 | 6 | 4.08 | 19 / 0.07 |
| Survival 6 | 2.59 | 4 | 6 | 2.22 | 390 / 1.08 |

On the console the counting view gives the same: 4-3 mean 3.2 (p90 6), 3-2 mean 1.5 (p90 3); the menu with its UI counted, 1.6.

- Overdraw is low: 1.3-3.6 layers in all but the rain and smoke scenes.
  The sprite layers are not the problem the brief feared: the game's sprites are tight meshes, and most backgrounds are a few large sprites.
- **Level 6-1** is the exception: 12.6 layers on average, from particles: `SmokeGrenadeEffect` (4.3 screens of fill, quads clamped to half the screen's height by `maxParticleSize` 0.5) and `Rain1` (1.2 screens, 300-400 one-unit quads).
  Level 6-2, Survival 6 and 8-2/8-4 have the same rain (1-1.7 screens).
  If 6-1 ever turns out GPU-bound on the console, `-mrb-gpu-particles 0.5 -mrb-gpu-particle-names Rain,Smoke` halves that fill (thinner rain and smoke).
- **Opaque sprites.** Only the far backgrounds are opaque (`opaque` 0.8-1.0 screens of 2.5-3.8 in 3-2 and 4-3: one sky or back wall). No path for them was built: the PS Vita's SGX is a tile-based GPU, so blending happens in on-chip tile memory and costs a few shader instructions, not memory bandwidth, and skipping hidden layers would need depth (sprites are sorted by layer, not depth) or an alpha-test path, which on this GPU disables its hidden-surface removal. With 1.5-3 layers there is little to gain.
- **Draw order.** Unity draws the transparent queue back to front; on the SGX every layer is shaded whatever the order, so ordering doesn't change the cost.

## 3. Render resolution

`-mrb-gpu-res` renders the main camera into a texture and draws it over the screen with one textured quad (Unity's `Hidden/BlitCopy`) from a presenting camera right after it, in its OnPostRender with `Graphics.DrawTexture` (with `Camera.main` rendering to a texture, `Graphics.Blit` to null would write to that texture).
The game's camera rect (CameraZoom letterboxes 960x544 to 960x540) becomes the whole texture, and the quad goes where the rect was; the presenter clears the rest to black.
The HUD and menus (ScreenSpaceCamera canvases on the main camera) render into the texture with it.
Unity 5.3's CanvasScaler sizes canvases from `Screen.width`, not the camera's target, so each such canvas's reference resolution (or scale factor) is scaled for as long as the texture is on; the HUD keeps its size (checked on the PC copy and in Vita3K).
It works on the PSP2 player: Vita3K (`work/gputest/shots/r2`) and the console (`work/perf/runs/gpu-43/pull/shots/t0155-Level_4-3.png`, 480x270).

- `pixel` (480x270 point, or 600x338 in the unzoomed scenes): the game's pixel art is 4 texels per art pixel at 1080p with the camera at 5.4, so each art pixel is 2 screen pixels at 960x544 and exactly one texel at 480x270. The picture is nearly the PC's (`work/gpupc/runs/crops.png`, right). What is lost: sprites move and scale in whole art pixels (the PC draws half steps), snowflakes and other 1-pixel particles become 2x2 blocks, painted art (halved for memory) loses half its detail again, and small HUD text (PRESS START, the score's small digits) becomes hard to read. In the eight unzoomed scenes (2-3, 6-3, 7-3, 8-3, 8-5, Survival 6-8: camera 6.75) an art pixel is 1.6 screen pixels, so `pixel` uses 0.625: art pixels then come out 1 or 2 screen pixels wide, uneven on fine patterns such as 6-3's railings (`work/gpupc/runs/cmp63.png`).
- `0.75` bilinear (720x405): soft everywhere; pixel edges blur and fine patterns (fences) shimmer (`crops.png`, middle). `0.8` (768x432) is a little sharper and saves 36% of the pixels. Non-integer point scaling makes uneven pixel widths and isn't recommended.
- Cost: one more render target and a full-screen textured quad at 960x544 (about 2 cycles a pixel), replacing BrightnessContrastGamma's copy if it would have run. Measured: +1-2 ms of frame in 4-3 and 3-2, where the GPU isn't the limit. Saving: every world and UI pixel times the scale squared (pixel: 75% fewer; 0.75: 44% fewer), including the lighting's per-pixel work.
- Recommended default: native. Turn `pixel` on only where a scene is shown to be GPU-bound (GPU clock changes its frame time).

**Quality settings.** The PSP2 build uses the PC's Fantastic level: `antiAliasing: 0`, `anisotropicTextures: 0` (Disable), `softParticles: 0`, `pixelLightCount: 4`; the console's `MRB_PERF settings` line confirms `aa 0`. MSAA and anisotropic filtering are off already, so the integrator's quality rule needs no change for them.

## 4. Particles

From the scene and prefab files (`work/scratch/gpu/particle_survey.py`, `particles.txt`) and the probe:

- Rain (`Rain1`, `Rain2`: 6-1, 6-2, 8-2, 8-4, 8-5, Survival 6 and 9): 300-350 live particles of one unit (54 pixels square) with Sprites/Default, 1-1.7 screens of fill.
- Smoke (`SmokeGrenadeEffect`, looping in 6-1/6-2; `SmokePrefab` and `TearGasPrefab` from smoke and tear gas grenades): 15-30-unit particles clamped to half the screen's height, 3-4 screens of fill while on.
- Snow (3-1, 3-2): 2000-4000 tiny lit particles (Sprites/Diffuse), 0.2-0.3 screens.
- Blood (`BloodEmitter`, `BloodGround`, lit Sprites/Diffuse): bursts of 200-1000 small particles, and pools that stay 60 s; their CPU cost is ParticleCheck's, which the perf lead's `-mrb-particle-check` handles.
- Gas (4-2's `GasEmitter`, Conductor): about 200 one-unit particles, one screen.

`-mrb-gpu-particles <f>` with `-mrb-gpu-particle-names` scales emission; recommended only for 6-1's smoke and rain if that scene proves GPU-bound (`0.5`, names `Rain,Smoke`).
Particle systems are one draw each, so particles cost fill, not draws; the lit ones (snow, blood, smoke in Sprites/Diffuse) pay the lighting's passes per draw.

## 5. Other GPU-side items

- **Textures.** 3975 of 4086 textures are point-filtered pixel art; the memory rules keep pixel art uncompressed at one texel per art pixel, magnified 2x on screen, so a texel serves four pixels and the texture cache holds it well. Mipmaps follow the shipped settings (off for sprites). No change proposed: with the GPU idle in the levels measured, uncompressed ARGB32 costs memory, not frame time.
- **Render target switches.** One a frame with BrightnessContrastGamma (none with `auto`), plus one with the depth texture after a sun-shaft pulse (none with `auto`), plus one with `-mrb-gpu-res`.
- **The Menu.** 27 fps with 19.5 ms of prerender and no world sprites; its UI overdraw is only 1.6 layers (counted with `-mrb-gpu-overdraw-ui`), so its cost is CPU-side too (58 UI Animators, canvas rebuilds), not GPU.

## Berserk's camera effects (in progress, paused 2026-11-25)

`CameraZoom.ActiveBerserk` enables three full-screen effects on the main camera for the whole Berserk: GlitchEffect, ColorCorrectionRamp and Colorful's LensDistortionBlur (Distortion swinging 0 to -0.2, Quality Medium = 8 taps; every scene's camera has the same settings, displacement map unset).
Cost per pixel at 960x544 (psp2shaderperf on the PS Vita programs; `work/scratch/gpu/fx_cost.py`, `lens_cost.py` for the loop unrolled at 8 taps):

| Pass | ALU cycles | texture reads |
|---|--:|--:|
| GlitchShader | 17 | 3 |
| Color Correction Effect (ramp) | 9 | 4 |
| LensDistortionBlur, 8 taps | 40 | 8 (dependent) |
| game total, 3 passes (3 render targets, plus the camera's) | 66 | 15 |
| merged (`-mrb-gpu-berserk merged`), 1 pass | 37 | 7 |
| lite (`-mrb-gpu-berserk lite`), 1 pass | 25 | 5 |

At one cycle a pixel ~ 0.15 ms with all 16 pipes busy, the game's set is ~10 ms of ALU plus two more render-target round trips (~4 MB each); merged ~5.5 ms in one pass, lite ~3.7 ms.
Whether that shows in the frame depends on whether 2-2 under Berserk is GPU-bound (4-3 and 3-2 were not): the console A/B below decides.

The `depth=1` in the lighting agent's 2-2 probe isn't Berserk's: none of the three effects asks for a depth texture (ColorCorrectionRamp and GlitchEffect are ImageEffectBase). It is SunshaftEffect's flag left on after a pulse (`-mrb-gpu-depth game` keeps it). `-mrb-gpu-depth auto` was reworked to be safe and stays off by default: the flag now follows the effect right before each camera culls (Camera.onPreCull), so a pulse enabled during a frame gets that frame's depth texture before its OnRenderImage samples it; it is never cleared while the effect is enabled.

**Built (tools/compat/PerfGpuBerserk.cs, `-mrb-gpu-berserk game|merged|lite`, PS Vita default merged; `rewrite.py` exit 0):**

> **2026-11-29: the SubShader route below didn't work on the PS Vita player.** `Shader.maximumLOD` didn't select the LOD 100 SubShader, and `Graphics.Blit` drew the game's lens blur instead (no ramp, no glitch). The merged pass is now pass 1 of the game's own SubShader; see docs/perf.md, "Berserk at about 25 fps, and the merged pass that never drew".

- Just before the camera culls, while the game has ColorCorrectionRamp and LensDistortionBlur enabled, the three are disabled for that render and a component on the camera draws one pass; at the end of the frame (WaitForEndOfFrame) the game's enabled flags are put back, so CameraZoom always sees its own state. Not at onPostRender: a camera's OnRenderImage runs after it.
- The pass is a SubShader at LOD 100 of the game's `Hidden/Colorful/LensDistortionBlur` (`tools/shaders/vita_gpu.py`, tag `MrbBerserk`), chosen by `Shader.maximumLOD` for that render only and put back at the end of the frame. If the build's shader lacks it (tag missing), the switch logs a warning and falls back to `game`.
- merged: 3 blur taps at k = 0, (N-1)/2, N-1 of the game's N (instead of N), the glitch's red/blue shift and 1.2 gain from one more tap while its filterRadius is positive (GlitchEffect's random state machine is run in C# as its OnRenderImage would), then the ramp per channel. lite: the middle tap only (the zoom, no blur). Order differs from the game's (glitch, ramp, blur): blur average, shift, ramp.
- Nothing is released: the material is made once and kept, the ramp is the game's texture, and the render textures are Unity's image-effect chain.
- `translate.py` rerun (Sprites/Default unchanged; LensDistortionBlur gains the SubShader and two hidden properties); `check_compile.py --scene berserk --project work/gputest`: 103/103, 0 errors, 540 programs.

**Where it stopped.**
The Vita3K run of the test player (`check_compile.py --scene berserk`: the game's three effects as decompiled copies, over clean PC frames of 2-2 and 5-2, cycling off / game / merged / lite every 6 s, distortion held at -0.2) finished on green as `/opt/vita3k/out/20261125-073638-i32` (45 shots); its shots aren't fetched or reviewed yet, and `check_d3d.py` hasn't been rerun since the SubShader was added.
Still to do: review those shots against the PC's own Berserk frame (`work/scratch/gpu/pc_berserk_2-2.png`); Vita3K shots of the installed game's Berserk for "before" (by title ID, 2-2 and one other level); run `check_d3d.py`; then the console A/B below.

**Console A/B (perf.py style, once a build has PerfGpuBerserk and the retranslated shader):**

```
# 2-2 with the bot, which berserks often; the switch flips every 40 s through lights.txt
uv run tools/perf.py run berserk-22 --seconds 330 --wait 1500   --live "40:lights.txt:-mrb-gpu-berserk merged" --live "80:lights.txt:-mrb-gpu-berserk game"   --live "120:lights.txt:-mrb-gpu-berserk lite" --live "160:lights.txt:-mrb-gpu-berserk game"   --live "200:lights.txt:-mrb-gpu-berserk merged" --live "240:lights.txt:"   -- -mrb-level 2-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-gpu-berserk game -mrb-gpu-probe 5 -mrb-shots 20
# is Berserk GPU-bound at all: the same with the GPU clock halved while it is on
uv run tools/perf.py run berserk-22-gpu --seconds 250 --wait 1500   --live "40:perf.txt:-mrb-gpu-mhz 111" --live "120:perf.txt:"   -- -mrb-level 2-2 -mrb-autoplay -mrb-god -mrb-heartbeat 2 -mrb-phases -mrb-gpu-berserk game -mrb-gpu-probe 5
```

Read it with `python work/scratch/gpu/split.py <run>/pull/log.txt`, keeping only beats near a probe line with `fx=...GlitchEffect+ColorCorrectionRamp+LensDistortionBlur` (the probe runs before rendering, so it shows the game's flags in every mode; the mode is the segment's `berserk=`), since the bot isn't berserk all the time; the `MRB_GPU berserk <mode> on/off` lines mark each Berserk.

## Recommended PS Vita defaults

- `-mrb-gpu-depth auto`: off by default since build 25's crash audit (docs/loading.md, "Texture lifetimes"). No visual change when on.
- `-mrb-gpu-bcg auto`: about 2 ms of frame, no visual change. The stateless version below passed the menu sequence GAMMA 100, 101, 100, 99, 90 in Vita3K on build 20 (`bcg on ... option=99`), so `auto` is the PS Vita default again (`PerfGpu.Parse`).
- `-mrb-gpu-res native`, `-mrb-gpu-particles 1`: off until a scene is shown to be GPU-bound; then `-mrb-gpu-res pixel` first (pixel art kept, small text suffers), and for the rain and smoke scenes `-mrb-gpu-particles 0.5 -mrb-gpu-particle-names Rain,Smoke`.
- The CRT option: suggest hiding it on the PS Vita (72 cycles a pixel full screen).
- The frame time is CPU-side work tied to the sprites' materials (4-3: 37 ms of prerender with lit materials, 8 ms with one unlit material, the same with or without lights) and the game's scripts; that is where the next milliseconds are (perf lead; bisect with `-mrb-gpu-overdraw-only`).

## Integrator

- No pipeline or quality change is required: MSAA and anisotropic filtering are already off for PSP2.
- The pipeline copies `work/shaders/Sprites-Default.shader`, which now carries the counting SubShader (LOD 100) after the game's (LOD 300); rerun `tools/shaders/translate.py` if `work/shaders` is regenerated from an older checkout.
- `check_compile.py`: 103 of 103 shaders, 0 errors (`--scene gpu --project work/gputest` builds the GPU test player). `check_d3d.py`: 1156 programs, 0 failures. `tools/rewrite.py`: clean, `HookPerfGpuInstall` = 2.

## Files and tests

- `tools/compat/PerfGpu.cs` (settings, BrightnessContrastGamma, depth, particles, hide), `PerfGpuRes.cs` (render resolution, presenter, canvas scaling), `PerfGpuOverdraw.cs`, `PerfGpuProbe.cs`; `tools/rewriter/PerfGpuPasses.cs`.
- `tools/shaders/vita_gpu.py` (counting SubShader, called from `translate.py`).
- `tools/shaders/unity/TestPerfGpu.cs`, `TestGpuCycle.cs`, `TestBcg.cs`: `check_compile.py --scene gpu --project work/gputest` builds a PS Vita test player (title MRBS00001) that cycles through the switches over a 3-2 frame, with a HUD canvas and rain; Vita3K instance 32 runs (`work/gputest/shots/r1`, `r2`).
- Scratch tools: `work/scratch/gpu/fx_cost.py` (psp2shaderperf over a build's programs), `particle_survey.py`, `summarize.py` (overdraw sweep table), `split.py` (a console log's beats split at each live switch), `pcrun.sh` (PC copy runs in `work/gpupc`).
- Console runs: `work/perf/runs/gpu-43`, `gpu-32` (build 11), `gpu-43b` (build 13); `work/scratch/gpu/split.py <log>` gives the tables above.
