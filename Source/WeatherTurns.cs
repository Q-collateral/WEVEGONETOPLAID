using System;
using System.Collections.Generic;
using System.Numerics;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // The same tiles in the order in which they come up. On a 7000 x 7000 map 29,400 tiles have their turn in every tick, twice, all over the map: 11 ms, nearly all of it waiting for memory, to find out that nothing can happen there. The order of the tiles is worked out by a formula that also
    // works backwards (TileOrder), so the marks can lie in that order: one bit for each turn, and the 29,400 of a tick are 460 numbers side by side. Only tiles with a bit are looked at.
    //  - Melting, rain, rot: a tile keeps its bit until it was looked at and found plain (nothing here can do anything by itself, no snow or sand). It gets it back when something comes or goes, the ground changes, or snow falls. While snow or sand falls, while something like toxic fallout
    //    goes on, or while a room is hot enough to set things on fire, all tiles are looked at as before. Tiles with gas are looked at as well.
    //  - Water and ice: a tile matters where ice is near, and in the cold where water could freeze. For all others the game only throws a die, about whether ice nobody has should melt; that die isn't thrown any more.
    public static partial class WeatherTiles
    {
        public static bool NoTurns; public static long turns, looksSaved, turnLooks, iceLooks; const int RoomsEvery = 10, IceEvery = 60000;
        static string TurnReport() => turns == 0 ? "" : $"in turn order {turns:N0} times: {turnLooks / (double)turns:N0} tiles looked at for the weather and {iceLooks / (double)turns:N0} for ice each time, {looksSaved / (double)turns:N0} passed by; ";
        static bool TurnsOn(Map m, State s)
        {
            if (NoTurns || !MapWork.Has(MapWork.Turns) || !MapWork.Has(MapWork.Outside) || !TileOrder.On || !TileOrder.Fits(m)) { s.look = s.ice = s.wet = null; s.order = null; return false; }
            var o = TileOrder.Of(m.cellsInRandomOrder); if (ReferenceEquals(o, s.order) && s.look != null) return true; int n = (s.cells >> 6) + 1; s.order = o; s.look = new ulong[n]; s.ice = new ulong[n]; s.wet = new ulong[n]; Array.Fill(s.look, ~0UL); s.fill = true; return true;
        }
        static void Again(State s, int x, int z) { var l = s.look; if (l == null) return; int p = s.order.Number(x, z); l[p >> 6] |= 1UL << (p & 63); }
        // new ground: this tile and those around may have ice near now
        static void GroundAgain(Map m, IntVec3 c)
        {
            var s = Known(m); if (s?.ice == null) return; if (!s.anyIce && m.terrainGrid.TerrainAt(c) == TerrainDefOf.ThinIce) s.anyIce = true; int reach = s.anyIce ? 3 : 0, h = s.cells / s.width;
            for (int z = Math.Max(0, c.z - reach); z <= c.z + reach && z < h; z++) for (int x = Math.Max(0, c.x - reach); x <= c.x + reach && x < s.width; x++) { int p = s.order.Number(x, z); s.ice[p >> 6] |= 1UL << (p & 63); }
        }
        static void Rooms(Map m, State s)
        {
            int t = GenTicks.TicksGame; if (t - s.roomsAt < RoomsEvery && t >= s.roomsAt) return; s.roomsAt = t; bool hot = false, cold = m.mapTemperature.OutdoorTemp < -6f; float most = SteadyEnvironmentEffects.AutoIgnitionTemperatureRange.min - 20f; var l = m.regionGrid.AllRooms; for (int i = 0; i < l.Count; i++) { var r = l[i]; if (r.UsesOutdoorTemperature) continue; float d = r.Temperature; if (d > most) hot = true; if (d < -6f) cold = true; } s.hot = hot; s.cold = cold;
        }
        static bool AnyIce(Map m, State s)
        {
            int t = GenTicks.TicksGame; if (t - s.iceAt < IceEvery && t >= s.iceAt) return s.anyIce; s.iceAt = t; var g = m.terrainGrid; int n = s.cells; bool some = false; var ice = TerrainDefOf.ThinIce; if (ice != null) WorkScheduler.For((n >> 16) + 1, 1, (a, b) => { for (int k = a; k < b && !some; k++) for (int i = k << 16, e = Math.Min(n, k + 1 << 16); i < e; i++) if (ReferenceEquals(g.TerrainAt(i), ice)) { some = true; break; } });
            if (some && !s.anyIce) s.fill = true; s.anyIce = some; return some;
        }
        static int Wrapped(int from, int n, int area) { if (from >= area) from = 0; from += n; while (from > area) from -= area; return from; }

        // melting, rain, rot
        static int SteadyTurns(int n, SteadyEnvironmentEffects e)
        {
            var m = e.map; if (tick != GenTicks.TicksGame || !ReferenceEquals(now, m)) NewTick(m); if (!usable || n <= 0) return n; var s = last; if (!TurnsOn(m, s)) return n; conditions = Effects(m.gameConditionManager); if (conditions || e.snowRate > 0.001f || ModsConfig.OdysseyActive && e.sandRate > 0.001f) return n; Rooms(m, s); if (s.hot) return n;
            ulong[] gases = null; if (gas) { gases = GasFast.InTurns(m.gasGrid, s.order); if (gases == null) return n; }
            storm = false; room = null; steadyFirst = tick; steady += n; turns++; int from = e.cycleIndex, left = n, area = s.cells, had = 0; while (left > 0) { if (from >= area) from = 0; int part = Math.Min(left, area - from); had += SteadyPart(e, m, s, gases, from, from + part); from += part; left -= part; }
            e.cycleIndex = from; turnLooks += had; steadyCalm += n - had; looksSaved += n - had; if (Check) CheckOne(e, m, s, from, n); return 0;
        }
        static int SteadyPart(SteadyEnvironmentEffects e, Map m, State s, ulong[] gases, int from, int to)
        {
            int had = 0, end = to - 1 >> 6; for (int k = TileBits.Next(s.look, gases, from >> 6, end); k <= end; k = TileBits.Next(s.look, gases, k + 1, end))
            {
                ulong v = s.look[k]; if (gases != null) v |= gases[k]; if (v == 0) continue; if (k == from >> 6) v &= ~0UL << (from & 63); if (k == to - 1 >> 6 && (to & 63) != 0) v &= (1UL << (to & 63)) - 1;
                for (; v != 0; v &= v - 1)
                {
                    int b = BitOperations.TrailingZeroCount(v), t = s.order.One((k << 6) + b), x = t & 0xffff, z = t >>> 16, i = z * s.width + x; had++;
                    if (!m.regionDirtyer.AnyDirty && Calm(s, m, i) && NoSnow(s, m, i)) { s.look[k] &= ~(1UL << b); if (gases == null || m.gasGrid.gasDensity[i] == 0) continue; }
                    e.DoCellSteadyEffects(new IntVec3(x, 0, z)); room = null;
                }
            }
            return had;
        }
        // Which tiles have ice near, and which could freeze? For the whole map at once, row by row, where 64 tiles are one number: a tile has ice near if one of the seven rows around it has a bit among the seven columns around it.
        // Until 26 December every tile was asked when its turn came: 49 tiles of ground for each of 29,400 tiles a tick, all over the map, 25 ms a tick for the first 1,667 ticks on an ice sheet of 7000 x 7000.
        static void FillIce(Map m, State s)
        {
            s.fill = false; Array.Clear(s.ice); Array.Clear(s.wet); var g = m.terrainGrid; var ice = TerrainDefOf.ThinIce; int w = s.width, h = s.cells / w, row = w + 63 >> 6; var o = s.order; var at = s.anyIce && ice != null ? new ulong[row * h] : null; var wet = s.wet; var near = s.ice; fills++;
            WorkScheduler.For(h, 16, (a, b) =>
            {
                for (int z = a; z < b; z++) for (int x = 0, i = z * w; x < w; )
                {
                    // the same ground as far as it goes, then once for all of it: does it freeze, is it thin ice?
                    var t = g.TerrainAt(i + x); int e = TileBits.SameGround(g, i + x, i + w, t) - i; bool freezes = t != null && t.canFreeze, thin = at != null && t != null && ReferenceEquals(t, ice);
                    if (thin) TileBits.Fill(at, z * row, x, e); if (freezes) for (int q = x; q < e; q++) { int p = o.Number(q, z); System.Threading.Interlocked.Or(ref wet[p >> 6], 1UL << (p & 63)); } x = e;
                }
            });
            if (at == null) return; WorkScheduler.For(h, 16, (a, b) =>
            {
                var line = new ulong[row]; for (int z = a; z < b; z++) { if (!TileBits.Around(at, row, h, z, line)) continue; if ((w & 63) != 0) line[row - 1] &= (1UL << (w & 63)) - 1; for (int k = 0; k < row; k++) for (ulong v = line[k]; v != 0; v &= v - 1) { int p = o.Number((k << 6) + BitOperations.TrailingZeroCount(v), z); System.Threading.Interlocked.Or(ref near[p >> 6], 1UL << (p & 63)); } }
            });
        }
        public static long fills;
        // now and then a tile that was passed by gets the game's treatment: nothing may be different after it
        static void CheckOne(SteadyEnvironmentEffects e, Map m, State s, int to, int n) { int p = to - 1 - GenTicks.TicksGame * 7919 % n; if (p < 0) p += s.cells; if ((s.look[p >> 6] >> (p & 63) & 1) != 0) return; int t = s.order.One(p); if (m.gasGrid != null && m.gasGrid.gasDensity[(t >>> 16) * s.width + (t & 0xffff)] != 0) return; Compare(e, new IntVec3(t & 0xffff, 0, t >>> 16)); }

        // water and ice
        static int FrostTurns(int n, TempTerrainManager e)
        {
            var m = e.map; if (tick != GenTicks.TicksGame || !ReferenceEquals(now, m)) NewTick(m); if (!usable || !ModsConfig.OdysseyActive || n <= 0) return n; var s = last; if (!TurnsOn(m, s)) return n; Rooms(m, s); AnyIce(m, s); if (s.fill) FillIce(m, s); frostFirst = tick; room = null; frost += n;
            int from = e.cycleIndex, left = n, area = s.cells, had = 0; while (left > 0) { if (from >= area) from = 0; int part = Math.Min(left, area - from); had += FrostPart(e, m, s, from, from + part); from += part; left -= part; } e.cycleIndex = from; iceLooks += had; frostQuick += n - had; frost -= had; looksSaved += n - had; return 0;
        }
        static int FrostPart(TempTerrainManager e, Map m, State s, int from, int to)
        {
            int had = 0, end = to - 1 >> 6; var cold = s.cold ? s.wet : null; for (int k = TileBits.Next(s.ice, cold, from >> 6, end); k <= end; k = TileBits.Next(s.ice, cold, k + 1, end))
            {
                ulong v = s.ice[k]; if (s.cold) v |= s.wet[k]; if (v == 0) continue; if (k == from >> 6) v &= ~0UL << (from & 63); if (k == to - 1 >> 6 && (to & 63) != 0) v &= (1UL << (to & 63)) - 1;
                for (; v != 0; v &= v - 1)
                {
                    int b = BitOperations.TrailingZeroCount(v), t = s.order.One((k << 6) + b), x = t & 0xffff, z = t >>> 16, i = z * s.width + x; ulong bit = 1UL << b; had++; bool near = false;
                    if ((s.ice[k] & bit) != 0) { var g = m.terrainGrid.TerrainAt(i); if (g != null && g.canFreeze) s.wet[k] |= bit; else s.wet[k] &= ~bit; near = s.anyIce && IceNear(m, s, x, z); if (!near) s.ice[k] &= ~bit; }
                    if (near || s.cold && (s.wet[k] & bit) != 0) Frost(e, new IntVec3(x, 0, z));
                }
            }
            return had;
        }
        static bool IceNear(Map m, State s, int cx, int cz) { var g = m.terrainGrid; var ice = TerrainDefOf.ThinIce; int h = s.cells / s.width; for (int z = Math.Max(0, cz - 3); z <= cz + 3 && z < h; z++) for (int x = Math.Max(0, cx - 3); x <= cx + 3 && x < s.width; x++) if (ReferenceEquals(g.TerrainAt(z * s.width + x), ice)) return true; return false; }
    }

    // Before a wild plant grows, the game looks how far away the plants are that like to stand in groups: it reads what lies on each of about 800 tiles around the place, whatever that is. That was
    // more than half of the time of growing. The map's regions (pieces of up to 12 x 12 tiles) keep a list of their plants by kind; only the kinds that could grow here now are asked for in the regions around.
    // The middle one of the squared distances of each kind is the same as the game's. While a map is made, PlantsFast and PlantClusterGrid do this.
    [HarmonyPatch(typeof(WildPlantSpawner), "CalculateDistancesToNearbyClusters")]
    public static class ClustersNear
    {
        public static bool Off; public static long asks, own; public static void Zero() => asks = own = 0;
        static readonly List<Region> near = new List<Region>(64); static readonly Dictionary<ThingDef, bool> single = new Dictionary<ThingDef, bool>(); static float[] far = new float[256];
        static bool Prepare() => PlaidMod.Settings.speedPlantClusters;
        [HarmonyPriority(-90)]
        static bool Prefix(WildPlantSpawner __instance, IntVec3 c, bool __runOriginal)
        {
            if (!__runOriginal || Off || !MapWork.Has(MapWork.Wild)) return true; var s = __instance; var m = s.map; if (Current.ProgramState != ProgramState.Playing || MapGenerator.mapBeingGenerated != null || !UnityData.IsInMainThread) return true;
            if (!PlantsFast.FloorTick(m, s, out var on) && PlantsFast.SlotOf(m) > 0 || m.regionAndRoomUpdater.AnythingToRebuild || !m.regionAndRoomUpdater.Enabled) { own++; return true; }
            float r = MapGenUtility.BiomeAt(m, c).MaxWildAndCavePlantsClusterRadius * 2; if (r >= GenRadial.MaxRadialPatternRadius) { own++; return true; }
            foreach (var d in WildPlantSpawner.tmpPossiblePlants) if (d.plant.GrowsInClusters) { if (!single.TryGetValue(d, out bool ok)) single[d] = ok = d.size.x == 1 && d.size.z == 1 && d.passability != Traversability.Impassable; if (!ok) { own++; return true; } }
            var to = WildPlantSpawner.distanceSqToNearbyClusters; to.Clear(); int reach = Mathf.FloorToInt(r), w = m.Size.x, x0 = Math.Max(on.minX, c.x - reach), x1 = Math.Min(on.maxX, c.x + reach), z0 = Math.Max(on.minZ, c.z - reach), z1 = Math.Min(on.maxZ, c.z + reach); var grid = m.regionGrid.regionGrid; var stone = m.edificeGrid.innerArray; near.Clear();   // (no region and no building: deep water, where a plant would be in no list)
            for (int z = z0; z <= z1; z++) { Region last = null; for (int i = z * w + x0, e = z * w + x1; i <= e; i++) { var g = grid[i]; if (g == null) { if (stone[i] == null) { near.Clear(); own++; return true; } continue; } if (ReferenceEquals(g, last)) continue; last = g; if (g.valid && !Has(g)) near.Add(g); } }
            asks++; foreach (var d in WildPlantSpawner.tmpPossiblePlants)
            {
                if (!d.plant.GrowsInClusters || to.ContainsKey(d)) continue; int n = 0;
                for (int k = 0; k < near.Count; k++)   /* (what lies at the edge of a region is in its neighbor's list too) */ { var l = near[k].ListerThings.ThingsOfDef(d); for (int i = 0; i < l.Count; i++) { var p = l[i].Position; int dx = p.x - c.x, dz = p.z - c.z, q = dx * dx + dz * dz; if (p.z < z0 || p.z > z1 || p.x < x0 || p.x > x1 || GenMath.Sqrt(q) > r || !ReferenceEquals(grid[p.z * w + p.x], near[k])) continue; if (n == far.Length) Array.Resize(ref far, n * 2); far[n++] = q; } }
                if (n > 0) { Array.Sort(far, 0, n); to.Add(d, far[n / 2]); }
            }
            near.Clear(); return false;
        }
        static bool Has(Region g) { for (int i = near.Count - 1; i >= 0; i--) if (ReferenceEquals(near[i], g)) return true; return false; }
        public static string Report() => asks == 0 ? "" : $"plants in groups close by asked of the regions {asks:N0} times{(own > 0 ? $", the game's way {own:N0} times" : "")}";
    }

    // Wild plants growing back. In every tick the game picks one of every 10,000 tiles (4,900 on a 7000 x 7000 map), adds up how many plants it wants (a sum over the whole map that is ready after 10,000 ticks), and throws dice twice about whether something grows there now. That was 2.9 ms a tick, most of
    // it waiting for memory: the tiles lie all over the map.
    //  - The sum is the same in any order once all tiles were counted, so it is made row by row: the next tile lies beside the last one, and is mostly like it.
    //  - Of 200 tiles about one gets through both dice. How many are passed by until the next one does is itself one throw of a die (as with any dice that are thrown until a six comes); so there is one throw for each plant that may grow, not two for each tile. What grows where is as likely as in the game.
    [HarmonyPatch(typeof(WildPlantSpawner), "WildPlantSpawnerTickInternal")]
    public static class WildGrowth
    {
        public static bool Off; public static long ticks, tiles, tries, alike; public static string why = ""; public static void Zero() { ticks = tiles = tries = alike = 0; ClustersNear.Zero(); } static int looked = -1, first; static bool others; static WildPlantSpawner floorOf;
        static bool Others() { int t = GenTicks.TicksGame / 5000; if (looked != t) { looked = t; others = false; foreach (var n in new[] { "GetDesiredPlantsCountAt", "GetBaseDesiredPlantsCountAt", "GoodRoofForCavePlant", "CanRegrowAt" }) foreach (var x in AccessTools.GetDeclaredMethods(typeof(WildPlantSpawner))) if (x.Name == n) others |= Optimizations.OthersPatch(x); others |= Optimizations.OthersPatch(AccessTools.Method(typeof(FertilityGrid), "FertilityAt")) || Optimizations.OthersPatch(AccessTools.Method(typeof(Rand), nameof(Rand.MTBEventOccurs))); } return others; }
        static bool Prefix(WildPlantSpawner __instance)
        {
            var s = __instance; var m = s.map; if (Off || !MapWork.Has(MapWork.Wild) || !MapWork.Has(MapWork.Weather) || Others()) return true;
            // As above, So below II: every floor has its own plants and takes its turn in every tick; the floor is the whole map then, and that mod says in which order its tiles come
            bool floors = PlantsFast.FloorTick(m, s, out var on); if (!floors && (PlantsFast.SlotOf(m) > 0 || !TileOrder.On || !TileOrder.Fits(m))) return true; first = on.minZ * m.Size.x; floorOf = floors ? s : null;
            int area = floors ? on.Area : m.Area, n = Mathf.CeilToInt(area * 0.0001f), check = Mathf.CeilToInt(10000f); float factor = s.CurrentPlantDensityFactor; s.CacheWholeMapNumDesiredPlants(); float plain = s.CachedChanceFromDensity; ticks++; tiles += n; bool mixed = MapGenUtility.IsMixedBiome(m); var one = mixed ? null : MapGenUtility.BiomeAt(m, floors ? on.CenterCell : m.Center); var curve = s.OverrideDensityForFertilityCurve;
            // the most likely a tile can be: only so often a tile is really looked at, and then it still has to get through by its own chance
            float days = 130f; if (one != null) days = Math.Min(days, one.wildPlantRegrowDays); else foreach (var b in DefDatabase<BiomeDef>.AllDefsListForReading) days = Math.Min(days, b.wildPlantRegrowDays); float top = Math.Max(0f, plain); foreach (var p in curve) top = Math.Max(top, p.y); top = Math.Min(1f, top); if (float.IsNaN(top)) return true; double most = days <= 0f ? 1.0 : Math.Min(1.0, top * (check / (double)(days * 60000f)));
            int from = s.cycleIndex, left = n; while (left > 0)
            {
                if (from >= area) { s.calculatedWholeMapNumDesiredPlants = s.calculatedWholeMapNumDesiredPlantsTmp; s.calculatedWholeMapNumDesiredPlantsTmp = 0f; s.calculatedWholeMapNumNonZeroFertilityCells = s.calculatedWholeMapNumNonZeroFertilityCellsTmp; s.calculatedWholeMapNumNonZeroFertilityCellsTmp = 0; from = 0; }
                int part = Math.Min(left, area - from); Sum(s, m, from, from + part, factor, mixed); if (most > 0.0) Grow(s, m, from, from + part, factor, plain, curve, one, most, check); from += part; left -= part; s.cycleIndex = from;
            }
            return false;
        }
        static void Sum(WildPlantSpawner s, Map m, int from, int to, float factor, bool mixed)
        {
            var ground = m.terrainGrid; var inner = m.edificeGrid.innerArray; var roofs = TileNumbers.Roofs(m); var dirt = m.pollutionGrid; int w = m.Size.x; TerrainDef g0 = null; RoofDef r0 = null; bool p0 = false, known = false; float want = 0f; int good = 0; double sum = 0; int count = 0;
            for (int i = from + first, end = to + first; i < end; i++)
            {
                var g = ground.TerrainAt(i); var r = roofs[i]; var c = new IntVec3(i % w, 0, i / w); bool p = dirt != null && dirt.IsPolluted(c); if (inner[i] == null && known && !mixed && ReferenceEquals(g, g0) && ReferenceEquals(r, r0) && p == p0) { sum += want; count += good; alike++; continue; }
                float x = s.GetDesiredPlantsCountAt(c, factor); int y = m.fertilityGrid.FertilityAt(c) > 0f ? 1 : 0; sum += x; count += y; if (inner[i] != null) continue; g0 = g; r0 = r; p0 = p; known = true; want = x; good = y;
            }
            s.calculatedWholeMapNumDesiredPlantsTmp += (float)sum; s.calculatedWholeMapNumNonZeroFertilityCellsTmp += count;
        }
        static void Grow(WildPlantSpawner s, Map m, int from, int to, float factor, float plain, SimpleCurve curve, BiomeDef one, double most, int check)
        {
            var order = floorOf != null ? null : TileOrder.Of(m.cellsInRandomOrder); double none = most >= 1.0 ? 0.0 : Math.Log(1.0 - most); for (long p = from; ; p++)
            {
                if (most < 1.0) { double jump = Math.Floor(Math.Log(1.0 - Rand.Value) / none); if (jump > to) return; p += (long)jump; } if (p >= to) return; IntVec3 c; if (order == null) c = PlantsFast.FloorCell(m.cellsInRandomOrder, (int)p, floorOf); else { int t = order.One((int)p); c = new IntVec3(t & 0xffff, 0, t >>> 16); }
                float days = s.GoodRoofForCavePlant(c) ? 130f : (one ?? MapGenUtility.BiomeAt(m, c)).wildPlantRegrowDays, own = curve.Evaluate(m.fertilityGrid.FertilityAt(c)), chance = own > 0f ? own : plain; double real = Math.Min(1.0, Math.Max(0.0, chance)) * Math.Min(1.0, days <= 0f ? 1.0 : check / (double)(days * 60000f)); if (real < most && Rand.Value * most >= real) continue;
                tries++; if (s.CanRegrowAt(c)) s.CheckSpawnWildPlantAt(c, factor, s.calculatedWholeMapNumDesiredPlants, false);
            }
        }
        public static string Report() => ticks == 0 ? "" : $"wild plants growing back: {tiles / (double)ticks:N0} tiles a tick counted row by row ({alike * 100.0 / Math.Max(1, tiles):0}% like the one before), {tries / (double)ticks:0.0} a tick looked at for a new plant{(ClustersNear.asks > 0 ? "; " + ClustersNear.Report() : "")}";
    }
}
