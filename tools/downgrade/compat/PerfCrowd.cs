using System;
using System.Collections.Generic;
using UnityEngine;

// The crowd scenes' per-character and per-weapon cost (docs/perf.md, "Crowds"). Settings read from
// ux0:data/MRB/args.txt at start and from ux0:data/MRB/perf.txt every 2 s (live); "game" restores the game's code.
// Off the PS Vita nothing changes unless a flag is given. One MRB_CROWD settings line says what is set.
//   -mrb-anim-hash on|game      the game's Animator calls by parameter or state name (SetBool("Grounded", ..),
//                               AnimatorStateInfo.IsName("Idle"), Play("Hit"), ...) go by the name's hash, looked up
//                               once per call site (PerfCrowdAnim.cs; rewriter PerfCrowdPasses.cs). Same calls, same
//                               answers. PS Vita default on.
//   -mrb-weapon-rest <n>|game   a weapon lying still on the ground runs Weapon.FixedUpdate one step in n and
//                               Weapon.LateUpdate one frame in n (PerfCrowdWeapon.cs). PS Vita default 4.
//   -mrb-xf-same on|game        the characters', weapons' and shadows' transform writes skip a value the transform
//                               already has (PerfCrowdXf.cs). PS Vita default on.
//   -mrb-cast-reuse <n>|game    a character's two "security" linecasts that found nothing are not cast again while it
//                               stays exactly where it was, for up to n-1 steps (PerfCrowdCast.cs). PS Vita default 4.
//   -mrb-wall-cast on|check|game  the game's linecasts against walls and props only (WallTop, WallBottom, Destructible)
//                               answered 0 without casting when no such collider's box is near the line
//                               (PerfCrowdWall.cs). Same answers. PS Vita default on.
//   -mrb-anim-batch <n>|game    an idle character's Animator runs in the engine's batched update one frame in n, its
//                               speed raised for that frame by the time it missed (PerfPhysicsCrowd.BatchLate). Default
//                               game everywhere: on the console it cost 2-4 fps in 5-5 (docs/perf.md, Crowds round 3).
//   -mrb-enemy-count cache|game GameManager's enemy count finds each character's Enemy once, not with a walk of its
//                               hierarchy at every count (PerfCrowdEnemies.cs). Same answers. PS Vita default cache.
//   -mrb-crowd-sleep <s>        measurement: every s seconds MRB_CROWD sleep, the 2D rigidbodies asleep by owner
//                               (PerfCrowdSleep.cs).
//   -mrb-crowd-ko <a,b,...>|none  measurement: switches parts of a crowd frame off (PerfCrowdKo.cs), to see what
//                               they cost; breaks the look and the UI. Use with -mrb-crowd-alt.
//   -mrb-crowd-hz <hz>|game     measurement: the fixed step at hz in every scene (PerfPhysicsStep.ForceHz), for an A/B of
//                               the step count under load.
//   -mrb-crowd-shadows <hide>:<show>|game  an option: no character shadows while <hide> or more living characters are on
//                               screen, back at <show> or fewer (PerfCrowdShadow.cs). Default game (the owner kept them).
//   -mrb-crowd-hz-load <fps>|game  an option for the owner: 30 Hz fixed steps while a level runs below fps (LoadTick).
//                               Default game.
//   -mrb-crowd-ab <s> -mrb-crowd-ab-b <variants>  every s seconds the same moment photographed with the settings in force
//                               and with each variant (time stopped), for the visual options.
//   -mrb-crowd-profile <s>      measurement: every s seconds MRB_CROWD_PROF, the engine calls made from the game's
//                               character, weapon and AI code and the physics callbacks, by caller and callee
//                               (PerfCrowdProfile.cs).
//   -mrb-crowd-alt <s> -mrb-crowd-alt-b <flag,value,...>   in a level, every s seconds between the settings in force
//                               and these flags added (commas for spaces; several variants separated by |: a, b1, a,
//                               b2, ...), logging MRB_CROWD alt a|b|b<n>; tools/perf_alt.py groups the heartbeats.
// Installed after the first scene (RuntimeInitializeOnLoadMethod, the PS Vita) and from GameManager.Awake and
// Toolbox.Awake (rewriter PerfCrowdPasses.cs), for the PC copy.
namespace MrbCompat
{
    // Read by the rewriter's hooks with one ldsfld each (no static constructor).
    public static class PerfCrowdGate
    {
        public static bool Anim, Weapon, Xf, Shadow, Profile, EnemyCount;
    }

