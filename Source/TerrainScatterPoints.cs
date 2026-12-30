using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // Drawing a new map: the small decorations scattered on the ground (pebbles and the like) are placed at "blue noise"
    // points, worked out once per map. The game shuffles every cell of the map and keeps a cell if no kept point is
    // within 5 cells, checking each candidate against every point kept so far. On a 1000x1000 map that is 1,000,000
    // candidates against ~50,000 kept points: the recording of a new colony spent 10.8 s of the 21.8 s
    // "map drawing" there (on a 250x250 map it would be well under a tenth of a second).
    // Here the same shuffle (same random numbers) is checked against only the kept points in the neighbouring
    // 5x5-cell squares, with the game's own distance test, so the same cells are kept in the same order.
    [HarmonyPatch(typeof(SectionLayer_TerrainScatter), "GenerateBlueNoisePoints")]
    public static class TerrainScatterPoints
    {
        public static int used, gameWay;
        static MethodInfo shuffle;     // the very InRandomOrder<IntVec3> the game's method calls

        static bool Prepare(MethodBase original)
        {
            if (original == null) return true;
            try
            {
                var code = PatchProcessor.GetOriginalInstructions(original);
                var calls = code.Where(c => c.operand is MethodInfo m && m.Name == "InRandomOrder").Select(c => (MethodInfo)c.operand).ToList();
                bool shape = calls.Count == 1 && code.Count(c => c.operand is MethodInfo m && m.Name == nameof(IntVec3.InHorDistOf)) == 1;
                var ps = calls.Count == 1 ? calls[0].GetParameters() : null;
                if (!shape || ps.Length != 2 || calls[0].ReturnType != typeof(IEnumerable<IntVec3>))
                {
                    Log.Warning("[Gone to Plaid] Ground decoration speed-up: the game's code looks different than expected; left as it is.");
                    return false;
                }
                shuffle = calls[0];
                return true;
            }
            catch (Exception e) { Log.Warning("[Gone to Plaid] Ground decoration speed-up: " + e.Message); return false; }
        }

        static bool Prefix(List<IntVec3> __0, float __1, ref List<IntVec3> __result)
        {
            var cells = __0; float minDist = __1;
            if (cells == null || shuffle == null || !(minDist > 0f) || minDist > 100000f) { gameWay++; return true; }
            var arr = new IntVec3[cells.Count];
            int n = 0;
            foreach (var c in (IEnumerable<IntVec3>)shuffle.Invoke(null, new object[] { cells, null })) arr[n++] = c;
            __result = Pick(arr, minDist);
            used++;
            return false;
        }

        // The game's rule: walk the shuffled cells from the last to the first, keep one if no kept point is within
        // minDist (IntVec3.InHorDistOf). Kept points are filed in squares of side >= minDist, so any kept point that
        // close is in the candidate's square or one of the 8 around it.
        public static List<IntVec3> Pick(IntVec3[] arr, float minDist)
        {
            var kept = new List<IntVec3>();
            if (arr.Length == 0) return kept;
            int minX = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxZ = int.MinValue;
            foreach (var c in arr) { if (c.x < minX) minX = c.x; if (c.x > maxX) maxX = c.x; if (c.z < minZ) minZ = c.z; if (c.z > maxZ) maxZ = c.z; }
            int side = Math.Max(1, (int)Math.Ceiling(minDist));
            long wl = ((long)maxX - minX) / side + 1, hl = ((long)maxZ - minZ) / side + 1;
            if (wl * hl > 64L * 1024 * 1024) return Slow(arr, minDist);     // absurdly spread out: the game's way
            int w = (int)wl, h = (int)hl;
            var head = new int[w * h];
            for (int i = 0; i < head.Length; i++) head[i] = -1;
            var next = new List<int>();
            for (int k = arr.Length - 1; k >= 0; k--)
            {
                var c = arr[k];
                int bx = (c.x - minX) / side, bz = (c.z - minZ) / side;
                bool ok = true;
                for (int z = Math.Max(0, bz - 1); ok && z <= Math.Min(h - 1, bz + 1); z++)
                    for (int x = Math.Max(0, bx - 1); ok && x <= Math.Min(w - 1, bx + 1); x++)
                        for (int j = head[z * w + x]; j >= 0; j = next[j])
                            if (c.InHorDistOf(kept[j], minDist)) { ok = false; break; }
                if (!ok) continue;
                int b = bz * w + bx;
                next.Add(head[b]);
                head[b] = kept.Count;
                kept.Add(c);
            }
            return kept;
        }

        public static List<IntVec3> Slow(IntVec3[] arr, float minDist)
        {
            var kept = new List<IntVec3>();
            for (int k = arr.Length - 1; k >= 0; k--)
            {
                bool ok = true;
                for (int j = 0; j < kept.Count; j++) if (arr[k].InHorDistOf(kept[j], minDist)) { ok = false; break; }
                if (ok) kept.Add(arr[k]);
            }
            return kept;
        }
    }

    // Every square of the map then walks all of those points (about 50,000 on a 1000 x 1000 map) to find the ones on its own tiles. Here they are
    // filed by square once and a square is given its own, in the same order: the game's code does nothing with the others, so all of it, dice
    // included, comes out the same.
    [HarmonyPatch(typeof(SectionLayer_TerrainScatter), "GenerateScats")]
    public static class ScatterBySquare
    {
        sealed class Index { public int w, h, sx, sz; public int[] first, order; }
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<List<IntVec3>, Index> index = new System.Runtime.CompilerServices.ConditionalWeakTable<List<IntVec3>, Index>(); static readonly List<IntVec3> own = new List<IntVec3>();
        static readonly MethodInfo points = AccessTools.Method(typeof(SectionLayer_TerrainScatter), "GetScatPoints"); static readonly Func<Map, List<IntVec3>> Points = points == null ? null : AccessTools.MethodDelegate<Func<Map, List<IntVec3>>>(points);
        static readonly AccessTools.FieldRef<SectionLayer, Section> SectionOf = AccessTools.FieldRefAccess<SectionLayer, Section>("section"); public static long asked;
        static bool Prepare() => PlaidMod.Settings.speedMapPieces && Points != null;
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Crowd.Replace(code, "decorations on the ground", (points, new[] { new CodeInstruction(OpCodes.Ldarg_0), CodeInstruction.Call(typeof(ScatterBySquare), nameof(Own)) }));
        // the points are kept under the numbers of the world and the map alone: a map of another size with the same numbers would get the points of the first one
        sealed class Size { public int x, z; } static readonly System.Runtime.CompilerServices.ConditionalWeakTable<List<IntVec3>, Size> madeFor = new System.Runtime.CompilerServices.ConditionalWeakTable<List<IntVec3>, Size>(); static readonly FieldInfo kept = AccessTools.Field(typeof(SectionLayer_TerrainScatter), "cachedScatterablePoints");
        static List<IntVec3> For(Map map) { var all = Points(map); var s = madeFor.GetValue(all, _ => new Size { x = map.Size.x, z = map.Size.z }); if (s.x == map.Size.x && s.z == map.Size.z || !(kept?.GetValue(null) is System.Collections.IDictionary d)) return all; d.Clear(); all = Points(map); madeFor.GetValue(all, _ => new Size { x = map.Size.x, z = map.Size.z }); return all; }
        static List<IntVec3> Own(Map map, SectionLayer layer) { var all = For(map); return (MapPieces.OnDemand || MapPieces.Quiet) && UnityData.IsInMainThread ? Of(all, SectionOf(layer).CellRect, map.Size.x, map.Size.z) : all; }
        public static List<IntVec3> Of(List<IntVec3> all, CellRect r, int sx, int sz)
        {
            const int S = Section.Size; if (r.minX % S != 0 || r.minZ % S != 0 || r.Width > S || r.Height > S) return all;
            if (!index.TryGetValue(all, out var ix))
            {
                ix = new Index { w = (sx + S - 1) / S, h = (sz + S - 1) / S, sx = sx, sz = sz }; var n = new int[ix.w * ix.h + 1]; foreach (var c in all) { if (c.x < 0 || c.z < 0 || c.x >= sx || c.z >= sz) return all; n[c.z / S * ix.w + c.x / S + 1]++; }
                for (int i = 1; i < n.Length; i++) n[i] += n[i - 1]; ix.first = (int[])n.Clone(); ix.order = new int[all.Count]; for (int i = 0; i < all.Count; i++) { var c = all[i]; ix.order[n[c.z / S * ix.w + c.x / S]++] = i; } index.Add(all, ix);
            }
            if (ix.sx != sx || ix.sz != sz) return all;
            asked++; own.Clear(); int at = r.minZ / S * ix.w + r.minX / S; for (int k = ix.first[at]; k < ix.first[at + 1]; k++) own.Add(all[ix.order[k]]); return own;
        }
    }
}
