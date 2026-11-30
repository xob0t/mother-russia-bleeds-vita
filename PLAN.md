# Mother Russia Bleeds → PS Vita port plan

## The game

- Steam release, **Unity 5.3.6p5** (build hash `d64ba7d31ce9`), Mono scripting backend, x64.
- 49 scenes (`level0`-`level48`), 3.3 GB of data.
- **Textures:** 4,086, about 2.7 GB. 2,866 are DXT5 (1.5 GB), 616 DXT1, 474 RGBA32 (0.67 GB) and 124 RGB24. Many are NPOT and very large: the biggest is `Explosion` at 6020×3324, and `Train` is 7304×1028.
- **Audio:** 1,212 clips, 159 minutes. Most are Vorbis decompressed on load (1,000 clips), plus 89 ADPCM and about 60 PCM.
- **Shaders:** 103. They are stored compiled only (`m_Script` holds the ShaderLab text and `m_SubProgramBlob` the programs). All 95 game shaders have **D3D9** programs, as well as D3D11 (and d3d11_9x for 40 of them). Most are 2dxFX effects, Unity image effects and the Sprites shaders.
- **Assemblies:** `Assembly-CSharp(-firstpass)`, `Assembly-UnityScript`, Rewired (`Rewired_Core` + `Rewired_Windows_Lib`), Steamworks.NET (`CSteamworks`), XInputDotNetPure, and the PS4-only `SonyNP.dll` and `SonyPS4CommonDialog.dll`.
- The game shipped on PS4, so its data already contains Sony button art (`sony_controls_panel_sprites`, `sony_X`/`sony_A`, ...) and PS4 save paths (`LoadPS4UsingPlayerPrefs`).

`tools/survey.py` produced these numbers.

## The Unity version doesn't change

Unity 5.3 still had a PS Vita target, and archive.org's [unitypsvitasupport](https://archive.org/details/unitypsvitasupport) has the exact module:

- `UnitySetup-Playstation-Vita-Support-for-Editor-5.3.6p5.exe` (67,464,488 bytes, sha256 `b4854df9353533751565c3c2cd6731c8f92142aac6360f52fbd9e8cd346ca09f`). It contains `PSP2Player_Mono.self`, `PSP2Player_Il2cpp.self`, their Development variants, `mono-vita.suprx` and the `PSVita.*` APIs (including `PSVitaVideoPlayer`).
- The 5.3.6p5 editor is still on Unity's CDN: `https://download.unity3d.com/download_unity/d64ba7d31ce9/Windows64EditorInstaller/UnitySetup64-5.3.6p5.exe` (263,812,096 bytes).

So there is no downgrade. The other ports spend much of their effort on the 2018.2 step: the Cecil retargeting passes, `Compat2018`, rewriting scripts for API changes and upgrading the serialized data. None of that applies here. What's left is changing the platform from Windows to PS Vita, plus making the game fit the Vita's resources.

## Target

60 fps on the PS Vita (user, 2026-11-24).

## Decision (2026-11-24): route B at 5.3.6p5

The 5.3.6p5 editor is installed with its Vita module, and it runs in batch mode with a Pro license (`hasPro=True`), so B needs no unigate. A test scene built for the Vita with Mono and with IL2CPP, and both ran in Vita3K. Route B is therefore Butcher's pipeline without the downgrade:

- AssetRipper exports a 5.3.6p5 project;
- the game's DLLs are used as plugins, patched with Cecil only for platform fixes;
- the shaders are rebuilt from their Direct3D 9 programs;
- the 5.3.6p5 editor builds the Vita player with IL2CPP.

A stays an option for later, to cut build times.

**Update (2026-11-30): route A is built.** `tools/builder` (docs/builder.md) retargets the shipped data with the export's assets and the project stage's rules, and builds the code with the editor's own tools run directly. It is the default build; route B stays as `--unity`. Unity's files come from its installers, so no editor install and no license are needed.

## Two ways to build

### A. Retarget the shipped data (recommended)

The game's files are already serialized by Unity 5.3.6p5, the version the Vita player reads. A 5.3.6p5 object has the same fields on Windows and on the Vita. So instead of AssetRipper → project → editor import → build, convert the player data directly:

- **Keep as is:** scenes, prefabs, sprites, animation clips and controllers, MonoBehaviours, physics. These are about 95% of the objects, and they stay byte-identical to the PC game.
- **Rewrite:**
  - The serialized file headers' target platform, and `globalgamemanagers` (BuildSettings, PlayerSettings, platform-specific managers).
  - **Shaders:** D3D9 bytecode → HLSL/Cg → `psp2cgc` → GXP, with the Vita binding blobs. This reuses Butcher's `d3d9.py` translator and the Drifter builder's `psp2cgc.py` / `shader_bindings.py` / `shader_blob.py`.
  - **Textures:** downscale by 2 (the game is drawn for 1080p and the Vita is 960×544, so this is close to lossless at native resolution) and fix `pixelsPerUnit` on the sprites. Keep DXT where the Vita player takes it, and pad or resize NPOT textures as needed.
  - **Audio:** re-encode to a format the 5.3 Vita FMOD takes (Butcher and The Drifter encode HEVAG with their own encoder: `hevag.py`, `fsb5.py`). Stream the long clips and keep the short ones in memory.
