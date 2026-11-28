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
    - The wire fences and the blood (`rules.FULL_RES`, 7 textures) keep their size too, whatever their size, cut a sprite at a time and repacked when that is smaller (2026-11-29; below, The fences and the blood at full resolution).
    - Halving 1x art drops real pixels. `Lab_Rat` (the rats, 452x56) halved and scaled back up missed 3.4% of its drawn pixels by more than 48 levels in a channel; the user saw the rats as "very low-res" on the console (2026-11-27). Of the 1,085 1x textures the rule halved, 492 lose more than 5% of their drawn pixels that way.
    - Cost: 10-13 MB a scene (the table below has it; the console's free main memory was 139-178 MB in every level of build 28's long run, docs/perf.md). Up to 1024 px would be about 100 MB over the game, too much.
5. **Everything else** (painted art, 2x art, and 1x art above 512 px) is halved and padded to a power of two with transparent texels on the right and at the top, then compressed: DXT1 if it shipped DXT1 or RGB24, DXT5 otherwise.
    - Each sprite is cut out on its own (below, Sprite geometry), and the sheet is repacked whenever that gives a smaller power-of-two size, as the pixel art is (2026-11-28; below, Repacking the halved sheets).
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
    - always padded to a power of two;
    - until 2026-11-28 sheets stayed in place, at the whole sheet's size / 2, and were repacked only when two widened rects would overlap (15 sheets). Now they are repacked whenever that is smaller: below.

  All textures, counted once per data file at their power-of-two size, read from the builds: 1,050.5 MB in master's build, 1,048.3 MB in PR #12's. The fits add about 1 MB; the 15 repacked sheets come out smaller (`Move_ArmeCoup` 1.5 MB, `FeuCamp` and `ChuteDechets` 0.5 MB each).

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
| PR #12, `--project` | 76 | 0 | 76 within the halving | 4 |
| PR #12's build (`mrb-vita-20261128-0750-9948b4cf`, commit 5e305f9) | 114 | 0 | 111 within the halving, 3 redrawn button art | 8 |
| master after PR #12 (`mrb-vita-20261128-1247-15fc8881`, commit 7ee1511) | 114 | 0 | 111 within the halving, 3 redrawn button art | 8 |
| the halved sheets repacked, `--project` | 76 | 0 | 76 within the halving | 4 |
| the halved sheets repacked (`mrb-vita-20261128-1415-7fe4069b`, commit 44b3e9b) | 114 | 0 | 111 within the halving, 3 redrawn button art; every sprite's shift as in 7ee1511's build | 8 |

The 8 sprites that still draw past the game's outline in PR #12's build (the same 8 with the halved sheets repacked) are all in place (shift 0):
- `Crampe-Fat_0`-`3`: the game has two textures of that name with the same sprite names and rects (a lit and a dark version), and the audit pairs across them.
- `Vitre1_2` and `Vitre_Reflets_5`: translucent glass whose alpha crosses 128 a few texels lower after halving.
- `BossFouet_4` and `Vitres_6`: soft, blurred art whose faint edges cross 128 after DXT.

On 1/2 art one texel covers 2 source pixels, so its point-sampled texels can line up best 1 source pixel either way. The audit counts such a shift as the halving's only when the port lines up at 0 with the game's own texels halved the ideal way: a 2x2 box filter on the texture's grid, with nothing from outside the sprite's rect. An off-by-one in the cut would fail that test: in master's build 3 of the halved sprites fail it (half-texel rects). It also lists the 1-px shifts by axis and sign. In PR #12's build they are x -1: 29, x +1: 56, y -1: 25, y +1: 13, against 25, 55, 19, 12 in master's. All 111 line up at 0 with the ideal halving, so the lean toward x +1 comes from halving these sprites on a 2x2 grid, not from the cut. The pixel art at 1/4 lines up exactly. The button art that `rewriter/prompt_assets.py` redraws for the PS Vita (`L2`, `R2`, `Options`) differs on purpose.

