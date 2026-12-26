using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Verse;

namespace GoneToPlaid
{
    // One bit per tile, in three levels. A box is 8 x 8 tiles: one 64-bit number. A block is 8 x 8 boxes (64 x 64 tiles).
    // `t` holds the boxes (block after block, so a block's 64 boxes lie together), `box` one bit per box that holds anything,
    // `blk` one bit per block that holds anything. Two maps are compared with AND: first the blocks, then only the boxes of
    // blocks that are left, then only the tiles of boxes that are left.
    public sealed class Bits
    {
        public readonly int w, h, bw, bh; public readonly ulong[] t, box, blk;
        public Bits(int w, int h) { this.w = w; this.h = h; bw = (w + 63) >> 6; bh = (h + 63) >> 6; int b = bw * bh; t = new ulong[b << 6]; box = new ulong[b]; blk = new ulong[(b + 63) >> 6]; }
        public long Bytes => (t.Length + box.Length + blk.Length) * 8L;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public int Word(int x, int z) => ((z >> 6) * bw + (x >> 6)) << 6 | (z >> 3 & 7) << 3 | (x >> 3 & 7);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong Bit(int x, int z) => 1UL << ((z & 7) << 3 | (x & 7));
        // the box at box coordinates (a tile's x / 8, z / 8)
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public int BoxAt(int bx, int bz) => ((bz >> 3) * bw + (bx >> 3)) << 6 | (bz & 7) << 3 | (bx & 7);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public bool Get(int x, int z) => (t[Word(x, z)] & Bit(x, z)) != 0;
        public bool Set(int x, int z, bool on) { int i = Word(x, z); ulong b = Bit(x, z), v = t[i], n = on ? v | b : v & ~b; if (n == v) return false; t[i] = n; Up(i, n); return true; }
        public void Put(int i, ulong n) { if (t[i] == n) return; t[i] = n; Up(i, n); }
        void Up(int i, ulong n)
        {
            int b = i >> 6; ulong m = 1UL << (i & 63), o = box[b], k = n != 0 ? o | m : o & ~m; if (k == o) return; box[b] = k;
            m = 1UL << (b & 63); if (k != 0) blk[b >> 6] |= m; else blk[b >> 6] &= ~m;
        }
        public void Clear() { Array.Clear(t); Array.Clear(box); Array.Clear(blk); }
        // everything the other map holds as well (its upper levels stay right: a box holds something if either did)
        public void Or(Bits o) { Or(t, o.t); Or(box, o.box); Or(blk, o.blk); }
        [MethodImpl(MethodImplOptions.AggressiveOptimization)] static void Or(ulong[] a, ulong[] b) { int i = 0, n = Vector<ulong>.Count; for (; i <= a.Length - n; i += n) (new Vector<ulong>(a, i) | new Vector<ulong>(b, i)).CopyTo(a, i); for (; i < a.Length; i++) a[i] |= b[i]; }
        public long Count() { long n = 0; foreach (var v in t) n += BitOperations.PopCount(v); return n; }
        // do the two upper levels say what the tiles say?
        public bool LevelsRight() { for (int b = 0; b < box.Length; b++) { ulong k = 0; for (int s = 0; s < 64; s++) if (t[b << 6 | s] != 0) k |= 1UL << s; if (k != box[b] || (blk[b >> 6] >> (b & 63) & 1) != (k != 0 ? 1UL : 0)) return false; } return true; }
    }

