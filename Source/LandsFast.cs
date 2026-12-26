using System; using System.Collections.Generic; using System.Diagnostics; using System.Linq; using System.Reflection; using System.Reflection.Emit; using HarmonyLib; using RimWorld; using UnityEngine; using Verse; using Verse.Noise; using DelaunatorSharp;

namespace GoneToPlaid
{
    // ------------------------------------------------------------------------------------------------------------
    // A map that is polluted while it is made: patches of up to 1,000 tiles, each growing from a place thrown by dice to the best tile beside it. For every patch the game walks over all pollution that hangs together
    // with it, looks at every tile beside that, and puts them into a queue that asks the noise again at each comparison. So the more is polluted, the longer each patch takes: 17 s for hot springs on 1000 x 1000.
    // Here it is known all the time which pollution hangs together and which tiles lie beside it, and what doesn't change about a tile's score is worked out once by all cores. The same rule chooses the next tile:
    // near the start of the patch, by the noise, far from the landing spot, with polluted neighbours. The game's queue doesn't notice when a neighbour's pollution raises a score, this one does, so single tiles differ.
    [HarmonyPatch(typeof(PollutionUtility), nameof(PollutionUtility.PolluteMapToPercent))]
    public static class PollutionWhole
    {
        public static long maps, patches, tiles; public static double ms, msAhead, msStarts, msGrow; public static string Report() => maps == 0 ? "" : $"polluted {maps:N0} times: {patches:N0} patches, {tiles:N0} tiles in {ms:0} ms (scores ahead {msAhead:0}, places to start {msStarts:0}, growing {msGrow:0})" + PollutionPatches.Report(); public static void Zero() { maps = patches = tiles = 0; ms = msAhead = msStarts = msGrow = 0; PollutionPatches.Zero(); }
        static bool Prepare() => PlaidMod.Settings.speedMapPieces; static bool looked, others;
        static bool Others() { if (!looked) { looked = true; others = Optimizations.OthersPatch(AccessTools.Method(typeof(PollutionUtility), "GrowPollutionAt")) || Optimizations.OthersPatch(AccessTools.Method(typeof(PollutionUtility), "PolluteMapToPercent")); } return others; }
        [HarmonyPriority(Priority.First)]
        static bool Prefix(Map __0, float __1, int __2)
        {
            if (__0 == null || !ReferenceEquals(MapGenerator.mapBeingGenerated, __0) || __0.Size.y != 1 || __2 <= 0 || !ModsConfig.BiotechActive || Others()) return true; var g = __0.pollutionGrid; float to = Mathf.Clamp01(__1), now = g.TotalPollutionPercent; if (Mathf.Approximately(to, now) || to < now) return true;
            if (Templates.On && WholePatches) Whole(__0, g, to, __2); else if (Templates.On) Run(__0, g, to, __2); else PollutionHeap.Run(__0, g, to, __2); return false;
        }

