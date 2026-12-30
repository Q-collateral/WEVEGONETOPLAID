// Vehicle Framework: what it keeps for each kind of vehicle, for every tile of the map, before there is a vehicle.
//
//   for each kind                                 1000 x 1000        the same with 16 levels (As above, So below II, 1000 x 16,034)
//   its costs, tile by tile                            4 MB                64 MB
//   a copy of them for the search                      4 MB                64 MB
//   two sums over all tiles to the left and below      8 MB               128 MB
//   the same two, turned by 45 degrees (w + h)^2      32 MB             2,320 MB
//
// With 50 kinds that is 2.4 GB on an ordinary map of that size. With 16 levels it would be about 125 GB: Vehicle Framework ran out of memory, its part of the map was missing, and every step of making the map that asked for it failed.
//
// Here
//  1. nothing is kept for a kind until one of its vehicles looks for a way (all others share one map of zeros, which is what they had);
//  2. the four sums are left out on large maps. They only answer what the ground under a vehicle costs. A vehicle stands on a few tiles: those are added up directly, the answer is the same number. The sums were worked out anew for the whole map each time anything on it had changed;
//  3. the notes of a search (30 bytes for each tile) take up room only where the search goes;
//  4. what a map had is given back when the map is gone (the costs never were).
// Vehicle Framework decides everything as before.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
using Verse;

namespace GoneToPlaid
{
    public static unsafe partial class VehicleRoom
    {
        public const string Id = "wevegone.toplaid.vehicles"; static bool put; public static bool Off; public static string Problem = "";
        public static long From = 300 * 300;                                                    // tiles from which the sums are left out
        public static long kinds, made, spared, own, straight, zeroed, freed; static readonly HashSet<string> which = new HashSet<string>();
        public static void Zero() { kinds = made = spared = own = straight = zeroed = freed = 0; joined = kept = quick = quickTiles = 0; quickMs = 0; VehicleAreas.Zero(); which.Clear(); }
        public static string Report() => !put ? Problem == "" ? "" : "vehicles left as they are: " + Problem : $"vehicles: {kinds:N0} kinds known, {made:N0} looked for a way{(which.Count > 0 ? " (" + string.Join(", ", which) + ")" : "")}, {spared / 1048576.0 / 1024:0.0} GB not kept, {own:N0} maps of costs, {zeroed:N0} notes of searches{CostReport()}";

        static FieldInfo finders, pathing, costs, defOf; static ConstructorInfo impl; static MethodInfo gridOf, indexOf;
        static AccessTools.FieldRef<object, NativeArray<int>> grid;

