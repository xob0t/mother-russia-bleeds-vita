using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using UnityEngine;

// The game's per-character work in each fixed step (docs/physics.md; flags in PerfPhysicsStep.cs). The rewriter's
// PerfPhysicsPasses.cs adds to the game's Character:
//   - a field int mrb_idle and a method bool MrbQuiet(): a non-player, non-boss character standing still on the
//     ground with nothing in progress (not hit, thrown, grabbed, sliding, dashing, frozen, dying; no pending
//     ground move; its ground box not walking, or walking but not moved by the last step (blocked); no boss
//     suction or force field). For such a character
//     Character.FixedUpdate only rewrites the transforms with the values they already have and runs its two
//     "security" linecasts (which snap a character that ended up inside a wall back out);
//   - at Character.FixedUpdate's start:
//       if (PerfPhysicsGate.Idle && PerfPhysicsCrowd.SkipStep(MrbQuiet(), ref mrb_idle, ref mrb_rest, ground_box_rigidbody2D)) return;
//     so an idle character runs its FixedUpdate one step in n (each on a step of its own, staggered), and every
//     step again from the step it stops being idle;
//   - a field int mrb_rest: with -mrb-idle-sleep on, an idle character's ground box (the game makes every one
//     NeverSleep) may sleep, so Box2D stops stepping it and its Body once both rest; the first step it isn't
//     idle it is NeverSleep again (which wakes it). The hook passes ref mrb_rest and ground_box_rigidbody2D too;
//   - Character.FixedUpdate's transform.FindChild(name) calls (the hit effect "Impact1"/"Impact2", looked up by
//     name twice a step for every character) go to PerfPhysicsCrowd.FindChild;
//   - with -mrb-fixed-profile, Begin(id)/End(id) around the calls of Character.FixedUpdate's body.
// The same idle set, per frame:
//   - Character.MrbLateQuiet(): MrbQuiet and nothing LateUpdate shows would change (PerfPhysicsPasses.cs). At
//     Character.LateUpdate's start: if (PerfPhysicsGate.Late && PerfPhysicsCrowd.SkipLate(MrbLateQuiet(),
//     ref mrb_late, ref mrb_anim, ref mrb_anim_dt, anim, controls_activated)) { shadow_maker.MrbSprite(sprite_renderer.sprite); return; }
//     -mrb-late-idle n: LateUpdate runs one frame in n (staggered); in the others the shadow (and Level 8-1/8-2's
//     reflection) gets the Body's current sprite (ShadowMaker.MrbSprite, added by the rewriter), which is all that
//     changes while the character stands.
//     -mrb-anim-idle n: its Animator is paused and stepped one frame in n with the frames' time
//     (Animator.Update), and enabled again, caught up to the frame, the first frame the character isn't idle.
//   - Enemy.MrbCampIdle(): MrbLateQuiet and a CAMP spectator. At Enemy.Update's start: if (PerfPhysicsGate.Update
//     && PerfPhysicsCrowd.SkipUpdate(MrbCampIdle(), ref mrb_upd, ref mrb_upd_dt, ref GameManager.delta)) return;
//     and UpdateDone(ref GameManager.delta) at each return. -mrb-update-idle n: Update runs one frame in n, with
//     the skipped frames' time added to GameManager.delta for that call, so timers and AI cooldowns keep time.
namespace MrbCompat
{
    public static class PerfPhysicsCrowd
    {
        static int idleEvery, stagger;
        static bool cacheOn, sleepOn, sleepEver;

        public static int IdleEvery { get { return idleEvery; } }
        public static bool CacheOn { get { return cacheOn; } }
        public static bool SleepOn { get { return sleepOn; } }

        public static void Configure(int idle, bool cache, bool sleep)
        {
            idleEvery = idle > 1 ? idle : 0;
            cacheOn = cache;
            sleepOn = sleep;
            sleepEver |= sleep;
            // Once sleep has been on, the hook keeps running so each ground box it let sleep gets NeverSleep back.
            PerfPhysicsGate.Idle = idleEvery > 1 || PerfPhysicsGate.Profile || sleepEver;
            if (!cache) children.Clear();
        }

