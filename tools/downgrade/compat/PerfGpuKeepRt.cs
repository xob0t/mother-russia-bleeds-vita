using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

// -mrb-gpu-keep-rt on|game (PerfGpu.cs; docs/perf.md, "The syringe's light and pulse"): the image effects' render
// textures kept in Unity's pool between bursts.
// With -mrb-gpu-bcg auto the main camera has no image effect in a normal frame, so it draws straight to the screen.
// A burst (CameraZoom.Pulse at every injection, sampling, explosion and mortar; a fatality's Blur; a death's Grayscale)
// turns effects on for a fraction of a second: the camera then renders into a temporary render texture, and each effect
// after the first needs one more. Unity's pool frees temporary render textures a few frames after their last use, so
// every burst creates them again, and on the PS Vita that costs about 150 ms for the first and 80 ms for the next
// (console, Level 1-1: a 155 ms frame with Blur or Fisheye alone, 235 ms with both, none without either).
// on: every frame, each descriptor seen in use is taken from the pool and given back (RenderTexture.GetTemporary,
// ReleaseTemporary), which counts as a use, so the textures stay. Nothing is drawn.
// Learning: the main camera's set of enabled image effects (BrightnessContrastGamma with GAMMA off 100, AnalogTV with
// the CRT option, a pulse's Blur and Fisheye, ...) is checked every frame. When it changes to a set not learned yet, the
// temporary render textures that exist are read on its next two frames (after one and two renders with it;
// FindObjectsOfTypeAll, names ImageEffects Temp for the camera's chain and TempBuffer for the effects' own), each new
// size/depth/format/antialiasing is added, and the set counts as learned. So a GAMMA option or the CRT option, on in
// every frame, costs two reads, and each later set (a pulse on top of them) is learned at its first burst. Reading
// stops once MaxKept descriptors are kept, or after MaxSets sets. The first burst of each set still creates its
// textures; the ones after don't. A change of the camera's render size (-mrb-gpu-res, the screen) forgets everything
// and learns again; the descriptors let go aren't learned again until the next forget (the pool still holds them for
// a few frames, then frees them). MRB_GPU keep-rt lines: each read (ms, textures found), each
// learned descriptor with the bytes kept (by format: 4 bytes a pixel for ARGB32, 4 more for a 24-bit depth buffer),
// each forget.
// Holding: the textures are taken and given back only in a level, from 1 s after its play began (PerfFind.LevelEpoch:
// GameManager.InitStart; a checkpoint restart in the same scene keeps holding) while that scene stays active; never in
// the Menu or a load, so the pool frees them there and a load's low point doesn't carry them (MRB_GPU keep-rt let go).
// A load empties Unity's pool anyway; GetTemporary then hands back textures without memory (made at first use, which would be the next burst's
// stall), so each one is made again (RenderTexture.Create) when holding starts in the next level: MRB_GPU keep-rt made
// <n> textures again in <ms> (scene, free memory).
// While held: at most MaxKept descriptors and MaxBytes by the count above; the console's render targets take more than
// their pixels (about 15 MB of main memory and 2 MB of CDRAM for the 8.5 MB counted, docs/perf.md).
// game: the game's (the pool frees them). Off the PS Vita nothing runs unless asked.
namespace MrbCompat
{
    public static class PerfGpuKeepRt
    {
        const int MaxKept = 10, MaxSameDesc = 2, MaxSets = 32;
        const long MaxBytes = 20L << 20;
        static bool on;
        static readonly List<MonoBehaviour> behaviours = new List<MonoBehaviour>();
        static Camera sigCam;
        static int sigScanFrame = -1000;
        static MonoBehaviour[] sigEffects = new MonoBehaviour[0];
        static int[] sigHashes = new int[0];
        static int sigCount;
        static readonly HashSet<int> learnedSets = new HashSet<int>();
        static long bytes;
        static int signature, setFrames, viewKey, readFirst;
        // Holding: only in a level, from HoldAfter seconds after its play began (PerfFind.LevelEpoch: GameManager.InitStart,
        // checkpoint restarts too) and while that scene stays active; never in the Menu or a load.
        const float HoldAfter = 1f;
        static int heldEpoch = -1, heldScene = -1;
        static float epochAt;
        static bool levelScene, holding;

