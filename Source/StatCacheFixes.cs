using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // This game build keeps, for every stat that can never change ("immutable" stats such as max hit points), the
    // value for each thing it was ever asked about: StatWorker.immutableStatCache, keyed by the Thing itself. Every
    // thing made reads its max hit points once (Thing.PostMake), so every plant, rock, chunk, item and bit of filth
    // gets an entry, and an entry is only removed when a new game is started or a save is loaded:
    //  1. Memory: every plant that ever died, every meal eaten, every rock mined stays in memory through its entry.
    //  2. Speed: adding an entry takes a lock; making the ~330,000 plants of a 1000x1000 map spent ~10 s there.
    // Here:
    //  - Every 15,000 ticks (and when a map is removed), entries for things that are destroyed, or that are neither on
    //    a map nor held by anything, are dropped from those caches (and from the short-lived stat cache). The game
    //    works the value out again if it ever asks about such a thing; nothing it shows or decides changes.
    //  - While a map is being generated, a new thing's max hit points are worked out the same way the cache does,
    //    without adding an entry. Only when no other mod has patched the stat lookup, so the value is exactly what the
    //    cache would have held.
    public static class StatCacheFixes
    {
        static readonly AccessTools.FieldRef<StatWorker, ConcurrentDictionary<Thing, float>> immutableCache =
            AccessTools.FieldRefAccess<StatWorker, ConcurrentDictionary<Thing, float>>("immutableStatCache");
        static readonly AccessTools.FieldRef<StatWorker, Dictionary<Thing, StatCacheEntry>> tempCache =
            AccessTools.FieldRefAccess<StatWorker, Dictionary<Thing, StatCacheEntry>>("temporaryStatCache");
        static readonly AccessTools.FieldRef<StatDef, StatWorker> workerInt = AccessTools.FieldRefAccess<StatDef, StatWorker>("workerInt");

        public static int sweeps; public static long droppedTotal; public static string lastSweep = "no clean-up yet";
        public static long bypassed;
        static int lastSweepTick = -1;
        const int Interval = 15000;

        static PlaidSettings S => PlaidMod.Settings;

        static IEnumerable<StatWorker> Workers()
        {
            foreach (var d in DefDatabase<StatDef>.AllDefsListForReading)
            {
                StatWorker w = null;
                try { w = workerInt(d); } catch { }
                if (w != null) yield return w;
            }
        }

        public static (long immutable, long temporary) Count()
        {
            long a = 0, b = 0;
            foreach (var w in Workers())
            {
                try { var c = immutableCache(w); if (c != null) a += c.Count; } catch { }
                try { var c = tempCache(w); if (c != null) b += c.Count; } catch { }
            }
            return (a, b);
        }

        // how many entries are for things that are gone
        public static long CountGone()
        {
            long n = 0;
            foreach (var w in Workers())
            {
                var c = immutableCache(w);
                if (c == null) continue;
                foreach (var kv in c) if (Gone(kv.Key)) n++;
            }
            return n;
        }

        // The table of values that are only good for some ticks is never made smaller by the game. After a map is made or loaded it holds an entry for every rock, plant and wall (1.3 GB with 23 million of them). A value that isn't there is worked out again.
        public static long emptied; public static int EmptyBig(string why)
        {
            int n = 0; foreach (var w in Workers()) { var d = tempCache(w); if (d == null) continue; int c = d.Count; if (c < 20000 && d.EnsureCapacity(0) < 100000) continue; d.Clear(); d.TrimExcess(); n += c; } if (n > 0) { emptied += n; lastSweep = $"{why}: {n:N0} short-lived values let go"; } return n;
        }
        static bool Gone(Thing t) => t == null || t.Destroyed || (!t.Spawned && t.ParentHolder == null);

        static readonly List<Thing> tmp = new List<Thing>();

        public static int Sweep(string why)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int dropped = 0; long kept = 0;
            foreach (var w in Workers())
            {
                var c = immutableCache(w);
                if (c != null)
                {
                    tmp.Clear();
                    foreach (var kv in c) if (Gone(kv.Key)) tmp.Add(kv.Key);
                    foreach (var t in tmp) if (c.TryRemove(t, out _)) dropped++;
                    kept += c.Count;
                }
                var d = tempCache(w);
                if (d != null && d.Count > 0)
                {
                    tmp.Clear();
                    foreach (var kv in d) if (Gone(kv.Key)) tmp.Add(kv.Key);
                    foreach (var t in tmp) if (d.Remove(t)) dropped++;
                }
            }
            tmp.Clear();
            sweeps++; droppedTotal += dropped;
            lastSweep = $"{why}: dropped {dropped:N0} entries for things that are gone, {kept:N0} kept, {sw.Elapsed.TotalMilliseconds:0} ms";
            return dropped;
        }

        [HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
        static class Patch_Tick
        {
            static void Postfix(TickManager __instance)
            {
                if (!(S?.speedStatCacheSweep ?? true)) return;
                int now = __instance.TicksGame;
                if (lastSweepTick < 0 || now < lastSweepTick) { lastSweepTick = now; try { EmptyBig("the game began"); } catch { } return; }
                if (now - lastSweepTick < Interval) return;
                lastSweepTick = now;
                try { EmptyBig("regular clean-up"); Sweep("regular clean-up"); } catch (Exception e) { Log.Warning("[Gone to Plaid] stat cache clean-up: " + e.Message); }
            }
        }

        [HarmonyPatch(typeof(MapDeiniter), nameof(MapDeiniter.Deinit))]
        static class Patch_MapRemoved
        {
            static void Postfix()
            {
                if (!(S?.speedStatCacheSweep ?? true)) return;
                try { Sweep("a map was removed"); } catch { }
            }
        }

        // ---------------- new things during map generation ----------------
        static bool othersPatched, checkedOthers;
        static bool OthersPatchStatLookup()
        {
            if (checkedOthers) return othersPatched;
            checkedOthers = true;
            foreach (var m in new MethodBase[] {
                AccessTools.Method(typeof(StatExtension), nameof(StatExtension.GetStatValue), new[] { typeof(Thing), typeof(StatDef), typeof(bool), typeof(int) }),
                AccessTools.Method(typeof(StatWorker), nameof(StatWorker.GetValue), new[] { typeof(Thing), typeof(bool), typeof(int) }),
                AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.MaxHitPoints)) })
            {
                if (m == null) continue;
                foreach (var o in ModCompat.Unknown(m, ModCompat.For.Health)) { othersPatched = true; Log.Message("[Gone to Plaid] " + o + " patches the stat lookup; new things' hit points use the game's cache during map generation."); return true; }
            }
            return false;
        }
        internal static void ResetOtherCheck() { checkedOthers = false; }

        public static int MaxHitPointsAtCreation(Thing t)
        {
            if (MapGenerator.mapBeingGenerated == null && Current.ProgramState != ProgramState.MapInitializing || !(S?.speedStatCacheMapGen ?? true) || OthersPatchStatLookup()) return t.MaxHitPoints;
            var stat = StatDefOf.MaxHitPoints;
            var w = stat.Worker;
            // (with some mods this stat isn't one that never changes any more: then the game notes it for 10 ticks, in another table, which keeps an entry for each of 23 million rocks all the same)
            if (!stat.immutable) { bypassed++; return Mathf.RoundToInt(w.GetValue(StatRequest.For(t), true)); }
            var c = immutableCache(w);
            if (c != null && c.TryGetValue(t, out float v)) return Mathf.RoundToInt(v);
            bypassed++;
            // what StatWorker.GetValue(thing, applyPostProcess: true, -1) does for an immutable stat, minus storing it
            return Mathf.RoundToInt(w.GetValue(StatRequest.For(t), true));
        }

        [HarmonyPatch(typeof(Thing), nameof(Thing.PostMake))]
        static class Patch_PostMake
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var getter = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.MaxHitPoints));
                var mine = AccessTools.Method(typeof(StatCacheFixes), nameof(MaxHitPointsAtCreation));
                int n = 0;
                foreach (var ci in code)
                {
                    if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && Equals(ci.operand, getter)) { ci.opcode = OpCodes.Call; ci.operand = mine; n++; }
                    yield return ci;
                }
                if (n != 1) Log.Warning("[Gone to Plaid] Thing.PostMake looks different in this game version (" + n + " hit point reads); new things use the game's stat cache.");
            }
        }

        // ThingWithComps.PostMake (plants, buildings, items) calls Thing.PostMake; patching it makes sure that call is a
        // real call into the patched method, not a copy the runtime folded into it earlier.
        [HarmonyPatch(typeof(ThingWithComps), nameof(ThingWithComps.PostMake))]
        static class Patch_PostMakeComps { static void Prefix() { } }
    }
}
