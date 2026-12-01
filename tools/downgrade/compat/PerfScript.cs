using System;
using System.Reflection;
using UnityEngine;

// The game's per-frame scripts other than the characters, the physics and the lights (docs/script.md): settings,
// read from ux0:data/MRB/args.txt at start and from ux0:data/MRB/perf.txt every 2 s (live A/B). Off the PS Vita
// nothing changes unless a flag is given. One MRB_SCRIPT line says what is set.
// Installed after the first scene (RuntimeInitializeOnLoadMethod, the PS Vita) and from GameManager.Awake and
// Toolbox.Awake (rewriter/PerfScriptPasses.cs, HookPerfScriptInstall), for the PC copy.
//   -mrb-script-trace <s>    MRB_SCRIPT_UI: what uGUI rebuilds each frame (PerfScriptTrace.cs; measuring aid)
//   -mrb-script-pc-ui        PC copy only: install PerfUi too (its RuntimeInitializeOnLoadMethod doesn't run there),
//                            so a PC run has the PS Vita's HUD modes (-mrb-ui-anim ...)
namespace MrbCompat
{
    public class PerfScript : MonoBehaviour
    {
        static bool installed;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        public static void Install()
        {
            if (installed) return;
            installed = true;
            try
            {
                PerfScriptSettings.Read(Platform.Args, true);
                float trace = DiagFlags.Number("-mrb-script-trace", 0f);
                if (trace > 0f) PerfScriptTrace.Start(trace);
                if (!Platform.Vita && DiagFlags.Has("-mrb-script-pc-ui"))
                {
                    MethodInfo ui = typeof(PerfUi).GetMethod("Install", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                    if (ui != null) ui.Invoke(null, null);
                }
                var host = new GameObject("MrbPerfScript");
                host.hideFlags = HideFlags.HideAndDontSave;
                DontDestroyOnLoad(host);
                host.AddComponent<PerfScript>();
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_SCRIPT install failed: " + exception);
            }
        }

        float nextLive;
        string liveText = "";

        static readonly int costUpdate = PerfCost.Id("PerfScript.Update");

        void Update()
        {
            long costStart = PerfCost.Start();
            try { UpdateTimed(); }
            finally { PerfCost.Stop(costUpdate, costStart); }
        }

        void UpdateTimed()
        {
            PerfScriptSettings.Frame();
            if (!Platform.Vita || Time.unscaledTime < nextLive) return;
            nextLive = Time.unscaledTime + 2f;
            try
            {
                string path = Platform.DataFolder + "/perf.txt";
                string text = System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : "";
                if (text == liveText) return;
                liveText = text;
                string[] words = text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                PerfScriptSettings.Read(words, false);
            }
            catch (Exception exception)
            {
                Debug.Log("MRB_SCRIPT live read failed: " + exception.Message);
            }
        }
    }
}
