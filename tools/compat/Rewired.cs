using System.Linq;
using UnityEngine;

// Rewired on the PS Vita (rewriter Passes.cs, group "rewired"). Values are Rewired's own enums; MrbCompat doesn't
// reference Rewired.
namespace MrbCompat
{
    // What the game's Rewired.InputManager.DetectPlatform stores: the game was built for Windows, so the
    // stores say Windows (1) whatever it runs on, and on the PS Vita Rewired would look for its Windows
    // library and match the pad against its Windows controller entries. On the PS Vita it says PSVita (14):
    // Rewired then loads no native library and reads the pad through UnityEngine.Input, where its
    // "Sony Playstation Vita" map matches Unity's joystick name "PS Vita".
    public static class RewiredPlatform
    {
        const int PSVita = 14;

        public static int Platform(int built)
        {
            return MrbCompat.Platform.Vita ? PSVita : built;
        }
    }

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

        static bool? trimmed;
        static string[] names;
        static int namesFrame;

        public static bool Trimmed()
        {
            if (trimmed == null) trimmed = MrbCompat.Platform.Vita && MrbCompat.Platform.Value("-mrb-rewired") != "game";
            return trimmed.Value;
        }

        // joystick: Rewired's 1-based Unity slot; axis: 0-based.
        public static bool Polled(int joystick, int axis)
        {
            if (!Trimmed()) return true;
            if (names == null || Time.frameCount - namesFrame >= 120)
            {
                string[] now = Input.GetJoystickNames();
                if (names == null || !now.SequenceEqual(names))
                    Debug.Log("MRB_REWIRED joystick slots: " + string.Join(", ", now.Select((n, i) => (i + 1) + "=\"" + n + "\"").ToArray()));
                names = now;
                namesFrame = Time.frameCount;
            }
            return axis < VitaAxes && joystick >= 1 && joystick <= names.Length && !string.IsNullOrEmpty(names[joystick - 1]);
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
