using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

// -mrb-load-trace: the game's own Awake, OnEnable and Start while a level loads (docs/loading.md). The rewriter
// (rewriter/PerfLoadPasses.cs) wraps each of them in every MonoBehaviour of MRB.Game, MRB.Firstpass and
// Rewired_Core:  if (PerfLoadGate.On) PerfLoadTimes.Enter(id);  ...  if (PerfLoadGate.On) PerfLoadTimes.Exit(id);
// and adds a class MrbPerfLoadNames to each assembly whose static Names() lists "id Type.Method". The gate is
// open only from GameManager.LoadLevel to the new scene's InitStart, with the flag. Each call's own time (without
// the wrapped calls inside it) is added to its method, and each entry and exit is a PerfLoad mark, so a gap over
// 250 ms between two scripts (the engine's work between them) is logged with their names. At the load's end:
//   MRB_LOADT t= scripts awake=<ms>/<calls> onenable= start= top <Type.Method>=<ms>/<calls> ...
namespace MrbCompat
{
    public static class PerfLoadTimes
    {
        const int Depth = 32, Top = 15;
        static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        static string[] names = new string[0], enterMarks = new string[0], exitMarks = new string[0];
        static int[] kinds = new int[0];
        static long[] sums = new long[0];
        static int[] calls = new int[0];

        static readonly int[] stackIds = new int[Depth];
        static readonly long[] stackStarts = new long[Depth], stackChild = new long[Depth];
        static int depth;

        internal static void LoadNames()
        {
            var found = new Dictionary<int, string>();
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type;
                try { type = assembly.GetType("MrbPerfLoadNames", false); }
                catch (Exception) { continue; }
                if (type == null) continue;
                MethodInfo method = type.GetMethod("Names", BindingFlags.Public | BindingFlags.Static);
                if (method == null) continue;
                foreach (string line in ((string)method.Invoke(null, null)).Split('\n'))
                {
                    string[] parts = line.Split(new[] { ' ' }, 2);
                    int id;
                    if (parts.Length == 2 && int.TryParse(parts[0], out id)) found[id] = parts[1];
                }
            }
            int count = found.Count == 0 ? 0 : found.Keys.Max() + 1;
            names = new string[count];
            enterMarks = new string[count];
            exitMarks = new string[count];
            kinds = new int[count];
            foreach (KeyValuePair<int, string> entry in found)
            {
                names[entry.Key] = entry.Value;
                enterMarks[entry.Key] = ">" + entry.Value;
                exitMarks[entry.Key] = "<" + entry.Value;
                kinds[entry.Key] = entry.Value.EndsWith(".Awake") ? 0 : entry.Value.EndsWith(".OnEnable") ? 1 : 2;
            }
            sums = new long[count];
            calls = new int[count];
            Debug.Log("MRB_LOADT timing " + found.Count + " Awake/OnEnable/Start methods while loading");
        }

        internal static void Reset()
        {
            Array.Clear(sums, 0, sums.Length);
            Array.Clear(calls, 0, calls.Length);
            depth = 0;
        }

        public static void Enter(int id)
        {
            long now = Stopwatch.GetTimestamp();
            if ((uint)id >= (uint)names.Length) return;
            PerfLoad.Mark(enterMarks[id]);
            if (depth < Depth)
            {
                stackIds[depth] = id;
                stackStarts[depth] = now;
                stackChild[depth] = 0;
            }
            depth++;
        }

        public static void Exit(int id)
        {
            long now = Stopwatch.GetTimestamp();
            if ((uint)id >= (uint)names.Length || depth == 0) return;
            PerfLoad.Mark(exitMarks[id]);
            depth--;
            if (depth >= Depth) return;
            // A call that left by an exception has no Exit: drop down to this call's own entry.
            int at = depth;
            while (at >= 0 && stackIds[at] != id) at--;
            if (at < 0)
            {
                depth++;
                return;
            }
            depth = at;
            long elapsed = now - stackStarts[at];
            sums[id] += elapsed - stackChild[at];
            calls[id]++;
            if (at > 0) stackChild[at - 1] += elapsed;
        }

        internal static void Report()
        {
            if (names.Length == 0) return;
            var kindMs = new double[3];
            var kindCalls = new int[3];
            for (int i = 0; i < names.Length; i++)
            {
                kindMs[kinds[i]] += sums[i] * MsPerTick;
                kindCalls[kinds[i]] += calls[i];
            }
            string top = string.Join(" ", Enumerable.Range(0, names.Length).Where(i => calls[i] > 0).OrderByDescending(i => sums[i]).Take(Top)
                .Select(i => names[i] + "=" + PerfLoad.F(sums[i] * MsPerTick, 1) + "/" + calls[i]).ToArray());
            PerfLoad.Line("scripts awake=" + PerfLoad.F(kindMs[0], 0) + "/" + kindCalls[0] + " onenable=" + PerfLoad.F(kindMs[1], 0) + "/" + kindCalls[1] +
                          " start=" + PerfLoad.F(kindMs[2], 0) + "/" + kindCalls[2] + " top " + top);
        }
    }
}
