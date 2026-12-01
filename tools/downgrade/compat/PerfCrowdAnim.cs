using UnityEngine;

// -mrb-anim-hash (PerfCrowd.cs). Every frame, Character.LateUpdate (Animate) sets about 35 Animator parameters by
// name and asks AnimatorStateInfo.IsName("...") a dozen times or more, per character; Character.Update, Enemy and
// Player ask more. Each named call hashes the name again: the setters in native code (SetBoolString and the like:
// the string marshalled, then hashed), IsName and Play through Animator.StringToHash (an internal call with the
// string). The rewriter (PerfCrowdPasses.cs, HookAnimatorNames) sends each such call in the game's code here
// with the number of its call site; the name's hash is kept per site (the game passes string literals, so the same
// string object every time; another string is hashed again), and the call goes to the Animator's id overload, which
// Unity's own named overloads end in. With the flag at game, the game's named call is made.
// AnimatorStateInfo.IsName(name) is, in the PS Vita player's UnityEngine: h = StringToHash(name); h == m_FullPath ||
// h == m_Name || h == m_Path (fullPathHash, shortNameHash, nameHash).
namespace MrbCompat
{
    public static class PerfCrowdAnim
    {
        const int Sites = 8192;
        static string[] names;
        static int[] hashes;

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
            if (PerfCrowdGate.Anim && name != null) animator.SetBool(Hash(name, site), value);
            else animator.SetBool(name, value);
        }

        public static void SetFloat(Animator animator, string name, float value, int site)
        {
            if (PerfCrowdGate.Anim && name != null) animator.SetFloat(Hash(name, site), value);
            else animator.SetFloat(name, value);
        }

        public static void SetFloatDamp(Animator animator, string name, float value, float dampTime, float deltaTime, int site)
        {
            if (PerfCrowdGate.Anim && name != null) animator.SetFloat(Hash(name, site), value, dampTime, deltaTime);
            else animator.SetFloat(name, value, dampTime, deltaTime);
        }

        public static void SetInteger(Animator animator, string name, int value, int site)
        {
            if (PerfCrowdGate.Anim && name != null) animator.SetInteger(Hash(name, site), value);
            else animator.SetInteger(name, value);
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
