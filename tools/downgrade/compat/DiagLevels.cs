using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

// Level jumps, the unattended sweep, and the hooks that keep a run going without a pad (docs/diag.md).
//   -mrb-level <scene|index>   from the menu, start that scene the way the menu's story and survival modes do: the
//                              game's own GameManager.ResetVariables, player 1's PlayerPrefs (character, syringe,
//                              Bot1 with -mrb-autoplay), Toolbox.difficulty, Menu.current_mode and
//                              current_level_index, FadeInOut.first_start, "Init", then GameManager.LoadLevel (the
//                              Loading scene, as from the menu). A scene is its build index (0-48), its name with
//                              '_' for a space ("Level_3-2"), or short: "3-2", "s4" (Survival 4), "tutorial".
//   -mrb-sweep <s>             every playable scene in build order (Tutorial .. Survival 9, indices 1-45), each for
//                              s seconds after it starts, through the menu in between (the pause menu's RETURN TO
//                              MENU path, GameManager.LaunchReturnToMenu). One line per scene:
//                              MRB_SWEEP i=<index> scene= status=ok|load_timeout load_ms= start_s= frames= fps= ms_avg=
//                              ms_p95= ms_max= over_16.7= hitches= gc= mono_heap_max= used_heap_max= free_main_min=
//                              free_cdram_min= free_phys_min= reloads= reached=<the scene at the end>
//                              then MRB_SWEEP_DONE and Application.Quit off the PS Vita (-mrb-sweep-stay: stay in
//                              the menu); the PS Vita player ignores Application.Quit, so there it goes to the menu.
//   -mrb-sweep-from / -mrb-sweep-to <scene|index>   the range; -mrb-sweep-list <a,b,..>   these scenes
//   -mrb-load-timeout <s>      a scene that hasn't started s seconds after its load began is skipped (default 180)
//   -mrb-menu-settle <s>       how long the menu runs before a jump or sweep launches its scene (default 1.5)
//   -mrb-god                   the game's Cheats.invincible (its F1 debug key): player characters take no damage
//   -mrb-score-hold <s>        the harness presses nothing for s seconds once a level's score screen is up (the
//                              EndScore scene's _ScoreManager), so it can be seen and photographed; then it goes on
// While -mrb-level, -mrb-sweep or -mrb-autoplay is on, the loading screen's PRESS START goes by by itself, and so
// (unless -mrb-skip off) do the game's other waits for Start: cinematics, the camera's travellings, the Level
// 1-Intro, Delirium and the score and credits screens (GameManager.IsStartPressed answers true for one frame every
// 0.35 s of real time outside the Menu scene). Dialogs move on to their next line by themselves in any case
// (GameManager.IsNextPressed, Jump or Punch, answers true for one frame every 0.3 s), since play waits for them.
// Lines also logged with any harness flag: MRB_LOAD scene= ms= (GameManager.LoadLevel to the new scene's
// GameManager.InitAwake), MRB_START scene= s= (to its InitStart: play begins).
// Hooks (rewriter/DiagPasses.cs): GameManager.LoadLevel -> LoadStarted, InitAwake -> SceneAwake, InitStart ->
// LevelStarted, IsStartPressed -> SkipPressed, GameLoader's wait for Start -> ContinueLoading. Each returns at once
// when the harness is off.
namespace MrbCompat
{
    public static class DiagLevels
    {
        // The build settings' scenes, in order (Menu first; the PC game and the PS Vita build share them).
        public static readonly string[] Scenes =
        {
            "Menu", "Tutorial", "Level 0-1", "Level 1-Intro", "Level 1-1", "Level 1-2", "Level 1-3", "Level 2-1", "Level 2-2",
            "Level 2-3", "Level 3-1", "Level 3-2", "Level 3-3", "Level 3-4", "Level 4-1", "Level 4-2", "Level 4-3", "Level 4-4",
            "Level 5-1", "Level 5-2", "Level 5-3", "Level 5-4", "Level 5-5", "Level 6-1", "Level 6-2", "Level 6-3", "Level 7-1",
            "Level 7-2", "Level 7-3", "Level 7-4", "Level 8-1", "Level 8-2", "Level 8-3", "Level 8-4", "Level 8-5", "Level 8-6",
            "Survival 0", "Survival 1", "Survival 2", "Survival 3", "Survival 4", "Survival 5", "Survival 6", "Survival 7",
            "Survival 8", "Survival 9", "EndScore", "Credits", "Loading",
        };
        const int FirstPlayable = 1, LastPlayable = 45;
        static float MenuSettle = 1.5f;

