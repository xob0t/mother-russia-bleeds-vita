using System;
using System.Reflection;
using UnityEngine;

// The PS Vita keeps 26 MB of physically contiguous memory for video playback, which this game never uses there
// (its splash movies are skipped: docs/code.md). Before the first scene loads, the memory goes to the heap through
// PSVitaVideoPlayer.TransferMemToHeap(), called by the game assembly's MrbVitaMemory (rewriter/VitaMemoryPasses.cs,
// AddFmvTransfer: a direct call the player build's stripping keeps). docs/memory.md counts on it.
// After the first scene loads (when MrbCompat.Log copies lines to ux0:data/MRB/log.txt) one line says what moved:
//   MRB_MEM transferred FMV memory to heap (returned True): free main 314.1 -> 340.1 MB, phys 26.0 -> 0.0 MB
//   -mrb-fmv keep    leave the video memory where it is (to compare)
// Off the PS Vita: nothing.
namespace MrbCompat
{
    public static class VitaMemory
    {
        static string report;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Transfer()
        {
            if (!Platform.Vita || report != null) return;
            try
            {
                if (Platform.Value("-mrb-fmv") == "keep")
                {
                    report = "MRB_MEM FMV memory kept (-mrb-fmv keep): free main " + Mb(DiagHeartbeat.Free(0)) + " MB, phys " + Mb(DiagHeartbeat.Free(2)) + " MB";
                    return;
                }
                MethodInfo transfer = null;
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type holder = assembly.GetType("MrbVitaMemory", false);
                    if (holder == null) continue;
                    transfer = holder.GetMethod("TransferMemToHeap", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                    if (transfer != null) break;
                }
                if (transfer == null)
                {
                    report = "MRB_MEM no MrbVitaMemory in the game assembly: FMV memory not transferred";
                    return;
                }
                long main = DiagHeartbeat.Free(0), phys = DiagHeartbeat.Free(2);
                object returned = transfer.Invoke(null, null);
                report = "MRB_MEM transferred FMV memory to heap (returned " + returned + "): free main " + Mb(main) + " -> " +
                         Mb(DiagHeartbeat.Free(0)) + " MB, phys " + Mb(phys) + " -> " + Mb(DiagHeartbeat.Free(2)) + " MB";
            }
            catch (Exception exception)
            {
                report = "MRB_MEM FMV memory transfer failed: " + exception;
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Report()
        {
            if (report == null) return;
            if (report.Contains("failed") || report.Contains("no MrbVitaMemory")) Debug.LogWarning(report);
            else Debug.Log(report);
        }

        static string Mb(long bytes)
        {
            return DiagHeartbeat.Mb(bytes);
        }
    }
}
