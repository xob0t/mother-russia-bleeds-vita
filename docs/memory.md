# Memory

What each scene holds in memory on the PS Vita, the import rules that make it fit, and what the pipeline has to call.
The code is in `tools/budget/`; its outputs go to `work/budget/`.

## The budget

The 5.3.6p5 player was measured in Vita3K (instance 35, `tools/budget/budgettest.py`): IL2CPP, +109 MB memory expansion, one empty scene.
It starts with 309.5 MB of main memory (LPDDR), 89.4 MB of video memory (CDRAM) and 26 MB of physically contiguous memory free, 425 MB in all once `PSVitaVideoPlayer.TransferMemToHeap()` hands over the 26 MB.
The game plays no video on the Vita, so the port should make that call at startup.

From the 425 MB:

- 60 MB of managed heap. Butcher's levels measured 73-79 MB and Huntdown's 18-24 MB on the console. This game's scripts are closer to Huntdown's in size, so 60 MB leaves room.
- 30 MB for the engine apart from assets: render targets for the camera effects, FMOD and its stream buffers, the native side of GameObjects beyond their serialized size, and the game's code module (37 MB against the test's 33 MB).
- 85 MB kept free. Huntdown keeps about 195 MB free in a level and Butcher 165-185 MB. The margin also covers the gap between Vita3K's figures and the console's, which nobody has compared for the 5.3 player yet.

That leaves 250 MB a scene for assets: textures, audio held in memory, and every other object's serialized data.
The first 80 MB or so of textures go to CDRAM, and the rest spill into main memory.
Huntdown's levels do the same at 60 fps.

## Two facts the rules rest on

**The player allocates every texture at its power-of-two size.**
In the budget test, `Profiler.GetRuntimeMemorySize` and the drop in free CDRAM agreed on every texture:

- a 736x590 ARGB32 sheet took 4.00 MB, the same as a 1024x1024 one;
- a 1024x576 RGB24 background took 3.00 MB;
- the pipeline's current `Explosion`, 4096x2262 ARGB32, took 64 MB and went to main memory because CDRAM couldn't hold it.

The files on the memory card hold only width x height.

**The 5.3 PSP2 importer compresses only power-of-two textures.**
An NPOT texture comes out ARGB32 (RGB24 if DXT1 was asked) whatever format the .meta asks for.
The pipeline's metaprobe showed this first, and the budget test confirmed it on the game's own textures.

## Why the pipeline's first build is 4.6 GB

The first full build (`builds/mrb-vita.vpk`, read with UnityPy in `work/budget-vpk`) unpacks to 4.53 GB against the PC game's 3.3 GB.
`globalgamemanagers.assets.resS` alone is 1.44 GB, and 1.41 GB of that is 1,901 ARGB32 NPOT textures.
The sharedassets files have the same mix: `sharedassets28` is 169 MB of ARGB32 NPOT bear-boss sheets.

The causes:

1. NPOT textures are uncompressed, at 4 bytes a texel against DXT5's 1 or DXT1's half (see above). 3,936 of the game's 4,086 textures are NPOT.
2. "Half the power of two it fits in" is often barely a scale at all. A 612-wide sheet gets a 512 limit, which keeps 84% of its width. A 1,100-high one gets 1024, which keeps 93%.

Uncompressed at about half the area makes about twice the PC game's bytes.
In memory it is worse again, since each texture is allocated at its power-of-two size.
Under that rule every level would need 600-1,120 MB of textures (the `hlfnpt` column of `levels.py`).

The files are laid out differently from the PC game's, but that doesn't add size:

- In this build Unity put the textures that several scenes share into `globalgamemanagers.assets`: 1,779 of the 2,130 textures there are used by two or more scenes on the PC.
- The PC game kept them in the sharedassets file of the first scene that used them.
- Objects in that file load when something references them. Its PreloadData lists 18 objects.

Under the rules below, the build's texture data comes to about 0.71 GB, against 2.66 GB on the PC.

## Texture rule

`rules.vita_texture_settings(info)` returns the PSP2 override (`max_size`, `format`) and what the pipeline does to the image first: `prescale`, plus `canvas` meaning "pad to a power of two".
`sheet.transform_texture` does that work and rewrites the .meta to match.

