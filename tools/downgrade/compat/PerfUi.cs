using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;

// The HUD's Animators (docs/perf.md). uGUI rebuilds a Graphic in each frame an Animator applies to it
// (Graphic.OnDidApplyAnimationProperties -> SetAllDirty), and a dirty Graphic makes its whole canvas batch again.
// The HUD (PlayerUI: 116 objects, 17 Animators: each player slot's background, avatar, life gauge, syringe and
// score) and the characters' hint bubbles animate all the time, so in a level uGUI rebuilt for 25 ms and batched for
// 7.5 ms of every frame on the console (Level 4-3, ARM 444: MRB_CANVAS). Outside the Menu scene (PerfMenu.cs has
// the menu), every 0.25 s each Animator on a UI element is looked at:
//   -mrb-ui-anim <modes>|game   comma-separated, the PS Vita's default hidden,nest,overlay
//        hidden  pause it while a CanvasGroup above it is at alpha 0 (an Animator never animates its ancestors, so
//                it can't be what shows it again); it goes on where it was when it shows again
//        nest    give the animated object a Canvas of its own (sorting as its parent's), so its rebuild re-batches
//                only itself and not the whole HUD
//        rate<n> step the UI Animators every n frames (Animator.Update with n frames' time): their animation
//                steps at 60/n Hz, and their rebuilds happen in one frame of n
//        off     every UI Animator off outside the menu (to measure; freezes the HUD's animations)
//        layout-off   every LayoutGroup and ContentSizeFitter off outside the menu (to measure: layouts freeze);
//                     layout-off=<a+b> only those with an object named with one of these words in their path
//        layout<n>    them on for one frame in n (layout changes show up to n frames late)
//        overlay      the HUD's camera-space root canvases drawn as Screen Space - Overlay (see Overlays);
//                     overlay=<a+b> other canvases by name
// The flag in ux0:data/MRB/perf.txt (read every 2 s) switches the modes live; there "game" turns them all off.
// MRB_UI lines say what was done.
namespace MrbCompat
{
    public class PerfUi : MonoBehaviour
    {
        static bool hidden, idle, nest, off, layoutOff, overlay, disablePixelPerfect, traceRebuilds;
        static int rate = 1, layoutRate = 1;
        static readonly string[] Zeros = { "", "0", "00", "000", "0000", "00000", "000000", "0000000", "00000000" };
        static string[] layoutNames;  // layout-off=<a+b>: only layout components whose path contains one of these
        static PerfUi instance;
        const float IdleHold = 0.5f;
        static readonly HashSet<string> IdleControllers = new HashSet<string>
        {
            "LifeGauge", "Syringue", "BloodMark", "Score", "Achievement", "Avatar",
        };
        readonly List<Behaviour> layouts = new List<Behaviour>();
        readonly HashSet<int> layoutsStopped = new HashSet<int>();
        float nextLayoutScan;
        readonly List<Animator> animators = new List<Animator>();
        readonly HashSet<int> nested = new HashSet<int>(), hiddenNow = new HashSet<int>(), stoppedByUs = new HashSet<int>();
        readonly HashSet<int> idlePaused = new HashSet<int>();
        readonly Dictionary<int, int> idleSettled = new Dictionary<int, int>();
        readonly Dictionary<int, float> idleHeld = new Dictionary<int, float>();
        readonly Dictionary<long, bool> lastBools = new Dictionary<long, bool>();
        readonly Dictionary<int, Vector2> lastLife = new Dictionary<int, Vector2>();
        readonly List<Canvas> cinematicCanvases = new List<Canvas>();
        readonly HashSet<int> cinematicSeen = new HashSet<int>();

        // ScoreReal's Animator only animates Text.m_Color across 8 states (Combo, Hurry, Bonus, RewardScore,
        // RewardCount, RewardName, Idle, Dead). On Vita 2018.2, Animator applying m_Color calls
        // Text.OnDidApplyAnimationProperties -> SetAllDirty -> LayoutRebuilder + 68pt font mesh rebuild +
        // render-thread flush = 6.0-8.4 ms/frame during combat. Driving CanvasRenderer.SetColor directly with
        // Text.color = Color.white reproduces the exact colors/blinks at ~0.002 ms/frame with zero rebuilds.
        sealed class ScoreDriver
        {
            public Animator Anim;
            public UnityEngine.UI.Text Text;
            public CanvasRenderer Renderer;
            public string State = "Idle";
            public bool Hurry, Dead;
            public float StateTime;
            public Color LastColor;
        }
        readonly Dictionary<int, ScoreDriver> scoreDrivers = new Dictionary<int, ScoreDriver>();
        readonly List<ScoreDriver> scoreDriverList = new List<ScoreDriver>();
        static readonly Color ScoreOrange = new Color(0.9372549f, 0.53333336f, 0f, 1f);
        static readonly Color ScoreCombo = new Color(1f, 0.3f, 0.3f, 1f);
        static readonly Color ScoreBonus = new Color(0.6f, 0.8f, 1f, 1f);
        static readonly Color ScoreDead = new Color(0.36078432f, 0.36078432f, 0.36078432f, 1f);

        // PlayerUI/Background's BloodMark Animator only has two states (Idle = static dark red, Berserk = 0.333 s
        // ping-pong linear color pulse to bright red, both using the same sprite). Animating Image.m_Color via
        // Animator triggers SetAllDirty -> PlayerUpdateCanvases every frame (~1.0-1.3 ms/frame during Berserk).
        // Driving CanvasRenderer.SetColor directly reproduces the exact color pulse with zero Canvas rebuilds.
        sealed class BloodMarkDriver
        {
            public Animator Anim;
            public UnityEngine.UI.Image Image;
            public CanvasRenderer Renderer;
            public bool Berserk;
            public float PhaseTime;
            public Color LastColor;
        }
        readonly Dictionary<int, BloodMarkDriver> bloodDrivers = new Dictionary<int, BloodMarkDriver>();
        readonly List<BloodMarkDriver> bloodDriverList = new List<BloodMarkDriver>();
        static readonly Color BloodIdle = new Color(0.2647059f, 0.048659172f, 0.048659172f, 1f);
        static readonly Color BloodBright = new Color(1f, 0f, 0f, 1f);

