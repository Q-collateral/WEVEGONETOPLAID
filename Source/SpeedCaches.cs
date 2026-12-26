using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // "Work out again only when something changed." Two values a profile of a large colony shows being recomputed far more
    // often than they change, mostly because its pawns carry ~2,400 hediffs each and both walk the whole hediff list:
    //  - Pawn.CombinedDisabledWorkTags: 11.5% of frame time, 194 calls per frame (Multi Verb Combat Framework turret
    //    verbs ask every tick; gizmo drawing asks several times a frame), about 37 microseconds a call.
    //  - pawn stats (StatWorker.GetValue): 16.3% of frame time; psyfocus gain, ability charges and gene auras ask
    //    every tick, movement every step.
    // A pawn's value is reused for a short time (stats: 15 ticks by default, the same rate the game itself already
    // uses for pawns that are off screen; disabled work types: 60 ticks) and thrown away at once when the pawn's
    // health, apparel, equipment, genes or traits change, or its status (prisoner, slave, guest), faction, ideology,
    // ideology role or royal title changes. While the game isn't ticking (paused, or a dialog such as
    // Character Editor holds it) a value is only reused within the same frame, so editors always show fresh numbers.
    public static class SpeedCaches
    {
        // The game's main thread. Mods are constructed on a loading thread, not the one the game runs on, so this was
        // wrong until 19 Dec (every cache below treated the game's own thread as "not main" and never cached anything).
        // Now it is taken from the thread that runs Root.Update, every frame, which is always the game's main thread.
        internal static int mainThread = -1;
        [HarmonyPatch(typeof(Root), nameof(Root.Update))]
        static class Patch_MainThread
        {
            static void Prefix() => mainThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
        }
        static long stamp;
        public static long statHits, statMisses, tagHits, tagMisses;

        static bool OnMain => System.Threading.Thread.CurrentThread.ManagedThreadId == mainThread;

        // Whether the game is ticking, judged by whether the tick count moved this frame or the last. (TickManager.Paused
        // also asks about open dialogs and the world map, which is too slow to ask on every lookup.) When the game
        // stops ticking, everything cached so far is dropped once, so values seen in an editor or dialog while paused
        // are always worked out fresh.
        static int seenTick = int.MinValue, seenTickFrame, lastStateFrame = -1;
        static bool ticking;
        internal static long globalValidFrom;

        static bool Fresh(int tick, int frame, long entryStamp, int window)
        {
            var tm = Find.TickManager;
            if (tm == null) return false;
            int now = tm.TicksGame, f = Time.frameCount;
            if (f != lastStateFrame)
            {
                lastStateFrame = f;
                if (now != seenTick) { seenTick = now; seenTickFrame = f; }
                bool t = f - seenTickFrame <= 1;
                if (ticking && !t) globalValidFrom = ++stamp;   // just stopped ticking
                ticking = t;
            }
            if (entryStamp <= globalValidFrom) return false;
            if (!ticking) return tick == now && frame == f;
            return now >= tick && now - tick < window;
        }

        // ---------------- disabled work types ----------------
        sealed class TagEntry { public int tick = int.MinValue, frame; public long stamp; public WorkTags value; }
        static readonly ConditionalWeakTable<Pawn, TagEntry> tags = new ConditionalWeakTable<Pawn, TagEntry>();

        [HarmonyPatch(typeof(Pawn), nameof(Pawn.CombinedDisabledWorkTags), MethodType.Getter)]
        static class Patch_WorkTags
        {
            [HarmonyPriority(Priority.First)]
            static bool Prefix(Pawn __instance, ref WorkTags __result, out TagEntry __state)
            {
                __state = null;
                var s = PlaidMod.Settings;
                if (s == null || !s.speedWorkTags || !OnMain || Current.ProgramState != ProgramState.Playing) return true;
                var e = tags.GetOrCreateValue(__instance);
                if (e.tick != int.MinValue && Fresh(e.tick, e.frame, e.stamp, 60)) { __result = e.value; tagHits++; return false; }
                __state = e;
                tagMisses++;
                return true;
            }

            [HarmonyPriority(Priority.Last)]
            static void Postfix(WorkTags __result, TagEntry __state)
            {
                if (__state == null) return;
                __state.value = __result;
                __state.tick = Find.TickManager.TicksGame;
                __state.frame = Time.frameCount;
                __state.stamp = ++stamp;
            }
        }

        // ---------------- pawn stats ----------------
        sealed class StatEntry
        {
            public float[] value = new float[0];
            public int[] tick = new int[0], frame = new int[0];
            public long[] stamp = new long[0];
            public IntVec3[] cell = new IntVec3[0]; public float[] light = new float[0];
            public long validFrom;
        }
        static readonly ConditionalWeakTable<Pawn, StatEntry> stats = new ConditionalWeakTable<Pawn, StatEntry>();

        [HarmonyPatch(typeof(StatWorker), nameof(StatWorker.GetValue), new[] { typeof(StatRequest), typeof(bool) })]
        static class Patch_Stat
        {
            static readonly AccessTools.FieldRef<StatWorker, StatDef> statOf = AccessTools.FieldRefAccess<StatWorker, StatDef>("stat");

            [HarmonyPriority(Priority.First)]
            static bool Prefix(StatWorker __instance, StatRequest req, bool applyPostProcess, ref float __result, out int __state)
            {
                __state = -1;
                var s = PlaidMod.Settings;
                if (s == null || !s.speedStatCache || !(req.Thing is Pawn p)) return true;
                if (req.Pawn != null || req.StuffDef != null || req.ForAbility || !OnMain || Current.ProgramState != ProgramState.Playing) return true;
                if (p.mapIndexOrState < 0 && p.ParentHolder == null) return true;   // somebody who is just being made: his age, body and traits change from one line to the next, within the same tick. (Not a fault anybody could see: the only old answer given here, how much he can eat, is asked for and thrown away by the game, which then clears it and asks again. Food of 35 people made in play before this line: 0.79 and more.)
                var stat = statOf(__instance);
                if (stat == null || stat.immutable) return true;   // immutable stats have the game's own cache
                int k = stat.index * 2 + (applyPostProcess ? 1 : 0);
                var e = stats.GetOrCreateValue(p);
                if (k >= e.value.Length)
                {
                    int n = Math.Max(k + 1, DefDatabase<StatDef>.DefCount * 2);
                    Array.Resize(ref e.value, n); Array.Resize(ref e.tick, n); Array.Resize(ref e.frame, n); Array.Resize(ref e.stamp, n); Array.Resize(ref e.cell, n); Array.Resize(ref e.light, n);
                }
                if (asking) return true; int kind = KindOf(stat);
                if (e.stamp[k] > e.validFrom && Fresh(e.tick[k], e.frame[k], e.stamp[k], kind == 2 ? 1 : Math.Max(1, s.statCacheTicks)) && (kind == 0 || e.cell[k] == p.Position && e.light[k] == Light(p)))
                {
                    __result = e.value[k];
                    statHits++; if (Check) Compare(__instance, req, applyPostProcess, stat, p, __result);
                    return false;
                }
                __state = k;
                statMisses++;
                return true;
            }

            [HarmonyPriority(Priority.Last)]
            static void Postfix(StatRequest req, float __result, int __state)
            {
                if (__state < 0 || !(req.Thing is Pawn p) || !stats.TryGetValue(p, out var e) || __state >= e.value.Length) return;
                e.value[__state] = __result;
                e.tick[__state] = Find.TickManager.TicksGame;
                e.frame[__state] = Time.frameCount;
                e.stamp[__state] = ++stamp; e.cell[__state] = p.Position; e.light[__state] = Light(p);
            }
        }
        // What a stat depends on besides the pawn itself. 0: nothing else that changes unnoticed. 1: the light where the pawn stands (walking, working, reading): the value is only good for the same tile and the same
        // light. Until 25 December it was kept for 15 ticks whatever happened, so people walked the first steps out of a dark room as slowly as in it, and the other way round. 2: the room, the bed, sleep, hunger,
        // pain, or a part that another mod has added: only good within the same tick.
        // Kind 2 asks for tile and light as well (since 25 December): while a save is loading, the light of the map isn't worked out yet, but the tick stays the same. Whoever was asked for his working speed then stood in the dark, and kept that
        // answer for the rest of the tick (0.51 instead of 0.64 for a cook).
        static sbyte[] kindOf = new sbyte[0];
        static int KindOf(StatDef d)
        {
            int i = d.index; if (i < kindOf.Length && kindOf[i] > 0) return kindOf[i] - 1; if (i >= kindOf.Length) Array.Resize(ref kindOf, Math.Max(i + 1, DefDatabase<StatDef>.DefCount)); kindOf[i] = 3; int k = 0;
            if (d.parts != null) foreach (var part in d.parts) k = Math.Max(k, part is StatPart_Glow || part is StatPart_RevenantSpeed || part is StatPart_TerrainMoveSpeed ? 1 : steady.Contains(part.GetType()) ? 0 : 2); if (d.statFactors != null) foreach (var f in d.statFactors) k = Math.Max(k, KindOf(f)); kindOf[i] = (sbyte)(k + 1); return k;
        }
        static readonly HashSet<Type> steady = new HashSet<Type> { typeof(StatPart_Age), typeof(StatPart_AgeOffset), typeof(StatPart_AddedBodyPartsMass), typeof(StatPart_BodySize), typeof(StatPart_LifeStageMaxFood), typeof(StatPart_Curve), typeof(StatPart_Difficulty), typeof(StatPart_FertilityByGenderAge), typeof(StatPart_FertilityByHediffs), typeof(StatPart_GearStatFactor), typeof(StatPart_GearStatOffset), typeof(StatPart_Genes), typeof(StatPart_Hyperlinks), typeof(StatPart_IsFlesh), typeof(StatPart_NaturalNotMissingBodyPartsCoverage), typeof(StatPart_Quality), typeof(StatPart_Quality_Offset), typeof(StatPart_Slave), typeof(StatPart_Stuff), typeof(StatPart_Trainable), typeof(StatPart_WildManOffset) };
        static float Light(Pawn p) => p.Spawned ? p.Map.glowGrid.GroundGlowAt(p.Position) : -1f;

        // compared runs: every value taken from here is worked out again by the game
        public static bool Check; static bool asking; public static long compared, wrong; static readonly Dictionary<string, (long all, long bad, string first)> perStat = new Dictionary<string, (long, long, string)>();
        static void Compare(StatWorker w, StatRequest req, bool post, StatDef stat, Pawn p, float had)
        {
            float real; asking = true; try { real = w.GetValue(req, post); } finally { asking = false; } compared++; perStat.TryGetValue(stat.defName, out var c); c.all++; if (real != had) { wrong++; c.bad++; if (c.first == null) c.first = $"{p.LabelShort} at {p.Position.x},{p.Position.z} doing {p.CurJobDef?.defName} in tick {Find.TickManager.TicksGame}, light {Light(p):0.##}, kind {KindOf(stat)}: {had:0.####}, really {real:0.####}"; } perStat[stat.defName] = c;
        }
        public static string CheckReport() => compared == 0 ? "" : $"stats kept: compared {compared:N0}, wrong {wrong:N0}" + (wrong == 0 ? "" : ": " + string.Join("; ", perStat.Where(x => x.Value.bad > 0).OrderByDescending(x => x.Value.bad).Take(12).Select(x => $"{x.Key} {x.Value.bad:N0} of {x.Value.all:N0} (first: {x.Value.first})"))); public static void ZeroCheck() { compared = wrong = 0; perStat.Clear(); }

        // ---------------- throwing values away when the pawn changes ----------------
        public static void Changed(Pawn p)
        {
            if (p == null) return;
            if (tags.TryGetValue(p, out var t)) t.tick = int.MinValue;
            if (stats.TryGetValue(p, out var s)) s.validFrom = ++stamp;
        }

        [HarmonyPatch]
        static class Patch_Changed
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var list = new List<MethodBase>
                {
                    AccessTools.Method(typeof(HediffSet), nameof(HediffSet.DirtyCache)),
                    AccessTools.Method(typeof(Pawn), nameof(Pawn.Notify_DisabledWorkTypesChanged)),
                    AccessTools.Method(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.Notify_ApparelChanged)),
                    AccessTools.Method(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.Notify_ApparelAdded)),
                    AccessTools.Method(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.Notify_ApparelRemoved)),
                    AccessTools.Method(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.Notify_EquipmentAdded)),
                    AccessTools.Method(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.Notify_EquipmentRemoved)),
                    AccessTools.Method(typeof(Pawn_GeneTracker), "Notify_GenesChanged"),
                    AccessTools.Method(typeof(TraitSet), nameof(TraitSet.GainTrait)),
                    AccessTools.Method(typeof(TraitSet), nameof(TraitSet.RemoveTrait)),
                    AccessTools.Method(typeof(StatWorker), nameof(StatWorker.ClearCacheForThing)),
                    // status, faction, ideology role, ideology, royal title
                    AccessTools.DeclaredMethod(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.SetGuestStatus)),
                    AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.SetFaction)),
                    AccessTools.DeclaredMethod(typeof(Pawn_IdeoTracker), nameof(Pawn_IdeoTracker.SetIdeo)),
                    AccessTools.DeclaredMethod(typeof(Pawn_RoyaltyTracker), nameof(Pawn_RoyaltyTracker.SetTitle)),
                };
                // ideology roles: Assign/Unassign are only templates on Precept_Role; hook each role type's own version
                foreach (var t in GenTypes.AllSubclassesNonAbstract(typeof(Precept_Role)))
                    foreach (var n in new[] { nameof(Precept_Role.Assign), nameof(Precept_Role.Unassign) })
                        list.Add(AccessTools.DeclaredMethod(t, n));
                return list.Where(m => m != null && !m.IsAbstract && m.GetMethodBody() != null).Distinct();
            }

            static readonly AccessTools.FieldRef<TraitSet, Pawn> traitPawn = AccessTools.FieldRefAccess<TraitSet, Pawn>("pawn");
            static readonly AccessTools.FieldRef<Pawn_GuestTracker, Pawn> guestPawn = AccessTools.FieldRefAccess<Pawn_GuestTracker, Pawn>("pawn");
            static readonly AccessTools.FieldRef<Pawn_IdeoTracker, Pawn> ideoPawn = AccessTools.FieldRefAccess<Pawn_IdeoTracker, Pawn>("pawn");

            static void Postfix(object __instance, object[] __args)
            {
                try
                {
                    switch (__instance)
                    {
                        case HediffSet h: Changed(h.pawn); break;
                        case Pawn p: Changed(p); break;
                        case Pawn_ApparelTracker a: Changed(a.pawn); break;
                        case Pawn_EquipmentTracker q: Changed(q.pawn); break;
                        case Pawn_GeneTracker g: Changed(g.pawn); break;
                        case TraitSet t: Changed(traitPawn(t)); break;
                        case StatWorker _: if (__args != null && __args.Length > 0 && __args[0] is Pawn sp) Changed(sp); break;
                        case Pawn_GuestTracker gt: Changed(guestPawn(gt)); break;
                        case Pawn_IdeoTracker it: Changed(ideoPawn(it)); break;
                        case Pawn_RoyaltyTracker rt: Changed(rt.pawn); break;
                        case Precept_Role _: if (__args != null && __args.Length > 0 && __args[0] is Pawn rp) Changed(rp); break;
                    }
                }
                catch { }
            }
        }

        public static string Summary()
        {
            string Pct(long h, long m) => h + m == 0 ? "no lookups yet" : (100.0 * h / (h + m)).ToString("0") + "% of " + (h + m).ToString("N0") + " lookups answered from the cache";
            return "Pawn stats: " + Pct(statHits, statMisses) + ". Disabled work types: " + Pct(tagHits, tagMisses) + ".";
        }
    }
}
