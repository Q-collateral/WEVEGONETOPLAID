using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI.Group;

namespace GoneToPlaid
{
    // Which storage groups are full. In a big colony most storage is full, so most searches for a storage cell find
    // nothing, and the game checks every cell of every group to find that out. A storage cell takes a thing only when
    // it holds fewer items than it allows, or holds a part-filled stack the thing can join (always the same kind of
    // thing). So a group in which every cell is at its item limit, with no part-filled stack of the thing's kind, can't
    // take it, and every cell check the game would make comes out "no". Here each group's fill is kept: whether any
    // cell has room, and the kinds of part-filled stacks in it. It's worked out again, when next needed, after anything
    // is put in or taken out of one of its cells, a stack is split, an offering is consumed, or the group's cells change,
    // and in any case every 60 ticks. Every 64th "full" answer is checked against the game's own cell test, and any
    // difference switches this off for the session (and is logged).
    public static class StorageRoom
    {
        sealed class Fill
        {
            public bool dirty = true, full; public int listVersion = int.MinValue, count = -1, epoch = -1;
            public readonly HashSet<ThingDef> partial = new HashSet<ThingDef>();
            public StockCount.Row row; public StorageBits.Table table; public int at; public readonly List<int> marked = new List<int>();     // its bit in the row of all storages
            public void Unknown() { if (table != null) table.known[at >> 6] &= ~(1UL << (at & 63)); }
        }
        internal static bool Usable => On;
        internal static bool Watching => PlaidMod.Settings?.speedStorageRoom ?? true;     // the game tells when something comes or goes
        internal static StockCount.Row RowOf(SlotGroup g) { var f = fills.GetValue(g, _ => new Fill()); return f.row ??= new StockCount.Row(); }
        internal static void Link(SlotGroup g, StorageBits.Table t, int i) { var f = fills.GetValue(g, _ => new Fill()); f.table = t; f.at = i; f.marked.Clear(); }
        internal static int Epoch() { int now = Find.TickManager?.TicksGame ?? 0; if (now - lastEpochTick >= 60 || now < lastEpochTick) { epoch++; lastEpochTick = now; } return epoch; }
        internal static bool HasRoom(List<IntVec3> cells, Map map, Thing t, out IntVec3 at) { for (int i = 0; i < cells.Count; i++) if (noBlockers(cells[i], map, t)) { at = cells[i]; return true; } at = default; return false; }
        internal static void DirtyGroup(SlotGroup sg) { if (sg != null && fills.TryGetValue(sg, out var f)) { f.dirty = true; f.Unknown(); if (f.row != null) f.row.dirty = true; } }
        static readonly ConditionalWeakTable<object, Fill> fills = new ConditionalWeakTable<object, Fill>();
        static int epoch, lastEpochTick = -1;
        static long answers;
        public static long fullAnswers, recomputed, verified, mismatches;
        public static bool disabled; public static string disabledWhy;
        static readonly Func<IntVec3, Map, Thing, bool> noBlockers = AccessTools.MethodDelegate<Func<IntVec3, Map, Thing, bool>>(AccessTools.Method(typeof(StoreUtility), "NoStorageBlockersIn"));

        static bool On => !disabled && (PlaidMod.Settings?.speedStorageRoom ?? true);

        // true: no cell of the group can take t (the game's cell checks would all say no)
        internal static bool CantTake(ISlotGroup g, List<IntVec3> cells, Map map, Thing t)
        {
            if (!On || g == null || cells == null || map == null || t?.def == null) return false;
            Epoch(); var f = fills.GetValue(g, _ => new Fill());
            int v = ListVersion<IntVec3>.Of(cells);
            if (f.dirty || f.epoch != epoch || f.listVersion != v || f.count != cells.Count) { Recompute(f, cells, map, v); f.table?.Filled(f.at, f.full, f.partial, f.marked); }
            else if (f.table != null && !f.table.Knows(f.at)) f.table.Filled(f.at, f.full, f.partial, f.marked);
            if (!f.full || f.partial.Contains(t.def)) return false;
            fullAnswers++;
            if ((++answers & 63) == 0) Verify(cells, map, t);
            return !disabled;
        }

