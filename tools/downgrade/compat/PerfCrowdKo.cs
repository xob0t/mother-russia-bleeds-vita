using System.Collections.Generic;
using UnityEngine;

// -mrb-crowd-ko <part+part...>|none (PerfCrowd.cs): measurement only. Switches parts of a frame off so a console A/B
// (-mrb-crowd-alt) shows what each costs; the look, the UI and the characters' behaviour break while it is on.
//   ui        every EventSystem and GraphicRaycaster (uGUI's input: a raycast through the canvases every frame)
//   anims     the Animators of characters (a component named Enemy, Player or Character on the same object)
//   shadows   the SpriteRenderers of the ShadowMaker objects (every character's and weapon's shadow)
//   bodies    the SpriteRenderers of characters (as anims)
//   hints     the Canvases under a PlayerHint (the hint bubble every character and weapon carries)
//   decor     the animated decor's behaviours (AnimatedSprite, AnimatedBackgroundSprite, WiggleObject, RotatingLight,
//             BlinkingLight, RotatingSpot): their work and the engine's call into each
//   audio     every AudioManager (one per character)
// What it switched off is looked for again every second (new characters) and switched back on when the set changes.
namespace MrbCompat
{
    public static class PerfCrowdKo
    {
        static string parts = "";
        static readonly List<Behaviour> behaviours = new List<Behaviour>();
        static readonly List<Renderer> renderers = new List<Renderer>();
        static float next;

        public static void Set(string set)
        {
            set = set ?? "";
            if (set == parts) return;
            Restore();
            parts = set;
            next = 0f;
        }

        static void Restore()
        {
            foreach (Behaviour b in behaviours) if (b != null) b.enabled = true;
            foreach (Renderer r in renderers) if (r != null) r.enabled = true;
            behaviours.Clear();
            renderers.Clear();
        }

        static bool Has(string part)
        {
            foreach (string p in parts.Split('+')) if (p == part) return true;
            return false;
        }

        static bool IsCharacter(Component c)
        {
            return c.GetComponent("Enemy") != null || c.GetComponent("Player") != null || c.GetComponent("Character") != null;
        }

        static void Off(Behaviour b)
        {
            if (b == null || !b.enabled) return;
            b.enabled = false;
            behaviours.Add(b);
        }

        static void Off(Renderer r)
        {
            if (r == null || !r.enabled) return;
            r.enabled = false;
            renderers.Add(r);
        }

        // Once a frame from PerfCrowd.Update.
        public static void Frame()
        {
            if (parts.Length == 0 || Time.realtimeSinceStartup < next) return;
            next = Time.realtimeSinceStartup + 1f;
            if (Has("ui"))
                foreach (Behaviour b in Object.FindObjectsOfType<Behaviour>())
                {
                    string name = b.GetType().Name;
                    if (name == "EventSystem" || name == "GraphicRaycaster") Off(b);
                }
            if (Has("anims"))
                foreach (Animator a in Object.FindObjectsOfType<Animator>())
                    if (IsCharacter(a)) Off(a);
            if (Has("shadows") || Has("bodies"))
                foreach (SpriteRenderer r in Object.FindObjectsOfType<SpriteRenderer>())
                {
                    if (Has("shadows") && r.GetComponent("ShadowMaker") != null) Off(r);
                    else if (Has("bodies") && IsCharacter(r)) Off(r);
                }
            if (Has("decor") || Has("audio"))
                foreach (MonoBehaviour b in Object.FindObjectsOfType<MonoBehaviour>())
                {
                    string name = b.GetType().Name;
                    if (Has("decor") && (name == "AnimatedSprite" || name == "AnimatedBackgroundSprite" || name == "WiggleObject" || name == "RotatingLight" ||
                                         name == "BlinkingLight" || name == "RotatingSpot")) Off(b);
                    else if (Has("audio") && name == "AudioManager") Off(b);
                }
            if (Has("hints"))
                foreach (Canvas c in Object.FindObjectsOfType<Canvas>())
                    if (c.GetComponent("PlayerHint") != null || c.transform.Find("BubbleHint") != null ||
                        (c.transform.parent != null && c.transform.parent.GetComponent("PlayerHint") != null))
                        Off(c);
        }
    }
}
