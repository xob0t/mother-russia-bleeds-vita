using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

// The blood particles' per-frame check (docs/perf.md). The game's ParticleCheck.LateUpdate, on each of the blood
// emitter's particle systems (BloodEmitter: the drops that land and stay up to 60-100 s as stains, up to 1000 a
// system), copies every live particle out (GetParticles) and back in (SetParticles) each frame, to place a particle
// in its first second: kept under the wall's top edge, killed when it lands behind a wall (two Linecasts each), and
// the oldest half dropped when the system is full or particles fall 20 units behind the camera. Older particles are
// skipped, but still copied twice a frame: 5 ms of each frame in Level 3-2 on the console.
// With the rewriter's HookParticleCheck (PerfPasses.cs), LateUpdate starts with
//   if (PerfParticles.Skip(this, particle_system)) return;
// which skips a frame when no particle of that system is in its first second (no emission for 1.1 s: the count
// hasn't grown) and the last full pass was under 0.25 s ago. The full pass still runs every 0.25 s for the pruning.
//
// Reading a system's particleCount in LateUpdate waits for the frame's particle jobs (Unity starts every system's
// update on the worker threads just before LateUpdate and needs them back before the cameras): in Level 3-2, where
// the check found every system empty, that wait was 1.1-1.4 ms of each frame (the snow's jobs and the blood's).
// So `skip` reads the counts in Update instead, when no particle job runs (PerfParticles.Sampler), one frame old,
// and also runs the check, as the game does, in every frame in which a new particle can appear in the system:
// - its parent system (the drops whose deaths make the stains: Unity's sub-emitters) has particles;
// - the game called Play or Emit on it or on its parent in this frame or the last (the rewriter's HookParticleEmits
//   sends every ParticleSystem.Play()/Play(bool)/Emit(int)/Emit(EmitParams,int) of the game through Played/Emitted).
//   -mrb-particle-check skip|late|game   skip: the PS Vita's default; late: the counts read in LateUpdate, as up to
//                                        2026-11-27 (each one waits for the particle jobs); game: every frame
//                                        (also from lights.txt, read by PerfSnow, to switch it live)
//   -mrb-particle-log <s>                an MRB_PARTICLES line every s seconds: the checks run and skipped, and the
//                                        particles the full passes copied (a full system counts as growing)
namespace MrbCompat
{
    public static class PerfParticles
    {
        class State
        {
            public ParticleSystem system, parent;
            public int max, count, seen = -1, parentSeen, created;
            public float grew = -10f, full = -10f;
        }

        static readonly Dictionary<int, State> states = new Dictionary<int, State>();
        static readonly List<State> sampled = new List<State>();
        static readonly Dictionary<int, int> emittedFrame = new Dictionary<int, int>();  // system's instance id -> frame
        static int mode = -1;  // 0 game, 1 skip, 2 late
        static float logEvery = -1f, nextLog;
        static int calls, passes, atMax, copied;
        static readonly HashSet<int> checks = new HashSet<int>();
        static Sampler sampler;

        static void Init()
        {
            SetMode(Platform.Value("-mrb-particle-check"));
            float s;
            string v = Platform.Value("-mrb-particle-log");
            logEvery = v != null && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out s) && s > 0f ? s : 0f;
        }

        static int Mode(string word)
        {
            if (word == null) word = Platform.Vita ? "skip" : "game";
            return word == "skip" ? 1 : word == "late" ? 2 : 0;
        }

        static void SetMode(string word)
        {
            mode = Mode(word);
        }

        // From PerfSnow's reading of lights.txt (the live file): its -mrb-particle-check, or args.txt's again.
        public static void Live(string word, string why)
        {
            if (mode < 0) Init();
            int next = Mode(word);
            if (next == mode) return;
            mode = next;
            Debug.Log("MRB_PARTICLES " + why + " mode=" + (mode == 1 ? "skip" : mode == 2 ? "late" : "game"));
        }

        public static bool Skip(Component check, ParticleSystem system)
        {
            if (mode < 0) Init();
            bool skip = mode != 0 && system != null && Decide(check, system);
            if (logEvery > 0f) Counted(check, system, skip);
            return skip;
        }

