using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // "Every thing of type X on the map" without walking all of them. ListerThings.GetThingsOfType<T>() goes through
    // the map's whole thing list (725,000 things on your map) and keeps the ones of that type. Some callers do that
    // every few frames. Here the matching things are kept per map, per list and per type, and worked out again from the
    // same game list only after a thing of that type was added to or removed from the map's lists. The set of things
    // is always the same as the game's. Their order can differ, because the game reorders its list when things are
    // removed, so this is only used by callers that just look for any match (marked below).
    public static class ThingTypeIndex
    {
        sealed class Entry
        {
            public ThingRequestGroup group; public Type type; public bool dirty = true; public long epoch;
            public readonly List<Thing> things = new List<Thing>(); public object typed;
        }
        static readonly ConditionalWeakTable<ListerThings, List<Entry>> byLister = new ConditionalWeakTable<ListerThings, List<Entry>>();
        static long epoch;
        public static long hits, rebuilds;
        static bool OnMain => System.Threading.Thread.CurrentThread.ManagedThreadId == SpeedCaches.mainThread;

        // map generation removes things in bulk without ListerThings.Remove (MapGenBulkDespawn): forget everything
        public static void InvalidateAll() => epoch++;

        static Entry EntryFor(ListerThings l, ThingRequestGroup g, Type t)
        {
            var list = byLister.GetOrCreateValue(l);
            for (int i = 0; i < list.Count; i++) if (list[i].group == g && list[i].type == t) return list[i];
            var e = new Entry { group = g, type = t }; list.Add(e); return e;
        }

        // null: not on the main thread, use the game's own code
        public static List<Thing> Get(ListerThings l, ThingRequestGroup g, Type t)
        {
            if (l == null || !OnMain) return null;
            var e = EntryFor(l, g, t);
            if (e.dirty || e.epoch != epoch)
            {
                e.things.Clear(); e.typed = null;
                var src = l.ThingsInGroup(g);
                for (int i = 0; i < src.Count; i++) { var th = src[i]; if (t.IsInstanceOfType(th)) e.things.Add(th); }
                e.dirty = false; e.epoch = epoch; rebuilds++;
            }
            else hits++;
            return e.things;
        }

        public static List<T> OfTypeList<T>(ListerThings l) where T : Thing
        {
            var things = Get(l, ThingRequestGroup.Everything, typeof(T));
            if (things == null) { var r = new List<T>(); foreach (var x in l.GetThingsOfType<T>()) r.Add(x); return r; }
            var e = EntryFor(l, ThingRequestGroup.Everything, typeof(T));
            if (!(e.typed is List<T> typed)) { typed = new List<T>(things.Count); foreach (var x in things) typed.Add((T)x); e.typed = typed; }
            return typed;
        }
        public static IEnumerable<T> OfTypeEnumerable<T>(ListerThings l) where T : Thing
        {
            if (l == null || !OnMain) return l.GetThingsOfType<T>();
            return OfTypeList<T>(l);
        }

        static void Touch(ListerThings l, Thing t)
        {
            UnspawnedPawnsMemo.Bump();
            if (t == null || l == null || !byLister.TryGetValue(l, out var list)) return;
            for (int i = 0; i < list.Count; i++) { var e = list[i]; if (!e.dirty && e.type.IsInstanceOfType(t)) e.dirty = true; }
        }

        [HarmonyPatch(typeof(ListerThings), nameof(ListerThings.Add))]
        static class Patch_Add { static void Postfix(ListerThings __instance, Thing __0) { Touch(__instance, __0); Benchmark.PawnStates.ListChanged(__instance, __0, false); } }
        [HarmonyPatch(typeof(ListerThings), nameof(ListerThings.Remove))]
        static class Patch_Remove { static void Postfix(ListerThings __instance, Thing __0) { Touch(__instance, __0); Benchmark.PawnStates.ListChanged(__instance, __0, true); } }
        [HarmonyPatch(typeof(ListerThings), nameof(ListerThings.Clear))]
        static class Patch_Clear
        {
            static void Postfix(ListerThings __instance)
            {
                UnspawnedPawnsMemo.Bump(); Benchmark.PawnStates.held++;
                if (byLister.TryGetValue(__instance, out var list)) foreach (var e in list) e.dirty = true;
            }
        }

        // Callers that only ask "is there any": the boredom and recreation alerts look for a bookcase with books in it
        // (JoyUtility.CheckForReadingRecreation). 31 ms of every second on your map on 19 Dec.
        [HarmonyPatch(typeof(JoyUtility), "CheckForReadingRecreation")]
        static class Patch_Reading
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => ReplaceGetThingsOfType(code);
        }

        internal static int replaced;
        public static IEnumerable<CodeInstruction> ReplaceGetThingsOfType(IEnumerable<CodeInstruction> code)
        {
            foreach (var c in code)
            {
                if (c.operand is MethodInfo mi && mi.Name == nameof(ListerThings.GetThingsOfType) && mi.DeclaringType == typeof(ListerThings)
                    && mi.IsGenericMethod && mi.GetParameters().Length == 0)
                {
                    var t = mi.GetGenericArguments()[0];
                    MethodInfo rep = null;
                    if (mi.ReturnType == typeof(List<>).MakeGenericType(t)) rep = AccessTools.Method(typeof(ThingTypeIndex), nameof(OfTypeList)).MakeGenericMethod(t);
                    else if (mi.ReturnType == typeof(IEnumerable<>).MakeGenericType(t)) rep = AccessTools.Method(typeof(ThingTypeIndex), nameof(OfTypeEnumerable)).MakeGenericMethod(t);
                    if (rep != null)
                    {
                        var r = new CodeInstruction(OpCodes.Call, rep); r.labels.AddRange(c.labels); r.blocks.AddRange(c.blocks);
                        replaced++; yield return r; continue;
                    }
                }
                yield return c;
            }
        }
    }

    // Pawns held in containers on the map (MapPawns.AllPawnsUnspawned) are found by opening every container on the
    // map: 575 crates, 309 caskets, shelves and pawns' inventories on yours, ~3.7 ms each time. Alerts and other code ask
    // several times in a row. Here the answer is reused while nothing could have changed it: the same tick and frame,
    // and no thing added to or taken out of any container, spawned, despawned, killed or brought back since.
    public static class UnspawnedPawnsMemo
    {
        sealed class Memo { public List<Pawn> list; public Pawn[] copy; public long epoch; public int tick, frame, held = -1, run = -1; public Pawn[] check; }
        static readonly ConditionalWeakTable<MapPawns, Memo> memos = new ConditionalWeakTable<MapPawns, Memo>();
        static long epoch;
        public static long hits, misses;
        public static void Bump() => epoch++;
        static bool OnMain => System.Threading.Thread.CurrentThread.ManagedThreadId == SpeedCaches.mainThread;

        [HarmonyPatch(typeof(MapPawns), nameof(MapPawns.AllPawnsUnspawned), MethodType.Getter)]
        static class Patch_Get
        {
            [HarmonyPriority(Priority.First)]
            static bool Prefix(MapPawns __instance, ref List<Pawn> __result, out bool __state)
            {
                __state = false;
                if (!OnMain || Current.Game == null) return true;
                int tick = Find.TickManager?.TicksGame ?? -1, frame = UnityEngine.Time.frameCount;
                bool found = memos.TryGetValue(__instance, out var m), kept = found && Benchmark.PawnStates.On && !Benchmark.PawnStates.heldOff && m.held == Benchmark.PawnStates.held && m.run == Benchmark.PawnStates.run; if (Benchmark.PawnStates.On) Benchmark.PawnStates.heldAsked++;
                if (found) m.check = null;
                if (found && (kept || m.epoch == epoch && m.tick == tick && m.frame == frame) && m.list != null && m.list.Count == m.copy.Length)
                {
                    bool same = true;
                    for (int i = 0; i < m.copy.Length; i++) if (!ReferenceEquals(m.list[i], m.copy[i])) { same = false; break; }
                    if (same && kept && ((Benchmark.PawnStates.heldAsked & 63) == 1 || Benchmark.PawnStates.Every)) { m.check = m.copy; same = false; }      // looked for once more, to compare
                    if (same) { __result = m.list; hits++; return false; }
                }
                __state = true; misses++;
                return true;
            }
            [HarmonyPriority(Priority.Last)]
            static void Postfix(MapPawns __instance, List<Pawn> __result, bool __state)
            {
                if (!__state || __result == null) return;
                var m = memos.GetOrCreateValue(__instance);
                if (m.check != null) { bool ok = m.check.Length == __result.Count; for (int i = 0; ok && i < m.check.Length; i++) ok = ReferenceEquals(m.check[i], __result[i]); Benchmark.PawnStates.JudgeHeld(ok, $"{m.check.Length} kept, {__result.Count} found"); m.check = null; } else if (Benchmark.PawnStates.On) Benchmark.PawnStates.heldMade++;
                m.held = Benchmark.PawnStates.held; m.run = Benchmark.PawnStates.run;
                m.list = __result; m.copy = __result.ToArray(); m.epoch = epoch;
                m.tick = Find.TickManager?.TicksGame ?? -1; m.frame = UnityEngine.Time.frameCount;
            }
        }

        [HarmonyPatch]
        static class Patch_Changes
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (var n in new[] { "NotifyAdded", "NotifyRemoved", "NotifyAddedAndMergedWith" })
                {
                    var m = AccessTools.Method(typeof(ThingOwner), n); if (m != null) yield return m;
                }
                var kill = AccessTools.Method(typeof(Pawn), nameof(Pawn.Kill)); if (kill != null) yield return kill;
                var res = AccessTools.Method(typeof(Pawn_HealthTracker), "Notify_Resurrected"); if (res != null) yield return res;
                var spawn = AccessTools.Method(typeof(Thing), nameof(Thing.SpawnSetup)); if (spawn != null) yield return spawn;
                var despawn = AccessTools.Method(typeof(Thing), nameof(Thing.DeSpawn)); if (despawn != null) yield return despawn;
            }
            static void Prefix() => epoch++;
            static void Postfix() => epoch++;
        }
    }
}
