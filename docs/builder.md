# The editor-free builder

`tools/builder` builds the PS Vita player without the Unity editor: no editor install, no license, no asset import.
`pipeline.py build` (and so `build.py` and `pipeline.py all`) uses it; `--unity` builds with the editor instead.
[build.md](build.md) covers setup and the build as a whole.

```powershell
uv run tools/pipeline.py all                          # rip, project, build (the builder), package
uv run tools/lock.py run vita-build "<you>: <why>" --wait 3600 -- uv run tools/builder/make.py --out <folder> [--vpk <file>]
uv run tools/lock.py run vita-build "<you>: <why>" --wait 3600 -- uv run tools/builder/il2cpp.py
```

`make.py` is the builder alone, after the project stage. It builds into `work/builder/make/mrb-vita` by default and refuses an `--out` or `--vpk` in `builds/`, which is the pipeline's: `pipeline.py build` records whose build `builds/mrb-vita` is, and `package` and `vita.py install` read that record. `il2cpp.py` is the code step alone, with the same UnityEvent methods read from the game's data. Both share `work/builder` with the pipeline's builds, so both need the `vita-build` lock.

It reads Unity's files (the PS Vita player and module, IL2CPP, the class libraries, FSBTool, CGIncludes), which `tools/setup.py` extracts from Unity's two installers into `tools/external/unity-5.3.6p5`, and the PS Vita SDK.
`MRB_UNITY_DATA` names another Unity `Data` folder; an installed editor's works too.

## How it works

The game is built with Unity 5.3.6p5, the version the port keeps.
Every built-in class serializes the same on Windows and on the PS Vita: each has the same type hash in the game's files and in the editor's PS Vita build.
So the builder doesn't rebuild the game from the export, as the editor does.
It takes the game's own data files, object for object, and changes what the PS Vita and the port's rules change.
The rip and project stages run as before; the builder reads what they produce.

