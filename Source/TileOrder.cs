using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace GoneToPlaid
{
    // Weather, new plants and gas go through all tiles of a map in random order, a few each tick. The game shuffles the tiles once and keeps the whole
    // list for as long as the map lives: 12 bytes a tile, 108 MB on a 3000 x 3000 map. Here the tile that comes as number N is worked out from N and the
    // seed, a few steps that could all be undone, so that every tile comes exactly once. Eight at a time, the next few hundred ahead. The whole list is only made if somebody asks for the whole list, and thrown away when the map is ready.
    public static unsafe class TileOrder
    {
        public static bool Off; public static long asked, worked, listsMade, listsDropped, bytesSaved, droppedInPlay; public static string madeBy = ""; const int Ahead = 256;
        sealed class Strip { public int from = -1, n; public int[] tile = new int[Ahead]; }
        public sealed class Order
        {
            internal int n, w, h, dropped = int.MinValue; readonly uint[] key = new uint[Rounds]; const int Rounds = 4; const uint M1 = 0x9E3779B1u, M2 = 0x85EBCA77u; readonly Strip[] strips = { new Strip(), new Strip(), new Strip(), new Strip(), new Strip(), new Strip() }; int last, turn, single = -2; readonly int run;
            // run: up to eight tiles that lie side by side in a row come one after the other (the rows are moved by an amount that is the same for eight columns). Everything the game keeps for a tile lies in rows, so eight tiles share a piece of memory
            // instead of waiting for eight. Every tile still comes once in each round. The list for making a map (GetAll) keeps single tiles, so that the same seed gives the same map as before.
            public Order(int width, int height, int seed, bool runs = true)
            {
                run = runs ? 3 : 0;
                w = width; h = height; n = w * h; uint x = (uint)seed; for (int r = 0; r < Rounds; r++) { x += 0x9E3779B9u; uint z = x; z = (z ^ z >> 16) * 0x85EBCA6Bu; z = (z ^ z >> 13) * 0xC2B2AE35u; key[r] = z ^ z >> 16; }
            }
            // The number is taken as a tile (x, z). In turn the column moves by an amount that depends on the row, and the row by one that depends on the column: each such step can be undone, so no
            // two numbers end on the same tile. What comes out is x and z in one number (z in the upper half).
            static uint Shift(uint v, uint k, uint size) { uint a = (v + k) * M1; a ^= a >> 15; a *= M2; return (a >> 16) * size >> 16; }
            public int One(int i) { uint x = (uint)(i % w), z = (uint)(i / w); for (int r = 0; r < Rounds; r += 2) { x += Shift(z, key[r], (uint)w); if (x >= (uint)w) x -= (uint)w; z += Shift(x >> run, key[r + 1], (uint)h); if (z >= (uint)h) z -= (uint)h; } return (int)(x | z << 16); }
            // the other way round: as which number the tile (x, z) comes
            public int Number(int tx, int tz) { uint x = (uint)tx, z = (uint)tz; for (int r = Rounds - 2; r >= 0; r -= 2) { uint a = Shift(x >> run, key[r + 1], (uint)h); z = z >= a ? z - a : z + (uint)h - a; a = Shift(z, key[r], (uint)w); x = x >= a ? x - a : x + (uint)w - a; } return (int)(z * (uint)w + x); }
            [MethodImpl(MethodImplOptions.AggressiveOptimization)] public void Some(int from, int count, int* to)
            {
                int i = 0; if (Vector256.IsHardwareAccelerated && w >= 8)
                {
                    var W = Vector256.Create((uint)w); var H = Vector256.Create((uint)h); var m1 = Vector256.Create(M1); var m2 = Vector256.Create(M2); var X = Vector256.Create((uint)(from % w)) + Vector256.Create(0u, 1, 2, 3, 4, 5, 6, 7); var Z = Vector256.Create((uint)(from / w)); var eight = Vector256.Create(8u); var over = Vector256.GreaterThanOrEqual(X, W); X -= over & W; Z -= over;
var k0 = Vector256.Create(key[0]); var k1 = Vector256.Create(key[1]); var k2 = Vector256.Create(key[2]); var k3 = Vector256.Create(key[3]);
                    for (; i + 16 <= count; i += 16)      // (two times eight side by side: each waits for its own multiplications)
                    {
                        Vector256<uint> x1 = X, z1 = Z, a1, a2; X += eight; over = Vector256.GreaterThanOrEqual(X, W); X -= over & W; Z -= over; Vector256<uint> x2 = X, z2 = Z; X += eight; over = Vector256.GreaterThanOrEqual(X, W); X -= over & W; Z -= over; 
                        a1 = (z1 + k0) * m1; a1 ^= Vector256.ShiftRightLogical(a1, 15); a1 *= m2; x1 += Vector256.ShiftRightLogical(Vector256.ShiftRightLogical(a1, 16) * W, 16); x1 = Vector256.Min(x1, x1 - W); a2 = (z2 + k0) * m1; a2 ^= Vector256.ShiftRightLogical(a2, 15); a2 *= m2; x2 += Vector256.ShiftRightLogical(Vector256.ShiftRightLogical(a2, 16) * W, 16); x2 = Vector256.Min(x2, x2 - W); 
                        a1 = (Vector256.ShiftRightLogical(x1, run) + k1) * m1; a1 ^= Vector256.ShiftRightLogical(a1, 15); a1 *= m2; z1 += Vector256.ShiftRightLogical(Vector256.ShiftRightLogical(a1, 16) * H, 16); z1 = Vector256.Min(z1, z1 - H); a2 = (Vector256.ShiftRightLogical(x2, run) + k1) * m1; a2 ^= Vector256.ShiftRightLogical(a2, 15); a2 *= m2; z2 += Vector256.ShiftRightLogical(Vector256.ShiftRightLogical(a2, 16) * H, 16); z2 = Vector256.Min(z2, z2 - H); 
                        a1 = (z1 + k2) * m1; a1 ^= Vector256.ShiftRightLogical(a1, 15); a1 *= m2; x1 += Vector256.ShiftRightLogical(Vector256.ShiftRightLogical(a1, 16) * W, 16); x1 = Vector256.Min(x1, x1 - W); a2 = (z2 + k2) * m1; a2 ^= Vector256.ShiftRightLogical(a2, 15); a2 *= m2; x2 += Vector256.ShiftRightLogical(Vector256.ShiftRightLogical(a2, 16) * W, 16); x2 = Vector256.Min(x2, x2 - W); 
                        a1 = (Vector256.ShiftRightLogical(x1, run) + k3) * m1; a1 ^= Vector256.ShiftRightLogical(a1, 15); a1 *= m2; z1 += Vector256.ShiftRightLogical(Vector256.ShiftRightLogical(a1, 16) * H, 16); z1 = Vector256.Min(z1, z1 - H); a2 = (Vector256.ShiftRightLogical(x2, run) + k3) * m1; a2 ^= Vector256.ShiftRightLogical(a2, 15); a2 *= m2; z2 += Vector256.ShiftRightLogical(Vector256.ShiftRightLogical(a2, 16) * H, 16); z2 = Vector256.Min(z2, z2 - H); 
                        (x1 | Vector256.ShiftLeft(z1, 16)).AsInt32().Store(to + i); (x2 | Vector256.ShiftLeft(z2, 16)).AsInt32().Store(to + i + 8);
                    }
                }
                for (; i < count; i++) to[i] = One(from + i);
            }
            // the tile that comes as number i
            public int At(int i)
            {
                asked++; var s = strips[last]; if ((uint)(i - s.from) < (uint)s.n) return s.tile[i - s.from]; for (int k = 0; k < strips.Length; k++) { s = strips[k]; if ((uint)(i - s.from) < (uint)s.n) { last = k; return s.tile[i - s.from]; } }
                if (i != single + 1 && i != 0) { bool goesOn = false; for (int k = 0; k < strips.Length && !goesOn; k++) goesOn = strips[k].n > 0 && strips[k].from + strips[k].n == i; if (!goesOn) { single = i; worked++; return One(i); } } single = -2; Fill(i, Ahead); return strips[last].tile[0];
            }
            void Fill(int from, int count) { count = Math.Min(count, n - from); if (count <= 0) return; turn = (turn + 1) % strips.Length; var s = strips[last = turn]; if (s.tile.Length < count) s.tile = new int[count]; s.from = from; s.n = count; worked += count; fixed (int* p = s.tile) Some(from, count, p); }
            // the next `count` tiles from number `from` on (at the end it begins again), as two pieces
            public void Next(int from, int count, out int[] a, out int a0, out int an, out int[] b, out int bn)
            {
                if (from >= n) from = 0; int one = Math.Min(count, n - from); var s = strips[last]; if (!(from >= s.from && from + one <= s.from + s.n)) { Fill(from, one); s = strips[last]; } a = s.tile; a0 = from - s.from; an = one; b = null; bn = 0; if (one < count) { bn = Math.Min(count - one, n); Fill(0, bn); b = strips[last].tile; }
            }
        }

        static readonly ConditionalWeakTable<MapCellsInRandomOrder, Order> orders = new ConditionalWeakTable<MapCellsInRandomOrder, Order>(); static MapCellsInRandomOrder lastFor; static Order lastOrder;
        public static Order Of(MapCellsInRandomOrder o)
        {
            if (ReferenceEquals(o, lastFor)) return lastOrder; if (!orders.TryGetValue(o, out var x)) { var m = o.map; x = new Order(m.Size.x, m.Size.z, Seed(m)); orders.Add(o, x); bytesSaved += m.Area * 12L; } lastFor = o; lastOrder = x; return x;
        }
        public static void Forget() { lastFor = null; lastOrder = null; Patch_Gas.order = null; GasFast.Forget(); TurretFloors.Forget(); TurretsWait.Forget(); }
        static int Seed(Map m) => Find.World.info.Seed ^ m.Tile.GetHashCode();
        static bool looked, others; public static bool On { get { if (Off || !(PlaidMod.Settings?.speedMaking ?? false)) return false; if (!looked) { looked = true; foreach (var n in new[] { "Get", "GetAll", "CreateListIfShould" }) others |= Optimizations.OthersPatch(AccessTools.Method(typeof(MapCellsInRandomOrder), n), ModCompat.For.Order); } return !others; } }
        internal static bool Fits(Map m) => m.Size.y == 1 && m.Size.x < 65536 && m.Size.z < 65536;
        static bool Main => Environment.CurrentManagedThreadId == SpeedCaches.mainThread;
        static IntVec3 Tile(MapCellsInRandomOrder o, int i) { if (!Main) { var y = orders.TryGetValue(o, out var k) ? k : null; if (y == null) lock (orders) y = Of(o); return At(y.One(i)); } var x = Of(o); return At(x.At(i)); }
        static IntVec3 At(int t) => new IntVec3(t & 0xffff, 0, t >>> 16);

        // Somebody asked for the whole list during play (a quest that looks for a clear area, a landform's list of open tiles). It would stay for as long as the map lives, 12 bytes a tile, 325 MB on a map of 1300 x 20,832. Whoever has it keeps
        // it as long as he needs it; the map lets go of it, once a day at most, so that somebody who asks again and again doesn't have it made each time. (Until 30 December gas and weather took the game's own way as long as there was one: gas
        // alone 26 ms a tick on that map.)
        internal static void LetGo(Map m)
        {
            var o = m.cellsInRandomOrder; if (o == null || o.randomizedCells == null || !On || !Fits(m) || Current.ProgramState != ProgramState.Playing || ReferenceEquals(m, MapGenerator.mapBeingGenerated)) return;
            var x = Of(o); int t = GenTicks.TicksGame; if (x.dropped != int.MinValue && t >= x.dropped && t - x.dropped < 60000) return; x.dropped = t; o.randomizedCells = null; droppedInPlay++;
        }
        static void Who() { try { if (madeBy != "" || Current.ProgramState != ProgramState.Playing || MapGenerator.mapBeingGenerated != null) return; var l = new List<string>(); foreach (var f in new System.Diagnostics.StackTrace(2, false).GetFrames()) { var m = f.GetMethod(); var t = m?.DeclaringType; if (t == null || t == typeof(MapCellsInRandomOrder) || t.Namespace == "GoneToPlaid" || t.Namespace == "HarmonyLib") continue; l.Add(t.Name + "." + m.Name); if (l.Count == 4) break; } madeBy = l.Count == 0 ? "somebody" : string.Join(" < ", l); Log.Message("[Gone to Plaid] The whole random order of a map's tiles was asked for during play (" + madeBy + "); it is let go of again."); } catch { madeBy = "somebody"; } }

        [HarmonyPatch(typeof(MapCellsInRandomOrder), nameof(MapCellsInRandomOrder.Get))]
        static class Patch_Get { static bool Prefix(MapCellsInRandomOrder __instance, int __0, ref IntVec3 __result) { if (!On || !Fits(__instance.map)) return true; if ((uint)__0 >= (uint)__instance.map.Area) return true; __result = Tile(__instance, __0); return false; } }
        [HarmonyPatch(typeof(MapCellsInRandomOrder), nameof(MapCellsInRandomOrder.CreateListIfShould))]
        static class Patch_List
        {
            static bool Prefix(MapCellsInRandomOrder __instance)
            {
                if (__instance.randomizedCells != null || !On || !Fits(__instance.map)) return true; Who(); var x = Of(__instance); int n = x.n; var l = new List<IntVec3>(n); System.Runtime.InteropServices.CollectionsMarshal.SetCount(l, n);
                var plain = new Order(x.w, x.h, Seed(__instance.map), false);
                WorkScheduler.For(n, 16384, (a, b) => { int* t = stackalloc int[256]; var to = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(l); for (int i = a; i < b; i += 256) { int c = Math.Min(256, b - i); plain.Some(i, c, t); for (int k = 0; k < c; k++) to[i + k] = At(t[k]); } }); __instance.randomizedCells = l; listsMade++; return false;
            }
        }
        // the map is ready: the whole list isn't needed any more
        [HarmonyPatch(typeof(Map), nameof(Map.FinalizeInit))]
        static class Patch_Ready { static void Postfix(Map __instance) { var o = __instance?.cellsInRandomOrder; if (o == null || !On || o.randomizedCells == null || !Fits(__instance)) return; o.randomizedCells = null; listsDropped++; } }

        // gas takes the whole list, but only looks at a few of its tiles
        [HarmonyPatch(typeof(GasGrid), nameof(GasGrid.Tick))]
        static class Patch_Gas
        {
            internal static MapCellsInRandomOrder order; static readonly List<IntVec3> nothing = new List<IntVec3>();
            static List<IntVec3> All(MapCellsInRandomOrder o) { if (!On || !Fits(o.map)) { order = null; return o.GetAll(); } order = o; return nothing; }
            static IntVec3 One(List<IntVec3> l, int i) => order == null || !ReferenceEquals(l, nothing) ? l[i] : Tile(order, i);
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = new List<CodeInstruction>(code); int a = 0, b = 0; foreach (var c in l) { if (!(c.operand is MethodInfo m)) continue; if (m.DeclaringType == typeof(MapCellsInRandomOrder) && m.Name == "GetAll") a++; else if (m.DeclaringType == typeof(List<IntVec3>) && m.Name == "get_Item") b++; }
                if (a != 1 || b != 2) { Log.Warning("[Gone to Plaid] GasGrid.Tick looks different in this game version; left unchanged."); return l; } foreach (var c in l) { if (!(c.operand is MethodInfo m)) continue; string to = m.DeclaringType == typeof(MapCellsInRandomOrder) && m.Name == "GetAll" ? nameof(All) : m.DeclaringType == typeof(List<IntVec3>) && m.Name == "get_Item" ? nameof(One) : null; if (to != null) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(Patch_Gas), to); } } return l;
            }
        }
        public static void Zero() { asked = worked = listsMade = listsDropped = 0; }
        public static string Report() => $"random order of the tiles: {asked:N0} asked for, {worked:N0} worked out; whole lists made {listsMade}, thrown away {listsDropped}, let go of during play {droppedInPlay}{(madeBy == "" ? "" : " (" + madeBy + ")")}; memory not needed {bytesSaved / 1048576.0:0.0} MB";
    }
}