        delegate RenderTexture GetTempInternalFn(RenderTextureDescriptor desc);
        static GetTempInternalFn getTempInternal;
        static bool getTempInternalChecked;

        static RenderTexture GetTemporaryExact(RenderTextureDescriptor desc)
        {
            if (!getTempInternalChecked)
            {
                getTempInternalChecked = true;
                try
                {
                    MethodInfo mi = typeof(RenderTexture).GetMethod(
                        "GetTemporary_Internal",
                        BindingFlags.NonPublic | BindingFlags.Static,
                        null,
                        new Type[] { typeof(RenderTextureDescriptor) },
                        null);
                    if (mi != null)
                        getTempInternal = (GetTempInternalFn)Delegate.CreateDelegate(typeof(GetTempInternalFn), mi);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("MRB_GPU keep-rt internal bind failed: " + ex.Message);
                }
                Debug.Log("MRB_GPU keep-rt GetTemporary_Internal=" + (getTempInternal != null));
            }
            return getTempInternal != null ? getTempInternal(desc) : RenderTexture.GetTemporary(desc);
        }

        struct Desc
        {
            public RenderTextureDescriptor desc;
            public string key;

            public static Desc From(RenderTexture rt)
            {
                RenderTextureDescriptor rtd = rt.descriptor;
                if (rtd.msaaSamples < 1) rtd.msaaSamples = 1;
                string k = rtd.width + "x" + rtd.height + " depth " + rtd.depthBufferBits + " " + rtd.colorFormat +
                           (rtd.sRGB ? " sRGB" : " Linear") + " aa " + rtd.msaaSamples +
                           " flags " + ((int)rtd.flags).ToString("x") +
                           (rtd.memoryless != RenderTextureMemoryless.None ? " mem " + rtd.memoryless : "") +
                           (rtd.dimension != TextureDimension.Tex2D ? " dim " + rtd.dimension + "x" + rtd.volumeDepth : "") +
                           (rtd.shadowSamplingMode != ShadowSamplingMode.None ? " sh " + rtd.shadowSamplingMode : "") +
                           (rtd.vrUsage != VRTextureUsage.None ? " vr " + rtd.vrUsage : "");
                return new Desc { desc = rtd, key = k };
            }

            public string Text()
            {
                return key ?? "";
            }

            public long Bytes()
            {
                return (long)desc.width * desc.height * Mathf.Max(1, desc.msaaSamples) *
                       (PixelBytes(desc.colorFormat) + (desc.depthBufferBits >= 24 ? 4 : desc.depthBufferBits > 0 ? 2 : 0));
            }
        }

        static int PixelBytes(RenderTextureFormat format)
        {
            switch (format)
            {
                case RenderTextureFormat.ARGBFloat:
                    return 16;
                case RenderTextureFormat.ARGBHalf:
                    return 8;
                case RenderTextureFormat.RGB565:
                case RenderTextureFormat.ARGB4444:
                case RenderTextureFormat.ARGB1555:
                case RenderTextureFormat.RHalf:
                    return 2;
                case RenderTextureFormat.R8:
                    return 1;
                default:
                    return 4;
            }
        }

        static readonly List<Desc> kept = new List<Desc>();
        // The descriptors let go at the last forget: still in the pool for a few frames, so not learned again
        // until Unity's pool has evicted them (staleUntilFrame).
        static readonly HashSet<string> stale = new HashSet<string>();
        static int staleUntilFrame;
        static bool staleSkipped;
        static readonly List<RenderTexture> taken = new List<RenderTexture>();

        static void ClearStale()
        {
            stale.Clear();
            if (staleSkipped)
            {
                // Re-learn effect sets that saw a blacklisted descriptor before expiry.
                staleSkipped = false;
                learnedSets.Clear();
                signature = 0;
                setFrames = 0;
                readFirst = 0;
            }
        }

        internal static void Apply(PerfGpu.Settings settings)
        {
            bool next = settings != null && settings.keepRt == "on";
            if (next == on) return;
            on = next;
            Debug.Log("MRB_GPU keep-rt " + (on ? "on" : "off") + ", " + kept.Count + " descriptors, " + (bytes >> 10) + " KB");
        }

