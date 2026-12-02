using System.Collections.Generic;
using UnityEngine;

// -mrb-lit list / list8 (docs/lighting.md): the lit sprites' point and spot lights chosen here instead of by Unity.
// Unity gives a Vertex pass (onepass) at most 8 lights per object, ranked from the object's centre, so a sprite
// as wide as the screen in a room of many small lights (Level 5-2: 16-24 lights reach each background sprite)
// loses the lights at its sides. Here, for each visible lit sprite: the lights that reach its bounds, each ranked by
// what it gives at the bounds' nearest point (intensity, distance curve, spot cone, culling mask), and the best 4
// (list) or 8 (list8) go into the sprite's MaterialPropertyBlock, one light per lane, with the cone and distance
// constants worked out (tools/shaders/vita/MrbLit.cginc, MRB_LIST). Driven by PerfLights (Tick from its LateUpdate).
//
// What it costs on the CPU is the ranking (sprites x lights) and the property block writes, so both happen only
// when needed. Positions are in world space relative to an origin written with the list (the sprite's position
// then), so a moving camera changes nothing. Two ways to tell when (-mrb-list-update):
// - lazy (the default): each light is compared with the last frame on its own. A sprite is ranked again when it
//   moved (its bounds), changed layer or came back into view, when the set of lights changed, or when a light that
//   moved or turned this frame reaches it now or is one of its lights. A light whose colour, intensity or range
//   changed does the same at most -mrb-list-values-hz times a second (15). A write sets only the values that differ
//   from the last one, and none when nothing does. So the lists are those a ranking of every sprite every frame would
//   give (the lights that don't reach a sprite can't change its ranking), at the cost of the sprites that a moving
//   light reaches: Level 5-2's 24 RotatingSpots move every frame.
// - game (the first version): one sum over every light's position, direction, cone and mask, so a single moving
//   light ranks and rewrites every visible sprite every frame; otherwise a sprite is ranked again when it moved, and
//   every 0.25 s; between rankings a sprite whose chosen lights changed colour, intensity or range gets their new
//   values at most 15 times a second.
// MRB_LIGHTS list stats every 10 s: sprites, rankings and writes per second, ms per frame.
namespace MrbCompat
{
    public static class PerfLightList
    {
        class Candidate
        {
            public Light light;
            public int id;
            public Vector3 position, forward, axis;
            public float range, rangeSq, luminance, coneCos, coneScale, coneOffset, k25;
            public Color colour;
            public int mask;
            public bool spot, changed;  // changed: colour, intensity or range differ from the last frame's
            // lazy only: one record per light, kept across frames
            public Transform transform;
            public LightType type;
            public float spotAngle = float.NaN;  // the angle the cone constants are for
            public int seen = -1;  // the tick it was last a candidate in
            public int version;  // counts the frames its geometry or values changed
            public bool pending;  // in pendingValues
            public int index;  // its place in live this frame
            public int mark;  // UpdateLazy's union stamp
        }

        class Target
        {
            public SpriteRenderer renderer;
            public int id;  // the renderer's instance id (byId's key)
            public int cap = 8;  // -mrb-list-cap: at most this many lights for this sprite
            public MaterialPropertyBlock block;
            public int count = -1;  // lights written; -1 before the first write
            public int[] chosen = new int[8];  // their light instance ids
            public Bounds bounds;  // when last ranked
            public float geometry;  // geometryState then
            // lazy only
            public GameObject gameObject;
            public Transform transform;
            public int layer = -1;  // when last ranked
            public bool visible;  // last frame
            public readonly Candidate[] picked = new Candidate[8];  // the chosen lights' records
            public float[] written;  // the values last set (vals' layout), null before the first write
            public readonly List<Candidate> reach = new List<Candidate>();  // lazy: every light that scored over the floor then
            public bool stale;  // -mrb-list-slice: lights that reach it moved since its last ranking
            public Vector3 origin;
            public bool hasOrigin;
            public Box cachedBox;
        }

        static readonly List<Candidate> candidates = new List<Candidate>();
        static readonly List<Candidate> directionals = new List<Candidate>();
        static readonly List<Transform> changedLightTransforms = new List<Transform>();
        static readonly Dictionary<int, int> candidateById = new Dictionary<int, int>();
        static readonly Dictionary<int, Vector4> previousValues = new Dictionary<int, Vector4>();
        // A sum over what decides the ranking apart from intensity and range: the lights' positions, directions, cones,
        // masks and number, and the directional lights.
        static float geometryState;
        static readonly List<Target> targets = new List<Target>();
        static readonly Dictionary<int, Target> byId = new Dictionary<int, Target>();
        static float nextRefresh, nextRank, nextValues, nextStats;
        static bool reported;
        static int[] ids;
        static readonly float[] scores = new float[8];
        static readonly int[] best = new int[8];
        static readonly Candidate[] picks = new Candidate[8];
        const int Vectors = 32, Values = Vectors * 4;
        static readonly float[] vals = new float[Values];
        static int ranked, written, frames;
        static readonly System.Diagnostics.Stopwatch watch = new System.Diagnostics.Stopwatch();
        static readonly System.Diagnostics.Stopwatch part = new System.Diagnostics.Stopwatch();
        static double totalMs, maxMs, prepareMs, refreshMaxMs;
        static int movedSum, valuesSum, incrementalCount;
        // -mrb-list-update lazy: a sprite whose bounds, layer and the set of lights are as at its last ranking is
        // ranked again over the lights that reached it then and those that changed since (moved, pendingValues),
        // in live's order: any other light scored at most the floor then and hasn't changed, so the ranking is the
        // full one's. lazy-full ranks over every light (to compare).
        public static bool Incremental = true;
        // -mrb-list-slice <n> (lazy): a sprite whose list changes only because lights moved (not itself, not the set of
        // lights) is ranked and written on every n-th frame, its turn by its index; in between it is marked stale, and its
        // turn ranks it over every light (the frames it skipped moved lights too). 1: every frame, exact.
        public static int Slice = 1;
        // -mrb-list-refresh <s>: how often the scene's sprites are searched for new lit ones (FindObjectsOfType, 7.5-8.5
        // ms on the console); 1 s by default. A new lit sprite is lit by Unity's 8 lights per vertex until found.
        public static float Refresh = 1f;
        // -mrb-list-find hooks|scan|check: how new lit sprites are found.
        // - scan (the first version): FindObjectsOfType<SpriteRenderer> every Refresh seconds, 7.5-8.5 ms on the console
        //   (it walks every loaded object, assets included): one long frame a second.
        // - hooks (default): a registry. At a scene's start (or when the lists start again) every SpriteRenderer of the
        //   loaded scenes, inactive ones too, and the active ones FindObjectsOfType sees (kept over loads) are collected
        //   once; after that the sprites the game makes come from PerfSpawn (the rewriter's hooks on Instantiate and
        //   AddComponent), taken each frame. A registered sprite that isn't a target yet is looked at again once every
        //   Refresh seconds, a few each frame, and becomes one as the scan would make it: active in the hierarchy, with a
        //   lit material (the game swaps materials). So a sprite is a target no later than with the scan, and a new one
        //   from its first frame.
        // - check: hooks, and the scan every Refresh seconds as well: a lit active sprite the scan finds that the
        //   registry has never seen counts as missed (MRB_LIGHTS list find missed: the first names), one it holds but
        //   hasn't made a target yet as late. For tests.
        public const int FindScan = 0, FindHooks = 1, FindCheck = 2;
        public static int Find = FindHooks;
        static readonly List<SpriteRenderer> pending = new List<SpriteRenderer>();  // registered, not targets
        static readonly List<int> pendingIds = new List<int>();
        static readonly HashSet<int> known = new HashSet<int>();  // registered: pending and targets
        static readonly List<SpriteRenderer> found = new List<SpriteRenderer>();
        static int pendingCursor, lastTickFrame = -10, lastFind = -1;
        static float sliceCarry;
        static bool collected;
        static float collectRetryAt;
        static int collectFailures;
        static int levelEpoch = -1;
        static readonly PerfSpawn.Feed feed = PerfSpawn.Open();
        static double collectMaxMs, hooksMs, hooksMaxMs;
        static int spawnedObjects, sliceChecks, collects, missedCount, missedLoading, lateCount, missedLogged;
        static bool started;  // the scene's level started since its last collect (PerfFind.LevelStarted)
        static int sliceFrame;
        static readonly List<Candidate> union = new List<Candidate>();
        static int unionStamp;
        static float lastTileSize = -1f, lastFloor = -1f, lastRelative = -1f;
        static int lastPerSprite = -1;
        static double findMs, rankMs, writeMs;

