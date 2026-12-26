using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Verse;
using GoneToPlaid.Benchmark;

namespace GoneToPlaid
{
    // What the computer is: CPU name, how many cores of each kind (performance / efficiency on chips that have both),
    // the caches and the memory. Written into the startup and benchmark reports, so results and complaints from other
    // machines can be read against the hardware they came from. Read once; nothing in the game changes.
    public static class HardwareInfo
    {
        static string cached;
        // logical processors of each kind in processor group 0 (bit i = logical processor i); both 0 if unknown
        public static ulong fastMask, slowMask, allMask;
        public static int fastCores, slowCores, fastThreads, slowThreads;
        public static ulong fastOnePerCore;   // one logical processor of each performance core
        public static bool Hybrid => fastMask != 0 && slowMask != 0;
        public static ulong oneEachOrAll() => fastOnePerCore != 0 ? fastOnePerCore : fastMask;

        public static string Describe()
        {
            if (cached != null) return cached;
            try { cached = Build(); }
            catch (Exception e) { cached = "CPU: " + Environment.ProcessorCount + " logical processors (details unavailable: " + e.Message + ")"; }
            return cached;
        }

        static string Build()
        {
            var sb = new StringBuilder("CPU: " + Brand());
            if (OperatingSystem.IsWindows()) Windows(sb);
            else sb.Append($", {Environment.ProcessorCount} logical processors");
            try { long b = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes; if (b > 0) sb.Append($"; memory {b / (double)(1L << 30):0} GB"); } catch { }
            sb.Append("; many numbers at once: " + Wide()); sb.Append("; " + RuntimeInformation.OSDescription.Trim());
            return sb.ToString();
        }

        // what the processor can do with several numbers in one go; the parts that need more than it has use the ordinary way
        static string Wide() => System.Runtime.Intrinsics.X86.Avx512F.IsSupported ? "AVX-512 (16 at a time)" : System.Runtime.Intrinsics.X86.Avx2.IsSupported ? "AVX2 (8 at a time)" : System.Runtime.Intrinsics.X86.Sse41.IsSupported ? "SSE4.1 (4 at a time)" : System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated ? "4 at a time" : "none";

        static string Brand()
        {
            try
            {
                if (System.Runtime.Intrinsics.X86.X86Base.IsSupported)
                {
                    var (max, _, _, _) = System.Runtime.Intrinsics.X86.X86Base.CpuId(unchecked((int)0x80000000), 0);
                    if ((uint)max >= 0x80000004)
                    {
                        var bytes = new List<byte>();
                        for (int f = 0; f < 3; f++)
                        {
                            var (a, b, c, d) = System.Runtime.Intrinsics.X86.X86Base.CpuId(unchecked((int)(0x80000002 + f)), 0);
                            foreach (int v in new[] { a, b, c, d }) bytes.AddRange(BitConverter.GetBytes(v));
                        }
                        string s = Encoding.ASCII.GetString(bytes.ToArray()).Trim('\0', ' ');
                        while (s.Contains("  ")) s = s.Replace("  ", " ");
                        if (s.Length > 0) return s;
                    }
                }
            }
            catch { }
            return RuntimeInformation.ProcessArchitecture.ToString();
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref uint length);

