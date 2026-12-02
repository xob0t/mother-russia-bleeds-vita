# Menus

On the PS Vita the game's menus leave out what only a PC has, the way huntdown-vita's port does.
The rules are in `tools/compat/Menus.cs` (MrbCompat `Menus`), and the rewriter's `PatchMenus` pass (`tools/rewriter/MenuPasses.cs`, 20 sites) calls them.
Every rule checks the platform: Windows and the editor keep the game's menus.
`-mrb-menus game` in `ux0:data/MRB/args.txt` turns them off on the PS Vita, and `-mrb-vita-menus` turns them on in the PC game for testing.
Prose here is one sentence per line.

## What goes

The menus are uGUI objects in the Menu scene (`Menu`) and in `Resources/GlobalObject.prefab` (`PauseMenu`, in every level).
Their positions and navigation links are in the data, but the game's code names every item by a field, so the rules find the items through those fields when the menus start (`Menu.Start`, `PauseMenu.Start`) and change nothing in the assets.

Main menu (`Menu`):
- LEADERBOARD goes. The leaderboards are Steam's. The PS Vita build has no Steam, so the item only says "(NOT AVAILABLE)" and can't be opened.
- QUIT GAME goes. A PS Vita game is closed from the system, not from its own menu (`Application.Quit`).
- ACHIEVEMENTS, OPTIONS and CREDITS stay. The achievements are the game's own, kept in its save.
- STORY, SURVIVAL and CHALLENGES stay. VERSUS stays hidden: the game's own carousel (`Menu.SwitchGameMode`) moves two places a press over its four modes, so from STORY both directions give SURVIVAL and VERSUS is never selected (docs/perf.md). The port doesn't change that.

