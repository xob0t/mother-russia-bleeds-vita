using System;
using System.Collections.Generic;
using UnityEngine;

// Colliders that ride on the camera (docs/perf.md). CameraFollowing moves the camera rig in each FixedUpdate, and in
// Level 4-3 the rig carries a foreground (Striker1 and Striker2 with PolygonCollider2D, 60 sprites, six lights). A
// collider without a Rigidbody2D is static to Box2D, and moving a static collider rebuilds its shape and its place
// in the broad phase every step: CameraFollowing.FixedUpdate took 6.7-19.6 ms of a frame there on the console.
//   -mrb-rig-colliders kinematic|game
//        kinematic (the PS Vita's default): when a scene's main camera appears, each 2D collider under the camera's
//        root that has no Rigidbody2D of its own or above it gets a kinematic Rigidbody2D, which Box2D moves cheaply.
//        Kinematic and static colliders meet dynamic bodies (the characters) the same way; nothing else changes.
//   -mrb-rig-log    with either value: log each trigger entry on those colliders (MRB_RIG_HIT), to check that what
//                   they do (Level 4-3's StrikerDecor girders hitting the characters) still happens
// MRB_RIG lines list what was given a body.
namespace MrbCompat
{
    public class PerfPhysics : MonoBehaviour
    {
        Camera seen;
        float next;
        static bool kinematic, log;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            kinematic = (Platform.Value("-mrb-rig-colliders") ?? (Platform.Vita ? "kinematic" : "game")) == "kinematic";
            log = Array.IndexOf(Platform.Args, "-mrb-rig-log") >= 0;
            if (!kinematic && !log) return;
            var host = new GameObject("MrbPerfPhysics");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            host.AddComponent<PerfPhysics>();
        }

        static readonly int costUpdate = PerfCost.Id("PerfPhysics.Update");

        void Update()
        {
            long costStart = PerfCost.Start();
            try { UpdateTimed(); }
            finally { PerfCost.Stop(costUpdate, costStart); }
        }

        void UpdateTimed()
        {
            if (Time.unscaledTime < next) return;
            next = Time.unscaledTime + 0.5f;
            Camera camera = Camera.main;
            if (camera == null || camera == seen) return;
            seen = camera;
            Transform root = camera.transform.root;
            var given = new List<string>();
            foreach (Collider2D collider in root.GetComponentsInChildren<Collider2D>(true))
            {
                if (collider.GetComponentInParent<Rigidbody2D>() != null) continue;
                if (log && collider.isTrigger && collider.GetComponent<PerfRigHits>() == null) collider.gameObject.AddComponent<PerfRigHits>();
                if (!kinematic) continue;
                Rigidbody2D body = collider.gameObject.AddComponent<Rigidbody2D>();
                body.isKinematic = true;
                given.Add(collider.name + "(" + collider.GetType().Name + ")");
            }
            if (given.Count > 0)
                Debug.Log("MRB_RIG kinematic bodies under " + root.name + ": " + string.Join(", ", given.ToArray()));
        }
    }

    public class PerfRigHits : MonoBehaviour
    {
        void OnTriggerEnter2D(Collider2D other)
        {
            Debug.Log("MRB_RIG_HIT " + name + " <- " + (other.transform.parent != null ? other.transform.parent.name + "/" : "") + other.name +
                      " t=" + DiagFlags.F(Time.realtimeSinceStartup, 1));
        }
    }
}
