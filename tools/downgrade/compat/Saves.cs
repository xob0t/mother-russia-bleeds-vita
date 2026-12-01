using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

// Mother Russia Bleeds' part of Saves (kit:compat/Saves.cs): ux0:data/MRB (preserving existing Vita saves),
// Saves.Open for SaveData.Save/Load's relative Savegame.nekro path, and Saves.BindToType so Unity 5.3 / PC
// (Mono 2.0) Savegame.nekro files deserialize cleanly under Unity 2018.2 (.NET 4.x).
namespace MrbCompat
{
    public static partial class Saves
    {
        const string VitaFolder = "ux0:data/MRB";
        const string MonoDefaultComparer = "System.Collections.Generic.EqualityComparer`1+DefaultComparer[[";

        static partial void PortVitaFolder(ref string folder)
        {
            folder = VitaFolder;
        }

        public static FileStream Open(string path, FileMode mode, FileAccess access, FileShare share)
        {
            if (Platform.Vita && !Path.IsPathRooted(path))
            {
                Directory.CreateDirectory(GameFolder);
                path = GameFolder + "/" + path;
            }
            return File.Open(path, mode, access, share);
        }

        // Replaces VersionDeserializationBinder.BindToType: resolves MRB.Game types and remaps Mono 2.0's
        // EqualityComparer`1+DefaultComparer (written into Savegame.nekro's Dictionary<enum, ...> fields by
        // Unity 5.3) onto Unity 2018.2's runtime EqualityComparer<T>.Default type.
        public static Type BindToType(string assemblyName, string typeName)
        {
            if (string.IsNullOrEmpty(assemblyName) || string.IsNullOrEmpty(typeName)) return null;
            if (typeName.StartsWith(MonoDefaultComparer, StringComparison.Ordinal))
            {
                int start = MonoDefaultComparer.Length;
                int end = typeName.LastIndexOf("]]", StringComparison.Ordinal);
                if (end > start)
                {
                    string elemName = typeName.Substring(start, end - start);
                    Type elem = TypeNames.GetType(elemName);
                    if (elem == null)
                    {
                        int comma = elemName.IndexOf(',');
                        if (comma > 0) elem = TypeNames.GetType(elemName.Substring(0, comma).Trim() + ", MRB.Game");
                    }
                    if (elem != null)
                    {
                        try
                        {
                            object def = typeof(EqualityComparer<>).MakeGenericType(elem)
                                .GetProperty("Default", BindingFlags.Public | BindingFlags.Static)
                                .GetValue(null, null);
                            if (def != null)
                            {
                                Debug.Log("MRB_SAVES mapped Mono 2.0 comparer for " + elem.FullName + " -> " + def.GetType().FullName);
                                return def.GetType();
                            }
                        }
                        catch (Exception)
                        {
                        }
                        string replacement = elem.IsEnum ? "EnumEqualityComparer`1" : "ObjectEqualityComparer`1";
                        Type fallback = TypeNames.GetType(typeName.Replace("EqualityComparer`1+DefaultComparer", replacement) + ", mscorlib");
                        if (fallback != null) return fallback;
                    }
                }
            }
            return TypeNames.GetType(typeName + ", MRB.Game");
        }
    }
}
