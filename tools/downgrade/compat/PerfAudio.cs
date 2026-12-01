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
        float nextFx, nextCensus;
        readonly HashSet<int> rerouted = new HashSet<int>();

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
