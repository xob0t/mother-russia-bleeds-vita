using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using UnityEngine;

// The thread profiler (docs/perf.md "Thread profiler"). The phase split (MRB_PHASES) only sees the main thread, and
// vitacompanion's per-CPU load doesn't say which thread keeps a CPU busy. MrbClock's sampler (tools/native/clock/
// prof.c) finds this process's threads; every period this reads, for each of them, the exact CPU time it ran
// (sceKernelGetThreadInfo runClocks), its priority, CPU and preemptions, and for each CPU its idle time and the share
// of samples that were this process, the system (other processes) or idle:
//   -mrb-threads <s>       report every s seconds (MRB_THREADS lines); off by default
//   -mrb-threads-us <n>    a sampler thread every n microseconds instead of one sample per frame from the main thread
//                          (the default, 0). The sampler thread made the player's texture upload run out of heap at
//                          the menu in 2 of 3 runs (1 ms and 10 ms), so it is only for short tests.
// One report:
//   MRB_THREADS t=<s> scene=<scene> fps=<n> window=<s> cpu0 busy=..% (game ..% sys ..% idle ..%) cpu1 ... cpu3 ...
//   MRB_THREADS_TOP <name>#<id>[ (main)| (audio)] <%> of a CPU on cpu<last> [mask <affinity>] prio <p> pre <n>/s ...
// A thread's % is of one CPU (100% = one CPU all the time). "pre" counts preemptions by other threads: a thread with
// a high % and many preemptions shares its CPU with something more urgent.
namespace MrbCompat
{
    public class PerfThreads : MonoBehaviour
    {
        [DllImport("MrbClock")] static extern int MrbProfStart(int periodUs);
        [DllImport("MrbClock")] static extern int MrbProfPoll();
        [DllImport("MrbClock")] static extern int MrbProfSamplerId();
        [DllImport("MrbClock")] static extern int MrbProfLastError();
        [DllImport("MrbClock")] static extern int MrbProfThreads(int[] uids, int capacity);
        [DllImport("MrbClock")] static extern int MrbProfSamples(int[] output);
        [DllImport("MrbClock")] internal static extern int MrbThreadSelf();
        [DllImport("MrbClock")] static extern int MrbThreadInfo(int uid, int[] output, byte[] name);
        [DllImport("MrbClock")] static extern int MrbSystemInfo(int[] output);
        [DllImport("MrbClock")] static extern int MrbNowUs();

        // An audio thread id to label "(audio)"; 0: none (the mixer shows by its name, "FMOD mixer thread").
        internal static volatile int AudioThread;

        float period;
        float next;
        int mainThread;
        long lastNow;
        readonly int[] uids = new int[128], samples = new int[16], system = new int[16], lastSystem = new int[16], info = new int[12];
        readonly byte[] nameBuffer = new byte[32];
        readonly Dictionary<int, long> lastRun = new Dictionary<int, long>();
        readonly Dictionary<int, int> lastPreempt = new Dictionary<int, int>(), lastIntr = new Dictionary<int, int>(), lastRelease = new Dictionary<int, int>();
        int frames;
        bool started, poll;