        static bool on, auto, skip, sweeping, stay;
        static float sweepSeconds, loadTimeout, scoreHold;
        static int bossPhase;
        static float nextBossPhase;
        static readonly Queue<int> queue = new Queue<int>();
        static readonly Stopwatch clock = Stopwatch.StartNew();

        // Where the run is: the scene the game says it is in, the load in progress.
        public static string Scene;
        public static bool Loading;
        static string loadingScene;
        static double loadStarted = -1, menuSince = -1, returning = -1;

        // The scene being swept or jumped to.
        static int target = -1;
        static double launched = -1, startedAt = -1, loadMs = -1;
        static int reloads, collectionsAtStart;
        static DiagHeartbeat.Frames level;
        static float lastSample;

        static double Now
        {
            get { return clock.Elapsed.TotalSeconds; }
        }

        internal static void Install()
        {
            on = true;
            auto = DiagFlags.Has("-mrb-level") || DiagFlags.Has("-mrb-sweep") || DiagFlags.Has("-mrb-autoplay");
            skip = DiagFlags.Skip;
            loadTimeout = DiagFlags.Number("-mrb-load-timeout", 180f);
            MenuSettle = DiagFlags.Number("-mrb-menu-settle", 1.5f);
            scoreHold = DiagFlags.Number("-mrb-score-hold", 0f);
            bossPhase = (int)DiagFlags.Number("-mrb-boss-phase", 0f);
            stay = DiagFlags.Has("-mrb-sweep-stay");
            if (DiagFlags.Has("-mrb-sweep"))
            {
                sweeping = true;
                sweepSeconds = DiagFlags.Number("-mrb-sweep", 60f);
                string list = DiagFlags.Value("-mrb-sweep-list");
                IEnumerable<int> scenes;
                if (list != null) scenes = list.Split(',').Select(s => Index(s)).Where(i => i >= 0);
                else
                {
                    int from = DiagFlags.Has("-mrb-sweep-from") ? Index(DiagFlags.Value("-mrb-sweep-from")) : FirstPlayable;
                    int to = DiagFlags.Has("-mrb-sweep-to") ? Index(DiagFlags.Value("-mrb-sweep-to")) : LastPlayable;
                    scenes = Enumerable.Range(Math.Max(0, from), Math.Max(0, to - from + 1));
                }
                foreach (int i in scenes) queue.Enqueue(i);
                Debug.Log("MRB_SWEEP " + queue.Count + " scenes, " + sweepSeconds + " s each: " + string.Join(",", queue.Select(i => i.ToString()).ToArray()));
            }
            else if (DiagFlags.Has("-mrb-level"))
            {
                int index = Index(DiagFlags.Value("-mrb-level"));
                if (index < 0) Debug.LogError("MRB_LEVEL unknown scene '" + DiagFlags.Value("-mrb-level") + "'");
                else queue.Enqueue(index);
            }
            if (queue.Count > 0) target = queue.Dequeue();
        }

        // A scene's build index from its index, name (with '_' or ' '), or short name; -1 if none.
        public static int Index(string word)
        {
            if (string.IsNullOrEmpty(word)) return -1;
            int index;
            if (int.TryParse(word, out index)) return index >= 0 && index < Scenes.Length ? index : -1;
            string name = word.Replace('_', ' ').Trim().ToLowerInvariant();
            for (int i = 0; i < Scenes.Length; i++)
            {
                string scene = Scenes[i].ToLowerInvariant();
                if (scene == name || scene == "level " + name || scene == "survival " + name.TrimStart('s')) return i;
            }
            return -1;
        }