        static void Recompute(Fill f, List<IntVec3> cells, Map map, int v)
        {
            recomputed++;
            f.partial.Clear(); f.full = true;
            var grid = map.thingGrid;
            for (int i = 0; i < cells.Count; i++)
            {
                var c = cells[i];
                var list = grid.ThingsListAt(c);
                int items = 0;
                for (int k = 0; k < list.Count; k++)
                {
                    var th = list[k];
                    if (th.def.category == ThingCategory.Item) items++;
                    if (th.def.EverStorable(false) && th.stackCount < th.def.stackLimit) f.partial.Add(th.def);
                }
                if (items < c.GetMaxItemsAllowedInCell(map)) { f.full = false; break; }
            }
            f.dirty = false; f.epoch = epoch; f.listVersion = v; f.count = cells.Count;
        }

        // the game's own cell test, for every cell: none may take the thing
        static void Verify(List<IntVec3> cells, Map map, Thing t)
        {
            verified++;
            for (int i = 0; i < cells.Count; i++)
            {
                if (!noBlockers(cells[i], map, t)) continue;
                mismatches++;
                disabled = true;
                disabledWhy = $"a group counted as full had room for {t.LabelCap} at {cells[i]}";
                Log.Warning("[Gone to Plaid] Full-storage check switched off for this session: " + disabledWhy + ". Please report it on the mod's page.");
                return;
            }
        }

        internal static void Dirty(Map map, IntVec3 c)
        {
            var hdm = map?.haulDestinationManager;
            if (hdm == null || !c.InBounds(map)) return;
            var sg = hdm.SlotGroupAt(c);
            if (sg == null) return;
            if (fills.TryGetValue(sg, out var f)) { f.dirty = true; f.Unknown(); if (f.row != null) f.row.dirty = true; }
            var stg = sg.StorageGroup;
            if (stg != null && fills.TryGetValue(stg, out var f2)) f2.dirty = true;
        }

        static readonly AccessTools.FieldRef<ThingGrid, Map> mapOf = AccessTools.FieldRefAccess<ThingGrid, Map>("map");

        // anything put in or taken out of a cell (the public Register/Deregister: big enough never to be inlined
        // into their callers, so every call is seen)
        [HarmonyPatch]
        static class Patch_Grid
        {
            static bool Prepare() => PlaidMod.Settings.speedStorageRoom;
            static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(ThingGrid), nameof(ThingGrid.Register));
                yield return AccessTools.Method(typeof(ThingGrid), nameof(ThingGrid.Deregister));
            }
            static void Postfix(ThingGrid __instance, Thing t)
            {
                if (!On || t?.def == null) return;
                var map = mapOf(__instance);
                if (t.def.size.x == 1 && t.def.size.z == 1) { Dirty(map, t.Position); return; }
                foreach (var c in t.OccupiedRect()) Dirty(map, c);
            }
        }

        // a stack made smaller where it lies
        [HarmonyPatch]
        static class Patch_Split
        {
            static bool Prepare() => PlaidMod.Settings.speedStorageRoom;
            static IEnumerable<MethodBase> TargetMethods()
            {
                var seen = new HashSet<MethodBase>();
                foreach (var t in new[] { typeof(Thing) }.Concat(typeof(Thing).AllSubclassesNonAbstract()))
                {
                    MethodInfo m = null;
                    try { m = AccessTools.DeclaredMethod(t, nameof(Thing.SplitOff), new[] { typeof(int) }); } catch { }
                    if (m != null && m.GetMethodBody() != null && seen.Add(m)) yield return m;
                }
            }
            static void Prefix(Thing __instance) { if (On && __instance.Spawned) Dirty(__instance.Map, __instance.Position); }
        }

        // the one place the game takes from a stack where it lies without splitting it (an Anomaly ritual's offering)
        [HarmonyPatch(typeof(PsychicRitualToil_InvokeHorax), nameof(PsychicRitualToil_InvokeHorax.ConsumeRequiredOffering))]
        static class Patch_Offering
        {
            static bool Prepare() => PlaidMod.Settings.speedStorageRoom;
            static void Postfix() => epoch++;
        }

        public static string Summary() => disabled ? "switched off: " + disabledWhy
            : $"{fullAnswers:N0} full groups passed over, {recomputed:N0} fills worked out, {verified:N0} checked against the game ({mismatches} differences)";
    }
}
