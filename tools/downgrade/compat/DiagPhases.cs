using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

// -mrb-phases: where a frame's time goes, in Unity 5.3, which has no PlayerLoop API and, in a release player, no
// profiler. The rewriter (rewriter/DiagPasses.cs, TimeUpdateRoots) wraps every Unity message the game's
// MonoBehaviours have (FixedUpdate, Update, LateUpdate, and the cameras' OnPreCull, OnPreRender, OnPostRender,
// OnRenderImage, OnWillRenderObject) in MRB.Game, MRB.Firstpass and Rewired_Core:
//   if (DiagPhaseGate.On) DiagPhases.Enter(id);  ...body...  if (DiagPhaseGate.On) DiagPhases.Exit(id);  (at each ret)
// which, with the flag off, is a static bool read at entry and at each return. With it on, each call's time is
// added to its method, without the time of the wrapped calls inside it (Player.Update's base.Update() is
// Character.Update's). The frame is cut at the first and last wrapped call of each kind, at the cameras'
// Camera.onPreCull and onPostRender, and at WaitForEndOfFrame, into (ms per frame, averaged over the heartbeat):
//   frame_start      the last frame's end to the first FixedUpdate: presenting, the wait for vsync, input
//   fixed            the first FixedUpdate to the last: the game's fixed steps and all but the last physics step
//   physics          the last FixedUpdate to the first Update: the last 2D physics step, the engine's early update
//   update           the first Update to the last (the game's Updates and the engine's work between them)
//   anim             the last Update to the first LateUpdate: coroutines (yield null), Animators, the engine's
//                    other update work
//   late             the first LateUpdate to the last
//   prerender        the last LateUpdate to the first camera: particle systems, renderer and canvas updates
//   render           the first camera's cull to the last one's OnPostRender or image effect
//   postrender       to the frame's end: the overlay canvases, the last image effects
// (a kind with no call that frame folds into the part before it), then the game's script time of each kind and
// the methods that took the most:
//   MRB_PHASES frames=<n> frame=<ms> frame_start= fixed= physics= update= anim= late= prerender= render= postrender=
//              scripts_fixed= scripts_update= scripts_late= scripts_render= top <Type.Method>=<ms>/<calls a frame> ...
// once per heartbeat (with -mrb-heartbeat). The timing itself costs about 1 microsecond a call on the PS Vita.
namespace MrbCompat
{
    // A class of its own without a static constructor, so the rewritten bodies' read of On needs no class init.
    public static class DiagPhaseGate
    {
        public static bool On;
    }

    public static class DiagPhases
    {
        const int Kinds = 4, Depth = 32, Top = 14;
        static readonly string[] KindNames = { "fixed", "update", "late", "render" };
        static readonly string[] Segments = { "frame_start", "fixed", "physics", "update", "anim", "late", "prerender", "render", "postrender" };
        static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        static string[] names = new string[0];
        static int[] kinds = new int[0];
        static long[] sums = new long[0];
        static int[] calls = new int[0];

        static readonly int[] stackIds = new int[Depth];
        static readonly long[] stackStarts = new long[Depth], stackChild = new long[Depth];
        static int depth;
        // The depths at which exceptions were logged (Thrown), innermost last: the entries below the top one may have
        // been left by an exception, so a timed message entering at that depth is taken as top-level for the frame's
        // cuts (first, last), as at depth 0. An Exit below a base pops it (that exception was caught: its caller ran
        // on), down to the base below, which may still be stale; EndOfFrame clears them. See Thrown.
        static readonly int[] staleBases = new int[8];
        static int staleCount;

        static int StaleBase
        {
            get { return staleCount > 0 ? staleBases[staleCount - 1] : 0; }
        }

        static readonly long[] first = new long[Kinds], last = new long[Kinds];
        static long cameraFirst, cameraLast, previousEnd;
        static readonly long[] segmentSums = new long[Segments.Length];
        static long frameSum;
        static int frames;

        internal static void Install()
        {
            if (!DiagFlags.Has("-mrb-phases")) return;
            LoadNames();
            Camera.onPreCull += c => { long now = Stopwatch.GetTimestamp(); if (cameraFirst == 0) cameraFirst = now; };
            Camera.onPostRender += c => { cameraLast = Stopwatch.GetTimestamp(); };
            DiagPhaseGate.On = true;
            Application.logMessageReceived += Thrown;
            Debug.Log("MRB_PHASES timing " + names.Count(n => n != null) + " Unity messages of the game's behaviours" +
                      (DiagFlags.Number("-mrb-heartbeat", 0f) > 0f ? "" : " (no -mrb-heartbeat: nothing will be reported)"));
        }

