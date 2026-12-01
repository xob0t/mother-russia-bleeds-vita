using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

// The snow in Levels 3-1 and 3-2 (docs/perf.md, "Snow"). Each level has two or four snow emitters, the GameObjects
// with the game's ParticleSnow script ("Snow", "Snow Foreground"): static Box emitters 50-52 units wide, world-space
// particles, 1000-2000 flakes each, lit by Sprites/Diffuse. The camera sees 19.2 units (orthographic size 5.4), but a
// particle system is culled only as a whole, by the bounds of all its particles, so each frame the player builds and
// draws every flake of every system the view touches, 60-80% of them off screen: about 5 ms of each frame there.
// tiles<w> splits each such system, at the scene's start, into boxes at most w units wide side by side: the same
// settings, each with its share of the box, the emission rate and the particle cap, so the snow falls with the same
// density everywhere. Unity then culls the tiles off screen. The systems start again then, prewarmed as the game
// starts them, in the scene's first frames.
// Flags, from Platform.Args and again from ux0:data/MRB/lights.txt every 2 s (PerfLights.LiveFile, its flags win):
//   -mrb-snow tiles<w>|game     tiles8: the PS Vita's default; game: the game's systems as they are (amount 1 too)
//   -mrb-snow-amount <f>        the flakes times f (emission rate and particle cap): the PS Vita's default with tiles is
//                               0.5 (half the flakes: 3-1 in fights 51 -> 56 fps, hard to tell apart on the console's
//                               screenshots, docs/perf.md), 1 with game and off the PS Vita
//   -mrb-snow-unlit on|off      the snow drawn with Sprites/Default (no lights) instead of the game's Sprites/Diffuse
//   -mrb-snow-log <s>           an MRB_SNOW line every s seconds: the tiles drawn and the flakes in them
// Off the PS Vita nothing runs unless -mrb-snow is given (the PC copy, for testing).
namespace MrbCompat
{
    public class PerfSnow : MonoBehaviour
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static PerfSnow instance;
        public const float DefaultWidth = 8f, DefaultAmount = 0.5f;
        const string TileMark = " (MrbTile ";

        // From a RuntimeInitializeOnLoadMethod on the PS Vita, and from PerfGpu.Install (GameManager.Awake and
        // Toolbox.Awake through the rewriter: the PC player runs no RuntimeInitializeOnLoadMethod of MrbCompat).
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        public static void Install()
        {
            if (instance != null) return;
            try
            {
                if (!Platform.Vita && Platform.Value("-mrb-snow") == null) return;
                GameObject holder = new GameObject("MrbPerfSnow");
                holder.hideFlags = HideFlags.HideAndDontSave;
                DontDestroyOnLoad(holder);
                instance = holder.AddComponent<PerfSnow>();
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_SNOW install failed: " + exception);
            }
        }

        class Settings
        {
            public float width;  // 0: game
            public float amount = 1f;
            public bool unlit;

            public bool Game
            {
                get { return width <= 0f && amount == 1f && !unlit; }
            }

            public string Describe()
            {
                return (width > 0f ? "tiles" + Text(width) : "game") + (amount != 1f ? "+amount" + Text(amount) : "") + (unlit ? "+unlit" : "");
            }

            // In hundredths through an int: the PS Vita's IL2CPP prints 8f as 7.99999923706055, even rounded.
            static string Text(float value)
            {
                int c = (int)Math.Floor(value * 100f + 0.5f);
                return c % 100 == 0 ? (c / 100).ToString(Inv) : (c / 100).ToString(Inv) + "." + (c % 100).ToString("00", Inv).TrimEnd('0');
            }

            public bool Same(Settings other)
            {
                return other != null && other.width == width && other.amount == amount && other.unlit == unlit;
            }
        }

        // A snow system as the game made it, and the tiles it became.
        class Group
        {
            public ParticleSystem source;
            public Vector3 box, position;
            public int max;
            public ParticleSystem.MinMaxCurve rate;
            public Material material;
            public bool changed;
            public readonly List<ParticleSystem> clones = new List<ParticleSystem>();
        }

