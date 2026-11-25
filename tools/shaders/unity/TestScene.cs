using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

// The PS Vita build's scene: a 4x2 grid of sprites, each drawn with one of the translated shaders, a
// point light circling the lit ones, and the Colorful Grayscale image effect on the camera, switched on
// every other 3 seconds. Grid (left to right):
//   top:    Sprites/Default, Sprites/Diffuse, Sprites/Pixel-Tint - Diffuse, Sprites/Shadow
//   bottom: 2DxFX Hologram, 2DxFX Outline, 2DxFX HSV (hue +120), 2DxFX Pixel8bitsGB
// Between the rows, the game's RainDistortion texture (Foreground_FeuilleMorte, exported by check_compile.py
// to Assets/Gen/RainDistortion_leaf.png) is drawn twice, enlarged: on the left with Custom/Distortion and the
// game's settings (on the PS Vita that SubShader draws nothing), on the right with Sprites/Default, which is
// how the player drew it when it fell back to the default shader.
public static class TestScene
{
    static readonly string[] Grid =
    {
        "Sprites-Default", "Sprites-Diffuse", "Pixel-Tint Diffuse", "Sprites-Shadow",
        "_2dxFX_Hologram", "_2dxFX_Outline", "_2dxFX_HSV", "_2dxFX_Pixel8bitsGB",
    };

    static Sprite ImportSprite(string path)
    {
        AssetDatabase.ImportAsset(path);
        TextureImporter importer = (TextureImporter)AssetImporter.GetAtPath(path);
        importer.textureType = TextureImporterType.Sprite;
        importer.spritePixelsPerUnit = 100;
        importer.mipmapEnabled = false;
        importer.textureFormat = TextureImporterFormat.AutomaticTruecolor;
        importer.SaveAndReimport();
        return AssetDatabase.LoadAssetAtPath<Sprite>(path);
    }

    public static Sprite MakeSprite()
    {
        const string path = "Assets/Gen/test_sprite.png";
        Directory.CreateDirectory("Assets/Gen");
        const int size = 128;
        Texture2D texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float dx = (x - size / 2f) / (size / 2f), dy = (y - size / 2f) / (size / 2f);
                float r = Mathf.Sqrt(dx * dx + dy * dy);
                Color c = Color.HSVToRGB(Mathf.Repeat(Mathf.Atan2(dy, dx) / (2 * Mathf.PI), 1f), 0.8f, 1f);
                if (((x / 16) + (y / 16)) % 2 == 0)
                    c *= 0.7f;
                c.a = r < 0.9f ? 1f : 0f;
                texture.SetPixel(x, y, c);
            }
        File.WriteAllBytes(path, texture.EncodeToPNG());
        return ImportSprite(path);
    }

    public static void Make(string scenePath, Dictionary<string, Material> materials)
    {
        Sprite sprite = MakeSprite();
        var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
        Camera camera = Camera.main;
        camera.orthographic = true;
        camera.orthographicSize = 5f;
        camera.transform.position = new Vector3(0, 0, -10);
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = new Color(0.12f, 0.12f, 0.25f);
        TestImageEffect effect = camera.gameObject.AddComponent<TestImageEffect>();
        effect.material = materials["Grayscale"];

        // 2dxFX's components set _Alpha to 1 - their alpha: the shaders draw tex.a * color.a - _Alpha.
        foreach (string effect2d in new[] { "_2dxFX_Hologram", "_2dxFX_HSV", "_2dxFX_Pixel8bitsGB" })
            materials[effect2d].SetFloat("_Alpha", 0f);
        materials["_2dxFX_Hologram"].SetFloat("_Distortion", 0.6f);
        materials["_2dxFX_Hologram"].SetFloat("_Size", 0.5f);
        materials["_2dxFX_Outline"].SetColor("_ColorX", Color.red);
        materials["_2dxFX_Outline"].SetFloat("_OutLineSpread", 0.01f);
        materials["_2dxFX_HSV"].SetFloat("_HueShift", 120f);
        materials["_2dxFX_Pixel8bitsGB"].SetFloat("_Size", 0.5f);
        materials["Pixel-Tint Diffuse"].SetColor("_Color", new Color(1f, 0.8f, 0.8f, 1f));
        // The game's RainDistortion material (sharedassets23.assets path ID 2).
        materials["DistortionShader"].SetVector("_IntensityAndScrolling", new Vector4(0.001f, 0.001f, 1f, 1f));
        foreach (Material material in materials.Values)
            EditorUtility.SetDirty(material);
        AssetDatabase.SaveAssets();

        for (int i = 0; i < Grid.Length; i++)
        {
            GameObject go = new GameObject(Grid[i]);
            go.transform.position = new Vector3(-6f + 4f * (i % 4), i < 4 ? 2.2f : -2.2f, 0f);
            go.transform.localScale = Vector3.one * 2.6f;
            SpriteRenderer renderer = go.AddComponent<SpriteRenderer>();
            renderer.sprite = sprite;
            renderer.sharedMaterial = materials[Grid[i]];
        }

        const string leafPath = "Assets/Gen/RainDistortion_leaf.png";
        if (File.Exists(leafPath))
        {
            Sprite leaf = ImportSprite(leafPath);
            string[] names = { "DistortionShader", "Sprites-Default" };
            for (int i = 0; i < names.Length; i++)
            {
                GameObject go = new GameObject("RainDistortion " + names[i]);
                go.transform.position = new Vector3(i == 0 ? -4f : 4f, 0f, 0f);
                go.transform.localScale = Vector3.one * 7f;
                SpriteRenderer renderer = go.AddComponent<SpriteRenderer>();
                renderer.sprite = leaf;
                renderer.sharedMaterial = materials[names[i]];
                renderer.sortingOrder = 10;
            }
            // Control: Custom/Distortion's GrabPass SubShader alone, at 30 times the game's intensity, over the
            // bottom row. If the player runs GrabPass, the sprites under it look shifted; if not, it falls back
            // to the default shader and the leaf shows.
            Shader grab = AssetDatabase.LoadAssetAtPath<Shader>("Assets/TestShaders/GrabPassDistortion.shader");
            if (grab != null)
            {
                Material control = new Material(grab);
                control.SetVector("_IntensityAndScrolling", new Vector4(0.03f, 0.03f, 1f, 1f));
                AssetDatabase.CreateAsset(control, "Assets/Gen/GrabPassDistortion.mat");
                GameObject go = new GameObject("GrabPass control");
                go.transform.position = new Vector3(0f, -2.2f, 0f);
                go.transform.localScale = new Vector3(7f, 10f, 1f);
                SpriteRenderer renderer = go.AddComponent<SpriteRenderer>();
                renderer.sprite = leaf;
                renderer.sharedMaterial = control;
                renderer.sortingOrder = 10;
            }
        }

        GameObject lightObject = new GameObject("Point light");
        Light light = lightObject.AddComponent<Light>();
        light.type = LightType.Point;
        light.range = 6f;
        light.intensity = 3f;
        light.color = new Color(1f, 0.6f, 0.2f);
        light.renderMode = LightRenderMode.ForcePixel;
        lightObject.AddComponent<TestMover>();
        foreach (Light directional in Object.FindObjectsOfType<Light>())
            if (directional.type == LightType.Directional)
                directional.intensity = 0.5f;
        EditorSceneManager.SaveScene(scene, scenePath);
    }
}
