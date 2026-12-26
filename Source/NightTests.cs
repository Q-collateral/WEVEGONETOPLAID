// The tests of the long unattended run. NightPlay: one new map (or a save), played on by the stand-in player for up to a number of ticks or minutes, with everything written down along
// the way. NightMaps: many maps made one after the other, with a short piece of play on each. The columns are explained in the first line of every file.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Profile;
using GoneToPlaid.Benchmark;

namespace GoneToPlaid
{
    public static class NightGame
    {
        public static string StepKey; static string stepKeyNow; public static string Failed = ""; public static double worldS; public static string Tile = "";
        // a place on this planet that really has the feature (a river, a coast, a lakeshore need what is around them), where one can settle
        static PlanetTile Real(TileMutatorDef d) { var g = Find.WorldGrid; var s = g.Surface; for (int i = 0; i < s.TilesCount; i++) { var t = new PlanetTile(i, s); RimWorld.Planet.Tile x; try { x = g[t]; } catch { continue; } if (x != null && x.Mutators.Contains(d) && x.hilliness != Hilliness.Impassable && TileFinder.IsValidTileForNewSettlement(t)) return t; } return PlanetTile.Invalid; }
        // a new colony: seed, size, kind of land. Runs in the foreground, so a map is the same every time it is made.
        public static void New(string seed, int size, string biome, float coverage, string feature = null, string hills = null)
        {
            Failed = ""; Tile = ""; LongEventHandler.QueueLongEvent(() =>
            {
                Rand.PushState(GenText.StableStringHash(seed));
                try
                {
                    Current.ProgramState = ProgramState.Entry; Game.ClearCaches(); Current.Game = new Game(); Current.Game.InitData = new GameInitData(); Current.Game.Scenario = ScenarioDefOf.Crashlanded.scenario; Find.Scenario.PreConfigure();
                    Current.Game.storyteller = new Storyteller(StorytellerDefOf.Cassandra, DifficultyDefOf.Rough); var w = Stopwatch.StartNew(); stepKeyNow = StepKey; StepKey = null; Current.Game.World = WorldGenerator.GenerateWorld(coverage, seed, OverallRainfall.Normal, OverallTemperature.Normal, OverallPopulation.Normal, LandmarkDensity.Normal, null, 0.05f); worldS = w.Elapsed.TotalSeconds; Guard.Beat();
                    var b = DefDatabase<BiomeDef>.GetNamedSilentFail(biome); var hl = hills != null && Enum.TryParse<Hilliness>(hills, true, out var hx) ? hx : Hilliness.LargeHills; var t = Bench.PickTile(seed, b, hl); if (!t.Valid) { Tile = $"no {biome} on this planet, "; t = Bench.PickTile(seed, null); } if (t.Valid) Find.GameInitData.startingTile = t; else Find.GameInitData.ChooseRandomStartingTile();
                    if (feature != null && Real(DefDatabase<TileMutatorDef>.GetNamed(feature)) is { Valid: true } real) { Find.GameInitData.startingTile = real; Tile += ", a place that has it"; }
                    else if (feature != null) { Tile += ", put there"; var f = DefDatabase<TileMutatorDef>.GetNamed(feature); var x = Find.WorldGrid[Find.GameInitData.startingTile]; foreach (var o in x.Mutators.ToList()) x.RemoveMutator(o); x.AddMutator(f); }
                    try { var x = Find.WorldGrid[Find.GameInitData.startingTile]; Tile += $"{x.PrimaryBiome.defName}, {x.hilliness}, {x.temperature:0} °C, {x.rainfall:0} mm"; } catch { }
                    Bench.SetMapSize(size); Find.Scenario.PostIdeoChosen();
                }
                finally { Rand.PopState(); }
                LongEventHandler.ExecuteWhenFinished(() => LongEventHandler.QueueLongEvent(() => { if (stepKeyNow != null) StepPrint.Begin(stepKeyNow); Find.GameInitData.PrepForMapGen(); Find.GameInitData.startedFromEntry = true; Find.Scenario.PreMapGenerate(); }, "Play", "GeneratingMap", false, e => { Failed = e.GetType().Name + ": " + e.Message; Log.Error("[Gone to Plaid] Night run, making the map: " + e); }));
            }, "GeneratingWorld", false, e => { Failed = e.GetType().Name + ": " + e.Message; Log.Error("[Gone to Plaid] Night run, making the world: " + e); });
        }
        public static bool Playing => Current.ProgramState == ProgramState.Playing && !LongEventHandler.ShouldWaitForEvent && Find.CurrentMap != null;
        public static void NoPause() { Prefs.AutomaticPauseMode = AutomaticPauseMode.Never; }
        static int C(Map m, ThingRequestGroup g) => m.listerThings.ThingsInGroup(g).Count;
        public static readonly string CountHead = "colonists\tdowned\tprisoners\tanimals\tenemies\tpawns_all\tthings\tbuildings\titems\tplants\tfilth\tcorpses\tblueprints\tprojectiles_fires\tdesignations\twealth";
        public static string Counts(Map m) { var p = m.mapPawns; int down = 0; foreach (var x in p.FreeColonistsSpawned) if (x.Downed) down++; float wealth = 0; try { wealth = m.wealthWatcher.WealthTotal; } catch { } return $"{p.FreeColonistsSpawnedCount}\t{down}\t{p.PrisonersOfColonySpawnedCount}\t{p.AllPawnsSpawned.Count(x => x.RaceProps.Animal)}\t{m.attackTargetsCache.TargetsHostileToColony.Count}\t{p.AllPawnsSpawnedCount}\t{m.listerThings.AllThings.Count}\t{C(m, ThingRequestGroup.BuildingArtificial)}\t{C(m, ThingRequestGroup.HaulableEver)}\t{C(m, ThingRequestGroup.Plant)}\t{C(m, ThingRequestGroup.Filth)}\t{C(m, ThingRequestGroup.Corpse)}\t{C(m, ThingRequestGroup.Blueprint) + C(m, ThingRequestGroup.BuildingFrame)}\t{C(m, ThingRequestGroup.Projectile) + C(m, ThingRequestGroup.Fire)}\t{m.designationManager.AllDesignations.Count}\t{wealth:0}"; }

        // what grows with the age of a game and isn't on the map
        public static readonly string KeptHead = "world_pawns\ttales\tbattles\tbattle_entries\tarchive\tplay_log\tquests\tworld_objects\tletters\tjobs_pooled";
        public static string Kept() { int N(Func<int> f) { try { return f(); } catch { return -1; } } return $"{N(() => Find.WorldPawns.AllPawnsAliveOrDead.Count)}\t{N(() => Find.TaleManager.AllTalesListForReading.Count)}\t{N(() => Find.BattleLog.Battles.Count)}\t{N(() => Find.BattleLog.Battles.Sum(b => b.Entries.Count))}\t{N(() => Find.Archive.ArchivablesListForReading.Count)}\t{N(() => Find.PlayLog.AllEntries.Count)}\t{N(() => Find.QuestManager.QuestsListForReading.Count)}\t{N(() => Find.WorldObjects.AllWorldObjects.Count)}\t{N(() => Find.LetterStack.LettersListForReading.Count)}\t{N(() => SimplePool<Verse.AI.Job>.FreeItemsCount)}"; }

