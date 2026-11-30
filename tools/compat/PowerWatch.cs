using System;
using System.Threading;
using UnityEngine;

// Sleep and resume on the PS Vita (docs/vita.md, Sleep and resume). The system suspends the whole app when the
// power button is pressed and resumes it on wake; a hang across that left nothing in the log (2026-11-30,
// work/playtest/hang1). This logs what the app sees of it, so a log pulled after a hang says how far the resume got:
//   MRB_POWER pause on|off, focus on|off       Unity's OnApplicationPause / OnApplicationFocus, with the wall clock
//   MRB_POWER thread back after <s> s          a background thread (managed calls only: the wall clock and
//                                              Thread.Sleep) saw the wall clock jump: the app's threads run again
//   MRB_POWER main thread back after <s> s     the main thread's first Update after a jump of the wall clock (also
//                                              a long loading frame: the line gives realtimeSinceStartup's step too)
//   -mrb-power-log off    none of this (no thread, no component)
// Off the PS Vita: nothing.
namespace MrbCompat
{
    public class PowerWatch : MonoBehaviour
    {
        // A jump of the wall clock this much past the thread's or frame's own wait counts as a suspend.
        public const double GapSeconds = 4.0;

        static bool started;
        DateTime lastFrame;
        float lastRealtime;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            if (!Platform.Vita || started || Platform.Value("-mrb-power-log") == "off") return;
            started = true;
            var host = new GameObject("MrbPowerWatch");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            host.AddComponent<PowerWatch>();
            new Thread(Watch) { IsBackground = true, Name = "MrbPower" }.Start();
        }

        static string Now()
        {
            return DateTime.Now.ToString("HH:mm:ss");
        }

        static void Watch()
        {
            DateTime last = DateTime.UtcNow;
            while (true)
            {
                Thread.Sleep(1000);
                DateTime now = DateTime.UtcNow;
                double gap = (now - last).TotalSeconds - 1.0;
                last = now;
                if (gap < GapSeconds) continue;
                Debug.Log("MRB_POWER thread back after " + gap.ToString("F1") + " s at " + Now());
            }
        }

        void Start()
        {
            lastFrame = DateTime.UtcNow;
            lastRealtime = Time.realtimeSinceStartup;
        }

        void Update()
        {
            DateTime now = DateTime.UtcNow;
            double gap = (now - lastFrame).TotalSeconds;
            float realtime = Time.realtimeSinceStartup, step = realtime - lastRealtime;
            lastFrame = now;
            lastRealtime = realtime;
            if (gap < GapSeconds) return;
            Debug.Log("MRB_POWER main thread back after " + gap.ToString("F1") + " s at " + Now() + " (frame " + Time.frameCount +
                      ", realtimeSinceStartup +" + step.ToString("F1") + " s)");
        }

        void OnApplicationPause(bool pause)
        {
            Debug.Log("MRB_POWER pause " + (pause ? "on" : "off") + " at " + Now() + " (t=" + Time.realtimeSinceStartup.ToString("F1") + ")");
        }

        void OnApplicationFocus(bool focus)
        {
            Debug.Log("MRB_POWER focus " + (focus ? "on" : "off") + " at " + Now() + " (t=" + Time.realtimeSinceStartup.ToString("F1") + ")");
        }
    }
}
