// Levels on top of each other (As above, So below II). All floors are strips of one map, one above the other in z, so "how far is it" can't be answered with a straight line: somebody walks to the
// stairs, up or down, and on from there. Here that way is known for every pair of stairs, so a search can ask for the real way to thousands of things:
//   - the floors' connected areas are filled row by row instead of tile by tile, and only on the floors where something changed (the levels mod starts all of them over after every change),
//   - how far two stairs on the same floor really are from each other (walked once, for whoever sets out) is kept as long as nothing changes on that floor,
//   - from the place somebody stands: how far it is to where each staircase comes out. The way to a thing is then the shortest of "to the staircase's end + straight on from there".
// The numbers are those of the levels mod's own trip estimate (ABWormhole.TryEstimateTrip), which most searches there don't use because it takes too long to ask for every thing.
using System;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    public static class Floors
    {
        public static bool On, Installed; public static string Problem = ""; public const string Id = "wevegone.toplaid.floors"; const BindingFlags A = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        public static long filled, spared, checkedFills, wrongFills, walks, walksKept, rows, searches, trips, tripsChecked, tripsWrong, joined; public static string firstWrong = "";
        static bool Main => System.Threading.Thread.CurrentThread.ManagedThreadId == SpeedCaches.mainThread;

        // ================================================================ the levels mod's own functions
        static Type tBands, tComps, tHole, tPair, tBandMap, tData;
        static Func<Map, object> compOf; static Func<int> version; static Func<Map, IntVec3, bool, int> componentOf; static Func<Pawn, bool> cares; static Func<Building_Door, Building_Door, float> crossing; static Func<Map, Building_Door, Building_Door, bool, float> walkEdge; static Func<object, int> slotOf; static Func<Map, int, object> bandFor; static Func<Map, IList> pairsOf; static AccessTools.FieldRef<object, int> bandCount;
        static AccessTools.FieldRef<object, Building_Door> pairA, pairB; static AccessTools.FieldRef<object, List<RegionLink>> pairLinks;
        static AccessTools.FieldRef<object, CellRect> dRect; static AccessTools.FieldRef<object, int> dWidth, dBuilt; static AccessTools.FieldRef<object, int[]> dComp, dCompF; static AccessTools.FieldRef<object, bool[]> dBlocked; static AccessTools.FieldRef<object, List<int>> dSizes, dSizesF; static AccessTools.FieldRef<object, bool> dFrag, dFragF, dHas;
        static AccessTools.FieldRef<IntVec3> lastSeed; static AccessTools.FieldRef<float> lastTotal, lastLeg;
        static MethodInfo mBuild, mWalk, mTrip, mSearch, mIsland, mRearm, mUnlink, mPlan;
        static bool Seek()
        {
            tHole = AccessTools.TypeByName("AsAboveSoBelow.ABWormhole"); if (tHole == null) return false; tBands = AccessTools.TypeByName("AsAboveSoBelow.ABBands"); tComps = AccessTools.TypeByName("AsAboveSoBelow.ABBandComponents"); tBandMap = AccessTools.TypeByName("AsAboveSoBelow.ABBandMap"); tPair = tHole.GetNestedType("Pair", A); tData = tComps?.GetNestedType("BandData", A);
            MethodInfo M(Type t, string n, params Type[] a) => AccessTools.DeclaredMethod(t, n, a) ?? throw new Exception(t.Name + "." + n + " isn't there"); T D<T>(MethodInfo m) where T : Delegate => (T)Delegate.CreateDelegate(typeof(T), m); AccessTools.FieldRef<object, T> F<T>(Type t, string n) => AccessTools.FieldRefAccess<T>(t, n) ?? throw new Exception(t.Name + "." + n + " isn't there");
            compOf = D<Func<Map, object>>(M(tBands, "CompOf", typeof(Map))); version = D<Func<int>>(AccessTools.PropertyGetter(tComps, "Version")); componentOf = D<Func<Map, IntVec3, bool, int>>(M(tComps, "ComponentOf", typeof(Map), typeof(IntVec3), typeof(bool))); cares = D<Func<Pawn, bool>>(M(tComps, "RespectsForbiddenDoors", typeof(Pawn))); crossing = D<Func<Building_Door, Building_Door, float>>(M(tHole, "CrossingCost", typeof(Building_Door), typeof(Building_Door)));
            mWalk = M(tHole, "WalkEdge", typeof(Map), typeof(Building_Door), typeof(Building_Door), typeof(bool)); bandFor = D<Func<Map, int, object>>(M(tComps, "BandFor", typeof(Map), typeof(int))); pairsOf = D<Func<Map, IList>>(M(tHole, "ListFor", typeof(Map))); slotOf = Untyped<int>(AccessTools.PropertyGetter(tBandMap, "Slot")); bandCount = F<int>(tBandMap, "bandCount");
            walkEdge = D<Func<Map, Building_Door, Building_Door, bool, float>>(mWalk); pairA = F<Building_Door>(tPair, "a"); pairB = F<Building_Door>(tPair, "b"); pairLinks = F<List<RegionLink>>(tPair, "links");
            dRect = F<CellRect>(tData, "rect"); dWidth = F<int>(tData, "width"); dBuilt = F<int>(tData, "builtVersion"); dComp = F<int[]>(tData, "comp"); dCompF = F<int[]>(tData, "compForbid"); dBlocked = F<bool[]>(tData, "forbidBlocked"); dSizes = F<List<int>>(tData, "sizes"); dSizesF = F<List<int>>(tData, "forbidSizes"); dFrag = F<bool>(tData, "fragmented"); dFragF = F<bool>(tData, "forbidFragmented"); dHas = F<bool>(tData, "hasForbid");
            lastSeed = AccessTools.StaticFieldRefAccess<IntVec3>(AccessTools.Field(tHole, "lastPlanSeedCell")); lastTotal = AccessTools.StaticFieldRefAccess<float>(AccessTools.Field(tHole, "lastPlanTotal")); lastLeg = AccessTools.StaticFieldRefAccess<float>(AccessTools.Field(tHole, "lastPlanSeedLeg"));
            mBuild = M(tComps, "Build", typeof(Map), typeof(int), tData); mTrip = M(tHole, "TryEstimateTrip", typeof(Map), typeof(IntVec3), typeof(IntVec3), typeof(Pawn), typeof(float).MakeByRefType()); mRearm = M(tHole, "Rearm", typeof(Map), tPair); mUnlink = M(tHole, "Unlink", typeof(Building_Door), typeof(Map));
            mSearch = AccessTools.DeclaredMethod(AccessTools.TypeByName("AsAboveSoBelow.Patch_GenClosest_ABGlobalReachableBandDistance"), "Search") ?? throw new Exception("its nearest search isn't there"); mIsland = AccessTools.DeclaredMethod(AccessTools.TypeByName("AsAboveSoBelow.Patch_GenClosest_ABSameIslandFirst"), "Prefix") ?? throw new Exception("its search on one island isn't there"); return true;
        }
        // calls a function of a class this mod can't name, with the object in question given as a plain object
        static Func<object, R> Untyped<R>(MethodInfo m) { var d = new DynamicMethod("floors " + m.Name, typeof(R), new[] { typeof(object) }, typeof(Floors).Module, true); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Castclass, m.DeclaringType); g.Emit(OpCodes.Callvirt, m); g.Emit(OpCodes.Ret); return (Func<object, R>)d.CreateDelegate(typeof(Func<object, R>)); }

        // ================================================================ what is known about a map with floors
        internal sealed class Place
        {
            public Map map; public object comp; public int slot, count, w, h; public int[] changed; public object[] data; public int[] builtAt; public IList stairs; public readonly Net plain = new Net(), aware = new Net(); public readonly Dictionary<long, Edge> edges = new Dictionary<long, Edge>();
            public readonly From[] from = { new From(), new From(), new From(), new From() }; public int turn;
            public int BandOf(int z) { int b = z / slot; return b < 0 ? 0 : b >= count ? count - 1 : b; }
        }
        // can the player look at this floor? (floors under the ground only once somebody has dug there)
        static Func<object, int, bool> openBelow; static AccessTools.FieldRef<object, int> surfaceOf; static bool shownLooked;
        internal static bool Shown(Place p, int band)
        {
            if (!shownLooked) { shownLooked = true; try { var m = AccessTools.DeclaredMethod(tBandMap, "IsOpen", new[] { typeof(int) }); var f = AccessTools.Field(tBandMap, "surfaceBand"); if (m != null && f != null) { var d = new DynamicMethod("floors IsOpen", typeof(bool), new[] { typeof(object), typeof(int) }, typeof(Floors).Module, true); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Castclass, tBandMap); g.Emit(OpCodes.Ldarg_1); g.Emit(OpCodes.Callvirt, m); g.Emit(OpCodes.Ret); surfaceOf = AccessTools.FieldRefAccess<int>(tBandMap, "surfaceBand"); openBelow = (Func<object, int, bool>)d.CreateDelegate(typeof(Func<object, int, bool>)); } } catch (Exception e) { Log.Warning("[Gone to Plaid] Which floors can be looked at: " + e.Message); } }
            return openBelow != null && (band >= surfaceOf(p.comp) || openBelow(p.comp, band));
        }
        internal sealed class Edge { public float len; public int stamp, tick; }
        // the stairs of a map, as the levels mod counts them: everybody's way, and the way of people who keep out of forbidden doors
        internal sealed class Net
        {
            public int version = -1, sign, n, no, tick, had; public bool ready, odd; public Building_Door[] door = new Building_Door[16]; public int[] comp = new int[16], x = new int[16], z = new int[16]; public readonly List<(int a, int b)> pairs = new List<(int, int)>(); public float[][] row = new float[16][]; public int[][] comps; public readonly Dictionary<int, int[]> of = new Dictionary<int, int[]>(); public int[] minX, minZ, width, height; public bool[] forb;
        }
        // one place somebody asks from
        internal sealed class From { public Net net; public int no = -1; public IntVec3 at; public int comp, band; public float[] arrive = new float[16]; public bool some; }
        static readonly List<Place> places = new List<Place>(); static Place last;
        internal static Place Of(Map m)
        {
            if (!On || m == null) return null; var p = last; if (p == null || !ReferenceEquals(p.map, m)) { p = null; for (int i = 0; i < places.Count; i++) if (ReferenceEquals(places[i].map, m)) { p = places[i]; break; } if (p == null) { places.Add(p = new Place { map = m, w = m.Size.x, h = m.Size.z }); } last = p; }
            if (p.comp == null) { if ((p.comp = compOf(m)) == null) return null; } int n = bandCount(p.comp); if (n <= 1) return null; if (n != p.count) { p.slot = slotOf(p.comp); if (p.slot <= 0) return null; p.count = n; p.changed = new int[n]; p.data = new object[n]; p.builtAt = new int[n]; Array.Fill(p.builtAt, -1); p.edges.Clear(); p.plain.version = p.aware.version = -1; } return p;
        }
        static Place Known(Map m) { for (int i = 0; i < places.Count; i++) if (ReferenceEquals(places[i].map, m)) return places[i].count > 1 ? places[i] : null; return null; }

        // ================================================================ connected areas, floor by floor
        // regions are made anew only around tiles that opened or closed: those tell which floors have to be looked at again
        static readonly AccessTools.FieldRef<RegionDirtyer, HashSet<IntVec3>> dirtyOf = AccessTools.FieldRefAccess<RegionDirtyer, HashSet<IntVec3>>("dirtyCells"); static readonly AccessTools.FieldRef<RegionAndRoomUpdater, Map> updMap = AccessTools.FieldRefAccess<RegionAndRoomUpdater, Map>("map");
        static void AfterRegions(RegionAndRoomUpdater __instance) { if (!On) return; try { var m = updMap(__instance); var p = Known(m); if (p == null) return; ulong seen = 0; foreach (var c in dirtyOf(m.regionDirtyer)) seen |= 1UL << (p.BandOf(c.z) & 63); for (int b = 0; b < p.count; b++) if ((seen >> (b & 63) & 1) != 0) p.changed[b]++; } catch (Exception e) { Fail("changes: " + e); } }
        static void ForbiddenSet(CompForbiddable __instance) { if (!On || !(__instance.parent is Building_Door d) || !d.Spawned) return; var p = Known(d.Map); if (p != null) foreach (var c in d.OccupiedRect()) p.changed[p.BandOf(c.z)]++; }
        // stands in front of ABBandComponents.Build
        static bool Build(Map __0, int __1, object __2)
        {
            if (!On || original) return true; try
            {
                var p = Of(__0); if (p == null || (uint)__1 >= (uint)p.count) return true; var d = __2;
                if (ReferenceEquals(p.data[__1], d) && p.builtAt[__1] == p.changed[__1] && dBuilt(d) >= 0) { spared++; if ((spared & 255) == 1 && Sometimes(p, spared >> 8)) Check(p, __1, d); return false; }
                if (!Fill(p, __1, d)) return true; p.data[__1] = d; p.builtAt[__1] = p.changed[__1]; filled++; if ((filled & 63) == 1 && Sometimes(p, filled >> 6)) Check(p, __1, d); return false;
            }
            catch (Exception e) { Fail("connected areas: " + e); return true; }
        }
        // (their way takes 40 ms for a floor of 1300 x 1300: large floors are held against it less often)
        static bool Sometimes(Place p, long n) => (long)p.slot * p.w < 500000 || n < 2 || (n & 63) == 0;
        static int[] up = new int[1024], runX0 = new int[1024], runX1 = new int[1024], runNo = new int[1024];
        static bool Fill(Place p, int band, object d)
        {
            int z0 = band * p.slot; var ctx = p.map.pathing?.Normal; if (ctx?.pathGrid == null) return false; var r = CellRectOf(p, band); int w = r.Width, h = r.Height, n = w * h; if (n <= 0) return false;
            dRect(d) = r; dWidth(d) = w; if (dComp(d) == null || dComp(d).Length != n) dComp(d) = new int[n]; dHas(d) = false; dFragF(d) = false; Label(p, ctx.pathGrid, r, null, dComp(d), dSizes(d), out dFrag(d));
            // the doors nobody of the colony may go through
            bool any = false; var player = Faction.OfPlayerSilentFail; var ed = p.map.edificeGrid; if (player != null && ed != null) foreach (var door in Doors(p.map)) { if (!door.Spawned || !door.IsForbidden(player)) continue; var o = door.OccupiedRect(); if (o.maxZ < r.minZ || o.minZ > r.maxZ) continue; foreach (var c in o) if (r.Contains(c) && ReferenceEquals(ed[c], door)) { if (!any) { any = true; if (dBlocked(d) == null || dBlocked(d).Length != n) dBlocked(d) = new bool[n]; else Array.Clear(dBlocked(d), 0, n); } dBlocked(d)[(c.z - r.minZ) * w + c.x - r.minX] = true; } }
            if (any) { if (dCompF(d) == null || dCompF(d).Length != n) dCompF(d) = new int[n]; Label(p, ctx.pathGrid, r, dBlocked(d), dCompF(d), dSizesF(d), out dFragF(d)); dHas(d) = true; } return true;
        }
        static readonly List<Building_Door> doorsNow = new List<Building_Door>();
        static List<Building_Door> Doors(Map m) { doorsNow.Clear(); var l = m.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial); for (int i = 0; i < l.Count; i++) if (l[i] is Building_Door d) doorsNow.Add(d); return doorsNow; }
        static CellRect CellRectOf(Place p, int band) => rectOf(p.comp, band); static Func<object, int, CellRect> rectOf;
        // Row by row: open tiles side by side are one run, runs that touch the row below are joined. The levels mod also goes diagonally, but only where both tiles beside the step are open, so the
        // areas are the same. They get their numbers in the order of their first tile, like there.
        static unsafe void Label(Place p, PathGrid g, CellRect r, bool[] blocked, int[] comp, List<int> sizes, out bool fragmented)
        {
            sizes.Clear(); int w = r.Width, h = r.Height, n = 0, pb = 0, pe = 0, mapW = p.w; var grid = g.Grid_Unsafe; var costs = new ReadOnlySpan<int>(Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(grid), grid.Length); var open = openNow.Length < (w >> 6) + 2 ? openNow = new ulong[(w >> 6) + 2] : openNow; for (int z = 0; z < h; z++)
            {
                int row = z * w, b = n, q = pb; var cost = costs.Slice((z + r.minZ) * mapW + r.minX, w); var to = comp.AsSpan(row, w); Open(cost, blocked == null ? default : blocked.AsSpan(row, w), open);
                for (int x = Next(open, 0, w, true); x < w;)
                {
                    int x0 = x, x1 = Next(open, x0, w, false); if (n == up.Length) { Array.Resize(ref up, n * 2); Array.Resize(ref runX0, n * 2); Array.Resize(ref runX1, n * 2); Array.Resize(ref runNo, n * 2); }
                    runX0[n] = x0; runX1[n] = x1 - 1; up[n] = n;
                    while (q < pe && runX1[q] < x0) q++; for (int k = q; k < pe && runX0[k] <= x1 - 1; k++) { int a = Root(k), c = Root(n); if (a < c) up[c] = a; else if (c < a) up[a] = c; } n++; x = Next(open, x1, w, true);
                }
                pb = b; pe = n; if (rowEnd.Length < h) Array.Resize(ref rowEnd, h); rowEnd[z] = n;
            }
            for (int i = 0; i < n; i++) { int t = Root(i); if (t == i) { runNo[i] = sizes.Count; sizes.Add(0); } else runNo[i] = runNo[t]; sizes[runNo[i]] += runX1[i] - runX0[i] + 1; }
            for (int z = 0, i = 0; z < h; z++) { var to = comp.AsSpan(z * w, w); int x = 0; for (; i < rowEnd[z]; i++) { to.Slice(x, runX0[i] - x).Fill(-1); x = runX1[i] + 1; to.Slice(runX0[i], x - runX0[i]).Fill(runNo[i]); } to.Slice(x).Fill(-1); }
            int big = 0; for (int i = 0; i < sizes.Count; i++) if (sizes[i] >= 12) big++; fragmented = big >= 2;
        }
        static ulong[] openNow = new ulong[32]; static int[] rowEnd = new int[256];
        // one bit for each tile of a row somebody can walk on
        static void Open(ReadOnlySpan<int> cost, ReadOnlySpan<bool> blocked, ulong[] open)
        {
            int w = cost.Length; for (int i = 0, x = 0; x < w; i++)
            {
                ulong v = 0; int n = Math.Min(64, w - x), k = 0; if (Vector256.IsHardwareAccelerated) { ref int c = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(cost); var most = Vector256.Create(10000); for (; k + 8 <= n; k += 8) v |= (ulong)Vector256.LessThan(Vector256.LoadUnsafe(ref c, (nuint)(x + k)), most).ExtractMostSignificantBits() << k; }
                for (; k < n; k++) if (cost[x + k] < 10000) v |= 1UL << k; if (!blocked.IsEmpty) for (k = 0; k < n; k++) if (blocked[x + k]) v &= ~(1UL << k); open[i] = v; x += n;
            }
        }
        // the next tile from x on that is open (or not)
        static int Next(ulong[] open, int x, int w, bool want) { while (x < w) { ulong v = open[x >> 6]; if (!want) v = ~v; v >>= x & 63; if (v != 0) return Math.Min(w, x + BitOperations.TrailingZeroCount(v)); x = (x | 63) + 1; } return w; }
        static int Root(int i) { while (up[i] != i) { up[i] = up[up[i]]; i = up[i]; } return i; }
        static bool original;
        static readonly List<int> sizesNow = new List<int>(), sizesFNow = new List<int>();
        // the levels mod's own way beside it, now and then
        static void Check(Place p, int band, object d)
        {
            checkedFills++; var comp = (int[])dComp(d).Clone(); var f = dHas(d) ? (int[])dCompF(d).Clone() : null; sizesNow.Clear(); sizesNow.AddRange(dSizes(d)); bool fr = dFrag(d), ff = dFragF(d); original = true; try { mBuild.Invoke(null, new object[] { p.map, band, d }); } finally { original = false; }
            string bad = !comp.AsSpan().SequenceEqual(dComp(d)) ? "areas" : (f != null) != dHas(d) ? "forbidden doors" : f != null && !f.AsSpan().SequenceEqual(dCompF(d)) ? "areas behind forbidden doors" : !sizesNow.SequenceEqual(dSizes(d)) ? "sizes" : fr != dFrag(d) || ff != dFragF(d) ? "more than one area" : null; if (bad == null) return; wrongFills++; if (firstWrong == "") firstWrong = $"floor {band}: {bad}"; if (wrongFills >= 3) Fail("the connected areas differ from the levels mod's: " + firstWrong);
        }

        // ================================================================ from staircase to staircase
        static bool walking;
        // stands in front of ABWormhole.WalkEdge, which finds a real path and forgets all of them after every change anywhere
        static bool Walk(Map __0, Building_Door __1, Building_Door __2, bool __3, ref float __result)
        {
            if (!On || walking) return true; try
            {
                var p = Of(__0); if (p == null) return true; var a = __1; var b = __2; if (a.thingIDNumber > b.thingIDNumber) { var t = a; a = b; b = t; } long key = (long)a.thingIDNumber << 32 | (uint)b.thingIDNumber; if (__3) key = ~key; int stamp = p.changed[p.BandOf(a.Position.z)], tick = Now;
                if (p.edges.TryGetValue(key, out var e)) { if (e.stamp == stamp && tick - e.tick < 60000) { walksKept++; __result = e.len; return false; } } else { if (p.edges.Count > 20000) p.edges.Clear(); p.edges[key] = e = new Edge(); }
                walks++; walking = true; try { e.len = walkEdge(__0, a, b, __3); } finally { walking = false; } e.stamp = stamp; e.tick = tick; __result = e.len; return false;
            }
            catch (Exception e) { Fail("ways between stairs: " + e); return true; }
        }
        static int Now => Current.Game?.tickManager?.TicksGame ?? 0;

        internal static Net NetOf(Place p, bool aware)
        {
            var N = aware ? p.aware : p.plain; int v = version(), now = Now; var l = p.stairs ??= pairsOf(p.map); if (N.ready && N.version == v && N.tick == now && N.had == l.Count) return N; N.tick = now; N.had = l.Count; int sign = l.Count; for (int i = 0; i < l.Count; i++) { var a = pairA(l[i]); var b = pairB(l[i]); sign = sign * 31 + (a != null && a.Spawned ? a.thingIDNumber : 0); sign = sign * 31 + (b != null && b.Spawned ? b.thingIDNumber : 0); } if (N.ready && N.version == v && N.sign == sign) return N;
            // the areas of every floor (made again only where something changed), then the stairs in the levels mod's own order
            if (N.comps == null || N.comps.Length != p.count) { N.comps = new int[p.count][]; N.minX = new int[p.count]; N.minZ = new int[p.count]; N.width = new int[p.count]; N.height = new int[p.count]; } bool same = N.ready && N.sign == sign;
            for (int b = 0; b < p.count; b++) { var d = bandFor(p.map, b); if (d == null) { N.comps[b] = null; continue; } bool f = aware && dHas(d); N.comps[b] = f ? dCompF(d) : dComp(d); var r = dRect(d); N.minX[b] = r.minX; N.minZ[b] = r.minZ; N.width[b] = r.Width; N.height[b] = r.Height; bool had = N.forb != null && N.forb.Length == p.count && N.forb[b]; if (N.forb == null || N.forb.Length != p.count) N.forb = new bool[p.count]; if (had != f) same = false; N.forb[b] = f; }
            if (same) for (int i = 0; i < N.n && same; i++) same = Comp(p, N, N.x[i], N.z[i]) == N.comp[i];
            if (!same)
            {
                N.n = 0; N.odd = false; N.pairs.Clear(); N.of.Clear(); nodeOf.Clear(); for (int i = 0; i < l.Count; i++) { var a = pairA(l[i]); var b = pairB(l[i]); if (a == null || b == null || !a.Spawned || !b.Spawned) continue; int x = Node(p, N, a), y = Node(p, N, b); if (x >= 0 && y >= 0) N.pairs.Add((x, y)); else N.odd = true; } nodeOf.Clear();
                var by = new Dictionary<int, List<int>>(); for (int i = 0; i < N.n; i++) { if (!by.TryGetValue(N.comp[i], out var q)) by[N.comp[i]] = q = new List<int>(); q.Add(i); } foreach (var kv in by) N.of[kv.Key] = kv.Value.ToArray(); if (N.row.Length < N.n) N.row = new float[Math.Max(N.n, N.row.Length * 2)][]; Array.Clear(N.row);
            }
            N.version = v; N.sign = sign; N.ready = true; N.no++; return N;
        }
        static readonly Dictionary<Building_Door, int> nodeOf = new Dictionary<Building_Door, int>();
        static int Node(Place p, Net N, Building_Door d)
        {
            if (nodeOf.TryGetValue(d, out int i)) return i; var c = d.Position; int k = Comp(p, N, c.x, c.z); if (k < 0) return nodeOf[d] = -1; i = N.n++; if (i == N.door.Length) { Array.Resize(ref N.door, i * 2); Array.Resize(ref N.comp, i * 2); Array.Resize(ref N.x, i * 2); Array.Resize(ref N.z, i * 2); } N.door[i] = d; N.comp[i] = k; N.x[i] = c.x; N.z[i] = c.z; return nodeOf[d] = i;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int Comp(Place p, Net N, int x, int z) { int b = p.BandOf(z); var c = N.comps[b]; if (c == null) return -1; int lx = x - N.minX[b], lz = z - N.minZ[b]; if ((uint)lx >= (uint)N.width[b] || (uint)lz >= (uint)N.height[b]) return -1; int k = c[lz * N.width[b] + lx]; return k < 0 ? -1 : b * 1000000 + (N.forb[b] ? 500000 : 0) + k; }

        // from staircase b to all the others: only worked out for those somebody comes out of
        static bool[] done = new bool[64];
        static float[] Row(Net N, int from)
        {
            var r = N.row[from]; if (r != null) return r; rows++; int n = N.n; r = new float[n]; Array.Fill(r, float.MaxValue); r[from] = 0f; if (done.Length < n) done = new bool[n * 2]; Array.Clear(done, 0, n);
            while (true)
            {
                int u = -1; float d = float.MaxValue; for (int i = 0; i < n; i++) if (!done[i] && r[i] < d) { d = r[i]; u = i; } if (u < 0) break; done[u] = true; var same = N.of[N.comp[u]];
                for (int k = 0; k < same.Length; k++) { int v = same[k]; if (done[v]) continue; float t = d + Line(N.x[u] - N.x[v], N.z[u] - N.z[v]); if (t < r[v]) r[v] = t; }
                // (the levels mod adds up the way from its end to its start, and asks what a staircase costs from that side)
                for (int k = 0; k < N.pairs.Count; k++) { var (a, b) = N.pairs[k]; int v = a == u ? b : b == u ? a : -1; if (v < 0 || done[v]) continue; float t = d + crossing(N.door[v], N.door[u]); if (t < r[v]) r[v] = t; }
            }
            return N.row[from] = r;
        }
        // where somebody stands: how far it is to where each staircase comes out. Null: that can't be said from there
        internal static From Start(Map m, IntVec3 at, Pawn pawn) { var p = Of(m); return p == null ? null : Start(p, at, cares(pawn)); }
        internal static From Start(Place p, IntVec3 at, bool aware)
        {
            var N = NetOf(p, aware); for (int i = 0; i < p.from.Length; i++) { var o = p.from[i]; if (ReferenceEquals(o.net, N) && o.no == N.no && o.at == at) return o.comp < 0 ? null : o; }
            var f = p.from[p.turn = p.turn + 1 & 3]; f.net = N; f.no = N.no; f.at = at; f.band = p.BandOf(at.z); f.some = false; f.comp = (uint)at.x < (uint)p.w && (uint)at.z < (uint)p.h ? Comp(p, N, at.x, at.z) : -1; if (f.comp < 0) return null; searches++; if (f.arrive.Length < N.n) f.arrive = new float[N.n * 2]; Array.Fill(f.arrive, float.MaxValue, 0, N.n);
            for (int k = 0; k < N.pairs.Count; k++) { var (a, b) = N.pairs[k]; Hop(N, f, a, b); Hop(N, f, b, a); } return f;
        }
        static void Hop(Net N, From f, int a, int b) { if (N.comp[a] != f.comp || N.comp[b] == f.comp) return; float t = Line(N.x[a] - f.at.x, N.z[a] - f.at.z) + crossing(N.door[a], N.door[b]); var r = Row(N, b); var o = f.arrive; for (int j = 0; j < N.n; j++) if (r[j] < float.MaxValue && t + r[j] < o[j]) { o[j] = t + r[j]; f.some = true; } }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static float Line(int dx, int dz) => MathF.Sqrt((float)(dx * dx + dz * dz));

        // How far is that tile? In a straight line where somebody could walk there without stairs, else over the stairs. Below 0: there is no way, or it isn't known
        internal static float Way(Place p, From f, int x, int z, out int seed) { seed = -1; int c = Comp(p, f.net, x, z); if (c >= 0) return Over(f, c, x, z, ref seed); return Beside(p, f, x, z, x, z, x, z, ref seed); }
        static float Over(From f, int c, int x, int z, ref int seed) { var N = f.net; if (c == f.comp) return Line(x - f.at.x, z - f.at.z); if (!f.some || !N.of.TryGetValue(c, out var l)) return -1f; float best = float.MaxValue; for (int k = 0; k < l.Length; k++) { int j = l[k]; float a = f.arrive[j]; if (a >= best) continue; a += Line(x - N.x[j], z - N.z[j]); if (a < best) { best = a; seed = j; } } return best < float.MaxValue ? best : -1f; }
        // something that can't be stood on (a wall, a bench, ore): from the tiles around it
        static float Beside(Place p, From f, int x, int z, int x0, int z0, int x1, int z1, ref int seed)
        {
            int band = p.BandOf(z); float best = -1f; int c0 = -1; for (int cz = z0 - 1; cz <= z1 + 1; cz++) for (int cx = x0 - 1; cx <= x1 + 1; cx++) { if (cx >= x0 && cx <= x1 && cz >= z0 && cz <= z1) { cx = x1; continue; } if (cz < 0 || p.BandOf(cz) != band) continue; int c = Comp(p, f.net, cx, cz); if (c < 0 || c == c0) continue; c0 = c; if (c == f.comp) { seed = -1; return Line(x - f.at.x, z - f.at.z); } int s = -1; float d = Over(f, c, x, z, ref s); if (d >= 0f && (best < 0f || d < best)) { best = d; seed = s; } } return best;
        }
        internal static float Way(Place p, From f, Thing t) { var c = t.PositionHeld; int s = -1, k = Comp(p, f.net, c.x, c.z); if (k >= 0) return Over(f, k, c.x, c.z, ref s); var h = t.SpawnedParentOrMe ?? t; if (h.def.size.x == 1 && h.def.size.z == 1) return Beside(p, f, c.x, c.z, c.x, c.z, c.x, c.z, ref s); var o = h.OccupiedRect(); return Beside(p, f, c.x, c.z, o.minX, o.minZ, o.maxX, o.maxZ, ref s); }

        // Squared, like the game counts. Where no way is known, the levels mod's own answer (straight through the floors), behind everything else: whoever asks finds out for himself that he can't get there.
        internal const int Far = 1 << 30;
        internal static int Square(float d) => d >= 32767f ? Far - 1 : (int)(d * d + 0.5f);
        internal static int Through(Place p, IntVec3 a, IntVec3 b) { int l = p.BandOf(b.z) - p.BandOf(a.z), dx = b.x - a.x, dz = b.z - a.z - l * p.slot; long d = (long)dx * dx + (long)dz * dz + 49L * l * l; return (int)Math.Min(d, Far - 1); }
        internal static int Far2(Place p, From f, Thing t) { if (f == null) return Through(p, IntVec3.Zero, t.PositionHeld); float d = Way(p, f, t); return d >= 0f ? Square(d) : Far + Through(p, f.at, t.PositionHeld); }
        internal static int Far2(Place p, From f, IntVec3 c) { float d = Way(p, f, c.x, c.z, out _); return d >= 0f ? Square(d) : Far + Through(p, f.at, c); }

        // for MapSearch: is it certain that nobody can get next to this tile, not even through forbidden doors? (only for things of one tile that are used from beside or on them)
        internal static bool Shut(Place p, From open, int x, int z) => open != null && !open.net.odd && Way(p, open, x, z, out _) < 0f;
        internal static bool Cares(Pawn w) => cares(w);
        // the stairs somebody can come out of on a floor, and how far they are; the first is where he stands
        internal static int Exits(Place p, From f, ref (int x, int z, int z0, int z1, float way)[] e)
        {
            int n = 0; if (e.Length < f.net.n + 1) e = new (int, int, int, int, float)[f.net.n * 2 + 1]; e[n++] = (f.at.x, f.at.z, f.net.minZ[f.band], f.net.minZ[f.band] + f.net.height[f.band] - 1, 0f); if (!f.some) return n; var N = f.net; for (int j = 0; j < N.n; j++) if (f.arrive[j] < float.MaxValue) { int b = p.BandOf(N.z[j]); e[n++] = (N.x[j], N.z[j], N.minZ[b], N.minZ[b] + N.height[b] - 1, f.arrive[j]); } return n;
        }

        // ================================================================ where the searches ask
        // ABWormhole.TryEstimateTrip: the same answer from what is known
        static bool Trip(Map __0, IntVec3 __1, IntVec3 __2, Pawn __3, ref float __4, ref bool __result)
        {
            if (!On || original || !Main) return true; try
            {
                var p = Of(__0); if (p == null) return true; __4 = float.MaxValue; __result = false; if (pairsOf(__0).Count == 0 || !__1.InBounds(__0) || !__2.InBounds(__0)) return false; bool aware = cares(__3); var f = Start(p, __1, aware); if (f == null) return false; trips++; int seed = -1; float d; int c = Comp(p, f.net, __2.x, __2.z);
                if (c == f.comp) return false; if (c >= 0) d = Over(f, c, __2.x, __2.z, ref seed); else { d = Beside(p, f, __2.x, __2.z, __2.x, __2.z, __2.x, __2.z, ref seed); if (seed < 0) return false; } if (d < 0f) { lastTotal() = float.MaxValue; return false; }
                if ((trips & 1023) == 1) Compare(__0, __1, __2, __3, d);
                __4 = d; __result = true; lastTotal() = d; lastSeed() = new IntVec3(f.net.x[seed], 0, f.net.z[seed]); lastLeg() = Line(__2.x - f.net.x[seed], __2.z - f.net.z[seed]); return false;
            }
            catch (Exception e) { Fail("trips: " + e); return true; }
        }
        delegate bool TripFn(Map map, IntVec3 from, IntVec3 to, Pawn pawn, out float total); static TripFn trip;
        static void Compare(Map m, IntVec3 a, IntVec3 b, Pawn w, float d) { trip ??= (TripFn)Delegate.CreateDelegate(typeof(TripFn), mTrip); tripsChecked++; original = true; float t; bool yes; try { yes = trip(m, a, b, w, out t); } finally { original = false; } if (yes && Math.Abs(t - d) <= 0.05f) return; tripsWrong++; if (firstWrong == "") firstWrong = $"from {a} to {b}: {(yes ? t.ToString("0.00") : "no way")} there, {d:0.00} here"; if (tripsWrong >= 3) Fail("three trips that aren't the levels mod's: " + firstWrong); }
        // the levels mod keeps people on the island they stand on, because a straight line doesn't say that something is behind a wall. The way does
        static bool Island(ref bool __result) { if (!On) return true; __result = true; return false; }
        // the levels mod's search among things that are given to it, in the order it goes through them: only "how far" is another number
        static bool Search(IntVec3 __0, Map __1, IEnumerable<Thing> __2, PathEndMode __3, TraverseParms __4, float __5, Predicate<Thing> __6, Func<Thing, float> __7, bool __8, ref Thing __result)
        {
            if (!On || !Main) return true; Place p; From f; try { p = Of(__1); if (p == null || (f = Start(p, __0, cares(__4.pawn))) == null) return true; } catch (Exception e) { Fail("search: " + e); return true; }
            float max2 = __5 * __5; var reach = __1.reachability; if (__7 == null && !__8)
            {
                // the nearest first, so that most of them never have to be asked
                int n = 0; void Take(Thing t) { if (t == null || !t.Spawned) return; int d = Far2(p, f, t); if ((d < Far ? d : d - Far) > max2) return; if (n == key.Length) { Array.Resize(ref key, n * 2); Array.Resize(ref th, n * 2); } key[n] = (long)d << 32 | (uint)n; th[n++] = t; }
                if (busy) return true; busy = true; try { if (__2 is IList<Thing> l) for (int i = 0; i < l.Count; i++) Take(l[i]); else foreach (var t in __2) Take(t); for (int k = n / 2 - 1; k >= 0; k--) Down(k, n); while (n > 0) { var t = th[0]; if (reach.CanReach(__0, t.SpawnedParentOrMe, __3, __4) && (__6 == null || __6(t))) { __result = t; break; } n--; key[0] = key[n]; th[0] = th[n]; th[n] = null; Down(0, n); } } finally { Array.Clear(th, 0, th.Length); busy = false; } return false;
            }
            Thing got = null; float prio = float.MinValue, near = float.MaxValue; bool cares2 = __8 && __4.pawn != null && __4.pawn.IsColonist; void Ask(Thing t, float d) { if (!reach.CanReach(__0, t.SpawnedParentOrMe, __3, __4) || __6 != null && !__6(t)) return; float q = 0f; if (__7 != null) { q = __7(t); if (q < prio || UnityEngine.Mathf.Approximately(q, prio) && d >= near) return; } got = t; near = d; prio = q; }
            void One(Thing t) { if (t == null || !t.Spawned) return; int k = Far2(p, f, t); float d = k; if ((k < Far ? k : k - Far) > max2 || __7 == null && d >= near) return; Ask(t, d); if (__8 && t is IHaulSource s && (!cares2 || s.HaulSourceEnabled)) { var o = s.GetDirectlyHeldThings(); for (int i = 0; i < o.Count; i++) Ask(o[i], d); } }
            if (__2 is IList<Thing> li) for (int i = 0; i < li.Count; i++) One(li[i]); else foreach (var t in __2) One(t); __result = got; return false;
        }
        static long[] key = new long[256]; static Thing[] th = new Thing[256]; static bool busy;
        static void Down(int k, int n) { if (n == 0) return; long v = key[k]; var t = th[k]; while (true) { int c = 2 * k + 1; if (c >= n) break; if (c + 1 < n && key[c + 1] < key[c]) c++; if (key[c] >= v) break; key[k] = key[c]; th[k] = th[c]; k = c; } key[k] = v; th[k] = t; }

        // three places in the game that count tiles in a straight line: the areas near by, the work on tiles, and where to store
        static int Near(ref IntVec3 diff, IntVec3 root, Map map, Pawn pawn, IntVec3 at, Thing t)
        {
            int d = diff.LengthHorizontalSquared; if (!On || !Main) return d; try { var p = Of(map); if (p == null) return d; var f = Start(p, root, cares(pawn)); if (f == null) return d; int k = t != null ? Far2(p, f, t) : Far2(p, f, at); return k < Far ? k : Math.Max(d, k - Far); } catch (Exception e) { Fail("distances: " + e); return d; }
        }
        static readonly AccessTools.FieldRef<RegionProcessorClosestThingReachable, IntVec3> rootOf = AccessTools.FieldRefAccess<RegionProcessorClosestThingReachable, IntVec3>("root"); static readonly AccessTools.FieldRef<RegionProcessorClosestThingReachable, TraverseParms> tpOf = AccessTools.FieldRefAccess<RegionProcessorClosestThingReachable, TraverseParms>("traverseParams");
        static int NearThing(ref IntVec3 diff, RegionProcessorClosestThingReachable w, Region r, Thing t) => Near(ref diff, rootOf(w), r.Map, tpOf(w).pawn, default, t);
        static int NearStore(ref IntVec3 diff, IntVec3 cell, IntVec3 root, Map map, Pawn carrier) => Near(ref diff, root, map, carrier, cell, null);
        static int NearCell(ref IntVec3 diff, IntVec3 cell, Pawn pawn) => Near(ref diff, pawn.Position, pawn.Map, pawn, cell, null);
        static readonly MethodInfo squared = AccessTools.PropertyGetter(typeof(IntVec3), nameof(IntVec3.LengthHorizontalSquared)); static int put;
        static IEnumerable<CodeInstruction> Put(IEnumerable<CodeInstruction> code, string to, params CodeInstruction[] more) { foreach (var c in code) { if (!c.Calls(squared)) { yield return c; continue; } put++; for (int i = 0; i < more.Length; i++) { var q = new CodeInstruction(more[i]); if (i == 0) { q.labels = c.labels; q.blocks = c.blocks; } yield return q; } yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Floors), to)); } }
        static IEnumerable<CodeInstruction> InRegions(IEnumerable<CodeInstruction> code) => Put(code, nameof(NearThing), new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_2));
        static IEnumerable<CodeInstruction> InStores(IEnumerable<CodeInstruction> code) => Put(code, nameof(NearStore), new CodeInstruction(OpCodes.Ldloc_S, (byte)5), new CodeInstruction(OpCodes.Ldloc_0), new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Ldarg_1));
        static FieldInfo cellOuter, cellPawn; static IEnumerable<CodeInstruction> InCells(IEnumerable<CodeInstruction> code) => Put(code, nameof(NearCell), new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, cellOuter), new CodeInstruction(OpCodes.Ldfld, cellPawn));

        // Stairs were joined to the areas around them, or taken away. The levels mod writes that into the areas itself, past the one place in the game that joins areas, so what this mod knows about them has to be told
        static void Rearmed(Map __0, object __1, bool __result) { if (!On || !__result) return; try { joined++; var l = pairLinks(__1); for (int i = 0; i < l.Count; i++) if (l[i] != null) ReachPieces.Linked(l[i].RegionA, l[i].RegionB); Again(__0); } catch (Exception e) { Fail("stairs: " + e); } }
        static void Unlinked(Map __1) { if (On && __1 != null) Again(__1); }
        static void Again(Map m) { MapSearch.Linked(m); var p = Known(m); if (p != null) p.plain.ready = p.aware.ready = false; }

        // ================================================================ what is drawn
        // For every picture the levels mod goes through everything on all floors that is drawn anew each time (people, animals, doors, fires, many buildings of other mods) and asks each whether it is near
        // the camera on its floor. Here it only gets those that can be: what doesn't move stands in rows of numbers, eight looked at together, and only what is new in the list is looked up. What it does
        // with each of them, and in which order, stays the same.
        static Thing[] who = new Thing[0]; static int[] px = new int[0], pz = new int[0], half = new int[0]; static int known; static Map drawn; static readonly List<Thing> maybe = new List<Thing>(); static int turnAt; static AccessTools.FieldRef<(CellRect, CellRect)[]> cameraOf; public static long pictures, drawnAll, drawnMaybe, lookedUp;
        const int Always = 1 << 20;
        static void LookUp(int i, Thing t) { lookedUp++; who[i] = t; var d = t.def; var c = d.category; if (d.drawOffscreen || c != ThingCategory.Building && c != ThingCategory.Item && c != ThingCategory.Plant && c != ThingCategory.Filth || t is Pawn) { px[i] = pz[i] = 0; half[i] = Always; return; } var p = t.Position; if (!OwnSize(t)) { px[i] = pz[i] = 0; half[i] = Always; return; } var q = t.DrawSize; px[i] = p.x; pz[i] = p.z; half[i] = Math.Max(Math.Max(d.size.x, d.size.z), UnityEngine.Mathf.CeilToInt(Math.Max(q.x, q.y))) + 1; }
        static readonly Dictionary<Type, bool> ownSize = new Dictionary<Type, bool>(); static bool OwnSize(Thing t) { var y = t.GetType(); if (!ownSize.TryGetValue(y, out var b)) ownSize[y] = b = AccessTools.PropertyGetter(y, nameof(Thing.DrawSize))?.DeclaringType == typeof(Thing); return b; }
        static List<Thing> Near(List<Thing> all, Map map, int from, int to)
        {
            if (!On || all.Count < 64 || !Main) return all; try
            {
                var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(all); int n = span.Length; if (!ReferenceEquals(drawn, map)) { drawn = map; Array.Clear(who); known = 0; } if (who.Length < n + 8) { int m = Math.Max(n + 8, who.Length * 2); Array.Resize(ref who, m); Array.Resize(ref px, m); Array.Resize(ref pz, m); Array.Resize(ref half, m); }
                var w = who; int moves = 0; for (int i = 0; i < n; i++)
                {
                    if (ReferenceEquals(w[i], span[i])) continue;
                    // one was taken out of the list and all behind it moved up: the rows move up with them
                    if (moves < 32) { int k = 1; while (k <= 4 && i + k < known && !ReferenceEquals(w[i + k], span[i])) k++; if (k <= 4 && i + k < known) { moves++; int m = known - i - k; Array.Copy(w, i + k, w, i, m); Array.Copy(px, i + k, px, i, m); Array.Copy(pz, i + k, pz, i, m); Array.Copy(half, i + k, half, i, m); Array.Clear(w, i + m, k); known -= k; continue; } }
                    LookUp(i, span[i]);
                }
                if (known > n) Array.Clear(who, n, known - n); known = n;
                // a few are looked up again each time, in turn, in case something was moved without being taken off the map
                for (int k = 0; k < 64; k++) { if (++turnAt >= n) turnAt = 0; LookUp(turnAt, span[turnAt]); } lookedUp -= 64; pictures++; drawnAll += n; var cam = cameraOf(); maybe.Clear(); if (cam == null || to > cam.Length || from < 0 || to - from > 32) return all;
                Span<int> x0 = stackalloc int[to - from], x1 = stackalloc int[to - from], z0 = stackalloc int[to - from], z1 = stackalloc int[to - from]; int floors = 0; for (int f = from; f < to; f++) { var r = cam[f].Item2; if (r.IsEmpty) continue; x0[floors] = r.minX; x1[floors] = r.maxX; z0[floors] = r.minZ; z1[floors] = r.maxZ; floors++; }
                int V = System.Numerics.Vector<int>.Count; for (int i = 0; i < n; i += V)
                {
                    var X = new System.Numerics.Vector<int>(px, i); var Z = new System.Numerics.Vector<int>(pz, i); var H = new System.Numerics.Vector<int>(half, i); var hit = System.Numerics.Vector.Equals(H, new System.Numerics.Vector<int>(Always));
                    for (int f = 0; f < floors; f++) hit |= System.Numerics.Vector.GreaterThanOrEqual(X + H, new System.Numerics.Vector<int>(x0[f])) & System.Numerics.Vector.LessThanOrEqual(X - H, new System.Numerics.Vector<int>(x1[f])) & System.Numerics.Vector.GreaterThanOrEqual(Z + H, new System.Numerics.Vector<int>(z0[f])) & System.Numerics.Vector.LessThanOrEqual(Z - H, new System.Numerics.Vector<int>(z1[f]));
                    if (System.Numerics.Vector.EqualsAll(hit, System.Numerics.Vector<int>.Zero)) continue; for (int k = 0; k < V && i + k < n; k++) if (hit[k] != 0) maybe.Add(span[i + k]);
                }
                drawnMaybe += maybe.Count; return maybe;
            }
            catch (Exception e) { Fail("drawing: " + e); return all; }
        }
        static IEnumerable<CodeInstruction> Drawing(IEnumerable<CodeInstruction> code)
        {
            var invoke = typeof(AccessTools.FieldRef<DynamicDrawManager, List<Thing>>).GetMethod("Invoke"); var l = code.ToList(); for (int i = 0; i < l.Count; i++) { yield return l[i]; if (i > 0 && l[i].opcode == OpCodes.Ldind_Ref && l[i - 1].Calls(invoke)) { put++; yield return new CodeInstruction(OpCodes.Ldarg_0); yield return new CodeInstruction(OpCodes.Ldarg_2); yield return new CodeInstruction(OpCodes.Ldarg_3); yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Floors), nameof(Near), new[] { typeof(List<Thing>), typeof(Map), typeof(int), typeof(int) })); } }
        }

        // ================================================================ in and out
        internal static void Fail(string what) { if (Problem != "") return; Problem = what; On = false; Benchmark.PawnTableLog.Line("FLOORS FAILED, the levels mod goes on by itself: " + what); Log.Warning("[Gone to Plaid] Distances over stairs are off: " + what); }
        public static void Install()
        {
            if (Installed) return; try
            {
                if (!Seek()) return; Installed = true; var ro = new DynamicMethod("floors rect", typeof(CellRect), new[] { typeof(object), typeof(int) }, typeof(Floors).Module, true); { var g = ro.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Castclass, tBandMap); g.Emit(OpCodes.Ldarg_1); g.Emit(OpCodes.Callvirt, AccessTools.DeclaredMethod(tBandMap, "RectOfBand", new[] { typeof(int) })); g.Emit(OpCodes.Ret); } rectOf = (Func<object, int, CellRect>)ro.CreateDelegate(typeof(Func<object, int, CellRect>));
                var h = new Harmony(Id); HarmonyMethod H(string n, int p = Priority.Last) => new HarmonyMethod(AccessTools.Method(typeof(Floors), n)) { priority = p };
                h.Patch(AccessTools.DeclaredMethod(typeof(RegionAndRoomUpdater), "RegenerateNewRegionsFromDirtyCells"), postfix: H(nameof(AfterRegions))); h.Patch(AccessTools.PropertySetter(typeof(CompForbiddable), nameof(CompForbiddable.Forbidden)), postfix: H(nameof(ForbiddenSet), Priority.First));
                h.Patch(mBuild, prefix: H(nameof(Build))); h.Patch(mWalk, prefix: H(nameof(Walk))); h.Patch(mTrip, prefix: H(nameof(Trip))); h.Patch(mSearch, prefix: H(nameof(Search))); h.Patch(mIsland, prefix: H(nameof(Island))); h.Patch(mRearm, postfix: H(nameof(Rearmed))); h.Patch(mUnlink, postfix: H(nameof(Unlinked)));
                var cell = typeof(JobGiver_Work).GetNestedTypes(BindingFlags.NonPublic).SelectMany(t => AccessTools.GetDeclaredMethods(t)).Single(m => m.Name.Contains("g__ProcessCell")); cellOuter = cell.DeclaringType.GetFields(A).Single(f => f.Name.StartsWith("CS$<>8__locals")); cellPawn = AccessTools.Field(cellOuter.FieldType, "pawn") ?? throw new Exception("the game's work on tiles looks different than expected");
                void T(MethodBase m, string n) { put = 0; h.Patch(m, transpiler: H(n)); if (put != 1) throw new Exception(m.Name + " looks different than expected (" + put + ")"); } T(AccessTools.DeclaredMethod(typeof(RegionProcessorClosestThingReachable), "ProcessThing"), nameof(InRegions)); T(AccessTools.DeclaredMethod(typeof(StoreUtility), "TryFindBestBetterStoreCellForWorker"), nameof(InStores)); T(cell, nameof(InCells)); if (PlaidMod.Settings.speedFloorDrawing) { var cull = AccessTools.TypeByName("AsAboveSoBelow.ABStackedCull"); cameraOf = AccessTools.StaticFieldRefAccess<(CellRect, CellRect)[]>(AccessTools.Field(cull, "camera") ?? throw new Exception("its drawing looks different than expected")); T(AccessTools.DeclaredMethod(cull, "BeginFrame"), nameof(Drawing)); }
                h.Patch(AccessTools.Method(typeof(Verse.Game), nameof(Verse.Game.DeinitAndRemoveMap)), prefix: H(nameof(MapGone))); On = true;
            }
            catch (Exception e) { Installed = false; On = false; Problem = (e.InnerException ?? e).ToString(); try { new Harmony(Id).UnpatchAll(Id); } catch { } Log.Warning("[Gone to Plaid] Distances over stairs couldn't be put in: " + Problem); }
        }
        static void MapGone(Map __0) => Forget(__0);
        public static void Forget(Map m = null) { drawn = null; maybe.Clear(); Array.Clear(who); known = 0; places.RemoveAll(p => m == null || ReferenceEquals(p.map, m)); last = null; }
        public static void Uninstall() { On = false; Forget(); if (!Installed) return; new Harmony(Id).UnpatchAll(Id); Installed = false; }
        public static string Report() => !Installed ? "" : $"floors: areas filled {filled}, spared {spared}, compared {checkedFills}, different {wrongFills}; ways between stairs walked {walks}, kept {walksKept}; places asked from {searches}, trips {trips}, compared {tripsChecked}, different {tripsWrong}; stairs joined {joined}; pictures {pictures}, things that could be in view {(pictures == 0 ? 0 : drawnMaybe / pictures)} of {(pictures == 0 ? 0 : drawnAll / pictures)}{(Problem != "" ? "; PROBLEM: " + Problem : "")}";
    }
}
