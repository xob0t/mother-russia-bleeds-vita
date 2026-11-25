# Shaders

The game stores its shaders compiled only. AssetRipper's free edition exports them as placeholders. `tools/shaders/translate.py` writes them again as ShaderLab/Cg source from their Direct3D 9 programs, and the Unity 5.3.6p5 editor compiles that source for the PS Vita.

```
uv run tools/shaders/translate.py [--game <Data dir>] [--out work/shaders]
uv run tools/shaders/check_compile.py      # editor batch build for the PS Vita (about 5 minutes)
uv run tools/shaders/check_d3d.py          # Direct3D 9 and 11 with d3dcompiler_47, no editor (about 1 minute)
```

## What Unity 5.3 stores

A 5.3 Shader object has no parsed form. `m_Script` holds the ShaderLab text with each pass's programs swapped for a `GpuProgramID` line and `Program "vp"` / `Program "fp"` blocks. Those blocks list `SubProgram "d3d9 " { GpuProgramIndex n }` entries for each API. Programs can share an index across passes.

`m_SubProgramBlob` is LZ4-compressed to `decompressedSize`. It holds a count, an (offset, length) per program, and the programs. Each program entry (version 201509030) has these fields:

- type and three statistics;
- the keywords;
- the bytecode;
- the vertex channels;
- the binding records: parameter groups (name, type, rows, columns, is-matrix, array size, register) and resources (textures: name, sampler register, and the dimension in the low byte).

Unity 5.5 moved those records into the parsed form, which butcher-vita read. Here they come from the blob (`tools/shaders/blob.py`). Every entry is checked against its stated length, and every program's CTAB constant table is checked against the records.

## Translation

`shaderlab.py` keeps the 5.3 text as it is: properties, tags, stencil, blend, depth and cull state, GrabPass, Fallback. Two things change:

- The upper-cased tag names (`"QUEUE"`, `"LIGHTMODE"`) get their usual case back.
- Each pass's program blocks become a CGPROGRAM.

`d3d9.py` is butcher-vita's translator. Each instruction becomes one HLSL statement over float4 registers, with the disassembly beside it as a comment. It now also handles:

- `loop`/`endloop` with `aL`;
- constants indexed by `aL` (the vertex-lit shaders' `unity_LightColor[aL]`), with int constants bound to `unity_VertexLightParams`;
- 3D textures;
- several render targets (the deferred G-buffer pass). The PS Vita has no MRT, so these passes carry `#pragma exclude_renderers psp2`, as Unity's own surface shaders exclude them (`nomrt`).

`cmp` (per component: b where a >= 0, else c) is written as one scalar `?:` per component, `float3((a.x >= 0.0 ? b.x : c.x), ...)`, not as one vector `?:`. On the PS Vita, in Vita3K at least, a vector `?:` such as the spot light's `(-r1.zzz >= 0.0 ? c6.zzz : r0.xyz)` returned zero where it should have returned `r0`. Spot lights then added nothing, which made spot-lit scenes black. It also broke other shaders' selects; 27 shaders have multi-component `cmp`, Pixel-Tint Diffuse alone 210 of them.

The target is 5.3.6p5 itself, so the built-in names stay as they are (`glstate_matrix_mvp`, `_Object2World`, `unity_SHAr`, ...). The binding records name the elements of 5.3's array uniforms one by one (`unity_LightColor0`..`7`), and the translator maps them back to `unity_LightColor[i]`. Uniforms declared by `UnityShaderVariables.cginc` aren't declared again. Built-in textures declared with `UNITY_DECLARE_TEX*` (`unity_SpecCube0`, `unity_Lightmap`) are sampled through `UNITY_SAMPLE_TEX*`, so the same source also compiles for Direct3D 11.

Keywords become `#pragma multi_compile` lines, and each variant goes under its own `#if`. Unity 5.3 leaves out a stage's program when that stage ignores a keyword: `VERTEXLIGHT_ON` has vertex programs only. A keyword set is therefore paired with the program that has the largest subset of its keywords. Any multi_compile combination without a program of its own would take the closest variant's program, but no shader in the game needs this. A uniform that variants declare with different types (`_LightTexture0`: a cube map for `POINT_COOKIE`, 2D elsewhere) is declared inside each variant.

## Approximations

- **Half-pixel offset.** Unity added the Direct3D 9 half-pixel offset to every vertex program through `c255`, which reads as zero here. Half-texel UV offsets that an effect compiled in under `UNITY_HALF_TEXEL_OFFSET` stay in the bytecode. That is at most a half-texel shift in a few image effects.
- **Precision.** `_pp` (partial precision) is dropped: everything is float.
- **Vertex colour clamp.** vs_2_0 colour outputs are clamped to [0, 1] explicitly, as Direct3D 9 does.
- **3D textures.** The Vita has none (psp2cgc: "does not support '3D' samplers"). In `Hidden/Colorful/Lookup Filter 3D`, the lookup on the PS Vita returns its coordinate, which is close to an identity LUT, so the effect does nearly nothing. The game also has `Lookup Filter 2D`. If a camera uses the 3D one, switching it to the 2D one in the scene would keep the grading.
- **Shader model.** A translated program can take more instruction slots than the original: a 47-instruction ps_2_0 program became 65 slots against a limit of 64. Passes whose ps_2_0 programs have more than 40 arithmetic instructions get `#pragma target 3.0`. Only Direct3D 9 cares about this.
- **Missing variants.** Only the variants the game shipped exist. Shader-feature variants that no material used were stripped from the game's build, and they are missing here too, as they were on PC (for example, `Custom/Distortion`'s `MASK` and `DEBUGUV`).

