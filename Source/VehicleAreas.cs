// Vehicle Framework: which area a tile belongs to, and which tiles have to be looked at again.
//
// For each set of kinds that can go the same places Vehicle Framework keeps one list with a reference to the area for every tile of the map (8 bytes a tile; twice with raiders on), and a set of all tiles that have to be looked at again. When a kind is used for the first time that set holds every tile of the map: about 60 bytes for each.
//
// Here
//  1. areas: one entry for every 12 x 12 tiles (an area never goes beyond such a square). Nothing there, or one area on all of it: the entry says so itself. Only where a square is divided there is a small table: one byte for each tile, which says which of the areas in this square it is.
//  2. "all tiles have to be looked at" is said in one word instead of tile by tile.
//  3. a tile that nothing can drive over and that belongs to no area is passed over when areas are made: there is nothing to make.
// All answers are the ones Vehicle Framework gives.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Verse;

namespace GoneToPlaid
{
    public static unsafe class VehicleAreas
    {
        public const string Id = "wevegone.toplaid.vehicleareas"; public static string Problem = "", Problem2 = ""; public static bool put, put2; public static int From = 1024;
        public static long lists, passed, looked, fills; public static void Zero() { lists = passed = looked = fills = 0; }
        public static string Report()
        {
            if (!put && !put2) return Problem + Problem2 == "" ? "" : "areas of vehicles left as they are: " + Problem + " " + Problem2; long squares = 0, parted = 0, whole = 0; int n = 0; lock (known) { known.RemoveAll(k => !k.TryGetTarget(out _)); foreach (var k in known) if (k.TryGetTarget(out var a)) { n++; whole += a.w * (long)a.h * 8; squares += a.sq.Length; foreach (var e in a.sq) if (e is Square) parted++; } }
            return n == 0 ? "" : $"areas of vehicles: {n} lists, {(squares * 8 + parted * 420) / 1048576.0:0.0} MB instead of {whole / 1048576.0:0} MB ({parted:N0} of {squares:N0} squares divided); {looked:N0} tiles looked at again, {passed:N0} passed over";
        }

