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
        int signature = int.MinValue, epoch = -1, lastFrame = -10, lastMade = -1, failuresLogged;
        float retryAt;
        public int Collects;
        public bool Valid { get { return signature != int.MinValue && Time.realtimeSinceStartup >= retryAt; } }
        public int LastMade { get { return lastMade; } }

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
            int madeNow = PerfSpawn.Made;
            if (frame == lastFrame && madeNow == lastMade) return items;
            bool gap = !feed.Continuous;
            lastFrame = frame;
            feed.Want();
            int scenes = Scenes();
            if ((gap || scenes != signature || epoch != levelEpoch || feed.Overflowed()) && Time.realtimeSinceStartup >= retryAt)
            {
                signature = scenes;
                epoch = levelEpoch;
                feed.Take();
                try
                {
                    Collect();
                    lastMade = madeNow;
                }
                catch (Exception exception)
                {
                    // Not left empty for the rest of the scene: collected again in a second. Until then the registry
                    // holds only what the game makes (Collect cleared it before it threw).
                    signature = int.MinValue;
                    retryAt = Time.realtimeSinceStartup + 1f;
                    if (failuresLogged++ < 5) Debug.Log("MRB_SCANS collect " + type.Name + " failed, again in 1 s: " + exception);
                }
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
            lastMade = madeNow;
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
        // Destroyed roots must leave the set. Player1 and AllyOld (the ally GameManager carries into the next level) are
        // kept roots after a level the game leaves for the next by itself (5-3 into 5-4, 3-1 into 3-2); the next load
        // (the menu, a death's reload) destroys them, and on the PS Vita player their instance id then reads 0.
        // UnityEngine.Object hashes by that id, so the HashSet<Transform> this was looked in the wrong bucket and never
        // removed them (MonoPSP2's RemoveWhere calls Remove, which hashes again). Every later collect of every type
        // called GetComponentsInChildren on them and threw a NullReferenceException (no message) for the rest of the
        // session: the registries stayed empty (no HUD overlay, UI Animators running, the neutral
        // BrightnessContrastGamma pass on, no lights for PerfLights), and the list8 levels, which collect again each
        // frame, threw every frame (docs/perf.md, "Empty registries after a level change"). Now the set compares by
        // reference, a root whose id is 0 is never touched natively, a root that throws anyway is dropped, an unreadable
        // component is skipped, each is reported (MRB_SCANS), and a collect that fails anyway is tried again 1 s later.
        // By reference: UnityEngine.Object hashes by its instance id, and a stale root's id has turned to 0 by the time
        // it is dropped, so a HashSet with Unity's own equality looked in the wrong bucket and never removed it.
        static readonly HashSet<Transform> keptRoots = new HashSet<Transform>(new ByReference());

        sealed class ByReference : IEqualityComparer<Transform>
        {
            public bool Equals(Transform a, Transform b) { return ReferenceEquals(a, b); }
            public int GetHashCode(Transform t) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(t); }
        }

        // A stale wrapper: its instance id (a managed field, never 0 for a live object) has turned to 0. Tested before any
        // native call on it: `== null` only looks at the cached pointer, and the native object behind it may be gone.
        static bool Stale(Transform t)
        {
            return t.GetInstanceID() == 0;
        }
        // Each root's name and id when it was kept, by reference: the stale one's id reads 0 by the time it is dropped.
        static readonly List<KeyValuePair<Transform, string>> keptNames = new List<KeyValuePair<Transform, string>>();
        static readonly List<Transform> staleRoots = new List<Transform>();
        static readonly List<Component> sceneComponents = new List<Component>();
        static readonly HashSet<int> sceneIds = new HashSet<int>();
        public static int StaleRoots, Unreadable;
        static int staleLogged, unreadableLogged;

        // The component's scene, or false when it can't be read (a stale object).
        static bool InScene(Component c, out bool readable)
        {
            readable = true;
            try
            {
                GameObject go = c.gameObject;
                if ((object)go != null) return go.scene.IsValid();
            }
            catch (Exception)
            {
            }
            readable = false;
            return false;
        }

        static void SkipUnreadable(Component c, string where)
        {
            Unreadable++;
            if (unreadableLogged++ < 5)
                Debug.Log("MRB_SCANS skipped a " + c.GetType().Name + " that can't be read (" + where + ", id " + c.GetInstanceID() + ")");
        }

        public static List<Component> SceneComponents(Type type)
        {
            sceneComponents.Clear();
            sceneIds.Clear();
            bool readable;
            foreach (Object o in Resources.FindObjectsOfTypeAll(type))
            {
                Component c = o as Component;
                if (c == null) continue;
                if (InScene(c, out readable))
                {
                    if (sceneIds.Add(c.GetInstanceID())) sceneComponents.Add(c);
                }
                else if (!readable) SkipUnreadable(c, "FindObjectsOfTypeAll");
            }
            foreach (Object o in Object.FindObjectsOfType(type))
            {
                Component c = o as Component;
                if (c == null || InScene(c, out readable)) continue;
                if (!readable)
                {
                    SkipUnreadable(c, "FindObjectsOfType");
                    continue;
                }
                Transform root;
                try { root = c.transform.root; }
                catch (Exception)
                {
                    SkipUnreadable(c, "its root");
                    continue;
                }
                string rootName;
                try
                {
                    if (Stale(root)) throw new NullReferenceException();
                    rootName = root.name + " (" + root.GetInstanceID() + ")";
                }
                catch (Exception)
                {
                    // Seen on the way out of a level: the root of an object kept over loads answers as a Transform
                    // with instance id 0 that throws on every call. Not kept; named by the component that led to it.
                    string via;
                    try { via = c.GetType().Name + " on " + c.name; }
                    catch (Exception) { via = c.GetType().Name + " " + c.GetInstanceID(); }
                    SkipUnreadable(c, "its root, id " + root.GetInstanceID() + ", via " + via);
                    continue;
                }
                if (keptRoots.Add(root))
                {
                    if (keptNames.Count > 256) keptNames.Clear();
                    keptNames.Add(new KeyValuePair<Transform, string>(root, rootName));
                }
            }
            // Destroyed roots go (by reference: Unity's hash is the instance id, which has turned to 0 by then, so the
            // old id-hashed set never found them to remove them). One whose id turned to 0 is reported.
            staleRoots.Clear();
            foreach (Transform root in keptRoots)
                if (root == null) staleRoots.Add(root);
            foreach (Transform root in staleRoots)
            {
                keptRoots.Remove(root);
                if (Stale(root)) Report(root, "removed a destroyed kept root", type);
            }
            staleRoots.Clear();
            foreach (Transform root in keptRoots)
            {
                Component[] parts;
                if (Stale(root))
                {
                    staleRoots.Add(root);
                    continue;
                }
                try { parts = root.GetComponentsInChildren(type, true); }
                catch (Exception)
                {
                    staleRoots.Add(root);
                    continue;
                }
                foreach (Component c in parts)
                    if (c != null && sceneIds.Add(c.GetInstanceID())) sceneComponents.Add(c);
            }
            foreach (Transform root in staleRoots)
            {
                keptRoots.Remove(root);
                StaleRoots++;
                Report(root, "dropped a kept root that can no longer be read", type);
            }
            return sceneComponents;
        }

        static void Report(Transform root, string what, Type type)
        {
            string name = "id " + root.GetInstanceID();
            for (int i = keptNames.Count - 1; i >= 0; i--)
                if (ReferenceEquals(keptNames[i].Key, root))
                {
                    name = keptNames[i].Value + ", id now " + root.GetInstanceID();
                    keptNames.RemoveAt(i);
                    break;
                }
            if (staleLogged++ < 20)
                Debug.Log("MRB_SCANS " + what + ": " + name + " (collecting " + type.Name + " in " +
                          UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "; " + keptRoots.Count + " kept roots left)");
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
