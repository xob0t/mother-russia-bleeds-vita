using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

// Probes and experiments for lights that don't light (Level 5-5's boss phase draws black on the PS Vita: its
// four Auto spots light nothing per pixel, while the same spots as vertex lights, -mrb-light-mode vertex or
// -mrb-lit onepass, do; docs/lighting.md). Driven by PerfLights: the same words, from args.txt and, live, from
// ux0:data/MRB/lights.txt. Off the PS Vita nothing runs (PerfLights doesn't).
//   -mrb-light-probe <s>          every s seconds (and at each change) MRB_LPROBE lines: the main camera (transform,
//                                 clip planes, rect, rendering path, culling), QualitySettings, every enabled light
//                                 (all fields that reach rendering) and the 12 largest visible renderers (material,
//                                 shader, keywords, sorting, lightmap and probe settings, bounds)
//   -mrb-light-clone on           the selected point and spot lights (PerfLights' -mrb-light-names/-types/-scenes)
//                                 are replaced by fresh Lights on new objects that copy them every frame (transform,
//                                 colour, intensity, range, angle, mode, mask); the originals are disabled
//   -mrb-light-cookie white       the selected spot lights get a generated cookie: a white disc, soft edge (as
//                                 Unity's default); "none" sets null; "game" leaves them
//   -mrb-renderer-reset on        every renderer: lightmapIndex and realtimeLightmapIndex -1, no light probes,
//                                 no reflection probes, no shadows
//   -mrb-camera-reset on          the main camera: Forward, near 0.3, far 1000, full rect, no occlusion culling,
//                                 layerCullDistances 0
namespace MrbCompat
{
    public static class DiagLights
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static string[] words = new string[0];
        static float probeEvery, nextProbe;
        static bool clone, rendererReset, cameraReset;
        static string cookieMode = "game";
        static Texture2D whiteCookie;
        static readonly Dictionary<int, Light> clones = new Dictionary<int, Light>();
        static readonly Dictionary<int, Texture> cookies = new Dictionary<int, Texture>();
        static readonly Dictionary<int, Rect> rects = new Dictionary<int, Rect>();

        static string Value(string flag)
        {
            string found = null;
            for (int i = 0; i + 1 < words.Length; i++)
                if (words[i] == flag) found = words[i + 1];
            return found;
        }

        // From PerfLights.Apply: the words in force (args.txt, then lights.txt).
        public static void Apply(string[] all)
        {
            words = all ?? new string[0];
            float s;
            string v = Value("-mrb-light-probe");
            probeEvery = v != null && float.TryParse(v, NumberStyles.Float, Inv, out s) ? s : 0f;
            bool wasClone = clone;
            clone = Value("-mrb-light-clone") == "on";
            cookieMode = Value("-mrb-light-cookie") ?? "game";
            rendererReset = Value("-mrb-renderer-reset") == "on";
            cameraReset = Value("-mrb-camera-reset") == "on";
            if (wasClone && !clone) RemoveClones();
            if (cookieMode == "game") RestoreCookies();
            nextProbe = 0f;
            if (probeEvery > 0f || clone || cookieMode != "game" || rendererReset || cameraReset)
                Debug.Log("MRB_LPROBE settings probe=" + probeEvery.ToString(Inv) + " clone=" + clone + " cookie=" + cookieMode +
                          " renderer_reset=" + rendererReset + " camera_reset=" + cameraReset);
        }

        public static void SceneChanged()
        {
            clones.Clear();
            cookies.Clear();
            rects.Clear();
        }

        // From PerfLights.Update (every frame): the experiments, and the probe when it is due.
        public static void Tick(List<Light> lights, Func<Light, bool> selected)
        {
            if (clone) UpdateClones(lights, selected);
            if (cookieMode != "game") ApplyCookies(lights, selected);
            if (cameraReset) ResetCamera();
            float now = Time.realtimeSinceStartup;
            if (probeEvery > 0f && now >= nextProbe)
            {
                nextProbe = now + probeEvery;
                if (rendererReset) ResetRenderers();
                Probe(lights);
            }
            else if (rendererReset && Time.frameCount % 30 == 0)
                ResetRenderers();
        }

        static string V(Vector3 v)
        {
            return "(" + v.x.ToString("F2", Inv) + "," + v.y.ToString("F2", Inv) + "," + v.z.ToString("F2", Inv) + ")";
        }

        static string C(Color c)
        {
            return "(" + c.r.ToString("F2", Inv) + "," + c.g.ToString("F2", Inv) + "," + c.b.ToString("F2", Inv) + "," + c.a.ToString("F2", Inv) + ")";
        }

