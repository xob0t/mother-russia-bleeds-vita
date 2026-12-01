using System;
using System.Collections.Generic;
using UnityEngine;

// -mrb-enemy-count cache|game (PerfCrowd.cs). GameManager.ForceCheckEnemies counts the living enemies and berserks
// (GetEnemiesObject, GetBerserksObject): FindGameObjectsWithTag, then for each object found
// `gameObject.transform.parent.GetComponentInChildren<Enemy>()`, a walk of the character's hierarchy. Each
// SpawnCheckpoint calls it every frame while it waits for the fight to thin out (Level 8-3 has four: 1.0-1.3 ms a frame,
// cc1-prof). The rewriter (PerfCrowdPasses.cs, HookEnemyCount) sends those two GetComponentInChildren<Enemy> calls here:
// the Enemy found under a character's root is kept by the root and given again while it exists. Everything else in the
// count (the tag search, life, ground box, activeInHierarchy, the AI type) is the game's, at every call.
// Same answers: a character's Enemy is the first in its hierarchy and the game never moves it under another root.
// Only a found Enemy is kept, so a root with none (or with its Enemy on an inactive object, which the game's call
// doesn't see) is searched each time, as the game does; a kept Enemy on an inactive object is then left out by the
// count's own activeInHierarchy test, as the game's null would be.
namespace MrbCompat
{
    public static class PerfCrowdEnemies
    {
        static readonly Dictionary<int, Component> byRoot = new Dictionary<int, Component>();
        public static int Found, Kept;

        public static void Configure(bool on)
        {
            PerfCrowdGate.EnemyCount = on;
            byRoot.Clear();
        }

        public static void SceneChanged()
        {
            byRoot.Clear();
        }

        // parent.GetComponentInChildren<Enemy>() (type is Enemy).
        public static Component EnemyIn(Transform parent, Type type)
        {
            if (!PerfCrowdGate.EnemyCount || (object)parent == null) return parent.GetComponentInChildren(type);
            int id = parent.GetInstanceID();
            Component kept;
            if (byRoot.TryGetValue(id, out kept))
            {
                if (kept != null)
                {
                    Kept++;
                    return kept;
                }
                byRoot.Remove(id);
            }
            Component found = parent.GetComponentInChildren(type);
            Found++;
            if (found != null)
            {
                if (byRoot.Count > 4096) byRoot.Clear();
                byRoot[id] = found;
            }
            return found;
        }
    }
}
