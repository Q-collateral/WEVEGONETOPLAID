using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid.Benchmark
{
    // The map as one row of bytes: one byte per tile with the facts that are asked most. A tile is one number. Each row of the map
    // ends with one null tile, and there is a row of null tiles before the first and after the last row (and one null at the very
    // start): so the 8 tiles around any tile are always the same 8 steps away, whatever the map's size, and a step off the map lands on
    // a null tile, which answers no to everything. Nothing has to be compared with the edges.
    //      up: + (width + 1)     right: + 1     null = 128: not a tile
    // The few places where the game changes one of the facts write the byte anew right after.
    public static unsafe class MapTiles
    {
        public const byte Walk = 1, Hidden = 2, Door = 4, Roof = 8, Thick = 16, Built = 32, Full = 64, Null = 128;
        public static readonly string[] names = { "can be walked on", "hidden", "door", "roof", "thick roof", "something built", "wall or rock", "not a tile" };

        public sealed class Table
        {
            public Map map; public int w, h, row, first; public ulong by; public byte[] keep; public byte* t; public readonly int[] around = new int[8]; public long written, changed; internal PathGrid path;
            public Table(Map m)
            {
                map = m; w = m.Size.x; h = m.Size.z; row = w + 1; first = row + 1; by = w == 1 ? 0 : ulong.MaxValue / (ulong)w + 1; keep = GC.AllocateUninitializedArray<byte>(row * (h + 2) + 1, true); t = (byte*)Unsafe.AsPointer(ref keep[0]); new Span<byte>(keep).Fill(Null);
                for (int i = 0; i < 8; i++) around[i] = GenAdj.AdjacentCells[i].z * row + GenAdj.AdjacentCells[i].x;
            }
            // our number for a tile: from its place, or from the game's number (z * width + x) with one multiplication instead of a division
            [MethodImpl(MethodImplOptions.AggressiveInlining)] public int At(int x, int z) => first + z * row + x;
            [MethodImpl(MethodImplOptions.AggressiveInlining)] public int FromGame(int g) => g + (int)Math.BigMul((ulong)(uint)g, by, out _) + first;
        }
        static readonly List<Table> tables = new List<Table>(); static Table last;
        public static bool On, Installed; public static string Problem = "";
        public static Table Of(Map m) { var l = last; if (l != null && ReferenceEquals(l.map, m)) return l; for (int i = 0; i < tables.Count; i++) if (ReferenceEquals(tables[i].map, m)) return last = tables[i]; return null; }

        // ---------------- what a tile's byte is ----------------
        static byte FactsOf(Table a, int g)
        {
            var m = a.map; int f = 0; if (a.path.WalkableFast(g)) f |= Walk; if (m.fogGrid.IsFogged(g)) f |= Hidden; var r = m.roofGrid.RoofAt(g); if (r != null) f |= r.isThickRoof ? Roof | Thick : Roof;
            var e = m.edificeGrid[g]; if (e != null) { f |= Built; if (e.def.IsDoor) f |= Door; if (e.def.Fillage == FillCategory.Full) f |= Full; } return (byte)f;
        }
        static void Fill(Table a) { int g = 0; for (int z = 0; z < a.h; z++) for (int x = 0, i = a.At(0, z); x < a.w; x++, i++, g++) a.t[i] = FactsOf(a, g); }

        // ---------------- the few places that change one ----------------
        static void One(Map m, IntVec3 c) { if (!On || m == null) return; try { var a = Of(m); if (a == null || (uint)c.x >= (uint)a.w || (uint)c.z >= (uint)a.h) return; byte f = FactsOf(a, c.z * a.w + c.x); ref byte b = ref a.t[a.At(c.x, c.z)]; a.written++; if (b != f) { b = f; a.changed++; } } catch (Exception e) { Fail(e.ToString()); } }
        static void Whole(Map m) { if (!On || m == null) return; try { var a = Of(m); if (a != null) Fill(a); } catch (Exception e) { Fail(e.ToString()); } }
        static readonly AccessTools.FieldRef<FogGrid, Map> fogMap = AccessTools.FieldRefAccess<FogGrid, Map>("map"); static readonly AccessTools.FieldRef<RoofGrid, Map> roofMap = AccessTools.FieldRefAccess<RoofGrid, Map>("map"); static readonly AccessTools.FieldRef<EdificeGrid, Map> edificeMap = AccessTools.FieldRefAccess<EdificeGrid, Map>("map"); static readonly AccessTools.FieldRef<PathGrid, Map> pathMap = AccessTools.FieldRefAccess<PathGrid, Map>("map");
        static void FogOne(FogGrid __instance, IntVec3 __0) => One(fogMap(__instance), __0);
        static void FogAll(FogGrid __instance) => Whole(fogMap(__instance));
        static void FogRect(FogGrid __instance, CellRect __0) { if (!On) return; var m = fogMap(__instance); foreach (var c in __0) One(m, c); }
        static void RoofOne(RoofGrid __instance, IntVec3 __0) => One(roofMap(__instance), __0);
        static void RoofNumber(RoofGrid __instance, int __0) { if (!On) return; var m = roofMap(__instance); if (m != null) One(m, m.cellIndices.IndexToCell(__0)); }
        static void BuiltOne(EdificeGrid __instance, Building __0) { if (!On || __0 == null) return; var m = edificeMap(__instance); foreach (var c in __0.OccupiedRect()) One(m, c); }
        static void PathOne(PathGrid __instance, IntVec3 __0) { if (!On) return; var m = pathMap(__instance); if (m != null && ReferenceEquals(Of(m)?.path, __instance)) One(m, __0); }
        static void MapHere(Map __instance) { if (On) Add(__instance); }
        static void MapGone(Map __0) { var a = __0 == null ? null : Of(__0); if (a != null) { tables.Remove(a); last = null; mapsGone++; } }
        static void Add(Map m) { try { if (Of(m) != null || m.pathing?.Normal?.pathGrid == null) return; var a = new Table(m) { path = m.pathing.Normal.pathGrid }; Fill(a); tables.Add(a); maps++; } catch (Exception e) { Fail(e.ToString()); } }
        static void Fail(string what) { if (Problem != "") return; Problem = what; On = false; tables.Clear(); last = null; PawnTableLog.Line("THE TILES FAILED, the game goes on without them: " + what); Log.Warning("[Gone to Plaid] The tile table is off: " + what); }

        public const string Id = "wevegone.toplaid.maptiles"; public static int maps, mapsGone;
        public static void Install()
        {
            if (Installed) return; Installed = true; var h = new Harmony(Id); HarmonyMethod H(string n) => new HarmonyMethod(typeof(MapTiles), n) { priority = Priority.Last };
            void P(Type t, string n, Type[] a, string to) { var m = AccessTools.DeclaredMethod(t, n, a); if (m == null) { Problem = t.Name + "." + n + " isn't there"; return; } h.Patch(m, postfix: H(to)); }
            try
            {
                P(typeof(FogGrid), "UnfogWorker", null, nameof(FogOne)); P(typeof(FogGrid), "SetAllFogged", null, nameof(FogAll)); P(typeof(FogGrid), "Refog", null, nameof(FogRect));
                P(typeof(RoofGrid), "SetRoof", null, nameof(RoofOne)); P(typeof(RoofGrid), "RemoveRoofUnsafe", null, nameof(RoofNumber)); P(typeof(EdificeGrid), "Register", null, nameof(BuiltOne)); P(typeof(EdificeGrid), "DeRegister", null, nameof(BuiltOne));
                P(typeof(PathGrid), "RecalcuateCellDirect", null, nameof(PathOne)); P(typeof(PathGrid), "RecalculatePerceivedPathCostAt", new[] { typeof(IntVec3), typeof(bool).MakeByRefType() }, nameof(PathOne)); P(typeof(Map), "FinalizeInit", null, nameof(MapHere)); h.Patch(AccessTools.Method(typeof(Game), nameof(Game.DeinitAndRemoveMap)), prefix: new HarmonyMethod(typeof(MapTiles), nameof(MapGone)));
            }
            catch (Exception e) { Problem = (e.InnerException ?? e).Message; }
        }
        public static void Begin() { End(); if (!Installed || Problem != "" || Current.Game == null) return; checks = tilesChecked = wrong = nearChecked = nearWrong = 0; maps = mapsGone = 0; firstWrong = ""; var sw = Stopwatch.StartNew(); On = true; foreach (var m in Find.Maps) Add(m); made = sw.Elapsed.TotalMilliseconds; PawnTableLog.Line($"{maps} maps, {tables.Sum(a => (long)a.w * a.h):N0} tiles written in {made:0.0} ms"); }
        public static void End() { On = false; tables.Clear(); last = null; }

        // ---------------- is every tile what the game says? ----------------
        public static long checks, tilesChecked, wrong, nearChecked, nearWrong; static double made; static string firstWrong = ""; static readonly Random rnd = new Random(77);
        static void Wrong(string w) { if (firstWrong == "") { firstWrong = w; PawnTableLog.Line("THE TILES DIFFER: " + w); } }
        static string Say(byte b) => b == 0 ? "nothing" : string.Join(", ", names.Where((n, i) => (b >> i & 1) != 0));
        public static void Check()
        {
            if (!On) return;
            foreach (var a in tables.ToArray())
            {
                checks++; int g = 0; for (int z = 0; z < a.h; z++) for (int x = 0, i = a.At(0, z); x < a.w; x++, i++, g++) { byte f = FactsOf(a, g); tilesChecked++; if (a.t[i] != f) { wrong++; Wrong($"tile {x}, {z}: table {Say(a.t[i])}; game {Say(f)}"); a.t[i] = f; } if ((g & 1023) == 0 && a.FromGame(g) != i) { nearWrong++; Wrong($"the number of tile {x}, {z}"); } }
                for (int i = 0; i <= a.row; i++) if (a.t[i] != Null || a.t[(a.h + 1) * a.row + i] != Null) { wrong++; Wrong("a null row isn't null"); break; } for (int z = 0; z < a.h; z++) if (a.t[a.At(a.w, z)] != Null) { wrong++; Wrong("a null at the end of row " + z + " isn't null"); break; }
                // the 8 around: some at random, and round the whole edge
                void Near(int x, int z) { int i = a.At(x, z); var c = new IntVec3(x, 0, z); for (int k = 0; k < 8; k++) { var d = c + GenAdj.AdjacentCells[k]; byte f = d.InBounds(a.map) ? FactsOf(a, a.map.cellIndices.CellToIndex(d)) : Null; nearChecked++; if (a.t[i + a.around[k]] != f) { nearWrong++; Wrong($"beside tile {x}, {z}, step {k}: table {Say(a.t[i + a.around[k]])}; game {Say(f)}"); } } }
                for (int k = 0; k < 2000; k++) Near(rnd.Next(a.w), rnd.Next(a.h)); for (int x = 0; x < a.w; x++) { Near(x, 0); Near(x, a.h - 1); } for (int z = 0; z < a.h; z++) { Near(0, z); Near(a.w - 1, z); }
            }
        }

        // ---------------- how fast ----------------
        static string timed = "";
        [MethodImpl(MethodImplOptions.NoInlining)] static int GameWalk8(IntVec3 c, Map m, PathGrid p) { int n = 0; for (int k = 0; k < 8; k++) { var d = c + GenAdj.AdjacentCells[k]; if (d.InBounds(m) && p.WalkableFast(d)) n++; } return n; }
        [MethodImpl(MethodImplOptions.NoInlining)] static int Walk8(byte* p, int r) => (p[-r - 1] & Walk) + (p[-r] & Walk) + (p[-r + 1] & Walk) + (p[-1] & Walk) + (p[1] & Walk) + (p[r - 1] & Walk) + (p[r] & Walk) + (p[r + 1] & Walk);
        [MethodImpl(MethodImplOptions.NoInlining)] static bool GameFour(IntVec3 c, Map m) => c.Walkable(m) && !c.Fogged(m) && !c.Roofed(m) && c.GetEdifice(m) == null;
        [MethodImpl(MethodImplOptions.NoInlining)] static bool Four(byte* p) => (*p & (Walk | Hidden | Roof | Built)) == Walk;
        public static void Time(Map map)
        {
            timed = ""; try
            {
                var a = Of(map); if (!On || a == null) return; const int M = 200000; var cs = new IntVec3[M]; var ns = new int[M]; var r = new Random(6); for (int i = 0; i < M; i++) { cs[i] = new IntVec3(r.Next(a.w), 0, r.Next(a.h)); ns[i] = a.At(cs[i].x, cs[i].z); } var path = a.path; long sink = 0; long t0 = (long)a.t; int row = a.row; bool same = true;
                double B(Func<long> f, int per, out long v) { double b = 1e18; v = 0; for (int k = 0; k < 25; k++) { long t = Stopwatch.GetTimestamp(); v = f(); b = Math.Min(b, (Stopwatch.GetTimestamp() - t) * 1e9 / Stopwatch.Frequency / per); if (k == 8 || k == 14) System.Threading.Thread.Sleep(250); } sink += v; return b; }
                double g1 = B(() => { long s = 0; for (int i = 0; i < M; i++) s += GameWalk8(cs[i], map, path); return s; }, M, out long v1), m1 = B(() => { long s = 0; for (int i = 0; i < M; i++) s += Walk8((byte*)t0 + ns[i], row); return s; }, M, out long w1);
                double g2 = B(() => { long s = 0; for (int i = 0; i < M; i++) if (GameFour(cs[i], map)) s++; return s; }, M, out long v2), m2 = B(() => { long s = 0; for (int i = 0; i < M; i++) if (Four((byte*)t0 + ns[i])) s++; return s; }, M, out long w2);
                // everything that can be walked to over the four sides, from one tile
                var start = map.mapPawns.FreeColonistsSpawned.First().Position; var q = new int[a.w * a.h]; var seen = new bool[a.w * a.h]; var seen2 = GC.AllocateArray<byte>(a.keep.Length, true); var qs = GC.AllocateArray<int>(a.w * a.h, true); int n1 = 0, n2 = 0; double f1 = 1e18, f2 = 1e18;
                for (int k = 0; k < 8; k++)
                {
                    Array.Clear(seen); long t = Stopwatch.GetTimestamp(); int e = 0, h = 0; var ci = map.cellIndices; int s = ci.CellToIndex(start); q[e++] = s; seen[s] = true; while (h < e) { var c = ci.IndexToCell(q[h++]); for (int d = 0; d < 4; d++) { var x = c + GenAdj.CardinalDirections[d]; if (!x.InBounds(map)) continue; int i = ci.CellToIndex(x); if (seen[i] || !path.WalkableFast(i)) continue; seen[i] = true; q[e++] = i; } } n1 = e; f1 = Math.Min(f1, (Stopwatch.GetTimestamp() - t) * 1e3 / Stopwatch.Frequency);
                    Array.Clear(seen2); t = Stopwatch.GetTimestamp(); { byte* b = (byte*)t0, z = (byte*)Unsafe.AsPointer(ref seen2[0]); int* u = (int*)Unsafe.AsPointer(ref qs[0]); int e2 = 0, h2 = 0, i = a.At(start.x, start.z); u[e2++] = i; z[i] = 1; int* st = stackalloc int[4] { row, 1, -row, -1 }; while (h2 < e2) { i = u[h2++]; for (int d = 0; d < 4; d++) { int x = i + st[d]; if ((b[x] & Walk) == 0 || z[x] != 0) continue; z[x] = 1; u[e2++] = x; } } n2 = e2; } f2 = Math.Min(f2, (Stopwatch.GetTimestamp() - t) * 1e3 / Stopwatch.Frequency);
                }
                double up = B(() => { for (int i = 0; i < M; i++) One(map, cs[i]); return 0; }, M, out _); a.written -= 25L * M;
                same = v1 == w1 && v2 == w2 && n1 == n2; int[] have = new int[8]; for (int z = 0; z < a.h; z++) for (int x = 0; x < a.w; x++) { byte b = a.t[a.At(x, z)]; for (int k = 0; k < 7; k++) have[k] += b >> k & 1; }
                timed = $"        how many of the 8 around can be walked on: the game's way {g1:0.0} ns, table {m1:0.0} ns; walkable, seen, no roof and nothing built: {g2:0.0} and {m2:0.0} ns; everything that can be walked to: {f1:0.0} and {f2:0.0} ms ({n1:N0} tiles); writing one tile anew {up:0} ns{(same ? "" : "; ANSWERS DIFFER")}\n        tiles of this map: " + string.Join(", ", names.Take(7).Select((n, i) => $"{n} {have[i]:N0}")) + "\n"; if (sink == 1) timed += " ";
            }
            catch (Exception e) { timed = "        timing failed: " + e.Message + "\n"; }
        }
        // the same map laid out in three ways
        public static string Layouts(Map map) { var a = Of(map); if (a == null) return ""; var open = new byte[a.w * a.h]; int g = 0; for (int z = 0; z < a.h; z++) for (int x = 0; x < a.w; x++) open[g++] = (byte)(a.t[a.At(x, z)] & Walk); return TileLayouts.Run(open, a.w, a.h); }
        public static string Report()
        {
            var sb = new StringBuilder("      THE MAP AS ONE ROW OF BYTES" + (Problem == "" ? "" : "; PROBLEM: " + Problem) + "\n"); foreach (var a in tables) sb.AppendLine($"        {a.w} x {a.h}: {a.keep.Length / 1e6:0.00} MB, a step up is {a.row}; a tile looked at again {a.written:N0} times, {a.changed:N0} of them changed");
            sb.AppendLine($"        written in {made:0.0} ms; maps {maps}, gone again {mapsGone}; compared with the game: {checks:N0} times every tile ({tilesChecked:N0} tiles), wrong {wrong}; {nearChecked:N0} neighbours, wrong {nearWrong}{(firstWrong == "" ? "" : " (first: " + firstWrong + ")")}"); return sb.ToString() + timed;
        }
    }
}
