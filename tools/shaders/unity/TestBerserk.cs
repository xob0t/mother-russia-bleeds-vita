using UnityEngine;

// ShaderTest -scene berserk (TestPerfGpu.MakeBerserk): copies of the game's three Berserk camera effects, decompiled,
// with the game's names, so that MrbCompat's PerfGpuBerserk finds them as in the game; and TestBerserkCycle, which
// switches between no effect, the game's passes and the merged ones over game frames of Level 2-2 and 5-2.

public class GlitchEffect : MonoBehaviour
{
    public Shader shader;
    public Texture2D displacementMap;
    public float intensity = 5f;
    Material material;
    float glitchup, glitchdown, flicker, glitchupTime = 0.05f, glitchdownTime = 0.05f, flickerTime = 0.5f;

    void OnDisable()
    {
        if (material) DestroyImmediate(material);
    }

    void OnRenderImage(RenderTexture source, RenderTexture destination)
    {
        if (material == null) material = new Material(shader);
        material.SetFloat("_Intensity", intensity * 0.05f);
        material.SetTexture("_DispTex", displacementMap);
        float delta = Time.deltaTime;
        glitchup += delta * intensity;
        glitchdown += delta * intensity;
        flicker += delta * intensity;
        if (flicker > flickerTime)
        {
            material.SetFloat("filterRadius", Random.Range(-3f, 3f) * intensity);
            flicker = 0f;
            flickerTime = Random.value;
        }
        if (glitchup > glitchupTime) { glitchup = 0f; glitchupTime = Random.value / 10f; }
        if (glitchdown > glitchdownTime) { glitchdown = 0f; glitchdownTime = Random.value / 10f; }
        if (Random.value < 0.05f * intensity)
        {
            material.SetFloat("displace", Random.value * intensity);
            material.SetFloat("scale", 1f - Random.value * intensity);
            material.SetFloat("random", Random.value);
        }
        else material.SetFloat("displace", 0f);
        Graphics.Blit(source, destination, material);
    }
}

namespace UnityStandardAssets.ImageEffects
{
    public class ColorCorrectionRamp : MonoBehaviour
    {
        public Shader shader;
        public Texture textureRamp;
        Material material;

        void OnDisable()
        {
            if (material) DestroyImmediate(material);
        }

        void OnRenderImage(RenderTexture source, RenderTexture destination)
        {
            if (material == null) material = new Material(shader);
            material.SetTexture("_RampTex", textureRamp);
            Graphics.Blit(source, destination, material);
        }
    }
}

namespace Colorful
{
    public class LensDistortionBlur : MonoBehaviour
    {
        public enum QualityPreset { Low = 4, Medium = 8, High = 12, Custom = 13 }

        public Shader Shader;
        public QualityPreset Quality = QualityPreset.Medium;
        public int Samples = 10;
        public float Distortion = -0.2f;
        public float CubicDistortion;
        public float Scale = 1f;
        Material material;

        void OnDisable()
        {
            if (material) DestroyImmediate(material);
            material = null;
        }

        void OnRenderImage(RenderTexture source, RenderTexture destination)
        {
            if (material == null) material = new Material(Shader);
            int num = Quality != QualityPreset.Custom ? (int)Quality : Samples;
            material.SetVector("_Params", new Vector4(num, Distortion / num, CubicDistortion / num, Scale));
            Graphics.Blit(source, destination, material);
        }
    }
}

public class TestBerserkCycle : MonoBehaviour
{
    public float seconds = 6f;
    public SpriteRenderer background;
    public Sprite[] frames;
    public string[] options = { "off", "game", "merged", "lite" };
    public bool animate;  // the game's swing of the distortion; off: held at -0.2 (the strongest blur) for comparing shots

    int index = -1, frame;
    float started, dir = -1f;
    int frames_;
    string shown = "";
    GUIStyle style;
    GlitchEffect glitch;
    UnityStandardAssets.ImageEffects.ColorCorrectionRamp ramp;
    Colorful.LensDistortionBlur lens;

    void Start()
    {
        glitch = GetComponent<GlitchEffect>();
        ramp = GetComponent<UnityStandardAssets.ImageEffects.ColorCorrectionRamp>();
        lens = GetComponent<Colorful.LensDistortionBlur>();
    }

    void Next()
    {
        index++;
        if (index >= options.Length)
        {
            index = 0;
            frame = (frame + 1) % frames.Length;
            background.sprite = frames[frame];
        }
        string option = options[index];
        bool on = option != "off";
        // As CameraZoom.ActiveBerserk / EndBerserk do.
        glitch.enabled = on;
        ramp.enabled = on;
        lens.enabled = on;
        MrbCompat.PerfGpu.Set("-mrb-gpu-berserk " + (on ? option : "game") + " -mrb-gpu-probe 2");
        started = Time.realtimeSinceStartup;
        frames_ = 0;
        Debug.Log("MRB_GPUTEST berserk " + option);
    }

    void Update()
    {
        if (index < 0 || Time.realtimeSinceStartup - started > seconds)
        {
            if (index >= 0) Debug.Log("MRB_GPUTEST fps " + (frames_ / (Time.realtimeSinceStartup - started)).ToString("F1"));
            Next();
        }
        // CameraZoom.Update's swing of the blur's distortion between 0 and -0.2.
        if (lens.enabled && animate)
        {
            lens.Distortion += Time.deltaTime * dir;
            if (lens.Distortion <= -0.2f) dir = 1f;
            else if (lens.Distortion >= 0f) dir = -1f;
        }
        frames_++;
        float elapsed = Time.realtimeSinceStartup - started;
        shown = "berserk " + options[index] + "  frame " + frame + "  |  " + (elapsed > 1f ? (frames_ / elapsed).ToString("F1") : "-") + " fps  dist " +
                lens.Distortion.ToString("F2");
    }

    void OnGUI()
    {
        if (style == null)
        {
            style = new GUIStyle(GUI.skin.label);
            style.fontSize = 16;
            style.normal.textColor = Color.yellow;
        }
        GUI.Box(new Rect(0, 0, Screen.width, 26), GUIContent.none);
        GUI.Label(new Rect(6, 2, Screen.width - 12, 24), shown, style);
    }
}
