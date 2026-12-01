using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

// Unity.exe -batchmode -quit -nographics -projectPath work/shadertest -executeMethod ShaderTest.Run
//     -target psp2|windows -out <build dir>
// Makes one material per shader in Assets/Shaders (under Resources, so the build includes every variant),
// reports each shader's import errors, then builds a player for the target: the build compiles every
// variant for the target's graphics APIs (psp2cgc for the PS Vita) and logs "Shader error in ...".
// For the PS Vita the build's scene is a visual check: TestScene, or TestLights with -scene lights.
public static class ShaderTest
{
    const string ShaderDir = "Assets/Shaders";
    const string MaterialDir = "Assets/Resources/Materials";

    static string Arg(string name, string fallback)
    {
        string[] args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
    }

    static void ReportErrors(string path, Shader shader)
    {
        // ShaderUtil.GetShaderErrors is internal in 5.3.
        MethodInfo method = typeof(ShaderUtil).GetMethod("GetShaderErrors", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (method == null)
            return;
        Array errors = method.Invoke(null, new object[] { shader }) as Array;
        if (errors == null)
            return;
        foreach (object error in errors)
        {
            List<string> fields = new List<string>();
            foreach (FieldInfo field in error.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                fields.Add(field.Name + "=" + field.GetValue(error));
            Debug.Log("SHADERTEST import-error " + path + " | " + string.Join(" | ", fields.ToArray()));
        }
    }

    public static void Run()
    {
        string target = Arg("-target", "psp2");
        string output = Arg("-out", "Build/" + target);
        AssetDatabase.Refresh();
        Directory.CreateDirectory(MaterialDir);
        Dictionary<string, Material> materials = new Dictionary<string, Material>();
        string[] files = Directory.GetFiles(ShaderDir, "*.shader");
        Array.Sort(files, StringComparer.Ordinal);
        foreach (string file in files)
        {
            string path = file.Replace('\\', '/');
            Shader shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
            if (shader == null)
            {
                Debug.LogError("SHADERTEST missing " + path);
                continue;
            }
            Debug.Log("SHADERTEST shader " + path + " name=" + shader.name);
            ReportErrors(path, shader);
            string stem = Path.GetFileNameWithoutExtension(path);
            string materialPath = MaterialDir + "/" + stem + ".mat";
            Material material = AssetDatabase.LoadAssetAtPath<Material>(materialPath);
            if (material == null)
            {
                material = new Material(shader);
                AssetDatabase.CreateAsset(material, materialPath);
            }
            else
                material.shader = shader;
            materials[stem] = material;
        }
        AssetDatabase.SaveAssets();
        Debug.Log("SHADERTEST shaders=" + files.Length);

        BuildTarget buildTarget = target == "psp2" ? BuildTarget.PSP2 : BuildTarget.StandaloneWindows;
        BuildTargetGroup targetGroup = buildTarget == BuildTarget.PSP2 ? BuildTargetGroup.PSP2 : BuildTargetGroup.Standalone;
        if (!EditorUserBuildSettings.SwitchActiveBuildTarget(targetGroup, buildTarget))
        {
            Debug.LogError("SHADERTEST Failed: cannot switch to " + buildTarget);
            EditorApplication.Exit(2);
            return;
        }
        string scenePath = "Assets/Test.unity";
        string[] scenes = { scenePath };
        if (buildTarget == BuildTarget.PSP2)
        {
            if (Arg("-scene", "grid") == "perf")
                scenes = TestPerfLights.Make(materials);
            else if (Arg("-scene", "grid") == "gpu")
                scenes = TestPerfGpu.Make(materials);
            else if (Arg("-scene", "grid") == "berserk")
                scenes = TestPerfGpu.MakeBerserk(materials);
            else if (Arg("-scene", "grid") == "levels")
                scenes = TestLevelLights.Make(materials);
            else if (Arg("-scene", "grid") == "lights")
                TestLights.Make(scenePath, materials);
            else
                TestScene.Make(scenePath, materials);
            EditorUserBuildSettings.psp2BuildSubtarget = PSP2BuildSubtarget.PCHosted;
            PlayerSettings.productName = "MRB Shaders";
            PlayerSettings.PSVita.contentID = "IV0000-MRBS00001_00-0000000000000000";
            PlayerSettings.PSVita.shortTitle = "MRB Shaders";
            PlayerSettings.PSVita.memoryExpansionMode = PlayerSettings.PSVita.PSVitaMemoryExpansionMode.ExpandBy109MB;
            PlayerSettings.SetScriptingBackend(BuildTargetGroup.PSP2, ScriptingImplementation.Mono2x);
        }
        else
        {
            EditorSceneManager.SaveScene(EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single), scenePath);
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows, new[] { GraphicsDeviceType.Direct3D9, GraphicsDeviceType.Direct3D11 });
            output = Path.Combine(output, "test.exe");
        }
        // -development: a development player, which prints Unity's log (and "Shader Unsupported" warnings).
        BuildOptions options = Array.IndexOf(Environment.GetCommandLineArgs(), "-development") >= 0 ? BuildOptions.Development : BuildOptions.None;
        BuildReport report = BuildPipeline.BuildPlayer(scenes, output, buildTarget, options);
        if (report.summary.result != BuildResult.Succeeded)
        {
            Debug.LogError("SHADERTEST Failed: " + report.summary.result + " (" + report.summary.totalErrors + " errors)");
            EditorApplication.Exit(1);
            return;
        }
        Debug.Log("SHADERTEST Succeeded: " + output);
    }
}
