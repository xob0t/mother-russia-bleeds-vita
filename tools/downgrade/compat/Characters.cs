using System.Linq;
using UnityEngine;

// The four playable characters, loaded when the game first needs one (the asset side: tools/rewriter/
// character_assets.py; the rewriter pass LoadCharactersOnDemand, rewriter/Passes.cs; docs/code.md).
// Every level's GameManager listed all four characters' prefabs and spawn prefabs (player_prefabs,
// player_spawn_prefabs), so each level loaded all four, and its static copy (current_player_prefabs,
// current_player_spawn_prefabs, cloned at the first level) kept them until the menu. In the PS Vita project the
// prefabs live in Resources/MrbPlayers and the scenes' entries are empty; the game's reads of the four arrays come
// here:
// - a read of player_prefabs[i] or player_spawn_prefabs[i] answers the scene's entry, or when it is empty the prefab
//   loaded by name (Prefab);
// - the static copy is made of markers, not of the scene's entries (CurrentArray): in it the game sets an entry to
//   null when the character is taken (SelectPlayer) and puts it back when it is free again (ReAddPlayer), so "not
//   loaded yet" is a marker, a hidden GameObject, and null keeps meaning taken. A read of an entry for its object
//   loads the marker's character (Current); the game's null tests read the entry as it is;
// - where the game only stores or passes an entry without using it (ReAddPlayer, the unused prefab argument of
//   PlayerSelection.Init) it gets the marker (Unloaded), so nothing loads;
// - going back to the menu (GameManager.ResetPlayers, which drops the static copy) drops the loaded prefabs, and the
//   Loading scene's single load unloads the ones nothing uses; with -mrb-chars-keep they stay (Release, Trim).
// With the game's own data (the PC game: the scenes' entries are there) every rule answers what the game read.
// The chosen characters are preloaded when a fighter is confirmed on the menu (Chosen, -mrb-chars-early), and
// otherwise during the loading screen (Preload).
// MRB_CHARACTERS lines log each load, and with -mrb-char-census the loaded characters' textures at each level.
namespace MrbCompat
{
    public static class Characters
    {
        // Character index -> prefab names in Resources/MrbPlayers (character_assets.CHARACTERS).
        static readonly string[] Prefabs = { "SergueiPrefab", "IvanPrefab", "NatashaPrefab", "BorisPrefab" };
        static readonly string[] Spawns = { "SergeiSpawnPrefab", "IvanSpawnPrefab", "NatashaSpawnPrefab", "BorisSpawnPrefab" };
        const string Folder = "MrbPlayers/";

        static readonly GameObject[] loaded = new GameObject[4], loadedSpawns = new GameObject[4];
        static GameObject marker;

        static GameObject Marker
        {
            get
            {
                if (marker == null)
                {
                    marker = new GameObject("MrbCharacterNotLoaded");
                    marker.SetActive(false);
                    marker.hideFlags = HideFlags.HideAndDontSave;
                    Object.DontDestroyOnLoad(marker);
                }
                return marker;
            }
        }

        // -mrb-chars-simulate (for the PC game, whose scenes still list the characters): every rule acts as if the
        // scenes' entries were empty, and "loading" takes the prefab from the scene's array instead of Resources. The
        // markers, the null tests, the loads and the release then run as on the PS Vita; the memory doesn't change.
        static bool? simulate;
        static readonly GameObject[][] store = new GameObject[2][];

        static bool Simulate
        {
            get
            {
                if (simulate == null) simulate = System.Array.IndexOf(Platform.Args, "-mrb-chars-simulate") >= 0;
                return simulate.Value;
            }
        }

        // -mrb-chars-keep on|game (PS Vita default on). game: going back to the menu drops the loaded prefabs
        // (Release) and the Single load at the next START unloads them, so a game started again with the same
        // fighter read it again from the memory card, queued behind the level. The level woke with that read still
        // holding Unity's loading lock: its next frame froze 4.2-5.6 s on the lock, then the game waited 1.6-2.2 s
        // more for the prefab (the 11 later menu-to-level loads of the 2026-11-27 sweep). on: the prefabs stay over
        // the menu, and a level started from the menu drops only the ones no player chose (Trim), before its Single
        // load unloads them. The menu held them before too (Release drops references only, and the next Single load
        // is the START), so the menu's memory doesn't change for the same fighter; a new fighter's prefabs come on
        // top of the old one's until START.
        static bool? keep, early;

