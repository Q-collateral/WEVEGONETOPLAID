using System; using System.Collections.Generic; using System.Numerics; using System.Runtime.CompilerServices; using System.Runtime.Intrinsics; using System.Runtime.Intrinsics.X86; using HarmonyLib; using RimWorld; using UnityEngine; using Verse;

namespace GoneToPlaid
{
    // Gas (smoke, tox gas, the stench of the dead). As long as there is any on the map, the game looks at 1 of 64 tiles each tick to let it thin out and at 1 of 32 to let it spread, in random order, wherever the gas is: 47,000 tiles a tick on
    // 1000 x 1000, nearly all of them empty. In a recording after 3.5 million ticks that was 28% of the main thread there, and 1% on 250 x 250.
    // Here one bit says "there may be gas on this tile". The bits don't lie in the order of the map, but in the order in which the tiles have their turn (TileOrder can be asked both ways). So the tiles whose turn it is lie side by side, 64
    // are looked at in one go (and a second, smaller set of bits says which of these groups are empty altogether), and those that have gas come in the same order as in the game, with the same dice.
    public static class GasFast
    {
        public static long ticks, words, tiles, gone, missed, came; public static string Report() => ticks == 0 ? "" : $"gas: {ticks:N0} ticks with gas somewhere, {tiles / (double)ticks:0.0} tiles with gas had their turn in each ({words / (double)ticks:0} looks at 64 tiles), gas came to an empty tile {came:N0} times, {gone:N0} tiles found empty again, {missed:N0} not noticed at once"; public static void Zero() => ticks = words = tiles = gone = missed = came = 0;
        sealed class Marks { public ulong[] b, some; public TileOrder.Order order; public int w, area, look; }
        static readonly ConditionalWeakTable<GasGrid, Marks> of = new ConditionalWeakTable<GasGrid, Marks>(); static GasGrid lastFor; static Marks last; internal static void Forget() { lastFor = null; last = null; }
        static Marks Of(GasGrid g, bool make)
        {
            if (ReferenceEquals(g, lastFor)) return last; if (!of.TryGetValue(g, out var m)) { if (!make) return null; var map = g.map; m = new Marks { order = TileOrder.Of(map.cellsInRandomOrder), w = map.Size.x, area = map.Area }; m.b = new ulong[(m.area >> 6) + 1]; m.some = new ulong[(m.b.Length >> 6) + 1]; var d = g.gasDensity; for (int i = 0; i < d.Length; i++) if (d[i] != 0) Add(m, i); of.Add(g, m); } lastFor = g; last = m; return m;
        }
        static void Add(Marks m, int i) { int p = m.order.Number(i % m.w, i / m.w); m.b[p >> 6] |= 1UL << (p & 63); m.some[p >> 12] |= 1UL << (p >> 6 & 63); }
        // the marks in the order of the turns, for others who go through the tiles in the same order
        internal static ulong[] InTurns(GasGrid g, TileOrder.Order o) { if (!Usable(g)) return null; var m = Of(g, true); return m != null && ReferenceEquals(m.order, o) ? m.b : null; }
        static bool Usable(GasGrid g) => Templates.On && TileOrder.On && TileOrder.Fits(g.map) && g.gasDensity.Length == g.map.Area;

        // Only when gas comes to a tile that had none: a tile with gas has its bit already, and most writing only changes how much there is.
        static void Came(GasGrid g, int i) { if (g.gasDensity[i] == 0) return; var m = Of(g, false); if (m != null) { Add(m, i); came++; } }
        [HarmonyPatch(typeof(GasGrid), nameof(GasGrid.SetDirect), typeof(int), typeof(uint))] static class Patch_Set1 { static void Prefix(GasGrid __instance, int __0, out bool __state) => __state = __instance.gasDensity[__0] == 0; static void Postfix(GasGrid __instance, int __0, bool __state) { if (__state) Came(__instance, __0); } }
        [HarmonyPatch(typeof(GasGrid), nameof(GasGrid.SetDirect), typeof(int), typeof(byte), typeof(byte), typeof(byte), typeof(byte))] static class Patch_Set2 { static void Prefix(GasGrid __instance, int __0, out bool __state) => __state = __instance.gasDensity[__0] == 0; static void Postfix(GasGrid __instance, int __0, bool __state) { if (__state) Came(__instance, __0); } }

