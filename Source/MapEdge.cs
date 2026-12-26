using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // Around the map the game draws four dark covers, so that nothing is seen that hangs over the edge: treetops, stones, shadows. The ones above and below the map are always 1,000 tiles wide, in the middle. On a map wider than that the rest of the edge has none.
    // Here they are as wide as the map and the covers beside it.
    public static class MapEdge
    {
        static float Wide(float usual, Map map) => Math.Max(usual, map.Size.x + 1000f);
        [HarmonyPatch(typeof(MapEdgeClipDrawer), nameof(MapEdgeClipDrawer.DrawClippers))]
        static class Patch_Covers
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                int n = 0; foreach (var c in code) { yield return c; if (c.opcode == OpCodes.Ldc_R4 && c.operand is float f && f == 1000f) { n++; yield return new CodeInstruction(OpCodes.Ldarg_0); yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(MapEdge), nameof(Wide))); } }
                if (n != 1) Log.Warning("[Gone to Plaid] The covers around the map look different (" + n + "); wide maps may show things hanging over the edge.");
            }
        }
    }
}
