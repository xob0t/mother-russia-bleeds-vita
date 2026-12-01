using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;

// -mrb-gpu-probe <s> (docs/gpu.md): every s seconds one line on what the GPU draws (FindObjectsOfType: some ms in that
// frame).
//   MRB_GPU t= scene= res=<native | w x h filter> cams=<cameras drawing to the screen>/<to textures>
//       fx=<camera:effect+effect;...> (enabled behaviours with OnRenderImage) depth=<cameras with a depth texture>
//       passes=<full-screen passes at the screen's size: one per image effect, plus the -mrb-gpu-res presenter>
//       renderers=<visible> fill=<sum of the visible renderers' screen area, in screens> (sprite rects and particle
//       quads clipped to the screen; an upper bound, since tight sprite meshes cover less than their rect)
//       sprites= opaque=<sprites whose texture has no alpha (DXT1, RGB24, RGB565) and whose colour alpha is 1>
//       lit=<drawn with a Diffuse shader: one more pass per pixel light with the game's lighting> particles=<count>/<fill>
//       ui=<visible UI Graphics>/<their rects' fill> (canvases draw with their camera, or over everything if overlay)
//       top=<the largest: name[shader(,particles)/sorting layer]:screens,...> (-mrb-gpu-probe-top <n>, 8 by default)
//       layers=<sorting layer:visible renderers/screens,...>
namespace MrbCompat
{
    public static class PerfGpuProbe
    {
        static readonly Dictionary<Type, bool> effectTypes = new Dictionary<Type, bool>();
        static ParticleSystem.Particle[] particles = new ParticleSystem.Particle[1000];
        // -mrb-gpu-probe-top <n>: how many of the largest renderers the line names (8)
        static int topCount = -1;

        static int TopCount
        {
            get
            {
                if (topCount < 0)
                {
                    int n;
                    string v = Platform.Value("-mrb-gpu-probe-top");
                    topCount = v != null && int.TryParse(v, out n) && n > 0 ? n : 8;
                }
                return topCount;
            }
        }

        internal static bool IsEffect(Type type)
        {
            return IsImageEffect(type);
        }

