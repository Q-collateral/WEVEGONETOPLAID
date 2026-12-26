using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Where to put a thing. The game goes through all storage in order of priority (StoreUtility.TryFindBestBetterStoreCellFor): every
    // stockpile and shelf is asked for its settings, its priority, its owner and whether it takes the thing, and then for a good tile. Here three rows of
    // bits, one bit per storage in the game's own order, say which of them need asking at all: "its list allows this kind", "it is known to be full" and "a
    // part-filled stack of this kind lies in it". Full storage without such a stack can't take the thing and is passed over, 64 at a time. The game
    // draws one random number for every storage that would accept the thing, full or not; the ones passed over are counted and drawn as well, so
    // the others get the same numbers and the same tile is found. What is done with each storage that is asked is the game's.
    public static class StorageBits
    {
        internal sealed class Table
        {
            public Map map; public List<SlotGroup> src; public int version, epoch, room = -1, words, look; public bool sorted; public SlotGroup[] g; public StorageSettings[] set; public StoragePriority[] prio; public Faction[] fac; public (int, int, int)[] stamp, parentStamp; public (int x0, int z0, int x1, int z1)[] box; public int boxes, lookBox;
            public ulong[][] byDef, sure, part; public ulong[] known, full, odd, mine; public Faction mineFor; public bool mineMade; public int[] atLeast;
            public bool Knows(int i) => (known[i >> 6] >> (i & 63) & 1) != 0;
            // a storage was looked through: full or not, and which kinds have a part-filled stack in it
            public void Filled(int i, bool isFull, HashSet<ThingDef> partial, List<int> marked)
            {
                int w = i >> 6; ulong b = 1UL << (i & 63); for (int k = 0; k < marked.Count; k++) { var p = part[marked[k]]; if (p != null) p[w] &= ~b; } marked.Clear();
                if (isFull) foreach (var d in partial) { if (d.index >= part.Length) { known[w] &= ~b; return; } var p = part[d.index] ??= new ulong[words]; p[w] |= b; marked.Add(d.index); } if (isFull) full[w] |= b; else full[w] &= ~b; known[w] |= b;
            }
        }
        static readonly List<Table> tables = new List<Table>(); static int epoch = 1; public static long searches, groups, asked, passed, drawn, made, kinds, compared, different, drawsDifferent, fullChecked, fullWrong, changed, ticks; public static string firstDifferent = ""; static bool comparing;
        delegate void WorkerFn(Thing t, Pawn carrier, Map map, Faction faction, ISlotGroup slotGroup, bool needAccurateResult, ref IntVec3 closestSlot, ref float closestDistSquared, ref StoragePriority foundPriority); static WorkerFn worker;
        static readonly AccessTools.FieldRef<ThingFilter, bool> onlySpecial = AccessTools.FieldRefAccess<ThingFilter, bool>("onlySpecialFilters"); static readonly AccessTools.FieldRef<uint> randSeed = AccessTools.StaticFieldRefAccess<uint>(AccessTools.Field(typeof(Rand), "seed")), randDraws = AccessTools.StaticFieldRefAccess<uint>(AccessTools.Field(typeof(Rand), "iterations"));
        public static void Forget() { tables.Clear(); }
        public static void Zero() { searches = groups = asked = passed = drawn = made = kinds = compared = different = drawsDifferent = fullChecked = fullWrong = changed = ticks = 0; firstDifferent = ""; }
        static void Changed() { if (MapSearch.On) { epoch++; changed++; } }
        static void CellsChanged(SlotGroup __instance) { boxes++; if (MapSearch.On) StorageRoom.DirtyGroup(__instance); }
        static void OwnerChanged(Thing __instance) { if (MapSearch.On && __instance is ISlotGroupParent) Changed(); }

        internal static void Install(Harmony h)
        {
            HarmonyMethod H(string n, int p = Priority.Last) => new HarmonyMethod(typeof(StorageBits), n) { priority = p }; worker = AccessTools.MethodDelegate<WorkerFn>(AccessTools.Method(typeof(StoreUtility), "TryFindBestBetterStoreCellForWorker"));
            h.Patch(AccessTools.Method(typeof(StorageSettings), "TryNotifyChanged"), postfix: H(nameof(Changed))); h.Patch(AccessTools.Method(typeof(HaulDestinationManager), nameof(HaulDestinationManager.Notify_HaulDestinationChangedPriority)), postfix: H(nameof(Changed)));
            foreach (var n in new[] { "Notify_AddedCell", "Notify_LostCell" }) h.Patch(AccessTools.Method(typeof(SlotGroup), n), postfix: H(nameof(CellsChanged))); foreach (var n in new[] { "SetFaction", "SetFactionDirect" }) h.Patch(AccessTools.DeclaredMethod(typeof(Thing), n), postfix: H(nameof(OwnerChanged)));
            foreach (var m in AccessTools.GetDeclaredMethods(typeof(StorageGroupUtility))) if (m.Name == "SetStorageGroup") h.Patch(m, postfix: H(nameof(Changed))); h.Patch(AccessTools.Method(typeof(StoreUtility), nameof(StoreUtility.TryFindBestBetterStoreCellFor)), prefix: H(nameof(Find)));
        }
        static (int, int, int) Stamp(ThingFilter f) { if (f == null) return (0, 0, 0); var (a, b) = AcceptCache.Stamp(f); return (a, b, AcceptCache.Fine(f)); }
        static Faction OwnerOf(SlotGroup g) => (g.parent as Thing)?.Faction;
        // "can things be brought here" is simply yes for stockpiles and shelves; whatever has more to say about it is always asked
        static readonly Dictionary<Type, bool> plainTypes = new Dictionary<Type, bool>();
        static bool AlwaysOpen(Type t)
        {
            if (plainTypes.TryGetValue(t, out var y)) return y; try { var map = t.GetInterfaceMap(typeof(IHaulDestination)); int i = Array.FindIndex(map.InterfaceMethods, m => m.Name == "get_HaulDestinationEnabled"); var m = map.TargetMethods[i]; var il = m.GetMethodBody()?.GetILAsByteArray(); y = il != null && il.Length == 2 && il[0] == 0x17 && il[1] == 0x2a && !Optimizations.OthersPatch(m); } catch { y = false; } return plainTypes[t] = y;
        }
        static Table Of(Map m)
        {
            Table t = null; for (int i = 0; i < tables.Count; i++) if (ReferenceEquals(tables[i].map, m)) t = tables[i]; if (t == null) tables.Add(t = new Table { map = m, epoch = -1 }); var l = m.haulDestinationManager.AllGroupsListInPriorityOrder; int v = ListVersion<SlotGroup>.Of(l);
            if (t.epoch == epoch && ReferenceEquals(t.src, l) && t.version == v && t.g.Length == l.Count)
            {
                // a few are looked at every time, in turn, in case something changed them without telling
                bool ok = true; for (int k = 0; k < 2 && t.g.Length > 0 && ok; k++) { int i = t.look = t.look + 1 >= t.g.Length ? 0 : t.look + 1; var s = t.g[i].Settings; ok = ReferenceEquals(s, t.set[i]) && s.Priority == t.prio[i] && ReferenceEquals(OwnerOf(t.g[i]), t.fac[i]) && Stamp(s.filter) == t.stamp[i] && Stamp(s.owner?.GetParentStoreSettings()?.filter) == t.parentStamp[i]; } if (ok) return t; epoch++;
            }
            made++; t.box = null; int n = l.Count, defs = DefDatabase<ThingDef>.DefCount + 64; t.src = l; t.version = v; t.epoch = epoch; t.g = l.ToArray(); t.set = new StorageSettings[n]; t.prio = new StoragePriority[n]; t.fac = new Faction[n]; t.stamp = new (int, int, int)[n]; t.parentStamp = new (int, int, int)[n]; t.words = (n + 63) >> 6; if (t.byDef != null && t.byDef.Length == defs) { Array.Clear(t.byDef); Array.Clear(t.sure); Array.Clear(t.part); } else { t.byDef = new ulong[defs][]; t.sure = new ulong[defs][]; t.part = new ulong[defs][]; } t.known = new ulong[t.words]; t.full = new ulong[t.words]; t.odd = new ulong[t.words]; t.mine = new ulong[t.words]; t.mineMade = false; t.mineFor = null; t.atLeast = new int[258]; t.look = 0; t.sorted = true;
            for (int i = 0; i < n; i++)
            {
                var s = t.set[i] = t.g[i].Settings; t.prio[i] = s.Priority; t.fac[i] = OwnerOf(t.g[i]); t.stamp[i] = Stamp(s.filter); t.parentStamp[i] = Stamp(s.owner?.GetParentStoreSettings()?.filter); if (i > 0 && t.prio[i] > t.prio[i - 1]) t.sorted = false; for (int p = 0; p <= (int)t.prio[i]; p++) t.atLeast[p]++;
                if (!AlwaysOpen(t.g[i].parent.GetType())) t.odd[i >> 6] |= 1UL << (i & 63); StorageRoom.Link(t.g[i], t, i);
            }
            return t;
        }
        // could this list allow this kind? (hit points, quality and the like are asked later, for the thing itself)
        static bool Could(StorageSettings s, ThingDef d, int deep)
        {
            if (s.GetType() != typeof(StorageSettings) || s.filter == null || s.filter.GetType() != typeof(ThingFilter)) return true; if (!onlySpecial(s.filter) && !s.filter.Allows(d)) return false; var p = s.owner?.GetParentStoreSettings(); return p == null || deep > 6 || Could(p, d, deep + 1);
        }
        // and does it allow every thing of the kind, whatever its state?
        static bool Always(StorageSettings s, ThingDef d, int deep) { if (deep > 6 || s.GetType() != typeof(StorageSettings) || !AcceptCache.KindOnly(s.filter, d)) return false; var p = s.owner?.GetParentStoreSettings(); return p == null || Always(p, d, deep + 1); }
        static ulong[] Bits(Table t, ThingDef d)
        {
            if (d.index >= t.byDef.Length) return null; var b = t.byDef[d.index]; if (b != null) return b; b = new ulong[t.words]; var y = new ulong[t.words]; for (int i = 0; i < t.g.Length; i++) if (Could(t.set[i], d, 0)) { b[i >> 6] |= 1UL << (i & 63); if (Always(t.set[i], d, 0)) y[i >> 6] |= 1UL << (i & 63); } kinds++; t.sure[d.index] = y; return t.byDef[d.index] = b;
        }
        static void Mine(Table a, Faction f) { Array.Clear(a.mine); for (int i = 0; i < a.g.Length; i++) if (!(a.g[i].parent is Thing) || ReferenceEquals(a.fac[i], f)) a.mine[i >> 6] |= 1UL << (i & 63); a.mineFor = f; a.mineMade = true; }
        // the random numbers the game would have drawn for these full storages
        static void Draw(Table a, int w, ulong m, ulong[] sure, Thing t)
        {
            m &= a.mine[w]; ulong y = m & sure[w]; int n = BitOperations.PopCount(y); for (m &= ~y; m != 0; m &= m - 1) if (AcceptCache.Accepts(a.set[w << 6 | BitOperations.TrailingZeroCount(m)], t)) n++; randDraws() += (uint)n; drawn += n;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static ulong Below(int end, int w) { int left = end - (w << 6); return left >= 64 ? ulong.MaxValue : left <= 0 ? 0 : (1UL << left) - 1; }

        static bool Find(Thing t, Pawn carrier, Map map, StoragePriority currentPriority, Faction faction, ref IntVec3 foundCell, bool needAccurateResult, ref bool __result, bool __runOriginal)
        {
            if (!MapSearch.On || !__runOriginal || comparing || t?.def == null || map == null || System.Threading.Thread.CurrentThread.ManagedThreadId != SpeedCaches.mainThread || carrier == null && !t.SpawnedOrAnyParentSpawned) return true; long t0 = Stopwatch.GetTimestamp(); uint draws = randDraws(), seed = randSeed();
            var a = Of(map); int n = a.g.Length; if (!a.sorted) return true; if (n == 0) { foundCell = IntVec3.Invalid; __result = false; return false; } var d = t.GetInnerIfMinified().def; var b = Bits(a, d); if (b == null) return true; searches++; var sure = a.sure[d.index]; var part = a.part[d.index];
            var best = currentPriority; float close = 2147483648f; var cell = IntVec3.Invalid; groups += n; int end = a.atLeast[(int)currentPriority + 1]; bool room = StorageRoom.Usable; if (room) { int e = StorageRoom.Epoch(); if (a.room != e) { Array.Clear(a.known); a.room = e; } } if (needAccurateResult && (!a.mineMade || !ReferenceEquals(a.mineFor, faction))) Mine(a, faction);
            for (int w = 0; w << 6 < end; w++)
            {
                ulong m = b[w] & Below(end, w), skip = room ? m & a.known[w] & a.full[w] & ~a.odd[w] : 0; if (part != null) skip &= ~part[w]; ulong look = m & ~skip; if (skip != 0) passed += BitOperations.PopCount(skip);
                while (look != 0)
                {
                    int x = BitOperations.TrailingZeroCount(look), i = w << 6 | x; look &= look - 1; if (needAccurateResult) { ulong before = skip & ((1UL << x) - 1); if (before != 0) { Draw(a, w, before, sure, t); skip &= ~before; } }
                    var g = a.g[i]; if (g.parent is Thing h && h.Faction != faction || !g.parent.HaulDestinationEnabled) continue; asked++; worker(t, carrier, map, faction, g, needAccurateResult, ref cell, ref close, ref best);
                    if (best > currentPriority) { int to = a.atLeast[(int)best]; if (to < end) { end = to; ulong k = Below(end, w); look &= k; skip &= k; } }
                }
                if (needAccurateResult && skip != 0) Draw(a, w, skip, sure, t);
            }
            __result = cell.IsValid; foundCell = __result ? cell : IntVec3.Invalid; ticks += Stopwatch.GetTimestamp() - t0; if ((searches <= 64 || (searches & 127) == 0) && !ModCompat.MoreStorage) Compare(a, b, t, carrier, map, currentPriority, faction, needAccurateResult, __result, foundCell, seed, draws); return false;
        }
        // the game's way with the same random numbers ahead: the same tile, as many numbers drawn, and nothing full that had room after all
        static void Compare(Table a, ulong[] b, Thing t, Pawn carrier, Map map, StoragePriority now, Faction faction, bool exact, bool yes, IntVec3 at, uint seed, uint draws)
        {
            uint d1 = randDraws(), s1 = randSeed(); comparing = true; try
            {
                if (StorageRoom.Usable) for (int i = 0; i < a.g.Length; i++) { ulong k = 1UL << (i & 63); int w = i >> 6; if ((b[w] & a.known[w] & a.full[w] & ~(a.part[t.GetInnerIfMinified().def.index]?[w] ?? 0) & k) == 0) continue; fullChecked++; if (StorageRoom.HasRoom(a.g[i].CellsList, map, t, out var c)) { fullWrong++; if (firstDifferent == "") Say($"{t}: {a.g[i].parent} was taken for full and has room at {c}"); } }
                randSeed() = seed; randDraws() = draws; bool gr = StoreUtility.TryFindBestBetterStoreCellFor(t, carrier, map, now, faction, out var gc, exact); compared++; if (randDraws() != d1) drawsDifferent++;
                if (gr != yes || gr && gc != at) { different++; if (MapSearch.Playing && different >= 3) MapSearch.Fail("three storage places that aren't the game's, the last for " + t); if (firstDifferent == "") Say($"{t} from {now}: game {(gr ? gc.ToString() : "nowhere")}, here {(yes ? at.ToString() : "nowhere")}"); }
            }
            finally { comparing = false; randSeed() = s1; randDraws() = d1; }
        }
        // For OnTheWay: which storages of this side may lie that near to the goal? (the box around their tiles: some may be too far, none is missing). False: not known
        internal static bool NearGoal(Map map, Faction f, IntVec3 to, double limit, List<int> into)
        {
            into.Clear(); var a = Of(map); if (!a.sorted) return false; int n = a.g.Length; if (n == 0) return true; if (!a.mineMade || !ReferenceEquals(a.mineFor, f)) Mine(a, f); var b = a.box; if (b == null || a.boxes != boxes) { b = a.box = new (int x0, int z0, int x1, int z1)[n]; a.boxes = boxes; for (int i = 0; i < n; i++) b[i] = StorageSearchPrune.Around(a.g[i].CellsList); }
            else { a.lookBox = a.lookBox + 1 >= n ? 0 : a.lookBox + 1; var c = StorageSearchPrune.Around(a.g[a.lookBox].CellsList); if (c != b[a.lookBox]) { boxes++; boxesLate++; return NearGoal(map, f, to, limit, into); } }      // one is looked at every time, in turn, in case its tiles changed without a word
            for (int i = 0; i < n; i++)
            {
                ref var c = ref b[i]; long dx = Math.Max(0, Math.Max(c.x0 - to.x, to.x - c.x1)), dz = Math.Max(0, Math.Max(c.z0 - to.z, to.z - c.z1)); if (dx * dx + dz * dz <= limit && (a.mine[i >> 6] >> (i & 63) & 1) != 0) into.Add(i);
            }
            return true;
        }
        static int boxes = 1; public static long boxesLate;
        // could one of these take the thing, better than where it is, and isn't known to be full? (way: from where he stands to the thing, squared)
        internal static bool Might(Map map, Thing t, StoragePriority now, IntVec3 to, double way, double trip2, List<int> near)
        {
            if (near.Count == 0) return false; var a = Of(map); if (near[near.Count - 1] >= a.g.Length) return true; var d = t.GetInnerIfMinified().def; var b = Bits(a, d); if (b == null) return true; var part = a.part[d.index]; int end = a.atLeast[(int)now + 1]; bool room = StorageRoom.Usable; if (room) { int e = StorageRoom.Epoch(); if (a.room != e) { Array.Clear(a.known); a.room = e; } }
            for (int k = 0; k < near.Count; k++)
            {
                int i = near[k], w = i >> 6; if (i >= end) break; ulong m = 1UL << (i & 63); if ((b[w] & m) == 0 || room && (a.known[w] & a.full[w] & ~a.odd[w] & m) != 0 && (part == null || (part[w] & m) == 0)) continue;
                var c = a.box[i]; long dx = Math.Max(0, Math.Max(c.x0 - to.x, to.x - c.x1)), dz = Math.Max(0, Math.Max(c.z0 - to.z, to.z - c.z1)); if (OnTheWay.Within(way, dx * dx + dz * dz, trip2) && AcceptCache.Accepts(a.set[i], t)) return true;
            }
            return false;
        }
        static void Say(string s) { firstDifferent = s; Benchmark.PawnTableLog.Line("THE STORAGE DIFFERS: " + s); }
        public static string Report(long t) => $"storage: {searches:N0} searches, {ticks * 1e6 / Stopwatch.Frequency / Math.Max(1, t):0.0} \u00b5s a tick, {ticks * 1e6 / Stopwatch.Frequency / Math.Max(1, searches):0.0} \u00b5s each; {groups / (double)Math.Max(1, searches):0} storages there, {passed / (double)Math.Max(1, searches):0.0} passed over as full, {asked / (double)Math.Max(1, searches):0.0} looked at; random numbers drawn for the full ones {drawn:N0}; drawn up {made:N0} times ({changed:N0} changes told), {kinds:N0} kinds of things; compared with the game {compared:N0}, different {different}, random numbers used differently {drawsDifferent}; full ones checked tile by tile {fullChecked:N0}, wrong {fullWrong}{(firstDifferent == "" ? "" : " (first: " + firstDifferent + ")")}";
    }
}