        // CinematicText/Layout/Panel/SkipArrow's DialogArrow Animator loops m_AnchoredPosition.y (10..26, 1 s) and
        // m_AnchoredPosition.x (-26). Because SkipArrow also carries a LayoutElement (ignoreLayout=1) inside 4 nested
        // LayoutGroups, Animator invokes LayoutElement.OnDidApplyAnimationProperties -> LayoutRebuilder every frame
        // (~7.5-8.3 ms/frame in PlayerUpdateCanvases while a dialog is open). Driving anchoredPosition directly keeps
        // the exact bobbing animation with zero LayoutRebuilder rebuilds.
        sealed class DialogArrowDriver
        {
            public int Id;
            public Animator Anim;
            public RectTransform Rect;
            public CanvasGroup Group;
            public float Phase;
        }
        readonly Dictionary<int, DialogArrowDriver> dialogArrowDrivers = new Dictionary<int, DialogArrowDriver>();
        readonly List<DialogArrowDriver> dialogArrowList = new List<DialogArrowDriver>();
        static bool scoreDirect;
        int lastSceneHandle;
        string lastScene = "";
        float sceneAt;
        readonly HashSet<int> nonUiAnimators = new HashSet<int>();
        float next;
        string lastLine;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            string value = Platform.Value("-mrb-ui-anim") ?? (Platform.Vita ? "hidden,idle,nest,overlay" : "game");
            disablePixelPerfect = (Platform.Value("-mrb-ui-pp") ?? (Platform.Vita ? "off" : "game")) == "off";
            scoreDirect = (Platform.Value("-mrb-score-anim") ?? (Platform.Vita ? "direct" : "game")) == "direct";
            traceRebuilds = Array.IndexOf(Platform.Args, "-mrb-phases") >= 0;
            if (value == "game" && !Platform.Vita) return;
            Parse(value);
            var host = new GameObject("MrbPerfUi");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            instance = host.AddComponent<PerfUi>();
            Debug.Log("MRB_UI anim modes: " + value);
        }

        public static Animator Wake(Animator a)
        {
            if (instance == null || (object)a == null) return a;
            int id = a.GetInstanceID();
            if (instance.scoreDrivers.ContainsKey(id) || instance.bloodDrivers.ContainsKey(id) || instance.dialogArrowDrivers.ContainsKey(id)) return a;
            instance.idleHeld[id] = Time.unscaledTime + IdleHold;
            instance.idleSettled.Remove(id);
            if (instance.idlePaused.Remove(id))
            {
                instance.stoppedByUs.Remove(id);
                if (!a.enabled)
                {
                    a.enabled = true;
                    if (a.isActiveAndEnabled) a.Update(0f);
                }
            }
            return a;
        }

        public static bool SkipRefresh(Component gui, float life, float maxLife, Animator lifeGauge, Animator avatar)
        {
            if (!idle || instance == null || (object)gui == null) return false;
            int gid = gui.GetInstanceID();
            bool paused = (object)lifeGauge != null && instance.idlePaused.Contains(lifeGauge.GetInstanceID());
            if ((object)lifeGauge != null && !lifeGauge.isActiveAndEnabled && !paused) return false;
            Vector2 prev;
            if (instance.lastLife.TryGetValue(gid, out prev) && prev.x == life && prev.y == maxLife)
                return paused;
            instance.lastLife[gid] = new Vector2(life, maxLife);
            if (paused) Wake(lifeGauge);
            // Wake/hold avatar_animator on HP change so PlayerGUI.Refresh's SetLayerWeight (hurt portrait
            // threshold) is evaluated by Unity rather than dropped on a disabled Animator.
            if ((object)avatar != null) Wake(avatar);
            return false;
        }

        static ScoreDriver TakeOverScore(Animator a)
        {
            if (!scoreDirect || instance == null || (object)a == null) return null;
            int id = a.GetInstanceID();
            ScoreDriver d;
            if (instance.scoreDrivers.TryGetValue(id, out d)) return d;
            RuntimeAnimatorController ctrl = a.runtimeAnimatorController;
            if (ctrl == null || ctrl.name != "Score") return null;
            var text = a.GetComponent<UnityEngine.UI.Text>();
            var cr = a.GetComponent<CanvasRenderer>();
            if (text == null || cr == null) return null;
            d = new ScoreDriver { Anim = a, Text = text, Renderer = cr, State = "Idle", LastColor = new Color(-1f, -1f, -1f, -1f) };
            instance.scoreDrivers[id] = d;
            instance.scoreDriverList.Add(d);
            if (a.enabled)
            {
                a.keepAnimatorControllerStateOnDisable = true;
                a.enabled = false;
                instance.stoppedByUs.Add(id);
            }
            text.color = Color.white;
            ApplyScoreColor(d, ScoreOrange);
            return d;
        }

        public static bool IsActiveOrDriven(Behaviour b)
        {
            if ((object)b == null || b == null) return false;
            if (instance != null && instance.bloodDrivers.ContainsKey(b.GetInstanceID()))
                return b.gameObject.activeInHierarchy;
            return b.isActiveAndEnabled;
        }

        static BloodMarkDriver TakeOverBloodMark(Animator a)
        {
            if (!scoreDirect || instance == null || (object)a == null) return null;
            int id = a.GetInstanceID();
            BloodMarkDriver d;
            if (instance.bloodDrivers.TryGetValue(id, out d)) return d;
            RuntimeAnimatorController ctrl = a.runtimeAnimatorController;
            if (ctrl == null || ctrl.name != "BloodMark") return null;
            var img = a.GetComponent<UnityEngine.UI.Image>();
            var cr = a.GetComponent<CanvasRenderer>();
            if (img == null || cr == null) return null;
            d = new BloodMarkDriver { Anim = a, Image = img, Renderer = cr, LastColor = new Color(-1f, -1f, -1f, -1f) };
            instance.bloodDrivers[id] = d;
            instance.bloodDriverList.Add(d);
            if (a.enabled)
            {
                a.keepAnimatorControllerStateOnDisable = true;
                a.enabled = false;
                instance.stoppedByUs.Add(id);
            }
            img.color = Color.white;
            ApplyBloodColor(d, BloodIdle);
            return d;
        }

        static void ApplyBloodColor(BloodMarkDriver d, Color c)
        {
            if (d.Renderer == null) return;
            if (c.r == d.LastColor.r && c.g == d.LastColor.g && c.b == d.LastColor.b && c.a == d.LastColor.a) return;
            d.LastColor = c;
            d.Renderer.SetColor(c);
        }

        void UpdateBloodDrivers()
        {
            float dt = Time.deltaTime;
            for (int i = bloodDriverList.Count - 1; i >= 0; i--)
            {
                BloodMarkDriver d = bloodDriverList[i];
                if (d.Anim == null || d.Renderer == null)
                {
                    bloodDriverList.RemoveAt(i);
                    continue;
                }
                if (d.Berserk)
                {
                    d.PhaseTime += dt;
                    float p = Mathf.PingPong(d.PhaseTime * 6f, 1f);
                    // Exact Berserk.anim cubic Hermite curve (slope dy/T at 0, flat 0 at peak 1/6 s).
                    float s = p + p * p - p * p * p;
                    ApplyBloodColor(d, Color.Lerp(BloodIdle, BloodBright, s));
                }
            }
        }

