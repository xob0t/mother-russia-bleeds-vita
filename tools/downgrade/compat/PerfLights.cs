using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

// Cheaper lighting on the PS Vita, switchable at run time (docs/lighting.md). The game lights its sprites with
// Sprites/Diffuse and Sprites/Pixel-Tint - Diffuse: one ForwardAdd draw per sprite for every pixel light, and
// nearly all of the game's point and spot lights are Important (always per pixel). Flags, from Platform.Args
// (the command line; on the PS Vita ux0:data/MRB/args.txt), and again from ux0:data/MRB/lights.txt, which is
// read every 2 s while the game runs, so a change shows without a restart (its flags win over args.txt):
//   -mrb-lit game|tint|onepass|vertex
//        which SubShader the lit sprite shaders draw with (tools/shaders/vita_lit.py; Shader.maximumLOD):
//        game      the game's passes (the translation): base pass + one add pass per pixel light
//        tint      Pixel-Tint as the same passes with a cheaper colour replacement; Sprites/Diffuse as the game
//        onepass   (default on the PS Vita) one pass, no add passes: up to 8 of the object's lights (Unity's own per-object choice, culling
//                  masks and Important lights included); of Unity's first 4 (the most important), the point and
//                  spot lights per pixel with their spot cones, the rest per vertex (directional lights are exact
//                  per vertex on a sprite)
//        vertex    the same with every light per vertex (the corners of each sprite)
//        list      one pass, the point and spot lights chosen here per sprite (PerfLightList.cs): the 4 that reach
//                  its bounds most, per pixel; for rooms of many lights over large sprites (Level 5-2)
//        list8     the same with 8
//   -mrb-light-tiles <units>     with list / list8: lit sprites larger than this are drawn as tiles of at most that
//                                size, each with its own lights (PerfSpriteTiles.cs); default 0 (off)
//   -mrb-list-update lazy|lazy-full|game
//                                with list / list8: when a sprite's lights are ranked and written again
//                                (PerfLightList.cs). lazy (default): when it moved or a light that reaches it changed,
//                                over the lights that reached it and those that changed, and only the values that
//                                differ; lazy-full: the same over every light; game: the first version, every visible
//                                sprite every frame while any light moves
//   -mrb-list-values-hz <hz>     lazy: how often a light's new colour, intensity or range is passed on (15; 0 every frame)
//   -mrb-list-skip on|game       with list / list8: on (default) lays each list out by place, and the shader skips a
//                                group of 4 lights where none reaches the pixel (exactly what they'd add: 0); game: rank
//                                order, no skipping
//   -mrb-light-ab <s> -mrb-light-ab-b <flag,value,...>
//                                every s seconds (from 20 s into a level), the same moment twice: time stopped
//                                (Time.timeScale 0), a screenshot with the settings in force (<shots>/ab-<n>-a-...),
//                                then with these flags added (commas for spaces), a second one (-b-), and back. For
//                                before/after pictures of a lighting change; a test switch (each pair stops the game
//                                for a few seconds). Several variants separated by |: one shot each (-b1-, -b2-).
//                                -mrb-light-ab-hold <s> holds each state s seconds, logging MRB_LIGHTS ab hold (for
//                                Vita3K, whose screenshots are taken from outside)
//   -mrb-light-alt <s> -mrb-light-alt-b <flag,value,...>
//                                in a level, every s seconds between the settings in force (a) and those with these
//                                flags added (b, commas for spaces), logging MRB_LIGHTS alt a|b: an A/B over the same
//                                stretch of a level (tools/perf_alt.py groups the heartbeats). For timing runs. Several
//                                variants separated by | go a, b1, a, b2, ... (alt b1, alt b2)
//   -mrb-list-slice <n>          lazy: a sprite whose list changes only because lights moved is updated on every n-th frame
//                                (round robin) rather than each frame; default 1. Moving pools lag by up to n - 1 frames
//   -mrb-list-refresh <s>        how often a sprite not yet lit by a list is looked at again (1 s)
//   -mrb-lit-far <range>|<scene=range,...>|off
//                                onepass: point and spot lights whose range is past this are lit per vertex instead of
//                                per pixel (MrbLit.cginc _MrbFarK); a sprite with no nearer light among its first four
//                                skips the per-pixel lighting. PS Vita default DefaultLitFar (8-5=20); off: all per pixel
//   -mrb-list-find hooks|scan|check
//                                how new lit sprites are found (PerfLightList.cs). hooks (default): a registry of the
//                                scene's sprites, collected once a scene and fed by the rewriter's Instantiate and
//                                AddComponent hooks (PerfSpawn.cs); scan: FindObjectsOfType every -mrb-list-refresh
//                                seconds (7.5-8.5 ms on the console: one long frame a second); check: hooks, and the
//                                scan to count what the registry missed (a test)
//   -mrb-list-verify on          lazy: check every visible sprite's list against a ranking from scratch each frame
//                                (counts in MRB_LIGHTS list stats; costs a full ranking, for tests)
//   -mrb-list-min <score>        with list / list8: a light must give a sprite more than this to be in its list (default
//                                0: 1e-4, as before)
//   -mrb-list-rel <fraction>     with list8: lights after the 4th only if they give at least this fraction of the first's
//                                score (default 0: all 8)
//   -mrb-scene-lit <scene=mode,...>  a different -mrb-lit in scenes whose name contains scene (5-2=list); the
//                  PS Vita default is DefaultSceneLit (the levels with the most point and spot lights)
//   -mrb-pixel-lights <n>        QualitySettings.pixelLightCount (the game's Fantastic level has 4)
//   -mrb-light-mode game|auto|vertex|pixel
//        point and spot lights' renderMode: auto turns Important into Auto (pixel lights up to the count, the
//        rest vertex lights), vertex forces vertex lighting (cone-less in Unity 5.3's forward base pass)
//   -mrb-light-scenes <a,b>      only in scenes whose name contains one of these (5-2, 5-5, Survival)
//   -mrb-light-names <a,b>       only lights whose name contains one of these (Spotlight, SpotHaut)
//   -mrb-light-types spot|point|spot,point     only these types (default both)
//   -mrb-light-cull <layer,...>  take these layers (names or numbers, as Background) out of every point and spot
//                                light's culling mask; the same scene, light-name and type filters apply
//   -mrb-light-min <i>           a light whose intensity is below i lights nothing (culling mask 0) until it
//                                rises again; default 0.001 on the PS Vita (only lights faded to 0), 0 turns it off
//   -mrb-light-baked off|game|on Light.alreadyLightmapped on every light (all types; not filtered). Default off on the
//                                PS Vita: every light in the game is Mixed and each scene's lighting data lists them
//                                all as baked, and with the quality level's shadow distance 0 (Fantastic) the PS Vita
//                                player then drops their per-pixel light, so every point and spot light drew nothing per
//                                pixel (Level 5-5's boss phase black). The scenes have no lightmaps, so nothing is
//                                lit twice. docs/lighting.md.
//   -mrb-shadow-distance <d>     QualitySettings.shadowDistance (the game's Fantastic level has 0); for tests
// Probes and experiments for lights that don't light: DiagLights.cs (-mrb-light-probe, -clone, -cookie, ...).
// One MRB_LIGHTS line at each scene start and each change: the settings, the lights by type and mode, and what
// was changed. Off the PS Vita nothing runs.
namespace MrbCompat
{
    public class PerfLights : MonoBehaviour
    {
        public const string LiveFile = "lights.txt";
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static PerfLights instance;

