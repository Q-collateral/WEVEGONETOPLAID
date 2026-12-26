using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using HarmonyLib;
using RimWorld;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Weather, rot and freezing. In every tick the game picks 6 of every 10,000 tiles (600 on a 1000 x 1000 map, 2,400 on 2000 x 2000) and looks
    // at each whether something melts, rots, gets washed away or freezes; twice, because water has its own turn. On nearly all of them nothing
    // can happen: a tree on grass, bare ground, solid rock. Here a bitmap remembers which tiles are like that (one bit a tile). It is found out the
    // first time a tile comes up, and forgotten when something comes, goes or the ground changes there. What can be different from tick to tick
    // is still looked at: snow and sand lying there, snow falling, the room, the temperature, conditions such as toxic fallout. If anything of
    // that is not plain, the tile gets the game's own treatment. The tiles, their order and the random numbers drawn are the game's.
    //
    // The temperature of a tile is that of its room: tile -> region -> district -> room -> number, four places in memory that have nothing to do with each other. But most tiles are outdoors, and
    // all rooms that are outdoors have the same temperature. So four bits are kept for each tile, side by side: nothing here can do anything by itself; no snow or sand lies here; and where it is:
    // not known, outdoors, no room (a wall, rock), rock with nothing but rock around it. One look, one number. The bits are found out when a tile comes up and are taken back when a region is made
    // anew, a room that isn't outdoors was put together or lost a roof, or something comes or goes. Taking back too many does no harm, they are found out again.
    public static partial class WeatherTiles
    {
        internal sealed class State { public Map map; public int cells, width; public uint[] bits; public bool mixed = true; public float temp; public TileOrder.Order order; public ulong[] look, ice, wet; public bool anyIce; public int iceAt = -999999, roomsAt = -999; public bool hot, cold, fill; }       // bits: see above; temp: what all rooms outdoors have had since the game last made them the same; mixed: not all of them have it now
        const uint CalmBit = 1, BareBit = 2, Where = 12; const int Outdoors = 1, NoRoom = 2, Rock = 3;
        static readonly ConditionalWeakTable<Map, State> states = new ConditionalWeakTable<Map, State>(); static State last;
        static readonly Dictionary<Type, bool> hasEffect = new Dictionary<Type, bool>(); static byte[] kinds; static int kindsFor = -1;       // per kind of thing: 0 unknown, 1 never does anything, 2 dirt, 3 may rot
        // for the tick we are in
        static Map now; static int tick = -1; static bool usable, gas, conditions, storm; static Room room; static bool roomOut; static float roomTemp;
        public static bool Off, Check; public static long steady, steadyCalm, frost, frostQuick, frostHit, made, forgotten, compared, wrong, placed, rooms, takenBack, atOnce, placesCompared; public static string firstWrong = "";
        public static void Zero() { steady = steadyCalm = frost = frostQuick = frostHit = made = forgotten = compared = wrong = placed = rooms = takenBack = atOnce = placesCompared = turns = looksSaved = turnLooks = iceLooks = 0; firstWrong = ""; }

        static State Get(Map m)
        {
            var s = last; if (s != null && ReferenceEquals(s.map, m)) return s; if (states.TryGetValue(m, out s)) return last = s;
            int n = m.cellIndices.NumGridCells; s = new State { map = m, cells = n, width = m.Size.x, bits = new uint[(n >> 3) + 1] }; states.Add(m, s); return last = s;
        }
        static State Known(Map m) { var s = last; if (s != null && ReferenceEquals(s.map, m)) return s; return m != null && !ModCompat.Preview && states.TryGetValue(m, out s) ? s : null; }
        internal static void CameAll(Map m, int[] tile, int n) { if (states == null || Known(m) == null) return; int w = m.Size.x; for (int q = 0; q < n; q++) Forget(m, new IntVec3(tile[q] % w, 0, tile[q] / w)); }
        static void Forget(Map m, IntVec3 c) { var s = Known(m); if (s == null || (uint)c.x >= (uint)s.width) return; int i = c.z * s.width + c.x; if ((uint)i < (uint)s.cells) { s.bits[i >> 3] &= ~((CalmBit | Where) << ((i & 7) << 2)); Again(s, c.x, c.z); } }

        // ---- where a tile is
        static int Place(State s, int i) => (int)(s.bits[i >> 3] >> ((i & 7) << 2) + 2 & 3u);
        static void Put(State s, int i, int where) { if (!MapWork.Has(MapWork.Outside)) return; ref uint w = ref s.bits[i >> 3]; int b = (i & 7) << 2; w = w & ~(Where << b) | (uint)where << b + 2; placed++; }
        static void NotKnown(State s, int x0, int z0, int x1, int z1)
        {
            x0 = Math.Max(0, x0); z0 = Math.Max(0, z0); x1 = Math.Min(s.width - 1, x1); z1 = Math.Min(s.cells / s.width - 1, z1); for (int z = z0; z <= z1; z++) for (int i = z * s.width + x0, e = z * s.width + x1; i <= e; i++) { if ((i & 7) == 0 && i + 7 <= e) { s.bits[i >> 3] &= 0x33333333; i += 7; } else s.bits[i >> 3] &= ~(Where << ((i & 7) << 2)); }
        }
        static void NothingKnown(State s) { var b = s.bits; for (int i = 0; i < b.Length; i++) b[i] &= 0x33333333; takenBack++; }
        static void NotKnown(State s, Room r) { rooms++; foreach (var d in r.Districts) foreach (var g in d.Regions) { var e = g.extentsClose; NotKnown(s, e.minX, e.minZ, e.maxX, e.maxZ); } }
        // the one temperature of everything outdoors; false: not all the same at the moment
        static bool Outside(State s) => !s.mixed && MapWork.Has(MapWork.Outside);
        // (a door without a roof is a room outdoors all by itself, and one that is given a temperature of its own whenever warmth goes through it)
        static void Learn(State s, int i, Room r) { if (s.mixed || !roomOut || roomTemp != s.temp || r.IsDoorway || !MapWork.Has(MapWork.Outside)) return; Put(s, i, Outdoors); }

        // the tiles whose regions are made anew, with those around them
        [HarmonyPatch(typeof(RegionAndRoomUpdater), "RegenerateNewRegionsFromDirtyCells")]
        static class Patch_Regions { static void Prefix(RegionAndRoomUpdater __instance) { var m = __instance.map; var s = Known(m); if (s == null) return; var d = m.regionDirtyer.DirtyCells; if (d.Count > s.cells / 16) { NothingKnown(s); return; } foreach (var c in d) NotKnown(s, c.x - 1, c.z - 1, c.x + 1, c.z + 1); } }
        // rooms put together anew: what isn't outdoors now may have been before; and a new room outdoors can have another temperature until all are set to the same again
        [HarmonyPatch(typeof(RegionAndRoomUpdater), "NotifyAffectedDistrictsAndRoomsAndUpdateTemperatureVacuum")]
        static class Patch_Rooms
        {
            static readonly AccessTools.FieldRef<RegionAndRoomUpdater, List<Room>> made = AccessTools.FieldRefAccess<RegionAndRoomUpdater, List<Room>>("newRooms"); static readonly FieldInfo kept = AccessTools.Field(typeof(RegionAndRoomUpdater), "reusedOldRooms");
            static void Postfix(RegionAndRoomUpdater __instance) { var s = Known(__instance.map); if (s == null) return; foreach (var r in made(__instance)) One(s, r); if (kept.GetValue(__instance) is IEnumerable<Room> l) foreach (var r in l) One(s, r); }
            static void One(State s, Room r) { if (r.DistrictCount == 0) return; if (!r.UsesOutdoorTemperature || r.IsDoorway) { NotKnown(s, r); return; } if (r.Temperature != s.temp) s.mixed = true; }
        }
        [HarmonyPatch(typeof(RoofGrid), nameof(RoofGrid.SetRoof))]
        static class Patch_Roof { static void Postfix(RoofGrid __instance, IntVec3 c) { var m = __instance.map; var s = Known(m); if (s == null || !c.InBounds(m)) return; var r = RoomOf(m, c.z * s.width + c.x); if (r != null && !r.TouchesMapEdge) NotKnown(s, r); } }
        // every 120 ticks the game gives all rooms outdoors the same temperature
        [HarmonyPatch(typeof(MapTemperature), nameof(MapTemperature.MapTemperatureTick))]
        static class Patch_Same { static readonly AccessTools.FieldRef<MapTemperature, Map> mapOf = AccessTools.FieldRefAccess<MapTemperature, Map>("map"); static void Postfix(MapTemperature __instance) { if (GenTicks.TicksGame % 120 != 7) return; var m = mapOf(__instance); var s = Known(m); if (s == null) return; s.mixed = true; var l = m.regionGrid.AllRooms; for (int i = 0; i < l.Count; i++) { var r = l[i]; if (r.DistrictCount == 0 || !r.UsesOutdoorTemperature || r.IsDoorway) continue; s.temp = r.Temperature; s.mixed = false; break; } } }
        // snow and sand come and go in these alone
        [HarmonyPatch]
        static class Patch_Snow
        {
            static IEnumerable<MethodBase> TargetMethods() { foreach (var t in new[] { typeof(SnowGrid), typeof(SandGrid) }) foreach (var n in new[] { "AddDepth", "SetDepth" }) yield return AccessTools.Method(t, n); }
            static void Postfix(object __instance, IntVec3 __0) { var m = __instance is SnowGrid a ? a.map : ((SandGrid)__instance).map; var s = Known(m); if (s == null || (uint)__0.x >= (uint)s.width) return; int i = __0.z * s.width + __0.x; if ((uint)i < (uint)s.cells) { s.bits[i >> 3] &= ~(BareBit << ((i & 7) << 2)); Again(s, __0.x, __0.z); } }
        }

        [HarmonyPatch]
        static class Patch_Things
        {
            static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(ThingGrid), nameof(ThingGrid.Register)); yield return AccessTools.Method(typeof(ThingGrid), nameof(ThingGrid.Deregister)); }
            static void Postfix(ThingGrid __instance, Thing t)
            {
                var d = t?.def; if (d == null) return; if (HivesFast.Listening) HivesFast.Heard(__instance.map, t); if (states == null) return; var m = __instance.map; if (d.size.x == 1 && d.size.z == 1) { if (d.category != ThingCategory.Pawn || t is Corpse) Forget(m, t.Position); return; }
                foreach (var c in t.OccupiedRect()) Forget(m, c);
            }
        }
        [HarmonyPatch]
        static class Patch_Ground
        {
            static IEnumerable<MethodBase> TargetMethods() { foreach (var n in new[] { "SetTerrain", "SetUnderTerrain", "RemoveTopLayer", "SetFoundation", "RemoveFoundation", "SetTempTerrain", "RemoveTempTerrain", "RemoveGravshipTerrainUnsafe" }) foreach (var m in typeof(TerrainGrid).GetMethods(AccessTools.all).Where(x => x.Name == n && x.GetParameters().Length > 0 && x.GetParameters()[0].ParameterType == typeof(IntVec3))) yield return m; }
            static void Postfix(TerrainGrid __instance, IntVec3 __0) { Forget(__instance.map, __0); GroundAgain(__instance.map, __0); }
        }

        static bool others; static int othersAt = -1;
        static bool Others()
        {
            int t = GenTicks.TicksGame / 5000; if (othersAt == t) return others; othersAt = t; bool o = false;
            foreach (var (c, n) in new[] { (typeof(SteadyEnvironmentEffects), "DoCellSteadyEffects"), (typeof(SteadyEnvironmentEffects), "TryDoDeteriorate"), (typeof(TempTerrainManager), "DoCellSteadyEffects"), (typeof(FreezeManager), "DoCellSteadyEffects"), (typeof(FreezeManager), "DoWaterFreezing"), (typeof(FreezeManager), "DoIceMelting"), (typeof(GasUtility), "DoSteadyEffects"), (typeof(GameConditionManager), "DoSteadyEffects") }) o |= Optimizations.OthersPatch(AccessTools.Method(c, n), ModCompat.For.Weather);
            others = o; return o;
        }
        static bool Effects(GameConditionManager g)
        {
            for (; g != null; g = g.Parent) foreach (var c in g.activeConditions) { var t = c.GetType(); if (!hasEffect.TryGetValue(t, out bool e)) { var m = AccessTools.Method(t, nameof(GameCondition.DoCellSteadyEffects), new[] { typeof(IntVec3), typeof(Map) }); hasEffect[t] = e = m == null || m.DeclaringType != typeof(GameCondition) || Harmony.GetPatchInfo(m) != null; } if (e) return true; }
            return false;
        }
        static void NewTick(Map m)
        {
            now = m; tick = GenTicks.TicksGame; room = null; steadyFirst = frostFirst = -1; usable = !Off && MapWork.Has(MapWork.Weather) && !Others(); if (!usable) return; Get(m);
            gas = m.gasGrid != null && m.gasGrid.anyGasEverAdded && ModsConfig.AnomalyActive; int n = DefDatabase<ThingDef>.DefCount; if (kindsFor != n) { kindsFor = n; kinds = new byte[n + 1]; }
        }

        static byte Kind(Thing t) { byte k = kinds[t.def.index]; if (k != 0) return k; k = t is Filth ? (byte)2 : t is Corpse || t.def.CanEverDeteriorate || ModCompat.Weathers(t.def) ? (byte)3 : (byte)1; return kinds[t.def.index] = k; }
        // can the ground or a thing here do something by itself?
        static bool Calm(State s, Map m, int i)
        {
            ref uint w = ref s.bits[i >> 3]; uint b = CalmBit << ((i & 7) << 2); if ((w & b) != 0) return true; var t = m.terrainGrid.TerrainAt(i);
            if (t == null || t.meltSnowRadius > 0f || t.heatPerTick > 0f || t.throwFleckChance > 0f || t.igniteRadius > 0f) return false; var l = m.thingGrid.ThingsListAtFast(i);
            for (int k = 0; k < l.Count; k++) { var x = l[k]; int q = Kind(x); if (q == 1) continue; if (q == 3) return false; if (x.def.filth == null || x.def.filth.rainWashes || ((Filth)x).disappearAfterTicks != 0) return false; }
            w |= b; made++; return true;
        }
        static Room RoomOf(Map m, int i) { var r = m.regionGrid.regionGrid[i]; return r == null || !r.valid ? null : r.District?.Room; }
        static void Look(Room r) { if (ReferenceEquals(r, room)) return; room = r; roomOut = r.UsesOutdoorTemperature; roomTemp = r.Temperature; }

        // The tiles lie all over the map, so each one means waiting for the memory a few times. Which ones come next is known: their memory is asked
        // for ahead, all at once. This changes nothing but the waiting.
        static unsafe void Ahead(Map m, State s, int from, bool snow)
        {
            if (MapWork.Has(MapWork.Outside)) { Rest(m, s, from, snow); return; }
            if (!Sse.IsSupported) return; int n = Math.Min(Mathf.CeilToInt(s.cells * 0.0006f), 8192), w = s.width; Coming(m, s, from, n, out var one, out int o0, out int on, out var two); if (one == null) return; var g = m.regionGrid.regionGrid; var sn = m.snowGrid.depthGrid; var sa = m.sandGrid?.depthGrid ?? default; var e = m.edificeGrid.innerArray;
            float* p1 = snow && sn.IsCreated ? (float*)sn.GetUnsafeReadOnlyPtr() : null, p2 = snow && sa.IsCreated ? (float*)sa.GetUnsafeReadOnlyPtr() : null;
            for (int k = 0; k < n; k++) { int t = k < on ? one[o0 + k] : two[k - on], i = (t >>> 16) * w + (t & 0xffff); Sse.Prefetch0(Unsafe.AsPointer(ref g[i])); if (p1 != null) Sse.Prefetch0(p1 + i); if (p2 != null) Sse.Prefetch0(p2 + i); if (!snow) Sse.Prefetch0(Unsafe.AsPointer(ref e[i])); }
            long sum = 0; for (int k = 0; k < n; k++) { int t = k < on ? one[o0 + k] : two[k - on]; var r = g[(t >>> 16) * w + (t & 0xffff)]; if (r != null && r.valid) sum++; } keep = sum;
        }
        static long keep; static int[] fromList = Array.Empty<int>();
        // the numbers of the next tiles: worked out, or from the game's list
        static void Coming(Map m, State s, int from, int n, out int[] one, out int o0, out int on, out int[] two)
        {
            one = two = null; o0 = on = 0; if (TileOrder.On && TileOrder.Fits(m)) { TileOrder.Of(m.cellsInRandomOrder).Next(from, n, out one, out o0, out on, out two, out _); return; }
            var all = m.cellsInRandomOrder.randomizedCells; if (all == null || all.Count != s.cells) return; if (fromList.Length < n) fromList = new int[n]; for (int k = 0, j = from; k < n; k++, j++) { if (j >= s.cells) j = 0; var c = all[j]; fromList[k] = c.x | c.z << 16; } one = fromList; on = n;
        }
        // the same for the few tiles about which something isn't known yet
        static unsafe void Rest(Map m, State s, int from, bool snow)
        {
            if (!Sse.IsSupported) return; int n = Math.Min(Mathf.CeilToInt(s.cells * 0.0006f), 8192), w = s.width; Coming(m, s, from, n, out var one, out int o0, out int on, out var two); if (one == null) return; var g = m.regionGrid.regionGrid; var sn = m.snowGrid.depthGrid; var sa = m.sandGrid?.depthGrid ?? default; var e = m.edificeGrid.innerArray; uint need = snow ? 15u : 12u;
            float* p1 = snow && sn.IsCreated ? (float*)sn.GetUnsafeReadOnlyPtr() : null, p2 = snow && sa.IsCreated ? (float*)sa.GetUnsafeReadOnlyPtr() : null; var bits = s.bits;
            for (int k = 0; k < n; k++) { int t = k < on ? one[o0 + k] : two[k - on], i = (t >>> 16) * w + (t & 0xffff); uint f = bits[i >> 3] >> ((i & 7) << 2) & 15u; if ((f & 12u) != 0 && (f | 12u) >= need) continue; Sse.Prefetch0(Unsafe.AsPointer(ref g[i])); if (p1 != null) Sse.Prefetch0(p1 + i); if (p2 != null) Sse.Prefetch0(p2 + i); if (!snow) Sse.Prefetch0(Unsafe.AsPointer(ref e[i])); }
        }

        // ---- melting, rain, rot
        static void Steady(SteadyEnvironmentEffects e, IntVec3 c)
        {
            var m = e.map; if (tick != GenTicks.TicksGame || !ReferenceEquals(now, m)) NewTick(m); if (!usable) { e.DoCellSteadyEffects(c); return; }
            var s = last; steady++; if (steadyFirst != tick) { steadyFirst = tick; conditions = Effects(m.gameConditionManager); storm = e.snowRate > 0.001f || ModsConfig.OdysseyActive && e.sandRate > 0.001f; room = null; glitters = ModCompat.Glitters(m, out glitter); Ahead(m, s, e.cycleIndex, true); }
            int i = c.z * s.width + c.x; bool plain = false;
            if (!m.regionDirtyer.AnyDirty && Calm(s, m, i) && NoSnow(s, m, i))
            {
                int at = Place(s, i); if (at != 0 && MapWork.Has(MapWork.Outside)) { atOnce++; plain = !storm || m.roofGrid.Roofed(i); if (Check && atOnce % 31 == 0) SamePlace(m, s, i, at); }
                else { var r = RoomOf(m, i); if (r == null) { plain = !storm || m.roofGrid.Roofed(i); Put(s, i, NoRoom); } else { Look(r); plain = roomOut ? !storm || m.roofGrid.Roofed(i) : roomTemp <= SteadyEnvironmentEffects.AutoIgnitionTemperatureRange.min; Learn(s, i, r); } }
            }
            if (plain && gas && m.gasGrid.DensityAt(i, GasType.DeadlifeDust) > 0) plain = false; if (plain && glitters && glitter.Contains(c) && !(Place(s, i) == Outdoors && s.temp >= 0f)) plain = false;
            if (plain) { steadyCalm++; if (Check && steady % 97 == 0) Compare(e, c); if (conditions) { m.gameConditionManager.DoSteadyEffects(c, m); room = null; } return; }
            e.DoCellSteadyEffects(c); room = null;
        }
        static int steadyFirst = -1, frostFirst = -1; static bool glitters; static CellRect glitter;
        static bool Bare(Map m, int i) { var a = m.snowGrid.depthGrid; if (a.IsCreated && a[i] > 0f) return false; if (!ModsConfig.OdysseyActive) return true; var b = m.sandGrid.depthGrid; return !b.IsCreated || b[i] <= 0f; }

        static bool NoSnow(State s, Map m, int i) { if (!MapWork.Has(MapWork.Outside)) return Bare(m, i); ref uint w = ref s.bits[i >> 3]; uint b = BareBit << ((i & 7) << 2); if ((w & b) != 0) { if (Check && !Bare(m, i)) Wrong("snow at " + i); return true; } if (!Bare(m, i)) return false; w |= b; return true; }
        static void Wrong(string what) { wrong++; if (firstWrong == "") firstWrong = what; }
        // is it still so?
        static void SamePlace(Map m, State s, int i, int at)
        {
            placesCompared++; var r = RoomOf(m, i); if (at == Outdoors) { if (r == null || !r.UsesOutdoorTemperature) Wrong($"tile {i} isn't outdoors"); else if (Outside(s) && r.Temperature != s.temp) Wrong($"tile {i}: {r.Temperature} degrees, not {s.temp}"); }
            else if (r != null) Wrong($"tile {i} has a room"); else if (at == Rock) { Place0 = true; try { if (!Warmth(m, s, new IntVec3(i % s.width, 0, i / s.width), i, out float t) || t != 21f) Wrong($"tile {i} isn't rock in rock"); } finally { Place0 = false; } }
        }
        static bool Place0;      // (for the comparison: as if nothing were known)

        // ---- water and ice
        static void Frost(TempTerrainManager e, IntVec3 c)
        {
            var m = e.map; if (tick != GenTicks.TicksGame || !ReferenceEquals(now, m)) NewTick(m); if (!usable || !ModsConfig.OdysseyActive) { e.DoCellSteadyEffects(c); return; }
            var s = last; frost++; if (frostFirst != tick) { frostFirst = tick; room = null; Ahead(m, s, e.cycleIndex, false); } int i = c.z * s.width + c.x; uint was = Rand.iterations;
            if (!m.regionDirtyer.AnyDirty && Warmth(m, s, c, i, out float t))
            {
                bool nothing = t <= -7f ? !m.terrainGrid.TerrainAt(i).canFreeze : t < 2f || !Rand.Chance(0.001f * ((t + 5f) / 5f));
                if (nothing) { frostQuick++; if (Check && frost % 97 == 0) CompareFrost(e, c, was); return; } Rand.iterations = was; frostHit++;
            }
            e.DoCellSteadyEffects(c); room = null;
        }
        static void CompareFrost(TempTerrainManager e, IntVec3 c, uint was)
        {
            uint now = Rand.iterations; var a = e.map.terrainGrid.TerrainAt(c); Rand.iterations = was; compared++; e.DoCellSteadyEffects(c); if (Rand.iterations == now && ReferenceEquals(a, e.map.terrainGrid.TerrainAt(c))) return;
            wrong++; if (firstWrong == "") firstWrong = $"water and ice, tile {c}: random numbers {Rand.iterations - was}, here {now - was}";
        }
        // the temperature here, as GenTemperature gives it; false: ask the game
        static bool Warmth(Map m, State s, IntVec3 c, int i, out float t)
        {
            if (!Place0) { int at = Place(s, i); if (at == Rock) { atOnce++; t = 21f; if (Check && atOnce % 31 == 0) SamePlace(m, s, i, at); return true; } if (at == Outdoors && Outside(s)) { atOnce++; t = s.temp; if (Check && atOnce % 31 == 0) SamePlace(m, s, i, at); return true; } }
            var r = RoomOf(m, i); if (r != null) { Look(r); t = roomTemp; Learn(s, i, r); return true; } t = 21f; if (c.x == 0 || c.z == 0 || c.x == s.width - 1 || c.z == m.Size.z - 1) return false;
            // no air in a wall or solid rock: the game takes the average of the tiles around that have air, and 21 degrees if none has
            var b = m.edificeGrid.innerArray[i]; if (b == null || b.def.size.x != 1 || b.def.size.z != 1 || b.def.passability != Traversability.Impassable || !First(m, i, b)) return false;
            var g = m.regionGrid.regionGrid; int w = s.width; if (g[i - w - 1] == null && g[i - w] == null && g[i - w + 1] == null && g[i - 1] == null && g[i + 1] == null && g[i + w - 1] == null && g[i + w] == null && g[i + w + 1] == null) { if (!Place0) Put(s, i, Rock); return true; }
            float sum = 0f; int n = 0; var around = GenAdj.AdjacentCells; for (int k = 0; k < 8; k++) { r = RoomOf(m, i + around[k].z * w + around[k].x); if (r == null) continue; Look(r); sum += roomTemp; n++; } if (n > 0) t = sum / n; return true;
        }
        static bool First(Map m, int i, Building b) { var l = m.thingGrid.ThingsListAtFast(i); for (int k = 0; k < l.Count; k++) if (l[k].def.passability == Traversability.Impassable) return ReferenceEquals(l[k], b); return false; }

        // ---- now and then a tile found plain gets the game's treatment as well: nothing may be different after it
        static void Compare(SteadyEnvironmentEffects e, IntVec3 c)
        {
            var m = e.map; int i = m.cellIndices.CellToIndex(c); uint was = Rand.iterations; int things = m.thingGrid.ThingsListAtFast(i).Count; if (conditions) return; compared++; e.DoCellSteadyEffects(c);
            if (Rand.iterations != was || m.thingGrid.ThingsListAtFast(i).Count != things || m.snowGrid.depthGrid.IsCreated && m.snowGrid.depthGrid[i] > 0f) { wrong++; if (firstWrong == "") firstWrong = $"tile {c}: random numbers {Rand.iterations - was}, things {things} and {m.thingGrid.ThingsListAtFast(i).Count}"; }
        }

        // how many tiles: none for the game's loop where they were done in turn order
        static IEnumerable<CodeInstruction> Counted(this IEnumerable<CodeInstruction> code, string mine)
        {
            var many = AccessTools.Method(typeof(Mathf), nameof(Mathf.CeilToInt), new[] { typeof(float) }); int n = 0; foreach (var x in code) { yield return x; if (x.Calls(many) || x.operand is MethodInfo q && ModCompat.CountsTiles(q)) { n++; yield return new CodeInstruction(OpCodes.Ldarg_0); yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(WeatherTiles), mine)); } } if (n != 1) throw new Exception("the number of tiles for the weather is worked out differently than expected (" + n + ")");
        }
        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code, MethodInfo from, string to)
        {
            int n = 0; foreach (var x in code) { if (x.Calls(from)) { n++; yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(WeatherTiles), to)) { labels = x.labels, blocks = x.blocks }; } else yield return x; }
            if (n != 1) throw new Exception("the weather looks different than expected (" + n + ")");
        }
        [HarmonyPatch(typeof(SteadyEnvironmentEffects), nameof(SteadyEnvironmentEffects.SteadyEnvironmentEffectsTick))]
        static class Patch_Steady { static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Swap(code, AccessTools.Method(typeof(SteadyEnvironmentEffects), "DoCellSteadyEffects"), nameof(Steady)).Counted(nameof(SteadyTurns)); }
        [HarmonyPatch(typeof(TempTerrainManager), nameof(TempTerrainManager.Tick))]
        static class Patch_Frost { static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Swap(code, AccessTools.Method(typeof(TempTerrainManager), "DoCellSteadyEffects"), nameof(Frost)).Counted(nameof(FrostTurns)); }

        public static string Report(long t) => $"weather: {steady / (double)Math.Max(1, t):N0} tiles a tick, {steadyCalm * 100.0 / Math.Max(1, steady):0.0}% with nothing to do; water and ice: {frost / (double)Math.Max(1, t):N0} a tick, {frostQuick * 100.0 / Math.Max(1, frost):0.0}% settled at once, {frostHit:N0} for the game; tiles marked {made:N0}; known at one look {atOnce * 100.0 / Math.Max(1, steady + frost):0.0}% (places noted {placed:N0}, compared {placesCompared:N0}, rooms taken back {rooms:N0}, everything {takenBack:N0}); {TurnReport()}compared {compared:N0}, wrong {wrong}{(firstWrong == "" ? "" : ": " + firstWrong)}";
    }
}