        static DialogArrowDriver TakeOverDialogArrow(Animator a)
        {
            if (!idle || instance == null || (object)a == null) return null;
            int id = a.GetInstanceID();
            DialogArrowDriver d;
            if (instance.dialogArrowDrivers.TryGetValue(id, out d)) return d;
            RuntimeAnimatorController ctrl = a.runtimeAnimatorController;
            if (ctrl == null || ctrl.name != "DialogArrow") return null;
            RectTransform rt = a.transform as RectTransform;
            if (rt == null) return null;
            d = new DialogArrowDriver { Id = id, Anim = a, Rect = rt, Group = a.GetComponent<CanvasGroup>() };
            instance.dialogArrowDrivers[id] = d;
            instance.dialogArrowList.Add(d);
            if (a.enabled)
            {
                a.enabled = false;
                instance.stoppedByUs.Add(id);
            }
            return d;
        }

        void UpdateDialogArrowDrivers()
        {
            if (!idle)
            {
                for (int i = dialogArrowList.Count - 1; i >= 0; i--)
                {
                    DialogArrowDriver d = dialogArrowList[i];
                    if (d.Anim != null && stoppedByUs.Remove(d.Id)) d.Anim.enabled = true;
                }
                dialogArrowList.Clear();
                dialogArrowDrivers.Clear();
                return;
            }
            float dt = Time.deltaTime;
            for (int i = dialogArrowList.Count - 1; i >= 0; i--)
            {
                DialogArrowDriver d = dialogArrowList[i];
                if (d.Anim == null || d.Rect == null)
                {
                    dialogArrowDrivers.Remove(d.Id);
                    dialogArrowList.RemoveAt(i);
                    continue;
                }
                if (d.Anim.enabled) d.Anim.enabled = false;
                if (!d.Rect.gameObject.activeInHierarchy) continue;
                if (d.Group != null && d.Group.alpha <= 0f) continue;
                if (dt <= 0f) continue;
                d.Phase += dt;
                if (d.Phase >= 1f) d.Phase -= Mathf.Floor(d.Phase);
                // Sine approximation of Idle_58.anim (Hermite curve with x=-26, extrema y=10..26, 1 s period).
                d.Rect.anchoredPosition = new Vector2(-26f, 18f - 8f * Mathf.Sin(d.Phase * 6.2831853f));
            }
        }

        // CinematicDialog.Update writes Layout.anchoredPosition every frame even when the speaker hasn't moved,
        // dirtying the dialog RectTransform and its 4 nested LayoutGroups. Skip no-op writes (< 0.1 canvas units).
        public static void SetDialogPosition(RectTransform rt, Vector2 pos)
        {
            if (rt == null) return;
            Vector2 cur = rt.anchoredPosition;
            float dx = cur.x - pos.x, dy = cur.y - pos.y;
            if (dx * dx + dy * dy < 0.01f) return;
            rt.anchoredPosition = pos;
        }

        // Called from CinematicDialog.Awake and CheckSkipCanvas so newly activated dialogs (including chained ones)
        // promote to crisp native ScreenSpaceOverlay and hand SkipArrow to DialogArrowDriver on Frame 0.
        public static void OnDialogAwake(Transform dialogRoot, Transform skipCanvas)
        {
            if (dialogRoot != null)
            {
                Transform text = dialogRoot.Find("CinematicText");
                if (text != null)
                {
                    PromoteDialogCanvas(text);
                    Transform arrow = text.Find("Layout/Panel/SkipArrow");
                    if (arrow != null) TakeOverDialogArrow(arrow.GetComponent<Animator>());
                }
            }
            if (skipCanvas != null) PromoteDialogCanvas(skipCanvas);
        }

        public static void PromoteDialogCanvas(Transform canvasRoot)
        {
            if (canvasRoot == null) return;
            Canvas c = canvasRoot.GetComponent<Canvas>();
            if (c == null || !c.isRootCanvas) return;
            if (disablePixelPerfect && c.pixelPerfect) c.pixelPerfect = false;
            if (instance != null && c.name == "CinematicText")
            {
                int cid = c.GetInstanceID();
                if (instance.cinematicSeen.Add(cid))
                {
                    instance.cinematicCanvases.Add(c);
                    bool hasActive = HasActiveChild(c.transform);
                    if (c.enabled != hasActive) c.enabled = hasActive;
                }
            }
            if (!overlay || !OverlayNamed(c.name)) return;
            if (c.renderMode != RenderMode.ScreenSpaceOverlay)
            {
                c.renderMode = RenderMode.ScreenSpaceOverlay;
                PerfGpuRes.RestoreCanvas(c);
            }
            if (instance != null) instance.overlaid[c.GetInstanceID()] = c;
        }

        static void ApplyScoreColor(ScoreDriver d, Color c)
        {
            if (d.Renderer == null) return;
            if (c.r == d.LastColor.r && c.g == d.LastColor.g && c.b == d.LastColor.b && c.a == d.LastColor.a) return;
            d.LastColor = c;
            d.Renderer.SetColor(c);
        }

        static Color EvalScoreColor(ScoreDriver d)
        {
            if (d.Dead) return ScoreDead;
            if (d.State == "Combo" && d.Hurry)
            {
                float phase = Mathf.PingPong(d.StateTime * 6f, 1f);
                float gb = 0.3f + 0.7f * phase;
                return new Color(1f, gb, gb, 1f);
            }
            if (d.State == "Combo") return ScoreCombo;
            if (d.State == "Bonus") return ScoreBonus;
            if (d.State == "RewardName")
            {
                float t = Mathf.Repeat(d.StateTime, 1f);
                return new Color(1f, t, t, 1f);
            }
            return ScoreOrange;
        }

        void UpdateScoreDrivers()
        {
            float dt = Time.deltaTime;
            for (int i = scoreDriverList.Count - 1; i >= 0; i--)
            {
                ScoreDriver d = scoreDriverList[i];
                if (d.Anim == null || d.Renderer == null)
                {
                    scoreDriverList.RemoveAt(i);
                    continue;
                }
                if (!d.Dead && ((d.State == "Combo" && d.Hurry) || d.State == "RewardName"))
                {
                    d.StateTime += dt;
                    ApplyScoreColor(d, EvalScoreColor(d));
                }
            }
        }

        public static void SetBool(Animator a, string name, bool value)
        {
            if ((object)a == null) return;
            ScoreDriver sd = TakeOverScore(a);
            if (sd != null)
            {
                if (name == "Hurry")
                {
                    if (sd.Hurry != value) { sd.Hurry = value; sd.StateTime = 0f; }
                }
                else if (name == "Dead") sd.Dead = value;
                ApplyScoreColor(sd, EvalScoreColor(sd));
                return;
            }
            BloodMarkDriver bd = TakeOverBloodMark(a);
            if (bd != null)
            {
                if (name == "Berserk")
                {
                    if (bd.Berserk != value) { bd.Berserk = value; bd.PhaseTime = 0f; }
                    if (!bd.Berserk) ApplyBloodColor(bd, BloodIdle);
                }
                return;
            }
            if (instance != null && idle)
            {
                int id = a.GetInstanceID();
                long key = ((long)id << 32) | (uint)name.GetHashCode();
                bool prev;
                if (instance.lastBools.TryGetValue(key, out prev) && prev == value)
                {
                    if (instance.idlePaused.Contains(id)) return;
                    a.SetBool(name, value);
                    return;
                }
                instance.lastBools[key] = value;
                Wake(a);
            }
            a.SetBool(name, value);
        }