    public class PerfCrowd : MonoBehaviour
    {
        static readonly Dictionary<int, bool> actionPointCache = new Dictionary<int, bool>();

        // Character.LateUpdate: avoids Quaternion -> Euler trig math on the 99.9% of frames with identity rotation.
        public static bool IsFlipped180Z(Transform t)
        {
            if ((object)t == null) return false;
            Quaternion q = t.rotation;
            if (q.z == 0f && q.x == 0f && q.y == 0f) return false;
            return q.eulerAngles.z == 180f;
        }

        // Weapon.UpdateBoxes: caches parent.name == "ActionPoint" per Transform instance to avoid allocating a
        // managed string on every FixedUpdate of every held weapon.
        public static bool IsActionPoint(Transform parent)
        {
            if ((object)parent == null) return false;
            int id = parent.GetInstanceID();
            bool result;
            if (actionPointCache.TryGetValue(id, out result)) return result;
            if (actionPointCache.Count > 512) actionPointCache.Clear();
            result = parent.name == "ActionPoint";
            actionPointCache[id] = result;
            return result;
        }

        static bool installed;
        static readonly string[] Flags = { "-mrb-anim-hash", "-mrb-weapon-rest", "-mrb-xf-same", "-mrb-cast-reuse", "-mrb-crowd-sleep", "-mrb-crowd-ko", "-mrb-crowd-hz", "-mrb-crowd-hz-load", "-mrb-crowd-shadows", "-mrb-crowd-ab", "-mrb-crowd-profile", "-mrb-crowd-alt", "-mrb-wall-cast", "-mrb-anim-batch", "-mrb-enemy-count" };

        // The settings; null = not given (start: the PS Vita default).
        sealed class Settings
        {
            public string AnimHash = "game";
            public int WeaponRest;
            public string XfSame = "game";
            public int CastReuse;
            public string Ko = "";
            public int Hz, HzLoad;
            public string Shadows = "game";
            public string WallCast = "game";
            public int AnimBatch;
            public string EnemyCount = "game";
            public string Text()
            {
                return "anim-hash=" + AnimHash + " weapon-rest=" + (WeaponRest > 1 ? WeaponRest.ToString() : "game") + " xf-same=" + XfSame + " cast-reuse=" + (CastReuse > 1 ? CastReuse.ToString() : "game") + (Ko.Length > 0 ? " ko=" + Ko : "") + (Hz > 0 ? " hz=" + Hz : "") + (HzLoad > 0 ? " hz-load=" + HzLoad : "") + " shadows=" + Shadows + " wall-cast=" + WallCast + " anim-batch=" + (AnimBatch > 1 ? AnimBatch.ToString() : "game") + " enemy-count=" + EnemyCount;
            }
        }

        static Settings current = new Settings();
        static float altEvery, sleepEvery, abEvery;
        static string lastLine;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        public static void Install()
        {
            if (installed) return;
            installed = true;
            try
            {
                string[] args = Platform.Args;
                bool asked = false;
                foreach (string flag in Flags) asked |= Array.IndexOf(args, flag) >= 0;
                if (!Platform.Vita && !asked) return;
                current = Read(args, new Settings(), true);
                Apply(current, "settings");
                altEvery = DiagFlags.Number("-mrb-crowd-alt", 0f);
                sleepEvery = DiagFlags.Number("-mrb-crowd-sleep", 0f);
                abEvery = DiagFlags.Number("-mrb-crowd-ab", 0f);
                float profile = DiagFlags.Number("-mrb-crowd-profile", 0f);
                if (profile > 0f) PerfCrowdProfile.Start(profile);
                var host = new GameObject("MrbPerfCrowd");
                host.hideFlags = HideFlags.HideAndDontSave;
                DontDestroyOnLoad(host);
                host.AddComponent<PerfCrowd>();
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_CROWD install failed: " + exception);
            }
        }

