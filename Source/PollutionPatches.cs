using System; using System.Collections.Generic; using System.Diagnostics; using System.Numerics; using System.Runtime.CompilerServices; using System.Runtime.Intrinsics; using System.Runtime.Intrinsics.X86; using System.Threading.Tasks; using HarmonyLib; using RimWorld; using UnityEngine; using Verse; using Verse.Noise;

namespace GoneToPlaid
{
    // Pollution of a whole map, a patch at a time instead of a tile at a time.
    // The game takes the best tile beside the pollution, a thousand times for each patch. Which tiles it ends up with depends only on one limit: everything that hangs together with the start and has at least this score.
    //  1. In a square around the start (64, 128, 256 ... tiles wide) all scores are worked out at once, squared, so without a root: (noise and distance from the landing spot)² x 1/(dx² + dz²) x (1 + polluted neighbours / 32)².
    //  2. The limit is searched by halving: which tiles reach it (eight are compared at once), which of those hang together with the start (rows of bits spread to their four sides), how many are they?
    //  3. The last few tiles, up to exactly the number wanted, are taken best first from drawers (BestFirst).
    //  4. If a tile outside the square could be better than the limit, the square was too small and is doubled. From 256 tiles on (the start lies deep inside of old pollution) most of a square would be looked at for nothing:
    //     there only the edge of the old pollution is read, 64 tiles at once, and all tiles are taken best first (Far). The scores are the same.
    // Several patches are worked out at the same time (how many depends only on the size of the map) and put on the map in their order; one that wants a tile an earlier one of its group has taken is worked out again. So the map is the
    // same with one core or thirty. The game is told once, at the end.
    public static unsafe class PollutionPatches
    {
        public static long again, wider, done, rounds; internal static readonly long[] sizes = new long[6], ticks = new long[6]; static string Each() { var a = new string[6]; for (int i = 0; i < 6; i++) a[i] = sizes[i] == 0 ? "-" : (ticks[i] * 1e6 / Stopwatch.Frequency / sizes[i]).ToString("0"); return string.Join("/", a); } public static double msWork, msTell; public static string Report() => done == 0 ? "" : $" ({done:N0} patches at once, squares of 64/128/256/512/1024/more: {string.Join("/", sizes)} at {Each()} us each, {again:N0} worked out again because of a neighbour, {rounds:N0} rounds; told the game in {msTell:0.0} ms)"; public static void Zero() { again = wider = done = rounds = 0; Array.Clear(sizes); Array.Clear(ticks); msWork = msTell = 0; }
        internal static int Cores = 0; internal const float Farther = 0.8f;