        static double Ms(long start)
        {
            return (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }
        // -mrb-list-verify on (lazy): after each frame's update, every visible sprite ranked from scratch and its list
        // worked out again, against what it holds. Counts in the stats line; a test switch (it costs a full ranking).
        public static bool Verify;
        // -mrb-list-skip on (default) | game: on lays a list out by place (the 4 lights on one side in the first
        // group of 4, the rest in the second) with empty lanes 200 units away, and MrbLit.cginc skips a group where
        // none of its lights reaches the pixel (their sum is exactly 0 there). game: the lights in rank order, empty
        // lanes at the origin, no skipping.
        public static bool Skip = true;
        static readonly int[] order = new int[8];
        static readonly float[] keys = new float[8];
        static int reachFloorId;
        static float reachFloor = float.NaN;
        static int verifyChecked, verifyLights, verifyValues;

        // lazy
        static readonly Dictionary<int, Candidate> records = new Dictionary<int, Candidate>();
        static readonly List<Candidate> live = new List<Candidate>();  // this frame's point and spot lights, in lights' order
        static readonly List<Candidate> moved = new List<Candidate>();  // of them, those whose geometry changed this frame
        static readonly List<Candidate> pendingValues = new List<Candidate>();  // colour, intensity or range changed since the last values frame
        static readonly List<Candidate> liveDirectionals = new List<Candidate>();
        static readonly List<Vector4> directionalState = new List<Vector4>();  // last frame's: per light, id; axis; colour; mask
        static int tick;
        static bool setChanged, directionalsChanged;
        static int mode = -1;  // the update mode the targets were last written in (0 game, 1 lazy)

        static readonly string[] Names = { "_MrbX", "_MrbY", "_MrbZ", "_MrbSX", "_MrbSY", "_MrbSZ", "_MrbCS", "_MrbCO", "_MrbK", "_MrbR", "_MrbG", "_MrbB" };

        static void Ids()
        {
            if (ids != null) return;
            ids = new int[32];
            for (int g = 0; g < 2; g++)
                for (int i = 0; i < 12; i++)
                    ids[g * 12 + i] = Shader.PropertyToID(Names[i] + g);
            ids[24] = Shader.PropertyToID("_MrbCount");
            ids[25] = Shader.PropertyToID("_MrbD0");
            ids[26] = Shader.PropertyToID("_MrbDC0");
            ids[27] = Shader.PropertyToID("_MrbD1");
            ids[28] = Shader.PropertyToID("_MrbDC1");
            ids[29] = Shader.PropertyToID("_MrbListed");
            ids[30] = Shader.PropertyToID("_MrbOrigin");
            ids[31] = Shader.PropertyToID("_MrbSpots");
        }

        public static void SceneChanged()
        {
            reported = false;
            PerfSpriteTiles.SceneChanged();
            targets.Clear();
            byId.Clear();
            previousValues.Clear();
            records.Clear();
            live.Clear();
            moved.Clear();
            pendingValues.Clear();
            liveDirectionals.Clear();
            directionalState.Clear();
            nextRefresh = 0f;
            collected = false;
            started = false;
            levelEpoch = -2;
            missedLogged = 0;
        }

        // Unity's default spot cookie as MrbLit.cginc fits it (mrb_cone_constants): a smoothstep over cos^2.
        static void ConeConstants(float c, out float scale, out float offset)
        {
            if (c <= 0f)
            {
                scale = 0f;
                offset = 1f;
                return;
            }
            float edge = c * c;
            float rIn = 0.6f + 0.0007f * 2f * Mathf.Acos(Mathf.Clamp01(c)) * Mathf.Rad2Deg;
            float inner = edge / (edge + rIn * rIn * (1f - edge));
            scale = 1f / Mathf.Max(inner - edge, 1e-4f);
            offset = -edge * scale;
        }

        static void Add(SpriteRenderer renderer)
        {
            if (renderer == null || byId.ContainsKey(renderer.GetInstanceID())) return;
            Target target = new Target { renderer = renderer, id = renderer.GetInstanceID(), block = new MaterialPropertyBlock(), gameObject = renderer.gameObject, transform = renderer.transform };
            target.cap = CapFor(renderer.name);
            targets.Add(target);
            byId[target.id] = target;
        }

        // The targets whose sprite was destroyed go, from the list and from byId (which would keep their property blocks
        // until the scene changes: in hooks mode every short-lived lit sprite becomes a target).
        static void PruneTargets()
        {
            for (int i = targets.Count - 1; i >= 0; i--)
            {
                if (targets[i].renderer != null) continue;
                Target gone = targets[i];
                Target listed;
                if (byId.TryGetValue(gone.id, out listed) && listed == gone) byId.Remove(gone.id);
                targets.RemoveAt(i);
            }
        }

        static void RefreshTargets(HashSet<Shader> litShaders, float tileSize, bool lazy)
        {
            // (IsTile reads the renderer's name, a new string each time: in lazy mode only while there are tiles)
            bool tiles = !lazy || tileSize > 0f || PerfSpriteTiles.Any;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            SpriteRenderer[] all = Object.FindObjectsOfType<SpriteRenderer>();
            findMs = System.Math.Max(findMs, Ms(start));
            PerfCost.Stop("scan SpriteRenderer (list)", start);
            foreach (SpriteRenderer renderer in all)
            {
                if (renderer == null) continue;
                int id = renderer.GetInstanceID();
                // Every sprite not yet a target is looked at each time: the game swaps materials on its sprites
                // (Character, Enemy, Weapon, ShadowMaker: flash and berserk materials), so one unlit now may be lit later.
                if (byId.ContainsKey(id) || (tiles && PerfSpriteTiles.IsTile(renderer))) continue;
                Material material = renderer.sharedMaterial;
                if (material == null || !litShaders.Contains(material.shader)) continue;
                List<SpriteRenderer> tileList = null;
                try
                {
                    if (tileSize > 0f && renderer.enabled) tileList = PerfSpriteTiles.Tile(renderer, tileSize);
                }
                catch (System.Exception exception)
                {
                    // One sprite that can't be tiled mustn't stop the rest: it gets its list untiled.
                    Debug.LogWarning("MRB_LIGHTS tiling " + renderer.name + ": " + exception.Message);
                }
                if (tileList != null)
                    foreach (SpriteRenderer tile in tileList) Add(tile);
                else
                    Add(renderer);
            }
            PruneTargets();
        }

        // The scan's test for one sprite, for the registry: a tile isn't kept (false, dropped); an inactive or unlit
        // sprite isn't a target yet (false, kept); an active lit one becomes a target (or its tiles), as RefreshTargets
        // makes it (true).
        static bool Promote(SpriteRenderer renderer, HashSet<Shader> litShaders, float tileSize, bool tiles, out bool drop)
        {
            drop = false;
            if (tiles && PerfSpriteTiles.IsTile(renderer))
            {
                drop = true;
                return false;
            }
            if (!renderer.gameObject.activeInHierarchy) return false;
            Material material = renderer.sharedMaterial;
            if (material == null || !litShaders.Contains(material.shader)) return false;
            if (Off(renderer)) return false;  // -mrb-list-off
            List<SpriteRenderer> tileList = null;
            try
            {
                if (tileSize > 0f && renderer.enabled) tileList = PerfSpriteTiles.Tile(renderer, tileSize);
            }
            catch (System.Exception exception)
            {
                Debug.LogWarning("MRB_LIGHTS tiling " + renderer.name + ": " + exception.Message);
            }
            if (tileList != null)
                foreach (SpriteRenderer tile in tileList)
                {
                    known.Add(tile.GetInstanceID());
                    Add(tile);
                }
            else
                Add(renderer);
            return true;
        }

        // A sprite seen for the first time: a target now, or registered for the slice to look at again.
        static void Consider(SpriteRenderer renderer, HashSet<Shader> litShaders, float tileSize, bool tiles)
        {
            if (renderer == null) return;
            int id = renderer.GetInstanceID();
            if (!known.Add(id) || byId.ContainsKey(id)) return;
            bool drop;
            if (Promote(renderer, litShaders, tileSize, tiles, out drop) || drop) return;
            pending.Add(renderer);
            pendingIds.Add(id);
        }

        // hooks: every sprite of the loaded scenes, inactive ones and those kept over loads too. Again at each scene
        // change and level start (GameManager.InitStart): a level's objects come in over several frames of its load.
        static void Collect(HashSet<Shader> litShaders, float tileSize, bool tiles)
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            pending.Clear();
            pendingIds.Clear();
            known.Clear();
            pendingCursor = 0;
            PruneTargets();
            foreach (Target target in targets) known.Add(target.renderer.GetInstanceID());
            // Every SpriteRenderer of the scenes, inactive ones and those kept over loads too (PerfFind.SceneComponents).
            foreach (Component c in PerfFind.SceneComponents(typeof(SpriteRenderer))) Consider((SpriteRenderer)c, litShaders, tileSize, tiles);
            found.Clear();
            collects++;
            collectMaxMs = System.Math.Max(collectMaxMs, Ms(start));
            PerfCost.Stop("collect SpriteRenderer (list)", start);
        }