        // pieces of game code changed by this mod and by another one too
        static bool told; public static void Clashes()
        {
            if (told) return; told = true; try
            {
                var l = new List<string>(); foreach (var m in Harmony.GetAllPatchedMethods()) { var i = Harmony.GetPatchInfo(m); if (i == null) continue; string Kind(string o) => string.Join("+", new[] { (i.Prefixes.Any(p => p.owner == o), "before"), (i.Postfixes.Any(p => p.owner == o), "after"), (i.Transpilers.Any(p => p.owner == o), "rewritten"), (i.Finalizers.Any(p => p.owner == o), "at the end") }.Where(x => x.Item1).Select(x => x.Item2)); if (i.Owners.Contains(Optimizations.Id)) { var o = i.Owners.Where(x => !Optimizations.IsMine(x)).ToList(); if (o.Count > 0) l.Add($"{m.DeclaringType?.Name}.{m.Name}\tthis mod: {Kind(Optimizations.Id)}\t{string.Join("; ", o.Select(x => x + ": " + Kind(x)))}"); } }
                Night.Write(Path.Combine(Night.Dir, $"clashes_{LoadedModManager.RunningModsListForReading.Count}_mods.tsv"), $"game code\tthis mod\tothers ({l.Count} pieces changed by both)\n" + string.Join("\n", l.OrderBy(x => x)) + "\n"); try { File.WriteAllText(Path.Combine(Night.Dir, $"mods_shared_{LoadedModManager.RunningModsListForReading.Count}_mods.tsv"), CompatReport.Table()); } catch (Exception e) { Night.Note("which mods share game code: " + e.Message); } Night.Note($"pieces of game code changed by this mod and another one: {l.Count}{(StepAside.Told != "" ? "; stepping aside: " + StepAside.Told : "")}");
            }
            catch (Exception e) { Night.Note("looking for clashes: " + e.Message); }
        }
    }

    sealed class NightPlay : IBenchJob
    {
        enum St { Start, Making, Play, Engine, Kinds, Save, Saved, Loading, Loaded, Leaving, Snapshot, Menu, Gone }
        readonly string line, name, dir; readonly Dictionary<string, string> a; readonly Stopwatch clock = new Stopwatch(), whole = new Stopwatch(); St st = St.Start; Map map; NightPlayer player; int tick0, target, nextSample, nextDay, size; double minutes, gb; long lastSampleAt; int lastTick, errors0; long alloc0; int g0, g1, g2; TimeSpan pause0; string ended = "", first = "", summary = "";
        readonly List<int> records = new List<int>(), heaps = new List<int>(); double recordUntil = -1; bool crowdDone; int crowd, crowdAt; double menuLive, makeS, peakMake, liveStart, liveEnd, liveMenu, stageAt; int overTimes, sampleN; readonly List<(double day, double live, double committed, int things)> days = new List<(double, double, double, int)>(); long ticksAll; double playS; int sinceMenu;
        int I(string k, int d) => a.TryGetValue(k, out var v) && int.TryParse(v, out int x) ? x : d; double Dbl(string k, double d) => a.TryGetValue(k, out var v) && double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out double x) ? x : d; string S(string k, string d) => a.TryGetValue(k, out var v) ? v : d;
        static AutomaticPauseMode? pauseWas; int snapEvery, nextSnap, gasEvery, nextGas, gasPuffs; TurnsRun turns; MassOrders mass; Happenings happen; Ride ride;
        public NightPlay(string line, Dictionary<string, string> a) { this.line = line; this.a = a; name = S("name", "play"); dir = Path.Combine(Night.Dir, name); for (int i = 2; Directory.Exists(dir); i++) dir = Path.Combine(Night.Dir, name + "_" + i); Directory.CreateDirectory(dir); }
        string F(string n) => Path.Combine(dir, n); List<string> leftOut;

