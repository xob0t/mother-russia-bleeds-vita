using UnityEngine;

// -mrb-enemy-count once|game (PerfCrowd.cs). GameManager.ForceCheckEnemies counts the living enemies and berserks: two
// FindGameObjectsWithTag and a GetComponentInChildren<Enemy> for each one found. Each SpawnCheckpoint calls it every
// frame while it waits for the fight to thin out (Level 8-3 has four: 1.0-1.3 ms a frame, cc1-prof), and every one of
// them asks the same question in the same frame. The rewriter (PerfCrowdPasses.cs, HookEnemyCount) starts
// ForceCheckEnemies with `if (PerfCrowdGate.EnemyCount && PerfCrowdEnemies.Fresh()) return;`: the second and later calls
// in a frame keep the lists the first made, unless the game made something since (PerfSpawn.Made: a spawn point's
// enemy). What differs from the game: an enemy killed between two of those calls in one frame is still counted by the
// later ones in that frame, so a wave that the kill lets in starts one frame later.
namespace MrbCompat
{
    public static class PerfCrowdEnemies
    {
        static int frame = -1, made = -1;
        static PerfSpawn.Feed feed;
        public static int Counted, Reused;

        public static void Configure(bool on)
        {
            PerfCrowdGate.EnemyCount = on;
            frame = -1;
            if (on && feed == null) feed = PerfSpawn.Open();
        }

        // Once a frame (PerfCrowd.Update): PerfSpawn counts what the game makes only while some feed wants it.
        public static void Frame()
        {
            if (!PerfCrowdGate.EnemyCount || feed == null) return;
            feed.Want();
            feed.Take();
        }

        public static bool Fresh()
        {
            int now = Time.frameCount;
            if (now == frame && PerfSpawn.Made == made && feed != null && feed.Continuous)
            {
                Reused++;
                return true;
            }
            frame = now;
            made = PerfSpawn.Made;
            Counted++;
            return false;
        }
    }
}
