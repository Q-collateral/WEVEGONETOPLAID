using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // Garbage collections in each map generation step (collections of each generation and the time the game stood
    // still for them), next to the step's time.
    public static class StepGc
    {
        sealed class Acc { public int g0, g1, g2; public double pauseMs; }
        static readonly Dictionary<string, Acc> by = new Dictionary<string, Acc>();
        static readonly object L = new object();
        public static string current;
        public static void Reset() { lock (L) by.Clear(); }
        public static (int, int, int, TimeSpan) Now() => (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalPauseDuration());
        public static void Add(string step, (int g0, int g1, int g2, TimeSpan p) a)
        {
            var b = Now();
            lock (L)
            {
                if (!by.TryGetValue(step, out var x)) by[step] = x = new Acc();
                x.g0 += b.Item1 - a.g0; x.g1 += b.Item2 - a.g1; x.g2 += b.Item3 - a.g2; x.pauseMs += (b.Item4 - a.p).TotalMilliseconds;
            }
        }
        public static string Top(int n)
        {
            lock (L)
                return by.Count == 0 ? "" : string.Join(", ", by.Where(k => k.Value.g0 > 0).OrderByDescending(k => k.Value.pauseMs).Take(n)
                    .Select(k => $"{k.Key} {k.Value.g0}/{k.Value.g1}/{k.Value.g2} ({k.Value.pauseMs:0} ms)"));
        }
    }

    // Everything that happens from "new game" to the map on the screen, in order, with nothing left out: the game's steps, what it does before, between and after them, and the larger pieces inside. For each: the time, how many cores were busy, how long
    // the game stood still for memory clean-ups, how much memory was asked for, and what the game held afterwards. Only in tests.
    public static class MakingTable
    {
        sealed class Row { public string name, inside; public int depth, n; public double s, cpu, pause, held, objects, asked; public int g0, g1, g2; public long things = -1; }
        struct Open { public Row row; public long t; public bool big; public double cpu; public long asked; public (int, int, int, TimeSpan) gc; }
        static readonly List<Row> rows = new List<Row>(); static readonly Dictionary<string, Row> by = new Dictionary<string, Row>(); static readonly Stack<Open> open = new Stack<Open>(); static readonly object L = new object(); static Open gap; static string last = ""; static bool on; static int owner;
        static double Cpu() { try { using var p = Process.GetCurrentProcess(); return p.TotalProcessorTime.TotalSeconds; } catch { return 0; } }
        static Open Now(Row r, bool big) => new Open { row = r, big = big, cpu = big ? Cpu() : 0, asked = big ? GC.GetTotalAllocatedBytes(false) : 0, gc = big ? StepGc.Now() : default, t = Stopwatch.GetTimestamp() };
        static Row Get(string name, string inside, int depth) { string k = inside + "|" + name; if (!by.TryGetValue(k, out var r)) { by[k] = r = new Row { name = name, inside = inside, depth = depth }; rows.Add(r); } return r; }
        static void Add(Row r, in Open o)
        {
            r.n++; r.s += (Stopwatch.GetTimestamp() - o.t) / (double)Stopwatch.Frequency; if (!o.big) return;
            r.cpu += Cpu() - o.cpu; r.asked += (GC.GetTotalAllocatedBytes(false) - o.asked) / 1048576.0; var g = StepGc.Now(); r.g0 += g.Item1 - o.gc.Item1; r.g1 += g.Item2 - o.gc.Item2; r.g2 += g.Item3 - o.gc.Item3; r.pause += (g.Item4 - o.gc.Item4).TotalSeconds; var m = PeakMemory.Now(); r.held = m.committed; r.objects = m.heap;
        }
        // what is being done now, for the thread that watches
        public static volatile string Current = "";
        public static void Reset() { Current = ""; lock (L) { rows.Clear(); by.Clear(); open.Clear(); last = "the start"; owner = 0; on = true; gap = Now(null, true); } }
        internal static void Begin(string name, bool big)
        {
            if (!on) return; lock (L)
            {
                int me = Environment.CurrentManagedThreadId; if (open.Count > 0 && me != owner) return; owner = me;
                if (open.Count == 0) { big = true; var g = Get("(between: " + last + " and " + name + ")", "", 0); Add(g, gap); }
                if (open.Count == 0) Current = name; open.Push(Now(Get(name, open.Count == 0 ? "" : open.Peek().row.inside + "/" + open.Peek().row.name, open.Count), big));
            }
        }
        internal static void End(Map map)
        {
            if (!on) return; lock (L)
            {
                if (open.Count == 0 || Environment.CurrentManagedThreadId != owner) return; var o = open.Pop(); Add(o.row, o); if (o.big) try { o.row.things = map?.listerThings?.AllThings.Count ?? -1; } catch { }
                if (open.Count == 0) { Current = ""; last = o.row.name; gap = Now(null, true); }
            }
        }
        public static string Table()
        {
            lock (L)
            {
                if (!on) return ""; if (open.Count == 0) { Add(Get("(after: " + last + ", until the map is on the screen)", "", 0), gap); } on = false; double all = Math.Max(1e-9, rows.Where(r => r.depth == 0).Sum(r => r.s));
                var sb = new System.Text.StringBuilder("order\tpart\tinside\ttimes\tseconds\tshare_%\tcores_busy\tclean_up_s\tyoung\tmiddle\tfull\tasked_for_MB\tmemory_after_MB\tobjects_after_MB\tthings_after\n"); int k = 0; string N(double v, string f) => v.ToString(f, System.Globalization.CultureInfo.InvariantCulture);
                void Put(Row r)
                {
                    sb.Append($"{++k}\t{new string(' ', r.depth * 2)}{r.name}\t{r.inside.TrimStart('/')}\t{r.n}\t{N(r.s, "0.000")}\t{N(r.s / all * 100, "0.0")}\t"); bool big = r.held > 0; sb.Append(big ? $"{N(r.cpu / Math.Max(r.s, 1e-3), "0.0")}\t{N(r.pause, "0.000")}\t{r.g0}\t{r.g1}\t{r.g2}\t{N(r.asked, "0")}\t{N(r.held, "0")}\t{N(r.objects, "0")}\t{(r.things < 0 ? "" : r.things.ToString())}\n" : "\t\t\t\t\t\t\t\t\n");
                    string mine = r.inside + "/" + r.name; foreach (var c in rows) if (c.depth == r.depth + 1 && c.inside == mine) Put(c);
                }
                foreach (var r in rows.ToArray()) if (r.depth == 0) Put(r); sb.Append($"\tall together\t\t\t{N(all, "0.000")}\t100\t{N(rows.Where(r => r.depth == 0).Sum(r => r.cpu) / all, "0.0")}\t{N(rows.Where(r => r.depth == 0).Sum(r => r.pause), "0.000")}\n"); return sb.ToString();
            }
        }
        // the slowest parts in one line
        public static string Top(int n) { lock (L) { double all = Math.Max(1e-9, rows.Where(r => r.depth == 0).Sum(r => r.s)); return string.Join(", ", rows.Where(r => r.depth == 0).OrderByDescending(r => r.s).Take(n).Select(r => $"{r.name} {r.s:0.0} s ({r.s / all * 100:0}%)")); } }

        // what isn't a step of the game, with the name it gets in the table
        [HarmonyPatch, BenchOnly]
        static class Patch_Parts
        {
            static readonly Dictionary<MethodBase, (string name, bool big)> names = new Dictionary<MethodBase, (string, bool)>();
            static IEnumerable<MethodBase> TargetMethods()
            {
                void P(Type t, string m, string name, bool big = true, Type[] args = null) { MethodInfo x = null; try { x = args == null ? AccessTools.DeclaredMethod(t, m) : AccessTools.DeclaredMethod(t, m, args); } catch { } if (x == null || x.IsAbstract) Log.Message($"[Gone to Plaid] step table: no {t?.Name}.{m}"); else names[x] = (name, big); }
                names.Clear(); P(typeof(RimWorld.Planet.WorldGenerator), "GenerateWorld", "making the planet"); P(typeof(Map), "ConstructComponents", "the map's tables"); P(typeof(Map), "FinalizeInit", "the map made ready");
                P(typeof(Verse.AI.Pathing), "RecalculateAllPerceivedPathCosts", "walking costs of all tiles"); P(typeof(RegionAndRoomUpdater), "RebuildAllRegionsAndRooms", "all areas and rooms"); P(typeof(RegionAndRoomUpdater), "RegenerateNewRegionsFromDirtyCells", "areas after a change", false); P(typeof(RegionAndRoomUpdater), "CreateOrUpdateRooms", "rooms after a change", false);
                P(typeof(PowerNetManager), "UpdatePowerNetsAndConnections_First", "power nets", false); P(typeof(Verse.AI.AvoidGrid), "Regenerate", "tiles to avoid"); P(typeof(ListerFilthInHomeArea), "RebuildAll", "dirt in the home area"); P(typeof(ResourceCounter), "UpdateResourceCounts", "resources counted"); P(typeof(WealthWatcher), "ForceRecount", "wealth counted");
                P(typeof(WaterBodyTracker), "ConstructBodies", "lakes and seas"); P(typeof(MapPlantGrowthRateCalculator), "BuildFor", "how fast plants grow here", true, new[] { typeof(PlanetTile) }); P(typeof(MapDrawer), "RegenerateEverythingNow", "the first picture"); P(typeof(FogGrid), "SetAllFogged", "fog over everything"); P(typeof(PawnGenerator), "GeneratePawn", "people and animals made", false, new[] { typeof(PawnGenerationRequest) });
                return names.Keys.ToList();
            }
            [HarmonyPriority(Priority.First)] static void Prefix(MethodBase __originalMethod, out bool __state) { __state = on && names.TryGetValue(__originalMethod, out var x) && Go(x); static bool Go((string, bool) x) { Begin(x.Item1, x.Item2); return true; } }
            static Exception Finalizer(object __instance, bool __state, Exception __exception) { if (__state) End(__instance as Map ?? MapGenerator.mapBeingGenerated); return __exception; }
        }
    }

    // What adding a thing to the thing lists costs while the map is made (ListerThings.Add, for the map's lists and
    // each region's): calls, time, how often one of the thing's lists had to grow, how many entries were copied when
    // it did, and how much of the time was in calls during which a garbage collection ran (the profiler puts a
    // collection's time on whatever was allocating when it started, here the list growing). Only while a benchmark
    // makes a map.
    [HarmonyPatch(typeof(ListerThings), nameof(ListerThings.Add)), BenchOnly]
    public static class ListerAddMeter
    {
        public static volatile bool On;
        sealed class Acc { public long calls, ticks, grewCalls, grewTicks, growths, copied, gcCalls, gcTicks, slow; public int biggest; }
        static readonly Acc map = new Acc(), region = new Acc();
        static readonly AccessTools.FieldRef<ListerThings, Dictionary<ThingDef, List<Thing>>> byDef = AccessTools.FieldRefAccess<ListerThings, Dictionary<ThingDef, List<Thing>>>("listsByDef");
        static readonly AccessTools.FieldRef<ListerThings, List<Thing>[]> byGroup = AccessTools.FieldRefAccess<ListerThings, List<Thing>[]>("listsByGroup");
        [ThreadStatic] static int[] caps, counts;
        public struct State { public long t0; public int gc0, defCap, defCount; public bool on; }

        public static void Reset() { lock (map) { Clear(map); Clear(region); } }
        static void Clear(Acc a) { a.calls = a.ticks = a.grewCalls = a.grewTicks = a.growths = a.copied = a.gcCalls = a.gcTicks = a.slow = 0; a.biggest = 0; }

        [HarmonyPriority(Priority.Last)]
        static void Prefix(ListerThings __instance, Thing t, out State __state)
        {
            __state = default;
            if (!On || t == null) return;
            __state.on = true;
            var groups = byGroup(__instance);
            if (groups != null)
            {
                if (caps == null || caps.Length < groups.Length) { caps = new int[groups.Length]; counts = new int[groups.Length]; }
                for (int i = 0; i < groups.Length; i++) { var l = groups[i]; caps[i] = l?.Capacity ?? -1; counts[i] = l?.Count ?? 0; }
            }
            var d = byDef(__instance);
            if (d != null && d.TryGetValue(t.def, out var dl)) { __state.defCap = dl.Capacity; __state.defCount = dl.Count; } else __state.defCap = -1;
            __state.gc0 = GC.CollectionCount(0);
            __state.t0 = Stopwatch.GetTimestamp();
        }

        [HarmonyPriority(Priority.First)]
        static void Postfix(ListerThings __instance, Thing t, State __state)
        {
            if (!__state.on) return;
            long dt = Stopwatch.GetTimestamp() - __state.t0;
            bool gc = GC.CollectionCount(0) != __state.gc0;
            int growths = 0; long copied = 0; int biggest = 0;
            var groups = byGroup(__instance);
            if (groups != null && caps != null)
                for (int i = 0; i < groups.Length && i < caps.Length; i++)
                {
                    var l = groups[i];
                    if (l != null && caps[i] >= 0 && l.Capacity != caps[i]) { growths++; copied += counts[i]; biggest = Math.Max(biggest, l.Capacity); }
                }
            var d = byDef(__instance);
            if (__state.defCap >= 0 && d != null && d.TryGetValue(t.def, out var dl) && dl.Capacity != __state.defCap) { growths++; copied += __state.defCount; biggest = Math.Max(biggest, dl.Capacity); }
            var a = __instance.use == ListerThingsUse.Region ? region : map;
            lock (map)
            {
                a.calls++; a.ticks += dt;
                if (growths > 0) { a.grewCalls++; a.grewTicks += dt; a.growths += growths; a.copied += copied; a.biggest = Math.Max(a.biggest, biggest); }
                if (gc) { a.gcCalls++; a.gcTicks += dt; }
                if (dt * 10000 > Stopwatch.Frequency) a.slow++;   // over 100 µs
            }
        }

        static string One(string what, Acc a)
        {
            double f = 1000.0 / Stopwatch.Frequency;
            return $"{what}: {a.calls:N0} adds in {a.ticks * f:N0} ms; {a.grewCalls:N0} grew a list ({a.grewTicks * f:N0} ms, {a.growths:N0} lists grown, {a.copied:N0} entries copied, largest list {a.biggest:N0}); {a.gcCalls:N0} with a collection inside ({a.gcTicks * f:N0} ms); {a.slow:N0} over 100 µs";
        }
        public static string Describe() { lock (map) return map.calls + region.calls == 0 ? "" : One("map thing lists", map) + "; " + One("region thing lists", region); }
    }

    // Memory at its highest, not only what is left afterwards: the process's committed memory, its working set and
    // the managed heap, read 50 times a second on a background thread between Start and Stop.
    public static class PeakMemory
    {
        static Thread thread; static volatile bool running;
        static long peakPriv, peakWs, peakHeap, startPriv, startWs, startHeap, samples;
        static readonly Stopwatch clock = new Stopwatch(); static double peakAtS;
        public static bool Running => running;

        public static void Start()
        {
            Stop();
            Read(out startPriv, out startWs, out startHeap);
            peakPriv = startPriv; peakWs = startWs; peakHeap = startHeap; samples = 0; peakAtS = 0;
            clock.Restart();
            running = true;
            thread = new Thread(Loop) { IsBackground = true, Name = "plaid peak memory", Priority = ThreadPriority.BelowNormal };
            thread.Start();
        }

        public static void Stop()
        {
            if (!running) return;
            running = false;
            try { thread?.Join(200); } catch { }
            thread = null;
            Sample();
        }

        static void Loop()
        {
            while (running) { Sample(); Thread.Sleep(20); }
        }

        // committed, in memory, the garbage collector's heap, in MB
        public static (double committed, double working, double heap) Now() { Read(out long p, out long w, out long h); return (p / 1048576.0, w / 1048576.0, h / 1048576.0); }
        static void Sample()
        {
            Read(out long p, out long w, out long h);
            Interlocked.Increment(ref samples);
            if (p > Interlocked.Read(ref peakPriv)) { Interlocked.Exchange(ref peakPriv, p); peakAtS = clock.Elapsed.TotalSeconds; }
            if (w > Interlocked.Read(ref peakWs)) Interlocked.Exchange(ref peakWs, w);
            if (h > Interlocked.Read(ref peakHeap)) Interlocked.Exchange(ref peakHeap, h);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Counters
        {
            public uint cb, PageFaultCount;
            public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
        }
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern bool K32GetProcessMemoryInfo(IntPtr process, ref Counters c, uint size);
        static bool noApi;
        // the OS's own highest values over the whole life of the process (committed memory and working set)
        public static (long commitMb, long wsMb) LifetimePeaks()
        {
            if (!OperatingSystem.IsWindows() || noApi) return (-1, -1);
            try { var c = new Counters { cb = (uint)Marshal.SizeOf<Counters>() }; if (K32GetProcessMemoryInfo(GetCurrentProcess(), ref c, c.cb)) return ((long)(ulong)c.PeakPagefileUsage >> 20, (long)(ulong)c.PeakWorkingSetSize >> 20); }
            catch { noApi = true; }
            return (-1, -1);
        }

        // read straight from the OS on Windows (a few microseconds; the Process class walks every process on the machine)
        static void Read(out long priv, out long ws, out long heap)
        {
            priv = ws = 0;
            bool got = false;
            if (OperatingSystem.IsWindows() && !noApi)
            {
                try
                {
                    var c = new Counters { cb = (uint)Marshal.SizeOf<Counters>() };
                    if (K32GetProcessMemoryInfo(GetCurrentProcess(), ref c, c.cb)) { priv = (long)(ulong)c.PrivateUsage; ws = (long)(ulong)c.WorkingSetSize; got = true; }
                }
                catch { noApi = true; }
            }
            if (!got) { try { using var pr = Process.GetCurrentProcess(); priv = pr.PrivateMemorySize64; ws = pr.WorkingSet64; } catch { } }
            heap = GC.GetTotalMemory(false);
        }

        static string Lifetime() { var (c, w) = LifetimePeaks(); return c < 0 ? "" : $"; highest since the game started: {c:N0} MB committed, {w:N0} MB working set"; }
        public static long PeakPrivMb => Interlocked.Read(ref peakPriv) >> 20;
        public static long PeakWsMb => Interlocked.Read(ref peakWs) >> 20;
        public static long PeakHeapMb => Interlocked.Read(ref peakHeap) >> 20;
        public static long StartPrivMb => startPriv >> 20;

        public static string Describe() => $"peak memory: committed {PeakPrivMb:N0} MB (from {startPriv >> 20:N0}, +{(peakPriv - startPriv) >> 20:N0} MB, highest at {peakAtS:0.0} s), working set {PeakWsMb:N0} MB (from {startWs >> 20:N0}), managed heap {PeakHeapMb:N0} MB (from {startHeap >> 20:N0}); {samples:N0} readings" + Lifetime();
    }
}
