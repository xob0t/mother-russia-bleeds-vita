using System.Collections.Generic;
using UnityEngine;

// -mrb-wall-cast on|check|game (PerfCrowd.cs). The game's Physics2D.LinecastNonAlloc calls (32 call sites: Character's
// two "security" casts, CheckWalls and CheckBottom; Weapon's; ParticleCheck's; the bosses', Player's, ...) go to
// Linecast here (rewriter PerfCrowdPasses.cs, HookWallCasts). Most of them look only for walls (WallTop, WallBottom)
// or breakable props (Destructible), of which a level has a handful, and find nothing: a character standing in the
// fight band is nowhere near a wall. On the console each costs 40-50 us anyway (cr1-prof), because Box2D walks every
// fixture whose box the line crosses, the crowd's four colliders a character included, before the layer mask drops
// them. A cast whose mask holds only those layers is answered 0 without casting when the line's box, grown by
// Margin, overlaps the box of no collider on those layers; otherwise it is cast. A collider's box holds its shape
// (Box2D's fixture box, Collider2D.bounds), so a line that misses every box can't hit anything: the answer is the
// one the cast would give.
// The colliders: every loaded Collider2D on those layers (inactive ones too, and those under objects kept over loads:
// PerfFind.SceneComponents), collected at each scene change and level start, plus those in what the game makes
// (PerfSpawn, taken as soon as PerfSpawn.Made moves, so a wall made earlier in the same step is seen). Their boxes are
// read again each frame, and each fixed step for one with a Rigidbody2D that isn't kinematic; one inactive or disabled
// at that read is tested for being active again at every cast while it stays so (its box read then). A destroyed one
// drops out. No cast is skipped until the level's first collect (a level's objects come over several frames of its
// load), nor in a scene where PerfCrowdCast's scan found a wall that can move (an Animator, Animation, dynamic body or
// script above it: Level 3-4, 8-1), nor outside levels. What isn't covered: a static wall that a script elsewhere
// moves between the frame's read and a cast in the same frame (found from the next frame; none is known: the scan
// looks for scripts above every wall).
// check: every cast is made, and each one that would have been answered 0 but found something is counted and the
// first ones logged (MRB_CROWD wall-cast check). MRB_CROWD wall-cast lines: casts made and skipped per frame.
namespace MrbCompat
{
    public static class PerfCrowdWall
    {
        const float Margin = 0.05f;
        static int mode;  // 0 game, 1 on, 2 check
        public static int Cast, Skipped, Missed;
        static int missedLogged;

        public static void Configure(string value)
        {
            int was = mode;
            mode = value == "on" ? 1 : value == "check" ? 2 : 0;
            if (mode != 0 && was == 0) { ready = false; PerfCrowdCast.Recheck = true; }
        }

        public static bool On { get { return mode != 0; } }

        // The colliders, their boxes and whether each was active and enabled at the last read.
        sealed class Wall
        {
            public Collider2D Collider;
            public int Bit, Id;
            public bool Dynamic, Live;
            public float MinX, MinY, MaxX, MaxY;
        }

        static readonly List<Wall> walls = new List<Wall>();
        static readonly HashSet<int> ids = new HashSet<int>();
        static int tracked;
        static bool ready;
        static int readFrame = -1;
        static float readStep = -1f;
        static PerfSpawn.Feed feed;
        static int madeSeen;

        static int Tracked()
        {
            if (tracked == 0)
                tracked = (1 << LayerMask.NameToLayer("WallTop")) | (1 << LayerMask.NameToLayer("WallBottom")) | (1 << LayerMask.NameToLayer("Destructible"));
            return tracked;
        }

        // At each scene change and level start, in levels (PerfCrowd.Update, after PerfCrowdCast.SceneStarted).
        public static void SceneStarted(bool level, bool started)
        {
            walls.Clear();
            ids.Clear();
            ready = false;
            if (mode == 0 || !level) return;
            if (feed == null) feed = PerfSpawn.Open();
            feed.Want();
            feed.Take();
            madeSeen = PerfSpawn.Made;
            foreach (Component c in PerfFind.SceneComponents(typeof(Collider2D))) Add(c as Collider2D);
            readFrame = -1;
            ready = started;
        }