        // The rewriter's id -> "kind Type.Method" lists: a static Names() of the class MrbDiagPhaseNames it adds to
        // each assembly it wraps (lines "id kind name").
        static void LoadNames()
        {
            var found = new Dictionary<int, KeyValuePair<int, string>>();
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type;
                try { type = assembly.GetType("MrbDiagPhaseNames", false); }
                catch (Exception) { continue; }
                if (type == null) continue;
                MethodInfo method = type.GetMethod("Names", BindingFlags.Public | BindingFlags.Static);
                if (method == null) continue;
                foreach (string line in ((string)method.Invoke(null, null)).Split('\n'))
                {
                    string[] parts = line.Split(new[] { ' ' }, 3);
                    int id, kind;
                    if (parts.Length == 3 && int.TryParse(parts[0], out id) && int.TryParse(parts[1], out kind))
                        found[id] = new KeyValuePair<int, string>(kind, parts[2]);
                }
            }
            int count = found.Count == 0 ? 0 : found.Keys.Max() + 1;
            names = new string[count];
            kinds = new int[count];
            foreach (KeyValuePair<int, KeyValuePair<int, string>> entry in found)
            {
                kinds[entry.Key] = Math.Max(0, Math.Min(Kinds - 1, entry.Value.Key));
                names[entry.Key] = entry.Value.Value;
            }
            sums = new long[count];
            calls = new int[count];
        }

        public static void Enter(int id)
        {
            long now = Stopwatch.GetTimestamp();
            if ((uint)id >= (uint)kinds.Length) return;
            if (depth <= StaleBase)
            {
                int kind = kinds[id];
                if (first[kind] == 0) first[kind] = now;
            }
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
            if ((uint)id >= (uint)kinds.Length || depth == 0) return;
            depth--;
            if (depth >= Depth) return;
            // A call that left by an exception has no Exit: drop down to this call's own entry.
            int at = depth;
            while (at >= 0 && stackIds[at] != id) at--;
            if (at < 0)
            {
                depth++;  // not ours (an Exit whose Enter came before the gate opened): leave the stack
                return;
            }
            depth = at;
            // An Exit below a base is a caller that ran on after its exception (Unity caught it): that base wasn't stale.
            while (staleCount > 0 && at < staleBases[staleCount - 1]) staleCount--;
            long elapsed = now - stackStarts[at];
            sums[id] += elapsed - stackChild[at];
            calls[id]++;
            if (at > 0) stackChild[at - 1] += elapsed;  // to a stale caller too: harmless, it never Exits
            if (at <= StaleBase) last[kinds[id]] = now;
        }

        // An exception that leaves a Unity message reaches the log with no stack in the PS Vita's IL2CPP player, and its
        // wrapped calls never Exit: the calls still open when Unity logs it are where it was thrown (innermost last).
        // MRB_PHASES thrown in <calls> (or "outside every timed message": a coroutine, a trigger, an event), the first
        // ThrownLines distinct ones, each with its count every heartbeat it repeats in. The stack is left as it is: Unity
        // also logs exceptions it catches while the caller runs on (a coroutine's first step, a SendMessage receiver,
        // Debug.LogException), and that caller's Exit must still find its entry. A timed Unity message has no wrapped
        // caller, so the entries an uncaught one left stay until the frame's end (EndOfFrame), and a second exception
        // later in the same frame shows them before its own calls. So that the later messages of that frame still count
        // as top-level for the frame's cuts, the depth here is pushed on staleBases (Enter and Exit cut at the top base
        // instead of 0); an Exit below a base pops it, and EndOfFrame clears them. Limit: nothing here tells a caught
        // exception from an uncaught one, so after a caught one a call nested in the caller at that depth also passes the
        // top-level test. Its last cut is moved again when the caller exits, but a first cut of another kind (an Update
        // calling a wrapped LateUpdate method) comes early.
        const int ThrownLines = 24;
        static readonly Dictionary<string, int> thrown = new Dictionary<string, int>();

