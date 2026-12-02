using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using UnityEngine;

// GPU cost switches other than lighting (docs/gpu.md; lighting is PerfLights.cs, docs/lighting.md). Flags come from
// Platform.Args (the command line; on the PS Vita ux0:data/MRB/args.txt) and again from ux0:data/MRB/lights.txt, the
// live file PerfLights reads too, every 2 s (its flags win over args.txt), so they switch without a restart:
//   -mrb-gpu-bcg game|auto
//        auto (default game for now, docs/gpu.md): Colorful's BrightnessContrastGamma, on the main camera of every scene, is disabled
//        while its settings are neutral (Brightness 0, Contrast 0, Gamma 1: the GAMMA option at 100). Then its
//        OnRenderImage is a plain copy, and having it on makes the camera draw into a render texture and copy that to
//        the screen. Re-enabled within 0.25 s when the option moves off 100. The picture is the same.
//   -mrb-gpu-berserk game|merged|lite|tint|off    (PerfGpuBerserk.cs; PS Vita default tint)
//        Berserk's GlitchEffect + ColorCorrectionRamp + LensDistortionBlur as one pass: merged (3 blur taps), lite (no
//        blur, one tap), game (the game's three passes); tint: none of them, one multiplying quad over the frame instead
//        (-mrb-gpu-berserk-tint r,g,b, default 0.99,0.76,0.79); off: none (measuring)
//   -mrb-gpu-delirium game|merged|pixel        (PerfGpuDelirium.cs; PS Vita default merged)
//        Delirium's Grayscale + Wiggle (Levels 5-3 and 8-2) as one pass: merged (the wave's offset per vertex of a
//        grid, -mrb-gpu-delirium-grid <columns>, default 40), pixel (per pixel, as the game), game (the game's two)
//   -mrb-gpu-heal game|light|shafts|lite|off   (PerfGpuHeal.cs; docs/perf.md, "The syringe's light and pulse"; PS Vita default lite)
//        an injection's light reaches only -mrb-gpu-heal-layers (light; default Body), a player's pulse without its sun
//        shafts (shafts), both (lite), or no light (off); game: the game's
//   -mrb-gpu-keep-rt on|game                   (PerfGpuKeepRt.cs; PS Vita default on) the image effects' temporary render textures kept in
//        Unity's pool between bursts (each burst created them again: 150-235 ms frames on the PS Vita)
//   -mrb-gpu-depth game|auto
//        auto: SunshaftEffect sets the camera's depthTextureMode to Depth when it first runs (a
//        Moscow Mule fatality, Nekro's ending) and nothing clears it, so from then on every frame renders a depth
//        texture before the scene. auto sets Depth from the effect's state just before each camera culls
//        (Camera.onPreCull): off while the SunshaftEffect is disabled, and on again in the same frame the game enables
//        it, before that frame's depth texture and image effects, so the effect never samples a released texture (the
//        earlier auto cleared it every 0.25 s and left the first frame to the effect, which sets Depth only after the
//        camera rendered). Default still game until checked on the console.
//   -mrb-gpu-res native|pixel|<w>x<h>|<scale>  (PerfGpuRes.cs)
//        the main camera draws into a smaller render texture, drawn to the screen at full size by one more pass.
//        pixel: one texel per art pixel, point-sampled: 0.5 (480x270) where the camera's default size is 5.4,
//        0.625 in the eight unzoomed scenes (6.75: 2-3, 6-3, 7-3, 8-3, 8-5, Survival 6-8)
//   -mrb-gpu-res-filter bilinear|point          how that pass samples (default bilinear; point with pixel)
//   -mrb-gpu-particles <f>                      particle emission (rate and bursts) times f (default 1, the game's)
//   -mrb-gpu-particle-names <a,b>               only systems whose GameObject name contains one of these (Rain,Snow);
//                                               the snow PerfSnow split or thinned isn't scaled (-mrb-snow game first)
//   -mrb-gpu-hide <a,b>                         measuring aid: renderers whose sorting layer or GameObject name contains
//                                               one of these aren't drawn (Background, Parallax)
//                                               (a list may use + for the commas, in -mrb-light-alt variants)
//   -mrb-gpu-overdraw [<s>]                     debug view (PerfGpuOverdraw.cs): every renderer draws a counting
//                                               shader that adds 8/255 per layer, canvases off; with s, an
//                                               MRB_GPU_OVERDRAW histogram of the frame every s seconds
//   -mrb-gpu-overdraw-ui                        with it, the canvases' Graphics count too (the menus are all UI)
//   -mrb-gpu-overdraw-only <a,b>                with it, only renderers whose shader or GameObject name contains one of
//                                               these switch (bisecting which materials cost the frame), canvases stay on
//   -mrb-gpu-gamma-test <t:v,...>               test aid: at t seconds of real time, the GAMMA option to v the way the
//                                               options menus do (Toolbox.gamma, GameManager.camera_zoom.UpdateGamma),
//                                               and the effect's state logged 1 s later (MRB_GPU gamma test)
//   -mrb-gpu-probe <s>                          an MRB_GPU line every s seconds (PerfGpuProbe.cs): full-screen passes,
//                                               image effects, render textures, estimated fill by kind
// One MRB_GPU_SETTINGS line at start, scene load and each change. Off the PS Vita nothing runs unless a -mrb-gpu flag
// is given (the PC copy, for testing); the defaults there are the game's.
namespace MrbCompat
{
    public class PerfGpu : MonoBehaviour
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static PerfGpu instance;

