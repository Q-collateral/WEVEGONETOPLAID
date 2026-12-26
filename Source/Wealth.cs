using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // What a colony is worth is counted anew when somebody asks and the last count is more than 5,000 ticks old: every item, building, floor and person of the map at
    // once. Over half of it went into one question: for every single item the game goes through all recipes to find the one it is made by. Here
    //  - the recipe for a kind is looked for once and kept (as long as the game's list of recipes stays the same),
    //  - during a count, the basic value of a kind made of a material is worked out once,
    //  - floors are looked through by all cores; their values are then added up in the game's order.
    //  - simple items (steel, wood, meals: nothing about one of them but its kind, material and condition changes its value) are asked for once per kind, material
    //    and condition; the second one alike is worked out by the game too and compared, and a kind where they differ is left to the game.
    // The numbers are the same.
    public static class Wealth
    {
        public static bool Check; public static long counts, recipes, bases, checkedValues, wrong; public static double ms, mostMs; public static string firstWrong = "";
        public static void Zero() { counts = recipes = bases = checkedValues = wrong = items = twice = odd = 0; firstOdd = ""; ms = mostMs = 0; firstWrong = ""; }
        static int depth; static readonly Stopwatch clock = new Stopwatch(); static readonly Dictionary<(BuildableDef, ThingDef), float> basic = new Dictionary<(BuildableDef, ThingDef), float>(new Two());
        // (by the object itself: the game's own way of telling kinds apart reads their names)
        sealed class Two : IEqualityComparer<(BuildableDef, ThingDef)> { public bool Equals((BuildableDef, ThingDef) a, (BuildableDef, ThingDef) b) => ReferenceEquals(a.Item1, b.Item1) && ReferenceEquals(a.Item2, b.Item2); public int GetHashCode((BuildableDef, ThingDef) k) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(k.Item1) * 31 + (k.Item2 == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(k.Item2)); }
        static bool On => PlaidMod.Settings.speedWealth && MapWork.Has(MapWork.Wealth) && Optimizations.Applied; static bool Main => Environment.CurrentManagedThreadId == SpeedCaches.mainThread;

        [HarmonyPatch(typeof(WealthWatcher), nameof(WealthWatcher.ForceRecount))]
        static class Patch_Count
        {
            [HarmonyPriority(Priority.First)] static void Prefix() { if (!Main) return; if (depth++ == 0) { basic.Clear(); worth.Clear(); clock.Restart(); try { plainStat = On && PlainStat(); } catch { plainStat = false; } } }
            [HarmonyPriority(Priority.Last)] static void Finalizer() { if (!Main || depth == 0) return; if (--depth == 0) { basic.Clear(); worth.Clear(); plainStat = false; double t = clock.Elapsed.TotalMilliseconds; counts++; ms += t; mostMs = Math.Max(mostMs, t); } }
        }

        // ---------------- the recipe a kind is made by ----------------
        static readonly Dictionary<BuildableDef, RecipeDef> madeBy = new Dictionary<BuildableDef, RecipeDef>(ReferenceEqualityComparer.Instance); static List<RecipeDef> from; static int version;
        [HarmonyPatch(typeof(StatWorker_MarketValue), nameof(StatWorker_MarketValue.CalculableRecipe))]
        static class Patch_Recipe
        {
            static bool Prepare() => PlaidMod.Settings.speedWealth;
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(BuildableDef def, ref RecipeDef __result, bool __runOriginal, out bool __state)
            {
                __state = false; if (!__runOriginal || !On || !Main || def == null) return true; if (!def.CostList.NullOrEmpty() || def.CostStuffCount > 0) return true;   // answered at once by the game
                var l = DefDatabase<RecipeDef>.AllDefsListForReading; int v = ListVersion<RecipeDef>.Of(l); if (!ReferenceEquals(l, from) || v != version) { madeBy.Clear(); from = l; version = v; }
                if (!madeBy.TryGetValue(def, out var r)) { __state = true; return true; } recipes++; __result = r; return false;
            }
            [HarmonyPriority(Priority.First)]
            static void Postfix(BuildableDef def, RecipeDef __result, bool __state) { if (__state) madeBy[def] = __result; }
        }
        [HarmonyPatch(typeof(StatWorker_MarketValue), nameof(StatWorker_MarketValue.CalculatedBaseMarketValue))]
        static class Patch_Basic
        {
            static bool Prepare() => PlaidMod.Settings.speedWealth;
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(BuildableDef def, ThingDef stuffDef, ref float __result, bool __runOriginal, out bool __state)
            {
                __state = false; if (depth == 0 || !__runOriginal || !On || !Main || def == null) return true; if (!basic.TryGetValue((def, stuffDef), out float v)) { __state = true; return true; } bases++; __result = v; return false;
            }
            [HarmonyPriority(Priority.First)]
            static void Postfix(BuildableDef def, ThingDef stuffDef, float __result, bool __state) { if (__state) basic[(def, stuffDef)] = __result; }
        }

        // ---------------- simple items ----------------
        static bool plainStat, asking; static readonly Dictionary<(ThingDef, ThingDef, int), (float v, bool sure)> worth = new Dictionary<(ThingDef, ThingDef, int), (float, bool)>(new Three()); static byte[] simple = Array.Empty<byte>(); static int defsThen; public static long items, twice, odd; public static string firstOdd = "";
        sealed class Three : IEqualityComparer<(ThingDef, ThingDef, int)> { public bool Equals((ThingDef, ThingDef, int) a, (ThingDef, ThingDef, int) b) => a.Item3 == b.Item3 && ReferenceEquals(a.Item1, b.Item1) && ReferenceEquals(a.Item2, b.Item2); public int GetHashCode((ThingDef, ThingDef, int) k) => (k.Item1.index * 65599 + (k.Item2?.index ?? 0)) * 31 + k.Item3; }
        // the stat has the worker and the parts this was written for, and nobody has changed how they work
        static bool PlainStat()
        {
            var s = StatDefOf.MarketValue; if (s == null || s.immutable || s.Worker?.GetType() != typeof(StatWorker_MarketValue) || !s.postProcessStatFactors.NullOrEmpty() || !s.statFactors.NullOrEmpty()) return false; var parts = new[] { "StatPart_Health", "StatPart_Age", "StatPart_Quality", "StatPart_WornByCorpse", "StatPart_IsCorpseFresh", "StatPart_WeaponTraitsMarketValueOffset", "StatPart_Biocoded", "StatPart_ReloadMarketValue", "StatPart_Genes" };
            if (s.parts != null) foreach (var p in s.parts) { var t = p.GetType(); if (t.Assembly != typeof(StatPart).Assembly || !parts.Contains(t.Name) || Optimizations.OthersPatch(AccessTools.Method(t, "TransformValue"))) return false; }
            foreach (var m in new[] { AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.MarketValue)), AccessTools.Method(typeof(StatExtension), "GetStatValue"), AccessTools.Method(typeof(StatWorker_MarketValue), "GetValueUnfinalized"), AccessTools.Method(typeof(StatWorker), "GetValueUnfinalized"), AccessTools.Method(typeof(StatWorker), "FinalizeValue"), AccessTools.Method(typeof(StatPart_Curve), "TransformValue"), AccessTools.Method(typeof(StatWorker), "GetValue", new[] { typeof(StatRequest), typeof(bool) }), AccessTools.Method(typeof(StatWorker), "GetValue", new[] { typeof(Thing), typeof(bool), typeof(int) }) }) if (m == null || Optimizations.OthersPatch(m)) return false;
            int defs = DefDatabase<ThingDef>.DefCount; if (defs != defsThen) { defsThen = defs; simple = new byte[DefDatabase<ThingDef>.AllDefsListForReading.Max(d => d.index) + 1]; } return true;
        }
        static bool SimpleKind(ThingDef d)
        {
            if (d.thingClass == typeof(Thing)) return d.comps.NullOrEmpty(); if (d.thingClass != typeof(ThingWithComps)) return false; if (d.comps != null) foreach (var c in d.comps)
            {
                var t = c?.compClass; if (t == null || t.Assembly != typeof(ThingComp).Assembly || typeof(CompQuality).IsAssignableFrom(t) || typeof(CompBiocodable).IsAssignableFrom(t) || typeof(CompStyleable).IsAssignableFrom(t) || typeof(CompUniqueWeapon).IsAssignableFrom(t) || t.GetInterfaces().Any(i => i.Name.Contains("Reloadable") || i.Name.Contains("Charges"))) return false;
                foreach (var n in new[] { "GetStatOffset", "GetStatFactor" }) { var m = AccessTools.Method(t, n); if (m == null || m.DeclaringType != typeof(ThingComp) || Optimizations.OthersPatch(m)) return false; }
            }
            return true;
        }
        [HarmonyPatch(typeof(Thing), nameof(Thing.MarketValue), MethodType.Getter)]
        static class Patch_Item
        {
            static bool Prepare() => PlaidMod.Settings.speedWealth;
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(Thing __instance, ref float __result, bool __runOriginal)
            {
                if (depth == 0 || !plainStat || asking || !__runOriginal || !Main) return true; var t = __instance; var d = t.def; int i = d.index; if ((uint)i >= (uint)simple.Length) return true; byte b = simple[i]; if (b == 0) simple[i] = b = (byte)(SimpleKind(d) ? 1 : 2); if (b != 1) return true;
                if (t is ThingWithComps w) { if (t.GetType() != typeof(ThingWithComps) || (w.comps?.Count ?? 0) != (d.comps?.Count ?? 0)) return true; } else if (t.GetType() != typeof(Thing)) return true;
                var k = (d, t.stuffInt, d.useHitPoints ? t.HitPoints : 0); bool known = worth.TryGetValue(k, out var e); if (known && e.sure && !Check) { items++; __result = e.v; return false; }
                float v; asking = true; try { v = t.MarketValue; } finally { asking = false; } __result = v; if (!known) { worth[k] = (v, false); return false; }
                twice++; if (BitConverter.SingleToInt32Bits(v) == BitConverter.SingleToInt32Bits(e.v)) worth[k] = (v, true); else { simple[i] = 2; odd++; if (firstOdd == "") firstOdd = $"{t}: {v} and {e.v}"; } return false;
            }
        }

        // ---------------- floors ----------------
        static List<float>[] found = Array.Empty<List<float>>();
        [HarmonyPatch(typeof(WealthWatcher), nameof(WealthWatcher.CalculateWealthFloors))]
        static class Patch_Floors
        {
            static bool Prepare() => PlaidMod.Settings.speedWealth;
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(WealthWatcher __instance, ref float __result, bool __runOriginal)
            {
                if (!__runOriginal || !On || !Main) return true; var m = __instance.map; var top = m.terrainGrid.topGrid; var under = m.terrainGrid.foundationGrid; var fog = m.fogGrid.FogGrid_Unsafe; if (!fog.IsCreated) return true; int n = m.Size.x * m.Size.z; var worth = WealthWatcher.cachedTerrainMarketValue; if (n < 40000 || top.Length < n || under.Length < n || worth == null) return true;
                const int unit = 1 << 14; int pieces = (n + unit - 1) / unit; if (found.Length < pieces) { int was = found.Length; Array.Resize(ref found, pieces); for (int i = was; i < pieces; i++) found[i] = new List<float>(); }
                WorkScheduler.For(pieces, 1, (a, b) => { for (int c = a; c < b; c++) { var l = found[c]; l.Clear(); for (int i = c * unit, to = Math.Min(n, i + unit); i < to; i++) { var t = top[i]; var u = under[i]; if (t != null) { float v = worth[t.index]; if (v != 0f && !fog.IsSet(i)) l.Add(v); } if (u != null) { float v = worth[u.index]; if (v != 0f) l.Add(v); } } } });
                float sum = 0f; for (int c = 0; c < pieces; c++) { var l = found[c]; for (int i = 0; i < l.Count; i++) sum += l[i]; l.Clear(); } __result = sum;
                if (Check) { float g = 0f; for (int i = 0; i < n; i++) { if (!fog.IsSet(i) && top[i] != null) g += worth[top[i].index]; if (under[i] != null) g += worth[under[i].index]; } checkedValues++; if (BitConverter.SingleToInt32Bits(g) != BitConverter.SingleToInt32Bits(sum)) { wrong++; if (firstWrong == "") firstWrong = $"floors {sum} instead of {g}"; } } return false;
            }
        }
        public static void Forget() { basic.Clear(); worth.Clear(); depth = 0; plainStat = false; }
        public static string Report() => counts == 0 ? "what the colony is worth: not counted" : $"what the colony is worth: counted {counts} times, {ms / counts:0.0} ms each (longest {mostMs:0.0}); recipes known already {recipes:N0}, basic values {bases:N0}, items like one before {items:N0} (compared {twice:N0}, kinds that differ {odd}{(firstOdd == "" ? "" : ": " + firstOdd)}){(checkedValues > 0 ? $"; compared {checkedValues}, wrong {wrong} {firstWrong}" : "")}";
    }
}
