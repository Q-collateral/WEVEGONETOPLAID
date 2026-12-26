using System; using System.Collections.Generic; using System.Numerics; using System.Runtime.CompilerServices; using Verse;

namespace GoneToPlaid
{
    // Pieces that many parts of the mod need. Data is passed to them; what they are used for they don't know. One switch for all, so a test can run everything with them and without: `templates=0` in a test list,
    // or the setting. A part that is switched off goes its own old way (or the game's, where there is no old way).
    public static class Templates
    {
        static bool? forced; public static bool On { get => forced ?? PlaidMod.Settings?.templates ?? true; } public static void Force(bool? on) => forced = on; public static string Says => On ? "on" : "off";
    }

    // ---- 1. A map of yes and no: one bit for each tile, row by row, each row beginning with a number of its own. 64 tiles are asked, joined or counted at once.
    public sealed class TileMap
    {
        public readonly int w, h, row; public readonly ulong[] b;
        public TileMap(int w, int h) { this.w = w; this.h = h; row = w + 63 >> 6; b = new ulong[row * h]; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public bool Inside(int x, int z) => (uint)x < (uint)w && (uint)z < (uint)h;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public bool Has(int x, int z) => (b[z * row + (x >> 6)] >> (x & 63) & 1) != 0;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Add(int x, int z) => b[z * row + (x >> 6)] |= 1UL << (x & 63);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Take(int x, int z) => b[z * row + (x >> 6)] &= ~(1UL << (x & 63));
        public void Clear() => Array.Clear(b); public long Count() { long n = 0; foreach (var v in b) n += BitOperations.PopCount(v); return n; }
        // the part of number k of a row that lies between the columns from and to
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong Part(int k, int from, int to) => (from >> 6 == k ? ~0UL << (from & 63) : ~0UL) & (to >> 6 == k ? ~0UL >> (63 - (to & 63)) : ~0UL);
        public void Fill(int x0, int z0, int x1, int z1) { x0 = Math.Max(x0, 0); z0 = Math.Max(z0, 0); x1 = Math.Min(x1, w - 1); z1 = Math.Min(z1, h - 1); if (x0 <= x1) for (int z = z0; z <= z1; z++) for (int k = x0 >> 6; k <= x1 >> 6; k++) b[z * row + k] |= Part(k, x0, x1); }
        public bool Any(int x0, int z0, int x1, int z1) { x0 = Math.Max(x0, 0); z0 = Math.Max(z0, 0); x1 = Math.Min(x1, w - 1); z1 = Math.Min(z1, h - 1); if (x0 <= x1) for (int z = z0; z <= z1; z++) for (int k = x0 >> 6; k <= x1 >> 6; k++) if ((b[z * row + k] & Part(k, x0, x1)) != 0) return true; return false; }
        // of the 64 tiles of number k in row z: those with a marked tile at one of their four sides
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public ulong Beside(int k, int z) { int at = z * row + k; ulong o = b[at], n = o << 1 | o >> 1; if (k > 0) n |= b[at - 1] >> 63; if (k + 1 < row) n |= b[at + 1] << 63; if (z > 0) n |= b[at - row]; if (z + 1 < h) n |= b[at + row]; return n; }
        // up to 57 tiles of row z from column x on, as the lowest bits; what lies outside of the map is empty
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public ulong From(int x, int z, int n)
        {
            if ((uint)z >= (uint)h) return 0; ulong keep = (1UL << n) - 1; if (x < 0) { if (x + n <= 0) return 0; return b[z * row] << -x & keep; } int k = x >> 6, s = x & 63; if (k >= row) return 0; ulong v = b[z * row + k] >> s; if (s > 0 && k + 1 < row) v |= b[z * row + k + 1] << (64 - s); return v & keep;
        }
        // how many of the eight tiles around are marked (the tile itself must not be)
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public int Around(int x, int z) => BitOperations.PopCount(From(x - 1, z - 1, 3) | From(x - 1, z, 3) << 3 | From(x - 1, z + 1, 3) << 6);
        // goes through all marked tiles, row by row: for (int i = m.Next(-1); i >= 0; i = m.Next(i)), i = z * w + x
        public int Next(int i) { int x = 0, z = 0; if (i >= 0) { x = i % w + 1; z = i / w; if (x == w) { x = 0; z++; } } for (; z < h; z++, x = 0) for (int k = x >> 6; k < row; k++) { ulong v = b[z * row + k]; if (k == x >> 6) v &= ~0UL << (x & 63); if (v != 0) return z * w + (k << 6) + BitOperations.TrailingZeroCount(v); } return -1; }
    }

    // ---- 2. The best one first: things wait with a score, and the one with the highest score is taken. 2,048 drawers by score (32 for each doubling, taken from the number's own bits), and one small map of bits that says
    // which of them hold something. Nothing has to be sorted. Two scores in the same drawer are up to 3% apart; of those the one that came last is taken first.
    // (64 doublings, from 1e-15 to 16,000. Squared scores take twice as many doublings as plain ones: with the 32 of before, everything more than about 4,000 tiles away would have ended in the lowest drawer, without any order.)
    public sealed class BestFirst
    {
        const int Drawers = 2048, Below = 127 - 50 << 5; readonly int[] drawer = new int[Drawers], inside = new int[Drawers]; readonly ulong[] full = new ulong[Drawers / 64]; int[] who = new int[4096], next = new int[4096]; int count, free;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int DrawerOf(float score) { int k = (BitConverter.SingleToInt32Bits(score) >> 18) - Below; return k < 0 ? 0 : k >= Drawers ? Drawers - 1 : k; }
        public static float LowestIn(int d) => BitConverter.Int32BitsToSingle(d + Below << 18);
        public void Clear() { Array.Clear(drawer); Array.Clear(inside); Array.Clear(full); count = 0; free = 0; }
        public void Put(float score, int what)
        {
            int i; if (free > 0) { i = free - 1; free = next[i]; } else { if (count == who.Length) { Array.Resize(ref who, count * 2); Array.Resize(ref next, count * 2); } i = count++; }
            int d = DrawerOf(score); who[i] = what; next[i] = drawer[d]; drawer[d] = i + 1; inside[d]++; full[d >> 6] |= 1UL << (d & 63);
        }
        public int Best { get { for (int k = full.Length - 1; k >= 0; k--) if (full[k] != 0) return k << 6 | 63 - BitOperations.LeadingZeroCount(full[k]); return -1; } }
        public int Take(int d) { int i = drawer[d] - 1, r = who[i]; drawer[d] = next[i]; next[i] = free; free = i + 1; if (--inside[d] == 0) full[d >> 6] &= ~(1UL << (d & 63)); return r; }
        // a score that n of those waiting reach; 0: there are fewer than n
        public float Reached(int n) { int have = 0; for (int k = full.Length - 1; k >= 0; k--) for (ulong v = full[k]; v != 0;) { int d = k << 6 | 63 - BitOperations.LeadingZeroCount(v); v &= ~(1UL << (d & 63)); have += inside[d]; if (have >= n) return LowestIn(d); } return 0f; }
    }

    // ---- 3. Every row by itself, shared between the cores: the body gets the row, and hands back how much there was to do.
    public static class Rows
    {
        public static long All(int rows, Func<int, long> body, int atLeast = 4) { long all = 0; WorkScheduler.For(rows, atLeast, (a, e) => { long n = 0; for (int r = a; r < e; r++) n += body(r); System.Threading.Interlocked.Add(ref all, n); }); return all; }
    }
}
