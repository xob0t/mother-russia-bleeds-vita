// Mother Russia Bleeds' part of Diag (kit:compat/Diag.cs): installs kit PowerWatch, Clock, and Gc.
namespace MrbCompat
{
    public partial class Diag
    {
        static partial void PortAllocated(ref long bytes)
        {
            bytes = Gc.Allocated();
        }

        static partial void PortFlags()
        {
            // MRB's DiagHeartbeat owns -mrb-heartbeat (MRB_HB) and -mrb-quit-after; disable kit Diag's duplicates
            // so perf runs don't pay for two heartbeat scene scans or race on quit.
            heartbeat = 0f;
            quitAfter = -1f;
            // MRB's DiagShots handles 1-arg "-mrb-shots <s>" (writing to ux0:data/mrb/shots/t<sec>-<scene>.png).
            // When no 2nd path/name word follows (or the next token is another flag), disable kit Diag's series shots;
            // when a bare folder-style stem is given ("-mrb-shots 20 shot"), direct it into ux0:data/mrb/shots/ so
            // drive.py fetches it automatically.
            if (shotsPrefix == null || shotsPrefix.StartsWith("-"))
                shotsEvery = -1f;
            else if (Platform.Vita && shotsPrefix.IndexOf('/') < 0 && shotsPrefix.IndexOf(':') < 0)
            {
                string dir = ProbeFiles.Folder + "/shots";
                System.IO.Directory.CreateDirectory(dir);
                shotsPrefix = dir + "/" + shotsPrefix;
            }
            if (shotPath != null && Platform.Vita && shotPath.IndexOf('/') < 0 && shotPath.IndexOf(':') < 0)
            {
                string dir = ProbeFiles.Folder + "/shots";
                System.IO.Directory.CreateDirectory(dir);
                shotPath = dir + "/" + (shotPath.EndsWith(".png", System.StringComparison.OrdinalIgnoreCase) ? shotPath : shotPath + ".png");
            }
        }

        static partial void PortModules()
        {
            UnityEngine.Debug.Log("MRB_DIAG runtime: gfxMT=" + UnityEngine.SystemInfo.graphicsMultiThreaded +
                                  " autoSync2D=" + UnityEngine.Physics2D.autoSyncTransforms +
                                  " cpuCount=" + UnityEngine.SystemInfo.processorCount);
            // Keep Physics2D.autoSyncTransforms at Unity's default (true, matching Unity 5.3) so combat queries
            // after Transform.position writes (e.g. hit recoil) never read stale collider positions.
            // Opt-in "-mrb-autosync off" remains available for A/B measurements.
            string autoSync = Platform.Value("-mrb-autosync") ?? "game";
            if (autoSync == "off")
            {
                UnityEngine.Physics2D.autoSyncTransforms = false;
                UnityEngine.Debug.Log("MRB_DIAG autoSync2D -> False");
            }
            Guard("PowerWatch", PowerWatch.Install);
            Guard("Clock", Clock.Install);
            Guard("Trophies", Trophies.Install);
            Guard("Gc", Gc.Install);
            Guard("Phases", () => Phases.Install(args));
        }

        int loopFrames;
        float loopLast;

        partial void PortUpdate(float now)
        {
            loopFrames++;
            if (loopLast == 0f) { loopLast = now; return; }
            if (now - loopLast >= 2f)
            {
                string report = Phases.Report(loopFrames);
                if (report != null) UnityEngine.Debug.Log(report);
                loopFrames = 0;
                loopLast = now;
            }
        }
    }
}
