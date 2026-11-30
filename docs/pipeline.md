# Pipeline

`uv run tools/pipeline.py all` builds `builds/mrb-vita.vpk` from the installed game (Steam's or GOG's, docs/build.md). It runs four stages, and each one can also run alone: `uv run tools/pipeline.py rip|project|build|package`. The build stage uses the editor-free builder (docs/builder.md); `--unity` builds with the 5.3.6p5 editor, as this file's "build" section describes. docs/build.md is the how-to; this file is the reference for the stages' rules.

Options:

- `--development` builds a development player.
- `--scenes N` builds only the first N scenes of the build settings, for a quick test build.
- `--force-rip` exports again even when the cached export is current.
- `--reuse-code` makes `project` take `work/managed` as it is, without running `tools/rewrite.py`. Use it while the code agents' sources don't compile.
- `--game DIR` (or `MRB_GAME`) points at another game folder: Steam's install is found by itself, then GOG's. GOG's release (told by its code) gets its own export, project, patched DLLs and shaders (`work/rip-5.3.6p5-gog`, `work/mrb-5.3.6p5-vita-gog`, `work/managed-gog`, `work/shaders-gog`).
- `--unity` builds with the editor instead of the builder.

From a git worktree, `work/`, `builds/` and `tools/external/` are the main checkout's, and the sources are the worktree's (docs/workflow.md). Run builds through `uv run tools/lock.py run vita-build ...`.

The game folder is only ever read. Outputs go to `work/` and `builds/`, and the logs to `work/logs/`: `assetripper.log`, `build-vita.log` (the editor's), and `tools/*.log`.

Code: `tools/pipeline.py` (command line), `tools/pipeline/` (`rip.py`, `project.py`, `build.py`, `common.py`, `progress.py`, `RenameAssemblies.cs`), `tools/unity/` (`MrbBuild.cs` is the build entry point; `MrbDiag.cs` is a diagnostic that lists HideFlags).

## rip

AssetRipper 2.0.0 runs headless, driven through its web API as in Butcher's pipeline. It exports the game as a Unity project serialized for **5.3.6p5**, the game's own version, into `work/rip-5.3.6p5/ExportedProject`. The settings are in `rip.RIP_SETTINGS`:

- DLL export without renaming.
- Dummy shaders.
- Native sprite sheets.
- PNG textures.

`mrb-rip.txt` holds a hash of the game's data files (names, sizes, dates), AssetRipper's executable and the settings. A rerun with the same hash does nothing. The hash leaves out `output_log.txt`, which the game rewrites on every PC run, so a run through `tools/run_player.py` no longer forces a re-export (and with it a full editor reimport). The export takes about 75 s and comes to 1.2 GB (9282 assets).

## project

The export is mirrored into `work/mrb-5.3.6p5-vita`, and the generated files (the overlay) are written over it. Files that didn't change keep their timestamps, so the editor reimports only what changed (Butcher's `sync_tree`). Every change to the project is one of the rules below, so a rerun regenerates the project from the export. The rules are in `tools/pipeline/project.py`, in this order.

### Plugins

- **Code.** If `tools/rewrite.py` exists, the stage runs `uv run tools/rewrite.py <game Managed> work/managed.new`, which replaces `work/managed` only when the run succeeds. The rewriter patches and renames the game DLLs and adds MrbCompat (docs/code.md). If it doesn't exist, `RenameAssemblies.cs` (Mono.Cecil) only renames the originals.
- **Names.** Unity reserves Assembly-CSharp names, so `Assembly-CSharp` becomes `MRB.Game` and `Assembly-CSharp-firstpass` becomes `MRB.Firstpass`. The names, the plugins left out and MrbCompat's GUID come from `tools/rewriter/assembly_names.py`.
- **Metas.** Each renamed DLL keeps the export's .meta of its original. Assets reference a DLL script by the DLL's GUID plus a fileID hashed from the namespace and class, never by assembly name. MrbCompat gets a new .meta with `COMPAT_GUID`.
- **Left out:** Assembly-UnityScript, Rewired_Windows_Lib, XInputDotNetPure, SonyNP, SonyPS4CommonDialog, and AssetRipper's System.Runtime.* facades. No asset or game assembly uses them. The export has no native plugins. The stage stops if the export has a plugin with no rule.
- **Script execution orders.** The game's `MonoScript.m_ExecutionOrder` values (2 classes in Assembly-CSharp, 2 in -firstpass, 1 in Rewired_Core) go into the plugins' .meta `executionOrder`, as the editor writes them for a DLL.
- **link.xml** keeps MRB.Game, MRB.Firstpass, Rewired_Core and MrbCompat whole under IL2CPP's stripping.

