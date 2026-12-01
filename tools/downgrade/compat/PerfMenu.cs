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
        static bool pauseRoot;
        static PerfMenu instance;
        readonly List<Animator> animators = new List<Animator>();
        readonly List<Animator> panelAnimators = new List<Animator>();
        Animator rootAnimator;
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
            pauseRoot = (Platform.Value("-mrb-menu-anim-root") ?? "on") != "off";
            if (mode == "game") return;
            var host = new GameObject("MrbPerfMenu");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            instance = host.AddComponent<PerfMenu>();
        }

        // The game's GetComponent<Animator>() and Menu.animator writes.
        public static Animator Wake(Animator a)
        {
            if ((object)a == null) return a;
            if (instance == null || !instance.inMenu)
            {
                PerfScriptUi.Wake(a);
                PerfUi.Wake(a);
                return a;
            }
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

        void Pause(Animator a)
        {
            a.keepAnimatorControllerStateOnDisable = true;
            paused.Add(a);
            a.enabled = false;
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
                panelAnimators.Clear();
                rootAnimator = null;
                paused.Clear();
                held.Clear();
                lastPaused = -1;
                inMenu = scene == "Menu";
                if (inMenu)
                    foreach (Animator a in FindObjectsOfType<Animator>())
                    {
                        if (!(a.transform is RectTransform))
                        {
                            if (a.gameObject.name == "Menu") rootAnimator = a;
                        }
                        else if (a.GetComponentsInChildren<Animator>(true).Length == 1)
                            animators.Add(a);
                        else
                            panelAnimators.Add(a);
                    }
            }
            if (!inMenu || Time.unscaledTime < next) return;
            next = Time.unscaledTime + 0.2f;
            foreach (Animator a in animators)
                Check(a, mode == "off" || Hidden(a.transform as RectTransform));
            foreach (Animator a in panelAnimators)
                Check(a, mode == "off" || AncestorAlphaZero(a.transform as RectTransform));
            if (pauseRoot && rootAnimator != null)
                Check(rootAnimator, mode == "off" || RootIdle(rootAnimator));
            if (paused.Count != lastPaused)
            {
                lastPaused = paused.Count;
                Debug.Log("MRB_MENU_ANIM " + mode + ": " + paused.Count + " of " +
                          (animators.Count + panelAnimators.Count + (rootAnimator != null ? 1 : 0)) +
                          " menu animators paused (root=" + (rootAnimator != null && paused.Contains(rootAnimator)) + ")");
            }
        }

        void Check(Animator a, bool hide)
        {
            if (a == null) return;
            if (hide == paused.Contains(a)) return;
            if (!hide)
            {
                Resume(a);
                return;
            }
            float until;
            if (held.TryGetValue(a, out until))
            {
                if (Time.unscaledTime < until) return;
                held.Remove(a);
            }
            if (!a.isActiveAndEnabled) return;  // off by the game's own doing
            Pause(a);
        }

        // In Unity 2018.2, Menu's root Animator (164 animated UI bindings across all sub-panels with
        // WriteDefaultValues=1) takes ~8.4 ms/frame in DirectorUpdateAnimationEnd and forces ~14 ms/frame
        // of PlayerUpdateCanvases rebuilds even when sitting in a finished/idle state. Pause it while
        // settled; PerfMenu.Wake resumes it immediately before any Menu.animator SetTrigger/Play.
        bool RootIdle(Animator a)
        {
            if (paused.Contains(a)) return true;
            if (!a.isActiveAndEnabled || !a.isInitialized || a.IsInTransition(0)) return false;
            AnimatorStateInfo st = a.GetCurrentAnimatorStateInfo(0);
            return !st.loop && (st.normalizedTime >= 1f || st.length <= 0.001f);
        }

        static bool AncestorAlphaZero(RectTransform rect)
        {
            if (rect == null) return false;
            for (Transform t = rect.parent; t != null; t = t.parent)
            {
                CanvasGroup group = t.GetComponent<CanvasGroup>();
                if (group != null && group.alpha <= 0f) return true;
            }
            return false;
        }

        bool Hidden(RectTransform rect)
        {
            if (AncestorAlphaZero(rect)) return true;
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
