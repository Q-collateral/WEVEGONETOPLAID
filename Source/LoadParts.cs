using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace GoneToPlaid.Benchmark
{
    // A loaded game as numbers, before any of it is played: every thing with its values, the order of every list, what is on every tile, path costs, the
    // regions' lists, the pawns, the world. Two ways of loading the same save must give the same numbers.
    public static class LoadPrint
    {
        public sealed class One { public string name; public readonly List<(string what, ulong h, long n)> parts = new List<(string, ulong, long)>(); public int[] ids; public ulong[] things; public readonly Dictionary<int, string[]> pawns = new Dictionary<int, string[]>(); }
        static void Mix(ref ulong h, long v) { h = (h ^ (ulong)v) * 1099511628211UL; h ^= h >> 31; }
        static void Mix(ref ulong h, float v) => Mix(ref h, BitConverter.SingleToInt32Bits(v)); static void Mix(ref ulong h, string s) { if (s == null) { Mix(ref h, -7L); return; } foreach (char c in s) Mix(ref h, (long)c); Mix(ref h, s.Length); }
        const ulong Start = 14695981039346656037UL;
        static readonly AccessTools.FieldRef<TickList, List<Thing>> comingOf = AccessTools.FieldRefAccess<TickList, List<Thing>>("thingsToRegister"); static readonly AccessTools.FieldRef<TickList, List<List<Thing>>> bucketsOf = AccessTools.FieldRefAccess<TickList, List<List<Thing>>>("thingLists");
        static ulong Of(Thing t)
        {
            ulong h = Start; Mix(ref h, t.def.shortHash); Mix(ref h, t.thingIDNumber); Mix(ref h, t.Position.x * 100000L + t.Position.z); if (!t.def.randomizeRotationOnSpawn) Mix(ref h, t.Rotation.AsInt); /* (rock chunks: turned at random at every load, by the game too) */ Mix(ref h, t.def.useHitPoints ? t.HitPoints : 0); Mix(ref h, t.stackCount); Mix(ref h, t.Stuff?.shortHash ?? 0); Mix(ref h, t.Faction?.loadID ?? -1); Mix(ref h, t.mapIndexOrState); Mix(ref h, t.spawnedTick); Mix(ref h, t.despawnedTick); Mix(ref h, t.beenRevealed ? 1 : 0); Mix(ref h, t.overrideGraphicIndex ?? -1); Mix(ref h, t.tickDelta); Mix(ref h, t.questTags?.Count ?? -1); Mix(ref h, t.holdingOwner == null ? 0 : 1);
            if (t is Plant p) { Mix(ref h, p.growthInt); Mix(ref h, p.ageInt); Mix(ref h, p.unlitTicks); Mix(ref h, p.madeLeaflessTick); Mix(ref h, p.sown ? 1 : 0); } else if (t is Filth f) { Mix(ref h, f.growTick); Mix(ref h, f.thickness); Mix(ref h, f.disappearAfterTicks); Mix(ref h, f.sources?.Count ?? -1); Mix(ref h, f.drawInstances?.Count ?? -1); }
            else if (t is Pawn w) { Mix(ref h, w.kindDef?.shortHash ?? 0); Mix(ref h, w.Name?.ToStringFull); Mix(ref h, w.CurJobDef?.shortHash ?? 0); if (w.CurJob != null && w.CurJob.startTick != Find.TickManager.TicksGame) /* (a job begun while loading: a stroll goes somewhere else at every load, in the game too) */ { Mix(ref h, w.CurJob.targetA.ToString()); Mix(ref h, w.CurJob.targetB.ToString()); } Mix(ref h, w.health.hediffSet.hediffs.Count); foreach (var x in w.health.hediffSet.hediffs) { Mix(ref h, x.def.shortHash); Mix(ref h, x.Severity); } Mix(ref h, w.relations?.DirectRelations.Count ?? -1); if (w.needs != null) foreach (var x in w.needs.AllNeeds) Mix(ref h, x.CurLevel); Mix(ref h, w.inventory?.innerContainer.Count ?? -1); Mix(ref h, w.equipment?.Primary?.thingIDNumber ?? -1); Mix(ref h, w.apparel?.WornApparelCount ?? -1); if (w.ownership != null) Mix(ref h, w.ownership.OwnedBed?.thingIDNumber ?? -1); }
            else if (t is ThingWithComps c) { Mix(ref h, c.AllComps.Count); if (c is Building b) Mix(ref h, b.def.Size.x); if (c.compForbiddable != null) Mix(ref h, c.compForbiddable.Forbidden ? 1 : 0); }
            return h;
        }
        // a pawn's values with their names, for saying which one is different
        static string[] Values(Pawn w)
        {
            var l = new List<string>(); void V(string n, object v) => l.Add(n + " = " + (v is float f ? f.ToString("R") : v?.ToString() ?? "nothing")); void Try(string n, Func<object> f) { try { V(n, f()); } catch (Exception e) { V(n, e.GetType().Name); } }
            var j = w.CurJob; var d = w.jobs?.curDriver; Try("kind", () => w.kindDef?.defName); Try("name", () => w.Name?.ToStringFull); Try("place", () => w.Position); Try("facing", () => w.Rotation.AsInt); Try("hit points", () => w.def.useHitPoints ? w.HitPoints : 0); Try("stack", () => w.stackCount); Try("stuff", () => w.Stuff?.defName); Try("faction", () => w.Faction?.loadID ?? -1); Try("placed at tick", () => w.spawnedTick); Try("taken off at tick", () => w.despawnedTick); Try("ticks to catch up", () => w.tickDelta); Try("seen", () => w.beenRevealed); Try("drawing", () => w.overrideGraphicIndex); Try("quests", () => w.questTags?.Count ?? -1); Try("in a holder", () => w.holdingOwner != null);
            Try("job", () => w.CurJobDef?.defName); Try("target A", () => j?.targetA.ToString()); Try("target B", () => j?.targetB.ToString()); Try("conditions", () => string.Join(", ", w.health.hediffSet.hediffs.Select(x => x.def.defName + " " + x.Severity.ToString("R")))); Try("relations", () => w.relations?.DirectRelations.Count ?? -1); if (w.needs != null) foreach (var x in w.needs.AllNeeds) V("need " + x.def.defName, x.CurLevel); Try("carries", () => w.inventory?.innerContainer.Count ?? -1); Try("weapon", () => w.equipment?.Primary?.ThingID); Try("clothes", () => w.apparel?.WornApparelCount ?? -1); Try("bed", () => w.ownership?.OwnedBed?.ThingID);
            Try("(job's number)", () => j?.loadID); Try("(job began)", () => j?.startTick); Try("(job ends after)", () => j?.expiryInterval); Try("(step)", () => d?.CurToilIndex); Try("(steps)", () => d?.GetType().Name); Try("(ticks left)", () => d?.ticksLeftThisToil); Try("(posture)", () => w.jobs?.posture); Try("(walks to)", () => w.pather == null ? "" : w.pather.Moving + " " + w.pather.Destination); Try("(jobs waiting)", () => w.jobs?.jobQueue?.Count); Try("(mind)", () => w.mindState?.mentalStateHandler.CurStateDef?.defName); Try("(group)", () => w.lord?.loadID); return l.ToArray();
        }
        public static One Take(string name)
        {
            var o = new One { name = name }; void Add(string what, ulong h, long n) => o.parts.Add((what, h, n)); ulong h, k; long n;
            foreach (var m in Find.Maps)
            {
                string at = Find.Maps.Count > 1 ? "map " + m.Index + ": " : ""; var all = m.listerThings.AllThings; int[] ids = new int[all.Count]; var hs = new ulong[all.Count]; h = Start; for (int i = 0; i < all.Count; i++) { ids[i] = all[i].thingIDNumber; hs[i] = Of(all[i]); if (all[i] is Pawn pw) o.pawns[ids[i]] = Values(pw); Mix(ref h, (long)hs[i]); } if (o.ids == null) { o.ids = ids; o.things = hs; } Add(at + "all things, their values and order", h, all.Count);
                h = Start; n = 0; foreach (var t in m.spawnedThings) { Mix(ref h, t.thingIDNumber); n++; } Add(at + "the list of what is on the map", h, n);
                h = Start; n = 0; foreach (var kv in m.listerThings.listsByDef) { Mix(ref h, kv.Key.shortHash); foreach (var t in kv.Value) { Mix(ref h, t.thingIDNumber); n++; } } Add(at + "lists by kind", h, n);
                h = Start; n = 0; for (int g = 0; g < m.listerThings.listsByGroup.Length; g++) { var l = m.listerThings.listsByGroup[g]; if (l == null) continue; Mix(ref h, g); foreach (var t in l) { Mix(ref h, t.thingIDNumber); n++; } } Add(at + "lists by group", h, n);
                h = Start; n = 0; foreach (var l in m.thingGrid.thingGrid) { Mix(ref h, l.Count); foreach (var t in l) { Mix(ref h, t.thingIDNumber); n++; } } Add(at + "what lies on each tile", h, n);
                foreach (var (pg, pn) in new[] { (m.pathing.Normal.pathGrid, "path costs"), (m.pathing.FenceBlocked.pathGrid, "path costs, fences") }) { h = Start; for (int i = 0; i < pg.pathGrid.Length; i++) Mix(ref h, pg.pathGrid[i]); Add(at + pn, h, pg.pathGrid.Length); }
                h = k = Start; n = 0; int nr = 0; var nrs = new Dictionary<Region, int>(); foreach (var r in m.regionGrid.DirectGrid) { if (r == null) { Mix(ref k, -1); continue; } if (!nrs.TryGetValue(r, out int id)) { nrs[r] = id = nr++; foreach (var kv in r.ListerThings.listsByDef) { Mix(ref h, kv.Key.shortHash); foreach (var t in kv.Value) { Mix(ref h, t.thingIDNumber); n++; } } for (int g = 0; g < r.ListerThings.listsByGroup.Length; g++) { var l = r.ListerThings.listsByGroup[g]; if (l == null) continue; Mix(ref h, g); foreach (var t in l) Mix(ref h, t.thingIDNumber); } } Mix(ref k, id); } Add(at + "which region each tile is in", k, nr); Add(at + "the regions' lists", h, n);
                h = Start; foreach (var f in m.listerFilthInHomeArea.FilthInHomeArea) Mix(ref h, f.thingIDNumber); Add(at + "dirt in the home area", h, m.listerFilthInHomeArea.FilthInHomeArea.Count);
                h = Start; n = 0; foreach (var t in m.listerHaulables.ThingsPotentiallyNeedingHauling()) { Mix(ref h, t.thingIDNumber); n++; } Add(at + "what needs hauling", h, n);
                h = Start; n = 0; foreach (var b in m.listerBuildings.allBuildingsColonist) { Mix(ref h, b.thingIDNumber); n++; } Add(at + "the colony's buildings", h, n);
                h = Start; n = 0; foreach (var r in m.reservationManager.ReservationsReadOnly) { Mix(ref h, r.Claimant.thingIDNumber); Mix(ref h, r.Target.ToString()); n++; } Add(at + "reservations", h, n);
            }
            var tm = Find.TickManager; foreach (var (l, what) in new[] { ((TickList)AccessTools.Field(typeof(TickManager), "tickListNormal").GetValue(tm), "ticked often"), ((TickList)AccessTools.Field(typeof(TickManager), "tickListRare").GetValue(tm), "ticked sometimes"), ((TickList)AccessTools.Field(typeof(TickManager), "tickListLong").GetValue(tm), "ticked rarely") })
            { h = Start; n = 0; foreach (var t in comingOf(l)) { Mix(ref h, t.thingIDNumber); n++; } foreach (var b in bucketsOf(l)) foreach (var t in b) { Mix(ref h, t.thingIDNumber); n++; } Add(what, h, n); }
            h = Start; n = 0; foreach (var p in Find.WorldPawns.AllPawnsAliveOrDead) { Mix(ref h, p.thingIDNumber); Mix(ref h, p.Name?.ToStringFull); n++; } Add("pawns in the world", h, n);
            h = Start; n = Find.WorldGrid.Surface.TilesCount; for (int i = 0; i < n; i++) { var t = Find.WorldGrid[new PlanetTile(i, Find.WorldGrid.Surface)]; Mix(ref h, t.PrimaryBiome?.shortHash ?? 0); Mix(ref h, (int)t.hilliness); Mix(ref h, t.elevation); Mix(ref h, t.temperature); } Add("the world's tiles", h, n);
            h = Start; n = 0; foreach (var x in Find.WorldObjects.AllWorldObjects) { Mix(ref h, x.ID); Mix(ref h, x.Tile.tileId); n++; } Add("world objects", h, n); return o;
        }
        static string Diff(One a, One b, int id) { if (!a.pawns.TryGetValue(id, out var x) || !b.pawns.TryGetValue(id, out var y)) return ""; var only = x.Except(y).Select(v => (v, y.FirstOrDefault(u => u.Split(" = ")[0] == v.Split(" = ")[0]))).ToList(); return ": " + string.Join("; ", only.Select(v => v.v + ", here " + (v.Item2 == null ? "missing" : v.Item2.Substring(v.Item2.IndexOf(" = ") + 3)))); }
        public static string Compare(One a, One b)
        {
            var bad = new List<string>(); foreach (var x in a.parts) { var y = b.parts.FirstOrDefault(p => p.what == x.what); if (y.what == null) bad.Add(x.what + " is missing"); else if (y.h != x.h || y.n != x.n) bad.Add($"{x.what} ({x.n:N0} and {y.n:N0})"); } if (bad.Count == 0) return "";
            string first = ""; if (a.ids != null && b.ids != null) { var at = new Dictionary<int, ulong>(a.ids.Length); for (int i = 0; i < a.ids.Length; i++) at[a.ids[i]] = a.things[i]; int values = 0, only = 0; var some = new List<int>(); var extra = new List<int>(); for (int i = 0; i < b.ids.Length; i++) if (!at.TryGetValue(b.ids[i], out var v)) { only++; if (extra.Count < 6) extra.Add(b.ids[i]); } else if (v != b.things[i]) { values++; if (some.Count < 6) some.Add(b.ids[i]); } var mine = new HashSet<int>(b.ids); var gone = a.ids.Where(x => !mine.Contains(x)).ToList(); some.InsertRange(0, extra); var here = Find.Maps.SelectMany(m => m.listerThings.AllThings).Where(t => some.Contains(t.thingIDNumber)).ToList(); first = $"; things with other values {values:N0}, not in the other {only:N0}, missing here {gone.Count:N0}{(gone.Count > 0 ? " (" + string.Join(", ", gone.Take(6)) + ")" : "")}{(here.Count > 0 ? ": " + string.Join(", ", here.Select(t => t.ThingID + " at " + t.Position + (extra.Contains(t.thingIDNumber) ? " (NEW)" : "") + (t is Pawn p ? " (" + p.LabelShort + Diff(a, b, t.thingIDNumber) + ")" : ""))) : "")}"; }
            return string.Join(", ", bad) + first;
        }
    }

    // the view a save was left with, given back when a run starts to play: RimWorld updates pawns off screen less often, so runs with another view can't be compared
    public static class SameView
    {
        static Vector3 pos; static float size; static bool known; public static string Said = "";
        [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Expose)), BenchOnly]
        static class Patch_Expose { static void Postfix(CameraDriver __instance) { if (Scribe.mode != LoadSaveMode.LoadingVars) return; pos = (Vector3)AccessTools.Field(typeof(CameraDriver), "rootPos").GetValue(__instance); size = (float)AccessTools.Field(typeof(CameraDriver), "desiredSize").GetValue(__instance); known = true; } }
        [HarmonyPatch(typeof(Game), nameof(Game.InitNewGame)), BenchOnly]
        static class Patch_New { static void Prefix() => known = false; }
        public static void Give() { try { var c = Find.CameraDriver; if (c == null) return; var was = c.MapPosition; if (known) c.SetRootPosAndSize(pos, size); Said = $"view at {c.MapPosition}, size {(known ? size : c.ZoomRootSize):0.0}{(known && was != c.MapPosition ? " (was at " + was + ")" : "")}"; } catch (Exception e) { Said = "view: " + e.Message; } }
    }

    // the same moment of a game saved the game's way and with the file written by another thread, by turns: how long the game stands still, and is it the same file?
    static class SaveCompare
    {
        static string Same(string a, string b)
        {
            using var x = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20); using var y = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20); var p = new byte[1 << 20]; var q = new byte[1 << 20]; long at = 0; while (true)
            {
                int n = x.ReadAtLeast(p, p.Length, false), m = y.ReadAtLeast(q, q.Length, false); int k = p.AsSpan(0, n).CommonPrefixLength(q.AsSpan(0, m)); if (k < Math.Min(n, m) || n != m) { string S(byte[] z, int l) => Encoding.UTF8.GetString(z, Math.Max(0, k - 80), Math.Min(200, l - Math.Max(0, k - 80))).Replace("\r", "").Replace("\n", " ").Replace("\t", ""); return $"DIFFERENT at letter {at + k:N0}: \"{S(p, n)}\" / \"{S(q, m)}\""; } at += n; if (n == 0) return $"the same, letter for letter ({at:N0})";
            }
        }
        public static string Do()
        {
            var sb = new StringBuilder("    SAVING, the game's way, with the file written behind, and with plants and dirt written by all cores too, by turns\n"); string A = TestSaves.Free("plaid save test A"), B = TestSaves.Free("plaid save test B"); try
            {
                double[] sum = new double[3], most = new double[3]; string[] ways = { "the game's way", "written behind", "by all cores" }; for (int i = 0; i < 10; i++) { int way = i == 9 ? 2 : i % 3; bool behind = way > 0; SaveBehind.Off = !behind; SaveThings.Off = way < 2; SaveThings.Verify = i == 9; SaveThings.Zero(); string name = behind ? B : A; long a0 = GC.GetTotalAllocatedBytes(false); var p0 = GC.GetTotalPauseDuration(); var w = Stopwatch.StartNew(); GameDataSaveLoader.SaveGame(name); double s = w.Elapsed.TotalSeconds; TestSaves.Wrote(name); if (i < 9) { sum[way] += s; most[way] = Math.Max(most[way], s); } sb.AppendLine($"      {ways[way]}{(i == 9 ? ", compared (its time means nothing)" : "")}: {s:0.00} s, {(GC.GetTotalAllocatedBytes(false) - a0) >> 20:N0} MB of objects made, clean-ups {(GC.GetTotalPauseDuration() - p0).TotalMilliseconds:0} ms{(behind ? "; " + SaveBehind.Describe() : "")}{(way == 2 ? "; " + SaveThings.Describe() : "")}"); if (behind) sb.AppendLine("        " + Same(GenFilePaths.FilePathForSavedGame(A), GenFilePaths.FilePathForSavedGame(B))); }
                sb.AppendLine($"      in the middle: the game's way {sum[0] / 3:0.00} s, written behind {sum[1] / 3:0.00} s, by all cores {sum[2] / 3:0.00} s");
            }
            catch (Exception e) { sb.AppendLine("      failed: " + e); }
            finally { SaveBehind.Off = SaveThings.Off = SaveThings.Verify = false; foreach (var n in new[] { A, B }) TestSaves.Delete(n); }
            return sb.ToString();
        }
    }

    // "load parts": the same save loaded with none of the quicker loading, each part alone, and all of it; every loaded game is compared with the first
    internal sealed class LoadPartsBench : IBenchJob
    {
        sealed class Run { public string name; public bool on = true, check, rec; public int parts; public double playable, frames, slowest, paused, laterPaused, laterSlowest; public long peak, held, after; public string gc = "", same = "", report = ""; public Dictionary<string, double> d; }
        readonly List<Run> plan = new List<Run>(); readonly string save = LoadBench.DefaultSave; int index = -1; readonly Stopwatch clock = new Stopwatch(), menu = new Stopwatch(); enum St { Next, Loading, Frames, Play, Leaving } St st = St.Next; int frames, errors0; double slowest; LoadPrint.One first; long live;
        const double Seconds = 10;

        readonly bool quickRun;
        internal LoadPartsBench(bool withBase, bool quick = false)
        {
            quickRun = quick;
            void A(string n, int p, bool on = true, bool check = false, bool rec = false) => plan.Add(new Run { name = n, parts = p, on = on, check = check, rec = rec });
            if (quick) { A("None (as before)", 0); A("None (as before)", 0); for (int i = 0; i < 3; i++) A("All", LoadWork.All); A("All, checking", LoadWork.All, true, true); } else { if (withBase) A("the game without the mod's fixes", 0, false); A("None (as before)", 0); A("All", LoadWork.All); for (int i = 0; i < LoadWork.Names.Length; i++) A(char.ToUpper(LoadWork.Names[i][0]) + LoadWork.Names[i].Substring(1), 1 << i); A("All without \"no clean-ups\"", LoadWork.All & ~LoadWork.Memory); A("None (as before)", 0); A("All", LoadWork.All); A("All, checking", LoadWork.All, true, true); A("All, recorded", LoadWork.All, true, false, true); }
            var fi = new FileInfo(GenFilePaths.FilePathForSavedGame(save)); File.AppendAllText(Bench.ReportPath, "\n==================== Loading in parts " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + ": " + plan.Count + " loads of \"" + save + "\" (" + (fi.Exists ? (fi.Length >> 20).ToString("N0") : "?") + " MB)\n");
        }
        string Label => $"load {index + 1} of {plan.Count} ({plan[index].name})";
        public bool Frame()
        {
            switch (st)
            {
                case St.Next:
                    index++; if (index >= plan.Count) { Finish(); return true; } if (!LoadBench.Exists(save)) { Abort("the save isn't there"); return true; }
                    var r = plan[index]; Optimizations.Set(r.on); LoadWork.Parts = r.parts; LoadWork.Problem = ""; LoadMap.Verify = r.check; SaveText.Zero(); LoadMap.Zero(); JobUtil.CleanMemory(); live = GC.GetTotalMemory(false) >> 20; JobUtil.MarkGc(); PhaseTimes.Reset(); PhaseTimes.On = true; errors0 = Bench.errorsSeen; frames = 0; slowest = 0;
                    if (r.rec) Recorder.Start("loadparts" + (index + 1)); Bench.SetStatus(Label); PeakMemory.Start(); clock.Restart(); GameDataSaveLoader.LoadGame(save); st = St.Loading; return false;
                case St.Loading:
                    if (Current.ProgramState != ProgramState.Playing || LongEventHandler.ShouldWaitForEvent || Find.CurrentMap == null) return false;
                    r = plan[index]; r.playable = clock.Elapsed.TotalSeconds; r.peak = PeakMemory.PeakPrivMb; r.gc = JobUtil.GcCounts(); r.paused = JobUtil.GcPausedMs(); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; SameView.Give(); clock.Restart(); JobUtil.MarkGc(); st = St.Frames; return false;
                case St.Frames:
                    r = plan[index]; frames++; slowest = Math.Max(slowest, Time.unscaledDeltaTime * 1000.0); if (frames == 10) r.frames = clock.Elapsed.TotalSeconds; if (clock.Elapsed.TotalSeconds < 5 || frames < 10) return false; r.slowest = slowest; r.laterPaused = JobUtil.GcPausedMs();
                    if (r.rec && Recorder.Recording) r.report += "    recording: " + Path.GetFileName(Recorder.Stop() ?? "") + "\n"; PhaseTimes.On = false; r.d = PhaseTimes.Snapshot(); PeakMemory.Stop(); try { using var p = Process.GetCurrentProcess(); r.held = p.PrivateMemorySize64 >> 20; } catch { }
                    try { var print = LoadPrint.Take(r.name); if (first == null) { first = print; r.same = "the first: " + string.Join(", ", print.parts.Take(3).Select(x => $"{x.what} {x.n:N0}")); } else { string diff = LoadPrint.Compare(first, print); r.same = diff == "" ? $"the same game as in the first load ({print.parts.Count} parts compared, {print.ids.Length:N0} things)" : "DIFFERENT from the first load: " + diff; } } catch (Exception e) { r.same = "comparing failed: " + e; }
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast; slowest = 0; frames = 0; clock.Restart(); JobUtil.MarkGc(); st = St.Play; return false;
                case St.Play:
                    r = plan[index]; if (Find.TickManager.CurTimeSpeed == TimeSpeed.Paused) Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast; var ws = Find.WindowStack; if (ws != null) for (int i = ws.Windows.Count - 1; i >= 0; i--) if (i < ws.Windows.Count && ws.Windows[i].forcePause) ws.TryRemove(ws.Windows[i], false);
                    if (frames++ > 1) slowest = Math.Max(slowest, Time.unscaledDeltaTime * 1000.0); if (clock.Elapsed.TotalSeconds < Seconds) return false; r.laterSlowest = slowest; Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; if (quickRun && index == plan.Count - 2) r.report += SaveCompare.Do(); try { using var p = Process.GetCurrentProcess(); r.after = p.PrivateMemorySize64 >> 20; } catch { }
                    r.report += (r.on ? "    " + SaveText.Report() + "\n    " + LoadMap.Report() + "\n    memory clean-ups: " + GcTuning.lastLoad + (LoadWork.Problem == "" ? "" : "\n    PROBLEM: " + LoadWork.Problem) + "\n" : "");
                    File.AppendAllText(Bench.ReportPath, $"Load {index + 1} {DateTime.Now:HH:mm} {r.name}: playable after {r.playable:0.00} s; the first 10 frames {r.frames:0.00} s (slowest {r.slowest:0} ms in 5 s); then {Seconds:0} s of play, slowest frame {r.laterSlowest:0} ms; errors {Bench.errorsSeen - errors0}\n    {r.same}\n    {SameView.Said}; memory: {live:N0} MB of objects at the menu before, at most {r.peak:N0} MB held while loading, {r.held:N0} MB after, {r.after:N0} MB after playing; clean-ups while loading {r.gc}; paused {r.laterPaused:0} ms in the 5 s after\n    stages: {PhaseTimes.Top(r.d, null, 18)}\n{r.report}");
                    GenScene.GoToMainMenu(); st = St.Leaving; menu.Restart(); return false;
                case St.Leaving: if (!JobUtil.AtMenu()) { menu.Restart(); return false; } if (menu.Elapsed.TotalSeconds < 3) return false; st = St.Next; return false;
            }
            return false;
        }
        void Restore() { PhaseTimes.On = false; LoadMap.Verify = false; LoadWork.Parts = LoadWork.All; Optimizations.Set(PlaidMod.Settings.optimizationsOn); }
        void Finish()
        {
            Restore(); var sb = new StringBuilder("LOADING IN PARTS: WHAT EACH BRINGS\n                                       playable, s   first 10 frames, s   both, s   clean-ups, s   most memory   things read, s   placed, s   set up, s   links, s   drawing, s\n");
            double S(Run r, string k) => r.d != null && r.d.TryGetValue(k, out var v) ? v / 1000 : 0; foreach (var r in plan.Where(x => x.d != null)) sb.AppendLine($"  {r.name,-36} {r.playable,11:0.00} {r.frames,20:0.00} {r.playable + r.frames,9:0.00} {(r.paused + r.laterPaused) / 1000,14:0.00} {r.peak,10:N0} MB {S(r, "load: reading and parsing the file") + S(r, "load/save: the maps"),16:0.00} {S(r, "load: map finalize loading") - S(r, "map finalize init"),11:0.00} {S(r, "map finalize init"),11:0.00} {S(r, "load: cross references and post-load (all)"),10:0.00} {S(r, "map drawing: all sections"),12:0.00}");
            var bad = plan.Where(x => x.same.StartsWith("DIFF") || x.same.StartsWith("comp")).ToList(); sb.AppendLine(bad.Count == 0 ? "  Every load gave the same game." : "  NOT the same game: " + string.Join("; ", bad.Select(x => x.name))); File.AppendAllText(Bench.ReportPath, sb.ToString()); Bench.SetSummary(sb.ToString(), "loading in parts");
        }
        public void Abort(string why) { Restore(); PeakMemory.Stop(); if (Recorder.Recording) Recorder.Stop(); File.AppendAllText(Bench.ReportPath, "Loading in parts stopped: " + why + "\n"); }
    }
}