        readonly List<Group> groups = new List<Group>();
        // Systems already looked at (sources and tiles): a split source is never split again, whatever the scans.
        readonly HashSet<int> seen = new HashSet<int>();
        // The systems PerfSnow changed (sources and tiles): PerfGpu's -mrb-gpu-particles leaves them alone.
        static readonly HashSet<int> managed = new HashSet<int>();
        bool seedsLogged;

        public static bool Manages(ParticleSystem system)
        {
            return system != null && managed.Contains(system.GetInstanceID());
        }
        readonly Dictionary<Material, Material> unlitMaterials = new Dictionary<Material, Material>();
        Settings settings;
        float logEvery;
        string liveText = "";
        float nextLive, nextScan, scanUntil, nextLog;
        int sceneIndex = -2;

        static Settings Parse(string[] words)
        {
            Settings s = new Settings();
            string v = Last(words, "-mrb-snow");
            float f;
            if (v == null) s.width = Platform.Vita ? DefaultWidth : 0f;
            else
            {
                v = v.ToLowerInvariant();
                if (v.StartsWith("tiles", StringComparison.Ordinal) && float.TryParse(v.Substring(5), NumberStyles.Float, Inv, out f) && f >= 0.5f) s.width = f;
                else if (v != "game") Debug.LogWarning("MRB_SNOW unknown -mrb-snow " + v + " (game)");
            }
            if (Platform.Vita && s.width > 0f) s.amount = DefaultAmount;
            v = Last(words, "-mrb-snow-amount");
            if (v != null && float.TryParse(v, NumberStyles.Float, Inv, out f) && f > 0f && f <= 1f) s.amount = f;
            s.unlit = Last(words, "-mrb-snow-unlit") == "on";
            return s;
        }

        static string Last(string[] words, string flag)
        {
            string found = null;
            for (int i = 0; i + 1 < words.Length; i++)
                if (words[i] == flag) found = words[i + 1];
            return found;
        }

        void Start()
        {
            float s;
            string v = Platform.Value("-mrb-snow-log");
            if (v != null && float.TryParse(v, NumberStyles.Float, Inv, out s) && s > 0f) logEvery = s;
            ReadLive(true);
        }

        static readonly int costLateUpdate = PerfCost.Id("PerfSnow.LateUpdate");

        void LateUpdate()
        {
            long costStart = PerfCost.Start();
            try { LateUpdateTimed(); }
            finally { PerfCost.Stop(costLateUpdate, costStart); }
        }

        void LateUpdateTimed()
        {
            float now = Time.realtimeSinceStartup;
            int active = UnityEngine.SceneManagement.SceneManager.GetActiveScene().buildIndex;
            if (active != sceneIndex)
            {
                sceneIndex = active;
                // The last scene's groups go with it; a group whose source is still here (a level merged into the
                // Loading scene, then made active) stays, and its systems stay seen.
                groups.RemoveAll(g => g.source == null);
                scanUntil = now + 10f;
                nextScan = 0f;
            }
            if (now >= nextLive)
            {
                nextLive = now + 2f;
                ReadLive(false);
            }
            // The snow is in the scene from its start; look for it in the scene's first 10 s.
            if (now < scanUntil && now >= nextScan)
            {
                nextScan = now + 0.5f;
                Scan();
            }
            if (logEvery > 0f && now >= nextLog)
            {
                nextLog = now + logEvery;
                LogDrawn();
            }
        }

