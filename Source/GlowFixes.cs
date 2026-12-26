using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using UnityEngine;
using Verse;
using Verse.Glow;

namespace GoneToPlaid
{
    // ------------------------------------------------------------------------------------------------------------
    // Lighting: whenever light changes, every changed cell works out its colour by going through every light on the
    // map and asking whether the cell is inside that light's square. With thousands of fires burning, that is
    // thousands of questions per changed cell, every frame (9.8 ms per frame on 32 threads in the 240-cell fire).
    //
    // Here, before the same job runs, the lights are sorted into 8 x 8 cell buckets by the squares they cover (a light
    // goes into every bucket its square touches, buckets laid out row by row like the map's own grids). Each changed
    // cell then asks only the lights of its bucket, still in the same order as the game's list, with the same square
    // test, and adds their colours with the game's own colour code; lights left out are only ones whose square doesn't
    // reach the cell, which the game skips too. The job is handed to the same scheduler with the same batch size, and
    // every cell gets the same colour.
    [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.GlowGridUpdate_First))]
    public static class GlowCombineFast
    {
        static readonly Type jobType = AccessTools.Inner(typeof(GlowGrid), "CombineColorsJob");
        public static long runs, entries, lightsIndexed;
        public static string problem = "";
        static bool Prepare() => PlaidMod.Settings.speedGlowGrid && jobType != null;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var mine = AccessTools.Method(typeof(GlowCombineFast), nameof(Schedule)).MakeGenericMethod(jobType);
            int n = 0;
            foreach (var ci in code)
            {
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is MethodInfo mi && mi.IsGenericMethod
                    && mi.Name == "Schedule" && mi.DeclaringType == typeof(IJobParallelForExtensions) && mi.GetGenericArguments()[0] == jobType)
                { ci.opcode = OpCodes.Call; ci.operand = mine; n++; }
                yield return ci;
            }
            if (n != 1) { problem = "the lighting update looks different in this game version; left as it is"; Log.Warning("[Gone to Plaid] " + problem + "."); }
        }

        // the bucket index (built on the main thread before the job; the job only reads it)
        const int Shift = 3;
        static int[] start = new int[0], items = new int[0], cursor = new int[0];
        static int[] rects = new int[0];   // minX, maxX, minZ, maxZ per light

        static class F<T> where T : struct
        {
            public static readonly AccessTools.StructFieldRef<T, NativeList<GlowLight>> lights = AccessTools.StructFieldRefAccess<T, NativeList<GlowLight>>("lights");
            public static readonly AccessTools.StructFieldRef<T, UnsafeBitArray> dirty = AccessTools.StructFieldRefAccess<T, UnsafeBitArray>("dirtyCells");
            public static readonly AccessTools.StructFieldRef<T, CellIndices> indices = AccessTools.StructFieldRefAccess<T, CellIndices>("indices");
            public static readonly AccessTools.StructFieldRef<T, bool> allDirty = AccessTools.StructFieldRefAccess<T, bool>("allDirty");
            public static readonly AccessTools.StructFieldRef<T, NativeArray<Color32>> glow = AccessTools.StructFieldRefAccess<T, NativeArray<Color32>>("glow");
            public static readonly AccessTools.StructFieldRef<T, NativeArray<Color32>> glowNoCave = AccessTools.StructFieldRefAccess<T, NativeArray<Color32>>("glowNoCavePlants");
            public static readonly AccessTools.StructFieldRef<T, NativeList<LocalGlowArea>> pool = AccessTools.StructFieldRefAccess<T, NativeList<LocalGlowArea>>("glowPool");
        }

        public static long verified, mismatches; public static volatile bool off; static bool warned;

        public static JobHandle Schedule<T>(T job, int arrayLength, int innerloopBatchCount, JobHandle dependsOn) where T : struct, IJobParallelFor
        {
            bool live = LightsFast.Live; if (!live) Old(ref job); if (off)
            {
                if (!warned) { warned = true; Log.Warning("[Gone to Plaid] Lighting by buckets switched off for this session: a cell's colour differed from the game's way"); }
                return IJobParallelForExtensions.Schedule(job, arrayLength, innerloopBatchCount, dependsOn);
            }
            FastJob f;
            try
            {
                f = new FastJob
                {
                    lights = F<T>.lights(ref job), dirty = F<T>.dirty(ref job), indices = F<T>.indices(ref job), allDirty = F<T>.allDirty(ref job),
                    glow = F<T>.glow(ref job), glowNoCave = F<T>.glowNoCave(ref job), pool = F<T>.pool(ref job),
                };
                int cellsN = f.indices.NumGridCells;
                if (cellsN <= 0 || arrayLength != cellsN) return IJobParallelForExtensions.Schedule(job, arrayLength, innerloopBatchCount, dependsOn);
                IntVec3 last = f.indices.IndexToCell(cellsN - 1);
                int sizeX = last.x + 1, sizeZ = last.z + 1;
                f.lake = LavaLight.Now; f.width = sizeX; if (f.lake != null) f.wall = LavaLight.NowGrid.lightBlockers; if (live && LightsFast.Partly(LavaLight.NowGrid, ref f, dependsOn, out var handle)) { runs++; return handle; } Build(ref f, sizeX, sizeZ);
            }
            catch (Exception e)
            {
                if (problem.Length == 0) { problem = "the lighting index couldn't be built (" + e.Message + "); the game's own way is used"; Log.Warning("[Gone to Plaid] " + problem); }
                Old(ref job);
                return IJobParallelForExtensions.Schedule(job, arrayLength, innerloopBatchCount, dependsOn);
            }
            runs++;
            return IJobParallelForExtensions.Schedule(f, arrayLength, innerloopBatchCount, dependsOn);
        }

        // from the squares (LightsFast) back to the game's own way: what has to be done again was noted elsewhere, so everything once; and the second set of colours has to be there
        static void Old<T>(ref T job) where T : struct, IJobParallelFor { var g = LavaLight.NowGrid; if (g == null) return; if (LightsFast.Leave(g)) F<T>.allDirty(ref job) = true; if (OneColour.Same(g)) { OneColour.Split(g); F<T>.glowNoCave(ref job) = g.accumulatedGlowNoCavePlants; } }

        // for tests: the bucketed job run on this thread over every cell
        public static void TestRun<T>(T job) where T : struct, IJobParallelFor
        {
            var f = new FastJob
            {
                lights = F<T>.lights(ref job), dirty = F<T>.dirty(ref job), indices = F<T>.indices(ref job), allDirty = F<T>.allDirty(ref job),
                glow = F<T>.glow(ref job), glowNoCave = F<T>.glowNoCave(ref job), pool = F<T>.pool(ref job),
            };
            int cellsN = f.indices.NumGridCells; IntVec3 last = f.indices.IndexToCell(cellsN - 1);
            Build(ref f, last.x + 1, last.z + 1);
            for (int i = 0; i < cellsN; i++) f.Execute(i);
        }

        static void Build(ref FastJob f, int sizeX, int sizeZ)
        {
            int bx = (sizeX + (1 << Shift) - 1) >> Shift, bz = (sizeZ + (1 << Shift) - 1) >> Shift, nb = bx * bz;
            int n = f.lights.Length;
            if (start.Length < nb + 1) { start = new int[nb + 1]; cursor = new int[nb]; }
            else Array.Clear(start, 0, nb + 1);
            if (rects.Length < n * 4) rects = new int[Math.Max(n * 4, 64)];
            // pass 1: each light's square (clipped to the map) and how many buckets it touches
            for (int l = 0; l < n; l++)
            {
                CellRect r = f.lights[l].AffectedRect;
                int x0 = Math.Max(r.minX, 0), x1 = Math.Min(r.maxX, sizeX - 1), z0 = Math.Max(r.minZ, 0), z1 = Math.Min(r.maxZ, sizeZ - 1);
                rects[l * 4] = r.minX; rects[l * 4 + 1] = r.maxX; rects[l * 4 + 2] = r.minZ; rects[l * 4 + 3] = r.maxZ;
                if (x0 > x1 || z0 > z1) continue;
                for (int z = z0 >> Shift; z <= z1 >> Shift; z++)
                    for (int x = x0 >> Shift; x <= x1 >> Shift; x++) start[z * bx + x + 1]++;
            }
            for (int b = 0; b < nb; b++) start[b + 1] += start[b];
            int total = start[nb];
            if (items.Length < total) items = new int[Math.Max(total, 1024)];
            Array.Copy(start, cursor, nb);
            // pass 2: the lights into their buckets, in list order
            for (int l = 0; l < n; l++)
            {
                int x0 = Math.Max(rects[l * 4], 0), x1 = Math.Min(rects[l * 4 + 1], sizeX - 1), z0 = Math.Max(rects[l * 4 + 2], 0), z1 = Math.Min(rects[l * 4 + 3], sizeZ - 1);
                if (x0 > x1 || z0 > z1) continue;
                for (int z = z0 >> Shift; z <= z1 >> Shift; z++)
                    for (int x = x0 >> Shift; x <= x1 >> Shift; x++) items[cursor[z * bx + x]++] = l;
            }
            lightsIndexed += n; entries += total;
            f.start = start; f.items = items; f.rects = rects; f.bx = bx;
        }

        // CombineColorsJob.Execute, asking only the lights of the cell's bucket
        public struct FastJob : IJobParallelFor
        {
            public NativeList<GlowLight> lights; public UnsafeBitArray dirty; public CellIndices indices; public bool allDirty;
            public NativeArray<Color32> glow, glowNoCave; public NativeList<LocalGlowArea> pool;
            public int[] start, items, rects; public int bx;
            public LavaLight.Lake lake; public NativeBitArray wall; public int width;

            public void Execute(int i)
            {
                if (!dirty.IsSet(i) && !allDirty) return;
                dirty.Set(i, false);
                IntVec3 cell = indices.IndexToCell(i);
                int b = (cell.z >> Shift) * bx + (cell.x >> Shift);
                Tile(i, cell, items, start[b], start[b + 1]);
            }

            // the lights items[k] to items[end - 1] are those that can reach this tile, in the order of the game's list
            internal void Tile(int i, IntVec3 cell, int[] near, int k, int end)
            {
                // (lava first: the ground is there before the lamps are, when a map is made and when it is loaded, and where it gets brighter than white the order counts)
                Color32 sum = default, sumNoCave = default; if (lake != null && LavaLight.At(lake, cell.x, cell.z, in wall, width, out Color32 fromLava)) { AddColors(ref sum, ref fromLava, 0f); sumNoCave = sum; }
                for (; k < end; k++)
                {
                    GlowLight light = lights[near[k]]; var r = light.AffectedRect;
                    if (cell.x < r.minX || cell.x > r.maxX || cell.z < r.minZ || cell.z > r.maxZ) continue;
                    int local = light.WorldToLocalIndex(ref cell);
                    LocalGlowArea area = pool[light.localGlowPoolIndex];
                    Color32 c = area.colors[local];
                    AddColors(ref sum, ref c, light.overlightRadius);
                    if (!light.isCavePlant) AddColors(ref sumNoCave, ref c, light.overlightRadius);
                }
                glow[i] = sum;
                glowNoCave[i] = sumNoCave;
                // one cell in 4096: the game's way (every light on the map) must give the same two colours
                if ((i & 4095) == 0) Check(i, cell, sum, sumNoCave);
            }

            internal void Check(int i, IntVec3 cell, Color32 sum, Color32 sumNoCave)
            {
                Color32 a = default, b = default; if (lake != null && LavaLight.At(lake, cell.x, cell.z, in wall, width, out Color32 fromLava)) { AddColors(ref a, ref fromLava, 0f); b = a; }
                for (int l = 0; l < lights.Length; l++)
                {
                    GlowLight light = lights[l];
                    if (!light.AffectedRect.Contains(cell)) continue;
                    int local = light.WorldToLocalIndex(ref cell);
                    Color32 c = LightsFast.Colour(LavaLight.NowGrid, pool, light.localGlowPoolIndex, local);
                    AddColors(ref a, ref c, light.overlightRadius);
                    if (!light.isCavePlant) AddColors(ref b, ref c, light.overlightRadius);
                }
                System.Threading.Interlocked.Increment(ref verified);
                if (a.r != sum.r || a.g != sum.g || a.b != sum.b || a.a != sum.a || b.r != sumNoCave.r || b.g != sumNoCave.g || b.b != sumNoCave.b || b.a != sumNoCave.a)
                {
                    System.Threading.Interlocked.Increment(ref mismatches);
                    glow[i] = a; glowNoCave[i] = b;
                    off = true;
                }
            }

            // CombineColorsJob.AddColors
            internal static void AddColors(ref Color32 existingSum, ref Color32 toAdd, float overlightRadius)
            {
                float a = toAdd.a;
                ColorInt c = ColorIntUtility.AsColorInt(toAdd);
                c.ClampToNonNegative();
                c.a = 0;
                if (c.r <= 0 && c.g <= 0 && c.b <= 0) return;
                ColorInt s = ColorIntUtility.AsColorInt(existingSum) + c;
                if (a < overlightRadius) s.a = 1;
                s.ProjectToColor32Fast(out Color32 o);
                existingSum = o;
            }
        }

        public static string Describe() => runs == 0 ? (problem.Length > 0 ? "lighting: " + problem : "")
            : $"lighting by buckets: {runs:N0} updates, {lightsIndexed:N0} lights indexed into {entries:N0} bucket places ({(lightsIndexed > 0 ? entries / (double)lightsIndexed : 0):0.0} per light), {verified:N0} cells compared with the game's way, {mismatches} differences" + (off ? " (switched off)" : "");
    }
}