        internal static bool WholePatches = true;
        static void Whole(Map m, PollutionGrid g, float to, int size)
        {
            var sw = Stopwatch.StartNew(); int w = m.Size.x, h = m.Size.z; var can = g.AllPollutableCells; int left = Mathf.FloorToInt(can.Count * to), times = Mathf.CeilToInt(left / (float)size); if (times <= 0 || can.Count == 0) return; var ever = new TileMap(w, h); var dirt = new TileMap(w, h); foreach (var c in can) ever.Add(c.x, c.z); if (g.TotalPollution > 0) for (int i = 0; i < w * h; i++) if (g.IsPolluted(new IntVec3(i % w, 0, i / w))) dirt.Add(i % w, i / w);
            var noise = new ScaleBias(0.5, 0.5, new Perlin(0.015f, 2.0, 0.5, 6, m.uniqueID, QualityMode.Medium)); var spot = MapGenerator.PlayerStartSpot; float across = m.Size.LengthHorizontal; var weight = new float[w * h + 32]; var most = new float[h];
            Rows.All(h, z => { float top = 0f; var row = new double[w]; if (NoiseWide.On) NoiseWide.Row(noise, 0, z, w, row); else for (int x = 0; x < w; x++) row[x] = noise.GetValue((double)x, 0.0, (double)z); for (int x = 0, i = 16 + z * w; x < w; x++, i++) if (ever.Has(x, z)) { float v = (1f + (float)row[x] * 2f) * (new IntVec3(x, 0, z).DistanceTo(spot) / across); if (!(v > 0f)) v = 1e-6f; weight[i] = v * v; if (v > top) top = v; }     /* (a score below nothing would become a good one when it is squared. The noise has not come below 0.09 in 357 million tiles, but nothing forbids it) */ most[z] = top; return 0; }); msAhead += sw.Elapsed.TotalMilliseconds; double t0 = sw.Elapsed.TotalMilliseconds;
            var middle = m.Center; var roots = new List<int>(times); for (int k = 0; k < times; k++) { var c = PollutionStarts.Pick(can, q => 1f * (q.DistanceTo(middle) / across) * (q.DistanceToEdge(m) / across)); roots.Add(c.z * w + c.x); } msStarts += sw.Elapsed.TotalMilliseconds - t0; t0 = sw.Elapsed.TotalMilliseconds; float highest = most.Max() * PollutionPatches.Farther;
            var before = new TileMap(w, h); Array.Copy(dirt.b, before.b, dirt.b.Length); tiles += PollutionPatches.Run(new PollutionPatches.Ground { w = w, h = h, row = dirt.row, ever = ever, dirt = dirt, weight = weight, highest = highest * highest }, roots, left, size, g.TotalPollution, w * h); msGrow += sw.Elapsed.TotalMilliseconds - t0; PollutionPatches.Tell(m, g, dirt, before, Optimizations.OthersPatch(AccessTools.Method(typeof(PollutionGrid), "SetPolluted"))); maps++; patches += times; ms += sw.Elapsed.TotalMilliseconds;
        }

