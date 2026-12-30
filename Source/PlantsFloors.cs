using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Wild plants of a new map with floors (As above, So below II). All its floors lie in one tall map, one behind the other, and when the plants come only the ground floor is there yet. That mod lets nothing grow elsewhere, and lets
    // the game count tiles, plants and areas of this one floor only. Here the ground floor is taken as the whole map: the same tiles, the same counts, and areas that reach over its edge count with the part that lies on it.
    // The plants of such a map took the game 42 seconds.
    public static unsafe partial class PlantsFast
    {
        static bool floors; static CellRect floor; static object floorBook; public static long floorMaps;
        static int floorsKnown; static Func<Map, object> bookOf; static Func<Map, WildPlantSpawner, CellRect> floorRect; static Func<Region, bool, WildPlantSpawner, float> floorWant; static Func<Region, WildPlantSpawner, int> floorCells; static Func<ListerThings, ThingRequestGroup, WildPlantSpawner, int> floorCount; static MethodInfo tally; static Func<MapCellsInRandomOrder, int, WildPlantSpawner, IntVec3> floorCell; static FieldInfo pendingLayout; static MethodInfo pendingRect; static AccessTools.FieldRef<bool> oneFloor, dressing; static Func<bool> dressingNow;
        // the functions of that mod this is made after
        static readonly (string type, string name, ulong code)[] floorCode = { ("ABFloorPlants", "ReadFloor", 0xa3a6e9c091bb107d), ("ABFloorPlants", "WholeMap", 0x68530e36ce9676e4), ("ABFloorPlants", "InBounds", 0x210fa73d430dac97), ("ABFloorPlants", "TryCut", 0x37254ec3a56616fb), ("ABFloorPlants", "BaseDesired", 0xb63d24d727d4c4ca), ("ABFloorPlants", "CellCount", 0x2f5775d3e7a6203a), ("ABFloorPlants", "Traverse", 0xb39b26cb308db316), ("ABFloorPlants", "CountInGroup", 0x17f828122cf592a6), ("ABFloorPlants", "CountOfDef", 0x8489335f86b55ea8), ("ABFloorPlants", "Count", 0x9dc82bed02345138), ("ABFloorPlants", "RandomCell", 0x8caa71536557d458), ("ABFloorPlants", "TryFloor", 0x38cd762fdce74eb9), ("ABBandedGeneration+Patch_WildPlantSpawner_ABSkipDoomedBands", "Prefix", 0x6aa15ec2d55ce76d), ("Patch_Plant_ABCountSpawn", "Postfix", 0x8aad3bbec354df1d) };
        internal static bool FloorsKnown()
        {
            if (floorsKnown != 0) return floorsKnown > 0; floorsKnown = -1; Type T(string n) => AccessTools.TypeByName("AsAboveSoBelow." + n) ?? throw new Exception("no " + n); if (AccessTools.TypeByName("AsAboveSoBelow.ABFloorPlants") == null) { floorsKnown = 1; return true; }
            try
            {
                foreach (var (t, n, code) in floorCode) { var m = AccessTools.GetDeclaredMethods(T(t)).Single(x => x.Name == n); if (code != 0 && IslandsFast.Print(m) != code) throw new Exception("As above, So below II: " + n + " looks different"); }
                var F = T("ABFloorPlants"); MethodInfo M(string n) => AccessTools.DeclaredMethod(F, n) ?? throw new Exception("no " + n); var of = M("For"); bookOf = m => of.Invoke(null, new object[] { m }); floorRect = AccessTools.MethodDelegate<Func<Map, WildPlantSpawner, CellRect>>(M("WholeMap")); floorWant = AccessTools.MethodDelegate<Func<Region, bool, WildPlantSpawner, float>>(M("BaseDesired")); floorCells = AccessTools.MethodDelegate<Func<Region, WildPlantSpawner, int>>(M("CellCount")); floorCount = AccessTools.MethodDelegate<Func<ListerThings, ThingRequestGroup, WildPlantSpawner, int>>(M("CountInGroup")); tally = M("Count"); floorCell = AccessTools.MethodDelegate<Func<MapCellsInRandomOrder, int, WildPlantSpawner, IntVec3>>(M("RandomCell"));
                var G = T("ABBandedGeneration"); pendingLayout = AccessTools.DeclaredField(G, "pending") ?? throw new Exception("no pending"); pendingRect = AccessTools.DeclaredMethod(G, "TryPendingSurfaceRect") ?? throw new Exception("no TryPendingSurfaceRect"); oneFloor = AccessTools.StaticFieldRefAccess<bool>(AccessTools.DeclaredField(T("ABBandScope"), "Active") ?? throw new Exception("no Active"));
                var d = AccessTools.DeclaredField(T("ABBandDressing"), "Active"); if (d != null) { var r = AccessTools.StaticFieldRefAccess<bool>(d); dressingNow = () => r(); } else dressingNow = AccessTools.MethodDelegate<Func<bool>>(AccessTools.PropertyGetter(T("ABBandDressing"), "Active") ?? throw new Exception("no ABBandDressing.Active")); floorsKnown = 1;
            }
            catch (Exception e) { floorWhy = (e.InnerException ?? e).Message; } return floorsKnown > 0;
        }
        internal static string floorWhy = ""; internal static bool OnOneFloor => FloorsKnown() ? oneFloor != null && oneFloor() : AccessTools.TypeByName("AsAboveSoBelow.ABBandScope") != null;
        // how many rows of tiles belong to one floor; 0 for a map without floors
        static int slotKnown; static Func<Map, object> compOf; static MethodInfo slotGet, bandedGet; static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Map, object> slots = new System.Runtime.CompilerServices.ConditionalWeakTable<Map, object>(); static int slotFrame;
        internal static int SlotOf(Map m)
        {
            if (slotKnown == 0) { slotKnown = -1; try { var b = AccessTools.TypeByName("AsAboveSoBelow.ABBands"); var c = AccessTools.TypeByName("AsAboveSoBelow.ABBandMap"); if (b != null && c != null) { var of = AccessTools.DeclaredMethod(b, "CompOf"); compOf = AccessTools.MethodDelegate<Func<Map, object>>(of); slotGet = AccessTools.PropertyGetter(c, "Slot"); bandedGet = AccessTools.PropertyGetter(c, "Banded"); slotKnown = 1; } } catch { } } if (slotKnown < 0 || m == null) return 0;
            int now = UnityEngine.Time.frameCount / 600; if (now != slotFrame) { slotFrame = now; slots.Clear(); } if (slots.TryGetValue(m, out var o)) return (int)o; int s = 0; try { var c = compOf(m); if (c != null && (bool)bandedGet.Invoke(c, null)) s = (int)slotGet.Invoke(c, null); } catch { } slots.AddOrUpdate(m, s); return s;
        }
        // which part of the map plants are put on; false: this is something only that mod knows how to do
        static bool FloorOf(Map m)
        {
            floors = false; floorBook = null; floor = new CellRect(0, 0, m.Size.x, m.Size.z); if (dress) { floor = dressed; floorBook = bookOf(m); floors = true; return floorBook != null; } if (bookOf == null) return true; if (oneFloor()) { why = "one floor is worked on alone"; return false; } var book = bookOf(m); var a = new object[] { m, default(CellRect), 0 }; bool waiting = pendingLayout.GetValue(null) != null && (bool)pendingRect.Invoke(null, a); if (book == null) { if (!waiting) return true; why = "its book of floors is missing"; return false; }
            if (!waiting || dressingNow()) { why = "the floors are there already"; return false; } var r = floorRect(m, m.wildPlantSpawner);
            if (r != (CellRect)a[1] || r.minX != 0 || r.maxX != m.Size.x - 1 || r.minZ < 0 || r.maxZ >= m.Size.z) { why = "the ground floor is another one"; return false; } if (floorCount(m.listerThings, Plants, m.wildPlantSpawner) != m.listerThings.ThingsInGroup(Plants).Count) { why = "there are plants on other floors"; return false; }
            floor = r; floors = true; floorBook = book; floorMaps++; return true;
        }
        // a floor whose plants take their turn (WildGrowth)
        internal static bool FloorTick(Map m, WildPlantSpawner s, out CellRect on) { on = new CellRect(0, 0, m.Size.x, m.Size.z); if (SlotOf(m) <= 0 || !FloorsKnown() || floorRect == null || bookOf(m) == null) return false; on = floorRect(m, s); return on.minX == 0 && on.Width == m.Size.x && on.minZ >= 0 && on.maxZ < m.Size.z && on.Height < m.Size.z; }
        internal static IntVec3 FloorCell(MapCellsInRandomOrder o, int i, WildPlantSpawner s) => floorCell(o, i, s);
        // that mod keeps count of the plants on each floor; the ones that came all at once are added here
        static void Tally(List<Thing> all, int from, int n) { if (!floors || floorBook == null) return; var one = AccessTools.MethodDelegate<Action<Thing, int>>(tally, floorBook); for (int i = from; i < from + n; i++) one(all[i], 1); }
        static int PlantsNow() => dress ? floorCount(map.listerThings, Plants, spawner) : map.listerThings.ThingsInGroup(Plants).Count;
        static int PlantsNow(ThingDef d) => dress ? floorKind(map.listerThings, d, spawner) : map.listerThings.ThingsOfDef(d).Count;

        // ---------------------------------------------------------------- the other floors
        // That mod plants them one after the other while it furnishes them (ABBandDressing.DressFlora), with the game's own loop: how many plants the floor should have, all its tiles in shuffled order, and for each the game's question
        // what can grow there. On a floor of 1300 x 1300 that took up to two minutes. Here it is done like the ground floor.
        static bool dress; static CellRect dressed; public static long dressFloors, dressPlants, dressLeft; public static double dressMs; public static string dressWhy = ""; static bool floraLooked; static MethodInfo flora;
        static Func<ListerThings, ThingDef, WildPlantSpawner, int> floorKind; static Func<Map, WildPlantSpawner, bool> floorMixed; static FieldInfo floraMap, floraBands, floraBand, floraSky, floraPlaced; static Func<float> skyDensity; static MethodInfo rectOfBand; static TerrainDef air;
        static readonly (string type, string name, ulong code)[] floraCode = { ("ABBandDressing", "DressFlora", 0x3418fbffc4d04ba3), ("ABBandDressing+<>c__DisplayClass17_0", "<DressFlora>b__0", 0x260adf9544923fd0) };
        internal static void PutInFlora(Harmony h)
        {
            if (flora != null && Harmony.GetPatchInfo(flora)?.Owners.Contains(h.Id) != true) floraLooked = false; if (floraLooked || AccessTools.TypeByName("AsAboveSoBelow.ABBandDressing") == null) return; floraLooked = true; dressWhy = "";
            try
            {
                if (!FloorsKnown()) { dressWhy = floorWhy; return; } Type T(string n) => AccessTools.TypeByName("AsAboveSoBelow." + n) ?? throw new Exception("no " + n);
                foreach (var (t, n, code) in floraCode) { var m = AccessTools.GetDeclaredMethods(T(t)).Single(x => x.Name == n); if (code != 0 && IslandsFast.Print(m) != code) throw new Exception("As above, So below II: " + n + " looks different"); flora = m; }
                var c = flora.DeclaringType; FieldInfo F(string n) => AccessTools.Field(c, n) ?? throw new Exception("no " + n); floraMap = F("map"); floraBands = F("bands"); floraBand = F("band"); floraSky = F("sky"); floraPlaced = F("placed"); var P = T("ABFloorPlants"); floorKind = AccessTools.MethodDelegate<Func<ListerThings, ThingDef, WildPlantSpawner, int>>(AccessTools.DeclaredMethod(P, "CountOfDef")); floorMixed = AccessTools.MethodDelegate<Func<Map, WildPlantSpawner, bool>>(AccessTools.DeclaredMethod(P, "IsMixedBiome"));
                rectOfBand = AccessTools.DeclaredMethod(T("ABBandMap"), "RectOfBand") ?? throw new Exception("no RectOfBand"); var set = AccessTools.PropertyGetter(T("ABMod"), "Settings") ?? throw new Exception("no settings"); var dens = AccessTools.Field(T("ABSettings"), "skyVegetationDensity") ?? throw new Exception("no skyVegetationDensity"); skyDensity = () => { var s = set.Invoke(null, null); return s == null ? 1f : (float)dens.GetValue(s); };
                air = AccessTools.Field(T("ABDefOf"), "AB_OpenAir")?.GetValue(null) as TerrainDef; h.Patch(flora, prefix: new HarmonyMethod(typeof(PlantsFast), nameof(Flora)) { priority = Priority.Last }); var all = AccessTools.DeclaredMethod(T("ABBandDressing"), "Dress"); if (all != null) h.Patch(all, prefix: new HarmonyMethod(typeof(PlantsFast), nameof(DressBegins)), finalizer: new HarmonyMethod(typeof(PlantsFast), nameof(DressEnds)));
            }
            catch (Exception e) { dressWhy = (e.InnerException ?? e).Message; flora = null; Log.Warning("[Gone to Plaid] Plants on other floors: " + dressWhy + ". They grow the long way."); }
        }
        static void DressBegins(out (int, long) __state) => __state = MapTimes.Mark(); static void DressEnds((int, long) __state) => MapTimes.Since("other floors furnished", __state);
        static bool Flora(object __instance, WildPlantSpawner __0, bool __runOriginal)
        {
            if (!__runOriginal || Off || !MapWork.Has(MapWork.Making) || PlantsFast.map != null || !PlaidMod.Settings.speedPlantClusters || !PlaidMod.Settings.speedPlantsAhead || !FloorsKnown()) return true;
            var m = (Map)floraMap.GetValue(__instance); var s = __0; if (m == null || s == null || !ReferenceEquals(m.wildPlantSpawner, s) || oneFloor()) return true; float factor = s.CurrentPlantDensityFactor; if ((bool)floraSky.GetValue(__instance)) factor *= Mathf.Clamp(skyDensity(), 0f, 2f); if (!(factor > 0f)) return true;
            var r = (CellRect)rectOfBand.Invoke(floraBands.GetValue(__instance), new[] { floraBand.GetValue(__instance) }); if (r != floorRect(m, s) || r.minX != 0 || r.maxX != m.Size.x - 1 || r.minZ < 0 || r.maxZ >= m.Size.z) { dressLeft++; dressWhy = "a floor of another shape"; return true; }
            var sw = Stopwatch.StartNew(); dressed = r; dress = true;
            try
            {
                try { Begin(m); } catch (Exception e) { Stop("it didn't start"); MapWork.Fail("placing plants of another floor the quick way", e); } if (PlantsFast.map == null) { dressLeft++; dressWhy = why; return true; }
                try
                {
                    float whole = 0f; for (int z = r.minZ; z <= r.maxZ; z++) for (int x = r.minX; x <= r.maxX; x++) whole += s.GetDesiredPlantsCountAt(new IntVec3(x, 0, z), factor);
                    int before = floorCount(m.listerThings, Plants, s); ulong lots = Rand.StateCompressed; if (Making.Off || !InWaves(m, factor, whole)) { Rand.StateCompressed = lots; Shuffled(m, s, r, factor, whole); }
                    int came = floorCount(m.listerThings, Plants, s) - before; floraPlaced.SetValue(__instance, (int)floraPlaced.GetValue(__instance) + came); dressFloors++; dressPlants += came; return false;
                }
                finally { Stop(""); }
            }
            finally { dress = false; dressMs += sw.Elapsed.TotalMilliseconds; MapTimes.Also("plants of other floors", sw.Elapsed.TotalMilliseconds); }
        }
        // that mod's loop, tile after tile (floors where hardly anything grows)
        static void Shuffled(Map m, WildPlantSpawner s, CellRect r, float factor, float whole)
        {
            var l = r.Cells.ToList(); GenList.Shuffle(l); bool pass = !Optimizations.OthersPatch(AccessTools.PropertyGetter(typeof(Rand), nameof(Rand.Value))) && !Optimizations.OthersPatch(AccessTools.Method(typeof(Rand), nameof(Rand.Chance))); var tg = m.terrainGrid;
            for (int i = 0; i < l.Count; i++)
            {
                var c = l[i]; if (pass && open != null && (open[c.z * row + (c.x >> 6)] >> (c.x & 63) & 1) == 0) { Rand.iterations++; shut++; continue; }
                if (Rand.Chance(0.001f) || ReferenceEquals(tg.TerrainAt(c), air)) continue; long a = seenList, b = seenGrid; bool came = Copy.Check(s, c, factor, whole, true); if (came && PlantsFast.map != null && (a == seenList || b == seenGrid)) { counted = false; Stop("the game's own lists were filled without a word"); }
            }
        }
        static string Dressed() => dressFloors + dressLeft == 0 ? dressWhy == "" ? "" : "; plants on other floors: " + dressWhy : $"; other floors planted {dressFloors:N0} ({dressPlants:N0} plants, {dressMs:0} ms{(dressLeft > 0 ? $", {dressLeft:N0} the long way: {dressWhy}" : "")})";
        static IntVec3 FloorSize(Map m) => floors ? new IntVec3(floor.Width, m.Size.y, floor.Height) : m.Size;
    }
}
