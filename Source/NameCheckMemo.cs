using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Pawn generation: every "is this name / backstory already used?" check (Name.UsedThisGame, NameUseChecker's word
    // checks) goes through PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead, which builds a fresh list of every pawn in
    // the game each time: every map's pawns (looking inside every container on the map for unspawned ones), every world
    // pawn, alive and dead. Humanoid Alien Races asks once for every candidate backstory, so one pawn's backstory pick
    // built that list hundreds of times; on one map with an escape pod it was 5.9 s of the 61 s map generation.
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
                if (PeopleCores.OnLane) { __result = NamesTaken.everybody; return false; } var m = memo;
                if (depth <= 0 || m == null || m.Count != memoCount) return true;
                __result = m; reused++;
                return false;
            }
            [HarmonyPriority(Priority.Last)]
            static void Postfix(List<Pawn> __result)
            {
                if (depth <= 0 || __result == null || PeopleCores.OnLane) return;
                var m = memo;
                if (m != null && ReferenceEquals(m, __result)) return;
                memo = new List<Pawn>(__result); memoCount = memo.Count; built++;
            }
        }

        public static string Summary() => $"Name and backstory checks: {status}; pawn lists reused {reused:N0}, built {built:N0}";
    }

    // While a map is made, thousands of people get a name (7,400 in the shrines of a 7000 x 7000 map), and for each the game asks everybody alive or dead whether the name is taken: all people on the map, and all containers on it for people inside. Here
    // the names are kept in tables while the map is made: one look instead of a walk. A name stays taken until the map is ready, also when its owner was thrown away again right after he was made (the game would give it out again).
    public static class NamesTaken
    {
        static HashSet<string> nicks, words; static HashSet<(string, string)> pairs; static Dictionary<string, Name> threes; static bool off; static int asks; public static long asked, built, compared, wrong; static readonly object gate = new object();
        static bool On => !off && Making.On && (PlaidMod.Settings == null || PlaidMod.Settings.speedNameChecks);
        public static void Forget() { nicks = words = null; pairs = null; threes = null; people = -1; everybody = null; }
        // for making people by all cores: the names as they are now, only looked at from then on
        internal static List<Pawn> everybody; internal static void Freeze() { nicks = null; Ready(); everybody = new List<Pawn>(PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead); people = -1; people = StorytellerUtilityPopulation.AdjustedPopulation; since = 0; }
        internal static bool Is(Name n) => n is NameTriple t ? t.Nick != null && nicks.Contains(t.Nick) || pairs.Contains((t.First, t.Last)) : n is NameSingle s && nicks.Contains(s.Name); internal static void Know(Name n) => Add(n);
        static void Add(Name n) { if (nicks == null || n == null) return; if (n is NameTriple t) { if (t.Nick != null) { threes.TryAdd(t.Nick, t); nicks.Add(t.Nick); words.Add(t.Nick); } if (t.First != null) words.Add(t.First); if (t.Last != null) words.Add(t.Last); pairs.Add((t.First, t.Last)); } else if (n is NameSingle s && s.Name != null) { nicks.Add(s.Name); words.Add(s.Name); } }
        static void Ready() { if (nicks != null) return; nicks = new HashSet<string>(); words = new HashSet<string>(); pairs = new HashSet<(string, string)>(); threes = new Dictionary<string, Name>(); built++; foreach (var p in PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead) Add(p.Name); }
        // (a name the game finds that isn't in the tables would be a fault; the other way round it is somebody who was thrown away)
        static void Compare(bool have, Func<bool> game, string what) { if (have) return; if (!Making.Verify && ((++asks & 255) != 0 || !SelfCheck.Names.May())) return; compared++; bool taken; try { taken = game(); } finally { if (!Making.Verify) SelfCheck.Names.End(); } if (taken) { wrong++; off = true; Forget(); Log.Warning("[Gone to Plaid] A name that is taken wasn't in the table (" + what + "); the game looks for itself from now on."); } }

        [HarmonyPatch(typeof(Name), nameof(Name.UsedThisGame), MethodType.Getter)]
        static class Patch_Used
        {
            static bool Prefix(Name __instance, ref bool __result)
            {
                if (PeopleCores.OnLane) { __result = Is(__instance); return false; } if (!On || !(__instance is NameTriple || __instance is NameSingle)) return true; Ready(); asked++; __result = __instance is NameTriple t ? t.Nick != null && nicks.Contains(t.Nick) || pairs.Contains((t.First, t.Last)) : nicks.Contains(((NameSingle)__instance).Name);
                var me = __instance; Compare(__result, () => NameUseChecker.AllPawnsNamesEverUsed.Any(x => me.ConfusinglySimilarTo(x)), me.ToStringFull); return off;
            }
        }
        // A nickname is drawn up to 50 times until nobody has it, and each time everybody's name is gone through. The one who has it (if there is one) is handed over instead of everybody; whether that is the same nickname is looked at by the game itself.
        static readonly Name[] none = new Name[0]; static readonly Name[] one = new Name[1];
        static IEnumerable<Name> WhoHas(string nick)
        {
            if (PeopleCores.OnLane) return nick != null && threes.TryGetValue(nick, out var there) ? new[] { there } : none; if (!On || nick == null) return NameUseChecker.AllPawnsNamesEverUsed; Ready(); asked++; bool has = threes.TryGetValue(nick, out var n); Compare(has, () => NameUseChecker.AllPawnsNamesEverUsed.Any(x => x is NameTriple t && t.Nick == nick), nick); if (off) return NameUseChecker.AllPawnsNamesEverUsed; if (!has) return none; one[0] = n; return one;
        }
        [HarmonyPatch(typeof(PawnBioAndNameGenerator), "GeneratePawnName_Shuffled")]
        static class Patch_Drawn
        {
            static bool Prepare() => PlaidMod.Settings.speedNameChecks;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); var all = AccessTools.PropertyGetter(typeof(NameUseChecker), nameof(NameUseChecker.AllPawnsNamesEverUsed)); int k = l.FindIndex(c => c.Calls(all)); var field = l.Where(c => c.opcode == OpCodes.Stfld && c.operand is FieldInfo f && f.Name == "nick" && f.FieldType == typeof(string)).Select(c => (FieldInfo)c.operand).FirstOrDefault();
                if (k < 0 || field == null || l.FindLastIndex(c => c.Calls(all)) != k || !l[k + 1].IsLdloc()) { Log.Warning("[Gone to Plaid] The drawing of nicknames looks different in this game version; it stays as it is."); return l; }
                var first = new CodeInstruction(l[k + 1].opcode, l[k + 1].operand); first.labels.AddRange(l[k].labels); first.blocks.AddRange(l[k].blocks); l[k].labels.Clear(); l[k].blocks.Clear(); l[k].opcode = OpCodes.Call; l[k].operand = AccessTools.Method(typeof(NamesTaken), nameof(WhoHas)); l.InsertRange(k, new[] { first, new CodeInstruction(OpCodes.Ldfld, field) }); return l;
            }
        }
        [HarmonyPatch(typeof(NameUseChecker), nameof(NameUseChecker.NameWordIsUsed))]
        static class Patch_Word { static bool Prefix(string __0, ref bool __result) { if (PeopleCores.OnLane) { __result = __0 != null && words.Contains(__0); return false; } if (!On || __0 == null) return true; Ready(); asked++; __result = words.Contains(__0); return false; } }
        [HarmonyPatch(typeof(Pawn), nameof(Pawn.Name), MethodType.Setter)]
        static class Patch_Named { static void Postfix(Name __0) { if (nicks != null && Making.On) Add(__0); } }

        // how many people the storyteller counts: asked for everybody who could join, and it goes through all maps as well. Nobody joins while a map is made: worked out again every 64 times only
        static float people = -1; static int since;
        [HarmonyPatch(typeof(StorytellerUtilityPopulation), "AdjustedPopulation", MethodType.Getter)]
        static class Patch_People
        {
            static bool Prefix(ref float __result, out bool __state) { __state = false; if (PeopleCores.OnLane) { __result = people; return false; } if (!On) return true; if (people >= 0 && ++since < 64) { __result = people; return false; } __state = true; return true; }
            static void Postfix(float __result, bool __state) { if (__state) { people = __result; since = 0; } }
        }
        public static string Report() => asked == 0 ? "" : $"names taken: asked {asked:N0} times, compared {compared:N0}, wrong {wrong}"; public static void Zero() => asked = built = compared = wrong = 0;
    }
}