        // Which clean tiles lie beside the pollution is read from two maps of yes and no, 64 tiles at a time, in a square around the start of the patch (TileMap). The square is only made larger when a tile further out
        // could be better than the best one known. The tiles waiting are kept by their score (BestFirst). A tile's score is worked out when it is first seen; what is polluted beside it later isn't counted any more.
        static int w, h, stamp; static int[] up, seen; static float[] fixedPart; static TileMap ever, dirt; static readonly BestFirst wait = new BestFirst(); const float Farther = 0.8f;
        static void Run(Map m, PollutionGrid g, float to, int size)
        {
            var sw = Stopwatch.StartNew(); w = m.Size.x; h = m.Size.z; int all = w * h; var can = g.AllPollutableCells; int left = Mathf.FloorToInt(can.Count * to), times = Mathf.CeilToInt(left / (float)size); if (times <= 0 || can.Count == 0) return;
            up = new int[all]; seen = new int[all]; fixedPart = new float[all]; ever = new TileMap(w, h); dirt = new TileMap(w, h); stamp = 0; foreach (var c in can) ever.Add(c.x, c.z);
            var noise = new ScaleBias(0.5, 0.5, new Perlin(0.015f, 2.0, 0.5, 6, m.uniqueID, QualityMode.Medium)); var spot = MapGenerator.PlayerStartSpot; float across = m.Size.LengthHorizontal; var most = new float[h];
            Rows.All(h, z => { float top = 0f; for (int x = 0, i = z * w; x < w; x++, i++) if (ever.Has(x, z)) { float v = (1f + (float)noise.GetValue((double)x, 0.0, (double)z) * 2f) * (new IntVec3(x, 0, z).DistanceTo(spot) / across); fixedPart[i] = v; if (v > top) top = v; } most[z] = top; return 0; }); float highest = most.Max() * Farther;
            if (g.TotalPollution > 0) for (int i = 0; i < all; i++) if (g.IsPolluted(new IntVec3(i % w, 0, i / w))) Note(i);
            msAhead += sw.Elapsed.TotalMilliseconds; long ts = 0, tg = 0; var middle = m.Center; int begun = 0;
            for (int k = 0; k < times; k++)
            {
                long t0 = Stopwatch.GetTimestamp(); int n = Math.Min(size, left); left -= n; var root = PollutionStarts.Pick(can, c => 1f * (c.DistanceTo(middle) / across) * (c.DistanceToEdge(m) / across)); if (g.TotalPollution >= all) break; begun++; int r = root.z * w + root.x; long t1 = Stopwatch.GetTimestamp(); ts += t1 - t0;
                if (!dirt.Has(root.x, root.z)) { if (!ever.Has(root.x, root.z)) continue; g.SetPolluted(root, true, false); Note(r); tiles++; if (--n == 0) continue; } Grow(g, r, root, n, highest); tg += Stopwatch.GetTimestamp() - t1;
            }
            maps++; patches += begun; ms += sw.Elapsed.TotalMilliseconds; msStarts += ts * 1000.0 / Stopwatch.Frequency; msGrow += tg * 1000.0 / Stopwatch.Frequency; up = seen = null; fixedPart = null; ever = dirt = null; wait.Clear();
        }
        static int Top(int i) { while (up[i] != i) i = up[i] = up[up[i]]; return i; }
        static void Join(int a, int b) { a = Top(a); b = Top(b); if (a != b) up[a] = b; }
        // a tile is polluted now: it joins the pollution at its four sides
        static void Note(int i) { int x = i % w, z = i / w; dirt.Add(x, z); up[i] = i; if (x > 0 && dirt.Has(x - 1, z)) up[i] = Top(i - 1); if (x + 1 < w && dirt.Has(x + 1, z)) Join(i, i + 1); if (z > 0 && dirt.Has(x, z - 1)) Join(i, i - w); if (z + 1 < h && dirt.Has(x, z + 1)) Join(i, i + w); }
        static void Wait(int x, int z, IntVec3 root) { int j = z * w + x; if (seen[j] == stamp || !ever.Has(x, z) || dirt.Has(x, z)) return; seen[j] = stamp; float dx = x - root.x, dz = z - root.z; wait.Put(1f / Mathf.Sqrt(dx * dx + dz * dz) * fixedPart[j] * (1f + dirt.Around(x, z) * 0.03125f), j); }
        static void Grow(PollutionGrid g, int r, IntVec3 root, int n, float highest)
        {
            stamp++; wait.Clear(); int reach = -1; float outside = float.MaxValue; int home = Top(r);
            while (n > 0)
            {
                int d = wait.Best; if (reach < Math.Max(w, h) && (d < 0 || d <= BestFirst.DrawerOf(outside))) { int old = reach; reach = reach < 0 ? 24 : reach * 2; Look(root, old, reach, home, n); outside = highest / (reach + 1); continue; }
                if (d < 0) break; int c = wait.Take(d), x = c % w, z = c / w; if (dirt.Has(x, z)) continue; g.SetPolluted(new IntVec3(x, 0, z), true, false); Note(c); tiles++; n--;
                if (x > 0) Wait(x - 1, z, root); if (x + 1 < w) Wait(x + 1, z, root); if (z > 0) Wait(x, z - 1, root); if (z + 1 < h) Wait(x, z + 1, root);
            }
        }
        // the clean tiles beside this pollution in the square around the start, without the smaller square that was looked at before, and without those that n better ones are already waiting for
        static void Look(IntVec3 root, int old, int reach, int home, int n)
        {
            float cut = wait.Reached(n) / 1.25f, cut2 = cut * cut; int x0 = Math.Max(0, root.x - reach), x1 = Math.Min(w - 1, root.x + reach), z0 = Math.Max(0, root.z - reach), z1 = Math.Min(h - 1, root.z + reach);
            for (int z = z0; z <= z1; z++) for (int k = x0 >> 6; k <= x1 >> 6; k++)
            {
                int at = z * dirt.row + k; ulong b = dirt.Beside(k, z) & ever.b[at] & ~dirt.b[at] & TileMap.Part(k, x0, x1);
                while (b != 0)
                {
                    int x = (k << 6) + System.Numerics.BitOperations.TrailingZeroCount(b), j = z * w + x; b &= b - 1; float ax = x - root.x, az = z - root.z; if (old >= 0 && Math.Abs(ax) <= old && Math.Abs(az) <= old || seen[j] == stamp || fixedPart[j] * fixedPart[j] < cut2 * (ax * ax + az * az)) continue;
                    if (x > 0 && dirt.Has(x - 1, z) && Top(j - 1) == home || x + 1 < w && dirt.Has(x + 1, z) && Top(j + 1) == home || z > 0 && dirt.Has(x, z - 1) && Top(j - w) == home || z + 1 < h && dirt.Has(x, z + 1) && Top(j + w) == home) Wait(x, z, root);
                }
            }
        }
    }