| What | How | Module |
|---|---|---|
| Data files | Read and written byte for byte (format 15, no type trees); objects through UnityPy's 5.3.6p5 release type trees. The header's platform becomes PSP2. | `serialized.py`, `objects.py` |
| MonoBehaviours | Through each script's field model, read from the game's assemblies with Mono.Cecil (huntdown's generator, adapted to 5.3). | `monobehaviour.py`, `typemodel/` |
| Which file is which asset | The game's textures and clips matched to the exported files by name, size, and pixels where names repeat. | `assetmap.py` |
| Textures | The project stage's image and PS Vita settings (the budget rules), imported as the editor does: format, power-of-two DXT only, mipmaps, alpha dilation. DXT with quicktex. | `textures.py` |
| Sprites | The game's sprites with the .meta's new rect, pivot, border and pixels per unit. The game's meshes stay. | `sprites.py` |
| Audio | HEVAG banks made by Unity's own FSBTool with Sony's encoder, from the PS Vita module. | `audio.py` |
| Shaders | The translated shaders (`work/shaders`, `work/shaders-gog` for GOG's) compiled with psp2cgc into 5.3's PS Vita text and program blob. | `shaders.py` |
| Scripts | MonoScripts renamed to `MRB.Game` and `MRB.Firstpass`, MrbCompat's added; MonoManager and RuntimeInitializeOnLoadManager list them. | `data.py` |
| Project rules | The splash videos left out, the two cameras that never clear set to clear, the characters loaded from `Resources/MrbPlayers` (and left out of the levels' preload lists), the PS Vita Rewired maps, the bypassed mixer effects. | `data.py` |
| Characters in ResourceManager | One `mrbplayers/<name>` entry per prefab, as the game lists its own Resources prefabs. Every object a prefab reaches that references others gets a dependency entry listing them, which `Resources.Load` uses to load them together: Unity's rule, which all 2,530 of the game's own entries follow. | `data.py` |
| Settings | PlayerSettings' power mode C (its one PS Vita field in the release data), the PSP2 graphics API, no screen-space shadows. `param.sfo` and `ApplicationInfo.cpp` carry the title, content ID, save quota and +109 MB memory mode. | `data.py`, `make.py`, `il2cpp.py` |
| Code | The editor's own steps, run directly: UnusedBytecodeStripper2, il2cpp.exe (`--emit-null-checks --enable-array-bounds-check`), psp2snc, psp2ld, MapFileParser. The stripper keeps the methods the game's UnityEvents call by name (`methods_pointedto_by_uievents.xml`): Menu's, `CanvasGroup.set_alpha`, `Animator.SetTrigger`, `EventSystem.SetSelectedGameObject`, read from the events' persistent calls as the editor does. | `il2cpp.py`, `data.py` |
| Layout | The player `.self`, `Media/`, the SDK's `sce_module`, `sce_sys` with `param.sfo`; the MrbClock plugin. | `make.py` |

Each release of the game has its own project-stage outputs: Steam's `work/managed` and `work/shaders`, GOG's `work/managed-gog` and `work/shaders-gog`. Each records the game it was made from (the hashes of `Assembly-CSharp.dll` and `globalgamemanagers`, in `.mrb-source.json`). The builder stops if the DLLs or shaders were made from another release than the game it reads, for example after a game update without a project run.

Caches in `work/builder`: imported textures, FSBTool banks, psp2cgc programs and compiled C++ objects, keyed by their inputs.
A rebuild redoes only what changed.

## Against the editor's build

The `check_*.py` scripts compare one kind of output with the editor's build of the same commit (its `Media` folder):

```powershell
uv run tools/builder/check_textures.py <editor build>/Media
uv run tools/builder/check_sprites.py <editor build>/Media
uv run tools/lock.py run vita-build "<you>: <why>" --wait 3600 -- uv run tools/builder/check_shaders.py <editor build>/Media
uv run tools/builder/check_serialized.py          # read and write back every game file
uv run tools/builder/check_objects.py             # every built-in object through its type tree
uv run tools/builder/check_monobehaviours.py      # every MonoBehaviour through its script's model
```

What they showed for master 04ff2ae (`mrb-vita-20261130-0823-f316e766.vpk`):

- **Code.** `global-metadata.dat`, `SymbolMap`, the `-resources.dat` files and `pthread.suprx` are byte-identical. `il2CppAssemblies.suprx` is 448 bytes off in 44.7 MB.
- **Textures.** Of 4,080, the uncompressed ones are byte-identical but for about 15 Image-type textures with alpha, where Unity fills the colour of transparent texels another way. DXT textures differ only by encoder.
- **Sprites.** 13,227 of 13,869 have the editor's fields. The rest differ by under 2 texels in their textureRect: the editor trims a tight sprite's rect to its new outline, and the builder keeps the game's meshes.
- **Audio.** FSBTool's banks are byte-identical to the editor's.
- **Shaders.** 460 of 464 programs are identical, but for psp2cgc's 4-byte hash of the source file's name; 101 of 103 texts are identical but for the program IDs.
- **Preload lists.** The levels' lists come out within a few entries of the editor's.
- **UI events.** The builder's `methods_pointedto_by_uievents.xml` lists every method the editor's does, and also PauseMenu's (Resume, RestartLevel, ReturnToMenu, LoadLastCheckpoint) and two more of Menu's. Those are events in the levels' pause menus. Keeping more methods only stops the stripper removing them.
- **Characters in ResourceManager.** The editor moves the eight prefabs into `resources.assets` and lists 283 of their objects as `mrbplayers/...` entries. The builder leaves them where the game has them, lists each prefab once, and adds dependency lists for 2,421 of their objects (above). In Vita3K, Level 1-1's character load matched the editor's build: from the preload to the level's start 4.3 s (builder) against 4.2 s (editor), the prefab ready in 28 ms against 23 ms.

The VPKs have the same 212 files. The builder's is about 3 MB bigger, because the characters' prefabs stay in the `sharedassets` files.

The builder is deterministic. Steam builds at 538e2ad and d714511, two commits that changed only docs and setup, gave the same VPK (sha256 `ffaf337a...`). At 22bb680, GOG's build compiled its shaders afresh (its shaders folder missed the cache), and every shader file came out byte-identical to the Steam build's.

## GOG against Steam

At 22bb680, a GOG build and a Steam build have the same 212 file names, except one pair (below). 155 files are identical. The 55 that differ follow the games' own differences:
- the code (`il2CppAssemblies.suprx`, `global-metadata.dat`, `SymbolMap`), because GOG's Assembly-CSharp differs in 9 methods;
- the 49 levels and `globalgamemanagers`, because GOG's differ;
- `sharedassets47` and `sharedassets48`, because GOG swaps the Credits and Loading scenes. Steam's 47 is GOG's 48, byte for byte. Steam's 48 is GOG's 47, except for the name of its `.resS` file inside it.

In Vita3K both play Level 1-1 with the bot (`-mrb-autoplay`) at a median 60 fps with no exceptions, as the editor's build does. In Level 3-1 they look the same at the same moment.

## What the editor still does that the builder doesn't

- **Surface shaders.** Pixel-Tint's `-mrb-lit tint` SubShader (LOD 250) is a Unity surface shader: only the editor's surface shader generator turns it into passes. The builder leaves it out, so `-mrb-lit tint` draws Pixel-Tint with the next SubShader, the one-pass one. The default (`onepass`) is unchanged.
- **`Particles/Alpha Blended Premultiply`.** The editor compiles Unity's own built-in source for it; the builder compiles the translation of the game's. Same look, other programs.
- **Shadow variants of `Legacy Shaders/Diffuse`** (`unity_builtin_extra`): the builder rebuilds the built-in shaders from the game's Direct3D 9 programs. Those have no native shadow-map variants, so the shader has 20 PS Vita programs where the editor's has 22. No light in the game casts shadows (all 476 have shadows off), so those variants never run.
- **Built-in deferred and prepass shaders** (`unity_builtin_extra`): the translator doesn't fit `Internal-DeferredReflections`, `CubeBlur` and the lighting passes, and the builder writes them without PS Vita programs. The PS Vita renders forward and never uses them.
- **Unity's tight-mesh outlines** for resized sprites: the builder keeps the game's own meshes, drawn from the full-size art.
