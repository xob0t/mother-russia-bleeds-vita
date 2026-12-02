using UnityEngine;

// Game checks that need not run every frame (docs/perf.md).
//   SpriteManager.Update: each frame, for every decor sprite not yet shown (all of a level's scenery ahead), the
//   game reads its Renderer's bounds, finds Camera.main and projects it, to show it once it is within two screens
//   ahead: 0.5-1.7 ms of each frame on the console. With the rewriter's HookDecorCheck (PerfPasses.cs) it starts
//   with "if (PerfThrottle.SkipDecors()) return;" and runs every <n>th frame; a decor two screens ahead shows a
//   few frames later, still off screen.
//   -mrb-decor-check <n>|game   every n frames (the PS Vita's default 4); game: every frame
namespace MrbCompat
{
    public static class PerfThrottle
    {
        static int decorEvery = -1;
        static float lastCamX = float.NegativeInfinity, lastCamSize = -1f;
        static int lastRunFrame = -1000;
        static int lastSceneHandle;

        public static bool SkipDecors()
        {
            if (decorEvery < 0)
            {
                string word = Platform.Value("-mrb-decor-check");
                int n;
                decorEvery = word == "game" ? 1 : word != null && int.TryParse(word, out n) && n > 0 ? n : Platform.Vita ? 8 : 1;
            }
            if (decorEvery <= 1) return false;
            int frame = Time.frameCount;
            int handle = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetHashCode();
            if (handle != lastSceneHandle)
            {
                lastSceneHandle = handle;
                lastCamX = float.NegativeInfinity;
                lastCamSize = -1f;
                lastRunFrame = frame;
                return false;
            }
            Camera cam = PerfCache.MainCamera();
            if (cam == null) return frame - lastRunFrame < decorEvery;
            float x = cam.transform.position.x, size = cam.orthographicSize;
            bool moved = x > lastCamX + 0.5f || Mathf.Abs(size - lastCamSize) > 0.1f;
            int wait = moved ? decorEvery : 30;
            if (frame - lastRunFrame < wait) return true;
            lastCamX = x;
            lastCamSize = size;
            lastRunFrame = frame;
            return false;
        }
    }
}
