using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

// Cinematic skips, for tests (docs/diag.md, "Cinematic skips").
//   -mrb-cine-trace        every change of the cinematics' state, logged as it happens (checked each frame):
//                          each CinematicDialog (activated, launching, transition, skip, ended, line), player 1
//                          (Player.controller 1: is_bot, started, waiting, ended, controls, colliders, grounded,
//                          punched, lock_next_input), the Train and the bosses' AI, the camera's locks,
//                          the camera checkpoints left and GameManager's boss_death and scene_transition.
//                          `MRB_CINE f=<frame> t=<scene time> <object> <field> <old> -> <new>`.
//   -mrb-skip-once <dialog>[:<s>][,<dialog>[:<s>]...]
//                          one press of Start (GameManager.IsStartPressed true for one frame), s seconds (default 0)
//                          after the named CinematicDialog's object becomes activated: a player's single skip at a
//                          chosen moment, instead of -mrb-skip's press every 0.35 s (give -mrb-skip off with it).
//                          `MRB_CINE skip press for <dialog> at ...`.
// Off: nothing runs (DiagHeartbeat calls Update only with harness flags, and it returns at once without these).
namespace MrbCompat
{
    public static class DiagCinematics
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        static int state;  // 0 not looked at, 1 on, 2 off
        static bool trace;
        static readonly Dictionary<string, string> last = new Dictionary<string, string>();
        static readonly Dictionary<string, FieldInfo> fields = new Dictionary<string, FieldInfo>();
        static string scene;

        class Planned
        {
            public string Dialog;
            public float Delay, ActivatedAt = -1f;
            public bool Done;
        }

        static readonly List<Planned> planned = new List<Planned>();
        static int pressFrame = -1;

