using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Noise;

namespace GoneToPlaid
{
    // World generation's Terrain step (41% of a 100% world) works out, tile by tile, seven noise values (elevation,
    // mountain lines, two hill patterns, temperature offset, rainfall, swampiness) and then the tile's hills, climate
    // and biome. The noise values depend only on the tile's position, so here they are all worked out first, spread
    // over every CPU thread, and the game's own tile-by-tile step then reads them instead of working them out. The
    // rest of the step (its random numbers for the hills, the climate and biome) runs as before, in the same order, so
    // the world comes out the same. Not used when another mod changes this step or its noise, or when the noise is
    // made of anything but the game's own noise parts.
    [HarmonyPatch]
    public static class WorldTerrainNoiseAhead
    {
        static readonly string[] fieldNames = { "noiseElevation", "noiseMountainLines", "noiseHillsPatchesMicro", "noiseHillsPatchesMacro", "noiseTemperatureOffset", "noiseRainfall", "noiseSwampiness" };
        static volatile ModuleBase[] mods; static volatile float[][] vals; static int forLayerId = int.MinValue;
        static readonly AccessTools.StructFieldRef<PlanetTile, int> layerIdOf = AccessTools.StructFieldRefAccess<PlanetTile, int>("layerId");
        static readonly AccessTools.FieldRef<ModuleBase, ModuleBase[]> childrenOf = AccessTools.FieldRefAccess<ModuleBase, ModuleBase[]>("modules");
        public static string last = "not used yet"; public static double lastMs;
        public static string ThreadsName(int mode) => mode == 1 ? "the mod's own threads, any core" : mode == 2 ? "the mod's own threads, performance cores" : mode == 3 ? "workload-aware (placed by measured cost)" : ".NET thread pool";
        public static long served, fallback;

        static bool Prepare() => PlaidMod.Settings.speedWorldNoise;
        static MethodBase TargetMethod() => AccessTools.Method(typeof(WorldGenStep_Terrain), "GenerateTileFor");

        // every noise lookup in the tile step asks this mod's table first
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var getValue = AccessTools.Method(typeof(ModuleBase), nameof(ModuleBase.GetValue), new[] { typeof(Vector3) });
            var mine = AccessTools.Method(typeof(WorldTerrainNoiseAhead), nameof(Get));
            int n = 0;
            foreach (var ci in code)
            {
                if (ci.Calls(getValue))
                {
                    var tile = new CodeInstruction(OpCodes.Ldarg_1);
                    tile.labels.AddRange(ci.labels); ci.labels.Clear();
                    tile.blocks.AddRange(ci.blocks); ci.blocks.Clear();
                    yield return tile;
                    ci.opcode = OpCodes.Call; ci.operand = mine; n++;
                }
                yield return ci;
            }
            if (n < 7) Log.Warning("[Gone to Plaid] World terrain: found " + n + " noise lookups (expected 7 or more).");
        }

        public static float Get(ModuleBase m, Vector3 v, PlanetTile tile)
        {
            var ms = mods; var vs = vals;
            if (ms != null && vs != null && layerIdOf(ref tile) == forLayerId)
            {
                int id = tile.tileId;
                for (int k = 0; k < ms.Length; k++)
                {
                    if (!ReferenceEquals(ms[k], m)) continue;
                    var arr = vs[k];
                    if ((uint)id < (uint)arr.Length) { served++; return arr[id]; }
                    break;
                }
            }
            fallback++;
            return m.GetValue(v);
        }

        // the game's own noise parts; anything else (a mod's) might not be safe to use from several threads at once
        static readonly HashSet<Type> known = new HashSet<Type>
        {
            typeof(Perlin), typeof(RidgedMultifractal), typeof(ScaleBias), typeof(Multiply), typeof(Blend), typeof(Const), typeof(Power), typeof(OneMinus),
            typeof(InverseLerp), typeof(Clamp), typeof(Filter), typeof(DistanceFromPlanetViewCenter), typeof(CurveSimple), typeof(ConvertToIsland),
            typeof(Arbitrary), typeof(AbsLatitudeCurve), typeof(Abs), typeof(Add), typeof(Subtract), typeof(Max), typeof(Min), typeof(Invert),
            typeof(Scale), typeof(Translate), typeof(Rotate), typeof(Exponent), typeof(PowerKeepSign), typeof(Select), typeof(SmoothMin), typeof(Terrace),
            typeof(Displace), typeof(Turbulence), typeof(Curve), typeof(AxisAsValueX), typeof(AxisAsValueZ), typeof(DistFromAxis), typeof(DistFromPoint),
        };

        static bool AllKnown(ModuleBase m, HashSet<ModuleBase> seen)
        {
            if (m == null) return true;
            if (!seen.Add(m)) return true;
            if (!known.Contains(m.GetType())) return false;
            var ch = childrenOf(m);
            if (ch != null) foreach (var c in ch) if (!AllKnown(c, seen)) return false;
            return true;
        }