        // ---- hooks from the game ----------------------------------------------------------------------------

        // GameManager.LoadLevel(name, ...), at its start.
        public static void LoadStarted(string scene)
        {
            if (!on) return;
            Loading = true;
            loadingScene = scene;
            loadStarted = Now - PerfLoad.HeldMs() / 1000.0;  // a held LoadLevel counts from the game's first call
            if (target >= 0 && startedAt >= 0 && scene == Scene) reloads++;
        }

        // GameManager.InitAwake, at its end: the new scene's objects exist.
        public static void SceneAwake(string scene)
        {
            if (!on) return;
            Scene = scene;
            if (loadStarted >= 0 && scene == loadingScene)
            {
                double ms = (Now - loadStarted) * 1000.0;
                if (target >= 0 && startedAt < 0 && scene == Scenes[target]) loadMs = ms;
                Debug.Log("MRB_LOAD scene=" + DiagHeartbeat.Name(scene) + " ms=" + DiagFlags.F(ms, 0));
            }
        }

        // GameManager.InitStart, at its end: play begins (after the loading screen's PRESS START).
        public static void LevelStarted(string scene)
        {
            if (!on) return;
            Scene = scene;
            Loading = false;
            Debug.Log("MRB_START scene=" + DiagHeartbeat.Name(scene) + (loadStarted >= 0 ? " s=" + DiagFlags.F(Now - loadStarted, 1) : ""));
            loadStarted = -1;
            if (DiagFlags.Has("-mrb-god")) ApplyGod();
            if (scene == "Menu")
            {
                menuSince = Now;
                returning = -1;
                return;
            }
            menuSince = -1;
            if (scene != timedScene)
            {
                timedScene = scene;
                sceneSince = Now;
            }
            if (target >= 0 && launched >= 0 && startedAt < 0 && scene == Scenes[target])
            {
                startedAt = Now;
                level = new DiagHeartbeat.Frames();
                collectionsAtStart = GC.CollectionCount(0);
            }
        }

        // GameManager.IsStartPressed, before it reads the pads: true makes it answer true.
        public static bool SkipPressed(string scene)
        {
            if (DiagCinematics.SkipPressed()) return true;  // -mrb-skip-once
            return on && skip && scene != "Menu" && !ScoreHeld() && skipPulse.Now(0.35f);
        }

        // A press every so many seconds of real time, the same answer to every call in its frame. By frame count
        // the presses came 2.5 s apart in Vita3K's 15-20 fps levels, and Level 8-6's ending sat on its dialogs.
        class Pulse
        {
            float last = -100f;
            int frame = -1;

            public bool Now(float every)
            {
                if (Time.frameCount == frame) return true;
                float now = Time.realtimeSinceStartup;
                if (now - last < every) return false;
                last = now;
                frame = Time.frameCount;
                return true;
            }
        }

        static readonly Pulse skipPulse = new Pulse(), nextPulse = new Pulse();

        // GameManager.IsNextPressed (Jump or Punch: a dialog's next line), before it reads the pads.
        public static bool NextPressed(string scene)
        {
            return on && auto && scene != "Menu" && !ScoreHeld() && nextPulse.Now(0.3f);
        }

        // -mrb-score-hold: whether the score screen is up and the hold not over (looked up every 0.25 s).
        static float scoreSeen = -1f, scoreLook;

        static bool ScoreHeld()
        {
            if (scoreHold <= 0f) return false;
            float now = Time.realtimeSinceStartup;
            if (now >= scoreLook)
            {
                scoreLook = now + 0.25f;
                bool up = GameObject.Find("_ScoreManager") != null;
                if (up && scoreSeen < 0f)
                {
                    scoreSeen = now;
                    Debug.Log("MRB_LEVEL score screen up: no presses for " + DiagFlags.F(scoreHold, 0) + " s");
                }
                else if (!up) scoreSeen = -1f;
            }
            return scoreSeen >= 0f && now - scoreSeen < scoreHold;
        }

