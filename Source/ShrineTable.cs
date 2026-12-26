using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.BaseGen;
using Verse;

namespace GoneToPlaid
{
    // Ancient shrines, first the walls, then what lives in them. The game finishes one shrine after the other: it fills each casket with people and sets hives before it looks for the place of the next one. For the hives it has to know the rooms, so all rooms
    // and areas around the new walls were worked out again for every shrine with hives (132 times on a forest of 7000 x 7000, a quarter of the step), and every person was made between two shrines.
    // Here all shrines are built first. What is still to come is written into a table: one row for each casket (which one, what kind of people) and one for each place with hives. Then the rooms are worked out once, the hives are set, and the people are made row by row.
    // Each row has its own seed, made from the map's lots and its place in the table: what is in a casket depends on nothing that is made before it. So the rows can be worked on in any order, also by several cores, and the same seed gives the same people.
    // Only for maps over 500: there the shrines come out in another way than without the mod, but always the same for the same seed.
    public static class ShrineTable
    {
        public static bool Off; public static int UpTo = 500; static bool on, has; static ThingSetMakerParams asked;
        // the table, in columns
        static readonly List<Building_AncientCryptosleepCasket> casket = new List<Building_AncientCryptosleepCasket>(); static readonly List<ThingSetMakerParams> what = new List<ThingSetMakerParams>(); static readonly List<int> group = new List<int>();
        static readonly List<(SymbolResolver_Hives by, ResolveParams at)> hives = new List<(SymbolResolver_Hives, ResolveParams)>();
        public static long tables, rows, people, places, gone, again, lost, nobody; static bool setting; public static double hiveMs, peopleMs; public static void Zero() { tables = rows = people = places = gone = again = lost = nobody = 0; hiveMs = peopleMs = 0; }
        public static string Report() => tables == 0 ? "" : $"shrines from a table: {places:N0} places with hives in {hiveMs:0} ms, {rows:N0} caskets with {people:N0} people and things in {peopleMs:0} ms{(gone > 0 ? $", {gone} caskets were gone by then" : "")}{(again > 0 ? $", {again} made a second time by the game's own code, {lost} stay empty" : "")}";
        static void Clear() { on = has = setting = false; casket.Clear(); what.Clear(); group.Clear(); hives.Clear(); if (what.Capacity > 64) { casket.TrimExcess(); what.TrimExcess(); group.TrimExcess(); hives.TrimExcess(); } }

        [HarmonyPatch(typeof(GenStep_Scatterer), nameof(GenStep_Scatterer.Generate))]
        static class Patch_Step
        {
            static bool Prepare() => PlaidMod.Settings.speedMaking;
            static void Prefix(GenStep_Scatterer __instance, Map __0, out bool __state) { __state = !Off && !on && __instance is GenStep_ScatterShrines && Making.On && Math.Max(__0.Size.x, __0.Size.z) > UpTo; if (__state) { Clear(); on = true; } }
            static Exception Finalizer(Map __0, bool __state, Exception __exception) { if (!__state) return __exception; on = false; try { Fill(__0); } catch (Exception e) { Log.Error("[Gone to Plaid] Filling the shrines: " + e); } finally { Clear(); } return __exception; }
        }
        // a casket asks what is in it: nothing yet, the question is kept
        [HarmonyPatch(typeof(ThingSetMaker), nameof(ThingSetMaker.Generate), new[] { typeof(ThingSetMakerParams) })]
        static class Patch_Ask
        {
            static bool Prepare() => PlaidMod.Settings.speedMaking;
            [HarmonyPriority(Priority.First)]
            static bool Prefix(ThingSetMaker __instance, ThingSetMakerParams __0, ref List<Thing> __result) { if (!on || !setting || has || !ReferenceEquals(__instance, ThingSetMakerDefOf.MapGen_AncientPodContents?.root)) return true; asked = __0; has = true; __result = new List<Thing>(); return false; }
        }
        [HarmonyPatch(typeof(RoomGenUtility), nameof(RoomGenUtility.SpawnCryptoCasket))]
        static class Patch_Casket
        {   // (the question is only put off while a casket is being set, by the same patch that writes the casket down: without the one there isn't the other. Anybody else who asks is answered by the game.)
            static bool Prepare() => PlaidMod.Settings.speedMaking;
            [HarmonyPriority(Priority.First)] static void Prefix() { if (on) { setting = true; has = false; } }
            static void Postfix(Building_AncientCryptosleepCasket __result) { if (!on || !has) return; has = false; if (__result == null) { nobody++; return; } casket.Add(__result); what.Add(asked); group.Add(__result.groupID); }
            static Exception Finalizer(Exception __exception) { setting = has = false; return __exception; }
        }
        [HarmonyPatch(typeof(SymbolResolver_Hives), nameof(SymbolResolver_Hives.Resolve))]
        static class Patch_Hives { static bool Prepare() => PlaidMod.Settings.speedMaking; [HarmonyPriority(Priority.First)] static bool Prefix(SymbolResolver_Hives __instance, ResolveParams __0) { if (!on) return true; hives.Add((__instance, __0)); return false; } }