        internal sealed class Ground { public int[] up; public int w, h, row; public TileMap ever, dirt; public float[] weight; public float highest; public int[] free; }     // (weight: squared, with 16 empty places before and after)
        // 1 / distance squared for everything up to 64 tiles away: 35 KB, which the processor keeps right beside it. Further away it is worked out, in the same way, so that both give the same number to the last bit.
        // (The processor's quick estimate isn't used: it is slower here, and it gives different numbers on processors of different makers, so the same seed could give different maps.)
        const int Near = 64, Across = 136; static readonly float[] near = Table(); static float[] Table() { var t = new float[(Near + 1) * Across]; for (int z = 0; z <= Near; z++) for (int x = 0; x < Across; x++) { int dx = x - Near; t[z * Across + x] = dx == 0 && z == 0 ? 0f : 1f / ((float)dx * dx + (float)z * z); } return t; }
        internal sealed class Patch
        {
            public int x0, z0, W, side, count; public ulong[] have = new ulong[0];
            ulong[] may = new ulong[0], seen = new ulong[0], tmp = new ulong[0], best = new ulong[0]; float[] score; readonly BestFirst wait = new BestFirst(); Ground g; int rx, rz;
            // the tiles this patch adds are the bits of `have`: W columns of 64 tiles, each column from top to bottom. Which of these numbers aren't empty is written down (hit), so a patch of 1,000 tiles in a square of 8,192 x 8,192 is read, written and wiped by its few hundred numbers and not by a million
            int[] hit = new int[512], met = new int[1024]; int hits, mets; ulong[] keep = new ulong[64];
            void Wipe() { for (int i = 0; i < hits; i++) have[hit[i]] = 0; for (int i = 0; i < mets; i++) best[met[i]] = 0; hits = mets = 0; }
            static void Note(ref int[] l, ref int n, int i) { if (n == l.Length) Array.Resize(ref l, n * 2); l[n++] = i; }
            public void Work(Ground on, int root, int n)
            {
                g = on; rx = root % g.w; rz = root / g.w; long t0 = Stopwatch.GetTimestamp(); Wipe(); for (W = 1; ; W *= 2) { side = 64 * W; x0 = rx - side / 2; z0 = rz - side / 2; bool whole = x0 <= 0 && z0 <= 0 && x0 + side >= g.w && z0 + side >= g.h; if ((whole || Open(n) >= n) && (W <= Small || whole && W == 1 ? Small2(n, whole) : Far(n))) { int q = Math.Min(5, BitOperations.Log2((uint)W)); System.Threading.Interlocked.Increment(ref sizes[q]); System.Threading.Interlocked.Add(ref ticks[q], Stopwatch.GetTimestamp() - t0); break; } System.Threading.Interlocked.Increment(ref wider); }
                count = 0; for (int i = 0; i < hits; i++) count += BitOperations.PopCount(have[hit[i]]);
            }
            // how many tiles in the square can still be polluted: when there are too few, nothing else has to be looked at
            int Open(int n) { int c = 0; for (int bz = Math.Max(0, z0 + 63 >> 6); bz + 1 << 6 <= Math.Min(g.h, z0 + side) && c < n; bz++) for (int bx = Math.Max(0, x0 + 63 >> 6); bx + 1 << 6 <= Math.Min(g.w, x0 + side); bx++) c += g.free[bz * g.row + bx]; if (c >= n) return c; c = 0; for (int r = Math.Max(0, -z0); r < side && z0 + r < g.h; r++) for (int k = 0; k < W; k++) c += BitOperations.PopCount(Bits(g.ever, x0 + (k << 6), z0 + r) & ~Bits(g.dirt, x0 + (k << 6), z0 + r)); return c; }
            internal static int Small = 2;
// (only the front of the lists is used here, and only that is wiped: the lists may be long from a patch in a large square)
            bool Small2(int n, bool whole) { int all = W * side; Front(have, all); Front(best, all); hits = mets = 0; bool ok = Try(n, whole); if (ok) for (int i = 0; i < all; i++) if (have[i] != 0) Note(ref hit, ref hits, i); if (!ok) Front(have, all); else if (have.Length > all) Array.Clear(have, all, Math.Min(16, have.Length - all)); Front(best, all); return ok; }
            static void Front(ulong[] a, int all) => Array.Clear(a, 0, Math.Min(a.Length, all + 16));
            int Top(int i) { var up = g.up; int p = up[i]; if (p == i) return i; for (;;) { int q = up[p]; if (q == p) return p; up[i] = q; i = q; p = up[i]; if (p == i) return i; } }     // (ways are made shorter while reading: nobody joins anything at this time, so several cores may do it at once)
            float Score(int x, int z) { int dx = x - rx, dz = Math.Abs(z - rz); float p = 1f + g.dirt.Around(x, z) * 0.03125f, one = dz <= Near && dx >= -Near && dx <= Near ? near[dz * Across + dx + Near] : 1f / ((float)dx * dx + (float)dz * dz); return g.weight[16 + z * g.w + x] * one * (p * p); }
            bool Far(int n)
            {
                int all = W * side; Wipe(); if (have.Length < all + 8) have = new ulong[all + 8]; if (best.Length < all + 8) best = new ulong[all + 8]; wait.Clear(); var dirt = g.dirt; var ever = g.ever; int w = g.w, home = -1;
                if (!dirt.Has(rx, rz)) { if (!ever.Has(rx, rz)) return true; Met(rx, rz); Mark(rx, rz); if (--n == 0) return true; Round(rx, rz); } else home = Top(rz * w + rx);
                for (int inX = 0, inZ = 0, inside = 0; ; )
                {
                    // the edge of the old pollution in this square, without the smaller square that was looked at before, and without those that n better ones are already waiting for
                    bool whole = x0 <= 0 && z0 <= 0 && x0 + side >= w && z0 + side >= g.h; int half = side / 2; float low = whole ? 0f : g.highest / ((half + 1f) * (half + 1f)), cut = wait.Reached(n) / 1.5625f;
                    if (home >= 0)
                    {
                        int xa = Math.Max(x0, 0), xb = Math.Min(x0 + side, w) - 1, za = Math.Max(z0, 0), zb = Math.Min(z0 + side, g.h) - 1;
                        int band = -1, ks = 0; for (int z = za; z <= zb; z++)
                        {
                            // blocks of 64 x 64 tiles in which nothing is left to pollute are passed by as a whole
                            if (z >> 6 != band) { band = z >> 6; ks = 0; for (int k = xa >> 6; k <= xb >> 6; k++) if (g.free[band * dirt.row + k] != 0) { if (ks == some.Length) Array.Resize(ref some, ks * 2); some[ks++] = k; } } if (ks == 0) { z = (band + 1 << 6) - 1; continue; }
                            bool middle = inside > 0 && z >= inZ && z < inZ + inside; for (int q = 0; q < ks; q++)
                            {
                                int k = some[q];
                                int at = z * dirt.row + k; ulong b = ever.b[at] & ~dirt.b[at]; if (b == 0) continue; b &= TileMap.Part(k, xa, xb); if (middle && inX + inside - 1 >= k << 6 && inX <= (k << 6 | 63)) b &= ~TileMap.Part(k, Math.Max(inX, k << 6), Math.Min(inX + inside - 1, k << 6 | 63)); if (b == 0) continue; b &= dirt.Beside(k, z);
                                for (; b != 0; b &= b - 1)
                                {
                                    int x = (k << 6) + BitOperations.TrailingZeroCount(b), j = z * w + x; float ax = x - rx, az = z - rz; if (g.weight[16 + j] < cut * (ax * ax + az * az)) continue; int mi = (x - x0 >> 6) * side + z - z0; ulong bit = 1UL << (x - x0 & 63); if ((best[mi] & bit) != 0) continue;
                                    if (!(x > 0 && dirt.Has(x - 1, z) && Top(j - 1) == home || x + 1 < w && dirt.Has(x + 1, z) && Top(j + 1) == home || z > 0 && dirt.Has(x, z - 1) && Top(j - w) == home || z + 1 < g.h && dirt.Has(x, z + 1) && Top(j + w) == home)) continue; if (best[mi] == 0) Note(ref met, ref mets, mi); best[mi] |= bit; wait.Put(Score(x, z), j);
                                }
                            }
                        }
                    }
                    int least = whole ? -1 : BestFirst.DrawerOf(low); while (n > 0) { int d = wait.Best; if (d <= least) break; int j = wait.Take(d), x = j % w, z = j / w; Mark(x, z); n--; Round(x, z); }
                    if (n == 0 || whole) return true;
                    // twice as wide
                    inX = x0; inZ = z0; inside = side; Wider(ref have, hit, hits); Wider(ref best, met, mets); x0 -= side / 2; z0 -= side / 2; W *= 2; side *= 2; System.Threading.Interlocked.Increment(ref wider);
                }
            }
            // the same tiles in a square twice as wide: every number that isn't empty moves to its new place
            void Wider(ref ulong[] a, int[] l, int n)
            {
                int s2 = side * 2; if (keep.Length < n) keep = new ulong[Math.Max(n, keep.Length * 2)]; for (int i = 0; i < n; i++) { keep[i] = a[l[i]]; a[l[i]] = 0; } if (a.Length < W * 2 * s2 + 8) a = new ulong[W * 2 * s2 + 8]; for (int i = 0; i < n; i++) { int k = l[i] / side, r = l[i] % side; a[l[i] = (k + W / 2) * s2 + r + side / 2] = keep[i]; }
            }
            int[] some = new int[128];
            void Met(int x, int z) { int i = (x - x0 >> 6) * side + z - z0; if (best[i] == 0) Note(ref met, ref mets, i); best[i] |= 1UL << (x - x0 & 63); }
            void Round(int x, int z) { if (x > 0) One(x - 1, z); if (x + 1 < g.w) One(x + 1, z); if (z > 0) One(x, z - 1); if (z + 1 < g.h) One(x, z + 1); }
            void One(int x, int z) { int a = x - x0, r = z - z0; if ((uint)a >= (uint)side || (uint)r >= (uint)side) return; int mi = (a >> 6) * side + r; ulong bit = 1UL << (a & 63); if ((best[mi] & bit) != 0) return; if (best[mi] == 0) Note(ref met, ref mets, mi); best[mi] |= bit; if (g.ever.Has(x, z) && !g.dirt.Has(x, z)) wait.Put(Score(x, z), z * g.w + x); }
            void Mark(int x, int z) { int i = (x - x0 >> 6) * side + z - z0; if (have[i] == 0) Note(ref hit, ref hits, i); have[i] |= 1UL << (x - x0 & 63); }
            // has someone else taken one of these tiles in the meantime?
            public bool Taken() { for (int i = 0; i < hits; i++) if ((have[hit[i]] & Bits(g.dirt, x0 + (hit[i] / side << 6), z0 + hit[i] % side)) != 0) return true; return false; }
            [MethodImpl(MethodImplOptions.AggressiveInlining)] static ulong Bits(TileMap t, int x, int z) { if ((uint)z >= (uint)t.h) return 0; int k = x >> 6, s = x & 63; ulong v = (uint)k < (uint)t.row ? t.b[z * t.row + k] >> s : 0; if (s > 0 && (uint)(k + 1) < (uint)t.row) v |= t.b[z * t.row + k + 1] << 64 - s; return v; }