- **Code:** compile the game's existing DLLs with the Vita toolchain. There is no API translation, only platform fixes done with Cecil: stub Steamworks.NET, port Huntdown's Rewired rules (see [Rewired](#rewired)) and move saves to `ux0:data/...`.
- **Packaging:** the Vita player `.self` and its modules, `param.sfo`, LiveArea, VPK. This is the Drifter builder's `package.py`.

Pros:

- No 3.3 GB editor import (Darkwood's first build spent about 35 minutes on that).
- No AssetRipper export losses.
- No Unity license or editor needed for the regular build.
- Rebuilds in minutes.

Cons: we must learn what the 5.3 Vita build writes differently. To learn it, use small reference projects built with the real 5.3.6p5 editor and Vita module: one texture, one sprite, one clip, one shader, one script. Then compare objects the way the Drifter builder's `check_*.py` scripts do. This is the same method the builder used, applied to a much smaller problem, because no YAML-to-binary conversion is needed.

### B. Same pipeline as the other ports, at 5.3.6p5 (fallback)

AssetRipper exports a 5.3.6p5 project, `shader_rules.py` (as in Butcher) replaces the placeholder shaders, and the 5.3.6p5 editor with the Vita module builds it. This is the proven route, but:

- **unigate** only knows the 2017.x-2018.2.x license checks. 5.3's `Unity.exe` needs new signatures for `HasLicense` / `IsLicensed` / `IsProLicensed`.
- AssetRipper's 5.x project export has had less testing than its 2018.2 one.
- The full import of 3.3 GB of assets costs time on every clean build.

Plan A needs the 5.3.6p5 editor anyway (for reference builds, IL2CPP or the Mono AOT compiler, CGIncludes and built-in resources). So B stays available if A stalls on a specific asset type.

### C. Upgrade to 2018.2.19f1, as Butcher did from 5.5 (fallback if the 5.3 player is the problem)

If the 5.3 player itself turns out too slow or too buggy, B targeting 2018.2.19f1 is a better fallback than B at 5.3. It is Butcher's route, from a version two releases older. It reuses everything: unigate as it is, `setup.py`, Butcher's `d3d9.py` and its 5.5 → 2018.2 assembly rewriter, the Compat/probe/`vita.py` tooling, Huntdown's Rewired rules, and the 2018.2 Vita performance numbers the other ports have measured. The costs:

- the 3.3 GB editor import;
- 5.3 → 5.5 API changes that Butcher's rewriter doesn't cover;
- behaviour changes in Animator, 2D physics, uGUI, particles and lit sprites (476 Lights with `Sprites/Diffuse`) that need checking across 49 levels;
- the editor-free builder probably won't help, since it stopped on Butcher's 5.5-serialized export.

**Decision point:** after step 3 (a level running on the 5.3 player), compare one busy fight with Butcher's measurements on 2018.2. Upgrade only if the 5.3 player is clearly slower or blocks on something 2018.2 fixes.

## Rewired

Huntdown already got Rewired working on the Vita (`huntdown-vita/tools/downgrade/compat/Rewired*.cs`, `rewriter/Patches.cs`, `asset_rules.py`), and this game is set up the same way:

- **Platform.** The game's `Rewired.InputManager.DetectPlatform` (in `Assembly-CSharp`) was compiled with `platform = Platform.Windows` hardcoded. Huntdown's `PatchRewiredPlatform` routes that store through `RewiredPlatform.Platform`, which returns `PSVita` (14) on `RuntimePlatform.PSP2`. This Rewired has the same enum (`PSVita = 14`). It is older than Huntdown's and has no `scriptingBackend` field, so only the `platform` half of the patch applies. Rewired_Core is obfuscated, but the patch is in the game's own assembly.
- **Native library.** With the platform set to PSVita, `GetPlatformSpecificAssemblyName` returns nothing, so Rewired doesn't look for `Rewired_Windows_Lib` and reads the pad through `UnityEngine.Input`. `globalgamemanagers` already has the axes it reads (`Joy1Axis1`-`Joy11Axis29`, 319 of them).
- **Controller map.** `resources.assets` has Rewired's own "Sony Playstation Vita" hardware map (path ID 2355, GUID `d2aef070-…`), which declares the Dual Analog Gamepad template (`83b427e4-…`). The game's Input Manager (path ID 2665) maps joysticks through that template and has no Vita map of its own. Huntdown needed a Vita copy of the template map because the template puts the Vita's L/R on Shoulder 2. Whether this game needs one depends on which template elements its actions use. Decode the map to check. The data has no type trees, so take the layout from the 2018.2 rip's YAML or from Rewired's field order.
- **Cost.** Huntdown measured Rewired at 3.3 ms a frame on the Vita through Unity Input, and cut it with `RewiredInput` (only the slot with the pad, its first 8 axes), `RewiredTrim` (keyboard and mouse off) and `RewiredDirect` (skip Rewired's frame and answer the game's reads directly). Bring the first two over unchanged. `RewiredDirect` is written for Huntdown's `GamePad` wrapper; this game calls `ReInput.players` directly (65 sites), so measure before porting it.
- **XInputDotNetPure.** The game's code doesn't call it, so it only needs to stay linkable.

## Open questions to settle first

1. **Scripting backend.** The 5.3.6 module supports IL2CPP (`UnityEditor.PSP2.Extensions.dll` has `PSP2Il2CppPlatformProvider`, `il2CppAssemblies.suprx`, and its own `Tools/il2cpp` with libil2cpp and `il2cpp-config-psp2.h`), as well as Mono AOT. Its manual (`PSVitaProjectSettings.html`) still documents only Mono AOT. Open: how fast 5.3's IL2CPP is on the Vita compared with 2018.2's, which the other ports have measured.
2. **Audio formats** the 5.3 Vita player's FMOD decodes (HEVAG for sure; is Vorbis decoded in software, and at what CPU cost?). The module ships `Tools/FSBTool/x64/vagconv2.dll`, as 2018.2's does.
3. **Memory.** The size of each level's data compared with the Vita's budget. 5.3.6 has the same `psp2MemoryExpansionMode` setting ("Memory Expansion Mode") that the 2018.2 ports set to +109 MB. Its manual also documents `PSVitaVideoPlayer.TransferMemToHeap()` (26 MB of physically contiguous memory, if the game plays no FMV), and says the Vita copies an NPOT compressed texture into a larger POT one, so NPOT textures should be uncompressed or resized to POT.
4. **Texture formats.** DXT on NPOT textures in the 5.3 Vita player, and the alignment rules.
5. **Licensing** for reference builds: can 5.3 run in batch mode with a Personal license, or does it need a unigate patch for 5.3?

## Steps

1. **Setup** (`tools/setup.py`, the same shape as the other ports): pinned downloads of the 5.3.6p5 editor and Vita module, extracted without installing (as the Drifter builder does for 2018.2), plus the PS Vita SDK 3.570 already in `C:\vitasdk`, UnityPy and Mono.Cecil.
2. **Reference builds.** A tiny 5.3.6p5 project built for the Vita: an empty scene, then one of each asset type. This answers questions 1-4 and gives byte-level references.
3. **Hello world.** Build the Vita player + a retargeted `level0` with stubbed code, to get the splash screen or first scene drawing on the console (or in Vita3K on green).
4. **Code.** Cecil passes for Steam, Rewired (Huntdown's `PatchRewiredPlatform`, `SkipEmptyJoystickAxes` and `RewiredTrim`) and saves, then IL2CPP (or AOT) for the game's DLLs.
5. **Shaders.** Port Butcher's `d3d9.py` from targeting 2018.2 to targeting 5.3 (no `glstate_matrix_mvp` rename this time). Translate only the shaders the materials use: `Sprites/*`, the stencil shaders, the image effects on the cameras, and whichever 2dxFX shaders are referenced.
6. **Textures and audio.** Halve the textures, re-encode and stream the audio, and budget memory per level.
7. **Play-through.** Level jump and autoplay flags as in Butcher (`-butcher-level`), a per-level load/fps/memory table, input mapping and PS button prompts (the game's own Sony sprites), saves.
8. **Performance.** Butcher is the template, since it is also a crowded 2D brawler: camera count, Animator cost, physics, AI.

## Repo layout (as in the other ports)

`build.py`, `tools/setup.py`, `tools/<retarget>/...`, `docs/{build,status,vita}.md`, `work/` and `builds/` git-ignored, no game files in the repository.

## Performance candidates to measure on the console

Collected during the Vita3K phase. Measure each on the console before changing anything.

- **Per-pixel lights.** The PSP2 build uses the PC's quality level (4 pixel lights). Every extra light is an add pass, and an extra draw per sprite, because Unity doesn't batch add passes. The pixel cost per pass:
  - Sprites/Diffuse: base pass 8 ALU and 1 texture read; spot add pass 21 ALU and 3 reads.
  - Pixel-Tint Diffuse: base pass 34 ALU and 1 read; spot add pass 47 ALU and 3 reads.

  Spot-heavy scenes: 5-2 has 31 spots, all Important. The options are built and switchable at run time through `lights.txt` (docs/lighting.md): `-mrb-lit onepass` (one draw per sprite, 39 / 56 cycles per pixel under four spots against 139 / 381 and five draws), `-mrb-lit tint`, `-mrb-lit vertex`, `-mrb-light-mode`, `-mrb-pixel-lights`, `-mrb-light-cull`, `-mrb-light-min`. To measure on the console.
- **Rewired** reads the pad through Unity's Input. Huntdown measured 3.3 ms a frame before its cuts; ours has RewiredInput, RewiredTrim and SkipUnityMouse. RewiredDirect isn't ported yet.
- **Texture memory.** CDRAM is full in every level, and textures spill into main memory (docs/memory.md).
- **CRT filter.** The DISPLAY option is kept and costs a full-screen pass.
- **The flashbang** full-screen ReadPixels is already skipped on the Vita.
