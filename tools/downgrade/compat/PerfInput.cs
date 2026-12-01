using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using UnityEngine;

// The game's input on the PS Vita without Rewired's frame (docs/perf.md), from huntdown-vita's RewiredDirect (same
// author). Rewired's InputManager_Base.Update rebuilds every controller, player and action each frame to answer the
// game's reads: 1.2-1.6 ms of every frame on the console even with its keyboard off and only the pad's slot read.
// Once Rewired's Player1 has the PS Vita's pad and no other player has a joystick, the rewriter's patches
// (rewriter/PerfPasses.cs, AnswerRewiredDirect) have InputManager_Base.Update return at once (SkipRewired) and the
// game's reads through Rewired.Player (GetButton, GetButtonDown, GetButtonUp, GetAxis, GetAxisRaw,
// GetNegativeButtonDown by action name; the HUD, the menus' input module, the players) answered here, from the pad's
// Unity buttons and axes read once a frame, mapped as Rewired's PS Vita maps map them:
//   SonyPlaystationVita.asset (Rewired's hardware map): elements 4-11 are Unity joystick buttons 0-7 (Cross, Circle,
//   Square, Triangle, L, R, Select, Start); the left stick is axes 1 and 2 (the second inverted), dead zone 0.2,
//   radial (the Input Manager's defaultJoystickAxis2DDeadZoneType 1); the d-pad is axes 7 (up +) and 6 (right +).
//   The game's PS Vita joystick map (rewriter/rewired_assets.py): Jump Cross, Grab Circle, Punch Square, Kick
//   Triangle, Sample L, Dash R, Select Select, Start Start, Up/Right/Down/Left the d-pad, Horizontal/Vertical the stick.
// An axis action counts as a pressed button past 0.5 (Rewired's button dead zone), its negative button below -0.5;
// a d-pad direction is pressed past 0.5. Rewired's System player reads every controller, so it answers as Player1;
// Player2-4 have no joystick: nothing pressed (matched by their runtime ids: Reads).
// Until Player1 has the pad, and whenever that stops, Rewired runs and answers as before.
//   -mrb-rewired-direct on|off|check   on: answered here; on is the PS Vita's default (check dir4-11-check, 2026-11-26: 95,920 answers, 0 differed); off: Rewired answers; check: Rewired answers and
//                                      each answer is compared with this one (MRB_DIRECT lines for each that differs,
//                                      a count every 600 frames)
namespace MrbCompat
{
    public static class PerfInput
    {
        const int Off = 0, On = 1, Check = 2;
        const float DeadZone = 0.2f, ButtonDeadZone = 0.5f;
        static readonly Guid VitaPad = new Guid("d2aef070-7caa-42ff-b2dc-daac7e4a62b4");
        static int mode = -1;

        // The actions this answers; the first two are axes.
        static readonly string[] Actions = { "Horizontal", "Vertical", "Jump", "Grab", "Punch", "Kick", "Sample", "Dash", "Select", "Start", "Up", "Right", "Down", "Left" };
        const int MoveX = 0, MoveY = 1, FirstButton = 2, DpadUp = 10;
        // Unity joystick button of each button action (Jump to Start), -1 for the d-pad's.
        static readonly int[] ActionButtons = { -1, -1, 0, 1, 2, 3, 4, 5, 6, 7, -1, -1, -1, -1 };

        static readonly float[] values = new float[Actions.Length];
        static int held, heldBefore, negative, negativeBefore, readFrame = -1;
        static int slot;
        static string[] axisNames;
        static bool engaged, failed;

        static Type reInput;
        static object[] helpers;     // Player1..4's ControllerHelper, then System's
        static PropertyInfo countProperty, joysticksProperty;
        static object firstPlayer;
        static object joystick;
        static int lookedAt = -1000, namesAt = -1000;

        static int Mode
        {
            get
            {
                if (mode < 0)
                {
                    // Off by default until a console check run (-mrb-rewired-direct check) shows Rewired and this agreeing.
                    string value = Platform.Value("-mrb-rewired-direct") ?? (Platform.Vita ? "on" : "off");
                    mode = value == "check" ? Check : value == "on" && Platform.Vita ? On : Off;
                    if (mode != Off) Debug.Log("MRB_DIRECT mode " + value);
                }
                return mode;
            }
        }

