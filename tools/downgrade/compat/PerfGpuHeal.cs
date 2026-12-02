using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEngine;

// -mrb-gpu-heal game|light|shafts|lite|off (PerfGpu.cs; docs/perf.md, "The syringe's light and pulse"): what a drug
// injection costs. Every injection (a heal, Berserk) and every sampling of a body or a player does two things:
//   - The player's ActionPoint/Light (a point light, intensity 8, range 1, culling mask everything), off in the prefab,
//     is enabled for the whole Inject animation (Player.LaunchInject to EndInject: 3.2 s), tinted by the syringe.
//     Under onepass (the PS Vita default) a lit sprite with a point or spot light among its first four draws the
//     per-pixel lighting (MrbLit.cginc: 39 cycles a pixel against about 5 for Sprites/Diffuse), so every background,
//     floor and decor sprite whose bounds the light's sphere touches pays it over its whole area.
//   - CameraZoom.Pulse(player) at the injection: SunshaftEffect (5 passes, its depth texture), Blur, FisheyeEffect and
//     LoFiPalette for about 0.2 s. SunshaftEffect sets the camera's depthTextureMode to Depth and nothing clears it
//     (-mrb-gpu-depth game), so after the first injection of a scene every frame renders a depth texture.
// The modes:
//   game    the game's
//   light   the light reaches only the layers of -mrb-gpu-heal-layers (default Body: the characters' bodies), so the
//           backgrounds keep their vertex lighting; the glow stays on the player
//   shafts  a player's pulse has no sun shafts (CameraZoom.Pulse gets null for its player: the game's own pulse for
//           explosions), so no sun-shaft passes and no depth texture; zoom, fisheye, blur and palette as the game's
//   lite    light and shafts
//   off     shafts, and no light at all (culling mask 0): to measure the light's whole cost
// How: the light's culling mask is set on each player's light (GameManager.GetPlayers, every 0.5 s while not game),
// the game's own mask kept and put back with game; the game only ever sets the light's enabled and colour. The
// pulse: the rewriter (PerfGpuPasses.cs, HookHealPulse) starts CameraZoom.Pulse(Player, bool) with
//   if (PerfGpuHeal.DropShafts()) player = null;
// Under game: one static bool read per pulse and nothing per frame.
//
// -mrb-heal-test <s> (a test, docs/perf.md): every s seconds of a level (from 10 s in) player 1 heals: its life to
// half, its syringe full, then the game's own Player.LaunchInject with injection_type "life" (the bot's and the
// Life button's path). Each heal logs one line:
//   MRB_HEAL n= mode= scene= before=<frames/mean ms/max ms over the 2 s before> light=<the same from the launch to
//   the pulse> pulse=<the pulse's frames> after=<the 2 s after> reach=<lit sprites the light's sphere touches,
//   in its culling mask> reach_fill=<their screen area, in screens> new_fill=<of those, the ones no other enabled
//   point or spot light reaches: they go from the vertex to the per-pixel lighting> fx=<image effects on the main
//   camera at the pulse's peak> depth=<the camera's depthTextureMode after> top=<the largest reached>
//   -mrb-heal-test-b <mode>    every second heal with -mrb-gpu-heal <mode> (an A/B over the same stretch)
//   -mrb-heal-rts              rts= in the line: the render textures at the pulse's peak (a search in a measured frame)
//   -mrb-heal-hold <s>         3 frames into the light and at the pulse's peak, the moment held (time stopped,
//                              CameraZoom paused) for s seconds, logging MRB_HEAL hold <name>, with a DiagShots
//                              shot (Vita3K gives no pixels back: take its own screenshot during the hold); with
//                              -mrb-heal-test-b the same moment again with that mode (<name>b)
namespace MrbCompat
{
    public static class PerfGpuHeal
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static string mode = "game", settingsMode = "game";
        static int keepMask = 1 << 8;  // Body
        static string keepLayers = "Body";
        // Read by the rewriter's hook in CameraZoom.Pulse (one ldsfld).
        public static bool NoShafts;

        public static string Mode { get { return mode; } }

        public static bool KeepsShafts(string m)
        {
            return m != "shafts" && m != "lite" && m != "off";
        }

        public static bool CutsLight(string m)
        {
            return m == "light" || m == "lite" || m == "off";
        }

        public static string Normal(string m)
        {
            m = (m ?? "game").ToLowerInvariant();
            return m == "light" || m == "shafts" || m == "lite" || m == "off" ? m : "game";
        }

