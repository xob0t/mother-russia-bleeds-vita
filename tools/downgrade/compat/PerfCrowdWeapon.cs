using UnityEngine;

// -mrb-weapon-rest <n> (PerfCrowd.cs). Every weapon lying in a level runs Weapon.FixedUpdate in every fixed step:
// UpdateBoxes (the Body put back over its ground box), CheckBottom (a GetComponent<Rigidbody2D>(), the ground box's
// velocity set to 0) and the two "security" linecasts (LayerMask.NameToLayer each) that put a weapon found inside a
// wall back on top of it; and Weapon.LateUpdate in every frame: its shadow (ShadowMaker.Animate: sprite, flip,
// position, rotation), its hint bubble's sorting order. 0.06-0.08 ms a step and 0.025 ms a frame per weapon on the
// console; Level 2-2 has 15-29 of them on the ground.
// The rewriter (PerfCrowdPasses.cs) adds to Weapon:
//   - bool MrbRest(): the game's fields of a weapon at rest: no owner, grounded with its spring joint enabled at 0.02
//     or less, not bouncing or ejected, its objects there;
//   - at Weapon.FixedUpdate's start:
//       if (PerfCrowdGate.Weapon && PerfCrowdWeapon.SkipStep(MrbRest(), this, ground_box, body_rigidbody2D,
//           ground_box_rigidbody2D, ref mrb_rest, ref mrb_bx, ref mrb_by, ref mrb_gx, ref mrb_gy)) return;
//     SkipStep adds: both bodies' velocities exactly 0 and both positions where the previous step left them. Such a
//     weapon's FixedUpdate writes the positions they have and casts two linecasts that find what they found before;
//     it runs one step in n (staggered), and every step from the first step any of this changes (a pick-up, a hit,
//     a push), so it is handled at once;
//   - at Weapon.LateUpdate's start:
//       if (PerfCrowdGate.Weapon && PerfCrowdWeapon.SkipLate(mrb_rest, MrbLateRest(), grounded_animation,
//           grounded_animation?.sprite_renderer, particle_system, sprite_renderer, ref mrb_late, out sprite))
//       { shadow_maker.MrbSprite(sprite); return; }
//     MrbLateRest: a shadow and a sprite, no light of its own, no material fade. SkipLate adds: no particle system
//     active. LateUpdate runs one frame in n; in the others the shadow takes the sprite LateUpdate would give it (the
//     grounded animation's while that shows, as the game's), the only thing that can change for a weapon at rest.
//     What can lag: the hint bubble's sorting order (the weapon's own doesn't change at rest) and its hiding during
//     the Delirium, by up to n-1 frames.
namespace MrbCompat
{
    public static class PerfCrowdWeapon
    {
        static int every, stagger;
        static int steps, rests, skipped, lates, lateSkipped;
        static readonly int[] lateBusy = new int[5];
        static readonly string[] LateBusyNames = { "moving", "fields", "off", "grounded_animation", "particles" };
        static bool ever;

        public static void Configure(int n)
        {
            bool was = every > 1;
            every = n > 1 ? n : 0;
            ever |= every > 1;
            // Once on, the hooks keep running so the counters are cleared when it goes off.
            PerfCrowdGate.Weapon = ever;
            if (every > 1 && !was) PerfCrowdCast.Recheck = true;
        }

