using System;
using System.Diagnostics;
using System.Runtime;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    /// <summary>
    /// Making a map leaves the .NET heap full of gaps: big grids are made and dropped all through generation (on a 16-level
    /// 1000x1000 map, hundreds of GB over the whole run). The heap keeps that memory, so the game holds on to many GB it no
    /// longer uses. When generation is over and the load has finished, one full collection packs the heap and gives the
    /// unused memory back to Windows. It only runs when at least 1 GB would come back, and takes a second or two on a
    /// normal map (more on a huge one), once, before the game starts.
    /// </summary>
    [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateMap))]
    internal static class MemoryTrim
    {
        static bool On => PlaidMod.Settings == null || PlaidMod.Settings.trimMemoryAfterMapGen;
        static bool queued;
        public static int runs, skipped, later; public static long freed; public static double ms; public static string last = "";

        [HarmonyPriority(Priority.Last - 1)]
        static void Postfix(Map __result)
        {
            if (!On || __result == null || queued) return;
            queued = true;
            bool big = Big(__result); try { LongEventHandler.ExecuteWhenFinished(() => Trim(big)); } catch { queued = false; }
        }

        // (what is no longer used is only known after a clean-up of the whole heap. If there was none since the save was read, there seemed to be nothing to give back: on a map of 1300 x 20,832 it was several GB, 29 December)
        internal static bool Big(Map m) { try { return m != null && (long)m.Size.x * m.Size.z >= 4_000_000; } catch { return false; } }
        internal static void Trim(bool sure = false)
        {
            queued = false;
            try
            {
                var gi = GC.GetGCMemoryInfo();
                long spare = gi.FragmentedBytes + Math.Max(0, gi.TotalCommittedBytes - gi.HeapSizeBytes);
                if (!sure && spare < (1L << 30)) { skipped++; last = $"not needed after the last map (only {spare / (double)(1L << 30):0.0} GB to give back)"; return; }
                // (packing a heap of 33 GB stood still for 16 to 19 s on a 7000 x 7000 map to give back 7 GB. On a big heap that is only done when memory is short; otherwise what is no longer used is found in the background while the game goes on, and used again)
                double used = gi.HeapSizeBytes / (double)(1L << 30), left = gi.TotalAvailableMemoryBytes > 0 ? 1 - gi.MemoryLoadBytes / (double)gi.TotalAvailableMemoryBytes : 0;
                if (!sure && used > 4 && left > 0.25) { var sb = Stopwatch.StartNew(); GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, false, false); later++; last = $"left to a clean-up in the background after the last map ({used:0.0} GB in use, {spare / (double)(1L << 30):0.0} GB to give back, {left * 100:0}% of the memory free; {sb.Elapsed.TotalMilliseconds:0} ms)"; Log.Message("[Gone to Plaid] Memory after map generation: " + last + "."); return; }
                long before = Committed();
                var sw = Stopwatch.StartNew();
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
                sw.Stop();
                long after = Committed();
                runs++; ms += sw.Elapsed.TotalMilliseconds; freed += Math.Max(0, before - after);
                last = $"after the last map: {Gb(before)} -> {Gb(after)} committed, {sw.Elapsed.TotalSeconds:0.0} s";
                Log.Message("[Gone to Plaid] Gave unused memory back after a map was made or loaded: " + last + ".");
            }
            catch (Exception e) { last = "failed: " + e.Message; Log.Warning("[Gone to Plaid] Could not give memory back after map generation: " + e.Message); }
        }

        static long Committed() { try { using var p = Process.GetCurrentProcess(); return p.PrivateMemorySize64; } catch { return GC.GetGCMemoryInfo().TotalCommittedBytes; } }
        static string Gb(long b) => (b / (double)(1L << 30)).ToString("0.0") + " GB";

        public static string Summary() => runs + skipped + later == 0 ? "memory given back after map generation: not yet this session"
            : $"memory given back after map generation: {runs} times, {Gb(freed)} in all, {ms / 1000:0.0} s; {last}";
    }
}
