using System;
using System.IO;
using System.Threading;

// Shared background reader for ux0:data/MRB/perf.txt and ux0:data/MRB/lights.txt on the PS Vita.
// Previously seven compat MonoBehaviours each called File.Exists / File.ReadAllText on the main thread every
// 2 s, causing 25-45 ms frame spikes from synchronous memory-card I/O even when neither file existed.
// A single low-priority background thread polls both files every 2 s and publishes the latest strings for the
// main thread to read with zero I/O cost.
namespace MrbCompat
{
    public static class PerfLive
    {
        static volatile string perfText = "";
        static volatile string lightsText = "";
        static volatile bool started;
        static readonly object gate = new object();

        public static string PerfText()
        {
            if (!Platform.Vita) return "";
            EnsureStarted();
            return perfText;
        }

        public static string LightsText()
        {
            if (!Platform.Vita) return "";
            EnsureStarted();
            return lightsText;
        }

        static void EnsureStarted()
        {
            if (started) return;
            lock (gate)
            {
                if (started) return;
                started = true;
                string folder = Platform.DataFolder;
                // Read once at start so initial live files (if present) apply immediately.
                perfText = ReadSafe(folder + "/perf.txt", false);
                lightsText = ReadSafe(folder + "/lights.txt", true);
                var thread = new Thread(() => PollLoop(folder))
                {
                    Name = "MrbPerfLive",
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal,
                };
                thread.Start();
            }
        }

        static void PollLoop(string folder)
        {
            string perfPath = folder + "/perf.txt";
            string lightsPath = folder + "/lights.txt";
            while (true)
            {
                Thread.Sleep(2000);
                perfText = ReadSafe(perfPath, false);
                lightsText = ReadSafe(lightsPath, true);
            }
        }

        static string ReadSafe(string path, bool trim)
        {
            try
            {
                if (!File.Exists(path)) return "";
                string text = File.ReadAllText(path);
                return trim ? text.Trim() : text;
            }
            catch (Exception)
            {
                return "";
            }
        }
    }
}
