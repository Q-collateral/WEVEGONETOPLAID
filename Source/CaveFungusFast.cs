// Biomes! Caverns: mushrooms in the caves of a new map.
//
// When a map is made it tries, for every fiftieth tile, to begin a patch of mushrooms: up to 1,000 tiles picked at random, each asked whether that kind could grow there. On a map in the mountains nearly all of them are rock.
// On a 1300 x 1300 map with 16 floors these were half a billion tiles and 132 seconds.
//
// Here a tile that was found unfit once for a kind is remembered with one bit, for as long as the map is being finished: nothing that makes it unfit goes away meanwhile. Rock is known from the start. The tiles are picked with the game's own dice, in the same
// order; so the same mushrooms stand on the same tiles.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    public static class CaveFungusFast
    {
        const string From = "Caveworld_Flora_Unleashed."; static bool looked, inside; public static string why = ""; public static bool Off; public static long tries, looks, asked, given; public static double ms;
        static Func<object, Map, IntVec3, bool, bool> fits; static Func<object, int, Map, IntVec3, bool> free; static Action<object> begin; static Func<object, bool> notThere; static AccessTools.FieldRef<object, IntRange> sizes; static AccessTools.FieldRef<object, float> factor;
        static readonly (string, string, ulong)[] code = { ("MapComponent_CaveFungus", "MapGenerated", 0xbc52ebb23b533ce1), ("MapComponent_CaveFungus", "TrySpawnNewMyceliumAtRandomPosition", 0x0be09cc250f9668f), ("GenCaveFungusReproduction", "TryGetRandomMyceliumSpawnCell", 0x278fba1c7541c97a), ("GenCaveFungusReproduction", "IsValidPositionToGrowPlant", 0xc3e3879a1de79776), ("GenCaveFungusReproduction", "IsMyceliumAreaClear", 0x712dbaa88617858c), ("Mycelium", "GetExclusivityRadius", 0x23c9da4b1c49bf5f) };
        static bool Wanted => !Off && PlaidMod.Settings.speedMaking && !Making.Off;

        internal static void PutIn(Harmony h)
        {
            if (looked || !PlaidMod.Settings.speedMaking) return; var t = AccessTools.TypeByName(From + "MapComponent_CaveFungus"); if (t == null) return; looked = true;
            try
            {
                MethodInfo M(string ty, string n) => AccessTools.DeclaredMethod(AccessTools.TypeByName(From + ty) ?? throw new Exception(ty + " isn't there"), n) ?? throw new Exception(ty + "." + n + " isn't there");
                foreach (var (ty, n, want) in code) { var p = IslandsFast.Print(M(ty, n)); if (want != 0 && p != want) throw new Exception($"this version isn't known: {ty}.{n} {p:x16}"); }
                foreach (var (ty, n, _) in code.Skip(1)) if (Optimizations.OthersPatch(M(ty, n))) throw new Exception("another mod changes " + n);
                fits = SkyFloors.To<Func<object, Map, IntVec3, bool, bool>>(M("GenCaveFungusReproduction", "IsValidPositionToGrowPlant")); free = SkyFloors.To<Func<object, int, Map, IntVec3, bool>>(M("GenCaveFungusReproduction", "IsMyceliumAreaClear")); begin = SkyFloors.To<Action<object>>(M("MapComponent_CaveFungus", "TrySpawnNewMyceliumAtRandomPosition"));
                notThere = SkyFloors.To<Func<object, bool>>(AccessTools.DeclaredPropertyGetter(t, "IsNotCavern")); var d = AccessTools.TypeByName(From + "ThingDef_FruitingBody"); sizes = AccessTools.FieldRefAccess<object, IntRange>(AccessTools.DeclaredField(d, "MyceliumSizeRange")); factor = AccessTools.FieldRefAccess<object, float>(AccessTools.DeclaredField(d, "MyceliumExclusivityRadiusFactor"));
                h.Patch(M("GenCaveFungusReproduction", "TryGetRandomMyceliumSpawnCell"), prefix: new HarmonyMethod(typeof(CaveFungusFast), nameof(Pick))); h.Patch(M("MapComponent_CaveFungus", "MapGenerated"), prefix: new HarmonyMethod(typeof(CaveFungusFast), nameof(All)) { priority = Priority.Last }); inside = true;
            }
            catch (Exception e) { why = (e.InnerException ?? e).Message; }
        }

        // one bit for each tile, for each kind: can't grow here
        sealed class Kind { public ulong[] no; public int left, least; public bool grows; }
        static Map now; static readonly Dictionary<ThingDef, Kind> kinds = new Dictionary<ThingDef, Kind>(); static ulong[] rock; static CellRect rect; static int w, open;

        static bool All(MapComponent __instance, bool __runOriginal)
        {
            var m = __instance.map; if (!__runOriginal || !Wanted || m == null) return true; if (!notThere(__instance)) return false;
            try { Ready(m); } catch (Exception e) { now = null; why = (e.InnerException ?? e).Message; }
            if (now == null) return true; long t0 = Stopwatch.GetTimestamp();
            try { float n = (float)m.cellIndices.NumGridCells * 0.02f; for (int i = 0; n > (float)i; i++) begin(__instance); } finally { now = null; kinds.Clear(); rock = null; ms += (Stopwatch.GetTimestamp() - t0) * 1e3 / Stopwatch.Frequency; }
            MapTimes.Line("    since the game was started: " + Report().TrimStart(';', ' ')); return false;
        }
        static void Ready(Map m)
        {
            w = m.Size.x; int h = m.Size.z; rect = new CellRect(0, 0, w, h); Ground(m, ref rect);
            // are the tiles really picked like this? (another mod may have its own way)
            var keep = Rand.StateCompressed; bool same = true; for (int i = 0; i < 16 && same; i++) { uint at = Rand.iterations; var c = CellFinder.RandomCell(m); uint after = Rand.iterations; same = after == at + 2 && c == new IntVec3(Of(Rand.seed, at, rect.minX, rect.Width), 0, Of(Rand.seed, at + 1, rect.minZ, rect.Height)); } Rand.StateCompressed = keep;
            if (!same) { why = "tiles are picked in another way here"; return; }
            var ed = m.edificeGrid.innerArray; var r = rock = new ulong[(ed.Length + 63) >> 6]; WorkScheduler.For(r.Length, 4096, (a, b) => { for (int k = a; k < b; k++) { ulong v = 0; for (int i = k << 6, e = Math.Min(i + 64, ed.Length); i < e; i++) if (ed[i] != null) v |= 1UL << (i & 63); r[k] = v; } });
            open = 0; for (int z = rect.minZ; z <= rect.maxZ; z++) for (int x = rect.minX, i = z * w + x; x <= rect.maxX; x++, i++) if ((r[i >> 6] >> (i & 63) & 1) == 0) open++; now = m;
        }
        // As above, So below II: tiles picked at random are on the ground floor
        static void Ground(Map m, ref CellRect r)
        {
            foreach (var c in m.components) if (c.GetType().FullName == "AsAboveSoBelow.ABBandMap") { var t = c.GetType(); if (AccessTools.PropertyGetter(t, "Banded")?.Invoke(c, null) is true && AccessTools.Field(t, "surfaceBand")?.GetValue(c) is int b && AccessTools.DeclaredMethod(t, "RectOfBand", new[] { typeof(int) })?.Invoke(c, new object[] { b }) is CellRect g) r = g; return; }
        }
        static uint Hash(uint seed, uint at) { uint k = at * 3432918353u; k = (k << 15 | k >> 17) * 461845907u; uint h = seed ^ k; h = (h << 13 | h >> 19) * 5u + 3864292196u; h ^= 2834544218u; h ^= h >> 16; h *= 2246822507u; h ^= h >> 13; h *= 3266489909u; return h ^ h >> 16; }
        static int Of(uint seed, uint at, int from, int n) => from + Mathf.Abs((int)Hash(seed, at) % n);

        static bool Pick(ThingDef __0, int __1, bool __2, Map __3, ref IntVec3 __4)
        {
            if (now == null || __3 != now || !__2) return true; tries++; if (!kinds.TryGetValue(__0, out var k)) kinds[__0] = k = new Kind { no = (ulong[])rock.Clone(), left = open, least = Math.Max(0, sizes(__0).min), grows = factor(__0) >= 0f };
            __4 = IntVec3.Invalid; int size = __1; var no = k.no; uint seed = Rand.seed, at = Rand.iterations; int x0 = rect.minX, z0 = rect.minZ, wide = rect.Width, high = rect.Height; looks += 1000;
            if (k.left == 0) at += 2000; else for (int n = 0; n < 1000; n++, at += 2)
            {
                int x = Of(seed, at, x0, wide), z = Of(seed, at + 1, z0, high), i = z * w + x; if ((no[i >> 6] >> (i & 63) & 1) != 0) continue; var c = new IntVec3(x, 0, z); Rand.iterations = at + 2;
                if (May(k, __0, size, c, i)) { given++; __4 = c; return false; }
                if (Rand.iterations != at + 2) at = Rand.iterations - 2;
            }
            // (nothing found: whoever adds tries of his own to the game's 1,000 still can)
            Rand.iterations = at; if (!CellFinderLoose.TryGetRandomCellWith(c => { int i = c.z * w + c.x; return (no[i >> 6] >> (i & 63) & 1) == 0 && May(k, __0, size, c, i); }, now, 0, out __4)) __4 = IntVec3.Invalid; else given++; return false;
        }
        static bool May(Kind k, ThingDef d, int size, IntVec3 c, int i)
        {
            asked++; if (!fits(d, now, c, true)) { No(k, i, c); return false; } if (free(d, size, now, c)) return true;
            // too close to another patch even for the smallest one: that stays so
            if (k.grows && (size <= k.least || !free(d, k.least, now, c))) No(k, i, c); return false;
        }
        static void No(Kind k, int i, IntVec3 c) { k.no[i >> 6] |= 1UL << (i & 63); if (rect.Contains(c)) k.left--; }
        public static string Report() => !inside ? why == "" ? "" : "; cave mushrooms: left as they are, " + why : tries == 0 ? "" : $"; cave mushrooms: {tries:N0} tries, {looks:N0} tiles picked, {asked:N0} looked at, {given:N0} found ({ms:N0} ms)";
        public static void Zero() { tries = looks = asked = given = 0; ms = 0; }
    }
}
