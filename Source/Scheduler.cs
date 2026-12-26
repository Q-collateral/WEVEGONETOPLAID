using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace GoneToPlaid
{
    // The mod's own worker threads, for work it splits up itself (nothing of the game's runs on them).
    //  - Work is handed out in small pieces from a shared counter: a thread that finishes early takes the next piece,
    //    so a slow core (or one the OS lends to something else) holds nobody up.
    //  - Each piece writes its results into its own place (by index), so the outcome is the same whichever thread did
    //    which piece and in whatever order they finished.
    //  - Three pools: any core (the OS chooses), performance cores only, efficiency cores only (asked to run in the
    //    OS's power-saving mode as well, for background work). On a chip with one kind of core all three are the same.
    //    Core choices apply only to these threads; the game's own threads and the garbage collector are left alone.
    //  - The thread that asks joins in, and waits until every piece is done.
    public static class WorkScheduler
    {
        public enum Cores { Any, Fast, Slow }

        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")] static extern UIntPtr SetThreadAffinityMask(IntPtr thread, UIntPtr mask);
        [StructLayout(LayoutKind.Sequential)] struct PowerThrottling { public uint Version, ControlMask, StateMask; }
        [DllImport("kernel32.dll")] static extern bool SetThreadInformation(IntPtr thread, int infoClass, ref PowerThrottling info, uint size);

        public static long jobs, pieces, inline, callerPieces;

        sealed class Job
        {
            public int count, unit, next, left;
            // guided: each piece is the part left shared out over twice the threads, but never under `unit` (big
            // pieces first, small ones at the end, so a slow core never holds a big piece when the rest are done)
            public bool guided; public int workers = 1, maxWorkers = int.MaxValue, joined;
            public Action<int, int> body;
            public Exception error;
            public long busy;   // time spent in pieces, all threads together
            public readonly ManualResetEventSlim done = new ManualResetEventSlim(false);
            public int Run(bool caller = false)
            {
                if (!caller && Interlocked.Increment(ref joined) >= maxWorkers) return 0;   // the asking thread is one of them
                int n = 0;
                while (true)
                {
                    int a, b;
                    if (guided)
                    {
                        a = Volatile.Read(ref next);
                        if (a >= count) return n;
                        int size = Math.Min(count - a, Math.Max(unit, (count - a) / (2 * workers)));
                        if (Interlocked.CompareExchange(ref next, a + size, a) != a) continue;
                        b = a + size;
                    }
                    else
                    {
                        a = Interlocked.Add(ref next, unit) - unit;
                        if (a >= count) return n;
                        b = Math.Min(count, a + unit);
                    }
                    long t = Stopwatch.GetTimestamp();
                    try { if (Volatile.Read(ref error) == null) body(a, b); }
                    catch (Exception e) { Interlocked.CompareExchange(ref error, e, null); }
                    Interlocked.Add(ref busy, Stopwatch.GetTimestamp() - t);
                    n++;
                    if (Interlocked.Add(ref left, -(b - a)) == 0) done.Set();
                }
            }
        }

        sealed class Pool
        {
            readonly object gate = new object();
            readonly Thread[] threads;
            public readonly long[] perThread;
            Job current; int generation;
            public int busy;   // 1 while a job runs: a second job (from inside the first, or from another thread) runs in place
            public int Size => threads.Length;

            public Pool(Cores kind, int size, ulong mask)
            {
                threads = new Thread[size];
                perThread = new long[size];
                for (int i = 0; i < size; i++)
                {
                    int me = i;
                    threads[i] = new Thread(() => Loop(me, kind, mask)) { IsBackground = true, Name = "plaid worker " + kind + " " + i };
                    threads[i].Start();
                }
            }

            void Loop(int me, Cores kind, ulong mask)
            {
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        if (mask != 0) SetThreadAffinityMask(GetCurrentThread(), (UIntPtr)mask);
                        if (kind == Cores.Slow)
                        {
                            // EcoQoS: the OS runs the thread slower and on efficiency cores where it can
                            var s = new PowerThrottling { Version = 1, ControlMask = 1, StateMask = 1 };
                            SetThreadInformation(GetCurrentThread(), 3, ref s, (uint)Marshal.SizeOf<PowerThrottling>());
                        }
                    }
                }
                catch { }
                int seen = 0;
                while (true) seen = Next(me, seen);
            }

            // One job, in a method of its own: a waiting thread's frame would otherwise still point at the last job, and through it at a whole old map
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            int Next(int me, int seen)
            {
                Wait(seen); Job j; lock (gate) { seen = generation; j = current; } if (j != null) perThread[me] += j.Run(); return seen;
            }
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            void Wait(int seen) { lock (gate) while (generation == seen) Monitor.Wait(gate); }

            public void Start(Job j) { lock (gate) { current = j; generation++; Monitor.PulseAll(gate); } }
            public void End() { lock (gate) current = null; }
        }

        static Pool any, fast, slow;
        static readonly object make = new object();

        static Pool Get(Cores kind)
        {
            if (kind != Cores.Any && !HardwareInfo.Hybrid) kind = Cores.Any;
            lock (make)
            {
                switch (kind)
                {
                    case Cores.Fast: return fast ??= new Pool(kind, Math.Max(1, HardwareInfo.fastThreads - 1), HardwareInfo.fastMask);
                    case Cores.Slow: return slow ??= new Pool(kind, Math.Max(1, HardwareInfo.slowThreads), HardwareInfo.slowMask);
                    default: return any ??= new Pool(kind, Math.Max(1, Environment.ProcessorCount - 1), 0);
                }
            }
        }

        public static int Threads(Cores kind) => Get(kind).Size + 1;

        // body(a, b) does items a .. b-1; pieces of `unit` items. Runs here, in order, if called from inside another
        // job or while the pool is busy with one.
        public static void For(int count, int unit, Action<int, int> body, Cores kind = Cores.Any) => Run(count, unit, body, kind, false, int.MaxValue, out _);

        // false: run in place (the pool is busy or the job is one piece). busyTicks: time spent in the pieces, all
        // threads together
        static bool Run(int count, int unit, Action<int, int> body, Cores kind, bool guided, int maxThreads, out long busyTicks)
        {
            busyTicks = 0;
            if (count <= 0) return true;
            unit = Math.Max(1, unit);
            HardwareInfo.Describe();   // the core masks
            var pool = Get(kind);
            if (count <= unit || maxThreads <= 1 || Interlocked.CompareExchange(ref pool.busy, 1, 0) != 0)
            {
                inline++;
                long t = Stopwatch.GetTimestamp();
                body(0, count);
                busyTicks = Stopwatch.GetTimestamp() - t;
                return false;
            }
            try
            {
                var j = new Job { count = count, unit = unit, left = count, body = body, guided = guided, workers = Math.Min(maxThreads, pool.Size + 1), maxWorkers = maxThreads };
                jobs++;
                pool.Start(j);
                int mine = j.Run(true);
                callerPieces += mine;
                j.done.Wait();
                pool.End(); j.body = null;     // every piece is done; whoever still holds the job doesn't hold what it worked on
                busyTicks = j.busy;
                if (j.error != null) throw new AggregateException("a worker piece failed", j.error);
            }
            finally { Volatile.Write(ref pool.busy, 0); }
            return true;
        }

        // ------------------------------------------------------------------------------------------------ by workload
        // What kind of work a job is, which decides where it goes:
        //  Compute: arithmetic on data that fits in the caches; scales with cores (all of them help).
        //  Memory: streams through more data than the caches hold; past the point where memory bandwidth runs out,
        //          more threads only queue for it (the core test measured where that is on this machine).
        //  Latency: something the game waits for right now and that is short; the fast cores only (no waiting for a
        //          slow core's last piece, no waking a parked one).
        //  Background: nothing waits for it; the efficiency cores only, in the OS's power-saving mode.
        public enum Workload { Compute, Memory, Latency, Background }

        // How a job is placed, from what it costs per item: the first time a job (by its key) runs, a few items are done
        // here, timed, and the cost of the rest worked out from that; after that, the cost measured on the last runs.
        //  - under ~40 µs of work in all: here, on the asking thread (handing it out would cost more)
        //  - Background: the efficiency cores
        //  - Latency, or under ~2 ms in all: the performance cores
        //  - Memory: every core, but no more threads than memory bandwidth feeds
        //  - otherwise: every core
        // Pieces are never under ~25 µs of work each, and shrink toward the end (guided). Results are written by item
        // index as before, so the outcome doesn't depend on any of this.
        sealed class Model { public double nsPerItem = -1; public long runs, items; public double ms; public readonly int[] chose = new int[5]; }
        static readonly ConcurrentDictionary<string, Model> models = new ConcurrentDictionary<string, Model>();
        public static int memoryThreads = 24;          // where bandwidth stopped growing in the core test (kept setting)
        public const double InlineNs = 40_000, FastOnlyNs = 2_000_000, PieceNs = 25_000;
        static readonly string[] ChoiceNames = { "here", "efficiency cores", "performance cores", "all cores, capped for bandwidth", "all cores" };

        public static void Auto(string key, int count, Action<int, int> body, Workload w = Workload.Compute, int minUnit = 1)
        {
            if (count <= 0) return;
            minUnit = Math.Max(1, minUnit);
            var m = models.GetOrAdd(key, _ => new Model());
            long t0 = Stopwatch.GetTimestamp();
            int done = 0;
            double ns = m.nsPerItem;
            if (ns < 0)
            {
                // first time: a few items here, doubling, until ~50 µs of work or 1/32 of the job
                int limit = Math.Max(minUnit, count / 32), step = minUnit;
                while (done < count)
                {
                    int b = Math.Min(count, done + step);
                    body(done, b); done = b;
                    double el = (Stopwatch.GetTimestamp() - t0) * 1e9 / Stopwatch.Frequency;
                    if (el > 50_000 || done >= limit) break;
                    step *= 2;
                }
                ns = (Stopwatch.GetTimestamp() - t0) * 1e9 / Stopwatch.Frequency / Math.Max(1, done);
            }
            int rest = count - done;
            int choice = 0;
            long busy = Stopwatch.GetTimestamp() - t0;   // the first items, here
            if (rest > 0)
            {
                double est = rest * ns;
                int unit = Math.Max(minUnit, (int)Math.Min(int.MaxValue / 2, Math.Ceiling(PieceNs / Math.Max(1, ns))));
                int start = done;
                Action<int, int> part = start == 0 ? body : (a, b) => body(a + start, b + start);
                long b2;
                if (est < InlineNs || rest <= unit) { choice = 0; long t = Stopwatch.GetTimestamp(); part(0, rest); b2 = Stopwatch.GetTimestamp() - t; }
                else if (w == Workload.Background && HardwareInfo.Hybrid) { choice = 1; if (!Run(rest, unit, part, Cores.Slow, true, int.MaxValue, out b2)) choice = 0; }
                else if (w == Workload.Latency || est < FastOnlyNs) { choice = 2; if (!Run(rest, unit, part, Cores.Fast, true, int.MaxValue, out b2)) choice = 0; }
                else if (w == Workload.Memory) { choice = 3; if (!Run(rest, unit, part, Cores.Any, true, Math.Max(2, memoryThreads), out b2)) choice = 0; }
                else { choice = 4; if (!Run(rest, unit, part, Cores.Any, true, int.MaxValue, out b2)) choice = 0; }
                busy = (done > 0 ? busy : 0) + b2;
            }
            double total = (Stopwatch.GetTimestamp() - t0) * 1e9 / Stopwatch.Frequency;
            // the cost per item for next time: the time spent in pieces on all threads together, per item, averaged
            // with what was known
            double perItem = busy * 1e9 / Stopwatch.Frequency / count;
            lock (m)
            {
                m.nsPerItem = m.nsPerItem < 0 ? perItem : 0.5 * m.nsPerItem + 0.5 * perItem;
                m.runs++; m.items += count; m.ms += total / 1e6; m.chose[choice]++;
            }
        }

        public static string DescribeAuto()
        {
            if (models.IsEmpty) return "workload-aware jobs: none yet";
            return "workload-aware jobs: " + string.Join("; ", models.OrderByDescending(k => k.Value.ms).Take(8).Select(k =>
                $"{k.Key} {k.Value.runs:N0} runs, {k.Value.items:N0} items in {k.Value.ms:N0} ms (~{k.Value.nsPerItem:0} ns an item on one thread; placed: " + string.Join(", ", Enumerable.Range(0, 5).Where(i => k.Value.chose[i] > 0).Select(i => ChoiceNames[i] + " " + k.Value.chose[i])) + ")"));
        }

        public static string Describe()
        {
            string P(Pool p) => p == null ? "not started" : $"{p.Size} threads, pieces each {string.Join("/", p.perThread)}";
            return $"mod worker threads: {jobs:N0} jobs ({callerPieces:N0} pieces by the asking thread), {inline:N0} run in place; any-core pool {P(any)}; performance-core pool {P(fast)}; efficiency-core pool {P(slow)}";
        }
    }
}
