using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;

// -mrb-exc-trace, in a measurement build only (MRB_EXC_TRACE=1 in the rewriter's environment; rewriter/DiagPasses.cs,
// TraceGameCalls): where an exception was thrown, which the PS Vita's IL2CPP player doesn't say (its exceptions
// reach the log with no stack). Every method with a body in Assembly-CSharp and Assembly-CSharp-firstpass (property
// accessors left out) starts with
//   if (DiagThrownGate.On) DiagThrown.Enter(id);   and before each ret   if (DiagThrownGate.On) DiagThrown.Exit(id);
// so a stack of the game's open calls is kept. A call left by an exception never Exits, so when Unity logs an
// uncaught exception (LogType.Exception), the calls still open are the managed stack at the throw, innermost last
// (the port's own code called from the innermost one isn't on it):
//   MRB_EXC thrown in <Type.Method> > ... : <message> (frame, scene)
// for the first Lines distinct stacks, and the repeats of each once a second. A call whose exception the game
// catches itself leaves its entry until the catching call Exits. The bookkeeping costs a call and a few array
// writes per game call, so frame times in such a build say little.
namespace MrbCompat
{
    // No static constructor: the rewritten bodies' read of On needs no class init.
    public static class DiagThrownGate
    {
        public static bool On;
    }

    public static class DiagThrown
    {
        const int Depth = 256, Lines = 40;
        static readonly int[] stack = new int[Depth];
        static int depth;
        static string[] names;
        static readonly Dictionary<string, int> seen = new Dictionary<string, int>();
        static float lastRepeats;

        internal static void Install()
        {
            if (!DiagFlags.Has("-mrb-exc-trace")) return;
            Type holder = null;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { holder = assembly.GetType("MrbDiagTraceNames", false); }
                catch (Exception) { continue; }
                if (holder != null) break;
            }
            if (holder == null)
            {
                Debug.Log("MRB_EXC -mrb-exc-trace needs a build rewritten with MRB_EXC_TRACE=1: nothing traced");
                return;
            }
            Application.logMessageReceived += Received;
            DiagThrownGate.On = true;
            Debug.Log("MRB_EXC tracing the game's calls");
            // -mrb-exc-test: once, 5 s into the first level, GameManager.RemovePlayer(null) (it reads p.transform first),
            // so the next line should be MRB_EXC thrown in GameManager.RemovePlayer.
            if (DiagFlags.Has("-mrb-exc-test"))
            {
                var host = new GameObject("MrbExcTest");
                host.hideFlags = HideFlags.HideAndDontSave;
                UnityEngine.Object.DontDestroyOnLoad(host);
                host.AddComponent<ExcTest>();
            }
        }

        class ExcTest : MonoBehaviour
        {
            float levelStart = -1f;

            void Update()
            {
                if (!DiagHeartbeat.Scene.StartsWith("Level") || DiagLevels.Loading) return;
                if (levelStart < 0f) levelStart = Time.time;
                if (Time.time - levelStart < 5f) return;
                enabled = false;
                MethodInfo remove = DiagGame.Type("GameManager").GetMethod("RemovePlayer", BindingFlags.Public | BindingFlags.Static);
                remove.Invoke(null, new object[] { null });
            }
        }

        public static void Enter(int id)
        {
            if (depth < Depth) stack[depth] = id;
            depth++;
        }

        public static void Exit(int id)
        {
            if (depth <= 0) return;
            int top = depth - 1;
            if (top < Depth && stack[top] == id)
            {
                depth = top;
                return;
            }
            if (top >= Depth)
            {
                depth = top;
                return;
            }
            // Calls above this one left by an exception that was caught: drop down to this call's entry.
            int at = top;
            while (at >= 0 && stack[at] != id) at--;
            if (at >= 0) depth = at;
        }

        static void Received(string message, string trace, LogType type)
        {
            if (type != LogType.Exception) return;
            // The stack is left as it is: Unity also logs exceptions it catches while the caller runs on (a coroutine's first
            // step, a SendMessage receiver, Debug.LogException), and that caller's Exit must still find its entry. The calls
            // an uncaught exception left are dropped by their caller's Exit or at the frame's end (EndOfFrame), so a second
            // exception later in the same frame can show the first one's calls before its own.
            int open = depth;
            DiagThrownGate.On = false;  // nothing below is traced into the stack being read
            try
            {
                if (names == null) names = LoadNames();
                var line = new StringBuilder();
                for (int i = 0; i < Math.Min(open, Depth); i++)
                {
                    int id = stack[i];
                    line.Append(i == 0 ? "" : " > ").Append((uint)id < (uint)names.Length && names[id] != null ? names[id] : "#" + id);
                }
                if (open > Depth) line.Append(" > (" + (open - Depth) + " more)");
                string key = (open == 0 ? "no game call" : line.ToString()) + ": " + message;
                int count;
                seen.TryGetValue(key, out count);
                seen[key] = count + 1;
                if (count == 0 && seen.Count <= Lines)
                    Later("MRB_EXC thrown in " + key + " (frame " + Time.frameCount + ", " + DiagHeartbeat.Scene + ")");
                if (Time.realtimeSinceStartup - lastRepeats >= 1f)
                {
                    lastRepeats = Time.realtimeSinceStartup;
                    var repeats = new StringBuilder();
                    foreach (KeyValuePair<string, int> entry in seen)
                        if (entry.Value > 1) repeats.Append(" | ").Append(entry.Value - 1).Append("x ").Append(entry.Key.Length > 300 ? "..." + entry.Key.Substring(entry.Key.Length - 300) : entry.Key);
                    if (repeats.Length > 0) Later("MRB_EXC repeats since the first:" + repeats);
                }
            }
            finally
            {
                DiagThrownGate.On = true;
            }
        }

        // WaitForEndOfFrame (DiagHeartbeat): no game call is open between coroutines, so what is left is from exceptions.
        internal static void EndOfFrame()
        {
            depth = 0;
        }

        // Unity 5.3 drops a Debug.Log made inside its log callback: the lines wait for the harness's next frame
        // (DiagHeartbeat, Flush). DiagPhases' MRB_PHASES thrown lines too.
        static readonly List<string> later = new List<string>();

        internal static void Later(string line)
        {
            if (later.Count < 64) later.Add(line);
        }

        internal static void Flush()
        {
            if (later.Count == 0) return;
            string[] lines = later.ToArray();
            later.Clear();
            foreach (string line in lines) Debug.Log(line);
        }

        // The rewriter's "id Type.Method" lines, from MrbDiagTraceNames.Names() in each traced assembly.
        static string[] LoadNames()
        {
            var found = new Dictionary<int, string>();
            int max = -1;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type;
                try { type = assembly.GetType("MrbDiagTraceNames", false); }
                catch (Exception) { continue; }
                if (type == null) continue;
                MethodInfo method = type.GetMethod("Names", BindingFlags.Public | BindingFlags.Static);
                if (method == null) continue;
                foreach (string line in ((string)method.Invoke(null, null)).Split('\n'))
                {
                    int space = line.IndexOf(' '), id;
                    if (space > 0 && int.TryParse(line.Substring(0, space), out id))
                    {
                        found[id] = line.Substring(space + 1);
                        max = Math.Max(max, id);
                    }
                }
            }
            var result = new string[max + 1];
            foreach (KeyValuePair<int, string> entry in found) result[entry.Key] = entry.Value;
            return result;
        }
    }
}
