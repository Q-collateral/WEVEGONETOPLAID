// Vehicle Framework: what a tile costs, for each kind of vehicle.
//
// It keeps one map of costs for each kind in use (4 bytes a tile), works it out tile by tile for the whole map when the kind is used for the first time, and changes all of them whenever a tile changes. But most kinds count the same way: they only differ in their looks, their weapons and their size.
//
// Here
//  1. each kind gets a small table: what each sort of ground, each sort of thing and each depth of snow costs it. Kinds with the same table share one map of costs;
//  2. such a map is worked out once, with the table, on several threads. A second kind of the same sort has nothing to work out;
//  3. who has to know that a tile can or can't be driven over any more (the areas of each kind) is told for all kinds that share the map.
// Every tile costs what Vehicle Framework says it does.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Verse;

namespace GoneToPlaid
{
    public static unsafe partial class VehicleRoom
    {
        public const string CostId = "wevegone.toplaid.vehiclecosts"; static bool costsPut; public static string CostProblem = ""; public static long joined, kept, quick, quickTiles; public static double quickMs; public static int Most = 0;
        static string CostReport() => !costsPut ? CostProblem == "" ? "" : "; costs left as they are: " + CostProblem : (quick == 0 && joined == 0 ? "" : $"; {joined:N0} kinds share the costs of another one ({kept:N0} times nothing to work out), {quick:N0} maps worked out at once ({quickTiles:N0} tiles in {quickMs:N0} ms)") + (VehicleAreas.Report() is { Length: > 0 } r ? "\n    " + r : "");

        // ---- 1. what each thing costs a kind
        internal sealed class Rules
        {
            public ushort[] ground, thing, snow; public bool Like(Rules r) => ground.AsSpan().SequenceEqual(r.ground) && thing.AsSpan().SequenceEqual(r.thing) && snow.AsSpan().SequenceEqual(r.snow);
        }
        sealed class Costs { public Block at; public Rules rules; public readonly List<object> grids = new List<object>(); public volatile bool whole; }
        static readonly ConditionalWeakTable<object, List<Costs>> sharedBy = new ConditionalWeakTable<object, List<Costs>>();
        static Type plain, vehiclePawn; static MethodInfo groundOf, thingOf, snowOf; static Func<TerrainDef, object, ushort> groundCost; static Func<Thing, object, ushort> thingCost;
        static AccessTools.FieldRef<object, object> calculator, creator, kindOf, waiting; static AccessTools.FieldRef<object, bool> enabled; static AccessTools.FieldRef<object, Map> mapOf; static AccessTools.FieldRef<object, Action> writing; static AccessTools.FieldRef<object, Action<IntVec3>> changed; static MethodInfo[] asked;

