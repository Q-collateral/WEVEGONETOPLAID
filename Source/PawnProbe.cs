using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using RimWorld;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // What one small question costs in the running game, asked of all pawns on the map (and of plants, which are never in
    // the tree): the same questions with the game untouched, with changed methods, and with the tree. The best of many
    // rounds, after enough rounds for the runtime to have made its fastest code.
    public static class PawnProbe
    {
        [MethodImpl(MethodImplOptions.NoInlining)] static int Spawned(Pawn[] p) { int n = 0; foreach (var x in p) if (x.Spawned) n++; return n; }
        [MethodImpl(MethodImplOptions.NoInlining)] static int Position(Pawn[] p) { int n = 0; foreach (var x in p) n += x.Position.x; return n; }
        [MethodImpl(MethodImplOptions.NoInlining)] static int Downed(Pawn[] p) { int n = 0; foreach (var x in p) if (x.Downed) n++; return n; }
        [MethodImpl(MethodImplOptions.NoInlining)] static int Dead(Pawn[] p) { int n = 0; foreach (var x in p) if (x.Dead) n++; return n; }
        [MethodImpl(MethodImplOptions.NoInlining)] static int CurJob(Pawn[] p) { int n = 0; foreach (var x in p) if (x.CurJob != null) n++; return n; }
        [MethodImpl(MethodImplOptions.NoInlining)] static int Mental(Pawn[] p) { int n = 0; foreach (var x in p) if (x.InMentalState) n++; return n; }
        [MethodImpl(MethodImplOptions.NoInlining)] static int Drafted(Pawn[] p) { int n = 0; foreach (var x in p) if (x.Drafted) n++; return n; }
        [MethodImpl(MethodImplOptions.NoInlining)] static int Level(Need[] p) { double n = 0; foreach (var x in p) n += x.CurLevel; return (int)n; }
        [MethodImpl(MethodImplOptions.NoInlining)] static int Where(Thing[] p) { int n = 0; foreach (var x in p) n += x.Position.x; return n; }
        [MethodImpl(MethodImplOptions.NoInlining)] static int Points(Thing[] p) { int n = 0; foreach (var x in p) n += x.HitPoints; return n; }
        static long sink; static readonly List<string> names = new List<string>(); static readonly List<(string state, Dictionary<string, double> ns)> all = new List<(string, Dictionary<string, double>)>();

        public static void Reset() { all.Clear(); names.Clear(); }
        public static void Run(Map map, string state)
        {
            try
            {
                var ps = map.mapPawns.AllPawnsSpawned.ToArray(); var ns = ps.Select(p => (Need)p.needs?.food).Where(n => n != null).ToArray(); var th = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant).Take(20000).ToArray();
                var r = new Dictionary<string, double>(); if (ps.Length == 0) return;
                void Ask(string name, Func<int> f, int count)
                {
                    if (count == 0) return; if (!names.Contains(name)) names.Add(name);
                    // the runtime makes its fast version of a method only after many calls and a pause, in the background
                    for (int w = 0; w < 4; w++) { for (int k = 0; k < 60; k++) sink += f(); System.Threading.Thread.Sleep(w == 0 ? 400 : 150); }
                    int turns = Math.Max(1, 40000 / count); double best = double.MaxValue;
                    for (int k = 0; k < 50; k++) { long t = Stopwatch.GetTimestamp(); for (int i = 0; i < turns; i++) sink += f(); best = Math.Min(best, (Stopwatch.GetTimestamp() - t) * 1e9 / Stopwatch.Frequency / turns / count); }
                    r[name] = best;
                }
                Ask("position", () => Position(ps), ps.Length); Ask("on the map", () => Spawned(ps), ps.Length); Ask("downed", () => Downed(ps), ps.Length); Ask("dead", () => Dead(ps), ps.Length); Ask("its job", () => CurJob(ps), ps.Length); Ask("mental state", () => Mental(ps), ps.Length);
                Ask("drafted", () => Drafted(ps), ps.Length); Ask("food level", () => Level(ns), ns.Length); Ask("a plant's position", () => Where(th), th.Length); Ask("a plant's hit points", () => Points(th), th.Length);
                all.Add((state, r));
            }
            catch (Exception e) { PawnTableLog.Line("asking small questions: " + e); }
        }
        public static string Report()
        {
            if (all.Count == 0) return "";
            var sb = new StringBuilder("      ONE SMALL QUESTION, ns (best of 50 rounds over all pawns):\n        " + "".PadRight(34)); foreach (var n in names) sb.Append(n.PadLeft(n.Length + 2)); sb.AppendLine();
            foreach (var (state, r) in all) { sb.Append("        " + state.PadRight(34)); foreach (var n in names) sb.Append((r.TryGetValue(n, out double v) ? v.ToString("0.00") : "-").PadLeft(n.Length + 2)); sb.AppendLine(); }
            return sb.ToString() + (sink == 1 ? " " : "");
        }
    }
}