Options (main menu):
- RESOLUTION goes. The PS Vita's screen is always 960x544, and `ScreenMode` already makes the game's resolution calls do nothing there.
- FULLSCREEN becomes 30 FPS LOCK (below).
- CONTROLS opens the move list straight away (the pad's picture, `FillMoveList`). In the PC game it opened INPUT MAPPING, the keyboard remapping screen, with the move list one press to the right. The PS Vita has no keyboard. Circle or Left closes the move list, and CONTROLS is selected again.
- LANGUAGE, SFX, MUSIC, GAMMA, HINTS and DISPLAY stay.

Pause menu (`PauseMenu`):
- RETURN TO DESKTOP goes, for the same reason as QUIT GAME.
- RESUME, LOAD LAST CHECKPOINT, RESTART, OPTIONS and RETURN TO MENU stay.

Options (pause menu):
- RESOLUTION goes.
- FULLSCREEN becomes 30 FPS LOCK (below).
- RUMBLE goes. The PS Vita has no vibration.
- CONTROLS opens the move list, as in the main menu.
- SFX, MUSIC, GAMMA, HINTS, FRIENDLY FIRE, DISPLAY, SHAKE and BACK stay.

30 FPS LOCK:
- The row between MUSIC and GAMMA in both options lists is the game's FULLSCREEN row with a new label and value, so its panel, arrows, highlight and navigation are the game's.
- Its values are OFF (the default: vSyncCount 1, the game runs as fast as it can, up to 60 fps) and ON (vSyncCount 2: 30 fps, a frame every second vblank).
- The label is "30 FPS LOCK" in every language; ON and OFF are the game's own translated words (Traduction keys `ON`, `OFF`).
- `Menus.OptionTexts` sets them after the game's own texts: at the end of `Menu.Update`'s text setup (its first frame, and again after a language change) and at the end of `PauseMenu.InitTexts`.
- Left and right toggle it (`Menus.SwitchOption`, run in both `SwitchOptions` after their `transition_time = 0.5`, so a held direction repeats at the game's pace) instead of the screen mode, as HINTS toggles: the pause menu plays the navigate sound, the main menu plays none. Confirm does nothing, as on the game's toggles.
- The value is saved at once in PlayerPrefs `mrb_fps_lock` (0 off, 1 on, `PlayerPrefs.Save`), not in the game's save, whose fullscreen and resolution fields keep their values.
- `FpsLock` (`tools/compat/FpsLock.cs`) applies it at startup (RuntimeInitializeOnLoadMethod after the first scene loads, and from `Menu.Start` and `PauseMenu.Start` in the PC game) and at once when it changes.
- Why vSyncCount 2 works on the PS Vita: in the 5.3.6p5 PSP2 player, `QualitySettings.vSyncCount` reaches `ScreenManagerPSP2::SetResolutionImmediate`, which copies it to `GfxDeviceGXM::m_flipVSyncInterval`, and the GXM display callback calls `sceDisplayWaitSetFrameBufMulti(2)` before each flip when that is 2 (disassembled from `PSP2Player_Il2cpp.self`). So no `Application.targetFrameRate` fallback is used.
- `-mrb-fps-lock on|off|menu` in `args.txt` forces it on or off whatever the menu says (the row then shows the forced value and doesn't change), or follows the menu (`menu`, the default).
- The measurement flags win: with `-mrb-vsync`, `-mrb-target-fps` (`PerfSettings`) or `-mrb-fps` (`DiagHeartbeat`) given, the lock sets nothing, so a player's saved setting doesn't change a measurement run.
- It works where the menus are the PS Vita's (`Menus.Trimmed`), or anywhere `-mrb-fps-lock on|off` is given.
- Lines in the log: `MRB_FPSLOCK on -> vsync 2 (was 1, target_fps -1; menu)` (or `startup`), `MRB_FPSLOCK off -> not applied: -mrb-vsync given ...`, and 3 s after each change `MRB_FPSLOCK measured <fps> fps over 3.0 s (vsync <n>, target_fps <n>)`.

Players:
- The player selection screen opens a slot, with its "PRESS (button)" prompt, for every Rewired player that has a joystick or one of the two keyboard maps. The levels' "press start" join prompts follow the same rule (`GameManager.CheckPlayerSelections`).
- The keyboard maps are on Player1 and Player2 by default, so on the PS Vita PLAYER 2's slot would ask for a button that nobody can press.
- There, only Player1's keyboard map counts (`Menus.KeyboardPlayer`, at the four calls of `Remapping.GetKeyboardAssignement` in `Menu.ShowPlayers` and the two in `CheckPlayerSelections`). Player 1 has the pad anyway.
- The joysticks need the same care. The PS Vita player reports four Unity joystick slots whatever is connected, and all but the pad's have an empty name (`MRB_REWIRED joystick slots: 1="PS Vita", 2="", 3="", 4=""`). Rewired makes a joystick of each (`joysticks 4`) and hands them to Player1-4, so every player had a joystick, and the first Vita3K build showed PRESS START for players 2-4 at the top of the level.
- The `controllers.joystickCount` read in each of those two places goes through `Menus.JoystickCount`. On the PS Vita, it counts a joystick only if its Unity slot (Rewired's 1-based `unityId`) has a name, or is slot 1, the built-in pad, whose name Unity fills in only some seconds after startup.
- Bots: Player 1 can add AI bot partners (Triangle, `Menu.AddBot`) in Story, Survival, and Versus so solo handheld players can play co-op and unlock the 4 co-op trophies and Platinum (`docs/trophies.md`). Passing `-mrb-players solo` in `args.txt` opts into single-player-only mode (bots only in VERSUS; logs `MRB_MENUS one player: bots only in VERSUS`).
- Rewired numbers its players from 0 at runtime (`MRB_DIRECT Rewired players found; ids Player1=0 Player2=1 Player3=2 Player4=3 System=9999999`), whatever the asset's ids. Until 2026-11-27 the direct pad reads (`PerfInput`, docs/perf.md) answered ids 0 and 1 as the pad, so Player2 read it too and pressing Cross on the player selection screen added a second fighter on the same pad. They now answer Player1's and the System player's ids as read from the players.
- A slot still opens for any joystick, so a PS TV with more pads would offer them their slots. Huntdown removed player two outright; here nothing more was needed.

Between and in levels:
- The loading screen asked to PRESS OPTIONS whenever the prompts are Sony's, which they always are on the PS Vita. The PS Vita's button is START, so GameLoader's `PRESS_OPTIONS` key becomes `PRESS_START` (`Menus.PromptKey`).
- The score screen shows only the players who played. The tutorial and cinematic dialogs' skip prompts use the pad's buttons. There is no game over screen: a death restarts the checkpoint. The level intro has no menu. None of these needed a change.
- The in-level pause menu is `PauseMenu` above.
- The levels' PRESS START for players 2-4 follows the player rule above.

## Layout and navigation

A hidden item is deactivated, with its panel (the value and arrows, the field `<option>_panel`).
The rows below it move up by its height, so the list has no gap.
The pause options' BACK moves up with the list.
In the main menu the options box moves up with OPTIONS, since its tab points at it, but the CONTROLS screen inside it stays put.
The main options are centered in their box.

The menus' Update moves the selection by following each Button's explicit navigation links (`selectOnUp` and `selectOnDown`).
Every link to a hidden item is redirected to the next visible item in the same direction, or to nothing.
Main menu: 5 links change, pause menu: 4.
Nothing else selects a hidden item: the game selects LEADERBOARD and RETURN TO DESKTOP only when coming back from their own sub-screens, which can no longer be opened.
The main options still wrap around (DISPLAY down to CONTROLS), as in the game.
The pause options' BACK goes up to DISPLAY, which is the game's own link (it skips SHAKE on PC too).

## Saves

The hidden options keep the values in the save, and so does FULLSCREEN's: the 30 FPS LOCK has its own PlayerPrefs key.
The resolution and fullscreen flag are applied through `ScreenMode`, which ignores them on the PS Vita.
The rumble flag has no vibration to drive.
The keyboard maps keep their PlayerPrefs.

## Testing in the PC game

`uv run tools/rewriter/pc_test.py <Steam Managed> <copy>/Mother Russia Bleeds_Data/Managed` puts the patched assemblies into a copy of the game, under their original names.
It also turns the copy's audio off in its globalgamemanagers and gives it a windowed 960x544 save.
The copy has no `steam_api64.dll`, so the game runs in its Steam-free mode.
Run the copy only through `tools/run_player.py`, which starts it on a separate Windows desktop with a timeout, `-mrb-mute` and Windows' per-app mute.
No input reaches the PC's desktop.
`tools/compat/MenuTest.cs` drives the menus from inside the game, and only off the PS Vita: `-mrb-menu-script "wait:15,start,down,confirm,shot:options,..."` and `-mrb-shots <dir>` (`Application.CaptureScreenshot`).
Each step is logged as MRB_TEST with the item it selected.
`switch:1` and `switch:-1` are the selected option's right and left (the menu's `SwitchOptions`).
`ach:1` and `ach:-1` are the achievements screen's right and left page (the menu's `SwitchAchievement` and its arrows, as a press does).
The PC game keeps PlayerPrefs in the registry. A copy made by `pc_test.py` since 2026-11-30 has its own key, `HKCU\Software\MRB PC Test Copy\Mother Russia Bleeds`, not the Steam game's `Le Cartel Studio` one (docs/diag.md, "On the PC copy"), so a test that changes the 30 FPS LOCK leaves `mrb_fps_lock_h3019664886` only there.
The PC player runs no `RuntimeInitializeOnLoadMethod` of MrbCompat (it isn't one of the build's assemblies), so `Menus.MainMenu` and `PauseMenu` start the test driver.
The PC player writes its log to `Mother Russia Bleeds_Data/output_log.txt`, not to run_player's log.

    uv run tools/run_player.py "work/pcgame/mrb/Mother Russia Bleeds.exe" work/menu-shots/vita.log --timeout 150 -- -mrb-vita-menus -mrb-menu-script "<steps>" -mrb-shots <dir>

The driver can't press Rewired buttons, so the player selection screen and the levels aren't scripted.
`pause` opens the pause menu over the main menu, which is enough to check its lists.

## On the PS Vita

To check on the PS Vita, look for these lines in `ux0:data/MRB/log.txt`:
- `MRB_MENUS main menu: main -Text2Leaderboard -Text6Quit ...; options -Text5Resolution ...; 5 navigation links moved`
- `MRB_MENUS pause menu: pause -6ButtonDesktop ...; options -Text5Resolution -Text11Rumble ...; 4 navigation links moved`
- `MRB_FPSLOCK off -> vsync 1 (was 1, target_fps -1; startup)` (or `on -> vsync 2` once it is on)

Then:
- walk the lists up and down, and open and close CONTROLS in both menus;
- check that the player selection shows only PLAYER 1, that Cross adds only PLAYER 1, and that the ready screen shows the ADD BOT prompt (or hides it outside VERSUS when `-mrb-players solo` is passed);
- check that a level's HUD shows no PRESS START for players 2-4;
- check that the loading screen says PRESS START;
- in both options lists, check that 30 FPS LOCK sits between MUSIC and GAMMA with no gap, that up and down pass over it in order, and that left and right switch it between OFF and ON, each change logging `MRB_FPSLOCK on -> vsync 2` or `off -> vsync 1` and, 3 s later, `MRB_FPSLOCK measured`: about 30 fps with ON, and whatever the scene reaches up to 60 with OFF;
- with ON, play a level and check that the motion is even (a frame every second vblank, no alternating 1/3-vblank frames) and that the measured rate holds 30 where OFF ran 30-60;
- quit, start the game again and check that the row still says ON and the log starts with `MRB_FPSLOCK on -> vsync 2 (... startup)`.
