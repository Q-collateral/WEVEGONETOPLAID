using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // An animal that wanders looks for one of its own kind within 35 tiles that has no person within 15 tiles. For every one it finds the game walks through all pawns of the map to see whether a person is near: 15,900 on a map of 7000 x 7000, three quarters
    // of what the whole search costs. Here only the people are walked through (300). And whether it is the same kind is asked first, before the way there and the die.
    public static class Herds
    {
        static Type herd; static AccessTools.FieldRef<object, Pawn> seeker, asker; static AccessTools.FieldRef<object, Predicate<Thing>> rule; public static long asked, others, left, looked; public static bool Off;
        public static string Report() => asked == 0 ? "" : $"animals looking for their herd: {asked:N0} asked about, {others:N0} of another kind, {left:N0} with people near, {looked:N0} people looked at"; public static void Zero() => asked = others = left = looked = 0;
        static bool Kin(Pawn p, Thing t) => t is Pawn o && o.RaceProps == p.RaceProps && o != p && o.Faction == p.Faction;
        static bool NoneNear(List<Pawn> l, IntVec3 at) { for (int i = 0; i < l.Count; i++) { var c = l[i].Position; int x = c.x - at.x, y = c.y - at.y, z = c.z - at.z; if (x * x + z * z < 225) { looked += i + 1; return false; } } looked += l.Count; return true; }

        static MethodBase Inner(Type of, string name, out Type t) { t = of.GetNestedTypes(AccessTools.all).FirstOrDefault(x => x.GetMethod(name, AccessTools.all) != null); return t?.GetMethod(name, AccessTools.all); }
        [HarmonyPatch]
        static class Patch_Lonely
        {
            static MethodBase target; static bool Prepare() { if (!PlaidMod.Settings.speedPawnStates) return false; if (target == null) { target = Inner(typeof(JobGiver_WanderHerd), "<GetWanderRoot>b__0", out herd); var f = herd?.GetFields(AccessTools.all).FirstOrDefault(x => x.FieldType == typeof(Pawn)); if (f == null) target = null; else seeker = AccessTools.FieldRefAccess<object, Pawn>(f); } return target != null; }
            static MethodBase TargetMethod() => target;
            static bool Prefix(object __instance, Thing __0, ref bool __result)
            {
                if (Off || !(__0 is Pawn)) return true; var p = seeker(__instance); var l = Benchmark.PawnStates.PeopleOn(p?.Map?.mapPawns); if (l == null) return true; asked++; if (!Kin(p, __0)) { others++; __result = false; return false; } __result = NoneNear(l, __0.Position); if (!__result) left++; return false;
            }
        }
        [HarmonyPatch]
        static class Patch_KindFirst
        {
            static MethodBase target; static bool Prepare() { if (!PlaidMod.Settings.speedPawnStates) return false; if (target == null) { target = Inner(typeof(WanderUtility), "<GetHerdWanderRoot>b__0", out var t); var f = t?.GetFields(AccessTools.all); var a = f?.FirstOrDefault(x => x.FieldType == typeof(Pawn)); var b = f?.FirstOrDefault(x => x.FieldType == typeof(Predicate<Thing>)); if (a == null || b == null) target = null; else { asker = AccessTools.FieldRefAccess<object, Pawn>(a); rule = AccessTools.FieldRefAccess<object, Predicate<Thing>>(b); } } return target != null; }
            static MethodBase TargetMethod() => target;
            static bool Prefix(object __instance, Thing __0, ref bool __result)
            {
                if (Off || herd == null || rule(__instance)?.Target?.GetType() != herd || Kin(asker(__instance), __0)) return true; asked++; others++; __result = false; return false;
            }
        }

        // the game puts the list of people together from everybody each time it is asked for (some items and conditions do that every tick)
        [HarmonyPatch(typeof(MapPawns), nameof(MapPawns.AllHumanlikeSpawned), MethodType.Getter)]
        static class Patch_People
        {
            static bool Prepare() => PlaidMod.Settings.speedPawnStates;
            static bool Prefix(MapPawns __instance, List<Pawn> ___humanlikeSpawnedPawnsResult, ref List<Pawn> __result) { if (Off) return true; var l = Benchmark.PawnStates.PeopleOn(__instance); if (l == null) return true; ___humanlikeSpawnedPawnsResult.Clear(); ___humanlikeSpawnedPawnsResult.AddRange(l); __result = ___humanlikeSpawnedPawnsResult; return false; }
        }
    }
}
