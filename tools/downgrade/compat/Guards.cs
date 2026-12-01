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
        // callers skip (Player.DetectTarget continues, Character.CheckWeaponTouched returns). The first hit of each object
        // at each site in each level says what it is (MRB_GUARD parentless).
        // Such hits come with friendly fire on (Toolbox.friendly_fire, the save's FRIENDLY FIRE): Character.IsEnemy then
        // accepts any object, Level 4-1's Birds too (root objects, Untagged, a trigger on the Interactible layer).
        public static T InParent<T>(Transform child, string site)
        {
            Transform parent = child.parent;
            if (parent != null) return parent.GetComponentInChildren<T>();
            Site entry = Of(parentless, site, " parentless hit", "parentless ");
            Hit(entry.HitKey);
            Describe(entry, child);
            return default(T);
        }

        // Character.Punch's last else: a hit IsEnemy accepted whose parent holds no Character (friendly fire on). The game
        // shakes the camera and calls char_script.HurtReal on null; the rewriter keeps the shake and skips the call here,
        // and the loop goes on to the next hit (MRB_GUARD no-character).
        public static void NoCharacter(Component hit, string site)
        {
            Site entry = Of(noCharacter, site, " hit with no Character", "no-character ");
            Hit(entry.HitKey);
            if (hit != null) Describe(entry, hit.transform);
        }

        // Per kind and site: the Hit key and the log's label, made once, and the objects described in this level (at most
        // DescribedPerLevel of them, cleared at each level start and checkpoint restart: PerfFind.LevelEpoch).
        const int DescribedPerLevel = 16;

        sealed class Site
        {
            public string HitKey, Label;
            public readonly HashSet<int> Described = new HashSet<int>();
            public int Epoch = -1;
        }

        static readonly Dictionary<string, Site> parentless = new Dictionary<string, Site>(), noCharacter = new Dictionary<string, Site>();

        static Site Of(Dictionary<string, Site> kind, string site, string hitSuffix, string labelPrefix)
        {
            Site entry;
            if (!kind.TryGetValue(site, out entry)) kind[site] = entry = new Site { HitKey = site + hitSuffix, Label = labelPrefix + site };
            return entry;
        }

        static void Describe(Site entry, Transform child)
        {
            if (entry.Epoch != PerfFind.LevelEpoch)
            {
                entry.Epoch = PerfFind.LevelEpoch;
                entry.Described.Clear();
            }
            if (entry.Described.Count >= DescribedPerLevel || !entry.Described.Add(child.GetInstanceID())) return;
            GameObject go = child.gameObject;
            Debug.Log("MRB_GUARD " + entry.Label + ": " + go.name + " tag=" + go.tag + " layer=" + LayerMask.LayerToName(go.layer) +
                      " parent=" + (child.parent == null ? "-" : child.parent.name) + " scene=" + go.scene.name +
                      " at " + DiagFlags.F(child.position.x, 2) + "," + DiagFlags.F(child.position.y, 2) + " children=" + child.childCount +
                      " components=" + string.Join(",", go.GetComponents<Component>().Select(c => c == null ? "null" : c.GetType().Name).ToArray()));
        }

        // Language.GetData(key) of a key the language data lacks.
        public static void MissingText(string key)
        {
            Hit("Language.GetData missing key \"" + key + "\"");
        }
    }
}