        static void Windows(StringBuilder sb)
        {
            uint len = 0;
            GetLogicalProcessorInformationEx(0xFFFF, IntPtr.Zero, ref len);
            if (len == 0) { sb.Append($", {Environment.ProcessorCount} logical processors"); return; }
            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformationEx(0xFFFF, buf, ref len)) { sb.Append($", {Environment.ProcessorCount} logical processors"); return; }
                var cores = new List<(int eff, int threads, ulong mask, int group)>();
                var caches = new Dictionary<(int level, int type, long size), int>();
                int line = 0;
                for (int off = 0; off < len;)
                {
                    IntPtr p = buf + off;
                    int rel = Marshal.ReadInt32(p), size = Marshal.ReadInt32(p, 4);
                    if (size <= 0) break;
                    if (rel == 0)   // a core
                    {
                        int eff = Marshal.ReadByte(p, 9);
                        int groups = Marshal.ReadInt16(p, 30);
                        ulong mask = groups > 0 ? (ulong)Marshal.ReadInt64(p, 32) : 0; int grp = groups > 0 ? Marshal.ReadInt16(p, 40) : 0;
                        cores.Add((eff, Pop(mask), mask, grp));
                    }
                    else if (rel == 2)   // a cache
                    {
                        int level = Marshal.ReadByte(p, 8); int ls = Marshal.ReadInt16(p, 10); long cs = (uint)Marshal.ReadInt32(p, 12); int type = Marshal.ReadInt32(p, 16);
                        line = Math.Max(line, ls);
                        var k = (level, type, cs); caches[k] = caches.GetValueOrDefault(k) + 1;
                    }
                    off += size;
                }
                int threads = cores.Sum(c => c.threads);
                sb.Append($", {cores.Count} cores / {threads} threads");
                var kinds = cores.Select(c => c.eff).Distinct().OrderByDescending(e => e).ToList();
                if (kinds.Count > 1)
                {
                    int top = kinds[0];
                    var fast = cores.Where(c => c.eff == top).ToList(); var slow = cores.Where(c => c.eff != top).ToList();
                    fastCores = fast.Count; slowCores = slow.Count; fastThreads = fast.Sum(c => c.threads); slowThreads = slow.Sum(c => c.threads);
                    foreach (var c in fast) if (c.group == 0) { fastMask |= c.mask; fastOnePerCore |= c.mask & (~c.mask + 1); }
                    foreach (var c in slow) if (c.group == 0) slowMask |= c.mask;
                    sb.Append($" ({fastCores} performance cores with {fastThreads} threads + {slowCores} efficiency cores with {slowThreads} threads)");
                }
                foreach (var c in cores) if (c.group == 0) allMask |= c.mask;
                string T(int t) => t == 1 ? "i" : t == 2 ? "d" : "";
                string Sz(long b) => b >= (1L << 20) ? (b / (double)(1L << 20)).ToString("0.#") + " MB" : (b >> 10) + " KB";
                var cl = caches.OrderBy(k => k.Key.level).ThenBy(k => k.Key.type).ThenByDescending(k => k.Key.size)
                    .Select(k => $"L{k.Key.level}{T(k.Key.type)} {Sz(k.Key.size)} x{k.Value}");
                sb.Append("; caches " + string.Join(", ", cl) + (line > 0 ? $"; cache line {line} bytes" : ""));
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        static int Pop(ulong m) { int n = 0; while (m != 0) { m &= m - 1; n++; } return n; }
    }

    // How the two kinds of cores compare on this machine, and how work should be cut up and laid out for it. Runs on
    // threads of its own (nothing of the game's runs on them); with a save named, the save is loaded first and its
    // map's grids are used as well. A few minutes in all:
    //  - one thread pinned to a performance core, then to an efficiency core; all cores, performance only, efficiency
    //    only; small pieces from a shared counter against equal parts handed out in advance;
    //  - how many pieces a thread takes at a time (1 .. 256);
    //  - performance and efficiency cores busy at the same time: number work on both, and number work on the
    //    performance cores while the efficiency cores stream memory;
    //  - memory bandwidth with 1 .. all threads reading one large array;
    //  - a 3 x 3 neighbourhood pass (the kind of work room, region and path code does) over grids of 250 .. 4000 cells
    //    a side: along rows against down columns, square blocks of 8 .. 128 cells against row strips, rows per piece;
    //  - the loaded map: the game's own cell lookups along rows and down columns (on the game's thread, paused), and
    //    the same 3 x 3 pass over copies of its path-cost and terrain grids.
    // Every variant of a pass is checked to give the same sums.
    internal sealed class CoreBench : IBenchJob
    {
        Thread worker; volatile bool done; string result = "";
        readonly string save; enum St { Load, Loading, Settle, Run, Leave, Done } St st;
        readonly Stopwatch clock = new Stopwatch();
        readonly StringBuilder mapPart = new StringBuilder();
        int[] mapCost; float[] mapFert; int mapW, mapH; string mapName = "";

        internal CoreBench(string save) { this.save = string.IsNullOrWhiteSpace(save) ? null : save.Trim(); st = this.save == null ? St.Run : St.Load; }

