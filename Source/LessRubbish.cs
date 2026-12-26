using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Fewer objects thrown away. Every clean-up of the game's memory stops everything for 15 to 25 ms, and one comes every 18 MB of new objects. A recording
    // shows who makes them while the big colony plays: two little helpers alone made 40% of what a tick leaves behind. They are only there to walk over a
    // rectangle's tiles and over a region's neighbours; here both walks are done without them. The same tiles and neighbours, in the same order.
    public static class LessRubbish
    {
        static bool Wanted => MapWork.Has(MapWork.Less) && PlaidMod.Settings.speedLessRubbish; public static long rects, neighbours, kept, noMusic;
        public static void Zero() => rects = neighbours = kept = noMusic = 0;

        // the pathfinder's changed rectangles, laid out as tiles before the game does it (it then finds none left)
        [HarmonyPatch(typeof(PathFinderMapData), nameof(PathFinderMapData.GatherData))]
        static class Patch_Rects
        {
            static bool Prepare() => PlaidMod.Settings.speedLessRubbish;
            [HarmonyPriority(Priority.Last)]
            static void Prefix(PathFinderMapData __instance, bool __runOriginal)
            {
                if (!__runOriginal || !Wanted || __instance.lastGatherTick == GenTicks.TicksGame) return; var l = __instance.cellRectDeltas; if (l.Count == 0) return; var set = __instance.cellDeltaSet; var list = __instance.cellDeltas; var size = __instance.map.Size; int w = size.x, h = size.z; rects += l.Count;
                foreach (var r in l) for (int z = r.minZ; z <= r.maxZ; z++) for (int x = r.minX; x <= r.maxX; x++) { if ((uint)x >= (uint)w || (uint)z >= (uint)h) continue; var c = new IntVec3(x, 0, z); if (set.Add(c)) list.Add(c); } l.Clear();
            }
        }

        // District.Neighbors
        static bool changed; static int looked = -1;
        static bool Changed() { int t = GenTicks.TicksGame / 2500; if (looked != t) { looked = t; changed = Optimizations.OthersPatch(AccessTools.PropertyGetter(typeof(Region), nameof(Region.Neighbors))) || Optimizations.OthersPatch(AccessTools.PropertyGetter(typeof(Region), nameof(Region.District))); } return changed; }
        [HarmonyPatch(typeof(District), nameof(District.Neighbors), MethodType.Getter)]
        static class Patch_Neighbours
        {
            static bool Prepare() => PlaidMod.Settings.speedLessRubbish;
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(District __instance, ref List<District> __result, bool __runOriginal)
            {
                if (!__runOriginal || !Wanted || Changed()) return true; if (__instance.regions.Count >= BigRooms.Big && DistrictFlood.On(__instance.Map) && BigRooms.Neighbours(__instance, out var kept)) { __result = kept; return false; } var set = __instance.uniqueNeighborsSet; var list = __instance.uniqueNeighbors; var regions = __instance.regions; set.Clear(); list.Clear(); neighbours++; District last = null;
                for (int i = 0; i < regions.Count; i++)
                {
                    var r = regions[i]; var links = r.links; for (int k = 0; k < links.Count; k++)
                    {
                        var two = links[k].regions; for (int j = 0; j < 2; j++) { var o = two[j]; if (o == null || ReferenceEquals(o, r) || !o.valid) continue; var d = o.District; if (ReferenceEquals(d, last) && d != null) continue; last = d; if (set.Add(d) && !ReferenceEquals(d, __instance)) list.Add(d); }
                    }
                }
                set.Clear(); __result = list; return false;
            }
        }

        // a colonist looking for somebody to talk to goes through the whole colony and makes an object for each; here it is the same one over and over (it isn't kept by anybody)
        static class Kept<T> where T : class, new() { static T it; public static T Get() { if (Environment.CurrentManagedThreadId != SpeedCaches.mainThread || !Wanted) return new T(); kept++; return it ??= new T(); } public static void Forget() => it = null; }
        static Action forget;
        [HarmonyPatch(typeof(Pawn_InteractionsTracker), nameof(Pawn_InteractionsTracker.TryInteractRandomly))]
        static class Patch_Talk
        {
            static bool Prepare() => PlaidMod.Settings.speedLessRubbish;
            [HarmonyPriority(Priority.Last)]
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); var at = l.Where(c => c.opcode == OpCodes.Newobj && c.operand is ConstructorInfo k && k.GetParameters().Length == 0 && k.DeclaringType.Name.Contains("DisplayClass") && k.DeclaringType.DeclaringType == typeof(Pawn_InteractionsTracker)).ToList(); if (at.Count != 1) return l;
                var t = typeof(Kept<>).MakeGenericType(((ConstructorInfo)at[0].operand).DeclaringType); at[0].opcode = OpCodes.Call; at[0].operand = t.GetMethod("Get"); forget = (Action)Delegate.CreateDelegate(typeof(Action), t.GetMethod("Forget")); return l;
            }
        }

        // is there music to hear? With no such instrument on the map there isn't
        [HarmonyPatch(typeof(ThoughtWorker_MusicalInstrumentListeningBase), "CurrentStateInternal")]
        static class Patch_Music
        {
            static bool Prepare() => PlaidMod.Settings.speedLessRubbish;
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(ThoughtWorker_MusicalInstrumentListeningBase __instance, Pawn p, ref ThoughtState __result, bool __runOriginal)
            {
                if (!__runOriginal || !Wanted || p == null || !p.Spawned) return true; var d = __instance.InstrumentDef; if (d == null || p.Map.listerThings.ThingsOfDef(d).Count > 0) return true; noMusic++; __result = false; return false;
            }
        }
        public static void Forget() { forget?.Invoke(); looked = -1; }
        public static string Report(long ticks) { double t = Math.Max(1, ticks); return $"fewer objects: changed rectangles {rects / t:0} a tick, districts' neighbours {neighbours / t:0.0} a tick, people looking for a talk {kept / t:0} a tick, no music on the map {noMusic / t:0.0} a tick"; }
    }

    // While playing, the game's memory is cleaned up every 18 MB of new objects, 15 to 25 ms each time. With a "window" the runtime is asked for more room first and
    // cleans up when that is used up. Nothing else changes: when a clean-up is due, the runtime does it in its own way, and then the next window is opened.
    public static class PlayWindow
    {
        public static int Override = -1; static bool open; static int allThen, fullThen, lastFull, still; public static long opened, usedUp, waited; static double openMs, most;
        public static void Zero() { opened = usedUp = waited = 0; openMs = most = 0; }
        public static int Size => Override >= 0 ? Override : PlaidMod.Settings?.gcPlayWindowMb ?? 0;
        // may a window be opened? Not while a big clean-up runs in the background: the runtime would wait for its end, for seconds
        static bool Quiet()
        {
            int full = GC.CollectionCount(2); if (full != lastFull) { lastFull = full; still = 0; } else still++; if (fullThen == full) return true;   // none since the last window was opened
            if (still < 30) return false; long done = Math.Max(GC.GetGCMemoryInfo(GCKind.Background).Index, GC.GetGCMemoryInfo(GCKind.FullBlocking).Index); return done > allThen || still > 6000;
        }
        // after every tick and every frame
        internal static void Step(int mb)
        {
            if (System.Runtime.GCSettings.LatencyMode == System.Runtime.GCLatencyMode.NoGCRegion) return; if (open) { open = false; usedUp++; } if (mb <= 0) return; if (!Quiet()) { waited++; return; }
            var w = System.Diagnostics.Stopwatch.StartNew(); try { open = GC.TryStartNoGCRegion((long)(mb + 32) << 20, 32L << 20, true); } catch { open = false; } double ms = w.Elapsed.TotalMilliseconds; openMs += ms; most = Math.Max(most, ms); if (open) opened++; allThen = GC.CollectionCount(0); fullThen = lastFull = GC.CollectionCount(2); still = 0;
        }
        public static void End() { if (!open) return; open = false; try { if (System.Runtime.GCSettings.LatencyMode == System.Runtime.GCLatencyMode.NoGCRegion) GC.EndNoGCRegion(); } catch { } }
        static void Look() { if (Current.ProgramState != ProgramState.Playing || LongEventHandler.AnyEventNowOrWaiting || GcTuning.Busy) return; Step(Size); }
        [HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))] static class Patch_Tick { [HarmonyPriority(Priority.Last)] static void Postfix() { if (open || Size > 0) Look(); } }
        [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))] static class Patch_Frame { [HarmonyPriority(Priority.Last)] static void Postfix() { if (open || Size > 0) Look(); } }
        public static string Report() => Size <= 0 ? "memory windows while playing: none" : $"memory windows of {Size} MB while playing: opened {opened} ({openMs / Math.Max(1, opened):0.00} ms each, longest {most:0.0}), used up {usedUp}, waited for a clean-up in the background {waited:N0} times";
    }
}
