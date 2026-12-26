using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid.Benchmark
{
    // The burning colony, tick by tick, written down the same way with and without the mod: every decision of the enemies who are awake (focus.tsv), what everybody together does (flow.tsv),
    // who stands near the enemies (near.tsv), and one line of numbers for the whole test in trace.tsv of the night run. PartSearch looks for the part of the mod that makes the difference with these.
    public static class PlayTrace
    {
        static readonly Harmony h = new Harmony("wevegone.toplaid.trace"); static Map map; static string dir, name; static int t0, until, nextFlow, nextNear; static bool on, installed; static readonly StringBuilder focus = new StringBuilder(), flow = new StringBuilder(), near = new StringBuilder(), all = new StringBuilder(), steps = new StringBuilder();
        static readonly Dictionary<Pawn, string> who = new Dictionary<Pawn, string>(); static readonly Dictionary<Pawn, IntVec3> place = new Dictionary<Pawn, IntVec3>(); static readonly SortedDictionary<string, double> sums = new SortedDictionary<string, double>(StringComparer.Ordinal), firsts = new SortedDictionary<string, double>(StringComparer.Ordinal); static readonly Dictionary<string, double> part = new Dictionary<string, double>();
        static readonly List<string> columns = new List<string>(); static readonly List<int> shots = new List<int>(); static int problems; static IntVec3 hall; static readonly string[] kinds = { "people", "enemies", "animals", "others" };
        static int Now => Find.TickManager.TicksGame - t0; static string N(double x) => x.ToString("0.###", CultureInfo.InvariantCulture);
        static int Kind(Pawn p) => p.Faction == Faction.OfPlayer && p.RaceProps.Humanlike ? 0 : who.ContainsKey(p) ? 1 : p.RaceProps.Animal ? 2 : 3;
        static void Add(string k, double v = 1) { sums.TryGetValue(k, out var x); sums[k] = x + v; part.TryGetValue(k, out x); part[k] = x + v; }
        static void Try(Action a) { try { a(); } catch (Exception e) { if (problems++ < 4) Night.Note("trace: " + e.GetType().Name + " " + e.Message + " " + e.StackTrace?.Split('\n').FirstOrDefault()?.Trim()); } }
        static string Id(Thing t) => t == null ? "-" : $"{t.ThingID}@{t.Position.x},{t.Position.z}"; static string Id(LocalTargetInfo t) => t.HasThing ? Id(t.Thing) : t.IsValid ? $"{t.Cell.x},{t.Cell.z}" : "-";
        static void Tell(Pawn p, string what) { focus.Append(Now).Append('\t').Append(p.ThingID).Append('\t').Append(p.Position.x).Append('\t').Append(p.Position.z).Append('\t').Append(what).Append('\n'); }

        public static void Begin(Map m, string folder, string test, int ticks)
        {
            map = m; dir = folder; name = test; until = ticks; t0 = Find.TickManager.TicksGame; nextFlow = 0; nextNear = 0; problems = 0; who.Clear(); place.Clear(); sums.Clear(); firsts.Clear(); part.Clear(); columns.Clear(); shots.Clear(); focus.Clear(); flow.Clear(); near.Clear(); all.Clear(); steps.Clear(); all.Append("tick\tid\tname\tx\tz\tjob\tleft_to_the_next_tile\n"); steps.Append("tick\tplaces\tjobs\thealth\tdice\n"); on = true; hall = new IntVec3(533, 0, 545); if (!hall.InBounds(map)) hall = map.Center;
            Install(); Try(Awake); focus.Append("tick\tid\tx\tz\twhat\n"); near.Append("tick\tid\tname\tx\tz\tjob\ttarget\tdowned\ton_fire\tmoving\twaiting_for_a_path\ttemp\n"); Try(() => States(true));
        }
        static void Awake() { foreach (var p in map.mapPawns.AllPawnsSpawned) if (!who.ContainsKey(p) && p.HostileTo(Faction.OfPlayer) && !p.Downed && !((IAttackTarget)p).ThreatDisabled(null)) { who[p] = ""; Tell(p, $"awake: {p.kindDef.defName}, health {N(p.health.summaryHealth.SummaryHealthPercent)}"); } }

        static void States(bool all)
        {
            foreach (var p in who.Keys.ToList())
            {
                if (p.Destroyed || !p.Spawned) { if (who[p] != "gone") { who[p] = "gone"; focus.Append(Now).Append('\t').Append(p.ThingID).Append("\t\t\tgone\n"); } continue; }
                var j = p.CurJob; var s = p.stances.curStance; var b = s as Stance_Busy; var f = p.pather; string now = $"job {(j == null ? "-" : $"{j.def.defName} #{j.loadID} since {j.startTick - t0} for {j.expiryInterval} at {Id(j.targetA)}")}; stance {s.GetType().Name}{(b == null ? "" : " on " + Id(b.focusTarg))}; enemy {(p.mindState.enemyTarget == null ? "-" : p.mindState.enemyTarget.ThingID)}; {(f.Moving ? (f.curPath == null ? "waiting for a path" : "walking") + " to " + Id(f.Destination) : "standing")}; turn every {p.UpdateRateTicks}";
                if (all || who[p] != now) { who[p] = now; Tell(p, now); }
            }
        }

        static void Tick()
        {
            if (!on) return; int t = Now; if (t > until) return;
            Try(() =>
            {
                if (t % 60 == 0) Awake(); States(false); if (t <= 1500) Everybody(t); bool wide = t <= 3000; foreach (var p in map.mapPawns.AllPawnsSpawned)
                {
                    int k = Kind(p); string n = kinds[k]; if (k == 3) continue; var f = p.pather; if (f.Moving) { Add(n + " moving"); if (f.curPath == null) Add(n + " waiting for a path"); } if (p.stances.FullBodyBusy) Add(n + " busy"); if (place.TryGetValue(p, out var c) && c != p.Position) Add(n + " steps", Math.Max(Math.Abs(c.x - p.Position.x), Math.Abs(c.z - p.Position.z))); place[p] = p.Position;
                    if (k == 0) { if (p.Downed) Add("people down"); if (p.CurJobDef == JobDefOf.BeatFire) Add("people beating fires"); if (p.HasAttachment(ThingDefOf.Fire)) Add("people on fire"); }
                }
                if (t >= nextNear) { nextNear = t + (wide ? 50 : 500); foreach (var e in who.Keys) if (e.Spawned) foreach (var p in map.mapPawns.FreeColonistsSpawned) if (p.Position.InHorDistOf(e.Position, 20)) near.Append(t).Append('\t').Append(p.ThingID).Append('\t').Append(p.LabelShort).Append('\t').Append(p.Position.x).Append('\t').Append(p.Position.z).Append('\t').Append(p.CurJobDef?.defName).Append('\t').Append(p.CurJob == null ? "" : Id(p.CurJob.targetA)).Append('\t').Append(p.Downed ? 1 : 0).Append('\t').Append(p.HasAttachment(ThingDefOf.Fire) ? 1 : 0).Append('\t').Append(p.pather.Moving ? 1 : 0).Append('\t').Append(p.pather.Moving && p.pather.curPath == null ? 1 : 0).Append('\t').Append(N(p.AmbientTemperature)).Append('\n'); }
                if (t >= nextFlow) { int step = wide ? 10 : 50; nextFlow = t - t % step + step; Flow(t); }
                if (t == 1000 || t == 1500 || t == 3000) foreach (var kv in sums.ToList()) firsts[kv.Key + " by " + t] = kv.Value;
            });
        }
        // everybody's place and job: every tick as one number, every 25 ticks in full. Two tests with the same dice stay the same until something is worked out differently; here one sees when, and with whom
        static void Everybody(int t)
        {
            ulong places = 14695981039346656037UL, jobs = places, hurt = places; void Mix(ref ulong h, long v) => h = (h ^ (ulong)v) * 1099511628211UL; bool full = t % 25 == 0; foreach (var p in map.mapPawns.AllPawnsSpawned) { int cell = p.Position.z * 100000 + p.Position.x, job = p.CurJobDef?.index ?? -1; Mix(ref places, p.thingIDNumber); Mix(ref places, cell); Mix(ref jobs, p.thingIDNumber * 4096L + job); Mix(ref hurt, p.thingIDNumber); Mix(ref hurt, p.health.hediffSet.hediffs.Count); if (full) all.Append(t).Append('\t').Append(p.ThingID).Append('\t').Append(p.LabelShort).Append('\t').Append(p.Position.x).Append('\t').Append(p.Position.z).Append('\t').Append(p.CurJobDef?.defName).Append('\t').Append(p.pather.Moving ? N(p.pather.nextCellCostLeft) : "").Append('\n'); }
            steps.Append(t).Append('\t').Append(places.ToString("x16")).Append('\t').Append(jobs.ToString("x16")).Append('\t').Append(hurt.ToString("x16")).Append('\t').Append(Rand.StateCompressed.ToString("x16")).Append('\n');
        }
        static void Flow(int t)
        {
            var fires = map.listerThings.ThingsOfDef(ThingDefOf.Fire); double size = 0; foreach (var f in fires) size += ((Fire)f).fireSize; var r = hall.GetRoom(map); int inside = 0; if (r != null) foreach (var p in map.mapPawns.FreeColonistsSpawned) if (ReferenceEquals(p.GetRoom(), r)) inside++;
            part["fires now"] = fires.Count; part["size of all fires now"] = size; part["temperature of the hall now"] = r?.Temperature ?? 0; part["tiles of the hall now"] = r?.CellCount ?? 0; part["people in the hall now"] = inside; if (part.Count > columns.Count || part.Keys.Any(k => !columns.Contains(k))) foreach (var k in part.Keys) if (!columns.Contains(k)) columns.Add(k);
            foreach (var c in columns) { part.TryGetValue(c, out var v); if (v != 0) flow.Append(t).Append('\t').Append(c).Append('\t').Append(N(v)).Append('\n'); } part.Clear();
        }

        // the end of the test: the files, and one line of numbers for the search
        public static void End(string with)
        {
            if (!on) return; on = false; Try(() =>
            {
                File.WriteAllText(Path.Combine(dir, "focus.tsv"), focus.ToString()); File.WriteAllText(Path.Combine(dir, "flow.tsv"), "tick\twhat\tamount\n" + flow); File.WriteAllText(Path.Combine(dir, "near.tsv"), near.ToString()); File.WriteAllText(Path.Combine(dir, "everybody.tsv"), all.ToString()); File.WriteAllText(Path.Combine(dir, "steps.tsv"), steps.ToString());
                foreach (var kv in sums) firsts[kv.Key + " in all"] = kv.Value; int S(int upTo) => shots.Count(x => x <= upTo); firsts["flames by 1000"] = S(1000); firsts["flames by 1500"] = S(1500); firsts["flames by 3000"] = S(3000); firsts["first flame"] = shots.Count > 0 ? shots[0] : until; firsts["second flame"] = shots.Count > 1 ? shots[1] : until;
                var sb = new StringBuilder(); foreach (var kv in firsts) sb.Append(name).Append('\t').Append(with).Append('\t').Append(kv.Key).Append('\t').Append(N(kv.Value)).Append('\n'); File.AppendAllText(Path.Combine(Night.Dir, "trace.tsv"), sb.ToString()); Night.Note($"{name}: trace ({with}): flames at {string.Join(", ", shots.Take(12))}; people set on fire by 3000: {(firsts.TryGetValue("people set on fire by 3000", out var b) ? b : 0):0}; fires begun by 1000: {(firsts.TryGetValue("fires begun by 1000", out b) ? b : 0):0}; problems {problems}");
            }); try { h.UnpatchAll("wevegone.toplaid.trace"); } catch { } installed = false; map = null; who.Clear(); place.Clear(); focus.Clear(); flow.Clear(); near.Clear(); all.Clear(); steps.Clear();
        }

        // ---------------------------------------------------------------- what is listened to
        static void Install()
        {
            if (installed) return; installed = true; int missing = 0; void P(MethodBase m, string post, string pre = null) { if (m == null) { missing++; return; } try { h.Patch(m, pre == null ? null : new HarmonyMethod(typeof(PlayTrace), pre), post == null ? null : new HarmonyMethod(typeof(PlayTrace), post)); } catch (Exception e) { missing++; Night.Note("trace: " + m.Name + ": " + e.Message); } }
            P(AccessTools.Method(typeof(TickManager), "DoSingleTick"), nameof(AfterTick)); P(AccessTools.Method(typeof(JobGiver_AIFightEnemy), "TryGiveJob"), nameof(AfterFight)); P(AccessTools.Method(typeof(JobGiver_AIFightEnemy), "UpdateEnemyTarget"), nameof(AfterTarget), nameof(BeforeTarget)); P(AccessTools.Method(typeof(JobGiver_AIFightEnemy), "ShouldLoseTarget"), nameof(AfterLose));
            P(AccessTools.Method(typeof(CastPositionFinder), nameof(CastPositionFinder.TryFindCastPosition)), nameof(AfterCastPlace)); P(AccessTools.Method(typeof(AttackTargetFinder), nameof(AttackTargetFinder.BestAttackTarget)), nameof(AfterBest)); P(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob)), nameof(AfterStart)); P(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob)), null, nameof(BeforeEnd)); P(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.CheckForJobOverride)), null, nameof(BeforeReview));
            P(AccessTools.GetDeclaredMethods(typeof(Verb)).Where(m => m.Name == "TryStartCastOn").OrderByDescending(m => m.GetParameters().Length).FirstOrDefault(), nameof(AfterCast)); P(AccessTools.Method(typeof(Verb_SpewFire), "TryCastShot"), nameof(AfterFlame)); P(AccessTools.Method(typeof(Verb_BeatFire), "TryCastShot"), nameof(AfterBeat)); P(AccessTools.Method(typeof(Pawn_MeleeVerbs), nameof(Pawn_MeleeVerbs.TryMeleeAttack)), nameof(AfterMelee));
            P(AccessTools.Method(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.StartPath)), nameof(AfterPath)); P(AccessTools.Method(typeof(Pawn_PathFollower), "PatherArrived"), null, nameof(BeforeArrived)); P(AccessTools.Method(typeof(Pawn_PathFollower), "PatherFailed"), null, nameof(BeforeFailed)); P(AccessTools.Method(typeof(Fire), nameof(Fire.SpawnSetup)), nameof(AfterFire)); P(AccessTools.Method(typeof(Fire), nameof(Fire.DeSpawn)), null, nameof(BeforeFireEnds)); P(AccessTools.Method(typeof(FireUtility), nameof(FireUtility.TryAttachFire)), null, nameof(BeforeAttach));
            Night.Note($"trace: listening, {missing} functions not found");
        }
        static readonly AccessTools.FieldRef<Pawn_JobTracker, Pawn> ofJobs = AccessTools.FieldRefAccess<Pawn_JobTracker, Pawn>("pawn"); static readonly AccessTools.FieldRef<Pawn_PathFollower, Pawn> ofPath = AccessTools.FieldRefAccess<Pawn_PathFollower, Pawn>("pawn"); static readonly AccessTools.FieldRef<Pawn_MeleeVerbs, Pawn> ofMelee = AccessTools.FieldRefAccess<Pawn_MeleeVerbs, Pawn>("pawn");
        static bool F(Pawn p) => on && p != null && who.ContainsKey(p);
        static void AfterTick() => Tick();
        static void AfterFight(JobGiver_AIFightEnemy __instance, Pawn __0, Job __result) { if (F(__0)) Try(() => Tell(__0, $"  {__instance.GetType().Name} gives {(__result == null ? "nothing" : $"{__result.def.defName} at {Id(__result.targetA)} for {__result.expiryInterval}")}")); }
        static void BeforeTarget(Pawn __0, out Thing __state) => __state = F(__0) ? __0.mindState.enemyTarget : null;
        static void AfterTarget(Pawn __0, Thing __state) { if (F(__0)) Try(() => Tell(__0, $"  enemy was {Id(__state)}, is {Id(__0.mindState.enemyTarget)}")); }
        static void AfterLose(Pawn __0, bool __result) { if (F(__0) && __result) Try(() => Tell(__0, $"  gives up {Id(__0.mindState.enemyTarget)}")); }
        static void AfterCastPlace(CastPositionRequest __0, IntVec3 __1, bool __result) { if (F(__0.caster)) Try(() => Tell(__0.caster, $"  place to shoot at {Id(__0.target)} with {__0.verb?.GetType().Name}, range {N(__0.maxRangeFromTarget)}: {(__result ? $"{__1.x},{__1.z}" : "none")}")); }
        static void AfterBest(IAttackTargetSearcher __0, TargetScanFlags __1, float __4, IAttackTarget __result) { if (F(__0 as Pawn)) Try(() => { if (__result != null || Now % 60 < 4) Tell((Pawn)__0, $"  looks for somebody within {N(__4)} ({__1}): {Id(__result?.Thing)}"); }); }
        static void AfterStart(Pawn_JobTracker __instance, Job __0) { if (!on) return; Try(() => { var p = ofJobs(__instance); Add(kinds[Kind(p)] + " jobs begun"); if (Kind(p) == 0) Add("people begin " + __0?.def?.defName); if (F(p)) Tell(p, $"  begins {__0?.def?.defName} at {(__0 == null ? "-" : Id(__0.targetA))}"); }); }
        static void BeforeEnd(Pawn_JobTracker __instance, JobCondition __0) { if (!on) return; Try(() => { var p = ofJobs(__instance); Add(kinds[Kind(p)] + " jobs ended " + __0); if (F(p)) Tell(p, $"  ends {p.CurJobDef?.defName}: {__0}"); }); }
        static void BeforeReview(Pawn_JobTracker __instance) { if (!on) return; Try(() => { var p = ofJobs(__instance); Add(kinds[Kind(p)] + " jobs reviewed"); if (F(p)) Tell(p, $"  reviews {p.CurJobDef?.defName}"); }); }
        static void AfterCast(Verb __instance, LocalTargetInfo __0, bool __result) { var p = __instance.caster as Pawn; if (F(p)) Try(() => { Add($"enemies attack with {__instance.GetType().Name}{(__result ? "" : ", refused")}"); Tell(p, $"  attacks {Id(__0)} with {__instance.GetType().Name}: {(__result ? "yes" : "no")}"); }); }
        static void AfterFlame(Verb __instance, bool __result) { if (on) Try(() => { if (__result) shots.Add(Now); Add("flames"); if (__instance.caster is Pawn p && F(p)) Tell(p, $"  FLAMES at {Id(__instance.CurrentTarget)}: {__result}"); }); }
        static void AfterBeat(bool __result) { if (on) Try(() => Add(__result ? "fires beaten" : "fires missed")); }
        static void AfterMelee(Pawn_MeleeVerbs __instance, Thing __0, bool __result) { var p = ofMelee(__instance); if (F(p)) Try(() => { Add("enemies strike"); Tell(p, $"  strikes at {Id(__0)}: {__result}"); }); }
        static void AfterPath(Pawn_PathFollower __instance, LocalTargetInfo __0) { if (!on) return; Try(() => { var p = ofPath(__instance); Add(kinds[Kind(p)] + " paths begun"); if (F(p)) Tell(p, "  sets out for " + Id(__0)); }); }
        static void BeforeArrived(Pawn_PathFollower __instance) { if (!on) return; Try(() => { var p = ofPath(__instance); Add(kinds[Kind(p)] + " arrived"); if (F(p)) Tell(p, "  is there"); }); }
        static void BeforeFailed(Pawn_PathFollower __instance) { if (!on) return; Try(() => { var p = ofPath(__instance); Add(kinds[Kind(p)] + " paths failed"); if (F(p)) Tell(p, "  can't get there"); }); }
        static void AfterFire(Fire __instance, bool __1) { if (on && !__1) Try(() => { Add("fires begun"); Add("fires begun by " + ((__instance.instigator as Pawn)?.kindDef.defName ?? __instance.instigator?.def.defName ?? "nobody")); }); }
        static void BeforeFireEnds(Fire __instance) { if (on) Try(() => { Add("fires ended"); Add("size of fires that ended", __instance.fireSize); }); }
        static void BeforeAttach(Thing __0) { if (on && __0 is Pawn p && !p.HasAttachment(ThingDefOf.Fire)) Try(() => { Add(kinds[Kind(p)] + " set on fire"); if (p.Downed) Add(kinds[Kind(p)] + " set on fire while down"); }); }
    }

    // Which part of the mod makes the enemies more dangerous? The numbers of the tests without the mod and with all of it say what tells the two apart; then half of the suspects is left out, and again half,
    // until one is left. Every step is done twice, and a third time when the two don't agree.
    public static class PartSearch
    {
        sealed class State { public string stage = "start", number = "", end = ""; public double line; public bool baseHigh; public List<string> suspects = new List<string>(), gone = new List<string>(), trying = new List<string>(); public int calm, wild; }
        static string At => Path.Combine(Night.Dir, "part_search.txt"); static readonly string[] numbers = { "first flame", "second flame", "flames by 1000", "flames by 1500", "flames by 3000", "fires begun by 1000", "fires begun by 1500", "fires begun by Mech_Scorcher by 1500", "people set on fire by 1500", "people set on fire by 3000", "enemies strike by 1500", "enemies strike by 3000", "enemies steps by 1500" };
        static State Read()
        {
            var s = new State(); if (!File.Exists(At)) return s; string l = File.ReadLines(At).LastOrDefault(x => x.StartsWith("=")); if (l == null) return s; var p = l.Substring(1).Split('|'); List<string> L(string x) => x.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
            s.stage = p[0]; s.number = p[1]; s.line = double.Parse(p[2], CultureInfo.InvariantCulture); s.baseHigh = p[3] == "1"; s.suspects = L(p[4]); s.gone = L(p[5]); s.trying = L(p[6]); s.calm = int.Parse(p[7]); s.wild = int.Parse(p[8]); s.end = p[9]; return s;
        }
        static void Write(State s, string say) { File.AppendAllText(At, $"{say}\n={s.stage}|{s.number}|{s.line.ToString(CultureInfo.InvariantCulture)}|{(s.baseHigh ? 1 : 0)}|{string.Join(",", s.suspects)}|{string.Join(",", s.gone)}|{string.Join(",", s.trying)}|{s.calm}|{s.wild}|{s.end}\n"); Night.Note("search: " + say); }
        static IEnumerable<string> Switches => typeof(PlaidSettings).GetFields(BindingFlags.Instance | BindingFlags.Public).Where(f => f.FieldType == typeof(bool) && f.Name.StartsWith("speed") && (bool)f.GetValue(PlaidMod.Settings)).Select(f => f.Name);
        static IEnumerable<string> Parts => Enumerable.Range(0, 63).Where(i => (MapWork.Usual >> i & 1) != 0).Select(i => "part" + i);
        static string Say(IEnumerable<string> l) => string.Join(", ", l.Select(x => x.StartsWith("part") && int.TryParse(x.Substring(4), out int i) && i < MapWork.Names.Length ? MapWork.Names[i] : x)); static List<string> Half(List<string> l) => l.Take((l.Count + 1) / 2).ToList();
        public static bool Done => Read().stage == "done";

        // the tests of the search that are left in the list aren't needed any more
        public static void DropRest() { try { string f = Path.Combine(Bench.Folder, "BenchmarkQueue.txt"); if (!File.Exists(f)) return; var l = File.ReadAllLines(f); var k = l.Where(x => !x.Contains("search=1")).ToArray(); if (k.Length < l.Length) { File.WriteAllLines(f, k); Night.Note($"search: {l.Length - k.Length} tests not needed any more"); } } catch (Exception e) { Night.Note("search: " + e.Message); } }
        // what the next test leaves out; false: there is nothing (more) to find out
        public static bool Next(out List<string> off)
        {
            var s = Read(); off = s.trying; if (s.stage == "done") return false; if (s.stage != "start") return true;
            var v = new Dictionary<string, (List<double> calm, List<double> wild)>(); string f = Path.Combine(Night.Dir, "trace.tsv"); if (File.Exists(f)) foreach (var l in File.ReadLines(f)) { var p = l.Split('\t'); if (p.Length < 4 || !(p[1] == "base game" || p[1] == "the whole mod")) continue; if (!v.TryGetValue(p[2], out var x)) v[p[2]] = x = (new List<double>(), new List<double>()); (p[1] == "base game" ? x.calm : x.wild).Add(double.Parse(p[3], CultureInfo.InvariantCulture)); }
            int nb = v.TryGetValue("first flame", out var ff) ? ff.calm.Count : 0, nm = nb == 0 ? 0 : ff.wild.Count; if (nb < 3 || nm < 3) { s.stage = "done"; s.end = $"too few tests to compare with ({nb} without the mod, {nm} with it)"; Write(s, s.end); return false; }
            string best = null; double gap = 0; foreach (var n in numbers) { if (!v.TryGetValue(n, out var x)) continue; while (x.calm.Count < nb) x.calm.Add(0); while (x.wild.Count < nm) x.wild.Add(0); double sd = Math.Sqrt(Var(x.calm) + Var(x.wild)) + 1e-6, g; if (x.calm.Min() > x.wild.Max()) g = (x.calm.Min() - x.wild.Max()) / sd; else if (x.wild.Min() > x.calm.Max()) g = (x.wild.Min() - x.calm.Max()) / sd; else continue; if (best == null || g > gap) { best = n; gap = g; s.baseHigh = x.calm.Min() > x.wild.Max(); s.line = s.baseHigh ? (x.calm.Min() + x.wild.Max()) / 2 : (x.wild.Min() + x.calm.Max()) / 2; } }
            if (best == null) { s.stage = "done"; s.end = "no number tells the tests with and without the mod apart"; Write(s, s.end); return false; }
            s.number = best; s.stage = "parts"; s.trying = Parts.ToList(); off = s.trying; var y = v[best]; Write(s, $"'{best}' tells them apart: without the mod {string.Join(" ", y.calm)}, with it {string.Join(" ", y.wild)}; the line is {s.line:0.#}. First without all newer parts."); return true;
        }
        static double Var(List<double> l) { double m = l.Average(); return l.Sum(x => (x - m) * (x - m)) / Math.Max(1, l.Count - 1); }

        public static void Leave(List<string> off)
        {
            long parts = 0; bool sw = false; foreach (var o in off) if (o.StartsWith("part") && int.TryParse(o.Substring(4), out int i)) parts |= 1L << i; else sw = true; if (sw) { Optimizations.Set(false); foreach (var o in off) typeof(PlaidSettings).GetField(o)?.SetValue(PlaidMod.Settings, false); Optimizations.Set(true); } MapWork.Parts = MapWork.Usual & ~parts;
        }
        // the switches as they were (they are only changed in memory, the file with the settings is never written meanwhile)
        public static void Back(List<string> off) { foreach (var o in off) typeof(PlaidSettings).GetField(o)?.SetValue(PlaidMod.Settings, true); }

        public static void Result(string test)
        {
            var s = Read(); if (s.stage == "done" || s.stage == "start") return; double x = 0; bool any = false; foreach (var l in File.ReadLines(Path.Combine(Night.Dir, "trace.tsv"))) { var p = l.Split('\t'); if (p.Length >= 4 && p[0] == test) { any = true; if (p[2] == s.number) x = double.Parse(p[3], CultureInfo.InvariantCulture); } } if (!any) return;
            bool calm = s.baseHigh ? x > s.line : x < s.line; if (calm) s.calm++; else s.wild++; string what = $"without {s.trying.Count} ({(s.trying.Count > 6 ? Say(s.trying.Take(6)) + " ..." : Say(s.trying))}): {s.number} {x:0.#}, like {(calm ? "the base game" : "the mod")}"; if (s.calm < 2 && s.wild < 2) { Write(s, what); return; } calm = s.calm > s.wild; s.calm = s.wild = 0;
            switch (s.stage)
            {
                case "parts": if (calm) { s.suspects = Parts.ToList(); s.stage = "half"; } else { s.gone = Parts.ToList(); s.suspects = Switches.ToList(); s.stage = "switches"; } s.trying = s.stage == "half" ? Half(s.suspects) : s.gone.Concat(s.suspects).ToList(); break;
                case "switches": if (!calm) { s.stage = "done"; s.end = "it is none of the parts and none of the switches"; } else { s.stage = "half"; s.trying = s.gone.Concat(Half(s.suspects)).ToList(); } break;
                case "half": { var half = s.trying.Except(s.gone).ToList(); if (calm) s.suspects = half; else { s.gone = s.gone.Union(half).ToList(); s.suspects = s.suspects.Except(half).ToList(); } if (s.suspects.Count <= 1) { s.stage = "alone"; s.trying = s.suspects.ToList(); } else s.trying = s.gone.Concat(Half(s.suspects)).ToList(); break; }
                case "alone": s.stage = "done"; s.end = $"{Say(s.suspects)}{(calm ? " (left out alone, it is like the base game)" : " (left out alone it is still like the mod: there is more than one cause)")}"; break;
            }
            Write(s, what + (s.stage == "done" ? ". FOUND: " + s.end : $"; {s.suspects.Count} suspects left"));
        }
    }
}