Most of the game's sprites are pixel art drawn at 4x: blocks of 4x4 texels that share one colour.
`rules.art_scale` finds them, and `tools/budget/artscan.py` ran it on every exported image:

| Images | Drawn as |
|---|---|
| 2,822 | 4x pixel art |
| 112 | 2x pixel art |
| 1,146 | painted, or a sheet with at least one non-pixel-art frame (motion blur, glow) |

3,975 textures use Point filtering.

The rule, in order:

1. **Lookup tables and readable textures** (Colorful's LUTs under `Resources/instagram*`, `lofipalettes`, `misc`, `ui`; `isReadable`) stay as shipped.
2. **Textures used whole** (a material's, a RawImage's, a script field's `fileID: 2800000`; `rules.direct_texture_guids`) are halved. A POT one stays DXT. A plain NPOT one gets `nPOTScale` ToNearest and DXT. A sprite texture that is also used whole stays NPOT and uncompressed.
3. **4x pixel art** is divided by 4, which is exact: one texel per art pixel.
    - It stays uncompressed: ARGB32, or RGB24 if opaque.
    - Each sprite is cut out on its own 4x4 grid, because frames in one sheet sit on different grids.
    - The sheet is repacked whenever that gives a smaller power-of-two size.
    - Rects, borders, outlines and `spritePixelsToUnits` are divided by 4. The pivot moves so it stays on the same source texel. Sprites keep their size and place in the world.
4. **1x art up to 512 px on a side** (a sprite texture in which `art_scale` finds no 2x2 blocks: one texel per pixel on the PC) keeps its size, padded to a power of two and compressed as below, the PC game's own format (`rules.FULL_1X`, 419 textures).
    - Halving 1x art drops real pixels. `Lab_Rat` (the rats, 452x56) halved and scaled back up missed 3.4% of its drawn pixels by more than 48 levels in a channel; the user saw the rats as "very low-res" on the console (2026-11-27). Of the 1,085 1x textures the rule halved, 492 lose more than 5% of their drawn pixels that way.
    - Cost: 10-13 MB a scene (the table below has it; the console's free main memory was 139-178 MB in every level of build 28's long run, docs/perf.md). Up to 1024 px would be about 100 MB over the game, too much.
5. **Everything else** (painted art, 2x art, and 1x art above 512 px) is halved and padded to a power of two with transparent texels on the right and at the top, then compressed: DXT1 if it shipped DXT1 or RGB24, DXT5 otherwise.
    - Sprite rects count from the bottom-left, so they don't move.
    - Optionally (`quarter_fx`), the painted effect sheets in `rules.QUARTER_SIZE` are quartered instead.
6. A single sprite (`spriteMode 1`) becomes `spriteMode 2` with one sprite at file ID 21300000, the ID Unity gives a single sprite, so references still resolve.

### Sprite geometry: where each sprite lands

The player draws a sprite's texel u at world x = (u - pivot) / pixelsPerUnit. Four things in the pipeline moved sprites off the game's place. Three of them were still in master on 2026-11-28. `tools/pipeline/sprite_audit.py` (below) found and measured them.

1. **Single sprites lost their pivot.** AssetRipper 2.0.0 writes every single-sprite texture (`spriteMode 1`) with `spritePivot: {x: 0.5, y: 0.5}`. A 5.3 Sprite has no `m_Pivot` field (it came in 5.4.2). Its pivot is in `m_Offset`, the rect's centre less the pivot in pixels, so pivot = 0.5 + offset / size. 279 of the export's 1,872 single sprites have another pivot in the game:
    - Held weapons: the `*TakenSprite` and `*_Taken` sprites have their pivot at the handle (`BatteTakenSprite` x 0.10: 77 source pixels from the middle).
    - Level 1-1's lab door glass (`Labovitre1`-`3`), Level 5-2's slanted glass door (`Vitre1_2`) and many props are pivoted at the bottom centre, so they were drawn half their height too low. The 5-2 screenshot with the door's light-blue lower panel below the floor (`docs/img/list8/52-list8-vs-list.jpg`) is of build 0a4f8dc, from before the fix.
    - Thrown heads (`*_TETE_Taken`), the characters' pick-up and ground-punched poses, bullets, the rope descents.

    PR #5 (2026-11-27) put these into a table, `sprite_pivots.json`.
2. **Single sprites lost their rect.** The game's import scaled 20 textures larger than its maxTextureSize down to it. That left their sprite a fraction of a texel short of the texture: `Paralax` is 2041.69 of 2048 texels wide (pixelsPerUnit 53.17). Others: `Voitures`, `Pont`, `Payage_Montagnes`, the `Grillage` fences, `Horizon`, `Tunnel_Ventilo1`-`3`, `PortesFermeesRefectoire`. The export draws the whole texture with its pivot in the middle of it, up to 3 source pixels off, and draws the extra texel columns at the edge. A pivot table can't express a rect.
3. **The importer shrank 19 transformed textures a second time.** `rules.vita_texture_settings` sets the PSP2 maxTextureSize from its estimate of the transformed image, and the estimate assumes the pixel-art sheet is repacked. `sheet.transform_texture` keeps a sheet in place when repacking gives no smaller power-of-two area: `Batte` stays 244x14 in place instead of 128x32 packed, under a max size of 128. Unity then scaled the image down to the max size, and every sprite's rect and pixelsPerUnit with it (`Batte` at 1/8 instead of 1/4, `Rat_Course` at 1/12.8). That rounded the rects and resampled the art.
    - Affected: `Batte`, `Kalash`, `Rat_Course`, `NuageGaz`, `Dealeuse_Chute1`-`4`, `Voyou_FatalityBoris1`-`3`, `Robotnik_Supplie*`, `Cochon2`, `FigurantGardien*`, `Djunkie_Chute4`, `Porc_Grounpunched1`.
    - 80 sprites, up to 23 source pixels off and visibly blurred.
4. **Halved sheets had half-texel rects.** Painted art was halved as a whole sheet with its rects divided by 2, so a sprite at an odd source x got a rect at x.5. The importer rounds such a sprite's texture rect outward into the neighbouring frame. That drew a line of the other frame's texels along the sprite's edge (Level 5-4's door `Portes_4` got a full outline; pipe smoke and blood got lines) and left the sprite up to a source pixel off.

The fixes are in the project stage (`tools/pipeline/textures.py`):

- **The game's sprite data.** `tools/pipeline/game_sprites.py` reads every Sprite of the installed game with UnityPy in a few seconds and caches the result in `work/game-sprites.json`, keyed by the game's files and the export's stamp.
    - It matches the export's textures by name and size; 2 are told apart by their pixels.
    - Before the texture rule, each single sprite whose rect or pivot isn't the game's gets the game's values: alignment 9 and `spritePivot` (279 sprites), or a `spriteMode 2` sprite with the game's rect at file ID 21300000 (20 sprites).
    - It also compares the pivot texels of the 12,072 sheet sprites with the game's. All match.
    - It replaces the hand-kept `sprite_pivots.json`.
- **maxTextureSize follows the image.** After the transform, maxTextureSize is raised to the transformed image's larger side when it was below it (`textures.fit_max_size`). That applies to 21 textures; in master's build the audit found the sprites of 19 of them moved. Together they take about 1 MB more (`NuageGaz` 0.4 MB, the rest under 0.1 MB each).
    - The plan's size and bytes now come from the image as written, so the stage's log total is the transformed images' (1,052 MB), not the rule's estimate (1,062 MB).
    - The stage stops if a texture meant for DXT would be non-power-of-two (the importer would write it ARGB32, at 4-8 times the memory), or if a transformed one were above 4,096.
- **Halved sheets are cut a sprite at a time,** like the pixel art (`sheet._per_sprite(painted=True)`):
    - each sprite on the texture's own 2x2 grid, with the texels outside its rect transparent before the box filter;
    - rects on whole texels, the pivot on the same source texel;
    - sheets stay in place, at the whole sheet's size / 2 and always padded to a power of two;
    - a sheet is repacked only when two widened rects would overlap: 15 painted sheets (`Anime_PluieVitres`, `ChefDealeuse_SlashPunch3`, `Chimiste_Speak`, `ChuteDechets`, `FeuCamp`, `Flammes`, `Fumee_Sol`, `Leader_IdleKalash`, `Leader_SpeakKalash`, `Move_ArmeCoup`, `Move_ArmeRamasse`, `NeonLogo`, `Neons6`, `Table_Destruction`, `TonneauxFeu`).

  All textures, counted once per data file at their power-of-two size, read from the builds: 1,050.5 MB in master's build, 1,048.3 MB in this branch's. The fits add about 1 MB; the 15 repacked sheets come out smaller (`Move_ArmeCoup` 1.5 MB, `FeuCamp` and `ChuteDechets` 0.5 MB each). Repacking every halved sheet whenever that is smaller, as the pixel art is, would save about 115 MB more (`Explosion2` would go from 8 to 2 MB). That isn't done here because it changes the budget.

`-mrb-pivot-test` (docs/diag.md) takes the same pictures of a held weapon, the 1-1 glass and a rat on the PC copy and on the console.

#### The audit

`uv run tools/pipeline/sprite_audit.py [--build <dir or VPK> | --project | --export]` checks every sprite of the game (13,944) against the port:

1. For each Sprite it draws the texels of its texture rect in the world the way the player does, on the game's texel grid. It does this twice: from the game's own data (the Steam release, read only) and from the build's data. With `--project` the second side is the .metas and PNGs this checkout's project stage writes, as the importer reads them.
2. It finds the whole-pixel shift that best lines up the two drawings: the least squared difference of premultiplied colour and alpha inside the game's rect, searched within 3 pixels of the difference between the two alpha centres. A shift of 0 means the sprite is within half a source pixel of the game's place.
3. It also reports how far the port draws beyond the game's outline (`grows`) and the share of texels whose alpha differs (`differs`, which catches wrong scale and stray edges).
4. Each misplaced sprite gets a cause:
    - the export's .meta disagrees with the game's data;
    - the importer scaled the texture (pixelsPerUnit isn't the game's divided by 1, 2 or 4);
    - the texture rule moved it.

The numbers for every sprite go to `work/sprite-audit/<target>.json`. The game side takes about 3 minutes, a build about 15.

| Target | Off by more than half a source px | Not explained | By cause | Drawn more than 8 px past the game's outline |
|---|--:|--:|---|--:|
| the export as AssetRipper wrote it | 285 | 285 | the single sprites' lost pivots and rects | |
| master's build (`mrb-vita-20261128-0131-07c53a52`, commit 91605d8, PR #5 in) | 200 | 94 | 80 importer shrank it (up to 23 px), 9 halved sheets (1-17 px), 5 single-sprite rects (1-2 px); 103 within the halving, 3 redrawn button art | 28 |
| this branch, `--project` | 76 | 0 | 76 within the halving | 4 |
| this branch's build (`mrb-vita-20261128-0750-9948b4cf`, commit 5e305f9) | 114 | 0 | 111 within the halving, 3 redrawn button art | 8 |

The 8 sprites that still draw past the game's outline in this branch's build are all in place (shift 0):
- `Crampe-Fat_0`-`3`: the game has two textures of that name with the same sprite names and rects (a lit and a dark version), and the audit pairs across them.
- `Vitre1_2` and `Vitre_Reflets_5`: translucent glass whose alpha crosses 128 a few texels lower after halving.
- `BossFouet_4` and `Vitres_6`: soft, blurred art whose faint edges cross 128 after DXT.

On 1/2 art one texel covers 2 source pixels, so its point-sampled texels can line up best 1 source pixel either way. The audit counts such a shift as the halving's only when the port lines up at 0 with the game's own texels halved the ideal way: a 2x2 box filter on the texture's grid, with nothing from outside the sprite's rect. An off-by-one in the cut would fail that test: in master's build 3 of the halved sprites fail it (half-texel rects). It also lists the 1-px shifts by axis and sign. In this branch's build they are x -1: 29, x +1: 56, y -1: 25, y +1: 13, against 25, 55, 19, 12 in master's. All 111 line up at 0 with the ideal halving, so the lean toward x +1 comes from halving these sprites on a 2x2 grid, not from the cut. The pixel art at 1/4 lines up exactly. The button art that `rewriter/prompt_assets.py` redraws for the PS Vita (`L2`, `R2`, `Options`) differs on purpose.

Pictures (game | master | this branch, each sprite drawn from the build's data at the game's scale, the game's outline in cyan): `docs/img/sprite-alignment/sprites-shrunk.png` (the rat, bat and rifle the importer shrank), `sprites-doors.png` (the 1-1 and 5-2 glass, the 5-4 door), `sprites-smoke.png`. In the game, Vita3K, instance 34: `52-doors.png` (Level 5-2's doors on the console before PR #5, the PC game, master and this branch).

Why uncompressed for the 4x art: at 1/4 it costs the same memory as DXT5 at 1/2 (`art` and `hlfdxt` in the table below), and it is exact.

DXT's errors were measured on 80 random 4x sheets (`tools/budget/dxtquality.py`), counting art pixels off by more than 24 levels in a channel:

| Option | Median art pixels off by >24 | Median PSNR |
|---|--:|--:|
| DXT5 at 1/4 | 7.4% (worst sheet 91%) | 28.6 dB |
| DXT5 at 1/2 | 1.4% | 35 dB |

Rendered in Vita3K at the game's scale:

- DXT5 at 1/4 differs from the exact 1/4 sheet on 4-8% of drawn pixels, with blood and skin shades visibly off.
- DXT5 at 1/2 differs on 0.3-2%.
- The pipeline's current half-by-maxTextureSize differs on 7-16%: the non-integer scale with Point filtering makes art pixels uneven in width.

The 2x art goes the painted way because uncompressed at 1/2 would cost 4-6 times DXT, and the PC game already had it as DXT.

All textures under each option (power-of-two allocation):

| Option | MB |
|---|--:|
| PC as shipped | 2,724 |
| Current pipeline (half-npot) | 6,071 |
| All DXT at 1/2 (half-dxt) | 1,099 |
| Proposed (art) | 1,031 |
| Pixel art DXT5 at 1/4 (art-dxt) | 495 |

### Checked with the editor

The budget test imported six of the game's textures under four options, built for the PS Vita, and read the build back with UnityPy (`budgettest.py check`). All 24 came out at the size and format the rule predicts: "all as the rule says".

The four options:

- `art`: the proposed rule;
- `art-dxt`: pixel art DXT5 at 1/4;
- `half-dxt`: all DXT at 1/2;
- `half-npot`: the pipeline's current rule.

The six textures:

- `Chimiste_Idle1`, 4x art, shipped DXT5;
- `Kozli_FatalityNatasha1`, 4x art, ARGB32;
- `Molotov`, a 4x effect;
- `Explosion`, painted, 6020x3324;
- `Background_Level_0_Tutorial`, painted, DXT1;
- `Level4_Frigo1`, painted, RGB24.

In Vita3K the four options' sprites drew at the same size and place, the repacked `Molotov` and `Kozli` sheets included (best alignment offset (0,0)).
`work/budget/sheettest.py` scales each repacked sprite back up and compares it with the original rect: 0% of texels differ on five sheets.

## Audio rule

`rules.vita_audio_settings(clip)` sets HEVAG for every clip:

- Clips of 30 s or longer stream: the music and the long ambiences, 56 clips. Butcher measured about 35 ms on the main thread each time an AudioSource opens a streamed clip, so short loops don't stream.
- Shorter clips stay compressed in memory, at 32 kHz at most (`sampleRateSetting` 2).

The 5.3 PSP2 importer writes PCM, Vorbis, MP3, ADPCM and HEVAG as asked (`budgettest.py audio`). It refuses VAG ("Encoder for chosen format is not supported on this platform").
That differs from 2018.2, where Huntdown and The Drifter found every clip encoded as HEVAG and The Drifter found the player unable to decode Vorbis.
Whether the 5.3 player decodes Vorbis or MP3, and at what CPU cost on the 444 MHz cores, hasn't been measured.
HEVAG is the Vita's own ADPCM. Huntdown keeps 3,796 HEVAG clips in memory at 60 fps and The Drifter 9,000, so the rule uses it.
A 10.6 s stereo 48 kHz clip came to 583 KB as HEVAG, 389 KB at 32 kHz, 574 KB as ADPCM and 2,040 KB as PCM.

Audio memory is the same in every scene: 36-38 MB.
Toolbox loads `Resources/Soundbank` at startup and keeps it, and its 1,097 clips (17.9 minutes, all with preloadAudioData) are 36 MB as HEVAG at 32 kHz.
The PC game decompresses them on load into 186 MB of PCM.
Each level adds 0-2 MB of its own clips, plus 1-7 streamed tracks at about 64 KB each while they play.

## Per scene

`uv run tools/budget/levels.py` writes `work/budget/levels.csv` and `work/budget/textures.csv` (every texture: rule, size, format, MB).
A scene's assets are:

- its level file and its sharedassets file;
- what its PreloadData lists in other files;
- the persistent set: GlobalObject, Soundbank, PlayerUI, BloodEmitter, GroundImpact and Bodies, followed through MonoBehaviour fields by a raw PPtr scan, so it may count a few LUTs too many;
- the Loading scene, which each level merges into.

All figures are MB. "Other" is the serialized size of every other object, a lower bound for its memory.

| # | Scene | What it is | Textures | PC textures | Vita textures | PC audio | Vita audio | Other | Vita total |
|---|---|---|--:|--:|--:|--:|--:|--:|--:|
| - | persistent | GlobalObject, Soundbank, PlayerUI, ... | 398 | 53.5 | 30.8 | 186.4 | 36.1 | 3.6 | 70.5 |
| 0 | Menu | main menu | 485 | 111.7 | 57.7 | 206.6 | 36.1 | 8.1 | 101.8 |
| 1 | Tutorial | tutorial | 844 | 318.4 | 153.5 | 187.8 | 36.3 | 8.8 | 198.7 |
| 2 | Level 0-1 | prologue arena (fight club) | 1007 | 377.8 | 143.1 | 189.9 | 38.4 | 9.7 | 191.2 |
| 3 | Level 1-Intro | chapter 1 intro (cutscene) | 751 | 225.7 | 108.6 | 188.1 | 37.4 | 7.9 | 153.9 |
| 4 | Level 1-1 | chapter 1 stage 1 | 1012 | 326.3 | 149.3 | 188.1 | 36.4 | 9.7 | 195.4 |
| 5 | Level 1-2 | chapter 1 stage 2 | 1013 | 380.4 | 159.0 | 187.8 | 36.3 | 9.6 | 204.9 |
| 6 | Level 1-3 | chapter 1 boss | 858 | 303.3 | 151.6 | 190.3 | 36.8 | 9.0 | 197.4 |
| 7 | Level 2-1 | chapter 2 stage 1 | 1110 | 445.7 | 171.4 | 187.8 | 37.3 | 10.3 | 219.0 |
| 8 | Level 2-2 | chapter 2 stage 2 | 1157 | 463.2 | 166.4 | 187.8 | 36.3 | 10.7 | 213.4 |
| 9 | Level 2-3 | chapter 2 bosses | 870 | 296.7 | 140.5 | 187.8 | 37.1 | 8.8 | 186.4 |
| 10 | Level 3-1 | chapter 3 stage 1 | 1163 | 462.0 | 160.6 | 187.8 | 36.3 | 10.8 | 207.7 |
| 11 | Level 3-2 | chapter 3 stage 2 | 990 | 412.2 | 143.2 | 191.1 | 37.0 | 9.5 | 189.8 |
| 12 | Level 3-3 | chapter 3 stage 3 | 1055 | 380.9 | 153.8 | 187.8 | 36.3 | 10.2 | 200.3 |
| 13 | Level 3-4 | chapter 3 boss (pool) | 1015 | 360.7 | 158.8 | 189.7 | 36.7 | 9.8 | 205.3 |
| 14 | Level 4-1 | chapter 4 stage 1 | 911 | 352.3 | 130.2 | 193.2 | 37.4 | 9.1 | 176.8 |
| 15 | Level 4-2 | chapter 4 stage 2 | 1030 | 370.4 | 160.4 | 188.0 | 36.4 | 9.8 | 206.6 |
| 16 | Level 4-3 | chapter 4 stage 3 | 1057 | 396.8 | 174.2 | 190.3 | 38.0 | 10.2 | 222.4 |
| 17 | Level 4-4 | chapter 4 boss (train) | 960 | 328.5 | 145.2 | 189.9 | 36.7 | 9.6 | 191.5 |
| 18 | Level 5-1 | chapter 5 stage 1 | 828 | 336.6 | 120.2 | 188.0 | 36.4 | 8.5 | 165.0 |
| 19 | Level 5-2 | chapter 5 stage 2 | 1078 | 518.6 | 158.5 | 188.6 | 36.5 | 10.0 | 205.0 |
| 20 | Level 5-3 | chapter 5 stage 3 | 885 | 316.4 | 135.2 | 189.6 | 36.7 | 9.2 | 181.1 |
| 21 | Level 5-4 | chapter 5 stage 4 | 1010 | 482.0 | 152.1 | 189.2 | 36.6 | 9.6 | 198.3 |
| 22 | Level 5-5 | chapter 5 boss (butcher) | 920 | 340.7 | 147.7 | 192.7 | 37.3 | 9.5 | 194.4 |
| 23 | Level 6-1 | chapter 6 stage 1 | 1138 | 421.5 | 175.2 | 187.8 | 36.3 | 10.8 | 222.3 |
| 24 | Level 6-2 | chapter 6 stage 2 | 1086 | 367.6 | 164.4 | 187.8 | 36.3 | 10.6 | 211.4 |
| 25 | Level 6-3 | chapter 6 boss (tyrant) | 920 | 322.9 | 144.8 | 188.1 | 36.4 | 9.2 | 190.4 |
| 26 | Level 7-1 | chapter 7 stage 1 | 988 | 421.4 | 148.7 | 188.5 | 37.1 | 9.6 | 195.4 |
| 27 | Level 7-2 | chapter 7 stage 2 | 815 | 249.7 | 114.3 | 188.4 | 36.4 | 8.4 | 159.2 |
| 28 | Level 7-3 | chapter 7 arena + boss | 1002 | 366.6 | 166.9 | 193.8 | 37.5 | 10.6 | 215.0 |
| 29 | Level 7-4 | chapter 7 ending (cutscene) | 762 | 248.9 | 113.0 | 190.4 | 36.8 | 8.4 | 158.1 |
| 30 | Level 8-1 | chapter 8 stage 1 | 1137 | 441.5 | 165.7 | 194.8 | 37.0 | 10.9 | 213.6 |
| 31 | Level 8-2 | chapter 8 stage 2 | 1068 | 436.9 | 161.7 | 189.8 | 36.7 | 10.4 | 208.8 |
| 32 | Level 8-3 | chapter 8 stage 3 | 1029 | 412.6 | 150.9 | 187.8 | 36.3 | 9.9 | 197.1 |
| 33 | Level 8-4 | chapter 8 stage 4 | 1152 | 460.3 | 167.1 | 189.5 | 36.7 | 11.1 | 215.0 |
| 34 | Level 8-5 | chapter 8 Nekro room | 856 | 335.9 | 152.3 | 216.5 | 36.6 | 10.0 | 198.9 |
| 35 | Level 8-6 | ending (cutscene) | 758 | 226.9 | 108.9 | 208.0 | 36.3 | 8.0 | 153.2 |
| 36 | Survival 0 | survival arena 0 | 993 | 311.6 | 137.9 | 187.8 | 37.2 | 9.6 | 184.6 |
| 37 | Survival 1 | survival arena 1 | 1054 | 357.8 | 153.6 | 187.8 | 36.3 | 10.4 | 200.3 |
| 38 | Survival 2 | survival arena 2 | 1021 | 425.1 | 152.0 | 187.8 | 36.3 | 9.9 | 198.2 |
| 39 | Survival 3 | survival arena 3 | 1005 | 425.7 | 138.4 | 187.8 | 36.3 | 9.8 | 184.5 |
| 40 | Survival 4 | survival arena 4 | 1063 | 402.5 | 176.5 | 190.3 | 38.0 | 10.2 | 224.7 |
| 41 | Survival 5 | survival arena 5 | 1039 | 495.6 | 154.6 | 187.8 | 36.3 | 10.0 | 200.9 |
| 42 | Survival 6 | survival arena 6 | 997 | 353.8 | 149.0 | 220.4 | 36.3 | 9.8 | 195.1 |
| 43 | Survival 7 | survival arena 7 | 960 | 302.5 | 134.1 | 187.8 | 36.3 | 9.6 | 179.9 |
| 44 | Survival 8 | survival arena 8 | 987 | 392.2 | 144.9 | 187.8 | 36.3 | 9.5 | 190.8 |
| 45 | Survival 9 | survival arena 9 | 813 | 257.3 | 116.2 | 187.8 | 36.3 | 8.8 | 161.3 |
| 46 | EndScore | score screen (additive) | 472 | 120.6 | 49.6 | 187.1 | 36.5 | 3.9 | 90.0 |
| 47 | Credits | credits | 426 | 74.2 | 36.9 | 206.7 | 36.1 | 3.8 | 76.8 |
| 48 | Loading | loading screen (stays, merged) | 425 | 73.2 | 36.4 | 186.5 | 36.1 | 3.8 | 76.3 |

Every scene fits the 250 MB.
The heaviest are Survival 4 (225 MB), Level 4-3 (222), Level 6-1 (222), Level 2-1 (219), Level 7-3 (215) and Level 8-4 (215).
The 1x rule (rule 4, 2026-11-27) added 10-13 MB to every scene (Survival 4 was 212 MB before it).

Their biggest textures:

- Survival 4 and Level 4-3: `Explosion2`, 8 MB.
- Level 6-1: `Explosion`, 8 MB, and `TasFlammes`.
- Level 2-1: `MurReflets`, 8 MB.
- Level 7-3: the bear boss's painted sheets, `Ours_*`, 4 MB each.

Textures alone come to 109-176 MB a level, so 30-95 MB of them sit in main memory once CDRAM is full.

### If a level doesn't fit on the console

In order of cost to the picture:

1. `--quarter-fx`, the painted effect sheets at 1/4: `Explosion`, `Explosion2`, `Molotov`, `TonneauxFeu`, `TasFlammes`, `TasDechets`, `ChuteDechets`, `Table_Destruction`, `BossMachine1_Reflets` and `Anime_PluieVitres`. That takes 6 MB off Levels 4-3, 6-1 and Survival 4. Level 2-1 becomes the worst at 219 MB.
2. Mono sound effects. `forceToMono` on the Soundbank's clips takes 36 MB down to 18 MB in every scene.
3. GlobalObject keeps all 16 controller screens (`EcranControls_*`: Xbox and PS4 in 8 languages) (7 MB on the Vita) and the menu backgrounds (3.5 MB) loaded in every level. The PS4 ones for the chosen language are enough.
4. Pixel art as DXT5 at 1/4 (`art-dxt`) saves 18-59 MB a level, at the cost of the DXT errors measured above.

## What the pipeline must call

In `tools/pipeline/project.py`, `texture_overlay` replaces its PSP2 entry with:

```python
import sys; sys.path.insert(0, 'tools/budget')
import rules, sheet
direct = rules.direct_texture_guids(exported / 'Assets')          # once
info = sheet.texture_info(rel_path, image, meta_text, direct)       # rel_path: 'Texture2D/Foo.png'
plan = rules.vita_texture_settings(info)                            # quarter_fx=True for the cut above
if plan.transforms_image:
    image, meta_text = sheet.transform_texture(image, meta_text, plan, image_stem)
    # write the new PNG into the overlay too (same path); its .meta keeps its GUID and file IDs
meta_text = sheet.apply_settings(meta_text, plan)                  # PSP2 buildTargetSettings (+ nPOTScale)
```

- `sheet.texture_info` runs the art test on the image and on each sprite, about 0.1-2 s an image and 20 minutes for all 4,080 with 2 processes. Cache its result by the image's and the .meta's hash, as `artscan.py` caches into `work/budget/artscale.json`. Run at most 2 worker processes, at below-normal priority.
- The overlay changes the PNG and the .meta of 3,900 textures. The project's first import afterwards reimports them, and it is faster than now, because the images are 4 to 16 times smaller.

`audio_overlay` replaces its PSP2 entry with:

```python
rules.vita_audio_settings(rules.ClipInfo(path, seconds, channels, frequency)).meta_entry()
```

The difference from today's entry: `sampleRateSetting 2` at 32 kHz for clips above 32 kHz.

The code agent should call `PSVitaVideoPlayer.TransferMemToHeap()` once at startup (MrbCompat).

On the first console run, log `PSVita.Diagnostics.GetFreeMemoryLPDDR/CDRAM` in the menu and in Survival 4, Levels 4-3, 6-1 and 7-3, and set this budget against them.