        public static void SetTrigger(Animator a, string name)
        {
            if ((object)a == null) return;
            Wake(a);
            a.SetTrigger(name);
        }

        public static void Play(Animator a, string stateName)
        {
            if ((object)a == null) return;
            ScoreDriver sd = TakeOverScore(a);
            if (sd != null)
            {
                if (sd.State != stateName) sd.StateTime = 0f;
                sd.State = stateName ?? "Idle";
                ApplyScoreColor(sd, EvalScoreColor(sd));
                return;
            }
            Wake(a);
            a.Play(stateName);
        }

        // Returns true if Animator is initialized, owned by ScoreDriver, or idle-paused (whose Animator is kept disabled).
        public static bool IsInitializedOrDriven(Animator a)
        {
            if ((object)a == null || a == null) return false;
            if (a.isInitialized) return true;
            if (instance == null) return false;
            int id = a.GetInstanceID();
            return instance.scoreDrivers.ContainsKey(id) || instance.idlePaused.Contains(id);
        }

        public static void Rebind(Animator a)
        {
            if ((object)a == null) return;
            ScoreDriver sd = TakeOverScore(a);
            if (sd != null)
            {
                sd.State = "Idle";
                sd.Hurry = false;
                sd.Dead = false;
                sd.StateTime = 0f;
                ApplyScoreColor(sd, EvalScoreColor(sd));
                return;
            }
            Wake(a);
            a.Rebind();
        }

        // Replaces PlayerScore.SetScore's 6x per-frame score_gray_text.text += "0" loop with single conditional writes.
        public static void SetScoreText(UnityEngine.UI.Text scoreText, UnityEngine.UI.Text grayText, int score, int nbChars)
        {
            string s = score.ToString();
            if (scoreText != null && scoreText.text != s) scoreText.text = s;
            if (grayText != null)
            {
                int need = nbChars - s.Length;
                string g = need <= 0 ? "" : need < Zeros.Length ? Zeros[need] : new string('0', need);
                if (grayText.text != g) grayText.text = g;
            }
        }

        // Diagnostic spy (active only with -mrb-phases): inspects CanvasUpdateRegistry's pending layout & graphic
        // rebuild queues right before PostLateUpdate.PlayerUpdateCanvases runs (after LateUpdate and
        // DirectorUpdateAnimationEnd), logging every 2 s when non-empty. Uses IList<ICanvasElement> indexing
        // because Unity's IndexedSet<T>.GetEnumerator() throws NotImplementedException.
        static System.Reflection.FieldInfo regLayoutField, regGraphicField;
        static bool regFieldsLooked, loopHooked;
        static float nextTrace;

        void OnEnable()
        {
            if (traceRebuilds && !loopHooked)
            {
                loopHooked = true;
                HookPreCanvasTrace();
            }
        }

        static void HookPreCanvasTrace()
        {
            var loop = PlayerLoops.Current;
            var top = loop.subSystemList;
            if (top == null) return;
            for (int t = 0; t < top.Length; t++)
            {
                if (top[t].type == null || top[t].type.Name != "PostLateUpdate" || top[t].subSystemList == null) continue;
                var steps = new List<UnityEngine.Experimental.LowLevel.PlayerLoopSystem>(top[t].subSystemList.Length + 1);
                foreach (var step in top[t].subSystemList)
                {
                    if (step.type != null && step.type.Name == "PlayerUpdateCanvases")
                    {
                        steps.Add(new UnityEngine.Experimental.LowLevel.PlayerLoopSystem
                        {
                            type = typeof(PerfUi),
                            updateDelegate = TracePendingRebuilds,
                        });
                    }
                    steps.Add(step);
                }
                top[t].subSystemList = steps.ToArray();
                PlayerLoops.Set(loop);
                return;
            }
        }

        static void TracePendingRebuilds()
        {
            if (!traceRebuilds || Time.unscaledTime < nextTrace) return;
            UnityEngine.UI.CanvasUpdateRegistry reg = UnityEngine.UI.CanvasUpdateRegistry.instance;
            if (reg == null) return;
            if (!regFieldsLooked)
            {
                regFieldsLooked = true;
                const System.Reflection.BindingFlags bf = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                regLayoutField = typeof(UnityEngine.UI.CanvasUpdateRegistry).GetField("m_LayoutRebuildQueue", bf);
                regGraphicField = typeof(UnityEngine.UI.CanvasUpdateRegistry).GetField("m_GraphicRebuildQueue", bf);
            }
            var layoutsQ = regLayoutField != null ? regLayoutField.GetValue(reg) as IList<UnityEngine.UI.ICanvasElement> : null;
            var graphicsQ = regGraphicField != null ? regGraphicField.GetValue(reg) as IList<UnityEngine.UI.ICanvasElement> : null;
            string lText = FormatQueue(layoutsQ, 6), gText = FormatQueue(graphicsQ, 8);
            if (lText.Length == 0 && gText.Length == 0) return;
            nextTrace = Time.unscaledTime + 2f;
            var sb = new System.Text.StringBuilder("MRB_UI_REBUILD scene=").Append(SceneManager.GetActiveScene().name.Replace(' ', '_'));
            if (lText.Length > 0) sb.Append(" L[").Append(lText).Append(']');
            if (gText.Length > 0) sb.Append(" G[").Append(gText).Append(']');
            Debug.Log(sb.ToString());
        }

        static string FormatQueue(IList<UnityEngine.UI.ICanvasElement> q, int max)
        {
            if (q == null || q.Count == 0) return "";
            var sb = new System.Text.StringBuilder();
            int n = q.Count;
            int limit = Math.Min(n, max);
            for (int i = 0; i < limit; i++)
            {
                if (i > 0) sb.Append(',');
                var item = q[i];
                var comp = item as Component;
                if (comp != null) sb.Append(PathOf(comp.transform)).Append('(').Append(comp.GetType().Name).Append(')');
                else sb.Append(item != null ? item.GetType().Name : "null");
            }
            if (n > limit) sb.Append(",+").Append(n - limit);
            return sb.ToString();
        }

        static string PathOf(Transform t)
        {
            if (t == null) return "?";
            string p = t.name;
            int depth = 0;
            for (t = t.parent; t != null && depth < 3; t = t.parent, depth++) p = t.name + "/" + p;
            return p;
        }

        static bool IsSettled(Animator a)
        {
            if (!a.isActiveAndEnabled || !a.isInitialized) return false;
            int layers = a.layerCount;
            for (int layer = 0; layer < layers; layer++)
            {
                if (a.IsInTransition(layer)) return false;
                AnimatorStateInfo st = a.GetCurrentAnimatorStateInfo(layer);
                if (st.length > 0.001f && (st.loop || st.normalizedTime < 1f)) return false;
            }
            return true;
        }

        static string liveText = "";
        float nextLive;