        public static void Install()
        {
            if (put) return; Problem = ""; var man = Named.Type("Vehicles.PathFinderManager"); if (man == null) return; var h = new Harmony(Id);
            try
            {
                Type T(string n) => Named.Type(n) ?? throw new Exception(n + " not found"); MethodInfo M(Type t, string n, params Type[] a) => (a.Length == 0 ? AccessTools.DeclaredMethod(t, n) : AccessTools.DeclaredMethod(t, n, a)) ?? throw new Exception(t.Name + "." + n + " not found"); FieldInfo F(Type t, string n) => AccessTools.DeclaredField(t, n) ?? throw new Exception(t.Name + "." + n + " not found"); HarmonyMethod H(string n, int p = Priority.Normal) => new HarmonyMethod(typeof(VehicleRoom), n) { priority = p };
                var one = T("Vehicles.PathFinderManager+PathFinderImpl"); var cost = T("Vehicles.VehiclePathGrid"); var table = T("SmashTools.PathFinder.SumAreaTable"); var under = T("SmashTools.PathFinder.SumTableCostProvider"); var notes = T("SmashTools.PathFinder.PathData"); var def = T("Vehicles.VehicleDef"); var ask = T("Vehicles.PathSettings"); var from = T("Vehicles.IPathingManager");
                finders = F(man, "pathFinders"); pathing = F(man, "pathing"); costs = F(cost, "costGrid"); defOf = AccessTools.Field(ask, "vehicleDef") ?? throw new Exception("vehicleDef not found"); indexOf = AccessTools.PropertyGetter(def, "DefIndex") ?? throw new Exception("DefIndex not found"); gridOf = AccessTools.Method(from, "GetPathGrid") ?? throw new Exception("GetPathGrid not found"); impl = AccessTools.DeclaredConstructor(one, new[] { man, def }) ?? throw new Exception("the finder is made in another way");
                if (!finders.FieldType.IsArray || costs.FieldType != typeof(NativeArray<int>)) throw new Exception("it keeps something else than expected"); grid = AccessTools.FieldRefAccess<NativeArray<int>>(cost, "costGrid");
                foreach (var f in new[] { "table", "blocked" }) if (F(table, f).FieldType != typeof(NativeArray<int>)) throw new Exception("its sums look different"); if (F(table, "tableCosts").FieldType != typeof(NativeArray<int>.ReadOnly)) throw new Exception("its sums look different");
                if (Patches.Any(p => p == null)) throw new Exception("a part of this mod is missing");
                // 1. only for who looks for a way
                h.Patch(M(man, "CreatePathFinders"), prefix: H(nameof(NoneYet), Priority.First));
                foreach (var n in new[] { "FindPath", "RequestPath" }) h.Patch(M(man, n), prefix: H(nameof(Now), Priority.First + 100));
                var notify = AccessTools.GetDeclaredMethods(man).FirstOrDefault(m => m.Name.EndsWith("NotifyWritingToGrid")) ?? throw new Exception("NotifyWritingToGrid not found"); h.Patch(notify, transpiler: H(nameof(PassOver))); h.Patch(M(man, "Dispose"), transpiler: H(nameof(PassOver)));
                h.Patch(AccessTools.GetDeclaredConstructors(cost, false).Single(), transpiler: H(nameof(ZerosFirst))); h.Patch(M(cost, "RecalculateAllPerceivedPathCosts"), prefix: H(nameof(OwnFirst), Priority.First), postfix: H(nameof(AllDone)));
                // 2. no sums over the whole map
                h.Patch(AccessTools.GetDeclaredConstructors(table, false).Single(), transpiler: H(nameof(NoRoom)));
                foreach (var n in new[] { "get_Table", "get_BlockTable" }) h.Patch(M(table, n), transpiler: H(nameof(TheCosts))); h.Patch(M(table, "Recalculate"), transpiler: H(nameof(NothingToAdd))); h.Patch(M(table, "ScheduleRecalculate"), transpiler: H(nameof(NothingToAdd)));
                foreach (var n in new[] { "SumCardinalPathCost", "SumDiagonalPathCost" }) h.Patch(M(under, n), transpiler: H(nameof(Under)));
                // 3. notes of a search
                h.Patch(AccessTools.GetDeclaredConstructors(notes, false).Single(c => c.GetParameters().Length > 0), transpiler: H(nameof(OnlyWhereUsed))); h.Patch(M(notes, "Dispose"), transpiler: H(nameof(GiveBack))); put = true;
            }
            catch (Exception e) { Problem = (e.InnerException ?? e).Message; try { h.UnpatchAll(Id); } catch { } Log.Warning("[Gone to Plaid] Vehicle Framework looks different than expected and is left as it is: " + Problem); }
            if (put) InstallCosts(); VehicleAreas.Install();
        }
        static readonly MethodInfo[] Patches = { AccessTools.Method(typeof(VehicleRoom), nameof(Room)), AccessTools.Method(typeof(VehicleRoom), nameof(Blocked)), AccessTools.Method(typeof(VehicleRoom), nameof(BlockedTurned)), AccessTools.Method(typeof(VehicleRoom), nameof(Sum)) };

