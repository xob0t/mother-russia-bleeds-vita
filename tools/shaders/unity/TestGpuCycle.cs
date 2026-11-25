using UnityEngine;

// ShaderTest -scene gpu (TestPerfGpu): shows each -mrb-gpu setting (docs/gpu.md) in turn for `seconds` through
// MrbCompat.PerfGpu.Set, as the game gets them from args.txt, with a label: the option, frames per second over its
// time, and PerfGpu's last MRB_GPU / MRB_GPU_OVERDRAW line.
public class TestGpuCycle : MonoBehaviour
{
    public float seconds = 8f;
    public string[] options =
    {
        "-mrb-gpu-bcg game",
        "-mrb-gpu-bcg auto",
        "-mrb-gpu-bcg auto -mrb-gpu-res 0.75",
        "-mrb-gpu-bcg auto -mrb-gpu-res 0.75 -mrb-gpu-res-filter point",
        "-mrb-gpu-bcg auto -mrb-gpu-res 0.5 -mrb-gpu-res-filter point",
        "-mrb-gpu-bcg auto -mrb-gpu-overdraw 2",
        "-mrb-gpu-bcg auto -mrb-gpu-overdraw 2 -mrb-gpu-overdraw-ui",
        "-mrb-gpu-bcg auto -mrb-gpu-particles 0.25",
        "-mrb-gpu-bcg auto -mrb-gpu-hide Background",
        "gamma 1.3 -mrb-gpu-bcg auto",
    };

    int index = -1;
    float started;
    int frames;
    string shown = "";
    GUIStyle style;

    void Next()
    {
        index = (index + 1) % options.Length;
        string option = options[index];
        Colorful.BrightnessContrastGamma bcg = GetComponent<Colorful.BrightnessContrastGamma>();
        if (bcg != null) bcg.Gamma = option.StartsWith("gamma ") ? float.Parse(option.Split(' ')[1]) : 1f;
        if (option.StartsWith("gamma ")) option = option.Substring(option.IndexOf('-'));
        // Each option starts from the defaults: no scaling, no overdraw, game particles.
        MrbCompat.PerfGpu.Set("-mrb-gpu-res native -mrb-gpu-overdraw off -mrb-gpu-particles 1 -mrb-gpu-hide - -mrb-gpu-probe 2 " + option);
        started = Time.realtimeSinceStartup;
        frames = 0;
        Debug.Log("MRB_GPUTEST option " + options[index]);
    }

    void Update()
    {
        if (index < 0 || Time.realtimeSinceStartup - started > seconds)
        {
            if (index >= 0) Debug.Log("MRB_GPUTEST fps " + (frames / (Time.realtimeSinceStartup - started)).ToString("F1"));
            Next();
        }
        frames++;
        float elapsed = Time.realtimeSinceStartup - started;
        string line = MrbCompat.PerfGpu.LastLine ?? "";
        int cut = line.IndexOf(" top=");
        if (cut > 0) line = line.Substring(0, cut);
        shown = options[index].Replace("-mrb-gpu-", "") + "  |  " + (elapsed > 1f ? (frames / elapsed).ToString("F1") : "-") + " fps\n" + line;
    }

    void OnGUI()
    {
        if (style == null)
        {
            style = new GUIStyle(GUI.skin.label);
            style.fontSize = 14;
            style.wordWrap = true;
            style.normal.textColor = Color.yellow;
        }
        GUI.Box(new Rect(0, 0, Screen.width, 70), GUIContent.none);
        GUI.Label(new Rect(6, 2, Screen.width - 12, 68), shown, style);
    }
}
