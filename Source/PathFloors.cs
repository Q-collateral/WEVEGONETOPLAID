using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // Paths on maps with floors (As above, So below II). That mod puts stairs, lifts and portals into the game's search: from the tile in front of a stair the search also goes on at the other end of it, and how far it still is is
    // guessed as if all floors lay on top of each other. Its own functions still say which stairs somebody may use, what they cost and what the guess is; the search itself, with its notes, is the one in blocks (PathSearch).
    // The game's way needs 31 bytes for every tile of the map for each chain of paths: 840 MB on a map of 1300 x 20800.
    public static unsafe class PathFloors
    {
        delegate object BeginD(ref PathFinderJob j); delegate float GuessD(object frame, int x, int z); delegate void CompareD(ref PathFinderJob j, object context);
        static BeginD begin; static GuessD guess; static CompareD compare; static Func<object, object> context, edges, travel; static Func<object, Dictionary<int, int[]>> flat; static IDictionary pending; static int known; public static string Why = ""; public static long searches, jumps, rerun;
        static FieldInfo entryWait, topology, exits, skipCost, ids, entries;
        static readonly (string type, string name, ulong code)[] code = { ("ABNativePortalKernel", "Rewrite", 0x1a15cdf2ff25579d), ("ABNativePortalKernel", "Begin", 0xae846f21f02bc233), ("ABNativePortalKernel", "TryValidateSeams", 0x8f4903af585e7f03), ("ABNativePortalKernel", "Expand", 0xd7b9af6799572c55), ("ABNativePortalKernel", "ExpandEdges", 0x39afed234f6edcda), ("ABNativePortalKernel", "ExpandEdge", 0x77476acdcc2dfdc2), ("ABNativePortalKernel", "ExpandTravel", 0x86aabcffe6bc04bd), ("ABNativePortalKernel", "ProjectedHeuristic", 0xf14632c700867631), ("ABNativePortalKernel", "WritePortalSteps", 0xdfb10f1fa3fe1c84), ("ABNativePortalKernel", "CompareWithOrdinaryRoute", 0xe2d47e64c8fa779d), ("ABNativePortals", "TakeContext", 0xf6aee508ad022115), ("ABNativePortals", "PathKey", 0xf8f6d283875003dc), ("ABNativePortals", "RerunWithoutSavingsEdges", 0xeb5b70f94139c8ef) };
        // is that mod there, and is it the one this was written for?
        internal static bool Ready()
        {
            if (known != 0) return known > 0; known = -1; try
            {
                Type T(string n) => AccessTools.TypeByName("AsAboveSoBelow." + n) ?? throw new Exception("no " + n); foreach (var (t, n, c) in code) { var m = AccessTools.GetDeclaredMethods(T(t)).Single(x => x.Name == n); if (c != 0 && IslandsFast.Print(m) != c) throw new Exception("As above, So below II: " + n + " looks different"); }
                var K = T("ABNativePortalKernel"); var N = T("ABNativePortals"); var F = T("ABNativePortalKernel+Frame"); var C = T("ABNativePortals+SearchContext"); var E = T("ABNativePortals+Edge"); var fc = AccessTools.DeclaredField(F, "Context"); var jr = typeof(PathFinderJob).MakeByRefType(); MethodInfo M(Type t, string n) => AccessTools.DeclaredMethod(t, n); if (!F.IsValueType || !E.IsValueType || C.IsValueType || fc == null) throw new Exception("its notes are kept in another way");
                { var d = new DynamicMethod("PlaidFloorsBegin", typeof(object), new[] { jr }, typeof(PathFloors).Module, true); var g = d.GetILGenerator(); var f = g.DeclareLocal(F); var no = g.DefineLabel(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Call, M(K, "Begin")); g.Emit(OpCodes.Stloc, f); g.Emit(OpCodes.Ldloc, f); g.Emit(OpCodes.Ldfld, fc); g.Emit(OpCodes.Brfalse, no); g.Emit(OpCodes.Ldloc, f); g.Emit(OpCodes.Box, F); g.Emit(OpCodes.Ret); g.MarkLabel(no); g.Emit(OpCodes.Ldnull); g.Emit(OpCodes.Ret); begin = (BeginD)d.CreateDelegate(typeof(BeginD)); }
                { var m = M(K, "ProjectedHeuristic"); var ps = m.GetParameters(); if (ps.Length != 2 || ps[0].ParameterType != typeof(IntVec3) || !ps[1].ParameterType.IsByRef) throw new Exception("its guess is asked in another way"); var d = new DynamicMethod("PlaidFloorsGuess", typeof(float), new[] { typeof(object), typeof(int), typeof(int) }, typeof(PathFloors).Module, true); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_1); g.Emit(OpCodes.Ldc_I4_0); g.Emit(OpCodes.Ldarg_2); g.Emit(OpCodes.Newobj, typeof(IntVec3).GetConstructor(new[] { typeof(int), typeof(int), typeof(int) })); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Unbox, F); g.Emit(OpCodes.Call, m); g.Emit(OpCodes.Ret); guess = (GuessD)d.CreateDelegate(typeof(GuessD)); }
                { var m = M(K, "CompareWithOrdinaryRoute"); var ps = m.GetParameters(); if (ps.Length != 2 || !ps[0].ParameterType.IsByRef || ps[1].ParameterType != C) throw new Exception("it compares ways differently"); var d = new DynamicMethod("PlaidFloorsCompare", typeof(void), new[] { jr, typeof(object) }, typeof(PathFloors).Module, true); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Ldarg_1); g.Emit(OpCodes.Castclass, C); g.Emit(OpCodes.Call, m); g.Emit(OpCodes.Ret); compare = (CompareD)d.CreateDelegate(typeof(CompareD)); }
                Func<object, object> Get(Type t, FieldInfo f) { if (f == null) throw new Exception("a field of " + t.Name + " is gone"); var d = new DynamicMethod("PlaidFloorsGet", typeof(object), new[] { typeof(object) }, typeof(PathFloors).Module, true); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(t.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, t); g.Emit(OpCodes.Ldfld, f); g.Emit(OpCodes.Ret); return (Func<object, object>)d.CreateDelegate(typeof(Func<object, object>)); }
                context = Get(F, fc); edges = Get(C, AccessTools.DeclaredField(C, "Edges")); travel = Get(C, AccessTools.DeclaredField(C, "Travel"));
                var one = Activator.CreateInstance(E, A, null, new object[] { 1111, 2222, 3333, false }, null); var arr = Array.CreateInstance(E, 1); arr.SetValue(one, 0); var fl = typeof(PathFloors).GetMethod(nameof(Flat), A).MakeGenericMethod(E); flat = (Func<object, Dictionary<int, int[]>>)Delegate.CreateDelegate(typeof(Func<object, Dictionary<int, int[]>>), fl); var dt = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(int), E.MakeArrayType())); dt.Add(7, arr); if (!flat(dt)[7].SequenceEqual(new[] { 1111, 2222, 3333 })) throw new Exception("the ends of its stairs are kept in another way");
                var TE = T("ABNativePortals+TravelEdges"); var TT = T("ABNativePortals+TravelTopology"); FieldInfo Fi(Type t, string n, Type kind) { var f = AccessTools.DeclaredField(t, n); if (f == null || f.FieldType != kind) throw new Exception(t.Name + "." + n + " is another one"); return f; }
                entryWait = Fi(TE, "EntryWait", typeof(int[])); topology = Fi(TE, "Topology", TT); exits = Fi(TE, "Exits", typeof((int, int, int)[])); skipCost = Fi(TE, "SkipCost", typeof(int)); ids = Fi(TT, "Ids", typeof(int[][])); entries = Fi(TT, "EntryIndices", typeof(Dictionary<int, List<int>>)); pending = AccessTools.DeclaredField(N, "pending")?.GetValue(null) as IDictionary ?? throw new Exception("no pending");
                known = 1;
            }
            catch (Exception e) { Why = (e.InnerException ?? e).Message; } return known > 0;
        }
        const BindingFlags A = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic; internal static void Again() { known = 0; Why = ""; }
        static Dictionary<int, int[]> Flat<E>(object from) where E : struct
        {
            var r = new Dictionary<int, int[]>(); if (Unsafe.SizeOf<E>() != 12) throw new Exception("another size"); foreach (var kv in (Dictionary<int, E[]>)from) { var a = kv.Value; var to = new int[a.Length * 3]; for (int i = 0; i < a.Length; i++) { ref int p = ref Unsafe.As<E, int>(ref a[i]); to[i * 3] = p; to[i * 3 + 1] = Unsafe.Add(ref p, 1); to[i * 3 + 2] = Unsafe.Add(ref p, 2); } r[kv.Key] = to; } return r;
        }

        // ---------------------------------------------------------------- two questions that mod asks of the game's notes, which are kept elsewhere here
        static bool hooked; internal static void PutIn(Harmony h)
        {
            if (AccessTools.TypeByName("AsAboveSoBelow.ABNativePortalKernel") == null) { known = -1; return; } if (!Ready()) return; var ask = AccessTools.Method(typeof(PathFinderJob), "IndexCost"); if (hooked = Harmony.GetPatchInfo(ask)?.Prefixes.Any(p => p.PatchMethod.DeclaringType == typeof(PathFloors)) == true) return; hooked = true; try { h.Patch(ask, prefix: new HarmonyMethod(typeof(PathFloors), nameof(Cost)) { priority = Priority.First }); h.Patch(AccessTools.DeclaredMethod(AccessTools.TypeByName("AsAboveSoBelow.ABNativePortalKernel"), "TryValidateSeams"), prefix: new HarmonyMethod(typeof(PathFloors), nameof(Seams)) { priority = Priority.First }); } catch (Exception e) { known = -1; Why = (e.InnerException ?? e).Message; }
        }
        static bool Cost(ref PathFinderJob __instance, int __0, ref int __result) { if (!PathSearch.Mine(ref __instance, out var x)) return true; __result = PathSearch.CostAt(ref __instance, x, __0); return false; }
        // nobody may walk along the strips between the floors, otherwise the guess would be wrong: all their tiles, for every path
        static bool Seams(ref PathFinderJob __0, int __1, ref int __2, ref bool __result)
        {
            if (!PathSearch.Mine(ref __0, out var x)) return true; __2 = 0; __result = false; int w = __0.indices.SizeX, n = w * __0.indices.SizeZ, slot = __1; if (w <= 0 || slot <= 0 || n % (w * slot) != 0) return false; int floors = __2 = n / (w * slot); if (__0.start.z / slot < floors - 1 && __0.start.z % slot == slot - 1) return false;
            var refs = CostSheets.Of(__0.grid, w, n / w); if (refs != null) { for (int k = 1; k < floors; k++) for (int z = k * slot - 1, px = 0; px < w; px++) { if (CostSheets.In(refs, (z >> 4) * ((w + 15) >> 4) + (px >> 4), (z & 15) << 4 | px & 15) >= 10000) { if ((px & 15) == 0 && refs[(z >> 4) * ((w + 15) >> 4) + (px >> 4)] < 0) px += 15; continue; } if (PathSearch.CostAt(ref __0, x, z * w + px) < 10000) return false; } __result = true; return false; }
            var g = (int*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(__0.grid); for (int k = 1; k < floors; k++) { int from = (k * slot - 1) * w, i = from, to = from + w; var a = new ReadOnlySpan<int>(g + from, w); int low = 0; for (; low < w && a[low] >= 10000; low++) ; for (i += low; i < to; i++) if (PathSearch.CostAt(ref __0, x, i) < 10000) return false; } __result = true; return false;
        }

        // ---------------------------------------------------------------- one search
        internal sealed class Way
        {
            public object frame, context; Dictionary<int, int[]> edges; int[] wait; int[][] ids; (int, int, int)[] exits; int skip; Dictionary<int, List<int>> entries; public readonly Dictionary<int, (int from, int g, int code)> jump = new Dictionary<int, (int, int, int)>(); public readonly List<(int at, int code)> on = new List<(int, int)>();
            public float Guess(int x, int z) => guess(frame, x, z);
            internal void Fill() { edges = flat(PathFloors.edges(context)); var t = travel(context); if (t != null) { wait = (int[])entryWait.GetValue(t); exits = ((int, int, int)[])PathFloors.exits.GetValue(t); skip = (int)skipCost.GetValue(t); var p = topology.GetValue(t); ids = (int[][])PathFloors.ids.GetValue(p); entries = (Dictionary<int, List<int>>)PathFloors.entries.GetValue(p); } }
            // the other ends of all stairs that begin here, in that mod's order
            public void From(int i, List<(int exit, int cost, int code)> to)
            {
                to.Clear(); if (edges.TryGetValue(i, out var e)) for (int k = 0; k < e.Length; k += 3) to.Add((e[k], e[k + 1], e[k + 2])); if (entries == null || !entries.TryGetValue(i, out var l)) return;
                foreach (int q in l) { int w = wait[q]; if (w < 0) continue; var id = ids[q]; foreach (var (exit, which, other) in exits) { int c = id[which]; if (c > 0) to.Add((exit, skip + Math.Max(w, other), -c)); } }
            }
        }
        // what that mod has noted down for this path (and it forgets it then); null: an ordinary one
        internal static Way Of(ref PathFinderJob j) { if (known <= 0 || !hooked) return null; var f = begin(ref j); if (f == null) return null; var w = new Way { frame = f, context = context(f) }; w.Fill(); System.Threading.Interlocked.Increment(ref searches); return w; }
        internal static void GiveBack(NativeList<IntVec3> path, Way w) => pending[(IntPtr)path.GetUnsafePtr()] = w.context;
        // the steps on which somebody takes a stair are marked, and a way that only saves time is held against the one without
        internal static void Finish(ref PathFinderJob j, Way w)
        {
            if (w.on.Count == 0) return; bool saves = false, any = false; foreach (var (at, c) in w.on) { if (c == 0) continue; var p = j.path[at]; p.y = Math.Abs(c); j.path[at] = p; any = true; saves |= c < 0; System.Threading.Interlocked.Increment(ref jumps); } if (!any) return; int last = j.path.Length - 1; var s = j.path[last]; s.y = -1; j.path[last] = s; if (saves) { System.Threading.Interlocked.Increment(ref rerun); compare(ref j, w.context); }
        }
    }
}
