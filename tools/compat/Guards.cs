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

        // collider.transform.parent.GetComponentInChildren<T>() where the hit collider has no parent: null, which the
        // game's code after it tests for, as it does in Character.Punch's own test (an enemy hit with no parent is
        // skipped). The first hit of each object at each site says what it is (MRB_GUARD parentless).
        static readonly HashSet<string> described = new HashSet<string>();

        public static T InParent<T>(Transform child, string site)
        {
            Transform parent = child.parent;
            if (parent != null) return parent.GetComponentInChildren<T>();
            Hit(site + " parentless hit");
            if (described.Count < 32 && described.Add(site + child.GetInstanceID()))
            {
                GameObject go = child.gameObject;
                Debug.Log("MRB_GUARD parentless " + site + ": " + go.name + " tag=" + go.tag + " layer=" + LayerMask.LayerToName(go.layer) +
                          " scene=" + go.scene.name + " at " + DiagFlags.F(child.position.x, 2) + "," + DiagFlags.F(child.position.y, 2) +
                          " children=" + child.childCount + " components=" + string.Join(",", go.GetComponents<Component>().Select(c => c == null ? "null" : c.GetType().Name).ToArray()));
            }
            return default(T);
        }

        // Language.GetData(key) of a key the language data lacks.
        public static void MissingText(string key)
        {
            Hit("Language.GetData missing key \"" + key + "\"");
        }
    }
}
