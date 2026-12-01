using System;
using System.Globalization;
using UnityEngine;

// The options' 30 FPS LOCK (docs/menus.md; the row is Menus' reuse of the hidden FULLSCREEN row). Off, the game's
// vSyncCount 1: every vblank of the PS Vita's 60 Hz screen, as fast as the game gets there. On, vSyncCount 2: the
// PSP2 player (5.3.6p5, GfxDeviceGXM's display callback) then waits two vblanks before each flip
// (sceDisplayWaitSetFrameBufMulti(2)), so frames come at an even 30 fps. The setting is PlayerPrefs mrb_fps_lock
// (0 off, 1 on), applied at startup and at once when the menu changes it.
//   -mrb-fps-lock on|off|menu   force it on or off whatever the menu says, or follow the menu (default)
// The measurement flags win: with -mrb-vsync or -mrb-target-fps (PerfSettings) or -mrb-fps (DiagHeartbeat) given,
// the lock sets nothing. It works where the menus are the PS Vita's (Menus.Trimmed: the PS Vita, or the PC game
// under -mrb-vita-menus), or anywhere with -mrb-fps-lock on|off.
// Lines: MRB_FPSLOCK on|off -> vsync <n> (<why>), and MRB_FPSLOCK measured <fps> fps ... 3 s after each change.
namespace MrbCompat
{
    public static class FpsLock
    {
        public const string Key = "mrb_fps_lock";
        const int LockedVsync = 2, FreeVsync = 1;
        static readonly string[] Measurements = { "-mrb-vsync", "-mrb-target-fps", "-mrb-fps" };

        static bool started;

        // -mrb-fps-lock's word: "on", "off" or null (follow the menu).
        static string Forced
        {
            get
            {
                string word = Platform.Value("-mrb-fps-lock");
                return word == "on" || word == "off" ? word : null;
            }
        }

        static bool Applies
        {
            get { return Forced != null || Menus.Trimmed; }
        }

        // What the row shows and the lock does: the forced value, or the saved one.
        public static bool On
        {
            get
            {
                string forced = Forced;
                return forced != null ? forced == "on" : PlayerPrefs.GetInt(Key, 0) == 1;
            }
        }

        // Before the first scene's objects start on the PS Vita (MrbCompat is a plugin there); the PC player runs
        // no RuntimeInitializeOnLoadMethod of MrbCompat, so Menus.MainMenu and PauseMenu call this too.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        public static void Start()
        {
            if (started) return;
            started = true;
            try
            {
                if (Applies) Apply("startup");
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_FPSLOCK startup failed: " + exception);
            }
        }

        // The menu's left or right on the row: saved and applied at once. Under -mrb-fps-lock on|off the row
        // keeps the forced value and the saved one isn't touched.
        public static void Toggle()
        {
            if (Forced != null)
            {
                Debug.Log("MRB_FPSLOCK " + Forced + ": forced by -mrb-fps-lock, the menu changes nothing");
                return;
            }
            PlayerPrefs.SetInt(Key, PlayerPrefs.GetInt(Key, 0) == 1 ? 0 : 1);
            PlayerPrefs.Save();
            Apply("menu");
        }

        static void Apply(string why)
        {
            bool on = On;
            string flag = Array.Find(Measurements, f => Array.IndexOf(Platform.Args, f) >= 0);
            if (flag != null)
            {
                Debug.Log("MRB_FPSLOCK " + (on ? "on" : "off") + " -> not applied: " + flag + " given (vsync " + QualitySettings.vSyncCount +
                          ", target_fps " + Application.targetFrameRate + "; " + why + ")");
                return;
            }
            int vsync = on ? LockedVsync : FreeVsync;
            int before = QualitySettings.vSyncCount;
            QualitySettings.vSyncCount = vsync;
            Debug.Log("MRB_FPSLOCK " + (on ? "on" : "off") + " -> vsync " + vsync + " (was " + before + ", target_fps " + Application.targetFrameRate + "; " + why + ")");
            FpsLockMeter.Measure();
        }
    }

    // Counts the frames of the next 3 s of real time (pauses included) and logs the rate, after each change.
    public class FpsLockMeter : MonoBehaviour
    {
        const float Seconds = 3f;
        static FpsLockMeter meter;
        float start;
        int frames;

        internal static void Measure()
        {
            if (meter == null)
            {
                var host = new GameObject("MrbFpsLock");
                host.hideFlags = HideFlags.HideAndDontSave;
                DontDestroyOnLoad(host);
                meter = host.AddComponent<FpsLockMeter>();
            }
            meter.start = Time.realtimeSinceStartup;
            meter.frames = 0;
            meter.enabled = true;
        }

        static readonly int costUpdate = PerfCost.Id("FpsLockMeter.Update");

        void Update()
        {
            long costStart = PerfCost.Start();
            try { UpdateTimed(); }
            finally { PerfCost.Stop(costUpdate, costStart); }
        }

        void UpdateTimed()
        {
            frames++;
            float elapsed = Time.realtimeSinceStartup - start;
            if (elapsed < Seconds) return;
            Debug.Log("MRB_FPSLOCK measured " + (frames / elapsed).ToString("F1", CultureInfo.InvariantCulture) + " fps over " +
                      elapsed.ToString("F1", CultureInfo.InvariantCulture) + " s (vsync " + QualitySettings.vSyncCount + ", target_fps " + Application.targetFrameRate + ")");
            enabled = false;
        }
    }
}
