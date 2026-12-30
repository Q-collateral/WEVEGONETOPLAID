using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Verse;

namespace GoneToPlaid
{
    // Maps of yes and no, looked at with the processor's wide instructions: four numbers of 64 tiles at a time (256 bits; most processors people play on have nothing wider).
    public static unsafe class TileBits
    {
        public static bool Off;      // (for comparing: one number at a time)
        // the next number from k to end that isn't empty in one of the two; end + 1: none
        public static int Next(ulong[] a, ulong[] b, int k, int end)
        {
            if (k > end) return end + 1; if (end >= a.Length || b != null && end >= b.Length) throw new IndexOutOfRangeException();
            fixed (ulong* p = a, q = b)
            {
                if (!Off && Vector256.IsHardwareAccelerated)
                {
                    if (q == null) { for (; k + 3 <= end; k += 4) { var v = Vector256.Load(p + k); if (v != Vector256<ulong>.Zero) break; } }
                    else for (; k + 3 <= end; k += 4) { var v = Vector256.Load(p + k) | Vector256.Load(q + k); if (v != Vector256<ulong>.Zero) break; }
                }
                for (; k <= end; k++) if ((p[k] | (q == null ? 0 : q[k])) != 0) return k; return end + 1;
            }
        }
        // the bits from x to e (not e itself) of a row
        public static void Fill(ulong[] a, int row, int x, int e) { for (int k = x >> 6; k <= e - 1 >> 6; k++) { ulong v = ~0UL; if (k == x >> 6) v &= ~0UL << (x & 63); if (k == e - 1 >> 6 && (e & 63) != 0) v &= (1UL << (e & 63)) - 1; a[row + k] |= v; } }
        // row z of the tiles that have a bit within three tiles, in every direction; false: none
        public static bool Around(ulong[] at, int row, int h, int z, ulong[] to)
        {
            int z0 = Math.Max(0, z - 3), z1 = Math.Min(h - 1, z + 3), n = 0; ulong any = 0; Span<ulong> line = to.AsSpan(0, row); line.Clear();
            fixed (ulong* p = at, o = to)
            {
                for (int q = z0; q <= z1; q++) { ulong* r = p + (long)q * row; int k = 0; if (!Off && Vector256.IsHardwareAccelerated) for (; k + 4 <= row; k += 4) (Vector256.Load(o + k) | Vector256.Load(r + k)).Store(o + k); for (; k < row; k++) o[k] |= r[k]; }
                n = Next(to, null, 0, row - 1); if (n >= row) return false; ulong left = 0; for (int k = 0; k < row; k++) { ulong v = o[k], right = k + 1 < row ? o[k + 1] : 0; o[k] = v | v << 1 | v << 2 | v << 3 | v >> 1 | v >> 2 | v >> 3 | left >> 63 | left >> 62 | left >> 61 | right << 63 | right << 62 | right << 61; left = v; any |= o[k]; }
            }
            return any != 0;
        }
        // from tile i on: where does the ground stop being t? (at most `end`). Ground is a list of links to the kinds of ground; four links are compared at once. A clean-up may move what the links lead to while this looks: then the row is looked at again, link by link.
        public static int SameGround(TerrainGrid g, int i, int end, TerrainDef t)
        {
            int k = i + 1; if (Off || t == null || !Vector256.IsHardwareAccelerated || sizeof(nint) != 8) { while (k < end && ReferenceEquals(g.TerrainAt(k), t)) k++; return k; }
            if (g.topGrid != null && g.topGrid.Length == 0 && TileNumbers.Of(g.map) is { } sheet) return sheet.Run(k, end, t);
            var top = g.topGrid; var temp = g.tempGrid; var found = g.foundationGrid; if (top == null || temp == null || found == null || end > top.Length || end > temp.Length || end > found.Length) { while (k < end && ReferenceEquals(g.TerrainAt(k), t)) k++; return k; }
            int before = GC.CollectionCount(0); int from = k; ref nint a = ref Unsafe.As<TerrainDef, nint>(ref MemoryMarshal.GetArrayDataReference(top)), b = ref Unsafe.As<TerrainDef, nint>(ref MemoryMarshal.GetArrayDataReference(temp)), c = ref Unsafe.As<TerrainDef, nint>(ref MemoryMarshal.GetArrayDataReference(found)); var same = Vector256.Create(Unsafe.As<TerrainDef, nint>(ref t));
            for (; k + 4 <= end; k += 4) { var over = Vector256.LoadUnsafe(ref b, (nuint)k) | Vector256.LoadUnsafe(ref c, (nuint)k) | (Vector256.LoadUnsafe(ref a, (nuint)k) ^ same); if (over != Vector256<nint>.Zero) break; }
            if (GC.CollectionCount(0) != before) k = from; while (k < end && ReferenceEquals(g.TerrainAt(k), t)) k++; return k;
        }
    }
}