        // ---------------- one entry for a square
        internal const int S = 12, T = S * S;
        internal sealed class Square { public object[] who; public ushort[] many; public readonly byte[] of = new byte[T]; public int n; }
        internal sealed class Areas
        {
            public readonly object[] sq; public readonly int w, h, sw; readonly object[] locks = new object[64];
            public Areas(int w, int h) { this.w = w; this.h = h; sw = (w + S - 1) / S; sq = new object[sw * ((h + S - 1) / S)]; for (int i = 0; i < locks.Length; i++) locks[i] = new object(); }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public object At(int i)
            {
                uint z = (uint)i / (uint)w, x = (uint)i - z * (uint)w, qx = x / S, qz = z / S; var e = Volatile.Read(ref sq[qz * (uint)sw + qx]); if (e == null || e.GetType() != typeof(Square)) return e; var q = Unsafe.As<Square>(e); int k = Volatile.Read(ref q.of[(z - qz * S) * S + x - qx * S]); return Volatile.Read(ref q.who)[k];
            }
            int Tiles(int qx, int qz) => Math.Min(S, w - qx * S) * Math.Min(S, h - qz * S);
            public void Put(int i, object v)
            {
                int z = i / w, x = i - z * w, qx = x / S, qz = z / S, s = qz * sw + qx, t = (z - qz * S) * S + x - qx * S;
                lock (locks[s & 63])
                {
                    var e = sq[s]; var q = e as Square; int all = Tiles(qx, qz); bool made = false; if (q == null) { if (ReferenceEquals(e, v)) return; q = new Square { who = new object[4], many = new ushort[4], n = 1 }; q.who[0] = e; q.many[0] = (ushort)all; made = true; }
                    int was = q.of[t]; if (ReferenceEquals(q.who[was], v)) return; int k = -1; for (int j = 0; j < q.n; j++) if (ReferenceEquals(q.who[j], v)) { k = j; break; }
                    if (k < 0)
                    {
                        // (a place in the table is never given to another area while somebody may read it: when it is full and some aren't used any more, a new table is made)
                        if (q.n == q.who.Length) { int used = 0; for (int j = 0; j < q.n; j++) if (q.many[j] > 0) used++; if (used <= q.n / 2 || q.n >= 200) { q = Again(q, used); made = true; was = q.of[t]; } else { Array.Resize(ref q.many, Math.Min(256, q.n * 2)); var more = new object[q.many.Length]; Array.Copy(q.who, more, q.n); Volatile.Write(ref q.who, more); } }
                        k = q.n; Volatile.Write(ref q.who[k], v); q.n++;
                    }
                    q.many[was]--; q.many[k]++; Volatile.Write(ref q.of[t], (byte)k); if (q.many[k] == all) Volatile.Write(ref sq[s], v); else if (made) Volatile.Write(ref sq[s], q);
                }
            }
            static Square Again(Square q, int used)
            {
                int size = 4; while (size < used + 1) size *= 2; var r = new Square { who = new object[size], many = new ushort[size] }; Span<byte> to = stackalloc byte[256]; to.Clear(); for (int j = 0; j < q.n; j++) if (q.many[j] > 0) { to[j] = (byte)r.n; r.who[r.n] = q.who[j]; r.many[r.n++] = q.many[j]; }
                for (int j = 0; j < T; j++) r.of[j] = to[q.of[j]]; return r;
            }
        }
        static readonly List<System.WeakReference<Areas>> known = new List<System.WeakReference<Areas>>();
        // Vehicle Framework's field is a list of areas. It gets one of length 3 whose first place holds the squares; everybody who reads it asks here
        const int Mark = 3;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static Areas In(object[] a) => a.Length == Mark ? Unsafe.As<Areas>(a[0]) : null;
        public static object[] Make<R>(int count, object grid) where R : class
        {
            var m = mapOf(grid); if (VehicleRoom.Off || count < From || m == null || m.Size.x * m.Size.z != count) return new R[count]; var r = (object[])(object)new R[Mark]; var s = new Areas(m.Size.x, m.Size.z); Unsafe.As<byte, object>(ref MemoryMarshal.GetArrayDataReference((Array)r)) = s; lock (known) known.Add(new System.WeakReference<Areas>(s)); lists++; return r;
        }
        public static object Get(object[] a, int i) => a.Length != Mark ? a[i] : Unsafe.As<Areas>(a[0]).At(i);
        public static int Length(object[] a) { var s = In(a); return s == null ? a.Length : s.w * s.h; }
        public static void Put(object[] a, int i, object v) { var s = In(a); if (s != null) s.Put(i, v); else { Unsafe.Add(ref Unsafe.As<byte, object>(ref MemoryMarshal.GetArrayDataReference((Array)a)), (uint)i < (uint)a.Length ? i : throw new IndexOutOfRangeException()) = v; } }
        // for everybody who isn't known here: a list as it was, as it is now
        public static object[] Whole<R>(object[] a) where R : class { var s = a == null ? null : In(a); if (s == null) return a; var r = new R[s.w * s.h]; for (int i = 0; i < r.Length; i++) r[i] = Unsafe.As<R>(s.At(i)); return r; }
        // all areas there are, each once
        public static IEnumerable<R> All<R>(object grid) where R : class
        {
            var a = Unsafe.As<object, object[]>(ref gridOf(grid)); var l = new List<R>(); if (a == null) return l; var s = In(a); var had = new HashSet<object>(ReferenceEqualityComparer.Instance); if (s == null) { foreach (var r in a) if (r != null && had.Add(r)) l.Add(Unsafe.As<R>(r)); return l; }
            foreach (var e in s.sq) if (e is Square q) { for (int j = 0; j < q.n; j++) if (q.many[j] > 0 && q.who[j] != null && had.Add(q.who[j])) l.Add(Unsafe.As<R>(q.who[j])); } else if (e != null && had.Add(e)) l.Add(Unsafe.As<R>(e)); return l;
        }

        static AccessTools.FieldRef<object, Map> mapOf; static AccessTools.FieldRef<object, object> gridOf, createdFor, pathing, regionsOf, normalOf, breachOf, sourceOf; static AccessTools.FieldRef<object, object> dirtyOf;
        static FieldInfo listField; static MethodInfo direct; static Type area;
        static Type Ty(string n) => Named.Type(n) ?? throw new Exception(n + " not found"); static MethodInfo M(Type t, string n, params Type[] a) => (a.Length == 0 ? AccessTools.DeclaredMethod(t, n) : AccessTools.DeclaredMethod(t, n, a)) ?? throw new Exception(t.Name + "." + n + " not found"); static HarmonyMethod H(string n, int p = Priority.Normal) => new HarmonyMethod(typeof(VehicleAreas), n) { priority = p };
        static AccessTools.FieldRef<object, F> Ref<F>(Type t, string n) { if (AccessTools.Field(t, n) == null) throw new Exception(t.Name + "." + n + " not found"); return AccessTools.FieldRefAccess<F>(t, n); }