        // PerfGpu.LateUpdate, once a frame.
        internal static void Tick(float now)
        {
            if (!on) return;
            // Track level epoch unconditionally so HoldAfter elapses from level start (not from first burst learn).
            bool inLevel;
            bool hold = Holding(now, out inLevel);
            if (stale.Count > 0 && Time.frameCount >= staleUntilFrame) ClearStale();
            Camera main = inLevel ? PerfCache.MainCamera() : null;
            if (main != null)
            {
                int view = (main.pixelWidth * 4099 + main.pixelHeight) * 31 + Screen.width * 4099 + Screen.height;
                if (view != viewKey)
                {
                    if (viewKey != 0 && (kept.Count > 0 || learnedSets.Count > 0)) Forget(main);
                    else if (stale.Count > 0) ClearStale();
                    viewKey = view;
                }
                if (kept.Count < MaxKept && (learnedSets.Count < MaxSets || readFirst != 0))
                {
                    int set = Signature(main);
                    if (set != signature)
                    {
                        signature = set;
                        setFrames = 0;
                    }
                    else if (setFrames < 1000) setFrames++;
                    // A new set is read on its first frame and counts as learned at once (a set that lasts one frame is read
                    // once, not at each return), and read again on its second frame.
                    if (set != 0 &&
                        ((setFrames == 1 && learnedSets.Count < MaxSets && !learnedSets.Contains(set)) || (setFrames == 2 && readFirst == set)))
                    {
                        if (setFrames == 1)
                        {
                            learnedSets.Add(set);
                            readFirst = set;
                        }
                        else readFirst = 0;
                        Learn(set);
                    }
                }
            }
            if (kept.Count == 0 || !hold) return;
            int created = 0;
            long start = 0;
            try
            {
                // All taken before any is given back, so two of one descriptor stay two.
                for (int i = 0; i < kept.Count; i++)
                {
                    Desc d = kept[i];
                    RenderTexture rt = GetTemporaryExact(d.desc);
                    taken.Add(rt);
                    // A level load empties the pool, and GetTemporary gives a texture without its memory until it is
                    // first drawn into: the next burst would make it then. So it is made here, once the level runs.
                    if (!rt.IsCreated())
                    {
                        if (start == 0) start = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (rt.Create()) created++;
                    }
                }
            }
            finally
            {
                foreach (RenderTexture rt in taken) RenderTexture.ReleaseTemporary(rt);
                taken.Clear();
            }
            if (created > 0)
                Debug.Log("MRB_GPU keep-rt made " + created + " textures again in " +
                          ((System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("F1", CultureInfo.InvariantCulture) +
                          " ms (scene " + PerfGpu.SceneName() + ", free main " + DiagHeartbeat.Mb(DiagHeartbeat.Free(0)) + " MB, CDRAM " + DiagHeartbeat.Mb(DiagHeartbeat.Free(1)) + " MB)");
        }

        // In a level that has played HoldAfter seconds since its start or restart, in the scene it started in.
        static bool Holding(float now, out bool inLevel)
        {
            int epoch = PerfFind.LevelEpoch;
            int scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().buildIndex;  // no string a frame
            if (epoch != heldEpoch)
            {
                heldEpoch = epoch;
                // A checkpoint restart in the scene already held keeps holding; a new scene waits HoldAfter.
                if (!(holding && scene == heldScene))
                {
                    heldScene = scene;
                    epochAt = now;
                    string name = PerfGpu.SceneName();  // once a level start
                    levelScene = name != "Menu" && name != "Loading";
                }
            }
            inLevel = levelScene && scene == heldScene;
            bool next = inLevel && now - epochAt >= HoldAfter;
            if (next != holding)
            {
                holding = next;
                if (!holding && kept.Count > 0) Debug.Log("MRB_GPU keep-rt let go (" + PerfGpu.SceneName() + "): the pool frees " + kept.Count + " textures");
            }
            return holding;
        }

        static void Forget(Camera main)
        {
            Debug.Log("MRB_GPU keep-rt forget: render size now " + main.pixelWidth + "x" + main.pixelHeight + " (screen " + Screen.width + "x" + Screen.height +
                      "), " + kept.Count + " descriptors, " + (bytes >> 10) + " KB let go");
            stale.Clear();
            staleSkipped = false;
            foreach (Desc d in kept) stale.Add(d.Text());
            staleUntilFrame = Time.frameCount + 12;
            kept.Clear();
            learnedSets.Clear();
            bytes = 0;
            signature = 0;
            setFrames = 0;
            readFirst = 0;
        }

        // The main camera's enabled behaviours with OnRenderImage, as one number (0: none); caches the camera's
        // image-effect components and refreshes every 60 frames (or on camera change) instead of GetComponents every frame.
        static int Signature(Camera main)
        {
            int frame = Time.frameCount;
            if (!ReferenceEquals(main, sigCam) || frame - sigScanFrame >= 60)
            {
                sigCam = main;
                sigScanFrame = frame;
                behaviours.Clear();
                main.GetComponents(behaviours);
                int n = 0;
                if (sigEffects.Length < behaviours.Count)
                {
                    sigEffects = new MonoBehaviour[behaviours.Count];
                    sigHashes = new int[behaviours.Count];
                }
                for (int i = 0; i < behaviours.Count; i++)
                {
                    MonoBehaviour b = behaviours[i];
                    if (b == null) continue;
                    Type t = b.GetType();
                    if (!PerfGpuProbe.IsEffect(t)) continue;
                    int h = t.GetHashCode() * -1640531535;
                    sigEffects[n] = b;
                    sigHashes[n] = (h ^ (h >> 15)) | 1;
                    n++;
                }
                sigCount = n;
                behaviours.Clear();
            }
            int set = 0;
            for (int i = 0; i < sigCount; i++)
            {
                MonoBehaviour b = sigEffects[i];
                if (b != null && b.enabled) set += sigHashes[i];
            }
            return set;
        }

        static void Learn(int set)
        {
            try
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                if (stale.Count > 0 && Time.frameCount >= staleUntilFrame) ClearStale();
                // Counts per descriptor this moment: the chain may hold two of one size.
                var now = new Dictionary<string, KeyValuePair<Desc, int>>();
                int found = 0;
                foreach (RenderTexture rt in Resources.FindObjectsOfTypeAll<RenderTexture>())
                {
                    if (rt == null || rt.name == null) continue;
                    // the camera's chain (ImageEffects Temp) and the effects' own (TempBuffer <n> <w>x<h>): both Unity's pool
                    if (!rt.name.StartsWith("TempBuffer", StringComparison.Ordinal) && !rt.name.StartsWith("ImageEffects", StringComparison.Ordinal)) continue;
                    if (rt.width <= 0 || rt.height <= 0 || !rt.IsCreated()) continue;
                    found++;
                    Desc d = Desc.From(rt);
                    string key = d.Text();
                    if (stale.Contains(key)) { staleSkipped = true; continue; }
                    KeyValuePair<Desc, int> seen;
                    now[key] = now.TryGetValue(key, out seen) ? new KeyValuePair<Desc, int>(d, seen.Value + 1) : new KeyValuePair<Desc, int>(d, 1);
                }
                foreach (KeyValuePair<Desc, int> pair in now.Values)
                {
                    int have = 0;
                    foreach (Desc k in kept)
                        if (k.Text() == pair.Key.Text()) have++;
                    int target = pair.Value > MaxSameDesc ? MaxSameDesc : pair.Value;
                    for (int i = have; i < target && kept.Count < MaxKept; i++)
                    {
                        Desc d = pair.Key;
                        long size = d.Bytes();
                        if (bytes + size > MaxBytes) break;
                        bytes += size;
                        kept.Add(d);
                        Debug.Log("MRB_GPU keep-rt learned " + d.Text() + " (" + kept.Count + " kept, " + (bytes >> 10) + " KB)");
                    }
                }
                Debug.Log("MRB_GPU keep-rt read set " + set.ToString("x8") + " frame " + setFrames + ": " + found + " temporary textures, " +
                          watch.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture) + " ms, " + kept.Count + " kept, " + (bytes >> 10) + " KB");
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
