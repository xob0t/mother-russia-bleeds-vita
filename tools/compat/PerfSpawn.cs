using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

// What the game creates while a scene runs, without searching the scene for it (docs/perf.md, "Searches of the
// scene"). The rewriter (PerfPasses.cs HookSpawns) follows every Object.Instantiate of the game's assemblies with
// PerfSpawn.Instantiated(result), and every GameObject.AddComponent that can add a SpriteRenderer or a Light with
// PerfSpawn.Added(result). Each consumer opens a Feed and calls Want() in the frames it runs; the objects made while
// it wants them queue in its feed until it takes them. With no feed wanting, a call is a loop over the feeds.
// FindObjectsOfType walks every object Unity has loaded, assets included: 7.5-8.5 ms on the console in a level,
// whatever the type.
namespace MrbCompat
{
    public static class PerfSpawn
    {
        public sealed class Feed
        {
            internal float wantedUntil = -1f;  // Time.realtimeSinceStartup
            internal readonly List<Object> queue = new List<Object>();
            readonly List<Object> taking = new List<Object>();
            internal int dropped;

            // Queue what the game makes for the next 5 s; call at least that often while the consumer runs.
            public void Want()
            {
                wantedUntil = Time.realtimeSinceStartup + 5f;
            }

            // Whether it was wanted without a gap up to now (a consumer that stopped for a while lost objects).
            public bool Continuous
            {
                get { return Time.realtimeSinceStartup <= wantedUntil; }
            }

            // The objects queued since the last call, in the order they were made; the list is reused.
            public List<Object> Take()
            {
                taking.Clear();
                taking.AddRange(queue);
                queue.Clear();
                return taking;
            }

            // Whether some were dropped since the last call (the queue was full).
            public bool Overflowed()
            {
                bool any = dropped > 0;
                dropped = 0;
                return any;
            }

            internal void Put(Object o)
            {
                if (wantedUntil < 0f || Time.realtimeSinceStartup > wantedUntil) return;
                if (queue.Count >= 16384)
                {
                    dropped++;  // nobody took them: the consumer collects the scene again
                    return;
                }
                queue.Add(o);
            }
        }

        static Feed[] feeds = new Feed[0];
        public static int Made;

        public static Feed Open()
        {
            var feed = new Feed();
            Feed[] more = new Feed[feeds.Length + 1];
            Array.Copy(feeds, more, feeds.Length);
            more[feeds.Length] = feed;
            feeds = more;
            return feed;
        }

        // After Object.Instantiate (any overload): the new object (a GameObject, or a component of one).
        // -mrb-spawn-log: every object the hooks see, logged (MRB_SPAWN; a test).
        static int logState;

        public static bool Logging
        {
            get
            {
                if (logState == 0) logState = System.Array.IndexOf(Platform.Args, "-mrb-spawn-log") >= 0 ? 1 : 2;
                return logState == 1;
            }
        }

        static void LogMade(string how, Object o)
        {
            if (logState == 0) logState = System.Array.IndexOf(Platform.Args, "-mrb-spawn-log") >= 0 ? 1 : 2;
            if (logState != 1) return;
            Component c = o as Component;
            GameObject go = o as GameObject ?? (c != null ? c.gameObject : null);
            Debug.Log("MRB_SPAWN " + how + " " + o.GetType().Name + " " + (go != null ? go.name + " id " + go.GetInstanceID() : "-"));
        }

        // The clone's components are taken here, at once: the game often moves part of a clone elsewhere right after
        // (an enemy's Instantiate'd weapon goes under its hand: Level 5-2's champagne bottle, whose Body the walk of the
        // clone's hierarchy a frame later no longer found). Each feed gets every component (inactive ones too).
        public static void Instantiated(Object created)
        {
            Feed[] all = feeds;
            if (all.Length == 0 || (object)created == null) return;
            bool wanted = false;
            for (int i = 0; i < all.Length && !wanted; i++) wanted = all[i].Continuous;
            if (!wanted) return;
            Made++;
            LogMade("instantiate", created);
            Component component = created as Component;
            GameObject go = created as GameObject ?? (component != null ? component.gameObject : null);
            if (go == null) return;
            Component[] parts = go.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < all.Length; i++)
                for (int k = 0; k < parts.Length; k++) all[i].Put(parts[k]);
        }