        public bool Frame()
        {
            Guard.Beat();
            switch (st)
            {
                case St.Start:
                    if (!JobUtil.AtMenu()) return false; pauseWas ??= Prefs.AutomaticPauseMode; NightGame.NoPause(); size = I("size", 250); gb = Night.Gb(a); minutes = Dbl("minutes", 60); target = I("ticks", 60000); crowd = I("crowd", 0); crowdAt = I("crowdat", 15000); { bool fx = I("fixes", 1) == 1; if (fx != Optimizations.Applied) Optimizations.Set(fx); } MapWork.Parts = MapWork.Usual; PartsCompare.Checks(false); PartsCompare.Zero(); ByTurns.Parts = 0; if (S("hunt", "0") == "1") { if (!FireHunt.Next(Night.Dir, MapWork.Usual, out long with)) return Finish("nothing left to find out"); MapWork.Parts = with; Night.Note($"{name}: parts {PartsCompare.Name(MapWork.Parts)}"); } else if (S("search", "0") == "1") { if (!PartSearch.Next(out leftOut)) { PartSearch.DropRest(); return Finish("nothing left to search for"); } PartSearch.Leave(leftOut); Night.Note($"{name}: without {leftOut.Count} parts and switches"); } else if (a.TryGetValue("without", out var wo) && long.TryParse(wo, out long less)) { MapWork.Parts &= ~less; Night.Note($"{name}: without {less}: {PartsCompare.Name(MapWork.Parts)}"); }
                    foreach (var x in S("rec", "").Split(',', StringSplitOptions.RemoveEmptyEntries)) if (int.TryParse(x, out int v)) records.Add(v); foreach (var x in S("heap", "").Split(',', StringSplitOptions.RemoveEmptyEntries)) if (int.TryParse(x, out int v)) heaps.Add(v); records.Sort(); heaps.Sort();
                    CleanUps.Begin(F("cleanups.tsv")); SaveDensity(); FrameSplit.Install(); JobUtil.CleanMemory(); menuLive = MemoryReport.Live().liveMb; Night.Running(line, dir); Guard.Begin(a.ContainsKey("load") ? "loading the save" : "making the map", gb, (int)(Dbl("makeminutes", 40) * 60), F("memory.tsv")); Night.Write(F("memory.tsv"), "seconds\tcommitted_MB\tin_memory_MB\tobjects_MB\tdoing\n");
                    Guard.MostSeconds(Dbl("makeminutes", 40) * 60); if (S("recstep", "") != "") { var rs = S("recstep", "").Split(':'); Guard.RecordStep(rs[0], rs.Length > 1 ? double.Parse(rs[1], CultureInfo.InvariantCulture) : 20, rs.Length > 2 ? double.Parse(rs[2], CultureInfo.InvariantCulture) : 30, name); }
            StepTimes.Reset(); StepGc.Reset(); MakingTable.Reset(); ColonyBuilder.Reset(); errors0 = Bench.errorsSeen; Making.Off = I("making", 1) == 0; PeopleCores.Off = I("peoplecores", 1) == 0; Sleepers.Off = I("sleepers", 1) == 0; QuickPeople.Off = I("quickpeople", 1) == 0; PeopleCores.Verify = I("peoplecores", 1) == 2; PeopleCores.From = I("peoplefrom", 1); Templates.Force(S("templates", "") == "" ? null : S("templates", "") != "0"); Making.Zero(); Making.Verify = S("checks", "0") == "1"; if (I("peopledata", 0) > 0) PeopleData.Begin(I("peopledata", 0), dir, name); whole.Restart(); clock.Restart(); if (S("genkinds", "0") == "1") FullProfile.Prepare(FullProfile.Timed, name + "-making"); if (S("recgen", "0") == "1") Recorder.Start("night-" + name + "-making"); JobUtil.MarkGc();
                    if (I("roots", 0) > 0) { Night.Note(name + ": " + RootCount.Start(I("roots", 0) > 1)); Night.Note(name + ": " + DistanceWays.Time()); RootCount.Mark(); }
                    if (a.ContainsKey("load")) { string save = S("load", "") == "large" ? LoadBench.DefaultSave : S("load", "").Replace('_', ' '); if (!LoadBench.Exists(save)) { Finish("no save called " + save); return true; } GameDataSaveLoader.LoadGame(save); } else { GcTuning.mapMbOverride = I("window", -1); NightGame.New(S("seed", "plaid"), size, S("biome", "TemperateForest"), (float)Dbl("planet", 0.3), S("feature", "") == "" ? null : S("feature", ""), S("hills", "") == "" ? null : S("hills", "")); }
                    st = St.Making; Bench.SetStatus($"night run, {name}: making the map ({size}x{size})"); return false;
                case St.Making:
                    if (NightGame.Failed != "") { if (Recorder.Recording) Recorder.Stop(); return Finish("the map couldn't be made: " + NightGame.Failed); } if (Current.ProgramState == ProgramState.Entry && !LongEventHandler.ShouldWaitForEvent && Current.Game == null && clock.Elapsed.TotalSeconds > 20) return Finish("back at the main menu without a map"); if (!NightGame.Playing) return false;
                    Made(); if (RootCount.On) Night.Write(F("roots.txt"), RootCount.Table(a.ContainsKey("load") ? "loading the save" : "making the map", 0)); if (S("lamps", "") != "" || I("burn", 0) > 0) { try { Night.Note(name + ": " + LampsTest.Run(Find.CurrentMap, S("lamps", ""), I("burn", 0), F("lamps.txt"))); } catch (Exception x) { Night.Note(name + ": the lamps: " + x); } } st = St.Play; return false;
                case St.Play: return Play();
                case St.Engine:
                    player.Frame(); FullProfile.PlayFrame(); if (clock.Elapsed.TotalSeconds < 15) return false; { int n = Find.TickManager.TicksGame - lastTick; Night.Write(F("engine.txt"), FullProfile.PlayEnd(name, clock.Elapsed.TotalMilliseconds / Math.Max(1, n), 0)); FullProfile.Forget(); }
                    try { Guard.Now("putting in the timers", 900, false); FullProfile.Prepare(FullProfile.Timed, name); FullProfile.PlayBegin(); lastTick = Find.TickManager.TicksGame; clock.Restart(); st = St.Kinds; } catch (Exception e) { Night.Note("timers: " + e.Message); st = St.Save; } return false;
                case St.Kinds:
                    player.Frame(); FullProfile.PlayFrame(); if (clock.Elapsed.TotalSeconds < 25 && Find.TickManager.TicksGame - lastTick < 5000) return false; { int n = Find.TickManager.TicksGame - lastTick; string t = FullProfile.PlayEnd(name, clock.Elapsed.TotalMilliseconds / Math.Max(1, n), 0); Night.Write(F("kinds.txt"), t); FullProfile.Forget(); KindTimes.Stop(); } st = St.Save; return false;
                case St.Save:
                    if (S("save", "0") != "1") return Leave(); { double need = map.listerThings.AllThings.Count * 400.0 + 8e9, room = 0; try { room = new DriveInfo(Path.GetPathRoot(GenFilePaths.SavedGamesFolderPath)).AvailableFreeSpace; } catch { } if (room < need) { summary += $"\nnot saved: {room / 1e9:0} GB free where the saves are, {need / 1e9:0} GB wanted"; Night.Note($"{name}: not saved, {room / 1e9:0} GB free, {need / 1e9:0} GB wanted"); return Leave(); } } Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; Guard.Now("saving", 900, false); Guard.ResetPeak(); clock.Restart(); try { GameDataSaveLoader.SaveGame(SaveName); } catch (Exception e) { summary += "\nsaving failed: " + e.Message; return Leave(); } st = St.Saved; return false;
                case St.Saved:
                    { if (clock.Elapsed.TotalSeconds < 3 || LongEventHandler.ShouldWaitForEvent) return false; var fi = new FileInfo(GenFilePaths.FilePathForSavedGame(SaveName)); long len = fi.Exists ? fi.Length : 0; if (len != changed) { changed = len; steady.Restart(); return false; } if (steady.Elapsed.TotalSeconds < 4 || len == 0 && clock.Elapsed.TotalSeconds < 300) return false; TestSaves.Wrote(SaveName); summary += $"\nsaved: {len / 1048576.0:N1} MB; {SaveBehind.Describe()}; most memory while saving {Guard.PeakC:N0} MB"; Night.Note($"{name}: saved, {len >> 20:N0} MB"); }
                    if (new FileInfo(GenFilePaths.FilePathForSavedGame(SaveName)).Length > (long)(Dbl("loadupto", 4000) * 1048576)) { summary += "\nnot loaded again: the file is too large for that"; Night.Note(name + ": the save isn't loaded again, it is too large"); TestSaves.Delete(SaveName); return Leave(); }
                    clock.Restart(); Guard.Now("loading its own save", 1500, true); Guard.ResetPeak(); GameDataSaveLoader.LoadGame(SaveName); st = St.Loading; return false;
                case St.Loading:
                    if (!NightGame.Playing) { if (Current.ProgramState == ProgramState.Entry && Current.Game == null && !LongEventHandler.ShouldWaitForEvent && clock.Elapsed.TotalSeconds > 20) { summary += "\nits own save couldn't be loaded"; return Leave(); } return false; }
                    summary += $"\nloaded again in {clock.Elapsed.TotalSeconds:0.0} s, most memory while loading {Guard.PeakC:N0} MB"; map = Find.CurrentMap; if (I("wake", 0) > 0) try { string t = Sleepers.Trial(map, I("wake", 0)); summary += "\nafter loading: " + t; Night.Note(name + ": " + t); } catch (Exception e) { Night.Note("waking the sleepers: " + e); } Guard.Now("playing after loading", 600, false); player = Player(); lastTick = Find.TickManager.TicksGame; clock.Restart(); st = St.Loaded; return false;
                case St.Loaded:
                    player.Frame(); if (Find.TickManager.TicksGame - lastTick < 2500 && clock.Elapsed.TotalSeconds < 60) return false; summary += $"\nplayed on after loading: {Find.TickManager.TicksGame - lastTick:N0} ticks in {clock.Elapsed.TotalSeconds:0.0} s"; try { if (S("keep", "0") == "1") File.Move(GenFilePaths.FilePathForSavedGame(SaveName), F(name + "_at_the_end.rws"), true); else TestSaves.Delete(SaveName); } catch { } return Leave();
                case St.Leaving:
                    if (!JobUtil.AtMenu()) return false; if (sinceMenu++ < 60) return false; try { LeakFixes.ForgetGame(); ForgetOldGames.ForgetAll(); } catch { } JobUtil.CleanMemory(); JobUtil.CleanMemory(); liveMenu = MemoryReport.Live().liveMb; summary += $"\nback at the main menu: {liveMenu:N0} MB alive ({liveMenu - menuLive:+#,0;-#,0;0} MB against before the test); {OldGames.Report(true)}";
                    if (I("memmap", 0) == 1) try { Night.Write(F("where_memory_is.txt"), "\nBACK AT THE MAIN MENU\n" + MemoryMap.Take()); } catch (Exception e) { Night.Note("where the memory is: " + e.Message); }
                    // every object that is left, with who holds it
                    if (I("menuheap", 0) == 1) { if (Recorder.Recording) Recorder.Stop(); if (Recorder.Start($"night-{name}-menu", heap: true)) { Guard.Now("writing down every object that is left", 600, false); clock.Restart(); st = St.Snapshot; return false; } Night.Note(name + ": the snapshot couldn't start: " + Recorder.LastError); }
                    return Finish(ended);
                case St.Snapshot:
                    if (clock.Elapsed.TotalSeconds < 30) return false; { var f = Recorder.Stop(); summary += "\nevery object that is left: " + Path.GetFileName(f ?? "nothing"); Night.Note($"{name}: every object left at the main menu: {Path.GetFileName(f ?? "nothing")}"); } return Finish(ended);
            }
            return false;
        }
        long changed = -1; readonly Stopwatch steady = new Stopwatch(); string saveName; string SaveName => saveName ??= TestSaves.Free("Plaid Night - " + name);
        NightPlayer Player() => new NightPlayer(map, GenText.StableStringHash(S("dice", name)) & 0xffff) { people = I("people", 60), perDay = Dbl("grow", 1), raidEvery = I("raids", 0), build = I("build", 1) == 1, orders = I("orders", 1) == 1, fight = I("fight", 1) == 1, look = I("look", 1) == 1, care = I("care", 1) == 1 };
        static int[] dens; void SaveDensity() { var s = PlaidMod.Settings; dens ??= new[] { s.densityPlants, s.densityAnimals, s.densityRocks, s.densityRuins, s.densityFilth, s.densitySmoke }; s.densityPlants = I("plants", 100); s.densityAnimals = I("animals", 100); s.densityRocks = I("rocks", 100); s.densityRuins = I("ruins", 100); }
        static void PutBack() { QuickPeople.Off = Sleepers.Off = PeopleCores.Off = PeopleCores.Verify = false; PeopleCores.From = 1; StillThere.End(); CleanUps.End(); ByTurns.Parts = 0; Making.Off = false; Templates.Force(null); GcTuning.mapMbOverride = -1; var s = PlaidMod.Settings; if (dens != null) { s.densityPlants = dens[0]; s.densityAnimals = dens[1]; s.densityRocks = dens[2]; s.densityRuins = dens[3]; s.densityFilth = dens[4]; s.densitySmoke = dens[5]; dens = null; } Limits.Reset(); if (pauseWas.HasValue) { Prefs.AutomaticPauseMode = pauseWas.Value; pauseWas = null; } ColonyBuilder.Lively = false; Night.Timing = false; FrameSplit.On = false; if (Optimizations.Applied != PlaidMod.Settings.optimizationsOn) try { Optimizations.Set(PlaidMod.Settings.optimizationsOn); } catch { } }

