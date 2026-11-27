using System;
using System.Reflection;
using UnityEngine;

// -mrb-touch-test (docs/diag.md): proof that the touch zones (Touch.cs) heal and go berserk. At Player1's first read
// of Life or Berserk in a level, its life is set to half and its syringe filled (Syringue.drug_quantity to
// drug_max_quantity), so either injection can fire; then, for 5 s after each read the zone made true, every change
// of the Player's injected, injection_type, current_life, berserk and the syringe's drug_quantity is logged:
//   MRB_TOUCHTEST primed: life 5/10, drug 40/40 (slot 10)
//   MRB_TOUCHTEST frame 2312: injected True injection_type life life 5 berserk False drug 40
// A heal shows as injected True / injection_type life, then life up and drug down by a slot. Reflection only, and
// only with the flag; without it, one static bool read per call.
namespace MrbCompat
{
    public static class DiagTouch
    {
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static int on = -1;
        static object primed, watched;
        static float until;
        static string last;

        static bool On
        {
            get
            {
                if (on < 0) on = Array.IndexOf(Platform.Args, "-mrb-touch-test") >= 0 ? 1 : 0;
                return on == 1;
            }
        }

        // Each of Player1's reads of Life or Berserk; pressed: the zone made it true.
        public static void Read(object player, bool pressed)
        {
            if (!On || player == null) return;
            try
            {
                if (!ReferenceEquals(player, primed))
                {
                    primed = player;
                    object syringe = Get(player, "syringue");
                    int life = (int)Get(player, "life");
                    Set(player, "current_life", Mathf.Max(1f, Mathf.Floor(life * 0.5f)));
                    Set(syringe, "drug_quantity", (float)Get(syringe, "drug_max_quantity"));
                    Debug.Log("MRB_TOUCHTEST primed: life " + Get(player, "current_life") + "/" + life + ", drug " + Get(syringe, "drug_quantity") + "/" +
                              Get(syringe, "drug_max_quantity") + " (slot " + Get(syringe, "slot_quantity") + ")");
                }
                if (pressed)
                {
                    watched = player;
                    until = Time.realtimeSinceStartup + 5f;
                }
            }
            catch (Exception exception)
            {
                on = 0;
                Debug.Log("MRB_TOUCHTEST failed, off: " + exception);
            }
        }

        // Once a frame (TouchZones.Advance).
        public static void Frame()
        {
            if (on != 1 || watched == null) return;
            if (Time.realtimeSinceStartup > until || (watched as UnityEngine.Object) == null)
            {
                watched = null;
                return;
            }
            try
            {
                string now = "injected " + Get(watched, "injected") + " injection_type " + Get(watched, "injection_type") + " life " + Get(watched, "current_life") +
                             " berserk " + Get(watched, "berserk") + " drug " + Get(Get(watched, "syringue"), "drug_quantity");
                if (now != last) Debug.Log("MRB_TOUCHTEST frame " + Time.frameCount + ": " + now);
                last = now;
            }
            catch (Exception exception)
            {
                on = 0;
                Debug.Log("MRB_TOUCHTEST failed, off: " + exception);
            }
        }

        static FieldInfo Field(object target, string name)
        {
            for (Type type = target.GetType(); type != null; type = type.BaseType)
            {
                FieldInfo field = type.GetField(name, Fields | BindingFlags.DeclaredOnly);
                if (field != null) return field;
            }
            throw new MissingFieldException(target.GetType().FullName, name);
        }

        static object Get(object target, string name)
        {
            return Field(target, name).GetValue(target);
        }

        static void Set(object target, string name, object value)
        {
            Field(target, name).SetValue(target, value);
        }
    }
}
