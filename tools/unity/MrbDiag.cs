using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

// Diagnostics for the pipeline's build errors, in batch mode:
//   Unity.exe -batchmode -quit -nographics -buildTarget psp2 -projectPath <project> -executeMethod MrbDiag.HideFlags -assets <path;path>
// Logs (MRB_DIAG lines) every object of the assets, and of what they depend on, that has HideFlags set.
public static class MrbDiag
{
    public static void HideFlags()
    {
        string[] args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, "-assets");
        string[] paths = (i >= 0 && i + 1 < args.Length ? args[i + 1] : "Assets/Resources/GlobalObject.prefab").Split(';');
        foreach (string path in paths)
        {
            UnityEngine.Object[] objects = AssetDatabase.LoadAllAssetsAtPath(path);
            Debug.Log("MRB_DIAG " + path + ": " + objects.Length + " objects");
            foreach (UnityEngine.Object o in objects.Where(o => o != null && o.hideFlags != UnityEngine.HideFlags.None))
                Debug.Log("MRB_DIAG own " + o.GetType().Name + " '" + o.name + "' " + o.hideFlags + Owner(o));
            UnityEngine.Object main = AssetDatabase.LoadMainAssetAtPath(path);
            foreach (UnityEngine.Object o in EditorUtility.CollectDependencies(new[] { main }))
                if (o != null && (o.hideFlags & UnityEngine.HideFlags.DontSave) != 0)
                    Debug.Log("MRB_DIAG dependency " + o.GetType().Name + " '" + o.name + "' " + o.hideFlags + " at " + AssetDatabase.GetAssetPath(o) + Owner(o));
            // Who references a DontSave object: each component's serialized object references.
            foreach (Component c in objects.OfType<Component>())
            {
                var so = new SerializedObject(c);
                SerializedProperty p = so.GetIterator();
                while (p.Next(true))
                    if (p.propertyType == SerializedPropertyType.ObjectReference && p.objectReferenceValue != null &&
                        (p.objectReferenceValue.hideFlags & UnityEngine.HideFlags.DontSave) != 0)
                        Debug.Log("MRB_DIAG reference " + c.GetType().FullName + " on '" + c.gameObject.name + "' ." + p.propertyPath +
                                  " -> " + p.objectReferenceValue.GetType().Name + " '" + p.objectReferenceValue.name + "' " + p.objectReferenceValue.hideFlags);
            }
        }
        EditorApplication.Exit(0);
    }

    static string Owner(UnityEngine.Object o)
    {
        var c = o as Component;
        return c != null ? " on '" + c.gameObject.name + "'" : "";
    }
}
