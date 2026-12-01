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
            Guard("PowerWatch", PowerWatch.Install);
            Guard("Clock", Clock.Install);
            Guard("Gc", Gc.Install);
        }
    }
}
