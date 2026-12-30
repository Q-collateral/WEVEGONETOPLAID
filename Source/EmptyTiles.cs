using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Lists with a place for every tile in which nearly every place is empty.
    // Which zone is here? Which plan, which orders, which storage, which power net, which blueprint? The game keeps a list with an entry for each tile of the map for each of these questions: 8 bytes a tile, 207 MB on a map with 27 million tiles, and each
    // clean-up of the memory looks at all of it. A colony has zones and orders on some thousand tiles.
    // On very big maps the places are kept in runs of 64 tiles here, and a run is only there if something is in it. Asking is as quick as before, and everybody asks through the same functions of the game as before.
    // Maps below 4 million tiles (2000 x 2000) keep the game's lists.
    public static class EmptyTiles
    {
        public static bool On; public static int Big = 4_000_000; public static long made, runs; public static string Said = ""; static readonly List<string> done = new List<string>();

        abstract class Runs { public int n, w; public abstract int Count { get; } }
        sealed class Runs<E> : Runs where E : class
        {
            readonly E[][] run; public Runs(int n, int w) { this.n = n; this.w = w; run = new E[(n + 63) >> 6][]; }
            public E Get(int i) { if ((uint)i >= (uint)n) throw new IndexOutOfRangeException(); var r = run[i >> 6]; return r == null ? null : r[i & 63]; }
            public void Set(int i, E v) { if ((uint)i >= (uint)n) throw new IndexOutOfRangeException(); var r = run[i >> 6]; if (r == null) { if (v == null) return; run[i >> 6] = r = new E[64]; runs++; } r[i & 63] = v; }
            public override int Count => run.Count(r => r != null); public IEnumerable<E> All() { foreach (var r in run) if (r != null) foreach (var e in r) if (e != null) yield return e; }
        }
        static class Kept<E> where E : class { public sealed class One { public object own; public Runs<E> r; } public static One last; public static readonly ConditionalWeakTable<object, Runs<E>> all = new ConditionalWeakTable<object, Runs<E>>(); static Kept() { lock (forget) forget.Add(() => last = null); } }
        static readonly List<Action> forget = new List<Action>(); public static void Forget() { lock (forget) foreach (var f in forget) f(); }
        static Runs<E> Of<E>(object own) where E : class { var l = Kept<E>.last; if (l != null && ReferenceEquals(l.own, own)) return l.r; return Find<E>(own); }
        static Runs<E> Find<E>(object own) where E : class { if (!Kept<E>.all.TryGetValue(own, out var r)) throw new IndexOutOfRangeException(); Kept<E>.last = new Kept<E>.One { own = own, r = r }; return r; }

        // what the game's functions call instead of looking into the list. A list with a length is the game's own
        public static E Get<E>(E[] a, int i, object own) where E : class => a.Length != 0 ? a[i] : Of<E>(own).Get(i);
        public static void Set<E>(E[] a, int i, E v, object own) where E : class { if (a.Length != 0) a[i] = v; else Of<E>(own).Set(i, v); }
        public static int Len<E>(E[] a, object own) where E : class => a.Length != 0 ? a.Length : Of<E>(own).n;
        public static E Get3<E>(E[,,] a, int x, int y, int z, object own) where E : class { if (a.Length != 0) return a[x, y, z]; var r = Of<E>(own); if ((uint)x >= (uint)r.w || y != 0) throw new IndexOutOfRangeException(); return r.Get(z * r.w + x); }
        public static void Set3<E>(E[,,] a, int x, int y, int z, E v, object own) where E : class { if (a.Length != 0) { a[x, y, z] = v; return; } var r = Of<E>(own); if ((uint)x >= (uint)r.w || y != 0) throw new IndexOutOfRangeException(); r.Set(z * r.w + x, v); }
        [ThreadStatic] static int wanted, wide;
        public static E[] Make<E>(int n) where E : class { if (n < Big) return new E[n]; wanted = n; wide = 0; return new E[0]; }
        public static E[,,] Make3<E>(int x, int y, int z) where E : class { if ((long)x * z < Big || y != 1) return new E[x, y, z]; wanted = x * z; wide = x; return new E[0, 0, 0]; }
        public static void Keep<E>(object own, Array a) where E : class { if (a == null || a.Length != 0 || wanted == 0) return; var r = new Runs<E>(wanted, wide); wanted = 0; Kept<E>.all.Remove(own); Kept<E>.all.Add(own, r); Kept<E>.last = null; made++; }

        // ---------------------------------------------------------------- the functions that look into one of these lists
        sealed class Field_ { public FieldInfo f; public MethodInfo getter; public List<MethodBase> who = new List<MethodBase>(); public Type e; public string name; }
        static readonly (string type, string field, string getter, string[] others)[] lists =
        {
            ("Verse.ZoneManager", "zoneGrid", null, null), ("Verse.PlanManager", "planGrid", null, null), ("Verse.DesignationManager", "designationsAtCell", null, null), ("RimWorld.HaulDestinationManager", "groupGrid", null, null), ("RimWorld.PowerNetGrid", "netGrid", null, null),
            ("Verse.BlueprintGrid", "innerArray", "InnerArray", new[] { "Verse.FactionSource::UpdateIncrementally", "Vehicles.VehiclePathFinder::FindPath" }),
            ("VehicleMapFramework.VehicleMapGrid", "vehicleGrid", null, null), ("GeologicalLandforms.BiomeGrid", "_grid", null, null),
        };
        const BindingFlags All_ = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        static Field_ now; static readonly Dictionary<MethodBase, Field_> by = new Dictionary<MethodBase, Field_>();
        static bool isIn; static readonly Dictionary<Type, FieldInfo> fieldOf = new Dictionary<Type, FieldInfo>();
        // (this mod is switched off while a big map is there: its lists are the game's own again)
        internal static void GiveBack()
        {
            isIn = false; by.Clear(); done.Clear(); foreach (var f in fieldOf.Values.ToList()) try { AccessTools.Method(typeof(EmptyTiles), nameof(Back)).MakeGenericMethod(f.FieldType.GetElementType()).Invoke(null, new object[] { f }); } catch (Exception e) { Log.Error("[Gone to Plaid] " + f.DeclaringType + ": " + (e.InnerException ?? e)); } fieldOf.Clear();
            foreach (var m in Verse.Find.Maps ?? new List<Map>()) foreach (var k in m.components) if (colors != null && k.GetType() == colors.DeclaringType && colors.GetValue(k) is List<Color> { Count: 0 } l) { System.Runtime.InteropServices.CollectionsMarshal.SetCount(l, m.cellIndices.NumGridCells); System.Runtime.InteropServices.CollectionsMarshal.AsSpan(l).Fill(usual()); }
        }
        static void Back<E>(FieldInfo f) where E : class
        {
            foreach (var kv in Kept<E>.all.ToList()) { var own = kv.Key; var r = kv.Value; if (own.GetType() != f.DeclaringType) continue; if (f.FieldType.GetArrayRank() == 3) { var a = new E[r.w, 1, r.n / r.w]; for (int i = 0; i < r.n; i++) if (r.Get(i) is { } e) a[i % r.w, 0, i / r.w] = e; f.SetValue(own, a); } else { var a = new E[r.n]; for (int i = 0; i < r.n; i++) a[i] = r.Get(i); f.SetValue(own, a); } Kept<E>.all.Remove(own); } Kept<E>.last = null;
        }
        internal static void PutIn(Harmony h)
        {
            if (!On || isIn) return; isIn = true; var said = new List<string>(); foreach (var (tn, fn, gn, others) in lists)
            {
                try
                {
                    var t = AccessTools.TypeByName(tn); if (t == null) continue; var f = AccessTools.DeclaredField(t, fn); if (f == null || !f.FieldType.IsArray) { said.Add(tn + ": no such list"); continue; } var x = new Field_ { f = f, e = f.FieldType.GetElementType(), name = t.Name, getter = gn == null ? null : AccessTools.PropertyGetter(t, gn) }; if (x.e.IsValueType) continue;
                    foreach (var k in Inside(t)) foreach (var m in k.GetMethods(All_).Cast<MethodBase>().Concat(k.GetConstructors(All_))) if (m != x.getter && Uses(m, x)) x.who.Add(m); if (others != null) foreach (var o in others) { int i = o.IndexOf("::"); var ot = AccessTools.TypeByName(o.Substring(0, i)); if (ot != null) foreach (var k in Inside(ot)) foreach (var m in k.GetMethods(All_)) if (Uses(m, x)) x.who.Add(m); }
                    // first on paper: can all of them be done?
                    foreach (var m in x.who) { now = x; Change(PatchProcessor.GetOriginalInstructions(m, out var g).ToList(), g, x); } int put = 0; try { foreach (var m in x.who) { by[m] = x; h.Patch(m, transpiler: new HarmonyMethod(typeof(EmptyTiles), nameof(Swap)) { priority = Priority.Last }); put++; } } catch { foreach (var m in x.who.Take(put)) h.Unpatch(m, AccessTools.Method(typeof(EmptyTiles), nameof(Swap))); throw; } done.Add(x.name + " (" + put + ")"); fieldOf[t] = f;
                }
                catch (Exception e) { said.Add(tn + " keeps its list: " + (e.InnerException ?? e).Message); }
            }
            Outside(h, said); Said = string.Join(", ", done) + (said.Count > 0 ? "; " + string.Join("; ", said) : ""); if (said.Count > 0) Log.Message("[Gone to Plaid] Lists that are nearly empty: " + Said);
        }
        static IEnumerable<Type> Inside(Type t) { yield return t; foreach (var n in t.GetNestedTypes(All_)) if (n.Name.Contains('<')) yield return n.ContainsGenericParameters ? typeof(object) : n; }
        static bool Uses(MethodBase m, Field_ x) { if (m.IsAbstract || m.ContainsGenericParameters || m.GetMethodBody() == null || m.DeclaringType == typeof(object)) return false; foreach (var c in PatchProcessor.ReadMethodBody(m)) if (Equals(c.Value, x.f) || x.getter != null && Equals(c.Value, x.getter)) return true; return false; }
        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code, ILGenerator g, MethodBase __originalMethod) => Change(code.ToList(), g, by[__originalMethod]);
        static MethodInfo Mine(string n, Type e) => AccessTools.Method(typeof(EmptyTiles), n).MakeGenericMethod(e);
        // follows what lies on the stack: each look into the list becomes a question to this file, which also gets the one the list belongs to
        static List<CodeInstruction> Change(List<CodeInstruction> code, ILGenerator g, Field_ x)
        {
            var o = new List<CodeInstruction>(); var s = new List<int>(); var held = new HashSet<int>(); var own = g.DeclareLocal(typeof(object)); var tmp = g.DeclareLocal(x.f.FieldType); bool three = x.f.FieldType.GetArrayRank() == 3; int looks = 0;
            int Pop() { if (s.Count == 0) return 0; int v = s[s.Count - 1]; s.RemoveAt(s.Count - 1); return v; } void Bad(string w) => throw new Exception(w); void Add(OpCode c, object v = null) => o.Add(new CodeInstruction(c, v));
            void First(CodeInstruction c, OpCode op, object v = null) { var n = new CodeInstruction(op, v); n.labels.AddRange(c.labels); n.blocks.AddRange(c.blocks); c.labels.Clear(); c.blocks.Clear(); o.Add(n); }
            foreach (var c in code)
            {
                var op = c.opcode; if ((op == OpCodes.Ldfld && Equals(c.operand, x.f)) || (x.getter != null && c.operand is MethodInfo q && q == x.getter)) { Pop(); First(c, OpCodes.Dup); Add(OpCodes.Stloc, own); o.Add(c); s.Add(1); looks++; continue; }
                if (op == OpCodes.Ldflda && Equals(c.operand, x.f)) Bad("its list is given away"); if (op == OpCodes.Stfld && Equals(c.operand, x.f)) { if (Pop() != 2) Bad("another list is put in"); Pop(); First(c, OpCodes.Stloc, tmp); Add(OpCodes.Dup); Add(OpCodes.Stloc, own); Add(OpCodes.Ldloc, tmp); o.Add(c); Add(OpCodes.Ldloc, own); Add(OpCodes.Ldloc, tmp); Add(OpCodes.Call, Mine(nameof(Keep), x.e)); continue; }
                if (op == OpCodes.Newarr && Equals(c.operand, x.e) && !three && Next(code, c) is { } n1 && n1.opcode == OpCodes.Stfld && Equals(n1.operand, x.f)) { Pop(); First(c, OpCodes.Call, Mine(nameof(Make), x.e)); s.Add(2); continue; }
                if (op == OpCodes.Newobj && three && c.operand is ConstructorInfo k && k.DeclaringType == x.f.FieldType) { Pop(); Pop(); Pop(); First(c, OpCodes.Call, Mine(nameof(Make3), x.e)); s.Add(2); continue; }
                if (op == OpCodes.Ldelem_Ref) { Pop(); if (Pop() == 1) { First(c, OpCodes.Ldloc, own); Add(OpCodes.Call, Mine(nameof(Get), x.e)); } else o.Add(c); s.Add(0); continue; }
                if (op == OpCodes.Stelem_Ref) { if (Pop() == 1) Bad("its list is put into another one"); Pop(); if (Pop() == 1) { First(c, OpCodes.Ldloc, own); Add(OpCodes.Call, Mine(nameof(Set), x.e)); } else o.Add(c); continue; }
                if (op == OpCodes.Ldlen) { if (Pop() == 1) { First(c, OpCodes.Ldloc, own); Add(OpCodes.Call, Mine(nameof(Len), x.e)); } else o.Add(c); s.Add(0); continue; }
                if (three && c.operand is MethodInfo am && am.DeclaringType == x.f.FieldType && am.Name is "Get" or "Set" && three) { bool set = ((MethodInfo)c.operand).Name == "Set"; if (set) Pop(); Pop(); Pop(); Pop(); if (Pop() != 1) Bad("a list from elsewhere"); First(c, OpCodes.Ldloc, own); Add(OpCodes.Call, Mine(set ? nameof(Set3) : nameof(Get3), x.e)); if (!set) s.Add(0); continue; }
                if (op == OpCodes.Dup) { int v = s.Count > 0 ? s[s.Count - 1] : 0; s.Add(v); o.Add(c); continue; }
                if (c.IsStloc()) { int v = Pop(), at = Local(c); if (v == 1) held.Add(at); else if (held.Contains(at)) Bad("two things in one place"); o.Add(c); continue; }
                if (c.IsLdloc() && op != OpCodes.Ldloca && op != OpCodes.Ldloca_S) { s.Add(held.Contains(Local(c)) ? 1 : 0); o.Add(c); continue; }
                int pop = Pops(c); for (int i = 0; i < pop; i++) if (Pop() == 1) { if (op == OpCodes.Brfalse || op == OpCodes.Brfalse_S || op == OpCodes.Brtrue || op == OpCodes.Brtrue_S || op == OpCodes.Pop) continue; Bad("its list is given to " + c); } int push = Pushes(c); for (int i = 0; i < push; i++) s.Add(0); o.Add(c); if (op.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw) s.Clear();
            }
            return o;
        }
        static CodeInstruction Next(List<CodeInstruction> l, CodeInstruction c) { int i = l.IndexOf(c) + 1; return i < l.Count ? l[i] : null; }
        internal static int Local(CodeInstruction c) { var op = c.opcode; if (op == OpCodes.Ldloc_0 || op == OpCodes.Stloc_0) return 0; if (op == OpCodes.Ldloc_1 || op == OpCodes.Stloc_1) return 1; if (op == OpCodes.Ldloc_2 || op == OpCodes.Stloc_2) return 2; if (op == OpCodes.Ldloc_3 || op == OpCodes.Stloc_3) return 3; return c.operand is LocalBuilder b ? b.LocalIndex : Convert.ToInt32(c.operand); }
        internal static int Pops(CodeInstruction c)
        {
            if (c.operand is MethodBase m && (c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt || c.opcode == OpCodes.Newobj)) return m.GetParameters().Length + (m.IsStatic || c.opcode == OpCodes.Newobj ? 0 : 1); if (c.opcode == OpCodes.Ret) return 0;
            switch (c.opcode.StackBehaviourPop) { case StackBehaviour.Pop0: return 0; case StackBehaviour.Pop1: case StackBehaviour.Popi: case StackBehaviour.Popref: return 1; case StackBehaviour.Pop1_pop1: case StackBehaviour.Popi_pop1: case StackBehaviour.Popi_popi: case StackBehaviour.Popi_popi8: case StackBehaviour.Popi_popr4: case StackBehaviour.Popi_popr8: case StackBehaviour.Popref_pop1: case StackBehaviour.Popref_popi: return 2; case StackBehaviour.Varpop: throw new Exception("unknown " + c); default: return 3; }
        }
        internal static int Pushes(CodeInstruction c)
        {
            if (c.operand is MethodInfo m && (c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt)) return m.ReturnType == typeof(void) ? 0 : 1; if (c.opcode == OpCodes.Newobj) return 1; switch (c.opcode.StackBehaviourPush) { case StackBehaviour.Push0: return 0; case StackBehaviour.Push1_push1: return 2; default: return 1; }
        }

        // ---------------------------------------------------------------- mods that look into such a list themselves
        // Combat Extended: a shell from afar picks a zone, each as often as it has tiles. It gets those entries that aren't empty, in the same order
        public static Zone[] Zones(ZoneManager z) { var a = zonesOf(z); return a.Length != 0 || !Kept<Zone>.all.TryGetValue(z, out var r) ? a : r.All().ToArray(); } static readonly AccessTools.FieldRef<ZoneManager, Zone[]> zonesOf = AccessTools.FieldRefAccess<ZoneManager, Zone[]>("zoneGrid");
        static IEnumerable<CodeInstruction> ToZones(IEnumerable<CodeInstruction> code) { var f = AccessTools.Field(typeof(ZoneManager), "zoneGrid"); foreach (var c in code) { if (c.opcode == OpCodes.Ldfld && Equals(c.operand, f)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(EmptyTiles), nameof(Zones)); } yield return c; } }
        // Vanilla Gravship Expanded: the color of a vacuum barrier roof, 16 bytes for each tile of the map, nearly always the usual one. The list stays empty until another color is chosen
        static AccessTools.FieldRef<Color> usual; static Color Color_(List<Color> l, int i) => l.Count == 0 && usual != null ? usual() : l[i];
        static void SetColor(List<Color> l, int i, Color c) { if (l.Count == 0 && usual != null) { var u = usual(); if (c.r == u.r && c.g == u.g && c.b == u.b && c.a == u.a) return; int n = 0; foreach (var m in Verse.Find.Maps) foreach (var k in m.components) if (colors != null && ReferenceEquals(colors.DeclaringType == k.GetType() ? colors.GetValue(k) : null, l)) n = m.cellIndices.NumGridCells; if (n == 0) n = i + 1; System.Runtime.InteropServices.CollectionsMarshal.SetCount(l, n); System.Runtime.InteropServices.CollectionsMarshal.AsSpan(l).Fill(u); } l[i] = c; }
        static void Room(List<Color> l, int n) { if (l.Count > 0) l.Capacity = n; } static FieldInfo colors;
        static bool NoColors(MapComponent __instance, ref List<Color> __result) { if (__instance.map.cellIndices.NumGridCells < Big) return true; __result = new List<Color>(); return false; }
        static IEnumerable<CodeInstruction> ToColors(IEnumerable<CodeInstruction> code) { foreach (var c in code) { if (c.operand is MethodInfo m && m.DeclaringType == typeof(List<Color>)) { string n = m.Name switch { "get_Item" => nameof(Color_), "set_Item" => nameof(SetColor), "set_Capacity" => nameof(Room), _ => null }; if (n != null) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(EmptyTiles), n); } } yield return c; } }
        static void Outside(Harmony h, List<string> said)
        {
            try { var m = AccessTools.Method(AccessTools.TypeByName("CombatExtended.ShellingUtility"), "GetRandomPlayerHomeImpactCell"); if (m != null) h.Patch(m, transpiler: new HarmonyMethod(typeof(EmptyTiles), nameof(ToZones))); } catch (Exception e) { said.Add("Combat Extended: " + e.Message); }
            try
            {
                var t = AccessTools.TypeByName("VanillaGravshipExpanded.MaintenanceAndDeterioration_MapComponent"); var u = AccessTools.TypeByName("VanillaGravshipExpanded.VacBarrierRoofUtility"); if (t == null || u == null) return; colors = AccessTools.DeclaredField(t, "vacBarrierColorGrid"); var b = AccessTools.DeclaredField(u, "BaseColor"); var list = AccessTools.DeclaredMethod(t, "GetDefaultList"); var get = AccessTools.DeclaredMethod(u, "VacBarrierRoofColorAt"); var set = AccessTools.DeclaredMethod(u, "SetVacBarrierRoofColorAt"); var ex = AccessTools.DeclaredMethod(t, "ExposeData");
                if (colors?.FieldType != typeof(List<Color>) || b?.FieldType != typeof(Color) || list == null || get == null || set == null || ex == null) { said.Add("Vanilla Gravship Expanded looks different"); return; } usual = AccessTools.StaticFieldRefAccess<Color>(b); foreach (var m in new[] { get, set, ex }) h.Patch(m, transpiler: new HarmonyMethod(typeof(EmptyTiles), nameof(ToColors))); h.Patch(list, prefix: new HarmonyMethod(typeof(EmptyTiles), nameof(NoColors))); done.Add("vacuum barrier colors");
            }
            catch (Exception e) { said.Add("Vanilla Gravship Expanded: " + e.Message); }
        }
        public static string Report() => made == 0 ? "" : $"{made:N0} lists without room for empty tiles, {runs:N0} runs of 64 tiles in use: {Said}";
    }
}
