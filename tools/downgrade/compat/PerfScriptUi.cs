using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

// Hidden UI elements that animate anyway (docs/script.md). An Animator that applies to a uGUI element dirties it in
// every frame (Graphic.OnDidApplyAnimationProperties -> SetAllDirty, LayoutElement -> SetDirty), and a dirty element
// sends its whole layout root through LayoutRebuilder (GetComponents for every child and property) and its canvas
// through batching again. Two of the game's do it while hidden by their own CanvasGroup at alpha 0, all the time:
//   - every weapon's and character's hint bubble (PlayerHint: "BubbleHint", hidden by SetVisible(false) with its
//     CanvasGroup's alpha; its Idle clip pulses the bubble's and icon's colours);
//   - each cinematic dialog's skip arrow ("SkipArrow", hidden by its CanvasGroup until a line waits for a press; its
//     DialogArrow clip bobs it), which rebuilds the whole dialog's layout (CinematicText/Layout) every frame.
// In Level 2-1 that is two layout roots and two graphics rebuilt in 100% of frames (MRB_SCRIPT_UI, PC copy); the
// console measured 6 ms of uGUI rebuild there that only switching every layout group off removed (docs/perf.md).
// PerfUi's "hidden" mode pauses UI Animators under an ancestor at alpha 0 but not those whose own CanvasGroup is
// at 0, since such an Animator could be what fades itself in. This switch takes that case, for the controllers in
// Loops only: those with one state, one looping clip and no parameters, whose clip animates no CanvasGroup alpha
// and no active or enabled state (work/script/scratch/ctrl.py over the game's AnimatorControllers). Nothing can
// ask such a controller for anything but its loop, so pausing it while hidden and starting it again when it shows
// (Unity 5.3 may restart the loop from its beginning) changes nothing on screen. Multi-state UI controllers that
// scripts drive with Play or SetTrigger (Achievement, Chapter, the score's) are never touched.
//   -mrb-script-ui-hidden on|game   on: the PS Vita's default
namespace MrbCompat
{
    public class PerfScriptUi : MonoBehaviour
    {
        // One state, one looping clip, no parameters, no visibility curves, plus FadeInOut's Chapter/Survival
        // overlays which FadeInOut hides via their own CanvasGroup (alpha 0) and wakes via GetComponent<Animator>().Play().
        static readonly HashSet<string> Loops = new HashSet<string>
        {
            "ArrowDown", "ArrowUp", "BubbleHint", "Chapter", "DialogArrow", "Loading", "Loading_0",
            "PlayerArrowLeft", "PlayerArrowRight", "Survival",
        };

        internal static bool On;
        static PerfScriptUi instance;

        sealed class Entry
        {
            public Animator Animator;
            public CanvasGroup Group;
            public Canvas Canvas;  // a Canvas of its own this switched off while hidden
            public bool Paused;
        }

        readonly List<Entry> entries = new List<Entry>();
        readonly Dictionary<int, Entry> byAnimator = new Dictionary<int, Entry>();
        readonly HashSet<int> known = new HashSet<int>(), named = new HashSet<int>();
        float nextScan, nextLog;
        int scene = -1, pausedNow = -1;

        internal static void Wake(Animator a)
        {
            if (instance == null || (object)a == null) return;
            Entry e;
            if (!instance.byAnimator.TryGetValue(a.GetInstanceID(), out e) || !e.Paused) return;
            Resume(e);
            if (a.isActiveAndEnabled) a.Update(0f);
        }

        internal static void Set(bool on)
        {
            On = on;
            if (on && instance == null)
            {
                var host = new GameObject("MrbPerfScriptUi");
                host.hideFlags = HideFlags.HideAndDontSave;
                DontDestroyOnLoad(host);
                instance = host.AddComponent<PerfScriptUi>();
            }
            if (!on && instance != null) instance.ResumeAll();
        }

        void ResumeAll()
        {
            foreach (Entry e in entries)
                if (e.Paused) Resume(e);
            entries.Clear();
            byAnimator.Clear();
            known.Clear();
            nextScan = 0f;
        }

        // After the game's Updates and coroutines, which set the alpha; the Animators have already been applied
        // this frame, so a paused one holds this frame's pose.
        static readonly int costLateUpdate = PerfCost.Id("PerfScriptUi.LateUpdate");

        void LateUpdate()
        {
            long costStart = PerfCost.Start();
            try { LateUpdateTimed(); }
            finally { PerfCost.Stop(costLateUpdate, costStart); }
        }

