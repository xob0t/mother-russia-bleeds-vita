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
//   -mrb-snow tiles<w>|game     tiles4: the PS Vita's default; game: the game's systems as they are
//   -mrb-particle-check <mode>  (lights.txt only) PerfParticles' mode, switched live
//   -mrb-snow-log <s>           an MRB_SNOW line every s seconds: the tiles drawn and the flakes in them
// Off the PS Vita nothing runs unless -mrb-snow is given (the PC copy, for testing).
namespace MrbCompat
{
    public class PerfSnow : MonoBehaviour
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static PerfSnow instance;
        public const float DefaultWidth = 4f;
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

        // A snow system as the game made it, and the tiles it became.
        class Group
        {
            public ParticleSystem source;
            public Vector3 box, position;
            public int max;
            public ParticleSystem.MinMaxCurve rate;
            public readonly List<ParticleSystem> clones = new List<ParticleSystem>();
        }

        readonly List<Group> groups = new List<Group>();
        readonly HashSet<int> seen = new HashSet<int>();  // systems looked at in this scene (sources and clones)
        float width = -1f;  // 0: game
        float logEvery;
        string liveText = "";
        float nextLive, nextScan, scanUntil, nextLog;
        int sceneIndex = -2;

        static float ParseWidth(string[] words)
        {
            string v = Last(words, "-mrb-snow");
            if (v == null) return Platform.Vita ? DefaultWidth : 0f;
            v = v.ToLowerInvariant();
            float w;
            if (v.StartsWith("tiles", StringComparison.Ordinal) && float.TryParse(v.Substring(5), NumberStyles.Float, Inv, out w) && w >= 0.5f) return w;
            if (v != "game") Debug.LogWarning("MRB_SNOW unknown -mrb-snow " + v + " (game)");
            return 0f;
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

        void LateUpdate()
        {
            float now = Time.realtimeSinceStartup;
            int active = UnityEngine.SceneManagement.SceneManager.GetActiveScene().buildIndex;
            if (active != sceneIndex)
            {
                sceneIndex = active;
                groups.Clear();
                seen.Clear();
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

        // lights.txt: its -mrb-snow wins over args.txt; when it goes, args.txt's comes back.
        void ReadLive(bool first)
        {
            if (!Platform.Vita)
            {
                if (first) SetWidth(ParseWidth(Platform.Args), "start");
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
                SetWidth(ParseWidth(words.ToArray()), why);
                if (!first) PerfParticles.Live(Last(words.ToArray(), "-mrb-particle-check"), why);  // its A/B, live
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_SNOW reading " + PerfLights.LiveFile + ": " + exception.Message);
                if (width < 0f) SetWidth(ParseWidth(Platform.Args), "start");
            }
        }

        void SetWidth(float next, string why)
        {
            if (next == width) return;
            // A change starts again from the game's systems.
            int restored = 0;
            foreach (Group group in groups)
                if (Restore(group)) restored++;
            groups.Clear();
            seen.Clear();
            width = next;
            Debug.Log("MRB_SNOW " + why + " scene=" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + " mode=" + Mode() +
                      (restored > 0 ? " (" + restored + " systems back to the game's)" : ""));
            Scan();
        }

        string Mode()
        {
            return width > 0f ? "tiles" + width.ToString(Inv) : "game";
        }

        void Scan()
        {
            ParticleSystem[] systems = FindObjectsOfType<ParticleSystem>();
            int split = 0, tiles = 0;
            foreach (ParticleSystem system in systems)
            {
                if (!seen.Add(system.GetInstanceID())) continue;
                // A tile destroyed by a change is still found in that frame.
                if (system.name.IndexOf(TileMark, StringComparison.Ordinal) >= 0) continue;
                if (system.GetComponent("ParticleSnow") == null) continue;
                Group group = new Group { source = system };
                groups.Add(group);
                if (width > 0f && Split(group))
                {
                    split++;
                    tiles += group.clones.Count + 1;
                }
            }
            if (split > 0)
                Debug.Log("MRB_SNOW " + Mode() + ": " + split + " snow systems as " + tiles + " tiles (" + groups.Count + " in the scene)");
        }

        bool Split(Group group)
        {
            ParticleSystem system = group.source;
            ParticleSystem.ShapeModule shape = system.shape;
            ParticleSystem.EmissionModule emission = system.emission;
            if (!shape.enabled || shape.shapeType != ParticleSystemShapeType.Box || emission.burstCount > 0) return false;
            group.box = shape.box;
            group.max = system.maxParticles;
            group.rate = emission.rate;
            Transform t = system.transform;
            group.position = t.position;
            int n = Mathf.CeilToInt(group.box.x / width - 0.001f);
            if (n < 2) return false;

            // The tile centres, along the box's x axis (the shape is scaled by the transform: scalingMode Shape).
            Vector3[] centres = new Vector3[n];
            for (int i = 0; i < n; i++)
                centres[i] = t.TransformPoint(new Vector3(-group.box.x * 0.5f + (i + 0.5f) * group.box.x / n, 0f, 0f));

            GameObject go = system.gameObject;
            bool active = go.activeSelf;
            go.SetActive(false);  // the clones are made inactive: nothing starts before its settings are in
            shape.box = new Vector3(group.box.x / n, group.box.y, group.box.z);
            system.maxParticles = Mathf.Max(1, Mathf.CeilToInt(group.max / (float)n));
            emission.rate = PerfGpu.Scaled(group.rate, 1f / n);
            t.position = centres[0];
            for (int i = 1; i < n; i++)
            {
                GameObject clone = (GameObject)Instantiate(go, centres[i], t.rotation);
                clone.name = go.name + TileMark + i + ")";
                clone.transform.SetParent(t.parent, true);
                clone.transform.localScale = t.localScale;
                ParticleSystem tile = clone.GetComponent<ParticleSystem>();
                seen.Add(tile.GetInstanceID());
                group.clones.Add(tile);
            }
            go.SetActive(active);
            Restart(system);
            foreach (ParticleSystem tile in group.clones)
            {
                tile.gameObject.SetActive(active);
                Restart(tile);
            }
            return true;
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
            if (group.source == null || group.clones.Count == 0) return false;
            foreach (ParticleSystem tile in group.clones)
                if (tile != null) Destroy(tile.gameObject);
            group.clones.Clear();
            ParticleSystem system = group.source;
            ParticleSystem.ShapeModule shape = system.shape;
            shape.box = group.box;
            system.maxParticles = group.max;
            ParticleSystem.EmissionModule emission = system.emission;
            emission.rate = group.rate;
            system.transform.position = group.position;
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
            Debug.Log("MRB_SNOW t=" + Time.realtimeSinceStartup.ToString("F0", Inv) + " mode=" + Mode() + " systems=" + systems + " drawn=" + drawn +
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
