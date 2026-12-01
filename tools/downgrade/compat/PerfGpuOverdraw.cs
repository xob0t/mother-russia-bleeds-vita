using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

// -mrb-gpu-overdraw [<s>] (docs/gpu.md): a debug view of overdraw. Every Renderer (sprites, particles, meshes) draws
// with a counting material instead of its own: one pass, no depth test, additive, 8/255 per draw in every channel, so
// a pixel's grey level / 8 is the number of draws that covered it (31 at most before it saturates). Each draw counts
// once: the lit shaders' extra ForwardAdd passes aren't counted. Root canvases are switched off (the HUD and the menus
// aren't counted), or with -mrb-gpu-overdraw-ui every UI Graphic draws with the counting material too. Screenshots (-mrb-shots) then show it; with s, every s seconds the frame is read back and an
// MRB_GPU_OVERDRAW line gives the mean, the percentiles and the histogram of the count.
// The counting material: on the PS Vita the translated Sprites/Default carries a counting SubShader at LOD 100
// (tools/shaders/vita_gpu.py), chosen with Shader.maximumLOD; elsewhere (the PC copy) Unity's Hidden/Internal-Colored.
namespace MrbCompat
{
    public static class PerfGpuOverdraw
    {
        public const int CountLod = 100;
        const string Tag = "MrbOverdraw";
        const string FixedFunction =
            "Shader \"Hidden/MRB/Overdraw\" { SubShader { Tags { \"Queue\"=\"Transparent\" \"MrbOverdraw\"=\"1\" } Pass { ZWrite Off ZTest Always Cull Off " +
            "Lighting Off Fog { Mode Off } Blend One One Color (0.0313726,0.0313726,0.0313726,0.0313726) } } }";

        static Material count;
        static Shader lowered;  // the Sprites/Default whose maximumLOD was lowered
        static bool on, failed;
        static float nextScan, nextStats;
        static readonly Dictionary<int, KeyValuePair<Renderer, Material[]>> originals = new Dictionary<int, KeyValuePair<Renderer, Material[]>>();
        static readonly List<Canvas> canvases = new List<Canvas>();
        static readonly Dictionary<int, KeyValuePair<UnityEngine.UI.Graphic, Material>> graphics = new Dictionary<int, KeyValuePair<UnityEngine.UI.Graphic, Material>>();
        static readonly Dictionary<int, Material[]> arrays = new Dictionary<int, Material[]>();

        internal static void SceneLoaded()
        {
            originals.Clear();
            canvases.Clear();
            graphics.Clear();
            nextScan = 0f;
        }

        internal static void Update(MonoBehaviour runner, PerfGpu.Settings settings)
        {
            bool wanted = settings != null && settings.overdraw >= 0f && !failed;
            if (!wanted)
            {
                if (on) Stop();
                return;
            }
            if (!on && !Start()) return;
            float now = Time.realtimeSinceStartup;
            if (now >= nextScan)
            {
                nextScan = now + 0.5f;
                Swap(settings.overdrawUi, settings.overdrawOnly);
            }
            if (settings.overdraw > 0f && now >= nextStats)
            {
                nextStats = now + settings.overdraw;
                runner.StartCoroutine(Stats());
            }
        }

        static bool Start()
        {
            count = CountingMaterial();
            if (count == null)
            {
                failed = true;
                Debug.LogWarning("MRB_GPU overdraw: no counting material");
                return false;
            }
            on = true;
            nextScan = 0f;
            Debug.Log("MRB_GPU overdraw on (" + count.shader.name + ")");
            return true;
        }

