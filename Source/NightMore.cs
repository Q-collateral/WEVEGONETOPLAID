// More for the long unattended run: parts of the mod switched off and on by turns on a large map, orders for 200 people at once and long rows of them, every memory clean-up with what it gave back,
// things that are gone from the map but stay in memory, weather and raids at a chosen moment, a ride over the map with the camera. NightTests calls these; the options are in the queue's lines.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using GoneToPlaid.Benchmark;

namespace GoneToPlaid
{
    // turns=Ahead,Pockets,... turnsecs=60: each of these parts off and on every 4 to 8 pictures for so many seconds, then the next one, and so on in a circle until the test is over
    sealed class TurnsRun
    {
        readonly List<long> parts = new List<long>(); readonly double secs; int at = -1; double until; readonly string file; public int rounds; public readonly string unknown = "";
        public TurnsRun(string names, double secs, string file)
        {
            this.secs = secs; this.file = file; foreach (var n in names.Split(',', StringSplitOptions.RemoveEmptyEntries)) { long p = 0; foreach (var one in n.Split('+')) { var f = typeof(MapWork).GetField(one, BindingFlags.Public | BindingFlags.Static); if (f != null && f.IsLiteral) p |= (long)f.GetRawConstantValue(); else unknown += one + " "; } if (p != 0) parts.Add(p & MapWork.Parts); } parts.RemoveAll(p => p == 0);
        }
        public bool Any => parts.Count > 0;
        // once a picture, right after FrameSplit.Frame()
        public void Frame(double now)
        {
            if (now < until) return; if (at >= 0) Close(now); if (++at >= parts.Count) { at = 0; rounds++; } until = now + secs; FrameSplit.End(); ByTurns.Parts = parts[at]; FrameSplit.Begin();
        }
        void Close(double now) { var r = FrameSplit.End(); if (r.turns != "") Night.Write(file, $"{Night.N(now, "0")} s\t{r.turns.Trim()}\n"); FrameSplit.Begin(); }
        public void End(double now) { if (at >= 0) Close(now); ByTurns.Parts = 0; MapWork.Parts = MapWork.Usual; }
    }