        static bool IsImageEffect(Type type)
        {
            bool yes;
            if (!effectTypes.TryGetValue(type, out yes))
            {
                yes = type.GetMethod("OnRenderImage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null;
                effectTypes[type] = yes;
            }
            return yes;
        }

        static bool Opaque(TextureFormat format)
        {
            switch (format)
            {
                case TextureFormat.DXT1:
                case TextureFormat.RGB24:
                case TextureFormat.RGB565:
                case TextureFormat.ETC_RGB4:
                case TextureFormat.PVRTC_RGB2:
                case TextureFormat.PVRTC_RGB4:
                    return true;
            }
            return false;
        }

        // The CanvasGroups' alpha over a Graphic (a group at 0 hides it, but its own CanvasRenderer alpha stays 1).
        static float GroupAlpha(Transform t)
        {
            float alpha = 1f;
            foreach (CanvasGroup group in t.GetComponentsInParent<CanvasGroup>())
            {
                alpha *= group.alpha;
                if (group.ignoreParentGroups) break;
            }
            return alpha;
        }

        public static void Log(float t)
        {
            try
            {
                Write(t);
            }
            catch (Exception exception)
            {
                Debug.Log("MRB_GPU probe failed: " + exception.Message);
            }
        }

        static void Write(float t)
        {
            StringBuilder line = new StringBuilder("MRB_GPU t=").Append(PerfGpu.F(t, 1)).Append(" scene=").Append(PerfGpu.SceneName())
                .Append(" res=").Append(PerfGpuRes.Described.Replace(' ', '_'));
            int screenCams = 0, textureCams = 0, passes = 0, depth = 0;
            StringBuilder fx = new StringBuilder();
            foreach (Camera c in Camera.allCameras)
            {
                if (c.targetTexture == null) screenCams++;
                else textureCams++;
                if ((c.depthTextureMode & DepthTextureMode.Depth) != 0) depth++;
                string[] effects = c.GetComponents<MonoBehaviour>().Where(b => b != null && b.enabled && IsImageEffect(b.GetType())).Select(b => b.GetType().Name).ToArray();
                if (effects.Length == 0) continue;
                passes += effects.Length;
                fx.Append(c.name.Replace(' ', '_')).Append(':').Append(string.Join("+", effects)).Append(';');
            }
            if (PerfGpuRes.Described != "native") passes++;
            line.Append(" cams=").Append(screenCams).Append('/').Append(textureCams).Append(" fx=").Append(fx.Length > 0 ? fx.ToString() : "none")
                .Append(" depth=").Append(depth).Append(" passes=").Append(passes);

            Camera cam = Camera.main;
            double fill = 0, sprites = 0, opaque = 0, lit = 0, particleFill = 0;
            int visible = 0, particleCount = 0;
            var top = new List<KeyValuePair<string, double>>();
            var layers = new Dictionary<string, double>();
            var layerCounts = new Dictionary<string, int>();
            float halfHeight = cam != null && cam.orthographic ? cam.orthographicSize : 1f;
            float aspect = cam != null ? cam.aspect : 1.7647f;
            foreach (Renderer r in cam != null ? UnityEngine.Object.FindObjectsOfType<Renderer>() : new Renderer[0])
            {
                if (!r.enabled || !r.isVisible) continue;
                visible++;
                Material m = r.sharedMaterial;
                string shader = m != null && m.shader != null ? m.shader.name : "-";
                bool isLit = shader.IndexOf("Diffuse", StringComparison.Ordinal) >= 0;
                double area;
                ParticleSystemRenderer pr = r as ParticleSystemRenderer;
                if (pr != null)
                {
                    ParticleSystem ps = pr.GetComponent<ParticleSystem>();
                    if (ps == null) continue;
                    if (particles.Length < ps.particleCount) particles = new ParticleSystem.Particle[ps.particleCount * 2];
                    int n = ps.GetParticles(particles);
                    particleCount += n;
                    area = 0;
                    float limit = pr.maxParticleSize;
                    for (int i = 0; i < n; i++)
                    {
                        // A billboard of world size s is s / (2 orthographicSize) of the view's height, at most maxParticleSize.
                        float h = Mathf.Min(particles[i].GetCurrentSize(ps) / (2f * halfHeight), limit);
                        area += h * h / aspect;
                    }
                    particleFill += area;
                }
                else
                {
                    Bounds b = r.bounds;
                    Vector3 lo = cam.WorldToViewportPoint(b.min), hi = cam.WorldToViewportPoint(b.max);
                    double w = Math.Max(0.0, Math.Min(1.0, Math.Max(lo.x, hi.x)) - Math.Max(0.0, Math.Min(lo.x, hi.x)));
                    double h = Math.Max(0.0, Math.Min(1.0, Math.Max(lo.y, hi.y)) - Math.Max(0.0, Math.Min(lo.y, hi.y)));
                    area = w * h;
                    SpriteRenderer sr = r as SpriteRenderer;
                    if (sr != null)
                    {
                        sprites += area;
                        if (sr.sprite != null && sr.sprite.texture != null && Opaque(sr.sprite.texture.format) && sr.color.a >= 1f &&
                            (m == null || !m.HasProperty("_Color") || m.color.a >= 1f))
                            opaque += area;
                    }
                }
                fill += area;
                if (isLit) lit += area;
                string layer = r.sortingLayerName;
                double sum;
                layers.TryGetValue(layer, out sum);
                layers[layer] = sum + area;
                int k;
                layerCounts.TryGetValue(layer, out k);
                layerCounts[layer] = k + 1;
                SpriteRenderer spriteR = r as SpriteRenderer;
                string verts = spriteR != null && spriteR.sprite != null ? ",v" + spriteR.sprite.vertices.Length + ",t" + spriteR.sprite.texture.width + "x" + spriteR.sprite.texture.height : "";
                top.Add(new KeyValuePair<string, double>(r.name.Replace(' ', '_') + "[" + shader.Replace(' ', '_') + (pr != null ? ",particles" : "") + verts + "/" + layer + "]", area));
            }
            int uiCount = 0;
            double uiFill = 0;
            Vector3[] corners = new Vector3[4];
            foreach (UnityEngine.UI.Graphic g in UnityEngine.Object.FindObjectsOfType<UnityEngine.UI.Graphic>())
            {
                if (!g.isActiveAndEnabled || g.canvas == null || !g.canvas.enabled || g.canvasRenderer.GetAlpha() <= 0f || g.color.a <= 0f) continue;
                if (GroupAlpha(g.transform) <= 0f) continue;
                g.rectTransform.GetWorldCorners(corners);
                Vector3 lo = corners[0], hi = corners[2];
                Canvas canvas = g.canvas.rootCanvas;
                if (canvas.renderMode == RenderMode.ScreenSpaceOverlay || canvas.worldCamera == null)
                {
                    lo = new Vector3(lo.x / Screen.width, lo.y / Screen.height, 0f);
                    hi = new Vector3(hi.x / Screen.width, hi.y / Screen.height, 0f);
                }
                else
                {
                    lo = canvas.worldCamera.WorldToViewportPoint(lo);
                    hi = canvas.worldCamera.WorldToViewportPoint(hi);
                }
                double w = Math.Max(0.0, Math.Min(1.0, Math.Max(lo.x, hi.x)) - Math.Max(0.0, Math.Min(lo.x, hi.x)));
                double h = Math.Max(0.0, Math.Min(1.0, Math.Max(lo.y, hi.y)) - Math.Max(0.0, Math.Min(lo.y, hi.y)));
                if (w * h <= 0) continue;
                uiCount++;
                uiFill += w * h;
                top.Add(new KeyValuePair<string, double>("ui:" + g.name.Replace(' ', '_'), w * h));
            }
            line.Append(" renderers=").Append(visible).Append(" fill=").Append(PerfGpu.F(fill, 2)).Append(" sprites=").Append(PerfGpu.F(sprites, 2))
                .Append(" opaque=").Append(PerfGpu.F(opaque, 2)).Append(" lit=").Append(PerfGpu.F(lit, 2))
                .Append(" particles=").Append(particleCount).Append('/').Append(PerfGpu.F(particleFill, 2))
                .Append(" ui=").Append(uiCount).Append('/').Append(PerfGpu.F(uiFill, 2)).Append(" top=")
                .Append(string.Join(",", top.OrderByDescending(p => p.Value).Take(TopCount).Select(p => p.Key + ":" + PerfGpu.F(p.Value, 2)).ToArray()))
                .Append(" layers=").Append(string.Join(",", layers.OrderByDescending(p => p.Value).Select(p => p.Key + ":" + layerCounts[p.Key] + "/" + PerfGpu.F(p.Value, 2)).ToArray()));
            PerfGpu.LastLine = line.ToString();
            Debug.Log(PerfGpu.LastLine);
        }
    }
}
