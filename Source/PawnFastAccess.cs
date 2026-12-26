using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // PawnAccess for the tree with short ways: the questions of a few whole ticks, noted down while the game ran, are asked
    // again in the same order, first of the tree (with the very instructions that stand in the game's code), then, with all
    // values back in the pawns, of the pawns' own fields. A jump over links is one question of the tree and several reads of the pawns.
    public static class PawnFastAccess
    {
        const int Room = 10000000;
        public static void Ready() { if (PawnFast.recRow.Length < Room) { PawnFast.recRow = new int[Room]; PawnFast.recSite = new int[Room]; } PawnFast.recN = PawnFast.recTicks = 0; }
        public static void Forget() { PawnFast.Rec = false; PawnFast.recRow = Array.Empty<int>(); PawnFast.recSite = Array.Empty<int>(); PawnFast.recN = PawnFast.recTicks = 0; }
        static PawnAccess.Get Tree(int[] links, int fact)
        {
            var d = PawnAccess.Dm("short way", typeof(long)); var g = d.GetILGenerator(); var w = new PawnFast.Writer(g); w.Get(links, fact, false); g.Emit(OpCodes.Ldarg_0); PawnAccess.Lay(w.r, g); PawnAccess.Digest(g, PawnFast.cols[fact].f.FieldType); return (PawnAccess.Get)d.CreateDelegate(typeof(PawnAccess.Get));
        }
        static PawnAccess.Get Own(int[] links, int fact)
        {
            var d = PawnAccess.Dm("own way", typeof(long)); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); foreach (int k in links) g.Emit(OpCodes.Ldfld, PawnFast.cols[k].f); g.Emit(OpCodes.Ldfld, PawnFast.cols[fact].f); PawnAccess.Digest(g, PawnFast.cols[fact].f.FieldType); return (PawnAccess.Get)d.CreateDelegate(typeof(PawnAccess.Get));
        }
        static PawnAccess.Get Nothing() { var d = PawnAccess.Dm("nothing", typeof(long)); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Conv_U); g.Emit(OpCodes.Conv_U8); g.Emit(OpCodes.Ret); return (PawnAccess.Get)d.CreateDelegate(typeof(PawnAccess.Get)); }

        sealed class Set { public string kind, name; public object[] o; public int[] f; public int reads; public double tree = 1e18, own = 1e18, zero = 1e18; public double T => Math.Max(0, tree - zero); public double O => Math.Max(0, own - zero); }
        static string N(FieldInfo f) => f.DeclaringType.Name + "." + f.Name;
        // measures, and puts the values back into the pawns on the way (the tree is over after this)
        public static string Measure()
        {
            var clock = Stopwatch.StartNew(); PawnFast.Count = PawnFast.Rec = false;
            try
            {
                int all = Math.Min(PawnFast.recN, PawnFast.recRow.Length); if (all == 0) { PawnFast.End(); return "      GETTING AT THE DATA: nothing was noted down\n"; }
                var cols = PawnFast.cols; var sites = PawnFast.sites; int T = Math.Max(1, PawnFast.recTicks), gone = 0; var kinds = new Dictionary<string, int>(); var tree = new List<PawnAccess.Get>(); var own = new List<PawnAccess.Get>(); var way = new List<PawnFast.SiteInfo>(); var kindOf = new int[sites.Count]; for (int i = 0; i < kindOf.Length; i++) kindOf[i] = -1;
                var o = new object[all]; var f = new int[all]; var st = new int[all]; int n = 0; long reads = 0, jumped = 0;
                for (int i = 0; i < all; i++)
                {
                    int si = PawnFast.recSite[i]; var s = sites[si]; int first = s.links.Length > 0 ? s.links[0] : s.fact; var w = cols[first].sp.owners; int row = PawnFast.recRow[i]; var x = row < w.Length ? w[row] : null;
                    if (x == null || !cols[first].f.DeclaringType.IsInstanceOfType(x) || PawnFast.RowIf(cols[first].sp, x) != row) { gone++; continue; }
                    if (s.links.Length > 0 && !PawnFast.Jumpable(s.links, row)) { gone++; continue; }       // a part was exchanged since then
                    int kd = kindOf[si]; if (kd < 0) { string key = string.Join(" ", s.links) + ">" + s.fact; if (!kinds.TryGetValue(key, out kd)) { kinds[key] = kd = tree.Count; tree.Add(Tree(s.links, s.fact)); own.Add(Own(s.links, s.fact)); way.Add(s); PawnAccess.sink += tree[kd](x); } kindOf[si] = kd; }
                    o[n] = x; f[n] = kd; st[n] = si; n++; reads += 1 + s.links.Length; if (s.links.Length > 0) jumped++;
                }
                Array.Resize(ref o, n); Array.Resize(ref f, n); if (n == 0) { PawnFast.End(); return "      GETTING AT THE DATA: nothing left to ask\n"; }
                var none = Enumerable.Repeat(Nothing(), tree.Count).ToArray(); var sets = new List<Set>(); double per = 1.0 / T;
                void Take(string kind, Func<int, long> key, Func<long, string> name, int most) { foreach (var g in Enumerable.Range(0, n).GroupBy(key).Select(g => (g.Key, at: g.ToArray())).OrderByDescending(g => g.at.Length).Take(most)) if (g.at.Length >= 400) sets.Add(new Set { kind = kind, name = name(g.Key), o = g.at.Select(i => o[i]).ToArray(), f = g.at.Select(i => f[i]).ToArray(), reads = g.at.Sum(i => 1 + way[f[i]].links.Length) }); }
                sets.Add(new Set { kind = "all", name = "all", o = o, f = f, reads = (int)Math.Min(int.MaxValue, reads) });
                Take("way", i => { var s = way[f[i]]; var c = cols[s.fact]; int first = s.links.Length > 0 ? s.links[0] : s.fact; return (cols[first].sp.slot != null ? 0 : 1) + 2 * s.links.Length + 16 * (c.reg != null ? 1 : c.size > 8 ? 2 : 0); }, k => ((k & 1) == 0 ? "row in the object" : "row through its pawn") + (k / 2 % 8 > 0 ? $", jump over {k / 2 % 8} link" + (k / 2 % 8 > 1 ? "s" : "") : "") + (k / 16 == 1 ? ", number and list" : k / 16 == 2 ? ", large value" : ", straight"), 40);
                Take("method", i => sites[st[i]].method, k => k < 0 ? "?" : PawnWatch.Name(PawnWatch.methods[(int)k]), 100);
                Take("fact", i => f[i], k => string.Concat(way[(int)k].links.Select(l => N(cols[l].f) + " > ")) + N(cols[way[(int)k].fact].f), 120);
                void Pass(PawnAccess.Get[] by, Action<Set, double> put) { foreach (var s in sets) for (int k = 0; k < (s.kind == "all" ? 5 : 4); k++) { s.zero = Math.Min(s.zero, PawnAccess.Time(s.o, s.f, none, s.o.Length)); put(s, PawnAccess.Time(s.o, s.f, by, s.o.Length)); } }
                Pass(tree.ToArray(), (s, t) => s.tree = Math.Min(s.tree, t)); long wrong = 0; string firstWrong = ""; var said = new long[n]; for (int i = 0; i < n; i++) said[i] = tree[f[i]](o[i]);
                PawnFast.End(); for (int i = 0; i < n; i++) { long real; try { real = own[f[i]](o[i]); } catch (NullReferenceException) { real = long.MinValue; } if (real != said[i]) { wrong++; if (firstWrong == "") firstWrong = N(cols[way[f[i]].fact].f) + $" tree {said[i]}, pawn {real}"; } }
                Pass(own.ToArray(), (s, t) => s.own = Math.Min(s.own, t));
                var sb = new StringBuilder(); var a = sets[0];
                sb.AppendLine($"      GETTING AT THE DATA: {n:N0} questions of {T} whole ticks noted down and asked again in the same order ({jumped:N0} of them jump over links: they stand for {reads:N0} reads of the pawns; {gone:N0} left out). Same answers from the tree and from the pawns afterwards: {n - wrong:N0} right, {wrong:N0} wrong{(firstWrong == "" ? "" : " (first: " + firstWrong + ")")}");
                sb.AppendLine($"        ALL QUESTIONS OF ONE TICK ({n * per:N0}): from the pawns {a.O * per / 1e6:0.000} ms ({a.O / n:0.00} ns each), from the tree {a.T * per / 1e6:0.000} ms ({a.T / n:0.00} ns each): the tree takes {(a.T - a.O) * per / 1e6:0.000} ms a tick more ({(a.O > 0 ? a.T / a.O : 0):0.0} times as long)");
                void Table(string title, IEnumerable<Set> l) { sb.AppendLine("        " + title); sb.AppendLine("        a tick     pawn ns   tree ns   more us a tick"); foreach (var s in l) sb.AppendLine($"        {PawnAccess.F(s.o.Length * per, 8, "N0")}{PawnAccess.F(s.O / s.o.Length, 9, "0.00")}{PawnAccess.F(s.T / s.o.Length, 10, "0.00")}{PawnAccess.F((s.T - s.O) * per / 1000, 12, "0.0")}   {s.name}"); }
                Table("BY THE WAY TO THE VALUE:", sets.Where(s => s.kind == "way")); Table("METHODS, by the time the tree adds:", sets.Where(s => s.kind == "method").OrderByDescending(s => s.T - s.O).Take(40)); Table("FACTS, by the time the tree adds:", sets.Where(s => s.kind == "fact").OrderByDescending(s => s.T - s.O).Take(40));
                var tsv = new StringBuilder("kind\tname\tquestions a tick\tpawn reads a tick\tpawn ns\ttree ns\tmore us a tick\n"); foreach (var s in sets) tsv.AppendLine(string.Join("\t", s.kind, s.name, (s.o.Length * per).ToString("0"), (s.reads * per).ToString("0"), (s.O / s.o.Length).ToString("0.000"), (s.T / s.o.Length).ToString("0.000"), ((s.T - s.O) * per / 1000).ToString("0.00")));
                for (int i = 0; i < sites.Count && i < PawnFast.ran.Length; i++) if (PawnFast.ran[i] > 0) tsv.AppendLine(string.Join("\t", "place", sites[i].method < 0 ? "?" : PawnWatch.Name(PawnWatch.methods[sites[i].method]), string.Concat(sites[i].links.Select(l => N(cols[l].f) + " > ")) + N(cols[sites[i].fact].f), PawnFast.ran[i]));
                try { File.WriteAllText(Path.Combine(Bench.Folder, "PawnFastAccess.txt"), tsv.ToString()); } catch (Exception e) { sb.AppendLine("        (the full list couldn't be written: " + e.Message + ")"); }
                sb.AppendLine($"        measured in {clock.Elapsed.TotalSeconds:0} s after the run; the full list is in PawnFastAccess.txt" + (PawnAccess.sink == 7 ? " " : "")); return sb.ToString();
            }
            catch (Exception e) { PawnTableLog.Line("timing the ways failed: " + e); PawnFast.End(); return "      GETTING AT THE DATA: failed: " + e.Message + "\n"; }
            finally { Forget(); }
        }
    }
}
