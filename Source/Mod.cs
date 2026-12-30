using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using GoneToPlaid.Benchmark;

namespace GoneToPlaid
{
    public class PlaidSettings : ModSettings
    {
        public bool optimizationsOn = true;

        // other mods
        public bool tellMods = true, speedFloorDrawing = false; public List<string> toldMods = new List<string>();

        // play speed
        public bool speedReservations = true;
        public bool speedStatCache = true;
        public int statCacheTicks = 15;
        public bool speedWorkTags = true;
        public bool speedHediffSnapshot = true;
        public bool speedTrapCheck = true;
        public bool speedReachPieces = true, speedReachEarly = true, speedReachBothEnds = true;
        public bool speedRescueBeds = true;
        public bool speedNameChecks = true;
        // map generation and loading
        public bool speedSketchAdd = true;
        public bool lightLoadingScreen = true;
        public bool trimMemoryAfterMapGen = true;
        // round 3
        public bool speedStatCacheSweep = true, speedStatCacheMapGen = true, speedListIndex = true, speedPresize = true;
        public bool speedFleckInPlace = true, speedWaterFreeze = true, speedWildPlantLists = true, speedWorldObjects = true;
        public bool speedRegionSkip = true, speedRegionContains = true;
        // round 4
        public bool speedSilhouettes = true, speedScenarioFactors = true, speedWindSway = true, speedReachUnique = true;
        // round 5
        public bool speedIngredientSort = true, speedStoragePrune = true, speedFleckDraw = true, speedWorldNoise = true, speedPlantsAhead = true;
        public bool gcNoCollectStartup = true;
        public bool speedStorageRoom = true, speedNoAllocChecks = true;
        // round 6
        public bool speedPathData = true, speedOpenRoof = true, speedYoungsters = true, speedLoadFast = true, speedLoadPieces = true, speedMaking = true, speedBuried = true, speedEmptyTiles = true, speedTileNumbers = true, bigMapSeen = false;
        public bool speedForgetGames = true;
        public long partsOff = 0;      // parts of the mod found not worth it by the benchmark's own decision, as bits of MapWork
        public int purgeAtGb = 0;      // free memory by itself at this many GB; 0: at three quarters of the PC's memory, -1: never
        // round 7
        public bool speedFriendlyFire = true, speedHostility = true, speedAutoUndraft = true, speedBulletHits = true, speedCombatAlloc = true;
        public bool speedGlowGrid = true, speedClosestThing = true, templates = true;
        // round 8
        public bool speedFloodJobSearch = true, speedAutoAttack = true, speedRelationsNoAlloc = true, speedMeshArrays = true;
        // which threads work out the world's terrain noise: 0 = .NET's thread pool, 1 = the mod's own threads on any core, 2 = the mod's own threads on performance cores
        // world terrain noise: 0 .NET thread pool, 1 the mod's threads (any core), 2 the mod's threads (performance cores), 3 workload-aware
        public int worldNoiseThreads = 3;
        public bool speedFleckCreate = true, speedStorageAccept = true, speedPlantClusters = true, speedBeauty = true, speedStyle = true, speedDistricts = true, speedDrawNear = true, mouseFirst = true, speedResting = false, speedPawnTick = true, speedSaveBehind = true, speedWealth = true, speedLessRubbish = true; public int gcPlayWindowMb = 0;
        // round 9
        public bool speedPawnStates = true, speedListCopies = true;
        // memory clean-ups on several cores: .NET takes that in only while the game starts (see CleanUpCores)
        public bool cleanUpCores = false;
        // round 10: what only the benchmark switched on until now, and what a crowd makes the game ask over and over
        public bool fastMods = true, speedPeople = true, speedSleepers = true, speedLooks = true, speedMapSearch = true, speedEvents = true, speedBeliefs = true, speedEnemyNear = true, speedDeaths = true, speedMapPieces = true, speedMapPieceMemory = true, speedBaking = true, speedPortraits = true, speedTurning = true, speedKeptDraws = true, speedKeptLookups = true, speedSteps = true, speedPartMarks = true, speedRanges = true, speedSmoke = true, speedPlaces = true, speedDepth = true, speedWalk = true, peopleList = true; public int peopleListFrom = 30; public bool learningButton = true;
        // the game's limits (see Limits): speed 1 = the game's own, 2 and 4 times, 0 = none
        public int limitSpeed = 1, limitPictures = 30, limitTickMs = 45; public bool limitNoSlow = false, limitView = false;
        // how much there is of everything, in percent of the game's own amount (see Density)
        public int densityPlants = 100, densityAnimals = 100, densityRocks = 100, densityRuins = 100, densityFilth = 100, densitySmoke = 100;
        // starting the game (see StartAhead, WarmCode)
        public bool speedSoundsAhead = true, speedFilesAhead = true, speedWarmCode = true, speedModStarts = true, speedModPlay = true;
        // round 39
        public bool speedSmallTicks = true, speedSquares = true, speedLabels = true, speedPawnDraws = true;
        public bool benchMeters = false, measureMouse = false;
        // how storage cells are picked: 0 the game's way, 1 nearest with priority first, 2 soft priority (storagePriorityCells a step)
        public int storageMode = 0, storagePriorityCells = 40;
        // garbage collector experiments (off by default)
        public int gcNoCollectMapGenMb = 0, gcNoCollectLoadMb = 0;
        public bool gcSustainedLowLatency = false;

        // benchmark
        public string benchSeed = "plaidbench";
        public int benchMapSize = 1000;
        public int benchRunsEach = 3;
        public int benchWarmupSeconds = 30;
        public int benchPlaySeconds = 120;
        public bool benchRecord = false, benchScreenOn = true;
        public bool recordNextStartup = false;
        public bool benchDeterministic = true;
        public string recordFolder = "";
        public int testMonitor = 0;    // the monitor tests open on, as numbered in the game's own list; 0 = where the game itself opens
        public string colonyStages = "25,50,100,200,350";
        public int colonySettleSeconds = 45, colonyMeasureSeconds = 90;   // older settings, no longer used
        public int colonySettleTicks = 1250, colonyMeasureTicks = 3750;
        // fire and combat tests
        public string fireStages = "24,48,96,160,240", combatStages = "25,50,100,200,350";
        public int fireColonists = 150, fireSettleTicks = 250, fireMeasureTicks = 2500, combatSettleTicks = 450, combatMeasureTicks = 2500;

