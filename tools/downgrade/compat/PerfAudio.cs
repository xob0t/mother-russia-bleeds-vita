using System;
using System.Collections.Generic;
using UnityEngine;

// Sound crackle on the console (docs/perf.md). FMOD mixes in software on the PS Vita, and the game routes its sounds
// through 28 AudioMixers (SFX Reverb x6, Echo x6, Chorus x6, ParamEQ x5, Flange x4, Distortion x4, a Pitch Shifter
// and more) plus filter components (AudioReverbFilter, AudioLowPassFilter, ...) in 46 scenes and prefabs. When the
// mixer can't fill its buffer in time the output underruns and crackles. These flags find out which part costs:
//   -mrb-audio-dsp <samples>   AudioSettings.Reset with this DSP buffer length (256, 512, 1024, 2048) at startup;
//                              a longer buffer rides out longer stalls of the mixer thread, at more latency
//   -mrb-audio-voices <n>      the real (mixed) voices, the project's 32 by default
//   -mrb-audio-fx off          every 2 s: AudioSources routed to a mixer group play straight to the output instead,
//                              and filter components are turned off (no reverb, echo, chorus, ...: a test, it changes
//                              the sound)
//   -mrb-audio-log             every 10 s, MRB_AUDIO_CENSUS: playing sources, how many go through a mixer, filters on
// MRB_AUDIO lines log the configuration at startup and what changed.
namespace MrbCompat
{
    public class PerfAudio : MonoBehaviour
    {
        static bool fxOff, census;
        static int crowdMode = -1;
        static readonly Dictionary<string, BurstWindow> burstWindows = new Dictionary<string, BurstWindow>(32, StringComparer.Ordinal);
        public static int CrowdDropped;
        float nextFx, nextCensus;
        readonly HashSet<int> rerouted = new HashSet<int>();

        struct BurstWindow
        {
            public float Start;
            public int Count;
        }

        static bool CrowdOn
        {
            get
            {
                if (crowdMode < 0) crowdMode = (Platform.Value("-mrb-audio-crowd") ?? (Platform.Vita ? "on" : "game")) == "on" ? 1 : 0;
                return crowdMode == 1;
            }
        }

        // -mrb-audio-crowd on|game (rewriter PerfCrowdPasses.cs, HookAudioCrowd): throttles simultaneous identical
        // NPC/melee/ground combat SFX (max 2 per 60 ms globally) and drops off-screen NPC SFX (> 4 u past camera edge)
        // to avoid FMOD voice saturation in large riots (2-2, 8-3). Positive allowlist: only AI characters
        // (IA_DEFAULT=4, IA_LIGHT=7, IA_STRONG=8) or melee/body/ground categories (0, 1, 60, 70, 300..595, 800..815)
        // with charName==NONE(6); never touches players (0..3), bosses (5), Mortar (95), Helicopter (90),
        // FlameThrower (94), Machine (85), firearms (200..204), explosives (250..254), Sniper (640), Menu (700),
        // Global (900), Nekro (99), Thunder (670), Decor, or fatalities.
        public static bool SkipPlay(Component owner, string type, int ownerCategory, int forcedCategory, int charName, bool ignorePause)
        {
            if (!CrowdOn || ignorePause || type == null || type.Length == 0) return false;
            if (type.StartsWith("Fatality", StringComparison.Ordinal)) return false;
            int cat = forcedCategory == 0 ? ownerCategory : forcedCategory;
            bool aiChar = charName == 4 || charName == 7 || charName == 8;
            bool meleeOrGround = charName == 6 && (cat == 0 || cat == 1 || cat == 60 || cat == 70 ||
                                                   (cat >= 300 && cat <= 595) || (cat >= 800 && cat <= 815));
            if (!aiChar && !meleeOrGround) return false;

            if ((object)owner != null && owner != null)
            {
                Camera cam = PerfCache.MainCamera();
                if (cam != null && cam.orthographic && cam.isActiveAndEnabled)
                {
                    float halfW = cam.orthographicSize * cam.aspect;
                    float dx = owner.transform.position.x - cam.transform.position.x;
                    if (dx < -(halfW + 4f) || dx > halfW + 4f)
                    {
                        CrowdDropped++;
                        return true;
                    }
                }
            }

            float now = Time.unscaledTime;
            BurstWindow w;
            if (burstWindows.TryGetValue(type, out w) && now - w.Start < 0.06f && now >= w.Start)
            {
                if (w.Count >= 2)
                {
                    CrowdDropped++;
                    return true;
                }
                w.Count++;
                burstWindows[type] = w;
                return false;
            }
            if (burstWindows.Count > 128) burstWindows.Clear();
            burstWindows[type] = new BurstWindow { Start = now, Count = 1 };
            return false;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            try
            {
                AudioConfiguration config = AudioSettings.GetConfiguration();
                Debug.Log("MRB_AUDIO start: " + Describe(config));
                int value;
                bool changed = false;
                if (int.TryParse(Platform.Value("-mrb-audio-dsp") ?? "", out value) && value > 0 && value != config.dspBufferSize)
                {
                    config.dspBufferSize = value;
                    changed = true;
                }
                if (int.TryParse(Platform.Value("-mrb-audio-voices") ?? "", out value) && value > 0 && value != config.numRealVoices)
                {
                    config.numRealVoices = value;
                    changed = true;
                }
                if (changed)
                {
                    bool ok = AudioSettings.Reset(config);
                    Debug.Log("MRB_AUDIO reset (" + ok + "): " + Describe(AudioSettings.GetConfiguration()));
                }
            }
            catch (Exception exception)
            {
                Debug.LogError("MRB_AUDIO settings failed: " + exception);
            }
            fxOff = Platform.Value("-mrb-audio-fx") == "off";
            census = Array.IndexOf(Platform.Args, "-mrb-audio-log") >= 0;
            if (!fxOff && !census) return;
            var host = new GameObject("MrbPerfAudio");
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            host.AddComponent<PerfAudio>();
        }