        [HarmonyPatch(typeof(GasGrid), nameof(GasGrid.Tick))]
        static class Patch_Tick
        {
            [HarmonyPriority(Priority.First)] static bool Prefix(GasGrid __instance) { TileOrder.LetGo(__instance.map); if (!Usable(__instance)) { if (of.Remove(__instance)) Forget(); return true; } if (__instance.cellsInRandomOrder != null) __instance.cellsInRandomOrder = null; if (__instance.anyGasEverAdded) Run(__instance, Of(__instance, true)); return false; }
        }
        static void Run(GasGrid g, Marks m)
        {
            ticks++; Look(g, m); g.cycleIndexDissipation = Turn(g, m, g.cycleIndexDissipation, Mathf.CeilToInt(m.area * 0.015625f), false); g.cycleIndexDiffusion = Turn(g, m, g.cycleIndexDiffusion, Mathf.CeilToInt(m.area * 0.03125f), true);
            if (g.map.IsHashIntervalTick(600)) g.anyGasEverAdded = Any(g, m);
        }
        // the tiles number `from` to `from + count - 1`; after the last one of the map it goes on with the first. Gives back the number the game would have written down.
        static int Turn(GasGrid g, Marks m, int from, int count, bool spread) { if (count <= 0) return from; while (count > 0) { if (from >= m.area) from = 0; int n = Math.Min(count, m.area - from); Part(g, m, from, from + n, spread); from += n; count -= n; } return from; }
        // 0: the game's own code for each tile. 1: its four gases at once (Thin, Spread), a quarter faster. (Asking for the next tile from memory ahead made no difference, even with 257,000 tiles of gas on 7000 x 7000.)
        internal static int How = 1; static bool looked, others; static bool Others() { if (!looked) { looked = true; foreach (var n in new[] { "TryDissipateGases", "TryDiffuseGases", "TryDiffuseIndividualGas", "SetDirect" }) foreach (var x in AccessTools.GetDeclaredMethods(typeof(GasGrid))) if (x.Name == n) others |= Optimizations.OthersPatch(x); } return others; }
        static unsafe void Wide(GasGrid g, Marks m, int from, int to, bool spread)
        {
            var b = m.b; var d = g.gasDensity; words += (to - 1 >> 6) - (from >> 6) + 1; uint keep = (ModsConfig.BiotechActive ? ~0u : 0xFFFF00FFu) & (ModsConfig.AnomalyActive ? ~0u : 0x00FFFFFFu); int w = m.w; for (int p = from; p < to;)
            {
                ulong v = b[p >> 6] >> (p & 63); if (v == 0) { p = Next(m, p >> 6, to); continue; } p += BitOperations.TrailingZeroCount(v); if (p >= to) return; int t = m.order.One(p), x = t & 0xffff, z = t >>> 16, i = z * w + x;
                uint now = d[i]; if (now == 0) { b[p >> 6] &= ~(1UL << (p & 63)); gone++; } else { tiles++; if (spread) Spread(g, m, new IntVec3(x, 0, z), i, now, keep); else if (Thin(g, new IntVec3(x, 0, z), i, now, keep) == 0) b[p >> 6] &= ~(1UL << (p & 63)); } p++;
            }
        }
        // number k of 64 tiles is empty: the next one that isn't, by the second bitmap (one bit for each 64). A bit there that turns out to be out of date is taken away when it is met.
        static int Next(Marks m, int k, int to)
        {
            var some = m.some; if (m.b[k] == 0) some[k >> 6] &= ~(1UL << (k & 63)); int e = to - 1 >> 6; for (k++; k <= e;) { ulong v = some[k >> 6] >> (k & 63); if (v == 0) { k = (k >> 6) + 1 << 6; continue; } k += BitOperations.TrailingZeroCount(v); return k > e ? to : k << 6; } return to;
        }
        // GasGrid.TryDissipateGases: smoke and stench lose 4, tox gas and deadlife dust 3 (half of it under a roof, much more in a vacuum), none falls below nothing
        static readonly uint UnderRoof = Less(true, 0f), Outdoors = Less(false, 0f); static uint Less(bool roof, float vacuum) { float rate = roof ? 0.5f : 1f; rate += vacuum * 25f; uint four = (uint)Math.Clamp(Mathf.RoundToInt(4f * rate), 0, 255), three = (uint)Math.Clamp(Mathf.RoundToInt(3f * rate), 0, 255); return four | three << 8 | four << 16 | three << 24; }
        static uint Thin(GasGrid g, IntVec3 c, int i, uint now, uint keep)
        {
            var map = g.map; float vacuum = VacuumUtility.GetVacuum(c, map); bool roof = c.Roofed(map); uint less = vacuum == 0f ? roof ? UnderRoof : Outdoors : Less(roof, vacuum); var a = Vector128.CreateScalarUnsafe(now).AsByte(); var r = Sse2.SubtractSaturate(a, Vector128.CreateScalarUnsafe(less).AsByte()); uint left = r.AsUInt32().ToScalar();
            uint empty = Sse2.CompareEqual(r, Vector128<byte>.Zero).AsUInt32().ToScalar(), was = ~Sse2.CompareEqual(a, Vector128<byte>.Zero).AsUInt32().ToScalar(); g.gasDensity[i] = left & keep; if ((empty & was) != 0) map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Gas); return left & keep;
        }
        // GenList.Shuffle with the same dice, without asking the list through five indirect calls for each exchange
        static void Mix(List<IntVec3> l) { var a = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(l); for (int n = a.Length; n > 1;) { n--; int k = Rand.RangeInclusive(0, n); (a[k], a[n]) = (a[n], a[k]); } }
        // GasGrid.TryDiffuseGases: to each side, in an order that is thrown anew, goes half of the difference, if that is at least 17. Smoke stays where it is.
        // (Below 34 of everything no difference can be large enough. The four sides are thrown all the same, so that the dice stay those of the game.)
        static void Spread(GasGrid g, Marks m, IntVec3 c, int i, uint now, uint keep)
        {
            if ((now >> 8 & 255) + (now >> 16 & 255) + (now >> 24) < 17) return; var d = g.gasDensity; var sides = g.cardinalDirections; Mix(sides); if ((now >> 8 & 255) < 34 && (now >> 16 & 255) < 34 && now >> 24 < 34) return; bool changed = false;
            for (int k = 0; k < sides.Count; k++)
            {
                var n = c + sides[k]; if (!g.GasCanMoveTo(n)) continue; int j = n.z * m.w + n.x; uint there = d[j]; var diff = Sse2.SubtractSaturate(Vector128.CreateScalarUnsafe(now).AsByte(), Vector128.CreateScalarUnsafe(there).AsByte()); uint can = Sse2.CompareEqual(Sse2.Max(diff, Vector128.Create((byte)34)), diff).AsUInt32().ToScalar() & 0xFFFFFF00u;
                if (can != 0) { uint half = diff.AsUInt32().ToScalar() >> 1 & 0x7F7F7F7Fu & can; now -= half; uint more = there + half & keep; d[j] = more; if (there == 0 && more != 0) { Add(m, j); came++; } g.map.mapDrawer.MapMeshDirty(n, MapMeshFlagDefOf.Gas); changed = true; }
                // (the game only asks this after something has moved)
                if (can != 0 && (now >> 8 & 255) + (now >> 16 & 255) < 17) break;
            }
            if (changed) { d[i] = now & keep; g.map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Gas); }
        }
        static void Part(GasGrid g, Marks m, int from, int to, bool spread)
        {
            if (How > 0 && Sse2.IsSupported && !Others()) { Wide(g, m, from, to, spread); return; }
            var b = m.b; var d = g.gasDensity; words += (to - 1 >> 6) - (from >> 6) + 1; for (int p = from; p < to;)
            {
                ulong v = b[p >> 6] >> (p & 63); if (v == 0) { p = (p >> 6) + 1 << 6; continue; } p += BitOperations.TrailingZeroCount(v); if (p >= to) return;      // (read anew each time: gas that spreads onto a tile whose turn is still to come has its turn in the same tick)
                int t = m.order.One(p), x = t & 0xffff, z = t >>> 16, i = z * m.w + x; if (d[i] == 0) { b[p >> 6] &= ~(1UL << (p & 63)); gone++; } else { tiles++; if (spread) g.TryDiffuseGases(new IntVec3(x, 0, z)); else g.TryDissipateGases(i); } p++;
            }
        }
        static bool Any(GasGrid g, Marks m) { var b = m.b; for (int k = 0; k < b.Length; k++) for (ulong v = b[k]; v != 0; v &= v - 1) { int t = m.order.One((k << 6) + BitOperations.TrailingZeroCount(v)); if (g.gasDensity[(t >>> 16) * m.w + (t & 0xffff)] != 0) return true; } return false; }
        // Somebody could write gas without going through the game's functions. Each tick a small piece of the map is read as it is, so that nothing is overlooked for long.
        static void Look(GasGrid g, Marks m)
        {
            var d = g.gasDensity; int n = Math.Max(1024, m.area >> 11), a = m.look; if (a >= d.Length) a = 0; int e = Math.Min(d.Length, a + n); var s = new ReadOnlySpan<uint>(d, a, e - a); m.look = e; for (int at = 0; ;) { int k = s.Slice(at).IndexOfAnyExcept(0u); if (k < 0) return; at += k; int i = a + at, p = m.order.Number(i % m.w, i / m.w); if ((m.b[p >> 6] >> (p & 63) & 1) == 0) { m.b[p >> 6] |= 1UL << (p & 63); m.some[p >> 12] |= 1UL << (p >> 6 & 63); missed++; } if (++at >= s.Length) return; }
        }
    }
}
