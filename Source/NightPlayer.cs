// A stand-in for the person at the screen, for the long unattended runs: builds room after room with blueprints the colonists carry out, sows, cuts, mines, hunts and tames, writes bills,
// picks research, gives single people a row of orders one after the other, drafts and sends them against raids, answers windows, clears letters, looks around and zooms, and buys what runs out.
// The storyteller, fires, breakdowns, fights and illnesses go on as in any game.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using GoneToPlaid.Benchmark;

namespace GoneToPlaid
{
    public sealed class NightPlayer
    {
        public int people = 60; public double perDay = 1; public bool build = true, orders = true, fight = true, look = true, care = true; bool ruled; public int raidEvery = 0;
        readonly System.Random dice; readonly Map map; int nextHour, nextDay, nextFight, draftedSince = -1, day; double due; bool war; readonly Dictionary<string, long> did = new Dictionary<string, long>(); public string View = ""; int view; public int raids, started;
        public NightPlayer(Map m, int seed) { map = m; dice = new System.Random(seed); nextHour = nextFight = Find.TickManager.TicksGame + 60; nextDay = Find.TickManager.TicksGame + 2500; started = Find.TickManager.TicksGame; }
        void Did(string what, long n = 1) { if (n == 0) return; did.TryGetValue(what, out long x); did[what] = x + n; }
        public string Report() => string.Join(", ", did.OrderByDescending(x => x.Value).Select(x => $"{x.Key} {x.Value:N0}"));
        void Try(string what, Action a) { try { a(); } catch (Exception e) { Did("problem with " + what); if (did["problem with " + what] <= 2) Night.Note($"player, {what}: {e.GetType().Name}: {e.Message} {e.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}"); } }
        static ThingDef D(string n) => DefDatabase<ThingDef>.GetNamedSilentFail(n);

        public void Begin(int first)
        {
            Try("names", () => { if (!Faction.OfPlayer.HasName) Faction.OfPlayer.Name = "Plaid"; foreach (var s in Find.WorldObjects.Settlements) if (s.Faction == Faction.OfPlayer) { s.Name = "Ludicrous"; s.namedByPlayer = true; } });
            ColonyBuilder.Lively = true; ColonyBuilder.Active = false; Try("first rooms", () => { ColonyBuilder.GrowTo(map, first, dice.Next()); Did("people who joined", first); }); foreach (var p in map.mapPawns.FreeColonistsSpawned) Arm(p); Try("work", () => Find.PlaySettings.useWorkPriorities = true);
        }

        public void Frame()
        {
            Bench.KeepRunning(); int now = Find.TickManager.TicksGame;
            if (!ruled) { ruled = true; if (care) Try("rules", Rules); } if (now >= nextFight) { nextFight = now + (war ? 120 : 300); if (fight) Try("fighting", Fight); } if (care && now >= nextLook) { nextLook = now + 625; Try("trouble", () => Trouble(now)); }
            if (now >= nextHour) { nextHour = now + 2500; Hour(now); }
            if (now >= nextDay) { nextDay = now + 60000; day++; Day(); }
        }

