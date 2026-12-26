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
    // Map generation, Odyssey's "ancient quarry" map feature. It digs 10-15 quarries; for each one it picks random
    // rock-face cells and, to test each candidate, flood-fills the whole rock mass touching it and counts the cells,
    // only to check that the count is at least 1,000 (twice the biggest quarry). The fill has no limit, so on a
    // 1000x1000 map every candidate walked the entire mountain, often hundreds of thousands of cells. The recording of
    // one recorded new colony spent 2 min 53 s of the 4 min 08 s generation there.
    // Here the fill stops once it has counted that many cells. The test only asks "at least that many", so every
    // candidate gets the same yes or no, the same cells are chosen (the fill uses no random numbers) and the map
    // comes out the same; it just stops counting early.
    [HarmonyPatch]
    public static class MapGenAncientQuarry
    {
        public static int patched;
        static readonly MethodInfo mFlood = AccessTools.Method(typeof(FloodFiller), nameof(FloodFiller.FloodFill),
            new[] { typeof(IntVec3), typeof(Predicate<IntVec3>), typeof(Action<IntVec3>), typeof(int), typeof(bool), typeof(IEnumerable<IntVec3>) });
        static readonly FieldInfo fSize = AccessTools.Field(typeof(TileMutatorWorker_AncientQuarry), "QuarrySizeRange");

        // the candidate test: the compiler-made lambda of GeneratePostFog that calls FloodFill and reads QuarrySizeRange
        static IEnumerable<MethodBase> TargetMethods()
        {
            if (mFlood == null || fSize == null) yield break;
            foreach (var nested in typeof(TileMutatorWorker_AncientQuarry).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
                foreach (var m in nested.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m.ReturnType != typeof(bool)) continue;
                    List<CodeInstruction> code;
                    try { code = PatchProcessor.GetOriginalInstructions(m); } catch { continue; }
                    if (code.Any(c => c.Calls(mFlood)) && code.Any(c => Equals(c.operand, fSize))) yield return m;
                }
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var code = instructions.ToList();
            int call = code.FindIndex(c => c.Calls(mFlood));
            // FloodFill(root, passCheck, processor, maxCellsToProcess, rememberParents, extraRoots): the limit is 3 loads
            // before the call: int.MaxValue, false, null
            bool limitOk = call >= 3 && code[call - 3].opcode == OpCodes.Ldc_I4 && code[call - 3].operand is int max && max == int.MaxValue
                && code[call - 2].opcode == OpCodes.Ldc_I4_0 && code[call - 1].opcode == OpCodes.Ldnull;
            // after the call: <load size>  ldsflda QuarrySizeRange  ldfld max  ldc.i4.2  mul  bge/blt  -> copy the
            // "ldsflda .. mul" part so the limit is exactly the number the test compares with
            int load = code.FindIndex(call + 1, c => (c.opcode == OpCodes.Ldsflda || c.opcode == OpCodes.Ldsfld) && Equals(c.operand, fSize));
            int mul = load < 0 ? -1 : code.FindIndex(load, c => c.opcode == OpCodes.Mul);
            bool compareOk = load > call && mul > load && mul - load <= 4 && mul + 1 < code.Count
                && (code[mul + 1].opcode == OpCodes.Bge || code[mul + 1].opcode == OpCodes.Bge_S || code[mul + 1].opcode == OpCodes.Blt || code[mul + 1].opcode == OpCodes.Blt_S)
                && code.Skip(load).Take(mul - load + 1).All(c => c.labels.Count == 0 || c == code[load]);
            if (!limitOk || !compareOk)
            {
                Log.Warning("[Gone to Plaid] Ancient quarry speed-up: the map feature's code looks different than expected; left as it is.");
                return instructions;
            }
            var limit = code.Skip(load).Take(mul - load + 1).Select(c => new CodeInstruction(c.opcode, c.operand)).ToList();
            limit[0].labels.AddRange(code[call - 3].labels);
            code.RemoveAt(call - 3);
            code.InsertRange(call - 3, limit);
            patched++;
            return code;
        }
    }
}
