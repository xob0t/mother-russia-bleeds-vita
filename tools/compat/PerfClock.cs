using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;

// The PS Vita's ARM and GPU clocks (docs/perf.md). The player's start applies the project's power mode, and an
// application may raise the clocks past it: ARM up to 444 MHz, GPU core 41/55/111/166/222 MHz, GPU crossbar
// 111/166 MHz. The MrbClock native plugin (Media/Plugins/MrbClock.suprx, tools/native/clock) calls the system's
// scePowerSet*ClockFrequency. A background thread checks every 2 s and sets them again when they are off target
// (after a suspend). From huntdown-vita's compat/Clock.cs (same author).
//   -mrb-cpu-mhz <n>    the ARM clock to keep (PS Vita default 444; 0 leaves the power mode's). Only raised.
//   -mrb-gpu-mhz <n>    the GPU core clock to keep (PS Vita default 222; 0 leaves the power mode's)
//   -mrb-xbar-mhz <n>   the GPU crossbar clock to keep (default 0: left as it is)
//   -mrb-clock off      PerfClock leaves the clocks alone: it doesn't load MrbClock, starts no keeper thread and reads
//                       no perf.txt clock flags; the clocks are the power mode's (or whatever an earlier app left:
//                       docs/perf.md). PerfThreads (-mrb-threads) still loads MrbClock for its own probes.
// The same flags in ux0:data/MRB/perf.txt (read every 2 s while the game runs, as PerfLights' lights.txt) set the
// clocks exactly, lower ones included, for A/B runs without a restart (tools/perf.py run --live).
// Sleep and resume (docs/vita.md): the keeper makes no scePower call (and reads no perf.txt) while PowerWatch.Hold
// says the app is paused, unfocused or less than -mrb-clock-settle seconds (default 5) past a resume, and a 2 s wait
// that took much longer by the wall clock (a suspend) starts that wait itself. The system restores the clocks on its
// own as it resumes; a hang of the whole console after a wake (2026-11-30) left the keeper's call there as the
// suspect. Its own wake test is tighter than PowerWatch's: a 2 s wait more than KeeperGap (1 s) late counts. A
// suspend can also freeze the keeper part way through a check (on 2026-11-30 it set the clocks 10 ms before Unity's
// focus event, the system's 333/111/222/111 still in place), so each check is stamped with the time its wait ended,
// before anything that can block (the Hold test, perf.txt's read), and each set first checks that the stamp is
// under a second old by the wall clock (Stale). A suspend between that test and the system call itself can't be
// ruled out from here. A check that throws (perf.txt unreadable while the card comes back) is skipped and logged
// (once per run of the same exception type), and the keeper goes on.
// Lines: "keeper back after <s> s", "held (...)" once per hold, "check cut by a suspend", "reset" when it sets them.
// Logs MRB_CLOCK lines at start and on each change.
// Off the PS Vita: nothing.
namespace MrbCompat
{
    public static class PerfClock
    {
        const int MaxArm = 444;
        static readonly int[] GpuSteps = { 41, 55, 111, 166, 222 };
        static readonly int[] XbarSteps = { 111, 166 };
        static int arm, gpu, xbar;
        static Thread keeper;
        static bool started, armExact;
        static string liveText = "";
        const string LiveFile = Platform.DataFolder + "/perf.txt";

        [DllImport("MrbClock")] static extern int MrbClockSetArm(int mhz);
        [DllImport("MrbClock")] static extern int MrbClockGetArm();
        [DllImport("MrbClock")] static extern int MrbClockSetGpu(int mhz);
        [DllImport("MrbClock")] static extern int MrbClockGetGpu();
        [DllImport("MrbClock")] static extern int MrbClockGetBus();
        [DllImport("MrbClock")] static extern int MrbClockSetXbar(int mhz);
        [DllImport("MrbClock")] static extern int MrbClockGetXbar();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            if (!Platform.Vita || started) return;
            started = true;
            if (Platform.Value("-mrb-clock") == "off")
            {
                Debug.Log("MRB_CLOCK off (-mrb-clock off): no keeper, the clocks left to the system");
                return;
            }
            arm = Mhz("-mrb-cpu-mhz", MaxArm);
            gpu = Mhz("-mrb-gpu-mhz", 222);
            xbar = Mhz("-mrb-xbar-mhz", 0);
            if (arm > MaxArm) arm = MaxArm;
            if (gpu > 0 && Array.IndexOf(GpuSteps, gpu) < 0) { Debug.Log("MRB_CLOCK GPU " + gpu + " MHz not allowed (41, 55, 111, 166, 222)"); gpu = 0; }
            if (xbar > 0 && Array.IndexOf(XbarSteps, xbar) < 0) { Debug.Log("MRB_CLOCK crossbar " + xbar + " MHz not allowed (111, 166)"); xbar = 0; }
            try
            {
                Debug.Log("MRB_CLOCK start: " + Describe() + " (arm/gpu/bus/xbar MHz); targets arm " + arm + " gpu " + gpu + " xbar " + xbar);
                if (!Apply(true)) return;
                Debug.Log("MRB_CLOCK set: " + Describe());
            }
            catch (Exception exception)
            {
                Debug.Log("MRB_CLOCK no MrbClock plugin (" + exception.GetType().Name + ": " + exception.Message + ")");
                return;
            }
            {
                keeper = new Thread(Keep) { IsBackground = true, Name = "MrbClock" };
                keeper.Start();
            }
        }