        static string Value(string[] words, string flag)
        {
            int i = Array.IndexOf(words, flag);
            return i >= 0 && i + 1 < words.Length ? words[i + 1] : null;
        }

        // The flags found in words over a copy of from; at start, flags not given take their PS Vita default.
        static Settings Read(string[] words, Settings from, bool start)
        {
            bool vita = Platform.Vita;
            var s = new Settings { AnimHash = from.AnimHash, WeaponRest = from.WeaponRest, XfSame = from.XfSame, CastReuse = from.CastReuse, Ko = from.Ko, Hz = from.Hz, HzLoad = from.HzLoad, Shadows = from.Shadows, WallCast = from.WallCast, AnimBatch = from.AnimBatch, EnemyCount = from.EnemyCount };
            string anim = Value(words, "-mrb-anim-hash") ?? (start ? (vita ? "on" : "game") : null);
            if (anim != null) s.AnimHash = anim == "on" ? "on" : "game";
            string rest = Value(words, "-mrb-weapon-rest") ?? (start ? (vita ? "4" : "game") : null);
            int n;
            if (rest != null) s.WeaponRest = int.TryParse(rest, out n) && n > 1 ? n : 0;
            string xf = Value(words, "-mrb-xf-same") ?? (start ? (vita ? "on" : "game") : null);
            if (xf != null) s.XfSame = xf == "on" ? "on" : "game";
            string cast = Value(words, "-mrb-cast-reuse") ?? (start ? (vita ? "4" : "game") : null);
            if (cast != null) s.CastReuse = int.TryParse(cast, out n) && n > 1 ? n : 0;
            string ko = Value(words, "-mrb-crowd-ko");
            if (ko != null) s.Ko = ko == "none" ? "" : ko;
            string hz = Value(words, "-mrb-crowd-hz");
            if (hz != null) s.Hz = int.TryParse(hz, out n) && n > 0 ? n : 0;
            string shadows = Value(words, "-mrb-crowd-shadows") ?? (start ? "game" : null);
            if (shadows != null) s.Shadows = shadows;
            string wall = Value(words, "-mrb-wall-cast") ?? (start ? (vita ? "on" : "game") : null);
            if (wall != null) s.WallCast = wall == "on" || wall == "check" ? wall : "game";
            string batch = Value(words, "-mrb-anim-batch") ?? (start ? "game" : null);
            if (batch != null) s.AnimBatch = int.TryParse(batch, out n) && n > 1 ? n : 0;
            string count = Value(words, "-mrb-enemy-count") ?? (start ? (vita ? "cache" : "game") : null);
            if (count != null) s.EnemyCount = count == "cache" ? "cache" : "game";
            string load = Value(words, "-mrb-crowd-hz-load") ?? (start ? (vita ? "52" : null) : null);
            if (load != null) s.HzLoad = int.TryParse(load, out n) && n > 0 ? n : 0;
            return s;
        }

        static void Set(Settings s)
        {
            PerfCrowdGate.Anim = s.AnimHash == "on";
            bool nextXf = s.XfSame == "on";
            if (nextXf != PerfCrowdGate.Xf) PerfCrowdShadow.XfToggled();
            PerfCrowdGate.Xf = nextXf;
            PerfCrowdWeapon.Configure(s.WeaponRest);
            PerfCrowdCast.Configure(s.CastReuse);
            PerfCrowdWall.Configure(s.WallCast);
            PerfPhysicsCrowd.ConfigureBatch(s.AnimBatch);
            PerfCrowdEnemies.Configure(s.EnemyCount == "cache");
            PerfCrowdKo.Set(s.Ko);
            int hideAt = 0, showAt = 0;
            string[] pair = s.Shadows.Split(':');
            if (pair.Length == 2 && int.TryParse(pair[0], out hideAt) && int.TryParse(pair[1], out showAt)) PerfCrowdShadow.Configure(hideAt, showAt);
            else PerfCrowdShadow.Configure(0, 0);
            hzLoad = s.HzLoad;
            hzFixed = s.Hz;
            PerfPhysicsStep.ForceHz(s.Hz > 0 ? s.Hz : loadedHz);
        }

