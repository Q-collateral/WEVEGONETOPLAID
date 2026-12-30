using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Rain, snow, fog, ash and the like are drawn as one sheet of 2,000 x 2,000 tiles over the middle of the map. On a larger map there is no weather to be seen outside of it: on a map of 1300 x 20,832 (sixteen floors, As above, So below II)
    // the sheet lay over the fourth and fifth floor under the ground, and it rained nowhere else. Here the sheet of a map larger than that lies over the part that is looked at. It moves in steps of 500 tiles: its picture repeats every 10 tiles,
    // so the drops stay where they are.
    public static class WideWeather
    {
        public const int Sheet = 2000, Step = 500; public static long moved;
        internal static int Middle(int size, int center, float seen) => size <= Sheet ? center : center + Step * Mathf.RoundToInt((Mathf.Clamp(seen, 0f, size) - center) / Step);
        public static IntVec3 Center(Map map)
        {
            var c = map.Center; if (map.Size.x <= Sheet && map.Size.z <= Sheet) return c; var cam = Find.Camera; if (cam == null) return c; var p = cam.transform.position; int x = Middle(map.Size.x, c.x, p.x), z = Middle(map.Size.z, c.z, p.z); if (x != c.x || z != c.z) moved++; return new IntVec3(x, c.y, z);
        }
        [HarmonyPatch(typeof(SkyOverlay), nameof(SkyOverlay.DrawWorldOverlay), typeof(Map), typeof(Material), typeof(float), typeof(int))]
        static class Patch_Draw
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); var get = AccessTools.PropertyGetter(typeof(Map), nameof(Map.Center)); var at = l.Where(c => c.Calls(get)).ToList(); if (at.Count != 1) { Log.Warning("[Gone to Plaid] Weather is drawn in another way in this game version; on maps larger than 2,000 tiles it may not be seen everywhere."); return l; }
                at[0].opcode = OpCodes.Call; at[0].operand = AccessTools.Method(typeof(WideWeather), nameof(Center)); return l;
            }
        }
        public static string Report() => moved == 0 ? "" : $"weather drawn over the part that is looked at (map larger than 2,000 tiles): {moved:N0} sheets";
    }
}