        void Made()
        {
            makeS = clock.Elapsed.TotalSeconds; Night.Write(F("steps.tsv"), MakingTable.Table()); peakMake = Guard.PeakC; map = Find.CurrentMap; if (Recorder.Recording) Recorder.Stop(); if (a.TryGetValue("group", out var grp)) Night.MadeIt(grp, $"{size}x{size}"); var now = PeakMemory.Now(); NightGame.Clashes();
            PeopleData.Write(); if (S("genkinds", "0") == "1") { Night.Write(F("making_by_part.txt"), FullProfile.Made("making a new map")); FullProfile.Forget(); KindTimes.Stop(); }
            first = $"map {map.Size.x}x{map.Size.z} ({NightGame.Tile}); ready after {makeS:0.0} s (planet {NightGame.worldS:0.0} s); most memory while making it {peakMake:N0} MB, now {now.committed:N0} MB; collections {JobUtil.GcCounts()}"; Night.Note($"{name}: {first}"); if (MakingTable.Top(1) != "") Night.Note($"{name}: slowest parts: {MakingTable.Top(8)}");
            Night.Write(F("making.txt"), first + "\nsteps, ms: " + string.Join(", ", StepTimes.Top(60).Select(x => $"{x.Key} {x.Value:0}")) + "\nmemory clean-ups put off: " + GcTuning.lastMapGen + "\nclean-ups by step: " + StepGc.Top(20) + "\n" + Making.Report() + "; " + string.Join("; ", new[] { RocksFast.Report(), NamesTaken.Report(), BigRooms.Report(), GroupPlaces.Report(), LightRoom.Report(), LavaLight.Report(), RiverDepths.Report(), RiverGrow.Report(), PeopleKnown.Report(), PeopleCores.Report(), Sleepers.Report(), QuickPeople.Report(), Wardrobe.Report(), Styles.Report(), PeopleKnown.Meter(), ReuseKnown.Report(), ShrineTable.Report(), HerdCount.Report(), RiverTiles.Report(), PollutionWhole.Report(), LightsFast.Report(), NoiseWide.Report() }.Where(x => x != "")) + "\n" + NightGame.CountHead + "\n" + NightGame.Counts(map) + "\n");
            // the print of the new map first, then some groups are woken with dice of their own, and once more
            if (S("print", "") != "") { try { Night.Note(name + ": " + MapPrint.Take(map, S("print", ""))); } catch (Exception e) { Night.Note("the map's print: " + e); } }
            if (I("wake", 0) > 0) { Rand.PushState(4711); try { string t = Sleepers.Trial(map, I("wake", 0)); summary += "\n" + t; Night.Note(name + ": " + t); if (S("print", "") != "") Night.Note(name + ", after waking: " + MapPrint.Take(map, S("print", "") + "_woken")); } catch (Exception e) { Night.Note("waking the sleepers: " + e); } finally { Rand.PopState(); } }
            Night.Write(F("samples.tsv"), "seconds\ttick\tday\ttook_s\tticks\tticks_per_s\ttick_ms\ttick_p50\ttick_p95\ttick_p99\ttick_max\tpictures\tpicture_ms\tticks_in_picture_ms\tmap_ms\tinterface_ms\tengine_ms\tpicture_p99_ms\tnew_objects_MB\tgc0\tgc1\tgc2\tgc_pause_ms\tcommitted_MB\tin_memory_MB\tobjects_MB\tview\t" + NightGame.CountHead + "\terrors\tparts_of_a_picture\n");
            Night.Write(F("days.tsv"), "day\ttick\tlive_MB\tcommitted_MB\tin_memory_MB\tengine_own_MB\tmesh_copies_MB\tgraphics_card_MB\tlists_MB\tlook_ms\t" + NightGame.CountHead + "\t" + NightGame.KeptHead + "\tdetails\n");
            if (I("memmap", 0) == 1) try { Night.Write(F("where_memory_is.txt"), "WITH THE NEW MAP\n" + MemoryMap.Take()); } catch (Exception e) { Night.Note("where the memory is: " + e.Message); }
            Limits.ForceSpeed = 0; Limits.ForcePictures = I("pictures", 10); Limits.ForceTickMs = I("tickms", 90); Guard.Now("playing", 600, false); player = Player(); if (!a.ContainsKey("load")) player.Begin(I("first", 5)); else ColonyBuilder.Lively = true;
            tick0 = lastTick = Find.TickManager.TicksGame; Night.Note(name + ": making the map, " + CleanUps.Now()); if (I("gone", 1) == 1) StillThere.Begin(); if (S("turns", "") != "") { turns = new TurnsRun(S("turns", ""), Dbl("turnsecs", 60), F("turns.txt")); if (turns.unknown != "") Night.Note(name + ": no such parts: " + turns.unknown); if (!turns.Any) turns = null; } if (I("mass", 0) > 0) mass = new MassOrders(map, I("mass", 200), I("queue", 100), I("massat", 1500), F("mass_orders.txt")); if (S("weather", "") != "" || S("raidat", "") != "") happen = new Happenings(map, S("weather", ""), S("raidat", ""), (float)Dbl("raidpoints", 5000)); if (I("ride", 0) == 1) ride = new Ride(map, F("ride.txt"));
            nextSample = tick0 + I("sample", 2500); nextDay = tick0 + 2500; clock.Restart(); stageAt = 0; snapEvery = I("snap", 0); nextSnap = tick0; gasEvery = I("gas", 0); nextGas = tick0 + gasEvery; Snapshots.Zero(); Mark(); Night.Ticks(); Night.Timing = true; FrameSplit.Begin(); if (S("watch", "0") == "1") { ColonyWatch.Begin(map, dir, I("watch_every", 500)); if (S("checks", "0") == "1") PartsCompare.Checks(true); } if (I("throws", 0) > 0) Rand.Seed = I("throws", 0); if (I("trace", 0) > 0) PlayTrace.Begin(map, dir, name, I("trace", 0));
        }
        void Mark() { lastSampleAt = Stopwatch.GetTimestamp(); lastTick = Find.TickManager.TicksGame; alloc0 = GC.GetTotalAllocatedBytes(false); g0 = GC.CollectionCount(0); g1 = GC.CollectionCount(1); g2 = GC.CollectionCount(2); pause0 = GC.GetTotalPauseDuration(); }