        static string Describe(AudioConfiguration config)
        {
            int length, buffers;
            AudioSettings.GetDSPBufferSize(out length, out buffers);
            return "dspBufferSize=" + config.dspBufferSize + " (" + length + " x " + buffers + " buffers) sampleRate=" + config.sampleRate +
                   " outputRate=" + AudioSettings.outputSampleRate + " speakerMode=" + config.speakerMode + " realVoices=" + config.numRealVoices +
                   " virtualVoices=" + config.numVirtualVoices;
        }

        static readonly Type[] Filters =
        {
            typeof(AudioReverbFilter), typeof(AudioLowPassFilter), typeof(AudioHighPassFilter), typeof(AudioEchoFilter),
            typeof(AudioChorusFilter), typeof(AudioDistortionFilter), typeof(AudioReverbZone)
        };

        static readonly int costUpdate = PerfCost.Id("PerfAudio.Update");

        void Update()
        {
            long costStart = PerfCost.Start();
            try { UpdateTimed(); }
            finally { PerfCost.Stop(costUpdate, costStart); }
        }

        void UpdateTimed()
        {
            float now = Time.unscaledTime;
            if (fxOff && now >= nextFx)
            {
                nextFx = now + 2f;
                int sources = 0, filters = 0;
                foreach (AudioSource source in FindObjectsOfType<AudioSource>())
                    if (source.outputAudioMixerGroup != null)
                    {
                        source.outputAudioMixerGroup = null;
                        if (rerouted.Add(source.GetInstanceID())) sources++;
                    }
                foreach (Type type in Filters)
                    foreach (UnityEngine.Object o in FindObjectsOfType(type))
                    {
                        var behaviour = o as Behaviour;
                        if (behaviour != null && behaviour.enabled)
                        {
                            behaviour.enabled = false;
                            filters++;
                        }
                    }
                if (sources + filters > 0) Debug.Log("MRB_AUDIO fx off: " + sources + " sources played straight to the output, " + filters + " filters off");
            }
            if (census && now >= nextCensus)
            {
                nextCensus = now + 10f;
                int all = 0, playing = 0, mixed = 0, filtersOn = 0;
                var groups = new Dictionary<string, int>();
                foreach (AudioSource source in FindObjectsOfType<AudioSource>())
                {
                    all++;
                    if (!source.isPlaying) continue;
                    playing++;
                    if (source.outputAudioMixerGroup == null) continue;
                    mixed++;
                    string name = source.outputAudioMixerGroup.audioMixer.name + "/" + source.outputAudioMixerGroup.name;
                    int n;
                    groups.TryGetValue(name, out n);
                    groups[name] = n + 1;
                }
                foreach (Type type in Filters)
                    foreach (UnityEngine.Object o in FindObjectsOfType(type))
                    {
                        var behaviour = o as Behaviour;
                        if (behaviour != null && behaviour.enabled && behaviour.gameObject.activeInHierarchy) filtersOn++;
                    }
                var parts = new List<string>();
                foreach (var pair in groups) parts.Add(pair.Key + "=" + pair.Value);
                Debug.Log("MRB_AUDIO_CENSUS sources=" + all + " playing=" + playing + " through_mixer=" + mixed + " filters_on=" + filtersOn +
                          (parts.Count > 0 ? " groups: " + string.Join(", ", parts.ToArray()) : ""));
            }
        }
    }
}
