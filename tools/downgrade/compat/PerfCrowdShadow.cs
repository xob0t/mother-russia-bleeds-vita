using UnityEngine;

// -mrb-crowd-shadows <hide>:<show>|game (PerfCrowd.cs): an option: no character shadows in crowds
// (docs/perf.md, "Crowds, round 2": the shadows cost 2.4 fps in Level 5-5's crowd). While a level shows <hide> or more
// characters on screen (for 0.5 s), the characters' shadows are hidden; they come back once it shows <show> or fewer
// (for 2 s). Normal fights keep their shadows. Default game everywhere (the owner kept the shadows: +1.9 fps in 2-2, noisy, and
// +0.6 in 5-5 on the console, docs/perf.md); -mrb-crowd-shadows 8:5 turns it on.
// The rewriter (PerfCrowdPasses.cs, HookShadows) starts ShadowMaker.Animate and ShadowMaker.MrbSprite (the physics
// agent's sprite-only update for an idle character's skipped LateUpdate) with
//   if (PerfCrowdGate.Shadow && PerfCrowdShadow.Animate|Sprite(this, sprite_renderer, reflection_renderer,
//       (int)shadow_type, ref mrb_hide)) return;
// Only CHARACTER shadows without a reflection (Levels 8-1/8-2's mirror floors keep theirs) take part.
//   - Hiding: the shadow's sprite is set to null once (nothing to draw) and Animate returns at once while hidden: its
//     sprite, flip, position and rotation writes are skipped too. The game's Activate/Deactivate (renderer.enabled),
//     SetAlpha and ChangeReflection are left alone.
//   - Coming back: all at once, on one frame, without a fade (the shadow's colour is the game's own, which SetAlpha
//     changes for fading bodies). A shadow stays hidden until its next full Animate, which sets its sprite, flip,
//     position and rotation from the character's state of that frame; MrbSprite (sprite only) doesn't bring it back,
//     so a character that moved while its shadow was hidden never shows it in the old place. An idle character whose
//     LateUpdate runs one frame in 4 gets its shadow back up to 3 frames after the others.
//   - Counting: Character.LateUpdate starts with PerfCrowdShadow.CountCharacter(this, current_life): each living
//     character (alive, its Body inside the main camera's view with a 1-unit margin) counts once a frame, the bodies on
//     the floor don't; the decision uses the previous frame's count.
namespace MrbCompat
{
    public static class PerfCrowdShadow
    {
        const int Character = 1;  // ShadowMaker.ShadowType.CHARACTER
        static int hideAt, showAt;
        static bool hiding;
        static int countFrame = -1, count, lastCount;
        static float above, below, last;
        static Rect view;
        public static int Hidden, Switches;
        public static float HiddenTime;

        public static void Configure(int hide, int show)
        {
            hideAt = hide > 0 ? hide : 0;
            showAt = show >= 0 && show < hide ? show : hide - 1;
            if (hideAt > 0) PerfCrowdGate.Shadow = true;  // once on, the hooks run until every hidden shadow is back
            if (hideAt <= 0 && hiding) Switch(false, "off");
        }

        public static string Text()
        {
            return hideAt > 0 ? hideAt + ":" + showAt : "game";
        }

        static void Switch(bool hide, string why)
        {
            hiding = hide;
            Switches++;
            Debug.Log("MRB_CROWD shadows " + (hide ? "hidden" : "back") + " (" + why + ", " + lastCount + " characters on screen)");
        }

        // Once a frame, at the first counted shadow: the previous frame's count, the view of this one.
        static void NewFrame(int frame)
        {
            lastCount = count;
            count = 0;
            countFrame = frame;
            float now = Time.unscaledTime, dt = Mathf.Min(0.1f, now - last);
            last = now;
            if (hiding) HiddenTime += dt;
            if (hideAt > 0)
            {
                above = lastCount >= hideAt ? above + dt : 0f;
                below = lastCount <= showAt ? below + dt : 0f;
                if (!hiding && above >= 0.5f) Switch(true, ">= " + hideAt);
                else if (hiding && below >= 2f) Switch(false, "<= " + showAt);
            }
            Camera main = PerfCache.MainCamera();
            if (main != null && main.orthographic)
            {
                Vector3 c = main.transform.position;
                float h = main.orthographicSize + 1f, w = main.orthographicSize * main.aspect + 1f;
                view = new Rect(c.x - w, c.y - h, 2f * w, 2f * h);
            }
            else view = new Rect(float.NegativeInfinity, float.NegativeInfinity, float.PositiveInfinity, float.PositiveInfinity);
        }

