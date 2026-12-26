using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // "Rescue" work: for every downed pawn of their faction, each pawn looking for work asks for a bed to carry them to.
    // That search looks at every bed on the map (about 1,900 here, mostly ancient ones) and checks reachability for each.
    // When it finds none (a downed slave with no bed set for slaves), it is repeated on every work scan of every pawn.
    // Here a "no bed" answer is remembered for that downed pawn and that rescuer until a bed changes anywhere: a bed is
    // built, placed, removed, set to colonists/prisoners/slaves, set medical or not, forbidden or allowed, claimed, or given
    // or taken an owner; whenever a pawn comes onto or leaves a map (arrives, leaves, is picked up or put down, dies) or
    // joins or leaves a faction or changes status (recruited, enslaved, freed, released); a door is forbidden, allowed or
    // claimed; a pawn's allowed area is changed, or an area that can be someone's allowed area is redrawn or deleted; a pawn
    // lets go of a bed it had claimed (gets up, gives up walking to it). It is also worked out again if the downed pawn's
    // own status, faction or need for medical rest changes, and in any case after one in-game hour, which catches what has
    // no direct trigger (a fire going out, a room sealed against vacuum, a medical care setting, walls around a prison
    // cell, a new love partner, body size, other mods' bed rules). Rescues the player orders (forced) always search.
    public static class RescueBedMemory
    {
        public static long skipped, searched, changes;
        static int epoch;
        sealed class Entry { public Pawn patient, traveler; public Map map; public GuestStatus? gs; public Faction fac; public bool medical; public int epoch, tick; }
        public const int RecheckTicks = 2500;   // one in-game hour
        // Something solid went away (a wall, a rock): there may be a new way to a bed. Answers from before that hold for 4 seconds more, not for the whole hour. (Not at once: in a mine a rock goes every second, and every one would mean asking anew for everybody.)
        const int AfterOpening = 250; static int opened = -1; public static void Opened() => opened = Now;
        static int Now => Current.Game?.tickManager?.TicksGame ?? 0;
        static readonly Dictionary<long, Entry> noBed = new Dictionary<long, Entry>();
        static Func<WorkGiver_TakeToBed, Pawn, Pawn, Building_Bed> findBed;
        static MethodInfo findBedMethod;

        public static void Changed() { epoch++; changes++; }
        // a game or map is going away: its pawns and map shouldn't be kept alive by remembered answers
        internal static void Forget() { noBed.Clear(); epoch++; opened = -1; }

        public static Building_Bed FindBed(WorkGiver_TakeToBed giver, Pawn pawn, Pawn patient, bool forced)
        {
            var s = PlaidMod.Settings;
            if (forced || (s != null && !s.speedRescueBeds) || patient == null || pawn == null
                || System.Threading.Thread.CurrentThread.ManagedThreadId != SpeedCaches.mainThread)
                return findBed(giver, pawn, patient);
            long key = ((long)patient.thingIDNumber << 32) | (uint)pawn.thingIDNumber;
            var map = patient.Map; var gs = patient.GuestStatus; var fac = patient.Faction; bool med = HealthAIUtility.ShouldSeekMedicalRest(patient);
            int now = Now;
            if (noBed.TryGetValue(key, out var e) && e.epoch == epoch && now - e.tick < (opened >= e.tick ? AfterOpening : RecheckTicks) && now >= e.tick && e.patient == patient && e.traveler == pawn && e.map == map && e.gs == gs && e.fac == fac && e.medical == med)
            { skipped++; return null; }
            searched++;
            var bed = findBed(giver, pawn, patient);
            if (bed == null)
            {
                if (noBed.Count > 4096) noBed.Clear();
                noBed[key] = new Entry { patient = patient, traveler = pawn, map = map, gs = gs, fac = fac, medical = med, epoch = epoch, tick = now };
            }
            else noBed.Remove(key);
            return bed;
        }

        [HarmonyPatch(typeof(WorkGiver_RescueDowned), nameof(WorkGiver_RescueDowned.HasJobOnThing))]
        static class Patch_HasJob
        {
            internal static int replaced;
            static bool Prepare()
            {
                findBedMethod = AccessTools.Method(typeof(WorkGiver_TakeToBed), "FindBed", new[] { typeof(Pawn), typeof(Pawn) });
                if (findBedMethod == null || findBedMethod.ReturnType != typeof(Building_Bed)) return false;
                if (findBed == null)
                {
                    var dm = new DynamicMethod("plaid_FindBed", typeof(Building_Bed), new[] { typeof(WorkGiver_TakeToBed), typeof(Pawn), typeof(Pawn) }, typeof(RescueBedMemory).Module, true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Call, findBedMethod); il.Emit(OpCodes.Ret);
                    findBed = (Func<WorkGiver_TakeToBed, Pawn, Pawn, Building_Bed>)dm.CreateDelegate(typeof(Func<WorkGiver_TakeToBed, Pawn, Pawn, Building_Bed>));
                }
                return findBed != null;
            }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            {
                var forcedArg = Array.FindIndex(original.GetParameters(), p => p.Name == "forced" && p.ParameterType == typeof(bool));
                var code = instructions.ToList();
                if (forcedArg < 0) return code;
                var helper = AccessTools.Method(typeof(RescueBedMemory), nameof(FindBed));
                int n = 0;
                for (int i = 0; i < code.Count; i++)
                {
                    if (code[i].Calls(findBedMethod))
                    {
                        var ld = CodeInstruction.LoadArgument(forcedArg + 1);   // instance method: arg 0 is the work giver
                        ld.labels.AddRange(code[i].labels); ld.blocks.AddRange(code[i].blocks);
                        code[i] = ld; code.Insert(i + 1, new CodeInstruction(OpCodes.Call, helper)); i++; n++;
                    }
                }
                replaced = n;
                if (n != 1) { Log.Warning($"[Gone to Plaid] Rescue bed memory: found {n} bed searches in WorkGiver_RescueDowned.HasJobOnThing (expected 1); left as it is."); return instructions; }
                return code;
            }
        }

        // ---- a tile that can be walked on now ----
        [HarmonyPatch(typeof(RegionDirtyer), nameof(RegionDirtyer.Notify_WalkabilityChanged))]
        static class Patch_WayOpened { static void Postfix(bool __1) { if (__1) Opened(); } }

        // ---- anything about a bed changing ----
        [HarmonyPatch]
        static class Patch_BedChanges
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (var n in new[] { nameof(Building_Bed.SpawnSetup), nameof(Building_Bed.DeSpawn) })
                { var m = AccessTools.DeclaredMethod(typeof(Building_Bed), n); if (m != null) yield return m; }
                foreach (var n in new[] { "ForOwnerType", "Medical", "ForPrisoners" })
                { var m = AccessTools.DeclaredPropertySetter(typeof(Building_Bed), n); if (m != null) yield return m; }
            }
            static void Postfix() => Changed();
        }

        [HarmonyPatch]
        static class Patch_BedThingChanges
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var f = AccessTools.DeclaredPropertySetter(typeof(CompForbiddable), nameof(CompForbiddable.Forbidden)); if (f != null) yield return f;
                foreach (var n in new[] { "SetFaction", "SetFactionDirect" })
                { var m = AccessTools.DeclaredMethod(typeof(Thing), n); if (m != null) yield return m; }
                foreach (var n in new[] { "ForceAddPawn", "ForceRemovePawn", "TryAssignPawn", "TryUnassignPawn" })
                { var m = AccessTools.DeclaredMethod(typeof(CompAssignableToPawn), n); if (m != null) yield return m; }
            }
            static void Postfix(object __instance)
            {
                var t = __instance is ThingComp c ? c.parent : __instance as Thing;
                if (t is Building_Bed || t is Pawn || t is Building_Door) Changed();   // doors: forbidden/allowed, claimed
            }
        }

        // ---- a pawn coming in or leaving ----
        [HarmonyPatch]
        static class Patch_PawnComesOrGoes
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (var n in new[] { nameof(Pawn.SpawnSetup), nameof(Pawn.DeSpawn), nameof(Pawn.SetFaction) })
                { var m = AccessTools.DeclaredMethod(typeof(Pawn), n); if (m != null) yield return m; }
                var g = AccessTools.DeclaredMethod(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.SetGuestStatus)); if (g != null) yield return g;
            }
            static void Postfix() => Changed();
        }

        // ---- allowed areas: a pawn's area changed, or an area that can be assigned as allowed was redrawn or deleted ----
        [HarmonyPatch]
        static class Patch_AreaAssigned
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var m = AccessTools.DeclaredPropertySetter(typeof(Pawn_PlayerSettings), "AreaRestrictionInPawnCurrentMap"); if (m != null) yield return m;
                var r = AccessTools.DeclaredMethod(typeof(Pawn_PlayerSettings), "Notify_AreaRemoved"); if (r != null) yield return r;
            }
            static void Postfix() => Changed();
        }

        [HarmonyPatch]
        static class Patch_AreaRedrawn
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var d = AccessTools.DeclaredMethod(typeof(Area), "MarkDirty"); if (d != null) yield return d;   // runs only when a cell really changed
                var x = AccessTools.DeclaredMethod(typeof(Area), "Delete"); if (x != null) yield return x;
            }
            static void Postfix(Area __instance) { if (__instance != null && __instance.AssignableAsAllowed()) Changed(); }
        }

        // ---- a pawn letting go of a bed: a claim on it released (getting up, giving up the walk to it, job ended) ----
        static readonly AccessTools.FieldRef<ReservationManager, List<ReservationManager.Reservation>> resOf =
            AccessTools.FieldRefAccess<ReservationManager, List<ReservationManager.Reservation>>("reservations");
        static bool HoldsBed(ReservationManager rm, Pawn claimant, Job job, bool anyJob)
        {
            if (rm == null || claimant == null) return false;
            var list = resOf(rm); if (list == null) return false;
            for (int i = 0; i < list.Count; i++)
            {
                var r = list[i];
                if (r != null && r.Claimant == claimant && (anyJob || r.Job == job) && r.Target.Thing is Building_Bed) return true;
            }
            return false;
        }

        [HarmonyPatch(typeof(ReservationManager), nameof(ReservationManager.Release))]
        static class Patch_Release { static void Postfix(LocalTargetInfo __0) { if (__0.Thing is Building_Bed) Changed(); } }

        [HarmonyPatch(typeof(ReservationManager), nameof(ReservationManager.ReleaseAllForTarget))]
        static class Patch_ReleaseAllForTarget { static void Postfix(Thing __0) { if (__0 is Building_Bed) Changed(); } }

        [HarmonyPatch(typeof(ReservationManager), nameof(ReservationManager.ReleaseClaimedBy))]
        static class Patch_ReleaseClaimedBy
        {
            static void Prefix(ReservationManager __instance, Pawn __0, Job __1, out bool __state) => __state = HoldsBed(__instance, __0, __1, false);
            static void Postfix(bool __state) { if (__state) Changed(); }
        }

        [HarmonyPatch(typeof(ReservationManager), nameof(ReservationManager.ReleaseAllClaimedBy))]
        static class Patch_ReleaseAllClaimedBy
        {
            static void Prefix(ReservationManager __instance, Pawn __0, out bool __state) => __state = HoldsBed(__instance, __0, null, true);
            static void Postfix(bool __state) { if (__state) Changed(); }
        }

        public static string Summary() => $"rescue bed searches skipped {skipped:N0}, run {searched:N0}, bed changes seen {changes:N0}";
        internal static int Replaced => Patch_HasJob.replaced;
    }
}