            bool Try(int n, bool whole)
            {
                int all = W * side, pad = 4; if (score == null || score.Length < side * side + 16 || have.Length < all + 2 * pad || may.Length < all + 2 * pad || best.Length < all + 8) { have = new ulong[all + 8]; may = new ulong[all + 8]; seen = new ulong[all + 8]; tmp = new ulong[all + 8]; best = new ulong[all + 8]; score = new float[side * side + 16]; }
                fixed (ulong* home = have, open = may, comp = seen, pass = tmp, good = best) fixed (float* sc = score) fixed (float* wt = g.weight)
                {
                    // the ground: what is polluted, what can still be
                    for (int k = 0; k < W; k++) for (int r = 0; r < side; r++) { int i = k * side + r; ulong d = Bits(g.dirt, x0 + (k << 6), z0 + r); pass[i] = d; open[i] = Bits(g.ever, x0 + (k << 6), z0 + r) & ~d; }
                    int half = side / 2, at0 = (half >> 6) * side + half; ulong bit = 1UL << (half & 63); new Span<ulong>(home, all).Clear(); home[at0] = bit; bool first = (pass[at0] & bit) == 0; if (first) { if ((open[at0] & bit) == 0) { new Span<ulong>(home, all).Clear(); return true; } open[at0] &= ~bit; n--; } else Spread(home, pass, W, side);
                    float most = Scores(sc, wt, open, pass); if (n > 0 && most <= 0f && !whole) return false; if (n <= 0 || most <= 0f) { Only(home, pass, first, at0, bit); return true; }
                    // the lowest limit for which this square is large enough
                    float low = whole ? 0f : g.highest / ((half + 1f) * (half + 1f)); int lo = Math.Max(BitConverter.SingleToInt32Bits(low), 1), hi = BitConverter.SingleToInt32Bits(most) + 1; if (!whole && lo >= hi) return false;
                    Buffer.MemoryCopy(home, comp, all * 8L, all * 8L); Reach(pass, sc, open, home, BitConverter.Int32BitsToSingle(lo)); Spread(comp, pass, W, side); int have1 = Count(comp, home, all); if (have1 < n && !whole) return false;
                    int got = 0; Buffer.MemoryCopy(home, good, all * 8L, all * 8L);
                    if (have1 <= n) { Buffer.MemoryCopy(comp, good, all * 8L, all * 8L); got = have1; }
                    else for (int step = 0; step < 14 && hi - lo > 1 << 15 && got < n; step++)
                    {
                        int mid = lo + (hi - lo) / 2; Reach(pass, sc, open, home, BitConverter.Int32BitsToSingle(mid)); Buffer.MemoryCopy(good, comp, all * 8L, all * 8L); Spread(comp, pass, W, side); int c = Count(comp, home, all); if (c <= n) { hi = mid; got = c; Buffer.MemoryCopy(comp, good, all * 8L, all * 8L); } else lo = mid; if (got * 16 >= n * 15) break;
                    }
                    if (got < n) Rest(good, open, sc, n - got);
                    // only what is new
                    for (int i = 0; i < all; i++) home[i] = good[i] & ~home[i]; if (first) home[at0] |= bit; return true;
                }
            }
            void Only(ulong* home, ulong* pass, bool first, int at0, ulong bit) { new Span<ulong>(home, W * side).Clear(); if (first) home[at0] = bit; }
            static int Count(ulong* a, ulong* without, int n) { int c = 0; for (int i = 0; i < n; i++) c += BitOperations.PopCount(a[i] & ~without[i]); return c; }