Pictures (game | master | this branch, each sprite drawn from the build's data at the game's scale, the game's outline in cyan): `docs/img/sprite-alignment/sprites-shrunk.png` (the rat, bat and rifle the importer shrank), `sprites-doors.png` (the 1-1 and 5-2 glass, the 5-4 door), `sprites-smoke.png`. In the game, Vita3K, instance 34: `52-doors.png` (Level 5-2's doors on the console before PR #5, the PC game, master and this branch).

### Repacking the halved sheets

Since 2026-11-28 a halved (painted) sheet is repacked whenever that gives a smaller power-of-two texture, as the pixel art is (`sheet._per_sprite`, `sheet.block_pack`). Before, the 724 halved textures stayed in place at the whole sheet's size / 2 unless two widened rects overlapped (15 sheets), so a sheet whose frames fill little of it kept all its empty space: `Explosion2` was 4096x2048 (8 MB) for 7 frames.

What changes and what doesn't:

- The cut is the same: each sprite on the texture's 2x2 grid, rects on whole texels. Only each rect's x and y move. Its size, its pivot (a fraction of the rect), its border and its outline (both relative to the rect) stay as they were in place.
- Frames cut from the same source texels (sprites that share a rect) share one place. Two rects that only widen to the same 2x2 box keep a place each: their edge texels differ.
- When no packing fits in 4096 on a side, the sheet stays in place (if its rects overlap there, it takes the old 1-texel packing). `tools/budget/packtest.py` tests these cases on made-up sheets.
- The packing is made for DXT. Each box gets its own 4x4 blocks: no block holds texels of two boxes, and there is at least one transparent texel between any two boxes. So neither a DXT block nor a bilinear tap brings a neighbour into a sprite's edge.
- Each box keeps its in-place offset within its 4x4 blocks (up to 3 texels into its first block). The halved art still holds the PC game's own DXT blocks, 2x2 once halved. A first try put every box at a block's corner. A sprite moved by an odd number of texels was then cut across those blocks, and the build's repacked sprites came out with 12% more DXT error than in place (1.62 against 1.44 levels a channel; etcpak gave the same). With the offset, each block holds the texels it held in place.
- Mipmapped sheets (8, none with more than one sprite) stay in place.
- `rules.vita_texture_settings` estimates the packed size the same way, so `levels.py` counts it.

The result over the 724 halved textures: 331 repacked (316 smaller, 13 the same size, 2 larger), 315.9 MB in place, 211.0 MB now.

- The 2 larger ones are overlap sheets that the old 1-texel packing fitted into one power of two less than blocks and gutters allow: `Anime_PluieVitres` and `ChuteDechets`, 0.5 to 1 MB each.
- The biggest gains: `Explosion2` 8 to 2 MB, `Explosion` 8 to 4, `Move_Groundpunch`, `Nekro_Transform` and the bear's `Ours_Attaque1`-`3` 4 to 1 each, `BossFouet`, `BossMachine1_Reflets` and `MurReflets` 4 to 2, the Butcher's `Boss_CoupHache1`-`2` 2 to 0.5.

**Same pixels.** `tools/budget/repacktest.py` cuts every sprite of every halved texture from the repacked image and from the in-place image master's build imported (the transform cache's painted v4 images, made by master's code).

- Before compression, 3,271 of 3,271 sprites are the same texel for texel, with the same size, pivot, border and outline.
- It also checks each repacked sheet's blocks, gutters and offsets, and that nothing is drawn outside the sprites: no problems.
- With `--builds` it decodes the repacked sprites from both builds, DXT5 as built. Of 2,214 sprites, 147 are identical. 2.9% of the drawn texels differ, in edge blocks that held a neighbour's texels or the sheet's padding in place.
- Against the uncompressed sprite, the mean error is 1.444 levels a channel in place and 1.443 repacked. 316,923 texels are off by more than 24 in place, 316,222 repacked.
- `docs/img/repack-halved/sprites-built.png` shows five sprites as the two builds hold them, with the difference (premultiplied, x8). It is 0 for all five.

**Same place.** `sprite_audit.py` gives the same result on the build with the repacked sheets as on master's: 114 sprites more than half a source pixel off, 0 unexplained, 111 within the halving (x -1: 29, x +1: 56, y -1: 25, y +1: 13) and 3 redrawn button art. Each of the 13,908 sprites has the same shift as in master's build.

**Memory.** `tools/budget/buildmem.py` reads the builds: `mrb-vita-20261128-1247-15fc8881` from master 7ee1511 and `mrb-vita-20261128-1415-7fe4069b` from 44b3e9b. Counting every texture once per data file at its power-of-two size, the total is 1,059.7 MB before and 954.8 MB after, 104.9 MB less. (PR #12 counted 1,048.3 MB for the same textures. buildmem counts the mipmapped ones' mips.)

By file:

- `resources.assets`: 22.7 MB, nearly all the four fighters' sheets (Boris's `J4_*` 6.8, Ivan 5.5, Sergei 5.1, Natasha 4.4).
- `sharedassets28` (Level 7-3, the bear): 17.3.
- `sharedassets22` (5-5): 8.6.
- `sharedassets1` (Tutorial): 8.4.
- `sharedassets34` (8-5): 8.2.
- `sharedassets16` (4-3): 7.6.
- `sharedassets6` (1-3): 5.2.
- `sharedassets19` (5-2): 4.8.
- `sharedassets23` (6-1): 4.0.
- `sharedassets7` (2-1): 3.9.
- `sharedassets5` and `sharedassets29`: 0.5 MB more each (the two larger sheets).

Per scene, in MB:

- Textures before, after and freed are `levels.py`'s sets (the scene's files, its preload list, the persistent set and the Loading scene), matched by name to each build's textures.
- Like the table under Per scene, they count all four fighters. So 16.7 MB of each level's freed MB (Boris, Ivan and Natasha) is freed only when those fighters are loaded.
- The total adds `levels.py`'s audio and other objects. The headroom is what is left of the 250 MB a scene.
- The Vita3K columns are the player's own free memory (`PSVita.Diagnostics`): the lowest in each scene of a `-mrb-sweep 30 -mrb-autoplay -mrb-god` run of each build on instance 34, solo Sergei. They show what a one-player game gains: 6-22 MB more free main memory (10 on average), and more free CDRAM where it was full before.

