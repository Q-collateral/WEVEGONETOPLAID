using System;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Placing the wild plants when a map is made (20 of the 25 seconds on a 1000 x 1000 map). For nearly every tile the game asks what grows nearby.
    // Here the map is kept in a form in which those questions are cheap, and it is kept up while the plants are placed:
    //  - a bitmap for each kind of plant that grows in clumps (one bit a tile). "How far away is the middle one of the clump": the rows of bits around
    //    the tile are laid under rings of growing size and the ones are counted.
    //  - for every region how many plants of each kind it holds. "Is it full here", "is there too much of this": the game adds up the regions around
    //    the tile, in a certain order. The same regions in the same order here, but as plain numbers, once per tile and distance.
    //  - the lists of things in every region are not kept up plant by plant. What has to go into which region is written down, and all lists are
    //    made at the end of the step, in one go, with the right size and in the order in which the game would have filled them.
    //  - a bitmap of all tiles where anything can grow at all (no plant, wall or cover there, fertile, no deep snow): most tiles of rock and water are passed by
    //    with one look at one bit. It is made at the beginning, by all cores, row by row; the game's step then comes to the tiles in random order.
    //  - for every sort of ground (terrain, fertility, polluted or not) one bit for each kind of plant: can it ever grow there? The game is asked once for each sort.
    //    That takes the place of the list of all the biome's plants, which the game copies and goes through for every tile.
    // The game still decides everything itself; it only gets these answers faster. So with the same seed the same map comes out.
    public static unsafe partial class PlantsFast
    {
        const ThingRequestGroup Plants = ThingRequestGroup.NonStumpPlant;
        static Map map; static WildPlantSpawner spawner; static ThingGrid grid; public static bool Off, Verify; static string why = "";
        // the regions as numbers
        static Region[] regs; static int nr, w, h; static int[] at; static CellRect[] box; static int[] linkFrom, linkTo; static float[] want; static int[] size; static int[] closed, queue; static int stamp;
        // how many of what in which region
        static short[] local; static ThingDef[] defs; static int nd; static ushort[] have; static int[] plants; static bool counted;
        // what still has to go into the lists
        struct Todo { public Thing t; public int r; }
        static Todo[] todo = Array.Empty<Todo>(); static int todos; static readonly List<Region> touched = new List<Region>();
        public static long asks, walks, clumpAsks, placed, listed, recounts, maps; public static double beginMs, listMs, stepMs; public static long listChecks, listWrong;
        internal static bool Active(Map m) => map != null && ReferenceEquals(map, m);
        internal static bool Ready(Map m) { if (!Active(m)) return false; if (m.regionDirtyer.AnyDirty) { Stop("the regions changed"); return false; } if (!counted) Count(); return true; }

        // ---------------------------------------------------------------- begin and end
        [HarmonyPatch(typeof(GenStep_Plants), nameof(GenStep_Plants.Generate))]
        static class Patch_Step
        {
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(Map map)
            {
                if (Off || !MapWork.Has(MapWork.Making) || map == null || PlantsFast.map != null || !PlaidMod.Settings.speedPlantClusters || !PlaidMod.Settings.speedPlantsAhead) return true;
                try { Begin(map); } catch (Exception e) { Stop("it didn't start"); MapWork.Fail("placing plants the quick way", e); } if (PlantsFast.map == null) return true;
                var w0 = Stopwatch.StartNew(); try { Step(map); } finally { stepMs += w0.Elapsed.TotalMilliseconds; if (Verify) Check(); Stop(""); } return false;
            }
        }
        // the game's step. Every plant that comes must have been seen by the two hooks below, otherwise the counts here would be wrong; then the game's way is used
        static long seenList, seenGrid;
        static void Step(Map map)
        {
            var s = map.wildPlantSpawner; float factor = s.CurrentPlantDensityFactor, whole = s.CurrentWholeMapNumDesiredPlants; if (!Making.Off && InWaves(map, factor, whole)) return;
            bool pass = !Optimizations.OthersPatch(AccessTools.PropertyGetter(typeof(Rand), nameof(Rand.Value))) && !Optimizations.OthersPatch(AccessTools.Method(typeof(Rand), nameof(Rand.Chance)));
            foreach (var c in map.cellsInRandomOrder.GetAll())
            {
                // nothing can grow here: the game draws its one random number for the tile and finds that out
                if (floors && (c.z < floor.minZ || c.z > floor.maxZ)) { if (pass) Rand.iterations++; else Rand.Chance(0.001f); shut++; continue; }
                if (pass && open != null && (open[c.z * row + (c.x >> 6)] >> (c.x & 63) & 1) == 0) { Rand.iterations++; shut++; continue; }
                if (Rand.Chance(0.001f)) continue; long a = seenList, b = seenGrid, t0 = T0(); bool came = Copy.Check(s, c, factor, whole, true); if (t0 != 0 && came) T(5, t0); if (came && PlantsFast.map != null && (a == seenList || b == seenGrid)) { counted = false; Stop("the game's own lists were filled without a word"); }
            }
        }
        // The game's four functions that choose a plant, copied, with the questions going straight to the answers here. (Putting the answers in with
        // patches on the questions isn't safe: the computer may already have built those functions into the ones that call them.)
        static class Copy
        {
            [MethodImpl(MethodImplOptions.NoInlining)] public static bool Check(WildPlantSpawner s, IntVec3 c, float factor, float whole, bool growth) => throw new NotImplementedException();
            [MethodImpl(MethodImplOptions.NoInlining)] public static void Grow(WildPlantSpawner s, IntVec3 c, List<ThingDef> to, bool cave, float factor) => throw new NotImplementedException();
            [MethodImpl(MethodImplOptions.NoInlining)] public static float Weight(WildPlantSpawner s, ThingDef d, IntVec3 c, Dictionary<ThingDef, float> clumps, float whole, float factor) => throw new NotImplementedException();
            public static int state; static readonly MethodInfo size_ = AccessTools.PropertyGetter(typeof(Map), nameof(Map.Size));
            static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code)
            {
                var all = code.ToList(); for (int at = 0; at < all.Count; at++)
                {
                    var c = all[at];
                    // "how many of this kind are there, how many plants": on a map with floors only those of the same floor
                    if (c.operand is MethodInfo y && y.DeclaringType == typeof(ListerThings) && (y.Name == "ThingsOfDef" || y.Name == "ThingsInGroup") && at + 1 < all.Count && all[at + 1].operand is MethodInfo cn && cn.Name == "get_Count") { counted++; yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(Copy), y.Name == "ThingsOfDef" ? nameof(OfKind) : nameof(OfGroup))) { labels = c.labels, blocks = c.blocks }; at++; continue; }
                    string to = null; if (c.operand is MethodInfo z && z == size_) { yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(PlantsFast), nameof(FloorSize))) { labels = c.labels, blocks = c.blocks }; continue; } if (c.operand is MethodInfo m && m.DeclaringType == typeof(WildPlantSpawner)) switch (m.Name) { case "SaturatedAt": to = nameof(Full); break; case "CalculatePlantsWhichCanGrowAt": to = nameof(GrowAsked); break; case "CalculateDistancesToNearbyClusters": to = nameof(ClustersAsked); break; case "PlantChoiceWeight": yield return Call(c, typeof(Copy), nameof(Weight)); continue; case "EnoughLowerOrderPlantsNearby": to = nameof(EnoughAsked); break; case "LocalPlantProportionsWeightFactor": to = nameof(Share); break; }
                    if (to == null && c.operand is MethodInfo t && t.Name == "TryGetValue" && t.DeclaringType == typeof(Dictionary<ThingDef, float>)) to = nameof(Nearest); yield return to == null ? c : Call(c, typeof(PlantsFast), to);
                }
            }
            static int OfKind(ListerThings l, ThingDef d) => dress && map != null ? PlantsNow(d) : l.ThingsOfDef(d).Count; static int OfGroup(ListerThings l, ThingRequestGroup g) => dress && map != null && g == Plants ? PlantsNow() : l.ThingsInGroup(g).Count;
            static int swapped, counted; static CodeInstruction Call(CodeInstruction c, Type t, string n) { swapped++; return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(t, n)) { labels = c.labels, blocks = c.blocks }; }
            public static bool Ready()
            {
                if (state != 0) return state == 1; state = 2; swapped = counted = 0; var how = AccessTools.Method(typeof(Copy), nameof(Swap));
                void Make(string game, string here) => Harmony.ReversePatch(AccessTools.Method(typeof(WildPlantSpawner), game), new HarmonyMethod(typeof(Copy), here), how);
                Make("CheckSpawnWildPlantAt", nameof(Check)); Make("CalculatePlantsWhichCanGrowAt", nameof(Grow)); Make("PlantChoiceWeight", nameof(Weight)); if (swapped != 7 || counted != 2) { why = "the game chooses plants in another way (" + swapped + ", " + counted + ")"; return false; } state = 1; return true;
            }
        }
        static bool Others()
        {
            foreach (var n in new[] { "CheckSpawnWildPlantAt", "CalculatePlantsWhichCanGrowAt", "PlantChoiceWeight", "SaturatedAt", "EnoughLowerOrderPlantsNearby", "LocalPlantProportionsWeightFactor", "CalculateDistancesToNearbyClusters", "GetDesiredPlantsCountIn", "GetCommonalityPctOfPlant" }) if (Optimizations.OthersPatch(AccessTools.Method(typeof(WildPlantSpawner), n), ModCompat.For.Growing)) return true;
            return Optimizations.OthersPatch(AccessTools.Method(typeof(GenStep_Plants), nameof(GenStep_Plants.Generate)), ModCompat.For.Growing) || Optimizations.OthersPatch(AccessTools.Method(typeof(Region), nameof(Region.GetBaseDesiredPlantsCount)), ModCompat.For.Growing) || Optimizations.OthersPatch(AccessTools.Method(typeof(RegionListersUpdater), "RegisterInRegions"), ModCompat.For.Plants) || Optimizations.OthersPatch(AccessTools.Method(typeof(RegionListersUpdater), "GetTouchableRegions"), ModCompat.For.Plants) || Optimizations.OthersPatch(AccessTools.Method(typeof(ListerThings), "Add"), ModCompat.For.Plants) || Optimizations.OthersPatch(AccessTools.Method(typeof(ListerThings), "GroupIncludes"), ModCompat.For.Plants);
        }

        internal static void Begin(Map m)
        {
            var sw = Stopwatch.StartNew(); if (Others()) { why = "another mod changes how plants are placed"; return; } if (!Copy.Ready() || !FloorOf(m)) return; m.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); if (m.regionDirtyer.AnyDirty) return;
            w = m.Size.x; h = m.Size.z; int n = w * h; grid = m.thingGrid; spawner = m.wildPlantSpawner; var g = m.regionGrid.regionGrid; at = new int[n]; var ids = new Dictionary<Region, int>(); var list = new List<Region>(); Region was = null; int id = -1;
            int near0 = Math.Max(0, floor.minZ - 1) * w, near1 = Math.Min(h, floor.maxZ + 2) * w; if (floors) Array.Fill(at, -1);
            for (int i = near0; i < near1; i++) { var r = g[i]; if (r == null || !r.valid) { at[i] = -1; continue; } if (!ReferenceEquals(r, was)) { was = r; if (!ids.TryGetValue(r, out id)) { ids[r] = id = list.Count; list.Add(r); } } at[i] = id; }
            regs = list.ToArray(); nr = regs.Length; box = new CellRect[nr]; want = new float[nr]; size = new int[nr]; closed = new int[nr]; queue = new int[nr + 1]; stamp = 0; linkFrom = new int[nr + 1]; var to = new List<int>(nr * 8);
            for (int r = 0; r < nr; r++)
            {
                var x = regs[r]; box[r] = x.extentsClose; want[r] = float.NaN; size[r] = -1; if (floors && !(box[r].minZ >= floor.minZ && box[r].maxZ <= floor.maxZ)) { want[r] = floorWant(x, true, spawner); size[r] = floorCells(x, spawner); } linkFrom[r] = to.Count; var ls = x.links;
                for (int i = 0; i < ls.Count; i++) for (int k = 0; k < 2; k++) { var o = ls[i].regions[k]; if (o == null || ReferenceEquals(o, x) || !o.type.Passable() || !ids.TryGetValue(o, out int oi) || floors && !(o.extentsClose.minZ >= floor.minZ && o.extentsClose.maxZ <= floor.maxZ) && floorCells(o, spawner) <= 0) continue; bool twice = false; for (int j = linkFrom[r]; j < to.Count && !twice; j++) twice = to[j] == oi; if (!twice) to.Add(oi); }
            }
            linkFrom[nr] = to.Count; linkTo = to.ToArray(); for (int i = near0; i < near1; i++) if (at[i] >= 0 && !regs[at[i]].type.Passable()) at[i] = -1 - at[i] - 1;      // no walk begins there and nothing is listed there
            int max = DefDatabase<ThingDef>.DefCount; local = new short[max + 1]; Array.Fill(local, (short)-1); var ds = new List<ThingDef>(); foreach (var d in DefDatabase<ThingDef>.AllDefsListForReading) if (d.plant != null) { local[d.index] = (short)ds.Count; ds.Add(d); } defs = ds.ToArray(); nd = defs.Length;
            have = new ushort[(long)nr * nd]; plants = new int[nr]; counted = false; todos = 0; near = null; nearAt = -1; nearUsed = 0; lowers.Clear(); lowerSets.Clear(); clumps = new Clump[nd]; clumpList.Clear(); map = m; Count(); Clumps(); Ground(); Places(); PatchIn(); maps++; beginMs += sw.Elapsed.TotalMilliseconds;
        }
        internal static void Stop(string reason)
        {
            if (map == null) return; if (reason != "") { why = reason; } var m = map; try { Flush(); } finally { map = null; floors = false; floorBook = null; PatchOut(); regs = null; at = null; box = null; want = null; size = null; closed = queue = linkFrom = linkTo = plants = null; have = null; local = null; defs = null; grid = null; spawner = null; clumps = null; clumpList.Clear(); lowers.Clear(); lowerSets.Clear(); near = null; places = null; one = null; todo = Array.Empty<Todo>(); open = null; ground = null; soils = null; soilFert = null; soilCount = 0; kinds.Clear(); lastKinds = null; }
        }

        static Harmony hooks; static bool hooked;
        static void PatchIn()
        {
            if (hooked) return; hooks ??= new Harmony(Optimizations.Id + ".plants"); HarmonyMethod H(string n) => new HarmonyMethod(typeof(PlantsFast), n) { priority = Priority.First };
            hooks.Patch(AccessTools.Method(typeof(RegionListersUpdater), nameof(RegionListersUpdater.RegisterInRegions)), prefix: H(nameof(Register))); hooks.Patch(AccessTools.Method(typeof(RegionListersUpdater), nameof(RegionListersUpdater.DeregisterInRegions)), prefix: H(nameof(Deregister)));
            if (open != null || ground != null) hooks.Patch(AccessTools.Method(typeof(TerrainGrid), "DoTerrainChangedEffects"), postfix: H(nameof(TerrainNew)));
            hooks.Patch(AccessTools.Method(typeof(ThingGrid), nameof(ThingGrid.Register)), postfix: H(nameof(GridIn))); hooks.Patch(AccessTools.Method(typeof(ThingGrid), nameof(ThingGrid.Deregister)), prefix: H(nameof(GridOut))); hooked = true;
        }
        static void PatchOut() { if (!hooked) return; hooked = false; try { hooks.UnpatchAll(hooks.Id); } catch { } }

        // ---------------------------------------------------------------- the counts and the lists
        static void Count()
        {
            Flush(); Array.Clear(have); recounts++; for (int r = 0; r < nr; r++) { var l = regs[r].ListerThings; plants[r] = l.ThingsInGroup(Plants).Count; foreach (var kv in l.listsByDef) { int d = kv.Key.index < local.Length ? local[kv.Key.index] : -1; if (d >= 0) have[(long)r * nd + d] = (ushort)kv.Value.Count; } } foreach (var s in lowerSets) Fill(s); nearAt = -1; counted = true;
        }
        static bool Register(Thing thing, Map map)
        {
            if (!Active(map)) return true; seenList++; if (map.regionDirtyer.AnyDirty) { Stop("the regions changed"); return true; } var d = thing.def; if (!ListerThings.EverListable(d, ListerThingsUse.Region)) return false;
            var c = thing.Position; if (d.size.x == 1 && d.size.z == 1 && c.x > 0 && c.z > 0 && c.x < w - 1 && c.z < h - 1)
            {
                int i = c.z * w + c.x, r = at[i]; bool one = r >= 0; if (one) for (int k = -1; k <= 1; k++) { int j = i + k * w; if (at[j - 1] != r && at[j - 1] != -1 || at[j] != r && at[j] != -1 || at[j + 1] != r && at[j + 1] != -1) { one = false; break; } }
                if (one) { Put(thing, d, r); return false; }
            }
            touched.Clear(); RegionListersUpdater.GetTouchableRegions(thing, map, touched, false); for (int k = 0; k < touched.Count; k++) { int r = IdOf(touched[k]); if (r < 0) { touched.Clear(); Stop("a region isn't known"); return true; } } for (int k = 0; k < touched.Count; k++) Put(thing, d, IdOf(touched[k])); touched.Clear(); return false;
        }
        static int IdOf(Region r) { var b = r.extentsClose; for (int z = b.minZ; z <= b.maxZ; z++) for (int x = b.minX; x <= b.maxX; x++) { int i = at[z * w + x]; if (i >= 0 && ReferenceEquals(regs[i], r)) return i; } return -1; }
        static void Put(Thing t, ThingDef d, int r)
        {
            if (todos == todo.Length) Array.Resize(ref todo, Math.Max(4096, todos * 2)); todo[todos++] = new Todo { t = t, r = r }; int l = local[d.index]; nearAt = -1; if (placing) return; if (l >= 0) { have[(long)r * nd + l]++; for (int k = 0; k < lowerSets.Count; k++) lowerSets[k].count[r] += lowerSets[k].times[l]; } if (Groups(d).plant) plants[r]++;
        }
        static void Deregister(Map map) { if (!Active(map)) return; Flush(); counted = false; }

        sealed class In { public int[] groups; public bool plant, haul; }
        static readonly Dictionary<ThingDef, In> groupsOf = new Dictionary<ThingDef, In>(); static In lastIn; static ThingDef lastDef;
        static In Groups(ThingDef d)
        {
            if (ReferenceEquals(d, lastDef)) return lastIn; if (!groupsOf.TryGetValue(d, out var x)) { var l = new List<int>(); foreach (var g in ThingListGroupHelper.AllGroups) if (g.StoreInRegion() && ThingListGroupHelper.Includes(g, d)) l.Add((int)g); groupsOf[d] = x = new In { groups = l.ToArray(), plant = l.Contains((int)Plants) }; } lastDef = d; lastIn = x; return x;
        }
        // everything written down goes into the lists of its region, as ListerThings.Add does it one by one
        internal static void Flush()
        {
            if (todos == 0) return; var sw = Stopwatch.StartNew(); int n = todos; todos = 0; var start = new int[nr + 1]; for (int i = 0; i < n; i++) start[todo[i].r + 1]++; for (int r = 0; r < nr; r++) start[r + 1] += start[r]; var next = (int[])start.Clone(); var all = new Thing[n]; for (int i = 0; i < n; i++) { all[next[todo[i].r]++] = todo[i].t; todo[i].t = null; }
            var seen = new int[DefDatabase<ThingDef>.DefCount + 1]; var perGroup = new int[ThingListGroupHelper.AllGroups.Length]; var kinds = new List<ThingDef>();
            for (int r = 0; r < nr; r++)
            {
                int a = start[r], b = start[r + 1]; if (a == b) continue; var l = regs[r].ListerThings; kinds.Clear(); for (int i = a; i < b; i++) { var d = all[i].def; if (seen[d.index]++ == 0) kinds.Add(d); }
                foreach (var d in kinds) { if (!l.listsByDef.TryGetValue(d, out var x)) { x = new List<Thing>(); l.listsByDef.Add(d, x); } int more = seen[d.index]; seen[d.index] = 0; if (x.Capacity < x.Count + more) x.Capacity = x.Count + more; foreach (int g in Groups(d).groups) perGroup[g] += more; }
                for (int g = 0; g < perGroup.Length; g++) if (perGroup[g] > 0) { var x = l.listsByGroup[g]; if (x == null) { l.listsByGroup[g] = x = new List<Thing>(); l.stateHashByGroup[g] = 0; } if (x.Capacity < x.Count + perGroup[g]) x.Capacity = x.Count + perGroup[g]; l.stateHashByGroup[g] += perGroup[g]; perGroup[g] = 0; }
                ThingDef was = null; List<Thing> own = null; int[] gs = null; var byGroup = l.listsByGroup;
                for (int i = a; i < b; i++) { var t = all[i]; if (!ReferenceEquals(t.def, was)) { was = t.def; own = l.listsByDef[was]; gs = Groups(was).groups; } own.Add(t); if (t is IHaulSource s) l.haulSources.Add(s); for (int k = 0; k < gs.Length; k++) byGroup[gs[k]].Add(t); l.thingListChangedCallbacks?.onThingAdded?.Invoke(t); }
            }
            listed += n; listMs += sw.Elapsed.TotalMilliseconds;
        }
        // the counts against the finished lists (the benchmark, at the end of the step)
        internal static void Check()
        {
            if (map == null) return; Flush(); if (!counted) return; for (int r = 0; r < nr; r++) { listChecks++; var l = regs[r].ListerThings; bool ok = plants[r] == l.ThingsInGroup(Plants).Count; for (int d = 0; ok && d < nd; d++) ok = have[(long)r * nd + d] == l.ThingsOfDef(defs[d]).Count; if (!ok) listWrong++; }
        }

        // ---------------------------------------------------------------- the regions around a tile
        // A walk goes from region to region as the game does it, as long as they are near enough. For every region the ones around it (as far as any question goes)
        // are put side by side once: their boxes, who touches whom as bits, and in which order the game looks at them. For a tile the distances to all of them are
        // worked out in one go, and the walk itself is a few bit operations; the same regions come out in the same order, so the sums are the same to the last bit.
        sealed class Walk { public bool added; public ushort[] all = Array.Empty<ushort>(); public float radius, wanted; public int n, total; public int[] ids = new int[64], low = new int[4]; }
        static List<Walk> near; static int nearUsed, nearAt = -1; static float nearFactor, nearNum;
        sealed class Place { public float reach; public int n; public int[] ids; public float[] minX, maxX, minZ, maxZ, want, cells; public ulong[] touch; public byte[] order; public ushort[] from; }
        static Place[] places; static float reach; static int farAt = -1; static readonly float[] far = new float[72], wants = new float[72]; static BiomeDef one; public static long walksOld;
        static BiomeDef Biome(IntVec3 c) => one ?? MapGenUtility.BiomeAt(map, c);
        static void Places()
        {
            places = new Place[nr]; farAt = -1; reach = 25f; foreach (var d in defs) if (d.plant.GrowsInClusters) reach = Math.Max(reach, d.plant.wildClusterRadius * 1.5f); one = null;
            if (dress) { if (!floorMixed(map, spawner)) { one = MapGenUtility.BiomeAt(map, floor.CenterCell); for (int z = floor.minZ; one != null && z <= floor.maxZ; z += 13) for (int x = z % 11; x < w; x += 11) if (!ReferenceEquals(MapGenUtility.BiomeAt(map, new IntVec3(x, 0, z)), one)) { one = null; break; } } }
            else if (!MapGenUtility.IsMixedBiome(map) && !Optimizations.OthersPatch(AccessTools.Method(typeof(MapGenUtility), "BiomeAt"), ModCompat.For.Growing) && !Optimizations.OthersPatch(AccessTools.Method(typeof(MixedBiomeMapComponent), "GetBiomeAt"))) one = MapGenUtility.BiomeAt(map, map.Center);
        }
        static Place Make(int r0) { var p = Make(r0, reach); return p.n < 0 && reach > 20f ? Make(r0, 20f) : p; }
        static Place Make(int r0, float reach)
        {
            var ids = new List<int> { r0 }; int mark = ++stamp; closed[r0] = mark; ref readonly CellRect a = ref box[r0]; float max = reach * reach; for (int k = 0; k < ids.Count && ids.Count <= 64; k++) for (int j = linkFrom[ids[k]], e = linkFrom[ids[k] + 1]; j < e; j++)
            {
                int o = linkTo[j]; if (closed[o] == mark) continue; ref readonly CellRect b = ref box[o]; float dx = Math.Max(0, Math.Max(b.minX - a.maxX, a.minX - b.maxX)), dz = Math.Max(0, Math.Max(b.minZ - a.maxZ, a.minZ - b.maxZ)); if (!(dx * dx + dz * dz <= max)) continue; closed[o] = mark; ids.Add(o);
            }
            int n = ids.Count; if (n > 64) return new Place { n = -1 }; int m = n + 7 & ~7; var p = new Place { reach = reach, n = n, ids = ids.ToArray(), minX = new float[m], maxX = new float[m], minZ = new float[m], maxZ = new float[m], want = new float[m], cells = new float[m], touch = new ulong[n], from = new ushort[n + 1] }; var order = new List<byte>(n * 8); Array.Fill(p.minX, 1e9f);
            for (int k = 0; k < n; k++)
            {
                int r = ids[k]; ref readonly CellRect b = ref box[r]; p.minX[k] = b.minX; p.maxX[k] = b.maxX; p.minZ[k] = b.minZ; p.maxZ[k] = b.maxZ; float q = want[r]; if (float.IsNaN(q)) q = want[r] = regs[r].GetBaseDesiredPlantsCount(true); int cells = size[r]; if (cells < 0) cells = size[r] = regs[r].CellCount; p.want[k] = q; p.cells[k] = cells;
                p.from[k] = (ushort)order.Count; for (int j = linkFrom[r], e = linkFrom[r + 1]; j < e; j++) { int o = ids.IndexOf(linkTo[j]); if (o >= 0) { order.Add((byte)o); p.touch[k] |= 1UL << o; } }
            }
            p.from[n] = (ushort)order.Count; p.order = order.ToArray(); return p;
        }
        static float Num(IntVec3 c, float factor) { int g = ground == null ? 0 : ground[c.z * w + c.x]; float f = g != 0 ? soilFert[g] : map.fertilityGrid.FertilityAt(c); if (f <= 0f && spawner.HaveAnyPlantsWhichIgnoreFertility) f = 1f; return Biome(c).plantDensity * factor * f; }
        [SkipLocalsInit] static Walk Around(IntVec3 c, float factor, float radius)
        {
            int i = c.z * w + c.x; near ??= new List<Walk>(); if (i != nearAt || factor != nearFactor) { nearAt = i; farAt = -1; nearFactor = factor; nearUsed = 0; nearNum = Num(c, factor); } for (int k = 0; k < nearUsed; k++) if (near[k].radius == radius) return near[k];
            if (nearUsed == near.Count) near.Add(new Walk()); var x = near[nearUsed++]; x.radius = radius; x.n = 0; x.wanted = 0f; x.total = -1; Array.Fill(x.low, -1); walks++; int r0 = at[i]; if (r0 < 0) return x; float num = nearNum, max = radius * radius; var p = places[r0] ??= Make(r0); if (p.n < 0 || !(radius <= p.reach) || OldWalk) { Old(x, c, r0, num, max); return x; }
            int n = p.n; fixed (float* d = far, ws = wants) fixed (float* x0 = p.minX, x1 = p.maxX, z0 = p.minZ, z1 = p.maxZ, bw = p.want, cl = p.cells)
            {
                // how far it is to each of them, and how many plants each wants (Min(want * num, cells), as the game has it)
                if (farAt != i)
                {
                    farAt = i; if (Vector256.IsHardwareAccelerated) { var cx = Vector256.Create((float)c.x); var cz = Vector256.Create((float)c.z); for (int k = 0; k < n; k += 8) { var dx = Vector256.Max(Vector256.Max(Vector256.Load(x0 + k) - cx, cx - Vector256.Load(x1 + k)), Vector256<float>.Zero); var dz = Vector256.Max(Vector256.Max(Vector256.Load(z0 + k) - cz, cz - Vector256.Load(z1 + k)), Vector256<float>.Zero); (dx * dx + dz * dz).Store(d + k); } }
                    else { var cx = Vector128.Create((float)c.x); var cz = Vector128.Create((float)c.z); for (int k = 0; k < n; k += 4) { var dx = Vector128.Max(Vector128.Max(Vector128.Load(x0 + k) - cx, cx - Vector128.Load(x1 + k)), Vector128<float>.Zero); var dz = Vector128.Max(Vector128.Max(Vector128.Load(z0 + k) - cz, cz - Vector128.Load(z1 + k)), Vector128<float>.Zero); (dx * dx + dz * dz).Store(d + k); } }
                    for (int k = 0; k < n; k++) ws[k] = Mathf.Min(bw[k] * num, cl[k]);
                }
                ulong pass = 0; if (Vector256.IsHardwareAccelerated) { var m = Vector256.Create(max); for (int k = 0; k < n; k += 8) pass |= (ulong)Vector256.LessThanOrEqual(Vector256.Load(d + k), m).ExtractMostSignificantBits() << k; } else { var m = Vector128.Create(max); for (int k = 0; k < n; k += 4) pass |= (ulong)Vector128.LessThanOrEqual(Vector128.Load(d + k), m).ExtractMostSignificantBits() << k; }
                if (n < 64) pass &= (1UL << n) - 1; pass &= ~1UL; byte* q = stackalloc byte[64]; q[0] = 0; int head = 0, tail = 1; float sum = 0f; fixed (int* ids = x.ids, all = p.ids) fixed (ulong* touch = p.touch) fixed (byte* order = p.order)
                    while (head < tail)
                    {
                        int r = q[head]; ids[head++] = all[r]; sum += ws[r]; ulong m = touch[r] & pass; if (m == 0) continue; pass &= ~m; if ((m & m - 1) == 0) { q[tail++] = (byte)BitOperations.TrailingZeroCount(m); continue; }
                        for (byte* o = order + p.from[r]; m != 0; o++) { ulong b = 1UL << *o; if ((m & b) == 0) continue; m &= ~b; q[tail++] = *o; }
                    }
                x.n = head; x.wanted = sum;
            }
            return x;
        }
        // the walk as it was: for places with more than 64 regions around
        public static bool OldWalk, OldClumps;
        static void Old(Walk x, IntVec3 c, int r0, float num, float max)
        {
            walksOld++; var ids = x.ids; int mark = ++stamp, head = 0, tail = 0; var q = queue; var done = closed; q[tail++] = r0; done[r0] = mark;
            while (head < tail)
            {
                int r = q[head++]; float b = want[r]; if (float.IsNaN(b)) { b = want[r] = regs[r].GetBaseDesiredPlantsCount(true); } int cells = size[r]; if (cells < 0) cells = size[r] = regs[r].CellCount; x.wanted += Mathf.Min(b * num, (float)cells); if (x.n == ids.Length) { Array.Resize(ref x.ids, x.n * 2); ids = x.ids; } ids[x.n++] = r;
                for (int k = linkFrom[r], e = linkFrom[r + 1]; k < e; k++)
                {
                    int o = linkTo[k]; if (done[o] == mark) continue; ref readonly CellRect s = ref box[o]; float dx = c.x < s.minX ? s.minX - c.x : c.x > s.maxX ? c.x - s.maxX : 0, dz = c.z < s.minZ ? s.minZ - c.z : c.z > s.maxZ ? c.z - s.maxZ : 0; if (!(dx * dx + dz * dz <= max)) continue; done[o] = mark; q[tail++] = o;
                }
            }
        }
        static int Total(Walk x) { if (x.total >= 0) return x.total; int n = 0; var ids = x.ids; var p = plants; for (int k = 0; k < x.n; k++) n += p[ids[k]]; return x.total = n; }

        internal static bool Saturated(IntVec3 c, float factor, float wholeMap)
        {
            asks++; if (wholeMap * ((float)GenRadial.NumCellsInRadius(20f) / (float)floor.Area) <= 4f || (one != null || !(dress ? floorMixed(map, spawner) : MapGenUtility.IsMixedBiome(map))) && !Biome(c).wildPlantsCareAboutLocalFertility) return (float)PlantsNow() >= wholeMap;
            var x = Around(c, factor, 20f); int n = Total(x); return !((float)n < x.wanted || float.IsNaN(x.wanted));
        }

        sealed class Lower { public float share; public LowerSet set; } sealed class LowerSet { public int no; public int[] times, count; } static readonly List<LowerSet> lowerSets = new List<LowerSet>();      // kinds that come before another one: how often each counts, and how many of them each region has
        static LowerSet SetOf(List<int> who) { var t = new int[nd]; foreach (int k in who) t[k]++; foreach (var x in lowerSets) if (x.times.AsSpan().SequenceEqual(t)) return x; var s = new LowerSet { no = lowerSets.Count, times = t, count = new int[nr] }; lowerSets.Add(s); Fill(s); return s; }
        static void Fill(LowerSet s) { Array.Clear(s.count); for (int k = 0; k < nd; k++) if (s.times[k] != 0) for (int r = 0; r < nr; r++) s.count[r] += have[(long)r * nd + k] * s.times[k]; }
        static readonly Dictionary<(BiomeDef, ThingDef), Lower> lowers = new Dictionary<(BiomeDef, ThingDef), Lower>();
        internal static bool Enough(IntVec3 c, float factor, float radius, ThingDef plant)
        {
            asks++; var biome = Biome(c);
            if (!lowers.TryGetValue((biome, plant), out var l)) { float num = 0f; var who = new List<int>(); var wild = biome.wildPlants; for (int i = 0; i < wild.Count; i++) if (wild[i].plant.plant.wildOrder < plant.plant.wildOrder) { num += spawner.GetCommonalityPctOfPlant(wild[i].plant); who.Add(local[wild[i].plant.index]); } lowers[(biome, plant)] = l = new Lower { share = num, set = SetOf(who) }; }
            var x = Around(c, factor, radius); float want = x.wanted * l.share; if (want < 4f) return true; int no = l.set.no; if (no >= x.low.Length) { int was = x.low.Length; Array.Resize(ref x.low, no + 4); Array.Fill(x.low, -1, was, x.low.Length - was); } int n = x.low[no]; if (n < 0) { n = 0; var ids = x.ids; var cnt = l.set.count; for (int k = 0; k < x.n; k++) n += cnt[ids[k]]; x.low[no] = n; }
            float p = (float)n / want; return !(p < 0.57f || float.IsNaN(p));
        }
        static bool EnoughAsked_(WildPlantSpawner s, IntVec3 c, float factor, float radius, ThingDef plant) { if (!Ready(s.map)) return s.EnoughLowerOrderPlantsNearby(c, factor, radius, plant); bool r = Enough(c, factor, radius, plant); if (Turn()) { Flush(); Say("lower order of " + plant.defName, c, Game.Lower(s, c, factor, radius, plant), r); } return r; }
        internal static void ClustersAsked(WildPlantSpawner s, IntVec3 c) { lazy = false; if (!Ready(s.map) || !Clusters(c)) { s.CalculateDistancesToNearbyClusters(c); return; } lazy = true; if (OldClumps) { var d = WildPlantSpawner.distanceSqToNearbyClusters; WildPlantSpawner.nearbyClusters.Clear(); WildPlantSpawner.nearbyClustersList.Clear(); d.Clear(); foreach (var p in clumpList) if (Nearest(null, p.def, out float f)) d.Add(p.def, f); lazy = false; return; } if (Turn()) { string mine = ""; foreach (var p in clumpList.OrderBy(x => x.def.defName, StringComparer.Ordinal)) if (Nearest(null, p.def, out float f)) mine += (mine == "" ? "" : ",") + p.def.defName + "=" + f; Game.Clumps(s, c); Say("clumps", c, Text(), mine); } }
        internal static float Proportion(IntVec3 c, float pct, float factor, float radius, ThingDef plant)
        {
            asks++; var x = Around(c, factor, radius); if (x.wanted * pct < 2f) return 1f; int n = Total(x), own = 0, d = local[plant.index]; for (int k = 0; k < x.n; k++) own += have[(long)x.ids[k] * nd + d];
            if ((float)n <= x.wanted * 0.5f) return 1f; return Mathf.Lerp(7f, 1f, (float)own / (float)n / pct);
        }

        // ---------------------------------------------------------------- where anything can grow, and which kinds
        static ulong[] open; static ushort[] ground; static Dictionary<(TerrainDef, int, bool), ushort> soils; static float[] soilFert; static int soilCount; public static long shut, tiles, kindAsks, kindGame, soilsSeen; public static double groundMs; public static bool NoGround;
        // everything a tile's bit and its sort of ground depend on, as the game asks it at the beginning of CheckSpawnWildPlantAt
        static void Ground()
        {
            open = null; ground = null; soils = null; soilCount = 0; kinds.Clear(); lastKinds = null; if (NoGround) return; MethodBase M(Type t, string n, params Type[] a) => AccessTools.Method(t, n, a.Length > 0 ? a : null); bool P(MethodBase m) => m == null || Optimizations.OthersPatch(m, ModCompat.For.Growing);
            if (P(M(typeof(GridsUtility), "GetPlant")) || P(M(typeof(GridsUtility), "GetCover")) || P(M(typeof(GridsUtility), "GetEdifice")) || P(M(typeof(PlantUtility), "SnowAllowsPlanting")) || P(M(typeof(PlantUtility), "SandAllowsPlanting")) || P(M(typeof(GridsUtility), "GetTerrain")) || P(M(typeof(GridsUtility), "IsPolluted")) || P(M(typeof(FertilityGrid), "FertilityAt")) || P(M(typeof(FertilityGrid), "CalculateFertilityAt")) || P(M(typeof(TerrainGrid), "TerrainAt", typeof(IntVec3))) || P(M(typeof(TerrainGrid), "TerrainAt", typeof(int)))) return;
            var sw = Stopwatch.StartNew(); int n = w * h; row = (w + 63) >> 6; var bits = new ulong[row * h]; var g = new ushort[n]; soils = new Dictionary<(TerrainDef, int, bool), ushort>(); soilFert = new float[65536]; var lists = grid.thingGrid; var cover = map.coverGrid?.innerArray; var edifice = map.edificeGrid.innerArray; var fert = map.fertilityGrid; bool any = spawner.HaveAnyPlantsWhichIgnoreFertility; var m0 = map; long no = 0; var gate = new object(); bool full = false;
            WorkScheduler.For(h, 8, (a, b) =>
            {
                long none = 0; TerrainDef lastT = null; int lastF = 0; bool lastP = false; ushort lastId = 0; for (int z = Math.Max(a, floor.minZ); z < b && z <= floor.maxZ; z++) for (int x = 0, i = z * w; x < w; x++, i++)
                {
                    if (edifice[i] != null || cover != null && cover[i] != null) { none++; continue; } var l = lists[i]; bool plant = false; for (int k = 0; k < l.Count; k++) if (l[k].def.category == ThingCategory.Plant) { plant = true; break; } if (plant) { none++; continue; }
                    var c = new IntVec3(x, 0, z); float f = fert.FertilityAt(c); if (!any && f <= 0f || !PlantUtility.SnowAllowsPlanting(c, m0) || !PlantUtility.SandAllowsPlanting(c, m0)) { none++; continue; }
                    bits[z * row + (x >> 6)] |= 1UL << (x & 63); var t = c.GetTerrain(m0); int fb = BitConverter.SingleToInt32Bits(f); bool p = c.IsPolluted(m0); if (lastId == 0 || !ReferenceEquals(t, lastT) || fb != lastF || p != lastP)
                        lock (gate) { lastT = t; lastF = fb; lastP = p; if (!soils.TryGetValue((t, fb, p), out lastId)) { if (soilCount >= 65000) { full = true; lastId = 0; } else { soils[(t, fb, p)] = lastId = (ushort)++soilCount; soilFert[lastId] = f; } } }
                    g[i] = lastId;
                }
                System.Threading.Interlocked.Add(ref no, none);
            });
            open = bits; if (!full && !P(M(typeof(PlantUtility), "CanEverPlantAt", typeof(ThingDef), typeof(IntVec3), typeof(Map), typeof(bool), typeof(bool))) && !AccessTools.GetDeclaredMethods(typeof(PlantUtility)).Any(x => x.Name == "CanEverPlantAt" && P(x)) && !P(M(typeof(ThingDef), "BlocksPlanting"))) ground = g; tiles += n; soilsSeen += soilCount; groundMs += sw.Elapsed.TotalMilliseconds;
        }
        // something else than a plant came or went, or the ground is a different one: the game is asked about this tile
        internal static void GroundChanged(Map m, IntVec3 c) { if (map == null || !ReferenceEquals(map, m) || (uint)c.x >= (uint)w || (uint)c.z >= (uint)h) return; if (open != null) open[c.z * row + (c.x >> 6)] |= 1UL << (c.x & 63); if (ground != null) ground[c.z * w + c.x] = 0; }
        static void TerrainNew(TerrainGrid __instance, IntVec3 __0) { if (map != null && ReferenceEquals(__instance, map.terrainGrid)) GroundChanged(map, __0); }

        // the plants a biome (or a cave) can have, in the game's order; for each sort of ground one bit for each of them
        sealed class Kinds { public BiomeDef biome; public bool cave; public ThingDef[] list; public bool[] odd, lowest; public float[] radius; public int words; public ulong[][] can = new ulong[64][]; }
        static readonly List<Kinds> kinds = new List<Kinds>(); static Kinds lastKinds;
        static Kinds KindsOf(WildPlantSpawner s, BiomeDef b, bool cave)
        {
            var k = lastKinds; if (k != null && k.cave == cave && ReferenceEquals(k.biome, b)) return k; foreach (var x in kinds) if (x.cave == cave && ReferenceEquals(x.biome, b)) return lastKinds = x;
            var l = new List<ThingDef>(); if (cave) l.AddRange(WildPlantSpawner.allCavePlants); else { l.AddRange(b.AllWildPlants); l.AddRange(s.MutatorWildPlants); l.RemoveAll(d => d.IsDeadPlant); } int n = l.Count;
            k = new Kinds { biome = b, cave = cave, list = l.ToArray(), odd = new bool[n], lowest = new bool[n], radius = new float[n], words = (n + 63) >> 6 };
            // (one that changes the ground, or stands in the way, also asks about things around the tile)
            for (int i = 0; i < n; i++) { var p = l[i].plant; k.odd[i] = p.terraformable || l[i].passability == Traversability.Impassable; k.lowest[i] = cave || Mathf.Approximately(p.wildOrder, b.LowestWildAndCavePlantOrder); k.radius[i] = p.GrowsInClusters ? Math.Max(7f, (float)p.wildClusterRadius * 1.5f) : 7f; }
            kinds.Add(k); return lastKinds = k;
        }
        static bool Grow(WildPlantSpawner s, IntVec3 c, List<ThingDef> to, bool cave, float factor)
        {
            int i = c.z * w + c.x, g = ground[i]; if (g == 0 || grid.thingGrid[i].Count != 0) return false; var k = KindsOf(s, cave ? null : Biome(c), cave); if (g >= k.can.Length) Array.Resize(ref k.can, Math.Max(g + 1, k.can.Length * 2));
            var can = k.can[g]; if (can == null) { can = new ulong[k.words]; for (int j = 0; j < k.list.Length; j++) if (k.odd[j] || PlantUtility.CanEverPlantAt(k.list[j], c, map, false, true)) can[j >> 6] |= 1UL << (j & 63); k.can[g] = can; }
            to.Clear(); for (int q = 0; q < can.Length; q++) for (ulong v = can[q]; v != 0; v &= v - 1)
            {
                int j = (q << 6) + BitOperations.TrailingZeroCount(v); var d = k.list[j]; if (k.odd[j] && !PlantUtility.CanEverPlantAt(d, c, map, false, true)) continue; if (k.lowest[j] || EnoughAsked(s, c, factor, k.radius[j], d)) to.Add(d);
            }
            return true;
        }
        static void GrowAsked_(WildPlantSpawner s, IntVec3 c, List<ThingDef> to, bool cave, float factor)
        {
            cave = ModCompat.Caves(s.map, c, cave); GrowAsked__(s, c, to, cave, factor); ModCompat.Grown(to);
        }
        static void GrowAsked__(WildPlantSpawner s, IntVec3 c, List<ThingDef> to, bool cave, float factor)
        {
            if (!Ready(s.map) || ground == null || !Grow(s, c, to, cave, factor)) { kindGame++; Copy.Grow(s, c, to, cave, factor); return; } kindAsks++; if (Turn()) { Flush(); var here = to.ToList(); Copy.Grow(s, c, to, cave, factor); Say("kinds", c, string.Join(",", to.Select(d => d.defName)), string.Join(",", here.Select(d => d.defName))); }
        }

        // ---------------------------------------------------------------- the clumps
        internal sealed class Clump { public ThingDef def; public ulong[] bits, coarse; public int count; }      // coarse: one bit for 8 x 8 tiles in which there was one
        static Clump[] clumps; static readonly List<Clump> clumpList = new List<Clump>(); static int row; public static long clumpsNone;
        static void Clumps()
        {
            row = (w + 63) >> 6; var lists = grid.thingGrid; for (int i = floor.minZ * w, e = (floor.maxZ + 1) * w; i < e; i++) { var l = lists[i]; for (int k = 0; k < l.Count; k++) if (l[k].def.plant != null && l[k].def.category == ThingCategory.Plant && l[k].def.plant.GrowsInClusters) Bit(l[k].def, i % w, i / w, true); }
        }
        static void Bit(ThingDef d, int x, int z, bool on)
        {
            int l = local[d.index]; var c = clumps[l]; if (c == null) { clumps[l] = c = new Clump { def = d, bits = new ulong[row * h], coarse = new ulong[(row + 7 >> 3) * (h + 7 >> 3)] }; clumpList.Add(c); } if (on) c.coarse[(z >> 3) * (row + 7 >> 3) + (x >> 9)] |= 1UL << (x >> 3 & 63); ref ulong q = ref c.bits[z * row + (x >> 6)]; ulong b = 1UL << (x & 63); if ((q & b) != 0 == on) { Stop("two of a kind on one tile"); return; } q ^= b; c.count += on ? 1 : -1;
        }
        static bool Clumping(Thing t) => t?.def != null && t.def.category == ThingCategory.Plant && t.def.plant != null && t.def.plant.GrowsInClusters;
        static void GridIn(ThingGrid __instance, Thing t) { if (map == null || !ReferenceEquals(__instance, grid)) return; seenGrid++; if (placing) { placed++; return; } if (t?.def != null && t.def.category != ThingCategory.Plant) foreach (var c in t.OccupiedRect()) GroundChanged(map, c); if (!Clumping(t)) return; placed++; foreach (var c in t.OccupiedRect()) { if (map == null) return; if ((uint)c.x < (uint)w && (uint)c.z < (uint)h) Bit(t.def, c.x, c.z, true); } }
        static void GridOut(ThingGrid __instance, Thing t, bool doEvenIfDespawned) { if (map == null || !ReferenceEquals(__instance, grid)) return; if (t?.def != null && (t.Spawned || doEvenIfDespawned)) foreach (var c in t.OccupiedRect()) GroundChanged(map, c); if (!Clumping(t) || !t.Spawned && !doEvenIfDespawned) return; foreach (var c in t.OccupiedRect()) { if (map == null) return; if ((uint)c.x < (uint)w && (uint)c.z < (uint)h) Bit(t.def, c.x, c.z, false); } }

        // rings: for every distance that occurs the tiles up to that distance, as rows of bits: 64 tiles wide, and when the clumps are larger (a swamp's reach 34 tiles to each side) the other 64 of every row in a second half of the list
        internal sealed class Rings { public int m, n; public float[] far; public int[] reach; public ulong[] rows; }
        static readonly Dictionary<int, Rings> rings = new Dictionary<int, Rings>(); static Rings lastRings; static int lastNum = -1;
        static Rings RingsFor(int num)
        {
            if (num == lastNum) return lastRings; if (!rings.TryGetValue(num, out var x))
            {
                x = new Rings(); var by = new SortedDictionary<int, List<IntVec3>>(); for (int i = 0; i < num; i++) { var o = GenRadial.RadialPattern[i]; x.m = Math.Max(x.m, Math.Max(Math.Abs(o.x), Math.Abs(o.z))); int d = o.x * o.x + o.z * o.z; if (!by.TryGetValue(d, out var l)) by[d] = l = new List<IntVec3>(); l.Add(o); }
                x.n = by.Count; int side = 2 * x.m + 1; x.far = new float[x.n]; x.reach = new int[x.n]; int half = x.n * side; x.rows = new ulong[x.m > 63 ? 0 : x.m > 31 ? half * 2 : half]; if (x.m <= 63) { int k = 0; foreach (var kv in by) { x.far[k] = kv.Key; if (k > 0) { Array.Copy(x.rows, (k - 1) * side, x.rows, k * side, side); if (x.m > 31) Array.Copy(x.rows, half + (k - 1) * side, x.rows, half + k * side, side); x.reach[k] = x.reach[k - 1]; } foreach (var o in kv.Value) { x.rows[(o.x + x.m > 63 ? half : 0) + k * side + o.z + x.m] |= 1UL << (o.x + x.m & 63); x.reach[k] = Math.Max(x.reach[k], Math.Abs(o.z)); } k++; } }
                rings[num] = x;
            }
            lastNum = num; lastRings = x; return x;
        }
        // The game works this out for every kind of plant around the tile and then looks up only those that can grow there and aren't common enough yet: here it is
        // worked out when it is looked up.
        static IntVec3 askedAt; static Rings askedRings; static bool lazy;
        internal static bool Clusters(IntVec3 c)
        {
            float radius = Biome(c).MaxWildAndCavePlantsClusterRadius * 2; var g = RingsFor(GenRadial.NumCellsInRadius(radius)); if (g.m > 63) return false; askedAt = c; askedRings = g; return true;
        }
        static bool Nearest_(Dictionary<ThingDef, float> known, ThingDef d, out float far2)
        {
            if (!lazy || map == null) return known.TryGetValue(d, out far2); clumpAsks++; int l = (uint)d.index < (uint)local.Length ? local[d.index] : -1; var p = l >= 0 ? clumps[l] : null; far2 = 0f; return p != null && p.count != 0 && Middle(p, askedAt, askedRings, out far2);
        }
        // how far away is the middle one of those of its kind around here (none: false)
        [SkipLocalsInit]
        static bool Middle(Clump p, IntVec3 c, Rings g, out float far2)
        {
            far2 = 0f; int m = g.m, side = 2 * m + 1, z0 = Math.Max(0, c.z - m), z1 = Math.Min(h - 1, c.z + m), x0 = c.x - m, word = x0 >> 6, shift = x0 & 63, last = g.n - 1, wide = row + 7 >> 3; bool some = false;
            for (int bz = z0 >> 3, bf = Math.Max(0, x0) >> 3, be = Math.Min(w - 1, c.x + m) >> 3; bz <= z1 >> 3 && !some; bz++) for (int bx = bf; bx <= be; bx++) if ((p.coarse[bz * wide + (bx >> 6)] >> (bx & 63) & 1) != 0) { some = true; break; } if (!some) return false;
            if (m > 31) { int f = MiddleWide(p, c.x, c.z, g, z0, z1, -1, last + 1); if (f < 0) return false; far2 = g.far[f]; return true; }
            ulong* win = stackalloc ulong[64]; int n = 0; fixed (ulong* all = g.rows, bits = p.bits)
            {
                ulong* full = all + last * side + m - c.z; for (int z = z0; z <= z1; z++) { ulong* r = bits + z * row; ulong v = word < 0 ? r[0] << (64 - shift) : shift == 0 ? r[word] : (r[word] >> shift) | (word + 1 < row ? r[word + 1] << (64 - shift) : 0); v &= full[z]; win[z - c.z + m] = v; n += BitOperations.PopCount(v); }
                if (n == 0) return false; int k = n / 2 + 1, lo = 0, hi = last;       // the k-th nearest: the first ring that holds at least k of them
                while (lo < hi) { int mid = (lo + hi) >> 1, s = 0, e = g.reach[mid]; ulong* rows = all + mid * side; for (int z = Math.Max(z0 - c.z, -e) + m, f = Math.Min(z1 - c.z, e) + m; z <= f; z++) s += BitOperations.PopCount(win[z] & rows[z]); if (s >= k) hi = mid; else lo = mid + 1; }
                far2 = g.far[lo]; return true;
            }
        }

        // the same for clumps of more than 15 tiles, two numbers for each row. The ring of the middle one; nothing around: -1. Rings up to `same0` count as one, and so do those from `same1` on
        [SkipLocalsInit]
        static int MiddleWide(Clump p, int cx, int cz, Rings g, int z0, int z1, int same0, int same1)
        {
            int m = g.m, side = 2 * m + 1, x0 = cx - m, last = g.n - 1, half = g.n * side, n = 0; ulong* win = stackalloc ulong[256]; fixed (ulong* all = g.rows, bits = p.bits)
            {
                ulong* full = all + last * side + m - cz; for (int z = z0; z <= z1; z++) { ulong* r = bits + z * row; ulong a = Line(r, x0) & full[z], b = Line(r, x0 + 64) & full[half + z]; int i = z - cz + m; win[i] = a; win[128 + i] = b; n += BitOperations.PopCount(a) + BitOperations.PopCount(b); }
                if (n == 0) return -1; int k = n / 2 + 1, from = z0 - cz, to = z1 - cz, lo = 0, hi = last;
                if (same0 >= 0) { if (WithinWide(win, all, half, g, same0, m, side, from, to) >= k) return 0; if (same1 <= same0 || WithinWide(win, all, half, g, same1 - 1, m, side, from, to) < k) return last; lo = same0 + 1; hi = same1 - 1; }
                while (lo < hi) { int mid = (lo + hi) >> 1; if (WithinWide(win, all, half, g, mid, m, side, from, to) >= k) hi = mid; else lo = mid + 1; } return lo;
            }
        }
        static int WithinWide(ulong* win, ulong* all, int half, Rings g, int ring, int m, int side, int from, int to) { int s = 0, e = g.reach[ring]; ulong* rows = all + ring * side; for (int z = Math.Max(from, -e) + m, f = Math.Min(to, e) + m; z <= f; z++) s += BitOperations.PopCount(win[z] & rows[z]) + BitOperations.PopCount(win[128 + z] & rows[half + z]); return s; }
        // 64 tiles of a row from x on, also where they begin or end outside the map
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static ulong Line(ulong* r, int x) { int q = x >> 6, s = x & 63; ulong v = (uint)q < (uint)row ? r[q] >> s : 0; if (s != 0 && (uint)(q + 1) < (uint)row) v |= r[q + 1] << 64 - s; return v; }

        // ---------------------------------------------------------------- where the game asks
        // now and then the game is asked as well (the benchmark: one question in `Compare`). Its lists are brought up to date first
        public static int Compare; public static long compared, differ; public static string Differ = ""; static int turn;
        static bool Turn() => Compare > 0 && ++turn % Compare == 0;
        static void Say(string what, IntVec3 c, object game, object here) { compared++; if (Equals(game, here)) return; if (differ++ < 5) Differ += $" {what} at {c}: game {game}, here {here};"; }
        static class Game
        {
            static bool made; static void Make() { if (made) return; made = true; foreach (var (g, h) in new[] { ("SaturatedAt", "Full0"), ("EnoughLowerOrderPlantsNearby", "Lower0"), ("LocalPlantProportionsWeightFactor", "Share0"), ("CalculateDistancesToNearbyClusters", "Clumps0") }) Harmony.ReversePatch(AccessTools.Method(typeof(WildPlantSpawner), g), new HarmonyMethod(typeof(Game), h)); }
            [MethodImpl(MethodImplOptions.NoInlining)] static bool Full0(WildPlantSpawner s, IntVec3 c, float factor, bool cave, float whole) => throw new NotImplementedException(); [MethodImpl(MethodImplOptions.NoInlining)] static bool Lower0(WildPlantSpawner s, IntVec3 c, float factor, float radius, ThingDef d) => throw new NotImplementedException();
            [MethodImpl(MethodImplOptions.NoInlining)] static float Share0(WildPlantSpawner s, IntVec3 c, float pct, float factor, float radius, ThingDef d) => throw new NotImplementedException(); [MethodImpl(MethodImplOptions.NoInlining)] static void Clumps0(WildPlantSpawner s, IntVec3 c) => throw new NotImplementedException();
            public static bool Full(WildPlantSpawner s, IntVec3 c, float factor, bool cave, float whole) { Make(); return Full0(s, c, factor, cave, whole); } public static bool Lower(WildPlantSpawner s, IntVec3 c, float factor, float radius, ThingDef d) { Make(); return Lower0(s, c, factor, radius, d); }
            public static float Share(WildPlantSpawner s, IntVec3 c, float pct, float factor, float radius, ThingDef d) { Make(); return Share0(s, c, pct, factor, radius, d); } public static void Clumps(WildPlantSpawner s, IntVec3 c) { Make(); Clumps0(s, c); }
        }
        static string Text() { var l = new List<string>(); foreach (var kv in WildPlantSpawner.distanceSqToNearbyClusters) l.Add(kv.Key.defName + "=" + kv.Value); l.Sort((a, b) => string.CompareOrdinal(a.Substring(0, a.IndexOf('=')), b.Substring(0, b.IndexOf('=')))); return string.Join(",", l); }
        // the benchmark: how long each kind of question takes
        public static bool Timed; static readonly long[] took = new long[6], times = new long[6]; static long T0() => Timed ? Stopwatch.GetTimestamp() : 0; static void T(int k, long t0) { if (t0 != 0) { took[k] += Stopwatch.GetTimestamp() - t0; times[k]++; } }
        static string Times() { if (!Timed) return ""; string N(int k, string n) => $"{n} {took[k] * 1e3 / Stopwatch.Frequency / Math.Max(1, maps):0} ms ({times[k] / Math.Max(1, maps):N0} times)"; return "; of it, for one map: " + string.Join(", ", N(0, "how crowded"), N(1, "what can grow here"), N(2, "lower kinds nearby (within it)"), N(3, "share of a kind"), N(4, "clumps"), N(5, "choosing, making and placing (all of the above but the first two and more)")); }
        internal static bool Full(WildPlantSpawner s, IntVec3 c, float factor, bool cave, float whole) { long t0 = T0(); bool r = Full_(s, c, factor, cave, whole); T(0, t0); return r; }
        internal static bool EnoughAsked(WildPlantSpawner s, IntVec3 c, float factor, float radius, ThingDef plant) { long t0 = T0(); bool r = EnoughAsked_(s, c, factor, radius, plant); T(2, t0); return r; }
        internal static float Share(WildPlantSpawner s, IntVec3 c, float pct, float factor, float radius, ThingDef d) { long t0 = T0(); float r = Share_(s, c, pct, factor, radius, d); T(3, t0); return r; }
        internal static void GrowAsked(WildPlantSpawner s, IntVec3 c, List<ThingDef> to, bool cave, float factor) { long t0 = T0(); GrowAsked_(s, c, to, cave, factor); T(1, t0); }
        internal static bool Nearest(Dictionary<ThingDef, float> known, ThingDef d, out float far2) { long t0 = T0(); bool r = Nearest_(known, d, out far2); T(4, t0); return r; }
        static bool Full_(WildPlantSpawner s, IntVec3 c, float factor, bool cave, float whole) { if (!Ready(s.map)) return s.SaturatedAt(c, factor, cave, whole); bool r = Saturated(c, factor, whole); if (Turn()) { Flush(); Say("full", c, Game.Full(s, c, factor, cave, whole), r); } return r; }
        static float Share_(WildPlantSpawner s, IntVec3 c, float pct, float factor, float radius, ThingDef d) { if (!Ready(s.map)) return s.LocalPlantProportionsWeightFactor(c, pct, factor, radius, d); float r = Proportion(c, pct, factor, radius, d); if (Turn()) { Flush(); Say("share", c, Game.Share(s, c, pct, factor, radius, d), r); } return r; }

        public static string Report() => Before() + WaveReport() + Dressed();
        static string Before() => maps == 0 ? "plants the quick way: not used" + (why == "" ? "" : " (" + why + ")") : $"plants the quick way: {maps} maps, made ready in {beginMs / maps:0} ms each ({groundMs / maps:0} for the ground); passed by at a glance {shut:N0} of {tiles:N0} tiles; kinds from {soilsSeen / maps} sorts of ground {kindAsks:N0} times, the game's way {kindGame:N0}; {asks:N0} questions with {walks:N0} walks over the regions ({walksOld:N0} the long way), {clumpAsks:N0} about clumps ({clumpsNone:N0} kinds with none near); {listed:N0} entries for the lists of the regions, put in at the end in {listMs / maps:0} ms; counted anew {recounts:N0}{(listChecks > 0 ? $"; regions compared {listChecks:N0}, wrong {listWrong}" : "")}{(compared > 0 ? $"; asked the game too {compared:N0}, different {differ}{Differ}" : "")}{(why == "" ? "" : "; stopped once: " + why)}{(maps == 0 ? "" : $"; the whole step {stepMs / maps:0} ms")}{Times()}"; public static void Zero() { waves = wavePlants = bulk = single = downChecked = downWrong = 0; waveMs = wavePrepMs = wavePutMs = 0; asks = walks = walksOld = clumpAsks = clumpsNone = placed = listed = recounts = maps = shut = tiles = kindAsks = kindGame = soilsSeen = 0; beginMs = listMs = groundMs = stepMs = 0; Array.Clear(took); Array.Clear(times); compared = differ = listChecks = listWrong = 0; Differ = ""; }
    }
}