        static void InstallCosts()
        {
            if (costsPut) return; CostProblem = ""; var h = new Harmony(CostId);
            try
            {
                Type T(string n) => Named.Type(n) ?? throw new Exception(n + " not found"); MethodInfo M(Type t, string n) => AccessTools.DeclaredMethod(t, n) ?? throw new Exception(t.Name + "." + n + " not found"); AccessTools.FieldRef<object, F> R<F>(Type t, string n) { if (AccessTools.Field(t, n) == null) throw new Exception(t.Name + "." + n + " not found"); return AccessTools.FieldRefAccess<F>(t, n); } HarmonyMethod H(string n) => new HarmonyMethod(typeof(VehicleRoom), n);
                var g = T("Vehicles.VehiclePathGrid"); plain = T("Vehicles.PathGridCalculator"); var def = T("Vehicles.VehicleDef"); vehiclePawn = T("Vehicles.VehiclePawn"); groundOf = M(plain, "TerrainCost"); thingOf = M(plain, "ThingCost"); snowOf = M(plain, "WeatherCost"); foreach (var m in new[] { groundOf, thingOf, snowOf }) if (!m.IsStatic || m.ReturnType != typeof(ushort) || m.GetParameters().Length != 2 || m.GetParameters()[1].ParameterType != def) throw new Exception("costs are counted in another way");
                calculator = R<object>(g, "calculator"); creator = R<object>(g, "pathing"); kindOf = R<object>(g, "createdFor"); waiting = R<object>(g, "<GridDebouncer>k__BackingField"); enabled = R<bool>(g, "<Enabled>k__BackingField"); mapOf = R<Map>(g, "map"); writing = R<Action>(g, "OnWritingToGrid"); changed = R<Action<IntVec3>>(g, "OnWalkabilityChanged");
                groundCost = Ask<TerrainDef>(groundOf); thingCost = Ask<Thing>(thingOf); var one = AccessTools.GetDeclaredMethods(plain).FirstOrDefault(m => m.Name.EndsWith("PathCostAt")) ?? throw new Exception("PathCostAt not found"); asked = AccessTools.GetDeclaredMethods(plain).Append(M(g, "CalculatedCostAt")).ToArray(); if (one.ReturnType != typeof(ushort)) throw new Exception("costs are counted in another way");
                h.Patch(M(g, "RecalculatePerceivedPathCostAt"), transpiler: H(nameof(ForAll))); costsPut = true;
            }
            catch (Exception e) { CostProblem = (e.InnerException ?? e).Message; try { h.UnpatchAll(CostId); } catch { } Log.Warning("[Gone to Plaid] Vehicle Framework: its costs are counted in another way than expected; each kind keeps its own: " + CostProblem); }
        }
        // (a VehicleDef is only known when the game runs)
        static Func<A, object, ushort> Ask<A>(MethodInfo m) { var d = new DynamicMethod("ask", typeof(ushort), new[] { typeof(A), typeof(object) }, typeof(VehicleRoom).Module, true); var il = d.GetILGenerator(); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Castclass, m.GetParameters()[1].ParameterType); il.Emit(OpCodes.Call, m); il.Emit(OpCodes.Ret); return (Func<A, object, ushort>)d.CreateDelegate(typeof(Func<A, object, ushort>)); }
        static int untouched = -1; static bool Untouched() { if (untouched < 0) untouched = asked.All(m => Harmony.GetPatchInfo(m) == null) ? 1 : 0; return untouched == 1; }
        static Rules RulesOf(object def)
        {
            var r = new Rules(); var g = DefDatabase<TerrainDef>.AllDefsListForReading; var t = DefDatabase<ThingDef>.AllDefsListForReading; int gn = 0, tn = 0; foreach (var d in g) gn = Math.Max(gn, d.index + 1); foreach (var d in t) tn = Math.Max(tn, d.index + 1); r.ground = new ushort[gn]; r.thing = new ushort[tn]; foreach (var d in g) r.ground[d.index] = groundCost(d, def);
            var any = (Thing)RuntimeHelpers.GetUninitializedObject(typeof(Thing)); foreach (var d in t) { any.def = d; r.thing[d.index] = d.thingClass != null && vehiclePawn.IsAssignableFrom(d.thingClass) ? (ushort)0 : thingCost(any, def); }
            var k = Enum.GetValues(snowOf.GetParameters()[0].ParameterType); int most = 0; foreach (var v in k) most = Math.Max(most, Convert.ToInt32(v)); r.snow = new ushort[most + 1]; foreach (var v in k) if (Convert.ToInt32(v) >= 0) r.snow[Convert.ToInt32(v)] = (ushort)snowOf.Invoke(null, new[] { v, def }); return r;
        }
        // the map of costs this kind shares; a new one if none counts like it. Null: it counts in a way of its own
        static Costs Same(object g, int length)
        {
            if (!costsPut || Off || calculator(g)?.GetType() != plain || !Untouched() || creator(g) == null || kindOf(g) == null) return null;
            try
            {
                var r = RulesOf(kindOf(g)); var l = sharedBy.GetOrCreateValue(creator(g)); lock (l) { var c = l.FirstOrDefault(q => q.rules.Like(r)); if (c == null) l.Add(c = new Costs { rules = r, at = new Block(length * 4L) }); else joined++; lock (c.grids) c.grids.Add(g); return c; }
            }
            catch (Exception e) { Log.WarningOnce("[Gone to Plaid] Vehicle Framework: " + (e.InnerException ?? e).Message + " (one kind keeps its own costs)", 762195991); return null; }
        }
        static Costs With(object g) => holds.TryGetValue(g, out var h) ? h.with : null;
        public static bool CostsOf(object pathing, object def, out NativeArray<int> costs) { costs = default; if (pathing == null || def == null || gridOf == null || grid == null) return false; var g = gridOf.Invoke(pathing, new[] { def }); if (g == null) return false; costs = grid(g); return costs.IsCreated; }

