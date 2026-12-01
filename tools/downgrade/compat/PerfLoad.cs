using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;
using Object = UnityEngine.Object;
using Stopwatch = System.Diagnostics.Stopwatch;

// Level loads (docs/loading.md). The game loads a level in two steps: GameManager.LoadLevel(name) loads the small
// Loading scene in Single mode (which destroys the old scene and runs Resources.UnloadUnusedAssets), and the
// Loading scene's GameLoader loads the level with SceneManager.LoadSceneAsync(name, Additive), lets it activate
// once its progress reaches 0.9, merges the Loading scene into it and waits for PRESS START. A checkpoint restart
// (death) and the menu take the same path. The rewriter (rewriter/PerfLoadPasses.cs) adds the hooks:
// GameManager.LoadLevel -> Hold(name, with_loading) first (it can return from LoadLevel) then Requested(name),
// GameLoader.Awake -> LoaderAwake(), the LoadSceneAsync call ->
// Track(op), GameManager.InitAwake's end -> SceneAwake(scene), GameManager.InitStart's start -> SceneStarted().
// Flags (ux0:data/MRB/args.txt on the PS Vita):
//   -mrb-load-priority low|belownormal|normal|high|game
//        Application.backgroundLoadingPriority from LoadLevel to the scene's InitStart, then the game's value
//        again. It is how much main-thread time per frame Unity gives the integration of loaded objects
//        (Low 2 ms, BelowNormal 4, Normal 10, High 50). PS Vita default: high (harmless, its own effect not
//        separated on the console yet: the PS Vita player reads the property back as 74 or 96).
//   -mrb-load-upload-slice <ms>|game, -mrb-load-upload-buffer <MB>|game
//        QualitySettings.asyncUploadTimeSlice and asyncUploadBufferSize from LoadLevel to InitStart, then the
//        game's values again (2 ms and 4 MB in every quality level of this project). Unity 5.3 reads the textures
//        of a loading scene from the .resS files through a ring buffer of that size and uploads at most that many
//        ms of them a frame. On the console 16 ms / 16 MB changed no load time measurably (docs/loading.md) and the
//        bigger buffer is 12 MB more at the load's lowest free memory, so the default is the game's on every
//        platform.
//   -mrb-load-keep off|same|table|all
//        same:  a reload of the scene that is running (a checkpoint restart after a death, a retry) keeps every
//               loaded texture alive through the Single load's UnloadUnusedAssets, so they aren't read again.
//        table: same, and a load of another scene keeps the loaded textures that scene also uses, by name
//               (PerfLoadTable.cs, generated from the build: textures that two or more scenes load). The kept
//               set is exact, but on the console it left 8-24 MB less free main memory in the next level (the
//               kept textures stay where they were in CDRAM, and more of the new ones spill to main memory) for
//               loads 14% shorter (docs/loading.md), so it isn't the default.
//        all:   every load keeps every object the old scene had until the new one has woken (what the new one
//               doesn't use is freed at the next scene change). Memory: old and new scene at once. For measuring what
//               re-reading costs, not for play.
//        The kept references are dropped once the new scene has woken (GameManager.InitAwake).
//        PS Vita default: same.
//   -mrb-load-resident on|boot|off
//        on: once a level has woken, the Resources prefabs the game loads in every level stay loaded for good:
//        PlayerUI and BloodEmitter (GameManager.InitAwake instantiates them in each level) and GroundImpact and
//        Bodies/* (Character loads them on hits; without this the first hit of a level reads them from the memory
//        card, mid-play). About 1,200 objects and 3 MB. boot: the same, loaded in the background (Resources.LoadAsync)
//        from the menu's first frame on, so the first level's GameManager.Awake doesn't wait either (build 24: menu -> 1-1 12.6 s against 24.7 s,
//        the menu up at the same time). PS Vita default: boot.
//   -mrb-load-resident-delay <s>   boot's loads start s seconds after the menu's first frame (default 5: at 0 the
//        title screen froze 8.5 s waiting for them).
//   -mrb-load-hold on|game    GameManager.LoadLevel waits, with the frames running, while a background load of the
//        port's own is still reading (the fighters' preloads, Characters; boot's resident loads), then makes the
//        game's call. Its Single load of the Loading scene is synchronous, and a synchronous load in Unity 5.3 waits
//        for every queued asynchronous one, so START froze the menu for what was left of them. At most
//        30 s (HoldLimit). PS Vita default: on.
//   -mrb-load-hold-min <s>    a test: every LoadLevel from the menu is held at least s seconds (with -mrb-load-hold
//        on), reading or not, to check the menu while held.
//   -mrb-load-cams on|game    canvases let go of destroyed cameras (ClearDeadCameras, DestroyCamera below).
//        PS Vita default: on.
//   -mrb-load-warmup on|off   Shader.WarmupAllShaders() when the new scene has woken, behind the loading screen.
//   -mrb-load-trace           MRB_LOADT lines: the load's steps with times and free memory, each frame over
//                             100 ms with the load's progress, gaps over 250 ms between marks on the main thread
//                             (frame parts, the game's Awake/OnEnable/Start), the scripts' Awake/OnEnable/Start
//                             time while loading, and a summary per load.
//   -mrb-load-iotest          once, 3 s after the start: the memory card's read speed (MRB_IOTEST lines).
//   -mrb-load-reload <s>      a test: s seconds after a level starts, the game's death restart
//                             (GameManager.MissionFailed -> ReloadLevel: the players' weapons dropped, their controls
//                             locked and coroutines stopped, a 1 s fade, then LoadLevel(current_scene)), up to 3 times
//                             a run, to time a reload (-mrb-load-keep same). It called LoadLevel(current_scene) alone
//                             before, which skipped that cleanup: the players, which survive the load, kept the
//                             unloaded scene's weapons, and Weapon.LateUpdate and the players' weapon code threw
//                             NullReferenceExceptions for seconds after the reload (21 in build 19's first reload in
//                             Vita3K; 1,138 on the PC copy with no other flag).
// Off the PS Vita every default is the game's (nothing changes); the flags still work there.
namespace MrbCompat
{
    // A class of its own without a static constructor: the rewritten Awake/OnEnable/Start read On.
    public static class PerfLoadGate
    {
        public static bool On;
    }

