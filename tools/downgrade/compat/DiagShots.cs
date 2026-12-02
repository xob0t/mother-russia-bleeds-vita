using System;
using System.Collections;
using System.IO;
using System.Linq;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

// Screenshots of a run.
//   -mrb-shots <s>                   one every s seconds, <dir>/t<seconds>-<scene>.png (a word that isn't a number
//                                    is MenuTest's -mrb-shots <dir> instead)
//   -mrb-sweep-shots                 with -mrb-sweep, one as each scene's time ends, <dir>/sweep-<index>-<scene>.png
//   -mrb-shots-dir <dir>             where (default ux0:data/MRB/shots on the PS Vita, mrb-shots in the working
//                                    directory elsewhere)
//   -mrb-shot-method capture|read|cameras
//                                    capture: Application.CaptureScreenshot (the default off the PS Vita);
//                                    read: the finished frame read back at WaitForEndOfFrame (ReadPixels) and written
//                                    as a PNG by MrbCompat (the PS Vita's default, as huntdown-vita's console shots);
//                                    cameras: every enabled camera rendered again, in depth order, into a render
//                                    texture that is read back (no overlay canvases)
// Each shot logs MRB_SHOT <path> (with read and cameras, its ms: the PNG encode is some 100s of ms on the PS Vita).
// In Vita3K all three write black 960x544 PNGs (the emulator gives no rendered pixels back); its own `vita3k shot`
// screenshots are the ones to use there. On the console they are untested with this player (5.3).
namespace MrbCompat
{
    public static class DiagShots
    {
        static float every = -1f, last;
        static string folder, method;
        static bool perLevel;

        internal static void Install()
        {
            every = DiagFlags.Number("-mrb-shots", -1f);
            // If a 2nd non-flag word follows "-mrb-shots <n>" (vitakit drive.py syntax: "-mrb-shots 20 shot"),
            // kit's Diag.cs handles the series shots so drive.py fetches them without double captures.
            string[] args = Platform.Args;
            int idx = Array.IndexOf(args, "-mrb-shots");
            if (every > 0f && idx >= 0 && idx + 2 < args.Length && !args[idx + 2].StartsWith("-"))
                every = -1f;
            perLevel = DiagFlags.Has("-mrb-sweep-shots");
            if (every <= 0f && !perLevel) return;
            Folder();
            method = DiagFlags.Value("-mrb-shot-method") ?? (Platform.Vita ? "read" : "capture");
            last = Time.realtimeSinceStartup;
            Debug.Log("MRB_SHOT to " + folder + (every > 0f ? " every " + every + " s" : "") + (perLevel ? ", one per swept scene" : "") + " by " + method);
        }

        static string Folder()
        {
            if (folder != null) return folder;
            folder = DiagFlags.Value("-mrb-shots-dir") ?? (Platform.Vita ? Platform.DataFolder + "/shots" : "mrb-shots");
            if (!Platform.Vita) folder = Path.GetFullPath(folder);  // the PC player's capture doesn't write relative paths where expected
            Directory.CreateDirectory(folder);
            return folder;
        }

        internal static void Update()
        {
            if (every <= 0f) return;
            float now = Time.realtimeSinceStartup;
            if (now - last < every) return;
            last = now;
            Take("t" + ((int)now).ToString("D4") + "-" + DiagHeartbeat.Name(DiagHeartbeat.Scene));
        }

        internal static void LevelDone(string scene)
        {
            if (perLevel) Take("sweep-" + DiagLevels.Index(scene).ToString("D2") + "-" + DiagHeartbeat.Name(scene));
        }

        public static void Take(string name)
        {
            Take(name, method ?? (Platform.Vita ? "read" : "capture"));
        }

        public static void Take(string name, string how)
        {
            string path = Folder() + "/" + name + ".png";
            if (how == "capture" || DiagHeartbeat.Runner == null)
            {
                ScreenCapture.CaptureScreenshot(path);
                Debug.Log("MRB_SHOT " + path);
            }
            else DiagHeartbeat.Runner.StartCoroutine(Read(path, how == "cameras"));
        }

        static IEnumerator Read(string path, bool cameras)
        {
            yield return new WaitForEndOfFrame();
            var watch = Stopwatch.StartNew();
            int width = Screen.width, height = Screen.height;
            var picture = new Texture2D(width, height, TextureFormat.RGB24, false);
            RenderTexture target = null, active = RenderTexture.active;
            try
            {
                if (cameras)
                {
                    target = RenderTexture.GetTemporary(width, height, 24);
                    foreach (Camera camera in Camera.allCameras.Where(c => c.targetTexture == null).OrderBy(c => c.depth))
                    {
                        camera.targetTexture = target;
                        camera.Render();
                        camera.targetTexture = null;
                    }
                    RenderTexture.active = target;
                }
                picture.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                if (!Platform.Vita) picture.Apply(false);
                File.WriteAllBytes(path, ImageConversion.EncodeToPNG(picture));
                Debug.Log("MRB_SHOT " + path + " ms=" + DiagFlags.F(watch.Elapsed.TotalMilliseconds, 0));
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_SHOT " + path + " failed: " + exception.Message);
            }
            RenderTexture.active = active;
            if (target != null) RenderTexture.ReleaseTemporary(target);
            UnityEngine.Object.Destroy(picture);
        }
    }
}