### Assets

- **Textures** follow the memory-budget agent's rules (`tools/budget/rules.py`, `sheet.py`; docs/memory.md), applied by `tools/pipeline/textures.py`.
  - Per texture: `rules.TextureInfo` → `rules.vita_texture_settings` → `sheet.transform_texture` if the plan changes the image → `sheet.apply_settings` on the .meta.
  - Pixel art goes to one texel per art pixel and is repacked. The wire fences and the blood (`rules.FULL_RES`) keep their size. Other painted art is halved, a sprite at a time, and repacked in 4x4 DXT blocks with a gutter when that gives a smaller texture (docs/memory.md, Repacking the halved sheets). Both are padded to power-of-two sides so the importer gives them DXT.
  - Before the rule, the single sprites whose pivot or rect the export lost get the game's, read from the installed game: 279 pivots and 20 rects (`tools/pipeline/game_sprites.py`; docs/memory.md, Sprite geometry). That geometry is part of a transformed image's cache key.
  - After the transform, maxTextureSize is raised to the image's size when the rule's estimate was below it, so the importer never scales a sprite texture a second time.
  - `tools/pipeline/sprite_audit.py` checks where every sprite lands against the game's data.
  - `tools/budget/repacktest.py` checks that the repacked halved sprites hold the in-place texels; `tools/budget/buildmem.py` gives two builds' texture memory per data file and per scene.
  - The facts behind `TextureInfo` (the art-scale test, about 20 minutes for all images) are cached in `work/budget-texinfo.json`, keyed by the image's size and date and the .meta's hash. A miss is seeded from the budget agent's `work/budget/artscale.json` when the sizes match.
  - Transformed images are cached in `work/budget-textures`.
  - Two worker processes at below-normal priority.
  - Why it matters: the 5.3 PSP2 importer gives DXT only to power-of-two textures (probed in `work/scratch/metaprobe`). NPOT textures come out ARGB32, and 3933 of the 3944 are NPOT. The first build, with nearly all textures uncompressed, ran out of memory at boot in Vita3K.
  - History: before the budget rules, this stage padded the DXT sprite sheets to power-of-two sizes and halved every texture. That build (2.2 GB unpacked) reached the title, the menus and the level select.
- **Audio** follows `rules.vita_audio_settings`, keyed by `BuildTargetGroup.PSP2 = 18` (probed):
  - Format HEVAG.
  - Clips of 30 s or longer stream; the rest stay compressed in memory, at 32 kHz at most.
- **wav headers.** AssetRipper wrote 89 of the 147 wav clips with RIFF and data sizes of 0, and FSBTool failed to decode all 89. The sizes are set from the file's length.
- **Shaders.** The rule uses the shader agent's `work/shaders/*.shader` and its `index.json` (shader name, asset name, source file and path ID per file).
  - Each translation overwrites the exported placeholder for the same asset, and the placeholder's .meta stays.
  - Placeholders are matched by asset name, because shader names repeat: three objects are `Sprites/Diffuse`.
  - AssetRipper names same-named assets in path ID order (`Sprites-Diffuse`, `Sprites-Diffuse_0`). The stage checks this against the game's materials and stops if the materials disagree (15 materials checked).
  - The 2dxFX shaders stay under `Assets/Resources`, as `Shader.Find` needs.
  - Only `Level 8-5` has a LookupFilter3D, and it is disabled there.
- **Duplicate object IDs.** In `GlobalObject.prefab`, AssetRipper gave two pairs of MonoBehaviours the same fileID. Unity then flagged them HideAndDontSave, and the build failed with "unsupported data on target platform".
  - The second document of each pair gets a new ID.
  - Each reference to the old ID goes to the document it meant, decided in this order:
    1. The document on the referrer's own GameObject.
    2. The expected kind: Selectable navigation means the Button, Graphic and text fields mean the Text.
    3. A shared word between the field name and the GameObject's name.
  - Anything still ambiguous stops the stage.