        static void Fill(Map map)
        {
            if (hives.Count + casket.Count == 0) return; tables++; int seed = Rand.Int; long t0 = Stopwatch.GetTimestamp(); double Ms() { long t = Stopwatch.GetTimestamp(); double ms = (t - t0) * 1000.0 / Stopwatch.Frequency; t0 = t; return ms; }
            for (int i = 0; i < hives.Count; i++)
            {
                Rand.PushState(Gen.HashCombineInt(seed, i)); try { BaseGen.globalSettings.map = map; hives[i].by.Resolve(hives[i].at); places++; } catch (Exception e) { Log.Error("[Gone to Plaid] Setting the hives of a shrine: " + e); } finally { Rand.PopState(); }
            }
            if (hives.Count > 0) BaseGen.globalSettings.Clear(); hiveMs += Ms();
            var maker = ThingSetMakerDefOf.MapGen_AncientPodContents.root; var done = new bool[casket.Count]; void Row(int i)
            {
                if (done[i]) return; done[i] = true; var c = casket[i]; if (c == null || c.Destroyed) { gone++; return; } PeopleData.Row(i, what[i].podContentsType); List<Thing> l = null; Rand.PushState(PeopleCores.RowSeed(seed, i));
                try
                {
                    // (as in RoomGenUtility.SpawnCryptoCasket)
                    l = maker.Generate(what[i]); foreach (var t in l) Sleepers.Put(c, t); rows++; people += l.Count; PeopleData.RowDone(i, what[i].podContentsType, l);
                }
                catch (Exception e) { Again(maker, what[i], c, l, e, PeopleCores.RowSeed(seed, i)); } finally { Rand.PopState(); }
            }
            // (asleep: they stay a row until somebody needs them, see Sleepers)
            try { if (Sleepers.Keep(seed, casket, what, Row)) return; if (PeopleCores.Can(casket.Count)) PeopleCores.Run(map, seed, maker, casket, what, Row); }
            catch (Exception e) { Log.Error("[Gone to Plaid] The caskets are filled one by one now: " + e); }
            finally { for (int i = 0; i < casket.Count; i++) if (!Sleepers.Has(casket[i])) Row(i); peopleMs += Ms(); }
        }
        // It went wrong: once more from the start with nothing but the game's own code. What is in the casket already stays the only thing that counts.
        static void Again(ThingSetMaker maker, ThingSetMakerParams p, Building_AncientCryptosleepCasket c, List<Thing> made, Exception first, int seed)
        {
            bool was = QuickPeople.Off; QuickPeople.Off = true; again++; Rand.PushState(seed); List<Thing> l = null; try { Sleepers.Empty(c); if (made != null) foreach (var t in made) Sleepers.Away(t); l = maker.Generate(p); foreach (var t in l) Sleepers.Put(c, t); rows++; people += l.Count; Log.Warning("[Gone to Plaid] A casket was filled by the game's own code, because the quick way failed: " + first); }
            catch (Exception e) { lost++; Log.Error("[Gone to Plaid] A casket stays empty, the game's own code can't fill it either: " + e + "\nBefore that: " + first); } finally { Rand.PopState(); QuickPeople.Off = was; }
        }
    }