        static void Parse(string value)
        {
            string[] modes = value.Split(',');
            rate = 1;
            layoutRate = 1;
            layoutOff = modes.Contains("layout-off");
            layoutNames = null;
            foreach (string mode in modes)
                if (mode.StartsWith("layout-off="))
                {
                    layoutOff = true;
                    layoutNames = mode.Substring("layout-off=".Length).Split('+');
                }
            overlay = false;
            overlayNames = DefaultOverlayNames;
            foreach (string mode in modes)
                if (mode == "overlay") overlay = true;
                else if (mode.StartsWith("overlay="))
                {
                    overlay = true;
                    overlayNames = mode.Substring("overlay=".Length).Split('+');
                }
            hidden = modes.Contains("hidden");
            idle = modes.Contains("idle");
            nest = modes.Contains("nest");
            off = modes.Contains("off");
            foreach (string mode in modes)
            {
                int n;
                if (mode.StartsWith("rate") && int.TryParse(mode.Substring(4), out n) && n > 1) rate = n;
                if (mode.StartsWith("layout") && mode != "layout-off" && int.TryParse(mode.Substring(6), out n) && n > 1) layoutRate = n;
            }
        }

        void Live()
        {
            if (!Platform.Vita || Time.unscaledTime < nextLive) return;
            nextLive = Time.unscaledTime + 2f;
            string text = PerfLive.PerfText();
            if (text == liveText) return;
            liveText = text;
            string[] words = text.Split(new[] { ' ', '\t', '\r', '\n' }, System.StringSplitOptions.RemoveEmptyEntries);
            int i = System.Array.IndexOf(words, "-mrb-ui-anim");
            if (i < 0 || i + 1 >= words.Length) return;
            Parse(words[i + 1]);
            next = 0f;
            Debug.Log("MRB_UI live (perf.txt): anim modes " + words[i + 1]);
        }

        static readonly int costUpdate = PerfCost.Id("PerfUi.Update");

        void Update()
        {
            long costStart = PerfCost.Start();
            try { UpdateTimed(); }
            finally { PerfCost.Stop(costUpdate, costStart); }
        }

        void UpdateTimed()
        {
            Live();
            Scene active = SceneManager.GetActiveScene();
            int handle = active.GetHashCode();
            if (handle != lastSceneHandle)
            {
                lastSceneHandle = handle;
                lastScene = active.name;
                sceneAt = Time.unscaledTime;
                nonUiAnimators.Clear();
                idleSettled.Clear();
                idleHeld.Clear();
                lastBools.Clear();
                lastLife.Clear();
                scoreDrivers.Clear();
                scoreDriverList.Clear();
                bloodDrivers.Clear();
                bloodDriverList.Clear();
                // Preserve live cinematic canvases and dialog arrow drivers across additive Loading -> Level scene switches.
                for (int i = cinematicCanvases.Count - 1; i >= 0; i--)
                    if (cinematicCanvases[i] == null) cinematicCanvases.RemoveAt(i);
                cinematicSeen.Clear();
                for (int i = 0; i < cinematicCanvases.Count; i++)
                    cinematicSeen.Add(cinematicCanvases[i].GetInstanceID());
                for (int i = dialogArrowList.Count - 1; i >= 0; i--)
                {
                    DialogArrowDriver d = dialogArrowList[i];
                    if (d.Anim == null || d.Rect == null)
                    {
                        dialogArrowDrivers.Remove(d.Id);
                        dialogArrowList.RemoveAt(i);
                    }
                }
                if (overlaid.Count > 0)
                {
                    var dead = new List<int>();
                    foreach (var pair in overlaid)
                        if (pair.Value == null) dead.Add(pair.Key);
                    foreach (int id in dead) overlaid.Remove(id);
                }
            }
            string activeScene = lastScene;
            if (activeScene == "Menu") return;
            SyncCinematicCanvases();
            if (scoreDriverList.Count > 0) UpdateScoreDrivers();
            if (bloodDriverList.Count > 0) UpdateBloodDrivers();
            if (dialogArrowList.Count > 0) UpdateDialogArrowDrivers();
            long part = PerfCost.Start();
            Layouts();
            PerfCost.Stop("PerfUi layouts", part);
            part = PerfCost.Start();
            Overlays();
            PerfCost.Stop("PerfUi overlays", part);
            bool useRate = rate > 1 && activeScene != "Loading";
            if (useRate && Time.frameCount % rate == 0)
            {
                float dt = Time.deltaTime * rate;
                foreach (Animator a in animators)
                {
                    if (a == null || a.enabled || !a.gameObject.activeInHierarchy) continue;
                    int id = a.GetInstanceID();
                    if (stoppedByUs.Contains(id) && !hiddenNow.Contains(id) && !idlePaused.Contains(id) &&
                        !scoreDrivers.ContainsKey(id) && !bloodDrivers.ContainsKey(id) && !dialogArrowDrivers.ContainsKey(id))
                        a.Update(dt);
                }
            }
            float nowUi = Time.unscaledTime;
            if (nowUi < next) return;
            next = nowUi + (nowUi - sceneAt > 2f ? 0.5f : 0.25f);
            animators.Clear();
            long scan = PerfCost.Start();
            if (PerfFind.Enabled)
            {
                // the registry holds inactive ones too; FindObjectsOfType gave only those on active GameObjects.
                // Cache non-RectTransform (world/character) animators by instance id: a Transform never becomes a RectTransform.
                List<Component> all = (animatorFind ?? (animatorFind = new PerfFind(typeof(Animator)))).All();
                if (nonUiAnimators.Count > 2048) nonUiAnimators.Clear();
                for (int i = 0; i < all.Count; i++)
                {
                    Animator a = all[i] as Animator;
                    if (a == null) continue;
                    int id = a.GetInstanceID();
                    if (nonUiAnimators.Contains(id)) continue;
                    if (!(a.transform is RectTransform)) { nonUiAnimators.Add(id); continue; }
                    if (a.gameObject.activeInHierarchy && a.GetComponentInParent<Canvas>() != null) animators.Add(a);
                }
            }
            else
                foreach (Animator a in FindObjectsOfType<Animator>())
                    if (a.transform is RectTransform && a.GetComponentInParent<Canvas>() != null) animators.Add(a);
            PerfCost.Stop("scan Animator (PerfUi)", scan);
            long loop = PerfCost.Start();
            int count = 0, nestedNow = 0, idleCount = 0;
            hiddenNow.Clear();
            float now = Time.unscaledTime;
            foreach (Animator a in animators)
            {
                if (!a.gameObject.activeInHierarchy) continue;
                count++;
                int id = a.GetInstanceID();
                if (TakeOverScore(a) != null || TakeOverBloodMark(a) != null || TakeOverDialogArrow(a) != null)
                {
                    idleCount++;
                    continue;
                }
                bool hide = off || (hidden && Hidden(a.transform));
                if (hide) hiddenNow.Add(id);
                bool pauseIdle = false;
                float until = 0f;
                bool held = idleHeld.TryGetValue(id, out until) && now < until;
                if (!hide && idle)
                {
                    RuntimeAnimatorController ctrl = a.runtimeAnimatorController;
                    if (ctrl != null && IdleControllers.Contains(ctrl.name))
                    {
                        if (idlePaused.Contains(id))
                            pauseIdle = true;
                        else if (held)
                            idleSettled.Remove(id);
                        else if (IsSettled(a))
                        {
                            int streak;
                            idleSettled.TryGetValue(id, out streak);
                            if (++streak >= 2) pauseIdle = true;
                            else idleSettled[id] = streak;
                        }
                        else
                            idleSettled.Remove(id);
                    }
                }
                if (pauseIdle) idleCount++;
                // Only Animators this paused are started again: the game turns some off itself.
                // Held animators stay enabled for 0.5 s after Wake() so state transitions apply immediately.
                bool stop = hide || pauseIdle || (useRate && !held);
                if (stop && a.enabled)
                {
                    a.keepAnimatorControllerStateOnDisable = true;
                    a.enabled = false;
                    stoppedByUs.Add(id);
                    if (pauseIdle) idlePaused.Add(id);
                }
                else if (!stop && !a.enabled && stoppedByUs.Remove(id))
                {
                    idlePaused.Remove(id);
                    a.enabled = true;
                }
                if (hide) idlePaused.Remove(id);
                if (nest && !hide && nested.Add(id) && a.GetComponent<Canvas>() == null)
                {
                    PerfSpawn.Added(a.gameObject.AddComponent<Canvas>());  // (the registries hear of it like the game's)
                    nestedNow++;
                }
            }
            PerfCost.Stop("PerfUi animators", loop);
            string line = activeScene + ": " + count + " UI animators active, " + hiddenNow.Count + " paused as hidden" +
                          (idleCount > 0 ? ", " + idleCount + " paused as idle" : "") +
                          (rate > 1 ? ", the rest stepped every " + rate + " frames" : "");
            if (line != lastLine || nestedNow > 0)
            {
                lastLine = line;
                Debug.Log("MRB_UI " + line + (nestedNow > 0 ? ", " + nestedNow + " more given a canvas" : ""));
            }
        }

