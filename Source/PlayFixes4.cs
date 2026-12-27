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
    // ------------------------------------------------------------------------------------------------------------
    // Bills that may mix ingredients sort the ingredients found by value per unit, then by distance. The game's sort
    // works both out again on every comparison (the value is a stat, so each comparison worked out two stats): 13% of
    // tick time at 350 colonists. Here each ingredient's value and distance are worked out once, then sorted with the
    // same comparison by the same sort routine, so the order comes out the same, ties included.
    [HarmonyPatch]
    public static class BillIngredientSortKeys
    {
        struct Entry { public float k; public int t; public Thing x; }
        [ThreadStatic] static Entry[] buf;
        [ThreadStatic] static Dictionary<ThingDef, float> valueOfDef;
        static readonly Comparison<Entry> compare = Compare;
        public static long sorts, items;

        static bool Prepare() => PlaidMod.Settings.speedIngredientSort;
        static MethodBase TargetMethod() => AccessTools.Method(typeof(WorkGiver_DoBill), "TryFindBestBillIngredientsInSet_AllowMix");

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var target = AccessTools.GetDeclaredMethods(typeof(GenCollection)).First(m => m.Name == nameof(GenCollection.SortBy) && m.GetGenericArguments().Length == 3)
                .MakeGenericMethod(typeof(Thing), typeof(float), typeof(int));
            var mine = AccessTools.Method(typeof(BillIngredientSortKeys), nameof(SortBy));
            var list = code.ToList();
            int n = 0;
            foreach (var ci in list) if (ci.Calls(target)) { ci.operand = mine; n++; }
            if (n != 1) Log.Warning("[Gone to Plaid] Bill ingredient sort: found " + n + " sorts (expected 1).");
            return list;
        }

        // the game's comparison: by the first key unless the two are Equal, then by the second
        static int Compare(Entry a, Entry b) => !a.k.Equals(b.k) ? a.k.CompareTo(b.k) : a.t.CompareTo(b.t);

        public static void SortBy(List<Thing> list, Func<Thing, float> selector, Func<Thing, int> thenBy)
        {
            int n = list.Count;
            if (n <= 1) return;
            var b = buf;
            if (b == null || b.Length < n) buf = b = new Entry[Math.Max(n, 64)];
            for (int i = 0; i < n; i++)
            {
                var x = list[i];
                b[i].x = x; b[i].k = selector(x); b[i].t = thenBy(x);
            }
            // List<T>.Sort(Comparison) and Span<T>.Sort(Comparison) are the same introspective sort
            new Span<Entry>(b, 0, n).Sort(compare);
            for (int i = 0; i < n; i++) { list[i] = b[i].x; b[i].x = null; }
            sorts++; items += n;
        }

        // the same keys for the first n things: is the order fixed by them alone, or are some equally good and equally far? (EnoughYet)
        static int Keys(List<Thing> list, int n, Bill bill, IntVec3 root)
        {
            var b = buf; if (b == null || b.Length < n) buf = b = new Entry[Math.Max(n, 64)]; var value = bill.recipe.IngredientValueGetter;
            for (int i = 0; i < n; i++) { var x = list[i]; b[i].x = x; b[i].k = value.ValuePerUnitOf(x.def); b[i].t = (x.Position - root).LengthHorizontalSquared; } return n;
        }
        static Bill lastBill; static IntVec3 lastRoot;
        internal static bool Ties(List<Thing> list, Bill bill, IntVec3 root)
        {
            lastBill = bill; lastRoot = root; int n = Keys(list, list.Count, bill, root); var b = buf; new Span<Entry>(b, 0, n).Sort(compare); bool ties = false; for (int i = 1; i < n && !ties; i++) ties = b[i].t == b[i - 1].t && b[i].k.Equals(b[i - 1].k); for (int i = 0; i < n; i++) b[i].x = null; return ties;
        }
        internal static void SortFirst(List<Thing> list, int n) { if (n <= 1) return; Keys(list, n, lastBill, lastRoot); var b = buf; new Span<Entry>(b, 0, n).Sort(compare); for (int i = 0; i < n; i++) { list[i] = b[i].x; b[i].x = null; } sorts++; items += n; }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Finding a better storage cell for a thing goes through every storage group of a high enough priority (266 on
    // the 350-colonist map) and, for each one that accepts the thing, through its cells, skipping cells farther than
    // the best found so far. Once a close cell is found, most groups have no cell close enough, but each is still
    // asked whether it accepts the thing and each of its cells is measured. Here each group's cells are kept as a box,
    // and a group whose box is wholly farther than the best cell found is passed over. The acceptance check is skipped
    // too, except when the game would draw a random number after it (when it asks for an accurate result), so the
    // random sequence and every result stay the same.
    [HarmonyPatch]
    public static class StorageSearchPrune
    {
        sealed class Box { public int version, count, minX, maxX, minZ, maxZ; }
        static readonly ConditionalWeakTable<List<IntVec3>, Box> boxes = new ConditionalWeakTable<List<IntVec3>, Box>();
        public static long groups, pruned, prunedAfterCheck, full, fullAfterCheck;

        static bool Prepare() => PlaidMod.Settings.speedStoragePrune;
        static MethodBase TargetMethod() => AccessTools.Method(typeof(StoreUtility), "TryFindBestBetterStoreCellForWorker");

        static Box BoxOf(List<IntVec3> cells)
        {
            int v = ListVersion<IntVec3>.Of(cells), n = cells.Count;
            if (boxes.TryGetValue(cells, out var b) && b.version == v && b.count == n) return b;
            var nb = new Box { version = v, count = n, minX = int.MaxValue, maxX = int.MinValue, minZ = int.MaxValue, maxZ = int.MinValue };
            for (int i = 0; i < n; i++)
            {
                var c = cells[i];
                if (c.x < nb.minX) nb.minX = c.x; if (c.x > nb.maxX) nb.maxX = c.x;
                if (c.z < nb.minZ) nb.minZ = c.z; if (c.z > nb.maxZ) nb.maxZ = c.z;
            }
            boxes.AddOrUpdate(cells, nb);
            return nb;
        }

        internal static (int x0, int z0, int x1, int z1) Around(List<IntVec3> cells) { if (cells == null || cells.Count == 0) return (int.MaxValue / 4, int.MaxValue / 4, int.MaxValue / 4, int.MaxValue / 4); var b = BoxOf(cells); return (b.minX, b.minZ, b.maxX, b.maxZ); }

        // true when every cell is farther than the best so far (so the game's loop would pass over all of them)
        static bool AllFarther(List<IntVec3> cells, IntVec3 a, float closest)
        {
            if (cells.Count == 0) return true;
            long d2 = BoxDistSq(cells, a);
            if (d2 > int.MaxValue) return true;
            return (float)(int)d2 > closest;
        }

        // the squared distance from a to the nearest point of the box around the cells (no cell is nearer)
        internal static long BoxDistSq(List<IntVec3> cells, IntVec3 a)
        {
            var b = BoxOf(cells);
            long dx = a.x < b.minX ? b.minX - a.x : a.x > b.maxX ? a.x - b.maxX : 0;
            long dz = a.z < b.minZ ? b.minZ - a.z : a.z > b.maxZ ? a.z - b.maxZ : 0;
            return dx * dx + dz * dz;
        }

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(Thing t, Pawn carrier, Map map, Faction faction, ISlotGroup slotGroup, bool needAccurateResult, ref IntVec3 closestSlot, ref float closestDistSquared, ref StoragePriority foundPriority)
        {
            if (slotGroup == null || t == null) return true; if (Floors.On && Floors.Of(map) != null) return true;      // on other floors a straight line says nothing
            bool spawned = t.SpawnedOrAnyParentSpawned;
            if (!spawned && carrier == null) return true;           // the game's own way, errors included
            var cells = slotGroup.CellsList;
            if (cells == null) return true;
            groups++;
            IntVec3 a = spawned ? t.PositionHeld : carrier.PositionHeld;
            int num;
            int count = cells.Count;
            if (!needAccurateResult)
            {
                // no random number either way: a group that can't get closer is passed over entirely
                if (AllFarther(cells, a, closestDistSquared)) { pruned++; return false; }
                if (StorageRoom.CantTake(slotGroup, cells, map, t)) { full++; return false; }
                if (!AcceptCache.Accepts(slotGroup.Settings, t)) return false;
                num = 0;
            }
            else
            {
                // accurate result: the game draws a random number for every group that accepts the thing, so ask first
                if (!AcceptCache.Accepts(slotGroup.Settings, t)) return false;
                num = Mathf.FloorToInt(count * Rand.Range(0.005f, 0.018f));
            }
            if (AllFarther(cells, a, closestDistSquared)) { prunedAfterCheck++; return false; }
            if (StorageRoom.CantTake(slotGroup, cells, map, t)) { fullAfterCheck++; return false; }
            // the rest of the game's loop, unchanged
            for (int i = 0; i < count; i++)
            {
                IntVec3 c = cells[i];
                float d = (a - c).LengthHorizontalSquared;
                if (d > closestDistSquared) continue;
                if (!StoreUtility.IsGoodStoreCell(c, map, t, carrier, faction)) continue;
                closestSlot = c;
                closestDistSquared = d;
                foundPriority = slotGroup.Settings.Priority;
                if (i >= num) break;
            }
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Drawing visual effects: for each fleck the game copies it out of its list and draws the copy (flecks are large
    // structs, so at 350 colonists the copying alone was 3% of the main thread). Drawing changes one thing on the
    // copy, the height it is drawn at, which the game then throws away with the copy. Here the thrown and static
    // flecks are drawn where they lie and that height is put back after, so each fleck is left exactly as the game
    // leaves it. Other kinds of fleck system (a mod's, or one with its own drawing) are drawn the game's way.
    [HarmonyPatch(typeof(FleckManager), nameof(FleckManager.FleckManagerDraw))]
    public static class FleckDrawInPlace
    {
        public static long thrown, statics, other;
        static bool Prepare() => PlaidMod.Settings.speedFleckDraw;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var draw = AccessTools.Method(typeof(FleckSystem), nameof(FleckSystem.Draw));
            var mine = AccessTools.Method(typeof(FleckDrawInPlace), nameof(DrawOne));
            var list = code.ToList();
            int n = 0;
            foreach (var ci in list) if (ci.Calls(draw)) n++;
            if (n != 1) { Log.Warning("[Gone to Plaid] Fleck drawing: found " + n + " draw calls (expected 1); left as it is."); return list; }
            foreach (var ci in list) if (ci.Calls(draw)) { ci.opcode = OpCodes.Call; ci.operand = mine; }
            return list;
        }

        static readonly AccessTools.FieldRef<FleckSystemBase<FleckThrown>, List<FleckThrown>> thrownReal = AccessTools.FieldRefAccess<FleckSystemBase<FleckThrown>, List<FleckThrown>>("dataRealtime");
        static readonly AccessTools.FieldRef<FleckSystemBase<FleckThrown>, List<FleckThrown>> thrownGame = AccessTools.FieldRefAccess<FleckSystemBase<FleckThrown>, List<FleckThrown>>("dataGametime");
        static readonly AccessTools.FieldRef<FleckSystemBase<FleckStatic>, List<FleckStatic>> staticReal = AccessTools.FieldRefAccess<FleckSystemBase<FleckStatic>, List<FleckStatic>>("dataRealtime");
        static readonly AccessTools.FieldRef<FleckSystemBase<FleckStatic>, List<FleckStatic>> staticGame = AccessTools.FieldRefAccess<FleckSystemBase<FleckStatic>, List<FleckStatic>>("dataGametime");
        static readonly AccessTools.FieldRef<List<FleckThrown>, FleckThrown[]> thrownItems = AccessTools.FieldRefAccess<List<FleckThrown>, FleckThrown[]>("_items");
        static readonly AccessTools.FieldRef<List<FleckStatic>, FleckStatic[]> staticItems = AccessTools.FieldRefAccess<List<FleckStatic>, FleckStatic[]>("_items");

        static bool broken;
        public static void DrawOne(FleckSystem s, DrawBatch batch)
        {
            if (broken) { s.Draw(batch); return; }
            try { DrawOneInner(s, batch); }
            catch (Exception e)
            {
                broken = true;
                Log.Warning("[Gone to Plaid] Fleck drawing in place switched off for this session: " + e.Message);
            }
        }

        static void DrawOneInner(FleckSystem s, DrawBatch batch)
        {
            var t = s.GetType();
            if (t == typeof(FleckSystemThrown))
            {
                if (WorldComponent_GravshipController.GravshipRenderInProgess) return;   // what FleckSystem.Draw does first
                var sys = (FleckSystemBase<FleckThrown>)s;
                InitGraphics(s);
                DrawThrown(thrownReal(sys), batch);
                DrawThrown(thrownGame(sys), batch);
                thrown++;
                return;
            }
            if (t == typeof(FleckSystemStatic))
            {
                if (WorldComponent_GravshipController.GravshipRenderInProgess) return;
                var sys = (FleckSystemBase<FleckStatic>)s;
                InitGraphics(s);
                DrawStatic(staticReal(sys), batch);
                DrawStatic(staticGame(sys), batch);
                statics++;
                return;
            }
            other++;
            s.Draw(batch);
        }

        static void InitGraphics(FleckSystem s)
        {
            foreach (FleckDef def in s.handledDefs)
            {
                if (def.graphicData != null) def.graphicData.ExplicitlyInitCachedGraphic();
                if (def.randomGraphics == null) continue;
                foreach (GraphicData g in def.randomGraphics) g.ExplicitlyInitCachedGraphic();
            }
        }

        static void DrawThrown(List<FleckThrown> list, DrawBatch batch)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (i >= list.Count) throw new ArgumentOutOfRangeException("index");
                ref FleckThrown f = ref thrownItems(list)[i];
                if (SmokeAtOnce.One(ref f.baseData, batch)) continue;
                float y = f.baseData.position.worldPosition.y;
                f.Draw(batch);
                f.baseData.position.worldPosition.y = y;
            }
        }

        static void DrawStatic(List<FleckStatic> list, DrawBatch batch)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (i >= list.Count) throw new ArgumentOutOfRangeException("index");
                ref FleckStatic f = ref staticItems(list)[i];
                if (SmokeAtOnce.One(ref f, batch)) continue;
                float y = f.position.worldPosition.y;
                f.Draw(batch);
                f.position.worldPosition.y = y;
            }
        }
    }
}
