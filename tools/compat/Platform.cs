using System;
using System.IO;
using System.Linq;
using UnityEngine;

// What MrbCompat's rules ask about the player they run on. The game's DLLs are patched once for every
// platform (tools/rewrite.py), so each rule checks Application.platform and keeps the game's own
// behaviour off the PS Vita (the editor, a Windows test build).
// Flags: the command line, and on the PS Vita the words of ux0:data/MRB/args.txt (a player there has no
// command line).
//   -mrb-rewired game   Rewired reads every joystick slot and Unity's mouse, as the game does (RewiredInput.cs)
namespace MrbCompat
{
    public static class Platform
    {
        public const string DataFolder = "ux0:data/MRB";

        static string[] args;

        public static bool Vita
        {
            get { return Application.platform == RuntimePlatform.PSP2; }
        }

        public static string[] Args
        {
            get
            {
                if (args != null) return args;
                string[] line = Environment.GetCommandLineArgs();
                if (!Vita) return args = line;
                try
                {
                    string file = DataFolder + "/args.txt";
                    if (!File.Exists(file)) return args = line;
                    string[] words = File.ReadAllText(file).Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    return args = line.Concat(words).ToArray();
                }
                catch (Exception)
                {
                    return args = line;
                }
            }
        }

        // The word after a flag, or null.
        public static string Value(string flag)
        {
            string[] all = Args;
            int i = Array.IndexOf(all, flag);
            return i >= 0 && i + 1 < all.Length ? all[i + 1] : null;
        }

        // ux0:data/MRB, created on first use.
        public static string Folder()
        {
            Directory.CreateDirectory(DataFolder);
            return DataFolder;
        }
    }
}