        // GameLoader.LoadNewScene's wait for Start once the scene is loaded: what GameManager.IsStartPressed said.
        // -mrb-load-press (a measurement aid for menu flows driven by real presses): the loading screen's PRESS
        // START goes by at its first wait, as if pressed as soon as it shows, so START-to-control leaves out the
        // tester's reaction; nothing else is pressed.
        static bool? pressFlag;

        public static bool ContinueLoading(bool pressed)
        {
            if (pressFlag == null) pressFlag = DiagFlags.Has("-mrb-load-press");
            if (!pressed && pressFlag.Value && !(on && auto))
            {
                Debug.Log("MRB_LOADT t=" + DiagFlags.F(Time.realtimeSinceStartup, 2) + " press_start by itself (-mrb-load-press)");
                return true;
            }
            return pressed || (on && auto);
        }

        // ---- the run, each frame (DiagHeartbeat) ---------------------------------------------------------------

        internal static void Frame(double ms)
        {
            if (level != null) level.Add(ms);
        }

        internal static void Update()
        {
            if (!on) return;
            if (bossPhase >= 2 && Scene == "Level 8-5" && !Loading) AdvanceBoss85();
            EndLongScene();
            if (target < 0) return;
            double now = Now;
            if (level != null && Time.realtimeSinceStartup - lastSample >= 4f)
            {
                lastSample = Time.realtimeSinceStartup;
                level.Sample();
            }
            if (launched < 0)
            {
                // To the menu first; the jump starts from there once it has settled.
                if (Scene == "Menu" || (Scene == null && UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == "Menu"))
                {
                    if (menuSince < 0) menuSince = now;
                    if (now - menuSince >= MenuSettle && DiagGame.Type("Toolbox") != null && DiagGame.Static("Toolbox", "Instance") != null) Launch(target);
                }
                else if (!Loading && Scene != null && (returning < 0 || now - returning > 30))
                {
                    Debug.Log("MRB_LEVEL back to the menu from " + Scene);
                    ToMenu();
                }
                return;
            }
            if (startedAt < 0)
            {
                if (now - launched >= loadTimeout)
                {
                    Debug.LogWarning("MRB_LEVEL " + Scenes[target] + " has not started " + DiagFlags.F(loadTimeout, 0) + " s after its load");
                    Finish("load_timeout");
                }
                return;
            }
            if (!sweeping)
            {
                Debug.Log("MRB_LEVEL " + Scenes[target] + " started");
                target = -1;
                level = null;
                return;
            }
            if (now - startedAt >= sweepSeconds) Finish("ok");
        }