        static string F(float f)
        {
            return f.ToString("0.###", Inv);
        }

        static void Probe(List<Light> lights)
        {
            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            Camera camera = Camera.main;
            if (camera != null)
            {
                Transform t = camera.transform;
                Debug.Log("MRB_LPROBE camera " + camera.name + " pos=" + V(t.position) + " rot=" + V(t.eulerAngles) + " scale=" + V(t.lossyScale) +
                          " near=" + F(camera.nearClipPlane) + " far=" + F(camera.farClipPlane) + " ortho=" + camera.orthographic + " size=" +
                          F(camera.orthographicSize) + " aspect=" + F(camera.aspect) + " rect=" + camera.rect + " pixelRect=" + camera.pixelRect +
                          " path=" + camera.renderingPath + " actual=" + camera.actualRenderingPath + " mask=0x" + camera.cullingMask.ToString("x8") +
                          " occlusion=" + camera.useOcclusionCulling + " depth=" + F(camera.depth) + " clear=" + camera.clearFlags + " hdr=" + camera.allowHDR +
                          " sort=" + camera.transparencySortMode + " target=" + (camera.targetTexture != null ? camera.targetTexture.name : "screen") +
                          " cullDistances=" + NonZero(camera.layerCullDistances) + " spherical=" + camera.layerCullSpherical + " scene=" + scene);
            }
            Debug.Log("MRB_LPROBE quality name=" + QualitySettings.names[QualitySettings.GetQualityLevel()] + " pixelLights=" + QualitySettings.pixelLightCount +
                      " shadowDistance=" + F(QualitySettings.shadowDistance) + " colorSpace=" +
                      QualitySettings.activeColorSpace + " aa=" + QualitySettings.antiAliasing + " ambient=" + RenderSettings.ambientMode + " " +
                      C(RenderSettings.ambientLight) + " screen=" + Screen.width + "x" + Screen.height);
            foreach (Light light in lights)
            {
                if (light == null || !light.isActiveAndEnabled) continue;
                Transform t = light.transform;
                Debug.Log("MRB_LPROBE light " + light.name + " id=" + light.GetInstanceID() + " type=" + light.type + " mode=" + light.renderMode +
                          " I=" + F(light.intensity) + " range=" + F(light.range) + " angle=" + F(light.spotAngle) + " colour=" + C(light.color) +
                          " mask=0x" + light.cullingMask.ToString("x8") + " cookie=" + (light.cookie != null ? light.cookie.name : "null") +
                          " cookieSize=" + F(light.cookieSize) + " shadows=" + light.shadows + " lightmapped=" + light.bakingOutput.isBaked +
                          " bounce=" + F(light.bounceIntensity) + " flare=" + (light.flare != null) +
                          " pos=" + V(t.position) + " forward=" + V(t.forward) + " scale=" + V(t.lossyScale) + " layer=" + light.gameObject.layer +
                          " clone=" + clones.ContainsKey(light.GetInstanceID()));
            }
            List<Renderer> visible = new List<Renderer>();
            foreach (Renderer renderer in UnityEngine.Object.FindObjectsOfType<Renderer>())
                if (renderer.isVisible && renderer.enabled) visible.Add(renderer);
            visible.Sort((a, b) => Area(b).CompareTo(Area(a)));
            for (int i = 0; i < visible.Count && i < 12; i++)
            {
                Renderer r = visible[i];
                Material m = r.sharedMaterial;
                Shader shader = m != null ? m.shader : null;
                Debug.Log("MRB_LPROBE renderer " + r.name + " type=" + r.GetType().Name + " layer=" + r.gameObject.layer + " sorting=" + r.sortingLayerName +
                          "/" + r.sortingOrder + " material=" + (m != null ? m.name : "null") + " shader=" + (shader != null ? shader.name : "null") +
                          (shader != null ? " lod=" + shader.maximumLOD + " supported=" + shader.isSupported : "") + " keywords=" +
                          (m != null ? string.Join(",", m.shaderKeywords) : "") + " queue=" + (m != null ? m.renderQueue : 0) + " lightmap=" +
                          r.lightmapIndex + "/" + r.realtimeLightmapIndex + " probes=" + r.lightProbeUsage + " reflection=" + r.reflectionProbeUsage +
                          " receive=" + r.receiveShadows + " cast=" + r.shadowCastingMode + " bounds=" + V(r.bounds.center) + "+" + V(r.bounds.size) +
                          " scale=" + V(r.transform.lossyScale) + " colour=" + (r is SpriteRenderer ? C(((SpriteRenderer)r).color) : "-"));
            }
        }

