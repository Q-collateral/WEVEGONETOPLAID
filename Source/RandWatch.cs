using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // The random-number check ("randcheck" in the queue): the same colony made several times with the world and map
    // made in the background, as the game normally does, and once in the foreground. The game has one shared
    // random-number sequence; while a long event runs on its own thread, the main thread keeps drawing the loading
    // screen (and sounds) and may take numbers from the same sequence, so the generator gets different numbers. This
    // watches every number taken from the shared sequence (in the hash every one of them goes through):
    //  - how many each thread took while the world and map were being made (Rand.Value and Rand.Int are the only
    //    other callers of that hash, and the one seeded caller is told apart by its input);
    //  - which code took numbers on another thread while a background event was running, by call stack;
    //  - after each map generation step, where the step's own sequence had got to (each step starts from its own
    //    seed, so a step that got further than in another run had numbers taken from it, or took a different path).
    // Only patched while the check runs; nothing is changed, only counted.
    public static class RandWatch
    {
        public const string HarmonyId = "wevegone.toplaid.randwatch";
        static Harmony harmony;
        static readonly AccessTools.FieldRef<uint> seedRef = AccessTools.StaticFieldRefAccess<uint>(AccessTools.Field(typeof(Rand), "seed"));
        static readonly AccessTools.FieldRef<uint> iterRef = AccessTools.StaticFieldRefAccess<uint>(AccessTools.Field(typeof(Rand), "iterations"));
        public static volatile bool watching;
        static volatile int asyncThread;   // the thread running a background long event, 0 if none
        static int mainThread;

        sealed class RunData
        {
            public readonly ConcurrentDictionary<int, long> perThread = new ConcurrentDictionary<int, long>();
            public readonly ConcurrentDictionary<int, string> names = new ConcurrentDictionary<int, string>();
            public long concurrent, stacked;
            public readonly Dictionary<string, long> stacks = new Dictionary<string, long>();
            public readonly List<(string step, uint seed, uint iterations, int thread)> steps = new List<(string, uint, uint, int)>();
            public readonly List<StepMap> maps = new List<StepMap>();
            public string label = "", fingerprint = "";
        }
        static RunData cur;
        static readonly List<RunData> all = new List<RunData>();

        public static void Begin()
        {
            all.Clear(); cur = null;
            mainThread = Thread.CurrentThread.ManagedThreadId;
            try
            {
                harmony ??= new Harmony(HarmonyId);
                harmony.Patch(AccessTools.Method(typeof(MurmurHash), nameof(MurmurHash.GetInt)), prefix: new HarmonyMethod(typeof(RandWatch), nameof(Draw)));
                harmony.Patch(AccessTools.Method(typeof(LongEventHandler), "RunEventFromAnotherThread"), prefix: new HarmonyMethod(typeof(RandWatch), nameof(AsyncStart)), finalizer: new HarmonyMethod(typeof(RandWatch), nameof(AsyncEnd)));
            }
            catch (Exception e) { Log.Error("[Gone to Plaid] random-number check: " + e); }
        }
        public static void End()
        {
            watching = false; cur = null;
            try { harmony?.UnpatchAll(HarmonyId); } catch { }
        }

        public static void RunStart(string label) { cur = new RunData { label = label }; all.Add(cur); watching = true; }
        public static void RunGenerated(string fingerprint) { watching = false; if (cur != null) cur.fingerprint = fingerprint; }

        static void AsyncStart() => asyncThread = Thread.CurrentThread.ManagedThreadId;
        static Exception AsyncEnd(Exception __exception) { asyncThread = 0; return __exception; }

        // every number from the shared sequence is MurmurHash.GetInt(Rand.seed, Rand.iterations++)
        static void Draw(uint seed, uint input)
        {
            if (!watching) return;
            if (input == 0 && seed != seedRef()) return;   // Rand.ValueAsync's own seeded number, not the shared sequence
            var d = cur; if (d == null) return;
            var th = Thread.CurrentThread; int id = th.ManagedThreadId;
            d.perThread.AddOrUpdate(id, 1, (_, v) => v + 1);
            if (!d.names.ContainsKey(id)) d.names[id] = id == mainThread ? "main" : string.IsNullOrEmpty(th.Name) ? "thread " + id : th.Name;
            int a = asyncThread;
            if (a != 0 && id != a)
            {
                Interlocked.Increment(ref d.concurrent);
                if (Interlocked.Increment(ref d.stacked) <= 3000)
                {
                    string key = Stack();
                    lock (d.stacks) { d.stacks.TryGetValue(key, out long n); d.stacks[key] = n + 1; }
                }
            }
        }

        static string Stack()
        {
            try
            {
                var st = new StackTrace(2, false);
                var parts = new List<string>();
                for (int i = 0; i < st.FrameCount && parts.Count < 7; i++)
                {
                    var m = st.GetFrame(i)?.GetMethod();
                    if (m == null) continue;
                    string t = m.DeclaringType?.Name ?? "";
                    if (t == "Rand" || t == "MurmurHash" || t == nameof(RandWatch) || m.Name.Contains("_Patch") || t.StartsWith("<>")) continue;
                    parts.Add(t + "." + m.Name);
                }
                return string.Join(" < ", parts);
            }
            catch { return "?"; }
        }

        // what the map holds after a step: things (what, where, how many, which way, hit points) in any order and in
        // the map's own list order, the ground, the roofs; and how many of each kind of thing
        public sealed class StepMap { public int things; public ulong content, order, terrain, roofs; public Dictionary<ushort, int> byDef; }
        static ulong Mix(ulong h) { h ^= h >> 33; h *= 0xff51afd7ed558ccdUL; h ^= h >> 33; h *= 0xc4ceb9fe1a85ec53UL; h ^= h >> 33; return h; }
        static StepMap Look(Map map)
        {
            var r = new StepMap { byDef = new Dictionary<ushort, int>() };
            if (map == null) return r;
            try
            {
                var all = map.listerThings.AllThings; r.things = all.Count;
                ulong order = 1469598103934665603UL;
                for (int i = 0; i < all.Count; i++)
                {
                    var t = all[i];
                    ulong one = Mix(((ulong)t.def.shortHash << 48) ^ ((ulong)(uint)map.cellIndices.CellToIndex(t.Position) << 16) ^ (ulong)(uint)t.stackCount
                        ^ ((ulong)(uint)t.Rotation.AsInt << 40) ^ ((ulong)(uint)t.HitPoints << 24));
                    r.content += one;
                    order = (order ^ one) * 1099511628211UL;
                    r.byDef.TryGetValue(t.def.shortHash, out int n); r.byDef[t.def.shortHash] = n + 1;
                }
                r.order = order;
                var top = map.terrainGrid.topGrid; ulong th = 17;
                for (int i = 0; i < top.Length; i++) th = th * 31 + (top[i]?.shortHash ?? 0);
                r.terrain = th;
                ulong rh = 17; int cells = map.cellIndices.NumGridCells;
                for (int i = 0; i < cells; i++) rh = rh * 31 + (map.roofGrid.RoofAt(i)?.shortHash ?? 0);
                r.roofs = rh;
            }
            catch { }
            return r;
        }

        // at the end of each map generation step (the step's own pushed state, before the generator pops it)
        public static void StepEnd(string step, Map map)
        {
            var d = cur;
            if (d == null || !watching) return;
            uint seed = seedRef(), it = iterRef();
            var look = Look(map);
            lock (d.steps) { d.steps.Add((step, seed, it, Thread.CurrentThread.ManagedThreadId)); d.maps.Add(look); }
        }

        public static string RunLine()
        {
            var d = all.LastOrDefault();
            if (d == null) return "";
            var sb = new StringBuilder();
            sb.Append("    random numbers taken while the world and map were made: " + string.Join(", ", d.perThread.OrderByDescending(k => k.Value).Select(k => (d.names.TryGetValue(k.Key, out var n) ? n : "thread " + k.Key) + " " + k.Value.ToString("N0"))));
            sb.Append($"; taken by another thread while a background event ran: {d.concurrent:N0}");
            if (d.stacks.Count > 0) sb.Append("\n      from: " + string.Join("\n            ", d.stacks.OrderByDescending(k => k.Value).Take(12).Select(k => k.Value.ToString("N0") + " x " + k.Key)));
            sb.Append($"\n    map generation steps watched: {d.steps.Count} (on {string.Join(", ", d.steps.Select(s => s.thread == mainThread ? "main" : "a background thread").Distinct())})");
            return sb.ToString() + "\n";
        }

        public static string Summary()
        {
            var sb = new StringBuilder("RANDOM-NUMBER CHECK (" + all.Count + " runs: " + string.Join(", ", all.Select(a => a.label)) + "):\n");
            foreach (var d in all) sb.AppendLine($"  {d.label,-12} taken by another thread during background events {d.concurrent,10:N0}; map: {d.fingerprint}");
            var fps = all.Select(a => a.fingerprint).Distinct().ToList();
            sb.AppendLine(fps.Count == 1 ? "  Every run made the same map." : $"  {fps.Count} different maps came out.");
            int n = all.Count == 0 ? 0 : all.Max(a => a.steps.Count);
            var differ = new List<string>();
            for (int i = 0; i < n; i++)
            {
                var vals = all.Select(a => i < a.steps.Count ? a.steps[i] : default).ToList();
                if (vals.Select(v => (v.step, v.seed, v.iterations)).Distinct().Count() > 1)
                    differ.Add($"step {i + 1} {vals.First(v => v.step != null).step}: " + string.Join(" / ", vals.Select(v => v.step == null ? "-" : $"{v.iterations:N0}" + (v.step != vals[0].step ? " (" + v.step + ")" : ""))));
            }
            sb.AppendLine(differ.Count == 0 ? $"  All {n} map generation steps ended with their random sequences in the same place in every run."
                : $"  Map generation steps whose random sequence ended somewhere else in some run (numbers used, run by run), first {Math.Min(15, differ.Count)} of {differ.Count}:\n    " + string.Join("\n    ", differ.Take(15)));
            // the first step after which the maps themselves differ
            int firstDiff = -1; string what = "";
            for (int i = 0; i < n && firstDiff < 0; i++)
            {
                var ms = all.Select(a => i < a.maps.Count ? a.maps[i] : null).ToList();
                if (ms.Any(m => m == null)) continue;
                var parts = new List<string>();
                if (ms.Select(m => m.content).Distinct().Count() > 1) parts.Add("things (" + string.Join(" / ", ms.Select(m => m.things.ToString("N0"))) + ")");
                else if (ms.Select(m => m.order).Distinct().Count() > 1) parts.Add("the same things, in a different list order");
                if (ms.Select(m => m.terrain).Distinct().Count() > 1) parts.Add("ground");
                if (ms.Select(m => m.roofs).Distinct().Count() > 1) parts.Add("roofs");
                if (parts.Count == 0) continue;
                firstDiff = i; what = string.Join(", ", parts);
                var defs = ms.SelectMany(m => m.byDef.Keys).Distinct()
                    .Where(k => ms.Select(m => m.byDef.TryGetValue(k, out int c) ? c : 0).Distinct().Count() > 1)
                    .Select(k => (DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(x => x.shortHash == k)?.defName ?? k.ToString()) + " " + string.Join("/", ms.Select(m => m.byDef.TryGetValue(k, out int c) ? c : 0)))
                    .Take(12).ToList();
                if (defs.Count > 0) what += "; kinds that differ (run by run): " + string.Join(", ", defs);
            }
            sb.AppendLine(firstDiff < 0 ? $"  After every one of the {n} steps the maps were the same in every run (things, their order, ground, roofs)."
                : $"  The maps first differ after step {firstDiff + 1} {all.First(a => firstDiff < a.steps.Count).steps[firstDiff].step}: {what}");
            return sb.ToString();
        }
    }
}
