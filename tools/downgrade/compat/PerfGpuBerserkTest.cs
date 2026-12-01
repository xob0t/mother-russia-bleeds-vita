using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;

// -mrb-berserk-test <s> (docs/perf.md, "Berserk"): every s seconds of a level (from 10 s in; at least 20) player 1 goes
// Berserk by the game's own path: its syringe filled, injection_type "berserk", Player.LaunchInject (the Berserk button's
// and the bot's path). Each one logs:
//   MRB_BERSERK n= mode= scene= before=<frames/mean ms/max ms over the 2 s before> berserk=<the same while
//   GameManager.berserk_playing> after=<the 2 s after> fps_before= fps_berserk= fx=<image effects on the main camera
//   3 s in>
//   -mrb-berserk-test-modes <a,b,...>   each Berserk in turn with -mrb-gpu-berserk a, b, ... (an A/B over the same stretch).
//                                       keep-rt (PerfGpuKeepRt) sees one set of effects for every mode (the game's flags
//                                       stay on), so it learns only the first Berserk's textures: put game (or the mode
//                                       with the most passes) first, or that mode pays its texture stall each time
//   -mrb-berserk-hold <s>               3 s into each Berserk, the moment held (time stopped) s seconds for each mode of the
//                                       list (or the one in force), logging MRB_BERSERK hold <n>-<mode>, with a DiagShots
//                                       shot (Vita3K: take its own screenshot during the hold)
// Installed from PerfGpu.Install with the flag; nothing otherwise.
namespace MrbCompat
{
    public class PerfGpuBerserkTest : MonoBehaviour
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        float every, hold;
        string[] modes;
        int count, epoch = -1, runEpoch;
        float nextAt, runStart;
        bool running, holding;
        float holdScale = 1f;
        readonly Queue<KeyValuePair<float, float>> recent = new Queue<KeyValuePair<float, float>>();
        float lastFrame;
        List<float> sink;
        static FieldInfo berserkPlaying;

        internal static void Install()
        {
            if (Platform.Value("-mrb-berserk-test") == null) return;
            GameObject host = new GameObject("MrbBerserkTest");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            host.AddComponent<PerfGpuBerserkTest>();
        }

