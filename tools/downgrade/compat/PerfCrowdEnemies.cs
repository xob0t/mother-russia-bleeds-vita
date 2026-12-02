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
        static readonly Dictionary<int, Component> byRootEnemy = new Dictionary<int, Component>();
        static readonly Dictionary<int, Component> byRootCharacter = new Dictionary<int, Component>();
        static readonly Dictionary<int, Component> byRootPlayer = new Dictionary<int, Component>();
        static readonly Dictionary<int, float> notPlayerUntil = new Dictionary<int, float>();
        static readonly Dictionary<string, GameObject[]> tagCache = new Dictionary<string, GameObject[]>();
        static int tagFrame = -1, tagSpawn = -1, lastForceCheck = -10, lastForceSpawn = -1;
        public static int Found, Kept;

        public static void Configure(bool on)
        {
            PerfCrowdGate.EnemyCount = on;
            ClearAll();
        }

        public static void SceneChanged()
        {
            ClearAll();
        }

        static void ClearAll()
        {
            byRootEnemy.Clear();
            byRootCharacter.Clear();
            byRootPlayer.Clear();
            notPlayerUntil.Clear();
            tagCache.Clear();
            tagFrame = -1;
            tagSpawn = -1;
            lastForceCheck = -10;
            lastForceSpawn = -1;
        }

        // Throttle redundant GameManager.ForceCheckEnemies() calls (3-4 SpawnCheckpoints call it every single frame
        // while waiting for a wave to clear in Levels 2-2 and 8-3). Never skip when enemies is empty (wave completion
        // / CameraCheckpoint unlock gates) or after any new spawn (PerfSpawn.Made), so newly spawned enemies are
        // counted immediately on the next frame.
        public static bool SkipForceCheck(object enemies)
        {
            if (!PerfCrowdGate.EnemyCount || enemies == null) return false;
            var col = enemies as System.Collections.ICollection;
            int frame = Time.frameCount;
            int spawn = PerfSpawn.Made;
            if (col == null || col.Count == 0 || spawn != lastForceSpawn)
            {
                lastForceCheck = frame;
                lastForceSpawn = spawn;
                return false;
            }
            if (frame >= lastForceCheck && frame - lastForceCheck < 4)
            {
                Kept++;
                return true;
            }
            lastForceCheck = frame;
            lastForceSpawn = spawn;
            return false;
        }

        static Component Lookup(Dictionary<int, Component> cache, Transform parent, Type type)
        {
            if (!PerfCrowdGate.EnemyCount || (object)parent == null) return parent.GetComponentInChildren(type);
            int id = parent.GetInstanceID();
            Component kept;
            if (cache.TryGetValue(id, out kept))
            {
                if (kept != null)
                {
                    Kept++;
                    return kept;
                }
                cache.Remove(id);
            }
            Component found = parent.GetComponentInChildren(type);
            Found++;
            if (found != null)
            {
                if (cache.Count > 4096) cache.Clear();
                cache[id] = found;
            }
            return found;
        }

        // parent.GetComponentInChildren<Enemy>() (type is Enemy).
        public static Component EnemyIn(Transform parent, Type type)
        {
            return Lookup(byRootEnemy, parent, type);
        }

        // parent.GetComponentInChildren<Character>() (type is Character).
        public static Component CharacterIn(Transform parent, Type type)
        {
            return Lookup(byRootCharacter, parent, type);
        }

        // parentGameObject.GetComponentInChildren<Character>() (type is Character).
        public static Component CharacterInGo(GameObject parent, Type type)
        {
            if ((object)parent == null) return null;
            return Lookup(byRootCharacter, parent.transform, type);
        }

        // parent.GetComponentInChildren<Player>() (type is Player), with short negative caching for non-Player roots.
        public static Component PlayerIn(Transform parent, Type type)
        {
            if (!PerfCrowdGate.EnemyCount || (object)parent == null) return parent.GetComponentInChildren(type);
            int id = parent.GetInstanceID();
            Component kept;
            if (byRootPlayer.TryGetValue(id, out kept))
            {
                if (kept != null)
                {
                    Kept++;
                    return kept;
                }
                byRootPlayer.Remove(id);
            }
            float until;
            if (notPlayerUntil.TryGetValue(id, out until) && Time.time < until)
            {
                Kept++;
                return null;
            }
            Component found = parent.GetComponentInChildren(type);
            Found++;
            if (found != null)
            {
                notPlayerUntil.Remove(id);
                if (byRootPlayer.Count > 1024) byRootPlayer.Clear();
                byRootPlayer[id] = found;
            }
            else
            {
                if (notPlayerUntil.Count > 4096) notPlayerUntil.Clear();
                notPlayerUntil[id] = Time.time + 2f;
            }
            return found;
        }

        // Per-frame cached GameObject.FindGameObjectsWithTag for Enemy.FindTargets / GameManager enemy counts.
        // Invalidates on frame change or any Instantiate/AddComponent (PerfSpawn.Made) so same-frame spawns are seen.
        public static GameObject[] FindByTag(string tag)
        {
            if (!PerfCrowdGate.EnemyCount || tag == null) return GameObject.FindGameObjectsWithTag(tag);
            int frame = Time.frameCount;
            int spawn = PerfSpawn.Made;
            if (frame != tagFrame || spawn != tagSpawn)
            {
                tagCache.Clear();
                tagFrame = frame;
                tagSpawn = spawn;
            }
            GameObject[] cached;
            if (tagCache.TryGetValue(tag, out cached))
            {
                Kept++;
                return cached;
            }
            cached = GameObject.FindGameObjectsWithTag(tag);
            Found++;
            tagCache[tag] = cached;
            return cached;
        }
    }
}