        // mrb_idle counts down: 0 is "not idle", 1..n the steps left to the next full one.
        // mrb_rest bit layout:
        //   bits 0..3: consecutive quiet step streak (0 = awake, 1..2 = settling, 3 = sleeping ground & body in Box2D)
        //   bit 4 (16): ground was NeverSleep
        //   bit 5 (32): body was NeverSleep
        public static bool SkipStep(bool quiet, ref int counter, ref int rest, Rigidbody2D ground, Rigidbody2D body, ref Vector2 firstPos)
        {
            charSteps++;
            int streak = rest & 15;
            if (streak > 0)
            {
                restingSteps++;
                if (!quiet || !sleepOn)
                {
                    if ((rest & 16) != 0 && ground != null) ground.sleepMode = RigidbodySleepMode2D.NeverSleep;
                    else if (ground != null && ground.IsSleeping()) ground.WakeUp();
                    if ((rest & 32) != 0 && body != null) body.sleepMode = RigidbodySleepMode2D.NeverSleep;
                    else if (body != null && body.IsSleeping()) body.WakeUp();
                    rest = 0;
                    counter = 0;
                    return false;
                }
                if (streak >= 3)
                {
                    bool gSleep = ground == null || ground.IsSleeping();
                    bool bSleep = body == null || body.IsSleeping();
                    if (gSleep && bSleep)
                    {
                        asleepSteps++;
                        quietSteps++;
                        skippedSteps++;
                        return true;
                    }
                    // External collision or AI Move() woke a body: re-enter settling so physics resolves cleanly.
                    rest = (rest & ~15) | 1;
                }
                else
                {
                    bool blocked = ground != null && (ground.velocity.x != 0f || ground.velocity.y != 0f);
                    // Standing still (velocity == 0): sleep on step 2. Blocked pushing into a wall/crowd: wait until step 3,
                    // then settle first_pos (only read by CAMP spectators) so it stops re-waking the Box2D island.
                    if (!blocked || streak >= 2)
                    {
                        rest = (rest & ~15) | 3;
                        if (ground != null)
                        {
                            if (blocked && (firstPos.x != 0f || firstPos.y != 0f))
                                firstPos = ground.position;
                            ground.velocity = Vector2.zero;
                            ground.Sleep();
                        }
                        if (body != null)
                        {
                            body.velocity = Vector2.zero;
                            body.Sleep();
                        }
                        asleepSteps++;
                        quietSteps++;
                        skippedSteps++;
                        return true;
                    }
                    rest = (rest & ~15) | (streak + 1);
                }
            }
            else if (quiet && sleepOn && ground != null)
            {
                int flags = 1;
                if (ground.sleepMode == RigidbodySleepMode2D.NeverSleep)
                {
                    ground.sleepMode = RigidbodySleepMode2D.StartAwake;
                    flags |= 16;
                }
                if (body != null && body.sleepMode == RigidbodySleepMode2D.NeverSleep)
                {
                    body.sleepMode = RigidbodySleepMode2D.StartAwake;
                    flags |= 32;
                }
                rest = flags;
            }
            if (!quiet)
            {
                counter = 0;
                return false;
            }
            quietSteps++;
            int n = idleEvery;
            if (n <= 1)
            {
                counter = 0;
                return false;
            }
            if (counter <= 0 || counter > n) counter = 1 + stagger++ % n;
            if (--counter == 0)
            {
                counter = n;
                return false;
            }
            skippedSteps++;
            return true;
        }

        // The per-frame gates.
        static int lateEvery, animEvery, updateEvery, crowdAiEvery, crowdLateEvery, frameStagger;
        static bool animEver, updateEver;
        static int enemyFrame = -1, enemyCountThisFrame, prevEnemyCount;

        public static int LateEvery { get { return lateEvery; } }
        public static int AnimEvery { get { return animEvery; } }
        public static int UpdateEvery { get { return updateEvery; } }
        public static int CrowdAiEvery { get { return crowdAiEvery; } }
        public static int CrowdLateEvery { get { return crowdLateEvery; } }

