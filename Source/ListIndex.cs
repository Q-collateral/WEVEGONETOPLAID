using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Removing a thing from one of ListerThings' lists (ListerThings.RemoveSwap) first finds it with List.IndexOf.
    // The long lists (every plant, every rock, every chunk on a big map) hold hundreds of thousands of things, so
    // every plant that dies and every rock that is mined searches one of them. Here each long list remembers where
    // each of its things sits, and the removal goes straight there; the swap-remove itself is the game's.
    //  - The index is only made for lists of 4,096+ things, the first time one of them is removed from.
    //  - It follows the list's change counter. Adds made by ListerThings.Add are followed as they happen; any other
    //    change (a mod sorting or clearing the list) makes the index stale, and it is rebuilt before it is used again.
    //    A list that keeps changing behind its back gets no index (the fast search is used for it instead).
    //  - Every position is checked against the list before it is used; a list holding the same thing twice gets no
    //    index either, so which copy is removed stays the game's choice.
    // The things removed, the order the list is left in and every result are the same as the game's.
    public static class ListIndex
    {
        internal const int MinSize = 4096;

        internal sealed class Idx
        {
            public IntPosMap pos;   // thing ID -> position; every position is checked against the list (by reference) before use
            public int version = int.MinValue;
            public bool valid, disabled;
            public int opsSinceRebuild, strikes;
            public HashSet<int> twice;   // numbers that are in the list more than once (or aren't numbers at all): for these few the list is searched as the game does
            public bool Odd(int id) => id < 0 || twice != null && twice.Contains(id);
        }

        static readonly ConditionalWeakTable<List<Thing>, Idx> table = new ConditionalWeakTable<List<Thing>, Idx>();
        // per lister, its indexed lists; the array is replaced (never changed in place) when one is added, so reading needs no lock
        sealed class Set { public KeyValuePair<List<Thing>, Idx>[] lists = Array.Empty<KeyValuePair<List<Thing>, Idx>>(); }
        static readonly ConditionalWeakTable<ListerThings, Set> byLister = new ConditionalWeakTable<ListerThings, Set>();
        static readonly AccessTools.FieldRef<List<Thing>, int> versionOf = AccessTools.FieldRefAccess<List<Thing>, int>("_version");
        [ThreadStatic] static ListerThings currentLister;
        public static long removed, misses, rebuilds, appends, disabledLists, oddOnes; static string givenUp = "";
        static void GiveUp(List<Thing> l, Idx x, string why) { x.disabled = true; x.pos = null; x.valid = false; x.twice = null; disabledLists++; if (givenUp.Length < 600) givenUp += $"; {l.Count:N0} things, the last {(l.Count > 0 ? l[l.Count - 1]?.def?.defName : "")}: {why}"; }

        static bool On => PlaidMod.Settings?.speedListIndex ?? true;

        public static string Summary() => removed == 0 && rebuilds == 0 ? "not used yet"
            : $"{removed:N0} removals went straight to the thing, {rebuilds:N0} index builds, {appends:N0} adds followed" + (disabledLists > 0 ? $", {disabledLists} lists left to the search ({givenUp.TrimStart(';', ' ')})" : "") + (oddOnes > 0 ? $", {oddOnes:N0} searched for because they are there twice" : "");

        // what the indexes hold now (for the benchmark's memory report)
        public static (int lists, long entries, long bytes) Memory()
        {
            int lists = 0; long entries = 0, bytes = 0;
            try { foreach (var kv in table) { var p = kv.Value.pos; if (p == null) continue; lists++; entries += p.Count; bytes += p.Bytes; } } catch { }
            return (lists, entries, bytes);
        }

        // true: done (removed, or the thing is definitely not in the list). false: let the caller search.
        // No locks: the game changes a lister's lists from one thread at a time (they are plain lists), and every index
        // belongs to one list. The tables that find an index for a list or lister are safe to read from any thread.
        internal static bool TryRemoveSwap(List<Thing> list, Thing t)
        {
            if (!On || list.Count < MinSize || t == null) return false;
            var idx = table.GetValue(list, _ => new Idx());
            if (idx.disabled) return false;
            if (!idx.valid || idx.version != versionOf(list))
            {
                if (idx.valid && idx.opsSinceRebuild < 8 && ++idx.strikes > 20)
                {
                    GiveUp(list, idx, "changed by others all the time");
                    return false;
                }
                if (!Rebuild(list, idx)) return false;
                Register(list, idx);
            }
            int id = t.thingIDNumber;
            if (idx.Odd(id)) { var sp = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list); int at = -1; for (int k = 0; k < sp.Length && at < 0; k++) if (ReferenceEquals(sp[k], t)) at = k; oddOnes++; if (at < 0) return true; int end = list.Count - 1; var last0 = list[end]; list[at] = last0; list.RemoveAt(end); if (at != end && !idx.Odd(last0.thingIDNumber)) idx.pos.Set(last0.thingIDNumber, at); idx.version = versionOf(list); idx.opsSinceRebuild++; return true; }
            if (!idx.pos.TryGet(id, out int i)) { misses++; idx.opsSinceRebuild++; return true; }   // nothing with its ID: not in the list
            if (i >= list.Count || !ReferenceEquals(list[i], t))
            {
                if (!Rebuild(list, idx)) return false;
                if (!idx.pos.TryGet(id, out i)) { misses++; return true; }
                if (!ReferenceEquals(list[i], t)) return false;   // another thing with the same ID: the search decides
            }
            int last = list.Count - 1;
            var moved = list[last];
            list[i] = moved;          // the game's swap-remove
            list.RemoveAt(last);
            idx.pos.Remove(id);
            if (i != last && !idx.Odd(moved.thingIDNumber)) idx.pos.Set(moved.thingIDNumber, i);
            idx.version = versionOf(list);
            idx.opsSinceRebuild++;
            removed++;
            return true;
        }

        // A few things out of a long list, one after the other as the game does it, instead of moving the whole list together: the index stays good and doesn't have to be made again. Not when one of them is back
        // on the map (then it can be in the list twice), and not when they are a large part of the list. False: nothing was done.
        public static long together;
        internal static bool TryRemoveAll(List<Thing> list, HashSet<Thing> gone)
        {
            if (!On || list.Count < MinSize || gone.Count > list.Count / 16) return false; foreach (var t in gone) if (t.Spawned) return false; var idx = table.GetValue(list, _ => new Idx()); if (idx.disabled) return false;
            if (!idx.valid || idx.version != versionOf(list)) { if (!Rebuild(list, idx)) return false; } foreach (var t in gone) if (!TryRemoveSwap(list, t)) return false; together += gone.Count; return true;
        }

        // the list was changed all at once by this mod itself: found out anew the next time, and no sign of somebody else changing it all the time
        internal static void Changed(List<Thing> list) { if (table.TryGetValue(list, out var x)) x.valid = false; }
        // after a map was made: lists given up while it was made get another chance
        internal static void Again() { foreach (var kv in table) { var x = kv.Value; if (x.disabled) { x.disabled = false; x.valid = false; } x.strikes = 0; } }

        // Long lists are gone through by all cores. The numbers of the things lie in the things themselves, all over the memory, so the next ones are asked for ahead. False: something odd is in the list, the slow way finds out what.
        const int Long = 1 << 18; static readonly AccessTools.FieldRef<List<Thing>, Thing[]> itemsOf = AccessTools.FieldRefAccess<List<Thing>, Thing[]>("_items"); public static long together2; public static double msTogether;
        internal static unsafe bool Fill(List<Thing> list, ref IntPosMap d)
        {
            int n = list.Count; if (n < Long || Benchmark.PawnStates.Every && false) return false; var a = itemsOf(list); long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); int highest = 0; var gate = new object();
            // the highest number there can be is known from the game (what the next thing gets); only without a game it is looked for
            int next = Current.Game?.uniqueIDsManager?.nextThingID ?? 0; if (d != null && d.Direct && d.Fits(next)) highest = next; else if (next >= n) highest = next; else WorkScheduler.For(n, 1 << 15, (from, to) => { int h = 0; for (int i = from; i < to; i++) { if (i + 24 < to) Near(a[i + 24]); var x = a[i]; if (x != null && x.thingIDNumber > h) h = x.thingIDNumber; } lock (gate) if (h > highest) highest = h; });
            for (int turn = 0; ; turn++)
            {
                if (d == null || d.Capacity < n || d.Direct && !d.Fits(highest)) d = new IntPosMap(n + n / 4, highest); else d.Clear(); var m = d; int odd = 0, most = 0;
                WorkScheduler.For(n, 1 << 15, (from, to) => { int bad = 0, h = 0; for (int i = from; i < to; i++) { if (i + 24 < to) Near(a[i + 24]); var x = a[i]; if (x == null || x.thingIDNumber < 0) { bad += 2; continue; } if (x.thingIDNumber > h) h = x.thingIDNumber; if (!m.Put(x.thingIDNumber, i)) bad++; } if (bad > 0) lock (gate) odd += bad; if (h > highest) lock (gate) most = Math.Max(most, h); });
                // (a single thing can have a number far above what the game would give the next one: then there has to be room for that one too)
                if (turn == 0 && most > highest) { highest = most; continue; }
                if (odd > 0 || d.Direct && d.Taken() != n) { d.Clear(); return false; } break;
            }
            d.Counted(n); together2++; msTogether += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency; return true;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static unsafe void Near(Thing t) { if (t != null && System.Runtime.Intrinsics.X86.Sse.IsSupported) System.Runtime.Intrinsics.X86.Sse.Prefetch0((byte*)*(void**)Unsafe.AsPointer(ref t) + 32); }

        // When a map is ready its long lists are written down at once. It used to happen in the first tick, when the first thing went: about 20 lists with up to 28 million things each, on one core, and the 2.3 GB for them often set off a clean-up of the whole memory in the middle of it.
        const int Ahead = 1 << 19; static string ready = ""; public static string Ready() => ready;
        public static void Prepare(ListerThings lister)
        {
            if (!On || lister == null) return; long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); int n = 0; long things = 0; var before = currentLister; currentLister = lister;
            try { foreach (var l in lister.listsByDef.Values) One(l); if (lister.listsByGroup != null) foreach (var l in lister.listsByGroup) One(l); } finally { currentLister = before; }
            void One(List<Thing> l) { if (l == null || l.Count < Ahead) return; var x = table.GetValue(l, _ => new Idx()); if (x.disabled || x.valid && x.version == versionOf(l)) { if (x.valid) Register(l, x); return; } if (Rebuild(l, x)) { Register(l, x); n++; things += l.Count; } }
            if (n > 0) { ready = $"long lists written down before the first tick: {n} with {things:N0} things in {(System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0} ms, all indexes {Memory().bytes >> 20:N0} MB"; Log.Message("[Gone to Plaid] " + ready + "."); }
        }
        [HarmonyPatch(typeof(Map), nameof(Map.FinalizeInit))]
        static class Patch_MapReady { static bool Prepare() => PlaidMod.Settings.speedListIndex; [HarmonyPriority(Priority.Last)] static void Postfix(Map __instance) { try { ListIndex.Prepare(__instance.listerThings); OneMove.Prepare(__instance); } catch (Exception e) { Log.Warning("[Gone to Plaid] The long lists couldn't be written down ahead: " + e.Message); } } }

        static bool Rebuild(List<Thing> list, Idx idx)
        {
            if (Fill(list, ref idx.pos)) { idx.twice = null; idx.version = versionOf(list); idx.valid = true; idx.opsSinceRebuild = 0; rebuilds++; return true; }
            var d = idx.pos;
            { int highest = 0; for (int i = 0; i < list.Count; i++) { var x = list[i]; if (x != null && x.thingIDNumber > highest) highest = x.thingIDNumber; } if (d == null || d.Capacity < list.Count || d.Direct && !d.Fits(highest)) idx.pos = d = new IntPosMap(list.Count + list.Count / 4, highest); else d.Clear(); }
            idx.twice = null;
            for (int i = 0; i < list.Count; i++)
            {
                var x = list[i];
                if (x == null) { GiveUp(list, idx, "holds nothing in one place"); return false; }
                if (x.thingIDNumber >= 0 && d.TryAdd(x.thingIDNumber, i)) continue;
                (idx.twice ??= new HashSet<int>()).Add(x.thingIDNumber); if (idx.twice.Count > 4096) { GiveUp(list, idx, "too many are there twice"); return false; }
            }
            idx.version = versionOf(list);
            idx.valid = true;
            idx.opsSinceRebuild = 0;
            rebuilds++;
            return true;
        }

        static void Register(List<Thing> list, Idx idx)
        {
            var lister = currentLister;
            if (lister == null) return;
            var set = byLister.GetValue(lister, _ => new Set());
            lock (set)
            {
                foreach (var kv in set.lists) if (ReferenceEquals(kv.Key, list)) return;
                var n = new KeyValuePair<List<Thing>, Idx>[set.lists.Length + 1];
                Array.Copy(set.lists, n, set.lists.Length);
                n[n.Length - 1] = new KeyValuePair<List<Thing>, Idx>(list, idx);
                set.lists = n;
            }
        }

        // ListerThings.Add appends t to some of its lists: follow the appends on the lists that have an index.
        internal static void AfterAdd(ListerThings lister, Thing t)
        {
            if (!byLister.TryGetValue(lister, out var set)) return;
            var l = set.lists;
            for (int k = 0; k < l.Length; k++)
            {
                var list = l[k].Key; var idx = l[k].Value;
                if (!idx.valid || idx.disabled) continue;
                int v = versionOf(list);
                if (v == idx.version) continue;                     // t didn't go into this list
                int n = list.Count;
                if (v == idx.version + 1 && n > 0 && ReferenceEquals(list[n - 1], t))
                {
                    if (t.thingIDNumber >= 0 && idx.pos.TryAdd(t.thingIDNumber, n - 1)) { idx.version = v; appends++; }
                    else { (idx.twice ??= new HashSet<int>()).Add(t.thingIDNumber); if (idx.twice.Count > 4096) GiveUp(list, idx, "too many are there twice"); else { idx.version = v; appends++; } }
                }
                else idx.valid = false;                             // changed some other way: rebuild when next needed
            }
        }

        [HarmonyPatch(typeof(ListerThings), nameof(ListerThings.Remove))]
        static class Patch_Remove
        {
            static void Prefix(ListerThings __instance, out ListerThings __state) { __state = currentLister; currentLister = __instance; }
            static Exception Finalizer(ListerThings __state, Exception __exception) { currentLister = __state; return __exception; }
        }

        [HarmonyPatch(typeof(ListerThings), nameof(ListerThings.Add))]
        static class Patch_Add
        {
            static void Prefix(ListerThings __instance, Thing t) => MapGenPresize.BeforeAdd(__instance, t);
            static void Postfix(ListerThings __instance, Thing t) { if (On) AfterAdd(__instance, t); }
        }
    }

    // A small map from thing IDs (0 and up) to positions. The game counts its things up, so on a map just made nearly every number up to the highest is taken: then one array with a place for each number is enough, 4 bytes for each
    // (112 MB instead of 268 or 537 for one list of a 7000 x 7000 map, and nothing to search). Where the numbers lie far apart: two int arrays with linear probing, about a third of the memory of a Dictionary<Thing, int>.
    internal sealed class IntPosMap
    {
        int[] keys, vals; int count, mask; int[] direct;      // direct: position + 1, 0 = not there
        public int Count => count;
        public int Capacity => direct != null ? int.MaxValue : (int)((mask + 1) * 0.7);
        public long Bytes => direct != null ? direct.Length * 4L : (keys.Length + vals.Length) * 4L;
        public bool Direct => direct != null;
        public bool Fits(int highest) => direct != null && highest < direct.Length;
        // from several cores at once, each number once; afterwards how many there are (Counted). False: the number is there already
        public bool Put(int k, int v)
        {
            if (direct != null) { if ((uint)k >= (uint)direct.Length) return false; direct[k] = v + 1; return true; }      // (whether a number was there twice is seen afterwards: then fewer places are taken than things were put in)
            for (int i = Home(k, mask); ; i = (i + 1) & mask) { int was = keys[i]; if (was == -1) was = System.Threading.Interlocked.CompareExchange(ref keys[i], k, -1); if (was == -1) { vals[i] = v; return true; } if (was == k) return false; }
        }
        public void Counted(int n) => count = n;
        public long Taken() { long all = 0; var d = direct; WorkScheduler.For(d.Length, 1 << 18, (from, to) => { long n = 0; int i = from; if (System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated) { ref int r = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(d); for (; i + 8 <= to; i += 8) n += 8 - System.Numerics.BitOperations.PopCount(System.Runtime.Intrinsics.Vector256.ExtractMostSignificantBits(System.Runtime.Intrinsics.Vector256.Equals(System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref r, (nuint)i), System.Runtime.Intrinsics.Vector256<int>.Zero))); } for (; i < to; i++) if (d[i] != 0) n++; System.Threading.Interlocked.Add(ref all, n); }); return all; }
        public IntPosMap(int expected) { Init(expected); }
        // highest: the highest number there is now
        public IntPosMap(int expected, int highest) { if (expected >= 4096 && highest < 2147000000 && Worth(highest, Size(expected))) { direct = new int[highest + highest / 16 + 1024]; keys = vals = Array.Empty<int>(); } else Init(expected); }
        static bool Worth(long highest, long size) => highest <= size * 3 / 2;
        static long Size(int expected) { long size = 16; while (size * 0.7 < expected + 1) size <<= 1; return size; }
        void Init(int expected)
        {
            int size = (int)Size(expected);
            keys = new int[size]; vals = new int[size]; mask = size - 1; count = 0;
            Array.Fill(keys, -1);
        }
        static int Home(int k, int mask) { uint h = (uint)k * 0x9E3779B1u; h ^= h >> 15; return (int)(h & (uint)mask); }
        int Slot(int k)
        {
            int i = Home(k, mask);
            while (true) { int x = keys[i]; if (x == k || x == -1) return i; i = (i + 1) & mask; }
        }
        public bool TryGet(int k, out int v)
        {
            if (direct != null) { v = (uint)k < (uint)direct.Length ? direct[k] - 1 : -1; if (v >= 0) return true; v = 0; return false; }
            int i = Slot(k);
            if (keys[i] == k) { v = vals[i]; return true; }
            v = 0; return false;
        }
        public bool TryAdd(int k, int v)
        {
            if (k < 0) return false;
            if (direct != null) { if (k >= direct.Length && !Longer(k)) return TryAdd(k, v); if (direct[k] != 0) return false; direct[k] = v + 1; count++; return true; }
            int i = Slot(k);
            if (keys[i] == k) return false;
            if (count + 1 > (mask + 1) * 0.7) { Grow(); i = Slot(k); }
            keys[i] = k; vals[i] = v; count++;
            return true;
        }
        public void Set(int k, int v)
        {
            if (k < 0) return;
            if (direct != null) { if (k >= direct.Length && !Longer(k)) { Set(k, v); return; } if (direct[k] == 0) count++; direct[k] = v + 1; return; }
            int i = Slot(k);
            if (keys[i] == k) { vals[i] = v; return; }
            if (count + 1 > (mask + 1) * 0.7) { Grow(); i = Slot(k); }
            keys[i] = k; vals[i] = v; count++;
        }
        public bool Remove(int k)
        {
            if (k < 0) return false;
            if (direct != null) { if (k >= direct.Length || direct[k] == 0) return false; direct[k] = 0; count--; return true; }
            int i = Slot(k);
            if (keys[i] != k) return false;
            // backward-shift deletion: no tombstones, probes stay short
            int j = i;
            while (true)
            {
                j = (j + 1) & mask;
                int kj = keys[j];
                if (kj == -1) break;
                int h = Home(kj, mask);
                bool inRange = i < j ? (h > i && h <= j) : (h > i || h <= j);
                if (!inRange) { keys[i] = kj; vals[i] = vals[j]; i = j; }
            }
            keys[i] = -1; count--;
            return true;
        }
        public void Clear() { if (direct != null) Array.Clear(direct); else Array.Fill(keys, -1); count = 0; }
        // a number beyond the end: a longer array, or, when they lie too far apart by now, the other kind. False: the other kind
        bool Longer(int k)
        {
            if (Worth(k, Size(count + count / 4 + 4096))) { long n = Math.Min(k + (long)k / 16 + 1024, 2147000000); Array.Resize(ref direct, (int)n); return true; }
            var d = direct; direct = null; Init(count + count / 4 + 16); for (int i = 0; i < d.Length; i++) if (d[i] != 0) TryAdd(i, d[i] - 1); return false;
        }
        void Grow()
        {
            var ok = keys; var ov = vals;
            int size = (mask + 1) * 2;
            keys = new int[size]; vals = new int[size]; mask = size - 1; Array.Fill(keys, -1);
            for (int i = 0; i < ok.Length; i++)
            {
                if (ok[i] == -1) continue;
                int s = Home(ok[i], mask);
                while (keys[s] != -1) s = (s + 1) & mask;
                keys[s] = ok[i]; vals[s] = ov[i];
            }
        }
    }

    // While a map is being generated the long thing lists (every plant, every rock) grow one doubling at a time,
    // each time copying the whole list into a new, bigger array: about a second per 1000x1000 map. Here, once one of
    // the map's lists passes 65,536 things during generation, it is grown straight to half the map's cell count (or
    // to double, if that is more). Only the list's spare room changes; its contents and order are the game's.
    public static class MapGenPresize
    {
        const int Threshold = 65536;
        static readonly AccessTools.FieldRef<ListerThings, Dictionary<ThingDef, List<Thing>>> listsByDef = AccessTools.FieldRefAccess<ListerThings, Dictionary<ThingDef, List<Thing>>>("listsByDef");
        static readonly AccessTools.FieldRef<ListerThings, List<Thing>[]> listsByGroup = AccessTools.FieldRefAccess<ListerThings, List<Thing>[]>("listsByGroup");
        public static int grown;

        internal static void BeforeAdd(ListerThings lister, Thing t)
        {
            var map = MapGenerator.mapBeingGenerated;
            if (map == null || t?.def == null || lister.use != ListerThingsUse.Global || !(PlaidMod.Settings?.speedPresize ?? true)) return;
            if (!ReferenceEquals(map.listerThings, lister)) return;
            int target = map.cellIndices.NumGridCells / 2;
            if (listsByDef(lister).TryGetValue(t.def, out var l)) Grow(l, target);
            var groups = listsByGroup(lister);
            if (groups == null) return;
            // only the lists already this long can need it; checking each is a few compares
            for (int i = 0; i < groups.Length; i++)
            {
                var g = groups[i];
                if (g != null && g.Count >= Threshold && g.Count == g.Capacity) Grow(g, target);
            }
        }

        static void Grow(List<Thing> l, int target)
        {
            if (l.Count < Threshold || l.Count != l.Capacity) return;
            int want = Math.Max(l.Count * 2, target);
            if (want <= l.Capacity) return;
            l.Capacity = want;
            grown++;
        }
    }
}
