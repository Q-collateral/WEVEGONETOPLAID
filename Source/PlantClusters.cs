using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Map generation's Plants step asks, for nearly every cell, how far away the clumps of each clumping plant are
    // (CalculateDistancesToNearbyClusters): it reads the things in every cell within twice the biome's largest clump
    // radius (about 800 cells) and keeps, for each clumping plant, the middle one of their squared distances. That was
    // 4.4 s of the step. Here, while the step runs, the clumping plants on the map are kept in a coarse grid (16x16-cell
    // squares), up to date through the map's own thing grid (whatever is put in or taken out of a cell is put in or
    // taken out here too), and each ask looks only at the clumping plants in the squares around the cell. The same
    // cells count (the game's own radial pattern, by a table), the same squared distances are kept and sorted, and the
    // middle one is taken the same way; the plants are entered in the same order (by the first cell the game would
    // have found each in). The first 100 asks of each map and every 200th after are also worked out by the game's own
    // code and compared; on any difference this is switched off for the session.
    [HarmonyPatch]
    public static class PlantClusterGrid
    {
        const int Shift = 4;
        struct Entry { public int x, z; public Thing t; }
        sealed class Pattern { public int num, m, side; public int[] index; }
        sealed class Acc { public ThingDef def; public readonly List<float> d = new List<float>(16); public int first, firstPos; }

        static Map active; static int sizeX, sizeZ, bw, bh; static List<Entry>[] buckets;
        static int mapAsks;
        static readonly Dictionary<int, Pattern> patterns = new Dictionary<int, Pattern>();
        static readonly Dictionary<ThingDef, Acc> byDef = new Dictionary<ThingDef, Acc>();
        static readonly List<Acc> accs = new List<Acc>(), spare = new List<Acc>();
        static readonly Dictionary<ThingDef, float> check = new Dictionary<ThingDef, float>();
        public static long asks, verified, mismatches, maps, added, removed, entries; public static double buildMs;
        static bool off; static string offWhy;
        static Harmony gridHarmony; static bool gridPatched;

        static readonly AccessTools.FieldRef<ThingGrid, Map> gridMap = AccessTools.FieldRefAccess<ThingGrid, Map>("map");
        static readonly AccessTools.FieldRef<ThingGrid, List<Thing>[]> gridLists = AccessTools.FieldRefAccess<ThingGrid, List<Thing>[]>("thingGrid");
        static readonly AccessTools.FieldRef<WildPlantSpawner, Map> spawnerMap = AccessTools.FieldRefAccess<WildPlantSpawner, Map>("map");
        static readonly AccessTools.FieldRef<Dictionary<ThingDef, float>> distances = AccessTools.StaticFieldRefAccess<Dictionary<ThingDef, float>>(AccessTools.Field(typeof(WildPlantSpawner), "distanceSqToNearbyClusters"));
        static readonly AccessTools.FieldRef<Dictionary<ThingDef, List<float>>> nearby = AccessTools.StaticFieldRefAccess<Dictionary<ThingDef, List<float>>>(AccessTools.Field(typeof(WildPlantSpawner), "nearbyClusters"));
        static readonly AccessTools.FieldRef<List<KeyValuePair<ThingDef, List<float>>>> nearbyList = AccessTools.StaticFieldRefAccess<List<KeyValuePair<ThingDef, List<float>>>>(AccessTools.Field(typeof(WildPlantSpawner), "nearbyClustersList"));

        [HarmonyPatch(typeof(WildPlantSpawner), "CalculateDistancesToNearbyClusters")]
        static class Original
        {
            [HarmonyReversePatch]
            internal static void Call(WildPlantSpawner instance, IntVec3 c) => throw new NotImplementedException("stub");
        }

        static bool Clumping(Thing t) => t.def.category == ThingCategory.Plant && t.def.plant != null && t.def.plant.GrowsInClusters;

        // ---------------------------------------------------------------- the grid, for the length of the step
        [HarmonyPatch(typeof(GenStep_Plants), nameof(GenStep_Plants.Generate))]
        static class Patch_Step
        {
            [HarmonyPriority(-100)]      // after the quick way (PlantsFast), which does the whole step when it can: then there is nothing left to do here
            static void Prefix(Map map, bool __runOriginal)
            {
                if (!__runOriginal || off || map == null || active != null || !PlaidMod.Settings.speedPlantClusters || PlantsFast.Active(map)) return;
                try { Build(map); }
                catch (Exception e) { Stop(); Log.Warning("[Gone to Plaid] Plant clump grid not made: " + e.Message); }
            }
            static Exception Finalizer(Exception __exception) { Stop(); return __exception; }
        }

        static void Build(Map map)
        {
            var sw = Stopwatch.StartNew();
            if (Optimizations.OthersPatch(AccessTools.Method(typeof(WildPlantSpawner), "CalculateDistancesToNearbyClusters"))) return;
            if (!PatchGrid()) return;
            Reset(map.Size.x, map.Size.z);
            var tg = map.thingGrid;
            listAt = cell => tg.ThingsListAtFast(cell);
            var lists = gridLists(map.thingGrid);
            var ci = map.cellIndices;
            for (int i = 0; i < lists.Length; i++)
            {
                var l = lists[i];
                if (l == null || l.Count == 0) continue;
                for (int k = 0; k < l.Count; k++)
                {
                    var t = l[k];
                    if (t != null && Clumping(t)) { var c = ci.IndexToCell(i); Add(c.x, c.z, t); }
                }
            }
            mapAsks = 0; maps++;
            active = map;
            buildMs += sw.Elapsed.TotalMilliseconds;
        }

        static void Stop() { active = null; buckets = null; listAt = null; UnpatchGrid(); }

        internal static void Reset(int sx, int sz)
        {
            sizeX = sx; sizeZ = sz;
            bw = (sizeX + (1 << Shift) - 1) >> Shift; bh = (sizeZ + (1 << Shift) - 1) >> Shift;
            buckets = new List<Entry>[bw * bh];
        }
        static Func<IntVec3, List<Thing>> listAt;

        internal static void Add(int x, int z, Thing t)
        {
            int b = (z >> Shift) * bw + (x >> Shift);
            (buckets[b] ??= new List<Entry>(4)).Add(new Entry { x = x, z = z, t = t });
            added++;
        }

        internal static void Remove(int x, int z, Thing t)
        {
            var l = buckets[(z >> Shift) * bw + (x >> Shift)];
            if (l == null) return;
            for (int i = 0; i < l.Count; i++)
                if (l[i].x == x && l[i].z == z && ReferenceEquals(l[i].t, t)) { l.RemoveAt(i); removed++; return; }
        }

        // the map's thing grid: Register puts a thing in each cell it covers, Deregister takes it out of each (only where
        // it is). Patched only while the Plants step runs.
        static bool PatchGrid()
        {
            if (gridPatched) return true;
            gridHarmony ??= new Harmony(Optimizations.Id + ".plantgrid");
            gridHarmony.Patch(AccessTools.Method(typeof(ThingGrid), nameof(ThingGrid.Register)), postfix: new HarmonyMethod(typeof(PlantClusterGrid), nameof(RegisterPost)));
            gridHarmony.Patch(AccessTools.Method(typeof(ThingGrid), nameof(ThingGrid.Deregister)), prefix: new HarmonyMethod(typeof(PlantClusterGrid), nameof(DeregisterPre)), postfix: new HarmonyMethod(typeof(PlantClusterGrid), nameof(DeregisterPost)));
            gridPatched = true;
            return true;
        }
        static void UnpatchGrid()
        {
            if (!gridPatched) return;
            gridPatched = false;
            try { gridHarmony.UnpatchAll(gridHarmony.Id); } catch { }
        }

        static void RegisterPost(ThingGrid __instance, Thing t)
        {
            if (active == null || t == null || !ReferenceEquals(gridMap(__instance), active) || !Clumping(t)) return;
            CellRect r = t.def.size.x == 1 && t.def.size.z == 1 ? CellRect.SingleCell(t.Position) : t.OccupiedRect();
            for (int z = r.minZ; z <= r.maxZ; z++)
                for (int x = r.minX; x <= r.maxX; x++)
                {
                    if (x < 0 || z < 0 || x >= sizeX || z >= sizeZ) { active = null; buckets = null; return; }   // the game destroys it: not followed here (the game's own ask from now on)
                    Add(x, z, t);
                }
        }

        static void DeregisterPre(ThingGrid __instance, Thing t, bool doEvenIfDespawned, out CellRect __state)
        {
            __state = new CellRect(0, 0, 0, 0);
            if (active == null || t == null || !ReferenceEquals(gridMap(__instance), active) || !Clumping(t)) return;
            if (!t.Spawned && !doEvenIfDespawned) return;
            __state = t.def.size.x == 1 && t.def.size.z == 1 ? CellRect.SingleCell(t.Position) : t.OccupiedRect();
        }

        static void DeregisterPost(ThingGrid __instance, Thing t, CellRect __state)
        {
            if (active == null || __state.Width == 0) return;
            for (int z = __state.minZ; z <= __state.maxZ; z++)
                for (int x = __state.minX; x <= __state.maxX; x++)
                    if (x >= 0 && z >= 0 && x < sizeX && z < sizeZ) Remove(x, z, t);
        }

        // ---------------------------------------------------------------- the ask
        static Pattern PatternFor(int num)
        {
            if (patterns.TryGetValue(num, out var p)) return p;
            int m = 0;
            for (int i = 0; i < num; i++) { var o = GenRadial.RadialPattern[i]; m = Math.Max(m, Math.Max(Math.Abs(o.x), Math.Abs(o.z))); }
            int side = 2 * m + 1;
            var idx = new int[side * side];
            for (int i = 0; i < idx.Length; i++) idx[i] = -1;
            for (int i = 0; i < num; i++)
            {
                var o = GenRadial.RadialPattern[i];
                int k = (o.z + m) * side + (o.x + m);
                if (idx[k] < 0) idx[k] = i;
            }
            p = new Pattern { num = num, m = m, side = side, index = idx };
            patterns[num] = p;
            return p;
        }

        [HarmonyPatch(typeof(WildPlantSpawner), "CalculateDistancesToNearbyClusters")]
        static class Patch_Ask
        {
            static bool Prefix(WildPlantSpawner __instance, IntVec3 c)
            {
                if (active == null || off) return true;
                var map = spawnerMap(__instance);
                if (!ReferenceEquals(map, active)) return true;
                asks++; mapAsks++;
                bool sample = mapAsks <= 100 || mapAsks % 200 == 0;
                var dict = distances();
                if (!sample)
                {
                    nearby().Clear(); nearbyList().Clear();
                    Fill(map, c, dict);
                    return false;
                }
                check.Clear();
                Fill(map, c, check);
                Original.Call(__instance, c);
                verified++;
                if (!Same(check, dict))
                {
                    mismatches++; off = true; offWhy = $"cell {c}: {Show(check)} against the game's {Show(dict)}";
                    Log.Warning("[Gone to Plaid] Plant clump distances switched off for this session: " + offWhy);
                    Stop();
                }
                return false;
            }
        }

        static void Fill(Map map, IntVec3 c, Dictionary<ThingDef, float> into)
        {
            float radius = MapGenUtility.BiomeAt(map, c).MaxWildAndCavePlantsClusterRadius * 2;
            Collect(c, GenRadial.NumCellsInRadius(radius), into);
        }

        // the clumping plants within the first `num` cells of the radial pattern around c, from the grid
        internal static void Collect(IntVec3 c, int num, Dictionary<ThingDef, float> into)
        {
            var p = PatternFor(num);
            int m = p.m, side = p.side;
            int x0 = Math.Max(0, c.x - m), x1 = Math.Min(sizeX - 1, c.x + m), z0 = Math.Max(0, c.z - m), z1 = Math.Min(sizeZ - 1, c.z + m);
            accs.Clear(); byDef.Clear();
            if (x0 <= x1 && z0 <= z1)
            {
                for (int bz = z0 >> Shift; bz <= z1 >> Shift; bz++)
                    for (int bx = x0 >> Shift; bx <= x1 >> Shift; bx++)
                    {
                        var l = buckets[bz * bw + bx];
                        if (l == null) continue;
                        for (int i = 0; i < l.Count; i++)
                        {
                            var e = l[i];
                            int dx = e.x - c.x, dz = e.z - c.z;
                            if (dx < -m || dx > m || dz < -m || dz > m) continue;
                            int ri = p.index[(dz + m) * side + (dx + m)];
                            if (ri < 0) continue;
                            var def = e.t.def;
                            if (!byDef.TryGetValue(def, out var a))
                            {
                                if (spare.Count > 0) { a = spare[spare.Count - 1]; spare.RemoveAt(spare.Count - 1); } else a = new Acc();
                                a.def = def; a.d.Clear(); a.first = int.MaxValue; a.firstPos = int.MaxValue;
                                byDef[def] = a; accs.Add(a);
                            }
                            a.d.Add((float)(dx * dx + dz * dz));
                            if (ri < a.first) { a.first = ri; a.firstPos = -1; }
                            else if (ri == a.first) a.firstPos = -1;
                        }
                    }
            }
            // the game finds the plants cell by cell in its radial order, and in a cell in list order
            if (accs.Count > 1)
            {
                for (int i = 0; i < accs.Count; i++)
                {
                    var a = accs[i];
                    var cell = c + GenRadial.RadialPattern[a.first];
                    var things = listAt(cell);
                    int pos = int.MaxValue;
                    for (int k = 0; k < things.Count; k++) if (ReferenceEquals(things[k].def, a.def)) { pos = k; break; }
                    a.firstPos = pos;
                }
                accs.Sort((u, v) => u.first != v.first ? u.first.CompareTo(v.first) : u.firstPos.CompareTo(v.firstPos));
            }
            into.Clear();
            for (int i = 0; i < accs.Count; i++)
            {
                var a = accs[i];
                a.d.Sort();
                into.Add(a.def, a.d[a.d.Count / 2]);
                a.def = null;
                spare.Add(a);
            }
            accs.Clear(); byDef.Clear();
            entries += into.Count;
        }

        static bool Same(Dictionary<ThingDef, float> a, Dictionary<ThingDef, float> b)
        {
            if (a.Count != b.Count) return false;
            using (var ea = a.GetEnumerator())
            using (var eb = b.GetEnumerator())
                while (ea.MoveNext() && eb.MoveNext())
                    if (!ReferenceEquals(ea.Current.Key, eb.Current.Key) || ea.Current.Value != eb.Current.Value) return false;
            return true;
        }
        static string Show(Dictionary<ThingDef, float> d) { var l = new List<string>(); foreach (var kv in d) l.Add(kv.Key.defName + " " + kv.Value); return "[" + string.Join(", ", l) + "]"; }

        public static string Describe() => maps == 0 ? "plant clump grid: not used" :
            $"plant clump distances from the grid {asks:N0} in {maps} maps (grid made in {buildMs:N0} ms; {added:N0} plants put in, {removed:N0} taken out), {verified:N0} compared with the game's, {mismatches} differences" + (off ? " (switched off: " + offWhy + ")" : "");
    }
}