        public override void ExposeData()
        {
            Scribe_Values.Look(ref optimizationsOn, "optimizationsOn", true);
            Scribe_Values.Look(ref tellMods, "tellMods", true); Scribe_Values.Look(ref speedFloorDrawing, "speedFloorDrawing", false); Scribe_Collections.Look(ref toldMods, "toldMods", LookMode.Value); toldMods ??= new List<string>();
            Scribe_Values.Look(ref speedReservations, "speedReservations", true);
            Scribe_Values.Look(ref speedStatCache, "speedStatCache", true);
            Scribe_Values.Look(ref statCacheTicks, "statCacheTicks", 15);
            Scribe_Values.Look(ref speedWorkTags, "speedWorkTags", true);
            Scribe_Values.Look(ref speedHediffSnapshot, "speedHediffSnapshot", true);
            Scribe_Values.Look(ref speedTrapCheck, "speedTrapCheck", true);
            Scribe_Values.Look(ref speedReachPieces, "speedReachPieces", true);
            Scribe_Values.Look(ref speedReachEarly, "speedReachEarly", true);
            Scribe_Values.Look(ref speedReachBothEnds, "speedReachBothEnds", true);
            Scribe_Values.Look(ref speedRescueBeds, "speedRescueBeds", true);
            Scribe_Values.Look(ref speedNameChecks, "speedNameChecks", true);
            Scribe_Values.Look(ref speedSketchAdd, "speedSketchAdd", true);
            Scribe_Values.Look(ref lightLoadingScreen, "lightLoadingScreen", true);
            Scribe_Values.Look(ref trimMemoryAfterMapGen, "trimMemoryAfterMapGen", true);
            Scribe_Values.Look(ref benchSeed, "benchSeed", "plaidbench");
            Scribe_Values.Look(ref benchMapSize, "benchMapSize", 1000);
            Scribe_Values.Look(ref benchRunsEach, "benchRunsEach", 3);
            Scribe_Values.Look(ref benchWarmupSeconds, "benchWarmupSeconds", 30);
            Scribe_Values.Look(ref benchPlaySeconds, "benchPlaySeconds", 120);
            Scribe_Values.Look(ref speedStatCacheSweep, "speedStatCacheSweep", true);
            Scribe_Values.Look(ref speedStatCacheMapGen, "speedStatCacheMapGen", true);
            Scribe_Values.Look(ref speedListIndex, "speedListIndex", true);
            Scribe_Values.Look(ref speedPresize, "speedPresize", true);
            Scribe_Values.Look(ref speedFleckInPlace, "speedFleckInPlace", true);
            Scribe_Values.Look(ref speedWaterFreeze, "speedWaterFreeze", true);
            Scribe_Values.Look(ref speedWildPlantLists, "speedWildPlantLists", true);
            Scribe_Values.Look(ref speedWorldObjects, "speedWorldObjects", true);
            Scribe_Values.Look(ref speedRegionSkip, "speedRegionSkip", true);
            Scribe_Values.Look(ref speedRegionContains, "speedRegionContains", true);
            Scribe_Values.Look(ref speedSilhouettes, "speedSilhouettes", true);
            Scribe_Values.Look(ref speedScenarioFactors, "speedScenarioFactors", true);
            Scribe_Values.Look(ref speedWindSway, "speedWindSway", true);
            Scribe_Values.Look(ref speedReachUnique, "speedReachUnique", true);
            Scribe_Values.Look(ref speedIngredientSort, "speedIngredientSort", true);
            Scribe_Values.Look(ref speedStoragePrune, "speedStoragePrune", true);
            Scribe_Values.Look(ref speedFleckDraw, "speedFleckDraw", true);
            Scribe_Values.Look(ref speedWorldNoise, "speedWorldNoise", true);
            Scribe_Values.Look(ref speedPlantsAhead, "speedPlantsAhead", true);
            Scribe_Values.Look(ref gcNoCollectStartup, "gcNoCollectStartup", true);
            Scribe_Values.Look(ref speedStorageRoom, "speedStorageRoom", true);
            Scribe_Values.Look(ref speedNoAllocChecks, "speedNoAllocChecks", true);
            Scribe_Values.Look(ref speedPathData, "speedPathData", true);
            Scribe_Values.Look(ref speedOpenRoof, "speedOpenRoof", true);
            Scribe_Values.Look(ref speedYoungsters, "speedYoungsters", true);
            Scribe_Values.Look(ref speedLoadFast, "speedLoadFast", true);
            Scribe_Values.Look(ref speedLoadPieces, "speedLoadPieces", true); Scribe_Values.Look(ref speedMaking, "speedMaking", true); Scribe_Values.Look(ref speedBuried, "speedBuried", true); Scribe_Values.Look(ref speedEmptyTiles, "speedEmptyTiles", true); Scribe_Values.Look(ref speedTileNumbers, "speedTileNumbers", true); Scribe_Values.Look(ref bigMapSeen, "bigMapSeen", false);
            Scribe_Values.Look(ref speedForgetGames, "speedForgetGames", true);
            Scribe_Values.Look(ref purgeAtGb, "purgeAtGb", 0); Scribe_Values.Look(ref partsOff, "partsOff", 0L);
            Scribe_Values.Look(ref speedFriendlyFire, "speedFriendlyFire", true);
            Scribe_Values.Look(ref speedHostility, "speedHostility", true);
            Scribe_Values.Look(ref speedAutoUndraft, "speedAutoUndraft", true);
            Scribe_Values.Look(ref speedBulletHits, "speedBulletHits", true);
            Scribe_Values.Look(ref speedCombatAlloc, "speedCombatAlloc", true);
            Scribe_Values.Look(ref speedGlowGrid, "speedGlowGrid", true); Scribe_Values.Look(ref templates, "templates", true);
            Scribe_Values.Look(ref speedClosestThing, "speedClosestThing", true);
            Scribe_Values.Look(ref speedFloodJobSearch, "speedFloodJobSearch", true);
            Scribe_Values.Look(ref speedAutoAttack, "speedAutoAttack", true);
            Scribe_Values.Look(ref speedRelationsNoAlloc, "speedRelationsNoAlloc", true);
            Scribe_Values.Look(ref speedMeshArrays, "speedMeshArrays", true);
            Scribe_Values.Look(ref worldNoiseThreads, "worldNoiseThreads", 3);
            Scribe_Values.Look(ref speedFleckCreate, "speedFleckCreate", true);
            Scribe_Values.Look(ref speedStorageAccept, "speedStorageAccept", true);
            Scribe_Values.Look(ref speedPlantClusters, "speedPlantClusters", true);
            Scribe_Values.Look(ref speedBeauty, "speedBeauty", true);
            Scribe_Values.Look(ref speedStyle, "speedStyle", true);
            Scribe_Values.Look(ref speedDistricts, "speedDistricts", true);
            Scribe_Values.Look(ref speedDrawNear, "speedDrawNear", true);
            Scribe_Values.Look(ref mouseFirst, "mouseFirst", true);
            Scribe_Values.Look(ref speedResting, "speedRestingOn", false); Scribe_Values.Look(ref speedPawnTick, "speedPawnTick", true); Scribe_Values.Look(ref speedSaveBehind, "speedSaveBehind", true); Scribe_Values.Look(ref speedWealth, "speedWealth", true); Scribe_Values.Look(ref speedLessRubbish, "speedLessRubbish", true); Scribe_Values.Look(ref gcPlayWindowMb, "gcPlayWindowMb", 0);
            Scribe_Values.Look(ref measureMouse, "measureMouse", false);
            Scribe_Values.Look(ref cleanUpCores, "cleanUpCores", false); Scribe_Values.Look(ref speedPawnStates, "speedPawnStates", true);
            Scribe_Values.Look(ref speedMapSearch, "speedMapSearch", true); Scribe_Values.Look(ref speedEvents, "speedEvents", true); Scribe_Values.Look(ref speedBeliefs, "speedBeliefs", true); Scribe_Values.Look(ref speedEnemyNear, "speedEnemyNear", true); Scribe_Values.Look(ref speedDeaths, "speedDeaths", true);
            Scribe_Values.Look(ref speedListCopies, "speedListCopies", true);
            Scribe_Values.Look(ref fastMods, "fastMods", true); Scribe_Values.Look(ref speedLooks, "speedLooks", true); Scribe_Values.Look(ref speedSleepers, "speedSleepers", true); Scribe_Values.Look(ref speedPeople, "speedPeople", true); Scribe_Values.Look(ref speedKeptDraws, "speedKeptDraws", true); Scribe_Values.Look(ref speedKeptLookups, "speedKeptLookups", true); Scribe_Values.Look(ref speedSteps, "speedSteps", true); Scribe_Values.Look(ref speedPartMarks, "speedPartMarks", true); Scribe_Values.Look(ref speedRanges, "speedRanges", true); Scribe_Values.Look(ref speedSmoke, "speedSmoke", true); Scribe_Values.Look(ref speedPlaces, "speedPlaces", true); Scribe_Values.Look(ref speedDepth, "speedDepth", true); Scribe_Values.Look(ref speedWalk, "speedWalk", true); Scribe_Values.Look(ref peopleList, "peopleList", true); Scribe_Values.Look(ref peopleListFrom, "peopleListFrom", 30); Scribe_Values.Look(ref learningButton, "learningButton", true); Scribe_Values.Look(ref speedMapPieces, "speedMapPieces", true); Scribe_Values.Look(ref speedMapPieceMemory, "speedMapPieceMemory", true); Scribe_Values.Look(ref speedBaking, "speedBaking", true); Scribe_Values.Look(ref speedPortraits, "speedPortraits", true); Scribe_Values.Look(ref speedTurning, "speedTurning", true);
            Scribe_Values.Look(ref storageMode, "storageMode", 0);
            Scribe_Values.Look(ref speedModStarts, "speedModStarts", true); Scribe_Values.Look(ref speedModPlay, "speedModPlay", true); Scribe_Values.Look(ref limitSpeed, "limitSpeed", 1); Scribe_Values.Look(ref limitPictures, "limitPictures", 30); Scribe_Values.Look(ref limitTickMs, "limitTickMs", 45); Scribe_Values.Look(ref limitNoSlow, "limitNoSlow", false); Scribe_Values.Look(ref limitView, "limitView", false); Scribe_Values.Look(ref densityPlants, "densityPlants", 100); Scribe_Values.Look(ref densityAnimals, "densityAnimals", 100); Scribe_Values.Look(ref densityRocks, "densityRocks", 100); Scribe_Values.Look(ref densityRuins, "densityRuins", 100); Scribe_Values.Look(ref densityFilth, "densityFilth", 100); Scribe_Values.Look(ref densitySmoke, "densitySmoke", 100); Scribe_Values.Look(ref speedSoundsAhead, "speedSoundsAhead", true); Scribe_Values.Look(ref speedFilesAhead, "speedFilesAhead", true); Scribe_Values.Look(ref speedWarmCode, "speedWarmCode", true); Scribe_Values.Look(ref speedSmallTicks, "speedSmallTicks", true); Scribe_Values.Look(ref speedSquares, "speedSquares", true); Scribe_Values.Look(ref speedLabels, "speedLabels", true); Scribe_Values.Look(ref speedPawnDraws, "speedPawnDraws", true);
            Scribe_Values.Look(ref storagePriorityCells, "storagePriorityCells", 40);
            Scribe_Values.Look(ref gcNoCollectMapGenMb, "gcNoCollectMapGenMb", 0);
            Scribe_Values.Look(ref gcNoCollectLoadMb, "gcNoCollectLoadMb", 0);
            Scribe_Values.Look(ref gcSustainedLowLatency, "gcSustainedLowLatency", false);
            Scribe_Values.Look(ref benchRecord, "benchRecord", false); Scribe_Values.Look(ref benchScreenOn, "benchScreenOn", true);
            Scribe_Values.Look(ref recordNextStartup, "recordNextStartup", false);
            Scribe_Values.Look(ref benchDeterministic, "benchDeterministic", true);
            Scribe_Values.Look(ref recordFolder, "recordFolder", ""); Scribe_Values.Look(ref testMonitor, "testMonitor", 0);
            Scribe_Values.Look(ref colonyStages, "colonyStages", "25,50,100,200,350");
            Scribe_Values.Look(ref colonySettleSeconds, "colonySettleSeconds", 45);
            Scribe_Values.Look(ref colonyMeasureSeconds, "colonyMeasureSeconds", 90);
            Scribe_Values.Look(ref colonySettleTicks, "colonySettleTicks", 1250);
            Scribe_Values.Look(ref colonyMeasureTicks, "colonyMeasureTicks", 3750);
            Scribe_Values.Look(ref fireStages, "fireStages", "24,48,96,160,240");
            Scribe_Values.Look(ref combatStages, "combatStages", "25,50,100,200,350");
            Scribe_Values.Look(ref fireColonists, "fireColonists", 150);
            Scribe_Values.Look(ref fireSettleTicks, "fireSettleTicks", 250);
            Scribe_Values.Look(ref fireMeasureTicks, "fireMeasureTicks", 2500);
            Scribe_Values.Look(ref combatSettleTicks, "combatSettleTicks", 450);
            Scribe_Values.Look(ref combatMeasureTicks, "combatMeasureTicks", 2500);
        }
    }

