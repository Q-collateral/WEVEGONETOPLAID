using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Text;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // The benchmark: the same colony every time, timed the same way whether the optimizations are on or off.
    // Everything in this namespace stays patched in both kinds of run; only measuring happens here.
    public static class Bench
    {
        public const string HarmonyId = "wevegone.toplaid.bench";
        public static string Folder => Path.Combine(GenFilePaths.SaveDataFolderPath, "WeveGoneToPlaid");
        public static string ReportPath => Path.Combine(Folder, "BenchmarkReport.txt");
        static PlaidSettings S => PlaidMod.Settings;

        enum Phase { None, Starting, Warmup, Measure, ColonyBuild, ColonySettle, ColonyMeasure, Views, Leaving }

        sealed class Stage
        {
            public int target, colonists, things, startHour; public double buildS, tps, msPerTick, gcPer1k, pausePer1k; public long liveMb, contention; public string peak = "", jobs = "", recording = "", metrics = "", probe = "", info = "", storage = ""; public double beautyUs, beautyPerTick, styleUs, stylePerTick; public long styleCalls; public long beautyCalls; public double storageUs, storageFoundPct, storageDist, storageMsPer1k;
        }

        sealed class Run
        {
            public int number; public bool on, colony, makeSave, probe, background; public BenchScenario scen; public int storageMode = -1, mapSize, beauty, resting, table; public bool methods, fromSave, rec; public int tree, prof; public long peakGenMb, peakPlayMb; public DateTime when; public string saved = "", metrics = "";
            public double worldS, mapS, startS, tps, msPerTick, frameMs, gcPauseMs, gcPer1k, pausePer1k;
            public long ticks; public int gcCount, gcFull, errors, startErrors;
            public string tile = "?", biome = "?", features = "", size = "?", seed = "";
            public long privMb, wsMb, heapMb, liveMb, menuMb = -1, snapTick = -1; public string filthKinds = "", pawnKinds = ""; public long contentionGen, contentionPlay, statEntries, statGone;
            public int things, buildings, plants, items, pawns, filth;
            public string memoryMap = "", allocGen = "", allocPlay = "", counters = "", recordings = "", thingTest = "", genMeters = "", playPeak = "";
            public readonly Dictionary<string, double> steps = new Dictionary<string, double>();
            public readonly List<Stage> stages = new List<Stage>();
            public string Fingerprint => $"{size} tile {tile} {biome} [{features}]: {things} things ({buildings} buildings, {plants} plants, {items} items, {pawns} pawns, {filth} filth)";
        }

        struct PlanItem { public bool on, colony, makeSave, probe, background; public BenchScenario scen; public int storageMode; public bool setStorage; public int mapSize; public int beauty, resting, table; public bool methods, rec, longer; public int tree; public long without; public bool check; public int prof; public int window, ticks, groups, plants, people, secs; public long turns; }      // groups: how many sides fight (0: two). plants: 1 = the plant step as it was before its bitmaps and walks, 2 = its parts timed
        static bool? savedResting;
        static void PutRestingBack() { if (savedResting.HasValue) { S.speedResting = savedResting.Value; savedResting = null; } }
        static bool? savedBeauty; static bool savedStyle;
        static void PutBeautyBack() { if (savedBeauty.HasValue) { S.speedBeauty = savedBeauty.Value; S.speedStyle = savedStyle; savedBeauty = null; } }
        static int savedStorageMode = -1;
        static List<PlanItem> plan;
        static int index;
        static bool stopAfter;
        static Phase phase;
        static Run cur;
        static Stage stage; static int stageIndex; static List<int> stageTargets;
        static readonly List<Run> runs = new List<Run>();
        static readonly Stopwatch total = new Stopwatch(), phaseClock = new Stopwatch();
        static AutomaticPauseMode savedPause; static bool pauseSaved;
        static string planKind = "";
        // play measuring
        static int tick0, settleTick0; static long tickWork, tickCount; static double frameSum; static int frames; static int gc0, gc2; static TimeSpan pause0; static long contention0;
        public static string LastSummary = "No benchmark run yet this session.";
        static string status = "";
        public static string Status => status;
        public static bool Running => plan != null || job != null;
        static IBenchJob job;
        internal static void SetStatus(string s) => status = s;
        internal static void SetSummary(string s, string what)
        {
            LastSummary = s; status = "finished";
            Log.Message("[Gone to Plaid] Benchmark of " + what + " finished. Results: " + Shown.Path(ReportPath));
            TestSummaries.AfterBenchmark();
            try { Messages.Message("Benchmark finished. Results are in " + Shown.Path(ReportPath), MessageTypeDefOf.PositiveEvent, false); } catch { }
            if (!BenchQueue.AnyPending()) { try { Find.WindowStack.Add(new Dialog_MessageBox("Benchmark finished.\n\n" + s + "\nSaved to " + Shown.Path(ReportPath))); } catch { } }
        }
        internal static void StartJob(Func<IBenchJob> make)
        {
            if (Running) return;
            EnsureTimingPatches();
            Directory.CreateDirectory(Folder);
            if (Find.WindowStack != null) foreach (var w in Find.WindowStack.Windows.OfType<Dialog_ModSettings>().ToList()) w.Close(false);
            errorsSeen = 0;
            try { job = make(); }
            catch (Exception e) { Log.Error("[Gone to Plaid] Benchmark: " + e); job = null; }
        }

        public static int EstimateMinutes()
        {
            double perRun = 2.5 + (S.benchWarmupSeconds + S.benchPlaySeconds) / 60.0;
            return Math.Max(1, (int)Math.Round(S.benchRunsEach * 2 * perRun * Math.Max(1.0, S.benchMapSize / 1000.0)));
        }
        // a rough guess: the base game runs a big colony at 40-150 ticks/s
        public static int EstimateColonyMinutes(int runsCount) => Math.Max(1, (int)Math.Round(runsCount * (3 + StageList().Count * ((S.colonySettleTicks + S.colonyMeasureTicks) / 90.0 + 10) / 60.0)));

        public static List<int> StageList(BenchScenario scen = BenchScenario.Colony)
        {
            var l = new List<int>();
            string spec = scen == BenchScenario.Fire ? S.fireStages : scen == BenchScenario.Combat ? S.combatStages : S.colonyStages;
            foreach (var p in (spec ?? "").Split(',', ' ', ';')) if (int.TryParse(p.Trim(), out int n) && n > 0) l.Add(Math.Min(n, scen == BenchScenario.Fire ? 400 : 2000));
            if (l.Count == 0) l.AddRange(scen == BenchScenario.Fire ? new[] { 24, 48, 96, 160, 240 } : new[] { 25, 50, 100, 200, 350 });
            l.Sort();
            return l;
        }

        // world and map made on the main thread: "same map every run" is on, and this run isn't one of the random-number
        // check's background runs
        internal static bool Foreground => S.benchDeterministic && !(cur != null && cur.background);
        static bool randCheck;

        // the random-number check: the same colony made with the world and map in the background (as the game does
        // it) `n` times, then once in the foreground, every number taken from the shared sequence watched
        public static void StartRandCheck(int n)
        {
            plan = new List<PlanItem>();
            for (int i = 0; i < Math.Max(1, n); i++) plan.Add(new PlanItem { on = true, background = true });
            plan.Add(new PlanItem { on = true });
            planKind = "random-number check";
            randCheck = true;
            RandWatch.Begin();
            Begin();
        }

        // the map at each size: "ab" = off and on (runs each), "on" = on only. Sizes are run smallest first; before a
        // bigger size, the memory it would need is worked out from the last one (committed memory at its highest, by
        // area); a size that would need more than 85% of the memory the system has is skipped, with every size above it.
        static readonly List<string> sizeNotes = new List<string>();
        static int oldSearched;
        public const int MaxOffSize = 400;   // the largest map the game itself offers (a developer-mode size)
        public static void StartSizes(bool both, int each, List<int> sizes)
        {
            plan = new List<PlanItem>();
            sizes.Sort();
            foreach (int z in sizes.Distinct())
                for (int i = 0; i < Math.Max(1, each); i++)
                {
                    if (both && z <= MaxOffSize) plan.Add(new PlanItem { on = false, mapSize = z });   // the game without the fixes: only up to its own largest size
                    plan.Add(new PlanItem { on = true, mapSize = z });
                }
            planKind = "map sizes " + (both ? "off and on" : "on");
            sizeNotes.Clear();
            Begin();
        }
        static long SystemMb() { try { return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 20; } catch { return 0; } }

        public static void StartAB()
        {
            plan = new List<PlanItem>();
            for (int i = 0; i < Math.Max(1, S.benchRunsEach); i++) { plan.Add(new PlanItem { on = false }); plan.Add(new PlanItem { on = true }); }
            planKind = "A/B";
            Begin();
        }

        // n runs all one way: "off" measures the game (or another performance mod) without these optimizations
        public static void StartRepeat(bool on, int n)
        {
            plan = new List<PlanItem>();
            for (int i = 0; i < Math.Max(1, n); i++) plan.Add(new PlanItem { on = on });
            planKind = (on ? "on" : "off") + " x" + n;
            Begin();
        }

        static int SettleTicks(BenchScenario s) => s == BenchScenario.Fire ? S.fireSettleTicks : s == BenchScenario.Combat ? S.combatSettleTicks : S.colonySettleTicks;
        static int MeasureTicks(BenchScenario s) => s == BenchScenario.Fire ? S.fireMeasureTicks : s == BenchScenario.Combat ? S.combatMeasureTicks : S.colonyMeasureTicks;
        static string StageLabel(BenchScenario s, int target) => s == BenchScenario.Fire ? $"fire {target}x{target}" : s == BenchScenario.Combat ? CombatTest.Groups > 2 ? CombatTest.Crowd != "" ? $"fight, {CombatTest.Groups} sides, everybody against everybody: {CombatTest.Crowd}" : $"fight of {CombatTest.Groups} sides: {target} armed colonists and the colony's own people against {CombatTest.Groups - 1} x {target} raiders, who also fight each other" : $"fight, {target * 2:N0} fighters ({target} colonists against {target} raiders)" : $"{target} colonists";

        // fire, combat or colony; both: off, then on; probe: one run with the optimizations on and every named method timed
        public static void StartScenario(BenchScenario scen, bool both, bool probe)
        {
            plan = new List<PlanItem>();
            if (both && !probe) plan.Add(new PlanItem { on = false, colony = true, scen = scen });
            plan.Add(new PlanItem { on = both || probe || Optimizations.Applied, colony = true, scen = scen, probe = probe });
            planKind = scen.ToString().ToLowerInvariant() + (probe ? " probe" : "");
            Begin();
        }

        // the colony with each way of picking storage cells (all with the optimizations on), then the setting put back
        // every method of the game that touches a pawn's facts, checked against the table: a colony, then a fight
        public static void StartMethods()
        {
            PawnTableLog.Open("every method that touches a pawn's facts");
            PawnWatch.Install(SetStatus);
            plan = new List<PlanItem> { new PlanItem { on = true, colony = true, scen = BenchScenario.Colony, table = 1, methods = true }, new PlanItem { on = true, colony = true, scen = BenchScenario.Combat, table = 1, methods = true } };
            planKind = "every method with pawns";
            Begin();
        }

        // the untouched game first (a colony, a fight), then the changes are put in: the colony with changed methods but no
        // tree, then the colony and the fight with the tree; all from the same save, with the same random numbers
        public static void StartTree()
        {
            PawnProbe.Reset(); PawnTableTest.ForgetTraces(); treeTimes.Clear();
            plan = new List<PlanItem>();
            foreach (var (sc, t) in new[] { (BenchScenario.Colony, 1), (BenchScenario.Combat, 1), (BenchScenario.Colony, 3), (BenchScenario.Colony, 2), (BenchScenario.Combat, 2) }) plan.Add(new PlanItem { on = true, colony = true, scen = sc, table = 1, methods = true, tree = t });
            planKind = "the tree against the untouched game";
            Begin();
        }
        // how long it takes to get at the pawns' data: the untouched game; then the full tree, the only place for everything it
        // can hold; one colony of each with the processor's samples recorded (where each method's time goes); and at the
        // end the tree with the pawns' own fields emptied, as a proof that nothing is answered from them
        public static void StartAccess()
        {
            PawnTree.Full = true; PawnProbe.Reset(); PawnTableTest.ForgetTraces(); treeTimes.Clear();
            plan = new List<PlanItem>();
            foreach (var (sc, t, rec) in new[] { (BenchScenario.Colony, 1, false), (BenchScenario.Combat, 1, false), (BenchScenario.Colony, 1, true), (BenchScenario.Colony, 3, false), (BenchScenario.Colony, 2, false), (BenchScenario.Colony, 2, true), (BenchScenario.Combat, 2, false), (BenchScenario.Colony, 4, false) }) plan.Add(new PlanItem { on = true, colony = true, scen = sc, table = 1, methods = true, tree = t, rec = rec });
            planKind = "getting at the pawns' data, the full tree against the untouched pawns";
            Begin();
        }
        // the full tree with short ways to the data (PawnFast): only what is new; the untouched game and the first full tree were
        // timed before on the same save. Last a colony with counters in the changed code and the pawns' own fields emptied:
        // its time says nothing, it is there for the timing of single questions and as a proof
        public static void StartJump()
        {
            if (PawnWatch.Installed && !PawnFast.Use) { Log.Message("[Gone to Plaid] another tree is already in this game: start the game anew first."); return; }
            PawnTree.Full = PawnFast.Use = true; PawnProbe.Reset(); PawnTableTest.ForgetTraces(); treeTimes.Clear();
            plan = new List<PlanItem>();
            foreach (var (sc, t, rec) in new[] { (BenchScenario.Colony, 5, false), (BenchScenario.Combat, 5, false), (BenchScenario.Colony, 3, false), (BenchScenario.Colony, 5, true), (BenchScenario.Colony, 6, false) }) plan.Add(new PlanItem { on = true, colony = true, scen = sc, table = 1, methods = true, tree = t, rec = rec });
            planKind = "the full tree with short ways to the data";
            Begin();
        }
        // the states of all pawns in one row (PawnStates): the same game with the table put in but not used (7), used where the
        // game goes through all pawns (8), and used for single questions in long methods too (9: brought nothing, no longer run). Last a fight with the
        // table and the processor's samples recorded, to find what is left
        public static void StartStates()
        {
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the tree is already in this game: start the game anew first."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); plan = new List<PlanItem>(); const BenchScenario C = BenchScenario.Colony, F = BenchScenario.Combat;
            foreach (var (sc, t, rec) in new[] { (F, 7, false), (F, 8, false), (C, 7, false), (C, 8, false), (F, 7, false), (F, 8, false), (C, 7, false), (C, 8, false), (F, 8, true) }) plan.Add(new PlanItem { on = true, colony = true, scen = sc, table = 1, methods = true, tree = t, rec = rec });
            planKind = "the states of all pawns in one row";
            Begin();
        }
        // rare events with every answer compared (no times), then the save made in it played on
        public static void StartEvents()
        {
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the tree is already in this game: start the game anew first."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); plan = new List<PlanItem>();
            foreach (int t in new[] { 11, 12 }) plan.Add(new PlanItem { on = true, colony = true, scen = BenchScenario.Colony, table = 1, methods = true, tree = t }); planKind = "rare events"; Begin();
        }
        // the map as one row of bytes: what keeping it up costs (nothing uses it yet), then digging, building, explosions and small maps with every tile compared
        public static void StartTiles()
        {
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the tree is already in this game: start the game anew first."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); plan = new List<PlanItem>(); const BenchScenario C = BenchScenario.Colony, F = BenchScenario.Combat;
            foreach (var (sc, t) in new[] { (C, 15), (F, 13), (F, 14), (C, 13), (C, 14) }) plan.Add(new PlanItem { on = true, colony = true, scen = sc, table = 1, methods = true, tree = t }); planKind = "the map as one row of bytes"; Begin();
        }
        // everything so far against the base game: a new 1000 x 1000 map, the big save with its 350 colonists, a fight of 350 against 350; first all three with every fix
        // switched off (20; nothing of the tables and maps is in the game yet), then all three with everything on (21)
        public static void StartSnapshot()
        {
            // (the table of pawn states is there from the start of the game; switching the fixes off for the first three takes it out)
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the tree or the maps are already in this game: start the game anew first."); return; }
            if (!LoadBench.Exists(LoadBench.DefaultSave)) { Log.Message("[Gone to Plaid] the large save isn't there."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); sizeNotes.Clear(); BaseCompare.Forget(); FrameSplit.Install(); plan = new List<PlanItem>();
            foreach (bool on in new[] { false, true }) { int t = on ? 21 : 20; plan.Add(new PlanItem { on = on, mapSize = 1000, tree = t }); foreach (var sc in new[] { BenchScenario.Colony, BenchScenario.Combat }) plan.Add(new PlanItem { on = on, colony = true, scen = sc, tree = t }); }
            planKind = "snapshot"; Begin();
        }
        // the seven parts that work with the map as a whole: none, one at a time, all
        public static void StartParts()
        {
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the tree or the maps are already in this game: start the game anew first."); return; }
            if (!LoadBench.Exists(LoadBench.DefaultSave)) { Log.Message("[Gone to Plaid] the large save isn't there."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); sizeNotes.Clear(); BaseCompare.Forget(); FrameSplit.Install(); plan = new List<PlanItem>(); PartsCompare.On = true; PartsCompare.Basis = 0; const long all = MapWork.All;
            void Map(long parts, bool check = false) => plan.Add(new PlanItem { on = true, mapSize = 1000, tree = 21, without = all & ~parts, check = check }); void Save(BenchScenario sc, long parts, bool check = false) => plan.Add(new PlanItem { on = true, colony = true, scen = sc, tree = 21, without = all & ~parts, check = check });
            Map(0); Map(MapWork.Making); Map(all); foreach (var sc in new[] { BenchScenario.Colony, BenchScenario.Combat }) { Save(sc, 0); for (int i = 0; i < 7; i++) if (1 << i != MapWork.Making) Save(sc, 1 << i); Save(sc, all); Save(sc, 0); Save(sc, all); }
            Save(BenchScenario.Colony, all, true); Save(BenchScenario.Combat, all, true); Map(all, true); planKind = "the seven parts"; Begin();
        }
        // what goes on in every pawn every tick: as before, each part, all; at the end everything compared, and the finished mod recorded
        public static void StartPawnParts()
        {
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the tree or the maps are already in this game: start the game anew first."); return; }
            if (!LoadBench.Exists(LoadBench.DefaultSave)) { Log.Message("[Gone to Plaid] the large save isn't there."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); sizeNotes.Clear(); BaseCompare.Forget(); FrameSplit.Install(); plan = new List<PlanItem>(); PartsCompare.On = true; PartsCompare.Basis = MapWork.Seven; const long all = MapWork.All;
            void Save(BenchScenario sc, long parts, bool check = false, bool rec = false) => plan.Add(new PlanItem { on = true, colony = true, scen = sc, tree = 21, without = all & ~(parts | MapWork.Seven), check = check, rec = rec });
            foreach (var sc in new[] { BenchScenario.Colony, BenchScenario.Combat }) { Save(sc, 0); Save(sc, MapWork.Pawns); Save(sc, MapWork.Pawns | MapWork.Stops); Save(sc, MapWork.PathIn); Save(sc, MapWork.Quick); Save(sc, all); Save(sc, 0); Save(sc, all); Save(sc, 0); Save(sc, all); }
            Save(BenchScenario.Colony, all, true); Save(BenchScenario.Combat, all, true); Save(BenchScenario.Colony, all, false, true); Save(BenchScenario.Combat, all, false, true); planKind = "what goes on in every pawn"; Begin();
        }
        // what a colony is worth, objects not made for nothing, and room for new objects between two clean-ups; then the base game itself on the same save
        public static void StartRoomParts()
        {
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the tree or the maps are already in this game: start the game anew first."); return; }
            if (!LoadBench.Exists(LoadBench.DefaultSave)) { Log.Message("[Gone to Plaid] the large save isn't there."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); sizeNotes.Clear(); BaseCompare.Forget(); FrameSplit.Install(); plan = new List<PlanItem>(); PartsCompare.On = true; const long all = MapWork.All, before = all & ~(MapWork.Wealth | MapWork.Less); PartsCompare.Basis = before; const BenchScenario C = BenchScenario.Colony, F = BenchScenario.Combat;
            void Base(BenchScenario sc) => plan.Add(new PlanItem { on = false, colony = true, scen = sc, tree = 20 }); void Save(BenchScenario sc, long parts, int window = 0, bool check = false, bool rec = false, int ticks = 0) => plan.Add(new PlanItem { on = true, colony = true, scen = sc, tree = 21, without = all & ~(parts | before), window = window, ticks = ticks, check = check, rec = rec });
            for (int i = 0; i < 4; i++) Base(C); Base(F);
            foreach (var sc in new[] { C, F }) { Save(sc, 0); Save(sc, MapWork.Wealth); Save(sc, MapWork.Less); Save(sc, all); Save(sc, 0); Save(sc, all); Save(sc, 0); Save(sc, all); }
            for (int i = 0; i < 2; i++) { foreach (int mb in new[] { 0, 64, 128, 256, 512, 1024 }) Save(C, all, mb, false, false, 15000); foreach (int mb in new[] { 64, 128, 256 }) Save(F, all, mb); }   // (longer, so that even the largest room is used up a few times; the fight can't be made longer)
            Save(C, all, 0, true); Save(F, all, 0, true); Save(C, all, 0, false, true); Save(F, all, 0, false, true); Save(C, all, 256, false, true); planKind = "worth, objects made, room between clean-ups"; Begin();
        }
        // the game's own map sizes: the base game against the mod as a player gets it (without the parts that so far only the benchmark switches on): new maps, and a colony of 50 on each;
        // then the large colony and the large fight in the same way
        const string SizesKind = "map sizes against the base game";
        public static void StartMapSizes(List<int> sizes)
        {
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the maps are already in this game: start the game anew first."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); sizeNotes.Clear(); BaseCompare.Forget(); FrameSplit.Install(); plan = new List<PlanItem>(); PartsCompare.On = true; PartsCompare.Basis = 0;
            void Map(bool on, int z) => plan.Add(new PlanItem { on = on, mapSize = z, tree = on ? 22 : 20, secs = 10 }); void Colony(bool on, int z) => plan.Add(new PlanItem { on = on, colony = true, scen = BenchScenario.Colony, mapSize = z, people = 50, tree = on ? 22 : 20, ticks = 5000 });
            foreach (int z in sizes) { for (int i = 0; i < 3; i++) foreach (bool on in new[] { false, true }) Map(on, z); for (int i = 0; i < 2; i++) foreach (bool on in new[] { false, true }) Colony(on, z); }
            if (LoadBench.Exists(LoadBench.DefaultSave)) for (int i = 0; i < 2; i++) foreach (var sc in new[] { BenchScenario.Colony, BenchScenario.Combat }) plan.Add(new PlanItem { on = true, colony = true, scen = sc, tree = 22 });
            shortPlay = true; planKind = SizesKind; Begin();
        }
        // the fight of four groups of 350, everybody against everybody: the base game once, the mod three times, once with everything compared; then new maps with the plants placed as before and the new way
        public static void StartFourGroups()
        {
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the tree or the maps are already in this game: start the game anew first."); return; }
            if (!LoadBench.Exists(LoadBench.DefaultSave)) { Log.Message("[Gone to Plaid] the large save isn't there."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); sizeNotes.Clear(); BaseCompare.Forget(); FrameSplit.Install(); plan = new List<PlanItem>(); PartsCompare.On = true; PartsCompare.Basis = 0;
            void War(bool on, bool check = false) => plan.Add(new PlanItem { on = on, colony = true, scen = BenchScenario.Combat, groups = 4, tree = on ? 21 : 20, check = check }); void Map(int plants, bool check = false) => plan.Add(new PlanItem { on = true, mapSize = 1000, tree = 21, plants = plants, check = check, ticks = 0 });
            War(false); War(true); Map(1); Map(0); War(true); Map(1); Map(0); War(true); Map(0); War(true, true); Map(0, true); Map(2); shortPlay = true; planKind = "four groups"; Begin();
        }
        // as in normal play: the bitmaps that only the benchmark had until now, and what a crowd makes the game ask; the fight of four groups, the colony, one new map
        public static void StartCrowd()
        {
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the tree is already in this game: start the game anew first."); return; }
            if (!LoadBench.Exists(LoadBench.DefaultSave)) { Log.Message("[Gone to Plaid] the large save isn't there."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); sizeNotes.Clear(); BaseCompare.Forget(); FrameSplit.Install(); plan = new List<PlanItem>(); PartsCompare.On = true;
            const long all = MapWork.All, crowd = MapWork.Events | MapWork.Beliefs | MapWork.Enemy | MapWork.Deaths, bits = MapWork.Bitmaps, before = all & ~(crowd | bits); PartsCompare.Basis = before;
            void War(long parts, bool check = false, bool rec = false) => plan.Add(new PlanItem { on = true, colony = true, scen = BenchScenario.Combat, groups = 4, tree = 22, without = all & ~(parts | before), check = check, rec = rec });
            void Colony(long parts, bool check = false, bool rec = false) => plan.Add(new PlanItem { on = true, colony = true, scen = BenchScenario.Colony, tree = 22, without = all & ~(parts | before), check = check, rec = rec });
            War(0); War(bits); War(crowd); War(all); War(0); War(all); Colony(0); Colony(bits); Colony(crowd); Colony(all); Colony(0); Colony(all); plan.Add(new PlanItem { on = true, mapSize = 1000, tree = 22, ticks = 0 });
            War(all, true); Colony(all, true); War(all, false, true); Colony(all, false, true); shortPlay = true; planKind = "what a crowd asks"; Begin();
        }
        // drawing, the map drawn up on demand and the memory it takes: each part alone and all together, against the mod as it was before
        public static void StartDrawing(bool few = false)
        {
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the tree is already in this game: start the game anew first."); return; }
            if (!LoadBench.Exists(LoadBench.DefaultSave)) { Log.Message("[Gone to Plaid] the large save isn't there."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); sizeNotes.Clear(); BaseCompare.Forget(); FrameSplit.Install(); plan = new List<PlanItem>(); PartsCompare.On = JumpTest.On = true;
            const long all = MapWork.All, map = MapWork.Pieces | MapWork.PieceMemory, pics = MapWork.Baking, look = MapWork.Portraits | MapWork.Turning, keep = MapWork.Blocks | MapWork.Lookups, small = MapWork.Steps | MapWork.Marks; long before = few ? all & ~(keep | small) : all & ~(map | pics | look | keep | small); PartsCompare.Basis = before;
            void War(long parts, bool check = false, bool rec = false) => plan.Add(new PlanItem { on = true, colony = true, scen = BenchScenario.Combat, groups = 4, tree = 22, without = all & ~(parts | before), check = check, rec = rec });
            void Colony(long parts, bool check = false, bool rec = false) => plan.Add(new PlanItem { on = true, colony = true, scen = BenchScenario.Colony, tree = 22, without = all & ~(parts | before), check = check, rec = rec });
            void Map(long parts) => plan.Add(new PlanItem { on = true, mapSize = 1000, tree = 22, ticks = 0, without = all & ~(parts | before) });
            if (few) { Colony(0); Colony(keep); Colony(small); Colony(all); War(0); War(keep); War(small); War(all); War(all, true); Colony(all, true); shortPlay = true; planKind = "drawing"; Begin(); return; }      // only: is it right, and is there no long picture any more
            Colony(0); Colony(map); Colony(pics); Colony(look); Colony(all); Colony(0); Colony(all); War(0); War(map); War(pics); War(look); War(all); War(0); War(all); Map(0); Map(all);
            void Longer(BenchScenario sc) => plan.Add(new PlanItem { on = true, colony = true, scen = sc, groups = sc == BenchScenario.Combat ? 4 : 0, tree = 22, longer = true }); Longer(BenchScenario.Combat); Longer(BenchScenario.Colony);
            War(all, true); Colony(all, true); War(all, false, true); Colony(all, false, true); shortPlay = true; planKind = "drawing"; Begin();
        }
        // the parts that do eight at a time, switched off and on within the same run; then everything compared with the game's own answers
        public static void StartEight(bool walk = false)
        {
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the tree is already in this game: start the game anew first."); return; }
            if (!LoadBench.Exists(LoadBench.DefaultSave)) { Log.Message("[Gone to Plaid] the large save isn't there."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); sizeNotes.Clear(); BaseCompare.Forget(); FrameSplit.Install(); plan = new List<PlanItem>(); PartsCompare.On = JumpTest.On = true; const long all = MapWork.Ranges | MapWork.Smoke | MapWork.Places | MapWork.Depth; PartsCompare.Basis = MapWork.All & ~all;
            void Colony(long turns, bool check = false) => plan.Add(new PlanItem { on = true, colony = true, scen = BenchScenario.Colony, tree = 22, turns = turns, check = check }); void War(long turns, bool check = false) => plan.Add(new PlanItem { on = true, colony = true, scen = BenchScenario.Combat, groups = 4, tree = 22, turns = turns, check = check });
            if (walk) { PartsCompare.Basis = MapWork.All & ~MapWork.Walk; Colony(0, true); War(0, true); for (int i = 0; i < 2; i++) { Colony(MapWork.Walk); War(MapWork.Walk); } shortPlay = true; planKind = "drawing"; Begin(); return; }      // walking pawns: first compared with the game, then by turns
            Colony(0); Colony(all); War(all); War(MapWork.Ranges); War(MapWork.Places); War(MapWork.Smoke | MapWork.Depth); War(0, true); Colony(0, true); shortPlay = true; planKind = "drawing"; Begin();
        }
        // the new parts of this version: first compared with the game's answers, then each by turns; Decide makes up its mind from the numbers
        public static bool StartDecide()
        {
            if (PawnWatch.Installed || !LoadBench.Exists(LoadBench.DefaultSave)) return false;
            Decide.Clear(); PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); sizeNotes.Clear(); BaseCompare.Forget(); FrameSplit.Install(); plan = new List<PlanItem>(); PartsCompare.On = JumpTest.On = true; const long small = MapWork.Sounds | MapWork.Flee | MapWork.Dangers | MapWork.Groups | MapWork.Carried | MapWork.PathLists | MapWork.CombatLog | MapWork.Kin; PartsCompare.Basis = MapWork.All & ~(small | MapWork.Squares | MapWork.Labels | MapWork.PawnDraws);
            void Colony(long turns, bool check = false) => plan.Add(new PlanItem { on = true, colony = true, scen = BenchScenario.Colony, tree = 22, turns = turns, check = check }); void War(long turns, bool check = false) => plan.Add(new PlanItem { on = true, colony = true, scen = BenchScenario.Combat, groups = 4, tree = 22, turns = turns, check = check });
            Colony(0, true); War(0, true); foreach (long p in new[] { small, MapWork.Squares, MapWork.PawnDraws, MapWork.Labels }) { Colony(p); War(p); } Colony(0); War(0); shortPlay = true; planKind = "drawing"; Begin(); return true;
        }
        // the same fight looked at closely, each kind of measuring in a run of its own; the one with all timers comes last, since what it puts into the game stays there
        public static void StartFourProfile()
        {
            if (!LoadBench.Exists(LoadBench.DefaultSave)) { Log.Message("[Gone to Plaid] the large save isn't there."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); sizeNotes.Clear(); BaseCompare.Forget(); FullProfile.Forget(); FrameSplit.Install(); plan = new List<PlanItem>();
            foreach (int prof in new[] { FullProfile.Plain, FullProfile.Rec, FullProfile.Engine, FullProfile.Watch, FullProfile.Watch, FullProfile.Timed }) plan.Add(new PlanItem { on = true, colony = true, scen = BenchScenario.Combat, groups = 4, tree = 21, prof = prof, rec = prof == FullProfile.Rec }); planKind = "full profile"; Begin();
        }
        // three new maps with everything on: are their regions' lists the same? (the report says what is different); then the colony and the fight once
        public static void StartSame()
        {
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the tree or the maps are already in this game: start the game anew first."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); sizeNotes.Clear(); BaseCompare.Forget(); FrameSplit.Install(); plan = new List<PlanItem>(); PartsCompare.On = true; for (int i = 0; i < 3; i++) plan.Add(new PlanItem { on = true, mapSize = 1000, tree = 21, without = 0 }); foreach (var sc in new[] { BenchScenario.Colony, BenchScenario.Combat }) plan.Add(new PlanItem { on = true, colony = true, scen = sc, tree = 21, without = 0 }); planKind = "the same map again"; Begin();
        }
        // the whole game with everything on, each kind of measuring in a run of its own; the runs with all timers come last, since what they put into the game stays there
        public static void StartProfile()
        {
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the tree or the maps are already in this game: start the game anew first."); return; }
            if (!LoadBench.Exists(LoadBench.DefaultSave)) { Log.Message("[Gone to Plaid] the large save isn't there."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); sizeNotes.Clear(); BaseCompare.Forget(); FullProfile.Forget(); FrameSplit.Install(); plan = new List<PlanItem>(); const BenchScenario C = BenchScenario.Colony, F = BenchScenario.Combat;
            void Save(BenchScenario sc, int prof) => plan.Add(new PlanItem { on = true, colony = true, scen = sc, tree = 21, prof = prof, rec = prof == FullProfile.Rec }); void Map(int prof) => plan.Add(new PlanItem { on = true, mapSize = 1000, tree = 21, prof = prof, rec = prof == FullProfile.Rec });
            Save(C, FullProfile.Plain); Save(F, FullProfile.Plain); Map(FullProfile.Plain); Save(C, FullProfile.Rec); Save(F, FullProfile.Rec); Map(FullProfile.Rec); Save(C, FullProfile.Engine); Save(F, FullProfile.Engine); Save(C, FullProfile.Tour); Save(C, FullProfile.TourRec);
            for (int i = 0; i < 3; i++) { Save(C, FullProfile.Watch); Save(F, FullProfile.Watch); } Map(FullProfile.Watch); Save(C, FullProfile.Timed); Save(F, FullProfile.Timed); Map(FullProfile.Timed); Save(C, FullProfile.TourTimed); planKind = "full profile"; Begin();
        }
        static void SnapPlayed(double secs, long ticks, double msTick, double tps, double pausePer1k)
        {
            var o = BaseCompare.cur; var map = Find.CurrentMap; o.play = FrameSplit.End(); PauseWatch.End(o); o.errors = errorsSeen; o.wholeS = total.Elapsed.TotalSeconds - o.lostS; o.playS = secs; o.cpuMs = BaseCompare.Cpu() - o.cpu0; o.ticks = ticks; o.msTick = msTick; o.tps = tps; o.gcPause = pausePer1k; (o.middle, o.p99, o.slowest) = Metrics.Ticks(); o.peakPlayCommitted = PeakMemory.PeakPrivMb; o.peakPlayWorking = PeakMemory.PeakWsMb; o.pawns = map.mapPawns.AllPawnsSpawnedCount; o.things = map.listerThings.AllThings.Count;
            cur.metrics = Metrics.End(ticks); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; string told = FullProfile.PlayEnd(ProfWhat(cur), msTick, o.p99); if (cur.prof > 0) profTold = told; o.end = MemorySnap.Take("at the end of play", map); if (cur.prof > 0) { if (cur.prof == FullProfile.Rec && cur.scen == BenchScenario.Colony && cur.colony) profTold += "      every object on the heap: " + MemoryMap.Heap("profile-colony-heap", 45) + "\n"; if (FullProfile.IsTour(cur.prof) || cur.prof == FullProfile.Engine && cur.colony) { FullProfile.TourBegin(cur.prof == FullProfile.Engine); phase = Phase.Views; } else SnapDone(); return; } if (PartsCompare.On && JumpTest.On) { profTold += "      WHERE THE MEMORY IS at the end of play:\n" + MemoryMap.Take(); JumpTest.Begin(); phase = Phase.Views; status = $"run {cur.number} of {plan.Count} ({Label(cur)}): jumping over the paused map"; return; } if (PartsCompare.On) { SnapDone(); return; } BaseCompare.BeginViews(); phase = Phase.Views; status = $"run {cur.number} of {plan.Count} ({Label(cur)}): looking at the paused map";
        }
        static bool shortPlay;
        // are the regions' lists of a new map always the same? Four big maps with everything on, three small ones of the base game; hardly any play
        public static void StartLists2()
        {
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); sizeNotes.Clear(); BaseCompare.Forget(); FrameSplit.Install(); plan = new List<PlanItem>(); PartsCompare.On = shortPlay = true; for (int i = 0; i < 3; i++) plan.Add(new PlanItem { on = false, mapSize = 400, tree = 20 }); for (int i = 0; i < 4; i++) plan.Add(new PlanItem { on = true, mapSize = 1000, tree = 21 }); planKind = "the lists of new maps"; Begin();
        }
        static string profTold = "";
        static void SnapDone()
        {
            var o = BaseCompare.cur; string more = ""; if (cur.tree == 21) { PawnStates.Check(); more += PawnStates.Report(); PawnStates.End(); MapSearch.Check(); more += MapSearch.Report(o.ticks); MapSearch.End(); LaterRemovals.Tidy(); more += ListCopies.Report() + PartsCompare.Report(o.ticks); if (cur.colony && MapWork.Parts == MapWork.All && !shortPlay) more += WorthTest.Do(Find.CurrentMap); } else if (cur.tree == 22) { PawnStates.Check(); MapSearch.Check(); more += "      the table of pawn states: " + PawnStates.Summary() + "\n" + MapSearch.Report(o.ticks) + ListCopies.Report() + PartsCompare.Report(o.ticks); LaterRemovals.Tidy(); }
            cur.counters = Counters(); cur.liveMb = LiveMb(); BaseCompare.all.Add(o); File.AppendAllText(ReportPath, BaseCompare.Lines(o) + "      " + cur.metrics + "\n" + more + profTold); profTold = ""; PawnTableTest.SameNumbers(false); CombatTest.Reset(); FireTest.AllowFire = false; ColonyBuilder.Active = false; runs.Add(cur); WriteRun(cur); Leave();
        }
        // finding things: the colony and the fight the game's way (16; nothing of the maps is in the game yet), then both with the maps (17)
        public static void StartSearch()
        {
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the tree or the maps are already in this game: start the game anew first."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); plan = new List<PlanItem>(); const BenchScenario C = BenchScenario.Colony, F = BenchScenario.Combat;
            foreach (var (sc, t, rec) in new[] { (C, 16, false), (F, 16, false), (C, 17, false), (F, 17, false), (C, 17, true), (F, 17, true) }) plan.Add(new PlanItem { on = true, colony = true, scen = sc, table = 1, methods = true, tree = t, rec = rec }); planKind = "finding things: the game's way against the maps"; Begin();
        }
        // the states table alone (8) against the table and the lists that are no longer copied (10); two of the last recorded
        public static void StartLists()
        {
            if (PawnWatch.Installed) { Log.Message("[Gone to Plaid] the tree is already in this game: start the game anew first."); return; }
            PawnProbe.Reset(); PawnStates.ForgetWalks(); PawnTableTest.ForgetTraces(); treeTimes.Clear(); plan = new List<PlanItem>(); const BenchScenario C = BenchScenario.Colony, F = BenchScenario.Combat;
            foreach (var (sc, t, rec) in new[] { (F, 8, false), (F, 10, false), (C, 8, false), (C, 10, false), (F, 8, false), (F, 10, false), (C, 8, false), (C, 10, false), (F, 10, true), (C, 10, true) }) plan.Add(new PlanItem { on = true, colony = true, scen = sc, table = 1, methods = true, tree = t, rec = rec });
            planKind = "lists no longer copied"; Begin();
        }
        static readonly (string what, BenchScenario scen, double secs)[] before = { ("untouched (two runs of 2026-12-23: 55.0 and 56.5 s)", BenchScenario.Colony, 55.75), ("untouched (two runs of 2026-12-23: 38.0 and 38.7 s)", BenchScenario.Combat, 38.35), ("the first full tree (2026-12-23)", BenchScenario.Colony, 99.0), ("the first full tree (2026-12-23)", BenchScenario.Combat, 69.0) };
        static readonly List<(string what, BenchScenario scen, int tree, bool rec, double secs, double whole, long ticks, double ms, double pawns)> treeTimes = new List<(string, BenchScenario, int, bool, double, double, long, double, double)>();
        static string TreeTimes()
        {
            var sb = new StringBuilder("      TOTAL TIMES SO FAR (all from the same save):\n");
            if (treeTimes.Any(y => y.tree >= 7))
            {
                foreach (var x in treeTimes) { var c = treeTimes.Where(y => y.scen == x.scen && y.tree == treeTimes.Min(z => z.tree) && y.rec == x.rec).ToList(); double per = c.Count == 0 ? 0 : c.Average(y => y.secs / y.ticks); sb.AppendLine($"        {x.what,-76} {x.secs,7:0.0} s for {x.ticks:N0} ticks ({x.ms:0.00} ms a tick in the game's logic, {x.secs * 1000 / Math.Max(1, x.ticks):0.00} ms with drawing, {x.pawns:0} pawns)" + (x.tree >= 8 && per > 0 ? $", {x.secs / x.ticks / per * 100 - 100:+0.0;-0.0}% against the first kind" : "") + $"; whole run {x.whole:0} s"); }
                return sb.ToString();
            }
            foreach (var x in treeTimes) { var c = treeTimes.FirstOrDefault(y => y.scen == x.scen && y.tree == 1 && y.rec == x.rec); sb.AppendLine($"        {x.what,-76} {x.secs,7:0.0} s for {x.ticks:N0} ticks ({x.ms:0.00} ms a tick in the game's logic, {x.secs * 1000 / Math.Max(1, x.ticks):0.00} ms with drawing, {x.pawns:0} pawns)" + (x.tree != 1 && c.secs > 0 ? $", {(x.secs / x.ticks) / (c.secs / c.ticks) * 100 - 100:+0.0;-0.0}% against the untouched game" : "") + $"; whole run {x.whole:0} s"); }
            if (PawnFast.Use) foreach (var x in before) { double t = x.scen == BenchScenario.Colony ? 5000 : 2500; sb.AppendLine($"        before: {x.scen.ToString().ToLowerInvariant() + ", " + x.what,-68} {x.secs,7:0.0} s for {t:N0} ticks" + string.Concat(treeTimes.Where(y => y.scen == x.scen && !y.rec && y.tree != 6).Select(y => $"; {(y.tree == 5 ? "the new tree" : "no tree")} {y.secs / y.ticks * t / x.secs * 100 - 100:+0.0;-0.0}%"))); }
            return sb.ToString();
        }

        // 350 colonists, commands and effects all the while: the game's pawns, then the three tables (the mod's fixes on in all)
        public static void StartTable()
        {
            plan = new List<PlanItem>();
            for (int i = 1; i <= 4; i++) plan.Add(new PlanItem { on = true, colony = true, scen = BenchScenario.Colony, table = i });
            planKind = "colony, pawn table";
            Begin();
        }

        // the colony with the mod, without and with passing by pawns' parts at rest (each twice, in turn)
        public static void StartResting()
        {
            plan = new List<PlanItem>();
            for (int i = 0; i < 4; i++) plan.Add(new PlanItem { on = true, colony = true, scen = BenchScenario.Colony, resting = 1 + i % 2 });
            planKind = "colony, parts at rest";
            Begin();
        }

        // the game as it is, the mod without the kept cell values (beauty, style), and the mod with them
        public static void StartTiles(BenchScenario scen, int times)
        {
            plan = new List<PlanItem>();
            for (int i = 0; i < times; i++)
            {
                plan.Add(new PlanItem { on = false, colony = true, scen = scen, beauty = 1 });
                plan.Add(new PlanItem { on = true, colony = true, scen = scen, beauty = 1 });
                plan.Add(new PlanItem { on = true, colony = true, scen = scen, beauty = 2 });
            }
            planKind = scen.ToString().ToLowerInvariant() + ", kept cell values";
            Begin();
        }

        public static void StartStorageModes()
        {
            plan = new List<PlanItem>();
            foreach (int m in new[] { 0, 1, 2 }) plan.Add(new PlanItem { on = true, colony = true, scen = BenchScenario.Colony, storageMode = m, setStorage = true });
            planKind = "colony, storage search ways";
            Begin();
        }

        public static void StartColony(bool both)
        {
            plan = new List<PlanItem>();
            if (both) plan.Add(new PlanItem { on = false, colony = true });
            plan.Add(new PlanItem { on = both || Optimizations.Applied, colony = true });
            planKind = "colony";
            Begin();
        }

        public static void StartOnce(bool on) { plan = new List<PlanItem> { new PlanItem { on = on } }; planKind = "once"; Begin(); }

        // A large colony to load: the benchmark's map on a 100% planet, the colony builder taken through every size, a while
        // of play, then saved under its own name (made with the optimizations on, which only makes it quicker to build).
        public static void StartMakeSave()
        {
            plan = new List<PlanItem> { new PlanItem { on = true, colony = true, makeSave = true } };
            planKind = "make the large save";
            Begin();
        }
        public static void StopAfterThis() => stopAfter = true;

        static bool timingPatched;
        // the step timers, made the first time a benchmark starts
        internal static void EnsureTimingPatches()
        {
            if (timingPatched) return;
            timingPatched = true;
            var h = new Harmony(HarmonyId);
            foreach (var t in AccessTools.GetTypesFromAssembly(typeof(Bench).Assembly))
            {
                if (t.Namespace != "GoneToPlaid.Benchmark" || t.GetCustomAttributes(typeof(BenchOnlyAttribute), false).Length == 0) continue;
                try { h.CreateClassProcessor(t).Patch(); }
                catch (Exception e) { Log.Error("[Gone to Plaid] benchmark timing patch " + t.Name + ": " + (e.InnerException ?? e).Message); }
            }
        }

        static void Begin()
        {
            EnsureTimingPatches();
            index = 0; stopAfter = false; runs.Clear();
            Directory.CreateDirectory(Folder);
            string checks = RuntimeChecks.Run();
            File.AppendAllText(ReportPath, "\n==================== Benchmark started " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + ": " + plan.Count + " runs ("
                + string.Join(", ", plan.Select(o => (o.colony ? "colony " : "") + (o.on ? "ON" : "OFF"))) + "), seed \"" + S.benchSeed + "\", map " + (plan.Any(o => o.mapSize > 0) ? "sizes " + string.Join("/", plan.Select(o => o.mapSize).Distinct()) : S.benchMapSize + "x" + S.benchMapSize)
                + ", settle " + S.benchWarmupSeconds + " s, measure " + S.benchPlaySeconds + " s" + string.Concat(plan.Where(p => p.colony && !p.makeSave).Select(p => p.scen).Distinct().Select(sc => ", " + sc.ToString().ToLowerInvariant() + " steps " + string.Join("/", StageList(sc)) + (sc == BenchScenario.Fire ? " cell plots with " + S.fireColonists + " colonists" : sc == BenchScenario.Combat ? " per side" : " colonists") + " (settle " + SettleTicks(sc) + " ticks, measure " + MeasureTicks(sc) + " ticks each, the same in-game time in every run)"))
                + (S.benchRecord ? ", recording to " + Recorder.Folder() : "") + "\n" + EnvironmentLine() + "Runtime check: " + checks + "\n");
            if (Find.WindowStack != null) foreach (var w in Find.WindowStack.Windows.OfType<Dialog_ModSettings>().ToList()) w.Close(false);
            AllocSampler.Ensure();
            NextRun();
        }

        static string EnvironmentLine()
        {
            var mods = LoadedModManager.RunningModsListForReading.Select(m => m.PackageIdPlayerFacing ?? m.Name).ToList();
            return HardwareInfo.Describe() + "\n" + "Game " + VersionControl.CurrentVersionStringWithRev + ", .NET " + System.Environment.Version + ", " + System.Environment.ProcessorCount + " CPU threads, " + GcTuning.Describe()
                + (S.gcNoCollectMapGenMb > 0 ? ", no collections during map generation for " + S.gcNoCollectMapGenMb + " MB" : "") + (S.gcSustainedLowLatency ? ", sustained low latency in play" : "")
                + ". Mods (" + mods.Count + "): " + string.Join(", ", mods) + "\n";
        }

        static void NextRun()
        {
            if (plan == null) return;
            if (index >= plan.Count || stopAfter) { Finish(); return; }
            var p = plan[index]; ScreenOff.RunStarts();
            if (p.mapSize > 0)
            {
                // will the next size fit? (from the biggest one measured so far)
                var last = runs.Where(r => r.mapSize > 0 && Math.Max(r.peakGenMb, r.peakPlayMb) > 0).OrderByDescending(r => r.mapSize).FirstOrDefault();
                long sys = SystemMb();
                if (last != null && sys > 0 && p.mapSize > last.mapSize)
                {
                    double need = Math.Max(last.peakGenMb, last.peakPlayMb) * ((double)p.mapSize * p.mapSize) / ((double)last.mapSize * last.mapSize);
                    if (need > sys * 0.85)
                    {
                        string note = $"{p.mapSize}x{p.mapSize} and bigger skipped: about {need / 1024:0.0} GB would be needed (from {last.mapSize}x{last.mapSize} at {Math.Max(last.peakGenMb, last.peakPlayMb) / 1024.0:0.0} GB), more than 85% of the {sys / 1024.0:0} GB there is";
                        sizeNotes.Add(note);
                        File.AppendAllText(ReportPath, "  " + note + "\n");
                        Log.Message("[Gone to Plaid] Benchmark: " + note + ".");
                        int big = p.mapSize;
                        while (index < plan.Count && plan[index].mapSize >= big) index++;
                        NextRun();
                        return;
                    }
                }
            }
            cur = new Run { number = index + 1, on = p.on, colony = p.colony, makeSave = p.makeSave, probe = p.probe, background = p.background, scen = p.scen, when = DateTime.Now, seed = S.benchSeed };
            if (p.setStorage) { if (savedStorageMode < 0) savedStorageMode = S.storageMode; S.storageMode = p.storageMode; cur.storageMode = p.storageMode; }
            else if (savedStorageMode >= 0) { S.storageMode = savedStorageMode; savedStorageMode = -1; }
            cur.mapSize = p.mapSize; cur.beauty = p.beauty; cur.resting = p.resting; cur.table = p.table; cur.methods = p.methods; cur.tree = p.tree; cur.rec = p.rec; cur.prof = p.prof; PawnWatch.Forget(); PawnTree.Forget(); PawnAccess.Forget(); PawnFast.Forget(); PawnFastAccess.Forget(); PawnTree.Wipe = p.tree == 4; PawnFast.Wipe = p.tree == 6; PawnWatch.TreeOnly = p.tree == 2 || p.tree >= 4 && p.tree <= 6; PawnStates.End(); bool basis = p.tree == 20, every = p.tree == 21; PawnTableTest.StartTrace(p.tree >= 20 ? 0 : p.tree, p.scen + (p.rec ? " recorded" : "")); PawnTableTest.SameNumbers(p.tree > 0);
            PawnEvents.End(); PawnStates.Mode = p.tree < 7 || basis || p.tree == 22 ? 0 : p.tree == 7 ? 1 : 2; ListCopies.Off = p.tree == 7 || p.tree == 8 || basis; ListCopies.Verify = PawnStates.Every = p.tree == 11 || p.tree == 12; MapTiles.End(); TileEvents.End(); ListCopies.Forget(); LaterRemovals.Tidy();
            MapSearch.End(); if (p.tree >= 16) { PawnTableLog.Open(p.tree == 17 || every ? "putting the maps in" : basis ? "the base game" : "the game's way of searching"); if (p.tree == 17 || every) { MapSearch.Install(); if (MapSearch.Problem != "") { cur.tree = p.tree; Abort("the maps can't be used: " + MapSearch.Problem); return; } } }
            if (p.tree >= 13 && p.tree <= 15) { PawnTableLog.Open("putting the tiles in"); MapTiles.Install(); if (MapTiles.Problem != "") { cur.tree = p.tree; Abort("the tiles can't be used: " + MapTiles.Problem); return; } }
            if (p.tree >= 7 && !basis) { PawnTableLog.Open("putting the states in"); PawnStates.Install(); if (p.tree == 9) PawnStates.InstallGetters(SetStatus); if (PawnStates.Problem != "" && p.tree >= 8) { cur.tree = p.tree; Abort("the states can't be used: " + PawnStates.Problem); return; } }
            if (p.tree > 1 && p.tree < 7 && !PawnWatch.Installed) { PawnTableLog.Open("putting the tree in"); PawnTree.Built = true; PawnWatch.Install(SetStatus); }
            if (p.tree == 6) { PawnTableLog.Open("putting the counters in"); PawnWatch.AgainCounting(SetStatus); }
            if (p.resting > 0) { savedResting ??= S.speedResting; S.speedResting = p.resting == 2; } else PutRestingBack();
            if (p.beauty > 0) { if (!savedBeauty.HasValue) { savedBeauty = S.speedBeauty; savedStyle = S.speedStyle; } S.speedBeauty = S.speedStyle = p.beauty == 2; } else PutBeautyBack();
            if (randCheck) RandWatch.RunStart((p.background ? "background " : "foreground ") + (index + 1));
            FireTest.Reset(); CombatTest.Reset();
            Optimizations.Set(cur.on);
            StatCacheFixes.ResetOtherCheck();
            // start every run from the same clean memory, whichever way it is measured; what is still alive here, at
            // the main menu with no game, is what earlier games left behind (it should stay the same run after run).
            // The previous game is let go here in both modes: a run with the optimizations off ends without the mod's
            // clean-up, so the next run (often one with them on) started with ~200 MB of the old game still alive.
            if (Current.Game == null && !LeakFixes.keep) { try { LeakFixes.ForgetGame(); ForgetOldGames.ForgetAll(); } catch { } }
            if (p.tree >= 20) for (int k = 0; k < 2; k++) { GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true); GC.WaitForPendingFinalizers(); }     // what the run before left is given back to the system
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            try { if (Current.Game == null) cur.menuMb = MemoryReport.Live().liveMb; } catch { }
            try { if (Current.Game == null) { string old = OldGames.Report(oldSearched < 3); if (old != "") { if (old.Contains('\n')) oldSearched++; File.AppendAllText(ReportPath, $"  before run {index + 1}: {old}\n"); } } } catch { }
            MapWork.Parts = MapWork.Usual & ~p.without; Decide.Where = p.scen == BenchScenario.Combat ? "fight" : "colony"; ByTurns.Parts = p.turns; PartsCompare.Checks(p.check); LongTicks.Force = p.longer; PlayWindow.Override = p.tree >= 20 ? p.window : -1; CombatTest.Groups = p.groups > 2 ? p.groups : 2; PlantsFast.NoGround = PlantsFast.OldWalk = PlantsFast.OldClumps = p.plants == 1; PlantsFast.Timed = p.plants == 2; if (p.mapSize > 0) PlantsFast.Zero(); TileOrder.Zero();
            if (PartsCompare.On && JumpTest.On) try { File.AppendAllText(ReportPath, $"  WHERE THE MEMORY IS at the main menu before run {index + 1}:\n" + MemoryMap.Take()); } catch { } BaseCompare.cur = p.tree >= 20 ? new BaseCompare.One { on = p.on, parts = MapWork.Parts, check = p.check, recorded = p.rec, window = p.window, what = p.mapSize > 0 && p.colony ? $"{p.mapSize} x {p.mapSize} map, {p.people} colonists" : p.mapSize > 0 ? $"new {p.mapSize} x {p.mapSize} map" + (p.plants == 1 ? ", plants as before" : p.plants == 2 ? ", plants timed" : "") : (p.scen == BenchScenario.Combat ? p.groups > 2 ? $"big save, fight of 700 colonists against {p.groups - 1} x 350 raiders, all enemies" : "big save, fight 350 against 350" : "big save, 350 colonists") + (p.ticks > 0 ? $", {p.ticks:N0} ticks" : ""), menu = MemorySnap.Take("at the main menu before it", null) } : null;
            if (p.longer && BaseCompare.cur != null) BaseCompare.cur.what += ", 90 ms of game per picture";
            status = $"run {cur.number} of {plan.Count} ({Label(cur)}): starting the colony";
            Log.Message("[Gone to Plaid] Benchmark " + status + ".");
            errorsSeen = 0;
            StepTimes.Reset(); StepGc.Reset(); ListerAddMeter.Reset(); ListerAddMeter.On = S.benchMeters;   // slows map generation: only when asked for ("meters on")
            ColonyBuilder.Reset();
            phase = Phase.Starting;
            contention0 = Monitor.LockContentionCount;
            AllocSampler.Reset();
            StartRecording("gen");
            FullProfile.Prepare(cur.prof, ProfWhat(cur));
            PeakMemory.Start();
            total.Restart();
            if (cur.tree > 0 && cur.colony && cur.mapSize == 0 && LoadBench.Exists(LoadBench.DefaultSave))
            {
                // the same start for every run: the large colony, loaded
                Current.ProgramState = ProgramState.Entry; cur.fromSave = true;
                GameDataSaveLoader.LoadGame(cur.tree == 12 && LoadBench.Exists(PawnEvents.SaveName) ? PawnEvents.SaveName : LoadBench.DefaultSave);
                return;
            }
            StartColony(cur.makeSave ? 1f : 0.3f);
        }

        static readonly System.Reflection.MethodInfo randState = AccessTools.PropertySetter(typeof(Rand), "StateCompressed");
        internal static void SetRand(ulong x) { try { randState?.Invoke(null, new object[] { x }); } catch { } }
        static string Label(Run r) => (r.makeSave ? "making the large save, " : r.colony ? (r.scen == BenchScenario.Combat ? "fight" : r.scen.ToString().ToLowerInvariant()) + (r.probe ? " probe" : "") + ", " : "") + (r.mapSize > 0 ? r.mapSize + "x" + r.mapSize + ", " : "") + "optimizations " + (r.on ? "ON" : "OFF") + (r.prof > 0 ? ", " + FullProfile.Name(r.prof) : "") + (r.tree > 0 ? (r.tree == 2 ? PawnTree.Full ? ", the full tree" : ", the tree" : r.tree == 4 ? ", the full tree, the pawns' own fields emptied" : r.tree == 7 ? ", states table not used" : r.tree == 8 ? ", states table for walks" : r.tree == 20 ? ", the base game" : r.tree == 21 ? ", everything on" : r.tree == 22 ? PartsCompare.On ? ", new parts switched on: " + PartsCompare.Name(MapWork.Parts) : ", as in normal play" : r.tree == 16 ? ", searches the game's way" : r.tree == 17 ? ", searches with maps" : r.tree == 13 ? ", as it is now" : r.tree == 14 ? ", tile table kept up" : r.tree == 15 ? ", tile events, every tile compared" : r.tree == 10 ? ", states table and lists not copied" : r.tree == 11 ? ", rare events, everything compared" : r.tree == 12 ? ", the save made after the events, everything compared" : r.tree == 9 ? ", states table for walks and single questions" : r.tree == 5 ? ", the full tree with short ways" : r.tree == 6 ? ", the full tree with short ways, own fields emptied, counters in" : r.tree == 3 ? ", methods changed, no tree" : ", untouched") + (r.rec ? ", CPU recorded" : "") : r.table > 0 ? ", " + PawnStore.Name(r.table - 1) : "") + (r.resting > 0 ? (r.resting == 2 ? ", parts at rest passed by" : ", parts at rest gone through") : "") + (r.beauty > 0 && r.on ? (r.beauty == 2 ? ", kept cell values on" : ", kept cell values off") : "") + (r.storageMode >= 0 ? ", storage: " + StorageModes.ModeName(r.storageMode) : "");

        static void StartRecording(string what)
        {
            if (!S.benchRecord && !(cur.rec && (what != "gen" || cur.prof > 0 && cur.mapSize > 0))) return;
            if (Recorder.Recording) Recorder.Stop();
            Recorder.Start("run" + cur.number + "-" + (cur.on ? "on" : "off") + "-" + what + (cur.tree > 0 ? "-tree" + cur.tree : ""));
        }
        static void StopRecording()
        {
            if (!Recorder.Recording) return;
            var f = Recorder.Stop();
            if (f != null && cur != null) cur.recordings += (cur.recordings.Length > 0 ? ", " : "") + Path.GetFileName(f);
        }

        // The game's own quick start (the developers' "quicktest"), with everything that is normally random fixed:
        // the world seed, the starting tile and colonists (picked from one fixed random sequence), the map size.
        static void StartColony(float coverage)
        {
            string seed = S.benchSeed;
            int size = Math.Max(50, cur != null && cur.mapSize > 0 ? cur.mapSize : S.benchMapSize);
            LongEventHandler.QueueLongEvent(() =>
            {
                Rand.PushState(GenText.StableStringHash(seed));
                try
                {
                    Current.ProgramState = ProgramState.Entry;
                    Game.ClearCaches();
                    Current.Game = new Game();
                    Current.Game.InitData = new GameInitData();
                    Current.Game.Scenario = ScenarioDefOf.Crashlanded.scenario;
                    Find.Scenario.PreConfigure();
                    Current.Game.storyteller = new Storyteller(StorytellerDefOf.Cassandra, DifficultyDefOf.Rough);
                    var w = Stopwatch.StartNew();
                    Current.Game.World = WorldGenerator.GenerateWorld(coverage, seed, OverallRainfall.Normal, OverallTemperature.Normal, OverallPopulation.Normal, LandmarkDensity.Normal, null, 0.05f);
                    cur.worldS = w.Elapsed.TotalSeconds;
                    Find.GameInitData.startingTile = PickTile(seed);
                    if (!Find.GameInitData.startingTile.Valid) Find.GameInitData.ChooseRandomStartingTile();
                    SetMapSize(size);
                    Find.Scenario.PostIdeoChosen();
                }
                finally { Rand.PopState(); }
                LongEventHandler.ExecuteWhenFinished(() =>
                {
                    // what the colonist screen's Start button does
                    LongEventHandler.QueueLongEvent(() =>
                    {
                        Find.GameInitData.PrepForMapGen();
                        Find.GameInitData.startedFromEntry = true;
                        Find.Scenario.PreMapGenerate();
                    }, "Play", "GeneratingMap", !Foreground, null);
                });
            // In the background, the world's random numbers interleave with the loading screen's (tips, sounds) on the
            // main thread, so factions, starting pawns and gear could differ between runs, and with them the map.
            // In the foreground nothing else draws random numbers while it runs.
            }, "GeneratingWorld", !Foreground, e => { Log.Error("[Gone to Plaid] Benchmark world generation failed: " + e); Abort("world generation failed"); });
        }

        // The same tile every time, without random numbers (the loading screen's random tips run on another thread and can
        // move the shared random sequence): of the temperate forest tiles a colony may start on, preferring large hills,
        // the one whose number hashes lowest with the seed.
        static PlanetTile PickTile(string seed) => PickTile(seed, BiomeDefOf.TemperateForest);
        internal static PlanetTile PickTile(string seed, BiomeDef biome, Hilliness hills = Hilliness.LargeHills)
        {
            var grid = Find.WorldGrid; var layer = grid.Surface;
            int h = GenText.StableStringHash(seed);
            PlanetTile best = PlanetTile.Invalid; long bestScore = long.MaxValue;
            for (int i = 0; i < layer.TilesCount; i++)
            {
                var t = new PlanetTile(i, layer);
                Tile tile;
                try { tile = grid[t]; } catch { continue; }
                if (tile == null || biome != null && tile.PrimaryBiome != biome) continue;
                if (tile.hilliness == Hilliness.Impassable || tile.hilliness == Hilliness.Undefined) continue;
                if (!TileFinder.IsValidTileForNewSettlement(t)) continue;
                long score = (uint)Gen.HashCombineInt(h, i) + (tile.hilliness == hills ? 0L : 1L << 33);
                if (score < bestScore) { bestScore = score; best = t; }
            }
            return best;
        }

        // Better Map Sizes reads a custom size when the game's map size is -1; without it the size is set directly.
        internal static void SetMapSize(int size)
        {
            // the game's own sizes (and its two test sizes) the game's own way
            if (Dialog_AdvancedGameConfig.MapSizes.Contains(size) || size == 350 || size == 400)
            {
                var c = Named.Type("CustomMapSizes.CustomMapSizesMain");
                if (c != null) { try { AccessTools.Field(c, "mapWidth").SetValue(null, size); AccessTools.Field(c, "mapHeight").SetValue(null, size); } catch { } }
                Find.GameInitData.mapSize = size;
                return;
            }
            var t = Named.Type("CustomMapSizes.CustomMapSizesMain");
            if (t != null)
            {
                try
                {
                    AccessTools.Field(t, "mapWidth").SetValue(null, size);
                    AccessTools.Field(t, "mapHeight").SetValue(null, size);
                    AccessTools.Field(t, "mapWidthBuffer")?.SetValue(null, size.ToString());
                    AccessTools.Field(t, "mapHeightBuffer")?.SetValue(null, size.ToString());
                    Find.GameInitData.mapSize = -1;
                    return;
                }
                catch (Exception e) { Log.Warning("[Gone to Plaid] Better Map Sizes didn't take the size: " + e.Message); }
            }
            Find.GameInitData.mapSize = size;
        }

        static void Abort(string why)
        {
            status = "stopped: " + why;
            StopRecording(); FullProfile.Abort(); profTold = ""; shortPlay = false;
            File.AppendAllText(ReportPath, "Run " + (cur?.number ?? 0) + " stopped: " + why + "\n");
            plan = null; phase = Phase.None;
            if (randCheck) { RandWatch.End(); randCheck = false; }
            if (savedStorageMode >= 0) { S.storageMode = savedStorageMode; savedStorageMode = -1; }
            ListerAddMeter.On = false; PeakMemory.Stop(); PutBeautyBack(); PutRestingBack(); PawnTableTest.End(); PawnTableTest.SameNumbers(false); PawnWatch.End(); PawnTree.End(); PawnFast.End(); PawnStates.End(); PawnEvents.End(); MapTiles.End(); TileEvents.End(); MapSearch.End(); FrameSplit.On = false; BaseCompare.Forget(); PawnStates.Mode = 0; ListCopies.Off = ListCopies.Verify = PawnStates.Every = false;
            ColonyBuilder.Active = false; FireTest.AllowFire = false; Metrics.On = false; Probe.Stop();
            RestorePause();
            // back to the main menu, so whatever is queued next can start by itself
            if (Current.ProgramState == ProgramState.Playing) { try { Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; GenScene.GoToMainMenu(); } catch { } }
        }

        // ---------------------------------------------------------------- every frame
        // The game doesn't start a loading step until its loading window has been painted once, and the engine paints
        // nothing while the screen is off or locked or the window is minimized: a benchmark left alone then waited until
        // the screen came back (round 10: 19 minutes). While a benchmark runs, a step that has waited 2 s for its window
        // is let go without it.
        static readonly FieldInfo currentEventF = AccessTools.Field(typeof(LongEventHandler), "currentEvent");
        static FieldInfo displayedF; static MethodInfo waitsM;
        static object waitingFor; static long waitingSince; static bool unseenOff; internal static int unseen;
        static void DontWaitForScreen()
        {
            if (unseenOff || (plan == null && job == null)) { waitingFor = null; return; }
            try
            {
                var e = currentEventF.GetValue(null);
                if (e == null) { waitingFor = null; return; }
                displayedF ??= AccessTools.Field(e.GetType(), "alreadyDisplayed");
                waitsM ??= AccessTools.PropertyGetter(e.GetType(), "ShouldWaitUntilDisplayed");
                if (!(bool)waitsM.Invoke(e, null)) { waitingFor = null; return; }
                if (!ReferenceEquals(e, waitingFor)) { waitingFor = e; waitingSince = Stopwatch.GetTimestamp(); return; }
                if (Stopwatch.GetTimestamp() - waitingSince < 2 * Stopwatch.Frequency) return;
                displayedF.SetValue(e, true);
                waitingFor = null;
                if (unseen++ == 0) Log.Message("[Gone to Plaid] Benchmark: the screen is off or locked, or the window minimized; loading goes on without it.");
            }
            catch (Exception ex) { unseenOff = true; Log.Warning("[Gone to Plaid] Benchmark can't load with the screen off: " + ex.Message); }
        }

        static int screenLook; static bool screenWanted; static float playedFrom = -1;
        internal static void Frame()
        {
            StartupReport.Frame(); if (Outlines.Busy) Outlines.Frame();
            if (Night.Active) { if (Night.Quitting) return; Guard.Beat(); } if (WarmCode.learning && Current.ProgramState == ProgramState.Playing && !LongEventHandler.ShouldWaitForEvent && Find.TickManager != null) { if (playedFrom < 0) playedFrom = Time.realtimeSinceStartup; else if (Time.realtimeSinceStartup - playedFrom > 20) WarmCode.Playing(); }
            if (screenLook-- <= 0) { screenLook = 60; screenWanted = Running || Current.ProgramState == ProgramState.Entry && BenchQueue.AnyPending(); } ScreenOff.Frame(screenWanted || Running);
            DontWaitForScreen();
            if (job != null)
            {
                try { if (job.Frame()) job = null; }
                catch (Exception e)
                {
                    Log.Error("[Gone to Plaid] Benchmark: " + e);
                    try { job.Abort("an error in the benchmark itself (" + e.Message + ")"); } catch { }
                    status = "stopped: " + e.Message; job = null;
                }
                return;
            }
            if (plan == null) { BenchQueue.Poll(); return; }
            if (cur == null) return;
            try
            {
                switch (phase)
                {
                    case Phase.Starting:
                        if (Current.ProgramState != ProgramState.Playing || LongEventHandler.ShouldWaitForEvent || Find.CurrentMap == null) return;
                        cur.startS = total.Elapsed.TotalSeconds;
                        cur.startErrors = errorsSeen;
                        cur.contentionGen = Monitor.LockContentionCount - contention0;
                        cur.allocGen = AllocSampler.Top(10);
                        StopRecording(); string made = FullProfile.Made(cur.mapSize > 0 ? "making a new map" : "loading the save"); if (made.Length > 0) File.AppendAllText(ReportPath, made);
                        Snapshot(Find.CurrentMap);
                        foreach (var kv in StepTimes.Top(40)) cur.steps[kv.Key] = kv.Value;
                        ListerAddMeter.On = false; PeakMemory.Stop(); cur.peakGenMb = PeakMemory.PeakPrivMb;
                        cur.genMeters = "GC by step (gen 0/1/2 collections, pause): " + StepGc.Top(10) + "\n    " + ListerAddMeter.Describe() + "\n    making the map, " + PeakMemory.Describe();
                        if (BaseCompare.cur != null) { var o = BaseCompare.cur; o.startS = cur.startS; o.makeS = cur.mapS; o.startCommitted = PeakMemory.StartPrivMb; o.peakMakeCommitted = PeakMemory.PeakPrivMb; o.peakMakeWorking = PeakMemory.PeakWsMb; o.peakMakeHeap = PeakMemory.PeakHeapMb; var ts = Stopwatch.StartNew(); o.start = MemorySnap.Take("once it can be played", Find.CurrentMap); o.lostS = ts.Elapsed.TotalSeconds; if (cur.tree == 21 && !cur.colony) { PawnStates.Begin(); MapSearch.Begin(); } }
                        if (randCheck) RandWatch.RunGenerated(cur.Fingerprint);
                        if (!pauseSaved) { savedPause = Prefs.AutomaticPauseMode; pauseSaved = true; }
                        Prefs.AutomaticPauseMode = AutomaticPauseMode.Never;
                        if (cur.colony)
                        {
                            stageTargets = plan[index].people > 0 ? new List<int> { plan[index].people } : cur.tree >= 20 ? new List<int> { 350 } : cur.methods && cur.scen == BenchScenario.Combat ? new List<int> { 100 } : cur.table > 0 ? new List<int> { 350 } : StageList(cur.scen); stageIndex = 0;
                            phase = Phase.ColonyBuild;
                            status = $"run {cur.number} of {plan.Count} ({Label(cur)}): building the colony";
                            return;
                        }
                        phase = Phase.Warmup; phaseClock.Restart();
                        status = $"run {cur.number} of {plan.Count} ({Label(cur)}): settling";
                        break;
                    case Phase.Warmup:
                        KeepRunning();
                        if (phaseClock.Elapsed.TotalSeconds < (cur.tree >= 20 ? 5 : S.benchWarmupSeconds)) return;
                        phase = Phase.Measure;
                        BeginMeasure("play");
                        break;
                    case Phase.Measure:
                        {
                            KeepRunning();
                            FrameSplit.Frame(); FullProfile.PlayFrame(); frameSum += Time.unscaledDeltaTime; frames++;
                            Metrics.Frame(Find.CurrentMap);
                            double secs = phaseClock.Elapsed.TotalSeconds;
                            status = $"run {cur.number} of {plan.Count} ({Label(cur)}): measuring play {secs:0}/{S.benchPlaySeconds} s";
                            if (secs < (plan[index].secs > 0 ? plan[index].secs : shortPlay ? 4 : cur.tree >= 20 ? 60 : S.benchPlaySeconds)) return;
                            EndMeasure(secs, out cur.tps, out cur.msPerTick, out cur.gcPer1k, out cur.pausePer1k, out long ticks, out cur.contentionPlay);
                            cur.peakPlayMb = PeakMemory.PeakPrivMb;
                            cur.ticks = ticks; cur.frameMs = frames > 0 ? frameSum * 1000.0 / frames : 0;
                            if (cur.tree >= 20) { cur.errors = errorsSeen; SnapPlayed(secs, ticks, cur.msPerTick, cur.tps, cur.pausePer1k); break; }
                            cur.metrics = Metrics.End(ticks);
                            cur.gcCount = GC.CollectionCount(0) - gc0; cur.gcFull = GC.CollectionCount(2) - gc2; cur.gcPauseMs = (GC.GetTotalPauseDuration() - pause0).TotalMilliseconds;
                            cur.errors = errorsSeen;
                            cur.allocPlay = AllocSampler.Top(10);
                            AfterPlay(Find.CurrentMap);
                            if (index == plan.Count - 1) cur.thingTest = RuntimeChecks.ThingTest(Find.CurrentMap);
                            runs.Add(cur);
                            WriteRun(cur);
                            Leave();
                            break;
                        }
                    case Phase.ColonyBuild:
                        {
                            var map = Find.CurrentMap;
                            int target = stageTargets[stageIndex];
                            if (cur.tree == 20 || cur.tree == 22) PawnTableLog.Open(cur.tree == 20 ? "the base game" : "as in normal play"); else if (cur.tree >= 7) { if (cur.tree >= 8) { PawnTableLog.Open("the states"); PawnStates.Begin(); if (cur.tree == 11) PawnEvents.Begin(map); if (cur.tree == 14 || cur.tree == 15) MapTiles.Begin(); if (cur.tree == 17 || cur.tree == 21) MapSearch.Begin(); if (cur.tree == 15) { MapTiles.Check(); TileEvents.Begin(map); } } } else if (cur.tree >= 5) { PawnTableLog.Open("the tree with short ways"); if (cur.tree == 6) PawnFastAccess.Ready(); PawnFast.Begin(); } else if (cur.tree == 2 || cur.tree == 4) { PawnTableLog.Open("the tree"); PawnTree.Begin(); if (!cur.rec && cur.tree == 2) PawnAccess.Ready(); } else if (cur.methods && cur.tree == 0) PawnWatch.Begin();
                            stage = new Stage { target = target };
                            var sw = Stopwatch.StartNew();
                            int seed = GenText.StableStringHash(S.benchSeed) ^ (target * 7919);
                            switch (cur.scen)
                            {
                                case BenchScenario.Fire:
                                    if (stageIndex == 0) ColonyBuilder.GrowTo(map, S.fireColonists, GenText.StableStringHash(S.benchSeed) ^ (S.fireColonists * 7919));
                                    else ColonyBuilder.Active = true;
                                    FireTest.Setup(map, target, seed);
                                    break;
                                case BenchScenario.Combat:
                                    ColonyBuilder.Active = true; ColonyBuilder.CalmNow(map);
                                    CombatTest.Setup(map, target, seed); if (BaseCompare.cur != null) BaseCompare.cur.crowd = CombatTest.Crowd;
                                    break;
                                default:
                                    if (cur.fromSave) { ColonyBuilder.Active = true; ColonyBuilder.CalmNow(map); } else ColonyBuilder.GrowTo(map, target, seed);
                                    break;
                            }
                            if (cur.tree > 0) SetRand(20261223);      // the same random numbers from here on
                            stage.buildS = sw.Elapsed.TotalSeconds;
                            phase = Phase.ColonySettle; phaseClock.Restart(); settleTick0 = Find.TickManager.TicksGame;
                            stage.startHour = GenLocalDate.HourOfDay(map);
                            if (cur.probe && stageIndex == 0) Probe.Start();
                            status = $"run {cur.number} of {plan.Count} ({Label(cur)}): {StageLabel(cur.scen, target)}, settling";
                            break;
                        }
                    case Phase.ColonySettle:
                        {
                            KeepRunning();
                            // settle and measure by in-game ticks, so every run is at the same in-game time at each size
                            int settled = Find.TickManager.TicksGame - settleTick0;
                            int want = SettleTicks(cur.scen);
                            status = $"run {cur.number} of {plan.Count} ({Label(cur)}): {StageLabel(cur.scen, stage.target)}, settling {settled:N0}/{want:N0} ticks";
                            if (settled < want && phaseClock.Elapsed.TotalSeconds < 900) return;
                        }
                        if (cur.makeSave)
                        {
                            // no measuring: on to the next size, and after the last one save
                            stageIndex++;
                            if (stageIndex < stageTargets.Count && !stopAfter) { phase = Phase.ColonyBuild; return; }
                            SaveLarge(Find.CurrentMap);
                            return;
                        }
                        phase = Phase.ColonyMeasure;
                        if (cur.table > 0) PawnTableTest.Begin(Find.CurrentMap, cur.table);
                        BeginMeasure(cur.scen.ToString().ToLowerInvariant() + stage.target);
                        break;
                    case Phase.Views:
                        if (JumpTest.On && cur.prof == 0) { if (JumpTest.Frame()) { profTold += JumpTest.Text(); SnapDone(); } }
                        else if (cur.prof > 0 ? FullProfile.TourFrame() : BaseCompare.ViewFrame()) SnapDone();
                        break;
                    case Phase.ColonyMeasure:
                        {
                            KeepRunning();
                            FrameSplit.Frame(); FullProfile.PlayFrame(); frames++;
                            Metrics.Frame(Find.CurrentMap);
                            double secs = phaseClock.Elapsed.TotalSeconds;
                            int measured = Find.TickManager.TicksGame - tick0;
                            int want = plan[index].ticks > 0 ? plan[index].ticks : FullProfile.IsTour(cur.prof) ? 600 : cur.tree == 11 ? PawnEvents.Ticks : cur.tree == 12 ? PawnEvents.After : cur.tree == 15 ? TileEvents.Ticks : cur.tree >= 20 ? (cur.scen == BenchScenario.Colony ? 5000 : 2500) : cur.methods && cur.scen == BenchScenario.Colony ? 5000 : cur.table > 0 && !cur.methods ? PawnTableTest.Ticks : MeasureTicks(cur.scen);
                            status = $"run {cur.number} of {plan.Count} ({Label(cur)}): {StageLabel(cur.scen, stage.target)}, measuring {measured:N0}/{want:N0} ticks ({secs:0} s)";
                            if (measured < want && secs < 1800) return;
                            var map = Find.CurrentMap;
                            EndMeasure(secs, out stage.tps, out stage.msPerTick, out stage.gcPer1k, out stage.pausePer1k, out long stageTicks, out stage.contention);
                            if (cur.tree >= 20) { cur.errors = errorsSeen; SnapPlayed(secs, stageTicks, stage.msPerTick, stage.tps, stage.pausePer1k); break; }
                            double wholeRun = total.Elapsed.TotalSeconds; string tableReport = cur.table > 0 ? PawnTableTest.Report(stageTicks) : "";
                            // the small questions and the access times are asked after the measured part, while the tree is still there
                            if (cur.tree > 0) { PawnTree.Count = PawnTree.Rec = PawnFast.Count = PawnFast.Rec = false; PawnProbe.Run(Find.CurrentMap, Label(cur)); }
                            if (cur.tree >= 7) { if (cur.tree >= 8) { PawnStates.Check(); PawnStates.EnemyWalk(Find.CurrentMap); tableReport += PawnStates.Report(); if (cur.tree == 11) { tableReport += PawnEvents.Report(); PawnEvents.End(); } if (cur.tree == 17) { PawnTableLog.Step("checking every map"); MapSearch.Check(); tableReport += MapSearch.Report(stageTicks); if (index == plan.Count - 1) tableReport += CostProbe.Run(Find.CurrentMap); MapSearch.End(); } if (cur.tree == 14 || cur.tree == 15) { MapTiles.Check(); MapTiles.Time(Find.CurrentMap); tableReport += MapTiles.Report() + (cur.tree == 15 ? TileEvents.Report() : MapTiles.Layouts(Find.CurrentMap)); MapTiles.End(); TileEvents.End(); } if (cur.tree == 9) { PawnTableLog.Step("walks through all pawns"); PawnStates.Walk(Find.CurrentMap, Label(cur)); } tableReport += PawnStates.WalkReport(); PawnStates.End(); } LaterRemovals.Tidy(); tableReport += ListCopies.Report(); } else
                            if (cur.tree >= 5) { tableReport += PawnFast.Report(); if (cur.tree == 6) { PawnTableLog.Step("measuring how long it takes to get at the data"); tableReport += PawnFastAccess.Measure(); } PawnFast.End(); } else
                            if (cur.tree == 2 || cur.tree == 4) { tableReport += PawnTree.Report(); if (!cur.rec && cur.tree == 2) { PawnTableLog.Step("measuring how long it takes to get at the data"); tableReport += PawnAccess.Measure(); } PawnTree.End(); } else if (cur.methods && cur.tree == 0) { tableReport += PawnWatch.Report(); PawnWatch.End(); }
                            if (cur.tree > 0) { treeTimes.Add((Label(cur), cur.scen, cur.tree, cur.rec, secs, wholeRun, stageTicks, stage.msPerTick, Find.CurrentMap.mapPawns.AllPawnsSpawnedCount)); tableReport += PawnProbe.Report() + TreeTimes(); PawnTableTest.SameNumbers(false); }
                            PawnTableTest.End();
                            stage.metrics = Metrics.End(stageTicks);
                            stage.storage = StorageModes.Describe();
                            stage.peak = lastPeak;
                            stage.beautyUs = BeautyTiming.Us; stage.beautyPerTick = BeautyTiming.UsPerTick(stageTicks); stage.beautyCalls = BeautyTiming.calls;
                            stage.styleUs = StyleTiming.Us; stage.stylePerTick = StyleTiming.UsPerTick(stageTicks); stage.styleCalls = StyleTiming.calls;
                            stage.storageUs = StorageModes.searches > 0 ? StorageModes.ticksSpent * 1e6 / Stopwatch.Frequency / StorageModes.searches : 0;
                            stage.storageFoundPct = StorageModes.searches > 0 ? StorageModes.found * 100.0 / StorageModes.searches : 0;
                            stage.storageDist = StorageModes.found > 0 ? StorageModes.distSum / StorageModes.found : 0;
                            stage.storageMsPer1k = StorageModes.ticksSpent * 1000.0 / Stopwatch.Frequency / Math.Max(1, stageTicks / 1000.0);
                            if (cur.probe) { Probe.On = false; stage.probe = Probe.Report(stageTicks, frames); }
                            stage.info = cur.scen == BenchScenario.Fire ? FireTest.Describe(map) : cur.scen == BenchScenario.Combat ? CombatTest.Describe(map) : "";
                            stage.colonists = ColonyBuilder.Colonists(map);
                            stage.things = map.listerThings.AllThings.Count;
                            stage.jobs = ColonyBuilder.Jobs(map);
                            stage.liveMb = LiveMb();
                            cur.stages.Add(stage);
                            string head = cur.scen == BenchScenario.Colony ? $"colony {stage.colonists} colonists ({stage.target} wanted, from {stage.startHour}:00)" : $"{StageLabel(cur.scen, stage.target)}, {stage.colonists} colonists (from {stage.startHour}:00)";
                            File.AppendAllText(ReportPath, $"    {head}, {stage.things:N0} things: {stage.tps:0} ticks/s, {stage.msPerTick:0.000} ms per tick, GC {stage.gcPer1k:0.00} per 1000 ticks ({stage.pausePer1k:0.0} ms), live memory {stage.liveMb:N0} MB ({lastMem}), lock waits {stage.contention:N0}, set up in {stage.buildS:0.0} s; doing: {stage.jobs}\n"
                                + (stage.info.Length > 0 ? "      " + stage.info + "\n" : "")
                                + "      " + stage.storage + "; " + AcceptCache.Describe() + "\n"
                                + $"      beauty looks {stage.beautyCalls:N0}, {stage.beautyUs:0.00} µs each, {stage.beautyPerTick:0.0} µs per tick; " + BeautyTiles.Describe() + "\n"
                                + $"      style looks {stage.styleCalls:N0}, {stage.styleUs:0.00} µs each, {stage.stylePerTick:0.0} µs per tick; " + StyleTiles.Describe() + "\n      " + RestingParts.Describe() + "; " + DrawNearView.Describe() + "\n"
                                + "      " + stage.peak + "\n"
                                + "      " + stage.metrics + "\n" + stage.probe + tableReport);
                            stageIndex++;
                            if (stageIndex < stageTargets.Count && !stopAfter) { phase = Phase.ColonyBuild; return; }
                            cur.counters = Counters() + "; " + ColonyBuilder.Describe(map) + $"; kept calm: {ColonyBuilder.calmFires:N0} fires, {ColonyBuilder.calmFights:N0} social fights, {ColonyBuilder.calmBreaks:N0} mental breaks";
                            FireTest.AllowFire = false;
                            CombatTest.Reset();   // don't keep the last step's pawns past the run
                            if (cur.probe) Probe.Stop();
                            AfterPlay(map);
                            runs.Add(cur);
                            WriteRun(cur);
                            ColonyBuilder.Active = false;
                            Leave();
                            break;
                        }
                    case Phase.Leaving:
                        if (Current.ProgramState != ProgramState.Entry || Current.Game != null || LongEventHandler.ShouldWaitForEvent) { phaseClock.Restart(); return; }
                        if (phaseClock.Elapsed.TotalSeconds < 3) return;
                        index++;
                        NextRun();
                        break;
                }
            }
            catch (Exception e)
            {
                Log.Error("[Gone to Plaid] Benchmark: " + e);
                Abort("an error in the benchmark itself (" + e.Message + ")");
            }
        }

        static void SaveLarge(Map map)
        {
            status = $"run {cur.number} of {plan.Count} ({Label(cur)}): saving";
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            ColonyBuilder.Active = false;
            PhaseTimes.Reset(); PhaseTimes.On = true;
            TestSaves.MakeRoom(LoadBench.DefaultSave); var sw = Stopwatch.StartNew();
            GameDataSaveLoader.SaveGame(LoadBench.DefaultSave);
            double secs = sw.Elapsed.TotalSeconds; TestSaves.Wrote(LoadBench.DefaultSave);
            PhaseTimes.On = false;
            var fi = new FileInfo(GenFilePaths.FilePathForSavedGame(LoadBench.DefaultSave));
            cur.saved = $"saved \"{LoadBench.DefaultSave}\": {(fi.Exists ? (fi.Length >> 20).ToString("N0") : "?")} MB in {secs:0.00} s ({PhaseTimes.Top(PhaseTimes.Snapshot(), null, 6)}); "
                + $"{ColonyBuilder.Colonists(map)} colonists, {map.listerThings.AllThings.Count:N0} things on the map, {Find.WorldGrid.Surface.TilesCount:N0} surface tiles, tick {Find.TickManager.TicksGame:N0}";
            File.AppendAllText(ReportPath, "    " + cur.saved + "\n");
            cur.counters = ColonyBuilder.Describe(map);
            AfterPlay(map);
            runs.Add(cur);
            WriteRun(cur);
            Leave();
        }

        static void BeginMeasure(string what)
        {
            phaseClock.Restart();
            SameView.Give(); if (cur.tree >= 16) MapSearch.Zero(); if (cur.tree >= 20) { PartsCompare.Zero(); PauseWatch.Begin(); FrameSplit.Begin(); BaseCompare.cur.cpu0 = BaseCompare.Cpu(); }
            tick0 = Find.TickManager.TicksGame; tickWork = 0; tickCount = 0; frameSum = 0; frames = 0;
            gc0 = GC.CollectionCount(0); gc2 = GC.CollectionCount(2); pause0 = GC.GetTotalPauseDuration();
            contention0 = Monitor.LockContentionCount;
            AllocSampler.Reset();
            StorageModes.Reset(); BeautyTiming.Reset(); StyleTiming.Reset(); RestingParts.ResetCounters();
            Metrics.Begin();
            if (cur != null && cur.probe) { Probe.Reset(); Probe.On = true; }
            PeakMemory.Start();
            FullProfile.PlayBegin(); StartRecording(what);
        }
        internal static void KeepGoing() => KeepRunning();
        static string ProfWhat(Run r) => r.mapSize > 0 ? "new big map" : r.scen == BenchScenario.Combat ? CombatTest.Groups > 2 ? "fight of " + CombatTest.Groups + " groups" : "fight" : "colony";

        static string lastPeak = "";
        static void EndMeasure(double secs, out double tps, out double msPerTick, out double gcPer1k, out double pausePer1k, out long ticks, out long contention)
        {
            StopRecording();
            PeakMemory.Stop(); lastPeak = PeakMemory.Describe();
            ticks = Find.TickManager.TicksGame - tick0;
            tps = ticks / secs;
            msPerTick = tickCount > 0 ? tickWork * 1000.0 / Stopwatch.Frequency / tickCount : 0;
            double k = Math.Max(1, ticks) / 1000.0;
            gcPer1k = (GC.CollectionCount(0) - gc0) / k;
            pausePer1k = (GC.GetTotalPauseDuration() - pause0).TotalMilliseconds / k;
            contention = Monitor.LockContentionCount - contention0;
        }

        static void AfterPlay(Map map)
        {
            try { var (a, _) = StatCacheFixes.Count(); cur.statEntries = a; cur.statGone = StatCacheFixes.CountGone(); } catch { }
            if (string.IsNullOrEmpty(cur.counters)) cur.counters = Counters();
            bool before = cur.mapSize > 0; string first = before ? MemoryMap.Take() + "      layout:\n" + LayoutProbe.Take(map) : "";
            cur.liveMb = LiveMb();
            if (!before) return;
            cur.memoryMap = "    memory at the end of play, as it was:\n" + first + "    memory after a full collection:\n" + MemoryMap.Take() + "      layout:\n" + LayoutProbe.Take(map);
            if (S.benchRecord && cur.mapSize <= 1000) cur.memoryMap += "    every object on the heap: " + MemoryMap.Heap("run" + cur.number + "-map" + cur.mapSize + "-heap", 45) + "\n";
        }

        static string lastMem = "";
        // live memory without the free gaps in the heap (the heap's size and its gaps go in the report too)
        static long LiveMb()
        {
            var (live, heap, gaps) = MemoryReport.Live();
            lastMem = $"heap {heap:N0} MB with {gaps:N0} MB of gaps" + (Optimizations.Applied ? "; " + MemoryReport.Mine() : "");
            return live;
        }

        static void Leave()
        {
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            phase = Phase.Leaving; phaseClock.Restart();
            status = $"run {cur.number} of {plan.Count}: back to the main menu";
            GenScene.GoToMainMenu();
        }

        static string Counters()
        {
            if (!cur.on) return "";
            return "list index: " + ListIndex.Summary() + "; water checks skipped " + WaterFreezeFirstCheck.skipped.ToString("N0")
                + "; pawn steps that kept their region lists " + RegionStepSkip.skipped.ToString("N0") + " (changed " + RegionStepSkip.changed.ToString("N0") + ")"
                + "; world object copies reused " + WorldObjectsKeepCopy.reused.ToString("N0") + "; wild plant lists reused " + WildPlantListReuse.reused.ToString("N0") + " (filled " + WildPlantListReuse.filled.ToString("N0") + ")"
                + "; hit points worked out without the cache " + StatCacheFixes.bypassed.ToString("N0") + "; lists grown ahead " + MapGenPresize.grown + "; fleck systems updated in place " + FleckTickInPlace.systems + (FleckTickInPlace.problem != null ? " (" + FleckTickInPlace.problem + ")" : "")
                + "; stat cache: " + StatCacheFixes.lastSweep + "; GC during map generation: " + GcTuning.lastMapGen
                + "; scenario factor lists made " + ScenarioStatFactorParts.rebuilt.ToString("N0") + "; plant sway set " + WindSwayOncePerFrame.applied.ToString("N0") + " times instead of " + WindSwayOncePerFrame.deferred.ToString("N0")
                + "; reach region lists made unique in one pass " + (ReachRegionsUnique.small + ReachRegionsUnique.fast).ToString("N0") + " (" + ReachRegionsUnique.fast.ToString("N0") + " long, " + ReachRegionsUnique.shortened.ToString("N0") + " had duplicates)"
                + (SilhouetteKeyComparer.problem != null ? "; silhouette cache not changed: " + SilhouetteKeyComparer.problem : "")
                + "; ingredient sorts with keys worked out once " + BillIngredientSortKeys.sorts.ToString("N0") + " (" + BillIngredientSortKeys.items.ToString("N0") + " items)"
                + "; storage groups looked at " + StorageSearchPrune.groups.ToString("N0") + ", passed over as too far " + StorageSearchPrune.pruned.ToString("N0") + " (+" + StorageSearchPrune.prunedAfterCheck.ToString("N0") + " after the acceptance check), as full " + StorageSearchPrune.full.ToString("N0") + " (+" + StorageSearchPrune.fullAfterCheck.ToString("N0") + "); full storage: " + StorageRoom.Summary()
                + "; plant walks reused within a cell " + PlantsLowerOrderWalk.reused.ToString("N0") + "; " + PlantClusterGrid.Describe() + "; " + DistrictFlood.Describe()
                + "; fire checks answered before making anything " + FleeFireEarlyOut.skipped.ToString("N0") + "; enemy checks without new objects " + EnemiesNearbyNoAlloc.calls.ToString("N0")
                + "; open-roof counts done in one pass " + OpenRoofFastCount.counts.ToString("N0") + " (" + OpenRoofFastCount.cells.ToString("N0") + " cells; carried on by the game's own code " + OpenRoofFastCount.usual.ToString("N0") + ")"
                + "; children-mood counts without a copy " + YoungstersCountNoCopy.counted.ToString("N0")
                + "; loading: objects made the cached way " + ScribeMakeFast.fast.ToString("N0") + " (the game's way " + ScribeMakeFast.usual.ToString("N0") + "), IDs read directly " + ThingIdFast.fast.ToString("N0") + " (" + ThingIdFast.usual.ToString("N0") + " the game's way), section grids written in one go " + BaseGeometryFast.sections.ToString("N0") + ", spawn checks with nothing to wipe " + WipeCheckFirst.skipped.ToString("N0") + " (something to wipe " + WipeCheckFirst.ran.ToString("N0") + ")"
                + "; reach search: refused regions not asked again " + ReachPieces.refusedSkips.ToString("N0")
                + "; " + LeakFixes.Describe()
                + "; " + PathDataInPlace.Describe() + "; path data: cell connections " + ConnectivityOncePerCell.cells.ToString("N0") + " worked out (the game: " + ConnectivityOncePerCell.wouldHave.ToString("N0") + "), changed-cell set emptied one by one " + PathDeltaSetEmpty.oneByOne.ToString("N0") + " / whole " + PathDeltaSetEmpty.whole.ToString("N0")
                + "; fleck systems drawn in place " + (FleckDrawInPlace.thrown + FleckDrawInPlace.statics).ToString("N0") + ", the usual way " + FleckDrawInPlace.other.ToString("N0")
                + "; lower-order plant walks with reused delegates " + PlantsLowerOrderWalk.asked.ToString("N0") + " (the game's way " + PlantsLowerOrderWalk.fellBack.ToString("N0") + ")"
                + "; world terrain noise: " + WorldTerrainNoiseAhead.last + "; " + WorkScheduler.DescribeAuto()
                + "; " + FriendlyFireCone.Describe()
                + "; hostility trait checks answered at once " + HostilityTraitsFirst.answered.ToString("N0") + " (to the game " + HostilityTraitsFirst.passed.ToString("N0") + ")"
                + "; " + AutoUndraftFirstThreat.Describe()
                + "; " + AutoAttackInRange.Describe()
                + "; " + MostImportantRelationNoAlloc.Describe()
                + "; " + MeshUvsFast.Describe()
                + "; " + FleckCreateInPlace.Describe()
                + "; " + UnspawnedPawnsNoCopy.Describe()
                + "; relation asks answered at once " + RelationQuickNo.quick.ToString("N0") + " (to the game " + RelationQuickNo.passed.ToString("N0") + "), know-each-other checks without closures " + KnowEachOtherNoAlloc.calls.ToString("N0")
                + (GlowCombineFast.Describe().Length > 0 ? "; " + GlowCombineFast.Describe() : "")
                + "; " + ReachPieces.SummaryBoth()
                + "; debug log windows closed " + logWindowsClosed
                + "; benchmark maps made in the foreground " + StepTimes.Patch_MapInForeground.forced;
        }

        static readonly AccessTools.FieldRef<TimeSlower, int> normalSpeedUntil = AccessTools.FieldRefAccess<TimeSlower, int>("forceNormalSpeedUntil");
        public static int logWindowsClosed;
        internal static void KeepRunning()
        {
            // the game drops to normal speed for a while after every shot near a colonist; a benchmark measures the
            // top speed, so that wait is cleared every frame (it changes nothing in the game but its speed)
            try { var ts = Find.TickManager?.slower; if (ts != null) normalSpeedUntil(ts) = 0; } catch { }
            var tm = Find.TickManager;
            if (tm == null) return;
            // close anything that pauses the game (the scenario's opening text, letters opened as dialogs)
            // and the debug log window (it opens by itself on any startup error and then redraws every message each
            // frame: last round it made 9% of all allocations in the big fight, in both modes)
            var ws = Find.WindowStack;
            if (ws != null)
                for (int i = ws.Windows.Count - 1; i >= 0; i--)
                {
                    if (i >= ws.Windows.Count) continue;
                    var w = ws.Windows[i];
                    if (w.forcePause || w is LudeonTK.EditWindow_Log) { if (w is LudeonTK.EditWindow_Log) logWindowsClosed++; ws.TryRemove(w, false); }
                }
            if (tm.CurTimeSpeed != TimeSpeed.Ultrafast) tm.CurTimeSpeed = TimeSpeed.Ultrafast;
        }

        static void RestorePause()
        {
            if (pauseSaved) { Prefs.AutomaticPauseMode = savedPause; pauseSaved = false; }
        }

        static void Snapshot(Map map)
        {
            try
            {
                cur.size = map.Size.x + "x" + map.Size.z;
                cur.tile = map.Tile.tileId.ToString();
                cur.biome = map.Biome?.defName ?? "?";
                cur.features = string.Join(", ", map.TileInfo?.Mutators?.Select(m => m.defName) ?? Enumerable.Empty<string>());
                cur.snapTick = Find.TickManager?.TicksGame ?? -1;
                var filthBy = new Dictionary<string, int>(); var pawnsBy = new Dictionary<string, int>();
                foreach (var t in map.listerThings.AllThings)
                {
                    cur.things++;
                    if (t is Pawn pw) { cur.pawns++; string k = pw.Faction == null ? "wild " + (pw.RaceProps?.Animal == true ? "animals" : "others") : pw.Faction.IsPlayer ? "player" : pw.Faction.def.defName; pawnsBy[k] = pawnsBy.TryGetValue(k, out var a) ? a + 1 : 1; }
                    else if (t is Plant) cur.plants++;
                    else if (t is Filth) { cur.filth++; filthBy[t.def.defName] = filthBy.TryGetValue(t.def.defName, out var b) ? b + 1 : 1; }
                    else if (t is Building) cur.buildings++;
                    else if (t.def.category == ThingCategory.Item) cur.items++;
                }
                cur.filthKinds = string.Join(", ", filthBy.OrderByDescending(k => k.Value).Take(8).Select(k => k.Key + " " + k.Value));
                cur.pawnKinds = string.Join(", ", pawnsBy.OrderByDescending(k => k.Value).Take(8).Select(k => k.Key + " " + k.Value));
            }
            catch { }
            try
            {
                using var p = Process.GetCurrentProcess();
                cur.privMb = p.PrivateMemorySize64 >> 20;
                cur.wsMb = System.Environment.WorkingSet >> 20;
            }
            catch { }
            cur.heapMb = GC.GetGCMemoryInfo().HeapSizeBytes >> 20;
        }

        // ---------------------------------------------------------------- results
        static void WriteRun(Run r)
        {
            var sb = new StringBuilder();
            sb.Append($"Run {r.number} {r.when:HH:mm} {(r.colony ? "colony " : "")}optimizations {(r.on ? "ON " : "OFF")}: world {r.worldS:0.0} s, map {r.mapS:0.0} s, start to play {r.startS:0.0} s");
            if (!r.colony)
                sb.Append($"; play {r.tps:0} ticks/s, {r.msPerTick:0.000} ms per tick, {r.frameMs:0.0} ms per frame, GC {r.gcPer1k:0.00} per 1000 ticks ({r.pausePer1k:0.0} ms per 1000 ticks; {r.gcCount} in all, {r.gcFull} full)");
            sb.Append(ScreenOff.RunTold()); sb.AppendLine($"; memory {(r.menuMb >= 0 ? r.menuMb.ToString("N0") + " MB live at the main menu before it, " : "")}{r.privMb:N0} MB committed at start, {r.liveMb:N0} MB live at the end; lock waits {r.contentionGen:N0} making the map, {r.contentionPlay:N0} playing; errors {r.startErrors} while starting, {r.errors - r.startErrors} while playing");
            sb.AppendLine("    map: " + r.Fingerprint + (r.background ? " (world and map made in the background)" : ""));
            if (randCheck) sb.Append(RandWatch.RunLine());
            if (r.snapTick >= 0) sb.AppendLine($"    counted at game tick {r.snapTick:N0}; filth: {r.filthKinds}; pawns: {r.pawnKinds}");
            sb.AppendLine("    slowest steps: " + string.Join(", ", r.steps.OrderByDescending(k => k.Value).Take(8).Select(k => k.Key + " " + (k.Value / 1000).ToString("0.0") + " s")));
            sb.AppendLine($"    stat cache: {r.statEntries:N0} entries, {r.statGone:N0} of them for things that are gone; memory at the end: {lastMem}");
            if (r.allocGen.Length > 0) sb.AppendLine("    allocated while making the map: " + r.allocGen);
            if (r.genMeters.Length > 0) sb.AppendLine("    " + r.genMeters);
            if (r.memoryMap.Length > 0) sb.Append(r.memoryMap);
            if (!r.colony && lastPeak.Length > 0) sb.AppendLine("    playing, " + lastPeak);
            if (r.allocPlay.Length > 0) sb.AppendLine("    allocated while playing: " + r.allocPlay);
            if (r.metrics.Length > 0) sb.AppendLine("    play: " + r.metrics);
            if (r.counters.Length > 0) sb.AppendLine("    " + r.counters);
            if (r.recordings.Length > 0) sb.AppendLine("    recordings: " + r.recordings);
            if (r.thingTest.Length > 0) sb.AppendLine("    thing test: " + r.thingTest);
            File.AppendAllText(ReportPath, sb.ToString());
        }

        static double Median(IEnumerable<double> xs) { var l = xs.OrderBy(x => x).ToList(); if (l.Count == 0) return double.NaN; return l.Count % 2 == 1 ? l[l.Count / 2] : (l[l.Count / 2 - 1] + l[l.Count / 2]) / 2; }

        static void Finish()
        {
            RestorePause();
            ColonyBuilder.Active = false;
            if (Recorder.Recording) Recorder.Stop();
            var sb = new StringBuilder(); if (BaseCompare.all.Count > 0) { sb.Append(planKind == "full profile" ? FullProfile.Table() : planKind == SizesKind ? SizesCompare.Table(BaseCompare.all) : PartsCompare.On ? PartsCompare.Table(BaseCompare.all) : BaseCompare.Table()); FullProfile.Forget(); BaseCompare.Forget(); } PartsCompare.On = false; CombatTest.Groups = 2; PlantsFast.NoGround = PlantsFast.OldWalk = PlantsFast.OldClumps = PlantsFast.Timed = false; PlayWindow.Override = -1; PartsCompare.Basis = 0; PartsCompare.Checks(false); MapWork.Parts = MapWork.Usual;
            var sized = runs.Where(r => r.mapSize > 0 && r.tree < 20).ToList();
            if (sized.Count > 0)
            {
                sb.AppendLine("MAP SIZE RESULT (middle values; peak = committed memory at its highest, making the map / playing):");
                foreach (var g in sized.GroupBy(r => r.mapSize).OrderBy(g => g.Key))
                {
                    string Side(List<Run> rs) => rs.Count == 0 ? "-" : $"map {Median(rs.Select(r => r.mapS)),6:0.0} s, playable {Median(rs.Select(r => r.startS)),6:0.0} s, {Median(rs.Select(r => r.tps)),5:0} ticks/s ({Median(rs.Select(r => r.msPerTick)):0.000} ms/tick), peak {Median(rs.Select(r => (double)r.peakGenMb)) / 1024:0.0}/{Median(rs.Select(r => (double)r.peakPlayMb)) / 1024:0.0} GB, live {Median(rs.Select(r => (double)r.liveMb)) / 1024:0.0} GB, errors {rs.Sum(r => r.errors)}";
                    var o = g.Where(r => !r.on).ToList(); var n = g.Where(r => r.on).ToList();
                    string gain = o.Count > 0 && n.Count > 0 ? $"  => map {Median(o.Select(r => r.mapS)) / Math.Max(0.01, Median(n.Select(r => r.mapS))):0.0}x faster, play {Median(n.Select(r => r.tps)) / Math.Max(1, Median(o.Select(r => r.tps))):0.00}x" : "";
                    sb.AppendLine($"  {g.Key,4} x {g.Key,-4} ({g.First().things:N0} things, {g.First().pawns:N0} pawns): " + (o.Count > 0 ? "OFF " + Side(o) + " | " : "") + "ON " + Side(n) + gain);
                }
                foreach (var note in sizeNotes) sb.AppendLine("  " + note);
            }
            var mapRuns = runs.Where(r => !r.colony && !r.makeSave && r.mapSize == 0).ToList();
            var off = mapRuns.Where(r => !r.on).ToList(); var on = mapRuns.Where(r => r.on).ToList();
            string Row(string what, Func<Run, double> f, string unit, bool lowerIsBetter, string fmt = "0.0")
            {
                double a = Median(off.Select(f)), b = Median(on.Select(f));
                double change = a != 0 ? (b - a) / a * 100 : 0;
                string better = double.IsNaN(change) || Math.Abs(change) < 1 ? "about the same" : ((change < 0) == lowerIsBetter ? "better" : "worse") + $" by {Math.Abs(change):0}%";
                return $"  {what,-34} off {a.ToString(fmt),9} {unit,-8} on {b.ToString(fmt),9} {unit,-8} {better}";
            }
            string One(string what, IEnumerable<Run> rs, Func<Run, double> f, string unit, string fmt = "0.0") => $"  {what,-34} {Median(rs.Select(f)).ToString(fmt),9} {unit}";
            if (off.Count > 0 && on.Count > 0)
            {
                sb.AppendLine("RESULT (middle value of " + off.Count + " off and " + on.Count + " on runs):");
                sb.AppendLine(Row("world generation", r => r.worldS, "s", true));
                sb.AppendLine(Row("map generation", r => r.mapS, "s", true));
                sb.AppendLine(Row("start to playable", r => r.startS, "s", true));
                sb.AppendLine(Row("play speed", r => r.tps, "ticks/s", false, "0"));
                sb.AppendLine(Row("game work per tick", r => r.msPerTick, "ms", true, "0.000"));
                sb.AppendLine(Row("GC collections per 1000 ticks", r => r.gcPer1k, "", true, "0.00"));
                sb.AppendLine(Row("GC pause per 1000 ticks", r => r.pausePer1k, "ms", true, "0.0"));
                sb.AppendLine(Row("live memory after playing", r => r.liveMb, "MB", true, "N0"));
                sb.AppendLine(Row("lock waits making the map", r => r.contentionGen, "", true, "N0"));
                sb.AppendLine(Row("lock waits playing", r => r.contentionPlay, "", true, "N0"));
                sb.AppendLine("  (time per frame is not compared: at top speed the game fills each frame with ticks up to a time limit)");
                var fps = mapRuns.Select(r => r.Fingerprint).Distinct().ToList();
                sb.AppendLine(fps.Count == 1 ? "  Every run made the same map: " + fps[0] : "  The maps were NOT all the same:\n    " + string.Join("\n    ", fps));
                var steps = off.SelectMany(r => r.steps.Keys).Distinct()
                    .Select(k => (k, a: Median(off.Select(r => r.steps.TryGetValue(k, out var v) ? v : 0)), b: Median(on.Select(r => r.steps.TryGetValue(k, out var v) ? v : 0))))
                    .OrderByDescending(x => x.a).Take(12).ToList();
                sb.AppendLine("  Slowest map generation steps (off -> on): " + string.Join(", ", steps.Select(x => x.k + " " + (x.a / 1000).ToString("0.0") + " -> " + (x.b / 1000).ToString("0.0") + " s")));
            }
            else if (mapRuns.Count > 0)
            {
                var rs = mapRuns;
                sb.AppendLine("RESULT (middle value of " + rs.Count + " runs, optimizations " + (rs[0].on ? "on" : "off") + "):");
                sb.AppendLine(One("map generation", rs, r => r.mapS, "s"));
                sb.AppendLine(One("start to playable", rs, r => r.startS, "s"));
                sb.AppendLine(One("play speed", rs, r => r.tps, "ticks/s", "0"));
                sb.AppendLine(One("game work per tick", rs, r => r.msPerTick, "ms", "0.000"));
                sb.AppendLine(One("GC pause per 1000 ticks", rs, r => r.pausePer1k, "ms"));
                sb.AppendLine(One("live memory after playing", rs, r => r.liveMb, "MB", "N0"));
                var fps = rs.Select(r => r.Fingerprint).Distinct().ToList();
                sb.AppendLine(fps.Count == 1 ? "  Every run made the same map: " + fps[0] : "  The maps were NOT all the same:\n    " + string.Join("\n    ", fps));
                sb.AppendLine("  Slowest map generation steps: " + string.Join(", ", rs.SelectMany(r => r.steps.Keys).Distinct()
                    .Select(k => (k, a: Median(rs.Select(r => r.steps.TryGetValue(k, out var v) ? v : 0)))).OrderByDescending(x => x.a).Take(12).Select(x => x.k + " " + (x.a / 1000).ToString("0.0") + " s")));
            }
            if (runs.Any(r => r.menuMb >= 0))
                sb.AppendLine("  Live memory at the main menu before each run (what earlier games left behind; it should not grow): "
                    + string.Join(", ", runs.Where(r => r.menuMb >= 0).Select(r => r.number + (r.on ? " on " : " off ") + r.menuMb.ToString("N0") + " MB")));
            foreach (var r in runs.Where(r => r.makeSave)) sb.AppendLine("LARGE SAVE: " + r.saved);
            foreach (BenchScenario sc in Enum.GetValues(typeof(BenchScenario)))
            {
                var col = runs.Where(r => r.colony && r.tree < 20 && !r.makeSave && r.scen == sc).ToList();
                if (col.Count == 0) continue;
                string what = sc == BenchScenario.Fire ? "FIRE RESULT (plot size" : sc == BenchScenario.Combat ? "COMBAT RESULT (colonists against as many raiders" : "COLONY RESULT (colonists";
                sb.AppendLine(what + "; ticks per second at each step" + (col.Count > 1 ? ", " + string.Join(" -> ", col.Select(r => (r.on ? "on" : "off") + (r.probe ? " probe" : ""))) : "") + "):");
                var targets = col.SelectMany(r => r.stages.Select(x => x.target)).Distinct().OrderBy(x => x).ToList();
                foreach (var t in targets)
                {
                    var parts = col.Select(r => { var x = r.stages.FirstOrDefault(y => y.target == t); return x == null ? "-" : $"{x.tps:0} ticks/s ({x.msPerTick:0.00} ms/tick, {x.liveMb:N0} MB)"; }).ToList();
                    var ok = col.Select(r => r.stages.FirstOrDefault(y => y.target == t)).ToList();
                    string gain = ok.Count == 2 && ok[0] != null && ok[1] != null && ok[0].tps > 0 && !col[1].probe ? $"   {ok[1].tps / ok[0].tps:0.00}x" : "";
                    sb.AppendLine($"  {StageLabel(sc, t),-18}: " + string.Join("  ->  ", parts) + gain);
                }
            }
            var bm = runs.Where(r => r.beauty > 0).ToList();
            if (bm.Count > 0)
            {
                sb.AppendLine("KEPT CELL VALUES RESULT, beauty and style (middle values; the game as it is | the mod without them | the mod with them):");
                foreach (var t in bm.SelectMany(r => r.stages.Select(x => x.target)).Distinct().OrderBy(x => x))
                {
                    string Side(string name, Func<Run, bool> w)
                    {
                        var xs = bm.Where(w).SelectMany(r => r.stages.Where(x => x.target == t)).ToList();
                        return xs.Count == 0 ? name + " -" : $"{name}: {Median(xs.Select(x => x.tps)):0} ticks/s, {Median(xs.Select(x => x.msPerTick)):0.000} ms/tick, beauty {Median(xs.Select(x => x.beautyUs)):0.00} µs a look, {Median(xs.Select(x => x.beautyPerTick)):0.0} µs per tick, style {Median(xs.Select(x => x.styleUs)):0.00} µs a look, {Median(xs.Select(x => x.stylePerTick)):0.0} µs per tick";
                    }
                    sb.AppendLine($"  {StageLabel(bm[0].scen, t),-18}: " + Side("game", r => !r.on) + "  |  " + Side("mod without", r => r.on && r.beauty == 1) + "  |  " + Side("mod with", r => r.on && r.beauty == 2));
                }
                sb.AppendLine("  " + BeautyTiles.Describe()); sb.AppendLine("  " + StyleTiles.Describe());
            }
            PutBeautyBack();
            var rm = runs.Where(r => r.resting > 0).ToList();
            if (rm.Count > 0)
            {
                sb.AppendLine("PARTS AT REST RESULT (the mod without | with; each run, ms per tick):");
                foreach (var t in rm.SelectMany(r => r.stages.Select(x => x.target)).Distinct().OrderBy(x => x))
                {
                    string Side(int w) { var xs = rm.Where(r => r.resting == w).SelectMany(r => r.stages.Where(x => x.target == t)).Select(x => x.msPerTick).ToList(); return xs.Count == 0 ? "-" : $"{Median(xs):0.000} ({string.Join(", ", xs.Select(x => x.ToString("0.000")))})"; }
                    sb.AppendLine($"  {StageLabel(BenchScenario.Colony, t),-18}: {Side(1)}  |  {Side(2)}");
                }
            }
            PutRestingBack();
            var sm = runs.Where(r => r.storageMode >= 0).ToList();
            if (sm.Count > 0)
            {
                sb.AppendLine("STORAGE SEARCH RESULT (the same colony with each way of picking a storage cell; the last two change where things go, so the colonies drift apart):");
                var targets = sm.SelectMany(r => r.stages.Select(x => x.target)).Distinct().OrderBy(x => x).ToList();
                foreach (var t in targets)
                    sb.AppendLine($"  {StageLabel(BenchScenario.Colony, t),-18}: " + string.Join("  |  ", sm.Select(r =>
                    {
                        var x = r.stages.FirstOrDefault(y => y.target == t);
                        return x == null ? StorageModes.ModeName(r.storageMode) + " -" : $"{StorageModes.ModeName(r.storageMode)}: {x.tps:0} ticks/s, search {x.storageUs:0.0} µs ({x.storageMsPer1k:0} ms per 1000 ticks), found {x.storageFoundPct:0}%, {x.storageDist:0.0} cells away";
                    })));
            }
            if (savedStorageMode >= 0) { S.storageMode = savedStorageMode; savedStorageMode = -1; }
            if (randCheck) { sb.Append(RandWatch.Summary()); RandWatch.End(); randCheck = false; }
            shortPlay = false; if (sb.Length == 0) sb.AppendLine("Done: " + runs.Count + " run(s).");
            File.AppendAllText(ReportPath, sb.ToString());
            LastSummary = sb.ToString();
            status = "finished";
            plan = null; phase = Phase.None;
            Optimizations.Set(PlaidMod.Settings.optimizationsOn);
            Log.Message("[Gone to Plaid] Benchmark finished. Results: " + Shown.Path(ReportPath));
            TestSummaries.AfterBenchmark();
            try { Messages.Message("Benchmark finished. Results are in " + Shown.Path(ReportPath), MessageTypeDefOf.PositiveEvent, false); } catch { }
            // with more queued, no box: it would keep the main menu (and so the next run) waiting for a click
            if (!BenchQueue.AnyPending()) { try { Find.WindowStack.Add(new Dialog_MessageBox("Benchmark finished.\n\n" + sb + "\nSaved to " + Shown.Path(ReportPath))); } catch { } }
        }

        // ---------------------------------------------------------------- hooks (always on)
        internal static int errorsSeen;

        [HarmonyPatch(typeof(Root), nameof(Root.Update))]
        static class Patch_Frame { static void Postfix() => Frame(); }

        [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateMap))]
        static class Patch_MapTime
        {
            static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();
            static void Postfix(long __state) { if (cur != null && phase == Phase.Starting) cur.mapS += (Stopwatch.GetTimestamp() - __state) / (double)Stopwatch.Frequency; }
        }

        [HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
        static class Patch_Tick
        {
            static void Prefix(out long __state) => __state = phase == Phase.Measure || phase == Phase.ColonyMeasure || Night.Timing ? Stopwatch.GetTimestamp() : 0;
            static void Postfix(long __state)
            {
                if (__state == 0) return;
                long d = Stopwatch.GetTimestamp() - __state; if (Night.Timing) { Night.Tick(d); return; }
                tickWork += d; tickCount++;
                Metrics.Tick(d * 1000.0 / Stopwatch.Frequency);
            }
        }

        // No autosaves while the benchmark plays: faster runs reach the autosave sooner, which would count against them.
        [HarmonyPatch(typeof(Autosaver), nameof(Autosaver.AutosaverTick))]
        static class Patch_NoAutosave { static bool Prefix() => !Running; }

        [HarmonyPatch(typeof(Log), nameof(Log.Error), new[] { typeof(string) })]
        static class Patch_Errors { static void Prefix() { if (Running) errorsSeen++; } }

        [HarmonyPatch(typeof(MainMenuDrawer), nameof(MainMenuDrawer.MainMenuOnGUI))]
        static class Patch_MenuButton
        {
            static void Postfix()
            {
                var r = new Rect(12f, 12f, 230f, 34f);
                string label = Running ? "Benchmark: " + (status.Length > 26 ? status.Substring(0, 26) + "…" : status) : "Performance benchmark";
                if (Widgets.ButtonText(r, label)) Find.WindowStack.Add(new BenchWindow());
            }
        }

        [HarmonyPatch(typeof(UIRoot), nameof(UIRoot.UIRootOnGUI))]
        static class Patch_Overlay
        {
            static string boxFor; static float boxText;
            static void Postfix()
            {
                if (!Running || Find.WindowStack == null || (Current.ProgramState != ProgramState.Playing && Current.ProgramState != ProgramState.Entry)) return;
                // Drawn as a top-layer window in the middle of the screen, so the colonist bar, the dev-mode buttons
                // and other windows can't cover it. Called before the play UI draws the window stack, so it shows
                // in the same frame.
                // What runs stands on top and is laid out once; the numbers that change have a line of their own below, so nothing moves when they do.
                string label = "Benchmark " + status + (Recorder.Recording ? " (recording)" : ""), now = ""; int cut = Math.Max(label.LastIndexOf(", measuring", StringComparison.Ordinal), label.LastIndexOf(", settling", StringComparison.Ordinal)); if (cut < 0) cut = label.LastIndexOf(": measuring", StringComparison.Ordinal);
                if (cut > 0) { now = label.Substring(cut + 2); label = label.Substring(0, cut); }
                const float w = 900f; var f0 = Text.Font; Text.Font = GameFont.Small; if (label != boxFor) { boxFor = label; boxText = Mathf.Ceil(Text.CalcHeight(label, w - 32f)) + 2f; } Text.Font = f0; float h = boxText + 42f;
                var r = new Rect((UI.screenWidth - w) / 2f, UI.screenHeight / 2f - 28f, w, h);
                Find.WindowStack.ImmediateWindow(0x6A6B3802, r, WindowLayer.Super, () =>
                {
                    Widgets.DrawBoxSolid(new Rect(0f, 0f, w, h), new Color(0f, 0f, 0f, 0.8f));
                    var font = Text.Font; var anchor = Text.Anchor; Text.Font = GameFont.Small; Text.Anchor = TextAnchor.UpperCenter;
                    Widgets.Label(new Rect(16f, 8f, w - 32f, boxText), label); if (now != "") Widgets.Label(new Rect(16f, 10f + boxText, w - 32f, 26f), now);
                    Text.Font = font; Text.Anchor = anchor;
                }, false, false, 0f, null, false);
            }
        }
    }

    // Benchmarks that start by themselves: one command per line in BenchmarkQueue.txt (in the benchmark folder).
    // At the main menu, with nothing running, the first command is taken off the file and run; when it finishes and
    // the game is back at the menu, the next one starts. Commands: "ab", "on x3", "off x3", "once on", "once off",
    // "colony", "colony ab", "world ab [coverage %]", "makesave", "load ab [save name]", "record on", "record off".
    // Lines starting with # are ignored.
    public static class BenchQueue
    {
        public static string QueuePath => Path.Combine(Bench.Folder, "BenchmarkQueue.txt");
        // adds commands to the end of the queue file (they start by themselves at the main menu)
        public static void Add(params string[] cmds)
        {
            try { Directory.CreateDirectory(Bench.Folder); File.AppendAllLines(QueuePath, cmds); asked = true; }
            catch (Exception e) { Log.Warning("[Gone to Plaid] Benchmark queue: couldn't add: " + e.Message); }
        }
        // Tests that were left over never start just because somebody opens the game. Only three things may start them: the files outside the game (TRY IT FIRST, START NIGHT RUN), the game's own restart between two tests, and a button in the benchmark's window.
        static bool asked; public static bool Asked => asked; public static void Allow() => asked = true; static string GoOn => Path.Combine(Bench.Folder, "go_on.txt");
        static bool Fresh(string f) { try { return File.Exists(f) && (DateTime.Now - File.GetLastWriteTime(f)).TotalMinutes < 10; } catch { return false; } }
        internal static void Begin() { if (!Fresh(GoOn) && !Fresh(Path.Combine(Night.Root, "keeper.txt"))) return; asked = true; AfterRestart(); }
        internal static void AfterRestart() { try { Directory.CreateDirectory(Bench.Folder); File.WriteAllText(GoOn, "the tests go on after this start"); } catch { } }
        public static void Clear() { try { if (File.Exists(QueuePath)) File.Delete(QueuePath); } catch (Exception e) { Log.Warning("[Gone to Plaid] The tests that were left over: " + e.Message); } }
        static bool there;
        public static bool AnyPending() => asked && Pending().Split(',').Any(c => c.Trim().Length > 0 && !c.Trim().StartsWith("record"));
        public static string Pending()
        {
            try { return File.Exists(QueuePath) ? string.Join(", ", File.ReadAllLines(QueuePath).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("#"))) : ""; }
            catch { return ""; }
        }

        internal static void Hold() => waitForStart = true;
        internal static void PutBack(string line) { try { var l = File.Exists(QueuePath) ? File.ReadAllLines(QueuePath).ToList() : new List<string>(); l.Insert(0, line); Save(l); } catch { } }
        static bool waitForStart;     // "next start": the rest of the queue is for the next time the game is started
        static readonly Stopwatch atMenu = new Stopwatch(), sincePoll = Stopwatch.StartNew();
        // Called every frame (Root.Update) while no benchmark runs, so a window left open at the menu doesn't hold it up.
        internal static void Poll()
        {
            if (waitForStart || Bench.Running) { atMenu.Reset(); return; }
            if (Current.ProgramState != ProgramState.Entry || Current.Game != null || LongEventHandler.ShouldWaitForEvent) { atMenu.Reset(); return; }
            if (!atMenu.IsRunning) atMenu.Restart();
            if (atMenu.Elapsed.TotalSeconds < 15 || sincePoll.Elapsed.TotalSeconds < 3) return;   // let the menu settle
            sincePoll.Restart(); if (!there) { there = true; try { File.Delete(GoOn); } catch { } }
            if (!asked) return;
            List<string> lines;
            try { if (!File.Exists(QueuePath)) return; lines = File.ReadAllLines(QueuePath).Select(l => l.Trim()).ToList(); }
            catch { return; }
            var s = PlaidMod.Settings;
            while (lines.Count > 0)
            {
                string lines0 = lines[0].Trim(); string cmd = lines0.ToLowerInvariant(); lines.RemoveAt(0);
                Save(lines);
                if (cmd.Length == 0 || cmd.StartsWith("#")) continue; Night.Between(cmd);
                Log.Message("[Gone to Plaid] Benchmark queue: " + cmd + (lines.Count(l => l.Length > 0 && !l.StartsWith("#")) > 0 ? " (then: " + string.Join(", ", lines.Where(l => l.Length > 0 && !l.StartsWith("#"))) + ")" : ""));
                try
                {
                    if (cmd == "meters on") { s.benchMeters = true; continue; }
                    if (cmd == "meters off") { s.benchMeters = false; continue; }
                    if (cmd == "record on") { s.benchRecord = true; continue; }
                    if (cmd == "record off") { s.benchRecord = false; continue; }
                    if (cmd == "record next startup") { s.recordNextStartup = true; try { PlaidMod.Instance.WriteSettings(); } catch { } continue; }
                    if (cmd == "ab") { Bench.StartAB(); return; }
                    if (cmd.StartsWith("sizes "))
                    {
                        // sizes ab|on [xN] 200,225,250 ...: the benchmark map at each size (off and on, or on only), N runs each
                        var sp = cmd.Substring(6).Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries).ToList();
                        bool both = sp.Count > 0 && sp[0] == "ab"; if (sp.Count > 0 && (sp[0] == "ab" || sp[0] == "on")) sp.RemoveAt(0);
                        int each = 1;
                        if (sp.Count > 0 && sp[0].StartsWith("x") && int.TryParse(sp[0].Substring(1), out int e2)) { each = Math.Max(1, Math.Min(5, e2)); sp.RemoveAt(0); }
                        var sizes = sp.Select(x => int.TryParse(x, out int v) ? v : 0).Where(v => v >= 50 && v <= 6000).ToList();
                        if (sizes.Count == 0) { Log.Warning("[Gone to Plaid] Benchmark queue: no sizes in \"" + cmd + "\", skipped."); continue; }
                        Bench.StartSizes(both, each, sizes); return;
                    }
                    if (cmd == "randcheck" || cmd.StartsWith("randcheck ")) { int rn = 3; if (cmd.Length > 10) int.TryParse(cmd.Substring(10).Trim(), out rn); Bench.StartRandCheck(Math.Max(1, Math.Min(6, rn))); return; }
                    if (cmd.StartsWith("world"))
                    {
                        // world ab | world on | world off, then an optional planet coverage in percent (100 if left out)
                        var parts = cmd.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        string how = parts.Length > 1 ? parts[1] : "ab"; float cov = 1f;
                        if (parts.Length > 2 && float.TryParse(parts[2].TrimEnd('%'), out float pc)) cov = pc / 100f;
                        Bench.StartJob(() => new WorldBench(how, cov)); return;
                    }
                    if (cmd.StartsWith("night")) { if (Night.Command(lines0)) return; continue; }
                    if (cmd == "makesave") { Bench.StartMakeSave(); return; }
                    if (cmd == "heapdump") { Bench.StartJob(() => new HeapDumpJob()); return; }
                    if (cmd == "cores" || cmd.StartsWith("cores ")) { string cs = lines0.Length > 5 ? lines0.Substring(6).Trim() : null; Bench.StartJob(() => new CoreBench(cs)); return; }
                    if (cmd.StartsWith("memory"))
                    {
                        string mname = lines0.Substring(6).Trim();
                        bool mplay = false;
                        if (mname.StartsWith("play", StringComparison.OrdinalIgnoreCase)) { mplay = true; mname = mname.Substring(4).Trim(); }
                        if (!LoadBench.Exists(mname.Length > 0 ? mname : LoadBench.DefaultSave)) { Log.Warning("[Gone to Plaid] Benchmark queue: no save called \"" + (mname.Length > 0 ? mname : LoadBench.DefaultSave) + "\", skipped."); continue; }
                        Bench.StartJob(() => new MemoryBench(mname, mplay)); return;
                    }
                    if (cmd == "load parts" || cmd == "load parts base") { bool wb = cmd.EndsWith("base"); Bench.StartJob(() => new LoadPartsBench(wb)); return; }
                    if (cmd == "load quick") { Bench.StartJob(() => new LoadPartsBench(false, true)); return; }
                    if (cmd == "pawn parts") { Bench.StartPawnParts(); return; }
                    if (cmd == "room parts") { Bench.StartRoomParts(); return; }
                    if (cmd == "four groups") { Bench.StartFourGroups(); return; }
                    if (cmd == "map sizes" || cmd.StartsWith("map sizes ")) { var zs = cmd.Substring(9).Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => int.TryParse(x, out int v) ? v : 0).Where(v => v >= 100 && v <= Bench.MaxOffSize).ToList(); Bench.StartMapSizes(zs.Count > 0 ? zs : new List<int> { 250, 300, 350, 400 }); return; }
                    if (cmd == "four profile") { Bench.StartFourProfile(); return; }
                    if (cmd == "crowd parts") { Bench.StartCrowd(); return; }
                    if (cmd == "drawing parts") { Bench.StartDrawing(); return; } if (cmd == "drawing check") { Bench.StartDrawing(true); return; } if (cmd == "eight check") { Bench.StartEight(); return; } if (cmd == "walk check") { Bench.StartEight(true); return; }
                    if (cmd == "map same") { Bench.StartSame(); return; }
                    if (cmd == "map lists") { Bench.StartLists2(); return; }
                    if (cmd == "full profile") { Bench.StartProfile(); return; }
                    if (cmd.StartsWith("load"))
                    {
                        // load ab | load on | load off, then an optional save name (the benchmark's large save if left out)
                        string rest = lines0.Substring(4).Trim(); string how = "ab";
                        // load gc <MB> [save name]: the garbage collector test (as usual / no collections while loading /
                        // the same with a full collection when loading is over)
                        if (rest.StartsWith("gc", StringComparison.OrdinalIgnoreCase))
                        {
                            var gp = rest.Substring(2).Trim().Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
                            int gmb = gp.Length > 0 && int.TryParse(gp[0], out int v) ? v : 4096;
                            string gname = gp.Length > 1 ? gp[1] : (gp.Length > 0 && !int.TryParse(gp[0], out _) ? gp[0] : "");
                            if (!LoadBench.Exists(gname.Length > 0 ? gname : LoadBench.DefaultSave)) { Log.Warning("[Gone to Plaid] Benchmark queue: no save called \"" + (gname.Length > 0 ? gname : LoadBench.DefaultSave) + "\", skipped."); continue; }
                            Bench.StartJob(() => new LoadBench("ab", gname, Math.Max(256, gmb))); return;
                        }
                        foreach (var h in new[] { "ab", "on", "off" }) if (rest.StartsWith(h + " ", StringComparison.OrdinalIgnoreCase) || rest.Equals(h, StringComparison.OrdinalIgnoreCase)) { how = h; rest = rest.Substring(h.Length).Trim(); break; }
                        string name = rest;
                        if (!LoadBench.Exists(name.Length > 0 ? name : LoadBench.DefaultSave)) { Log.Warning("[Gone to Plaid] Benchmark queue: no save called \"" + (name.Length > 0 ? name : LoadBench.DefaultSave) + "\", skipped."); continue; }
                        Bench.StartJob(() => new LoadBench(how, name)); return;
                    }
                    if (cmd == "colony probe") { Bench.StartScenario(BenchScenario.Colony, false, true); return; }
                    if (cmd == "fire") { Bench.StartScenario(BenchScenario.Fire, false, false); return; }
                    if (cmd == "fire ab") { Bench.StartScenario(BenchScenario.Fire, true, false); return; }
                    if (cmd == "fire probe") { Bench.StartScenario(BenchScenario.Fire, false, true); return; }
                    if (cmd == "combat") { Bench.StartScenario(BenchScenario.Combat, false, false); return; }
                    if (cmd == "combat ab") { Bench.StartScenario(BenchScenario.Combat, true, false); return; }
                    if (cmd == "combat probe") { Bench.StartScenario(BenchScenario.Combat, false, true); return; }
                    if (cmd == "colony") { Optimizations.Set(true); Bench.StartColony(false); return; }
                    if (cmd == "colony ab") { Bench.StartColony(true); return; }
                    if (cmd == "pawn tree") { Bench.StartTree(); return; }
                    if (cmd == "pawn access") { Bench.StartAccess(); return; }
                    if (cmd == "pawn jump") { Bench.StartJump(); return; }
                    if (cmd == "pawn states") { Bench.StartStates(); return; }
                    if (cmd == "pawn events") { Bench.StartEvents(); return; }
                    if (cmd == "map tiles") { Bench.StartTiles(); return; }
                    if (cmd == "map search") { Bench.StartSearch(); return; }
                    if (cmd == "snapshot") { Bench.StartSnapshot(); return; }
                    if (cmd == "map parts") { Bench.StartParts(); return; }
                    if (cmd == "pawn lists") { Bench.StartLists(); return; }
                    if (cmd == "pawn methods") { Bench.StartMethods(); return; }
                    if (cmd == "next start") { waitForStart = true; AfterRestart(); Log.Message("[Gone to Plaid] Benchmark queue: close the game and start it again for the rest."); return; }
                    if (cmd == "colony table") { Bench.StartTable(); return; }
                    if (cmd == "colony resting") { Bench.StartResting(); return; }
                    if (cmd == "colony tiles") { Bench.StartTiles(BenchScenario.Colony, 2); return; }
                    if (cmd == "combat tiles") { Bench.StartTiles(BenchScenario.Combat, 1); return; }
                    if (cmd == "colony storage") { Bench.StartStorageModes(); return; }
                    if (cmd == "once on" || cmd == "once off") { Bench.StartOnce(cmd.EndsWith("on")); return; }
                    if ((cmd.StartsWith("on x") || cmd.StartsWith("off x")) && int.TryParse(cmd.Substring(cmd.IndexOf('x') + 1).Trim(), out int n)) { Bench.StartRepeat(cmd.StartsWith("on"), Math.Max(1, Math.Min(10, n))); return; }
                    Log.Warning("[Gone to Plaid] Benchmark queue: don't know \"" + cmd + "\", skipped.");
                }
                catch (Exception e) { Log.Error("[Gone to Plaid] Benchmark queue: " + cmd + ": " + e); }
            }
        }

        static void Save(List<string> lines)
        {
            try
            {
                if (lines.All(l => l.Length == 0)) File.Delete(QueuePath);
                else File.WriteAllLines(QueuePath, lines);
            }
            catch { }
        }
    }

    // Time spent in each map generation step, by step name. Only the steps the generator itself runs are counted
    // (a step called from inside another counts toward that one).
    public static class StepTimes
    {
        [ThreadStatic] static int depth;
        static readonly Dictionary<string, double> ms = new Dictionary<string, double>();
        static readonly object L = new object();
        public static void Reset() { lock (L) ms.Clear(); }
        public static IEnumerable<KeyValuePair<string, double>> Top(int n) { lock (L) return ms.OrderByDescending(k => k.Value).Take(n).ToList(); }

        // Same map every run, part 2: the map itself is made in a background long event, while the loading screen draws
        // from the same random numbers on the main thread; last round 6 different maps came out of one seed, in both
        // modes. While a benchmark runs (and "same map every run" is on), that event runs on the main thread instead.
        [HarmonyPatch(typeof(LongEventHandler), nameof(LongEventHandler.QueueLongEvent), new[] { typeof(Action), typeof(string), typeof(bool), typeof(Action<Exception>), typeof(bool), typeof(bool), typeof(Action) }), BenchOnly]
        internal static class Patch_MapInForeground
        {
            public static int forced;
            static void Prefix(string textKey, ref bool doAsynchronously)
            {
                if (doAsynchronously && textKey == "GeneratingMap" && Bench.Running && Bench.Foreground) { doAsynchronously = false; forced++; }
            }
        }

        [HarmonyPatch, BenchOnly]
        static class Patch_Steps
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var seen = new HashSet<MethodBase>();
                foreach (var t in typeof(GenStep).AllSubclasses())   // abstract ones too: shrines and other scattered things use their base's Generate
                {
                    MethodInfo m = null;
                    try { m = AccessTools.DeclaredMethod(t, "Generate", new[] { typeof(Map), typeof(GenStepParams) }); } catch { }
                    if (m != null && m.GetMethodBody() != null && seen.Add(m)) yield return m;
                }
            }
            internal struct St { public long t; public (int, int, int, TimeSpan) gc; }
            static void Prefix(GenStep __instance, out St __state)
            {
                __state = default;
                if (depth++ == 0) { __state.t = Stopwatch.GetTimestamp(); __state.gc = StepGc.Now(); StepGc.current = __instance?.def?.defName ?? __instance?.GetType().Name ?? "?"; MakingTable.Begin(StepGc.current, true); }
            }
            // a finalizer runs even when the step throws, so the nesting count stays right
            static Exception Finalizer(GenStep __instance, Map map, St __state, Exception __exception)
            {
                depth--;
                if (__state.t != 0)
                {
                    string name = __instance?.def?.defName ?? __instance?.GetType().Name ?? "?";
                    if (RandWatch.watching) RandWatch.StepEnd(name, map);
                    MakingTable.End(map); StepGc.Add(name, __state.gc); StepGc.current = null;
                    double t = (Stopwatch.GetTimestamp() - __state.t) * 1000.0 / Stopwatch.Frequency;
                    lock (L) { ms.TryGetValue(name, out var v); ms[name] = v + t; }
                    if (StepPrint.On) StepPrint.After(name, map);
                }
                return __exception;
            }
        }
    }

    // Samples where memory is allocated, by type, from the runtime's own allocation events (one event roughly every
    // 100 KB allocated). Cheap enough to leave on during the benchmark.
    public sealed class AllocSampler : EventListener
    {
        static AllocSampler instance;
        static readonly ConcurrentDictionary<string, long> bytes = new ConcurrentDictionary<string, long>();
        static long totalBytes;
        public static void Ensure() { if (instance == null) { try { instance = new AllocSampler(); } catch { } } }
        public static void Reset() { bytes.Clear(); Interlocked.Exchange(ref totalBytes, 0); }
        public static string Top(int n)
        {
            long all = Interlocked.Read(ref totalBytes);
            if (all == 0) return "";
            return (all >> 20).ToString("N0") + " MB sampled: " + string.Join(", ", bytes.OrderByDescending(k => k.Value).Take(n).Select(k => Short(k.Key) + " " + (k.Value >> 20).ToString("N0") + " MB"));
        }
        static string Short(string t) { int i = t.LastIndexOf('.'); return i > 0 && !t.Contains('`') ? t.Substring(i + 1) : t; }

        protected override void OnEventSourceCreated(EventSource s)
        {
            if (s.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(s, EventLevel.Verbose, (EventKeywords)0x1);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventId != 10 || e.Payload == null) return;   // GCAllocationTick
            try
            {
                int iName = e.PayloadNames.IndexOf("TypeName"), iAmt = e.PayloadNames.IndexOf("AllocationAmount64");
                if (iName < 0) return;
                long amt = iAmt >= 0 ? Convert.ToInt64(e.Payload[iAmt]) : Convert.ToInt64(e.Payload[e.PayloadNames.IndexOf("AllocationAmount")]);
                string name = e.Payload[iName] as string ?? "?";
                bytes.AddOrUpdate(name, amt, (_, v) => v + amt);
                Interlocked.Add(ref totalBytes, amt);
            }
            catch { }
        }
    }

    // A few timings of the runtime itself, so the report shows when locks or hash codes are unusually slow here.
    public static class RuntimeChecks
    {
        public static string Run()
        {
            try
            {
                var sb = new StringBuilder();
                var o = new object(); for (int i = 0; i < 1000; i++) lock (o) { }
                sb.Append("lock " + Ns(2_000_000, () => { lock (o) { } }) + " ns");
                var sealedCache = AccessTools.Field(typeof(GenTypes), "isSealedCache")?.GetValue(null);
                if (sealedCache != null) sb.Append(", lock on the game's type cache " + Ns(200_000, () => { lock (sealedCache) { } }) + " ns");
                sb.Append(", new object's hash code " + Ns(200_000, () => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(new object())) + " ns");
                var cd = new ConcurrentDictionary<object, float>();
                sb.Append(", concurrent dictionary add " + Ns(100_000, () => cd[new object()] = 1f) + " ns");
                var cdt = new ConcurrentDictionary<Thing, float>(); int id = 1;
                sb.Append(", the same keyed by a new Thing " + Ns(100_000, () => cdt[new Thing { thingIDNumber = id++ }] = 1f) + " ns");
                sb.Append(", lock waits so far " + Monitor.LockContentionCount.ToString("N0"));
                return sb.ToString();
            }
            catch (Exception e) { return "failed: " + e.Message; }
        }

        static string Ns(int n, Action a)
        {
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < n; i++) a();
            return (sw.Elapsed.TotalMilliseconds * 1e6 / n).ToString("0.0");
        }

        // Making plants the way map generation does, with and without the hit point cache entry.
        public static string ThingTest(Map map)
        {
            if (map == null) return "";
            var grass = DefDatabase<ThingDef>.GetNamedSilentFail("Plant_Grass") ?? ThingDefOf.Plant_TreeOak;
            if (grass == null) return "";
            Rand.PushState(12345);
            try
            {
                const int n = 20000;
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < n; i++) ThingMaker.MakeThing(grass);
                double plain = sw.Elapsed.TotalMilliseconds * 1000.0 / n;
                double without = double.NaN;
                if (Optimizations.Applied)
                {
                    var saved = MapGenerator.mapBeingGenerated;
                    MapGenerator.mapBeingGenerated = map;
                    try { sw.Restart(); for (int i = 0; i < n; i++) ThingMaker.MakeThing(grass); without = sw.Elapsed.TotalMilliseconds * 1000.0 / n; }
                    finally { MapGenerator.mapBeingGenerated = saved; }
                }
                StatCacheFixes.Sweep("after the thing test");
                return $"making a {grass.label}: {plain:0.0} µs with the stat cache entry" + (double.IsNaN(without) ? "" : $", {without:0.0} µs without it");
            }
            catch (Exception e) { return "failed: " + e.Message; }
            finally { Rand.PopState(); }
        }
    }
}
