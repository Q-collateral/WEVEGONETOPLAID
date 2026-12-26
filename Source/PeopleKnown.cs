using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace GoneToPlaid
{
    // Making people. For every new person the game draws 40 lots among everybody there is, to see whether he is somebody's brother, father or lover. For that it puts the list of everybody together anew, alive and dead: all people and animals of the map, everybody
    // inside a casket (it looks into every container on the map), everybody away from it. So each person costs more than the one before: 11,772 people in the shrines of an ice sheet of 7000 x 7000 took 50 seconds, three quarters of it this list.
    //  - While a large map is made the people are kept in a list for each race. Whoever was made waits until he has a place (on the map, in a casket, in the world); whoever dies or is thrown away goes. Every 64 times all are looked at again.
    //  - In a game with thousands of pawns only the people are put together, not the animals (those can't be related to them).
    // The lots, the chances and everything after them are the game's own code. On maps up to 500 across the list stays the game's, so the same seed gives the same people as without the mod.
    public static class PeopleKnown
    {
        public static bool Off, Every; public static int UpTo = 500, Many = 3000; static bool off; static string why = "";
        static readonly Dictionary<ThingDef, List<Pawn>> kept = new Dictionary<ThingDef, List<Pawn>>(); static readonly Dictionary<Pawn, int> at = new Dictionary<Pawn, int>(ReferenceEqualityComparer.Instance); static readonly List<(Pawn p, int since)> fresh = new List<(Pawn, int)>(); static readonly List<Pawn> passing = new List<Pawn>(), suspects = new List<Pawn>(), few = new List<Pawn>();
        static Map of; public static long asked, inPlay, came, went, late, compared, wrong; static int turn;
        public static void Zero() { asked = inPlay = came = went = late = compared = wrong = people = beasts = 0; peopleMs = beastMs = longest = 0; }
        public static string Report() => asked + inPlay == 0 ? "" : $"who could be related to a new person: asked {asked:N0} times while making the map, {inPlay:N0} while playing; {came:N0} came, {went:N0} went, {late:N0} never got a place; compared {compared:N0}, wrong {wrong}{(why == "" ? "" : " (" + why + ")")}";
        public static void Forget() { kept.Clear(); at.Clear(); fresh.Clear(); passing.Clear(); suspects.Clear(); few.Clear(); of = null; }
        static bool Making_ => Making.On && Making.map != null && Math.Max(Making.map.Size.x, Making.map.Size.z) > UpTo;

        // called in the place of PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead. The game then takes those of the same race out of it
        // (OnlyThese: the answer has nobody of another race in it)
        internal static bool OnlyThese; internal static List<Pawn> Everybody(Pawn made)
        {
            OnlyThese = false; if (Off || off || made?.def?.race == null || !Making.On && !UnityData.IsInMainThread) return PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead;
            try
            {
                if (Making_) { asked++; Ready(); Settle(); if (Every) Compare(made.def); else if ((asked & 511) == 0 && SelfCheck.People.May()) { try { Compare(made.def); } finally { SelfCheck.People.End(); } } OnlyThese = true; return Of(made.def); }
                if (Current.ProgramState == ProgramState.Playing && Find.Maps.Count > 0 && Pawns() > Many) { inPlay++; OnlyThese = true; return Now(made.def); }
            }
            catch (Exception e) { off = true; why = e.Message; Forget(); Log.Warning("[Gone to Plaid] Who could be related to a new person: " + e); }
            return PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead;
        }
        static int Pawns() { int n = 0; foreach (var m in Find.Maps) n += m.mapPawns.AllPawnsSpawned.Count; return n; }
        static List<Pawn> Of(ThingDef d) { if (!kept.TryGetValue(d, out var l)) kept[d] = l = new List<Pawn>(); return l; }
        static bool Person(Pawn p) => p?.def?.race != null && p.def.race.Humanlike;
        static void In(Pawn p) { if (at.ContainsKey(p)) return; var l = Of(p.def); at[p] = l.Count; l.Add(p); came++; }
        static void Out(Pawn p) { if (!at.Remove(p, out int i)) return; var l = Of(p.def); var last = l[l.Count - 1]; l[i] = last; l.RemoveAt(l.Count - 1); if (!ReferenceEquals(last, p)) at[last] = i; went++; }
        // is he somewhere? (the same places the game looks in: spawned or inside something on a map, or known to the world, alive or dead)
        static bool There(Pawn p) => !p.Discarded && (Find.WorldPawns.Contains(p) || !p.Dead && (p.Spawned || p.MapHeld != null));
        static void Ready()
        {
            if (ReferenceEquals(of, Making.map)) return; Forget(); of = Making.map; foreach (var p in PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead) if (Person(p)) In(p); came = 0; var temp = PawnsFinder.Temporary; foreach (var p in temp) if (Person(p) && !There(p)) passing.Add(p);
        }
        static void Settle()
        {
            if (++turn % 64 == 0) { foreach (var p in at.Keys) suspects.Add(p); }
            if (fresh.Count == 0 && passing.Count == 0 && suspects.Count == 0) return; var temp = PawnsFinder.Temporary; bool Temp(Pawn p) { for (int i = 0; i < temp.Count; i++) if (ReferenceEquals(temp[i], p)) return true; return false; }
            for (int i = 0; i < suspects.Count; i++) { var p = suspects[i]; if (at.ContainsKey(p) && !There(p) && !Temp(p)) { Out(p); if (!p.Discarded && !p.Dead) fresh.Add((p, turn)); } } suspects.Clear();
            for (int i = passing.Count - 1; i >= 0; i--) { var p = passing[i]; if (There(p)) { passing.RemoveAt(i); In(p); } else if (!Temp(p)) { passing.RemoveAt(i); Out(p); if (!p.Discarded && !p.Dead) fresh.Add((p, turn)); } }
            int to = 0; for (int i = 0; i < fresh.Count; i++) { var (p, since) = fresh[i]; if (at.ContainsKey(p) || p.Discarded) continue; if (There(p)) { In(p); continue; } if (Temp(p)) { In(p); passing.Add(p); continue; } if (p.Dead) continue; if (turn - since > 4096) { late++; continue; } fresh[to++] = (p, since); } if (to < fresh.Count) fresh.RemoveRange(to, fresh.Count - to);
        }
        // now and then against the game's own list
        static void Compare(ThingDef d)
        {
            compared++; var real = new HashSet<Pawn>(ReferenceEqualityComparer.Instance); foreach (var p in PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead) if (p.def == d) real.Add(p); var l = Of(d); int more = l.Count(p => !real.Contains(p)), less = real.Count - (l.Count - more); if (more == 0 && less == 0) return;
            wrong++; if (wrong == 1) { why = $"{less} missing, {more} too many of {real.Count}"; Log.Warning("[Gone to Plaid] The list of people while making a map differed from the game's: " + why + "."); } Forget(); if (wrong > 3) off = true; else Ready();
        }
        // while playing: put together for each question, but only the people
        static List<Pawn> Now(ThingDef d)
        {
            few.Clear(); void Some(IReadOnlyList<Pawn> l) { for (int i = 0; i < l.Count; i++) if (l[i].def == d) few.Add(l[i]); }
            foreach (var m in Find.Maps) { Some(Benchmark.PawnStates.PeopleOn(m.mapPawns) ?? m.mapPawns.AllPawnsSpawned); Some(m.mapPawns.AllPawnsUnspawned); }
            Some(Find.WorldPawns.AllPawnsAliveOrDead); Some(PawnsFinder.Temporary); if (Find.CurrentGravship != null) foreach (var p in Find.CurrentGravship.Pawns) if (p.def == d) few.Add(p); return few;
        }

        // how long it takes to make somebody (with the relatives that are made for him)
        [ThreadStatic] static int deep; static long people, beasts; static double peopleMs, beastMs, longest; public static string Meter() => people + beasts == 0 ? "" : $"made: {people:N0} people, {peopleMs / Math.Max(1, people):0.00} ms each (longest {longest:0} ms), {beasts:N0} animals and others, {beastMs / Math.Max(1, beasts):0.00} ms each";
        static bool Prepare() => PlaidMod.Settings.speedNameChecks;
        [HarmonyPatch(typeof(PawnGenerator), "GeneratePawnRelations")]
        static class Patch_Relations
        {
            static bool Prepare() => PeopleKnown.Prepare();
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase __originalMethod) => Crowd.Replace(code, "PawnGenerator.GeneratePawnRelations", (AccessTools.PropertyGetter(typeof(PawnsFinder), nameof(PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead)), new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PeopleKnown), nameof(Everybody))) }));
        }
        [HarmonyPatch(typeof(PawnGenerator), nameof(PawnGenerator.GeneratePawn), new[] { typeof(PawnGenerationRequest) })]
        static class Patch_Made { static bool Prepare() => PeopleKnown.Prepare(); [HarmonyPriority(Priority.First)] static void Prefix(out long __state) { __state = 0; if (PeopleCores.OnLane) return; deep++; __state = System.Diagnostics.Stopwatch.GetTimestamp(); } static void Finalizer(Pawn __result, long __state) { if (__state == 0) return; if (--deep > 0) return; deep = 0; if (PeopleCores.Catching) return; double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - __state) * 1000.0 / System.Diagnostics.Stopwatch.Frequency; if (__result != null && !Person(__result)) { beasts++; beastMs += ms; } else { people++; peopleMs += ms; if (ms > longest) longest = ms; } } [HarmonyPriority(Priority.Last)] static void Postfix(Pawn __result) { if (!PeopleCores.OnLane && of != null && __result != null && Making.On && Person(__result)) fresh.Add((__result, turn)); } }
        [HarmonyPatch(typeof(Pawn), nameof(Pawn.Discard))]
        static class Patch_Gone { static bool Prepare() => PeopleKnown.Prepare(); static void Prefix(Pawn __instance) { if (of != null) suspects.Add(__instance); } }
        [HarmonyPatch(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.SetDead))]
        static class Patch_Dead { static bool Prepare() => PeopleKnown.Prepare(); static void Postfix(Pawn ___pawn) { if (of != null) suspects.Add(___pawn); } }
        [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateContentsIntoMap))]
        static class Patch_Done { static bool Prepare() => PeopleKnown.Prepare(); [HarmonyPriority(Priority.Last)] static void Finalizer() { if (!ModCompat.Preview) Forget(); } }
    }

    // Reusing people. Before somebody new is made the game looks whether one of those away from the map would do: it counts them all, throws a die (up to 80% yes) and then tries every single one of them, also when an animal is wanted and all of them are people.
    // For each try the whole request is copied. In a rainforest of 7000 x 7000 that was 24 of the 29 seconds for the animals (16,000 animals times 5,000 people). Here those of the wanted race are known; who of them would do is asked the game's way, in the game's order.
    public static class ReuseKnown
    {
        public static bool Off; static WorldPawns of; static int changes, listed = -1, listedAt = -1, counted = -1, countedAt = -1, since; static WorldPawnSituation countedFor; static int count; static readonly Dictionary<ThingDef, List<Pawn>> by = new Dictionary<ThingDef, List<Pawn>>(); static readonly List<Pawn> nobody = new List<Pawn>(); static bool looked, others;
        public static long asked, none, tried, counts, countsKept; public static void Zero() => asked = none = tried = counts = countsKept = 0; public static void Forget() { by.Clear(); of = null; listed = counted = -1; }
        public static string Report() => asked + counts == 0 ? "" : $"could somebody away from the map be used again: asked {asked:N0} times, {none:N0} times nobody of that race, {tried:N0} people tried; counted {counts:N0} times, {countsKept:N0} times known";
        static bool Others() { if (!looked) { looked = true; foreach (var n in new[] { "GetValidCandidatesToRedress", "IsValidCandidateToRedress" }) if (Optimizations.OthersPatch(AccessTools.Method(typeof(PawnGenerator), n), ModCompat.For.Reuse)) others = true; } return others; }
        static readonly Func<WorldPawns, Pawn, WorldPawnSituation> where = AccessTools.MethodDelegate<Func<WorldPawns, Pawn, WorldPawnSituation>>(AccessTools.Method(typeof(WorldPawns), nameof(WorldPawns.GetSituation))); static readonly Func<Pawn, PawnGenerationRequest, bool> would = AccessTools.MethodDelegate<Func<Pawn, PawnGenerationRequest, bool>>(AccessTools.Method(typeof(PawnGenerator), "IsValidCandidateToRedress"));
        static List<Pawn> OfRace(WorldPawns w, ThingDef race)
        {
            int now = Making.On ? -2 : GenTicks.TicksGame; if (!ReferenceEquals(of, w) || listed != changes || listedAt != now) { of = w; listed = changes; listedAt = now; foreach (var l in by.Values) l.Clear(); foreach (var p in w.AllPawnsAliveOrDead) { if (!by.TryGetValue(p.def, out var l)) by[p.def] = l = new List<Pawn>(); l.Add(p); } } return by.TryGetValue(race, out var r) ? r : nobody;
        }
        static bool Prepare() => PlaidMod.Settings.speedNameChecks;
        [HarmonyPatch(typeof(PawnGenerator), "GetValidCandidatesToRedress")]
        static class Patch_Candidates
        {
            static bool Prepare() => ReuseKnown.Prepare();
            static bool Prefix(ref PawnGenerationRequest __0, ref IEnumerable<Pawn> __result)
            {
                var kind = __0.KindDef; if (Off || kind?.race == null || !Making.On && !UnityData.IsInMainThread || Others()) return true; asked++; var w = Find.WorldPawns; var l = OfRace(w, kind.race); if (l.Count == 0) { none++; __result = nobody; return false; }
                var r = new List<Pawn>(); bool any = __0.WorldPawnFactionDoesntMatter; var side = __0.Faction; for (int round = 0; round < (kind.factionLeader ? 2 : 1); round++) for (int i = 0; i < l.Count; i++) { var p = l[i]; if (!any && p.Faction != side || where(w, p) != (round == 0 ? WorldPawnSituation.Free : WorldPawnSituation.FactionLeader)) continue; tried++; if (would(p, __0)) r.Add(p); } __result = r; return false;
            }
        }
        // how many of them are free: goes through all of them, for each new pawn. Known until somebody comes or goes, at most for this tick (while a map is made: at most for 256 questions)
        [HarmonyPatch(typeof(WorldPawns), nameof(WorldPawns.GetPawnsBySituationCount))]
        static class Patch_Count
        {
            static bool Prepare() => ReuseKnown.Prepare();
            static bool Prefix(WorldPawns __instance, WorldPawnSituation __0, ref int __result, out bool __state) { __state = false; if (Off || !Making.On && !UnityData.IsInMainThread) return true; int now = Making.On ? -2 : GenTicks.TicksGame; if (ReferenceEquals(of, __instance) && counted == changes && countedAt == now && countedFor == __0 && ++since < 256) { countsKept++; __result = count; return false; } __state = true; return true; }
            static void Postfix(WorldPawns __instance, WorldPawnSituation __0, int __result, bool __state) { if (!__state) return; if (!ReferenceEquals(of, __instance)) { Forget(); of = __instance; } counts++; count = __result; counted = changes; countedAt = Making.On ? -2 : GenTicks.TicksGame; countedFor = __0; since = 0; }
        }
        [HarmonyPatch]
        static class Patch_Changed { static bool Prepare() => ReuseKnown.Prepare(); static IEnumerable<MethodBase> TargetMethods() { foreach (var n in new[] { "AddPawn", "RemovePawn", "DiscardPawn", "Notify_PawnDestroyed" }) { var m = AccessTools.Method(typeof(WorldPawns), n); if (m != null) yield return m; } } static void Prefix() => changes++; static void Finalizer() => changes++; }
    }
}
