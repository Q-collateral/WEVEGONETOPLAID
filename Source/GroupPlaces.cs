using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using Verse;
using Verse.Glow;
using Verse.Utility;

namespace GoneToPlaid
{
    // Groups of junk, prefabs of ruins (GenStep_ScatterGroup, GenStep_ScatterGroupPrefabs).
    //  - What stands where is worked out while a place is looked for, thrown away, and worked out once more with other dice when the place is used. Here the first one is used. The second one practically never
    //    failed (the game would have said so in the log), so there isn't more junk than before.
    //  - For every tile under a building all conditions of the step are asked again, but always about the middle of the group, so the answer is always the same. Here each is asked once for each place.
    //  - For every building in every direction the list of all areas already used is gone through. Here they are drawn on a map of bits.
    //  - The directions a prefab can have are taken out of its flags with reflection each time. Here once for each combination.
    public static class GroupPlaces
    {
        static bool On => (PlaidMod.Settings?.speedMapPieces ?? true) && MapGenerator.mapBeingGenerated != null && !Making.Off; public static long reused, asked, answered, areas, calculated;
        public static string Report() => calculated == 0 ? "" : (GroupsFast.Report() is var r && r != "" ? r + "; " : "") + $"groups of junk and ruins: {calculated:N0} worked out, {reused:N0} used twice, conditions asked {asked:N0} times instead of {asked + answered:N0}"; public static void Zero() => reused = asked = answered = areas = calculated = 0;

