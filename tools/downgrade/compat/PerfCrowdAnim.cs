using System.Collections.Generic;
using UnityEngine;

// -mrb-anim-hash (PerfCrowd.cs). Every frame, Character.LateUpdate (Animate) sets about 35 Animator parameters by
// name and asks AnimatorStateInfo.IsName("...") a dozen times or more, per character; Character.Update, Enemy and
// Player ask more. Each named call hashes the name again: the setters in native code (SetBoolString and the like:
// the string marshalled, then hashed), IsName and Play through Animator.StringToHash (an internal call with the
// string). The rewriter (PerfCrowdPasses.cs, HookAnimatorNames) sends each such call in the game's code here
// with the number of its call site; the name's hash is kept per site (the game passes string literals, so the same
// string object every time; another string is hashed again), and the call goes to the Animator's id overload, which
// Unity's own named overloads end in. With the flag at game, the game's named call is made.
// In addition, SetBool/SetFloat/SetInteger cache the last value written per (Animator, hash) across consecutive
// frames (invalidated automatically if an Animator isn't written for > 2 frames, on SetFloatDamp, Rebind or scene
// change), skipping ~95% of redundant native Animator.Set* icalls in Character.Animate().
// AnimatorStateInfo.IsName(name) is, in the PS Vita player's UnityEngine: h = StringToHash(name); h == m_FullPath ||
// h == m_Name || h == m_Path (fullPathHash, shortNameHash, nameHash).
namespace MrbCompat
{
    public static class PerfCrowdAnim
    {
        const int Sites = 8192;
        static string[] names;
        static int[] hashes;

        // Per-Animator O(1) open-addressed parameter cache (64 slots, generation-stamped O(1) clear, zero GC allocations).
        const int Cap = 64, Mask = 63;

        sealed class Slot
        {
            public int Id;
            public int LastFrame;
            public int Gen = 1;
            public int[] Gens = new int[Cap];
            public int[] Hashes = new int[Cap];
            public byte[] Kinds = new byte[Cap];  // 1=bool, 2=int, 3=float
            public int[] IntVals = new int[Cap];
            public float[] FloatVals = new float[Cap];

            public void Clear(int frame)
            {
                if (++Gen == 0)
                {
                    System.Array.Clear(Gens, 0, Cap);
                    Gen = 1;
                }
                LastFrame = frame;
            }
        }

        // Incremented once per frame by PerfCrowd.Update() to avoid ~1000 native Time.frameCount icalls/frame.
        public static int Frame = 1;
        static readonly Dictionary<int, Slot> slots = new Dictionary<int, Slot>();
        static Animator mruAnim;
        static Slot mruSlot;

        public static void SceneChanged()
        {
            slots.Clear();
            mruAnim = null;
            mruSlot = null;
        }

        public static void Invalidate(Animator animator)
        {
            if ((object)animator == null) return;
            int id = animator.GetInstanceID();
            Slot s;
            if (slots.TryGetValue(id, out s)) s.Clear(Frame);
            if ((object)animator == (object)mruAnim) mruAnim = null;
        }

        // Keep cached values across consecutive frames only; PerfPhysicsCrowd.SkipLate calls KeepAlive(anim)
        // on frames it intentionally throttles an active Character's LateUpdate, so deactivated/reactivated
        // GameObjects (e.g. PlayerSelection avatars) always clear their cache after any unguarded frame gap.
        public static void KeepAlive(Animator animator)
        {
            if (!PerfCrowdGate.Anim || (object)animator == null) return;
            int frame = Frame;
            Slot s;
            if ((object)animator == (object)mruAnim && mruSlot != null)
            {
                s = mruSlot;
                if (s.LastFrame == frame - 1) s.LastFrame = frame;
                return;
            }
            if (slots.TryGetValue(animator.GetInstanceID(), out s) && s.LastFrame == frame - 1)
                s.LastFrame = frame;
        }

        static Slot SlotFor(Animator animator)
        {
            int frame = Frame;
            Slot s;
            if ((object)animator == (object)mruAnim && mruSlot != null)
            {
                s = mruSlot;
                if (frame - s.LastFrame > 1) s.Clear(frame);
                else s.LastFrame = frame;
                return s;
            }
            int id = animator.GetInstanceID();
            if (!slots.TryGetValue(id, out s))
            {
                if (slots.Count > 512) slots.Clear();
                s = new Slot { Id = id, LastFrame = frame };
                slots[id] = s;
            }
            else if (frame - s.LastFrame > 1)
            {
                s.Clear(frame);
            }
            else
            {
                s.LastFrame = frame;
            }
            mruAnim = animator;
            mruSlot = s;
            return s;
        }

        static int FindOrAdd(Slot s, int hash, byte kind, out bool isNew)
        {
            int gen = s.Gen;
            int[] gens = s.Gens;
            int[] hs = s.Hashes;
            int idx = hash & Mask;
            for (int probe = 0; probe < Cap; probe++)
            {
                if (gens[idx] != gen)
                {
                    gens[idx] = gen;
                    hs[idx] = hash;
                    s.Kinds[idx] = kind;
                    isNew = true;
                    return idx;
                }
                if (hs[idx] == hash)
                {
                    if (s.Kinds[idx] != kind)
                    {
                        s.Kinds[idx] = kind;
                        isNew = true;
                        return idx;
                    }
                    isNew = false;
                    return idx;
                }
                idx = (idx + 1) & Mask;
            }
            isNew = true;
            return -1;
        }

        static int Hash(string name, int site)
        {
            if (names == null)
            {
                names = new string[Sites];
                hashes = new int[Sites];
            }
            if ((uint)site >= Sites) return Animator.StringToHash(name);
            if ((object)names[site] == (object)name) return hashes[site];
            int hash = Animator.StringToHash(name);
            names[site] = name;
            hashes[site] = hash;
            return hash;
        }