        public bool Frame()
        {
            switch (st)
            {
                case St.Load:
                    if (!LoadBench.Exists(save)) { mapPart.AppendLine("  (the save \"" + save + "\" isn't there: no map tests)"); st = St.Run; return false; }
                    Bench.SetStatus("core test: loading " + save);
                    GameDataSaveLoader.LoadGame(save);
                    st = St.Loading; return false;
                case St.Loading:
                    if (Current.ProgramState != ProgramState.Playing || LongEventHandler.AnyEventNowOrWaiting || Find.CurrentMap == null) return false;
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                    clock.Restart(); st = St.Settle; return false;
                case St.Settle:
                    if (clock.Elapsed.TotalSeconds < 3) return false;
                    try { MapOnGameThread(Find.CurrentMap); } catch (Exception e) { mapPart.AppendLine("  map tests failed: " + e.Message); }
                    st = St.Run; return false;
                case St.Run:
                    if (worker == null)
                    {
                        Bench.SetStatus("core test: running (a few minutes)");
                        worker = new Thread(Run) { IsBackground = true, Name = "plaid core test" };
                        worker.Start();
                        return false;
                    }
                    if (!done) return false;
                    File.AppendAllText(Bench.ReportPath, result);
                    Bench.SetSummary(result, "core test");
                    if (Current.ProgramState == ProgramState.Playing) { GenScene.GoToMainMenu(); st = St.Leave; clock.Restart(); return false; }
                    return true;
                case St.Leave:
                    if (!JobUtil.AtMenu()) { clock.Restart(); return false; }
                    return clock.Elapsed.TotalSeconds >= 3;
            }
            return true;
        }
        public void Abort(string why) { File.AppendAllText(Bench.ReportPath, "Core test stopped: " + why + "\n"); }

        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")] static extern UIntPtr SetThreadAffinityMask(IntPtr thread, UIntPtr mask);
        static void Pin(ulong mask) { if (mask != 0 && OperatingSystem.IsWindows()) SetThreadAffinityMask(GetCurrentThread(), (UIntPtr)mask); }

        const int Pieces = 4096, PerPiece = 150000;   // about a second for all pieces on all cores
        static double sink;

        static double Work(int piece, int per = PerPiece)
        {
            // a smooth noise sum over points, the kind of float work world and map generation do
            double s = 0; double x = piece * 0.37;
            for (int i = 0; i < per; i++)
            {
                x += 0.618; double y = x * 0.5;
                s += Math.Sin(x) * Math.Cos(y * 1.3) + Math.Sqrt(Math.Abs(Math.Sin(x * 0.7))) * 0.25;
            }
            return s;
        }

        // `threads` threads (each pinned to `mask` when given) share `pieces` pieces, `unit` at a time from a shared
        // counter (unit 0: equal parts in advance); seconds
        static double Timed(int threads, ulong mask, bool dynamic, int pieces = Pieces, int unit = 1)
        {
            int next = 0; var res = new double[pieces];
            var ts = new Thread[threads];
            var go = new ManualResetEventSlim(false);
            for (int t = 0; t < threads; t++)
            {
                int me = t;
                ts[t] = new Thread(() =>
                {
                    Pin(mask);
                    go.Wait();
                    if (dynamic) { int a; while ((a = Interlocked.Add(ref next, unit) - unit) < pieces) for (int i = a; i < Math.Min(pieces, a + unit); i++) res[i] = Work(i); }
                    else { int a = (int)((long)pieces * me / threads), b = (int)((long)pieces * (me + 1) / threads); for (int i = a; i < b; i++) res[i] = Work(i); }
                }) { IsBackground = true };
                ts[t].Start();
            }
            Thread.Sleep(50);
            var sw = Stopwatch.StartNew();
            go.Set();
            foreach (var t in ts) t.Join();
            double sec = sw.Elapsed.TotalSeconds;
            double sum = 0; for (int i = 0; i < pieces; i++) sum += res[i]; sink += sum;   // committed by index: the same sum every time
            return sec;
        }

        static ulong LowestBit(ulong m) => m & (~m + 1);

        // two groups of threads at once; each group's own time in seconds (from the common start to its last thread)
        static (double a, double b) Together(int na, ulong ma, Action<int> wa, int nb, ulong mb, Action<int, Func<bool>> wb, bool bRunsUntilAEnds)
        {
            var go = new ManualResetEventSlim(false); var sw = new Stopwatch();
            long endA = 0, endB = 0; int leftA = na; volatile_flag = false;
            var ts = new List<Thread>();
            for (int t = 0; t < na; t++) { int me = t; ts.Add(new Thread(() => { Pin(ma); go.Wait(); wa(me); long e = sw.ElapsedTicks; InterlockedMax(ref endA, e); if (Interlocked.Decrement(ref leftA) == 0) volatile_flag = true; }) { IsBackground = true }); }
            for (int t = 0; t < nb; t++) { int me = t; ts.Add(new Thread(() => { Pin(mb); go.Wait(); wb(me, () => bRunsUntilAEnds && volatile_flag); long e = sw.ElapsedTicks; InterlockedMax(ref endB, e); }) { IsBackground = true }); }
            foreach (var t in ts) t.Start();
            Thread.Sleep(50);
            sw.Start(); go.Set();
            foreach (var t in ts) t.Join();
            return (endA / (double)Stopwatch.Frequency, endB / (double)Stopwatch.Frequency);
        }
        static volatile bool volatile_flag;
        static void InterlockedMax(ref long x, long v) { long c; while ((c = Interlocked.Read(ref x)) < v && Interlocked.CompareExchange(ref x, v, c) != c) { } }