    public class PlaidMod : Mod
    {
        public static PlaidSettings Settings;
        public static PlaidMod Instance;

        public PlaidMod(ModContentPack content) : base(content)
        {
            PawnNumber.AddFieldIfAsked(System.IO.Path.Combine(GenFilePaths.ConfigFolderPath, GenText.SanitizeFilename("Mod_" + content.FolderName + "_" + nameof(PlaidMod) + ".xml")));      // first of all, before the game's pawns are in use
            Instance = this;
            Settings = GetSettings<PlaidSettings>(); if (Settings.optimizationsOn && Settings.fastMods) FastMods.Begin(); CleanUpCores.AtStart(Settings.cleanUpCores);
            if (Settings.optimizationsOn) PeopleCores.Mark();      // as early as can be: before the functions around these have run often enough to have them built in
            MapWork.Parts = MapWork.Usual; try { BenchQueue.Begin(); Night.Begin(); } catch (Exception e) { Log.Warning("[Gone to Plaid] Night run: " + e.Message); } try { TestMonitor.Begin(); } catch (Exception e) { Log.Warning("[Gone to Plaid] The monitor for tests: " + e.Message); }
            if (Settings.speedTileNumbers) try { if (TileNumbers.Wanted) { TileNumbers.Early(); SparseTiles.Early(); } } catch (Exception e) { Settings.speedTileNumbers = false; Log.Warning("[Gone to Plaid] The layout of very big maps stays as the game keeps it: " + e.Message); }     // (before anything is compiled ahead)
            StartupReport.Begin(); StartAhead.Begin(); WarmCode.Begin(); if (Settings.optimizationsOn && Settings.speedModStarts) ModStarts.Begin(); if (Settings.optimizationsOn) CodeScan.Ahead();
            SpeedCaches.mainThread = System.Threading.Thread.CurrentThread.ManagedThreadId;   // a guess; Root.Update sets the real one
        }

        public override string SettingsCategory() => "WE'VE GONE TO PLAID!!!";

        static Vector2 scroll; static float viewHeight = 900f;