        public class Settings
        {
            public string bcg = "game", depth = "game";
            public string berserk = "game";  // PerfGpuBerserk.cs
            public Color? berserkTint;  // -mrb-gpu-berserk-tint r,g,b
            public string delirium = "game";  // PerfGpuDelirium.cs
            public int deliriumGrid = PerfGpuDelirium.DefaultGrid;
            public string deliriumTestShader;  // test aid: another shader's pass 0 draws the grid (the PC copy)
            public string heal = "game", healLayers;  // PerfGpuHeal.cs
            public string keepRt = "game";  // PerfGpuKeepRt.cs
            public float scale = 1f;
            public int width, height;  // explicit render size, or 0 for scale
            public bool pixel;  // scale from the camera's default size
            public string filter = "bilinear";
            public string[] resSkip;  // scenes kept at native res (CPU-bound scenes where RT+presenter costs FPS)
            public float particles = 1f;
            public string[] particleNames, hide;
            public float overdraw = -1f;  // < 0 off; 0 on; > 0 on, with a histogram every s
            public bool overdrawUi;
            public string[] overdrawOnly;  // only renderers whose shader or name contains one of these
            public float probe;

            public bool Scaled
            {
                get { return pixel || width > 0 || scale < 0.999f; }
            }

            public string Describe()
            {
                return "bcg=" + bcg + " depth=" + depth + " berserk=" + berserk + " delirium=" + delirium +
                       (deliriumGrid != PerfGpuDelirium.DefaultGrid ? " delirium_grid=" + deliriumGrid : "") + " heal=" + heal + (healLayers != null ? " heal_layers=" + healLayers : "") + " keep_rt=" + keepRt + " res=" + (pixel ? "pixel" : width > 0 ? width + "x" + height : scale < 0.999f ? scale.ToString(Inv) : "native") +
                       (Scaled ? " filter=" + filter : "") + (Scaled && resSkip != null ? " res_skip=" + string.Join(",", resSkip) : "") + " particles=" + particles.ToString(Inv) +
                       (particleNames != null ? " particle_names=" + string.Join(",", particleNames) : "") +
                       (hide != null ? " hide=" + string.Join(",", hide) : "") +
                       (overdraw >= 0f ? " overdraw=" + overdraw.ToString(Inv) + (overdrawUi ? "+ui" : "") + (overdrawOnly != null ? " only=" + string.Join(",", overdrawOnly) : "") : "") + (probe > 0f ? " probe=" + probe.ToString(Inv) : "");
            }
        }

