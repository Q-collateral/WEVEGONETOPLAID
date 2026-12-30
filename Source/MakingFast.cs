using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Unity.Collections;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Noise;

namespace GoneToPlaid
{
    // Making a map, for the steps that grow with the size of the map or with its square (recorded on 3000 x 3000, 24 December). The map that comes out is the game's, tile for tile and thing for thing.
    public static class Making
    {
        internal static Map map; static int thread, firstId; static bool off; public static bool Off { get => off || ModCompat.Preview; set => off = value; }      // (for a comparison: these parts left out; and while Map Preview draws, on its thread)
        internal static bool On => map != null && Environment.CurrentManagedThreadId == thread && !previewing;
        // Map Preview draws with some of the same steps, on a thread of its own and for a map of the full size. The parts that only work out numbers (noise, landforms, islands, caves, rivers) help there as well: they ask OnHere and OffHere. All others keep out of it.
        internal static bool previewing; internal static bool OnHere => map != null && Environment.CurrentManagedThreadId == thread; internal static bool OffHere => off || !previewing && ModCompat.Preview;
        public static long skippedThoughts, askedThoughts, roomsAsked, roomsAtOnce, roomsInOrder, bands, bandHits, bandTiles, singles, rockTypes, costs, areaTiles, areas; public static double bandMs, costMs, areaMs; public static bool Verify; public static long compared, wrong; public static string firstWrong = "";
        public static void Zero() { PeopleCores.Zero(); HeightsFast.Zero(); Sleepers.Zero(); QuickPeople.Zero(); Wardrobe.Zero(); Styles.Zero(); NamesTaken.Zero(); RocksFast.Zero(); SkyFloors.Zero(); CaveFungusFast.Zero(); RockSwap.Zero(); BigRooms.Zero(); GroupPlaces.Zero(); GroupsFast.Zero(); LightRoom.Zero(); LavaLight.Zero(); LightsFast.Zero(); NoiseWide.Zero(); RiverDepths.Zero(); RiverGrow.Zero(); PeopleKnown.Zero(); ReuseKnown.Zero(); ShrineTable.Zero(); HerdCount.Zero(); RiverTiles.Zero(); PollutionWhole.Zero(); skippedThoughts = askedThoughts = roomsAsked = roomsAtOnce = roomsInOrder = bands = bandHits = bandTiles = singles = rockTypes = costs = areaTiles = areas = compared = wrong = 0; bandMs = costMs = areaMs = 0; firstWrong = ""; CavesFast.Zero(); HivesFast.Zero(); LandformsFast.Zero(); IslandsFast.Zero(); RoomsOnce.Zero(); }
        internal static void Wrong(string s) { if (wrong++ == 0) { firstWrong = s; Log.Warning("[Gone to Plaid] Making a map: a result differs from the game's: " + s); } }
        static bool Wanted => PlaidMod.Settings.speedMaking;
        public static string Report() => $"making the map: numbers of noise worked out by all cores {bandTiles:N0} in {bands} bands ({bandMs:0} ms), used {bandHits:N0}, one at a time {singles:N0}; rooms asked for old temperatures {roomsAsked:N0} times, answered from the changed tiles alone {roomsAtOnce:N0}, in order {roomsInOrder:N0}; new people and animals nobody can mourn {skippedThoughts:N0} of {askedThoughts:N0}; path costs of changed tiles {costs:N0} times ({costMs:0} ms); open ground looked at {areas} times ({areaMs:0} ms); rock types known {rockTypes:N0}; compared {compared:N0}, wrong {wrong}{(firstWrong == "" ? "" : ": " + firstWrong)}" + "; " + CavesFast.Report() + "; " + HivesFast.Report() + LandformsFast.Report() + IslandsFast.Report() + HeightsFast.Report() + PreviewFast.Report() + PreviewGone.Report() + PreviewRows.Report() + "; " + RoomsOnce.Report() + RockSwap.Report() + SkyFloors.Report() + CaveFungusFast.Report() + ModCompat.InTheWay();