        // hooks: the objects the game made since the last frame.
        static void Spawned(HashSet<Shader> litShaders, float tileSize, bool tiles)
        {
            List<Object> made = feed.Take();
            for (int i = 0; i < made.Count; i++)
            {
                Object o = made[i];
                if (o == null) continue;  // destroyed since
                spawnedObjects++;
                // (PerfSpawn hands over every component of a clone, and the component AddComponent added)
                SpriteRenderer sprite = o as SpriteRenderer;
                if (sprite == null) continue;
                if (PerfSpawn.Logging) Debug.Log("MRB_SPAWN sprite " + sprite.name + "#" + sprite.GetInstanceID());
                Consider(sprite, litShaders, tileSize, tiles);
            }
            found.Clear();
        }

        // hooks: every registered sprite that isn't a target looked at once per Refresh, a share of them each frame.
        static void CheckSome(HashSet<Shader> litShaders, float tileSize, bool tiles)
        {
            int count = pending.Count;
            if (count == 0) return;
            sliceCarry += count * Mathf.Clamp(Time.unscaledDeltaTime, 0f, 0.25f) / Refresh;
            int n = (int)sliceCarry;
            if (n <= 0) return;
            sliceCarry -= n;
            if (n > count) n = count;
            for (int k = 0; k < n && pending.Count > 0; k++)
            {
                if (pendingCursor >= pending.Count)
                {
                    pendingCursor = 0;
                    PruneTargets();
                }
                int at = pendingCursor;
                SpriteRenderer renderer = pending[at];
                sliceChecks++;
                bool drop = renderer == null, promoted = false;
                if (!drop) promoted = Promote(renderer, litShaders, tileSize, tiles, out drop);
                if (drop || promoted)
                {
                    if (renderer == null) known.Remove(pendingIds[at]);
                    int last = pending.Count - 1;
                    pending[at] = pending[last];
                    pendingIds[at] = pendingIds[last];
                    pending.RemoveAt(last);
                    pendingIds.RemoveAt(last);
                }
                else pendingCursor++;
            }
        }

        // check: the scan, against the registry.
        static void CheckScan(HashSet<Shader> litShaders, float tileSize, bool tiles)
        {
            foreach (SpriteRenderer renderer in Object.FindObjectsOfType<SpriteRenderer>())
            {
                if (renderer == null) continue;
                int id = renderer.GetInstanceID();
                if (byId.ContainsKey(id) || (tiles && PerfSpriteTiles.IsTile(renderer))) continue;
                Material material = renderer.sharedMaterial;
                if (material == null || !litShaders.Contains(material.shader)) continue;
                if (known.Contains(id))
                {
                    lateCount++;
                    continue;
                }
                // Before the level starts (GameManager.InitStart, which collects again) the load is still bringing in
                // the scene's objects: those count apart.
                if (!started) missedLoading++;
                else missedCount++;
                if (started && missedLogged++ < 20)
                    Debug.Log("MRB_LIGHTS list find missed: " + renderer.name + "#" + id + " (parent " + (renderer.transform.parent != null ? renderer.transform.parent.name : "-") +
                              ", root " + renderer.transform.root.name + " id " + renderer.transform.root.gameObject.GetInstanceID() + ", parent id " + (renderer.transform.parent != null ? renderer.transform.parent.gameObject.GetInstanceID() : 0) + ", scene " + renderer.gameObject.scene.name + ", material " + renderer.sharedMaterial.name + ")");
                Consider(renderer, litShaders, tileSize, tiles);  // counted once
            }
        }

        static void PrepareLights(List<Light> lights)
        {
            int n = 0, d = 0;
            float geometry = 0f;
            candidateById.Clear();
            foreach (Light light in lights)
            {
                if (light == null || !light.isActiveAndEnabled || light.cullingMask == 0) continue;
                if (light.type == LightType.Directional && light.intensity > 0f)
                {
                    if (d == directionals.Count) directionals.Add(new Candidate());
                    Candidate dir = directionals[d++];
                    dir.light = light;
                    dir.colour = light.color * light.intensity;
                    dir.luminance = Mathf.Max(dir.colour.r, Mathf.Max(dir.colour.g, dir.colour.b));
                    dir.mask = light.cullingMask;
                    dir.axis = -light.transform.forward;
                    geometry += dir.axis.x * 2.3f + dir.axis.y * 3.3f + dir.colour.r * 1.1f + dir.colour.g * 1.7f + dir.colour.b * 2.1f + dir.mask * 1e-9f;
                    continue;
                }
                if (light.type != LightType.Point && light.type != LightType.Spot) continue;
                float intensity = light.intensity;
                if (intensity <= 0f || light.range <= 0f) continue;
                if (n == candidates.Count) candidates.Add(new Candidate());
                Candidate c = candidates[n];
                candidateById[light.GetInstanceID()] = n;
                n++;
                Transform t = light.transform;
                c.light = light;
                c.id = light.GetInstanceID();
                c.position = t.position;
                c.forward = t.forward;
                c.range = light.range;
                c.rangeSq = c.range * c.range;
                c.colour = light.color * intensity;
                c.luminance = Mathf.Max(c.colour.r, Mathf.Max(c.colour.g, c.colour.b));
                c.mask = light.cullingMask;
                c.spot = light.type == LightType.Spot;
                c.coneCos = c.spot ? Mathf.Cos(light.spotAngle * 0.5f * Mathf.Deg2Rad) : -1f;
                ConeConstants(c.coneCos, out c.coneScale, out c.coneOffset);
                c.k25 = 25f / c.rangeSq;
                c.axis = c.spot ? -c.forward : new Vector3(0f, 0f, 1f);
                Vector4 values = new Vector4(c.colour.r, c.colour.g, c.colour.b, c.range);
                Vector4 previous;
                c.changed = !previousValues.TryGetValue(c.id, out previous) || previous != values;
                previousValues[c.id] = values;
                geometry += c.position.x * 1.3f + c.position.y * 2.9f + c.position.z * 4.1f + c.forward.x * 0.7f + c.forward.y * 1.9f +
                            c.forward.z * 0.3f + c.coneCos + c.mask * 1e-9f;
            }
            candidates.RemoveRange(n, candidates.Count - n);
            directionals.RemoveRange(d, directionals.Count - d);
            geometryState = geometry + n * 11f + d * 13f;
        }

