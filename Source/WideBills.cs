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
    // A bill whose search radius is "unlimited" has 999 for it, and the game leaves out everything 999 tiles away or more (WorkGiver_DoBill.TryFindBestIngredientsHelper: squared distance < 999 * 999). On maps of up to 700 tiles that is everywhere. On larger ones it isn't,
    // and with As above, So below II, where all floors lie in one tall map, the next floor of a 1,300 map is 1,302 rows away: no workbench used anything from another floor (a corpse one floor below the butcher table stayed there). Unlimited is unlimited now;
    // nearer things still come first, and a radius that was set counts as before.
    [HarmonyPatch]
    public static class WideBills
    {
        static bool seen; static MethodBase TargetMethod() => AccessTools.Method(typeof(WorkGiver_DoBill), "TryFindBestIngredientsHelper"); static bool Prepare() => TargetMethod() != null;
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var l = code.ToList(); var at = Enumerable.Range(1, Math.Max(0, l.Count - 1)).Where(i => l[i].opcode == OpCodes.Stfld && l[i].operand is FieldInfo f && f.Name == "radiusSq" && f.FieldType == typeof(float)).ToList();
            if (at.Count != 1 || l[at[0]].labels.Count > 0) { if (!seen) Log.Warning("[Gone to Plaid] The search for a bill's ingredients looks different than expected; on maps of more than 1,000 tiles things far away stay out of it."); seen = true; return l; }
            l.Insert(at[0], new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(WideBills), nameof(Squared))));
            // shelves and the like that give things out are asked with the same radius
            for (int i = l.Count - 1; i > 0; i--) if (l[i].opcode == OpCodes.Call && l[i].operand is MethodInfo m && m.Name == "InHorDistOf" && l[i - 1].operand is FieldInfo r && r.Name == "searchRadius" && l[i].labels.Count == 0) l.Insert(i, new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(WideBills), nameof(Far)))); return l;
        }
        public static float Far(float r) => r > 998f && r < 1000f ? 100000f : r;
        // 999 squared stands for no limit
        public static float Squared(float sq) => sq > 996004f && sq < 1000001f ? float.MaxValue : sq;
    }
}
