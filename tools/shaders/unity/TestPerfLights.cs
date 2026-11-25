using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

// ShaderTest -scene perf: the lighting options (docs/lighting.md) over four game-like scenes. Each scene runs
// TestPerfCycle, which switches MrbCompat.PerfLights through the options (game, tint, onepass, onepass2, vertex,
// fewer pixel lights, Background culled) and labels the frame. The camera is the game's (orthographic, size 5.4,
// 960x544), ambient and lights are copied from the levels (light_survey.py, the PC dump of 5-5's boss phase):
//   Boss55        Level 5-5's boss phase: four Auto spots 14 units up (5-8.5 intensity, 84-100 degrees, range 100),
//                 the three directional lights at 0, 0 and 0.04 (WorldLight Important for all but Background;
//                 World Light - Background and BackgroundEnd Auto, Background only), SpawningLight, black ambient
//   Boss55Stress  the same with 300 more sprites (about the boss room's count)
//   Boss55Floor   the same lights where the Vita dump puts them, (10, 14, -1), over sprites 15-18 units below
//   Spots52       Level 5-2-like: Important spots (2 at 60 degrees range 60, 8 at 30 degrees range 15), SpotHaut
//                 point pairs (8 for all but Body, 3 for Body only), World Light 0.8 / Background 0.4, black ambient
//   Points13      Level 1-3-like: six Important points over flat ambient 0.125 and a world light
// Each scene: a background sprite covering the view on layer Background, a row of characters on layer Body
// (Pixel-Tint with two colours replaced, then the same sprite in Sprites/Diffuse, then NegativeShader), and
// rows of props in Sprites/Diffuse.
public static class TestPerfLights
{
    const int Body = 8, Background = 18;

    static Sprite Import(string path, Texture2D texture, float ppu)
    {
        Directory.CreateDirectory("Assets/Gen");
        File.WriteAllBytes(path, texture.EncodeToPNG());
        AssetDatabase.ImportAsset(path);
        TextureImporter importer = (TextureImporter)AssetImporter.GetAtPath(path);
        importer.textureType = TextureImporterType.Sprite;
        importer.spritePixelsPerUnit = ppu;
        importer.mipmapEnabled = false;
        importer.filterMode = FilterMode.Point;
        importer.textureFormat = TextureImporterFormat.AutomaticTruecolor;
        importer.SaveAndReimport();
        return AssetDatabase.LoadAssetAtPath<Sprite>(path);
    }

    // Shirt, trousers, skin, hair and outline in flat colours, as the game's characters are drawn.
    public static readonly Color Shirt = new Color(0.8f, 0.2f, 0.2f), Trousers = new Color(0.2f, 0.3f, 0.7f);

