using System;
using System.Diagnostics;
using System.Reflection;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

// -mrb-menu-press: frame times around each left/right press in the main menu's paged screens (docs/perf.md,
// "The achievements screen"). The Menu's Update starts a page change by setting its field `transition` to -1 or 1
// (SwitchAchievement, SwitchGameMode, the level select, the leaderboards) and ends it by setting it back to 0; this
// watches that field and logs one line per press, over the frames from the one where it changes (whichever of the
// Menu's Update and this one runs first, the press's own work and its first render are in) to Tail frames after it
// is 0 again (the last frame's render), at most Cap seconds:
//   MRB_PRESS n= on=<the selected object> dir= page=<achievement page before the press> frames= ms=<the window's
//             length> max=<ms> avg=<ms> first=<the window's first two frames, ms> before=<average ms over the half
//             second before> rebuild_max= after_max=<-mrb-canvas-time's split of the slowest frame, ms; -1 without
//             it> layouts_max= graphics_max= graphics=<the most uGUI layout and graphic rebuilds queued in one frame>
// Frame times are wall-clock between this object's Updates, as the heartbeat's. Works with real presses (Vita3K's
// key, vitacompanion's press) and with MenuTest's ach:<dir> step on the PC copy. Nothing runs without the flag.
namespace MrbCompat
{
    public class DiagMenuPress : MonoBehaviour
    {
        const float Cap = 3f;
        const int Tail = 2;
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        static bool installed;
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly float[] ring = new float[64];
        readonly float[] ringAt = new float[64];
        int ringNext;
        long lastTicks = -1;

        MonoBehaviour menu;
        FieldInfo transitionField, pageField, eventsField;
        int lastTransition;
        int sceneIndex = -2;  // the active scene's build index: no string a frame
        bool inMenu;

        // The press being measured.
        bool open;
        float openAt, maxMs, sumMs, firstMs, beforeMs, rebuildMax, afterMax;
        int frames, presses, dir, page, layoutsMax, graphicsMax, tail;
        string sample;
        string on;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        public static void Install()
        {
            if (installed) return;
            installed = true;
            if (Array.IndexOf(Platform.Args, "-mrb-menu-press") < 0) return;
            var host = new GameObject("MrbDiagMenuPress");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            host.AddComponent<DiagMenuPress>();
            Debug.Log("MRB_PRESS tracing the menu's left/right page changes");
        }

        void Update()
        {
            long now = clock.ElapsedTicks;
            float ms = lastTicks < 0 ? 0f : (float)((now - lastTicks) * 1000.0 / Stopwatch.Frequency);
            lastTicks = now;
            float t = Time.realtimeSinceStartup;
            ring[ringNext] = ms;
            ringAt[ringNext] = t;
            ringNext = (ringNext + 1) % ring.Length;

            int active = SceneManager.GetActiveScene().buildIndex;
            if (active != sceneIndex)
            {
                sceneIndex = active;
                inMenu = SceneManager.GetActiveScene().name == "Menu";
                menu = null;
                lastTransition = 0;
                open = false;
                PerfCanvas.Sample = false;
            }
            if (!inMenu) return;
            if (menu == null && !Find()) return;

            int transition = (int)transitionField.GetValue(menu);
            if (transition != 0 && lastTransition == 0 && !open) Begin(transition, t);
            lastTransition = transition;
            if (!open) return;
            Add(ms);
            if (transition == 0) tail++;
            if (tail > Tail || t - openAt > Cap) End(t);
        }

        bool Find()
        {
            foreach (MonoBehaviour m in FindObjectsOfType<MonoBehaviour>())
            {
                if (m.GetType().Name != "Menu") continue;
                Type type = m.GetType();
                transitionField = type.GetField("transition", Fields);
                pageField = type.GetField("current_achievement_page", Fields);
                eventsField = type.GetField("event_system", Fields);
                if (transitionField == null) return false;
                menu = m;
                return true;
            }
            return false;
        }

        void Begin(int direction, float t)
        {
            open = true;
            presses++;
            // PerfCanvas samples uGUI's rebuild queues only while a press is measured.
            PerfCanvas.FrameLayouts = PerfCanvas.FrameGraphics = -1;
            PerfCanvas.FrameSample = "";
            PerfCanvas.Sample = true;
            dir = direction;
            page = pageField != null ? (int)pageField.GetValue(menu) : -1;
            EventSystem events = eventsField != null ? eventsField.GetValue(menu) as EventSystem : null;
            GameObject selected = events != null ? events.currentSelectedGameObject : null;
            on = selected != null ? selected.name : "(nothing)";
            openAt = t;
            frames = tail = 0;
            maxMs = sumMs = rebuildMax = afterMax = 0f;
            layoutsMax = graphicsMax = -1;
            sample = "";
            firstMs = 0f;
            // The half second before this frame (this frame's own time is in the ring's last slot).
            float sum = 0f;
            int n = 0;
            for (int i = 2; i <= ring.Length; i++)
            {
                int k = (ringNext - i + ring.Length) % ring.Length;
                if (ringAt[k] <= 0f || t - ringAt[k] > 0.5f) break;
                sum += ring[k];
                n++;
            }
            beforeMs = n > 0 ? sum / n : -1f;
        }

        // ms is the frame that ended at this Update.
        void Add(float ms)
        {
            frames++;
            if (frames <= 2) firstMs = Math.Max(firstMs, ms);
            sumMs += ms;
            if (PerfCanvas.FrameGraphics > graphicsMax)
            {
                graphicsMax = PerfCanvas.FrameGraphics;
                sample = PerfCanvas.FrameSample;
            }
            layoutsMax = Math.Max(layoutsMax, PerfCanvas.FrameLayouts);
            if (ms > maxMs)
            {
                maxMs = ms;
                rebuildMax = PerfCanvas.FrameRebuildMs;
                afterMax = PerfCanvas.FrameAfterMs;
            }
        }

        void End(float t)
        {
            open = false;
            PerfCanvas.Sample = false;
            Debug.Log("MRB_PRESS n=" + presses + " on=" + on + " dir=" + dir + " page=" + page + " frames=" + frames +
                      " ms=" + DiagFlags.F((t - openAt) * 1000f, 0) + " max=" + DiagFlags.F(maxMs, 1) + " avg=" + DiagFlags.F(sumMs / frames, 1) +
                      " first=" + DiagFlags.F(firstMs, 1) + " before=" + DiagFlags.F(beforeMs, 1) + " rebuild_max=" + DiagFlags.F(rebuildMax, 1) +
                      " after_max=" + DiagFlags.F(afterMax, 1) + " layouts_max=" + layoutsMax + " graphics_max=" + graphicsMax + " graphics=" + sample);
        }
    }
}