        // the benchmark has a window of its own: nothing of it is in the settings
        static Vector2 benchScroll; static float benchHeight = 900f;
        internal void BenchmarkPage(Rect rect)
        {
            var s = Settings; var l = new Listing_Standard { maxOneColumn = true }; var view = new Rect(0f, 0f, rect.width - 20f, benchHeight); Widgets.BeginScrollView(rect, ref benchScroll, view); l.Begin(view); bool atMenu = Current.ProgramState == ProgramState.Entry && Current.Game == null && !LongEventHandler.ShouldWaitForEvent;
            l.Label("Compares the game with and without this mod. It makes its own test games. Nothing starts until you click one of the buttons."); l.Gap(6f);
            l.Label("Map size: " + s.benchMapSize); s.benchMapSize = Mathf.RoundToInt(l.Slider(s.benchMapSize, 250, 1500) / 50f) * 50;
            l.Label("Runs each way: " + s.benchRunsEach); s.benchRunsEach = Mathf.RoundToInt(l.Slider(s.benchRunsEach, 1, 5));
            l.GapLine(10f);

            if (Bench.Running)
            {
                l.Label("Benchmark running: " + Bench.Status);
                if (l.ButtonText("Stop after this run")) Bench.StopAfterThis();
            }
            else if (atMenu)
            {
                if (l.ButtonText("Run the A/B benchmark (" + s.benchRunsEach * 2 + " runs, about " + Bench.EstimateMinutes() + " min)")) { WriteSettings(); Bench.StartAB(); }
                if (l.ButtonText("Colony stress test, " + string.Join(" > ", Bench.StageList()) + " colonists, optimizations " + (Optimizations.Applied ? "on" : "off") + " (about " + Bench.EstimateColonyMinutes(1) + " min)")) { WriteSettings(); Bench.StartColony(false); }
                if (l.ButtonText("Colony stress test A/B: off, then on (about " + Bench.EstimateColonyMinutes(2) + " min)")) { WriteSettings(); Bench.StartColony(true); }
                if (l.ButtonText("Fire test A/B: " + string.Join(" > ", Bench.StageList(BenchScenario.Fire)) + " cell plots on fire, " + s.fireColonists + " colonists")) { WriteSettings(); Bench.StartScenario(BenchScenario.Fire, true, false); }
                if (l.ButtonText("Combat test A/B: " + string.Join(" > ", Bench.StageList(BenchScenario.Combat)) + " colonists against as many raiders")) { WriteSettings(); Bench.StartScenario(BenchScenario.Combat, true, false); }
                if (l.ButtonText("Where the time goes (method timings, optimizations on): colony, fire and combat")) { WriteSettings(); BenchQueue.Add("colony probe", "fire probe", "combat probe"); }
                if (l.ButtonText("Run " + s.benchRunsEach + " times with these optimizations OFF (to measure another performance mod)")) { WriteSettings(); Bench.StartRepeat(false, s.benchRunsEach); }
                if (l.ButtonText("Run " + s.benchRunsEach + " times with these optimizations ON")) { WriteSettings(); Bench.StartRepeat(true, s.benchRunsEach); }
                if (l.ButtonText("Run once with the optimizations " + (Optimizations.Applied ? "on" : "off"))) { WriteSettings(); Bench.StartOnce(Optimizations.Applied); }
                if (l.ButtonText("World generation A/B at 100% planet (" + s.benchRunsEach * 2 + " worlds)")) { WriteSettings(); Bench.StartJob(() => new WorldBench("ab", 1f)); }
                if (l.ButtonText("Make the large save for the loading test (100% planet, " + string.Join(" > ", Bench.StageList()) + " colonists)")) { WriteSettings(); Bench.StartMakeSave(); }
                if (LoadBench.Exists(LoadBench.DefaultSave) && l.ButtonText("Save loading A/B with \"" + LoadBench.DefaultSave + "\" (" + s.benchRunsEach * 2 + " loads)")) { WriteSettings(); Bench.StartJob(() => new LoadBench("ab", null)); }
            }
            else l.Label("(Benchmarks start from the main menu, with no game loaded.)");
            l.CheckboxLabeled("Record CPU, allocations and lock waits while benchmarking (.nettrace files; slows the game a little)", ref s.benchRecord);
            l.CheckboxLabeled("Keep the screen on while a benchmark runs", ref s.benchScreenOn);
            l.CheckboxLabeled("Record the next startup too (from this mod's first moment to the main menu; once)", ref s.recordNextStartup);
            l.CheckboxLabeled("Same map every run: benchmark maps are made on the main thread, so nothing else draws from the game's random numbers meanwhile (the screen holds still while the map is made)", ref s.benchDeterministic);
            l.Label("Startup times are written on every launch to " + Shown.Path(StartupReport.ReportPath));
            string q = BenchQueue.Pending(); if (q.Length > 0 && !Bench.Running)
            {
                l.Label((BenchQueue.Asked ? "These start by themselves in a moment: " : "Tests that were left over from before. They don't start by themselves: ") + q);
                if (!BenchQueue.Asked && atMenu && l.ButtonText("Start them")) BenchQueue.Allow(); if (l.ButtonText("Throw them away")) BenchQueue.Clear();
            }
            l.Label(Bench.LastSummary);
            l.GapLine(10f);

            Text.Font = GameFont.Medium; l.Label("More options"); Text.Font = GameFont.Small;
            TestMonitor.Menu(l);
            l.CheckboxLabeled("Test: measure how long clicks and orders take (clicks: a line in the benchmark report and the log every 10 clicks; orders: a line each in OrderDelays.txt)", ref s.measureMouse);
            l.Label("Starts the same colony every time (Crashlanded, Cassandra Rough, world seed \"" + s.benchSeed + "\", 30% planet, same starting tile, "
                + s.benchMapSize + "x" + s.benchMapSize + " map through Better Map Sizes), times it, plays " + s.benchWarmupSeconds + " s to settle and " + s.benchPlaySeconds
                + " s to measure at the fastest speed, then goes back to the main menu. The A/B run does this " + s.benchRunsEach + " times with the optimizations off and "
                + s.benchRunsEach + " times on, alternating, in one session. Results: " + Shown.Path(Bench.ReportPath));
            l.Label("Measured play: " + s.benchPlaySeconds + " s after " + s.benchWarmupSeconds + " s to settle");
            s.benchPlaySeconds = Mathf.RoundToInt(l.Slider(s.benchPlaySeconds, 30, 600) / 10f) * 10;
            l.Label("Recordings folder: " + Recorder.Folder());
            s.recordFolder = l.TextEntryLabeled("Another folder (empty = the one above):", s.recordFolder ?? "");
            l.Label("Colony test sizes (colonists, comma separated): ");
            s.colonyStages = l.TextEntry(s.colonyStages ?? "");
            l.Label("Colony test: settle " + s.colonySettleTicks + " ticks and measure " + s.colonyMeasureTicks + " ticks at each size (2,500 ticks = 1 in-game hour)");
            s.colonyMeasureTicks = Mathf.RoundToInt(l.Slider(s.colonyMeasureTicks, 1250, 15000) / 250f) * 250;
            if (!Bench.Running)
            {
                if (l.ButtonText(Recorder.Recording ? "Stop recording (" + Recorder.Status + ")" : "Start recording now (until stopped)"))
                { if (Recorder.Recording) Recorder.Stop(); else Recorder.Start("manual"); }
                if (Recorder.LastFile.Length > 0) l.Label("Last recording: " + Recorder.LastFile);
            }

            benchHeight = l.CurHeight + 20f;
            l.End();
            Widgets.EndScrollView();
        }