        static bool Same(Vector3 a, Vector3 b)
        {
            return a.x == b.x && a.y == b.y && a.z == b.z;
        }

        static bool Same(Vector4 a, Vector4 b)
        {
            return a.x == b.x && a.y == b.y && a.z == b.z && a.w == b.w;
        }

        // Lazy: the lights as records kept across frames, each compared with its last frame. Fills live (the point
        // and spot lights, in lights' order, so ties rank as in game mode), moved, pendingValues, liveDirectionals,
        // setChanged and directionalsChanged.
        static void PrepareLazy(List<Light> lights, bool readValues)
        {
            tick++;
            int n = 0, d = 0;
            bool set = false, dirs = false;
            moved.Clear();
            changedLightTransforms.Clear();
            for (int i = 0; i < lights.Count; i++)
            {
                Light light = lights[i];
                if (light == null || !light.isActiveAndEnabled) continue;
                int id = light.GetInstanceID();
                Candidate c;
                bool knownRec = records.TryGetValue(id, out c);
                bool present = knownRec && c.seen == tick - 1;
                if (present && c.type != LightType.Directional && !readValues)
                {
                    c.seen = tick;
                    if (n == live.Count) live.Add(c);
                    else live[n] = c;
                    c.index = n;
                    n++;
                    if (c.transform.hasChanged)
                    {
                        // Defer clearing hasChanged until after all lights and targets finish reading it,
                        // so multiple lights or a light+sprite sharing one Transform all observe movement.
                        changedLightTransforms.Add(c.transform);
                        Vector3 pos = c.transform.position;
                        Vector3 fwd = c.transform.forward;
                        if (!Same(c.position, pos) || !Same(c.forward, fwd))
                        {
                            c.position = pos;
                            c.forward = fwd;
                            if (c.spot) c.axis = -fwd;
                            c.version++;
                            moved.Add(c);
                        }
                    }
                    continue;
                }
                int mask = light.cullingMask;
                if (mask == 0) continue;
                LightType type = knownRec ? c.type : light.type;
                if (type == LightType.Directional)
                {
                    float strength = light.intensity;
                    if (strength <= 0f) continue;
                    if (d == liveDirectionals.Count) liveDirectionals.Add(new Candidate());
                    Candidate dir = liveDirectionals[d];
                    dir.light = light;
                    dir.colour = light.color * strength;
                    dir.luminance = Mathf.Max(dir.colour.r, Mathf.Max(dir.colour.g, dir.colour.b));
                    dir.mask = mask;
                    dir.axis = -light.transform.forward;
                    Vector4 idState = new Vector4(id, mask, 0f, 0f);
                    Vector4 axisState = dir.axis;
                    Vector4 colourState = dir.colour;
                    if (directionalState.Count < (d + 1) * 3)
                    {
                        directionalState.Add(idState);
                        directionalState.Add(axisState);
                        directionalState.Add(colourState);
                        dirs = true;
                    }
                    else if (!Same(directionalState[d * 3], idState) || !Same(directionalState[d * 3 + 1], axisState) || !Same(directionalState[d * 3 + 2], colourState))
                    {
                        directionalState[d * 3] = idState;
                        directionalState[d * 3 + 1] = axisState;
                        directionalState[d * 3 + 2] = colourState;
                        dirs = true;
                    }
                    d++;
                    continue;
                }
                if (type != LightType.Point && type != LightType.Spot) continue;
                float intensity = light.intensity;
                float range = light.range;
                if (intensity <= 0f || range <= 0f) continue;
                if (!knownRec)
                {
                    c = new Candidate { light = light, id = id, transform = light.transform, type = type };
                    records[id] = c;
                }
                if (!present) set = true;
                c.seen = tick;
                if (n == live.Count) live.Add(c);
                else live[n] = c;
                c.index = n;
                n++;
                bool hasChanged = c.transform.hasChanged;
                bool xfChanged = !present || Verify || hasChanged;
                Vector3 position = c.position;
                Vector3 forward = c.forward;
                if (xfChanged)
                {
                    if (hasChanged) changedLightTransforms.Add(c.transform);
                    position = c.transform.position;
                    forward = c.transform.forward;
                }
                bool spot = type == LightType.Spot;
                if (spot)
                {
                    float angle = light.spotAngle;
                    if (!c.spot || angle != c.spotAngle)
                    {
                        c.spotAngle = angle;
                        c.coneCos = Mathf.Cos(angle * 0.5f * Mathf.Deg2Rad);
                        ConeConstants(c.coneCos, out c.coneScale, out c.coneOffset);
                        present = false;  // counts as moved
                    }
                }
                else if (c.spot || c.coneCos != -1f)
                {
                    c.spotAngle = float.NaN;
                    c.coneCos = -1f;
                    ConeConstants(c.coneCos, out c.coneScale, out c.coneOffset);
                    present = false;
                }
                Color colour = light.color * intensity;
                bool geometry = !present || c.spot != spot || c.mask != mask || (xfChanged && (!Same(c.position, position) || !Same(c.forward, forward)));
                bool values = c.version == 0 || c.range != range || c.colour.r != colour.r || c.colour.g != colour.g || c.colour.b != colour.b ||
                              c.colour.a != colour.a;
                if (geometry)
                {
                    c.position = position;
                    c.forward = forward;
                    c.mask = mask;
                    c.spot = spot;
                    c.axis = spot ? -forward : new Vector3(0f, 0f, 1f);
                }
                if (values)
                {
                    c.range = range;
                    c.rangeSq = range * range;
                    c.k25 = 25f / c.rangeSq;
                    c.colour = colour;
                    c.luminance = Mathf.Max(colour.r, Mathf.Max(colour.g, colour.b));
                }
                if (geometry || values) c.version++;
                if (geometry) moved.Add(c);
                else if (values && !c.pending)
                {
                    c.pending = true;
                    pendingValues.Add(c);
                }
            }
            if (n != live.Count)
            {
                set = true;
                live.RemoveRange(n, live.Count - n);
            }
            if (d != liveDirectionals.Count)
            {
                dirs = true;
                liveDirectionals.RemoveRange(d, liveDirectionals.Count - d);
                directionalState.RemoveRange(d * 3, directionalState.Count - d * 3);
            }
            setChanged = set;
            directionalsChanged = dirs;
        }

        // A sprite's bounds and layer as Score reads them, worked out once per sprite rather than once per light.
        struct Box
        {
            public float minX, minY, minZ, maxX, maxY, maxZ, centerX, centerY, centerZ;
            public int bit;

            public Box(Bounds bounds, int layer)
            {
                Vector3 min = bounds.min, max = bounds.max, center = bounds.center;
                minX = min.x;
                minY = min.y;
                minZ = min.z;
                maxX = max.x;
                maxY = max.y;
                maxZ = max.z;
                centerX = center.x;
                centerY = center.y;
                centerZ = center.z;
                bit = 1 << layer;
            }
        }

