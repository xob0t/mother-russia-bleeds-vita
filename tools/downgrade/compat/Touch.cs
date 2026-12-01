using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

// Life and Berserk on the PS Vita's front touchscreen (the PS4's L2 and R2; the PS Vita's L and R are Sample and
// Dash, tools/rewriter/rewired_assets.py). A touch that starts on the left half of the screen holds Life, one on
// the right half Berserk, until it ends: a finger keeps the zone it started in, so sliding across the middle
// never presses the other one. Zones are held while any finger that started in them is down; pressed (down) in
// the first frame one is held, released (up) in the first frame none is.
// The rewriter (PatchTouchZones) follows each of the game's reads of the two actions, Player.UpdateHuman's
// rewired_player.GetButton("Life"), GetButtonDown("Life") and the Berserk ones, with Held, Down or Up(value the
// game read, the Player, Rewired player id, action): for Rewired's Player1 on the PS Vita the touch zone is or-ed
// in, as a second button on the same action would be. Everything else returns the game's value.
// Player1 is matched by its runtime id, read from Rewired (ReInput.players.GetPlayer("Player1").id, once Rewired
// is ready): Rewired numbers its players from 0 at runtime, so Player1 is 0 and Player2 1 (the console:
// "MRB_DIRECT Rewired players found; ids Player1=0 Player2=1 ..."). Until 2026-11-27 this matched id 1, so the
// zones fed Player2, whom nobody plays alone, and a touch healed or went berserk for nobody.
// While the game is paused (GameManager.IsPaused: Time.timeScale 0) the zones are let go without a release and
// touches are dropped; a touch that started during the pause stays ignored after it. The game's menus outside a
// level have no Player, so nothing reads the zones there.
// Unity 5.3 reports the front touchscreen in Input.touches on the PS Vita (the rear one is
// PSVitaInput.secondaryTouch*). Each zone change is logged (MRB_TOUCH), and the first read of each press that
// the zone makes true ("MRB_TOUCH Life read as pressed by Player1").
namespace MrbCompat
{
    public class TouchZones : MonoBehaviour
    {
        const int Life = 0, Berserk = 1;
        static readonly string[] names = { "Life", "Berserk" };
        static readonly Dictionary<int, int> fingers = new Dictionary<int, int>();  // finger id -> zone
        static readonly List<int> seen = new List<int>();
        static readonly bool[] held = new bool[2], was = new bool[2];
        static readonly bool[] told = new bool[2];
        static int frame = -1;
        static bool installed;
        static int firstId = int.MinValue, lookedAt = -1000;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            if (!Platform.Vita || installed) return;
            installed = true;
            var host = new GameObject("MrbTouchZones");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            host.AddComponent<TouchZones>();
        }

        // Each frame, before or at the first read (whichever comes first): the game's reads in a frame all see
        // the same state.
        static readonly int costUpdate = PerfCost.Id("TouchZones.Update");

        void Update()
        {
            long costStart = PerfCost.Start();
            try { UpdateTimed(); }
            finally { PerfCost.Stop(costUpdate, costStart); }
        }

        void UpdateTimed()
        {
            Advance();
        }

        static void Advance()
        {
            if (frame == Time.frameCount) return;
            frame = Time.frameCount;
            was[Life] = held[Life];
            was[Berserk] = held[Berserk];
            if (Time.timeScale == 0f)
            {
                if (held[Life] || held[Berserk] || fingers.Count > 0) Debug.Log("MRB_TOUCH paused: zones let go");
                fingers.Clear();
                held[Life] = held[Berserk] = was[Life] = was[Berserk] = told[Life] = told[Berserk] = false;
                return;
            }
            seen.Clear();
            float middle = Screen.width * 0.5f;
            for (int i = 0; i < Input.touchCount; i++)
            {
                Touch touch = Input.GetTouch(i);
                int zone;
                bool known = fingers.TryGetValue(touch.fingerId, out zone);
                if (touch.phase == TouchPhase.Began && !known)
                {
                    zone = touch.position.x < middle ? Life : Berserk;
                    fingers[touch.fingerId] = zone;
                    known = true;
                }
                if (!known) continue;  // started during a pause
                if (touch.phase == TouchPhase.Ended || touch.phase == TouchPhase.Canceled) fingers.Remove(touch.fingerId);
                else seen.Add(touch.fingerId);
            }
            // Fingers Unity no longer reports (no Ended seen) are gone too.
            if (fingers.Count != seen.Count)
                foreach (int finger in new List<int>(fingers.Keys))
                    if (!seen.Contains(finger)) fingers.Remove(finger);
            held[Life] = held[Berserk] = false;
            foreach (int zone in fingers.Values) held[zone] = true;
            for (int zone = 0; zone < 2; zone++)
                if (held[zone] != was[zone])
                {
                    if (!held[zone]) told[zone] = false;
                    Debug.Log("MRB_TOUCH " + names[zone] + (held[zone] ? " pressed" : " released") + " (frame " + frame + ")");
                }
            DiagTouch.Frame();
        }

        static int Zone(int player, string action)
        {
            if (!installed || (player != firstId && !FindFirst(player))) return -1;
            return action == "Life" ? Life : action == "Berserk" ? Berserk : -1;
        }

        // Player1's runtime id, from Rewired (reflection: MrbCompat doesn't reference Rewired), looked up at most
        // every 30 frames until found; true if player is it.
        static bool FindFirst(int player)
        {
            if (firstId != int.MinValue || Time.frameCount - lookedAt < 30) return false;
            lookedAt = Time.frameCount;
            try
            {
                Type reInput = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Rewired.ReInput", false)).FirstOrDefault(t => t != null);
                if (reInput == null || !(bool)reInput.GetProperty("isReady").GetValue(null, null)) return false;
                object players = reInput.GetProperty("players").GetValue(null, null);
                object first = players.GetType().GetMethod("GetPlayer", new[] { typeof(string) }).Invoke(players, new object[] { "Player1" });
                if (first == null) return false;
                firstId = (int)first.GetType().GetProperty("id").GetValue(first, null);
                Debug.Log("MRB_TOUCH zones feed Rewired Player1 (id " + firstId + ")");
            }
            catch (Exception exception)
            {
                Debug.Log("MRB_TOUCH no Rewired Player1 yet: " + exception.Message);
            }
            return player == firstId;
        }

        // The zone's answer to a read, logged the first time a press makes the game's false true.
        static bool Answer(bool value, bool zone, int which, object owner, string read)
        {
            DiagTouch.Read(owner, zone && !value);
            if (!zone) return value;
            if (!value && !told[which])
            {
                told[which] = true;
                Debug.Log("MRB_TOUCH " + names[which] + " read as pressed by Player1 (" + read + ", frame " + frame + ")");
            }
            return true;
        }

        // Rewired.Player.GetButton(action), or-ed with the zone.
        public static bool Held(bool value, object owner, int player, string action)
        {
            int zone = Zone(player, action);
            if (zone < 0) return value;
            Advance();
            return Answer(value, held[zone], zone, owner, "GetButton");
        }

        // GetButtonDown.
        public static bool Down(bool value, object owner, int player, string action)
        {
            int zone = Zone(player, action);
            if (zone < 0) return value;
            Advance();
            return Answer(value, held[zone] && !was[zone], zone, owner, "GetButtonDown");
        }

        // GetButtonUp.
        public static bool Up(bool value, object owner, int player, string action)
        {
            int zone = Zone(player, action);
            if (zone < 0) return value;
            Advance();
            return Answer(value, !held[zone] && was[zone], zone, owner, "GetButtonUp");
        }
    }
}