    public static class PerfLoad
    {
        const double GapMs = 250, HitchMs = 100;

        static bool installed, trace, warmup;
        static string residentMode = "off";
        static List<Object> residents;
        static readonly string[] ResidentPaths = { "PlayerUI", "BloodEmitter", "GroundImpact" };
        const string ResidentFolder = "Bodies";
        static readonly string[] ResidentBodies = { "Bodies/HandPrefab", "Bodies/LegPrefab", "Bodies/BodyPrefab" };
        static PerfLoadRunner runner;
        static bool residentsPending, residentsReading;
        static bool hold, holding, resuming;
        static double heldFrom = -1;
        const float HoldLimit = 30f;
        static float holdMin;
        // -mrb-load-resident-delay <s>: boot's loads start this long after the menu's first frame. Started on the next
        // frame (0), they froze the title screen 8.5 s: something in the menu's second frame loads synchronously and
        // waited for PlayerUI (8.5-8.9 s of the 12 s). 5 s later the title, START and STORY ran with no frame over
        // 100 ms while they loaded (work/sp/t0.log, t5.log, 2026-11-27). Default 5.
        static float residentDelay = 5f;
        static string priorityMode = "game", keepMode = "off";
        static ThreadPriority gamePriority;
        static bool priorityChanged;
        static int uploadSlice = -1, uploadBuffer = -1, gameSlice, gameBuffer;
        static bool uploadChanged;

        static readonly Stopwatch clock = Stopwatch.StartNew();
        static string current = "", from = "", to = "";
        static bool loading;
        static double tRequest = -1, tLoader = -1, tAsync = -1, tActivation = -1, tAwake = -1;
        static AsyncOperation operation;
        static string usedPriority = "game";
        static float lastProgress = -1;
        static double lastProgressAt;
        static List<Object> kept;
        static int awakeFramesLeft;
        static float reloadAfter = -1, startedAt = -1;
        static int reloadsLeft = 3;

        // Frames of each step: request -> Loading scene, async (to activation), activation (to InitAwake),
        // after (to InitStart).
        static readonly string[] Steps = { "unload", "async", "activate", "after" };
        static readonly int[] stepFrames = new int[4], stepHitches = new int[4];
        static readonly double[] stepMax = new double[4], stepHitchMs = new double[4];

        static string lastMark = "";
        static double lastMarkAt;
        static float lastMarkProgress = -1;

