using System; using System.Collections.Generic; using System.Runtime.CompilerServices; using System.Runtime.Intrinsics; using System.Runtime.Intrinsics.X86; using Verse.Noise;

namespace GoneToPlaid
{
    // The noise that hills, soil, rock, beaches, plants and pollution are made of, a whole row of tiles at a time instead of tile by tile.
    // In a row only x changes. The noise lies on a grid of its own (one of its squares is many tiles wide), and its random directions are drawn from a table for every corner around every tile, eight times for each tile and each of
    // the six layers. Here they are drawn once for each corner of the noise's own grid that the row touches, and then four tiles are worked out at once. Every number is worked out in the same order as in the game, so all of them are
    // exactly the same (compared: NOISETEST). What isn't known here is asked of the game, tile by tile.
    public static unsafe class NoiseWide
    {
        public static long rows, tiles, slow; public static string Report() => rows == 0 ? "" : $"noise by rows: {rows:N0} rows, {tiles:N0} tiles, {slow:N0} layers of them asked tile by tile"; public static void Zero() => rows = tiles = slow = 0; public static bool On => Templates.On && Avx2.IsSupported;
        [ThreadStatic] static Stack<double[]> free; static double[] Take(int n) { free ??= new Stack<double[]>(); if (free.Count > 0) { var a = free.Pop(); if (a.Length >= n) return a; } return new double[n + 8]; } static void Give(double[] a) { if (free.Count < 24) free.Push(a); }
        // module.GetValue(from, 0, z) ... (from + n - 1, 0, z)
        public static void Row(ModuleBase m, int from, double z, int n, float* o) { var a = Take(n); try { Row(m, from, z, n, a); int i = 0; fixed (double* p = a) { for (; i + 4 <= n; i += 4) Avx.ConvertToVector128Single(Avx.LoadVector256(p + i)).Store(o + i); for (; i < n; i++) o[i] = (float)p[i]; } } finally { Give(a); } }
        public static void Row(ModuleBase m, int from, double z, int n, double[] o) { var x = Take(n); try { for (int i = 0; i < n; i++) x[i] = from + i; Of(m, x, 0.0, z, n, o); System.Threading.Interlocked.Increment(ref rows); System.Threading.Interlocked.Add(ref tiles, n); } finally { Give(x); } }

        // x: rising or falling evenly
        static void Of(ModuleBase m, double[] x, double y, double z, int n, double[] o)
        {
            var t = m.GetType(); var c = m.modules;
            if (t == typeof(Perlin)) { if (Layers((Perlin)m, x, y, z, n, o)) return; }
            else if (t == typeof(ScaleBias)) { var s = (ScaleBias)m; Of(c[0], x, y, z, n, o); double a = s.scale, b = s.bias; for (int i = 0; i < n; i++) o[i] = o[i] * a + b; return; }
            else if (t == typeof(Multiply)) { Two(c, x, y, z, n, o, 0); return; } else if (t == typeof(Add)) { Two(c, x, y, z, n, o, 1); return; } else if (t == typeof(Subtract)) { Two(c, x, y, z, n, o, 2); return; } else if (t == typeof(Max)) { Two(c, x, y, z, n, o, 3); return; } else if (t == typeof(Min)) { Two(c, x, y, z, n, o, 4); return; }
            else if (t == typeof(Const)) { double v = m.GetValue(x[0], y, z); for (int i = 0; i < n; i++) o[i] = v; return; } else if (t == typeof(AxisAsValueX)) { Array.Copy(x, o, n); return; } else if (t == typeof(AxisAsValueZ)) { for (int i = 0; i < n; i++) o[i] = z; return; }
            else if (t == typeof(Invert)) { Of(c[0], x, y, z, n, o); for (int i = 0; i < n; i++) o[i] = -o[i]; return; } else if (t == typeof(OneMinus)) { Of(c[0], x, y, z, n, o); for (int i = 0; i < n; i++) o[i] = 1.0 - o[i]; return; } else if (t == typeof(Abs)) { Of(c[0], x, y, z, n, o); for (int i = 0; i < n; i++) o[i] = Math.Abs(o[i]); return; }
            else if (t == typeof(Scale)) { var s = (Scale)m; var x2 = Take(n); for (int i = 0; i < n; i++) x2[i] = x[i] * s.m_x; Of(c[0], x2, y * s.m_y, z * s.m_z, n, o); Give(x2); return; }
            else if (t == typeof(Translate)) { var s = (Translate)m; var x2 = Take(n); for (int i = 0; i < n; i++) x2[i] = x[i] + s.m_x; Of(c[0], x2, y + s.m_y, z + s.m_z, n, o); Give(x2); return; }
            else if (t == typeof(Blend)) { var b = Take(n); var w = Take(n); Of(c[0], x, y, z, n, o); Of(c[1], x, y, z, n, b); Of(c[2], x, y, z, n, w); for (int i = 0; i < n; i++) { double k = (w[i] + 1.0) / 2.0; o[i] = (1.0 - k) * o[i] + k * b[i]; } Give(b); Give(w); return; }
            System.Threading.Interlocked.Increment(ref slow); for (int i = 0; i < n; i++) o[i] = m.GetValue(x[i], y, z);
        }
        static void Two(ModuleBase[] c, double[] x, double y, double z, int n, double[] o, int how)
        {
            var b = Take(n); Of(c[0], x, y, z, n, o); Of(c[1], x, y, z, n, b); switch (how) { case 0: for (int i = 0; i < n; i++) o[i] *= b[i]; break; case 1: for (int i = 0; i < n; i++) o[i] += b[i]; break; case 2: for (int i = 0; i < n; i++) o[i] -= b[i]; break; case 3: for (int i = 0; i < n; i++) o[i] = Math.Max(o[i], b[i]); break; default: for (int i = 0; i < n; i++) o[i] = Math.Min(o[i], b[i]); break; } Give(b);
        }

