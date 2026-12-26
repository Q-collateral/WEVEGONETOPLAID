using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Until somebody looks for a path on a map for the first time, the game has nothing worked out for paths, and then it works out everything. Still
    // it writes down every tile that changes until then, in a list and a set as large as the map, and throws all of it away at that moment. While a map
    // is made that is every tile of it, several times. Here nothing is written down as long as nobody would read it.
    [HarmonyPatch]
    public static class PathNotesLater
    {
        public static long left; static bool Prepare() => PlaidMod.Settings.speedMaking;
        static IEnumerable<MethodBase> TargetMethods() => AccessTools.GetDeclaredMethods(typeof(PathFinderMapData)).Where(m => m.Name == nameof(PathFinderMapData.Notify_CellDelta));
        static bool Useless(PathFinderMapData d) { if (d.lastGatherTick >= 0 || Making.Off) return false; left++; return true; }
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, ILGenerator il)
        {
            var l = code.ToList(); var on = il.DefineLabel(); l[0].labels.Add(on);
            yield return new CodeInstruction(OpCodes.Ldarg_0); yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PathNotesLater), nameof(Useless))); yield return new CodeInstruction(OpCodes.Brfalse, on); yield return new CodeInstruction(OpCodes.Ret); foreach (var c in l) yield return c;
        }
    }

    // Hives in caves. The game looks at every tile of the map for things that belong to somebody, and for every hive three times at everything that
    // lies on every possible tile. Here the things themselves are asked where they lie, and which tiles are free is kept, tile by tile, as things
    // are put down. The lots drawn and the tiles they fall on are the game's.
    public static class HivesFast
    {
        public static long hives, places, asked, heard, again; public static double ms; internal static bool Listening; static bool fast, own; static Map map; static int w;
        static IntVec3[] at; static ulong[] free; static int nFree; static Dictionary<int, int> number; static readonly List<int> changed = new List<int>();
        public static void Zero() { hives = places = asked = heard = again = 0; ms = 0; PathNotesLater.left = 0; }
        public static string Report() => $"tiles not written down for paths {PathNotesLater.left:N0}; hives in caves {hives:N0} on {places:N0} possible tiles ({ms:0} ms), looked at again {again:N0}";
        // told by the map's own list of what lies where
        internal static void Heard(Map m, Thing t) { if (!ReferenceEquals(m, map)) return; heard++; foreach (var c in t.OccupiedRect()) changed.Add(c.z * w + c.x); }
        static bool Good(IntVec3 c) => c.Standable(map) && c.GetFirstItem(map) == null && c.GetFirstBuilding(map) == null && c.GetFirstPawn(map) == null;
        static void Set(int i, bool yes) { ref ulong q = ref free[i >> 6]; ulong b = 1UL << (i & 63); if (((q & b) != 0) == yes) return; q ^= b; nFree += yes ? 1 : -1; }

        static bool looked, others; static bool Others() { if (!looked) { looked = true; foreach (var n in new[] { "Generate", "TryFindHiveSpawnCell", "CanSpawnHiveAt" }) { var m = AccessTools.Method(typeof(GenStep_CaveHives), n); others |= m != null && Optimizations.OthersPatch(m, ModCompat.For.Hives); } } return others; }
        [HarmonyPatch(typeof(GenStep_CaveHives), nameof(GenStep_CaveHives.Generate))]
        static class Patch_All
        {
            static bool Prepare() => PlaidMod.Settings.speedMaking;
            static bool Prefix(GenStep_CaveHives __instance, Map __0)
            {
                var m = __0; if (Making.Off || m.Size.y != 1 || Others()) return true; if (!Find.Storyteller.difficulty.allowCaveHives || Faction.OfInsects == null) return false; var sw = Stopwatch.StartNew();
                var caves = MapGenerator.Caves; var elevation = MapGenerator.Elevation; int W = m.Size.x, H = m.Size.z, inCaves = 0; for (int z = 0; z < H; z++) for (int x = 0; x < W; x++) if (caves[new IntVec3(x, 0, z)] > 0f) inCaves++;
                int n = GenMath.RoundRandom(inCaves / ModCompat.CavesPerHive); __instance.rockCells.Clear(); __instance.possibleSpawnCells.Clear(); __instance.spawnedHives.Clear(); if (n == 0) return false;
                try
                {
                    var rock = __instance.rockCells; for (int z = 0; z < H; z++) for (int x = 0; x < W; x++) { var c = new IntVec3(x, 0, z); if (elevation[c] > 0.7f) rock.Add(c); } ModCompat.LandDry(m, rock); TileTable.Erode(rock, 10, m, null);
                    // near what belongs to somebody
                    var near = new List<IntVec3>(); var seen = new ulong[(W * H >> 6) + 1]; foreach (var t in m.listerThings.AllThings) { if (t.Faction == null || !t.Spawned) continue; foreach (var c in t.OccupiedRect()) { if (!c.InBounds(m)) continue; int i = c.z * W + c.x; if ((seen[i >> 6] >> (i & 63) & 1) == 0) { seen[i >> 6] |= 1UL << (i & 63); near.Add(c); } } }
                    TileTable.Dilate(near, 50, m, null); foreach (var c in near) { int i = c.z * W + c.x; seen[i >> 6] |= 1UL << (i & 63); }
                    var l = new List<IntVec3>(); foreach (var c in rock) { int i = c.z * W + c.x; if (caves[c] > 0f && (seen[i >> 6] >> (i & 63) & 1) == 0) l.Add(c); }
                    map = m; w = W; at = l.ToArray(); places += at.Length; free = new ulong[(at.Length >> 6) + 1]; nFree = 0; number = new Dictionary<int, int>(at.Length); changed.Clear(); for (int i = 0; i < at.Length; i++) { number[at[i].z * W + at[i].x] = i; if (Good(at[i])) Set(i, true); }
                    fast = true; Listening = true; for (int i = 0; i < n; i++) { long h0 = heard; int before = __instance.spawnedHives.Count; __instance.TrySpawnHive(m); if (__instance.spawnedHives.Count > before) { hives++; if (heard == h0) All(); } }
                }
                finally { fast = Listening = false; map = null; at = null; free = null; number = null; changed.Clear(); __instance.rockCells.Clear(); __instance.spawnedHives.Clear(); TileTable.Drop(); TileTable.Done(); ms += sw.Elapsed.TotalMilliseconds; }
                return false;
            }
            // (nothing was heard about a hive: somebody else keeps the list of what lies where, so every place is looked at again)
            static void All() { again++; for (int i = 0; i < at.Length; i++) Set(i, Good(at[i])); }
        }
        [HarmonyPatch(typeof(GenStep_CaveHives), nameof(GenStep_CaveHives.TryFindHiveSpawnCell))]
        static class Patch_Find
        {
            static bool Prepare() => PlaidMod.Settings.speedMaking;
            static bool Prefix(GenStep_CaveHives __instance, ref IntVec3 __1, ref bool __result)
            {
                if (!fast) return true; if (changed.Count > 0) { foreach (int c in changed) if (number.TryGetValue(c, out int i)) Set(i, Good(at[i])); changed.Clear(); }
                float best = -1f; var found = IntVec3.Invalid; for (int t = 0; t < 3; t++)
                {
                    if (nFree == 0) break; asked++; var c = at[Nth(Rand.Range(0, nFree))]; float d = -1f; foreach (var h in __instance.spawnedHives) { float x = c.DistanceToSquared(h.Position); if (d < 0f || x < d) d = x; }
                    if (!found.IsValid || d > best) { found = c; best = d; }
                }
                __1 = found; __result = found.IsValid; return false;
            }
            static int Nth(int k) { for (int q = 0; ; q++) { int n = System.Numerics.BitOperations.PopCount(free[q]); if (k >= n) { k -= n; continue; } ulong x = free[q]; for (; k > 0; k--) x &= x - 1; return (q << 6) + System.Numerics.BitOperations.TrailingZeroCount(x); } }
        }
    }
}