## GrabPass on the PS Vita

The full-game build logged `WARNING: Shader Unsupported: 'Custom/Distortion' - Setting to default shader` three times. The warning comes from the editor, not the player. The editor runs with `-nographics`, so it has no GPU that supports a GrabPass; the same warning appears at import in the test project. The player does run the GrabPass. In Vita3K, though, the grabbed screen reads as black, so every rain particle would draw an opaque black quad. On the console, a framebuffer copy per particle would also cost too much at 60 fps.

Four of the game's shaders have a GrabPass. For each, `shaderlab.py` keeps that SubShader for Direct3D and leaves it out of the PS Vita build (`#pragma exclude_renderers psp2`). It adds a second SubShader that draws nothing: its vertex program puts every vertex outside the clip volume, so the GPU clips the whole draw and fills no pixels. Unity runs the first SubShader a platform supports: Direct3D keeps the GrabPass, and the PS Vita gets the empty one. The empty SubShader compiles for every platform, so a GPU-less editor also has one it supports and no longer warns.

The only one the game uses is `Custom/Distortion`. A single material, `Distortion` (`sharedassets23.assets` path ID 2), uses it, on the `RainDistortion` particle system in Level 6-1 (level23), Level 6-2 (level24) and Survival 6 (level42). Each rain particle draws the dead-leaf texture `Foreground_FeuilleMorte` (84×20). The shader uses the texture's red and green channels as an offset into the grabbed screen, scaled by `_IntensityAndScrolling` = (0.001, 0.001). Over that texture the offset averages (+0.24, −0.85) × 0.001 of the screen: under a pixel at 960×544, and about 1 pixel at 1080p. On PC the rain refracts the background by about a pixel, so leaving it out loses nothing visible.

The other three are the 2dxFX `WaterAndBackground`, `WaterAndBackgroundDeluxe` and `Waterfall`. No material or scene in the game uses them, so on the PS Vita they also draw nothing.

## Lit sprites and their cost

The game lights sprites with `Sprites/Diffuse` (3 copies, 28 materials) and `Sprites/Pixel-Tint - Diffuse` (65 materials). Both are surface shaders, so each pixel light past the first directional is one more ForwardAdd draw of the sprite, blended additively. Instruction counts of the game's Direct3D 9 pixel programs, which the translation follows one to one:

| pass | Sprites/Diffuse | Pixel-Tint Diffuse |
|---|---|---|
| ForwardBase (directional, SH, vertex lights) | 8 ALU, 1 tex | 34 ALU, 1 tex |
| ForwardAdd, point | 16 ALU, 2 tex | 42 ALU, 2 tex |
| ForwardAdd, spot | 21 ALU, 3 tex | 47 ALU, 3 tex |

