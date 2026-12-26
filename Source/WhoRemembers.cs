using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Every 15,000 ticks the game looks through the people who aren't on a map and throws away those nobody needs any more, all in one tick. For each of them it puts the list of everybody alive together, animals too, and looks whether somebody has a memory of
    // him that has to go. In the one-day test on 7000 x 7000 that was 1,574 people times 18,000: one tick of 6.8 seconds. Here it is written down once who remembers whom, and only those are handed to the game. What it does with them is its own.
    public static class WhoRemembers
    {
        static readonly Dictionary<Pawn, List<Pawn>> by = new Dictionary<Pawn, List<Pawn>>(ReferenceEqualityComparer.Instance); static readonly List<Pawn> nobody = new List<Pawn>(); static int tick = -1; static readonly System.WeakReference<Game> of = new System.WeakReference<Game>(null); static volatile bool changed = true;
        static bool off; static string why = ""; public static bool Every; public static long asked, made, found, compared, wrong; public static double ms;
        public static void Zero() { asked = made = found = compared = wrong = looked = 0; ms = 0; } public static void Forget() { by.Clear(); of.SetTarget(null); changed = true; }
        public static string Report() => asked == 0 ? "" : $"people thrown away: {asked:N0}, who remembers whom written down {made:N0} times in {ms:0.0} ms from {looked:N0} people, {found:N0} of them were remembered; compared {compared:N0}, wrong {wrong}{(why == "" ? "" : " (" + why + ")")}";
        static List<Pawn> Who(Pawn gone)
        {
            asked++; var g = Current.Game; if (off || g == null || gone == null || !UnityData.IsInMainThread) return PawnsFinder.AllMapsWorldAndTemporary_Alive; int now = GenTicks.TicksGame;
            if (changed || now != tick || !of.TryGetTarget(out var was) || !ReferenceEquals(was, g)) Write(g, now);
            bool some = by.TryGetValue(gone, out var l); if (some) found++; else l = nobody;
            if (Every || (asked & 511) == 1) { compared++; foreach (var p in PawnsFinder.AllMapsWorldAndTemporary_Alive) if (Has(p, gone) && !l.Exists(q => ReferenceEquals(q, p))) { wrong++; off = true; why = p + " remembers " + gone; Log.Warning("[Gone to Plaid] Who remembers whom wasn't complete (" + why + "); everybody is looked through again from now on."); return PawnsFinder.AllMapsWorldAndTemporary_Alive; } }
            return l;
        }
        static bool Has(Pawn p, Pawn o) { var l = p?.needs?.mood?.thoughts?.memories?.Memories; if (l != null) for (int i = 0; i < l.Count; i++) if (ReferenceEquals(l[i].otherPawn, o)) return true; return false; }
        // Only people have a mood, and only a mood has memories (needs: from human intelligence on). An animal never has any, tame or not: so of 18,000 only the 2,500 people are gone through. (Who is whose animal is kept elsewhere, see MastersKnown.)
        static readonly List<Pawn> people = new List<Pawn>(); public static long looked;
        static List<Pawn> People()
        {
            people.Clear(); if (!PeopleOnly) { people.AddRange(PawnsFinder.AllMapsWorldAndTemporary_Alive); looked += people.Count; return people; }
            foreach (var m in Find.Maps) { var l = Benchmark.PawnStates.PeopleOn(m.mapPawns); if (l != null) people.AddRange(l); else Some(m.mapPawns.AllPawnsSpawned); Some(m.mapPawns.AllPawnsUnspawned); }
            if (Find.World != null) { Some(Find.WorldPawns.AllPawnsAlive); Some(PawnsFinder.Temporary_Alive); if (Find.CurrentGravship != null) Some(Find.CurrentGravship.Pawns); } looked += people.Count; return people;
        }
        static void Some(IEnumerable<Pawn> l) { foreach (var p in l) if (p?.def?.race != null && p.def.race.Humanlike) people.Add(p); }
        public static bool PeopleOnly = true;
        static void Write(Game g, int now)
        {
            long t = System.Diagnostics.Stopwatch.GetTimestamp(); by.Clear(); made++; changed = false; tick = now; of.SetTarget(g);
            foreach (var p in People()) { var l = p?.needs?.mood?.thoughts?.memories?.Memories; if (l == null) continue; for (int i = 0; i < l.Count; i++) { var o = l[i].otherPawn; if (o == null) continue; if (!by.TryGetValue(o, out var who)) by[o] = who = new List<Pawn>(2); if (who.Count == 0 || !ReferenceEquals(who[who.Count - 1], p)) who.Add(p); } }
            people.Clear(); ms += (System.Diagnostics.Stopwatch.GetTimestamp() - t) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }
        [HarmonyPatch(typeof(MemoryThoughtHandler), nameof(MemoryThoughtHandler.TryGainMemory), new[] { typeof(Thought_Memory), typeof(Pawn) })]
        static class Patch_Memory { static bool Prepare() => PlaidMod.Settings.speedDeaths; static void Prefix() => changed = true; }
        // (nobody is held on to longer than the tick)
        [HarmonyPatch(typeof(RimWorld.Planet.WorldPawnGC), nameof(RimWorld.Planet.WorldPawnGC.WorldPawnGCTick))]
        static class Patch_Done { static bool Prepare() => PlaidMod.Settings.speedDeaths; static void Finalizer() { if (by.Count > 0) { by.Clear(); changed = true; } } }
        [HarmonyPatch(typeof(Pawn), nameof(Pawn.Discard))]
        static class Patch_Discard
        {
            static bool Prepare() => PlaidMod.Settings.speedDeaths;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Crowd.Replace(code, "Pawn.Discard", (AccessTools.PropertyGetter(typeof(PawnsFinder), nameof(PawnsFinder.AllMapsWorldAndTemporary_Alive)), new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(WhoRemembers), nameof(Who))) }));
        }
    }
}
