using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;
using Debug = UnityEngine.Debug;

// The fixed step's cost (docs/physics.md). Level 5-5's boss arena holds 33 characters (32 CAMP "cramp" spectators
// and the Butcher); each fixed step runs Character.FixedUpdate for every one of them and Box2D for their 66 bodies,
// about 13 ms a step on the console. Unity runs as many fixed steps as the frame's time needs, up to
// Time.maximumDeltaTime (the game's 0.333 s, 16 steps): a slow frame needs more steps, which make it slower, and
// 5-5 settles at 5-7 fps with 10-16 steps a frame. The engine settings (this file):
//   -mrb-max-steps <n>|game    at most n fixed steps a frame: Time.maximumDeltaTime = n x the fixed step. Below
//                              50/n fps the game's clock (Time.deltaTime and the fixed steps alike) slows down
//                              instead of spiralling. PS Vita default 3 (the game runs at full speed down to 16.7 fps).
//   -mrb-fixed-hz <hz>|game    the fixed step's rate in the scenes of -mrb-fixed-hz-scenes, Time.fixedDeltaTime =
//                              1/hz (the game's: 50; 50 everywhere else). PS Vita default 30. The game's few
//                              per-step uses of the frame's delta are scaled to match (StepDelta, docs/physics.md).
//   -mrb-fixed-hz-scenes <a,b,...>|all   where -mrb-fixed-hz applies: scene names with _ for spaces, short ones
//                              (5-5 for Level 5-5, s4 for Survival 4), or all. PS Vita default 5-5 (its crowd of 33
//                              always-active characters is the only one; elsewhere 30 Hz would make motion, which the
//                              game moves in fixed steps without interpolation, coarser at 60 fps). Elsewhere: all.
//   -mrb-knock-test <s>        measurement: every s seconds an idle AI character is knocked away with the game's own
//                              Character.HurtHard; MRB_KNOCK lines give the distance, air time and recovery
//                              (PerfPhysicsKnock.cs).
//   -mrb-physics-iter <v>,<p>|game   Box2D's velocity and position iterations (the game's: 8,3). Default game.
// The game's own work in each step (PerfPhysicsCrowd.cs, with the rewriter's PerfPhysicsPasses.cs):
//   -mrb-fixed-idle <n>|game   an idle character (PerfPhysicsCrowd) runs Character.FixedUpdate one step in n.
//                              PS Vita default 4.
//   -mrb-fixed-cache on|game   Character.FixedUpdate's transform.FindChild("Impact1"/"Impact2") answered from a
//                              cache. PS Vita default on.
//   -mrb-idle-sleep on|game    an idle character's ground box may sleep (the game's are NeverSleep), so Box2D
//                              can stop stepping a resting character. Default game.
//   -mrb-late-idle <n>|game    an idle character runs Character.LateUpdate one frame in n (the shadow follows the
//                              sprite in the others). PS Vita default 4.
//   -mrb-anim-idle <n>|game    an idle character's Animator steps one frame in n (Animator.Update with the frames'
//                              time). Default game: in Vita3K a manual step cost as much as the engine's batched
//                              update of the same Animator, so it saved nothing.
//   -mrb-update-idle <n>|game  an idle CAMP spectator runs Enemy.Update one frame in n, the time it skipped given
//                              to the next. PS Vita default 4.
//   -mrb-fixed-profile         every 2 s an MRB_PHYS line: fixed steps a frame, the game clock's speed, the
//                              character steps run and skipped, and Character.FixedUpdate's time split by section.
// All nine settings can be switched live through ux0:data/MRB/perf.txt (read every 2 s; MRB_PHYS live line).
// MRB_PHYS settings: what was set.
namespace MrbCompat
{
    // Read by the rewriter's hooks with one ldsfld each (no static constructor, as DiagPhaseGate).
    public static class PerfPhysicsGate
    {
        public static bool Idle, Profile, Late, Update;
    }

    public class PerfPhysicsStep : MonoBehaviour
    {
        const float GameMaxDelta = 0.33333334f, GameFixed = 0.02f;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static PerfPhysicsStep instance;
        // PerfCrowd's -mrb-crowd-hz (measurement A/B, docs/perf.md "Crowds"): a fixed rate in every scene, over -mrb-fixed-hz.
        static int forcedHz;

