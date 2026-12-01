using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

// Flicker hunting (docs/diag.md): what the dead enemies' sprites do frame by frame, and runs of consecutive frames
// as pictures.
//   -mrb-corpse-trace        every 0.5 s the dead bodies (Enemy objects the game tags DeadBody, and the Corpse
//                            objects of Level 7-3) are looked up; at the end of every frame each SpriteRenderer under
//                            them is compared with the frame before, and each change logs one line:
//                              MRB_CORPSE f=<frame> id=<renderer> <path> <field> <old> -> <new>
//                            for active, enabled, visible (isVisible: culled or not), sprite, colour, sorting layer and
//                            order, position (once 0.001 away from the position last logged), material, shader. A value
//                            that comes back within 3 frames is a flicker
//                            (MRB_CORPSE flicker ...). Every 1 s, for each visible dead body, the other visible
//                            renderers in its sorting layer and order whose bounds overlap it (equal sort keys: Unity's
//                            order between them is not fixed) log once a pair: MRB_CORPSE tie ...
//                            MRB_CORPSE stats every 5 s.
//   -mrb-corpse-pixels       the trace, and each frame the screen rectangle of every dead body that has been still
//                            (sprite, colour, position, and the camera) is read back (its middle, at most 96 x 64
//                            pixels): when the frame before differs from this one and the one before it, which agree
//                            (A-B-A), MRB_CORPSE pixel-flicker with what overlaps it, and the three pictures in the
//                            shots folder (px-f<frame>-<id>-a|b|c.png, the first 12, sampled every 3rd pixel).
//                            At most -mrb-corpse-pixels-max (2) read-backs a frame: more still corpses take turns.
//   -mrb-burst <s>           every s seconds, -mrb-burst-frames (10) consecutive frames read back at the end of the
//                            frame into textures kept in memory (15 MB for 10), then written one a frame as
//                            <shots dir>/b<time>-f<frame>.png. The read-back stalls each frame of the burst a little;
//                            the PNG writes after it stall about 0.3 s each.
namespace MrbCompat
{
    public static class DiagCorpses
    {
        struct State
        {
            public bool active, enabled, visible;
            public int sprite, layer, order, material, shader;
            public Color color;
            public Vector3 position;
        }

        class Tracked
        {
            public SpriteRenderer renderer;
            public string path;
            public State state;
            public bool seen;
            // the last frame each field changed, and the value it had before: a value back within 3 frames is a flicker
            public readonly int[] changedAt = new int[Fields.Length];
            public readonly string[] before = new string[Fields.Length];
            // the position last logged: a change is logged once it is 0.001 away (the printed precision), so a slow drift
            // logs a line per 0.001 and not one per frame
            public Vector3 logged;
            // the sorting layer whose name was last checked, and whether it is the shadows' (sortingLayerName makes a
            // string on each call)
            public int layerChecked = int.MinValue;
            public bool shadow;
            // -mrb-corpse-pixels: the samples of the sprite's screen rectangle of the last three frames read, in three
            // buffers made once (ring[newest] is the newest); frames 0 when that buffer holds nothing
            public readonly Color32[][] ring = new Color32[3][];
            public readonly int[] ringFrame = new int[3];
            public int newest, samples, rx, ry, rw, rh;
        }

        static readonly string[] Fields = { "active", "enabled", "visible", "sprite", "color", "layer", "order", "position", "material", "shader" };
        // The pixel check reads back at most MaxPerFrame corpses a frame (each read-back waits for the GPU): with more
        // still corpses in view, they take turns in groups of MaxPerFrame, Window frames each (an A-B-A needs three
        // frames in a row of one corpse). It samples every Stride-th pixel of each row and column of the rectangle with
        // GetPixel, into buffers made once per corpse: 5.3's GetPixels32 has no overload that fills an array, and a new
        // 24 KB array per read-back (about 100 a second on the console) was a 110 ms collection every 5.5 s.
        const int Window = 30, Stride = 3, MaxSamples = (96 / Stride) * (64 / Stride);
        static int maxPerFrame = 2, eligibleLast;
        static bool on, pixels;
        static int pixelChecks, pixelFlickers, pixelEffects, pixelSaved;
        static Texture2D grab;
        static readonly List<MonoBehaviour> behaviours = new List<MonoBehaviour>();
        static readonly HashSet<int> roots = new HashSet<int>();
        static Vector3 cameraBefore, cameraLast;
        static int cameraFrame = -1;
        // the camera's enabled image effects (OnRenderImage) this frame and the two before: a frame that differs is a
        // full-screen effect (a fatality's blur, a pulse), not a corpse drawn wrong
        static string fxBefore = "", fxLast = "", fxNow = "", fxRendered = "-";
        static readonly Dictionary<Type, bool> effectTypes = new Dictionary<Type, bool>();
        static readonly Dictionary<int, Tracked> tracked = new Dictionary<int, Tracked>();
        static readonly HashSet<long> ties = new HashSet<long>();
        static float nextFind, nextTies, nextStats;
        static int changes, flickers, frames;