        bool Play()
        {
            FrameSplit.Frame(); if (turns != null && Find.TickManager.TicksGame - tick0 >= I("turnsat", 1000)) turns.Frame(clock.Elapsed.TotalSeconds); ColonyWatch.Now?.Frame(); if (Find.CurrentMap != map) { if (Find.Maps != null && Find.Maps.Contains(map)) Current.Game.CurrentMap = map; else return Finish("the map is gone"); } if (I("player", 1) == 1) player.Frame(); else Bench.KeepRunning(); int now = Find.TickManager.TicksGame, played = now - tick0; double min = clock.Elapsed.TotalMinutes;
            if (recordUntil > 0 && clock.Elapsed.TotalSeconds > recordUntil) { recordUntil = -1; var f = Recorder.Stop(); Night.Note($"{name}: recorded {Path.GetFileName(f ?? "nothing")} at {(now - tick0) / 60000.0:0.0} days"); }
            if (recordUntil < 0 && records.Count > 0 && played >= records[0]) { records.RemoveAt(0); if (Night.Room() && Recorder.Start($"night-{name}-tick{played}")) recordUntil = clock.Elapsed.TotalSeconds + Dbl("recsecs", 20); }
            if (!crowdDone && crowd > 0 && played >= crowdAt) { crowdDone = true; Guard.Now("placing people", (int)(Dbl("crowdminutes", 40) * 60), true); if (I("reccrowd", 0) == 1 && !Recorder.Recording) { string rn = "night-" + name + "-placing"; new System.Threading.Thread(() => { try { System.Threading.Thread.Sleep(3000); if (Recorder.Start(rn)) { System.Threading.Thread.Sleep(15000); Night.Note("recorded while placing people: " + Path.GetFileName(Recorder.Stop() ?? "nothing")); } } catch { } }) { IsBackground = true, Name = "plaid record placing" }.Start(); } var w = Stopwatch.StartNew(); ColonyBuilder.GrowTo(map, crowd, 11); Guard.Now("playing", 600, false); Night.Note($"{name}: {crowd} people, with their rooms, put on the map in {w.Elapsed.TotalSeconds:0.0} s; {ColonyBuilder.Describe(map)}"); summary += $"\n{crowd} people and their rooms put on the map in {w.Elapsed.TotalSeconds:0.0} s"; Guard.Beat(); }
            if (gasEvery > 0 && now >= nextGas) { nextGas = now + gasEvery; try { var who = map.mapPawns.FreeColonistsSpawned; if (who.Count > 0) { GasUtility.AddGas(who[now % who.Count].Position, map, GasType.BlindSmoke, 5.9f); gasPuffs++; if (gasPuffs == 1) Night.Note($"{name}: smoke put on the map, every {gasEvery} ticks"); } } catch (Exception e) { gasEvery = 0; Night.Note($"{name}: smoke: {e.Message}"); } }
            if (snapEvery > 0 && now >= nextSnap) { nextSnap = now + snapEvery; try { Snapshots.Take(map, dir, now - tick0); } catch (Exception e) { snapEvery = 0; Night.Note($"{name}: snapshot: {e}"); } }
            mass?.Frame(played); happen?.Frame(played); if (ride != null && played >= I("rideat", 250)) { ride.Frame(clock.Elapsed.TotalSeconds); if (ride.Done) ride = null; }
            if (now >= nextSample && (turns != null && played >= I("turnsat", 1000) || ride != null && played >= I("rideat", 250) || mass != null && !mass.Done && played >= I("massat", 1500))) nextSample = now + 500;
            if (now >= nextSample) { Sample(now); nextSample = now + (target > 1000000 ? 5000 : I("sample", 2500)); if (sampleN % 20 == 0) Bench.SetStatus($"night run, {name}: day {played / 60000.0:0.0} of {target / 60000.0:0}, {min:0} of at most {minutes:0} minutes"); }
            if (now >= nextDay && turns == null) { nextDay = now + I("look_every", 60000); Day(now); }
            if (Guard.Over) { Guard.Over = false; overTimes++; var p = Purge.Now($"over the limit of {gb:0} GB"); Night.Note($"{name}: {p}"); if (p.committedAfter > gb * 1024 * 0.97 || overTimes > 3) return Stop($"over the limit of {gb:0} GB in play"); }
            if (played >= target) return Stop("all ticks played"); if (min >= minutes) return Stop($"time is up ({minutes:0} minutes)"); return false;
        }

