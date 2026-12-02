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

        // Per-Animator parameter cache: flat parallel arrays (<= 48 params per character, zero GC allocations).
        sealed class Slot
        {
            public int Id;
            public int LastFrame;
            public int Count;
            public int[] Hashes = new int[48];
            public byte[] Kinds = new byte[48];  // 1=bool, 2=int, 3=float
            public int[] IntVals = new int[48];
            public float[] FloatVals = new float[48];

            public void Clear(int frame)
            {
                Count = 0;
                LastFrame = frame;
            }
        }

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
            if (slots.TryGetValue(id, out s)) s.Count = 0;
            if ((object)animator == (object)mruAnim) mruAnim = null;
        }

        static Slot SlotFor(Animator animator)
        {
            int frame = Time.frameCount;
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
            int n = s.Count;
            int[] hs = s.Hashes;
            for (int i = 0; i < n; i++)
            {
                if (hs[i] == hash)
                {
                    if (s.Kinds[i] != kind)
                    {
                        s.Kinds[i] = kind;
                        isNew = true;
                        return i;
                    }
                    isNew = false;
                    return i;
                }
            }
            if (n >= hs.Length)
            {
                isNew = true;
                return -1;
            }
            hs[n] = hash;
            s.Kinds[n] = kind;
            s.Count = n + 1;
            isNew = true;
            return n;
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
                for (int i = 0; i < s.Count; i++)
                    if (s.Hashes[i] == hash) { s.Kinds[i] = 0; break; }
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
