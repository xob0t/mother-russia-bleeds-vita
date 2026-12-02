using System.Collections.Generic;
using UnityEngine;

// Decor scripts that work every frame for things nobody sees (docs/script.md). The rewriter (PerfScriptPasses.cs)
// puts a test into each; the test answers true only when what the skipped part changes can't show in this frame:
//   RotatingSpot.Update (the swinging spotlights: 24-31 in Levels 5-2 and 7-3, 0.85 ms a frame in 5-2 on the
//     console): after its clock and its choice of the next swing, the aim (LookAt, two Euler conversions, two
//     rotation writes) is skipped while the light's range can't reach the view. The clock still runs, so the swing
//     is where the game's would be when it comes into reach.
//   AnimatedSprite.Update (animated decor: 25-49 a frame in Levels 1-1, 2-1, 3-2, 8-5, up to 0.56 ms): after its
//     clock, its fades, its end and its pause, the frame's sprite (and its shadow's) is not set while the renderer
//     is more than Margin (3) units outside the view (never for a moving one).
//   WiggleObject.Update (flies and floating things, 15-22 a frame): skipped while off the view by Margin, unless it
//     follows an object (its random walk around where it started goes on from where it stopped).
// The view is the main camera's orthographic rectangle, once a frame; a perspective camera skips nothing.
//   -mrb-script-offscreen on|game   on: the PS Vita's default
namespace MrbCompat
{
    public static class PerfScriptDecor
    {
        public static bool On;
        // A verdict holds for Recheck frames; the margin covers the camera's travel in that time (under 3 units in
        // 4 frames even at 20 fps), so nothing that comes into view can still be waiting for its next check.
        const float Margin = 3f;
        const int Recheck = 4;
        static readonly Dictionary<int, int> verdicts = new Dictionary<int, int>();  // id -> frame << 1 | skip

        static int viewFrame = -1;
        static bool viewValid;
        static float minX, maxX, minY, maxY, lastX, lastY, lastH;
        static readonly Dictionary<int, Light> lights = new Dictionary<int, Light>();
        static readonly Dictionary<int, Vector2> blinkVals = new Dictionary<int, Vector2>();
        static readonly Dictionary<int, Renderer> renderers = new Dictionary<int, Renderer>();
        static readonly Dictionary<int, SpriteRenderer> spriteRenderers = new Dictionary<int, SpriteRenderer>();
        static int pitchFrame = -1;
        static float cachedPitch = 1f;
        public static int spotsSkipped, spritesSkipped, wigglesSkipped;

        // Cached GetComponent<SpriteRenderer>() for Twilight.Update (40-60 parallax layers/frame in 4-3 & Survival 4).
        public static SpriteRenderer GetSpriteRenderer(Transform t)
        {
            if ((object)t == null) return null;
            int id = t.GetInstanceID();
            SpriteRenderer sr;
            if (spriteRenderers.TryGetValue(id, out sr) && sr != null) return sr;
            if (spriteRenderers.Count > 1024) spriteRenderers.Clear();
            sr = t.GetComponent<SpriteRenderer>();
            if (sr != null) spriteRenderers[id] = sr;
            return sr;
        }

        // Cached GetComponent<Renderer>() for BossNekro.LateUpdate (particle_smoke / particle_blood).
        public static Renderer GetRenderer(Component c)
        {
            if ((object)c == null) return null;
            int id = c.GetInstanceID();
            Renderer r;
            if (renderers.TryGetValue(id, out r) && r != null) return r;
            if (renderers.Count > 1024) renderers.Clear();
            r = c.GetComponent<Renderer>();
            if (r != null) renderers[id] = r;
            return r;
        }

        // Per-frame cache of GameManager.GetMusicSource().pitch for AnimatedSprite.follow_music_pitch (12x/frame in 8-5).
        public static bool HasCachedPitch(out float pitch)
        {
            if (pitchFrame == Time.frameCount)
            {
                pitch = cachedPitch;
                return true;
            }
            pitch = 1f;
            return false;
        }

        public static float CachePitch(AudioSource source)
        {
            pitchFrame = Time.frameCount;
            cachedPitch = source != null ? source.pitch : 1f;
            return cachedPitch;
        }

