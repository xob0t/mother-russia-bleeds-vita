using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEngine;

// -mrb-probe <s>: what the frame draws, for docs/perf.md, every s seconds (FindObjectsOfType: some ms each, so
// those frames run long). Off unless given.
//   MRB_PROBE t= scene= particles=<alive in all systems> top=<system:count,...> renderers=<visible> sprites=<visible>
//             shaders=<shader:visible sprites,...> lights=<enabled point/spot/dir, important> cameras=<camera:effects>
namespace MrbCompat
{
    public class PerfProbe : MonoBehaviour
    {
        float every, next;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            string word = Platform.Value("-mrb-probe");
            float every;
            if (word == null || !float.TryParse(word, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out every) || every <= 0f)
                return;
            var host = new GameObject("MrbPerfProbe");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            host.AddComponent<PerfProbe>().every = every;
        }

        void Update()
        {
            float t = Time.realtimeSinceStartup;
            if (t < next) return;
            next = t + every;
            try
            {
                Log(t);
            }
            catch (Exception exception)
            {
                Debug.Log("MRB_PROBE failed: " + exception.Message);
            }
        }

        static void Log(float t)
        {
            var line = new StringBuilder("MRB_PROBE t=").Append(DiagFlags.F(t, 1)).Append(" scene=").Append(DiagHeartbeat.Name(DiagHeartbeat.Scene));
            int particles = 0;
            var systems = new List<KeyValuePair<string, int>>();
            foreach (ParticleSystem p in FindObjectsOfType<ParticleSystem>())
            {
                int n = p.particleCount;
                if (n == 0) continue;
                particles += n;
                systems.Add(new KeyValuePair<string, int>((p.transform.parent != null ? p.transform.parent.name + "/" : "") + p.name, n));
            }
            line.Append(" particles=").Append(particles).Append(" top=")
                .Append(string.Join(",", systems.OrderByDescending(s => s.Value).Take(5).Select(s => s.Key.Replace(' ', '_') + ":" + s.Value).ToArray()));
            int renderers = 0, sprites = 0;
            var shaders = new Dictionary<string, int>();
            foreach (Renderer r in FindObjectsOfType<Renderer>())
            {
                if (!r.enabled || !r.isVisible) continue;
                renderers++;
                if (!(r is SpriteRenderer)) continue;
                sprites++;
                Material m = r.sharedMaterial;
                string key = m == null || m.shader == null ? "-" : m.shader.name.Replace(' ', '_');
                int c;
                shaders.TryGetValue(key, out c);
                shaders[key] = c + 1;
            }
            line.Append(" renderers=").Append(renderers).Append(" sprites=").Append(sprites).Append(" shaders=")
                .Append(string.Join(",", shaders.OrderByDescending(s => s.Value).Take(6).Select(s => s.Key + ":" + s.Value).ToArray()));
            int point = 0, spot = 0, dir = 0, important = 0;
            foreach (Light l in FindObjectsOfType<Light>())
            {
                if (!l.isActiveAndEnabled || l.intensity <= 0f) continue;
                if (l.type == LightType.Point) point++;
                else if (l.type == LightType.Spot) spot++;
                else if (l.type == LightType.Directional) dir++;
                if (l.renderMode == LightRenderMode.ForcePixel) important++;
            }
            line.Append(" lights=").Append(point).Append("p/").Append(spot).Append("s/").Append(dir).Append("d important=").Append(important);
            int sources = 0, playing = 0, animators = 0, transforms = 0, colliders = 0;
            foreach (AudioSource a in FindObjectsOfType<AudioSource>())
            {
                if (!a.isActiveAndEnabled) continue;
                sources++;
                if (a.isPlaying) playing++;
            }
            foreach (Animator a in FindObjectsOfType<Animator>()) if (a.isActiveAndEnabled) animators++;
            transforms = FindObjectsOfType<Transform>().Length;
            foreach (Collider2D c in FindObjectsOfType<Collider2D>()) if (c.isActiveAndEnabled) colliders++;
            line.Append(" audio=").Append(sources).Append("/").Append(playing).Append(" animators=").Append(animators)
                .Append(" transforms=").Append(transforms).Append(" colliders2d=").Append(colliders);
            line.Append(" cameras=");
            foreach (Camera c in Camera.allCameras)
            {
                if (!c.isActiveAndEnabled) continue;
                var fx = c.GetComponents<MonoBehaviour>().Where(b => b.enabled && b.GetType().GetMethod("OnRenderImage",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic) != null).Select(b => b.GetType().Name).ToArray();
                line.Append(c.name.Replace(' ', '_')).Append(":").Append(fx.Length > 0 ? string.Join("+", fx) : "none").Append(";");
            }
            Debug.Log(line.ToString());
        }
    }
}
