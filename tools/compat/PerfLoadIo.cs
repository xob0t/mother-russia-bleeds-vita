using System;
using System.Collections;
using System.IO;
using UnityEngine;

// -mrb-load-iotest (docs/loading.md): how fast the player can read its own data files, 3 s after the start, on the
// main thread (the menu stalls while it runs, some seconds). Files of scenes not loaded yet, so no cache helps:
//   MRB_IOTEST seq <file> block=<KB> mb=<MB read> ms= mb_s=      sequential reads
//   MRB_IOTEST random <file> block=<KB> reads=<n> ms= ms_each=      reads at spread-out offsets
// The data folder is Application.dataPath (app0:Media on the PS Vita).
namespace MrbCompat
{
    public static class PerfLoadIo
    {
        internal static IEnumerator Run()
        {
            yield return new WaitForSeconds(3f);
            string folder = Application.dataPath;
            PerfLoad.Line("iotest data folder " + folder);
            Sequential(folder, "sharedassets28.assets.resS", 1024, 24);
            yield return null;
            Sequential(folder, "sharedassets7.assets.resS", 256, 16);
            yield return null;
            Sequential(folder, "sharedassets16.assets.resS", 64, 12);
            yield return null;
            Sequential(folder, "sharedassets22.assets.resS", 16, 6);
            yield return null;
            Random(folder, "sharedassets1.assets.resS", 16, 200);
            yield return null;
            Random(folder, "sharedassets13.assets.resS", 128, 60);
        }

        static void Sequential(string folder, string name, int blockKb, int maxMb)
        {
            try
            {
                var buffer = new byte[blockKb * 1024];
                long limit = (long)maxMb << 20, read = 0;
                double start = PerfLoad.Now;
                using (var stream = new FileStream(Path.Combine(folder, name), FileMode.Open, FileAccess.Read, FileShare.Read, 4096))
                {
                    int got;
                    while (read < limit && (got = stream.Read(buffer, 0, buffer.Length)) > 0) read += got;
                }
                double ms = PerfLoad.Now - start;
                Debug.Log("MRB_IOTEST seq " + name + " block=" + blockKb + " mb=" + PerfLoad.F(read / 1048576.0, 1) + " ms=" + PerfLoad.Ms(ms) +
                          " mb_s=" + PerfLoad.F(read / 1048576.0 / Math.Max(ms, 1) * 1000.0, 2));
            }
            catch (Exception exception)
            {
                Debug.Log("MRB_IOTEST seq " + name + " failed: " + exception.GetType().Name + ": " + exception.Message);
            }
        }

        static void Random(string folder, string name, int blockKb, int reads)
        {
            try
            {
                var buffer = new byte[blockKb * 1024];
                double start = PerfLoad.Now;
                using (var stream = new FileStream(Path.Combine(folder, name), FileMode.Open, FileAccess.Read, FileShare.Read, 4096))
                {
                    long span = Math.Max(1, stream.Length - buffer.Length);
                    for (int i = 0; i < reads; i++)
                    {
                        // Spread over the file, out of order (a stride that isn't a divisor of the count).
                        stream.Position = (long)((i * 37L % reads) * (span / (double)reads));
                        stream.Read(buffer, 0, buffer.Length);
                    }
                }
                double ms = PerfLoad.Now - start;
                Debug.Log("MRB_IOTEST random " + name + " block=" + blockKb + " reads=" + reads + " ms=" + PerfLoad.Ms(ms) + " ms_each=" + PerfLoad.F(ms / reads, 2));
            }
            catch (Exception exception)
            {
                Debug.Log("MRB_IOTEST random " + name + " failed: " + exception.GetType().Name + ": " + exception.Message);
            }
        }
    }
}
