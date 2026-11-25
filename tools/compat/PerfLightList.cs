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
// when needed:
// - positions are in world space relative to an origin written with the list (the sprite's position then), so a
//   moving camera changes nothing;
// - a sprite is ranked again when it moved (its bounds changed), when a light moved, turned or came and went, and
//   every 0.25 s otherwise (for intensities and ranges that change: Level 2-2's fires flicker every frame);
// - between rankings, a sprite whose chosen lights changed colour, intensity or range gets their new values, at
//   most 15 times a second; a ranking that picks the same lights writes nothing unless those changed.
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
        }

        class Target
        {
            public SpriteRenderer renderer;
            public MaterialPropertyBlock block;
            public int count = -1;  // lights written; -1 before the first write
            public int[] chosen = new int[8];  // their light instance ids
            public Bounds bounds;  // when last ranked
            public float geometry;  // geometryState then
        }

        static readonly List<Candidate> candidates = new List<Candidate>();
        static readonly List<Candidate> directionals = new List<Candidate>();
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
        static readonly Vector4[] lanes = new Vector4[24];
        static int ranked, written, frames;
        static readonly System.Diagnostics.Stopwatch watch = new System.Diagnostics.Stopwatch();

        static readonly string[] Names = { "_MrbX", "_MrbY", "_MrbZ", "_MrbSX", "_MrbSY", "_MrbSZ", "_MrbCS", "_MrbCO", "_MrbK", "_MrbR", "_MrbG", "_MrbB" };

        static void Ids()
        {
            if (ids != null) return;
            ids = new int[31];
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
        }

        public static void SceneChanged()
        {
            reported = false;
            PerfSpriteTiles.SceneChanged();
            targets.Clear();
            byId.Clear();
            previousValues.Clear();
            nextRefresh = 0f;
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
            Target target = new Target { renderer = renderer, block = new MaterialPropertyBlock() };
            targets.Add(target);
            byId[renderer.GetInstanceID()] = target;
        }

        static void RefreshTargets(HashSet<Shader> litShaders, float tileSize)
        {
            foreach (SpriteRenderer renderer in Object.FindObjectsOfType<SpriteRenderer>())
            {
                if (renderer == null || byId.ContainsKey(renderer.GetInstanceID()) || PerfSpriteTiles.IsTile(renderer)) continue;
                Material material = renderer.sharedMaterial;
                if (material == null || !litShaders.Contains(material.shader)) continue;
                List<SpriteRenderer> tiles = null;
                try
                {
                    if (tileSize > 0f && renderer.enabled) tiles = PerfSpriteTiles.Tile(renderer, tileSize);
                }
                catch (System.Exception exception)
                {
                    // One sprite that can't be tiled mustn't stop the rest: it gets its list untiled.
                    Debug.LogWarning("MRB_LIGHTS tiling " + renderer.name + ": " + exception.Message);
                }
                if (tiles != null)
                    foreach (SpriteRenderer tile in tiles) Add(tile);
                else
                    Add(renderer);
            }
            targets.RemoveAll(t => t.renderer == null);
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

        // What a light gives a sprite at its best point: distance curve at the bounds' nearest point, times the
        // cone at the better of that point, the centre, and where the spot's axis meets the sprite's plane.
        static float Score(Candidate c, Bounds bounds, int layer)
        {
            if ((c.mask & (1 << layer)) == 0) return 0f;
            Vector3 min = bounds.min, max = bounds.max;
            Vector3 q = new Vector3(Mathf.Clamp(c.position.x, min.x, max.x), Mathf.Clamp(c.position.y, min.y, max.y),
                Mathf.Clamp(c.position.z, min.z, max.z));
            float d2 = (q - c.position).sqrMagnitude;
            if (d2 >= c.rangeSq) return 0f;
            float k = d2 * c.k25;
            float distance = Mathf.Clamp01(2.7777778f - k * 0.11111111f) / (1f + k);
            float cone = 1f;
            if (c.spot)
            {
                float best = Cos(c, q);
                best = Mathf.Max(best, Cos(c, bounds.center));
                if (c.forward.z * (bounds.center.z - c.position.z) > 0f)
                {
                    float along = (bounds.center.z - c.position.z) / c.forward.z;
                    Vector3 hit = c.position + c.forward * along;
                    if (hit.x >= min.x && hit.x <= max.x && hit.y >= min.y && hit.y <= max.y) best = 1f;
                }
                float t = Mathf.Clamp01(best * best * c.coneScale + c.coneOffset);
                if (best <= 0f) t = 0f;
                cone = t * t * (3f - 2f * t);
            }
            return c.luminance * distance * cone;
        }

        static float Cos(Candidate c, Vector3 point)
        {
            Vector3 to = point - c.position;
            float length = to.magnitude;
            return length > 1e-4f ? Vector3.Dot(c.forward, to) / length : 1f;
        }

        // The best perSprite lights for the target into best[]; returns how many.
        static int Rank(Bounds bounds, int layer, int perSprite)
        {
            int found = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                float score = Score(candidates[i], bounds, layer);
                if (score <= 1e-4f) continue;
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
            return found;
        }

        public static void Tick(List<Light> lights, HashSet<Shader> litShaders, int perSprite, float tileSize)
        {
            Ids();
            watch.Reset();
            watch.Start();
            float now = Time.realtimeSinceStartup;
            if (now >= nextRefresh)
            {
                nextRefresh = now + 1f;
                RefreshTargets(litShaders, tileSize);
                if (!reported && targets.Count > 0 && candidates.Count > 0)
                {
                    reported = true;
                    int tiles = 0;
                    foreach (Target t in targets)
                        if (PerfSpriteTiles.IsTile(t.renderer)) tiles++;
                    Debug.Log("MRB_LIGHTS list engaged: " + perSprite + " lights per sprite, " + targets.Count + " sprites (" + tiles +
                              " of them tiles), " + candidates.Count + " point and spot lights, tiles " + tileSize);
                }
            }
            if (tileSize > 0f) PerfSpriteTiles.Sync();
            PrepareLights(lights);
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
                bool moved = target.count < 0 || target.bounds != bounds || target.geometry != geometryState;
                if (moved || rankAll)
                {
                    int found = Rank(bounds, layer, perSprite);
                    ranked++;
                    target.bounds = bounds;
                    target.geometry = geometryState;
                    if (moved || !Same(target, found, values))
                        Write(target, found, layer);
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
                    if (missing) found = Rank(bounds, layer, perSprite);
                    Write(target, found, layer);
                }
            }
            watch.Stop();
            frames++;
            if (now >= nextStats)
            {
                if (nextStats > 0f && frames > 0)
                {
                    float seconds = 10f + (now - nextStats);
                    Debug.Log("MRB_LIGHTS list stats: " + targets.Count + " sprites, " + candidates.Count + " lights, ranked " +
                              (ranked / seconds).ToString("F0") + "/s, written " + (written / seconds).ToString("F0") + "/s, last frame " +
                              watch.Elapsed.TotalMilliseconds.ToString("F2") + " ms");
                }
                nextStats = now + 10f;
                ranked = written = frames = 0;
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

        static void Write(Target target, int found, int layer)
        {
            written++;
            for (int g = 0; g < 2; g++)
            {
                for (int field = 0; field < 12; field++)
                    lanes[g * 12 + field] = field == 7 ? Vector4.one : Vector4.zero;  // cone offset 1, the rest 0
            }
            Vector3 origin = target.renderer.transform.position;
            for (int j = 0; j < found; j++)
            {
                Candidate c = candidates[best[j]];
                target.chosen[j] = c.id;
                Vector3 p = c.position - origin;
                int g = j / 4, lane = j % 4, b = g * 12;
                lanes[b + 0][lane] = p.x;
                lanes[b + 1][lane] = p.y;
                lanes[b + 2][lane] = p.z;
                lanes[b + 3][lane] = c.axis.x;
                lanes[b + 4][lane] = c.axis.y;
                lanes[b + 5][lane] = c.axis.z;
                lanes[b + 6][lane] = c.coneScale;
                lanes[b + 7][lane] = c.coneOffset;
                lanes[b + 8][lane] = c.k25;
                lanes[b + 9][lane] = c.colour.r;
                lanes[b + 10][lane] = c.colour.g;
                lanes[b + 11][lane] = c.colour.b;
            }
            MaterialPropertyBlock block = target.block;
            target.renderer.GetPropertyBlock(block);
            for (int i = 0; i < 24; i++)
                block.SetVector(ids[i], lanes[i]);
            block.SetFloat(ids[24], found);
            block.SetFloat(ids[29], 1f);
            block.SetVector(ids[30], origin);
            // the two brightest directional lights that light this layer
            Candidate first = null, second = null;
            foreach (Candidate dir in directionals)
            {
                if ((dir.mask & (1 << layer)) == 0) continue;
                if (first == null || dir.luminance > first.luminance)
                {
                    second = first;
                    first = dir;
                }
                else if (second == null || dir.luminance > second.luminance)
                    second = dir;
            }
            block.SetVector(ids[25], first != null ? (Vector4)first.axis : Vector4.zero);
            block.SetVector(ids[26], first != null ? (Vector4)first.colour : Vector4.zero);
            block.SetVector(ids[27], second != null ? (Vector4)second.axis : Vector4.zero);
            block.SetVector(ids[28], second != null ? (Vector4)second.colour : Vector4.zero);
            target.renderer.SetPropertyBlock(block);
            target.count = found;
        }

        // Back to no list: the property blocks go.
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
            }
            // The tiled sprites draw themselves again; their tiles go.
            PerfSpriteTiles.Clear();
            targets.RemoveAll(t => t.renderer == null || PerfSpriteTiles.IsTile(t.renderer));
            byId.Clear();
            foreach (Target target in targets) byId[target.renderer.GetInstanceID()] = target;
        }
    }
}