        static bool Keep
        {
            get
            {
                if (keep == null) keep = (Platform.Value("-mrb-chars-keep") ?? (Platform.Vita ? "on" : "game")) == "on";
                return keep.Value;
            }
        }

        // -mrb-chars-early on|game (PS Vita default on): the preload starts when a fighter is confirmed on the menu
        // (Menu.ValidatePlayer, bots too), not behind the level's LoadSceneAsync, so it reads while the player picks
        // a syringe. PerfLoad.Hold keeps START's synchronous load of the Loading scene from waiting for it frozen.
        static bool Early
        {
            get
            {
                if (early == null) early = (Platform.Value("-mrb-chars-early") ?? (Platform.Vita ? "on" : "game")) == "on";
                return early.Value;
            }
        }

        // Every preload not finished yet, dropped ones too: a synchronous load waits for them all (PerfLoad.Hold).
        static readonly System.Collections.Generic.List<ResourceRequest> reading = new System.Collections.Generic.List<ResourceRequest>();

        public static bool Reading
        {
            get
            {
                reading.RemoveAll(r => r == null || r.isDone);
                return reading.Count > 0;
            }
        }

        static GameObject Load(int index, bool spawn)
        {
            if (index < 0 || index >= Prefabs.Length) return null;
            GameObject[] cache = spawn ? loadedSpawns : loaded;
            if (cache[index] != null) return cache[index];
            string name = (spawn ? Spawns : Prefabs)[index];
            float started = Time.realtimeSinceStartup;
            GameObject[] scene = store[spawn ? 1 : 0];
            ResourceRequest request = (spawn ? preloadSpawns : preloads)[index];
            string how = "";
            if (Simulate) cache[index] = scene == null ? null : scene[index];
            else if (request != null)
            {
                // Preloaded: asset waits for the rest of the read if it isn't done yet.
                how = request.isDone ? " (preloaded)" : " (preload still running: waited)";
                cache[index] = request.asset as GameObject;
            }
            else cache[index] = Resources.Load(Folder + name, typeof(GameObject)) as GameObject;
            (spawn ? preloadSpawns : preloads)[index] = null;
            resident[index] = true;
            Debug.Log("MRB_CHARACTERS loaded " + name + " in " + ((Time.realtimeSinceStartup - started) * 1000f).ToString("F0") + " ms" + how +
                      (cache[index] == null ? " (MISSING from Resources/" + Folder + ")" : ""));
            return cache[index];
        }

        // The first read of a fighter's prefab loaded it synchronously after the loading screen's START: an 11 s freeze
        // on the console (SergueiPrefab, 10.7-11.6 s). An asynchronous load of each chosen character's two prefabs
        // (PlayerPrefs Player1-4: 1-4, or -1 for an empty slot, bots included) starts right after the level's
        // LoadSceneAsync (PerfLoad.Track), or earlier, at the fighter's selection (Chosen, -mrb-chars-early), and Load
        // takes the result. A request doesn't hold its asset through UnloadUnusedAssets, so a finished one moves to
        // loaded before a Single load (Settle). -mrb-chars-preload off turns it off.
        static readonly ResourceRequest[] preloads = new ResourceRequest[4], preloadSpawns = new ResourceRequest[4];

        public static void Preload(string level)
        {
            if (level == "Menu" || level == "Loading") return;
            PreloadChosen("for " + level);
        }

        // Menu.ValidatePlayer, at its end: a player (or a bot) confirmed a fighter (PlayerPrefs Player<n>).
        public static void Chosen()
        {
            if (Early) PreloadChosen("at the fighter's selection", true);
        }

        // The early preload's budget. Confirming and cancelling fighters on the menu adds them up: what a request read
        // stays in memory until the next Single load (START), referenced or not. -mrb-chars-early-max <n> (default 3)
        // is how many fighters may be in memory on the menu, counting the new one; -mrb-chars-early-free <MB> (default
        // 120) the free main memory an early preload needs. Over either, the fighter loads behind the level instead
        // (Preload), as with -mrb-chars-early game. resident: the fighters read since the last Single load, whatever
        // still references them (ResetResident, from the Loading scene's Awake).
        static readonly bool[] resident = new bool[4];
        static int earlyMax = -1;
        static float earlyFree = -1f;