        // BossBubble.Update: replaces rotation=0 + Translate + rotation=angle + shadow.position (6 native calls +
        // 2 Quaternion.Euler per bubble per frame, up to 32 bubbles in Level 8-5 Phase 3/4) with one-time rotation
        // and direct world-space position update (100% identical kinematics).
        public static bool StepBossBubble(Transform tr, Transform shadow, float angle, Vector3 dir, Vector2 speed, float shadowDecal, float delta, ref bool rotated)
        {
            if (!On) return false;
            if (speed.x == 0f && speed.y == 0f) return true;
            if (!rotated)
            {
                rotated = true;
                tr.rotation = Quaternion.Euler(0f, 0f, angle);
            }
            Vector3 p = tr.position;
            p.x += dir.x * speed.x * delta;
            p.y += dir.y * speed.y * delta;
            tr.position = p;
            if (shadow != null) shadow.position = new Vector3(p.x, p.y - shadowDecal, 0f);
            return true;
        }

        // BlinkingLight.Update: caches GetComponent<Light>() and skips native intensity/range writes while light_on
        // holds them constant (saves ~0.35 ms/frame in Level 6-2, ~0.20 ms in 2-2).
        public static void SetBlinkingLight(Component owner, float intensity, float range)
        {
            if ((object)owner == null) return;
            int id = owner.GetInstanceID();
            Light light;
            if (!lights.TryGetValue(id, out light) || light == null)
            {
                if (lights.Count > 512) { lights.Clear(); blinkVals.Clear(); }
                light = owner.GetComponent<Light>();
                lights[id] = light;
                blinkVals.Remove(id);
            }
            if (light == null) return;
            if (On && PerfLights.IsViewCulled(light.GetInstanceID())) return;
            Vector2 prev;
            if (On && blinkVals.TryGetValue(id, out prev) && prev.x == intensity && prev.y == range) return;
            blinkVals[id] = new Vector2(intensity, range);
            light.intensity = intensity;
            light.range = range;
        }

        static bool View()
        {
            int frame = Time.frameCount;
            if (frame == viewFrame) return viewValid;
            viewFrame = frame;
            Camera camera = PerfCache.MainCamera();
            viewValid = camera != null && camera.orthographic && camera.isActiveAndEnabled;
            if (!viewValid) return false;
            Vector3 p = camera.transform.position;
            float halfH = camera.orthographicSize, halfW = halfH * camera.aspect;
            // A cut, a checkpoint restart or a zoom: every verdict is checked again this frame.
            if (Mathf.Abs(p.x - lastX) + Mathf.Abs(p.y - lastY) > 1f || Mathf.Abs(halfH - lastH) > 0.05f) verdicts.Clear();
            lastX = p.x;
            lastY = p.y;
            lastH = halfH;
            minX = p.x - halfW;
            maxX = p.x + halfW;
            minY = p.y - halfH;
            maxY = p.y + halfH;
            if (lights.Count > 512) lights.Clear();
            if (renderers.Count > 1024) renderers.Clear();
            if (verdicts.Count > 2048) verdicts.Clear();
            return true;
        }

        // The cached verdict for an object: true with skip set when it is less than Recheck frames old.
        static bool Cached(int id, out bool skip)
        {
            int v;
            skip = false;
            if (!verdicts.TryGetValue(id, out v) || viewFrame - (v >> 1) >= Recheck) return false;
            skip = (v & 1) != 0;
            return true;
        }

        static bool Remember(int id, bool skip)
        {
            // Spread the rechecks over the frames: the first verdict is aged by the id.
            int age = verdicts.ContainsKey(id) ? 0 : (id & 0x7fffffff) % Recheck;
            verdicts[id] = ((viewFrame - age) << 1) | (skip ? 1 : 0);
            return skip;
        }

        // Whether a point is farther than reach from the view rectangle.
        static bool Away(float x, float y, float reach)
        {
            return x < minX - reach || x > maxX + reach || y < minY - reach || y > maxY + reach;
        }

