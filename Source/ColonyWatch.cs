// Follows every single colonist of a test colony and writes down why people die: hunger, mood, mental breaks, wounds and who made them, fires, tending, beds. The same is written with this
// mod's fixes on and off, so the two can be laid beside each other. Only used by the night run ("watch=1"); its patches are put in when such a test begins and taken out after it.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using GoneToPlaid.Benchmark;

namespace GoneToPlaid
{
    public sealed class ColonyWatch
    {
        public static ColonyWatch Now; static readonly Harmony harmony = new Harmony("gonetoplaid.colonywatch");
        sealed class One { public string name; public readonly Dictionary<string, float> hurtBy = new Dictionary<string, float>(); public readonly List<string> story = new List<string>(); public int food, rest, mood, joy, firstSeen, lastSeen, downedAt = -1, breaks; public float ate; public string lastJob = ""; public int intervalsFrom; }
        readonly Map map; readonly string dir; readonly int t0, every, wide; int next, nextWide; readonly Dictionary<Pawn, One> all = new Dictionary<Pawn, One>(); readonly StringBuilder events = new StringBuilder();
        readonly Dictionary<string, int> count = new Dictionary<string, int>(); readonly Dictionary<string, double> damage = new Dictionary<string, double>(), causes = new Dictionary<string, double>(), roots = new Dictionary<string, double>(), eaten = new Dictionary<string, double>(); readonly List<Thought> groups = new List<Thought>(); int deaths, tends, tendWait; public static int problems; static string problem = "";
        double foodDrop, foodDue; long foodN;

        public ColonyWatch(Map m, string folder, int every)
        {
            map = m; dir = folder; this.every = every; wide = 2500; t0 = Find.TickManager.TicksGame; next = t0; nextWide = t0; problems = 0; problem = "";
            File.WriteAllText(F("colony.tsv"), "day\tpeople\tdowned\tdowned_in_bed\tfood_mean\tfood_lowest\thungry\tvery_hungry\tstarving\trest_mean\ttired_out\tmood_mean\tmood_goes_to\tbelow_minor\tbelow_major\tbelow_extreme\tjoy_mean\tpain_mean\tbleeding\tneed_tending\tin_breaks\tasleep\ttemp_mean\ttemp_min\ttemp_max\tfires\tenemies\tenemies_awake\tstored_food\tmeals_on_map\tmedicine\tbeds\tdeaths\tbreaks\tsocial_fights\tfires_begun\ttended\tdrafted\twith_weapon\tjobs\tstates\tconditions\n");
            File.WriteAllText(F("people.tsv"), "tick\tid\tname\tfood\thunger\thours_since_meal\trest\tmood\tmood_goes_to\tminor\tmajor\textreme\tjoy\tpain\tbleed\tawareness\tmoving\tneeds_tending\tdowned\tin_bed\tstate\tjob\tdrafted\tx\tz\ttemp\tconditions\n");
            File.WriteAllText(F("deaths.tsv"), "day\tname\tage\tcause\tby\tcondition\tfirst_cause\tfood\trest\tmood\tstate\tdowned_hours\tin_bed\ttended\tbleed\ttemp\thours_since_meal\tconditions\thurt_by\tstory\n");
            File.WriteAllText(F("thoughts.tsv"), "day\tthought\tpeople\tmood_all_together\n");
        }
        string F(string n) => Path.Combine(dir, n); static string f(double x, string s = "0.00") => x.ToString(s, CultureInfo.InvariantCulture); static void Add(Dictionary<string, double> d, string k, double v) { d.TryGetValue(k, out var x); d[k] = x + v; }
        void Did(string k) { count.TryGetValue(k, out int x); count[k] = x + 1; } int C(string k) => count.TryGetValue(k, out int x) ? x : 0;
        double Day => (Find.TickManager.TicksGame - t0) / 60000.0;
        static bool Ours(Pawn p) => p != null && p.RaceProps.Humanlike && p.Faction == Faction.OfPlayer;
        One Of(Pawn p) { if (!all.TryGetValue(p, out var o)) { all[p] = o = new One { name = p.LabelShort, firstSeen = Find.TickManager.TicksGame, intervalsFrom = Find.TickManager.TicksGame }; } return o; }
        void Tell(Pawn p, string what, bool log = true) { var o = Of(p); string s = $"d{f(Day)} {what}"; o.story.Add(s); if (o.story.Count > 24) o.story.RemoveAt(0); if (log) events.Append(f(Day, "0.000")).Append('\t').Append(p.ThingID).Append('\t').Append(o.name).Append('\t').Append(what).Append('\n'); }
        static void Try(Action a) { try { a(); } catch (Exception e) { if (problems++ < 5) { problem += e.GetType().Name + ": " + e.Message + " " + e.StackTrace?.Split('\n').FirstOrDefault()?.Trim() + "\n"; Night.Note("watching the colony: " + problem); } } }

