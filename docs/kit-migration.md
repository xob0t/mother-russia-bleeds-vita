# Migration to `vita-port-kit` and Unity 2018.2.19f1

Mother Russia Bleeds Vita has been migrated from its standalone Unity 5.3.6p5 pipeline onto [`vita-port-kit`](https://github.com/xob0t/vita-port-kit) (pinned at `59ac8d784e1dab85876b0cf9f699247646ab3952`) targeting **Unity 2018.2.19f1**, following `butcher-vita`'s Unity 5.x → 2018.2 pattern.

## Summary of changes

- **Kit scaffolding & license**: Added `port.toml`, `LICENSE` (GPL-3.0-or-later, required by `vita-port-kit`), `.gitattributes`, `VERSION`, updated `pyproject.toml`, and replaced standalone `build.py`, `tools/setup.py`, and console/lock/player runners with thin shims in `tools/downgrade/` and `tools/builder/`.
- **Pipeline (`tools/downgrade/pipeline.py`, `asset_rules.py`, `texture_rules.py`, `game_sprites.py`)**: Subclassed `vitakit.downgrade.pipeline.Pipeline` with `rip_version = 'source'` (AssetRipper 2.0.0 exports Unity 5.3.6p5; Unity 2018.2.19f1 upgrades `.meta` and scene files on import) and `[setup] vita = "editor"`. Preserved all MRB asset rules (budget textures & HEVAG audio, 299 sprite geometries, 9 bypassed mixers, Rewired Vita maps, camera clears, on-demand character prefabs, Vita prompt glyphs, custom `sharedassets0.assets` LiveArea with Steam CDN logo for GOG parity).
- **Rewriter & `MrbCompat` (`tools/downgrade/rewriter/`, `tools/downgrade/compat/`)**:
  - Replaced `Log`, `PerfClock`, `PowerWatch`, `PerfGc`, `PerfThreads`, `RewiredPlatform`, `ScreenMode`, and `Saves` boilerplate with `vita-port-kit` compat modules while bridging `Platform.cs` onto `ProbeFiles.Args` / `MrbFlags`.
  - Updated 5.3 → 2018.2 Unity APIs (`Light.alreadyLightmapped` → `Light.bakingOutput.isBaked`, `Renderer.useLightProbes` → `lightProbeUsage`, `Camera.hdr` → `allowHDR`, `Profiler.GetMonoHeapSize` → `GetMonoHeapSizeLong`, `CaptureScreenshot` → `ScreenCapture`, `EncodeToPNG` → `ImageConversion`, `ParticleSystem.main`/`.emission`/`.shape`).
  - Added Mono 2.0 → .NET 4.x save migration in `Saves.BindToType` (`VersionDeserializationBinder.BindToType`): remaps `EqualityComparer`1+DefaultComparer` from existing Unity 5.3 / PC `Savegame.nekro` files onto Unity 2018.2's runtime `EqualityComparer<T>.Default` (`EnumEqualityComparer`1`), preserving all stats, achievements, and unlocks in `ux0:data/MRB/Savegame.nekro`.
  - Kept `ReplaceMovieTexture` before kit retargeting (`PortBeforeRetarget`) so `SplashScreen`'s `MovieTexture.audioClip` / `duration` continue to work.
  - Scoped MRB-specific Cecil passes to `MRB.Game` so `Recovered.Firstpass` (`Assembly-CSharp-firstpass`) rewrites cleanly.
- **Shaders (`tools/shaders/shaderlab.py`, `tools/shaders/vita/MrbLit.cginc`)**: Upgraded builtin matrix renames (`UNITY_MATRIX_MVP` → `mul(unity_MatrixVP, unity_ObjectToWorld)`, `_Object2World` → `unity_ObjectToWorld`, `_World2Object` → `unity_WorldToObject`, `UnityObjectToClipPos`) so all 103 shaders (276 pass variants) compile under Unity 2018.2.19f1 with 0 errors.
- **Legacy cleanup**: Removed superseded standalone 5.3 `tools/compat/`, `tools/rewriter/`, `tools/pipeline/`, `tools/unity/`, `tools/native/`, and top-level runner scripts.

## Verification

- `uv run tools/setup.py doctor --license`: all checks `[ok]`.
- `uv run ruff check build.py tools/setup.py tools/downgrade tools/builder`: `All checks passed!`.
- `pipeline.py code --platform vita|windows`, `link --platform vita`, `project --platform vita|windows`: 0 problems.
- `pipeline.py build --platform vita` + `package --platform vita`: `DOWNGRADE_BUILD Succeeded errors=0 scenes=49`, `builds/mrb-2018.2.19f1-vita.vpk` (521 MB, matching 5.3 VPK size).
- `pipeline.py quickcode`: 89 s incremental C# / IL2CPP rebuild onto `builds/mrb-2018.2.19f1-vita`.
- **Real PS Vita (`192.168.1.151`, hard difficulty, autoplay)**:
  - Boot, clock boost (`444/222/222/166 MHz`), Rewired direct pad, save migration (5.3 `Savegame.nekro` → 2018.2 round-trip): **0 exceptions**.
  - Level 1-1: **59.5 fps** (`p50=16.4 ms`, `free_main=145 MB`, load 13.6 s); screenshots verified.
  - Multi-level sweep (`5-2`, `5-3`, `5-4`, `5-5`): **0 exceptions** across 483 log lines; `5-2` (`MRB_LIT_LIST`, 94 lights) 33.7 fps (load 16.4 s), `5-3` 44.0 fps (load 10.3 s), `5-5` 40.9 fps / 60.0 fps pre-crowd (load 8.7 s); screenshots verified.

## Optional follow-ups

- Profile `5-2` / `5-3` under `MRB_GFX_JOBS=off` vs `on` to see if graphics jobs help or hurt in 2018.2 compared to 5.3's numbers.
- Switch to editor-free `vitakit.builder` (`rip_version = 'target'`) once AssetRipper 2018.2 export parity is verified for MRB's sprite pivots/textures.
- Add optional PS Vita `[trophies]` in `port.toml`.
