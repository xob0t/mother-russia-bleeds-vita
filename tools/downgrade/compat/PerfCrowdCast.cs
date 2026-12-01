using UnityEngine;

// -mrb-cast-reuse <n>|game (PerfCrowd.cs). At the end of Character.FixedUpdate, every character with controls casts
// two "security" linecasts in every fixed step: 5 units down from its ground box against WallTop and, when that
// finds nothing, 5 units up against WallBottom; a hit puts the character back on the wall's edge ("rustine wall").
// On the console a linecast costs 40-50 us (cr1-prof), and in Level 2-2's fights that is 1-3.5 ms a frame. The
// rewriter (PerfCrowdPasses.cs, HookSecurityCasts) sends those two calls here with four fields of the character's
// per call site: where the cast started the last time it found nothing, the fixed time it was cast at, and how many
// more answers it may give. A cast that starts exactly where the last one did (the character hasn't moved: it
// stands, punches, is held) and found nothing then finds nothing again unless a wall moved into it, so it is
// answered 0 without casting, at most n-1 times and only while the last real cast is at most n-1 fixed steps old
// (the time bound holds whatever skips Character.FixedUpdate in between: -mrb-fixed-idle, controls off). A cast that
// found something is never reused. The difference from the game: a WallTop or WallBottom collider that moves or
// appears under a character standing still is found up to n-1 fixed steps (at 50 Hz and n = 4, 60 ms) later. A
// level where the scan below finds such a wall gets no reuse (at each change of the active scene and each level start);
// a wall in a clone made during play (PerfSpawn) makes every character cast again for n steps, and turns reuse off for
// the scene when it can move or switch. What neither sees (a collider switched or moved from a script elsewhere) is
// bounded by those n-1 steps.
namespace MrbCompat
{
    public static class PerfCrowdCast
    {
        static int every;
        public static int Cast, Reused;

        public static bool Recheck;

        public static void Configure(int n)
        {
            if (n > 1 && every <= 1) Recheck = true;
            every = n > 1 ? n : 0;
        }

        // At each level's start (PerfCrowd): a scene with a WallTop or WallBottom collider that something could move or
        // switch (an Animator or Animation above it, a Rigidbody2D above it that isn't kinematic, or a script other
        // than the walls' own Diagonal: Level 3-4's crushing Machine, Level 8-1's Delirium walls) gets no reuse, nor
        // does -mrb-weapon-rest skip weapons' security casts there. Some ms, once, in the level's first frame.
        static bool sceneOff;

        public static bool SceneOff { get { return sceneOff; } }

        public static void SceneStarted(string scene)
        {
            sceneOff = false;
            Recheck = false;
            if (every <= 1 && !PerfCrowdGate.Weapon && !PerfCrowdWall.On) return;
            int top = LayerMask.NameToLayer("WallTop"), bottom = LayerMask.NameToLayer("WallBottom");
            string mover = null;
            // Inactive ones too (Level 8-1's Delirium walls show later): every loaded collider, the prefabs' left out.
            foreach (Collider2D wall in Resources.FindObjectsOfTypeAll<Collider2D>())
            {
                int layer = wall.gameObject.layer;
                if (layer != top && layer != bottom || !wall.gameObject.scene.IsValid()) continue;
                mover = Mover(wall);
                if (mover != null) break;
            }
            sceneOff = mover != null;
            if (sceneOff) Debug.Log("MRB_CROWD cast-reuse off in " + scene + ": a wall can move (" + mover + ")");
        }

        // Walls made while a level runs (PerfSpawn: every Instantiate of the game's): a WallTop or WallBottom collider in a
        // clone turns reuse off for every character for the next n fixed steps (each casts again), and off for the rest of
        // the scene when it can move or switch (the same tests as the scan). From PerfCrowd.Update, in levels.
        static PerfSpawn.Feed feed;
        static float blockedUntil = -1f;
        public static int SpawnedWalls;

        public static void Frame()
        {
            if (every <= 1 && !PerfCrowdGate.Weapon && !PerfCrowdWall.On) return;
            if (feed == null) feed = PerfSpawn.Open();
            bool gap = !feed.Continuous;
            feed.Want();
            bool overflow = feed.Overflowed();
            System.Collections.Generic.List<Object> made = feed.Take();
            if (gap && made.Count == 0 && !overflow) return;
            int top = LayerMask.NameToLayer("WallTop"), bottom = LayerMask.NameToLayer("WallBottom");
            bool wall = overflow;
            for (int i = 0; i < made.Count; i++)
            {
                Collider2D c = made[i] as Collider2D;
                if (c == null) continue;
                int layer = c.gameObject.layer;
                if (layer != top && layer != bottom) continue;
                wall = true;
                SpawnedWalls++;
                string mover = Mover(c);
                if (mover != null && !sceneOff)
                {
                    sceneOff = true;
                    Debug.Log("MRB_CROWD cast-reuse off: a wall made in play can move (" + mover + ")");
                }
            }
            if (wall) blockedUntil = Time.fixedTime + every * Time.fixedDeltaTime;
        }

        // What could move or switch a wall collider (null: nothing found).
        static string Mover(Collider2D wall)
        {
            if (wall.GetComponentsInParent<Animator>(true).Length > 0) return wall.name + " (Animator)";
            if (wall.GetComponentsInParent<Animation>(true).Length > 0) return wall.name + " (Animation)";
            foreach (Rigidbody2D body in wall.GetComponentsInParent<Rigidbody2D>(true))
                if (!body.isKinematic) return wall.name + " (a dynamic Rigidbody2D)";
            foreach (MonoBehaviour script in wall.GetComponentsInParent<MonoBehaviour>(true))
                if (script != null && script.GetType().Name != "Diagonal") return wall.name + " (" + script.GetType().Name + ")";
            return null;
        }

        public static int Security(Vector2 start, Vector2 end, RaycastHit2D[] results, int layerMask, ref float x, ref float y, ref float at, ref int left)
        {
            if (every > 1 && !sceneOff && left > 0 && start.x == x && start.y == y && Time.fixedTime > blockedUntil)
            {
                if (Time.fixedTime - at <= (every - 1) * Time.fixedDeltaTime + 0.0001f)
                {
                    left--;
                    Reused++;
                    return 0;
                }
                left = 0;
            }
            int found = PerfCrowdWall.Linecast(start, end, results, layerMask);
            Cast++;
            if (found == 0 && every > 1)
            {
                x = start.x;
                y = start.y;
                at = Time.fixedTime;
                left = every - 1;
            }
            else left = 0;
            return found;
        }
    }
}
