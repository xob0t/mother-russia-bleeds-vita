using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

// Batch-mode entry point of tools/pipeline.py build (Unity 5.3.6p5 API):
//   Unity.exe -batchmode -quit -nographics -buildTarget psp2 -projectPath <project> -executeMethod MrbBuild.Vita
//     -buildOutput <dir> -titleId <9 chars> [-development] [-sceneCount <n>]
// Builds a PC Hosted PS Vita player with IL2CPP from the build settings' scenes. Writes MRB_BUILD lines
// the pipeline reads.
public static class MrbBuild
{
    const string ShortTitle = "MR Bleeds";
    const string Title = "Mother Russia Bleeds";

    static string Arg(string name, string fallback)
    {
        string[] args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
    }

    public static void Vita()
    {
        string[] args = Environment.GetCommandLineArgs();
        string output = Arg("-buildOutput", null);
        string titleId = Arg("-titleId", null);
        if (output == null || titleId == null || titleId.Length != 9)
        {
            Debug.LogError("MRB_BUILD Failed: needs -buildOutput <dir> -titleId <9 characters>");
            EditorApplication.Exit(2);
            return;
        }
        if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.PSP2 && !EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTarget.PSP2))
        {
            Debug.LogError("MRB_BUILD Failed: PS Vita build support is not available");
            EditorApplication.Exit(2);
            return;
        }
        EditorUserBuildSettings.psp2BuildSubtarget = PSP2BuildSubtarget.PCHosted;
        PlayerSettings.productName = Title;
        PlayerSettings.PSVita.contentID = "IV0000-" + titleId + "_00-0000000000000000";
        PlayerSettings.PSVita.shortTitle = ShortTitle;
        PlayerSettings.PSVita.appVersion = "01.00";
        PlayerSettings.PSVita.masterVersion = "01.00";
        // The largest application memory budget; the game's art is sized for PCs.
        PlayerSettings.PSVita.memoryExpansionMode = PlayerSettings.PSVita.PSVitaMemoryExpansionMode.ExpandBy109MB;
        // .NET 2.0, not Subset: the game's saves use BinaryFormatter (docs/code.md).
        PlayerSettings.apiCompatibilityLevel = ApiCompatibilityLevel.NET_2_0;
        PlayerSettings.SetPropertyInt("ScriptingBackend", (int)ScriptingImplementation.IL2CPP, BuildTargetGroup.PSP2);
        PlayerSettings.showUnitySplashScreen = false;
        // IL2CPP null checks (--emit-null-checks): without them a null field read is a raw read of page 0, which
        // the console turns into a data abort where Mono (the PC game) throws a NullReferenceException and goes on.
        // Array bounds checks come from IL2CPP_ADDITIONAL_ARGS, set by tools/pipeline/build.py.
        EditorUserBuildSettings.explicitNullChecks = true;

        string[] scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
        int count;
        if (int.TryParse(Arg("-sceneCount", ""), out count) && count > 0 && count < scenes.Length)
            scenes = scenes.Take(count).ToArray();
        BuildOptions options = args.Contains("-development") ? BuildOptions.Development : BuildOptions.None;

        Debug.Log("MRB_BUILD start hasPro=" + UnityEditorInternal.InternalEditorUtility.HasPro() +
                  " backend=" + (ScriptingImplementation)PlayerSettings.GetPropertyInt("ScriptingBackend", BuildTargetGroup.PSP2) +
                  " expansion=" + PlayerSettings.PSVita.memoryExpansionMode +
                  " nullChecks=" + EditorUserBuildSettings.explicitNullChecks +
                  " il2cppArgs=" + Environment.GetEnvironmentVariable("IL2CPP_ADDITIONAL_ARGS") +
                  " options=" + options + " scenes=" + scenes.Length + " first=" + (scenes.Length > 0 ? scenes[0] : "none"));
        DateTime started = DateTime.Now;
        string error = BuildPipeline.BuildPlayer(scenes, output, BuildTarget.PSP2, options);
        double seconds = (DateTime.Now - started).TotalSeconds;
        if (!string.IsNullOrEmpty(error))
        {
            Debug.LogError("MRB_BUILD Failed after " + seconds.ToString("F0") + "s: " + error);
            EditorApplication.Exit(1);
            return;
        }
        Debug.Log("MRB_BUILD Succeeded in " + seconds.ToString("F0") + "s: " + output);
        EditorApplication.Exit(0);
    }
}
