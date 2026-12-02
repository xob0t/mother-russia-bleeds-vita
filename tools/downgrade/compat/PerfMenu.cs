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
        const float Hold = 0.6f;

        static string mode;
        static bool pauseRoot;
        static bool isolateCanvases;
        static bool disablePixelPerfect;
        static PerfMenu instance;
        readonly List<Animator> animators = new List<Animator>();
        readonly List<Animator> panelAnimators = new List<Animator>();
        Animator rootAnimator;
        readonly HashSet<Animator> paused = new HashSet<Animator>();
        readonly HashSet<Animator> pausedSettled = new HashSet<Animator>();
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
            isolateCanvases = (Platform.Value("-mrb-menu-canvas") ?? (Platform.Vita ? "on" : "off")) != "off";
            disablePixelPerfect = (Platform.Value("-mrb-menu-pp") ?? (Platform.Vita ? "off" : "game")) == "off";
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
            instance.pausedSettled.Remove(a);
            if (instance.paused.Contains(a)) instance.Resume(a);
            return a;
        }

        // Called right before Menu.Update's ExecuteEvents.Execute(submit/cancel) so serialized UnityEvent
        // Animator.SetTrigger calls on Menu's root Animator never hit a disabled Animator.
        public static void WakeRoot()
        {
            if (instance == null || !instance.inMenu || instance.rootAnimator == null) return;
            Wake(instance.rootAnimator);
        }

        // Update(0) at once, so the game's calls that follow in this frame act on a running Animator.
        void Resume(Animator a)
        {
            paused.Remove(a);
            pausedSettled.Remove(a);
            a.enabled = true;
            a.Update(0f);
        }

        void Pause(Animator a, bool settled)
        {
            a.keepAnimatorControllerStateOnDisable = true;
            paused.Add(a);
            if (settled) pausedSettled.Add(a);
            a.enabled = false;
        }

        static readonly int costUpdate = PerfCost.Id("PerfMenu.Update");

        void Update()
        {
            long costStart = PerfCost.Start();
            try { UpdateTimed(); }
            finally { PerfCost.Stop(costUpdate, costStart); }
        }

        int sceneHandle;

        void UpdateTimed()
        {
            Scene active = SceneManager.GetActiveScene();
            int handle = active.GetHashCode();
            if (handle != sceneHandle)
            {
                sceneHandle = handle;
                string now = active.name;
                scene = now;
                animators.Clear();
                panelAnimators.Clear();
                rootAnimator = null;
                paused.Clear();
                pausedSettled.Clear();
                held.Clear();
                lastPaused = -1;
                inMenu = scene == "Menu";
                if (inMenu)
                {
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
                    if (isolateCanvases)
                    {
                        int isolated = 0;
                        for (int i = 0; i < animators.Count; i++)
                        {
                            Animator a = animators[i];
                            string n = a.gameObject.name;
                            if (n.IndexOf("Arrow") < 0 && n.IndexOf("LevelImage") < 0) continue;
                            if (a.GetComponent<Canvas>() != null) continue;
                            if (a.GetComponentInParent<UnityEngine.UI.Mask>() != null) continue;
                            if (a.GetComponentInParent<UnityEngine.UI.RectMask2D>() != null) continue;
                            a.gameObject.AddComponent<Canvas>();
                            isolated++;
                        }
                        if (isolated > 0)
                            Debug.Log("MRB_MENU_CANVAS isolated " + isolated + " animated menu elements");
                    }
                    if (disablePixelPerfect)
                    {
                        int cleared = 0;
                        foreach (Canvas c in FindObjectsOfType<Canvas>())
                        {
                            if (c.pixelPerfect)
                            {
                                c.pixelPerfect = false;
                                cleared++;
                            }
                        }
                        if (cleared > 0)
                            Debug.Log("MRB_MENU_CANVAS pixelPerfect=false on " + cleared + " canvases");
                    }
                }
            }
            if (!inMenu || Time.unscaledTime < next) return;
            next = Time.unscaledTime + 0.2f;
            foreach (Animator a in animators)
            {
                bool hidden = mode == "off" || Hidden(a.transform as RectTransform);
                bool settled = !hidden && pauseRoot && IsSettled(a);
                Check(a, hidden || settled, settled);
            }
            foreach (Animator a in panelAnimators)
            {
                bool hidden = mode == "off" || AncestorAlphaZero(a.transform as RectTransform);
                bool settled = !hidden && pauseRoot && IsSettled(a);
                Check(a, hidden || settled, settled);
            }
            if (pauseRoot && rootAnimator != null)
            {
                bool settled = mode == "off" || IsSettled(rootAnimator);
                Check(rootAnimator, settled, settled);
            }
            if (paused.Count != lastPaused)
            {
                lastPaused = paused.Count;
                Debug.Log("MRB_MENU_ANIM " + mode + ": " + paused.Count + " of " +
                          (animators.Count + panelAnimators.Count + (rootAnimator != null ? 1 : 0)) +
                          " menu animators paused (settled=" + pausedSettled.Count +
                          " root=" + (rootAnimator != null && paused.Contains(rootAnimator)) + ")");
            }
        }

        void Check(Animator a, bool hide, bool settled)
        {
            if (a == null) return;
            if (hide == paused.Contains(a))
            {
                if (hide && settled) pausedSettled.Add(a);
                return;
            }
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
            Pause(a, settled);
        }

        // In Unity 2018.2, Menu's root Animator (164 animated UI bindings across all sub-panels with
        // WriteDefaultValues=1) and settled MenuLevel/MenuMode Animators (21+ cards sitting in 0-length
        // Hidden/Idle states) burn DirectorUpdateAnimationEnd and force PlayerEmitCanvasGeometry /
        // PlayerUpdateCanvases rebuilds every frame. Pause them while settled; PerfMenu.Wake and
        // PerfMenu.WakeRoot resume them immediately before any script or UnityEvent trigger.
        bool IsSettled(Animator a)
        {
            if (pausedSettled.Contains(a)) return true;
            if (paused.Contains(a)) return false;  // paused as hidden: let it resume when shown to check live state
            if (!a.isActiveAndEnabled || !a.isInitialized || a.IsInTransition(0)) return false;
            AnimatorStateInfo st = a.GetCurrentAnimatorStateInfo(0);
            return st.length <= 0.001f || (!st.loop && st.normalizedTime >= 1f);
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