        public static float Period
        {
            get
            {
                float s;
                return float.TryParse(Platform.Value("-mrb-threads") ?? "", System.Globalization.NumberStyles.Float,
                                      System.Globalization.CultureInfo.InvariantCulture, out s) ? s : 0f;
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            if (!Platform.Vita || Period <= 0f) return;
            var host = new GameObject("MrbPerfThreads");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            host.AddComponent<PerfThreads>();
        }

        void Start()
        {
            period = Mathf.Max(0.5f, Period);
            int us;
            if (!int.TryParse(Platform.Value("-mrb-threads-us") ?? "", out us)) us = 0;
            try
            {
                mainThread = MrbThreadSelf();
                poll = us <= 0;
                int r = poll ? MrbProfPoll() : MrbProfStart(us);
                Debug.Log("MRB_THREADS start: " + (poll ? "a sample each frame from the main thread" :
                          "sampler " + (r == 0 ? "thread " + MrbProfSamplerId() : "failed 0x" + r.ToString("X8")) + " every " + us + " us") +
                          ", report every " + period + " s, main thread " + mainThread);
                started = r == 0;
                lastNow = Now();
                MrbSystemInfo(lastSystem);
                MrbProfSamples(samples);
                next = Time.realtimeSinceStartup + period;
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_THREADS failed: " + exception);
                enabled = false;
            }
        }

        // The process clock widened from its low 32 bits.
        uint lastLow;
        long high;

        long Now()
        {
            uint low = (uint)MrbNowUs();
            if (low < lastLow) high += 1L << 32;
            lastLow = low;
            return high + low;
        }

        static long Wide(int low, int hi) { return ((long)(uint)hi << 32) | (uint)low; }

        static readonly int costUpdate = PerfCost.Id("PerfThreads.Update");

        void Update()
        {
            long costStart = PerfCost.Start();
            try { UpdateTimed(); }
            finally { PerfCost.Stop(costUpdate, costStart); }
        }

        void UpdateTimed()
        {
            frames++;
            if (!started) return;
            if (poll) MrbProfPoll();
            if (Time.realtimeSinceStartup < next) return;
            next = Time.realtimeSinceStartup + period;
            try
            {
                Report();
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_THREADS report failed: " + exception);
                enabled = false;
            }
        }

        void Report()
        {
            long now = Now();
            double wall = Math.Max(1, now - lastNow);
            lastNow = now;
            int fps = Mathf.RoundToInt((float)(frames / (wall / 1e6)));
            frames = 0;

            MrbSystemInfo(system);
            MrbProfSamples(samples);
            var line = new System.Text.StringBuilder();
            line.Append("MRB_THREADS t=").Append(Time.realtimeSinceStartup.ToString("F1")).Append(" scene=")
                .Append(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name.Replace(' ', '_'))
                .Append(" fps=").Append(fps).Append(" window=").Append((wall / 1e6).ToString("F1"));
            for (int cpu = 0; cpu < 4; cpu++)
            {
                long idle = Wide(system[cpu * 4], system[cpu * 4 + 1]) - Wide(lastSystem[cpu * 4], lastSystem[cpu * 4 + 1]);
                double busy = 100.0 * (1.0 - idle / wall);
                int own = samples[cpu * 4], other = samples[cpu * 4 + 1], none = samples[cpu * 4 + 2], self = samples[cpu * 4 + 3];
                int seen = Math.Max(1, own + other + none);
                line.Append(" cpu").Append(cpu).Append(" busy=").Append(Math.Max(0, busy).ToString("F0")).Append("% (game ")
                    .Append((100.0 * own / seen).ToString("F0")).Append("% sys ").Append((100.0 * other / seen).ToString("F0"))
                    .Append("% idle ").Append((100.0 * none / seen).ToString("F0")).Append("% n=").Append(seen)
                    .Append(self > 0 ? " sampler " + self : "").Append(")");
            }
            Array.Copy(system, lastSystem, system.Length);
            int error = MrbProfLastError();
            if (error != 0) line.Append(" run_status_error=0x").Append(error.ToString("X8"));
            Debug.Log(line.ToString());

            int count = MrbProfThreads(uids, uids.Length);
            var rows = new List<KeyValuePair<double, string>>();
            for (int i = 0; i < count; i++)
            {
                int uid = uids[i];
                if (MrbThreadInfo(uid, info, nameBuffer) != 0) continue;
                long run = Wide(info[0], info[1]);
                long before;
                bool known = lastRun.TryGetValue(uid, out before);
                lastRun[uid] = run;
                int preempt = info[7], intr = info[6], release = info[8];
                int preemptBefore, intrBefore, releaseBefore;
                lastPreempt.TryGetValue(uid, out preemptBefore);
                lastIntr.TryGetValue(uid, out intrBefore);
                lastRelease.TryGetValue(uid, out releaseBefore);
                lastPreempt[uid] = preempt;
                lastIntr[uid] = intr;
                lastRelease[uid] = release;
                if (!known) continue;
                double share = 100.0 * (run - before) / wall;
                if (share < 0.5) continue;
                double seconds = wall / 1e6;
                int length = Array.IndexOf(nameBuffer, (byte)0);
                string threadName = System.Text.Encoding.ASCII.GetString(nameBuffer, 0, length < 0 ? nameBuffer.Length : length);
                string role = uid == mainThread ? " (main)" : uid == AudioThread ? " (audio)" : !poll && uid == MrbProfSamplerId() ? " (sampler)" : "";
                rows.Add(new KeyValuePair<double, string>(share,
                    threadName.Replace(' ', '_') + "#" + uid.ToString("X") + role + " " + share.ToString("F1") + "% cpu" + info[5] +
                    " mask 0x" + info[3].ToString("X") + " prio " + info[2] +
                    " pre " + ((preempt - preemptBefore) / seconds).ToString("F0") + "/s intr " + ((intr - intrBefore) / seconds).ToString("F0") +
                    "/s yield " + ((release - releaseBefore) / seconds).ToString("F0") + "/s"));
            }
            foreach (var row in rows.OrderByDescending(r => r.Key))
                Debug.Log("MRB_THREADS_TOP " + row.Value);
        }
    }
}
