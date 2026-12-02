using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;
using Stopwatch = System.Diagnostics.Stopwatch;

// The harness's one object (MrbDiag, kept across scenes), made by DiagFlags.Install when a flag asks for it.
// Each frame it measures the frame by the wall clock and runs the other parts (DiagLevels, DiagShots,
// DiagPhases). Lines in the log (ux0:data/MRB/log.txt on the PS Vita):
//   MRB_HB t=<s> scene=<name> fps= ms_avg= ms_max= frames_over_16.7= gc_count= mono_heap= used_heap= free_main=
//          free_cdram= free_phys=     every -mrb-heartbeat seconds. Frame times are wall-clock ms between Updates;
//          frames_over_16.7 counts frames over 17.7 ms (a missed 60 Hz vsync, with 1 ms of jitter allowed);
//          gc_count is collections since the last line; sizes in MB: mono_heap Profiler.GetMonoHeapSize,
//          used_heap GC.GetTotalMemory, free_* UnityEngine.PSVita.Diagnostics' GetFreeMemoryLPDDR, CDRAM and
//          PHYSCONT (the PS Vita only; -1 elsewhere).
//   MRB_HITCH t= scene= ms= loading=0|1      a frame over 100 ms (loading=1 while a scene loads)
//   MRB_CENSUS ...                            with -mrb-census, at each heartbeat: active objects counted
// Off: nothing (no object exists).
namespace MrbCompat
{
    public class DiagHeartbeat : MonoBehaviour
    {
        public const float HitchMs = 100f, OverMs = 1000f / 60f + 1f;

        static DiagHeartbeat runner;
        static MethodInfo[] freeMemory;  // LPDDR, CDRAM, PHYSCONT; null entries where missing
        static float lastMemAt = -100f;
        static long cachedMonoHeap, cachedUsedHeap, cachedMain = -1, cachedCdram = -1, cachedPhys = -1;

        // PSVita.Diagnostics.GetFreeMemory* walks kernel allocators (~30 ms on real Vita); cache readings for 4 s
        // so heartbeat + sweep sampling don't stall every second during benchmarks (force=true on sweep finish).
        static void RefreshMemory(bool force)
        {
            float now = Time.realtimeSinceStartup;
            if (!force && now - lastMemAt < 4f) return;
            lastMemAt = now;
            cachedMonoHeap = MonoHeap();
            cachedUsedHeap = GC.GetTotalMemory(false);
            cachedMain = Free(0);
            cachedCdram = Free(1);
            cachedPhys = Free(2);
        }

        // A run of frames (since the last heartbeat, or one level of a sweep).
        public class Frames
        {
            public int Count, Over, Hitches, Collections;
            public double SumMs, MaxMs;
            public readonly int[] Histogram = new int[256];  // 1 ms buckets, the last one 255 ms and more
            public long MonoHeapMax, UsedHeapMax;
            public long FreeMainMin = long.MaxValue, FreeCdramMin = long.MaxValue, FreePhysMin = long.MaxValue;

            public void Add(double ms)
            {
                Count++;
                SumMs += ms;
                if (ms > MaxMs) MaxMs = ms;
                if (ms > OverMs) Over++;
                if (ms > HitchMs) Hitches++;
                Histogram[Math.Min(255, Math.Max(0, (int)ms))]++;
            }

            public void Sample(bool force = false)
            {
                RefreshMemory(force);
                MonoHeapMax = Math.Max(MonoHeapMax, cachedMonoHeap);
                UsedHeapMax = Math.Max(UsedHeapMax, cachedUsedHeap);
                if (cachedMain >= 0) FreeMainMin = Math.Min(FreeMainMin, cachedMain);
                if (cachedCdram >= 0) FreeCdramMin = Math.Min(FreeCdramMin, cachedCdram);
                if (cachedPhys >= 0) FreePhysMin = Math.Min(FreePhysMin, cachedPhys);
            }

            // The frame time that p of the frames don't exceed (1 ms resolution).
            public int Percentile(double p)
            {
                int wanted = (int)Math.Ceiling(Count * p), seen = 0;
                for (int i = 0; i < Histogram.Length; i++)
                {
                    seen += Histogram[i];
                    if (seen >= wanted && wanted > 0) return i + 1;
                }
                return 0;
            }

            public double Fps
            {
                get { return SumMs > 0 ? Count * 1000.0 / SumMs : 0; }
            }
        }

        float heartbeat, quitAfter, census, started, lastBeat;
        double lastFrame = -1;
        int lastCollections;
        Frames beat = new Frames();
        readonly Stopwatch clock = Stopwatch.StartNew();

        public static DiagHeartbeat Runner
        {
            get { return runner; }
        }

