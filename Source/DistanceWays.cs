using System; using System.Diagnostics; using System.Runtime.Intrinsics; using System.Runtime.Intrinsics.X86;

namespace GoneToPlaid.Benchmark
{
    // 1 / distance squared for all tiles of a square around the start (needed for pollution): worked out by dividing eight at a time, read from a table, or from the processor's quick estimate made exact by one more step. In thousandths of a second.
    public static unsafe class DistanceWays
    {
        public static string Time()
        {
            if (!Avx2.IsSupported) return "no eight-at-a-time instructions here"; string s = ""; foreach (int side in new[] { 64, 128, 256 })
            {
                int half = side / 2; var weight = new float[side * side]; var r = new Random(3); for (int i = 0; i < weight.Length; i++) weight[i] = (float)r.NextDouble(); var o = new float[side * side]; var o2 = new float[side * side]; int R = 512; var table = new float[(R + 1) * (2 * R)]; for (int z = 0; z <= R; z++) for (int x = 0; x < 2 * R; x++) { float dx = x - R; table[z * 2 * R + x] = 1f / (dx * dx + (float)z * z); }
                int R2 = half; var small = new float[(R2 + 1) * (2 * R2)]; for (int z = 0; z <= R2; z++) for (int x = 0; x < 2 * R2; x++) { float dx = x - R2; small[z * 2 * R2 + x] = 1f / (dx * dx + (float)z * z); } var sq = new float[side]; for (int i = 0; i < side; i++) sq[i] = (float)(i - half) * (i - half); double[] best = { 1e9, 1e9, 1e9, 1e9, 1e9, 1e9 }; for (int t = 0; t < 400; t++) { best[0] = Math.Min(best[0], Us(() => Divide(weight, o, side))); best[1] = Math.Min(best[1], Us(() => Table(weight, o2, side, table, R))); best[2] = Math.Min(best[2], Us(() => Guess(weight, o2, side))); best[3] = Math.Min(best[3], Us(() => Root(weight, o2, side))); best[4] = Math.Min(best[4], Us(() => Table(weight, o2, side, small, R2))); best[5] = Math.Min(best[5], Us(() => Squares(weight, o2, side, sq))); }
                s += $"{side} x {side}: dividing {best[0]:0.0}, table of 2 MB {best[1]:0.0}, table of {small.Length / 256} KB {best[4]:0.0}, two short tables of squares and dividing {best[5]:0.0}, estimate {best[2]:0.0}, with a square root (not squared) {best[3]:0.0}; ";
            }
            return s;
        }
        static double Us(Action a) { long t = Stopwatch.GetTimestamp(); a(); return (Stopwatch.GetTimestamp() - t) * 1e6 / Stopwatch.Frequency; } static Vector256<float> Steps => Vector256.Create(0f, 1, 2, 3, 4, 5, 6, 7);
        static void Divide(float[] w, float[] o, int side) { int half = side / 2; fixed (float* a = w, b = o) for (int z = 0; z < side; z++) { var zz = Vector256.Create((float)(z - half) * (z - half)); for (int x = 0; x < side; x += 8) { var dx = Vector256.Create((float)(x - half)) + Steps; Avx.Store(b + z * side + x, Avx.Divide(Avx.LoadVector256(a + z * side + x), dx * dx + zz)); } } }
        static void Table(float[] w, float[] o, int side, float[] t, int R) { int half = side / 2; fixed (float* a = w, b = o, c = t) for (int z = 0; z < side; z++) { float* row = c + Math.Abs(z - half) * 2 * R + R - half; for (int x = 0; x < side; x += 8) Avx.Store(b + z * side + x, Avx.Multiply(Avx.LoadVector256(a + z * side + x), Avx.LoadVector256(row + x))); } }
        static void Squares(float[] w, float[] o, int side, float[] q) { fixed (float* a = w, b = o, c = q) for (int z = 0; z < side; z++) { var zz = Vector256.Create(c[z]); for (int x = 0; x < side; x += 8) Avx.Store(b + z * side + x, Avx.Divide(Avx.LoadVector256(a + z * side + x), Avx.LoadVector256(c + x) + zz)); } }
        static void Guess(float[] w, float[] o, int side) { int half = side / 2; var two = Vector256.Create(2f); fixed (float* a = w, b = o) for (int z = 0; z < side; z++) { var zz = Vector256.Create((float)(z - half) * (z - half)); for (int x = 0; x < side; x += 8) { var dx = Vector256.Create((float)(x - half)) + Steps; var d = dx * dx + zz; var g = Avx.Reciprocal(d); g *= two - d * g; Avx.Store(b + z * side + x, Avx.LoadVector256(a + z * side + x) * g); } } }
        static void Root(float[] w, float[] o, int side) { int half = side / 2; fixed (float* a = w, b = o) for (int z = 0; z < side; z++) { var zz = Vector256.Create((float)(z - half) * (z - half)); for (int x = 0; x < side; x += 8) { var dx = Vector256.Create((float)(x - half)) + Steps; Avx.Store(b + z * side + x, Avx.Divide(Avx.LoadVector256(a + z * side + x), Avx.Sqrt(dx * dx + zz))); } } }
    }
}
