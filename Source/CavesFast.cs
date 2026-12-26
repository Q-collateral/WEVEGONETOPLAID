using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Unity.Collections;
using Verse;
using Verse.Noise;

namespace GoneToPlaid
{
    // One table for a piece of map that belongs together (a mountain, a cave, a lake): its tiles in a row, as the game made it, and one bit for each
    // tile of the map that says whether it is in the row. The bits are only made anew when the row has changed since.
    public static class TileTable
    {
        static class Peek<T> { [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")] public static extern ref int Version(List<T> l); }
        static ulong[] bits = Array.Empty<ulong>(); static int w, h, size, lo, hi = -1, version; static List<IntVec3> of; static List<IntVec3> edge; static int edgeFor; public static long made, reused;
        internal static int Width => w;
        public static void Drop() { of = null; edge = null; bits = Array.Empty<ulong>(); hi = -1; w = h = size = 0; }
        // the bits of this row of tiles
        public static void For(List<IntVec3> l, Map m)
        {
            int v = Peek<IntVec3>.Version(l); var s = m.Size; if (ReferenceEquals(of, l) && v == version && s.x == w && s.z == h) { reused++; return; } made++;
            if (s.x != w || s.z != h) { w = s.x; h = s.z; size = w * h; bits = new ulong[(size >> 6) + 1]; } else if (hi >= lo) Array.Clear(bits, lo, hi - lo + 1);
            lo = int.MaxValue; hi = -1; of = l; version = v; edge = null; var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(l); var b = bits;
            for (int k = 0; k < span.Length; k++) { ref var c = ref span[k]; int i = c.z * w + c.x, q = i >> 6; b[q] |= 1UL << (i & 63); if (q < lo) lo = q; if (q > hi) hi = q; }
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool Has(int x, int z) { if ((uint)x >= (uint)w || (uint)z >= (uint)h) return false; int i = z * w + x; return (bits[i >> 6] >> (i & 63) & 1) != 0; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool Has(IntVec3 c) => Has(c.x, c.z);
        static bool AtEdge(in IntVec3 c) => !Has(c.x, c.z + 1) || !Has(c.x + 1, c.z) || !Has(c.x, c.z - 1) || !Has(c.x - 1, c.z);
        // those of the row that have a side to the outside and lie three or more tiles from the edge of the map, in the order of the row
        public static List<IntVec3> Edge(List<IntVec3> l, Map m, int away)
        {
            For(l, m); if (edge != null && edgeFor == away) return edge; var e = new List<IntVec3>(); foreach (ref readonly var c in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(l)) if (Math.Min(Math.Min(c.x, c.z), Math.Min(w - c.x - 1, h - c.z - 1)) >= away && AtEdge(c)) e.Add(c);
            edge = e; edgeFor = away; return e;
        }

        // ---- the game's flood (tile by tile outwards, over the sides, in its order), level by level with bits instead of sets and numbers for every tile
        static ulong[] seen = Array.Empty<ulong>(); static readonly List<int> now = new List<int>(), next = new List<int>();
        static void Clean(int n) { if (seen.Length != (n >> 6) + 1) seen = new ulong[(n >> 6) + 1]; else Array.Clear(seen); now.Clear(); next.Clear(); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static bool See(int i) { ref ulong q = ref seen[i >> 6]; ulong b = 1UL << (i & 63); if ((q & b) != 0) return false; q |= b; return true; }
        internal static void Done() { seen = Array.Empty<ulong>(); now.Clear(); now.TrimExcess(); next.Clear(); next.TrimExcess(); }

        // every tile that is fewer than count steps from the outside goes away
        public static void Erode(List<IntVec3> l, int count, Map m, Predicate<IntVec3> also)
        {
            if (count <= 0) return; For(l, m); int W = w, H = h; Clean(size); var dirs = GenAdj.CardinalDirectionsAround; foreach (ref readonly var c in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(l)) if (AtEdge(c)) { int i = c.z * W + c.x; See(i); now.Add(i); }
            if (now.Count == 0) return; var rest = new List<IntVec3>(); List<int> a = now, b = next; int level = 0;
            while (a.Count > 0)
            {
                for (int k = 0; k < a.Count; k++)
                {
                    int i = a[k], z = i / W, x = i - z * W; if (level >= count) rest.Add(new IntVec3(x, 0, z));
                    for (int d = 0; d < 4; d++) { int nx = x + dirs[d].x, nz = z + dirs[d].z; if (!Has(nx, nz)) continue; int j = nz * W + nx; if ((seen[j >> 6] >> (j & 63) & 1) != 0 || also != null && !also(new IntVec3(nx, 0, nz))) continue; See(j); b.Add(j); }
                }
                a.Clear(); (a, b) = (b, a); level++;
            }
            l.Clear(); l.AddRange(rest);
        }
        // every tile up to count steps away comes to it
        public static void Dilate(List<IntVec3> l, int count, Map m, Predicate<IntVec3> also)
        {
            if (count <= 0) return; var s = m.Size; int W = s.x, H = s.z; Clean(W * H); var dirs = GenAdj.CardinalDirectionsAround; int first = l.Count; foreach (ref readonly var c in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(l)) See(c.z * W + c.x); List<int> a = now, b = next;
            void Around(int x, int z, List<int> to) { for (int d = 0; d < 4; d++) { int nx = x + dirs[d].x, nz = z + dirs[d].z; if ((uint)nx >= (uint)W || (uint)nz >= (uint)H) continue; int j = nz * W + nx; if ((seen[j >> 6] >> (j & 63) & 1) != 0 || also != null && !also(new IntVec3(nx, 0, nz))) continue; See(j); to.Add(j); } }
            for (int k = 0; k < first; k++) { var c = l[k]; Around(c.x, c.z, a); }
            for (int level = 1; level <= count && a.Count > 0; level++) { for (int k = 0; k < a.Count; k++) { int i = a[k], z = i / W, x = i - z * W; l.Add(new IntVec3(x, 0, z)); if (level < count) Around(x, z, b); } a.Clear(); (a, b) = (b, a); }
            now.Clear(); next.Clear();
        }
        // everything that hangs together with this tile, in the game's order
        internal static void Flood(int root, List<IntVec3> into, ulong[] may, int W, int H, BoolGrid visited)
        {
            var dirs = GenAdj.CardinalDirectionsAround; List<int> a = now, b = next; a.Clear(); b.Clear(); a.Add(root); may[root >> 6] &= ~(1UL << (root & 63));
            while (a.Count > 0)
            {
                for (int k = 0; k < a.Count; k++) { int i = a[k], z = i / W, x = i - z * W; visited?.Set(i, true); into.Add(new IntVec3(x, 0, z)); for (int d = 0; d < 4; d++) { int nx = x + dirs[d].x, nz = z + dirs[d].z; if ((uint)nx >= (uint)W || (uint)nz >= (uint)H) continue; int j = nz * W + nx; ref ulong q = ref may[j >> 6]; ulong t = 1UL << (j & 63); if ((q & t) == 0) continue; q &= ~t; b.Add(j); } }
                a.Clear(); (a, b) = (b, a);
            }
        }
        // pieces that are too small, or less than a twentieth of the whole, are taken out; the order of the others stays
        internal static void NoSmallPieces(List<IntVec3> l, Map m, int least)
        {
            For(l, m); int W = w, H = h; var left = (ulong[])bits.Clone(); ulong[] gone = null; var piece = new List<IntVec3>(); int all = l.Count; foreach (ref readonly var c in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(l)) { int i = c.z * W + c.x; if ((left[i >> 6] >> (i & 63) & 1) == 0) continue; piece.Clear(); Flood(i, piece, left, W, H, null); if (piece.Count >= least && (float)piece.Count >= 0.05f * (float)all) continue; gone ??= new ulong[left.Length]; foreach (var p in piece) { int j = p.z * W + p.x; gone[j >> 6] |= 1UL << (j & 63); } }
            if (gone != null) l.RemoveAll(c => { int i = c.z * W + c.x; return (gone[i >> 6] >> (i & 63) & 1) != 0; });
        }
    }

    // Digging caves. For each try to find a good place for a tunnel, and for each step of looking how far it is to the outside, the game copies every
    // tile of the whole mountain into a set of its own (about 90 times for each open tunnel). Here the mountain has one table for all of it.
    // What is drawn by lot, where the tunnels go and how wide they are is the game's.
    public static class CavesFast
    {
        public static long groups, tunnels; public static double ms; static bool Wanted => PlaidMod.Settings?.speedLoadPieces ?? true; internal static bool Off => Making.Off;
        public static void Zero() { groups = tunnels = 0; ms = 0; TileTable.made = TileTable.reused = 0; }
        public static string Report() => tunnels == 0 && groups == 0 ? "caves: none" : $"caves: {groups:N0} mountains, {tunnels:N0} tunnels, {ms:0} ms; tables of tiles made {TileTable.made:N0}, used again {TileTable.reused:N0}";
        static Map M => MapGenerator.mapBeingGenerated;

        [HarmonyPatch(typeof(MapGenCavesUtility), nameof(MapGenCavesUtility.GenerateCaves))]
        static class Patch_All
        {
            static bool Prepare() => Wanted;
            static bool Prefix(Map map, BoolGrid visited, List<IntVec3> group, ModuleBase directionNoise, MapGenCavesUtility.CaveGenParms parms, Predicate<IntVec3> isRock)
            {
                // (a mod's own idea of what is rock could change while tunnels are dug: then the game's way)
                if (Off || map.Size.y != 1 || isRock.Method.Module.Assembly != typeof(Map).Assembly || visited.TrueCount != 0) return true; var sw = Stopwatch.StartNew(); int W = map.Size.x, H = map.Size.z, n = W * H; var rock = new ulong[(n >> 6) + 1];
                for (int z = 0, i = 0; z < H; z++) for (int x = 0; x < W; x++, i++) if (isRock(new IntVec3(x, 0, z))) rock[i >> 6] |= 1UL << (i & 63);
                for (int q = 0; q < rock.Length; q++) while (rock[q] != 0)
                {
                    int i = (q << 6) + System.Numerics.BitOperations.TrailingZeroCount(rock[q]); group.Clear(); TileTable.Flood(i, group, rock, W, H, visited); groups++; MapGenCavesUtility.Trim(group, map); MapGenCavesUtility.RemoveSmallDisconnectedSubGroups(group, map, parms);
                    if (group.Count < parms.minRocksToGenerateAnyTunnel) continue; MapGenCavesUtility.DoOpenTunnels(group, map, directionNoise, parms, isRock); MapGenCavesUtility.DoClosedTunnels(group, map, directionNoise, parms, isRock);
                }
                ms += sw.Elapsed.TotalMilliseconds; return false;
            }
            static void Finalizer() { TileTable.Drop(); TileTable.Done(); }
        }
        [HarmonyPatch(typeof(MapGenCavesUtility), nameof(MapGenCavesUtility.RemoveSmallDisconnectedSubGroups))]
        static class Patch_Small { static bool Prepare() => Wanted; static bool Prefix(List<IntVec3> group, Map map, MapGenCavesUtility.CaveGenParms parms) { if (Off || map.Size.y != 1) return true; TileTable.NoSmallPieces(group, map, parms.minRocksToGenerateAnyTunnel); return false; } }
        [HarmonyPatch(typeof(MapGenCavesUtility), nameof(MapGenCavesUtility.FindRandomEdgeCellForTunnel))]
        static class Patch_Start
        {
            static bool Prepare() => Wanted;
            static bool Prefix(List<IntVec3> group, Map map, ref IntVec3 __result)
            {
                if (Off || map.Size.y != 1) return true; var caves = MapGenerator.Caves; var t = MapGenCavesUtility.tmpCells; t.Clear(); foreach (var c in TileTable.Edge(group, map, 3)) if (!(caves[c] > 0f)) t.Add(c);
                if (t.Count == 0) { Log.Warning("Could not find any valid edge cell."); __result = group.RandomElement(); } else __result = t.RandomElement(); return false;
            }
        }
        [HarmonyPatch(typeof(MapGenCavesUtility), nameof(MapGenCavesUtility.GetDistToNonRock), typeof(IntVec3), typeof(List<IntVec3>), typeof(IntVec3), typeof(int))]
        static class Patch_Straight { static bool Prepare() => Wanted; static bool Prefix(IntVec3 from, List<IntVec3> group, IntVec3 offset, int maxDist, ref int __result) { var m = M; if (Off || m == null || m.Size.y != 1) return true; TileTable.For(group, m); __result = maxDist; for (int i = 0; i <= maxDist; i++) if (!TileTable.Has(from + offset * i)) { __result = i; break; } return false; } }
        [HarmonyPatch(typeof(MapGenCavesUtility), nameof(MapGenCavesUtility.GetDistToNonRock), typeof(IntVec3), typeof(List<IntVec3>), typeof(float), typeof(int))]
        static class Patch_Slanted { static bool Prepare() => Wanted; static bool Prefix(IntVec3 from, List<IntVec3> group, float dir, int maxDist, ref int __result) { var m = M; if (Off || m == null || m.Size.y != 1) return true; TileTable.For(group, m); var v = Vector3Utility.FromAngleFlat(dir); __result = maxDist; for (int i = 0; i <= maxDist; i++) if (!TileTable.Has((from.ToVector3Shifted() + v * (float)i).ToIntVec3())) { __result = i; break; } return false; } }
        [HarmonyPatch(typeof(MapGenCavesUtility), nameof(MapGenCavesUtility.GetDistToCave))]
        static class Patch_Near
        {
            static bool Prepare() => Wanted;
            static bool Prefix(IntVec3 cell, List<IntVec3> group, Map map, float maxDist, bool treatOpenSpaceAsCave, ref float __result)
            {
                if (Off || map.Size.y != 1) return true; TileTable.For(group, map); var caves = MapGenerator.Caves; int n = GenRadial.NumCellsInRadius(maxDist); var ring = GenRadial.RadialPattern; __result = maxDist;
                for (int i = 0; i < n; i++) { var c = cell + ring[i]; if (treatOpenSpaceAsCave && !TileTable.Has(c) || c.InBounds(map) && caves[c] > 0f) { __result = cell.DistanceTo(c); break; } } return false;
            }
        }
        // digging itself stays the game's; it only asks the table instead of a copy
        [HarmonyPatch(typeof(MapGenCavesUtility), nameof(MapGenCavesUtility.Dig))]
        static class Patch_Dig
        {
            static bool Prepare() => Wanted; static void Prefix() { tunnels++; }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var ask = AccessTools.Method(typeof(HashSet<IntVec3>), "Contains", new[] { typeof(IntVec3) }); int fills = 0, asks = 0;
                foreach (var c in code)
                {
                    if (c.Calls(ask)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(Patch_Dig), nameof(Has)); asks++; }
                    else if ((c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt) && c.operand is MethodInfo m && m.Name == "AddRange" && m.DeclaringType == typeof(GenCollection) && m.IsGenericMethod && m.GetGenericArguments()[0] == typeof(IntVec3)) { c.operand = AccessTools.Method(typeof(Patch_Dig), nameof(Fill)); fills++; }
                    yield return c;
                }
                if (fills != 1 || asks != 3) throw new Exception($"digging caves looks different than expected ({fills} copies, {asks} questions)");
            }
            static bool mine; // (the set that stands for the mountain stays empty)
            static void Fill(HashSet<IntVec3> set, IEnumerable<IntVec3> from) { var m = M; if (!Off && m != null && m.Size.y == 1 && ReferenceEquals(set, MapGenCavesUtility.tmpGroupSet) && from is List<IntVec3> l) { TileTable.For(l, m); mine = true; return; } mine = false; foreach (var c in from) set.Add(c); }
            static bool Has(HashSet<IntVec3> set, IntVec3 c) => mine && ReferenceEquals(set, MapGenCavesUtility.tmpGroupSet) ? TileTable.Has(c) : set.Contains(c);
        }
        // making a piece of map smaller and larger tile by tile (caves, hives in caves)
        [HarmonyPatch(typeof(GenMorphology), nameof(GenMorphology.Erode))]
        static class Patch_Less { static bool Prepare() => Wanted; static bool Prefix(List<IntVec3> cells, int count, Map map, Predicate<IntVec3> extraPredicate) { if (Off || map.Size.y != 1) return true; TileTable.Erode(cells, count, map, extraPredicate); return false; } }
        [HarmonyPatch(typeof(GenMorphology), nameof(GenMorphology.Dilate))]
        static class Patch_More { static bool Prepare() => Wanted; static bool Prefix(List<IntVec3> cells, int count, Map map, Predicate<IntVec3> extraPredicate) { if (Off || map.Size.y != 1) return true; TileTable.Dilate(cells, count, map, extraPredicate); return false; } }

        // A lake of lava: only the largest piece of land that reaches the edge of the map stays, everything else sinks. The game puts every tile of land into two sets for that.
        [HarmonyPatch(typeof(TileMutatorWorker_LavaLake), nameof(TileMutatorWorker_LavaLake.GeneratePostTerrain))]
        static class Patch_Lava
        {
            static bool Prepare() => Wanted;
            [HarmonyReversePatch, HarmonyPatch(typeof(TileMutatorWorker_Lake), nameof(TileMutatorWorker_Lake.GeneratePostTerrain))] static void Lake(TileMutatorWorker_Lake instance, Map map) => throw new NotImplementedException();
            static bool Prefix(TileMutatorWorker_LavaLake __instance, Map map)
            {
                if (Off || map.Size.y != 1) return true; Lake(__instance, map); var sw = Stopwatch.StartNew(); int W = map.Size.x, H = map.Size.z, n = W * H; var t = map.terrainGrid; var lava = TerrainDefOf.LavaDeep; var land = new ulong[(n >> 6) + 1]; for (int i = 0; i < n; i++) if (!ReferenceEquals(t.TerrainAt(i), lava)) land[i >> 6] |= 1UL << (i & 63);
                var main = new List<IntVec3>(); var piece = new List<IntVec3>(); for (int q = 0; q < land.Length; q++) while (land[q] != 0)
                {
                    piece.Clear(); TileTable.Flood((q << 6) + System.Numerics.BitOperations.TrailingZeroCount(land[q]), piece, land, W, H, null); bool edge = false; foreach (var c in piece) if (c.x == 0 || c.z == 0 || c.x == W - 1 || c.z == H - 1) { edge = true; break; }
                    if (!edge || piece.Count < main.Count) foreach (var c in piece) t.SetTerrain(c, lava); else if (piece.Count > main.Count) { foreach (var c in main) t.SetTerrain(c, lava); (main, piece) = (piece, main); }
                }
                TileTable.Done(); ms += sw.Elapsed.TotalMilliseconds; return false;
            }
        }
    }
}
