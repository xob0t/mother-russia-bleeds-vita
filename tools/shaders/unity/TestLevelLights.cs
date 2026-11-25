using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

// ShaderTest -scene levels: two scenes that copy the lights of Level 5-5's boss phase and Level 2-1 from the
// exported project (work/rip-5.3.6p5, Scenes/Level 5-5.unity and Level 2-1.unity), with the same ambient
// light, over a grid of sprites at z = 0 whose rows alternate between the translations and Unity's own
// Sprites/Diffuse compiled from source (Test/Sprites Diffuse Source), so each column is lit alike:
//   rows, bottom to top: translated Sprites/Diffuse, reference, translated Pixel-Tint - Diffuse, reference.
// The player shows the 5-5 scene first and loads the 2-1 scene after 20 seconds (TestLightSetup).
public static class TestLevelLights
{
    static readonly string[] Rows = { "Sprites-Diffuse", "SpritesDiffuseSource", "Pixel-Tint Diffuse", "SpritesDiffuseSource" };

    static Light AddLight(string name, LightType type, Vector3 position, Quaternion rotation, Color color, float intensity,
        float range, float angle, LightRenderMode mode, int mask)
    {
        GameObject go = new GameObject(name);
        go.transform.position = position;
        go.transform.rotation = rotation;
        Light light = go.AddComponent<Light>();
        light.type = type;
        light.color = color;
        light.intensity = intensity;
        light.range = range;
        light.spotAngle = angle;
        light.renderMode = mode;
        light.cullingMask = mask;
        light.shadows = LightShadows.None;
        return light;
    }

    static void Grid(Sprite sprite, Dictionary<string, Material> materials, Vector2 origin, int backgroundLayerRow)
    {
        for (int row = 0; row < Rows.Length; row++)
            for (int column = 0; column < 9; column++)
            {
                GameObject go = new GameObject(Rows[row] + " " + column);
                go.transform.position = new Vector3(origin.x + 3f * column, origin.y + 3.2f * row, 0f);
                go.transform.localScale = Vector3.one * 2.2f;
                if (row == backgroundLayerRow)
                    go.layer = 18;
                SpriteRenderer renderer = go.AddComponent<SpriteRenderer>();
                renderer.sprite = sprite;
                renderer.sharedMaterial = materials[Rows[row]];
            }
    }

    static Scene NewScene(Vector3 cameraPosition, float size, Color ambient, string next)
    {
        Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        GameObject cameraObject = new GameObject("Main Camera");
        cameraObject.tag = "MainCamera";
        Camera camera = cameraObject.AddComponent<Camera>();
        camera.orthographic = true;
        camera.orthographicSize = size;
        camera.transform.position = cameraPosition;
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = new Color(0.25f, 0.25f, 0.3f);
        TestLightSetup setup = cameraObject.AddComponent<TestLightSetup>();
        setup.nextScene = next;
        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
        RenderSettings.ambientLight = ambient;
        return scene;
    }

    // Level 5-5's boss-phase lights (see Make). With stress, 300 more sprites are drawn behind the grid, about
    // as many as the boss room has, so that every one takes the four spot passes.
    static void Boss(Sprite sprite, Dictionary<string, Material> materials, string path, string next, bool stress)
    {
        Scene scene = NewScene(new Vector3(7f, 4.5f, -10f), 7f, Color.black, next);
        Grid(sprite, materials, new Vector2(-4.5f, -0.5f), -1);
        if (stress)
        {
            Random.seed = 5;
            string[] lit = { "Sprites-Diffuse", "Pixel-Tint Diffuse" };
            for (int i = 0; i < 300; i++)
            {
                GameObject go = new GameObject("Stress " + i);
                go.transform.position = new Vector3(Random.Range(-6f, 20f), Random.Range(-2.5f, 11.5f), 0f);
                go.transform.localScale = Vector3.one * Random.Range(1f, 4f);
                SpriteRenderer renderer = go.AddComponent<SpriteRenderer>();
                renderer.sprite = sprite;
                renderer.sharedMaterial = materials[lit[i % 2]];
                renderer.sortingOrder = -1 - i % 5;
            }
        }
        Quaternion down = new Quaternion(0.625447f, 0f, 0f, 0.7802667f);
        Vector3 spot = new Vector3(9.64f, 14f, -0.6f);
        float[] angles = { 84f, 84f, 100f, 98f };
        Color[] colors = { Color.white, Color.red, Color.white, Color.white };
        for (int i = 0; i < angles.Length; i++)
            AddLight("Spotlight " + i, LightType.Spot, spot, down, colors[i], 7f, 100f, angles[i], LightRenderMode.Auto, -1);
        AddLight("SpawningLight", LightType.Point, new Vector3(-12.52f, 12f, -5f), Quaternion.identity, Color.white, 16f, 0f, 30f,
            LightRenderMode.ForcePixel, -1);
        AddLight("WorldLight", LightType.Directional, new Vector3(0f, 6f, -10f), Quaternion.identity,
            new Color(0.5994809f, 0.6020403f, 0.9705882f), 0f, 10f, 30f, LightRenderMode.ForcePixel, unchecked((int)4294705151u));
        EditorSceneManager.SaveScene(scene, path);
    }

