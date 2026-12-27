using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Intrinsics;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // The smooth islands of Biomes! (Islands, Core, Framework): for every second tile of the island a disc of soil is laid over the map, and every tile under it gets the same small amount more.
    // The discs grow with the map, so it is the size of the map times the size of a disc: 8 seconds on 1000 x 1000. Here only the ends of each row of a disc are noted. Added up they say how many
    // discs lie over a tile, and the amount is added that many times: the same numbers to the last digit, and the same lots drawn in the same order.
    public static class IslandsFast
    {
        public static long islands, discs; public static double ms; static bool looked, inside; static MethodInfo of; static string why = "";
        internal static void Zero() { islands = discs = 0; ms = 0; } public static string Report() => why != "" ? "; smooth islands: " + why : islands == 0 ? "" : $"; smooth islands {islands} from {discs:N0} discs ({ms:0} ms)";
        internal static void PutIn(Harmony h)
        {
            if (!PlaidMod.Settings.speedMaking) return; if (inside && Harmony.GetPatchInfo(of)?.Owners.Contains(h.Id) != true) inside = looked = false; if (looked) return; var t = AccessTools.TypeByName("BiomesCore.MapGeneration.GenStep_IslandShape_Smooth"); if (t == null) return; looked = true; why = "";
            try { of = AccessTools.DeclaredMethod(t, "Makelandmass"); if (of == null || Print(of) != 0x3b82d8794e1a140f) { why = "this version of Biomes! isn't known" + (of == null ? "" : $" ({Print(of):x16})"); return; } h.Patch(of, prefix: new HarmonyMethod(typeof(IslandsFast), nameof(Prefix))); inside = true; } catch (Exception e) { why = (e.InnerException ?? e).Message; }
        }
        // what a function does, in one number: its steps, its numbers and the names it uses
        internal static ulong Print(MethodBase m)
        {
            ulong x = 14695981039346656037; void S(string s) { foreach (char c in s) x = (x ^ c) * 1099511628211; x = (x ^ 0xffff) * 1099511628211; }
            foreach (var c in PatchProcessor.GetOriginalInstructions(m)) { S(c.opcode.Name.EndsWith(".s", StringComparison.Ordinal) ? c.opcode.Name.Substring(0, c.opcode.Name.Length - 2) : c.opcode.Name); switch (c.operand) { case MemberInfo q: S(q.DeclaringType?.Name + "." + q.Name); break; case LocalBuilder l: S("" + l.LocalIndex); break; case Label: case Label[]: break; case null: break; default: S(Convert.ToString(c.operand, System.Globalization.CultureInfo.InvariantCulture)); break; } } return x;
        }

        static bool Prefix(List<IntVec3> __0, ref MapGenFloatGrid __1, Map __2, IntRange ___SizeRange, int ___totalDist)
        {
            if (__0 == null || __1 == null || __2 == null || !Making.OnHere || Making.OffHere) return true; var sw = Stopwatch.StartNew(); int w = __2.Size.x, h = __2.Size.z; float more = 0.06f; if (___totalDist < 90) more = 0.09f; if (___totalDist < 70) more = 0.13f; if (___totalDist < 55) more = 0.2f; if (___totalDist < 30) more = 0.3f;
            // lots in the same order; the discs by size
            var ends = new int[(w + 1) * h]; var half = new Dictionary<float, int[]>(); foreach (var c in __0)
            {
                if (!Rand.Bool) continue; float r; if (Rand.Chance(0.3f)) r = Rand.Chance(0.2f) ? Math.Min(56f, 3.5f * ___SizeRange.RandomInRange) : Math.Min(56f, 2f * ___SizeRange.RandomInRange); else r = Math.Min(56, ___SizeRange.RandomInRange);
                if (!half.TryGetValue(r, out var rows)) half[r] = rows = Rows(r); discs++; int top = rows.Length - 1; for (int dz = -top; dz <= top; dz++) { int z = c.z + dz; if ((uint)z >= (uint)h) continue; int a = rows[Math.Abs(dz)]; if (a < 0) continue; int x0 = c.x - a, x1 = c.x + a + 1; if (x1 <= 0 || x0 >= w) continue; int at = z * (w + 1); ends[at + (x0 < 0 ? 0 : x0)]++; ends[at + (x1 > w ? w : x1)]--; }
            }
            var g = __1; WorkScheduler.For(h, 1, (a, b) => { var v = new float[w + 8]; var n = new int[w + 8]; for (int z = a; z < b; z++) { int sum = 0, most = 0, at = z * (w + 1); for (int x = 0; x < w; x++) { sum += ends[at + x]; n[x] = sum; if (sum > most) most = sum; } if (most == 0) continue; for (int x = 0; x < w; x++) v[x] = g[new IntVec3(x, 0, z)]; Add(v, n, w, more); for (int x = 0; x < w; x++) if (n[x] > 0) g[new IntVec3(x, 0, z)] = v[x]; } });
            islands++; ms += sw.Elapsed.TotalMilliseconds; return false;
        }
        // one after the other, as before (many small amounts are not the same as one large one), but eight tiles at a time
        static void Add(float[] v, int[] n, int w, float more)
        {
            var m = Vector256.Create(more); for (int x = 0; x < w; x += 8) { var k = Vector256.Create(n, x); int most = 0, least = int.MaxValue; for (int i = x; i < x + 8; i++) { if (i >= w) { continue; } if (n[i] > most) most = n[i]; if (n[i] < least) least = n[i]; } var a = Vector256.Create(v, x); int j = 0; for (; j < least; j++) a += m; for (; j < most; j++) a = Vector256.ConditionalSelect(Vector256.GreaterThan(k, Vector256.Create(j)).AsSingle(), a + m, a); a.CopyTo(v, x); }
        }
        // a disc as the game draws it (all tiles of its list up to this distance): how far it goes to each side in every row
        static int[] Rows(float r) { int n = GenRadial.NumCellsInRadius(r); int top = 0; for (int i = 0; i < n; i++) top = Math.Max(top, Math.Abs(GenRadial.RadialPattern[i].z)); var rows = new int[top + 1]; Array.Fill(rows, -1); long all = 0; for (int i = 0; i < n; i++) { var c = GenRadial.RadialPattern[i]; int z = Math.Abs(c.z); if (Math.Abs(c.x) > rows[z]) rows[z] = Math.Abs(c.x); } for (int z = 0; z <= top; z++) all += (rows[z] * 2 + 1) * (z == 0 ? 1 : 2); if (all != n) throw new InvalidOperationException("a disc of " + r + " isn't round"); return rows; }
    }
}