        public static void ResetResident()
        {
            for (int i = 0; i < resident.Length; i++) resident[i] = loaded[i] != null || preloads[i] != null || loadedSpawns[i] != null || preloadSpawns[i] != null;
        }

        static string BudgetSkips(System.Collections.Generic.List<int> wanted)
        {
            if (earlyMax < 0)
            {
                earlyMax = (int)DiagFlags.Number("-mrb-chars-early-max", 3f);
                earlyFree = DiagFlags.Number("-mrb-chars-early-free", 120f);
            }
            int count = 0;
            for (int i = 0; i < resident.Length; i++) if (resident[i] || wanted.Contains(i)) count++;
            if (count > earlyMax) return count + " fighters would be in memory on the menu (at most " + earlyMax + ")";
            if (Platform.Vita)
            {
                double free = DiagHeartbeat.Free(0) / 1048576.0;
                if (free < earlyFree) return "free main memory " + free.ToString("F0") + " MB (below " + earlyFree.ToString("F0") + ")";
            }
            return null;
        }

        static string MemoryNow()
        {
            if (!Platform.Vita) return "";
            return " (free main " + (DiagHeartbeat.Free(0) / 1048576.0).ToString("F1") + " MB, cdram " + (DiagHeartbeat.Free(1) / 1048576.0).ToString("F1") + " MB)";
        }

        static void PreloadChosen(string why, bool early = false)
        {
            try
            {
                if (Simulate || Platform.Value("-mrb-chars-preload") == "off") return;
                reading.RemoveAll(r => r == null || r.isDone);
                var wanted = new System.Collections.Generic.List<int>();
                for (int player = 1; player <= 4; player++)
                {
                    int index = PlayerPrefs.GetInt("Player" + player, -1) - 1;
                    if (index >= 0 && index < Prefabs.Length && !resident[index] && (loaded[index] == null || loadedSpawns[index] == null) && !wanted.Contains(index)) wanted.Add(index);
                }
                if (early && wanted.Count > 0)
                {
                    string skip = BudgetSkips(wanted);
                    if (skip != null)
                    {
                        Debug.Log("MRB_CHARACTERS early preload of " + string.Join(", ", wanted.Select(i => Prefabs[i]).ToArray()) + " skipped: " + skip +
                                  "; it loads behind the level" + MemoryNow());
                        return;
                    }
                }
                var started = new System.Collections.Generic.List<string>();
                for (int player = 1; player <= 4; player++)
                {
                    int index = PlayerPrefs.GetInt("Player" + player, -1) - 1;
                    if (index < 0 || index >= Prefabs.Length) continue;
                    if (loaded[index] == null && preloads[index] == null)
                    {
                        preloads[index] = Resources.LoadAsync(Folder + Prefabs[index], typeof(GameObject));
                        resident[index] = true;
                        reading.Add(preloads[index]);
                        started.Add(Prefabs[index]);
                    }
                    if (loadedSpawns[index] == null && preloadSpawns[index] == null)
                    {
                        preloadSpawns[index] = Resources.LoadAsync(Folder + Spawns[index], typeof(GameObject));
                        resident[index] = true;
                        reading.Add(preloadSpawns[index]);
                        started.Add(Spawns[index]);
                    }
                }
                if (started.Count > 0) Debug.Log("MRB_CHARACTERS preloading " + string.Join(", ", started.ToArray()) + " " + why + MemoryNow());
            }
            catch (System.Exception exception)
            {
                Debug.LogError("MRB_CHARACTERS preload failed: " + exception);
            }
        }

        // player_prefabs[index] / player_spawn_prefabs[index]: the scene's entry, else the prefab loaded.
        public static GameObject Prefab(GameObject[] array, int index, bool spawn)
        {
            if (Simulate) store[spawn ? 1 : 0] = array;
            GameObject entry = Simulate ? null : array[index];
            return entry != null ? entry : Load(index, spawn);
        }