        public static void Install()
        {
            if (Named.Type("Vehicles.PathFinderManager") == null) return;
            if (!put)
            {
                var h = new Harmony(Id); Problem = "";
                try
                {
                    var g = Ty("Vehicles.VehicleRegionGrid"); area = Ty("Vehicles.VehicleRegion"); listField = AccessTools.DeclaredField(g, "regionGrid") ?? throw new Exception("regionGrid not found"); if (listField.FieldType != area.MakeArrayType()) throw new Exception("its list of areas is something else"); if ((int)(AccessTools.Field(area, "ChunkSize")?.GetRawConstantValue() ?? S) != S) throw new Exception("its areas have another size");
                    direct = AccessTools.PropertyGetter(g, "DirectGrid") ?? throw new Exception("DirectGrid not found"); mapOf = Ref<Map>(g, "map"); gridOf = Ref<object>(g, "regionGrid");
                    // (first those that others call: a small function would otherwise be built into its caller as it was)
                    h.Patch(M(g, "GetRegionAt", typeof(int)), transpiler: H(nameof(ReadIt))); h.Patch(M(g, "SetRegionAt", typeof(int), area), transpiler: H(nameof(ReadIt))); h.Patch(M(g, "Init"), transpiler: H(nameof(MakeIt))); foreach (var n in new[] { "get_AnyInvalidRegions", "UpdateClean", "ClearFromGrid" }) h.Patch(M(g, n), transpiler: H(nameof(ReadIt)));
                    h.Patch(M(Ty("Vehicles.ChunkSearch"), "PassCheck"), transpiler: H(nameof(ReadDirect))); h.Patch(M(Ty("Vehicles.VehicleRegionCostCalculator"), "PreciseRegionLinkDistancesNeighborsGetter"), transpiler: H(nameof(ReadDirect))); h.Patch(M(Ty("Vehicles.VehicleRegionCostCalculatorWrapper"), "GetPathCostFromDestToRegion"), transpiler: H(nameof(ReadDirect)));
                    // As above, So below II reads the list itself for its ramps
                    var ramps = Named.Type("AASBVehicleRamps.RegionPortalPatch"); if (ramps != null) { h.Patch(M(ramps, "Begin"), transpiler: H(nameof(TakeDirect))); h.Patch(M(ramps, "RegionAtMouth"), transpiler: H(nameof(ReadGiven))); }
                    h.Patch(direct, transpiler: H(nameof(WholeForOthers))); put = true;
                }
                catch (Exception e) { Problem = (e.InnerException ?? e).Message; try { h.UnpatchAll(Id); } catch { } Log.Warning("[Gone to Plaid] Vehicle Framework: its list of areas looks different than expected and is left as it is: " + Problem); }
            }
            if (!put2)
            {
                var h = new Harmony(Id + "2"); Problem2 = "";
                try
                {
                    var d = Ty("Vehicles.VehicleRegionDirtyer"); var mg = Ty("Vehicles.VehicleRegionGridManager"); var g = Ty("Vehicles.VehicleRegionGrid"); var f = AccessTools.DeclaredField(d, "dirtyCells") ?? throw new Exception("dirtyCells not found"); if (!typeof(ConcurrentDictionary<IntVec3, byte>).IsAssignableFrom(f.FieldType)) throw new Exception("its set of tiles is something else"); area = Ty("Vehicles.VehicleRegion");
                    mapOf = Ref<Map>(g, "map"); gridOf = Ref<object>(g, "regionGrid"); dirtyOf = Ref<object>(d, "dirtyCells"); regionsOf = Ref<object>(d, "regionGridManager"); normalOf = Ref<object>(mg, "normal"); breachOf = Ref<object>(mg, "breach"); sourceOf = Ref<object>(g, "<Source>k__BackingField"); createdFor = Ref<object>(d, "createdFor"); pathing = Ref<object>(d, "pathing");
                    foreach (var m in AccessTools.GetDeclaredMethods(d)) if (m.Name != "ConsumeDirtyCells" && PatchProcessor.GetOriginalInstructions(m).Any(c => c.opcode == OpCodes.Ldfld && Equals(c.operand, f))) h.Patch(m, transpiler: H(m.Name == "SetAllDirty" ? nameof(AllAtOnce) : nameof(Bits))); h.Patch(M(d, "NotifyWalkabilityChanged"), transpiler: H(nameof(NotYet))); h.Patch(M(d, "ConsumeDirtyCells"), prefix: H(nameof(Take), Priority.First)); h.Patch(AccessTools.GetDeclaredConstructors(d, false).Single(), postfix: H(nameof(Known))); put2 = true;
                }
                catch (Exception e) { Problem2 = (e.InnerException ?? e).Message; try { h.UnpatchAll(Id + "2"); } catch { } Log.Warning("[Gone to Plaid] Vehicle Framework: its set of tiles to look at again looks different than expected and is left as it is: " + Problem2); }
            }
        }

