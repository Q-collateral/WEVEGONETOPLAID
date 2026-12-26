using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Plants that are more than a plant: with parts of their own (a glow, a countdown), of a kind of their own (the biome mods), or drawn anew in every picture. They go down with the others, all at
    // once; what is their own is done afterwards, in the order in which they came. That works as long as it is about nobody but the plant itself.
    public static class PlantsOwn
    {
        public static long came; internal static string note = "";
        // kinds of plants whose arrival does more than the game's, but only to themselves and the same for each of a kind; and parts whose arrival is about themselves
        static readonly HashSet<string> kindsKnown = new HashSet<string> { "BMT.BiomesPlant" };      // (its hours of growing and its pictures for this biome)
        static readonly HashSet<string> partsKnown = new HashSet<string> { "Verse.CompGlower", "RimWorld.CompSpawner", "Verse.CompHeatPusherPowered", "ReGrowthCore.CompLeavesSpawnerBase" };
        static readonly HashSet<string> partsBefore = new HashSet<string> { "BiomesCore.CompPlantProximityExplosive" };      // (only looks around when somebody is already playing on the map)
        internal sealed class Kind { public bool parts, says, live, ahead; public Func<Plant> make; public Action<Plant, Map, bool> rest; public Action<Plant, Plant> same; }
        static readonly Dictionary<ThingDef, Kind> kinds = new Dictionary<ThingDef, Kind>(); static readonly Dictionary<Type, Kind> classes = new Dictionary<Type, Kind>(); internal static void Forget() { kinds.Clear(); classes.Clear(); }

        // what is its own about this kind; null: it has to come one by one. (Everything else about it was found to be ordinary.)
        internal static Kind Of(ThingDef d, bool playing)
        {
            if (d.thingClass == typeof(Plant) && (d.comps == null || d.comps.Count == 0) && (d.drawerType == DrawerType.MapMeshOnly || d.drawerType == DrawerType.None)) return ordinary;
            if (!kinds.TryGetValue(d, out var k)) { try { k = Look(d); } catch (Exception e) { k = null; note = d.defName + ": " + (e.InnerException ?? e).Message; } kinds[d] = k; } return k != null && k.ahead && playing ? null : k;
        }
        static readonly Kind ordinary = new Kind();
        static Kind Look(ThingDef d)
        {
            var c = Class(d.thingClass); if (c == null) return null; var k = new Kind { make = c.make, rest = c.rest, same = c.same, live = d.drawerType != DrawerType.MapMeshOnly && d.drawerType != DrawerType.None }; if (d.comps == null) return k; foreach (var p in d.comps)
            {
                k.parts = true; var t = p?.compClass; if (t == null || !typeof(ThingComp).IsAssignableFrom(t)) return null; var m = AccessTools.Method(t, nameof(ThingComp.PostSpawnSetup), new[] { typeof(bool) }); if (m.DeclaringType == typeof(ThingComp)) continue; string n = m.DeclaringType.FullName;
                if (partsBefore.Contains(n)) k.ahead = true; else if (!partsKnown.Contains(n)) { note = d.defName + " has a part " + t.FullName; return null; } k.says = true; if (n == "BiomesCore.CompPlantProximityExplosive" && !Early(m)) return null; if (Optimizations.OthersPatch(m)) { note = "another mod changes " + n; return null; }
            }
            return k;
        }
        static bool Early(MethodInfo m) => PatchProcessor.GetOriginalInstructions(m).Take(12).Any(i => i.operand is MethodInfo q && q.Name == "get_ProgramState");
        static Kind Class(Type t)
        {
            if (t == typeof(Plant)) return new Kind(); if (classes.TryGetValue(t, out var k)) return k; classes[t] = null; if (!typeof(Plant).IsAssignableFrom(t) || t.IsAbstract) return null; if (t.GetInterfaces().Except(typeof(Plant).GetInterfaces()).Any()) { note = t.FullName + " is more than a plant"; return null; }
            var own = new List<Type>(); for (var b = t; b != typeof(Plant); b = b.BaseType) own.Add(b); var spawn = new List<MethodInfo>(); foreach (var b in own)
            {
                foreach (var m in b.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) switch (m.Name) { case "SpawnSetup": spawn.Add(m); break; case "PostMake": case "PostPostMake": case "InitializeComps": case "set_Growth": case "set_Age": case "set_Position": case "set_HitPoints": case "get_MaxHitPoints": case "get_TickerType": case "CheckMakeLeafless": case "DirtyMapMesh": note = t.FullName + " has its own " + m.Name; return null; }
                foreach (var c in b.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) if (c.GetParameters().Length == 0 && Optimizations.OthersPatch(c)) return null;
            }
            k = new Kind { make = Maker(t) }; if (spawn.Count > 0)
            {
                if (spawn.Count > 1 || !kindsKnown.Contains(spawn[0].DeclaringType.FullName) || Optimizations.OthersPatch(spawn[0])) { note = spawn[0].DeclaringType.FullName + " does something of its own when it comes"; return null; }
                bases = 0; var stub = AccessTools.Method(typeof(PlantsOwn), nameof(Rest)); Harmony.ReversePatch(spawn[0], new HarmonyMethod(stub), AccessTools.Method(typeof(PlantsOwn), nameof(WithoutBase))); if (bases != 1) { note = spawn[0].DeclaringType.FullName + ": this version isn't known"; return null; } k.rest = Rest; k.same = Copier(spawn[0].DeclaringType);
            }
            return classes[t] = k;
        }
        static Func<Plant> Maker(Type t) { var d = new DynamicMethod("plant", typeof(Plant), Type.EmptyTypes, typeof(PlantsOwn).Module, true); var g = d.GetILGenerator(); g.Emit(OpCodes.Newobj, t.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null)); g.Emit(OpCodes.Ret); return (Func<Plant>)d.CreateDelegate(typeof(Func<Plant>)); }
        // everything this class keeps about a plant, from one to another
        static Action<Plant, Plant> Copier(Type t) { var d = new DynamicMethod("same", typeof(void), new[] { typeof(Plant), typeof(Plant) }, typeof(PlantsOwn).Module, true); var g = d.GetILGenerator(); foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) { g.Emit(OpCodes.Ldarg_1); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Ldfld, f); g.Emit(OpCodes.Stfld, f); } g.Emit(OpCodes.Ret); return (Action<Plant, Plant>)d.CreateDelegate(typeof(Action<Plant, Plant>)); }
        // its arrival without the part that every plant has
        static int bases; [MethodImpl(MethodImplOptions.NoInlining)] static void Rest(Plant p, Map m, bool again) => throw new NotImplementedException();
        static IEnumerable<CodeInstruction> WithoutBase(IEnumerable<CodeInstruction> code) { foreach (var c in code) { if ((c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt) && c.operand is MethodInfo m && m.Name == "SpawnSetup") { bases++; yield return new CodeInstruction(OpCodes.Pop) { labels = c.labels, blocks = c.blocks }; yield return new CodeInstruction(OpCodes.Pop); yield return new CodeInstruction(OpCodes.Pop); } else yield return c; } }

        // what is their own, one after the other
        internal static void Say(Map m, List<Thing> all, int from, int n, ushort[] kind, Kind[] of)
        {
            var first = new Plant[of.Length]; for (int q = 0; q < n; q++)
            {
                var k = of[kind[q]]; if (ReferenceEquals(k, ordinary)) continue; var t = (Plant)all[from + q]; came++; if (k.live) m.dynamicDrawManager.RegisterDrawable(t); if (k.says) { var l = t.AllComps; for (int i = 0; i < l.Count; i++) l[i].PostSpawnSetup(false); }
                if (k.rest != null) { if (first[kind[q]] is { } f) k.same(f, t); else { k.rest(t, m, false); first[kind[q]] = t; } }
            }
        }
        internal static bool Any(Kind[] of) { foreach (var k in of) if (k != null && !ReferenceEquals(k, ordinary)) return true; return false; }
    }
}
