using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Areas and rooms while a map is made. The game works them out completely three times (on a 3000 x 3000 map 2.7 seconds each), and in between brings
    // them up to date for every single insect hive and every bed that is put down, because those want to know which room they are in: 5 seconds more.
    // Once they are there, every change is told to the game anyway. So only the first time is for the whole map, after that only what changed is worked out
    // again; and hives and beds get their answer when the map is ready. A hive then counts the hives that were there before it, as it would have done.
    public static class RoomsOnce
    {
        static Map map; static bool ready; static readonly List<CompSpawnerHives> hives = new List<CompSpawnerHives>(); static readonly List<Building_Bed> beds = new List<Building_Bed>(); static int upTo = -1;
        public static long whole, changes, hivesLater, bedsLater, compared, wrong; public static double wholeMs, changesMs, laterMs; public static string firstWrong = "";
        static bool Wanted => (PlaidMod.Settings.speedLoadPieces || PlaidMod.Settings.speedMaking); static bool Now(Map m) => map != null && !ready && ReferenceEquals(m, map);
        public static void Zero() { whole = changes = hivesLater = bedsLater = compared = wrong = 0; wholeMs = changesMs = laterMs = 0; firstWrong = ""; }
        internal static void Begin(Map m) { Clear(); if (!Making.Off) map = m; } internal static void Clear() { map = null; ready = false; hives.Clear(); beds.Clear(); upTo = -1; }
        public static string Report() => $"areas and rooms: worked out for the whole map {whole} times ({wholeMs:0} ms), only what changed {changes} times ({changesMs:0} ms); told when the map was ready: {hivesLater} hives, {bedsLater} beds ({laterMs:0} ms){(compared == 0 ? "" : $"; compared with the whole map worked out again: {compared:N0} tiles, wrong {wrong}{firstWrong}")}";

        [HarmonyPatch(typeof(RegionAndRoomUpdater), nameof(RegionAndRoomUpdater.RebuildAllRegionsAndRooms))]
        static class Patch_All
        {
            static bool inside; static bool Prepare() => Wanted;
            static bool Prefix(RegionAndRoomUpdater __instance, out long __state)
            {
                __state = 0; var u = __instance; if (map == null || inside || !ReferenceEquals(u.map, map)) return true; if (!u.initialized || u.working || !u.Enabled) { __state = Stopwatch.GetTimestamp(); return true; }
                var w = Stopwatch.StartNew(); map.TemperatureVacuumCache.ResetTemperatureCache(); u.TryRebuildDirtyRegionsAndRooms(); changes++; changesMs += w.Elapsed.TotalMilliseconds;
                if (Making.Verify) { inside = true; try { Compare(u); } finally { inside = false; } } return false;
            }
            static void Postfix(long __state) { if (__state == 0) return; whole++; wholeMs += (Stopwatch.GetTimestamp() - __state) * 1e3 / Stopwatch.Frequency; }
        }

        // the benchmark: are the areas, the rooms and what lies in them the same as if everything were worked out again?
        static void Compare(RegionAndRoomUpdater u)
        {
            var g = map.regionGrid.regionGrid; int n = g.Length; var area = new Region[n]; var room = new Room[n]; var things = new Dictionary<Region, (int all, int groups, bool outside, RegionType type, int links)>(); Array.Copy(g, area, n); for (int i = 0; i < n; i++) { var r = area[i]; if (r == null || !r.valid) { area[i] = null; continue; } room[i] = r.Room; if (!things.ContainsKey(r)) things[r] = Of(r); }
            u.RebuildAllRegionsAndRooms(); var one = new Dictionary<Region, Region>(); var back = new Dictionary<Region, Region>(); var rooms = new Dictionary<Room, Room>(); var roomsBack = new Dictionary<Room, Room>(); g = map.regionGrid.regionGrid; int w = map.Size.x; void Bad(int i, string s) { if (wrong++ == 0) firstWrong = $" tile {i % w}, {i / w}: {s}"; }
            for (int i = 0; i < n; i++)
            {
                compared++; var a = area[i]; var b = g[i]; if (b != null && !b.valid) b = null; if ((a == null) != (b == null)) { Bad(i, a == null ? "no area here" : "an area too many"); continue; } if (a == null) continue; if (!one.TryGetValue(a, out var x)) { one[a] = b; var p = things[a]; var q = Of(b); if (p != q) Bad(i, $"the area holds {p}, it should be {q}"); } else if (!ReferenceEquals(x, b)) { Bad(i, "the area is cut up differently"); continue; } if (!back.TryGetValue(b, out x)) back[b] = a; else if (!ReferenceEquals(x, a)) { Bad(i, "the area is cut up differently"); continue; }
                var ra = room[i]; var rb = b.Room; if ((ra == null) != (rb == null)) { Bad(i, "room or no room"); continue; } if (ra == null) continue; if (!rooms.TryGetValue(ra, out var y)) rooms[ra] = rb; else if (!ReferenceEquals(y, rb)) { Bad(i, "another room"); continue; } if (!roomsBack.TryGetValue(rb, out y)) roomsBack[rb] = ra; else if (!ReferenceEquals(y, ra)) Bad(i, "another room");
            }
            (int, int, bool, RegionType, int) Of(Region r) { int all = 0, gr = 0; foreach (var kv in r.ListerThings.listsByDef) all += kv.Value.Count * (kv.Key.index + 1); foreach (var l in r.ListerThings.listsByGroup) if (l != null) gr += l.Count; return (all, gr, r.touchesMapEdge, r.type, r.links.Count); }
        }

        // ---------------------------------------------------------------- hives and beds: later
        [HarmonyPatch(typeof(CompSpawnerHives), nameof(CompSpawnerHives.CalculateNextHiveSpawnTick))]
        static class Patch_Hive { static bool Prepare() => Wanted; static bool Prefix(CompSpawnerHives __instance) { if (!Now(__instance.parent?.Map)) return true; hives.Add(__instance); __instance.nextHiveSpawnTick = int.MaxValue; return false; } }
        // which hives are near: only those that were there already
        [HarmonyPatch]
        static class Patch_Near
        {
            internal static MethodBase TargetMethod() => typeof(CompSpawnerHives).GetNestedTypes(BindingFlags.NonPublic).SelectMany(t => AccessTools.GetDeclaredMethods(t)).FirstOrDefault(m => m.Name.Contains("CalculateNextHiveSpawnTick") && m.ReturnType == typeof(bool) && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(Thing));
            static bool Prepare() => Wanted && TargetMethod() != null; static void Postfix(Thing __0, ref bool __result) { if (upTo >= 0 && __result && __0.thingIDNumber > upTo) __result = false; }
        }
        [HarmonyPatch(typeof(Building_Bed), nameof(Building_Bed.SpawnSetup))]
        static class Patch_Bed
        {
            static bool Prepare() => Wanted;
            static District Where(Building_Bed b, RegionType types) { if (!Now(b.Map) || b.ForPrisoners || beds.Any(x => x.ForPrisoners)) return b.GetDistrict(types); beds.Add(b); return null; }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); int n = 0; foreach (var c in l) if (c.operand is MethodInfo m && m.Name == "GetDistrict" && m.DeclaringType == typeof(RegionAndRoomQuery) && m.GetParameters()[0].ParameterType == typeof(Thing)) n++;
                if (n != 1) { Log.Warning("[Gone to Plaid] Building_Bed.SpawnSetup looks different in this game version; left unchanged."); return l; } foreach (var c in l) if (c.operand is MethodInfo m && m.Name == "GetDistrict" && m.DeclaringType == typeof(RegionAndRoomQuery)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(Patch_Bed), nameof(Where)); } return l;
            }
        }

        [HarmonyPatch(typeof(Map), nameof(Map.FinalizeInit))]
        static class Patch_Ready
        {
            static bool Prepare() => Wanted;
            [HarmonyPriority(Priority.First)]
            static void Postfix(Map __instance)
            {
                if (!Now(__instance)) return; ready = true; var w = Stopwatch.StartNew(); foreach (var b in beds) if (b.Spawned && ReferenceEquals(b.Map, map)) try { bedsLater++; var d = b.GetDistrict(RegionType.Set_Passable); if (d != null) { d.Notify_RoomShapeOrContainedBedsChanged(); d.Room.Notify_RoomShapeChanged(); } } catch (Exception e) { Log.Warning("[Gone to Plaid] A bed on the new map: " + e); }
                foreach (var h in hives) if (h.parent != null && h.parent.Spawned && ReferenceEquals(h.parent.Map, map)) try { hivesLater++; upTo = h.parent.thingIDNumber; h.CalculateNextHiveSpawnTick(); } catch (Exception e) { Log.Warning("[Gone to Plaid] A hive on the new map: " + e); } finally { upTo = -1; } laterMs += w.Elapsed.TotalMilliseconds; Clear();
            }
        }
        [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateMap))]
        static class Patch_End { static bool Prepare() => Wanted; static Exception Finalizer(Exception __exception) { Clear(); return __exception; } }
    }
}