        // The lit sprite shaders' SubShader LODs (tools/shaders/vita_lit.py).
        const int GameLod = 300, TintLod = 250, OnePassLod = 200;
        static readonly string[] LitShaders = { "Sprites/Diffuse", "Sprites/Pixel-Tint - Diffuse" };
        // Levels with the most point and spot lights (light_survey.py: 5-2 99, 7-3 32, 8-1 24), where onepass
        // loses the lights at the sides of large sprites (docs/lighting.md). 5-2 takes the 4 strongest (list): with 8 it
        // ran 33-40 fps on the console, with 4 51-53, and the owner chose that (2026-11-28; it loses some floor pools).
        // (2-2 was in it: its sprites get at most 9 point and spot lights, which onepass nearly covers, and its fires
        // flicker every frame; the console ran it at 12.5 fps with list8. docs/lighting.md.)
        public const string DefaultSceneLit = "5-2=list,7-3=list,8-1=list";
        public const string DefaultLitFar = "8-5=20";
        readonly HashSet<Shader> litShaders = new HashSet<Shader>();
        string lit = "game";  // settings.lit, or the scene's override
        const string TintShader = "Sprites/Pixel-Tint - Diffuse";

        // What the settings changed, to put back when they change again.
        class Original
        {
            public Light light;
            public LightRenderMode mode;
            public int mask;
            public bool applied;  // the mode and culling-mask settings are on it
            public bool zeroed;  // culling mask 0 for -mrb-light-min
            public bool baked;  // alreadyLightmapped as the game had it
            public bool bakedSet;  // -mrb-light-baked changed it
        }

        readonly Dictionary<int, Original> originals = new Dictionary<int, Original>();
        static readonly HashSet<int> viewCulled = new HashSet<int>();
        readonly List<Light> lights = new List<Light>();

        public static bool IsViewCulled(int lightId)
        {
            return viewCulled.Contains(lightId);
        }
        Settings settings;
        string liveText = "";
        float nextScan, nextLive, nextFade, nextScene;
        readonly bool orderCheck = Array.IndexOf(Platform.Args, "-mrb-light-order-check") >= 0;
        string scene = "";

