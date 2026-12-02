using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

// The game's menus on the PS Vita, without what only a PC has. The rewriter (rewriter/MenuPasses.cs,
// PatchMenus) calls these; docs/menus.md lists every item and why.
// - Menu (the Menu scene). Its main list loses LEADERBOARD (Steam's; without Steam it only says "not
//   available") and QUIT GAME; its OPTIONS lose RESOLUTION (the PS Vita's screen is always 960x544).
// - PauseMenu (GlobalObject.prefab, in every level). Its list loses RETURN TO DESKTOP, its OPTIONS lose
//   RESOLUTION and RUMBLE (the PS Vita has no vibration).
// - FULLSCREEN, in both OPTIONS, becomes 30 FPS LOCK (FpsLock): its label and ON/OFF value are set after the
//   game's (OptionTexts, at the end of Menu.Update's text setup and of PauseMenu.InitTexts), and its left and
//   right toggle the lock instead of the screen mode (SwitchOption, in both SwitchOptions), as HINTS does: the
//   pause menu's navigate sound, none in the main menu's. Confirm does nothing there, as on the game's toggles.
// - CONTROLS in both opens the move list (the pad's picture) at once: the INPUT MAPPING screen it opened is
//   the keyboard's (the PS Vita has none). Closing the move list (Circle or Left) closes CONTROLS, as the
//   mapping screen's own cancel does.
// - Player slots. The player selection screen and the levels' "press start" join prompts open a slot for
//   every player with a joystick or one of the two keyboard maps (on Player1 and Player2 by default). On the PS
//   Vita only player 1's keyboard map counts (KeyboardPlayer; player 1 has the pad anyway) and only joysticks
//   that are a connected pad (JoystickCount), so no slot opens for a player who has nothing to press; player 1
//   can still add bots, and a PS TV's extra pads open their slots.
// - The loading screen says PRESS START, not the PS4's PRESS OPTIONS (PromptKey).
// Hidden items are deactivated. The rows below a hidden one move up by its height, with their panels (an
// option's value and arrows, the field <option>_panel) and the list's followers (the pause options' BACK), and
// every explicit navigation link to a hidden item goes on to the item after it in the same direction, so the
// game's own up/down handling (Menu.Update and PauseMenu.Update follow Button.navigation) never lands on one.
// The game's saved values for the hidden options are left as they are (the screen mode does nothing on the PS
// Vita: ScreenMode; rumble has nothing to drive).
//   -mrb-menus game    the game's own menus on the PS Vita
//   -mrb-vita-menus    these menus off the PS Vita (to test them in the PC game)
namespace MrbCompat
{
    public static class Menus
    {
        static bool? trimmed;

        public static bool Trimmed
        {
            get
            {
                if (trimmed == null)
                {
                    trimmed = Platform.Vita ? Platform.Value("-mrb-menus") != "game" : Array.IndexOf(Platform.Args, "-mrb-vita-menus") >= 0;
                    if (trimmed.Value) Debug.Log("MRB_MENUS no PC items: leaderboard, quit, fullscreen (30 FPS LOCK instead), resolution, rumble, input mapping, player 2's keyboard slot");
                }
                return trimmed.Value;
            }
        }

        // Remapping.GetKeyboardAssignement's answer (the player a keyboard map is on, 0 none) where the game opens
        // player slots (Menu.ShowPlayers, GameManager.CheckPlayerSelections).
        public static int KeyboardPlayer(int player) { return Trimmed && player != 1 ? 0 : player; }

        // rewired_players[i].controllers.joystickCount where the game opens player slots (as KeyboardPlayer). The PS
        // Vita player reports four Unity joystick slots whatever is connected, all but the pad's with an empty
        // name, and Rewired makes a joystick of each and hands them out to Player1-4, so every player had "a pad"
        // and every slot invited a player. There a joystick counts only if its Unity slot (Rewired's unityId,
        // 1-based) has a name, or is slot 1 (the PS Vita's own pad, whose name Unity reports only some seconds
        // after startup); a joystick of another input source (unityId 0) counts as Rewired says. A PS TV's second
        // pad has a name and still opens its slot.
        public static int JoystickCount(object controllers)
        {
            Type type = controllers.GetType();
            int count = (int)type.GetProperty("joystickCount").GetValue(controllers, null);
            if (!Trimmed || count == 0) return count;
            var joysticks = type.GetProperty("Joysticks").GetValue(controllers, null) as System.Collections.IEnumerable;
            if (joysticks == null) return count;
            string[] names = Input.GetJoystickNames();
            int pads = 0;
            foreach (object joystick in joysticks)
            {
                int unity = (int)joystick.GetType().GetProperty("unityId").GetValue(joystick, null);
                if (unity <= 1 || unity > names.Length || !string.IsNullOrEmpty(names[unity - 1])) pads++;
            }
            return pads;
        }