        // ---- 1. only for who looks for a way
        static bool NoneYet(object __instance) { if (Off) return true; kinds = Math.Max(kinds, ((Array)finders.GetValue(__instance)).Length); return false; }
        static void Now(object __instance, object __2) { var d = __2 == null ? null : defOf.GetValue(__2); if (d != null) Finder(__instance, d); }
        public static object Finder(object manager, object def)
        {
            var all = (object[])finders.GetValue(manager); if (all == null) return null; int i = (int)indexOf.Invoke(def, null); if ((uint)i >= (uint)all.Length) return null; var f = all[i]; if (f != null) return f;
            lock (all) { if (all[i] != null) return all[i]; Own(gridOf.Invoke(pathing.GetValue(manager), new[] { def })); f = impl.Invoke(new[] { manager, def }); Thread.MemoryBarrier(); all[i] = f; made++; lock (which) which.Add(((Def)def).defName); return f; }
        }
        // for (each finder) finder.Something(): those that aren't there are passed over
        static IEnumerable<CodeInstruction> PassOver(IEnumerable<CodeInstruction> code, ILGenerator il)
        {
            var l = code.ToList(); int n = 0;
            for (int i = 1; i + 1 < l.Count; i++) if (l[i].operand is MethodInfo m && m.DeclaringType?.Name == "PathFinderImpl" && (l[i].opcode == OpCodes.Callvirt || l[i].opcode == OpCodes.Call) && l[i - 1].IsLdloc())
                { var next = il.DefineLabel(); l[i + 1].labels.Add(next); var load = l[i - 1]; var first = new CodeInstruction(load.opcode, load.operand) { labels = load.labels.ToList() }; load.labels.Clear(); l.InsertRange(i - 1, new[] { first, new CodeInstruction(OpCodes.Brfalse, next) }); n++; i += 2; }
            if (n != 1) throw new Exception("its list of finders is gone through in another way"); return l;
        }