    // mass=200 queue=100 massat=1500: what a player does with a large colony. Everybody marked, everybody called up, everybody sent across the map; then a long row of orders for each; then thousands of tiles to mine and cut and
    // a thousand walls to build. Of each: how long the click itself takes, and what the ticks and pictures after it cost beside those before.
    sealed class MassOrders
    {
        readonly Map map; readonly int people, row, first; readonly string file; int step, waitTick, tick0; long mark; double before; readonly System.Random dice = new System.Random(7); List<Pawn> men = new List<Pawn>(); public bool Done; int doneAtStart; long jobs0; static long started;
        public MassOrders(Map m, int people, int row, int first, string file) { map = m; this.people = people; this.row = row; this.first = first; this.file = file; if (put) return; put = true; try { new Harmony("wevegone.toplaid.nightmore").Patch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob)), postfix: new HarmonyMethod(typeof(MassOrders), nameof(Began))); } catch (Exception e) { Night.Note("orders begun can't be counted: " + e.Message); } }
        static double Ms(long t) => (Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency; void Say(string s) => Night.Write(file, s + "\n");
        static void Began(Pawn_JobTracker __instance) { if (counting && __instance.curJob != null && __instance.curJob.playerForced) started++; } static bool counting, put;
        string Since() { var r = FrameSplit.End(); var t = Night.Ticks(); FrameSplit.Begin(); return $"a tick {t.avg:0.00} ms (middle {t.p50:0.00}, 1 in 100 over {t.p99:0.0}, longest {t.max:0.0}), a picture without its ticks {r.Draw:0.0} ms, the interface {r.ui:0.0}, {t.n} ticks in {r.frames} pictures"; }
        void Wait(int ticks) { waitTick = Find.TickManager.TicksGame + ticks; Since(); }
        public void Frame(int played)
        {
            if (Done || played < first) return; int now = Find.TickManager.TicksGame; if (now < waitTick) return; var sel = Find.Selector; try
            {
                switch (step++)
                {
                    case 0: Say($"{map.Size.x} x {map.Size.z}, {map.mapPawns.FreeColonistsSpawnedCount} colonists, {map.mapPawns.AllPawnsSpawnedCount:N0} people and animals"); Wait(250); break;
                    case 1:
                    {
                        Say("before: " + Since()); men = map.mapPawns.FreeColonistsSpawned.Where(p => !p.Downed && !p.InMentalState && p.jobs != null && p.drafter != null).Take(people).ToList(); long t = Stopwatch.GetTimestamp(); sel.ClearSelection(); foreach (var p in men) sel.Select(p, false, false); Say($"marking {men.Count} people: {Ms(t):0.0} ms, {sel.NumSelected} marked"); Wait(250); break;
                    }
                    case 2: Say("while they are marked: " + Since()); { long t = Stopwatch.GetTimestamp(); foreach (var p in men) if (p.Spawned) p.drafter.Drafted = true; Say($"calling them up: {Ms(t):0.0} ms"); } Wait(60); break;
                    case 3:
                    {
                        Say("called up: " + Since()); men.RemoveAll(p => !p.Spawned || !p.Drafted); var c = ColonyBuilder.Center(map); for (int far = 90; far > 10; far -= 10) { var q = c + new IntVec3(far, 0, far / 2); if (q.InBounds(map) && q.Standable(map) && men.Count > 0 && men[0].CanReach(q, PathEndMode.OnCell, Danger.Deadly)) { c = q; break; } }
                        var g = sel.gotoController; long t = Stopwatch.GetTimestamp(); g.StartInteraction(c); foreach (var p in men) g.AddPawn(p); g.RecomputeDestinations(); double places = Ms(t); t = Stopwatch.GetTimestamp(); g.FinalizeInteraction(); Say($"sending {men.Count} to one place: finding a tile for each {places:0.0} ms, the orders {Ms(t):0.0} ms (with the tiles looked for once more, as the game does)"); Wait(10); break;
                    }
                    case 4: Say("the 10 ticks after it: " + Since()); Wait(600); break;
                    case 5:
                    {
                        Say("on their way: " + Since()); foreach (var p in men) if (p.Spawned && p.drafter != null) p.drafter.Drafted = false; men.RemoveAll(p => !p.Spawned || p.Downed || p.InMentalState || p.Dead); var hauls = map.listerHaulables.ThingsPotentiallyNeedingHauling().Take(4000).ToList(); var mid = ColonyBuilder.Center(map); int given = 0, refused = 0; long mem = GC.GetTotalAllocatedBytes(false), t = Stopwatch.GetTimestamp(); double longest = 0; jobs0 = started; counting = true;
                        foreach (var p in men)
                        {
                            long t1 = Stopwatch.GetTimestamp(); for (int k = 0; k < row; k++)
                            {
                                Job job = null; int kind = dice.Next(10); if (kind < 3 && hauls.Count > 0) { var x = hauls[dice.Next(hauls.Count)]; if (x.Spawned && !x.IsForbidden(p)) job = HaulAIUtility.HaulToStorageJob(p, x, false); } else if (kind < 6) { var c = mid + new IntVec3(dice.Next(-80, 81), 0, dice.Next(-80, 81)); var pl = c.InBounds(map) ? c.GetPlant(map) : null; if (pl != null && !pl.IsForbidden(p)) job = JobMaker.MakeJob(JobDefOf.CutPlant, pl); }
                                if (job == null) { var c = mid + new IntVec3(dice.Next(-60, 61), 0, dice.Next(-60, 61)); if (!c.InBounds(map) || !c.Standable(map)) { refused++; continue; } job = JobMaker.MakeJob(JobDefOf.Goto, c); } job.playerForced = true; if (p.jobs.TryTakeOrderedJob(job, JobTag.Misc, k > 0)) given++; else refused++;
                            }
                            longest = Math.Max(longest, Ms(t1));
                        }
                        double ms = Ms(t); doneAtStart = men.Sum(p => p.jobs.jobQueue.Count); Say($"a row of {row} orders for each of {men.Count}: {given:N0} taken, {refused:N0} not possible, in {ms:0.0} ms ({ms * 1000 / Math.Max(1, given):0.0} µs each, for one person at most {longest:0.0} ms), {(GC.GetTotalAllocatedBytes(false) - mem) / 1048576.0:0.0} MB; waiting now {doneAtStart:N0}, the longest row {men.Max(p => p.jobs.jobQueue.Count)}"); tick0 = now; Wait(250); break;
                    }
                    case 6: Say("the 250 ticks after it: " + Since()); Wait(1500); break;
                    case 7:
                    {
                        men.RemoveAll(p => !p.Spawned); Say($"working their rows off: {Since()}; {started - jobs0:N0} orders begun in {now - tick0:N0} ticks, still waiting {men.Sum(p => p.jobs.jobQueue.Count):N0}"); counting = false; long t = Stopwatch.GetTimestamp(); foreach (var p in men) p.jobs.ClearQueuedJobs(); Say($"throwing away what waits: {Ms(t):0.0} ms"); sel.ClearSelection();
                        var mid = ColonyBuilder.Center(map); var dm = map.designationManager; int mine = 0, cut = 0; t = Stopwatch.GetTimestamp(); for (int r = 5; r < 220 && mine + cut < 6000; r++) for (int k = -r; k <= r && mine + cut < 6000; k++) foreach (var c in new[] { mid + new IntVec3(k, 0, r), mid + new IntVec3(k, 0, -r), mid + new IntVec3(r, 0, k), mid + new IntVec3(-r, 0, k) }) { if (!c.InBounds(map) || c.Fogged(map)) continue; var e = c.GetFirstMineable(map); if (e != null) { if (mine < 3000 && dm.DesignationAt(c, DesignationDefOf.Mine) == null) { dm.AddDesignation(new Designation(c, DesignationDefOf.Mine)); mine++; } continue; } var pl = c.GetPlant(map); if (pl != null && cut < 3000 && dm.DesignationOn(pl) == null) { dm.AddDesignation(new Designation(pl, DesignationDefOf.CutPlant)); cut++; } }
                        Say($"{mine:N0} tiles to mine and {cut:N0} plants to cut marked in {Ms(t):0.0} ms"); int walls = 0; t = Stopwatch.GetTimestamp(); for (int r = 60; r < 400 && walls < 1000; r += 3) for (int k = -r; k <= r && walls < 1000; k += 2) { var c = mid + new IntVec3(k, 0, r); if (c.InBounds(map) && GenConstruct.CanPlaceBlueprintAt(ThingDefOf.Wall, c, Rot4.North, map, false, null, null, ThingDefOf.WoodLog).Accepted) { GenConstruct.PlaceBlueprintForBuild(ThingDefOf.Wall, c, map, Rot4.North, Faction.OfPlayer, ThingDefOf.WoodLog); walls++; } } Say($"{walls:N0} walls planned in {Ms(t):0.0} ms"); Wait(250); break;
                    }
                    case 8: Say("the 250 ticks after it: " + Since()); Wait(1500); break;
                    case 9: Say("working on it: " + Since()); Done = true; Night.Note("orders for many at once: done, see mass_orders.txt"); break;
                }
            }
            catch (Exception e) { Say("stopped at step " + step + ": " + e); Night.Note("orders for many at once stopped at step " + step + ": " + e.Message); Done = true; counting = false; }
        }
    }

    // Every memory clean-up: when, how long the game stood still, what each age of objects held before and after. A tiny object that is thrown away at once is noticed by the clean-up itself, so none is missed, also
    // while a map is made and no pictures are drawn.
    public static class CleanUps
    {
        static readonly object L = new object(); static StringBuilder sb; static string file; static volatile bool on; static readonly Stopwatch clock = new Stopwatch(); static long lastIndex; static double pausedAll; static readonly double[] byGen = new double[3]; static readonly int[] nGen = new int[3]; public static int Full;
        sealed class Bell { ~Bell() { if (!on || Environment.HasShutdownStarted) return; try { Ring(); } catch { } new Bell(); } }
        public static void Begin(string path) { lock (L) { sb = new StringBuilder("seconds\ttick\tnumber\tage\tstood_still_ms\tbeside_the_game\tmoved_together\tyoung_before\tyoung_after\tmiddle_before\tmiddle_after\told_before\told_after\tlarge_before\tlarge_after\tkept_MB\tgiven_back_MB\tcommitted_MB\tdoing\n"); file = path; lastIndex = 0; pausedAll = 0; Array.Clear(byGen); Array.Clear(nGen); } clock.Restart(); if (on) return; on = true; new Bell(); }
        static void Ring()
        {
            var i = GC.GetGCMemoryInfo(GCKind.Any); lock (L)
            {
                if (sb == null || i.Index == lastIndex) return; lastIndex = i.Index; int g = Math.Clamp(i.Generation, 0, 2); double ms = 0; foreach (var p in i.PauseDurations) ms += p.TotalMilliseconds; pausedAll += ms; byGen[g] += ms; nGen[g]++; if (g == 2) Full++; double M(long b) => b / 1048576.0; long before = 0, after = 0; foreach (var x in i.GenerationInfo) { before += x.SizeBeforeBytes; after += x.SizeAfterBytes; }
                var v = i.GenerationInfo.ToArray(); string G(int k) => k < v.Length ? $"{M(v[k].SizeBeforeBytes):0.0}\t{M(v[k].SizeAfterBytes):0.0}" : "0\t0"; int tick = -1; try { tick = Current.Game?.tickManager?.ticksGameInt ?? -1; } catch { }
                sb.Append($"{Night.N(clock.Elapsed.TotalSeconds, "0.00")}\t{tick}\t{i.Index}\t{g}\t{Night.N(ms, "0.00")}\t{(i.Concurrent ? 1 : 0)}\t{(i.Compacted ? 1 : 0)}\t{G(0)}\t{G(1)}\t{G(2)}\t{G(3)}\t{M(i.PromotedBytes):0.0}\t{M(before - after):0.0}\t{M(i.TotalCommittedBytes):0}\t{StepGc.current ?? ""}\n"); if (sb.Length > 1 << 16) Flush();
            }
        }
        static void Flush() { if (file != null && sb != null && sb.Length > 0) { Night.Write(file, sb.ToString()); sb.Clear(); } }
        public static string Now() { lock (L) return $"memory clean-ups: {nGen[0]:N0} of the young ({byGen[0]:N0} ms), {nGen[1]:N0} of the middle ({byGen[1]:N0} ms), {nGen[2]:N0} of all ({byGen[2]:N0} ms); the game stood still for {pausedAll / 1000:0.0} s"; }
        public static string End() { string s = Now(); lock (L) { Flush(); sb = null; file = null; } on = false; return s; }
    }

    // Is what leaves the map let go of? One in 32 things that are destroyed is remembered without holding it. After a clean-up of everything: which kinds are still there?
    public static class StillThere
    {
        public static bool On; static readonly List<(System.WeakReference<Thing> it, string kind, int tick)> gone = new List<(System.WeakReference<Thing>, string, int)>(); public static long destroyed; static int turn; static int fullAt = -1;
        static bool put; static void Destroyed(Thing __instance) { if (!On) return; destroyed++; if ((++turn & 31) == 0 && gone.Count < 200000) gone.Add((new System.WeakReference<Thing>(__instance), __instance.def?.defName ?? "?", GenTicks.TicksGame)); }
        public static void Begin() { if (!put) { put = true; try { new Harmony("wevegone.toplaid.nightmore").Patch(AccessTools.Method(typeof(Thing), nameof(Thing.Destroy)), postfix: new HarmonyMethod(typeof(StillThere), nameof(Destroyed))); } catch (Exception e) { Night.Note("what is destroyed can't be counted: " + e.Message); } } gone.Clear(); destroyed = 0; On = true; }
        // right after a full clean-up (look_every)
        public static void Look(string file)
        {
            if (!On) return; int now = GenTicks.TicksGame, old = 0; var left = new Dictionary<string, (int n, int since)>(); int alive = 0; var keep = new List<(System.WeakReference<Thing>, string, int)>(); foreach (var x in gone) { if (now - x.tick < 500) { keep.Add(x); continue; } old++; if (!x.it.TryGetTarget(out _)) continue; alive++; keep.Add(x); left.TryGetValue(x.kind, out var v); left[x.kind] = (v.n + 1, v.n == 0 ? x.tick : Math.Min(v.since, x.tick)); }
            Night.Write(file, $"tick {now:N0}: {destroyed:N0} things destroyed so far; of {old:N0} remembered ones {alive:N0} are still in memory{(alive > 0 ? ": " + string.Join(", ", left.OrderByDescending(x => x.Value.n).Take(24).Select(x => $"{x.Key} {x.Value.n} (since tick {x.Value.since:N0})")) : "")}\n"); gone.Clear(); gone.AddRange(keep);
        }
        public static void End() { On = false; gone.Clear(); }
    }

    // weather=SnowHard: this weather all the time. raidat=500,4000 raidpoints=8000: raids at these ticks.
    sealed class Happenings
    {
        readonly Map map; readonly WeatherDef weather; readonly List<int> raids; readonly float points; int next; public int came;
        public Happenings(Map m, string w, string at, float points) { map = m; weather = w == "" ? null : DefDatabase<WeatherDef>.GetNamedSilentFail(w); if (w != "" && weather == null) Night.Note("no weather called " + w); raids = at.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).OrderBy(x => x).ToList(); this.points = points; }
        public void Frame(int played)
        {
            if (weather != null && played >= next) { next = played + 250; if (map.weatherManager.curWeather != weather) { map.weatherManager.TransitionTo(weather); map.weatherManager.curWeatherAge = 4000; Night.Note("weather: " + weather.defName + " at tick " + played); } }
            while (raids.Count > 0 && played >= raids[0]) { raids.RemoveAt(0); try { var p = StorytellerUtility.DefaultParmsNow(IncidentCategoryDefOf.ThreatBig, map); p.forced = true; p.points = points; int had = map.mapPawns.AllPawnsSpawnedCount; var t = Stopwatch.StartNew(); bool ok = IncidentDefOf.RaidEnemy.Worker.TryExecute(p); came++; Night.Note($"raid at tick {played}: {(ok ? "came" : "didn't come")}, {map.mapPawns.AllPawnsSpawnedCount - had} people more on the map at once, {t.Elapsed.TotalMilliseconds:0} ms"); } catch (Exception e) { Night.Note("raid: " + e.Message); } }
        }
    }

    // ride=1: the camera flies over the map, near, middle, far and as far out as it goes, 20 seconds each: what a picture costs then
    sealed class Ride
    {
        readonly Map map; readonly string file; int phase = -1; double until, last; Vector3 at; static readonly (string name, float size, float speed)[] ways = { ("standing, near", 14, 0), ("flying, near", 14, 20), ("standing, middle", 30, 0), ("flying, middle", 30, 40), ("standing, far", 60, 0), ("flying, far", 60, 80), ("jumping to another place every second", 40, -1) }; double jump; readonly System.Random dice = new System.Random(3); public bool Done;
        public Ride(Map m, string file) { map = m; this.file = file; at = ColonyBuilder.Center(m).ToVector3Shifted(); }
        public void Frame(double now)
        {
            double dt = last == 0 ? 0 : now - last; last = now; if (Done) return; if (now >= until) { if (phase >= 0) { var r = FrameSplit.End(); Night.Write(file, $"{ways[phase].name}: {r.total:0.0} ms a picture (middle {r.middle:0.0}, 1 in 100 over {r.slow:0.0}), without the ticks {r.Draw:0.0}; {string.Join(", ", r.all.Where(x => x.ms > 0.1).OrderByDescending(x => x.ms).Take(12).Select(x => $"{x.name} {x.ms:0.0}"))}; squares there {MapPieces.Report()}\n"); FrameSplit.Begin(); } if (++phase >= ways.Length) { Done = true; return; } until = now + 20; FrameSplit.End(); FrameSplit.Begin(); }
            var w = ways[phase]; if (w.speed > 0) { at.x += (float)(w.speed * dt); if (at.x > map.Size.x - 80) at.x = 80; } else if (w.speed < 0 && now >= jump) { jump = now + 1; at = new Vector3(dice.Next(80, map.Size.x - 80), 0, dice.Next(80, map.Size.z - 80)); } Find.CameraDriver.SetRootPosAndSize(at, w.size);
        }
    }
}