        static void Apply(Settings s, string why)
        {
            Set(s);
            string line = "MRB_CROWD " + why + ": " + s.Text();
            if (line == lastLine && why != "settings") return;
            lastLine = line;
            Debug.Log(line);
        }

        float nextLive, nextReport = 10f;
        float nextSleep = 10f;
        int castHandle, castEpoch = -1;
        string liveText = "";
        int frames;

        void Update()
        {
            PerfCrowdAnim.Frame++;
            PerfCrowdProfile.FrameStart(true);
            string scene = Scene();
            if (sceneHandle != castHandle || PerfFind.LevelEpoch != castEpoch || PerfCrowdCast.Recheck)
            {
                // The wall registry skips casts only from a level's start (GameManager.InitStart: its objects are in) or a
                // live switch, not from the scene change before it.
                bool started = PerfFind.LevelEpoch != castEpoch || (sceneHandle == castHandle && PerfCrowdCast.Recheck);
                castHandle = sceneHandle;
                castEpoch = PerfFind.LevelEpoch;
                PerfCrowdShadow.LevelStarted();
                PerfCrowdCast.SceneStarted(scene);
                PerfCrowdWall.SceneStarted(scene.StartsWith("Level_") || scene.StartsWith("Survival_"), started);
                PerfCrowdEnemies.SceneChanged();
                PerfCrowdAnim.SceneChanged();
            }
            frames++;
            Alternate();
            AbTick();
            LoadTick();
            PerfCrowdKo.Frame();
            PerfCrowdCast.Frame();
            PerfCrowdWall.Frame();
            if (sleepEvery > 0f && Time.realtimeSinceStartup >= nextSleep)
            {
                nextSleep = Time.realtimeSinceStartup + sleepEvery;
                Debug.Log("MRB_CROWD sleep t=" + DiagFlags.F(Time.realtimeSinceStartup, 1) + " scene=" + Scene() + PerfCrowdSleep.Census());
            }
            if (Time.realtimeSinceStartup >= nextReport)
            {
                nextReport = Time.realtimeSinceStartup + 10f;
                string weapons = PerfCrowdWeapon.Report(frames);
                if (weapons != null) Debug.Log("MRB_CROWD weapons " + Scene() + ": " + weapons);
                if (PerfCrowdXf.Written + PerfCrowdXf.Skipped > 0)
                    Debug.Log("MRB_CROWD xf-same " + Scene() + ": per frame written=" + DiagFlags.F((double)PerfCrowdXf.Written / Math.Max(1, frames), 1) +
                              " skipped=" + DiagFlags.F((double)PerfCrowdXf.Skipped / Math.Max(1, frames), 1));
                PerfCrowdXf.Written = PerfCrowdXf.Skipped = 0;
                if (PerfCrowdShadow.Hidden + PerfCrowdShadow.Switches > 0 || PerfCrowdShadow.HiddenTime > 0f)
                    Debug.Log("MRB_CROWD shadows " + Scene() + ": hidden " + DiagFlags.F(PerfCrowdShadow.HiddenTime, 1) + " s of the last 10, " + PerfCrowdShadow.Switches + " switches, " + PerfCrowdShadow.Hidden + " shadows hidden");
                PerfCrowdShadow.HiddenTime = 0f;
                PerfCrowdShadow.Hidden = PerfCrowdShadow.Switches = 0;
                if (PerfCrowdCast.Cast + PerfCrowdCast.Reused > 0)
                    Debug.Log("MRB_CROWD cast-reuse " + Scene() + ": per frame cast=" + DiagFlags.F((double)PerfCrowdCast.Cast / Math.Max(1, frames), 1) +
                              " reused=" + DiagFlags.F((double)PerfCrowdCast.Reused / Math.Max(1, frames), 1) + " walls_made=" + PerfCrowdCast.SpawnedWalls);
                PerfCrowdCast.Cast = PerfCrowdCast.Reused = 0;
                if (PerfCrowdWall.Cast + PerfCrowdWall.Skipped > 0)
                    Debug.Log("MRB_CROWD wall-cast " + Scene() + ": per frame cast=" + DiagFlags.F((double)PerfCrowdWall.Cast / Math.Max(1, frames), 1) +
                              " skipped=" + DiagFlags.F((double)PerfCrowdWall.Skipped / Math.Max(1, frames), 1) + " colliders=" + PerfCrowdWall.Count +
                              " checked=" + DiagFlags.F((double)PerfCrowdWall.Checked / Math.Max(1, frames), 1) + " reread=" + DiagFlags.F((double)PerfCrowdWall.Reread / Math.Max(1, frames), 1) + " frame_reads=" + DiagFlags.F((double)PerfCrowdWall.FrameReads / Math.Max(1, frames), 2) +
                              " boxes=" + DiagFlags.F((double)PerfCrowdWall.FrameBoxes / Math.Max(1, frames), 1) +
                              (PerfCrowdWall.Missed > 0 ? " check_missed=" + PerfCrowdWall.Missed : ""));
                PerfCrowdWall.Cast = PerfCrowdWall.Skipped = PerfCrowdWall.Reread = PerfCrowdWall.Checked = PerfCrowdWall.FrameReads = PerfCrowdWall.FrameBoxes = 0;
                if (PerfPhysicsCrowd.BatchTaken + PerfPhysicsCrowd.BatchFrames + PerfPhysicsCrowd.BatchWoken > 0)
                    Debug.Log("MRB_CROWD anim-batch " + Scene() + ": per frame held=" + PerfPhysicsCrowd.BatchOwned + " run=" + DiagFlags.F((double)PerfPhysicsCrowd.BatchFrames / Math.Max(1, frames), 1) +
                              " taken=" + PerfPhysicsCrowd.BatchTaken + " woken=" + PerfPhysicsCrowd.BatchWoken + " (last 10 s)");
                PerfPhysicsCrowd.BatchTaken = PerfPhysicsCrowd.BatchFrames = PerfPhysicsCrowd.BatchWoken = 0;
                if (PerfCrowdEnemies.Found + PerfCrowdEnemies.Kept > 0)
                    Debug.Log("MRB_CROWD enemy-count " + Scene() + ": per frame searched=" + DiagFlags.F((double)PerfCrowdEnemies.Found / Math.Max(1, frames), 1) +
                              " kept=" + DiagFlags.F((double)PerfCrowdEnemies.Kept / Math.Max(1, frames), 1));
                PerfCrowdEnemies.Found = PerfCrowdEnemies.Kept = 0;
                frames = 0;
            }
            if (!Platform.Vita || Time.unscaledTime < nextLive) return;
            nextLive = Time.unscaledTime + 2f;
            try
            {
                string text = PerfLive.PerfText();
                if (text == liveText) return;
                liveText = text;
                string[] words = text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (Array.IndexOf(words, "-mrb-anim-hash") < 0 && Array.IndexOf(words, "-mrb-weapon-rest") < 0 && Array.IndexOf(words, "-mrb-xf-same") < 0 &&
                    Array.IndexOf(words, "-mrb-cast-reuse") < 0 && Array.IndexOf(words, "-mrb-crowd-ko") < 0 &&
                    Array.IndexOf(words, "-mrb-crowd-hz") < 0 && Array.IndexOf(words, "-mrb-wall-cast") < 0 && Array.IndexOf(words, "-mrb-anim-batch") < 0 && Array.IndexOf(words, "-mrb-enemy-count") < 0) return;
                current = Read(words, current, false);
                altBase = null;
                Apply(current, "live (perf.txt)");
            }
            catch (Exception exception)
            {
                Debug.Log("MRB_CROWD live read failed: " + exception.Message);
            }
        }