        internal static void Start()
        {
            if (runner != null) return;
            var host = new GameObject("MrbDiag");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            runner = host.AddComponent<DiagHeartbeat>();
        }

        void Awake()
        {
            heartbeat = DiagFlags.Number("-mrb-heartbeat", 0f);
            quitAfter = DiagFlags.Number("-mrb-quit-after", -1f);
            census = DiagFlags.Has("-mrb-census") ? Math.Max(heartbeat, 5f) : 0f;
            started = lastBeat = Time.realtimeSinceStartup;
            lastCollections = GC.CollectionCount(0);
            freeMemory = FindFreeMemory();
            if (DiagFlags.Has("-mrb-god")) DiagLevels.ApplyGod();
            // -mrb-fps <n>: the frame rate capped at n (vSyncCount 0, targetFrameRate n), for PC runs at an
            // emulator's or a console's pace (Vita3K plays the levels at 3-30 fps).
            int fps = (int)DiagFlags.Number("-mrb-fps", 0f);
            if (fps > 0)
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = fps;
            }
            Guard("phases", DiagPhases.Install);
            Guard("exc-trace", DiagThrown.Install);
            Guard("levels", DiagLevels.Install);
            Guard("shots", DiagShots.Install);
            Guard("scene", DiagScene.Install);
            Guard("corpses", DiagCorpses.Install);
            StartCoroutine(EndOfFrames());
            Debug.Log("MRB_DIAG running: heartbeat=" + heartbeat + " s, free memory readers " +
                      (freeMemory.Any(m => m != null) ? "PSVita.Diagnostics" : "none (not the PS Vita)"));
        }

        static void Guard(string part, Action install)
        {
            try
            {
                install();
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_DIAG " + part + " failed to start: " + exception);
            }
        }