        static bool OthersPatch()
        {
            var ms = new List<MethodBase>
            {
                AccessTools.Method(typeof(WorldGenStep_Terrain), "GenerateTileFor"),
                AccessTools.Method(typeof(WorldGenStep_Terrain), nameof(WorldGenStep_Terrain.GenerateFresh)),
                AccessTools.Method(typeof(WorldGenStep_Tiles), nameof(WorldGenStep_Tiles.GenerateFresh)),
            };
            foreach (var n in new[] { "SetupElevationNoise", "SetupTemperatureOffsetNoise", "SetupRainfallNoise", "SetupHillinessNoise", "SetupSwampinessNoise" })
                ms.Add(AccessTools.Method(typeof(WorldGenStep_Terrain), n));
            foreach (var m in ms)
            {
                if (m == null) return true;
                var info = Harmony.GetPatchInfo(m);
                if (Optimizations.OthersPatch(m)) return true;
            }
            return false;
        }

        // just before the game's tile-by-tile loop (the noise is set up by then)
        [HarmonyPatch(typeof(WorldGenStep_Tiles), nameof(WorldGenStep_Tiles.GenerateFresh))]
        static class Patch_Before
        {
            static bool Prepare() => PlaidMod.Settings.speedWorldNoise;
            static void Prefix(WorldGenStep_Tiles __instance, PlanetLayer layer)
            {
                mods = null; vals = null; forLayerId = int.MinValue;
                if (__instance == null || __instance.GetType() != typeof(WorldGenStep_Terrain) || layer == null) return;
                try { Precompute((WorldGenStep_Terrain)__instance, layer); }
                catch (Exception e) { mods = null; vals = null; last = "not used: " + e.Message; }
            }
            static Exception Finalizer(Exception __exception) { mods = null; vals = null; forLayerId = int.MinValue; return __exception; }
        }

        static void Precompute(WorldGenStep_Terrain step, PlanetLayer layer)
        {
            if (OthersPatch()) { last = "not used: another mod changes the terrain step"; return; }
            var list = new List<ModuleBase>();
            var seen = new HashSet<ModuleBase>();
            foreach (var f in fieldNames)
            {
                var m = (ModuleBase)AccessTools.Field(typeof(WorldGenStep_Terrain), f).GetValue(step);
                if (m == null) continue;
                if (!AllKnown(m, seen)) { last = "not used: the " + f + " noise has parts this mod doesn't know"; return; }
                if (!list.Contains(m)) list.Add(m);
            }
            int n = layer.TilesCount;
            if (n < 1000 || list.Count == 0) { last = "not used: small world"; return; }
            var sw = Stopwatch.StartNew();
            var ms = list.ToArray();
            var vs = new float[ms.Length][];
            for (int k = 0; k < ms.Length; k++) vs[k] = new float[n];
            // the first tile on this thread: a few noise parts tidy their settings on first use
            var c0 = layer.GetTileCenter(new PlanetTile(0, layer));
            for (int k = 0; k < ms.Length; k++) vs[k][0] = ms[k].GetValue(c0);
            int mode = PlaidMod.Settings.worldNoiseThreads, threads;
            if (mode == 3)
            {
                threads = WorkScheduler.Threads(WorkScheduler.Cores.Any);
                WorkScheduler.Auto("world terrain noise", n - 1, (a, b) =>
                {
                    for (int i = a + 1; i <= b; i++)
                    {
                        var c = layer.GetTileCenter(new PlanetTile(i, layer));
                        for (int k = 0; k < ms.Length; k++) vs[k][i] = ms[k].GetValue(c);
                    }
                }, WorkScheduler.Workload.Compute, 64);
            }
            else if (mode == 1 || mode == 2)
            {
                var kind = mode == 2 ? WorkScheduler.Cores.Fast : WorkScheduler.Cores.Any;
                threads = WorkScheduler.Threads(kind);
                WorkScheduler.For(n - 1, 256, (a, b) =>
                {
                    for (int i = a + 1; i <= b; i++)
                    {
                        var c = layer.GetTileCenter(new PlanetTile(i, layer));
                        for (int k = 0; k < ms.Length; k++) vs[k][i] = ms[k].GetValue(c);
                    }
                }, kind);
            }
            else
            {
                threads = Math.Max(1, Environment.ProcessorCount - 1);
                Parallel.For(1, n, new ParallelOptions { MaxDegreeOfParallelism = threads }, i =>
                {
                    var c = layer.GetTileCenter(new PlanetTile(i, layer));
                    for (int k = 0; k < ms.Length; k++) vs[k][i] = ms[k].GetValue(c);
                });
            }
            vals = vs; mods = ms; forLayerId = layer.LayerID;
            lastMs = sw.Elapsed.TotalMilliseconds;
            last = $"{n:N0} tiles x {ms.Length} noise values worked out ahead in {lastMs:0} ms on {threads} threads ({ThreadsName(mode)})";
        }
    }
}
