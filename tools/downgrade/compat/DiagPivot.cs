using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

// -mrb-pivot-test (docs/diag.md): the same pictures on the PC copy and on the PS Vita of sprites whose pivot the
// export lost (tools/pipeline/game_sprites.py) and of 1x art the texture rule used to halve: a held weapon, a
// breaking door, a rat. With -mrb-level or -mrb-sweep and without -mrb-autoplay, once each level has played 4 s
// (GameManager.scene_time), with the player standing still:
//   1. Player 1 takes the free weapon nearest to it that has a held sprite (Character.ForceTakeWeapon, then
//      Weapon.SetOwner: what a pick-up ends with); shot pivot-1-held. The player then faces right (-mrb-pivot-left:
//      left) and the shot is taken again 1 s later (pivot-2-held).
//   2. The camera rig (CameraFollowing, disabled for the rest of the level) moves along x to the level's breakable
//      glass: the Destructible with broken sprites, else one with sprites under it. 1 s later it takes half its life,
//      its own waits (enemies, syringe, cinematics) cleared first; shot pivot-3-door, of that frame (both shot
//      methods picture the end of the frame, after the hit: the first broken sprite). 1 s later the rest of its life,
//      shot pivot-4-hit of that frame (it breaks); pivot-5-broken 1.5 s later.
//   3. The rig moves to the nearest "MovableRat"; shot pivot-6-rat.
// Each step logs MRB_PIVOT lines: what it found, the cameras, and each sprite's screen rectangle. Reflection only,
// and only with the flag.
namespace MrbCompat
{
    public static class DiagPivot
    {
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static int on = -1, step;
        static float next;
        static string scene;
        static Behaviour follow;

        static bool On
        {
            get
            {
                if (on < 0) on = DiagFlags.Has("-mrb-pivot-test") ? 1 : 0;
                return on == 1;
            }
        }

        // Each frame (DiagHeartbeat).
        internal static void Update()
        {
            if (!On) return;
            try
            {
                string now = DiagHeartbeat.Scene;
                if (now != scene)
                {
                    scene = now;
                    step = 0;
                    follow = null;
                }
                if (step < 0 || scene == "Menu" || scene == "Loading" || DiagLevels.Loading) return;
                object time = DiagGame.Static("GameManager", "scene_time");
                if (time == null || (float)time < 4f) return;
                float t = Time.realtimeSinceStartup;
                if (step > 0 && t < next) return;
                Step(t);
            }
            catch (Exception exception)
            {
                step = -1;
                Debug.Log("MRB_PIVOT failed, off: " + exception);
            }
        }

        static void Step(float t)
        {
            string name = DiagHeartbeat.Name(scene);
            switch (step)
            {
                case 0:
                {
                    Component player = Players().FirstOrDefault();
                    if (player == null) return;
                    Component weapon = Objects("Weapon").Where(w => (bool)DiagGame.Call(w, "IsFree", player) && Get(w, "taken_sprite") != null)
                        .OrderBy(w => Vector2.Distance(w.transform.position, player.transform.position)).FirstOrDefault();
                    if (weapon == null)
                    {
                        Debug.Log("MRB_PIVOT no free weapon in " + name + ": " + string.Join(", ", Objects("Weapon").Select(w => w.name + (Get(w, "taken_sprite") != null ? "" : " (no taken sprite)") +
                                  ((bool)DiagGame.Call(w, "IsFree", player) ? "" : " (not free)")).ToArray()));
                    }
                    else
                    {
                        DiagGame.Call(player, "ForceTakeWeapon", weapon);
                        DiagGame.Call(weapon, "SetOwner", player, true);
                        Debug.Log("MRB_PIVOT " + player.name + " takes " + weapon.name + " (" + Get(weapon, "type") + ") from " +
                                  Vector2.Distance(weapon.transform.position, player.transform.position).ToString("F1") + " away");
                    }
                    Wait(t, 1.5f);
                    break;
                }
                case 1:
                    DiagShots.Take("pivot-1-held-" + name);
                    Face(DiagFlags.Has("-mrb-pivot-left") ? -1 : 1);
                    Wait(t, 1f);
                    break;
                case 2:
                    DiagShots.Take("pivot-2-held-" + name);
                    Wait(t, 0.5f);
                    break;
                case 3:
                {
                    // the level's breakable glass: a Destructible that changes sprite as it breaks, else any with sprites under it
                    Component door = Objects("Destructible").OrderBy(d => Count(Get(d, "broken_sprites")) > 0 ? 0 : 1)
                        .ThenBy(d => d.GetComponentsInChildren<SpriteRenderer>(true).Length > 1 ? 0 : 1)
                        .ThenBy(d => Mathf.Abs(d.transform.position.x - Camera.main.transform.position.x)).FirstOrDefault();
                    target = door;
                    if (door == null)
                    {
                        Debug.Log("MRB_PIVOT no destructible in " + name);
                        step = 6;
                        Wait(t, 0f);  // to the rat
                        return;
                    }
                    Look(door.transform.position.x);
                    Debug.Log("MRB_PIVOT door " + Path(door.transform) + " at " + door.transform.position + ", " + Count(Get(door, "broken_sprites")) + " broken sprites");
                    Wait(t, 1f);
                    break;
                }
                case 4:
                    Where(target);
                    DiagShots.Take("pivot-3-door-" + name);
                    Hit(target, Mathf.Max(0.5f, (float)Get(target, "current_life") * 0.5f));
                    Wait(t, 1f);
                    break;
                case 5:
                    Where(target);
                    DiagShots.Take("pivot-4-hit-" + name);
                    Hit(target, 1000f);
                    Wait(t, 1.5f);
                    break;
                case 6:
                    Where(target);
                    DiagShots.Take("pivot-5-broken-" + name);
                    Wait(t, 0.5f);
                    break;
                case 7:
                {
                    GameObject rat = UnityEngine.Object.FindObjectsOfType<Transform>().Where(x => x.name == "MovableRat").Select(x => x.gameObject)
                        .OrderBy(x => Mathf.Abs(x.transform.position.x - Camera.main.transform.position.x)).FirstOrDefault();
                    if (rat == null)
                    {
                        Debug.Log("MRB_PIVOT no rat in " + name);
                        Finish();
                        return;
                    }
                    Look(rat.transform.position.x);
                    Debug.Log("MRB_PIVOT rat " + Path(rat.transform) + " at " + rat.transform.position);
                    target = rat.transform;
                    Wait(t, 1f);
                    break;
                }
                case 8:
                    Where(target);
                    DiagShots.Take("pivot-6-rat-" + name);
                    Finish();
                    break;
            }
        }

