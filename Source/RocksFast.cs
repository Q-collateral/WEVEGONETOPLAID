using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // Rocks and ore of a new map. The game goes over the tiles one by one: which kind of rock, put it down (some 25 lists and grids are told of each), which roof; then it takes away the small roofs; then it looks for places for ore. For each try at a place
    // it measures the distance to every ore patch so far (54,000 of them on 7000 x 7000), and each tile of ore takes a rock away again and puts the ore down.
    // Here it is first worked out on paper which tile gets which rock or ore: rock and roof on all cores, the ore with the game's own dice and shapes. Then all of them are put down together, as the plants are (PlantsDown.cs).
    // The same rocks, roofs and ore on the same tiles; only the numbers of the things differ, because no rock is made that ore takes away again.
    public static unsafe class RocksFast
    {
        static PlaidSettings S => PlaidMod.Settings; static bool Wanted => S != null && S.speedPlantsAhead && !Off && !Making.Off; public static bool Off;
        static bool active; static Map map; static int w, h; static byte[] kind; static readonly List<ThingDef> defs = new List<ThingDef>(); static readonly Dictionary<ThingDef, byte> numbers = new Dictionary<ThingDef, byte>(); static readonly List<bool> natural = new List<bool>(); 
        public static long steps, rocks, single, ores, roofsAway, nearAsked, nearMarked, checkedNear, wrongNear; public static double paperMs, roofMs, oreMs, downMs; static string why = "";
        internal static int Kinds_ => defs.Count; static byte No(ThingDef d) { if (numbers.TryGetValue(d, out byte k)) return k; if (defs.Count >= 255) throw new Exception("more than 255 kinds of rock"); defs.Add(d); natural.Add(d.building != null && d.building.isNaturalRock); return numbers[d] = (byte)defs.Count; }

        // Another mod may draw lots whenever a building goes, also for the rock that ore takes the place of. No rock goes here, but the lots after it have to be the same: they are left out (a known mod), or this isn't done (an unknown one)
        static readonly List<(Type t, uint n)> lotsBy = new List<(Type, uint)>(); static readonly HashSet<Thing> gone = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
        static uint lotsGone; static bool Lots()
        {
            lotsGone = 0; lotsBy.Clear(); foreach (var (t, n) in new[] { (typeof(Mineable), "Destroy"), (typeof(Building), "Destroy"), (typeof(ThingWithComps), "Destroy"), (typeof(Thing), "Destroy"), (typeof(Building), "DeSpawn"), (typeof(ThingWithComps), "DeSpawn"), (typeof(Thing), "DeSpawn") }) { var i = AccessTools.DeclaredMethod(t, n) is MethodInfo m ? Harmony.GetPatchInfo(m) : null; if (i == null) continue; foreach (var p in i.Prefixes.Concat(i.Postfixes)) { if (Optimizations.IsMine(p.owner)) continue; int k = ModCompat.LotsWhenGone(p.PatchMethod); if (k < 0) { why = "another mod draws lots when a rock goes (" + p.owner + ")"; return true; } if (k == 0) continue; lotsGone += (uint)k; lotsBy.Add((t, (uint)k)); } } return false;
        }
        static bool looked, others; static bool Others()
        {
            if (looked) return others; looked = true; bool P(Type t, string n) { foreach (var m in AccessTools.GetDeclaredMethods(t)) if (m.Name == n && !m.IsAbstract && !m.IsGenericMethodDefinition && Optimizations.OthersPatch(m, ModCompat.For.Rocks)) { why = "another mod changes " + t.Name + "." + n; return true; } return false; }
            return others = Lots() || P(typeof(GenStep_RocksFromGrid), "Generate") || P(typeof(GenStep_RocksFromGrid), "RockDefAt") || P(typeof(GenStep_RocksFromGrid), "IsNaturalRoofAt") || P(typeof(GenStep_ScatterLumpsMineable), "Generate") || P(typeof(GenStep_ScatterLumpsMineable), "ScatterAt") || P(typeof(GenStep_ScatterLumpsMineable), "CanScatterAt")
                || P(typeof(Mineable), "SpawnSetup") || P(typeof(Building), "SpawnSetup") || P(typeof(ThingWithComps), "SpawnSetup") || P(typeof(Thing), "SpawnSetup") || P(typeof(Entity), "SpawnSetup") || P(typeof(GenSpawn), "Spawn") || P(typeof(ThingMaker), "MakeThing") || P(typeof(Thing), "PostMake") || P(typeof(ThingWithComps), "PostMake")
                || P(typeof(ListerThings), "Add") || P(typeof(ThingGrid), "Register") || P(typeof(ThingGrid), "RegisterInCell") || P(typeof(EdificeGrid), "Register") || P(typeof(CoverGrid), "Register") || P(typeof(LinkGrid), "Notify_LinkerCreatedOrDestroyed") || P(typeof(RoofGrid), "SetRoof") || P(typeof(ThingOwner), "NotifyAdded") || P(typeof(MapEvents), "Notify_BuildingSpawned") || P(typeof(MapEvents), "Notify_ThingSpawned") || P(typeof(PathGrid), "CalculatedCostAt");
        }

        [HarmonyPatch(typeof(GenStep_RocksFromGrid), nameof(GenStep_RocksFromGrid.Generate))]
        static class Patch_Step
        {
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(GenStep_RocksFromGrid __instance, Map __0, GenStepParams __1, bool __runOriginal)
            {
                if (!__runOriginal || !Wanted || Others() || !SkyFloors.RowsKnown() || __0.TileInfo.WaterCovered || Kinds() > 250 || RockNoises.rockNoises == null || RockNoises.rockNoises.Count == 0) return true;
                // (a map with levels makes one floor after the other: only the rows of that floor are looked at. What stands there already, a ruin, stays unless a rock comes onto it, as in the game)
                var g = __0.regionAndRoomUpdater; bool part; try { part = Begin(__0); } catch (Exception e) { End(); why = e.Message; return true; } g.Enabled = false; try { Paper(__0); LotsBefore(__0); bool own = ModCompat.OwnOre; if (own) PutAll(__0); oreMs -= Ms(); Ore(__instance, __0, __1, !own); oreMs += Ms(); if (!own) { ulong dice = Rand.StateCompressed; PutAll(__0); if (gone.Count > 0) Rand.StateCompressed = dice; } } finally { if (part) Array.Clear(spare, lo * w, (hi - lo) * w); End(); } g.Enabled = true; steps++; return false;
            }
        }
        static int kindsKnown = -1; static int Kinds() => kindsKnown >= 0 ? kindsKnown : kindsKnown = DefDatabase<ThingDef>.AllDefsListForReading.Count(d => d.building != null && (d.building.isNaturalRock || d.mineable));
        static double Ms() => Stopwatch.GetTimestamp() * 1e3 / Stopwatch.Frequency;
        static bool[] rockRows, roofRows; static int lo, hi; static byte[] spare; static void Rows(int unit, Action<int, int> body) { int from = lo; WorkScheduler.For(hi - lo, unit, (a, b) => body(from + a, from + b)); }
        // (yes: only some rows, on a sheet that is kept for the next floor)
        internal static bool Begin(Map m)
        {
            map = m; w = m.Size.x; h = m.Size.z; lo = 0; hi = h; rockRows = roofRows = null; defs.Clear(); numbers.Clear(); natural.Clear(); SkyFloors.RockRows(m, out rockRows, out roofRows); if (roofRows != null) { while (lo < hi && !roofRows[lo]) lo++; while (hi > lo && !roofRows[hi - 1]) hi--; }
            bool part = lo > 0 || hi < h; if (part) { if (spare == null || spare.Length != w * h) spare = new byte[w * h]; kind = spare; } else kind = new byte[w * h]; return part;
        }
        internal static void End() { active = false; map = null; kind = null; rockRows = roofRows = null; gone.Clear(); defs.Clear(); numbers.Clear(); natural.Clear(); }

        // rock for some rows of a map that is being made: number of the kind (1 = the first of the list) for each tile, 0 = none
        internal static void PutRows(Map m, int from, int rows, byte[] rock, List<ThingDef> kinds)
        {
            bool any = false; foreach (byte k in rock) if (k != 0) { any = true; break; } if (!any) return; map = m; w = m.Size.x; h = m.Size.z; lo = from; hi = from + rows; if (spare == null || spare.Length != w * h) spare = new byte[w * h]; kind = spare; defs.Clear(); numbers.Clear(); natural.Clear(); var no = new byte[kinds.Count + 1]; for (int k = 0; k < kinds.Count; k++) no[k + 1] = No(kinds[k]);
            try { for (int i = 0, g = from * w; i < rock.Length; i++, g++) kind[g] = no[rock[i]]; PutAll(m); } finally { Array.Clear(spare, from * w, rows * w); End(); }
        }
        internal static void Spare() => spare = null;
        internal static bool OthersThere(out string reason) { bool o = Others(); reason = why; return o; }

        // which rock and which roof for each tile
        static void Paper(Map m)
        {
            double t = Ms(); const float over = 0.7f; float thick = over * 1.14f, thin = over * 1.04f; var up = MapGenerator.Elevation.grid; var cave = MapGenerator.Caves.grid; var n = RockNoises.rockNoises; int c = n.Count; var ids = new byte[c]; for (int k = 0; k < c; k++) ids[k] = No(n[k].rockDef); var roofs = TileNumbers.Roofs(m); RoofDef heavy = RoofDefOf.RoofRockThick, light = RoofDefOf.RoofRockThin; var rockRow = rockRows; var roofRow = roofRows;
            Rows(4, (a, b) =>
            {
                var best = new float[w]; var one = new float[w]; var got = new byte[w]; for (int z = a; z < b; z++)
                {
                    if (roofRow != null && !roofRow[z]) continue; int at = z * w, x = 0; if (rockRow != null && !rockRow[z]) { for (; x < w; x++) { float e = up[at + x]; if (e > thick) roofs[at + x] = heavy; else if (e > thin) roofs[at + x] = light; } continue; } while (x < w)
                    {
                        if (!(up[at + x] > over)) { x++; continue; } int from = x; while (x < w && up[at + x] > over) x++; int len = x - from;
                        // (the game takes the highest noise, the first one of equals)
                        for (int k = 0; k < c; k++) fixed (float* o = one) { NoiseWide.Row(n[k].noise, from, z, len, o); if (k == 0) for (int q = 0; q < len; q++) { bool yes = o[q] > -999999f; best[q] = yes ? o[q] : -999999f; got[q] = yes ? ids[0] : (byte)0; } else for (int q = 0; q < len; q++) if (o[q] > best[q]) { best[q] = o[q]; got[q] = ids[k]; } }
                        for (int q = 0; q < len; q++) { int i = at + from + q; float e = up[i]; if (!(cave[i] > 0f)) kind[i] = got[q]; if (e > thick) roofs[i] = heavy; else if (e > thin) roofs[i] = light; }
                    }
                }
            });
            paperMs += Ms() - t; t = Ms(); ModCompat.LandRoofs(m); bool alone = Edge(roofs, lo - 1) && Edge(roofs, hi); roofsAway += SmallRoofs(roofs, w, h, 20, alone ? lo : 0, alone ? hi : h); m.roofGrid.drawerInt?.SetDirty(); roofMs += Ms() - t;
        }
        // roofs of rock that hang together over fewer than so many tiles are taken away: runs of tiles in each row, joined with the runs of the row below
        internal static long SmallRoofs(TileNumbers.View<RoofDef> roofs, int w, int h, int least, int from = 0, int to = int.MaxValue)
        {
            if (from > 0 || to < h) return SmallRoofsOf(roofs, from * w, w, Math.Min(to, h) - from, least); return SmallRoofsOf(roofs, 0, w, h, least);
        }
        // (nothing in this row that a roof of rock could go on into)
        static bool Edge(TileNumbers.View<RoofDef> roofs, int z) { if (z < 0 || z >= h) return true; for (int i = z * w, e = i + w; i < e; i++) if (roofs[i] != null && roofs[i].isNatural) return false; return true; }
        static long SmallRoofsOf(TileNumbers.View<RoofDef> roofs, int start, int w, int h, int least)
        {
            var starts = new List<int>[h]; WorkScheduler.For(h, 16, (a, b) => { for (int z = a; z < b; z++) { var l = new List<int>(); int at = start + z * w; for (int x = 0; x < w;) { var r = roofs[at + x]; if (r == null || !r.isNatural) { x++; continue; } int f = x; while (x < w && (r = roofs[at + x]) != null && r.isNatural) x++; l.Add(f); l.Add(x); } starts[z] = l; } });
            var first = new int[h + 1]; for (int z = 0; z < h; z++) first[z + 1] = first[z] + starts[z].Count / 2; int n = first[h]; if (n == 0) return 0; var top = new int[n]; var size = new int[n]; for (int i = 0; i < n; i++) top[i] = i; int Top(int i) { while (top[i] != i) i = top[i] = top[top[i]]; return i; }
            for (int z = 0; z < h; z++) { var l = starts[z]; for (int k = 0; k < l.Count; k += 2) size[first[z] + k / 2] = l[k + 1] - l[k]; if (z == 0) continue; var d = starts[z - 1]; int p = 0; for (int k = 0; k < l.Count; k += 2) { while (p < d.Count && d[p + 1] <= l[k]) p += 2; for (int q = p; q < d.Count && d[q] < l[k + 1]; q += 2) { int x = Top(first[z] + k / 2), y = Top(first[z - 1] + q / 2); if (x != y) { if (x < y) (x, y) = (y, x); top[x] = y; size[y] += size[x]; } } } }
            long away = 0; var all = roofs; for (int z = 0; z < h; z++) { var l = starts[z]; for (int k = 0; k < l.Count; k += 2) if (size[Top(first[z] + k / 2)] < least) { for (int x = l[k]; x < l[k + 1]; x++) all[start + z * w + x] = null; away += l[k + 1] - l[k]; } } return away;
        }

        // the game's own step for ore, on paper
        static void Ore(GenStep_RocksFromGrid s, Map m, GenStepParams p, bool paper)
        {
            var g = new GenStep_ScatterLumpsMineable(); if (!(ModsConfig.OdysseyActive && s.ignoreMaxIfGravship && m.wasSpawnedViaGravShipLanding)) g.maxValue = s.maxMineableValue; g.useNomadicMineables = true; float per = s.overrideBlotchesPer10kCells ?? GenStep_RocksFromGrid.GetResourceBlotchesPer10KCellsForMap(m); g.countPer10kCellsRange = ModCompat.LandOre(new FloatRange(per, per), m); active = paper; try { g.Generate(m, p); } finally { active = false; }
        }
        [HarmonyPatch(typeof(GenStep_ScatterLumpsMineable), "CanScatterAt")]
        static class Patch_Can { static bool Prefix(GenStep_ScatterLumpsMineable __instance, IntVec3 __0, Map __1, ref bool __result) { if (!active || !ReferenceEquals(__1, map)) return true; int k = kind[__0.z * w + __0.x]; __result = (k != 0 ? natural[k - 1] : __0.GetEdifice(map)?.def.building?.isNaturalRock ?? false) && !__instance.NearUsedSpot(__0, __instance.CalculateFinalMinSpacing(__1)); return false; } }
        [HarmonyPatch(typeof(GenStep_ScatterLumpsMineable), "ScatterAt")]
        static class Patch_At
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) { var put = AccessTools.Method(typeof(GenSpawn), nameof(GenSpawn.Spawn), new[] { typeof(ThingDef), typeof(IntVec3), typeof(Map), typeof(WipeMode) }); int n = 0; foreach (var c in code) { if (c.Calls(put)) { n++; c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(RocksFast), nameof(Put)); } yield return c; } if (n != 1) { Off = true; why = "the game's code for ore looks different"; } }
        }
        static void Lots(uint n) => Rand.StateCompressed = (Rand.StateCompressed & 0xffffffffUL) | ((ulong)(uint)((uint)(Rand.StateCompressed >> 32) + n) << 32);
        // what stood there before and has to go for the rock: it goes before the ore is looked for
        static void LotsBefore(Map m)
        {
            gone.Clear(); if (lotsGone == 0 || m.listerThings.AllThings.Count == 0) return; for (int i = lo * w, e = hi * w; i < e; i++) if (kind[i] != 0) Goes(defs[kind[i] - 1], i);
        }
        static void Goes(ThingDef d, int i)
        {
            var l = map.thingGrid.thingGrid[i]; for (int q = 0; q < l.Count; q++) { var t = l[q]; if (!GenSpawn.SpawningWipes(d, t.def) || !gone.Add(t)) continue; uint n = 0; foreach (var (who, k) in lotsBy) if (who.IsInstanceOfType(t)) n += k; if (n > 0) Lots(n); }
        }
        static Thing Put(ThingDef d, IntVec3 c, Map m, WipeMode mode) { if (!active || !ReferenceEquals(m, map)) return GenSpawn.Spawn(d, c, m, mode); if ((uint)c.x < (uint)w && (uint)c.z < (uint)h && (rockRows == null || rockRows[c.z])) { int i = c.z * w + c.x; if (lotsGone > 0) { if (kind[i] != 0) Lots(lotsGone); else Goes(d, i); } kind[i] = No(d); ores++; } return null; }

        // "is this place too close to one that is used already?" The game measures the distance to all of them. Here every place that is used marks the tiles that are too close to it: one bit to look at.
        sealed class Near { public List<IntVec3> spots; public int n; public float dist; public TileMap bits; public IntVec3 last; public int[] reach; public int r; } static Near near;
        [HarmonyPatch(typeof(GenStep_Scatterer), "NearUsedSpot")]
        static class Patch_Near
        {
            static bool Prefix(GenStep_Scatterer __instance, IntVec3 __0, float __1, ref bool __result)
            {
                var l = __instance.usedSpots; if (l.Count < 48 || !Wanted || __1 < 0f || __1 > 400f) return true; var m = MapGenerator.mapBeingGenerated; if (m == null || !__0.InBounds(m)) return true; var x = near; nearAsked++;
                if (x == null || !ReferenceEquals(x.spots, l) || x.dist != __1 || x.n > l.Count || x.n > 0 && l[x.n - 1] != x.last || x.bits.w != m.Size.x || x.bits.h != m.Size.z) { near = x = new Near { spots = l, dist = __1, bits = new TileMap(m.Size.x, m.Size.z), r = (int)__1 }; x.reach = new int[2 * x.r + 1]; float far = __1 * __1; for (int dz = -x.r; dz <= x.r; dz++) { int dx = x.r; while (dx >= 0 && !((float)(dx * dx + dz * dz) <= far)) dx--; x.reach[dz + x.r] = dx; } }
                for (; x.n < l.Count; x.n++) { var s = x.last = l[x.n]; nearMarked++; for (int dz = -x.r; dz <= x.r; dz++) { int z = s.z + dz, dx = x.reach[dz + x.r]; if (dx < 0 || (uint)z >= (uint)x.bits.h) continue; x.bits.Fill(s.x - dx, z, s.x + dx, z); } }
                __result = x.bits.Has(__0.x, __0.z); if ((nearAsked & 4095) == 0 || Making.Verify) { checkedNear++; bool game = false; for (int i = 0; i < l.Count; i++) if ((float)(l[i] - __0).LengthHorizontalSquared <= __1 * __1) { game = true; break; } if (game != __result) { wrongNear++; near = null; __result = game; } } return false;
            }
        }
        internal static void Forget() { near = null; }

        // The shape of an ore patch: twice as many tiles as wanted, and then again and again one of those with the fewest neighbours is taken away. The game keeps them in a table and counts all neighbours of all tiles anew each time, twice.
        // Here the counts are kept, in the same order and with the same dice.
        public static long lumps; [HarmonyPatch(typeof(GridShapeMaker), nameof(GridShapeMaker.IrregularLump))]
        static class Patch_Lump
        {
            [HarmonyPriority(Priority.Last)]      // (someone else may first say which tiles it may use)
            static bool Prefix(IntVec3 __0, Map __1, int __2, Predicate<IntVec3> __3, ref List<IntVec3> __result)
            {
                int want = __2; if (!Wanted || want < 1 || want > 400) return true; int most = want * 2; var pattern = GenRadial.RadialPattern; if (most > pattern.Length) return true; int r = 1; for (int i = 0; i < most; i++) r = Math.Max(r, Math.Max(Math.Abs(pattern[i].x), Math.Abs(pattern[i].z))); if (r > 40) return true;
                int side = 2 * r + 3; var at = stackalloc short[side * side]; for (int i = 0; i < side * side; i++) at[i] = -1; var cell = stackalloc int[most]; var near = stackalloc byte[most]; var there = stackalloc bool[most]; var low = stackalloc short[most]; int n = 0;
                for (int i = 0; i < most; i++) { var c = __0 + pattern[i]; if (!c.InBounds(__1) || __3 != null && !__3(c)) continue; int q = (pattern[i].z + r + 1) * side + pattern[i].x + r + 1; at[q] = (short)n; cell[n] = q; there[n] = true; n++; }
                for (int i = 0; i < n; i++) { int q = cell[i]; near[i] = (byte)((at[q + side] >= 0 ? 1 : 0) + (at[q + 1] >= 0 ? 1 : 0) + (at[q - side] >= 0 ? 1 : 0) + (at[q - 1] >= 0 ? 1 : 0)); }
                int left = n; while (left > want)
                {
                    int least = 99, k = 0; for (int i = 0; i < n; i++) { if (!there[i]) continue; int c = near[i]; if (c > least) continue; if (c < least) { least = c; k = 0; } low[k++] = (short)i; }
                    int g = low[Rand.Range(0, k)]; there[g] = false; left--; int q = cell[g]; at[q] = -1; int o; if ((o = at[q + side]) >= 0) near[o]--; if ((o = at[q + 1]) >= 0) near[o]--; if ((o = at[q - side]) >= 0) near[o]--; if ((o = at[q - 1]) >= 0) near[o]--;
                }
                var l = new List<IntVec3>(left); for (int i = 0; i < n; i++) if (there[i]) l.Add(new IntVec3(__0.x + cell[i] % side - r - 1, 0, __0.z + cell[i] / side - r - 1)); __result = l; lumps++; return false;
            }
        }

        static readonly AccessTools.FieldRef<MapEvents, Action<Building>> builtOf = AccessTools.FieldRefAccess<MapEvents, Action<Building>>("BuildingSpawned"); static readonly AccessTools.FieldRef<MapEvents, Action<Thing>> cameOf = AccessTools.FieldRefAccess<MapEvents, Action<Thing>>("ThingSpawned");
        // nothing about it needs a word of its own when it comes
        internal static bool Ordinary(ThingDef d) => d.thingClass == typeof(Mineable) && (d.drawerType == DrawerType.MapMeshOnly || d.drawerType == DrawerType.None) && d.category == ThingCategory.Building && d.size.x == 1 && d.size.z == 1 && d.tickerType == TickerType.Never && !d.hasTooltip && !d.receivesSignals && d.soundSpawned == null && d.entityCodexEntry == null && !d.MadeFromStuff && !d.randomizeRotationOnSpawn && d.useHitPoints && d.startingHpRange.min == 1f && d.startingHpRange.max == 1f && d.building != null && d.building.isNaturalRock
            && d.passability == Traversability.Impassable && d.drawerType == DrawerType.MapMeshOnly && !(typeof(IAttackTarget).IsAssignableFrom(d.thingClass)) && (d.comps == null || d.comps.Count == 0) && d.IsEdifice() && ListerThings.EverListable(d, ListerThingsUse.Global);
        internal static readonly Func<object, object> clone = (Func<object, object>)Delegate.CreateDelegate(typeof(Func<object, object>), typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic));

        // everything that is on paper onto the map. The first of each kind goes down the game's own way; the others are copies of it with a tile and a number of their own.
        internal static bool Loading; static Thing PutOne(ThingDef d, IntVec3 c, Map m) => Loading ? GenSpawn.Spawn(ThingMaker.MakeThing(d), c, m, Rot4.North, WipeMode.Vanish, true) : GenSpawn.Spawn(d, c, m);
        internal static void PutAll(Map m)
        {
            double t0 = Ms(); int n = w * h, nd = defs.Count; var ok = new bool[nd + 1]; var like = new Mineable[nd + 1]; var lists = m.thingGrid.thingGrid; var firstAt = new int[nd + 1]; Array.Fill(firstAt, -1); var per = new int[h + 1]; var ids = Find.UniqueIDsManager; var gate = new object(); bool plain = m.spawnedThings is ThingOwner<Thing>;
            Rows(16, (a, b) => { var f = new int[nd + 1]; Array.Fill(f, -1); for (int i = a * w; i < b * w; i++) { int k = kind[i]; if (k != 0 && f[k] < 0) f[k] = i; } lock (gate) for (int k = 1; k <= nd; k++) if (f[k] >= 0 && (firstAt[k] < 0 || f[k] < firstAt[k])) firstAt[k] = f[k]; });
            for (int k = 1; k <= nd; k++) { if (firstAt[k] < 0) continue; int i = firstAt[k]; var t = PutOne(defs[k - 1], new IntVec3(i % w, 0, i / w), m); kind[i] = 0; single++; if (plain && t is Mineable x && t.GetType() == typeof(Mineable) && Ordinary(defs[k - 1]) && !ModCompat.OneByOne(defs[k - 1]) && x.def == defs[k - 1] && x.comps == null && x.Spawned && x.questTags == null && ids.nextThingID < int.MaxValue - n) { ok[k] = true; like[k] = x; } }
            // (someone who isn't the game and wants to hear of each building is told once all of them are there)
            var hearBuilt = ModCompat.Listeners(builtOf(m.events)); var hearCame = ModCompat.Listeners(cameOf(m.events));
            var rest = new List<int>(); Rows( 16, (a, b) => { for (int z = a; z < b; z++) { int c = 0; for (int i = z * w; i < (z + 1) * w; i++) { int k = kind[i]; if (k == 0) continue; if (!ok[k] || lists[i].Count != 0) { lock (gate) rest.Add(i); continue; } c++; } per[z + 1] = c; } }); for (int z = 0; z < h; z++) per[z + 1] += per[z]; int all = per[h];
            if (all > 0)
            {
                // (rock with rock on all sides isn't a thing of its own: see Buried.cs. It takes a number all the same)
                int[] own = per; ulong[] deep = null; int allOwn = all; var stand = new BuriedRock[nd + 1]; Buried.Of bo = null; var may = new bool[nd + 1]; if (Buried.On) { for (int k = 1; k <= nd; k++) may[k] = ok[k] && Buried.Can(defs[k - 1]) && Buried.Saves(m, like[k]); deep = Buried.Deep(m, kind, w, h, k => may[k], per, out own, out allOwn); }
                var owner = (ThingOwner<Thing>)m.spawnedThings; var list = PlantsFast.InnerOf(owner); int from = list.Count, first = ids.nextThingID; ids.nextThingID += all; list.EnsureCapacity(from + allOwn); CollectionsMarshal.SetCount(list, from + allOwn);
                if (deep != null) { bo = Buried.For(m, true); for (int k = 1; k <= nd; k++) if (may[k]) stand[k] = Buried.Of_(bo, defs[k - 1], like[k]); bo.Numbers(kind, k => ok[k], lists, per, first); bo.count += all - allOwn; Buried.buried += all - allOwn; } var edifice = m.edificeGrid.innerArray; var cover = m.coverGrid?.innerArray; var link = m.linkGrid?.linkGrid; var count = new int[nd + 1];
                var flags = new LinkFlags[nd + 1]; var covers = new bool[nd + 1]; for (int k = 1; k <= nd; k++) { var d = defs[k - 1]; flags[k] = d.graphicData?.linkFlags ?? LinkFlags.None; covers[k] = d.Fillage != FillCategory.None; }
                Rows( 8, (a, b) =>
                {
                    var c = new int[nd + 1]; var to = CollectionsMarshal.AsSpan(list); for (int z = a; z < b; z++)
                    {
                        int q = per[z], u = own[z]; for (int x = 0, i = z * w; x < w; x++, i++)
                        {
                            int k = kind[i]; if (k == 0 || !ok[k] || lists[i].Count != 0) continue; Mineable t; if (deep != null && (deep[i >> 6] >> (i & 63) & 1) != 0) { t = stand[k]; lists[i] = stand[k].list; q++; }
                            else { t = (Mineable)clone(like[k]); t.thingIDNumber = first + q; t.positionInt = new IntVec3(x, 0, z); to[from + u] = t; q++; u++; c[k]++; var l = lists[i]; if (l.Capacity == 0) l.Capacity = 1; l.Add(t); } edifice[i] = t; if (covers[k] && cover != null) cover[i] = t; if (link != null && defs[k - 1].graphicData != null && defs[k - 1].CanAffectLinker) link[i] = flags[k];
                        }
                    }
                    lock (gate) for (int k = 1; k <= nd; k++) count[k] += c[k];
                });
                // the lists of the map, each filled by a core of its own
                var lt = m.listerThings; var jobs = new List<(List<Thing> l, int at, bool[] who)>(); var groups = new Dictionary<int, (bool[] who, int n)>(); for (int k = 1; k <= nd; k++)
                {
                    if (count[k] == 0) continue; var l = lt.listsByDef[defs[k - 1]]; var only = new bool[nd + 1]; only[k] = true; int was = l.Count; l.EnsureCapacity(was + count[k]); CollectionsMarshal.SetCount(l, was + count[k]); jobs.Add((l, was, only)); foreach (var g in ThingListGroupHelper.AllGroups) if (ThingListGroupHelper.Includes(g, defs[k - 1])) { if (!groups.TryGetValue((int)g, out var x)) x = (new bool[nd + 1], 0); x.who[k] = true; x.n += count[k]; groups[(int)g] = x; }
                }
                foreach (var kv in groups) { var l = lt.listsByGroup[kv.Key]; int was = l.Count; l.EnsureCapacity(was + kv.Value.n); CollectionsMarshal.SetCount(l, was + kv.Value.n); lt.stateHashByGroup[kv.Key] += kv.Value.n; jobs.Add((l, was, kv.Value.who)); }
                var kindOf = new byte[allOwn]; Rows( 16, (a, b) => { for (int z = a; z < b; z++) { int q = own[z]; for (int i = z * w; i < (z + 1) * w; i++) { int k = kind[i]; if (k != 0 && ok[k] && ReferenceEquals(edifice[i], q < allOwn ? list[from + q] : null)) kindOf[q++] = (byte)k; } } });
                WorkScheduler.For(jobs.Count, 1, (a, b) => { for (int j = a; j < b; j++) { var (l, k, who) = jobs[j]; var to = CollectionsMarshal.AsSpan(l); var s = CollectionsMarshal.AsSpan(list).Slice(from, allOwn); for (int q = 0; q < s.Length; q++) if (who[kindOf[q]]) to[k++] = s[q]; } });
                ThingTypeIndex.InvalidateAll(); UnspawnedPawnsMemo.Bump(); if (lt.thingListChangedCallbacks?.onThingAdded is { } told) for (int q = 0; q < allOwn; q++) told(list[from + q]);

                // light, walking, snow; and the few who only want to know that something came (the first of each kind has told them)
                var tiles = new int[all]; if (deep == null) WorkScheduler.For(all, 65536, (a, b) => { for (int q = a; q < b; q++) { var p = list[from + q].positionInt; tiles[q] = p.z * w + p.x; } }); else Rows(16, (a, b) => { for (int z = a; z < b; z++) { int q = per[z], e = per[z + 1]; for (int i = z * w; q < e; i++) { int k = kind[i]; if (k != 0 && ok[k] && ReferenceEquals(edifice[i]?.def, defs[k - 1]) && (edifice[i] is BuriedRock || edifice[i].thingIDNumber == first + q)) tiles[q++] = i; } } }); IntVec3 At(int q) => new IntVec3(tiles[q] % w, 0, tiles[q] / w); var blocks = new bool[nd + 1]; for (int k = 1; k <= nd; k++) blocks[k] = defs[k - 1].blockLight; if (m.glowGrid != null) for (int q = 0; q < all; q++) if (blocks[kind[tiles[q]]]) m.glowGrid.LightBlockerAdded(At(q));
                var snow = m.snowGrid; if (snow != null && snow.depthGrid.IsCreated && snow.totalDepth != 0) for (int q = 0; q < all; q++) if (snow.depthGrid[tiles[q]] != 0f) snow.SetDepth(At(q), 0f);
                var data = m.pathFinder?.MapData; if (data != null && (data.lastGatherTick >= 0 || Making.Off)) for (int q = 0; q < all; q++) data.Notify_CellDelta(CellRect.SingleCell(At(q)));
                foreach (var ctx in m.pathing.contexts.Values) { var p = ctx.pathGrid; if (p.dirty.IsCreated) { for (int q = 0; q < all; q++) p.dirty.Set(tiles[q], true); continue; } WorkScheduler.For(all, 4096, (a, b) => { for (int q = a; q < b; q++) p.pathGrid[tiles[q]] = p.CalculatedCostAt(new IntVec3(tiles[q] % w, 0, tiles[q] / w), true, IntVec3.Invalid, null); }); }
                WeatherTiles.CameAll(m, tiles, all); MapChanges.CameAll(m, tiles, all); if (HivesFast.Listening) for (int q = 0; q < all; q++) HivesFast.Heard(m, m.edificeGrid[At(q)]); if (MapSearch.On) for (int q = 0; q < allOwn; q++) MapSearch.Came(list[from + q]); m.reachability?.ClearCache(); rocks += all; ModCompat.Tell(hearBuilt, list, from, allOwn); ModCompat.Tell(hearCame, list, from, allOwn);
                if (deep != null && hearBuilt.Count + hearCame.Count > 0) for (int q = 0; q < all; q++) if (edifice[tiles[q]] is BuriedRock b) { b.positionInt = At(q); foreach (var a in hearBuilt) a(b); foreach (var a in hearCame) a(b); }
            }
            rest.Sort(); foreach (int i in rest) { PutOne(defs[kind[i] - 1], new IntVec3(i % w, 0, i / w), m); single++; } downMs += Ms() - t0;
        }
        public static string Report() => steps == 0 ? (why == "" ? "" : "rocks: the game's way (" + why + ")") : $"rocks: on paper {paperMs:0} ms, small roofs {roofMs:0} ms ({roofsAway:N0} tiles), ore {oreMs:0} ms ({ores:N0} tiles), put down {downMs:0} ms: {rocks:N0} at once, {single:N0} one by one{(why == "" ? "" : " (" + why + ")")}" + (nearAsked == 0 ? "" : $"; \"too close to another one?\" asked {nearAsked:N0} times, {nearMarked:N0} places marked, compared {checkedNear:N0}, wrong {wrongNear}");
        public static void Zero() { steps = rocks = single = ores = roofsAway = nearAsked = nearMarked = checkedNear = wrongNear = 0; paperMs = roofMs = oreMs = downMs = 0; }
    }
}