        // Character.LateUpdate's start (PerfCrowdPasses.cs HookShadows): a living character whose position is in view.
        public static void CountCharacter(Component character, float life)
        {
            if (hideAt <= 0) return;
            int frame = Time.frameCount;
            if (frame != countFrame) NewFrame(frame);
            if (life <= 0f) return;
            Vector3 p = character.transform.position;
            if (p.x >= view.xMin && p.x <= view.xMax && p.y >= view.yMin && p.y <= view.yMax) count++;
        }

        // Each level start (and checkpoint restart): shown, counting afresh.
        public static void LevelStarted()
        {
            if (hiding) Switch(false, "level start");
            above = below = 0f;
        }

        // ShadowMaker.Animate: true skips it (hidden).
        public static bool Animate(Component self, SpriteRenderer renderer, SpriteRenderer reflection, int type, ref int hidden, ref object cache)
        {
            if (type != Character || reflection != null || renderer == null) return false;
            if (hiding && hideAt > 0)
            {
                if (hidden == 0)
                {
                    renderer.sprite = null;
                    hidden = 1;
                    Hidden++;
                }
                cache = null;
                return true;
            }
            if (hidden != 0) cache = null;
            hidden = 0;  // the game's Animate runs now and sets everything
            return false;
        }

        // ShadowMaker.MrbSprite: true skips it (hidden, or hidden and not yet given its full Animate back).
        public static bool Sprite(Component self, SpriteRenderer renderer, SpriteRenderer reflection, int type, ref int hidden)
        {
            if (type != Character || reflection != null || renderer == null) return false;
            if (hiding && hideAt > 0)
            {
                if (hidden == 0)
                {
                    renderer.sprite = null;
                    hidden = 1;
                    Hidden++;
                }
                return true;
            }
            return hidden != 0;
        }

        sealed class ShadowCache
        {
            public Sprite Sprite;
            public SpriteRenderer Reflection;
            public int Epoch, Type, DirX;
            public float Dist, RotX, RotY, RotZ, RotW, ScaleX, ScaleY;
        }

        static int xfEpoch = 1;

        // Invalidates all ShadowMaker FastAnimate caches when -mrb-xf-same is toggled live so transforms
        // modified while Xf was off are never skipped on re-enable.
        public static void XfToggled()
        {
            xfEpoch++;
        }

        // Fast-path for ShadowMaker.Animate (gated by PerfCrowdGate.Xf): skips flipX, Math.Round, Euler x2,
        // localPosition/localRotation/localScale writes when transform inputs are unchanged (99% of grounded frames).
        public static bool FastAnimate(SpriteRenderer renderer, SpriteRenderer reflection, int type, Sprite sprite,
            float distance, int dirX, Quaternion rotation, Vector3 parentScale, ref object cache)
        {
            if (type == 0 || renderer == null) return true;
            ShadowCache c = cache as ShadowCache;
            if (c != null && c.Epoch == xfEpoch && ReferenceEquals(c.Reflection, reflection) && c.Type == type &&
                c.Dist == distance && c.DirX == dirX &&
                c.RotX == rotation.x && c.RotY == rotation.y && c.RotZ == rotation.z && c.RotW == rotation.w &&
                (type != 2 || (c.ScaleX == parentScale.x && c.ScaleY == parentScale.y)))
            {
                if (!ReferenceEquals(c.Sprite, sprite))
                {
                    c.Sprite = sprite;
                    renderer.sprite = sprite;
                    if (reflection != null) reflection.sprite = sprite;
                }
                return true;
            }
            if (c == null) cache = c = new ShadowCache();
            c.Epoch = xfEpoch;
            c.Sprite = sprite;
            c.Reflection = reflection;
            c.Type = type;
            c.Dist = distance;
            c.DirX = dirX;
            c.RotX = rotation.x;
            c.RotY = rotation.y;
            c.RotZ = rotation.z;
            c.RotW = rotation.w;
            c.ScaleX = parentScale.x;
            c.ScaleY = parentScale.y;
            return false;
        }

        // Syncs ShadowMaker.MrbSprite with FastAnimate's cache and avoids redundant native sprite reads/writes.
        public static void SetSprite(SpriteRenderer renderer, SpriteRenderer reflection, Sprite sprite, ref object cache)
        {
            ShadowCache c = cache as ShadowCache;
            if (PerfCrowdGate.Xf && c != null && c.Epoch == xfEpoch && ReferenceEquals(c.Reflection, reflection))
            {
                if (ReferenceEquals(c.Sprite, sprite)) return;
                c.Sprite = sprite;
                if (renderer != null) renderer.sprite = sprite;
                if (reflection != null) reflection.sprite = sprite;
                return;
            }
            if (c != null && c.Epoch == xfEpoch) c.Sprite = sprite;
            if (renderer != null) PerfCrowdXf.SetSprite(renderer, sprite);
            if (reflection != null) PerfCrowdXf.SetSprite(reflection, sprite);
        }
    }
}