        // What a light gives a sprite at its best point: distance curve at the bounds' nearest point, times the
        // cone at the better of that point, the centre, and where the spot's axis meets the sprite's plane.
        // Written out in floats (the same operations, in the same order, as Vector3's and Mathf's): IL2CPP calls each
        // of those as a method, and on the PS Vita that made a ranking cost some 2.5 us a light.
        static float Score(Candidate c, ref Box box)
        {
            if ((c.mask & box.bit) == 0) return 0f;
            float px = c.position.x, py = c.position.y, pz = c.position.z;
            float qx = px < box.minX ? box.minX : px > box.maxX ? box.maxX : px;
            float qy = py < box.minY ? box.minY : py > box.maxY ? box.maxY : py;
            float qz = pz < box.minZ ? box.minZ : pz > box.maxZ ? box.maxZ : pz;
            float ex = qx - px, ey = qy - py, ez = qz - pz;
            float d2 = ex * ex + ey * ey + ez * ez;
            if (d2 >= c.rangeSq) return 0f;
            float k = d2 * c.k25;
            float fade = 2.7777778f - k * 0.11111111f;
            float distance = (fade < 0f ? 0f : fade > 1f ? 1f : fade) / (1f + k);
            float cone = 1f;
            if (c.spot)
            {
                float fx = c.forward.x, fy = c.forward.y, fz = c.forward.z;
                float best = Cos(fx, fy, fz, ex, ey, ez);
                float atCenter = Cos(fx, fy, fz, box.centerX - px, box.centerY - py, box.centerZ - pz);
                if (atCenter > best) best = atCenter;
                if (fz * (box.centerZ - pz) > 0f)
                {
                    float along = (box.centerZ - pz) / fz;
                    float hx = px + fx * along, hy = py + fy * along;
                    if (hx >= box.minX && hx <= box.maxX && hy >= box.minY && hy <= box.maxY) best = 1f;
                }
                float t = best * best * c.coneScale + c.coneOffset;
                t = t < 0f ? 0f : t > 1f ? 1f : t;
                if (best <= 0f) t = 0f;
                cone = t * t * (3f - 2f * t);
            }
            return c.luminance * distance * cone;
        }

        // The cosine between a spot's axis and the vector to a point (1 at the light itself).
        static float Cos(float fx, float fy, float fz, float tx, float ty, float tz)
        {
            float length = (float)System.Math.Sqrt(tx * tx + ty * ty + tz * tz);
            return length > 1e-4f ? (fx * tx + fy * ty + fz * tz) / length : 1f;
        }

        // The best perSprite lights of the list for the target into best[]; returns how many. floor: the score a
        // light must pass (1e-4, or -mrb-list-min); relative: lights after the fourth must give at least this
        // fraction of the first's score (-mrb-list-rel, 0 for all).
        static int Rank(List<Candidate> list, ref Box box, int perSprite, float floor, float relative)
        {
            return Rank(list, ref box, perSprite, floor, relative, null);
        }

        // reach: if given, gets every light of the list that scores over the floor, in the list's order.
        static int Rank(List<Candidate> list, ref Box box, int perSprite, float floor, float relative, List<Candidate> reach)
        {
            int found = 0;
            if (reach != null) reach.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                float score = Score(list[i], ref box);
                if (score <= floor) continue;
                if (reach != null) reach.Add(list[i]);
                // insertion into the best perSprite, highest first
                int at = found < perSprite ? found++ : perSprite;
                if (at == perSprite && score <= scores[perSprite - 1]) continue;
                if (at == perSprite) at = perSprite - 1;
                while (at > 0 && scores[at - 1] < score)
                {
                    scores[at] = scores[at - 1];
                    best[at] = best[at - 1];
                    at--;
                }
                scores[at] = score;
                best[at] = i;
            }
            if (relative > 0f)
                while (found > 4 && scores[found - 1] < relative * scores[0]) found--;
            return found;
        }