| # | Scene | Textures before | after | freed | Assets total after | Headroom | Vita3K free main, min: before / after | free CDRAM, min: before / after |
|--:|---|--:|--:|--:|--:|--:|--:|--:|
| 0 | Menu | 68.4 | 67.5 | 1.0 | 111.6 | 138.4 |  |  |
| 1 | Tutorial | 162.7 | 131.6 | 31.1 | 176.8 | 73.2 | 229 / 235 | 0.0 / 9.1 |
| 2 | Level 0-1 | 154.4 | 129.6 | 24.9 | 177.7 | 72.3 | 219 / 225 | 8.3 / 11.2 |
| 3 | Level 1-Intro | 119.7 | 96.9 | 22.8 | 142.2 | 107.8 | 200 / 210 | 0.1 / 0.1 |
| 4 | Level 1-1 | 161.2 | 137.3 | 23.9 | 183.4 | 66.6 | 217 / 227 | 0.2 / 0.0 |
| 5 | Level 1-2 | 170.2 | 147.4 | 22.8 | 193.3 | 56.7 | 211 / 219 | 0.0 / 0.1 |
| 6 | Level 1-3 | 162.8 | 134.3 | 28.6 | 180.0 | 70.0 | 217 / 225 | 1.9 / 6.5 |
| 7 | Level 2-1 | 181.4 | 154.2 | 27.2 | 201.8 | 48.2 | 197 / 209 | 0.0 / 0.0 |
| 8 | Level 2-2 | 178.0 | 152.8 | 25.2 | 199.8 | 50.2 | 181 / 192 | 0.0 / 0.0 |
| 9 | Level 2-3 | 151.6 | 125.7 | 25.8 | 171.6 | 78.4 | 211 / 217 | 0.6 / 4.4 |
| 10 | Level 3-1 | 171.9 | 148.1 | 23.7 | 195.2 | 54.8 | 192 / 200 | 0.0 / 0.0 |
| 11 | Level 3-2 | 154.3 | 130.6 | 23.7 | 177.2 | 72.8 | 213 / 220 | 8.4 / 10.1 |
| 12 | Level 3-3 | 165.4 | 142.0 | 23.3 | 188.5 | 61.5 | 211 / 218 | 0.1 / 0.0 |
| 13 | Level 3-4 | 169.6 | 145.3 | 24.3 | 191.7 | 58.3 | 207 / 214 | 0.0 / 0.1 |
| 14 | Level 4-1 | 141.0 | 117.6 | 23.3 | 164.2 | 85.8 | 213 / 219 | 21.7 / 22.9 |
| 15 | Level 4-2 | 170.3 | 147.0 | 23.3 | 193.2 | 56.8 | 205 / 212 | 0.0 / 0.0 |
| 16 | Level 4-3 | 182.4 | 151.6 | 30.9 | 199.8 | 50.2 | 192 / 207 | 0.0 / 0.0 |
| 17 | Level 4-4 | 156.4 | 130.2 | 26.2 | 176.5 | 73.5 | 212 / 218 | 6.3 / 10.5 |
| 18 | Level 5-1 | 131.2 | 105.5 | 25.7 | 150.3 | 99.7 | 212 / 218 | 31.5 / 34.9 |
| 19 | Level 5-2 | 169.4 | 139.4 | 30.0 | 185.9 | 64.1 | 204 / 218 | 0.0 / 1.3 |
| 20 | Level 5-3 | 146.1 | 119.3 | 26.9 | 165.1 | 84.9 | 203 / 214 | 0.3 / 3.4 |
| 21 | Level 5-4 | 162.4 | 131.5 | 30.9 | 177.8 | 72.2 | 212 / 218 | 0.3 / 9.3 |
| 22 | Level 5-5 | 158.2 | 124.5 | 33.8 | 171.3 | 78.7 | 212 / 218 | 4.5 / 16.2 |
| 23 | Level 6-1 | 185.5 | 156.7 | 28.8 | 203.8 | 46.2 | 188 / 201 | 0.0 / 0.0 |
| 24 | Level 6-2 | 176.4 | 145.3 | 31.1 | 192.2 | 57.8 | 183 / 198 | 0.0 / 0.0 |
| 25 | Level 6-3 | 156.5 | 125.7 | 30.8 | 171.2 | 78.8 | 203 / 218 | 0.2 / 15.0 |
| 26 | Level 7-1 | 159.6 | 135.9 | 23.7 | 182.6 | 67.4 | 211 / 218 | 3.1 / 4.8 |
| 27 | Level 7-2 | 125.4 | 102.1 | 23.3 | 147.0 | 103.0 | 196 / 218 | 0.1 / 4.7 |
| 28 | Level 7-3 | 177.9 | 136.0 | 41.9 | 184.1 | 65.9 | 195 / 217 | 0.1 / 4.7 |
| 29 | Level 7-4 | 124.4 | 102.1 | 22.3 | 147.3 | 102.7 | 185 / 195 | 0.0 / 0.0 |
| 30 | Level 8-1 | 176.1 | 153.3 | 22.9 | 201.2 | 48.8 | 185 / 195 | 0.0 / 0.0 |
| 31 | Level 8-2 | 172.6 | 149.8 | 22.8 | 196.9 | 53.1 | 200 / 206 | 0.0 / 0.0 |
| 32 | Level 8-3 | 161.4 | 136.1 | 25.3 | 182.3 | 67.7 | 210 / 216 | 1.3 / 4.4 |
| 33 | Level 8-4 | 177.8 | 154.6 | 23.3 | 202.4 | 47.6 | 194 / 201 | 0.0 / 0.0 |
| 34 | Level 8-5 | 164.1 | 133.0 | 31.1 | 179.6 | 70.4 | 197 / 216 | 0.2 / 0.5 |
| 35 | Level 8-6 | 120.3 | 97.5 | 22.8 | 141.8 | 108.2 | 208 / 215 | 12.9 / 14.3 |
| 36 | Survival 0 | 149.3 | 124.4 | 24.9 | 171.2 | 78.8 | 209 / 218 | 13.4 / 16.3 |
| 37 | Survival 1 | 164.7 | 135.4 | 29.3 | 182.1 | 67.9 | 205 / 217 | 0.3 / 5.1 |
| 38 | Survival 2 | 162.2 | 136.0 | 26.2 | 182.2 | 67.8 | 208 / 217 | 0.4 / 4.7 |
| 39 | Survival 3 | 149.5 | 125.8 | 23.7 | 171.9 | 78.1 | 208 / 217 | 13.2 / 14.9 |
| 40 | Survival 4 | 184.7 | 153.8 | 30.9 | 202.0 | 48.0 | 185 / 202 | 0.0 / 0.0 |
| 41 | Survival 5 | 165.0 | 135.5 | 29.5 | 181.8 | 68.2 | 204 / 216 | 0.0 / 4.7 |
| 42 | Survival 6 | 159.5 | 130.7 | 28.8 | 176.8 | 73.2 | 196 / 209 | 0.4 / 3.2 |
| 43 | Survival 7 | 145.0 | 120.2 | 24.9 | 166.0 | 84.0 | 207 / 216 | 17.6 / 20.5 |
| 44 | Survival 8 | 155.4 | 130.1 | 25.3 | 176.0 | 74.0 | 207 / 216 | 7.2 / 10.3 |
| 45 | Survival 9 | 127.8 | 104.4 | 23.3 | 149.6 | 100.4 | 207 / 216 | 23.5 / 28.8 |
| 46 | EndScore | 60.7 | 59.7 | 1.0 | 100.1 | 149.9 |  |  |
| 47 | Credits | 48.0 | 47.0 | 1.0 | 86.9 | 163.1 |  |  |
| 48 | Loading | 47.2 | 46.2 | 1.0 | 86.1 | 163.9 |  |  |