        // InputManager_Base.Update's start, once a frame: follows the pad, reads it, and says whether Rewired's frame
        // is skipped.
        public static bool SkipRewired()
        {
            if (Mode == Off) return false;
            try
            {
                Follow();
            }
            catch (Exception exception)
            {
                failed = true;
                engaged = false;
                Debug.Log("MRB_DIRECT failed, Rewired answers from now on: " + exception);
            }
            if (engaged) Read();
            return engaged && mode == On;
        }

        // The game's read: 0 Rewired answers, 1 answered here, 2 Rewired answers and is checked.
        public static int Answering()
        {
            // The pad is read where Rewired would read it (its Update), so a read before it in a frame sees the last
            // frame's state, as with Rewired.
            if (!engaged || mode == Off) return 0;
            return mode == On ? 1 : 2;
        }

        public static bool Button(int player, string action)
        {
            int i = Reads(player) ? IndexOf(action) : -1;
            return i >= 0 && (held & 1 << i) != 0;
        }

        public static bool ButtonDown(int player, string action)
        {
            int i = Reads(player) ? IndexOf(action) : -1;
            return i >= 0 && (held & ~heldBefore & 1 << i) != 0;
        }

        public static bool ButtonUp(int player, string action)
        {
            int i = Reads(player) ? IndexOf(action) : -1;
            return i >= 0 && (~held & heldBefore & 1 << i) != 0;
        }

        public static bool NegativeButtonDown(int player, string action)
        {
            int i = Reads(player) ? IndexOf(action) : -1;
            return i >= 0 && (negative & ~negativeBefore & 1 << i) != 0;
        }

        public static float Axis(int player, string action)
        {
            int i = Reads(player) ? IndexOf(action) : -1;
            return i >= 0 ? values[i] : 0f;
        }

        // Player1 has the pad; Rewired's System player reads every controller too, so it answers as Player1. The ids
        // are the players' runtime ids, read from the players (FindPlayers): Rewired numbers its players from 0 at
        // runtime whatever the asset's ids (Player1 1, ..., System 9999999), so Player1 is 0 and Player2 is 1. Until
        // 2026-11-27 this answered ids 0 and 1 as the pad, so Player2 read the pad too, and pressing Cross on the
        // player selection screen added a second fighter on the same pad.
        static int systemId = int.MinValue, firstId = int.MinValue;
        static bool zeroIsSystem;

        static bool Reads(int player)
        {
            return player == firstId || player == systemId || (player == 0 && zeroIsSystem);
        }

        static int IndexOf(string action)
        {
            for (int i = 0; i < Actions.Length; i++)
                if (ReferenceEquals(Actions[i], action)) return i;
            for (int i = 0; i < Actions.Length; i++)
                if (Actions[i] == action) return i;
            return -1;
        }

