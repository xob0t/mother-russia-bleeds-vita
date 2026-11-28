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
        public static bool Anim, Weapon, Profile;
    }

    public class PerfCrowd : MonoBehaviour
    {
        static bool installed;
        static readonly string[] Flags = { "-mrb-anim-hash", "-mrb-weapon-rest", "-mrb-crowd-profile", "-mrb-crowd-alt" };

        // The settings; null = not given (start: the PS Vita default).
        sealed class Settings
        {
            public string AnimHash = "game";
            public int WeaponRest;
            public string Text()
            {
                return "anim-hash=" + AnimHash + " weapon-rest=" + (WeaponRest > 1 ? WeaponRest.ToString() : "game");
            }
        }

        static Settings current = new Settings();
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
            var s = new Settings { AnimHash = from.AnimHash, WeaponRest = from.WeaponRest };
            string anim = Value(words, "-mrb-anim-hash") ?? (start ? (vita ? "on" : "game") : null);
            if (anim != null) s.AnimHash = anim == "on" ? "on" : "game";
            string rest = Value(words, "-mrb-weapon-rest") ?? (start ? (vita ? "4" : "game") : null);
            int n;
            if (rest != null) s.WeaponRest = int.TryParse(rest, out n) && n > 1 ? n : 0;
            return s;
        }

        static void Apply(Settings s, string why)
        {
            PerfCrowdGate.Anim = s.AnimHash == "on";
            PerfCrowdWeapon.Configure(s.WeaponRest);
            string line = "MRB_CROWD " + why + ": " + s.Text();
            if (line == lastLine && why != "settings") return;
            lastLine = line;
            Debug.Log(line);
        }

        float nextLive, nextReport = 10f;
        string liveText = "";
        int frames;

        void Update()
        {
            PerfCrowdProfile.FrameStart(true);
            frames++;
            Alternate();
            if (Time.realtimeSinceStartup >= nextReport)
            {
                nextReport = Time.realtimeSinceStartup + 10f;
                string weapons = PerfCrowdWeapon.Report(frames);
                if (weapons != null) Debug.Log("MRB_CROWD weapons " + Scene() + ": " + weapons);
                frames = 0;
            }
            if (!Platform.Vita || Time.unscaledTime < nextLive) return;
            nextLive = Time.unscaledTime + 2f;
            try
            {
                string path = Platform.DataFolder + "/perf.txt";
                string text = System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : "";
                if (text == liveText) return;
                liveText = text;
                string[] words = text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (Array.IndexOf(words, "-mrb-anim-hash") < 0 && Array.IndexOf(words, "-mrb-weapon-rest") < 0) return;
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

        static string Scene()
        {
            return UnityEngine.SceneManagement.SceneManager.GetActiveScene().name.Replace(' ', '_');
        }

        // -mrb-crowd-alt: a, b (or b1), a, b2, ... every s seconds while a level plays.
        Settings altBase;
        float altNext;
        int altStep, altVariant;
        string altScene;

        void Alternate()
        {
            float every = DiagFlags.Number("-mrb-crowd-alt", 0f);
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
                PerfCrowdGate.Anim = b.AnimHash == "on";
                PerfCrowdWeapon.Configure(b.WeaponRest);
                Debug.Log("MRB_CROWD alt " + (variants.Length > 1 ? "b" + (altVariant % variants.Length + 1) : "b") + " " + b.Text());
                altVariant++;
            }
            else if (altBase != null)
            {
                PerfCrowdGate.Anim = altBase.AnimHash == "on";
                PerfCrowdWeapon.Configure(altBase.WeaponRest);
                altBase = null;
                Debug.Log("MRB_CROWD alt a " + current.Text());
            }
        }
    }
}
