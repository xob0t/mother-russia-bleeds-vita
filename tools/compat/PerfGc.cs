using System;
using System.Globalization;
using System.Runtime.InteropServices;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

// When the garbage collector runs (docs/perf.md), from huntdown-vita's compat/Gc.cs (same author). IL2CPP's
// collector (Boehm's) stops the game and walks the whole managed heap, about 20 MB in a level, each time a MB or
// two have been allocated. On the PS Vita it is held (GC_disable) and collects only where a stop doesn't show:
// when a scene starts (GameManager.InitStart, behind the loading screen or a checkpoint restart's fade) with
// LevelMinMB or more of garbage, and when the pause menu opens (Toolbox.Pause) with PauseMinMB or more. Play
// that reaches neither collects where it is at the cap. The rewriter (rewriter/PerfPasses.cs, HookGcPoints) has
// those two methods call SceneStart and Paused first.
//   -mrb-gc held|game   held: the PS Vita's default; game: the collector's own timing
//   -mrb-gc-cap <MB>    with held, the garbage that collects anywhere (default 24)
// Each collection while held logs an MRB_GC line with its time.
namespace MrbCompat
{
    public static class PerfGc
    {
        const float CapMB = 24f, LevelMinMB = 1f, PauseMinMB = 4f;
        const long MB = 1024 * 1024;
        static bool held;
        static long cap;
        static int checkFrame;

        // Boehm's own calls, linked into the PS Vita's code module (il2CppAssemblies.suprx) with the collector.
        [DllImport("__Internal")] static extern void GC_disable();
        [DllImport("__Internal")] static extern void GC_enable();
        [DllImport("__Internal")] static extern UIntPtr GC_get_bytes_since_gc();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            if (!Platform.Vita || held || (Platform.Value("-mrb-gc") ?? "held") != "held") return;
            float mb;
            string word = Platform.Value("-mrb-gc-cap");
            cap = (long)((word != null && float.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out mb) && mb > 0f ? mb : CapMB) * MB);
            try
            {
                HoldNative();
                held = true;
                var host = new GameObject("MrbGc");
                host.hideFlags = HideFlags.HideAndDontSave;
                UnityEngine.Object.DontDestroyOnLoad(host);
                host.AddComponent<PerfGcCap>();
                Debug.Log("MRB_GC held: collects at scene starts (" + LevelMinMB + " MB or more), pauses (" + PauseMinMB + " MB) and at " + cap / MB + " MB of garbage");
            }
            catch (Exception exception)
            {
                Debug.Log("MRB_GC not held: " + exception.GetType().Name + ": " + exception.Message);
            }
        }

        static void HoldNative()
        {
            GC_disable();
        }

        // GameManager.InitStart: a scene's start, or a restart from a checkpoint.
        public static void SceneStart()
        {
            PerfFind.LevelStarted();  // the registries of the scene's components collect again (PerfSpawn.cs)
            if (held) Collect("scene", (long)(LevelMinMB * MB));
        }

        // Toolbox.Pause: the pause menu opens.
        public static void Paused()
        {
            if (held) Collect("pause", (long)(PauseMinMB * MB));
        }

        internal static void CheckCap()
        {
            if (held && ++checkFrame % 30 == 0) Collect("cap", cap);
        }

        static void Collect(string where, long least)
        {
            long garbage = (long)GC_get_bytes_since_gc();
            if (garbage < least) return;
            long before = GC.GetTotalMemory(false);
            var watch = Stopwatch.StartNew();
            GC_enable();
            GC.Collect();
            GC_disable();
            Debug.Log("MRB_GC " + where + ": " + watch.Elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture) + " ms, " +
                      garbage / 1024 + " KB allocated since the last, heap " + Mb(before) + " -> " + Mb(GC.GetTotalMemory(false)) + " MB");
        }

        static string Mb(long bytes)
        {
            return (bytes / (double)MB).ToString("F1", CultureInfo.InvariantCulture);
        }
    }

    public class PerfGcCap : MonoBehaviour
    {
        static readonly int costLateUpdate = PerfCost.Id("PerfGcCap.LateUpdate");

        void LateUpdate()
        {
            long costStart = PerfCost.Start();
            try { LateUpdateTimed(); }
            finally { PerfCost.Stop(costLateUpdate, costStart); }
        }

        void LateUpdateTimed()
        {
            PerfGc.CheckCap();
        }
    }
}
