using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Map generation: settlements that get "post-processed" (Odyssey's abandoned colony map feature, and outposts)
    // first copy every Building on the map into a List, build the settlement, then keep the buildings that are not in
    // that list:  listerThings.GetThingsOfType<Building>().Where(b => !previous.Contains(b))
    // Rock walls are Buildings, so on a 1000x1000 map the list holds ~500,000 entries, and List.Contains walks it for
    // every building on the map: ~10^11 comparisons. A dotnet-trace of your generation (19 Dec, 17 min into the
    // abandoned colony) spent 100% of a minute in that one lambda.
    // Here the same question is answered from a HashSet made once from the same list, with the same equality the list
    // uses (Thing.Equals / GetHashCode), so the result is identical.
    [HarmonyPatch]
    public static class MapGenPreviousBuildings
    {
        sealed class Lookup { public HashSet<Building> set; public int count; }
        static readonly ConditionalWeakTable<List<Building>, Lookup> sets = new ConditionalWeakTable<List<Building>, Lookup>();
        static readonly Dictionary<Type, FieldInfo> previousField = new Dictionary<Type, FieldInfo>();
        public static long answered;

        // the compiler-made closure classes of these two steps that hold "previous" and a bool(Building) lambda reading it
        static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var owner in new[] { typeof(GenStep_Settlement), typeof(GenStep_Outpost) })
                foreach (var nested in owner.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
                {
                    var f = nested.GetField("previous", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (f == null || f.FieldType != typeof(List<Building>)) continue;
                    foreach (var m in nested.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        var ps = m.GetParameters();
                        if (m.ReturnType != typeof(bool) || ps.Length != 1 || ps[0].ParameterType != typeof(Building)) continue;
                        if (!IsNotContains(m, f)) continue;
                        previousField[nested] = f;
                        yield return m;
                    }
                }
        }

        // exactly: return !this.previous.Contains(b);
        static bool IsNotContains(MethodInfo m, FieldInfo f)
        {
            try
            {
                var code = PatchProcessor.GetOriginalInstructions(m).Where(c => c.opcode != OpCodes.Nop).ToList();
                return code.Count <= 8
                    && code.Any(c => c.opcode == OpCodes.Ldfld && Equals(c.operand, f))
                    && code.Any(c => (c.opcode == OpCodes.Callvirt || c.opcode == OpCodes.Call) && c.operand is MethodInfo mi && mi.Name == "Contains")
                    && code.Any(c => c.opcode == OpCodes.Ceq);
            }
            catch { return false; }
        }

        [HarmonyPriority(Priority.First)]
        static bool Prefix(object __instance, Building __0, ref bool __result)
        {
            try
            {
                if (__instance == null || !previousField.TryGetValue(__instance.GetType(), out var f)) return true;
                if (!(f.GetValue(__instance) is List<Building> list)) return true;
                var look = sets.GetOrCreateValue(list);
                if (look.set == null || look.count != list.Count)
                {
                    look.set = new HashSet<Building>(list);   // default comparer = what List.Contains uses
                    look.count = list.Count;
                }
                __result = !look.set.Contains(__0);
                answered++;
                return false;
            }
            catch { return true; }
        }
    }
}