        static void Follow()
        {
            if (failed) return;
            if (helpers == null && !FindPlayers()) return;
            int frame = Time.frameCount;
            if (frame - lookedAt < 10 && !(engaged && frame - namesAt >= 120)) return;
            if (frame - lookedAt >= 10)
            {
                lookedAt = frame;
                // Rewired makes a joystick for each of Unity's 4 slots, named or not, and shares them out among the
                // players (seen on the console: "joysticks 4" with only slot 1 named "PS Vita"). What counts is the
                // joysticks in a slot Unity names: Player1 must have exactly one, the PS Vita's, and nobody else any.
                object pad = null;
                int padsOfPlayer1 = 0;
                bool others = false;
                for (int i = 0; i < helpers.Length; i++)
                    foreach (object each in (IEnumerable)joysticksProperty.GetValue(helpers[i], null))
                    {
                        int unitySlot = (int)Property(each, "unityId");
                        if (unitySlot < 1 || unitySlot > 4 || !SlotHasPad(unitySlot)) continue;
                        if (i > 0) others = true;
                        else
                        {
                            pad = each;
                            padsOfPlayer1++;
                        }
                    }
                if (others || padsOfPlayer1 != 1) pad = null;
                if (pad != joystick || (pad == null && engaged))
                {
                    int unitySlot = 0;
                    if (pad != null && (Guid)Property(pad, "hardwareTypeGuid") == VitaPad) unitySlot = (int)Property(pad, "unityId");
                    if (unitySlot < 1 || unitySlot > 4 || !SlotHasPad(unitySlot)) unitySlot = 0;
                    namesAt = frame;
                    Debug.Log("MRB_DIRECT Player1's pad: " + (pad == null ? "none" : Property(pad, "name") + " in slot " + Property(pad, "unityId")) +
                              (unitySlot > 0 ? ", read directly" : ", left to Rewired"));
                    Engage(pad, unitySlot);
                }
            }
            if (engaged && frame - namesAt >= 120)
            {
                namesAt = frame;
                if (!SlotHasPad(slot))
                {
                    Debug.Log("MRB_DIRECT slot " + slot + " is empty: Rewired answers");
                    object pad = joystick;
                    Engage(null, 0);
                    joystick = pad;
                }
            }
        }

        static int Count(object helper)
        {
            return (int)countProperty.GetValue(helper, null);
        }

        static bool SlotHasPad(int unitySlot)
        {
            string[] names = Input.GetJoystickNames();
            return unitySlot <= names.Length && !string.IsNullOrEmpty(names[unitySlot - 1]);
        }

        static void Engage(object pad, int unitySlot)
        {
            joystick = pad;
            if (unitySlot == slot && engaged == unitySlot > 0) return;
            slot = unitySlot;
            engaged = slot > 0;
            if (engaged)
            {
                axisNames = new[] { 1, 2, 6, 7 }.Select(axis => "Joy" + slot + "Axis" + axis).ToArray();
                // The frame before is what Rewired last answered, so a press across the switch is seen once.
                readFrame = -1;
                Read();
                heldBefore = RewiredHeld();
                negativeBefore = negative;
            }
            Debug.Log("MRB_DIRECT " + (engaged ? "reads slot " + slot + (mode == On ? ", Rewired's frame skipped" : "") : "off: Rewired answers"));
        }

        static void Read()
        {
            int frame = Time.frameCount;
            if (frame == readFrame) return;
            readFrame = frame;
            heldBefore = held;
            negativeBefore = negative;
            int now = 0, minus = 0;
            int firstKey = (int)KeyCode.Joystick1Button0 + 20 * (slot - 1);
            for (int i = FirstButton; i < Actions.Length; i++)
            {
                int button = ActionButtons[i];
                bool down = button >= 0 && Input.GetKey((KeyCode)(firstKey + button));
                if (down) now |= 1 << i;
                values[i] = down ? 1f : 0f;
            }
            float padX = Input.GetAxisRaw(axisNames[2]), padY = Input.GetAxisRaw(axisNames[3]);
            Press(ref now, DpadUp, padY > ButtonDeadZone);
            Press(ref now, DpadUp + 1, padX > ButtonDeadZone);
            Press(ref now, DpadUp + 2, padY < -ButtonDeadZone);
            Press(ref now, DpadUp + 3, padX < -ButtonDeadZone);
            float x = Input.GetAxisRaw(axisNames[0]), y = -Input.GetAxisRaw(axisNames[1]);
            float magnitude = Mathf.Sqrt(x * x + y * y);
            if (magnitude < DeadZone) x = y = 0f;
            else
            {
                float scale = (magnitude - DeadZone) / (1f - DeadZone) / magnitude;
                x = Mathf.Clamp(x * scale, -1f, 1f);
                y = Mathf.Clamp(y * scale, -1f, 1f);
            }
            values[MoveX] = x;
            values[MoveY] = y;
            if (x > ButtonDeadZone) now |= 1 << MoveX;
            if (y > ButtonDeadZone) now |= 1 << MoveY;
            if (x < -ButtonDeadZone) minus |= 1 << MoveX;
            if (y < -ButtonDeadZone) minus |= 1 << MoveY;
            held = now;
            negative = minus;
        }

