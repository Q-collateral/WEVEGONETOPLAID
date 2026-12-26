using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Map generation's Plants step asks, for nearly every cell and every plant that could grow there, whether enough
    // lower-order plants are nearby: it walks the regions within the plant's cluster radius, adding up how many plants
    // the regions want and how many lower-order plants they hold (3.2 s on a 1000x1000 map). Each ask also made a new
    // closure and two delegates for the walk (about 500 MB of short-lived memory per map). Here the same walk, by the
    // game's own region traverser, uses one reusable set of delegates, and the part of "how many plants a region
    // wants" that depends only on the starting cell is worked out once per ask instead of once per region (the same
    // multiplications in the same order). Sums are added in the same order, so every answer is the same.
    // While one cell's plant list is worked out (CalculatePlantsWhichCanGrowAt) nothing on the map changes, and the
    // walk for each plant goes over the same regions in the same order whenever the radius is the same. So the walk is
    // made once per radius per cell: the regions it visited and the plants they want are kept, and for each further
    // plant only its lower-order plants are counted in those regions.
    [HarmonyPatch]
    public static class PlantsLowerOrderWalk
    {
        sealed class State
        {
            public IntVec3 c; public float radius, num2; public float numDesired; public int numLower; public List<ThingDef> lower;
            public List<Region> visited;   // where to note the regions walked, or null
            public readonly RegionEntryPredicate entry; public readonly RegionProcessor proc;
            public State()
            {
                entry = (from, to) => c.InHorDistOf(to.extentsClose.ClosestCellTo(c), radius);
                proc = r =>
                {
                    numDesired += Mathf.Min(r.GetBaseDesiredPlantsCount(true) * num2, r.CellCount);
                    var l = lower; var lister = r.ListerThings;
                    for (int i = 0; i < l.Count; i++) numLower += lister.ThingsOfDef(l[i]).Count;
                    visited?.Add(r);
                    return false;
                };
            }
        }

        // the walks made for the cell whose plant list is being worked out now
        sealed class Walk { public Map map; public IntVec3 c; public float radius, factor, num2, numDesired; public readonly List<Region> regions = new List<Region>(64); }
        [ThreadStatic] static bool inCell;
        [ThreadStatic] static List<Walk> walks;
        [ThreadStatic] static int walksUsed;
        public static long reused;

        [HarmonyPatch(typeof(WildPlantSpawner), "CalculatePlantsWhichCanGrowAt")]
        static class Patch_Cell
        {
            static bool Prepare() => PlaidMod.Settings.speedPlantsAhead;
            static void Prefix(out bool __state) { __state = inCell; inCell = true; walksUsed = 0; }
            static Exception Finalizer(bool __state, Exception __exception)
            {
                inCell = __state;
                if (walks != null) for (int i = 0; i < walksUsed; i++) { walks[i].map = null; walks[i].regions.Clear(); }
                walksUsed = 0;
                return __exception;
            }
        }
        [ThreadStatic] static State state;
        [ThreadStatic] static bool busy;
        static readonly AccessTools.FieldRef<WildPlantSpawner, Map> mapOf = AccessTools.FieldRefAccess<WildPlantSpawner, Map>("map");
        static readonly AccessTools.FieldRef<List<ThingDef>> lowerList = AccessTools.StaticFieldRefAccess<List<ThingDef>>(AccessTools.Field(typeof(WildPlantSpawner), "tmpPlantDefsLowerOrder"));
        static readonly Func<WildPlantSpawner, bool> ignoreFertility = AccessTools.MethodDelegate<Func<WildPlantSpawner, bool>>(AccessTools.PropertyGetter(typeof(WildPlantSpawner), "HaveAnyPlantsWhichIgnoreFertility"));
        public static long asked, fellBack;
        static bool othersPatch, checkedOthers;

        static bool Prepare() => PlaidMod.Settings.speedPlantsAhead;
        static MethodBase TargetMethod() => AccessTools.Method(typeof(WildPlantSpawner), "EnoughLowerOrderPlantsNearby");

        static bool OthersPatch()
        {
            if (checkedOthers) return othersPatch;
            checkedOthers = true;
            foreach (var m in new MethodBase[]
            {
                AccessTools.Method(typeof(WildPlantSpawner), nameof(WildPlantSpawner.GetDesiredPlantsCountIn)),
                AccessTools.Method(typeof(WildPlantSpawner), nameof(WildPlantSpawner.GetCommonalityPctOfPlant)),
                AccessTools.Method(typeof(WildPlantSpawner), "EnoughLowerOrderPlantsNearby"),
                AccessTools.Method(typeof(Region), nameof(Region.GetBaseDesiredPlantsCount)),
            })
            {
                var info = m == null ? null : Harmony.GetPatchInfo(m);
                if (m == null || Optimizations.OthersPatch(m)) { othersPatch = true; break; }
            }
            return othersPatch;
        }

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(WildPlantSpawner __instance, IntVec3 c, float plantDensityFactor, float radiusToScan, ThingDef plantDef, ref bool __result)
        {
            if (busy || OthersPatch()) { fellBack++; return true; }
            var map = mapOf(__instance);
            if (map == null || plantDef?.plant == null) { fellBack++; return true; }
            busy = true;
            try
            {
                // the game's own first part: the lower-order plants and their share
                float num = 0f;
                var lower = lowerList();
                lower.Clear();
                var biome = MapGenUtility.BiomeAt(map, c);
                var wild = biome.wildPlants;
                for (int i = 0; i < wild.Count; i++)
                {
                    if (wild[i].plant.plant.wildOrder < plantDef.plant.wildOrder)
                    {
                        num += __instance.GetCommonalityPctOfPlant(wild[i].plant);
                        lower.Add(wild[i].plant);
                    }
                }
                // GetDesiredPlantsCountIn(region, c, factor): everything but the region's own numbers, once
                float fert = map.fertilityGrid.FertilityAt(c);
                if (fert <= 0f && ignoreFertility(__instance)) fert = 1f;
                float num2 = MapGenUtility.BiomeAt(map, c).plantDensity * plantDensityFactor * fert;
                float numDesired; int numLower;
                Walk w = null;
                if (inCell && walks != null)
                    for (int i = 0; i < walksUsed; i++)
                    {
                        var x = walks[i];
                        if (x.map == map && x.c == c && x.radius == radiusToScan && x.factor == plantDensityFactor && x.num2 == num2) { w = x; break; }
                    }
                if (w != null)
                {
                    // the same walk as before for this cell: only the counts of this plant's lower-order plants differ
                    numDesired = w.numDesired; numLower = 0;
                    var rs = w.regions;
                    for (int k = 0; k < rs.Count; k++)
                    {
                        var lister = rs[k].ListerThings;
                        for (int i = 0; i < lower.Count; i++) numLower += lister.ThingsOfDef(lower[i]).Count;
                    }
                    reused++;
                }
                else
                {
                    var s = state ??= new State();
                    s.c = c; s.radius = radiusToScan; s.num2 = num2; s.numDesired = 0f; s.numLower = 0; s.lower = lower; s.visited = null;
                    if (inCell)
                    {
                        walks ??= new List<Walk>();
                        if (walksUsed == walks.Count) walks.Add(new Walk());
                        w = walks[walksUsed++];
                        w.map = map; w.c = c; w.radius = radiusToScan; w.factor = plantDensityFactor; w.num2 = num2; w.regions.Clear();
                        s.visited = w.regions;
                    }
                    RegionTraverser.BreadthFirstTraverse(c, map, s.entry, s.proc, 999999, (RegionType)14);
                    s.visited = null;
                    numDesired = s.numDesired; numLower = s.numLower;
                    if (w != null) w.numDesired = numDesired;
                }
                float num3 = numDesired * num;
                if (num3 < 4f) __result = true;
                else { float x = (float)numLower / num3; __result = !(x < 0.57f || float.IsNaN(x)); }   // the game's "not less, unordered counts as less"
                asked++;
                return false;
            }
            finally { busy = false; }
        }
    }
}