        void Hour(int now)
        {
            Try("letters", () => { var l = Find.LetterStack.LettersListForReading; int n = 0; while (l.Count > 6) { Find.LetterStack.RemoveLetter(l[0]); n++; } Did("letters read", n); });
            Try("colony gone", () => { if (map.mapPawns.FreeColonistsSpawnedCount == 0) { for (int i = 0; i < 5; i++) Join(); Did("new groups after everybody was gone"); Find.GameEnder.gameEnding = false; } });
            Try("supplies", Supplies); if (orders && !trouble) Try("orders", Orders); if (look) Try("looking", Look); if (Find.ResearchManager.GetProject() == null) Try("research", () => { ColonyBuilder.StartResearch(); if (Find.ResearchManager.GetProject() != null) Did("research chosen"); });
            if (build) { Try("mining and cutting", Designate); if (now / 2500 % 6 == 0) Try("bills", Bills); }
        }
        void Day()
        {
            due += perDay; while (due >= 1) { due--; if (map.mapPawns.FreeColonistsCount < people) { Try("joining", Join); } else { due = 0; break; } }
            if (build) { int beds = map.listerBuildings.allBuildingsColonist.Count(b => b is Building_Bed), open = map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint).Count + map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame).Count; if (open < 400) Try("a new room", () => { if (ColonyBuilder.PlanRoom(map)) Did("rooms planned"); if (perDay > 2 && ColonyBuilder.PlanRoom(map)) Did("rooms planned"); }); Try("walls and floors", Extra); }
            Try("hunting", Hunt); Try("corpses", Bury);
            if (raidEvery > 0 && day % raidEvery == 0) Try("a raid", () => { var p = StorytellerUtility.DefaultParmsNow(IncidentCategoryDefOf.ThreatBig, map); p.forced = true; if (IncidentDefOf.RaidEnemy.Worker.TryExecute(p)) { raids++; Did("raids called"); } });
        }
        void Join() { int had = map.mapPawns.AllPawnsSpawnedCount; ColonyBuilder.AddColonist(map); var p = map.mapPawns.FreeColonistsSpawned.LastOrDefault(); if (p != null) Arm(p); Did("people who joined", map.mapPawns.AllPawnsSpawnedCount - had); }
        void Arm(Pawn p) { if (p.equipment == null || p.equipment.Primary != null || p.WorkTagIsDisabled(WorkTags.Violent)) return; var d = D(dice.Next(3) == 0 ? "Gun_AssaultRifle" : dice.Next(2) == 0 ? "Gun_BoltActionRifle" : "Gun_Revolver"); if (d != null) { p.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(d)); Did("weapons handed out"); if (p.playerSettings != null) p.playerSettings.hostilityResponse = HostilityResponseMode.Attack; } }

        // what a colony would buy from traders: dropped from the sky near the middle when it runs low
        void Supplies()
        {
            int n = Math.Max(3, map.mapPawns.FreeColonistsCount); var l = new List<Thing>(); int Have(ThingDef d) => d == null ? int.MaxValue : map.resourceCounter.GetCount(d);
            void Buy(string what, int below, int amount) { var d = D(what); if (d == null || Have(d) >= below) return; Did("bought: " + what, amount); while (amount > 0) { var t = ThingMaker.MakeThing(d); t.stackCount = Math.Min(d.stackLimit, amount); amount -= t.stackCount; l.Add(t); } }
            if (map.resourceCounter.TotalHumanEdibleNutrition < n * 2f) Buy("MealSurvivalPack", int.MaxValue, n * 6); Buy("MedicineIndustrial", n / 2, n * 2); if (build) { Buy("Steel", 600, 1500); Buy("WoodLog", 600, 1500); Buy("ComponentIndustrial", 20, 50); Buy("Cloth", 200, 500); Buy("BlocksGranite", 300, 900); }
            if (l.Count > 0) DropPodUtility.DropThingsNear(ColonyBuilder.Center(map), map, l, 110, false, false, true, false);
        }
        void Designate() { int open = map.designationManager.AllDesignations.Count; if (open < 80) { int had = ColonyBuilder.designations; ColonyBuilder.Designate(map, 30, 20); Did("mining and cutting orders", ColonyBuilder.designations - had); } }
        void Bills() { foreach (var b in map.listerBuildings.allBuildingsColonist) if (b is Building_WorkTable t && t.BillStack.Count == 0) { int had = ColonyBuilder.bills; ColonyBuilder.AddBills(t); Did("bills written", ColonyBuilder.bills - had); } }
        void Extra()
        {
            var c0 = ColonyBuilder.Center(map); int r = 12 + (int)Math.Sqrt(ColonyBuilder.used.Count) * 12, n = 0; var wall = ThingDefOf.Wall; var floor = DefDatabase<TerrainDef>.GetNamedSilentFail("WoodPlankFloor");
            for (int i = 0; i < 200 && n < 12; i++) { var c = c0 + new IntVec3(dice.Next(-r, r + 1), 0, dice.Next(-r, r + 1)); if (!c.InBounds(map) || c.Fogged(map) || !c.Standable(map) || c.GetFirstBuilding(map) != null || floor == null || c.GetTerrain(map) == floor || !GenConstruct.CanPlaceBlueprintAt(floor, c, Rot4.North, map).Accepted) continue; GenConstruct.PlaceBlueprintForBuild(floor, c, map, Rot4.North, Faction.OfPlayer, null); n++; } Did("floors planned", n);
        }
        void Hunt()
        {
            var c = ColonyBuilder.Center(map); var dm = map.designationManager; int open = dm.SpawnedDesignationsOfDef(DesignationDefOf.Hunt).Count(), want = Math.Max(2, map.mapPawns.FreeColonistsCount / 6), n = 0, tame = 0;
            foreach (var p in map.mapPawns.AllPawnsSpawned.Where(p => p.RaceProps.Animal && p.Faction == null && !p.Dead && !p.Position.Fogged(map) && p.kindDef.combatPower < 100).OrderBy(p => (p.Position - c).LengthHorizontalSquared).Take(60).ToList())
            { if (dm.DesignationOn(p) != null) continue; if (open + n < want) { dm.AddDesignation(new Designation(p, DesignationDefOf.Hunt)); n++; } else if (tame < 1 && TameUtility.CanTame(p)) { dm.AddDesignation(new Designation(p, DesignationDefOf.Tame)); tame++; } }
            Did("animals to hunt", n); Did("animals to tame", tame);
        }
        void Bury() { var l = map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse); if (l.Count <= 150) return; int n = l.Count - 100; foreach (var t in l.OrderBy(t => t.thingIDNumber).Take(n).ToList()) t.Destroy(); Did("dead buried", n); }

        // a few people get a row of orders: carry this, cut that, go there, one after the other
        void Orders()
        {
            var free = map.mapPawns.FreeColonistsSpawned.Where(p => !p.Drafted && !p.Downed && !p.InMentalState && p.Awake() && p.jobs != null && p.health.capacities.CanBeAwake).ToList(); int n = Math.Min(12, 1 + free.Count / 12); var hauls = map.listerHaulables.ThingsPotentiallyNeedingHauling().Take(400).ToList(); var mid = ColonyBuilder.Center(map); int given = 0, queued = 0;
            for (int k = 0; k < n && free.Count > 0; k++)
            {
                var p = free[dice.Next(free.Count)]; free.Remove(p); bool first = true; int row = 3 + dice.Next(5);
                for (int j = 0; j < row; j++)
                {
                    Job job = null; int kind = dice.Next(10);
                    if (kind < 5 && hauls.Count > 0) { var t = hauls[dice.Next(hauls.Count)]; if (t.Spawned && !t.IsForbidden(p) && p.CanReserveAndReach(t, PathEndMode.ClosestTouch, Danger.Some)) job = HaulAIUtility.HaulToStorageJob(p, t, false); }
                    else if (kind < 8) { var c = mid + new IntVec3(dice.Next(-45, 46), 0, dice.Next(-45, 46)); if (c.InBounds(map)) { var pl = c.GetPlant(map); if (pl != null && !pl.IsForbidden(p) && p.CanReserveAndReach(pl, PathEndMode.Touch, Danger.Some)) job = JobMaker.MakeJob(JobDefOf.CutPlant, pl); } }
                    if (job == null) { var c = mid + new IntVec3(dice.Next(-60, 61), 0, dice.Next(-60, 61)); if (!c.InBounds(map) || !c.Standable(map) || !p.CanReach(c, PathEndMode.OnCell, Danger.Some)) continue; job = JobMaker.MakeJob(JobDefOf.Goto, c); }
                    job.playerForced = true; if (p.jobs.TryTakeOrderedJob(job, JobTag.Misc, !first)) { given++; if (!first) queued++; first = false; }
                }
            }
            Did("orders given", given); Did("of them waiting in a row", queued);
        }

        // ---------------- fighting, the way a person at the screen does it ----------------
        // Everybody who can fight gets a weapon once. Enemies near the colony are put into groups; to each group go the nearest fighters who are fit, about two for one and more for strong ones.
        // Shooters take a place with cover from which they can hit, as the game's own soldiers do, and shoot; the others hit what comes close. The wounded, the exhausted and the starving are sent back.
        // When it is over everybody goes back to work. Enemies far away who come no nearer are left alone.
        readonly HashSet<Pawn> calledUp = new HashSet<Pawn>(); readonly Dictionary<Pawn, int> spared = new Dictionary<Pawn, int>(); readonly List<Thing> foes = new List<Thing>(); bool armed; int nextTell; public int fightsFought, foesNow, menNow;
        static bool Able(Pawn p) => p.Spawned && !p.Dead && !p.Downed && !p.InMentalState && p.drafter != null && p.ageTracker.AgeBiologicalYears >= 13 && !p.WorkTagIsDisabled(WorkTags.Violent) && p.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation) && p.health.capacities.CapableOf(PawnCapacityDefOf.Moving);
        bool Fit(Pawn p, int now) { if (!Able(p) || p.equipment?.Primary == null) return false; if (spared.TryGetValue(p, out int until) && now < until) return false; var h = p.health; bool hurt = h.hediffSet.PainTotal > 0.45f || h.hediffSet.BleedRateTotal > 0.6f || h.summaryHealth.SummaryHealthPercent < 0.55f, spent = (p.needs?.food?.CurLevelPercentage ?? 1f) < 0.08f || (p.needs?.rest?.CurLevelPercentage ?? 1f) < 0.06f; if (!hurt && !spent) return true; spared[p] = now + (hurt ? 15000 : 7500); Did(hurt ? "wounded sent back" : "tired or hungry sent back"); return false; }
        public void ArmAll() { if (armed) return; armed = true; int n = 0; foreach (var p in map.mapPawns.FreeColonistsSpawned.ToList()) { if (Able(p) && p.equipment != null && p.equipment.Primary == null) { Arm(p); n++; } if (p.equipment?.Primary != null && p.playerSettings != null) p.playerSettings.hostilityResponse = HostilityResponseMode.Attack; } }
        void Fight()
        {
            int now = Find.TickManager.TicksGame; ArmAll(); var men = map.mapPawns.FreeColonistsSpawned.ToList(); foes.Clear(); foreach (var t in map.attackTargetsCache.TargetsHostileToColony.ToList()) if (t is Thing q && q.Spawned && !q.Position.Fogged(map) && !(q is Pawn own && own.Faction == Faction.OfPlayer) && GenHostility.IsActiveThreatToPlayer(t)) foes.Add(q);      // (somebody of the colony who has lost his mind isn't shot at)
            // only those near somebody of the colony or near its middle
            var mid = ColonyBuilder.Center(map); float home = 45f + (float)Math.Sqrt(Math.Max(1, ColonyBuilder.used.Count)) * 14f; if (foes.Count > 0) foes.RemoveAll(q => (q.Position - mid).LengthHorizontal > home && !men.Any(p => (p.Position - q.Position).LengthHorizontalSquared < 40 * 40)); foesNow = foes.Count;
            if (foes.Count == 0) { if (calledUp.Count > 0) { int n = 0; foreach (var p in calledUp) if (p.Spawned && p.Drafted) { p.drafter.Drafted = false; n++; } calledUp.Clear(); Did("sent back to work", n); } war = false; menNow = 0; return; }
            if (!war) { war = true; draftedSince = now; fightsFought++; Did("times called to arms"); }
            var free = men.Where(p => Fit(p, now)).ToList(); var stays = new HashSet<Pawn>(); int called = 0, sent = 0; var left = foes.OrderBy(q => (q.Position - mid).LengthHorizontalSquared).ToList();
            for (int g = 0; g < 6 && left.Count > 0 && free.Count > 0; g++)
            {
                var first = left[0]; var group = left.Where(q => (q.Position - first.Position).LengthHorizontalSquared < 25 * 25).ToList(); left.RemoveAll(q => group.Contains(q)); double power = group.Sum(q => q is Pawn a ? (double)a.kindDef.combatPower : 80); int want = Math.Clamp((int)Math.Ceiling(Math.Max(group.Count * 4.0, power / 15.0)), 6, 120);
                // who is there already stays; then the nearest, those with other work to do first left alone if they sleep
                var team = free.OrderBy(p => (p.Position - first.Position).LengthHorizontal + (calledUp.Contains(p) ? -30 : 0) + (p.Awake() ? 0 : 40)).Take(want).ToList(); foreach (var p in free) if (!team.Contains(p) && group.Any(q => (q.Position - p.Position).LengthHorizontalSquared < 28 * 28)) team.Add(p); foreach (var p in team) free.Remove(p);      // nobody with a weapon walks past an enemy to put out a fire
                foreach (var p in team)
                {
                    stays.Add(p); if (!p.Drafted) { p.drafter.Drafted = true; p.drafter.FireAtWill = true; called++; } calledUp.Add(p); if (p.stances?.FullBodyBusy == true) continue; var foe = group.OrderBy(q => (q.Position - p.Position).LengthHorizontalSquared).First(); var verb = p.CurrentEffectiveVerb; if (verb == null) continue; float far = (foe.Position - p.Position).LengthHorizontal; Job job = null;
                    if (verb.verbProps.IsMeleeAttack) { if (p.CurJobDef == JobDefOf.AttackMelee) continue; if (far < 45 && p.CanReach(foe, PathEndMode.Touch, Danger.Deadly)) job = JobMaker.MakeJob(JobDefOf.AttackMelee, foe); }
                    else
                    {
                        if (verb.CanHitTarget(foe)) { if (p.CurJobDef == JobDefOf.AttackStatic && p.CurJob.targetA.Thing == foe) continue; job = JobMaker.MakeJob(JobDefOf.AttackStatic, foe); job.expiryInterval = 1200; job.endIfCantShootTargetFromCurPos = true; }
                        else if (p.CurJobDef == JobDefOf.Goto && dice.Next(3) != 0) continue;
                        else if (CastPositionFinder.TryFindCastPosition(new CastPositionRequest { caster = p, target = foe, verb = verb, maxRangeFromTarget = Math.Max(6f, verb.EffectiveRange * 0.9f), wantCoverFromTarget = verb.EffectiveRange > 7f }, out var spot) && spot != p.Position) job = JobMaker.MakeJob(JobDefOf.Goto, spot);
                        else if (far > 20 && p.CanReach(foe, PathEndMode.Touch, Danger.Deadly)) job = JobMaker.MakeJob(JobDefOf.Goto, CellFinder.RandomClosewalkCellNear(foe.Position + ((p.Position - foe.Position).ToVector3().normalized * 18f).ToIntVec3().ClampInsideMap(map) - IntVec3.Zero, map, 6));
                    }
                    if (job == null) continue; job.playerForced = true; if (p.jobs.TryTakeOrderedJob(job, JobTag.DraftedOrder, false)) sent++;
                }
            }
            int back = 0; foreach (var p in calledUp.ToList()) if (!stays.Contains(p)) { if (p.Spawned && p.Drafted) { p.drafter.Drafted = false; back++; } calledUp.Remove(p); }
            menNow = stays.Count; if (now >= nextTell) { nextTell = now + 2500; Night.Note($"fight: {foes.Count} enemies near ({string.Join(", ", foes.GroupBy(q => q is Pawn a ? a.kindDef.defName : q.def.defName).Select(x => x.Key + " " + x.Count()))}), {stays.Count} drafted, {men.Count(p => p.Drafted && p.stances?.curStance is Stance_Busy)} of them shooting or striking, {men.Count(p => p.equipment?.Primary != null)} of {men.Count} with a weapon"); } Did("called to arms", called); Did("orders in a fight", sent); Did("sent back to work", back);
        }

        // ---------------- a colony that looks after itself ----------------
        // Once: what a player sets before anything else. Fires, the wounded and rest come first, the better doctors before the others, every eighth bed for the sick.
        void Rules()
        {
            Find.PlaySettings.useWorkPriorities = true; var doctors = map.mapPawns.FreeColonistsSpawned.Where(p => !p.WorkTypeIsDisabled(WorkTypeDefOf.Doctor)).OrderByDescending(p => p.skills?.GetSkill(SkillDefOf.Medicine)?.Level ?? 0).ToList(); int first = Math.Max(2, doctors.Count / 4), n = 0; var firemen = DefDatabase<WorkTypeDef>.GetNamedSilentFail("Firefighter"); var patient = DefDatabase<WorkTypeDef>.GetNamedSilentFail("Patient"); var rest = DefDatabase<WorkTypeDef>.GetNamedSilentFail("PatientBedRest");
            foreach (var p in map.mapPawns.FreeColonistsSpawned) { var w = p.workSettings; if (w == null) continue; w.EnableAndInitializeIfNotAlreadyInitialized(); void Set(WorkTypeDef d, int to) { if (d != null && !p.WorkTypeIsDisabled(d)) w.SetPriority(d, to); } Set(firemen, 1); Set(patient, 1); Set(rest, 1); }
            foreach (var p in doctors) p.workSettings.SetPriority(WorkTypeDefOf.Doctor, n++ < first ? 1 : 2); int beds = 0, sick = 0; foreach (var b in map.listerBuildings.allBuildingsColonist.OfType<Building_Bed>().ToList()) if (b.def.building.bed_humanlike && !b.ForPrisoners && !b.Medical && beds++ % 8 == 7) { b.Medical = true; sick++; } Did("doctors first of all", first); Did("beds for the sick", sick);
        }
        // Every quarter of an hour in the game: is something wrong that can't wait? Then nobody gets orders just for the sake of orders.
        bool trouble; int nextLook;
        void Trouble(int now)
        {
            int fires = 0, lying = 0, bleeding = 0; foreach (var f in map.listerThings.ThingsOfDef(ThingDefOf.Fire)) if (map.areaManager.Home[f.Position]) fires++; foreach (var p in map.mapPawns.FreeColonistsSpawned) { if (p.Downed && !p.InBed()) lying++; if (p.health.hediffSet.BleedRateTotal > 0.1f && p.health.HasHediffsNeedingTend(false)) bleeding++; } bool was = trouble; trouble = war || fires > 3 || lying > 0 || bleeding > 0; if (!trouble) return; if (!was) Did("times of trouble");
            // whoever is healthy and only walking about on an old order gets back to work; the fallen are carried to a bed at once
            foreach (var p in map.mapPawns.FreeColonistsSpawned.ToList()) if (!p.Drafted && !p.Downed && !p.InMentalState && p.CurJob != null && p.CurJob.playerForced && (p.CurJobDef == JobDefOf.Goto || p.CurJobDef == JobDefOf.CutPlant)) { p.jobs.ClearQueuedJobs(); p.jobs.EndCurrentJob(JobCondition.InterruptForced); Did("idle orders taken back"); }
            int carried = 0; if (lying > 0) { var helpers = map.mapPawns.FreeColonistsSpawned.Where(p => !p.Drafted && !p.Downed && !p.InMentalState && p.Awake() && p.CurJobDef != JobDefOf.Rescue && p.CurJobDef != JobDefOf.TendPatient && p.CurJobDef != JobDefOf.BeatFire && p.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation) && p.health.capacities.GetLevel(PawnCapacityDefOf.Moving) > 0.5f && !p.health.HasHediffsNeedingTend(false)).ToList(); foreach (var q in map.mapPawns.FreeColonistsSpawned.Where(q => q.Downed && !q.InBed()).OrderByDescending(q => q.health.hediffSet.BleedRateTotal).ToList()) { if (helpers.Count == 0 || carried >= 25) break; if (foes.Any(f => f.Spawned && (f.Position - q.Position).LengthHorizontalSquared < 18 * 18)) continue; var p = helpers.OrderBy(x => (x.Position - q.Position).LengthHorizontalSquared).First(); if (!p.CanReserveAndReach(q, PathEndMode.ClosestTouch, Danger.Deadly)) continue; var bed = RestUtility.FindBedFor(q, p, false, false, null); if (bed == null) { Did("no bed found for somebody down"); continue; } var job = JobMaker.MakeJob(JobDefOf.Rescue, q, bed); job.count = 1; job.playerForced = true; if (p.jobs.TryTakeOrderedJob(job, JobTag.Misc, false)) { carried++; helpers.Remove(p); } } }
            Did("carried to a bed", carried);
        }

        // near, middle, far, in turn: a colonist, the middle of the colony, somewhere else on the map
        void Look()
        {
            view = (view + 1) % 6; var c = ColonyBuilder.Center(map); var men = map.mapPawns.FreeColonistsSpawned; if (view == 1 && men.Count > 0) c = men[dice.Next(men.Count)].Position; else if (view == 4) c = new IntVec3(dice.Next(map.Size.x), 0, dice.Next(map.Size.z)); else if (view == 5 && war) { var foe = foes.FirstOrDefault(q => q.Spawned); if (foe != null) c = foe.Position; }
            float size = view == 1 ? 14 : view == 0 || view == 5 ? 26 : view == 3 ? 60 : 40; View = view == 1 ? "a person, near" : view == 4 ? "elsewhere" : view == 3 ? "far out" : view == 2 ? "middle" : "the colony"; Find.CameraDriver.SetRootPosAndSize(c.ToVector3Shifted(), size); Did("looks around");
        }
    }
}
