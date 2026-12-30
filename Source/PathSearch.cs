using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using LudeonTK;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // The search for a path, with notes only where it goes. The game keeps a note of 20 bytes for every tile of the map for every chain of paths,
    // a queue with room for every tile (8 bytes) and two maps for doors and other pawns (3 bytes): 31 MB a chain on a 1000 x 1000 map, four times
    // that on 2000 x 2000. Here the map is cut into blocks of 16 x 16 tiles, and a block is only taken when the search gets there. A note is one
    // number: the cost so far, the way we came, the state. What the game also writes down (the estimate) is worked out from the tile instead.
    // The steps, their order, the costs and the queue are the game's, so the same path comes out. Timed here against the game's search:
    // Morton order inside the blocks was no faster than plain rows, so the blocks hold plain rows.
    public static unsafe class PathSearch
    {
        const int S = 4, Side = 1 << S, Tiles = Side * Side, Per = 32;     // tiles of a block; blocks are fetched 32 at a time
        // blocks of numbers for a map; blocks nobody wrote to all point at one block of zeros
        internal sealed class Sheet
        {
            public uint** at; public uint* none; public int bw, n, w; int room, peak, turns; int* used; readonly List<IntPtr> pools = new List<IntPtr>();
            public long Bytes => room * 12L + (pools.Count * (long)Per + 1) * Tiles * 4;
            public void Begin(int width, int height)
            {
                Reset(); w = width; bw = (width + Side - 1) >> S; int need = bw * ((height + Side - 1) >> S); if (need <= room) return;
                if (at != null) { NativeMemory.Free(at); NativeMemory.Free(used); } if (none == null) none = (uint*)NativeMemory.AllocZeroed(Tiles * 4); room = need; at = (uint**)NativeMemory.Alloc((nuint)need * 8); used = (int*)NativeMemory.Alloc((nuint)need * 4); for (int i = 0; i < need; i++) at[i] = none;
            }
            public void Reset()
            {
                if (n > peak) peak = n; for (int i = 0; i < n; i++) at[used[i]] = none; n = 0;
                if (++turns < 512) return; int keep = peak / Per + 2; while (pools.Count > keep * 2) { NativeMemory.AlignedFree((void*)pools[pools.Count - 1]); pools.RemoveAt(pools.Count - 1); } turns = 0; peak = 0;      // a long search is over since long: give back
            }
            [MethodImpl(MethodImplOptions.NoInlining)] public uint* Take(int b) { int k = n++; used[k] = b; if (k / Per >= pools.Count) pools.Add((IntPtr)NativeMemory.AlignedAlloc(Per * Tiles * 4, 64)); var p = (uint*)pools[k / Per] + k % Per * Tiles; new Span<uint>(p, Tiles).Clear(); return at[b] = p; }
            [MethodImpl(MethodImplOptions.AggressiveInlining)] public ref uint Write(int x, int z) { int b = (z >> S) * bw + (x >> S); var p = at[b]; if (p == none) p = Take(b); return ref p[(z & Side - 1) << S | x & Side - 1]; }
            public uint Read(int i) { int z = i / w, x = i - z * w; return at[(z >> S) * bw + (x >> S)][(z & Side - 1) << S | x & Side - 1]; }
            public ref uint At(int i) { int z = i / w; return ref Write(i - z * w, z); }
            public void Free() { if (at != null) { NativeMemory.Free(at); NativeMemory.Free(used); } if (none != null) NativeMemory.Free(none); foreach (var p in pools) NativeMemory.AlignedFree((void*)p); pools.Clear(); at = null; none = null; used = null; room = n = 0; }
        }

        // ---------------------------------------------------------------- what doors and other pawns cost, for one chain
        // the game's jobs only get to see a tiny array; what is in it says which sheet is meant. Low 16 bits: cost, bit 16: another pawn stands there
        internal sealed class Extra { public readonly Sheet sheet = new Sheet(); public int w, h; public GCHandle handle; public NativeArray<ushort> costs; public NativeArray<bool> blocks; public void Free() { sheet.Free(); handle.Free(); costs.Dispose(); blocks.Dispose(); } }
        const int Mark = 8;
        internal static Extra NewExtra(int w, int h)
        {
            var x = new Extra { w = w, h = h, costs = new NativeArray<ushort>(Mark, Allocator.Persistent, NativeArrayOptions.ClearMemory), blocks = new NativeArray<bool>(1, Allocator.Persistent, NativeArrayOptions.ClearMemory) }; x.handle = GCHandle.Alloc(x); x.sheet.Begin(w, h);
            var p = (long*)x.costs.GetUnsafePtr(); p[0] = Magic; p[1] = (long)GCHandle.ToIntPtr(x.handle); return x;
        }
        const long Magic = 0x6A6B383032504653; static Extra Of(void* p, int len) => len == Mark && ((long*)p)[0] == Magic ? (Extra)GCHandle.FromIntPtr((IntPtr)((long*)p)[1]).Target : null;

        [ThreadStatic] static Extra writing;
        public static void WipeCosts(NativeArray<ushort> a) { writing = a.IsCreated ? Of(a.GetUnsafePtr(), a.Length) : null; if (writing == null) PathNotes.WipeCosts(a); else writing.sheet.Begin(writing.w, writing.h); }
        public static void WipeBlocks(NativeArray<bool> a) { if (writing == null) PathNotes.WipeBlocks(a); }
        public static void SetCost(ref NativeArray<ushort> a, int i, ushort v) { var x = writing; if (x == null) { PathNotes.SetCost(ref a, i, v); return; } if ((uint)i >= (uint)(x.w * x.h)) throw new IndexOutOfRangeException(); ref uint q = ref x.sheet.At(i); q = q & ~0xffffu | v; }
        public static void SetBlock(ref NativeArray<bool> a, int i, bool v) { var x = writing; if (x == null) { PathNotes.SetBlock(ref a, i, v); return; } if ((uint)i >= (uint)(x.w * x.h)) throw new IndexOutOfRangeException(); ref uint q = ref x.sheet.At(i); q = v ? q | 0x10000u : q & ~0x10000u; }
        public static ushort GetCost(ref NativeArray<ushort> a, int i) { var x = writing; if (x == null) return a[i]; if ((uint)i >= (uint)(x.w * x.h)) throw new IndexOutOfRangeException(); return (ushort)x.sheet.Read(i); }
        public static bool GetBlock(ref NativeArray<bool> a, int i) { var x = writing; if (x == null) return a[i]; if ((uint)i >= (uint)(x.w * x.h)) throw new IndexOutOfRangeException(); return (x.sheet.Read(i) & 0x10000u) != 0; }

        public static int Swapped; public static bool DoorsReady, SearchReady;
        [HarmonyPatch]
        static class Patch_Doors
        {
            static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(PathGridDoorsBlockedJob), nameof(PathGridDoorsBlockedJob.Execute)); yield return AccessTools.Method(typeof(PathGridDoorsBlockedJob), "CanBlockEver"); }
            static void Prepare(MethodBase original) { if (original == null) { Swapped = 0; DoorsReady = false; } }
            [HarmonyPriority(Priority.First)]
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                foreach (var c in code)
                {
                    string to = null; if ((c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt) && c.operand is MethodInfo m)
                    {
                        if (m.Name == "Clear" && m.DeclaringType == typeof(NativeArrayUtility) && m.IsGenericMethod) { var t = m.GetGenericArguments()[0]; to = t == typeof(ushort) ? nameof(WipeCosts) : t == typeof(bool) ? nameof(WipeBlocks) : null; }
                        else if (m.DeclaringType == typeof(NativeArray<ushort>)) to = m.Name == "set_Item" ? nameof(SetCost) : m.Name == "get_Item" ? nameof(GetCost) : throw new Exception("the doors job uses " + m.Name);
                        else if (m.DeclaringType == typeof(NativeArray<bool>)) to = m.Name == "set_Item" ? nameof(SetBlock) : m.Name == "get_Item" ? nameof(GetBlock) : throw new Exception("the doors job uses " + m.Name);
                    }
                    if (to == null) { yield return c; continue; } Swapped++; yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PathSearch), to)) { labels = c.labels, blocks = c.blocks };
                }
            }
            // 2 wipes, 2 costs set, 1 read, 1 pawn set in the job; 1 pawn read in the question
            static void Cleanup(MethodBase original, Exception ex) { if (original == null) DoorsReady = ex == null && Swapped == 7; }
        }

        [HarmonyPatch(typeof(PathFinderJob), nameof(PathFinderJob.Execute))]
        static class Patch_Search
        {
            static void Prepare(MethodBase original) { if (original == null) SearchReady = false; } static void Cleanup(MethodBase original, Exception ex) { if (original == null) SearchReady = ex == null; }
            [HarmonyPriority(Priority.First)] static bool Prefix(ref PathFinderJob __instance) { if (__instance.providerCost.Length != Mark || gameWay) return true; var x = Of(NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(__instance.providerCost), Mark); if (x == null) return true; Run(ref __instance, x); return false; }
        }
        // is this a path whose notes are kept here, and what does a tile cost there?
        internal static bool Mine(ref PathFinderJob j, out Extra x) { x = null; if (j.providerCost.Length != Mark || gameWay) return false; x = Of(NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(j.providerCost), Mark); return x != null; }
        internal static int CostAt(ref PathFinderJob j, Extra x, int i) { uint e = x.sheet.Read(i); if ((ushort)e == 65535) return 10000; var c = CostSheets.Of(j.grid, x.w, x.h); return Math.Max(c != null ? CostSheets.Read(c, x.w, i) : j.grid[i], (int)(ushort)e) + ((e & 0x10000u) != 0 ? 175 : 0); }
        internal static void Gone() { DoorsReady = SearchReady = false; Tidy(); }
        // A map is gone or a game is over: every core's notes go back (on a map of 7000 x 7000 that were 179 MB for 32 cores). Whoever is in the middle of a search keeps his.
        public static long Tidied; public static void Tidy() { lock (desks) for (int i = desks.Count - 1; i >= 0; i--) { var d = desks[i]; if (Interlocked.CompareExchange(ref d.busy, 2, 0) != 0) continue; try { Tidied += d.Bytes; d.Free(); d.listed = false; desks.RemoveAt(i); } finally { Volatile.Write(ref d.busy, 0); } } }

        // may a map be opened in this way? (asked once, when its path finder is made)
        static int layout; public static string Why = "";
        public static bool Usable(int w, int h)
        {
            if (!MapWork.Has(MapWork.Paths)) { Why = "switched off"; return false; } if (!DoorsReady || !SearchReady) { Why = $"the game's jobs look different ({Swapped})"; return false; } if (w > 32000 || h > 32000 || (long)w * h < Mark + 1) { Why = "the map's size"; return false; }
            foreach (var n in new[] { "Execute", "IndexCost", "InitalizeSearch", "FinalizePath" }) if (Optimizations.OthersPatch(AccessTools.Method(typeof(PathFinderJob), n), ModCompat.For.Search)) { Why = "another mod changes the path search"; return false; } if (Optimizations.OthersPatch(AccessTools.Method(typeof(PathGridDoorsBlockedJob), "Execute")) || Optimizations.OthersPatch(AccessTools.Method(typeof(PathGridDoorsBlockedJob), "CanBlockEver"))) { Why = "another mod changes the path search"; return false; }
            if (layout == 0) { layout = 2; try { var b = new NativeBitArray(200, Allocator.Persistent); b.Set(3, true); b.Set(130, true); var r = b.AsReadOnly(); var p = Words(ref r); if (p[0] == 8 && p[1] == 0 && p[2] == 4) layout = 1; b.Dispose(); } catch { } } if (layout != 1) { Why = "the engine keeps its bitmaps differently"; return false; }
            Why = ""; return true;
        }
        static ulong* Words(ref NativeBitArray.ReadOnly b) => **(ulong***)Unsafe.AsPointer(ref b);      // -> header -> its words

        // ---------------------------------------------------------------- the search
        struct Item { public int xz; public float f; }
        internal sealed class Desk
        {
            public readonly Sheet notes = new Sheet(); Item* q; int n, room; public long Bytes => notes.Bytes + room * 8L;
            // 0: free, 1: a search is going on, 2: being given back. `listed`: a core that hasn't searched since the last tidying isn't in the list any more, so a thread that has ended leaves nothing behind.
            public int busy; public bool listed; public void Free() { notes.Free(); if (q != null) NativeMemory.AlignedFree(q); q = null; n = room = 0; }
            // the game's queue: every entry has four below it; new ones move up, the last one moves down
            void Grow() { room = Math.Max(1024, room * 2); q = (Item*)NativeMemory.AlignedRealloc(q, (nuint)room * 8, 64); }
            [MethodImpl(MethodImplOptions.AggressiveInlining)] void Put(int xz, float f) { if (n == room) Grow(); int i = n++; var q = this.q; while (i > 0) { int u = i - 1 >> 2; if (!(f < q[u].f)) break; q[i] = q[u]; i = u; } q[i].xz = xz; q[i].f = f; }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            Item Next()
            {
                var q = this.q; var top = q[0]; int c = --n; if (c == 0) return top; var x = q[c]; int i = 0, k;
                while ((k = (i << 2) + 1) < c) { int e = Math.Min(k + 4, c), b = k; float f = q[k].f; for (int j = k + 1; j < e; j++) if (q[j].f < f) { f = q[j].f; b = j; } if (!(x.f > f)) break; q[i] = q[b]; i = b; }
                q[i] = x; return top;
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)] static float Guess(int dx, int dz, float strength) { int a = Math.Abs(dx), b = Math.Abs(dz); if ((a | b) == 0) return 0f; return (1f * (float)(a + b) + Slant * (float)Math.Min(a, b)) * 13f * strength; }
            const float Slant = PathFinder.DiagonalMoveFactor - 2f;      // -0.58579004: one bit away from -0.58579, and that bit decides between ways of the same cost
            // a note: cost so far (27 bits), the step that led here (3 bits), 0 = nobody was here, 1 = in the queue, 2 = done
            // comes back with: the cost of the way found, 0 when there is none, -1 when the numbers got too large for a note
            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            public int Search(ref PathFinderJob j, Extra ex, out int steps)
            {
                int w = j.indices.SizeX, h = j.indices.SizeZ, sx = j.start.x, sz = j.start.z, tx = j.destCell.x, tz = j.destCell.z, all = w * h, done = 0; steps = 0; var to = j.destRect; bool one = to.Area == 1, bash = j.traverseParams.canBashFences; float strength = j.heuristicStrength; int card = j.moveTicksCardinal, diag = j.moveTicksDiagonal;
                var grid = (int*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(j.grid); var refs = CostSheets.Of(j.grid, w, h); var con = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(j.connectivity); var build = Words(ref j.buildings); var fence = Words(ref j.fences); if (j.grid.Length < all && refs == null || j.connectivity.Length < all || j.buildings.Length < all || j.fences.Length < all) throw new Exception("the maps are too small");
                notes.Begin(w, h); int bw = notes.bw; var at = notes.at; var none = notes.none; var extra = ex.sheet.at; n = 0; int* dx = DX, dz = DZ; notes.Write(sx, sz) = 1; Put(sz << 16 | sx, 0f);
                while (n > 0)
                {
                    var t = Next(); int x = t.xz & 0xffff, z = t.xz >> 16; ref uint me = ref at[(z >> S) * bw + (x >> S)][(z & Side - 1) << S | x & Side - 1]; if ((me & 3) == 2) continue; int my = (int)(me >> 5); float was = done == 0 ? 0f : (float)my + Guess(tx - x, tz - z, strength); if (was < 0f) was = 0f; if (!UnityEngine.Mathf.Approximately(t.f, was)) continue;
                    int i = z * w + x; if (one ? x == tx && z == tz : x >= to.minX && x <= to.maxX && z >= to.minZ && z <= to.maxZ && !Out(ref j, i))
                    {
                        while (true) { j.path.Add(new IntVec3(x, 0, z)); steps++; if (x == sx && z == sz) return my; int d = (int)(at[(z >> S) * bw + (x >> S)][(z & Side - 1) << S | x & Side - 1] >> 2 & 7); x -= dx[d]; z -= dz[d]; }
                    }
                    if (done >= all) return 0; uint c = con[i]; int asked = 0, shut = 0;
                    while (c != 0)
                    {
                        int k = BitOperations.TrailingZeroCount(c); c &= c - 1; int nx = x + dx[k], nz = z + dz[k], b = (nz >> S) * bw + (nx >> S), o = (nz & Side - 1) << S | nx & Side - 1; var p = at[b]; uint note = p[o]; if ((note & 3) == 2) continue;
                        uint e = extra[b][o]; if ((ushort)e == 65535) continue; int cost = Math.Max(refs != null ? CostSheets.In(refs, b, o) : grid[nz * w + nx], (int)(ushort)e) + ((e & 0x10000u) != 0 ? 175 : 0); if (cost >= 10000) continue;
                        if (k >= 4)
                        {
                            // both tiles beside a slanting step must be free (each of the four is only looked at once)
                            int a1 = nx > x ? 2 : 3, a2 = nz > z ? 0 : 1; if ((asked >> a1 & 1) == 0) { asked |= 1 << a1; if (Shut(nx, z)) shut |= 1 << a1; } if ((shut >> a1 & 1) != 0) continue; if ((asked >> a2 & 1) == 0) { asked |= 1 << a2; if (Shut(x, nz)) shut |= 1 << a2; } if ((shut >> a2 & 1) != 0) continue; cost += diag;
                        }
                        else cost += card;
                        int g = cost + my; if ((uint)g >= 1u << 27) return -1; if (note != 0 && (int)(note >> 5) <= g) continue; float f = (float)g + Guess(tx - nx, tz - nz, strength); if (f < 0f) f = 0f; if (p == none) p = notes.Take(b); p[o] = (uint)g << 5 | (uint)k << 2 | 1; Put(nz << 16 | nx, f);
                    }
                    done++; me = ref at[(z >> S) * bw + (x >> S)][(z & Side - 1) << S | x & Side - 1]; me = me & ~3u | 2;
                }
                return 0;
                bool Shut(int px, int pz) { int b = (pz >> S) * bw + (px >> S), o = (pz & Side - 1) << S | px & Side - 1; uint e = extra[b][o]; if ((ushort)e == 65535) return true; int q = pz * w + px; if (Math.Max(refs != null ? CostSheets.In(refs, b, o) : grid[q], (int)(ushort)e) + ((e & 0x10000u) != 0 ? 175 : 0) >= 10000) return true; return (build[q >> 6] >> (q & 63) & 1) != 0 || !bash && (fence[q >> 6] >> (q & 63) & 1) != 0; }
            }
            readonly List<(int exit, int cost, int code)> stairs = new List<(int, int, int)>();
            // the same on a map with floors (PathFloors)
            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            public int SearchFloors(ref PathFinderJob j, Extra ex, PathFloors.Way way, out int steps)
            {
                int w = j.indices.SizeX, h = j.indices.SizeZ, sx = j.start.x, sz = j.start.z, tx = j.destCell.x, tz = j.destCell.z, all = w * h, done = 0; steps = 0; var to = j.destRect; bool one = to.Area == 1, bash = j.traverseParams.canBashFences; int card = j.moveTicksCardinal, diag = j.moveTicksDiagonal;
                var grid = (int*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(j.grid); var refs = CostSheets.Of(j.grid, w, h); var con = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(j.connectivity); var build = Words(ref j.buildings); var fence = Words(ref j.fences); if (j.grid.Length < all && refs == null || j.connectivity.Length < all || j.buildings.Length < all || j.fences.Length < all) throw new Exception("the maps are too small");
                notes.Begin(w, h); int bw = notes.bw; var at = notes.at; var none = notes.none; var extra = ex.sheet.at; n = 0; int* dx = DX, dz = DZ; notes.Write(sx, sz) = 1; Put(sz << 16 | sx, 0f);
                while (n > 0)
                {
                    var t = Next(); int x = t.xz & 0xffff, z = t.xz >> 16; ref uint me = ref at[(z >> S) * bw + (x >> S)][(z & Side - 1) << S | x & Side - 1]; if ((me & 3) == 2) continue; int my = (int)(me >> 5); float was = done == 0 ? 0f : (float)my + way.Guess(x, z); if (was < 0f) was = 0f; if (!UnityEngine.Mathf.Approximately(t.f, was)) continue;
                    int i = z * w + x; if (one ? x == tx && z == tz : x >= to.minX && x <= to.maxX && z >= to.minZ && z <= to.maxZ && !Out(ref j, i))
                    {
                        while (true) { j.path.Add(new IntVec3(x, 0, z)); steps++; if (x == sx && z == sz) return my; if (way.jump.TryGetValue(z * w + x, out var came) && came.g == (int)(at[(z >> S) * bw + (x >> S)][(z & Side - 1) << S | x & Side - 1] >> 5)) { way.on.Add((j.path.Length - 1, came.code)); z = came.from / w; x = came.from - z * w; continue; } int d = (int)(at[(z >> S) * bw + (x >> S)][(z & Side - 1) << S | x & Side - 1] >> 2 & 7); x -= dx[d]; z -= dz[d]; }
                    }
                    if (done >= all) return 0; uint c = con[i]; int asked = 0, shut = 0;
                    while (c != 0)
                    {
                        int k = BitOperations.TrailingZeroCount(c); c &= c - 1; int nx = x + dx[k], nz = z + dz[k], b = (nz >> S) * bw + (nx >> S), o = (nz & Side - 1) << S | nx & Side - 1; var p = at[b]; uint note = p[o]; if ((note & 3) == 2) continue;
                        uint e = extra[b][o]; if ((ushort)e == 65535) continue; int cost = Math.Max(refs != null ? CostSheets.In(refs, b, o) : grid[nz * w + nx], (int)(ushort)e) + ((e & 0x10000u) != 0 ? 175 : 0); if (cost >= 10000) continue;
                        if (k >= 4)
                        {
                            // both tiles beside a slanting step must be free (each of the four is only looked at once)
                            int a1 = nx > x ? 2 : 3, a2 = nz > z ? 0 : 1; if ((asked >> a1 & 1) == 0) { asked |= 1 << a1; if (Shut(nx, z)) shut |= 1 << a1; } if ((shut >> a1 & 1) != 0) continue; if ((asked >> a2 & 1) == 0) { asked |= 1 << a2; if (Shut(x, nz)) shut |= 1 << a2; } if ((shut >> a2 & 1) != 0) continue; cost += diag;
                        }
                        else cost += card;
                        int g = cost + my; if ((uint)g >= 1u << 27) return -1; if (note != 0 && (int)(note >> 5) <= g) continue; float f = (float)g + way.Guess(nx, nz); if (f < 0f) f = 0f; if (p == none) p = notes.Take(b); p[o] = (uint)g << 5 | (uint)k << 2 | 1; Put(nz << 16 | nx, f);
                    }
                    way.From(i, stairs); for (int q = 0; q < stairs.Count; q++)
                    {
                        var (exit, price, sign) = stairs[q]; int ez = exit / w, exx = exit - ez * w, b = (ez >> S) * bw + (exx >> S), o = (ez & Side - 1) << S | exx & Side - 1; var p = at[b]; uint note = p[o]; if ((note & 3) == 2) continue; uint e = extra[b][o]; if ((ushort)e == 65535) continue; int cost = Math.Max(refs != null ? CostSheets.In(refs, b, o) : grid[exit], (int)(ushort)e) + ((e & 0x10000u) != 0 ? 175 : 0); if (cost >= 10000) continue;
                        long g = (long)my + cost + price; if (g >= int.MaxValue) continue; if (note != 0 && (int)(note >> 5) <= g) continue; if (g < 0 || g >= 1L << 27) return -1; float f = Math.Max(0f, (float)(int)g + way.Guess(exx, ez)); if (p == none) p = notes.Take(b); p[o] = (uint)g << 5 | 1; Put(ez << 16 | exx, f); way.jump[exit] = (i, (int)g, sign);
                    }
                    done++; me = ref at[(z >> S) * bw + (x >> S)][(z & Side - 1) << S | x & Side - 1]; me = me & ~3u | 2;
                }
                return 0;
                bool Shut(int px, int pz) { int b = (pz >> S) * bw + (px >> S), o = (pz & Side - 1) << S | px & Side - 1; uint e = extra[b][o]; if ((ushort)e == 65535) return true; int q = pz * w + px; if (Math.Max(refs != null ? CostSheets.In(refs, b, o) : grid[q], (int)(ushort)e) + ((e & 0x10000u) != 0 ? 175 : 0) >= 10000) return true; return (build[q >> 6] >> (q & 63) & 1) != 0 || !bash && (fence[q >> 6] >> (q & 63) & 1) != 0; }
            }
            static bool Out(ref PathFinderJob j, int i) { var l = j.excludedRectIndices; for (int k = 0; k < l.Length; k++) if (l[k] == i) return true; return false; }
        }
        static readonly int* DX = Dirs(0), DZ = Dirs(1); static int* Dirs(int which) { var p = (int*)NativeMemory.AlignedAlloc(64, 64); for (int k = 0; k < 8; k++) { var o = CellConnectionExtensions.OffsetFromBitIndex[k]; p[k] = which == 0 ? o.x : o.z; if ((o.x != 0 && o.z != 0) != k >= 4 || k == 0 && o.z != 1 || k == 1 && o.z != -1 || k == 2 && o.x != 1 || k == 3 && o.x != -1 || (int)CellConnectionExtensions.FlagFromBitIndex[k] != 1 << k) throw new Exception("the directions are in another order"); } return p; }

        [ThreadStatic] static Desk desk; [ThreadStatic] static bool gameWay; static readonly List<Desk> desks = new List<Desk>();
        public static int Compare; public static long searches, tooLarge, compared, differ, failed, steps; public static string Differ = "";
        public static void Zero() { searches = tooLarge = compared = differ = failed = steps = 0; Differ = ""; }
        public static long Bytes { get { long n = 0; lock (desks) foreach (var d in desks) n += d.Bytes; return n; } }

        static void Run(ref PathFinderJob j, Extra x)
        {
            j.path.Clear(); j.result.Value = default; var d = desk ??= new Desk(); while (Interlocked.CompareExchange(ref d.busy, 1, 0) != 0) Thread.Yield(); if (!d.listed) lock (desks) { d.listed = true; desks.Add(d); } int cost; long turn = Interlocked.Increment(ref searches);
            PathFloors.Way way = null; try { way = PathFloors.Of(ref j); int s; cost = way == null ? d.Search(ref j, x, out s) : d.SearchFloors(ref j, x, way, out s); Interlocked.Add(ref steps, s); }
            catch (Exception e) { Interlocked.Increment(ref failed); MapWork.Fail("a path search", e); cost = -1; } finally { Volatile.Write(ref d.busy, 0); }
            if (cost < 0) { if (failed == 0) Interlocked.Increment(ref tooLarge); j.path.Clear(); if (way != null) PathFloors.GiveBack(j.path, way); Game(ref j, x, j.path, j.result); return; }
            j.result.Value = new PathFinderJob.ResultData { pathCost = cost }; if (way != null) PathFloors.Finish(ref j, way);
            if (Compare > 0 && turn % Compare == 0)
            {
                var p = new NativeList<IntVec3>(256, Allocator.Persistent); var r = new NativeReference<PathFinderJob.ResultData>(Allocator.Persistent); if (way != null) PathFloors.GiveBack(p, way); Game(ref j, x, p, r); bool same = r.Value.pathCost == j.result.Value.pathCost && p.Length == j.path.Length; for (int i = 0; same && i < p.Length; i++) same = p[i] == j.path[i]; Interlocked.Increment(ref compared);
                if (!same) { if (Interlocked.Increment(ref differ) <= 5) lock (desks) Differ += $" {j.start} to {j.destCell}: game {p.Length} steps, cost {r.Value.pathCost}, here {j.path.Length}, {cost};"; } p.Dispose(); r.Dispose();
            }
        }
        // the game's own search, with memory of its own for this one path
        static void Game(ref PathFinderJob j, Extra x, NativeList<IntVec3> path, NativeReference<PathFinderJob.ResultData> result)
        {
            int n = x.w * x.h; var batch = PathFinder.JobBatchState.AllocateNew(n); var costs = new NativeArray<ushort>(n, Allocator.Persistent, NativeArrayOptions.ClearMemory); var blocks = new NativeArray<bool>(n, Allocator.Persistent, NativeArrayOptions.ClearMemory); PathNotes.Drop((IntPtr)batch.calcGrid.GetUnsafePtr()); NativeArray<int> all = default;
            try { for (int i = 0; i < n; i++) { uint e = x.sheet.Read(i); if (e != 0) { costs[i] = (ushort)e; blocks[i] = (e & 0x10000u) != 0; } } var g = j; g.calcGrid = batch.calcGrid; g.frontier = batch.frontier; g.providerCost = costs.AsReadOnly(); g.blocked = blocks.AsReadOnly(); g.path = path; g.result = result; var refs = CostSheets.Of(j.grid, x.w, x.h); if (refs != null) g.grid = (all = CostSheets.Full(refs, x.w, x.h)).AsReadOnly(); gameWay = true; g.Execute(); }
            finally { gameWay = false; if (all.IsCreated) all.Dispose(); PathNotes.Drop((IntPtr)batch.calcGrid.GetUnsafePtr()); batch.Dispose(); costs.Dispose(); blocks.Dispose(); }
        }
        public static string Report(long ticks) => searches == 0 ? "path search in blocks: not used" + (Why == "" ? "" : " (" + Why + ")") : $"path search in blocks: {searches:N0} searches ({searches / (double)Math.Max(1, ticks):0.0} a tick), {steps / Math.Max(1, searches):N0} steps on average; notes of {desks.Count} cores {Bytes / 1048576.0:0.0} MB; numbers too large {tooLarge}, failed {failed}{(PathFloors.searches > 0 ? $"; {PathFloors.searches:N0} with stairs in reach, {PathFloors.jumps:N0} stairs taken, {PathFloors.rerun:N0} searched again without short cuts" : "")}{(PathFloors.Why == "" ? "" : "; floors: " + PathFloors.Why)}{(compared > 0 ? $"; asked the game too {compared:N0}, different {differ}{Differ}" : "")}";
    }
}