- **Rewired joystick maps.** The code agent's `rewired_assets.rewired_vita_maps` is applied to the export's text of `GlobalObject.prefab`, after the ID fix. It is not applied in place, so a rerun regenerates the file.
- **Splash videos left out.** `Assets/MovieTexture` (two Ogg Theora files) is dropped. The Vita player has no MovieTexture; the rewriter skips playback, and with the assets gone `SplashScreen` sees null movies and goes on to the menu.
- **Cameras that never clear.** Only the main cameras of `Level 4-4` and `Level 7-2` have `m_ClearFlags: 4` ("Don't Clear"); every other scene clears to solid black. On the Vita both scenes were black, HUD included, from the first frame to the last, while the game ran. The camera renders into a temporary target for its image effects, and on the Vita that target starts with whatever it held. The rule (`camera_clear_overlay`) sets both cameras to solid colour (2) with their black background. Sprites and particles don't write depth and the backgrounds cover the screen, so the picture is the PC's. The stage stops if the set of such scenes changes.
- **Characters on demand.** The code agent's `tools/rewriter/character_assets.add_to(exported, overlay, excluded)` moves the 8 character and spawn prefabs into `Assets/Resources/MrbPlayers` (same GUIDs) and clears the GameManager's 8 references in the 45 level scenes. The rewriter's `LoadCharactersOnDemand` then loads only the characters being played, which saves about 41 MB a level in a solo game (docs/code.md). It runs last among the scene rules, after the duplicate-ID and camera rules, because it works on their text of each scene.
- **PS Vita prompt art.** After the sync, the code agent's `tools/rewriter/prompt_assets.apply(project, exported)` redraws 13 textures in the project's `Assets/Texture2D` in place: the L1/R1/L2/R2/Options/R3 glyphs become the Vita's L and R, the front-touch icons for Life and Berserk, START and SELECT, and the move-list images (`EcranControls_PS4_<language>`, 7 languages) get the same glyphs. It works on the synced project, not on the export. Each run's sync restores the export's copies first, so every run redraws them, and the editor reimports these 13 textures in a few seconds.

### Settings and editor scripts

- `psp2SaveDataQuota` 10240, because the export's 0 is refused.
- `psp2PowerMode` 2 (power mode C).
- `apiCompatibilityLevel` 1 (.NET 2.0, for BinaryFormatter).
- `NetworkManager.asset`: `m_AssetToPrefab` is emptied.
  - The export lists 196 prefabs there (the legacy Network.Instantiate registry), although no prefab or scene has a NetworkView.
  - The build puts everything a global manager references into `globalgamemanagers.assets`, which the player loads whole at boot. That came to 2130 textures (555 MB), 1099 clips and 1689 GameObjects, and the Vita ran out of memory about 1 s after opening the file. The PC game's copy is 82 KB.
- `m_BuildTargetBatching`: a PSP2 entry with static and dynamic batching on, as the PC game has (its BuildSettings `enableDynamicBatching` is 1).
  - AssetRipper exports an empty list, so PSP2 fell back to dynamic batching off, and every sprite was its own draw. On the console, 30 of Level 4-3's 37 ms of "prerender" was that per-renderer work.
  - The entry (`- m_BuildTarget: PSP2`, `m_StaticBatching: 1`, `m_DynamicBatching: 1`) is what the 5.3.6p5 editor writes for `PlayerSettings.SetBatchingForPlatform(BuildTarget.PSP2, 1, 1)`, probed in a throwaway project. Build 18's globalgamemanagers reads `enableDynamicBatching: True`.
  - The stage stops if the export's list isn't empty.
- `QualitySettings.asset`: the PSP2 default quality level gets the Standalone level (5, "Fantastic": 4 pixel lights, vsync), as the PS4 build had.
  - The export gives PSP2 Unity's default for a new platform, level 2 ("Simple": 1 pixel light, no vsync). The game never sets a quality level.
  - With 1 pixel light, the scenes' other Auto lights fall back to vertex and SH lighting, which on a sprite quad lights only its four corners. In Vita3K, Level 8-4's lamps lit nothing until this rule was added.
  - Performance: 4 per-pixel lights mean up to 4 ForwardAdd passes for each lit sprite. If the console can't hold 60 fps, this is the setting to measure first.