        public static void ForceHz(int hz)
        {
            hz = hz > 0 ? hz : 0;
            if (hz == forcedHz) return;
            forcedHz = hz;
            if (instance != null) instance.Apply("crowd hz");
        }
        static readonly string[] Flags = { "-mrb-max-steps", "-mrb-fixed-hz", "-mrb-physics-iter", "-mrb-fixed-idle", "-mrb-fixed-cache", "-mrb-idle-sleep", "-mrb-late-idle", "-mrb-anim-idle", "-mrb-update-idle", "-mrb-fixed-hz-scenes", "-mrb-knock-test", "-mrb-fixed-profile" };

        // The settings: 0 / null = the game's.
        int maxSteps, fixedHz;
        string iterations, hzScenes;
        static float stepScale = 1f;

        // GameManager.delta as the game's code reads it in a fixed step (Character.UpdateBoxes and CheckFreeze,
        // Corpse.FixedUpdate: the rewriter's ScaleStepDelta), scaled by the fixed step over the game's 0.02 s: a
        // per-step use of the frame's delta then adds up to the same per second at any fixed rate.
        public static float StepDelta(float delta)
        {
            return stepScale == 1f ? delta : delta * stepScale;
        }

        // Whether the active scene is in -mrb-fixed-hz-scenes.
        bool SceneListed()
        {
            if (hzScenes == null || hzScenes == "all") return true;
            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            foreach (string item in hzScenes.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string name = item.Replace('_', ' ');
                if (scene == name || scene == "Level " + name) return true;
                int n;
                if (name.Length > 1 && (name[0] == 's' || name[0] == 'S') && int.TryParse(name.Substring(1), out n) && scene == "Survival " + n) return true;
            }
            return false;
        }
        float nextLive;
        string liveText;
        int gameVelocityIterations = -1, gamePositionIterations;

        // MRB_PHYS sums over the current interval.
        float nextReport;
        double realStart, gameTime;
        int frames, steps, stepsThisFrame, maxStepsFrame;

