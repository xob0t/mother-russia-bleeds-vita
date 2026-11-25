using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

// The rules the rewritten game calls (tools/rewriter/Passes.cs names the sites). Each keeps the game's own
// behaviour off the PS Vita.
namespace MrbCompat
{
    // Toolbox.Awake adds the game's Steam layer (PlatformManager -> PlatformInterfaceSteam -> SteamManager)
    // only when it finds Steam's library in the working directory: File.Exists("steam_api.dll") and four
    // other names. Those checks come here. On the PS Vita there is no Steam, and the game runs in its own
    // Steam-free mode: no PlatformManager, so every achievement, leaderboard and online check is skipped
    // (each is guarded by platformManager != null).
    public static class Steam
    {
        public static bool LibraryExists(string path)
        {
            return !Platform.Vita && File.Exists(path);
        }
    }

    // SaveData.Save and Load open "Savegame.nekro" relative to the working directory, which on the PS Vita is
    // the read-only app0:. There the file is ux0:data/MRB/Savegame.nekro. The format stays the game's
    // (BinaryFormatter, every setting and the progress); its PS4 PlayerPrefs code saves only part of it.
    public static class Saves
    {
        public static FileStream Open(string path, FileMode mode, FileAccess access, FileShare share)
        {
            if (Platform.Vita && !Path.IsPathRooted(path)) path = Platform.Folder() + "/" + path;
            return File.Open(path, mode, access, share);
        }
    }

    // Toolbox sets the PC's resolution and fullscreen mode from the save (a 1920x1080 default, the options
    // menu's list of 15 sizes). The PS Vita's screen is 960x544 and can't change: these do nothing there.
    public static class ScreenMode
    {
        public static void SetResolution(int width, int height, bool fullscreen)
        {
            if (!Platform.Vita) Screen.SetResolution(width, height, fullscreen);
        }

        public static void SetFullScreen(bool fullscreen)
        {
            if (!Platform.Vita) Screen.fullScreen = fullscreen;
        }
    }

    // The button prompt sets (Iconbank.Category: NONE 0, KEYBOARD 1, XBOX 2, SONY 3, then the trophies). The
    // game picks Sony prompts only for a joystick whose name has "PS3", "PS4", "Sony" or "Wireless
    // Controller", and keyboard prompts while a keyboard map is on (Player1's is, by default). On the PS
    // Vita every pad, keyboard or unknown set is Sony's.
    public static class Prompts
    {
        const int None = 0, Keyboard = 1, Xbox = 2, Sony = 3;

        public static int Category(int category)
        {
            if (!Platform.Vita) return category;
            return category == None || category == Keyboard || category == Xbox ? Sony : category;
        }

        // What GameManager.GetButtonName(button, player, onlyKeyboard) returns: the key the prompts look up in
        // Iconbank's Sony set (the in-game hints, the loading tips' and dialogs' [Action] icons, the player
        // selection's "PRESS" icons). The game asks the player's joystick maps for the element the action is on and
        // falls back to the keyboard maps' key names, which aren't in the Sony set: on the PS Vita it did whenever
        // the lookup missed (no pad in Unity's slot yet at boot, the joystick's id not the player's, players 2-4
        // with keyboard maps or none: "O", "E", "Keypad 3", "Jump", shown as a white box). On the PS Vita each
        // action has one place (tools/rewriter/rewired_assets.py; Life and Berserk on the touchscreen,
        // TouchZones), so the key comes from this table instead, for every player. The keys are the Sony set's
        // own: the PS Vita's art is drawn over the textures behind them (tools/rewriter/prompt_assets.py: L1 is
        // the L shoulder, R1 R, L2/R2 the touchscreen's halves, Options START, Right Stick Button SELECT). The
        // keyboard remapping screen (onlyKeyboard) and actions not in the table keep the game's names.
        static readonly Dictionary<string, string> VitaKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Jump", "Cross" }, { "Grab", "Circle" }, { "Punch", "Square" }, { "Kick", "Triangle" },
            { "Sample", "L1" }, { "Dash", "R1" }, { "Life", "L2 +" }, { "Berserk", "R2 +" },
            { "Start", "Options" }, { "Select", "Right Stick Button" },
            { "Up", "D-Pad Up" }, { "Down", "D-Pad Down" }, { "Right", "D-Pad Right" }, { "Left", "D-Pad Left" },
        };

