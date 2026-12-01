using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

// -mrb-cost <s>: what MrbCompat's own frame methods and its periodic searches of the scene cost on the main thread,
// which MRB_PHASES can't see (it times the game's assemblies only; MrbCompat's Updates and LateUpdates fall into the
// phases' non-script time). Every s seconds one line:
//   MRB_COST t= scene= frames= <site>=<ms per frame>/<max ms in one call>/<calls per s> ...
// sorted by ms per frame. A site is a method (PerfLights.Update) or a search inside one (scan Light): those are
// FindObjectsOfType and Resources.FindObjectsOfTypeAll, which walk every loaded object. Off without the flag: each
// site is then one static bool read.
namespace MrbCompat
{
    public class PerfCost : MonoBehaviour
    {
        public static bool On;
        static float every;
        static readonly List<string> names = new List<string>();
        static readonly Dictionary<string, int> ids = new Dictionary<string, int>();
        static long[] total = new long[64], max = new long[64];
        static int[] calls = new int[64];
        static int frames;
        static float next, since;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            string word = Platform.Value("-mrb-cost");
            if (word == null || !float.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out every) || every <= 0f) return;
            var host = new GameObject("MrbPerfCost");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            host.AddComponent<PerfCost>();
            On = true;
            Debug.Log("MRB_COST every " + every.ToString("0.##", CultureInfo.InvariantCulture) + " s");
        }

        public static int Id(string name)
        {
            int id;
            if (ids.TryGetValue(name, out id)) return id;
            id = names.Count;
            names.Add(name);
            ids[name] = id;
            if (id >= total.Length)
            {
                System.Array.Resize(ref total, total.Length * 2);
                System.Array.Resize(ref max, max.Length * 2);
                System.Array.Resize(ref calls, calls.Length * 2);
            }
            return id;
        }

        public static long Start()
        {
            return On ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
        }

        public static void Stop(int id, long start)
        {
            if (!On || start == 0L) return;
            long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - start;
            total[id] += ticks;
            if (ticks > max[id]) max[id] = ticks;
            calls[id]++;
        }

        // By name, for the rarer sites (the searches).
        public static void Stop(string name, long start)
        {
            if (!On || start == 0L) return;
            Stop(Id(name), start);
        }

        void LateUpdate()
        {
            frames++;
            float now = Time.realtimeSinceStartup;
            if (next == 0f)
            {
                next = now + every;
                since = now;
                return;
            }
            if (now < next) return;
            double toMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            float seconds = Mathf.Max(0.001f, now - since);
            var order = new List<int>();
            for (int i = 0; i < names.Count; i++)
                if (calls[i] > 0) order.Add(i);
            order.Sort((a, b) => total[b].CompareTo(total[a]));
            var line = new StringBuilder("MRB_COST t=").Append(now.ToString("F1", CultureInfo.InvariantCulture))
                .Append(" scene=").Append(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name.Replace(' ', '_'))
                .Append(" frames=").Append(frames);
            foreach (int i in order)
                line.Append(' ').Append(names[i]).Append('=')
                    .Append((total[i] * toMs / Mathf.Max(1, frames)).ToString("F3", CultureInfo.InvariantCulture)).Append('/')
                    .Append((max[i] * toMs).ToString("F2", CultureInfo.InvariantCulture)).Append('/')
                    .Append((calls[i] / seconds).ToString("F1", CultureInfo.InvariantCulture));
            Debug.Log(line.ToString());
            for (int i = 0; i < names.Count; i++)
            {
                total[i] = max[i] = 0;
                calls[i] = 0;
            }
            frames = 0;
            since = now;
            next = now + every;
        }
    }
}