        public static void ConfigureFrame(int late, int anim, int update, int crowdAi = 0, int crowdLate = 0)
        {
            lateEvery = late > 1 ? late : 0;
            animEvery = anim > 1 ? anim : 0;
            updateEvery = update > 1 ? update : 0;
            crowdAiEvery = crowdAi > 1 ? crowdAi : 0;
            crowdLateEvery = crowdLate > 1 ? crowdLate : 0;
            animEver |= animEvery > 1;
            updateEver |= updateEvery > 1 || crowdAiEvery > 1;
            // Once on, the hooks keep running so paused Animators and owed time are given back.
            PerfPhysicsGate.Late = lateEvery > 1 || crowdLateEvery > 1 || animEver || batchEver;
            PerfPhysicsGate.Update = updateEver;
        }

        // mrb_late counts down to the next full LateUpdate (0: not idle); mrb_anim to the next Animator step (0: the
        // game's, enabled; > 0 paused by us), mrb_anim_dt the time it owes.
        public static bool SkipLate(bool quiet, bool crowdLate, bool visible, ref int late, ref int animState, ref float animTime, Animator anim, bool controls)
        {
            lateCalls++;
            if (batchEvery > 1 || animState < 0 || (animState > 0 && animEvery <= 1)) return BatchLate(quiet, controls, ref late, ref animState, ref animTime, anim);
            if (quiet && animEvery > 1 && anim != null)
            {
                if (animState <= 0)
                {
                    // This frame's Animator step has run: pause it from the next frame (unless the game paused it).
                    if (anim.enabled)
                    {
                        anim.keepAnimatorControllerStateOnDisable = true;
                        anim.enabled = false;
                        animState = 1 + frameStagger++ % animEvery;
                        animTime = 0f;
                    }
                }
                else
                {
                    animTime += Time.deltaTime;
                    if (--animState <= 0)
                    {
                        anim.Update(animTime);
                        animTime = 0f;
                        animState = animEvery;
                    }
                    else
                        animSkipped++;
                }
            }
            else if (animState > 0)
            {
                // Idle no more (or the flag went off): enabled again, caught up to this frame, before LateUpdate
                // sets its parameters as the game does.
                if (anim != null)
                {
                    anim.enabled = true;
                    anim.Update(animTime + Time.deltaTime);
                }
                animState = 0;
                animTime = 0f;
            }
            int rate = quiet && lateEvery > 1 ? lateEvery :
                       (crowdLate && crowdLateEvery > 1 ? (!visible ? 4 : (prevEnemyCount >= 8 ? crowdLateEvery : 0)) : 0);
            if (rate <= 1)
            {
                late = 0;
                return false;
            }
            lateQuiet++;
            if (late <= 0 || late > rate) late = 1 + frameStagger++ % rate;
            if (--late == 0)
            {
                late = rate;
                return false;
            }
            lateSkipped++;
            PerfCrowdAnim.KeepAlive(anim);
            return true;
        }