        // The UI's layout groups and content size fitters outside the menu (a stall sample in Level 4-3 caught uGUI in
        // LayoutRebuilder -> HorizontalLayoutGroup.SetLayoutHorizontal every frame). layout-off: off for good once
        // found (they keep their last layout); layout<n>: on for one frame in n, so a layout change shows up to n
        // frames late. Only components this turned off are turned on again.
        void Layouts()
        {
            bool manage = layoutOff || layoutRate > 1;
            if (!manage && layoutsStopped.Count == 0) return;
            if (Time.unscaledTime >= nextLayoutScan)
            {
                nextLayoutScan = Time.unscaledTime + 1f;
                layouts.Clear();
                foreach (UnityEngine.UI.LayoutGroup g in FindObjectsOfType<UnityEngine.UI.LayoutGroup>()) if (Named(g)) layouts.Add(g);
                foreach (UnityEngine.UI.ContentSizeFitter f in FindObjectsOfType<UnityEngine.UI.ContentSizeFitter>()) if (Named(f)) layouts.Add(f);
                if (!manage)
                {
                    foreach (Behaviour b in layouts)
                        if (b != null && !b.enabled && layoutsStopped.Remove(b.GetInstanceID())) b.enabled = true;
                    return;
                }
            }
            if (!manage) return;
            bool open = !layoutOff && Time.frameCount % layoutRate == 0;
            foreach (Behaviour b in layouts)
            {
                if (b == null) continue;
                int id = b.GetInstanceID();
                if (open)
                {
                    if (!b.enabled && layoutsStopped.Remove(id)) b.enabled = true;
                }
                else if (b.enabled)
                {
                    b.enabled = false;
                    layoutsStopped.Add(id);
                }
            }
        }

        // Camera-space canvases (the HUD: PlayerGUI, the global UI, the score, the hints all set worldCamera to
        // Camera.main) follow their camera, and CameraShake moves Level 4-3's camera every frame (the train), so the
        // whole HUD is re-aligned, re-laid-out and re-batched each frame. overlay: such root canvases are drawn as
        // Screen Space - Overlay instead (same place on screen, same sorting order); they no longer go through the
        // camera's image effects (gamma, the CRT filter) and always draw above the world. Put back when the mode goes.
        // Only the HUD's own root canvases: _Global (the timer, the pause and options menus: 115 graphics) and each
        // player's PlayerUI. Others are sized for the camera: the level's _Game canvas (the chapter title card and the
        // fade, 2000x1200 on a 1920x1252 canvas) left a 2-pixel red line at the top and bottom of the screen as an
        // overlay in the chapters' first levels (2-1, 8-1); the cinematic and skip canvases are set back to camera
        // space by the game each time they open. overlay=<a+b> names other canvases (an exact name, or a prefix ending
        // in *). The loading screen's canvas is converted as well while it waits for START (LoaderOverlay).
        // _Game is converted too (in 4-3, leaving it camera-space cost 8 ms of uGUI a frame: 29 fps against 55), with
        // its full-screen children fitted to the screen (Fit): its Title card and Fade are 2000x1200 rects centred on
        // a camera-sized canvas, and as an overlay their edge showed as the red line.
        static readonly string[] DefaultOverlayNames = { "_Global", "Player1UI", "Player2UI", "Player3UI", "Player4UI", "_Game", "CinematicText", "SkipCanvas" };
        static string[] overlayNames = DefaultOverlayNames;
        readonly Dictionary<int, Canvas> overlaid = new Dictionary<int, Canvas>();

        // CinematicText/Layout and SkipCanvas/SkipBackground are 1920x1080 containers anchored at (0,0) and
        // positioned via anchoredPosition / localScale; Fit() must not stretch them to full-screen (0,0)-(1,1).
        static bool ShouldFit(string name)
        {
            return name != "CinematicText" && name != "SkipCanvas";
        }

        // A converted canvas's direct children that cover the whole canvas (full-screen fades, title cards, sized past
        // the camera's view) are stretched to the canvas exactly, so as an overlay their edges don't land on screen.
        static int Fit(Canvas canvas)
        {
            var root = canvas.transform as RectTransform;
            if (root == null) return 0;
            Vector2 size = root.rect.size;
            int fitted = 0;
            foreach (Transform child in root)
            {
                var rect = child as RectTransform;
                if (rect == null) continue;
                Vector2 r = rect.rect.size;
                if (r.x < size.x * 0.98f || r.y < size.y * 0.9f) continue;
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = Vector2.zero;
                rect.offsetMax = Vector2.zero;
                fitted++;
            }
            return fitted;
        }

        static bool HasActiveChild(Transform t)
        {
            int count = t.childCount;
            for (int i = 0; i < count; i++)
                if (t.GetChild(i).gameObject.activeSelf) return true;
            return false;
        }

