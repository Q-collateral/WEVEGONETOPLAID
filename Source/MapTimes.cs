using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace GoneToPlaid
{
    // How long planets, maps and previews of maps take, step by step: one line each in MapTimes.txt, beside the other reports. Nothing is measured inside of a step, so it costs nothing worth mentioning.
    public static class MapTimes
    {
        sealed class Run { public long from; public string what; public List<(string name, double ms)> steps = new List<(string, double)>(); public Run outer; }
        [ThreadStatic] static Run now; static readonly object gate = new object(); public static string PathOf => Path.Combine(Benchmark.Bench.Folder, "MapTimes.txt"); public static string Last = ""; static bool failed;
        static double Since(long t) => (Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency;

        internal static void Begin(Map m) { bool small = ModCompat.Preview; now = new Run { from = Stopwatch.GetTimestamp(), outer = now, what = (small ? "preview" : "map") + (m == null ? "" : $" {m.Size.x} x {m.Size.z}" + (m.Size.y > 1 ? $" x {m.Size.y}" : "") + Place(m)) + (Making.Off && !small || !PlaidMod.Settings.speedMaking ? ", without this mod's parts" : "") }; }
        static string Place(Map m) { try { return ", " + (m.Biome?.defName ?? "?") + ", " + m.TileInfo.hilliness; } catch { return ""; } }
        internal static void End() => Write("");
        static void Write(string more)
        {
            var r = now; if (r == null) return; now = r.outer; double all = Since(r.from); Last = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {r.what}: {all / 1000:0.00} s; " + string.Join(", ", r.steps.GroupBy(s => s.name).Select(g => (g.Key, ms: g.Sum(s => s.ms))).Where(s => s.ms >= Math.Max(1, all / 200)).OrderByDescending(s => s.ms).Take(18).Select(s => $"{s.Key} {s.ms / 1000:0.00}")) + more;
            if (failed) return; try { lock (gate) { var p = PathOf; if (File.Exists(p) && new FileInfo(p).Length > 2000000) File.Delete(p); File.AppendAllText(p, Last + Environment.NewLine); } } catch (Exception e) { failed = true; Log.Warning("[Gone to Plaid] MapTimes.txt: " + e.Message); }
        }
        public static void Step(GenStep s, Map m, GenStepParams p) { var r = now; if (r == null) { s.Generate(m, p); return; } long t = Stopwatch.GetTimestamp(); try { s.Generate(m, p); } finally { r.steps.Add((s.def?.defName ?? s.GetType().Name, Since(t))); } }
        public static void Step(WorldGenStep s, string seed, PlanetLayer layer) { var r = now; if (r == null) { s.GenerateFresh(seed, layer); return; } long t = Stopwatch.GetTimestamp(); try { s.GenerateFresh(seed, layer); } finally { r.steps.Add((s.def?.defName ?? s.GetType().Name, Since(t))); } }

        // the call of a step, with a clock around it
        [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateContentsIntoMap))]
        static class Patch_Map { static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Around(code, AccessTools.Method(typeof(GenStep), nameof(GenStep.Generate)), AccessTools.Method(typeof(MapTimes), nameof(Step), new[] { typeof(GenStep), typeof(Map), typeof(GenStepParams) })); }
        [HarmonyPatch(typeof(WorldGenerator), "GeneratePlanetLayer")]
        static class Patch_Layer { static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Around(code, AccessTools.Method(typeof(WorldGenStep), nameof(WorldGenStep.GenerateFresh)), AccessTools.Method(typeof(MapTimes), nameof(Step), new[] { typeof(WorldGenStep), typeof(string), typeof(PlanetLayer) })); }
        static IEnumerable<CodeInstruction> Around(IEnumerable<CodeInstruction> code, System.Reflection.MethodInfo step, System.Reflection.MethodInfo mine) { foreach (var c in code) { if (step != null && c.Calls(step)) { c.opcode = OpCodes.Call; c.operand = mine; } yield return c; } }
        // the whole planet: its steps, and afterwards what mods do with a finished planet
        [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.GenerateWorld))]
        static class Patch_World { static void Prefix(float __0) => now = new Run { from = Stopwatch.GetTimestamp(), outer = now, what = $"planet {__0 * 100:0}%" }; static void Finalizer() => Write(""); }
        [HarmonyPatch(typeof(World), nameof(World.FinalizeInit))]
        static class Patch_Finish { static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp(); static void Finalizer(long __state) => now?.steps.Add(("what mods do afterwards", Since(__state))); }
    }
}