        // -mrb-anim-batch <n>|game (PerfCrowd.cs): an idle character's Animator runs in the engine's own batched update one
        // frame in n, and is disabled in the others. Its speed for that frame is raised so the frame advances it by the
        // time of the frames it missed: the frames before it give their time (Time.deltaTime, the game's time) and the
        // frame itself is estimated as the last one, so a frame shorter or longer than that one advances it a little less
        // or more. Unlike -mrb-anim-idle's manual Animator.Update (as costly as the batched one, so it saved nothing),
        // this leaves out the Animator's work in n-1 frames of n.
        // mrb_anim: 0 the game's; k > 0 ours, disabled, k frames before its next frame; -1 enabled for that frame, its
        // speed raised. mrb_anim_dt: the time it owes. A Play, SetTrigger or ResetTrigger by name on an Animator held
        // disabled (PerfCrowdAnim) enables it first, and the character's next LateUpdate leaves it to the game for that
        // frame; on an Animator in its catch-up frame (raised speed, from that LateUpdate to the next) it puts the speed
        // back to 1, so a state played then doesn't run fast. The raised speed is only set in a frame whose LateUpdate
        // the late gate skips (a full LateUpdate's Animate sets the speed back to 1), so nothing is held while the late
        // gate is off (-mrb-late-idle game or 1), and only for an Animator at speed 1 in a game at time scale 1.
        // Only an Animator in its Idle or Walk state (a blocked walker: MrbQuiet's "standing") and not in a transition
        // is taken, at each of its frames: a character that stays idle in the game's sense while it plays something else
        // (Mock, Talk, an order) keeps its Animator every frame. Nor one whose character has its controls off, nor one a
        // Play or trigger by name touched in this frame (an animation event's Play lands after the Animator ran).
        // -mrb-anim-batch-trace: MRB_CROWD anim-batch trace lines, an Animator's state time when it is taken and after its
        // next frame (the first 60), to see that a re-enabled Animator goes on where it was.
        static int batchEvery;
        static bool batchEver;
        static readonly Dictionary<int, Animator> batchOwned = new Dictionary<int, Animator>(), batchRaised = new Dictionary<int, Animator>();
        // The frame of the last Play, SetTrigger or ResetTrigger by name on each Animator (PerfCrowdAnim, while anim-batch is
        // on): one touched this frame isn't taken, so a Play from an animation event in this frame's Animator update
        // (Enemy.GiveOrder -> ReceiveOrder's Play) is evaluated before anything is held.
        static readonly HashSet<int> touched = new HashSet<int>();
        static int touchedFrame = -1;
        static readonly int idleHash = Animator.StringToHash("Idle"), walkHash = Animator.StringToHash("Walk");
        static int traceState, traced;
        static readonly Dictionary<int, float> traceTime = new Dictionary<int, float>();
        static readonly Dictionary<int, float> traceOwed = new Dictionary<int, float>();
        public static int BatchOwned { get { return batchOwned.Count; } }
        // Held or in a catch-up frame: PerfCrowdAnim calls Wake only then.
        public static bool BatchActive { get { return batchEvery > 1 || batchOwned.Count + batchRaised.Count > 0; } }
        public static int BatchEvery { get { return batchEvery; } }
        public static int BatchTaken, BatchFrames, BatchWoken;

        public static void ConfigureBatch(int n)
        {
            batchEvery = n > 1 ? n : 0;
            batchEver |= batchEvery > 1;
            PerfPhysicsGate.Late = lateEvery > 1 || crowdLateEvery > 1 || animEver || batchEver;
        }

        public static void Wake(Animator anim)
        {
            if (anim == null) return;
            int id = anim.GetInstanceID();
            if (batchEvery > 1)
            {
                int frame = Time.frameCount;
                if (frame != touchedFrame)
                {
                    touched.Clear();
                    touchedFrame = frame;
                }
                touched.Add(id);
            }
            if (batchRaised.Remove(id))
            {
                anim.speed = 1f;
                BatchWoken++;
            }
            if (!batchOwned.Remove(id)) return;
            anim.enabled = true;
            BatchWoken++;
        }

        static bool Tracing
        {
            get
            {
                if (traceState == 0) traceState = System.Array.IndexOf(Platform.Args, "-mrb-anim-batch-trace") >= 0 ? 1 : 2;
                return traceState == 1 && traced < 60;
            }
        }