        void SyncCinematicCanvases()
        {
            for (int i = cinematicCanvases.Count - 1; i >= 0; i--)
            {
                Canvas c = cinematicCanvases[i];
                if (c == null)
                {
                    cinematicCanvases.RemoveAt(i);
                    continue;
                }
                bool active = HasActiveChild(c.transform);
                if (c.enabled != active) c.enabled = active;
            }
        }

        // PlayerUI/Background/Score updates ScoreGray.text + ScoreReal.text + its HorizontalLayoutGroup;
        // _Global/TimerGroup updates TimerSecondText every second (otherwise dirtying all 129 graphics on _Global).
        static void IsolatePlayerScore(Canvas c)
        {
            if (!nest || c == null) return;
            if (c.name.StartsWith("Player", StringComparison.Ordinal))
            {
                foreach (string child in new[] { "Background/Score", "Background/Name", "Background/Buttons" })
                {
                    Transform t = c.transform.Find(child);
                    if (t != null && t.GetComponent<Canvas>() == null)
                        PerfSpawn.Added(t.gameObject.AddComponent<Canvas>());
                }
            }
            else if (c.name == "_Global")
            {
                Transform timer = c.transform.Find("TimerGroup");
                if (timer != null && timer.GetComponent<Canvas>() == null)
                    PerfSpawn.Added(timer.gameObject.AddComponent<Canvas>());
            }
        }

        static bool OverlayNamed(string name)
        {
            foreach (string n in overlayNames)
                // Ordinal: the culture-aware EndsWith and StartsWith took 0.2-0.3 ms a canvas under IL2CPP (Vita3K), most of
                // the overlay pass in 7-3. Canvas names are ASCII, so the answer is the same.
                if (n.Length > 0 && n[n.Length - 1] == '*'
                        ? name.StartsWith(n.Substring(0, n.Length - 1), StringComparison.Ordinal)
                        : name == n) return true;
            return false;
        }
        float nextOverlay;

        // CameraZoom letterboxes the game's camera to 16:9: on the 960x544 screen it draws rows 2-541, and nothing
        // clears rows 0-1 and 542-543. In camera space the HUD stayed inside the camera's rect too; as an overlay the
        // chapter title card paints the whole screen, and its red stayed in those rows for the rest of the level
        // (Vita3K, 2-1 and 8-1). A camera that draws nothing and clears the whole screen to black first, at the
        // lowest depth, keeps the bars black (a clear costs next to nothing on the tile-based GPU).
        Camera letterbox;

        void Letterbox()
        {
            Camera main = Camera.main;
            bool needed = overlay && overlaid.Count > 0 && main != null && (main.rect.height < 0.999f || main.rect.width < 0.999f);
            if (needed && letterbox == null)
            {
                var host = new GameObject("MrbLetterbox");
                host.hideFlags = HideFlags.HideAndDontSave;
                DontDestroyOnLoad(host);
                letterbox = host.AddComponent<Camera>();
                letterbox.clearFlags = CameraClearFlags.SolidColor;
                letterbox.backgroundColor = Color.black;
                letterbox.cullingMask = 0;
                letterbox.depth = -100f;
                letterbox.rect = new Rect(0f, 0f, 1f, 1f);
                letterbox.orthographic = true;
                letterbox.useOcclusionCulling = false;
                Debug.Log("MRB_UI letterbox: the main camera draws " + main.pixelRect + " of " + Screen.width + "x" + Screen.height + "; the bars are cleared");
            }
            if (letterbox != null && letterbox.enabled != needed) letterbox.enabled = needed;
        }

        // -mrb-scans cached (PerfSpawn.cs): the scene's Animators and Canvases from registries, not FindObjectsOfType
        // every 0.25 s.
        static PerfFind animatorFind, canvasFind;
        readonly List<Canvas> canvasList = new List<Canvas>();

        void Overlays()
        {
            if (!overlay && overlaid.Count == 0 && letterbox == null) return;
            if (Time.unscaledTime >= nextOverlay) Letterbox();
            if (!overlay && overlaid.Count == 0) return;
            if (Time.unscaledTime < nextOverlay) return;
            float nowOv = Time.unscaledTime;
            nextOverlay = nowOv + (nowOv - sceneAt > 2f ? 0.5f : 0.25f);
            if (!overlay)
            {
                foreach (Canvas c in overlaid.Values)
                    if (c != null && c.renderMode == RenderMode.ScreenSpaceOverlay)
                    {
                        c.renderMode = RenderMode.ScreenSpaceCamera;
                        c.worldCamera = Camera.main;
                    }
                overlaid.Clear();
                return;
            }
            int changed = 0;
            var names = new List<string>();
            var scores = new List<Canvas>();
            long scan = PerfCost.Start();
            List<Canvas> allCanvases = canvasList;
            allCanvases.Clear();
            if (PerfFind.Enabled)
            {
                List<Component> all = (canvasFind ?? (canvasFind = new PerfFind(typeof(Canvas)))).All();
                for (int i = 0; i < all.Count; i++)
                {
                    Canvas c = all[i] as Canvas;
                    if (c != null && c.gameObject.activeInHierarchy) allCanvases.Add(c);
                }
            }
            else allCanvases.AddRange(FindObjectsOfType<Canvas>());
            PerfCost.Stop("scan Canvas (PerfUi)", scan);
            loaderCanvases.Clear();
            long part = PerfCost.Start();
            int roots = 0;
            foreach (Canvas c in allCanvases)
            {
                if (disablePixelPerfect && c.pixelPerfect) c.pixelPerfect = false;
                long step = PerfCost.Start();
                bool isRoot = c.isRootCanvas;
                bool candidate = isRoot && c.renderMode == RenderMode.ScreenSpaceCamera;
                PerfCost.Stop(costCanvasRoot, step);
                if (isRoot && c.name == "CinematicText")
                {
                    int cid = c.GetInstanceID();
                    if (cinematicSeen.Add(cid))
                    {
                        cinematicCanvases.Add(c);
                        bool hasActive = HasActiveChild(c.transform);
                        if (c.enabled != hasActive) c.enabled = hasActive;
                    }
                }
                if (!candidate) continue;
                roots++;
                step = PerfCost.Start();
                if (PerfFind.Enabled && UnderLoader(c.transform)) loaderCanvases.Add(c);
                PerfCost.Stop(costCanvasLoader, step);
                step = PerfCost.Start();
                bool named = OverlayNamed(c.name);
                PerfCost.Stop(costCanvasNamed, step);
                if (!named)
                {
                    step = PerfCost.Start();
                    if (IsScore(c)) scores.Add(c);
                    PerfCost.Stop(costCanvasScore, step);
                    continue;
                }
                c.renderMode = RenderMode.ScreenSpaceOverlay;
                PerfGpuRes.RestoreCanvas(c);
                int fitted = ShouldFit(c.name) ? Fit(c) : 0;
                IsolatePlayerScore(c);
                names.Add(c.name + (fitted > 0 ? " (" + fitted + " fitted)" : ""));
                overlaid[c.GetInstanceID()] = c;
                changed++;
            }
            PerfCost.Stop("PerfUi canvases", part);
            if (PerfCost.On && (allCanvases.Count != lastCanvasCount || roots != lastRootCount))
            {
                lastCanvasCount = allCanvases.Count;
                lastRootCount = roots;
                Debug.Log("MRB_UI canvases: " + allCanvases.Count + " active, " + roots + " root camera-space");
            }
            part = PerfCost.Start();
            changed += LoaderOverlay(names);
            PerfCost.Stop("PerfUi loader", part);
            foreach (Canvas c in scores)
            {
                OverlayAbove(c, c.transform.parent.name + "/", names);
                changed++;
            }
            if (changed > 0) Debug.Log("MRB_UI overlay: " + changed + " camera-space canvases drawn as overlay: " + string.Join(", ", names.ToArray()));
        }

