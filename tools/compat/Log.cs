using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

// The player's log on the PS Vita, where Unity's log goes only to a development kit's console: every message
// goes to ux0:data/MRB/log.txt (the run before in log.prev.txt), which Vita3K's tests read back from its ux0.
// Errors and exceptions carry their stack traces; a message repeated back to back is one line with a count;
// nothing more is written once the file reaches MaxBytes, so an error every frame can't fill the card.
// A thread of its own writes and flushes the lines (a write to the memory card can take seconds, and the
// main thread logs), at least every FlushMs; a crash loses at most that much. A write that fails (the card not back
// yet after a resume, say) is tried again with the file reopened, every second for up to a minute, before the log
// gives up.
// Installed before the first scene loads, from MrbCompat itself: nothing in the game calls it.
namespace MrbCompat
{
    public static class Log
    {
        const long MaxBytes = 8 << 20;
        const int FlushMs = 500;
        const int RetrySeconds = 60;

        static readonly object gate = new object();
        static readonly Queue<string> pending = new Queue<string>();
        static StreamWriter writer;
        static string last;
        static int repeats;
        static long written;
        static bool full, stopped;
        static long dropped;  // lines received after the writer stopped
        static string path;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            if (!Platform.Vita || writer != null) return;
            try
            {
                string folder = Platform.Folder();
                path = folder + "/log.txt";
                string previous = folder + "/log.prev.txt";
                if (File.Exists(path))
                {
                    if (File.Exists(previous)) File.Delete(previous);
                    File.Move(path, previous);
                }
                writer = new StreamWriter(path, false, new UTF8Encoding(false));
                writer.WriteLine("Mother Russia Bleeds, Unity " + Application.unityVersion + ", " + Application.platform +
                                 ", started " + DateTime.Now.ToString("s") + ", args: " + string.Join(" ", Platform.Args));
                writer.Flush();
                new Thread(WriteLines) { IsBackground = true, Name = "MrbLog" }.Start();
                Application.logMessageReceivedThreaded += Received;
            }
            catch (Exception exception)
            {
                writer = null;
                Debug.LogWarning("MrbCompat: no log file in " + Platform.DataFolder + ": " + exception.Message);
            }
        }

        static void Received(string message, string stack, LogType type)
        {
            string entry = type == LogType.Log || type == LogType.Warning
                ? (type == LogType.Warning ? "Warning: " : "") + message
                : type + ": " + message + "\n" + stack;
            lock (gate)
            {
                if (stopped)
                {
                    dropped++;
                    return;
                }
                if (full) return;
                if (entry == last)
                {
                    repeats++;
                    return;
                }
                if (repeats > 0) Queue("  (the line above " + repeats + " more times)");
                last = entry;
                repeats = 0;
                Queue(Time.realtimeSinceStartup.ToString("F2") + " " + entry.TrimEnd());
            }
        }

        // Under gate.
        static void Queue(string line)
        {
            written += line.Length + 1;
            if (written > MaxBytes)
            {
                full = true;
                line = "(log full)";
            }
            pending.Enqueue(line);
            Monitor.Pulse(gate);
        }

        static void WriteLines()
        {
            var lines = new List<string>();
            while (true)
            {
                lock (gate)
                {
                    if (pending.Count == 0) Monitor.Wait(gate, FlushMs);
                    lines.AddRange(pending);
                    pending.Clear();
                }
                if (lines.Count == 0) continue;
                if (!Write(lines))
                {
                    // The card is gone or full: nothing left to report to. Stop queuing (Received counts the lines).
                    lock (gate)
                    {
                        stopped = true;
                        pending.Clear();
                    }
                    return;
                }
                lines.Clear();
            }
        }

        // Writes the lines, reopening the file and trying again for up to RetrySeconds after a failure.
        static bool Write(List<string> lines)
        {
            string failure = null;
            for (int attempt = 0; attempt <= RetrySeconds; attempt++)
            {
                try
                {
                    if (writer == null) writer = new StreamWriter(path, true, new UTF8Encoding(false));
                    if (failure != null) writer.WriteLine("(log: a write failed, " + failure + "; written again after " + attempt + " s)");
                    foreach (string line in lines) writer.WriteLine(line);
                    writer.Flush();
                    return true;
                }
                catch (Exception exception)
                {
                    if (failure == null) failure = exception.GetType().Name + ": " + exception.Message;
                    try { if (writer != null) writer.Dispose(); }
                    catch (Exception) { }
                    writer = null;
                    Thread.Sleep(1000);
                }
            }
            return false;
        }
    }
}
