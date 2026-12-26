using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // ------------------------------------------------------------------------------------------------------------
    // "Is this pawn outdoors?" (mood, every pawn, often) asks how many cells of its room have no roof. A district works
    // that out by walking its cells one at a time through two nested iterators (district -> region -> cell, checking
    // the region grid for each cell), stopping once it has counted as many as the question needs and carrying on from
    // there next time. The count is thrown away whenever a roof changes or the district's regions change, so on a busy
    // map the big outdoor districts are walked over and over (3.9% of tick time at 350 colonists).
    //
    // Here the same walk, in the same order, over the same cells, with the same rule for which cells belong to a
    // region, is done in one tight loop over the grids, and it stops at the same cell and carries on from the same
    // place. Its position is kept in an enumerator of the same cells that the game's own code can carry on with too,
    // so it never matters which of the two takes the next step.
    [HarmonyPatch(typeof(District), nameof(District.OpenRoofCountStopAt))]
    public static class OpenRoofFastCount
    {
        static readonly AccessTools.FieldRef<District, List<Region>> regionsOf = AccessTools.FieldRefAccess<District, List<Region>>("regions");
        static readonly AccessTools.FieldRef<District, int> countOf = AccessTools.FieldRefAccess<District, int>("cachedOpenRoofCount");
        static readonly AccessTools.FieldRef<District, IEnumerator<IntVec3>> stateOf = AccessTools.FieldRefAccess<District, IEnumerator<IntVec3>>("cachedOpenRoofState");
        static readonly AccessTools.FieldRef<RegionGrid, Region[]> gridOf = AccessTools.FieldRefAccess<RegionGrid, Region[]>("regionGrid");
        static readonly AccessTools.FieldRef<RegionGrid, bool> disposedOf = AccessTools.FieldRefAccess<RegionGrid, bool>("disposed");
        static readonly AccessTools.FieldRef<RoofGrid, RoofDef[]> roofsOf = AccessTools.FieldRefAccess<RoofGrid, RoofDef[]>("roofGrid");
        public static long counts, cells, usual;
        static bool Prepare() => PlaidMod.Settings.speedOpenRoof;

        // The cells of a district, in the order District.Cells gives them: region by region (the list read as it is at
        // each step), and within a region row by row over its bounding box, the cells the region grid gives to it.
        sealed class Cells : IEnumerator<IntVec3>
        {
            readonly District d;
            int ri = -1;              // region index; -1 before the start
            Region r; RegionGrid rg; int x, z;   // position inside region ri (the cell last given, like the game's iterator)
            bool inRegion;
            IntVec3 cur;
            public Cells(District d) { this.d = d; }
            public IntVec3 Current => cur;
            object IEnumerator.Current => cur;
            public void Dispose() { }
            public void Reset() => throw new NotSupportedException();

            // the game's iterator, one cell at a time
            public bool MoveNext()
            {
                var regions = regionsOf(d);
                while (true)
                {
                    if (!inRegion)
                    {
                        ri++;
                        if (ri >= regions.Count) { ri = regions.Count; return false; }
                        r = regions[ri]; rg = r.Map.regionGrid;
                        z = r.extentsClose.minZ; x = r.extentsClose.minX - 1; inRegion = true;
                    }
                    // the next cell of this region
                    while (true)
                    {
                        x++;
                        if (x > r.extentsClose.maxX) { z++; x = r.extentsClose.minX; if (z > r.extentsClose.maxZ) break; }
                        var c = new IntVec3(x, 0, z);
                        if (rg.GetRegionAt_NoRebuild_InvalidAllowed(c) == r) { cur = c; return true; }
                    }
                    inRegion = false;
                }
            }

            // The same steps as the game's loop "while (count < stopAt && MoveNext()) if (!Roofed(Current)) count++;",
            // straight over the arrays. Returns the new count; sets done when the cells ran out.
            public int CountOpen(RoofGrid roofGrid, int count, int stopAt, out bool done)
            {
                done = false;
                var regions = regionsOf(d);
                var roofs = roofsOf(roofGrid);
                while (count < stopAt)
                {
                    if (!inRegion)
                    {
                        ri++;
                        if (ri >= regions.Count) { ri = regions.Count; done = true; return count; }
                        r = regions[ri]; rg = r.Map.regionGrid;
                        z = r.extentsClose.minZ; x = r.extentsClose.minX - 1; inRegion = true;
                    }
                    var map = r.Map;
                    int w = map.cellIndices.SizeX;
                    var grid = disposedOf(rg) ? null : gridOf(rg);
                    var ext = r.extentsClose;
                    int cx = x, cz = z;
                    bool regionDone = false;
                    while (count < stopAt)
                    {
                        cx++;
                        if (cx > ext.maxX) { cz++; cx = ext.minX; if (cz > ext.maxZ) { regionDone = true; break; } }
                        int i = cz * w + cx;
                        if (grid != null && grid[i] == r)
                        {
                            cells++;
                            if (roofs[i] == null) count++;
                        }
                    }
                    x = cx; z = cz; cur = new IntVec3(cx, 0, cz);
                    if (regionDone) inRegion = false;
                }
                return count;
            }
        }

        [HarmonyPriority(Priority.Last)]
        // counted as far as was asked, from the regions' own numbers. Should the game's code carry on from here itself, it gets the tiles after those
        sealed class Partial : IEnumerator<IntVec3>
        {
            readonly District d; readonly int have; Cells rest; public Partial(District d, int have) { this.d = d; this.have = have; }
            public IntVec3 Current => rest.Current; object IEnumerator.Current => rest.Current; public void Dispose() { } public void Reset() => throw new NotSupportedException();
            public bool MoveNext() { if (rest == null) { rest = new Cells(d); var g = d.Map.roofGrid; for (int n = 0; n < have && rest.MoveNext();) if (!g.Roofed(rest.Current)) n++; } return rest.MoveNext(); }
        }

        static bool Prefix(District __instance, int threshold, ref int __result)
        {
            ref int count = ref countOf(__instance);
            ref var state = ref stateOf(__instance);
            if (!OpenRoofNumbers.Off && MapWork.Has(MapWork.Near) && (count == -1 && state == null || count < threshold && state is Partial)) { int n = OpenRoofNumbers.Count(regionsOf(__instance), threshold); if (n < threshold) { count = n; state = null; } else { count = threshold; state = new Partial(__instance, threshold); } __result = count; return false; }
            if (count == -1 && state == null) { count = 0; state = new Cells(__instance); }
            if (count < threshold && state != null)
            {
                if (!(state is Cells c)) { usual++; return true; }   // started by the game's own code: let it carry on
                var map = __instance.Map;
                count = c.CountOpen(map.roofGrid, count, threshold, out bool done);
                if (count < threshold) { state.Dispose(); state = null; }
                counts++;
            }
            __result = count;
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // The "children in the colony are happy / unhappy" thought (checked for every adult colonist) copies the list of
    // free colonists into a scratch list and then counts the children in it. Here the same count over the same list,
    // in the same order, with the same checks, without the copy. Nothing the checks do can change the list.
    [HarmonyPatch(typeof(ThoughtWorker_YoungstersMoodBase), "ChildrenWithMoodInColony")]
    public static class YoungstersCountNoCopy
    {
        static readonly Func<ThoughtWorker_YoungstersMoodBase, FloatRange> moodRange =
            AccessTools.MethodDelegate<Func<ThoughtWorker_YoungstersMoodBase, FloatRange>>(AccessTools.Method(typeof(ThoughtWorker_YoungstersMoodBase), "MoodRange"));
        public static long counted;
        static bool Prepare() => PlaidMod.Settings.speedYoungsters;

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(ThoughtWorker_YoungstersMoodBase __instance, Pawn pawn, ref int __result)
        {
            if (pawn == null || !pawn.Spawned) return true;   // caravans: the game's way
            var list = pawn.Map.mapPawns.FreeColonistsSpawned;
            int n = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (p.RaceProps.Humanlike && !p.DevelopmentalStage.Adult() && !PawnRelationDefOf.Parent.Worker.InRelation(p, pawn)
                    && ThoughtWorker_RelatedChildMoodBase.IsChildWithMood(p, moodRange(__instance)))
                    n++;
            }
            counted++;
            __result = n;
            return false;
        }
    }
}
