using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // ------------------------------------------------------------------------------------------------------------
    // Pawn silhouettes (drawn when zoomed out, and for every pawn behind something): the game keeps their materials in a
    // dictionary keyed by a small private struct that has its own hash code but no Equals, so every lookup compares keys
    // with the runtime's general struct comparison, field by field through reflection. At 350 colonists that was 4.5% of
    // all the game's time. Here the same cache uses a comparer that compares the same five fields directly (the same
    // way: each reference field with its Equals, each number and enum by value). The game's two methods that use the
    // cache are pointed at this one; it starts empty and fills as the game's own would.
    [HarmonyPatch]
    public static class SilhouetteKeyComparer
    {
        static FieldInfo original, mine;
        public static string problem;

        static bool Prepare()
        {
            try
            {
                if (!PlaidMod.Settings.speedSilhouettes) return false;
                original = AccessTools.Field(typeof(SilhouetteUtility), "materialCache");
                if (original == null) { problem = "the cache isn't there"; return false; }
                var dictType = original.FieldType;
                if (!dictType.IsGenericType || dictType.GetGenericTypeDefinition() != typeof(Dictionary<,>)) { problem = "the cache isn't a dictionary"; return false; }
                var keyType = dictType.GetGenericArguments()[0];
                if (!keyType.IsValueType) { problem = "the key isn't a struct"; return false; }
                // only when the key really has no Equals of its own (if a game update adds one, nothing to fix)
                var eq = keyType.GetMethod("Equals", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly, null, new[] { typeof(object) }, null);
                if (eq != null) { problem = "the key compares itself now"; return false; }
                var holder = typeof(Holder<>).MakeGenericType(dictType);
                mine = holder.GetField(nameof(Holder<object>.value));
                if (mine.GetValue(null) == null)
                {
                    var comparer = Activator.CreateInstance(typeof(FieldwiseComparer<>).MakeGenericType(keyType));
                    mine.SetValue(null, Activator.CreateInstance(dictType, comparer));
                }
                return true;
            }
            catch (Exception e) { problem = e.Message; return false; }
        }

        static IEnumerable<MethodBase> TargetMethods()
        {
            var a = AccessTools.Method(typeof(SilhouetteUtility), "GetCachedSilhouetteData");
            var b = AccessTools.Method(typeof(SilhouetteUtility), "NotifyGraphicDirty");
            if (a != null) yield return a;
            if (b != null) yield return b;
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase __originalMethod)
        {
            int n = 0;
            foreach (var ci in code)
            {
                if (ci.opcode == OpCodes.Ldsfld && Equals(ci.operand, original)) { ci.operand = mine; n++; }
                yield return ci;
            }
            if (n == 0) Log.Warning("[Gone to Plaid] Silhouette cache: no use of the cache found in " + __originalMethod.Name + ".");
        }

        public static class Holder<T> { public static T value; }

        public sealed class FieldwiseComparer<T> : IEqualityComparer<T> where T : struct
        {
            readonly Func<T, T, bool> eq;
            public FieldwiseComparer()
            {
                var a = Expression.Parameter(typeof(T), "a"); var b = Expression.Parameter(typeof(T), "b");
                Expression body = Expression.Constant(true);
                var objEquals = typeof(object).GetMethod(nameof(object.Equals), BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(object), typeof(object) }, null);
                foreach (var f in typeof(T).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    Expression fa = Expression.Field(a, f), fb = Expression.Field(b, f), e;
                    var ft = f.FieldType;
                    if (ft.IsEnum) e = Expression.Equal(Expression.Convert(fa, Enum.GetUnderlyingType(ft)), Expression.Convert(fb, Enum.GetUnderlyingType(ft)));
                    else if (ft.IsPrimitive && ft != typeof(float) && ft != typeof(double)) e = Expression.Equal(fa, fb);
                    else if (ft.IsValueType)
                    {
                        // floats included: the struct comparison uses their Equals (NaN equals NaN), so do the same
                        var cmpType = typeof(EqualityComparer<>).MakeGenericType(ft);
                        var def = Expression.Property(null, cmpType.GetProperty("Default"));
                        e = Expression.Call(def, cmpType.GetMethod("Equals", new[] { ft, ft }), fa, fb);
                    }
                    else e = Expression.Call(objEquals, Expression.Convert(fa, typeof(object)), Expression.Convert(fb, typeof(object)));
                    body = Expression.AndAlso(body, e);
                }
                eq = Expression.Lambda<Func<T, T, bool>>(body, a, b).Compile();
            }
            public bool Equals(T x, T y) => eq(x, y);
            public int GetHashCode(T x) => x.GetHashCode();
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // The scenario's stat factors: every stat worked out for every thing asks the scenario for its factor, which looks
    // through all of the scenario's parts for the stat factor parts (5.8% of tick time at 350 colonists; Crashlanded has
    // none). Here the stat factor parts are listed once, again whenever the parts list changes, and multiplied in the
    // same order as the game does.
    [HarmonyPatch(typeof(Scenario), nameof(Scenario.GetStatFactor))]
    public static class ScenarioStatFactorParts
    {
        sealed class Snap { public Scenario scen; public List<ScenPart> list; public int version, count; public ScenPart_StatFactor[] parts; }
        static volatile Snap snap;
        static readonly AccessTools.FieldRef<Scenario, List<ScenPart>> partsOf = AccessTools.FieldRefAccess<Scenario, List<ScenPart>>("parts");
        public static long rebuilt;

        static bool Prepare() => PlaidMod.Settings.speedScenarioFactors;

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(Scenario __instance, StatDef stat, ref float __result)
        {
            var list = partsOf(__instance);
            if (list == null) return true;
            var s = snap;
            int v = ListVersion<ScenPart>.Of(list);
            if (s == null || s.scen != __instance || s.list != list || s.version != v || s.count != list.Count)
            {
                var found = new List<ScenPart_StatFactor>();
                for (int i = 0; i < list.Count; i++) if (list[i] is ScenPart_StatFactor f) found.Add(f);
                s = new Snap { scen = __instance, list = list, version = v, count = list.Count, parts = found.ToArray() };
                snap = s; rebuilt++;
            }
            float num = 1f;
            var parts = s.parts;
            for (int i = 0; i < parts.Length; i++) num *= parts[i].GetStatFactor(stat);
            __result = num;
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Plant sway: every tick the current map's wind sets the sway value on every plant material. Setting a material
    // value takes a lock shared with the render thread (1.2% of tick time at 350 colonists), and only the value set last
    // before a frame is drawn is ever seen. Here the value is kept during the ticks and set on the materials once, after
    // the frame's ticks and before it is drawn; the same value the game would have left on them.
    [HarmonyPatch(typeof(WindManager), nameof(WindManager.WindManagerTick))]
    public static class WindSwayOncePerFrame
    {
        static bool pending; static int pendingId; static float pendingValue;
        static readonly AccessTools.FieldRef<List<Material>> materials = AccessTools.StaticFieldRefAccess<List<Material>>(AccessTools.Field(typeof(WindManager), "plantMaterials"));
        public static long deferred, applied;
        static bool Prepare() => PlaidMod.Settings.speedWindSway;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var setFloat = AccessTools.Method(typeof(Material), nameof(Material.SetFloat), new[] { typeof(int), typeof(float) });
            var mine = AccessTools.Method(typeof(WindSwayOncePerFrame), nameof(Defer));
            int n = 0;
            var list = code.ToList();
            foreach (var ci in list) if (ci.Calls(setFloat)) n++;
            if (n != 1) { Log.Warning("[Gone to Plaid] Plant sway: found " + n + " material settings (expected 1); left as it is."); return list; }
            foreach (var ci in list) if (ci.Calls(setFloat)) { ci.opcode = OpCodes.Call; ci.operand = mine; }
            return list;
        }

        public static void Defer(Material m, int id, float value)
        {
            pendingId = id; pendingValue = value; pending = true; deferred++;
        }

        // after the frame's ticks, before it's drawn
        [HarmonyPatch(typeof(TickManager), nameof(TickManager.TickManagerUpdate))]
        static class Patch_Apply
        {
            static bool Prepare() => PlaidMod.Settings.speedWindSway;
            static void Postfix() => Apply();
        }

        public static void Apply()
        {
            if (!pending) return;
            pending = false;
            var l = materials();
            if (l == null) return;
            for (int i = 0; i < l.Count; i++) l[i].SetFloat(pendingId, pendingValue);
            applied++;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // "Can this pawn reach that place": the destination regions are made unique by checking every region against
    // every one before it and removing duplicates one at a time (4.5% of tick time at 350 colonists, 14 million calls,
    // nearly all on lists of 16 or fewer, where the cost is the removals shifting the list each time). Here the same
    // result (the first of each region, in the same order) is made in one pass: short lists compare directly,
    // longer ones use a set; the list is shortened once at the end.
    [HarmonyPatch(typeof(Reachability), nameof(Reachability.CanReach), new[] { typeof(IntVec3), typeof(LocalTargetInfo), typeof(PathEndMode), typeof(TraverseParms) })]
    public static class ReachRegionsUnique
    {
        [ThreadStatic] static HashSet<Region> seen;
        public static long fast, small, slow, shortened;
        static bool Prepare() => PlaidMod.Settings.speedReachUnique;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var target = AccessTools.Method(typeof(GenList), nameof(GenList.RemoveDuplicates)).MakeGenericMethod(typeof(Region));
            var mine = AccessTools.Method(typeof(ReachRegionsUnique), nameof(RemoveDuplicates));
            var list = code.ToList();
            int n = 0;
            foreach (var ci in list) if (ci.Calls(target)) { ci.operand = mine; n++; }
            if (n != 1) Log.Warning("[Gone to Plaid] Reach checks: found " + n + " region de-duplications (expected 1).");
            return list;
        }

        public static void RemoveDuplicates(List<Region> list, Func<Region, Region, bool> comparer)
        {
            if (comparer != null) { slow++; list.RemoveDuplicates(comparer); return; }
            int n = list.Count;
            if (n <= 1) return;
            var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);
            int w = 0;
            if (n <= 32)
            {
                small++;
                for (int r = 0; r < n; r++)
                {
                    var x = span[r];
                    bool dup = false;
                    for (int k = 0; k < w; k++) if (ReferenceEquals(span[k], x)) { dup = true; break; }
                    if (!dup) { if (w != r) span[w] = x; w++; }
                }
            }
            else
            {
                fast++;
                var set = seen ??= new HashSet<Region>(new RefEq());
                set.Clear();
                for (int r = 0; r < n; r++)
                {
                    var x = span[r];
                    if (set.Add(x)) { if (w != r) span[w] = x; w++; }
                }
                set.Clear();
            }
            if (w < n) { list.RemoveRange(w, n - w); shortened++; }
        }

        sealed class RefEq : IEqualityComparer<Region>
        {
            public bool Equals(Region a, Region b) => ReferenceEquals(a, b);
            public int GetHashCode(Region r) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(r);
        }
    }
}
