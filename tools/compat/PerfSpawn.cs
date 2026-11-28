using System.Collections.Generic;
using UnityEngine;

// What the game creates while a scene runs, without searching the scene for it (docs/perf.md, "The list8 sprite
// scan"). The rewriter (PerfPasses.cs HookSpawns) follows every Object.Instantiate of the game's assemblies with
// PerfSpawn.Instantiated(result), and every GameObject.AddComponent with PerfSpawn.Added(result). A consumer that
// wants them (PerfLightList's registry of sprites) sets Wanted for the frames it runs; the objects then queue here
// until it takes them (Take), at most once a frame. Unwanted, a call is one static bool read.
// FindObjectsOfType walks every object Unity has loaded, assets included: 7.5-8.5 ms on the console in a level,
// whatever the type.
namespace MrbCompat
{
    public static class PerfSpawn
    {
        // The frame up to which a consumer wants the objects (Time.frameCount): set each frame it runs, so a
        // consumer that stops (another lighting mode, another scene) stops the queueing a frame later.
        static int wantedUntil = -1;
        static readonly List<Object> queue = new List<Object>();
        static readonly List<Object> taking = new List<Object>();
        public static int Queued, Dropped;

        public static void Want()
        {
            wantedUntil = Time.frameCount + 1;
        }

        static bool Wanted
        {
            get { return wantedUntil >= Time.frameCount; }
        }

        // After Object.Instantiate (any overload): the new object (a GameObject, or a component of one).
        public static void Instantiated(Object created)
        {
            if (wantedUntil < 0 || !Wanted) return;
            if ((object)created == null) return;
            if (queue.Count >= 4096)
            {
                Dropped++;  // nobody took them: the consumer collects the scene again (Overflowed)
                return;
            }
            queue.Add(created);
            Queued++;
        }

        // After GameObject.AddComponent (any overload): the component added.
        public static void Added(Component added)
        {
            if (wantedUntil < 0 || !Wanted) return;
            if ((object)added == null || !(added is SpriteRenderer || added is Light)) return;
            if (queue.Count >= 4096)
            {
                Dropped++;
                return;
            }
            queue.Add(added);
            Queued++;
        }

        // The objects queued since the last call, in the order they were made; the list is reused.
        public static List<Object> Take()
        {
            taking.Clear();
            taking.AddRange(queue);
            queue.Clear();
            return taking;
        }

        // Whether some were dropped since the last call (the queue was full).
        public static bool Overflowed()
        {
            bool any = Dropped > 0;
            Dropped = 0;
            return any;
        }
    }
}