Pixel-Tint repeats its colour replacement (about 26 instructions) in every pass. Vertex lights cost nothing per pixel: up to four of them are added in the ForwardBase vertex program, as points (Unity 5.3's `Shade4PointLights` ignores the spot cone), at the sprite's four corners.

These are estimates to check on the console, not measurements. With the game's Fantastic quality (4 pixel lights), a sprite that four spots reach is drawn five times, and in Pixel-Tint's case runs about 220 instructions and 13 texture reads per pixel instead of 35 and 1. Each add pass is also a separate draw call, since Unity doesn't batch add passes. A 2D brawler covers the screen with several layers of large sprites. If two or three layers are lit by four lights at 960×544, that is on the order of 10 million pixel-shader invocations a frame, which looks well beyond what the SGX543MP4+ can do at 60 fps. The old "Simple" quality (1 pixel light, the rest vertex-lit) costs about one pass.

The options are built, switchable at run time and measured on the compiled programs in [lighting.md](lighting.md). The list below is the original sketch.

Options that keep the look, for measuring:
- **Fewer pixel lights on PSP2** (quality level pixelLightCount 1 or 2). Auto lights past the count become vertex lights, which are cheap but cone-less and per corner, so a spot pool on a large sprite turns into a corner gradient. Important (ForcePixel) lights stay per pixel regardless. Level 2-1's and 5-2's spots are Important, so their cost doesn't change with the count.
- **Spots as vertex lights** (Auto, or ForceVertex on PSP2): the cheapest option, but the cone is lost.
- **A one-pass variant**: the ForwardBase program evaluates Unity's four vertex lights per pixel instead of per vertex. That gives one draw per sprite and about 10 instructions per light, at the cost of a custom shader change. The spots stay cone-less, because in 5.3 the forward vertex lights get positions, colours and attenuation but no spot direction.
- **Lights on fewer layers**: give the spots culling masks that leave out the far background layers, which are the largest sprites.

## Level 5-5's boss phase and Level 2-1

`check_compile.py --scene levels` (`unity/TestLevelLights.cs`) copies these two scenes' lights from the export, with the same ambient light, over rows of sprites. The rows alternate between the translations and Unity's own `Sprites/Diffuse` compiled from source. The player shows three scenes for 20 seconds each: the 5-5 boss lights, the same lights over 300 more sprites, then Level 2-1's start.

- **Level 5-5, boss phase.** The spots are children of `RotatingSpotlight*` objects at z = -7, so their world position is (9.64, 14, -0.6): 0.6 in front of the sprite plane, not behind it. They point almost straight down, (0, -0.976, 0.218). For a sprite under them N·L is only about 0.04, but `BlinkingLight` sets each spot's intensity to 6-7 and its range to 100. `RotatingSpot` is disabled, so the spots don't move.
  - Trigger10 turns on four of them: 1 (white, 84°), Red (84°), 2 (white, 100°) and 3 (white, 98°), plus `World Light - BackgroundEnd`.
  - `WorldLight` is faded in and out by `SpawnLight`: each of Triggers 1, 2, 4, 5, 7 and 8 sends it `Activate`, which reverses the fade. After all six it fades in to 0.8.
  - In the repro, Unity's reference and the translations are lit alike and brightly under these spots, even with the world light at 0. So the PC lights this room. The four spot passes on every sprite are what cost so much: with 336 sprites, Vita3K drops to 3-4 fps, the same as in the game's boss phase. The darkness in the full game therefore doesn't come from the spot shading. Something else must be covering or replacing the frame, or the lights aren't in the state the scene file suggests.
  - The candidates, from the game's code:
    - the camera effects that `CameraZoom.Pulse` and `PulseLight` switch on (`SunshaftEffect` with `useDepthTexture`, `Blur`, `FisheyeEffect`, lofi palette) or that the Nekro boss switches on (`RGBSplit`);
    - `FadeInOut`'s black canvas;
    - the `WorldLight` fade parity, if the bot skips triggers.
- **Level 2-1.** The start is dark in the game itself: flat ambient 0.2, `World Light 1` at intensity 0, `World Light 1 - Background` at 0.1, and one point light. Breaking `DoorWall` (weapons only) switches on `World Light 2` and `World Light 2 - Background` (0.9 and 0.8). The red spots belong to `RedAlarmPrefab`, which is inactive and sits at x = 268.8, so they aren't lit at the start. The repro's reference and translation are equally dim.

## Built-in shaders

Unity 5.3 has built-in shaders named like eight of the game's 103 shader objects: `Sprites/Default`, `Sprites/Diffuse` (three copies), `Legacy Shaders/Transparent/VertexLit` and three `Particles/*`. They are the game's own copies of the built-in source, from an older Unity release: the game's `Sprites/Default` differs from 5.3.6's built-in only by `texld` instead of `texld_pp`. They are project assets, and the game's materials point at them, not at the built-ins: 21 materials use `Sprites/Diffuse` path 449, 18 use `Sprites/Default` path 525, and so on.

All eight are translated, and the pipeline should overwrite their placeholders like the others. Pointing their materials at the built-ins instead would also work and would compile Unity's own source (all lightmap and shadow variants). The translations match what the game shipped, so they are the default.

The materials that already point at the built-in `Sprites/Default` (fileID 10753, 10 materials) and `GUI/Text Shader` (fileID 10101, 5 materials) in `unity default resources` need nothing.

## Checks

`check_compile.py` copies the translations into a throwaway project, `work/shadertest`, and runs the 5.3.6p5 editor in batch mode (`unity/ShaderTest.cs`). It makes one material per shader under `Resources`, so the build includes every variant, and builds a PC Hosted PS Vita player. The build compiles every variant with psp2cgc. The script then reads the editor log for `Shader error in` and lists the programs the build holds per platform. That player's scene is a visual check (`unity/TestScene.cs`):

- a grid of sprites drawn with `Sprites/Default`, `Sprites/Diffuse`, `Sprites/Pixel-Tint - Diffuse`, `Sprites/Shadow` and four 2dxFX effects;
- a moving point light;
- the Colorful Grayscale image effect on the camera, switched on every other 3 seconds;
- between the rows, the game's RainDistortion texture, enlarged, drawn with `Custom/Distortion` and the game's settings on the left, and with `Sprites/Default` on the right. On the PS Vita the left one should be invisible, and the right one shows what the default-shader fallback looked like;
- over the bottom row, a control: `Test/GrabPass Distortion`, the GrabPass SubShader alone at 30 times the game's intensity, which check_compile.py generates. It shows what the player does with a GrabPass.

`--scene lights` builds the lights scene instead (`unity/TestLights.cs`). It has six cells, each lit only by its own lights, with black ambient light as in Level 5-5:
- top row: a point light, a spot hung as in Level 5-5 (per pixel), and the same spot vertex-lit;
- bottom row: a spot facing the sprites, a directional light alone, and a directional light together with the Level 5-5 spot.

Each cell draws the translated `Sprites/Diffuse` and `Pixel-Tint - Diffuse` either side of Unity's own `Sprites/Diffuse` compiled from source (`Test/Sprites Diffuse Source`), with `PIXELSNAP_ON` as the game's materials have it, and a smaller set without it below. `Test/Debug Spot` and `Test/Debug Spot Unity` show the spot pass's intermediate values.

`--development` builds a development player. Vita3K's log doesn't capture the player's own log, so the editor log (`work/shadertest/psp2.log`) is where `Shader Unsupported` warnings show up.

This editor install has no Windows standalone support, so it can't build a Windows player. `check_d3d.py` instead compiles every CGPROGRAM variant with d3dcompiler_47 for Direct3D 9 (vs/ps 2.0 or 3.0, from the `#pragma target`) and Direct3D 11 (4.0), with Unity's includes and defines.

## Results (2026-11-24)

- `translate.py`: all 103 shader objects translated (101 names), 276 pass variants, none skipped.
- PS Vita (editor build): 103 of 103 shaders imported, 0 shader errors. With the test's GrabPass control, the build holds 105 shaders and 446 programs. The editor strips the lightmap and deferred variants that the scene doesn't use, as it will for the game. The editor log has no `Shader Unsupported` warning for `Custom/Distortion`. The only warnings are for the control, `Test/GrabPass Distortion`.
- Direct3D 9 and 11: 1120 programs, 0 failures.
- Vita3K (instance 32, title MRBS00001, `work/shadertest/mrbs.vpk`): every sprite in the grid draws, and none is magenta.
  - `Sprites/Diffuse` and `Pixel-Tint - Diffuse` follow the moving point light.
  - `Sprites/Shadow` draws.
  - Hologram distorts, Outline draws a red outline, HSV shifts the hue, and Pixel8bitsGB draws its darkest palette colour (`_Offset2` is 0, so the input reads as black). Before the `cmp` fix it drew the lightest one.
  - The Grayscale camera effect turns the frame grey when it's on.
  - `Custom/Distortion` draws nothing; the same leaf drawn with `Sprites/Default` beside it shows what the default-shader fallback would have drawn. The control, `Test/GrabPass Distortion` (the GrabPass SubShader alone, over the bottom row), draws a black rectangle. So the player runs a GrabPass rather than falling back, and in Vita3K the grab reads black. Screenshots are in `work/shadertest/shots/grabpass`.
  - The emulator runs it at 6 to 11 fps, which says nothing about the console. Screenshots are in `work/shadertest/shots`.
- Lights scene (`check_compile.py --scene lights`, `unity/TestLights.cs`), in Vita3K:
  - With the vector `?:`, the translated `Sprites/Diffuse` and `Pixel-Tint - Diffuse` went black under a per-pixel spot, while Unity's own `Sprites/Diffuse` compiled from source (`Test/Sprites Diffuse Source`) was lit. The debugging sprites (`Test/Debug Spot`) located the zero at the `cmp`. Screenshot: `shots/lights/before-fix.png`.
  - After the fix, spot-lit sprites match the reference in every cell: per-pixel and vertex-lit spots, the Level 5-5 spot geometry, and a spot together with a directional light. Screenshot: `shots/final-lights`. Point and directional lights were right before and still are.

## Integration notes

- Each `.shader` in `work/shaders` starts with the original `Shader "<name>"`. `index.json` maps each file to its asset name (`m_Name`), source file and path ID. Three objects are named `Sprites/Diffuse`: `resources.assets` 449 and 520, and `sharedassets8.assets` 195 (asset `NegativeShader`). Match the placeholders by asset name, and by source path ID where names repeat.
- The 2dxFX scripts find their shaders by name (`Shader.Find("2DxFX/Standard/...")`). The game ships them in a Resources folder (`resources.assets`, container paths `_2dxfx_*`). Keep them under a `Resources` folder in the exported project, or the build drops them.
- `Custom/Distortion`: look at Level 6-1, Level 6-2 and Survival 6, the scenes with the `RainDistortion` particles. Expect no `Shader Unsupported` warning for it in the build log, no black or leaf-shaped quads in the rain, and no visible change from PC, where the effect shifts the background by about a pixel. To save the particles' vertex work too, the integrator could disable the `RainDistortion` renderer on the Vita; the shader already makes it draw nothing.
- Lighting: recheck the spot-lit scenes, Level 2-1, 4-2, 4-4, 5-2, 5-5 and 6-3. Expect sprites lit by spots, not black. The `cmp` fix changes every shader with a multi-component select, so also look over Pixel-Tint Diffuse sprites (65 materials), the stencil and shadow sprites (`Sprites/Shadow`, `Sprites/Stencil Mask`, `Stencil Mask Clear`) and Lookup Filter 2D. The two 2dxFX effects the scenes use (Sepia in the Tutorial, Color in Level 6-2) have no multi-component `cmp`, so they don't change.
- The materials use one keyword, `PIXELSNAP_ON` (on the sprite shaders), and it is a multi_compile in the translations. The image effects and 2dxFX materials use none.