        public class Settings
        {
            // onepass by default: on the console (Level 5-2) the game's passes with their lights (baked off) ran
            // 16.4 fps, onepass 29.2 (docs/lighting.md). -mrb-lit game is the game's look.
            public string lit = "onepass";
            public int pixelLights = -1;
            public string mode = "game";
            public string[] scenes, names;
            public string[] types = { "spot", "point" };
            public int cullMask;  // the layers to take out
            public string cullText = "";
            public float min = 0.001f;
            public bool cullView = true;
            public string baked = "off";
            public string sceneLit = DefaultSceneLit;
            // -mrb-light-tiles: with list / list8, sprites larger than this are tiled (0 off). Off by default: list8
            // without tiles is what was checked in the real Level 5-2 (build 25); tiles are an option to measure.
            public float tiles = 0f;
            public string listUpdate = "lazy";
            public float listValuesHz = 15f, listMin, listRel;
            public bool listVerify;
            public int listSlice = 2;
            public float listRefresh = 1f;
            public string listFind = "hooks";
            public string listCap = "", listOff = "";
            // -mrb-lit-far: per scene (like -mrb-scene-lit) or for all, the range past which onepass lights a point or
            // spot light per vertex instead of per pixel.
            // 8-5 (Nekro's throne room): its four range-100 FireLight 5s light every lit pixel of the room, and the GPU
            // limits the level (console 2026-11-28: 34 fps; per vertex, 51-53; 2-9% of the pixels change by more than
            // 8/255, the floor's edges a little darker). docs/perf.md.
            public string litFar = DefaultLitFar;
            public string listSkip = "on";
            public float shadowDistance = -1f;
            public string[] words = new string[0];  // all of them, for DiagLights

            public string Describe()
            {
                return "lit=" + lit + " pixel_lights=" + (pixelLights < 0 ? "quality" : pixelLights.ToString()) + " light_mode=" + mode +
                       (scenes != null ? " scenes=" + string.Join(",", scenes) : "") + (names != null ? " names=" + string.Join(",", names) : "") +
                       " types=" + string.Join(",", types) + (cullMask != 0 ? " cull=" + cullText : "") + " min=" + min.ToString(Inv) + " baked=" + baked + " scene_lit=" + (sceneLit.Length > 0 ? sceneLit : "-") + " tiles=" + tiles.ToString(Inv) +
                       " list_update=" + listUpdate + " list_skip=" + listSkip + " list_values_hz=" + listValuesHz.ToString(Inv) +
                       (listSlice > 1 ? " list_slice=" + listSlice : "") + (listRefresh != 1f ? " list_refresh=" + listRefresh.ToString(Inv) : "") + (listFind != "hooks" ? " list_find=" + listFind : "") + (listCap.Length > 0 ? " list_cap=" + listCap : "") + (listOff.Length > 0 ? " list_off=" + listOff : "") + (litFar.Length > 0 ? " lit_far=" + litFar : "") + (listVerify ? " list_verify=on" : "") + (listMin > 0f ? " list_min=" + listMin.ToString(Inv) : "") + (listRel > 0f ? " list_rel=" + listRel.ToString(Inv) : "") +
                       (shadowDistance >= 0f ? " shadow_distance=" + shadowDistance.ToString(Inv) : "");
            }
        }

        static string[] List(string value)
        {
            return value == null ? null : value.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
        }

        static string Value(string[] words, string flag)
        {
            // The last occurrence wins, so lights.txt (read after args.txt) overrides.
            string found = null;
            for (int i = 0; i + 1 < words.Length; i++)
                if (words[i] == flag) found = words[i + 1];
            return found;
        }