        // CameraZoom.Pulse(Player player, bool hard) starts with: if (PerfGpuHeal.DropShafts()) player = null;
        public static bool DropShafts()
        {
            return NoShafts;
        }

        internal static void Apply(PerfGpu.Settings settings)
        {
            settingsMode = Normal(settings != null ? settings.heal : "game");
            string layers = settings != null && settings.healLayers != null ? settings.healLayers : "Body";
            if (layers != keepLayers)
            {
                keepLayers = layers;
                // a list of layers (names or numbers), or ! and a list: every layer but those
                bool but = layers.StartsWith("!", StringComparison.Ordinal);
                int mask = 0;
                foreach (string word in layers.TrimStart('!').Split(new[] { ',', '+' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int n;
                    int layer = int.TryParse(word, NumberStyles.Integer, Inv, out n) ? n : LayerMask.NameToLayer(word);
                    if (layer >= 0 && layer < 32) mask |= 1 << layer;
                }
                keepMask = but ? ~mask : mask;
            }
            Set(test ?? settingsMode);
        }

        // The heal test's mode for one heal (null: the settings' again).
        static string test;

        internal static string TestMode { get { return test; } }

        internal static string SettingsMode { get { return settingsMode; } }

        internal static void Test(string m)
        {
            test = m == null ? null : Normal(m);
            Set(test ?? settingsMode);
        }

        static void Set(string m)
        {
            mode = m;
            NoShafts = !KeepsShafts(m);
            nextLook = 0f;
            Lights();
        }

        // Each player's light and the game's own culling mask for it, by the light's instance id.
        sealed class Held
        {
            public Light light;
            public int mask;
        }

        static readonly Dictionary<int, Held> held = new Dictionary<int, Held>();
        static readonly List<int> gone = new List<int>();
        static float nextLook;

        // PerfGpu.LateUpdate, once a frame.
        internal static void Tick(float now)
        {
            if (!CutsLight(mode) && held.Count == 0) return;
            if (now < nextLook) return;
            nextLook = now + 0.5f;
            Lights();
        }

        static void Lights()
        {
            try
            {
                bool cut = CutsLight(mode);
                if (cut || held.Count > 0)
                    foreach (Component player in Players())
                    {
                        Light light = ActionLight(player);
                        if (light == null) continue;
                        int id = light.GetInstanceID();
                        // Never capture cullingMask = 0 from a PerfLights view-culled light (e.g. off-screen spawn / intro pan).
                        if (PerfLights.IsViewCulled(id)) continue;
                        Held h;
                        if (!held.TryGetValue(id, out h))
                        {
                            if (!cut) continue;
                            h = new Held { light = light, mask = light.cullingMask };
                            held[id] = h;
                            Debug.Log("MRB_GPU heal light " + player.transform.root.name + "/" + light.name + " mask " + h.mask + " -> " + Want(h));
                        }
                        int want = Want(h);
                        if (light.cullingMask != want) light.cullingMask = want;
                    }
                gone.Clear();
                foreach (KeyValuePair<int, Held> pair in held)
                {
                    if (pair.Value.light == null) gone.Add(pair.Key);
                    else if (!cut)
                    {
                        pair.Value.light.cullingMask = pair.Value.mask;
                        gone.Add(pair.Key);
                    }
                }
                foreach (int id in gone) held.Remove(id);
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_GPU heal lights failed: " + exception.Message);
            }
        }

        static int Want(Held h)
        {
            return mode == "off" ? 0 : CutsLight(mode) ? h.mask & keepMask : h.mask;
        }

        // The game's types, by name: MrbCompat doesn't reference the game.
        static bool looked;
        static MethodInfo getPlayers, launchInject;
        static FieldInfo lightField, zoomField;
        internal static Type playerType, zoomType;

        static void LookUp()
        {
            if (looked) return;
            looked = true;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type manager = assembly.GetType("GameManager", false);
                if (manager != null && getPlayers == null)
                {
                    getPlayers = manager.GetMethod("GetPlayers", BindingFlags.Public | BindingFlags.Static);
                    zoomField = manager.GetField("camera_zoom", BindingFlags.Public | BindingFlags.Static);
                }
                if (playerType == null) playerType = assembly.GetType("Player", false);
                if (zoomType == null) zoomType = assembly.GetType("CameraZoom", false);
            }
            if (playerType != null)
            {
                lightField = playerType.GetField("action_light", Fields);
                launchInject = playerType.GetMethod("LaunchInject", Fields);
            }
            Debug.Log("MRB_GPU heal types: GameManager.GetPlayers " + (getPlayers != null) + ", Player.action_light " + (lightField != null) +
                      ", LaunchInject " + (launchInject != null) + ", camera_zoom " + (zoomField != null));
        }

        static readonly List<Component> players = new List<Component>();

        internal static List<Component> Players()
        {
            LookUp();
            players.Clear();
            if (getPlayers == null) return players;
            IEnumerable all = getPlayers.Invoke(null, null) as IEnumerable;
            if (all == null) return players;
            foreach (object p in all)
            {
                Component c = p as Component;
                if (c != null) players.Add(c);
            }
            return players;
        }

        internal static Light ActionLight(Component player)
        {
            LookUp();
            return lightField != null && player != null ? lightField.GetValue(player) as Light : null;
        }

        internal static Component Zoom()
        {
            LookUp();
            return zoomField != null ? zoomField.GetValue(null) as Component : null;
        }

        internal static bool Launch(Component player)
        {
            LookUp();
            if (launchInject == null) return false;
            return (bool)launchInject.Invoke(player, null);
        }

        internal static void InstallTest()
        {
            if (Platform.Value("-mrb-heal-test") == null) return;
            GameObject host = new GameObject("MrbHealTest");
            host.hideFlags = HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(host);
            host.AddComponent<PerfGpuHealTest>();
        }
    }

