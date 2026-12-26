using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Areas joined into districts (RegionTraverser.FloodAndSetDistricts): when something is built or removed, the game
    // walks every region that hangs together and moves each into the district, one at a time. Each move looks through
    // the new district's whole list (is it there already?), through the old one's twice (is it there? where?), and
    // shifts the rest along. The outdoors of a 2000x2000 map is one district of tens of thousands of regions, so one
    // flood took seconds and map generation's shrines (each insect hive asks for its room) minutes.
    // Here the same regions are walked in the same order by the game's own traverser and each is given its district as
    // it is met; the lists are put right once, at the end: the moved regions are dropped from the old lists in one pass
    // (what stays keeps its order) and added to the new one in the order they were met. The last region of a district
    // that empties is taken out by the game's own code, which also lets go of the district. Same lists, same order.
    [HarmonyPatch(typeof(RegionTraverser), nameof(RegionTraverser.FloodAndSetDistricts))]
    public static class DistrictFlood
    {
        static readonly AccessTools.FieldRef<Region, District> districtOf = AccessTools.FieldRefAccess<Region, District>("districtInt");
        static readonly AccessTools.FieldRef<District, List<Region>> regionsOf = AccessTools.FieldRefAccess<District, List<Region>>("regions");
        static readonly AccessTools.FieldRef<District, int> edgesOf = AccessTools.FieldRefAccess<District, int>("numRegionsTouchingMapEdge");
        public static long floods, moved, largest, singles; static int othersChecked = -1; static bool others;

        static bool OthersPatchIt()
        {
            int f = Time.frameCount;
            if (othersChecked >= 0 && f - othersChecked < 600) return others;
            othersChecked = f;
            others = Optimizations.OthersPatch(AccessTools.Method(typeof(RegionTraverser), nameof(RegionTraverser.FloodAndSetDistricts)), ModCompat.For.Rooms)
                || Optimizations.OthersPatch(AccessTools.Method(typeof(District), nameof(District.AddRegion)), ModCompat.For.Rooms)
                || Optimizations.OthersPatch(AccessTools.Method(typeof(District), nameof(District.RemoveRegion)), ModCompat.For.Rooms)
                || Optimizations.OthersPatch(AccessTools.PropertySetter(typeof(Region), nameof(Region.District)), ModCompat.For.Rooms);
            return others;
        }
        internal static bool On(Map m) { try { return PlaidMod.Settings.speedDistricts && !OthersPatchIt() && !ModCompat.Tents(m); } catch { return false; } }

        static bool Prefix(Region root, Map map, District existingRoom, ref District __result)
        {
            if (root == null || !On(map)) return true;
            __result = Flood(root, existingRoom ?? District.MakeNew(map));
            return false;
        }

        internal static District Flood(Region root, District into)
        {
            root.District = into;
            if (!root.type.AllowsMultipleRegionsPerDistrict()) return into;
            var met = new List<Region>(); var from = new List<District>();
            RegionTraverser.BreadthFirstTraverse(root,
                (a, b) => b.type == root.type && !ReferenceEquals(districtOf(b), into),
                r =>
                {
                    ref var d = ref districtOf(r);
                    if (!ReferenceEquals(d, into)) { met.Add(r); from.Add(d); d = into; }
                    return false;
                }, 999999, (RegionType)15);
            if (met.Count == 0) return into;
            Moved(met, from, into); return into;
        }
        // the lists of the districts put right after these areas were given to another one
        static void Moved(List<Region> met, List<District> from, District into)
        {
            for (int i = 0; i < met.Count; i++) BigRooms.Touch(met[i]);
            // the districts they came from, in the order in which each lost its last region
            var last = new Dictionary<District, int>(ReferenceEqualityComparer.Instance as IEqualityComparer<District>);
            for (int i = 0; i < met.Count; i++) if (from[i] != null) last[from[i]] = i;
            var order = new List<KeyValuePair<District, int>>(last);
            order.Sort((a, b) => a.Value.CompareTo(b.Value));
            foreach (var kv in order)
            {
                var old = kv.Key; var final = met[kv.Value]; int edges = 0;
                if (met.Count <= 12 && regionsOf(old).Count > 2000) { for (int i = 0; i < met.Count; i++) if (ReferenceEquals(from[i], old)) old.RemoveRegion(met[i]); continue; }
                regionsOf(old).RemoveAll(r =>
                {
                    // a region of this list that has the new district is one of those moved (nothing else changed any)
                    if (!ReferenceEquals(districtOf(r), into) || ReferenceEquals(r, final)) return false;
                    if (r.touchesMapEdge) edges++;
                    return true;
                });
                edgesOf(old) -= edges;
                old.RemoveRegion(final);
            }
            int more = 0;
            for (int i = 0; i < met.Count; i++) if (met[i].touchesMapEdge) more++;
            regionsOf(into).AddRange(met);
            edgesOf(into) += more;
            floods++; moved += met.Count; largest = Math.Max(largest, met.Count);
        }

        // Several places changed at once: the game takes the changed areas group by group. The first group beside the large area outside simply joins it. The next one beside it isn't allowed to (the area
        // could have been cut in two), so everything that hangs together is walked over and becomes a new district. But then the third joins that one, the fourth walks over everything again, and so on: with
        // a few hundred changed places on a new map of 3000 x 3000 half a second each time. And where a wall fell between two areas, one of them can be left out. Here everything that hangs together is walked
        // over once, and the groups in it are done with that. When all groups lie beside the same area and find each other nearby, that area is still in one piece, and they join it without the long walk.
        [HarmonyPatch(typeof(RegionAndRoomUpdater), "CreateOrAttachToExistingDistricts")]
        static class Patch_Groups { static bool Prefix(RegionAndRoomUpdater __instance, int __0) { if (__0 < 2 || !On(__instance.map)) return true; Groups(__instance, __0); return false; } }
        public static long rounds, groups, walks, walked, together; public static int Nearby = 4000; static readonly HashSet<Region> seen = new HashSet<Region>(ReferenceEqualityComparer.Instance as IEqualityComparer<Region>); static readonly Queue<Region> open = new Queue<Region>(); static int[] start = new int[64]; static Region[] byGroup = new Region[256];

        static void Groups(RegionAndRoomUpdater u, int n)
        {
            rounds++; groups += n; var all = u.newRegions; int count = all.Count; if (start.Length < n + 2) start = new int[n + n / 2 + 2]; else Array.Clear(start, 0, n + 2); if (byGroup.Length < count) byGroup = new Region[count + count / 2];
            for (int i = 0; i < count; i++) start[all[i].newRegionGroupIndex + 2]++; for (int g = 2; g < n + 2; g++) start[g] += start[g - 1]; for (int i = 0; i < count; i++) byGroup[start[all[i].newRegionGroupIndex + 1]++] = all[i];     // group g is byGroup[start[g] .. start[g + 1])
            try
            {
                int many = 0; for (int g = 0; g < n; g++) { var r = byGroup[start[g]]; if (r.type.AllowsMultipleRegionsPerDistrict()) { many++; continue; } if (start[g + 1] - start[g] != 1) Log.Error("Region type doesn't allow multiple regions per room but there are >1 regions in this group."); var d = District.MakeNew(u.map); r.District = d; u.newDistricts.Add(d); }
                if (many == 0) return; if (many > 1) Together(u, n);
                if (Halves(u, n)) return;
                for (int g = 0; g < n; g++) { var r = byGroup[start[g]]; if (districtOf(r) == null) Whole(u, r); }
            }
            finally { Array.Clear(byGroup, 0, count); }
        }
        // everything that hangs together with this area: the largest district in it that no other part has taken keeps its name
        static void Whole(RegionAndRoomUpdater u, Region root)
        {
            var met = new List<Region>(); RegionTraverser.BreadthFirstTraverse(root, (a, b) => b.type == root.type, r => { met.Add(r); return false; }, 9999999, (RegionType)15); walks++; walked += met.Count; Give(u, root, met, null);
        }
        static void Give(RegionAndRoomUpdater u, Region root, List<Region> met, District not)
        {
            District into = null, last = null; int most = -1; foreach (var r in met) { var d = districtOf(r); if (d == null || ReferenceEquals(d, last)) continue; last = d; if (ReferenceEquals(d, into) || ReferenceEquals(d, not) || u.reusedOldDistricts.Contains(d)) continue; int c = regionsOf(d).Count; if (c > most) { most = c; into = d; } }
            if (into == null) { into = District.MakeNew(u.map); u.newDistricts.Add(into); root.District = into; } else u.reusedOldDistricts.Add(into);
            int k = 0; var from = new List<District>(); for (int i = 0; i < met.Count; i++) { ref var d = ref districtOf(met[i]); if (ReferenceEquals(d, into)) continue; from.Add(d); d = into; met[k++] = met[i]; } met.RemoveRange(k, met.Count - k); if (k > 0) Moved(met, from, into);
        }
        // Which groups hang together, found out by walking from all of them in turns. A part that is done is a district; the last part that isn't is everything else: the largest district beside it keeps its name and takes what is left of the others.
        // (After a change every part of a district lies beside a new area: all areas around a changed tile are made anew.)
        static bool Halves(RegionAndRoomUpdater u, int n)
        {
            if (BigRooms.Off || n > 512) return false; int alive = 0; var top = new int[n]; var q = new Queue<Region>[n]; var met = new List<Region>[n]; var of = new Dictionary<Region, int>(ReferenceEqualityComparer.Instance as IEqualityComparer<Region>); int Top(int g) { while (top[g] != g) g = top[g] = top[top[g]]; return g; }
            for (int g = 0; g < n; g++) { top[g] = g; var r = byGroup[start[g]]; if (districtOf(r) != null || !r.type.AllowsMultipleRegionsPerDistrict()) continue; alive++; q[g] = new Queue<Region>(); met[g] = new List<Region>(); for (int k = start[g]; k < start[g + 1]; k++) { r = byGroup[k]; of[r] = g; q[g].Enqueue(r); met[g].Add(r); } }
            if (alive == 0) return true; long steps = 0; bool moving = alive > 1; while (moving && alive > 1)
            {
                moving = false; for (int g = 0; g < n && alive > 1; g++)
                {
                    if (q[g] == null || top[g] != g) continue; moving = true; for (int k = 0; k < 64 && q[g].Count > 0; k++)
                    {
                        var r = q[g].Dequeue(); steps++; var links = r.links; for (int l = 0; l < links.Count; l++) for (int j = 0; j < 2; j++)
                        {
                            var o = links[l].regions[j]; if (o == null || ReferenceEquals(o, r) || !o.valid || o.type != r.type) continue; if (!of.TryGetValue(o, out int h)) { of[o] = g; q[g].Enqueue(o); met[g].Add(o); continue; }
                            h = Top(h); int me = Top(g); if (h == me) continue; if (q[h] == null) return false; top[h] = me; foreach (var x in q[h]) q[me].Enqueue(x); met[me].AddRange(met[h]); q[h] = null; met[h] = null; alive--;
                        }
                    }
                    if (q[g].Count == 0) { q[g] = null; alive--; }        // this part is done
                }
            }
            // the part that is left (none, if the last two were done together)
            int rest = -1; for (int g = 0; g < n; g++) if (top[g] == g && q[g] != null) rest = g; District into = null; List<District> beside = null;
            if (rest >= 0)
            {
                beside = new List<District>(); for (int g = 0; g < n; g++) { if (Top(g) != rest) continue; for (int k = start[g]; k < start[g + 1]; k++) foreach (var l in byGroup[k].links) for (int j = 0; j < 2; j++) { var o = l.regions[j]; if (o == null || !o.valid || o.type != byGroup[k].type) continue; var d = districtOf(o); if (d != null && !beside.Contains(d)) beside.Add(d); } }
                int most = -1; foreach (var d in beside) if (!u.reusedOldDistricts.Contains(d) && regionsOf(d).Count > most) { most = regionsOf(d).Count; into = d; }
                if (into == null) { int left = q[rest].Count; q[rest] = null; Whole(u, byGroup[start[rest]]); rest = -1; }
            }
            for (int g = 0; g < n; g++) if (g != rest && top[g] == g && met[g] != null && districtOf(byGroup[start[g]]) == null) Give(u, byGroup[start[g]], met[g], into);
            if (rest >= 0)
            {
                u.reusedOldDistricts.Add(into); BigRooms.wholeSaved += regionsOf(into).Count; for (int g = 0; g < n; g++) if (Top(g) == rest && q[rest] != null) for (int k = start[g]; k < start[g + 1]; k++) byGroup[k].District = into;
                foreach (var d in beside) { if (ReferenceEquals(d, into)) continue; var move = new List<Region>(); foreach (var r in regionsOf(d)) if (!of.TryGetValue(r, out int h) || Top(h) == rest) move.Add(r); var from = new List<District>(move.Count); for (int i = 0; i < move.Count; i++) from.Add(d); for (int i = 0; i < move.Count; i++) districtOf(move[i]) = into; if (move.Count > 0) Moved(move, from, into); }
            }
            BigRooms.halves++; BigRooms.halfSteps += steps; return true;
        }
        // all groups beside one and the same area: do they find each other nearby?
        static bool Together(RegionAndRoomUpdater u, int n)
        {
            District d = null; int beside = 0, first = -1; Span<bool> touch = n <= 512 ? stackalloc bool[n] : default; if (n > 512) return false;
            for (int g = 0; g < n; g++)
            {
                if (!byGroup[start[g]].type.AllowsMultipleRegionsPerDistrict()) continue; for (int k = start[g]; k < start[g + 1]; k++) { var r = byGroup[k]; foreach (var l in r.links) for (int i = 0; i < 2; i++) { var o = l.regions[i]; if (o == null || ReferenceEquals(o, r) || o.type != r.type || !o.valid) continue; var x = districtOf(o); if (x == null) continue; if (d == null) d = x; else if (!ReferenceEquals(d, x)) return false; touch[g] = true; } }
                if (touch[g]) { beside++; if (first < 0) first = g; }
            }
            if (beside < 2) return false; seen.Clear(); open.Clear(); var root = byGroup[start[first]]; open.Enqueue(root); seen.Add(root); int left = beside - 1; Span<bool> found = stackalloc bool[n]; found[first] = true;
            try
            {
                while (left > 0 && open.Count > 0) { if (seen.Count > Nearby) return false; var r = open.Dequeue(); foreach (var l in r.links) for (int i = 0; i < 2; i++) { var o = l.regions[i]; if (o == null || ReferenceEquals(o, r) || o.type != r.type || !o.valid || !seen.Add(o)) continue; open.Enqueue(o); if (districtOf(o) == null) { int g = o.newRegionGroupIndex; if ((uint)g < (uint)n && !found[g]) { found[g] = true; left--; } } } }
                if (left > 0) return false;
            }
            finally { seen.Clear(); open.Clear(); }
            for (int g = 0; g < n; g++) if (touch[g]) for (int k = start[g]; k < start[g + 1]; k++) byGroup[k].District = d; u.reusedOldDistricts.Add(d); together++; return true;
        }

        // one more: the game looks through the whole list first to see whether it is there already (it only complains then)
        [HarmonyPatch(typeof(District), nameof(District.AddRegion))]
        static class Patch_Add
        {
            static bool Prefix(District __instance, Region r) { BigRooms.Touch(r); var l = regionsOf(__instance); if (r == null || l.Count < 64 || !On(__instance.Map)) return true; l.Add(r); if (r.touchesMapEdge) edgesOf(__instance)++; return false; }
        }

        // one region taken out (a cell of it changed, or every region of the map is made again): found by reference from
        // where the last one was, instead of two walks that open every region
        [HarmonyPatch(typeof(District), nameof(District.RemoveRegion))]
        static class Patch_Remove
        {
            static bool Prefix(District __instance, Region r)
            {
                BigRooms.TouchAround(r); var l = regionsOf(__instance);
                if (r == null || l.Count < 64 || !On(__instance.Map)) return true;
                int i;
                // (somebody builds where he built before: the areas there are the newest and lie at the end)
                i = -1; for (int k = l.Count - 1, stop = Math.Max(0, l.Count - 2048); k >= stop; k--) if (ReferenceEquals(l[k], r)) { i = k; break; }
                if (i < 0) try { i = MapGenBulkDespawn.FindRef(l, r); } catch { return true; }
                if (i < 0) return true;      // the game's own complaint
                l.RemoveAt(i);
                if (r.touchesMapEdge) edgesOf(__instance)--;
                singles++;
                return false;
            }
        }

        public static string Describe() => $"districts flooded in one pass {floods:N0} times ({moved:N0} regions moved, most at once {largest:N0}), {singles:N0} regions taken out by reference; several places at once {rounds:N0} times ({groups:N0} groups): joined without a long walk {together:N0}, long walks {walks:N0} ({walked:N0} regions)";
    }

    // Rock formations over plants and filth: what they replace leaves map.spawnedThings in one pass at the end of the
    // step (as for ore lumps), instead of each being looked for and the rest of the list shifted along.
    [HarmonyPatch(typeof(RimWorld.GenStep_RockChunks), nameof(RimWorld.GenStep_RockChunks.Generate))]
    static class RockChunksBulk
    {
        [HarmonyPriority(Priority.First)]
        static void Prefix(Map map, out bool __state) => __state = PlaidMod.Settings.speedDistricts && MapGenBulkDespawn.Enter(map, false);
        [HarmonyPriority(Priority.Last)]
        static void Finalizer(bool __state) => MapGenBulkDespawn.Exit(__state);
    }
}