        // The static copy, made where the game clones player_prefabs (or player_spawn_prefabs): the clone itself when
        // the scene has its entries, else a marker per character.
        public static object CurrentArray(object clone, bool spawn)
        {
            var array = clone as GameObject[];
            if (Simulate && array != null) store[spawn ? 1 : 0] = array;
            if (array == null || (!Simulate && array.Any(entry => entry != null))) return clone;
            return Enumerable.Repeat(Marker, array.Length).ToArray();
        }

        // current_player_prefabs[index] / current_player_spawn_prefabs[index] read for its object: null (taken) stays
        // null, a marker becomes its character.
        public static GameObject Current(GameObject[] array, int index, bool spawn)
        {
            GameObject entry = array[index];
            if (entry != null && entry == marker) return Load(index, spawn);
            return entry;
        }

        // player_prefabs[index] stored or passed without being used: the scene's entry, else the marker.
        public static GameObject Unloaded(GameObject[] array, int index, bool spawn)
        {
            GameObject entry = Simulate ? null : array[index];
            return entry != null ? entry : Marker;
        }

        // GameManager.ResetPlayers, which drops the static copy (back to the menu, the menu's own awake, Level
        // 1-Intro). With -mrb-chars-keep the loaded and preloading prefabs stay.
        public static void Release()
        {
            int count = loaded.Count(p => p != null) + loadedSpawns.Count(p => p != null);
            store[0] = store[1] = null;
            if (Keep)
            {
                if (count > 0) Debug.Log("MRB_CHARACTERS kept " + count + " prefabs (" + Names() + ")");
                return;
            }
            if (count > 0) Debug.Log("MRB_CHARACTERS released " + count + " prefabs");
            for (int i = 0; i < loaded.Length; i++) loaded[i] = loadedSpawns[i] = null;
            for (int i = 0; i < preloads.Length; i++) preloads[i] = preloadSpawns[i] = null;
        }

        // GameManager.LoadLevel from the menu to a level (PerfLoad.Hold, before the Single load): with
        // -mrb-chars-keep, the kept or preloading characters that no player chose (PlayerPrefs Player1-4) are
        // dropped, so the Single load unloads them.
        public static void Trim(string from, string to)
        {
            Settle();
            if (!Keep || from != "Menu" || to == "Menu" || to == "Loading") return;
            var chosen = new bool[Prefabs.Length];
            for (int player = 1; player <= 4; player++)
            {
                int index = PlayerPrefs.GetInt("Player" + player, -1) - 1;
                if (index >= 0 && index < chosen.Length) chosen[index] = true;
            }
            var dropped = new System.Collections.Generic.List<string>();
            for (int i = 0; i < Prefabs.Length; i++)
            {
                if (chosen[i]) continue;
                if (loaded[i] != null || preloads[i] != null) dropped.Add(Prefabs[i]);
                if (loadedSpawns[i] != null || preloadSpawns[i] != null) dropped.Add(Spawns[i]);
                loaded[i] = loadedSpawns[i] = null;
                preloads[i] = preloadSpawns[i] = null;
            }
            if (dropped.Count > 0) Debug.Log("MRB_CHARACTERS dropped " + string.Join(", ", dropped.ToArray()) + " (not chosen) for " + to);
        }

        // A finished preload's prefab moves to loaded (PerfLoad.Hold, before LoadLevel's Single load). A
        // ResourceRequest doesn't keep its asset through Resources.UnloadUnusedAssets: a fighter preloaded on the
        // menu was unloaded by START's Single load, and the level's first read loaded it again synchronously (8.7 s
        // frozen at PRESS START, 2026-11-27 ex2).
        public static void Settle()
        {
            for (int i = 0; i < Prefabs.Length; i++)
            {
                if (preloads[i] != null && preloads[i].isDone)
                {
                    if (loaded[i] == null) loaded[i] = preloads[i].asset as GameObject;
                    preloads[i] = null;
                }
                if (preloadSpawns[i] != null && preloadSpawns[i].isDone)
                {
                    if (loadedSpawns[i] == null) loadedSpawns[i] = preloadSpawns[i].asset as GameObject;
                    preloadSpawns[i] = null;
                }
            }
        }