    // The animals of a new map come herd by herd until their weight together is what the land can feed. After each herd the game weighs all of them again and works out anew what the land can feed; and for each animal that is put down it looks through the whole list
    // whether he is in it already, comparing names. Here the weight is carried on from herd to herd (the same sum, in the same order), what the land can feed is worked out once, and who is in the list is looked up.
    public static class HerdCount
    {
        public static bool Off; static bool on; static IReadOnlyList<Pawn> of; static int known; static float sum, wanted = -1f; public static long asked; public static void Zero() => asked = 0; public static string Report() => asked == 0 ? "" : $"weight of all animals carried on {asked:N0} times";
        [HarmonyPatch(typeof(GenStep_Animals), nameof(GenStep_Animals.Generate))]
        static class Patch_Step { static bool Prepare() => PlaidMod.Settings.speedMaking; static void Prefix() { on = !Off && Making.On; of = null; known = 0; sum = 0f; wanted = -1f; } static void Finalizer() { on = false; of = null; } }
        [HarmonyPatch(typeof(WildAnimalSpawner), "CurrentTotalAnimalWeight", MethodType.Getter)]
        static class Patch_Weight
        {
            static bool Prepare() => PlaidMod.Settings.speedMaking;
            static bool Prefix(Map ___map, ref float __result) { if (!on) return true; __result = Weight(___map.mapPawns.AllPawnsSpawned); return false; }
        }
        static float Weight(IReadOnlyList<Pawn> l) { if (!ReferenceEquals(of, l) || l.Count < known) { of = l; known = 0; sum = 0f; } for (; known < l.Count; known++) { var p = l[known]; if (p.Faction == null) sum += p.kindDef.ecoSystemWeight; } asked++; return sum; }
        [HarmonyPatch(typeof(WildAnimalSpawner), "DesiredTotalAnimalWeight", MethodType.Getter)]
        static class Patch_Wanted
        {
            static bool Prepare() => PlaidMod.Settings.speedMaking;
            static bool Prefix(ref float __result, out bool __state) { __state = on && wanted < 0f; if (on && wanted >= 0f) { __result = wanted; return false; } return true; }
            static void Postfix(float __result, bool __state) { if (__state) wanted = __result; }
        }
    }

    // Is this pawn in the map's list already? The game looks through the list from the front, 16,000 long on a large map, and compares the name of the kind and the number each time. Here those in it are known.
    public static class PawnsListed
    {
        static object of; static readonly HashSet<Pawn> there = new HashSet<Pawn>(ReferenceEqualityComparer.Instance); public static long asked, made; const int From = 200;
        public static void Forget() { of = null; there.Clear(); }
        static bool Has(List<Pawn> l, Pawn p)
        {
            if (l.Count < From) return l.Contains(p); asked++; if (!ReferenceEquals(of, l) || there.Count != l.Count) { of = l; there.Clear(); foreach (var q in l) there.Add(q); made++; if (there.Count != l.Count) { of = null; return l.Contains(p); } } return !there.Add(p);      // (not in it: the game adds him right after this)
        }
        [HarmonyPatch(typeof(MapPawns), nameof(MapPawns.RegisterPawn))]
        static class Patch_In
        {
            static bool Prepare() => PlaidMod.Settings.speedMaking;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); var list = AccessTools.Field(typeof(MapPawns), "pawnsSpawned"); int k = l.FindIndex(c => c.LoadsField(list)); int at = k < 0 ? -1 : l.FindIndex(k, c => c.operand is System.Reflection.MethodInfo m && m.Name == "Contains" && m.DeclaringType == typeof(List<Pawn>)); if (at < 0 || at - k > 3) { Log.Warning("[Gone to Plaid] MapPawns.RegisterPawn looks different in this game version; the list is looked through as before."); return l; }
                l[at].opcode = OpCodes.Call; l[at].operand = AccessTools.Method(typeof(PawnsListed), nameof(Has)); return l;
            }
        }
        [HarmonyPatch(typeof(MapPawns), nameof(MapPawns.DeRegisterPawn))]
        static class Patch_Out { static bool Prepare() => PlaidMod.Settings.speedMaking; static void Postfix(MapPawns __instance, List<Pawn> ___pawnsSpawned, Pawn __0) { if (ReferenceEquals(of, ___pawnsSpawned) && __0 != null) there.Remove(__0); } }
    }
}
