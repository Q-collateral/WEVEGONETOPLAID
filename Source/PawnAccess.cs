using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // How long it takes to get at the pawns' data, from the pawns and from the tree. While the game runs with the tree, every
    // read and write of a few whole ticks is noted down (which fact, of which object, by which place in the code). After the
    // run the same reads are done again in the same order, one after the other: from the objects' own fields, from the
    // tree, and as empty steps that read nothing (their time is taken off). All at once gives the time of a whole tick's reads; the reads of one
    // method, or of one fact, give the time of each. The processor's caches are emptied before each pass.
    public static class PawnAccess
    {
        internal delegate long Get(object o);
        static readonly int[] ticks = { 1011, 2022, 3033, 4044 }; const int Room = 10000000;
        public static bool Now(int tick) => Array.IndexOf(ticks, tick) >= 0;
        public static void Ready() { if (PawnTree.recRow.Length < Room) { PawnTree.recRow = new int[Room]; PawnTree.recId = new int[Room]; } PawnTree.recN = PawnTree.recTicks = 0; }
        public static void Forget() { PawnTree.Rec = false; sweep = null; PawnTree.recRow = Array.Empty<int>(); PawnTree.recId = Array.Empty<int>(); PawnTree.recN = PawnTree.recTicks = 0; }

        static long[] sweep; internal static long sink;      // 96 MB, more than any cache here
        internal static void EmptyCaches() { sweep ??= new long[8 << 20]; long s = 0; for (int i = 0; i < sweep.Length; i += 8) s += sweep[i]++; sink += s; }

        // [value] -> a number made of it, the same way for both sides
        internal static void Digest(ILGenerator g, Type t)
        {
            if (!t.IsValueType) { g.Emit(OpCodes.Ldnull); g.Emit(OpCodes.Cgt_Un); g.Emit(OpCodes.Conv_I8); }
            else if (t.IsPrimitive || t.IsEnum) Number(g, t);
            else
            {
                // of a group of values the first
                var l = g.DeclareLocal(t); g.Emit(OpCodes.Stloc, l); g.Emit(OpCodes.Ldloca, l); var x = t; FieldInfo f = null;
                while (!x.IsPrimitive && !x.IsEnum && x.IsValueType) { f = x.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault(y => y.FieldType.IsPrimitive || y.FieldType.IsEnum) ?? x.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault(y => y.FieldType.IsValueType); if (f == null) break; x = f.FieldType; g.Emit(x.IsPrimitive || x.IsEnum ? OpCodes.Ldfld : OpCodes.Ldflda, f); }
                if (f == null) { g.Emit(OpCodes.Ldind_U1); g.Emit(OpCodes.Conv_I8); } else Number(g, x);
            }
            g.Emit(OpCodes.Ret);
        }
        static void Number(ILGenerator g, Type t)
        {
            if (t == typeof(float)) { g.Emit(OpCodes.Call, typeof(BitConverter).GetMethod(nameof(BitConverter.SingleToInt32Bits))); g.Emit(OpCodes.Conv_I8); }
            else if (t == typeof(double)) g.Emit(OpCodes.Call, typeof(BitConverter).GetMethod(nameof(BitConverter.DoubleToInt64Bits))); else g.Emit(OpCodes.Conv_I8);
        }
        internal static DynamicMethod Dm(string n, Type ret) => new DynamicMethod(n, ret, new[] { typeof(object) }, typeof(PawnAccess).Module, true);
        static Get Own(FieldInfo f) { var d = Dm("own " + f.Name, typeof(long)); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Ldfld, f); Digest(g, f.FieldType); return (Get)d.CreateDelegate(typeof(Get)); }
        static Get Store(FieldInfo f) { var d = Dm("store " + f.Name, typeof(long)); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Ldfld, f); g.Emit(OpCodes.Stfld, f); g.Emit(OpCodes.Ldc_I8, 0L); g.Emit(OpCodes.Ret); return (Get)d.CreateDelegate(typeof(Get)); }
        static Get Nothing(FieldInfo f) { var d = Dm("nothing " + f.Name, typeof(long)); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Conv_U); g.Emit(OpCodes.Conv_U8); g.Emit(OpCodes.Ret); return (Get)d.CreateDelegate(typeof(Get)); }
        // the very instructions that stand in the game's changed methods
        static Get Tree(int fact, FieldInfo f)
        {
            var d = Dm("tree " + f.Name, typeof(long)); var g = d.GetILGenerator(); var l = new List<CodeInstruction>(); PawnTree.EmitRead(l, fact, f, g); g.Emit(OpCodes.Ldarg_0);
            Lay(l, g); Digest(g, f.FieldType); return (Get)d.CreateDelegate(typeof(Get));
        }
        internal static void Lay(List<CodeInstruction> l, ILGenerator g)
        {
            foreach (var c in l)
            {
                foreach (var x in c.labels) g.MarkLabel(x);
                switch (c.operand)
                {
                    case null: g.Emit(c.opcode); break;
                    case int i: g.Emit(c.opcode, i); break;
                    case long i: g.Emit(c.opcode, i); break;
                    case FieldInfo x: g.Emit(c.opcode, x); break;
                    case MethodInfo x: g.Emit(c.opcode, x); break;
                    case LocalBuilder x: g.Emit(c.opcode, x); break;
                    case Label x: g.Emit(c.opcode, x); break;
                    case Type x: g.Emit(c.opcode, x); break;
                    default: throw new Exception("unknown " + c.operand);
                }
            }
        }
        static int Offset(FieldInfo f, object o)
        {
            var d = Dm("place " + f.Name, typeof(int)); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Ldflda, f); g.Emit(OpCodes.Conv_U); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Conv_U); g.Emit(OpCodes.Sub); g.Emit(OpCodes.Conv_I4); g.Emit(OpCodes.Ret);
            var h = (Func<object, int>)d.CreateDelegate(typeof(Func<object, int>)); int a = 0; for (int i = 0; i < 5; i++) { a = h(o); if (a == h(o) && a > 0 && a < 4096) return a; } return a;
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        static long Pass(object[] o, int[] f, Get[] by, int n)
        {
            // each step starts only when the one before has its answer (which object comes next seems to depend on it), so
            // the processor can't hide the waiting by working ahead
            long x = 0, nil = zero; for (int i = 0; i < n; i++) x = by[f[i]](o[i + (int)(x & nil)]); return x;
        }
        static volatile int zero;
        internal static double Time(object[] o, int[] f, Get[] by, int n) { EmptyCaches(); long t = Stopwatch.GetTimestamp(); sink += Pass(o, f, by, n); return (Stopwatch.GetTimestamp() - t) * 1e9 / Stopwatch.Frequency; }
        // ns for all of them: own, tree (each the best of some rounds, taking turns, less the empty steps)
        static (double own, double tree) Both(object[] o, int[] f, int n, int rounds)
        {
            double a = 1e18, b = 1e18, z = 1e18;
            for (int k = 0; k < rounds; k++) { z = Math.Min(z, Time(o, f, none, n)); a = Math.Min(a, Time(o, f, own, n)); b = Math.Min(b, Time(o, f, tree, n)); }
            return (Math.Max(0, a - z), Math.Max(0, b - z));
        }
        static Get[] own, tree, none, store; static int[] offset;

        sealed class Line { public string name, why = "", facts = ""; public double perTick, own, tree, ownLines, treeLines; public int size; public long total; public double Extra => (tree - own) * perTick; }
        internal static string F(double x, int w, string f) => x.ToString(f).PadLeft(w);

        public static string Measure()
        {
            var clock = Stopwatch.StartNew(); PawnTree.Count = PawnTree.Rec = false;
            try
            {
                int all = Math.Min(PawnTree.recN, PawnTree.recRow.Length); if (all == 0) return "      GETTING AT THE DATA: nothing was noted down\n";
                var facts = PawnWatch.facts; int nf = facts.Count, T = Math.Max(1, PawnTree.recTicks); own = new Get[nf]; tree = new Get[nf]; none = new Get[nf]; store = new Get[nf]; offset = new int[nf]; int made = 0;
                var ro = new object[all]; var rf = new int[all]; var rs = new int[all]; var rr = new int[all]; int n = 0; var wo = new List<object>(); var wf = new List<int>(); int gone = 0;
                for (int i = 0; i < all; i++)
                {
                    int id = PawnTree.recId[i]; bool write = (id & PawnTree.WriteBit) != 0; id &= ~PawnTree.WriteBit; int f = id & 4095, row = PawnTree.recRow[i]; var c = PawnTree.ColAt(f); var w = c.sp.owners; var o = row < w.Length ? w[row] : null;
                    if (o == null || !facts[f].f.DeclaringType.IsInstanceOfType(o)) { gone++; continue; }
                    if (own[f] == null) { var x = facts[f].f; own[f] = Own(x); tree[f] = Tree(f, x); none[f] = Nothing(x); if (!x.IsInitOnly) store[f] = Store(x); offset[f] = Offset(x, o); sink += own[f](o) + tree[f](o) + none[f](o); made++; }
                    if (write) { if (store[f] != null) { wo.Add(o); wf.Add(f); } continue; }
                    ro[n] = o; rf[n] = f; rs[n] = id >> 12; rr[n] = row; n++;
                }
                var sb = new StringBuilder(); var tsv = new StringBuilder();
                sb.AppendLine($"      GETTING AT THE DATA: {n:N0} reads and {wo.Count:N0} writes of {T} whole ticks noted down and done again in the same order ({made} facts; {gone:N0} left out)");
                var whole = Both(ro, rf, n, 5); double per = 1.0 / T;
                sb.AppendLine($"        ALL READS OF ONE TICK ({n * per:N0}): from the pawns {whole.own * per / 1e6:0.000} ms ({whole.own / n:0.00} ns each), from the tree {whole.tree * per / 1e6:0.000} ms ({whole.tree / n:0.00} ns each): the tree takes {(whole.tree - whole.own) * per / 1e6:0.000} ms a tick more{(whole.own > n * 0.05 ? $" ({whole.tree / whole.own:0.0} times as long)" : "")}. One read after the other, each waiting for the one before; the game's own code can work ahead, so there it is less");
                { var o = wo.ToArray(); var f = wf.ToArray(); double z = 1e18, a = 1e18; for (int k = 0; k < 5 && o.Length > 0; k++) { z = Math.Min(z, Time(o, f, none, o.Length)); a = Math.Min(a, Time(o, f, store, o.Length)); }
                  long w = PawnTree.writes.Sum(); double over = ClockCost(), tw = PawnTree.wrote.Sum() * 1e9 / Stopwatch.Frequency / Math.Max(1, w) - over; sb.AppendLine($"        ALL WRITES OF ONE TICK ({o.Length * per:N0}): into the pawns {Math.Max(0, a - z) * per / 1e6:0.000} ms ({Math.Max(0, a - z) / Math.Max(1, o.Length):0.0} ns each), into the tree {tw * o.Length * per / 1e6:0.000} ms ({tw:0.0} ns each, timed while the game ran)"); }

                var site = PawnWatch.sites; var byMethod = Group(n, i => site[rs[i]].method); var byFact = Group(n, i => rf[i]);
                Line One(int[] at, string name)
                {
                    int m = at.Length; var o = new object[m]; var f = new int[m]; var ol = new HashSet<long>(); var tl = new HashSet<long>(); int byPawn = 0, plain = 0, shared = 0, wide = 0; var fc = new Dictionary<int, int>();
                    for (int i = 0; i < m; i++)
                    {
                        int k = at[i]; o[i] = ro[k]; f[i] = rf[k]; var c = PawnTree.ColAt(rf[k]); fc.TryGetValue(f[i], out int q); fc[f[i]] = q + 1; long who = RuntimeHelpers.GetHashCode(ro[k]); var pl = c.Place(rr[k]);
                        ol.Add(who << 12 | (uint)(offset[f[i]] >> 6)); tl.Add(1L << 62 | who << 12 | (uint)((c.sp.slot != null ? offset[c.sp.slotFact] : 0) >> 6)); if (c.sp.slot == null) { byPawn++; tl.Add(3L << 60 | (long)f[i] << 32 | (uint)(rr[k] >> 3)); }
                        if (pl.at < 0) { plain++; tl.Add(1L << 61 | (long)f[i] << 40 | (uint)(rr[k] * (long)pl.size >> 6)); tl.Add(5L << 60 | (long)f[i] << 40 | (uint)(rr[k] >> 6)); } else { shared++; tl.Add(1L << 60 | (long)f[i] << 40 | (uint)(rr[k] >> 5)); tl.Add(1L << 59 | (long)f[i] << 40 | (uint)(pl.at * (long)pl.size >> 6)); }
                        if (pl.size > 8) wide++;
                    }
                    var t = Both(o, f, m, 4);
                    var why = new List<string>(); void W(int c, string s) { if (c * 10 >= m) why.Add($"{s} {c * 100.0 / m:0}%"); } W(shared, "value looked up in the list"); W(plain, "value straight from the column"); W(byPawn, "row found through its pawn"); W(wide, "large value");
                    return new Line { name = name, perTick = m * per, own = t.own / m, tree = t.tree / m, ownLines = ol.Count * per, treeLines = tl.Count * per, why = string.Join(", ", why), facts = string.Join(", ", fc.OrderByDescending(x => x.Value).Take(4).Select(x => facts[x.Key].f.DeclaringType.Name + "." + facts[x.Key].f.Name + " " + (x.Value * 100.0 / m).ToString("0") + "%")) };
                }
                var ml = new List<Line>(); int left = 0; long leftReads = 0; foreach (var g in byMethod) { if (ml.Count >= 100 || g.Value.Length < 400) { left++; leftReads += g.Value.Length; continue; } var l = One(g.Value, PawnWatch.Name(PawnWatch.methods[g.Key])); l.size = PawnWatch.CodeSize(g.Key); ml.Add(l); }
                var fl = new List<Line>(); foreach (var g in byFact) { if (fl.Count >= 100 || g.Value.Length < 400) continue; fl.Add(One(g.Value, facts[g.Key].f.DeclaringType.Name + "." + facts[g.Key].f.Name + " (" + facts[g.Key].f.FieldType.Name + ")")); }
                void Table(string title, IEnumerable<Line> ls, bool method)
                {
                    sb.AppendLine("        " + title); sb.AppendLine("        a tick     ns      ns     a tick   pawn    tree");
                    foreach (var l in ls) sb.AppendLine($"        {F(l.perTick, 7, "N0")}{F(l.own, 7, "0.00")}{F(l.tree, 8, "0.00")}{F(l.Extra / 1000, 10, "0.0")}{F(l.ownLines, 8, "N0")}{F(l.treeLines, 8, "N0")}   {l.name}{(method ? $" [{l.size} bytes of code{(l.size <= 100 ? ", small: also loses its shortcut" : "")}]" : "")}; {(method ? l.facts + "; " : "")}{l.why}");
                }
                Table($"METHODS, by the time the tree adds (the {ml.Count} that read most; {left} others with {leftReads * per:N0} reads a tick not timed one by one):", ml.OrderByDescending(l => l.Extra).Take(45), true);
                Table("METHODS, by the time each read takes from the tree (200 reads a tick or more):", ml.Where(l => l.perTick >= 200).OrderByDescending(l => l.tree).Take(25), true);
                Table("FACTS, by the time the tree adds:", fl.OrderByDescending(l => l.Extra).Take(35), false);
                // by the way a value is kept
                var ways = new Dictionary<string, List<int>>(); for (int i = 0; i < n; i++) { var c = PawnTree.ColAt(rf[i]); var pl = c.Place(rr[i]); string k = (c.sp.slot != null ? "row in the object itself" : "row through its pawn") + (pl.at < 0 ? ", straight column" : pl.different <= 16 ? ", list of up to 16 values" : pl.different <= 256 ? ", list of 17 to 256 values" : ", list of 257 to 4095 values") + (pl.size > 8 ? ", large value" : ""); if (!ways.TryGetValue(k, out var l)) ways[k] = l = new List<int>(); l.Add(i); }
                Table("BY THE WAY IT IS KEPT:", ways.OrderByDescending(w => w.Value.Count).Select(w => One(w.Value.ToArray(), w.Key)), false);
                tsv.AppendLine("kind\tname\treads a tick\tpawn ns\ttree ns\tmore us a tick\tlines pawn\tlines tree\tcode bytes\tfacts\twhy");
                foreach (var (kind, ls) in new[] { ("method", ml), ("fact", fl) }) foreach (var l in ls.OrderByDescending(x => x.Extra)) tsv.AppendLine(string.Join("\t", kind, l.name, l.perTick.ToString("0"), l.own.ToString("0.000"), l.tree.ToString("0.000"), (l.Extra / 1000).ToString("0.00"), l.ownLines.ToString("0"), l.treeLines.ToString("0"), l.size, l.facts, l.why));
                for (int i = 0; i < PawnWatch.Sites; i++) if (PawnTree.RanAt(i) + PawnTree.writes[i] > 0) tsv.AppendLine(string.Join("\t", "place", PawnWatch.Name(PawnWatch.methods[site[i].method]), facts[site[i].fact].f.DeclaringType.Name + "." + facts[site[i].fact].f.Name, PawnTree.RanAt(i), PawnTree.writes[i], (PawnTree.wrote[i] * 1e9 / Stopwatch.Frequency).ToString("0")));
                try { File.WriteAllText(Path.Combine(Bench.Folder, "PawnAccess.txt"), tsv.ToString()); } catch (Exception e) { sb.AppendLine("        (the full list couldn't be written: " + e.Message + ")"); }
                sb.AppendLine($"        measured in {clock.Elapsed.TotalSeconds:0} s after the run; the full list is in PawnAccess.txt" + (sink == 7 ? " " : ""));
                return sb.ToString();
            }
            catch (Exception e) { PawnTableLog.Line("measuring the access: " + e); return "      GETTING AT THE DATA: failed, " + e.Message + "\n"; }
            finally { own = tree = none = store = null; Forget(); }
        }
        static List<KeyValuePair<int, int[]>> Group(int n, Func<int, int> key)
        {
            var d = new Dictionary<int, List<int>>(); for (int i = 0; i < n; i++) { int k = key(i); if (!d.TryGetValue(k, out var l)) d[k] = l = new List<int>(); l.Add(i); }
            return d.OrderByDescending(x => x.Value.Count).Select(x => new KeyValuePair<int, int[]>(x.Key, x.Value.ToArray())).ToList();
        }
        // what looking at the clock twice adds to a timed write
        internal static double ClockCost() { double b = 1e9; for (int r = 0; r < 20; r++) { long s = 0, t0 = Stopwatch.GetTimestamp(); for (int i = 0; i < 20000; i++) { long t = Stopwatch.GetTimestamp(); s += Stopwatch.GetTimestamp() - t; } sink += s; b = Math.Min(b, (Stopwatch.GetTimestamp() - t0) * 1e9 / Stopwatch.Frequency / 20000 / 2); } return b; }
    }
}
