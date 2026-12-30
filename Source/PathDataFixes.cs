using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using HarmonyLib;
using Unity.Collections;
using Verse;

namespace GoneToPlaid
{
    // The pathfinder's map data is brought up to date once a tick from the cells that changed (things moved, hauled,
    // built, mined...). At 350 colonists that was 10.7% of tick time, mostly in two places:
    //
    // 1. Cell connectivity: for every changed cell, the connectivity of it and its 8 neighbours is worked out again,
    //    so a cell next to several changed cells is worked out several times over (each time with a small set cleared
    //    and filled just for those 9 cells). A cell's connectivity depends only on the map (walls, doors, what's
    //    walkable), which doesn't change while this runs, so here each affected cell is worked out once and written
    //    once: the same values end up in the data.
    // 2. The set of changed cells is cleared every tick; once it has held a whole map's worth of cells (after loading
    //    or a big change) it keeps that size, and clearing it means wiping its whole table every tick. Here it is
    //    given back its spare room when it is far larger than what it holds. Only its capacity changes.
    [HarmonyPatch(typeof(ConnectivitySource), nameof(ConnectivitySource.UpdateIncrementally))]
    public static class ConnectivityOncePerCell
    {
        static readonly AccessTools.FieldRef<SimplePathFinderDataSource<CellConnection>, Map> mapOf = AccessTools.FieldRefAccess<SimplePathFinderDataSource<CellConnection>, Map>("map");
        static readonly AccessTools.FieldRef<SimplePathFinderDataSource<CellConnection>, NativeArray<CellConnection>> dataOf = AccessTools.FieldRefAccess<SimplePathFinderDataSource<CellConnection>, NativeArray<CellConnection>>("data");
        static readonly Func<ConnectivitySource, IntVec3, CellConnection> compute = AccessTools.MethodDelegate<Func<ConnectivitySource, IntVec3, CellConnection>>(AccessTools.Method(typeof(ConnectivitySource), "ComputeCellConnectivity"));
        [ThreadStatic] static bool[] marks;
        [ThreadStatic] static List<int> touched;
        public static long calls, cells, wouldHave;
        static bool Prepare() => PlaidMod.Settings.speedPathData;

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(ConnectivitySource __instance, List<IntVec3> cellDeltas, ref bool __result)
        {
            var map = mapOf(__instance);
            if (map == null || cellDeltas == null) return true;
            var ci = map.cellIndices;
            int n = ci.NumGridCells;
            var m = marks;
            if (m == null || m.Length < n) marks = m = new bool[n];
            var list = touched ??= new List<int>(256);
            list.Clear();
            int mx = map.Size.x - 1, mz = map.Size.z - 1;
            foreach (IntVec3 cell in cellDeltas)
            {
                // CellRect.FromCell(cell).ExpandedBy(1).ClipInsideMap(map)
                int x0 = Math.Max(cell.x - 1, 0), x1 = Math.Min(cell.x + 1, mx), z0 = Math.Max(cell.z - 1, 0), z1 = Math.Min(cell.z + 1, mz);
                for (int z = z0; z <= z1; z++)
                    for (int x = x0; x <= x1; x++)
                    {
                        wouldHave++;
                        int idx = ci.CellToIndex(x, z);
                        if (m[idx]) continue;
                        m[idx] = true; list.Add(idx);
                    }
            }
            ref var data = ref dataOf(__instance);
            for (int i = 0; i < list.Count; i++)
            {
                int idx = list[i];
                data[idx] = compute(__instance, ci.IndexToCell(idx));
                m[idx] = false;
            }
            cells += list.Count; calls++;
            list.Clear();
            __result = false;   // what the game's version returns
            return false;
        }
    }

