using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // Every method of the game that reads or writes a fact of a pawn (its own fields, those of all its parts, and the ones
    // it shares with every thing, like its position). In each such method a check is put beside each read and a note beside
    // each write: the table (one column per field) hears of every write, and at every read its value is compared with the
    // pawn's own, which is always the one the method gets. Correct ones are counted, wrong ones recorded with their data.
    // Used by one benchmark command only, never in normal games.
    public static class PawnWatch
    {
        public const string Id = "wevegone.toplaid.pawnwatch";
        internal abstract class Col
        {
            public byte[] state = new byte[256];
            public abstract void Grow(int n); public abstract (long raw, long best, int known, int distinct) Stats(int rows); public abstract long Bytes(int rows); public abstract bool Shared { get; }
            public abstract void PutBack(FieldInfo f, List<(object o, int row)> owners, ref long n);
        }
        internal sealed class Col<T> : Col
        {
            // "tree": the different values once each (vals), and per row the number of its value (code); no more than 4096
            // different ones, else a plain column (v). Numbers are never given to another value, so other threads can read.
            public T[] v; ushort[] code; T[] vals = new T[16]; int count; Dictionary<Key, ushort> find; readonly object gate = new object();
            struct Key : IEquatable<Key> { public T t; public bool Equals(Key o) => Same(t, o.t); public override int GetHashCode() => t == null ? 0 : typeof(T).IsValueType || typeof(T) == typeof(string) ? t.GetHashCode() : RuntimeHelpers.GetHashCode(t); }
            static readonly bool canShare = !typeof(T).IsValueType || typeof(T).IsPrimitive && typeof(T) != typeof(float) && typeof(T) != typeof(double) || typeof(T).IsEnum || typeof(T) == typeof(IntVec3) || typeof(T) == typeof(Rot4) || typeof(T) == typeof(bool?) || typeof(T) == typeof(int?);
            public Col() { if (canShare) { code = new ushort[256]; find = new Dictionary<Key, ushort>(); } else v = new T[256]; }
            public override bool Shared => code != null;
            public override void Grow(int n)
            {
                lock (gate)
                {
                    if (n <= state.Length) return; int c = Math.Max(n, state.Length * 2);
                    if (code != null) { var x = code; Array.Resize(ref x, c); code = x; } else { var x = v; Array.Resize(ref x, c); v = x; }
                    var s = new byte[c]; state.CopyTo(s, 0); System.Threading.Thread.MemoryBarrier(); state = s;
                }
            }
            public T Get(int row) { var c = code; return c != null ? vals[c[row]] : v[row]; }
            public void Set(int row, T x)
            {
                lock (gate)
                {
                    if (code == null) { v[row] = x; return; }
                    var k = new Key { t = x };
                    if (!find.TryGetValue(k, out ushort n))
                    {
                        if (count == 4096) { var plain = new T[code.Length]; for (int i = 0; i < plain.Length; i++) plain[i] = vals[code[i]]; plain[row] = x; v = plain; System.Threading.Thread.MemoryBarrier(); code = null; find = null; return; }
                        if (count == vals.Length) { var y = vals; Array.Resize(ref y, count * 2); vals = y; }
                        n = (ushort)count; vals[n] = x; count++; System.Threading.Thread.MemoryBarrier(); find[k] = n;
                    }
                    code[row] = n;
                }
            }
            public override long Bytes(int rows) { int n = 0; for (int i = 0; i < Math.Min(rows, state.Length); i++) if (state[i] != 0) n++; int z = Unsafe.SizeOf<T>(); return code != null ? (count == 0 ? 0 : (long)n * (count <= 256 ? 1 : 2) + (long)count * z) : (long)n * z; }
            public override void PutBack(FieldInfo f, List<(object o, int row)> owners, ref long n)
            { foreach (var (o, row) in owners) if (row < state.Length && state[row] != 0 && f.DeclaringType.IsInstanceOfType(o)) { f.SetValue(o, Get(row)); n++; } }
            public override (long, long, int, int) Stats(int rows)
            {
                var seen = new Dictionary<T, int>(); int known = 0, nulls = 0, size = Unsafe.SizeOf<T>();
                for (int i = 0; i < Math.Min(rows, state.Length); i++) if (state[i] != 0) { known++; var x = Get(i); if (x == null) nulls++; else { seen.TryGetValue(x, out int c); seen[x] = c + 1; } }
                if (known == 0) return (0, 0, 0, 0);
                int distinct = seen.Count + (nulls > 0 ? 1 : 0), top = Math.Max(nulls, seen.Count == 0 ? 0 : seen.Values.Max());
                long raw = (long)known * size, coded = (long)distinct * size + (long)known * (distinct <= 256 ? 1 : 2), others = size + (long)(known - top) * (size + 2);
                return (raw, Math.Min(raw, Math.Min(coded, others)), known, distinct);
            }
        }
        internal sealed class Fact { public FieldInfo f; public Type root; public byte whose; public bool contents, both, unheard; public long good, bad; public Col col; }
        internal struct Site { public int fact, method; public byte kind; }   // kind 0 read, 1 write, 2 by address
        internal static readonly List<Fact> facts = new List<Fact>(); static readonly Dictionary<FieldInfo, int> factOf = new Dictionary<FieldInfo, int>();
        static readonly Dictionary<MethodBase, (int fact, bool write)> doors = new Dictionary<MethodBase, (int, bool)>();
        internal static readonly List<MethodBase> methods = new List<MethodBase>(); static readonly Dictionary<MethodBase, int> methodOf = new Dictionary<MethodBase, int>();
        static readonly List<(int size, bool saving, List<(int fact, int kind)> uses)> uses = new List<(int, bool, List<(int, int)>)>(); static int alone;
        internal static Site[] sites = new Site[1 << 16]; static int siteCount; static long[] good = new long[1 << 16], bad = new long[1 << 16];
        static readonly List<string> failed = new List<string>(), untestable = new List<string>(); static int patched; static double scanS, patchS;
        static readonly ConcurrentDictionary<object, int> rowOf = new ConcurrentDictionary<object, int>(new ByRef()); static readonly ConcurrentDictionary<Type, Type> rootOf = new ConcurrentDictionary<Type, Type>(); static readonly ConcurrentDictionary<Type, int[]> rowsOf = new ConcurrentDictionary<Type, int[]>();
        public static bool Installed, On;
        // The tree as the only place: whoever asks gets the tree's value, and a write goes to the tree alone; the pawn's own
        // field keeps its old value. Only facts that code without checks also touches (generic methods, our own fixes'
        // direct links, the shells with copies of the game's code) are still written in both places ("both").
        public static bool TreeOnly; static long outdated, putBack; static int main; static long learned, writes, offThread, reads; public static string Problem = ""; static int recorded;
        sealed class ByRef : IEqualityComparer<object> { public new bool Equals(object a, object b) => ReferenceEquals(a, b); public int GetHashCode(object o) => RuntimeHelpers.GetHashCode(o); }

        // ---------------- finding them ----------------
        static readonly BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        static void FindFacts()
        {
            var own = new HashSet<Type> { typeof(Pawn) }; var name = new Regex("Pawn_|Tracker|Drawer|Handler|Pather");
            void AddType(Type t) { for (; t != null && t != typeof(object); t = t.BaseType) own.Add(t); }
            foreach (var f in typeof(Pawn).GetFields(All)) if (f.FieldType.IsClass && f.FieldType.Assembly == typeof(Pawn).Assembly && !typeof(Pawn).IsAssignableFrom(f.FieldType) && !typeof(Def).IsAssignableFrom(f.FieldType) && name.IsMatch(f.FieldType.Name)) AddType(f.FieldType);
            foreach (var t in new[] { typeof(HediffSet), typeof(SummaryHealthHandler), typeof(PawnCapacitiesHandler), typeof(Need), typeof(SkillRecord), typeof(StunHandler), typeof(StaggerHandler), typeof(ImmunityHandler), typeof(TraitSet), typeof(Verse.AI.MentalStateHandler) }) AddType(t);
            // what hangs on the parts: every kind of need, injury, attack, job, thought, gene ... with all their subclasses
            foreach (var t in new[] { typeof(Need), typeof(Hediff), typeof(Verb), typeof(Verse.AI.Job), typeof(Verse.AI.JobDriver), typeof(Thought), typeof(Trait), typeof(Gene), typeof(Ability), typeof(Stance), typeof(Verse.AI.MentalState), typeof(DirectPawnRelation), typeof(ThingComp), typeof(HediffComp) }) { AddType(t); foreach (var x in t.AllSubclasses()) if (x.Assembly == typeof(Pawn).Assembly && !x.ContainsGenericParameters) AddType(x); }
            foreach (var n in new[] { "Verse.AI.MentalBreaker", "Verse.AI.MentalFitGenerator", "RimWorld.MentalFitGenerator", "Verse.AI.InspirationHandler", "RimWorld.InspirationHandler", "Verse.AI.PriorityWork", "Verse.PriorityWork", "Verse.AI.PawnDuty", "RimWorld.OutfitForcedHandler", "Verse.PawnTweener", "Verse.JitterHandler", "Verse.PawnLeaner", "Verse.PawnRenderer", "RimWorld.ResistanceInteractionData", "RimWorld.ImmunityRecord", "Verse.ImmunityRecord", "Verse.AI.JobQueue" }) { var t = typeof(Pawn).Assembly.GetType(n); if (t != null) AddType(t); }
            void Take(Type t, byte whose) { foreach (var f in t.GetFields(All)) if (!f.FieldType.IsPointer && !f.FieldType.IsByRefLike && !t.ContainsGenericParameters) { factOf[f] = facts.Count; facts.Add(new Fact { f = f, root = Root(t), whose = whose, contents = Holds(f.FieldType), col = (Col)Activator.CreateInstance(typeof(Col<>).MakeGenericType(f.FieldType)) }); } }
            foreach (var t in own.OrderBy(x => x.FullName)) if (t != typeof(Thing) && t != typeof(ThingWithComps) && t != typeof(Entity)) Take(t, (byte)(typeof(ThingComp).IsAssignableFrom(t) ? 2 : 0));
            Take(typeof(Thing), 1); Take(typeof(ThingWithComps), 1);
        }
        static bool Holds(Type t) => t != typeof(string) && !typeof(Thing).IsAssignableFrom(t) && typeof(System.Collections.IEnumerable).IsAssignableFrom(t);
        // facts every thing has, or every thing's components: only a pawn's count here
        static bool NotAPawns(Fact f, object owner) => f.whose == 1 ? !(owner is Pawn) : f.whose == 2 && !(owner is ThingComp c && c.parent is Pawn);

        // ---------------- what's inside the lists ----------------
        // A list can change without the fact (which list it is) changing. The runtime's lists carry a number that goes up
        // with every change; is that number, with the count, enough to notice every change of the contents?
        struct Stamp { public int version, count, hash; }
        static readonly Dictionary<object, Stamp> stamps = new Dictionary<object, Stamp>(new ByRef()); static readonly Dictionary<Type, FieldInfo> versionOf = new Dictionary<Type, FieldInfo>();
        static long insideSame, insideNoticed, insideMissed, insideNoNumber, insideTurn; static readonly Dictionary<string, long> missedBy = new Dictionary<string, long>(), noNumberBy = new Dictionary<string, long>();
        static int HashOf(object o) => o == null ? 0 : o is string || o.GetType().IsValueType ? o.GetHashCode() : RuntimeHelpers.GetHashCode(o);
        static void Inside(object o, Fact f, object owner, int site)
        {
            if (o == null || (++insideTurn & 7) != 0) return;
            var t = o.GetType(); if (!versionOf.TryGetValue(t, out var vf)) { for (var x = t; x != null && vf == null; x = x.BaseType) vf = x.GetField("_version", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); versionOf[t] = vf; }
            var s = new Stamp { version = vf == null ? 0 : (int)vf.GetValue(o), hash = 17 };
            if (o is System.Collections.IDictionary d) foreach (System.Collections.DictionaryEntry e in d) { s.hash = s.hash * 31 + HashOf(e.Key); s.hash = s.hash * 31 + HashOf(e.Value); if (++s.count > 2000) return; }
            else foreach (var e in (System.Collections.IEnumerable)o) { s.hash = s.hash * 31 + HashOf(e); if (++s.count > 2000) return; }
            if (stamps.TryGetValue(o, out var was))
            {
                string n = f.f.DeclaringType.Name + "." + f.f.Name; long c;
                if (was.hash == s.hash && was.count == s.count) insideSame++;
                else if (vf == null && was.count == s.count) { insideNoNumber++; noNumberBy.TryGetValue(n, out c); noNumberBy[n] = c + 1; }
                else if (was.version != s.version || was.count != s.count) insideNoticed++;
                else { insideMissed++; missedBy.TryGetValue(n, out c); missedBy[n] = c + 1; if (c < 20) PawnTableLog.Line($"UNNOTICED change inside {n} ({t.Name}, {s.count} entries, number {s.version}), found by {Name(methods[sites[site].method])}"); }
            }
            stamps[o] = s;
        }

        // ---------------- writes that no check can see ----------------
        // Who holds a thing is written by ThingOwner<T>, a generic class whose methods can't take checks; it tells its owner
        // right after, and there the table is told.
        static readonly AccessTools.FieldRef<Thing, ThingOwner> holder = AccessTools.FieldRefAccess<Thing, ThingOwner>("holdingOwner"); static int holderFact = -1; static long toldHolder;
        static void Held(Thing __0)
        {
            if (PawnFast.Use) { if (PawnFast.On && holderFact >= 0 && __0 is Pawn fp) PawnFast.Held(fp, holderFact, holder(__0)); return; }
            if (PawnTree.Built) { if (PawnTree.On && holderFact >= 0 && __0 is Pawn hp) PawnTree.Held(hp, holderFact, holder(__0)); return; }
            if (!On || holderFact < 0 || !(__0 is Pawn)) return;
            if (System.Environment.CurrentManagedThreadId != main) return;
            var c = (Col<ThingOwner>)facts[holderFact].col; int row = RowOf(__0); if (row >= c.state.Length) c.Grow(row + 1);
            c.Set(row, holder((Thing)__0)); c.state[row] = 1; toldHolder++;
        }
        static Type Root(Type t) => rootOf.GetOrAdd(t, x => { while (x.BaseType != null && x.BaseType != typeof(object)) x = x.BaseType; return x; });

        static readonly OpCode[] one = new OpCode[256], two = new OpCode[256];
        static PawnWatch() { foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Static | BindingFlags.Public)) if (f.GetValue(null) is OpCode o) { ushort v = (ushort)o.Value; if (v < 256) one[v] = o; else if ((v >> 8) == 0xFE) two[v & 255] = o; } }
        // the instructions of a method that name a field or a method
        internal static OpCode OpAt(byte[] il, int i) => il[i] == 0xFE && i + 1 < il.Length ? two[il[i + 1]] : one[il[i]];
        internal static IEnumerable<(OpCode op, int token)> Tokens(byte[] il)
        {
            for (int i = 0; i < il.Length;)
            {
                var op = il[i] == 0xFE && i + 1 < il.Length ? two[il[i + 1]] : one[il[i]]; i += op.Size == 0 ? 1 : op.Size;
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineBrTarget: case OperandType.ShortInlineI: case OperandType.ShortInlineVar: i++; break;
                    case OperandType.InlineVar: i += 2; break;
                    case OperandType.InlineI8: case OperandType.InlineR: i += 8; break;
                    case OperandType.InlineSwitch: i += 4 + 4 * BitConverter.ToInt32(il, i); break;
                    case OperandType.InlineField: case OperandType.InlineMethod: yield return (op, BitConverter.ToInt32(il, i)); i += 4; break;
                    default: i += 4; break;
                }
            }
        }
        static Type Outer(Type t) { while (t.DeclaringType != null) t = t.DeclaringType; return t; }
        internal static IEnumerable<MethodBase> MethodsOf(Assembly a)
        {
            Type[] ts; try { ts = a.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types.Where(t => t != null).ToArray(); }
            foreach (var t in ts)
            {
                if (t.Namespace == "GoneToPlaid.Benchmark" && (Outer(t) == typeof(PawnWatch) || Outer(t) == typeof(PawnTableLog) || Outer(t) == typeof(PawnStore) || Outer(t) == typeof(PawnTree) || Outer(t) == typeof(PawnProbe) || Outer(t) == typeof(PawnAccess) || Outer(t) == typeof(PawnFast) || Outer(t) == typeof(PawnFastAccess)) || t.IsInterface) continue;
                // not the shells that are filled with a copy of the game's own code (reverse patches): changing one empties it
                foreach (var m in t.GetMethods(All | BindingFlags.Static)) if (!m.IsDefined(typeof(HarmonyReversePatch), false)) yield return m;
                foreach (var m in t.GetConstructors(All)) yield return m;
            }
        }
        static void FindMethods()
        {
            var assemblies = new[] { typeof(Pawn).Assembly, typeof(PawnWatch).Assembly }; var bodies = new List<(MethodBase m, byte[] il)>();
            foreach (var a in assemblies) foreach (var m in MethodsOf(a)) { byte[] il = null; try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { } if (il != null && il.Length > 1) bodies.Add((m, il)); }
            var cache = new Dictionary<(Module, int), int>();     // token -> fact + 1 (fields), or -(door + 1)
            MemberInfo Resolve(MethodBase m, int tok) { try { return m.Module.ResolveMember(tok); } catch { return null; } }
            int FactAt(MethodBase m, int tok) { if (cache.TryGetValue((m.Module, tok), out int r)) return r; r = Resolve(m, tok) is FieldInfo f && factOf.TryGetValue(f, out int k) ? k + 1 : 0; return cache[(m.Module, tok)] = r; }
            // the small doors: methods that only hand out or set one fact (the compiler copies them into their callers)
            foreach (var (m, il) in bodies)
            {
                if (il.Length > 8 || m.IsStatic || m is ConstructorInfo || m.IsVirtual && !m.IsFinal || m.ContainsGenericParameters) continue;
                var t = Tokens(il).ToList(); if (t.Count != 1) continue; int k = FactAt(m, t[0].token); if (k == 0) continue;
                if (il.Length == 7 && t[0].op == OpCodes.Ldfld && m.GetParameters().Length == 0) doors[m] = (k - 1, false);
                else if (il.Length == 8 && t[0].op == OpCodes.Stfld && m.GetParameters().Length == 1) doors[m] = (k - 1, true);
            }
            var isDoor = new Dictionary<(Module, int), int>();
            foreach (var (m, il) in bodies)
            {
                var its = new List<(int fact, int kind)>();
                foreach (var (op, tok) in Tokens(il))
                {
                    if (op == OpCodes.Ldfld || op == OpCodes.Stfld || op == OpCodes.Ldflda) { int k = FactAt(m, tok); if (k != 0) its.Add((k - 1, op == OpCodes.Ldfld ? 0 : op == OpCodes.Stfld ? 1 : 2)); }
                    else if (op == OpCodes.Call || op == OpCodes.Callvirt) { if (!isDoor.TryGetValue((m.Module, tok), out int d)) isDoor[(m.Module, tok)] = d = Resolve(m, tok) is MethodBase x && doors.TryGetValue(x, out var dd) ? (dd.write ? -1 : 1) * (dd.fact + 1) : 0; if (d > 0 || d < 0 && !PawnTree.Built) its.Add((Math.Abs(d) - 1, d > 0 ? 0 : 1)); }
                }
                if (its.Count == 0) continue;
                if ((m.ContainsGenericParameters || m.DeclaringType.ContainsGenericParameters) && !OpenOk(m)) { untestable.Add(Name(m)); Both(m); continue; }
                methodOf[m] = methods.Count; methods.Add(m); uses.Add((il.Length, m.Name.IndexOf("Expose", StringComparison.Ordinal) >= 0, its));
            }
        }
        // Generic methods ("the first injury of kind T"): the Harmony of game version 1.7 can change such a method once for
        // every T there is, others can't. Tried first with a change that changes nothing; where that isn't possible the
        // facts the method touches are kept in both places.
        static int openOk; static string openNo = "";
        static bool OpenOk(MethodBase m)
        {
            if (!PawnTree.Built || !PawnTree.Full) return false;
            openTried ??= TryOpen(); if (openTried != "") { openNo = openTried; return false; }
            try { new Harmony(Id + ".open").Patch(m, transpiler: new HarmonyMethod(typeof(PawnWatch), nameof(AsIs)) { priority = Priority.Last }); openOk++; return true; }
            catch (Exception e) { if (openNo == "") openNo = Name(m) + ": " + (e.InnerException ?? e).Message.Split('\n')[0]; return false; }
        }
        // Does it really work here? Tried on two small methods of our own that were already in use for several T: after the
        // change every T has to give the changed answer.
        static string openTried;
        public sealed class OpenBox { public int one = 1, two = 2; }
        public static class OpenTry { [MethodImpl(MethodImplOptions.NoInlining)] public static int Ask<T>(OpenBox b) => typeof(T) == typeof(string) ? b.one * 10 : b.one * 10 + (default(T) == null ? 0 : 1); }
        public static class OpenTry<T> { [MethodImpl(MethodImplOptions.NoInlining)] public static int Ask(OpenBox b) => typeof(T) == typeof(string) ? b.one * 10 : b.one * 10 + (default(T) == null ? 0 : 1); }
        static int OpenSum(OpenBox b) => OpenTry.Ask<string>(b) + 100 * OpenTry.Ask<object>(b) + 10000 * OpenTry.Ask<int>(b) + 7 * (OpenTry<string>.Ask(b) + 100 * OpenTry<Hediff>.Ask(b) + 10000 * OpenTry<float>.Ask(b));
        static IEnumerable<CodeInstruction> OpenSwap(IEnumerable<CodeInstruction> code, ILGenerator gen) { var l = gen.DeclareLocal(typeof(int)); foreach (var c in code) { if (c.operand is FieldInfo f && f.Name == "one") c.operand = typeof(OpenBox).GetField("two"); yield return c; if (c.opcode == OpCodes.Ldfld) { yield return new CodeInstruction(OpCodes.Stloc, l); yield return new CodeInstruction(OpCodes.Ldloc, l); } } }
        static string TryOpen()
        {
            // (should the game crash here, the note stays, and the next time this is left out)
            string note = System.IO.Path.Combine(Bench.Folder, "SharedMethodsTrial.txt"); try { if (System.IO.File.Exists(note)) return "left out, the game ended during the trial last time"; System.IO.File.WriteAllText(note, "trying to change shared (generic) methods"); } catch { }
            string r = TryOpenNow(); try { System.IO.File.Delete(note); } catch { }
            return r;
        }
        static string TryOpenNow()
        {
            try
            {
                var b = new OpenBox(); int was = 0; for (int i = 0; i < 3000; i++) was = OpenSum(b); if (was != 111010 + 7 * 111010) return "the trial itself is wrong: " + was;
                var h = new Harmony(Id + ".trial"); var t = new HarmonyMethod(typeof(PawnWatch), nameof(OpenSwap)); h.Patch(typeof(OpenTry).GetMethod("Ask"), transpiler: t); h.Patch(typeof(OpenTry<>).GetMethod("Ask"), transpiler: t);
                int now = 0; for (int i = 0; i < 3000; i++) { now = OpenSum(b); if (now != 212020 + 7 * 212020) break; } string r = now == 212020 + 7 * 212020 ? "" : $"changed, but the answer is {now}"; if (r == "") PawnTableLog.Line("shared (generic) methods can be changed here: tried on two of our own, all answers changed"); return r;
            }
            catch (Exception e) { return "the trial: " + (e.InnerException ?? e).Message.Split('\n')[0]; }
        }
        // facts this method touches are kept in both places
        static void Both(MethodBase m)
        {
            byte[] il = null; try { il = m?.GetMethodBody()?.GetILAsByteArray(); } catch { } if (il == null) return;
            var ta = m.DeclaringType != null && m.DeclaringType.IsGenericType ? m.DeclaringType.GetGenericArguments() : null; var ma = m.IsGenericMethod ? m.GetGenericArguments() : null;
            foreach (var (op, tok) in Tokens(il)) { MemberInfo x = null; try { x = m.Module.ResolveMember(tok, ta, ma); } catch { } if (x is FieldInfo f && factOf.TryGetValue(f, out int k)) { facts[k].both = true; if (op != OpCodes.Ldfld && f.Name != "holdingOwner") facts[k].unheard = true; PawnTree.Keep(k); } else if (x is MethodBase d && doors.TryGetValue(d, out var dd)) { facts[dd.fact].both = true; PawnTree.Keep(dd.fact); } }
        }
        // our own fixes read some facts through direct links, which can't be led to the tree
        static readonly string[] links = { "Pawn_RelationsTracker.pawnsWithDirectRelationsWithMe", "Pawn_RelationsTracker.pawn", "Pawn_RelationsTracker.directRelations", "Pawn_RelationsTracker.canCacheFamilyByBlood", "VerbTracker.verbs", "StunHandler.stunTicksLeft", "StunHandler.empEffecter", "StunHandler.stunFromEMP", "StunHandler.disableRotation", "StunHandler.adaptationTicksLeft", "StaggerHandler.staggerTicksLeft", "StaggerHandler.staggerEffectTicksLeft", "StaggerHandler.effecter", "Verb.maintainedEffecters", "TraitSet.pawn", "Pawn_GuestTracker.pawn", "Pawn_IdeoTracker.pawn", "Need.pawn", "SummaryHealthHandler.pawn", "Pawn_JobTracker.pawn", "Pawn_HealthTracker.pawn", "Thing.holdingOwner" };
        static void FindBoth()
        {
            foreach (var f in facts) if (links.Contains(f.f.DeclaringType.Name + "." + f.f.Name)) { f.both = true; if (f.f.Name != "holdingOwner") f.unheard = true; }
            foreach (var t in AccessTools.GetTypesFromAssembly(typeof(PawnWatch).Assembly)) foreach (var m in t.GetMethods(All | BindingFlags.Static)) if (m.IsDefined(typeof(HarmonyReversePatch), false))
            {
                var h = HarmonyMethod.Merge(HarmonyMethodExtensions.GetFromType(t)); MethodBase o = null; try { o = h?.declaringType == null || h.methodName == null ? null : h.methodType == MethodType.Getter ? AccessTools.PropertyGetter(h.declaringType, h.methodName) : h.argumentTypes != null ? AccessTools.Method(h.declaringType, h.methodName, h.argumentTypes) : AccessTools.Method(h.declaringType, h.methodName); } catch { }
                if (o != null) Both(o); else PawnTableLog.Line("the game's method behind " + t.FullName + " wasn't found");
            }
        }
        internal static string Name(MethodBase m) => (m.DeclaringType?.FullName ?? "") + "." + m.Name;

        // ---------------- putting the checks in ----------------
        public static void Install(Action<string> say = null)
        {
            if (Installed) return;
            PawnTableLog.Quiet = true;
            Installed = true; main = System.Environment.CurrentManagedThreadId; var sw = Stopwatch.StartNew();
            FindFacts(); FindMethods(); FindBoth();
            if (PawnTree.Built)
            {
                var addressed = new HashSet<int>();
                foreach (var m in methods) if (m.Name.IndexOf("Expose", StringComparison.Ordinal) < 0 && m.Name != "ToString" && m.Name != "GetUniqueLoadID" && m.Name != "GetSkillDescription") foreach (var (op, tok) in Tokens(m.GetMethodBody().GetILAsByteArray())) if (op == OpCodes.Ldflda) { try { if (m.Module.ResolveMember(tok) is FieldInfo f && factOf.TryGetValue(f, out int k)) addressed.Add(k); } catch { } }
                if (PawnFast.Use)
                {
                    PawnFast.Plan(facts, addressed, uses); fast = PawnFast.Select(methods, uses, new[] { typeof(Pawn).Assembly, typeof(PawnWatch).Assembly }.SelectMany(MethodsOf)); var change = new HashSet<MethodBase>(fast); alone = methods.Count(m => !change.Contains(m));
                    foreach (var m in fast) if (!methodOf.ContainsKey(m)) { methodOf[m] = methods.Count; methods.Add(m); int size = 0; try { size = m.GetMethodBody().GetILAsByteArray().Length; } catch { } uses.Add((size, false, new List<(int, int)>())); }
                }
                else PawnTree.Plan(facts, addressed, uses);
            } scanS = sw.Elapsed.TotalSeconds; PawnTableLog.Line($"{facts.Count} facts, {methods.Count} methods found in {scanS:0.0} s ({untestable.Count} more can't be patched{(PawnTree.Full ? $"; generic ones that can: {openOk}{(openNo == "" ? "" : ", the first that can't: " + openNo)}" : "")})"); sw.Restart();
            var h = new Harmony(Id); var tr = new HarmonyMethod(typeof(PawnWatch), nameof(PutIn)) { priority = Priority.Last };
            var set = fast == null ? null : new HashSet<MethodBase>(fast);
            for (int i = 0; i < methods.Count; i++)
            {
                if (set != null && !set.Contains(methods[i])) continue;
                if (set == null && PawnTree.Built && !PawnTree.Changes(uses[i].uses)) { alone++; continue; }       // nothing to change: not touched, so it can still be copied into its callers
                if (i % 100 == 0) say?.Invoke($"putting checks in, {i:N0} of {methods.Count:N0} methods");
                PawnTableLog.Step("putting checks into " + Name(methods[i]));
                try { h.Patch(methods[i], transpiler: tr); patched++; } catch (Exception e) { Both(methods[i]); failed.Add(Name(methods[i])); PawnTableLog.Line("could not put checks into " + Name(methods[i]) + ": " + (e.InnerException ?? e).Message.Split('\n')[0]); }
            }
            if (PawnFast.Use && PawnFast.DropKept()) { PawnTableLog.Line("all methods changed once more"); Again(say, false); }
            holderFact = factOf.TryGetValue(AccessTools.Field(typeof(Thing), "holdingOwner"), out int hf) ? hf : -1;
            foreach (var n in new[] { "NotifyAdded", "NotifyRemoved" }) foreach (var t in new[] { typeof(ThingOwner) }.Concat(typeof(ThingOwner).AllSubclasses().Where(x => !x.ContainsGenericParameters)))
            { var m = AccessTools.DeclaredMethod(t, n); if (m != null && !m.IsAbstract) try { h.Patch(m, prefix: new HarmonyMethod(typeof(PawnWatch), nameof(Held)) { priority = Priority.First }); } catch (Exception e) { PawnTableLog.Line("holder: " + e.Message); } }
            PawnTableLog.Quiet = false;
            // methods our fixes changed earlier may hold copies of small game methods from before the checks: made anew
            int again = 0; foreach (var m in Harmony.GetAllPatchedMethods().ToList()) if (!methodOf.ContainsKey(m) && !(Harmony.GetPatchInfo(m)?.Owners.Contains(Id) ?? true)) { try { h.Patch(m, transpiler: new HarmonyMethod(typeof(PawnWatch), nameof(AsIs)) { priority = Priority.Last }); again++; } catch (Exception e) { PawnTableLog.Line("not made anew: " + Name(m) + ": " + e.Message.Split('\n')[0]); } }
            PawnTableLog.Line($"{facts.Count(f => f.both)} facts are kept in both places when the tree stands alone; {again} changed methods made anew; {alone:N0} methods left as they are");
            patchS = sw.Elapsed.TotalSeconds; PawnTableLog.Line($"checks in {patched} methods, {siteCount} places, {patchS:0.0} s; failed {failed.Count}");
        }
        static List<MethodBase> fast;
        // the same changes once more, now with a note at every read (to be done again for the clock)
        public static void AgainCounting(Action<string> say) => Again(say, true);
        public static void Again(Action<string> say, bool counting)
        {
            if (fast == null || PawnFast.Counting) return; PawnFast.Counting = counting; PawnFast.jumps = PawnFast.pasted = 0; PawnTableLog.Quiet = true; var sw = Stopwatch.StartNew(); var h = new Harmony(Id); int n = 0, bad = 0;
            foreach (var m in fast) { if (n++ % 200 == 0) say?.Invoke($"putting counters in, {n:N0} of {fast.Count:N0} methods"); try { new PatchProcessor(h, m).Patch(); } catch (Exception e) { bad++; PawnTableLog.Line("no counter in " + Name(m) + ": " + (e.InnerException ?? e).Message.Split('\n')[0]); } }
            PawnTableLog.Quiet = false; PawnTableLog.Line($"counters at {PawnFast.sites.Count:N0} places of {n - bad:N0} methods, {sw.Elapsed.TotalSeconds:0.0} s");
        }
        static IEnumerable<CodeInstruction> AsIs(IEnumerable<CodeInstruction> code) => code;
        static int NewSite(int fact, int method, int kind)
        {
            if (siteCount == sites.Length) { int n = sites.Length * 2; Array.Resize(ref sites, n); Array.Resize(ref good, n); Array.Resize(ref bad, n); }
            sites[siteCount] = new Site { fact = fact, method = method, kind = (byte)kind }; return siteCount++;
        }
        static MethodInfo Gen(string n, Type t) => typeof(PawnWatch).GetMethod(n, BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(t);
        static IEnumerable<CodeInstruction> PutIn(IEnumerable<CodeInstruction> code, ILGenerator gen, MethodBase original)
        {
            if (PawnFast.Use) return PawnFast.Change(code, gen, original, methodOf.TryGetValue(original, out int fm) ? fm : -1);
            var r = new List<CodeInstruction>(); if (!methodOf.TryGetValue(original, out int m)) m = -1; var temp = new Dictionary<Type, LocalBuilder>(); LocalBuilder rowLocal = null;
            foreach (var c in code)
            {
                int k = -1, kind = 0;
                if (c.operand is FieldInfo f && factOf.TryGetValue(f, out int fk)) { if (c.opcode == OpCodes.Ldfld) k = fk; else if (c.opcode == OpCodes.Stfld) { k = fk; kind = 1; } else if (c.opcode == OpCodes.Ldflda) { k = fk; kind = 2; } }
                else if ((c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt) && c.operand is MethodBase x && doors.TryGetValue(x, out var d)) { if (d.write && PawnTree.Built) { r.Add(c); continue; } k = d.fact; kind = d.write ? 1 : 0; }      // a small door for writing has its own check inside
                if (k < 0 || m < 0) { r.Add(c); continue; }
                int site = NewSite(k, m, kind); var type = facts[k].f.FieldType; int at = r.Count;
                if (PawnTree.Built && PawnTree.Leave(k, kind))
                {
                    r.Add(c); continue;
                }
                if (PawnTree.Built) PawnTree.Emit(r, k, facts[k].f, kind, site, gen, temp, ref rowLocal, original.Name.IndexOf("Expose", StringComparison.Ordinal) >= 0, c); else
                if (kind == 0) { r.Add(new CodeInstruction(OpCodes.Dup)); r.Add(c); r.Add(new CodeInstruction(OpCodes.Ldc_I4, site)); r.Add(new CodeInstruction(OpCodes.Call, Gen(nameof(Read), type))); }
                else if (kind == 1 && c.opcode != OpCodes.Stfld)
                {
                    // a small door for writing: it has its own check inside
                    r.Add(c); continue;
                }
                else if (kind == 1)
                {
                    // [owner, new value] -> [owner, what its own field is to hold]
                    if (!temp.TryGetValue(type, out var lb)) temp[type] = lb = gen.DeclareLocal(type);
                    r.Add(new CodeInstruction(OpCodes.Stloc, lb)); r.Add(new CodeInstruction(OpCodes.Dup)); r.Add(new CodeInstruction(OpCodes.Dup)); r.Add(new CodeInstruction(OpCodes.Ldfld, c.operand)); r.Add(new CodeInstruction(OpCodes.Ldloc, lb)); r.Add(new CodeInstruction(OpCodes.Ldc_I4, site)); r.Add(new CodeInstruction(OpCodes.Call, Gen(nameof(Pick), type))); r.Add(c);
                }
                else
                {
                    // its address is handed out: the field gets the true value first
                    r.Add(new CodeInstruction(OpCodes.Dup)); r.Add(new CodeInstruction(OpCodes.Dup)); r.Add(new CodeInstruction(OpCodes.Dup)); r.Add(new CodeInstruction(OpCodes.Ldfld, c.operand)); r.Add(new CodeInstruction(OpCodes.Ldc_I4, site)); r.Add(new CodeInstruction(OpCodes.Call, Gen(nameof(TakeOut), type))); r.Add(new CodeInstruction(OpCodes.Stfld, c.operand)); r.Add(c);
                }
                if (r.Count > at && !ReferenceEquals(r[at], c))
                {
                    r[at].labels.AddRange(c.labels); c.labels.Clear();
                    var starts = c.blocks.Where(b => b.blockType != ExceptionBlockType.EndExceptionBlock).ToList();
                    foreach (var b in starts) { r[at].blocks.Add(b); c.blocks.Remove(b); }
                    if (c.blocks.Count > 0 && !ReferenceEquals(r[r.Count - 1], c)) { r[r.Count - 1].blocks.AddRange(c.blocks); c.blocks.Clear(); }
                }
            }
            return r;
        }

        // ---------------- while the game runs ----------------
        static int RowOf(object o)
        {
            return rowOf.TryGetValue(o, out int r) ? r : NewRow(o);
        }
        static int NewRow(object o)
        {
            var n = rowsOf.GetOrAdd(Root(o.GetType()), _ => new int[1]);
            return rowOf.GetOrAdd(o, _ => System.Threading.Interlocked.Increment(ref n[0]) - 1);
        }
        static T Read<T>(object owner, T value, int site) { if (!On) return value; if (TreeOnly) return FromTree(owner, value, site); Compare(owner, value, site, false); return value; }
        static T TakeOut<T>(object owner, T value, int site)
        {
            if (!On || owner == null) return value;
            if (!TreeOnly) { Compare(owner, value, site, true); return value; }
            try { var x = FromTree(owner, value, site); Unknown(owner, site); return x; } catch (Exception e) { Fail(e); return value; }
        }
        static T Pick<T>(object owner, T old, T value, int site)
        {
            if (!On || owner == null) return value;
            if (!TreeOnly) { Write(owner, value, site); return value; }
            try
            {
                var fact = facts[sites[site].fact]; if (NotAPawns(fact, owner)) return value;
                int row = RowOf(owner); var c = Unsafe.As<Col<T>>(fact.col); if (row >= c.state.Length) c.Grow(row + 1);
                c.Set(row, value); c.state[row] = 1; if (System.Environment.CurrentManagedThreadId == main) { writes++; good[site]++; }
                return fact.both ? value : old;
            }
            catch (Exception e) { Fail(e); return value; }
        }
        static T FromTree<T>(object owner, T own, int site)
        {
            try
            {
                var fact = facts[sites[site].fact]; if (NotAPawns(fact, owner)) return own;
                int row = RowOf(owner); var c = Unsafe.As<Col<T>>(fact.col); bool here = System.Environment.CurrentManagedThreadId == main;
                if (row >= c.state.Length) { if (!here) return own; c.Grow(row + 1); }
                if (c.state[row] == 0) { if (here) { learned++; c.Set(row, own); c.state[row] = 1; } return own; }
                var x = c.Get(row); if (here) { reads++; good[site]++; if (!Same(x, own)) { outdated++; fact.good++; } }
                return x;
            }
            catch (Exception e) { Fail(e); return own; }
        }
        internal static int Sites => siteCount; internal static int CodeSize(int method) => uses[method].size; internal static int MethodAt(int site) => sites[site].method;
        internal static bool Same<T>(T a, T b) => typeof(T).IsValueType ? EqualityComparer<T>.Default.Equals(a, b) : ReferenceEquals(a, b);
        static void Compare<T>(object owner, T value, int site, bool address)
        {
            if (System.Environment.CurrentManagedThreadId != main) { offThread++; if (address) Unknown(owner, site); return; }
            try
            {
                var fact = facts[sites[site].fact]; if (NotAPawns(fact, owner)) return;
                int row = RowOf(owner); var c = Unsafe.As<Col<T>>(fact.col); if (row >= c.state.Length) c.Grow(row + 1);
                reads++;
                if (c.state[row] == 0) { learned++; c.Set(row, value); c.state[row] = 1; }
                else if (Same(c.Get(row), value)) { good[site]++; fact.good++; }
                else { bad[site]++; fact.bad++; var had = c.Get(row); c.Set(row, value); Wrong(owner, fact, site, had, value); }
                if (fact.contents) Inside(value, fact, owner, site);
                if (address) c.state[row] = 0;      // whoever has the address may write there: learn it again at the next read
            }
            catch (Exception e) { Fail(e); }
        }
        static void Write<T>(object owner, T value, int site)
        {
            if (!On || owner == null) return;
            if (System.Environment.CurrentManagedThreadId != main) { Unknown(owner, site); return; }
            try
            {
                var fact = facts[sites[site].fact]; if (NotAPawns(fact, owner)) return;
                int row = RowOf(owner); var c = Unsafe.As<Col<T>>(fact.col); if (row >= c.state.Length) c.Grow(row + 1);
                c.Set(row, value); c.state[row] = 1; writes++; good[site]++;
            }
            catch (Exception e) { Fail(e); }
        }
        static void Unknown(object owner, int site) { var f = facts[sites[site].fact]; if (NotAPawns(f, owner)) return; int row = RowOf(owner); var s = f.col.state; if (row < s.Length) s[row] = 0; }
        static void Fail(Exception e) { if (Problem != "") return; Problem = e.GetType().Name + ": " + e.Message; if (TreeOnly) { try { PutBack(); } catch (Exception x) { PawnTableLog.Line("putting the values back: " + x); } } On = false; PawnTableLog.Line("THE CHECKS FAILED and are off, the game goes on: " + e); }

        static string Show(object v) { try { return v == null ? "nothing" : v is float f ? f.ToString("R") : v is Thing t ? t.GetType().Name + " number " + t.thingIDNumber : v is Def d ? d.defName : v.GetType().IsPrimitive || v is Enum || v is IntVec3 || v is Rot4 || v is string ? v.ToString() : v.GetType().Name + " #" + RuntimeHelpers.GetHashCode(v); } catch { return "?"; } }
        static void Wrong(object owner, Fact f, int site, object had, object value)
        {
            if (++recorded > 20000) return;
            string who = owner is Pawn p ? "pawn number " + p.thingIDNumber : owner.GetType().Name + " #" + RuntimeHelpers.GetHashCode(owner);
            PawnTableLog.Line($"WRONG: {f.f.DeclaringType.Name}.{f.f.Name} of {who}: table {Show(had)}, pawn {Show(value)}; read by {Name(methods[sites[site].method])}" + (recorded <= 100 ? "\n" + new StackTrace(3, false) : ""));
        }

        public static void Begin() { if (!Installed) return; PawnTableLog.Open("checks on"); main = System.Environment.CurrentManagedThreadId; On = Problem == ""; }
        public static void End()
        {
            if (On && TreeOnly) { var sw = Stopwatch.StartNew(); PutBack(); PawnTableLog.Line($"{putBack:N0} values put back into the pawns in {sw.Elapsed.TotalSeconds:0.0} s"); }
            On = false;
        }
        // the tree's values back into the pawns' own fields, so the game can go on without the tree
        static void PutBack()
        {
            putBack = 0; var by = new Dictionary<Type, List<(object, int)>>();
            foreach (var kv in rowOf) { var t = Root(kv.Key.GetType()); if (!by.TryGetValue(t, out var l)) by[t] = l = new List<(object, int)>(); l.Add((kv.Key, kv.Value)); }
            foreach (var f in facts) if (!f.both && by.TryGetValue(f.root, out var l)) f.col.PutBack(f.f, l, ref putBack);
        }
        // the table's rows belong to the game that ran
        public static void Forget() { On = false; rowOf.Clear(); rowsOf.Clear(); stamps.Clear(); reads = outdated = learned = writes = offThread = 0; foreach (var f in facts) Array.Clear(f.col.state, 0, f.col.state.Length); }

        public static string Report()
        {
            if (!Installed) return "";
            var ran = new long[methods.Count]; var wrong = new long[methods.Count]; long g = 0, b = 0; int siteRan = 0;
            for (int i = 0; i < siteCount; i++) { var s = sites[i]; ran[s.method] += good[i] + bad[i]; wrong[s.method] += bad[i]; if (s.kind != 1) g += good[i]; b += bad[i]; if (good[i] + bad[i] > 0) siteRan++; }
            long raw = 0, best = 0; int seen = 0; string Tops(Dictionary<string, long> d) => string.Join(", ", d.OrderByDescending(x => x.Value).Take(15).Select(x => x.Key + " " + x.Value.ToString("N0")));
            foreach (var f in facts) { rowsOf.TryGetValue(f.root, out var n); try { var s = f.col.Stats(n == null ? 0 : n[0]); raw += s.raw; best += s.best; if (s.known > 0) seen++; } catch { } }
            var sb = new StringBuilder();
            sb.AppendLine("      EVERY METHOD THAT TOUCHES A PAWN'S FACTS, its parts' and what hangs on them " + (TreeOnly ? "(the tree is the only place)" : "(the pawn's own value is always the one used)") + (Problem == "" ? "" : "; PROBLEM: " + Problem));
            sb.AppendLine($"        {facts.Count} facts; checks in {patched:N0} of {methods.Count + untestable.Count:N0} methods ({failed.Count} failed, {untestable.Count} generic ones can't be), at {siteCount:N0} places; put in within {patchS:0} s");
            sb.AppendLine($"        so far {ran.Count(x => x > 0):N0} methods have run with a pawn, {siteRan:N0} places, {seen} facts seen; not run yet: {ran.Count(x => x == 0):N0} methods (listed in PawnMethods.txt)");
            long tree = 0; int sharedCols = 0, used = 0; foreach (var f in facts) { rowsOf.TryGetValue(f.root, out var n); long z = f.col.Bytes(n == null ? 0 : n[0]); if (z > 0) { used++; tree += z; if (f.col.Shared) sharedCols++; } }
            sb.AppendLine($"        the tree itself: {tree / 1024.0:N0} KB for {used} facts of {rowOf.Count:N0} objects ({sharedCols} facts keep each different value once, {used - sharedCols} are plain columns)");
            if (TreeOnly) sb.AppendLine($"        THE TREE ALONE: {reads:N0} answers came from the tree, {outdated:N0} of them where the pawn's own field was out of date (so only the tree knew); {writes:N0} writes went to the tree; {facts.Count(f => f.both)} facts also kept in the pawn");
            else sb.AppendLine($"        reads compared: CORRECT {g:N0}, INCORRECT {b:N0} (in {wrong.Count(x => x > 0)} methods); first looks that filled the table {learned:N0}; writes followed {writes:N0}; on other threads, not compared {offThread:N0}");
            if (!TreeOnly) foreach (var f in facts.Where(x => x.bad > 0).OrderByDescending(x => x.bad).Take(20)) sb.AppendLine($"          wrong most often: {f.f.DeclaringType.Name}.{f.f.Name}: {f.bad:N0} of {f.good + f.bad:N0}");
            sb.AppendLine($"        inside lists (one look in 8): unchanged {insideSame:N0}; changed and noticed by the list's own number or count {insideNoticed:N0}; CHANGED UNNOTICED {insideMissed:N0}" + (insideMissed > 0 ? " (" + Tops(missedBy) + ")" : "") + $"; changed in lists without such a number {insideNoNumber:N0}" + (insideNoNumber > 0 ? " (" + Tops(noNumberBy) + ")" : "") + $"; told who holds a pawn {toldHolder:N0} times");
            sb.AppendLine($"        memory of all facts seen, all pawns: one value each {raw / 1024.0:N0} KB, collapsed (best way for each fact) {best / 1024.0:N0} KB");
            try
            {
                Directory.CreateDirectory(Bench.Folder);
                File.WriteAllLines(Path.Combine(Bench.Folder, "PawnMethods.txt"), Enumerable.Range(0, methods.Count).OrderByDescending(i => wrong[i]).ThenByDescending(i => ran[i]).Select(i => $"{(ran[i] == 0 ? "not run" : wrong[i] > 0 ? "WRONG" : "correct")}\t{ran[i] - wrong[i]}\t{wrong[i]}\t{Name(methods[i])}").Concat(failed.Select(x => "check failed to go in\t\t\t" + x)).Concat(untestable.Select(x => "generic, can't be checked\t\t\t" + x)));
            }
            catch (Exception e) { sb.AppendLine("        PawnMethods.txt: " + e.Message); }
            return sb.ToString();
        }
    }
}