        [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateContentsIntoMap))]
        static class Patch_Contents
        {
            [HarmonyPriority(Priority.First)] static void Prefix(Map __1) { MapTimes.Begin(__1); PreviewRows.End(); if (ModCompat.Preview) { if (!off) PreviewRows.Coming(__1); if (!off && Wanted && __1 != null) { map = __1; thread = Environment.CurrentManagedThreadId; previewing = true; NoiseBands.Forget(); RockTypes.Forget(); RiverDepths.Forget(); } return; } previewing = false; RoomsOnce.Begin(__1); map = Off ? null : __1; thread = Environment.CurrentManagedThreadId; firstId = Find.UniqueIDsManager.nextThingID; NamesTaken.Forget(); RocksFast.Forget(); NoiseBands.Forget(); RockTypes.Forget(); }
            [HarmonyPriority(Priority.Last)] static void Finalizer() { MapTimes.End(); PreviewRows.End(); if (ModCompat.Preview) {  if (previewing && Environment.CurrentManagedThreadId == thread) { map = null; previewing = false; NoiseBands.Forget(); RockTypes.Forget(); RiverDepths.Forget(); } return; } map = null; NamesTaken.Forget(); RocksFast.Forget(); RocksFast.Spare(); NoiseBands.Forget(); RockTypes.Forget(); ListIndex.Again(); RiverDepths.Forget(); }
        }

        // ------------------------------------------------------------------------------------------------------------
        // Whoever comes onto a map: everybody alive, on every map and in every container, is told to forget that he had died. Somebody made since this game was started or loaded about whose
        // death nobody has been given a memory can't be in anybody's memories.
        public static class NobodyMourns
        {
            static readonly HashSet<int> mourned = new HashSet<int>(); static int from = int.MaxValue;
            // the first number given out after loading (a new game: every number is given out after its beginning)
            [HarmonyPatch(typeof(UniqueIDsManager), nameof(UniqueIDsManager.ExposeData))]
            static class Patch_Load { static void Postfix(UniqueIDsManager __instance) { if (Scribe.mode == LoadSaveMode.LoadingVars) { mourned.Clear(); from = __instance.nextThingID; } } }
            [HarmonyPatch(typeof(Game), nameof(Game.InitNewGame))]
            static class Patch_New { static void Prefix() => from = 0; }      // (numbers noted in a game before only mean that somebody is looked up who needn't be)
            internal static void Reset() { mourned.Clear(); from = int.MaxValue; }
            [HarmonyPatch(typeof(MemoryThoughtHandler), nameof(MemoryThoughtHandler.TryGainMemory), new[] { typeof(Thought_Memory), typeof(Pawn) })]
            static class Patch_Memory { static void Prefix(Thought_Memory __0, Pawn __1) { if (PeopleCores.OnLane) { PeopleCores.Note(() => Prefix(__0, __1)); return; } if (__1 != null) mourned.Add(__1.thingIDNumber); if (__0?.otherPawn != null) mourned.Add(__0.otherPawn.thingIDNumber); } }
            [HarmonyPatch(typeof(PawnDiedOrDownedThoughtsUtility), nameof(PawnDiedOrDownedThoughtsUtility.RemoveDiedThoughts))]
            static class Patch_Forget
            {
                static bool Prepare() => Wanted;
                static bool Prefix(Pawn __0)
                {
                    askedThoughts++; if (Off || __0 == null || __0.thingIDNumber < from || mourned.Contains(__0.thingIDNumber)) return true;
                    if (Verify || (askedThoughts & 255) == 0 && SelfCheck.Mourning.May()) { compared++; bool timed = !Verify; try { foreach (var p in PawnsFinder.AllMapsWorldAndTemporary_Alive) { var l = p.needs?.mood?.thoughts?.memories?.Memories; if (l != null && !ReferenceEquals(p, __0) && l.Any(m => ReferenceEquals(m.otherPawn, __0))) { Wrong(p + " remembers " + __0); mourned.Add(__0.thingIDNumber); return true; } } } finally { if (timed) SelfCheck.Mourning.End(); } }
                    skippedThoughts++; return false;
                }
            }
        }

        // ------------------------------------------------------------------------------------------------------------
        // A room put together anew takes the average of the temperatures noted for its tiles. Only tiles changed since the last time have a note, but the game goes through every tile of the room to find
        // them: outdoors that is most of the map, for every hive of a shrine and for every wall finished later on. Here the noted tiles are listed when they are noted.
        public static class RoomNotes
        {
            internal static void Reset() => all.Clear();
            sealed class Notes { public List<int> at = new List<int>(); public bool whole; } static readonly ConditionalWeakTable<TemperatureVacuumCache, Notes> all = new ConditionalWeakTable<TemperatureVacuumCache, Notes>(); static readonly List<Region> regs = new List<Region>(); static readonly HashSet<Region> set = new HashSet<Region>();
            [HarmonyPatch(typeof(TemperatureVacuumCache), MethodType.Constructor, typeof(Map))]
            static class Patch_New { static void Postfix(TemperatureVacuumCache __instance) => all.GetOrCreateValue(__instance).whole = true; }
            [HarmonyPatch(typeof(TemperatureVacuumCache), nameof(TemperatureVacuumCache.TryCacheRegionTempInfo))]
            static class Patch_Note { static void Postfix(TemperatureVacuumCache __instance, IntVec3 __0) { if (!all.TryGetValue(__instance, out var n)) return; int i = __instance.map.cellIndices.CellToIndex(__0); if (__instance.tempCache[i].numCells > 0) n.at.Add(i); } }
            // (after the notes of the changed tiles are wiped only those that weren't among them are left)
            [HarmonyPatch(typeof(RegionDirtyer), nameof(RegionDirtyer.SetAllClean))]
            static class Patch_Clean
            {
                static readonly AccessTools.FieldRef<RegionDirtyer, Map> mapOf = AccessTools.FieldRefAccess<RegionDirtyer, Map>("map");
                static void Postfix(RegionDirtyer __instance)
                {
                    var c = mapOf(__instance).TemperatureVacuumCache; if (c != null && all.TryGetValue(c, out var n) && n.at.Count > 0) n.at.RemoveAll(i => c.tempCache[i].numCells <= 0);
                    // a set that once held the whole map takes as long to empty as if it still did
                    var d = __instance.dirtyCells; if (d.Count == 0 && d.EnsureCapacity(0) > 100000) d.TrimExcess();
                }
            }
            [HarmonyPatch(typeof(TemperatureVacuumCache), nameof(TemperatureVacuumCache.TryGetAverageCachedRoomTempVacuum))]
            static class Patch_Average
            {
                static bool Prepare() => Wanted; static bool inside;
                static bool Prefix(TemperatureVacuumCache __instance, Room __0, ref float __1, ref float __2, ref bool __result)
                {
                    if (inside || Off || !all.TryGetValue(__instance, out var n) || !n.whole) return true; roomsAsked++; var m = __instance.map; var g = m.regionGrid.regionGrid; var notes = __instance.tempCache; int found = 0; bool same = true; CachedTempInfo first = default; set.Clear();
                    for (int k = 0; k < n.at.Count; k++) { int i = n.at[k]; ref var x = ref notes[i]; if (x.numCells <= 0) continue; var r = g[i]; if (r == null || !r.valid || !ReferenceEquals(r.Room, __0)) continue; if (found++ == 0) first = x; else if (x.roomID != first.roomID || x.numCells != first.numCells || x.temperature != first.temperature || x.vacuum != first.vacuum) same = false; set.Add(r); }
                    if (found == 0) { roomsAtOnce++; __1 = float.NaN; __2 = float.NaN; __result = false; }
                    else if (same) { roomsAtOnce++; __1 = (0f + first.temperature * first.numCells) / first.numCells; __2 = (0f + first.vacuum * first.numCells) / first.numCells; __result = true; }
                    else
                    {
                        // several of them: added up in the order in which the game would come across them
                        roomsInOrder++; var ids = __instance.processedRoomIDs; ids.Clear(); int cells = 0, left = set.Count; float t = 0f, v = 0f; foreach (var d in __0.Districts) { foreach (var r in d.Regions) { if (!set.Contains(r)) continue; foreach (var c in r.Cells) { ref var x = ref notes[m.cellIndices.CellToIndex(c)]; if (x.numCells <= 0 || !ids.Add(x.roomID)) continue; cells += x.numCells; t += x.temperature * x.numCells; v += x.vacuum * x.numCells; } if (--left == 0) break; } if (left == 0) break; }
                        ids.Clear(); __1 = t / cells; __2 = v / cells; __result = true;
                    }
                    set.Clear();
                    if (Verify || (roomsAsked & 1023) == 1 && __0.CellCount < 60000) { compared++; inside = true; try { bool b = __instance.TryGetAverageCachedRoomTempVacuum(__0, out float t, out float v); if (b != __result || b && (t != __1 || v != __2)) { Wrong($"temperature of a new room: {__1} and {__2} ({__result}), the game {t} and {v} ({b})"); __1 = t; __2 = v; __result = b; n.whole = false; } } finally { inside = false; } }
                    return false;
                }
            }
            // ---- tiles whose way is open now are noted as changed. As long as the map hasn't been divided into regions at all, that will be done for every tile anyway: one note is enough
            [HarmonyPatch(typeof(RegionDirtyer), "Notify_WalkabilityChanged")]
            static class Patch_Walk { static bool Prepare() => Wanted; static readonly AccessTools.FieldRef<RegionAndRoomUpdater, bool> ready = AccessTools.FieldRefAccess<RegionAndRoomUpdater, bool>("initialized"); static bool Prefix(RegionDirtyer __instance) => !On || __instance.dirtyCells.Count == 0 || ready(map.regionAndRoomUpdater) || !ReferenceEquals(map.regionDirtyer, __instance); }
            [HarmonyPatch(typeof(RegionDirtyer), nameof(RegionDirtyer.SetAllDirty))]
            static class Patch_All { static readonly AccessTools.FieldRef<RegionDirtyer, Map> mapOf = AccessTools.FieldRefAccess<RegionDirtyer, Map>("map"); 
                static bool Prefix(RegionDirtyer __instance)
                {
                    var m = mapOf(__instance); int n = m.cellIndices.NumGridCells;
                    // a map that is being ended: every region is let go, but nobody will ever ask for the tiles that changed (27 million of them: over a GB, for nothing)
                    if (m.Disposed) { __instance.dirtyCells.Clear(); if (m.regionGrid != null) foreach (var r in m.regionGrid.AllRegions_NoRebuild_InvalidAllowed) letGo(__instance, r, false); return false; }
                    if (n > 100000) __instance.dirtyCells.EnsureCapacity(n); return true;
                }
                static readonly Action<RegionDirtyer, Region, bool> letGo = AccessTools.MethodDelegate<Action<RegionDirtyer, Region, bool>>(AccessTools.Method(typeof(RegionDirtyer), "SetRegionDirty")); }
        }

        // ------------------------------------------------------------------------------------------------------------
        // Height, fertility, kinds of rock, patches of ground, rock chunks: each asks a stack of noise functions for a number, tile by tile, row by row, on one core. The numbers depend on nothing but the
        // tile. So when somebody is seen going through the rows, the next rows are worked out by all cores at once. The same code works them out, so they are the same numbers.
        public static class NoiseBands
        {
            sealed class Band { public ModuleBase of; public int z0, z1, lastZ = -1, run, used, poor; public bool plain, off; public float[] v; }
            static readonly Band[] bandsOf = new Band[16]; static int count, next; static Band last; static int w, h; static readonly ConditionalWeakTable<ModuleBase, object> known = new ConditionalWeakTable<ModuleBase, object>(); static readonly object yes = new object(), no = new object();
            // these work with nothing but their numbers (a cache, a function from outside or the planet aren't among them)
            static readonly HashSet<Type> pure = new HashSet<Type>(new[] { "Abs", "Add", "AxisAsValueX", "AxisAsValueZ", "Blend", "Clamp", "Const", "CurveSimple", "CutOff", "Displace", "DistFromAxis", "DistFromAxis_Directional", "DistFromCone", "DistFromPoint", "DistFromPointAxes", "Exponent", "InverseLerp", "Invert", "Max", "Min", "Multiply", "OneMinus", "Perlin", "Power", "PowerKeepSign", "RidgedMultifractal", "Rotate", "Scale", "ScaleBias", "Select", "SmoothMin", "Subtract", "Translate", "Turbulence", "Voronoi2D" }.Select(n => typeof(ModuleBase).Assembly.GetType("Verse.Noise." + n)).Where(t => t != null));
            static readonly Dictionary<Type, bool> changed = new Dictionary<Type, bool>(); static bool Changed(Type t) { if (!changed.TryGetValue(t, out bool b)) changed[t] = b = Optimizations.OthersPatch(AccessTools.Method(t, "GetValue", new[] { typeof(double), typeof(double), typeof(double) })); return b; }
            internal static bool Pure(Type t) => pure.Contains(t) && !Changed(t);
            internal static bool Plain(ModuleBase m, int depth) { if (m == null || depth > 24 || m.IsDisposed || !pure.Contains(m.GetType()) || Changed(m.GetType())) return false; if (m.modules != null) foreach (var x in m.modules) if (x == null || !Plain(x, depth + 1)) return false; return true; }
            internal static void Forget() { Array.Clear(bandsOf); count = next = 0; last = null; }
            [HarmonyPatch(typeof(ModuleBase), nameof(ModuleBase.GetValue), new[] { typeof(IntVec3) })]
            static class Patch
            {
                static bool Prepare() => Wanted;
                static bool Prefix(ModuleBase __instance, IntVec3 __0, ref float __result)
                {
                    if (map == null || Environment.CurrentManagedThreadId != thread) return true; var b = last;
                    if (b == null || !ReferenceEquals(b.of, __instance)) { b = null; for (int i = 0; i < count; i++) if (ReferenceEquals(bandsOf[i].of, __instance)) { b = bandsOf[i]; break; } if (b == null) { w = map.Size.x; h = map.Size.z; b = new Band { of = __instance, plain = w * h >= 40000 && Plain(__instance, 0) }; if (count < bandsOf.Length) bandsOf[count++] = b; else { bandsOf[next] = b; next = (next + 1) % bandsOf.Length; } } last = b; }
                    int x = __0.x, z = __0.z; if (z >= b.z0 && z < b.z1 && (uint)x < (uint)w && __0.y == 0) { b.used++; bandHits++; __result = b.v[(z - b.z0) * w + x]; return false; }
                    if (!b.plain || b.off || __0.y != 0 || (uint)x >= (uint)w || (uint)z >= (uint)h) return true; b.run = z >= b.lastZ && z - b.lastZ <= 2 ? b.run + 1 : 0; b.lastZ = z; if (b.run < 256) { singles++; return true; }
                    // hardly used the last times: not worth it
                    if (b.v != null) { if (b.used * 8L < (long)(b.z1 - b.z0) * w) { if (++b.poor > 3) { b.off = true; b.v = null; b.z1 = b.z0; return true; } } else b.poor = 0; }
                    Work(b, z); b.used = 1; __result = b.v[x]; if (Verify || bands % 16 == 1) { compared++; float g = (float)__instance.GetValue((double)x, 0.0, (double)z); if (g != __result) { Wrong($"noise at {x}, {z}: {__result}, the game {g}"); b.off = true; b.z1 = b.z0; __result = g; } } return false;
                }
            }
            static void Work(Band b, int z)
            {
                var sw = Stopwatch.StartNew(); int rows = Math.Min(h - z, Math.Max(8, 98304 / w)); int n = rows * w; if (b.v == null || b.v.Length < n) b.v = new float[Math.Max(n, Math.Min(h, Math.Max(8, 98304 / w)) * w)]; var v = b.v; var m = b.of; int width = w; bool wide = NoiseWide.On;
                WorkScheduler.For(rows, 1, (a, e) => { for (int r = a; r < e; r++) { int at = r * width; double zz = z + r; if (wide) { unsafe { fixed (float* o = &v[at]) NoiseWide.Row(m, 0, zz, width, o); } continue; } for (int x = 0; x < width; x++) v[at + x] = (float)m.GetValue((double)x, 0.0, zz); } }); b.z0 = z; b.z1 = z + rows; bands++; bandTiles += n; bandMs += sw.Elapsed.TotalMilliseconds;
            }
        }

        // ------------------------------------------------------------------------------------------------------------
        // The rock types of the place are drawn by lot from the same numbers every time somebody asks: for every group of rock chunks.
        public static class RockTypes
        {
            static PlanetTile tile; static List<ThingDef> types; internal static void Forget() => types = null; static bool looked, others;
            // (Geological Landforms remembers them itself, and may choose others)
            static bool Others() { if (!looked) { looked = true; others = Optimizations.OthersPatch(AccessTools.Method(typeof(World), nameof(World.NaturalRockTypesIn))); } return others; }
            [HarmonyPatch(typeof(World), nameof(World.NaturalRockTypesIn))]
            static class Patch
            {
                static bool Prepare() => Wanted; static bool Prefix(PlanetTile __0, ref IEnumerable<ThingDef> __result, out bool __state) { __state = false; if (!OnHere || Others()) return true; if (types != null && __0 == tile) { rockTypes++; __result = types; return false; } __state = true; return true; }
                static void Postfix(PlanetTile __0, ref IEnumerable<ThingDef> __result, bool __state) { if (!__state || __result == null) return; types = __result.ToList(); tile = __0; __result = types; }
            }
        }

        // ------------------------------------------------------------------------------------------------------------
        // After the ground was laid the path costs of all changed tiles, that is of nearly all, are worked out one by one. What a tile costs depends only on what is there.
        [HarmonyPatch(typeof(PathGrid), nameof(PathGrid.ReEnableIncrementalDirtying))]
        static class Patch_Costs
        {
            static bool Prepare() => Wanted; static bool looked, others;
            static bool Prefix(PathGrid __instance)
            {
                var p = __instance; if (!On || !p.dirty.IsCreated || !ReferenceEquals(p.map, map) || map.Size.y != 1) return true; int w = map.Size.x, h = map.Size.z; if (w * h < 40000) return true;
                if (!looked) { looked = true; var t = typeof(PathGrid); others = Optimizations.OthersPatch(AccessTools.Method(t, "RecalcuateCellDirect"), ModCompat.For.Costs) || Optimizations.OthersPatch(AccessTools.Method(t, "CalculatedCostAt"), ModCompat.For.Costs) || Optimizations.OthersPatch(AccessTools.Method(t, "NotifyCellDirtied"), ModCompat.For.Costs); } if (others) return true;
                var sw = Stopwatch.StartNew(); var bad = 0; WorkScheduler.For(h, 8, (a, b) => { for (int z = a; z < b; z++) for (int x = 0, i = z * w; x < w; x++, i++) if (p.dirty.IsSet(i)) p.pathGrid[i] = p.CalculatedCostAt(new IntVec3(x, 0, z), true, IntVec3.Invalid, null); });
                // each of them is told as the game does; before there are regions one is enough (see above)
                bool ready = AccessTools.FieldRefAccess<RegionAndRoomUpdater, bool>(map.regionAndRoomUpdater, "initialized"); for (int i = 0, n = w * h; i < n; i++) { if (!p.dirty.IsSet(i)) continue; p.NotifyCellDirtied(new IntVec3(i % w, 0, i / w)); if (!ready && map.regionDirtyer.dirtyCells.Count > 0) break; }
                if (Verify) for (int i = 0; i < w * h; i += 1009) { compared++; if (p.dirty.IsSet(i) && p.pathGrid[i] != p.CalculatedCostAt(new IntVec3(i % w, 0, i / w), true, IntVec3.Invalid, null)) bad++; } if (bad > 0) Wrong($"path costs: {bad} tiles");
                p.dirty.Dispose(); costs++; costMs += sw.Elapsed.TotalMilliseconds; return false;
            }
        }

        // ------------------------------------------------------------------------------------------------------------
        // Where to land: the largest piece of open ground is looked for with three sets of tiles, each of them holding most of the map (gigabytes on the largest maps). Here every row is cut into runs of open
        // tiles, runs that touch are put together, and the answer is one bit for each tile. Since 25 December not even that is needed: the game's own search always asks about the tile it starts from and never
        // about the next ones, so its "largest open area" is the whole map every time. What was meant would put some landing spots elsewhere, so here it is the whole map as well.
        public static class OpenGround
        {
            static ulong[] bits; static bool whole; static int w, size; static readonly HashSet<IntVec3> stand = new HashSet<IntVec3>();
            internal static bool Has(HashSet<IntVec3> set, IntVec3 c) { if (ReferenceEquals(set, stand)) return whole; if (bits == null) return set.Contains(c); int i = c.z * w + c.x; return (uint)c.x < (uint)w && (uint)i < (uint)size && (bits[i >> 6] >> (i & 63) & 1) != 0; }
            [HarmonyPatch(typeof(GenStep_FindPlayerStartSpot), "FindLargestContiguousOpenArea")]
            static class Patch_Find
            {
                static bool Prepare() => Wanted && Patch_Ask.TargetMethod() != null; static bool inside;
                static bool Prefix(GenStep_FindPlayerStartSpot __instance, Map __0, ref HashSet<IntVec3> __result)
                {
                    if (inside || Off || !Patch_Ask.done || __0.Size.y != 1) return true; var sw = Stopwatch.StartNew(); Find(__0); __result = stand; areas++; areaMs += sw.Elapsed.TotalMilliseconds;
                    if (Verify && size <= 1100000) { inside = true; try { compared++; var g = (HashSet<IntVec3>)AccessTools.Method(typeof(GenStep_FindPlayerStartSpot), "FindLargestContiguousOpenArea").Invoke(__instance, new object[] { __0 }); long mine = whole ? size : 0; if (g.Count != mine) { Wrong($"open ground: {mine} tiles, the game {g.Count}"); __result = g; } } finally { inside = false; } }
                    return false;
                }
            }
            // "is this tile in it?" is asked in one place only
            [HarmonyPatch]
            static class Patch_Ask
            {
                internal static bool done; internal static MethodBase TargetMethod() { foreach (var t in typeof(GenStep_FindPlayerStartSpot).GetNestedTypes(BindingFlags.NonPublic)) if (t.GetField("largestOpenArea", AccessTools.all) != null) foreach (var m in t.GetMethods(AccessTools.allDeclared)) if (m.Name.Contains("Validator") && m.GetParameters().Length == 1) return m; return null; }
                static bool Prepare() => Wanted && TargetMethod() != null;
                static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) { var ask = AccessTools.Method(typeof(HashSet<IntVec3>), "Contains", new[] { typeof(IntVec3) }); int n = 0; foreach (var c in code) { if (c.Calls(ask) && n++ == 0) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(OpenGround), nameof(Has)); } yield return c; } if (n != 1) throw new Exception("the search for a place to land looks different"); done = true; }
            }
            [HarmonyPatch(typeof(GenStep_FindPlayerStartSpot), nameof(GenStep_FindPlayerStartSpot.Generate))]
            static class Patch_Done { static void Finalizer() => bits = null; }

            static void Find(Map m) { w = m.Size.x; int h = m.Size.z; size = w * h; var e = m.edificeGrid.innerArray; whole = false; for (int i = 0; i < size; i++) if (e[i] == null) { whole = true; break; } areaTiles = whole ? size : 0; }
            struct Run { public int from, to, up; public long tiles; }
            // the largest piece of tiles that hang together over their sides; of two equally large ones the one whose first tile comes first, row by row
            internal static ulong[] Largest(int w, int h, Func<int, bool> open, out long most)
            {
                var rows = new List<Run>[h]; WorkScheduler.For(h, 16, (a, b) => { for (int z = a; z < b; z++) { var l = new List<Run>(); int i0 = z * w; for (int x = 0; x < w;) { if (!open(i0 + x)) { x++; continue; } int s = x; while (x < w && open(i0 + x)) x++; l.Add(new Run { from = s, to = x - 1 }); } rows[z] = l; } });
                int total = 0; var first = new int[h + 1]; for (int z = 0; z < h; z++) { first[z] = total; total += rows[z].Count; } first[h] = total; var runs = new Run[total]; for (int z = 0; z < h; z++) { rows[z].CopyTo(runs, first[z]); rows[z] = null; } for (int i = 0; i < total; i++) { runs[i].up = i; runs[i].tiles = runs[i].to - runs[i].from + 1; }
                int Root(int i) { while (runs[i].up != i) { runs[i].up = runs[runs[i].up].up; i = runs[i].up; } return i; }
                // the smaller number stays on top: it is the run with the piece's first tile
                for (int z = 1; z < h; z++) for (int a = first[z - 1], b = first[z]; a < first[z] && b < first[z + 1];) { if (runs[a].to >= runs[b].from && runs[b].to >= runs[a].from) { int p = Root(a), q = Root(b); if (p != q) { if (p > q) (p, q) = (q, p); runs[q].up = p; runs[p].tiles += runs[q].tiles; } } if (runs[a].to < runs[b].to) a++; else b++; }
                int best = -1; most = 0; for (int i = 0; i < total; i++) if (runs[i].up == i && runs[i].tiles > most) { most = runs[i].tiles; best = i; }
                var bits = new ulong[(w * h >> 6) + 1]; if (best >= 0) for (int z = 0; z < h; z++) for (int i = first[z]; i < first[z + 1]; i++) if (Root(i) == best) { int f = z * w + runs[i].from, t = z * w + runs[i].to; for (int j = f; j <= t;) { if ((j & 63) == 0 && j + 63 <= t) { bits[j >> 6] = ulong.MaxValue; j += 64; } else { bits[j >> 6] |= 1UL << (j & 63); j++; } } }
                return bits;
            }
        }

        // ------------------------------------------------------------------------------------------------------------
        // Limits of the game on wide maps, taken away. On maps up to 4,096 tiles wide nothing changes.
        // A border between two regions is found by a number made of its place: x + 4,096 * z. On wider maps two borders can have the same number and get mixed up.
        [HarmonyPatch]
        static class Patch_WideMaps
        {
            static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(RegionLinkDatabase), nameof(RegionLinkDatabase.LinkFrom)); yield return AccessTools.Method(typeof(RegionLink), nameof(RegionLink.UniqueHashCode)); }
            internal static ulong Number(ref EdgeSpan s) => (ulong)(uint)s.root.x + ((ulong)(uint)s.root.z << 20) + ((int)s.dir == 1 ? 1UL << 44 : 0UL) + (1UL << 48) * (ulong)s.length;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) { var from = AccessTools.Method(typeof(EdgeSpan), nameof(EdgeSpan.UniqueHashCode)); int n = 0; foreach (var c in code) { if (c.Calls(from)) { n++; c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(Patch_WideMaps), nameof(Number)); } yield return c; } if (n != 1) throw new Exception("the numbers of borders look different"); }
        }
        // A flood takes its time and divides it by its tiles. With more tiles than ticks that is 0, and every tick ends in an error. Then it moves by more than one tile at once instead.
        [HarmonyPatch(typeof(Flood), "Tick")]
        static class Patch_Floods
        {
            static int Pause(int ticks) => Math.Max(1, ticks); static readonly Action<Flood> spread = AccessTools.MethodDelegate<Action<Flood>>(AccessTools.Method(typeof(Flood), "SpreadFlood", Type.EmptyTypes)); static readonly MethodInfo whole = AccessTools.PropertyGetter(typeof(Flood), "MaxFloodDurationTicks");
            static void More(Flood f) { int most = (int)whole.Invoke(f, null), n = f.estimatedFloodedTiles <= most || most <= 0 ? 1 : Math.Min(64, (f.estimatedFloodedTiles + most - 1) / most); for (int i = 0; i < n && !f.noPossibleCell && !f.Destroyed; i++) spread(f); }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var pause = AccessTools.PropertyGetter(typeof(Flood), "ExpandIntervalTicks"); var one = AccessTools.Method(typeof(Flood), "SpreadFlood", Type.EmptyTypes); int a = 0, b = 0;
                foreach (var c in code) { if (c.Calls(one)) { b++; c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(Patch_Floods), nameof(More)); } yield return c; if (c.Calls(pause)) { a++; yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Patch_Floods), nameof(Pause))); } } if (a != 1 || b != 1) throw new Exception("a flood's tick looks different");
            }
        }
    }
}
