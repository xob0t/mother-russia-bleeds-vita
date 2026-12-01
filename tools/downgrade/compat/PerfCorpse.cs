using System.Collections.Generic;
using UnityEngine;

// -mrb-corpse-rest on|game (docs/perf.md, "Level 7-3"): the game's Corpse (a dead enemy's body on the floor) runs a
// fixed step and a LateUpdate for as long as the level lasts. In Level 7-3's arena the bodies pile up (13-14 at once
// in the console's runs) and their steps took 2-2.5 ms a frame (Corpse.FixedUpdate, 40 calls at 3 steps a frame),
// besides what their writes cost the physics engine.
// At rest (not ejected, no slide, its ground body still and the body already where the step would put it), a
// Corpse.FixedUpdate writes the values the objects already hold (the position, a zero velocity) and casts its wall
// line again from the same place: rerunning it changes nothing. With on, such a step runs only for the first 2 steps
// at rest and then every 4th (the wall line again, for a wall that moved); any other step runs as before. A
// Corpse.LateUpdate whose sorting order and ground body scale already have the values it would write is skipped: it
// changes nothing either, and its scale write made Unity update the ground body's colliders every frame.
// game: every step and LateUpdate as the game runs them. Rewriter: PerfPasses.cs HookCorpseRest.
namespace MrbCompat
{
    public static class PerfCorpse
    {
        class Rest
        {
            public int quiet;
        }

        static readonly Dictionary<int, Rest> rests = new Dictionary<int, Rest>();
        static int altSeen = -1, sceneSeen = -1;
        static bool on;
        static float nextLog;
        public static int Skipped, Ran, LateSkipped;

        static bool On
        {
            get
            {
                if (altSeen != PerfLights.AltVersion)
                {
                    altSeen = PerfLights.AltVersion;
                    string value = PerfFind.Flag("-mrb-corpse-rest");
                    on = Platform.Vita ? value != "game" : value == "on";
                }
                return on;
            }
        }

        static bool Same(Vector3 a, Vector3 b)
        {
            return a.x == b.x && a.y == b.y && a.z == b.z;
        }

        // Corpse.FixedUpdate starts with: if (PerfCorpse.SkipStep(this, ejected, slide_speed, ground_body)) return;
        public static bool SkipStep(Component self, bool ejected, float slide, Rigidbody2D ground)
        {
            if (!On || ground == null) return false;
            int scene = PerfFind.LevelEpoch;
            if (scene != sceneSeen)
            {
                sceneSeen = scene;
                rests.Clear();
            }
            float now = Time.realtimeSinceStartup;
            if (now >= nextLog)
            {
                if (nextLog > 0f && Skipped + Ran > 0)
                    Debug.Log("MRB_CORPSE_REST steps run " + Ran + ", skipped " + Skipped + ", late skipped " + LateSkipped + " in 10 s, bodies " + rests.Count);
                nextLog = now + 10f;
                Skipped = Ran = LateSkipped = 0;
            }
            int id = self.GetInstanceID();
            Rest rest;
            if (ejected || slide != 0f)
            {
                if (rests.TryGetValue(id, out rest)) rest.quiet = 0;
                Ran++;
                return false;
            }
            Vector2 velocity = ground.velocity;
            if (velocity.x != 0f || velocity.y != 0f || !Same(self.transform.position, ground.transform.position))
            {
                if (rests.TryGetValue(id, out rest)) rest.quiet = 0;
                Ran++;
                return false;
            }
            if (!rests.TryGetValue(id, out rest))
            {
                rest = new Rest();
                rests[id] = rest;
            }
            rest.quiet++;
            if (rest.quiet <= 2 || (rest.quiet & 3) == 0)
            {
                Ran++;
                return false;
            }
            Skipped++;
            return true;
        }

        // Corpse.LateUpdate starts with: if (PerfCorpse.SkipLate(this, sprite_renderer, ground_body)) return;
        // (its body: sprite_renderer.sortingOrder = (int)((0f - ground_body.transform.position.y) * 100f);
        //  ground_body.transform.localScale = transform.localScale;)
        public static bool SkipLate(Component self, SpriteRenderer sprite, Rigidbody2D ground)
        {
            if (!On || sprite == null || ground == null) return false;
            Transform g = ground.transform;
            if (sprite.sortingOrder != (int)((0f - g.position.y) * 100f)) return false;
            if (!Same(g.localScale, self.transform.localScale)) return false;
            LateSkipped++;
            return true;
        }
    }
}
