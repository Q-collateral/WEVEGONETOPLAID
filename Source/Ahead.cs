using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // Looking ahead. On a map of 7000 x 7000 every tick goes through 66,000 things that lie all over 30 GB of memory: 16,000 people and animals, 24,000 plants. The processor waits most of
    // the time, because nothing of the next one is in its own fast memory yet. Which ones come next is known, though: they are in the game's list. So while one is having its turn, the memory
    // of the ones after it is asked for, in steps: first the thing itself, a few turns later what it points to, then what that points to. Asking is all that happens: nothing is changed or
    // decided, no answer is used, the order stays the game's.
    public static unsafe class Ahead
    {
        const int First = 16, Second = 11, Third = 7, Fourth = 4; static bool on; static int plainAt = -1; public static long looks; public static void Zero() => looks = 0;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static void At<T>(ref T field) => Sse.Prefetch0(Unsafe.AsPointer(ref field));
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static void Of(object o) { if (o != null) Sse.Prefetch0(*(void**)Unsafe.AsPointer(ref o)); }
        // called for number j of the list, just before its turn
        public static void Look(List<Thing> l, int j)
        {
            if (j == 0 || plainAt != GenTicks.TicksGame) { plainAt = GenTicks.TicksGame; on = Sse.IsSupported && MapWork.Has(MapWork.Ahead) && l.Count > 256; if (on) looks += l.Count; } if (!on) return; int n = l.Count;
            if (j + First < n)
            {
                var t = l[j + First]; Of(t); At(ref t.positionInt); At(ref t.mapIndexOrState); At(ref t.def);
            }
            if (j + Second < n)
            {
                var t = l[j + Second]; var type = t.GetType();
                if (type == typeof(Pawn)) { var p = Unsafe.As<Pawn>(t); At(ref p.pather); At(ref p.jobs); At(ref p.health); At(ref p.stances); At(ref p.verbTracker); At(ref p.natives); At(ref p.mindState); At(ref p.roping); At(ref p.drawer); At(ref p.comps); PawnTick.Ahead(p, 0); }
                else if (t is Plant q) { At(ref q.growthInt); At(ref q.ageInt); Ground(t, false); }
                else if (t is ThingWithComps w) At(ref w.comps);
            }
            if (j + Third < n)
            {
                var t = l[j + Third]; var type = t.GetType();
                if (type == typeof(Pawn)) { var p = Unsafe.As<Pawn>(t); var f = p.pather; if (f != null) { At(ref f.nextCellCostLeft); At(ref f.destination); At(ref f.curPath); At(ref f.moving); } var b = p.jobs; if (b != null) { At(ref b.curDriver); At(ref b.curJob); At(ref b.jobsGivenThisTick); } if (p.health != null) At(ref p.health.healthState); PawnTick.Ahead(p, 1); }
                else if (t is Plant) Ground(t, true);
                else if (t is ThingWithComps w) Of(w.comps);
            }
            if (j + Fourth < n)
            {
                var t = l[j + Fourth];
                if (t.GetType() == typeof(Pawn)) { var p = Unsafe.As<Pawn>(t); var d = p.jobs?.curDriver; if (d != null) { At(ref d.curToilIndex); At(ref d.ticksLeftThisToil); At(ref d.toils); At(ref d.globalFailConditions); At(ref d.job); } PawnTick.Ahead(p, 2); }
            }
            if (j + 2 < n)
            {
                var t = l[j + 2];
                if (t.GetType() == typeof(Pawn)) { var d = Unsafe.As<Pawn>(t).jobs?.curDriver; if (d != null) { var s = d.toils; int k = d.curToilIndex; if (s != null && (uint)k < (uint)s.Count) { var x = s[k]; if (x != null) { At(ref x.defaultCompleteMode); At(ref x.tickAction); At(ref x.preTickActions); At(ref x.endConditions); } } } }
            }
        }
        // the ground a plant stands on: which region the tile is in (warmth) and what soil it is
        static Map map; static int mapNo = -1;
        static void Ground(Thing t, bool deeper)
        {
            int m = t.mapIndexOrState; if (m < 0) return; if (m != mapNo || map == null || map.Index != m) { var maps = Current.Game?.Maps; if (maps == null || m >= maps.Count) return; map = maps[m]; mapNo = m; } var c = t.positionInt; int i = c.z * map.cellIndices.sizeX + c.x; var g = map.regionGrid?.regionGrid; if (g == null || (uint)i >= (uint)g.Length) return;
            if (deeper) { Of(g[i]); return; } At(ref g[i]); var s = map.terrainGrid?.topGrid; if (s != null && (uint)i < (uint)s.Length) At(ref s[i]);
        }
        public static void Forget() { map = null; mapNo = -1; }
        public static bool put;
        [HarmonyPatch(typeof(TickList), nameof(TickList.Tick))]
        static class Patch
        {
            static bool Prepare() => PlaidMod.Settings.speedPawnTick;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                // "thing = list[i]; if (!thing.Destroyed)": in between
                var l = code.ToList(); int k = l.FindIndex(c => c.Calls(AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Destroyed)))); if (k < 5 || !l[k - 2].IsStloc() || !l[k - 4].IsLdloc() || !l[k - 5].IsLdloc()) { Log.Warning("[Gone to Plaid] The list of everything that ticks looks different in this game version; it isn't looked ahead."); return l; }
                l.InsertRange(k - 1, new[] { new CodeInstruction(l[k - 5].opcode, l[k - 5].operand), new CodeInstruction(l[k - 4].opcode, l[k - 4].operand), CodeInstruction.Call(typeof(Ahead), nameof(Look)) }); put = true; return l;
            }
        }
        public static string Report(long ticks) => looks == 0 ? "" : $"looked ahead for {looks / (double)Math.Max(1, ticks):N0} things a tick";
    }

    // Empty pockets. After a pawn's own tick the game lets everything it carries tick too: what is in its pockets, its hands, its weapon and its clothes. An animal has none of that, and still four objects and their
    // lists are opened for it every tick. Whoever was seen to carry nothing that ticks gets a mark; whatever gets into one of the four takes it away. Every 60 ticks it is looked at again.
    public static class Pockets
    {
        static byte[] empty = new byte[1 << 16]; static bool off; public static bool Every; static string why = ""; public static long passed, marked, late; public static void Zero() => passed = marked = 0; public static void Forget() => Array.Clear(empty);
        public static bool Empty(Pawn p, int now) { int i = p.thingIDNumber; if ((uint)i >= (uint)empty.Length || empty[i] == 0 || off || Every || (now + i) % 60 == 0 || !MapWork.Has(MapWork.Pockets)) return false; passed++; return true; }
        // looked at in full: nothing in there that ticks?
        public static void Seen(Pawn p, bool nothing)
        {
            int i = p.thingIDNumber; if (off || i < 0 || i > 64 << 20) return; if (i >= empty.Length) { if (!nothing) return; Array.Resize(ref empty, Math.Max(i + 1, empty.Length * 2)); }
            if (nothing) { if (empty[i] == 0) { empty[i] = 1; marked++; } return; } if (empty[i] == 0) return; empty[i] = 0; late++; off = true; why = p + " carried something that ticks without a word"; Log.Warning("[Gone to Plaid] Passing by empty pockets is off for this session: " + why);
        }
        static void Wake(Pawn p) { if (p == null) return; int i = p.thingIDNumber; if ((uint)i < (uint)empty.Length) empty[i] = 0; }
        [HarmonyPatch(typeof(ThingOwner), "NotifyAdded")]
        static class Patch
        {
            static bool Prepare() => PlaidMod.Settings.speedPawnTick;
            [HarmonyPriority(Priority.First)]
            static void Prefix(ThingOwner __instance)
            {
                switch (__instance.Owner) { case Pawn_InventoryTracker a: Wake(a.pawn); break; case Pawn_CarryTracker b: Wake(b.pawn); break; case Pawn_EquipmentTracker c: Wake(c.pawn); break; case Pawn_ApparelTracker d: Wake(d.pawn); break; case Pawn e: Wake(e); break; }
            }
        }
        public static string Report(long ticks) => passed == 0 ? "" : $"empty pockets passed by {passed / (double)Math.Max(1, ticks):N0} a tick, marked {marked:N0} times, found full without a word {late}{(why == "" ? "" : " (" + why + ")")}";
    }

    // Storage that isn't a zone or a shelf: graves, sarcophagi, crates. For everything that is to be carried away the game asks all of them on the map whether they would take it, the old ruins' too, thousands on a large
    // map; only then it sees that they don't belong to the colony. Here only the ones of this side are handed to it, in the same order; what it does with them is its own.
    public static class Holders
    {
        sealed class Kept { public int version = int.MinValue, changes = -1, looked; public List<IHaulDestination> all; public readonly List<(Faction of, List<IHaulDestination> l)> sides = new List<(Faction, List<IHaulDestination>)>(); }
        static readonly ConditionalWeakTable<HaulDestinationManager, Kept> kept = new ConditionalWeakTable<HaulDestinationManager, Kept>(); static readonly AccessTools.FieldRef<List<IHaulDestination>, int> versionOf = AccessTools.FieldRefAccess<List<IHaulDestination>, int>("_version"); static int changes; public static long asked, made, left, compared, wrong; public static bool Check; public static void Zero() => asked = made = left = compared = wrong = 0;
        static List<IHaulDestination> Make(List<IHaulDestination> all, Faction f) { var l = new List<IHaulDestination>(); for (int i = 0; i < all.Count; i++) { var d = all[i]; if (d is ISlotGroupParent || d is Thing t && t.Faction != f) continue; l.Add(d); } return l; }
        public static List<IHaulDestination> For(HaulDestinationManager m, Faction f)
        {
            var all = m.AllHaulDestinationsListInPriorityOrder; if (all.Count < 24 || !MapWork.Has(MapWork.Holders) || Environment.CurrentManagedThreadId != SpeedCaches.mainThread) return all; asked++; left += all.Count; var k = kept.GetValue(m, _ => new Kept()); int now = GenTicks.TicksGame;
            if (!ReferenceEquals(k.all, all) || k.version != versionOf(all) || k.changes != changes || now - k.looked > 2500 || now < k.looked) { if (Check && ReferenceEquals(k.all, all) && k.version == versionOf(all) && k.changes == changes) foreach (var (of, l) in k.sides) { compared++; if (!l.SequenceEqual(Make(all, of))) wrong++; } k.all = all; k.version = versionOf(all); k.changes = changes; k.looked = now; k.sides.Clear(); }
            foreach (var (of, l) in k.sides) if (ReferenceEquals(of, f)) return l; made++; var n = Make(all, f); k.sides.Add((f, n)); return n;
        }
        [HarmonyPatch]
        static class Patch_Side
        {
            static bool Prepare() => PlaidMod.Settings.speedMapSearch; static IEnumerable<MethodBase> TargetMethods() { foreach (var t in new[] { typeof(Thing) }.Concat(typeof(Thing).AllSubclasses())) foreach (var n in new[] { "SetFaction", "SetFactionDirect" }) { var m = AccessTools.DeclaredMethod(t, n); if (m != null && !m.IsAbstract) yield return m; } }
            static void Postfix(Thing __instance) { if (__instance is IHaulDestination) changes++; }
        }
        [HarmonyPatch(typeof(StoreUtility), nameof(StoreUtility.TryFindBestBetterNonSlotGroupStorageFor))]
        static class Patch
        {
            static bool Prepare() => PlaidMod.Settings.speedMapSearch;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase original)
            {
                var l = code.ToList(); int side = Array.FindIndex(original.GetParameters(), p => p.ParameterType == typeof(Faction)); int k = l.FindIndex(c => c.Calls(AccessTools.PropertyGetter(typeof(HaulDestinationManager), nameof(HaulDestinationManager.AllHaulDestinationsListInPriorityOrder)))); if (side < 0 || k < 0) { Log.Warning("[Gone to Plaid] Looking for a grave or crate looks different in this game version; left as it is."); return l; }
                l[k].opcode = OpCodes.Call; l[k].operand = AccessTools.Method(typeof(Holders), nameof(For)); l.Insert(k, new CodeInstruction(OpCodes.Ldarg_S, (byte)side) { labels = l[k].labels.ToList() }); l[k + 1].labels.Clear(); return l;
            }
        }
        public static string Report() => asked == 0 ? "" : $"storage without tiles: asked {asked:N0} times, {left / (double)asked:N0} on the map each time, lists made {made:N0}{(compared > 0 ? $", compared {compared:N0}, wrong {wrong}" : "")}";
    }
}