        internal static void Install()
        {
            pixels = DiagFlags.Has("-mrb-corpse-pixels");
            on = DiagFlags.Has("-mrb-corpse-trace") || pixels;
            maxPerFrame = Mathf.Max(1, (int)DiagFlags.Number("-mrb-corpse-pixels-max", 2f));
            if (on) Debug.Log("MRB_CORPSE trace on" + (pixels ? ", pixels read back (at most " + maxPerFrame + " corpses a frame)" : ""));
            // The effects as the main camera renders with them (a script may turn one on and off within the frame).
            if (pixels) Camera.onPreCull += camera => { if (camera == Camera.main) fxRendered = Effects(camera); };
            DiagBurst.Install();
            DiagTies.Install();
        }

        internal static void EndOfFrame()
        {
            DiagBurst.EndOfFrame();
            DiagTies.EndOfFrame();
            if (!on) return;
            try
            {
                Trace();
            }
            catch (Exception exception)
            {
                on = false;
                Debug.LogError("MRB_CORPSE trace failed, off: " + exception);
            }
        }

        static void Trace()
        {
            float now = Time.realtimeSinceStartup;
            int frame = Time.frameCount;
            frames++;
            if (now >= nextFind)
            {
                nextFind = now + 0.5f;
                Find();
            }
            bool cameraStill = false;
            if (pixels)
            {
                Camera camera = Camera.main;
                Vector3 c = camera != null ? camera.transform.position : Vector3.zero;
                // still for this frame and the one before: the A-B-A test spans three frames
                cameraStill = cameraFrame == frame - 1 && c == cameraLast && cameraLast == cameraBefore;
                cameraBefore = cameraLast;
                cameraLast = c;
                cameraFrame = frame;
                fxBefore = fxLast;
                fxLast = fxNow;
                fxNow = fxRendered;
                fxRendered = "-";
            }
            List<int> gone = null;
            // this frame's group of still corpses to read back (see Window)
            int eligible = 0, group = frame / Window % Math.Max(1, (eligibleLast + maxPerFrame - 1) / maxPerFrame);
            foreach (KeyValuePair<int, Tracked> pair in tracked)
            {
                Tracked t = pair.Value;
                if (t.renderer == null)
                {
                    (gone = gone ?? new List<int>()).Add(pair.Key);
                    continue;
                }
                State s = Read(t.renderer);
                if (!t.seen)
                {
                    t.seen = true;
                    t.state = s;
                    t.logged = s.position;
                    Debug.Log("MRB_CORPSE f=" + frame + " id=" + pair.Key + " " + t.path + " tracked: " + Describe(s));
                    continue;
                }
                State p = t.state;
                if (s.active != p.active) Change(t, pair.Key, frame, 0, B(p.active), B(s.active));
                if (s.enabled != p.enabled) Change(t, pair.Key, frame, 1, B(p.enabled), B(s.enabled));
                if (s.visible != p.visible) Change(t, pair.Key, frame, 2, B(p.visible), B(s.visible) + View(t.renderer));
                if (s.sprite != p.sprite) Change(t, pair.Key, frame, 3, SpriteName(p.sprite), SpriteName(t.renderer.sprite));
                if (s.color != p.color) Change(t, pair.Key, frame, 4, C(p.color), C(s.color));
                if (s.layer != p.layer) Change(t, pair.Key, frame, 5, p.layer.ToString(), s.layer.ToString());
                if (s.order != p.order) Change(t, pair.Key, frame, 6, p.order.ToString(), s.order.ToString());
                if (Moved(t.logged, s.position))
                {
                    Change(t, pair.Key, frame, 7, V(t.logged), V(s.position));
                    t.logged = s.position;
                }
                if (s.material != p.material) Change(t, pair.Key, frame, 8, p.material.ToString(), s.material + " " + MaterialName(t.renderer));
                if (s.shader != p.shader) Change(t, pair.Key, frame, 9, p.shader.ToString(), s.shader + " " + ShaderName(t.renderer));
                bool still = s.visible && s.enabled && s.active && s.sprite == p.sprite && s.color == p.color && s.position == p.position;
                if (pixels && still && cameraStill)
                {
                    if (t.layerChecked != s.layer)
                    {
                        t.layerChecked = s.layer;
                        t.shadow = t.renderer.sortingLayerName == "Shadows";
                    }
                    if (!t.shadow && eligible++ / maxPerFrame == group) Pixels(t, pair.Key, frame);
                }
                t.state = s;
            }
            eligibleLast = eligible;
            if (gone != null)
                foreach (int id in gone) tracked.Remove(id);
            if (now >= nextTies)
            {
                nextTies = now + 1f;
                Ties(frame);
            }
            if (now >= nextStats)
            {
                if (nextStats > 0f)
                    Debug.Log("MRB_CORPSE stats t=" + DiagFlags.F(now, 1) + " scene=" + DiagHeartbeat.Name(DiagHeartbeat.Scene) + " tracked=" + tracked.Count +
                              " frames=" + frames + " changes=" + changes + " flickers=" + flickers + " ties=" + ties.Count +
                              (pixels ? " pixel_checks=" + pixelChecks + " pixel_flickers=" + pixelFlickers + " pixel_fx=" + pixelEffects : ""));
                nextStats = now + 5f;
                frames = changes = flickers = pixelChecks = pixelFlickers = pixelEffects = 0;
            }
        }

