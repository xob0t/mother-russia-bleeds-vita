using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

// The main menu's frame (docs/perf.md). The Menu scene keeps about 60 UI Animators playing (the arrows of every
// sub-menu, the level images, the player slots) whether their panel shows or not, and each animated UI element
// rebuilds its canvas: the menu ran at 27 fps on the console, 10 ms of Animators and 19 ms before rendering.
//   -mrb-menu-anim game|hidden|off
//        hidden (the PS Vita's default): every 0.2 s, an Animator on a UI element is paused (disabled) while a
//               CanvasGroup above it (not its own) is at alpha 0, or its rect lies wholly off the screen. The
//               Animators of the menu's own root and panels move panels in and out, so only Animators without
//               Animators below them are paused.
//        off    every UI Animator in the Menu scene off (to measure; breaks the menu's transitions)
//        game   as the game has it
// A paused Animator keeps its state (on the console every resume found the state and time it was paused in), but
// the game's Play and SetTrigger on it while it is disabled are lost. That hid the level select's arrows: an arrow
// at the end of its Disappear is off screen, so it stayed paused, and the game's Play("Idle") at the end of each
// level change never reached it. So the game's code, which reaches every Animator through GetComponent<Animator>()
// (and GetComponentInChildren/InParent), goes through PerfMenu.Wake (the rewriter's PerfPasses.cs
// HookMenuAnimators): a paused Animator resumes before the game's call, and none the game called is paused for
// Hold seconds, so what the call started (a trigger, a Play) plays out.
// MRB_MENU_ANIM lines say how many are paused.
namespace MrbCompat
{
    public class PerfMenu : MonoBehaviour
    {
        const float Hold = 1f;

        static string mode;
        static PerfMenu instance;
        readonly List<Animator> animators = new List<Animator>();
        readonly HashSet<Animator> paused = new HashSet<Animator>();
        readonly Dictionary<Animator, float> held = new Dictionary<Animator, float>();
        readonly Vector3[] corners = new Vector3[4];
        float next;
        int lastPaused = -1;
        string scene;
        bool inMenu;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            mode = Platform.Value("-mrb-menu-anim") ?? (Platform.Vita ? "hidden" : "game");
            if (mode == "game") return;
            var host = new GameObject("MrbPerfMenu");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            instance = host.AddComponent<PerfMenu>();
        }

        // The game's GetComponent<Animator>() and the like, in the Menu scene.
        public static Animator Wake(Animator a)
        {
            if (instance == null || !instance.inMenu || (object)a == null) return a;
            instance.held[a] = Time.unscaledTime + Hold;
            if (instance.paused.Contains(a)) instance.Resume(a);
            return a;
        }

        // Update(0) at once, so the game's calls that follow in this frame act on a running Animator.
        void Resume(Animator a)
        {
            paused.Remove(a);
            a.enabled = true;
            a.Update(0f);
        }

        static readonly int costUpdate = PerfCost.Id("PerfMenu.Update");

        void Update()
        {
            long costStart = PerfCost.Start();
            try { UpdateTimed(); }
            finally { PerfCost.Stop(costUpdate, costStart); }
        }

        void UpdateTimed()
        {
            string now = SceneManager.GetActiveScene().name;
            if (now != scene)
            {
                scene = now;
                animators.Clear();
                paused.Clear();
                held.Clear();
                lastPaused = -1;
                inMenu = scene == "Menu";
                if (inMenu)
                    foreach (Animator a in FindObjectsOfType<Animator>())
                        if (a.transform is RectTransform && a.GetComponentsInChildren<Animator>(true).Length == 1) animators.Add(a);
            }
            if (!inMenu || Time.unscaledTime < next) return;
            next = Time.unscaledTime + 0.2f;
            foreach (Animator a in animators)
            {
                if (a == null) continue;
                bool hide = mode == "off" || Hidden(a.transform as RectTransform);
                if (hide == paused.Contains(a)) continue;
                if (!hide)
                {
                    Resume(a);
                    continue;
                }
                float until;
                if (held.TryGetValue(a, out until))
                {
                    if (Time.unscaledTime < until) continue;
                    held.Remove(a);
                }
                if (!a.isActiveAndEnabled) continue;  // off by the game's own doing
                paused.Add(a);
                a.enabled = false;
            }
            if (paused.Count != lastPaused)
            {
                lastPaused = paused.Count;
                Debug.Log("MRB_MENU_ANIM " + mode + ": " + paused.Count + " of " + animators.Count + " leaf UI animators paused");
            }
        }

        bool Hidden(RectTransform rect)
        {
            for (Transform t = rect.parent; t != null; t = t.parent)
            {
                CanvasGroup group = t.GetComponent<CanvasGroup>();
                if (group != null && group.alpha <= 0f) return true;
            }
            Canvas canvas = rect.GetComponentInParent<Canvas>();
            if (canvas == null) return false;
            Camera camera = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
            rect.GetWorldCorners(corners);
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < 4; i++)
            {
                Vector3 p = RectTransformUtility.WorldToScreenPoint(camera, corners[i]);
                minX = Mathf.Min(minX, p.x);
                maxX = Mathf.Max(maxX, p.x);
                minY = Mathf.Min(minY, p.y);
                maxY = Mathf.Max(maxY, p.y);
            }
            return maxX < 0f || maxY < 0f || minX > Screen.width || minY > Screen.height;
        }
    }
}
