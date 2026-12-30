using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // Putting all wild plants of a new map down at once. The game puts one thing down after the other, and each of them goes by some twenty places that want
    // to know: the lists of the map and of its areas, the tile itself, what walking there costs, cover, who gets a turn when. Here the plants are made on
    // all cores, and each of those places gets all of them in one go. What a plant is and where it is listed is the same as when the game does it.
    public static unsafe partial class PlantsFast
    {
        internal static List<Thing> InnerOf(ThingOwner<Thing> o) => innerOf(o); static readonly AccessTools.FieldRef<ThingOwner<Thing>, List<Thing>> innerOf = AccessTools.FieldRefAccess<ThingOwner<Thing>, List<Thing>>("innerList"); static readonly AccessTools.FieldRef<MapEvents, Action<Thing>> cameOf = AccessTools.FieldRefAccess<MapEvents, Action<Thing>>("ThingSpawned"); static readonly AccessTools.FieldRef<MapEvents, Action<IntVec3>> costOf = AccessTools.FieldRefAccess<MapEvents, Action<IntVec3>>("PathCostRecalculate");
        public static bool NoBulk; public static long bulk, single, downChecked, downWrong; static string noBulk = "", firstDown = ""; static bool lookedDown, othersDown;
        static bool OthersDown()
        {
            if (lookedDown) return othersDown; lookedDown = true; bool P(Type t, string n) { foreach (var m in AccessTools.GetDeclaredMethods(t)) if (m.Name == n && !m.IsAbstract && !m.IsGenericMethodDefinition && Optimizations.OthersPatch(m, ModCompat.For.Plants)) { noBulk = "another mod changes " + t.Name + "." + n; return true; } return false; }
            return othersDown = P(typeof(Plant), "SpawnSetup") || P(typeof(ThingWithComps), "SpawnSetup") || P(typeof(Thing), "SpawnSetup") || P(typeof(Entity), "SpawnSetup") || P(typeof(GenSpawn), "Spawn") || P(typeof(GenSpawn), "WipeExistingThings") || P(typeof(ThingMaker), "MakeThing") || P(typeof(Thing), "PostMake") || P(typeof(ThingWithComps), "PostMake") || P(typeof(Thing), "PostPostMake") || P(typeof(Thing), "set_Position") || P(typeof(ThingIDMaker), "GiveIDTo")
                || P(typeof(ListerThings), "Add") || P(typeof(ThingGrid), "Register") || P(typeof(ThingGrid), "RegisterInCell") || P(typeof(RegionListersUpdater), "RegisterInRegions") || P(typeof(ThingOwner), "NotifyAdded") || P(typeof(TickManager), "RegisterAllTickabilityFor") || P(typeof(TickList), "RegisterThing") || P(typeof(Pathing), "RecalculatePerceivedPathCostUnderThing") || P(typeof(Pathing), "RecalculatePerceivedPathCostAt") || P(typeof(PathGrid), "RecalculatePerceivedPathCostAt") || P(typeof(PathGrid), "RecalcuateCellDirect")
                || P(typeof(PathGrid), "CalculatedCostAt") || P(typeof(CoverGrid), "Register") || P(typeof(CoverGrid), "RecalculateCell") || P(typeof(Plant), "set_Growth") || P(typeof(Plant), "set_Age") || P(typeof(WildPlantSpawner), "SpawnPlant") || P(typeof(Room), "Notify_ContainedThingSpawnedOrDespawned") || P(typeof(MapEvents), "Notify_ThingSpawned") || P(typeof(HiddenItemsManager), "SetDiscovered") || typeof(Plant).GetConstructors(AccessTools.all).Any(c => !c.IsStatic && Optimizations.OthersPatch(c));
        }
        // an ordinary plant: nothing about it needs a word of its own when it comes (or what does is known: PlantsOwn)
        static bool Ordinary(ThingDef d) => d.category == ThingCategory.Plant && d.size.x == 1 && d.size.z == 1 && d.useHitPoints && d.startingHpRange.min == 1f && d.startingHpRange.max == 1f && !d.MadeFromStuff && !d.randomizeRotationOnSpawn && d.passability != Traversability.Impassable && !d.AffectsRegions && !d.AffectsReachability && d.Fillage != FillCategory.Full && !d.CanAffectLinker
            && d.CanOverlapZones && !d.receivesSignals && d.soundSpawned == null && d.entityCodexEntry == null && !d.hasTooltip && d.stackLimit >= 1 && ListerThings.EverListable(d, ListerThingsUse.Global) && ListerThings.EverListable(d, ListerThingsUse.Region);

        // the areas in which a thing on this tile is listed (RegionListersUpdater.GetTouchableRegions): its own and those of the tiles around it, over a corner only if one can get round it
        static int Touched(int i, int* to)
        {
            int x = i % w, z = i / w, n = 0, own = at[i]; bool inside = x > 0 && z > 0 && x < w - 1 && z < h - 1; if (inside)
            {
                bool one = own >= 0; for (int k = -w; one && k <= w; k += w) { int a = at[i + k - 1], b = at[i + k], c = at[i + k + 1]; if (a != own && a >= 0 || b != own && b >= 0 || c != own && c >= 0) one = false; } if (one) { to[0] = own; return 1; }
            }
            for (int dz = -1; dz <= 1; dz++) for (int dx = -1; dx <= 1; dx++)
            {
                if ((uint)(x + dx) >= (uint)w || (uint)(z + dz) >= (uint)h) continue; int r = at[i + dz * w + dx]; if (r < 0) continue; bool had = false; for (int k = 0; k < n; k++) if (to[k] == r) { had = true; break; } if (had) continue;
                if (dx != 0 && dz != 0 && !Round(i + dx) && !Round(i + dz * w)) continue; to[n++] = r;
            }
            return n;
        }
        static bool Round(int i) => (walk == null || walk.WalkableFast(i)) && !(doors != null && doors[i] is Building_Door); static PathGrid walk; static Building[] doors;

        static bool AllAtOnce(Map m, List<(int tile, ushort kind)> put, uint seed, List<(int tile, ushort kind)> rest)
        {
            noBulk = ""; if (NoBulk) { noBulk = "switched off"; return false; } if (OthersDown()) return false; int index = m.Index; if (index < 0 || index > sbyte.MaxValue) { noBulk = "the map isn't in the game yet"; return false; }
            bool playing = Current.ProgramState == ProgramState.Playing; if (playing && m.mapDrawer?.sections != null) { noBulk = "the map is already drawn"; return false; } if (Scribe.mode != LoadSaveMode.Inactive) { noBulk = "a save is being read"; return false; } if (Flushed()) Flush(); if (map == null) return false;
            if (!(m.spawnedThings is ThingOwner<Thing> owner)) { noBulk = "the map keeps its things in another way"; return false; } var tm = Find.TickManager; var ids = Find.UniqueIDsManager; if (tm == null || ids == null) { noBulk = "the game isn't there yet"; return false; }
            // which of them can go this way
            var lists = grid.thingGrid; var ok = new bool[nd]; var asked = new bool[nd]; var hp = new int[nd]; var amount = new int[nd]; var own = new PlantsOwn.Kind[nd]; var tile = new int[put.Count]; var kind = new ushort[put.Count]; int n = 0; foreach (var (i, k) in put)
            {
                if (!asked[k]) { asked[k] = true; if (ok[k] = Ordinary(defs[k]) && !ModCompat.OneByOne(defs[k]) && (own[k] = PlantsOwn.Of(defs[k], playing)) != null) { var x = ThingMaker.MakeThing(defs[k]); hp[k] = x.HitPoints; Groups(defs[k]); if (x.def != defs[k] || x.stackCount != 1 || ((ThingWithComps)x).comps != null != own[k].parts || own[k].parts && ((ThingWithComps)x).comps.Count != defs[k].comps.Count) ok[k] = false; } }
                if (!ok[k] || lists[i].Count != 0) { rest.Add((i, k)); continue; } tile[n] = i; kind[n++] = k; amount[k]++;
            }
            if (n == 0) return true; if (ids.nextThingID > int.MaxValue - n - 10) { noBulk = "the numbers of the things are used up"; return false; } int first = ids.nextThingID; ids.nextThingID += n; bool some = PlantsOwn.Any(own); Plant[] made = null; if (some && own.Any(k => k != null && k.parts)) { made = new Plant[n]; for (int q = 0; q < n; q++) if (own[kind[q]].parts) made[q] = (Plant)ThingMaker.MakeThing(defs[kind[q]]); }

            // the plants themselves, straight into the map's list of everything, and each on its tile
            var all = innerOf(owner); int from = all.Count; all.EnsureCapacity(from + n); CollectionsMarshal.SetCount(all, from + n); int now = tm.TicksGame, width = w; sbyte mi = (sbyte)index; var ds = defs; bool cover = false; foreach (var k in Enumerable.Range(0, nd)) if (amount[k] > 0 && ds[k].Fillage != FillCategory.None) cover = true;
            WorkScheduler.For(n, 2048, (a, b) =>
            {
                var to = CollectionsMarshal.AsSpan(all).Slice(from + a, b - a); for (int q = a; q < b; q++)
                {
                    int k = kind[q], i = tile[q]; var d = ds[k]; Plant t; if (some && (made?[q] != null || own[k].make != null)) { if ((t = made?[q]) == null) { t = own[k].make(); t.def = d; t.thingIDNumber = first + q; t.hitPointsInt = hp[k]; } t.positionInt = new IntVec3(i % width, 0, i / width); t.mapIndexOrState = mi; t.holdingOwner = owner; t.spawnedTick = now; t.despawnedTick = -1; t.growthInt = Mathf.Clamp01(WildPlantSpawner.InitialGrowthRandomRange.LerpThroughRange(Lot01(seed, i, 11))); } else t = new Plant { def = d, thingIDNumber = first + q, hitPointsInt = hp[k], positionInt = new IntVec3(i % width, 0, i / width), mapIndexOrState = mi, holdingOwner = owner, spawnedTick = now, despawnedTick = -1, growthInt = Mathf.Clamp01(WildPlantSpawner.InitialGrowthRandomRange.LerpThroughRange(Lot01(seed, i, 11))) };
                    if (d.plant.LimitedLifespan) t.ageInt = (int)(Lot01(seed, i, 12) * Mathf.Max(d.plant.LifespanTicks - 50, 0)); to[q - a] = t; lists[i].Add(t);
                }
            });
            // the lists of the map: one for each kind, one for each group (and each filled by a core of its own)
            var lt = m.listerThings; var jobs = new List<(List<Thing> list, int at, bool[] who)>(); var groups = new Dictionary<int, (bool[] who, int n)>(); for (int k = 0; k < nd; k++)
            {
                if (amount[k] == 0) continue; if (!lt.listsByDef.TryGetValue(ds[k], out var l)) lt.listsByDef.Add(ds[k], l = new List<Thing>()); var only = new bool[nd]; only[k] = true; int was = l.Count; l.EnsureCapacity(was + amount[k]); CollectionsMarshal.SetCount(l, was + amount[k]); jobs.Add((l, was, only));
                foreach (var g in ThingListGroupHelper.AllGroups) if (ThingListGroupHelper.Includes(g, ds[k])) { if (!groups.TryGetValue((int)g, out var x)) x = (new bool[nd], 0); x.who[k] = true; x.n += amount[k]; groups[(int)g] = x; }
            }
            foreach (var kv in groups) { int g = kv.Key; var l = lt.listsByGroup[g]; if (l == null) { lt.listsByGroup[g] = l = new List<Thing>(); lt.stateHashByGroup[g] = 0; } int was = l.Count; l.EnsureCapacity(was + kv.Value.n); CollectionsMarshal.SetCount(l, was + kv.Value.n); lt.stateHashByGroup[g] += kv.Value.n; jobs.Add((l, was, kv.Value.who)); }
            WorkScheduler.For(jobs.Count, 1, (a, b) => { for (int j = a; j < b; j++) { var (l, k, who) = jobs[j]; var to = CollectionsMarshal.AsSpan(l); var s = CollectionsMarshal.AsSpan(all).Slice(from, n); for (int q = 0; q < s.Length; q++) if (who[kind[q]]) to[k++] = s[q]; } });
            ThingTypeIndex.InvalidateAll(); UnspawnedPawnsMemo.Bump(); if (lt.thingListChangedCallbacks?.onThingAdded is { } told) for (int q = 0; q < n; q++) told(all[from + q]);

            // the lists of the areas
            walk = m.pathing.Normal.pathGrid; doors = m.edificeGrid.innerArray; var per = new int[n + 1]; WorkScheduler.For(n, 4096, (a, b) => { int* t = stackalloc int[9]; for (int q = a; q < b; q++) per[q + 1] = Touched(tile[q], t); }); for (int q = 0; q < n; q++) per[q + 1] += per[q]; var where = new int[per[n]]; WorkScheduler.For(n, 4096, (a, b) => { int* t = stackalloc int[9]; for (int q = a; q < b; q++) { int c = Touched(tile[q], t); for (int k = 0; k < c; k++) where[per[q] + k] = t[k]; } });
            var start = new int[nr + 1]; foreach (int r in where) start[r + 1]++; for (int r = 0; r < nr; r++) start[r + 1] += start[r]; var next = start.AsSpan(0, nr).ToArray(); var sorted = new int[where.Length]; for (int q = 0; q < n; q++) for (int k = per[q]; k < per[q + 1]; k++) sorted[next[where[k]]++] = q; bool calls = false; for (int r = 0; r < nr; r++) if (start[r + 1] > start[r] && regs[r].ListerThings.thingListChangedCallbacks != null) calls = true;
            int kindsAll = 1; foreach (var d in ds) kindsAll = Math.Max(kindsAll, d.index + 1); WorkScheduler.For(nr, 32, (a, b) =>
            {
                Thing[] part = Array.Empty<Thing>(); var seen = new int[kindsAll]; var perGroup = new int[ThingListGroupHelper.AllGroups.Length]; var kinds = new List<ThingDef>(); var s = CollectionsMarshal.AsSpan(all).Slice(from, n);
                for (int r = a; r < b; r++) { int c = start[r + 1] - start[r]; if (c == 0) continue; if (part.Length < c) part = new Thing[Math.Max(c, 256)]; for (int k = 0; k < c; k++) part[k] = s[sorted[start[r] + k]]; IntoRegion(regs[r].ListerThings, part.AsSpan(0, c), seen, perGroup, kinds); }
            });
            if (calls) for (int r = 0; r < nr; r++) if (regs[r].ListerThings.thingListChangedCallbacks?.onThingAdded is { } f) for (int k = start[r]; k < start[r + 1]; k++) f(all[from + sorted[k]]);
            listed += where.Length; var one = new Thing[nr]; for (int q = 0; q < n; q++) { int r = at[tile[q]]; if (r >= 0 && one[r] == null) one[r] = all[from + q]; } for (int r = 0; r < nr; r++) if (one[r] != null && regs[r].valid) regs[r].Room?.Notify_ContainedThingSpawnedOrDespawned(one[r]);

            // what walking there costs, and cover
            var data = m.pathFinder?.MapData; if (data != null && (data.lastGatherTick >= 0 || Making.Off)) for (int q = 0; q < n; q++) data.Notify_CellDelta(CellRect.SingleCell(all[from + q].positionInt));
            bool slow = false; for (int k = 0; k < nd; k++) if (amount[k] > 0 && ds[k].pathCost != 0) slow = true; if (slow) foreach (var ctx in m.pathing.contexts.Values)
            {
                var p = ctx.pathGrid; if (p.dirty.IsCreated) { for (int q = 0; q < n; q++) if (ds[kind[q]].pathCost != 0) p.dirty.Set(tile[q], true); continue; } var turned = new List<int>();
                WorkScheduler.For(n, 2048, (a, b) => { for (int q = a; q < b; q++) { if (ds[kind[q]].pathCost == 0) continue; int i = tile[q]; bool was = p.WalkableFast(i); p.pathGrid[i] = p.CalculatedCostAt(new IntVec3(i % width, 0, i / width), true, IntVec3.Invalid, null); if (p.WalkableFast(i) != was) lock (turned) turned.Add(i); } }); turned.Sort(); foreach (int i in turned) p.NotifyCellDirtied(new IntVec3(i % width, 0, i / width));
            }
            if (slow && costOf(m.events) != null) for (int q = 0; q < n; q++) if (ds[kind[q]].pathCost != 0) m.events.Notify_PathCostRecalculated(all[from + q].positionInt);
            if (cover) WorkScheduler.For(n, 2048, (a, b) => { for (int q = a; q < b; q++) if (ds[kind[q]].Fillage != FillCategory.None) m.coverGrid.RecalculateCell(new IntVec3(tile[q] % width, 0, tile[q] / width), null); });

            // whose turn it is when; and everybody else who wants to know
            var turns = new TickList[nd]; for (int k = 0; k < nd; k++) if (amount[k] > 0) for (int q = 0; q < n; q++) if (kind[q] == k) { turns[k] = tm.TickListFor(all[from + q]); break; } foreach (var l in turns.Where(x => x != null).Distinct()) { var to = l.thingsToRegister; int c = 0; for (int k = 0; k < nd; k++) if (ReferenceEquals(turns[k], l)) c += amount[k]; to.EnsureCapacity(to.Count + c); for (int q = 0; q < n; q++) if (ReferenceEquals(turns[kind[q]], l)) to.Add(all[from + q]); }
            for (int k = 0; k < nd; k++) if (amount[k] > 0) Find.HiddenItemsManager.SetDiscovered(ds[k]); if (some) PlantsOwn.Say(m, all, from, n, kind, own); WeatherTiles.CameAll(m, tile, n); MapChanges.CameAll(m, tile, n); if (HivesFast.Listening) for (int q = 0; q < n; q++) HivesFast.Heard(m, all[from + q]); if (MapSearch.On) for (int q = 0; q < n; q++) MapSearch.Came(all[from + q]);
            if (cameOf(m.events) != null) for (int q = 0; q < n; q++) m.events.Notify_ThingSpawned(all[from + q]); if (playing) for (int q = 0; q < n; q++) ((Plant)all[from + q]).CheckMakeLeafless(); Tally(all, from, n); placed += n; bulk += n; walk = null; doors = null; if (Verify) CheckDown(m, all, from, n); return true;
        }
        static bool Flushed() => todos != 0;

        // (the lists of one area: everything in the order in which it came)
        static void IntoRegion(ListerThings l, Span<Thing> all, int[] seen, int[] perGroup, List<ThingDef> kinds)
        {
            kinds.Clear(); foreach (var t in all) if (seen[t.def.index]++ == 0) kinds.Add(t.def);
            foreach (var d in kinds) { if (!l.listsByDef.TryGetValue(d, out var x)) { x = new List<Thing>(); l.listsByDef.Add(d, x); } int more = seen[d.index]; seen[d.index] = 0; if (x.Capacity < x.Count + more) x.Capacity = x.Count + more; foreach (int g in groupsOf[d].groups) perGroup[g] += more; }
            for (int g = 0; g < perGroup.Length; g++) if (perGroup[g] > 0) { var x = l.listsByGroup[g]; if (x == null) { l.listsByGroup[g] = x = new List<Thing>(); l.stateHashByGroup[g] = 0; } if (x.Capacity < x.Count + perGroup[g]) x.Capacity = x.Count + perGroup[g]; l.stateHashByGroup[g] += perGroup[g]; perGroup[g] = 0; }
            ThingDef was = null; List<Thing> own = null; int[] gs = null; var byGroup = l.listsByGroup; foreach (var t in all) { if (!ReferenceEquals(t.def, was)) { was = t.def; own = l.listsByDef[was]; gs = groupsOf[was].groups; } own.Add(t); for (int k = 0; k < gs.Length; k++) byGroup[gs[k]].Add(t); }
        }

        // the benchmark: is every plant where the game would look for it?
        static void CheckDown(Map m, List<Thing> all, int from, int n)
        {
            var near = new List<Region>(); void Bad(Thing t, string what) { if (downWrong++ == 0) firstDown = $" {t.def.defName} at {t.Position}: {what}"; } var seen = new HashSet<int>();
            for (int q = 0; q < n; q += Math.Max(1, n / 20000))
            {
                var t = all[from + q]; downChecked++; var c = t.Position; if (!t.Spawned || t.Map != m || t.holdingOwner != m.spawnedThings) Bad(t, "not on the map"); if (!grid.ThingsListAt(c).Contains(t)) Bad(t, "not on its tile"); if (!seen.Add(t.thingIDNumber)) Bad(t, "a number twice");
                RegionListersUpdater.GetTouchableRegions(t, m, near, false); int found = 0; for (int dz = -1; dz <= 1; dz++) for (int dx = -1; dx <= 1; dx++) { var e = c + new IntVec3(dx, 0, dz); if (!e.InBounds(m)) continue; var r = m.regionGrid.GetValidRegionAt_NoRebuild(e); if (r == null || !r.type.Passable()) continue; bool has = r.ListerThings.ThingsOfDef(t.def).Contains(t); if (has != near.Contains(r)) Bad(t, has ? "listed in an area too many" : "missing in an area"); if (has) found++; } if (near.Count > 0 && found == 0) Bad(t, "in no area");
                foreach (var ctx in m.pathing.contexts.Values) if (!ctx.pathGrid.dirty.IsCreated && ctx.pathGrid.pathGrid[tileOf(c)] != ctx.pathGrid.CalculatedCostAt(c, true, IntVec3.Invalid, null)) Bad(t, "what walking there costs"); if (t.def.fillPercent > 0.001f && m.coverGrid[c] == null) Bad(t, "no cover");
            }
            int tileOf(IntVec3 c) => c.z * w + c.x; int plantsNow = 0; foreach (var kv in m.listerThings.listsByDef) if (kv.Key.category == ThingCategory.Plant) { plantsNow += kv.Value.Count; if (m.listerThings.stateHashByGroup == null) Bad(all[from], "no lists"); } int group = m.listerThings.ThingsInGroup(ThingRequestGroup.Plant).Count; if (plantsNow != group) Bad(all[from], $"{plantsNow} plants by kind, {group} in the list of plants"); if (m.listerThings.ThingsInGroup(ThingRequestGroup.Everything).Count != m.spawnedThings.Count) Bad(all[from], $"{m.listerThings.ThingsInGroup(ThingRequestGroup.Everything).Count} in the list of everything, {m.spawnedThings.Count} on the map");
        }
        static string DownReport() => bulk + single == 0 ? "" : $", {bulk:N0} of them all at once{(PlantsOwn.came == 0 ? "" : $" ({PlantsOwn.came:N0} with something of their own)")} and {single:N0} one by one{(noBulk == "" ? "" : " (" + noBulk + ")")}{(PlantsOwn.note == "" ? "" : " (" + PlantsOwn.note + ")")}" + (downChecked == 0 ? "" : $", looked up as the game would {downChecked:N0}, wrong {downWrong}{firstDown}");
    }
}