- `tools/unity/*.cs` go into `Assets/Editor/MrbPipeline` with stable GUIDs.

## build

Without `--unity`, the builder makes `builds/mrb-vita` from the game's data files and this stage's project (docs/builder.md), in 2-3 minutes. The rest of this section is the editor's build (`--unity`):

`Unity.exe -batchmode -quit -nographics -buildTarget psp2 -projectPath work/mrb-5.3.6p5-vita -executeMethod MrbBuild.Vita -buildOutput builds/mrb-vita -titleId MRBV00001 [-development] [-sceneCount N]`

- `-buildTarget psp2` makes the first import target the Vita directly. Without it, the editor imports everything for Standalone and then again on the switch.
- `MrbBuild.Vita` sets:
  - PC Hosted subtarget, IL2CPP (`SetPropertyInt("ScriptingBackend")`), .NET 2.0.
  - Content ID `IV0000-MRBV00001_00-0000000000000000`, short title "MR Bleeds", versions 01.00.
  - Memory expansion +109 MB, Unity splash off.
  - IL2CPP null checks: `EditorUserBuildSettings.explicitNullChecks = true`, which makes the PSP2 build pass `--emit-null-checks` to il2cpp.
- `tools/pipeline/build.py` runs the editor with `IL2CPP_ADDITIONAL_ARGS=--enable-array-bounds-check`. The 5.3 PSP2 build enables bounds checks only for script-debugging builds.
- Why both: without them a null field read in the game's code is a raw read of page 0 and an index past an array's end reads or writes past it. Mono, which the PC game runs, throws NullReferenceException or IndexOutOfRangeException there and the game goes on; the console aborts. Vita3K answers page-0 reads with 0 and logs `Invalid read at 0x8 ...`: 500-900 of them per half sweep before the checks (Rewired's `set_keyboardEnabled`, `TraductionData.GetText`/`Language.GetData`, likely `Enemy.ManageAI`).
- The stage logs `IL2CPP safety checks: --emit-null-checks on, --enable-array-bounds-check on`, read from the editor's "Invoking il2cpp" line, and `MRB_BUILD start ... nullChecks=True il2cppArgs=...`. Il2CppAssemblies.suprx grew from 39.8 MB to 41.3 MB with them. The perf lead measures what they cost on the console.
- It builds the enabled scenes of the build settings (Menu first). The pipeline checks its `MRB_BUILD` lines and for the .self.
- The first import of a clean project takes about 60 minutes (27 of them texture and audio import). Changing the plugin DLLs reimports the 5270 animation clips, because they depend on script types.
- Only one editor may have the project open; the stage refuses to start when one does.
- The editor runs at below-normal priority (the PC is shared), and its tools inherit it.

## package

`tools/package_vpk.py builds/mrb-vita builds/mrb-vita.vpk`: the player .self becomes eboot.bin with the trial flag cleared, and host-only files are left out.

- The VPK is written to `builds/mrb-vita.new.vpk` and renamed over `builds/mrb-vita.vpk`, so each build's VPK is a new file.
- It also gets a versioned name, `builds/mrb-vita-<date>-<time>-<sha8>.vpk` (a hard link), and the newest 6 stay (several agents build). The stage logs the full sha256.
- Upload and install the versioned file, never `builds/mrb-vita.vpk` itself. A build that finished during an upload of `builds/mrb-vita.vpk` once left green with a file that mixed two builds, and the install failed.
- Packaging is deterministic: packaging the same `builds/mrb-vita` again gives the same sha256.

## Testing in Vita3K (green, instance 31)

```
scp builds/mrb-vita-<date>-<time>-<sha8>.vpk green:/opt/vita3k/apps/mrb-vita.vpk   # the versioned file; compare sha256sum on both ends
ssh green 'vita3k -n 31 shot /opt/vita3k/apps/mrb-vita.vpk 10 1'   # installs
ssh green 'cd /opt/vita3k/data/Vita3K/ux0/app/MRBV00001/Media/Modules && ln -sf il2CppAssemblies.suprx Il2CppAssemblies.suprx'
ssh green 'VITA3K_IMG=vita3k-headless-rw vita3k -n 31 shot MRBV00001 60 4'
```

The symlink is needed because Vita3K's filesystem is case-sensitive and the console's isn't. Redo it after every reinstall.
