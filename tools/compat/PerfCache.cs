using System.Collections.Generic;
using UnityEngine;

// Engine lookups the game's code repeats many times a frame (docs/perf.md), answered from a cache. The rewriter
// (rewriter/PerfPasses.cs, HookEngineLookups) sends every call in the game's assembly here:
//   Camera.main (193 sites; Unity 5.3 finds it by tag on every call): the camera found once a frame, found again
//     when it is destroyed or no longer an active, enabled MainCamera-tagged camera;
//   LayerMask.NameToLayer(name) (123 sites, a string lookup each time): a table, as layers never change.
//   -mrb-lookup-cache on|game   on: the PS Vita's default
namespace MrbCompat
{
    public static class PerfCache
    {
        static int mode = -1;
        static Camera main;
        static int mainFrame = -1;
        static readonly Dictionary<string, int> layers = new Dictionary<string, int>();

        static bool On
        {
            get
            {
                if (mode < 0) mode = (Platform.Value("-mrb-lookup-cache") ?? (Platform.Vita ? "on" : "game")) == "on" ? 1 : 0;
                return mode == 1;
            }
        }

        public static Camera MainCamera()
        {
            if (!On) return Camera.main;
            int frame = Time.frameCount;
            if (frame != mainFrame || main == null)
            {
                main = Camera.main;
                mainFrame = frame;
            }
            return main;
        }

        public static int NameToLayer(string name)
        {
            if (!On || name == null) return LayerMask.NameToLayer(name);
            int layer;
            if (!layers.TryGetValue(name, out layer)) layers[name] = layer = LayerMask.NameToLayer(name);
            return layer;
        }
    }
}