        static string Names()
        {
            var names = new System.Collections.Generic.List<string>();
            for (int i = 0; i < Prefabs.Length; i++)
            {
                if (loaded[i] != null) names.Add(Prefabs[i]);
                if (loadedSpawns[i] != null) names.Add(Spawns[i]);
            }
            return string.Join(", ", names.ToArray());
        }

        static bool? censusFlag;

        // -mrb-chars-bot <1-4> (a test of co-op): each GameManager.LoadLevel of a level, while player 1 is set and player
        // 2 isn't, makes player 2 a bot with that character (PlayerPrefs Player2, Bot2, Syringe2, as the player
        // selection's ADD A BOT does), so the level spawns it through SpawnNewPlayer.
        static int cycle;

        public static void TestBot(string level)
        {
            // -mrb-chars-cycle (a test of switching): each level loaded from the menu gives player 1 the next character.
            if (System.Array.IndexOf(Platform.Args, "-mrb-chars-cycle") >= 0 && level != "Menu" && level != "Loading" &&
                PlayerPrefs.GetInt("Player1", -1) != -1 && UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == "Menu")
            {
                PlayerPrefs.SetInt("Player1", cycle % 4 + 1);
                Debug.Log("MRB_CHARACTERS test cycle: player 1 is character " + (cycle % 4 + 1) + " for " + level);
                cycle++;
            }
            string value = Platform.Value("-mrb-chars-bot");
            int character;
            if (value == null || !int.TryParse(value, out character) || level == "Menu" || level == "Loading") return;
            if (PlayerPrefs.GetInt("Player1", -1) == -1 || PlayerPrefs.GetInt("Player2", -1) != -1) return;
            PlayerPrefs.SetInt("Player2", Mathf.Clamp(character, 1, 4));
            PlayerPrefs.SetInt("Bot2", 1);
            PlayerPrefs.SetInt("Syringe2", 0);
            Debug.Log("MRB_CHARACTERS test bot: player 2 is character " + character + " for " + level);
        }

        static string censusScene;
        static float censusSince;

        // -mrb-char-census: 5 s into each scene (GameManager.Update calls this each frame), the loaded textures of each
        // character, their count and size (width x height x 4 bytes, the uncompressed size: a comparison, not the
        // memory used).
        public static void Census(string scene)
        {
            if (censusFlag == null) censusFlag = System.Array.IndexOf(Platform.Args, "-mrb-char-census") >= 0;
            if (!censusFlag.Value) return;
            float now = Time.realtimeSinceStartup;
            if (scene != censusScene)
            {
                censusScene = scene;
                censusSince = now;
                return;
            }
            if (censusSince < 0 || now - censusSince < 5f) return;
            censusSince = -1;
            // The characters' textures by name: Serguei_*, Ivan_*, Natasha_*, and J4_* for Boris (the game's "player 4").
            string[] names = { "SERGUEI", "IVAN", "NATASHA", "J4_" };
            int[] counts = new int[4];
            long[] bytes = new long[4];
            foreach (Texture2D texture in Resources.FindObjectsOfTypeAll<Texture2D>())
            {
                string name = texture.name.ToUpperInvariant();
                for (int i = 0; i < names.Length; i++)
                    if (name.StartsWith(names[i]))
                    {
                        counts[i]++;
                        bytes[i] += (long)texture.width * texture.height * 4;
                    }
            }
            Debug.Log("MRB_CHAR_CENSUS scene=" + scene + " " + string.Join(" ", names.Select((n, i) => n + "=" + counts[i] + "/" + (bytes[i] / 1048576.0).ToString("F1") + "MB").ToArray()) +
                      " players=" + Players());
        }

        // GameManager.players' characters (Player.char_name, is_bot), by reflection: MrbCompat doesn't reference the game.
        static string Players()
        {
            try
            {
                System.Type manager = System.AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("GameManager", false)).FirstOrDefault(t => t != null);
                var players = manager.GetField("players", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null) as System.Array;
                return string.Join(",", players.Cast<object>().Where(p => p != null && !p.Equals(null)).Select(p =>
                    p.GetType().GetField("char_name").GetValue(p) + ((bool)p.GetType().GetField("is_bot").GetValue(p) ? "(bot)" : "")).ToArray());
            }
            catch (System.Exception exception)
            {
                return "? (" + exception.GetType().Name + ")";
            }
        }
    }
}
