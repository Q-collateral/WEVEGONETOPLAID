using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // Looking for a bill's ingredients. A search goes through more than a thousand regions (measured), and in 94 of 100 there is nothing the bill
    // can use. To find that out four things had to be opened that lie far apart in memory. Here every region has one number with a bit for each kind
    // of item in it. One look at that number, and most regions are passed over. A bit too many does no harm: the region is then looked at as before.
    public static class RegionItems
    {
        const int Slots = 1 << 17; static int[] who = new int[Slots]; static ulong[] kinds = new ulong[Slots]; static bool used;
        public static long passed, looked, marked, checkedN, wrong; public static bool Verify; public static string Wrong = "";
        public static void Forget() { if (used) { Array.Clear(who); Array.Clear(kinds); used = false; } }
        public static void Zero() { passed = looked = marked = checkedN = wrong = 0; Wrong = ""; }
        public static ulong Bit(int def) => 1UL << (int)((uint)def * 2654435769u >> 26);
        // (0 = nobody: a region's number is kept as number + 1)
        public static bool Get(int region, out ulong k) { int s = region & Slots - 1; k = kinds[s]; return who[s] == region + 1; }
        public static void Put(int region, ulong k) { int s = region & Slots - 1; who[s] = region + 1; kinds[s] = k; used = true; }

        // something new lies in a region (the only way anything gets into a region's lists)
        [HarmonyPatch(typeof(RegionListersUpdater), nameof(RegionListersUpdater.RegisterInRegions))]
        static class Patch_New
        {
            static void Postfix(Thing thing, Map map)
            {
                if (!used || thing?.def == null || map?.regionGrid == null || !thing.def.EverHaulable) return; IngredientKinds.Seen(thing.def.index); ulong b = Bit(thing.def.index); var g = map.regionGrid.regionGrid; int w = map.Size.x, h = map.Size.z; var r = thing.OccupiedRect(); int last = -1; marked++;
                for (int z = Math.Max(0, r.minZ - 1); z <= r.maxZ + 1 && z < h; z++) for (int x = Math.Max(0, r.minX - 1); x <= r.maxX + 1 && x < w; x++) { var o = g[z * w + x]; if (o == null || o.id == last) continue; last = o.id; int s = last & Slots - 1; if (who[s] == last + 1) kinds[s] |= b; }
            }
        }
        public static string Report(long ticks) => $"regions passed over in the search for ingredients: {passed:N0}, looked at {looked:N0}; items that came {marked:N0}{(checkedN > 0 ? $"; compared {checkedN:N0}, wrong {wrong}{Wrong}" : "")}";
    }

    // Bills that may mix ingredients: whenever something new was found, the game sorts everything found so far and then sees whether it is enough. Mostly
    // it isn't (measured: 70 sorts a search). Here the amounts are added up as things are found; while they can't be enough, the answer is no without a
    // sort. When they may be enough the game decides as ever. The order of things that are equally good and equally far depends on the
    // earlier sorts, so if there are any, the sorts left out are made up for first.
    [HarmonyPatch]
    public static class EnoughYet
    {
        static bool Prepare() => PlaidMod.Settings.speedIngredientSort;
        public static long asked, spared, madeUp; public static bool Off; static bool inside; static Bill bill; static int seen; static readonly List<int> left = new List<int>(); static double[] sum = new double[8];
        static MethodBase TargetMethod() => AccessTools.Method(typeof(WorkGiver_DoBill), "TryFindBestIngredientsHelper");
        static void Prefix() { inside = !Off && MapWork.Has(MapWork.Bills) && UnityData.IsInMainThread; bill = null; seen = 0; left.Clear(); }
        static void Finalizer() { inside = false; bill = null; left.Clear(); }
        public static void Zero() { asked = spared = madeUp = 0; }

        [HarmonyPatch(typeof(WorkGiver_DoBill), "TryFindBestBillIngredientsInSet_AllowMix")]
        static class Patch_Mix
        {
            static bool Prefix(List<Thing> __0, Bill __1, List<ThingCount> __2, IntVec3 __3, List<IngredientCount> __4, ref bool __result)
            {
                if (!inside) return true; asked++; if (__4 != null || __0.Count < seen || bill != null && !ReferenceEquals(bill, __1) || __1.ingredientFilter == null) { if (left.Count > 0 && bill != null) { MakeUp(__0, bill, __3); left.Clear(); } inside = false; return true; }
                bill = __1; var l = __1.recipe.ingredients; int n = l.Count; if (seen == 0) { if (sum.Length < n) sum = new double[n * 2]; Array.Clear(sum); }
                var value = __1.recipe.IngredientValueGetter; for (int i = seen; i < __0.Count; i++) { var t = __0[i]; double v = -1; for (int k = 0; k < n; k++) if (l[k].filter.Allows(t) && (l[k].IsFixedIngredient || __1.ingredientFilter.Allows(t))) { if (v < 0) v = (double)value.ValuePerUnitOf(t.def) * t.stackCount; sum[k] += v; } } seen = __0.Count;
                for (int k = 0; k < n; k++) { double need = l[k].GetBaseCount(); if (need > 0.01 && sum[k] < need * 0.999 - 0.001) { spared++; left.Add(seen); __2.Clear(); __result = false; return false; } }
                if (left.Count > 0) { MakeUp(__0, __1, __3); left.Clear(); } return true;
            }
        }
        // the sorts that were left out, on the same beginnings of the list
        static void MakeUp(List<Thing> list, Bill bill, IntVec3 root)
        {
            if (!BillIngredientSortKeys.Ties(list, bill, root)) return; madeUp++; foreach (int n in left) BillIngredientSortKeys.SortFirst(list, n);
        }
        public static string Report(long ticks) => $"enough ingredients yet: asked {asked:N0}, no without a sort {spared:N0}, sorts made up for {madeUp:N0} times";
    }
}
