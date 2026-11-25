using System.Collections.Generic;
using UnityEngine;

// Life and Berserk on the PS Vita's front touchscreen (the PS4's L2 and R2; the PS Vita's L and R are Sample and
// Dash, tools/rewriter/rewired_assets.py). A touch that starts on the left half of the screen holds Life, one on
// the right half Berserk, until it ends: a finger keeps the zone it started in, so sliding across the middle
// never presses the other one. Zones are held while any finger that started in them is down; pressed (down) in
// the first frame one is held, released (up) in the first frame none is.
// The rewriter (PatchTouchZones) follows each of the game's reads of the two actions, Player.UpdateHuman's
// rewired_player.GetButton("Life"), GetButtonDown("Life") and the Berserk ones, with Held, Down or Up(value the
// game read, Rewired player id, action): for player 1 (Rewired id 1) on the PS Vita the touch zone is or-ed in,
// as a second button on the same action would be. Everything else returns the game's value.
// While the game is paused (GameManager.IsPaused: Time.timeScale 0) the zones are let go without a release and
// touches are dropped; a touch that started during the pause stays ignored after it. The game's menus outside a
// level have no Player, so nothing reads the zones there.
// Unity 5.3 reports the front touchscreen in Input.touches on the PS Vita (the rear one is
// PSVitaInput.secondaryTouch*). Each zone change is logged (MRB_TOUCH).
namespace MrbCompat
{
    public class TouchZones : MonoBehaviour
    {
        const int Life = 0, Berserk = 1;
        static readonly string[] names = { "Life", "Berserk" };
        static readonly Dictionary<int, int> fingers = new Dictionary<int, int>();  // finger id -> zone
        static readonly List<int> seen = new List<int>();
        static readonly bool[] held = new bool[2], was = new bool[2];
        static int frame = -1;
        static bool installed;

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
        void Update()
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
                held[Life] = held[Berserk] = was[Life] = was[Berserk] = false;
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
                    Debug.Log("MRB_TOUCH " + names[zone] + (held[zone] ? " pressed" : " released") + " (frame " + frame + ")");
        }

        static int Zone(int player, string action)
        {
            if (player != 1 || !installed) return -1;
            return action == "Life" ? Life : action == "Berserk" ? Berserk : -1;
        }

        // Rewired.Player.GetButton(action), or-ed with the zone.
        public static bool Held(bool value, int player, string action)
        {
            int zone = Zone(player, action);
            if (zone < 0) return value;
            Advance();
            return value || held[zone];
        }

        // GetButtonDown.
        public static bool Down(bool value, int player, string action)
        {
            int zone = Zone(player, action);
            if (zone < 0) return value;
            Advance();
            return value || (held[zone] && !was[zone]);
        }

        // GetButtonUp.
        public static bool Up(bool value, int player, string action)
        {
            int zone = Zone(player, action);
            if (zone < 0) return value;
            Advance();
            return value || (!held[zone] && was[zone]);
        }
    }
}
