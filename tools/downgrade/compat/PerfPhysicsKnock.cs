using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;

// -mrb-knock-test <s> (PerfPhysicsStep.cs): a measurement of knockback at the current fixed rate (docs/physics.md).
// Every s seconds of game time the next idle AI character on screen (grounded, alive, not punched, not a boss or
// player) is knocked away with the game's own Character.HurtHard (what its F10 debug key does), towards the middle
// of the screen, with one of two pushes in turn: (12, 12), a high throw, and (20, 8), a flat fast one (the largest
// horizontal ejection in the game's data). Each knock is followed until the character stands again:
//   MRB_KNOCK hz= force=x,y dx_land= dx_end= air= down= peak= fps=
// dx_land: ground distance to the first landing; dx_end: to where it stands again (after the bounce and slide);
// air: game seconds airborne; down: game seconds from the knock to standing (punched cleared); peak: the Body's
// highest point above its ground box. Reflection only; nothing runs without the flag.
namespace MrbCompat
{
    public class PerfPhysicsKnock : MonoBehaviour
    {
        public float Period = 4f;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly Vector2[] Pushes = { new Vector2(12f, 12f), new Vector2(20f, 8f) };

        Type character;
        FieldInfo punched, grounded, groundBox, life, charName;
        MethodInfo hurtHard;
        float next;
        int pushIndex, frames;
        float frameTime;
        Component[] all = new Component[0];
        float nextScan;

        class Knock
        {
            public Component Who;
            public Vector2 Force;
            public float Start, Landed = -1f, Peak;
            public Vector3 From;
            public float LandX;
            public bool WasAirborne;
        }

        readonly List<Knock> knocks = new List<Knock>();

        void Start()
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                character = assembly.GetType("Character");
                if (character != null) break;
            }
            if (character == null)
            {
                Debug.Log("MRB_KNOCK no Character type");
                enabled = false;
                return;
            }
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            punched = character.GetField("punched", any);
            grounded = character.GetField("grounded", any);
            groundBox = character.GetField("ground_box", any);
            life = character.GetField("current_life", any);
            charName = character.GetField("char_name", any);
            hurtHard = character.GetMethod("HurtHard", any, null, new[] { typeof(Vector2) }, null);
            next = Time.time + Period;
            Debug.Log("MRB_KNOCK every " + Period.ToString("F1", Inv) + " s, fixed step " + Time.fixedDeltaTime.ToString("F4", Inv));
        }

        void Update()
        {
            frames++;
            frameTime += Time.unscaledDeltaTime;
            if (Time.unscaledTime > nextScan)
            {
                nextScan = Time.unscaledTime + 1f;
                all = Array.ConvertAll(FindObjectsOfType(character), o => (Component)o);
            }
            Follow();
            if (Time.time < next || UnityEngine.SceneManagement.SceneManager.GetActiveScene().name.IndexOf("Level", StringComparison.Ordinal) < 0) return;
            next = Time.time + Period;
            Camera camera = Camera.main;
            if (camera == null) return;
            for (int k = 0; k < all.Length; k++)
            {
                Component c = all[(k + pushIndex * 7) % all.Length];
                if (c == null || !c.gameObject.activeInHierarchy || knocks.Exists(x => x.Who == c)) continue;
                int name = Convert.ToInt32(charName.GetValue(c));
                if (name < 4 || name == 5) continue;
                if (!(bool)grounded.GetValue(c) || (bool)punched.GetValue(c) || (float)life.GetValue(c) <= 0f) continue;
                var box = groundBox.GetValue(c) as GameObject;
                if (box == null) continue;
                Vector3 view = camera.WorldToViewportPoint(box.transform.position);
                if (view.x < 0.15f || view.x > 0.85f) continue;
                Vector2 push = Pushes[pushIndex++ % Pushes.Length];
                push.x *= view.x < 0.5f ? 1f : -1f;
                var knock = new Knock { Who = c, Force = push, Start = Time.time, From = box.transform.position };
                hurtHard.Invoke(c, new object[] { push });
                knocks.Add(knock);
                return;
            }
        }

        void Follow()
        {
            for (int i = knocks.Count - 1; i >= 0; i--)
            {
                Knock k = knocks[i];
                var box = k.Who != null ? groundBox.GetValue(k.Who) as GameObject : null;
                if (k.Who == null || box == null || Time.time - k.Start > 8f)
                {
                    knocks.RemoveAt(i);
                    continue;
                }
                float height = k.Who.transform.position.y - box.transform.position.y;
                if (height > k.Peak) k.Peak = height;
                bool onGround = (bool)grounded.GetValue(k.Who);
                if (!onGround) k.WasAirborne = true;
                if (k.WasAirborne && onGround && k.Landed < 0f)
                {
                    k.Landed = Time.time;
                    k.LandX = box.transform.position.x;
                }
                if (k.Landed >= 0f && !(bool)punched.GetValue(k.Who))
                {
                    float fps = frameTime > 0f ? frames / frameTime : 0f;
                    Debug.Log("MRB_KNOCK hz=" + (1f / Time.fixedDeltaTime).ToString("F0", Inv) + " force=" + k.Force.x.ToString("F0", Inv) + "," + k.Force.y.ToString("F0", Inv) +
                              " dx_land=" + Mathf.Abs(k.LandX - k.From.x).ToString("F2", Inv) + " dx_end=" + Mathf.Abs(box.transform.position.x - k.From.x).ToString("F2", Inv) +
                              " air=" + (k.Landed - k.Start).ToString("F3", Inv) + " down=" + (Time.time - k.Start).ToString("F2", Inv) +
                              " peak=" + k.Peak.ToString("F2", Inv) + " fps=" + fps.ToString("F0", Inv));
                    frames = 0;
                    frameTime = 0f;
                    knocks.RemoveAt(i);
                }
            }
        }
    }
}
