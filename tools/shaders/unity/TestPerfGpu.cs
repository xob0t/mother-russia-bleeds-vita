using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UI;

// ShaderTest -scene gpu: the GPU switches (MrbCompat PerfGpu*, docs/gpu.md) on the PS Vita player. One scene with the
// game's camera (orthographic 5.4, 960x544, the test copy of Colorful.BrightnessContrastGamma on it), a game frame as
// the background (a 960x544 PC screenshot of Level 3-2, point-filtered at one texel per pixel: what scaling does to
// pixel art shows on it), alpha-blended layers over it on layer Background, characters, a rain-like particle system,
// and a ScreenSpaceCamera canvas with text and a panel (the HUD's path). TestGpuCycle switches through the options.
public static class TestPerfGpu
{
    const int Background = 18;
    const string BackgroundSource = "work/scratch/gpu/frame_3-2.png";

    static Sprite Import(string path, Texture2D texture, float ppu, bool point)
    {
        Directory.CreateDirectory("Assets/Gen");
        if (texture != null) File.WriteAllBytes(path, texture.EncodeToPNG());
        AssetDatabase.ImportAsset(path);
        TextureImporter importer = (TextureImporter)AssetImporter.GetAtPath(path);
        importer.textureType = TextureImporterType.Sprite;
        importer.spritePixelsPerUnit = ppu;
        importer.mipmapEnabled = false;
        importer.npotScale = TextureImporterNPOTScale.None;
        importer.filterMode = point ? FilterMode.Point : FilterMode.Bilinear;
        importer.textureFormat = TextureImporterFormat.AutomaticTruecolor;
        importer.SaveAndReimport();
        return AssetDatabase.LoadAssetAtPath<Sprite>(path);
    }