        public override void DoSettingsWindowContents(Rect rect)
        {
            var s = Settings;
            var l = new Listing_Standard { maxOneColumn = true };
            var view = new Rect(0f, 0f, rect.width - 20f, viewHeight);
            Widgets.BeginScrollView(rect, ref scroll, view);
            l.Begin(view);

            bool atMenu = Current.ProgramState == ProgramState.Entry && Current.Game == null && !LongEventHandler.ShouldWaitForEvent;
            Text.Font = GameFont.Medium; l.Label("Optimizations: " + (Optimizations.Applied ? "ON" : "OFF")); Text.Font = GameFont.Small;
            l.Label(Optimizations.Summary());
            if (atMenu && !Bench.Running)
            {
                if (l.ButtonText(Optimizations.Applied ? "Switch all optimizations off" : "Switch all optimizations on"))
                { s.optimizationsOn = !Optimizations.Applied; Optimizations.Set(s.optimizationsOn); WriteSettings(); }
            }
            else l.Label("(The optimizations can be turned on or off from the main menu.)");
            if (StepAside.Told != "") l.Label("Stepping aside for other mods: " + StepAside.Told);
            if (s.partsOff != 0) { l.Label("Left out because they saved nothing on this PC when it was measured: " + PartsCompare.Names(s.partsOff)); if (l.ButtonText("Put them back in")) { s.partsOff = 0; MapWork.Parts = MapWork.Usual; } }
            l.GapLine(10f);

            Text.Font = GameFont.Medium; l.Label("Other mods"); Text.Font = GameFont.Small;
            l.CheckboxLabeled("Tell me when a mod is switched on that isn't tested with this one yet", ref s.tellMods); l.Label(KnownMods.Line); if (l.ButtonText("Show my other mods")) KnownMods.ShowAll(); if (l.ButtonText("Make mod list")) KnownMods.MakeList();
            if (atMenu && !Bench.Running && KnownMods.AnyCompatible && l.ButtonText("Keep only compatible mods")) KnownMods.AskKeep(true);
            l.CheckboxLabeled("Slow parts of some other mods, shortened (from the next start): Integrated Implants, Milira Race, Pick Up And Haul, Mechanoid Repurposing, Big and Small, Vehicle Framework (memory)", ref s.speedModPlay);
            if (Floors.Installed) l.CheckboxLabeled("As above, So below II: also speed up how its floors are drawn (from the next start; not seen in a real game yet)", ref s.speedFloorDrawing);
            l.GapLine(10f);

            Text.Font = GameFont.Medium; l.Label("What you see"); Text.Font = GameFont.Small;
            l.CheckboxLabeled("People in groups at the top of the screen instead of the packed row of portraits: who needs help, squads, prisoners, guests, enemies", ref s.peopleList);
            if (s.peopleList && ColonyGroups.Loaded) l.Label("    [LTO] Colony Groups is loaded, so its groups are shown instead of these"); else
            if (s.peopleList) { l.Label($"    from {s.peopleListFrom} colonists on; with fewer the game's own row stays"); s.peopleListFrom = Mathf.RoundToInt(l.Slider(s.peopleListFrom, 1f, 100f)); }
            l.CheckboxLabeled("Learning helper behind a small button at the top right, closed until you open it", ref s.learningButton);
            l.CheckboxLabeled("Mouse first: while a mouse button is in use, draw after every tick instead of filling the frame with ticks", ref s.mouseFirst);
            l.GapLine(10f);

            Text.Font = GameFont.Medium; l.Label("How much there is of everything"); Text.Font = GameFont.Small;
            l.Label("100% is the game's own amount. Other values change the game. What is already on the map stays.");
            int Amount(string what, int v, int most) { l.Label($"{what}: {v}%"); return Mathf.RoundToInt(l.Slider(v, 0, most) / 5f) * 5; }
            s.densityPlants = Amount("Wild plants (new maps, and what grows back)", s.densityPlants, 200); s.densityAnimals = Amount("Wild animals (new maps, and those that arrive)", s.densityAnimals, 200); s.densityRocks = Amount("Loose rocks (new maps)", s.densityRocks, 200); s.densityRuins = Amount("Ruins and what lies around them (new maps)", s.densityRuins, 100);
            s.densityFilth = Amount("New blood, dirt and other stains", s.densityFilth, 100); s.densitySmoke = Amount("Smoke, dust and sparks", s.densitySmoke, 100);
            l.GapLine(10f);

            Text.Font = GameFont.Medium; l.Label("The game's own limits"); Text.Font = GameFont.Small;
            l.Label("Ticks a second at the third speed: " + (s.limitSpeed == 1 ? "the game's limit (360)" : s.limitSpeed == 0 ? "no limit, as many as fit" : $"{s.limitSpeed} times the game's limit ({360 * s.limitSpeed})") + ". Small colonies run faster; big ones are held back by the processor, not by this.");
            { int at = s.limitSpeed == 0 ? 3 : s.limitSpeed == 4 ? 2 : s.limitSpeed == 2 ? 1 : 0; at = Mathf.RoundToInt(l.Slider(at, 0, 3)); s.limitSpeed = at == 0 ? 1 : at == 1 ? 2 : at == 2 ? 4 : 0; }
            if (s.limitSpeed == 0) { l.Label($"    pictures a second to keep while there is no limit: {s.limitPictures}"); s.limitPictures = Mathf.RoundToInt(l.Slider(s.limitPictures, 10, 60)); }
            l.Label($"Time for ticks before the next picture, at the highest speeds: {s.limitTickMs} ms" + (s.limitTickMs == 45 ? " (the game's own)" : ": faster, with fewer pictures a second")); s.limitTickMs = Mathf.RoundToInt(l.Slider(s.limitTickMs, 45, 120) / 5f) * 5;
            l.CheckboxLabeled("Keep the speed you chose when there is danger, instead of going back to normal speed", ref s.limitNoSlow);
            l.CheckboxLabeled("At the highest speeds, bring people in view up to date as often as everybody else, every 15 ticks (from the next start)", ref s.limitView);
            l.GapLine(10f);

            Text.Font = GameFont.Medium; l.Label("Memory"); Text.Font = GameFont.Small;
            l.Label("Free memory by itself " + (s.purgeAtGb < 0 ? "never" : s.purgeAtGb == 0 ? $"when the game uses three quarters of the PC's memory ({Purge.Limit / 1024:0} GB)" : $"when the game uses {s.purgeAtGb} GB") + ". The game stands still for a moment.");
            s.purgeAtGb = Mathf.RoundToInt(l.Slider(s.purgeAtGb, -1, 128)); if (l.ButtonText("Free memory now")) Purge.Ask("asked for in the settings"); if (Purge.last != null) l.Label("    " + Purge.last);
            bool had = s.cleanUpCores; l.CheckboxLabeled("Memory clean-ups on " + CleanUpCores.Cores + " cores (shorter standstills, made for very big maps)", ref s.cleanUpCores); if (had != s.cleanUpCores) CleanUpCores.ForNext(s.cleanUpCores);
            GUI.color = new Color(1f, 0.72f, 0.3f); l.Label("NEEDS A RESTART. This is decided while the game starts and can't be changed while it runs. As long as it is on, the game starts twice each time: a few seconds more, about 12 with 170 mods."); GUI.color = Color.white; l.Label("    " + CleanUpCores.State(s.cleanUpCores));
            if (s.cleanUpCores != CleanUpCores.OnNow && atMenu && !Bench.Running && CleanUpCores.why == "" && l.ButtonText("Restart the game now")) { WriteSettings(); CleanUpCores.ForNext(s.cleanUpCores); GenCommandLine.Restart(); }
            l.GapLine(10f);

            Text.Font = GameFont.Medium; l.Label("Hauling"); Text.Font = GameFont.Small;
            l.Label("Where hauled things go (the last two change the game):");
            if (l.RadioButton("The game's way", s.storageMode == 0)) s.storageMode = 0;
            if (l.RadioButton("Nearest free cell, higher priority always first", s.storageMode == 1)) s.storageMode = 1;
            if (l.RadioButton("Soft priority: each step down counts as " + s.storagePriorityCells + " cells farther", s.storageMode == 2)) s.storageMode = 2;
            s.storagePriorityCells = Mathf.RoundToInt(l.Slider(s.storagePriorityCells, 0, 200));
            l.GapLine(10f);

            Text.Font = GameFont.Medium; l.Label("The parts of the mod"); Text.Font = GameFont.Small;
            l.Label("The speedups, one by one. If something goes wrong in your game, switch them off one after the other to find out which one it is.");
            l.Gap(6f);

            l.Label("Play speed");
            l.CheckboxLabeled("Reservation checks look only at the target asked about", ref s.speedReservations);
            l.CheckboxLabeled("Reuse each pawn's stats for up to " + s.statCacheTicks + " ticks (the game already does this for pawns off screen)", ref s.speedStatCache);
            s.statCacheTicks = Mathf.RoundToInt(l.Slider(s.statCacheTicks, 1, 60));
            l.CheckboxLabeled("Reuse each pawn's disabled work types until they could have changed", ref s.speedWorkTags);
            l.CheckboxLabeled("Don't copy each pawn's health list every tick unless it changed", ref s.speedHediffSnapshot);
            l.CheckboxLabeled("Entity traps check distance first (Anomaly)", ref s.speedTrapCheck);
            l.CheckboxLabeled("\"Can't reach\" answered at once for targets sealed off by walls", ref s.speedReachPieces);
            l.CheckboxLabeled("  ... and stop as soon as a target is found", ref s.speedReachEarly);
            l.CheckboxLabeled("  ... and check from both ends", ref s.speedReachBothEnds);
            l.CheckboxLabeled("Remember \"no bed to carry this pawn to\" until a bed changes", ref s.speedRescueBeds);
            l.CheckboxLabeled("Build the list of all pawns once per name or backstory pick", ref s.speedNameChecks);
            l.CheckboxLabeled("New people: names, traits, genes, skills, implants, clothes, weapons and relatives from tables (the same seed gives the same people, but others than without the mod)", ref s.speedPeople);
            l.CheckboxLabeled("Clothes, hair, beards and tattoos of new people: picked from numbered lists, one bit for each item", ref s.speedLooks);
            l.Gap(6f);
            l.Label("Map generation and loading");
            l.Label("    Right now: people from tables " + QuickPeople.State() + "; people of shrines by all cores " + (s.speedMaking ? PeopleCores.status : "off") + "; sleepers " + (s.speedSleepers ? s.speedMaking ? Sleepers.status : "off, because making maps is off" : "off") + ". These three work without each other.");
            l.CheckboxLabeled("People asleep in the ancient caskets of large maps are made when their casket is opened, attacked or destroyed", ref s.speedSleepers);
            if (Sleepers.Count > 0 && Current.ProgramState == ProgramState.Playing && !Bench.Running && l.ButtonText($"Fill the {Sleepers.Count:N0} caskets whose people are still asleep now (do this and save before you remove the mod, or those caskets will be empty)")) LongEventHandler.QueueLongEvent(Sleepers.BuildAllAndTell, "Making the people in the caskets", false, null);
            l.CheckboxLabeled("Index sketch pieces when generated buildings are drawn up", ref s.speedSketchAdd);
            l.CheckboxLabeled("Lighter loading screen while a map is made", ref s.lightLoadingScreen);
            l.CheckboxLabeled("Give unused memory back after a map is made", ref s.trimMemoryAfterMapGen);
            l.CheckboxLabeled("Long thing lists remember where each thing is (removing plants, rocks, chunks)", ref s.speedListIndex);
            l.CheckboxLabeled("Grow the long thing lists ahead while a map is made", ref s.speedPresize);
            l.CheckboxLabeled("New things' hit points without a stat cache entry while a map is made", ref s.speedStatCacheMapGen);
            l.CheckboxLabeled("Reuse the wild plant list between cells", ref s.speedWildPlantLists);
            l.Gap(6f);
            l.Label("Play speed (more)");
            l.CheckboxLabeled("Clean the stat cache of things that are gone (memory)", ref s.speedStatCacheSweep);
            l.Label("    " + StatCacheFixes.lastSweep);
            l.CheckboxLabeled("Visual effects updated in place", ref s.speedFleckInPlace);
            l.CheckboxLabeled("Water freezing: check the ground first", ref s.speedWaterFreeze);
            l.CheckboxLabeled("Reuse the world objects copy until it changes", ref s.speedWorldObjects);
            l.CheckboxLabeled("\"Is this thing listed here\" compares references (things with IDs)", ref s.speedRegionContains);
            l.CheckboxLabeled("Pawns stepping inside the same regions keep their region list entries (order within those lists can differ)", ref s.speedRegionSkip);
            l.CheckboxLabeled("Pawn silhouettes: compare the cache keys directly", ref s.speedSilhouettes);
            l.CheckboxLabeled("Scenario stat factors: list the scenario's factor parts once", ref s.speedScenarioFactors);
            l.CheckboxLabeled("Plant sway set once per frame instead of every tick", ref s.speedWindSway);
            l.CheckboxLabeled("Reach checks: make the destination regions unique in one pass", ref s.speedReachUnique);
            l.CheckboxLabeled("Bill ingredients: work out each one's sort keys once", ref s.speedIngredientSort);
            l.CheckboxLabeled("Storage search: pass over storage that can't be closer than the best cell found", ref s.speedStoragePrune);
            l.CheckboxLabeled("  ... and storage that is full for that kind of thing", ref s.speedStorageRoom);
            l.CheckboxLabeled("Thrown and static visual effects drawn where they lie", ref s.speedFleckDraw);
            l.CheckboxLabeled("Pathfinder map data: each changed cell's connections worked out once, and the changed-cell set emptied without wiping it", ref s.speedPathData);
            l.CheckboxLabeled("Indoors/outdoors: a room's unroofed cells counted in one tight pass (same cells, same order, same stopping point)", ref s.speedOpenRoof);
            l.CheckboxLabeled("\"Children in the colony\" mood: counted without copying the colonist list", ref s.speedYoungsters);
            l.CheckboxLabeled("Loading and new maps: objects made through the cached constructor, thing IDs read without a regular expression, section grids written in one go, spawn checks without list copies", ref s.speedLoadFast);
            l.CheckboxLabeled("Loading in pieces: the save is read by all cores at once, plants and dirt are built straight from its text, and placing and setting up the map is shared out", ref s.speedLoadPieces);
            l.CheckboxLabeled("Making maps: rock, rivers, lava, caves, ruins, hives and pollution from lists and bitmaps, and on maps over 500 the caskets of all shrines together, their people by all cores (a change needs a restart)", ref s.speedMaking);
            l.CheckboxLabeled("Very big maps: rock with rock on all sides is one thing for each kind instead of one for each tile (a change needs a restart)", ref s.speedBuried);
            l.CheckboxLabeled("Very big maps: lists of zones, plans, orders, storage, power and blueprints without room for the tiles where nothing is (a change needs a restart)", ref s.speedEmptyTiles);
            l.CheckboxLabeled("Very big maps: ground, paint and roof of a tile as one small number, floors nobody has opened are packed, areas only where there is something (a change needs a restart)", ref s.speedTileNumbers);
            l.CheckboxLabeled("Memory: the game's own caches and scratch lists let go of a game when it ends (they kept old maps alive)", ref s.speedForgetGames);
            l.CheckboxLabeled("Choosing targets: the friendly-fire score worked out without LINQ (same cells, same order, same score)", ref s.speedFriendlyFire);
            l.CheckboxLabeled("Hostility checks: traits that can't turn hostility off are passed over without asking whether they're suppressed", ref s.speedHostility);
            l.CheckboxLabeled("Auto-undraft: stops at the first enemy that is still a threat instead of listing them all", ref s.speedAutoUndraft);
            l.CheckboxLabeled("Carried pawns (asked on every hit, death and many alerts): listed without copying everything every pawn carries", ref s.speedBulletHits);
            l.CheckboxLabeled("Relations (tale text, death thoughts): quick answers for pawns related to nobody, no throwaway closures", ref s.speedCombatAlloc);
            l.CheckboxLabeled("Shared pieces (maps of yes and no, best one first, light of lava, river banks): for comparing, off means each part's own older way", ref s.templates);
            l.CheckboxLabeled("Lighting: each changed cell only checks the lights that can reach it (same lights, same order)", ref s.speedGlowGrid);
            l.CheckboxLabeled("Nearest-thing searches: the walk that checks \"can the pawn reach it?\" carries on from thing to thing instead of starting over (same answers)", ref s.speedClosestThing);
            l.CheckboxLabeled("Job searches: that walk is shared by all of a pawn's work givers in one search (same answers)", ref s.speedFloodJobSearch);
            l.CheckboxLabeled("Auto-attack: enemies beyond the weapon's range are left out before the hostility checks, and the list isn't copied (same target); with As above, So below II, only floors that can be seen are searched, and a turret under a roof doesn't look up. Turrets with nobody in range don't search at all", ref s.speedAutoAttack);
            l.CheckboxLabeled("Family and relation questions (deaths, opinions) answered without throwaway iterators", ref s.speedRelationsNoAlloc);
            l.CheckboxLabeled("Map sections: texture coordinates handed to the engine in one pass", ref s.speedMeshArrays);
            l.CheckboxLabeled("Visual effects (smoke, dust) set up in their list without extra copies", ref s.speedFleckCreate);
            l.CheckboxLabeled("Storage search: 'does this stockpile take this item?' answered from a list per stockpile (same answer)", ref s.speedStorageAccept);
            l.CheckboxLabeled("Beauty around colonists: each cell's beauty kept until something there changes", ref s.speedBeauty);
            l.CheckboxLabeled("Ideology style around believers: each cell's style kept until something there changes", ref s.speedStyle);
            l.CheckboxLabeled("Connected areas (districts) rebuilt in one pass, and rock formations placed without searching long lists", ref s.speedDistricts);
            l.CheckboxLabeled("Pawns' drawn places worked out only in the view and half a screen around it (they live on as before)", ref s.speedDrawNear);
            l.CheckboxLabeled("Pawns: up or down, drafted, free, whose enemy ... kept side by side in one table and written when they change, instead of asking every pawn each time (from the next start)", ref s.speedPawnStates);
            l.Label("    " + PawnStates.Summary());
            l.CheckboxLabeled("Nearest things, ways from room to room, storage and jobs that can't be there found with bitmaps of the map (same answers)", ref s.speedMapSearch);
            if (MapSearch.Problem != "") l.Label("    left as the game has it: " + MapSearch.Problem);
            l.CheckboxLabeled("Events (a shot, a body seen, a meal ...): only people whose beliefs mind such a thing are asked (from the next start)", ref s.speedEvents);
            l.CheckboxLabeled("Moods and opinions: only the thoughts a person's beliefs have are tried (from the next start)", ref s.speedBeliefs);
            l.CheckboxLabeled("\"Is an enemy near?\": distance first (same answer, from the next start)", ref s.speedEnemyNear);
            l.CheckboxLabeled("Deaths: the list of everybody alive isn't put together to look for the dead one's animals when he had none (from the next start)", ref s.speedDeaths);
            l.CheckboxLabeled("Lists no longer copied over and over: moods, bill ingredients, the map's list of things, draw commands (from the next start)", ref s.speedListCopies);
            l.CheckboxLabeled("Mods published as debug builds run at full speed (from the next start)", ref s.fastMods);
            l.CheckboxLabeled("Map graphics drawn up when they come into view instead of all while loading (faster loading, from the next start)", ref s.speedMapPieces);
            l.CheckboxLabeled("Map graphics kept once instead of four times (memory; matters on big maps)", ref s.speedMapPieceMemory);
            l.CheckboxLabeled("Small pictures of people (portraits, zoomed-out pawns) sent to the graphics card together (from the next start)", ref s.speedBaking);
            l.CheckboxLabeled("Portraits painted again only when the person looks different (from the next start)", ref s.speedPortraits);
            l.CheckboxLabeled("Drawing pawns: turning and leaving out those that can't be seen, in one pass (from the next start)", ref s.speedTurning);
            l.CheckboxLabeled("Drawing the map: squares that didn't change are sent again as one block (from the next start)", ref s.speedKeptDraws);
            l.CheckboxLabeled("Drawing: shapes and materials found in the last picture's answers first (from the next start)", ref s.speedKeptLookups);
            l.CheckboxLabeled("Walking pawns: the place between two tiles worked out only when drawn (from the next start)", ref s.speedSteps);
            l.CheckboxLabeled("Drawing pawns: parts not looked through for changes that nobody makes (from the next start)", ref s.speedPartMarks);
            l.CheckboxLabeled("Choosing a target: eight measured at a time, and a quicker look at the tiles to lean out from (from the next start)", ref s.speedRanges);
            l.CheckboxLabeled("Drawing smoke, sparks and dust: eight at a time, only those in view (from the next start)", ref s.speedSmoke);
            l.CheckboxLabeled("Drawing pawns: who else stands on a tile is read from the table of pawns, eight at a time (from the next start)", ref s.speedPlaces);
            l.CheckboxLabeled("Drawing: what lies on top of what is counted from a row of bits instead of sorted (from the next start)", ref s.speedDepth);
            l.CheckboxLabeled("Walking pawns: standing ones passed by, walkers only brought one tick nearer to the next tile while nothing else can happen (from the next start)", ref s.speedWalk);
            l.CheckboxLabeled("Many small things in the ticks: sounds, fleeing, danger of regions, news for groups, carried things, lists for paths, the combat log (from the next start)", ref s.speedSmallTicks);
            l.CheckboxLabeled("At the highest speeds: squares of the map where something changed made anew at most five times a second (from the next start)", ref s.speedSquares);
            l.CheckboxLabeled("At the highest speeds: the small pictures of people seen from far away painted anew at most every 0.4 seconds (from the next start)", ref s.speedPawnDraws);
            l.CheckboxLabeled("Names over things: the edges of the drawing area asked for once instead of for each name (from the next start)", ref s.speedLabels);
            Text.Font = GameFont.Medium; l.Label("Starting the game"); Text.Font = GameFont.Small;
            l.CheckboxLabeled("Hold off memory clean-ups while the game loads (from the next start; uses up to 2 GB more memory while loading)", ref s.gcNoCollectStartup);
            l.CheckboxLabeled("The game's sounds opened by other threads while the data files are read (from the next start)", ref s.speedSoundsAhead);
            l.CheckboxLabeled("Mods' pictures and sounds read ahead by more threads, with more room (from the next start)", ref s.speedFilesAhead);
            l.CheckboxLabeled("Steps of the start that get slow with many mods, shortened (from the next start): types looked up by name, numbers for think trees and changed functions, data files opened ahead; and in Adaptive Storage Framework, Custom Weapons Expanded, Alpha Implants, Armor Platform Framework, Combat Extended, Synthriada, Exosuit Framework, Character Editor", ref s.speedModStarts);
            l.CheckboxLabeled("Code that a start and the first load need is noted once and made ready by other threads at every later start", ref s.speedWarmCode); if (WarmCode.Problem != "") l.Label("    " + WarmCode.Problem);
            l.CheckboxLabeled("Weapons, stun, stagger and stance of pawns passed by while nothing goes on in them", ref s.speedResting);
            l.CheckboxLabeled("Pawns: parts with nothing to do (ropes, flight, abilities, genes, effects ...) passed by each tick, and the questions whether a job should stop asked directly (from the next start)", ref s.speedPawnTick);
            l.CheckboxLabeled("Saving: the file written by another thread while the game goes on, plants and dirt turned into text by all cores (the same file)", ref s.speedSaveBehind);
            l.CheckboxLabeled("Colony wealth: the recipe an item is made by looked up once instead of for every item, floors counted by all cores", ref s.speedWealth);
            l.CheckboxLabeled("Fewer objects thrown away while playing, so memory is cleaned up less often", ref s.speedLessRubbish);
            if (PawnTick.Problem != "") l.Label("    left as the game has it: " + PawnTick.Problem);
            l.CheckboxLabeled("Map generation: clumping plants found from a grid instead of reading ~800 cells each time (same map)", ref s.speedPlantClusters);
            l.CheckboxLabeled("World generation: the terrain noise worked out ahead on every CPU thread", ref s.speedWorldNoise);
            l.Label("    " + WorldTerrainNoiseAhead.last);
            l.CheckboxLabeled("Map generation: which wild plants can grow on each cell worked out ahead on every CPU thread", ref s.speedPlantsAhead);
            l.Gap(6f);
            l.Label("Memory clean-ups, experiments (off is the normal way)");
            l.Label("No collections while a map is made, up to " + (s.gcNoCollectMapGenMb == 0 ? "off" : s.gcNoCollectMapGenMb + " MB") + " (uses more memory during map generation)");
            s.gcNoCollectMapGenMb = Mathf.RoundToInt(l.Slider(s.gcNoCollectMapGenMb, 0, 8192) / 256f) * 256;
            l.Label("No collections while a save loads, up to " + (s.gcNoCollectLoadMb == 0 ? "off" : s.gcNoCollectLoadMb + " MB") + " (uses more memory while loading)");
            s.gcNoCollectLoadMb = Mathf.RoundToInt(l.Slider(s.gcNoCollectLoadMb, 0, 16384) / 256f) * 256;
            l.CheckboxLabeled("Sustained low latency while playing", ref s.gcSustainedLowLatency);
            l.Label("Room for new objects between two clean-ups while playing: " + (s.gcPlayWindowMb == 0 ? "the runtime's own (about 18 MB)" : s.gcPlayWindowMb + " MB"));
            s.gcPlayWindowMb = Mathf.RoundToInt(l.Slider(s.gcPlayWindowMb, 0, 1024) / 64f) * 64;
            l.Label("Always on while the optimizations are on: removing rock in bulk when structures are placed, the ground decorations' spacing check, "
                + "the ancient quarry's rock count, the abandoned colony's building check, maps over 999,999 things, lock-free comp lookups, things of one type kept per map, "
                + "pawns in containers remembered within a tick, the think tree's short lists, wind sources without a lock, the health list copy kept between updates.");

            viewHeight = l.CurHeight + 20f;
            l.End();
            Widgets.EndScrollView();
        }
    }

