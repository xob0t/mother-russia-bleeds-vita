using System.Collections;

// Bridges Mother Russia Bleeds' GameAchievements.AchievementType unlocks and save loads into
// kit:compat/Trophies.cs (Media/Plugins/trophies.tsv + MrbTrophy.suprx). No-op off PS Vita.
namespace MrbCompat
{
    public static class TrophySync
    {
        public static void Unlock(object achievementType)
        {
            if (achievementType == null) return;
            string key = achievementType.ToString();
            if (string.IsNullOrEmpty(key) || key == "NONE") return;
            Trophies.Unlock(key);
        }

        public static void SyncDict(object achievementsDict)
        {
            IDictionary dict = achievementsDict as IDictionary;
            if (dict == null) return;
            foreach (DictionaryEntry entry in dict)
            {
                if (entry.Value is bool && (bool)entry.Value)
                    Unlock(entry.Key);
            }
        }
    }
}