        static void Thrown(string message, string stack, LogType type)
        {
            if (type != LogType.Exception) return;
            if (depth > StaleBase)
            {
                if (staleCount < staleBases.Length) staleCount++;
                staleBases[staleCount - 1] = depth;
            }
            var open = new StringBuilder();
            for (int i = 0; i < Math.Min(depth, Depth); i++)
            {
                int id = stackIds[i];
                open.Append(i == 0 ? "" : " > ").Append((uint)id < (uint)names.Length && names[id] != null ? names[id] : "#" + id);
            }
            string key = (open.Length > 0 ? open.ToString() : "outside every timed message") + ": " + message;
            int count;
            if (thrown.TryGetValue(key, out count))
            {
                thrown[key] = count + 1;
                return;
            }
            if (thrown.Count >= ThrownLines) return;
            thrown[key] = 1;
            DiagThrown.Later("MRB_PHASES thrown in " + key + " (frame " + Time.frameCount + ", scene " + DiagHeartbeat.Scene + ")");
        }

        // The repeats since the last heartbeat (DiagHeartbeat, with the MRB_PHASES line).
        static string ThrownSince()
        {
            var parts = new StringBuilder();
            foreach (string key in thrown.Keys.ToArray())
                if (thrown[key] > 1)
                {
                    parts.Append(" | ").Append(thrown[key] - 1).Append("x ").Append(key);
                    thrown[key] = 1;
                }
            return parts.ToString();
        }

        // WaitForEndOfFrame (DiagHeartbeat): the frame is cut into its parts.
        internal static void EndOfFrame()
        {
            if (!DiagPhaseGate.On) return;
            long end = Stopwatch.GetTimestamp();
            if (previousEnd != 0)
            {
                // The cuts in frame order (0 where a kind had no call); each part runs to the next cut there is.
                long[] cuts =
                {
                    previousEnd, first[0], last[0], first[1], last[1], first[2], last[2],
                    Min(cameraFirst, first[3]), Math.Max(cameraLast, last[3]), end,
                };
                int from = 0;
                for (int i = 1; i < cuts.Length; i++)
                {
                    if (cuts[i] == 0 || cuts[i] < cuts[from]) continue;
                    segmentSums[Math.Min(from, Segments.Length - 1)] += cuts[i] - cuts[from];
                    from = i;
                }
                frameSum += end - previousEnd;
                frames++;
            }
            previousEnd = end;
            for (int k = 0; k < Kinds; k++) first[k] = last[k] = 0;
            cameraFirst = cameraLast = 0;
            depth = 0;
            staleCount = 0;
        }

        static long Min(long a, long b)
        {
            return a == 0 ? b : b == 0 ? a : Math.Min(a, b);
        }

        // The MRB_PHASES line for the frames since the last one; null when off.
        internal static string Report()
        {
            if (!DiagPhaseGate.On || frames == 0) return null;
            double per = MsPerTick / frames;
            var line = new StringBuilder("MRB_PHASES frames=").Append(frames).Append(" frame=").Append(DiagFlags.F(frameSum * per, 2));
            for (int i = 0; i < Segments.Length; i++) line.Append(' ').Append(Segments[i]).Append('=').Append(DiagFlags.F(segmentSums[i] * per, 2));
            var byKind = new long[Kinds];
            for (int id = 0; id < sums.Length; id++) byKind[kinds[id]] += sums[id];
            for (int k = 0; k < Kinds; k++) line.Append(" scripts_").Append(KindNames[k]).Append('=').Append(DiagFlags.F(byKind[k] * per, 2));
            line.Append(" top");
            foreach (int id in Enumerable.Range(0, sums.Length).Where(i => sums[i] > 0).OrderByDescending(i => sums[i]).Take(Top))
                line.Append(' ').Append(names[id] ?? ("#" + id)).Append('=').Append(DiagFlags.F(sums[id] * per, 2))
                    .Append('/').Append(DiagFlags.F(calls[id] / (double)frames, 0));
            string again = ThrownSince();
            if (again.Length > 0) line.Append(" thrown again").Append(again);
            Array.Clear(sums, 0, sums.Length);
            Array.Clear(calls, 0, calls.Length);
            Array.Clear(segmentSums, 0, segmentSums.Length);
            frameSum = 0;
            frames = 0;
            return line.ToString();
        }
    }
}
