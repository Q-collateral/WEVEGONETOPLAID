using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace GoneToPlaid.Benchmark
{
    // Three ways to keep the same facts about many pawns. A pawn is a row. Facts 0-2 (food, rest, mood) have an exact
    // level and a group (whole hundredths); 3 health %, 4 job, 5 drafted, 6 downed have a group only.
    public abstract class PawnStore
    {
        public const int F = 7, Exact = 3; public const ushort None = 0xFFFF;
        public readonly int[] groups; public readonly int cap;
        protected PawnStore(int cap, int jobs) { this.cap = cap; groups = new[] { 256, 256, 256, 101, jobs, 2, 2 }; }
        public static ushort Group(float v) { int g = (int)(v * 100f); return (ushort)(g < 0 ? 0 : g > 255 ? 255 : g); }
        public abstract void Set(int f, int row, ushort g, float exact);    // g None: the pawn doesn't have this one
        public abstract ushort Get(int f, int row);
        public abstract float Level(int f, int row);
        public abstract int Find(int f, int lo, int hi, int rows, int[] found);   // every row with lo <= group <= hi
        public virtual void Tidy() { }
        public abstract long Bytes { get; }
        public static PawnStore Make(int kind, int cap, int jobs) => kind == 1 ? new Columns(cap, jobs) : kind == 2 ? new IdLists(cap, jobs) : (PawnStore)new Linked(cap, jobs);
        public static string Name(int kind) => kind == 0 ? "the pawns themselves" : kind == 1 ? "columns" : kind == 2 ? "ID lists" : "columns + linked lists";

        public class Columns : PawnStore
        {
            protected readonly ushort[][] g = new ushort[F][]; protected readonly float[][] v = new float[Exact][];
            public Columns(int cap, int jobs) : base(cap, jobs) { for (int f = 0; f < F; f++) { g[f] = new ushort[cap]; Array.Fill(g[f], None); if (f < Exact) v[f] = new float[cap]; } }
            public override void Set(int f, int row, ushort n, float exact) { g[f][row] = n; if (f < Exact) v[f][row] = exact; }
            public override ushort Get(int f, int row) => g[f][row];
            public override float Level(int f, int row) => v[f][row];
            public override int Find(int f, int lo, int hi, int rows, int[] found)
            {
                var a = g[f]; int n = 0; uint span = (uint)(hi - lo);
                for (int i = 0; i < rows; i++) { found[n] = i; if ((uint)(a[i] - lo) <= span) n++; }
                return n;
            }
            public override long Bytes => F * 2L * cap + Exact * 4L * cap;
        }

        // columns, and through them a chain for every group: the next and the one before, by row
        public sealed class Linked : Columns
        {
            readonly ushort[][] head = new ushort[F][], next = new ushort[F][], prev = new ushort[F][];
            public Linked(int cap, int jobs) : base(cap, jobs) { for (int f = 0; f < F; f++) { head[f] = new ushort[groups[f]]; Array.Fill(head[f], None); next[f] = new ushort[cap]; prev[f] = new ushort[cap]; } }
            public override void Set(int f, int row, ushort n, float exact)
            {
                if (f < Exact) v[f][row] = exact;
                ushort old = g[f][row]; if (old == n) return;
                var h = head[f]; var nx = next[f]; var pv = prev[f];
                if (old != None) { ushort a = pv[row], b = nx[row]; if (a != None) nx[a] = b; else h[old] = b; if (b != None) pv[b] = a; }
                if (n != None) { ushort b = h[n]; nx[row] = b; pv[row] = None; if (b != None) pv[b] = (ushort)row; h[n] = (ushort)row; }
                g[f][row] = n;
            }
            public override int Find(int f, int lo, int hi, int rows, int[] found)
            {
                var h = head[f]; var nx = next[f]; int n = 0; hi = Math.Min(hi, h.Length - 1);
                for (int b = lo; b <= hi; b++) for (ushort i = h[b]; i != None; i = nx[i]) found[n++] = i;
                return n;
            }
            public override long Bytes { get { long s = base.Bytes + F * 4L * cap; for (int f = 0; f < F; f++) s += 2L * groups[f]; return s; } }
        }

        // no columns at all: every group lists its pawns (and their exact levels); a pawn is looked for in the lists, the
        // smallest first
        public sealed class IdLists : PawnStore
        {
            sealed class L { public ushort[] rows = new ushort[4]; public float[] val; public int n; }
            readonly L[][] l = new L[F][]; readonly int[][] order = new int[F][];
            public IdLists(int cap, int jobs) : base(cap, jobs)
            {
                for (int f = 0; f < F; f++) { l[f] = new L[groups[f]]; order[f] = new int[groups[f]]; for (int i = 0; i < groups[f]; i++) order[f][i] = i; }
            }
            bool Seek(int f, int row, out int grp, out int at)
            {
                var ls = l[f]; var o = order[f];
                for (int k = 0; k < o.Length; k++)
                {
                    var x = ls[o[k]]; if (x == null || x.n == 0) continue;
                    at = Array.IndexOf(x.rows, (ushort)row, 0, x.n);
                    if (at >= 0) { grp = o[k]; return true; }
                }
                grp = at = -1; return false;
            }
            public override void Set(int f, int row, ushort n, float exact)
            {
                if (Seek(f, row, out int b, out int at))
                {
                    var x = l[f][b];
                    if (b == n) { if (f < Exact) x.val[at] = exact; return; }
                    x.n--; x.rows[at] = x.rows[x.n]; if (f < Exact) x.val[at] = x.val[x.n];
                }
                if (n == None) return;
                var y = l[f][n]; if (y == null) { y = l[f][n] = new L(); if (f < Exact) y.val = new float[4]; }
                if (y.n == y.rows.Length) { Array.Resize(ref y.rows, y.n * 2); if (f < Exact) Array.Resize(ref y.val, y.n * 2); }
                y.rows[y.n] = (ushort)row; if (f < Exact) y.val[y.n] = exact; y.n++;
            }
            public override ushort Get(int f, int row) => Seek(f, row, out int b, out _) ? (ushort)b : None;
            public override float Level(int f, int row) => Seek(f, row, out int b, out int at) ? l[f][b].val[at] : 0f;
            public override int Find(int f, int lo, int hi, int rows, int[] found)
            {
                int n = 0; var ls = l[f]; hi = Math.Min(hi, ls.Length - 1);
                for (int b = lo; b <= hi; b++) { var x = ls[b]; if (x == null) continue; for (int i = 0; i < x.n; i++) found[n++] = x.rows[i]; }
                return n;
            }
            public override void Tidy() { for (int f = 0; f < F; f++) { var ls = l[f]; Array.Sort(order[f], (a, b) => (ls[a]?.n ?? 0) != (ls[b]?.n ?? 0) ? (ls[a]?.n ?? 0).CompareTo(ls[b]?.n ?? 0) : a.CompareTo(b)); } }
            public override long Bytes { get { long s = 0; for (int f = 0; f < F; f++) { s += groups[f] * 12L; foreach (var x in l[f]) if (x != null) s += 40 + 24 + 2L * x.rows.Length + (x.val != null ? 24 + 4L * x.val.Length : 0); } return s; } }
        }
    }

    // The same without the game: rows of real pawns' numbers (food, rest, mood, health, in hundredths), changed at random
    // for a while, every answer checked against plain objects.
    public static class PawnStoreTrial
    {
        sealed class NeedO { public float lv; } sealed class NeedsO { public NeedO[] n = new NeedO[3]; }
        sealed class PawnO { public NeedsO needs = new NeedsO(); public int health, job, drafted, downed; public byte[] rest = new byte[9000]; }

        public static string Run(float[][] start, double secondsEach)
        {
            int N = start.Length; var sb = new StringBuilder(); var found = new int[N + 1];
            for (int kind = 0; kind <= 3; kind++)
            {
                var rnd = new Random(77); var ps = new PawnO[N];
                for (int i = 0; i < N; i++) { var p = ps[i] = new PawnO(); for (int k = 0; k < 3; k++) p.needs.n[k] = new NeedO { lv = Math.Max(0, start[i][k]) }; p.health = (int)start[i][3]; p.job = i % 30; }
                long mem = GC.GetAllocatedBytesForCurrentThread();
                PawnStore s = kind == 0 ? null : PawnStore.Make(kind, N + 64, 300);
                if (s != null) { for (int i = 0; i < N; i++) { var p = ps[i]; for (int k = 0; k < 3; k++) s.Set(k, i, PawnStore.Group(p.needs.n[k].lv), p.needs.n[k].lv); s.Set(3, i, (ushort)p.health, 0); s.Set(4, i, (ushort)p.job, 0); s.Set(5, i, 0, 0); s.Set(6, i, 0, 0); } s.Tidy(); }
                mem = GC.GetAllocatedBytesForCurrentThread() - mem;
                long tQ = 0, tR = 0, tW = 0, nQ = 0, nR = 0, nW = 0, wrong = 0, checks = 0, ticks = 0; double sink = 0; var clock = Stopwatch.StartNew();
                while (clock.Elapsed.TotalSeconds < secondsEach)
                {
                    ticks++;
                    // needs of a 150th of the pawns fall, 20 commands to single pawns, one effect on 100 at once
                    int m = 0; var who = new int[N / 150 * 3 + 120]; var fld = new int[who.Length]; var val = new float[who.Length];
                    for (int i = (int)(ticks % 150); i < N; i += 150) for (int k = 0; k < 3 && m < who.Length; k++) { who[m] = i; fld[m] = k; val[m++] = Math.Max(0f, ps[i].needs.n[k].lv - 0.004f); }
                    for (int c = 0; c < 20 && m < who.Length; c++) { who[m] = rnd.Next(N); int f = fld[m] = rnd.Next(7); val[m++] = f < 3 ? (float)rnd.NextDouble() : f == 3 ? rnd.Next(101) : f == 4 ? rnd.Next(300) : rnd.Next(2); }
                    if (ticks % 10 == 0) { int a = rnd.Next(N - 100); for (int i = 0; i < 80 && m < who.Length; i++) { who[m] = a + i; fld[m] = 1; val[m] = Math.Max(0f, ps[a + i].needs.n[1].lv - 0.05f); m++; } }
                    long t0 = Stopwatch.GetTimestamp();
                    if (s == null) for (int i = 0; i < m; i++) Put(ps[who[i]], fld[i], val[i]);
                    else for (int i = 0; i < m; i++) { int f = fld[i]; s.Set(f, who[i], f < 3 ? PawnStore.Group(val[i]) : (ushort)val[i], val[i]); }
                    long t1 = Stopwatch.GetTimestamp(); tW += t1 - t0; nW += m;
                    if (s != null) for (int i = 0; i < m; i++) Put(ps[who[i]], fld[i], val[i]);
                    for (int q = 0; q < 5; q++)
                    {
                        int f = q == 0 ? 0 : q == 1 ? 1 : q == 2 ? 3 : q == 3 ? 4 : 5, lo = f == 4 ? (int)(ticks % 300) : f == 5 ? 1 : 0, hi = f == 4 ? lo : f == 5 ? 1 : f == 3 ? 99 : 29;
                        t0 = Stopwatch.GetTimestamp(); int n = s == null ? Ask(ps, f, lo, hi, found) : s.Find(f, lo, hi, N, found); tQ += Stopwatch.GetTimestamp() - t0; nQ++;
                        if (s != null && ticks % 50 == 0) { long h = n; for (int i = 0; i < n; i++) h += found[i] * 2654435761L; int r = Ask(ps, f, lo, hi, found); long g = r; for (int i = 0; i < r; i++) g += found[i] * 2654435761L; checks++; if (g != h) wrong++; }
                    }
                    t0 = Stopwatch.GetTimestamp();
                    for (int c = 0; c < 20; c++) { int i = (int)((ticks * 7919 + c * 104729) % N); if (s == null) { var n = ps[i].needs.n; sink += n[0].lv + n[1].lv + n[2].lv; } else sink += s.Level(0, i) + s.Level(1, i) + s.Level(2, i); }
                    tR += Stopwatch.GetTimestamp() - t0; nR += 20;
                    if (ticks % 60 == 0) s?.Tidy();
                }
                if (s != null) for (int i = 0; i < N; i++) { var p = ps[i]; for (int k = 0; k < 3; k++) { checks++; if (s.Level(k, i) != p.needs.n[k].lv) wrong++; } checks += 4; if (s.Get(3, i) != p.health) wrong++; if (s.Get(4, i) != p.job) wrong++; if (s.Get(5, i) != p.drafted) wrong++; if (s.Get(6, i) != p.downed) wrong++; }
                double u = 1e9 / Stopwatch.Frequency;
                sb.AppendLine($"  {PawnStore.Name(kind),-24} {ticks,9:N0} ticks, {nW,12:N0} changes; a search {tQ * u / nQ,8:0} ns, a pawn's 3 needs {tR * u / nR,7:0.0} ns, a change {tW * u / nW,7:0.0} ns; {(s == null ? "" : $"{s.Bytes / 1024.0:0.0} KB; wrong {wrong:N0} of {checks:N0} checks")}{(sink < 0 ? "!" : "")}");
            }
            return sb.ToString();
        }
        static void Put(PawnO p, int f, float v) { if (f < 3) p.needs.n[f].lv = v; else if (f == 3) p.health = (int)v; else if (f == 4) p.job = (int)v; else if (f == 5) p.drafted = (int)v; else p.downed = (int)v; }
        static int Ask(PawnO[] ps, int f, int lo, int hi, int[] found)
        {
            int n = 0;
            for (int i = 0; i < ps.Length; i++) { var p = ps[i]; int g = f < 3 ? PawnStore.Group(p.needs.n[f].lv) : f == 3 ? p.health : f == 4 ? p.job : f == 5 ? p.drafted : p.downed; if (g >= lo && g <= hi) found[n++] = i; }
            return n;
        }
    }
}