        void FixedUpdate()
        {
            PerfCrowdProfile.FrameStart(false);
        }

        // The active scene's name with _ for spaces, made again only when the active scene changes (its handle).
        static int sceneHandle;
        static string sceneName = "";

        static string Scene()
        {
            UnityEngine.SceneManagement.Scene active = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            int handle = active.GetHashCode();
            if (handle != sceneHandle || sceneName.Length == 0)
            {
                sceneHandle = handle;
                sceneName = active.name.Replace(' ', '_');
            }
            return sceneName;
        }

        // -mrb-crowd-alt: a, b (or b1), a, b2, ... every s seconds while a level plays.
        Settings altBase;
        float altNext;
        int altStep, altVariant;
        string altScene;

        // -mrb-crowd-hz-load <fps>|game: while the frame rate stays below fps (a 1-s average, for 1 s), the fixed step runs at 30 Hz
        // (PerfPhysicsStep.ForceHz, the same as -mrb-fixed-hz 30 with the game's per-step deltas scaled); back to the scene's
        // rate once it stays above 55 fps for 3 s, and never sooner than 5 s after a change. Off in Menu/Loading. A heavy
        // fight then runs fewer fixed steps a frame; a calm stretch near 60 fps keeps the game's 50 Hz. MRB_CROWD hz-load lines.
        static int hzLoad, hzFixed;
        static int loadedHz;
        float loadAvg = 1f / 60f, loadBelow, loadSevere, loadMid, loadAbove, loadSince, loadStart;
        int loadEpoch = -1;