        // ---- 2. the whole map at once
        static void AllDone(object __instance) { var c = costsPut ? With(__instance) : null; if (c != null) c.whole = true; }
        static bool Together(object g)
        {
            var c = costsPut && !Off ? With(g) : null; if (c == null || waiting(g) != null) return false; bool was = enabled(g);
            if (!was && c.whole) { bool there = false; lock (c.grids) foreach (var o in c.grids) if (!ReferenceEquals(o, g) && Volatile.Read(ref enabled(o))) there = true; if (there) { Volatile.Write(ref enabled(g), true); kept++; return true; } c.whole = false; }
            var map = mapOf(g); if (map?.terrainGrid == null || map.thingGrid == null || map.snowGrid == null) return false; int n = grid(g).Length, w = map.Size.x, h = map.Size.z; if ((long)w * h != n) return false; long t0 = Stopwatch.GetTimestamp();
            try
            {
                Volatile.Write(ref enabled(g), true); int rows = Math.Max(1, 262144 / w); int threads = Most > 0 ? Most : Math.Clamp(Environment.ProcessorCount - 2, 1, 16); var o = new ParallelOptions { MaxDegreeOfParallelism = threads }; var fresh = new Block((long)rows * w * 4); int* to = (int*)fresh.at, at = (int*)c.at.at; var turned = new List<int>();
                for (int z0 = 0; z0 < h; z0 += rows)
                {
                    int z1 = Math.Min(h, z0 + rows), first = z0 * w, m = (z1 - z0) * w; int pieces = threads == 1 ? 1 : Math.Min(threads * 4, z1 - z0);
                    // (Vehicle Framework holds this while it reads what lies on a tile, and while something is put there)
                    lock (map.thingGrid) { if (pieces == 1) Rows(map, c.rules, w, z0, z1, to); else Parallel.For(0, pieces, o, k => { int a = z0 + (int)((long)(z1 - z0) * k / pieces), b = z0 + (int)((long)(z1 - z0) * (k + 1) / pieces); Rows(map, c.rules, w, a, b, to + (long)(a - z0) * w); }); }
                    var was0 = new ReadOnlySpan<int>(at + first, m); var now0 = new ReadOnlySpan<int>(to, m); if (was0.SequenceEqual(now0)) continue; turned.Clear(); for (int i = 0; i < m; i++) if ((at[first + i] < 10000) != (to[i] < 10000)) turned.Add(first + i);
                    Writing(g, c); now0.CopyTo(new Span<int>(at + first, m)); if (turned.Count > 0) Turned(c, turned, w);
                }
                GC.KeepAlive(fresh); c.whole = true; quick++; quickTiles += n; quickMs += Stopwatch.GetElapsedTime(t0).TotalMilliseconds; return true;
            }
            catch (Exception e) { Log.WarningOnce("[Gone to Plaid] Vehicle Framework: the costs of the whole map couldn't be worked out at once, it does it itself: " + (e is AggregateException a ? a.InnerException : e), 762195992); return false; }
        }
        static void Rows(Map map, Rules r, int w, int z0, int z1, int* to)
        {
            var tg = map.terrainGrid; var th = map.thingGrid; var sn = map.snowGrid; var ground = r.ground; var thing = r.thing; var snow = r.snow;
            for (int z = z0; z < z1; z++) for (int x = 0; x < w; x++, to++)
                {
                    var c = new IntVec3(x, 0, z); int a = ground[tg.TerrainAt(c).index]; if (a >= 10000) { *to = 10000; continue; } var l = th.ThingsListAt(c); int most = 0; if (l != null) for (int i = 0; i < l.Count; i++) { var t = l[i]; if (t == null) continue; int k = thing[t.def.index]; if (k > most && t.Spawned && !t.Destroyed) most = k; }
                    a = (ushort)(a + most); if (a >= 10000) { *to = 10000; continue; } *to = (ushort)(a + snow[(int)sn.GetCategory(c)]);
                }
        }

        // ---- 3. everybody who shares the map has to know
        static void Writing(object g, Costs c) { object[] all; lock (c.grids) all = c.grids.ToArray(); foreach (var o in all) writing(o)?.Invoke(); }
        static void Turned(Costs c, List<int> tiles, int w)
        {
            object[] all; lock (c.grids) all = c.grids.ToArray(); foreach (var o in all) { var a = changed(o); if (a == null) continue; foreach (Action<IntVec3> d in a.GetInvocationList()) { if (d.Method.Name == "ClearCache" || d.Target != null && VehicleAreas.put2 && d.Method.Name == "NotifyWalkabilityChanged" && VehicleAreas.None(d.Target)) { d(new IntVec3(tiles[0] % w, 0, tiles[0] / w)); continue; } foreach (int i in tiles) d(new IntVec3(i % w, 0, i / w)); } }
        }
        public static void OthersWriting(object g) { var c = With(g); if (c == null || c.grids.Count < 2) return; object[] all; lock (c.grids) all = c.grids.ToArray(); foreach (var o in all) if (!ReferenceEquals(o, g)) writing(o)?.Invoke(); }
        public static void OthersChanged(object g, IntVec3 at) { var c = With(g); if (c == null || c.grids.Count < 2) return; object[] all; lock (c.grids) all = c.grids.ToArray(); foreach (var o in all) if (!ReferenceEquals(o, g)) changed(o)?.Invoke(at); }
        static IEnumerable<CodeInstruction> ForAll(IEnumerable<CodeInstruction> code)
        {
            var l = code.ToList(); int n = 0;
            for (int i = 1; i < l.Count; i++) if (l[i].opcode == OpCodes.Ldfld && l[i].operand is FieldInfo f && (f.Name == "OnWritingToGrid" || f.Name == "OnWalkabilityChanged") && l[i - 1].opcode == OpCodes.Ldarg_0)
                { bool tell = f.Name == "OnWalkabilityChanged"; var add = new List<CodeInstruction> { new CodeInstruction(OpCodes.Ldarg_0) { labels = l[i - 1].labels.ToList() } }; l[i - 1].labels.Clear(); if (tell) add.Add(new CodeInstruction(OpCodes.Ldarg_1)); add.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(VehicleRoom), tell ? nameof(OthersChanged) : nameof(OthersWriting)))); l.InsertRange(i - 1, add); i += add.Count; n += tell ? 10 : 1; }
            if (n != 11) throw new Exception("a tile's cost is changed in another way"); return l;
        }
    }
}