        // The loading screen (GameLoader's main_canvas, the root canvas under _Loader). Once the level is in,
        // GameLoader destroys LoadingCamera, moves its canvas to Camera.main and waits there for START; as a camera
        // canvas it drew under the overlaid _Game, whose full-screen Fade is black at that point, so a level started from
        // the menus showed a black screen while it waited (docs/perf.md). It becomes an overlay sorted above every other
        // overlaid canvas once its camera is Camera.main (or gone), not before: until then LoadingCamera draws it with
        // the CRT filter. GameLoader destroys _Loader with it when START is pressed.
        // -mrb-scans cached: the root camera-space canvases under an object named _Loader, from the canvas registry's
        // pass above, instead of GameObject.Find("_Loader") (a search of every active object by name) 4 times a second.
        readonly List<Canvas> loaderCanvases = new List<Canvas>();
        int lastCanvasCount = -1, lastRootCount = -1;
        static readonly int costCanvasRoot = PerfCost.Id("PerfUi canvas root test"), costCanvasLoader = PerfCost.Id("PerfUi canvas loader test"),
            costCanvasNamed = PerfCost.Id("PerfUi canvas name test"), costCanvasScore = PerfCost.Id("PerfUi canvas score test");

        // Kept per canvas while its parent stays the same (each name read is a new string, and the GC is held).
        static readonly Dictionary<int, KeyValuePair<int, bool>> loaderParents = new Dictionary<int, KeyValuePair<int, bool>>();

        static bool UnderLoader(Transform canvas)
        {
            int id = canvas.GetInstanceID(), parentId = canvas.parent != null ? canvas.parent.GetInstanceID() : 0;
            KeyValuePair<int, bool> known;
            if (loaderParents.TryGetValue(id, out known) && known.Key == parentId) return known.Value;
            bool under = false;
            for (Transform t = canvas; t != null && !under; t = t.parent) under = t.name == "_Loader";
            if (loaderParents.Count > 4096) loaderParents.Clear();
            loaderParents[id] = new KeyValuePair<int, bool>(parentId, under);
            return under;
        }

        int LoaderOverlay(List<string> names)
        {
            IEnumerable<Canvas> canvases = loaderCanvases;
            if (!PerfFind.Enabled)
            {
                GameObject loader = GameObject.Find("_Loader");
                if (loader == null) return 0;
                canvases = loader.GetComponentsInChildren<Canvas>();
            }
            int changed = 0;
            foreach (Canvas c in canvases)
            {
                if (!c.isRootCanvas || c.renderMode != RenderMode.ScreenSpaceCamera) continue;
                if (c.worldCamera != null && c.worldCamera != PerfCache.MainCamera()) continue;
                OverlayAbove(c, "_Loader/", names);
                changed++;
            }
            return changed;
        }

        // The score screen at the end of a boss, survival or versus level (GameManager.EndLevel loads the EndScore
        // scene additively and merges it into the level). Its root canvas (`_ScoreManager/Canvas`, order 1000) is
        // camera-space: GameScore.Awake gives it Camera.main and fades its CanvasGroup in from 0. EndLevel has just
        // faded the level to black (FadeInOut.ForceEndScene: `_Game`'s full-screen Fade at alpha 1). In camera space
        // order 1000 draws above that Fade; with `_Game` an overlay the Fade covered it, and the whole score screen
        // was black on the console. It becomes an overlay too, kept above every other overlaid canvas.
        static bool IsScore(Canvas c)
        {
            if (c.worldCamera != null && c.worldCamera != PerfCache.MainCamera()) return false;
            Transform parent = c.transform.parent;
            return parent != null && HasGameScore(c, parent);
        }

        // -mrb-scans cached: whether a canvas's parent carries GameScore, kept per canvas while its parent stays the same
        // (GetComponent by a type's name, for every camera-space root canvas 4 times a second, was most of PerfUi's
        // overlay pass in 7-3).
        static readonly Dictionary<int, KeyValuePair<int, bool>> scoreParents = new Dictionary<int, KeyValuePair<int, bool>>();

        static bool HasGameScore(Canvas c, Transform parent)
        {
            if (!PerfFind.Enabled) return parent.GetComponent("GameScore") != null;
            int id = c.GetInstanceID(), parentId = parent.GetInstanceID();
            KeyValuePair<int, bool> known;
            if (scoreParents.TryGetValue(id, out known) && known.Key == parentId) return known.Value;
            bool has = parent.GetComponent("GameScore") != null;
            if (scoreParents.Count > 4096) scoreParents.Clear();
            scoreParents[id] = new KeyValuePair<int, bool>(parentId, has);
            return has;
        }

        // A camera-space canvas the game draws above the level's fade, made an overlay sorted above every other
        // overlaid canvas (its own order kept when that is already higher).
        void OverlayAbove(Canvas c, string prefix, List<string> names)
        {
            int above = int.MinValue;
            foreach (Canvas o in overlaid.Values)
                if (o != null && o != c && o.renderMode == RenderMode.ScreenSpaceOverlay) above = Mathf.Max(above, o.sortingOrder);
            if (above != int.MinValue && c.sortingOrder <= above) c.sortingOrder = above + 1;
            c.renderMode = RenderMode.ScreenSpaceOverlay;
            PerfGpuRes.RestoreCanvas(c);
            int fitted = Fit(c);
            names.Add(prefix + c.name + " (order " + c.sortingOrder + (fitted > 0 ? ", " + fitted + " fitted" : "") + ")");
            overlaid[c.GetInstanceID()] = c;
        }

        static bool Named(Component c)
        {
            if (layoutNames == null) return true;
            for (Transform t = c.transform; t != null; t = t.parent)
                foreach (string name in layoutNames)
                    if (name.Length > 0 && t.name.Contains(name)) return true;
            return false;
        }

        static bool Hidden(Transform t)
        {
            for (t = t.parent; t != null; t = t.parent)
            {
                CanvasGroup group = t.GetComponent<CanvasGroup>();
                if (group != null && group.alpha <= 0f) return true;
            }
            return false;
        }
    }
}
