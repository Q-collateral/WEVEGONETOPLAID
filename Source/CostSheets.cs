using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // A map of costs as references into a table. The path finder keeps, for every kind of walker, what each tile costs: 4 bytes a tile, 103 MB for each kind on a map of 27 million tiles, seven or eight kinds at a time. Most of a map costs the same over long stretches (rock, open air, soil),
    // and most kinds of walkers pay the same for most tiles.
    //  - The map is cut into squares of 16 x 16 tiles, the same as in the search (PathSearch). For each square there is one number: below zero it is the cost of all its tiles, otherwise the place of a table with its 256 costs.
    //  - A table can belong to several maps. Whoever changes a tile in it takes a copy first, if somebody else uses it too. So a new kind of walker, made from a similar one, only needs the squares in which it differs.
    // Where the game hands a map of costs on, it gets a tiny list whose content says that this is one of these maps.
    public static unsafe class CostSheets
    {
        const int S = 4, Side = 1 << S, Tiles = Side * Side, Head = 16, Size = Head + Tiles * 4, PerSlab = 256; const long Magic = 0x47545043_53485431;
        // ---------------- the tables
        static readonly object gate = new object(); static readonly Stack<IntPtr> free = new Stack<IntPtr>(); static readonly List<IntPtr> slabs = new List<IntPtr>(); static int inUse; public static long taken, copied, shared, uniform; public static int Maps;
        public static long Bytes => slabs.Count * (long)PerSlab * Size; public static int InUse => inUse; public static void Zero() { taken = copied = shared = uniform = 0; }
        static int* Take()
        {
            lock (gate)
            {
                if (free.Count == 0) { var s = (byte*)NativeMemory.AlignedAlloc(PerSlab * Size, 64); slabs.Add((IntPtr)s); for (int i = PerSlab - 1; i >= 0; i--) free.Push((IntPtr)(s + i * Size + Head)); }
                inUse++; taken++; var p = (int*)free.Pop(); p[-4] = 1; return p;
            }
        }
        static void Leave(long r) { if (r < 0) return; var p = (int*)r; if (Interlocked.Decrement(ref p[-4]) != 0) return; lock (gate) { free.Push((IntPtr)p); if (--inUse == 0 && slabs.Count > 4) { foreach (var s in slabs) NativeMemory.AlignedFree((void*)s); slabs.Clear(); free.Clear(); } } }
        static void Join(long r) { if (r >= 0) Interlocked.Increment(ref ((int*)r)[-4]); }

        // ---------------- the maps
        public static int Squares(int w, int h) => ((w + Side - 1) >> S) * ((h + Side - 1) >> S);
        static int Length(int w, int h) => 4 + 2 * Squares(w, h);
        public static bool Fits(int w, int h) => w * (long)h >= 4096 && Length(w, h) < w * h;
        public static NativeArray<int> New(int w, int h) { var a = new NativeArray<int>(Length(w, h), Allocator.Persistent, NativeArrayOptions.UninitializedMemory); var p = (long*)a.GetUnsafePtr(); p[0] = Magic; p[1] = Squares(w, h); for (long i = 0; i < p[1]; i++) p[2 + i] = ~10000L; Interlocked.Increment(ref Maps); return a; }
        // the references of a map, or null if this is an ordinary list with a cost for each tile
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static long* Of(void* p, int length, int w, int h) => length == Length(w, h) && length != w * h && ((long*)p)[0] == Magic ? (long*)p + 2 : null;
        public static long* Of(in NativeArray<int> a, int w, int h) => Of(a.GetUnsafeReadOnlyPtr(), a.Length, w, h);
        public static long* Of(in NativeArray<int>.ReadOnly a, int w, int h) => Of(a.GetUnsafeReadOnlyPtr(), a.Length, w, h);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int In(long* at, int square, int tile) { long r = at[square]; return r < 0 ? (int)~r : ((int*)r)[tile]; }
        public static int Read(long* at, int w, int i) { int z = i / w, x = i - z * w; return In(at, (z >> S) * ((w + Side - 1) >> S) + (x >> S), (z & Side - 1) << S | x & Side - 1); }
        // (whoever writes is the only one who works with this map at that moment; the tables in it may be somebody else's as well)
        public static void Write(long* at, int w, int i, int v)
        {
            int z = i / w, x = i - z * w, o = (z & Side - 1) << S | x & Side - 1; ref long r = ref at[(z >> S) * ((w + Side - 1) >> S) + (x >> S)]; long was = r; int* p;
            if (was < 0) { if ((int)~was == v) return; p = Take(); new Span<int>(p, Tiles).Fill((int)~was); r = (long)p; }
            else { p = (int*)was; if (p[o] == v) return; if (Volatile.Read(ref p[-4]) != 1) { var n = Take(); Buffer.MemoryCopy(p, n, Tiles * 4, Tiles * 4); r = (long)n; Leave(was); p = n; Interlocked.Increment(ref copied); } }
            p[o] = v;
        }
        // a whole square: one number if all its tiles cost the same
        static void WriteSquare(long* at, int b, int* costs, int nx, int nz)
        {
            int first = costs[0]; bool same = true; for (int z = 0; same && z < nz; z++) same = new ReadOnlySpan<int>(costs + (z << S), nx).IndexOfAnyExcept(first) < 0; long was = at[b];
            if (same) { at[b] = ~(long)first; Leave(was); Interlocked.Increment(ref uniform); return; }
            if (nx < Side || nz < Side) for (int z = 0; z < Side; z++) for (int x = 0; x < Side; x++) if (x >= nx || z >= nz) costs[z << S | x] = first;
            if (was >= 0 && Volatile.Read(ref ((int*)was)[-4]) == 1) { Buffer.MemoryCopy(costs, (int*)was, Tiles * 4, Tiles * 4); return; } var p = Take(); Buffer.MemoryCopy(costs, p, Tiles * 4, Tiles * 4); at[b] = (long)p; Leave(was);
        }
        public static void Copy(long* from, long* to, int squares) { for (int b = 0; b < squares; b++) { long r = from[b], was = to[b]; if (r == was) continue; Join(r); to[b] = r; Leave(was); } }
        // every square of one map that is the same in another: from now on the same table
        public static int Share(long* a, long* other, int from, int to)
        {
            int n = 0; for (int b = from; b < to; b++) { long x = a[b], y = other[b]; if (x == y || x < 0 || y < 0 || !new ReadOnlySpan<int>((int*)x, Tiles).SequenceEqual(new ReadOnlySpan<int>((int*)y, Tiles))) continue; Join(y); a[b] = y; Leave(x); n++; } shared += n; return n;
        }
        // give the tables back; the map itself stays (and is everywhere impassable)
        public static void Clear(in NativeArray<int> a) { if (!a.IsCreated || a.Length < 4) return; var p = (long*)a.GetUnsafePtr(); if (p[0] != Magic || a.Length != 4 + 2 * p[1]) return; for (long i = 0; i < p[1]; i++) { long r = p[2 + i]; p[2 + i] = ~10000L; Leave(r); } }
        public static void Drop(NativeArray<int> a) { if (!a.IsCreated) return; bool mine = a.Length >= 4 && ((long*)a.GetUnsafePtr())[0] == Magic; if (mine) { Clear(a); Interlocked.Decrement(ref Maps); } a.Dispose(); }
        public static NativeArray<int> Full(long* at, int w, int h) { var a = new NativeArray<int>(w * h, Allocator.Persistent, NativeArrayOptions.UninitializedMemory); Unfold(at, w, h, (int*)a.GetUnsafePtr()); return a; }
        static void Unfold(long* at, int w, int h, int* to) { int bw = (w + Side - 1) >> S; for (int z = 0; z < h; z++) { var row = to + (long)z * w; for (int bx = 0, x = 0; x < w; bx++, x += Side) { long r = at[(z >> S) * bw + bx]; int n = Math.Min(Side, w - x); if (r < 0) new Span<int>(row + x, n).Fill((int)~r); else Buffer.MemoryCopy((int*)r + ((z & Side - 1) << S), row + x, n * 4, n * 4); } } }
        public static void From(int* full, long* at, int w, int h) { int bw = (w + Side - 1) >> S; int* c = stackalloc int[Tiles]; for (int b = 0, n = Squares(w, h); b < n; b++) { int x0 = b % bw << S, z0 = b / bw << S, nx = Math.Min(Side, w - x0), nz = Math.Min(Side, h - z0); for (int z = 0; z < nz; z++) Buffer.MemoryCopy(full + (long)(z0 + z) * w + x0, c + (z << S), nx * 4, nx * 4); WriteSquare(at, b, c, nx, nz); } }

        // ---------------- worked out by the game's own formula
        // The game's job writes the cost of tile i to place i of a list. It is given a list that begins i places before the one number (or row) that is wanted, so it writes right there; only that one place is ever touched.
        static class Over<T> where T : struct { [UnsafeAccessor(UnsafeAccessorKind.Constructor)] public static extern NativeArray<T> At(void* at, int length, Allocator allocator, bool owns); }
        public static int Cost(ref PathGridJob job, int i, int cells) { int v = 0; job.grid = Over<int>.At(&v - i, cells, Allocator.None, false); job.Execute(i); return v; }
        public static void Again(ref PathGridJob job, long* at, int w, int cells, int i) => Write(at, w, i, Cost(ref job, i, cells));
        public static void Square(ref PathGridJob job, long* at, int w, int h, int b)
        {
            int bw = (w + Side - 1) >> S, x0 = b % bw << S, z0 = b / bw << S, nx = Math.Min(Side, w - x0), nz = Math.Min(Side, h - z0), cells = w * h; int* c = stackalloc int[Tiles];
            for (int z = 0; z < nz; z++) { int i = (z0 + z) * w + x0; job.grid = Over<int>.At(c + (z << S) - i, cells, Allocator.None, false); for (int x = 0; x < nx; x++) job.Execute(i + x); }
            WriteSquare(at, b, c, nx, nz);
        }
        public struct Whole : IJobParallelFor { public PathGridJob job; [NativeDisableUnsafePtrRestriction] public long* at; public int w, h; public void Execute(int b) { var j = job; Square(ref j, at, w, h, b); } }
        public static string Report() => Maps == 0 && taken == 0 ? "" : $"costs as references: {Maps} maps, {inUse:N0} tables of 256 tiles, {Bytes / 1048576.0:0} MB in all; copied before a change {copied:N0}, found to be the same in two maps {shared:N0}";
    }
}
