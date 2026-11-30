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
// It also tells PerfClock's keeper when to leave the system's power service alone (Hold): while the app is paused or
// unfocused, and for Settle seconds after it is resumed, refocused, or any of these watchers (the MrbPower thread,
// the main thread, the keeper itself) sees the wall clock jump. The system restores its own clocks on resume, and a
// scePowerSet*ClockFrequency call in the middle of that may be what hung the whole console.
//   -mrb-clock-settle <s>   the wait after a resume before the keeper sets the clocks again (default 5)
//   -mrb-power-log off      no MRB_POWER lines (the watching and the hold stay)
// Off the PS Vita: nothing.
namespace MrbCompat
{
    public class PowerWatch : MonoBehaviour
    {
        // A jump of the wall clock this much past the thread's or frame's own wait counts as a suspend.
        public const double GapSeconds = 4.0;

        static bool started, quiet;
        static volatile bool paused, unfocused;
        static long holdUntil;  // DateTime.UtcNow ticks; Interlocked
        static double settle = -1;
        DateTime lastFrame;
        float lastRealtime;

        public static double Settle
        {
            get
            {
                if (settle < 0)
                {
                    double value;
                    settle = double.TryParse(Platform.Value("-mrb-clock-settle") ?? "", System.Globalization.NumberStyles.Float,
                                             System.Globalization.CultureInfo.InvariantCulture, out value) && value >= 0 ? value : 5.0;
                }
                return settle;
            }
        }

        // True while the app is paused or unfocused, or within Settle seconds of coming back. A deadline more than
        // Settle ahead means the wall clock stepped back since (a time sync once Wi-Fi is back): the hold starts again
        // from now, so a step back neither ends it early nor stretches it past Settle.
        public static bool Hold
        {
            get
            {
                if (paused || unfocused) return true;
                long until = Interlocked.Read(ref holdUntil), now = DateTime.UtcNow.Ticks;
                if (until - now > TimeSpan.FromSeconds(Settle).Ticks)
                {
                    Interlocked.CompareExchange(ref holdUntil, now + TimeSpan.FromSeconds(Settle).Ticks, until);
                    return true;
                }
                return now < until;
            }
        }

        // Starts (or restarts) the Settle seconds after a resume.
        public static void Resumed()
        {
            Interlocked.Exchange(ref holdUntil, DateTime.UtcNow.AddSeconds(Settle).Ticks);
        }

        static void Line(string text)
        {
            if (!quiet) Debug.Log(text);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            if (!Platform.Vita || started) return;
            started = true;
            quiet = Platform.Value("-mrb-power-log") == "off";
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
                Resumed();
                Line("MRB_POWER thread back after " + gap.ToString("F1") + " s at " + Now());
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
            if (gap > step + GapSeconds) Resumed();  // not a long loading frame: the wall clock ran on without the app
            Line("MRB_POWER main thread back after " + gap.ToString("F1") + " s at " + Now() + " (frame " + Time.frameCount +
                      ", realtimeSinceStartup +" + step.ToString("F1") + " s)");
        }

        void OnApplicationPause(bool pause)
        {
            paused = pause;
            if (!pause) Resumed();
            Line("MRB_POWER pause " + (pause ? "on" : "off") + " at " + Now() + " (t=" + Time.realtimeSinceStartup.ToString("F1") + ")");
        }

        void OnApplicationFocus(bool focus)
        {
            unfocused = !focus;
            if (focus) Resumed();
            Line("MRB_POWER focus " + (focus ? "on" : "off") + " at " + Now() + " (t=" + Time.realtimeSinceStartup.ToString("F1") + ")");
        }
    }
}