        // ---- grids ----
        const int Wall = 10000;
        static int[] MakeGrid(int n, uint seed)
        {
            var g = new int[n * n]; uint r = seed;
            for (int i = 0; i < g.Length; i++) { r = r * 1664525 + 1013904223; g[i] = (r >> 24) < 26 ? Wall : (int)((r >> 8) & 63); }
            return g;
        }
        // for each inner cell: how many of the 9 cells around it (itself included) can be walked, plus its own cost
        static void PassRows(int[] src, int[] dst, int w, int z0, int z1)
        {
            for (int z = Math.Max(1, z0); z < Math.Min(z1, w - 1); z++)
            {
                int row = z * w;
                for (int x = 1; x < w - 1; x++) dst[row + x] = Cell(src, row + x, w);
            }
        }
        static void PassCols(int[] src, int[] dst, int w, int x0, int x1)
        {
            for (int x = Math.Max(1, x0); x < Math.Min(x1, w - 1); x++)
                for (int z = 1; z < w - 1; z++) dst[z * w + x] = Cell(src, z * w + x, w);
        }
        static void PassBlock(int[] src, int[] dst, int w, int b, int block)
        {
            int per = (w + b - 1) / b, bz = block / per, bx = block % per;
            int z0 = Math.Max(1, bz * b), z1 = Math.Min(w - 1, bz * b + b), x0 = Math.Max(1, bx * b), x1 = Math.Min(w - 1, bx * b + b);
            for (int z = z0; z < z1; z++) { int row = z * w; for (int x = x0; x < x1; x++) dst[row + x] = Cell(src, row + x, w); }
        }
        static int Cell(int[] g, int i, int w)
        {
            int n = 0;
            if (g[i - w - 1] < Wall) n++; if (g[i - w] < Wall) n++; if (g[i - w + 1] < Wall) n++;
            if (g[i - 1] < Wall) n++; if (g[i] < Wall) n++; if (g[i + 1] < Wall) n++;
            if (g[i + w - 1] < Wall) n++; if (g[i + w] < Wall) n++; if (g[i + w + 1] < Wall) n++;
            return n * 1024 + (g[i] & 1023);
        }
        static long Sum(int[] a) { long s = 0; for (int i = 0; i < a.Length; i++) s += a[i]; return s; }

        static double Ms(Action a, int reps = 3)
        {
            double best = double.MaxValue;
            for (int r = 0; r < reps; r++) { var sw = Stopwatch.StartNew(); a(); best = Math.Min(best, sw.Elapsed.TotalMilliseconds); }
            return best;
        }

        // ---- the map, on the game's thread (the game is paused) ----
        void MapOnGameThread(Map map)
        {
            int w = map.Size.x, h = map.Size.z; mapW = w; mapH = h; mapName = $"{w} x {h}";
            var idx = map.cellIndices;
            long a1 = 0, a2 = 0, b1 = 0, b2 = 0; double f1 = 0, f2 = 0;
            double walkRows = Ms(() => { a1 = 0; for (int z = 0; z < h; z++) for (int x = 0; x < w; x++) if (new IntVec3(x, 0, z).Walkable(map)) a1++; });
            double walkCols = Ms(() => { a2 = 0; for (int x = 0; x < w; x++) for (int z = 0; z < h; z++) if (new IntVec3(x, 0, z).Walkable(map)) a2++; });
            double fertRows = Ms(() => { f1 = 0; for (int z = 0; z < h; z++) for (int x = 0; x < w; x++) f1 += new IntVec3(x, 0, z).GetTerrain(map).fertility; });
            double fertCols = Ms(() => { f2 = 0; for (int x = 0; x < w; x++) for (int z = 0; z < h; z++) f2 += new IntVec3(x, 0, z).GetTerrain(map).fertility; });
            var tg = map.thingGrid;
            double thingRows = Ms(() => { b1 = 0; for (int z = 0; z < h; z++) for (int x = 0; x < w; x++) b1 += tg.ThingsListAtFast(idx.CellToIndex(x, z)).Count; });
            double thingCols = Ms(() => { b2 = 0; for (int x = 0; x < w; x++) for (int z = 0; z < h; z++) b2 += tg.ThingsListAtFast(idx.CellToIndex(x, z)).Count; });
            mapPart.AppendLine($"  the loaded map ({mapName}, {w * h:N0} cells), the game's own lookups on its own thread, along rows / down columns:");
            mapPart.AppendLine($"    can a pawn walk here: {walkRows:0.0} / {walkCols:0.0} ms ({walkCols / Math.Max(walkRows, 0.001):0.0}x), same count {(a1 == a2 ? "yes" : "NO")} ({a1:N0} walkable)");
            mapPart.AppendLine($"    the ground's fertility: {fertRows:0.0} / {fertCols:0.0} ms ({fertCols / Math.Max(fertRows, 0.001):0.0}x), same sum {(Math.Abs(f1 - f2) < 1e-3 * Math.Max(1, Math.Abs(f1)) ? "yes" : "NO")}");
            mapPart.AppendLine($"    things standing in each cell: {thingRows:0.0} / {thingCols:0.0} ms ({thingCols / Math.Max(thingRows, 0.001):0.0}x), same count {(b1 == b2 ? "yes" : "NO")} ({b1:N0})");
            // copies for the threaded tests
            mapCost = map.pathing.Normal.pathGrid.Grid_Unsafe.ToArray();
            var top = map.terrainGrid.topGrid; mapFert = new float[top.Length];
            for (int i = 0; i < top.Length; i++) mapFert[i] = top[i]?.fertility ?? 0f;
        }