A level's textures are created on the main thread while it loads (docs/perf.md: a frame of about 2.2 s per load, in which free CDRAM drops). What is created there shrinks by the scene's freed MB, less what the fighters who aren't loaded would have freed.

The fences and the blood went to full resolution next: below. (The estimate written here first, +14.1 MB in Level 1-2, counted the 4x pixel-art fences too, which stay exact at 1/4; the measured cost in 1-2 is 3.1 MB.)

In Vita3K (instance 34, own title IDs `MRBG00001` for master's build and `MRBH00001` for the repacked one), both builds ran all 45 scenes with no crash. Levels 4-3, 6-1, 7-3, 5-5, 8-5 and Survival 4 also ran 2 minutes each with the bot, with no exception. The repacked build's sweep logged 7 NullReferenceExceptions in 4 bursts (1, 2, 3 and 1), each after the sweep ended a scene and while it went back to the menu: Tutorial, Survival 2 twice (the second burst 0.78 s after the scene ended) and Survival 6. The first repacked build (13:00, block corners) logged one, in Survival 6. Two more runs of those three scenes on each build logged none. They come from the game, not the repack: sweeps from 2026-11-24 (`work/sweep/s1-i34`, `s3-i34`, `s5-i34`) log the same exceptions right after Survival 6, Survival 2 and Level 8-4 end, and so does the console's long run `work/perf/runs/long28` after 8-4. `docs/img/repack-halved/v3k-levels.jpg`: Level 6-1's burning wreck at 1 s and 55 s, and Survival 4 with explosions, before and after.

### The fences and the blood at full resolution

Since 2026-11-29 the wire fences and the blood are kept at the PC game's resolution (`rules.FULL_RES`), now that repacking the halved sheets has freed the memory. The owner approved it.

Which textures, by exact stem:

- `Grillage`, `Grillage_0`, `Grillage_1`, `Grillage04`, `Sang`, `SangLight` and `Sang_Impact`. These are the 1x art among the 13 textures named `Grillage*` and the 19 with `Sang` in their name; until now the texture rule halved them.
- Not listed, because the rule already keeps them exact:
    - `Grillage01`-`03`, `05`, `06`, `Grillage_2` and `_3` are 4x pixel art, exact at 1/4.
    - `Grillage07` is 2x art, exact at 1/2.
    - `TacheSang*`, the `*_VomiSang` sheets, `VomiSang`, `GouttePluieSang`, `MenuPause_Sang` and `TitreSang_E1` are 4x pixel art.
    - `GouttePluieSang2`, `TacheSangSuicide` and the other `TitreSang_*` are 1x art up to 512 px, at full size already.
    - `EnfantGrillage` (768x272, 1x, 4 sprites) isn't one of the `Grillage*` stems and stays halved.

How they are made:

- They keep their size and are compressed as 1x art is (DXT5; they shipped DXT5 or ARGB32).
- Like the halved sheets, each sprite is cut out on whole texels, and the sheet is repacked in DXT blocks with a gutter when that gives a smaller power of two (`sheet._per_sprite` with k 1). Otherwise it is padded.
- The blood sheets repack: `Sang` 1624x780 goes to 512x1024 instead of 2048x1024 padded, and `SangLight` and `Sang_Impact` to 512x256. The fences are one sprite each and are padded: `Grillage04` 2048x2048 (4 MB), `Grillage_1` 2048x1024, `Grillage` and `Grillage_0` 2048x512.
- `repacktest.py` checks each of their 34 sprites against the export's own texels at its cut: all 34 are the same.

The audit on the build (`mrb-vita-20261129-0028-9606079b`, commit 3ce2113):

- 108 sprites more than half a source pixel off, 0 unexplained.
- 105 within the halving, against 111 in master's build. The 6 that went are `Sang_0`-`2`, `Sang_10`, `SangLight_1` and `_3`.
- 3 redrawn button art.
- The 36 fence and blood sprites now draw at the game's pixelsPerUnit with no texel's alpha different (`differs` 0.0, from 0.25-0.65 halved).
- No other sprite's shift changed.

Memory, from the builds (`buildmem.py`, master's `mrb-vita-20261129-0006-79de04a3` against `mrb-vita-20261129-0028-9606079b`):

- 6.6 MB more in all: `sharedassets5` (Level 1-2, `Grillage04`) +3.0, `sharedassets37` (Survival 1) +1.5, `sharedassets9` (2-3) +0.8, `sharedassets38` (Survival 2) +0.8, `resources.assets` (the blood) +0.6.
- `levels.py`'s scene sets don't reach `Sang` and `SangLight`; its raw reference scan misses whatever loads them. The totals below add their 0.47 MB to every scene but Menu, EndScore, Credits and Loading, to be safe.
- The heaviest scene is still Level 6-1 at 204.4 MB, 45.6 MB under the budget. Level 1-2 goes to 196.9 MB (53.1 MB headroom).

| # | Scene | Textures before | after | change | Assets total after | Headroom |
|--:|---|--:|--:|--:|--:|--:|
| 0 | Menu | 67.5 | 67.5 | +0.1 | 112.2 | 137.8 |
| 1 | Tutorial | 131.6 | 131.7 | +0.1 | 177.4 | 72.6 |
| 2 | Level 0-1 | 129.6 | 129.7 | +0.1 | 178.3 | 71.7 |
| 3 | Level 1-Intro | 96.9 | 97.0 | +0.1 | 142.8 | 107.2 |
| 4 | Level 1-1 | 137.3 | 137.4 | +0.1 | 183.9 | 66.1 |
| 5 | Level 1-2 | 147.4 | 150.5 | +3.1 | 196.9 | 53.1 |
| 6 | Level 1-3 | 134.3 | 134.4 | +0.1 | 180.6 | 69.4 |
| 7 | Level 2-1 | 154.2 | 154.3 | +0.1 | 202.4 | 47.6 |
| 8 | Level 2-2 | 152.8 | 152.9 | +0.1 | 200.4 | 49.6 |
| 9 | Level 2-3 | 125.7 | 126.6 | +0.8 | 173.0 | 77.0 |
| 10 | Level 3-1 | 148.1 | 148.2 | +0.1 | 195.8 | 54.2 |
| 11 | Level 3-2 | 130.6 | 130.7 | +0.1 | 177.8 | 72.2 |
| 12 | Level 3-3 | 142.0 | 142.1 | +0.1 | 189.1 | 60.9 |
| 13 | Level 3-4 | 145.3 | 145.4 | +0.1 | 192.3 | 57.7 |
| 14 | Level 4-1 | 117.6 | 117.7 | +0.1 | 164.8 | 85.2 |
| 15 | Level 4-2 | 147.0 | 147.1 | +0.1 | 193.8 | 56.2 |
| 16 | Level 4-3 | 151.6 | 151.6 | +0.1 | 200.4 | 49.6 |
| 17 | Level 4-4 | 130.2 | 130.3 | +0.1 | 177.1 | 72.9 |
| 18 | Level 5-1 | 105.5 | 105.6 | +0.1 | 150.9 | 99.1 |
| 19 | Level 5-2 | 139.4 | 139.5 | +0.1 | 186.5 | 63.5 |
| 20 | Level 5-3 | 119.3 | 119.4 | +0.1 | 165.7 | 84.3 |
| 21 | Level 5-4 | 131.5 | 131.6 | +0.1 | 178.3 | 71.7 |
| 22 | Level 5-5 | 124.5 | 124.6 | +0.1 | 171.9 | 78.1 |
| 23 | Level 6-1 | 156.7 | 156.8 | +0.1 | 204.4 | 45.6 |
| 24 | Level 6-2 | 145.3 | 145.3 | +0.1 | 192.8 | 57.2 |
| 25 | Level 6-3 | 125.7 | 125.7 | +0.1 | 171.8 | 78.2 |
| 26 | Level 7-1 | 135.9 | 136.0 | +0.1 | 183.2 | 66.8 |
| 27 | Level 7-2 | 102.1 | 102.2 | +0.1 | 147.6 | 102.4 |
| 28 | Level 7-3 | 136.0 | 136.1 | +0.1 | 184.7 | 65.3 |
| 29 | Level 7-4 | 102.1 | 102.2 | +0.1 | 147.9 | 102.1 |
| 30 | Level 8-1 | 153.3 | 153.4 | +0.1 | 201.7 | 48.3 |
| 31 | Level 8-2 | 149.8 | 149.9 | +0.1 | 197.5 | 52.5 |
| 32 | Level 8-3 | 136.1 | 136.2 | +0.1 | 182.9 | 67.1 |
| 33 | Level 8-4 | 154.6 | 154.7 | +0.1 | 203.0 | 47.0 |
| 34 | Level 8-5 | 133.0 | 133.1 | +0.1 | 180.2 | 69.8 |
| 35 | Level 8-6 | 97.5 | 97.6 | +0.1 | 142.4 | 107.6 |
| 36 | Survival 0 | 124.4 | 124.5 | +0.1 | 171.8 | 78.2 |
| 37 | Survival 1 | 135.4 | 137.0 | +1.6 | 184.2 | 65.8 |
| 38 | Survival 2 | 136.0 | 136.9 | +0.8 | 183.6 | 66.4 |
| 39 | Survival 3 | 125.8 | 125.9 | +0.1 | 172.5 | 77.5 |
| 40 | Survival 4 | 153.8 | 153.9 | +0.1 | 202.6 | 47.4 |
| 41 | Survival 5 | 135.5 | 135.6 | +0.1 | 182.4 | 67.6 |
| 42 | Survival 6 | 130.7 | 130.8 | +0.1 | 177.4 | 72.6 |
| 43 | Survival 7 | 120.2 | 120.3 | +0.1 | 166.6 | 83.4 |
| 44 | Survival 8 | 130.1 | 130.2 | +0.1 | 176.6 | 73.4 |
| 45 | Survival 9 | 104.4 | 104.5 | +0.1 | 150.2 | 99.8 |
| 46 | EndScore | 59.7 | 59.8 | +0.1 | 100.7 | 149.3 |
| 47 | Credits | 47.0 | 47.1 | +0.1 | 87.5 | 162.5 |
| 48 | Loading | 46.2 | 46.3 | +0.1 | 86.7 | 163.3 |

In Vita3K (instance 34, `MRBG00001` master's build, `MRBH00001` this one), the lowest free memory in two `-mrb-sweep 30 -mrb-sweep-list 5,9,37 -mrb-autoplay -mrb-god` runs of each build, in MB:

| Scene | free main, before (2 runs) | after (2 runs) | free CDRAM, before | after |
|---|--:|--:|--:|--:|
| Level 1-2 | 221.9, 221.9 | 218.9, 223.0 | 0.0 | 0.0 |
| Level 2-3 | 218.6, 220.6 | 215.9, 215.6 | 7.1 | 9.4 |
| Survival 1 | 218.9, 219.9 | 214.9, 215.9 | 11.9 | 13.4 |

Main memory drops by 0-5 MB, within the runs' spread, while free CDRAM rises in 2-3 and Survival 1: the textures are placed differently between the two pools. No exception in the four runs, nor in the 1-2 screenshot runs.

`docs/img/full-res/v3k-1-2-zoom.png` shows Level 1-2 at 2x, before | after. The first row is the fence at 14 s with the player idle (the same moment in both). The other two rows are 3 s into a run with the bot: the pig fight with its blood, and the fence.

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
The table is the rule's estimate before the halved sheets were repacked (2026-11-28) and before the 1x fits of PR #12. The measured figures from the builds, with the repack, are under Repacking the halved sheets above: there the heaviest scenes are Level 6-1 (204 MB), Level 8-4 (202), Survival 4 (202), Level 2-1 (202) and Level 8-1 (201), all four fighters counted.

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

- Survival 4 and Level 4-3: `Explosion2`, 8 MB (2 MB repacked).
- Level 6-1: `Explosion`, 8 MB (4 MB repacked), and `TasFlammes`.
- Level 2-1: `MurReflets`, 8 MB in this estimate (4 MB as built, 2 MB repacked).
- Level 7-3: the bear boss's painted sheets, `Ours_*`, 4 MB each (1 MB each repacked).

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