        public static void Install()
        {
            if (instance != null) return;
            // Off the PS Vita nothing is touched unless a flag asks.
            if (!Platform.Vita && !Platform.Args.Any(a => Array.IndexOf(Flags, a) >= 0)) return;
            try
            {
                var host = new GameObject("MrbPerfPhysicsStep");
                host.hideFlags = HideFlags.HideAndDontSave;
                DontDestroyOnLoad(host);
                instance = host.AddComponent<PerfPhysicsStep>();
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_PHYS install failed: " + exception);
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void InstallOnLoad()
        {
            Install();
        }

        void Awake()
        {
            bool vita = Platform.Vita;
            maxSteps = Number(Platform.Value("-mrb-max-steps"), vita ? 3 : 0);
            fixedHz = Number(Platform.Value("-mrb-fixed-hz"), vita ? 30 : 0);
            hzScenes = Platform.Value("-mrb-fixed-hz-scenes") ?? (vita ? "5-5" : "all");
            float knock;
            if (float.TryParse(Platform.Value("-mrb-knock-test") ?? "", NumberStyles.Float, Inv, out knock) && knock > 0f)
                gameObject.AddComponent<PerfPhysicsKnock>().Period = knock;
            iterations = Iterations(Platform.Value("-mrb-physics-iter") ?? (vita ? "4,2" : null));
            PerfPhysicsGate.Profile = Array.IndexOf(Platform.Args, "-mrb-fixed-profile") >= 0;
            PerfPhysicsCrowd.Configure(Number(Platform.Value("-mrb-fixed-idle"), vita ? 4 : 0),
                                       (Platform.Value("-mrb-fixed-cache") ?? (vita ? "on" : "game")) == "on",
                                       (Platform.Value("-mrb-idle-sleep") ?? (vita ? "on" : "game")) == "on");
            PerfPhysicsCrowd.ConfigureFrame(Number(Platform.Value("-mrb-late-idle"), vita ? 6 : 0), Number(Platform.Value("-mrb-anim-idle"), 0),
                                            Number(Platform.Value("-mrb-update-idle"), vita ? 8 : 0), Number(Platform.Value("-mrb-crowd-ai"), vita ? 2 : 0),
                                            Number(Platform.Value("-mrb-crowd-late"), vita ? 2 : 0));
            lastScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            Apply("settings");
            realStart = Time.realtimeSinceStartup;
        }

        // A positive whole number, "game" (0), or the fallback.
        static int Number(string word, int fallback)
        {
            if (word == null) return fallback;
            if (word == "game") return 0;
            int value;
            return int.TryParse(word, NumberStyles.Integer, Inv, out value) && value > 0 ? value : fallback;
        }

        // "v,p" or null (the game's).
        static string Iterations(string word)
        {
            if (word == null || word == "game") return null;
            string[] parts = word.Split(',');
            int v, p;
            return parts.Length == 2 && int.TryParse(parts[0], out v) && int.TryParse(parts[1], out p) && v > 0 && p > 0 ? word : null;
        }

        void Apply(string why)
        {
            try
            {
                Time.fixedDeltaTime = forcedHz > 0 ? 1f / forcedHz : fixedHz > 0 && SceneListed() ? 1f / fixedHz : GameFixed;
                stepScale = Time.fixedDeltaTime == GameFixed ? 1f : Time.fixedDeltaTime / GameFixed;
                Time.maximumDeltaTime = maxSteps > 0 ? maxSteps * Time.fixedDeltaTime : GameMaxDelta;
                if (gameVelocityIterations < 0)
                {
                    gameVelocityIterations = Physics2D.velocityIterations;
                    gamePositionIterations = Physics2D.positionIterations;
                }
                if (iterations != null)
                {
                    string[] parts = iterations.Split(',');
                    int vi = int.Parse(parts[0], Inv);
                    int pi = int.Parse(parts[1], Inv);
                    // Under crowd load (forcedHz 30 Hz -> 3,1; severe load <= 24 Hz -> 2,1) relax Box2D solver.
                    if (forcedHz > 0 && forcedHz <= 24 && vi > 2) vi = 2;
                    else if (forcedHz > 0 && vi > 3) vi = 3;
                    if (forcedHz > 0 && pi > 1) pi = 1;
                    Physics2D.velocityIterations = vi;
                    Physics2D.positionIterations = pi;
                }
                else
                {
                    Physics2D.velocityIterations = gameVelocityIterations;
                    Physics2D.positionIterations = gamePositionIterations;
                }
                Debug.Log("MRB_PHYS " + why + ": steps=" + (maxSteps > 0 ? maxSteps.ToString(Inv) : "game") + " hz=" + (fixedHz > 0 ? fixedHz.ToString(Inv) : "game") +
                          " iter=" + (iterations ?? "game") + " idle=" + (PerfPhysicsCrowd.IdleEvery > 1 ? PerfPhysicsCrowd.IdleEvery.ToString(Inv) : "game") +
                          " cache=" + (PerfPhysicsCrowd.CacheOn ? "on" : "game") + " sleep=" + (PerfPhysicsCrowd.SleepOn ? "on" : "game") + " late=" + Rate(PerfPhysicsCrowd.LateEvery) + " anim=" + Rate(PerfPhysicsCrowd.AnimEvery) +
                          " update=" + Rate(PerfPhysicsCrowd.UpdateEvery) + " scenes=" + (hzScenes ?? "all") + " in " +
                          UnityEngine.SceneManagement.SceneManager.GetActiveScene().name.Replace(' ', '_') + " (fixedDeltaTime " + Time.fixedDeltaTime.ToString("F4", Inv) +
                          " maximumDeltaTime " + Time.maximumDeltaTime.ToString("F4", Inv) + " velocityIterations " + Physics2D.velocityIterations +
                          " positionIterations " + Physics2D.positionIterations + ")");
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_PHYS apply failed: " + exception);
            }
        }

        void Live()
        {
            if (Time.unscaledTime < nextLive) return;
            nextLive = Time.unscaledTime + 2f;
            string text = PerfLive.PerfText();
            if (text == liveText) return;
            bool first = liveText == null;
            liveText = text;
            string[] words = text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            bool changed = false;
            string word;
            if ((word = After(words, "-mrb-max-steps")) != null) { maxSteps = Number(word, maxSteps); changed = true; }
            if ((word = After(words, "-mrb-fixed-hz")) != null) { fixedHz = Number(word, fixedHz); changed = true; }
            if ((word = After(words, "-mrb-fixed-hz-scenes")) != null) { hzScenes = word; changed = true; }
            if ((word = After(words, "-mrb-physics-iter")) != null) { iterations = Iterations(word); changed = true; }
            if ((word = After(words, "-mrb-fixed-idle")) != null) { PerfPhysicsCrowd.Configure(Number(word, PerfPhysicsCrowd.IdleEvery), PerfPhysicsCrowd.CacheOn, PerfPhysicsCrowd.SleepOn); changed = true; }
            if ((word = After(words, "-mrb-fixed-cache")) != null) { PerfPhysicsCrowd.Configure(PerfPhysicsCrowd.IdleEvery, word == "on", PerfPhysicsCrowd.SleepOn); changed = true; }
            if ((word = After(words, "-mrb-late-idle")) != null) { PerfPhysicsCrowd.ConfigureFrame(Number(word, PerfPhysicsCrowd.LateEvery), PerfPhysicsCrowd.AnimEvery, PerfPhysicsCrowd.UpdateEvery, PerfPhysicsCrowd.CrowdAiEvery, PerfPhysicsCrowd.CrowdLateEvery); changed = true; }
            if ((word = After(words, "-mrb-anim-idle")) != null) { PerfPhysicsCrowd.ConfigureFrame(PerfPhysicsCrowd.LateEvery, Number(word, PerfPhysicsCrowd.AnimEvery), PerfPhysicsCrowd.UpdateEvery, PerfPhysicsCrowd.CrowdAiEvery, PerfPhysicsCrowd.CrowdLateEvery); changed = true; }
            if ((word = After(words, "-mrb-update-idle")) != null) { PerfPhysicsCrowd.ConfigureFrame(PerfPhysicsCrowd.LateEvery, PerfPhysicsCrowd.AnimEvery, Number(word, PerfPhysicsCrowd.UpdateEvery), PerfPhysicsCrowd.CrowdAiEvery, PerfPhysicsCrowd.CrowdLateEvery); changed = true; }
            if ((word = After(words, "-mrb-idle-sleep")) != null) { PerfPhysicsCrowd.Configure(PerfPhysicsCrowd.IdleEvery, PerfPhysicsCrowd.CacheOn, word == "on"); changed = true; }
            if (changed) Apply(first ? "live (perf.txt, at start)" : "live (perf.txt)");
        }

        static string Rate(int n)
        {
            return n > 1 ? n.ToString(Inv) : "game";
        }

        static string After(string[] words, string flag)
        {
            int i = Array.IndexOf(words, flag);
            return i >= 0 && i + 1 < words.Length ? words[i + 1] : null;
        }

        static readonly int costFixedUpdate = PerfCost.Id("PerfPhysicsStep.FixedUpdate");

        void FixedUpdate()
        {
            long costStart = PerfCost.Start();
            try { FixedUpdateTimed(); }
            finally { PerfCost.Stop(costFixedUpdate, costStart); }
        }

        void FixedUpdateTimed()
        {
            steps++;
            stepsThisFrame++;
        }

        static readonly int costUpdate = PerfCost.Id("PerfPhysicsStep.Update");

        void Update()
        {
            long costStart = PerfCost.Start();
            try { UpdateTimed(); }
            finally { PerfCost.Stop(costUpdate, costStart); }
        }

        int lastSceneHandle;
        string lastScene = "";

        void CheckScene()
        {
            UnityEngine.SceneManagement.Scene active = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            int handle = active.GetHashCode();
            if (handle == lastSceneHandle && lastScene.Length > 0) return;
            lastSceneHandle = handle;
            string now = active.name;
            if (now == lastScene) return;
            lastScene = now;
            PerfPhysicsCrowd.SceneChanged();
            float before = Time.fixedDeltaTime;
            Apply("scene");
            if (Time.fixedDeltaTime != before)
                Debug.Log("MRB_PHYS scene " + Scene() + ": fixed step " + before.ToString("F4", Inv) + " -> " + Time.fixedDeltaTime.ToString("F4", Inv));
        }

        void UpdateTimed()
        {
            CheckScene();
            Live();
            frames++;
            if (stepsThisFrame > maxStepsFrame) maxStepsFrame = stepsThisFrame;
            stepsThisFrame = 0;
            if (Time.timeScale > 0f) gameTime += Time.deltaTime / Time.timeScale;
            if (Time.unscaledTime < nextReport) return;
            nextReport = Time.unscaledTime + 2f;
            double real = Time.realtimeSinceStartup - realStart;
            if (PerfPhysicsGate.Profile && frames > 0 && real > 0)
                Debug.Log("MRB_PHYS t=" + Time.realtimeSinceStartup.ToString("F1", Inv) + " scene=" + Scene() + " frames=" + frames +
                          " steps_per_frame=" + ((double)steps / frames).ToString("F2", Inv) + " steps_max=" + maxStepsFrame +
                          " speed=" + (gameTime / real).ToString("F2", Inv) + " fixed_dt=" + Time.fixedDeltaTime.ToString("F4", Inv) +
                          " " + PerfPhysicsCrowd.Report(frames));
            PerfPhysicsCrowd.ResetReport();
            frames = steps = maxStepsFrame = 0;
            gameTime = 0;
            realStart = Time.realtimeSinceStartup;
        }

        void OnLevelWasLoaded(int level)
        {
            CheckScene();
        }

        static string Scene()
        {
            return UnityEngine.SceneManagement.SceneManager.GetActiveScene().name.Replace(' ', '_');
        }
    }
}
