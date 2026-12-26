using System;
using System.Reflection;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // How much of everything is in storage (the list at the top left, and "make until you have 10"). The game counts it anew every time something
    // is taken from or put into storage: it walks over every tile of every storage and looks at everything that lies there. Here each storage
    // keeps a plain row of the things in it that count. The row is only made anew when something came into or left one of its tiles, so a count
    // is adding up the stacks in the rows. It is still a fresh count at the same moments as in the game, with the same outcome: how big a stack is,
    // whether it has gone bad and whether the tile is hidden are looked at each time.
    [HarmonyPatch(typeof(ResourceCounter), nameof(ResourceCounter.UpdateResourceCounts))]
    public static class StockCount
    {
        internal sealed class Row { public bool dirty = true; public int version = int.MinValue, cells = -1, n; public Thing[] things = Array.Empty<Thing>(); public int[] what = Array.Empty<int>(), tile = Array.Empty<int>(); }
        const int Rots = 1 << 30, Special = 1 << 29, Def = Special - 1;
        static byte[] kinds; static int[] sums; static int kindsFor = -1;      // per kind of thing: 0 unknown, 1 doesn't count, 2 counts, 3 counts and can go bad, 4 ask the game each time
        public static bool Off; public static long counts, rowsMade, things, compared, wrong, ticks, compareTicks, gameWay; public static string firstWrong = "";
        public static void Zero() { counts = rowsMade = things = compared = wrong = ticks = compareTicks = gameWay = 0; firstWrong = ""; }
        static bool? others; static int othersAt = -1; static readonly MethodBase asked = AccessTools.Method(typeof(ResourceCounter), nameof(ResourceCounter.UpdateResourceCounts));
        static bool Others()
        {
            int t = GenTicks.TicksGame / 5000; if (others != null && othersAt == t) return others.Value; othersAt = t; bool o = false;
            foreach (var m in new[] { AccessTools.Method(typeof(ResourceCounter), nameof(ResourceCounter.UpdateResourceCounts)), AccessTools.Method(typeof(ResourceCounter), nameof(ResourceCounter.ShouldCount)), AccessTools.PropertyGetter(typeof(SlotGroup), nameof(SlotGroup.HeldThings)), AccessTools.Method(typeof(MinifyUtility), nameof(MinifyUtility.GetInnerIfMinified)), AccessTools.Method(typeof(RottableUtility), nameof(RottableUtility.IsNotFresh)) }) o |= Optimizations.OthersPatch(m, ModCompat.For.Stock);
            others = o; return o;
        }

        static byte Kind(Thing t)
        {
            int i = t.def.index; byte k = kinds[i]; if (k != 0) return k;
            if (!t.def.EverStorable(false)) k = 1; else if (t is MinifiedThing) k = 4; else if (!t.def.CountAsResource) k = 1; else k = CanRot(t) ? (byte)3 : (byte)2; return kinds[i] = k;
        }
        static bool CanRot(Thing t)
        {
            if (t.TryGetComp<CompRottable>() != null) return true; var c = t.def.comps; if (c == null) return false;
            for (int i = 0; i < c.Count; i++) if (c[i].compClass != null && typeof(CompRottable).IsAssignableFrom(c[i].compClass)) return true; return false;
        }

        static void Make(Row r, SlotGroup g, Map map, List<IntVec3> cells, int version)
        {
            rowsMade++; r.n = 0; var grid = map.thingGrid; var ci = map.cellIndices;
            for (int i = 0; i < cells.Count; i++)
            {
                var list = grid.ThingsListAt(cells[i]);
                for (int j = 0; j < list.Count; j++)
                {
                    var t = list[j]; int k = Kind(t); if (k == 1) continue; if (r.n == r.things.Length) { int m = Math.Max(16, r.n * 2); Array.Resize(ref r.things, m); Array.Resize(ref r.what, m); Array.Resize(ref r.tile, m); }
                    r.things[r.n] = t; r.what[r.n] = t.def.index | (k == 3 ? Rots : k == 4 ? Special : 0); r.tile[r.n++] = ci.CellToIndex(t.Position);
                }
            }
            Array.Clear(r.things, r.n, r.things.Length - r.n); r.dirty = false; r.version = version; r.cells = cells.Count;
        }

        static bool Prefix(ResourceCounter __instance)
        {
            var map = __instance.map; if (Off || !MapWork.Has(MapWork.Stock) || map == null || !StorageRoom.Usable || !StorageRoom.Watching || !UnityData.IsInMainThread || Others()) { gameWay++; return true; }
            long t0 = Stopwatch.GetTimestamp(); int defs = DefDatabase<ThingDef>.DefCount; if (kindsFor != defs) { kinds = new byte[defs + 1]; sums = new int[defs + 1]; kindsFor = defs; }
            var groups = map.haulDestinationManager.AllGroupsListForReading; var fog = map.fogGrid; var s = sums;
            try
            {
                for (int g = 0; g < groups.Count; g++)
                {
                    var cells = groups[g].CellsList; var r = StorageRoom.RowOf(groups[g]); int v = ListVersion<IntVec3>.Of(cells); if (r.dirty || r.version != v || r.cells != cells.Count) Make(r, groups[g], map, cells, v);
                    int n = r.n; things += n; var th = r.things; var what = r.what; var tile = r.tile;
                    for (int i = 0; i < n; i++)
                    {
                        int w = what[i]; var t = th[i];
                        if ((w & (Rots | Special)) != 0)
                        {
                            if ((w & Special) != 0) { var inner = t.GetInnerIfMinified(); if (inner.def.CountAsResource && __instance.ShouldCount(inner)) s[inner.def.index] += inner.stackCount; continue; }
                            if (t.IsNotFresh()) continue;
                        }
                        if (!fog.IsFogged(tile[i])) s[w & Def] += t.stackCount;
                    }
                }
                var c = __instance.countedAmounts; var all = ResourceCounter.resources; c.Clear(); for (int i = 0; i < all.Count; i++) { int d = all[i].index; c.Add(all[i], s[d]); s[d] = 0; }
            }
            catch (Exception e) { Off = true; Array.Clear(sums); MapWork.Fail("counting the stock", e); return true; }
            counts++; ticks += Stopwatch.GetTimestamp() - t0; if ((counts < 4 || (counts & 255) == 0) && !Optimizations.OthersPatch(asked)) Compare(__instance);   /* (what another mod adds after the count would be added twice) */ return false;
        }

        // the game's own count, right after ours
        static void Compare(ResourceCounter r)
        {
            long t0 = Stopwatch.GetTimestamp(); compared++; var ours = new Dictionary<ThingDef, int>(r.countedAmounts); Off = true;
            try { r.UpdateResourceCounts(); } finally { Off = false; }
            foreach (var kv in r.countedAmounts) if (!ours.TryGetValue(kv.Key, out int n) || n != kv.Value) { wrong++; if (firstWrong == "") { firstWrong = $"{kv.Key.defName}: the game counts {kv.Value}, the rows {n}"; Log.Warning("[Gone to Plaid] The stock count was different and is switched off for this session: " + firstWrong); } Off = true; break; }
            compareTicks += Stopwatch.GetTimestamp() - t0;
        }
        static double Us(long t) => t * 1e6 / Stopwatch.Frequency;
        public static string Report(long t) => $"stock counts: {counts:N0} ({Us(ticks) / Math.Max(1, counts):0.0} µs each, {Us(ticks) / Math.Max(1, t):0.0} µs a tick), {things / (double)Math.Max(1, counts):N0} stacks each, rows made anew {rowsMade:N0}; the game's way {gameWay:N0}; compared {compared:N0} ({Us(compareTicks) / Math.Max(1, compared):N0} µs each), wrong {wrong}{(firstWrong == "" ? "" : ": " + firstWrong)}";
    }
}
