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
// Its particleCount read waits for the frame's particle jobs (Unity runs every system's update on the worker threads
// from just before LateUpdate): 1.0-1.4 ms in Level 3-2 with every checked system empty. Reading the counts in
// Update instead was tried (2026-11-27, docs/perf.md "Snow"): the wait moved to prerender and the frame didn't change.
//   -mrb-particle-check skip|game   skip: the PS Vita's default
//   -mrb-particle-log <s>           an MRB_PARTICLES line every s seconds: the checks run and skipped, and the particles
//                                   the full passes copied (a full system counts as growing: it never skips)
namespace MrbCompat
{
    public static class PerfParticles
    {
        class State
        {
            public int count;
            public int maxParticles;
            public float grew = -10f, full = -10f;
        }

        static readonly Dictionary<int, State> states = new Dictionary<int, State>();
        static int mode = -1;
        static int wallTopMask, wallBottomMask;
        static float logEvery = -1f, nextLog;
        static int calls, passes, atMax, copied;
        static readonly HashSet<int> checks = new HashSet<int>();

        static int MaxParticles(State state, ParticleSystem system)
        {
            if (state.maxParticles <= 0)
            {
                int m = system.main.maxParticles;
                state.maxParticles = m > 0 ? m : 1000;
            }
            return state.maxParticles;
        }

        static void EnsureMode()
        {
            if (mode >= 0) return;
            mode = (Platform.Value("-mrb-particle-check") ?? (Platform.Vita ? "skip" : "game")) == "skip" ? 1 : 0;
            float s;
            string v = Platform.Value("-mrb-particle-log");
            logEvery = v != null && float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out s) && s > 0f ? s : 0f;
        }

        public static bool Skip(Component check, ParticleSystem system)
        {
            EnsureMode();
            if (logEvery > 0f) return Counted(check, system, mode == 0 || system == null ? false : Decide(check, system));
            if (mode == 0 || system == null) return false;
            return Decide(check, system);
        }