        // UnityEngine.PSVita.Diagnostics' readers through the game assembly's MrbDiagVita (rewriter/DiagPasses.cs,
        // AddVitaMemoryReaders), which keeps them from the player build's stripping; UnityEngine's own as a fallback.
        static MethodInfo[] FindFreeMemory()
        {
            var found = new MethodInfo[3];
            if (!Platform.Vita) return found;
            string[] memories = { "LPDDR", "CDRAM", "PHYSCONT" };
            foreach (System.Reflection.Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type readers = null, engine = null;
                try
                {
                    readers = assembly.GetType("MrbDiagVita", false);
                    engine = assembly.GetType("UnityEngine.PSVita.Diagnostics", false);
                }
                catch (Exception)
                {
                }
                for (int i = 0; i < memories.Length; i++)
                {
                    if (found[i] != null) continue;
                    if (readers != null) found[i] = readers.GetMethod("Free" + memories[i], BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                    if (found[i] == null && engine != null)
                        found[i] = engine.GetMethod("GetFreeMemory" + memories[i], BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                }
            }
            return found;
        }

        // Free bytes of main memory (0), CDRAM (1), physically contiguous memory (2); -1 where unknown.
        public static long Free(int which)
        {
            if (freeMemory == null) freeMemory = FindFreeMemory();  // VitaMemory reads before the harness starts
            MethodInfo method = freeMemory[which];
            if (method == null) return -1;
            try
            {
                return Convert.ToInt64(method.Invoke(null, null));
            }
            catch (Exception)
            {
                return -1;
            }
        }

        public static long MonoHeap()
        {
            return UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong();
        }

        public static string Mb(long bytes)
        {
            return bytes < 0 || bytes == long.MaxValue ? "-1" : DiagFlags.F(bytes / 1048576.0, 1);
        }

        public static string Scene
        {
            get { return DiagLevels.Scene ?? SceneManager.GetActiveScene().name; }
        }

        static readonly int costUpdate = PerfCost.Id("DiagHeartbeat.Update");

        void Update()
        {
            long costStart = PerfCost.Start();
            try { UpdateTimed(); }
            finally { PerfCost.Stop(costUpdate, costStart); }
        }

        void UpdateTimed()
        {
            double now = clock.Elapsed.TotalMilliseconds;
            if (lastFrame >= 0)
            {
                double ms = now - lastFrame;
                beat.Add(ms);
                DiagLevels.Frame(ms);
                if (ms > HitchMs)
                    Debug.Log("MRB_HITCH t=" + DiagFlags.F(Time.realtimeSinceStartup, 1) + " scene=" + Name(Scene) + " ms=" + DiagFlags.F(ms, 0) +
                              " loading=" + (DiagLevels.Loading ? 1 : 0));
            }
            lastFrame = now;
            float t = Time.realtimeSinceStartup;
            if (heartbeat > 0f && t - lastBeat >= heartbeat) Beat(t);
            DiagLevels.Update();
            DiagShots.Update();
            DiagAutoplay.Update();
            DiagThrown.Flush();
            DiagScene.Update();
            DiagPivot.Update();
            DiagCinematics.Update();
            if (quitAfter > 0f && t - started >= quitAfter)
            {
                quitAfter = -1f;
                Debug.Log("MRB_DIAG quitting after " + DiagFlags.F(t - started, 0) + " s");
                Application.Quit();
            }
        }

        IEnumerator EndOfFrames()
        {
            var end = new WaitForEndOfFrame();
            while (true)
            {
                yield return end;
                DiagPhases.EndOfFrame();
                DiagThrown.EndOfFrame();
                DiagCorpses.EndOfFrame();
            }
        }

        void Beat(float t)
        {
            beat.Sample();
            int collections = GC.CollectionCount(0);
            var line = new StringBuilder("MRB_HB t=").Append(DiagFlags.F(t, 1))
                .Append(" scene=").Append(Name(Scene))
                .Append(" fps=").Append(DiagFlags.F(beat.Fps, 1))
                .Append(" ms_avg=").Append(DiagFlags.F(beat.Count > 0 ? beat.SumMs / beat.Count : 0, 2))
                .Append(" ms_max=").Append(DiagFlags.F(beat.MaxMs, 1))
                .Append(" frames_over_16.7=").Append(beat.Over)
                .Append(" gc_count=").Append(collections - lastCollections)
                .Append(" mono_heap=").Append(Mb(beat.MonoHeapMax))
                .Append(" used_heap=").Append(Mb(beat.UsedHeapMax))
                .Append(" free_main=").Append(Mb(beat.FreeMainMin))
                .Append(" free_cdram=").Append(Mb(beat.FreeCdramMin))
                .Append(" free_phys=").Append(Mb(beat.FreePhysMin));
            Debug.Log(line.ToString());
            string phases = DiagPhases.Report();
            if (phases != null) Debug.Log(phases);
            if (census > 0f) DiagCensus.Log(t);
            lastCollections = collections;
            lastBeat = t;
            beat = new Frames();
        }

        // A scene name as one word for the log's key=value lines.
        public static string Name(string scene)
        {
            return string.IsNullOrEmpty(scene) ? "-" : scene.Replace(' ', '_');
        }
    }

    // -mrb-census: what a frame is made of, counted at each heartbeat (FindObjectsOfType: some ms each).
    public static class DiagCensus
    {
        public static void Log(float t)
        {
            int sprites = 0, visible = 0, animators = 0, playing = 0, particles = 0, emitting = 0, bodies = 0, awake = 0, lights = 0, cameras = 0, canvases = 0;
            foreach (SpriteRenderer s in UnityEngine.Object.FindObjectsOfType<SpriteRenderer>())
            {
                if (!s.enabled) continue;
                sprites++;
                if (s.isVisible) visible++;
            }
            foreach (Animator a in UnityEngine.Object.FindObjectsOfType<Animator>())
            {
                if (!a.isActiveAndEnabled) continue;
                animators++;
                if (a.speed > 0f && a.runtimeAnimatorController != null) playing++;
            }
            foreach (ParticleSystem p in UnityEngine.Object.FindObjectsOfType<ParticleSystem>())
            {
                particles++;
                if (p.isPlaying && p.particleCount > 0) emitting++;
            }
            foreach (Rigidbody2D b in UnityEngine.Object.FindObjectsOfType<Rigidbody2D>())
            {
                bodies++;
                if (!b.IsSleeping()) awake++;
            }
            foreach (Light l in UnityEngine.Object.FindObjectsOfType<Light>()) if (l.isActiveAndEnabled) lights++;
            foreach (Camera c in Camera.allCameras) if (c.isActiveAndEnabled) cameras++;
            foreach (Canvas c in UnityEngine.Object.FindObjectsOfType<Canvas>()) if (c.isActiveAndEnabled && c.isRootCanvas) canvases++;
            Debug.Log("MRB_CENSUS t=" + DiagFlags.F(t, 1) + " scene=" + DiagHeartbeat.Name(DiagHeartbeat.Scene) + " sprites=" + sprites + " visible=" + visible +
                      " animators=" + animators + " playing=" + playing + " particle_systems=" + particles + " emitting=" + emitting +
                      " rigidbodies2d=" + bodies + " awake=" + awake + " lights=" + lights + " cameras=" + cameras + " canvases=" + canvases +
                      " behaviours=" + UnityEngine.Object.FindObjectsOfType<MonoBehaviour>().Length);
        }
    }
}
