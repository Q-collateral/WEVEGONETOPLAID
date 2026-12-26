using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Profile;

namespace GoneToPlaid.Benchmark
{
    // Patch classes only needed while benchmarking (timing every map and world step): made when the first benchmark
    // starts rather than at every game start, which saves part of a second of startup.
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class BenchOnlyAttribute : Attribute { }

    // A benchmark that isn't a colony run: driven one frame at a time from Bench.Frame; Frame returns true when done.
    internal interface IBenchJob
    {
        bool Frame();
        void Abort(string why);
    }

    // Time spent in named game methods while a world, save or load benchmark runs: what each of those is made of.
    // Each method counts only its outermost call; methods inside each other are each counted on their own, so the
    // list overlaps (a total and its parts both appear).
    public static class PhaseTimes
    {
        public static volatile bool On;
        [ThreadStatic] static Dictionary<MethodBase, int> depth;
        static readonly Dictionary<string, double> ms = new Dictionary<string, double>();
        static readonly Dictionary<string, int> calls = new Dictionary<string, int>();
        static readonly object L = new object();
        static readonly Dictionary<MethodBase, string> names = new Dictionary<MethodBase, string>();
        public static readonly List<string> missing = new List<string>();

        public static void Reset() { lock (L) { ms.Clear(); calls.Clear(); } }
        public static Dictionary<string, double> Snapshot() { lock (L) return new Dictionary<string, double>(ms); }
        public static Dictionary<string, int> Calls() { lock (L) return new Dictionary<string, int>(calls); }
        internal static void Add(string name, double t) { lock (L) { ms.TryGetValue(name, out var v); ms[name] = v + t; calls.TryGetValue(name, out var c); calls[name] = c + 1; } }

        // (type, method, name in the report)
        static readonly (Type, string, string)[] Named =
        {
            (typeof(WorldGenerator), "GenerateWorld", "world: all of world generation"),
            (typeof(WorldGenerator), "GeneratePlanetLayer", "world: the generation steps of each layer"),
            (typeof(WorldGrid), "StandardizeTileData", "world: tile data standardised"),
            (typeof(World), "FinalizeInit", "world: finalize (path costs, components)"),
            (typeof(WorldPathGrid), "RecalculateAllLayersPathCosts", "world: path costs"),
            (typeof(Scenario), "PostWorldGenerate", "world: scenario after generation"),
            (typeof(WorldRenderer), "RegenerateAllLayersNow", "world drawing: all layers"),
            (typeof(MemoryUtility), "UnloadUnusedUnityAssets", "unloading unused assets"),
            (typeof(SavedGameLoaderNow), "LoadGameFromSaveFileNow", "load: everything after the scene change"),
            (typeof(ScribeLoader), "InitLoading", "load: reading and parsing the file"),
            (typeof(Game), "LoadGame", "load: building the game from the file (all)"),
            (typeof(Game), "ExposeSmallComponents", "load/save: small game parts"),
            (typeof(World), "ExposeData", "load/save: the world"),
            (typeof(WorldGrid), "ExposeData", "load/save: the world grid"),
            (typeof(Map), "ExposeData", "load/save: the maps"),
            (typeof(ScribeLoader), "FinalizeLoading", "load: cross references and post-load (all)"),
            (typeof(CrossRefHandler), "ResolveAllCrossReferences", "load: cross references"),
            (typeof(PostLoadIniter), "DoAllPostLoadInits", "load: post-load inits"),
            (typeof(Map), "FinalizeLoading", "load: map finalize loading"),
            (typeof(MapParent), "FinalizeLoading", "load: map parent finalize loading"),
            (typeof(Game), "FinalizeInit", "load: game finalize init"),
            (typeof(Map), "FinalizeInit", "map finalize init"),
            (typeof(MapDrawer), "RegenerateEverythingNow", "map drawing: all sections"),
            (typeof(Game), "ClearCaches", "clearing the game's caches"),
            (typeof(GameDataSaveLoader), "SaveGame", "save: all"),
            (typeof(ScribeSaver), "InitSaving", "save: opening the file"),
            (typeof(ScribeSaver), "FinalizeSaving", "save: writing out and closing the file"),
        };