    static Sprite Character()
    {
        const int w = 64, h = 128;
        Texture2D t = new Texture2D(w, h, TextureFormat.RGBA32, false);
        Color skin = new Color(0.9f, 0.7f, 0.55f), hair = new Color(0.25f, 0.15f, 0.1f), clear = new Color(0, 0, 0, 0);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float cx = Mathf.Abs(x - w / 2 + 0.5f);
                Color c = clear;
                if (y >= 100 && y < 124 && cx < 10) c = y >= 116 ? hair : skin;               // head
                else if (y >= 56 && y < 100 && cx < 18) c = cx > 14 && y < 80 ? skin : Shirt;  // torso, arms
                else if (y >= 4 && y < 56 && cx < 14 && cx > 2) c = Trousers;                  // legs
                else if (y < 4 && cx < 16 && cx > 1) c = hair;                                 // shoes
                if (c.a > 0 && ((x + y) % 23 == 0)) c *= 0.8f;  // a little shading that the tint leaves alone
                c.a = c == clear ? 0f : 1f;
                t.SetPixel(x, y, c);
            }
        return Import("Assets/Gen/perf_character.png", t, 100);
    }

    static Sprite Wall()
    {
        const int w = 512, h = 256;
        Texture2D t = new Texture2D(w, h, TextureFormat.RGBA32, false);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int row = y / 16, shift = row % 2 * 16;
                bool mortar = y % 16 == 0 || (x + shift) % 32 == 0;
                float shade = 0.75f + 0.25f * Mathf.PerlinNoise(x * 0.05f, y * 0.05f);
                Color c = mortar ? new Color(0.55f, 0.55f, 0.5f) : new Color(0.75f, 0.45f, 0.35f) * shade;
                c.a = 1f;
                t.SetPixel(x, y, c);
            }
        return Import("Assets/Gen/perf_wall.png", t, 100);
    }

    static GameObject Add(string name, Sprite sprite, Material material, Vector3 position, Vector3 scale, int layer, int order)
    {
        GameObject go = new GameObject(name);
        go.transform.position = position;
        go.transform.localScale = scale;
        go.layer = layer;
        SpriteRenderer renderer = go.AddComponent<SpriteRenderer>();
        renderer.sprite = sprite;
        renderer.sharedMaterial = material;
        renderer.sortingOrder = order;
        return go;
    }

    static Light AddLight(string name, LightType type, Vector3 position, Vector3 forward, Color color, float intensity, float range,
        float angle, LightRenderMode mode, int mask)
    {
        GameObject go = new GameObject(name);
        go.transform.position = position;
        go.transform.rotation = Quaternion.LookRotation(forward);
        Light light = go.AddComponent<Light>();
        light.type = type;
        light.color = color;
        light.intensity = intensity;
        light.range = range;
        light.spotAngle = angle;
        light.renderMode = mode;
        light.cullingMask = mask;
        light.shadows = LightShadows.None;
        // Mixed (m_Lightmapping 1), as every light in the game's scenes is.
        SerializedObject serialized = new SerializedObject(light);
        serialized.FindProperty("m_Lightmapping").intValue = 1;
        serialized.ApplyModifiedPropertiesWithoutUndo();
        return light;
    }

    // The exported scenes' RenderSettings point m_SpotCookie at {fileID: 10001, guid: 0000000000000000e000...}
    // (unity_builtin_extra), where 5.3.6p5 has no object 10001: the default spot cookie (Soft) is 10001 in
    // unity default resources (guid ...f000...). The build gets no cookie. This scene option does the same.
    public static bool NoSpotCookie;
    // The game letterboxes its camera to 16:9: on the PS Vita's 960x544 the rect is (0, 0, 1, 540/544).
    public static float CameraHeight = 1f;
    public static bool Blink, Fantastic;

    static void ClearSpotCookie()
    {
        foreach (Object settings in Resources.FindObjectsOfTypeAll(typeof(RenderSettings)))
        {
            SerializedObject serialized = new SerializedObject(settings);
            SerializedProperty cookie = serialized.FindProperty("m_SpotCookie");
            if (cookie == null) continue;
            Debug.Log("SHADERTEST spot cookie was " + cookie.objectReferenceValue + "; cleared");
            cookie.objectReferenceValue = null;
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }
    }

    static void Scene(string path, string label, string next, Vector2 centre, Color ambient, int stress, Dictionary<string, Material> m,
        Sprite props, Sprite character, Sprite wall, System.Action lights)
    {
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        GameObject cameraObject = new GameObject("Main Camera");
        cameraObject.tag = "MainCamera";
        Camera camera = cameraObject.AddComponent<Camera>();
        camera.orthographic = true;
        camera.orthographicSize = 5.4f;
        camera.transform.position = new Vector3(centre.x, centre.y, -10f);
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = Color.black;
        camera.rect = new Rect(0f, 0f, 1f, CameraHeight);
        TestPerfCycle cycle = cameraObject.AddComponent<TestPerfCycle>();
        cycle.nextScene = next;
        cycle.label = label;
        cycle.seconds = 8f;
        cycle.blink = Blink;
        cycle.fantastic = Fantastic;
        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
        RenderSettings.ambientLight = ambient;

        Add("Background", wall, m["Sprites-Diffuse"], new Vector3(centre.x, centre.y + 0.5f, 0.5f), new Vector3(3.8f, 3.9f, 1f), Background, -10);
        for (int i = 0; i < 7; i++)
        {
            float x = centre.x - 8f + 2.6f * i;
            Add("Prop low " + i, props, m["Sprites-Diffuse"], new Vector3(x, centre.y - 3.6f, 0f), Vector3.one * 2f, 0, 0);
            Add("Prop high " + i, props, m["Sprites-Diffuse"], new Vector3(x + 1.3f, centre.y + 2.8f, 0f), Vector3.one * 1.5f, 0, 0);
            string shader = i % 3 == 0 ? "Pixel-Tint Diffuse" : i % 3 == 1 ? "Sprites-Diffuse" : i == 2 ? "NegativeShader" : "Pixel-Tint Diffuse";
            Add("Character " + i + " " + shader, character, m[shader], new Vector3(x + 0.6f, centre.y - 0.6f, 0f), Vector3.one * 2.4f, Body, 1);
        }
        Random.seed = 5;
        string[] lit = { "Sprites-Diffuse", "Pixel-Tint Diffuse" };
        for (int i = 0; i < stress; i++)
            Add("Stress " + i, props, m[lit[i % 2]], new Vector3(centre.x + Random.Range(-10f, 10f), centre.y + Random.Range(-5f, 5f), 0f),
                Vector3.one * Random.Range(1f, 4f), 0, -1 - i % 5);
        lights();
        if (NoSpotCookie)
            ClearSpotCookie();
        EditorSceneManager.SaveScene(EditorSceneManager.GetActiveScene(), path);
    }

    public static string[] Make(Dictionary<string, Material> materials)
    {
        Sprite props = TestScene.MakeSprite(), character = Character(), wall = Wall();
        foreach (string name in new[] { "Sprites-Diffuse", "Pixel-Tint Diffuse", "NegativeShader" })
        {
            materials[name].EnableKeyword("PIXELSNAP_ON");
            materials[name].SetFloat("PixelSnap", 1f);
        }
        // Pixel-Tint as the game uses it: shirt and trousers swapped for other colours (an enemy variant).
        Material tint = materials["Pixel-Tint Diffuse"];
        tint.SetColor("_Color", Color.white);
        tint.SetColor("_Color1in", Shirt);
        tint.SetColor("_Color1out", new Color(0.2f, 0.7f, 0.25f));
        tint.SetFloat("_Color1interval", 0.015f);
        tint.SetColor("_Color2in", Trousers);
        tint.SetColor("_Color2out", new Color(0.85f, 0.8f, 0.2f));
        tint.SetFloat("_Color2interval", 0.015f);
        foreach (string slot in new[] { "3", "4" })
        {
            tint.SetColor("_Color" + slot + "in", new Color(1f, 0f, 1f));  // matches nothing
            tint.SetColor("_Color" + slot + "out", Color.white);
        }
        foreach (Material material in materials.Values)
            EditorUtility.SetDirty(material);
        AssetDatabase.SaveAssets();

        int all = -1, notBackground = ~(1 << Background), notBody = ~(1 << Body);
        Vector2 boss = new Vector2(9.64f, 5.4f);
        Vector3 spot = new Vector3(9.64f, 14f, -0.6f);
        System.Action bossLights = () =>
        {
            // Level 5-5 boss phase (PC dump): RotatingSpotlight children, intensity 5-8 (BlinkingLight).
            Vector3 down = new Vector3(0f, -0.976f, 0.218f);
            AddLight("Spotlight", LightType.Spot, spot, down, Color.white, 7.8f, 100f, 84f, LightRenderMode.Auto, all);
            AddLight("Spotlight#2", LightType.Spot, spot, down, Color.red, 6.3f, 100f, 84f, LightRenderMode.Auto, all);
            AddLight("Spotlight#3", LightType.Spot, spot, down, Color.white, 6.8f, 100f, 100f, LightRenderMode.Auto, all);
            AddLight("Spotlight#4", LightType.Spot, spot, down, Color.white, 6.1f, 100f, 98f, LightRenderMode.Auto, all);
            AddLight("SpawningLight", LightType.Point, new Vector3(-12.52f, 12f, -5f), Vector3.forward, Color.white, 16f, 0f, 30f,
                LightRenderMode.ForcePixel, all);
            Color world = new Color(0.5994809f, 0.6020403f, 0.9705882f);
            AddLight("WorldLight", LightType.Directional, new Vector3(0, 6, -10), Vector3.forward, world, 0f, 10f, 30f, LightRenderMode.ForcePixel, notBackground);
            AddLight("World Light - Background", LightType.Directional, new Vector3(0, 6, -10), Vector3.forward, Color.white, 0f, 10f, 30f,
                LightRenderMode.Auto, 1 << Background);
            AddLight("World Light - BackgroundEnd", LightType.Directional, new Vector3(0, 6, -10), Vector3.forward, Color.white, 0.04f, 10f, 30f,
                LightRenderMode.Auto, 1 << Background);
        };
        // First, the boss lights with the game's letterboxed camera rect, then with the exported scenes' missing
        // default spot cookie.
        Fantastic = true;
        Scene("Assets/PerfBoss55Fantastic.unity", "5-5 boss, Fantastic quality (shadow distance 0)", "PerfBoss55Blink", boss, Color.black, 0,
            materials, props, character, wall, bossLights);
        Fantastic = false;
        Blink = true;
        Scene("Assets/PerfBoss55Blink.unity", "5-5 boss, BlinkingLight", "PerfBoss55Letterbox", boss, Color.black, 0, materials, props, character, wall,
            bossLights);
        Blink = false;
        CameraHeight = 540f / 544f;
        Scene("Assets/PerfBoss55Letterbox.unity", "5-5 boss, camera rect height 540/544 (the game's)", "PerfBoss55NoCookie", boss, Color.black, 0,
            materials, props, character, wall, bossLights);
        CameraHeight = 1f;
        NoSpotCookie = true;
        Scene("Assets/PerfBoss55NoCookie.unity", "5-5 boss, no spot cookie (as exported)", "PerfBoss55", boss, Color.black, 0, materials, props,
            character, wall, bossLights);
        NoSpotCookie = false;
        Scene("Assets/PerfBoss55.unity", "5-5 boss", "PerfBoss55Stress", boss, Color.black, 0, materials, props, character, wall, bossLights);
        Scene("Assets/PerfBoss55Stress.unity", "5-5 boss +300", "PerfBoss55Floor", boss, Color.black, 300, materials, props, character, wall, bossLights);
        // The same lights as the Vita dump has them, (10, 14, -1), over sprites 15-18 units below (N.L about 0.05).
        spot = new Vector3(10f, 14f, -1f);
        Scene("Assets/PerfBoss55Floor.unity", "5-5 floor", "PerfSpots52", new Vector2(10f, -1.5f), Color.black, 0, materials, props, character, wall,
            bossLights);

        Vector2 c52 = new Vector2(0f, 5.4f);
        Scene("Assets/PerfSpots52.unity", "5-2 spots", "PerfPoints13", c52, Color.black, 0, materials, props, character, wall, () =>
        {
            foreach (float x in new[] { -7f, 0f, 7f })
                AddLight("Spotlight A", LightType.Spot, new Vector3(x, 13f, -2f), new Vector3(0.1f, -1f, 0.25f), Color.white, 2f, 60f, 60f,
                    LightRenderMode.ForcePixel, all);
            foreach (float x in new[] { -3.5f, 3.5f })
                AddLight("Spotlight B", LightType.Spot, new Vector3(x, 9f, -1.5f), new Vector3(0f, -1f, 0.17f), new Color(1f, 0.9f, 0.7f), 8f, 15f,
                    30f, LightRenderMode.ForcePixel, all);
            // Level 5-2's SpotHaut pairs (Important, range 4 and 3, one for all but Body, one for Body only), every 2
            // units along the wall as in the room: 20 point lights over the screen-wide background.
            for (float x = -9f; x <= 9.1f; x += 2f)
            {
                AddLight("SpotHaut", LightType.Point, new Vector3(x, 6.5f, -1f), Vector3.forward, new Color(1f, 0.85f, 0.6f), 8f, 4f, 30f,
                    LightRenderMode.ForcePixel, notBody);
                AddLight("SpotHaut (1)", LightType.Point, new Vector3(x, 6.5f, -1f), Vector3.forward, new Color(1f, 0.85f, 0.6f), 3f, 3f, 30f,
                    LightRenderMode.ForcePixel, 1 << Body);
            }
            AddLight("World Light", LightType.Directional, new Vector3(0, 6, -10), Vector3.forward, new Color(0.6f, 0.6f, 0.97f), 0.8f, 10f, 30f,
                LightRenderMode.Auto, notBackground);
            AddLight("World Light - Background", LightType.Directional, new Vector3(0, 6, -10), Vector3.forward, Color.white, 0.4f, 10f, 30f,
                LightRenderMode.Auto, 1 << Background);
        });

        Scene("Assets/PerfPoints13.unity", "1-3 points", "PerfBoss55", c52, new Color(0.125f, 0.125f, 0.125f), 0, materials, props, character, wall, () =>
        {
            Color[] colours = { new Color(1f, 0.6f, 0.3f), new Color(1f, 0.9f, 0.7f), new Color(0.4f, 0.6f, 1f) };
            for (int i = 0; i < 6; i++)
                AddLight("Point " + i, LightType.Point, new Vector3(-8f + 3.2f * i, i % 2 == 0 ? 2.5f : 7.5f, -1f), Vector3.forward, colours[i % 3],
                    4f + i % 3 * 2f, 3f + i % 3 * 1.5f, 30f, LightRenderMode.ForcePixel, all);
            AddLight("World Light", LightType.Directional, new Vector3(0, 6, -10), Vector3.forward, Color.white, 0.3f, 10f, 30f, LightRenderMode.Auto,
                notBackground);
            AddLight("World Light - Background", LightType.Directional, new Vector3(0, 6, -10), Vector3.forward, Color.white, 0.5f, 10f, 30f,
                LightRenderMode.Auto, 1 << Background);
        });
        return new[] { "Assets/PerfSpots52.unity", "Assets/PerfBoss55.unity", "Assets/PerfPoints13.unity", "Assets/PerfBoss55Fantastic.unity",
            "Assets/PerfBoss55Blink.unity", "Assets/PerfBoss55Letterbox.unity", "Assets/PerfBoss55NoCookie.unity", "Assets/PerfBoss55Stress.unity",
            "Assets/PerfBoss55Floor.unity" };
    }
}
