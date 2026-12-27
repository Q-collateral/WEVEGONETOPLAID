using System; using System.Collections.Generic; using System.Diagnostics; using System.Linq; using System.Reflection; using System.Reflection.Emit; using HarmonyLib; using RimWorld; using UnityEngine; using Verse;

namespace GoneToPlaid
{
    // How deep a river is at each tile. The game makes one map of numbers for every stretch of river, each as large as the whole map, and works out every tile of it. Then it asks all of these maps about every tile
    // three times. A river delta of 1000 x 1000 has about 430 stretches: 1.9 GB and 27 seconds, and the maps are never thrown away. The answer it wants is only the deepest of them. Here that one number is worked
    // out for each tile, row by row on all cores, and a stretch is only asked about tiles near enough to matter: a tile further away than the widest bank is no river either way.
    public static class RiverDepths
    {
        static float[] deepest, width; static int w, h; static Map of; static object by; public static long rivers, stretches, tiles, asked; public static double ms;
        public static string Report() => rivers == 0 ? "" : $"rivers: {rivers:N0} with {stretches:N0} stretches in {ms:0} ms, {tiles:N0} tiles worked out"; public static void Zero() { rivers = stretches = tiles = asked = 0; ms = 0; }
        internal static void Forget() { deepest = width = null; of = null; by = null; }
        static bool Wanted => PlaidMod.Settings.speedMaking; static bool looked, others; static readonly Type T = typeof(TileMutatorWorker_River);
        static bool Others() { if (!looked) { looked = true; foreach (var n in new[] { "GenerateDepthMaps", "GetDepth", "GetSegmentDepth" }) others |= Optimizations.OthersPatch(AccessTools.Method(T, n)); } return others; }
        [HarmonyPatch(typeof(TileMutatorWorker_River), "GenerateDepthMaps")]
        static class Patch_Make { static bool Prepare() => Wanted; static bool Prefix(TileMutatorWorker_River __instance, Map __0) { if (__0.Size.y != 1 || Making.OffHere || Others()) return true; Work(__instance, __0); return false; } }
        [HarmonyPatch(typeof(TileMutatorWorker_River), "GetDepth")]
        static class Patch_Ask
        {
            static bool Prepare() => Wanted;
            static bool Prefix(TileMutatorWorker_River __instance, IntVec3 __0, Map __1, ref float __2, ref float __result)
            {
                if (__1.Size.y != 1 || Making.OffHere || Others()) return true; if (deepest == null || !ReferenceEquals(of, __1) || !ReferenceEquals(by, __instance)) Work(__instance, __1);
                int i = __0.z * w + __0.x; if ((uint)__0.x >= (uint)w || (uint)__0.z >= (uint)h) { __2 = 0f; __result = float.MinValue; return false; } __2 = width[i]; __result = deepest[i]; return false;
            }
        }
        [HarmonyPatch(typeof(TileMutatorWorker_River), nameof(TileMutatorWorker_River.GeneratePostTerrain))]
        static class Patch_Done { static bool Prepare() => Wanted; static void Finalizer() { if (Making.previewing || !ModCompat.Preview) Forget(); } }

        // the tiles that can be water or bank, or null when the depths aren't these
        static float shore; internal static TileMap Close(Map m) { if (deepest == null || !ReferenceEquals(of, m)) return null; var t = new TileMap(w, h); var d = deepest; float s = -shore; Rows.All(h, z => { for (int x = 0, i = z * w; x < w; x++, i++) if (d[i] > s) t.Add(x, z); return 0; }); return t; }

