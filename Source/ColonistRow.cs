using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // In developer mode the game draws its row of small buttons over the top of the portraits (the buttons end 28 pixels from the top, the portraits begin at 21). With the buttons there, the portraits begin below them.
    public static class ColonistRow
    {
        static bool dev; static float Top(float usual) { dev = Prefs.DevMode; return dev ? 34f : usual; }
        [HarmonyPatch]
        static class Patch_Top
        {
            static IEnumerable<MethodBase> TargetMethods() => AccessTools.GetDeclaredMethods(typeof(ColonistBarDrawLocsFinder)).Where(m => m.Name == "CalculateDrawLocs");
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) { foreach (var c in code) { yield return c; if (c.opcode == OpCodes.Ldc_R4 && c.operand is float f && f == 21f) yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ColonistRow), nameof(Top))); } }
        }
        // the places are only worked out again when somebody joins or leaves, so also when developer mode was switched
        [HarmonyPatch(typeof(ColonistBar), nameof(ColonistBar.ColonistBarOnGUI))]
        static class Patch_Switched { static void Prefix(ColonistBar __instance) { if (Prefs.DevMode != dev) { dev = Prefs.DevMode; __instance.MarkColonistsDirty(); } } }
    }
}