    // -mrb-heal-test (PerfGpuHeal above).
    public class PerfGpuHealTest : MonoBehaviour
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        float every, hold;
        string modeB;
        int count, epoch = -1;
        float nextAt;
        bool running, holding, rts;
        float runStart;
        int runEpoch;

        // Frame times (real time) of the last 2 s, for "before".
        readonly Queue<KeyValuePair<float, float>> recent = new Queue<KeyValuePair<float, float>>();
        float lastFrame;

        void Start()
        {
            every = DiagFlags.Number("-mrb-heal-test", 15f);
            if (every < 6f) every = 6f;
            hold = DiagFlags.Number("-mrb-heal-hold", 0f);
            rts = DiagFlags.Has("-mrb-heal-rts");  // the render textures at the pulse's peak: a search, in a measured frame
            modeB = Platform.Value("-mrb-heal-test-b");
            if (modeB != null) modeB = PerfGpuHeal.Normal(modeB);
            Debug.Log("MRB_HEAL test every " + every.ToString(Inv) + " s" + (modeB != null ? ", every second heal " + modeB : "") +
                      (hold > 0f ? ", holds of " + hold.ToString(Inv) + " s" : ""));
        }

        static bool Level(string scene)
        {
            return scene.StartsWith("Level_") || scene.StartsWith("Survival_");
        }

        void Update()
        {
            float now = Time.realtimeSinceStartup, dt = lastFrame > 0f ? now - lastFrame : 0f;
            lastFrame = now;
            if (!holding && dt > 0f)
            {
                recent.Enqueue(new KeyValuePair<float, float>(now, dt));
                while (recent.Count > 0 && recent.Peek().Key < now - 2f) recent.Dequeue();
                if (sink != null) sink.Add(dt);
            }
            string scene = PerfGpu.SceneName();
            if (running)
            {
                // A heal whose coroutine was cut off (an exception in it or in a hold, a scene change while it ran) is
                // ended here: its hold undone, its mode back.
                if (now - runStart > 30f + 4f * hold || PerfFind.LevelEpoch != runEpoch || !Level(scene)) Abandon(scene);
                return;
            }
            if (!Level(scene)) return;
            if (PerfFind.LevelEpoch != epoch)
            {
                epoch = PerfFind.LevelEpoch;
                nextAt = now + 10f;
            }
            if (now < nextAt) return;
            nextAt = now + every;
            List<Component> list = PerfGpuHeal.Players();
            if (list.Count == 0 || list[0] == null) return;
            running = true;
            runStart = now;
            runEpoch = PerfFind.LevelEpoch;
            StartCoroutine(Heal(list[0], scene));
        }

        // The current phase's frame times.
        List<float> sink;

        static string Stats(List<float> times)
        {
            if (times == null || times.Count == 0) return "0/-/-";
            double sum = 0, max = 0;
            foreach (float t in times)
            {
                sum += t;
                if (t > max) max = t;
            }
            return times.Count + "/" + (sum * 1000.0 / times.Count).ToString("F1", Inv) + "/" + (max * 1000.0).ToString("F0", Inv);
        }