        static bool BatchLate(bool quiet, bool controls, ref int late, ref int animState, ref float animTime, Animator anim)
        {
            // The late gate's decision first: the raised speed is only set in frames whose LateUpdate is skipped.
            bool skip = false;
            if (quiet && lateEvery > 1)
            {
                lateQuiet++;
                if (late <= 0 || late > lateEvery) late = 1 + frameStagger++ % lateEvery;
                if (--late == 0) late = lateEvery;
                else
                {
                    lateSkipped++;
                    skip = true;
                }
            }
            else late = 0;
            if (skip) PerfCrowdAnim.KeepAlive(anim);
            if (anim == null)
            {
                animState = 0;
                return skip;
            }
            bool mine = animState != 0;
            if (animState == -1)
            {
                // The frame it ran in: its speed back.
                anim.speed = 1f;
                batchRaised.Remove(anim.GetInstanceID());
                animState = 0;
                animTime = 0f;
                if (Tracing) Trace(anim, "ran");
            }
            else if (animState > 0 && anim.enabled)
            {
                // Woken by a Play or trigger (or enabled by someone): the game's for this frame.
                animState = 0;
                animTime = 0f;
                batchOwned.Remove(anim.GetInstanceID());
                return skip;
            }
            int n = batchEvery;
            // Not with its controls off: a character the game holds (Character.Reset plays Idle with the controls off, and
            // Character.Update releases it once Idle's normalizedTime reaches 0.1).
            if (!quiet || !controls || n <= 1 || lateEvery <= 1 || Time.timeScale != 1f)
            {
                if (animState > 0)
                {
                    anim.enabled = true;
                    batchOwned.Remove(anim.GetInstanceID());
                }
                animState = 0;
                animTime = 0f;
                return skip;
            }
            if (animState == 0)
            {
                // It ran this frame (the game's, or our frame): disabled for the next n-1.
                if (!anim.enabled || (!mine && anim.speed != 1f)) return skip;
                AnimatorStateInfo info = anim.GetCurrentAnimatorStateInfo(0);
                if ((info.shortNameHash != idleHash && info.shortNameHash != walkHash) || anim.IsInTransition(0)) return skip;
                if (touchedFrame == Time.frameCount && touched.Contains(anim.GetInstanceID())) return skip;
                if (Tracing) Trace(anim, "taken", info.normalizedTime, animTime);
                anim.keepAnimatorControllerStateOnDisable = true;
                anim.enabled = false;
                int taken = anim.GetInstanceID();
                if (!batchOwned.ContainsKey(taken) && !mine) BatchTaken++;
                batchOwned[taken] = anim;
                animState = mine ? n - 1 : 1 + frameStagger++ % (n - 1);
                animTime = 0f;
                return skip;
            }
            float dt = Time.deltaTime;
            animTime += dt;
            animSkipped++;
            if (--animState > 0) return skip;
            if (!skip || dt <= 0f)
            {
                animState = 1;  // the next frame
                return skip;
            }
            anim.speed = (animTime + dt) / dt;
            anim.enabled = true;
            batchOwned.Remove(anim.GetInstanceID());
            batchRaised[anim.GetInstanceID()] = anim;
            if (Tracing) traceOwed[anim.GetInstanceID()] = animTime + dt;
            animState = -1;
            animTime = 0f;
            BatchFrames++;
            return skip;
        }

        static readonly List<int> dropped = new List<int>();

        static void Prune(Dictionary<int, Animator> set)
        {
            dropped.Clear();
            foreach (KeyValuePair<int, Animator> entry in set)
                if (entry.Value == null) dropped.Add(entry.Key);
            foreach (int id in dropped) set.Remove(id);
        }

        // A taken Animator's state time, and after its next frame the time it has then, with the time it owed.
        static void Trace(Animator anim, string what, float time = 0f, float owed = 0f)
        {
            int id = anim.GetInstanceID();
            if (what == "taken")
            {
                traceTime[id] = time;
                return;
            }
            float before, due;
            if (!traceTime.TryGetValue(id, out before)) return;
            traceOwed.TryGetValue(id, out due);
            AnimatorStateInfo info = anim.GetCurrentAnimatorStateInfo(0);
            traced++;
            UnityEngine.Debug.Log("MRB_CROWD anim-batch trace id " + id + ": state time " + before.ToString("F3") + " when taken, " + info.normalizedTime.ToString("F3") +
                      " after its next frame (state " + (info.shortNameHash == idleHash ? "Idle" : info.shortNameHash == walkHash ? "Walk" : info.shortNameHash.ToString()) +
                      ", clip " + info.length.ToString("F3") + " s), owed " + due.ToString("F3") + " s + that frame");
            traceTime.Remove(id);
        }