        [HarmonyPatch, BenchOnly]
        static class Patch_Named
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (var (t, m, name) in Named)
                {
                    MethodInfo mi = null;
                    try { mi = AccessTools.DeclaredMethod(t, m); } catch { }
                    if (mi == null || mi.GetMethodBody() == null) { missing.Add(t.Name + "." + m); continue; }
                    if (names.ContainsKey(mi)) continue;
                    names[mi] = name;
                    yield return mi;
                }
            }
            static void Prefix(MethodBase __originalMethod, out long __state) => __state = Enter(__originalMethod);
            static Exception Finalizer(MethodBase __originalMethod, long __state, Exception __exception)
            {
                Exit(__originalMethod, __state, () => names.TryGetValue(__originalMethod, out var n) ? n : __originalMethod.Name);
                return __exception;
            }
        }

        // 0: not counted; -1: inside an outer call of the same method; else the start time
        internal static long Enter(MethodBase m)
        {
            if (!On) return 0;
            var d = depth ??= new Dictionary<MethodBase, int>();
            d.TryGetValue(m, out int n); d[m] = n + 1;
            return n == 0 ? Stopwatch.GetTimestamp() : -1;
        }
        internal static void Exit(MethodBase m, long state, Func<string> name)
        {
            if (state == 0) return;
            var d = depth;
            if (d != null && d.TryGetValue(m, out int n)) { if (n <= 1) d.Remove(m); else d[m] = n - 1; }
            if (state > 0) Add(name(), (Stopwatch.GetTimestamp() - state) * 1000.0 / Stopwatch.Frequency);
        }

        // Each world generation step, by its def.
        [HarmonyPatch, BenchOnly]
        static class Patch_WorldSteps
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var seen = new HashSet<MethodBase>();
                foreach (var t in new[] { typeof(WorldGenStep) }.Concat(typeof(WorldGenStep).AllSubclassesNonAbstract()))
                {
                    MethodInfo m = null;
                    try { m = AccessTools.DeclaredMethod(t, "GenerateFresh", new[] { typeof(string), typeof(PlanetLayer) }); } catch { }
                    if (m != null && m.GetMethodBody() != null && seen.Add(m)) yield return m;
                }
            }
            static void Prefix(MethodBase __originalMethod, out long __state) => __state = Enter(__originalMethod);
            static Exception Finalizer(WorldGenStep __instance, MethodBase __originalMethod, long __state, Exception __exception)
            {
                Exit(__originalMethod, __state, () => "world step: " + (__instance?.def?.defName ?? __instance?.GetType().Name ?? "?"));
                return __exception;
            }
        }

        // The game setup steps that run before the world's layers (factions, world pawns and the like).
        [HarmonyPatch, BenchOnly]
        static class Patch_SetupSteps
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var seen = new HashSet<MethodBase>();
                foreach (var t in new[] { typeof(GameSetupStep) }.Concat(typeof(GameSetupStep).AllSubclassesNonAbstract()))
                {
                    MethodInfo m = null;
                    try { m = AccessTools.DeclaredMethod(t, "GenerateFresh", Type.EmptyTypes); } catch { }
                    if (m != null && m.GetMethodBody() != null && seen.Add(m)) yield return m;
                }
            }
            static void Prefix(MethodBase __originalMethod, out long __state) => __state = Enter(__originalMethod);
            static Exception Finalizer(GameSetupStep __instance, MethodBase __originalMethod, long __state, Exception __exception)
            {
                Exit(__originalMethod, __state, () => "world setup: " + (__instance?.GetType().Name ?? "?"));
                return __exception;
            }
        }

        // Each world draw layer, by its class.
        [HarmonyPatch(typeof(WorldDrawLayerBase), nameof(WorldDrawLayerBase.RegenerateNow)), BenchOnly]
        static class Patch_WorldLayers
        {
            static void Prefix(MethodBase __originalMethod, out long __state) => __state = Enter(__originalMethod);
            static Exception Finalizer(WorldDrawLayerBase __instance, MethodBase __originalMethod, long __state, Exception __exception)
            {
                Exit(__originalMethod, __state, () => "world layer: " + (__instance?.GetType().Name ?? "?"));
                return __exception;
            }
        }

        public static string Top(Dictionary<string, double> d, string prefix, int n) =>
            string.Join(", ", d.Where(k => prefix == null || k.Key.StartsWith(prefix)).OrderByDescending(k => k.Value).Take(n).Select(k => (prefix != null ? k.Key.Substring(prefix.Length) : k.Key) + " " + (k.Value / 1000).ToString("0.00") + " s"));
    }

    // Shared bits of the world and load benchmarks.
    static class JobUtil
    {
        internal static double Median(IEnumerable<double> xs) { var l = xs.OrderBy(x => x).ToList(); if (l.Count == 0) return double.NaN; return l.Count % 2 == 1 ? l[l.Count / 2] : (l[l.Count / 2 - 1] + l[l.Count / 2]) / 2; }
        internal static string Change(double a, double b)
        {
            if (double.IsNaN(a) || double.IsNaN(b) || a == 0) return "";
            double c = (b - a) / a * 100;
            return Math.Abs(c) < 1 ? "about the same" : (c < 0 ? "faster" : "slower") + $" by {Math.Abs(c):0}%";
        }
        internal static void CleanMemory()
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
        }
        static int g0, g1, g2; static TimeSpan paused;
        // collections counted from here on (GcCounts tells how many since)
        internal static void MarkGc()
        {
            g0 = GC.CollectionCount(0); g1 = GC.CollectionCount(1); g2 = GC.CollectionCount(2);
            try { paused = GC.GetTotalPauseDuration(); } catch { paused = TimeSpan.Zero; }
        }
        internal static double GcPausedMs() { try { return (GC.GetTotalPauseDuration() - paused).TotalMilliseconds; } catch { return 0; } }
        internal static string GcCounts()
        {
            int a = GC.CollectionCount(0) - g0, b = GC.CollectionCount(1) - g1, c = GC.CollectionCount(2) - g2;
            double ms = 0; try { ms = (GC.GetTotalPauseDuration() - paused).TotalMilliseconds; } catch { }
            // a gen-2 collection also counts as gen 1 and gen 0, a gen-1 one as gen 0
            return $"{a - b} young, {b - c} middle, {c} full, {ms:N0} ms paused";
        }
        internal static bool AtMenu() => Current.ProgramState == ProgramState.Entry && Current.Game == null && !LongEventHandler.ShouldWaitForEvent;
        internal static List<bool> Plan(string how, int each)
        {
            var l = new List<bool>();
            if (how == "on" || how == "off") { for (int i = 0; i < each; i++) l.Add(how == "on"); }
            else for (int i = 0; i < each; i++) { l.Add(false); l.Add(true); }
            return l;
        }
        internal static string Rows(List<(bool on, Dictionary<string, double> d)> runs, int n)
        {
            var off = runs.Where(r => !r.on).ToList(); var on = runs.Where(r => r.on).ToList();
            var keys = runs.SelectMany(r => r.d.Keys).Distinct()
                .Select(k => (k, a: Median(off.Select(r => r.d.TryGetValue(k, out var v) ? v : 0)), b: Median(on.Select(r => r.d.TryGetValue(k, out var v) ? v : 0))))
                .OrderByDescending(x => double.IsNaN(x.a) ? x.b : x.a).Take(n).ToList();
            var sb = new StringBuilder();
            foreach (var (k, a, b) in keys)
            {
                string A = double.IsNaN(a) ? "" : (a / 1000).ToString("0.00") + " s", B = double.IsNaN(b) ? "" : (b / 1000).ToString("0.00") + " s";
                sb.AppendLine($"    {k,-58} off {A,9}   on {B,9}   {Change(a, b)}");
            }
            return sb.ToString();
        }
    }

    // World generation at the planet coverage asked for (100% by default), with the optimizations off and on: the same
    // seed and settings every time; times each generation step and the drawing of the world that follows, as the
    // game's own "create world" page does it (generate on the loading thread, then draw every layer).
    internal sealed class WorldBench : IBenchJob
    {
        readonly List<bool> plan; readonly float coverage; int index = -1;
        enum St { Next, Generating, Leaving }
        St st = St.Next;
        readonly Stopwatch clock = new Stopwatch(), menuWait = new Stopwatch();
        double genS, drawS, unloadS; bool done; string fingerprint = "", recording = "";
        readonly List<(bool on, double gen, double draw, double total, string fp, Dictionary<string, double> d)> results = new List<(bool, double, double, double, string, Dictionary<string, double>)>();
        static PlaidSettings S => PlaidMod.Settings;

        // "world sched": every run with the optimizations on, the terrain noise worked out by each kind of threads in
        // turn (.NET's pool, the mod's own on any core, the mod's own on performance cores)
        readonly bool sched; readonly List<int> modes = new List<int>(); readonly int savedThreads;
        readonly List<(int mode, double gen, double noise, string fp)> schedResults = new List<(int, double, double, string)>();

        internal WorldBench(string how, float coverage)
        {
            this.coverage = Mathf.Clamp(coverage, 0.05f, 1f);
            sched = how == "sched"; savedThreads = S.worldNoiseThreads;
            if (sched) { plan = new List<bool>(); for (int i = 0; i < Math.Max(1, S.benchRunsEach); i++) for (int m = 0; m < 4; m++) { plan.Add(true); modes.Add(m); } }
            else plan = JobUtil.Plan(how, Math.Max(1, S.benchRunsEach));
            File.AppendAllText(Bench.ReportPath, "\n==================== World generation benchmark " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + ": " + plan.Count + " runs ("
                + string.Join(", ", plan.Select(o => o ? "ON" : "OFF")) + "), seed \"" + S.benchSeed + "\", planet coverage " + (this.coverage * 100).ToString("0") + "%"
                + (S.benchRecord ? ", recording to " + Recorder.Folder() : "") + (PhaseTimes.missing.Count > 0 ? "; not timed (not found): " + string.Join(", ", PhaseTimes.missing) : "") + "\n");
        }

        string Label => $"world {index + 1} of {plan.Count} ({(plan[index] ? "ON" : "OFF")}, {coverage * 100:0}%)";

        public bool Frame()
        {
            switch (st)
            {
                case St.Next:
                    index++;
                    if (index >= plan.Count) { Finish(); return true; }
                    Optimizations.Set(plan[index]);
                    if (sched) S.worldNoiseThreads = modes[index];
                    JobUtil.CleanMemory();
                    PhaseTimes.Reset(); PhaseTimes.On = true;
                    done = false; genS = drawS = unloadS = 0; fingerprint = ""; recording = ""; WorldTerrainNoiseAhead.lastMs = 0;
                    if (S.benchRecord) Recorder.Start("world" + (index + 1) + "-" + (plan[index] ? "on" : "off"));
                    Bench.SetStatus(Label + ": generating");
                    clock.Restart();
                    Generate();
                    st = St.Generating;
                    return false;
                case St.Generating:
                    if (!done) { Bench.SetStatus(Label + ": " + (genS == 0 ? "generating" : "drawing") + " " + clock.Elapsed.TotalSeconds.ToString("0") + " s"); return false; }
                    PhaseTimes.On = false;
                    if (Recorder.Recording) { var f = Recorder.Stop(); if (f != null) recording = Path.GetFileName(f); }
                    var d = PhaseTimes.Snapshot();
                    double total = clock.Elapsed.TotalSeconds;
                    results.Add((plan[index], genS, drawS, total, fingerprint, d));
                    if (sched) schedResults.Add((modes[index], genS, WorldTerrainNoiseAhead.lastMs, fingerprint));
                    File.AppendAllText(Bench.ReportPath, $"World run {index + 1} {DateTime.Now:HH:mm} optimizations {(plan[index] ? "ON " : "OFF")}: generating {genS:0.00} s, unloading assets {unloadS:0.00} s, drawing {drawS:0.00} s, all {total:0.00} s\n"
                        + "    world: " + fingerprint + "\n"
                        + "    slowest steps: " + PhaseTimes.Top(d, "world step: ", 10) + "\n"
                        + (plan[index] ? "    terrain noise: " + WorldTerrainNoiseAhead.last + "\n" : "")
                        + "    setup steps: " + PhaseTimes.Top(d, "world setup: ", 6) + "\n"
                        + "    slowest layers to draw: " + PhaseTimes.Top(d, "world layer: ", 8) + "\n"
                        + (recording.Length > 0 ? "    recording: " + recording + "\n" : ""));
                    Bench.SetStatus(Label + ": back to the main menu");
                    GenScene.GoToMainMenu();
                    st = St.Leaving; menuWait.Restart();
                    return false;
                case St.Leaving:
                    if (!JobUtil.AtMenu()) { menuWait.Restart(); return false; }
                    if (menuWait.Elapsed.TotalSeconds < 3) return false;
                    st = St.Next;
                    return false;
            }
            return false;
        }

        void Generate()
        {
            string seed = S.benchSeed; float cov = coverage;
            LongEventHandler.QueueLongEvent(() =>
            {
                Current.ProgramState = ProgramState.Entry;
                Game.ClearCaches();
                Current.Game = new Game();
                Current.Game.InitData = new GameInitData();
                Current.Game.Scenario = ScenarioDefOf.Crashlanded.scenario;
                Find.Scenario.PreConfigure();
                Current.Game.storyteller = new Storyteller(StorytellerDefOf.Cassandra, DifficultyDefOf.Rough);
                Find.GameInitData.ResetWorldRelatedMapInitData();
                var w = Stopwatch.StartNew();
                Current.Game.World = WorldGenerator.GenerateWorld(cov, seed, OverallRainfall.Normal, OverallTemperature.Normal, OverallPopulation.Normal, LandmarkDensity.Normal, null, 0.05f);
                genS = w.Elapsed.TotalSeconds;
                LongEventHandler.ExecuteWhenFinished(() =>
                {
                    // what the "create world" page does next, on the main thread
                    try
                    {
                        var u = Stopwatch.StartNew();
                        MemoryUtility.UnloadUnusedUnityAssets();
                        unloadS = u.Elapsed.TotalSeconds;
                        var r = Stopwatch.StartNew();
                        Find.World.renderer.RegenerateAllLayersNow();
                        drawS = r.Elapsed.TotalSeconds;
                        fingerprint = Fingerprint();
                    }
                    catch (Exception e) { Log.Error("[Gone to Plaid] World benchmark, drawing: " + e); fingerprint = "drawing failed: " + e.Message; }
                    done = true;
                });
            }, "GeneratingWorld", true, e => { Log.Error("[Gone to Plaid] World benchmark, generating: " + e); fingerprint = "generation failed: " + e.Message; done = true; });
        }

        // enough to tell whether two runs made the same world
        internal static string Fingerprint()
        {
            try
            {
                var grid = Find.WorldGrid; var layer = grid.Surface;
                int n = layer.TilesCount, rivers = 0, roads = 0, hills = 0; long biomeHash = 17;
                for (int i = 0; i < n; i++)
                {
                    var tile = grid[new PlanetTile(i, layer)];
                    if (tile == null) continue;
                    biomeHash = biomeHash * 31 + (tile.PrimaryBiome?.shortHash ?? 0) + (int)tile.hilliness * 7 + (int)(tile.elevation);
                    if (tile is SurfaceTile st) { if (st.Rivers != null && st.Rivers.Count > 0) rivers++; if (st.Roads != null && st.Roads.Count > 0) roads++; }
                    if (tile.hilliness >= Hilliness.LargeHills) hills++;
                }
                return $"{n:N0} surface tiles, {grid.PlanetLayers.Count} layers, {rivers:N0} river tiles, {roads:N0} road tiles, {hills:N0} large-hill or mountain tiles, "
                    + $"{Find.WorldObjects.AllWorldObjects.Count:N0} world objects ({Find.WorldObjects.Settlements.Count:N0} settlements), {Find.FactionManager.AllFactionsListForReading.Count} factions, "
                    + $"{Find.WorldPawns.AllPawnsAliveOrDead.Count():N0} world pawns, tile hash {(uint)biomeHash:X8}";
            }
            catch (Exception e) { return "fingerprint failed: " + e.Message; }
        }

        void Finish()
        {
            PhaseTimes.On = false;
            Optimizations.Set(PlaidMod.Settings.optimizationsOn);
            S.worldNoiseThreads = savedThreads;
            if (sched)
            {
                var sb2 = new StringBuilder();
                sb2.AppendLine($"WORLD THREADS RESULT ({coverage * 100:0}% planet, optimizations on, middle value of {Math.Max(1, S.benchRunsEach)} runs each):");
                for (int m = 0; m < 4; m++)
                {
                    var r = schedResults.Where(x => x.mode == m).ToList();
                    if (r.Count == 0) continue;
                    sb2.AppendLine($"  {WorldTerrainNoiseAhead.ThreadsName(m),-42} terrain noise {JobUtil.Median(r.Select(x => x.noise)),6:0} ms (each run: {string.Join(", ", r.Select(x => x.noise.ToString("0")))}), generating the world {JobUtil.Median(r.Select(x => x.gen)):0.00} s");
                }
                var f2 = schedResults.Select(x => x.fp).Distinct().ToList();
                sb2.AppendLine(f2.Count == 1 ? "  Every run made the same world: " + f2[0] : "  The worlds were NOT all the same:\n    " + string.Join("\n    ", f2));
                sb2.AppendLine("  " + WorkScheduler.Describe());
                sb2.AppendLine("  " + WorkScheduler.DescribeAuto());
                File.AppendAllText(Bench.ReportPath, sb2.ToString());
                Bench.SetSummary(sb2.ToString(), "world threads");
                return;
            }
            var off = results.Where(r => !r.on).ToList(); var on = results.Where(r => r.on).ToList();
            var sb = new StringBuilder();
            sb.AppendLine($"WORLD RESULT ({coverage * 100:0}% planet, middle value of {off.Count} off and {on.Count} on runs):");
            void Row(string what, Func<(bool on, double gen, double draw, double total, string fp, Dictionary<string, double> d), double> f)
            {
                double a = JobUtil.Median(off.Select(f)), b = JobUtil.Median(on.Select(f));
                sb.AppendLine($"  {what,-34} off {(double.IsNaN(a) ? "" : a.ToString("0.00") + " s"),9}   on {(double.IsNaN(b) ? "" : b.ToString("0.00") + " s"),9}   {JobUtil.Change(a, b)}");
            }
            Row("generating the world", r => r.gen);
            Row("drawing the world", r => r.draw);
            Row("all, to the tile picker", r => r.total);
            var fps = results.Select(r => r.fp).Distinct().ToList();
            sb.AppendLine(fps.Count == 1 ? "  Every run made the same world: " + fps[0] : "  The worlds were NOT all the same:\n    " + string.Join("\n    ", fps));
            sb.AppendLine("  Where the time goes (each outermost call; totals and their parts both listed):");
            sb.Append(JobUtil.Rows(results.Select(r => (r.on, r.d)).ToList(), 30));
            File.AppendAllText(Bench.ReportPath, sb.ToString());
            Bench.SetSummary(sb.ToString(), "world generation");
        }

        public void Abort(string why)
        {
            PeakMemory.Stop();
            PhaseTimes.On = false;
            if (Recorder.Recording) Recorder.Stop();
            File.AppendAllText(Bench.ReportPath, "World benchmark stopped: " + why + "\n");
            Optimizations.Set(PlaidMod.Settings.optimizationsOn);
            S.worldNoiseThreads = savedThreads;
        }
    }

    // Loading a save with the optimizations off and on, as the Load button does it: from the click to the colony on
    // screen, with each stage of loading timed. Nothing is written to the save: autosaves are off while benchmarks run,
    // and the game only saves on its own when leaving a permadeath colony, which the benchmark's save isn't.
    internal sealed class LoadBench : IBenchJob
    {
        public const string DefaultSave = "Plaid Benchmark - Large colony";
        readonly List<bool> plan; readonly string save; int index = -1;
        // "load gc <MB>": every run with the optimizations on; "off" runs load as usual, "on" runs with no collections
        // while loading (up to that many MB)
        readonly int gcMb;
        // garbage collector test: 0 = collections as usual, 1 = no collections while loading, 2 = the same and then one
        // full collection as soon as loading is over (so its cost is counted before play, not hidden in the first seconds)
        readonly List<int> cfg;
        static readonly string[] CfgName = { "NORMAL", "WINDOW", "WINDOW+CLEANUP" };
        long liveBefore, committedAfter; string loadedFp;
        double loadGcMs, playGcMs, playSlowestMs; int playFrames, playSlowFrames; string loadGc = "", playGc = "";
        const double PlaySeconds = 20;
        readonly List<(int cfg, double playable, double frames, double loadGcMs, double playGcMs, double slowest, int slow, long committed, long peakLoad, long peakAll, long peakHeap)> gcResults = new List<(int, double, double, double, double, double, int, long, long, long, long)>();
        long peakLoadPriv, peakLoadWs, peakLoadHeap;
        enum St { Next, Loading, Frames, Play, Leaving }
        St st = St.Next;
        readonly Stopwatch clock = new Stopwatch(), menuWait = new Stopwatch();
        double playableS, firstFramesS, slowestFrameMs; int frames; long mb; string recording = "";
        int errors0;
        readonly List<(bool on, double playable, double frames, double slowest, Dictionary<string, double> d, string fp)> results = new List<(bool, double, double, double, Dictionary<string, double>, string)>();
        static PlaidSettings S => PlaidMod.Settings;

        public static bool Exists(string name) => File.Exists(GenFilePaths.FilePathForSavedGame(name));

        internal LoadBench(string how, string saveName, int gcMb = 0)
        {
            save = string.IsNullOrWhiteSpace(saveName) ? DefaultSave : saveName.Trim();
            this.gcMb = gcMb;
            if (gcMb > 0)
            {
                cfg = new List<int>();
                for (int i = 0; i < Math.Max(1, S.benchRunsEach); i++) { cfg.Add(0); cfg.Add(1); cfg.Add(2); }
                plan = cfg.Select(c => c != 0).ToList();
            }
            else plan = JobUtil.Plan(how, Math.Max(1, S.benchRunsEach));
            var fi = new FileInfo(GenFilePaths.FilePathForSavedGame(save));
            mb = fi.Exists ? fi.Length >> 20 : 0;
            File.AppendAllText(Bench.ReportPath, "\n==================== Save loading benchmark " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + (gcMb > 0 ? " (garbage collector test, optimizations on in every run: NORMAL = collections as usual, WINDOW = no collections while loading, up to " + gcMb.ToString("N0") + " MB, WINDOW+CLEANUP = the same and one full collection when loading is over)" : "") + ": " + plan.Count + " runs ("
                + string.Join(", ", cfg != null ? cfg.Select(c => CfgName[c]) : plan.Select(o => o ? "ON" : "OFF")) + "), save \"" + save + "\" (" + mb.ToString("N0") + " MB)"
                + (S.benchRecord ? ", recording to " + Recorder.Folder() : "") + "\n");
        }

        string Label => $"load {index + 1} of {plan.Count} ({(cfg != null ? CfgName[cfg[index]] : plan[index] ? "ON" : "OFF")})";

        public bool Frame()
        {
            switch (st)
            {
                case St.Next:
                    index++;
                    if (index >= plan.Count) { Finish(); return true; }
                    if (!Exists(save)) { Abort("the save \"" + save + "\" isn't there"); return true; }
                    if (cfg != null) { Optimizations.Set(true); GcTuning.loadMbOverride = cfg[index] > 0 ? gcMb : 0; GcTuning.loadCleanup = cfg[index] == 2; }
                    else Optimizations.Set(plan[index]);
                    JobUtil.CleanMemory();
                    liveBefore = GC.GetTotalMemory(false) >> 20;
                    JobUtil.MarkGc();
                    PhaseTimes.Reset(); PhaseTimes.On = true;
                    playableS = firstFramesS = slowestFrameMs = 0; frames = 0; recording = "";
                    errors0 = Bench.errorsSeen;
                    if (S.benchRecord) Recorder.Start("load" + (index + 1) + "-" + (plan[index] ? "on" : "off"));
                    Bench.SetStatus(Label + ": loading");
                    PeakMemory.Start();
                    clock.Restart();
                    GameDataSaveLoader.LoadGame(save);
                    st = St.Loading;
                    return false;
                case St.Loading:
                    Bench.SetStatus(Label + ": loading " + clock.Elapsed.TotalSeconds.ToString("0") + " s");
                    if (Current.ProgramState != ProgramState.Playing || LongEventHandler.ShouldWaitForEvent || Find.CurrentMap == null) return false;
                    playableS = clock.Elapsed.TotalSeconds;
                    peakLoadPriv = PeakMemory.PeakPrivMb; peakLoadWs = PeakMemory.PeakWsMb; peakLoadHeap = PeakMemory.PeakHeapMb;
                    loadGc = JobUtil.GcCounts(); loadGcMs = JobUtil.GcPausedMs();
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                    clock.Restart();
                    st = St.Frames;
                    return false;
                case St.Frames:
                    // the first frames draw the map for the first time; count them until the screen has been up 5 s
                    frames++;
                    slowestFrameMs = Math.Max(slowestFrameMs, Time.unscaledDeltaTime * 1000.0);
                    if (frames == 10) firstFramesS = clock.Elapsed.TotalSeconds;
                    if (clock.Elapsed.TotalSeconds < 5 || frames < 10) return false;
                    // the loaded game as it came out of the file, before any of it is played
                    loadedFp = Fingerprint();
                    defCounts.Add(CountByDef());
                    // then 20 s of play at normal speed: a collection put off during loading shows up here
                    JobUtil.MarkGc();
                    playFrames = playSlowFrames = 0; playSlowestMs = 0;
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
                    clock.Restart();
                    st = St.Play;
                    return false;
                case St.Play:
                {
                    if (Find.TickManager.CurTimeSpeed == TimeSpeed.Paused) Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
                    var ws = Find.WindowStack;
                    if (ws != null) for (int i = ws.Windows.Count - 1; i >= 0; i--) if (i < ws.Windows.Count && ws.Windows[i].forcePause) ws.TryRemove(ws.Windows[i], false);
                    if (playFrames++ > 0)
                    {
                        double fms = Time.unscaledDeltaTime * 1000.0;
                        playSlowestMs = Math.Max(playSlowestMs, fms);
                        if (fms > 50) playSlowFrames++;
                    }
                    Bench.SetStatus(Label + ": playing " + clock.Elapsed.TotalSeconds.ToString("0") + " s");
                    if (clock.Elapsed.TotalSeconds < PlaySeconds) return false;
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                    playGc = JobUtil.GcCounts(); playGcMs = JobUtil.GcPausedMs();
                    PhaseTimes.On = false;
                    if (Recorder.Recording) { var f = Recorder.Stop(); if (f != null) recording = Path.GetFileName(f); }
                    try { using var proc = Process.GetCurrentProcess(); committedAfter = proc.PrivateMemorySize64 >> 20; } catch { committedAfter = -1; }
                    PeakMemory.Stop();
                    var d = PhaseTimes.Snapshot();
                    string fp = loadedFp ?? Fingerprint();
                    results.Add((plan[index], playableS, firstFramesS, slowestFrameMs, d, fp));
                    if (cfg != null) gcResults.Add((cfg[index], playableS, firstFramesS, loadGcMs, playGcMs, playSlowestMs, playSlowFrames, committedAfter, peakLoadPriv, PeakMemory.PeakPrivMb, Math.Max(peakLoadHeap, PeakMemory.PeakHeapMb)));
                    File.AppendAllText(Bench.ReportPath, $"Load run {index + 1} {DateTime.Now:HH:mm} {(cfg != null ? CfgName[cfg[index]] : "optimizations " + (plan[index] ? "ON " : "OFF"))}: click to playable {playableS:0.00} s, first 10 frames {firstFramesS:0.00} s (slowest frame {slowestFrameMs:0} ms in the first 5 s), errors {Bench.errorsSeen - errors0}\n"
                        + $"    first {PlaySeconds:0} s of play: slowest frame {playSlowestMs:0} ms, {playSlowFrames} frames over 50 ms of {playFrames}; collections {playGc}\n"
                        + "    loaded: " + fp + "\n"
                        + $"    memory: {liveBefore:N0} MB live at the menu before, {committedAfter:N0} MB committed after; at its highest while loading {peakLoadPriv:N0} MB committed, {peakLoadWs:N0} MB working set, {peakLoadHeap:N0} MB managed heap; over the whole run " + PeakMemory.Describe() + "; collections during the load: " + loadGc + (cfg != null ? "; window: " + GcTuning.lastLoad : "") + "\n"
                        + "    stages: " + PhaseTimes.Top(d, null, 12) + "\n"
                        + (plan[index] ? $"    loading fixes so far: objects made the cached way {ScribeMakeFast.fast:N0} (the game's way {ScribeMakeFast.usual:N0}), IDs read directly {ThingIdFast.fast:N0} (the game's way {ThingIdFast.usual:N0}), section grids written in one go {BaseGeometryFast.sections:N0}, spawn checks with nothing to wipe {WipeCheckFirst.skipped:N0} (something to wipe {WipeCheckFirst.ran:N0})\n" : "")
                        + (recording.Length > 0 ? "    recording: " + recording + "\n" : ""));
                    Bench.SetStatus(Label + ": back to the main menu");
                    GenScene.GoToMainMenu();
                    st = St.Leaving; menuWait.Restart();
                    return false;
                }
                case St.Leaving:
                    if (!JobUtil.AtMenu()) { menuWait.Restart(); return false; }
                    if (menuWait.Elapsed.TotalSeconds < 3) return false;
                    st = St.Next;
                    return false;
            }
            return false;
        }

        // things by kind (and where the extra ones are), so two loads that differ can be told apart
        readonly List<Dictionary<string, int>> defCounts = new List<Dictionary<string, int>>();
        static Dictionary<string, int> CountByDef()
        {
            var d = new Dictionary<string, int>();
            try
            {
                foreach (var m in Find.Maps)
                    foreach (var t in m.listerThings.AllThings)
                    {
                        string k = t.def.defName + (t.Spawned ? "" : " (not spawned)");
                        d.TryGetValue(k, out int n); d[k] = n + 1;
                    }
                d["(tick)"] = Find.TickManager.TicksGame;
            }
            catch { }
            return d;
        }
        string DefDifferences()
        {
            if (defCounts.Count < 2) return "";
            var keys = defCounts.SelectMany(x => x.Keys).Distinct().ToList();
            var diff = keys.Where(k => defCounts.Select(x => x.TryGetValue(k, out int n) ? n : 0).Distinct().Count() > 1).Take(12)
                .Select(k => k + ": " + string.Join("/", defCounts.Select(x => x.TryGetValue(k, out int n) ? n : 0))).ToList();
            return diff.Count == 0 ? "" : "    things by kind that differ (load by load): " + string.Join("; ", diff) + "\n";
        }

        static string Fingerprint()
        {
            try
            {
                var maps = Find.Maps;
                int things = maps.Sum(m => m.listerThings.AllThings.Count), colonists = maps.Sum(m => m.mapPawns.FreeColonistsCount);
                return $"{maps.Count} map(s), {string.Join(", ", maps.Select(m => m.Size.x + "x" + m.Size.z))}, {things:N0} things, {colonists} colonists, "
                    + $"{Find.WorldPawns.AllPawnsAliveOrDead.Count():N0} world pawns, {Find.WorldGrid.Surface.TilesCount:N0} surface tiles, tick {Find.TickManager.TicksGame:N0}";
            }
            catch (Exception e) { return "failed: " + e.Message; }
        }

        void Finish()
        {
            PhaseTimes.On = false;
            GcTuning.loadMbOverride = -1; GcTuning.loadCleanup = false;
            Optimizations.Set(PlaidMod.Settings.optimizationsOn);
            var off = results.Where(r => !r.on).ToList(); var on = results.Where(r => r.on).ToList();
            var sb = new StringBuilder();
            sb.AppendLine($"LOAD RESULT{(gcMb > 0 ? " (garbage collector test: OFF = collections as usual, ON = no collections while loading)" : "")} (\"{save}\", {mb:N0} MB, middle value of {off.Count} off and {on.Count} on runs):");
            void Row(string what, Func<(bool on, double playable, double frames, double slowest, Dictionary<string, double> d, string fp), double> f, string unit, string fmt)
            {
                double a = JobUtil.Median(off.Select(f)), b = JobUtil.Median(on.Select(f));
                sb.AppendLine($"  {what,-34} off {(double.IsNaN(a) ? "" : a.ToString(fmt) + " " + unit),10}   on {(double.IsNaN(b) ? "" : b.ToString(fmt) + " " + unit),10}   {JobUtil.Change(a, b)}");
            }
            Row("click to playable", r => r.playable, "s", "0.00");
            Row("first 10 frames after that", r => r.frames, "s", "0.00");
            Row("slowest frame in the first 5 s", r => r.slowest, "ms", "0");
            if (cfg != null)
            {
                sb.AppendLine($"  Garbage collector test (middle value of each; \"complete\" = click to playable + the first 10 frames (where a put-off collection lands) + collection pauses in the next {PlaySeconds:0} s of play):");
                for (int c = 0; c < 3; c++)
                {
                    var g = gcResults.Where(r => r.cfg == c).ToList();
                    if (g.Count == 0) continue;
                    double pl = JobUtil.Median(g.Select(r => r.playable)), lg = JobUtil.Median(g.Select(r => r.loadGcMs)), pg = JobUtil.Median(g.Select(r => r.playGcMs));
                    sb.AppendLine($"    {CfgName[c],-15} click to playable {pl,6:0.00} s, paused {lg,6:N0} ms while loading, {pg,6:N0} ms in play; complete {JobUtil.Median(g.Select(r => r.playable + r.frames + r.playGcMs / 1000.0)),6:0.00} s; first 10 frames {JobUtil.Median(g.Select(r => r.frames)),5:0.00} s; slowest play frame {JobUtil.Median(g.Select(r => r.slowest)),5:0} ms, frames over 50 ms {JobUtil.Median(g.Select(r => (double)r.slow)),3:0}; {JobUtil.Median(g.Select(r => (double)r.committed)),7:N0} MB committed after, at its highest {JobUtil.Median(g.Select(r => (double)r.peakLoad)),7:N0} MB loading / {JobUtil.Median(g.Select(r => (double)r.peakAll)),7:N0} MB in all (heap {JobUtil.Median(g.Select(r => (double)r.peakHeap)),7:N0} MB)");
                }
            }
            var fps = results.Select(r => r.fp).Distinct().ToList();
            sb.AppendLine(fps.Count == 1 ? "  Every run loaded the same game: " + fps[0] : "  The loaded games were NOT all the same:\n    " + string.Join("\n    ", fps));
            if (fps.Count > 1) sb.Append(DefDifferences());
            sb.AppendLine("  Where the time goes (each outermost call; totals and their parts both listed):");
            sb.Append(JobUtil.Rows(results.Select(r => (r.on, r.d)).ToList(), 24));
            File.AppendAllText(Bench.ReportPath, sb.ToString());
            Bench.SetSummary(sb.ToString(), "save loading");
        }

        public void Abort(string why)
        {
            PeakMemory.Stop();
            PhaseTimes.On = false;
            if (Recorder.Recording) Recorder.Stop();
            GcTuning.loadMbOverride = -1; GcTuning.loadCleanup = false;
            File.AppendAllText(Bench.ReportPath, "Load benchmark stopped: " + why + "\n");
            Optimizations.Set(PlaidMod.Settings.optimizationsOn);
        }
    }

    // Memory over many loads of the same save, to see whether memory grows because of loading itself or because old
    // games are kept: WIPE = this mod lets go of each game when it ends and the heap is fully collected before the next
    // load; KEEP = the game's own behaviour (its statics keep the last games' maps). Order: one warm-up load, then WIPE
    // x3, KEEP x4, WIPE x3 (the last three show whether what KEEP held comes back). Every run has the optimizations on.
    internal sealed class MemoryBench : IBenchJob
    {
        readonly string save; int index = -1;
        readonly List<(string what, bool keep)> plan = new List<(string, bool)>();
        enum St { Next, Loading, Settle, Leaving }
        St st = St.Next;
        readonly Stopwatch clock = new Stopwatch(), menuWait = new Stopwatch();
        long menuLive, menuCommitted; double playableS;
        readonly List<(string what, bool keep, long menuLive, long menuCommitted, double playable, long liveAfter, long committedAfter)> rows = new List<(string, bool, long, long, double, long, long)>();

        // with play: each load is followed by 20 s of play at normal speed (last round's leak only showed up after play)
        readonly bool play;
        internal MemoryBench(string saveName, bool play = false)
        {
            this.play = play;
            save = string.IsNullOrWhiteSpace(saveName) ? LoadBench.DefaultSave : saveName.Trim();
            plan.Add(("warm-up", false));
            for (int i = 0; i < 3; i++) plan.Add(("WIPE", false));
            for (int i = 0; i < 4; i++) plan.Add(("KEEP", true));
            for (int i = 0; i < 3; i++) plan.Add(("WIPE again", false));
            File.AppendAllText(Bench.ReportPath, "\n==================== Memory over repeated loads" + (play ? ", each followed by 20 s of play" : "") + " " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + ": save \"" + save + "\", " + plan.Count
                + " loads (warm-up, WIPE x3, KEEP x4, WIPE x3); WIPE = old games let go and the heap fully collected before each load, KEEP = the game's own behaviour\n");
        }
        static long Committed() { try { using var p = Process.GetCurrentProcess(); return p.PrivateMemorySize64 >> 20; } catch { return -1; } }

        public bool Frame()
        {
            switch (st)
            {
                case St.Next:
                    index++;
                    if (index >= plan.Count) { Finish(); return true; }
                    if (!LoadBench.Exists(save)) { Abort("the save \"" + save + "\" isn't there"); return true; }
                    Optimizations.Set(true);
                    LeakFixes.keep = plan[index].keep;
                    JobUtil.CleanMemory(); JobUtil.CleanMemory();
                    menuLive = GC.GetTotalMemory(false) >> 20; menuCommitted = Committed();
                    Bench.SetStatus($"memory test {index + 1} of {plan.Count} ({plan[index].what}): loading");
                    PeakMemory.Start();
                    clock.Restart();
                    GameDataSaveLoader.LoadGame(save);
                    st = St.Loading;
                    return false;
                case St.Loading:
                    if (Current.ProgramState != ProgramState.Playing || LongEventHandler.AnyEventNowOrWaiting || Find.CurrentMap == null) return false;
                    playableS = clock.Elapsed.TotalSeconds;
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                    clock.Restart(); st = St.Settle;
                    return false;
                case St.Settle:
                {
                    if (play && clock.Elapsed.TotalSeconds >= 5 && clock.Elapsed.TotalSeconds < 25)
                    {
                        if (Find.TickManager.CurTimeSpeed == TimeSpeed.Paused) Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
                        var ws = Find.WindowStack;
                        if (ws != null) for (int i = ws.Windows.Count - 1; i >= 0; i--) if (i < ws.Windows.Count && ws.Windows[i].forcePause) ws.TryRemove(ws.Windows[i], false);
                        Bench.SetStatus($"memory test {index + 1} of {plan.Count} ({plan[index].what}): playing");
                        return false;
                    }
                    if (clock.Elapsed.TotalSeconds < (play ? 25 : 5)) return false;
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                    PeakMemory.Stop();
                    JobUtil.CleanMemory();
                    long liveAfter = GC.GetTotalMemory(false) >> 20, committedAfter = Committed();
                    rows.Add((plan[index].what, plan[index].keep, menuLive, menuCommitted, playableS, liveAfter, committedAfter));
                    File.AppendAllText(Bench.ReportPath, $"Memory run {index + 1} {DateTime.Now:HH:mm} {plan[index].what,-10}: at the menu before {menuLive:N0} MB live ({menuCommitted:N0} MB committed); click to playable {playableS:0.00} s; in the game {liveAfter:N0} MB live ({committedAfter:N0} MB committed); {PeakMemory.Describe()}\n");
                    GenScene.GoToMainMenu();
                    st = St.Leaving; menuWait.Restart();
                    return false;
                }
                case St.Leaving:
                    if (!JobUtil.AtMenu()) { menuWait.Restart(); return false; }
                    if (menuWait.Elapsed.TotalSeconds < 3) return false;
                    st = St.Next;
                    return false;
            }
            return false;
        }

        void Finish()
        {
            LeakFixes.keep = false;
            // what the last KEEP left behind is only let go when the next game ends (a WIPE run), so the menu before the
            // first "WIPE again" still shows it; the menu before the second one doesn't
            JobUtil.CleanMemory();
            long endLive = GC.GetTotalMemory(false) >> 20;
            var sb = new StringBuilder();
            sb.AppendLine("MEMORY RESULT (live MB at the main menu before each load, after a full collection):");
            string Series(string w) => string.Join(", ", rows.Where(r => r.what == w).Select(r => r.menuLive.ToString("N0")));
            double Growth(string w) { var l = rows.Where(r => r.what == w).ToList(); return l.Count < 2 ? double.NaN : (l[l.Count - 1].menuLive - l[0].menuLive) / (double)(l.Count - 1); }
            double Load(string w) => JobUtil.Median(rows.Where(r => r.what == w).Select(r => r.playable));
            foreach (var w in new[] { "WIPE", "KEEP", "WIPE again" })
                sb.AppendLine($"  {w,-10}: {Series(w)} MB  (about {Growth(w):+0;-0;0} MB per load); click to playable, middle value {Load(w):0.00} s");
            sb.AppendLine($"  At the menu after the last load: {endLive:N0} MB live.");
            sb.AppendLine("  If KEEP loads faster than WIPE, keeping old games helps reloading; if not, the kept memory is only waste.");
            File.AppendAllText(Bench.ReportPath, sb.ToString());
            Bench.SetSummary(sb.ToString(), "memory over repeated loads");
        }

        public void Abort(string why)
        {
            PeakMemory.Stop();
            LeakFixes.keep = false;
            File.AppendAllText(Bench.ReportPath, "Memory benchmark stopped: " + why + "\n");
        }
    }

    // A snapshot of the heap at the main menu (every object, by type), for finding what stays in memory after games
    // are left. The runtime makes a full collection and walks the heap; the game pauses for a few seconds.
    internal sealed class HeapDumpJob : IBenchJob
    {
        readonly Stopwatch clock = new Stopwatch(); bool started; string file = "";
        public bool Frame()
        {
            if (!started)
            {
                if (!JobUtil.AtMenu()) return false;
                JobUtil.CleanMemory();
                long before = GC.GetGCMemoryInfo().HeapSizeBytes >> 20;
                if (Recorder.Recording) Recorder.Stop();
                if (!Recorder.Start("heap", heap: true)) { Abort("the recorder couldn't start: " + Recorder.LastError); return true; }
                File.AppendAllText(Bench.ReportPath, "\n==================== Heap snapshot " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + " at the main menu, heap " + before.ToString("N0") + " MB\n");
                started = true; clock.Restart();
                Bench.SetStatus("heap snapshot: walking the heap");
                return false;
            }
            Bench.SetStatus("heap snapshot: " + clock.Elapsed.TotalSeconds.ToString("0") + " s");
            if (clock.Elapsed.TotalSeconds < 25) return false;
            var f = Recorder.Stop();
            file = f != null ? Path.GetFileName(f) : "(none)";
            File.AppendAllText(Bench.ReportPath, "    heap snapshot saved: " + file + "\n");
            Bench.SetSummary("Heap snapshot saved: " + file, "the heap snapshot");
            return true;
        }
        public void Abort(string why)
        {
            PeakMemory.Stop();
            if (Recorder.Recording) Recorder.Stop();
            File.AppendAllText(Bench.ReportPath, "Heap snapshot stopped: " + why + "\n");
        }
    }
}