        public static string ButtonName(string name, string button, bool onlyKeyboard)
        {
            string key;
            if (!Platform.Vita || onlyKeyboard || button == null || !VitaKeys.TryGetValue(button, out key)) return name;
            return key;
        }

        // A language key the game picks by prompt set: the loading screen says PRESS_OPTIONS ("Press Options")
        // when its set is Sony's, PRESS_START otherwise. The PS Vita's button is Start.
        public static string TextKey(string key)
        {
            return Platform.Vita && key == "PRESS_OPTIONS" ? "PRESS_START" : key;
        }
    }

    // SplashScreen plays the publisher and developer logos as MovieTextures, which the PS Vita's UnityEngine
    // doesn't have: the rewriter retypes its MovieTexture[] field to Texture[] and sends the calls here.
    // Off the PS Vita they reach MovieTexture by reflection; on the PS Vita there is no movie to play, and
    // SplashScreen, finding none, skips to the menu.
    public static class Movies
    {
        static object Get(Texture movie, string name)
        {
            if (movie == null) return null;
            PropertyInfo property = movie.GetType().GetProperty(name);
            return property == null ? null : property.GetValue(movie, null);
        }

        public static void Play(Texture movie)
        {
            if (movie == null) return;
            MethodInfo play = movie.GetType().GetMethod("Play", Type.EmptyTypes);
            if (play != null) play.Invoke(movie, null);
        }

        public static void Stop(Texture movie)
        {
            if (movie == null) return;
            MethodInfo stop = movie.GetType().GetMethod("Stop", Type.EmptyTypes);
            if (stop != null) stop.Invoke(movie, null);
        }

        public static AudioClip AudioClip(Texture movie)
        {
            return Get(movie, "audioClip") as AudioClip;
        }

        public static float Duration(Texture movie)
        {
            object duration = Get(movie, "duration");
            return duration is float ? (float)duration : 0f;
        }

        public static bool IsPlaying(Texture movie)
        {
            object playing = Get(movie, "isPlaying");
            return playing is bool && (bool)playing;
        }
    }
}

namespace MrbCompat
{
    // The flashbang (Weapon.FLASHBANG's explosion, the only caller of CameraZoom.ActivateFlash): the game raises the
    // camera's Levels output black to the flash's opacity (100 of 255: the picture washed out to grey) and fades it
    // back over 100 / Global.flash_disappear_speed (175) = 0.57 s of game time; besides, CameraZoom.OnPostRender
    // reads the whole screen back into a new Texture2D (ReadPixels, Apply) and shows it over the scene as an
    // after-image at 100/255 alpha, fading with it. On the PS Vita that read-back stalls the frame (a full-screen
    // GPU read and a 960x544 texture upload), comes out upside down and at the wrong place, and when it lands after
    // the fade has ended (the fade turns the after-image off only while it runs) it stays on screen until the next
    // flashbang (45 s in level 4-4). There the capture is skipped: the rewriter starts OnPostRender with
    // "if (Flash.SkipCapture()) return;", so the after-image never shows, and the Levels wash-out, the game's own
    // flash, plays and ends as on the PC.
    //   -mrb-flash capture   the game's capture on the PS Vita
    public static class Flash
    {
        static bool? skip;

        public static bool SkipCapture()
        {
            if (skip == null) skip = Platform.Vita && Platform.Value("-mrb-flash") != "capture";
            return skip.Value;
        }
    }
}
