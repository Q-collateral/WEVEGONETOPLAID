using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // One switch for the parts that work with the map as a whole (paths, cost maps, stock counts, weather...), so the benchmark can compare
    // the mod with and without them. It is only changed at the main menu.
    public static class MapWork
    {
        public const long Paths = 1, Costs = 2, Making = 4, Stock = 8, Weather = 16, Bills = 32, Near = 64, Seven = 127, Pawns = 128, Stops = 256, PathIn = 512, Quick = 1024, Wealth = 2048, Less = 4096, Bitmaps = 8192, Events = 16384, Beliefs = 32768, Enemy = 65536, Deaths = 131072, Pieces = 262144, PieceMemory = 524288, Baking = 1048576, Portraits = 2097152, Turning = 4194304, Blocks = 8388608, Lookups = 16777216, Steps = 33554432, Marks = 67108864, Ranges = 134217728, Smoke = 268435456, Places = 536870912, Depth = 1073741824, Walk = 2147483648, Sounds = 4294967296, Flee = 8589934592, Dangers = 17179869184, Groups = 34359738368, Carried = 68719476736, PathLists = 137438953472, CombatLog = 274877906944, Kin = 549755813888, Squares = 1099511627776, Labels = 2199023255552, PawnDraws = 4398046511104, Outside = 8796093022208, Rooms = 17592186044416, Fires = 35184372088832, Close = 1L << 46, Pockets = 1L << 47, Ahead = 1L << 48, Holders = 1L << 49, Sustain = 1L << 50, Turns = 1L << 51, Wild = 1L << 52, View = 1L << 53, Way = 1L << 54, Roots = 1L << 55, Away = 1L << 56, All = (1L << 57) - 1;
        public static readonly string[] Names = { "path memory", "cost maps", "map making", "stock counts", "weather", "bill ingredients", "enemies, mood, beauty", "pawns' small checks", "stop questions", "path data", "quick answers", "wealth count", "fewer objects", "bitmaps", "events", "beliefs", "enemy near", "deaths", "map on demand", "map memory", "small pictures", "portraits", "turning pawns", "map squares kept", "lookups kept", "steps when seen", "marks on parts", "targets eight at a time", "smoke eight at a time", "people around eight at a time", "depth from bits", "walkers passed by", "sounds asked quickly", "fleeing eight at a time", "danger of regions", "news for groups", "carried things", "lists for paths", "combat log merged", "kin in the colony", "squares made later", "names over things", "people painted later", "outdoors bitmap", "tables of rooms", "marks for fires", "somebody close by", "empty pockets", "looking ahead", "storage without tiles", "far sounds", "weather in turns", "wild plants by jumps", "only who is in view", "something on the way", "fewer square roots", "people away from the map" };
        public static long Parts = All;             // the benchmark takes parts out to run the mod as it was before, or with one of them at a time
        public static bool Has(long part) => (Parts & part) != 0;
        // without the parts that turned out not to be worth it on this PC (measured by the benchmark, see Decide)
        public static long Usual => All & ~(PlaidMod.Settings?.partsOff ?? 0) & ~Aside;
        public static long Aside;                   // parts that stay out because another mod changes the same thing (StepAside)
        public static bool Wanted { get => Parts == Usual; set => Parts = value ? Usual : 0; }
        public static string Problem = "";
        static readonly HashSet<string> told = new HashSet<string>();
        public static void Fail(string part, Exception e)
        {
            if (!told.Add(part)) return; Problem += (Problem == "" ? "" : "; ") + part + ": " + e.Message;
            Log.Warning("[Gone to Plaid] " + part + " stopped, the game's own way is used instead: " + e);
        }
    }

    // What the path finder sets aside. For every path asked for in the same tick the game makes a list with room for every tile of the map (12
    // bytes a tile) and two maps for doors and other pawns (3 bytes a tile), and never gives them back: 14 MB a path on a 1000 x 1000 map, and
    // after loading a big save every pawn asks at once. Here the list starts with room for 256 steps and grows if a path is longer. The paths
    // are put in chains that run one after the other, so the two maps are kept once per chain. And only as many chains are kept as are used.
    // The search itself, its input and the order of the answers are the game's.
    public static unsafe class PathMemory
    {
        public const int Steps = 256, KeepTicks = 2500;
        internal sealed class Shared { public NativeArray<ushort> costs; public NativeArray<bool> blocks; public PathSearch.Extra extra; }
        internal sealed class State { public PathFinder finder; public bool small; public int w, h, cells, most, perChain, call = -1, lastBusy, used; public readonly List<Shared> sets = new List<Shared>(); }
        static readonly ConditionalWeakTable<PathFinder, State> states = new ConditionalWeakTable<PathFinder, State>(); static State last;
        public static long paths, chainsMade, chainsGone, mostAtOnce, longest;
        public static void Zero() { paths = chainsMade = chainsGone = mostAtOnce = longest = 0; }

        internal static State Of(PathFinder f) { var l = last; if (l != null && ReferenceEquals(l.finder, f)) return l; if (f == null || !states.TryGetValue(f, out l)) return null; return last = l; }
        // how many chains at most: as many as the game makes, but no more than fit in 1.5 GB
        static int Most(int game, int cells) => Math.Max(1, Math.Min(game, Math.Max(4, (int)(1_500_000_000L / (31L * Math.Max(1, cells))))));

        static Shared Set(State s, int i)
        {
            while (s.sets.Count <= i)
            {
                if (s.small) { var x = PathSearch.NewExtra(s.w, s.h); s.sets.Add(new Shared { costs = x.costs, blocks = x.blocks, extra = x }); continue; }
                var n = new Shared { costs = new NativeArray<ushort>(s.cells, Allocator.Persistent, NativeArrayOptions.ClearMemory), blocks = new NativeArray<bool>(s.cells, Allocator.Persistent, NativeArrayOptions.ClearMemory) };
                PathNotes.Drop((IntPtr)n.costs.GetUnsafePtr()); PathNotes.Drop((IntPtr)n.blocks.GetUnsafePtr()); s.sets.Add(n);
            }
            return s.sets[i];
        }
        static void Free(State s, Shared x) { if (x.extra != null) { x.extra.Free(); return; } PathNotes.Drop((IntPtr)x.costs.GetUnsafePtr()); PathNotes.Drop((IntPtr)x.blocks.GetUnsafePtr()); x.costs.Dispose(); x.blocks.Dispose(); }
        static void FreeChain(State s, int i) { var b = s.finder.batches[i]; PathNotes.Drop((IntPtr)b.calcGrid.GetUnsafePtr()); b.Dispose(); s.finder.batches.RemoveAt(i); if (i < s.sets.Count) { Free(s, s.sets[i]); s.sets.RemoveAt(i); } chainsGone++; }

        [HarmonyPatch(typeof(PathFinder), MethodType.Constructor, new[] { typeof(Map) })]
        static class Patch_Make
        {
            static int First() => MapWork.Has(MapWork.Paths) ? 1 : UnityData.MaxJobWorkerCount;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var real = AccessTools.PropertyGetter(typeof(UnityData), nameof(UnityData.MaxJobWorkerCount)); int n = 0;
                var make = AccessTools.Method(typeof(PathFinder.JobBatchState), "AllocateNew"); int k = 0;
                foreach (var c in code) { if (c.Calls(real)) { n++; yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(Patch_Make), nameof(First))) { labels = c.labels, blocks = c.blocks }; } else if (c.Calls(make)) { k++; yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_1) { labels = c.labels, blocks = c.blocks }; yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(PathMemory), nameof(Chain))); } else yield return c; }
                if (n != 1 || k != 2) throw new Exception("the path finder is made in a different way than expected (" + n + ")");
            }
            static void Postfix(PathFinder __instance, Map map)
            {
                if (!MapWork.Has(MapWork.Paths) || map == null) return;
                try { var s = new State { finder = __instance, cells = map.cellIndices.NumGridCells }; s.small = __instance.immediateBatch.calcGrid.Length < s.cells; s.w = map.Size.x; s.h = map.Size.z; s.most = s.small ? Math.Max(1, UnityData.MaxJobWorkerCount) : Most(UnityData.MaxJobWorkerCount, s.cells); states.Add(__instance, s); }
                catch (Exception e) { MapWork.Fail("path memory", e); }
            }
        }

        // the notes of a chain: with the search in blocks (PathSearch) the chain itself needs none
        static PathFinder.JobBatchState Chain(int cells, Map map) => PathFinder.JobBatchState.AllocateNew(PathSearch.Usable(map.Size.x, map.Size.z) ? 1 : cells);

        // the list of steps: room for a normal path to begin with
        static void Output(PathFinder f, out PathFinder.PathJobOutput output)
        {
            if (Of(f) == null) { f.GetOrCreatePathJobOutput(out output); return; } if (f.pathJobOutputs.TryDequeue(out output)) return;
            output = new PathFinder.PathJobOutput { path = new NativeList<IntVec3>(Steps, Allocator.Persistent), data = new NativeReference<PathFinderJob.ResultData>(Allocator.Persistent) };
        }
        static void Shares(PathFinder f, out PathFinder.PathUniqueState state)
        {
            var s = Of(f); if (s == null) { f.GetOrCreatePathJobUniqueState(out state); return; }
            // the few tiles that don't count as arrived are written while the chain is put together, so each path keeps its own small list
            if (!f.pathUniqueStates.TryDequeue(out state)) state = new PathFinder.PathUniqueState { excludedDestIndices = new NativeList<int>(4, Allocator.Persistent) };
            var x = Set(s, s.call < 0 ? 0 : s.call++ / Math.Max(1, s.perChain)); state.providers = x.costs; state.blocked = x.blocks;
        }
        // (put in where they are called: such short methods can be built into their callers, and then a patch on them does nothing)
        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code)
        {
            var a = AccessTools.Method(typeof(PathFinder), "GetOrCreatePathJobOutput"); var b = AccessTools.Method(typeof(PathFinder), "GetOrCreatePathJobUniqueState"); int n = 0;
            foreach (var c in code) { string to = c.Calls(a) ? nameof(Output) : c.Calls(b) ? nameof(Shares) : null; if (to != null) { n++; yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(PathMemory), to)) { labels = c.labels, blocks = c.blocks }; } else yield return c; }
            if (n != 2) throw new Exception("the path finder looks different than expected (" + n + ")");
        }
        [HarmonyPatch(typeof(PathFinder), nameof(PathFinder.FindPathNow), new[] { typeof(IntVec3), typeof(LocalTargetInfo), typeof(TraverseParms), typeof(PathFinderCostTuning?), typeof(PathEndMode), typeof(PathRequest.IPathGridCustomizer) })]
        static class Patch_Now { static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Swap(code); }

        [HarmonyPatch(typeof(PathFinder), "ScheduleBatchedPathJobs")]
        static class Patch_Schedule
        {
            static void Prefix(PathFinder __instance)
            {
                var s = Of(__instance); if (s == null) return; int want = __instance.tmpCurrentWork.Count, now = GenTicks.TicksGame; paths += want; if (want > mostAtOnce) mostAtOnce = want;
                int chains = Math.Min(want, s.most); while (__instance.batches.Count < chains) { __instance.batches.Add(PathFinder.JobBatchState.AllocateNew(s.small ? 1 : s.cells)); PathNotes.Drop((IntPtr)__instance.batches[__instance.batches.Count - 1].calcGrid.GetUnsafePtr()); chainsMade++; }
                if (chains > s.used) s.used = chains;
                // what wasn't needed for a while is given back (nothing runs now: the paths of the tick before are done)
                if (now - s.lastBusy > KeepTicks || now < s.lastBusy) { int keep = Math.Max(1, s.used); while (__instance.batches.Count > keep) FreeChain(s, __instance.batches.Count - 1); s.used = chains; s.lastBusy = now; }
                int c = __instance.batches.Count; s.perChain = (want + c - 1) / c; s.call = 0;
            }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Swap(code);
            static void Finalizer(PathFinder __instance) { var s = Of(__instance); if (s != null) s.call = -1; }
        }

        // the map is gone. The game gives back the memory of every path; the maps they shared must only be given back once
        [HarmonyPatch(typeof(PathFinder), nameof(PathFinder.Dispose))]
        static class Patch_Gone
        {
            static void Prefix(PathFinder __instance, out State __state)
            {
                var s = __state = __instance.disposed ? null : Of(__instance); if (s == null) return; __instance.ForceCompleteScheduledJobs();
                for (int i = 0; i < __instance.scheduledPathJobs.Count; i++) { var j = __instance.scheduledPathJobs[i]; Own(ref j.state); __instance.scheduledPathJobs[i] = j; }
                for (int i = __instance.pathUniqueStates.Count; i > 0; i--) { var u = __instance.pathUniqueStates.Dequeue(); Own(ref u); __instance.pathUniqueStates.Enqueue(u); }
            }
            static void Own(ref PathFinder.PathUniqueState u) { u.providers = new NativeArray<ushort>(1, Allocator.Persistent); u.blocked = new NativeArray<bool>(1, Allocator.Persistent); }
            static void Finalizer(PathFinder __instance, State __state)
            {
                var s = __state; if (s == null) return; last = null;
                try { foreach (var x in s.sets) Free(s, x); s.sets.Clear(); states.Remove(__instance); } catch (Exception e) { MapWork.Fail("giving back the path memory", e); }
            }
        }

        internal static void LetGo() => last = null;
        internal static void LessSoon() { foreach (var x in states) { x.Value.lastBusy = int.MinValue / 2; x.Value.used = 0; } }
        // the fixes are switched off with a game open: every path gets its own memory again
        internal static void GiveUp()
        {
            last = null; var all = new List<State>(); foreach (var x in states) all.Add(x.Value);
            foreach (var s in all)
            {
                states.Remove(s.finder); var f = s.finder; if (f.disposed) continue; f.ForceCompleteScheduledJobs(); f.FinalizeRecyclePathJobData();
                while (f.pathUniqueStates.TryDequeue(out var u)) u.excludedDestIndices.Dispose(); foreach (var x in s.sets) Free(s, x); s.sets.Clear(); if (s.small) { foreach (var b in f.batches) { PathNotes.Drop((IntPtr)b.calcGrid.GetUnsafePtr()); b.Dispose(); } f.batches.Clear(); f.immediateBatch.Dispose(); f.immediateBatch = PathFinder.JobBatchState.AllocateNew(s.cells); } while (f.batches.Count < s.most) f.batches.Add(PathFinder.JobBatchState.AllocateNew(s.cells));
            }
        }
        public static long BytesNow() { long n = 0; if (Find.Maps != null) foreach (var m in Find.Maps) { var s = Of(m.pathFinder); if (s == null) continue; if (s.small) foreach (var x in s.sets) n += x.extra.sheet.Bytes; else n += s.sets.Count * 3L * s.cells + (m.pathFinder.batches.Count + 1) * 28L * s.cells; } return n + PathSearch.Bytes; }
        public static string Report(long ticks)
        {
            var sb = new StringBuilder($"path memory: {paths:N0} paths ({paths / (double)Math.Max(1, ticks):0.0} a tick), at most {mostAtOnce:N0} at once; chains made {chainsMade:N0}, given back {chainsGone:N0}");
            if (Find.Maps != null) foreach (var m in Find.Maps) { var s = Of(m.pathFinder); if (s != null) sb.Append($"; now {m.pathFinder.batches.Count} chains and {s.sets.Count} shared maps ({BytesNow() / 1048576.0:N0} MB), lists of steps {m.pathFinder.pathJobOutputs.Count}, cost maps to spare {m.pathFinder.gridJobOutputs.Count}"); else sb.Append("; this map uses the game's way"); }
            return sb.ToString();
        }
    }
}
