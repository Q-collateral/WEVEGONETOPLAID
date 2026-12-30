using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // The layout of a very big map as one number for each tile.
    // The game keeps six lists with a pointer for every tile: the ground, the layer under it, the foundation, the ground for a while (ice, flood), the paint and the roof. 8 bytes each, 48 a tile: 1.24 GB on a map with 27 million tiles, and each clean-up of
    // the memory goes through all of it. But the same things lie on top of each other again and again: a map with 16 floors and 332 mods has 765 different tiles in all.
    //  - Every different combination gets a number once. A tile holds that number (2 bytes), and a small table says what it stands for.
    //  - The map is cut into strips of 64 rows. Strips of floors nobody has opened are packed: squares of 64 x 64 in one small array, each 8 x 8 in it either one kind, or a list of its kinds with 1, 2, 4 or 8 bits a tile. A change opens the strip again.
    //  - Everybody asks the same functions of the game as before. The few functions that look into the lists themselves, in the game and in other mods, ask here instead. The lists of the game stay as lists without room: whoever isn't known here gets an error, not a wrong answer.
    // Maps below 4 million tiles (2000 x 2000) keep the game's lists. Saves are the same, letter for letter.
    public static unsafe class TileNumbers
    {
        internal const int Top = 0, Under = 1, Found = 2, Temp = 3, Color = 4, Roof = 5, Layers = 6;
        public interface INo { static abstract int V { get; } }
        public struct LTop : INo { public static int V => Top; } public struct LUnder : INo { public static int V => Under; } public struct LFound : INo { public static int V => Found; } public struct LTemp : INo { public static int V => Temp; } public struct LColor : INo { public static int V => Color; } public struct LRoof : INo { public static int V => Roof; }
        static readonly Type[] layer = { typeof(LTop), typeof(LUnder), typeof(LFound), typeof(LTemp), typeof(LColor), typeof(LRoof) }; static readonly string[] label = { "topGrid", "underGrid", "foundationGrid", "tempGrid", "colorGrid", "roofs" };
        public static bool On; public static int Big = 4_000_000; public static string Said = ""; public static long made, opened, packedStrips, renumbered; public static double packMs, openMs;

        // ---------------------------------------------------------------- one map
        internal sealed class State { public ushort[][] flat; public ushort[][][] packed; public readonly Def[][] tab = new Def[Layers][]; public Def[] top, under, found, temp, color, roof, shown, bare; public int kinds; public Dictionary<Key, int> known = new Dictionary<Key, int>(); public ulong[] jump = new ulong[1 << 14]; public Dictionary<ushort, ushort[]> same = new Dictionary<ushort, ushort[]>(); }
        internal readonly struct Key : IEquatable<Key>
        {
            readonly Def a, b, c, d, e, f; public Key(Def a, Def b, Def c, Def d, Def e, Def f) { this.a = a; this.b = b; this.c = c; this.d = d; this.e = e; this.f = f; }
            public bool Equals(Key o) => ReferenceEquals(a, o.a) && ReferenceEquals(b, o.b) && ReferenceEquals(c, o.c) && ReferenceEquals(d, o.d) && ReferenceEquals(e, o.e) && ReferenceEquals(f, o.f); public override bool Equals(object o) => o is Key k && Equals(k);
            public override int GetHashCode() { int h = 17; foreach (var x in new[] { a, b, c, d, e, f }) h = h * 31 + (x == null ? 0 : RuntimeHelpers.GetHashCode(x)); return h; }
        }
        internal sealed class Sheet
        {
            public readonly int n, w, strip, strips, parts; readonly ulong inv, invW; public volatile State st; public int[] touched; public int now; public int next; readonly object gate = new object(); const int One = 0x8000, Most = 60000;
            public Sheet(int n, int w) { this.n = n; this.w = w; strip = w * 64; strips = (n + strip - 1) / strip; parts = (w + 63) >> 6; inv = (1UL << 46) / (uint)strip + 1; invW = (1UL << 40) / (uint)w + 1; touched = new int[strips]; var s = new State { flat = new ushort[strips][], packed = new ushort[strips][][] }; Room(s, 256); Add(s, default, null, null, null, null, null, null); st = s; var none = AllOf(s, 0); for (int i = 0; i < strips; i++) s.packed[i] = none; }
            static void Room(State s, int m) { Def[] G(Def[] a) { var b = new Def[m]; if (a != null) Array.Copy(a, b, Math.Min(a.Length, m)); return b; } s.shown = G(s.shown); s.bare = G(s.bare); s.tab[0] = s.top = G(s.top); s.tab[1] = s.under = G(s.under); s.tab[2] = s.found = G(s.found); s.tab[3] = s.temp = G(s.temp); s.tab[4] = s.color = G(s.color); s.tab[5] = s.roof = G(s.roof); }
            static int Add(State s, Key k, Def a, Def b, Def c, Def d, Def e, Def f) { int i = s.kinds; if (i == s.top.Length) Room(s, Math.Min(i * 2, 32768)); s.top[i] = a; s.under[i] = b; s.found[i] = c; s.temp[i] = d; s.color[i] = e; s.roof[i] = f; var bare = b == null && c != null ? c : a; s.bare[i] = bare; s.shown[i] = d ?? bare; Thread.MemoryBarrier(); s.kinds = i + 1; s.known[k] = i; return i; }
            ushort[][] AllOf(State s, int id) { var a = new ushort[parts][]; Array.Fill(a, Same(s, (ushort)id)); return a; }
            static ushort[] Same(State s, ushort id) { if (!s.same.TryGetValue(id, out var a)) { a = new ushort[64]; Array.Fill(a, (ushort)(One | id)); s.same[id] = a; } return a; }

            [MethodImpl(MethodImplOptions.AggressiveInlining)] int Strip(int i) => (int)((uint)i * inv >> 46);
            [MethodImpl(MethodImplOptions.AggressiveInlining)] public int Id(State s, int i) { if ((uint)i >= (uint)n) Outside(); int q = Strip(i), o = i - q * strip; var f = s.flat[q]; return f != null ? f[o] : Packed(s, q, o); }
            static void Outside() => throw new IndexOutOfRangeException();
            int Packed(State s, int q, int o)
            {
                for (; ; ) { var p = s.packed[q]; if (p == null) { var f = Volatile.Read(ref s.flat[q]); if (f != null) return f[o]; continue; } int z = (int)((uint)o * invW >> 40), x = o - z * w; return In(p[x >> 6], x & 63, z); }
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)] static int In(ushort[] a, int x, int z) { int h = a[(z >> 3) << 3 | x >> 3]; if (h >= One) return h & 0x7fff; int c = h >> 13, s = (z & 7) << 3 | x & 7; h &= 0x1fff; int bit = s << c, k = a[h + (bit >> 4)] >> (bit & 15) & (1 << (1 << c)) - 1; return a[h + (4 << c) + k]; }

            [MethodImpl(MethodImplOptions.AggressiveInlining)] static Def Of(State s, int l, int id) => (l switch { Top => s.top, Under => s.under, Found => s.found, Temp => s.temp, Color => s.color, _ => s.roof })[id];
            [MethodImpl(MethodImplOptions.AggressiveInlining)] public Def Read(int l, int i) { var s = st; return Of(s, l, Id(s, i)); }
            public TerrainDef Shown(int i) { var s = st; return Unsafe.As<TerrainDef>(s.shown[Id(s, i)]) ?? TerrainDefOf.Soil; }
            public TerrainDef Bare(int i) { var s = st; return Unsafe.As<TerrainDef>(s.bare[Id(s, i)]) ?? TerrainDefOf.Soil; }

            public void Write(int l, int i, Def v)
            {
                if ((uint)i >= (uint)n) Outside(); var s = st; int q = Strip(i), o = i - q * strip; var f = s.flat[q]; int old = f != null ? f[o] : Packed(s, q, o); if (ReferenceEquals(Of(s, l, old), v)) return; int id = Next(s, old, l, v); if (f == null) f = Open(s, q); f[o] = (ushort)id; touched[q] = now;
            }
            // the number of the same tile with one layer changed
            int Next(State s, int old, int l, Def v)
            {
                ulong key = ((ulong)(uint)old << 19 | (ulong)(uint)l << 16 | (v == null ? 0u : v.shortHash)) + 1; ref ulong e = ref s.jump[(int)(key * 0x9E3779B97F4A7C15UL >> 50)]; ulong x = Volatile.Read(ref e); if (x >> 16 == key && ReferenceEquals(Of(s, l, (int)(x & 0xffff)), v)) return (int)(x & 0xffff);
                lock (gate)
                {
                    Def D(int k) => k == l ? v : Of(s, k, old); Def a = D(0), b = D(1), c = D(2), d = D(3), r = D(4), f = D(5); var k = new Key(a, b, c, d, r, f); if (!s.known.TryGetValue(k, out int to)) { if (s.kinds >= 32767) throw new InvalidOperationException("more than 32,767 different tiles"); to = Add(s, k, a, b, c, d, r, f); } Volatile.Write(ref e, key << 16 | (uint)to); return to;
                }
            }
            // the same thing on a whole run of tiles
            public void Fill(int l, int from, int to, Def v)
            {
                var s = st; int was = -1, id = 0; bool same = true; for (int i = 0; i < s.kinds && same; i++) same = ReferenceEquals(Of(s, l, i), v); if (same) return; while (from < to) { int q = Strip(from), o = from - q * strip, e = Math.Min(strip, o + to - from); from += e - o; var f = s.flat[q]; if (f == null) { bool all = true; for (int k = o; k < e && all; k++) all = ReferenceEquals(Of(s, l, Packed(s, q, k)), v); if (all) continue; f = Open(s, q); } for (int k = o; k < e; k++) { int old = f[k]; if (old != was) { was = old; id = ReferenceEquals(Of(s, l, old), v) ? old : Next(s, old, l, v); } f[k] = (ushort)id; } touched[q] = now; }
            }
            ushort[] Open(State s, int q)
            {
                lock (gate)
                {
                    var f = s.flat[q]; if (f != null) return f; double t = Ms(); int rows = Math.Min(64, (n - q * strip) / w); f = new ushort[strip]; var p = s.packed[q]; for (int c = 0; c < parts; c++) { var a = p[c]; int x0 = c * 64, wide = Math.Min(64, w - x0); for (int z = 0; z < rows; z += 8) for (int x = 0; x < wide; x += 8) { int h = a[z | x >> 3], ww = Math.Min(8, wide - x); if (h >= One) { if ((h & 0x7fff) != 0) for (int k = 0; k < 8 && z + k < rows; k++) f.AsSpan((z + k) * w + x0 + x, ww).Fill((ushort)(h & 0x7fff)); } else for (int k = 0; k < 8 && z + k < rows; k++) for (int m = 0; m < ww; m++) f[(z + k) * w + x0 + x + m] = (ushort)In(a, x + m, z + k); } }
                    Volatile.Write(ref s.flat[q], f); Volatile.Write(ref s.packed[q], null); opened++; openMs += Ms() - t; return f;
                }
            }
            [ThreadStatic] static ushort[] buf; [ThreadStatic] static byte[] slot; [ThreadStatic] static ushort[] list;
            public bool Pack(int q)
            {
                var s = st; var f = s.flat[q]; if (f == null) return false; double t = Ms(); int rows = Math.Min(64, (n - q * strip) / w); buf ??= new ushort[64 + 64 * 68]; slot ??= new byte[32768]; list ??= new ushort[256]; var p = new ushort[parts][]; ushort* e = stackalloc ushort[64];
                for (int c = 0; c < parts; c++)
                {
                    int x0 = c * 64, wide = Math.Min(64, w - x0), at = 64; bool one = true; int first = f[x0];
                    for (int b = 0; b < 64; b++)
                    {
                        int bz = (b >> 3) * 8, bx = (b & 7) * 8, kinds = 0; if (bz >= rows || bx >= wide) { buf[b] = (ushort)(One | first); continue; }     // (beyond the edge: nobody asks)
                        for (int k = 0; k < 64; k++) { ushort v = f[Math.Min(bz + (k >> 3), rows - 1) * w + x0 + Math.Min(bx + (k & 7), wide - 1)]; e[k] = v; if (slot[v] == 0) { if (kinds == 255) return false; list[kinds++] = v; slot[v] = (byte)kinds; } }
                        if (kinds == 1) { slot[list[0]] = 0; buf[b] = (ushort)(One | list[0]); one &= list[0] == first; continue; } one = false;
                        int bits = kinds <= 2 ? 0 : kinds <= 4 ? 1 : kinds <= 16 ? 2 : 3, words = 4 << bits; buf[b] = (ushort)(bits << 13 | at); buf.AsSpan(at, words).Clear(); for (int k = 0; k < 64; k++) buf[at + (k << bits >> 4)] |= (ushort)(slot[e[k]] - 1 << (k << bits & 15)); at += words; for (int k = 0; k < kinds; k++) { buf[at++] = list[k]; slot[list[k]] = 0; }
                    }
                    p[c] = one ? Same(s, (ushort)first) : buf.AsSpan(0, at).ToArray();
                }
                Volatile.Write(ref s.packed[q], p); Volatile.Write(ref s.flat[q], null); packedStrips++; packMs += Ms() - t; return true;
            }
            // numbers no tile has any more are given back (a map that is built on for years makes new combinations all the time)
            public void Tidy(int above)
            {
                var s = st; if (s.kinds < above) return; lock (gate)
                {
                    var used = new bool[s.kinds]; used[0] = true; foreach (var f in s.flat) if (f != null) foreach (var v in f) used[v] = true; foreach (var p in s.packed) if (p != null) foreach (var a in p) for (int b = 0; b < 64; b++) { int h = a[b]; if (h >= One) { used[h & 0x7fff] = true; continue; } int c = h >> 13, end = Kinds(a, h); for (int k = (h & 0x1fff) + (4 << c); k < end; k++) used[a[k]] = true; }
                    var to = new ushort[s.kinds]; var t = new State { flat = new ushort[strips][], packed = new ushort[strips][][] }; Room(t, 256); for (int i = 0; i < s.kinds; i++) if (used[i]) to[i] = (ushort)Add(t, new Key(s.top[i], s.under[i], s.found[i], s.temp[i], s.color[i], s.roof[i]), s.top[i], s.under[i], s.found[i], s.temp[i], s.color[i], s.roof[i]);
                    var twin = new Dictionary<ushort[], ushort[]>(); for (int q = 0; q < strips; q++) { if (s.flat[q] is { } f) { var g = new ushort[f.Length]; for (int i = 0; i < f.Length; i++) g[i] = to[f[i]]; t.flat[q] = g; } else { var p = s.packed[q]; var r = new ushort[parts][]; for (int c = 0; c < parts; c++) { if (!twin.TryGetValue(p[c], out var a)) { a = (ushort[])p[c].Clone(); for (int b = 0; b < 64; b++) { int h = a[b]; if (h >= One) { a[b] = (ushort)(One | to[h & 0x7fff]); continue; } int end = Kinds(p[c], h); for (int k = (h & 0x1fff) + (4 << (h >> 13)); k < end; k++) a[k] = to[a[k]]; } twin[p[c]] = a; if (a.Length == 64 && s.same.TryGetValue((ushort)(p[c][0] & 0x7fff), out var sm) && ReferenceEquals(sm, p[c])) t.same[(ushort)(a[0] & 0x7fff)] = a; } r[c] = a; } t.packed[q] = r; } }
                    st = t; renumbered++;
                }
            }
            // where the list of kinds of a mixed square ends: where the next one begins
            static int Kinds(ushort[] a, int h) { int at = h & 0x1fff, end = a.Length; for (int b = 0; b < 64; b++) if (a[b] < One) { int o = a[b] & 0x1fff; if (o > at && o < end) end = o; } return end; }
            public long Bytes { get { var s = st; long b = strips * 16L + s.top.Length * 64L + 131072; var seen = new HashSet<ushort[]>(); foreach (var f in s.flat) if (f != null) b += 24 + f.Length * 2L; foreach (var p in s.packed) if (p != null) { b += 24 + p.Length * 8L; foreach (var a in p) if (seen.Add(a)) b += 24 + a.Length * 2L; } return b; } }
            public int OpenStrips => st.flat.Count(f => f != null);
            // how far the same thing goes on from here (what is shown)
            public int Run(int from, int end, TerrainDef t)
            {
                var s = st; while (from < end) { int q = Strip(from), o = from - q * strip, e = Math.Min(strip, o + end - from); var f = s.flat[q]; if (f == null) { for (; o < e; o++, from++) if (!ReferenceEquals(s.shown[Packed(s, q, o)] ?? TerrainDefOf.Soil, t)) return from; continue; } while (o < e) { ushort id = f[o]; if (!ReferenceEquals(s.shown[id] ?? TerrainDefOf.Soil, t)) return from; int k = f.AsSpan(o, e - o).IndexOfAnyExcept(id); if (k < 0) k = e - o; o += k; from += k; } } return end;
            }
            public byte[] Hashes(int l) { var s = st; var h = new ushort[s.kinds]; for (int i = 0; i < h.Length; i++) h[i] = Of(s, l, i)?.shortHash ?? 0; var b = new byte[n * 2]; WorkScheduler.For(strips, 4, (x, y) => { var o = MemoryMarshal.Cast<byte, ushort>(b.AsSpan()); for (int q = x; q < y; q++) { int at = q * strip, m = Math.Min(strip, n - at); var f = s.flat[q]; if (f != null) for (int i = 0; i < m; i++) o[at + i] = h[f[i]]; else for (int i = 0; i < m; i++) o[at + i] = h[Packed(s, q, i)]; } }); return b; }
        }
        static double Ms() => System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        // ---------------------------------------------------------------- which list without room belongs to which map
        sealed class Link { public object arr; public Sheet s; public int l; } static readonly Link[] last = new Link[Layers]; static readonly ConditionalWeakTable<object, Link> links = new ConditionalWeakTable<object, Link>(); static readonly ConditionalWeakTable<Map, Sheet> sheets = new ConditionalWeakTable<Map, Sheet>(); static Link any;
        public static void Forget() { Array.Clear(last, 0, Layers); any = null; }
        internal static Sheet Of(Map m) => m != null && sheets.TryGetValue(m, out var s) ? s : null;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static Sheet Of(object a, int l) { var k = last[l]; return k != null && ReferenceEquals(k.arr, a) ? k.s : Find(a, l); }
        static Sheet Find(object a, int l) { if (!links.TryGetValue(a, out var k)) throw new IndexOutOfRangeException(); last[l] = k; return k.s; }
        public static E Get<L, E>(E[] a, int i) where L : INo where E : Def => a.Length != 0 ? a[i] : Unsafe.As<E>(Of(a, L.V).Read(L.V, i));
        public static void Set<L, E>(E[] a, int i, E v) where L : INo where E : Def { if (a.Length != 0) a[i] = v; else Of(a, L.V).Write(L.V, i, v); }
        public static int Len<L, E>(E[] a) where L : INo where E : Def => a.Length != 0 ? a.Length : Of(a, L.V).n;
        static Link Any(object a) { var k = any; if (k != null && ReferenceEquals(k.arr, a)) return k; if (!links.TryGetValue(a, out k)) throw new IndexOutOfRangeException(); return any = k; }
        public static E GetAny<E>(E[] a, int i) where E : Def { if (a.Length != 0) return a[i]; var k = Any(a); return Unsafe.As<E>(k.s.Read(k.l, i)); }
        public static void SetAny<E>(E[] a, int i, E v) where E : Def { if (a.Length != 0) { a[i] = v; return; } var k = Any(a); k.s.Write(k.l, i, v); }
        public static int LenAny<E>(E[] a) where E : Def => a.Length != 0 ? a.Length : links.TryGetValue(a, out var k) ? k.s.n : 0;
        public static TerrainDef Shown(TerrainDef[] a, int i) => Of(a, Top).Shown(i); public static TerrainDef Bare(TerrainDef[] a, int i) => Of(a, Top).Bare(i);
        [ThreadStatic] static int wanted;
        // (only with a mod for floors, or once such a map was there: nobody else needs any of this)
        public static bool Always; public static bool Wanted => Always || PlaidMod.Settings.bigMapSeen || AccessTools.TypeByName("AsAboveSoBelow.ABBands") != null;
        public static E[] Make<L, E>(int n) where L : INo where E : Def { if (n < Big || !On) return new E[n]; wanted = n; return new E[0]; }
        public static void Keep<L, E>(object own, E[] a) where L : INo where E : Def
        {
            if (a == null || a.Length != 0 || wanted == 0) return; int n = wanted; wanted = 0; var m = own is TerrainGrid t ? t.map : ((RoofGrid)own).map; if (!sheets.TryGetValue(m, out var s) || s.n != n) { s = new Sheet(n, m.Size.x); sheets.Remove(m); sheets.Add(m, s); made++; } else s.Fill(L.V, 0, n, null);
            var k = new Link { arr = a, s = s, l = L.V }; links.Remove(a); links.Add(a, k); last[L.V] = k;
        }

        // ---------------------------------------------------------------- for this mod's own functions: the list, wherever it is
        public readonly struct View<E> where E : Def
        {
            public readonly E[] a; readonly Sheet s; readonly int l; internal View(E[] a, Sheet s, int l) { this.a = a; this.s = s; this.l = l; } public bool IsList => s == null; public int Length => s == null ? a.Length : s.n; public bool There => a != null;
            public E this[int i] { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => s == null ? a[i] : Unsafe.As<E>(s.Read(l, i)); [MethodImpl(MethodImplOptions.AggressiveInlining)] set { if (s == null) a[i] = value; else s.Write(l, i, value); } }
        }
        static View<E> Look<E>(E[] a, Map m, int l) where E : Def => new View<E>(a, a != null && a.Length == 0 ? Of(m) : null, l);
        public static View<TerrainDef> Tops(Map m) => Look(m.terrainGrid.topGrid, m, Top); public static View<TerrainDef> Unders(Map m) => Look(m.terrainGrid.underGrid, m, Under); public static View<TerrainDef> Founds(Map m) => Look(m.terrainGrid.foundationGrid, m, Found); public static View<TerrainDef> Temps(Map m) => Look(m.terrainGrid.tempGrid, m, Temp); public static View<ColorDef> Colors(Map m) => Look(m.terrainGrid.colorGrid, m, Color); public static View<RoofDef> Roofs(Map m) => Look(m.roofGrid.roofGrid, m, Roof);

        // ---------------------------------------------------------------- floors nobody has opened are packed
        static readonly List<Map> looked = new List<Map>();
        // each tick a little: one strip that isn't on an open floor and hasn't been changed for a while
        public static void Tick(Map m)
        {
            var s = Of(m); if (s == null) return; s.now++; if ((s.now & 7) != 0) return; if (s.st.kinds > 24000 && s.now % 20000 == 0) s.Tidy(24000); var p = Floors.Of(m); if (p == null) return; int q = s.next; s.next = (q + 1) % s.strips; if (s.st.flat[q] != null && s.now - s.touched[q] > 600 && Shut(s, p, q)) s.Pack(q);
        }
        // when a map is finished or loaded: all of them at once
        public static void Settle(Map m) { var s = Of(m); if (s == null) return; s.Tidy(2000); var p = Floors.Of(m); if (p == null) return; for (int q = 0; q < s.strips; q++) if (s.st.flat[q] != null && Shut(s, p, q)) s.Pack(q); }
        static bool Shut(Sheet s, Floors.Place p, int q) { int a = p.BandOf(q * 64), b = p.BandOf(Math.Min(q * 64 + 63, s.n / s.w - 1)); for (int k = a; k <= b; k++) if (Floors.Shown(p, k)) return false; return true; }
        public static string Report()
        {
            if (made == 0) return ""; var l = new List<string>(); foreach (var m in Verse.Find.Maps ?? new List<Map>()) if (Of(m) is { } s) l.Add($"map {m.Index}: {s.st.kinds:N0} different tiles, {s.Bytes / 1048576.0:N1} MB instead of {s.n * 48L / 1048576:N0}, {s.OpenStrips} of {s.strips} strips open"); return $"the layout as one number a tile: {string.Join("; ", l)}; {packedStrips:N0} strips packed ({packMs:N0} ms), {opened:N0} opened ({openMs:N0} ms), renumbered {renumbered}. {Said}";
        }

        // ---------------------------------------------------------------- saves: the same bytes, without a question for each tile
        static bool ExposeUshort(Map map, Func<IntVec3, ushort> __1, Action<IntVec3, ushort> __2, string __3)
        {
            int l = Array.IndexOf(label, __3); if (l < 0) return true; var s = Of(map); if (s == null || __1?.Target == null || !Belongs(__1.Target)) return true; byte[] b = null; if (Scribe.mode == LoadSaveMode.Saving) b = s.Hashes(l); DataExposeUtility.LookByteArray(ref b, __3); if (Scribe.mode != LoadSaveMode.LoadingVars) return false;
            if (b == null || b.Length == 0 || l == Roof) { if (b != null) MapSerializeUtility.LoadUshort(b, map, __2); return false; }
            // each different thing is looked up once, by the game's own function (it knows what to do about those that aren't there any more); the other tiles get the same
            var seen = new Dictionary<ushort, Def>(); int n = Math.Min(s.n, b.Length / 2), w = s.w; for (int i = 0; i < n;) { ushort v = At(b, i); int e = i + 1; while (e < n && At(b, e) == v) e++; if (!seen.TryGetValue(v, out var d)) { __2(new IntVec3(i % w, 0, i / w), v); seen[v] = d = s.Read(l, i); } s.Fill(l, i, e, d); i = e; } return false;
        }
        static ushort At(byte[] b, int i) => (ushort)(b[2 * i] | b[2 * i + 1] << 8);
        static bool Belongs(object o) { for (var t = o.GetType(); t != null; t = t.DeclaringType) if (t == typeof(TerrainGrid) || t == typeof(RoofGrid)) return true; return false; }

        // ---------------------------------------------------------------- the functions that look into one of these lists
        const BindingFlags All_ = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        static readonly FieldInfo[] fields = { AccessTools.Field(typeof(TerrainGrid), "topGrid"), AccessTools.Field(typeof(TerrainGrid), "underGrid"), AccessTools.Field(typeof(TerrainGrid), "foundationGrid"), AccessTools.Field(typeof(TerrainGrid), "tempGrid"), AccessTools.Field(typeof(TerrainGrid), "colorGrid"), AccessTools.Field(typeof(RoofGrid), "roofGrid") };
        // functions that only ever work on small maps, or give a list to somebody who asks here
        static readonly HashSet<string> small = new HashSet<string> { "ReGrowthCore.CaravanCamp::RestoreCampMap" };
        // functions that go through a whole list from outside (how much of the ground is water?): they get all entries one after the other
        static readonly HashSet<MethodBase> row = new HashSet<MethodBase>(); sealed class GivenAway : Exception { public GivenAway(string w) : base(w) { } }
        public static IEnumerable<E> Row<L, E>(E[] a) where L : INo where E : Def { if (a.Length != 0) return a; return All<E>(Of(a, L.V), L.V); } static IEnumerable<E> All<E>(Sheet s, int l) where E : Def { for (int i = 0; i < s.n; i++) yield return Unsafe.As<E>(s.Read(l, i)); }
        static bool isIn; public static readonly HashSet<string> NotThese = new HashSet<string>(); public static List<MethodBase> Who = new List<MethodBase>(); static readonly HashSet<MethodBase> put = new HashSet<MethodBase>();
        internal static string Name(MethodBase m) => m.DeclaringType?.FullName + "::" + m.Name;
        internal static IEnumerable<Type> Inside(Type t) { yield return t; foreach (var n in t.GetNestedTypes(All_)) foreach (var k in Inside(n)) yield return k; }
        internal static IEnumerable<MethodBase> Bodies(Type t) => t.GetMethods(All_).Cast<MethodBase>().Concat(t.GetConstructors(All_)).Where(m => !m.IsAbstract && !m.ContainsGenericParameters);
        // the game's own: these classes, and three others
        internal static List<MethodBase> InGame()
        {
            var l = new List<MethodBase>(); foreach (var t in new[] { typeof(TerrainGrid), typeof(RoofGrid), typeof(WealthWatcher), typeof(BackCompatibilityConverter_Universal), AccessTools.TypeByName("Verse.AI.RegionCostCalculator") ?? AccessTools.TypeByName("Verse.RegionCostCalculator") }) if (t != null) foreach (var k in Inside(t)) if (!k.ContainsGenericParameters) foreach (var m in Bodies(k)) if (Uses(m)) l.Add(m); return l;
        }
        static bool Uses(MethodBase m) { var il = m.GetMethodBody()?.GetILAsByteArray(); if (il == null) return false; foreach (var c in PatchProcessor.ReadMethodBody(m)) if (c.Value is FieldInfo f && (Array.IndexOf(fields, f) >= 0 || Grid(f))) return true; return false; }
        static bool Grid(FieldInfo f) => f.Name == "grid" && f.DeclaringType?.DeclaringType == typeof(TerrainGrid);
        // in the other mods: whose list of names from outside has one of these fields
        internal static List<MethodBase> InMods(FieldInfo[] fields)
        {
            var l = new List<MethodBase>(); foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.IsDynamic || a == typeof(TileNumbers).Assembly || a == typeof(Map).Assembly || NotThese.Contains(a.GetName().Name) || !a.TryGetRawMetadata(out byte* b, out int len)) continue; HashSet<int> tok = null; bool asks = false;
                try { var r = new MetadataReader(b, len); foreach (var h in r.MemberReferences) { var x = r.GetMemberReference(h); if (x.Parent.Kind != HandleKind.TypeReference) continue; string n = r.GetString(x.Name); if (!Array.Exists(fields, f => f.Name == n)) continue; string t = r.GetString(r.GetTypeReference((TypeReferenceHandle)x.Parent).Name); if (Array.Exists(fields, f => f.Name == n && f.DeclaringType.Name == t) && x.GetKind() == MemberReferenceKind.Field) (tok ??= new HashSet<int>()).Add(MetadataTokens.GetToken(h)); } foreach (var h in r.MethodDefinitions) foreach (var ph in r.GetMethodDefinition(h).GetParameters()) { string n = r.GetString(r.GetParameter(ph).Name); if (n.StartsWith("___") && Array.Exists(fields, f => "___" + f.Name == n)) { var m = a.ManifestModule.ResolveMethod(MetadataTokens.GetToken(h)); if (m.GetParameters().Any(p => p.ParameterType.IsArray)) l.Add(m); } } } catch { continue; }
                if (tok == null) continue; Type[] types; try { types = a.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                foreach (var t in types) { if (t.ContainsGenericParameters) continue; foreach (var m in Bodies(t)) { byte[] il; try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { continue; } if (il == null) continue; for (int i = 0; i + 4 < il.Length; i++) if (il[i] is 0x7B or 0x7C or 0x7D && tok.Contains(BitConverter.ToInt32(il, i + 1))) { l.Add(m); break; } } } _ = asks;
            }
            return l.Distinct().ToList();
        }
        // short functions mustn't be built into others before they are changed
        public static void Early() { foreach (var t in new[] { typeof(TerrainGrid), typeof(RoofGrid) }) foreach (var m in Bodies(t)) if (Uses(m) || t == typeof(TerrainGrid) && m.Name == "TerrainAt") KeptApart.Mark(m); }
        internal static void PutIn(Harmony h)
        {
            if (!On || isIn) return; isIn = true; double t = Ms(); try
            {
                Who = InGame().Concat(InMods(fields)).Distinct().ToList(); var todo = new List<MethodBase>(); foreach (var m in Who) { if (small.Contains(Name(m))) continue; try { try { Change(PatchProcessor.GetOriginalInstructions(m, out var g).ToList(), g, m); } catch (GivenAway) { row.Add(m); Change(PatchProcessor.GetOriginalInstructions(m, out var g).ToList(), g, m); } todo.Add(m); } catch (Exception e) { throw new Exception(Name(m) + ": " + e.Message); } }
                var swap = new HarmonyMethod(typeof(TileNumbers), nameof(Swap)) { priority = Priority.Last }; foreach (var m in todo) { h.Patch(m, transpiler: swap); put.Add(m); }
                h.Patch(AccessTools.Method(typeof(MapExposeUtility), nameof(MapExposeUtility.ExposeUshort)), prefix: new HarmonyMethod(typeof(TileNumbers), nameof(ExposeUshort))); Said = todo.Count + " functions ask here (" + todo.Count(m => m.DeclaringType.Assembly != typeof(Map).Assembly) + " of other mods)";
            }
            catch (Exception e) { On = false; foreach (var m in put) try { h.Unpatch(m, AccessTools.Method(typeof(TileNumbers), nameof(Swap))); } catch { } put.Clear(); Said = "the game's lists: " + (e.InnerException ?? e).Message; Log.Message("[Gone to Plaid] The layout of very big maps stays as the game keeps it: " + Said); }
            startMs = Ms() - t;
        }
        public static double startMs;
        // this mod is switched off while a big map is there: its lists are the game's own again
        internal static void GiveBack()
        {
            isIn = false; put.Clear(); row.Clear(); foreach (var m in Verse.Find.Maps ?? new List<Map>()) { var s = Of(m); if (s == null) continue; try { var g = m.terrainGrid; E[] L<E>(int l) where E : Def { var a = new E[s.n]; for (int i = 0; i < a.Length; i++) a[i] = (E)s.Read(l, i); return a; } g.topGrid = L<TerrainDef>(Top); g.underGrid = L<TerrainDef>(Under); g.foundationGrid = L<TerrainDef>(Found); g.tempGrid = L<TerrainDef>(Temp); g.colorGrid = L<ColorDef>(Color); m.roofGrid.roofGrid = L<RoofDef>(Roof); sheets.Remove(m); } catch (Exception e) { Log.Error("[Gone to Plaid] The layout of the map couldn't be given back: " + e); } } Forget();
        }

        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code, ILGenerator g, MethodBase __originalMethod) => Change(code.ToList(), g, __originalMethod);
        static MethodInfo Mine(string n, int l, Type e) => l < Layers ? AccessTools.Method(typeof(TileNumbers), n).MakeGenericMethod(layer[l], e) : AccessTools.Method(typeof(TileNumbers), n + "Any").MakeGenericMethod(e);
        static bool Lists(Type t) => t == typeof(TerrainDef[]) || t == typeof(RoofDef[]) || t == typeof(ColorDef[]);
        // follows what lies on the stack: 1 + layer for one of the lists (7: one of them, whichever), 8: a new one
        static List<CodeInstruction> Change(List<CodeInstruction> code, ILGenerator g, MethodBase who)
        {
            var o = new List<CodeInstruction>(); var s = new List<int>(); var held = new Dictionary<int, int>(); var tmp = new Dictionary<Type, LocalBuilder>(); LocalBuilder own = null; var ps = who.GetParameters(); int shift = who.IsStatic ? 0 : 1; const int New = 8;
            int Pop() { if (s.Count == 0) return 0; int v = s[s.Count - 1]; s.RemoveAt(s.Count - 1); return v; } void Bad(string w) => throw new Exception(w); void Add(OpCode c, object v = null) => o.Add(new CodeInstruction(c, v));
            void First(CodeInstruction c, OpCode op, object v = null) { var n = new CodeInstruction(op, v); n.labels.AddRange(c.labels); n.blocks.AddRange(c.blocks); c.labels.Clear(); c.blocks.Clear(); o.Add(n); } Type E(int v) => v == 1 + Color ? typeof(ColorDef) : v == 1 + Roof ? typeof(RoofDef) : typeof(TerrainDef); Type anyOf = ps.Select(p => p.ParameterType).FirstOrDefault(Lists)?.GetElementType() ?? typeof(TerrainDef);
            // what is shown at a tile: one look instead of four
            if (who.DeclaringType == typeof(TerrainGrid) && who.Name is "TerrainAt" or "TerrainAtIgnoreTemp" && ps.Length == 1 && ps[0].ParameterType == typeof(int)) { var go = g.DefineLabel(); Add(OpCodes.Ldarg_0); Add(OpCodes.Ldfld, fields[Top]); Add(OpCodes.Ldlen); Add(OpCodes.Brtrue, go); Add(OpCodes.Ldarg_0); Add(OpCodes.Ldfld, fields[Top]); Add(OpCodes.Ldarg_1); Add(OpCodes.Call, AccessTools.Method(typeof(TileNumbers), who.Name == "TerrainAt" ? nameof(Shown) : nameof(Bare))); Add(OpCodes.Ret); code[0].labels.Add(go); }
            for (int at = 0; at < code.Count; at++)
            {
                var c = code[at]; var op = c.opcode; int l = c.operand is FieldInfo fi ? Array.IndexOf(fields, fi) : -1; if (l < 0 && c.operand is FieldInfo fg && Grid(fg)) l = Layers;
                if (l >= 0 && op == OpCodes.Ldfld) { Pop(); o.Add(c); if (l < Layers && row.Contains(who)) { Add(OpCodes.Call, Mine(nameof(Row), l, E(1 + l))); s.Add(0); } else s.Add(1 + l); continue; } if (l >= 0 && op == OpCodes.Ldflda) Bad("its list is given away");
                if (l == Layers && op == OpCodes.Stfld) { Pop(); Pop(); o.Add(c); continue; }
                if (l >= 0 && op == OpCodes.Stfld) { int v = Pop(); Pop(); if (v != New) Bad("another list is put in"); var e = E(1 + l); own ??= g.DeclareLocal(typeof(object)); if (!tmp.TryGetValue(e, out var t)) tmp[e] = t = g.DeclareLocal(e.MakeArrayType()); First(c, OpCodes.Stloc, t); Add(OpCodes.Dup); Add(OpCodes.Stloc, own); Add(OpCodes.Ldloc, t); o.Add(c); Add(OpCodes.Ldloc, own); Add(OpCodes.Ldloc, t); Add(OpCodes.Call, Mine(nameof(Keep), l, e)); continue; }
                if (op == OpCodes.Newarr && at + 1 < code.Count && code[at + 1].opcode == OpCodes.Stfld && code[at + 1].operand is FieldInfo nf && Array.IndexOf(fields, nf) is int nl && nl >= 0) { Pop(); First(c, OpCodes.Call, Mine(nameof(Make), nl, E(1 + nl))); s.Add(New); continue; }
                if (c.IsLdarg() && Arg(c) - shift is int pa && pa >= 0 && pa < ps.Length && Lists(ps[pa].ParameterType)) { o.Add(c); s.Add(1 + Layers); continue; }
                if (op == OpCodes.Ldelem_Ref) { Pop(); int v = Pop(); if (v is > 0 and < New) First(c, OpCodes.Call, Mine(nameof(Get), v - 1, v == 1 + Layers ? anyOf : E(v))); else o.Add(c); s.Add(0); continue; }
                if (op == OpCodes.Stelem_Ref) { if (Pop() != 0) Bad("its list is put into another one"); Pop(); int v = Pop(); if (v is > 0 and < New) First(c, OpCodes.Call, Mine(nameof(Set), v - 1, v == 1 + Layers ? anyOf : E(v))); else o.Add(c); continue; }
                if (op == OpCodes.Ldlen) { int v = Pop(); if (v is > 0 and < New) First(c, OpCodes.Call, Mine(nameof(Len), v - 1, v == 1 + Layers ? anyOf : E(v))); else o.Add(c); s.Add(0); continue; }
                if (op == OpCodes.Dup) { int v = s.Count > 0 ? s[s.Count - 1] : 0; s.Add(v); o.Add(c); continue; }
                if (c.IsStloc()) { int v = Pop(), k = EmptyTiles.Local(c); if (v != 0) { if (held.TryGetValue(k, out int h) && h != v) Bad("two lists in one place"); held[k] = v; } else if (held.ContainsKey(k)) Bad("two things in one place"); o.Add(c); continue; }
                if (c.IsLdloc() && op != OpCodes.Ldloca && op != OpCodes.Ldloca_S) { s.Add(held.TryGetValue(EmptyTiles.Local(c), out int h) ? h : 0); o.Add(c); continue; }
                if (c.operand is MethodInfo { Name: "ExposeTerrainGrid" }) { Pop(); Pop(); Pop(); Pop(); o.Add(c); continue; }
                int pop = EmptyTiles.Pops(c); for (int i = 0; i < pop; i++) if (Pop() != 0) { if (op == OpCodes.Brfalse || op == OpCodes.Brfalse_S || op == OpCodes.Brtrue || op == OpCodes.Brtrue_S || op == OpCodes.Pop) continue; if (!row.Contains(who) && c.operand is MethodInfo gm && gm.GetParameters().Any(p => typeof(IEnumerable<Def>).IsAssignableFrom(p.ParameterType))) throw new GivenAway("its list is given to " + c); Bad("its list is given to " + c); } int push = EmptyTiles.Pushes(c); for (int i = 0; i < push; i++) s.Add(0); o.Add(c); if (op.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw) s.Clear();
            }
            return o;
        }
        static int Arg(CodeInstruction c) { var op = c.opcode; if (op == OpCodes.Ldarg_0) return 0; if (op == OpCodes.Ldarg_1) return 1; if (op == OpCodes.Ldarg_2) return 2; if (op == OpCodes.Ldarg_3) return 3; return c.operand is ParameterInfo p ? p.Position + (((MethodBase)p.Member).IsStatic ? 0 : 1) : Convert.ToInt32(c.operand); }

        [HarmonyPatch(typeof(Map), nameof(Map.ConstructComponents))] static class Patch_Seen { static void Prefix(Map __instance) { var S = PlaidMod.Settings; if (S.bigMapSeen || !S.speedTileNumbers || On || __instance.info.Size.x * (long)__instance.info.Size.z < Big) return; S.bigMapSeen = true; try { LoadedModManager.GetMod<PlaidMod>()?.WriteSettings(); } catch { } } }
        [HarmonyPatch(typeof(Map), nameof(Map.MapPostTick))] static class Patch_Tick { static bool Prepare() => PlaidMod.Settings.speedTileNumbers; static void Postfix(Map __instance) { if (made != 0) Tick(__instance); } }
        [HarmonyPatch(typeof(Map), nameof(Map.FinalizeInit))] static class Patch_Ready { static bool Prepare() => PlaidMod.Settings.speedTileNumbers; [HarmonyPriority(Priority.Last)] static void Postfix(Map __instance) { if (made != 0) try { Settle(__instance); } catch (Exception e) { Log.Warning("[Gone to Plaid] Packing the floors: " + e); } } }
    }
}
