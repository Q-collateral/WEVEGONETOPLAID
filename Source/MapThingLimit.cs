using System;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    /// <summary>
    /// A map keeps every spawned thing in one list (Map.spawnedThings), and the game gives that list the same limit as a
    /// container: 999,999 things. A 1000x1000 map already holds about 965,000. With As above, So below II's extra levels
    /// (each a full map of rock or open air), the count goes far past it, and every thing after the 999,999th fails with
    /// "Couldn't add thing ... to spawned things": the log fills up and stops, and those things are left half-registered
    /// (no holder, missed when the map is unloaded). The limit is lifted for map lists only; containers keep theirs.
    /// </summary>
    [HarmonyPatch(typeof(Map), nameof(Map.ConstructComponents))]
    public static class MapThingLimit
    {
        static readonly AccessTools.FieldRef<ThingOwner, int> maxStacks = AccessTools.FieldRefAccess<ThingOwner, int>("maxStacks");
        public static int lifted;

        static void Postfix(Map __instance)
        {
            try
            {
                var owner = __instance?.spawnedThings;
                if (owner != null && maxStacks(owner) < int.MaxValue) { maxStacks(owner) = int.MaxValue; lifted++; }
            }
            catch (Exception e) { Log.Warning("[Gone to Plaid] could not lift the map's 999,999-thing limit: " + e.Message); }
        }

        // The game treats 999,999 as "no limit" when it works out how much of a stack a list can take; any other number is
        // used in a sum (free stack slots x stack limit) that overflows at this size and turned away every stackable item
        // (meals, steel, modules ...) with the same error. A lifted map list takes the whole stack, as "no limit" does.
        [HarmonyPatch(typeof(ThingOwner), nameof(ThingOwner.GetCountCanAccept))]
        public static class Patch_CountCanAccept
        {
            public static bool Prefix(ThingOwner __instance, Thing __0, ref int __result)
            {
                if (maxStacks(__instance) != int.MaxValue) return true;
                __result = __0 == null || __0.stackCount <= 0 ? 0 : __0.stackCount;
                return false;
            }
        }
    }
}
