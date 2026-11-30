# Code

The game keeps its own Unity version, so its compiled assemblies go into the PS Vita project as plugins, with no API retargeting.
They only need platform fixes.
`uv run tools/rewrite.py <game Managed dir> <out dir>` compiles MrbCompat (`tools/compat/*.cs`, with the 5.3.6p5 editor's gmcs against its UnityEngine.dll) and the Cecil rewriter (`tools/rewriter/*.cs`), then patches the assemblies.
Each pass sends a game call through a MrbCompat rule, and each rule checks `Application.platform`: the editor and Windows builds keep the game's behaviour.
The rewriter prints the sites each pass and rule changed.
It fails if a rule matched nothing (NO MATCH), if a written reference doesn't resolve against the PS Vita player's UnityEngine.dll, uGUI and the Mono 2.0 class libraries (UNRESOLVED), or if a changed body's stack doesn't balance.
Prose here is one sentence per line.

## Assemblies and names

Unity reserves the names Assembly-CSharp*, so the rewriter renames `Assembly-CSharp` to `MRB.Game` and `Assembly-CSharp-firstpass` to `MRB.Firstpass`, along with every reference to them.
Each renamed DLL keeps its exported `.meta` (same GUID), so the scenes' script references, which are {MD4 of namespace and class, DLL GUID}, stay valid.
`Rewired_Core` is patched and keeps its name.
The project also gets `MrbCompat.dll`.
Nothing references Assembly-UnityScript, Rewired_Windows_Lib, XInputDotNetPure, SonyNP or SonyPS4CommonDialog, so they are left out.
`tools/rewriter/assembly_names.py` holds this rule.
gmcs has no deterministic mode: two compiles differ only in the PE time stamp and the module ID (MVID).
`rewrite.py` sets both from a hash of the rest of the file, as butcher-vita's `reproducible_assembly` does.
It replaces `MrbCompat.dll` only when the bytes change, so the editor doesn't reimport its dependants on every run.
The PS Vita project should keep the game's API level (.NET 2.0, not Subset: the saves use BinaryFormatter) and a `link.xml` that preserves MRB.Game, MRB.Firstpass, Rewired_Core and MrbCompat whole.

## Passes

Counts are from the Steam release.

**Rewired platform** (`PatchRewiredPlatform`, 2 sites).
The game's `Rewired.InputManager.DetectPlatform` was compiled for Windows and stores `Platform.Windows` whatever it runs on.
Both of its `platform` stores go through `RewiredPlatform.Platform`, which answers PSVita (14) on the PS Vita.
Rewired then loads no native library and reads the pad through UnityEngine.Input.
This Rewired has no `scriptingBackend` field, so Huntdown's second half doesn't apply.

**Rewired cost** (`SkipEmptyJoystickAxes`, 3 sites; `SkipUnityMouse`, 1).
Through Unity's Input, Rewired reads every axis and button of 11 joystick slots by name each frame.
Rewired_Core is obfuscated, so its Unity input helper is found by what it does: the only type whose (int, int) methods call `Input.GetAxis`, `GetAxisRaw` and `GetButton`.
Each of the three readers returns 0 at once for an empty slot or an axis past the 8th (`RewiredInput.Polled`, as in Huntdown).
Rewired's Unity mouse source returns at once on the PS Vita.
Rewired's keyboard is off on the PS Vita through the Input Manager's own setting, `platformVars_psVita.disableKeyboard: 1` (`rewired_assets.py`), so Rewired never polls every key code there.
The keyboard controller and its maps stay, because the game looks them up.
Setting `ReInput.controllers.keyboardEnabled = false` at run time would do the same, but that setter is unsafe.
It clears per-update-loop keyboard data in an array of three, and the game's Update-only loop fills only one of them.
It read through null, and the console crashed 6 s into the menu (Vita3K reads 0 there).
`RewiredTrim` now only logs the state (`MRB_REWIRED keyboard enabled=False`) and never calls a Rewired setter.
This Rewired's FixedUpdate already does nothing with the game's Update-only loop.
`-mrb-rewired game` in `ux0:data/MRB/args.txt` turns all of this off.

**Steam** (`StubSteamworks`, 862 sites; `GateSteamLibrary`, 5).
Steamworks.NET's P/Invokes (CSteamworks, sdkencryptedappticket, and kernel32 in DllCheck) become methods that return defaults, as Butcher's StubAssembly does.
`SteamAPI.Init` returns false and nothing loads a native library.
On the PS Vita, Toolbox's check for Steam's library files (`File.Exists("steam_api.dll")` and four more) answers false, so the game never adds `PlatformManager` and runs in its own Steam-free mode.
Achievements, leaderboards and the online checks are all behind `platformManager != null`.
No scene or prefab has PlatformManager, SteamManager or SteamScript.

**XInput** (checked by `CheckNativeLibraries`).
No game assembly references XInputDotNetPure, and its DLL stays out of the project.
The last pass fails the run if a written assembly references it, Rewired_Windows_Lib or the Sony PS4 assemblies, or keeps a P/Invoke to Steam, XInput or kernel32.
Rewired_Core's SDL2 P/Invokes stay, since Rewired calls them only on Linux and macOS.

**Saves** (`RouteSaveFiles`, 2 sites).
`SaveData.Save` and `Load` keep everything (settings, stats, achievements, unlocked levels and syringes) in one BinaryFormatter file, `Savegame.nekro`, in the working directory.
On the PS Vita that is the read-only app0:.
Both `File.Open` calls go through `Saves.Open`, which puts the file in `ux0:data/MRB`.
The PS4 code (`SavePS4UsingPlayerPrefs`/`LoadPS4UsingPlayerPrefs`) is private and never called.
It would save only the settings, stats and achievements, and lose unlocked levels and syringes.
So the game's own format in a writable folder is the simplest complete choice.
Nothing else in the game writes files.
Rewired's control remapping (UserDataStore_PlayerPrefs) uses PlayerPrefs, which work on the PS Vita.
The file stores assembly-qualified type names ("SaveData, MRB.Game", and `GameStats+StatType, MRB.Game` inside the dictionaries' generic types).
The game's `VersionDeserializationBinder` rebinds the top-level type to the running assembly, whatever its name.
Every save on the PS Vita is written by MRB.Game and read by MRB.Game, so the names always resolve.
Only a PC save (`Assembly-CSharp`) copied to the PS Vita would fail, and nothing copies one.

**Screen mode** (`RouteScreenMode`, 3 `SetResolution` and 4 `fullScreen` sites).
Toolbox applies the save's resolution (1920x1080 by default) and fullscreen flag at load, and the options menus change them.
On the PS Vita's fixed 960x544 screen, `ScreenMode` makes these calls do nothing.

**Splash videos** (`ReplaceMovieTexture`, 5 calls and 1 type).
`SplashScreen` in the Menu scene plays two Ogg Theora logos (`Splash_Devolver.ogv`, `LECARTEL.ogv`) as MovieTextures.
The PS Vita's UnityEngine has no MovieTexture, so a reference to one would fail the build's linker.
The calls go through `Movies` (by reflection off the PS Vita), and the field type becomes Texture[].
On the PS Vita no movie plays, and SplashScreen goes on to the menu.
Showing them there would need PSVitaVideoPlayer and MP4 copies.
That is the game's only video.

**Flashbang** (`PatchFlashCapture`, 1 site).
A flashbang's explosion (`Weapon`, type FLASHBANG, the only caller of `CameraZoom.ActivateFlash`) does two things.
It raises the camera's Levels output black to 100 of 255, washing the picture out, and fades that back over 100/175 = 0.57 s of game time.
`CameraZoom.OnPostRender` also reads the whole screen back (`ReadPixels` into a new Texture2D, the game's only one) and shows it over the scene as an after-image at 100/255 alpha, fading with the wash-out.
On the PS Vita, the read-back costs a full-screen GPU read and a texture upload in one frame.
In the integrator's sweep it came out upside down (level 4-4) or scaled and offset (8-4).
When it landed after the fade had ended, it stayed up until the next flashbang (45 s in 4-4), because the fade only turns the after-image off while it runs.
On the PS Vita, `OnPostRender` starts with `if (Flash.SkipCapture()) return;`, so the flash is the Levels wash-out alone, with the game's timing and end.
`-mrb-flash capture` keeps the capture.

**Button prompts** (`PatchPromptCategory`, 17 reads and 1 start).
Iconbank picks the Sony set only for a joystick named PS3, PS4, Sony or Wireless Controller.
It also prefers keyboard prompts while a keyboard map is on, which it always is for Player1.
On the PS Vita, every read of `Iconbank.input_category` and GetIcon's category argument go through `Prompts.Category`, which turns NONE, KEYBOARD and XBOX into SONY.
The menus' move lists (`sony_controls_panel_sprites`), the loading tips and the in-game hints then use the game's PS4 art.

**Prompt names** (`PatchPromptNames`, 2 returns and 2 text keys).
Prompts look up `GameManager.GetButtonName(action, player)` in Iconbank's Sony set.
That method returns the name of the element the player's joystick map puts the action on, or the keyboard map's key name as a fallback.
In the first full build on the PS Vita, the lookup missed in several cases:
- at boot, when Unity's pad slot was still empty;
- when the joystick's id wasn't the player's;
- for players 2 to 4, who have keyboard maps or none.

The prompts then got `O`, `E`, `Keypad 3` or `Jump`, which have no icon, so they showed white boxes.
On the PS Vita, `Prompts.ButtonName` answers from a table by action, for every player.
Each action has one place on the PS Vita, so the table gives the Sony set's key directly: Jump `Cross`, Grab `Circle`, Punch `Square`, Kick `Triangle`, Sample `L1`, Dash `R1`, Life `L2 +`, Berserk `R2 +`, Start `Options`, Select `Right Stick Button`, and the d-pad.
The art behind those keys is the PS Vita's (below).
The keyboard remapping screen (`only_keyboard`) and actions not in the table keep the game's names.
The loading screen says "Press Options" (language key `PRESS_OPTIONS`) when the set is Sony's.
`Prompts.TextKey` turns that key into `PRESS_START` on the PS Vita.
No other text names a button.

**Prompt art** (`tools/rewriter/prompt_assets.py`, an asset change).
The prompts use the game's PS4 sprites, drawn in its glyph style: pixel art at 4 texels per art pixel, a dark body with a light edge, a black outline, and white letters with a black shadow.
`apply(project)` redraws them in the assembled project:
- `L1.png` becomes the L shoulder and `R1.png` the R shoulder;
- `L2.png` and `R2.png` become the PS Vita with the left or right half of its screen lit (the touch zones);
- `Options.png` becomes a START button and `R3_0.png` a SELECT button.

Each texture keeps its size, so its `.meta` (sprite rect, pivot, pixels per unit) stays valid, at the export's scale or the texture rule's.
The move list (Options > Controls) is one image per language (`EcranControls_PS4_<US|GE|ES|FR|PL|BR|RU>.png`) with the PS4 glyphs painted in: five R1, and one each of L1, L2, R2 and R3.
`apply` finds them by template matching in the export's original 1920x1080 images.
Matches score 0 to 836, anything else 17,000 or more.
It clears each glyph to the background, interpolating every column between the rows above and below, and draws the PS Vita glyph centered in its place, at the scale of the project's copy (the texture rule's half-size sprite in a 1024x1024 texture).
Running it twice gives the same bytes.

**Touch zones** (`PatchTouchZones`, 4 sites).
The PS Vita has no L2 or R2, so Life and Berserk are on the front touchscreen.
A touch that starts on the left half holds Life, and one on the right half holds Berserk (`MrbCompat.TouchZones`, reading `Input.touches`, which in 5.3 is the front panel).
A finger keeps the zone it started in, so sliding across the middle never presses both.
A zone is held while any of its fingers is down, pressed in the first frame it is held, and released in the first frame it isn't.
The state advances once a frame, at the first read or in its own Update, so all reads in a frame agree.
The game reads the two actions only in `Player.UpdateHuman`, through four calls: `rewired_player.GetButton("Life")`, `GetButtonDown("Life")` and the same two for Berserk.
After each call, the value goes through `TouchZones.Held` or `Down(value, this, rewired_player.id, action)`, which ORs in the zone for Rewired's Player1 on the PS Vita, as a second button on the action would.
Player1 is matched by its runtime id, read once from Rewired (`ReInput.players.GetPlayer("Player1").id`, logged as `MRB_TOUCH zones feed Rewired Player1 (id 0)`).
Rewired numbers its players from 0 at runtime, so Player1 is 0 and Player2 is 1 (`PerfInput` found the same, docs/perf.md).
Until 2026-11-27 the zones matched id 1, so they fed Player2, whom nobody plays alone: touches logged `MRB_TOUCH Life pressed` but neither healed nor went berserk.
The first read of each press that the zone makes true is logged (`MRB_TOUCH Life read as pressed by Player1 (GetButtonDown, frame n)`).
The game injects only when the syringe holds a slot's worth (`drug_quantity >= slot_quantity`), and heals only below full life, as with L2 on the PS4.
The game also holds injections back where it teaches them: none in the Tutorial and Level 0-1, and in Level 1-1 (before its checkpoint 9) heal only once the camera is past x 3 and Berserk past x 70.
`-mrb-touch-test` (docs/diag.md) halves the life, fills the syringe and logs the injection.
On the console (Level 1-2, touches from vitacompanion) a left touch healed 20 to 30 of 40 and used a slot (drug 30 to 20); a right touch turned on `berserk` (drug 20 to 10).
The pass finds every `Rewired.Player.GetButton*` call with either name, and fails if one of the four is missing.
A Rewired custom controller fed from the touches would also work, but it needs Input Manager data (a custom controller, its maps, an assignment to Player1).
It would also reach everything else that reads Rewired, such as the menus.
Patching the four reads changes nothing else.
While the game is paused (`GameManager.IsPaused`, `Time.timeScale == 0`), the zones let go without a release and touches are dropped.
A touch that began during the pause stays ignored.
The menu scene has no Player, so nothing reads the zones there.
Each zone change is logged (`MRB_TOUCH Life pressed`).

**The game's own null reads** (`GuardGameNulls`, 7 sites).
The PC game survives these as exceptions.
Without IL2CPP's null checks, on the PS Vita they were page-0 reads: Vita3K answers 0, and the console aborts.
With the checks, they throw as on the PC, but at a high IL2CPP exception cost.
Each guard does what the exception did and counts it (`MrbCompat.Guards`: `MRB_GUARD first <site>`, then the hits per minute):
- `Language.GetData(key)` reads `data.FindByKey(key).GetText(...)` inside a try whose catch answers "".
  Every key is checked first, and when it's missing GetData answers "" at once, without calling `TraductionData.GetText` on null.
  GetData is the only caller of `FindByKey` and `GetText`, so this covers them all.
  Two kinds of missing key, both the game's own (the PC copy misses the same keys whatever the pad, and the shipped `resources.assets` lacks them too):
  - The loading screen (`GameLoader.GetRandomTip`) shows a tip's title (`<tip>`) and text (`<tip>_DESC`), then asks for `<tip>_INPUT`: the button icons for tips that teach a move.
    Only 8 of the 23 tips have one (FATALITY, PUT_WEAPON_DOWN, JUGGLE, GRAB_AIR, WEAPON_CATCH, HEAL_ALLY, SLASH_KICK, TAUNT).
    The others are character or general tips; their "" skips the icon row, as on the PC, and their title and text show.
    The suffix is fixed; it doesn't depend on the prompt set, and the language data has no per-pad variants.
  - The CinematicDialogs of levels 1-1 and 7-1 ask for `LVL1` and `LVL7`, which the language data lacks (LVL2-6 and LVL8 are there): they show nothing, on the PC too.
- `Enemy.ManageAI`'s branch for an action change reads `player_target_script.enemies_detected` right after `DetectTarget()`.
  `player_target_script` is null for enemies that don't target players, such as allies.
  On the PC that threw 271 times in a minute of level 6-2; a trace of the PC copy pinned it to that instruction (IL_13a0).
  The exception ended the AI step there, and the guard returns at the same point.
- `Player.DetectTarget` (the bot's look ahead, twice) and `Character.Punch`'s coroutine (twice) read `collider.transform.parent.GetComponentInChildren<T>()` of a hit collider, and some hit colliders have no parent. Punch's own enemy path tests `transform.parent == null` first; these four don't.
  On the console that was an IL2CPP exception every frame for 3 s in Level 4-1 (the bot's lead to the camera lock) and a few in 0-1 (docs/perf.md, "The null checks in 4-1 and 0-1").
  - `DetectTarget`'s two and Punch's weapon touch go through `Guards.InParent`: null for no parent, which those callers skip (a null `Enemy`/`Player` continues, `CheckWeaponTouched` returns), and the object is logged once (`MRB_GUARD parentless <site>: <name> tag= layer= ...`).
  - Punch's `char_script` read itself isn't wrapped: a null there falls into the loop's last `else`, whose `HurtReal` call is guarded (below). Its gun path branched past the parent test; that branch now goes to the test, so a parentless hit continues there too.
  - A hit whose parent holds no `Character` (0-1's birds under `Decor`) leaves `char_script` null, and Punch's last `else` shakes the camera and calls `char_script.HurtReal(...)`: that call now starts with a null test that skips it (`Guards.NoCharacter`, `MRB_GUARD no-character ...`), and the loop goes on.
  - All of these come with friendly fire on: `Character.IsEnemy` then accepts any object (the birds are `Untagged`). The console's save has had FRIENDLY FIRE on since 11-27; with it, the PC copy throws in `Player.DetectTarget` too.

In a full PC sweep (all 45 scenes, 20 s each, autoplay) with the guards in, the player logged no exception at all (the mortar, Boss8 and BossWall ones under "Not patched" depend on timing and didn't come up).
The guards fired about once per level load for the tips, plus the two dialogs.
`Enemy.ManageAI` fired up to 610 times in a minute in scenes with allies, which is 10 IL2CPP exceptions a second without the guard.

**Characters on demand** (`LoadCharactersOnDemand`, 16 sites; asset change `character_assets.py`).
Every level's GameManager lists the four playable characters' prefabs and spawn prefabs (`player_prefabs`, `player_spawn_prefabs`).
So each level loaded all four, about 70 textures each with their sprites and clips, and the static copy made at the first level (`current_player_prefabs`, `current_player_spawn_prefabs`) kept them until the menu.
The project moves the eight prefabs to `Assets/Resources/MrbPlayers` (with their .meta files, so their GUIDs hold) and empties the eight entries in each of the 45 scenes (`character_assets.add_to`, in the pipeline's overlay).
The rewriter sends each element read of the four arrays, in GameManager and its coroutines, to `MrbCompat.Characters`:
- `player_prefabs[i]` and `player_spawn_prefabs[i]` answer the scene's entry, or the prefab loaded from Resources the first time (`Prefab`).
  Where the game only stores or passes the entry, it gets a marker and nothing loads (`Unloaded`: `ReAddPlayer`, and `PlayerSelection.Init`, whose prefab argument nothing uses).
- The static copy holds a marker per character, a hidden GameObject (`CurrentArray`).
  The game sets an entry to null when its character is taken (`SelectPlayer`) and back when it's free (`ReAddPlayer`), so "not loaded yet" has to differ from null.
  A read of an entry for its object loads the marker's character (`Current`: `GetCharacterName`, the two `Instantiate`s in `SpawnNewPlayer`).
  `SpawnNewPlayer`'s null test reads the entry as it is, and a marker isn't null.
- `GameManager.ResetPlayers` (back to the menu) starts with `Characters.Release`, which drops the loaded prefabs.
  The Loading scene's single load then unloads what nothing uses.
  With `-mrb-chars-keep on` (the PS Vita default since 2026-11-27) the prefabs stay over the menu, and a level started from the menu drops only the ones no player chose (`Characters.Trim`, from `PerfLoad.Hold` before the Single load).
- `Menu.ValidatePlayer` (a player or a bot confirms a fighter) ends with `Characters.Chosen`, which starts the chosen fighters' preload there (`-mrb-chars-early on`, the PS Vita default); without it the preload starts behind the level's `LoadSceneAsync` (`PerfLoad.Track`).
  A finished preload moves to the loaded prefabs before `LoadLevel`'s Single load (`Characters.Settle`): a `ResourceRequest` doesn't keep its asset through `UnloadUnusedAssets`.

With the game's own data (the scenes still list the characters) every rule answers what the game read.
`MRB_CHARACTERS loaded <prefab> in <ms>` logs each load.
`-mrb-char-census` logs, 5 s into each scene, each character's loaded textures and the spawned players (`MRB_CHAR_CENSUS`).
Test flags for the PC copy: `-mrb-chars-simulate` runs the on-demand rules on the PC game's data, taking the "loaded" prefab from the scene's array; `-mrb-chars-cycle` gives player 1 the next character at each level launched from the menu; `-mrb-chars-bot <1-4>` makes player 2 a bot with that character.
On the PC copy with simulation, each character loaded only when played:
- level 1-1 -> 1-2 -> 1-3 with Sergei loaded `SergueiPrefab` once;
- Sergei, Ivan, Natasha and Boris in turn through the menu each loaded only their own prefab, after `released`;
- Natasha with a Boris bot (and Sergei with an Ivan bot) loaded the bot's spawn prefab and prefab when it spawned.

An Ivan bot beside an Ivan player didn't spawn, as in the game: the character is taken, and the null test still sees it.
No exception came up.
The PC game's scenes still list all four characters, so the PC can't show the memory saved: its census shows each character's textures loaded in every level (Sergei 73, Ivan 69, Natasha 66, Boris 70).
In the PS Vita build, the census should show only the played characters.

**IL2CPP checks** (build setting, not a pass).
5.3.6p5's PSP2 IL2CPP emits neither null checks nor array bounds checks by default (`--emit-null-checks` and `--enable-array-bounds-check` are off in `CodeGenOptions`).
`EditorUserBuildSettings.explicitNullChecks = true` turns on the null checks: `PSP2Il2CppPlatformProvider.emitNullChecks`, which makes IL2CPPBuilder pass `--emit-null-checks`.
`IL2CPP_ADDITIONAL_ARGS=--enable-array-bounds-check` in the editor's environment turns on the bounds checks: IL2CPPBuilder appends that variable and `PlayerSettings` "additionalIl2CppArgs", and the provider enables bounds checks itself only with script debugging.
In the codetest build, a field read through null and an index past an array's end read 0 without the checks, and throw NullReferenceException and IndexOutOfRangeException with them.
Cost: `Il2CppAssemblies.suprx` grows from 39.6 to 41.1 MB (+3.8%, the whole game's code), with 114,198 null checks and about 19,000 bounds checks in the C++.
In Vita3K, a field-chasing loop (2M reads) took 5 ms without the checks, and 7 ms or 14 ms in two runs with them; an array-sum loop (2M) took 9 ms, then 13 or 21 ms.
Vita3K's timings vary that much between runs, so the console's cost must come from the perf lead.

**Log** (no pass).
`MrbCompat.Log` installs itself before the first scene (`RuntimeInitializeOnLoadMethod`).
It copies every Unity log message to `ux0:data/MRB/log.txt` (the previous run's in `log.prev.txt`) from a thread of its own, flushing every 0.5 s, and stops at 8 MB.

## Joystick maps (asset change)

The game's Rewired Input Manager (`Assets/Resources/GlobalObject.prefab`, resources.assets path ID 2665) has only template maps for the Dual Analog Gamepad.
Rewired's template entry for the PS Vita puts L and R on Shoulder 2, which the game uses for Life and Berserk.
That leaves Sample (L1) and Dash (R1) without a button, along with the menus' page switches, which read them.
`tools/rewriter/rewired_assets.py` (`apply(project)`) adds a PS Vita copy of each template map, since Rewired prefers a controller's own map.
In the copy, L is Sample, R is Dash, and Select is the taunt.
Cross, Circle, Square, Triangle, Start, the left stick and the d-pad work as through the template.
Life and Berserk get no element; they are the touch zones.

## Test project

`work/codetest/project` has the rewriter's output as plugins, the `link.xml` above, and one scene with `CodeTest.cs`.
`Assets/Editor/CodeBuild.cs` builds the scene for the PS Vita with IL2CPP and .NET 2.0.
The editor loads all four plugins, and the IL2CPP build succeeds with no errors or warnings.
In Vita3K, every check passes:
- the platform rules answer for the PS Vita;
- Steamworks.NET calls return without DllNotFoundException;
- Unity reports the pad as joystick 1 "PS Vita" (the name Rewired's PS Vita map matches);
- the game's SaveData makes a BinaryFormatter round trip through `ux0:data/MRB`;
- PlayerPrefs work;
- the log reaches `ux0:data/MRB/log.txt`.
No real Rewired Input Manager runs there, so the keyboard setting and the joystick maps still need the full game.

## Not patched

- In the sweep, Survival 6 throws one NullReferenceException on the way back to the menu.
  It comes from the game itself, and the PC copy throws it too (`-mrb-sweep-list s6`, its log in `work/codetest/pcruns/s6-output_log.txt`): `Mortar.Update` -> `GameObject.get_transform`.
  `GameManager.ReturnToMenu` destroys the players (`ResetVariables`) and waits 1.5 s before loading the menu.
  A mortar that has already picked its target player reads `p.ground_box.transform` of the destroyed one.
  It does no harm: the menu loads 1.5 s later.
- Level 8-4 throws one on the way back to the menu: `Boss8.HelicopterShoot` (a coroutine) -> `GameObject.get_transform`, which reads a player destroyed by the return, as the mortar does.
  The PC copy throws it too (`-mrb-sweep-list 8-4,8-5,8-5`, log in `work/codetest/pcruns/s84-output_log.txt`).
- Level 8-5 throws two at the start of play, on the PC copy as well: `BossWall.LateUpdate`.
  The wall sets the music's pitch from its life in LateUpdate, but it fetches the music's AudioSource (`GameManager.GetMusicSource`) only in its Update, and only once the level's music is playing.
  It does that, the pitch follows the wall from the next frame, and the walls and the level play on.
- "Sound missing : Break of category BODY_PART/HAT/ARMOR" (6-2, 6-3, Survival 6) is the game's too.
  The Soundbank's `body_part_break` list is empty in the shipped resources.assets (path ID 2404, read raw: 0 entries after `body_part_fall`'s 7), and so in the export.
  HAT and ARMOR have no break table in the code at all (`Soundbank.Start` sets only their fall sounds).

- `Application.Quit` behind the menus' Quit item: the menus no longer offer it on the PS Vita (docs/menus.md).
  Hide the item later.
- `TextureScale` starts threads, but nothing calls it.
- `Cursor.visible` and the keyboard remapping menus (`GetButtonName(..., only_keyboard)`) are harmless on the PS Vita.
- Iconbank's Sony set has no `D-Pad Left` (neither has the Xbox set), and nothing asks for it.