        // -mrb-boss-phase <2|3|4>: diagnostic helper to advance Level 8-5 directly to Phase 2 (BossLegs/BossMouth),
        // Phase 3 (BossNekro), or Phase 4 (Dual BossNekro + RGBSplit) using the same damage paths as the game's F9 key.
        static void AdvanceBoss85()
        {
            float now = Time.realtimeSinceStartup;
            if (now < nextBossPhase) return;
            nextBossPhase = now + 0.5f;
            try
            {
                Type wallType = DiagGame.Type("BossWall");
                if (wallType != null)
                {
                    UnityEngine.Object[] walls = UnityEngine.Object.FindObjectsOfType(wallType);
                    if (walls != null && walls.Length > 0)
                    {
                        FieldInfo curLife = wallType.GetField("current_life", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                        MethodInfo takeDmg = wallType.GetMethod("TakeDamage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        foreach (UnityEngine.Object w in walls)
                        {
                            float hp = curLife != null ? (float)curLife.GetValue(w) : 1f;
                            if (hp > 0f && takeDmg != null)
                            {
                                for (int k = 0; k < 25 && (curLife == null || (float)curLife.GetValue(w) > 0f); k++)
                                    takeDmg.Invoke(w, new object[] { true });
                                Debug.Log("MRB_BOSS85 skipped BossWall " + w.name + " toward phase " + bossPhase);
                            }
                        }
                    }
                }
                if (bossPhase >= 3)
                {
                    Type legType = DiagGame.Type("BossLeg");
                    if (legType != null)
                    {
                        UnityEngine.Object[] legs = UnityEngine.Object.FindObjectsOfType(legType);
                        if (legs != null && legs.Length > 0)
                        {
                            MethodInfo doDmg = legType.GetMethod("DoDamage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                            FieldInfo curLife = legType.GetField("current_life", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.FlattenHierarchy);
                            foreach (UnityEngine.Object l in legs)
                            {
                                float hp = curLife != null ? (float)curLife.GetValue(l) : 1f;
                                if (hp > 0f && doDmg != null)
                                {
                                    doDmg.Invoke(l, new object[] { 1000f });
                                    Debug.Log("MRB_BOSS85 skipped BossLeg " + l.name + " toward phase " + bossPhase);
                                }
                            }
                        }
                    }
                }
                if (bossPhase >= 4)
                {
                    Type nekroType = DiagGame.Type("BossNekro");
                    if (nekroType != null)
                    {
                        UnityEngine.Object[] nekros = UnityEngine.Object.FindObjectsOfType(nekroType);
                        if (nekros != null && nekros.Length > 0)
                        {
                            FieldInfo nekrosArr = nekroType.GetField("nekros", BindingFlags.Instance | BindingFlags.Public);
                            FieldInfo invinc = nekroType.GetField("invincible", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy);
                            FieldInfo curLife = nekroType.GetField("current_life", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy);
                            MethodInfo dmg = nekroType.GetMethod("Damage", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(Vector2) }, null);
                            foreach (UnityEngine.Object n in nekros)
                            {
                                GameObject[] arr = nekrosArr != null ? nekrosArr.GetValue(n) as GameObject[] : null;
                                float hp = curLife != null ? (float)curLife.GetValue(n) : 0f;
                                if (arr != null && arr.Length > 0 && hp > 0f && dmg != null)
                                {
                                    if (invinc != null) invinc.SetValue(n, false);
                                    dmg.Invoke(n, new object[] { new Vector2(10000f, 0f) });
                                    Debug.Log("MRB_BOSS85 triggered SpawnNekros (phase 4 / RGBSplit) on " + n.name);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("MRB_BOSS85 advance failed: " + ex.Message);
            }
        }

        // -mrb-scene-timeout <s>: a level scene still running s seconds after it first started (restarts after a
        // death count from that first start) is ended the way the game's debug key N ends it:
        // PlayerPrefs "Init" = 1 and GameManager.EndLevel(true) on the scene's GameManager, which loads its
        // next_level. For an unattended play-through: Level 3-4's Boss3 has to be led into the crushing Machine,
        // which the bot doesn't do, and its Machine kills even with -mrb-god.
        static string timedScene;
        static double sceneSince = -1;

        static void EndLongScene()
        {
            if (Loading || Scene == null || Scene == "Menu" || Scene != timedScene || sceneSince < 0) return;
            float limit = DiagFlags.Number("-mrb-scene-timeout", 0f);
            if (limit <= 0f || Now - sceneSince < limit) return;
            sceneSince = Now;  // once per limit, if the end doesn't take
            // The end took: the level's score screen is up (held by -mrb-score-hold, or waiting for a press).
            // A second EndLevel there would load a second EndScore over it.
            if (GameObject.Find("_ScoreManager") != null) return;
            try
            {
                object manager = DiagGame.Static("GameManager", "current_game_manager");
                string next = manager == null ? null : DiagGame.Field("GameManager", "next_level").GetValue(manager) as string;
                if (string.IsNullOrEmpty(next))
                {
                    Debug.LogWarning("MRB_LEVEL " + Scene + " ran " + DiagFlags.F(limit, 0) + " s, but has no next level to go to");
                    return;
                }
                Debug.Log("MRB_LEVEL " + Scene + " ran " + DiagFlags.F(limit, 0) + " s: ending it (GameManager.EndLevel) for " + next);
                PlayerPrefs.SetInt("Init", 1);
                ((MonoBehaviour)manager).StartCoroutine((System.Collections.IEnumerator)DiagGame.Call(manager, "EndLevel", true));
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_LEVEL ending " + Scene + " failed: " + exception);
            }
        }

        static void Finish(string status)
        {
            DiagHeartbeat.Frames f = level ?? new DiagHeartbeat.Frames();
            f.Sample(true);
            var line = new StringBuilder("MRB_SWEEP i=").Append(target).Append(" scene=").Append(DiagHeartbeat.Name(Scenes[target]))
                .Append(" status=").Append(status)
                .Append(" load_ms=").Append(DiagFlags.F(loadMs, 0))
                .Append(" start_s=").Append(startedAt >= 0 ? DiagFlags.F(startedAt - launched, 1) : "-1")
                .Append(" frames=").Append(f.Count)
                .Append(" fps=").Append(DiagFlags.F(f.Fps, 1))
                .Append(" ms_avg=").Append(DiagFlags.F(f.Count > 0 ? f.SumMs / f.Count : 0, 2))
                .Append(" ms_p95=").Append(f.Percentile(0.95))
                .Append(" ms_max=").Append(DiagFlags.F(f.MaxMs, 0))
                .Append(" over_16.7=").Append(f.Over)
                .Append(" hitches=").Append(f.Hitches)
                .Append(" gc=").Append(level != null ? GC.CollectionCount(0) - collectionsAtStart : 0)
                .Append(" mono_heap_max=").Append(DiagHeartbeat.Mb(f.MonoHeapMax))
                .Append(" used_heap_max=").Append(DiagHeartbeat.Mb(f.UsedHeapMax))
                .Append(" free_main_min=").Append(DiagHeartbeat.Mb(f.FreeMainMin))
                .Append(" free_cdram_min=").Append(DiagHeartbeat.Mb(f.FreeCdramMin))
                .Append(" free_phys_min=").Append(DiagHeartbeat.Mb(f.FreePhysMin))
                .Append(" reloads=").Append(reloads)
                .Append(" reached=").Append(DiagHeartbeat.Name(Scene));
            Debug.Log(line.ToString());
            DiagShots.LevelDone(Scenes[target]);
            level = null;
            launched = startedAt = loadMs = -1;
            reloads = 0;
            if (queue.Count > 0)
            {
                target = queue.Dequeue();
                ToMenu();
                return;
            }
            target = -1;
            Debug.Log("MRB_SWEEP_DONE");
            // The PS Vita player ignores Application.Quit (seen in Vita3K): there the run goes back to the menu.
            if (!stay && !Platform.Vita)
            {
                Debug.Log("MRB_DIAG quitting after the sweep");
                Application.Quit();
            }
            else ToMenu();
        }

        // The pause menu's RETURN TO MENU (GameManager.LaunchReturnToMenu); GameManager.LoadLevel("Menu") if no
        // level's GameManager is there (a load that never finished).
        static void ToMenu()
        {
            menuSince = -1;
            returning = Now;
            if (Scene == "Menu" && !Loading)
            {
                menuSince = Now;
                return;
            }
            object manager = DiagGame.Static("GameManager", "current_game_manager");
            bool inLevel = manager != null && Scene != null && Scene != "Menu" && !Loading;
            try
            {
                if (inLevel) DiagGame.Call(manager, "LaunchReturnToMenu");
                else DiagGame.CallStatic("GameManager", "LoadLevel", "Menu", true);
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_LEVEL back to the menu failed: " + exception);
            }
        }

        static void Launch(int index)
        {
            string scene = Scenes[index];
            int character = Mathf.Clamp((int)DiagFlags.Number("-mrb-char", 1f), 1, 4);
            Debug.Log("MRB_LEVEL launching " + scene + " (index " + index + ", character " + character +
                      (DiagFlags.Has("-mrb-autoplay") ? ", bot" : "") + ")");
            try
            {
                DiagGame.CallStatic("GameManager", "ResetVariables");
                PlayerPrefs.SetInt("Player1", character);
                PlayerPrefs.SetInt("Syringe1", 0);
                if (DiagFlags.Has("-mrb-autoplay")) PlayerPrefs.SetInt("Bot1", 1);
                else PlayerPrefs.DeleteKey("Bot1");
                int difficulty = Difficulty();
                if (difficulty > 0) DiagGame.SetStatic("Toolbox", "difficulty", difficulty);
                string mode = scene.StartsWith("Survival") ? "SURVIVAL" : scene.StartsWith("Level") || scene == "Tutorial" ? "STORY" : "NONE";
                FieldInfo currentMode = DiagGame.Field("Menu", "current_mode");
                if (currentMode != null) currentMode.SetValue(null, Enum.Parse(currentMode.FieldType, mode));
                DiagGame.SetStatic("Menu", "current_level_index", DiagGame.CallStatic("GameManager", "GetLevel", scene));
                DiagGame.SetStatic("FadeInOut", "first_start", true);
                object toolbox = DiagGame.Static("Toolbox", "Instance");
                if (toolbox != null) DiagGame.Call(toolbox, "EndLevel", true);
                PlayerPrefs.SetInt("Init", 1);
                DiagGame.CallStatic("GameManager", "LoadLevel", scene, true);
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_LEVEL launching " + scene + " failed: " + exception);
            }
            launched = Now;
            startedAt = -1;
            loadMs = -1;
        }

        static int Difficulty()
        {
            string word = DiagFlags.Value("-mrb-difficulty");
            if (word == null) return 0;
            switch (word.ToLowerInvariant())
            {
                case "easy": return 1;
                case "normal": return 2;
                case "hard": return 3;
            }
            int value;
            return int.TryParse(word, out value) ? Mathf.Clamp(value, 1, 3) : 0;
        }

        public static void ApplyGod()
        {
            try
            {
                DiagGame.SetStatic("Cheats", "invincible", true);
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_DIAG -mrb-god: " + exception.Message);
            }
        }
    }

    // The game's types and members by reflection: MrbCompat is compiled before the game's assemblies (which
    // reference it), and the game assembly's name differs (Assembly-CSharp on the PC, MRB.Game in the PS Vita
    // build). link.xml keeps the game's assemblies whole, so IL2CPP keeps what this reaches.
    public static class DiagGame
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        static readonly Dictionary<string, Type> types = new Dictionary<string, Type>();
        static readonly Dictionary<string, FieldInfo> fields = new Dictionary<string, FieldInfo>();
        static readonly Dictionary<string, MethodInfo> methods = new Dictionary<string, MethodInfo>();

        public static Type Type(string name)
        {
            Type type;
            if (types.TryGetValue(name, out type) && type != null) return type;
            type = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => a.GetName().Name == "Assembly-CSharp" || a.GetName().Name == "MRB.Game")
                .Select(a => a.GetType(name, false)).FirstOrDefault(t => t != null);
            types[name] = type;
            return type;
        }

        public static FieldInfo Field(string type, string name)
        {
            string key = type + "." + name;
            FieldInfo field;
            if (fields.TryGetValue(key, out field)) return field;
            Type t = Type(type);
            field = t == null ? null : t.GetField(name, All);
            fields[key] = field;
            return field;
        }

        public static object Static(string type, string name)
        {
            FieldInfo field = Field(type, name);
            return field == null ? null : field.GetValue(null);
        }

        public static void SetStatic(string type, string name, object value)
        {
            FieldInfo field = Field(type, name);
            if (field == null) throw new MissingFieldException(type, name);
            field.SetValue(null, value);
        }

        public static object CallStatic(string type, string name, params object[] args)
        {
            Type t = Type(type);
            if (t == null) throw new TypeLoadException(type);
            return Method(t, name, args.Length).Invoke(null, args);
        }

        public static object Call(object target, string name, params object[] args)
        {
            return Method(target.GetType(), name, args.Length).Invoke(target, args);
        }

        static MethodInfo Method(Type type, string name, int parameters)
        {
            string key = type.FullName + "." + name + "/" + parameters;
            MethodInfo method;
            if (methods.TryGetValue(key, out method)) return method;
            method = type.GetMethods(All).FirstOrDefault(m => m.Name == name && m.GetParameters().Length == parameters);
            if (method == null) throw new MissingMethodException(type.Name, name);
            methods[key] = method;
            return method;
        }
    }
}
