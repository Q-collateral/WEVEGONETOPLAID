// "Free memory now": lets go of everything the game and this mod can put together again when it is needed, then has the garbage collector clean everything in one go and hand the free room
// back to Windows. The game stands still for that moment (it says for how long). By a button in the settings, and by itself when the game's memory comes near a limit.
// Let go: squares of the map out of view, spare lists and cost maps of the path finder, remembered numbers of things that are gone, the engine's unused spare memory.
// Not touched: anything that belongs to the game's state, and nothing that would change what happens in it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime;
using System.Text;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    public static class Purge
    {
        public sealed class One { public string why; public double committedBefore, committedAfter, workingBefore, workingAfter, heapBefore, heapAfter, standstillMs; public int squares; public string steps = ""; public double Freed => committedBefore - committedAfter;
            public override string ToString() => $"{why}: {committedBefore:N0} -> {committedAfter:N0} MB in use ({Freed:N0} MB given back), in memory {workingBefore:N0} -> {workingAfter:N0} MB, objects {heapBefore:N0} -> {heapAfter:N0} MB; the game stood still for {standstillMs:N0} ms ({steps}); squares of the map let go {squares:N0}"; }
        public static One last; public static int times; public static double freedAll, stoodAll; static bool asked; static string askedWhy;
        static long lastLook, lastDone; static double lastAfter;

        // from a button or a test: done between two pictures, when no tick is running
        public static void Ask(string why) { asked = true; askedWhy = why; }

        public static double Limit
        {
            get
            {
                var s = PlaidMod.Settings; if (s.purgeAtGb > 0) return s.purgeAtGb * 1024.0; if (s.purgeAtGb < 0) return double.MaxValue;
                try { return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1048576.0 * 0.75; } catch { return double.MaxValue; }
            }
        }

        // every picture
        internal static void Frame()
        {
            LeakFixes.AtMenu(); if (LongEventHandler.ShouldWaitForEvent) return; if (asked) { asked = false; try { Now(askedWhy); } catch (Exception e) { Log.Warning("[Gone to Plaid] Freeing memory: " + e); } return; }
            if (Current.ProgramState != ProgramState.Playing || !Optimizations.Applied) return; long now = Stopwatch.GetTimestamp(); if (now - lastLook < 5 * Stopwatch.Frequency) return; lastLook = now;
            var (c, _, _) = Benchmark.PeakMemory.Now(); double limit = Limit; if (c < limit) return;
            // not again and again: only if it is five minutes ago and at least a twentieth more than what was left over then
            if (lastDone != 0 && (now - lastDone < 300 * Stopwatch.Frequency || c < lastAfter * 1.05)) return;
            // Packing a heap of 30 GB stands still for 9 to 11 s. When nearly all of it is in use that gives next to nothing back (29 December: 1.4 GB and 0.4 GB of 50), so the game only stands still when there is something to gain; otherwise only what can be put together again is let go.
            try { double gain = Gain(); if (gain < Math.Max(3072, c * 0.1)) { LetGoSoft(); lastDone = now; lastAfter = c; soft++; Log.Message($"[Gone to Plaid] Memory near the limit of {limit / 1024:0.#} GB ({c:N0} MB in use), but nearly all of it is needed: a clean-up would give back about {gain:N0} MB, so the game isn't stopped for it."); return; } } catch (Exception e) { Log.Warning("[Gone to Plaid] Freeing memory: " + e); return; }
            try { Now($"by itself, near the limit of {limit / 1024:0.#} GB"); Log.Message("[Gone to Plaid] Freed memory " + last); } catch (Exception e) { Log.Warning("[Gone to Plaid] Freeing memory: " + e); }
        }

        // what a clean-up could give back, in MB: gaps and room held but empty, as of the last clean-up of the whole heap
        public static int soft;
        static double Gain() { var i = GC.GetGCMemoryInfo(GCKind.Any); return (Math.Max(0, i.FragmentedBytes) + Math.Max(0, i.TotalCommittedBytes - i.HeapSizeBytes)) / 1048576.0; }
        static void LetGoSoft() { if (Current.ProgramState == ProgramState.Playing && Find.Maps != null) foreach (var m in Find.Maps) try { MapPieces.LetGoNow(m.mapDrawer, m == Find.CurrentMap); } catch { } try { PathMemory.LessSoon(); CostMaps.LessSoon(); } catch { } }

        public static One Now(string why)
        {
            var o = new One { why = why }; (o.committedBefore, o.workingBefore, o.heapBefore) = Benchmark.PeakMemory.Now(); var t = Stopwatch.StartNew(); double at = 0; var sb = new StringBuilder(); void Step(string n) { double e = t.Elapsed.TotalMilliseconds; if (e - at >= 1) sb.Append(sb.Length > 0 ? ", " : "").Append($"{n} {e - at:N0} ms"); at = e; }
            if (Current.ProgramState == ProgramState.Playing && Find.Maps != null)
            {
                foreach (var m in Find.Maps) { try { o.squares += MapPieces.LetGoNow(m.mapDrawer, m == Find.CurrentMap); } catch (Exception e) { sb.Append($"squares: {e.Message}; "); } } Step("squares");
                try { PathMemory.LessSoon(); CostMaps.LessSoon(); } catch { }
                try { StatCacheFixes.Sweep("free memory"); } catch { } Step("remembered numbers");
            }
            try { PlayWindow.End(); } catch { }
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce; GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true); Step("clean-up"); GC.WaitForPendingFinalizers(); Step("after it");
            // (on a big heap the second one stood still for 13.5 s and gave nothing back)
            if (o.heapBefore < 4096) { GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true); Step("second clean-up"); }
            o.standstillMs = t.Elapsed.TotalMilliseconds; o.steps = sb.ToString(); (o.committedAfter, o.workingAfter, o.heapAfter) = Benchmark.PeakMemory.Now(); last = o; times++; freedAll += o.Freed; stoodAll += o.standstillMs; lastDone = Stopwatch.GetTimestamp(); lastAfter = o.committedAfter; return o;
        }
        [HarmonyPatch(typeof(Root), nameof(Root.Update))]
        static class Patch_Frame { static void Postfix() => Frame(); }
        public static string Report() => times == 0 ? "" : $"memory freed {times} times, {freedAll:N0} MB in all, the game stood still for {stoodAll:N0} ms; last: {last}";
    }
}