    public static string[] Make(Dictionary<string, Material> materials)
    {
        Sprite sprite = TestScene.MakeSprite();
        foreach (string name in new[] { "Sprites-Diffuse", "Pixel-Tint Diffuse" })
        {
            materials[name].EnableKeyword("PIXELSNAP_ON");
            materials[name].SetFloat("PixelSnap", 1f);
            EditorUtility.SetDirty(materials[name]);
        }
        Material source = new Material(AssetDatabase.LoadAssetAtPath<Shader>("Assets/TestShaders/SpritesDiffuseSource.shader"));
        source.EnableKeyword("PIXELSNAP_ON");
        AssetDatabase.CreateAsset(source, "Assets/Gen/SpritesDiffuseSource levels.mat");
        materials["SpritesDiffuseSource"] = source;
        AssetDatabase.SaveAssets();

        // Level 5-5, boss phase: ambient black; WorldLight and World Light - Background faded to 0 by
        // SpawnLight; the RotatingSpotlight objects switched on, their RotatingSpot disabled, so each spot
        // hangs still at (9.64, 14, -0.6), rotated 77.4 degrees about x (pointing (0, -0.976, 0.218));
        // BlinkingLight sets their intensity to 6-7 and range to 100. SpawningLight: a point light, Important,
        // intensity 16, range 0.
        const string boss = "Assets/Level55Boss.unity";
        Boss(sprite, materials, boss, "Level55BossStress", false);
        const string stress = "Assets/Level55BossStress.unity";
        Boss(sprite, materials, stress, "Level21", true);
        Scene scene;

        // Level 2-1 at the start: flat ambient 0.2; World Light 1 at intensity 0 (Auto); World Light 1 -
        // Background, 0.1, for layer 18 only (the second row here); the point light (Auto, intensity 4,
        // range 10, 1 unit in front). The red alarm spots belong to RedAlarmPrefab at x = 268.8, inactive
        // in the scene file; they are copied too, 2 units in front of the third column's top sprite.
        const string level21 = "Assets/Level21.unity";
        scene = NewScene(new Vector3(7f, 4.5f, -10f), 7f, new Color(0.2f, 0.2f, 0.2f), null);
        Grid(sprite, materials, new Vector2(-4.5f, -0.5f), 1);
        AddLight("World Light 1", LightType.Directional, new Vector3(0f, 6f, -10f), Quaternion.identity,
            new Color(0.8014706f, 0.991785f, 1f), 0f, 10f, 30f, LightRenderMode.Auto, unchecked((int)4294705151u));
        AddLight("World Light 1 - Background", LightType.Directional, new Vector3(0f, 6f, -10f), Quaternion.identity, Color.white,
            0.1f, 10f, 30f, LightRenderMode.Auto, 1 << 18);
        AddLight("Point light", LightType.Point, new Vector3(1.5f, 1f, -1f), Quaternion.identity, Color.white, 4f, 10f, 30f,
            LightRenderMode.Auto, -1);
        Vector3 alarm = new Vector3(13.5f, 9.1f, -0.5f);
        AddLight("Alarm spot A", LightType.Spot, alarm, Quaternion.LookRotation(new Vector3(-0.455f, -0.707f, 0.542f)),
            new Color(0.7058824f, 0f, 0f), 16f, 2f, 100f, LightRenderMode.ForcePixel, -1);
        AddLight("Alarm spot B", LightType.Spot, alarm, Quaternion.LookRotation(new Vector3(0.542f, 0.643f, 0.542f)),
            new Color(0.69411767f, 0f, 0f), 16f, 2f, 100f, LightRenderMode.ForcePixel, -1);
        AddLight("Alarm point", LightType.Point, alarm + new Vector3(0f, 0f, 0.2f), Quaternion.identity,
            new Color(0.41960785f, 0f, 0f), 16f, 2f, 30f, LightRenderMode.ForcePixel, -1);
        EditorSceneManager.SaveScene(scene, level21);
        return new[] { boss, stress, level21 };
    }
}