        // The sprite's screen rectangle (its middle, at most 96 x 64) read back from this frame and sampled (Stride).
        // The sprite, its colour and position and the camera have been still since the frame before; when the frame
        // before differs from both this one and the one before it (A-B-A), something drew it differently for one frame:
        // logged, and the three samples written (the first 12) as <shots>/px-f<frame>-<id>-<a|b|c>.png.
        static void Pixels(Tracked t, int id, int frame)
        {
            Camera camera = Camera.main;
            if (camera == null) return;
            Bounds b = t.renderer.bounds;
            Vector3 lo = camera.WorldToScreenPoint(b.min), hi = camera.WorldToScreenPoint(b.max);
            int x0 = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(lo.x, hi.x))), x1 = Mathf.Min(Screen.width, Mathf.FloorToInt(Mathf.Max(lo.x, hi.x)));
            int y0 = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(lo.y, hi.y))), y1 = Mathf.Min(Screen.height, Mathf.FloorToInt(Mathf.Max(lo.y, hi.y)));
            int w = Mathf.Min(96, x1 - x0), h = Mathf.Min(64, y1 - y0);
            if (w < 8 || h < 8) return;
            int rx = (x0 + x1 - w) / 2, ry = (y0 + y1 - h) / 2;
            if (rx != t.rx || ry != t.ry || w != t.rw || h != t.rh)
            {
                for (int i = 0; i < 3; i++) t.ringFrame[i] = 0;
                t.rx = rx;
                t.ry = ry;
                t.rw = w;
                t.rh = h;
            }
            if (grab == null) grab = new Texture2D(96, 64, TextureFormat.RGB24, false);
            grab.ReadPixels(new Rect(rx, ry, w, h), 0, 0, false);
            int sw = (w + Stride - 1) / Stride, sh = (h + Stride - 1) / Stride;
            t.samples = sw * sh;
            int slot = (t.newest + 1) % 3;
            Color32[] now = t.ring[slot] ?? (t.ring[slot] = new Color32[MaxSamples]);
            for (int y = 0, k = 0; y < sh; y++)
                for (int x = 0; x < sw; x++, k++)
                    now[k] = grab.GetPixel(x * Stride, y * Stride);
            pixelChecks++;
            Color32[] last = t.ring[t.newest], older = t.ring[(t.newest + 2) % 3];
            if (t.ringFrame[t.newest] == frame - 1 && t.ringFrame[(t.newest + 2) % 3] == frame - 2)
            {
                int n = t.samples;
                int ac = Difference(older, now, n), ab = Difference(older, last, n), bc = Difference(last, now, n);
                if (ac < 2 && ab >= 8 && bc >= 8 && (fxBefore != fxLast || fxLast != fxNow))
                {
                    pixelEffects++;
                    Debug.Log("MRB_CORPSE pixel-change f=" + (frame - 1) + " id=" + id + " with the camera's effects " + fxBefore + " / " + fxLast + " / " + fxNow);
                }
                else if (ac < 2 && ab >= 8 && bc >= 8)
                {
                    pixelFlickers++;
                    Debug.Log("MRB_CORPSE pixel-flicker f=" + (frame - 1) + " id=" + id + " " + t.path + " rect=" + rx + "," + ry + "," + w + "x" + h +
                              " changed=" + ab + "% (a-c " + ac + "%) mean " + Mean(older, n) + " -> " + Mean(last, n) + " -> " + Mean(now, n) + " order=" +
                              t.renderer.sortingOrder + " others=" + Overlapping(t.renderer));
                    if (pixelSaved < 12)
                    {
                        pixelSaved++;
                        string stem = DiagBurst.Folder() + "/px-f" + (frame - 1).ToString("D6") + "-" + id;
                        Save(stem + "-a.png", older, sw, sh);
                        Save(stem + "-b.png", last, sw, sh);
                        Save(stem + "-c.png", now, sw, sh);
                    }
                }
            }
            t.newest = slot;
            t.ringFrame[slot] = frame;
        }

        // The camera's enabled image effects (behaviours with OnRenderImage) by name, "none" or "-"; the same string
        // while the set doesn't change, so the per-frame call makes no garbage.
        static string Effects(Camera camera)
        {
            if (camera == null) return "-";
            camera.GetComponents(behaviours);
            int signature = 17;
            for (int i = 0; i < behaviours.Count; i++)
            {
                MonoBehaviour behaviour = behaviours[i];
                if (behaviour != null && behaviour.enabled && IsEffect(behaviour.GetType())) signature = signature * 31 + behaviour.GetType().GetHashCode();
            }
            if (signature == effectsSignature && effectsNames != null) return effectsNames;
            string names = "";
            for (int i = 0; i < behaviours.Count; i++)
            {
                MonoBehaviour behaviour = behaviours[i];
                if (behaviour != null && behaviour.enabled && IsEffect(behaviour.GetType())) names += behaviour.GetType().Name + "+";
            }
            effectsSignature = signature;
            return effectsNames = names.Length > 0 ? names : "none";
        }

        static int effectsSignature;
        static string effectsNames;

        static bool IsEffect(Type type)
        {
            bool effect;
            if (!effectTypes.TryGetValue(type, out effect))
                effectTypes[type] = effect = type.GetMethod("OnRenderImage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
                                                            System.Reflection.BindingFlags.NonPublic) != null;
            return effect;
        }

        // Percent of the first n samples whose colour differs by more than 24 in a channel.
        static int Difference(Color32[] a, Color32[] b, int n)
        {
            int d = 0;
            for (int i = 0; i < n; i++)
                if (Math.Abs(a[i].r - b[i].r) > 24 || Math.Abs(a[i].g - b[i].g) > 24 || Math.Abs(a[i].b - b[i].b) > 24) d++;
            return d * 100 / Math.Max(1, n);
        }

        static string Mean(Color32[] a, int n)
        {
            long sum = 0;
            for (int i = 0; i < n; i++) sum += a[i].r + a[i].g + a[i].b;
            return (sum / (3 * Math.Max(1, n))).ToString();
        }

        static void Save(string path, Color32[] samples, int w, int h)
        {
            var picture = new Texture2D(w, h, TextureFormat.RGB24, false);
            var pixels = new Color32[w * h];
            Array.Copy(samples, pixels, pixels.Length);
            picture.SetPixels32(pixels);
            picture.Apply(false);
            File.WriteAllBytes(path, ImageConversion.EncodeToPNG(picture));
            UnityEngine.Object.Destroy(picture);
        }

        // Whether a position is 0.001 or more away from another in any axis (what V prints).
        static bool Moved(Vector3 a, Vector3 b)
        {
            return Mathf.Abs(a.x - b.x) >= 0.001f || Mathf.Abs(a.y - b.y) >= 0.001f || Mathf.Abs(a.z - b.z) >= 0.001f;
        }

        // The other visible renderers over the sprite: name, sorting layer and order.
        static string Overlapping(Renderer r)
        {
            Bounds b = r.bounds;
            var names = new List<string>();
            foreach (Renderer other in UnityEngine.Object.FindObjectsOfType<Renderer>())
            {
                if (other == r || !other.isVisible || !other.enabled) continue;
                Bounds o = other.bounds;
                if (o.max.x < b.min.x || o.min.x > b.max.x || o.max.y < b.min.y || o.min.y > b.max.y) continue;
                names.Add(Path(other.transform).Replace(' ', '_') + "[" + other.sortingLayerName + ":" + other.sortingOrder + "]");
                if (names.Count >= 12) break;
            }
            return names.Count > 0 ? string.Join(",", names.ToArray()) : "-";
        }

        static void Find()
        {
            Add(SafeTagged("DeadBody"));
            Add(SafeTagged("Corpse"));
        }

        static GameObject[] SafeTagged(string tag)
        {
            try
            {
                return GameObject.FindGameObjectsWithTag(tag);
            }
            catch (UnityException)
            {
                return new GameObject[0];  // a tag the build doesn't define
            }
        }

        static void Add(GameObject[] objects)
        {
            foreach (GameObject o in objects)
            {
                if (o == null) continue;
                // The enemy's root holds the Body (tagged) and the ground box with the shadow.
                Transform root = o.transform.parent != null ? o.transform.parent : o.transform;
                if (!roots.Add(root.GetInstanceID())) continue;  // looked at already
                foreach (SpriteRenderer r in root.GetComponentsInChildren<SpriteRenderer>(true))
                {
                    int id = r.GetInstanceID();
                    if (tracked.ContainsKey(id)) continue;
                    tracked[id] = new Tracked { renderer = r, path = root.name.Replace(' ', '_') + "/" + r.name.Replace(' ', '_') };
                }
            }
        }

        static State Read(SpriteRenderer r)
        {
            Material m = r.sharedMaterial;
            Sprite sprite = r.sprite;
            return new State
            {
                active = r.gameObject.activeInHierarchy,
                enabled = r.enabled,
                visible = r.isVisible,
                sprite = sprite != null ? sprite.GetInstanceID() : 0,
                color = r.color,
                layer = r.sortingLayerID,
                order = r.sortingOrder,
                position = r.transform.position,
                material = m != null ? m.GetInstanceID() : 0,
                shader = m != null && m.shader != null ? m.shader.GetInstanceID() : 0,
            };
        }

        static void Change(Tracked t, int id, int frame, int field, string old, string now)
        {
            changes++;
            string value = now.Split(' ')[0];
            bool flicker = t.changedAt[field] > 0 && frame - t.changedAt[field] <= 3 && t.before[field] == value;
            if (flicker) flickers++;
            Debug.Log("MRB_CORPSE " + (flicker ? "flicker " : "") + "f=" + frame + " id=" + id + " " + t.path + " " + Fields[field] + " " + old + " -> " + now);
            t.changedAt[field] = frame;
            t.before[field] = old;
        }

        // Visible renderers sharing a dead body's sorting layer and order, overlapping it on screen.
        static void Ties(int frame)
        {
            List<Renderer> visible = null;
            foreach (KeyValuePair<int, Tracked> pair in tracked)
            {
                SpriteRenderer r = pair.Value.renderer;
                if (r == null || !r.isVisible || !r.enabled) continue;
                if (visible == null)
                {
                    visible = new List<Renderer>();
                    foreach (Renderer other in UnityEngine.Object.FindObjectsOfType<Renderer>())
                        if (other.isVisible && other.enabled) visible.Add(other);
                }
                Bounds b = r.bounds;
                foreach (Renderer other in visible)
                {
                    if (other == r || other.sortingLayerID != r.sortingLayerID || other.sortingOrder != r.sortingOrder) continue;
                    Bounds o = other.bounds;
                    if (o.max.x < b.min.x || o.min.x > b.max.x || o.max.y < b.min.y || o.min.y > b.max.y) continue;
                    int a = pair.Key, c = other.GetInstanceID();
                    long key = a < c ? ((long)a << 32) ^ (uint)c : ((long)c << 32) ^ (uint)a;
                    if (!ties.Add(key)) continue;
                    Debug.Log("MRB_CORPSE tie f=" + frame + " id=" + a + " " + pair.Value.path + " with " + c + " " + Path(other.transform) + " (" + other.GetType().Name +
                              ") layer=" + r.sortingLayerName + " order=" + r.sortingOrder + " z=" + DiagFlags.F(r.transform.position.z, 3) + "/" +
                              DiagFlags.F(other.transform.position.z, 3) + " centre_z=" + DiagFlags.F(b.center.z, 3) + "/" + DiagFlags.F(o.center.z, 3) +
                              " materials=" + MaterialName(r) + "/" + MaterialName(other));
                }
            }
        }

        // Where the renderer is against the main camera's view: " bounds=x0..x1,y0..y1 view=x0..x1,y0..y1 inside" when
        // its bounds lie wholly in the view (then culling it is wrong), "edge" when partly, "out" when not at all.
        static string View(Renderer r)
        {
            Camera camera = Camera.main;
            if (camera == null || !camera.orthographic) return " view=-";
            Vector3 p = camera.transform.position;
            float h = camera.orthographicSize, w = h * camera.aspect;
            Bounds b = r.bounds;
            float x0 = p.x - w, x1 = p.x + w, y0 = p.y - h, y1 = p.y + h;
            string where = b.min.x >= x0 && b.max.x <= x1 && b.min.y >= y0 && b.max.y <= y1 ? "inside" :
                           b.max.x < x0 || b.min.x > x1 || b.max.y < y0 || b.min.y > y1 ? "out" : "edge";
            return " bounds=" + DiagFlags.F(b.min.x, 2) + ".." + DiagFlags.F(b.max.x, 2) + "," + DiagFlags.F(b.min.y, 2) + ".." + DiagFlags.F(b.max.y, 2) +
                   " view=" + DiagFlags.F(x0, 2) + ".." + DiagFlags.F(x1, 2) + "," + DiagFlags.F(y0, 2) + ".." + DiagFlags.F(y1, 2) + " " + where;
        }

        static string Describe(State s)
        {
            return "active=" + B(s.active) + " enabled=" + B(s.enabled) + " visible=" + B(s.visible) + " color=" + C(s.color) + " layer=" + s.layer +
                   " order=" + s.order + " position=" + V(s.position) + " material=" + s.material + " shader=" + s.shader;
        }

        static string Path(Transform t)
        {
            return (t.parent != null ? t.parent.name + "/" : "") + t.name;
        }

        static string B(bool b)
        {
            return b ? "1" : "0";
        }

        static string C(Color c)
        {
            return DiagFlags.F(c.r, 2) + "," + DiagFlags.F(c.g, 2) + "," + DiagFlags.F(c.b, 2) + "," + DiagFlags.F(c.a, 2);
        }

        static string V(Vector3 v)
        {
            return DiagFlags.F(v.x, 3) + "," + DiagFlags.F(v.y, 3) + "," + DiagFlags.F(v.z, 3);
        }

        static string SpriteName(int id)
        {
            return "#" + id;
        }

        static string SpriteName(Sprite s)
        {
            return s != null ? s.name.Replace(' ', '_') + "#" + s.GetInstanceID() : "none";
        }

        static string MaterialName(Renderer r)
        {
            Material m = r.sharedMaterial;
            return m != null ? m.name.Replace(' ', '_') + "[" + (m.shader != null ? m.shader.name.Replace(' ', '_') : "-") + "]" : "none";
        }

        static string ShaderName(Renderer r)
        {
            Material m = r.sharedMaterial;
            return m != null && m.shader != null ? m.shader.name.Replace(' ', '_') : "none";
        }
    }

    // -mrb-tie-test: whether sprites with equal sort keys keep their order from frame to frame. In each level, pairs of
    // overlapping one-unit squares, red and green, follow the camera along the top of the screen; the two of a pair
    // share sorting layer (Characters), sorting order (30000 + pair, above everything else) and z, which is what dead
    // bodies lying on the same pixel row share with each other and with whoever stands there. Each frame one row of
    // pixels through the squares is read back and which colour is on top logged when it changes:
    //   MRB_TIE f=<frame> pair=<n> <kind> red|green (was ...)
    // and MRB_TIE stats every 5 s: the changes per pair. Kinds: 0 one shared Sprites/Default material, 1 a material
    // instance each, 2 an instance each of the lit Sprites/Diffuse (the corpses' shader), 3 as 2 with the green one
    // 0.25 units to the right, 4 as 2 with the green one 0.25 units lower (its bounds' centre nearer the camera's
    // bottom), 5 as 2 with the green one 0.001 nearer the camera (z): the control, which must never change.
    public static class DiagTies
    {
        const int Pairs = 6;
        static bool on;
        static string scene;
        static readonly SpriteRenderer[] red = new SpriteRenderer[Pairs], green = new SpriteRenderer[Pairs];
        static readonly int[] top = new int[Pairs], changes = new int[Pairs];
        static Texture2D row;
        static float nextStats;

        internal static void Install()
        {
            on = DiagFlags.Has("-mrb-tie-test");
            if (on) Debug.Log("MRB_TIE test on: " + Pairs + " pairs");
        }

        internal static void EndOfFrame()
        {
            if (!on) return;
            try
            {
                Step();
            }
            catch (Exception exception)
            {
                on = false;
                Debug.LogError("MRB_TIE failed, off: " + exception);
            }
        }

        static void Step()
        {
            Camera camera = Camera.main;
            string now = DiagHeartbeat.Scene;
            if (camera == null || !camera.orthographic || DiagLevels.Loading || now == null || !now.StartsWith("Level") && !now.StartsWith("Survival")) return;
            if (now != scene || red[0] == null)
            {
                scene = now;
                Make();
                for (int i = 0; i < Pairs; i++) top[i] = 0;
            }
            float h = camera.orthographicSize, w = h * camera.aspect;
            Vector3 c = camera.transform.position;
            for (int i = 0; i < Pairs; i++)
            {
                // left to right along the top, under the HUD's timer row
                float x = c.x - w + 2f + i * (2f * w - 4f) / (Pairs - 1), y = c.y + h - 2.2f;
                red[i].transform.position = new Vector3(x, y, 0f);
                green[i].transform.position = new Vector3(x + (i == 3 ? 0.25f : 0f), y - (i == 4 ? 0.25f : 0f), i == 5 ? -0.001f : 0f);
            }
            // The row through the squares' overlaps, read from this frame (the squares were placed last frame's end:
            // what this frame drew is where they were then, the same place relative to the camera unless it moved).
            Vector3 p = camera.WorldToScreenPoint(new Vector3(c.x, c.y + h - 2.2f + (green[4] != null ? -0.1f : 0f), 0f));
            int y0 = Mathf.Clamp((int)p.y, 0, Screen.height - 1);
            if (row == null || row.width != Screen.width) row = new Texture2D(Screen.width, 1, TextureFormat.RGB24, false);
            row.ReadPixels(new Rect(0, y0, Screen.width, 1), 0, 0, false);
            Color32[] pixels = row.GetPixels32();
            int frame = Time.frameCount;
            for (int i = 0; i < Pairs; i++)
            {
                Vector3 q = camera.WorldToScreenPoint(red[i].transform.position + new Vector3(i == 3 ? 0.3f : 0.1f, 0f, 0f));
                int x = Mathf.Clamp((int)q.x, 0, Screen.width - 1);
                Color32 px = pixels[x];
                int seen = px.r > px.g + 8 ? 1 : px.g > px.r + 8 ? 2 : 0;  // 1 red on top, 2 green, 0 can't tell
                if (seen == 0 || seen == top[i]) continue;
                if (top[i] != 0)
                {
                    changes[i]++;
                    Debug.Log("MRB_TIE f=" + frame + " pair=" + i + " " + (seen == 1 ? "red" : "green") + " (was " + (top[i] == 1 ? "red" : "green") + ") rgb=" + px.r + "," + px.g + "," + px.b);
                }
                else
                    Debug.Log("MRB_TIE f=" + frame + " pair=" + i + " first " + (seen == 1 ? "red" : "green") + " rgb=" + px.r + "," + px.g + "," + px.b);
                top[i] = seen;
            }
            float t = Time.realtimeSinceStartup;
            if (t >= nextStats)
            {
                if (nextStats > 0f)
                {
                    string list = "";
                    for (int i = 0; i < Pairs; i++) list += " pair" + i + "=" + changes[i];
                    Debug.Log("MRB_TIE stats t=" + DiagFlags.F(t, 1) + " scene=" + DiagHeartbeat.Name(scene) + list);
                }
                nextStats = t + 5f;
                for (int i = 0; i < Pairs; i++) changes[i] = 0;
            }
        }

        static void Make()
        {
            var texture = new Texture2D(8, 8, TextureFormat.RGBA32, false);
            var white = new Color32[64];
            for (int i = 0; i < white.Length; i++) white[i] = new Color32(255, 255, 255, 255);
            texture.SetPixels32(white);
            texture.Apply(false);
            texture.filterMode = FilterMode.Point;
            Sprite sprite = Sprite.Create(texture, new Rect(0, 0, 8, 8), new Vector2(0.5f, 0.5f), 8f);
            Shader unlit = Shader.Find("Sprites/Default"), lit = Shader.Find("Sprites/Diffuse");
            var shared = new Material(unlit);
            for (int i = 0; i < Pairs; i++)
            {
                red[i] = Square("MrbTieRed" + i, sprite, new Color(1f, 0f, 0f, 1f), i);
                green[i] = Square("MrbTieGreen" + i, sprite, new Color(0f, 1f, 0f, 1f), i);
                if (i == 0)
                {
                    red[i].sharedMaterial = shared;
                    green[i].sharedMaterial = shared;
                }
                else
                {
                    Shader shader = i == 1 || lit == null ? unlit : lit;
                    red[i].sharedMaterial = new Material(shader);
                    green[i].sharedMaterial = new Material(shader);
                }
            }
            Debug.Log("MRB_TIE squares made in " + scene + " (lit shader " + (lit != null ? "found" : "missing: unlit instead") + ")");
        }

        static SpriteRenderer Square(string name, Sprite sprite, Color color, int pair)
        {
            var o = new GameObject(name);
            var r = o.AddComponent<SpriteRenderer>();
            r.sprite = sprite;
            r.color = color;
            r.sortingLayerName = "Characters";
            r.sortingOrder = 30000 + pair;
            return r;
        }
    }

    // -mrb-burst: consecutive frames as pictures (see DiagCorpses).
    public static class DiagBurst
    {
        static float every = -1f, next;
        static int count;
        static bool dump;
        static Texture2D[] pictures;
        static int[] frameOf;
        static int taken = -1;  // -1 idle; 0..count-1 capturing; count: writing
        static int written;
        static string stamp;

        internal static void Install()
        {
            every = DiagFlags.Number("-mrb-burst", -1f);
            if (every <= 0f) return;
            dump = DiagFlags.Has("-mrb-burst-dump");
            count = Mathf.Clamp((int)DiagFlags.Number("-mrb-burst-frames", 10f), 2, 60);
            pictures = new Texture2D[count];
            frameOf = new int[count];
            next = Time.realtimeSinceStartup + every;
            Debug.Log("MRB_BURST " + count + " frames every " + every + " s" + (dump ? " (dump)" : ""));
        }

        internal static string Folder()
        {
            string folder = Platform.Vita ? Platform.DataFolder + "/shots" : System.IO.Path.GetFullPath("mrb-shots");
            Directory.CreateDirectory(folder);
            return folder;
        }

        internal static void EndOfFrame()
        {
            if (every <= 0f) return;
            try
            {
                Step();
            }
            catch (Exception exception)
            {
                every = -1f;
                Debug.LogError("MRB_BURST failed, off: " + exception);
            }
        }

        static void Step()
        {
            if (taken < 0)
            {
                if (Time.realtimeSinceStartup < next || DiagLevels.Loading) return;
                taken = 0;
                written = 0;
                stamp = ((int)Time.realtimeSinceStartup).ToString("D4");
                Debug.Log("MRB_BURST start t=" + stamp + " f=" + Time.frameCount + " scene=" + DiagHeartbeat.Name(DiagHeartbeat.Scene));
            }
            if (taken < count)
            {
                int width = Screen.width, height = Screen.height;
                Texture2D picture = pictures[taken];
                if (picture == null || picture.width != width || picture.height != height)
                {
                    if (picture != null) UnityEngine.Object.Destroy(picture);
                    picture = pictures[taken] = new Texture2D(width, height, TextureFormat.RGB24, false);
                }
                picture.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                frameOf[taken] = Time.frameCount;
                if (dump) DumpBodies(Time.frameCount);
                taken++;
                return;
            }
            // One PNG a frame after the burst.
            string path = Folder() + "/b" + stamp + "-f" + frameOf[written].ToString("D6") + ".png";
            File.WriteAllBytes(path, ImageConversion.EncodeToPNG(pictures[written]));
            Debug.Log("MRB_BURST " + path);
            if (++written >= count)
            {
                taken = -1;
                next = Time.realtimeSinceStartup + every;
            }
        }

        static void DumpBodies(int frame)
        {
            foreach (SpriteRenderer r in UnityEngine.Object.FindObjectsOfType<SpriteRenderer>())
            {
                if (r.name != "Body") continue;
                Transform p = r.transform.parent;
                string owner = p != null ? p.name : r.name;
                Animator a = r.GetComponent<Animator>();
                string animInfo = "-";
                if (a != null)
                {
                    if (a.isActiveAndEnabled && a.isInitialized)
                    {
                        AnimatorStateInfo st = a.GetCurrentAnimatorStateInfo(0);
                        animInfo = "en=1 hash=" + st.shortNameHash + " nt=" + DiagFlags.F(st.normalizedTime, 2) + (a.IsInTransition(0) ? " TR" : "");
                    }
                    else animInfo = "en=" + (a.enabled ? "1" : "0") + " init=" + (a.isInitialized ? "1" : "0");
                }
                Material m = r.sharedMaterial;
                Debug.Log("MRB_BURST_BODY f=" + frame + " " + owner + " en=" + (r.enabled ? "1" : "0") + " vis=" + (r.isVisible ? "1" : "0") +
                          " spr=" + (r.sprite != null ? r.sprite.name : "NULL") +
                          " col=" + DiagFlags.F(r.color.r, 2) + "," + DiagFlags.F(r.color.g, 2) + "," + DiagFlags.F(r.color.b, 2) + "," + DiagFlags.F(r.color.a, 2) +
                          " pos=" + DiagFlags.F(r.transform.position.x, 2) + "," + DiagFlags.F(r.transform.position.y, 2) + "," + DiagFlags.F(r.transform.position.z, 2) +
                          " sc=" + DiagFlags.F(r.transform.lossyScale.x, 2) + "," + DiagFlags.F(r.transform.lossyScale.y, 2) +
                          " sort=" + r.sortingLayerName + ":" + r.sortingOrder +
                          " mat=" + (m != null ? m.name + "/" + (m.shader != null ? m.shader.name : "?") : "NULL") +
                          " anim=(" + animInfo + ")");
            }
        }
    }
}