        void Run()
        {
            var sb = new StringBuilder();
            try
            {
                sb.AppendLine("\n==================== Core test " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
                sb.AppendLine("  " + HardwareInfo.Describe());
                ulong fast = HardwareInfo.fastMask, slow = HardwareInfo.slowMask;
                int all = Environment.ProcessorCount;
                Timed(all, 0, true, 512);   // warm up the code
                if (HardwareInfo.Hybrid)
                {
                    int few = 256;
                    double f1 = Timed(1, LowestBit(fast), true, few), s1 = Timed(1, LowestBit(slow), true, few);
                    sb.AppendLine($"  one thread, {few} pieces: performance core {f1:0.00} s, efficiency core {s1:0.00} s -> an efficiency core does {f1 / s1 * 100:0}% of a performance core's work");
                    ulong oneEach = HardwareInfo.fastOnePerCore;
                    double fAll = Timed(HardwareInfo.fastThreads, fast, true), fOne = Timed(HardwareInfo.fastCores, oneEach, true), sAll = Timed(HardwareInfo.slowThreads, slow, true);
                    double aDyn = Timed(all, 0, true), aEven = Timed(all, 0, false);
                    sb.AppendLine($"  all {Pieces} pieces: all {all} threads, small pieces {aDyn:0.00} s; all threads, equal parts in advance {aEven:0.00} s ({(aEven / aDyn - 1) * 100:+0;-0}% for the even split)");
                    sb.AppendLine($"    performance cores only: {HardwareInfo.fastThreads} threads {fAll:0.00} s, one thread per core ({HardwareInfo.fastCores}) {fOne:0.00} s; efficiency cores only ({HardwareInfo.slowThreads} threads) {sAll:0.00} s");
                }
                else
                {
                    double aDyn = Timed(all, 0, true), aEven = Timed(all, 0, false), one = Timed(1, 0, true, 256);
                    sb.AppendLine($"  one kind of core. One thread, 256 pieces: {one:0.00} s. All {Pieces} pieces on {all} threads: small pieces {aDyn:0.00} s, equal parts {aEven:0.00} s");
                }
                Units(sb, all);
                if (HardwareInfo.Hybrid) Simultaneous(sb);
                Bandwidth(sb, all);
                Grids(sb, all);
                if (mapCost != null) MapGrids(sb, all);
                AutoPlacement(sb, all);
                sb.Append(mapPart);
                sb.AppendLine("  " + WorkScheduler.Describe());
            }
            catch (Exception e) { sb.AppendLine("  failed: " + e); }
            result = sb.ToString();
            done = true;
        }

        // how many pieces to take at a time
        static void Units(StringBuilder sb, int all)
        {
            var parts = new List<string>();
            foreach (int u in new[] { 1, 4, 16, 64, 256 }) parts.Add($"{u} at a time {Timed(all, 0, true, Pieces, u):0.00} s");
            parts.Add($"equal parts {Timed(all, 0, false):0.00} s");
            double pool = Ms(() => { var res = new double[Pieces]; WorkScheduler.For(Pieces, 1, (a, b) => { for (int i = a; i < b; i++) res[i] = Work(i); }); sink += res.Sum(); }, 1);
            double par = Ms(() => { var res = new double[Pieces]; System.Threading.Tasks.Parallel.For(0, Pieces, i => res[i] = Work(i)); sink += res.Sum(); }, 1);
            sb.AppendLine($"  number work, {Pieces} pieces on {all} threads, pieces taken: {string.Join(", ", parts)}; the mod's worker threads {pool / 1000:0.00} s; .NET Parallel.For {par / 1000:0.00} s");
        }

        // performance and efficiency cores busy at the same time
        static void Simultaneous(StringBuilder sb)
        {
            ulong fast = HardwareInfo.oneEachOrAll(), slow = HardwareInfo.slowMask;
            int nf = HardwareInfo.fastCores, ns = HardwareInfo.slowThreads;
            const int P = 1024, per = PerPiece;
            Action<int> numbersOnFast(int[] next, double[] res) => me => { int i; while ((i = Interlocked.Increment(ref next[0]) - 1) < P) res[i] = Work(i, per); };
            // alone
            double fastAlone = Together(nf, HardwareInfo.fastOnePerCore, numbersOnFast(new int[1], new double[P]), 0, 0, null, false).a;
            double slowAlone = Together(ns, slow, numbersOnFast(new int[1], new double[P]), 0, 0, null, false).a;
            // both on number work, each with its own pieces
            var nx = new int[1]; var rs = new double[P];
            var both = Together(nf, HardwareInfo.fastOnePerCore, numbersOnFast(new int[1], new double[P]), ns, slow, (me, stop) => { int i; while ((i = Interlocked.Increment(ref nx[0]) - 1) < P) rs[i] = Work(i, per); }, false);
            // number work on the performance cores while the efficiency cores read memory as fast as they can
            var big = new long[64 << 20];   // 512 MB
            for (int i = 0; i < big.Length; i += 512) big[i] = i;
            long[] streamed = new long[ns];
            var withStream = Together(nf, HardwareInfo.fastOnePerCore, numbersOnFast(new int[1], new double[P]), ns, slow, (me, stop) =>
            {
                long s = 0; int len = big.Length / ns, a = me * len;
                while (!stop()) { for (int i = a; i < a + len; i += 8) s += big[i]; streamed[me] += len * 8L; }
                sink += s;
            }, true);
            double gbs = streamed.Sum() / (1024.0 * 1024 * 1024) / Math.Max(withStream.b, 1e-6);
            sb.AppendLine($"  both kinds of cores at once ({nf} performance threads, one per core; {ns} efficiency threads; {P} pieces each):");
            sb.AppendLine($"    number work alone: performance {fastAlone:0.00} s, efficiency {slowAlone:0.00} s; both at the same time: performance {both.a:0.00} s ({(both.a / fastAlone - 1) * 100:+0;-0}%), efficiency {both.b:0.00} s ({(both.b / slowAlone - 1) * 100:+0;-0}%)");
            sb.AppendLine($"    performance-core number work while the efficiency cores read memory ({gbs:0.0} GB/s): {withStream.a:0.00} s ({(withStream.a / fastAlone - 1) * 100:+0;-0}%)");
            big = null; GC.Collect();
        }

        // reading one large array with more and more threads
        static void Bandwidth(StringBuilder sb, int all)
        {
            var big = new long[128 << 20];   // 1 GB
            for (int i = 0; i < big.Length; i++) big[i] = i;
            double GBs(int threads, ulong mask)
            {
                var ts = new Thread[threads]; var go = new ManualResetEventSlim(false); var sums = new long[threads];
                for (int t = 0; t < threads; t++)
                {
                    int me = t;
                    ts[t] = new Thread(() =>
                    {
                        Pin(mask); go.Wait();
                        long s = 0; long a = (long)big.Length * me / threads, b = (long)big.Length * (me + 1) / threads;
                        for (int rep = 0; rep < 2; rep++) for (long i = a; i < b; i++) s += big[i];
                        sums[me] = s;
                    }) { IsBackground = true };
                    ts[t].Start();
                }
                Thread.Sleep(30);
                var sw = Stopwatch.StartNew(); go.Set();
                foreach (var t in ts) t.Join();
                sink += sums.Sum();
                return 2.0 * big.Length * 8 / (1024.0 * 1024 * 1024) / sw.Elapsed.TotalSeconds;
            }
            GBs(all, 0);
            var parts = new List<string>();
            foreach (int n in new[] { 1, 2, 4, 8, 12, 16, 24, all }.Where(n => n <= all).Distinct()) parts.Add($"{n}: {GBs(n, 0):0.0}");
            string kinds = HardwareInfo.Hybrid ? $"; performance cores only ({HardwareInfo.fastThreads} threads) {GBs(HardwareInfo.fastThreads, HardwareInfo.fastMask):0.0}, one per performance core ({HardwareInfo.fastCores}) {GBs(HardwareInfo.fastCores, HardwareInfo.oneEachOrAll()):0.0}, efficiency cores only ({HardwareInfo.slowThreads}) {GBs(HardwareInfo.slowThreads, HardwareInfo.slowMask):0.0}" : "";
            sb.AppendLine($"  memory bandwidth, reading a 1 GB array, GB/s by threads: {string.Join(", ", parts)}{kinds}");
            big = null; GC.Collect();
        }

        // the 3 x 3 pass over grids of different sizes
        static void Grids(StringBuilder sb, int all)
        {
            sb.AppendLine("  3 x 3 neighbourhood pass over a grid of ints (10% walls), ns per cell; one thread along rows / down columns; all threads by rows, 4 rows a piece:");
            int[] big4 = null, out4 = null;
            foreach (int n in new[] { 250, 500, 1000, 2000, 4000 })
            {
                var g = MakeGrid(n, 12345); var d1 = new int[n * n]; var d2 = new int[n * n]; var d3 = new int[n * n];
                int reps = n <= 1000 ? 5 : 2; double cells = (double)n * n;
                double rows = Ms(() => PassRows(g, d1, n, 0, n), reps), cols = Ms(() => PassCols(g, d2, n, 0, n), reps);
                double par = Ms(() => WorkScheduler.For(n, 4, (a, b) => PassRows(g, d3, n, a, b)), reps);
                bool same = Sum(d1) == Sum(d2) && Sum(d1) == Sum(d3);
                sb.AppendLine($"    {n,4} x {n,-4} ({n * n * 4 / 1024.0 / 1024:0.#} MB): rows {rows * 1e6 / cells:0.00}, columns {cols * 1e6 / cells:0.00} ({cols / Math.Max(rows, 1e-6):0.0}x), all threads {par * 1e6 / cells:0.000} ({rows / Math.Max(par, 1e-6):0.0}x faster than one); same sums {(same ? "yes" : "NO")}");
                if (n == 4000) { big4 = g; out4 = d1; }
            }
            // square blocks against row strips, and rows per piece, on the two big sizes
            foreach (int n in new[] { 1000, 4000 })
            {
                var g = n == 4000 ? big4 : MakeGrid(n, 12345); var want = new int[n * n]; PassRows(g, want, n, 0, n); long wantSum = Sum(want);
                var d = new int[n * n]; int reps = n <= 1000 ? 5 : 3; bool ok = true;
                var parts = new List<string>();
                foreach (int b in new[] { 8, 16, 32, 64, 128 })
                {
                    int per = (n + b - 1) / b, blocks = per * per;
                    Array.Clear(d, 0, d.Length);
                    double t = Ms(() => WorkScheduler.For(blocks, 1, (a, e) => { for (int k = a; k < e; k++) PassBlock(g, d, n, b, k); }), reps);
                    ok &= Sum(d) == wantSum; parts.Add($"{b}x{b} {t:0.00}");
                }
                var rowsParts = new List<string>();
                foreach (int r in new[] { 1, 4, 16, 64 })
                {
                    Array.Clear(d, 0, d.Length);
                    double t = Ms(() => WorkScheduler.For(n, r, (a, e) => PassRows(g, d, n, a, e)), reps);
                    ok &= Sum(d) == wantSum; rowsParts.Add($"{r} {t:0.00}");
                }
                Array.Clear(d, 0, d.Length);
                double even = Ms(() => WorkScheduler.For(n, (n + all - 1) / all, (a, e) => PassRows(g, d, n, a, e)), reps); ok &= Sum(d) == wantSum;
                Array.Clear(d, 0, d.Length);
                double par = Ms(() => System.Threading.Tasks.Parallel.For(0, n, z => PassRows(g, d, n, z, z + 1)), reps); ok &= Sum(d) == wantSum;
                string kinds = "";
                if (HardwareInfo.Hybrid)
                {
                    Array.Clear(d, 0, d.Length);
                    double f = Ms(() => WorkScheduler.For(n, 4, (a, e) => PassRows(g, d, n, a, e), WorkScheduler.Cores.Fast), reps); ok &= Sum(d) == wantSum;
                    Array.Clear(d, 0, d.Length);
                    double sl = Ms(() => WorkScheduler.For(n, 4, (a, e) => PassRows(g, d, n, a, e), WorkScheduler.Cores.Slow), reps); ok &= Sum(d) == wantSum;
                    kinds = $"; 4 rows a piece on the performance-core threads {f:0.00}, on the efficiency-core threads {sl:0.00}";
                }
                sb.AppendLine($"    {n} x {n}, all threads, ms: square blocks {string.Join(", ", parts)}; rows per piece {string.Join(", ", rowsParts)}; equal parts {even:0.00}; .NET Parallel.For by row {par:0.00}{kinds}; same sums {(ok ? "yes" : "NO")}");
            }
        }

        // the workload-aware placement against fixed choices, on jobs from tiny to bigger than the caches: the same 3 x 3
        // pass by rows on grids of 32 to 4000 cells a side (each run is the best of several; the first workload-aware
        // run of each size measures the cost, so it is run once before timing)
        static void AutoPlacement(StringBuilder sb, int all)
        {
            var parts = new List<string>();
            bool ok = true;
            foreach (int n in new[] { 32, 64, 128, 256, 500, 1000, 2000, 4000 })
            {
                var g = MakeGrid(n, 777); var want = new int[n * n]; var d = new int[n * n];
                int reps = n <= 500 ? 21 : n <= 1000 ? 7 : 3;
                double one = Ms(() => PassRows(g, want, n, 0, n), reps); long wantSum = Sum(want);
                double any = Ms(() => WorkScheduler.For(n, 4, (a, e) => PassRows(g, d, n, a, e)), reps); ok &= Sum(d) == wantSum;
                Array.Clear(d, 0, d.Length);
                double fast = HardwareInfo.Hybrid ? Ms(() => WorkScheduler.For(n, 4, (a, e) => PassRows(g, d, n, a, e), WorkScheduler.Cores.Fast), reps) : any; ok &= Sum(d) == wantSum;
                var kind = n >= 2000 ? WorkScheduler.Workload.Memory : WorkScheduler.Workload.Compute;
                string key = "core test " + n;
                Array.Clear(d, 0, d.Length);
                WorkScheduler.Auto(key, n, (a, e) => PassRows(g, d, n, a, e), kind); ok &= Sum(d) == wantSum;
                Array.Clear(d, 0, d.Length);
                double auto = Ms(() => WorkScheduler.Auto(key, n, (a, e) => PassRows(g, d, n, a, e), kind), reps); ok &= Sum(d) == wantSum;
                double best = Math.Min(one, Math.Min(any, fast));
                parts.Add($"{n}: one thread {Fmt(one)}, all cores {Fmt(any)}, performance cores {Fmt(fast)}, workload-aware {Fmt(auto)} ({(auto <= best * 1.05 ? "as good as the best" : $"{auto / best:0.00}x the best")})");
            }
            sb.AppendLine("  workload-aware placement, 3 x 3 pass by rows, ms (grid side: ...): " + string.Join("; ", parts) + $"; same sums {(ok ? "yes" : "NO")}");
            sb.AppendLine("    " + WorkScheduler.DescribeAuto());
        }
        static string Fmt(double ms) => ms < 1 ? ms.ToString("0.000") : ms.ToString("0.00");

        // the loaded map's own grids, copied
        void MapGrids(StringBuilder sb, int all)
        {
            int w = mapW; if (mapH != w) { sb.AppendLine("  map grids: not square, skipped"); return; }
            var g = mapCost; var d1 = new int[g.Length]; var d2 = new int[g.Length]; var d3 = new int[g.Length]; var d4 = new int[g.Length];
            for (int i = 0; i < g.Length; i++) if (g[i] >= Wall) g[i] = Wall;
            double rows = Ms(() => PassRows(g, d1, w, 0, w), 7), cols = Ms(() => PassCols(g, d2, w, 0, w), 7);
            double par = Ms(() => WorkScheduler.For(w, 4, (a, b) => PassRows(g, d3, w, a, b)), 7);
            int bl = (w + 31) / 32;
            double blocks = Ms(() => WorkScheduler.For(bl * bl, 1, (a, b) => { for (int k = a; k < b; k++) PassBlock(g, d4, w, 32, k); }), 7);
            bool same = Sum(d1) == Sum(d2) && Sum(d1) == Sum(d3) && Sum(d1) == Sum(d4);
            double fr = 0, fc = 0;
            var f = mapFert;
            double fRows = Ms(() => { double s = 0; for (int z = 0; z < w; z++) for (int x = 0; x < w; x++) s += f[z * w + x]; fr = s; }, 7);
            double fCols = Ms(() => { double s = 0; for (int x = 0; x < w; x++) for (int z = 0; z < w; z++) s += f[z * w + x]; fc = s; }, 7);
            sb.AppendLine($"  the loaded map's path costs ({mapName}), 3 x 3 pass, ms: one thread rows {rows:0.00}, columns {cols:0.00} ({cols / Math.Max(rows, 1e-6):0.0}x); all threads 4 rows a piece {par:0.00}, 32 x 32 blocks {blocks:0.00}; same sums {(same ? "yes" : "NO")}; its fertility grid summed along rows {fRows:0.00} ms, down columns {fCols:0.00} ms");
        }
    }
}
