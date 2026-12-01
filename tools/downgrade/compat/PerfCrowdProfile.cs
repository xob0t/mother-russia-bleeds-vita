using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using UnityEngine;
using Debug = UnityEngine.Debug;

// -mrb-crowd-profile <s> (PerfCrowd.cs): where the game's per-character time goes. MRB_PHASES (DiagPhases) times
// the game's Unity messages as a whole; this splits them. The rewriter (PerfCrowdPasses.cs, ProfileCrowdCalls)
// wraps, in the game's character, AI, weapon, shadow and corpse code, every call into the engine or the class
// libraries (UnityEngine and System types other than value types and Mathf) with Begin(id)/End(id) behind
// PerfCrowdGate.Profile, one id per caller type and callee ("Character>Animator.SetBool"), and every physics
// callback of every behaviour (OnTriggerEnter2D/Stay2D/Exit2D, OnCollisionEnter2D/Stay2D/Exit2D) as a whole
// ("FallDetectionZone.OnTriggerStay2D"). Only the outermost wrapped call is timed: a callback that runs inside an
// engine call (an OnEnable inside SetActive) counts for that call.
// Every s seconds: MRB_CROWD_PROF t= scene= frames= pair_us= total= top <id>=<ms per frame>/<calls per frame> ...,
// the 40 largest, the timer's own cost (pair_us, measured at start) taken off each call.
namespace MrbCompat
{
    public static class PerfCrowdProfile
    {
        static string[] names = new string[0];
        static long[] spent = new long[0];
        static int[] calls = new int[0];
        static int depth, current, frames;
        static long started;
        static float every, next;
        static double pairTicks;
        static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        public static void Start(float seconds)
        {
            every = seconds;
            var found = new Dictionary<int, string>();
            foreach (System.Reflection.Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type holder = assembly.GetType("MrbCrowdProfNames");
                if (holder == null) continue;
                var text = holder.GetMethod("Names").Invoke(null, null) as string;
                foreach (string line in (text ?? "").Split('\n'))
                {
                    int space = line.IndexOf(' ');
                    int id;
                    if (space > 0 && int.TryParse(line.Substring(0, space), out id)) found[id] = line.Substring(space + 1);
                }
            }
            int count = 0;
            foreach (int id in found.Keys) count = Math.Max(count, id + 1);
            names = new string[count];
            foreach (KeyValuePair<int, string> entry in found) names[entry.Key] = entry.Value;
            spent = new long[count];
            calls = new int[count];
            // The timer's own cost: pairs around nothing.
            if (count > 0)
            {
                PerfCrowdGate.Profile = true;
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < 2000; i++)
                {
                    Begin(0);
                    End(0);
                }
                long t1 = Stopwatch.GetTimestamp();
                long inside = spent[0];
                pairTicks = Math.Max(0.0, (double)inside / 2000);
                spent[0] = 0;
                calls[0] = 0;
                Debug.Log("MRB_CROWD_PROF armed: " + count + " ids, every " + seconds + " s; a pair costs " + DiagFlags.F((t1 - t0) * MsPerTick * 1000.0 / 2000, 2) +
                          " us outside, " + DiagFlags.F(pairTicks * MsPerTick * 1000.0, 2) + " us inside (taken off)");
            }
            else Debug.Log("MRB_CROWD_PROF: no MrbCrowdProfNames in any assembly");
            next = Time.realtimeSinceStartup + every;
        }

        public static void Begin(int id)
        {
            if (depth++ != 0) return;
            current = id;
            started = Stopwatch.GetTimestamp();
        }

        public static void End(int id)
        {
            if (--depth != 0)
            {
                if (depth < 0) depth = 0;
                return;
            }
            long now = Stopwatch.GetTimestamp();
            if ((uint)current < (uint)spent.Length)
            {
                spent[current] += now - started;
                calls[current]++;
            }
        }

        // From PerfCrowd's Update and FixedUpdate: no wrapped call is running there, so a depth left by an exception
        // inside a wrapped call is cleared.
        public static void FrameStart(bool frame)
        {
            depth = 0;
            if (!PerfCrowdGate.Profile || every <= 0f) return;
            if (!frame) return;
            frames++;
            if (Time.realtimeSinceStartup < next) return;
            next = Time.realtimeSinceStartup + every;
            Report();
        }

        static void Report()
        {
            var order = new List<int>();
            double total = 0;
            var net = new double[spent.Length];
            for (int i = 0; i < spent.Length; i++)
            {
                if (calls[i] == 0) continue;
                net[i] = Math.Max(0.0, spent[i] - pairTicks * calls[i]);
                total += net[i];
                order.Add(i);
            }
            order.Sort((a, b) => net[b].CompareTo(net[a]));
            double per = MsPerTick / Math.Max(1, frames);
            var line = new StringBuilder("MRB_CROWD_PROF t=");
            line.Append(DiagFlags.F(Time.realtimeSinceStartup, 1)).Append(" scene=").Append(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name.Replace(' ', '_'));
            line.Append(" frames=").Append(frames).Append(" pair_us=").Append(DiagFlags.F(pairTicks * MsPerTick * 1000.0, 2));
            line.Append(" total=").Append(DiagFlags.F(total * per, 2)).Append(" top");
            for (int k = 0; k < order.Count && k < 40; k++)
            {
                int i = order[k];
                line.Append(' ').Append(names[i] ?? i.ToString()).Append('=').Append(DiagFlags.F(net[i] * per, 3)).Append('/')
                    .Append(DiagFlags.F((double)calls[i] / Math.Max(1, frames), 1));
            }
            Debug.Log(line.ToString());
            Array.Clear(spent, 0, spent.Length);
            Array.Clear(calls, 0, calls.Length);
            frames = 0;
        }
    }
}