        struct Stretch { public RiverNode node; public double sx, sz, dx, dz, len2, len, far; }
        internal static void Work(TileMutatorWorker_River r, Map m)
        {
            var sw = Stopwatch.StartNew(); Forget(); var graph = m.waterInfo.riverGraph; w = m.Size.x; h = m.Size.z; var deep = new float[w * h]; Array.Fill(deep, float.MinValue); var wide = new float[w * h]; int n = graph.Count; var s = new Stretch[n];
            var bank = m.Biome.riverbankSizeRange; double cut = Math.Abs(bank.min) + 3.5 * Math.Abs(bank.max - bank.min) + 2; shore = (float)cut;
            WorkScheduler.For(n, 1, (a, b) => { for (int k = a; k < b; k++) s[k] = Look(r, graph[k], cut); });
            long done = 0; WorkScheduler.For(h, 4, (a, b) =>
            {
                long mine = 0; for (int z = a; z < b; z++) for (int k = 0; k < n; k++)
                {
                    ref var c = ref s[k]; double lo = 0, hi = w - 1; if (c.far < double.MaxValue)
                    {
                        // along the stretch between its ends, and across it no further than what can matter
                        double at = (z - c.sz) * c.dz; if (!Cut(c.dx, at, 0, c.len2, c.sx, ref lo, ref hi)) continue; if (!Cut(c.dz, -(z - c.sz) * c.dx, -c.far * c.len, c.far * c.len, c.sx, ref lo, ref hi)) continue;
                    }
                    int from = Math.Max(0, (int)Math.Floor(lo - 1.5)), to = Math.Min(w - 1, (int)Math.Ceiling(hi + 1.5)); var node = c.node; float wd = node.width; int i = z * w + from;
                    for (int x = from; x <= to; x++, i++)
                    {
                        var v = new Vector2((float)x, (float)z); float t = r.GetTValue(node, v); if (t < 0f || t > 1f) continue; mine++;
                        var p = r.GetDisplacedPoint(node, t); float half = r.GetRiverWidthAt(node, v); var along = (r.GetDisplacedPoint(node, t - 0.001f) - p).normalized; float d = half - Mathf.Abs(Vector2.Dot(v - p, new Vector2(-along.y, along.x)));
                        if (d > deep[i]) { deep[i] = d; wide[i] = wd; }
                    }
                }
                System.Threading.Interlocked.Add(ref done, mine);
            });
            deepest = deep; width = wide; of = m; by = r; rivers++; stretches += n; tiles += done; ms += sw.Elapsed.TotalMilliseconds;
        }
        // f * (x - s) + at has to be between low and high: which x are left
        static bool Cut(double f, double at, double low, double high, double s, ref double lo, ref double hi)
        {
            if (Math.Abs(f) < 1e-9) return at >= low - 1e-3 * Math.Max(1, high - low) && at <= high + 1e-3 * Math.Max(1, high - low) || Math.Abs(at) < 1; double a = s + (low - at) / f, b = s + (high - at) / f; if (a > b) (a, b) = (b, a); if (a > lo) lo = a; if (b < hi) hi = b; return hi - lo >= -3;
        }
        // how far to the side the bends of a stretch reach, and how much they turn it
        static Stretch Look(TileMutatorWorker_River r, RiverNode node, double cut)
        {
            var c = new Stretch { node = node, sx = node.start.x, sz = node.start.z, dx = node.end.x - (double)node.start.x, dz = node.end.z - (double)node.start.z }; c.len2 = c.dx * c.dx + c.dz * c.dz; c.len = Math.Sqrt(c.len2); c.far = double.MaxValue; if (!(c.len > 0.01) || double.IsInfinity(c.len)) return c;
            double side = 0, turn = 1; int steps = Math.Max(24, (int)Math.Min(20000, c.len * 1.5)); double nx = -c.dz / c.len, nz = c.dx / c.len;
            for (int k = 0; k <= steps; k++)
            {
                float t = k / (float)steps; var p = r.GetDisplacedPoint(node, t); var a = (r.GetDisplacedPoint(node, t - 0.001f) - p).normalized; double off = Math.Abs((p.x - c.sx) * nx + (p.y - c.sz) * nz), cos = Math.Abs(-a.y * nx + a.x * nz); if (double.IsNaN(off) || double.IsNaN(cos)) return c; if (off > side) side = off; if (cos < turn) turn = cos;
            }
            c.far = side * 1.1 + 3 + (Math.Abs(node.width) * 2 + 20 + cut) / Math.Max(0.08, turn * 0.8); return c;
        }
    }