        static void Press(ref int bits, int index, bool down)
        {
            if (down) bits |= 1 << index;
            values[index] = down ? 1f : 0f;
        }

        static int RewiredHeld()
        {
            MethodInfo getButton = firstPlayer.GetType().GetMethod("GetButton", new[] { typeof(string) });
            int bits = 0;
            for (int i = 0; i < Actions.Length; i++)
                if ((bool)getButton.Invoke(firstPlayer, new object[] { Actions[i] })) bits |= 1 << i;
            return bits;
        }

        static bool FindPlayers()
        {
            if (reInput == null)
                reInput = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Rewired.ReInput", false)).FirstOrDefault(t => t != null);
            if (reInput == null || !(bool)Property(null, "isReady", reInput)) return false;
            object players = Property(null, "players", reInput);
            MethodInfo getPlayer = players.GetType().GetMethod("GetPlayer", new[] { typeof(string) });
            string[] names = { "Player1", "Player2", "Player3", "Player4", "System" };
            var found = new object[names.Length];
            var ids = new int[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                object player = getPlayer.Invoke(players, new object[] { names[i] });
                if (player == null) throw new InvalidOperationException("no Rewired player " + names[i]);
                if (i == 0) firstPlayer = player;
                ids[i] = (int)Property(player, "id");
                found[i] = Property(player, "controllers");
            }
            firstId = ids[0];
            systemId = ids[names.Length - 1];
            // If no player has id 0, reads with id 0 are the System player's.
            zeroIsSystem = Array.IndexOf(ids, 0) < 0;
            Debug.Log("MRB_DIRECT Rewired players found; ids " + string.Join(" ", names.Select((n, i) => n + "=" + ids[i]).ToArray()) +
                      (zeroIsSystem ? "; id 0 counts as System" : ""));
            countProperty = found[0].GetType().GetProperty("joystickCount");
            joysticksProperty = found[0].GetType().GetProperty("Joysticks");
            helpers = found;
            return true;
        }

        static object Property(object target, string name, Type type = null)
        {
            type = type ?? target.GetType();
            const BindingFlags Public = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
            PropertyInfo property = type.GetProperty(name, Public);
            if (property != null) return property.GetValue(target, null);
            FieldInfo field = type.GetField(name, Public);
            if (field != null) return field.GetValue(target);
            throw new MissingMemberException(type.FullName, name);
        }

        // Check mode: Rewired's answer (returned to the game) against this one.
        static int checkedCount, differed, reportedAt;
        static readonly string[] Kinds = { "GetButton", "GetButtonDown", "GetButtonUp", "GetNegativeButtonDown", "GetAxis", "GetAxisRaw" };

        public static void CheckBool(bool rewired, int player, string action, int kind)
        {
            bool mine = kind == 0 ? Button(player, action) : kind == 1 ? ButtonDown(player, action) : kind == 2 ? ButtonUp(player, action) : NegativeButtonDown(player, action);
            Count(rewired != mine, player, action, kind, rewired.ToString(), mine.ToString());
        }

        public static void CheckFloat(float rewired, int player, string action, int kind)
        {
            float mine = Axis(player, action);
            Count(Mathf.Abs(rewired - mine) > 0.02f, player, action, kind, rewired.ToString("F3"), mine.ToString("F3"));
        }

        static void Count(bool differs, int player, string action, int kind, string rewired, string mine)
        {
            checkedCount++;
            if (differs)
            {
                differed++;
                if (differed <= 300)
                    Debug.Log("MRB_DIRECT differs " + Kinds[kind] + "(" + action + ") player " + player + ": Rewired " + rewired + ", direct " + mine + " at " + Time.frameCount);
            }
            if (Time.frameCount - reportedAt >= 600)
            {
                reportedAt = Time.frameCount;
                Debug.Log("MRB_DIRECT checked " + checkedCount + " answers, " + differed + " differed");
            }
        }
    }
}