    // Which tiles are joined to which. `walk`: the tiles a region of the game covers that can be walked through (doors and fences
    // count as open here: whether a pawn may pass them is his own matter and is asked elsewhere). A part is everything joined to one
    // tile over the four sides, which is how the game joins its regions. `touch` is the part and the 8 tiles around each of its
    // tiles: whatever stands outside of it can not be reached, not even from the tile beside it.
    public sealed class Access
    {
        const ulong Left = 0x0101010101010101UL, Right = Left << 7;
        public sealed class Part { public Bits own, touch; public long used; }
        public readonly int w, h, xb, zb; public readonly Bits walk; readonly List<Part> parts = new List<Part>(), spare = new List<Part>(); readonly Flood a, b; long clock; const int Most = 24;
        public long changes, opened, closed, cuts, floods, floodBoxes, merged, atOnce;
        public Access(int w, int h) { this.w = w; this.h = h; xb = (w + 7) >> 3; zb = (h + 7) >> 3; walk = new Bits(w, h); a = new Flood(this); b = new Flood(this); }
        public int Parts => parts.Count; public long Bytes => walk.Bytes * (3 + 2 * (parts.Count + spare.Count));
        public void Forget() { parts.Clear(); spare.Clear(); }
        // (a map that is over is kept for the next part: new memory of that size costs more than filling it)
        void Drop(int i) { if (spare.Count < 3) spare.Add(parts[i]); parts.RemoveAt(i); }

        static ulong Fill(ulong f, ulong o)
        {
            if (o == ulong.MaxValue) return o;
            while (true) { ulong g = (f | (f << 1 & ~Left) | (f >> 1 & ~Right) | f << 8 | f >> 8) & o; g = (g | (g << 1 & ~Left) | (g >> 1 & ~Right) | g << 8 | g >> 8) & o; if (g == f) return f; f = g; }
        }
        sealed class Flood
        {
            readonly Access A; readonly Bits o; public readonly ulong[] r; readonly bool[] wait; readonly int[] q; public readonly int[] used; int head, tail, waiting; public int n; public long steps; public Bits not;
            public Flood(Access A) { this.A = A; o = A.walk; r = new ulong[o.t.Length]; wait = new bool[r.Length]; q = new int[r.Length + 1]; used = new int[r.Length]; }
            public void Start() { for (int i = 0; i < n; i++) r[o.BoxAt(used[i] & 0xffff, used[i] >> 16)] = 0; while (waiting > 0) { int c = q[head]; head = head + 1 == q.Length ? 0 : head + 1; waiting--; wait[o.BoxAt(c & 0xffff, c >> 16)] = false; } head = tail = 0; n = 0; steps = 0; not = null; }
            public void From(int x, int z) => Add(x >> 3, z >> 3, Bits.Bit(x, z));
            void Add(int bx, int bz, ulong s)
            {
                if ((uint)bx >= (uint)A.xb || (uint)bz >= (uint)A.zb) return; int i = o.BoxAt(bx, bz); s &= o.t[i] & ~r[i]; if (not != null) s &= ~not.t[i]; if (s == 0) return;
                if (r[i] == 0) used[n++] = bz << 16 | bx; r[i] |= s; if (wait[i]) return; wait[i] = true; q[tail] = bz << 16 | bx; tail = tail + 1 == q.Length ? 0 : tail + 1; waiting++;
            }
            public bool Done => waiting == 0; public int Next => q[head];
            // one box: fill it, then hand its edges to the four boxes beside it
            public void Step()
            {
                int c = q[head]; head = head + 1 == q.Length ? 0 : head + 1; waiting--; int bx = c & 0xffff, bz = c >> 16, i = o.BoxAt(bx, bz); wait[i] = false; steps++;
                ulong f = Fill(r[i], not == null ? o.t[i] : o.t[i] & ~not.t[i]); r[i] = f; Add(bx - 1, bz, (f & Left) << 7); Add(bx + 1, bz, (f & Right) >> 7); Add(bx, bz - 1, f << 56); Add(bx, bz + 1, f >> 56);
            }
            public void All() { while (waiting > 0) Step(); }
        }