    static Sprite Haze()
    {
        // A soft, mostly transparent full-screen layer (fog, light shafts): costs a full blended pass, shows little.
        const int w = 128, h = 72;
        Texture2D t = new Texture2D(w, h, TextureFormat.RGBA32, false);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float a = 0.12f * Mathf.PerlinNoise(x * 0.06f, y * 0.09f);
                t.SetPixel(x, y, new Color(0.6f, 0.7f, 0.9f, a));
            }
        return Import("Assets/Gen/gpu_haze.png", t, 128f / 19.2f, false);
    }

    static Sprite Drop()
    {
        Texture2D t = new Texture2D(4, 32, TextureFormat.RGBA32, false);
        for (int y = 0; y < 32; y++)
            for (int x = 0; x < 4; x++)
                t.SetPixel(x, y, new Color(0.8f, 0.85f, 1f, x == 1 || x == 2 ? 0.5f * y / 32f : 0f));
        return Import("Assets/Gen/gpu_drop.png", t, 32f, true);
    }

    static GameObject Add(string name, Sprite sprite, Material material, Vector3 position, Vector3 scale, int layer, int order)
    {
        GameObject go = new GameObject(name);
        go.transform.position = position;
        go.transform.localScale = scale;
        go.layer = layer;
        SpriteRenderer renderer = go.AddComponent<SpriteRenderer>();
        renderer.sprite = sprite;
        if (material != null) renderer.sharedMaterial = material;
        renderer.sortingOrder = order;
        return go;
    }

    public static string[] Make(Dictionary<string, Material> m)
    {
        const string path = "Assets/GpuTest.unity";
        string source = Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "../../..")), BackgroundSource);
        Directory.CreateDirectory("Assets/Gen");
        if (File.Exists(source)) File.Copy(source, "Assets/Gen/gpu_frame.png", true);
        else Debug.LogError("SHADERTEST missing background " + source);
        Sprite frame = Import("Assets/Gen/gpu_frame.png", null, 544f / 10.8f, true);
        Sprite haze = Haze(), drop = Drop();
        Sprite character = AssetDatabase.LoadAssetAtPath<Sprite>("Assets/Gen/perf_character.png") ?? TestScene.MakeSprite();

        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        GameObject cameraObject = new GameObject("Main Camera");
        cameraObject.tag = "MainCamera";
        Camera camera = cameraObject.AddComponent<Camera>();
        camera.orthographic = true;
        camera.orthographicSize = 5.4f;
        camera.transform.position = new Vector3(0f, 0f, -10f);
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = Color.black;
        cameraObject.AddComponent<Colorful.BrightnessContrastGamma>();
        cameraObject.AddComponent<TestGpuCycle>();

        Material sprites = m.ContainsKey("Sprites-Default") ? m["Sprites-Default"] : null;
        Add("Background frame", frame, sprites, new Vector3(0f, 0f, 1f), Vector3.one, Background, -20);
        for (int i = 0; i < 4; i++)
            Add("Background haze " + i, haze, sprites, new Vector3(0.3f * i, 0f, 0.5f), Vector3.one, Background, -10 + i);
        for (int i = 0; i < 6; i++)
            Add("Character " + i, character, sprites, new Vector3(-7f + 2.8f * i, -2.5f + 0.4f * (i % 2), 0f), Vector3.one * 2.4f, 0, 1);

        GameObject rain = new GameObject("Rain1");
        rain.transform.position = new Vector3(0f, 7f, 0f);
        rain.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
        ParticleSystem ps = rain.AddComponent<ParticleSystem>();
        ps.startLifetime = 0.8f;
        ps.startSpeed = 18f;
        ps.startSize = 0.5f;
        ps.maxParticles = 2000;
        ParticleSystem.EmissionModule emission = ps.emission;
        emission.rate = new ParticleSystem.MinMaxCurve(150f);
        ParticleSystem.ShapeModule shape = ps.shape;
        shape.shapeType = ParticleSystemShapeType.Box;
        rain.transform.localScale = new Vector3(22f, 1f, 1f);
        ParticleSystemRenderer pr = rain.GetComponent<ParticleSystemRenderer>();
        Material rainMaterial = new Material(sprites != null ? sprites : new Material(Shader.Find("Sprites/Default")));
        rainMaterial.mainTexture = drop.texture;
        AssetDatabase.CreateAsset(rainMaterial, "Assets/Gen/gpu_rain.mat");
        pr.sharedMaterial = rainMaterial;
        pr.sortingOrder = 5;

        // The HUD's path: a ScreenSpaceCamera canvas on the main camera, scaled with the screen as the game's are.
        GameObject canvasObject = new GameObject("Canvas");
        Canvas canvas = canvasObject.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceCamera;
        canvas.worldCamera = camera;
        canvas.planeDistance = 1f;
        canvas.sortingOrder = 100;
        CanvasScaler scaler = canvasObject.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        GameObject panel = new GameObject("Panel");
        panel.transform.SetParent(canvasObject.transform, false);
        Image image = panel.AddComponent<Image>();
        image.color = new Color(0f, 0f, 0f, 0.6f);
        RectTransform pt = panel.GetComponent<RectTransform>();
        pt.anchorMin = pt.anchorMax = new Vector2(0.5f, 0f);
        pt.sizeDelta = new Vector2(1300f, 150f);
        pt.anchoredPosition = new Vector2(0f, 110f);
        GameObject label = new GameObject("Text");
        label.transform.SetParent(panel.transform, false);
        Text text = label.AddComponent<Text>();
        text.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
        text.fontSize = 44;
        text.alignment = TextAnchor.MiddleCenter;
        text.color = Color.white;
        text.text = "HUD text 0123456789  PRESS START  Sergei 000123";
        RectTransform lt = label.GetComponent<RectTransform>();
        lt.anchorMin = Vector2.zero;
        lt.anchorMax = Vector2.one;
        lt.sizeDelta = Vector2.zero;

        EditorSceneManager.SaveScene(EditorSceneManager.GetActiveScene(), path);
        return new[] { path };
    }

    // ShaderTest -scene berserk: the Berserk effects (TestBerserk.cs) over game frames of Level 2-2 and 5-2, switched by
    // TestBerserkCycle between none, the game's three passes, merged and lite.
    public static string[] MakeBerserk(Dictionary<string, Material> m)
    {
        const string path = "Assets/BerserkTest.unity";
        string root = Path.GetFullPath(Path.Combine(Application.dataPath, "../../.."));
        Directory.CreateDirectory("Assets/Gen");
        var frames = new List<Sprite>();
        foreach (string name in new[] { "frame_2-2", "frame_5-2" })
        {
            string source = Path.Combine(root, "work/scratch/gpu/" + name + ".png");
            if (!File.Exists(source)) { Debug.LogError("SHADERTEST missing frame " + source); continue; }
            File.Copy(source, "Assets/Gen/" + name + ".png", true);
            frames.Add(Import("Assets/Gen/" + name + ".png", null, 544f / 10.8f, true));
        }
        string rampSource = Path.Combine(root, "work/rip-5.3.6p5/ExportedProject/Assets/Texture2D/FxColorRamp.png");
        File.Copy(rampSource, "Assets/Gen/FxColorRamp.png", true);
        AssetDatabase.ImportAsset("Assets/Gen/FxColorRamp.png");
        TextureImporter ri = (TextureImporter)AssetImporter.GetAtPath("Assets/Gen/FxColorRamp.png");
        ri.textureType = TextureImporterType.Advanced;
        ri.mipmapEnabled = false;
        ri.filterMode = FilterMode.Point;
        ri.wrapMode = TextureWrapMode.Clamp;
        ri.npotScale = TextureImporterNPOTScale.None;
        ri.textureFormat = TextureImporterFormat.AutomaticTruecolor;
        ri.SaveAndReimport();
        Texture2D rampTexture = AssetDatabase.LoadAssetAtPath<Texture2D>("Assets/Gen/FxColorRamp.png");

        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        GameObject cameraObject = new GameObject("Main Camera");
        cameraObject.tag = "MainCamera";
        Camera camera = cameraObject.AddComponent<Camera>();
        camera.orthographic = true;
        camera.orthographicSize = 5.4f;
        camera.transform.position = new Vector3(0f, 0f, -10f);
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = Color.black;
        // The game's order on the camera: GlitchEffect, ColorCorrectionRamp, ..., LensDistortionBlur last.
        GlitchEffect glitch = cameraObject.AddComponent<GlitchEffect>();
        glitch.shader = Shader.Find("Hidden/GlitchShader");
        glitch.enabled = false;
        var ramp = cameraObject.AddComponent<UnityStandardAssets.ImageEffects.ColorCorrectionRamp>();
        ramp.shader = Shader.Find("Hidden/Color Correction Effect");
        ramp.textureRamp = rampTexture;
        ramp.enabled = false;
        var lens = cameraObject.AddComponent<Colorful.LensDistortionBlur>();
        lens.Shader = Shader.Find("Hidden/Colorful/LensDistortionBlur");
        lens.enabled = false;
        Material sprites = m.ContainsKey("Sprites-Default") ? m["Sprites-Default"] : null;
        GameObject bg = Add("Background frame", frames.Count > 0 ? frames[0] : null, sprites, new Vector3(0f, 0f, 1f), Vector3.one, 0, 0);
        TestBerserkCycle cycle = cameraObject.AddComponent<TestBerserkCycle>();
        cycle.background = bg.GetComponent<SpriteRenderer>();
        cycle.frames = frames.ToArray();
        EditorSceneManager.SaveScene(EditorSceneManager.GetActiveScene(), path);
        return new[] { path };
    }
}
