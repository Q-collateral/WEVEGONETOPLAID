using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // One look at a thing that says "certainly no job here", for work whose search goes through long lists in which hardly anything fits: every pawn of the
    // colony for "is he guilty and to be executed", every pawn and corpse of the map for "does he have an operation planned". Each of these is a
    // condition the game's own check of that work has as well, so what is passed over here would have been refused there; everything else gets the game's full check.
    // Only for the game's own classes, and not if another mod changes that check.
    internal static class JobHints
    {
        static readonly AccessTools.FieldRef<WorkGiver_TakeToPen, bool> roaming = AccessTools.FieldRefAccess<WorkGiver_TakeToPen, bool>("targetRoamingAnimals");
        static bool Never(Type t)
        {
            for (var x = t; x != null && x != typeof(object); x = x.BaseType) foreach (var n in new[] { "HasJobOnThing", "JobOnThing" }) { var m = AccessTools.DeclaredMethod(x, n, new[] { typeof(Pawn), typeof(Thing), typeof(bool) }); if (m != null && Optimizations.OthersPatch(m)) return true; } return false;
        }
        internal static Func<WorkGiver_Scanner, Pawn, Thing, bool> For(Type t)
        {
            var f = Hint(t); try { return f == null || Never(t) ? null : f; } catch { return null; }
        }
        internal static Func<Type, Func<WorkGiver_Scanner, Pawn, Thing, bool>> Extra;      // (for the tests)
        static Func<WorkGiver_Scanner, Pawn, Thing, bool> Hint(Type t)
        {
            var e = Extra?.Invoke(t); if (e != null) return e;
            if (t == typeof(WorkGiver_DoBill)) return Bill;
            if (t == typeof(WorkGiver_HaulCorpses)) return (w, p, x) => x is Corpse; if (t == typeof(WorkGiver_HaulGeneral)) return (w, p, x) => !(x is Corpse);
            if (t == typeof(WorkGiver_ExecuteGuiltyColonist)) return (w, p, x) => !(x is Pawn o) || o.guilt != null && o.guilt.awaitingExecution;
            if (t == typeof(WorkGiver_TakeToPen) || t == typeof(WorkGiver_TakeRoamingAnimalsToPen) || t == typeof(WorkGiver_RebalanceAnimalsInPens)) return (w, p, x) => x is Pawn o && o.IsAnimal && (!roaming((WorkGiver_TakeToPen)w) || o.MentalStateDef == MentalStateDefOf.Roaming);
            if (t == typeof(WorkGiver_Train)) return (w, p, x) => x is Pawn o && o.training != null && o.IsAnimal;
            if (t == typeof(WorkGiver_Teach)) return (w, p, x) => x is Pawn o && SchoolUtility.NeedsTeacher(o);
            if (t == typeof(Workgiver_AdministerHemogen)) return (w, p, x) => x is Pawn o && o != p && o.genes != null && o.genes.GetFirstGeneOfType<Gene_Hemogen>() != null;
            if (t == typeof(WorkGiver_TendOther) || t == typeof(WorkGiver_TendOtherUrgent) || t == typeof(WorkGiver_TendOther_Humanlike) || t == typeof(WorkGiver_TendOther_Animal)) return (w, p, x) => x is Pawn o && o != p && o.playerSettings != null && WorkGiver_Tend.GoodLayingStatusForTend(o, p);
            if (t == typeof(WorkGiver_RescueDowned)) return (w, p, x) => x is Pawn o && o.Downed && o.Faction == p.Faction && HealthAIUtility.WantsToBeRescued(o);
            if (t == typeof(WorkGiver_VisitSickPawn)) return (w, p, x) => x is Pawn o && o != p && o.IsColonist && o.InBed();
            if (t == typeof(WorkGiver_TakeEntityToHoldingPlatform)) return (w, p, x) => { var c = x.TryGetComp<CompHoldingPlatformTarget>(); return c != null && c.targetHolder != null; };
            if (t == typeof(WorkGiver_HaulMechToCharger)) return (w, p, x) => x is Pawn o && o.RaceProps.IsMechanoid && o.IsColonyMech;
            if (t == typeof(WorkGiver_Refuel) || t == typeof(WorkGiver_Refuel_Turret)) return (w, p, x) => { var c = x.TryGetComp<CompRefuelable>(); return c != null && c.allowAutoRefuel && !c.IsFull; };
            if (t == typeof(WorkGiver_Replant)) return (w, p, x) => x is Blueprint_Install b && (b.def.entityDefToBuild as ThingDef)?.plant != null; return null;
        }
        // a pawn, corpse or bench without a single bill has none to do
        static bool Bill(WorkGiver_Scanner w, Pawn p, Thing x)
        {
            if (!(x is IBillGiver g)) return false; var b = g.BillStack; if (b != null && b.Count == 0) return false; return ((WorkGiver_DoBill)w).ThingIsUsableBillGiver(x);
        }
    }
}