        static MethodInfo Me(string n) => AccessTools.Method(typeof(VehicleAreas), n) ?? throw new Exception(n); static MethodInfo For(string n, Type t) => Me(n).MakeGenericMethod(t);
        static bool Code(CodeInstruction c, OpCode o) => c.opcode == o; static CodeInstruction To(CodeInstruction c, OpCode o, object v) { c.opcode = o; c.operand = v; return c; }
        static IEnumerable<CodeInstruction> MakeIt(IEnumerable<CodeInstruction> code)
        {
            int n = 0; foreach (var c in code) { if (Code(c, OpCodes.Newarr) && Equals(c.operand, area)) { yield return new CodeInstruction(OpCodes.Ldarg_0) { labels = c.labels }; yield return new CodeInstruction(OpCodes.Call, For(nameof(Make), area)); n++; continue; } yield return c; } if (n != 1) throw new Exception("the list is made in another way");
        }
        static readonly Dictionary<string, (int read, int length, int write)> expected = new Dictionary<string, (int, int, int)> { { "get_AnyInvalidRegions", (1, 1, 0) }, { "UpdateClean", (1, 1, 0) }, { "ClearFromGrid", (0, 0, 1) }, { "GetRegionAt", (1, 0, 0) }, { "SetRegionAt", (1, 0, 1) }, { "PassCheck", (1, 0, 0) }, { "PreciseRegionLinkDistancesNeighborsGetter", (2, 0, 0) }, { "GetPathCostFromDestToRegion", (1, 0, 0) }, { "RegionAtMouth", (2, 0, 0) } };
        static List<CodeInstruction> Reads(IEnumerable<CodeInstruction> code, MethodBase of)
        {
            var l = code.ToList(); int read = 0, length = 0, write = 0;
            for (int i = 0; i < l.Count; i++) if (Code(l[i], OpCodes.Ldelema) && Equals(l[i].operand, area))
                {
                    // ref list[i], new, list[i], compare and exchange  ->  list, i, new, put
                    if (i + 7 >= l.Count || !Code(l[i + 3], OpCodes.Ldfld) || !Code(l[i + 5], OpCodes.Ldelem_Ref) || !(l[i + 6].operand is MethodInfo m && m.Name == "CompareExchange") || !Code(l[i + 7], OpCodes.Pop)) throw new Exception("the list is written in another way"); l.RemoveRange(i + 2, 6); l.RemoveAt(i); l.Insert(i + 1, new CodeInstruction(OpCodes.Call, Me(nameof(Put)))); write++;
                }
                else if (Code(l[i], OpCodes.Ldelem_Ref)) { To(l[i], OpCodes.Call, Me(nameof(Get))); read++; } else if (Code(l[i], OpCodes.Ldlen)) { To(l[i], OpCodes.Call, Me(nameof(Length))); length++; }
            if (!expected.TryGetValue(of.Name, out var e) || e != (read, length, write)) throw new Exception($"{of.Name} uses the list in another way ({read}, {length}, {write})"); return l;
        }
        static IEnumerable<CodeInstruction> ReadIt(IEnumerable<CodeInstruction> code, MethodBase __originalMethod) => Reads(code, __originalMethod);
        static IEnumerable<CodeInstruction> ReadGiven(IEnumerable<CodeInstruction> code, MethodBase __originalMethod) => Reads(code, __originalMethod);
        static IEnumerable<CodeInstruction> ReadDirect(IEnumerable<CodeInstruction> code, MethodBase __originalMethod) => TakeDirect(Reads(code, __originalMethod));
        static IEnumerable<CodeInstruction> TakeDirect(IEnumerable<CodeInstruction> code) { var l = code.ToList(); int n = 0; foreach (var c in l) if (c.Calls(direct)) { To(c, OpCodes.Ldfld, listField); n++; } if (n != 1) throw new Exception("the list is asked for in another way"); return l; }
        static IEnumerable<CodeInstruction> WholeForOthers(IEnumerable<CodeInstruction> code) { var l = code.ToList(); int at = l.FindLastIndex(c => c.opcode == OpCodes.Ret); if (at < 0) throw new Exception("DirectGrid looks different"); l.Insert(at, new CodeInstruction(OpCodes.Call, For(nameof(Whole), area)) { labels = l[at].labels.ToList() }); l[at + 1].labels.Clear(); return l; }