    // All the optimizations are Harmony patches in this mod's main namespace; the benchmark's own (in .Bench) always
    // stay on, so both kinds of run measure the same way. Turning the optimizations on or off removes or adds every
    // one of their patches; it's only offered at the main menu, when no map exists, so nothing they keep is stale.
    public static class Optimizations
    {
        public const string Id = "wevegone.toplaid";
        internal static readonly Harmony harmony = new Harmony(Id); static PlaidSettings S => PlaidMod.Settings;
        public static bool Applied { get; private set; }
        public static int classes, failed;
        public static readonly List<string> failures = new List<string>();
        // how long each group took when the game started, for the start report
        public static readonly List<(string name, double ms)> took = new List<(string, double)>(); static bool timed;

        static IEnumerable<Type> PatchTypes() => AccessTools.GetTypesFromAssembly(typeof(Optimizations).Assembly)
            .Where(t => t.Namespace == "GoneToPlaid" && t.GetCustomAttributes(typeof(HarmonyPatch), false).Length > 0);

        static int depthOfSet;
        public static void Set(bool on)
        {
            if (on == Applied) return;
            if (!on)
            {
                LaterRemovals.Tidy(); LaterRemovals.Ready = false; PawnStates.Uninstall(); MapSearch.Uninstall(); Floors.Uninstall(); ModPlay.Uninstall(); try { CostMaps.GiveUp(); PathMemory.GiveUp(); } catch (Exception e) { MapWork.Fail("switching the path parts off", e); } try { OneColour.GiveUp(); } catch (Exception e) { Log.Warning("[Gone to Plaid] giving the light back to the game: " + e.Message); }
                SmallPictures.Stop(); Making.NobodyMourns.Reset(); Making.RoomNotes.Reset(); Buried.GiveBack(); harmony.UnpatchAll(Id); FireMarks.Stop(); PathSearch.Gone(); EmptyTiles.GiveBack(); TileNumbers.GiveBack(); SparseTiles.GiveBack(); Applied = false;
                ForgetOldGames.ForgetAll();
                Log.Message("[Gone to Plaid] Optimizations off.");
                return;
            }
            classes = 0; failed = 0; failures.Clear(); Buried.On = S.speedBuried; EmptyTiles.On = S.speedEmptyTiles; TileNumbers.On = SparseTiles.On = S.speedTileNumbers && TileNumbers.Wanted; Together.Begin(); ModCompat.Early();
            bool together = ChangesTogether.On && depthOfSet == 0; if (together) ChangesTogether.Begin();
            foreach (var t in PatchTypes())
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                try { var r = harmony.CreateClassProcessor(t).Patch(); if (r != null && r.Count > 0) classes++; }
                catch (Exception e) { failed++; failures.Add(t.Name + ": " + (e.InnerException ?? e).Message); Together.Failed(t); }
                if (!timed) took.Add(((t.DeclaringType != null ? t.DeclaringType.Name + "." : "") + t.Name, System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds));
            }
            timed = true; LandformsFast.PutIn(harmony); IslandsFast.PutIn(harmony); PreviewFast.PutIn(harmony); PreviewGone.PutIn(harmony); PreviewRows.PutIn(harmony); SkyFloors.PutIn(harmony); CaveFungusFast.PutIn(harmony); RockSwap.PutIn(harmony); ShipWays.PutIn(harmony);
            try { ReservationIndex.Apply(harmony); } catch (Exception e) { failed++; failures.Add("ReservationIndex: " + e.Message); }
            try { LaterRemovals.Install(harmony); } catch (Exception e) { LaterRemovals.Ready = false; failed++; failures.Add("LaterRemovals: " + e.Message); }
            if (S.speedPawnStates) try { PawnStates.Install(); Log.Message("[Gone to Plaid] The table of pawn states: " + PawnStates.Summary() + "."); } catch (Exception e) { PawnStates.Problem = e.Message; failed++; failures.Add("PawnStates: " + e.Message); }
            if (S.speedMapSearch) { MapSearch.Install(); if (MapSearch.Problem != "") { failed++; failures.Add("MapSearch: " + MapSearch.Problem); } } if (S.speedMapSearch) { Floors.Install(); if (Floors.Problem != "") { failed++; failures.Add("Floors: " + Floors.Problem); } } ModPlay.Install();
            // at the start all of it is swapped and compiled at once. If one can't be compiled: everything out and in again one by one, so that only that part is left out
            if (together) { var e = ChangesTogether.End(); if (e != null) { Log.Warning("[Gone to Plaid] Putting the parts in at once didn't work (" + ChangesTogether.firstError + "); one by one."); Applied = true; depthOfSet++; try { Set(false); Set(true); } finally { depthOfSet--; } return; } }
            try { MapGenBulkDespawn.SelfTest(); } catch { }
            Applied = true; if (together) ChangesTogether.Begin(); try { Together.Settle(harmony); CompatReport.Run(harmony, "optimizations put in"); } finally { if (together) { var e = ChangesTogether.End(); if (e != null) Log.Error("[Gone to Plaid] Taking out what other mods do as well: " + e.Message); } }
            Log.Message("[Gone to Plaid] Version " + KnownMods.Number + ", optimizations on: " + classes + " patch groups" + (ReservationIndex.patched.Count > 0 ? ", reservation checks in " + ReservationIndex.patched.Count + " methods" : "")
                + (failed > 0 ? "; " + failed + " could not be applied: " + string.Join("; ", failures) : "") + ".");
        }