        void Sample(int now)
        {
            double took = (Stopwatch.GetTimestamp() - lastSampleAt) / (double)Stopwatch.Frequency; var t = Night.Ticks(); int n = now - lastTick; var r = FrameSplit.End(); var (c, w, h) = PeakMemory.Now(); double N(double x) => x; string f2(double x) => Night.N(N(x), "0.###"); ticksAll += n; playS += took; sampleN++;
            Night.Write(F("samples.tsv"), $"{f2(clock.Elapsed.TotalSeconds)}\t{now - tick0}\t{f2((now - tick0) / 60000.0)}\t{f2(took)}\t{n}\t{f2(n / Math.Max(0.001, took))}\t{f2(t.avg)}\t{f2(t.p50)}\t{f2(t.p95)}\t{f2(t.p99)}\t{f2(t.max)}\t{r.frames}\t{f2(r.total)}\t{f2(r.ticks)}\t{f2(r.map)}\t{f2(r.ui)}\t{f2(r.engine)}\t{f2(r.slow)}\t{f2((GC.GetTotalAllocatedBytes(false) - alloc0) / 1048576.0)}\t{GC.CollectionCount(0) - g0}\t{GC.CollectionCount(1) - g1}\t{GC.CollectionCount(2) - g2}\t{f2((GC.GetTotalPauseDuration() - pause0).TotalMilliseconds)}\t{c:0}\t{w:0}\t{h:0}\t{player.View}\t{NightGame.Counts(map)}\t{Bench.errorsSeen - errors0}\t{string.Join(", ", r.all.Where(x => x.ms > 0.05).OrderByDescending(x => x.ms).Take(12).Select(x => $"{x.name} {f2(x.ms)}"))}\n");
            Mark(); FrameSplit.Begin();
        }

        // once a day: what is really alive after a full clean-up, and what of the game only ever grows
        void Day(int now)
        {
            var t = Stopwatch.StartNew(); double day = (now - tick0) / 60000.0; var s = MemorySnap.Take($"day {day:0.0}", map); int things = map.listerThings.AllThings.Count; days.Add((day, s.live, s.committed, things)); if (liveStart == 0) liveStart = s.live; liveEnd = s.live;
            Night.Write(F("days.tsv"), $"{Night.N(day, "0.00")}\t{now - tick0}\t{s.live:0}\t{s.committed:0}\t{s.working:0}\t{s.native:0}\t{s.meshCopy:0}\t{s.gpu:0}\t{s.lists:0}\t{t.Elapsed.TotalMilliseconds:0}\t{NightGame.Counts(map)}\t{NightGame.Kept()}\t{s.nativeText} | {s.gpuText}\n");
            if (heaps.Count > 0 && day >= heaps[0] && !Recorder.Recording) { heaps.RemoveAt(0); if (Night.Room() && Recorder.Start($"night-{name}-heap-day{day:0}", heap: true)) recordUntil = clock.Elapsed.TotalSeconds + 40; }
            if (day > 0.5 && (int)Math.Round(day) % 10 == 0) try { Night.Write(F("where_memory_is.txt"), $"\nDAY {day:0.0}\n" + MemoryMap.Take()); } catch (Exception e) { Night.Note("where the memory is: " + e.Message); }
            try { StillThere.Look(F("still_there.txt")); } catch (Exception e) { Night.Note("what is still there: " + e.Message); }
            Mark(); Night.Ticks(); FrameSplit.Begin(); Guard.Beat();
        }

