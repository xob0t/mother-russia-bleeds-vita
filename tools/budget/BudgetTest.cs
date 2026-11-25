using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

// Unity.exe -batchmode -quit -buildTarget psp2 -projectPath work/budgettest -executeMethod BudgetTest.Vita -out <dir>
// (tools/budget/budgettest.py build). A scene with BudgetProbe, IL2CPP, PC Hosted, development player.
public static class BudgetTest
{
    static string Arg(string name, string fallback)
    {
        string[] args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
    }

    public static void Vita()
    {
        if (!EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTarget.PSP2))
        {
            Debug.LogError("BUDGET_BUILD Failed: no PS Vita support");
            EditorApplication.Exit(2);
            return;
        }
        AssetDatabase.Refresh();
        foreach (string guid in AssetDatabase.FindAssets("t:Texture2D", new[] { "Assets/Resources" }))
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            int max; TextureImporterFormat fmt;
            importer.GetPlatformTextureSettings("PSP2", out max, out fmt);
            var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            int sprites = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().Count();
            Debug.Log("BUDGET_IMPORT " + path + " asked=" + fmt + "@" + max + " got=" + tex.format + " " + tex.width + "x" + tex.height +
                      " sprites=" + sprites + " ppu=" + importer.spritePixelsToUnits + " filter=" + tex.filterMode);
        }

        const string scenePath = "Assets/Budget.unity";
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        new GameObject("Probe").AddComponent<BudgetProbe>();
        EditorSceneManager.SaveScene(scene, scenePath);

        EditorUserBuildSettings.psp2BuildSubtarget = PSP2BuildSubtarget.PCHosted;
        PlayerSettings.productName = "MRB Budget";
        PlayerSettings.PSVita.contentID = "IV0000-MRBB00001_00-0000000000000000";
        PlayerSettings.PSVita.shortTitle = "MRB Budget";
        PlayerSettings.PSVita.memoryExpansionMode = PlayerSettings.PSVita.PSVitaMemoryExpansionMode.ExpandBy109MB;
        PlayerSettings.SetPropertyInt("ScriptingBackend", (int)ScriptingImplementation.IL2CPP, BuildTargetGroup.PSP2);
        PlayerSettings.showUnitySplashScreen = false;

        string output = Arg("-out", "Build/vita");
        string error = BuildPipeline.BuildPlayer(new[] { scenePath }, output, BuildTarget.PSP2, BuildOptions.Development);
        if (!string.IsNullOrEmpty(error))
        {
            Debug.LogError("BUDGET_BUILD Failed: " + error);
            EditorApplication.Exit(1);
            return;
        }
        Debug.Log("BUDGET_BUILD Succeeded: " + output);
    }
}
