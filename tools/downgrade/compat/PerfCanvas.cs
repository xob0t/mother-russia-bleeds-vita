using System;
using System.Diagnostics;
using UnityEngine;
using Debug = UnityEngine.Debug;

// -mrb-canvas-time: splits the frame's "prerender" (MRB_PHASES: the last LateUpdate to the first camera's cull) at
// uGUI's Canvas.willRenderCanvases, which runs the layout and graphic rebuilds (CanvasUpdateRegistry) and then the
// canvases' batching. One handler is added before the first scene loads, so it runs before the registry's (which
// registers when the first UI element wakes); a second is added after, so it runs after. With the heartbeat, one
// line per beat, ms per frame:
//   MRB_CANVAS frames= rebuild=<first handler to last: uGUI's layout and graphic rebuilds>
//              after=<last handler to the first camera's onPreCull: canvas batching, renderer and particle updates>
//              canvases=<enabled root canvases> graphics=<enabled Graphics under them, counted at the beat>
//              roots= <name>:<graphics>g<enabled Animators>a<nested canvases>c for each root canvas
namespace MrbCompat
{
    public class PerfCanvas : MonoBehaviour
    {
        static readonly Stopwatch clock = Stopwatch.StartNew();
        static bool on;
        static long first, last, rebuildSum, afterSum;
        static int frames, lastFrame = -1, preCullFrame = -1;
        float next;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Early()
        {
            if (Array.IndexOf(Platform.Args, "-mrb-canvas-time") < 0) return;
            on = true;
            Canvas.willRenderCanvases += First;
        }

        // The PC copy, whose player runs no RuntimeInitializeOnLoadMethod of MrbCompat (DiagFlags.Install calls this):
        // uGUI's registry has registered by then, so First goes in front of it through the event's backing field.
        public static void InstallLate()
        {
            if (on || Platform.Vita || Array.IndexOf(Platform.Args, "-mrb-canvas-time") < 0) return;
            var field = typeof(Canvas).GetField("willRenderCanvases", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            if (field == null) return;
            on = true;
            field.SetValue(null, Delegate.Combine(new Canvas.WillRenderCanvases(First), (Delegate)field.GetValue(null)));
            Late();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Late()
        {
            if (!on) return;
            Canvas.willRenderCanvases += Last;
            Camera.onPreCull += PreCull;
            var host = new GameObject("MrbPerfCanvas");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            host.AddComponent<PerfCanvas>();
        }

        // The last frame's split, in ms, for MenuTest's per-press lines (-1 until -mrb-canvas-time has measured one).
        public static float FrameRebuildMs = -1f, FrameAfterMs = -1f;
        // And the uGUI rebuild queues' lengths at the start of that frame's rebuild (layout, graphic), and what was
        // queued, grouped by path: only while Sample is on, which DiagMenuPress sets for the frames of a press it measures.
        public static int FrameLayouts = -1, FrameGraphics = -1;
        public static bool Sample;
        public static string FrameSample;
        static System.Reflection.FieldInfo layoutQueue, graphicQueue;
        static System.Reflection.PropertyInfo countProperty, itemProperty;

        static void First()
        {
            first = clock.ElapsedTicks;
            if (!Sample) return;
            try
            {
                if (layoutQueue == null)
                {
                    var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    layoutQueue = typeof(UnityEngine.UI.CanvasUpdateRegistry).GetField("m_LayoutRebuildQueue", flags);
                    graphicQueue = typeof(UnityEngine.UI.CanvasUpdateRegistry).GetField("m_GraphicRebuildQueue", flags);
                    countProperty = layoutQueue.FieldType.GetProperty("Count");
                }
                object registry = UnityEngine.UI.CanvasUpdateRegistry.instance;
                object layouts = layoutQueue.GetValue(registry), graphics = graphicQueue.GetValue(registry);
                FrameLayouts = (int)countProperty.GetValue(layouts, null);
                FrameGraphics = (int)countProperty.GetValue(graphics, null);
                var names = new System.Text.StringBuilder();
                if (itemProperty == null) itemProperty = graphicQueue.FieldType.GetProperty("Item");
                var counts = new System.Collections.Generic.Dictionary<string, int>();
                for (int i = 0; i < FrameGraphics; i++)
                {
                    var e = itemProperty.GetValue(graphics, new object[] { i }) as UnityEngine.UI.ICanvasElement;
                    Transform t = e != null ? e.transform : null;
                    // Grouped by the path's second and third names under the root.
                    string key = "?";
                    if (t != null)
                    {
                        var path = new System.Collections.Generic.List<string>();
                        for (Transform u = t; u != null; u = u.parent) path.Insert(0, u.name);
                        key = string.Join("/", path.GetRange(0, Math.Min(3, path.Count)).ToArray()) + ":" + e.GetType().Name;
                    }
                    int c;
                    counts.TryGetValue(key, out c);
                    counts[key] = c + 1;
                }
                foreach (var kv in counts) names.Append(kv.Key).Append('=').Append(kv.Value).Append('|');
                FrameSample = names.ToString();
            }
            catch (Exception) { Sample = false; }
        }

        static void Last()
        {
            last = clock.ElapsedTicks;
            rebuildSum += last - first;
            lastFrame = Time.frameCount;
            FrameRebuildMs = (float)((last - first) * 1000.0 / Stopwatch.Frequency);
        }

        static void PreCull(Camera camera)
        {
            int frame = Time.frameCount;
            if (frame == preCullFrame || frame != lastFrame) return;
            preCullFrame = frame;
            long after = clock.ElapsedTicks - last;
            afterSum += after;
            FrameAfterMs = (float)(after * 1000.0 / Stopwatch.Frequency);
            frames++;
        }

        void Update()
        {
            float now = Time.realtimeSinceStartup;
            if (now < next) return;
            next = now + Math.Max(2f, DiagFlags.Number("-mrb-heartbeat", 5f));
            if (frames == 0) return;
            double ms = 1000.0 / Stopwatch.Frequency;
            int canvases = 0, graphics = 0;
            var detail = new System.Text.StringBuilder();
            foreach (Canvas c in FindObjectsOfType<Canvas>())
            {
                if (!c.isActiveAndEnabled || !c.isRootCanvas) continue;
                canvases++;
                int mine = 0, animated = 0, nestedCanvases = 0;
                foreach (UnityEngine.UI.Graphic g in c.GetComponentsInChildren<UnityEngine.UI.Graphic>()) if (g.enabled) mine++;
                foreach (Animator a in c.GetComponentsInChildren<Animator>()) if (a.isActiveAndEnabled) animated++;
                nestedCanvases = c.GetComponentsInChildren<Canvas>().Length - 1;
                graphics += mine;
                detail.Append(' ').Append(c.name.Replace(' ', '_')).Append(':').Append(mine).Append('g').Append(animated).Append('a').Append(nestedCanvases).Append('c');
            }
            Debug.Log("MRB_CANVAS frames=" + frames + " rebuild=" + DiagFlags.F(rebuildSum * ms / frames, 2) + " after=" + DiagFlags.F(afterSum * ms / frames, 2) +
                      " canvases=" + canvases + " graphics=" + graphics + " roots=" + detail);
            frames = 0;
            rebuildSum = afterSum = 0;
        }
    }
}
