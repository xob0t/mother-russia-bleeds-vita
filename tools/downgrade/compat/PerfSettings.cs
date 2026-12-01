using System;
using System.Globalization;
using UnityEngine;

// Engine settings the performance work switches at run time (docs/perf.md), so the console can A/B them without
// a rebuild. Each flag's PS Vita default is the setting docs/perf.md measured best; elsewhere the default is the
// game's own (nothing is touched).
// (-mrb-pixel-lights and the other lighting switches are PerfLights.cs', the lighting agent's.)
//   -mrb-vsync <0|1|2|game>     QualitySettings.vSyncCount (Fantastic: 1)
//   -mrb-target-fps <n>         Application.targetFrameRate (with vsync 0: a cap)
// One MRB_PERF line says what was set.
namespace MrbCompat
{
    public static class PerfSettings
    {
        // The PS Vita defaults; -1 keeps the game's.
        const int VitaVsync = -1;

        static bool done;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            if (done) return;
            done = true;
            try
            {
                string line = "";
                int vsync = Setting("-mrb-vsync", Platform.Vita ? VitaVsync : -1);
                if (vsync >= 0)
                {
                    line += " vsync " + QualitySettings.vSyncCount + " -> " + vsync;
                    QualitySettings.vSyncCount = vsync;
                }
                int fps = Setting("-mrb-target-fps", -1);
                if (fps > 0)
                {
                    line += " target_fps " + Application.targetFrameRate + " -> " + fps;
                    Application.targetFrameRate = fps;
                }
                Debug.Log("MRB_PERF settings: quality " + QualitySettings.GetQualityLevel() + " (" + QualitySettings.names[QualitySettings.GetQualityLevel()] +
                          ") pixel_lights " + QualitySettings.pixelLightCount + " vsync " + QualitySettings.vSyncCount + " aa " + QualitySettings.antiAliasing +
                          (line.Length > 0 ? "; changed:" + line : "; unchanged"));
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_PERF settings failed: " + exception);
            }
        }

        // The flag's number, its "game" (-1), or the fallback.
        static int Setting(string flag, int fallback)
        {
            string word = Platform.Value(flag);
            if (word == null) return fallback;
            if (word == "game") return -1;
            int value;
            return int.TryParse(word, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : fallback;
        }
    }
}