        static bool On()
        {
            if (state == 0)
            {
                trace = DiagFlags.Has("-mrb-cine-trace");
                string once = DiagFlags.Value("-mrb-skip-once");
                if (once != null)
                    foreach (string item in once.Split(','))
                    {
                        string[] parts = item.Split(':');
                        float delay = 0f;
                        if (parts.Length > 1) float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out delay);
                        planned.Add(new Planned { Dialog = parts[0], Delay = delay });
                    }
                state = trace || planned.Count > 0 ? 1 : 2;
            }
            return state == 1;
        }

        // GameManager.IsStartPressed, through DiagLevels.SkipPressed: the planned press's frame.
        public static bool SkipPressed()
        {
            return state == 1 && pressFrame == Time.frameCount;
        }

        internal static void Update()
        {
            if (!On()) return;
            try
            {
                string now = DiagHeartbeat.Scene;
                if (now != scene)
                {
                    scene = now;
                    last.Clear();
                    foreach (Planned p in planned) p.ActivatedAt = -1f;
                }
                Type dialogType = DiagGame.Type("CinematicDialog");
                if (dialogType == null) return;
                UnityEngine.Object[] dialogs = UnityEngine.Object.FindObjectsOfType(dialogType);
                foreach (Planned p in planned)
                {
                    if (p.Done) continue;
                    var dialog = dialogs.Cast<Component>().FirstOrDefault(d => d.name == p.Dialog);
                    if (dialog == null) continue;
                    if (p.ActivatedAt < 0f && (bool)Get(dialog, "activated")) p.ActivatedAt = Time.realtimeSinceStartup;
                    if (p.ActivatedAt >= 0f && Time.realtimeSinceStartup - p.ActivatedAt >= p.Delay)
                    {
                        p.Done = true;
                        pressFrame = Time.frameCount + 1;  // read in the next frame's Updates, as a pad's press
                        Debug.Log("MRB_CINE skip press for " + p.Dialog + " at f=" + pressFrame + " t=" + SceneTime() +
                                  " (" + DiagFlags.F(p.Delay, 2) + " s after it activated)");
                    }
                }
                if (!trace) return;
                foreach (Component d in dialogs)
                    Watch(d, d.name, "activated", "launching", "transition", "skip", "ended", "text_index", "sentence_ended", "objects_checked");
                Component player = Player1();
                if (player != null)
                    Watch(player, "Player1", "is_bot", "started", "waiting", "ended", "controls_activated", "boxes_activated", "grounded", "punched", "lock_next_input");
                Each("Train", t => Watch(t, "Train", "activated", "vibrating", "moving", "vibrating_end", "vibrating_rail"));
                foreach (string boss in new[] { "Boss1", "Boss2", "Boss3", "Boss4", "Boss5", "Boss6", "Boss7", "Boss8", "BossNekro" })
                    Each(boss, b => Watch(b, boss, "ai_behavior_type", "controls_activated", "stunned", "flattened", "cinematic_only"));
                Each("CameraFollowing", c => Watch(c, "Camera", "camera_locked", "forced_position", "travelling_duration"));
                Type cam = DiagGame.Type("CameraFollowing");
                if (cam != null) Note("Camera", "locked", Str(DiagGame.Static("CameraFollowing", "locked")));
                Note("GameManager", "boss_death", Str(DiagGame.Static("GameManager", "boss_death")));
                Note("GameManager", "scene_transition", Str(DiagGame.Static("GameManager", "scene_transition")));
                Type checkpoint = DiagGame.Type("CameraCheckpoint");
                if (checkpoint != null)
                    Note("Checkpoints", "left", string.Join(",", UnityEngine.Object.FindObjectsOfType(checkpoint).Select(c => c.name.Replace("CameraCheckpoint", "")).OrderBy(n => n).ToArray()));
            }
            catch (Exception exception)
            {
                Debug.LogWarning("MRB_CINE trace: " + exception.Message);
                state = 2;
            }
        }

        static Component Player1()
        {
            Type type = DiagGame.Type("Player");
            if (type == null) return null;
            // The game's player 1: Player.controller 1 (a co-op bot is another controller), else the lowest one.
            return UnityEngine.Object.FindObjectsOfType(type).Cast<Component>()
                .OrderBy(p => { object c = Get(p, "controller"); return c is int ? (int)c : int.MaxValue; })
                .FirstOrDefault();
        }

        static void Each(string type, Action<Component> watch)
        {
            Type t = DiagGame.Type(type);
            if (t == null) return;
            foreach (Component c in UnityEngine.Object.FindObjectsOfType(t))
                if (c.GetType() == t) watch(c);
        }

        static object Get(object target, string name)
        {
            Type type = target.GetType();
            string key = type.FullName + "." + name;
            FieldInfo field;
            if (!fields.TryGetValue(key, out field))
            {
                for (Type t = type; t != null && field == null; t = t.BaseType) field = t.GetField(name, All | BindingFlags.DeclaredOnly);
                fields[key] = field;
            }
            return field == null ? null : field.GetValue(target);
        }

        static void Watch(Component target, string label, params string[] names)
        {
            string id = label + "#" + target.GetInstanceID();
            foreach (string name in names) Note(id, name, Str(Get(target, name)));
        }

        static string Str(object value)
        {
            if (value == null) return "null";
            var o = value as UnityEngine.Object;
            if (o != null || (value is UnityEngine.Object)) return o == null ? "null" : o.name;
            if (value is float) return DiagFlags.F((float)value, 2);
            if (value is Vector2) return ((Vector2)value).ToString("F2");
            return value.ToString();
        }

        static string SceneTime()
        {
            object t = DiagGame.Static("GameManager", "scene_time");
            return t is float ? DiagFlags.F((float)t, 2) : "?";
        }

        static void Note(string id, string field, string value)
        {
            string key = id + "." + field, old;
            if (last.TryGetValue(key, out old) && old == value) return;
            last[key] = value;
            Debug.Log("MRB_CINE f=" + Time.frameCount + " t=" + SceneTime() + " " + id + " " + field + " " + (old ?? "-") + " -> " + value);
        }
    }
}