        ulong Wide(Bits o, int bx, int bz)
        {
            if ((uint)bx >= (uint)xb || (uint)bz >= (uint)zb) return 0; ulong v = o.t[o.BoxAt(bx, bz)]; ulong l = bx > 0 ? o.t[o.BoxAt(bx - 1, bz)] : 0, r = bx + 1 < xb ? o.t[o.BoxAt(bx + 1, bz)] : 0;
            return v | (v << 1 & ~Left) | (v >> 1 & ~Right) | (l & Right) >> 7 | (r & Left) << 7;
        }
        void Touch(Part p, int bx, int bz)
        {
            for (int z = bz - 1; z <= bz + 1; z++) for (int x = bx - 1; x <= bx + 1; x++)
            { if ((uint)x >= (uint)xb || (uint)z >= (uint)zb) continue; ulong m = Wide(p.own, x, z); p.touch.Put(p.touch.BoxAt(x, z), m | m << 8 | m >> 8 | Wide(p.own, x, z - 1) >> 56 | Wide(p.own, x, z + 1) << 56); }
        }
        void TouchAll(Part p) { p.touch.Clear(); for (int z = 0; z < zb; z++) for (int x = 0; x < xb; x++) { ulong m = Wide(p.own, x, z); p.touch.Put(p.touch.BoxAt(x, z), m | m << 8 | m >> 8 | Wide(p.own, x, z - 1) >> 56 | Wide(p.own, x, z + 1) << 56); } }

        // the part a tile belongs to; null: the tile itself can't be walked on
        public Part At(int x, int z)
        {
            if ((uint)x >= (uint)w || (uint)z >= (uint)h || !walk.Get(x, z)) return null;
            for (int i = 0; i < parts.Count; i++) if (parts[i].own.Get(x, z)) { parts[i].used = ++clock; return parts[i]; }
            Part p; if (parts.Count >= Most) { int o = 0; for (int i = 1; i < parts.Count; i++) if (parts[i].used < parts[o].used) o = i; p = parts[o]; parts.RemoveAt(o); p.own.Clear(); } else if (spare.Count > 0) { p = spare[spare.Count - 1]; spare.RemoveAt(spare.Count - 1); p.own.Clear(); } else p = new Part { own = new Bits(w, h), touch = new Bits(w, h) };
            a.Start(); a.From(x, z); a.All(); floods++; floodBoxes += a.steps; for (int i = 0; i < a.n; i++) { int j = walk.BoxAt(a.used[i] & 0xffff, a.used[i] >> 16); p.own.Put(j, a.r[j]); }
            TouchAll(p); p.used = ++clock; parts.Add(p); return p;
        }

