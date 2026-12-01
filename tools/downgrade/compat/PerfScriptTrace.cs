using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.UI;

// What makes uGUI rebuild every frame (docs/script.md). A measuring aid, off unless its flag is given:
//   -mrb-script-trace <s>   every s seconds a MRB_SCRIPT_UI line:
//     layout=, graphic=   elements in uGUI's layout and graphic rebuild queues per frame (CanvasUpdateRegistry), read
//                         just before uGUI rebuilds them (a Canvas.willRenderCanvases handler put ahead of uGUI's own)
//     moved=              RectTransforms under an active canvas whose hasChanged was set since the last camera
//                         (game scripts, Animators, last frame's layout): each makes its canvas batch again
//     L: G: M:            the elements most often in each, as <root>/<...>/<name>(<type>)=<% of frames>, "*" when an
//                         enabled Animator sits on the element or above it in its canvas
// Reads private fields of uGUI by reflection and walks every RectTransform each frame: some ms a frame.
namespace MrbCompat
{
    public class PerfScriptTrace : MonoBehaviour
    {
        static float every;
        FieldInfo layoutField, graphicField;
        readonly Dictionary<string, int> layoutCounts = new Dictionary<string, int>(), graphicCounts = new Dictionary<string, int>(),
                                         movedCounts = new Dictionary<string, int>();
        readonly Dictionary<int, string> names = new Dictionary<int, string>();
        readonly List<RectTransform> rects = new List<RectTransform>();
        long layoutSum, graphicSum, movedSum;
        int frames, snapFrame = -1, resetFrame = -1, failures;
        float nextReport, nextScan;

        internal static void Start(float seconds)
        {
            if (every > 0f) return;
            every = Math.Max(1f, seconds);
            var host = new GameObject("MrbPerfScriptTrace");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            host.AddComponent<PerfScriptTrace>();
        }

        void Awake()
        {
            Type registry = typeof(CanvasUpdateRegistry);
            layoutField = registry.GetField("m_LayoutRebuildQueue", BindingFlags.Instance | BindingFlags.NonPublic);
            graphicField = registry.GetField("m_GraphicRebuildQueue", BindingFlags.Instance | BindingFlags.NonPublic);
            // Ahead of CanvasUpdateRegistry.PerformUpdate, which empties the queues: first in the event's delegate.
            FieldInfo backing = typeof(Canvas).GetField("willRenderCanvases", BindingFlags.Static | BindingFlags.NonPublic);
            var mine = new Canvas.WillRenderCanvases(Snapshot);
            object current = backing != null ? backing.GetValue(null) : null;
            if (backing != null)
                backing.SetValue(null, Delegate.Combine(mine, current as Delegate));
            else
                Canvas.willRenderCanvases += mine;
            Camera.onPreCull += ResetMoved;
            Debug.Log("MRB_SCRIPT_UI tracing every " + every + " s (queues " + (layoutField != null) + "/" + (graphicField != null) +
                      ", first handler " + (backing != null) + ")");
            nextReport = Time.realtimeSinceStartup + every;
        }

        void Snapshot()
        {
            if (Time.frameCount == snapFrame) return;
            snapFrame = Time.frameCount;
            frames++;
            try
            {
                CanvasUpdateRegistry registry = CanvasUpdateRegistry.instance;
                layoutSum += Tally(layoutField != null ? layoutField.GetValue(registry) : null, layoutCounts);
                graphicSum += Tally(graphicField != null ? graphicField.GetValue(registry) : null, graphicCounts);
                if (Time.realtimeSinceStartup >= nextScan)
                {
                    nextScan = Time.realtimeSinceStartup + 0.5f;
                    rects.Clear();
                    foreach (Canvas canvas in FindObjectsOfType<Canvas>())
                        if (canvas.isRootCanvas && canvas.isActiveAndEnabled) rects.AddRange(canvas.GetComponentsInChildren<RectTransform>());
                }
                foreach (RectTransform rect in rects)
                    if (rect != null && rect.hasChanged && rect.gameObject.activeInHierarchy)
                    {
                        movedSum++;
                        Bump(movedCounts, Name(rect, "RectTransform"));
                    }
            }
            catch (Exception exception)
            {
                if (failures++ < 3) Debug.Log("MRB_SCRIPT_UI snapshot failed: " + exception);
            }
        }