    // the way of 25 December, without the templates: lists of tiles beside each piece of pollution, and one queue in the order of a heap
    static class PollutionHeap
    {
        static int w, h, stamp; static int[] up, seen; static byte[] state, near; static float[] fixedPart; static Dictionary<int, List<int>> beside; static float[] key; static int[] cell; static int heap; const byte Ever = 1, Dirty = 2;
        internal static void Run(Map m, PollutionGrid g, float to, int size)
        {
            var sw = Stopwatch.StartNew(); w = m.Size.x; h = m.Size.z; int all = w * h; var can = g.AllPollutableCells; int left = Mathf.FloorToInt(can.Count * to), times = Mathf.CeilToInt(left / (float)size); if (times <= 0 || can.Count == 0) return;
            up = new int[all]; seen = new int[all]; state = new byte[all]; near = new byte[all]; fixedPart = new float[all]; beside = new Dictionary<int, List<int>>(); key = new float[4096]; cell = new int[4096]; stamp = 0; var c0 = m.cellIndices;
            foreach (var c in can) state[c.z * w + c.x] = Ever; var noise = new ScaleBias(0.5, 0.5, new Perlin(0.015f, 2.0, 0.5, 6, m.uniqueID, QualityMode.Medium)); var spot = MapGenerator.PlayerStartSpot; float across = m.Size.LengthHorizontal;
            WorkScheduler.For(h, 4, (a, b) => { for (int z = a; z < b; z++) for (int x = 0, i = z * w; x < w; x++, i++) if (state[i] != 0) { var c = new IntVec3(x, 0, z); fixedPart[i] = (1f + (float)noise.GetValue((double)x, 0.0, (double)z) * 2f) * (c.DistanceTo(spot) / across); } });
            if (g.TotalPollution > 0) for (int i = 0; i < all; i++) if (g.IsPolluted(new IntVec3(i % w, 0, i / w))) Note(i);
            var middle = m.Center; int begun = 0; 
            for (int k = 0; k < times; k++)
            {
                int n = Math.Min(size, left); left -= n; var root = PollutionStarts.Pick(can, c => 1f * (c.DistanceTo(middle) / across) * (c.DistanceToEdge(m) / across)); if (g.TotalPollution >= all) break; begun++; int r = root.z * w + root.x;
                if (state[r] == Ever) { g.SetPolluted(root, true, false); Note(r); PollutionWhole.tiles++; if (--n == 0) continue; } if ((state[r] & Dirty) == 0) continue; Grow(g, r, root, n);
            }
            PollutionWhole.maps++; PollutionWhole.patches += begun; PollutionWhole.ms += sw.Elapsed.TotalMilliseconds; up = seen = cell = null; state = near = null; fixedPart = key = null; beside = null;
        }
        static int Top(int i) { while (up[i] != i) i = up[i] = up[up[i]]; return i; }
        // a tile is polluted now: it joins the pollution at its four sides, and its clean neighbours lie beside it
        static void Note(int i)
        {
            state[i] |= Dirty; up[i] = i; int x = i % w, z = i / w; List<int> l = null; int me = i;
            for (int k = 0; k < 4; k++)
            {
                int a = x + (k == 1 ? 1 : k == 3 ? -1 : 0), b = z + (k == 0 ? 1 : k == 2 ? -1 : 0); if ((uint)a >= (uint)w || (uint)b >= (uint)h) continue; int j = b * w + a; if ((state[j] & Dirty) == 0) continue; int o = Top(j); if (o == me) continue;
                beside.TryGetValue(o, out var theirs); if (theirs != null && (l == null || theirs.Count > l.Count)) { if (l != null) { theirs.AddRange(l); beside.Remove(me); } up[me] = o; me = o; l = theirs; } else { if (theirs != null) { (l ??= new List<int>()).AddRange(theirs); beside.Remove(o); } up[o] = me; }
            }
            if (l == null) l = new List<int>(); beside[me] = l;
            for (int k = 0; k < 4; k++) { int a = x + (k == 1 ? 1 : k == 3 ? -1 : 0), b = z + (k == 0 ? 1 : k == 2 ? -1 : 0); if ((uint)a < (uint)w && (uint)b < (uint)h && state[b * w + a] == Ever) l.Add(b * w + a); }
            for (int b = Math.Max(0, z - 1); b <= Math.Min(h - 1, z + 1); b++) for (int a = Math.Max(0, x - 1); a <= Math.Min(w - 1, x + 1); a++) if (a != x || b != z) near[b * w + a]++;
        }
        static float Score(int i, IntVec3 root) { float dx = i % w - root.x, dz = i / w - root.z; return 1f / Mathf.Sqrt(dx * dx + dz * dz) * fixedPart[i] * (1f + near[i] / 8f * 0.25f); }
        static void Grow(PollutionGrid g, int r, IntVec3 root, int n)
        {
            var l = beside[Top(r)]; stamp++; int k = 0; heap = 0; if (key.Length < l.Count + 64) { key = new float[l.Count * 2 + 64]; cell = new int[l.Count * 2 + 64]; }
            for (int i = 0; i < l.Count; i++) { int c = l[i]; if (state[c] != Ever || seen[c] == stamp) continue; seen[c] = stamp; l[k++] = c; key[heap] = Score(c, root); cell[heap++] = c; } l.RemoveRange(k, l.Count - k); for (int i = (heap >> 1) - 1; i >= 0; i--) Down(i);
            while (n > 0 && heap > 0)
            {
                int c = cell[0]; heap--; if (heap > 0) { key[0] = key[heap]; cell[0] = cell[heap]; Down(0); } if (state[c] != Ever) continue; g.SetPolluted(new IntVec3(c % w, 0, c / w), true, false); Note(c); PollutionWhole.tiles++; n--; int x = c % w, z = c / w;
                for (int b = Math.Max(0, z - 1); b <= Math.Min(h - 1, z + 1); b++) for (int a = Math.Max(0, x - 1); a <= Math.Min(w - 1, x + 1); a++) { int j = b * w + a; if (state[j] != Ever) continue; if (a == x || b == z) seen[j] = stamp; if (seen[j] == stamp) Push(Score(j, root), j); }
            }
        }
        static void Push(float v, int c) { if (heap == key.Length) { Array.Resize(ref key, heap * 2); Array.Resize(ref cell, heap * 2); } int i = heap++; while (i > 0) { int p = i - 1 >> 1; if (!(v > key[p])) break; key[i] = key[p]; cell[i] = cell[p]; i = p; } key[i] = v; cell[i] = c; }
        static void Down(int i) { float v = key[i]; int c = cell[i]; for (; ; ) { int k = i * 2 + 1; if (k >= heap) break; if (k + 1 < heap && key[k + 1] > key[k]) k++; if (!(key[k] > v)) break; key[i] = key[k]; cell[i] = cell[k]; i = k; } key[i] = v; cell[i] = c; }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Which rooms of a ruin are joined by a door: for every pair of rooms and every third one the game goes through all lines of the net between them, twice. Here every room knows its own lines. The same doors in the
    // same order.
    [HarmonyPatch(typeof(RelativeNeighborhoodGraph), MethodType.Constructor, new[] { typeof(Delaunator) })]
    public static class RoomNet
    {
        public static long nets, rooms; static readonly AccessTools.FieldRef<RelativeNeighborhoodGraph, Dictionary<Vector2, List<Vector2>>> netOf = AccessTools.FieldRefAccess<RelativeNeighborhoodGraph, Dictionary<Vector2, List<Vector2>>>("connections"); static bool Prepare() => PlaidMod.Settings.speedLoadPieces;
        static bool Prefix(RelativeNeighborhoodGraph __instance, Delaunator __0)
        {
            var p = __0.Points; int n = p.Length; var index = new Dictionary<Vector2, int>(n); for (int i = 0; i < n; i++) if (!index.TryAdd(p[i], i)) return true;
            var lines = new List<(int to, float far)>[n]; for (int i = 0; i < n; i++) lines[i] = new List<(int, float)>(6); foreach (var e in __0.GetEdges()) { if (!index.TryGetValue(e.P, out int a) || !index.TryGetValue(e.Q, out int b)) return true; float d = (e.Q - e.P).magnitude; lines[a].Add((b, d)); if (a != b) lines[b].Add((a, d)); }
            var net = new Dictionary<Vector2, List<Vector2>>(); for (int i = 0; i < n; i++) net[p[i]] = new List<Vector2>(); var order = new List<(int to, float far)>();
            for (int i = 0; i < n; i++)
            {
                var mine = lines[i]; if (mine.Count == 0) continue; order.Clear(); foreach (var q in mine) { bool had = false; foreach (var o in order) if (o.to == q.to) had = true; if (!had) order.Add(q); } bool self = false; foreach (var o in order) self |= o.to == i; if (!self) order.Add((i, mine[0].far)); order.Sort((x, y) => x.to.CompareTo(y.to)); var from = net[p[i]];
                foreach (var (j, far) in order)
                {
                    if (from.Contains(p[j])) continue; bool closer = false;
                    if (j == i) { foreach (var q in mine) if (q.to != i && q.far < far) { closer = true; break; } }
                    else foreach (var q in mine) { if (q.to == i || q.to == j) continue; float there = Between(lines[q.to], j); if (there >= 0f && Mathf.Max(q.far, there) < far) { closer = true; break; } }
                    if (closer) continue; from.Add(p[j]); net[p[j]].Add(p[i]);
                }
            }
            netOf(__instance) = net; nets++; rooms += n; return false;
        }
        static float Between(List<(int to, float far)> l, int j) { foreach (var q in l) if (q.to == j) return q.far; return -1f; }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Ruins in ice: "is this tile inside a room of any ruin?" is asked for every tile of ice, by going through all rooms of all ruins. Here the rooms are marked on a map of bits first.
    public static class RuinIce
    {
        static ulong[] bits; static TileMap rooms; static int w, h; static Map map; public static long asked; static bool Wanted => PlaidMod.Settings.speedLoadPieces && Ask() != null;
        static MethodBase Ask() { foreach (var t in typeof(GenStep_FrozenRuins).GetNestedTypes(BindingFlags.NonPublic)) if (t.GetField("structureSketches", AccessTools.all) != null) foreach (var m in t.GetMethods(AccessTools.allDeclared)) if (m.Name.Contains("Validator") && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(IntVec3)) return m; return null; }
        [HarmonyPatch(typeof(GenStep_FrozenRuins), "EncaseStructuresInIce")]
        static class Patch_All
        {
            static bool Prepare() => Wanted;
            static void Prefix(Map __0, List<LayoutStructureSketch> __1)
            {
                bits = null; if (__0 == null || __1 == null || __0.Size.y != 1) return; foreach (var s in __1) if (s?.structureLayout == null) return; map = __0; w = __0.Size.x; h = __0.Size.z; rooms = null; if (Templates.On) { rooms = new TileMap(w, h); foreach (var s in __1) foreach (var r in s.structureLayout.Rooms) foreach (var q in r.rects) rooms.Fill(q.minX, q.minZ, q.maxX, q.maxZ); return; }
                var b = new ulong[w * h + 63 >> 6];
                foreach (var s in __1) foreach (var r in s.structureLayout.Rooms) foreach (var q in r.rects) for (int z = Math.Max(0, q.minZ); z <= Math.Min(h - 1, q.maxZ); z++) for (int x = Math.Max(0, q.minX), i = z * w + x; x <= Math.Min(w - 1, q.maxX); x++, i++) b[i >> 6] |= 1UL << (i & 63); bits = b;
            }
            static void Finalizer() { bits = null; rooms = null; map = null; }
        }
        [HarmonyPatch]
        static class Patch_Ask
        {
            static bool Prepare() => Wanted; static MethodBase TargetMethod() => Ask();
            static bool Prefix(IntVec3 __0, ref bool __result) { if (bits == null && rooms == null || (uint)__0.x >= (uint)w || (uint)__0.z >= (uint)h) return true; asked++; int i = __0.z * w + __0.x; __result = (rooms != null ? !rooms.Has(__0.x, __0.z) : (bits[i >> 6] >> (i & 63) & 1) == 0) && __0.GetEdifice(map) == null && !__0.GetTerrain(map).IsWater; return false; }
        }
        // Heaps of rubble around ruins: the insides of all rooms are taken out of a set of tiles, for each room by asking every tile of the set. Here the room's own tiles are taken out.
        [HarmonyPatch(typeof(MapGenUtility), "SpawnExteriorLumps")]
        static class Patch_Lumps
        {
            static bool Prepare() => PlaidMod.Settings.speedLoadPieces; static readonly Dictionary<Type, FieldInfo> roomOf = new Dictionary<Type, FieldInfo>();
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) { int n = 0; foreach (var c in code) { if (c.operand is MethodInfo m && m.Name == "RemoveWhere" && m.DeclaringType == typeof(HashSet<IntVec3>)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(Patch_Lumps), nameof(Out)); n++; } yield return c; } if (n != 1) Log.Warning("[Gone to Plaid] MapGenUtility.SpawnExteriorLumps looks different in this game version; it stays as slow as in the game."); }
            internal static int Out(HashSet<IntVec3> set, Predicate<IntVec3> inside)
            {
                var o = inside?.Target; if (o == null) return set.RemoveWhere(inside); if (!roomOf.TryGetValue(o.GetType(), out var f)) roomOf[o.GetType()] = f = o.GetType().GetField("room", AccessTools.all); if (!(f?.GetValue(o) is LayoutRoom r)) return set.RemoveWhere(inside);
                int n = 0; foreach (var q in r.rects) foreach (var c in q.ContractedBy(1)) if (set.Contains(c) && inside(c) && set.Remove(c)) n++; return n;
            }
        }
    }