        void LoadTick()
        {
            if (hzLoad <= 0 || hzFixed > 0)
            {
                if (loadedHz != 0 && hzFixed <= 0) { loadedHz = 0; PerfPhysicsStep.ForceHz(0); }
                return;
            }
            string scene = Scene();
            bool level = scene.StartsWith("Level_") || scene.StartsWith("Survival_");
            // A level's first seconds (its start and each checkpoint restart: PerfFind.LevelEpoch) have the load's long frames.
            if (PerfFind.LevelEpoch != loadEpoch) { loadEpoch = PerfFind.LevelEpoch; loadStart = Time.realtimeSinceStartup; }
            if (Time.realtimeSinceStartup - loadStart < 3f) { loadBelow = loadSevere = loadMid = loadAbove = 0f; return; }
            float dt = Time.unscaledDeltaTime;
            if (!level || dt <= 0f || dt > 0.5f)
            {
                if (!level && loadedHz != 0) { loadedHz = 0; PerfPhysicsStep.ForceHz(0); Debug.Log("MRB_CROWD hz-load off (" + scene + ")"); }
                loadBelow = loadSevere = loadMid = loadAbove = 0f;
                return;
            }
            loadAvg += (dt - loadAvg) * Mathf.Min(1f, dt);
            float fps = 1f / loadAvg, now = Time.realtimeSinceStartup;
            float severeAt = Mathf.Min(42f, hzLoad - 10f);
            float midAt = severeAt + 5f;
            float backAt = Mathf.Max(55f, hzLoad + 3f);
            loadBelow = fps < hzLoad ? loadBelow + dt : 0f;
            loadSevere = severeAt > 0f && fps < severeAt ? loadSevere + dt : 0f;
            loadMid = fps > midAt ? loadMid + dt : 0f;
            loadAbove = fps > backAt ? loadAbove + dt : 0f;
            if (now - loadSince < 4f) return;
            if (loadedHz != 24 && loadSevere >= 1.5f)
            {
                loadedHz = 24;
                loadSince = now;
                PerfPhysicsStep.ForceHz(24);
                Debug.Log("MRB_CROWD hz-load 24 at " + fps.ToString("F1") + " fps in " + scene);
            }
            else if (loadedHz == 0 && loadBelow >= 1f)
            {
                loadedHz = 30;
                loadSince = now;
                PerfPhysicsStep.ForceHz(30);
                Debug.Log("MRB_CROWD hz-load 30 at " + fps.ToString("F1") + " fps in " + scene);
            }
            else if (loadedHz == 24 && loadMid >= 2f)
            {
                loadedHz = 30;
                loadSince = now;
                PerfPhysicsStep.ForceHz(30);
                Debug.Log("MRB_CROWD hz-load 30 (from 24) at " + fps.ToString("F1") + " fps in " + scene);
            }
            else if (loadedHz != 0 && loadAbove >= 3f)
            {
                loadedHz = 0;
                loadSince = now;
                PerfPhysicsStep.ForceHz(0);
                Debug.Log("MRB_CROWD hz-load back at " + fps.ToString("F1") + " fps in " + scene);
            }
        }

