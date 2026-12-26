using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Map generation on huge maps: when a structure is stamped onto the map (Odyssey's "ancient ruins" map feature,
    // and anything else that uses Sketch.Spawn), every rock it replaces is removed one at a time from the map's list of
    // all spawned things and from ListerThings' lists. Those lists hold every rock on the map (1,000,000+ entries on a
    // 1000x1000 map), and each removal searches them from end to end, so the cost grows with the square of the map size:
    // a dotnet-trace of a 1000x1000 map spent 100% of a minute there (spawnedThings 25 s, ListerThings 32 s).
    //
    // While the map is being generated, and only inside Sketch.Spawn on the generating thread, removals from those big
    // lists are collected and done in one pass when Sketch.Spawn returns. Everything else about despawning (thing grid,
    // regions, haul sources, callbacks, holdingOwner) still happens immediately.
    public static class MapGenBulkDespawn
    {
        const int Big = 4096;   // only lists this long are worth batching

        [ThreadStatic] static int depth;
        [ThreadStatic] static Map map;
        [ThreadStatic] static Dictionary<List<Thing>, HashSet<Thing>> pendingLists;
        [ThreadStatic] static HashSet<Thing> pendingSpawned;
        [ThreadStatic] static bool listsToo;     // batch ListerThings too (Sketch.Spawn), or only map.spawnedThings (ore lumps)

        static readonly AccessTools.FieldRef<ThingOwner<Thing>, List<Thing>> innerList =
            AccessTools.FieldRefAccess<ThingOwner<Thing>, List<Thing>>("innerList");
        static readonly Action<ThingOwner, Thing> notifyRemoved =
            AccessTools.MethodDelegate<Action<ThingOwner, Thing>>(AccessTools.Method(typeof(ThingOwner), "NotifyRemoved"));

        static long batchedTotal, flushTicks;
        static int flushes;
        static Map reportedFor, counterMap;
        internal static void Forget() { reportedFor = null; counterMap = null; }

        internal static bool Active => depth > 0;

        // Off when the start-up self-test fails or the map data check finds a long list holding things that are no
        // longer on the map. Then the game's own search is used (batching during map generation stays on).
        public static bool FastSearchOff;
        public static string FastSearchOffReason = "";
        public static string SelfTestResult = "Self-test not run.";

        // Runs Find against a plain reference-by-reference scan on lists of many sizes, including the chunk edges,
        // misses, empty lists and a hint that points past the end. Takes a few milliseconds at start-up.
        public static bool SelfTest()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int checks = 0;
            string fail = null;
            try
            {
                var rnd = new System.Random(12345);
                void Expect(List<Thing> l, Thing t, int want, string what)
                {
                    checks++;
                    int got = Find(l, t);
                    if (fail == null && got != want) fail = what + ": expected " + want + ", got " + got + " (list of " + l.Count + ")";
                }
                Expect(new List<Thing>(), new Thing(), -1, "empty list");
                foreach (int n in new[] { 1, 2, 7, 63, 64, 65, 4095, 4096, 8191, 8192, 8193, 16383, 16385, 40000 })
                {
                    var list = new List<Thing>(n);
                    for (int i = 0; i < n; i++) list.Add(new Thing());
                    var at = new HashSet<int> { 0, n - 1, n / 2, Math.Min(n - 1, Chunk - 1), Math.Min(n - 1, Chunk), Math.Min(n - 1, Chunk + 1) };
                    for (int k = 0; k < 24; k++) at.Add(rnd.Next(n));
                    foreach (int i in at.OrderBy(_ => rnd.Next())) Expect(list, list[i], i, "entry " + i);
                    for (int k = 0; k < 4; k++) Expect(list, new Thing(), -1, "a thing not in the list");
                    Expect(list, null, -1, "null");
                    list.RemoveRange(n / 2, n - n / 2);                   // the remembered position is now past the end
                    if (list.Count > 0) Expect(list, list[list.Count - 1], list.Count - 1, "last entry after shrinking");
                    if (list.Count > 1) { var d = list[0]; list.Add(d); checks++; int r = Find(list, d); if (fail == null && (r < 0 || !ReferenceEquals(list[r], d))) fail = "duplicate entry: got " + r; }
                }
            }
            catch (Exception e) { fail = "threw " + e.GetType().Name + ": " + e.Message; }
            string vec = System.Runtime.Intrinsics.Vector512.IsHardwareAccelerated ? "512-bit" : System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated ? "256-bit" : System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated ? "128-bit" : "no";
            SelfTestResult = "Self-test " + (fail == null ? "passed" : "FAILED") + ": " + checks + " searches in " + sw.Elapsed.TotalMilliseconds.ToString("0.0") + " ms, " + vec + " vector search on this CPU"
                + (fail == null ? "." : "; " + fail + ".");
            if (fail != null)
            {
                FastSearchOff = true;
                FastSearchOffReason = "start-up self-test failed: " + fail;
                Log.Error("[Gone to Plaid] Fast list search " + SelfTestResult + " Using the game's own search instead.");
                return false;
            }
            return true;
        }

        // ---------------- fast search (used always, not only during map generation) ----------------
        // The game finds a thing in these lists with Thing.Equals, which opens every Thing it passes (a cache miss each):
        // about 23 ms per search on a 1,000,000-entry list. Here the references themselves are compared, 4-8 at a time
        // (SIMD), about 0.15 ms for the whole list.
        //  - Every entry is checked once. The list is scanned in chunks; a garbage collection can move objects, so the
        //    collection count is read around each chunk, and only a chunk that a collection ran during is scanned again.
        //    With no collection during a chunk, its answer is final, so a miss over the whole list really is a miss.
        //  - The search starts where the last thing was found in that list and works outward, because things removed one
        //    after another (a vein being mined, a field harvested) usually sit next to each other.
        const int Chunk = 8192;
        
        internal static int Find(List<Thing> list, Thing t) => FindRef(list, t);

        // The same search for a list of any kind of object (ListerBuildings keeps List<Building>).
        static readonly ConditionalWeakTable<object, StrongBox<int>> refHints = new ConditionalWeakTable<object, StrongBox<int>>();

        internal static int FindRef<T>(List<T> list, T t) where T : class
        {
            var s = CollectionsMarshal.AsSpan(list);
            int n = s.Length;
            if (n == 0 || t == null) return -1;
            var box = refHints.GetValue(list, _ => new StrongBox<int>(int.MaxValue));
            int h = box.Value >= n ? n : Math.Max(0, box.Value);   // first time: start from the end, like the game
            int up = h, down = h;   // [down, up) is already searched
            while (up < n || down > 0)
            {
                if (up < n)
                {
                    int len = Math.Min(Chunk, n - up);
                    int r = ScanChunk(s, up, len, t);
                    if (r >= 0) { box.Value = r; return r; }
                    up += len;
                }
                if (down > 0)
                {
                    int len = Math.Min(Chunk, down);
                    int from = down - len;
                    int r = ScanChunk(s, from, len, t);
                    if (r >= 0) { box.Value = r; return r; }
                    down = from;
                }
            }
            return -1;
        }

        static int ScanChunk<T>(Span<T> s, int from, int len, T t) where T : class
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                int gc = GC.CollectionCount(0);
                nint target = Unsafe.As<T, nint>(ref t);
                int i = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<T, nint>(ref s[from]), len).IndexOf(target);
                if (GC.CollectionCount(0) == gc)
                    return i >= 0 && ReferenceEquals(s[from + i], t) ? from + i : -1;
                // a collection ran during this chunk: scan just this chunk again
            }
            for (int i = from; i < from + len; i++)   // collections kept landing mid-chunk: compare references one by one (safe either way)
                if (ReferenceEquals(s[i], t)) return i;
            return -1;
        }

        static bool warnedMissing;

        // ---------------- window: Sketch.Spawn during map generation ----------------
        [HarmonyPatch]
        static class Patch_SketchSpawn
        {
            static MethodBase TargetMethod() =>
                AccessTools.GetDeclaredMethods(typeof(Sketch)).First(m => m.Name == "Spawn" && m.GetParameters().Length > 0 && m.GetParameters()[0].ParameterType == typeof(Map));

            [HarmonyPriority(Priority.First)]
            static void Prefix(Map map, out bool __state) => __state = Enter(map, true);

            [HarmonyPriority(Priority.Last)]
            static void Finalizer(bool __state) => Exit(__state);
        }

        // ---------------- window: ore lumps (GenStep_ScatterLumpsMineable) during map generation ----------------
        // Each ore block replaces a rock, so the rock comes out of map.spawnedThings (1,000,000 entries on your map):
        // ~77 µs a rock to shift the list along, 3.9 s for the ~50,000 ore blocks of one recorded map. Here only that
        // list is batched: dropping the removed entries in one pass leaves exactly the order removing them one by one
        // would (new things are only ever added at the end). The other lists keep the game's own remove-by-swap.
        [HarmonyPatch(typeof(GenStep_ScatterLumpsMineable), nameof(GenStep_ScatterLumpsMineable.Generate))]
        static class Patch_ScatterLumps
        {
            [HarmonyPriority(Priority.First)]
            static void Prefix(Map map, out bool __state) => __state = Enter(map, false);

            [HarmonyPriority(Priority.Last)]
            static void Finalizer(bool __state) => Exit(__state);
        }

        // the game's own number of a thing instead of one made up for its place in memory: nothing has to be written into the thing for it
        sealed class ByNumber : IEqualityComparer<Thing> { public static readonly ByNumber Same = new ByNumber(); public bool Equals(Thing a, Thing b) => ReferenceEquals(a, b); public int GetHashCode(Thing t) => t.thingIDNumber; }

        // ---------------- window: everything that is scattered over the map (shrines, ruins, junk, geysers ...), one step at a time ----------------
        // A shrine in rock takes up to 400 rocks out of map.spawnedThings one by one, each time shifting the rest of the list: nothing on a normal map, but with the square of the size
        // on a large one (0.8 s on 1000 x 1000, more than 5 minutes and still going on 7000 x 7000 on 24 Dec). As for the ore above, only that list is done in one pass, at the end of
        // the step; nothing in these steps reads it, and its order is the same. The other lists keep the game's own remove-by-swap, through the index that knows where each thing is.
        [HarmonyPatch(typeof(GenStep_Scatterer), nameof(GenStep_Scatterer.Generate))]
        static class Patch_Scattered
        {
            [HarmonyPriority(Priority.First)]
            static void Prefix(Map map, out bool __state) => __state = Enter(map, false);

            [HarmonyPriority(Priority.Last)]
            static void Finalizer(bool __state) => Exit(__state);
        }

        // geysers and single things have a loop of their own
        [HarmonyPatch(typeof(GenStep_ScatterThings), nameof(GenStep_ScatterThings.Generate))]
        static class Patch_ScatteredThings
        {
            [HarmonyPriority(Priority.First)] static void Prefix(Map map, out bool __state) => __state = Enter(map, false);
            [HarmonyPriority(Priority.Last)] static void Finalizer(bool __state) => Exit(__state);
        }

        // while a loaded map is put together: only the list of all things (its order stays the same either way)
        internal static bool EnterLoading(Map m) => Enter(m, false, true);
        internal static bool Enter(Map m, bool lists, bool loading = false)
        {
            if (m == null || !loading && MapGenerator.mapBeingGenerated != m) return false;
            if (depth > 0 && !ReferenceEquals(map, m)) return false;
            if (depth == 0)
            {
                if (counterMap != m) { counterMap = m; batchedTotal = 0; flushTicks = 0; flushes = 0; }
                map = m;
                listsToo = lists;
                pendingLists ??= new Dictionary<List<Thing>, HashSet<Thing>>();
                pendingSpawned ??= new HashSet<Thing>(ByNumber.Same);
            }
            depth++;
            return true;
        }

        internal static void Exit(bool entered)
        {
            if (!entered) return;
            if (--depth == 0) Flush();
        }

        // ---------------- ListerThings: defer removals from big lists ----------------
        [HarmonyPatch(typeof(ListerThings), "RemoveSwap")]
        static class Patch_RemoveSwap
        {
            static bool Prefix(List<Thing> list, Thing t)
            {
                if (list == null || t == null || list.Count < Big) return true;
                if (depth > 0 && listsToo)
                {
                    if (!pendingLists.TryGetValue(list, out var set)) pendingLists[list] = set = new HashSet<Thing>(ByNumber.Same);
                    set.Add(t);
                    return false;
                }
                try { if (ListIndex.TryRemoveSwap(list, t)) return false; } catch { }   // the list remembers where t is
                if (FastSearchOff) return true;
                int i;
                try { i = Find(list, t); } catch { return true; }
                if (i < 0) return false;             // a definite miss: the thing is not in this list, so there is nothing to remove
                int last = list.Count - 1;           // same swap-remove the game does
                list[i] = list[last];
                list.RemoveAt(last);
                return false;
            }
        }

        // ---------------- Thing.DeSpawn: map.spawnedThings.Remove(this) ----------------
        [HarmonyPatch(typeof(Thing), nameof(Thing.DeSpawn))]
        static class Patch_DeSpawn
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var spawnedField = AccessTools.Field(typeof(Map), nameof(Map.spawnedThings));
                var remove = AccessTools.Method(typeof(ThingOwner), nameof(ThingOwner.Remove), new[] { typeof(Thing) });
                var helper = AccessTools.Method(typeof(MapGenBulkDespawn), nameof(RemoveSpawned));
                bool sawField = false, done = false;
                foreach (var ci in instructions)
                {
                    if (!done && ci.opcode == OpCodes.Ldfld && Equals(ci.operand, spawnedField)) sawField = true;
                    if (!done && sawField && (ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call) && Equals(ci.operand, remove))
                    {
                        done = true;
                        var call = new CodeInstruction(OpCodes.Call, helper);
                        call.labels.AddRange(ci.labels);
                        call.blocks.AddRange(ci.blocks);
                        yield return call;
                        continue;
                    }
                    yield return ci;
                }
                if (!done) Log.Warning("[Gone to Plaid] Map generation speed-up: Thing.DeSpawn looks different in this game version; left unchanged.");
            }
        }

        public static bool RemoveSpawned(ThingOwner owner, Thing t)
        {
            if (depth > 0 && t != null && map != null && ReferenceEquals(owner, map.spawnedThings) && owner.Count >= Big && t.holdingOwner == owner)
            {
                // What ThingOwner<Thing>.Remove does, minus the list search: the entry is dropped in Flush.
                t.holdingOwner = null;
                pendingSpawned.Add(t);
                notifyRemoved(owner, t);
                return true;
            }
            if (depth == 0 && LaterRemovals.Note(owner, t, notifyRemoved)) return true;
            if (!FastSearchOff && t != null && owner is ThingOwner<Thing> to && owner.Count >= Big && t.holdingOwner == owner)
            {
                try
                {
                    var inner = innerList(to);
                    int i = Find(inner, t);
                    t.holdingOwner = null;
                    if (i >= 0) inner.RemoveAt(i);
                    else if (!warnedMissing)
                    {
                        // The thing says it is in the list but is not: the game would throw here (RemoveAt(-1)) and leave
                        // the despawn half done. Finish the removal instead and say so once.
                        warnedMissing = true;
                        Log.Warning("[Gone to Plaid] " + t + " was marked as spawned on the map but was missing from its list of spawned things; removed it cleanly.");
                    }
                    notifyRemoved(owner, t);
                    return true;
                }
                catch { }
            }
            return owner.Remove(t);
        }

        // Removes from `list` the entries that are in `pending`: of each pending thing, the first keep(thing) entries stay
        // (0 or 1) and the rest go; everything else stays, in order. The same result as
        //   list.RemoveAll(x => pending.Contains(x) && (keep(x) == 0 || seen before))
        // but without opening every thing in the list: the list's references are compared with the pending ones by
        // address in a small hash table. A garbage collection can move things, so the collection count is read around
        // each chunk, and a chunk that a collection ran during is checked again with fresh addresses.
        internal static int RemovePending(List<Thing> list, HashSet<Thing> pending, Func<Thing, int> keep, bool keepLast = false)
        {
            int P = pending.Count, n = list.Count;
            if (P == 0 || n == 0) return 0;
            var arr = new Thing[P]; pending.CopyTo(arr);
            int cap = 1; while (cap < P * 2) cap <<= 1; int mask = cap - 1;
            var keys = new nint[cap]; var vals = new int[cap];
            int builtAt = int.MinValue;
            void Build()
            {
                Array.Clear(keys, 0, cap);
                for (int k = 0; k < P; k++)
                {
                    nint a = Unsafe.As<Thing, nint>(ref arr[k]); if (a == 0) continue;
                    int h = (int)(((ulong)a * 0x9E3779B97F4A7C15UL) >> 40) & mask;
                    while (keys[h] != 0) h = (h + 1) & mask;
                    keys[h] = a; vals[h] = k;
                }
            }
            var hitIdx = new List<int>(); var hitK = new List<int>();
            var span = CollectionsMarshal.AsSpan(list);
            const int Chunk = 16384;
            Dictionary<Thing, int> slow = null;
            for (int from = 0; from < n; from += Chunk)
            {
                int len = Math.Min(Chunk, n - from), before = hitIdx.Count;
                bool done = false;
                for (int attempt = 0; attempt < 4 && !done; attempt++)
                {
                    int g = GC.CollectionCount(0);
                    if (g != builtAt) { Build(); builtAt = g; }
                    for (int i = from; i < from + len; i++)
                    {
                        nint a = Unsafe.As<Thing, nint>(ref span[i]); if (a == 0) continue;
                        int h = (int)(((ulong)a * 0x9E3779B97F4A7C15UL) >> 40) & mask;
                        while (true) { nint kk = keys[h]; if (kk == 0) break; if (kk == a) { hitIdx.Add(i); hitK.Add(vals[h]); break; } h = (h + 1) & mask; }
                    }
                    if (GC.CollectionCount(0) == g) done = true;
                    else { hitIdx.RemoveRange(before, hitIdx.Count - before); hitK.RemoveRange(before, hitK.Count - before); builtAt = int.MinValue; }
                }
                if (!done)
                {
                    // collections kept landing mid-chunk: compare thing by thing (safe either way)
                    if (slow == null) { slow = new Dictionary<Thing, int>(ReferenceEqualityComparer.Instance); for (int k = 0; k < P; k++) slow[arr[k]] = k; }
                    for (int i = from; i < from + len; i++) { var x = span[i]; if (x != null && slow.TryGetValue(x, out int k)) { hitIdx.Add(i); hitK.Add(k); } }
                }
            }
            if (hitIdx.Count == 0) return 0;
            var seen = new int[P]; var keepN = new int[P]; var asked = new bool[P];
            var total = new int[P]; for (int h = 0; h < hitK.Count; h++) total[hitK[h]]++;
            var remove = new List<int>();
            for (int h = 0; h < hitIdx.Count; h++)
            {
                int k = hitK[h];
                if (!asked[k]) { asked[k] = true; keepN[k] = keep(arr[k]); }
                int nth = seen[k]++; if (keepLast ? nth < total[k] - keepN[k] : nth >= keepN[k]) remove.Add(hitIdx[h]);
            }
            if (remove.Count == 0) return 0;
            int w = remove[0];
            for (int r = 0; r < remove.Count; r++)
            {
                int start = remove[r] + 1, end = r + 1 < remove.Count ? remove[r + 1] : n, l = end - start;
                if (l > 0) { span.Slice(start, l).CopyTo(span.Slice(w, l)); w += l; }
            }
            list.RemoveRange(w, n - w);
            return remove.Count;
        }

        static void Flush()
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int n = 0;
            try
            {
                if (pendingSpawned.Count > 0 && map?.spawnedThings is ThingOwner<Thing> owner)
                {
                    n += pendingSpawned.Count;
                    // Drop entries that were removed. A thing that was removed and then added back appears twice: the later one stays, as in the game.
                    RemovePending(innerList(owner), pendingSpawned, x => x.holdingOwner == owner ? 1 : 0, true);
                }
                foreach (var kv in pendingLists)
                {
                    var set = kv.Value;
                    n += set.Count;
                    if (!ListIndex.TryRemoveAll(kv.Key, set)) { RemovePending(kv.Key, set, x => x.Spawned && x.Map == map ? 1 : 0); ListIndex.Changed(kv.Key); }
                }
            }
            catch (Exception e)
            {
                Log.Error("[Gone to Plaid] Map generation speed-up: finishing batched removals failed: " + e);
            }
            finally
            {
                ThingTypeIndex.InvalidateAll(); UnspawnedPawnsMemo.Bump(); Benchmark.PawnStates.held++;   // lists changed without ListerThings.Remove
                pendingSpawned.Clear();
                pendingLists.Clear();
                flushTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                batchedTotal += n;
                flushes++;
                if (reportedFor != map && batchedTotal >= 20000)
                {
                    reportedFor = map;
                    Log.Message("[Gone to Plaid] Map generation speed-up: batched " + batchedTotal.ToString("N0") + " list removals while stamping structures and ore onto the map ("
                        + flushes + " batches, " + (flushTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("0") + " ms).");
                }
                map = null;
            }
        }
    

        // ---------------- ListerBuildings.Remove ----------------
        // Every despawned building is removed from allBuildingsColonist and allBuildingsNonColonist with List.Remove,
        // which walks the list comparing with Thing.Equals. Natural rock is never added to either list (ListerBuildings.Add
        // returns early for it), so for every rock a structure replaces both walks run to the end and find nothing.
        // A dotnet-trace of one 1000x1000 generation spent 75% of a minute there, inside the ruins map feature.
        // Long lists use the fast search instead; the result and the order of what's left are the same as List.Remove.
        [HarmonyPatch(typeof(ListerBuildings), nameof(ListerBuildings.Remove))]
        static class Patch_ListerBuildingsRemove
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var remove = AccessTools.Method(typeof(List<Building>), nameof(List<Building>.Remove));
                var helper = AccessTools.Method(typeof(MapGenBulkDespawn), nameof(RemoveBuilding));
                int n = 0;
                foreach (var ci in instructions)
                {
                    if ((ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call) && Equals(ci.operand, remove))
                    {
                        n++;
                        var c = new CodeInstruction(OpCodes.Call, helper);
                        c.labels.AddRange(ci.labels);
                        c.blocks.AddRange(ci.blocks);
                        yield return c;
                        continue;
                    }
                    yield return ci;
                }
                if (n == 0) Log.Warning("[Gone to Plaid] ListerBuildings.Remove looks different in this game version; left unchanged.");
            }
        }

        public static bool RemoveBuilding(List<Building> list, Building b)
        {
            if (list == null || b == null || list.Count < Big || FastSearchOff) return list != null && list.Remove(b);
            if (b.def?.building != null && b.def.building.isNaturalRock) return false;      // never put into these lists (ListerBuildings.Add), so there is nothing to look for
            int i;
            try { i = FindRef(list, b); } catch { return list.Remove(b); }
            if (i < 0) return false;   // a definite miss
            list.RemoveAt(i);          // same as List.Remove: the rest keeps its order
            return true;
        }
    }
}