        // lights.txt: its flags win over args.txt; when it goes, args.txt's come back.
        void ReadLive(bool first)
        {
            if (!Platform.Vita)
            {
                if (first) Apply(Parse(Platform.Args), "start");
                return;
            }
            try
            {
                string path = Platform.DataFolder + "/" + PerfLights.LiveFile;
                string text = File.Exists(path) ? File.ReadAllText(path).Trim() : "";
                if (!first && text == liveText) return;
                string why = first ? "start" : text.Length == 0 ? "live file removed" : "live file";
                liveText = text;
                List<string> words = new List<string>(Platform.Args);
                words.AddRange(text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
                Apply(Parse(words.ToArray()), why);
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_SNOW reading " + PerfLights.LiveFile + ": " + exception.Message);
                if (settings == null) Apply(Parse(Platform.Args), "start");
            }
        }

        void Apply(Settings next, string why)
        {
            if (next.Same(settings)) return;
            // A change starts again from the game's systems.
            int restored = 0;
            foreach (Group group in groups)
                if (Restore(group)) restored++;
            groups.Clear();
            seen.Clear();
            settings = next;
            Debug.Log("MRB_SNOW " + why + " scene=" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + " mode=" + settings.Describe() +
                      (restored > 0 ? " (" + restored + " systems back to the game's)" : ""));
            Scan();
        }

        void Scan()
        {
            long scan = PerfCost.Start();
            ParticleSystem[] systems = FindObjectsOfType<ParticleSystem>();
            PerfCost.Stop("scan ParticleSystem (PerfSnow)", scan);
            int changed = 0, tiles = 0;
            foreach (ParticleSystem system in systems)
            {
                if (!seen.Add(system.GetInstanceID())) continue;
                // A tile destroyed by a change is still found in that frame.
                if (system.name.IndexOf(TileMark, StringComparison.Ordinal) >= 0) continue;
                if (system.GetComponent("ParticleSnow") == null) continue;
                Group group = new Group { source = system };
                groups.Add(group);
                if (!settings.Game && Change(group))
                {
                    changed++;
                    tiles += group.clones.Count + 1;
                }
            }
            if (changed > 0)
                Debug.Log("MRB_SNOW " + settings.Describe() + ": " + changed + " snow systems as " + tiles + " systems (" + groups.Count + " in the scene)");
        }

        bool Change(Group group)
        {
            ParticleSystem system = group.source;
            ParticleSystem.MainModule main = system.main;
            ParticleSystem.ShapeModule shape = system.shape;
            ParticleSystem.EmissionModule emission = system.emission;
            if (!shape.enabled || shape.shapeType != ParticleSystemShapeType.Box || emission.burstCount > 0) return false;
            group.box = shape.scale;
            group.max = main.maxParticles;
            group.rate = emission.rateOverTime;
            Transform t = system.transform;
            group.position = t.position;
            uint sourceSeed = system.randomSeed;
            Renderer renderer = system.GetComponent<Renderer>();
            group.material = renderer != null ? renderer.sharedMaterial : null;
            int n = settings.width > 0f ? Mathf.Max(1, Mathf.CeilToInt(group.box.x / settings.width - 0.001f)) : 1;

            // The tile centres, along the box's x axis (the shape is scaled by the transform: scalingMode Shape).
            Vector3[] centres = new Vector3[n];
            for (int i = 0; i < n; i++)
                centres[i] = t.TransformPoint(new Vector3(-group.box.x * 0.5f + (i + 0.5f) * group.box.x / n, 0f, 0f));

            GameObject go = system.gameObject;
            bool active = go.activeSelf;
            go.SetActive(false);  // the clones are made inactive: nothing starts before its settings are in
            group.changed = true;
            shape.scale = new Vector3(group.box.x / n, group.box.y, group.box.z);
            main.maxParticles = Mathf.Max(1, Mathf.CeilToInt(group.max * settings.amount / n));
            emission.rateOverTime = PerfGpu.Scaled(group.rate, settings.amount / n);
            if (settings.unlit && renderer != null && group.material != null) renderer.sharedMaterial = Unlit(group.material);
            t.position = centres[0];
            for (int i = 1; i < n; i++)
            {
                GameObject clone = (GameObject)Instantiate(go, centres[i], t.rotation);
                clone.name = go.name + TileMark + i + ")";
                clone.transform.SetParent(t.parent, true);
                clone.transform.localScale = t.localScale;
                ParticleSystem tile = clone.GetComponent<ParticleSystem>();
                // Instantiate copies the seed the source drew on awake (randomSeed 0 means "random on awake" in 5.3):
                // without a seed of its own, every tile would fall in step with the source, the same layout repeated
                // every tile width.
                uint copied = tile.randomSeed;
                tile.randomSeed = (uint)UnityEngine.Random.Range(1, int.MaxValue);
                if (!seedsLogged && i <= 2)
                {
                    Debug.Log("MRB_SNOW seeds " + go.name + ": source " + sourceSeed + ", tile " + i + " copied " + copied +
                              (copied == sourceSeed ? " (the same)" : " (different)") + ", now " + tile.randomSeed);
                    if (i == 2) seedsLogged = true;
                }
                seen.Add(tile.GetInstanceID());
                managed.Add(tile.GetInstanceID());
                group.clones.Add(tile);
            }
            managed.Add(system.GetInstanceID());
            go.SetActive(active);
            Restart(system);
            foreach (ParticleSystem tile in group.clones)
            {
                tile.gameObject.SetActive(active);
                Restart(tile);
            }
            return true;
        }

        // The game's snow material, its texture, colour and keywords (PIXELSNAP_ON) on Sprites/Default.
        Material Unlit(Material material)
        {
            Material unlit;
            if (unlitMaterials.TryGetValue(material, out unlit) && unlit != null) return unlit;
            Shader shader = Shader.Find("Sprites/Default");
            if (shader == null)
            {
                Debug.LogWarning("MRB_SNOW no Sprites/Default: the snow stays lit");
                return material;
            }
            unlit = new Material(shader);
            unlit.name = material.name + " (MrbUnlit)";
            unlit.mainTexture = material.mainTexture;
            if (material.HasProperty("_Color")) unlit.color = material.color;
            unlit.shaderKeywords = material.shaderKeywords;
            if (material.HasProperty("PixelSnap") && unlit.HasProperty("PixelSnap")) unlit.SetFloat("PixelSnap", material.GetFloat("PixelSnap"));
            unlit.renderQueue = material.renderQueue;
            unlitMaterials[material] = unlit;
            return unlit;
        }

        // Started again as the scene starts it: empty, then Play (playOnAwake, prewarm).
        static void Restart(ParticleSystem system)
        {
            if (!system.gameObject.activeInHierarchy) return;
            system.Stop();
            system.Clear();
            system.Play();
        }

        static bool Restore(Group group)
        {
            if (group.source == null || !group.changed) return false;
            foreach (ParticleSystem tile in group.clones)
                if (tile != null)
                {
                    managed.Remove(tile.GetInstanceID());
                    Destroy(tile.gameObject);
                }
            group.clones.Clear();
            ParticleSystem system = group.source;
            managed.Remove(system.GetInstanceID());
            ParticleSystem.MainModule main = system.main;
            ParticleSystem.ShapeModule shape = system.shape;
            shape.scale = group.box;
            main.maxParticles = group.max;
            ParticleSystem.EmissionModule emission = system.emission;
            emission.rateOverTime = group.rate;
            Renderer renderer = system.GetComponent<Renderer>();
            if (renderer != null && group.material != null) renderer.sharedMaterial = group.material;
            system.transform.position = group.position;
            group.changed = false;
            Restart(system);
            return true;
        }

        // -mrb-snow-log: what the camera draws of the snow.
        void LogDrawn()
        {
            int systems = 0, drawn = 0, flakes = 0, flakesDrawn = 0;
            foreach (Group group in groups)
            {
                if (group.source == null) continue;
                Count(group.source, ref systems, ref drawn, ref flakes, ref flakesDrawn);
                foreach (ParticleSystem tile in group.clones)
                    if (tile != null) Count(tile, ref systems, ref drawn, ref flakes, ref flakesDrawn);
            }
            if (systems == 0) return;
            Debug.Log("MRB_SNOW t=" + Time.realtimeSinceStartup.ToString("F0", Inv) + " mode=" + settings.Describe() + " systems=" + systems + " drawn=" + drawn +
                      " flakes=" + flakes + " flakes_drawn=" + flakesDrawn);
        }

        static void Count(ParticleSystem system, ref int systems, ref int drawn, ref int flakes, ref int flakesDrawn)
        {
            systems++;
            int count = system.particleCount;
            flakes += count;
            Renderer r = system.GetComponent<Renderer>();
            if (r != null && r.isVisible)
            {
                drawn++;
                flakesDrawn += count;
            }
        }
    }
}
