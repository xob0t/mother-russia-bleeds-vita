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

        static void First()
        {
            first = clock.ElapsedTicks;
        }

        static void Last()
        {
            last = clock.ElapsedTicks;
            rebuildSum += last - first;
            lastFrame = Time.frameCount;
        }

        static void PreCull(Camera camera)
        {
            int frame = Time.frameCount;
            if (frame == preCullFrame || frame != lastFrame) return;
            preCullFrame = frame;
            afterSum += clock.ElapsedTicks - last;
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