        static object Get(object o, string name)
        {
            FieldInfo f = o.GetType().GetField(name, Fields);
            for (Type t = o.GetType(); f == null && t != null; t = t.BaseType) f = t.GetField(name, Fields);
            return f != null ? f.GetValue(o) : null;
        }

        static void Put(object o, string name, object value)
        {
            FieldInfo f = null;
            for (Type t = o.GetType(); f == null && t != null; t = t.BaseType) f = t.GetField(name, Fields);
            if (f != null) f.SetValue(o, value);
        }

        void Abandon(string scene)
        {
            StopAllCoroutines();
            EndHold();
            sink = null;
            PerfGpuHeal.Test(null);
            running = false;
            Debug.Log("MRB_HEAL n=" + count + " abandoned (" + scene + ")");
        }

        IEnumerator Heal(Component player, string scene)
        {
            try
            {
                IEnumerator steps = HealSteps(player, scene);
                while (steps.MoveNext()) yield return steps.Current;
            }
            finally
            {
                sink = null;
                PerfGpuHeal.Test(null);
                running = false;
            }
        }

        IEnumerator HealSteps(Component player, string scene)
        {
            int n = ++count;
            string m = modeB != null && n % 2 == 0 ? modeB : null;
            PerfGpuHeal.Test(m);
            string mode = PerfGpuHeal.Mode;
            List<float> before = new List<float>();
            foreach (KeyValuePair<float, float> pair in recent) before.Add(pair.Value);
            List<float> light = new List<float>(), pulse = new List<float>(), after = new List<float>();
            string reach = "reach=-", fx = "fx=-", why = null;
            bool ok = false;
            try
            {
                object syringe = Get(player, "syringue");
                bool canInject = (bool)(Get(player, "can_inject") ?? false);
                if (syringe == null || !canInject || (bool)Get(player, "injected") || (int)Get(player, "special") != 0)
                    why = "busy (can_inject " + canInject + ", injected " + Get(player, "injected") + ", special " + Get(player, "special") + ")";
                else
                {
                    int life = (int)Get(player, "life");
                    Put(player, "current_life", Mathf.Max(1f, Mathf.Floor(life * 0.5f)));
                    Put(syringe, "drug_quantity", (float)Get(syringe, "drug_max_quantity"));
                    Put(player, "injection_type", "life");
                    ok = PerfGpuHeal.Launch(player);
                    if (ok) Put(player, "injected", true);
                    else why = "LaunchInject refused";
                }
            }
            catch (Exception exception)
            {
                why = "failed: " + exception.Message;
            }
            if (!ok)
            {
                Debug.Log("MRB_HEAL n=" + n + " scene=" + scene + " skipped: " + why);
                nextAt = Time.realtimeSinceStartup + 2f;
                yield break;
            }
            Light action = PerfGpuHeal.ActionLight(player);
            Component zoom = PerfGpuHeal.Zoom();
            FieldInfo pulseField = zoom != null ? zoom.GetType().GetField("pulse", Fields) : null;
            float start = Time.realtimeSinceStartup, lightOff = -1f;
            Camera cam = PerfCache.MainCamera();
            string depthBefore = cam != null ? cam.depthTextureMode.ToString().Replace(", ", "+") : "-";
            bool peaked = false;
            int frames = 0;
            float held = 0f, holdStart;  // seconds spent in holds, left out of the times
            sink = light;
            // The light phase: from the launch (the light on) to the pulse (Player.Inject: 0.25 s into the short Inject
            // clips, 3 s into Serguei's first and the Delirium ones). The light stays on to EndInject.
            while (Time.realtimeSinceStartup - start - held < 6f)
            {
                yield return null;
                if (lightOff < 0f && (action == null || !action.enabled)) lightOff = Time.realtimeSinceStartup - start - held;
                int p = pulseField != null ? (int)pulseField.GetValue(zoom) : 0;
                if (p != 0) break;
                if (++frames == 3)
                {
                    reach = Reach(action);
                    holdStart = Time.realtimeSinceStartup;
                    if (hold > 0f) yield return StartCoroutine(Hold("heal-" + n.ToString("D2") + "-light-", scene, zoom));
                    held += Time.realtimeSinceStartup - holdStart;
                }
            }
            sink = pulse;
            float pulseStart = Time.realtimeSinceStartup, pulseAt = pulseStart - start - held;
            while (Time.realtimeSinceStartup - pulseStart < 2f)
            {
                if (lightOff < 0f && (action == null || !action.enabled)) lightOff = Time.realtimeSinceStartup - start - held;
                int p = pulseField != null ? (int)pulseField.GetValue(zoom) : 0;
                if (p == 0) break;
                if (p == -1 && !peaked)
                {
                    peaked = true;
                    fx = Effects() + (rts ? " rts=" + PerfGpuKeepRt.Temps() : "");
                    holdStart = Time.realtimeSinceStartup;
                    if (hold > 0f) yield return StartCoroutine(Hold("heal-" + n.ToString("D2") + "-pulse-", scene, zoom));
                    held += Time.realtimeSinceStartup - holdStart;
                    pulseStart += Time.realtimeSinceStartup - holdStart;
                }
                yield return null;
            }
            if (!peaked) fx = Effects();
            sink = after;
            float afterStart = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - afterStart < 2f)
            {
                if (lightOff < 0f && (action == null || !action.enabled)) lightOff = Time.realtimeSinceStartup - start - held;
                yield return null;
            }
            sink = null;
            Camera main = PerfCache.MainCamera();
            Debug.Log("MRB_HEAL n=" + n + " mode=" + mode + " scene=" + scene + " char=" + Get(player, "char_name") + " before=" + Stats(before) + " light=" + Stats(light) +
                      " pulse=" + Stats(pulse) + " after=" + Stats(after) + " pulse_at_s=" + pulseAt.ToString("F2", Inv) + " light_on_s=" + (lightOff >= 0f ? lightOff.ToString("F2", Inv) : ">6") + " " + reach + " " + fx +
                      " depth=" + depthBefore + "->" + (main != null ? main.depthTextureMode.ToString().Replace(", ", "+") : "-"));
        }

        // The moment held: time stopped and CameraZoom paused (its pulse runs on GameManager.delta / Time.timeScale). What it
        // changed is kept in fields, so EndHold puts it back from the hold's finally or from Abandon.
        float holdScale = 1f;
        Behaviour holdZoom, holdShafts;
        string holdWas;
        bool holdMode;

        IEnumerator Hold(string name, string scene, Component zoom)
        {
            try
            {
                holding = true;
                holdScale = Time.timeScale;
                Behaviour zoomBehaviour = zoom as Behaviour;
                if (zoomBehaviour != null && zoomBehaviour.enabled)
                {
                    zoomBehaviour.enabled = false;
                    holdZoom = zoomBehaviour;
                }
                Time.timeScale = 0f;
                for (int i = 0; i < 4; i++) yield return null;
                DiagShots.Take(name + "a-" + scene);
                Debug.Log("MRB_HEAL hold " + name + "a mode=" + PerfGpuHeal.Mode + " for " + hold.ToString(Inv) + " s");
                for (float until = Time.realtimeSinceStartup + hold; Time.realtimeSinceStartup < until;) yield return null;
                if (modeB != null)
                {
                    holdWas = PerfGpuHeal.TestMode;
                    holdMode = true;
                    PerfGpuHeal.Test(PerfGpuHeal.Mode == modeB ? PerfGpuHeal.SettingsMode : modeB);
                    Behaviour shafts = Shafts(zoom);
                    if (shafts != null && shafts.enabled && !PerfGpuHeal.KeepsShafts(PerfGpuHeal.Mode))
                    {
                        shafts.enabled = false;
                        holdShafts = shafts;
                    }
                    for (int i = 0; i < 6; i++) yield return null;
                    DiagShots.Take(name + "b-" + scene);
                    Debug.Log("MRB_HEAL hold " + name + "b mode=" + PerfGpuHeal.Mode + " for " + hold.ToString(Inv) + " s");
                    for (float until = Time.realtimeSinceStartup + hold; Time.realtimeSinceStartup < until;) yield return null;
                    if (holdShafts != null) holdShafts.enabled = true;
                    holdShafts = null;
                    PerfGpuHeal.Test(holdWas);
                    holdMode = false;
                    for (int i = 0; i < 4; i++) yield return null;
                }
            }
            finally
            {
                EndHold();
            }
        }

        // Undoes a hold (Unity-null checks: the scene may have gone).
        void EndHold()
        {
            if (!holding) return;
            if (holdShafts != null) holdShafts.enabled = true;
            if (holdMode) PerfGpuHeal.Test(holdWas);
            Time.timeScale = holdScale;
            if (holdZoom != null) holdZoom.enabled = true;
            holdShafts = holdZoom = null;
            holdMode = false;
            holding = false;
        }

        static Behaviour Shafts(Component zoom)
        {
            return zoom != null ? Get(zoom, "sun_shaft") as Behaviour : null;
        }

        // The image effects enabled on the main camera.
        static string Effects()
        {
            Camera main = PerfCache.MainCamera();
            if (main == null) return "fx=-";
            StringBuilder s = new StringBuilder("fx=");
            int count = 0;
            foreach (MonoBehaviour b in main.GetComponents<MonoBehaviour>())
            {
                if (b == null || !b.enabled) continue;
                if (b.GetType().GetMethod("OnRenderImage", Fields) == null) continue;
                if (count++ > 0) s.Append('+');
                s.Append(b.GetType().Name);
            }
            if (count == 0) s.Append("none");
            return s.ToString();
        }

        // What the light's sphere touches: the visible lit sprites (Sprites/Diffuse, Pixel-Tint) in its culling mask whose
        // bounds come within its range, their screen area, and of those the ones no other enabled point or spot light
        // reaches (onepass draws them per vertex only without it). A test: FindObjectsOfType, some ms.
        static string Reach(Light light)
        {
            try
            {
                if (light == null || !light.enabled) return "reach=off";
                Camera cam = PerfCache.MainCamera();
                if (cam == null) return "reach=nocam";
                Vector3 p = light.transform.position;
                float r = light.range;
                var others = new List<Light>();
                foreach (Light l in UnityEngine.Object.FindObjectsOfType<Light>())
                    if (l != light && l.enabled && l.isActiveAndEnabled && l.type != LightType.Directional && l.intensity > 0.001f && l.cullingMask != 0) others.Add(l);
                int reached = 0;
                double fill = 0, fresh = 0;
                var top = new List<KeyValuePair<double, string>>();
                float h = cam.orthographicSize * 2f, w = h * cam.aspect;
                Vector3 c = cam.transform.position;
                Rect view = new Rect(c.x - w * 0.5f, c.y - h * 0.5f, w, h);
                foreach (SpriteRenderer sr in UnityEngine.Object.FindObjectsOfType<SpriteRenderer>())
                {
                    if (!sr.enabled || !sr.isVisible || sr.sprite == null || sr.sharedMaterial == null) continue;
                    string shader = sr.sharedMaterial.shader != null ? sr.sharedMaterial.shader.name : "";
                    if (shader.IndexOf("Diffuse", StringComparison.Ordinal) < 0) continue;
                    if ((light.cullingMask & (1 << sr.gameObject.layer)) == 0) continue;
                    Bounds b = sr.bounds;
                    if (b.SqrDistance(p) > r * r) continue;
                    reached++;
                    Rect rect = Rect.MinMaxRect(Mathf.Max(b.min.x, view.xMin), Mathf.Max(b.min.y, view.yMin), Mathf.Min(b.max.x, view.xMax), Mathf.Min(b.max.y, view.yMax));
                    double area = rect.width > 0f && rect.height > 0f ? rect.width * rect.height / (w * h) : 0.0;
                    fill += area;
                    bool lit = false;
                    foreach (Light o in others)
                        if ((o.cullingMask & (1 << sr.gameObject.layer)) != 0 && b.SqrDistance(o.transform.position) <= o.range * o.range)
                        {
                            lit = true;
                            break;
                        }
                    if (!lit) fresh += area;
                    top.Add(new KeyValuePair<double, string>(area, sr.name.Replace(' ', '_') + "[" + LayerMask.LayerToName(sr.gameObject.layer) + "/" + sr.sortingLayerName +
                                                                   (shader.IndexOf("Tint", StringComparison.Ordinal) >= 0 ? "/tint" : "") + (lit ? "/lit" : "") +
                                                                   " z" + b.center.z.ToString("F1", Inv) + "]:" + area.ToString("F2", Inv)));
                }
                top.Sort((x, y) => y.Key.CompareTo(x.Key));
                var s = new StringBuilder("reach=").Append(reached).Append(" reach_fill=").Append(fill.ToString("F2", Inv)).Append(" new_fill=").Append(fresh.ToString("F2", Inv))
                    .Append(" light_at=").Append(p.x.ToString("F1", Inv)).Append(',').Append(p.y.ToString("F1", Inv)).Append(',').Append(p.z.ToString("F1", Inv))
                    .Append(" mask=").Append(light.cullingMask).Append(" others=").Append(others.Count).Append(" top=");
                for (int i = 0; i < top.Count && i < 6; i++) s.Append(i > 0 ? "," : "").Append(top[i].Value);
                return s.ToString();
            }
            catch (Exception exception)
            {
                return "reach=failed:" + exception.Message.Replace(' ', '_');
            }
        }
    }
}