        static bool Away(Bounds b, float reach)
        {
            Vector3 lo = b.min, hi = b.max;
            return hi.x < minX - reach || lo.x > maxX + reach || hi.y < minY - reach || lo.y > maxY + reach;
        }

        // RotatingSpot: true when the aim can be skipped this frame. Light lights nothing beyond its range, so a
        // light whose range doesn't reach the view (in the plane of the sprites, z = 0) changes nothing on screen.
        public static bool SkipSpot(Component spot)
        {
            if (!On || (object)spot == null || !View()) return false;
            int id = spot.GetInstanceID();
            bool skip;
            if (Cached(id, out skip)) { if (skip) spotsSkipped++; return skip; }
            if (spot == null) return false;
            Light light;
            if (!lights.TryGetValue(id, out light))
            {
                light = spot.GetComponent<Light>();
                if (light == null) light = spot.GetComponentInChildren<Light>(true);
                lights[id] = light;
            }
            if (light == null || light.type == LightType.Directional) return Remember(id, false);
            Vector3 p = light.transform.position;
            float range = light.range, h = Mathf.Abs(p.z);
            // Its sphere doesn't reach the sprites' plane, or its circle there doesn't reach the view.
            skip = h >= range || Away(p.x, p.y, Mathf.Sqrt(range * range - h * h) + Margin);
            if (skip) spotsSkipped++;
            return Remember(id, skip);
        }

        // AnimatedSprite: true when this frame's sprite needn't be set.
        public static bool SkipSprite(Renderer renderer)
        {
            if (!On || (object)renderer == null || !View()) return false;
            int id = renderer.GetInstanceID();
            bool skip;
            if (!Cached(id, out skip))
            {
                if (renderer == null) return false;
                skip = Remember(id, Away(renderer.bounds, Margin));
            }
            if (skip) spritesSkipped++;
            return skip;
        }

        // AnimatedSprite fast-path: handles paused frames (current_pause > 0), looping, follow_music_pitch, and
        // non-terminal play_once frames in pure C#, skipping sprite_renderer.color, SkipSprite, r.sprite and
        // shadow_maker.Animate native calls whenever the displayed frame index hasn't changed.
        public static bool SameSpriteFrame(ref float currentTime, ref float currentPause, int dir, float animTime, float pauseTime, float delta, bool playOnce, int count, ref int lastFrame)
        {
            if (!On || count <= 0 || animTime <= 0f) { lastFrame = -1; return false; }
            if (currentPause > 0f)
            {
                float nextPause = currentPause - delta;
                if (nextPause > 0f)
                {
                    currentPause = nextPause;
                    spritesSkipped++;
                    return true;
                }
                lastFrame = -1;
                return false;
            }
            float next = currentTime + dir * delta;
            if ((dir == 1 && next >= animTime) || (dir == -1 && next <= 0f))
            {
                if (playOnce || (pauseTime > 0f && dir == 1) || dir == -1) { lastFrame = -1; return false; }
                next = 0f;
            }
            int idx = (int)Mathf.Floor(next / (animTime / count));
            if (idx >= count) idx = count - 1;
            else if (idx < 0) idx = 0;
            if (idx == lastFrame)
            {
                currentTime = next;
                spritesSkipped++;
                return true;
            }
            lastFrame = idx;
            return false;
        }

        // WiggleObject: true when the whole Update can be skipped (never for one that follows an object).
        public static bool SkipWiggle(Component wiggle, GameObject follows)
        {
            if (!On || (object)wiggle == null || (object)follows != null || !View()) return false;
            int id = wiggle.GetInstanceID();
            bool skip;
            if (Cached(id, out skip)) { if (skip) wigglesSkipped++; return skip; }
            if (wiggle == null) return false;
            Renderer renderer;
            if (!renderers.TryGetValue(id, out renderer))
            {
                renderer = wiggle.GetComponent<Renderer>();
                if (renderer == null) renderer = wiggle.GetComponentInChildren<Renderer>();
                renderers[id] = renderer;
            }
            Vector3 p = wiggle.transform.position;
            skip = renderer != null ? Away(renderer.bounds, Margin) : Away(p.x, p.y, Margin);
            if (skip) wigglesSkipped++;
            return Remember(id, skip);
        }
    }
}
