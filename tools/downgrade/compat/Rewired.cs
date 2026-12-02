using System.Linq;
using UnityEngine;

// Rewired on the PS Vita (rewriter Passes.cs, group "rewired"). Values are Rewired's own enums; MrbCompat doesn't
// reference Rewired.
namespace MrbCompat
{
    // Which Unity joystick slots and axes Rewired reads. Through Unity's Input, Rewired reads every axis
    // (29) and button (20) of each of its 11 joystick slots each frame, each an Input.GetAxis or GetButton
    // by name ("Joy3Axis17") that Unity looks up among the game's 319 Rewired axes; on the PS Vita only one
    // slot has a pad. Huntdown measured this at 1.7 ms of a 3.3 ms Rewired frame on the PS Vita (same
    // Rewired setup; huntdown-vita compat/RewiredInput.cs). The rewriter starts Rewired's Unity input
    // helper's axis and button readers with Polled(joystick, axis): a slot Unity reports empty, or an axis
    // past the 8th (the PS Vita map reads axes 1, 2, 4 and 5, the sticks), reads 0 without a lookup.
    // The names are read again every 120 frames, so a pad that comes or goes (a PS TV's) is picked up.
    // Trimmed also has Rewired skip Unity's mouse (UnityUnifiedMouseSource.UpdateMouseInputData): the
    // PS Vita has none.
    //   -mrb-rewired game   read every slot and the mouse, as the game does (the default off the PS Vita)
    public static class RewiredInput
    {
        const int VitaAxes = 8;
        const int VitaJoysticks = 4;

        static int trimState;  // 0 unset, 1 off, 2 on
        static string[] names;
        static int slotMask;
        static int namesFrame = -1000;
        static int pollTicks;

        public static bool Trimmed()
        {
            if (trimState == 0) trimState = (MrbCompat.Platform.Vita && MrbCompat.Platform.Value("-mrb-rewired") != "game") ? 2 : 1;
            return trimState == 2;
        }

        // Vita's InputManager.asset trims mouse axes/buttons (asset_rules.py) and Vita has no mouse,
        // so UnityUnifiedMouseSource must stay skipped on Vita even under -mrb-rewired game.
        public static bool SkipMouse()
        {
            return MrbCompat.Platform.Vita || Trimmed();
        }

        static void RefreshSlots(int frame)
        {
            string[] now = Input.GetJoystickNames();
            if (names == null || !now.SequenceEqual(names))
                Debug.Log("MRB_REWIRED joystick slots: " + string.Join(", ", now.Select((n, i) => (i + 1) + "=\"" + n + "\"").ToArray()));
            names = now;
            int mask = 0;
            for (int i = 0; i < now.Length && i < 31; i++)
                if (!string.IsNullOrEmpty(now[i])) mask |= 1 << i;
            slotMask = mask;
            namesFrame = frame;
            pollTicks = 0;
        }

        // joystick: Rewired's 1-based Unity slot; axis: 0-based.
        // Called ~539 times/frame when Rewired polls: uses PerfCrowdAnim.Frame + bitmask to avoid 539 Time.frameCount icalls/frame.
        // Under -mrb-rewired game on Vita, still bounds checks (joystick 1..4, axis 0..7) so deleted InputManager axes never throw.
        public static bool Polled(int joystick, int axis)
        {
            if (trimState == 0) Trimmed();
            int bit = joystick - 1;
            if (trimState != 2)
                return !MrbCompat.Platform.Vita || ((uint)axis < VitaAxes && (uint)bit < VitaJoysticks);
            int frame = PerfCrowdAnim.Frame;
            if (names == null || frame - namesFrame >= 120 || ++pollTicks >= 64000) RefreshSlots(frame);
            return (uint)axis < VitaAxes && (uint)bit < VitaJoysticks && (slotMask & (1 << bit)) != 0;
        }
    }

    // Rewired's keyboard on the PS Vita. It is disabled by the Input Manager's own setting
    // (platformVars_psVita.disableKeyboard 1, tools/rewriter/rewired_assets.py), so Rewired never polls it there.
    // This component used to switch it off at run time with ReInput.controllers.keyboardEnabled = false; that
    // setter clears per-update-loop keyboard data in an array of three of which the game's Update-only loop fills one,
    // reads through null, and crashed the console 6 s into the menu. It now only reads: once Rewired is ready it logs
    // whether the keyboard is on (MRB_REWIRED keyboard enabled=..., with a warning if the setting didn't take), and
    // never calls a Rewired setter. -mrb-rewired game leaves it out.
    public class RewiredTrim : MonoBehaviour
    {
        static System.Type reInput;
        int frames;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            if (!RewiredInput.Trimmed()) return;
            var host = new GameObject("MrbRewiredTrim");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            host.AddComponent<RewiredTrim>();
        }

        static readonly int costUpdate = PerfCost.Id("RewiredTrim.Update");

        void Update()
        {
            long costStart = PerfCost.Start();
            try { UpdateTimed(); }
            finally { PerfCost.Stop(costUpdate, costStart); }
        }

        void UpdateTimed()
        {
            if (++frames > 36000)  // ten minutes at 60 fps without Rewired: give up
            {
                Destroy(gameObject);
                return;
            }
            try
            {
                if (reInput == null)
                    reInput = System.AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Rewired.ReInput", false)).FirstOrDefault(t => t != null);
                if (reInput == null || !(bool)reInput.GetProperty("isReady").GetValue(null, null)) return;
                object controllers = reInput.GetProperty("controllers").GetValue(null, null);
                bool enabled = (bool)controllers.GetType().GetProperty("keyboardEnabled").GetValue(controllers, null);
                Debug.Log("MRB_REWIRED keyboard enabled=" + enabled + ", joysticks " + controllers.GetType().GetProperty("joystickCount").GetValue(controllers, null) +
                          (enabled ? " (warning: platformVars_psVita.disableKeyboard not applied; Rewired polls every key code)" : ""));
            }
            catch (System.Exception exception)
            {
                Debug.Log("MRB_REWIRED check failed: " + exception);
            }
            Destroy(gameObject);
        }
    }
}