        // Once a frame (PerfCrowd.Update): what the game made, and the boxes read again at the next cast.
        public static void Frame()
        {
            if (mode == 0 || feed == null) return;
            feed.Want();
            if (feed.Overflowed()) { SceneStarted(true, ready); return; }
            TakeMade();
        }

        static void TakeMade()
        {
            madeSeen = PerfSpawn.Made;
            List<Object> made = feed.Take();
            for (int i = 0; i < made.Count; i++) Add(made[i] as Collider2D);
        }

        static void Add(Collider2D c)
        {
            if (c == null) return;
            int bit = 1 << c.gameObject.layer;
            if ((bit & Tracked()) == 0 || !ids.Add(c.GetInstanceID())) return;
            Rigidbody2D body = c.attachedRigidbody;
            var wall = new Wall { Collider = c, Bit = bit, Id = c.GetInstanceID(), Dynamic = body != null && !body.isKinematic };
            walls.Add(wall);
            readFrame = -1;  // all read again at the next cast
        }

        // Its box, if it is active and enabled (Live).
        static void Read(Wall wall)
        {
            Collider2D c = wall.Collider;
            wall.Live = c.isActiveAndEnabled;
            if (!wall.Live) return;
            Bounds b = c.bounds;
            Vector3 min = b.min, max = b.max;
            wall.MinX = min.x - Margin;
            wall.MinY = min.y - Margin;
            wall.MaxX = max.x + Margin;
            wall.MaxY = max.y + Margin;
        }

        static void ReadAll()
        {
            int frame = Time.frameCount;
            float step = Time.fixedTime;
            bool newFrame = frame != readFrame;
            if (!newFrame && step == readStep) return;
            readFrame = frame;
            readStep = step;
            for (int i = walls.Count - 1; i >= 0; i--)
            {
                Wall wall = walls[i];
                if (wall.Collider == null)
                {
                    ids.Remove(wall.Id);
                    walls[i] = walls[walls.Count - 1];
                    walls.RemoveAt(walls.Count - 1);
                    continue;
                }
                if (newFrame || wall.Dynamic || !wall.Live) Read(wall);
            }
        }

        // Whether a collider on one of the mask's layers could touch the box (x0..x1, y0..y1).
        static bool Near(float x0, float y0, float x1, float y1, int mask)
        {
            for (int i = 0; i < walls.Count; i++)
            {
                Wall wall = walls[i];
                if ((wall.Bit & mask) == 0) continue;
                if (!wall.Live)
                {
                    // Switched on since the read, earlier in this step or frame?
                    if (wall.Collider == null || !wall.Collider.isActiveAndEnabled) continue;
                    Read(wall);
                }
                if (x1 >= wall.MinX && x0 <= wall.MaxX && y1 >= wall.MinY && y0 <= wall.MaxY) return true;
            }
            return false;
        }

        public static int Linecast(Vector2 start, Vector2 end, RaycastHit2D[] results, int layerMask)
        {
            if (mode == 0 || !ready || PerfCrowdCast.SceneOff || (layerMask & ~Tracked()) != 0)
                return Physics2D.LinecastNonAlloc(start, end, results, layerMask);
            if (PerfSpawn.Made != madeSeen) TakeMade();
            ReadAll();
            float x0 = start.x < end.x ? start.x : end.x, x1 = start.x < end.x ? end.x : start.x;
            float y0 = start.y < end.y ? start.y : end.y, y1 = start.y < end.y ? end.y : start.y;
            if (Near(x0, y0, x1, y1, layerMask))
            {
                Cast++;
                return Physics2D.LinecastNonAlloc(start, end, results, layerMask);
            }
            Skipped++;
            if (mode != 2) return 0;
            int found = Physics2D.LinecastNonAlloc(start, end, results, layerMask);
            if (found > 0)
            {
                Missed++;
                if (missedLogged++ < 10)
                {
                    Collider2D hit = results[0].collider;
                    Debug.Log("MRB_CROWD wall-cast check: a skipped cast " + start + " -> " + end + " mask " + layerMask + " found " + found + ": " +
                              (hit != null ? hit.name + " layer " + hit.gameObject.layer + " bounds " + hit.bounds + " held " + ids.Contains(hit.GetInstanceID()) : "?"));
                }
            }
            return found;
        }

        public static int Count { get { return walls.Count; } }
    }
}
