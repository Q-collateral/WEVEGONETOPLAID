using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // The full tree with short ways to the data. A pawn's row stands in the pawn (as in PawnTree); every fact is one column in
    // memory that never moves, and the changed methods go there by themselves, without calling anything:
    //   row -> value                      most facts
    //   row -> number -> value            what never changes (defs: the game's own numbers) and factions, maps, beliefs: each kept once
    //   row -> value, over the links      "pawn, its mind, its handler, its state": the parts a pawn has one of have the pawn's
    //                                     row number, so the last fact is read at once. A yes/no per pawn and link tells that the
    //                                     part is there and is the right one; else the links are followed one by one.
    // A row is filled with everything the object has when it is made, so what the tree says is always known. When a column gets
    // too small a larger one takes its place, and the one place that says where it stands is changed ("cells"). Whoever is
    // handed the address of a fact gets the address in the column. Small methods that were changed are copied into the methods
    // that call them, which the runtime no longer does for them. Used by one benchmark command only.
    public static class PawnFast
    {
        const int Mark = PawnTree.Mark, Most = PawnTree.Most, OwnersAt = 4096, ListsAt = 5120, FlagsAt = 6144;
        public static bool Use, On, Counting, Count, Rec, Wipe; public static string Problem = "";
        internal sealed class ByRef : IEqualityComparer<object> { public new bool Equals(object a, object b) => ReferenceEquals(a, b); public int GetHashCode(object o) => RuntimeHelpers.GetHashCode(o); }
        delegate T OwnOf<T>(object o); delegate void PutOwn<T>(object o, T x); delegate ref T PlaceOf<T>(object o);

        internal sealed class Space
        {
            public Type at; public int index; public FieldInfo slot, link; public PawnTree.IntOf slotOf; public AccessTools.FieldRef<object, Pawn> pawnOf; public int slotFact = -1; public bool byPawn;
            public object[] owners; public int count, room; public long slow; public readonly Dictionary<object, int> extra = new Dictionary<object, int>(new ByRef()); public readonly List<int> facts = new List<int>(), parts = new List<int>();
        }
        // every different thing once: number 0 is nothing; defs have the game's own number (and one more)
        internal sealed class Reg
        {
            public Type type; public int index; public object[] list; public int count; readonly Dictionary<object, ushort> find = new Dictionary<object, ushort>(new ByRef());
            public void Begin()
            {
                find.Clear(); count = 1; int n = 256; var defs = new List<Def>(); if (typeof(Def).IsAssignableFrom(type) && type != typeof(Def)) try { defs.AddRange(GenDefDatabase.GetAllDefsInDatabaseForDef(type)); } catch { }
                foreach (var d in defs) if (d.index != ushort.MaxValue) n = Math.Max(n, d.index + 64);
                list = Pinned<object>(n * 2); cells[ListsAt + index] = Address(list);
                foreach (var d in defs) if (d.index != ushort.MaxValue && list[d.index + 1] == null) { list[d.index + 1] = d; count = Math.Max(count, d.index + 2); }
            }
            public ushort NumberOf(object x)
            {
                if (x == null) return 0;
                if (x is Def d) { int n = d.index + 1; if (n < count && ReferenceEquals(list[n], x)) return (ushort)n; }
                lock (find)
                {
                    if (find.TryGetValue(x, out ushort k)) return k; if (count >= 65535) throw new Exception("more than 65,000 different " + type.Name);
                    if (count == list.Length) { old.Add(list); var y = Pinned<object>(count * 2); list.AsSpan().CopyTo(y); list = y; System.Threading.Thread.MemoryBarrier(); cells[ListsAt + index] = Address(y); }
                    k = (ushort)count; list[k] = x; count++; find[x] = k; return k;
                }
            }
        }
        internal abstract class Col
        {
            public int fact, part = -1, size; public FieldInfo f; public Space sp; public bool both, none, isSlot; public byte whose; public Reg reg;
            public abstract void Grow(int n); public abstract void Load(object o, int row); public abstract void SetBoxed(int row, object x); public abstract object Boxed(int row); public abstract void PutBack(object o, int row); public abstract void Empty(object o); public abstract void Clear();
        }
        internal sealed class Col<T> : Col
        {
            public T[] arr; public ushort[] num; OwnOf<T> own; PutOwn<T> put; PlaceOf<T> place;
            public T Own(object o) => (own ??= MakeOwn(f))(o);
            public ref T Place(object o) => ref (place ??= MakePlace(f))(o);
            public override void Grow(int n)
            {
                if (reg != null) { var y = Pinned<ushort>(n); if (num != null) { num.AsSpan().CopyTo(y); old.Add(num); } num = y; System.Threading.Thread.MemoryBarrier(); cells[fact] = Address(y); }
                else { var y = Pinned<T>(n); if (arr != null) { arr.AsSpan().CopyTo(y); old.Add(arr); } arr = y; System.Threading.Thread.MemoryBarrier(); cells[fact] = Address(y); }
            }
            public T Get(int row) { if (reg == null) return arr[row]; object x = reg.list[num[row]]; return Unsafe.As<object, T>(ref x); }
            public void Set(int row, T x) { if (reg == null) Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(arr), row) = x; else num[row] = reg.NumberOf(Unsafe.As<T, object>(ref x)); }
            public override void Load(object o, int row) => Set(row, Own(o));
            public override void SetBoxed(int row, object x) => Set(row, (T)x);
            public override object Boxed(int row) => Get(row);
            public override void PutBack(object o, int row) => (put ??= MakePut(f))(o, Get(row));
            public override void Empty(object o) => (put ??= MakePut(f))(o, default);
            public override void Clear() { arr = null; num = null; }
            static DynamicMethod Dm(string n, Type ret, params Type[] args) => new DynamicMethod(n, ret, args, typeof(PawnFast).Module, true);
            static OwnOf<T> MakeOwn(FieldInfo f) { var d = Dm("own", typeof(T), typeof(object)); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Ldfld, f); g.Emit(OpCodes.Ret); return (OwnOf<T>)d.CreateDelegate(typeof(OwnOf<T>)); }
            static PutOwn<T> MakePut(FieldInfo f) { var d = Dm("put", typeof(void), typeof(object), typeof(T)); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Ldarg_1); g.Emit(OpCodes.Stfld, f); g.Emit(OpCodes.Ret); return (PutOwn<T>)d.CreateDelegate(typeof(PutOwn<T>)); }
            static PlaceOf<T> MakePlace(FieldInfo f) { var d = Dm("place", typeof(T).MakeByRefType(), typeof(object)); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Ldflda, f); g.Emit(OpCodes.Ret); return (PlaceOf<T>)d.CreateDelegate(typeof(PlaceOf<T>)); }
        }
        static T[] Pinned<T>(int n) => GC.AllocateArray<T>(n, true);
        static unsafe nint Address<T>(T[] a) => (nint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(a));

        // where each column, list and table of owners stands now; this table itself never moves
        static readonly nint[] cells = Pinned<nint>(FlagsAt + 1); static readonly List<object> old = new List<object>(); static readonly object gate = new object();
        internal static Col[] cols = Array.Empty<Col>(); static readonly List<Space> spaces = new List<Space>(); static readonly List<Reg> regs = new List<Reg>(); static Space pawns; static ulong[] flags; static readonly List<int> parts = new List<int>();
        static readonly Dictionary<FieldInfo, int> factOf = new Dictionary<FieldInfo, int>(); static int main; static long grown, moved, emptied, given; static double movedS, putBackS;
        static Type Cell(Type t) => t.IsValueType ? t : typeof(object);
        static bool Four(Type t) => t == typeof(int) || t == typeof(float) || t == typeof(uint) || t.IsEnum && (Enum.GetUnderlyingType(t) == typeof(int) || Enum.GetUnderlyingType(t) == typeof(uint));

        // ---------------- which fact stands where ----------------
        internal static void Plan(List<PawnWatch.Fact> facts, HashSet<int> addressed, List<(int size, bool saving, List<(int fact, int kind)> uses)> uses)
        {
            main = Environment.CurrentManagedThreadId; cols = new Col[facts.Count]; var free = new Dictionary<Type, int>(); var byType = new Dictionary<Type, Space>(); var single = PawnTree.Single();
            for (int i = 0; i < facts.Count; i++) factOf[facts[i].f] = i;
            var readers = new int[facts.Count]; foreach (var u in uses) if (!u.saving) foreach (var (f, k) in u.uses) if (k != 1) readers[f]++;
            for (int pass = 0; pass < 2; pass++) foreach (int i in Enumerable.Range(0, facts.Count).OrderBy(i => readers[i]).ThenBy(i => i))
            {
                var f = facts[i]; if (f.both || f.unheard || f.f.IsInitOnly || !Four(f.f.FieldType) || f.f.Name == "thingIDNumber" || pass < 1 && f.f.Name == "loadID") continue;
                if (f.f.DeclaringType == typeof(Thing) && f.f.Name != "hitPointsInt" || f.f.DeclaringType == typeof(ThingWithComps) || f.f.DeclaringType == typeof(Pawn)) continue;
                if (!free.ContainsKey(f.f.DeclaringType)) free[f.f.DeclaringType] = i;
            }
            FieldInfo LinkOf(Type c) => PawnTree.Chain(c).SelectMany(t => t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)).FirstOrDefault(f => f.FieldType == typeof(Pawn) && (f.Name == "pawn" || f.Name == "parentPawn" || f.Name == "parent"));
            Space SpaceOf(Type c)
            {
                Type anchor = PawnTree.Chain(c).FirstOrDefault(t => free.ContainsKey(t)); var key = anchor ?? c; if (byType.TryGetValue(key, out var s)) return s;
                s = new Space { at = key, index = spaces.Count }; var l = single.Contains(key) ? LinkOf(key) : null;
                if (anchor != null) { s.slotFact = free[anchor]; s.slot = facts[s.slotFact].f; s.slotOf = PawnTree.MakeSlotOf(anchor, s.slot); }
                if (l != null) { s.link = l; s.pawnOf = AccessTools.FieldRefAccess<object, Pawn>(l); s.byPawn = true; }
                byType[key] = s; spaces.Add(s); return s;
            }
            pawns = SpaceOf(typeof(Pawn)); if (pawns.slot == null || pawns.slot.Name != "hitPointsInt") throw new Exception("no place for a pawn's row"); pawns.byPawn = true; pawns.link = null; pawns.pawnOf = null;
            var regOf = new Dictionary<Type, Reg>();
            for (int i = 0; i < facts.Count; i++)
            {
                var f = facts[i]; var t = f.f.FieldType; var c = (Col)Activator.CreateInstance(typeof(Col<>).MakeGenericType(Cell(t))); c.fact = i; c.f = f.f; c.whose = f.whose; c.both = f.both; c.sp = SpaceOf(f.f.DeclaringType); c.isSlot = c.sp.slotFact == i;
                c.none = f.unheard || c.sp.slot == null && c.sp.link == null || f.f.GetRequiredCustomModifiers().Length > 0 || f.both && (addressed.Contains(i) || f.f.Name == "holdingOwner");      // (who holds a thing is written by ThingOwner<T>)
                if (!addressed.Contains(i) && (typeof(Def).IsAssignableFrom(t) || t == typeof(Faction) || t == typeof(Ideo) || t == typeof(Map))) { if (!regOf.TryGetValue(t, out var g)) { regOf[t] = g = new Reg { type = t, index = regs.Count }; regs.Add(g); } c.reg = g; }
                c.size = c.reg != null ? 2 : t.IsValueType ? (int)typeof(PawnFast).GetMethod(nameof(SizeOf), BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(t).Invoke(null, null) : 8; cols[i] = c;
            }
            foreach (var c in cols) if (spaces.Any(s => s.link == c.f)) c.none = true;
            foreach (var c in cols) if (!c.none) c.sp.facts.Add(c.fact);
            // the links that can be jumped over: to a part a pawn has one of, whose facts stand in the pawn's row
            foreach (var c in cols) if (!c.none && c.reg == null && !addressed.Contains(c.fact) && c.sp.byPawn && c.f.FieldType.IsClass && single.Contains(c.f.FieldType) && parts.Count < 64 && spaces.Any(s => s.byPawn && s != pawns && s.facts.Count > 0 && cols.Any(d => d.sp == s && !d.none && d.f.DeclaringType.IsAssignableFrom(c.f.FieldType)))) { c.part = parts.Count; parts.Add(c.fact); c.sp.parts.Add(c.fact); }
            PawnTableLog.Line($"short ways: {spaces.Count(s => s.slot != null && s.facts.Count > 0)} kinds of objects hold their row, {spaces.Count(s => s.slot == null && s.link != null)} use their pawn's; {spaces.Count(s => s.byPawn)} kinds are numbered like their pawn, {parts.Count} links can be jumped over ({string.Join(" ", parts.Select(p => cols[p].f.DeclaringType.Name + "." + cols[p].f.Name))}); {cols.Count(c => !c.none && c.reg == null)} facts stand straight in their column, {cols.Count(c => !c.none && c.reg != null)} as a number of {regs.Count} lists, {cols.Count(c => c.none)} in the object only, {cols.Count(c => c.both && !c.none)} in both: {string.Join(" ", cols.Where(c => c.both && !c.none).Select(c => c.f.DeclaringType.Name + "." + c.f.Name + (c.part >= 0 ? "(jump)" : "") + (c.isSlot ? "(row)" : "")))}; in the object only: {string.Join(" ", cols.Where(c => c.none).Select(c => c.f.DeclaringType.Name + "." + c.f.Name))}");
        }
        static int SizeOf<T>() => Unsafe.SizeOf<T>();
        static readonly HashSet<int> kept = new HashSet<int>();
        // a method that uses this fact couldn't be changed: the fact stays in the object, for all methods (then all are changed once more)
        internal static void Keep(int fact) { if (!Use || cols.Length <= fact || cols[fact] == null || cols[fact].none) return; if (cols[fact].isSlot) { if (Problem == "") Problem = "a method that uses " + cols[fact].f.Name + " couldn't be changed"; } else kept.Add(fact); }
        internal static bool DropKept()
        {
            if (kept.Count == 0) return false; PawnTableLog.Line($"{kept.Count} facts stay in the object, a method that uses them couldn't be changed: " + string.Join(" ", kept.Select(k => cols[k].f.DeclaringType.Name + "." + cols[k].f.Name)));
            foreach (int k in kept) { var c = cols[k]; c.none = true; c.sp.facts.Remove(k); if (c.part >= 0) { c.part = -1; c.sp.parts.Remove(k); parts.Remove(k); } }
            kept.Clear(); factsOf.Clear(); spacesOf.Clear(); return true;
        }

        // ---------------- rows ----------------
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "hitPointsInt")] static extern ref int HitPoints(Thing t);
        static readonly Dictionary<Type, Space[]> spacesOf = new Dictionary<Type, Space[]>(); static readonly Dictionary<(Space, Type), Col[]> factsOf = new Dictionary<(Space, Type), Col[]>();
        static Space[] SpacesOf(Type t) { lock (gate) { if (!spacesOf.TryGetValue(t, out var l)) spacesOf[t] = l = spaces.Where(s => s.facts.Any(i => cols[i].f.DeclaringType.IsAssignableFrom(t))).ToArray(); return l; } }
        static Col[] FactsOf(Space s, Type t) { if (!factsOf.TryGetValue((s, t), out var l)) factsOf[(s, t)] = l = s.facts.Where(i => cols[i].f.DeclaringType.IsAssignableFrom(t)).Select(i => cols[i]).OrderBy(c => c.isSlot).ToArray(); return l; }

        internal static int RowIf(Space s, object o)
        {
            if (s.slot != null) { int n = s.slotOf(o) ^ Mark; return (uint)n < Most ? n : -1; }
            var p = s.pawnOf(o); if (p == null) return -1; int r = HitPoints(p) ^ Mark; if ((uint)r >= Most) return -1;
            var w = s.owners; if ((uint)r < (uint)w.Length && ReferenceEquals(w[r], o)) return r;
            if (s.extra.Count == 0) return -1; lock (gate) { if (!s.extra.TryGetValue(o, out r)) return -1; if (Count) s.slow++; return r; }
        }
        static void Room(Space s, int n)
        {
            if (n < s.room) return; int to = Math.Max(4096, s.room * 2); while (to <= n) to *= 2; bool again = s.room > 0; if (again) { grown++; growing++; System.Threading.Interlocked.MemoryBarrierProcessWide(); }
            foreach (int i in s.facts) cols[i].Grow(to); var y = Pinned<object>(to); if (s.owners != null) { s.owners.AsSpan().CopyTo(y); old.Add(s.owners); } s.owners = y; cells[OwnersAt + s.index] = Address(y); s.room = to; if (again) System.Threading.Interlocked.Increment(ref growing);
        }
        static volatile int growing;       // odd: columns are being copied into larger ones right now, so a value written then is written once more
        static int NewPawnNumber()
        {
            int n = ++pawns.count; if (n >= Most) throw new Exception("too many rows"); if (n < pawns.room) return n;
            foreach (var s in spaces) if (s.byPawn) Room(s, n); GrowFlags(); return n;
        }
        static void GrowFlags() { var f = Pinned<ulong>(pawns.room); if (flags != null) { flags.AsSpan().CopyTo(f); old.Add(flags); } flags = f; cells[FlagsAt] = Address(f); }
        // the row of an object, made and filled if it has none; -1: it doesn't know its pawn yet
        internal static int RowOf(Space s, object o)
        {
            int n = RowIf(s, o); if (n >= 0) return n;
            lock (gate)
            {
                n = RowIf(s, o); if (n >= 0) return n; int own = -1;
                if (s == pawns) n = NewPawnNumber();
                else if (s.byPawn)
                {
                    var p = s.pawnOf(o); if (p == null) return -1; own = RowOf(pawns, p); n = RowIf(s, o); if (n >= 0) return n;
                    n = s.owners[own] == null ? own : NewPawnNumber(); if (n != own && s.slot == null) s.extra[o] = n;
                }
                else { n = ++s.count; if (n >= Most) throw new Exception("too many rows"); Room(s, n); }
                var l = FactsOf(s, o.GetType()); foreach (var c in l) c.Load(o, n); moved += l.Length; given++;
                s.owners[n] = o; System.Threading.Thread.MemoryBarrier(); if (s.slot != null) s.slotOf(o) = n ^ Mark;
                if (Wipe) foreach (var c in l) if (!c.isSlot && !c.both) { c.Empty(o); emptied++; }
                foreach (int k in s.parts) if (cols[k].f.DeclaringType.IsInstanceOfType(o)) Flag(cols[k], n);
                if (own >= 0) foreach (int k in parts) if (cols[k].f.FieldType.IsInstanceOfType(o)) Flag(cols[k], own);
                return n;
            }
        }
        // is the part behind this link there, and does it have the same row in every table it is in?
        static void Flag(Col link, int row)
        {
            lock (gate)
            {
                object o = link.Boxed(row); bool ok = o != null; if (ok) foreach (var s in SpacesOf(o.GetType())) if (s.byPawn && RowOf(s, o) != row) ok = false;
                ulong bit = 1UL << link.part; if (ok) flags[row] |= bit; else flags[row] &= ~bit;
            }
        }

        // ---------------- called by the game's code ----------------
        static bool Put<T>(object o, T x, int slot, int id)       // -> is the object's own field to be written too?
        {
            if (!On || o == null) return true;
            var c = Unsafe.As<Col<T>>(cols[id & 4095]); int row = slot ^ Mark;
            try
            {
                if (c.sp.slot == null || (uint)row >= Most)
                {
                    if (c.whose == 1 && !(o is Pawn) || c.whose == 2 && !(o is ThingComp tc && tc.parent is Pawn)) return true;
                    row = RowOf(c.sp, o); if (row < 0) return true;
                }
                if (Environment.CurrentManagedThreadId == main) { int g; do { g = growing; c.Set(row, x); } while (g != growing || (g & 1) != 0); } else lock (gate) c.Set(row, x);
                if (c.part >= 0) Flag(c, row); if (Count) writes++;
                return c.both;
            }
            catch (Exception e) { Fail(e); return true; }
        }
        static object SlowLink(object o, int fact) => SlowRead<object>(o, fact);
        static T SlowRead<T>(object o, int fact)
        {
            if (o == null) throw new NullReferenceException(); var c = Unsafe.As<Col<T>>(cols[fact]); int row = On ? RowIf(c.sp, o) : -1;
            if (Count) { slowWay++; if (row >= 0) slowIn++; } return row >= 0 ? c.Get(row) : c.Own(o);
        }
        static ref T SlowPlace<T>(object o, int fact)
        {
            if (o == null) throw new NullReferenceException(); var c = Unsafe.As<Col<T>>(cols[fact]); int row = On ? RowIf(c.sp, o) : -1;
            if (row >= 0 && c.reg == null) return ref c.arr[row]; return ref c.Place(o);
        }
        // saving: the object's own field gets the value, then its address can be handed out
        static void SyncOwn(object o, int fact) { if (!On || o == null) return; int row = RowIf(cols[fact].sp, o); if (row >= 0) cols[fact].PutBack(o, row); }
        internal static long writes, slowWay, slowIn, sampled; internal static long[] ran = Array.Empty<long>(); internal static int[] recRow = Array.Empty<int>(), recSite = Array.Empty<int>(); internal static int recN, recTicks;
        static void Note(int row, int site) { if (!Count) return; sampled++; ran[site]++; if (Rec) { int i = System.Threading.Interlocked.Increment(ref recN) - 1; if (i < recRow.Length) { recRow[i] = row; recSite[i] = site; } } }
        internal static void Held(Pawn p, int fact, ThingOwner holder) { if (On && !cols[fact].none) cols[fact].SetBoxed(RowOf(pawns, p), holder); }

        // ---------------- the changed code ----------------
        internal sealed class SiteInfo { public int[] links; public int fact, method; public bool address; }
        internal static readonly List<SiteInfo> sites = new List<SiteInfo>();
        static MethodInfo Gen(string n, Type t) => typeof(PawnFast).GetMethod(n, BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(Cell(t));
        static readonly MethodInfo asRef = typeof(Unsafe).GetMethods().First(m => m.Name == "AsRef" && m.GetParameters()[0].ParameterType == typeof(void*));
        static unsafe long CellAt(int i) => (long)Address(cells) + i * 8L;

        internal sealed class Writer
        {
            public readonly List<CodeInstruction> r = new List<CodeInstruction>(); readonly ILGenerator gen; readonly Dictionary<Type, LocalBuilder> value = new Dictionary<Type, LocalBuilder>(), place = new Dictionary<Type, LocalBuilder>(); LocalBuilder row, it, its; public int method = -1; public bool counting;
            public Writer(ILGenerator g) { gen = g; }
            void I(OpCode o, object x = null) => r.Add(new CodeInstruction(o, x));
            void L(Label l) { var n = new CodeInstruction(OpCodes.Nop); n.labels.Add(l); r.Add(n); }
            LocalBuilder Row => row ??= gen.DeclareLocal(typeof(int));
            LocalBuilder Value(Type t) { if (!value.TryGetValue(t, out var l)) value[t] = l = gen.DeclareLocal(t); return l; }
            LocalBuilder Spot(Type t) { t = Cell(t); if (!place.TryGetValue(t, out var l)) place[t] = l = gen.DeclareLocal(t.MakeByRefType()); return l; }
            // -> address of the row's place in the table that stands at this cell
            void At(int cell, int size) { I(OpCodes.Ldc_I8, CellAt(cell)); I(OpCodes.Conv_I); I(OpCodes.Ldind_I); I(OpCodes.Ldloc, Row); I(OpCodes.Conv_I); if (size > 1) { I(OpCodes.Ldc_I4, size); I(OpCodes.Mul); } I(OpCodes.Add); }
            // [owner] -> [what is asked]; from the owner over the links to the fact
            public void Get(int[] links, int fact, bool address)
            {
                int first = links.Length > 0 ? links[0] : fact; var s = cols[first].sp; var c = cols[fact]; var t = c.f.FieldType; var slow = gen.DefineLabel(); var done = gen.DefineLabel(); bool held = s.slot != null;
                if (held) { I(OpCodes.Dup); I(OpCodes.Ldflda, s.slot); I(OpCodes.Ldind_I4); I(OpCodes.Ldc_I4, Mark); I(OpCodes.Xor); I(OpCodes.Stloc, Row); I(OpCodes.Ldloc, Row); I(OpCodes.Ldc_I4, Most); I(OpCodes.Bge_Un, slow); }
                else
                {
                    it ??= gen.DeclareLocal(typeof(object)); its ??= gen.DeclareLocal(typeof(Pawn));
                    I(OpCodes.Dup); I(OpCodes.Stloc, it); I(OpCodes.Ldfld, s.link); I(OpCodes.Stloc, its); I(OpCodes.Ldloc, its); I(OpCodes.Brfalse, slow);
                    I(OpCodes.Ldloc, its); I(OpCodes.Ldflda, pawns.slot); I(OpCodes.Ldind_I4); I(OpCodes.Ldc_I4, Mark); I(OpCodes.Xor); I(OpCodes.Stloc, Row); I(OpCodes.Ldloc, Row); I(OpCodes.Ldc_I4, Most); I(OpCodes.Bge_Un, slow);
                    At(OwnersAt + s.index, 8); I(OpCodes.Ldind_Ref); I(OpCodes.Ldloc, it); I(OpCodes.Bne_Un, slow);
                }
                if (links.Length > 0)
                {
                    ulong mask = 0; foreach (int k in links) mask |= 1UL << cols[k].part;
                    At(FlagsAt, 8); I(OpCodes.Ldind_I8); I(OpCodes.Ldc_I8, (long)mask); I(OpCodes.And); if (links.Length == 1) I(OpCodes.Brfalse, slow); else { I(OpCodes.Ldc_I8, (long)mask); I(OpCodes.Bne_Un, slow); }
                }
                if (counting) { sites.Add(new SiteInfo { links = links, fact = fact, method = method, address = address }); I(OpCodes.Ldloc, Row); I(OpCodes.Ldc_I4, sites.Count - 1); I(OpCodes.Call, AccessTools.Method(typeof(PawnFast), nameof(Note))); }
                if (held) I(OpCodes.Pop);
                if (address) { At(fact, c.size); I(OpCodes.Call, asRef.MakeGenericMethod(Cell(t))); I(OpCodes.Stloc, Spot(t)); }
                else if (c.reg != null) { I(OpCodes.Ldc_I8, CellAt(ListsAt + c.reg.index)); I(OpCodes.Conv_I); I(OpCodes.Ldind_I); At(fact, 2); I(OpCodes.Ldind_U2); I(OpCodes.Conv_I); I(OpCodes.Ldc_I4_8); I(OpCodes.Mul); I(OpCodes.Add); I(OpCodes.Ldind_Ref); }
                else { At(fact, c.size); if (t.IsValueType) I(OpCodes.Ldobj, t); else I(OpCodes.Ldind_Ref); }
                I(OpCodes.Br, done); L(slow); if (!held) I(OpCodes.Ldloc, it);
                foreach (int k in links) { I(OpCodes.Ldc_I4, k); I(OpCodes.Call, AccessTools.Method(typeof(PawnFast), nameof(SlowLink))); }
                if (address) { if (held && links.Length == 0) I(OpCodes.Ldflda, c.f); else { I(OpCodes.Ldc_I4, fact); I(OpCodes.Call, Gen(nameof(SlowPlace), t)); } I(OpCodes.Stloc, Spot(t)); }
                else if (held && links.Length == 0) I(OpCodes.Ldfld, c.f); else { I(OpCodes.Ldc_I4, fact); I(OpCodes.Call, Gen(nameof(SlowRead), t)); }
                L(done); if (address) I(OpCodes.Ldloc, Spot(t));
            }
            // [owner, value] ->
            public void Set(int fact)
            {
                var c = cols[fact]; var t = c.f.FieldType; var v = Value(t); var skip = gen.DefineLabel(); var end = gen.DefineLabel();
                I(OpCodes.Stloc, v); if (c.sp.slot != null) { I(OpCodes.Dup); I(OpCodes.Ldflda, c.sp.slot); I(OpCodes.Ldind_I4); } else I(OpCodes.Ldc_I4_0); I(OpCodes.Stloc, Row);
                I(OpCodes.Dup); I(OpCodes.Ldloc, v); I(OpCodes.Ldloc, Row); I(OpCodes.Ldc_I4, fact); I(OpCodes.Call, Gen(nameof(Put), t)); I(OpCodes.Brfalse, skip); I(OpCodes.Ldloc, v); I(OpCodes.Stfld, c.f); I(OpCodes.Br, end); L(skip); I(OpCodes.Pop); L(end);
            }
            public void OwnAddress(int fact) { I(OpCodes.Dup); I(OpCodes.Ldc_I4, fact); I(OpCodes.Call, AccessTools.Method(typeof(PawnFast), nameof(SyncOwn))); I(OpCodes.Ldflda, cols[fact].f); }
        }
        static bool Fact(CodeInstruction c, out Col col) { col = null; if (c.operand is FieldInfo f && factOf.TryGetValue(f, out int k) && !cols[k].none) col = cols[k]; return col != null; }
        internal static IEnumerable<CodeInstruction> Change(IEnumerable<CodeInstruction> code, ILGenerator gen, MethodBase original, int method)
        {
            var l = new List<CodeInstruction>(); int budget = 2500, locals = 0; var body = code.ToList();
            for (int i = 0; i < body.Count; i++) Paste(l, body[i], i > 0 ? body[i - 1] : null, gen, original, 0, ref budget, ref locals);
            var w = new Writer(gen) { method = method, counting = Counting }; bool saving = original.Name.IndexOf("Expose", StringComparison.Ordinal) >= 0;
            for (int i = 0; i < l.Count; i++)
            {
                var c = l[i]; if (!Fact(c, out var col) || c.opcode != OpCodes.Ldfld && c.opcode != OpCodes.Ldflda && c.opcode != OpCodes.Stfld) { w.r.Add(c); continue; }
                int at = w.r.Count, last = i;
                if (c.opcode == OpCodes.Stfld) w.Set(col.fact);
                else
                {
                    var links = new List<int>(); bool address = c.opcode == OpCodes.Ldflda; var end = col;
                    while (!address && end.part >= 0 && last + 1 < l.Count && l[last + 1].labels.Count == 0 && l[last + 1].blocks.Count == 0 && (l[last + 1].opcode == OpCodes.Ldfld || l[last + 1].opcode == OpCodes.Ldflda) && Fact(l[last + 1], out var next) && next.sp.byPawn && next.f.DeclaringType.IsAssignableFrom(end.f.FieldType) && !(l[last + 1].opcode == OpCodes.Ldflda && next.reg != null))
                    { links.Add(end.fact); end = next; last++; address = l[last].opcode == OpCodes.Ldflda; }
                    if (address && end.reg != null) w.OwnAddress(end.fact); else w.Get(links.ToArray(), end.fact, address); if (links.Count > 0) jumps++;
                }
                var first = w.r[at]; first.labels.AddRange(c.labels); foreach (var b in c.blocks) if (b.blockType != ExceptionBlockType.EndExceptionBlock) first.blocks.Add(b); foreach (var b in l[last].blocks) if (b.blockType == ExceptionBlockType.EndExceptionBlock) w.r[w.r.Count - 1].blocks.Add(b);
                i = last;
            }
            return w.r;
        }
        internal static long jumps, pasted;

        // ---------------- small methods, copied into their callers ----------------
        const int Small = 64;
        sealed class Ins { public OpCode op; public object arg; public int at, target = -1; }
        sealed class Body { public List<Ins> ins; public Type[] args, locals; public bool onlyFirst, asks; }
        static readonly Dictionary<MethodBase, Body> pasteable = new Dictionary<MethodBase, Body>();
        static Body Read(MethodBase m)
        {
            if (m.IsAbstract || m.IsConstructor || m.IsVirtual && !m.IsFinal && !m.DeclaringType.IsSealed || m.ContainsGenericParameters || m.IsGenericMethod || m.DeclaringType.IsGenericType || m.DeclaringType.IsValueType || (m.GetMethodImplementationFlags() & MethodImplAttributes.Synchronized) != 0) return null;
            var b = m.GetMethodBody(); var il = b?.GetILAsByteArray(); if (il == null || il.Length > Small || b.ExceptionHandlingClauses.Count > 0 || ((MethodInfo)m).ReturnType.IsByRef) return null;
            var pi = Harmony.GetPatchInfo(m); if (pi != null && pi.Owners.Any(o => !o.StartsWith(PawnWatch.Id))) return null;       // changed by someone else too: the call must stay
            var r = new List<Ins>(); var mod = m.Module;
            for (int i = 0; i < il.Length;)
            {
                var x = new Ins { at = i }; var op = PawnWatch.OpAt(il, i); i += op.Size; x.op = op;
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineBrTarget: x.target = i + 1 + (sbyte)il[i]; i++; break;
                    case OperandType.InlineBrTarget: x.target = i + 4 + BitConverter.ToInt32(il, i); i += 4; break;
                    case OperandType.ShortInlineI: x.arg = op == OpCodes.Ldc_I4_S ? (object)(int)(sbyte)il[i] : il[i]; i++; break;
                    case OperandType.InlineI: x.arg = BitConverter.ToInt32(il, i); i += 4; break;
                    case OperandType.InlineI8: x.arg = BitConverter.ToInt64(il, i); i += 8; break;
                    case OperandType.ShortInlineR: x.arg = BitConverter.ToSingle(il, i); i += 4; break;
                    case OperandType.InlineR: x.arg = BitConverter.ToDouble(il, i); i += 8; break;
                    case OperandType.InlineString: x.arg = mod.ResolveString(BitConverter.ToInt32(il, i)); i += 4; break;
                    case OperandType.InlineField: x.arg = mod.ResolveField(BitConverter.ToInt32(il, i)); i += 4; break;
                    case OperandType.InlineMethod: x.arg = mod.ResolveMethod(BitConverter.ToInt32(il, i)); i += 4; break;
                    case OperandType.InlineType: x.arg = mod.ResolveType(BitConverter.ToInt32(il, i)); i += 4; break;
                    case OperandType.ShortInlineVar: x.arg = (int)il[i]; i++; break;
                    case OperandType.InlineVar: x.arg = (int)BitConverter.ToUInt16(il, i); i += 2; break;
                    default: return null;
                }
                if (x.target >= 0 && x.target <= x.at || op == OpCodes.Leave || op == OpCodes.Leave_S || op == OpCodes.Localloc || op == OpCodes.Jmp || op == OpCodes.Tailcall || op == OpCodes.Volatile || op == OpCodes.Unaligned || op == OpCodes.Ldtoken || op == OpCodes.Throw || op == OpCodes.Rethrow || op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn) return null;
                Plain(x); r.Add(x);
            }
            if (r[r.Count - 1].op != OpCodes.Ret) return null;
            var args = new List<Type>(); if (!m.IsStatic) args.Add(m.DeclaringType); args.AddRange(m.GetParameters().Select(p => p.ParameterType)); if (args.Any(a => a.IsPointer || a.IsByRefLike)) return null;
            return new Body { asks = !m.IsStatic && r.Count > 1 && r[0].op == OpCodes.Ldarg && (int)r[0].arg == 0 && (r[1].op == OpCodes.Ldfld || r[1].op == OpCodes.Ldflda || r[1].op == OpCodes.Callvirt && r[1].arg is MethodBase nx && nx.GetParameters().Length == 0), ins = r, args = args.ToArray(), locals = b.LocalVariables.OrderBy(v => v.LocalIndex).Select(v => v.LocalType).ToArray(), onlyFirst = args.Count == 1 && (m.IsStatic || r.Count > 1 && (r[1].op == OpCodes.Ldfld || r[1].op == OpCodes.Ldflda || r[1].op == OpCodes.Callvirt && r[1].arg is MethodBase ny && ny.GetParameters().Length == 0)) && r[0].op == OpCodes.Ldarg && r.Count(x => x.op == OpCodes.Ldarg || x.op == OpCodes.Ldarga || x.op == OpCodes.Starg) == 1 && !r.Any(x => x.target == 0) };
        }
        static void NotNull(object o) { o.GetType(); }
        // the short forms of an instruction made plain
        static void Plain(Ins x)
        {
            string n = x.op.Name; void To(OpCode o, int i) { x.op = o; x.arg = i; }
            if (x.op == OpCodes.Ldarg_S) x.op = OpCodes.Ldarg; else if (x.op == OpCodes.Ldarga_S) x.op = OpCodes.Ldarga; else if (x.op == OpCodes.Starg_S) x.op = OpCodes.Starg; else if (x.op == OpCodes.Ldloc_S) x.op = OpCodes.Ldloc; else if (x.op == OpCodes.Ldloca_S) x.op = OpCodes.Ldloca; else if (x.op == OpCodes.Stloc_S) x.op = OpCodes.Stloc;
            else if (n.StartsWith("ldarg.") && n.Length == 7) To(OpCodes.Ldarg, n[6] - '0'); else if (n.StartsWith("ldloc.") && n.Length == 7) To(OpCodes.Ldloc, n[6] - '0'); else if (n.StartsWith("stloc.") && n.Length == 7) To(OpCodes.Stloc, n[6] - '0');
            else if (x.op == OpCodes.Ldc_I4_S) x.op = OpCodes.Ldc_I4;
            else if (x.target >= 0) { if (Long.TryGetValue(x.op, out var o)) x.op = o; }
        }
        static readonly Dictionary<OpCode, OpCode> Long = new Dictionary<OpCode, OpCode> { { OpCodes.Br_S, OpCodes.Br }, { OpCodes.Brfalse_S, OpCodes.Brfalse }, { OpCodes.Brtrue_S, OpCodes.Brtrue }, { OpCodes.Beq_S, OpCodes.Beq }, { OpCodes.Bne_Un_S, OpCodes.Bne_Un }, { OpCodes.Bge_S, OpCodes.Bge }, { OpCodes.Bge_Un_S, OpCodes.Bge_Un }, { OpCodes.Bgt_S, OpCodes.Bgt }, { OpCodes.Bgt_Un_S, OpCodes.Bgt_Un }, { OpCodes.Ble_S, OpCodes.Ble }, { OpCodes.Ble_Un_S, OpCodes.Ble_Un }, { OpCodes.Blt_S, OpCodes.Blt }, { OpCodes.Blt_Un_S, OpCodes.Blt_Un } };
        static void Paste(List<CodeInstruction> to, CodeInstruction c, CodeInstruction before, ILGenerator gen, MethodBase original, int depth, ref int budget, ref int locals)
        {
            if (c.opcode != OpCodes.Call && c.opcode != OpCodes.Callvirt || !(c.operand is MethodBase m) || depth > 3 || m == original || c.blocks.Count > 0 || !pasteable.TryGetValue(m, out var b) || budget < b.ins.Count * 12 || locals + b.args.Length + b.locals.Length > 400
                || before != null && (before.opcode == OpCodes.Constrained || before.opcode == OpCodes.Tailcall)) { to.Add(c); return; }
            budget -= b.ins.Count * 12; pasted++; int start = to.Count; LocalBuilder[] a = null; var v = b.locals.Select(t => gen.DeclareLocal(t)).ToArray(); locals += v.Length;
            if (!b.onlyFirst) { a = b.args.Select(t => gen.DeclareLocal(t)).ToArray(); locals += a.Length; for (int i = a.Length - 1; i >= 0; i--) to.Add(new CodeInstruction(OpCodes.Stloc, a[i])); if (c.opcode == OpCodes.Callvirt && !m.IsStatic && !b.asks) { to.Add(new CodeInstruction(OpCodes.Ldloc, a[0])); to.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PawnFast), nameof(NotNull)))); } }
            var labels = new Dictionary<int, Label>(); foreach (var x in b.ins) if (x.target >= 0 && !labels.ContainsKey(x.target)) labels[x.target] = gen.DefineLabel(); Label end = default; bool ended = false; CodeInstruction was = null;
            for (int i = 0; i < b.ins.Count; i++)
            {
                var x = b.ins[i]; CodeInstruction n;
                if (x.op == OpCodes.Ldarg && b.onlyFirst) continue;
                if (x.op == OpCodes.Ret) { if (i == b.ins.Count - 1) { if (!labels.ContainsKey(x.at) && !ended) break; n = new CodeInstruction(OpCodes.Nop); if (ended) n.labels.Add(end); } else { if (!ended) { end = gen.DefineLabel(); ended = true; } n = new CodeInstruction(OpCodes.Br, end); } }
                else if (x.target >= 0) n = new CodeInstruction(x.op, labels[x.target]);
                else if (x.op == OpCodes.Ldarg) n = new CodeInstruction(OpCodes.Ldloc, a[(int)x.arg]); else if (x.op == OpCodes.Ldarga) n = new CodeInstruction(OpCodes.Ldloca, a[(int)x.arg]); else if (x.op == OpCodes.Starg) n = new CodeInstruction(OpCodes.Stloc, a[(int)x.arg]);
                else if (x.op == OpCodes.Ldloc || x.op == OpCodes.Ldloca || x.op == OpCodes.Stloc) n = new CodeInstruction(x.op, v[(int)x.arg]);
                else n = new CodeInstruction(x.op, x.arg);
                if (labels.TryGetValue(x.at, out var lb)) n.labels.Add(lb);
                Paste(to, n, was, gen, m, depth + 1, ref budget, ref locals); was = n;
            }
            if (to.Count == start) to.Add(new CodeInstruction(OpCodes.Nop)); to[start].labels.AddRange(c.labels);
        }

        // which methods are to be changed: those that use a fact in the tree; the small ones among them are copied into their
        // callers, so the callers are changed too (and if they are small, copied themselves)
        internal static List<MethodBase> Select(List<MethodBase> methods, List<(int size, bool saving, List<(int fact, int kind)> uses)> uses, IEnumerable<MethodBase> everything)
        {
            var sw = Stopwatch.StartNew(); pasteable.Clear(); var change = new List<MethodBase>(); var inside = new HashSet<MethodBase>(); var callers = new Dictionary<MethodBase, List<MethodBase>>(); var todo = new Queue<MethodBase>();
            void Take(MethodBase m) { if (!inside.Add(m)) return; change.Add(m); Body b = null; try { b = Read(m); } catch { } if (b != null) { pasteable[m] = b; todo.Enqueue(m); } }
            var seen = new Dictionary<(Module, int), MethodBase>();
            foreach (var m in everything)
            {
                byte[] il = null; try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { } if (il == null || m.ContainsGenericParameters || m.DeclaringType.ContainsGenericParameters) continue; HashSet<MethodBase> once = null;
                foreach (var (op, tok) in PawnWatch.Tokens(il)) if (op == OpCodes.Call || op == OpCodes.Callvirt)
                {
                    if (!seen.TryGetValue((m.Module, tok), out var x)) { try { x = m.Module.ResolveMember(tok) as MethodBase; } catch { } if (x != null && (x.DeclaringType?.Assembly != typeof(Pawn).Assembly && x.DeclaringType?.Assembly != typeof(PawnFast).Assembly)) x = null; seen[(m.Module, tok)] = x; }
                    if (x == null || !(once ??= new HashSet<MethodBase>()).Add(x)) continue; if (!callers.TryGetValue(x, out var l)) callers[x] = l = new List<MethodBase>(); l.Add(m);
                }
            }
            for (int i = 0; i < methods.Count; i++) foreach (var (f, _) in uses[i].uses) if (!cols[f].none) { Take(methods[i]); break; }
            int direct = change.Count; while (todo.Count > 0) if (callers.TryGetValue(todo.Dequeue(), out var l)) foreach (var m in l) Take(m);
            PawnTableLog.Line($"{direct:N0} methods use facts in the tree; {pasteable.Count:N0} small ones are copied into their callers, which makes {change.Count:N0} methods to change ({sw.Elapsed.TotalSeconds:0.0} s)"); return change;
        }

        // ---------------- start and end ----------------
        static void Fail(Exception e)
        {
            if (Problem != "") return; Problem = e.GetType().Name + ": " + e.Message; PawnTableLog.Line("THE TREE FAILED, the values go back into the pawns and the game goes on: " + e);
            try { PutBack(); } catch (Exception x) { PawnTableLog.Line("putting the values back: " + x); } On = false;
        }
        static long PutBack() { long n = 0; foreach (var s in spaces) if (s.owners != null) { int to = s.byPawn ? pawns.count : s.count; for (int i = 1; i <= to && i < s.owners.Length; i++) { var o = s.owners[i]; if (o == null) continue; foreach (var c in FactsOf(s, o.GetType())) if (!c.both) { c.PutBack(o, i); n++; } } } return n; }
        internal static void MoveIn(object o) { if (o is Thing && !(o is Pawn) || o is ThingComp tc && !(tc.parent is Pawn)) return; foreach (var s in SpacesOf(o.GetType())) RowOf(s, o); }
        public static void Begin()
        {
            Forget(); On = Problem == ""; if (!On) return; foreach (var g in regs) g.Begin(); foreach (var s in spaces) if (s.facts.Count > 0 && !s.byPawn) Room(s, 0); foreach (var s in spaces) if (s.byPawn) Room(s, 0); flags = Pinned<ulong>(pawns.room); cells[FlagsAt] = Address(flags); ran = new long[Math.Max(1, sites.Count)];
            if (Current.Game == null) return; var sw = Stopwatch.StartNew();
            try
            {
                var all = new HashSet<object>(new ByRef()); var ps = new List<Pawn>(); foreach (var m in Find.Maps) ps.AddRange(m.mapPawns.AllPawns); if (Find.WorldPawns != null) ps.AddRange(Find.WorldPawns.AllPawnsAliveOrDead);
                foreach (var p in ps) foreach (var o in PawnTableTest.Reach(p, 30000)) if (!(o is Thing) || o is Pawn) all.Add(o);
                foreach (var o in all) MoveIn(o); lock (gate) { if (pawns.count * 2 > pawns.room) { int to = pawns.room * 2; foreach (var s in spaces) if (s.byPawn) Room(s, to - 1); GrowFlags(); } foreach (var s in spaces) if (!s.byPawn && s.count * 2 > s.room) Room(s, s.room); } movedS = sw.Elapsed.TotalSeconds; PawnTableLog.Line($"{moved:N0} values of {given:N0} objects moved into the tree in {movedS:0.0} s" + (Wipe ? $"; {emptied:N0} own fields emptied" : ""));
            }
            catch (Exception e) { Fail(e); }
        }
        public static void End() { if (!On) return; var sw = Stopwatch.StartNew(); long n; lock (gate) n = PutBack(); On = false; putBackS = sw.Elapsed.TotalSeconds; PawnTableLog.Line($"{n:N0} values put back into the pawns in {putBackS:0.0} s"); }
        public static void Forget() { if (!Use) return; if (On) End(); On = Count = Rec = false; foreach (var s in spaces) { s.owners = null; s.count = s.room = 0; s.slow = 0; s.extra.Clear(); } foreach (var c in cols) c.Clear(); flags = null; old.Clear(); grown = moved = emptied = given = writes = slowWay = slowIn = sampled = 0; recN = recTicks = 0; }
        internal static Space Pawns => pawns;
        internal static bool Jumpable(int[] links, int row) { foreach (int k in links) if ((flags[row] >> cols[k].part & 1) == 0) return false; return true; }
        public static string Report()
        {
            if (!Use) return ""; long used = 0, room = 0; int rows = 0; long right = 0, wrong = 0; var bad = new Dictionary<string, int>();
            foreach (var s in spaces) if (s.owners != null) { int to = s.byPawn ? pawns.count : s.count; for (int i = 1; i <= to && i < s.owners.Length; i++) { var o = s.owners[i]; if (o == null) continue; rows++; foreach (var c in FactsOf(s, o.GetType())) { used += c.size; if (c.both) { if (Equals(c.Boxed(i), c.f.GetValue(o))) right++; else { wrong++; string n = c.f.DeclaringType.Name + "." + c.f.Name; bad.TryGetValue(n, out int q); bad[n] = q + 1; } } } } room += s.facts.Sum(i => (long)cols[i].size) * s.room; }
            used += regs.Sum(g => (long)g.count * 8); int off = 0, on = 0; for (int i = 1; i <= pawns.count && i < pawns.owners.Length; i++) if (pawns.owners[i] is Pawn) foreach (int k in pawns.parts) { if ((flags[i] >> cols[k].part & 1) != 0) on++; else if (cols[k].Boxed(i) != null) off++; }
            var sb = new StringBuilder("      THE TREE WITH SHORT WAYS" + (Problem == "" ? "" : "; PROBLEM: " + Problem) + "\n");
            sb.AppendLine($"        {cols.Length} facts: {cols.Count(c => !c.none && !c.both)} in the tree only{(Wipe ? $" ({emptied:N0} own fields emptied)" : "")}, {cols.Count(c => c.both && !c.none)} also written in the object for generic methods that couldn't be changed{(right + wrong > 0 ? $" (compared at the end: right {right:N0}, out of date {wrong:N0}{(wrong > 0 ? ": " + string.Join(", ", bad.OrderByDescending(x => x.Value).Take(8).Select(x => x.Key + " " + x.Value)) : "")})" : "")}, {cols.Count(c => c.none)} in the object only");
            sb.AppendLine($"        {rows:N0} rows of objects; values {used / 1024.0:N0} KB, room kept for them {room / 1048576.0:N0} MB; columns made larger {grown} times; links from a pawn that can be jumped over {on:N0}, that can't (another part stands there) {off:N0}; {jumps:N0} jumps and {pasted:N0} copied small methods in the changed code");
            if (sampled > 0) sb.AppendLine($"        counted in one tick of 97: {sampled:N0} reads the short way, {slowWay:N0} the long way ({slowIn:N0} of them in the tree), {writes:N0} writes");
            return sb.ToString();
        }
    }
}