        // The game's ParticleSystem.Play(), Play(bool), Emit(int) and Emit(EmitParams, int), from HookParticleEmits.
        public static void Played(ParticleSystem system)
        {
            Note(system);
            system.Play();
        }

        public static void PlayedWith(ParticleSystem system, bool withChildren)
        {
            Note(system);
            system.Play(withChildren);
        }

        public static void Emitted(ParticleSystem system, int count)
        {
            Note(system);
            system.Emit(count);
        }

        public static void EmittedWith(ParticleSystem system, ParticleSystem.EmitParams parameters, int count)
        {
            Note(system);
            system.Emit(parameters, count);
        }

        static void Note(ParticleSystem system)
        {
            if (mode < 0) Init();
            if (mode != 1 || (object)system == null) return;
            if (emittedFrame.Count > 2048) emittedFrame.Clear();
            emittedFrame[system.GetInstanceID()] = Time.frameCount;
        }

        static bool EmittedNow(ParticleSystem system)
        {
            int frame;
            return (object)system != null && emittedFrame.TryGetValue(system.GetInstanceID(), out frame) && frame >= Time.frameCount - 1;
        }

        static void Counted(Component check, ParticleSystem system, bool skip)
        {
            calls++;
            checks.Add(check.GetInstanceID());
            if (!skip && system != null)
            {
                passes++;
                int count = system.particleCount;
                copied += count;
                if (count >= system.maxParticles) atMax++;
            }
            float now = Time.realtimeSinceStartup;
            if (now >= nextLog)
            {
                if (nextLog > 0f)
                    Debug.Log("MRB_PARTICLES t=" + now.ToString("F0", CultureInfo.InvariantCulture) + " mode=" + (mode == 1 ? "skip" : mode == 2 ? "late" : "game") +
                              " checks=" + checks.Count + " calls=" + calls + " passes=" + passes + " skipped=" + (calls - passes) + " passes_full=" + atMax +
                              " copied=" + copied + " (" + logEvery + " s)");
                nextLog = now + logEvery;
                calls = passes = atMax = copied = 0;
                checks.Clear();
            }
        }

        static bool Decide(Component check, ParticleSystem system)
        {
            int id = check.GetInstanceID();
            State state;
            if (!states.TryGetValue(id, out state) || state.system != system)
            {
                if (states.Count > 512)
                {
                    states.Clear();
                    sampled.Clear();
                }
                Transform up = system.transform.parent;
                states[id] = state = new State { system = system, max = system.maxParticles, created = Time.frameCount, parent = up != null ? up.GetComponent<ParticleSystem>() : null };
                sampled.Add(state);
            }
            if (mode == 1 && sampler == null)
            {
                GameObject holder = new GameObject("MrbParticleSampler");
                holder.hideFlags = HideFlags.HideAndDontSave;
                Object.DontDestroyOnLoad(holder);
                sampler = holder.AddComponent<Sampler>();
            }
            float now = Time.time;
            bool busy = false;
            int count;
            if (mode == 1 && state.seen >= 0)
            {
                count = state.seen;
                // A system new in the last frames (playOnAwake) counts as emitting.
                busy = state.parentSeen > 0 || EmittedNow(system) || EmittedNow(state.parent) || Time.frameCount - state.created < 3;
            }
            else
            {
                count = system.particleCount;  // waits for the particle jobs
            }
            if (count > state.count || count >= state.max) state.grew = now;
            state.count = count;
            if (count == 0 && !busy) return true;
            if (busy || now - state.grew < 1.1f || now - state.full >= 0.25f || now < state.full)
            {
                state.full = now;
                return false;
            }
            return true;
        }

        // Reads the checked systems' counts in Update, while no particle job runs.
        public class Sampler : MonoBehaviour
        {
            void Update()
            {
                for (int i = sampled.Count - 1; i >= 0; i--)
                {
                    State state = sampled[i];
                    if (state.system == null)
                    {
                        sampled.RemoveAt(i);
                        state.seen = -1;
                        continue;
                    }
                    state.seen = state.system.particleCount;
                    state.parentSeen = state.parent != null ? state.parent.particleCount : 0;
                }
            }
        }
    }
}
