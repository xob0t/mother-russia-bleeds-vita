using UnityEngine;

// -mrb-cast-reuse <n>|game (PerfCrowd.cs). At the end of Character.FixedUpdate, every character with controls casts
// two "security" linecasts in every fixed step: 5 units down from its ground box against WallTop and, when that
// finds nothing, 5 units up against WallBottom; a hit puts the character back on the wall's edge ("rustine wall").
// On the console a linecast costs 40-50 us (cr1-prof), and in Level 2-2's fights that is 1-3.5 ms a frame. The
// rewriter (PerfCrowdPasses.cs, HookSecurityCasts) sends those two calls here with three fields of the character's
// per call site: where the cast started the last time it found nothing, and how many more steps that answer may be
// reused. A cast that starts exactly where the last one did (the character hasn't moved: it stands, punches, is
// held) and found nothing then finds nothing again unless a wall moved into it, so it is answered 0 without casting,
// for up to n-1 steps in a row; then it is cast again. A cast that found something is never reused. The
// difference from the game: a WallTop or WallBottom collider that moves under a character standing still is found
// up to n-1 steps (at 50 Hz and n = 4, 60 ms) later; walls don't move in the levels this was looked at in.
namespace MrbCompat
{
    public static class PerfCrowdCast
    {
        static int every;
        public static int Cast, Reused;

        public static void Configure(int n)
        {
            every = n > 1 ? n : 0;
        }

        public static int Security(Vector2 start, Vector2 end, RaycastHit2D[] results, int layerMask, ref float x, ref float y, ref int left)
        {
            if (every > 1 && left > 0 && start.x == x && start.y == y)
            {
                left--;
                Reused++;
                return 0;
            }
            int found = Physics2D.LinecastNonAlloc(start, end, results, layerMask);
            Cast++;
            if (found == 0 && every > 1)
            {
                x = start.x;
                y = start.y;
                left = every - 1;
            }
            else left = 0;
            return found;
        }
    }
}
