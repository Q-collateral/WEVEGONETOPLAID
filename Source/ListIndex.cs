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
        }

        static readonly ConditionalWeakTable<List<Thing>, Idx> table = new ConditionalWeakTable<List<Thing>, Idx>();
        // per lister, its indexed lists; the array is replaced (never changed in place) when one is added, so reading needs no lock
        sealed class Set { public KeyValuePair<List<Thing>, Idx>[] lists = Array.Empty<KeyValuePair<List<Thing>, Idx>>(); }
        static readonly ConditionalWeakTable<ListerThings, Set> byLister = new ConditionalWeakTable<ListerThings, Set>();
        static readonly AccessTools.FieldRef<List<Thing>, int> versionOf = AccessTools.FieldRefAccess<List<Thing>, int>("_version");
        [ThreadStatic] static ListerThings currentLister;
        public static long removed, misses, rebuilds, appends, disabledLists;

        static bool On => PlaidMod.Settings?.speedListIndex ?? true;

        public static string Summary() => removed == 0 && rebuilds == 0 ? "not used yet"
            : $"{removed:N0} removals went straight to the thing, {rebuilds:N0} index builds, {appends:N0} adds followed" + (disabledLists > 0 ? $", {disabledLists} lists left to the search" : "");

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
                    idx.disabled = true; idx.pos = null; disabledLists++;
                    return false;
                }
                if (!Rebuild(list, idx)) return false;
                Register(list, idx);
            }
            int id = t.thingIDNumber;
            if (id < 0) return false;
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
            if (i != last) idx.pos.Set(moved.thingIDNumber, i);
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
            if (!On || list.Count < MinSize || gone.Count > list.Count / 16) return false; foreach (var t in gone) if (t.Spawned || t.thingIDNumber < 0) return false; var idx = table.GetValue(list, _ => new Idx()); if (idx.disabled) return false;
            if (!idx.valid || idx.version != versionOf(list)) { if (!Rebuild(list, idx)) return false; } foreach (var t in gone) if (!TryRemoveSwap(list, t)) return false; together += gone.Count; return true;
        }

        // the list was changed all at once by this mod itself: found out anew the next time, and no sign of somebody else changing it all the time
        internal static void Changed(List<Thing> list) { if (table.TryGetValue(list, out var x)) x.valid = false; }
        // after a map was made: lists given up while it was made get another chance
        internal static void Again() { foreach (var kv in table) { var x = kv.Value; if (x.disabled) { x.disabled = false; x.valid = false; } x.strikes = 0; } }

        static bool Rebuild(List<Thing> list, Idx idx)
        {
            var d = idx.pos;
            if (d == null || d.Capacity < list.Count) idx.pos = d = new IntPosMap(list.Count + list.Count / 4);
            else d.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                var x = list[i];
                if (x == null || x.thingIDNumber < 0 || !d.TryAdd(x.thingIDNumber, i))
                {
                    // the same thing (or ID) twice, a null or a thing without an ID: IndexOf's "first one" can't be kept by a map of positions
                    idx.disabled = true; idx.pos = null; idx.valid = false; disabledLists++;
                    return false;
                }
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
                    else { idx.disabled = true; idx.pos = null; idx.valid = false; disabledLists++; }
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

    // A small map from thing IDs (0 and up) to positions: two int arrays with linear probing, about a third of the
    // memory of a Dictionary<Thing, int> for the same things.
    internal sealed class IntPosMap
    {
        int[] keys, vals; int count, mask;
        public int Count => count;
        public int Capacity => (int)((mask + 1) * 0.7);
        public long Bytes => (keys.Length + vals.Length) * 4L;
        public IntPosMap(int expected) { Init(expected); }
        void Init(int expected)
        {
            int size = 16;
            while (size * 0.7 < expected + 1) size <<= 1;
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
            int i = Slot(k);
            if (keys[i] == k) { v = vals[i]; return true; }
            v = 0; return false;
        }
        public bool TryAdd(int k, int v)
        {
            if (k < 0) return false;
            int i = Slot(k);
            if (keys[i] == k) return false;
            if (count + 1 > (mask + 1) * 0.7) { Grow(); i = Slot(k); }
            keys[i] = k; vals[i] = v; count++;
            return true;
        }
        public void Set(int k, int v)
        {
            if (k < 0) return;
            int i = Slot(k);
            if (keys[i] == k) { vals[i] = v; return; }
            if (count + 1 > (mask + 1) * 0.7) { Grow(); i = Slot(k); }
            keys[i] = k; vals[i] = v; count++;
        }
        public bool Remove(int k)
        {
            if (k < 0) return false;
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
        public void Clear() { Array.Fill(keys, -1); count = 0; }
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