        // After GameObject.AddComponent (any overload): the component added.
        public static void Added(Component added)
        {
            Feed[] all = feeds;
            if (all.Length == 0 || (object)added == null) return;
            Made++;
            LogMade("add", added);
            for (int i = 0; i < all.Length; i++) all[i].Put(added);
        }
    }

    // Every component of one type in the loaded scenes, inactive ones and those kept over loads (DontDestroyOnLoad)
    // included, kept up to date without searching the scene each time: collected with one
    // Resources.FindObjectsOfTypeAll when the loaded scenes change or a level starts (GameManager.InitStart: a level's
    // objects come in over several frames of its load), then the components of what the game makes (PerfSpawn).
    // Destroyed ones drop out. A replacement for a FindObjectsOfType every so often; a consumer that wants only
    // active ones tests activeInHierarchy itself.
    public sealed class PerfFind
    {
        static int levelEpoch;
        public static int LevelEpoch { get { return levelEpoch; } }
        readonly Type type;
        readonly string label;
        readonly PerfSpawn.Feed feed = PerfSpawn.Open();
        readonly List<Component> items = new List<Component>();
        readonly HashSet<int> ids = new HashSet<int>();
        int signature = int.MinValue, epoch = -1, lastFrame = -10;
        public int Collects;

        public PerfFind(Type type)
        {
            this.type = type;
            label = "collect " + type.Name;
        }

        // -mrb-scans cached|game: cached (the PS Vita default) gives PerfUi, PerfScriptUi and PerfGpu their components
        // from registries; game, the FindObjectsOfType searches every 0.25-2 s. Follows -mrb-light-alt.
        static int altSeen = -1;
        static bool enabled;

        // A flag's value: -mrb-light-alt's added words while they are in force (PerfLights.AltExtra), else args.txt.
        public static string Flag(string flag)
        {
            string value = Platform.Value(flag);
            string[] extra = PerfLights.AltExtra.Split(' ');
            for (int i = 0; i + 1 < extra.Length; i++)
                if (extra[i] == flag) value = extra[i + 1];
            return value;
        }

        public static bool Enabled
        {
            get
            {
                if (altSeen != PerfLights.AltVersion)
                {
                    altSeen = PerfLights.AltVersion;
                    string value = Flag("-mrb-scans");
                    enabled = Platform.Vita ? value != "game" : value == "cached";
                }
                return enabled;
            }
        }

        // GameManager.InitStart (through PerfGc.SceneStart): collect again at the next call.
        public static void LevelStarted()
        {
            levelEpoch++;
        }

        // The loaded scenes, as a number that changes when one is loaded or unloaded.
        static int Scenes()
        {
            int count = UnityEngine.SceneManagement.SceneManager.sceneCount, sum = count * 7919;
            for (int i = 0; i < count; i++) sum = sum * 31 + UnityEngine.SceneManagement.SceneManager.GetSceneAt(i).GetHashCode();
            return sum;
        }

        // Up to date; call at most once a frame per consumer, from the frames it runs (it may skip frames: then it
        // collects again).
        public List<Component> All()
        {
            int frame = Time.frameCount;
            if (frame == lastFrame) return items;
            bool gap = !feed.Continuous;
            lastFrame = frame;
            feed.Want();
            int scenes = Scenes();
            if (gap || scenes != signature || epoch != levelEpoch || feed.Overflowed())
            {
                signature = scenes;
                epoch = levelEpoch;
                feed.Take();
                Collect();
                return items;
            }
            List<Object> made = feed.Take();
            for (int i = 0; i < made.Count; i++)
            {
                Object o = made[i];
                if (o == null) continue;
                Component component = o as Component;
                // (PerfSpawn hands over every component of a clone, and the component AddComponent added)
                if (component != null && type.IsInstanceOfType(component)) Keep(component);
            }
            if (made.Count > 0 || (frame & 63) == 0) Prune();
            if (Checking) Check();
            return items;
        }

        // -mrb-scans check: the registries in use, and each call compared with FindObjectsOfType (the active objects):
        // an active component the search finds that the registry doesn't hold counts as missing (the first ones named,
        // with their scene). MRB_SCANS check <type>: N checks, M missing, every 20 checks.
        static int checkState;
        int checks, missing, missingLogged;

        static bool Checking
        {
            get
            {
                if (checkState == 0) checkState = Flag("-mrb-scans") == "check" ? 1 : 2;
                return checkState == 1;
            }
        }

        void Check()
        {
            checks++;
            foreach (Object o in Object.FindObjectsOfType(type))
            {
                Component c = o as Component;
                if (c == null || ids.Contains(c.GetInstanceID())) continue;
                missing++;
                if (missingLogged++ < 10)
                    Debug.Log("MRB_SCANS check " + type.Name + " missing: " + c.name + " (root " + c.transform.root.name + ", scene '" + c.gameObject.scene.name +
                              "' valid " + c.gameObject.scene.IsValid() + ")");
            }
            if (checks % 20 == 0) Debug.Log("MRB_SCANS check " + type.Name + ": " + checks + " checks, " + missing + " missing, " + items.Count + " held");
        }

        static bool probed;

        // Every component of a type in the scenes, inactive ones included, and in the objects kept over loads.
        // Resources.FindObjectsOfTypeAll gives the scenes' objects and the assets (prefabs); a scene object has a valid
        // scene. But in Unity 5.3 a DontDestroyOnLoad object has none either (scene '', IsValid false: `_Global` and
        // `_Soundbank` after the first load, in Vita3K, `-mrb-scans check`), like an asset. Those come from
        // FindObjectsOfType instead (the active ones, which leaves out assets), and from the hierarchies under their
        // roots (their inactive children). The roots seen are kept for every type.
        static readonly HashSet<Transform> keptRoots = new HashSet<Transform>();
        static readonly List<Component> sceneComponents = new List<Component>();
        static readonly HashSet<int> sceneIds = new HashSet<int>();

        public static List<Component> SceneComponents(Type type)
        {
            sceneComponents.Clear();
            sceneIds.Clear();
            foreach (Object o in Resources.FindObjectsOfTypeAll(type))
            {
                Component c = o as Component;
                if (c != null && c.gameObject.scene.IsValid() && sceneIds.Add(c.GetInstanceID())) sceneComponents.Add(c);
            }
            foreach (Object o in Object.FindObjectsOfType(type))
            {
                Component c = o as Component;
                if (c == null || c.gameObject.scene.IsValid()) continue;
                keptRoots.Add(c.transform.root);
            }
            keptRoots.RemoveWhere(t => t == null);
            foreach (Transform root in keptRoots)
                foreach (Component c in root.GetComponentsInChildren(type, true))
                    if (sceneIds.Add(c.GetInstanceID())) sceneComponents.Add(c);
            return sceneComponents;
        }

        void Keep(Component c)
        {
            if (ids.Add(c.GetInstanceID())) items.Add(c);
        }

        void Prune()
        {
            for (int i = items.Count - 1; i >= 0; i--)
                if (items[i] == null)
                {
                    int last = items.Count - 1;
                    items[i] = items[last];
                    items.RemoveAt(last);
                }
            if (ids.Count > items.Count + 256)
            {
                ids.Clear();
                foreach (Component c in items) ids.Add(c.GetInstanceID());
            }
        }

        void Collect()
        {
            long start = PerfCost.Start();
            items.Clear();
            ids.Clear();
            foreach (Component c in SceneComponents(type)) Keep(c);
            Collects++;
            if (Checking && !probed)
            {
                // What scene Unity 5.3 gives the objects kept over loads (DontDestroyOnLoad), once.
                probed = true;
                foreach (string name in new[] { "_Global", "_Soundbank", "Player1", "MrbPerfLights" })
                {
                    GameObject go = GameObject.Find(name);
                    if (go != null)
                        Debug.Log("MRB_SCANS probe " + name + ": scene '" + go.scene.name + "' valid " + go.scene.IsValid() + " loaded " + go.scene.isLoaded +
                                  " buildIndex " + go.scene.buildIndex + ", id " + go.GetInstanceID());
                }
            }
            PerfCost.Stop(label, start);
        }
    }
}