    // The parts of the path data (walls, doors, water, light, reserved blueprints ...) each take in the changed tiles.
    // The game hands them to other threads and waits, every tick. With a few dozen changed tiles there is next to
    // nothing to do for any of them but one: the part for blueprints asks, for each blueprint or frame on a changed tile
    // and each faction, who reserved it, and off the main thread that means reading the whole list of reservations each
    // time. Here, with few changed tiles, the parts are done one after the other on the main thread, where that question
    // is answered from the reservations grouped by target (ReservationIndex); with many, the others are shared out as
    // before and that one is done after them.
    [HarmonyPatch(typeof(PathFinderMapData), nameof(PathFinderMapData.GatherData))]
    public static class PathDataInPlace
    {
        const int Few = 1500; public static long here, shared, tiles; public static void Zero() => here = shared = tiles = 0;
        static bool Prepare() => PlaidMod.Settings.speedPathData;
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var list = code.ToList(); int at = list.FindIndex(c => c.operand is MethodInfo m && m.DeclaringType == typeof(Parallel) && m.Name == nameof(Parallel.ForEach) && m.IsGenericMethod && m.GetGenericArguments()[0] == typeof(IPathFinderDataSource) && m.GetParameters().Length == 2);
            var kept = AccessTools.Field(typeof(PathFinderMapData), "lastGatherTick"); int before = list.FindIndex(c => c.LoadsField(kept)); int second = at < 0 ? -1 : list.FindIndex(at + 1, c => c.operand is MethodInfo m && m.DeclaringType == typeof(Parallel));
            if (at < 0 || before < 0 || before > at || second < 0) { Log.Warning("[Gone to Plaid] Path data: GatherData looks different; its parts are shared out as in the game."); return list; }
            list[at].opcode = OpCodes.Call; list[at].operand = AccessTools.Method(typeof(PathDataInPlace), nameof(Sources)); list.Insert(at, new CodeInstruction(OpCodes.Ldarg_0) { labels = new List<Label>(list[at].labels) }); list[at + 1].labels.Clear(); return list;
        }
        static ParallelLoopResult Sources(IEnumerable<IPathFinderDataSource> sources, Action<IPathFinderDataSource> act, PathFinderMapData data)
        {
            if (!PlaidMod.Settings.speedPathData || !MapWork.Has(MapWork.PathIn) || !(sources is List<IPathFinderDataSource> l) || Environment.CurrentManagedThreadId != SpeedCaches.mainThread) return Parallel.ForEach(sources, act);
            int n = data.cellDeltas.Count; tiles += n; List<Exception> wrong = null; if (n > Few) { shared++; try { Parallel.ForEach(l.Where(s => !(s is FactionSource)), act); } catch (AggregateException e) { wrong = e.InnerExceptions.ToList(); } } else here++;
            for (int i = 0; i < l.Count; i++) { if (n > Few && !(l[i] is FactionSource)) continue; try { act(l[i]); } catch (Exception e) { (wrong ??= new List<Exception>()).Add(e); } }
            if (wrong != null) throw new AggregateException(wrong); return default;   // the game doesn't look at the result
        }
        public static string Describe() => $"path data taken in on the main thread {here:N0} times, shared out {shared:N0} times, {tiles / (double)Math.Max(1, here + shared):0} changed tiles each";
    }

    // GatherData empties the changed-cell list and set at the end of every tick. The set was made as big as the
    // whole map, and emptying it wipes its whole table however few cells it holds. Here, when it holds only a few
    // cells, each one is taken out instead, and the table is left as it is. The set is only ever asked whether it
    // holds a cell, so what it holds is all that matters, and that is the same.
    [HarmonyPatch(typeof(PathFinderMapData), nameof(PathFinderMapData.GatherData))]
    public static class PathDeltaSetEmpty
    {
        static readonly FieldInfo setField = AccessTools.Field(typeof(PathFinderMapData), "cellDeltaSet");
        static readonly FieldInfo listField = AccessTools.Field(typeof(PathFinderMapData), "cellDeltas");
        static readonly AccessTools.FieldRef<PathFinderMapData, HashSet<IntVec3>> setOf = AccessTools.FieldRefAccess<PathFinderMapData, HashSet<IntVec3>>("cellDeltaSet");
        public static long oneByOne, whole; public static bool Ready;
        static bool Prepare() => PlaidMod.Settings.speedPathData;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var list = code.ToList();
            var setClear = AccessTools.Method(typeof(HashSet<IntVec3>), nameof(HashSet<IntVec3>.Clear));
            var listClear = AccessTools.Method(typeof(List<IntVec3>), nameof(List<IntVec3>.Clear));
            int a = 0, b = 0; Ready = false;
            for (int i = 1; i < list.Count; i++)
            {
                if (list[i].Calls(listClear) && list[i - 1].LoadsField(listField))
                {
                    // this.cellDeltas.Clear()  ->  ClearDeltas(this.cellDeltas, this)
                    list[i].opcode = OpCodes.Call; list[i].operand = AccessTools.Method(typeof(PathDeltaSetEmpty), nameof(ClearDeltas));
                    list.Insert(i, new CodeInstruction(OpCodes.Ldarg_0)); i++; a++;
                }
                else if (list[i].Calls(setClear) && list[i - 1].LoadsField(setField))
                {
                    list[i].opcode = OpCodes.Call; list[i].operand = AccessTools.Method(typeof(PathDeltaSetEmpty), nameof(ClearSet)); b++;
                }
            }
            if (a != 1 || b != 1) { Log.Warning("[Gone to Plaid] Path data: the end of GatherData looks different (" + a + "/" + b + "); left as the game has it."); return code; }
            Ready = true; return list;
        }

        public static void ClearDeltas(List<IntVec3> deltas, PathFinderMapData self)
        {
            CostMaps.Gathered(self, deltas);
            var set = setOf(self);
            int n = deltas.Count;
            if (set != null && n > 0 && set.Count == n && n * 16 < set.EnsureCapacity(0))
            {
                for (int i = 0; i < n; i++) set.Remove(deltas[i]);
                oneByOne++;
            }
            else whole++;
            deltas.Clear(); if (n < Usual && deltas.Capacity > Roomy) { deltas.Capacity = 0; given += 12; }
        }
        // both are made with room for every tile of the map: 0.93 GB on a map of 27 million tiles. After the first time only some thousands are ever in them
        const int Usual = 65536, Roomy = 1 << 20; public static long given;

        public static void ClearSet(HashSet<IntVec3> set)
        {
            int n = set.Count; if (n > 0) set.Clear();   // already empty: nothing to wipe
            if (n < Usual && set.EnsureCapacity(0) > Roomy) { set.TrimExcess(); given += 24; }
        }
    }
}