        // rest counts down to the next full step: 0 not at rest, 1..n.
        public static bool SkipStep(bool quiet, Component body, GameObject ground, Rigidbody2D bodyRb, Rigidbody2D groundRb,
                                    ref int rest, ref float bx, ref float by, ref float gx, ref float gy)
        {
            steps++;
            // Not where a wall can move (PerfCrowdCast.SceneOff): the skipped steps hold the weapon's security casts.
            if (!quiet || every <= 1 || PerfCrowdCast.SceneOff || bodyRb == null || groundRb == null || ground == null)
            {
                if (rest > 0)
                {
                    if (groundRb != null && groundRb.sleepMode != RigidbodySleepMode2D.NeverSleep)
                        groundRb.sleepMode = RigidbodySleepMode2D.NeverSleep;
                    if (bodyRb != null && bodyRb.sleepMode != RigidbodySleepMode2D.NeverSleep)
                        bodyRb.sleepMode = RigidbodySleepMode2D.NeverSleep;
                }
                rest = 0;
                return false;
            }
            Vector2 v = bodyRb.velocity, w = groundRb.velocity;
            Vector3 b = body.transform.position, g = ground.transform.position;
            bool still = v.x == 0f && v.y == 0f && w.x == 0f && w.y == 0f && b.x == bx && b.y == by && g.x == gx && g.y == gy;
            bx = b.x;
            by = b.y;
            gx = g.x;
            gy = g.y;
            if (!still)
            {
                if (rest > 0)
                {
                    if (groundRb.sleepMode != RigidbodySleepMode2D.NeverSleep)
                        groundRb.sleepMode = RigidbodySleepMode2D.NeverSleep;
                    if (bodyRb.sleepMode != RigidbodySleepMode2D.NeverSleep)
                        bodyRb.sleepMode = RigidbodySleepMode2D.NeverSleep;
                }
                rest = 0;
                return false;
            }
            if (groundRb.sleepMode == RigidbodySleepMode2D.NeverSleep)
                groundRb.sleepMode = RigidbodySleepMode2D.StartAwake;
            if (bodyRb.sleepMode == RigidbodySleepMode2D.NeverSleep)
                bodyRb.sleepMode = RigidbodySleepMode2D.StartAwake;
            if (!groundRb.IsSleeping()) groundRb.Sleep();
            if (!bodyRb.IsSleeping()) bodyRb.Sleep();
            rests++;
            if (rest <= 0 || rest > every) rest = 1 + stagger++ % every;
            if (--rest == 0)
            {
                rest = every;
                return false;
            }
            skipped++;
            return true;
        }

        // late counts down to the next full LateUpdate; rest is SkipStep's (0: not at rest).
        public static bool SkipLate(int rest, bool quiet, Component groundedAnimation, SpriteRenderer groundedRenderer, ParticleSystem particles,
                                    SpriteRenderer own, ref int late, out Sprite shadow)
        {
            lates++;
            shadow = null;
            bool animated = groundedAnimation != null && groundedAnimation.gameObject.activeSelf;
            int why = rest <= 0 ? 0 : !quiet ? 1 : every <= 1 ? 2 : (animated && groundedRenderer == null) ? 3 :
                      (particles != null && particles.gameObject.activeSelf) ? 4 : -1;
            if (why >= 0)
            {
                lateBusy[why]++;
                late = 0;
                return false;
            }
            if (late <= 0 || late > every) late = 1 + stagger++ % every;
            if (--late == 0)
            {
                late = every;
                return false;
            }
            shadow = animated ? groundedRenderer.sprite : own.sprite;
            lateSkipped++;
            return true;
        }

        // Per frame over the last report: Weapon.FixedUpdate calls, at rest, skipped; LateUpdate calls, skipped.
        public static string Report(int frames)
        {
            if (frames <= 0 || steps + lates == 0) return null;
            string line = "steps=" + DiagFlags.F((double)steps / frames, 1) + " rest=" + DiagFlags.F((double)rests / frames, 1) +
                          " skipped=" + DiagFlags.F((double)skipped / frames, 1) + " late=" + DiagFlags.F((double)lates / frames, 1) +
                          " late_skipped=" + DiagFlags.F((double)lateSkipped / frames, 1);
            for (int i = 0; i < lateBusy.Length; i++)
                if (lateBusy[i] > 0) line += " late_" + LateBusyNames[i] + "=" + DiagFlags.F((double)lateBusy[i] / frames, 1);
            System.Array.Clear(lateBusy, 0, lateBusy.Length);
            steps = rests = skipped = lates = lateSkipped = 0;
            return line;
        }
    }
}