        internal static double Now
        {
            get { return clock.Elapsed.TotalMilliseconds; }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        public static void Install()
        {
            if (installed) return;
            installed = true;
            try
            {
                priorityMode = Platform.Value("-mrb-load-priority") ?? (Platform.Vita ? "high" : "game");
                keepMode = Platform.Value("-mrb-load-keep") ?? (Platform.Vita ? "same" : "off");
                warmup = (Platform.Value("-mrb-load-warmup") ?? "off") == "on";
                residentMode = Platform.Value("-mrb-load-resident") ?? (Platform.Vita ? "boot" : "off");
                hold = (Platform.Value("-mrb-load-hold") ?? (Platform.Vita ? "on" : "game")) == "on";
                cams = (Platform.Value("-mrb-load-cams") ?? (Platform.Vita ? "on" : "game")) == "on";
                holdMin = DiagFlags.Number("-mrb-load-hold-min", 0f);
                float delay;
                if (float.TryParse(Platform.Value("-mrb-load-resident-delay") ?? "", NumberStyles.Float, CultureInfo.InvariantCulture, out delay) && delay >= 0f)
                    residentDelay = delay;
                uploadSlice = Setting("-mrb-load-upload-slice", -1, 1, 33);
                uploadBuffer = Setting("-mrb-load-upload-buffer", -1, 2, 128);
                trace = Array.IndexOf(Platform.Args, "-mrb-load-trace") >= 0;
                bool iotest = Array.IndexOf(Platform.Args, "-mrb-load-iotest") >= 0;
                float reload;
                if (float.TryParse(Platform.Value("-mrb-load-reload") ?? "", NumberStyles.Float, CultureInfo.InvariantCulture, out reload) && reload > 0f)
                    reloadAfter = reload;
                gamePriority = Application.backgroundLoadingPriority;
                var host = new GameObject("MrbPerfLoad");
                host.hideFlags = HideFlags.HideAndDontSave;
                Object.DontDestroyOnLoad(host);
                runner = host.AddComponent<PerfLoadRunner>();
                if (trace) PerfLoadTimes.LoadNames();
                if (iotest) runner.StartCoroutine(PerfLoadIo.Run());
                Debug.Log("MRB_LOADT settings: priority " + priorityMode + " (game's " + gamePriority + ") keep " + keepMode + " warmup " +
                          (warmup ? "on" : "off") + " resident " + residentMode + " hold " + (hold ? "on" : "game") + " cams " + (cams ? "on" : "game") +
                          " upload_slice " + (uploadSlice > 0 ? uploadSlice + " ms" : "game") + " upload_buffer " + (uploadBuffer > 0 ? uploadBuffer + " MB" : "game") +
                          " (game's " + QualitySettings.asyncUploadTimeSlice + " ms, " + QualitySettings.asyncUploadBufferSize + " MB)" + " trace " + (trace ? "on" : "off") + (iotest ? " iotest" : ""));
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_LOADT install failed: " + exception);
            }
        }

        // ---- hooks from the game ----------------------------------------------------------------------------

        // GameManager.LoadLevel(name, with_loading), before every other hook in it: true returns from it at once,
        // and the call is made again once the port's background loads have read (-mrb-load-hold).
        public static bool Hold(string scene, bool withLoading)
        {
            Install();
            if (resuming)
            {
                // The held call: what finished reading meanwhile moves to the loaded prefabs, and the fighters no player
                // chose go before the Single load (the choice can't change while held: MenuHeld).
                resuming = false;
                Characters.Trim(current, scene ?? "");
                return false;
            }
            if (holding)
            {
                // Called again while held: the latest call wins.
                heldScene = scene;
                heldWithLoading = withLoading;
                Debug.Log("MRB_LOADT hold: LoadLevel(" + Name(scene) + ") again while held");
                return true;
            }
            try
            {
                // The test flags' PlayerPrefs (-mrb-chars-cycle, -mrb-chars-bot) first, so Trim sees the final choice;
                // once per LoadLevel, held or not (it was a hook of LoadLevel's own before).
                Characters.TestBot(scene);
                Characters.Trim(current, scene ?? "");
                bool test = holdMin > 0f && current == "Menu";
                if (!hold || runner == null || !(Characters.Reading || residentsReading || test)) return false;
                holding = true;
                heldFrom = Now;
                heldScene = scene;
                heldWithLoading = withLoading;
                Debug.Log("MRB_LOADT t=" + F(Time.realtimeSinceStartup, 2) + " hold " + Name(current) + " -> " + Name(scene) + ": waiting for " +
                          (Characters.Reading ? "the fighters' preload" : "") + (Characters.Reading && residentsReading ? " and " : "") +
                          (residentsReading ? "the resident loads" : "") + (test ? " (test: at least " + F(holdMin, 1) + " s)" : "") + Memory());
                runner.StartCoroutine(HoldThenLoad());
                return true;
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_LOADT hold failed: " + exception);
                holding = false;
                return false;
            }
        }

        static string heldScene;
        static bool heldWithLoading;

        // Menu.Update starts with "if (PerfLoad.MenuHeld()) return;": while a LoadLevel is held the menu takes no
        // input (it reads Rewired itself), so a press can't undo the choice (Circle: PlayerPrefs Player<n> = -1, or
        // back a screen) or add a bot under the load the player started. Its Animators and coroutines run on.
        public static bool MenuHeld()
        {
            return holding;
        }

        // How long the LoadLevel being made now was held, in ms (0 for one that wasn't): DiagLevels.LoadStarted counts
        // the harness's MRB_LOAD and MRB_START from the game's first call.
        public static double HeldMs()
        {
            return heldFrom >= 0 ? Now - heldFrom : 0;
        }

        static IEnumerator HoldThenLoad()
        {
            float until = Time.realtimeSinceStartup + HoldLimit, least = Time.realtimeSinceStartup + (current == "Menu" ? holdMin : 0f);
            while ((Characters.Reading || residentsReading || Time.realtimeSinceStartup < least) && Time.realtimeSinceStartup < until) yield return null;
            Debug.Log("MRB_LOADT t=" + F(Time.realtimeSinceStartup, 2) + " hold done after " + Ms(Now - heldFrom) + " ms" +
                      (Characters.Reading || residentsReading ? " (limit reached, still reading)" : ""));
            holding = false;
            resuming = true;
            try
            {
                DiagGame.CallStatic("GameManager", "LoadLevel", heldScene, heldWithLoading);
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_LOADT hold: LoadLevel(" + Name(heldScene) + ") failed: " + exception);
            }
            finally
            {
                resuming = false;
                heldFrom = -1;
            }
        }

        // GameManager.LoadLevel(name, with_loading), at its start. The Single load of the Loading scene (or of the
        // scene itself for the three cinematics) happens at this frame's end.
        public static void Requested(string scene)
        {
            Install();
            try
            {
                from = current;
                to = scene ?? "";
                loading = true;
                // A held call counts from the game's first call (Hold).
                tRequest = heldFrom >= 0 ? heldFrom : Now;
                tLoader = tAsync = tActivation = tAwake = -1;
                operation = null;
                lastProgress = -1;
                awakeFramesLeft = 0;
                for (int i = 0; i < Steps.Length; i++) { stepFrames[i] = stepHitches[i] = 0; stepMax[i] = stepHitchMs[i] = 0; }
                SetPriority();
                SetUpload();
                Keep();
                if (trace)
                {
                    PerfLoadTimes.Reset();
                    PerfLoadGate.On = true;
                    lastMarkAt = 0;
                    Mark("request");
                    Line("request " + Name(from) + " -> " + Name(to) + Memory());
                }
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_LOADT request failed: " + exception);
            }
        }

        // -mrb-load-cams on|game (PS Vita default on). A Screen Space - Camera canvas whose camera was destroyed
        // makes Unity look the camera up in the PersistentManager each frame (PPtr<Camera> -> ReadObject), and that
        // waits on the manager's lock whenever a background load holds it. The 2026-11-27 stall sample caught the
        // main thread there for a 5 s frame (UI::Canvas::UpdateCanvasRectTransform -> PPtr<Camera>::operator
        // Camera* -> PersistentManager::ReadObject -> Mutex::Lock). Two such canvases are the game's:
        // - Toolbox's (_Global, kept over loads) takes Camera.main at each scene's launch, so on the loading screen
        //   it points at the old scene's camera;
        // - GameLoader destroys LoadingCamera, waits a frame, then gives its canvas Camera.main; canvases that
        //   took Camera.main while LoadingCamera was it keep the dead reference.
        // on: those references become null (no lookup), on the Loading scene's Awake and when GameLoader destroys
        // LoadingCamera (DestroyCamera). Such a canvas draws as Screen Space - Overlay either way (a null or a
        // destroyed camera), so nothing on screen changes. game: the references stay.
        static bool cams;

        static void ClearDeadCameras(string where)
        {
            if (!cams) return;
            double start = Now;
            var names = new List<string>();
            foreach (Canvas canvas in Object.FindObjectsOfType<Canvas>())
            {
                if (canvas.renderMode == RenderMode.ScreenSpaceOverlay || canvas.worldCamera != null) continue;
                canvas.worldCamera = null;
                names.Add(canvas.name);
            }
            if (names.Count > 0 || trace)
                Debug.Log("MRB_LOADT cams " + where + ": " + names.Count + " canvases' destroyed camera cleared (" + string.Join(", ", names.ToArray()) + ", " +
                          Ms(Now - start) + " ms)");
        }

        // GameLoader.LoadNewScene's Object.Destroy(GameObject.Find("LoadingCamera")) (both): the canvases that
        // use that camera let go of it first.
        public static void DestroyCamera(Object target)
        {
            try
            {
                var go = target as GameObject;
                if (cams && go != null)
                {
                    Camera[] cameras = go.GetComponentsInChildren<Camera>(true);
                    var names = new List<string>();
                    if (cameras.Length > 0)
                        foreach (Canvas canvas in Object.FindObjectsOfType<Canvas>())
                        {
                            if (canvas.renderMode == RenderMode.ScreenSpaceOverlay) continue;
                            Camera used = canvas.worldCamera;
                            if (used == null || Array.IndexOf(cameras, used) < 0) continue;
                            canvas.worldCamera = null;
                            names.Add(canvas.name);
                        }
                    if (names.Count > 0 || trace)
                        Debug.Log("MRB_LOADT cams " + go.name + " destroyed: " + names.Count + " canvases let go of it (" + string.Join(", ", names.ToArray()) + ")");
                }
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_LOADT cams failed: " + exception);
            }
            Object.Destroy(target);
        }

        // GameLoader.Awake: the Loading scene is up (the old scene is gone, unused assets unloaded).
        public static void LoaderAwake()
        {
            try
            {
                ClearDeadCameras("loader.Awake");
                Characters.ResetResident();  // the Single load has unloaded what nothing references
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_LOADT cams failed: " + exception);
            }
            if (!loading) return;
            tLoader = Now;
            if (trace)
            {
                Mark("loader.Awake");
                Line("loading_scene " + Ms(tLoader - tRequest) + " ms after the request" + Memory());
            }
        }

        // The value of GameLoader's SceneManager.LoadSceneAsync(level, Additive) call.
        public static AsyncOperation Track(AsyncOperation op)
        {
            // The chosen fighters load behind the level, not from GameLoader.Awake: there the Loading scene's own
            // load was still running, and a synchronous load waits for every queued async one, so the first frame
            // of the loading screen waited 9 s for the fighter (Tutorial, 2026-11-27).
            Characters.Preload(to);
            if (!loading) return op;
            operation = op;
            tAsync = Now;
            lastProgress = op != null ? op.progress : -1;
            lastProgressAt = tAsync;
            if (trace)
            {
                Mark("LoadSceneAsync");
                Line("async_started " + Ms(tAsync - tRequest) + " ms after the request");
            }
            return op;
        }

        // GameManager.InitAwake, at its end: the new scene's objects are awake (the activation frame).
        public static void SceneAwake(string scene)
        {
            Install();  // the first scene's InitAwake comes before AfterSceneLoad
            if (scene != null) current = scene;
            if (residentMode == "boot") HoldResidents(scene);
            if (!loading) return;
            tAwake = Now;
            if (tActivation < 0) tActivation = tAwake;  // allowed and activated within one frame
            if (trace)
            {
                Mark("InitAwake");
                Line("awake " + Name(scene) + " " + Ms(tAwake - tRequest) + " ms after the request" +
                     (tActivation >= 0 ? ", " + Ms(tAwake - tActivation) + " ms after activation was allowed" : "") + Memory());
            }
            Release();
            HoldResidents(scene);
            if (warmup)
            {
                double start = Now;
                Shader.WarmupAllShaders();
                Line("warmup " + Ms(Now - start) + " ms (Shader.WarmupAllShaders)");
            }
            awakeFramesLeft = 3;
        }

        // GameManager.InitStart, at its start: play begins (after PRESS START), or a checkpoint restart.
        public static void SceneStarted()
        {
            startedAt = Time.realtimeSinceStartup;
            if (!loading) return;
            loading = false;
            RestorePriority();
            RestoreUpload();
            if (keepMode != "off") Release();
            if (!trace) return;
            double end = Now;
            PerfLoadGate.On = false;
            string steps = "";
            for (int i = 0; i < Steps.Length; i++)
                steps += " " + Steps[i] + "_frames=" + stepFrames[i] + " " + Steps[i] + "_hitches=" + stepHitches[i] + " " + Steps[i] + "_hitch_ms=" +
                         Ms(stepHitchMs[i]) + " " + Steps[i] + "_max=" + Ms(stepMax[i]);
            Line("summary " + Name(from) + " -> " + Name(to) +
                 " unload_ms=" + Span(tRequest, tLoader) + " to_async_ms=" + Span(tLoader, tAsync) + " async_ms=" + Span(tAsync, tActivation) +
                 " activation_ms=" + Span(tActivation, tAwake) + " after_ms=" + Span(tAwake, end) + " total_ms=" + Span(tRequest, end) +
                 " priority=" + usedPriority + " keep=" + keepMode + " upload=" + (uploadSlice > 0 ? uploadSlice.ToString() : "game") + "/" +
                 (uploadBuffer > 0 ? uploadBuffer.ToString() : "game") + steps);
            PerfLoadTimes.Report();
        }

        // ---- per frame (PerfLoadRunner) ----------------------------------------------------------------------

        internal static void Frame(double ms)
        {
            if (!loading && awakeFramesLeft <= 0) return;
            int step = tLoader < 0 && tAsync < 0 && tAwake < 0 ? 0 : tAwake >= 0 ? 3 : tActivation >= 0 ? 2 : 1;
            stepFrames[step]++;
            if (ms > stepMax[step]) stepMax[step] = ms;
            if (ms >= HitchMs)
            {
                stepHitches[step]++;
                stepHitchMs[step] += ms;
            }
            float progress = operation != null ? operation.progress : -1;
            if (operation != null && tActivation < 0 && tAwake < 0 && operation.allowSceneActivation)
            {
                tActivation = Now;
                if (trace) Line("activation_allowed " + Ms(tActivation - tRequest) + " ms after the request, progress " + F(progress, 3));
            }
            if (trace)
            {
                if (ms >= HitchMs || awakeFramesLeft > 0)
                    Line("frame ms=" + Ms(ms) + " step=" + Steps[step] + " progress=" + F(lastProgress, 3) + "->" + F(progress, 3) +
                         (awakeFramesLeft > 0 ? " after_awake=" + (4 - awakeFramesLeft) : ""));
                if (progress >= 0 && progress - lastProgress >= 0.1f)
                {
                    Line("progress " + F(progress, 3) + " at " + Ms(Now - tRequest) + " ms (" + Ms(Now - lastProgressAt) + " ms for the last " +
                         F(progress - Math.Max(0f, lastProgress), 3) + ")");
                    lastProgressAt = Now;
                    lastProgress = progress;
                }
            }
            if (awakeFramesLeft > 0) awakeFramesLeft--;
        }

        // A point the main thread passed: a time gap from the last one over GapMs is logged with both ends.
        public static void Mark(string where)
        {
            double now = Now;
            if (!trace || (!loading && awakeFramesLeft <= 0)) return;
            float progress = operation != null ? operation.progress : -1;
            if (lastMarkAt > 0 && now - lastMarkAt >= GapMs)
                Line("gap ms=" + Ms(now - lastMarkAt) + " after=" + lastMark + " before=" + where +
                     (operation != null ? " progress=" + F(lastMarkProgress, 3) + "->" + F(progress, 3) : "") + Memory());
            lastMark = where;
            lastMarkAt = now;
            lastMarkProgress = progress;
        }

        // -mrb-load-reload: the running level restarts as after a death (GameManager.MissionFailed).
        internal static void CheckReload()
        {
            if (reloadAfter <= 0f || reloadsLeft <= 0 || loading || startedAt < 0f || Time.realtimeSinceStartup - startedAt < reloadAfter) return;
            if (!(current.StartsWith("Level ") || current.StartsWith("Survival ") || current == "Tutorial")) return;
            reloadsLeft--;
            startedAt = -1f;
            Debug.Log("MRB_LOADT reload test: GameManager.MissionFailed() in " + Name(current));
            try
            {
                DiagGame.CallStatic("GameManager", "MissionFailed");
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_LOADT reload test failed: " + exception);
            }
        }

        internal static bool Tracing
        {
            get { return trace && (loading || awakeFramesLeft > 0); }
        }

        // ---- the settings ------------------------------------------------------------------------------------

        static void SetPriority()
        {
            ThreadPriority wanted;
            switch (priorityMode)
            {
                case "low": wanted = ThreadPriority.Low; break;
                case "belownormal": wanted = ThreadPriority.BelowNormal; break;
                case "normal": wanted = ThreadPriority.Normal; break;
                case "high": wanted = ThreadPriority.High; break;
                default: usedPriority = Application.backgroundLoadingPriority + " (game)"; return;
            }
            if (!priorityChanged) gamePriority = Application.backgroundLoadingPriority;
            Application.backgroundLoadingPriority = wanted;
            usedPriority = wanted.ToString();
            priorityChanged = true;
        }

        static void SetUpload()
        {
            if (uploadSlice <= 0 && uploadBuffer <= 0) return;
            if (!uploadChanged)
            {
                gameSlice = QualitySettings.asyncUploadTimeSlice;
                gameBuffer = QualitySettings.asyncUploadBufferSize;
            }
            if (uploadSlice > 0) QualitySettings.asyncUploadTimeSlice = uploadSlice;
            if (uploadBuffer > 0) QualitySettings.asyncUploadBufferSize = uploadBuffer;
            uploadChanged = true;
        }

        static void RestoreUpload()
        {
            if (!uploadChanged) return;
            QualitySettings.asyncUploadTimeSlice = gameSlice;
            QualitySettings.asyncUploadBufferSize = gameBuffer;
            uploadChanged = false;
        }

        // A flag's number within [min, max], "game" (-1), or the fallback.
        static int Setting(string flag, int fallback, int min, int max)
        {
            string word = Platform.Value(flag);
            if (word == null) return fallback;
            if (word == "game") return -1;
            int value;
            return int.TryParse(word, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? Math.Max(min, Math.Min(max, value)) : fallback;
        }

        static void RestorePriority()
        {
            if (!priorityChanged) return;
            // The PS Vita player reads back values that aren't a ThreadPriority (74, 96 on the console): put Unity's
            // default back then, never the garbage.
            Application.backgroundLoadingPriority = Enum.IsDefined(typeof(ThreadPriority), gamePriority) ? gamePriority : ThreadPriority.BelowNormal;
            priorityChanged = false;
        }

        // Loaded objects held by a static list through the Single load's UnloadUnusedAssets (an object a static
        // field reaches counts as used), so the next scene finds them in memory instead of reading them again.
        // same and table hold textures only (most of a level's bytes, and no game state in them); all holds every
        // object (scene objects in the list are destroyed with their scene anyway).
        static void Keep()
        {
            if (kept != null || keepMode == "off" || to == "") return;
            double start = Now;
            if (keepMode == "all")
            {
                kept = new List<Object>(Resources.FindObjectsOfTypeAll<Object>());
                Debug.Log("MRB_LOADT keep all: " + kept.Count + " objects held for " + Name(to) + " (" + Ms(Now - start) + " ms)");
                return;
            }
            if (keepMode != "same" && keepMode != "table") return;
            bool reload = to == current;
            HashSet<string> wanted = null;
            if (!reload)
            {
                if (keepMode != "table") return;
                wanted = TableFor(to);
                if (wanted == null || wanted.Count == 0) return;
            }
            kept = new List<Object>();
            long bytes = 0;
            foreach (Texture2D texture in Resources.FindObjectsOfTypeAll<Texture2D>())
            {
                if (wanted != null && !wanted.Contains(texture.name)) continue;
                kept.Add(texture);
                bytes += TextureBytes(texture);
            }
            Debug.Log("MRB_LOADT keep " + (reload ? "reload" : "table") + ": " + kept.Count + " textures (" + F(bytes / 1048576.0, 1) + " MB) held for " +
                      Name(to) + (wanted != null ? " (it shares " + wanted.Count + " by name)" : "") + " (" + Ms(Now - start) + " ms)");
        }

        static long TextureBytes(Texture2D texture)
        {
            long texels = (long)texture.width * texture.height;
            switch (texture.format)
            {
                case TextureFormat.DXT1: return texels / 2;
                case TextureFormat.DXT5: case TextureFormat.Alpha8: return texels;
                case TextureFormat.RGB24: return texels * 3;
                case TextureFormat.RGB565: case TextureFormat.ARGB4444: case TextureFormat.RGBA4444: return texels * 2;
                default: return texels * 4;
            }
        }

        static Dictionary<string, HashSet<string>> table;

        // PerfLoadTable's texture names for a scene, or null.
        static HashSet<string> TableFor(string scene)
        {
            if (table == null)
            {
                table = new Dictionary<string, HashSet<string>>();
                string[] names = PerfLoadTable.Names.Split('\n');
                foreach (string line in PerfLoadTable.Scenes.Split('\n'))
                {
                    int colon = line.LastIndexOf(':');
                    if (colon <= 0) continue;
                    var set = new HashSet<string>();
                    foreach (string word in line.Substring(colon + 1).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        int i;
                        if (int.TryParse(word, NumberStyles.Integer, CultureInfo.InvariantCulture, out i) && i >= 0 && i < names.Length) set.Add(names[i]);
                    }
                    table[line.Substring(0, colon)] = set;
                }
            }
            HashSet<string> found;
            return table.TryGetValue(scene, out found) ? found : null;
        }

        // The Resources prefabs every level uses, loaded (from memory once a level has instantiated them) and held.
        static void HoldResidents(string scene)
        {
            if (residents != null || residentsPending || scene == null || scene == "Loading") return;
            if (residentMode == "boot")
            {
                // In the background from the menu on: a synchronous load in the menu's InitAwake waits for the menu's
                // own pending loads (10.3 s on the console).
                if (runner == null) return;
                residentsPending = true;
                runner.StartCoroutine(HoldResidentsAsync());
                return;
            }
            if (residentMode != "on" || scene == "Menu") return;
            double start = Now;
            residents = new List<Object>();
            foreach (string path in ResidentPaths)
            {
                Object found = Resources.Load(path);
                if (found != null) residents.Add(found);
            }
            residents.AddRange(Resources.LoadAll(ResidentFolder));
            Debug.Log("MRB_LOADT resident: " + residents.Count + " Resources prefabs held (" + Ms(Now - start) + " ms)");
        }

        static IEnumerator HoldResidentsAsync()
        {
            yield return null;  // after the menu's first frame
            float until = Time.realtimeSinceStartup + residentDelay;
            while (Time.realtimeSinceStartup < until) yield return null;
            double start = Now;
            var held = new List<Object>();
            var each = new List<string>();
            residentsReading = true;
            foreach (string path in ResidentPaths.Concat(ResidentBodies))
            {
                double one = Now;
                ResourceRequest request = Resources.LoadAsync(path);
                yield return request;
                if (request.asset != null) held.Add(request.asset);
                each.Add(path + " " + Ms(Now - one));
            }
            residentsReading = false;
            residents = held;
            residentsPending = false;
            Debug.Log("MRB_LOADT resident: " + held.Count + " Resources prefabs held in the background (" + Ms(Now - start) + " ms, from " +
                      F(Time.realtimeSinceStartup - (float)((Now - start) / 1000.0), 1) + " s: " + string.Join(", ", each.ToArray()) + ")");
        }

        static void Release()
        {
            if (kept == null) return;
            int count = kept.Count;
            kept = null;
            // Only the references go: nothing is unloaded here (the next scene change's own UnloadUnusedAssets frees what
            // no live object uses), so PerfLoad never ends an asset's life early.
            Debug.Log("MRB_LOADT keep released " + count + " objects");
        }

        // ---- formatting --------------------------------------------------------------------------------------

        internal static void Line(string text)
        {
            Debug.Log("MRB_LOADT t=" + F(Time.realtimeSinceStartup, 2) + " " + text);
        }

        static string Memory()
        {
            if (!Platform.Vita) return "";
            return " free_main=" + DiagHeartbeat.Mb(DiagHeartbeat.Free(0)) + " free_cdram=" + DiagHeartbeat.Mb(DiagHeartbeat.Free(1));
        }

        static string Span(double a, double b)
        {
            return a < 0 || b < 0 ? "-1" : Ms(b - a);
        }

        internal static string Ms(double ms)
        {
            return ms.ToString("F0", CultureInfo.InvariantCulture);
        }

        internal static string F(double value, int digits)
        {
            return value.ToString("F" + digits, CultureInfo.InvariantCulture);
        }

        static string Name(string scene)
        {
            return string.IsNullOrEmpty(scene) ? "-" : scene.Replace(' ', '_');
        }
    }

    // The frame clock and the frame-part marks.
    public class PerfLoadRunner : MonoBehaviour
    {
        double lastUpdate = -1;

        void Start()
        {
            StartCoroutine(EndOfFrames());
            StartCoroutine(AfterUpdates());
            Camera.onPreCull += c => { if (PerfLoad.Tracing) PerfLoad.Mark("camera"); };
            Canvas.willRenderCanvases += () => { if (PerfLoad.Tracing) PerfLoad.Mark("canvases"); };
        }

        static readonly int costUpdate = PerfCost.Id("PerfLoadRunner.Update");

        void Update()
        {
            long costStart = PerfCost.Start();
            try { UpdateTimed(); }
            finally { PerfCost.Stop(costUpdate, costStart); }
        }

        void UpdateTimed()
        {
            double now = PerfLoad.Now;
            if (lastUpdate >= 0) PerfLoad.Frame(now - lastUpdate);
            lastUpdate = now;
            PerfLoad.CheckReload();
            if (PerfLoad.Tracing) PerfLoad.Mark("update");
        }

        static readonly int costLateUpdate = PerfCost.Id("PerfLoadRunner.LateUpdate");

        void LateUpdate()
        {
            long costStart = PerfCost.Start();
            try { LateUpdateTimed(); }
            finally { PerfCost.Stop(costLateUpdate, costStart); }
        }

        void LateUpdateTimed()
        {
            if (PerfLoad.Tracing) PerfLoad.Mark("late");
        }

        IEnumerator AfterUpdates()
        {
            while (true)
            {
                yield return null;  // after every Update: the coroutines' part of the frame
                if (PerfLoad.Tracing) PerfLoad.Mark("coroutines");
            }
        }

        IEnumerator EndOfFrames()
        {
            var end = new WaitForEndOfFrame();
            while (true)
            {
                yield return end;
                if (PerfLoad.Tracing) PerfLoad.Mark("frame_end");
            }
        }
    }
}
