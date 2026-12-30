using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // Putting a loaded map together: placing its things and the steps after it, with the work shared out over the cores where the order doesn't matter.
    public static class LoadMap
    {
        public static double placeMs, costMs, regionMs, homeMs, gridMs, sinceMs; public static long placed, costs, costChanged, regions, regionThings, home, grids, checkedN, wrong; public static string Wrong = ""; public static bool Verify;
        public static void Zero() { placeMs = costMs = regionMs = homeMs = gridMs = 0; placed = costs = costChanged = regions = regionThings = home = grids = checkedN = wrong = 0; Wrong = ""; }
        public static string Report() => $"placing {placeMs:N0} ms; path costs of the whole map {costs:N0} times, {costMs:N0} ms ({costChanged:N0} tiles became open or closed); lists of {regions:N0} regions with {regionThings:N0} entries {regionMs:N0} ms; dirt in the home area {home:N0} times, {homeMs:N0} ms; new tile lists {grids:N0} times, {gridMs:N0} ms"
            + (checkedN > 0 ? $"; compared with the game's way {checkedN:N0}, wrong {wrong:N0}{Wrong}" : "");
        static bool Others(params MethodBase[] m) => Others(ModCompat.For.Anything, m); static bool Others(ModCompat.For what, params MethodBase[] m) => m.Any(x => x == null || ModCompat.Others(x, what));
        static void Differs(string w) { wrong++; if (Wrong == "") { Wrong = " (first: " + w + ")"; Log.Warning("[Gone to Plaid] Loading: " + w); } }

        // ---------------------------------------------------------------- placing
        // A thing that is wiped while everything is placed (dirt under a wall) leaves the map's list of all things; that list is closed up once at
        // the end instead of once for each. What is left has the same order.
        [HarmonyPatch(typeof(Map), nameof(Map.FinalizeLoading))]
        static class Patch_Place
        {
            static bool Prepare() => PlaidMod.Settings.speedLoadPieces;
            [HarmonyPriority(Priority.First)] static void Prefix(Map __instance) { Done(); clock.Restart(); if (LoadWork.Has(LoadWork.Placing)) entered = MapGenBulkDespawn.EnterLoading(__instance); }
            [HarmonyPriority(Priority.Last)] static Exception Finalizer(Exception __exception) { Done(); return __exception; }
        }
        [HarmonyPatch(typeof(Map), nameof(Map.FinalizeInit))]
        static class Patch_Placed { static bool Prepare() => PlaidMod.Settings.speedLoadPieces; [HarmonyPriority(Priority.First)] static void Prefix() { if (clock.IsRunning) { Done(); placeMs += clock.Elapsed.TotalMilliseconds; placed++; clock.Reset(); } } }
        [ThreadStatic] static bool entered; static readonly Stopwatch clock = new Stopwatch(); static void Done() { if (entered) { entered = false; MapGenBulkDespawn.Exit(true); } }

        // Placing something nobody can walk through copies the list of things on each of its tiles to look for pawns standing there. Nearly always there is none.
        static readonly List<Thing> nobody = new List<Thing>(0);
        public static List<Thing> Standing(IEnumerable<Thing> on) { if (on is List<Thing> l && nobody.Count == 0) { for (int i = 0; i < l.Count; i++) if (l[i] is Pawn) return l.ToList(); return nobody; } return on.ToList(); }
        [HarmonyPatch]
        static class Patch_Standing
        {
            static bool Prepare() => PlaidMod.Settings.speedLoadPieces;
            static MethodBase TargetMethod() => AccessTools.Method(typeof(GenSpawn), nameof(GenSpawn.Spawn), new[] { typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool) });
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                // the copy that is followed by the search for pawns: the last one, with "isinst Pawn" behind it
                var l = code.ToList(); int at = -1, n = 0; for (int i = 0; i < l.Count; i++) if (l[i].operand is MethodInfo m && m.DeclaringType == typeof(Enumerable) && m.Name == "ToList") { n++; at = i; }
                bool ok = n == 2 && l.Skip(at).Any(c => c.opcode == OpCodes.Isinst && Equals(c.operand, typeof(Pawn))) && !l.Take(at).Any(c => c.opcode == OpCodes.Isinst && Equals(c.operand, typeof(Pawn)));
                if (ok) l[at] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(LoadMap), nameof(Standing))) { labels = l[at].labels, blocks = l[at].blocks }; else Log.Warning("[Gone to Plaid] GenSpawn.Spawn looks different in this game version; left unchanged."); return l;
            }
        }

        // ---------------------------------------------------------------- one empty list for each tile
        // The game gives every tile a list with room for four things: 88 bytes a tile, also where nothing lies. Here an empty tile has no room (32 bytes), and the first thing gets room for one: 56 bytes less for an empty tile, 24 for one with a single thing.
        static void AddSmall(List<Thing> l, Thing t, ThingGrid g, IntVec3 c) { if (ReferenceEquals(l, nothing)) g.thingGrid[g.map.cellIndices.CellToIndex(c)] = l = new List<Thing>(1); if (l.Capacity == 0) l.Capacity = 1; l.Add(t); }
        // (a preview of a map puts hardly anything anywhere: all its tiles share one empty list, and a tile gets its own with the first thing)
        static readonly List<Thing> nothing = new List<Thing>(0); static bool shares;
        [HarmonyPatch(typeof(ThingGrid), "RegisterInCell")]
        static class Patch_First
        {
            static bool Prepare() => PlaidMod.Settings.speedLoadPieces;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var add = AccessTools.Method(typeof(List<Thing>), nameof(List<Thing>.Add)); int n = 0; var l = new List<CodeInstruction>(); foreach (var c in code) { if (c.Calls(add)) { n++; l.Add(new CodeInstruction(OpCodes.Ldarg_0) { labels = c.labels, blocks = c.blocks }); l.Add(new CodeInstruction(OpCodes.Ldarg_2)); l.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(LoadMap), nameof(AddSmall)))); } else l.Add(c); } shares = n == 1;
                if (n != 1) Log.Warning("[Gone to Plaid] ThingGrid.RegisterInCell looks different in this game version; lists of things grow the usual way."); return l;
            }
        }
        [HarmonyPatch(typeof(ThingGrid), MethodType.Constructor, typeof(Map))]
        static class Patch_Grid
        {
            static bool Prepare() => PlaidMod.Settings.speedLoadPieces;
            static bool Prefix(ThingGrid __instance, Map __0)
            {
                if (shares && ModCompat.Preview) { int k = __0.cellIndices.NumGridCells; __instance.map = __0; var e = new List<Thing>[k]; Array.Fill(e, nothing); __instance.thingGrid = e; PreviewRows.listsLeft += k; return false; }
                if (!LoadWork.Has(LoadWork.Setup)) return true; int n = __0.cellIndices.NumGridCells; if (n < 40000) return true; var sw = Stopwatch.StartNew(); __instance.map = __0; var g = new List<Thing>[n];
                WorkScheduler.For(n, 16384, (a, b) => { for (int i = a; i < b; i++) g[i] = new List<Thing>(); }); __instance.thingGrid = g; grids++; gridMs += sw.Elapsed.TotalMilliseconds; return false;
            }
        }

        // ---------------------------------------------------------------- path costs of the whole map
        // The game works them out tile by tile. The cost of a tile depends only on what is there, so the cores share the tiles; then the tiles that
        // became open or closed are told in the game's order.
        [HarmonyPatch(typeof(PathGrid), nameof(PathGrid.RecalculateAllPerceivedPathCosts))]
        static class Patch_Costs
        {
            static bool Prepare() => PlaidMod.Settings.speedLoadPieces;
            static bool others, looked;
            static bool Prefix(PathGrid __instance)
            {
                if (!LoadWork.Has(LoadWork.Setup)) return true; var m = __instance.map; int w = m.Size.x, h = m.Size.z, n = w * h; if (n < 40000 || __instance.dirty.IsCreated || m.Size.y != 1) return true;
                if (!looked) { looked = true; var t = typeof(PathGrid); others = Others(ModCompat.For.Costs, AccessTools.Method(t, "RecalcuateCellDirect"), AccessTools.Method(t, "CalculatedCostAt"), AccessTools.Method(t, "RecalculatePerceivedPathCostAt", new[] { typeof(IntVec3) }), AccessTools.Method(t, "RecalculatePerceivedPathCostAt", new[] { typeof(IntVec3), typeof(bool).MakeByRefType() }), AccessTools.Method(t, "NotifyCellDirtied"), AccessTools.Method(t, "RecalculateAllPerceivedPathCosts")); }
                if (others) return true;
                try
                {
                    var sw = Stopwatch.StartNew(); var p = __instance; var turned = new List<int>[h];
                    WorkScheduler.For(h, 8, (a, b) => { for (int z = a; z < b; z++) { List<int> l = null; for (int x = 0, i = z * w; x < w; x++, i++) { int c = p.CalculatedCostAt(new IntVec3(x, 0, z), true, IntVec3.Invalid, null); bool open = p.pathGrid[i] < 10000; if (p.pathGrid[i] != c) p.pathGrid[i] = c; if (open != c < 10000) (l ??= new List<int>()).Add(x); } turned[z] = l; } });
                    for (int z = 0; z < h; z++) if (turned[z] != null) foreach (int x in turned[z]) { p.NotifyCellDirtied(new IntVec3(x, 0, z)); costChanged++; }
                    if (Verify) for (int i = 0; i < n; i += 97) { checkedN++; var c = new IntVec3(i % w, 0, i / w); int want = p.CalculatedCostAt(c, true, IntVec3.Invalid, null); if (want != p.pathGrid[i]) Differs($"path cost at {c}: {p.pathGrid[i]}, the game {want}"); }
                    costs++; costMs += sw.Elapsed.TotalMilliseconds; return false;
                }
                catch (Exception e) { LoadWork.Fail(LoadWork.Setup, "path costs", e); return true; }
            }
        }

        // ---------------------------------------------------------------- dirt in the home area
        // The game asks every tile of the map; only the ones in the home area add anything to the empty list.
        [HarmonyPatch(typeof(ListerFilthInHomeArea), nameof(ListerFilthInHomeArea.RebuildAll))]
        static class Patch_Home
        {
            static bool Prepare() => PlaidMod.Settings.speedLoadPieces; static bool others, looked;
            static bool Prefix(ListerFilthInHomeArea __instance)
            {
                if (!LoadWork.Has(LoadWork.Setup)) return true; var m = __instance.map; if (!looked) { looked = true; others = Others(AccessTools.Method(typeof(ListerFilthInHomeArea), "Notify_HomeAreaChanged"), AccessTools.Method(typeof(ListerFilthInHomeArea), "RebuildAll")); } if (others || m?.areaManager == null || m.Size.y != 1) return true;
                var sw = Stopwatch.StartNew(); var l = __instance.filthInHomeArea; l.Clear(); var area = m.areaManager.Home; var grid = m.thingGrid.thingGrid; int n = grid.Length;
                for (int i = 0; i < n; i++) { if (!area[i]) continue; var on = grid[i]; for (int k = 0; k < on.Count; k++) if (on[k] is Filth f) l.Add(f); }
                if (Verify) { var mine = l.ToList(); l.Clear(); foreach (var c in m.AllCells) __instance.Notify_HomeAreaChanged(c); checkedN++; if (!mine.SequenceEqual(l)) Differs($"dirt in the home area: {mine.Count}, the game {l.Count}"); }
                home++; homeMs += sw.Elapsed.TotalMilliseconds; return false;
            }
        }

        // ---------------------------------------------------------------- the lists of things of every region
        // When the whole map is divided into regions, the game fills each region's lists as soon as the region is made: every tile in and around it, every
        // thing there, every region that thing touches. What ends up in a region's lists, and in which order, depends only on the region itself (whatever
        // touches it is found from its own tiles), so all of them can be filled afterwards, at the same time.
        static List<Region> later; static RegionMaker maker; static bool lookedR, othersR;
        [HarmonyPatch(typeof(RegionAndRoomUpdater), "RegenerateNewRegionsFromDirtyCells")]
        static class Patch_Regions
        {
            static bool Prepare() => PlaidMod.Settings.speedLoadPieces;
            [HarmonyPriority(Priority.First)]
            static void Prefix(RegionAndRoomUpdater __instance)
            {
                later = null; if (!LoadWork.Has(LoadWork.Setup)) return; var m = __instance.map; if (m.regionDirtyer.dirtyCells.Count < 40000) return;
                if (!lookedR) { lookedR = true; var t = typeof(RegionListersUpdater); othersR = Others(ModCompat.For.Regions, AccessTools.Method(t, "RegisterInRegions"), AccessTools.Method(t, "RegisterAllAt"), AccessTools.Method(t, "GetTouchableRegions"), AccessTools.Method(typeof(RegionMaker), "RegisterThingsInRegionListers"), AccessTools.Method(typeof(ListerThings), nameof(ListerThings.Add)), AccessTools.Method(typeof(ListerThings), nameof(ListerThings.EverListable))); }
                if (!othersR) { later = new List<Region>(8192); maker = m.regionMaker; }
            }
            // (first of all that comes after it, so everybody else already finds the lists filled)
            [HarmonyPriority(Priority.First)] static void Postfix(RegionAndRoomUpdater __instance) => Now(__instance);
            static Exception Finalizer(RegionAndRoomUpdater __instance, Exception __exception) { Now(__instance); return __exception; }
            static void Now(RegionAndRoomUpdater u) { var l = later; later = null; maker = null; if (l == null || l.Count == 0) return; var sw = Stopwatch.StartNew(); Fill(u.map, l); regionMs += sw.Elapsed.TotalMilliseconds; }
        }
        [HarmonyPatch(typeof(RegionMaker), "RegisterThingsInRegionListers")]
        static class Patch_Later { static bool Prepare() => PlaidMod.Settings.speedLoadPieces; [HarmonyPriority(Priority.First)] static bool Prefix(RegionMaker __instance) { if (later == null || !ReferenceEquals(maker, __instance)) return true; later.Add(__instance.newReg); return false; } }

        internal static string Steps = "";
        internal static void Fill(Map m, List<Region> all)
        {
            int n = all.Count; var things = new Thing[n][]; var sw = Stopwatch.StartNew(); double t1 = 0, t2 = 0;
            try
            {
                ThingRequestGroup.Everything.StoreInRegion(); var ever = new sbyte[DefDatabase<ThingDef>.DefCount + 1]; var defs = DefDatabase<ThingDef>.AllDefsListForReading; for (int i = 0; i < defs.Count; i++) if (defs[i].index < ever.Length) ever[defs[i].index] = (sbyte)(ListerThings.EverListable(defs[i], ListerThingsUse.Region) ? 1 : 0);
                WorkScheduler.For(n, 16, (a, b) => { var s = new Scratch(); for (int i = a; i < b; i++) things[i] = Of(m, all[i], ever, s); });
                t1 = sw.Elapsed.TotalMilliseconds; sw.Restart();
                // which lists a kind of thing goes into, looked up once for each kind
                var kinds = new HashSet<ThingDef>(); foreach (var t in things) { ThingDef was = null; foreach (var x in t) if (!ReferenceEquals(x.def, was)) { was = x.def; kinds.Add(was); } } var into = new Dictionary<ThingDef, int[]>(kinds.Count); foreach (var d in kinds) { var g = new List<int>(); foreach (var x in ThingListGroupHelper.AllGroups) if (Includes(x, d)) g.Add((int)x); into[d] = g.ToArray(); }
                t2 = sw.Elapsed.TotalMilliseconds; sw.Restart(); int defCount = DefDatabase<ThingDef>.DefCount + 1, groups = ThingListGroupHelper.AllGroups.Length; var listed = new ListerThings[n]; for (int i = 0; i < n; i++) listed[i] = all[i].ListerThings;
                WorkScheduler.For(n, 16, (a, b) => { var s = new Counts { seen = new int[defCount], perGroup = new int[groups] }; for (int i = a; i < b; i++) Put(listed[i], things[i], into, s); }); Steps = $"found in {t1:0.0} ms, kinds {t2:0.0}, filled {sw.Elapsed.TotalMilliseconds:0.0}";
            }
            catch (Exception e)
            {
                // the game's own way for every region that has nothing yet
                LoadWork.Fail(LoadWork.Setup, "the lists of the regions", e); foreach (var r in all) { var l = r.ListerThings; l.Clear(); m.regionMaker.newReg = r; m.regionMaker.RegisterThingsInRegionListers(); } return;
            }
            RegionItems.Forget(); UnspawnedPawnsMemo.Bump(); for (int i = 0; i < n; i++) { regionThings += things[i].Length; foreach (var t in things[i]) if (t is Pawn) Benchmark.PawnStates.ListChanged(all[i].ListerThings, t, false); } regions += n;
            if (Verify) for (int i = 0; i < n; i += 7) Same(m, all[i]);
        }
        // the game's own lists for one region, next to these
        static void Same(Map m, Region r)
        {
            checkedN++; var mine = r.ListerThings; var game = new ListerThings(ListerThingsUse.Region); var own = AccessTools.Field(typeof(Region), "listerThings"); own.SetValue(r, game); try { m.regionMaker.newReg = r; m.regionMaker.RegisterThingsInRegionListers(); } finally { own.SetValue(r, mine); }
            string d = Compare(game, mine); if (d != "") Differs("the lists of region " + r.id + ": " + d);
        }
        internal static string Compare(ListerThings a, ListerThings b)
        {
            if (!a.listsByDef.Keys.SequenceEqual(b.listsByDef.Keys)) return "other kinds of things"; foreach (var k in a.listsByDef) if (!k.Value.SequenceEqual(b.listsByDef[k.Key])) return "other " + k.Key.defName; if (!a.haulSources.SequenceEqual(b.haulSources)) return "other sources";
            for (int g = 0; g < a.listsByGroup.Length; g++) { var x = a.listsByGroup[g]; var y = b.listsByGroup[g]; if ((x == null) != (y == null) || x != null && !x.SequenceEqual(y)) return "another list for " + (ThingRequestGroup)g; if (a.stateHashByGroup[g] != b.stateHashByGroup[g]) return "another count of changes for " + (ThingRequestGroup)g; } return "";
        }
        static bool Includes(ThingRequestGroup g, ThingDef d) => g.StoreInRegion() && ThingListGroupHelper.Includes(g, d);
        sealed class Scratch { public List<Thing> found = new List<Thing>(512), large = new List<Thing>(); }
        sealed class Counts { public int[] seen, perGroup; public List<ThingDef> kinds = new List<ThingDef>(); }
        static readonly Thing[] none = new Thing[0];
        // everything that belongs into the lists of region r, in the order the game finds it
        static Thing[] Of(Map m, Region r, sbyte[] ever, Scratch s)
        {
            if (!r.type.Passable()) return none; var g = m.regionGrid.regionGrid; var grid = m.thingGrid.thingGrid; int w = m.Size.x, h = m.Size.z; var e = r.extentsClose; int x0 = Math.Max(0, e.minX - 1), x1 = Math.Min(w - 1, e.maxX + 1), z0 = Math.Max(0, e.minZ - 1), z1 = Math.Min(h - 1, e.maxZ + 1); var f = s.found; f.Clear(); s.large.Clear();
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    int i = z * w + x; var on = grid[i]; if (on.Count == 0) continue; bool here = ReferenceEquals(g[i], r);
                    if (!here) { bool near = false; for (int dz = -1; dz <= 1 && !near; dz++) { int zz = z + dz; if ((uint)zz >= (uint)h) continue; for (int dx = -1; dx <= 1; dx++) { int xx = x + dx; if ((uint)xx < (uint)w && ReferenceEquals(g[zz * w + xx], r)) { near = true; break; } } } if (!near) continue; }
                    for (int k = 0; k < on.Count; k++)
                    {
                        var t = on[k]; var d = t.def; if (ever[d.index] == 0) continue; bool one = d.size.x == 1 && d.size.z == 1; if (one && here && t.positionInt.x == x && t.positionInt.z == z) { f.Add(t); continue; }
                        if (!one || t.positionInt.x != x || t.positionInt.z != z) { if (s.large.Contains(t)) continue; s.large.Add(t); }
                        if (Touches(m, r, t, g, w, h)) f.Add(t);
                    }
                }
            return f.Count == 0 ? none : f.ToArray();
        }
        // RegionListersUpdater.GetTouchableRegions, for one region
        static bool Touches(Map m, Region r, Thing t, Region[] g, int w, int h)
        {
            var o = t.OccupiedRect(); for (int z = Math.Max(0, o.minZ); z <= o.maxZ && z < h; z++) for (int x = Math.Max(0, o.minX); x <= o.maxX && x < w; x++) if (ReferenceEquals(g[z * w + x], r)) return true;
            for (int z = Math.Max(0, o.minZ - 1); z <= o.maxZ + 1 && z < h; z++) for (int x = Math.Max(0, o.minX - 1); x <= o.maxX + 1 && x < w; x++) if (ReferenceEquals(g[z * w + x], r) && ReachabilityImmediate.CanReachImmediate(new IntVec3(x, 0, z), t, m, PathEndMode.Touch, null)) return true; return false;
        }
        // what ListerThings.Add does with each of them
        static void Put(ListerThings l, Thing[] all, Dictionary<ThingDef, int[]> into, Counts c)
        {
            if (all.Length == 0) return; var seen = c.seen; var perGroup = c.perGroup; var kinds = c.kinds; kinds.Clear(); foreach (var t in all) if (seen[t.def.index]++ == 0) kinds.Add(t.def);
            foreach (var d in kinds) { int more = seen[d.index]; seen[d.index] = 0; if (!l.listsByDef.TryGetValue(d, out var x)) l.listsByDef.Add(d, new List<Thing>(more)); else x.EnsureCapacity(x.Count + more); foreach (int g in into[d]) perGroup[g] += more; }
            for (int g = 0; g < perGroup.Length; g++) if (perGroup[g] > 0) { var x = l.listsByGroup[g]; if (x == null) { l.listsByGroup[g] = new List<Thing>(perGroup[g]); l.stateHashByGroup[g] = 0; } else x.EnsureCapacity(x.Count + perGroup[g]); l.stateHashByGroup[g] += perGroup[g]; perGroup[g] = 0; }
            ThingDef was = null; List<Thing> own = null; int[] gs = null; foreach (var t in all) { if (!ReferenceEquals(t.def, was)) { was = t.def; own = l.listsByDef[was]; gs = into[was]; } own.Add(t); if (t is IHaulSource s) l.haulSources.Add(s); for (int k = 0; k < gs.Length; k++) l.listsByGroup[gs[k]].Add(t); l.thingListChangedCallbacks?.onThingAdded?.Invoke(t); }
        }
    }
}
