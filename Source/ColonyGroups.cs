using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // [LTO] Colony Groups: when it is loaded, the top of the screen is its place, and this mod's own group buttons (PeopleList) stay away. Its slow parts are
    // replaced while the game runs; its files are never touched.
    //  - Where everybody's portrait goes: for each person it counts the whole list again, to know how many are in his group. 150 people: 22,500 looks; 3,000 people:
    //    9 million, each time somebody joins, leaves or dies. Now each group is counted once per time the places are worked out.
    // Found on 26 December 2026 in a recording with 168 mods and 150 colonists: 241 ms of 12.3 s, of which 188 ms is the painting of portraits (each once, then kept).
    public static class ColonyGroups
    {
        public const string Id = "DerekBickley.LTOColonyGroupsFinal"; static int loaded = -1;
        public static bool Loaded { get { if (loaded < 0) try { loaded = ModsConfig.IsActive(Id) ? 1 : 0; } catch { loaded = 0; } return loaded == 1; } }

        public static bool Every; public static long asked, counts, compared, wrong; public static string status = "not loaded"; static bool inside; static readonly Dictionary<int, int> size = new Dictionary<int, int>();
        public static string Report() => !Loaded ? "" : $"Colony Groups: {status}; places worked out for {asked:N0} people with {counts:N0} counts of the list; compared {compared:N0}, wrong {wrong}";
        public static void Zero() { asked = counts = compared = wrong = 0; }

        // in the place of "how many in the list are in this group". Outside of working out the places nothing is kept
        public static int InGroup<T>(List<T> all, Predicate<T> same, int group)
        {
            asked++; if (!inside) { counts++; return GenCollection.Count(all, same); }
            if (size.TryGetValue(group, out int n)) { if (Every || (asked & 4095) == 0) { compared++; int real = GenCollection.Count(all, same); if (real != n) { wrong++; size[group] = n = real; } } return n; }
            counts++; return size[group] = GenCollection.Count(all, same);
        }

        static Type Finder => AccessTools.TypeByName("TacticalGroups.ColonistBarDrawLocsFinder");
        static MethodBase Whole() => Finder == null ? null : AccessTools.GetDeclaredMethods(Finder).FirstOrDefault(m => m.Name == "CalculateDrawLocs" && m.GetParameters().Length == 2);
        static MethodBase One() { var m = Finder == null ? null : AccessTools.GetDeclaredMethods(Finder).FirstOrDefault(x => x.Name == "GetDrawLoc"); return m != null && !m.IsStatic && m.GetParameters().Length > 2 && m.GetParameters()[2].ParameterType == typeof(int) ? m : null; }

        [HarmonyPatch]
        static class Patch_Whole
        {
            static bool Prepare() => Loaded && Whole() != null && One() != null; static MethodBase TargetMethod() => Whole();
            static void Prefix() { size.Clear(); inside = true; }
            static void Finalizer() { inside = false; size.Clear(); }
        }

        [HarmonyPatch]
        static class Patch_One
        {
            static bool Prepare() => Loaded && Whole() != null && One() != null; static MethodBase TargetMethod() => One();
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); int at = -1, n = 0;
                for (int i = 0; i < l.Count; i++) if (l[i].opcode == OpCodes.Call && l[i].operand is MethodInfo m && m.DeclaringType == typeof(GenCollection) && m.Name == "Count" && m.IsGenericMethod && m.GetParameters().Length == 2) { at = i; n++; }
                if (n != 1) { status = "left as it is (the count was not found where it was)"; return l; }
                var own = AccessTools.Method(typeof(ColonyGroups), nameof(InGroup)).MakeGenericMethod(((MethodInfo)l[at].operand).GetGenericArguments());
                var arg = new CodeInstruction(OpCodes.Ldarg_3); arg.labels.AddRange(l[at].labels); l[at].labels.Clear(); l[at].operand = own; l.Insert(at, arg); status = "each group counted once"; return l;
            }
        }
    }
}
