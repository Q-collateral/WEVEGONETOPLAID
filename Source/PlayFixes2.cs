using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    static class ListVersion<T>
    {
        public static readonly AccessTools.FieldRef<List<T>, int> Of = AccessTools.FieldRefAccess<List<T>, int>("_version");
    }

    // ------------------------------------------------------------------------------------------------------------
    // Visual effects (sleep "Zzz", steam puffs, dust): every tick each fleck system copies every fleck out of its list,
    // updates the copy and copies it back. Flecks are large structs, so the copying was 2.2% of tick time on the
    // benchmark map. Here each fleck is updated where it lies in the list. If an update adds a fleck and the list grows
    // into a new array, the updated value is copied across, as the game's write-back would. Same flecks, same values.
    [HarmonyPatch(typeof(FleckManager), nameof(FleckManager.FleckManagerTick))]
    public static class FleckTickInPlace
    {
        public static int systems; public static string problem;
        static readonly Dictionary<Type, Action<FleckSystem>> tickers = new Dictionary<Type, Action<FleckSystem>>();

        // FleckManagerTick: foreach (system in systems.Values) system.Tick();  ->  TickOne(system)
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var tick = AccessTools.Method(typeof(FleckSystem), nameof(FleckSystem.Tick));
            int n = 0;
            foreach (var ci in code)
            {
                if (ci.opcode == OpCodes.Callvirt && Equals(ci.operand, tick)) { ci.opcode = OpCodes.Call; ci.operand = AccessTools.Method(typeof(FleckTickInPlace), nameof(TickOne)); n++; }
                yield return ci;
            }
            if (n != 1) Log.Warning("[Gone to Plaid] FleckManagerTick looks different in this game version; left unchanged.");
        }

        public static void TickOne(FleckSystem s)
        {
            if (!(PlaidMod.Settings?.speedFleckInPlace ?? true)) { s.Tick(); return; }
            var t = s.GetType();
            Action<FleckSystem> f;
            lock (tickers)
            {
                if (!tickers.TryGetValue(t, out f))
                {
                    f = Make(t);
                    tickers[t] = f;
                }
            }
            if (f != null) f(s); else s.Tick();
        }

        // the in-place ticker for a FleckSystemBase<T> whose Tick is the base class's own
        static Action<FleckSystem> Make(Type t)
        {
            try
            {
                var b = t;
                while (b != null && !(b.IsGenericType && b.GetGenericTypeDefinition() == typeof(FleckSystemBase<>))) b = b.BaseType;
                if (b == null) return null;
                var tickDecl = t.GetMethod("Tick", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null)?.DeclaringType;
                if (tickDecl != b) return null;   // a system with its own Tick keeps it
                var helper = typeof(FleckTicker<>).MakeGenericType(b.GetGenericArguments()[0]);
                var m = helper.GetMethod("Tick", BindingFlags.Static | BindingFlags.Public);
                systems++;
                return (Action<FleckSystem>)Delegate.CreateDelegate(typeof(Action<FleckSystem>), m);
            }
            catch (Exception e) { problem = t.Name + ": " + e.Message; return null; }
        }
    }

    public static class FleckTicker<T> where T : struct, IFleck
    {
        static readonly AccessTools.FieldRef<FleckSystemBase<T>, List<T>> data = AccessTools.FieldRefAccess<FleckSystemBase<T>, List<T>>("dataGametime");
        static readonly AccessTools.FieldRef<FleckSystemBase<T>, List<int>> removeIdx = AccessTools.FieldRefAccess<FleckSystemBase<T>, List<int>>("tmpRemoveIndices");
        static readonly AccessTools.FieldRef<List<T>, T[]> items = AccessTools.FieldRefAccess<List<T>, T[]>("_items");
        static readonly Action<List<T>, List<int>> removeBatch =
            AccessTools.MethodDelegate<Action<List<T>, List<int>>>(AccessTools.Method(typeof(GenCollection), nameof(GenCollection.RemoveBatchUnordered)).MakeGenericMethod(typeof(T)));

        // what FleckSystemBase<T>.Tick does, with each fleck updated where it lies
        public static void Tick(FleckSystem sys)
        {
            var me = (FleckSystemBase<T>)sys;
            var list = data(me); var rm = removeIdx(me);
            var map = me.parent.parent;
            try
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var arr = items(list);
                    ref T f = ref arr[i];
                    if (f.TimeInterval(0.016666668f, map)) rm.Add(i);
                    else
                    {
                        var now = items(list);
                        if (!ReferenceEquals(now, arr)) now[i] = f;
                    }
                }
                removeBatch(list, rm);
            }
            finally { rm.Clear(); }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Making a visual effect (smoke from every fire, dust, puffs): the game makes the fleck in a local, sets it up,
    // and adds it to its list, and the list's Add copies the large struct twice more (6% of the frame with a 240x240
    // fire). Here the list is made one longer, the new slot (empty, as a new fleck starts) is set up where it lies, the
    // same way and with the same random numbers. The list grows exactly as Add would grow it. If setting up fails, the
    // slot is taken off again, so the list is left as the game would leave it.
    public static class FleckCreateInPlace
    {
        public static long thrown, statics; public static string notUsed;
        static bool Shape(MethodBase m)
        {
            try
            {
                var il = PatchProcessor.GetOriginalInstructions(m);
                var calls = il.Where(c => c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt).Select(c => (c.operand as MethodBase)?.Name).ToList();
                bool ok = calls.SequenceEqual(new[] { "CreateInstance", "Setup", "Add", "Add" })
                    && il.Count(c => c.opcode == OpCodes.Ldfld && (c.operand as FieldInfo)?.Name == "realTime") == 1;
                if (!ok) notUsed = "the game's CreateFleck is not the one this was written for";
                return ok;
            }
            catch (Exception e) { notUsed = e.Message; return false; }
        }

        static void InPlace<T>(List<T> list, ref FleckCreationData data) where T : struct, IFleck
        {
            int n = list.Count;
            System.Runtime.InteropServices.CollectionsMarshal.SetCount(list, n + 1);
            ref T slot = ref System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list)[n];
            slot = default;
            try { slot.Setup(data); }
            catch { System.Runtime.InteropServices.CollectionsMarshal.SetCount(list, n); throw; }
        }

        [HarmonyPatch]
        static class Thrown
        {
            static readonly AccessTools.FieldRef<FleckSystemBase<FleckThrown>, List<FleckThrown>> real = AccessTools.FieldRefAccess<FleckSystemBase<FleckThrown>, List<FleckThrown>>("dataRealtime");
            static readonly AccessTools.FieldRef<FleckSystemBase<FleckThrown>, List<FleckThrown>> game = AccessTools.FieldRefAccess<FleckSystemBase<FleckThrown>, List<FleckThrown>>("dataGametime");
            static MethodBase TargetMethod() => AccessTools.Method(typeof(FleckSystemBase<FleckThrown>), nameof(FleckSystemBase<FleckThrown>.CreateFleck));
            static bool Prepare(MethodBase original) => PlaidMod.Settings.speedFleckCreate && (original == null || Shape(original));
            static bool Prefix(FleckSystemBase<FleckThrown> __instance, ref FleckCreationData creationData)
            {
                InPlace(creationData.def.realTime ? real(__instance) : game(__instance), ref creationData);
                thrown++;
                return false;
            }
        }

        [HarmonyPatch]
        static class Static
        {
            static readonly AccessTools.FieldRef<FleckSystemBase<FleckStatic>, List<FleckStatic>> real = AccessTools.FieldRefAccess<FleckSystemBase<FleckStatic>, List<FleckStatic>>("dataRealtime");
            static readonly AccessTools.FieldRef<FleckSystemBase<FleckStatic>, List<FleckStatic>> game = AccessTools.FieldRefAccess<FleckSystemBase<FleckStatic>, List<FleckStatic>>("dataGametime");
            static MethodBase TargetMethod() => AccessTools.Method(typeof(FleckSystemBase<FleckStatic>), nameof(FleckSystemBase<FleckStatic>.CreateFleck));
            static bool Prepare(MethodBase original) => PlaidMod.Settings.speedFleckCreate && (original == null || Shape(original));
            static bool Prefix(FleckSystemBase<FleckStatic> __instance, ref FleckCreationData creationData)
            {
                InPlace(creationData.def.realTime ? real(__instance) : game(__instance), ref creationData);
                statics++;
                return false;
            }
        }

        public static string Describe() => notUsed != null ? "visual effects made the game's way (" + notUsed + ")" : $"visual effects set up in place: {thrown:N0} thrown, {statics:N0} static";
    }

    // ------------------------------------------------------------------------------------------------------------
    // Water freezing (Odyssey): every tick ~600 cells of a 1000x1000 map are checked; for each, the game works out the
    // cell's temperature and room before it looks at whether the ground is water that can freeze at all, so dry land
    // pays for a temperature lookup it never uses (4.4% of tick time). Here a cell whose ground can never freeze returns
    // at once; the game would have returned for it too, before doing anything else.
    [HarmonyPatch(typeof(FreezeManager), "DoWaterFreezing")]
    static class WaterFreezeFirstCheck
    {
        static readonly AccessTools.FieldRef<FreezeManager, Map> mapOf = AccessTools.FieldRefAccess<FreezeManager, Map>("map");
        public static long skipped;
        static bool Prefix(FreezeManager __instance, IntVec3 c)
        {
            if (!(PlaidMod.Settings?.speedWaterFreeze ?? true)) return true;
            if (FreezeManager.CanEverFreeze(c, mapOf(__instance))) return true;
            skipped++;
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // The think tree's "random order, then by priority" node (ThinkNode_PrioritySorter) builds its working list by
    // inserting each option at a random place, then removes them as it tries them. For these short lists the list's
    // own Insert/RemoveAt go through Array.Copy, whose fixed cost dominates (3.8% of tick time). Here short lists are
    // shifted with a plain loop. The same random numbers are drawn and the list ends up in the same order.
    [HarmonyPatch(typeof(ThinkNode_PrioritySorter), nameof(ThinkNode_PrioritySorter.TryIssueJobPackage))]
    static class PrioritySorterShortLists
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var ins = AccessTools.Method(typeof(List<ThinkNode>), nameof(List<ThinkNode>.Insert));
            var rem = AccessTools.Method(typeof(List<ThinkNode>), nameof(List<ThinkNode>.RemoveAt));
            int n = 0;
            foreach (var ci in code)
            {
                if (ci.opcode == OpCodes.Callvirt && Equals(ci.operand, ins)) { ci.opcode = OpCodes.Call; ci.operand = AccessTools.Method(typeof(PrioritySorterShortLists), nameof(Insert)); n++; }
                else if (ci.opcode == OpCodes.Callvirt && Equals(ci.operand, rem)) { ci.opcode = OpCodes.Call; ci.operand = AccessTools.Method(typeof(PrioritySorterShortLists), nameof(RemoveAt)); n++; }
                yield return ci;
            }
            if (n != 2) Log.Warning("[Gone to Plaid] ThinkNode_PrioritySorter looks different in this game version (" + n + " list calls changed).");
        }

        public static void Insert(List<ThinkNode> l, int index, ThinkNode node)
        {
            int c = l.Count;
            if ((uint)index > (uint)c || c >= 32) { l.Insert(index, node); return; }
            l.Add(node);
            var s = CollectionsMarshal.AsSpan(l);
            for (int k = c; k > index; k--) s[k] = s[k - 1];
            s[index] = node;
        }

        public static void RemoveAt(List<ThinkNode> l, int index)
        {
            int c = l.Count;
            if ((uint)index >= (uint)c || c > 32) { l.RemoveAt(index); return; }
            var s = CollectionsMarshal.AsSpan(l);
            for (int k = index; k < c - 1; k++) s[k] = s[k + 1];
            l.RemoveAt(c - 1);
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // The wind update asks every wind source on the map for its CompWindSource each tick. GetComp takes a lock for
    // that (a copy of the type check the runtime folded into it), 1.6% of tick time. Here the comp is found the way
    // GetComp finds it, the first comp of that type, without the lock.
    [HarmonyPatch(typeof(WindManager), nameof(WindManager.WindManagerTick))]
    static class WindSourcesNoLock
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var mine = AccessTools.Method(typeof(WindSourcesNoLock), nameof(WindComp));
            int n = 0;
            foreach (var ci in code)
            {
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is MethodInfo mi && mi.Name == "TryGetComp" && mi.IsGenericMethod
                    && mi.GetGenericArguments()[0] == typeof(CompWindSource) && mi.GetParameters().Length == 1)
                { ci.opcode = OpCodes.Call; ci.operand = mine; n++; }
                yield return ci;
            }
            if (n == 0) Log.Warning("[Gone to Plaid] WindManagerTick looks different in this game version; left unchanged.");
        }

        public static CompWindSource WindComp(Thing t)
        {
            if (!(t is ThingWithComps twc)) return null;
            var comps = twc.AllComps;
            for (int i = 0; i < comps.Count; i++) if (comps[i] is CompWindSource w) return w;
            return null;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Every tick the world copies its list of world objects (settlements, sites, caravans) before ticking them, so
    // objects added or removed while ticking don't upset the loop (1.3% of tick time on a 30% world). Here the copy is
    // kept and only made again when the list changed since (its change counter), or when anything else touched the copy.
    [HarmonyPatch(typeof(WorldObjectsHolder), nameof(WorldObjectsHolder.WorldObjectsHolderTick))]
    static class WorldObjectsKeepCopy
    {
        static List<WorldObject> lastSrc; static int lastSrcVer, lastSrcCount, lastTmpVer;
        internal static void Forget() { lastSrc = null; }
        public static long reused, copied;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var clear = AccessTools.Method(typeof(List<WorldObject>), nameof(List<WorldObject>.Clear));
            var addRange = AccessTools.Method(typeof(List<WorldObject>), nameof(List<WorldObject>.AddRange));
            var tmp = AccessTools.Field(typeof(WorldObjectsHolder), "tmpWorldObjects");
            var list = code.ToList();
            int c = -1, a = -1;
            for (int i = 0; i + 1 < list.Count; i++)
            {
                if (c < 0 && list[i].LoadsField(tmp) && list[i + 1].Calls(clear)) c = i + 1;
                if (a < 0 && list[i].Calls(addRange)) a = i;
            }
            if (c < 0 || a < 0 || a < c) { Log.Warning("[Gone to Plaid] WorldObjectsHolderTick looks different in this game version; left unchanged."); return list; }
            list[c] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(WorldObjectsKeepCopy), nameof(NoClear))).MoveLabelsFrom(list[c]).MoveBlocksFrom(list[c]);
            list[a] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(WorldObjectsKeepCopy), nameof(Refill))).MoveLabelsFrom(list[a]).MoveBlocksFrom(list[a]);
            return list;
        }

        public static void NoClear(List<WorldObject> tmp) { }

        public static void Refill(List<WorldObject> tmp, IEnumerable<WorldObject> srcE)
        {
            var src = srcE as List<WorldObject>;
            if (src == null || !(PlaidMod.Settings?.speedWorldObjects ?? true))
            {
                tmp.Clear(); tmp.AddRange(srcE); lastSrc = null; return;
            }
            var ver = ListVersion<WorldObject>.Of;
            if (ReferenceEquals(src, lastSrc) && ver(src) == lastSrcVer && src.Count == lastSrcCount && ver(tmp) == lastTmpVer && tmp.Count == src.Count) { reused++; return; }
            tmp.Clear(); tmp.AddRange(src);
            lastSrc = src; lastSrcVer = ver(src); lastSrcCount = src.Count; lastTmpVer = ver(tmp); copied++;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Wild plant choices for a cell: the game clears a working list and copies the biome's whole wild plant list plus
    // the map features' extra plants into it, for every cell it considers (about 4 s of a 1000x1000 map, and again
    // while plants spread during play). Here the working list is only refilled when one of those two lists, or the
    // biome at the cell, is different from the last time (or anything else touched the working list). Same plants,
    // same order.
    [HarmonyPatch(typeof(WildPlantSpawner), "CalculatePlantsWhichCanGrowAt")]
    static class WildPlantListReuse
    {
        [ThreadStatic] static List<ThingDef> pendingBiome;
        [ThreadStatic] static List<ThingDef> lastBiome, lastMut;
        [ThreadStatic] static int lastBiomeVer, lastMutVer, lastTmpVer, lastCount;
        public static long reused, filled;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var tmp = AccessTools.Field(typeof(WildPlantSpawner), "tmpWildPlants");
            var clear = AccessTools.Method(typeof(List<ThingDef>), nameof(List<ThingDef>.Clear));
            var addRange = AccessTools.Method(typeof(List<ThingDef>), nameof(List<ThingDef>.AddRange));
            var list = code.ToList();
            int c = -1; var adds = new List<int>();
            for (int i = 0; i < list.Count; i++)
            {
                if (c < 0 && i + 1 < list.Count && list[i].LoadsField(tmp) && list[i + 1].Calls(clear)) c = i + 1;
                if (c >= 0 && list[i].Calls(addRange)) adds.Add(i);
            }
            if (c < 0 || adds.Count != 2)
            {
                Log.Warning("[Gone to Plaid] WildPlantSpawner.CalculatePlantsWhichCanGrowAt looks different in this game version; left unchanged.");
                return list;
            }
            list[c] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(WildPlantListReuse), nameof(NoClear))).MoveLabelsFrom(list[c]).MoveBlocksFrom(list[c]);
            list[adds[0]] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(WildPlantListReuse), nameof(Biome))).MoveLabelsFrom(list[adds[0]]).MoveBlocksFrom(list[adds[0]]);
            list[adds[1]] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(WildPlantListReuse), nameof(Mutators))).MoveLabelsFrom(list[adds[1]]).MoveBlocksFrom(list[adds[1]]);
            return list;
        }

        public static void NoClear(List<ThingDef> tmp) { }
        public static void Biome(List<ThingDef> tmp, IEnumerable<ThingDef> src) => pendingBiome = src as List<ThingDef> ?? (src == null ? null : new List<ThingDef>(src));

        public static void Mutators(List<ThingDef> tmp, IEnumerable<ThingDef> srcE)
        {
            var biome = pendingBiome; pendingBiome = null;
            var mut = srcE as List<ThingDef>;
            var ver = ListVersion<ThingDef>.Of;
            bool on = PlaidMod.Settings?.speedWildPlantLists ?? true;
            if (on && biome != null && (mut != null || srcE == null) && ReferenceEquals(biome, lastBiome) && ReferenceEquals(mut, lastMut)
                && ver(biome) == lastBiomeVer && (mut == null || ver(mut) == lastMutVer) && ver(tmp) == lastTmpVer && tmp.Count == lastCount)
            { reused++; return; }
            tmp.Clear();
            if (biome != null) tmp.AddRange(biome);
            if (srcE != null) tmp.AddRange(srcE);
            filled++;
            if (!on || biome == null || (mut == null && srcE != null)) { lastBiome = null; return; }
            lastBiome = biome; lastMut = mut; lastBiomeVer = ver(biome); lastMutVer = mut != null ? ver(mut) : 0; lastTmpVer = ver(tmp); lastCount = tmp.Count;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // ListerThings.Contains finds a thing in the lister's list of everything with Thing.Equals, which opens every thing
    // it passes. For a thing with an ID (all but a few kinds), Thing.Equals is only true for that same thing, so here
    // the references are compared instead. Region listers ask this every time a pawn steps into a new cell.
    [HarmonyPatch(typeof(ListerThings), nameof(ListerThings.Contains))]
    static class ListerContainsByReference
    {
        static bool Prefix(ListerThings __instance, Thing t, ref bool __result)
        {
            if (t == null || t.thingIDNumber < 0 || !(PlaidMod.Settings?.speedRegionContains ?? true)) return true;
            var all = __instance.AllThings;
            if (all == null) return true;
            int n = all.Count;
            if (n >= 256)
            {
                if (MapGenBulkDespawn.FastSearchOff) return true;
                __result = MapGenBulkDespawn.Find(all, t) >= 0;
                return false;
            }
            var s = CollectionsMarshal.AsSpan(all);
            for (int i = 0; i < s.Length; i++) if (ReferenceEquals(s[i], t)) { __result = true; return false; }
            __result = false;
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // When a pawn steps into the next cell, the game takes it out of the region lists around its old cell and puts it
    // into the ones around the new cell. Most steps stay inside the same region(s). Here, when the regions it would be
    // put into are exactly the ones it is listed in now, nothing is taken out or put back. The pawn is in the same
    // region lists as with the game's way; only its place inside those lists can differ (the game moves it to the end).
    // Anything that would make a difference (a different set of regions, an error part way) does the game's steps.
    public static class RegionStepSkip
    {
        [ThreadStatic] static Thing moving;
        [ThreadStatic] static bool deferred;
        [ThreadStatic] static List<Region> before, tmpA, tmpB;
        [ThreadStatic] static Map deferMap;
        public static long skipped, changed;
        static bool On => PlaidMod.Settings?.speedRegionSkip ?? true;

        [HarmonyPatch(typeof(Pawn_PathFollower), "TryEnterNextPathCell")]
        static class Patch_Step { static void Prefix() { } }   // makes its Position change a real call into the setter below

        [HarmonyPatch(typeof(Thing), nameof(Thing.Position), MethodType.Setter)]
        static class Patch_SetPosition
        {
            static void Prefix(Thing __instance, out Thing __state)
            {
                __state = moving;
                // a position change inside another one's deregister/register window is left entirely to the game
                moving = !deferred && On && __instance is Pawn && __instance.Spawned ? __instance : null;
            }
            static Exception Finalizer(Thing __instance, Thing __state, Exception __exception)
            {
                if (moving != null && ReferenceEquals(moving, __instance))
                {
                    if (deferred)
                    {
                        // the register step never ran: finish the game's deregister
                        try { foreach (var r in before) r.ListerThings.Remove(__instance); } catch { }
                        before.Clear();
                    }
                    deferred = false; deferMap = null;
                }
                moving = __state; if (__instance is Pawn p) Benchmark.PawnStates.Moved(p);
                return __exception;
            }
        }

        [HarmonyPatch(typeof(RegionListersUpdater), nameof(RegionListersUpdater.DeregisterInRegions))]
        static class Patch_Dereg
        {
            static bool Prefix(Thing thing, Map map)
            {
                if (deferred || thing == null || !ReferenceEquals(thing, moving)) return true;
                if (!ListerThings.EverListable(thing.def, ListerThingsUse.Region)) return true;
                tmpA ??= new List<Region>(); before ??= new List<Region>();
                RegionListersUpdater.GetTouchableRegions(thing, map, tmpA, true);
                before.Clear();
                for (int i = 0; i < tmpA.Count; i++) if (tmpA[i].ListerThings.Contains(thing)) before.Add(tmpA[i]);
                tmpA.Clear();
                deferred = true; deferMap = map;
                return false;
            }
        }

        [HarmonyPatch(typeof(RegionListersUpdater), nameof(RegionListersUpdater.RegisterInRegions))]
        static class Patch_Reg
        {
            static bool Prefix(Thing thing, Map map)
            {
                if (!deferred || !ReferenceEquals(thing, moving)) return true;
                deferred = false;
                tmpB ??= new List<Region>();
                RegionListersUpdater.GetTouchableRegions(thing, map, tmpB, false);
                bool same = tmpB.Count == before.Count;
                if (same) for (int i = 0; i < tmpB.Count && same; i++) same = before.Contains(tmpB[i]);
                tmpB.Clear();
                if (same && ReferenceEquals(map, deferMap)) { skipped++; before.Clear(); return false; }
                foreach (var r in before) r.ListerThings.Remove(thing);   // what the game's deregister did
                before.Clear();
                changed++;
                return true;                                              // and the game's register
            }
        }
    }
}
