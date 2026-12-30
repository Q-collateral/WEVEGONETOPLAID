using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // Carrying something on the way. Whoever sets out on a longer way asks whether he could take a thing along (Pawn_JobTracker.TryOpportunisticJob). The game goes through everything on the map that is to be hauled, takes two
    // or three square roots for each, and drops what is more than 30 tiles away: people x things, however large the map is. For the few that are left it looks for the best storage of the whole map, the most expensive part by far
    // (130 of 145 ms on 7000 x 7000), and mostly throws the answer away, because that storage isn't near the place he is going to (94 of 100 times in a small colony).
    // Here the game is handed only what can still pass, in its own order, and does the rest itself:
    //   1. the things within reach come from the bitmap that MapSearch keeps of "needs hauling" (81 numbers at most, whatever lies on the rest of the map);
    //   2. the limits are compared squared, without roots, a hair wider than the game's: what is close to a limit is left to the game;
    //   3. which storage lies near his goal is looked up once (StorageBits, Holders). None: nothing on the way can be of use, and that was all;
    //   4. otherwise a thing is handed on only if one of those would take it and isn't known to be full. That is asked when the game comes to it, so nothing is asked after it has found something.
    public static class OnTheWay
    {
        public static bool Put, Check; public static long asked, listed, near, handed, noStorage, nowhere, compared, wrong; public static string first = "";
        public static void Zero() { asked = listed = near = handed = noStorage = nowhere = compared = wrong = 0; first = ""; }
        static bool looked, others; static int lookedAt; const double Hair = 1.00001;

        // may the way over this thing (a, b: the two parts of it, squared) be as short as the limit (squared)? Squared once more instead of two roots
        internal static bool Within(double a, double b, double limit2) { double l = limit2 * Hair, s = l - a - b; return s >= 0 && 4 * a * b <= s * s * Hair; }

        // another mod that has its own word on storage may find places that aren't in the game's lists: then its search decides, as before
        static bool Others()
        {
            int now = GenTicks.TicksGame / 2500; if (looked && now == lookedAt) return others; looked = true; lookedAt = now; others = false;
            foreach (var n in new[] { "TryFindBestBetterStorageFor", "TryFindBestBetterStoreCellFor", "TryFindBestBetterStoreCellForWorker", "TryFindBestBetterNonSlotGroupStorageFor", "CurrentStoragePriorityOf" }) foreach (var m in AccessTools.GetDeclaredMethods(typeof(StoreUtility))) if (m.Name == n && Optimizations.OthersPatch(m, ModCompat.For.Storage | ModCompat.For.Way)) others = true; return others;
        }

        // what is handed to the game: it asks for one after the other and stops at the first that suits
        sealed class Handed : ICollection<Thing>, IEnumerator<Thing>
        {
            public Thing[] got = new Thing[64]; public int[] place = new int[64]; public int n, at; public bool open, ask; public Map map; public IntVec3 from, to; public double most, whole, trip2; public HashSet<Thing> h; public readonly List<int> stores = new List<int>(); public readonly List<IHaulDestination> holders = new List<IHaulDestination>();
            public void Look(Thing t)
            {
                var c = t.Position; double a = (c - from).LengthHorizontalSquared; if (a > most || !Within(a, (c - to).LengthHorizontalSquared, whole)) return;
                if (n == got.Length) { Array.Resize(ref got, n * 2); Array.Resize(ref place, n * 2); } got[n] = t; place[n++] = MapSearch.PlaceIn(h, t);
            }
            // is there a storage near his goal that could take it?
            public bool Useful(Thing t)
            {
                var now = StoreUtility.CurrentStoragePriorityOf(t, false); double a = (t.Position - from).LengthHorizontalSquared; if (StorageBits.Might(map, t, now, to, a, trip2, stores)) return true;
                for (int i = 0; i < holders.Count; i++) if (Within(a, (holders[i].Position - to).LengthHorizontalSquared, trip2) && holders[i].GetStoreSettings().Priority > now) return true; return false;
            }
            public Thing Current { get; private set; }
            object IEnumerator.Current => Current;
            public bool MoveNext() { while (at < n) { var t = got[at++]; if (ask && !Useful(t)) { noStorage++; continue; } handed++; Current = t; return true; } Dispose(); return false; }
            public void Dispose() { if (!open) return; Array.Clear(got, 0, n); n = 0; h = null; map = null; Current = null; holders.Clear(); open = false; }
            public void Reset() => at = 0;
            public IEnumerator<Thing> GetEnumerator() => this; IEnumerator IEnumerable.GetEnumerator() => this;
            public int Count => n; public bool IsReadOnly => true; public void Add(Thing t) => throw new NotSupportedException(); public void Clear() => throw new NotSupportedException(); public bool Remove(Thing t) => throw new NotSupportedException(); public bool Contains(Thing t) => Array.IndexOf(got, t, 0, n) >= 0; public void CopyTo(Thing[] a, int i) => Array.Copy(got, 0, a, i, n);
        }
        static Handed one = new Handed();

        public static ICollection<Thing> Near(ListerHaulables lister, Pawn p, IntVec3 to, float trip)
        {
            var all = lister.ThingsPotentiallyNeedingHauling(); if (!(all is HashSet<Thing> h) || !MapSearch.On || !MapWork.Has(MapWork.Way) || Environment.CurrentManagedThreadId != SpeedCaches.mainThread || p.HostFaction != null || p.Faction != Faction.OfPlayer) return all; if (one.open) one = new Handed(); var o = one;
            try
            {
                asked++; listed += h.Count; var from = p.Position; var map = p.Map; o.open = true; o.h = h; o.map = map; o.from = from; o.to = to; o.n = o.at = 0; double t2 = o.trip2 = (from - to).LengthHorizontalSquared; double most = o.most = Math.Min(900, t2 * 0.25 * Hair); o.whole = t2 * 2.89;
                var m = h.Count < 48 ? null : MapSearch.Haulables(map, h); if (m == null) foreach (var t in h) o.Look(t);
                else
                {
                    int r = (int)Math.Min(30f, trip * 0.5f + 1f); var b = m.bits; int x0 = Math.Max(0, from.x - r) >> 3, x1 = Math.Min(b.w - 1, from.x + r) >> 3, z0 = Math.Max(0, from.z - r) >> 3, z1 = Math.Min(b.h - 1, from.z + r) >> 3;
                    for (int bz = z0; bz <= z1; bz++) for (int bx = x0; bx <= x1; bx++) for (ulong v = b.t[b.BoxAt(bx, bz)]; v != 0; v &= v - 1)
                    {
                        int k = BitOperations.TrailingZeroCount(v), x = bx << 3 | k & 7, z = bz << 3 | k >> 3; double dx = x - from.x, dz = z - from.z; if (dx * dx + dz * dz > most) continue;
                        var l = map.thingGrid.ThingsListAtFast(z * b.w + x); for (int i = 0; i < l.Count; i++) { var t = l[i]; var c = t.Position; if (c.x == x && c.z == z && h.Contains(t)) o.Look(t); }
                    }
                    for (int i = 0; i < m.odd.Count; i++) if (h.Contains(m.odd[i])) o.Look(m.odd[i]);
                }
                near += o.n; o.ask = o.n > 0 && !Others() && !ModCompat.Carriers(map); if (o.ask) Stores(o, p, to, t2);
                if (o.n > 1) Array.Sort(o.place, o.got, 0, o.n); if (Check) return Compared(o, h, p, map, from, to, trip); if (o.n == 0) { o.Dispose(); return Array.Empty<Thing>(); } return o;
            }
            catch (Exception e) { o.Dispose(); MapWork.Fail("carrying on the way", e); MapWork.Parts &= ~MapWork.Way; return all; }
        }

        // The storage has to lie within 50 tiles and 0.6 of the way from his goal, and the way to the thing and from the storage to the goal together may not be longer than the way itself
        static void Stores(Handed o, Pawn p, IntVec3 to, double t2)
        {
            double limit = Math.Min(2500, t2 * 0.36 * Hair); bool known = StorageBits.NearGoal(o.map, p.Faction, to, limit, o.stores); o.holders.Clear(); if (!known) { o.ask = false; return; }
            var l = Holders.For(o.map.haulDestinationManager, p.Faction); for (int i = 0; i < l.Count; i++) { var d = l[i]; if (!(d is ISlotGroupParent) && (d.Position - to).LengthHorizontalSquared <= limit) o.holders.Add(d); }
            if (o.stores.Count == 0 && o.holders.Count == 0) { nowhere++; noStorage += o.n; Array.Clear(o.got, 0, o.n); o.n = 0; }
        }
        static readonly List<Thing> passed = new List<Thing>();
        static ICollection<Thing> Compared(Handed o, HashSet<Thing> h, Pawn p, Map map, IntVec3 from, IntVec3 to, float trip) { passed.Clear(); while (o.MoveNext()) passed.Add(o.Current); o.Dispose(); Compare(h, p, map, from, to, trip); return passed.ToArray(); }

        // everything the game would have looked at, with its own comparisons: nothing may be missing that passes them all, and the order has to be the same
        static void Compare(HashSet<Thing> h, Pawn p, Map map, IntVec3 from, IntVec3 to, float trip)
        {
            compared++; int at = 0; foreach (var t in h)
            {
                if (at < passed.Count && ReferenceEquals(passed[at], t)) { at++; continue; } float a = from.DistanceTo(t.Position); if (a > 30f || a > trip * 0.5f || a + t.Position.DistanceTo(to) > trip * 1.7f) continue;
                bool yes = false; Rand.PushState(); try
                {
                    if (StoreUtility.TryFindBestBetterStorageFor(t, p, map, StoreUtility.CurrentStoragePriorityOf(t, false), p.Faction, out var cell, out var d, true))
                    { if (!(d is ISlotGroupParent)) cell = d.Position; float s = cell.DistanceTo(to); yes = !(s > 50f || s > trip * 0.6f || a + t.Position.DistanceTo(cell) + s > trip * 1.7f || a + s > trip); }
                }
                finally { Rand.PopState(); }
                if (yes) { wrong++; if (first == "") first = $"{t} at {t.Position} for {p} from {from} to {to}"; }
            }
            if (at != passed.Count) { wrong++; if (first == "") first = $"the order for {p} from {from} to {to}"; }
        }

        [HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryOpportunisticJob))]
        static class Patch
        {
            static bool Prepare() => PlaidMod.Settings.speedMapSearch;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); var far = AccessTools.Method(typeof(IntVec3Utility), nameof(IntVec3Utility.DistanceTo)); var list = AccessTools.Method(typeof(ListerHaulables), nameof(ListerHaulables.ThingsPotentiallyNeedingHauling));
                int d = l.FindIndex(c => c.Calls(far)), k = l.FindIndex(c => c.Calls(list)); if (d < 1 || k < d || l.FindLastIndex(c => c.Calls(list)) != k || !l[d - 1].IsLdloc() || !l[d + 1].IsStloc()) { Log.Warning("[Gone to Plaid] Carrying things on the way looks different in this game version; it is left as it is."); return l; }
                var trip = l[d + 1]; var load = trip.opcode == OpCodes.Stloc_0 ? new CodeInstruction(OpCodes.Ldloc_0) : trip.opcode == OpCodes.Stloc_1 ? new CodeInstruction(OpCodes.Ldloc_1) : trip.opcode == OpCodes.Stloc_2 ? new CodeInstruction(OpCodes.Ldloc_2) : trip.opcode == OpCodes.Stloc_3 ? new CodeInstruction(OpCodes.Ldloc_3) : new CodeInstruction(trip.opcode == OpCodes.Stloc ? OpCodes.Ldloc : OpCodes.Ldloc_S, trip.operand);
                l[k].opcode = OpCodes.Call; l[k].operand = AccessTools.Method(typeof(OnTheWay), nameof(Near)); l.InsertRange(k, new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(typeof(Pawn_JobTracker), "pawn")), new CodeInstruction(l[d - 1].opcode, l[d - 1].operand), load }); Put = true; return l;
            }
        }
        public static string Report() => asked == 0 ? "" : $"something to carry on the way: asked {asked:N0} times, {listed / (double)asked:N0} things to be hauled on the map each time, {near / (double)asked:0.00} of them near, no storage near the goal in {100.0 * nowhere / asked:0} of 100 ways; {noStorage:N0} things passed by for want of one, {handed / (double)asked:0.00} each time handed to the game{(compared > 0 ? $"; compared {compared:N0}, wrong {wrong}{(first == "" ? "" : " (" + first + ")")}" : "")}";
    }
}