        public static void SetBool(Animator animator, string name, bool value, int site)
        {
            if (PerfCrowdGate.Anim && name != null && (object)animator != null)
            {
                int hash = Hash(name, site);
                Slot s = SlotFor(animator);
                bool isNew;
                int idx = FindOrAdd(s, hash, 1, out isNew);
                int iv = value ? 1 : 0;
                if (idx >= 0)
                {
                    if (!isNew && s.IntVals[idx] == iv) return;
                    s.IntVals[idx] = iv;
                }
                animator.SetBool(hash, value);
            }
            else animator.SetBool(name, value);
        }

        public static void SetFloat(Animator animator, string name, float value, int site)
        {
            if (PerfCrowdGate.Anim && name != null && (object)animator != null)
            {
                int hash = Hash(name, site);
                Slot s = SlotFor(animator);
                bool isNew;
                int idx = FindOrAdd(s, hash, 3, out isNew);
                if (idx >= 0)
                {
                    if (!isNew && !float.IsNaN(value) && s.FloatVals[idx] == value) return;
                    s.FloatVals[idx] = value;
                }
                animator.SetFloat(hash, value);
            }
            else animator.SetFloat(name, value);
        }

        public static void SetFloatDamp(Animator animator, string name, float value, float dampTime, float deltaTime, int site)
        {
            if (PerfCrowdGate.Anim && name != null && (object)animator != null)
            {
                int hash = Hash(name, site);
                Slot s = SlotFor(animator);
                int idx = hash & Mask;
                for (int probe = 0; probe < Cap; probe++)
                {
                    if (s.Gens[idx] != s.Gen) break;
                    if (s.Hashes[idx] == hash) { s.Kinds[idx] = 0; break; }
                    idx = (idx + 1) & Mask;
                }
                animator.SetFloat(hash, value, dampTime, deltaTime);
            }
            else animator.SetFloat(name, value, dampTime, deltaTime);
        }

        public static void SetInteger(Animator animator, string name, int value, int site)
        {
            if (PerfCrowdGate.Anim && name != null && (object)animator != null)
            {
                int hash = Hash(name, site);
                Slot s = SlotFor(animator);
                bool isNew;
                int idx = FindOrAdd(s, hash, 2, out isNew);
                if (idx >= 0)
                {
                    if (!isNew && s.IntVals[idx] == value) return;
                    s.IntVals[idx] = value;
                }
                animator.SetInteger(hash, value);
            }
            else animator.SetInteger(name, value);
        }

        public static void Rebind(Animator animator)
        {
            Invalidate(animator);
            animator.Rebind();
        }

        public static void SetController(Animator animator, RuntimeAnimatorController controller)
        {
            Invalidate(animator);
            animator.runtimeAnimatorController = controller;
        }

        public static void SetTrigger(Animator animator, string name, int site)
        {
            if (PerfPhysicsCrowd.BatchActive) PerfPhysicsCrowd.Wake(animator);
            if (PerfCrowdGate.Anim && name != null) animator.SetTrigger(Hash(name, site));
            else animator.SetTrigger(name);
        }

        public static void ResetTrigger(Animator animator, string name, int site)
        {
            if (PerfPhysicsCrowd.BatchActive) PerfPhysicsCrowd.Wake(animator);
            if (PerfCrowdGate.Anim && name != null) animator.ResetTrigger(Hash(name, site));
            else animator.ResetTrigger(name);
        }

        public static bool GetBool(Animator animator, string name, int site)
        {
            return PerfCrowdGate.Anim && name != null ? animator.GetBool(Hash(name, site)) : animator.GetBool(name);
        }

        public static float GetFloat(Animator animator, string name, int site)
        {
            return PerfCrowdGate.Anim && name != null ? animator.GetFloat(Hash(name, site)) : animator.GetFloat(name);
        }

        public static int GetInteger(Animator animator, string name, int site)
        {
            return PerfCrowdGate.Anim && name != null ? animator.GetInteger(Hash(name, site)) : animator.GetInteger(name);
        }

        // Play(string) is Play(name, -1, float.NegativeInfinity), Play(string, layer) Play(name, layer,
        // float.NegativeInfinity), and Play(string, layer, time) Play(StringToHash(name), layer, time).
        public static void Play(Animator animator, string name, int site)
        {
            if (PerfPhysicsCrowd.BatchActive) PerfPhysicsCrowd.Wake(animator);
            if (PerfCrowdGate.Anim && name != null) animator.Play(Hash(name, site), -1, float.NegativeInfinity);
            else animator.Play(name);
        }

        public static void PlayLayer(Animator animator, string name, int layer, int site)
        {
            if (PerfPhysicsCrowd.BatchActive) PerfPhysicsCrowd.Wake(animator);
            if (PerfCrowdGate.Anim && name != null) animator.Play(Hash(name, site), layer, float.NegativeInfinity);
            else animator.Play(name, layer);
        }

        public static void PlayAt(Animator animator, string name, int layer, float normalizedTime, int site)
        {
            if (PerfPhysicsCrowd.BatchActive) PerfPhysicsCrowd.Wake(animator);
            if (PerfCrowdGate.Anim && name != null) animator.Play(Hash(name, site), layer, normalizedTime);
            else animator.Play(name, layer, normalizedTime);
        }

#pragma warning disable 618  // nameHash: m_Path, which IsName compares too
        public static bool IsName(ref AnimatorStateInfo info, string name, int site)
        {
            if (!PerfCrowdGate.Anim || name == null) return info.IsName(name);
            int hash = Hash(name, site);
            return hash == info.fullPathHash || hash == info.shortNameHash || hash == info.nameHash;
        }
#pragma warning restore 618
    }
}
