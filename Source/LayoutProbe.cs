using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // How the game's objects lie in memory and what reaching them costs: for the lists the game walks most, how far
    // each object is from the one before it (next to it, in the same 4 KB page, or elsewhere), the time to read one
    // field of each with the CPU's caches emptied first, and the same values read from one packed array. For pawns,
    // how far their parts are from the pawn itself. Paused, nothing is changed.
    public static class LayoutProbe
    {
        static long Addr(object o) => (long)Unsafe.As<object, IntPtr>(ref o);
        static int[] flush; static long sink;
        static void EmptyCaches() { flush ??= new int[48 << 20]; long s = 0; for (int i = 0; i < flush.Length; i += 16) { flush[i]++; s += flush[i]; } sink += s; }

        static string Walk(string what, List<Thing> l)
        {
            int n = l.Count; if (n < 100) return "";
            long line = 0, page = 0, big = 0; var gaps = new long[n - 1];
            long before = Addr(l[0]);
            for (int i = 1; i < n; i++)
            {
                long a = Addr(l[i]), d = Math.Abs(a - before); before = a; gaps[i - 1] = d;
                if (d <= 512) line++; else if (d <= 4096) page++; else if (d <= 2 << 20) big++;
            }
            Array.Sort(gaps);
            var packed = new int[n]; for (int i = 0; i < n; i++) packed[i] = l[i].Position.x;
            double Best(Func<long> f) { double b = double.MaxValue; for (int r = 0; r < 3; r++) { EmptyCaches(); long t = Stopwatch.GetTimestamp(); sink += f(); b = Math.Min(b, (Stopwatch.GetTimestamp() - t) * 1e9 / Stopwatch.Frequency / n); } return b; }
            double obj = Best(() => { long s = 0; for (int i = 0; i < l.Count; i++) s += l[i].Position.x; return s; });
            double def = Best(() => { long s = 0; for (int i = 0; i < l.Count; i++) s += (int)l[i].def.category; return s; });
            double pack = Best(() => { long s = 0; for (int i = 0; i < packed.Length; i++) s += packed[i]; return s; });
            double pc = 100.0 / (n - 1);
            return $"        {what}: {n:N0} objects; from one to the next: {line * pc:0}% right beside it, {page * pc:0}% within 4 KB, {big * pc:0}% within 2 MB, {(n - 1 - line - page - big) * pc:0}% farther (middle {gaps[gaps.Length / 2]:N0} bytes); reading a position {obj:0.0} ns each, a kind {def:0.0} ns, positions from a packed array {pack:0.00} ns\n";
        }

        static string Parts(List<Thing> pawns)
        {
            var names = new (string n, Func<Pawn, object> f)[] { ("health", p => p.health), ("health's list of injuries", p => p.health?.hediffSet?.hediffs), ("needs", p => p.needs), ("food need", p => p.needs?.food), ("mind", p => p.mindState), ("jobs", p => p.jobs), ("walking", p => p.pather), ("stance", p => p.stances), ("age", p => p.ageTracker), ("relations", p => p.relations) };
            var bits = new List<string>();
            foreach (var (n, f) in names)
            {
                int near = 0, page = 0, all = 0; var d = new List<long>();
                foreach (var t in pawns) if (t is Pawn p) { var o = f(p); if (o == null) continue; long g = Math.Abs(Addr(o) - Addr(p)); all++; d.Add(g); if (g <= 4096) near++; else if (g <= 2 << 20) page++; }
                if (all == 0) continue; d.Sort();
                bits.Add($"{n} {near * 100.0 / all:0}% within 4 KB, {page * 100.0 / all:0}% within 2 MB (middle {d[d.Count / 2]:N0} bytes)");
            }
            return "        a pawn's parts, from the pawn: " + string.Join("; ", bits) + "\n";
        }

        public static string Take(Map map)
        {
            try
            {
                var sb = new StringBuilder();
                var pawns = map.mapPawns.AllPawnsSpawned.Select(p => (Thing)p).ToList();
                var plants = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant);
                var rows = new List<Thing>(); var random = new List<Thing>();
                var grid = map.thingGrid; var size = map.Size;
                int z0 = size.z / 2 - 100, x0 = size.x / 2 - 250;
                for (int z = Math.Max(0, z0); z < Math.Min(size.z, z0 + 200); z++) for (int x = Math.Max(0, x0); x < Math.Min(size.x, x0 + 500); x++) rows.AddRange(grid.ThingsListAtFast(new IntVec3(x, 0, z)));
                var r = new Random(1); for (int i = 0; i < 100000; i++) random.AddRange(grid.ThingsListAtFast(new IntVec3(r.Next(size.x), 0, r.Next(size.z))));
                sb.Append(Walk("pawns, in the map's list", pawns));
                sb.Append(Walk("all things, in the map's list", map.listerThings.AllThings));
                sb.Append(Walk("plants, in the map's list", plants));
                sb.Append(Walk("things cell by cell along rows, 500 x 200 cells", rows));
                sb.Append(Walk("things of random cells", random));
                sb.Append(Parts(pawns));
                flush = null;
                return sb.ToString();
            }
            catch (Exception e) { flush = null; return "        layout: failed, " + e.Message + "\n"; }
        }
    }
}
