using System;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;

// -mrb-stall-sample <ms>: a sampling profiler of one sample, for a release player that has no profiler (docs/perf.md).
// Once a level has played -mrb-stall-after seconds (default 60), a watchdog thread waits for a frame whose
// "prerender" (the last LateUpdate to the first camera's cull, MRB_PHASES) is still running <ms> after this
// component's LateUpdate, and then crashes the player on purpose (a write to address 0 from the watchdog thread).
// The system's crash dump holds every thread's registers and stack, so the main thread (Unity_main_thread) and the
// render thread (UnityGfxDeviceWorker) are caught in the middle of that work; tools/perf_stack.py names their
// frames. MRB_STALL logs the moment. Debugging only: the run ends there.
//   -mrb-stall-from render   time from the first camera's cull instead, to catch the cameras' work
//   -mrb-stall-from fixed    time from this component's first FixedUpdate in a frame, to catch the fixed steps
//   -mrb-stall-from update   time from this component's Update to its LateUpdate, to catch the Update phase (the
//                            game's Updates, coroutines and Animators)
//   -mrb-stall-from loading  time from a camera's cull on the loading screen (active scene Loading, after
//                            -mrb-stall-after seconds since the start, default 60) to the next Update, to catch the
//                            loading screen's long frames
namespace MrbCompat
{
    public class PerfStall : MonoBehaviour
    {
        static volatile int armedFrame = -1, passedFrame = -1;
        static long armedTicks;
        static float waitMs, after;
        static bool fromRender, fromFixed, fromUpdate, fromLoading;
        int fixedFrame = -1;
        static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        float levelStart = -1f;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            string word = Platform.Value("-mrb-stall-sample");
            if (word == null || !float.TryParse(word, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out waitMs)) return;
            after = DiagFlags.Number("-mrb-stall-after", 60f);
            fromRender = Platform.Value("-mrb-stall-from") == "render";
            fromFixed = Platform.Value("-mrb-stall-from") == "fixed";
            fromUpdate = Platform.Value("-mrb-stall-from") == "update";
            fromLoading = Platform.Value("-mrb-stall-from") == "loading";
            var host = new GameObject("MrbPerfStall");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            host.AddComponent<PerfStall>();
            if (fromFixed) { }
            else if (fromLoading) Camera.onPreCull += ArmLoading;
            else if (fromRender)
            {
                Camera.onPreCull += Arm;
                Camera.onPostRender += Passed;
            }
            else Camera.onPreCull += Passed;
            new Thread(Watch) { IsBackground = true, Name = "MrbStall" }.Start();
            Debug.Log("MRB_STALL armed: " + waitMs + " ms into " + (fromLoading ? "a loading screen frame" : fromRender ? "the cameras" : fromFixed ? "the fixed steps" : fromUpdate ? "the Update phase" : "prerender") + ", after " + after + " s of a level");
        }

        bool Ready()
        {
            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            if (scene == "Menu" || scene == "Loading" || Camera.main == null) { levelStart = -1f; return false; }
            if (levelStart < 0f) levelStart = Time.realtimeSinceStartup;
            return Time.realtimeSinceStartup - levelStart >= after;
        }

        void FixedUpdate()
        {
            if (!fromFixed || fixedFrame == Time.frameCount || !Ready()) return;
            fixedFrame = Time.frameCount;
            armedTicks = clock.ElapsedTicks;
            armedFrame = Time.frameCount;
        }

        void Update()
        {
            if (fromFixed || fromLoading) passedFrame = Time.frameCount;
            if (fromUpdate && Ready())
            {
                armedTicks = clock.ElapsedTicks;
                armedFrame = Time.frameCount;
            }
        }

        void LateUpdate()
        {
            if (fromUpdate)
            {
                passedFrame = Time.frameCount;
                return;
            }
            if (fromRender || fromFixed || fromLoading || !Ready()) return;
            armedTicks = clock.ElapsedTicks;
            armedFrame = Time.frameCount;
        }

        static void Arm(Camera camera)
        {
            if (armedFrame == Time.frameCount || Camera.main == null || camera != Camera.main) return;
            armedTicks = clock.ElapsedTicks;
            armedFrame = Time.frameCount;
        }

        static void ArmLoading(Camera camera)
        {
            if (armedFrame == Time.frameCount || Time.realtimeSinceStartup < after) return;
            if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "Loading") return;
            armedTicks = clock.ElapsedTicks;
            armedFrame = Time.frameCount;
        }

        static void Passed(Camera camera)
        {
            passedFrame = Time.frameCount;
        }

        static void Watch()
        {
            double perMs = System.Diagnostics.Stopwatch.Frequency / 1000.0;
            while (true)
            {
                Thread.Sleep(1);
                int frame = armedFrame;
                if (frame < 0 || passedFrame >= frame) continue;
                if ((clock.ElapsedTicks - armedTicks) / perMs < waitMs) continue;
                if (passedFrame >= frame || armedFrame != frame) continue;
                // At once: the main thread must still be in the middle of it (the log line may not reach the file).
                Debug.Log("MRB_STALL sampling frame " + frame);
                Marshal.WriteInt32(IntPtr.Zero, 0);
            }
        }
    }
}
