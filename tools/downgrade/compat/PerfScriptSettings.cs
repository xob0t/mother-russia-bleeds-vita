using System;
using System.Collections.Generic;
using UnityEngine;

// PerfScript's switches (docs/script.md). Each is read from args.txt at start and from perf.txt when that changes;
// "game" restores the game's behaviour. The hooks read static fields only (one bool per call when off).
namespace MrbCompat
{
    public static class PerfScriptSettings
    {
        // Flag, PS Vita default, what the hooks see.
        sealed class Switch
        {
            public readonly string Flag, VitaDefault;
            public string Value = "game";
            public Switch(string flag, string vitaDefault) { Flag = flag; VitaDefault = vitaDefault; }
        }

        static readonly List<Switch> switches = new List<Switch>();
        static string last;
        static readonly Switch uiHidden = Add("-mrb-script-ui-hidden", "on");
        static readonly Switch offscreen = Add("-mrb-script-offscreen", "on");

        static Switch Add(string flag, string vitaDefault)
        {
            var s = new Switch(flag, vitaDefault);
            switches.Add(s);
            return s;
        }

        // Applies the flags found in words; at start, flags not given take their PS Vita default (on the PS Vita).
        public static void Read(string[] words, bool start)
        {
            bool changed = false;
            foreach (Switch s in switches)
            {
                int i = Array.IndexOf(words, s.Flag);
                string value = i >= 0 && i + 1 < words.Length ? words[i + 1] : start ? (Platform.Vita ? s.VitaDefault : "game") : null;
                if (value == null || value == s.Value && !start) continue;
                s.Value = value;
                changed = true;
            }
            if (!changed && !start) return;
            Apply();
            string line = "";
            foreach (Switch s in switches) line += " " + s.Flag.Substring(5) + "=" + s.Value;
            if (line == last) return;
            last = line;
            Debug.Log("MRB_SCRIPT " + (start ? "settings" : "live (perf.txt)") + ":" + line);
        }

        static void Apply()
        {
            PerfScriptUi.Set(uiHidden.Value == "on");
            PerfScriptDecor.On = offscreen.Value == "on";
        }

        static int frames;
        static float nextReport = 10f;

        // Once a frame, from PerfScript.Update: every 10 s, what the off-screen tests skipped per frame.
        public static void Frame()
        {
            frames++;
            if (Time.realtimeSinceStartup < nextReport) return;
            nextReport = Time.realtimeSinceStartup + 10f;
            if (PerfScriptDecor.spotsSkipped + PerfScriptDecor.spritesSkipped + PerfScriptDecor.wigglesSkipped > 0)
                Debug.Log("MRB_SCRIPT offscreen " + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name.Replace(' ', '_') +
                          ": skipped per frame spots=" + DiagFlags.F((double)PerfScriptDecor.spotsSkipped / frames, 1) +
                          " sprites=" + DiagFlags.F((double)PerfScriptDecor.spritesSkipped / frames, 1) +
                          " wiggles=" + DiagFlags.F((double)PerfScriptDecor.wigglesSkipped / frames, 1));
            PerfScriptDecor.spotsSkipped = PerfScriptDecor.spritesSkipped = PerfScriptDecor.wigglesSkipped = 0;
            frames = 0;
        }
    }
}
