using UnityEngine;

// -mrb-xf-same on|game (PerfCrowd.cs). The characters' and weapons' code writes their transforms in every step and
// frame whether or not the value changes: Character.UpdateBoxes puts the Body over its ground box, LateUpdate snaps
// both to the pixel grid while the Idle state plays, ShadowMaker.Animate sets the shadow's position and rotation,
// Weapon.UpdateBoxes the same for each weapon. A write moves the object in the engine whatever the value: the
// transform hierarchy is marked changed, and an object with a Rigidbody2D is teleported in Box2D (its fixtures'
// broad-phase entries moved). The rewriter (PerfCrowdPasses.cs, HookSameTransformWrites) sends those writes
// (Transform.position, localPosition, rotation, localRotation, localScale set in Character and the types derived
// from it, Weapon, ShadowMaker and Corpse) here: a value equal in every component to the one the transform has is
// not written again. Equal means equal floats (not Vector3 ==, which is approximate), so the transform ends where
// the game's write would leave it. SpriteRenderer.sprite set to the sprite it shows is skipped the same way (the shadows
// take their character's sprite every frame; AnimatedSprite sets its frame's sprite every frame).
namespace MrbCompat
{
    public static class PerfCrowdXf
    {
        public static int Written, Skipped;

        public static void SetPosition(Transform t, Vector3 v)
        {
            if (PerfCrowdGate.Xf)
            {
                Vector3 p = t.position;
                if (p.x == v.x && p.y == v.y && p.z == v.z) { Skipped++; return; }
                Written++;
            }
            t.position = v;
        }

        public static void SetLocalPosition(Transform t, Vector3 v)
        {
            if (PerfCrowdGate.Xf)
            {
                Vector3 p = t.localPosition;
                if (p.x == v.x && p.y == v.y && p.z == v.z) { Skipped++; return; }
                Written++;
            }
            t.localPosition = v;
        }

        public static void SetLocalScale(Transform t, Vector3 v)
        {
            if (PerfCrowdGate.Xf)
            {
                Vector3 p = t.localScale;
                if (p.x == v.x && p.y == v.y && p.z == v.z) { Skipped++; return; }
                Written++;
            }
            t.localScale = v;
        }

        // SpriteRenderer.sprite: the same sprite object (Unity keeps one managed object per native one).
        public static void SetSprite(SpriteRenderer r, Sprite s)
        {
            if (PerfCrowdGate.Xf)
            {
                if ((object)r.sprite == (object)s) { Skipped++; return; }
                Written++;
            }
            r.sprite = s;
        }

        public static void SetRotation(Transform t, Quaternion q)
        {
            if (PerfCrowdGate.Xf)
            {
                Quaternion r = t.rotation;
                if (r.x == q.x && r.y == q.y && r.z == q.z && r.w == q.w) { Skipped++; return; }
                Written++;
            }
            t.rotation = q;
        }

        public static void SetLocalRotation(Transform t, Quaternion q)
        {
            if (PerfCrowdGate.Xf)
            {
                Quaternion r = t.localRotation;
                if (r.x == q.x && r.y == q.y && r.z == q.z && r.w == q.w) { Skipped++; return; }
                Written++;
            }
            t.localRotation = q;
        }

        // Skip zero-velocity writes on an already-sleeping Rigidbody2D so Move(0, 0) never wakes sleeping spectators/weapons.
        public static void SetVelocity(Rigidbody2D rb, Vector2 v)
        {
            if (PerfCrowdGate.Xf && v.x == 0f && v.y == 0f && rb.IsSleeping())
            {
                Skipped++;
                return;
            }
            if (PerfCrowdGate.Xf) Written++;
            rb.velocity = v;
        }

        public static void SetSortingOrder(Renderer r, int order)
        {
            if (PerfCrowdGate.Xf)
            {
                if (r.sortingOrder == order) { Skipped++; return; }
                Written++;
            }
            r.sortingOrder = order;
        }

        public static void SetFlipX(SpriteRenderer r, bool flip)
        {
            if (PerfCrowdGate.Xf)
            {
                if (r.flipX == flip) { Skipped++; return; }
                Written++;
            }
            r.flipX = flip;
        }

        public static void SetCanvasSortingOrder(Canvas c, int order)
        {
            if (PerfCrowdGate.Xf)
            {
                if (c.sortingOrder == order) { Skipped++; return; }
                Written++;
            }
            c.sortingOrder = order;
        }
    }
}