            // squared scores of all tiles that can still be polluted; the others get 0
            float Scores(float* sc, float* wt, ulong* open, ulong* dirt)
            {
                float most = 0f; int half = side / 2; var top = Vector256<float>.Zero; var lane = Vector256.Create(1, 2, 4, 8, 16, 32, 64, 128);
                fixed (float* table = near) for (int r = 0; r < side; r++)
                {
                    float* o = sc + r * side, far = table + Math.Abs(r - half) * Across + Near;
                    for (int k = 0; k < W; k++)
                    {
                        ulong v = open[k * side + r]; float* q = o + (k << 6); if (v == 0) { new Span<float>(q, 64).Clear(); continue; }
                        // how many of the eight around are polluted, for 64 tiles at once: adding bits by hand
                        ulong a0 = 0, a1 = 0, a2 = 0, a3 = 0; ulong mid = Row(dirt, k, r), up = Row(dirt, k, r + 1), dn = Row(dirt, k, r - 1);
                        if ((mid | up | dn) != 0 || k > 0 || k + 1 < W) { Add(ref a0, ref a1, ref a2, ref a3, Side(dirt, k, r, -1)); Add(ref a0, ref a1, ref a2, ref a3, Side(dirt, k, r, 1)); Add(ref a0, ref a1, ref a2, ref a3, up); Add(ref a0, ref a1, ref a2, ref a3, Side(dirt, k, r + 1, -1)); Add(ref a0, ref a1, ref a2, ref a3, Side(dirt, k, r + 1, 1)); Add(ref a0, ref a1, ref a2, ref a3, dn); Add(ref a0, ref a1, ref a2, ref a3, Side(dirt, k, r - 1, -1)); Add(ref a0, ref a1, ref a2, ref a3, Side(dirt, k, r - 1, 1)); }
                        long i = 16 + (long)(z0 + r) * g.w + x0 + (k << 6); int dx = (k << 6) - half; ulong some = a0 | a1 | a2 | a3;
                        for (int e = 0; e < 64; e += 8)
                        {
                            int m = (int)(v >> e & 255); if (m == 0) { Vector256<float>.Zero.Store(q + e); continue; } var on = Vector256.Equals(Vector256.Create(m) & lane, lane).AsSingle(); var s = Vector256.Load(wt + i + e) * Vector256.Load(far + dx + e);
                            if ((some >> e & 255) != 0) { var p = P(a0, e, 1f / 32f) + P(a1, e, 2f / 32f) + P(a2, e, 4f / 32f) + P(a3, e, 8f / 32f) + Vector256.Create(1f); s *= p * p; } s &= on; s.Store(q + e); top = Vector256.Max(top, s);
                        }
                    }
                }
                for (int i = 0; i < 8; i++) most = Math.Max(most, top.GetElement(i)); return most;
                Vector256<float> P(ulong a, int e, float worth) => Vector256.Equals(Vector256.Create((int)(a >> e & 255)) & lane, lane).AsSingle() & Vector256.Create(worth);
            }
            ulong Row(ulong* d, int k, int r) => (uint)r < (uint)side ? d[k * side + r] : 0;
            ulong Side(ulong* d, int k, int r, int to) { if ((uint)r >= (uint)side) return 0; ulong v = d[k * side + r]; return to < 0 ? v << 1 | (k > 0 ? d[(k - 1) * side + r] >> 63 : 0) : v >> 1 | (k + 1 < W ? d[(k + 1) * side + r] << 63 : 0); }
            [MethodImpl(MethodImplOptions.AggressiveInlining)] static void Add(ref ulong a0, ref ulong a1, ref ulong a2, ref ulong a3, ulong v) { ulong c = a0 & v; a0 ^= v; v = c; c = a1 & v; a1 ^= v; v = c; c = a2 & v; a2 ^= v; a3 |= c; }