        // Fast-path replacement for ParticleCheck.LateUpdate: keeps raycast_timer and limit_y_top at exact frame
        // cadence even while empty or throttled, then skips GetParticles/SetParticles when idle or on off-frames,
        // and skips SetParticles when no particle changed.
        public static bool RunLateUpdate(Component check, ParticleSystem system, Camera mainCamera, Vector2 fightZone,
            float sceneLimit, float delta, ref ParticleSystem.Particle[] particles, ref float raycastTimer,
            ref float limitYTop, ref int nbHits, ref int oldCount, RaycastHit2D[] wallHit)
        {
            EnsureMode();
            if (mode == 0 || system == null || mainCamera == null || wallHit == null) return false;
            if (wallTopMask == 0)
            {
                wallTopMask = 1 << LayerMask.NameToLayer("WallTop");
                wallBottomMask = 1 << LayerMask.NameToLayer("WallBottom");
            }
            raycastTimer -= delta;
            if (raycastTimer <= 0f)
            {
                raycastTimer = 0.5f;
                Camera cam = PerfCache.MainCamera();
                Vector2 v = (cam != null ? cam : mainCamera).transform.position;
                limitYTop = 0f;
                nbHits = PerfCrowdWall.Linecast(new Vector2(v.x, v.y - 5f), new Vector2(v.x, v.y + 5f), wallHit, wallTopMask);
                if (nbHits > 0) limitYTop = wallHit[0].point.y - 0.5f;
            }
            bool skip = logEvery > 0f ? Counted(check, system, Decide(check, system)) : Decide(check, system);
            if (skip)
            {
                if (nbHits == 0)
                {
                    Vector3 cp = mainCamera.transform.position;
                    limitYTop = cp.y - sceneLimit;
                    if (fightZone != Vector2.zero) limitYTop = fightZone.y - 0.9f;
                }
                return true;
            }
            int id = check.GetInstanceID();
            State state;
            if (!states.TryGetValue(id, out state))
            {
                if (states.Count > 512) states.Clear();
                states[id] = state = new State();
            }
            int maxP = MaxParticles(state, system);
            if (particles == null || particles.Length < maxP)
                particles = new ParticleSystem.Particle[maxP];
            int num = system.GetParticles(particles);
            Vector3 camPos = mainCamera.transform.position;
            if (nbHits == 0)
            {
                limitYTop = camPos.y - sceneLimit;
                if (fightZone != Vector2.zero) limitYTop = fightZone.y - 0.9f;
            }
            if (num == 0) return true;
            float minX = camPos.x - 20f;
            bool full = num >= maxP;
            int half = num / 2;
            bool dirty = false;
            for (int i = 0; i < num; i++)
            {
                ParticleSystem.Particle p = particles[i];
                if (p.remainingLifetime < p.startLifetime - 1f) continue;
                Vector3 pos = p.position;
                if ((full && i < half) || pos.x < minX)
                {
                    p.remainingLifetime = 0f;
                    particles[i] = p;
                    oldCount--;
                    dirty = true;
                    continue;
                }
                if (pos.y > limitYTop)
                {
                    pos.y = limitYTop - (float)UnityEngine.Random.Range(0, 1);
                    p.position = pos;
                    particles[i] = p;
                    dirty = true;
                    continue;
                }
                nbHits = PerfCrowdWall.Linecast(pos, new Vector2(pos.x, pos.y + 10f), wallHit, wallBottomMask);
                if (nbHits > 0)
                {
                    p.remainingLifetime = 0f;
                    particles[i] = p;
                    oldCount--;
                    dirty = true;
                    continue;
                }
                nbHits = PerfCrowdWall.Linecast(pos, new Vector2(pos.x, pos.y - 10f), wallHit, wallTopMask);
                if (nbHits > 0)
                {
                    p.remainingLifetime = 0f;
                    particles[i] = p;
                    oldCount--;
                    dirty = true;
                }
            }
            if (dirty) system.SetParticles(particles, num);
            return true;
        }

        static bool Counted(Component check, ParticleSystem system, bool skip)
        {
            calls++;
            checks.Add(check.GetInstanceID());
            if (!skip && system != null)
            {
                passes++;
                int count = system.particleCount;
                copied += count;
                if (count >= system.main.maxParticles) atMax++;
            }
            float now = Time.realtimeSinceStartup;
            if (now >= nextLog)
            {
                if (nextLog > 0f)
                    Debug.Log("MRB_PARTICLES t=" + now.ToString("F0") + " checks=" + checks.Count + " calls=" + calls + " passes=" + passes +
                              " skipped=" + (calls - passes) + " passes_full=" + atMax + " copied=" + copied + " (" + (int)(logEvery + 0.5f) + " s)");
                nextLog = now + logEvery;
                calls = passes = atMax = copied = 0;
                checks.Clear();
            }
            return skip;
        }

        static bool Decide(Component check, ParticleSystem system)
        {
            int id = check.GetInstanceID();
            State state;
            if (!states.TryGetValue(id, out state))
            {
                if (states.Count > 512) states.Clear();
                states[id] = state = new State();
            }
            float now = Time.time;
            int count = system.particleCount;
            int maxP = MaxParticles(state, system);
            if (count > state.count || count >= maxP) state.grew = now;
            state.count = count;
            if (count == 0) return true;
            if (now - state.grew < 1.1f)
            {
                // Stagger active blood wall-checks to 30 Hz (alternate frames by id): still checks every new
                // droplet ~30 times within its 1 s landing window while halving ParticleCheck.LateUpdate cost.
                if (((Time.frameCount ^ id) & 1) != 0 && count < maxP) return true;
                state.full = now;
                return false;
            }
            if (now - state.full >= 0.25f || now < state.full)
            {
                state.full = now;
                return false;
            }
            return true;
        }
    }
}