        // ---- a map of zeros for all who have no costs of their own yet
        sealed class Block { public readonly IntPtr at; public Block(long bytes) { at = (IntPtr)NativeMemory.AllocZeroed((nuint)bytes); } ~Block() { NativeMemory.Free((void*)at); Interlocked.Increment(ref freed); } }
        sealed class Holds { public Block zeros, own; public Costs with; }
        static readonly ConditionalWeakTable<object, Holds> holds = new ConditionalWeakTable<object, Holds>(); static readonly Dictionary<int, System.WeakReference<Block>> zeros = new Dictionary<int, System.WeakReference<Block>>();
        static class Over<T> where T : struct { [UnsafeAccessor(UnsafeAccessorKind.Constructor)] public static extern NativeArray<T> New(void* at, int length, Allocator allocator, bool owns); }
        public static NativeArray<int> Zeros(int length, Allocator a, NativeArrayOptions o, object grid)
        {
            if (Off || length <= 0) return new NativeArray<int>(length, a, o);
            lock (zeros) { Block b = null; if (!zeros.TryGetValue(length, out var w) || !w.TryGetTarget(out b)) { zeros[length] = new System.WeakReference<Block>(b = new Block(length * 4L)); } holds.GetOrCreateValue(grid).zeros = b; spared += length * 4L; return Over<int>.New((void*)b.at, length, a, false); }
        }
        static IEnumerable<CodeInstruction> ZerosFirst(IEnumerable<CodeInstruction> code)
        {
            var l = code.ToList(); int n = 0; for (int i = 0; i < l.Count; i++) if (Makes(l[i], typeof(int))) { l[i] = new CodeInstruction(OpCodes.Ldarg_0) { labels = l[i].labels }; l.Insert(i + 1, new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(VehicleRoom), nameof(Zeros)))); n++; } if (n != 1) throw new Exception("its costs are made in another way"); return l;
        }
        static bool Makes(CodeInstruction c, Type of) => c.opcode == OpCodes.Newobj && c.operand is ConstructorInfo k && k.DeclaringType == typeof(NativeArray<>).MakeGenericType(of) && k.GetParameters().Length == 3 && k.GetParameters()[0].ParameterType == typeof(int);
        // its own from now on. (Same length: whoever reads at this moment gets a zero from the one or from the other)
        static bool OwnFirst(object __instance) { Own(__instance); return !Together(__instance); }
        static void Own(object g)
        {
            if (g == null || !holds.TryGetValue(g, out var h) || h.own != null) return; lock (h) { if (h.own != null) return; ref var a = ref grid(g); var c = Same(g, a.Length); var b = c?.at ?? new Block(a.Length * 4L); a = Over<int>.New((void*)b.at, a.Length, Allocator.Persistent, false); h.with = c; h.own = b; if (c == null || c.grids.Count == 1) { own++; spared -= a.Length * 4L; } }
        }

        // ---- 2. no sums over the whole map
        public static int Room(int size, int w, int h) { if (Off || (long)w * h < From) return size; spared += (size - 1L) * 4; return 1; }
        static IEnumerable<CodeInstruction> NoRoom(IEnumerable<CodeInstruction> code, MethodBase __originalMethod)
        {
            var t = __originalMethod.DeclaringType; var size = AccessTools.PropertyGetter(t, "Size"); var l = code.ToList(); int n = 0;
            for (int i = 0; i + 3 < l.Count; i++) if (l[i].Calls(size) && Makes(l[i + 3], typeof(int))) { l.InsertRange(i + 1, new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(t, "width")), new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(t, "height")), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(VehicleRoom), nameof(Room))) }); n++; }
            if (n != 2) throw new Exception("its sums are made in another way"); return l;
        }
        // is it one without room? (table.Length == 1)
        static IEnumerable<CodeInstruction> If(Type t, Label no) { yield return new CodeInstruction(OpCodes.Ldarg_0); yield return new CodeInstruction(OpCodes.Ldflda, AccessTools.Field(t, "table")); yield return new CodeInstruction(OpCodes.Call, AccessTools.PropertyGetter(typeof(NativeArray<int>), "Length")); yield return new CodeInstruction(OpCodes.Ldc_I4_1); yield return new CodeInstruction(OpCodes.Bne_Un, no); }
        static IEnumerable<CodeInstruction> TheCosts(IEnumerable<CodeInstruction> code, MethodBase __originalMethod, ILGenerator il)
        {
            var t = __originalMethod.DeclaringType; var l = code.ToList(); var no = il.DefineLabel(); l[0].labels.Add(no); l.InsertRange(0, If(t, no).Concat(new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(t, "tableCosts")), new CodeInstruction(OpCodes.Ret) })); return l;
        }
        static IEnumerable<CodeInstruction> NothingToAdd(IEnumerable<CodeInstruction> code, MethodBase __originalMethod, ILGenerator il)
        {
            var t = __originalMethod.DeclaringType; var l = code.ToList(); var no = il.DefineLabel(); l[0].labels.Add(no); var ret = new List<CodeInstruction>(); if (((MethodInfo)__originalMethod).ReturnType != typeof(void)) ret.Add(new CodeInstruction(OpCodes.Ldarg_1)); ret.Add(new CodeInstruction(OpCodes.Ret)); l.InsertRange(0, If(t, no).Concat(ret)); return l;
        }
        // what lies under a vehicle: first the question whether anything can't be driven over (then the costs don't matter), then the costs. Both are answered at the first question, the second one gets the number that was kept.
        static IEnumerable<CodeInstruction> Under(IEnumerable<CodeInstruction> code, MethodBase __originalMethod, ILGenerator il)
        {
            var l = code.ToList(); int n = 0; var kept = il.DeclareLocal(typeof(int)); bool turned = __originalMethod.Name.Contains("Diagonal"); var x = AccessTools.Field(typeof(int2), "x"); var y = AccessTools.Field(typeof(int2), "y");
            for (int i = 0; i < l.Count; i++)
            {
                if (l[i].opcode != OpCodes.Call || !(l[i].operand is MethodInfo m) || m.Name != "GetSum" || m.DeclaringType?.Name != "SumAreaTable" || !m.IsStatic) continue; if (n > 1) { n++; break; }
                var with = new List<CodeInstruction> { new CodeInstruction(OpCodes.Ldarg_S, (byte)4), new CodeInstruction(OpCodes.Ldfld, x), new CodeInstruction(OpCodes.Ldarg_S, (byte)4), new CodeInstruction(OpCodes.Ldfld, y), n == 0 ? new CodeInstruction(OpCodes.Ldloca, kept) : new CodeInstruction(OpCodes.Ldloc, kept), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(VehicleRoom), n == 1 ? nameof(Sum) : turned ? nameof(BlockedTurned) : nameof(Blocked))) };
                with[0].labels = l[i].labels; l.RemoveAt(i); l.InsertRange(i, with); i += with.Count - 1; n++;
            }
            if (n != 2) throw new Exception("the ground under a vehicle is asked for in another way"); return l;
        }
        static int Corners(int* p, int stride, int x0, int y0, int x1, int y1) => unchecked(p[(y1 + 1) * stride + x1 + 1] - p[(y1 + 1) * stride + x0] - p[y0 * stride + x1 + 1] + p[y0 * stride + x0]);
        public static int Blocked(in NativeArray<int>.ReadOnly t, int stride, int x0, int y0, int x1, int y1, int w, int h, out int sum)
        {
            var p = (int*)t.GetUnsafeReadOnlyPtr(); sum = 0; if (t.Length != w * h) return Corners(p, stride, x0, y0, x1, y1); int s = 0;
            for (int z = y0; z <= y1; z++) { var r = p + (long)z * w; for (int x = x0; x <= x1; x++) { int c = r[x]; if ((uint)c >= 10000u) return 1; s += c; } }
            sum = s; return 0;
        }
        // turned by 45 degrees: a row is x + z, a place in it x - z + h - 1. Every second place is no tile
        public static int BlockedTurned(in NativeArray<int>.ReadOnly t, int stride, int x0, int y0, int x1, int y1, int w, int h, out int sum)
        {
            var p = (int*)t.GetUnsafeReadOnlyPtr(); sum = 0; if (t.Length != w * h) return Corners(p, stride, x0, y0, x1, y1); int s = 0;
            for (int u = y0; u <= y1; u++)
            {
                int d = u + x0 - (h - 1); int x = (d + (d & 1)) >> 1, end = (u + x1 - (h - 1)) >> 1;
                for (; x <= end; x++) { int z = u - x; if ((uint)x >= (uint)w || (uint)z >= (uint)h) continue; int c = p[(long)z * w + x]; if ((uint)c >= 10000u) return 1; s += c; }
            }
            sum = s; return 0;
        }
        public static int Sum(in NativeArray<int>.ReadOnly t, int stride, int x0, int y0, int x1, int y1, int w, int h, int sum) => t.Length == w * h ? sum : Corners((int*)t.GetUnsafeReadOnlyPtr(), stride, x0, y0, x1, y1);

        // ---- 3. notes of a search: fresh memory from the system is zero and takes up room only where it is touched
        static readonly ConcurrentDictionary<IntPtr, bool> fresh = new ConcurrentDictionary<IntPtr, bool>();
        public static NativeArray<T> Notes<T>(int length, Allocator a, NativeArrayOptions o) where T : struct
        {
            if (Off || length < From || o != NativeArrayOptions.ClearMemory) return new NativeArray<T>(length, a, o); var p = NativeMemory.AllocZeroed((nuint)length, (nuint)Unsafe.SizeOf<T>()); fresh[(IntPtr)p] = true; zeroed++; return Over<T>.New(p, length, a, false);
        }
        public static void Done<T>(ref NativeArray<T> n) where T : struct { var p = n.GetUnsafePtr(); if (p != null && fresh.TryRemove((IntPtr)p, out _)) { n = default; NativeMemory.Free(p); } else n.Dispose(); }
        static IEnumerable<CodeInstruction> OnlyWhereUsed(IEnumerable<CodeInstruction> code)
        {
            int n = 0; foreach (var c in code) { if (c.opcode == OpCodes.Newobj && c.operand is ConstructorInfo k && k.DeclaringType.IsGenericType && k.DeclaringType.GetGenericTypeDefinition() == typeof(NativeArray<>) && k.GetParameters().Length == 3) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(VehicleRoom), nameof(Notes)).MakeGenericMethod(k.DeclaringType.GetGenericArguments()); n++; } yield return c; }
            if (n != 5) throw new Exception("the notes of a search are made in another way");
        }
        static IEnumerable<CodeInstruction> GiveBack(IEnumerable<CodeInstruction> code)
        {
            int n = 0; foreach (var c in code) { if (c.opcode == OpCodes.Call && c.operand is MethodInfo m && m.Name == "Dispose" && m.GetParameters().Length == 0 && m.DeclaringType.IsGenericType && m.DeclaringType.GetGenericTypeDefinition() == typeof(NativeArray<>)) { c.operand = AccessTools.Method(typeof(VehicleRoom), nameof(Done)).MakeGenericMethod(m.DeclaringType.GetGenericArguments()); n++; } yield return c; }
            if (n != 5) throw new Exception("the notes of a search are given back in another way");
        }
    }
}