            // the tiles with at least this score, and what is polluted already and hangs together with the start
            void Reach(ulong* pass, float* sc, ulong* open, ulong* home, float limit)
            {
                var t = Vector256.Create(limit); for (int k = 0; k < W; k++) for (int r = 0; r < side; r++) { int i = k * side + r; ulong v = open[i], m = 0; if (v != 0) { float* q = sc + r * side + (k << 6); for (int e = 0; e < 64; e += 8) m |= (ulong)Vector256.GreaterThanOrEqual(Vector256.Load(q + e), t).ExtractMostSignificantBits() << e; } pass[i] = m & v | home[i]; }
            }
            // spreads to the four sides within `pass` until nothing changes, four rows at once, down and up again
            static void Spread(ulong* c, ulong* pass, int W, int side)
            {
                for (bool more = true; more;)
                {
                    more = false;
                    for (int k = 0; k < W; k++)
                    {
                        ulong* a = c + k * side, p = pass + k * side; var changed = Vector256<ulong>.Zero;
                        for (int turn = 0; turn < 2; turn++) for (int j = 0; j < side; j += 4)
                        {
                            int r = turn == 0 ? j : side - 4 - j; var may = Vector256.Load(p + r); if (may == Vector256<ulong>.Zero) continue; var v = Vector256.Load(a + r); if (v == may) continue;
                            var up = r > 0 ? Vector256.Load(a + r - 1) : Vector256.Create(0UL, a[0], a[1], a[2]); var dn = r + 4 < side ? Vector256.Load(a + r + 1) : Vector256.Create(a[r + 1], a[r + 2], a[r + 3], 0UL); var n = v | up | dn; if (k > 0) n |= Vector256.Load(a - side + r) >>> 63; if (k + 1 < W) n |= Vector256.Load(a + side + r) << 63; n &= may;
                            n |= (n << 1 | n >>> 1) & may; n |= (n << 1 | n >>> 1) & may; n |= (n << 1 | n >>> 1) & may; changed |= n ^ v; n.Store(a + r);
                        }
                        if (changed != Vector256<ulong>.Zero) more = true;
                    }
                }
            }
            // the last ones, one by one
            void Rest(ulong* c, ulong* open, float* sc, int n)
            {
                wait.Clear(); ulong* put = stackalloc ulong[1]; for (int k = 0; k < W; k++) for (int r = 0; r < side; r++) { int i = k * side + r; ulong v = open[i] & ~c[i]; if (v == 0) continue; v &= Row(c, k, r - 1) | Row(c, k, r + 1) | Side(c, k, r, -1) | Side(c, k, r, 1); for (; v != 0; v &= v - 1) Put(c, open, sc, (k << 6) + BitOperations.TrailingZeroCount(v), r); }
                while (n > 0) { int d = wait.Best; if (d < 0) return; int j = wait.Take(d), x = j % side, r = j / side; c[(x >> 6) * side + r] |= 1UL << (x & 63); n--; if (x > 0) Put(c, open, sc, x - 1, r); if (x + 1 < side) Put(c, open, sc, x + 1, r); if (r > 0) Put(c, open, sc, x, r - 1); if (r + 1 < side) Put(c, open, sc, x, r + 1); }
            }
            // (each only once: a tile that waits is taken off the open ones)
            void Put(ulong* c, ulong* open, float* sc, int x, int r) { int i = (x >> 6) * side + r; ulong b = 1UL << (x & 63); if ((open[i] & b) == 0 || (c[i] & b) != 0) return; open[i] &= ~b; wait.Put(sc[r * side + x], r * side + x); }
            // the new tiles become part of the pollution they touch: a run of tiles in a row at once
            public void Join(Ground g)
            {
                var up = g.up; var d = g.dirt; int w = g.w; int Find(int i) { while (up[i] != i) i = up[i] = up[up[i]]; return i; } void Both(int a, int b) { a = Find(a); b = Find(b); if (a != b) up[Math.Max(a, b)] = Math.Min(a, b); }
                for (int q = 0; q < hits; q++) for (ulong v = have[hit[q]]; v != 0;) { int k = hit[q] / side, r = hit[q] % side, s = BitOperations.TrailingZeroCount(v), n = BitOperations.TrailingZeroCount(~(v >> s)), at = (z0 + r) * w + x0 + (k << 6) + s; v = s + n >= 64 ? 0 : v & ~0UL << s + n; for (int i = at; i < at + n; i++) up[i] = at; }
                for (int q = 0; q < hits; q++) for (ulong v = have[hit[q]]; v != 0;)
                {
                    int k = hit[q] / side, r = hit[q] % side, s = BitOperations.TrailingZeroCount(v), n = BitOperations.TrailingZeroCount(~(v >> s)), x = x0 + (k << 6) + s, z = z0 + r, at = z * w + x; v = s + n >= 64 ? 0 : v & ~0UL << s + n; if (x > 0 && d.Has(x - 1, z)) Both(at, at - 1); if (x + n < w && d.Has(x + n, z)) Both(at, at + n);
                    for (int to = -1; to <= 1; to += 2) { if ((uint)(z + to) >= (uint)g.h) continue; bool was = false; for (int i = 0; i < n; i++) { bool now = d.Has(x + i, z + to); if (now && !was) Both(at, at + i + to * w); was = now; } }
                }
            }
            public void Write(TileMap to) { for (int i = 0; i < hits; i++) { ulong v = have[hit[i]]; int x = x0 + (hit[i] / side << 6), z = z0 + hit[i] % side, q = x >> 6, s = x & 63; if ((uint)q < (uint)to.row) { to.b[z * to.row + q] |= v << s; g.free[(z >> 6) * to.row + q] -= BitOperations.PopCount(v << s); } if (s > 0 && (uint)(q + 1) < (uint)to.row) { to.b[z * to.row + q + 1] |= v >> 64 - s; g.free[(z >> 6) * to.row + q + 1] -= BitOperations.PopCount(v >> 64 - s); } } }
        }