        static readonly int[] RX = { 0, 1, 1, 1, 0, -1, -1, -1 }, RZ = { 1, 1, 0, -1, -1, -1, 0, 1 };
        bool Open(int x, int z) => (uint)x < (uint)w && (uint)z < (uint)h && walk.Get(x, z);
        // one tile became open or closed
        public void Change(int x, int z, bool open)
        {
            if (!walk.Set(x, z, open)) return; changes++; int bx = x >> 3, bz = z >> 3;
            if (open)
            {
                opened++; Part k = null; for (int d = 0; d < 8; d += 2) { int nx = x + RX[d], nz = z + RZ[d]; if (!Open(nx, nz)) continue; for (int i = parts.Count - 1; i >= 0; i--) if (parts[i].own.Get(nx, nz)) { if (k == null) k = parts[i]; else if (k != parts[i]) { k.own.Or(parts[i].own); k.touch.Or(parts[i].touch); k.used = Math.Max(k.used, parts[i].used); Drop(i); merged++; } } }
                if (k == null) return; a.Start(); a.not = k.own; a.From(x, z); a.All(); floodBoxes += a.steps;
                for (int i = 0; i < a.n; i++) { int j = walk.BoxAt(a.used[i] & 0xffff, a.used[i] >> 16); k.own.Put(j, k.own.t[j] | a.r[j]); } if (a.n > 2000) TouchAll(k); else for (int i = 0; i < a.n; i++) Touch(k, a.used[i] & 0xffff, a.used[i] >> 16);
                return;
            }
            closed++; Part p = null; for (int i = 0; i < parts.Count; i++) if (parts[i].own.Get(x, z)) { p = parts[i]; break; } if (p == null) return;
            p.own.Set(x, z, false); Touch(p, bx, bz);
            // seen from the 8 tiles around it, how many separate sides are left?
            Span<int> s = stackalloc int[4]; int n = 0; for (int d = 0; d < 8; d += 2) { if (!Open(x + RX[d], z + RZ[d])) continue; int e = (d + 7) & 7, f = (d + 6) & 7; if (!(Open(x + RX[e], z + RZ[e]) && Open(x + RX[f], z + RZ[f]))) s[n++] = d; }
            if (n < 2) { atOnce++; if (n == 0 && !Open(x, z + 1) && !Open(x + 1, z) && !Open(x, z - 1) && !Open(x - 1, z)) Drop(parts.IndexOf(p)); return; }
            int g = s[0]; for (int i = 1; i < n; i++)
            {
                // (a side that went away together with another one, joined to it some other way round, is done)
                if (!p.own.Get(x + RX[s[i]], z + RZ[s[i]])) continue;
                // from both sides in turns: they meet, or the side that runs out first is cut off
                a.Start(); b.Start(); a.From(x + RX[g], z + RZ[g]); b.From(x + RX[s[i]], z + RZ[s[i]]); Flood cut = null; bool met = false;
                while (cut == null && !met) for (int q = 0; q < 2 && cut == null && !met; q++)
                {
                    var me = q == 0 ? a : b; var other = q == 0 ? b : a; if (me.Done) { cut = me; break; } int c = me.Next; me.Step(); met = Met(me, other, c);
                }
                floods++; floodBoxes += a.steps + b.steps; if (met) continue; cuts++;
                for (int k = 0; k < cut.n; k++) { int c = cut.used[k], j = walk.BoxAt(c & 0xffff, c >> 16); p.own.Put(j, p.own.t[j] & ~cut.r[j]); } if (cut.n > 2000) TouchAll(p); else for (int k = 0; k < cut.n; k++) Touch(p, cut.used[k] & 0xffff, cut.used[k] >> 16);
                if (cut == a) g = s[i];
            }
        }
        bool Met(Flood me, Flood other, int c)
        {
            int bx = c & 0xffff, bz = c >> 16; bool B(int x, int z) { if ((uint)x >= (uint)xb || (uint)z >= (uint)zb) return false; int i = walk.BoxAt(x, z); return (me.r[i] & other.r[i]) != 0; }
            return B(bx, bz) || B(bx - 1, bz) || B(bx + 1, bz) || B(bx, bz - 1) || B(bx, bz + 1);
        }

        // for the checks: is every part exactly what is joined, worked out anew the slow way?
        public string Wrong()
        {
            if (!walk.LevelsRight()) return "the levels of the walkable map"; var seen = new bool[w * h]; var q = new Queue<int>();
            foreach (var p in parts)
            {
                Array.Clear(seen); int s = -1; for (int i = 0; i < w * h && s < 0; i++) if (p.own.Get(i % w, i / w)) s = i; if (s < 0) return "an empty part"; q.Clear(); q.Enqueue(s); seen[s] = true;
                while (q.Count > 0) { int c = q.Dequeue(), x = c % w, z = c / w; for (int d = 0; d < 8; d += 2) { int nx = x + RX[d], nz = z + RZ[d]; if (!Open(nx, nz) || seen[nz * w + nx]) continue; seen[nz * w + nx] = true; q.Enqueue(nz * w + nx); } }
                for (int z = 0; z < h; z++) for (int x = 0; x < w; x++)
                {
                    if (p.own.Get(x, z) != seen[z * w + x]) return $"tile {x}, {z}: part says {p.own.Get(x, z)}, joined {seen[z * w + x]}"; bool t = seen[z * w + x]; for (int d = 0; d < 8 && !t; d++) { int nx = x + RX[d], nz = z + RZ[d]; if ((uint)nx < (uint)w && (uint)nz < (uint)h && seen[nz * w + nx]) t = true; }
                    if (p.touch.Get(x, z) != t) return $"tile {x}, {z}: can be touched {p.touch.Get(x, z)}, should be {t}";
                }
                if (!p.own.LevelsRight() || !p.touch.LevelsRight()) return "the levels of a part";
            }
            return null;
        }
    }
}
