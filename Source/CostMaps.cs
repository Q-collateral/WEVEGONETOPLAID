using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // What it costs to walk over each tile. For every kind of walker (colonist, animal, his allowed area, his faction...) the path finder makes
    // a map of the cost of every tile. As soon as one tile of the map is different the game throws all of them away and works them out
    // again, tile by tile: 1,000,000 tiles for each kind of walker, in nearly every tick. Here the cost maps are kept, it is written down
    // which tiles changed, and only those are worked out again, by the game's own formula. What a tile costs depends on that tile only.
    //
    // Two things the game does that have to stay as they are:
    //  - which cost map a pawn gets doesn't look at his faction, at drafted or not, and at the floor plan of his group: the first one who asks
    //    in a tick decides. So a kept map also remembers those, and the first asker gets the one that is made for him.
    //  - the list of changed tiles of an allowed area is never emptied: each of them is looked at again in every tick, for ever, and
    //    everything counts as changed from then on. Here the list is emptied. "Changed" is still said, because of the first point.
    public static unsafe class CostMaps
    {
        const int LogSize = 1 << 17, Now = 600, KeepTicks = 2000, KeepSheets = 10000;
        internal struct Kind : IEquatable<Kind>
        {
            public PathFinder.MapGridRequest ask; public Faction faction; public IntPtr walk, looks, faith, avoid; public int avoidVersion;
            public bool Equals(Kind o) => walk == o.walk && looks == o.looks && faith == o.faith && avoid == o.avoid && avoidVersion == o.avoidVersion && ReferenceEquals(faction, o.faction) && ask.Equals(o.ask);
        }
        internal sealed class Kept { public int shareAt, shareWith; public Kind kind; public NativeArray<int> grid; public long seen; public int used, epoch; public bool busy; public JobHandle handle; }
        internal sealed class State
        {
            public Map map; public PathFinder finder; public int cells, epoch; public readonly List<Kept> kept = new List<Kept>(); public readonly int[] log = new int[LogSize]; public long end;
            public readonly List<IntVec3> areaCells = new List<IntVec3>(); public readonly Dictionary<Area, AreaSeen> areas = new Dictionary<Area, AreaSeen>(); public int most, lastTidy, w, h; public bool? sheets;
        }
        internal sealed class AreaSeen { public ulong[] mark; public readonly List<IntVec3> cells = new List<IntVec3>(); }
        static readonly ConditionalWeakTable<Map, State> states = new ConditionalWeakTable<Map, State>(); static State last;
        static readonly ConditionalWeakTable<AvoidGrid, StrongBox<int>> avoidVersions = new ConditionalWeakTable<AvoidGrid, StrongBox<int>>();
        public static bool Check;     // the benchmark: now and then a kept map is compared with one made anew
        public static long asked, asIs, fewTiles, inJob, fromOther, whole, gameWay, tilesDone, logged, areaTiles, dropped, evicted, compared, wrong; public static string firstWrong = "";
        public static void Zero() { asked = asIs = fewTiles = inJob = fromOther = whole = gameWay = tilesDone = logged = areaTiles = dropped = evicted = compared = wrong = 0; firstWrong = ""; }

        internal static State Of(Map m) { var l = last; if (l != null && ReferenceEquals(l.map, m)) return l; if (m == null || !states.TryGetValue(m, out l)) return null; return last = l; }
        static bool? others; static int othersAt = -1;
        // another mod that changes how the cost is worked out may look at things we don't know about: then everything is the game's way
        static bool Others()
        {
            int t = GenTicks.TicksGame / 5000; if (others != null && othersAt == t) return others.Value; othersAt = t;
            bool o = false; foreach (var n in new[] { "Execute", "CostForCell", "CellIsPassable", "DestroyableBuilding" }) o |= Optimizations.OthersPatch(AccessTools.Method(typeof(PathGridJob), n));
            o |= Optimizations.OthersPatch(AccessTools.Method(typeof(PathFinderMapData), nameof(PathFinderMapData.ParameterizeGridJob)), ModCompat.For.Ways) || Optimizations.OthersPatch(AccessTools.Method(typeof(PathFinderMapData), nameof(PathFinderMapData.GatherData)));
            others = o; return o;
        }

        [HarmonyPatch(typeof(PathFinder), MethodType.Constructor, new[] { typeof(Map) })]
        static class Patch_Make
        {
            static void Postfix(PathFinder __instance, Map map)
            {
                if (!MapWork.Has(MapWork.Costs) || map == null || !PathDeltaSetEmpty.Ready) return; states.Remove(map); last = null; int n = map.cellIndices.NumGridCells;
                states.Add(map, new State { map = map, finder = __instance, cells = n, w = map.Size.x, h = map.Size.z, most = (int)Math.Clamp(256L * 1048576 / (4L * n), 8, 64) });
            }
        }

        // ---------------- which tiles changed ----------------
        static void Add(State s, IntVec3 c) { s.log[s.end++ & (LogSize - 1)] = s.map.cellIndices.CellToIndex(c); logged++; }
        static void AllAnew(State s) { s.epoch++; dropped++; }
        // at the end of GatherData, when every part of the path data has taken the changed tiles in
        internal static void Gathered(PathFinderMapData data, List<IntVec3> deltas)
        {
            var s = Of(data.map); if (s == null) return; for (int i = 0; i < deltas.Count; i++) Add(s, deltas[i]); if (s.areaCells.Count == 0) return;
            foreach (var c in s.areaCells) Add(s, c); areaTiles += s.areaCells.Count; s.areaCells.Clear();
        }
        [HarmonyPatch(typeof(PathFinderMapData), nameof(PathFinderMapData.GatherData))]
        static class Patch_Gather { [HarmonyPriority(Priority.First)] static void Prefix(PathFinderMapData __instance) { if (__instance.lastGatherTick >= 0) return; var s = Of(__instance.map); if (s == null) return; AllAnew(s); s.areaCells.Clear(); } }
        [HarmonyPatch(typeof(DarknessSource), nameof(DarknessSource.UpdateIncrementally))]
        static class Patch_Dark { static void Postfix(DarknessSource __instance, bool __result) { if (!__result) return; var s = Of(__instance.map); if (s != null) System.Threading.Interlocked.Increment(ref s.epoch); } }
        [HarmonyPatch(typeof(FactionSource), nameof(FactionSource.Notify_Removed))]
        static class Patch_Faction { static void Postfix(FactionSource __instance) { var s = Of(__instance.map); if (s != null) AllAnew(s); } }
        [HarmonyPatch(typeof(AvoidGrid), nameof(AvoidGrid.Regenerate))]
        static class Patch_Avoid { static void Postfix(AvoidGrid __instance) { if (MapWork.Has(MapWork.Costs)) avoidVersions.GetOrCreateValue(__instance).Value++; } }

        [HarmonyPatch(typeof(AreaSource), nameof(AreaSource.UpdateIncrementally))]
        static class Patch_Area
        {
            static void Prefix(AreaSource __instance, out State __state)
            {
                var s = __state = Of(__instance.map); if (s == null) return;
                foreach (var (area, cells) in __instance.areaToDeltas)
                {
                    if (cells.Count == 0) continue; if (!s.areas.TryGetValue(area, out var seen)) s.areas[area] = seen = new AreaSeen { mark = new ulong[(s.cells >> 6) + 1] };
                    foreach (var c in cells) { s.areaCells.Add(c); int i = s.map.cellIndices.CellToIndex(c); ref ulong w = ref seen.mark[i >> 6]; ulong b = 1UL << (i & 63); if ((w & b) == 0) { w |= b; seen.cells.Add(c); } }
                }
            }
            static void Postfix(AreaSource __instance, State __state, ref bool __result)
            {
                if (__state == null) return; var all = __state.map.areaManager.AllAreas;
                foreach (var (area, cells) in __instance.areaToDeltas) { if (cells.Count > 0) { if (all.Contains(area)) cells.Clear(); } if (!__result && all.Contains(area)) __result = true; }
                if (__state.areas.Count > __instance.areaToDeltas.Count) __state.areas.RemoveAll(x => !__instance.areaToDeltas.ContainsKey(x.Key));
            }
        }
        // turned around or emptied in one go: the game doesn't tell the path finder, but looks again at every tile that was ever changed one by one
        [HarmonyPatch(typeof(Area), nameof(Area.Invert))] static class Patch_Invert { static void Postfix(Area __instance) => LookAgain(__instance); }
        [HarmonyPatch(typeof(Area), nameof(Area.Clear))] static class Patch_Clear { static void Postfix(Area __instance) => LookAgain(__instance); }
        static void LookAgain(Area a) { var s = Of(a.Map); if (s == null || !s.areas.TryGetValue(a, out var seen)) return; var d = s.finder.mapData.areas.areaToDeltas; if (d.TryGetValue(a, out var l)) l.AddRange(seen.cells); }

        // ---------------- the maps ----------------
        [HarmonyPatch(typeof(PathFinder), "RecycleGridJobData")]
        static class Patch_Recycle
        {
            static bool Prefix(PathFinder __instance)
            {
                var s = Of(__instance.map); if (s == null || !ReferenceEquals(s.finder, __instance)) return true;
                foreach (var j in __instance.scheduledGridJobs) if (Mine(s, j.output.grid) is Kept k) { k.busy = false; k.handle = default; } else __instance.gridJobOutputs.Enqueue(j.output);
                __instance.scheduledGridJobs.Clear(); __instance.gridJobLookup.Clear(); if (s.sheets == true) Alike(s); Tidy(s); return false;
            }
        }
        // a map worked out from the first tile to the last has tables of its own everywhere: a part of it is compared with the other maps in each tick, and where they are the same they use the same table
        static void Alike(State s)
        {
            const int Part = 2048; foreach (var k in s.kept)
            {
                if (k.shareWith == 0 || k.busy || k.epoch != s.epoch) continue; int q = CostSheets.Squares(s.w, s.h), to = Math.Min(q, k.shareAt + Part); var at = CostSheets.Of(k.grid, s.w, s.h); foreach (var o in s.kept) if (!ReferenceEquals(o, k) && !o.busy) CostSheets.Share(at, CostSheets.Of(o.grid, s.w, s.h), k.shareAt, to); k.shareAt = to; if (to == q) k.shareWith = 0; return;
            }
        }
        static Kept Mine(State s, NativeArray<int> g) { var p = g.GetUnsafePtr(); foreach (var k in s.kept) if (k.grid.GetUnsafePtr() == p) return k; return null; }
        static void Tidy(State s)
        {
            int now = GenTicks.TicksGame; if (now - s.lastTidy < 250 && now >= s.lastTidy) return; s.lastTidy = now;
            for (int i = s.kept.Count - 1; i >= 0; i--) { var k = s.kept[i]; if (!k.busy && (now - k.used > (s.sheets == true ? KeepSheets : KeepTicks) || k.used > now)) { CostSheets.Drop(k.grid); s.kept.RemoveAt(i); evicted++; } }
            while (s.finder.gridJobOutputs.Count > 2) s.finder.gridJobOutputs.Dequeue().Dispose();
        }
        static NativeArray<int> Room(State s, Kept but)
        {
            if (s.kept.Count >= s.most) { Kept old = null; int at = -1; for (int i = 0; i < s.kept.Count; i++) if (!s.kept[i].busy && !ReferenceEquals(s.kept[i], but) && (old == null || s.kept[i].used < old.used)) { old = s.kept[i]; at = i; } if (old != null) { s.kept.RemoveAt(at); evicted++; if (s.sheets == true) CostSheets.Clear(old.grid); return old.grid; } }
            if (s.sheets == true) return CostSheets.New(s.w, s.h);
            return new NativeArray<int>(s.cells, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
        }

        // some tiles worked out again on another core, after copying another map if that is where it starts from
        sealed class Work { public PathGridJob job; public int[] log; public long from, to; public NativeArray<int> other; public CellRect a, b; public Map map; public long* at, like; public int w, h; }
        struct Tiles : IJob
        {
            public Work w;
            public void Execute()
            {
                ref var j = ref w.job; if (w.at != null)
                {
                    int cells = w.w * w.h; if (w.like != null) CostSheets.Copy(w.like, w.at, CostSheets.Squares(w.w, w.h)); Rect(ref j, w.a); Rect(ref j, w.b); for (long i = w.from; i < w.to; i++) CostSheets.Again(ref j, w.at, w.w, cells, w.log[i & (LogSize - 1)]); return;
                }
                if (w.other.IsCreated) { new ReadOnlySpan<int>(w.other.GetUnsafeReadOnlyPtr(), w.other.Length).CopyTo(new Span<int>(j.grid.GetUnsafePtr(), j.grid.Length)); Rect(ref j, w.a, w.map); Rect(ref j, w.b, w.map); }
                for (long i = w.from; i < w.to; i++) j.Execute(w.log[i & (LogSize - 1)]);
            }
            void Rect(ref PathGridJob j, CellRect r) { if (r.Area == 0) return; r = r.ClipInsideMap(w.map); for (int z = r.minZ; z <= r.maxZ; z++) for (int x = r.minX; x <= r.maxX; x++) CostSheets.Again(ref j, w.at, w.w, w.w * w.h, z * w.w + x); }
            static void Rect(ref PathGridJob j, CellRect r, Map m) { if (r.Area == 0) return; r = r.ClipInsideMap(m); for (int z = r.minZ; z <= r.maxZ; z++) for (int x = r.minX; x <= r.maxX; x++) j.Execute(m.cellIndices.CellToIndex(x, z)); }
        }

        [HarmonyPatch(typeof(PathFinder), "ScheduleGridJob")]
        static class Patch_Grid
        {
            static bool Prefix(PathFinder __instance, PathRequest request, JobHandle handle, ref PathFinder.ScheduledGridJob __result)
            {
                var s = Of(__instance.map); if (s == null || !ReferenceEquals(s.finder, __instance)) return true; asked++;
                var ask = PathFinder.MapGridRequest.For(request); if (ask.customizer != null || Others()) { gameWay++; return true; }
                PathGridJob job = default; var none = new PathFinder.GridJobOutput(); __instance.mapData.ParameterizeGridJob(request, ref ask, ref job, ref none); if (job.lordGrid.Length > 0) { gameWay++; return true; }
                var kind = new Kind { ask = ask, faction = request.RequesterFaction, walk = P(job.pathGridDirect), looks = P(job.perceptualCost), faith = P(job.factionCosts), avoid = P(job.avoidGrid), avoidVersion = ask.avoidGrid == null ? 0 : avoidVersions.GetOrCreateValue(ask.avoidGrid).Value };
                Kept k = null, like = null; foreach (var x in s.kept) { if (x.kind.Equals(kind)) { k = x; break; } if (x.epoch == s.epoch && s.end - x.seen < LogSize && Like(x.kind, kind) && (like == null || x.seen > like.seen)) like = x; }
                s.sheets ??= PathMemory.Of(__instance)?.small == true && CostSheets.Fits(s.w, s.h); if (s.sheets == true) s.most = 32; int now = GenTicks.TicksGame, n = s.cells; if (k != null && k.busy) { gameWay++; return true; }     // can't be: the same question twice at once
                bool fresh = k == null; if (fresh) { if (like != null) like.used = now; k = new Kept { kind = kind, grid = Room(s, like), seen = -1, epoch = -1 }; s.kept.Add(k); }
                job.grid = k.grid; var at = s.sheets == true ? CostSheets.Of(k.grid, s.w, s.h) : null; k.used = now; k.busy = true; JobHandle done = handle; long behind = k.epoch == s.epoch ? s.end - k.seen : long.MaxValue;
                if (behind == 0) asIs++;
                else if (behind <= Now) { if (at != null) for (long i = k.seen; i < s.end; i++) CostSheets.Again(ref job, at, s.w, n, s.log[i & (LogSize - 1)]); else for (long i = k.seen; i < s.end; i++) job.Execute(s.log[i & (LogSize - 1)]); fewTiles++; tilesDone += behind; }
                else if (behind < LogSize) { done = new Tiles { w = new Work { job = job, log = s.log, from = k.seen, to = s.end, map = s.map, at = at, w = s.w, h = s.h } }.Schedule(handle); inJob++; tilesDone += behind; }
                else if (fresh && like != null && at != null)
                {
                    // (the references of an idle map are copied right here: 0.4 MB. One that is still being made is copied after that)
                    var from = CostSheets.Of(like.grid, s.w, s.h); if (!like.busy) { CostSheets.Copy(from, at, CostSheets.Squares(s.w, s.h)); from = null; }
                    done = new Tiles { w = new Work { job = job, log = s.log, from = like.seen, to = s.end, a = like.kind.ask.traverseParams.targetBuildable, b = ask.traverseParams.targetBuildable, map = s.map, at = at, like = from, w = s.w, h = s.h } }.Schedule(like.busy ? JobHandle.CombineDependencies(handle, like.handle) : handle); fromOther++; tilesDone += s.end - like.seen;
                }
                else if (fresh && like != null) { done = new Tiles { w = new Work { job = job, log = s.log, from = like.seen, to = s.end, other = like.grid, a = like.kind.ask.traverseParams.targetBuildable, b = ask.traverseParams.targetBuildable, map = s.map } }.Schedule(like.busy ? JobHandle.CombineDependencies(handle, like.handle) : handle); fromOther++; tilesDone += s.end - like.seen; }
                else if (at != null) { int q = CostSheets.Squares(s.w, s.h); done = new CostSheets.Whole { job = job, at = at, w = s.w, h = s.h }.Schedule(q, UnityData.GetIdealBatchCount(q), handle); whole++; tilesDone += n; k.shareAt = 0; k.shareWith = 1; }
                else { done = job.Schedule(n, UnityData.GetIdealBatchCount(n), handle); whole++; tilesDone += n; }
                k.seen = s.end; k.epoch = s.epoch; k.handle = done;
                __result = new PathFinder.ScheduledGridJob { computed = now, lastAccessed = now, handle = done, output = new PathFinder.GridJobOutput { grid = k.grid } };
                __instance.scheduledGridJobs.Add(__result); __instance.gridJobLookup[ask] = __result; if (Check && asked % 512 == 5) { done.Complete(); Compare(s, job, kind); } return false;
            }
        }
        static bool Like(in Kind a, in Kind b) { if (a.ask.traverseParams.targetBuildable.Equals(b.ask.traverseParams.targetBuildable)) return false; var x = a; var t = a.ask.traverseParams; x.ask.traverseParams = new PathFinder.UnmanagedGridTraverseParams(t.mode, t.canBashFences, t.fenceBlocked, t.avoidPersistentDanger, t.avoidDarknessDanger, t.avoidFog, b.ask.traverseParams.targetBuildable); return x.Equals(b); }
        static IntPtr P<T>(NativeArray<T>.ReadOnly a) where T : unmanaged => a.Length == 0 ? IntPtr.Zero : (IntPtr)a.GetUnsafeReadOnlyPtr();

        // the same map made anew from the first tile to the last
        static void Compare(State s, PathGridJob job, Kind kind)
        {
            compared++; var have = job.grid; var anew = new NativeArray<int>(s.cells, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            try
            {
                job.grid = anew; job.Schedule(s.cells, UnityData.GetIdealBatchCount(s.cells), default).Complete(); var refs = CostSheets.Of(have, s.w, s.h); if (refs != null) have = CostSheets.Full(refs, s.w, s.h); try { int d = new ReadOnlySpan<int>(have.GetUnsafeReadOnlyPtr(), s.cells).CommonPrefixLength(new ReadOnlySpan<int>(anew.GetUnsafeReadOnlyPtr(), s.cells)); if (d == s.cells) return;
                wrong++; if (firstWrong == "") firstWrong = $"tile {s.map.cellIndices.IndexToCell(d)}: {have[d]}, made anew {anew[d]}, for {kind.ask}"; } finally { if (refs != null) have.Dispose(); }
            }
            finally { anew.Dispose(); }
        }

        [HarmonyPatch(typeof(PathFinder), nameof(PathFinder.Dispose))]
        static class Patch_Gone
        {
            static void Prefix(PathFinder __instance)
            {
                var s = Of(__instance.map); if (s == null || __instance.disposed || !ReferenceEquals(s.finder, __instance)) return; last = null; states.Remove(__instance.map);
                __instance.ForceCompleteScheduledJobs(); foreach (var k in s.kept) if (!k.busy) CostSheets.Drop(k.grid); else CostSheets.Clear(k.grid); s.kept.Clear();     // those in use are in the game's list and are given back by the game, after their work is done
            }
        }
        // cost maps nobody uses at the moment are given back at the next look instead of after a while (they are made again when needed)
        internal static void LessSoon() { foreach (var x in states) { var s = x.Value; s.lastTidy = int.MinValue / 2; foreach (var k in s.kept) if (!k.busy) k.used = int.MinValue / 2; } }
        // the fixes are switched off with a game open: from here on the game does it its own way
        internal static void GiveUp()
        {
            last = null; var all = new List<State>(); foreach (var x in states) all.Add(x.Value);
            foreach (var s in all) { states.Remove(s.map); if (s.finder.disposed) continue; s.finder.ForceCompleteScheduledJobs(); foreach (var k in s.kept) if (!k.busy) CostSheets.Drop(k.grid); else CostSheets.Clear(k.grid); s.kept.Clear(); }
        }
        public static string Report(long ticks)
        {
            int n = 0; long mb = 0; if (Find.Maps != null) foreach (var m in Find.Maps) { var s = Of(m); if (s != null) { n += s.kept.Count; mb += s.sheets == true ? s.kept.Count * 8L * CostSheets.Squares(s.w, s.h) : s.kept.Count * 4L * s.cells; if (s.sheets == true && n == s.kept.Count) mb += CostSheets.Bytes; } }
            return $"cost maps: asked {asked:N0}; as it was {asIs:N0}, a few tiles worked out again {fewTiles:N0}, many tiles on another core {inJob:N0}, started from another one {fromOther:N0}, every tile {whole:N0}, the game's way {gameWay:N0}; {tilesDone / (double)Math.Max(1, asked):N0} tiles each on average; tiles changed {logged:N0} ({logged / (double)Math.Max(1, ticks):0.0} a tick, {areaTiles:N0} of them areas), everything anew {dropped:N0}; kept now {n} ({mb / 1048576.0:N0} MB), let go {evicted:N0}; compared with one made anew {compared:N0}, wrong {wrong:N0}{(firstWrong == "" ? "" : ": " + firstWrong)}";
        }
    }
}