        // -mrb-crowd-ab <s> -mrb-crowd-ab-b <variant|variant...>: every s seconds in a level (from 20 s in), time stopped and
        // the same moment photographed with the settings in force (<shots>/crowd-ab-<n>-a-<scene>) and with each variant
        // (-b<k>-), as PerfLights' -mrb-light-ab does for the lighting. For the visual options (-mrb-crowd-ko shadows).
        float nextAb;
        bool abRunning;
        int abCount;

        void AbTick()
        {
            if (abEvery <= 0f || abRunning) return;
            string scene = Scene();
            if (!scene.StartsWith("Level_") && !scene.StartsWith("Survival_")) { nextAb = 0f; return; }
            float now = Time.realtimeSinceStartup;
            if (nextAb == 0f) nextAb = now + 20f;
            if (now < nextAb) return;
            nextAb = now + abEvery;
            StartCoroutine(Ab(scene));
        }

        System.Collections.IEnumerator Ab(string scene)
        {
            abRunning = true;
            string[] variants = (Platform.Value("-mrb-crowd-ab-b") ?? "").Split('|');
            Settings before = current;
            float scale = Time.timeScale;
            Time.timeScale = 0f;
            string name = "crowd-ab-" + (++abCount).ToString("D2") + "-";
            for (int i = 0; i < 4; i++) yield return null;
            DiagShots.Take(name + "a-" + scene, "read");
            for (int v = 0; v < variants.Length; v++)
            {
                for (int i = 0; i < 4; i++) yield return null;
                Settings b = Read(variants[v].Replace(',', ' ').Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries), before, false);
                Set(b);
                PerfCrowdKo.Frame();
                for (int i = 0; i < 6; i++) yield return null;
                DiagShots.Take(name + (variants.Length > 1 ? "b" + (v + 1) : "b") + "-" + scene, "read");
                for (int i = 0; i < 4; i++) yield return null;
                Set(before);
            }
            Time.timeScale = scale;
            abRunning = false;
            Debug.Log("MRB_CROWD ab " + name + " " + variants.Length + " variants");
        }

        void Alternate()
        {
            float every = altEvery;
            if (every <= 0f) return;
            string scene = Scene();
            bool level = scene.StartsWith("Level_") || scene.StartsWith("Survival_");
            if (!level)
            {
                if (altBase != null) { current = altBase; altBase = null; Apply(current, "alt end"); }
                altScene = null;
                return;
            }
            if (scene != altScene)
            {
                altScene = scene;
                altNext = Time.realtimeSinceStartup + every;
                altStep = 0;
                altVariant = 0;
                return;
            }
            if (Time.realtimeSinceStartup < altNext) return;
            altNext = Time.realtimeSinceStartup + every;
            string[] variants = (Platform.Value("-mrb-crowd-alt-b") ?? "").Split('|');
            if (altStep++ % 2 == 0)
            {
                altBase = current;
                string[] words = variants[altVariant % variants.Length].Replace(',', ' ').Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                Settings b = Read(words, current, false);
                Set(b);
                Debug.Log("MRB_CROWD alt " + (variants.Length > 1 ? "b" + (altVariant % variants.Length + 1) : "b") + " " + b.Text());
                altVariant++;
            }
            else if (altBase != null)
            {
                Set(altBase);
                altBase = null;
                Debug.Log("MRB_CROWD alt a " + current.Text());
            }
        }
    }
}