        // patches on a method that aren't this mod's own (its optimizations, benchmark or startup timers)
        public static void CheckCompat(string when) { if (!Applied) return; ModCompat.Again(); GroupsFast.Again(); PlantsOwn.Forget(); PathFloors.PutIn(harmony); PlantsFast.PutInFlora(harmony); SaveCells.PutIn(harmony); EmptyTiles.PutIn(harmony); TileNumbers.PutIn(harmony); SparseTiles.PutIn(harmony); IdleTurns.Again(); LandformsFast.PutIn(harmony); IslandsFast.PutIn(harmony); PreviewFast.PutIn(harmony); PreviewGone.PutIn(harmony); PreviewRows.PutIn(harmony); SkyFloors.PutIn(harmony); CaveFungusFast.PutIn(harmony); RockSwap.PutIn(harmony); ShipWays.PutIn(harmony); CompatReport.Run(harmony, when); try { StepAside.Look(); } catch (Exception e) { Log.Warning("[Gone to Plaid] Looking for other mods' drawing: " + e.Message); } }
        // every name this mod's own patches go by; nobody else's, however much it looks like one
        static readonly HashSet<string> own = new HashSet<string>(new[] { "", ".ahead", ".bench", ".costprobe", ".floors", ".framesplit", ".idle", ".kinds", ".known", ".loadtimes", ".mapsearch", ".maptiles", ".modplay", ".modstarts", ".modstarts.menu", ".monitor", ".nightmore", ".pawnstates", ".pawntable", ".pawnwatch", ".people", ".probe", ".randwatch", ".roots", ".sleepers", ".startup", ".trace" }.Select(x => Id + x));
        public static bool IsMine(string owner) => owner != null && own.Contains(owner);
        public static List<string> OtherOwners(MethodBase m)
        {
            var r = new List<string>();
            if (m == null) return r;
            var info = Harmony.GetPatchInfo(m);
            if (info != null) foreach (var p in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)) if (!IsMine(p.owner) && !r.Contains(p.owner) && !ModCompat.OnlyPreviews(p)) r.Add(p.owner);
            if (r.Count > 0) lock (Plain) Plain[(m.DeclaringType?.Name ?? "?") + "." + m.Name] = string.Join(", ", r.Take(6)) + (r.Count > 6 ? " and " + (r.Count - 6) + " more" : ""); return r;
        }
        // functions other mods change, where any change at all makes this mod leave the work to the game (for the report)
        public static readonly SortedDictionary<string, string> Plain = new SortedDictionary<string, string>(StringComparer.Ordinal);
        public static bool OthersPatch(MethodBase m) => OtherOwners(m).Count > 0;
        // the same for one place in this mod: changes of other mods that don't matter there don't count (ModCompat)
        public static bool OthersPatch(MethodBase m, ModCompat.For what) => ModCompat.Others(m, what);

        public static string Summary() => !Applied ? "No optimization patches are in the game right now."
            : classes + " groups of patches in the game" + (ReservationIndex.patched.Count > 0 ? ", reservation checks in " + ReservationIndex.patched.Count + " methods" : "") + (failed > 0 ? "; " + failed + " could not be applied (see the log)" : "") + ".";
    }

    [StaticConstructorOnStartup]
    public static class Startup
    {
        static Startup()
        {
            ChangesTogether.Begin(); try { new Harmony(Benchmark.Bench.HarmonyId).PatchAll(AccessTools.GetTypesFromAssembly(typeof(Startup).Assembly)
                .Where(t => t.Namespace == "GoneToPlaid.Benchmark" && t.GetCustomAttributes(typeof(HarmonyPatch), false).Length > 0 && t.GetCustomAttributes(typeof(BenchOnlyAttribute), false).Length == 0)); } finally { var e = ChangesTogether.End(); if (e != null) Log.Error("[Gone to Plaid] measuring: " + e.Message); }
            KeptApart.Startup();
            // put in even when they are off, and taken out again: otherwise some of them wouldn't be reached when they are switched on later (see KeptApart)
            Sleepers.Install(); Optimizations.Set(true); if (!PlaidMod.Settings.optimizationsOn) Optimizations.Set(false);
            try { Log.Message("[Gone to Plaid] " + HardwareInfo.Describe()); } catch { }
            if (PlaidMod.Settings.optimizationsOn) { }
            else Log.Message("[Gone to Plaid] Optimizations are off (mod settings).");
        }
    }

    static class HarmonyExt
    {
        public static void PatchAll(this Harmony h, IEnumerable<Type> types)
        {
            foreach (var t in types)
            {
                try { h.CreateClassProcessor(t).Patch(); }
                catch (Exception e) { Log.Error("[Gone to Plaid] benchmark patch " + t.Name + ": " + (e.InnerException ?? e).Message); }
            }
        }
    }
}
