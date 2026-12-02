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
// one the cast would give. A BoxCollider2D's own rectangle (turned with its transform, grown by Margin) is tested as
// well, so a line inside a turned wall's box but clear of the wall is answered 0 too.
// The colliders: every loaded Collider2D on those layers (inactive ones too, and those under objects kept over loads:
// PerfFind.SceneComponents), collected at each scene change and level start, plus those in what the game makes
// (PerfSpawn, taken as soon as PerfSpawn.Made moves, so a wall made earlier in the same step is seen). Their boxes are
// read again each frame; one with a Rigidbody2D, an Animator or an Animation above it is read again at each cast its
// last box (grown by Reach) is near; one inactive or disabled at the frame's read is tested for being active again at
// every cast while it stays so (its box read then). A destroyed one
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
        // Further than a moving collider gets between two reads of its box (they are at most a frame apart: at most 3
        // fixed steps, -mrb-max-steps, 60 ms, in which a thrown body at 30 units/s moves 1.8).
        const float Reach = 4f;
        static int mode;  // 0 game, 1 on, 2 check
        public static int Cast, Skipped, Missed;
        // The cost of the registry itself: boxes read again at a cast (a moving collider near the line, or one switched on
        // since the frame's read), the frame reads (ReadAll) and the boxes those read.
        public static int Reread, Checked, FrameReads, FrameBoxes;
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
            public bool Dynamic, Live, Box;
            public float MinX, MinY, MaxX, MaxY;
            public Vector3 RawMin, RawMax;  // the bounds last read, for a moving one's check at a cast
            public BoxCollider2D Shape;
            public Transform Transform;
            // A box collider's own rectangle (Level 5-5's walls are boxes turned 45 degrees, whose boxes cover the band):
            // centre, axes and half sizes grown by Margin.
            public float Cx, Cy, Ux, Uy, Vx, Vy, Hu, Hv;
        }

        static readonly List<Wall> walls = new List<Wall>();
        static readonly HashSet<int> ids = new HashSet<int>();
        static int tracked;
        static bool ready;
        static int readFrame = -1;
        static PerfSpawn.Feed feed;
        static int madeSeen;
        static string movers = "";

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
            movers = "";
            foreach (Component c in PerfFind.SceneComponents(typeof(Collider2D))) Add(c as Collider2D);
            readFrame = -1;
            ready = started;
            if (started)
                Debug.Log("MRB_CROWD wall-cast " + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name.Replace(' ', '_') + ": " + walls.Count +
                          " colliders" + (movers.Length > 0 ? ", checked at casts: " + movers : ""));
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
            // Anything that can move it within a frame: a Rigidbody2D (kinematic ones too: a script can move them), an
            // Animator or an Animation above it.
            Rigidbody2D body = c.attachedRigidbody;
            string why = body != null ? (body.isKinematic ? "kinematic body" : "body") : c.GetComponentsInParent<Animator>(true).Length > 0 ? "Animator" :
                         c.GetComponentsInParent<Animation>(true).Length > 0 ? "Animation" : null;
            bool moves = why != null;
            if (moves && movers.Length < 300) movers += (movers.Length > 0 ? ", " : "") + c.name + " (" + why + ")";
            var wall = new Wall { Collider = c, Bit = bit, Id = c.GetInstanceID(), Dynamic = moves, Shape = c as BoxCollider2D, Transform = c.transform };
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
            wall.RawMin = min;
            wall.RawMax = max;
            wall.MinX = min.x - Margin;
            wall.MinY = min.y - Margin;
            wall.MaxX = max.x + Margin;
            wall.MaxY = max.y + Margin;
            wall.Box = false;
            BoxCollider2D box = wall.Shape;
            if (box == null) return;
            Vector2 o = box.offset, h = box.size * 0.5f;
            Transform t = wall.Transform;
            Vector3 p0 = t.TransformPoint(o.x - h.x, o.y - h.y, 0f), p1 = t.TransformPoint(o.x + h.x, o.y - h.y, 0f), p3 = t.TransformPoint(o.x - h.x, o.y + h.y, 0f);
            float ax = p1.x - p0.x, ay = p1.y - p0.y, bx = p3.x - p0.x, by = p3.y - p0.y;
            float la = Mathf.Sqrt(ax * ax + ay * ay), lb = Mathf.Sqrt(bx * bx + by * by);
            if (la < 1e-4f || lb < 1e-4f) return;
            ax /= la; ay /= la; bx /= lb; by /= lb;
            if (Mathf.Abs(ax * bx + ay * by) > 1e-3f) return;  // sheared by a parent's scale: the box only
            wall.Ux = ax; wall.Uy = ay; wall.Vx = bx; wall.Vy = by;
            wall.Hu = la * 0.5f + Margin;
            wall.Hv = lb * 0.5f + Margin;
            wall.Cx = (p1.x + p3.x) * 0.5f;
            wall.Cy = (p1.y + p3.y) * 0.5f;
            wall.Box = true;
        }

        // Whether the line (x0, y0)-(x1, y1) can touch the wall's rectangle (separating axes: the rectangle's two and
        // the line's normal).
        static bool Touches(Wall w, float x0, float y0, float x1, float y1)
        {
            float px = x0 - w.Cx, py = y0 - w.Cy, qx = x1 - w.Cx, qy = y1 - w.Cy;
            float s0 = px * w.Ux + py * w.Uy, s1 = qx * w.Ux + qy * w.Uy;
            if ((s0 > w.Hu && s1 > w.Hu) || (s0 < -w.Hu && s1 < -w.Hu)) return false;
            s0 = px * w.Vx + py * w.Vy;
            s1 = qx * w.Vx + qy * w.Vy;
            if ((s0 > w.Hv && s1 > w.Hv) || (s0 < -w.Hv && s1 < -w.Hv)) return false;
            float nx = y0 - y1, ny = x1 - x0;  // the line's normal
            float k = px * nx + py * ny;
            float r = w.Hu * Mathf.Abs(w.Ux * nx + w.Uy * ny) + w.Hv * Mathf.Abs(w.Vx * nx + w.Vy * ny);
            return Mathf.Abs(k) <= r;
        }

        static void ReadAll()
        {
            int frame = Time.frameCount;
            if (frame == readFrame) return;
            readFrame = frame;
            FrameReads++;
            FrameBoxes += walls.Count;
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
                Read(wall);
            }
        }

        // Whether a collider on one of the mask's layers could touch the line from (sx, sy) to (ex, ey), whose box is
        // (x0..x1, y0..y1).
        static bool Near(float sx, float sy, float ex, float ey, float x0, float y0, float x1, float y1, int mask)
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
                    Reread++;
                }
                else if (wall.Dynamic)
                {
                    if (wall.Collider == null) continue;  // destroyed earlier in this frame (a Destructible's StartDestroy)
                    // One that can move is read again at the cast when its last box, grown by Reach (more than a body
                    // moves between two reads), is near the line.
                    if (x1 < wall.MinX - Reach || x0 > wall.MaxX + Reach || y1 < wall.MinY - Reach || y0 > wall.MaxY + Reach) continue;
                    // Its bounds (one call) say whether it moved since the read; only then is it read in full.
                    Checked++;
                    Bounds now = wall.Collider.bounds;
                    if (now.min != wall.RawMin || now.max != wall.RawMax)
                    {
                        Read(wall);
                        Reread++;
                        if (!wall.Live) continue;
                    }
                }
                if (x1 >= wall.MinX && x0 <= wall.MaxX && y1 >= wall.MinY && y0 <= wall.MaxY && (!wall.Box || Touches(wall, sx, sy, ex, ey))) return true;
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
            if (Near(start.x, start.y, end.x, end.y, x0, y0, x1, y1, layerMask))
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

        // BoxCastNonAlloc against tracked wall/destructible layers (e.g. Enemy.CheckDestructibles): skip when no
        // tracked collider's bounds overlap the swept box's AABB.
        public static int BoxCast(Vector2 origin, Vector2 size, float angle, Vector2 direction, RaycastHit2D[] results, float distance, int layerMask)
        {
            if (mode == 0 || !ready || PerfCrowdCast.SceneOff || angle != 0f || float.IsInfinity(distance) || (layerMask & ~Tracked()) != 0)
                return Physics2D.BoxCastNonAlloc(origin, size, angle, direction, results, distance, layerMask);
            if (PerfSpawn.Made != madeSeen) TakeMade();
            ReadAll();
            float len = direction.magnitude;
            float dx = len > 1e-6f ? direction.x / len * distance : 0f;
            float dy = len > 1e-6f ? direction.y / len * distance : 0f;
            float ex = origin.x + dx, ey = origin.y + dy;
            float hx = Mathf.Abs(size.x) * 0.5f, hy = Mathf.Abs(size.y) * 0.5f;
            float x0 = (origin.x < ex ? origin.x : ex) - hx;
            float x1 = (origin.x < ex ? ex : origin.x) + hx;
            float y0 = (origin.y < ey ? origin.y : ey) - hy;
            float y1 = (origin.y < ey ? ey : origin.y) + hy;
            // Broad AABB overlap test against tracked colliders (conservative: never misses a rotated wall).
            for (int i = 0; i < walls.Count; i++)
            {
                Wall wall = walls[i];
                if ((wall.Bit & layerMask) == 0) continue;
                if (!wall.Live)
                {
                    if (wall.Collider == null || !wall.Collider.isActiveAndEnabled) continue;
                    Read(wall);
                    Reread++;
                }
                else if (wall.Dynamic)
                {
                    if (wall.Collider == null) continue;
                    if (x1 < wall.MinX - Reach || x0 > wall.MaxX + Reach || y1 < wall.MinY - Reach || y0 > wall.MaxY + Reach) continue;
                    Checked++;
                    Bounds now = wall.Collider.bounds;
                    if (now.min != wall.RawMin || now.max != wall.RawMax)
                    {
                        Read(wall);
                        Reread++;
                        if (!wall.Live) continue;
                    }
                }
                if (x1 >= wall.MinX && x0 <= wall.MaxX && y1 >= wall.MinY && y0 <= wall.MaxY)
                {
                    Cast++;
                    return Physics2D.BoxCastNonAlloc(origin, size, angle, direction, results, distance, layerMask);
                }
            }
            Skipped++;
            if (mode != 2) return 0;
            int found = Physics2D.BoxCastNonAlloc(origin, size, angle, direction, results, distance, layerMask);
            if (found > 0) Missed++;
            return found;
        }

        static readonly RaycastHit2D[] emptyHits = new RaycastHit2D[0];
        static readonly RaycastHit2D[] scratchHits = new RaycastHit2D[24];
        static readonly RaycastHit2D[][] hitPools = new RaycastHit2D[24][];
        static readonly Collider2D[] emptyCols = new Collider2D[0];
        static readonly Collider2D[] scratchCols = new Collider2D[32];
        static readonly Collider2D[][] colPools = new Collider2D[32][];

        // Zero-alloc LinecastAll replacement for Enemy.DetectTarget (consumed synchronously before returning).
        public static RaycastHit2D[] LinecastAll(Vector2 start, Vector2 end, int layerMask)
        {
            int n = Physics2D.LinecastNonAlloc(start, end, scratchHits, layerMask);
            if (n <= 0) return emptyHits;
            if (n >= scratchHits.Length) return Physics2D.LinecastAll(start, end, layerMask);
            RaycastHit2D[] pool = hitPools[n];
            if (pool == null) pool = hitPools[n] = new RaycastHit2D[n];
            System.Array.Copy(scratchHits, pool, n);
            return pool;
        }

        // Zero-alloc OverlapAreaAll replacement for Enemy.DetectCloseEnemies / DetectSquad (consumed synchronously).
        public static Collider2D[] OverlapAreaAll(Vector2 pointA, Vector2 pointB, int layerMask)
        {
            int n = Physics2D.OverlapAreaNonAlloc(pointA, pointB, scratchCols, layerMask);
            if (n <= 0) return emptyCols;
            if (n >= scratchCols.Length) return Physics2D.OverlapAreaAll(pointA, pointB, layerMask);
            Collider2D[] pool = colPools[n];
            if (pool == null) pool = colPools[n] = new Collider2D[n];
            System.Array.Copy(scratchCols, pool, n);
            return pool;
        }

        public static int Count { get { return walls.Count; } }
    }
}