        static string NonZero(float[] distances)
        {
            StringBuilder s = new StringBuilder();
            for (int i = 0; distances != null && i < distances.Length; i++)
                if (distances[i] != 0f) s.Append(i).Append(':').Append(F(distances[i])).Append(' ');
            return s.Length > 0 ? s.ToString().Trim().Replace(' ', ',') : "none";
        }

        static float Area(Renderer r)
        {
            Vector3 size = r.bounds.size;
            return size.x * size.y;
        }

        static void UpdateClones(List<Light> lights, Func<Light, bool> selected)
        {
            foreach (Light light in lights)
            {
                if (light == null || clones.ContainsValue(light) || !selected(light)) continue;
                int id = light.GetInstanceID();
                Light copy;
                if (!clones.TryGetValue(id, out copy) || copy == null)
                {
                    GameObject go = new GameObject(light.name + " (MRB clone)");
                    copy = go.AddComponent<Light>();
                    clones[id] = copy;
                    Debug.Log("MRB_LPROBE cloned " + light.name + " id=" + id);
                }
                Transform t = copy.transform;
                t.position = light.transform.position;
                t.rotation = light.transform.rotation;
                copy.type = light.type;
                copy.color = light.color;
                copy.intensity = light.intensity;
                copy.range = light.range;
                copy.spotAngle = light.spotAngle;
                copy.renderMode = light.renderMode;
                copy.cullingMask = light.cullingMask;
                copy.shadows = LightShadows.None;
                copy.enabled = light.isActiveAndEnabled || light.gameObject.activeInHierarchy;
                light.enabled = false;
            }
        }

        static void RemoveClones()
        {
            foreach (KeyValuePair<int, Light> pair in clones)
            {
                if (pair.Value == null) continue;
                UnityEngine.Object.Destroy(pair.Value.gameObject);
            }
            // The originals come back on.
            foreach (Light light in UnityEngine.Object.FindObjectsOfType<Light>())
                if (clones.ContainsKey(light.GetInstanceID())) light.enabled = true;
            foreach (Light light in Resources.FindObjectsOfTypeAll<Light>())
                if (clones.ContainsKey(light.GetInstanceID())) light.enabled = true;
            clones.Clear();
        }

        static Texture2D WhiteCookie()
        {
            if (whiteCookie != null) return whiteCookie;
            const int size = 64;
            whiteCookie = new Texture2D(size, size, TextureFormat.ARGB32, false);
            whiteCookie.wrapMode = TextureWrapMode.Clamp;
            whiteCookie.name = "MRB white disc";
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float dx = (x + 0.5f) / size * 2f - 1f, dy = (y + 0.5f) / size * 2f - 1f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = Mathf.Clamp01((1f - r) / 0.35f);
                    whiteCookie.SetPixel(x, y, new Color(1f, 1f, 1f, a * a * (3f - 2f * a)));
                }
            whiteCookie.Apply();
            return whiteCookie;
        }

        static void ApplyCookies(List<Light> lights, Func<Light, bool> selected)
        {
            foreach (Light light in lights)
            {
                if (light == null || light.type != LightType.Spot || !selected(light)) continue;
                int id = light.GetInstanceID();
                if (!cookies.ContainsKey(id)) cookies[id] = light.cookie;
                Texture wanted = cookieMode == "white" ? WhiteCookie() : null;
                if (light.cookie != wanted) light.cookie = wanted;
            }
        }

        static void RestoreCookies()
        {
            foreach (Light light in Resources.FindObjectsOfTypeAll<Light>())
            {
                Texture original;
                if (light != null && cookies.TryGetValue(light.GetInstanceID(), out original)) light.cookie = original;
            }
            cookies.Clear();
        }

        static void ResetRenderers()
        {
            foreach (Renderer r in UnityEngine.Object.FindObjectsOfType<Renderer>())
            {
                r.lightmapIndex = -1;
                r.realtimeLightmapIndex = -1;
                r.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
                r.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
                r.receiveShadows = false;
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }
        }

        static void ResetCamera()
        {
            Camera camera = Camera.main;
            if (camera == null) return;
            int id = camera.GetInstanceID();
            if (!rects.ContainsKey(id)) rects[id] = camera.rect;
            camera.renderingPath = RenderingPath.Forward;
            camera.nearClipPlane = 0.3f;
            camera.farClipPlane = 1000f;
            camera.rect = new Rect(0f, 0f, 1f, 1f);
            camera.useOcclusionCulling = false;
            camera.layerCullDistances = new float[32];
        }
    }
}
