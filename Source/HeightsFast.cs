using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Unity.Collections;
using Verse;
using Verse.Noise;

namespace GoneToPlaid
{
    // Height and soil of a new map: two loops over all tiles that each ask one tree of noise and write its number down. The numbers come from all cores already (NoiseBands); here they are written down there as well,
    // instead of being fetched and put away one after the other. Only for noise made of nothing but numbers, and only when nobody else has a say in it.
    public static class HeightsFast
    {
        public static long grids, tiles, left; public static double ms; static bool looked, others; static readonly AccessTools.FieldRef<MapGenFloatGrid, NativeArray<float>> gridOf = AccessTools.FieldRefAccess<MapGenFloatGrid, NativeArray<float>>("grid"); internal static void Zero() { grids = tiles = left = 0; ms = 0; }
        public static string Report() => grids + left == 0 ? "" : $"; height and soil written down by all cores {grids} times ({tiles:N0} tiles, {ms:0} ms){(left > 0 ? ", one after the other " + left : "")}";
        static bool Others() { if (!looked) { looked = true; others = Optimizations.OthersPatch(AccessTools.Method(typeof(ModuleBase), nameof(ModuleBase.GetValue), new[] { typeof(IntVec3) })) || Optimizations.OthersPatch(AccessTools.PropertySetter(typeof(MapGenFloatGrid), "Item")); } return others; }

        // true: written. Otherwise the game's own loop follows
        public static bool Fill(Map m, MapGenFloatGrid g, ModuleBase noise, float most, bool limit)
        {
            if (Making.map != m || !Making.OnHere || Making.OffHere || m.Size.y != 1 || Others()) { return false; } int w = m.Size.x, h = m.Size.z; if (w * h < 40000 || !Making.NoiseBands.Plain(noise, 0)) { left++; return false; }
            // which tiles it would be: all of the map, or (previews) the rows somebody sees. A mod can also mean one part of the map
            int a0 = 0, a1 = h, b0 = 0, b1 = 0; if (!PreviewRows.Rows(m, ReferenceEquals(g, MapGenerator.Fertility), ref a0, ref a1, ref b0, ref b1)) { var t = m.AllCells.GetType(); if (t.DeclaringType != typeof(Map)) { left++; return false; } }
            var sw = Stopwatch.StartNew(); var grid = gridOf(g); int rows = a1 - a0 + b1 - b0; bool wide = NoiseWide.On; if (grid.Length != w * h) { left++; return false; }
            WorkScheduler.For(rows, 2, (from, to) =>
            {
                var v = new float[w]; for (int r = from; r < to; r++)
                {
                    int z = r < a1 - a0 ? a0 + r : b0 + r - (a1 - a0); if (wide) { unsafe { fixed (float* o = v) NoiseWide.Row(noise, 0, z, w, o); } } else for (int x = 0; x < w; x++) v[x] = (float)noise.GetValue((double)x, 0.0, (double)z);
                    if (limit) for (int x = 0; x < w; x++) if (!(v[x] < most)) v[x] = most; NativeArray<float>.Copy(v, 0, grid, z * w, w);
                }
            });
            // a few tiles asked again the usual way
            for (int k = 0; k < 6; k++) { int r = (int)((long)rows * (2 * k + 1) / 12), z = r < a1 - a0 ? a0 + r : b0 + r - (a1 - a0), x = (int)((long)w * (5 * k % 6) / 6); float f = (float)noise.GetValue((double)x, 0.0, (double)z); if (limit && !(f < most)) f = most; if (BitConverter.SingleToInt32Bits(f) != BitConverter.SingleToInt32Bits(grid[z * w + x])) { Making.Wrong($"height or soil at {x}, {z}: {grid[z * w + x]}, the game {f}"); others = true; return false; } }
            grids++; tiles += (long)rows * w; ms += sw.Elapsed.TotalMilliseconds; return true;
        }

        [HarmonyPatch(typeof(GenStep_ElevationFertility), nameof(GenStep_ElevationFertility.Generate))]
        static class Patch
        {
            static bool Prepare() => PlaidMod.Settings.speedMaking;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var all = AccessTools.PropertyGetter(typeof(Map), nameof(Map.AllCells)); var get = AccessTools.Method(typeof(ModuleBase), nameof(ModuleBase.GetValue), new[] { typeof(IntVec3) }); var set = AccessTools.PropertySetter(typeof(MapGenFloatGrid), "Item"); var min = AccessTools.Method(typeof(UnityEngine.Mathf), nameof(UnityEngine.Mathf.Min), new[] { typeof(float), typeof(float) }); var fill = AccessTools.Method(typeof(HeightsFast), nameof(Fill)); var l = code.ToList(); int n = 0;
                for (int i = l.Count - 1; i > 0; i--)
                {
                    if (!l[i].Calls(all) || !l[i - 1].IsLdarg(1)) continue; int k = i + 1; while (k < l.Count && !(l[k].operand is MethodInfo c && c.Name == "get_Current")) k++;
                    // tile = current; grid[tile] = noise.GetValue(tile), or the smaller one of that and a limit
                    k++; if (k + 6 >= l.Count || !l[k].IsStloc() || !l[k + 1].IsLdloc() || !l[k + 2].IsLdloc() || !l[k + 3].IsLdloc() || !l[k + 4].IsLdloc() || !l[k + 5].Calls(get)) continue; CodeInstruction grid = l[k + 1], noise = l[k + 3], limit = null; int e = k + 6; if (l[e].IsLdloc() && l[e + 1].Calls(min)) { limit = l[e]; e += 2; } if (!l[e].Calls(set)) continue;
                    while (e < l.Count && !(l[e].opcode == OpCodes.Leave || l[e].opcode == OpCodes.Leave_S)) e++; if (e >= l.Count || !(l[e].operand is Label behind)) continue;
                    var put = new List<CodeInstruction> { new CodeInstruction(OpCodes.Ldarg_1) { labels = l[i - 1].labels.ToList() }, new CodeInstruction(grid.opcode, grid.operand), new CodeInstruction(noise.opcode, noise.operand), limit == null ? new CodeInstruction(OpCodes.Ldc_R4, 0f) : new CodeInstruction(limit.opcode, limit.operand), new CodeInstruction(limit == null ? OpCodes.Ldc_I4_0 : OpCodes.Ldc_I4_1), new CodeInstruction(OpCodes.Call, fill), new CodeInstruction(OpCodes.Brtrue, behind) };
                    l[i - 1].labels.Clear(); l.InsertRange(i - 1, put); n++;
                }
                if (n != 2) Log.Warning("[Gone to Plaid] Height and soil of a map look different in this game version (" + n + " of 2 loops found)."); return l;
            }
        }
    }
}
