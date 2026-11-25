using System.Collections.Generic;
using System.Linq;
using UnityEngine;

// Null reads the game itself makes, guarded where they happen (rewriter Passes.cs, GuardGameNulls). On the PC
// each throws a NullReferenceException that the game survives: Language.GetData catches it and answers "", and an
// exception out of Enemy.ManageAI ends that enemy's AI step. IL2CPP on the PS Vita had no null checks, so the
// same read went to page 0 (Vita3K answers 0; the console aborts); with IL2CPP's checks on it throws as on the
// PC, but an IL2CPP exception is expensive and these come by the hundred. Each guard does what the exception did,
// without it, and counts: MRB_GUARD lines give each site's first hit and, once a minute, the hits since the last.
// The rules apply on every platform: they change nothing but the exception.
namespace MrbCompat
{
    public static class Guards
    {
        static readonly Dictionary<string, int> counts = new Dictionary<string, int>();
        static readonly HashSet<string> seen = new HashSet<string>();
        static float next = -1;

        public static void Hit(string site)
        {
            int count;
            counts.TryGetValue(site, out count);
            counts[site] = count + 1;
            if (seen.Add(site)) Debug.Log("MRB_GUARD first " + site);
            float now = Time.realtimeSinceStartup;
            if (next < 0) next = now + 60;
            if (now < next) return;
            Debug.Log("MRB_GUARD last minute: " + string.Join(", ", counts.Select(c => c.Key + " " + c.Value).ToArray()));
            counts.Clear();
            next = now + 60;
        }

        // Language.GetData(key) of a key the language data lacks.
        public static void MissingText(string key)
        {
            Hit("Language.GetData missing key \"" + key + "\"");
        }
    }
}