        static int Mhz(string flag, int fallback)
        {
            string word = Platform.Value(flag);
            int value;
            return word != null && int.TryParse(word, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= 0 ? value : fallback;
        }

        // "arm/gpu/bus/xbar" in MHz; null off the PS Vita or without the plugin.
        public static string Clocks()
        {
            if (!Platform.Vita || !started) return null;
            try { return Describe(); }
            catch (Exception) { return null; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static string Describe()
        {
            return MrbClockGetArm() + "/" + MrbClockGetGpu() + "/" + MrbClockGetBus() + "/" + MrbClockGetXbar();
        }

        // When the keeper's current check started (UtcNow ticks; 0 at the start, when nothing is checked).
        static long checkStarted;

        // The current check started over a second ago by the wall clock: the app was suspended part way through it.
        static bool Stale()
        {
            return checkStarted != 0 && DateTime.UtcNow.Ticks - checkStarted > TimeSpan.TicksPerSecond;
        }

        // Sets what is off target; true when the plugin answered.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool Apply(bool log)
        {
            string before = log ? null : Describe();
            // A clock the system refuses stops being kept, so the keeper doesn't log every 2 s.
            int now = arm > 0 ? MrbClockGetArm() : 0;
            if (arm > 0 && (armExact ? now != arm : now < arm) && !Stale() && Failed("ARM", MrbClockSetArm(arm))) arm = 0;
            if (gpu > 0 && MrbClockGetGpu() != gpu && !Stale() && Failed("GPU", MrbClockSetGpu(gpu))) gpu = 0;
            if (xbar > 0 && MrbClockGetXbar() != xbar && !Stale() && Failed("crossbar", MrbClockSetXbar(xbar))) xbar = 0;
            if (!log)
            {
                string after = Describe();
                if (after != before) Debug.Log("MRB_CLOCK reset: " + before + " -> " + after);
            }
            return true;
        }

        static bool Failed(string clock, int result)
        {
            if (result == 0) return false;
            Debug.Log("MRB_CLOCK " + clock + " set returned 0x" + result.ToString("X8") + ": no longer kept");
            return true;
        }

        // perf.txt's clock flags, when the file changed: exact targets (0 for the ARM is the power mode's 333).
        static void Live()
        {
            string text = System.IO.File.Exists(LiveFile) ? System.IO.File.ReadAllText(LiveFile) : "";
            if (text == liveText) return;
            liveText = text;
            string[] words = text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int value;
            int i = Array.IndexOf(words, "-mrb-cpu-mhz");
            if (i >= 0 && i + 1 < words.Length && int.TryParse(words[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            {
                arm = value <= 0 ? 333 : Math.Min(value, MaxArm);
                armExact = true;
            }
            i = Array.IndexOf(words, "-mrb-gpu-mhz");
            if (i >= 0 && i + 1 < words.Length && int.TryParse(words[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out value) &&
                Array.IndexOf(GpuSteps, value) >= 0)
                gpu = value;
            Debug.Log("MRB_CLOCK live (perf.txt): targets arm " + arm + " gpu " + gpu);
        }

        // The keeper's 2 s wait this much late (by the wall clock) counts as a wake: Stale's limit. A false one costs
        // a hold of -mrb-clock-settle seconds.
        const double KeeperGap = 1.0;

        static void Keep()
        {
            DateTime last = DateTime.UtcNow;
            bool held = false;
            string failing = null;  // the exception type of the checks failing in a row, null while they work
            while (true)
            {
                Thread.Sleep(2000);
                DateTime now = DateTime.UtcNow;
                double gap = (now - last).TotalSeconds - 2.0;
                last = now;
                checkStarted = now.Ticks;
                try
                {
                    if (gap >= KeeperGap)
                    {
                        PowerWatch.Resumed();
                        Debug.Log("MRB_CLOCK keeper back after " + gap.ToString("F1") + " s at " + Clock() + ": no scePower call for " +
                                  PowerWatch.Settle.ToString("F0") + " s");
                        held = true;
                        continue;
                    }
                    if (PowerWatch.Hold)
                    {
                        if (!held) Debug.Log("MRB_CLOCK held at " + Clock() + " (app paused, unfocused or just resumed)");
                        held = true;
                        continue;
                    }
                    if (held) Debug.Log("MRB_CLOCK hold over at " + Clock() + ", checking the clocks");
                    held = false;
                    Live();
                    if (!Stale()) Apply(false);
                    if (Stale())
                    {
                        PowerWatch.Resumed();
                        Debug.Log("MRB_CLOCK check cut by a suspend at " + Clock() + ": no scePower call for " + PowerWatch.Settle.ToString("F0") + " s");
                        held = true;
                    }
                    failing = null;
                }
                catch (Exception exception)
                {
                    // Skipped; the next pass tries again. A check that failed across a wake (the card not back yet)
                    // starts a hold.
                    if (Stale())
                    {
                        PowerWatch.Resumed();
                        held = true;
                    }
                    string type = exception.GetType().Name;
                    if (type != failing) Debug.Log("MRB_CLOCK check failed at " + Clock() + " (" + type + ": " + exception.Message + "); trying again every 2 s");
                    failing = type;
                }
            }
        }

        static string Clock()
        {
            return DateTime.Now.ToString("HH:mm:ss");
        }
    }
}
