using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

// The lights test scene (ShaderTest -scene lights): six cells, each lit only by its own lights (a layer
// per cell and the lights' culling masks), with black ambient light as in Level 5-5. Each cell has three
// sprites: the translated Sprites/Diffuse (resources.assets 449, PIXELSNAP_ON as the game's materials),
// Unity 5.3's own Sprites/Diffuse compiled from source (Test/Sprites Diffuse Source) and the translated
// Sprites/Pixel-Tint - Diffuse.
//   top:    point (pixel) | spot as in Level 5-5 (pixel) | the same spot, vertex-lit
//   bottom: spot facing the sprites (pixel) | directional only | directional + the Level 5-5 spot (pixel)
// The Level 5-5 spots hang 4 units above the sprites, 0.6 in front of them, pointing down (0, -0.98, 0.22),
// 100 degrees wide, intensity 8.5. TestLightSetup sets 4 per-pixel lights, as the game's Fantastic quality.
// Above cell 1's sprites, four rows of debugging sprites show the spot pass's values (modes 0-7, left to
// right and up; see DebugSpot.shader): the lower two rows from the translated program, the upper two
// from Unity's code.
public static class TestLights
{
    static readonly string[] Sprites = { "Sprites-Diffuse", "SpritesDiffuseSource", "Pixel-Tint Diffuse" };

    static Light AddLight(string name, LightType type, int layer, Vector3 position, Vector3 forward, LightRenderMode mode)
    {
        GameObject go = new GameObject(name);
        go.transform.position = position;
        go.transform.rotation = Quaternion.LookRotation(forward);
        Light light = go.AddComponent<Light>();
        light.type = type;
        light.renderMode = mode;
        light.cullingMask = 1 << layer;
        light.shadows = LightShadows.None;
        return light;
    }

    static Light GameSpot(int layer, Vector2 cell, LightRenderMode mode)
    {
        Light spot = AddLight("Spot 5-5 " + mode, LightType.Spot, layer, new Vector3(cell.x, cell.y + 4f, -0.6f),
            new Vector3(0f, -0.98f, 0.22f), mode);
        spot.spotAngle = 100f;
        spot.range = 20f;
        spot.intensity = 8.5f;
        return spot;
    }

    public static void Make(string scenePath, Dictionary<string, Material> materials)
    {
        Sprite sprite = TestScene.MakeSprite();
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        GameObject cameraObject = new GameObject("Main Camera");
        cameraObject.tag = "MainCamera";
        Camera camera = cameraObject.AddComponent<Camera>();
        camera.orthographic = true;
        camera.orthographicSize = 5f;
        camera.transform.position = new Vector3(0, 0, -10);
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = new Color(0.25f, 0.25f, 0.3f);
        cameraObject.AddComponent<TestLightSetup>();
        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
        RenderSettings.ambientLight = Color.black;

        Material source = new Material(AssetDatabase.LoadAssetAtPath<Shader>("Assets/TestShaders/SpritesDiffuseSource.shader"));
        AssetDatabase.CreateAsset(source, "Assets/Gen/SpritesDiffuseSource.mat");
        materials["SpritesDiffuseSource"] = source;
        // The game's sprite materials have PIXELSNAP_ON; a second set without it goes below cells 0 and 1.
        Dictionary<string, Material> unsnapped = new Dictionary<string, Material>();
        foreach (string name in Sprites)
        {
            Material plain = new Material(materials[name]);
            AssetDatabase.CreateAsset(plain, "Assets/Gen/" + name + " nosnap.mat");
            unsnapped[name] = plain;
            materials[name].EnableKeyword("PIXELSNAP_ON");
            materials[name].SetFloat("PixelSnap", 1f);
            EditorUtility.SetDirty(materials[name]);
        }
        AssetDatabase.SaveAssets();

        for (int cell = 0; cell < 6; cell++)
        {
            int layer = 8 + cell;
            Vector2 center = new Vector2(-5.9f + 5.9f * (cell % 3), cell < 3 ? 2.4f : -2.4f);
            for (int i = 0; i < Sprites.Length; i++)
            {
                GameObject go = new GameObject("Cell " + cell + " " + Sprites[i]);
                go.layer = layer;
                go.transform.position = new Vector3(center.x - 1.8f + 1.8f * i, center.y - 0.5f, 0f);
                go.transform.localScale = Vector3.one * 1.3f;
                SpriteRenderer renderer = go.AddComponent<SpriteRenderer>();
                renderer.sprite = sprite;
                renderer.sharedMaterial = materials[Sprites[i]];
            }
            if (cell < 2)
                for (int i = 0; i < Sprites.Length; i++)
                {
                    GameObject go = new GameObject("Cell " + cell + " " + Sprites[i] + " no snap");
                    go.layer = layer;
                    go.transform.position = new Vector3(center.x - 1.8f + 1.8f * i, center.y - 1.9f, 0f);
                    go.transform.localScale = Vector3.one * 0.6f;
                    SpriteRenderer renderer = go.AddComponent<SpriteRenderer>();
                    renderer.sprite = sprite;
                    renderer.sharedMaterial = unsnapped[Sprites[i]];
                }
            if (cell == 1)
            {
                string[] debug = { "Assets/TestShaders/DebugSpot.shader", "Assets/TestShaders/DebugSpotUnity.shader" };
                for (int row = 0; row < debug.Length; row++)
                    for (int mode = 0; mode < 8; mode++)
                    {
                        Material material = new Material(AssetDatabase.LoadAssetAtPath<Shader>(debug[row]));
                        material.SetFloat("_Mode", mode);
                        AssetDatabase.CreateAsset(material, "Assets/Gen/DebugSpot" + row + mode + ".mat");
                        GameObject go = new GameObject("Debug " + row + " " + mode);
                        go.layer = layer;
                        go.transform.position = new Vector3(center.x - 2.1f + 1.4f * (mode % 4), center.y + 0.55f + 0.6f * (mode / 4 + 2 * row), 0f);
                        go.transform.localScale = Vector3.one * 0.42f;
                        SpriteRenderer renderer = go.AddComponent<SpriteRenderer>();
                        renderer.sprite = sprite;
                        renderer.sharedMaterial = material;
                    }
            }
            switch (cell)
            {
                case 0:
                    Light point = AddLight("Point", LightType.Point, layer, new Vector3(center.x, center.y, -1.5f), Vector3.forward, LightRenderMode.ForcePixel);
                    point.range = 6f;
                    point.intensity = 2f;
                    break;
                case 1:
                    GameSpot(layer, center, LightRenderMode.ForcePixel);
                    break;
                case 2:
                    GameSpot(layer, center, LightRenderMode.ForceVertex);
                    break;
                case 3:
                    Light facing = AddLight("Spot facing", LightType.Spot, layer, new Vector3(center.x, center.y - 0.5f, -3f), Vector3.forward, LightRenderMode.ForcePixel);
                    facing.spotAngle = 70f;
                    facing.range = 10f;
                    facing.intensity = 3f;
                    break;
                case 4:
                    AddLight("Directional", LightType.Directional, layer, Vector3.zero, Vector3.forward, LightRenderMode.ForcePixel).intensity = 1f;
                    break;
                case 5:
                    AddLight("Directional", LightType.Directional, layer, Vector3.zero, Vector3.forward, LightRenderMode.ForcePixel).intensity = 0.5f;
                    GameSpot(layer, center, LightRenderMode.ForcePixel);
                    break;
            }
        }
        EditorSceneManager.SaveScene(scene, scenePath);
    }
}