        // ---------------- tiles to look at again
        // (single tiles stay in Vehicle Framework's own set: which of them comes first can matter to what it makes of them. Only "all of them" needn't be written down one by one)
        internal sealed class Dirty
        {
            public readonly int w, h; public volatile bool all, taking; public Dirty(int w, int h) { this.w = w; this.h = h; }
            public IEnumerable<IntVec3> Take(Passer pass)
            {
                int n = w * h; taking = true; try { for (int from = 0; from < n; from += 64) { ulong left = n - from >= 64 ? ~0UL : (1UL << (n - from)) - 1; if (pass != null) left = pass.Left(from, left); looked += BitOperations.PopCount(left); while (left != 0) { int i = from + BitOperations.TrailingZeroCount(left); left &= left - 1; yield return new IntVec3(i % w, 0, i / w); } } all = false; } finally { taking = false; }
            }
        }
        static readonly ConditionalWeakTable<object, Dirty> sets = new ConditionalWeakTable<object, Dirty>(); [ThreadStatic] static object lastSet; [ThreadStatic] static Dirty lastDirty;
        static Dirty Set(object s) { if (ReferenceEquals(s, lastSet)) return lastDirty; sets.TryGetValue(s, out var d); lastSet = s; lastDirty = d; return d; }
        static void Known(object __instance) { var s = dirtyOf(__instance); var m = dirtyMap(__instance); if (VehicleRoom.Off || s == null || m == null) return; sets.AddOrUpdate(s, new Dirty(m.Size.x, m.Size.z)); lastSet = null; }
        static AccessTools.FieldRef<object, Map> _dirtyMap; static Map dirtyMap(object d) => (_dirtyMap ??= Ref<Map>(d.GetType(), "map"))(d);
        public static bool Add(object s, IntVec3 c) { var d = Set(s); return (d == null || !d.all || d.taking) && ((ConcurrentDictionary<IntVec3, byte>)s).TryAdd(c, 0); }
        public static int Count(object s) { var d = Set(s); return d != null && d.all ? d.w * d.h : ((ConcurrentDictionary<IntVec3, byte>)s).Count; }
        public static void Clear(object s) { var d = Set(s); if (d != null) d.all = false; ((ConcurrentDictionary<IntVec3, byte>)s).Clear(); }
        public static void Fill(object s) { var d = Set(s); ((ConcurrentDictionary<IntVec3, byte>)s).Clear(); if (d != null) { d.all = true; fills++; } }
        public static IEnumerator<IntVec3> Tiles(Map m, object dirtyer) => Set(dirtyOf(dirtyer)) != null ? Enumerable.Empty<IntVec3>().GetEnumerator() : m.GetEnumerator();
        // (ConcurrentSet is Vehicle Framework's own: a dictionary without values)
        static bool Swap(CodeInstruction c)
        {
            if (!(c.operand is MethodInfo m) || c.opcode != OpCodes.Callvirt && c.opcode != OpCodes.Call || m.DeclaringType?.IsGenericType != true) return false; var g = m.DeclaringType.GetGenericTypeDefinition(); bool set = g.Name == "ConcurrentSet`1", dic = g == typeof(ConcurrentDictionary<,>); if (!set && !dic || m.DeclaringType.GetGenericArguments()[0] != typeof(IntVec3)) return false;
            string to = m.Name == "Add" && set ? nameof(Add) : m.Name == "get_Count" ? nameof(Count) : m.Name == "Clear" ? nameof(Clear) : throw new Exception("its set of tiles is used in another way: " + m.Name); To(c, OpCodes.Call, Me(to)); return true;
        }
        static IEnumerable<CodeInstruction> Bits(IEnumerable<CodeInstruction> code) { var l = code.ToList(); int n = 0; foreach (var c in l) if (Swap(c)) n++; if (n == 0) throw new Exception("its set of tiles is used in another way"); return l; }
        static IEnumerable<CodeInstruction> AllAtOnce(IEnumerable<CodeInstruction> code)
        {
            var l = code.ToList(); int clear = 0, each = 0, all = 0; for (int i = 0; i < l.Count; i++) { var c = l[i]; if (Swap(c)) { if (Equals(c.operand, Me(nameof(Clear)))) { c.operand = Me(nameof(Fill)); clear++; } } else if (c.operand is MethodInfo m && m.DeclaringType == typeof(Map) && m.Name == "GetEnumerator") { l.Insert(i, new CodeInstruction(OpCodes.Ldarg_0) { labels = c.labels.ToList() }); c.labels.Clear(); To(c, OpCodes.Call, Me(nameof(Tiles))); i++; each++; } else if (c.operand is MethodInfo q && q.Name == "get_AllRegionsNoRebuildInvalidAllowed") { To(c, OpCodes.Call, For(nameof(All), area)); all++; } }
            if (clear != 1 || each != 1 || all != 1) throw new Exception("all tiles are marked in another way"); return l;
        }
        // before its areas have been made everything is marked anyway when they are: single tiles needn't be
        public static bool None(object dirtyer) { var m = regionsOf(dirtyer); if (m == null || Set(dirtyOf(dirtyer)) == null) return false; var a = normalOf(m); var b = breachOf(m); return a != null && gridOf(a) == null && (b == null || gridOf(b) == null); }
        static IEnumerable<CodeInstruction> NotYet(IEnumerable<CodeInstruction> code, ILGenerator il) { var l = code.ToList(); var go = il.DefineLabel(); l[0].labels.Add(go); l.InsertRange(0, new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Call, Me(nameof(None))), new CodeInstruction(OpCodes.Brfalse, go), new CodeInstruction(OpCodes.Ret) }); return l; }
        static bool Take(object __instance, ref IEnumerable<IntVec3> __result) { var d = Set(dirtyOf(__instance)); if (d == null || !d.all) return true; __result = d.Take(Passer.For(__instance)); return false; }

        // Which tiles have nothing to be made: they belong to no area, and nothing can drive there (for raiders: nor is there anything of the player's to break through). Vehicle Framework asks the same, tile by tile, and then does nothing
        internal sealed class Passer
        {
            object[] a, b; NativeArray<int> costs; Building[] built; Map map; bool raiders; static int free = -1;
            static bool Free()
            {
                if (free >= 0) return free == 1; bool ok = true; foreach (var (t, n) in new[] { ("RegionSourceNormal", ""), ("RegionSourceBreach", ""), ("VehiclePathGrid", "Walkable"), ("VehiclePathGrid", "WalkableFast"), ("VehicleRegionGridManager", "RegenerateAt"), ("VehicleRegionMaker", "TryGenerateRegionFrom") }) { var y = Named.Type("Vehicles." + t); if (y == null) { ok = false; continue; } foreach (var m in AccessTools.GetDeclaredMethods(y)) if ((n == "" || m.Name == n) && Harmony.GetPatchInfo(m) != null) ok = false; } free = ok ? 1 : 0; return ok;
            }
            public static void Again() => free = -1;
            public static Passer For(object dirtyer)
            {
                var m = regionsOf(dirtyer); if (m == null || !Free()) return null; var n = normalOf(m); var r = breachOf(m); if (n == null || sourceOf(n)?.GetType().Name != "RegionSourceNormal" || r != null && sourceOf(r)?.GetType().Name != "RegionSourceBreach") return null; var p = new Passer { map = dirtyMap(dirtyer), raiders = r != null }; p.a = Unsafe.As<object, object[]>(ref gridOf(n)); p.b = r == null ? null : Unsafe.As<object, object[]>(ref gridOf(r)); if (p.a == null || r != null && p.b == null || p.map?.edificeGrid == null && p.raiders) return null;
                return VehicleRoom.CostsOf(pathing(dirtyer), createdFor(dirtyer), out p.costs) && p.costs.Length == p.map.Size.x * p.map.Size.z ? p : null;
            }
            public ulong Left(int from, ulong bits)
            {
                var c = (int*)costs.GetUnsafeReadOnlyPtr(); ulong left = bits; int n = 0; for (ulong q = bits; q != 0; q &= q - 1) { int k = BitOperations.TrailingZeroCount(q), i = from + k; if (c[i] < 10000 || Get(a, i) != null) continue; if (raiders) { if (Get(b, i) != null) continue; var e = map.edificeGrid[i]; if (e != null && e.Faction != null) continue; } left &= ~(1UL << k); n++; } passed += n; return left;
            }
        }
    }
}