        void ResetMoved(Camera camera)
        {
            if (Time.frameCount == resetFrame) return;
            resetFrame = Time.frameCount;
            foreach (RectTransform rect in rects)
                if (rect != null) rect.hasChanged = false;
        }

        // uGUI's IndexedSet throws on GetEnumerator: read it through its IList indexer.
        int Tally(object queue, Dictionary<string, int> counts)
        {
            var list = queue as IList<ICanvasElement>;
            if (list == null) return 0;
            int n = 0;
            for (int i = 0; i < list.Count; i++)
            {
                object item = list[i];
                var element = item as ICanvasElement;
                if (element == null || element.IsDestroyed() || element.transform == null) continue;
                n++;
                Bump(counts, Name(element.transform, item.GetType().Name));
            }
            return n;
        }

        static void Bump(Dictionary<string, int> counts, string key)
        {
            int c;
            counts.TryGetValue(key, out c);
            counts[key] = c + 1;
        }

        string Name(Transform transform, string kind)
        {
            int id = transform.GetInstanceID() ^ kind.GetHashCode();
            string name;
            if (names.TryGetValue(id, out name)) return Hidden(transform) ? name + "[hidden]" : name;
            var parts = new List<string>();
            bool animated = false;
            for (Transform t = transform; t != null; t = t.parent)
            {
                parts.Add(t.name.Replace(' ', '_'));
                Animator animator = t.GetComponent<Animator>();
                if (animator != null && animator.enabled) animated = true;
                if (t.GetComponent<Canvas>() != null && t.GetComponent<Canvas>().isRootCanvas) break;
            }
            parts.Reverse();
            if (parts.Count > 5) parts.RemoveRange(1, parts.Count - 4);
            name = string.Join("/", parts.ToArray()) + "(" + kind + ")" + (animated ? "*" : "");
            names[id] = name;
            return Hidden(transform) ? name + "[hidden]" : name;
        }

        // Drawn as nothing: a CanvasGroup at alpha 0 or a disabled Canvas on it or above it.
        internal static bool Hidden(Transform transform)
        {
            for (Transform t = transform; t != null; t = t.parent)
            {
                CanvasGroup group = t.GetComponent<CanvasGroup>();
                if (group != null && group.alpha <= 0f) return true;
                Canvas canvas = t.GetComponent<Canvas>();
                if (canvas != null && !canvas.enabled) return true;
                if (group != null && group.ignoreParentGroups) break;
            }
            return false;
        }

        void Update()
        {
            if (Time.realtimeSinceStartup < nextReport) return;
            nextReport = Time.realtimeSinceStartup + every;
            if (frames > 0)
            {
                var line = new StringBuilder();
                line.Append("MRB_SCRIPT_UI t=").Append(DiagFlags.F(Time.realtimeSinceStartup, 1))
                    .Append(" scene=").Append(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name.Replace(' ', '_'))
                    .Append(" frames=").Append(frames)
                    .Append(" layout=").Append(DiagFlags.F((double)layoutSum / frames, 2))
                    .Append(" graphic=").Append(DiagFlags.F((double)graphicSum / frames, 2))
                    .Append(" moved=").Append(DiagFlags.F((double)movedSum / frames, 2));
                Top(line, " | L:", layoutCounts);
                Top(line, " | G:", graphicCounts);
                Top(line, " | M:", movedCounts);
                Debug.Log(line.ToString());
            }
            frames = 0;
            layoutSum = graphicSum = movedSum = 0;
            layoutCounts.Clear();
            graphicCounts.Clear();
            movedCounts.Clear();
            if (names.Count > 5000) names.Clear();
        }

        void Top(StringBuilder line, string label, Dictionary<string, int> counts)
        {
            line.Append(label);
            foreach (KeyValuePair<string, int> pair in counts.OrderByDescending(p => p.Value).Take(12))
                line.Append(' ').Append(pair.Key).Append('=').Append(100 * pair.Value / frames).Append('%');
        }
    }
}