        bool Stop(string why)
        {
            ended = why; if (turns != null) { try { turns.End(clock.Elapsed.TotalSeconds); } catch (Exception e) { Night.Note("by turns: " + e.Message); } turns = null; } if (RootCount.On) { try { System.IO.File.AppendAllText(F("roots.txt"), "\n" + RootCount.Table("playing", Math.Max(1, Find.TickManager.TicksGame - tick0))); } catch (Exception x) { Night.Note("roots: " + x.Message); } RootCount.Stop(); } if (I("trace", 0) > 0) PlayTrace.End(leftOut != null ? "search" : I("fixes", 1) == 0 ? "base game" : MapWork.Parts == MapWork.Usual ? "the whole mod" : "some parts off"); if (ColonyWatch.Now != null) { try { string wt = ColonyWatch.Now.End(); summary += "\n" + wt; Night.Write(F("summary.txt"), wt); } catch (Exception e) { Night.Note("watching the colony: " + e); ColonyWatch.Now = null; } } if (Recorder.Recording) { Recorder.Stop(); recordUntil = -1; } Night.Timing = false; FrameSplit.On = false; int now = Find.TickManager.TicksGame; Night.Note($"{name}: {why}, {(now - tick0) / 60000.0:0.0} days in {clock.Elapsed.TotalMinutes:0.0} min"); Day(now); FrameSplit.On = false;
            var sb = new StringBuilder(); sb.AppendLine($"played {now - tick0:N0} ticks ({(now - tick0) / 60000.0:0.0} days) in {clock.Elapsed.TotalSeconds:N0} s, {(now - tick0) / clock.Elapsed.TotalSeconds:N0} ticks a second over all; {why}"); sb.AppendLine($"the player: {player.Report()}"); sb.AppendLine($"the colony at the end: {ColonyBuilder.Describe(map)}; what they do: {ColonyBuilder.Jobs(map)}");
            // memory that never comes back: how much more is alive per day, beside how many more things there are
            if (days.Count > 3) { var d = days.Skip(1).ToList(); double mx = d.Average(x => x.day), my = d.Average(x => x.live), sxx = d.Sum(x => (x.day - mx) * (x.day - mx)), slope = sxx > 0 ? d.Sum(x => (x.day - mx) * (x.live - my)) / sxx : 0; sb.AppendLine($"alive after a full clean-up: {d[0].live:N0} MB at day {d[0].day:0}, {d[d.Count - 1].live:N0} MB at day {d[d.Count - 1].day:0}: {slope:+0.0;-0.0} MB a day; things {d[0].things:N0} -> {d[d.Count - 1].things:N0}"); }
            if (I("memmap", 0) == 1) try { Night.Write(F("where_memory_is.txt"), "\nAFTER PLAYING\n" + MemoryMap.Take()); } catch (Exception e) { Night.Note("where the memory is: " + e.Message); }
            sb.AppendLine(CleanUps.Now()); sb.AppendLine("freeing memory on purpose: " + Purge.Now("test")); sb.AppendLine(Purge.Report()); sb.Append(PartsCompare.Report(Math.Max(1, now - tick0))); summary += "\n" + sb; Night.Write(F("summary.txt"), line + "\n" + first + "\n" + sb);
            if (why.StartsWith("over the limit")) return Leave();
            if (I("kinds", 1) == 1) { try { Guard.Now("putting in the timers", 900, false); FullProfile.Prepare(FullProfile.Engine, name); FullProfile.PlayBegin(); lastTick = Find.TickManager.TicksGame; clock.Restart(); st = St.Engine; return false; } catch (Exception e) { Night.Note("timers: " + e.Message); } }
            st = St.Save; return false;
        }
        bool Leave() { Guard.Now("going back to the main menu", 600, false); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; Limits.Reset(); ColonyBuilder.Lively = false; player = null; map = null; mass = null; happen = null; ride = null; turns = null; sinceMenu = 0; GenScene.GoToMainMenu(); st = St.Leaving; return false; }