        public static Settings Parse(string[] words, bool vita)
        {
            Settings s = new Settings();
            if (vita)
            {
                // bcg auto: build 19's version left the effect off in the menu after GAMMA 100 -> 101 -> 100 -> 99;
                // the stateless rework passed that exact sequence in Vita3K on build 20 (docs/gpu.md). About 2 ms a frame.
                s.bcg = "auto";
                // Berserk's three camera effects replaced by one multiplying quad (PerfGpuBerserk.cs; docs/perf.md, Berserk):
                // the owner's choice on 2026-11-30 (59.5 fps in 3-2's Berserk against 41.5 with merged).
                s.berserk = "tint";
                // Delirium's Grayscale and Wiggle as one pass, the wave per vertex (PerfGpuDelirium.cs): 5-3 was a flat
                // 30 fps on the Wiggle pass alone (docs/perf.md, "Level 5-3's Delirium").
                s.delirium = "merged";
                // An injection's or a sampling's light on the characters only, and a player's pulse without sun shafts
                // (PerfGpuHeal.cs; docs/perf.md, "The syringe's light and pulse").
                s.heal = "lite";
                // The image effects' render textures kept between bursts: each burst made them again (150-235 ms).
                s.keepRt = "on";
                // Render the pixel-art world at native art-pixel resolution (480x270 exact 2x integer scale on
                // standard scenes, 600x338 on unzoomed scenes) while overlaid HUD canvases render at full 960x544.
                // Menu/Loading/Credits and CPU-bound scenes (where RT + presenter costs 1-3 fps) stay native.
                // Cuts GPU fillrate 2.5-4x (+8-15 fps in 2-3, 4-1, 4-4, 7-3, 8-1).
                s.pixel = true;
                s.filter = "point";
                s.resSkip = new[] { "2-2", "5-5", "6-2", "8-3", "8-5" };
                // depth stays the game's: suspected use-after-free (docs/loading.md, "Texture lifetimes"). Clearing
                // Depth releases the camera's depth texture; when the game enables SunshaftEffect again, its
                // OnRenderImage sets Depth only after that frame's camera has rendered, and its composite samples
                // _CameraDepthTexture, still the released texture, in that frame.
            }
            string v;
            if ((v = Value(words, "-mrb-gpu-bcg")) != null) s.bcg = v.ToLowerInvariant();
            if ((v = Value(words, "-mrb-gpu-depth")) != null) s.depth = v.ToLowerInvariant();
            if ((v = Value(words, "-mrb-gpu-berserk")) != null) s.berserk = v.ToLowerInvariant();
            if (s.berserk != "game" && s.berserk != "merged" && s.berserk != "lite" && s.berserk != "tint" && s.berserk != "off") s.berserk = "game";
            if ((v = Value(words, "-mrb-gpu-berserk-tint")) != null)
            {
                string[] parts = v.Split(',');
                float r, g, b;
                if (parts.Length == 3 && float.TryParse(parts[0], NumberStyles.Float, Inv, out r) && float.TryParse(parts[1], NumberStyles.Float, Inv, out g) &&
                    float.TryParse(parts[2], NumberStyles.Float, Inv, out b))
                    s.berserkTint = new Color(r, g, b, 1f);
            }
            if ((v = Value(words, "-mrb-gpu-delirium")) != null) s.delirium = v.ToLowerInvariant();
            if (s.delirium != "game" && s.delirium != "merged" && s.delirium != "pixel") s.delirium = "game";
            int grid;
            if ((v = Value(words, "-mrb-gpu-delirium-grid")) != null && int.TryParse(v, NumberStyles.Integer, Inv, out grid) && grid >= 1 && grid <= 256)
                s.deliriumGrid = grid;
            s.deliriumTestShader = Value(words, "-mrb-gpu-delirium-test-shader");
            if ((v = Value(words, "-mrb-gpu-heal")) != null) s.heal = PerfGpuHeal.Normal(v);
            if ((v = Value(words, "-mrb-gpu-heal-layers")) != null) s.healLayers = v;
            if ((v = Value(words, "-mrb-gpu-keep-rt")) != null) s.keepRt = v.ToLowerInvariant() == "on" ? "on" : "game";
            if ((v = Value(words, "-mrb-gpu-res")) != null)
            {
                v = v.ToLowerInvariant();
                s.pixel = false;
                s.width = 0;
                s.height = 0;
                s.scale = 1f;
                s.filter = "bilinear";
                string[] parts = v.Split('x');
                int w, h;
                float f;
                if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.Integer, Inv, out w) && int.TryParse(parts[1], NumberStyles.Integer, Inv, out h) &&
                    w >= 64 && h >= 64)
                {
                    s.width = w;
                    s.height = h;
                    s.resSkip = null;
                }
                else if (v == "pixel")
                {
                    s.pixel = true;
                    s.filter = "point";
                }
                else if (float.TryParse(v, NumberStyles.Float, Inv, out f) && f >= 0.25f && f <= 1f)
                {
                    s.scale = f;
                    s.resSkip = null;
                }
                else if (v != "native" && v != "game") Debug.LogWarning("MRB_GPU unknown -mrb-gpu-res " + v);
            }
            if ((v = Value(words, "-mrb-gpu-res-skip")) != null) s.resSkip = List(v);
            if ((v = Value(words, "-mrb-gpu-res-filter")) != null) s.filter = v.ToLowerInvariant();
            float n;
            if ((v = Value(words, "-mrb-gpu-particles")) != null && float.TryParse(v, NumberStyles.Float, Inv, out n) && n >= 0f) s.particles = n;
            s.particleNames = List(Value(words, "-mrb-gpu-particle-names"));
            s.hide = List(Value(words, "-mrb-gpu-hide"));
            int at = LastIndex(words, "-mrb-gpu-overdraw");
            if (at >= 0)
            {
                s.overdraw = 0f;
                if (at + 1 < words.Length && float.TryParse(words[at + 1], NumberStyles.Float, Inv, out n)) s.overdraw = n;
                else if (at + 1 < words.Length && words[at + 1] == "off") s.overdraw = -1f;
            }
            s.overdrawUi = LastIndex(words, "-mrb-gpu-overdraw-ui") >= 0;
            s.overdrawOnly = List(Value(words, "-mrb-gpu-overdraw-only"));
            if ((v = Value(words, "-mrb-gpu-probe")) != null && float.TryParse(v, NumberStyles.Float, Inv, out n)) s.probe = n;
            return s;
        }

        static int LastIndex(string[] words, string flag)
        {
            int found = -1;
            for (int i = 0; i < words.Length; i++)
                if (words[i] == flag) found = i;
            return found;
        }

        static string Value(string[] words, string flag)
        {
            int i = LastIndex(words, flag);
            return i >= 0 && i + 1 < words.Length ? words[i + 1] : null;
        }

        static string[] List(string value)
        {
            if (value == null || value == "-" || value == "none") return null;
            // ('+' too: -mrb-light-alt's variants turn commas into spaces)
            return value.Split(new[] { ',', '+' }, StringSplitOptions.RemoveEmptyEntries);
        }

        internal static bool ContainsAny(string text, string[] parts)
        {
            if (text == null) return false;
            foreach (string part in parts)
                if (text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        static bool AnyGpuFlag(string[] words)
        {
            foreach (string word in words)
                if (word.StartsWith("-mrb-gpu-", StringComparison.Ordinal)) return true;
            return false;
        }

        // From a RuntimeInitializeOnLoadMethod on the PS Vita, and from GameManager.Awake and Toolbox.Awake
        // (tools/rewriter/PerfGpuPasses.cs: the PC player runs no RuntimeInitializeOnLoadMethod of MrbCompat).
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        public static void Install()
        {
            PerfSnow.Install();  // the snow tiles (PerfSnow.cs), from the same calls on the PC
            if (instance != null) return;
            try
            {
                if (!Platform.Vita && !AnyGpuFlag(Platform.Args)) return;
                GameObject holder = new GameObject("MrbPerfGpu");
                holder.hideFlags = HideFlags.HideAndDontSave;
                DontDestroyOnLoad(holder);
                instance = holder.AddComponent<PerfGpu>();
                PerfGpuHeal.InstallTest();
                PerfGpuBerserkTest.Install();
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_GPU install failed: " + exception);
            }
        }

        // The last MRB_GPU or MRB_GPU_OVERDRAW line (a test scene's label).
        public static string LastLine = "";

        public static string F(double value, int decimals)
        {
            return value.ToString("F" + decimals, Inv);
        }

        public static string SceneName()
        {
            return (UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? "").Replace(' ', '_');
        }

        public static Settings Current
        {
            get { return instance != null ? instance.settings : null; }
        }

        // For a test scene: these flags on top of args.txt, now.
        public static void Set(string flags)
        {
            Install();
            if (instance == null) return;
            instance.Apply(Parse(Merge(Platform.Args, flags), Platform.Vita), "set");
        }

        static string[] Merge(string[] args, string extra)
        {
            List<string> words = new List<string>(args);
            words.AddRange(extra.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
            return words.ToArray();
        }

        Settings settings;
        string liveText = "";
        float nextLive, nextEffects, nextParticles, nextHide, nextProbe;
        int altSeen;

        // BrightnessContrastGamma and SunshaftEffect, found by name: MrbCompat doesn't reference the game.
        Type bcgType, sunshaftType;
        FieldInfo toolboxGamma;  // Toolbox.gamma, the GAMMA option (80-120, 100 neutral)
        FieldInfo bcgBrightness, bcgContrast, bcgGamma;
        bool typesLooked;

        class ParticleOriginal
        {
            public ParticleSystem system;
            public ParticleSystem.MinMaxCurve rate;
            public ParticleSystem.Burst[] bursts;
        }

        readonly Dictionary<int, ParticleOriginal> particleOriginals = new Dictionary<int, ParticleOriginal>();
        readonly Dictionary<int, Renderer> hidden = new Dictionary<int, Renderer>();
        PerfFind rendererFind;

        void Start()
        {
            isLevel85 = SceneName() == "Level_8-5";
            ReadLive(true);
            if (settings == null) Apply(Parse(Platform.Args, Platform.Vita), "start");
        }

        // The active scene changed (OnLevelWasLoaded didn't come for the levels on the console: the game loads them
        // asynchronously behind its Loading scene).
        int sceneIndex = -2;
        bool isLevel85;

        void SceneChanged()
        {
            isLevel85 = SceneName() == "Level_8-5";
            particleSpawnSeen = -1;
            particleEpochSeen = -1;
            particleSceneSig = int.MinValue;
            particleOriginals.Clear();
            hidden.Clear();
            nextEffects = nextParticles = nextHide = 0f;
            PerfGpuRes.SceneLoaded();
            PerfGpuOverdraw.SceneLoaded();
            Log("scene");
        }

        // -mrb-gpu-gamma-test
        List<KeyValuePair<float, int>> gammaSteps;
        float gammaCheck = -1f;

        void GammaTest(float now)
        {
            if (gammaSteps == null)
            {
                gammaSteps = new List<KeyValuePair<float, int>>();
                string list = Platform.Value("-mrb-gpu-gamma-test");
                if (list != null)
                    foreach (string item in list.Split(','))
                    {
                        string[] pair = item.Split(':');
                        float t;
                        int v;
                        if (pair.Length == 2 && float.TryParse(pair[0], NumberStyles.Float, Inv, out t) && int.TryParse(pair[1], NumberStyles.Integer, Inv, out v))
                            gammaSteps.Add(new KeyValuePair<float, int>(t, v));
                    }
            }
            if (gammaCheck > 0f && now >= gammaCheck)
            {
                gammaCheck = -1f;
                foreach (Camera camera in Camera.allCameras)
                {
                    Behaviour b = bcgType != null ? camera.GetComponent(bcgType) as Behaviour : null;
                    if (b != null) Debug.Log("MRB_GPU gamma test state " + camera.name + " enabled=" + b.enabled + GammaText(b));
                }
            }
            if (gammaSteps.Count == 0 || now < gammaSteps[0].Key) return;
            int value = gammaSteps[0].Value;
            gammaSteps.RemoveAt(0);
            gammaCheck = now + 1f;
            try
            {
                LookUpTypes();
                if (toolboxGamma != null) toolboxGamma.SetValue(null, value);
                object zoom = null;
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type manager = assembly.GetType("GameManager", false);
                    if (manager == null) continue;
                    FieldInfo field = manager.GetField("camera_zoom", BindingFlags.Public | BindingFlags.Static);
                    zoom = field != null ? field.GetValue(null) : null;
                    break;
                }
                if (zoom != null && !(zoom is UnityEngine.Object && (UnityEngine.Object)zoom == null))
                    zoom.GetType().GetMethod("UpdateGamma").Invoke(zoom, null);
                Debug.Log("MRB_GPU gamma test -> " + value + (zoom == null ? " (no camera_zoom)" : ""));
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_GPU gamma test failed: " + exception.Message);
            }
        }

        static readonly int costLateUpdate = PerfCost.Id("PerfGpu.LateUpdate");

        void LateUpdate()
        {
            long costStart = PerfCost.Start();
            try { LateUpdateTimed(); }
            finally { PerfCost.Stop(costLateUpdate, costStart); }
        }

        void LateUpdateTimed()
        {
            if (settings == null) return;
            GammaTest(Time.realtimeSinceStartup);
            int active = UnityEngine.SceneManagement.SceneManager.GetActiveScene().buildIndex;  // no string a frame
            if (active != sceneIndex)
            {
                bool first = sceneIndex == -2;
                sceneIndex = active;
                if (!first) SceneChanged();
            }
            float now = Time.realtimeSinceStartup;
            if (now >= nextLive)
            {
                nextLive = now + 2f;
                ReadLive(false);
            }
            if (PerfLights.AltVersion != altSeen)
            {
                // -mrb-light-alt switched (PerfLights): its added words apply to these flags too.
                altSeen = PerfLights.AltVersion;
                Apply(Parse(Merge(Merge(Platform.Args, liveText), PerfLights.AltExtra), Platform.Vita), PerfLights.AltExtra.Length > 0 ? "alt b" : "alt a");
            }
            if (now >= nextEffects)
            {
                nextEffects = now + 0.25f;
                ManageEffects();
            }
            if (now >= nextParticles && (settings.particles != 1f || particleOriginals.Count > 0 || (Platform.Vita && isLevel85)))
            {
                nextParticles = now + 0.5f;
                ScaleParticles();
            }
            if (now >= nextHide && (settings.hide != null || hidden.Count > 0))
            {
                nextHide = now + 0.5f;
                Hide();
            }
            PerfGpuRes.Update(settings);
            PerfGpuBerserk.FrameEnd();
            PerfGpuDelirium.FrameEnd();
            PerfGpuHeal.Tick(now);
            PerfGpuKeepRt.Tick(now);
            PerfGpuOverdraw.Update(this, settings);
            if (settings.probe > 0f && now >= nextProbe)
            {
                nextProbe = now + settings.probe;
                PerfGpuProbe.Log(now);
            }
        }

        void ReadLive(bool first)
        {
            if (!Platform.Vita) return;
            try
            {
                string text = PerfLive.LightsText();
                if (text.Length == 0)
                {
                    if (liveText.Length > 0)
                    {
                        liveText = "";
                        Apply(Parse(Platform.Args, true), "live file removed");
                    }
                    return;
                }
                if (!first && text == liveText) return;
                liveText = text;
                Apply(Parse(Merge(Platform.Args, text), true), "live file");
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_GPU reading " + PerfLights.LiveFile + ": " + exception.Message);
            }
        }

        void Apply(Settings next, string why)
        {
            // The particle and hide settings start again from the game's state.
            particleSpawnSeen = -1;
            particleEpochSeen = -1;
            particleSceneSig = int.MinValue;
            foreach (ParticleOriginal original in particleOriginals.Values)
                if (original.system != null) Restore(original);
            particleOriginals.Clear();
            foreach (Renderer r in hidden.Values)
                if (r != null) r.enabled = true;
            hidden.Clear();
            settings = next ?? new Settings();
            nextEffects = nextParticles = nextHide = 0f;
            ManageEffects();
            ScaleParticles();
            Hide();
            PerfGpuBerserk.Apply(settings);
            PerfGpuDelirium.Apply(settings);
            PerfGpuHeal.Apply(settings);
            PerfGpuKeepRt.Apply(settings);
            PerfGpuRes.SettingsChanged();
            Log(why);
        }

        void Log(string why)
        {
            Debug.Log("MRB_GPU_SETTINGS " + why + " scene=" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + " " +
                      (settings != null ? settings.Describe() : "-") + " quality=" + QualitySettings.names[QualitySettings.GetQualityLevel()] +
                      " aa=" + QualitySettings.antiAliasing + " aniso=" + QualitySettings.anisotropicFiltering + " screen=" + Screen.width + "x" + Screen.height);
        }

        void LookUpTypes()
        {
            if (typesLooked) return;
            typesLooked = true;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (bcgType == null) bcgType = assembly.GetType("Colorful.BrightnessContrastGamma", false);
                if (sunshaftType == null) sunshaftType = assembly.GetType("SunshaftEffect", false);
                Type toolbox = assembly.GetType("Toolbox", false);
                if (toolboxGamma == null && toolbox != null)
                {
                    toolboxGamma = toolbox.GetField("gamma", BindingFlags.Public | BindingFlags.Static);
                    if (toolboxGamma != null && toolboxGamma.FieldType != typeof(int)) toolboxGamma = null;
                }
            }
            if (bcgType != null)
            {
                bcgBrightness = bcgType.GetField("Brightness");
                bcgContrast = bcgType.GetField("Contrast");
                bcgGamma = bcgType.GetField("Gamma");
                if (bcgBrightness == null || bcgContrast == null || bcgGamma == null) bcgType = null;
            }
            Debug.Log("MRB_GPU types: BrightnessContrastGamma " + (bcgType != null ? "found" : "missing") + ", SunshaftEffect " +
                      (sunshaftType != null ? "found" : "missing") + ", Toolbox.gamma " + (toolboxGamma != null ? "found" : "missing"));
        }

        bool Neutral(Behaviour bcg)
        {
            // BrightnessContrastGamma.OnRenderImage's own test for a plain copy, and the GAMMA option itself at 100
            // (whatever path writes it to the effect, it is never off while the option isn't neutral).
            if (toolboxGamma != null && (int)toolboxGamma.GetValue(null) != 100) return false;
            return (float)bcgBrightness.GetValue(bcg) == 0f && (float)bcgContrast.GetValue(bcg) == 0f && (float)bcgGamma.GetValue(bcg) == 1f;
        }

        string GammaText(Behaviour b)
        {
            return " option=" + (toolboxGamma != null ? toolboxGamma.GetValue(null).ToString() : "?") + " Gamma=" + ((float)bcgGamma.GetValue(b)).ToString(Inv);
        }

        // Stateless: every 0.25 s each BrightnessContrastGamma in a loaded scene, enabled or not (FindObjectsOfTypeAll
        // finds disabled ones too), is set to (not neutral) under auto. The game never sets the effect's enabled itself,
        // so no list of what was disabled is kept (a list lost an effect after a scene change in build 11, and in build
        // 19 in Vita3K the effect stayed off after GAMMA went 100 -> 101 -> 100 -> 99). The ids touched are kept only to
        // enable them again when the setting goes back to game.
        readonly Dictionary<int, Behaviour> bcgTouched = new Dictionary<int, Behaviour>();
        PerfFind bcgFind;
        readonly List<UnityEngine.Object> bcgList = new List<UnityEngine.Object>();
        string bcgLast = "";

        void Prune()
        {
            var gone = new List<int>();
            foreach (KeyValuePair<int, Behaviour> pair in bcgTouched)
                if (pair.Value == null) gone.Add(pair.Key);
            foreach (int id in gone) bcgTouched.Remove(id);
        }

        void ManageEffects()
        {
            if (settings == null) return;
            LookUpTypes();
            bool autoBcg = settings.bcg == "auto" && bcgType != null;
            if (bcgType != null)
            {
                if (autoBcg)
                {
                    long scan = PerfCost.Start();
                    // -mrb-scans cached: from a registry of the type (PerfSpawn.cs), which holds the same objects as
                    // this search, instead of walking every loaded object 4 times a second.
                    IList<UnityEngine.Object> effects;
                    if (PerfFind.Enabled)
                    {
                        if (bcgFind == null) bcgFind = new PerfFind(bcgType);
                        bcgList.Clear();
                        foreach (Component c in bcgFind.All()) bcgList.Add(c);
                        effects = bcgList;
                    }
                    else effects = Resources.FindObjectsOfTypeAll(bcgType);
                    PerfCost.Stop("scanAll BrightnessContrastGamma", scan);
                    foreach (UnityEngine.Object o in effects)
                    {
                        Behaviour b = o as Behaviour;
                        if (b == null || !b.gameObject.scene.IsValid()) continue;  // assets and prefabs
                        bool wanted = !Neutral(b);
                        if (b.enabled != wanted)
                        {
                            b.enabled = wanted;
                            if (bcgTouched.Count > 64) Prune();
                            int id = b.GetInstanceID();
                            bcgTouched[id] = b;
                            string gamma = GammaText(b);
                            bcgLast = id + (wanted ? " on" : " off") + gamma;
                            Debug.Log("MRB_GPU bcg " + (wanted ? "on " : "off ") + b.name + (wanted ? " (not neutral)" : " (neutral)") + gamma);
                        }
                    }
                }
                else if (bcgTouched.Count > 0)
                {
                    foreach (Behaviour b in bcgTouched.Values)
                        if (b != null && !b.enabled)
                        {
                            b.enabled = true;
                            Debug.Log("MRB_GPU bcg on " + b.name + " (setting game)");
                        }
                    bcgTouched.Clear();
                }
            }
            // -mrb-gpu-depth auto is handled per camera render (PerfGpuBerserk.PreCull): see there.
        }

        static readonly string[] DefaultRainNames = { "Rain", "_Test" };
        PerfFind particleFind;
        readonly List<ParticleSystem> particleScratch = new List<ParticleSystem>();
        int particleSpawnSeen = -1, particleEpochSeen = -1, particleSceneSig = int.MinValue;

        static int SceneSig()
        {
            int count = UnityEngine.SceneManagement.SceneManager.sceneCount, sum = count * 7919;
            for (int i = 0; i < count; i++) sum = sum * 31 + UnityEngine.SceneManagement.SceneManager.GetSceneAt(i).GetHashCode();
            return sum;
        }

        // Disable RGBSplit while its Amount is 0 (no-op Graphics.Blit in Phase 4 before Real Nekro is damaged),
        // matching -mrb-gpu-bcg auto: avoids a 6 ms/frame 960x540 RT pass that changes zero pixels.
        public static void SyncRgbSplit(Behaviour rgbSplit, float amount)
        {
            if (rgbSplit == null) return;
            Settings s = instance != null ? instance.settings : null;
            if (s == null || s.bcg != "auto") return;
            bool want = amount > 0.001f;
            if (rgbSplit.enabled != want) rgbSplit.enabled = want;
        }

        // -mrb-gpu-particles: emission rate and bursts times f; the originals come back when f returns to 1.
        void ScaleParticles()
        {
            if (settings == null) return;
            float f = settings.particles;
            string[] names = settings.particleNames;
            if (f == 1f && names == null && Platform.Vita && isLevel85)
            {
                f = 0.5f;
                names = DefaultRainNames;
            }
            int changed = 0;
            if (f == 1f)
            {
                foreach (ParticleOriginal original in particleOriginals.Values)
                    if (original.system != null) Restore(original);
                particleOriginals.Clear();
                particleSpawnSeen = -1;
                particleEpochSeen = -1;
                particleSceneSig = int.MinValue;
                return;
            }
            IEnumerable<ParticleSystem> systems;
            if (PerfFind.Enabled)
            {
                int epoch = PerfFind.LevelEpoch;
                int sig = SceneSig();
                int made = PerfSpawn.Made;
                if (particleFind != null && particleSpawnSeen == made && particleEpochSeen == epoch && particleSceneSig == sig) return;
                if (particleFind == null) particleFind = new PerfFind(typeof(ParticleSystem));
                List<Component> all = particleFind.All();
                // Cache the exact spawn generation that All() actually consumed once synchronized.
                if (particleFind.Valid)
                {
                    particleSpawnSeen = particleFind.LastMade;
                    particleEpochSeen = epoch;
                    particleSceneSig = sig;
                }
                particleScratch.Clear();
                for (int i = 0; i < all.Count; i++)
                {
                    ParticleSystem ps = all[i] as ParticleSystem;
                    // Scale inactive scene systems too so activating one later (e.g. Weapon.cs) inherits scaling.
                    if (ps != null) particleScratch.Add(ps);
                }
                systems = particleScratch;
            }
            else systems = FindObjectsOfType<ParticleSystem>();
            foreach (ParticleSystem system in systems)
            {
                int id = system.GetInstanceID();
                if (particleOriginals.ContainsKey(id)) continue;
                if (names != null && !ContainsAny(system.name, names)) continue;
                if (PerfSnow.Manages(system)) continue;  // its rate is PerfSnow's share of the game's (PerfSnow.cs)
                ParticleSystem.EmissionModule emission = system.emission;
                ParticleOriginal original = new ParticleOriginal { system = system, rate = emission.rateOverTime };
                original.bursts = new ParticleSystem.Burst[emission.burstCount];
                if (original.bursts.Length > 0) emission.GetBursts(original.bursts);
                particleOriginals[id] = original;
                emission.rateOverTime = Scaled(original.rate, f);
                if (original.bursts.Length > 0)
                {
                    ParticleSystem.Burst[] bursts = new ParticleSystem.Burst[original.bursts.Length];
                    for (int i = 0; i < bursts.Length; i++)
                        bursts[i] = new ParticleSystem.Burst(original.bursts[i].time, (short)Mathf.RoundToInt(original.bursts[i].minCount * f),
                                                             (short)Mathf.RoundToInt(original.bursts[i].maxCount * f));
                    emission.SetBursts(bursts);
                }
                changed++;
            }
            if (changed > 0) Debug.Log("MRB_GPU particles x" + f.ToString(Inv) + ": " + changed + " more systems (" + particleOriginals.Count + " in all)");
        }

        internal static ParticleSystem.MinMaxCurve Scaled(ParticleSystem.MinMaxCurve curve, float f)
        {
            ParticleSystem.MinMaxCurve scaled = curve;
            switch (curve.mode)
            {
                case ParticleSystemCurveMode.Constant:
                    scaled.constantMax = curve.constantMax * f;
                    break;
                case ParticleSystemCurveMode.TwoConstants:
                    scaled.constantMin = curve.constantMin * f;
                    scaled.constantMax = curve.constantMax * f;
                    break;
                default:
                    scaled.curveMultiplier = curve.curveMultiplier * f;
                    break;
            }
            return scaled;
        }

        static void Restore(ParticleOriginal original)
        {
            ParticleSystem.EmissionModule emission = original.system.emission;
            emission.rateOverTime = original.rate;
            if (original.bursts.Length > 0) emission.SetBursts(original.bursts);
        }

        // -mrb-gpu-hide: for measuring what a layer costs on the console (its frame time with and without it).
        void Hide()
        {
            if (settings == null) return;
            if (settings.hide == null)
            {
                foreach (Renderer r in hidden.Values)
                    if (r != null) r.enabled = true;
                if (hidden.Count > 0) Debug.Log("MRB_GPU hide: " + hidden.Count + " renderers back");
                hidden.Clear();
                return;
            }
            int added = 0;
            // From the registry (-mrb-scans cached): a search every 0.5 s would cost the hidden variant 5-13 ms each time.
            IList<Component> found = PerfFind.Enabled ? (IList<Component>)(rendererFind ?? (rendererFind = new PerfFind(typeof(Renderer)))).All() : null;
            Renderer[] searched = found == null ? FindObjectsOfType<Renderer>() : null;
            int count = found != null ? found.Count : searched.Length;
            for (int i = 0; i < count; i++)
            {
                Renderer r = found != null ? found[i] as Renderer : searched[i];
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                if (!ContainsAny(r.sortingLayerName, settings.hide) && !ContainsAny(r.name, settings.hide)) continue;
                r.enabled = false;
                hidden[r.GetInstanceID()] = r;
                added++;
            }
            if (added > 0) Debug.Log("MRB_GPU hide " + string.Join(",", settings.hide) + ": " + added + " more renderers (" + hidden.Count + " in all)");
        }
    }
}
