using UnityEngine;
using UnityEngine.SceneManagement;

// The lighting-options test scenes (ShaderTest -scene perf, TestPerfLights): shows each -mrb-lit / light setting in
// turn for `seconds` of real time through MrbCompat.PerfLights.Set, as the game would get them from args.txt,
// with a label (scene, option, frames per second over the option's time), then loads the next scene.
public class TestPerfCycle : MonoBehaviour
{
    public string nextScene;
    public float seconds = 10f;
    public string label;
    public string[] options =
    {
        "-mrb-lit game",
        "-mrb-lit onepass",
        "-mrb-lit list8 -mrb-light-tiles 0",
        "-mrb-lit list8",
        "-mrb-lit list",
    };

    int index = -1;
    float started;
    int frames;
    string shown = "";
    GUIStyle style;

    bool live;
    float liveFps;
    Vector3 cameraHome;
    // Level 5-5's BlinkingLight: every frame, each spot's intensity (5-8.5 while blinking) and range (100) written.
    public bool blink;
    // The game's quality level, Fantastic, as exported: shadow distance 0 (Simple has 20), vsync, LOD bias 2.
    public bool fantastic;
    Light[] spots;

    void Awake()
    {
        QualitySettings.pixelLightCount = 4;
        if (fantastic)
        {
            QualitySettings.shadowDistance = 0f;
            QualitySettings.lodBias = 2f;
            QualitySettings.vSyncCount = 1;
            QualitySettings.blendWeights = BlendWeights.FourBones;
            Debug.Log("MRB_PERFTEST quality as Fantastic: shadowDistance " + QualitySettings.shadowDistance);
        }
        live = Application.platform == RuntimePlatform.PSP2 && System.IO.File.Exists("ux0:data/MRB/perftest-live");
        started = Time.realtimeSinceStartup;
    }

    void Next()
    {
        index++;
        if (index >= options.Length)
        {
            if (!string.IsNullOrEmpty(nextScene)) SceneManager.LoadScene(nextScene);
            index = 0;
        }
        // Each option starts from the game's settings: the defaults first, then the option's flags.
        MrbCompat.PerfLights.Set("-mrb-lit game -mrb-light-mode game -mrb-pixel-lights 4 -mrb-light-cull - -mrb-light-min 0.001 -mrb-light-baked off -mrb-scene-lit - " + options[index]);
        started = Time.realtimeSinceStartup;
        frames = 0;
        Debug.Log("MRB_PERFTEST " + label + " option " + options[index]);
    }

    void Update()
    {
        if (blink)
        {
            if (spots == null)
                spots = System.Array.FindAll(FindObjectsOfType<Light>(), l => l.type == LightType.Spot);
            foreach (Light spot in spots)
            {
                spot.intensity = Random.Range(5f, 8.5f);
                spot.range = 100f;
            }
        }
        // Live mode (the file ux0:data/MRB/perftest-live exists): no cycling; the settings are whatever
        // ux0:data/MRB/lights.txt says, as in the game, and the label shows them.
        if (live)
        {
            frames++;
            float elapsedLive = Time.realtimeSinceStartup - started;
            if (elapsedLive > 2f) { liveFps = frames / elapsedLive; frames = 0; started = Time.realtimeSinceStartup; }
            shown = label + "  |  LIVE " + MrbCompat.PerfLights.Current.Replace("pixel_lights=quality ", "") + "  |  " + liveFps.ToString("F1") + " fps";
            return;
        }
        if (index < 0 || Time.realtimeSinceStartup - started > seconds)
        {
            if (index >= 0)
                Debug.Log("MRB_PERFTEST " + label + " fps " + (frames / (Time.realtimeSinceStartup - started)).ToString("F1"));
            Next();
        }
        frames++;
        // a slow sway, as the game's camera scrolls and shakes: the per-sprite light lists must not depend on it
        if (Camera.main != null)
        {
            if (cameraHome == Vector3.zero) cameraHome = Camera.main.transform.position;
            Camera.main.transform.position = cameraHome + new Vector3(Mathf.Sin(Time.realtimeSinceStartup * 0.7f) * 0.6f, 0f, 0f);
        }
        float elapsed = Time.realtimeSinceStartup - started;
        shown = label + "  |  " + options[index].Replace("-mrb-", "") + "  |  " + (elapsed > 1f ? (frames / elapsed).ToString("F1") : "-") + " fps";
    }

    void OnGUI()
    {
        if (style == null)
        {
            style = new GUIStyle(GUI.skin.label);
            style.fontSize = live ? 16 : 22;
            style.normal.textColor = Color.yellow;
        }
        GUI.Box(new Rect(0, 0, Screen.width, 34), GUIContent.none);
        GUI.Label(new Rect(8, 2, Screen.width - 16, 32), shown, style);
    }
}