        static Material CountingMaterial()
        {
            if (Platform.Vita)
            {
                foreach (Shader shader in Resources.FindObjectsOfTypeAll<Shader>())
                {
                    if (shader.name != "Sprites/Default") continue;
                    int before = shader.maximumLOD;
                    shader.maximumLOD = CountLod;
                    Material m = new Material(shader);
                    if (m.GetTag(Tag, false) == "1")
                    {
                        m.hideFlags = HideFlags.HideAndDontSave;
                        lowered = shader;
                        return m;
                    }
                    shader.maximumLOD = before;
                    UnityEngine.Object.Destroy(m);
                }
                return null;
            }
            // Off the PS Vita (the PC copy, whose shaders are the game's): Unity's Hidden/Internal-Colored (the GL
            // drawing shader, vertex colour times _Color, blend factors as properties). Sprites have white vertex colours,
            // so they count exactly; tinted particles count less. A fixed-function shader from source drew magenta there.
            Shader colored = Shader.Find("Hidden/Internal-Colored");
            Material m2;
            if (colored != null)
            {
                m2 = new Material(colored);
                m2.SetColor("_Color", new Color(8f / 255f, 8f / 255f, 8f / 255f, 8f / 255f));
                m2.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.One);
                m2.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.One);
                m2.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
                m2.SetInt("_ZWrite", 0);
                m2.SetInt("_ZTest", (int)UnityEngine.Rendering.CompareFunction.Always);
            }
            else
            {
#pragma warning disable 618
                m2 = new Material(FixedFunction);
#pragma warning restore 618
            }
            m2.hideFlags = HideFlags.HideAndDontSave;
            return m2;
        }

        static Material[] Array(int length)
        {
            Material[] array;
            if (!arrays.TryGetValue(length, out array))
            {
                array = new Material[length];
                for (int i = 0; i < length; i++) array[i] = count;
                arrays[length] = array;
            }
            return array;
        }

        static void Swap(bool ui, string[] only)
        {
            int swapped = 0;
            foreach (Renderer r in UnityEngine.Object.FindObjectsOfType<Renderer>())
            {
                Material[] current = r.sharedMaterials;
                if (current.Length == 0 || (current.Length > 0 && current[0] == count)) continue;
                if (only != null)
                {
                    Material first = current[0];
                    string shader = first != null && first.shader != null ? first.shader.name : "";
                    if (!PerfGpu.ContainsAny(shader, only) && !PerfGpu.ContainsAny(r.name, only)) continue;
                }
                originals[r.GetInstanceID()] = new KeyValuePair<Renderer, Material[]>(r, current);
                r.sharedMaterials = Array(current.Length);
                swapped++;
            }
            if (only != null) { }
            else if (ui)
            {
                foreach (UnityEngine.UI.Graphic g in UnityEngine.Object.FindObjectsOfType<UnityEngine.UI.Graphic>())
                {
                    if (g.material == count) continue;
                    graphics[g.GetInstanceID()] = new KeyValuePair<UnityEngine.UI.Graphic, Material>(g, g.material);
                    g.material = count;
                }
            }
            else
            {
                foreach (Canvas canvas in UnityEngine.Object.FindObjectsOfType<Canvas>())
                {
                    if (!canvas.isRootCanvas || !canvas.enabled) continue;
                    canvas.enabled = false;
                    canvases.Add(canvas);
                }
            }
            if (swapped > 0) Debug.Log("MRB_GPU overdraw: " + swapped + " more renderers counting (" + originals.Count + " in all)");
        }

        static void Stop()
        {
            on = false;
            foreach (KeyValuePair<Renderer, Material[]> pair in originals.Values)
                if (pair.Key != null) pair.Key.sharedMaterials = pair.Value;
            originals.Clear();
            foreach (Canvas canvas in canvases)
                if (canvas != null) canvas.enabled = true;
            canvases.Clear();
            foreach (KeyValuePair<UnityEngine.UI.Graphic, Material> pair in graphics.Values)
                if (pair.Key != null) pair.Key.material = pair.Value;
            graphics.Clear();
            if (lowered != null) lowered.maximumLOD = -1;
            lowered = null;
            arrays.Clear();
            if (count != null) UnityEngine.Object.Destroy(count);
            count = null;
            Debug.Log("MRB_GPU overdraw off");
        }

        static IEnumerator Stats()
        {
            yield return new WaitForEndOfFrame();
            int width = Screen.width, height = Screen.height;
            Texture2D picture = new Texture2D(width, height, TextureFormat.RGB24, false);
            try
            {
                picture.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                picture.Apply(false);
                Color32[] pixels = picture.GetPixels32();
                int[] histogram = new int[33];
                long sum = 0;
                foreach (Color32 c in pixels)
                {
                    int layers = (c.r + 4) >> 3;
                    if (layers > 32) layers = 32;
                    histogram[layers]++;
                    sum += layers;
                }
                StringBuilder line = new StringBuilder("MRB_GPU_OVERDRAW t=").Append(PerfGpu.F(Time.realtimeSinceStartup, 1))
                    .Append(" scene=").Append(PerfGpu.SceneName())
                    .Append(" mean=").Append(PerfGpu.F((double)sum / pixels.Length, 2));
                int[] marks = { 50, 90, 99 };
                foreach (int mark in marks) line.Append(" p").Append(mark).Append("=").Append(Percentile(histogram, pixels.Length, mark));
                line.Append(" hist=");
                for (int i = 0; i < histogram.Length; i++)
                    if (histogram[i] > 0) line.Append(i).Append(":").Append(PerfGpu.F(100.0 * histogram[i] / pixels.Length, 1)).Append(",");
                PerfGpu.LastLine = line.ToString().TrimEnd(',');
                Debug.Log(PerfGpu.LastLine);
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_GPU_OVERDRAW failed: " + exception.Message);
            }
            UnityEngine.Object.Destroy(picture);
        }

        static int Percentile(int[] histogram, int total, int percent)
        {
            long wanted = (long)total * percent / 100, seen = 0;
            for (int i = 0; i < histogram.Length; i++)
            {
                seen += histogram[i];
                if (seen >= wanted) return i;
            }
            return histogram.Length - 1;
        }
    }
}