        // ---------------- the first result is used
        static GenStep_Scatterer foundBy; static IntVec3 foundAt; static CellRect foundRect; static readonly List<GenStep_ScatterGroup.ThingSpawn> foundThings = new List<GenStep_ScatterGroup.ThingSpawn>(); static object foundPrefab; static int looking, putting; static GenStep_Scatterer puttingBy; static IntVec3 puttingAt;
        static void Forget() { foundBy = null; foundThings.Clear(); foundPrefab = null; }
        [HarmonyPatch]
        static class Patch_Looking
        {
            static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.DeclaredMethod(typeof(GenStep_ScatterGroup), "CanScatterAt"); yield return AccessTools.DeclaredMethod(typeof(GenStep_ScatterGroupPrefabs), "CanScatterAt"); }
            static void Prefix() { looking++; Forget(); } static void Finalizer() { looking--; }
        }
        [HarmonyPatch]
        static class Patch_Putting
        {
            static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.DeclaredMethod(typeof(GenStep_ScatterGroup), "ScatterAt"); yield return AccessTools.DeclaredMethod(typeof(GenStep_ScatterGroupPrefabs), "ScatterAt"); }
            static void Prefix(GenStep_Scatterer __instance, IntVec3 __0) { putting++; puttingBy = __instance; puttingAt = __0; } static void Finalizer() { putting--; puttingBy = null; Forget(); GroupsFast.Changed(); }
        }
        static bool Known(GenStep_Scatterer by, IntVec3 at) => On && putting == 1 && looking == 0 && foundBy != null && ReferenceEquals(foundBy, by) && foundAt == at && ReferenceEquals(puttingBy, by) && puttingAt == at;
        [HarmonyPatch(typeof(GenStep_ScatterGroup), "CalculateScatterInformation")]
        static class Patch_Things
        {
            static bool Prefix(GenStep_ScatterGroup __instance, IntVec3 __0, Map __1, ref CellRect __2, List<GenStep_ScatterGroup.ThingSpawn> __3, ref bool __result) { answers.Clear(); if (!Known(__instance, __0) || foundThings.Count == 0) { calculated++; if (!On || !GroupsFast.Can(__instance, __1)) return true; var map = __1; __result = GroupsFast.Work(__instance, __0, map, ref __2, __3, () => AllAllow(__instance, __0, map)); return false; } __2 = foundRect; __3.AddRange(foundThings); __result = true; reused++; Forget(); return false; }
            static void Postfix(GenStep_ScatterGroup __instance, IntVec3 __0, CellRect __2, List<GenStep_ScatterGroup.ThingSpawn> __3, bool __result) { if (looking == 0 || !__result || __3.Count == 0) return; foundBy = __instance; foundAt = __0; foundRect = __2; foundThings.Clear(); foundThings.AddRange(__3); }
        }
        [HarmonyPatch(typeof(GenStep_ScatterGroupPrefabs), "CalculateScatterInformation")]
        static class Patch_Prefabs
        {
            static bool Prefix(GenStep_ScatterGroupPrefabs __instance, IntVec3 __0, ref GenStep_ScatterGroupPrefabs.PrefabSpawn __2, ref bool __result) { answers.Clear(); if (!Known(__instance, __0) || foundPrefab == null) { calculated++; return true; } __2 = (GenStep_ScatterGroupPrefabs.PrefabSpawn)foundPrefab; __result = true; reused++; Forget(); return false; }
            static void Postfix(GenStep_ScatterGroupPrefabs __instance, IntVec3 __0, GenStep_ScatterGroupPrefabs.PrefabSpawn __2, bool __result) { if (looking == 0 || !__result) return; foundBy = __instance; foundAt = __0; foundPrefab = __2; }
        }

        // ---------------- conditions once for each place, used areas as bits
        static readonly List<(ScattererValidator who, IntVec3 at, bool yes)> answers = new List<(ScattererValidator, IntVec3, bool)>();
        static bool Allows(ScattererValidator v, IntVec3 at, Map map) { if (!On) return v.Allows(at, map); foreach (var a in answers) if (ReferenceEquals(a.who, v) && a.at == at) { answered++; return a.yes; } bool yes = v.Allows(at, map); asked++; answers.Add((v, at, yes)); return yes; }
        static readonly AccessTools.FieldRef<GenStep_Scatterer, bool> fallback = AccessTools.FieldRefAccess<GenStep_Scatterer, bool>("useFallback");
        internal static bool AllAllow(GenStep_Scatterer s, IntVec3 at, Map map) { var l = fallback(s) ? s.fallbackValidators : s.validators; if (l != null) foreach (var v in l) if (!Allows(v, at, map)) return false; return true; }
        static readonly List<CellRect> none = new List<CellRect>(0), one = new List<CellRect> { default };
        static List<CellRect> Overlapping(List<CellRect> used, CellRect r) { if (!On || used.Count < 8) return used; areas++; if (!Used.Any(used, r, MapGenerator.mapBeingGenerated)) return none; one[0] = r; return one; }
        public static class Used
        {
            static ulong[] bits = new ulong[0]; static int w, h, row, count; static List<CellRect> of; static CellRect last;
            static TileMap taken;
            public static bool Any(List<CellRect> used, CellRect r, Map map)
            {
                if (Templates.On)
                {
                    if (!ReferenceEquals(of, used) || taken == null || taken.w != map.Size.x || taken.h != map.Size.z || used.Count < count || count > 0 && !used[count - 1].Equals(last)) { of = used; count = 0; if (taken == null || taken.w != map.Size.x || taken.h != map.Size.z) taken = new TileMap(map.Size.x, map.Size.z); else taken.Clear(); w = h = 0; }
                    for (; count < used.Count; count++) { last = used[count]; taken.Fill(last.minX, last.minZ, last.maxX, last.maxZ); } return taken.Any(r.minX, r.minZ, r.maxX, r.maxZ);
                }
                if (!ReferenceEquals(of, used) || w != map.Size.x || h != map.Size.z || used.Count < count || count > 0 && !used[count - 1].Equals(last)) { of = used; w = map.Size.x; h = map.Size.z; row = w + 63 >> 6; count = 0; if (bits.Length < row * h) bits = new ulong[row * h]; else Array.Clear(bits, 0, row * h); }
                for (; count < used.Count; count++) { var u = used[count]; last = u; int a = Math.Max(0, u.minX), b = Math.Min(w - 1, u.maxX); if (a <= b) for (int z = Math.Max(0, u.minZ), e = Math.Min(h - 1, u.maxZ); z <= e; z++) for (int k = a >> 6; k <= b >> 6; k++) bits[z * row + k] |= Mask(k, a, b); }
                int x0 = Math.Max(0, r.minX), x1 = Math.Min(w - 1, r.maxX); if (x0 > x1) return false; for (int z = Math.Max(0, r.minZ), e = Math.Min(h - 1, r.maxZ); z <= e; z++) for (int k = x0 >> 6; k <= x1 >> 6; k++) if ((bits[z * row + k] & Mask(k, x0, x1)) != 0) return true; return false;
            }
            static ulong Mask(int k, int a, int b) { int lo = Math.Max(a - (k << 6), 0), hi = Math.Min(b - (k << 6), 63); return (hi - lo == 63 ? ulong.MaxValue : (1UL << hi - lo + 1) - 1) << lo; }
            public static void Forget() { of = null; bits = new ulong[0]; taken = null; w = h = 0; count = 0; }
        }
        [HarmonyPatch]
        static class Patch_CanSpawn
        {
            static IEnumerable<MethodBase> TargetMethods() => new[] { typeof(GenStep_ScatterGroup), typeof(GenStep_ScatterGroupPrefabs) }.SelectMany(t => AccessTools.GetDeclaredMethods(t)).Where(m => m.Name.Contains("g__CanSpawn"));
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase __originalMethod)
            {
                var asks = AccessTools.Method(typeof(ScattererValidator), nameof(ScattererValidator.Allows)); int n = 0; bool rect = __originalMethod.GetMethodBody().LocalVariables is var v && v.Count > 0 && v[0].LocalType == typeof(CellRect);
                foreach (var c in code)
                {
                    if (c.Calls(asks)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(GroupPlaces), nameof(Allows)); n++; } yield return c;
                    if (rect && c.opcode == OpCodes.Ldfld && c.operand is FieldInfo f && f.Name == "usedRects" && f.FieldType == typeof(List<CellRect>)) { yield return new CodeInstruction(OpCodes.Ldloc_0); yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(GroupPlaces), nameof(Overlapping))); }
                }
                if (n == 0) Log.Warning("[Gone to Plaid] " + __originalMethod.Name + " looks different in this game version; ruins are made at the game's speed.");
            }
        }
        [HarmonyPatch]
        static class Patch_Directions
        {
            static readonly Dictionary<int, Rot4[]> known = new Dictionary<int, Rot4[]>(); static MethodBase TargetMethod() => AccessTools.GetDeclaredMethods(typeof(GenStep_ScatterGroupPrefabs)).First(m => m.Name.Contains("g__WritePossibleRotations"));
            static bool Prefix(PrefabDef __0) { if (!On) return true; int k = (int)__0.rotations; if (!known.TryGetValue(k, out var r)) { var l = new List<Rot4>(); foreach (var f in __0.rotations.GetBitFlags()) l.Add((RotEnum)(object)f); known[k] = r = l.ToArray(); } var t = GenStep_ScatterGroupPrefabs.tmpPossibleRotations; t.Clear(); foreach (var x in r) t.Add(x); t.Shuffle(); return false; }
        }
    }

    // Pollution of a new map (and of a polluted place in play) grows tile by tile from a queue. Before a tile goes into the queue, the whole queue is searched for it, for each of its neighbours. Here a set beside the
    // queue knows what is in it. The queue stays the game's: the same tiles in the same order. Its comparer also kept the last map alive; it is let go at the end.
    [HarmonyPatch(typeof(PollutionUtility), nameof(PollutionUtility.GrowPollutionAt))]
    public static class PollutionQueue
    {
        static readonly HashSet<IntVec3> inside = new HashSet<IntVec3>(); public static long asked;
        static void Clear(FastPriorityQueue<IntVec3> q) { q.Clear(); inside.Clear(); } static void Push(FastPriorityQueue<IntVec3> q, IntVec3 c) { q.Push(c); inside.Add(c); } static IntVec3 Pop(FastPriorityQueue<IntVec3> q) { var c = q.Pop(); inside.Remove(c); return c; } static bool Contains(FastPriorityQueue<IntVec3> q, IntVec3 c) { asked++; return inside.Contains(c); }
        static bool Prepare() => PlaidMod.Settings.speedMapPieces; static void Prefix() => inside.Clear();
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var l = code.ToList(); int n = 0; foreach (var c in l) if (c.operand is MethodInfo m && m.DeclaringType == typeof(FastPriorityQueue<IntVec3>) && m.Name is "Clear" or "Push" or "Pop" or "Contains" && c.operand is MethodInfo k && k.DeclaringType == typeof(FastPriorityQueue<IntVec3>)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(PollutionQueue), k.Name); n++; }
            if (n != 6) throw new Exception("the growing of pollution looks different in this game version (" + n + ")"); return l;
        }
        static void Finalizer() { inside.Clear(); PollutionUtility.tmpPollutableCells = null; }
    }

    // Where the next patch of pollution starts is thrown with a weight for every tile of the map, and patches are at most 1,000 tiles: a polluted map of 1000 x 1000 needs hundreds of them. For each one the game works
    // out the weights of all tiles twice. They only depend on the tile, so here their sums are kept while one map is polluted, and the tile is found by halving. The sums are added up in the same order with the same
    // precision: the same throw of the dice gives the same tile.
    [HarmonyPatch(typeof(PollutionUtility), nameof(PollutionUtility.PolluteMapToPercent))]
    public static class PollutionStarts
    {
        static float[] sums; static object of; static int count; public static long kept;
        static void Prefix() { sums = null; of = null; } static void Finalizer() { sums = null; of = null; }
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            int n = 0; foreach (var c in code) { if (c.operand is MethodInfo m && m.Name == "RandomElementByWeight" && m.IsGenericMethod && m.GetGenericArguments()[0] == typeof(IntVec3)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(PollutionStarts), nameof(Pick)); n++; } yield return c; }
            if (n != 1) Log.Warning("[Gone to Plaid] PolluteMapToPercent looks different in this game version; pollution is spread at the game's speed.");
        }
        internal static IntVec3 Pick(IEnumerable<IntVec3> from, Func<IntVec3, float> weight)
        {
            if (!(from is IList<IntVec3> l) || l.Count < 2) return from.RandomElementByWeight(weight); if (sums == null || !ReferenceEquals(of, from) || count != l.Count) { sums = null; var s = new float[l.Count]; float all = 0f; for (int i = 0; i < s.Length; i++) { float w = weight(l[i]); if (w < 0f) return from.RandomElementByWeight(weight); all += w; s[i] = all; } sums = s; of = from; count = l.Count; }
            float total = sums[count - 1]; if (!(total > 0f)) return from.RandomElementByWeight(weight); float at = Rand.Value * total; int a = 0, b = count - 1; while (a < b) { int mid = a + b >> 1; if (sums[mid] >= at) b = mid; else a = mid + 1; }
            // a tile without weight is never taken: the first one that has some
            while (a < count - 1 && !(sums[a] > (a == 0 ? 0f : sums[a - 1]))) a++; kept++; return l[a];
        }
    }

    // Every light on a map has a small picture of its own of how far it shines. The game gives each of them room for the largest light there can be: 81 x 81 tiles, 26 KB. Every tile of lava is a light, and shines
    // three tiles far: 49 tiles, 196 bytes. A lake of lava on a map of 1000 x 1000 took 4.5 GB and nine seconds that way. Here a light gets the room it needs. A place that was given back is known by its size and
    // found at once; the game looks through all lights from the first for each new one.
    public static class LightRoom
    {
        sealed class Free { public readonly Dictionary<int, Stack<int>> bySize = new Dictionary<int, Stack<int>>(); } static readonly ConditionalWeakTable<object, Free> of = new ConditionalWeakTable<object, Free>(); static int need; public static long small, full, again;
        public static string Report() => small + full == 0 ? "" : $"room for lights: {small:N0} of their own size, {full:N0} full, {again:N0} places used again"; public static void Zero() => small = full = again = 0;
        static int Tiles(float radius) { int d = Mathf.CeilToInt(radius * 2f + 1f), r = Mathf.CeilToInt(radius); d = Math.Max(d, r * 2 + 1); return d <= 0 || d >= 81 ? 6561 : d * d; }
        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.RegisterTerrain))]
        static class Patch_Terrain { static bool Prepare() => PlaidMod.Settings.speedGlowGrid; static void Prefix(GlowGrid __instance, IntVec3 __0) => need = Tiles(__instance.map.terrainGrid.TerrainAt(__instance.map.cellIndices.CellToIndex(__0)).glowRadius); static void Finalizer() => need = 0; }
        static bool later; internal static void Need(float radius, bool notYet = false) { need = radius < 0f ? 0 : Tiles(radius); later = notYet; }      // (for the lamp that is being put on the list)
        [HarmonyPatch(typeof(GlowGrid.GlowPool), nameof(GlowGrid.GlowPool.Take))]
        static class Patch_Take
        {
            static bool Prepare() => PlaidMod.Settings.speedGlowGrid;
            static bool Prefix(GlowGrid.GlowPool __instance, ref int __result)
            {
                int size = need > 0 ? need : 6561; if (!of.TryGetValue(__instance, out var free)) { free = new Free(); for (int i = __instance.pool.Length - 1; i >= 0; i--) if (!__instance.pool[i].inUse) Give(free, __instance.pool[i].colors.Length, i); of.Add(__instance, free); }
                if (free.bySize.TryGetValue(size, out var s) && s.Count > 0) { int i = s.Pop(); var a = __instance.pool[i]; a.Take(); __instance.pool[i] = a; __result = i; again++; return false; }
                // (a lamp gets its room when it turns out that it needs a picture of its own: until then one tile)
                if (later) { size = 1; if (free.bySize.TryGetValue(1, out s) && s.Count > 0) { int i = s.Pop(); var a = __instance.pool[i]; a.Take(); __instance.pool[i] = a; __result = i; again++; return false; } }
                var n = new LocalGlowArea { inUse = false, colors = new UnsafeList<Color32>(size, Allocator.Persistent, NativeArrayOptions.ClearMemory) }; n.colors.Resize(size, NativeArrayOptions.ClearMemory); n.Take(); __instance.pool.Add(n); __result = __instance.pool.Length - 1; if (size == 6561) full++; else small++; return false;
            }
        }
        static void Give(Free f, int size, int i) { if (!f.bySize.TryGetValue(size, out var s)) f.bySize[size] = s = new Stack<int>(); s.Push(i); }
        [HarmonyPatch(typeof(GlowGrid.GlowPool), nameof(GlowGrid.GlowPool.ReturnSet))]
        static class Patch_Return { static bool Prepare() => PlaidMod.Settings.speedGlowGrid; static void Postfix(GlowGrid.GlowPool __instance, int __0) { if (of.TryGetValue(__instance, out var f)) Give(f, __instance.pool[__0].colors.Length, __0); } }
    }
}