        public static void Begin(Map m, string folder, int every)
        {
            Now = new ColonyWatch(m, folder, every); Install(); Now.Look(true);
        }
        // the number of methods that couldn't be reached
        public static int Install()
        {
            var T = typeof(ColonyWatch); int bad = 0;
            void P(Type t, string n, string pre, string post, Type[] args = null) { try { var x = args == null ? AccessTools.Method(t, n) : AccessTools.Method(t, n, args); if (x == null) throw new Exception("not found"); harmony.Patch(x, pre == null ? null : new HarmonyMethod(AccessTools.Method(T, pre)) { priority = Priority.First }, post == null ? null : new HarmonyMethod(AccessTools.Method(T, post)) { priority = Priority.Last }); } catch (Exception e) { bad++; Night.Note($"watching the colony: {t.Name}.{n}: {(e.InnerException ?? e).Message}"); } }
            P(typeof(Pawn), nameof(Pawn.Kill), nameof(Killed), null); P(typeof(Pawn_HealthTracker), "MakeDowned", null, nameof(Down)); P(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.PostApplyDamage), nameof(Hurt), null); P(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.AddHediff), null, nameof(Got), new[] { typeof(Hediff), typeof(BodyPartRecord), typeof(DamageInfo?), typeof(DamageWorker.DamageResult) });
            P(typeof(MentalStateHandler), nameof(MentalStateHandler.TryStartMentalState), null, nameof(Broke)); P(typeof(Pawn_InteractionsTracker), nameof(Pawn_InteractionsTracker.StartSocialFight), nameof(Brawl), null); P(typeof(TendUtility), nameof(TendUtility.DoTend), nameof(Tended), null); P(typeof(FireUtility), nameof(FireUtility.TryStartFireIn), null, nameof(Lit)); P(typeof(FireUtility), nameof(FireUtility.TryAttachFire), nameof(OnFire), null);
            P(typeof(Thing), nameof(Thing.Ingested), nameof(BeforeMeal), nameof(Ate)); P(typeof(Need_Food), nameof(Need.NeedInterval), nameof(FoodBefore), nameof(FoodAfter)); P(typeof(Need_Rest), nameof(Need.NeedInterval), null, nameof(RestDone)); P(typeof(Need_Mood), nameof(Need.NeedInterval), null, nameof(MoodDone)); P(typeof(Need_Joy), nameof(Need.NeedInterval), null, nameof(JoyDone));
            return bad;
        }
        static readonly AccessTools.FieldRef<Need, Pawn> owner = AccessTools.FieldRefAccess<Need, Pawn>("pawn"); static readonly AccessTools.FieldRef<Pawn_HealthTracker, Pawn> sick = AccessTools.FieldRefAccess<Pawn_HealthTracker, Pawn>("pawn"); static readonly AccessTools.FieldRef<MentalStateHandler, Pawn> mad = AccessTools.FieldRefAccess<MentalStateHandler, Pawn>("pawn"); static readonly AccessTools.FieldRef<Pawn_InteractionsTracker, Pawn> talker = AccessTools.FieldRefAccess<Pawn_InteractionsTracker, Pawn>("pawn");

        // who or what did it
        static string Who(Thing t)
        {
            if (t == null) return "nobody"; if (t is Pawn q) { string s = q.InMentalState ? " in " + q.MentalStateDef.defName : ""; if (Ours(q)) return "colonist" + (q.Drafted ? " in arms" : "") + s; if (q.RaceProps.Animal) return (q.Faction == Faction.OfPlayer ? "own animal " : "wild ") + q.def.defName + s; return (q.Faction?.def.defName ?? "no faction") + " " + q.kindDef.defName + s; }
            return t.def.defName;
        }
        static string By(DamageInfo d) { string w = Who(d.Instigator); return d.Def?.defName + " by " + (w == "nobody" && d.Weapon != null ? "nobody with " + d.Weapon.defName : w); }

        static void Killed(Pawn __instance, DamageInfo? dinfo, Hediff exactCulprit) { if (Now == null || !Ours(__instance) || __instance.Dead) return; Try(() => Now.Death(__instance, dinfo, exactCulprit)); }
        void Death(Pawn p, DamageInfo? d, Hediff h)
        {
            deaths++; var o = Of(p); int now = Find.TickManager.TicksGame; string cond = h?.def.defName ?? "", cause = d.HasValue ? By(d.Value) : cond != "" ? cond : "unknown", root = o.hurtBy.Count > 0 ? o.hurtBy.OrderByDescending(x => x.Value).First().Key : cause;
            // the end came from a condition that has nothing to do with wounds
            if (!d.HasValue && cond != "" && cond != "BloodLoss" && !(h is Hediff_Injury) && !(h is Hediff_MissingPart) && cond != "WoundInfection") root = cond; Add(causes, cause, 1); Add(roots, root, 1); var n = p.needs; Room r = p.Spawned ? p.GetRoom() : null;
            File.AppendAllText(F("deaths.tsv"), $"{f(Day)}\t{o.name}\t{p.ageTracker.AgeBiologicalYears}\t{cause}\t{(d.HasValue ? Who(d.Value.Instigator) : "")}\t{cond}\t{root}\t{f(n?.food?.CurLevelPercentage ?? -1)}\t{f(n?.rest?.CurLevelPercentage ?? -1)}\t{f(n?.mood?.CurLevelPercentage ?? -1)}\t{p.MentalStateDef?.defName}\t{(o.downedAt >= 0 ? f((now - o.downedAt) / 2500.0, "0.0") : "")}\t{(p.Spawned && p.InBed() ? 1 : 0)}\t{p.health.hediffSet.hediffs.Count(x => x.IsTended())} of {p.health.hediffSet.hediffs.Count(x => x is Hediff_Injury)}\t{f(p.health.hediffSet.BleedRateTotal)}\t{f(p.AmbientTemperature, "0")}\t{f((now - (p.mindState?.lastIngestTick ?? 0)) / 2500.0, "0.0")}\t{Conditions(p)}\t{string.Join(", ", o.hurtBy.OrderByDescending(x => x.Value).Take(6).Select(x => $"{x.Key} {f(x.Value, "0")}"))}\t{string.Join(" | ", o.story)}\n");
            Tell(p, "DIED: " + cause + "; first cause " + root);
        }
        static string Conditions(Pawn p) { var hs = p.health.hediffSet.hediffs; string s = string.Join(", ", hs.Where(x => !(x is Hediff_Injury) && !(x is Hediff_MissingPart)).Select(x => $"{x.def.defName} {f(x.Severity)}")); int inj = hs.Count(x => x is Hediff_Injury), gone = hs.Count(x => x is Hediff_MissingPart); return s + (inj > 0 ? $"{(s != "" ? ", " : "")}wounds {inj}" : "") + (gone > 0 ? $", parts gone {gone}" : ""); }
        static void Down(Pawn_HealthTracker __instance, DamageInfo? dinfo, Hediff hediff) { var p = sick(__instance); if (Now == null || !Ours(p) || !p.Downed) return; Try(() => { var o = Now.Of(p); if (o.downedAt < 0) o.downedAt = Find.TickManager.TicksGame; string why = dinfo.HasValue ? By(dinfo.Value) : hediff?.def.defName ?? "condition"; Now.Did("downed"); Now.Tell(p, $"goes down: {why}, food {f(p.needs?.food?.CurLevelPercentage ?? -1)}, pain {f(p.health.hediffSet.PainTotal)}, awareness {f(p.health.capacities.GetLevel(PawnCapacityDefOf.Consciousness))}"); }); }
        static void Hurt(Pawn_HealthTracker __instance, DamageInfo dinfo, float totalDamageDealt) { var p = sick(__instance); if (Now == null || !Ours(p) || totalDamageDealt <= 0) return; Try(() => { var o = Now.Of(p); string k = By(dinfo); o.hurtBy.TryGetValue(k, out float x); if (x == 0 || dinfo.Def != DamageDefOf.Flame) Now.Tell(p, $"hurt {f(totalDamageDealt, "0.0")}: {k}", x == 0); o.hurtBy[k] = x + totalDamageDealt; Add(Now.damage, k, totalDamageDealt); }); }
        static void Got(Pawn_HealthTracker __instance, Hediff hediff) { var p = sick(__instance); if (Now == null || hediff == null || hediff is Hediff_Injury || hediff is Hediff_MissingPart || !Ours(p) || !p.Spawned) return; Try(() => { Now.Did("got " + hediff.def.defName); Now.Tell(p, "gets " + hediff.def.defName); }); }
        static void Broke(MentalStateHandler __instance, MentalStateDef stateDef, string reason, bool __result, bool causedByMood, Pawn otherPawn, bool causedByDamage) { var p = mad(__instance); if (Now == null || !__result || !Ours(p)) return; Try(() => { Now.Of(p).breaks++; Now.Did("breaks"); Now.Did("break " + stateDef.defName); Now.Tell(p, $"mental state {stateDef.defName}{(causedByMood ? " from mood" : "")}{(causedByDamage ? " from damage" : "")}{(otherPawn != null ? " with " + otherPawn.LabelShort : "")}, mood {f(p.needs?.mood?.CurLevelPercentage ?? -1)}; {reason}".Replace('\n', ' ').Replace('\t', ' ')); }); }
        static void Brawl(Pawn_InteractionsTracker __instance, Pawn otherPawn) { if (Now == null || !Ours(talker(__instance))) return; Try(() => { Now.Did("social fights"); Now.Tell(talker(__instance), "starts a fight with " + otherPawn?.LabelShort); }); }
        static void Tended(Pawn doctor, Pawn patient, Medicine medicine) { if (Now == null || !Ours(patient)) return; Try(() => { Now.tends++; int age = 0; foreach (var h in patient.health.hediffSet.hediffs) if (h.TendableNow(false)) age = Math.Max(age, h.ageTicks); Now.tendWait += age / 100; Now.Tell(patient, $"tended by {doctor?.LabelShort ?? "nobody"} with {medicine?.def.defName ?? "nothing"}, oldest wound {f(age / 2500.0, "0.0")} h", false); }); }
        static void Lit(IntVec3 c, Map map, Thing instigator, bool __result) { if (Now == null || !__result || map != Now.map) return; Try(() => { Now.Did("fires begun"); Now.Did("fire by " + Who(instigator)); }); }
        static void OnFire(Thing t, Thing instigator) { if (Now == null || !(t is Pawn p) || !Ours(p) || p.HasAttachment(ThingDefOf.Fire)) return; Try(() => { Now.Did("caught fire"); Now.Tell(p, "catches fire from " + Who(instigator)); }); }
        static void BeforeMeal(Thing __instance, out string __state) => __state = Now == null ? null : __instance.def.defName;
        static void Ate(Pawn ingester, float __result, string __state) { if (Now == null || !Ours(ingester)) return; Try(() => { var o = Now.Of(ingester); o.ate += __result; Add(Now.eaten, __state ?? "?", __result); if (__result > 0) Now.Tell(ingester, $"eats {__state} {f(__result)}", false); }); }
        // hunger goes down by the game's own number each time, and every need has its turn once in 150 ticks
        static void FoodBefore(Need_Food __instance, out float __state) { __state = -1; if (Now == null || !Ours(owner(__instance))) return; __state = __instance.CurLevel; }
        static void FoodAfter(Need_Food __instance, float __state) { if (__state < 0 || Now == null) return; var o = Now.Of(owner(__instance)); o.food++; float d = __state - __instance.CurLevel; if (__instance.CurLevel > 0.001f && d > 0) { Now.foodDrop += d; Now.foodDue += __instance.FoodFallPerTick * 150.0; Now.foodN++; } }
        static void RestDone(Need_Rest __instance) { if (Now != null && Ours(owner(__instance))) Now.Of(owner(__instance)).rest++; }
        static void MoodDone(Need_Mood __instance) { if (Now != null && Ours(owner(__instance))) Now.Of(owner(__instance)).mood++; }
        static void JoyDone(Need_Joy __instance) { if (Now != null && Ours(owner(__instance))) Now.Of(owner(__instance)).joy++; }

        public void Frame() { int now = Find.TickManager.TicksGame; if (now < next) return; next = now + every; bool w = now >= nextWide; if (w) nextWide = now + wide; Try(() => Look(w)); }
        void Look(bool full)
        {
            int now = Find.TickManager.TicksGame; var men = map.mapPawns.AllPawnsSpawned.Where(Ours).ToList(); int n = Math.Max(1, men.Count), downed = 0, downBed = 0, hungry = 0, very = 0, starving = 0, tired = 0, b1 = 0, b2 = 0, b3 = 0, bleeding = 0, tend = 0, broken = 0, asleep = 0; double food = 0, rest = 0, mood = 0, goal = 0, joy = 0, pain = 0, temp = 0; float low = 9, tMin = 999, tMax = -999; var jobs = new Dictionary<string, int>(); var states = new Dictionary<string, int>(); var cond = new Dictionary<string, int>(); var rows = new StringBuilder(); void Inc(Dictionary<string, int> d, string k) { d.TryGetValue(k, out int x); d[k] = x + 1; }
            foreach (var p in men)
            {
                var o = Of(p); o.lastSeen = now; var nd = p.needs; var fd = nd?.food; float fl = fd?.CurLevelPercentage ?? 1; food += fl; low = Math.Min(low, fl); var cat = fd?.CurCategory ?? HungerCategory.Fed; if (cat == HungerCategory.Hungry) hungry++; else if (cat == HungerCategory.UrgentlyHungry) very++; else if (cat == HungerCategory.Starving) starving++;
                float rl = nd?.rest?.CurLevelPercentage ?? 1; rest += rl; if (rl < 0.14f) tired++; float ml = nd?.mood?.CurLevelPercentage ?? 1, mg = nd?.mood?.CurInstantLevel ?? 1; mood += ml; goal += mg; var br = p.mindState?.mentalBreaker; float x1 = br?.BreakThresholdMinor ?? 0, x2 = br?.BreakThresholdMajor ?? 0, x3 = br?.BreakThresholdExtreme ?? 0; if (ml < x3) b3++; else if (ml < x2) b2++; else if (ml < x1) b1++;
                joy += nd?.joy?.CurLevelPercentage ?? 1; float pa = p.health.hediffSet.PainTotal, bl = p.health.hediffSet.BleedRateTotal; pain += pa; if (bl > 0.01f) bleeding++; bool nt = p.health.HasHediffsNeedingTend(false); if (nt) tend++; bool bed = p.InBed(); if (p.Downed) { downed++; if (bed) downBed++; if (o.downedAt < 0) o.downedAt = now; } else o.downedAt = -1; if (p.InMentalState) { broken++; Inc(states, p.MentalStateDef.defName); } if (!p.Awake()) asleep++; float t = p.AmbientTemperature; temp += t; tMin = Math.Min(tMin, t); tMax = Math.Max(tMax, t);
                string job = p.CurJobDef?.defName ?? "-"; Inc(jobs, job); foreach (var h in p.health.hediffSet.hediffs) if (!(h is Hediff_Injury) && !(h is Hediff_MissingPart)) Inc(cond, h.def.defName);
                if (job != o.lastJob) { o.lastJob = job; Tell(p, "does " + job, false); }
                if (!full) continue; double hrs = (now - (p.mindState?.lastIngestTick ?? 0)) / 2500.0;
                rows.Append($"{now - t0}\t{p.ThingID}\t{o.name}\t{f(fl)}\t{cat}\t{f(hrs, "0.0")}\t{f(rl)}\t{f(ml)}\t{f(mg)}\t{f(x1)}\t{f(x2)}\t{f(x3)}\t{f(nd?.joy?.CurLevelPercentage ?? -1)}\t{f(pa)}\t{f(bl)}\t{f(p.health.capacities.GetLevel(PawnCapacityDefOf.Consciousness))}\t{f(p.health.capacities.GetLevel(PawnCapacityDefOf.Moving))}\t{(nt ? 1 : 0)}\t{(p.Downed ? 1 : 0)}\t{(bed ? 1 : 0)}\t{p.MentalStateDef?.defName}\t{job}\t{(p.Drafted ? 1 : 0)}\t{p.Position.x}\t{p.Position.z}\t{f(t, "0")}\t{Conditions(p)}\n");
            }
            int enemies = 0, awake = 0; foreach (var q in map.mapPawns.AllPawnsSpawned) if (q.HostileTo(Faction.OfPlayer) && !q.Downed) { enemies++; if (GenHostility.IsActiveThreatToPlayer(q)) awake++; }
            int meals = 0; foreach (var t in map.listerThings.ThingsInGroup(ThingRequestGroup.FoodSourceNotPlantOrTree)) if (t.def.IsNutritionGivingIngestible && t.def.ingestible.HumanEdible) meals += t.stackCount; int beds = 0; foreach (var b in map.listerBuildings.allBuildingsColonist) if (b is Building_Bed bd && bd.def.building.bed_humanlike) beds++;
            string L(Dictionary<string, int> d, int k) => string.Join(", ", d.OrderByDescending(x => x.Value).Take(k).Select(x => x.Key + " " + x.Value));
            File.AppendAllText(F("colony.tsv"), $"{f(Day, "0.000")}\t{men.Count}\t{downed}\t{downBed}\t{f(food / n)}\t{f(low)}\t{hungry}\t{very}\t{starving}\t{f(rest / n)}\t{tired}\t{f(mood / n)}\t{f(goal / n)}\t{b1}\t{b2}\t{b3}\t{f(joy / n)}\t{f(pain / n)}\t{bleeding}\t{tend}\t{broken}\t{asleep}\t{f(temp / n, "0")}\t{f(tMin, "0")}\t{f(tMax, "0")}\t{map.listerThings.ThingsOfDef(ThingDefOf.Fire).Count}\t{enemies}\t{awake}\t{f(map.resourceCounter.TotalHumanEdibleNutrition, "0")}\t{meals}\t{map.resourceCounter.GetCountIn(ThingRequestGroup.Medicine)}\t{beds}\t{deaths}\t{C("breaks")}\t{C("social fights")}\t{C("fires begun")}\t{tends}\t{men.Count(p => p.Drafted)}\t{men.Count(p => p.equipment?.Primary != null)}\t{L(jobs, 12)}\t{L(states, 8)}\t{L(cond, 14)}\n");
            if (full) { File.AppendAllText(F("people.tsv"), rows.ToString()); if ((now - t0) / wide % 4 == 0) { Thoughts(men); WhyHungry(men); } }
            if (events.Length > 0) { File.AppendAllText(F("events.tsv"), events.ToString()); events.Clear(); }
        }
        // what the mood is made of, over everybody
        void Thoughts(List<Pawn> men)
        {
            var sum = new Dictionary<string, (int n, float m)>(); foreach (var p in men) { var th = p.needs?.mood?.thoughts; if (th == null) continue; groups.Clear(); th.GetDistinctMoodThoughtGroups(groups); foreach (var g in groups) { float v = th.MoodOffsetOfGroup(g); string k = g.def.defName + (g.def.stages != null && g.def.stages.Count > 1 ? " " + g.CurStageIndex : ""); sum.TryGetValue(k, out var x); sum[k] = (x.n + 1, x.m + v); } }
            var sb = new StringBuilder(); foreach (var k in sum.OrderBy(x => x.Value.m).Take(22).Concat(sum.OrderByDescending(x => x.Value.m).Take(10))) sb.Append($"{f(Day)}\t{k.Key}\t{k.Value.n}\t{f(k.Value.m, "0")}\n"); File.AppendAllText(F("thoughts.tsv"), sb.ToString());
        }
        // somebody very hungry who isn't eating: is there food for him, and may he take it
        void WhyHungry(List<Pawn> men)
        {
            foreach (var p in men.Where(p => (p.needs?.food?.CurCategory ?? 0) >= HungerCategory.UrgentlyHungry && p.CurJobDef != JobDefOf.Ingest).Take(5))
            {
                bool found = FoodUtility.TryFindBestFoodSourceFor(p, p, true, out var src, out var def); var pol = p.foodRestriction?.CurrentFoodPolicy; int may = 0, there = 0; foreach (var t in map.listerThings.ThingsInGroup(ThingRequestGroup.FoodSourceNotPlantOrTree)) { if (!t.def.IsNutritionGivingIngestible || !t.def.ingestible.HumanEdible) continue; there++; if (!t.IsForbidden(p) && p.CanReach(t, PathEndMode.ClosestTouch, Danger.Deadly)) may++; }
                Tell(p, $"very hungry ({f(p.needs.food.CurLevelPercentage)}), does {p.CurJobDef?.defName}{(p.Downed ? ", down" : "")}{(p.InMentalState ? ", " + p.MentalStateDef.defName : "")}: food found {(found ? src?.def.defName : "NO")}, heaps on the map {there}, he may take and reach {may}, rules \"{pol?.label}\"");
            }
        }

        public string End()
        {
            harmony.UnpatchAll(harmony.Id); var w = Now; Now = null; var sb = new StringBuilder(); int now = Find.TickManager.TicksGame; if (events.Length > 0) { File.AppendAllText(F("events.tsv"), events.ToString()); events.Clear(); }
            string L(IEnumerable<KeyValuePair<string, double>> d, int k) => string.Join(", ", d.OrderByDescending(x => x.Value).Take(k).Select(x => $"{x.Key} {x.Value:N0}"));
            sb.AppendLine($"WHY PEOPLE DIED: {deaths} deaths in {f(Day, "0.0")} days, {all.Count} people seen. Last blow: {L(causes, 14)}"); sb.AppendLine($"  first cause (what hurt them most, or the illness): {L(roots, 16)}"); sb.AppendLine($"  wounds, all together: {L(damage, 20)}"); sb.AppendLine($"  eaten (nutrition): {L(eaten, 12)}"); sb.AppendLine($"  tended {tends:N0} times, the oldest wound {f(tends > 0 ? tendWait * 100.0 / tends / 2500 : 0, "0.0")} hours old on average"); sb.AppendLine("  counted: " + string.Join(", ", count.OrderByDescending(x => x.Value).Take(40).Select(x => $"{x.Key} {x.Value:N0}")));
            // every need of everybody who was there all the time has to have had its turn once in 150 ticks
            var full = all.Values.Where(o => o.firstSeen <= t0 + every && o.lastSeen >= now - every * 2).ToList(); double due = (now - t0) / 150.0; if (full.Count > 0) sb.AppendLine($"  turns of the needs against once in 150 ticks ({full.Count} people there from beginning to end): food {f(full.Average(o => o.food) / due, "0.000")} (lowest {f(full.Min(o => o.food) / due, "0.000")}), rest {f(full.Average(o => o.rest) / due, "0.000")} ({f(full.Min(o => o.rest) / due, "0.000")}), mood {f(full.Average(o => o.mood) / due, "0.000")} ({f(full.Min(o => o.mood) / due, "0.000")}), joy {f(full.Average(o => o.joy) / due, "0.000")} ({f(full.Min(o => o.joy) / due, "0.000")})");
            sb.AppendLine($"  hunger went down by {f(foodDrop / Math.Max(1e-9, foodDue), "0.0000")} of what the game's number says, in {foodN:N0} turns"); if (problems > 0) sb.AppendLine($"  problems while watching: {problems}: {problem}"); try { File.WriteAllText(F("why_people_died.txt"), sb.ToString()); } catch { } return sb.ToString();
        }
    }
}
