using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // The tree holds every fact of the pawns, and is the only place for those that are seldom asked for. The runtime copies
    // small methods ("get_Position") into their callers, but never one whose code was changed; so the facts that small
    // methods read (nearly all looks) are left in the object for reading, with a copy in the tree that every write brings
    // up to date, and a method in which nothing has to be changed isn't touched. The row number is kept in the object
    // itself: one of each class's own seldom used number fields is no longer read by anyone once its value lives in the
    // tree, so it holds the row, with a mark that no real value has. Classes without such a field use their pawn's row if
    // a pawn has just one of them, else they stay in the object. What all things on the map share (position, components)
    // is always read from the object, so plants, rocks and buildings are never asked for a row.
    //
    // "Full": the tree is the only place for everything it can hold, small methods or not, and nothing is kept twice. A pawn's
    // row then stands in the hit points field every thing has, so that methods which know a pawn only as "a thing" find it.
    // "Wipe": the pawn's own fields are emptied as well, so nothing can be answered from an old value unnoticed.
    public static class PawnTree
    {
        public static bool Full, Wipe;
        internal delegate ref int IntOf(object o);
        internal sealed class Space
        {
            public Type at; public FieldInfo slot, link; public IntOf slotOf; public AccessTools.FieldRef<object, Pawn> pawnOf; public int slotFact = -1;
            public object[] owners = new object[1024]; public int count; public long slow; public readonly Dictionary<object, int> extra = new Dictionary<object, int>(new ByRef()); public readonly object gate = new object();
        }
        sealed class ByRef : IEqualityComparer<object> { public new bool Equals(object a, object b) => ReferenceEquals(a, b); public int GetHashCode(object o) => RuntimeHelpers.GetHashCode(o); }
        internal abstract class Col
        {
            public Space sp; public bool both, isSlot, none; public byte whose;
            public abstract void SetFromInt(int row, int bits); public abstract void SetBoxed(int row, object x); public abstract bool Known(int row); public abstract void PutBack(FieldInfo f, ref long n); public abstract void Copies(FieldInfo f, ref long right, ref long wrong); public abstract void Clear(); public abstract (int at, int different, int size) Place(int row); public abstract (long bytes, int known, bool shared) Size();
        }
        internal sealed class Col<T> : Col
        {
            // each different value once (number 0: not known yet), or a plain column when there are more than 4095
            ushort[] code; T[] vals; int count; Dictionary<Key, ushort> find; T[] v; byte[] state; int gate; ushort[] small;
            void Enter() { while (System.Threading.Interlocked.CompareExchange(ref gate, 1, 0) != 0) System.Threading.Thread.SpinWait(20); }
            void Leave() => System.Threading.Volatile.Write(ref gate, 0);
            // values that are a small number (yes/no, kinds, counts to 255) find their place without a search
            static readonly int width = !typeof(T).IsValueType ? 0 : typeof(T) == typeof(bool) || typeof(T) == typeof(byte) || typeof(T).IsEnum && Unsafe.SizeOf<T>() == 1 ? 1 : typeof(T) == typeof(int) || typeof(T).IsEnum && Unsafe.SizeOf<T>() == 4 ? 4 : 0;
            struct Key : IEquatable<Key> { public T t; public bool Equals(Key o) => PawnWatch.Same(t, o.t); public override int GetHashCode() => t == null ? 0 : typeof(T).IsValueType ? t.GetHashCode() : RuntimeHelpers.GetHashCode(t); }
            static readonly bool canShare = !typeof(T).IsValueType || typeof(T).IsPrimitive && typeof(T) != typeof(float) && typeof(T) != typeof(double) || typeof(T).IsEnum || typeof(T) == typeof(IntVec3) || typeof(T) == typeof(Rot4) || typeof(T) == typeof(bool?) || typeof(T) == typeof(int?);
            public Col() { Clear(); }
            public override void Clear() { count = 1; small = canShare && width != 0 ? new ushort[256] : null; if (canShare) { v = null; state = null; vals = new T[16]; find = new Dictionary<Key, ushort>(); code = new ushort[256]; } else { code = null; state = new byte[256]; v = new T[256]; } }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool TryGet(int row, out T x)
            {
                var k = code;
                if (k != null) { if ((uint)row < (uint)k.Length) { int n = k[row]; if (n != 0) { x = vals[n]; return true; } } x = default; return false; }
                var s = state; if ((uint)row < (uint)s.Length && s[row] != 0) { x = v[row]; return true; }
                x = default; return false;
            }
            // the place where a row's value stands, to be read only; nowhere when the tree doesn't have it
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref T Where(int row)
            {
                var k = code;
                if (k != null) { if ((uint)row < (uint)k.Length) { int n = k[row]; if (n != 0) return ref Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(vals), n); } return ref Unsafe.NullRef<T>(); }
                var s = state; if ((uint)row < (uint)s.Length && s[row] != 0) return ref Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(v), row);
                return ref Unsafe.NullRef<T>();
            }
            // for the measurements: the number of the value in the list (-1: a plain column), how many there are, the size of one
            public override (int at, int different, int size) Place(int row) => (code != null ? row < code.Length ? code[row] : 0 : -1, count - 1, Unsafe.SizeOf<T>());
            void Room(int row)
            {
                if (code != null) { if (row >= code.Length) { var y = code; Array.Resize(ref y, Math.Max(row + 1, y.Length * 2)); code = y; } }
                else if (row >= state.Length) { int n = Math.Max(row + 1, state.Length * 2); var y = v; Array.Resize(ref y, n); v = y; System.Threading.Thread.MemoryBarrier(); var s = state; Array.Resize(ref s, n); state = s; }
            }
            public void Set(int row, T x)
            {
                // most writes put down what is there already
                if (TryGet(row, out T was) && PawnWatch.Same(was, x)) return;
                Enter(); try { Put(row, x); } finally { Leave(); }
            }
            void Put(int row, T x)
            {
                Room(row);
                if (code == null) { v[row] = x; System.Threading.Thread.MemoryBarrier(); state[row] = 1; return; }
                int at = small == null ? 256 : width == 1 ? Unsafe.As<T, byte>(ref x) : Unsafe.As<T, int>(ref x); if ((uint)at < 256 && small[at] != 0) { code[row] = small[at]; return; }
                var k = new Key { t = x };
                if (!find.TryGetValue(k, out ushort n))
                {
                    if (count == 4096)
                    {
                        var y = new T[code.Length]; var s = new byte[code.Length]; for (int i = 0; i < y.Length; i++) if (code[i] != 0) { y[i] = vals[code[i]]; s[i] = 1; }
                        y[row] = x; s[row] = 1; v = y; state = s; System.Threading.Thread.MemoryBarrier(); code = null; find = null; return;
                    }
                    if (count == vals.Length) { var y = vals; Array.Resize(ref y, count * 2); vals = y; }
                    n = (ushort)count; vals[n] = x; count++; System.Threading.Thread.MemoryBarrier(); find[k] = n;
                }
                if ((uint)at < 256) small[at] = n;
                code[row] = n;
            }
            public void Unknown(int row) { Enter(); try { if (code != null) { if (row < code.Length) code[row] = 0; } else if (row < state.Length) state[row] = 0; } finally { Leave(); } }
            public override void SetFromInt(int row, int bits) => Set(row, Unsafe.As<int, T>(ref bits));
            public override void SetBoxed(int row, object x) => Set(row, (T)x);
            public override bool Known(int row) => TryGet(row, out _);
            public override void PutBack(FieldInfo f, ref long n)
            {
                var o = sp.owners;
                for (int i = 1; i <= sp.count && i < o.Length; i++) if (o[i] != null && TryGet(i, out T x) && f.DeclaringType.IsInstanceOfType(o[i])) { f.SetValue(o[i], x); n++; }
            }
            // copies of facts that are read in the object: is each one what the object has?
            public override void Copies(FieldInfo f, ref long right, ref long wrong) { var o = sp.owners; for (int i = 1; i <= sp.count && i < o.Length; i++) if (o[i] != null && f.DeclaringType.IsInstanceOfType(o[i]) && TryGet(i, out T x)) { if (PawnWatch.Same((T)f.GetValue(o[i]), x)) right++; else wrong++; } }
            public override (long, int, bool) Size() { int n = 0; for (int i = 1; i <= sp.count; i++) if (TryGet(i, out _)) n++; int z = Unsafe.SizeOf<T>(); return (code != null ? (n == 0 ? 0 : (long)n * (count <= 256 ? 1 : 2) + (long)(count - 1) * z) : (long)n * z, n, code != null); }
        }

        internal const int Mark = 0x5A000000, Most = 1 << 24;       // as a number about 1.5 billion, as a fraction about 9e15
        static Col[] cols = Array.Empty<Col>(); static readonly List<Space> spaces = new List<Space>(); static Space pawns;
        public static bool On, Count, Built; public static string Problem = ""; static long sampled, putBack; static double putBackS; static long[] ran;
        const string PawnSlot = nameof(Pawn.becameWorldPawnTickAbs);
        public const int SmallBody = 100;      // the runtime never copies a method with more code than this into its callers
        static bool Four(Type t) => t == typeof(int) || t == typeof(float) || t == typeof(uint) || t.IsEnum && (Enum.GetUnderlyingType(t) == typeof(int) || Enum.GetUnderlyingType(t) == typeof(uint));
        internal static IEnumerable<Type> Chain(Type t) { var l = new List<Type>(); for (; t != null && t != typeof(object); t = t.BaseType) l.Add(t); l.Reverse(); return l; }

        // which facts stay in the object for reading, and which field of which class holds the row
        internal static void Plan(List<PawnWatch.Fact> facts, HashSet<int> addressed, List<(int size, bool saving, List<(int fact, int kind)> uses)> uses)
        {
            cols = new Col[facts.Count]; spaces.Clear(); var free = new Dictionary<Type, int>(); var byType = new Dictionary<Type, Space>();
            var hot = new bool[facts.Count]; var readers = new int[facts.Count]; foreach (var u in uses) if (!u.saving) foreach (var (f, k) in u.uses) if (k != 1) { readers[f]++; if (u.size <= SmallBody) hot[f] = true; }
            if (!Full) for (int i = 0; i < facts.Count; i++) if (facts[i].whose != 0) facts[i].both = true;
            // a class's row goes into the number field the fewest methods ask for; one that small methods read only if there is no other
            for (int pass = 0; pass < 3; pass++) foreach (int i in Enumerable.Range(0, facts.Count).OrderBy(i => readers[i]).ThenBy(i => i))
            {
                var f = facts[i]; if (f.both || f.f.IsInitOnly || !Four(f.f.FieldType) || addressed.Contains(i) || f.f.Name == "thingIDNumber" || pass == 0 && hot[i] || pass < 2 && f.f.Name == "loadID") continue;
                if (Full ? f.f.DeclaringType == typeof(Thing) && f.f.Name != "hitPointsInt" || f.f.DeclaringType == typeof(ThingWithComps) || f.f.DeclaringType == typeof(Pawn) : f.f.DeclaringType == typeof(Pawn) && f.f.Name != PawnSlot) continue;
                if (!free.ContainsKey(f.f.DeclaringType)) free[f.f.DeclaringType] = i;
            }
            var single = Single();
            Space SpaceOf(Type c)
            {
                Type anchor = Chain(c).FirstOrDefault(t => free.ContainsKey(t)); var key = anchor ?? c;
                if (byType.TryGetValue(key, out var s)) return s;
                s = new Space { at = key };
                if (anchor != null)
                {
                    s.slotFact = free[anchor]; s.slot = facts[s.slotFact].f;
                    s.slotOf = MakeSlotOf(anchor, s.slot);
                }
                else
                {
                    var l = Chain(c).SelectMany(t => t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)).FirstOrDefault(f => f.FieldType == typeof(Pawn) && (f.Name == "pawn" || f.Name == "parentPawn" || f.Name == "parent"));
                    if (l != null && single.Contains(c)) { s.link = l; s.pawnOf = AccessTools.FieldRefAccess<object, Pawn>(l); foreach (var f in facts) if (f.f == l) f.both = true; }
                }
                byType[key] = s; spaces.Add(s); return s;
            }
            pawns = SpaceOf(typeof(Pawn)); if (pawns.slot == null || pawns.slot.Name != (Full ? "hitPointsInt" : PawnSlot)) throw new Exception("no place for a pawn's row");
            for (int i = 0; i < facts.Count; i++) { var f = facts[i]; var c = (Col)Activator.CreateInstance(typeof(Col<>).MakeGenericType(f.f.FieldType.IsValueType ? f.f.FieldType : typeof(object))); c.whose = f.whose; c.sp = Full ? SpaceOf(f.f.DeclaringType) : f.whose == 1 ? pawns : f.whose == 2 ? nowhere : SpaceOf(f.f.DeclaringType); c.none = !Full && f.whose == 2; cols[i] = c; }
            if (!Full) for (int i = 0; i < facts.Count; i++) if (hot[i] && cols[i].sp.slotFact != i) facts[i].both = true;
            int stay = 0; for (int i = 0; i < facts.Count; i++) if (cols[i].sp.slot == null && cols[i].sp.link == null && !facts[i].both) { facts[i].both = true; stay++; }
            // in full, what stays in the object only: no place for a row, the way to a row itself, or written by code that can't be led to the tree
            if (Full) for (int i = 0; i < facts.Count; i++) cols[i].none = facts[i].unheard || cols[i].sp.slot == null && cols[i].sp.link == null || spaces.Any(s => s.link == facts[i].f);
            for (int i = 0; i < facts.Count; i++) { cols[i].both = facts[i].both; cols[i].isSlot = cols[i].sp.slotFact == i; }
            PawnTableLog.Line($"rows: {spaces.Count(s => s.slot != null)} kinds of objects hold their own, {spaces.Count(s => s.link != null)} use their pawn's, {spaces.Count(s => s.slot == null && s.link == null)} have none ({stay} facts stay in the object only, and {cols.Count(c => c.none)} of components); the pawn's is in {pawns.slot.Name}; {cols.Count(c => c.both && !c.none)} facts {(Full ? "stand in both" : "are read in the object")}, {cols.Count(c => !c.both && !c.none)} in the tree only");
        }
        static readonly Space nowhere = new Space { at = typeof(ThingComp) };
        // the classes a pawn has exactly one object of: reached from the pawn through plain fields, by one way only
        internal static HashSet<Type> Single()
        {
            var ways = new Dictionary<Type, int>(); var todo = new Queue<Type>(); todo.Enqueue(typeof(Pawn)); var done = new HashSet<Type> { typeof(Pawn) };
            while (todo.Count > 0)
                foreach (var t in Chain(todo.Dequeue())) foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    var x = f.FieldType; if (!x.IsClass || x.Assembly != typeof(Pawn).Assembly || typeof(Thing).IsAssignableFrom(x) || typeof(Def).IsAssignableFrom(x) || typeof(Map).IsAssignableFrom(x)) continue;
                    foreach (var b in Chain(x)) { ways.TryGetValue(b, out int n); ways[b] = n + 1; }
                    if (done.Add(x)) todo.Enqueue(x);
                }
            return new HashSet<Type>(ways.Where(x => x.Value == 1).Select(x => x.Key));
        }
        internal static IntOf MakeSlotOf(Type anchor, FieldInfo slot)
        {
            var dm = new DynamicMethod("row of " + anchor.Name, typeof(int).MakeByRefType(), new[] { typeof(object) }, typeof(PawnTree).Module, true); var g = dm.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Castclass, anchor); g.Emit(OpCodes.Ldflda, slot); g.Emit(OpCodes.Ret);
            return (IntOf)dm.CreateDelegate(typeof(IntOf));
        }
        internal static void Keep(int fact) { if (PawnFast.Use) { PawnFast.Keep(fact); return; } if (!Built || cols.Length <= fact || cols[fact] == null) return; if (cols[fact].isSlot) { if (Problem == "") Problem = "a method that reads the field with the row couldn't be changed: " + PawnWatch.facts[fact].f.Name; return; } cols[fact].both = true; }
        // does anything have to change in a method that does this?
        internal static bool Changes(List<(int fact, int kind)> uses) { foreach (var (f, k) in uses) if (!Leave(f, k)) return true; return false; }

        // ---------------- in the game's code ----------------
        static MethodInfo Gen(string n, Type t) => typeof(PawnTree).GetMethod(n, BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(t.IsValueType ? t : typeof(object));
        static int OfPawn(Pawn p) => p == null ? 0 : p.becameWorldPawnTickAbs;       // marked like a row, or not
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "hitPointsInt")] static extern ref int HitPoints(Thing t);
        static int OfPawnFull(Pawn p) => p == null ? 0 : HitPoints(p);
        // [owner] -> [owner], its row (or what stands there) in the local
        static void Row(List<CodeInstruction> r, Col c, LocalBuilder row)
        {
            var s = c.sp;
            if (c.whose != 0 && !Full) r.Add(new CodeInstruction(OpCodes.Ldc_I4_0));       // any thing: only a pawn has a row, looked up when written
            else if (s.slot != null) { r.Add(new CodeInstruction(OpCodes.Dup)); r.Add(new CodeInstruction(OpCodes.Ldflda, s.slot)); r.Add(new CodeInstruction(OpCodes.Ldind_I4)); }
            else if (s.link != null) { r.Add(new CodeInstruction(OpCodes.Dup)); r.Add(new CodeInstruction(OpCodes.Ldfld, s.link)); r.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PawnTree), Full ? nameof(OfPawnFull) : nameof(OfPawn)))); }
            else r.Add(new CodeInstruction(OpCodes.Ldc_I4_0));
            r.Add(new CodeInstruction(OpCodes.Stloc, row));
        }
        // facts also kept in the object are read there; only writes to them go to the tree too
        internal static bool Leave(int fact, int kind) { var c = cols[fact]; return c.none || !Full && (kind != 1 ? c.both : c.sp.slot == null && c.sp.link == null); }
        internal static void Emit(List<CodeInstruction> r, int fact, FieldInfo f, int kind, int site, ILGenerator gen, Dictionary<Type, LocalBuilder> temp, ref LocalBuilder row, bool saving, CodeInstruction original)
        {
            var c = cols[fact]; var t = f.FieldType; row ??= gen.DeclareLocal(typeof(int)); int id = site << 12 | fact;
            void I(OpCode o, object x = null) => r.Add(new CodeInstruction(o, x));
            // [owner] -> [value]
            void Get(LocalBuilder at)
            {
                Row(r, c, at); var rt = (t.IsValueType ? t : typeof(object)).MakeByRefType(); if (!temp.TryGetValue(rt, out var there)) temp[rt] = there = gen.DeclareLocal(rt);
                var own = gen.DefineLabel(); var done = gen.DefineLabel();
                // not marked: this object isn't in the tree, its own field is right, and nothing is called
                if (c.sp.slot != null) { I(OpCodes.Ldloc, at); I(OpCodes.Ldc_I4, Mark); I(OpCodes.Xor); I(OpCodes.Ldc_I4, Most); I(OpCodes.Bge_Un, own); I(OpCodes.Ldloc, at); I(OpCodes.Ldc_I4, id); I(OpCodes.Call, Gen(nameof(Seek), t)); }
                else { I(OpCodes.Dup); I(OpCodes.Ldloc, at); I(OpCodes.Ldc_I4, id); I(OpCodes.Call, Gen(nameof(SeekByPawn), t)); }
                // the tree says where the value stands (or nowhere: it has none, and the object's own field is right)
                I(OpCodes.Stloc, there); I(OpCodes.Ldloc, there); I(OpCodes.Brfalse, own); I(OpCodes.Pop); I(OpCodes.Ldloc, there); if (t.IsValueType) I(OpCodes.Ldobj, t); else I(OpCodes.Ldind_Ref); I(OpCodes.Br, done);
                var x = new CodeInstruction(OpCodes.Ldfld, f); x.labels.Add(own); r.Add(x);
                var y = new CodeInstruction(OpCodes.Nop); y.labels.Add(done); r.Add(y);
            }
            if (kind == 0) Get(row);
            else if (kind == 1)
            {
                if (!temp.TryGetValue(t, out var lb)) temp[t] = lb = gen.DeclareLocal(t);
                I(OpCodes.Stloc, lb); Row(r, c, row); I(OpCodes.Dup); I(OpCodes.Dup); I(OpCodes.Ldfld, f); I(OpCodes.Ldloc, lb); I(OpCodes.Ldloc, row); I(OpCodes.Ldc_I4, id); I(OpCodes.Call, Gen(nameof(Pick), t)); I(OpCodes.Stfld, f);
            }
            else if (c.isSlot && saving) r.Add(original);       // loading and saving happen without the tree: the field itself
            else if (c.isSlot) { var copy = gen.DeclareLocal(t); Get(row); I(OpCodes.Stloc, copy); I(OpCodes.Ldloca, copy); }      // only looked at (to print it): a copy will do
            else { Row(r, c, row); I(OpCodes.Dup); I(OpCodes.Dup); I(OpCodes.Dup); I(OpCodes.Ldfld, f); I(OpCodes.Ldloc, row); I(OpCodes.Ldc_I4, id); I(OpCodes.Call, Gen(nameof(TakeOut), t)); I(OpCodes.Stfld, f); I(OpCodes.Ldflda, f); }
        }
        static ref T Seek<T>(int slot, int id)
        {
            int row = slot ^ Mark; ref T at = ref Unsafe.As<Col<T>>(cols[id & 4095]).Where(row);
            if (Count && !Unsafe.IsNullRef(ref at)) Tally(row, id);
            return ref at;
        }
        static ref T SeekByPawn<T>(object o, int slot, int id)
        {
            int row = slot ^ Mark; if ((uint)row >= Most) return ref Unsafe.NullRef<T>();
            var c = Unsafe.As<Col<T>>(cols[id & 4095]); var w = c.sp.owners;
            if ((uint)row >= (uint)w.Length || !ReferenceEquals(w[row], o)) { if (c.sp.extra.Count == 0) return ref Unsafe.NullRef<T>(); lock (c.sp.gate) if (!c.sp.extra.TryGetValue(o, out row)) return ref Unsafe.NullRef<T>(); if (Count) c.sp.slow++; }
            ref T at = ref c.Where(row); if (Count && !Unsafe.IsNullRef(ref at)) Tally(row, id); return ref at;
        }
        static T Pick<T>(object o, T old, T value, int slot, int id)
        {
            if (!On || o == null) return value;
            var c = Unsafe.As<Col<T>>(cols[id & 4095]); int row = slot ^ Mark;
            if (c.sp.slot == null || (uint)row >= Most)
            {
                if (c.whose == 1 && !(o is Pawn) || c.whose == 2 && !(o is ThingComp tc && tc.parent is Pawn)) return value;
                // still being made, it doesn't know its pawn yet: its own field holds the value until the tree gets a newer one
                if (c.sp.slot == null && c.sp.pawnOf(o) == null) return value;
                try { row = RowOf(c.sp, o); } catch (Exception e) { Fail(e); return value; }
            }
            try
            {
                if (Count) { long t = Stopwatch.GetTimestamp(); c.Set(row, value); wrote[id >> 12] += Stopwatch.GetTimestamp() - t; writes[id >> 12]++; if (Rec) Record(row, id | WriteBit); }
                else c.Set(row, value);
                if (c.both) return value; if (!c.isSlot) return Wipe ? default : old;
                row ^= Mark; return Unsafe.As<int, T>(ref row);
            }
            catch (Exception e) { Fail(e); return value; }
        }
        static T TakeOut<T>(object o, T own, int slot, int id)
        {
            if (!On || o == null) return own;
            var c = Unsafe.As<Col<T>>(cols[id & 4095]);
            if (c.whose == 1 && !(o is Pawn) || c.whose == 2 && !(o is ThingComp tc && tc.parent is Pawn)) return own;
            if (c.sp.slot == null && c.sp.pawnOf(o) == null) return own;
            try { int row = RowOf(c.sp, o); if (!c.TryGet(row, out T x)) return own; c.Unknown(row); return x; } catch (Exception e) { Fail(e); return own; }
        }
        // counted in a few ticks only; in some of them each read and write is also noted down, to be done again for the clock
        internal const int WriteBit = 1 << 30; internal static bool Rec; internal static int[] recRow = Array.Empty<int>(), recId = Array.Empty<int>(); internal static int recN, recTicks; internal static long[] writes, wrote;
        [MethodImpl(MethodImplOptions.NoInlining)] static void Tally(int row, int id) { ran[id >> 12]++; sampled++; if (Rec) Record(row, id); }
        static void Record(int row, int id) { int i = System.Threading.Interlocked.Increment(ref recN) - 1; if (i < recRow.Length) { recRow[i] = row; recId[i] = id; } }

        // the row of an object, given one if it has none
        internal static int RowOf(Space s, object o)
        {
            if (s.slot != null) { int has = s.slotOf(o) ^ Mark; if ((uint)has < Most) return has; }
            lock (s.gate)
            {
                int n;
                if (s.slot != null)
                {
                    ref int at = ref s.slotOf(o); n = at ^ Mark; if ((uint)n < Most) return n;
                    int genuine = at; n = ++s.count; if (n >= Most) throw new Exception("too many rows"); Own(s, n, o); cols[s.slotFact].SetFromInt(n, genuine); System.Threading.Thread.MemoryBarrier(); at = n ^ Mark; return n;
                }
                if (s.extra.TryGetValue(o, out n)) return n;
                var p = s.pawnOf(o);
                if (p != null)
                {
                    n = RowOf(pawns, p); if (n >= s.owners.Length || s.owners[n] == null) { Own(s, n, o); s.count = Math.Max(s.count, n); return n; }
                    if (ReferenceEquals(s.owners[n], o)) return n;
                }
                lock (pawns.gate) { n = ++pawns.count; Own(pawns, n, nobody); }      // a number no pawn will get
                s.extra[o] = n; Own(s, n, o); s.count = Math.Max(s.count, n); return n;
            }
        }
        static readonly object nobody = new object();
        static void Own(Space s, int n, object o) { if (n >= s.owners.Length) { var y = s.owners; Array.Resize(ref y, Math.Max(n + 1, y.Length * 2)); y[n] = o; s.owners = y; } else s.owners[n] = o; }
        internal static void Held(Pawn p, int fact, ThingOwner holder) { if (On) cols[fact].SetBoxed(RowOf(pawns, p), holder); }

        // everything the pawns have now goes into the tree at once, so that later nothing needs to be learned
        static readonly Dictionary<Type, int[]> factsOf = new Dictionary<Type, int[]>(); static long moved, emptied; static double movedS;
        static void MoveIn()
        {
            var sw = Stopwatch.StartNew(); moved = emptied = 0; var all = new HashSet<object>(new ByRef());
            var ps = new List<Pawn>(); foreach (var m in Find.Maps) ps.AddRange(m.mapPawns.AllPawns); if (Find.WorldPawns != null) ps.AddRange(Find.WorldPawns.AllPawnsAliveOrDead);
            foreach (var p in ps) foreach (var o in PawnTableTest.Reach(p, 30000)) if (!(o is Thing) || o is Pawn) all.Add(o);
            foreach (var o in all) MoveIn(o);
            movedS = sw.Elapsed.TotalSeconds; PawnTableLog.Line($"{moved:N0} values of {all.Count:N0} objects moved into the tree in {movedS:0.0} s" + (Wipe ? $"; {emptied:N0} of the pawns' own fields emptied" : ""));
        }
        internal static void MoveIn(object o)
        {
            var t = o.GetType();
            if (!factsOf.TryGetValue(t, out var l)) factsOf[t] = l = Enumerable.Range(0, cols.Length).Where(i => PawnWatch.facts[i].f.DeclaringType.IsAssignableFrom(t)).ToArray();
            if (l.Length == 0 || o is ThingComp c && !(c.parent is Pawn)) return;
            foreach (int i in l) if (!cols[i].isSlot && !cols[i].none && (cols[i].sp.slot != null || cols[i].sp.link != null))
                {
                    var f = PawnWatch.facts[i].f; if (cols[i].sp.slot == null && cols[i].sp.pawnOf(o) == null) continue;
                    int row = RowOf(cols[i].sp, o); if (!cols[i].Known(row)) { cols[i].SetBoxed(row, f.GetValue(o)); moved++; }
                    if (Wipe && !cols[i].both) { f.SetValue(o, f.FieldType.IsValueType ? RuntimeHelpers.GetUninitializedObject(f.FieldType) : null); emptied++; }
                }
        }

        static void Fail(Exception e)
        {
            if (Problem != "") return; Problem = e.GetType().Name + ": " + e.Message; PawnTableLog.Line("THE TREE FAILED, the values go back into the pawns and the game goes on: " + e);
            try { PutBack(); } catch (Exception x) { PawnTableLog.Line("putting the values back: " + x); }
            On = false;
        }
        static string copies = "";
        static void CheckCopies()
        {
            long right = 0, wrong = 0; var by = new List<(string n, long w)>();
            for (int i = 0; i < cols.Length; i++) if (cols[i].both && !cols[i].none) { long w = 0; cols[i].Copies(PawnWatch.facts[i].f, ref right, ref w); wrong += w; if (w > 0) by.Add((PawnWatch.facts[i].f.DeclaringType.Name + "." + PawnWatch.facts[i].f.Name, w)); }
            copies = $"facts that stand in both places, compared at the end: right {right:N0}, out of date {wrong:N0}" + (wrong > 0 ? " (" + string.Join(", ", by.OrderByDescending(x => x.w).Take(25).Select(x => x.n + " " + x.w.ToString("N0"))) + ")" : "");
        }
        static void PutBack() { putBack = 0; for (int i = 0; i < cols.Length; i++) if (!cols[i].both) cols[i].PutBack(PawnWatch.facts[i].f, ref putBack); }
        public static void Begin() { if (!Built) return; ran = new long[PawnWatch.Sites]; writes = new long[ran.Length]; wrote = new long[ran.Length]; Count = Rec = false; recN = 0; On = Problem == ""; foreach (var s in spaces) s.slow = 0; sampled = 0; if (On && Current.Game != null) try { MoveIn(); } catch (Exception e) { Fail(e); } }
        public static void End() { if (!On) return; var sw = Stopwatch.StartNew(); PutBack(); On = false; putBackS = sw.Elapsed.TotalSeconds; PawnTableLog.Line($"{putBack:N0} values put back into the pawns in {putBackS:0.0} s"); }
        public static void Forget() { On = false; foreach (var s in spaces) { s.owners = new object[1024]; s.count = 0; s.extra.Clear(); } foreach (var c in cols) c.Clear(); sampled = 0; }

        // for the measurements (PawnAccess)
        internal static Col ColAt(int fact) => cols[fact];
        internal static long RanAt(int site) => ran[site]; 
        internal static void EmitRead(List<CodeInstruction> r, int fact, FieldInfo f, ILGenerator gen) { LocalBuilder row = null; Emit(r, fact, f, 0, 0, gen, new Dictionary<Type, LocalBuilder>(), ref row, false, null); }
        public static string Report()
        {
            if (!Built) return "";
            copies = ""; try { CheckCopies(); } catch (Exception e) { copies = "comparing the copies: " + e.Message; }
            long bytes = 0; int used = 0, shared = 0; foreach (var c in cols) { var z = c.Size(); if (z.known == 0) continue; used++; bytes += z.bytes; if (z.shared) shared++; }
            var did = new HashSet<int>(); int places = 0; for (int i = 0; i < ran.Length; i++) if (ran[i] + writes[i] > 0) { places++; did.Add(PawnWatch.MethodAt(i)); }
            var sb = new StringBuilder(); sb.AppendLine("      THE TREE, rows kept in the objects" + (Problem == "" ? "" : "; PROBLEM: " + Problem));
            string kept = Full ? $"{cols.Count(c => c.both && !c.none)} read from the tree but still written in the pawn too (generic methods that couldn't be changed read them there), {cols.Count(c => c.none)} in the object only (no place for a row, the way to the row, or written by code that can't be led to the tree)" : $"{cols.Count(c => c.both && !c.none)} read in the pawn with a copy in the tree, {cols.Count(c => c.none)} of components left out";
            sb.AppendLine($"        {PawnWatch.facts.Count} facts: {cols.Count(c => !c.both && !c.none)} in the tree only{(Wipe ? $" ({emptied:N0} own fields emptied)" : "")}, {kept}; {used} seen, {shared} keep each different value once; {spaces.Sum(s => (long)(s.link != null ? s.extra.Count : s.count)):N0} objects have a row; the tree takes {bytes / 1024.0:N0} KB");
            sb.AppendLine($"        counted in one tick of 97: {sampled:N0} reads, {writes.Sum():N0} writes ({wrote.Sum() * 1e9 / Stopwatch.Frequency / Math.Max(1, writes.Sum()):0} ns each with the clock); {did.Count:N0} methods, {places:N0} places ran with a pawn; {moved:N0} values moved in at the start in {movedS:0.0} s; reads by the slower way {spaces.Sum(s => s.slow):N0}{string.Concat(spaces.Where(s => s.slow > 0).OrderByDescending(s => s.slow).Take(8).Select(s => ", " + s.at.Name + " " + s.slow.ToString("N0")))}");
            if (copies != "") sb.AppendLine("        " + copies);
            return sb.ToString();
        }
    }
}