        static int Down(double v) => v > 0.0 ? (int)v : (int)v - 1; static double Curve(double t, QualityMode q) => (int)q switch { 0 => t, 1 => t * t * (3.0 - 2.0 * t), _ => Five(t) }; static double Five(double t) { double a = t * t * t, b = a * t, c = b * t; return 6.0 * c - 15.0 * b + 10.0 * a; }
        static bool Layers(Perlin p, double[] x, double y, double z, int n, double[] o)
        {
            double f = p.frequency, lac = p.lacunarity, per = 1.0; int layers = p.octaveCount; var q = p.quality; if ((int)q < 0 || (int)q > 2 || layers < 1 || layers > 30) return false; double top = Math.Max(Math.Max(Math.Abs(x[0]), Math.Abs(x[n - 1])), Math.Max(Math.Abs(y), Math.Abs(z))) * Math.Abs(f); for (int i = 1; i < layers; i++) top = Math.Max(top, top * Math.Abs(lac)); if (!(top < 1e9)) return false;
            // (the smallest layer: a grid finer than the tiles would mean more corners than tiles)
            double wide = Math.Abs(x[n - 1] - x[0]) * Math.Abs(f); for (int i = 1; i < layers; i++) wide = Math.Max(wide, wide * Math.Abs(lac)); if (wide > n * 2.0 + 64) return false; int most = (int)wide + 6; var at = Take(n); var corners = Take(most * 12); y *= f; z *= f; new Span<double>(o, 0, n).Clear();
            double* rest = stackalloc double[8]; fixed (double* px = x, a = at, k = corners, d = o, rnd = Utils._randoms)
            {
                int i = 0; var vf = Vector256.Create(f); for (; i + 4 <= n; i += 4) (Vector256.Load(px + i) * vf).Store(a + i); for (; i < n; i++) a[i] = px[i] * f;
                for (int layer = 0; layer < layers; layer++)
                {
                    uint seed = unchecked(1013u * (uint)(p.seed + layer)); int y0 = Down(y), z0 = Down(z), c0 = Math.Min(Down(a[0]), Down(a[n - 1])), c1 = Math.Max(Down(a[0]), Down(a[n - 1])) + 1, count = c1 - c0 + 1; double ty = Curve(y - y0, q), tz = Curve(z - z0, q); int ys = ty == 1.0 ? 1 : 0;   // (on a flat map y is 0: then the lower four of the eight corners count nothing)
                    for (int yy = ys; yy < 2; yy++) for (int zz = 0; zz < 2; zz++)
                    {
                        double* gx = k + (yy * 2 + zz) * 3 * most, gy = gx + most, gz = gy + most; double dy = y - (y0 + yy), dz = z - (z0 + zz); uint h = unchecked((uint)(31337 * (y0 + yy) + 6971 * (z0 + zz)) + seed);
                        for (int c = 0; c < count; c++) { uint v = unchecked(h + (uint)(1619 * (c0 + c))); v ^= v >> 8; v = (v & 255) << 2; gx[c] = rnd[v]; gy[c] = rnd[v + 1] * dy; gz[c] = rnd[v + 2] * dz; }
                    }
                    var one = Vector256.Create(1.0); var scale = Vector256.Create(2.12); var vper = Vector256.Create(per); var vtz = Vector256.Create(tz); var vtz1 = Vector256.Create(1.0 - tz); var vty = Vector256.Create(ty); var vty1 = Vector256.Create(1.0 - ty); var first = Vector128.Create(c0); var step = Vector256.Create(lac);
                    for (i = 0; i < n; i += 4)
                    {
                        // (the last ones: worked out in a corner of the stack)
                        double* from = a + i, to = d + i; if (i + 4 > n) { for (int r = 0; r < 4; r++) { rest[r] = i + r < n ? a[i + r] : a[n - 1]; rest[r + 4] = i + r < n ? d[i + r] : 0; } from = rest; to = rest + 4; }
                        var v = Vector256.Load(from); var cell = Vector128.Add(Avx.ConvertToVector128Int32WithTruncation(v), Avx.ExtractVector128(Avx2.PermuteVar8x32(Avx.CompareLessThanOrEqual(v, Vector256<double>.Zero).AsInt32(), Vector256.Create(0, 2, 4, 6, 0, 2, 4, 6)), 0)); var dx0 = v - Avx.ConvertToVector256Double(cell); var dx1 = v - Avx.ConvertToVector256Double(cell + Vector128<int>.One); var tx = (int)q == 0 ? dx0 : (int)q == 1 ? dx0 * dx0 * (Vector256.Create(3.0) - Vector256.Create(2.0) * dx0) : Wide5(dx0); var tx1 = one - tx; var idx = cell - first;
                        Vector256<double> At(double* g) => tx1 * (((dx0 * Avx2.GatherVector256(g, idx, 8) + Avx2.GatherVector256(g + most, idx, 8)) + Avx2.GatherVector256(g + 2 * most, idx, 8)) * scale) + tx * (((dx1 * Avx2.GatherVector256(g + 1, idx, 8) + Avx2.GatherVector256(g + most + 1, idx, 8)) + Avx2.GatherVector256(g + 2 * most + 1, idx, 8)) * scale);
                        Vector256<double> low, high; if (ys == 1) { low = At(k + 6 * most); high = At(k + 9 * most); } else { low = vty1 * At(k) + vty * At(k + 6 * most); high = vty1 * At(k + 3 * most) + vty * At(k + 9 * most); }
                        var sum = Vector256.Load(to) + (vtz1 * low + vtz * high) * vper; sum.Store(to); (v * step).Store(from); if (i + 4 > n) for (int r = 0; i + r < n; r++) { a[i + r] = from[r]; d[i + r] = to[r]; }
                    }
                    y *= lac; z *= lac; per *= p.persistence;
                }
                if (p.normalized) for (i = 0; i < n; i++) { double v = d[i] * 0.5 + 0.5; d[i] = v < 0.0 ? 0.0 : v > 1.0 ? 1.0 : v; } if (p.invert) for (i = 0; i < n; i++) d[i] = 1.0 - d[i];
            }
            Give(at); Give(corners); return true;
        }
        static Vector256<double> Wide5(Vector256<double> t) { var a = t * t * t; var b = a * t; var c = b * t; return Vector256.Create(6.0) * c - Vector256.Create(15.0) * b + Vector256.Create(10.0) * a; }
    }
}
