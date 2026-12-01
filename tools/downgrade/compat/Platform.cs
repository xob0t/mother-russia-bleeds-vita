using System.IO;
using UnityEngine;

// Compatibility bridge so MRB's compat modules read Vita status, flags and data folder through vitakit's
// ProbeFiles and MrbFlags.
namespace MrbCompat
{
    public static class Platform
    {
        public const string DataFolder = ProbeFiles.Folder;

        public static bool Vita
        {
            get { return Application.platform == RuntimePlatform.PSP2; }
        }

        public static string[] Args
        {
            get { return ProbeFiles.Args; }
        }

        public static string Value(string flag)
        {
            return MrbFlags.Value(ProbeFiles.Args, flag);
        }

        public static string Folder()
        {
            Directory.CreateDirectory(DataFolder);
            return DataFolder;
        }
    }
}
