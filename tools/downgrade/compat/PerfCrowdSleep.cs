using System.Collections.Generic;
using System.Text;
using UnityEngine;

// -mrb-crowd-sleep <s> (PerfCrowd.cs): measurement. Every s seconds MRB_CROWD sleep: every 2D rigidbody by what it
// belongs to (the first of its own, its parent's and its root's tags that is a character's, a weapon's or a corpse's;
// "other" otherwise), as asleep/total. For checking that -mrb-xf-same, which leaves out the transform writes that
// change nothing, doesn't let weapons or corpses fall asleep where the game's writes kept them awake.
namespace MrbCompat
{
    public static class PerfCrowdSleep
    {
        static readonly string[] Owners = { "Weapon", "Corpse", "DeadBody", "Character", "Player", "Enemy", "Neutral", "Ally", "Berserk" };

        static string Owner(Transform t)
        {
            foreach (Transform at in new[] { t, t.parent, t.root })
            {
                if (at == null) continue;
                string own = at.tag;
                foreach (string tag in Owners)
                    if (own == tag) return tag;
            }
            return "other";
        }

        public static string Census()
        {
            var counts = new Dictionary<string, int[]>();
            foreach (Rigidbody2D body in Object.FindObjectsOfType<Rigidbody2D>())
            {
                string owner = Owner(body.transform);
                int[] c;
                if (!counts.TryGetValue(owner, out c)) counts[owner] = c = new int[2];
                c[1]++;
                if (body.IsSleeping()) c[0]++;
            }
            var line = new StringBuilder();
            foreach (KeyValuePair<string, int[]> entry in counts)
                line.Append(' ').Append(entry.Key).Append('=').Append(entry.Value[0]).Append('/').Append(entry.Value[1]);
            return line.ToString();
        }
    }
}