    // Patches of ground of a biome keep the last map they were made for: a whole map stays in memory at the main menu until another map with the same kind of ground is made.
    public static class PatchesForget
    {
        internal static void Now() { try { foreach (var b in DefDatabase<BiomeDef>.AllDefsListForReading) if (b.terrainPatchMakers != null) foreach (var p in b.terrainPatchMakers) if (p != null && p.currentlyInitializedForMap != null) p.Cleanup(); } catch (Exception e) { Log.Warning("[Gone to Plaid] Patches of ground could not be cleared: " + e.Message); } }
    }
}

namespace GoneToPlaid
{
    // Rivers with the templates: only tiles near the water are gone through, the direction of the flow is taken from the points of the river nearby, and a flood knows the banks at once.
    public static class RiverTiles
    {
        public static long near, flows, flowTiles, floods, banks; public static double flowMs, floodMs; public static void Zero() { near = flows = flowTiles = floods = banks = 0; flowMs = floodMs = 0; }
        public static string Report() => near + flows + floods == 0 ? "" : $"river: {near:N0} tiles near it gone through, direction of {flowTiles:N0} tiles in {flowMs:0} ms; floods {floods:N0} from {banks:N0} tiles at the bank in {floodMs:0} ms";
        static bool Wanted => PlaidMod.Settings.speedMaking;