        void Start()
        {
            every = Mathf.Max(20f, DiagFlags.Number("-mrb-berserk-test", 30f));
            hold = DiagFlags.Number("-mrb-berserk-hold", 0f);
            string list = Platform.Value("-mrb-berserk-test-modes");
            // lower case, and only the modes -mrb-gpu-berserk knows (others dropped with a line)
            var known = new List<string>();
            if (list != null)
                foreach (string word in list.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string m = word.Trim().ToLowerInvariant();
                    if (m == "game" || m == "merged" || m == "lite" || m == "tint" || m == "off") known.Add(m);
                    else Debug.Log("MRB_BERSERK test: unknown mode " + word + " dropped");
                }
            modes = known.ToArray();
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type manager = assembly.GetType("GameManager", false);
                if (manager != null) berserkPlaying = manager.GetField("berserk_playing", BindingFlags.Public | BindingFlags.Static);
            }
            Debug.Log("MRB_BERSERK test every " + every.ToString(Inv) + " s, modes " + (modes.Length > 0 ? string.Join(",", modes) : "(settings)") +
                      (hold > 0f ? ", holds of " + hold.ToString(Inv) + " s" : "") + ", berserk_playing " + (berserkPlaying != null));
        }

        static bool Playing()
        {
            return berserkPlaying != null && (bool)berserkPlaying.GetValue(null);
        }

        static bool Level(string scene)
        {
            return scene.StartsWith("Level_") || scene.StartsWith("Survival_");
        }

        void Update()
        {
            float now = Time.realtimeSinceStartup, dt = lastFrame > 0f ? now - lastFrame : 0f;
            lastFrame = now;
            if (!holding && dt > 0f)
            {
                recent.Enqueue(new KeyValuePair<float, float>(now, dt));
                while (recent.Count > 0 && recent.Peek().Key < now - 2f) recent.Dequeue();
                if (sink != null) sink.Add(dt);
            }
            string scene = PerfGpu.SceneName();
            if (running)
            {
                if (now - runStart > 40f + 2f * hold * Mathf.Max(1, modes.Length) || PerfFind.LevelEpoch != runEpoch || !Level(scene)) Abandon(scene);
                return;
            }
            if (!Level(scene)) return;
            if (PerfFind.LevelEpoch != epoch)
            {
                epoch = PerfFind.LevelEpoch;
                nextAt = now + 10f;
            }
            if (now < nextAt) return;
            nextAt = now + every;
            List<Component> list = PerfGpuHeal.Players();
            if (list.Count == 0 || list[0] == null) return;
            running = true;
            runStart = now;
            runEpoch = PerfFind.LevelEpoch;
            StartCoroutine(Run(list[0], scene));
        }

        void Abandon(string scene)
        {
            StopAllCoroutines();
            EndHold();
            sink = null;
            PerfGpuBerserk.Test(null);
            running = false;
            Debug.Log("MRB_BERSERK n=" + count + " abandoned (" + scene + ")");
        }

        static string Stats(List<float> times)
        {
            if (times == null || times.Count == 0) return "0/-/-";
            double sum = 0, max = 0;
            foreach (float t in times)
            {
                sum += t;
                if (t > max) max = t;
            }
            return times.Count + "/" + (sum * 1000.0 / times.Count).ToString("F1", Inv) + "/" + (max * 1000.0).ToString("F0", Inv);
        }

        static string Fps(List<float> times)
        {
            double sum = 0;
            foreach (float t in times) sum += t;
            return sum > 0 ? (times.Count / sum).ToString("F1", Inv) : "-";
        }

        static object Get(object o, string name)
        {
            FieldInfo f = null;
            for (Type t = o.GetType(); f == null && t != null; t = t.BaseType) f = t.GetField(name, Fields);
            return f != null ? f.GetValue(o) : null;
        }

        static void Put(object o, string name, object value)
        {
            FieldInfo f = null;
            for (Type t = o.GetType(); f == null && t != null; t = t.BaseType) f = t.GetField(name, Fields);
            if (f != null) f.SetValue(o, value);
        }

        IEnumerator Run(Component player, string scene)
        {
            try
            {
                IEnumerator steps = Steps(player, scene);
                while (steps.MoveNext()) yield return steps.Current;
            }
            finally
            {
                sink = null;
                PerfGpuBerserk.Test(null);
                running = false;
            }
        }

        IEnumerator Steps(Component player, string scene)
        {
            int n = ++count;
            string mode = modes.Length > 0 ? modes[(n - 1) % modes.Length] : null;
            PerfGpuBerserk.Test(mode);
            mode = PerfGpuBerserk.Mode;
            var before = new List<float>();
            foreach (KeyValuePair<float, float> pair in recent) before.Add(pair.Value);
            string why = null;
            bool ok = false;
            try
            {
                object syringe = Get(player, "syringue");
                bool canInject = (bool)(Get(player, "can_inject") ?? false), canBerserk = (bool)(Get(player, "can_berserk") ?? false);
                if (syringe == null || !canInject || !canBerserk || !(bool)(Get(syringe, "can_berserk") ?? false) || (bool)Get(player, "injected") ||
                    (int)Get(player, "special") != 0 || Playing())
                    why = "busy (can_inject " + canInject + ", can_berserk " + canBerserk + ", injected " + Get(player, "injected") + ", special " +
                          Get(player, "special") + ", berserk_playing " + Playing() + ")";
                else
                {
                    Put(syringe, "drug_quantity", (float)Get(syringe, "drug_max_quantity"));
                    Put(player, "injection_type", "berserk");
                    ok = PerfGpuHeal.Launch(player);
                    if (ok) Put(player, "injected", true);
                    else why = "LaunchInject refused";
                }
            }
            catch (Exception exception)
            {
                why = "failed: " + exception.Message;
            }
            if (!ok)
            {
                Debug.Log("MRB_BERSERK n=" + n + " scene=" + scene + " skipped: " + why);
                nextAt = Time.realtimeSinceStartup + 3f;
                yield break;
            }
            // The injection's animation, then Berserk (Player.Inject -> ActivateBerserk).
            float start = Time.realtimeSinceStartup;
            while (!Playing() && Time.realtimeSinceStartup - start < 6f) yield return null;
            if (!Playing())
            {
                Debug.Log("MRB_BERSERK n=" + n + " scene=" + scene + " no Berserk after the injection");
                yield break;
            }
            var during = new List<float>();
            sink = during;
            float on = Time.realtimeSinceStartup, held = 0f;
            string fx = "fx=-";
            bool looked = false;
            while (Playing() && Time.realtimeSinceStartup - on - held < 30f)
            {
                yield return null;
                if (!looked && Time.realtimeSinceStartup - on - held >= 3f)
                {
                    looked = true;
                    fx = Effects();
                    if (hold > 0f)
                    {
                        float h0 = Time.realtimeSinceStartup;
                        yield return StartCoroutine(Hold(n, scene, mode));
                        held += Time.realtimeSinceStartup - h0;
                    }
                }
            }
            float length = Time.realtimeSinceStartup - on - held;
            var after = new List<float>();
            sink = after;
            float afterStart = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - afterStart < 2f) yield return null;
            sink = null;
            Debug.Log("MRB_BERSERK n=" + n + " mode=" + mode + " scene=" + scene + " before=" + Stats(before) + " berserk=" + Stats(during) + " after=" + Stats(after) +
                      " fps_before=" + Fps(before) + " fps_berserk=" + Fps(during) + " fps_after=" + Fps(after) + " length_s=" + length.ToString("F1", Inv) + " " + fx);
        }

        IEnumerator Hold(int n, string scene, string mode)
        {
            try
            {
                holding = true;
                holdScale = Time.timeScale;
                Time.timeScale = 0f;
                string[] list = modes.Length > 0 ? modes : new[] { mode };
                foreach (string m in list)
                {
                    PerfGpuBerserk.Test(m);
                    for (int i = 0; i < 6; i++) yield return null;
                    string name = "berserk-" + n.ToString("D2") + "-" + m + "-" + scene;
                    DiagShots.Take(name);
                    Debug.Log("MRB_BERSERK hold " + name + " for " + hold.ToString(Inv) + " s");
                    for (float until = Time.realtimeSinceStartup + hold; Time.realtimeSinceStartup < until;) yield return null;
                }
                PerfGpuBerserk.Test(mode);
                for (int i = 0; i < 4; i++) yield return null;
            }
            finally
            {
                EndHold();
            }
        }

        void EndHold()
        {
            if (!holding) return;
            Time.timeScale = holdScale;
            holding = false;
        }

        static string Effects()
        {
            Camera main = PerfCache.MainCamera();
            if (main == null) return "fx=-";
            var names = new List<string>();
            foreach (MonoBehaviour b in main.GetComponents<MonoBehaviour>())
                if (b != null && b.enabled && PerfGpuProbe.IsEffect(b.GetType())) names.Add(b.GetType().Name);
            return "fx=" + (names.Count > 0 ? string.Join("+", names.ToArray()) : "none");
        }
    }
}
