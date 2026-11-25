# Menus

On the PS Vita the game's menus leave out what only a PC has, the way huntdown-vita's port does.
The rules are in `tools/compat/Menus.cs` (MrbCompat `Menus`), and the rewriter's `PatchMenus` pass (`tools/rewriter/MenuPasses.cs`, 16 sites) calls them.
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
- The game modes (STORY, VERSUS, SURVIVAL, CHALLENGES) stay. Versus works against bots.

Options (main menu):
- FULLSCREEN and RESOLUTION go. The PS Vita's screen is always 960x544, and `ScreenMode` already makes the game's resolution calls do nothing there.
- CONTROLS opens the move list straight away (the pad's picture, `FillMoveList`). In the PC game it opened INPUT MAPPING, the keyboard remapping screen, with the move list one press to the right. The PS Vita has no keyboard. Circle or Left closes the move list, and CONTROLS is selected again.
- LANGUAGE, SFX, MUSIC, GAMMA, HINTS and DISPLAY stay.

Pause menu (`PauseMenu`):
- RETURN TO DESKTOP goes, for the same reason as QUIT GAME.
- RESUME, LOAD LAST CHECKPOINT, RESTART, OPTIONS and RETURN TO MENU stay.

Options (pause menu):
- FULLSCREEN and RESOLUTION go.
- RUMBLE goes. The PS Vita has no vibration.
- CONTROLS opens the move list, as in the main menu.
- SFX, MUSIC, GAMMA, HINTS, FRIENDLY FIRE, DISPLAY, SHAKE and BACK stay.

Players:
- The player selection screen opens a slot, with its "PRESS (button)" prompt, for every Rewired player that has a joystick or one of the two keyboard maps. The levels' "press start" join prompts follow the same rule (`GameManager.CheckPlayerSelections`).
- The keyboard maps are on Player1 and Player2 by default, so on the PS Vita PLAYER 2's slot would ask for a button that nobody can press.
- There, only Player1's keyboard map counts (`Menus.KeyboardPlayer`, at the four calls of `Remapping.GetKeyboardAssignement` in `Menu.ShowPlayers` and the two in `CheckPlayerSelections`). Player 1 has the pad anyway.
- The joysticks need the same care. The PS Vita player reports four Unity joystick slots whatever is connected, and all but the pad's have an empty name (`MRB_REWIRED joystick slots: 1="PS Vita", 2="", 3="", 4=""`). Rewired makes a joystick of each (`joysticks 4`) and hands them to Player1-4, so every player had a joystick, and the first Vita3K build showed PRESS START for players 2-4 at the top of the level.
- The `controllers.joystickCount` read in each of those two places goes through `Menus.JoystickCount`. On the PS Vita, it counts a joystick only if its Unity slot (Rewired's 1-based `unityId`) has a name, or is slot 1, the built-in pad, whose name Unity fills in only some seconds after startup.
- Player 1 can still add bots (Triangle), which open the other slots as before.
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

The hidden options keep the values in the save.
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
The PC player runs no `RuntimeInitializeOnLoadMethod` of MrbCompat (it isn't one of the build's assemblies), so `Menus.MainMenu` and `PauseMenu` start the test driver.
The PC player writes its log to `Mother Russia Bleeds_Data/output_log.txt`, not to run_player's log.

    uv run tools/run_player.py "work/pcgame/mrb/Mother Russia Bleeds.exe" work/menu-shots/vita.log --timeout 150 -- -mrb-vita-menus -mrb-menu-script "<steps>" -mrb-shots <dir>

The driver can't press Rewired buttons, so the player selection screen and the levels aren't scripted.
`pause` opens the pause menu over the main menu, which is enough to check its lists.

## On the PS Vita

To check on the PS Vita, look for these lines in `ux0:data/MRB/log.txt`:
- `MRB_MENUS main menu: main -Text2Leaderboard -Text6Quit ...; options -Text4Fullscreen -Text5Resolution ...; 5 navigation links moved`
- `MRB_MENUS pause menu: pause -6ButtonDesktop ...; options -Text4Fullscreen -Text5Resolution -Text11Rumble ...; 4 navigation links moved`

Then:
- walk the lists up and down, and open and close CONTROLS in both menus;
- check that the player selection shows only PLAYER 1 until a bot is added;
- check that a level's HUD shows no PRESS START for players 2-4;
- check that the loading screen says PRESS START.