        public static void Tick(List<Light> lights, HashSet<Shader> litShaders, int perSprite, float tileSize, bool lazy, float floor,
            float relative, float valuesHz)
        {
            Ids();
            watch.Reset();
            watch.Start();
            float now = Time.realtimeSinceStartup;
            if (floor != lastFloor || relative != lastRelative || perSprite != lastPerSprite)
            {
                // What decides a ranking changed (-mrb-list-min, -mrb-list-rel, list/list8): lazy keeps a list until a
                // light that reaches the sprite changes, and its reach lists were made under the old floor, so every
                // sprite is ranked from scratch and written whole.
                lastFloor = floor;
                lastRelative = relative;
                lastPerSprite = perSprite;
                foreach (Target target in targets)
                {
                    target.count = -1;
                    target.written = null;
                }
            }
            int wanted = (lazy ? 1 : 0) + (Skip ? 2 : 0);
            float floorWanted = Skip ? 0f : -60000f;
            if (floorWanted != reachFloor)
            {
                if (reachFloorId == 0) reachFloorId = Shader.PropertyToID("_MrbReachFloor");
                reachFloor = floorWanted;
                Shader.SetGlobalFloat(reachFloorId, reachFloor);
            }
            if (mode != wanted)
            {
                // Another update mode or layout wrote the lists: every sprite is written whole again.
                mode = wanted;
                foreach (Target target in targets)
                {
                    target.count = -1;
                    target.written = null;
                }
                records.Clear();
                pendingValues.Clear();
                directionalState.Clear();
            }
            if (tileSize != lastTileSize)
            {
                // -mrb-light-tiles changed (live): every sprite untiled and found again, so the new size applies to all.
                lastTileSize = tileSize;
                if (targets.Count > 0)
                {
                    Clear();
                    targets.Clear();
                    byId.Clear();
                    nextRefresh = 0f;
                }
                collected = false;
            }
            if (releaseOff) ReleaseOff();
            int frame = Time.frameCount;
            // A frame without a Tick (another lighting mode, a scene change) or another way of finding: collect again.
            if (frame - lastTickFrame > 1 || Find != lastFind) collected = false;
            lastTickFrame = frame;
            lastFind = Find;
            bool tilesAround = !lazy || tileSize > 0f || PerfSpriteTiles.Any;
            if (Find != FindScan)
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                if (!feed.Continuous || feed.Overflowed()) collected = false;
                if (levelEpoch != PerfFind.LevelEpoch)
                {
                    // a level start since the last Tick; the first Tick of a scene only takes the count
                    collected = false;
                    started = levelEpoch != -2;
                }
                levelEpoch = PerfFind.LevelEpoch;
                feed.Want();
                if (!collected)
                {
                    // A collect that throws is tried again a second later, not every frame (docs/perf.md, "Empty
                    // registries after a level change": it threw every frame in 7-3 and 8-1).
                    if (now >= collectRetryAt)
                    {
                        feed.Take();  // Collect sees them
                        try
                        {
                            Collect(litShaders, tileSize, tilesAround);
                            collected = true;
                        }
                        catch (System.Exception exception)
                        {
                            collectRetryAt = now + 1f;
                            if (collectFailures++ < 5) Debug.Log("MRB_LIGHTS list collect failed, again in 1 s: " + exception);
                        }
                    }
                }
                else
                {
                    Spawned(litShaders, tileSize, tilesAround);
                    CheckSome(litShaders, tileSize, tilesAround);
                }
                double spent = Ms(start);
                hooksMs += spent;
                if (spent > hooksMaxMs) hooksMaxMs = spent;
            }
            if (now >= nextRefresh)
            {
                nextRefresh = now + Refresh;
                part.Reset();
                part.Start();
                if (Find == FindScan) RefreshTargets(litShaders, tileSize, lazy);
                else if (Find == FindCheck) CheckScan(litShaders, tileSize, tilesAround);
                PruneRecords();
                part.Stop();
                refreshMaxMs = System.Math.Max(refreshMaxMs, part.Elapsed.TotalMilliseconds);
                int lightCount = lazy ? live.Count : candidates.Count;
                if (!reported && targets.Count > 0 && lightCount > 0)
                {
                    reported = true;
                    int tiles = 0;
                    foreach (Target t in targets)
                        if (PerfSpriteTiles.IsTile(t.renderer)) tiles++;
                    Debug.Log("MRB_LIGHTS list engaged: " + perSprite + " lights per sprite, " + targets.Count + " sprites (" + tiles +
                              " of them tiles), " + lightCount + " point and spot lights, tiles " + tileSize + ", update " + (lazy ? "lazy" : "game"));
                }
            }
            if (tileSize > 0f) PerfSpriteTiles.Sync();
            part.Reset();
            part.Start();
            bool lazyValues = Verify || valuesHz <= 0f || now >= nextValues;
            if (lazy) PrepareLazy(lights, lazyValues);
            else PrepareLights(lights);
            part.Stop();
            prepareMs += part.Elapsed.TotalMilliseconds;
            if (lazy)
            {
                UpdateLazy(now, perSprite, floor, relative, valuesHz, lazyValues);
                for (int i = 0; i < changedLightTransforms.Count; i++)
                {
                    Transform t = changedLightTransforms[i];
                    if (t != null) t.hasChanged = false;
                }
                changedLightTransforms.Clear();
            }
            else UpdateGame(now, perSprite, floor, relative);
            watch.Stop();
            frames++;
            double ms = watch.Elapsed.TotalMilliseconds;
            totalMs += ms;
            if (ms > maxMs) maxMs = ms;
            if (now >= nextStats)
            {
                if (nextStats > 0f && frames > 0)
                {
                    float seconds = 10f + (now - nextStats);
                    Debug.Log("MRB_LIGHTS list stats: " + targets.Count + " sprites, " + (lazy ? live.Count : candidates.Count) + " lights, ranked " +
                              (ranked / seconds).ToString("F0") + "/s, written " + (written / seconds).ToString("F0") + "/s, last frame " +
                              ms.ToString("F2") + " ms, mean " + (totalMs / frames).ToString("F2") + " ms, max " + maxMs.ToString("F2") +
                              " ms, lights " + (prepareMs / frames).ToString("F2") + " ms, refresh max " + refreshMaxMs.ToString("F2") + " (find " + findMs.ToString("F2") + ") ms, rank " + (rankMs / frames).ToString("F2") +
                              " ms, write " + (writeMs / frames).ToString("F2") +
                              " ms, moved " + ((float)movedSum / frames).ToString("F1") + "/frame, values " + (valuesSum / seconds).ToString("F0") +
                              "/s, update " + (lazy ? (Incremental ? "lazy" : "lazy-full") : "game") + (lazy ? ", incremental " + (incrementalCount / seconds).ToString("F0") + "/s" : "") + ", per sprite " + perSprite +
                              (Verify && lazy ? ", verify " + verifyChecked + " checked, lights differ " + verifyLights + ", values differ " + verifyValues : "") +
                              ", find " + (Find == FindScan ? "scan" : (Find == FindCheck ? "check" : "hooks") + " (registry " + pending.Count + " + " + targets.Count +
                              ", spawned " + (spawnedObjects / seconds).ToString("F1") + "/s, checked " + (sliceChecks / seconds).ToString("F0") + "/s, " +
                              (hooksMs / frames).ToString("F3") + " ms/frame, max " + hooksMaxMs.ToString("F2") + " ms, collects " + collects + ", collect max " +
                              collectMaxMs.ToString("F1") + " ms" + (Find == FindCheck ? ", missed " + missedCount + " (" + missedLoading + " while loading), late " + lateCount : "") + ")"));
                }
                nextStats = now + 10f;
                ranked = written = frames = 0;
                totalMs = maxMs = prepareMs = refreshMaxMs = findMs = rankMs = writeMs = 0.0;
                hooksMs = hooksMaxMs = collectMaxMs = 0.0;
                spawnedObjects = sliceChecks = collects = 0;
                movedSum = valuesSum = incrementalCount = 0;
                verifyChecked = verifyLights = verifyValues = 0;
            }
        }

        static void UpdateGame(float now, int perSprite, float floor, float relative)
        {
            bool rankAll = now >= nextRank;
            if (rankAll) nextRank = now + 0.25f;
            bool values = now >= nextValues;
            if (values) nextValues = now + 1f / 15f;
            foreach (Target target in targets)
            {
                SpriteRenderer renderer = target.renderer;
                if (renderer == null || !renderer.isVisible) continue;
                Bounds bounds = renderer.bounds;
                int layer = renderer.gameObject.layer;
                Box box = new Box(bounds, layer);
                bool moved = target.count < 0 || target.bounds != bounds || target.geometry != geometryState;
                if (moved || rankAll)
                {
                    int found = Rank(candidates, ref box, Capped(target, perSprite), floor, relative);
                    ranked++;
                    target.bounds = bounds;
                    target.geometry = geometryState;
                    if (moved || !Same(target, found, values))
                        WriteRanked(target, found, layer, false, perSprite);
                }
                else if (values && Changed(target))
                {
                    // the same lights, new colours or ranges
                    int found = 0;
                    bool missing = false;
                    for (int j = 0; j < target.count; j++)
                    {
                        int index;
                        if (!candidateById.TryGetValue(target.chosen[j], out index)) missing = true;
                        else best[found++] = index;
                    }
                    if (missing) found = Rank(candidates, ref box, Capped(target, perSprite), floor, relative);
                    WriteRanked(target, found, layer, false, perSprite);
                }
            }
        }

        static bool Chosen(Target target, Candidate c)
        {
            for (int j = 0; j < target.count; j++)
                if (target.picked[j] == c) return true;
            return false;
        }

        static bool BoundsChanged(Bounds a, Bounds b)
        {
            Vector3 dc = a.center - b.center;
            if (dc.x * dc.x + dc.y * dc.y + dc.z * dc.z > 0.0064f) return true;  // > 0.08 u movement
            Vector3 de = a.extents - b.extents;
            return de.x * de.x + de.y * de.y + de.z * de.z > 0.0225f;  // > 0.15 u animation frame resize
        }

        static void UpdateLazy(float now, int perSprite, float floor, float relative, float valuesHz, bool values)
        {
            sliceFrame++;
            if (values && valuesHz > 0f) nextValues = now + 1f / valuesHz;
            movedSum += moved.Count;
            if (values) valuesSum += pendingValues.Count;
            for (int i = 0; i < targets.Count; i++)
            {
                Target target = targets[i];
                SpriteRenderer renderer = target.renderer;
                if (renderer == null) continue;
                bool turn = Slice <= 1 || (sliceFrame + i) % Slice == 0;
                // On off-slice frames, stationary already-visible sprites skip isVisible/bounds/layer native calls
                // and only check moved/changed lights against their cached box.
                if (!turn && !Verify && target.count >= 0 && target.visible && !setChanged && !directionalsChanged && !target.transform.hasChanged)
                {
                    if (target.stale) continue;
                    bool hit = false;
                    for (int m = 0; !hit && m < moved.Count; m++)
                    {
                        Candidate c = moved[m];
                        if (Chosen(target, c) || Score(c, ref target.cachedBox) > floor) hit = true;
                    }
                    for (int m = 0; values && !hit && m < pendingValues.Count; m++)
                    {
                        Candidate c = pendingValues[m];
                        if (Chosen(target, c) || Score(c, ref target.cachedBox) > floor) hit = true;
                    }
                    if (hit) target.stale = true;
                    continue;
                }
                if (!renderer.isVisible)
                {
                    target.visible = false;
                    continue;
                }
                target.transform.hasChanged = false;
                Bounds bounds = renderer.bounds;
                int layer = target.gameObject.layer;
                bool full = target.count < 0 || !target.visible || setChanged || layer != target.layer || BoundsChanged(target.bounds, bounds);
                bool rank = full;
                target.visible = true;
                // -mrb-list-slice: off its turn, a sprite already stale needs no checks; on its turn a stale one is ranked
                // over every light.
                if (!full && !turn && target.stale) continue;
                if (!full && turn && target.stale)
                {
                    full = true;
                    rank = true;
                }
                Box box = new Box(bounds, layer);
                target.cachedBox = box;
                for (int m = 0; !rank && m < moved.Count; m++)
                {
                    Candidate c = moved[m];
                    if (Chosen(target, c) || Score(c, ref box) > floor) rank = true;
                }
                // A light whose colour, intensity or range changed: one of the target's lights (it may now rank lower,
                // or under the floor), or one that reaches it now.
                for (int m = 0; values && !rank && m < pendingValues.Count; m++)
                {
                    Candidate c = pendingValues[m];
                    if (Chosen(target, c) || Score(c, ref box) > floor) rank = true;
                }
                if (rank && !full && !turn)
                {
                    target.stale = true;
                    continue;
                }
                if (rank) target.stale = false;
                int found;
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                if (rank && (full || !Incremental))
                {
                    found = Rank(live, ref box, Capped(target, perSprite), floor, relative, target.reach);
                    ranked++;
                    target.bounds = bounds;
                    target.layer = layer;
                    for (int j = 0; j < found; j++) picks[j] = live[best[j]];
                }
                else if (rank)
                {
                    // The lights that reached it at its last ranking, and those that changed since, in live's order.
                    unionStamp++;
                    union.Clear();
                    for (int m = 0; m < target.reach.Count; m++) Mark(target.reach[m]);
                    for (int m = 0; m < moved.Count; m++) Mark(moved[m]);
                    for (int m = 0; m < pendingValues.Count; m++) Mark(pendingValues[m]);
                    for (int a = 1; a < union.Count; a++)
                    {
                        Candidate c = union[a];
                        int at = a;
                        while (at > 0 && union[at - 1].index > c.index)
                        {
                            union[at] = union[at - 1];
                            at--;
                        }
                        union[at] = c;
                    }
                    found = Rank(union, ref box, Capped(target, perSprite), floor, relative, target.reach);
                    ranked++;
                    incrementalCount++;
                    target.bounds = bounds;
                    target.layer = layer;
                    for (int j = 0; j < found; j++) picks[j] = union[best[j]];
                }
                else if (directionalsChanged)
                {
                    found = target.count;
                    for (int j = 0; j < found; j++) picks[j] = target.picked[j];
                }
                else continue;
                long middle = System.Diagnostics.Stopwatch.GetTimestamp();
                rankMs += (middle - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                Write(target, picks, found, layer, true, perSprite);
                writeMs += Ms(middle);
            }
            if (values)
            {
                for (int m = 0; m < pendingValues.Count; m++) pendingValues[m].pending = false;
                pendingValues.Clear();
            }
            if (Verify) VerifyLazy(perSprite, floor, relative);
        }

        // Lazy: the records of lights not seen for 600 frames (destroyed or long off) go.
        static void PruneRecords()
        {
            if (records.Count <= live.Count) return;
            List<int> gone = null;
            foreach (KeyValuePair<int, Candidate> pair in records)
                if (pair.Value.seen < tick - 600) (gone = gone ?? new List<int>()).Add(pair.Key);
            if (gone != null)
                foreach (int id in gone) records.Remove(id);
        }

        static void Mark(Candidate c)
        {
            if (c.mark == unionStamp) return;
            c.mark = unionStamp;
            union.Add(c);
        }

        static void VerifyLazy(int perSprite, float floor, float relative)
        {
            for (int i = 0; i < targets.Count; i++)
            {
                Target target = targets[i];
                if (target.renderer == null || !target.visible || target.written == null) continue;
                int layer = target.gameObject.layer;
                Box box = new Box(target.renderer.bounds, layer);
                int found = Rank(live, ref box, Capped(target, perSprite), floor, relative);
                verifyChecked++;
                bool same = found == target.count;
                for (int j = 0; same && j < found; j++) same = live[best[j]] == target.picked[j];
                if (!same)
                {
                    verifyLights++;
                    continue;
                }
                for (int j = 0; j < found; j++) picks[j] = live[best[j]];
                Lanes(target, picks, found, layer, true, perSprite);
                bool twoGroups = perSprite > 4;
                for (int k = 0; k < Values; k++)
                {
                    if (!twoGroups && k >= 48 && k < 96) continue;
                    if (vals[k] != target.written[k])
                    {
                        verifyValues++;
                        break;
                    }
                }
            }
        }

        // Whether a fresh ranking picked the target's lights again, none of them changed (when values are due).
        static bool Same(Target target, int found, bool values)
        {
            if (found != target.count) return false;
            for (int j = 0; j < found; j++)
            {
                Candidate c = candidates[best[j]];
                if (c.id != target.chosen[j] || (values && c.changed)) return false;
            }
            return true;
        }

        static bool Changed(Target target)
        {
            for (int j = 0; j < target.count; j++)
            {
                int index;
                if (!candidateById.TryGetValue(target.chosen[j], out index) || candidates[index].changed) return true;
            }
            return false;
        }

        static void WriteRanked(Target target, int found, int layer, bool diff, int perSprite)
        {
            for (int j = 0; j < found; j++) picks[j] = candidates[best[j]];
            Write(target, picks, found, layer, diff, perSprite);
        }

        // The target's list: the lights in picked[0..found), the directional lights for its layer, its origin. diff:
        // set only the values that differ from the last write (none: no write).
        static void Write(Target target, Candidate[] picked, int found, int layer, bool diff, int perSprite)
        {
            bool twoGroups = perSprite > 4;
            Lanes(target, picked, found, layer, diff, perSprite);
            float[] last = diff ? target.written : null;
            bool any = last == null;
            if (!any)
                for (int i = 0; i < Values; i++)
                {
                    if (!twoGroups && i == 48) { i = 95; continue; }
                    if (vals[i] != last[i])
                    {
                        any = true;
                        break;
                    }
                }
            if (diff)
            {
                target.count = found;
                for (int j = 0; j < found; j++)
                {
                    target.picked[j] = picked[j];
                    target.chosen[j] = picked[j].id;
                }
                if (!any) return;
            }
            written++;
            MaterialPropertyBlock block = target.block;
            target.renderer.GetPropertyBlock(block);
            // Only the changed values are set: if something else cleared the renderer's block (no _MrbListed), all of it.
            if (last != null && block.GetFloat(ids[29]) != 1f) last = null;
            for (int i = 0; i < Vectors; i++)
            {
                if (!twoGroups && i >= 12 && i < 24) continue;
                int v = i * 4;
                if (last != null && vals[v] == last[v] && vals[v + 1] == last[v + 1] && vals[v + 2] == last[v + 2] && vals[v + 3] == last[v + 3])
                    continue;
                if (i == 24 || i == 29) block.SetFloat(ids[i], vals[v]);
                else block.SetVector(ids[i], new Vector4(vals[v], vals[v + 1], vals[v + 2], vals[v + 3]));
            }
            target.renderer.SetPropertyBlock(block);
            if (diff)
            {
                if (target.written == null) target.written = new float[Values];
                System.Array.Copy(vals, target.written, Values);
            }
            else
            {
                for (int j = 0; j < found; j++) target.chosen[j] = picked[j].id;
                target.count = found;
            }
        }

        // The list's values into vals[] (ids' order, 4 floats each): 0-23 the two groups of 12 lanes, 24 the count,
        // 25-28 the directional lights, 29 listed, 30 the origin, 31 which groups hold a spot. Floats rather than
        // Vector4s: IL2CPP calls the Vector4 indexer as a method. lazy: the lazy records' directional lights.
        static void Lanes(Target target, Candidate[] picked, int found, int layer, bool lazy, int perSprite)
        {
            // Empty lanes: cone offset 1, the rest 0 (with -mrb-list-skip, 200 units away along x with 25 / range^2 = 1,
            // so they reach nothing and a group can be skipped).
            float emptyX = Skip ? 200f : 0f, emptyK = Skip ? 1f : 0f;
            int groups = perSprite > 4 ? 2 : 1;
            for (int g = 0; g < groups; g++)
            {
                int b = g * 48;
                for (int k = 0; k < 48; k++) vals[b + k] = 0f;
                for (int lane = 0; lane < 4; lane++)
                {
                    vals[b + 0 * 4 + lane] = emptyX;
                    vals[b + 7 * 4 + lane] = 1f;
                    vals[b + 8 * 4 + lane] = emptyK;
                }
            }
            Vector3 pos = lazy ? target.transform.position : target.renderer.transform.position;
            Vector3 origin;
            if (lazy && target.hasOrigin)
            {
                Vector3 d = pos - target.origin;
                if (d.x * d.x + d.y * d.y + d.z * d.z <= 4.0f) origin = target.origin;
                else origin = target.origin = pos;
            }
            else
            {
                origin = pos;
                if (lazy) { target.origin = pos; target.hasOrigin = true; }
            }
            for (int j = 0; j < found; j++) order[j] = j;
            if (Skip && found > 1)
            {
                // Spots first (a group of point lights skips the cone), then by place: along x or y, whichever the
                // lights spread over more; the first four in the first group.
                float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
                for (int j = 0; j < found; j++)
                {
                    Vector3 position = picked[j].position;
                    if (position.x < minX) minX = position.x;
                    if (position.x > maxX) maxX = position.x;
                    if (position.y < minY) minY = position.y;
                    if (position.y > maxY) maxY = position.y;
                }
                bool alongX = maxX - minX >= maxY - minY;
                for (int j = 0; j < found; j++) keys[j] = alongX ? picked[j].position.x : picked[j].position.y;
                for (int j = 1; j < found; j++)
                {
                    int index = order[j];
                    int at = j;
                    while (at > 0 && Before(picked[index], keys[index], picked[order[at - 1]], keys[order[at - 1]]))
                    {
                        order[at] = order[at - 1];
                        at--;
                    }
                    order[at] = index;
                }
            }
            bool spot0 = !Skip, spot1 = !Skip;
            for (int j = 0; j < found; j++)
            {
                Candidate c = picked[order[j]];
                int g = j / 4, lane = j % 4, b = g * 48 + lane;
                if (c.spot)
                {
                    if (g == 0) spot0 = true;
                    else spot1 = true;
                }
                vals[b + 0] = c.position.x - origin.x;
                vals[b + 4] = c.position.y - origin.y;
                vals[b + 8] = c.position.z - origin.z;
                vals[b + 12] = c.axis.x;
                vals[b + 16] = c.axis.y;
                vals[b + 20] = c.axis.z;
                vals[b + 24] = c.coneScale;
                vals[b + 28] = c.coneOffset;
                vals[b + 32] = c.k25;
                vals[b + 36] = c.colour.r;
                vals[b + 40] = c.colour.g;
                vals[b + 44] = c.colour.b;
            }
            // the two brightest directional lights that light this layer
            Candidate first = null, second = null;
            List<Candidate> dirs = lazy ? liveDirectionals : directionals;
            for (int d = 0; d < dirs.Count; d++)
            {
                Candidate dir = dirs[d];
                if ((dir.mask & (1 << layer)) == 0) continue;
                if (first == null || dir.luminance > first.luminance)
                {
                    second = first;
                    first = dir;
                }
                else if (second == null || dir.luminance > second.luminance)
                    second = dir;
            }
            for (int k = 96; k < Values; k++) vals[k] = 0f;
            vals[96] = found;
            if (first != null) Put(100, first);
            if (second != null) Put(108, second);
            vals[116] = 1f;
            vals[120] = origin.x;
            vals[121] = origin.y;
            vals[122] = origin.z;
            vals[124] = spot0 ? 1f : 0f;
            vals[125] = spot1 ? 1f : 0f;
        }

        // A directional light: its axis at at, its colour at at + 4.
        static void Put(int at, Candidate dir)
        {
            vals[at] = dir.axis.x;
            vals[at + 1] = dir.axis.y;
            vals[at + 2] = dir.axis.z;
            vals[at + 4] = dir.colour.r;
            vals[at + 5] = dir.colour.g;
            vals[at + 6] = dir.colour.b;
            vals[at + 7] = dir.colour.a;
        }

        // The layout's order: spots before point lights, then by place.
        static bool Before(Candidate a, float keyA, Candidate b, float keyB)
        {
            if (a.spot != b.spot) return a.spot;
            return keyA < keyB;
        }

        // Back to no list: the property blocks go.
        // -mrb-list-cap <name=n,...>: sprites whose name contains name get at most n lights (list8 then evaluates one
        // group of 4 per pixel for them: MrbLit.cginc skips the second group when the count is 4 or less).
        // -mrb-list-off <name,...>: sprites whose name contains one of these get no list (lit per vertex by Unity's 8
        // lights, MrbLit.cginc's fallback). For large, evenly lit sprites in rooms of many lights (7-3's wall over the
        // bear doors). Empty by default.
        static string capText = "", offText = "";
        static readonly List<KeyValuePair<string, int>> caps = new List<KeyValuePair<string, int>>();
        static readonly List<string> offs = new List<string>();

        public static void SetCaps(string cap, string off)
        {
            cap = cap ?? "";
            off = off ?? "";
            if (cap == capText && off == offText) return;
            capText = cap;
            offText = off;
            caps.Clear();
            foreach (string entry in cap.Split(',', '+'))
            {
                int eq = entry.IndexOf('='), n;
                if (eq > 0 && int.TryParse(entry.Substring(eq + 1), out n)) caps.Add(new KeyValuePair<string, int>(entry.Substring(0, eq), n));
            }
            offs.Clear();
            foreach (string entry in off.Split(',', '+'))
                if (entry.Length > 0) offs.Add(entry);
            foreach (Target target in targets)
            {
                if (target.renderer == null) continue;
                target.cap = CapFor(target.renderer.name);
                target.count = -1;  // ranked and written again
                target.written = null;
            }
            releaseOff = true;
        }

        static int CapFor(string name)
        {
            foreach (KeyValuePair<string, int> c in caps)
                if (name.IndexOf(c.Key, System.StringComparison.Ordinal) >= 0) return c.Value;
            return 8;
        }

        static int Capped(Target target, int perSprite)
        {
            return target.cap < perSprite ? target.cap : perSprite;
        }

        static bool Off(SpriteRenderer r)
        {
            if (offs.Count == 0) return false;
            string name = r.name;
            foreach (string o in offs)
                if (name.IndexOf(o, System.StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        // -mrb-list-off changed: the sprites it names lose their lists, and every sprite is collected again.
        static bool releaseOff;

        static void ReleaseOff()
        {
            releaseOff = false;
            collected = false;
            for (int i = targets.Count - 1; i >= 0; i--)
            {
                Target target = targets[i];
                if (target.renderer == null || !Off(target.renderer)) continue;
                if (target.count >= 0 || target.written != null)
                {
                    MaterialPropertyBlock block = target.block;
                    target.renderer.GetPropertyBlock(block);
                    block.SetFloat(ids[24], 0f);
                    block.SetFloat(ids[29], 0f);
                    target.renderer.SetPropertyBlock(block);
                }
                byId.Remove(target.id);
                targets.RemoveAt(i);
            }
        }

        public static void Clear()
        {
            foreach (Target target in targets)
            {
                if (target.renderer == null || target.count < 0) continue;
                MaterialPropertyBlock block = target.block;
                target.renderer.GetPropertyBlock(block);
                block.SetFloat(ids[24], 0f);
                block.SetFloat(ids[29], 0f);
                target.renderer.SetPropertyBlock(block);
                target.count = -1;
                target.written = null;
            }
            // The tiled sprites draw themselves again; their tiles go.
            PerfSpriteTiles.Clear();
            targets.RemoveAll(t => t.renderer == null || PerfSpriteTiles.IsTile(t.renderer));
            byId.Clear();
            foreach (Target target in targets) byId[target.renderer.GetInstanceID()] = target;
        }
    }
}
