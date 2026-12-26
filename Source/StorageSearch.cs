using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // ------------------------------------------------------------------------------------------------------------
    // "Does this stockpile accept this item?" asked the quick way. The game looks the item's kind up in the
    // stockpile's set of allowed kinds, then checks hit points, quality, a book's mental-break chance and the special
    // filters. Here each filter keeps a bit per kind of thing (rebuilt when its set of allowed kinds changes, which
    // the set's own change counter shows), and the special filters are only gone through for kinds that sit inside
    // one of their categories (for any other kind none of them can say no). Hit points, quality and books are checked
    // exactly as the game does. A filter of any other class, or a kind not in the game's list of kinds, gets the
    // game's own check. The first 200 answers and every 1,000th after are compared with the game's.
    public static class AcceptCache
    {
        sealed class Snap
        {
            // a set's change counter goes up when something is added, but not when something is taken out (the
            // runtime leaves it alone on removal), so the count is kept as well: with no addition, any removal shows
            // as a smaller count
            public HashSet<ThingDef> defs; public int defsVersion = int.MinValue, defsCount = -1;
            public List<SpecialThingFilterDef> sf; public int sfVersion = int.MinValue, sfCount = -1;
            public ulong[] bits, sfRelevant; public int count;
        }
        static readonly ConditionalWeakTable<ThingFilter, Snap> snaps = new ConditionalWeakTable<ThingFilter, Snap>();
        static readonly AccessTools.FieldRef<ThingFilter, HashSet<ThingDef>> defsOf = AccessTools.FieldRefAccess<ThingFilter, HashSet<ThingDef>>("allowedDefs");
        static readonly AccessTools.FieldRef<ThingFilter, List<SpecialThingFilterDef>> sfOf = AccessTools.FieldRefAccess<ThingFilter, List<SpecialThingFilterDef>>("disallowedSpecialFilters");
        static readonly AccessTools.FieldRef<ThingFilter, bool> onlySpecialOf = AccessTools.FieldRefAccess<ThingFilter, bool>("onlySpecialFilters");
        static readonly AccessTools.FieldRef<ThingFilter, FloatRange> hpOf = AccessTools.FieldRefAccess<ThingFilter, FloatRange>("allowedHitPointsPercents");
        static readonly AccessTools.FieldRef<ThingFilter, FloatRange> mbOf = AccessTools.FieldRefAccess<ThingFilter, FloatRange>("allowedMentalBreakChance");
        static readonly AccessTools.FieldRef<ThingFilter, QualityRange> qOf = AccessTools.FieldRefAccess<ThingFilter, QualityRange>("allowedQualities");
        static readonly AccessTools.FieldRef<HashSet<ThingDef>, int> hsVersion = AccessTools.FieldRefAccess<HashSet<ThingDef>, int>("_version");
        static readonly AccessTools.FieldRef<List<SpecialThingFilterDef>, int> listVersion = AccessTools.FieldRefAccess<List<SpecialThingFilterDef>, int>("_version");
        public static long asks, fast, game, rebuilds, verified, mismatches; static bool off; static string offWhy;
        static bool On => !off && (PlaidMod.Settings?.speedStorageAccept ?? true) && !OthersPatchIt();
        static int othersChecked = -1; static bool othersPatch;
        // another mod that changes what a filter or a stockpile accepts gets the game's own check, with its changes
        static bool OthersPatchIt()
        {
            int f = Time.frameCount;
            if (f - othersChecked < 600 && othersChecked >= 0) return othersPatch;
            othersChecked = f;
            try
            {
                othersPatch = Optimizations.OthersPatch(AccessTools.Method(typeof(ThingFilter), nameof(ThingFilter.Allows), new[] { typeof(Thing) }), ModCompat.For.Accept)
                    || Optimizations.OthersPatch(AccessTools.Method(typeof(ThingFilter), nameof(ThingFilter.Allows), new[] { typeof(ThingDef) }), ModCompat.For.Accept)
                    || Optimizations.OthersPatch(AccessTools.Method(typeof(StorageSettings), nameof(StorageSettings.AllowedToAccept), new[] { typeof(Thing) }), ModCompat.For.Accept)
                    || Optimizations.OthersPatch(AccessTools.Method(typeof(SpecialThingFilterWorker), nameof(SpecialThingFilterWorker.Matches)));
            }
            catch { othersPatch = true; }
            return othersPatch;
        }

        // changes whenever what a list allows changes (kinds added: the set's own counter; taken out: the number)
        internal static (int, int) Stamp(ThingFilter f) { var d = defsOf(f); return d == null ? (0, -1) : (hsVersion(d), d.Count); }

        // the rest of what a list looks at, in one number
        internal static int Fine(ThingFilter f) { var sf = sfOf(f); return HashCode.Combine(hpOf(f), mbOf(f), qOf(f), sf == null ? -1 : listVersion(sf), sf?.Count ?? -1, f.CaresAboutHitPoints); }
        // does the list say the same about every thing of this kind, whatever its state?
        internal static bool KindOnly(ThingFilter f, ThingDef d)
        {
            if (f == null || f.GetType() != typeof(ThingFilter) || onlySpecialOf(f) || d.thingClass == null || ModCompat.AskGame(d) || typeof(Book).IsAssignableFrom(d.thingClass) || d.useHitPoints && f.CaresAboutHitPoints || qOf(f) != QualityRange.All && d.FollowQualityThingFilter()) return false;
            var sf = sfOf(f); if (sf != null) for (int i = 0; i < sf.Count; i++) if (sf[i] == null || d.IsWithinCategory(sf[i].parentCategory)) return false; return true;
        }

        public static bool Accepts(StorageSettings s, Thing t)
        {
            if (!On || s.GetType() != typeof(StorageSettings) || ModCompat.AskGame(t)) { game++; return s.AllowedToAccept(t); }
            asks++;
            bool r = AcceptsInner(s, t, 0);
            if (asks <= 200 || asks % 1000 == 0)
            {
                verified++;
                bool g = s.AllowedToAccept(t);
                if (g != r)
                {
                    mismatches++; off = true; offWhy = $"{t} in {s.owner}: the game said {g}";
                    Log.Warning("[Gone to Plaid] Quick stockpile accept check switched off for this session: " + offWhy);
                    return g;
                }
            }
            return r;
        }

        // StorageSettings.AllowedToAccept: the filter, then the owner's parent settings (a shelf's own fixed settings)
        static bool AcceptsInner(StorageSettings s, Thing t, int depth)
        {
            if (!Allows(s.filter, t)) return false;
            if (s.owner != null)
            {
                var p = s.owner.GetParentStoreSettings();
                if (p != null)
                {
                    if (depth > 8 || p.GetType() != typeof(StorageSettings)) return p.AllowedToAccept(t);
                    if (!AcceptsInner(p, t, depth + 1)) return false;
                }
            }
            return true;
        }

        static Snap SnapOf(ThingFilter f)
        {
            var s = snaps.GetValue(f, _ => new Snap());
            var defs = defsOf(f); var sf = sfOf(f);
            if (!ReferenceEquals(defs, s.defs) || defs == null || hsVersion(defs) != s.defsVersion || defs.Count != s.defsCount
                || !ReferenceEquals(sf, s.sf) || sf == null || listVersion(sf) != s.sfVersion || sf.Count != s.sfCount) Rebuild(s, defs, sf);
            return s;
        }

        static void Rebuild(Snap s, HashSet<ThingDef> defs, List<SpecialThingFilterDef> sf)
        {
            rebuilds++;
            var all = DefDatabase<ThingDef>.AllDefsListForReading;
            int words = (all.Count + 63) >> 6;
            var bits = new ulong[words];
            if (defs != null)
                foreach (var d in defs)
                {
                    int i = d.index;
                    if (i < all.Count && ReferenceEquals(all[i], d)) bits[i >> 6] |= 1UL << (i & 63);
                }
            ulong[] rel = null;
            if (sf != null && sf.Count > 0)
            {
                rel = new ulong[words];
                for (int i = 0; i < all.Count; i++)
                {
                    var d = all[i];
                    for (int k = 0; k < sf.Count; k++)
                        if (sf[k] != null && d.IsWithinCategory(sf[k].parentCategory)) { rel[i >> 6] |= 1UL << (i & 63); break; }
                }
            }
            s.defs = defs; s.defsVersion = defs == null ? 0 : hsVersion(defs); s.defsCount = defs?.Count ?? -1;
            s.sf = sf; s.sfVersion = sf == null ? 0 : listVersion(sf); s.sfCount = sf?.Count ?? -1;
            s.bits = bits; s.sfRelevant = rel; s.count = all.Count;
        }

        static bool Bit(ulong[] b, int i) => b != null && (uint)(i >> 6) < (uint)b.Length && (b[i >> 6] & (1UL << (i & 63))) != 0;

        // ThingFilter.Allows(Thing), the same steps in the same order
        public static bool Allows(ThingFilter f, Thing t)
        {
            if (f == null || f.GetType() != typeof(ThingFilter)) { game++; return f.Allows(t); }
            t = t.GetInnerIfMinified();
            var def = t.def;
            var s = SnapOf(f);
            var all = DefDatabase<ThingDef>.AllDefsListForReading;
            int idx = def.index;
            bool known = idx < s.count && idx < all.Count && ReferenceEquals(all[idx], def);
            bool onlySpecial = onlySpecialOf(f);
            if (!onlySpecial)
            {
                bool allowed = known ? Bit(s.bits, idx) : s.defs != null && s.defs.Contains(def);
                if (!allowed) { fast++; return false; }
            }
            if (def.useHitPoints && f.CaresAboutHitPoints)
            {
                float num = GenMath.RoundedHundredth((float)t.HitPoints / (float)t.MaxHitPoints);
                if (!hpOf(f).IncludesEpsilon(Mathf.Clamp01(num))) { fast++; return false; }
            }
            if (ModsConfig.AnomalyActive && t is Book book && !mbOf(f).IncludesEpsilon(Mathf.Clamp01(book.MentalBreakChancePerHour))) { fast++; return false; }
            var q = qOf(f);
            if (q != QualityRange.All && def.FollowQualityThingFilter() && t.TryGetQuality(out var qc) && !q.Includes(qc)) { fast++; return false; }
            var sf = s.sf;
            if (sf != null && sf.Count > 0 && (onlySpecial || !known || Bit(s.sfRelevant, idx)))
            {
                for (int i = 0; i < sf.Count; i++)
                    if (sf[i].Worker.Matches(t) && (def.IsWithinCategory(sf[i].parentCategory) || onlySpecial)) { fast++; return false; }
            }
            fast++;
            return true;
        }

        public static string Describe() => $"stockpile accept checks the quick way {asks:N0} ({rebuilds:N0} filter lists made, {game:N0} left to the game), {verified:N0} compared with the game's answer, {mismatches} differences" + (off ? " (switched off: " + offWhy + ")" : "");
    }

    // ------------------------------------------------------------------------------------------------------------
    // Ways of picking a storage cell, for testing against each other (setting "storage search", default the game's).
    //  0 the game's: stockpiles in priority order; in each, cells in list order up to a random point, keeping the
    //    closest usable one, then the next usable closer one; one random number per stockpile that takes the item.
    //  1 nearest: a higher priority always wins (each step down counts as farther than the map is across); then the
    //    truly nearest usable cell. No random numbers.
    //  2 soft priority: each step down in priority counts as so many cells farther (setting), so a much closer
    //    lower-priority stockpile can win.
    // Modes 1 and 2 change where things are hauled to, so games play out differently from the game's own way.
    // Every mode is timed and measured the same way: searches, time, how often a cell was found, how far it was and
    // at which priority.
    [HarmonyPatch(typeof(StoreUtility), nameof(StoreUtility.TryFindBestBetterStoreCellFor))]
    public static class StorageModes
    {
        public static long searches, found, ticksSpent; public static double distSum; public static readonly long[] byPriority = new long[8];
        [ThreadStatic] static List<(int d, int i)> cand;

        public static string ModeName(int m) => m == 1 ? "nearest, priority first" : m == 2 ? $"soft priority ({PlaidMod.Settings.storagePriorityCells} cells a step)" : "the game's";

        // is p + root(d) less than q + root(e)?
        internal static bool Nearer(long p, long d, long q, long e)
        {
            long k = q - p; if (k < 0) return !(k == 0) && Less(e, -k, d); long r = d - e - k * k; return r < 0 || (Int128)r * r < (Int128)4 * k * k * e;
        }
        // is root(d) + k less than root(e)? (k more than 0)
        static bool Less(long e, long k, long d) { long r = e - d - k * k; return r > 0 && (Int128)r * r > (Int128)4 * k * k * d; }

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(Thing t, Pawn carrier, Map map, StoragePriority currentPriority, Faction faction, ref IntVec3 foundCell, ref bool __result, bool __runOriginal)
        {
            if (!__runOriginal) return false;
            int mode = PlaidMod.Settings?.storageMode ?? 0;
            if (mode != 1 && mode != 2) return true;
            if (t == null || map == null) return true;
            bool spawned = t.SpawnedOrAnyParentSpawned;
            if (!spawned && carrier == null) return true;
            IntVec3 a = spawned ? t.PositionHeld : carrier.PositionHeld;
            var groups = map.haulDestinationManager.AllGroupsListInPriorityOrder;
            // How far a storage counts: its distance, and so many tiles more for every step down in priority. "Farther than the best" is answered without roots: p + root(d) < q + root(e) is the same as d < e + 2k root(e) + k * k with
            // k = q - p, and that can be squared once more (whole numbers, so nothing is rounded).
            long step = mode == 1 ? map.Size.x + map.Size.z + 10 : Math.Max(0, PlaidMod.Settings.storagePriorityCells);
            long bestP = 0, bestD = -1; IntVec3 bestCell = IntVec3.Invalid;
            cand ??= new List<(int, int)>();
            for (int gi = 0; gi < groups.Count; gi++)
            {
                var g = groups[gi];
                var prio = g.Settings.Priority;
                if (prio <= currentPriority) break;
                long penalty = step * ((int)StoragePriority.Critical - (int)prio);
                if (bestD >= 0 && !Nearer(penalty, 0, bestP, bestD)) break;                               // every later group is this far behind or more
                if (g.parent is Thing th && th.Faction != faction) continue;
                if (!g.parent.HaulDestinationEnabled) continue;
                if (!AcceptCache.Accepts(g.Settings, t)) continue;
                var cells = g.CellsList;
                if (cells == null || cells.Count == 0) continue;
                if (bestD >= 0 && !Nearer(penalty, StorageSearchPrune.BoxDistSq(cells, a), bestP, bestD)) continue;
                if (StorageRoom.CantTake(g, cells, map, t)) continue;
                // the cells that could still win, nearest first (ties in list order)
                cand.Clear();
                for (int i = 0; i < cells.Count; i++)
                {
                    int d = (a - cells[i]).LengthHorizontalSquared;
                    if (bestD < 0 || Nearer(penalty, d, bestP, bestD)) cand.Add((d, i));
                }
                if (cand.Count == 0) continue;
                cand.Sort((x, y) => x.d != y.d ? x.d.CompareTo(y.d) : x.i.CompareTo(y.i));
                for (int k = 0; k < cand.Count; k++)
                {
                    var c = cells[cand[k].i];
                    if (!StoreUtility.IsGoodStoreCell(c, map, t, carrier, faction)) continue;
                    bestP = penalty; bestD = cand[k].d; bestCell = c;
                    break;
                }
            }
            cand.Clear();
            foundCell = bestCell;
            __result = bestCell.IsValid;
            return false;
        }

        internal static void Measure(long __state, Thing t, Pawn carrier, Map map, IntVec3 foundCell, bool __result)
        {
            searches++;
            ticksSpent += Stopwatch.GetTimestamp() - __state;
            if (!__result || t == null || map == null) return;
            found++;
            try
            {
                bool spawned = t.SpawnedOrAnyParentSpawned;
                IntVec3 a = spawned ? t.PositionHeld : carrier?.PositionHeld ?? foundCell;
                int dx = Math.Abs(a.x - foundCell.x), dz = Math.Abs(a.z - foundCell.z); distSum += Math.Max(dx, dz) + 0.41421356 * Math.Min(dx, dz);     // in steps, slanting ones count 1.41 (until 26 December as the crow flies, with a root)
                var sg = map.haulDestinationManager.SlotGroupAt(foundCell);
                if (sg != null) byPriority[Math.Min(7, (int)sg.Settings.Priority)]++;
            }
            catch { }
        }

        public static void Reset() { searches = found = ticksSpent = 0; distSum = 0; Array.Clear(byPriority, 0, byPriority.Length); }

        public static string Describe()
        {
            if (searches == 0) return "storage searches: none yet";
            double ms = ticksSpent * 1000.0 / Stopwatch.Frequency;
            var pr = new List<string>();
            for (int i = 7; i >= 0; i--) if (byPriority[i] > 0) pr.Add($"{(StoragePriority)i} {byPriority[i] * 100.0 / Math.Max(1, found):0.#}%");
            return $"storage searches ({ModeName(PlaidMod.Settings.storageMode)}): {searches:N0} in {ms:N0} ms ({ms * 1000 / searches:0.0} µs each), a cell found {found * 100.0 / searches:0.#}%, {distSum / Math.Max(1, found):0.0} cells from the item on average; priority of the cell: {string.Join(", ", pr)}";
        }
    }
}

namespace GoneToPlaid.Benchmark
{
    // times and measures every storage search, with the optimizations on or off
    [HarmonyPatch(typeof(StoreUtility), nameof(StoreUtility.TryFindBestBetterStoreCellFor))]
    static class Patch_StorageSearchTiming
    {
        [HarmonyPriority(Priority.First)]
        static void Prefix(out long __state) => __state = Watching ? Stopwatch.GetTimestamp() : 0;
        static bool Watching => Bench.Running || Night.Active;     // nobody reads it in a normal game
        [HarmonyPriority(Priority.Last)]
        static void Postfix(long __state, Thing t, Pawn carrier, Map map, IntVec3 foundCell, bool __result) { if (__state != 0) StorageModes.Measure(__state, t, carrier, map, foundCell, __result); }
    }
}