        void LateUpdateTimed()
        {
            if (!On) return;
            Scene active = SceneManager.GetActiveScene();
            if (active.buildIndex != scene)
            {
                scene = active.buildIndex;
                ResumeAll();  // objects kept across the load (DontDestroyOnLoad) go on as before
                named.Clear();
            }
            if (scene == 0) return;  // the Menu: PerfMenu's
            if (Time.unscaledTime >= nextScan)
            {
                nextScan = Time.unscaledTime + 2f;
                Scan();
            }
            int paused = 0;
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                Entry e = entries[i];
                if (e.Animator == null || e.Group == null)
                {
                    entries.RemoveAt(i);
                    continue;
                }
                bool hidden = e.Group.alpha <= 0f && e.Animator.gameObject.activeInHierarchy;
                if (hidden && !e.Paused)
                {
                    if (!e.Animator.enabled) continue;  // the game's or PerfUi's
                    e.Animator.keepAnimatorControllerStateOnDisable = true;
                    e.Animator.enabled = false;
                    e.Paused = true;
                    if (named.Add(e.Animator.GetInstanceID()) && named.Count <= 40)
                        Debug.Log("MRB_SCRIPT ui-hidden pauses " + Path(e.Animator.transform) + " (" + e.Animator.runtimeAnimatorController.name + ")");
                    // A Canvas on the hidden object itself draws only what the group hides (unless a group below
                    // ignores its parents): off, it isn't batched either.
                    Canvas canvas = e.Group.GetComponent<Canvas>();
                    if (canvas != null && canvas.enabled && !IgnoresParents(e.Group))
                    {
                        canvas.enabled = false;
                        e.Canvas = canvas;
                    }
                }
                else if (!hidden && e.Paused)
                    Resume(e);
                if (e.Paused) paused++;
            }
            if (paused != pausedNow && Time.unscaledTime >= nextLog)
            {
                pausedNow = paused;
                nextLog = Time.unscaledTime + 10f;
                Debug.Log("MRB_SCRIPT ui-hidden " + active.name + ": " + entries.Count + " UI animators with their own CanvasGroup, " + paused + " paused while at alpha 0");
            }
        }

        static void Resume(Entry e)
        {
            e.Paused = false;
            if (e.Animator != null && !e.Animator.enabled) e.Animator.enabled = true;
            if (e.Canvas != null && !e.Canvas.enabled) e.Canvas.enabled = true;
            e.Canvas = null;
        }

        static string Path(Transform t)
        {
            string path = t.name;
            for (int i = 0; i < 3 && t.parent != null; i++)
            {
                t = t.parent;
                path = t.name + "/" + path;
            }
            return path;
        }

        static bool IgnoresParents(CanvasGroup group)
        {
            foreach (CanvasGroup child in group.GetComponentsInChildren<CanvasGroup>(true))
                if (child != group && child.ignoreParentGroups) return true;
            return false;
        }

        // -mrb-scans cached: the CanvasGroups from a registry (PerfSpawn.cs), not FindObjectsOfType every 2 s.
        static PerfFind groupFind;
        readonly List<CanvasGroup> groups = new List<CanvasGroup>();

        // UI Animators sharing their GameObject with a CanvasGroup.
        void Scan()
        {
            long scan = PerfCost.Start();
            groups.Clear();
            if (PerfFind.Enabled)
            {
                // the registry holds inactive ones too; FindObjectsOfType gave only those on active GameObjects
                List<Component> all = (groupFind ?? (groupFind = new PerfFind(typeof(CanvasGroup)))).All();
                for (int i = 0; i < all.Count; i++)
                {
                    CanvasGroup g = all[i] as CanvasGroup;
                    if (g != null && g.gameObject.activeInHierarchy) groups.Add(g);
                }
            }
            else groups.AddRange(FindObjectsOfType<CanvasGroup>());
            PerfCost.Stop("scan CanvasGroup (PerfScriptUi)", scan);
            foreach (CanvasGroup group in groups)
            {
                if (known.Contains(group.GetInstanceID())) continue;
                known.Add(group.GetInstanceID());
                Animator animator = group.GetComponent<Animator>();
                if (animator == null || !(group.transform is RectTransform)) continue;
                RuntimeAnimatorController controller = animator.runtimeAnimatorController;
                if (controller == null || controller is AnimatorOverrideController || !Loops.Contains(controller.name)) continue;
                var entry = new Entry { Animator = animator, Group = group };
                entries.Add(entry);
                byAnimator[animator.GetInstanceID()] = entry;
            }
        }
    }
}
