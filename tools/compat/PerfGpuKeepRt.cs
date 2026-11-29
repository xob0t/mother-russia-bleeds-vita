using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

// -mrb-gpu-keep-rt on|game (PerfGpu.cs; docs/perf.md, "The syringe's light and pulse"): the image effects' render
// textures kept in Unity's pool between bursts.
// With -mrb-gpu-bcg auto the main camera has no image effect in a normal frame, so it draws straight to the screen.
// A burst (CameraZoom.Pulse at every injection, sampling, explosion and mortar; a fatality's Blur; a death's Grayscale)
// turns effects on for a fraction of a second: the camera then renders into a temporary render texture, and each effect
// after the first needs one more. Unity's pool frees temporary render textures a few frames after their last use, so
// every burst creates them again, and on the PS Vita that costs about 150 ms for the first and 80 ms for the next
// (console, Level 1-1: a 155 ms frame with Blur or Fisheye alone, 235 ms with both, none without either).
// on: every frame, each descriptor seen in use is taken from the pool and given back (RenderTexture.GetTemporary,
// ReleaseTemporary), which counts as a use, so the textures stay. Nothing is drawn. The descriptors are learned: in
// each frame an image effect is enabled on the main camera (at most 240 such frames a run), the temporary render textures that exist (FindObjectsOfTypeAll,
// named ImageEffects Temp for the camera's chain, TempBuffer for the effects' own) are read, and each new size/depth/format/antialiasing is added (at most MaxKept, and
// MaxBytes in all). So the first burst after the boot still creates them; the ones after don't. MRB_GPU keep-rt lines:
// each learned descriptor. The memory stays taken: about 2 MB per 960x544 colour texture, 2 more with a depth buffer.
// game: the game's (the pool frees them). Off the PS Vita nothing runs unless asked.
namespace MrbCompat
{
    public static class PerfGpuKeepRt
    {
        const int MaxKept = 6;
        const long MaxBytes = 12L << 20;
        static bool on;
        static int learnBudget = 240;
        static readonly List<MonoBehaviour> behaviours = new List<MonoBehaviour>();
        static long bytes;

        struct Desc
        {
            public int width, height, depth, aa;
            public RenderTextureFormat format;
            public RenderTextureReadWrite readWrite;

            public string Text()
            {
                return width + "x" + height + " depth " + depth + " " + format + " " + readWrite + " aa " + aa;
            }
        }

        static readonly List<Desc> kept = new List<Desc>();
        static readonly List<RenderTexture> taken = new List<RenderTexture>();

        internal static void Apply(PerfGpu.Settings settings)
        {
            bool next = settings != null && settings.keepRt == "on";
            if (next == on) return;
            on = next;
            Debug.Log("MRB_GPU keep-rt " + (on ? "on" : "off") + ", " + kept.Count + " descriptors");
        }

        // PerfGpu.LateUpdate, once a frame.
        internal static void Tick(float now)
        {
            if (!on) return;
            // While an effect is on, the textures that exist are read every frame (bursts last a few frames), within a
            // budget of reads, so the search can't cost a frame for long.
            if (learnBudget > 0 && AnyEffect())
            {
                learnBudget--;
                Learn();
            }
            if (kept.Count == 0) return;
            try
            {
                // All taken before any is given back, so two of one descriptor stay two.
                for (int i = 0; i < kept.Count; i++)
                {
                    Desc d = kept[i];
                    taken.Add(RenderTexture.GetTemporary(d.width, d.height, d.depth, d.format, d.readWrite, d.aa));
                }
            }
            finally
            {
                foreach (RenderTexture rt in taken) RenderTexture.ReleaseTemporary(rt);
                taken.Clear();
            }
        }

        // An enabled behaviour with OnRenderImage on a camera that draws (the main camera's bursts).
        static bool AnyEffect()
        {
            Camera main = PerfCache.MainCamera();
            if (main == null) return false;
            main.GetComponents(behaviours);
            bool any = false;
            foreach (MonoBehaviour b in behaviours)
                if (b != null && b.enabled && PerfGpuProbe.IsEffect(b.GetType())) any = true;
            behaviours.Clear();
            return any;
        }

        static void Learn()
        {
            try
            {
                // Counts per descriptor this moment: the chain may hold two of one size.
                var now = new Dictionary<string, KeyValuePair<Desc, int>>();
                foreach (RenderTexture rt in Resources.FindObjectsOfTypeAll<RenderTexture>())
                {
                    if (rt == null || rt.name == null) continue;
                    // the camera's chain (ImageEffects Temp) and the effects' own (TempBuffer <n> <w>x<h>): both Unity's pool
                    if (!rt.name.StartsWith("TempBuffer", StringComparison.Ordinal) && !rt.name.StartsWith("ImageEffects", StringComparison.Ordinal)) continue;
                    Desc d = new Desc
                    {
                        width = rt.width, height = rt.height, depth = rt.depth, format = rt.format, aa = Mathf.Max(1, rt.antiAliasing),
                        readWrite = rt.sRGB ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear
                    };
                    string key = d.Text();
                    KeyValuePair<Desc, int> seen;
                    now[key] = now.TryGetValue(key, out seen) ? new KeyValuePair<Desc, int>(d, seen.Value + 1) : new KeyValuePair<Desc, int>(d, 1);
                }
                foreach (KeyValuePair<Desc, int> pair in now.Values)
                {
                    int have = 0;
                    foreach (Desc k in kept)
                        if (k.Text() == pair.Key.Text()) have++;
                    for (int i = have; i < pair.Value && kept.Count < MaxKept; i++)
                    {
                        Desc d = pair.Key;
                        long size = (long)d.width * d.height * (4 + (d.depth > 0 ? 4 : 0)) * d.aa;
                        if (bytes + size > MaxBytes) break;
                        bytes += size;
                        kept.Add(d);
                        Debug.Log("MRB_GPU keep-rt learned " + d.Text() + " (" + kept.Count + " kept, " + (bytes >> 10) + " KB)");
                    }
                }
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_GPU keep-rt learn failed: " + exception.Message);
            }
        }

        // For the heal test's line: the temporary render textures that exist now.
        internal static string Temps()
        {
            var s = new StringBuilder();
            int n = 0;
            foreach (RenderTexture rt in Resources.FindObjectsOfTypeAll<RenderTexture>())
            {
                if (rt == null) continue;
                if (n++ > 0) s.Append(',');
                s.Append((rt.name ?? "").Replace(' ', '_')).Append(':').Append(rt.width).Append('x').Append(rt.height).Append('d').Append(rt.depth)
                    .Append(rt.format).Append(rt.sRGB ? "s" : "").Append(rt.antiAliasing > 1 ? "aa" + rt.antiAliasing : "");
            }
            return n == 0 ? "none" : s.ToString();
        }
    }
}