        bool Finish(string why)
        {
            if (Snapshots.taken > 0) { string sn = $"snapshots of everything: {Snapshots.taken}; notes about rooms that weren't up to date: {Snapshots.stale:N0} {Snapshots.firstStale}"; summary += "\n" + sn; Night.Note($"{name}: {sn}"); Snapshots.Zero(); }
            Night.Write(F("summary.txt"), "\nEND: " + why + "\n" + summary + $"\nerrors {Bench.errorsSeen - errors0}; the whole test {whole.Elapsed.TotalMinutes:0.0} min\n");
            Night.Write(Path.Combine(Night.Dir, "results.tsv"), $"{DateTime.Now:MM-dd HH:mm}\tdone\t{line}\t{why}\tmade in {makeS:0.0} s, most memory then {peakMake:0} MB\t{ticksAll} ticks in {playS:0} s of play\talive {liveStart:0} -> {liveEnd:0} MB, at the menu {menuLive:0} -> {liveMenu:0} MB\terrors {Bench.errorsSeen - errors0}\n");
            try { File.AppendAllText(Bench.ReportPath, $"\n==================== Night run, {line}\n{first}\n{summary}\n"); } catch { } if (S("hunt", "0") == "1") try { Night.Note("search: " + FireHunt.Result(Night.Dir, MapWork.Usual, FireHunt.Deaths(F("colony.tsv")))); } catch (Exception e) { Night.Note("search: " + e.Message); } if (leftOut != null) try { PartSearch.Result(name); PartSearch.Back(leftOut); if (PartSearch.Done) PartSearch.DropRest(); } catch (Exception e) { Night.Note("search: " + e.Message); } Night.Note($"{name}: END ({why}), {whole.Elapsed.TotalMinutes:0.0} min"); PutBack(); MapWork.Parts = MapWork.Usual; PartsCompare.Zero(); Night.Ended(); st = St.Gone; Night.Quit("next test"); return true;
        }
        public void Abort(string why) { Night.Note($"{name}: stopped, {why}"); try { Night.Write(F("summary.txt"), "\nSTOPPED: " + why + "\n" + summary + "\n"); Night.Write(Path.Combine(Night.Dir, "results.tsv"), $"{DateTime.Now:MM-dd HH:mm}\tstopped\t{line}\t{why}\n"); } catch { } PutBack(); Night.Ended(); Night.Quit("after a stopped test"); }
    }

    // maps: every size on every kind of land with every seed, one after the other in the same session (so what the games before leave behind shows as well)
    sealed class NightMaps : IBenchJob
    {
        readonly string line, name, dir; readonly Dictionary<string, string> a; readonly List<(string biome, int size, string seed)> plan = new List<(string, int, string)>(); int at = -1, tick0, state, waited, errors0, failed; readonly Stopwatch clock = new Stopwatch(), whole = Stopwatch.StartNew(); double minutes, live, makeS; int play; NightPlayer player; readonly List<(string feature, bool before)> which = new List<(string, bool)>(); string print = ""; bool same; string Same() => $"same_{plan[at].seed}_{plan[at].size}_{which[at].feature}";
        string S(string k, string d) => a.TryGetValue(k, out var v) ? v : d; string F(string n) => Path.Combine(dir, n);
        public NightMaps(string line, Dictionary<string, string> a)
        {
            this.line = line; this.a = a; name = S("name", "maps"); dir = Path.Combine(Night.Dir, name); Directory.CreateDirectory(dir); minutes = double.Parse(S("minutes", "60"), CultureInfo.InvariantCulture); play = int.Parse(S("ticks", "2500")); int seeds = int.Parse(S("seeds", "2"));
            var biomes = S("biomes", "all") == "all" ? DefDatabase<BiomeDef>.AllDefsListForReading.Where(b => b.implemented && b.canBuildBase).Select(b => b.defName).ToList() : S("biomes", "").Split(',').ToList(); foreach (var z in S("sizes", "250").Split(',').Select(int.Parse)) for (int s = 0; s < seeds; s++) foreach (var b in biomes) plan.Add((b, z, "night" + s + "-" + b));
            if (S("repeat", "") != "") { var all = plan.ToList(); plan.Clear(); foreach (var q in all) for (int k = 0; k < int.Parse(S("repeat", "3")); k++) { plan.Add(q); which.Add((S("feature", "") == "" ? null : S("feature", ""), false)); } same = true; }
            // every feature a piece of land can have, each one twice: without the newest parts of the mod, then with them, on the same map
            if (S("features", "") != "") { var one = plan[0]; plan.Clear(); plan.Add(one); which.Add((null, false)); foreach (var d in DefDatabase<TileMutatorDef>.AllDefsListForReading) if (S("features", "") == "all" ? d.Worker != null : S("features", "").Split(',').Contains(d.defName)) for (int k = S("once", "0") == "1" ? 1 : 0; k < 2; k++) { plan.Add(one); which.Add((d.defName, k == 0)); } }
            Night.Running(line, dir); Night.Write(F("maps.tsv"), "biome\tsize\tseed\ttile\tseconds\tplanet_s\tmost_memory_MB\tcommitted_MB\talive_at_menu_before_MB\t" + NightGame.CountHead + "\tticks\tms_per_tick_with_pictures\terrors\tproblem\tsteps_ms\n"); Limits.ForceSpeed = 0; NightGame.NoPause(); errors0 = Bench.errorsSeen; MapWork.Parts = MapWork.Usual; PartsCompare.Checks(false);
        }
        public bool Frame()
        {
            Guard.Beat(); switch (state)
            {
                case 0:
                    if (!JobUtil.AtMenu() || waited++ < 30) return false; waited = 0; at++; if (at >= plan.Count || whole.Elapsed.TotalMinutes > minutes) { Done(at >= plan.Count ? "all maps made" : "time is up"); return true; } try { LeakFixes.ForgetGame(); ForgetOldGames.ForgetAll(); } catch { } live = MemoryReport.Live().liveMb;
                    Templates.Force(S("templates", "") == "" ? null : S("templates", "") != "0"); Guard.Begin($"making map {at + 1} of {plan.Count} ({plan[at].biome} {plan[at].size})", Night.Gb(a), 1800, F("memory.tsv")); StepTimes.Reset(); StepGc.Reset(); ColonyBuilder.Reset(); errors0 = Bench.errorsSeen; clock.Restart(); print = ""; if (which.Count > 0) { Making.Off = which[at].before; Making.Zero(); if (same) NightGame.StepKey = Same(); } NightGame.New(plan[at].seed, plan[at].size, plan[at].biome, 0.3f, which.Count > 0 ? which[at].feature : null); Bench.SetStatus($"night run, maps: {at + 1} of {plan.Count}"); state = 1; return false;
                case 1:
                    if (NightGame.Failed != "" || Current.ProgramState == ProgramState.Entry && !LongEventHandler.ShouldWaitForEvent && Current.Game == null && clock.Elapsed.TotalSeconds > 20) { failed++; Row("", 0, NightGame.Failed != "" ? NightGame.Failed : "back at the menu"); Home(); return false; }
                    if (!NightGame.Playing) return false; makeS = clock.Elapsed.TotalSeconds; if (which.Count > 0) { if (same) { print = StepPrint.End(Night.Dir) + "; " + MapPrint.Take(Find.CurrentMap, Same()); } else if (which[at].feature != null) try { print = MapPrint.Take(Find.CurrentMap, "feature_" + which[at].feature); } catch (Exception e) { print = "no print: " + e.Message; } Night.Note($"{name}: {which[at].feature ?? "warming up"} {(which[at].before ? "before" : "now")}: {makeS - NightGame.worldS:0.0} s; {print}"); Night.Write(F("features.txt"), $"{which[at].feature} {(which[at].before ? "before" : "now")}: {makeS - NightGame.worldS:0.0} s; {print}; memory clean-ups: {GcTuning.lastMapGen}\n    {string.Join(", ", StepTimes.Top(16).Select(x => $"{x.Key} {x.Value:0}"))}\n    {Making.Report()}; {GroupPlaces.Report()}; {LightRoom.Report()}; {RiverDepths.Report()}; {RiverGrow.Report()}; {PeopleKnown.Report()}; {PeopleCores.Report()}; {Sleepers.Report()}; {QuickPeople.Report()}; {PeopleKnown.Meter()}; {ReuseKnown.Report()}; {ShrineTable.Report()}; {HerdCount.Report()}; {PollutionWhole.Report()}\n"); } Guard.Now("playing on it", 600, false); ColonyBuilder.Lively = true; player = new NightPlayer(Find.CurrentMap, at) { people = 5, build = true }; counts = NightGame.Counts(Find.CurrentMap); steps = string.Join(", ", StepTimes.Top(14).Select(x => $"{x.Key} {x.Value:0}")); player.Begin(5); peak = Guard.PeakC; tick0 = Find.TickManager.TicksGame; clock.Restart(); state = 2; return false;
                case 2:
                    player.Frame(); if (Find.TickManager.TicksGame - tick0 < play && clock.Elapsed.TotalSeconds < 60) return false; Row(counts, clock.Elapsed.TotalMilliseconds / Math.Max(1, Find.TickManager.TicksGame - tick0), ""); if (at == plan.Count / 2) NightGame.Clashes(); Home(); return false;
            }
            return false;
        }
        string counts = "", steps = ""; double peak;
        void Row(string c, double ms, string problem) { var p = plan[at]; if (c == "") c = string.Concat(Enumerable.Repeat("\t", NightGame.CountHead.Count(x => x == '\t'))); Night.Write(F("maps.tsv"), $"{p.biome}{(which.Count > 0 ? " + " + which[at].feature + (which[at].before ? " (before)" : "") : "")}\t{p.size}\t{p.seed}\t{NightGame.Tile}\t{Night.N(makeS, "0.0")}\t{Night.N(NightGame.worldS, "0.0")}\t{(peak > 0 ? peak : Guard.PeakC):0}\t{PeakMemory.Now().committed:0}\t{live:0}\t{c}\t{play}\t{Night.N(ms, "0.000")}\t{Bench.errorsSeen - errors0}\t{problem}\t{steps}\n"); peak = makeS = 0; steps = ""; }
        void Home() { player = null; ColonyBuilder.Lively = false; if (Current.ProgramState == ProgramState.Playing) { Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; GenScene.GoToMainMenu(); } else if (Current.Game != null) { Current.Game = null; } Guard.Now("going back to the main menu", 600, false); state = 0; }
        void Done(string why) { Making.Off = false; Templates.Force(null); Limits.Reset(); try { LeakFixes.ForgetGame(); ForgetOldGames.ForgetAll(); } catch { } JobUtil.CleanMemory(); JobUtil.CleanMemory(); live = MemoryReport.Live().liveMb; Night.Write(Path.Combine(Night.Dir, "results.tsv"), $"{DateTime.Now:MM-dd HH:mm}\tdone\t{line}\t{why}\t{at} maps of {plan.Count}, {failed} failed\t\talive at the menu at the end {live:0} MB; {OldGames.Report(true)}\n"); Night.Note($"{name}: {why}, {at} maps of {plan.Count}, {failed} failed, {whole.Elapsed.TotalMinutes:0} min"); Night.Ended(); Night.Quit("next test"); }
        public void Abort(string why) { Making.Off = false; Templates.Force(null); Limits.Reset(); ColonyBuilder.Lively = false; Night.Note($"{name}: stopped, {why}"); Night.Ended(); Night.Quit("after a stopped test"); }
    }
}