    // Structures that are built outside the scattered ones: things wiped by them are taken out of the list of all things together at the end of the step, as in MapGenBulkDespawn. Nothing reads that list while a map is made.
    [HarmonyPatch]
    static class StructureWindows
    {
        static bool Prepare() => TargetMethods().Any(); static IEnumerable<MethodBase> TargetMethods() => new[] { typeof(GenStep_MutatorCriticalStructures), typeof(GenStep_MutatorNonCriticalStructures), typeof(GenStep_MutatorFinal), typeof(GenStep_MutatorPostTerrain), typeof(GenStep_BaseRuins) }.Select(t => (MethodBase)AccessTools.DeclaredMethod(t, "Generate")).Where(m => m != null);
        [HarmonyPriority(Priority.First)] static void Prefix(Map __0, out bool __state) => __state = MapGenBulkDespawn.Enter(__0, false); [HarmonyPriority(Priority.Last)] static void Finalizer(bool __state) => MapGenBulkDespawn.Exit(__state);
    }

    // Lakes, craters and caves ask for their noise with three numbers instead of a tile, so the noise worked out ahead by all cores (Making.NoiseBands) was not used for them.
    [HarmonyPatch]
    static class NoiseByNumbers
    {
        static bool Prepare() => PlaidMod.Settings.speedLoadPieces && TargetMethods().Any();
        static IEnumerable<MethodBase> TargetMethods() => new[] { (typeof(TileMutatorWorker_Lake), "GetValAt"), (typeof(TileMutatorWorker_Headwater), "GetValAt"), (typeof(TileMutatorWorker_LavaCrater), "GeneratePostElevationFertility"), (typeof(TileMutatorWorker_CaveLakes), "GeneratePostTerrain"), (typeof(TileMutatorWorker_Caves), "GeneratePostTerrain"), (typeof(TileMutatorWorker_LavaCaves), "GeneratePostTerrain") }.Select(x => (MethodBase)AccessTools.DeclaredMethod(x.Item1, x.Item2)).Where(m => m != null);
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var l = code.ToList(); var ask = AccessTools.Method(typeof(ModuleBase), "GetValue", new[] { typeof(double), typeof(double), typeof(double) });
            for (int i = 0; i + 1 < l.Count; i++) if (l[i].operand is MethodInfo m && m == ask && l[i + 1].opcode == OpCodes.Conv_R4) { l[i].opcode = OpCodes.Call; l[i].operand = AccessTools.Method(typeof(NoiseByNumbers), nameof(Value)); } return l;
        }
        static double Value(ModuleBase m, double x, double y, double z) { int a = (int)x, b = (int)z; return y == 0.0 && a == x && b == z ? m.GetValue(new IntVec3(a, 0, b)) : m.GetValue(x, y, z); }
    }
}

namespace GoneToPlaid
{
    // Smoke and sparks over lava have two lists of tiles. While a map is made, every tile whose ground changes is looked for in both, from the front, and when the map is ready the lists are emptied and made again from
    // the whole map. So until then they don't need to be kept.
    [HarmonyPatch(typeof(LavaFXComponent), "Notify_OnTerrainChanged")]
    static class LavaLater
    {
        public static long passed; static bool Prepare() => PlaidMod.Settings.speedLoadPieces;
        static bool Prefix(LavaFXComponent __instance) { var m = MapGenerator.mapBeingGenerated; if (m == null || !ReferenceEquals(m, __instance.map) || ReferenceEquals(made.Target, m)) return true; passed++; return false; }
        static readonly WeakReference made = new WeakReference(null);
        [HarmonyPatch(typeof(LavaFXComponent), nameof(LavaFXComponent.FinalizeInit))]
        static class Patch_Made { static void Postfix(LavaFXComponent __instance) => made.Target = __instance.map; }
    }
}
