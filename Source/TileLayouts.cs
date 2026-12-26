using System; using System.Diagnostics; using System.IO; using System.Numerics; using System.Runtime.CompilerServices; using System.Runtime.InteropServices; using System.Collections.Generic; using System.Text;
namespace GoneToPlaid.Benchmark
{
    // Three ways to lay the tiles of a map out in memory, timed on this computer: rows with null tiles, blocks of 8 x 8 tiles in Morton
    // order, and blocks of 16 x 16 tiles with plain rows inside. The map is the one being played; for the larger sizes it is repeated.
    public static unsafe class TileLayouts
    {
    static byte* Mem(long n, byte v) { var p = (byte*)NativeMemory.AlignedAlloc((nuint)n, 4096); mine.Add((IntPtr)p); new Span<byte>(p, (int)n).Fill(v); return p; }
    static int W, H, R, First; static byte* row;                                     // rows with null tiles; bit 0 = can be walked on, 128 = null
    static byte* mor; static int XM, ZM, LB, BW; static byte* any; static int* D; static int BR;   // 8 x 8 Morton blocks: by bit arithmetic (rows of blocks a power of 2) and by a table of steps (any size)
    static int Spread(int v) => (v & 1) | (v & 2) << 1 | (v & 4) << 2; static int B, S, IN, ZL; static int In(int x, int z) => B == 8 ? Spread(x & 7) | Spread(z & 7) << 1 : (x & 15) | (z & 15) << 4;
    static int A(int x, int z) => First + z * R + x; static int M(int x, int z) => In(x, z) | (x >> S) << 2 * S | (z >> S) << LB; static int T(int x, int z) => In(x, z) | ((z >> S) * BR + (x >> S)) << 2 * S;
    [MethodImpl(MethodImplOptions.NoInlining)] static int NA(int i) { byte* p = row + i; int r = R; return (p[-r - 1] & 1) + (p[-r] & 1) + (p[-r + 1] & 1) + (p[-1] & 1) + (p[1] & 1) + (p[r - 1] & 1) + (p[r] & 1) + (p[r + 1] & 1); }
    [MethodImpl(MethodImplOptions.NoInlining)] static int NM(int i) { int X = XM, Z = ZM, x = i & X, z = i & Z, l = x - 1 & X, r = (x | Z) + 1 & X, d = z - ZL & Z, u = (z | X) + 1 & Z; byte* p = mor; return (p[l | d] & 1) + (p[x | d] & 1) + (p[r | d] & 1) + (p[l | z] & 1) + (p[r | z] & 1) + (p[l | u] & 1) + (p[x | u] & 1) + (p[r | u] & 1); }
    [MethodImpl(MethodImplOptions.NoInlining)] static int NT(int i) { int* s = D + ((i & IN) << 3); byte* p = any + i; return (p[s[0]] & 1) + (p[s[1]] & 1) + (p[s[2]] & 1) + (p[s[3]] & 1) + (p[s[4]] & 1) + (p[s[5]] & 1) + (p[s[6]] & 1) + (p[s[7]] & 1); }
    // a square of 21 x 21 tiles around a tile (10 to each side), wholly on the map
    [MethodImpl(MethodImplOptions.NoInlining)] static int AA(int i) { byte* p = row + i - 10 * R - 10; int n = 0; for (int z = 0; z < 21; z++, p += R) for (int x = 0; x < 21; x++) n += p[x] & 1; return n; }
    [MethodImpl(MethodImplOptions.NoInlining)] static int AM(int cx, int cz) { int X = XM, Z = ZM, x0 = M(cx - 10, 0) & X, z = M(0, cz - 10) & Z, n = 0; byte* p = mor; for (int a = 0; a < 21; a++) { int x = x0; for (int b = 0; b < 21; b++) { n += p[x | z] & 1; x = (x | Z) + 1 & X; } z = (z | X) + 1 & Z; } return n; }
    static int[] q; static byte* seen;
    static int FloodA(int s, int max) { int e = 0, h = 0, r = R; byte* p = row, v = seen; fixed (int* u = q) { u[e++] = s; v[s] = 1; while (h < e && e < max) { int i = u[h++], j; j = i + r; if ((p[j] & 1) != 0 && v[j] == 0) { v[j] = 1; u[e++] = j; } j = i + 1; if ((p[j] & 1) != 0 && v[j] == 0) { v[j] = 1; u[e++] = j; } j = i - r; if ((p[j] & 1) != 0 && v[j] == 0) { v[j] = 1; u[e++] = j; } j = i - 1; if ((p[j] & 1) != 0 && v[j] == 0) { v[j] = 1; u[e++] = j; } } if (max < 1 << 29) for (int k = 0; k < e; k++) v[u[k]] = 0; } return e; }
    static int FloodM(int s, int max) { int e = 0, h = 0, X = XM, Z = ZM; byte* p = mor, v = seen; fixed (int* u = q) { u[e++] = s; v[s] = 1; while (h < e && e < max) { int i = u[h++], j, x = i & X, z = i & Z; j = x | (z | X) + 1 & Z; if ((p[j] & 1) != 0 && v[j] == 0) { v[j] = 1; u[e++] = j; } j = z | (x | Z) + 1 & X; if ((p[j] & 1) != 0 && v[j] == 0) { v[j] = 1; u[e++] = j; } j = x | z - ZL & Z; if ((p[j] & 1) != 0 && v[j] == 0) { v[j] = 1; u[e++] = j; } j = z | x - 1 & X; if ((p[j] & 1) != 0 && v[j] == 0) { v[j] = 1; u[e++] = j; } } if (max < 1 << 29) for (int k = 0; k < e; k++) v[u[k]] = 0; } return e; }
    static int FloodT(int s, int max) { int e = 0, h = 0; byte* p = any, v = seen; int* D0 = D; fixed (int* u = q) { u[e++] = s; v[s] = 1; while (h < e && e < max) { int i = u[h++], j; int* t = D0 + ((i & IN) << 3); j = i + t[6]; if ((p[j] & 1) != 0 && v[j] == 0) { v[j] = 1; u[e++] = j; } j = i + t[4]; if ((p[j] & 1) != 0 && v[j] == 0) { v[j] = 1; u[e++] = j; } j = i + t[1]; if ((p[j] & 1) != 0 && v[j] == 0) { v[j] = 1; u[e++] = j; } j = i + t[3]; if ((p[j] & 1) != 0 && v[j] == 0) { v[j] = 1; u[e++] = j; } } if (max < 1 << 29) for (int k = 0; k < e; k++) v[u[k]] = 0; } return e; }
    static double Best(Func<long> f, int rounds, out long v) { double b = 1e18; v = 0; for (int i = 0; i < rounds; i++) { long t = Stopwatch.GetTimestamp(); v = f(); b = Math.Min(b, (Stopwatch.GetTimestamp() - t) * 1e9 / Stopwatch.Frequency); } return b; }
    static readonly List<IntPtr> mine = new List<IntPtr>(); static void Free() { foreach (var p in mine) NativeMemory.AlignedFree((void*)p); mine.Clear(); }
    public static string Run(byte[] open, int ow, int oh)
    {
        var sb = new StringBuilder("      THREE LAYOUTS OF THE MAP ON THIS COMPUTER (best of many rounds; bits: steps worked out, table: steps looked up)\n"); try {
        foreach (var (w, h) in new[] { (ow, oh), (2000, 2000), (4000, 4000) }) foreach (int bs in new[] { 8, 16 })
        {
            Free();
            B = bs; S = bs == 8 ? 3 : 4; IN = B * B - 1; ZL = bs == 8 ? 2 : 16;
            W = w; H = h; R = W + 1; First = R + 1; long na = (long)R * (H + 2) + 1; row = Mem(na, 128);
            int lg = BitOperations.Log2((uint)((W + 2 + B - 1 >> S) - 1)) + 1; LB = 2 * S + lg; XM = In(B - 1, 0) | (1 << lg) - 1 << 2 * S; int bz = H + 2 + B - 1 >> S, lz = BitOperations.Log2((uint)(bz - 1)) + 1; ZM = In(0, B - 1) | (1 << lz) - 1 << LB; long nm = (long)bz << LB; mor = Mem(nm, 128); BR = W + 2 + B - 1 >> S; long nt = (long)BR * bz << 2 * S; any = Mem(nt, 128);
            D = (int*)Mem(256 * 8 * 4, 0); int[] dx = { -1, 0, 1, -1, 1, -1, 0, 1 }, dz = { -1, -1, -1, 0, 0, 1, 1, 1 }; for (int z = 0; z < B; z++) for (int x = 0; x < B; x++) for (int k = 0; k < 8; k++) { int a = x + dx[k], b = z + dz[k]; D[In(x, z) * 8 + k] = In(a & B - 1, b & B - 1) - In(x, z) + ((a >> S) + (b >> S) * BR << 2 * S); }
            for (int z = 0; z < H; z++) for (int x = 0; x < W; x++) { byte v = open[z % oh * ow + x % ow]; row[A(x, z)] = v; mor[M(x + 1, z + 1)] = v; any[T(x + 1, z + 1)] = v; }
            q = new int[(long)W * H + 8]; seen = Mem(Math.Max(na, Math.Max(nm, nt)), 0); long ns = Math.Max(na, Math.Max(nm, nt));
            int Q = 200000; int[] cx = new int[Q], cz = new int[Q], ia = new int[Q], im = new int[Q], it = new int[Q]; var r = new Random(8); for (int i = 0; i < Q; i++) { cx[i] = 10 + r.Next(W - 20); cz[i] = 10 + r.Next(H - 20); ia[i] = A(cx[i], cz[i]); im[i] = M(cx[i] + 1, cz[i] + 1); it[i] = T(cx[i] + 1, cz[i] + 1); }
            // a pawn's way: 200 walkers, each goes one tile on in turn
            int K = 200; var wx = new int[Q]; var wz = new int[Q]; { var px = new int[K]; var pz = new int[K]; for (int k = 0; k < K; k++) { px[k] = 20 + r.Next(W - 40); pz[k] = 20 + r.Next(H - 40); } for (int i = 0; i < Q; i++) { int k = i % K; px[k] = Math.Clamp(px[k] + r.Next(3) - 1, 1, W - 2); pz[k] = Math.Clamp(pz[k] + r.Next(3) - 1, 1, H - 2); wx[i] = px[k]; wz[i] = pz[k]; } } var ja = new int[Q]; var jm = new int[Q]; var jt = new int[Q]; for (int i = 0; i < Q; i++) { ja[i] = A(wx[i], wz[i]); jm[i] = M(wx[i] + 1, wz[i] + 1); jt[i] = T(wx[i] + 1, wz[i] + 1); }
            int F = 300; var sa = new int[F]; var sm = new int[F]; var st = new int[F]; for (int i = 0; i < F;) { int x = r.Next(W), z = r.Next(H); if (row[A(x, z)] != 1) continue; sa[i] = A(x, z); sm[i] = M(x + 1, z + 1); st[i++] = T(x + 1, z + 1); }
            int fx = 0, fz = 0; while (row[A(fx, fz)] != 1) fx++;
            Func<long>[][] work = {
                new Func<long>[] { () => { long s = 0; for (int i = 0; i < Q; i++) s += NA(ia[i]); return s; }, () => { long s = 0; for (int i = 0; i < Q; i++) s += NM(im[i]); return s; }, () => { long s = 0; for (int i = 0; i < Q; i++) s += NT(it[i]); return s; } },
                new Func<long>[] { () => { long s = 0; for (int i = 0; i < Q; i++) s += NA(ja[i]); return s; }, () => { long s = 0; for (int i = 0; i < Q; i++) s += NM(jm[i]); return s; }, () => { long s = 0; for (int i = 0; i < Q; i++) s += NT(jt[i]); return s; } },
                new Func<long>[] { () => { long s = 0; for (int i = 0; i < Q / 20; i++) s += AA(ia[i]); return s; }, () => { long s = 0; for (int i = 0; i < Q / 20; i++) s += AM(cx[i] + 1, cz[i] + 1); return s; }, null },
                new Func<long>[] { () => { long s = 0; foreach (int i in sa) s += FloodA(i, 500); return s; }, () => { long s = 0; foreach (int i in sm) s += FloodM(i, 500); return s; }, () => { long s = 0; foreach (int i in st) s += FloodT(i, 500); return s; } },
                new Func<long>[] { () => { new Span<byte>(seen, (int)na).Clear(); return FloodA(A(fx, fz), 1 << 30); }, () => { new Span<byte>(seen, (int)nm).Clear(); return FloodM(M(fx + 1, fz + 1), 1 << 30); }, () => { new Span<byte>(seen, (int)nt).Clear(); return FloodT(T(fx + 1, fz + 1), 1 << 30); } } };
            string[] what = { "8 around a random tile, ns", "8 around, 200 pawns walking, ns", "21 x 21 tiles around a tile, ns", "look for 500 tiles outwards, us", "walk over the whole map, ms" }; double[] per = { Q, Q, Q / 20, F * 1e3, 1e6 };
            for (int g = 0; g < 2; g++) { foreach (var a in work) foreach (var f in a) if (f != null) for (int k = 0; k < 4; k++) f(); System.Threading.Thread.Sleep(300); }
            new Span<byte>(seen, (int)ns).Clear(); sb.AppendLine($"        map {W} x {H}, blocks {B} x {B} {(B == 8 ? "Morton" : "plain rows inside")}: MB rows {na / 1e6:0.00}, blocks by bits {nm / 1e6:0.00}, blocks by step table {nt / 1e6:0.00}");
            for (int j = 0; j < work.Length; j++) { var o = new string[3]; var v = new long[3]; for (int k = 0; k < 3; k++) { new Span<byte>(seen, (int)ns).Clear(); o[k] = work[j][k] == null ? "      -" : $"{Best(work[j][k], j == 4 ? 6 : 14, out v[k]) / per[j],7:0.00}"; } bool same = v[0] == v[1] && (work[j][2] == null || v[0] == v[2]); sb.AppendLine($"          {what[j],-36} rows {o[0]} | blocks, bits {o[1]} | blocks, table {o[2]}  {(same || j == 3 ? "" : "ANSWERS DIFFER ")}"); }
        }
        } catch (Exception e) { sb.AppendLine("        failed: " + e.Message); } finally { Free(); q = null; row = mor = any = seen = null; D = null; }
        return sb.ToString();
    }
    }
}
