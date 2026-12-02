using System;
using System.Globalization;
using System.Linq;
using UnityEngine;

// The test and measurement harness's flags (docs/diag.md). They come from Platform.Args: the command line, and
// on the PS Vita the words of ux0:data/MRB/args.txt (one line, words split at spaces; a scene name with a space
// is written with an underscore or as its short form, DiagLevels). Without any of these flags nothing here makes
// an object or runs a frame: Install returns after one look at the arguments.
//   -mrb-heartbeat <s>       a MRB_HB line every s seconds (DiagHeartbeat.cs); also MRB_LOAD, MRB_START, MRB_HITCH
//   -mrb-level <scene|index> start that level from the menu, player 1 only (DiagLevels.cs)
//   -mrb-difficulty <1-3|easy|normal|hard>   the difficulty a jump or sweep plays at
//   -mrb-char <1-4>          player 1's character (1 Sergei, 2 Ivan, 3 Natasha, 4 Boris; default 1)
//   -mrb-sweep <s>           every level in turn for s seconds of play each, a MRB_SWEEP line each (DiagLevels.cs)
//   -mrb-autoplay            the game's own co-op bot AI plays player 1, and leads to the right (DiagAutoplay.cs)
//   -mrb-god                 the game's own Cheats.invincible: player characters take no damage
//   -mrb-skip off            keep cinematics and score screens (on by default with -mrb-level, -mrb-sweep, -mrb-autoplay)
//   -mrb-shots <s>           a screenshot every s seconds (DiagShots.cs); a non-number is MenuTest's folder
//   -mrb-phases              per-frame time of the engine's phases and of the game's Update roots (DiagPhases.cs)
//   -mrb-census              with the heartbeat, counts of what is active (MRB_CENSUS)
//   -mrb-quit-after <s>      quit s seconds after the start
//   -mrb-scene-timeout <s>   end a level scene that has run s seconds (GameManager.EndLevel, the debug key N)
//   -mrb-scene-dump <s>      cameras, image effects, lights, ambient, full-screen UI: what changed (DiagScene.cs)
//   -mrb-disable-fx <A,B|all> keep these camera behaviour types disabled (DiagScene.cs)
//   -mrb-fps <n>             cap the frame rate at n (a PC run at the emulator's pace)
//   -mrb-cine-trace, -mrb-skip-once <dialog>[:<s>]   cinematic state changes; one Start press (DiagCinematics.cs)
// Installed after the first scene loads where MrbCompat is a build's plugin (the PS Vita), and by the game's
// GameManager.Awake and Toolbox.Awake (rewriter/DiagPasses.cs, HookDiagInstall), for the PC test copy, whose
// player runs no RuntimeInitializeOnLoadMethod of MrbCompat.
namespace MrbCompat
{
    public static class DiagFlags
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static bool installed;

        // The flags that make the harness run (MenuTest's own -mrb-mute and -mrb-menu-script are MenuTest's).
        static readonly string[] Flags =
        {
            "-mrb-heartbeat", "-mrb-level", "-mrb-sweep", "-mrb-autoplay", "-mrb-god", "-mrb-shots", "-mrb-phases",
            "-mrb-census", "-mrb-quit-after", "-mrb-fps", "-mrb-scene-dump", "-mrb-disable-fx", "-mrb-corpse-trace", "-mrb-corpse-pixels", "-mrb-tie-test", "-mrb-burst",
            "-mrb-pivot-test", "-mrb-cine-trace", "-mrb-skip-once", "-mrb-boss-phase",
        };

        public static bool Active { get; private set; }

        // After the first scene loads, so that MrbCompat.Log (BeforeSceneLoad) already copies the lines to the log
        // file; in the game, GameManager.Awake comes first anyway.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        public static void Install()
        {
            if (installed) return;
            installed = true;
            try
            {
                if (SharesSteamPrefs()) return;
                if (!Platform.Vita) MenuTest.Install();  // -mrb-mute from the first frame, when the menus are skipped
                DiagMenuPress.Install();  // -mrb-menu-press: its own flag, here for the PC copy
                PerfCanvas.InstallLate();
                string[] args = Platform.Args;
                if (!Flags.Any(f => Array.IndexOf(args, f) >= 0)) return;
                if (Has("-mrb-shots") && Number("-mrb-shots", -1f) <= 0f && Flags.Count(f => Array.IndexOf(args, f) >= 0) == 1)
                    return;  // only MenuTest's -mrb-shots <dir>
                Active = true;
                Debug.Log("MRB_DIAG flags: " + string.Join(" ", args.SkipWhile(a => !a.StartsWith("-")).ToArray()) +
                          " (" + Application.platform + ", Unity " + Application.unityVersion + ")");
                DiagHeartbeat.Start();
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_DIAG install failed: " + exception);
            }
        }

        // A PC copy whose PlayerSettings still have the game's company name keeps its PlayerPrefs in the Steam
        // game's registry key: the harness's level launch writes Bot1, Player1, Syringe1 and Init there and the
        // copy's menu deletes Player1-4 and Bot1-4, under a Steam game that may be being played (its player 1 then
        // spawns as the co-op bot: docs/diag.md, "On the PC copy"). tools/rewriter/pc_test.py renames the copy's
        // company; that rename is the protection. This is a late guard for a copy that has the new MrbCompat but not
        // the rename: with -mrb- flags it logs and calls Application.Quit before the harness or MenuTest starts.
        // The quit isn't immediate: the frame goes on (the menu's Start can still delete its keys), and Unity
        // writes its window keys (Screenmanager ...) to the registry as it quits. tools/run_player.py refuses such a
        // copy before it starts (tools/pc_copy.py).
        public static bool SharesSteamPrefs()
        {
            if (Platform.Vita || Application.companyName != "Le Cartel Studio") return false;
            if (!Platform.Args.Any(a => a.StartsWith("-mrb-"))) return false;
            Debug.LogError("MRB_DIAG this PC copy shares the Steam game's PlayerPrefs (company \"" + Application.companyName +
                           "\"): rename it (uv run tools/pc_copy.py rename <copy>, or rerun tools/rewriter/pc_test.py). Quitting.");
            Application.Quit();
            return true;
        }

        public static bool Has(string flag)
        {
            return Array.IndexOf(Platform.Args, flag) >= 0;
        }

        public static string Value(string flag)
        {
            return Platform.Value(flag);
        }

        // The number after a flag; fallback when the flag is absent or its word isn't a number.
        public static float Number(string flag, float fallback)
        {
            string word = Platform.Value(flag);
            float value;
            return word != null && float.TryParse(word, NumberStyles.Float, Inv, out value) ? value : fallback;
        }

        // Whether cinematics, the loading screen's PRESS START and the score screens go by on their own.
        public static bool Skip
        {
            get { return (Has("-mrb-level") || Has("-mrb-sweep") || Has("-mrb-autoplay")) && Value("-mrb-skip") != "off"; }
        }

        public static string F(double value, int decimals)
        {
            return value.ToString("F" + decimals, Inv);
        }
    }
}
