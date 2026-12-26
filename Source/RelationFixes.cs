using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // ------------------------------------------------------------------------------------------------------------
    // Family questions without throwaway iterators. In a big fight every death asks, for every colonist, "what is
    // the dead pawn to them?" and "how much did they like them?"; each answer walks the relation types, and each
    // family relation walks parents and children, making new iterator objects at every step (12% of what a
    // 350-a-side fight allocates). The same walks are made here, in the same order, without them.

    // "Who are this pawn's children?": everyone with a direct relation to this pawn whose relation is "parent" to
    // it. When there is nobody like that (most pawns), an empty list is handed back instead of a new iterator; it
    // goes through the same nobody. Anyone with a child gets the game's own iterator.
    [HarmonyPatch(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.Children), MethodType.Getter)]
    public static class ChildrenNoneNoAlloc
    {
        static readonly AccessTools.FieldRef<Pawn_RelationsTracker, HashSet<Pawn>> withMeOf = AccessTools.FieldRefAccess<Pawn_RelationsTracker, HashSet<Pawn>>("pawnsWithDirectRelationsWithMe");
        static readonly AccessTools.FieldRef<Pawn_RelationsTracker, Pawn> pawnOf = AccessTools.FieldRefAccess<Pawn_RelationsTracker, Pawn>("pawn");
        static readonly AccessTools.FieldRef<Pawn_RelationsTracker, List<DirectPawnRelation>> directOf = AccessTools.FieldRefAccess<Pawn_RelationsTracker, List<DirectPawnRelation>>("directRelations");
        public static long none, some;
        static bool Prepare() => PlaidMod.Settings.speedRelationsNoAlloc;
        static bool Prefix(Pawn_RelationsTracker __instance, ref IEnumerable<Pawn> __result)
        {
            if (AnyChild(__instance)) { some++; return true; }
            none++;
            __result = Array.Empty<Pawn>();
            return false;
        }
        internal static bool AnyChild(Pawn_RelationsTracker rt)
        {
            var withMe = withMeOf(rt);
            if (withMe == null || withMe.Count == 0) return false;
            Pawn me = pawnOf(rt);
            foreach (var p in withMe)
            {
                var l = directOf(p.relations);
                for (int i = 0; i < l.Count; i++) if (l[i].otherPawn == me && l[i].def == PawnRelationDefOf.Parent) return true;
            }
            return false;
        }
    }

    // "Are these two kin?" is "is the other one in this pawn's family by blood?": the game walks up through fathers
    // and mothers and down through each one's children with a stack, a children stack and a visited set, handing
    // out each pawn as it's reached. The same walk, the same stacks, the same order, stopping where the game's
    // Contains would stop; only the iterator objects are gone. When the game has the family stored (it does that
    // only while listing related pawns), the game answers.
    [HarmonyPatch(typeof(PawnRelationWorker_Kin), nameof(PawnRelationWorker_Kin.InRelation))]
    public static class KinNoAlloc
    {
        static readonly AccessTools.FieldRef<Pawn_RelationsTracker, bool> canCacheOf = AccessTools.FieldRefAccess<Pawn_RelationsTracker, bool>("canCacheFamilyByBlood");
        static readonly AccessTools.FieldRef<Pawn_RelationsTracker, Pawn> pawnOf = AccessTools.FieldRefAccess<Pawn_RelationsTracker, Pawn>("pawn");
        [HarmonyPatch(typeof(PawnRelationWorker_Kin), nameof(PawnRelationWorker_Kin.InRelation))]
        static class Original
        {
            [HarmonyReversePatch]
            internal static bool Call(PawnRelationWorker_Kin instance, Pawn me, Pawn other) => throw new NotImplementedException("stub");
        }
        static readonly List<Pawn> familyStack = new List<Pawn>(), childStack = new List<Pawn>();
        static readonly HashSet<Pawn> visited = new HashSet<Pawn>();
        static bool busy, off;
        public static long asks, walked, verified, mismatches;
        static bool Prepare() => PlaidMod.Settings.speedRelationsNoAlloc;

        static bool Prefix(PawnRelationWorker_Kin __instance, Pawn me, Pawn other, ref bool __result)
        {
            if (off || busy || !UnityData.IsInMainThread || __instance.GetType() != typeof(PawnRelationWorker_Kin)) return true;
            if (me == other) { __result = false; return false; }
            if (me.RaceProps.Animal != other.RaceProps.Animal) { __result = false; return false; }
            var rt = me.relations;
            if (canCacheOf(rt)) return true;
            asks++;
            busy = true;
            try { __result = FamilyContains(rt, other); }
            finally { busy = false; familyStack.Clear(); childStack.Clear(); visited.Clear(); }
            if (asks <= 100 || asks % 300 == 0)
            {
                verified++;
                bool real = Original.Call(__instance, me, other);
                if (real != __result)
                {
                    mismatches++; off = true; __result = real;
                    Log.Warning($"[Gone to Plaid] Kin check without iterators switched off for this session: the game said {real} for {me} and {other}");
                }
            }
            return false;
        }

        static bool FamilyContains(Pawn_RelationsTracker rt, Pawn other)
        {
            if (!rt.RelatedToAnyoneOrAnyoneRelatedToMe) return false;
            Pawn pawn = pawnOf(rt);
            familyStack.Add(pawn); visited.Add(pawn);
            while (familyStack.Count > 0)
            {
                Pawn p = familyStack[familyStack.Count - 1];
                familyStack.RemoveAt(familyStack.Count - 1);
                walked++;
                if (p != pawn && p == other) return true;
                Pawn father = p.GetFather();
                if (father != null && !visited.Contains(father)) { familyStack.Add(father); visited.Add(father); }
                Pawn mother = p.GetMother();
                if (mother != null && !visited.Contains(mother)) { familyStack.Add(mother); visited.Add(mother); }
                childStack.Clear();
                childStack.Add(p);
                while (childStack.Count > 0)
                {
                    Pawn child = childStack[childStack.Count - 1];
                    childStack.RemoveAt(childStack.Count - 1);
                    if (child != p && child != pawn) { walked++; if (child == other) return true; }
                    foreach (Pawn c in child.relations.Children)
                        if (!visited.Contains(c)) { childStack.Add(c); visited.Add(c); }
                }
            }
            return false;
        }

        public static string Describe() => $"kin checks without iterators {asks:N0} ({walked:N0} family members walked), {verified:N0} compared with the game's answer, {mismatches} differences" + (off ? " (switched off)" : "");
    }

    // "Which relations does this pawn have to that one?" stops before its first step for the same pawn, a pawn that
    // isn't flesh, or a pawn related to nobody; then an empty list is handed back instead of a new iterator.
    [HarmonyPatch(typeof(PawnRelationUtility), nameof(PawnRelationUtility.GetRelations))]
    public static class RelationsNoneNoAlloc
    {
        public static long none;
        static bool Prepare() => PlaidMod.Settings.speedRelationsNoAlloc;
        static bool Prefix(Pawn me, Pawn other, ref IEnumerable<PawnRelationDef> __result)
        {
            if (me == other || !me.RaceProps.IsFlesh || !other.RaceProps.IsFlesh
                || !me.relations.RelatedToAnyoneOrAnyoneRelatedToMe || !other.relations.RelatedToAnyoneOrAnyoneRelatedToMe)
            { none++; __result = Array.Empty<PawnRelationDef>(); return false; }
            return true;
        }
    }

    // "What is this pawn to that one?" (the most important relation): the game's relation walk, done as a plain
    // loop over the same relation types in the same order (kin last, and only when no other blood relation was
    // found), keeping the first of the most important ones as the game's loop does.
    [HarmonyPatch(typeof(PawnRelationUtility), nameof(PawnRelationUtility.GetMostImportantRelation))]
    public static class MostImportantRelationNoAlloc
    {
        [HarmonyPatch(typeof(PawnRelationUtility), nameof(PawnRelationUtility.GetMostImportantRelation))]
        static class Original
        {
            [HarmonyReversePatch]
            internal static PawnRelationDef Call(Pawn me, Pawn other) => throw new NotImplementedException("stub");
        }
        public static long full, verified, mismatches; static bool off;
        static bool Prepare() => PlaidMod.Settings.speedRelationsNoAlloc;
        [HarmonyPriority(Priority.Low)]   // after the quick "no" in RelationQuickNo
        static bool Prefix(Pawn me, Pawn other, ref PawnRelationDef __result, bool __runOriginal)
        {
            if (!__runOriginal) return false;   // already answered (RelationQuickNo)
            if (off) return true;
            if (me == other || !me.RaceProps.IsFlesh || !other.RaceProps.IsFlesh
                || !me.relations.RelatedToAnyoneOrAnyoneRelatedToMe || !other.relations.RelatedToAnyoneOrAnyoneRelatedToMe)
            { __result = null; return false; }
            full++;
            PawnRelationDef best = null; bool anyBlood = false;
            var defs = DefDatabase<PawnRelationDef>.AllDefsListForReading;
            int count = defs.Count;
            for (int i = 0; i < count; i++)
            {
                var d = defs[i];
                if (d == PawnRelationDefOf.Kin) continue;
                if (!d.Worker.InRelation(me, other)) continue;
                if (d.familyByBloodRelation) anyBlood = true;
                if (best == null || d.importance > best.importance) best = d;
            }
            if (!anyBlood && PawnRelationDefOf.Kin.Worker.InRelation(me, other))
            {
                var d = PawnRelationDefOf.Kin;
                if (best == null || d.importance > best.importance) best = d;
            }
            __result = best;
            if (full <= 100 || full % 300 == 0)
            {
                verified++;
                var real = Original.Call(me, other);
                if (real != best)
                {
                    mismatches++; off = true; __result = real;
                    Log.Warning($"[Gone to Plaid] Most important relation without iterators switched off for this session: the game said {real?.defName ?? "none"} for {me} and {other}, here {best?.defName ?? "none"}");
                }
            }
            return false;
        }
        public static string Describe() => $"most important relation worked out without iterators {full:N0} times, {verified:N0} compared with the game's answer, {mismatches} differences" + (off ? " (switched off)" : "")
            + $"; empty relation lists {RelationsNoneNoAlloc.none:N0}; children lists: nobody {ChildrenNoneNoAlloc.none:N0}, someone {ChildrenNoneNoAlloc.some:N0}; " + KinNoAlloc.Describe();
    }
}