        // Enemy.Update's gate. GameManager.delta is raised by the owed time for one call and put back by
        // UpdateDone; if a call ended in an exception before UpdateDone, the next SkipUpdate puts it back.
        static bool deltaRaised;
        static float deltaKept;

        public static bool SkipUpdate(bool quiet, bool crowdWalk, bool visible, ref int count, ref float owed, ref float delta)
        {
            if (deltaRaised)
            {
                delta = deltaKept;
                deltaRaised = false;
            }
            int frame = Time.frameCount;
            if (frame != enemyFrame)
            {
                prevEnemyCount = enemyCountThisFrame;
                enemyCountThisFrame = 0;
                enemyFrame = frame;
            }
            enemyCountThisFrame++;
            updateCalls++;
            int rate = quiet && updateEvery > 1 ? updateEvery :
                       (crowdWalk && crowdAiEvery > 1 ? (!visible ? 4 : (prevEnemyCount >= 6 ? crowdAiEvery : 0)) : 0);
            if (rate > 1)
            {
                updateQuiet++;
                if (count <= 0 || count > rate) count = 1 + frameStagger++ % rate;
                if (--count != 0)
                {
                    owed += delta;
                    updateSkipped++;
                    return true;
                }
                count = rate;
            }
            else
                count = 0;
            if (owed > 0f)
            {
                deltaKept = delta;
                delta += owed;
                owed = 0f;
                deltaRaised = true;
            }
            return false;
        }

        public static void UpdateDone(ref float delta)
        {
            if (!deltaRaised) return;
            delta = deltaKept;
            deltaRaised = false;
        }

        // transform.FindChild(name), remembered per parent and name. A child found is used while it exists; a
        // name not found is looked up again after a second.
        struct Child
        {
            public Transform Found;
            public float Until;
        }

        static readonly Dictionary<string, Dictionary<int, Child>> children = new Dictionary<string, Dictionary<int, Child>>();

        public static Transform FindChild(Transform parent, string name)
        {
            if (!cacheOn || parent == null || name == null) return parent.Find(name);
            // Character.FixedUpdate asks for the same child twice in a row (FindChild("Impact1") != null &&
            // FindChild("Impact1").gameObject.activeSelf): the last answer, by reference, before the tables (10 us a
            // call on the console with them). The memo answers only the call right after the one that filled it, in the
            // same frame (Object.Destroy takes effect at the frame's end, so the child found can't have gone in between).
            int frame = Time.frameCount;
            if ((object)parent == (object)lastParent && (object)name == (object)lastName && frame == lastFrame)
            {
                lastParent = null;
                return lastFound;
            }
            Transform found = FindChildCached(parent, name);
            lastParent = parent;
            lastName = name;
            lastFound = found;
            lastFrame = frame;
            return found;
        }

        static Transform lastParent, lastFound;
        static string lastName;
        static int lastFrame = -1;

        static Transform FindChildCached(Transform parent, string name)
        {
            Dictionary<int, Child> byParent;
            if (!children.TryGetValue(name, out byParent)) children[name] = byParent = new Dictionary<int, Child>();
            int id = parent.GetInstanceID();
            Child child;
            if (byParent.TryGetValue(id, out child))
            {
                if (child.Found != null) return child.Found;
                if ((object)child.Found == null && Time.time < child.Until) return null;
            }
            child.Found = parent.Find(name);
            child.Until = Time.time + 1f;
            if (byParent.Count > 8192) byParent.Clear();
            byParent[id] = child;
            return child.Found;
        }

        // MrbQuiet's failing test, counted with -mrb-fixed-profile (the MRB_PHYS line's "busy" list).
        static readonly Dictionary<string, int> busy = new Dictionary<string, int>();

        public static void NotQuiet(string test)
        {
            if (!PerfPhysicsGate.Profile) return;
            int count;
            busy.TryGetValue(test, out count);
            busy[test] = count + 1;
        }

