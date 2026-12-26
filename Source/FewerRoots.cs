using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Square roots that needn't be taken again and again. None of them is replaced by an estimate: the numbers are the game's to the last bit, they are only worked out once.
    //   The sun: the brightness of the sky is asked for several times in a tick, for the same moment. What depends on the latitude and on the day alone is kept, and so is the answer for the moment.
    //   Fires melt the snow around them: tiles without snow are passed by, and how far a tile is comes from the game's own table of rings (GenRadial.RadialPatternRadii), which it doesn't use here.
    //   Wall corners: the same four diagonals every time. Heads: the root of the size of the body, one number for each stage of life. Wild plants: roots of small whole numbers.
    public static class FewerRoots
    {
        public static long sunAsked, sunKept, rings, bareTiles, snowTiles; public static bool Check; public static long compared, wrong; public static string first = "";
        public static void Zero() { sunAsked = sunKept = rings = bareTiles = snowTiles = compared = wrong = 0; first = ""; }
        static bool On => MapWork.Has(MapWork.Roots);

        // ================================================================ the sun
        sealed class Place { public float lat; public int day = int.MinValue; public Vector3 up, upOne, start; public float peek, low; public bool lowOn; }
        struct Moment { public float lat, part, glow; public int day; public bool there; }
        static readonly Place[] places = new Place[16]; static readonly Moment[] moments = new Moment[64]; static bool looked, others; static int lookedAt;
        static bool Others()
        {
            int now = GenTicks.TicksGame / 2500; if (looked && now == lookedAt) return others; looked = true; lookedAt = now; others = false;
            foreach (var n in new[] { "CelestialSunGlowPercent", "SunPosition", "SunPositionUnmodified", "SurfaceNormal" }) foreach (var m in AccessTools.GetDeclaredMethods(typeof(GenCelestial))) if (m.Name == n && Optimizations.OthersPatch(m)) others = true; return others;
        }
        static readonly AccessTools.FieldRef<SimpleCurve> peekCurve = AccessTools.StaticFieldRefAccess<SimpleCurve>(AccessTools.Field(typeof(GenCelestial), "SunPeekAroundDegreesFactorCurve")), offsetCurve = AccessTools.StaticFieldRefAccess<SimpleCurve>(AccessTools.Field(typeof(GenCelestial), "SunOffsetFractionFromLatitudeCurve"));
        static Place PlaceOf(float lat, int day)
        {
            int i = (BitConverter.SingleToInt32Bits(lat) * -1640531535) >>> 28; var p = places[i];
            if (p == null || !p.lat.Equals(lat))
            {
                p = new Place { lat = lat }; p.up = Quaternion.AngleAxis(lat, new Vector3(0f, 0f, 1f)) * new Vector3(1f, 0f, 0f); p.upOne = p.up.normalized;
                p.peek = 0.33161256f * peekCurve().Evaluate(lat); float t = Mathf.InverseLerp(60f, 0f, Mathf.Abs(lat)); p.lowOn = t > 0f; p.low = Mathf.PI * 2f * (17f * t / 360f); places[i] = p;
            }
            if (p.day != day) { var v = new Vector3(1f, 0f, 0f) * 100f; float num = 0f - Mathf.Cos((float)day / 60f * Mathf.PI * 2f); v.y += num * 100f * offsetCurve().Evaluate(lat); p.start = v; p.day = day; }
            return p;
        }
        // the game's own steps, without the ones whose answer is known
        internal static float Glow(float lat, int day, float part)
        {
            var p = PlaceOf(lat, day); var v = Quaternion.AngleAxis((part - 0.5f) * 360f, Vector3.up) * p.start; v = v.normalized; v = Vector3.RotateTowards(v, p.up, p.peek, 9999999f); if (p.lowOn) v = Vector3.RotateTowards(v, p.up, p.low, 9999999f);
            return Mathf.Clamp01(Mathf.InverseLerp(0f, 0.7f, Vector3.Dot(p.upOne, v.normalized)));
        }
        [HarmonyPatch(typeof(GenCelestial), "CelestialSunGlowPercent")]
        static class Patch_Sun
        {
            static bool Prepare() => PlaidMod.Settings.speedMapSearch;
            static bool Prefix(float __0, int __1, float __2, ref float __result)
            {
                if (!On || Environment.CurrentManagedThreadId != SpeedCaches.mainThread || Others()) return true; sunAsked++; ref var m = ref moments[((BitConverter.SingleToInt32Bits(__2) ^ BitConverter.SingleToInt32Bits(__0) * 31) * -1640531535) >>> 26];
                if (m.there && m.lat.Equals(__0) && m.day == __1 && m.part.Equals(__2)) { sunKept++; __result = m.glow; return false; }
                float g = Glow(__0, __1, __2); m = new Moment { lat = __0, day = __1, part = __2, glow = g, there = true }; __result = g; return Check;
            }
            static void Postfix(float __0, int __1, float __2, float __result)
            {
                if (!Check || !On || Environment.CurrentManagedThreadId != SpeedCaches.mainThread || Others()) return; float g = Glow(__0, __1, __2); compared++; if (g.Equals(__result)) return; wrong++; if (first == "") first = $"the sun at {__0}, day {__1}, {__2}: {g:R}, really {__result:R}";
            }
        }

        // ================================================================ snow around a fire
        [HarmonyPatch(typeof(WeatherBuildupUtility), nameof(WeatherBuildupUtility.AddSnowRadial))]
        static class Patch_Snow
        {
            static bool Prepare() => PlaidMod.Settings.speedMapSearch;
            static bool Prefix(IntVec3 __0, Map __1, float __2, float __3)
            {
                if (!On || __1?.snowGrid == null) return true; var snow = __1.snowGrid; if (!snow.depthGrid.IsCreated) return true; Ring(__0, __1, snow, __2, __3); return false;
            }
        }
        internal static void Ring(IntVec3 center, Map map, SnowGrid snow, float radius, float depth)
        {
            int n = GenRadial.NumCellsInRadius(radius), w = map.Size.x, h = map.Size.z; var ring = GenRadial.RadialPattern; var far = GenRadial.RadialPatternRadii; bool less = depth < 0f; rings++;
            for (int i = 0; i < n; i++)
            {
                int x = center.x + ring[i].x, z = center.z + ring[i].z; if ((uint)x >= (uint)w || (uint)z >= (uint)h) continue; if (less && snow.depthGrid[z * w + x] <= 0f) { bareTiles++; continue; }
                snowTiles++; snow.AddDepth(new IntVec3(x, center.y + ring[i].y, z), (1f - far[i] / radius) * depth);
            }
        }

        // ================================================================ single roots
        static readonly float[] whole = Enumerable.Range(0, 1024).Select(i => Mathf.Sqrt(i)).ToArray(); static readonly Vector3[] corners = GenAdj.DiagonalDirectionsAround.Select(c => c.ToVector3().normalized).ToArray();
        public static float Whole(float v) { int i = (int)v; return (uint)i < 1024u && i == v ? whole[i] : Kept(v); }
        public static float Body(float v) => v == 1f ? 1f : Kept(v);
        // the same few numbers again and again (sizes of bodies; how many plants of a kind the whole map wants). Number and root lie in one piece of 64 bits, because people are also prepared for drawing by several threads at once
        static readonly long[] kept = new long[64];
        static float Kept(float v)
        {
            int k = BitConverter.SingleToInt32Bits(v); ref long at = ref kept[(k * -1640531535) >>> 26]; long had = System.Threading.Volatile.Read(ref at); if ((int)(had >> 32) == k && k != 0) return BitConverter.Int32BitsToSingle((int)had);
            float r = Mathf.Sqrt(v); System.Threading.Volatile.Write(ref at, (long)k << 32 | (uint)BitConverter.SingleToInt32Bits(r)); return r;
        }
        public static Vector3 Corner(IntVec3[] around, int i) => ReferenceEquals(around, GenAdj.DiagonalDirectionsAround) ? corners[i] : around[i].ToVector3().normalized;

        static readonly System.Reflection.MethodInfo root = AccessTools.Method(typeof(Mathf), nameof(Mathf.Sqrt), new[] { typeof(float) });
        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code, string to, string what, int times = 1)
        {
            var l = code.ToList(); var at = l.Where(c => c.Calls(root)).ToList(); if (at.Count != times) { Log.Warning("[Gone to Plaid] " + what + " looks different in this game version; it is left as it is."); return l; } foreach (var c in at) c.operand = AccessTools.Method(typeof(FewerRoots), to); done++; return l;
        }
        public static int done;
        [HarmonyPatch(typeof(WildPlantSpawner), "PlantChoiceWeight")]
        static class Patch_Plant { static bool Prepare() => PlaidMod.Settings.speedMapSearch; static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Swap(code, nameof(Whole), "The choice of wild plants", 2); }
        [HarmonyPatch(typeof(PawnRenderer), nameof(PawnRenderer.BaseHeadOffsetAt))]
        static class Patch_Head { static bool Prepare() => PlaidMod.Settings.speedMapSearch; static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Swap(code, nameof(Body), "The place of a head"); }
        [HarmonyPatch(typeof(Graphic_LinkedCornerFiller), nameof(Graphic_LinkedCornerFiller.Print))]
        static class Patch_Corner
        {
            static bool Prepare() => PlaidMod.Settings.speedMapSearch;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                // "DiagonalDirectionsAround[i].ToVector3().normalized": address of the entry, made a vector, put aside, its address, normalized
                var l = code.ToList(); int k = l.FindIndex(c => c.Calls(AccessTools.PropertyGetter(typeof(Vector3), nameof(Vector3.normalized))));
                if (k < 4 || l[k - 4].opcode != OpCodes.Ldelema || !(l[k - 3].operand is System.Reflection.MethodInfo v && v.Name == "ToVector3") || !l[k - 2].IsStloc() || l.Skip(k - 3).Take(4).Any(c => c.labels.Count > 0)) { Log.Warning("[Gone to Plaid] The corners of walls look different in this game version; they are left as they are."); return l; }
                l[k - 4].opcode = OpCodes.Call; l[k - 4].operand = AccessTools.Method(typeof(FewerRoots), nameof(Corner)); l.RemoveRange(k - 3, 4); done++; return l;
            }
        }
        public static string Report() => sunAsked + rings == 0 ? "" : $"fewer roots: the sun asked {sunAsked:N0} times, known {sunKept:N0}; snow around fires {rings:N0} times, tiles without snow passed by {bareTiles:N0}, with snow {snowTiles:N0}{(compared > 0 ? $"; compared {compared:N0}, wrong {wrong}{(first == "" ? "" : " (" + first + ")")}" : "")}";
    }
}