        internal static long Run(Ground g, List<int> roots, int left, int size, int start, int most)
        {
            if (start > 0) { g.up = new int[g.w * g.h]; for (int i = g.dirt.Next(-1); i >= 0; i = g.dirt.Next(i)) g.up[i] = i; for (int i = g.dirt.Next(-1); i >= 0; i = g.dirt.Next(i)) { int x = i % g.w, z = i / g.w; int Find(int a) { while (g.up[a] != a) a = g.up[a] = g.up[g.up[a]]; return a; } if (x > 0 && g.dirt.Has(x - 1, z)) g.up[Find(i)] = Find(i - 1); if (z > 0 && g.dirt.Has(x, z - 1)) g.up[Find(i)] = Find(i - g.w); } } else g.up = new int[g.w * g.h];
            g.free = new int[g.row * ((g.h + 63 >> 6) + 1)]; for (int z = 0; z < g.h; z++) for (int k = 0; k < g.row; k++) g.free[(z >> 6) * g.row + k] += BitOperations.PopCount(g.ever.b[z * g.row + k] & ~g.dirt.b[z * g.row + k]);
            // how many at once: so that seldom two of them come near one another. Those of a group that wanted a tile somebody else got are all worked out again at the same time, then put on the map in their order again, until none is left.
            // (Until 26 December they were worked out again one after the other: 19,563 of 47,012 on a polluted desert of 7000 x 7000, 270 of 340 seconds with one core busy.) When many come into each other's way the next groups are smaller, and larger again later: only the map decides, not the number of cores.
            long total = start; int cores = Cores > 0 ? Cores : Environment.ProcessorCount, most1 = Math.Clamp((int)((long)g.w * g.h / (2L * 150 * 150)), 1, 64), group = most1; var team = new Patch[most1]; for (int i = 0; i < most1; i++) team[i] = new Patch(); var many = new int[most1]; var open = new int[most1];
            for (int k = 0; k < roots.Count && total < most; )
            {
                int here = Math.Min(group, roots.Count - k), k0 = k, n = here, runs = 0; for (int i = 0; i < here; i++) { many[i] = Math.Min(size, left); left -= many[i]; open[i] = i; } k += here;
                while (n > 0 && total < most)
                {
                    if (n > 1 && cores > 1) { int all = n; WorkScheduler.For(all, 1, (a, b) => { for (int i = a; i < b; i++) team[open[i]].Work(g, roots[k0 + open[i]], many[open[i]]); }); } else for (int i = 0; i < n; i++) team[open[i]].Work(g, roots[k0 + open[i]], many[open[i]]);
                    int wait = 0; for (int i = 0; i < n && total < most; i++) { var p = team[open[i]]; if (i > 0 && p.Taken()) { open[wait++] = open[i]; again++; continue; } p.Write(g.dirt); p.Join(g); total += p.count; done++; } n = wait; runs++;
                }
                rounds += runs; if (runs > 4) group = Math.Max(1, group / 2); else if (runs <= 2) group = Math.Min(most1, group * 2);
            }
            return total - start;
        }
        // everything PollutionGrid.SetPolluted does for a tile while a map is made, for all of them at once
        internal static void Tell(Map m, PollutionGrid p, TileMap now, TileMap before, bool tileByTile)
        {
            var sw = Stopwatch.StartNew(); if (tileByTile) { for (int i = now.Next(-1); i >= 0; i = now.Next(i)) { int x = i % now.w, z = i / now.w; if (!before.Has(x, z)) p.SetPolluted(new IntVec3(x, 0, z), true, false); } msTell += sw.Elapsed.TotalMilliseconds; return; }
            var grid = p.grid; int n = 0, low = int.MaxValue; var water = m.waterBodyTracker; for (int z = 0; z < now.h; z++) for (int k = 0; k < now.row; k++) { ulong v = now.b[z * now.row + k] & ~before.b[z * now.row + k]; for (; v != 0; v &= v - 1) { int x = (k << 6) + BitOperations.TrailingZeroCount(v), i = z * now.w + x; grid.arr[i] = true; n++; if (i < low) low = i; water?.Notify_PollutionChanged(new IntVec3(x, 0, z), true); } }
            if (n > 0) { if (grid.trueCountInt == 0 || low < grid.minPossibleTrueIndexCached) grid.minPossibleTrueIndexCached = low; grid.trueCountInt += n; p.dirty = true; p.Drawer.SetDirty(); m.fertilityGrid.Drawer.SetDirty(); } msTell += sw.Elapsed.TotalMilliseconds;
        }
    }
}