        // MrbQuiet found a ground box with a velocity that the last step didn't move (counted with -mrb-fixed-profile).
        public static void Blocked()
        {
            blockedTests++;
        }

        public static void SceneChanged()
        {
            // OnLevelWasLoaded comes for additive loads too (the EndScore scene over a finished level, with the level's
            // characters, and an ally kept over the load, still there): only destroyed Animators leave the sets.
            Prune(batchOwned);
            Prune(batchRaised);
            touched.Clear();
            children.Clear();
            lastParent = lastFound = null;
        }

        // -mrb-fixed-profile: Character.FixedUpdate's time by section (PerfPhysicsPasses.ProfileSections).
        public const int Sections = 12;
        static readonly string[] SectionNames = { "fu", "quiet", "boxes", "freeze", "bottom", "walls", "linecast", "findchild", "viewport", "late_test", "late_gate", "upd_test" };
        static readonly long[] started = new long[Sections], spent = new long[Sections];
        static readonly int[] calls = new int[Sections];
        static int blockedTests, charSteps, quietSteps, skippedSteps, restingSteps, asleepSteps, lateCalls, lateQuiet, lateSkipped, animSkipped, updateCalls, updateQuiet, updateSkipped;
        static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        public static void Begin(int id)
        {
            started[id] = Stopwatch.GetTimestamp();
        }

        public static void End(int id)
        {
            spent[id] += Stopwatch.GetTimestamp() - started[id];
            calls[id]++;
        }

        // Per frame: character steps, idle ones, skipped ones, then ms and calls of each section.
        public static string Report(int frames)
        {
            var inv = CultureInfo.InvariantCulture;
            var line = new StringBuilder();
            line.Append("char_steps=").Append(((double)charSteps / frames).ToString("F1", inv));
            line.Append(" quiet=").Append(((double)quietSteps / frames).ToString("F1", inv));
            line.Append(" skipped=").Append(((double)skippedSteps / frames).ToString("F1", inv));
            line.Append(" resting=").Append(((double)restingSteps / frames).ToString("F1", inv));
            line.Append(" asleep=").Append(((double)asleepSteps / frames).ToString("F1", inv));
            line.Append(" blocked=").Append(((double)blockedTests / frames).ToString("F1", inv));
            line.Append(" late=").Append(((double)lateCalls / frames).ToString("F1", inv));
            line.Append(" late_quiet=").Append(((double)lateQuiet / frames).ToString("F1", inv));
            line.Append(" late_skipped=").Append(((double)lateSkipped / frames).ToString("F1", inv));
            line.Append(" anim_skipped=").Append(((double)animSkipped / frames).ToString("F1", inv));
            line.Append(" upd=").Append(((double)updateCalls / frames).ToString("F1", inv));
            line.Append(" upd_quiet=").Append(((double)updateQuiet / frames).ToString("F1", inv));
            line.Append(" upd_skipped=").Append(((double)updateSkipped / frames).ToString("F1", inv));
            for (int i = 0; i < Sections; i++)
                line.Append(' ').Append(SectionNames[i]).Append('=').Append((spent[i] * MsPerTick / frames).ToString("F2", inv))
                    .Append('/').Append(((double)calls[i] / frames).ToString("F1", inv));
            if (busy.Count > 0)
            {
                var top = new List<KeyValuePair<string, int>>(busy);
                top.Sort((a, b) => b.Value.CompareTo(a.Value));
                line.Append(" busy=");
                for (int i = 0; i < top.Count && i < 6; i++)
                    line.Append(i > 0 ? "," : "").Append(top[i].Key).Append(':').Append(((double)top[i].Value / frames).ToString("F1", inv));
            }
            return line.ToString();
        }

        public static void ResetReport()
        {
            blockedTests = charSteps = quietSteps = skippedSteps = restingSteps = asleepSteps = lateCalls = lateQuiet = lateSkipped = animSkipped = updateCalls = updateQuiet = updateSkipped = 0;
            busy.Clear();
            for (int i = 0; i < Sections; i++)
            {
                spent[i] = 0;
                calls[i] = 0;
            }
        }
    }
}