        public static Settings Parse(string[] words)
        {
            Settings s = new Settings();
            s.words = words;
            string v;
            if ((v = Value(words, "-mrb-lit")) != null) s.lit = v.ToLowerInvariant();
            int n;
            if ((v = Value(words, "-mrb-pixel-lights")) != null && int.TryParse(v, NumberStyles.Integer, Inv, out n)) s.pixelLights = n;
            if ((v = Value(words, "-mrb-light-mode")) != null) s.mode = v.ToLowerInvariant();
            s.scenes = List(Value(words, "-mrb-light-scenes"));
            s.names = List(Value(words, "-mrb-light-names"));
            if ((v = Value(words, "-mrb-light-types")) != null) s.types = List(v.ToLowerInvariant());
            if ((v = Value(words, "-mrb-light-cull")) != null)
            {
                s.cullText = v;
                foreach (string layer in List(v))
                {
                    if (layer == "-" || layer == "none") continue;
                    int index = LayerMask.NameToLayer(layer);
                    if (index < 0 && !int.TryParse(layer, NumberStyles.Integer, Inv, out index)) index = -1;
                    if (index >= 0 && index < 32) s.cullMask |= 1 << index;
                    else Debug.LogWarning("MRB_LIGHTS unknown layer " + layer);
                }
            }
            float f;
            if ((v = Value(words, "-mrb-light-min")) != null && float.TryParse(v, NumberStyles.Float, Inv, out f)) s.min = f;
            if ((v = Value(words, "-mrb-light-cull-view")) != null) s.cullView = v.ToLowerInvariant() == "on";
            if ((v = Value(words, "-mrb-light-baked")) != null) s.baked = v.ToLowerInvariant();
            if ((v = Value(words, "-mrb-light-tiles")) != null && float.TryParse(v, NumberStyles.Float, Inv, out f)) s.tiles = f;
            if ((v = Value(words, "-mrb-list-update")) != null) s.listUpdate = v.ToLowerInvariant() == "game" ? "game" : v.ToLowerInvariant() == "lazy-full" ? "lazy-full" : "lazy";
            if ((v = Value(words, "-mrb-list-values-hz")) != null && float.TryParse(v, NumberStyles.Float, Inv, out f)) s.listValuesHz = f;
            if ((v = Value(words, "-mrb-list-skip")) != null) s.listSkip = v.ToLowerInvariant() == "game" ? "game" : "on";
            if ((v = Value(words, "-mrb-list-refresh")) != null && float.TryParse(v, NumberStyles.Float, Inv, out f)) s.listRefresh = Math.Max(0.1f, f);
            if ((v = Value(words, "-mrb-lit-far")) != null) s.litFar = v == "-" || v == "off" || v == "game" ? "" : v.ToLowerInvariant();
            if ((v = Value(words, "-mrb-list-cap")) != null) s.listCap = v == "-" || v == "off" ? "" : v;
            if ((v = Value(words, "-mrb-list-off")) != null) s.listOff = v == "-" || v == "off" ? "" : v;
            if ((v = Value(words, "-mrb-list-find")) != null) s.listFind = v.ToLowerInvariant() == "scan" || v.ToLowerInvariant() == "game" ? "scan" : v.ToLowerInvariant() == "check" ? "check" : "hooks";
            if ((v = Value(words, "-mrb-list-slice")) != null && int.TryParse(v, NumberStyles.Integer, Inv, out n)) s.listSlice = Math.Max(1, n);
            if ((v = Value(words, "-mrb-list-verify")) != null) s.listVerify = v.ToLowerInvariant() == "on";
            if ((v = Value(words, "-mrb-list-min")) != null && float.TryParse(v, NumberStyles.Float, Inv, out f)) s.listMin = f;
            if ((v = Value(words, "-mrb-list-rel")) != null && float.TryParse(v, NumberStyles.Float, Inv, out f)) s.listRel = f;
            if ((v = Value(words, "-mrb-scene-lit")) != null) s.sceneLit = v == "-" || v == "none" ? "" : v.ToLowerInvariant();
            if ((v = Value(words, "-mrb-shadow-distance")) != null && float.TryParse(v, NumberStyles.Float, Inv, out f)) s.shadowDistance = f;
            return s;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        public static void Install()
        {
            if (!Platform.Vita || instance != null) return;
            try
            {
                GameObject holder = new GameObject("MrbPerfLights");
                holder.hideFlags = HideFlags.HideAndDontSave;
                DontDestroyOnLoad(holder);
                instance = holder.AddComponent<PerfLights>();
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_LIGHTS install failed: " + exception);
            }
        }

        // The settings in force, as the MRB_LIGHTS lines print them (for a test scene's label).
        public static string Current
        {
            get { return instance != null && instance.settings != null ? instance.settings.Describe() : "-"; }
        }

        // For a test scene: apply these flags now (the PS Vita test player has no args.txt to edit).
        public static void Set(string flags)
        {
            if (instance == null) Install();
            if (instance == null) return;
            instance.Apply(Parse(Merge(Platform.Args, flags)), "set");
        }

        static string[] Merge(string[] args, string extra)
        {
            List<string> words = new List<string>(args);
            words.AddRange(extra.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
            return words.ToArray();
        }

        float nextAb;
        int abCount;
        bool abRunning;
        Settings altBase;  // -mrb-light-alt's a while b is in force
        // The words -mrb-light-alt adds while b is in force ("" in a), and a count of its switches: PerfGpu applies
        // them too, so its flags (-mrb-gpu-res, -mrb-gpu-hide, ...) alternate the same way.
        public static string AltExtra = "";
        public static int AltVersion;

        static void SetAltExtra(string extra)
        {
            if (extra == AltExtra) return;
            AltExtra = extra;
            AltVersion++;
        }
        int altVariant = -1;
        float nextAlt;

        // -mrb-light-alt: see the top.
        void AltTick()
        {
            Settings a = altBase ?? settings;
            float every = 0f;
            string text = Value(a.words, "-mrb-light-alt");
            if (text == null || !float.TryParse(text, NumberStyles.Float, Inv, out every) || every <= 0f || abRunning) return;
            if (scene.IndexOf("Level", StringComparison.OrdinalIgnoreCase) < 0 && scene.IndexOf("Survival", StringComparison.OrdinalIgnoreCase) < 0)
            {
                nextAlt = 0f;
                return;
            }
            float now = Time.realtimeSinceStartup;
            if (nextAlt == 0f) nextAlt = now + every;
            if (now < nextAlt) return;
            nextAlt = now + every;
            if (altBase == null)
            {
                // the next variant: -mrb-light-alt-b holds one, or several separated by |
                string[] variants = (Value(settings.words, "-mrb-light-alt-b") ?? "").Split('|');
                altVariant = (altVariant + 1) % variants.Length;
                altBase = settings;
                SetAltExtra(variants[altVariant].Replace(',', ' '));
                Apply(Parse(Merge(altBase.words, variants[altVariant].Replace(',', ' '))), variants.Length > 1 ? "alt b" + (altVariant + 1) : "alt b");
            }
            else
            {
                Settings back = altBase;
                altBase = null;
                SetAltExtra("");
                Apply(back, "alt a");
            }
        }

        // -mrb-light-ab: see the top.
        void AbTick()
        {
            float every = 0f;
            string text = Value(settings.words, "-mrb-light-ab");
            if (text == null || !float.TryParse(text, NumberStyles.Float, Inv, out every) || every <= 0f || abRunning) return;
            if (scene.IndexOf("Level", StringComparison.OrdinalIgnoreCase) < 0 && scene.IndexOf("Survival", StringComparison.OrdinalIgnoreCase) < 0)
            {
                nextAb = 0f;
                return;
            }
            float now = Time.realtimeSinceStartup;
            if (nextAb == 0f) nextAb = now + 20f;
            if (now < nextAb) return;
            nextAb = now + every;
            StartCoroutine(Ab());
        }

        System.Collections.IEnumerator Ab()
        {
            abRunning = true;
            string[] variants = (Value(settings.words, "-mrb-light-ab-b") ?? "").Split('|');
            Settings before = settings;
            float scale = Time.timeScale;
            Time.timeScale = 0f;
            string name = "ab-" + (++abCount).ToString("D2") + "-";
            string where = scene.Replace(' ', '_').Replace('+', '_');
            float hold = 0f;
            string holdText = Value(settings.words, "-mrb-light-ab-hold");
            if (holdText != null) float.TryParse(holdText, NumberStyles.Float, Inv, out hold);
            for (int i = 0; i < 4; i++) yield return null;
            DiagShots.Take(name + "a-" + where, "read");
            if (hold > 0f)
            {
                // Vita3K gives no pixels back to the game: these holds are for its own screenshots, taken from outside.
                Debug.Log("MRB_LIGHTS ab hold " + name + "a for " + hold.ToString(Inv) + " s");
                for (float until = Time.realtimeSinceStartup + hold; Time.realtimeSinceStartup < until;) yield return null;
            }
            for (int v = 0; v < variants.Length; v++)
            {
                for (int i = 0; i < 4; i++) yield return null;
                Apply(Parse(Merge(before.words, variants[v].Replace(',', ' '))), "ab b");
                for (int i = 0; i < 6; i++) yield return null;
                DiagShots.Take(name + (variants.Length > 1 ? "b" + (v + 1) : "b") + "-" + where, "read");
                if (hold > 0f)
                {
                    Debug.Log("MRB_LIGHTS ab hold " + name + (variants.Length > 1 ? "b" + (v + 1) : "b") + " for " + hold.ToString(Inv) + " s");
                    for (float until = Time.realtimeSinceStartup + hold; Time.realtimeSinceStartup < until;) yield return null;
                }
                for (int i = 0; i < 4; i++) yield return null;
                Apply(before, "ab a");
            }
            Time.timeScale = scale;
            abRunning = false;
        }

        void Start()
        {
            ReadLive(true);
            if (settings == null) Apply(Parse(Platform.Args), "start");
        }

        void OnLevelWasLoaded(int level)
        {
            SceneChanged();
        }

        // From a scene change to the level's start (GameManager.InitStart), the level's objects arrive over several
        // frames of its load, after the light registry's collect: the lights come from the search then, as before (a
        // long frame or two more inside the load), and from the registry once the level has started.
        int loadingEpoch = -1;

        void SceneChanged()
        {
            loadingEpoch = PerfFind.LevelEpoch;
            if (altBase != null)
            {
                settings = altBase;
                altBase = null;
            }
            SetAltExtra("");
            nextAlt = 0f;
            // Restore surviving DontDestroyOnLoad lights (e.g. Player ActionPoint/Light) before clearing originals so
            // view-culled masks never persist as 0 across scene transitions.
            Restore();
            DiagLights.SceneChanged();
            PerfLightList.SceneChanged();
            Apply(settings, "scene");
        }

        // The loaded scenes' names. The game loads a level additively under its Loading scene and merges the two
        // (GameLoader.LoadNewScene), which sends no OnLevelWasLoaded: the names, polled, are what tell.
        static string LoadedScenes()
        {
            int count = UnityEngine.SceneManagement.SceneManager.sceneCount;
            if (count == 1) return UnityEngine.SceneManagement.SceneManager.GetSceneAt(0).name ?? "";
            string[] names = new string[count];
            for (int i = 0; i < count; i++) names[i] = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i).name ?? "";
            return string.Join("+", names);
        }

        static readonly int costUpdate = PerfCost.Id("PerfLights.Update");

        void Update()
        {
            long costStart = PerfCost.Start();
            try { UpdateTimed(); }
            finally { PerfCost.Stop(costUpdate, costStart); }
        }

        void UpdateTimed()
        {
            float now = Time.realtimeSinceStartup;
            if (now >= nextScene)
            {
                nextScene = now + 0.5f;
                if (LoadedScenes() != scene) SceneChanged();
            }
            if (now >= nextLive)
            {
                nextLive = now + 2f;
                ReadLive(false);
            }
            if (now >= nextScan)
            {
                // New lights (spawned, activated) get the settings within a second.
                nextScan = now + 1f;
                ScanLights();
                // A lit sprite shader loaded since (a prefab's material) gets the SubShader choice too. -mrb-scans
                // cached: only when one may have come (a scene change or level start, or an object the game made with
                // a lit shader not seen yet), not Resources.FindObjectsOfTypeAll every second (8 ms on the console).
                if (lit != "game" && ShadersMayHaveChanged()) ApplyShaders();
            }
            if ((settings.min > 0f || settings.cullView) && now >= nextFade)
            {
                nextFade = now + 0.1f;
                FadeLights();
            }
            DiagLights.Tick(lights, Selected);
            AbTick();
            AltTick();
        }

        // After the game's Updates (sprites and lights where they'll be drawn): the per-sprite light lists.
        static readonly int costLateUpdate = PerfCost.Id("PerfLights.LateUpdate");

        void LateUpdate()
        {
            long costStart = PerfCost.Start();
            try { LateUpdateTimed(); }
            finally { PerfCost.Stop(costLateUpdate, costStart); }
        }

        void LateUpdateTimed()
        {
            if (lit == "list" || lit == "list8")
            {
                PerfLightList.Verify = settings.listVerify;
                PerfLightList.Skip = settings.listSkip != "game";
                PerfLightList.Incremental = settings.listUpdate != "lazy-full";
                PerfLightList.Slice = settings.listSlice;
                PerfLightList.Refresh = settings.listRefresh;
                PerfLightList.SetCaps(settings.listCap, settings.listOff);
                PerfLightList.Find = settings.listFind == "scan" ? PerfLightList.FindScan : settings.listFind == "check" ? PerfLightList.FindCheck : PerfLightList.FindHooks;
                PerfLightList.Tick(lights, litShaders, lit == "list8" ? 8 : 4, settings.tiles, settings.listUpdate != "game",
                    Mathf.Max(1e-4f, settings.listMin), settings.listRel, settings.listValuesHz);
            }
        }

        void ReadLive(bool first)
        {
            try
            {
                string text = PerfLive.LightsText();
                if (text.Length == 0)
                {
                    if (liveText.Length > 0)
                    {
                        liveText = "";
                        altBase = null;  // -mrb-light-alt starts again from these settings
                        SetAltExtra("");
                        Apply(Parse(Platform.Args), "live file removed");
                    }
                    return;
                }
                if (!first && text == liveText) return;
                liveText = text;
                altBase = null;  // -mrb-light-alt starts again from these settings
                SetAltExtra("");
                Apply(Parse(Merge(Platform.Args, text)), "live file");
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_LIGHTS reading " + LiveFile + ": " + exception.Message);
            }
        }

        void Apply(Settings next, string why)
        {
            settings = next ?? new Settings();
            scene = LoadedScenes();
            if (settings.pixelLights >= 0) QualitySettings.pixelLightCount = settings.pixelLights;
            if (settings.shadowDistance >= 0f) QualitySettings.shadowDistance = settings.shadowDistance;
            int shaders = ApplyShaders();
            Restore();
            ScanLights();
            FadeLights();
            DiagLights.Apply(settings.words);
            int[] counts = new int[4];
            int important = 0, vertex = 0, baked = 0;
            foreach (Light light in lights)
            {
                if (light == null) continue;
                counts[Math.Min((int)light.type, 3)]++;
                if (light.renderMode == LightRenderMode.ForcePixel) important++;
                if (light.renderMode == LightRenderMode.ForceVertex) vertex++;
                if (IsBaked(light)) baked++;
            }
            Debug.Log("MRB_LIGHTS " + why + " scene=" + scene + " " + settings.Describe() + " scene_mode=" + lit + " pixelLightCount=" + QualitySettings.pixelLightCount + " shadowDistance=" + QualitySettings.shadowDistance.ToString(Inv) +
                      " lit_shaders=" + shaders + " lights=" + lights.Count + " (spot " + counts[0] + ", directional " + counts[1] + ", point " + counts[2] +
                      "; important " + important + ", vertex " + vertex + ", lightmapped " + baked + ") changed=" + originals.Count);
        }

        // Shader.maximumLOD on every loaded lit sprite shader (three objects are named Sprites/Diffuse), and the
        // global keyword for the one-pass variants.
        // -mrb-lit, or the -mrb-scene-lit entry whose scene part the scene's name contains.
        string SceneLit()
        {
            foreach (string entry in List(settings.sceneLit) ?? new string[0])
            {
                int eq = entry.IndexOf('=');
                if (eq > 0 && scene.IndexOf(entry.Substring(0, eq), StringComparison.OrdinalIgnoreCase) >= 0) return entry.Substring(eq + 1);
            }
            return settings.lit;
        }

        // -mrb-lit-far: a range for all scenes, or the entry of scene=range,... whose scene part the scene's name
        // contains; 0 for none.
        float LitFar()
        {
            float range;
            foreach (string entry in List(settings.litFar) ?? new string[0])
            {
                int eq = entry.IndexOf('=');
                if (eq < 0 && float.TryParse(entry, NumberStyles.Float, Inv, out range)) return range;
                if (eq > 0 && scene.IndexOf(entry.Substring(0, eq), StringComparison.OrdinalIgnoreCase) >= 0 &&
                    float.TryParse(entry.Substring(eq + 1), NumberStyles.Float, Inv, out range)) return range;
            }
            return 0f;
        }

        static readonly string[] Keywords = { "MRB_LIT_PIXEL0", "MRB_LIT_LIST", "MRB_LIT_LIST8" };

        int ApplyShaders()
        {
            string before = lit;
            lit = SceneLit();
            if (before != lit && (before == "list" || before == "list8")) PerfLightList.Clear();
            int lod = -1;
            string keyword = null;
            switch (lit)
            {
                case "tint": lod = TintLod; break;
                case "onepass": lod = OnePassLod; break;
                case "vertex": lod = OnePassLod; keyword = "MRB_LIT_PIXEL0"; break;
                case "list": lod = OnePassLod; keyword = "MRB_LIT_LIST"; break;
                case "list8": lod = OnePassLod; keyword = "MRB_LIT_LIST8"; break;
                case "game": break;
                default: Debug.LogWarning("MRB_LIGHTS unknown -mrb-lit " + lit + ": game"); break;
            }
            foreach (string k in Keywords)
            {
                if (k == keyword) Shader.EnableKeyword(k);
                else Shader.DisableKeyword(k);
            }
            float far = LitFar();
            Shader.SetGlobalFloat("_MrbFarK", far > 0f ? 25f / (far * far) : 0f);
            litShaders.Clear();
            int count = 0;
            long scan = PerfCost.Start();
            Shader[] allShaders = Resources.FindObjectsOfTypeAll<Shader>();
            PerfCost.Stop("scanAll Shader", scan);
            foreach (Shader shader in allShaders)
            {
                if (Array.IndexOf(LitShaders, shader.name) < 0) continue;
                // tint only changes Pixel-Tint; Sprites/Diffuse would otherwise fall through to the one-pass LOD.
                int wanted = lod == TintLod && shader.name != TintShader ? -1 : lod;
                shader.maximumLOD = wanted;
                litShaders.Add(shader);
                count++;
            }
            return count;
        }

        bool Selected(Light light)
        {
            string type = light.type == LightType.Spot ? "spot" : light.type == LightType.Point ? "point" : null;
            if (type == null || Array.IndexOf(settings.types, type) < 0) return false;
            if (settings.scenes != null && !ContainsAny(scene, settings.scenes)) return false;
            if (settings.names != null && !ContainsAny(light.name, settings.names)) return false;
            return true;
        }

        static bool ContainsAny(string text, string[] parts)
        {
            foreach (string part in parts)
                if (text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        Original Remember(Light light)
        {
            Original original;
            int id = light.GetInstanceID();
            if (!originals.TryGetValue(id, out original))
            {
                original = new Original { light = light, mode = light.renderMode, mask = light.cullingMask };
                originals[id] = original;
            }
            return original;
        }

        static bool IsBaked(Light light)
        {
            return light.bakingOutput.isBaked;
        }

        static void SetBaked(Light light, bool baked)
        {
            LightBakingOutput output = light.bakingOutput;
            output.isBaked = baked;
            light.bakingOutput = output;
        }

        void Restore()
        {
            foreach (Original original in originals.Values)
            {
                if (original.light == null) continue;
                original.light.renderMode = original.mode;
                original.light.cullingMask = original.mask;
                if (original.bakedSet) SetBaked(original.light, original.baked);
            }
            originals.Clear();
            viewCulled.Clear();
        }

        // -mrb-scans cached: the lights from a registry (PerfSpawn.cs) instead of FindObjectsOfType<Light> every second
        // (8 ms on the console, in every level). FindObjectsOfType gives the lights of active GameObjects, in instance
        // id order (checked on the console with -mrb-light-order-check: the list's light order breaks ties in its
        // ranking), so the registry's are filtered and sorted the same way.
        static PerfFind lightFind;
        static readonly List<Light> found = new List<Light>();
        static readonly Comparison<Light> ById = (a, b) => a.GetInstanceID().CompareTo(b.GetInstanceID());
        int orderChecks, orderDiffers, orderLogged;

        void FindLights(List<Light> into)
        {
            into.Clear();
            if (lightFind == null) lightFind = new PerfFind(typeof(Light));
            List<Component> all = lightFind.All();
            for (int i = 0; i < all.Count; i++)
            {
                Light light = all[i] as Light;
                if (light != null && light.gameObject.activeInHierarchy) into.Add(light);
            }
            into.Sort(ById);
        }

        // -mrb-light-order-check: both ways, compared (MRB_LIGHTS order line every 10 checks).
        void CheckOrder(Light[] scanned)
        {
            FindLights(found);
            orderChecks++;
            bool same = found.Count == scanned.Length;
            for (int i = 0; same && i < scanned.Length; i++) same = found[i] == scanned[i];
            if (!same)
            {
                orderDiffers++;
                if (orderLogged++ < 5)
                {
                    var a = new System.Text.StringBuilder();
                    for (int i = 0; i < scanned.Length && i < 12; i++) a.Append(scanned[i].GetInstanceID()).Append(',');
                    var b = new System.Text.StringBuilder();
                    for (int i = 0; i < found.Count && i < 12; i++) b.Append(found[i].GetInstanceID()).Append(',');
                    Debug.Log("MRB_LIGHTS order differs: scan " + scanned.Length + " [" + a + "] registry " + found.Count + " [" + b + "]");
                }
            }
            if (orderChecks % 10 == 0) Debug.Log("MRB_LIGHTS order check: " + orderChecks + " checks, " + orderDiffers + " differ");
        }

        int shaderEpoch = -1;
        PerfSpawn.Feed shaderFeed;

        bool ShadersMayHaveChanged()
        {
            if (!PerfFind.Enabled) return true;
            if (shaderFeed == null) shaderFeed = PerfSpawn.Open();
            bool changed = !shaderFeed.Continuous || shaderFeed.Overflowed() || shaderEpoch != PerfFind.LevelEpoch;
            shaderEpoch = PerfFind.LevelEpoch;
            shaderFeed.Want();
            List<UnityEngine.Object> made = shaderFeed.Take();
            for (int i = 0; i < made.Count && !changed; i++)
            {
                // (PerfSpawn hands over every component of a clone: the renderers among them)
                Renderer r = made[i] as Renderer;
                if (r == null) continue;
                foreach (Material m in r.sharedMaterials)
                {
                    Shader shader = m != null ? m.shader : null;
                    if (shader != null && !litShaders.Contains(shader) && Array.IndexOf(LitShaders, shader.name) >= 0)
                    {
                        changed = true;
                        break;
                    }
                }
            }
            return changed;
        }

        void ScanLights()
        {
            lights.Clear();
            long scan = PerfCost.Start();
            if (PerfFind.Enabled && !orderCheck && loadingEpoch != PerfFind.LevelEpoch) FindLights(lights);
            else
            {
                Light[] scanned = FindObjectsOfType<Light>();
                lights.AddRange(scanned);
                if (orderCheck && loadingEpoch != PerfFind.LevelEpoch) CheckOrder(scanned);  // (the registry isn't used while loading)
            }
            PerfCost.Stop(PerfFind.Enabled && !orderCheck && loadingEpoch != PerfFind.LevelEpoch ? "registry Light" : "scan Light", scan);
            if (settings == null) return;
            foreach (Light light in lights)
            {
                if (light == null) continue;
                Original original;
                originals.TryGetValue(light.GetInstanceID(), out original);
                if (settings.baked == "on" || settings.baked == "off")
                {
                    bool wanted = settings.baked == "on";
                    if (IsBaked(light) != wanted)
                    {
                        original = Remember(light);
                        if (!original.bakedSet)
                        {
                            original.baked = IsBaked(light);
                            original.bakedSet = true;
                        }
                        SetBaked(light, wanted);
                    }
                }
                if ((original != null && original.applied) || !Selected(light)) continue;
                LightRenderMode baseMode = original != null ? original.mode : light.renderMode;
                int baseMask = original != null ? original.mask : light.cullingMask;
                LightRenderMode mode = baseMode;
                switch (settings.mode)
                {
                    case "auto": if (mode == LightRenderMode.ForcePixel) mode = LightRenderMode.Auto; break;
                    case "vertex": mode = LightRenderMode.ForceVertex; break;
                    case "pixel": mode = LightRenderMode.ForcePixel; break;
                }
                int mask = baseMask & ~settings.cullMask;
                if (mode == baseMode && mask == baseMask) continue;
                original = Remember(light);
                original.applied = true;
                light.renderMode = mode;
                if (!original.zeroed) light.cullingMask = mask;
            }
        }

        // -mrb-light-min & -mrb-light-cull-view: a light faded to (nearly) nothing, or a local point/spot light whose
        // sphere lies completely outside the orthographic camera view (+4 u margin, in non-list modes), gets culling
        // mask 0 until it brightens or approaches the view again.
        void FadeLights()
        {
            if (settings.min <= 0f && !settings.cullView) return;
            bool cullView = settings.cullView && lit != "list" && lit != "list8";
            float minX = 0f, maxX = 0f, minY = 0f, maxY = 0f;
            if (cullView)
            {
                Camera cam = PerfCache.MainCamera();
                if (cam != null && cam.orthographic && cam.isActiveAndEnabled)
                {
                    Vector3 cp = cam.transform.position;
                    float halfH = cam.orthographicSize;
                    float halfW = halfH * cam.aspect;
                    minX = cp.x - halfW - 4f;
                    maxX = cp.x + halfW + 4f;
                    minY = cp.y - halfH - 4f;
                    maxY = cp.y + halfH + 4f;
                }
                else cullView = false;
            }
            foreach (Light light in lights)
            {
                if (light == null) continue;
                int id = light.GetInstanceID();
                bool offView = false;
                if (cullView && (light.type == LightType.Point || light.type == LightType.Spot))
                {
                    Vector3 lp = light.transform.position;
                    float r = light.range;
                    if (lp.x + r < minX || lp.x - r > maxX || lp.y + r < minY || lp.y - r > maxY)
                        offView = true;
                }
                if (offView) viewCulled.Add(id);
                else viewCulled.Remove(id);
                bool dim = offView || (settings.min > 0f && (light.intensity < settings.min || Mathf.Max(light.color.r, Mathf.Max(light.color.g, light.color.b)) * light.intensity < settings.min));
                Original original;
                originals.TryGetValue(id, out original);
                if (dim && (original == null || !original.zeroed))
                {
                    original = Remember(light);
                    original.zeroed = true;
                    light.cullingMask = 0;
                }
                else if (!dim && original != null && original.zeroed)
                {
                    original.zeroed = false;
                    light.cullingMask = original.applied ? original.mask & ~settings.cullMask : original.mask;
                }
            }
        }
    }
}
