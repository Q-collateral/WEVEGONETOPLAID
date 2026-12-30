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

        [ThreadStatic] static long before; public static void PreviewStarts() => before = Stopwatch.GetTimestamp(); public static void PreviewEnds() => before = 0;
        internal static void Begin(Map m) { bool small = ModCompat.Preview; now = new Run { from = Stopwatch.GetTimestamp(), outer = now, what = (small ? "preview" : "map") + (m == null ? "" : $" {m.Size.x} x {m.Size.z}" + (m.Size.y > 1 ? $" x {m.Size.y}" : "") + Place(m)) + (Making.Off && !small || !PlaidMod.Settings.speedMaking ? ", without this mod's parts" : "") }; if (small && before != 0) { long t = now.from; now.steps.Add(("setting up", (t - before) * 1000.0 / Stopwatch.Frequency)); now.from = before; before = 0; } }
        static string Place(Map m) { try { return ", " + (m.Biome?.defName ?? "?") + ", " + m.TileInfo.hilliness; } catch { return ""; } }
        internal static void End() { bool map = now != null && !now.what.StartsWith("preview"); Write(PreviewRows.Note()); if (map) try { foreach (var x in new[] { RocksFast.Report(), SkyFloors.Report(), Buried.Report(), EmptyTiles.Report(), TileNumbers.Report(), SparseTiles.Report() }) if (x != "") Line("    since the game was started: " + x.TrimStart(';', ' ')); } catch { } }
        static void Write(string more)
        {
            var r = now; if (r == null) return; now = r.outer; double all = Since(r.from); Last = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {r.what}: {all / 1000:0.00} s; " + string.Join(", ", r.steps.GroupBy(s => s.name).Select(g => (g.Key, ms: g.Sum(s => s.ms))).Where(s => s.ms >= Math.Max(1, all / 200)).OrderByDescending(s => s.ms).Take(18).Select(s => $"{s.Key} {s.ms / 1000:0.00}")) + more;
            if (failed) return; try { lock (gate) { var p = PathOf; if (File.Exists(p) && new FileInfo(p).Length > 2000000) File.Delete(p); File.AppendAllText(p, Last + Environment.NewLine); } } catch (Exception e) { failed = true; Log.Warning("[Gone to Plaid] MapTimes.txt: " + e.Message); }
        }
        // something that isn't a step of the game's: As above, So below II furnishes its other floors after the last step
        internal static void Also(string name, double ms) { if (now != null) now.steps.Add((name, ms)); }
        internal static (int, long) Mark() => (now?.steps.Count ?? -1, Stopwatch.GetTimestamp());
        internal static void Since(string name, (int n, long t) from) { var r = now; if (r == null || from.n < 0) return; double ms = Since(from.t); for (int i = from.n; i < r.steps.Count; i++) ms -= r.steps[i].ms; r.steps.Add((name, ms)); }
        public static void Step(GenStep s, Map m, GenStepParams p)
        {
            if (PreviewGone.Over()) return; var r = now; bool rows = PreviewRows.Start(s, 0); if (r == null) { try { Do(s, m, p); } catch when (PreviewGone.Over()) { } finally { if (rows) PreviewRows.Stop(); } return; } int n = r.steps.Count; long t = Stopwatch.GetTimestamp();
            try { Do(s, m, p); } catch when (PreviewGone.Over()) { } finally { double ms = Since(t); if (rows) PreviewRows.Stop(); for (int i = n; i < r.steps.Count; i++) ms -= r.steps[i].ms; r.steps.Add((s.def?.defName ?? s.GetType().Name, ms)); }
        }
        // (another mod may have put a function of its own around each step or feature: that one is asked then)
        static Action<GenStep, Map, GenStepParams> around; static readonly Action<TileMutatorWorker, Map>[] aroundOf = new Action<TileMutatorWorker, Map>[2]; static void Do(GenStep s, Map m, GenStepParams p) { if (around != null) around(s, m, p); else s.Generate(m, p); }
        public static void AfterHeight(TileMutatorWorker w, Map m) => Feature(w, m, 4); public static void AfterGround(TileMutatorWorker w, Map m) => Feature(w, m, 3);
        static void Feature(TileMutatorWorker w, Map m, int kind)
        {
            var r = now; bool rows = PreviewRows.Start(w, kind); long t = Stopwatch.GetTimestamp(); var other = aroundOf[kind - 3];
            try { if (other != null) other(w, m); else if (kind == 3) w.GeneratePostTerrain(m); else w.GeneratePostElevationFertility(m); } finally { if (rows) PreviewRows.Stop(); double ms = Since(t); if (r != null && ms >= 0.2) r.steps.Add((w.def?.defName ?? w.GetType().Name, ms)); }
        }
        public static void Step(WorldGenStep s, string seed, PlanetLayer layer) { var r = now; if (r == null) { s.GenerateFresh(seed, layer); return; } long t = Stopwatch.GetTimestamp(); try { s.GenerateFresh(seed, layer); } finally { r.steps.Add((s.def?.defName ?? s.GetType().Name, Since(t))); } }

        // ---------------- loading a save: the same, in one line for each load, with what the quicker ways did under it ----------------
        static Run load;
        internal static void LoadBegins(string file) { SaveText.Zero(); SaveCells.Zero(); LoadMap.Zero(); string mb = ""; try { mb = " (" + (new FileInfo(GenFilePaths.FilePathForSavedGame(file)).Length >> 20).ToString("N0") + " MB)"; } catch { } now = load = new Run { from = Stopwatch.GetTimestamp(), outer = null, what = "save loaded" + mb }; }
        internal static void LoadEnds(bool well)
        {
            var r = load; load = null; now = null; if (r == null) return; if (!well) { r.what += ", STOPPED"; Finish(); return; } long t = Stopwatch.GetTimestamp(); LongEventHandler.ExecuteWhenFinished(() => { r.steps.Add(("what waits for the end", Since(t))); long t2 = Stopwatch.GetTimestamp(); try { if (PlaidMod.Settings.trimMemoryAfterMapGen) MemoryTrim.Trim(Verse.Find.Maps?.Any(MemoryTrim.Big) == true); } catch { } if (Since(t2) > 50) r.steps.Add(("memory given back", Since(t2))); Finish(); });
            void Finish() { var before = now; now = r; r.outer = before; try { var m = Current.Game?.CurrentMap; if (m != null) r.what += $", map {m.Size.x} x {m.Size.z}, {m.listerThings.AllThings.Count:N0} things"; } catch { } Write(""); foreach (var x in new[] { SaveText.Report(), SaveCells.Report(), LoadMap.Report() }) if (x != "") Line("    " + x); }
        }
        internal static void Line(string s) { if (failed) return; try { lock (gate) File.AppendAllText(PathOf, s + Environment.NewLine); } catch { failed = true; } }
        // what other mods do with a finished map, each by itself
        public static void Ready(MapComponent c) { var from = Mark(); try { c.FinalizeInit(); } finally { Part(c, from); } } public static void Made(MapComponent c) { var from = Mark(); try { c.MapGenerated(); } finally { Part(c, from); } }
        static void Part(MapComponent c, (int, long) from) { if (now != null && Since(from.Item2) >= 20) Since(c.GetType().Name, from); }
        [HarmonyPatch(typeof(MapComponentUtility), nameof(MapComponentUtility.FinalizeInit))]
        static class Patch_Parts { static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Around(code, AccessTools.Method(typeof(MapComponent), nameof(MapComponent.FinalizeInit)), AccessTools.Method(typeof(MapTimes), nameof(Ready))); }
        [HarmonyPatch(typeof(MapComponentUtility), nameof(MapComponentUtility.MapGenerated))]
        static class Patch_PartsMade { static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Around(code, AccessTools.Method(typeof(MapComponent), nameof(MapComponent.MapGenerated)), AccessTools.Method(typeof(MapTimes), nameof(Made))); }

        // the call of a step, with a clock around it
        [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateContentsIntoMap))]
        static class Patch_Map
        {
            [HarmonyPriority(Priority.Last)]
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var step = AccessTools.Method(typeof(GenStep), nameof(GenStep.Generate)); var mine = AccessTools.Method(typeof(MapTimes), nameof(Step), new[] { typeof(GenStep), typeof(Map), typeof(GenStepParams) }); around = null;
                foreach (var c in code) { if (c.Calls(step)) { c.opcode = OpCodes.Call; c.operand = mine; } else if (Theirs(c, typeof(GenStep), typeof(Map), typeof(GenStepParams)) is System.Reflection.MethodInfo g && g != mine) { around = (Action<GenStep, Map, GenStepParams>)g.CreateDelegate(typeof(Action<GenStep, Map, GenStepParams>)); c.operand = mine; } yield return c; }
            }
        }
        static System.Reflection.MethodInfo Theirs(CodeInstruction c, params Type[] takes) => c.opcode == OpCodes.Call && c.operand is System.Reflection.MethodInfo g && g.IsStatic && g.ReturnType == typeof(void) && g.GetParameters().Select(p => p.ParameterType).SequenceEqual(takes) ? g : null;
        [HarmonyPatch(typeof(GenStep_MutatorPostElevationFertility), nameof(GenStep.Generate))]
        static class Patch_Height { [HarmonyPriority(Priority.Last)] static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Features(code, nameof(TileMutatorWorker.GeneratePostElevationFertility), nameof(AfterHeight), 1); }
        [HarmonyPatch(typeof(GenStep_MutatorPostTerrain), nameof(GenStep.Generate))]
        static class Patch_Ground { [HarmonyPriority(Priority.Last)] static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Features(code, nameof(TileMutatorWorker.GeneratePostTerrain), nameof(AfterGround), 0); }
        static IEnumerable<CodeInstruction> Features(IEnumerable<CodeInstruction> code, string name, string mineName, int at)
        {
            var game = AccessTools.Method(typeof(TileMutatorWorker), name); var mine = AccessTools.Method(typeof(MapTimes), mineName); aroundOf[at] = null;
            foreach (var c in code) { if (c.Calls(game)) { c.opcode = OpCodes.Call; c.operand = mine; } else if (Theirs(c, typeof(TileMutatorWorker), typeof(Map)) is System.Reflection.MethodInfo g && g != mine) { aroundOf[at] = (Action<TileMutatorWorker, Map>)g.CreateDelegate(typeof(Action<TileMutatorWorker, Map>)); c.operand = mine; } yield return c; }
        }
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
