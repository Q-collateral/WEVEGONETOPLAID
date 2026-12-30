using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Wild plants in waves. The game goes through the tiles in one long row, and what grows on a tile depends on every tile before it: only one core can do
    // that. Here the map is made of squares of 8 x 8 tiles, and in each of 64 waves every square has one tile's turn. Within a wave no tile knows of the
    // others, so all cores decide at the same time; the next wave sees everything the waves before it planted. The rules are the game's: how many plants a
    // place can have, which kinds grow on which ground, in what order they come, how clumps form. The lots come from the seed of the map and the tile, so
    // the same seed gives the same plants whatever the number of cores and whoever is first.
    public static unsafe partial class PlantsFast
    {
        public static bool NoWaves; public static long waves, wavePlants, waveLots; public static double waveMs, wavePrepMs, wavePutMs; public static string noWaves = "";
        const int Waves = 64; static bool placing;

        // what is the same for a kind during one wave, and what never changes
        sealed class Sort
        {
            public BiomeDef biome; public bool cave; public Kinds k; public Lower[] lower; public Rings ring; public float density;
            public int[] no; public Clump[] clump; public float[] common, pct, near0, near1, weight, outside, local, now; public bool[] grouped, shore; public float[][] byRing; public int[] ringA, ringB; public ulong[][] can; public int kindBase;
        }
        sealed class Hand { public readonly float[] far = new float[72], wants = new float[72], w = new float[256]; public readonly Walk[] walks = { new Walk(), new Walk(), new Walk(), new Walk(), new Walk(), new Walk(), new Walk(), new Walk() }; public int used, at = -1; public float num, area; public readonly byte[] q = new byte[64]; }
        [ThreadStatic] static Hand hand;

        static uint Lot(uint seed, int tile, uint which) { uint x = seed ^ (uint)tile * 0x9E3779B9u ^ which * 0x85EBCA6Bu; x ^= x >> 16; x *= 0x7feb352d; x ^= x >> 15; x *= 0x846ca68b; x ^= x >> 16; return x; }
        static float Lot01(uint seed, int tile, uint which) => (Lot(seed, tile, which) >> 8) * (1f / 16777216f);

        // false: this map isn't one for waves, the way before is used
        static bool InWaves(Map m, float factor, float whole)
        {
            noWaves = ""; if (NoWaves) { noWaves = "switched off"; return false; } if (open == null || ground == null) { noWaves = "the ground isn't known"; return false; } if (factor <= 0f) return true;
            // (where hardly anything grows the game counts the plants of the whole map; that is quick anyway)
            if (whole * ((float)GenRadial.NumCellsInRadius(20f) / (float)floor.Area) <= 4f) { noWaves = "hardly anything grows here"; return false; }
            var sw = Stopwatch.StartNew(); uint seed = (uint)Rand.Int; int n = w * h; bool mixed = one == null; var s = spawner; int bx = w + 7 >> 3, bz = h + 7 >> 3; _ = s.PlantsCommonalitiesSum; _ = s.CavePlantsCommonalitiesSum; _ = s.HaveAnyPlantsWhichIgnoreFertility; var line = s.OverrideDensityForFertilityCurve; var curve = new float[soilCount + 1]; for (int g = 0; g <= soilCount; g++) curve[g] = line.Evaluate(soilFert[g]); var roofs = m.roofGrid.roofGrid; var lists = grid.thingGrid;

            // which kinds of place there are: biome, cave or not, and for each the sorts of ground, with one tile as an example (always the first one on the map)
            var gate = new object(); var seenAll = new Dictionary<(BiomeDef, bool), int[]>(); var place = new byte[n]; var keys = new List<(BiomeDef b, bool cave)>(); int sorts = soilCount + 1;
            WorkScheduler.For(h, 16, (a, b) =>
            {
                var mine = new Dictionary<(BiomeDef, bool), int[]>(); BiomeDef lastB = null; bool lastC = false; int[] last = null; for (int z = a; z < b; z++) for (int q = 0; q < row; q++) for (ulong v = open[z * row + q]; v != 0; v &= v - 1)
                {
                    int i = z * w + (q << 6) + BitOperations.TrailingZeroCount(v); bool blocked = false; var l = lists[i]; for (int k = 0; k < l.Count; k++) if (l[k].def.BlocksPlanting(false)) { blocked = true; break; } if (blocked) { open[z * row + q] &= ~(v & (~v + 1)); continue; }
                    var roof = roofs[i]; bool cave = roof != null && roof.isNatural; var biome = mixed ? MapGenUtility.BiomeAt(m, new IntVec3(i - z * w, 0, z)) : one; if (last == null || cave != lastC || !ReferenceEquals(biome, lastB)) { lastB = biome; lastC = cave; if (!mine.TryGetValue((biome, cave), out last)) { mine[(biome, cave)] = last = new int[sorts]; Array.Fill(last, int.MaxValue); } } int g = ground[i]; if (i < last[g]) last[g] = i;
                }
                lock (gate) foreach (var kv in mine) { if (!seenAll.TryGetValue(kv.Key, out var x)) { seenAll[kv.Key] = kv.Value; continue; } for (int g = 0; g < sorts; g++) if (kv.Value[g] < x[g]) x[g] = kv.Value[g]; }
            });
            var types = new List<Sort>(); foreach (var kv in seenAll.OrderBy(x => x.Key.Item1.defName, StringComparer.Ordinal).ThenBy(x => x.Key.Item2))
            {
                if (kv.Value[0] != int.MaxValue) { noWaves = "a sort of ground isn't known"; return false; } var (biome, cave) = kv.Key; if (!mixed && !biome.wildPlantsCareAboutLocalFertility) { noWaves = "this land counts its plants all together"; return false; }
                bool asCave = ModCompat.Caves(biome, cave); var k = KindsOf(s, asCave ? null : biome, asCave); var leftOut = ModCompat.LeftOut(k.list); int c = k.list.Length; if (c > 256) { noWaves = "too many kinds"; return false; } var t = new Sort { biome = biome, cave = cave, k = k, lower = new Lower[c], no = new int[c], clump = new Clump[c], common = new float[c], pct = new float[c], near0 = new float[c], near1 = new float[c], weight = new float[c], outside = new float[c], local = new float[c], now = new float[c], grouped = new bool[c], shore = new bool[c], byRing = new float[c][], ringA = new int[c], ringB = new int[c], can = new ulong[sorts][], density = biome.plantDensity * factor };
                t.ring = RingsFor(GenRadial.NumCellsInRadius(biome.MaxWildAndCavePlantsClusterRadius * 2)); if (t.ring.m > 63) { noWaves = "clumps are too large"; return false; }
                for (int j = 0; j < c; j++)
                {
                    var d = k.list[j]; var p = d.plant; t.no[j] = PlantsFast.local[d.index]; if (t.no[j] < 0) { noWaves = "a plant isn't known"; return false; } t.common[j] = s.GetCommonalityOfPlant(d); t.pct[j] = s.GetCommonalityPctOfPlant(d); t.shore[j] = p.wildPlantUseDistanceToShore; if (!k.lowest[j]) t.lower[j] = LowerOf(biome, d);
                    if (p.GrowsInClusters)
                    {
                        t.grouped[j] = true; float r = p.wildClusterRadius, sum = p.cavePlant && !biome.wildPlantsAreCavePlants ? s.CavePlantsCommonalitiesSum : s.PlantsCommonalitiesSum, share = t.common[j] * p.wildClusterWeight / (sum - t.common[j] + t.common[j] * p.wildClusterWeight), far = 1f / (3.1415927f * r * r);
                        t.outside[j] = GenMath.LerpDoubleClamped(t.pct[j], 1f, 1f, far, share); t.near0[j] = r * 0.9f; t.near1[j] = r * 1.1f; t.weight[j] = p.wildClusterWeight; Known(d); t.clump[j] = clumps[t.no[j]]; RingWeights(t, j);
                    }
                    t.local[j] = -1f; if (p.wildEqualLocalDistribution) { float rad = Mathf.Max(floor.Width, floor.Height) / Mathf.Sqrt(whole * t.pct[j]) * 2f; if (p.GrowsInClusters) rad = Mathf.Max(rad, p.wildClusterRadius * 1.6f); rad = Mathf.Max(rad, 7f); if (rad <= 25f) t.local[j] = rad; }
                }
                for (int g = 1; g < sorts; g++) { int i = kv.Value[g]; if (i == int.MaxValue) continue; var cell = new IntVec3(i % w, 0, i / w); var can = new ulong[k.words]; for (int j = 0; j < c; j++) if (!leftOut[j] && (k.odd[j] || PlantUtility.CanEverPlantAt(k.list[j], cell, m, false, true))) can[j >> 6] |= 1UL << (j & 63); t.can[g] = can; }
                types.Add(t);
            }
            if (types.Count == 0) return true; if (types.Count > 250) { noWaves = "too many biomes"; return false; } if (types.Count > 1) { var index = new Dictionary<(BiomeDef, bool), byte>(); for (int k = 0; k < types.Count; k++) index[(types[k].biome, types[k].cave)] = (byte)k; WorkScheduler.For(h, 16, (a, b) => { for (int i = a * w; i < b * w; i++) { if ((open[(i / w) * row + (i % w >> 6)] >> (i % w & 63) & 1) == 0) continue; var roof = roofs[i]; place[i] = index[(mixed ? MapGenUtility.BiomeAt(m, new IntVec3(i % w, 0, i / w)) : one, roof != null && roof.isNatural)]; } }); }
            // everything about the areas around a tile, once and for all
            WorkScheduler.For(nr, 64, (a, b) => { for (int r = a; r < b; r++) { if (float.IsNaN(want[r])) want[r] = regs[r].GetBaseDesiredPlantsCount(true); if (size[r] < 0) size[r] = regs[r].CellCount; } });
            var used = new byte[nr]; for (int i = 0; i < n; i++) if (at[i] >= 0) used[at[i]] = 1; bool wide = false;
            WorkScheduler.For(nr, 64, (a, b) => { var done = new Dictionary<int, int>(); for (int r = a; r < b; r++) if (used[r] != 0 && places[r] == null) { var p = MakeAlone(r, reach); if (p.n < 0 && reach > 20f) p = MakeAlone(r, 20f); if (p.n < 0) wide = true; places[r] = p; } });
            if (wide) { noWaves = "too many small areas"; return false; }
            // how far it is from water to land, up to where it doesn't matter any more
            ulong[] water = null; if (types.Any(t => t.shore.Any(x => x))) { water = new ulong[row * h]; var tg = m.terrainGrid; WorkScheduler.For(h, 16, (a, b) => { for (int z = a; z < b; z++) for (int x = 0; x < w; x++) if (tg.BaseTerrainAt(new IntVec3(x, 0, z)).IsWater) water[z * row + (x >> 6)] |= 1UL << (x & 63); }); }
            wavePrepMs += sw.Elapsed.TotalMilliseconds; sw.Restart(); var put = Choose(m, types, place, seed, factor, whole, curve, water); waveMs += sw.Elapsed.TotalMilliseconds; sw.Restart(); wavePlants += put.Count; PutDown(m, put, seed); wavePutMs += sw.Elapsed.TotalMilliseconds; return true;
        }
        internal static bool OneByOne;      // (tests: the same rules, but every plant knows of all before it, as in the game)
        static List<(int tile, ushort kind)> Choose(Map m, List<Sort> types, byte[] place, uint seed, float factor, float whole, float[] curve, ulong[] water)
        {
            int n = w * h, bx = w + 7 >> 3, bz = h + 7 >> 3; walk = m.pathing?.Normal?.pathGrid; doors = m.edificeGrid?.innerArray;
            // for each square an order of its 64 tiles
            var orders = new byte[256 * 64]; for (int o = 0; o < 256; o++) { for (int k = 0; k < 64; k++) orders[o * 64 + k] = (byte)k; for (int k = 63; k > 0; k--) { int j = (int)(Lot(seed ^ 0x5bd1e995u, o * 64 + k, 7) % (uint)(k + 1)); (orders[o * 64 + k], orders[o * 64 + j]) = (orders[o * 64 + j], orders[o * 64 + k]); } }
            var counts = new int[nd]; for (int k = 0; k < nd; k++) counts[k] = PlantsNow(defs[k]); int total = PlantsNow(); var pick = new ushort[bx * bz]; var put = new List<(int tile, ushort kind)>(Math.Min(n, (int)Math.Min(whole * 1.1f, 1e9f) + 1024));
            void Weights()
            {
                foreach (var t in types) for (int j = 0; j < t.now.Length; j++) { float have0 = total == 0 ? 0f : (float)counts[t.no[j]] / (float)total / t.pct[j]; t.now[j] = t.common[j] <= 0f ? t.common[j] : t.common[j] * WildPlantSpawner.GlobalPctSelectionWeightBias.Evaluate(have0); t.grouped[j] = t.clump[j] != null && have0 < 1.1f; }
            }
            Rows(); var perBand = new int[(bz + Band - 1) / Band]; var bandKinds = new int[perBand.Length * nd]; bool alone = false;
            // one more in the area of this tile and in those that touch it (the game lists a thing in all of them), as one addition of a whole row
            unsafe void Enter(int cx, int cz, int kind, int* near) { int i = cz * w + cx; open[cz * row + (cx >> 6)] &= ~(1UL << (cx & 63)); int k = Touched(i, near); fixed (ushort* all = rows, add = adds) for (int q = 0; q < k; q++) { int r = near[q]; plants[r]++; ushort* to = all + (long)r * stride, by = add + kind * stride; for (int e = 0; e < stride; e += 16) (Vector256.Load(to + e) + Vector256.Load(by + e)).Store(to + e); } var c = clumps[kind]; if (c != null) { c.coarse[(cz >> 3) * (row + 7 >> 3) + (cx >> 9)] |= 1UL << (cx >> 3 & 63); ref ulong v = ref c.bits[cz * row + (cx >> 6)]; ulong bit = 1UL << (cx & 63); if ((v & bit) != 0) alone = true; v |= bit; } }
            void Count(int kind, int n) { counts[kind] += n; total += n; if (clumps[kind] != null) clumps[kind].count += n; if (alone) throw new Exception("two of a kind on one tile"); }
            void Came(int cx, int cz, int kind) { int* t = stackalloc int[9]; put.Add((cz * w + cx, (ushort)kind)); Enter(cx, cz, kind, t); Count(kind, 1); }
            if (OneByOne)
            {
                var all = new List<(uint, int)>(); for (int i = 0; i < n; i++) if ((open[(i / w) * row + (i % w >> 6)] >> (i % w & 63) & 1) != 0) all.Add((Lot(seed, i, 9), i)); all.Sort(); var x = hand ??= new Hand(); int times = 0; foreach (var (_, i) in all) { if (times++ % 64 == 0) Weights(); int kind = One(x, types, place, i % w, i / w, seed, factor, curve, water, m); if (kind != 0) Came(i % w, i / w, kind - 1); } Back(); return put;
            }
            // which of its 64 tiles are open, square after square (a square without any is passed by)
            var left = new ulong[bx * bz]; WorkScheduler.For(bz, 4, (a, b) => { for (int z = a; z < b; z++) for (int y = 0; y < 8 && (z << 3) + y < h; y++) { int from = ((z << 3) + y) * row; for (int q = 0; q < bx; q++) left[z * bx + q] |= (open[from + (q >> 3)] >> ((q & 7) << 3) & 255UL) << (y << 3); } });
            for (int wave = 0; wave < Waves; wave++)
            {
                Weights(); long t0 = Stopwatch.GetTimestamp(); Array.Clear(perBand); Array.Clear(bandKinds);
                int now = wave; WorkScheduler.For(bz, 2, (a, b) =>
                {
                    var x = hand ??= new Hand(); x.at = -1; for (int z = a; z < b; z++) { int got = 0; for (int q = 0, k = z * bx; q < bx; q++, k++) { ulong l = left[k]; if (l == 0) { pick[k] = 0; continue; } int o = orders[(int)(Lot(seed, k, 1) & 255) * 64 + now]; if ((l >> o & 1) == 0) { pick[k] = 0; continue; } var kind = One(x, types, place, (q << 3) + (o & 7), (z << 3) + (o >> 3), seed, factor, curve, water, m); pick[k] = kind; if (kind != 0) { got++; System.Threading.Interlocked.Increment(ref bandKinds[z / Band * nd + kind - 1]); } } if (got != 0) System.Threading.Interlocked.Add(ref perBand[z / Band], got); }
                });
                long t1 = Stopwatch.GetTimestamp(); decideMs += (t1 - t0) * 1e3 / Stopwatch.Frequency; int sum = 0; for (int k = 0; k < perBand.Length; k++) { int c = perBand[k]; perBand[k] = put.Count + sum; sum += c; } if (sum == 0) { waves++; continue; }
                // Then the new ones are entered: every band of 96 rows of tiles by one core, first the even bands, then the odd ones. An area is 12 x 12 tiles at most and never lies across the end of a band, so two cores never touch the same one. The order in the list is the one of a single core.
                System.Runtime.InteropServices.CollectionsMarshal.SetCount(put, put.Count + sum); int bands = perBand.Length;
                for (int half = 0; half < 2; half++) { int h0 = half; WorkScheduler.For((bands + 1 - half) / 2, 1, (a, b) => { var list = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(put); int* near = stackalloc int[9]; for (int u = a; u < b; u++) { int band = u * 2 + h0, to = perBand[band]; for (int z = band * Band, e = Math.Min(bz, z + Band); z < e; z++) for (int q = 0, k = z * bx; q < bx; q++, k++) { int kind = pick[k]; if (kind == 0) continue; int o = orders[(int)(Lot(seed, k, 1) & 255) * 64 + now], cx = (q << 3) + (o & 7), cz = (z << 3) + (o >> 3); list[to++] = (cz * w + cx, (ushort)(kind - 1)); Enter(cx, cz, kind - 1, near); } } }); }
                for (int kind = 0; kind < nd; kind++) { int c = 0; for (int k = 0; k < bands; k++) c += bandKinds[k * nd + kind]; if (c != 0) Count(kind, c); }
                enterMs += (Stopwatch.GetTimestamp() - t1) * 1e3 / Stopwatch.Frequency; waves++;
            }
            Back();
            return put;
        }
        static void PutDown(Map m, List<(int tile, ushort kind)> put, uint seed)
        {
            // now they are put on the map, in the order in which they came
            var kindsHere = defs; int width = w; bool told = false; placing = true; try
            {
                var rest = new List<(int tile, ushort kind)>(); if (AllAtOnce(m, put, seed, rest)) put = rest; single += put.Count; foreach (var (i, kind) in put)
                {
                    var d = kindsHere[kind]; var t = (Plant)ThingMaker.MakeThing(d); t.Growth = Mathf.Clamp01(WildPlantSpawner.InitialGrowthRandomRange.LerpThroughRange(Lot01(seed, i, 11))); if (d.plant.LimitedLifespan) t.Age = (int)(Lot01(seed, i, 12) * Mathf.Max(d.plant.LifespanTicks - 50, 0)); GenSpawn.Spawn(t, new IntVec3(i % width, 0, i / width), m);
                    if (map == null && !told) { told = true; Log.Warning("[Gone to Plaid] Plants in waves: the areas changed while they were put down (" + why + "); the rest is put down the game's way."); }
                }
            }
            finally { placing = false; }
        }
        static Lower LowerOf(BiomeDef biome, ThingDef plant)
        {
            if (lowers.TryGetValue((biome, plant), out var l)) return l; float num = 0f; var who = new List<int>(); var wild = biome.wildPlants; for (int i = 0; i < wild.Count; i++) if (wild[i].plant.plant.wildOrder < plant.plant.wildOrder) { num += spawner.GetCommonalityPctOfPlant(wild[i].plant); who.Add(local[wild[i].plant.index]); } return lowers[(biome, plant)] = new Lower { share = num, set = SetOf(who) };
        }
        static void Known(ThingDef d) { int l = local[d.index]; if (clumps[l] == null) { clumps[l] = new Clump { def = d, bits = new ulong[row * h], coarse = new ulong[(row + 7 >> 3) * (h + 7 >> 3)] }; clumpList.Add(clumps[l]); } }
        // one more in the area of this tile, and in those that touch it (the game lists a thing in all of them)



        // what grows on this tile: 0 nothing, otherwise the number of the kind and one
        static ushort One(Hand x, List<Sort> types, byte[] place, int cx, int cz, uint seed, float factor, float[] curve, ulong[] water, Map m)
        {
            int i = cz * w + cx; if (Lot01(seed, i, 2) < 0.001f) return 0; var t = types[place[i]]; int g = ground[i]; float fert = soilFert[g]; x.at = i; x.used = 0; float f = fert <= 0f && spawner.HaveAnyPlantsWhichIgnoreFertility ? 1f : fert; x.num = t.density * f; bool measured = false;
            float chance = curve[g]; if (chance > 0f) { if (Lot01(seed, i, 3) >= chance) return 0; }
            else
            {
                var near20 = Round(x, i, cx, cz, 20f, ref measured); int n = Sum(near20); if (!((float)n < near20.wanted || float.IsNaN(near20.wanted))) return 0;
                // (the others of this wave don't know of each other: where only a few are missing, only as many of them as are missing should come)
                float missing = near20.wanted - n, turns = x.area * (1f / Waves); if (!OneByOne && missing < turns && Lot01(seed, i, 4) * turns >= missing) return 0;
            }
            var can = t.can[g]; if (can == null) return 0; float sum = 0f; int c = t.k.list.Length; var ws = x.w; IntVec3 cell = new IntVec3(cx, 0, cz); int some = 0;
            for (int q = 0; q < can.Length; q++) for (ulong v = can[q]; v != 0; v &= v - 1)
            {
                int j = (q << 6) + BitOperations.TrailingZeroCount(v); ws[j] = 0f; if (t.k.odd[j]) lock (kinds) if (!PlantUtility.CanEverPlantAt(t.k.list[j], cell, m, false, true)) continue;
                float wt = t.now[j]; if (wt <= 0f) continue;
                if (!t.k.lowest[j]) { var l = t.lower[j]; var a = Round(x, i, cx, cz, t.k.radius[j], ref measured); float need = a.wanted * l.share; if (!(need < 4f)) { int n = All(a)[1 + l.set.no]; float p = (float)n / need; if (p < 0.57f || float.IsNaN(p)) continue; } }
                if (t.grouped[j]) { var p = t.clump[j]; wt *= p.count != 0 && MiddleRing(p, cx, cz, t.ring, t.ringA[j], t.ringB[j], out int ring) ? t.byRing[j][ring] : t.outside[j]; }
                if (t.local[j] >= 0f) { var a = Round(x, i, cx, cz, t.local[j], ref measured); if (!(a.wanted * t.pct[j] < 2f)) { var all = All(a); int n = all[0], own = all[kindAt + t.no[j]]; if (!((float)n <= a.wanted * 0.5f)) wt *= Mathf.Lerp(7f, 1f, (float)own / (float)n / t.pct[j]); } }
                if (!(wt > 0f)) continue; ws[j] = wt; sum += wt; some++;
            }
            if (some == 0 || !(sum > 0f)) return 0; float lot = Lot01(seed, i, 5) * sum; int got = -1; for (int q = 0; q < can.Length; q++) for (ulong v = can[q]; v != 0; v &= v - 1) { int j = (q << 6) + BitOperations.TrailingZeroCount(v); if (ws[j] <= 0f) continue; got = j; lot -= ws[j]; if (lot <= 0f) goto found; }
            found: if (got < 0) return 0; if (t.shore[got] && water != null && Lot01(seed, i, 6) >= Shore(water, cx, cz)) return 0; return (ushort)(t.no[got] + 1);
        }
        static float Shore(ulong[] water, int cx, int cz)
        {
            bool Wet(int x, int z) => (water[z * row + (x >> 6)] >> (x & 63) & 1) != 0; if (!Wet(cx, cz)) return 1f; for (int l = 1; l <= 5; l++) { int best = int.MaxValue; for (int dx = -l; dx <= l; dx++) for (int k = 0; k < 2; k++) { int dz = (l - Math.Abs(dx)) * (k == 0 ? 1 : -1), x = cx + dx, z = cz + dz; if ((uint)x >= (uint)w || (uint)z >= (uint)h || Wet(x, z)) continue; best = Math.Min(best, dx * dx + dz * dz); } if (best != int.MaxValue) return Mathf.Clamp01(1f - Mathf.Sqrt(best) / 4f); } return 0f;
        }
        // For every area one row of small numbers: all its plants, how many come before which other kinds, how many of each kind. Sixteen are added at once, so one pass over the areas around a tile answers for every kind of plant there is.
        const int Band = 12; static ushort[] rows, adds; static int stride, kindAt; public static double decideMs, enterMs;
        static void Rows()
        {
            kindAt = 1 + lowerSets.Count; stride = kindAt + nd + 15 & ~15; rows = new ushort[(long)nr * stride]; adds = new ushort[nd * stride]; int s = stride; for (int k = 0; k < nd; k++) { adds[k * s] = 1; adds[k * s + kindAt + k] = 1; for (int q = 0; q < lowerSets.Count; q++) adds[k * s + 1 + q] = (ushort)lowerSets[q].times[k]; }
            WorkScheduler.For(nr, 256, (a, b) => { for (int r = a; r < b; r++) { long to = (long)r * s; rows[to] = (ushort)plants[r]; for (int q = 0; q < lowerSets.Count; q++) rows[to + 1 + q] = (ushort)lowerSets[q].count[r]; for (int k = 0; k < nd; k++) rows[to + kindAt + k] = have[(long)r * nd + k]; } });
        }
        static void Back()
        {
            int s = stride; WorkScheduler.For(nr, 256, (a, b) => { for (int r = a; r < b; r++) { long from = (long)r * s; for (int q = 0; q < lowerSets.Count; q++) lowerSets[q].count[r] = rows[from + 1 + q]; for (int k = 0; k < nd; k++) have[(long)r * nd + k] = rows[from + kindAt + k]; } }); rows = adds = null;
        }
        static ushort[] All(Walk x)
        {
            if (x.added) return x.all; x.added = true; int s = stride; if (x.all.Length != s) x.all = new ushort[s]; fixed (ushort* to = x.all, from = rows) fixed (int* ids = x.ids) for (int e = 0; e < s; e += 16) { var sum = Vector256<ushort>.Zero; for (int k = 0; k < x.n; k++) sum += Vector256.Load(from + (long)ids[k] * s + e); sum.Store(to + e); } return x.all;
        }
        // what a clump adds depends only on how far away its middle one is: one number per distance. It is the same for everything nearer than 0.9 and farther than 1.1 of the clump's radius, so mostly two looks answer instead of eight.
        static void RingWeights(Sort t, int j)
        {
            var g = t.ring; var by = new float[g.n]; for (int k = 0; k < g.n; k++) by[k] = GenMath.LerpDoubleClamped(t.near0[j], t.near1[j], t.weight[j], t.outside[j], Mathf.Sqrt(g.far[k])); int a = 0, b = g.n - 1; while (a + 1 < g.n && by[a + 1] == by[0]) a++; while (b > 0 && by[b - 1] == by[g.n - 1]) b--; t.byRing[j] = by; t.ringA[j] = a; t.ringB[j] = Math.Max(a, b);
        }
        [SkipLocalsInit] static bool MiddleRing(Clump p, int cx, int cz, Rings g, int same0, int same1, out int ring)
        {
            ring = 0; int m = g.m, side = 2 * m + 1, z0 = Math.Max(0, cz - m), z1 = Math.Min(h - 1, cz + m), x0 = cx - m, word = x0 >> 6, shift = x0 & 63, last = g.n - 1, wide = row + 7 >> 3; bool some = false;
            for (int bz = z0 >> 3, bf = Math.Max(0, x0) >> 3, be = Math.Min(w - 1, cx + m) >> 3; bz <= z1 >> 3 && !some; bz++) for (int bx = bf; bx <= be; bx++) if ((p.coarse[bz * wide + (bx >> 6)] >> (bx & 63) & 1) != 0) { some = true; break; } if (!some) return false;
            if (m > 31) { ring = MiddleWide(p, cx, cz, g, z0, z1, same0, same1); if (ring >= 0) return true; ring = 0; return false; }
            ulong* win = stackalloc ulong[64]; int n = 0; fixed (ulong* all = g.rows, bits = p.bits)
            {
                ulong* full = all + last * side + m - cz; for (int z = z0; z <= z1; z++) { ulong* r = bits + z * row; ulong v = word < 0 ? r[0] << (64 - shift) : shift == 0 ? r[word] : (r[word] >> shift) | (word + 1 < row ? r[word + 1] << (64 - shift) : 0); v &= full[z]; win[z - cz + m] = v; n += BitOperations.PopCount(v); }
                if (n == 0) return false; int k = n / 2 + 1;
                if (Within(win, all, g, same0, m, side, z0 - cz, z1 - cz) >= k) { ring = 0; return true; } if (same1 > same0 && Within(win, all, g, same1 - 1, m, side, z0 - cz, z1 - cz) < k || same1 <= same0) { ring = last; return true; }
                int lo = same0 + 1, hi = same1 - 1; while (lo < hi) { int mid = (lo + hi) >> 1; if (Within(win, all, g, mid, m, side, z0 - cz, z1 - cz) >= k) hi = mid; else lo = mid + 1; } ring = lo; return true;
            }
        }
        static int Within(ulong* win, ulong* all, Rings g, int ring, int m, int side, int from, int to) { int s = 0, e = g.reach[ring]; ulong* rows = all + ring * side; for (int z = Math.Max(from, -e) + m, f = Math.Min(to, e) + m; z <= f; z++) s += BitOperations.PopCount(win[z] & rows[z]); return s; }
        static int Sum(Walk x) { if (x.total >= 0) return x.total; int n = 0; var ids = x.ids; var p = plants; for (int k = 0; k < x.n; k++) n += p[ids[k]]; return x.total = n; }
        // the areas within this distance, as the game walks from one to the next; how many plants they want together
        static Walk Round(Hand y, int i, int cx, int cz, float radius, ref bool measured)
        {
            for (int k = 0; k < y.used; k++) if (y.walks[k].radius == radius) return y.walks[k]; var x = y.walks[y.used < 8 ? y.used++ : 7]; x.radius = radius; x.n = 0; x.wanted = 0f; x.total = -1; x.added = false; if (radius == 20f) y.area = 0f; int r0 = at[i]; if (r0 < 0) return x; var p = places[r0]; int n = p.n; float max = radius * radius;
            fixed (float* d = y.far, ws = y.wants) fixed (float* x0 = p.minX, x1 = p.maxX, z0 = p.minZ, z1 = p.maxZ, bw = p.want, cl = p.cells) fixed (byte* q = y.q) fixed (int* ids = x.ids, all = p.ids) fixed (ulong* touch = p.touch)
            {
                if (!measured) { measured = true; var vx = Vector256.Create((float)cx); var vz = Vector256.Create((float)cz); var num = Vector256.Create(y.num); for (int k = 0; k < n; k += 8) { var dx = Vector256.Max(Vector256.Max(Vector256.Load(x0 + k) - vx, vx - Vector256.Load(x1 + k)), Vector256<float>.Zero); var dz = Vector256.Max(Vector256.Max(Vector256.Load(z0 + k) - vz, vz - Vector256.Load(z1 + k)), Vector256<float>.Zero); (dx * dx + dz * dz).Store(d + k); Vector256.Min(Vector256.Load(bw + k) * num, Vector256.Load(cl + k)).Store(ws + k); } }
                ulong pass = 0; var m = Vector256.Create(max); for (int k = 0; k < n; k += 8) pass |= (ulong)Vector256.LessThanOrEqual(Vector256.Load(d + k), m).ExtractMostSignificantBits() << k; if (n < 64) pass &= (1UL << n) - 1; pass &= ~1UL; q[0] = 0; int head = 0, tail = 1; float sum = 0f, area = 0f;
                while (head < tail) { int r = q[head]; ids[head++] = all[r]; sum += ws[r]; area += cl[r]; for (ulong t = touch[r] & pass; t != 0; t &= t - 1) q[tail++] = (byte)BitOperations.TrailingZeroCount(t); pass &= ~touch[r]; }
                x.n = head; x.wanted = sum; if (radius == 20f) y.area = area;
            }
            return x;
        }
        // (Make, for several cores at once)
        static Place MakeAlone(int r0, float reach)
        {
            var ids = new List<int> { r0 }; var seen = new HashSet<int> { r0 }; CellRect a = box[r0]; float max = reach * reach; for (int k = 0; k < ids.Count && ids.Count <= 64; k++) for (int j = linkFrom[ids[k]], e = linkFrom[ids[k] + 1]; j < e; j++) { int o = linkTo[j]; if (seen.Contains(o)) continue; CellRect b = box[o]; float dx = Math.Max(0, Math.Max(b.minX - a.maxX, a.minX - b.maxX)), dz = Math.Max(0, Math.Max(b.minZ - a.maxZ, a.minZ - b.maxZ)); if (!(dx * dx + dz * dz <= max)) continue; seen.Add(o); ids.Add(o); }
            int n = ids.Count; if (n > 64) return new Place { n = -1 }; int m = n + 7 & ~7; var p = new Place { reach = reach, n = n, ids = ids.ToArray(), minX = new float[m], maxX = new float[m], minZ = new float[m], maxZ = new float[m], want = new float[m], cells = new float[m], touch = new ulong[n], from = new ushort[n + 1] }; Array.Fill(p.minX, 1e9f); var order = new List<byte>(n * 8);
            for (int k = 0; k < n; k++) { int r = ids[k]; CellRect b = box[r]; p.minX[k] = b.minX; p.maxX[k] = b.maxX; p.minZ[k] = b.minZ; p.maxZ[k] = b.maxZ; p.want[k] = want[r]; p.cells[k] = size[r]; p.from[k] = (ushort)order.Count; for (int j = linkFrom[r], e = linkFrom[r + 1]; j < e; j++) { int o = ids.IndexOf(linkTo[j]); if (o >= 0) { order.Add((byte)o); p.touch[k] |= 1UL << o; } } } p.from[n] = (ushort)order.Count; p.order = order.ToArray(); return p;
        }
        static string WaveReport() => waves == 0 ? (noWaves == "" ? "" : $"; not in waves: {noWaves}") : $"; in waves: {wavePlants:N0} plants, getting ready {wavePrepMs:0} ms, deciding on all cores {waveMs:0} ms ({decideMs:0} for the tiles, {enterMs:0} to enter the new ones), putting them down {wavePutMs:0} ms{DownReport()}";
    }
}
