using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Pawn generation: every "is this name / backstory already used?" check (Name.UsedThisGame, NameUseChecker's word
    // checks) goes through PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead, which builds a fresh list of every pawn in
    // the game each time: every map's pawns (looking inside every container on the map for unspawned ones), every world
    // pawn, alive and dead. Humanoid Alien Races asks once for every candidate backstory, so one pawn's backstory pick
    // built that list hundreds of times; on one recorded escape pod map it was 5.9 s of the 61 s map generation.
    // While the game picks one name or one backstory (PawnBioAndNameGenerator.GeneratePawnName, GenerateFullPawnName,
    // TryGetRandomUnusedSolidName, TryGetRandomUnusedSolidBioFor, and everything those call) no pawn is made, named,
    // spawned or removed, so the list is built once for that pick and the same pawns are handed back for the rest of
    // it. Outside those picks, and on another thread, the game's own list is used every time.
    public static class NameCheckMemo
    {
        [ThreadStatic] static int depth;
        [ThreadStatic] static List<Pawn> memo;
        [ThreadStatic] static int memoCount;
        public static long reused, built;
        public static string status = "not applied";
        static bool On => PlaidMod.Settings == null || PlaidMod.Settings.speedNameChecks;

        [HarmonyPatch]
        static class Patch_Window
        {
            static readonly string[] names = { "GeneratePawnName", "GenerateFullPawnName", "TryGetRandomUnusedSolidName", "TryGetRandomUnusedSolidBioFor" };
            static IEnumerable<MethodBase> TargetMethods()
            {
                var found = AccessTools.GetDeclaredMethods(typeof(PawnBioAndNameGenerator)).Where(m => names.Contains(m.Name) && !m.IsAbstract).Cast<MethodBase>().ToList();
                status = found.Count > 0 ? "on (" + found.Count + " name and backstory picks)" : "not applied (methods not found)";
                return found;
            }
            [HarmonyPriority(Priority.First)]
            static void Prefix(out bool __state) { __state = On; if (__state) depth++; }
            [HarmonyPriority(Priority.Last)]
            static void Finalizer(bool __state) { if (__state && --depth <= 0) { depth = 0; memo = null; } }
        }

        [HarmonyPatch(typeof(PawnsFinder), nameof(PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead), MethodType.Getter)]
        static class Patch_List
        {
            [HarmonyPriority(Priority.First)]
            static bool Prefix(ref List<Pawn> __result)
            {
                var m = memo;
                if (depth <= 0 || m == null || m.Count != memoCount) return true;
                __result = m; reused++;
                return false;
            }
            [HarmonyPriority(Priority.Last)]
            static void Postfix(List<Pawn> __result)
            {
                if (depth <= 0 || __result == null) return;
                var m = memo;
                if (m != null && ReferenceEquals(m, __result)) return;
                memo = new List<Pawn>(__result); memoCount = memo.Count; built++;
            }
        }

        public static string Summary() => $"Name and backstory checks: {status}; pawn lists reused {reused:N0}, built {built:N0}";
    }
}
