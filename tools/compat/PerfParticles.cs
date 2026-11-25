using System.Collections.Generic;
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
//   -mrb-particle-check skip|game   skip: the PS Vita's default
namespace MrbCompat
{
    public static class PerfParticles
    {
        class State
        {
            public int count;
            public float grew = -10f, full = -10f;
        }

        static readonly Dictionary<int, State> states = new Dictionary<int, State>();
        static int mode = -1;

        public static bool Skip(Component check, ParticleSystem system)
        {
            if (mode < 0) mode = (Platform.Value("-mrb-particle-check") ?? (Platform.Vita ? "skip" : "game")) == "skip" ? 1 : 0;
            if (mode == 0 || system == null) return false;
            int id = check.GetInstanceID();
            State state;
            if (!states.TryGetValue(id, out state))
            {
                if (states.Count > 512) states.Clear();
                states[id] = state = new State();
            }
            float now = Time.time;
            int count = system.particleCount;
            if (count > state.count || count >= system.maxParticles) state.grew = now;
            state.count = count;
            if (count == 0) return true;
            if (now - state.grew < 1.1f || now - state.full >= 0.25f || now < state.full)
            {
                state.full = now;
                return false;
            }
            return true;
        }
    }
}