        // Optional solo-only mode on PS Vita (-mrb-players solo): hides ADD BOT and blocks Menu.AddBot outside VERSUS.
        // Defaults off so solo handheld players can add an AI bot partner with Triangle (needed for co-op play and the
        // 4 co-op trophies + Platinum); phantom human slots 2-4 remain hidden via KeyboardPlayer and JoystickCount.
        static bool? single;

        public static bool SinglePlayer
        {
            get
            {
                if (single == null)
                {
                    single = Trimmed && Platform.Value("-mrb-players") == "solo";
                    if (single.Value) Debug.Log("MRB_MENUS one player: bots only in VERSUS");
                }
                return single.Value;
            }
        }

        static MethodInfo gameMode;

        // Menu.AddBot's start: true (no bot) when single player and the mode isn't VERSUS.
        public static bool NoBot(MonoBehaviour menu)
        {
            if (!SinglePlayer) return false;
            int mode = -1;
            try
            {
                if (gameMode == null) gameMode = menu.GetType().GetMethod("GetGameModeIndex", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                mode = (int)gameMode.Invoke(menu, null);
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_MENUS game mode: " + exception.Message);
            }
            return mode != 1;
        }

        // The ADD BOT prompt's SetActive(value) in Menu.Update.
        public static bool BotPrompt(bool value, MonoBehaviour menu) { return value && !NoBot(menu); }

        // The loading screen's key for the Sony prompts, PRESS_OPTIONS (the PS4's button): PRESS_START on the PS Vita.
        public static string PromptKey(string key)
        {
            return Trimmed && key == "PRESS_OPTIONS" ? "PRESS_START" : key;
        }

        // Whether CONTROLS is the move list only (Menu and PauseMenu FillControlPanel, CancelControlsPanel).
        public static bool MoveListOnly() { return Trimmed; }

        // CancelControlsPanel there: the move list closes with CONTROLS, through the cancel of the mapping
        // screen's first entry (its sound, the panel's fade, CONTROLS selected again).
        public static void CloseMoveList(MonoBehaviour menu)
        {
            var image = Field(menu, "controls_panel_image") as Image;
            if (image != null) image.enabled = false;
            GameObject first = Object(menu, "text_input_player1");
            if (first != null) ExecuteEvents.Execute(first, new BaseEventData(EventSystem.current), ExecuteEvents.cancelHandler);
        }

        class Rows
        {
            public string Name;
            public string[] Entries, Hidden;
            public bool Panels;              // each entry X has its panel X_panel (CONTROLS' is the mapping screen: not moved)
            public string[] Followers = { };  // below the list: they move up by all the hidden rows
            public string[] Attached = { };   // "entry:field": the field's object moves with the entry
            public string[] Pinned = { };     // inside an attached object, but they stay where they were
            public bool Center;              // the rows end centered where the whole list was (a box around them)
        }

        static readonly Rows[] MainLists =
        {
            new Rows
            {
                Name = "main", Entries = new[] { "text_leaderboard", "text_achievements", "text_options", "text_credits", "text_quit" },
                Hidden = new[] { "text_leaderboard", "text_quit" },
                // The options box, whose tab points at OPTIONS; the CONTROLS screen in it is the whole screen.
                Attached = new[] { "text_options:options" },
                Pinned = new[] { "controls_panel" },
            },
            new Rows
            {
                Name = "options", Panels = true,
                Entries = new[] { "controls", "language", "sfx", "music", "fullscreen", "resolution", "gamma", "hints", "display" },
                Hidden = new[] { "resolution" },
                Center = true,
            },
        };

        static readonly Rows[] PauseLists =
        {
            new Rows
            {
                Name = "pause", Entries = new[] { "resume", "text_load_last", "text_restart", "text_options", "text_menu", "text_desktop" },
                Hidden = new[] { "text_desktop" },
            },
            new Rows
            {
                Name = "options", Panels = true,
                Entries = new[] { "controls", "sfx", "music", "fullscreen", "resolution", "gamma", "hints", "friendly_fire", "display", "shake", "rumble" },
                Hidden = new[] { "resolution", "rumble" },
                Followers = new[] { "text_back" },
            },
        };

        // Menu.Start's end.
        public static void MainMenu(MonoBehaviour menu)
        {
            MenuTest.Install();
            FpsLock.Start();
            if (Trimmed) Trim(menu, "main menu", MainLists);
        }

        // PauseMenu.Start's end.
        public static void PauseMenu(MonoBehaviour menu)
        {
            MenuTest.Install();
            FpsLock.Start();
            if (Trimmed) Trim(menu, "pause menu", PauseLists);
        }

        public const string FpsLockLabel = "30 FPS LOCK";

        // After the game sets the options' texts (Menu.Update's first frame and after a language change,
        // PauseMenu.InitTexts): the FULLSCREEN row's label and value are the 30 FPS LOCK's. The label is English in
        // every language; ON and OFF are the game's own (Traduction keys ON, OFF).
        public static void OptionTexts(MonoBehaviour menu)
        {
            if (!Trimmed) return;
            var label = Field(menu, "text_fullscreen") as Text;
            if (label != null) label.text = FpsLockLabel;
            GameObject panel = Object(menu, "fullscreen_panel");
            Transform value = panel == null ? null : panel.transform.Find("Switch");
            Text text = value == null ? null : value.GetComponent<Text>();
            if (text != null) text.text = Translate(menu, FpsLock.On ? "ON" : "OFF").ToUpper();
        }

        // SwitchOptions(go, dir), after its transition_time = 0.5 (so a held direction repeats at the game's pace):
        // true, and the game's code is skipped, when go is the FULLSCREEN row on the PS Vita, whose left and right
        // toggle the 30 FPS LOCK.
        public static bool SwitchOption(MonoBehaviour menu, GameObject go, int dir)
        {
            if (!Trimmed || go == null || go != Object(menu, "fullscreen")) return false;
            FpsLock.Toggle();
            OptionTexts(menu);
            if (menu.GetType().Name == "PauseMenu") PlayNavigate(menu);
            return true;
        }

        // Toolbox.language.GetData(key), or the key.
        static string Translate(MonoBehaviour menu, string key)
        {
            try
            {
                Type toolbox = menu.GetType().Assembly.GetType("Toolbox");
                object language = toolbox == null ? null : toolbox.GetField("language", BindingFlags.Static | BindingFlags.Public).GetValue(null);
                MethodInfo getData = language == null ? null : language.GetType().GetMethod("GetData", new[] { typeof(string) });
                string text = getData == null ? null : getData.Invoke(language, new object[] { key }) as string;
                return string.IsNullOrEmpty(text) ? key : text;
            }
            catch (Exception)
            {
                return key;
            }
        }

        // menu.PlaySound(Soundbank.navigate_sound), as the pause menu's HINTS does.
        static void PlayNavigate(MonoBehaviour menu)
        {
            try
            {
                Type soundbank = menu.GetType().Assembly.GetType("Soundbank");
                object sound = soundbank == null ? null : soundbank.GetField("navigate_sound", BindingFlags.Static | BindingFlags.Public).GetValue(null);
                MethodInfo play = menu.GetType().GetMethod("PlaySound", new[] { typeof(string) });
                if (sound != null && play != null) play.Invoke(menu, new[] { sound });
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_MENUS navigate sound: " + exception.Message);
            }
        }

        static void Trim(MonoBehaviour menu, string what, Rows[] lists)
        {
            var hidden = new HashSet<Selectable>();
            var report = new List<string>();
            foreach (Rows list in lists)
            {
                GameObject[] entries = list.Entries.Select(f => Object(menu, f)).ToArray();
                GameObject[] pinned = list.Pinned.Select(f => Object(menu, f)).Where(g => g != null).ToArray();
                Vector3[] pins = pinned.Select(g => g.transform.position).ToArray();
                GameObject[][] companions = list.Entries.Select(f =>
                    list.Attached.Where(a => a.StartsWith(f + ":")).Select(a => Object(menu, a.Substring(f.Length + 1)))
                        .Concat(new[] { list.Panels && f != "controls" ? Object(menu, f + "_panel") : null })
                        .Where(g => g != null).ToArray()).ToArray();
                var hide = new HashSet<GameObject>(list.Hidden.Select(f => Object(menu, f)).Where(g => g != null));
                // A follower moves with its button (BACK's text is on a child of it).
                GameObject[] followers = list.Followers.Select(f => Object(menu, f)).Where(g => g != null)
                                             .Select(g => g.GetComponentInParent<Selectable>() != null ? g.GetComponentInParent<Selectable>().gameObject : g)
                                             .ToArray();
                float moved = Compact(entries, companions, hide, followers, list.Center);
                for (int p = 0; p < pinned.Length; p++) pinned[p].transform.position = pins[p];
                foreach (GameObject entry in hide)
                {
                    Selectable selectable = entry.GetComponent<Selectable>();
                    if (selectable != null) hidden.Add(selectable);
                }
                report.Add(list.Name + " -" + string.Join(" -", hide.Select(g => g.name).ToArray()) + " (up " + moved + ")");
            }
            int links = Relink(menu.transform, hidden);
            Debug.Log("MRB_MENUS " + what + ": " + string.Join("; ", report.ToArray()) + "; " + links + " navigation links moved");
        }

        // Hides the hidden rows (and their companions: panel, attached objects) and moves each row below one up by
        // its height (the distance to the next row; the last row's, to the one above), with its companions; the
        // followers move up by all of them. Centered, every row then moves down by half of that. Rows are ordered by
        // their entries' heights on screen. Returns the hidden rows' height, in world units.
        static float Compact(GameObject[] entries, GameObject[][] companions, HashSet<GameObject> hide, GameObject[] followers, bool center)
        {
            int[] order = Enumerable.Range(0, entries.Length).Where(i => entries[i] != null)
                                    .OrderByDescending(i => entries[i].transform.position.y).ToArray();
            float[] y = order.Select(i => entries[i].transform.position.y).ToArray();
            float up = 0f;
            var rowMoves = new List<int>();
            var shifts = new List<float>();
            for (int k = 0; k < order.Length; k++)
            {
                int i = order[k];
                if (hide.Contains(entries[i]))
                {
                    up += order.Length == 1 ? 0f : k + 1 < order.Length ? y[k] - y[k + 1] : y[k - 1] - y[k];
                    entries[i].SetActive(false);
                    foreach (GameObject companion in companions[i]) companion.SetActive(false);
                    continue;
                }
                rowMoves.Add(i);
                shifts.Add(up);
            }
            float half = center ? up / 2f : 0f;
            for (int r = 0; r < rowMoves.Count; r++)
            {
                Move(entries[rowMoves[r]], shifts[r] - half);
                foreach (GameObject companion in companions[rowMoves[r]]) Move(companion, shifts[r] - half);
            }
            foreach (GameObject follower in followers) Move(follower, up);
            return up;
        }

        static void Move(GameObject target, float up)
        {
            if (target != null && up != 0f) target.transform.position += new Vector3(0f, up, 0f);
        }

        // Every explicit link (up, down, left, right) to a hidden selectable under the menu goes on, in the same
        // direction, to the first one that isn't hidden (or nowhere). Returns the links changed.
        static int Relink(Transform root, HashSet<Selectable> hidden)
        {
            int changed = 0;
            foreach (Selectable selectable in root.GetComponentsInChildren<Selectable>(true))
            {
                if (hidden.Contains(selectable)) continue;
                Navigation navigation = selectable.navigation;
                if (navigation.mode != Navigation.Mode.Explicit) continue;
                Selectable up = Skip(navigation.selectOnUp, hidden, s => s.navigation.selectOnUp);
                Selectable down = Skip(navigation.selectOnDown, hidden, s => s.navigation.selectOnDown);
                Selectable left = Skip(navigation.selectOnLeft, hidden, s => s.navigation.selectOnLeft);
                Selectable right = Skip(navigation.selectOnRight, hidden, s => s.navigation.selectOnRight);
                int before = changed;
                if (up != navigation.selectOnUp) { navigation.selectOnUp = up; changed++; }
                if (down != navigation.selectOnDown) { navigation.selectOnDown = down; changed++; }
                if (left != navigation.selectOnLeft) { navigation.selectOnLeft = left; changed++; }
                if (right != navigation.selectOnRight) { navigation.selectOnRight = right; changed++; }
                if (changed != before) selectable.navigation = navigation;
            }
            return changed;
        }

        static Selectable Skip(Selectable target, HashSet<Selectable> hidden, Func<Selectable, Selectable> next)
        {
            for (int steps = 0; target != null && hidden.Contains(target); steps++)
            {
                if (steps > hidden.Count) return null;  // a loop of hidden items
                target = next(target);
            }
            return target;
        }

        // The game's field <name> on the menu (a GameObject, or a component's GameObject), or null.
        static GameObject Object(MonoBehaviour menu, string name)
        {
            object value = Field(menu, name);
            var component = value as Component;
            return component != null ? component.gameObject : value as GameObject;
        }

        static object Field(MonoBehaviour menu, string name)
        {
            FieldInfo field = menu.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field == null)
            {
                Debug.LogWarning("MRB_MENUS " + menu.GetType().Name + " has no field " + name);
                return null;
            }
            var value = field.GetValue(menu) as UnityEngine.Object;
            return value == null ? null : (object)value;
        }
    }
}