        static Component target;

        static void Wait(float t, float seconds)
        {
            next = t + seconds;
            step++;
        }

        static void Finish()
        {
            step = -1;
            Debug.Log("MRB_PIVOT done in " + DiagHeartbeat.Name(scene));
        }

        static IEnumerable<Component> Players()
        {
            return Objects("Player").Where(p => (bool)((Behaviour)p).isActiveAndEnabled);
        }

        static IEnumerable<Component> Objects(string type)
        {
            Type t = DiagGame.Type(type);
            if (t == null) throw new TypeLoadException(type);
            return UnityEngine.Object.FindObjectsOfType(t).Cast<Component>();
        }

        // The character's facing, as the game turns it (dir_x; LateUpdate applies it to the scale).
        static void Face(int dir)
        {
            foreach (Component player in Players().Take(1))
            {
                Set(player, "dir_x", dir);
                Debug.Log("MRB_PIVOT " + player.name + " faces " + (dir > 0 ? "right" : "left"));
            }
        }

        // The camera rig along x, so the main camera is centred on x; the rig's own script stops following.
        static void Look(float x)
        {
            if (follow == null)
            {
                follow = DiagGame.Static("GameManager", "camera_following") as Behaviour;
                if (follow != null) follow.enabled = false;
            }
            Transform rig = follow != null ? follow.transform : Camera.main.transform;
            float from = Camera.main.transform.position.x;
            rig.position += new Vector3(x - from, 0f, 0f);
            foreach (Camera c in Camera.allCameras)
                Debug.Log("MRB_PIVOT   camera " + Path(c.transform) + " at " + c.transform.position + " depth " + c.depth + " mask " + c.cullingMask + (c.targetTexture != null ? " to texture" : "") + (c == Camera.main ? " main" : ""));
            Debug.Log("MRB_PIVOT camera x " + from.ToString("F2") + " -> " + Camera.main.transform.position.x.ToString("F2") + " (rig " + rig.name + ")");
        }

        static int Count(object array)
        {
            var list = array as System.Collections.ICollection;
            return list == null ? 0 : list.Count;
        }

        // The damage a hit gives, its own waits (enemies, syringe, cinematics) cleared first.
        static void Hit(Component door, float damage)
        {
            Set(door, "wait_enemy_death", false);
            Set(door, "wait_player_syringe", false);
            Set(door, "wait_players_alive", false);
            Set(door, "damaged_by_weapon_only", false);
            Set(door, "cinematic_if_object_activated", null);
            Set(door, "shake", 0f);
            object life = Get(door, "current_life");
            DiagGame.Call(door, "TakeDamage", damage, true, false);
            Debug.Log("MRB_PIVOT hit " + Path(door.transform) + " (life " + life + " -> " + Get(door, "current_life") + ")");
        }

        // Each sprite under the object, with its sprite and its screen rectangle (pixels from the bottom-left).
        static void Where(Component root)
        {
            if (root == null) return;
            foreach (SpriteRenderer r in root.GetComponentsInChildren<SpriteRenderer>(true))
            {
                Bounds b = r.bounds;
                Vector3 lo = Camera.main.WorldToScreenPoint(b.min), hi = Camera.main.WorldToScreenPoint(b.max);
                Debug.Log("MRB_PIVOT   " + Path(r.transform) + " " + (r.gameObject.activeInHierarchy && r.enabled ? "shown" : "hidden") + " sprite " +
                          (r.sprite != null ? r.sprite.name : "none") + " screen x " + lo.x.ToString("F0") + "-" + hi.x.ToString("F0") + " y " +
                          lo.y.ToString("F0") + "-" + hi.y.ToString("F0"));
            }
        }

        static string Path(Transform t)
        {
            return t.parent == null ? t.name : Path(t.parent) + "/" + t.name;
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