        // ---- the ground of a river: every tile of the map is asked for water, bank and rock to be taken away. Far from the river the answer to all three is no.
        [HarmonyPatch(typeof(TileMutatorWorker_River), nameof(TileMutatorWorker_River.GeneratePostTerrain))]
        static class Patch_Near
        {
            static bool Prepare() => Wanted;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) { int n = 0; var all = AccessTools.PropertyGetter(typeof(Map), nameof(Map.AllCells)); foreach (var c in code) { if (c.Calls(all)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(RiverTiles), nameof(Near)); n++; } yield return c; } if (n != 1) Log.Warning("[Gone to Plaid] TileMutatorWorker_River.GeneratePostTerrain looks different in this game version; every tile is gone through."); }
        }
        static IEnumerable<IntVec3> Near(Map m) { var t = Templates.On ? RiverDepths.Close(m) : null; return t == null ? m.AllCells : Go(t); }
        static IEnumerable<IntVec3> Go(TileMap t) { for (int i = t.Next(-1); i >= 0; i = t.Next(i)) { near++; yield return new IntVec3(i % t.w, 0, i / t.w); } }

        // ---- which way the water flows: the average of all points of the river (one every two tiles along each stretch) that lie near enough. The game measures from every tile of water to every point of the whole
        // river. Here each point is noted in the squares of 32 x 32 tiles that it reaches, in the same order, so the sums are the same to the last bit.
        [HarmonyPatch(typeof(TileMutatorWorker_River), "GenerateRiverLookupTexture")]
        static class Patch_Flow
        {
            static bool Prepare() => Wanted;
            static bool Prefix(TileMutatorWorker_River __instance, Map __0)
            {
                if (!Templates.On || __0.Size.y != 1 || ModCompat.Preview) return true; var sw = Stopwatch.StartNew(); int w = __0.Size.x, h = __0.Size.z, bw = w + 31 >> 5, bh = h + 31 >> 5; var at = new List<IntVec3>(); var reach = new List<float>(); var way = new List<Vector2>(); var square = new List<int>[bw * bh];
                foreach (var node in __0.waterInfo.riverGraph)
                {
                    float len = (node.end - node.start).magnitude; var last = (node.start - (node.end - node.start).normalized).ToVector2();
                    for (int i = 0; i < len; i += 2) { var p = __instance.GetDisplacedPoint(node, i / len); var c = p.ToVector3().ToIntVec3(); float r = node.width * 1.5f / 2f + 1f; int k = at.Count, e = Mathf.CeilToInt(Mathf.Max(r, 0f)) + 1; at.Add(c); reach.Add(r); way.Add(p - last); last = p; for (int z = Math.Max(0, c.z - e >> 5); z <= Math.Min(bh - 1, c.z + e >> 5); z++) for (int x = Math.Max(0, c.x - e >> 5); x <= Math.Min(bw - 1, c.x + e >> 5); x++) (square[z * bw + x] ??= new List<int>()).Add(k); }
                }
                var flow = new float[w * h * 2]; var ground = __0.terrainGrid; flowTiles += Rows.All(w, x =>
                {
                    long n = 0; for (int z = 0; z < h; z++) { if (!ground.TerrainAt(z * w + x).IsRiver) continue; n++; var c = new IntVec3(x, 0, z); int count = 0; var sum = Vector2.zero; var l = square[(z >> 5) * bw + (x >> 5)]; if (l != null) foreach (int k in l) if (!((at[k] - c).Magnitude > reach[k])) { count++; sum += way[k]; } sum /= (float)count; int q = (x * h + z) * 2; flow[q] = sum.x; flow[q + 1] = sum.y; } return n;
                });
                __0.waterInfo.riverFlowMap = new List<float>(flow); flows++; flowMs += sw.Elapsed.TotalMilliseconds; return false;
            }
        }

        // ---- where a seasonal flood begins: all tiles of the river that have dry land at one side. The game lists all tiles of the river and takes out the inner ones one at a time, each time searching the list and moving
        // up everything behind. That stops the game for 0.1 s on 1000 x 1000 and 0.7 s on 3000 x 3000.
        [HarmonyPatch(typeof(SeasonalFlood), "GetInitialCells")]
        static class Patch_Flood { static bool Prepare() => PlaidMod.Settings.speedMapPieces; static bool Prefix(Map __0, ref IEnumerable<(IntVec3, int)> __result) { if (!Templates.On || __0.Size.y != 1) return true; __result = Begin(__0); return false; } }
        static IEnumerable<(IntVec3, int)> Begin(Map m) { if (!ModsConfig.OdysseyActive) yield break; var sw = Stopwatch.StartNew(); var l = Banks(m); floods++; banks += l.Count; floodMs += sw.Elapsed.TotalMilliseconds; l.Shuffle(); foreach (var c in l) yield return (c, Flood.FloodWidthRange.RandomInRange); }
        internal static List<IntVec3> Banks(Map m)
        {
            int w = m.Size.x, h = m.Size.z; var river = new TileMap(w, h); var g = m.terrainGrid; Rows.All(h, z => { for (int x = 0, i = z * w; x < w; x++, i++) if (g.TerrainAt(i).IsRiver) river.Add(x, z); return 0; }); var l = new List<IntVec3>(); var b = river.b; int row = river.row; ulong end = TileMap.Part(row - 1, 0, w - 1);
            for (int z = 0; z < h; z++) for (int k = 0; k < row; k++)
            {
                int at = z * row + k; ulong o = b[at]; if (o == 0) continue; ulong left = o << 1 | (k > 0 ? b[at - 1] >> 63 : 1UL), right = o >> 1 | (k + 1 < row ? b[at + 1] << 63 : 0UL); if (k == row - 1) right |= 1UL << (w - 1 & 63); ulong dry = o & ~(left & right & (z > 0 ? b[at - row] : ~0UL) & (z + 1 < h ? b[at + row] : ~0UL));
                while (dry != 0) { l.Add(new IntVec3((k << 6) + System.Numerics.BitOperations.TrailingZeroCount(dry), 0, z)); dry &= dry - 1; }
            }
            return l;
        }
    }
}
