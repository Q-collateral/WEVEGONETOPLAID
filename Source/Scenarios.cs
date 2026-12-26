using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace GoneToPlaid.Benchmark
{
    public enum BenchScenario { Colony, Fire, Combat }

    // ================================================================================================================
    // Fire test: a working colony (the colony builder's buildings and colonists), then at each step a square plot of
    // forest of the given size, ringed by a 4-cell firebreak (fire can jump about 2.3 cells), added to the home area so
    // the colonists come to fight it, and set alight in a quarter of its cells. All fires from the step before are put
    // out first. Everything is placed from one fixed random sequence.
    public static class FireTest
    {
        public static bool AllowFire;   // the calm patches let fires through while this is set
        static readonly List<CellRect> plots = new List<CellRect>();
        public static int ignited, fuelCells, cleared, putOut; public static string lastProblem = "", lastPlot = "";

        public static void Reset() { plots.Clear(); AllowFire = false; ignited = fuelCells = cleared = putOut = 0; lastProblem = lastPlot = ""; }

        public static void PutOutAll(Map map)
        {
            var fires = map.listerThings.ThingsOfDef(ThingDefOf.Fire).ToList();
            foreach (var f in fires) { try { if (!f.Destroyed) { f.Destroy(DestroyMode.Vanish); putOut++; } } catch { } }
        }

        public static void Setup(Map map, int size, int seed)
        {
            AllowFire = true;
            ignited = fuelCells = cleared = 0; lastProblem = "";
            Rand.PushState(seed);
            try
            {
                PutOutAll(map);
                var plot = PickPlot(map, size);
                if (plot == null) { lastProblem = "no room for a " + size + "x" + size + " plot"; return; }
                var p = plot.Value; plots.Add(p);
                lastPlot = $"{size}x{size} at {p.minX},{p.minZ}";
                var outer = p.ExpandedBy(4).ClipInsideMap(map);
                // the firebreak: nothing that burns, apart from pawns
                foreach (var c in outer)
                {
                    if (p.Contains(c)) continue;
                    var list = map.thingGrid.ThingsListAt(c);
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        var t = list[i];
                        if (t is Pawn || t.Destroyed) continue;
                        if (t.def.category == ThingCategory.Plant || t.def.category == ThingCategory.Item || t.def.category == ThingCategory.Filth
                            || (t.def.category == ThingCategory.Building && t.GetStatValue(StatDefOf.Flammability) > 0f))
                        { try { t.Destroy(DestroyMode.Vanish); cleared++; } catch { } }
                    }
                }
                var home = map.areaManager.Home;
                foreach (var c in outer) home[c] = true;
                foreach (var c in p)
                {
                    var list = map.thingGrid.ThingsListAt(c);
                    bool fuel = false;
                    for (int i = 0; i < list.Count && !fuel; i++) fuel = list[i].FlammableNow;
                    if (fuel) fuelCells++;
                    if (fuel && Rand.Chance(0.25f) && FireUtility.TryStartFireIn(c, map, Rand.Range(0.4f, 1f), null, null)) ignited++;
                }
            }
            finally { Rand.PopState(); }
        }

        static readonly IntVec3[] Dirs = { new IntVec3(1, 0, 0), new IntVec3(0, 0, 1), new IntVec3(-1, 0, 0), new IntVec3(0, 0, -1), new IntVec3(1, 0, 1), new IntVec3(-1, 0, 1), new IntVec3(1, 0, -1), new IntVec3(-1, 0, -1) };
        static CellRect? PickPlot(Map map, int size)
        {
            var center = ColonyBuilder.Center(map);
            var inner = CellRect.WholeMap(map).ContractedBy(8);
            var colony = ColonyBuilder.Occupied();
            for (int dist = 110 + size / 2; dist < 600; dist += 20)
                foreach (var d in Dirs)
                {
                    var c = center + new IntVec3(d.x * dist, 0, d.z * dist);
                    var r = new CellRect(c.x - size / 2, c.z - size / 2, size, size);
                    var withBreak = r.ExpandedBy(4);
                    if (!inner.Contains(withBreak.Min) || !inner.Contains(withBreak.Max)) continue;
                    if (plots.Any(o => o.ExpandedBy(12).Overlaps(withBreak))) continue;
                    if (colony.Any(o => o.ExpandedBy(20).Overlaps(withBreak))) continue;
                    return r;
                }
            return null;
        }

        public static string Describe(Map map) =>
            $"plot {lastPlot}: {fuelCells:N0} cells with fuel, {ignited:N0} set alight, {cleared:N0} things cleared for the firebreak, {putOut:N0} fires put out between steps so far"
            + (lastProblem.Length > 0 ? " (problem: " + lastProblem + ")" : "");
    }

    // ================================================================================================================
    // Combat test: at each step N colonists with assault rifles, drafted, in a block, and N pirates (gunners,
    // slashers, snipers, grenadiers, heavies) 60 cells away with an assault lord. Everything from the step before
    // (both sides, corpses, dropped gear, blood) is cleared first. Fires stay off (the calm patches), so incendiary
    // and fire effects don't spread between steps.
    public static class CombatTest
    {
        static readonly List<Pawn> colonists = new List<Pawn>(), raiders = new List<Pawn>();
        static Faction enemy; static CellRect field;
        // 2: the colonists against one group of raiders. 4: the colonists and three groups, everybody against everybody
        public static int Groups = 2; static readonly List<(Faction f, List<Pawn> l)> sides = new List<(Faction, List<Pawn>)>();
        public static string lastProblem = "", Crowd = "";
        public static void Reset() { Crowd = ""; colonists.Clear(); raiders.Clear(); sides.Clear(); enemy = null; lastProblem = ""; field = default; }

        static ThingDef D(string n) => DefDatabase<ThingDef>.GetNamedSilentFail(n);
        static PawnKindDef K(string n) => DefDatabase<PawnKindDef>.GetNamedSilentFail(n);

        public static void Setup(Map map, int perSide, int seed)
        {
            lastProblem = "";
            Rand.PushState(seed);
            try
            {
                ClearField(map);
                enemy ??= Find.FactionManager.FirstFactionOfDef(FactionDefOf.Pirate) ?? Find.FactionManager.RandomEnemyFaction(false, false, false, TechLevel.Industrial);
                if (enemy == null) { lastProblem = "no enemy faction"; return; }
                var enemies = new List<Faction> { enemy }; if (Groups > 2) Enemies(enemies, Groups - 1);
                var center = ColonyBuilder.Center(map);
                // the two blocks: 25 rows, columns 2 cells apart, front lines 60 cells apart
                int cols = (perSide + 24) / 25;
                var cx = center.x; var cz = center.z;
                int up = Groups > 2 ? 32 + cols * 2 + 10 : 40; field = CellRect.FromLimits(cx - 32 - cols * 2 - 10, cz - up, cx + 32 + cols * 2 + 10, cz + up).ClipInsideMap(map);
                var rifle = D("Gun_AssaultRifle") ?? D("Gun_BoltActionRifle");
                for (int i = 0; i < perSide; i++)
                {
                    var at = new IntVec3(cx - 30 - (i / 25) * 2, 0, cz - 24 + (i % 25) * 2);
                    var p = MakeColonist(map, rifle);
                    if (p == null) continue;
                    if (!Spawn(map, p, at)) continue;
                    colonists.Add(p);
                    try { p.drafter.Drafted = true; } catch { }
                }
                var kinds = new List<(PawnKindDef k, float w)> { (K("Mercenary_Gunner"), 55), (K("Mercenary_Slasher"), 15), (K("Mercenary_Sniper"), 10), (K("Grenadier_Destructive"), 10), (K("Mercenary_Heavy"), 5), (K("Mercenary_Elite"), 5) }
                    .Where(x => x.k != null).ToList();
                for (int g = 0; g < enemies.Count; g++)
                {
                enemy = enemies[g]; var fresh = new List<Pawn>(); sides.Add((enemy, fresh));
                for (int i = 0; i < perSide; i++)
                {
                    var kind = kinds.Count > 0 ? kinds.RandomElementByWeight(x => x.w).k : PawnKindDefOf.Villager;
                    Pawn p = null;
                    try { p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, enemy, PawnGenerationContext.NonPlayer, null, forceGenerateNewPawn: true, mustBeCapableOfViolence: true)); }
                    catch (Exception e) { lastProblem = "raider: " + e.Message; }
                    if (p == null) continue;
                    int back = 30 + (i / 25) * 2, side = -24 + (i % 25) * 2; var at = g == 0 ? new IntVec3(cx + back, 0, cz + side) : g == 1 ? new IntVec3(cx + side, 0, cz + back) : new IntVec3(cx + side, 0, cz - back);       // east, north, south (the colonists stand in the west)
                    if (!Spawn(map, p, at)) continue;
                    raiders.Add(p); fresh.Add(p);
                }
                if (fresh.Count > 0) LordMaker.MakeNewLord(enemy, new LordJob_AssaultColony(enemy, false, false, false, false, false, false, false), map, fresh);
                }
                enemy = enemies[0]; Crowd = Count(map);
            }
            finally { Rand.PopState(); }
        }
        // everybody who is really there, counted on the map itself
        static string Count(Map map)
        {
            int armed = 0, own = 0, ownDown = 0, others = 0, all = 0; var bySide = new int[sides.Count]; var mine = new HashSet<Pawn>(colonists);
            foreach (var t in map.listerThings.ThingsInGroup(ThingRequestGroup.Pawn)) { var p = (Pawn)t; all++; int k = sides.FindIndex(s => s.f == p.Faction); if (mine.Contains(p)) armed++; else if (p.Faction == Faction.OfPlayer && p.RaceProps.Humanlike) { own++; if (p.Downed) ownDown++; } else if (k >= 0 && p.RaceProps.Humanlike) bySide[k]++; else others++; }
            int people = armed + own + bySide.Sum(); return $"{people:N0} people ({armed + own:N0} colonists: {armed:N0} armed and drafted and the colony's own {own:N0}{(ownDown > 0 ? ", " + ownDown + " of them down" : "")}; raiders {string.Join(" + ", bySide.Select(x => x.ToString("N0")))}) and {others:N0} animals, insects, machines and so on; {all:N0} in all";
        }

        // more factions of people that are the player's enemies, and all of them each other's
        static void Enemies(List<Faction> l, int want)
        {
            foreach (var f in Find.FactionManager.AllFactionsListForReading) if (l.Count < want && !l.Contains(f) && f != Faction.OfPlayer && f.def.humanlikeFaction && !f.Hidden && !f.temporary && !f.defeated && f.HostileTo(Faction.OfPlayer)) l.Add(f);
            if (l.Count < want) lastProblem = "only " + l.Count + " enemy factions";
            for (int i = 0; i < l.Count; i++) for (int k = 0; k < l.Count; k++)
            {
                if (i == k) continue; var r = l[i].RelationWith(l[k], true); if (r == null) { l[i].TryMakeInitialRelationsWith(l[k]); r = l[i].RelationWith(l[k], true); } if (r == null || r.kind == FactionRelationKind.Hostile) continue;
                var was = r.kind; r.kind = FactionRelationKind.Hostile; l[i].Notify_RelationKindChanged(l[k], was, false, null, RimWorld.Planet.GlobalTargetInfo.Invalid, out _);
            }
            PawnStates.RelationsChanged();
        }

        static Pawn MakeColonist(Map map, ThingDef weapon)
        {
            try
            {
                var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer, PawnGenerationContext.NonPlayer, null, forceGenerateNewPawn: true, mustBeCapableOfViolence: true, developmentalStages: DevelopmentalStage.Adult));
                if (weapon != null && p.equipment != null)
                {
                    p.equipment.DestroyAllEquipment(DestroyMode.Vanish);
                    var gun = ThingMaker.MakeThing(weapon) as ThingWithComps;
                    if (gun != null) p.equipment.AddEquipment(gun);
                }
                return p;
            }
            catch (Exception e) { lastProblem = "colonist: " + e.Message; return null; }
        }

        static bool Spawn(Map map, Pawn p, IntVec3 want)
        {
            IntVec3 c = want;
            if (!c.InBounds(map) || !c.Standable(map) || c.Fogged(map))
                if (!CellFinder.TryFindRandomCellNear(want, map, 8, x => x.Standable(map) && !x.Fogged(map), out c)) { lastProblem = "no room to stand near " + want; return false; }
            try { GenSpawn.Spawn(p, c, map); return true; }
            catch (Exception e) { lastProblem = "spawn: " + e.Message; return false; }
        }

        static void ClearField(Map map)   // (not "Cleanup": Harmony would take that for a patch callback)
        {
            foreach (var l in map.lordManager.lords.ToList()) if (l.faction == enemy || sides.Any(s => s.f == l.faction)) { try { map.lordManager.RemoveLord(l); } catch { } }
            foreach (var p in colonists.Concat(raiders))
            {
                try
                {
                    var corpse = p.Corpse;
                    if (corpse != null && !corpse.Destroyed) corpse.Destroy(DestroyMode.Vanish);
                    if (p.Spawned) p.Destroy(DestroyMode.Vanish);
                    if (Find.WorldPawns.Contains(p)) Find.WorldPawns.RemoveAndDiscardPawnViaGC(p);
                }
                catch { }
            }
            colonists.Clear(); raiders.Clear(); sides.Clear();
            foreach (var t in map.listerThings.ThingsInGroup(ThingRequestGroup.Projectile).ToList()) { try { t.Destroy(DestroyMode.Vanish); } catch { } }
            if (field.Area > 0)
                foreach (var c in field)
                {
                    var list = map.thingGrid.ThingsListAt(c);
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        var t = list[i];
                        if (t.def.category == ThingCategory.Item || t.def.category == ThingCategory.Filth || t is Corpse) { try { t.Destroy(DestroyMode.Vanish); } catch { } }
                    }
                }
        }

        static string Side(List<Pawn> l)
        {
            int up = 0, down = 0, dead = 0;
            foreach (var p in l) { if (p.Dead) dead++; else if (p.Downed) down++; else up++; }
            return $"{up} standing, {down} down, {dead} dead";
        }
        public static string Describe(Map map) => $"colonists {colonists.Count} ({Side(colonists)}), " + (sides.Count < 2 ? $"raiders {raiders.Count} ({Side(raiders)})" : string.Join(", ", sides.Select(s => $"{s.f.Name} ({s.f.def.defName}) {s.l.Count} ({Side(s.l)})")) + $"; enemies of each other: {(sides.All(a => sides.All(b => a.f == b.f || a.f.HostileTo(b.f))) ? "all" : "NOT ALL")}") + (lastProblem.Length > 0 ? " (problem: " + lastProblem + ")" : "");
    }

    // ================================================================================================================
    // What a measured window was like, besides its speed: how long single ticks and frames took (the spread, not just
    // the average), how much was allocated, how many fires, projectiles and pawns there were (sampled every 60 ticks),
    // and how often things happened (shots, impacts, damage, downs, kills, fires started and gone, jobs and paths
    // started, explosions). Cheap enough to be on in every measured window, with the optimizations on or off.
    public static class Metrics
    {
        public static volatile bool On;
        static readonly List<float> tickMs = new List<float>(1 << 14), frameMs = new List<float>(1 << 14);
        static long alloc0; static int lastSample, samples;
        static double sFires, sPawns, sProj, sDowned, sFilth, sThings, sBurning; static int mFires, mProj, mPawns, mBurning;
        public static long shots, impacts, damages, killsPlayer, killsOther, downs, firesStarted, firesGone, jobsStarted, pathsStarted, explosions;

        public static void Begin()
        {
            tickMs.Clear(); frameMs.Clear(); alloc0 = GC.GetTotalAllocatedBytes(false); lastSample = -1000; samples = 0;
            sFires = sPawns = sProj = sDowned = sFilth = sThings = sBurning = 0; mFires = mProj = mPawns = mBurning = 0;
            shots = impacts = damages = killsPlayer = killsOther = downs = firesStarted = firesGone = jobsStarted = pathsStarted = explosions = 0;
            On = true;
        }
        internal static void Tick(double ms) { if (On) { tickMs.Add((float)ms); PauseWatch.Look(); } }
        internal static (int, int) Over() => (tickMs.Count(x => x > 16.7f), tickMs.Count(x => x > 33.3f));

        public static void Frame(Map map)
        {
            if (!On) return;
            frameMs.Add(Time.unscaledDeltaTime * 1000f); PauseWatch.Look();
            int t = Find.TickManager?.TicksGame ?? 0;
            if (map == null || t - lastSample < 60) return;
            lastSample = t; samples++;
            try
            {
                int fires = map.listerThings.ThingsOfDef(ThingDefOf.Fire).Count;
                int proj = map.listerThings.ThingsInGroup(ThingRequestGroup.Projectile).Count;
                var pawns = map.mapPawns.AllPawnsSpawned;
                int downed = 0, burning = 0;
                for (int i = 0; i < pawns.Count; i++) { var p = pawns[i]; if (p.Downed) downed++; if (p.HasAttachment(ThingDefOf.Fire)) burning++; }
                sFires += fires; sProj += proj; sPawns += pawns.Count; sDowned += downed; sBurning += burning;
                sFilth += map.listerThings.ThingsInGroup(ThingRequestGroup.Filth).Count; sThings += map.listerThings.AllThings.Count;
                mFires = Math.Max(mFires, fires); mProj = Math.Max(mProj, proj); mPawns = Math.Max(mPawns, pawns.Count); mBurning = Math.Max(mBurning, burning);
            }
            catch { }
        }

        static string Spread(List<float> xs)
        {
            if (xs.Count == 0) return "-";
            var a = xs.ToArray(); Array.Sort(a);
            float P(double q) => a[Math.Min(a.Length - 1, (int)(q * a.Length))];
            return $"middle {P(0.5):0.00}, 90% {P(0.9):0.00}, 99% {P(0.99):0.00}, slowest {a[a.Length - 1]:0.0} ms";
        }

        internal static (double middle, double p99, double slowest) Ticks() { if (tickMs.Count == 0) return default; var a = tickMs.ToArray(); Array.Sort(a); return (a[a.Length / 2], a[Math.Min(a.Length - 1, (int)(0.99 * a.Length))], a[a.Length - 1]); }
        public static string End(long ticks)
        {
            On = false;
            double k = Math.Max(1, ticks) / 1000.0, n = Math.Max(1, samples);
            long alloc = GC.GetTotalAllocatedBytes(false) - alloc0;
            var sb = new StringBuilder();
            sb.Append($"single ticks: {Spread(tickMs)}; frames: {frameMs.Count:N0} ({Spread(frameMs)}); allocated {alloc / k / 1048576.0:0.0} MB per 1000 ticks");
            sb.Append($"; on average (max): {sPawns / n:0} pawns ({mPawns}), {sDowned / n:0} down, {sFires / n:0} fires ({mFires}), {sBurning / n:0.0} pawns burning ({mBurning}), {sProj / n:0.0} projectiles in flight ({mProj}), {sFilth / n:N0} filth, {sThings / n:N0} things");
            sb.Append($"; per 1000 ticks: {shots / k:0} shots, {impacts / k:0} impacts, {damages / k:0} damage hits, {downs / k:0.0} downed, {killsPlayer / k:0.0} colonists killed, {killsOther / k:0.0} others killed, {explosions / k:0.0} explosions, {firesStarted / k:0} fires started, {firesGone / k:0} fires gone, {jobsStarted / k:0} jobs started, {pathsStarted / k:0} paths started");
            return sb.ToString();
        }

        // the events (counted only while a window is measured)
        [HarmonyPatch, BenchOnly]
        static class Patch_Shots
        {
            static MethodBase TargetMethod() => AccessTools.GetDeclaredMethods(typeof(Projectile)).FirstOrDefault(m => m.Name == "Launch" && m.GetParameters().Length == 8);
            static void Postfix() { if (On) Interlocked.Increment(ref shots); }
        }
        [HarmonyPatch(typeof(Projectile), "Impact"), BenchOnly]
        static class Patch_Impact { static void Postfix() { if (On) Interlocked.Increment(ref impacts); } }
        [HarmonyPatch(typeof(Thing), nameof(Thing.TakeDamage)), BenchOnly]
        static class Patch_Damage { static void Postfix() { if (On) Interlocked.Increment(ref damages); } }
        [HarmonyPatch(typeof(Pawn), nameof(Pawn.Kill)), BenchOnly]
        static class Patch_Kill { static void Postfix(Pawn __instance) { if (!On) return; if (__instance.Faction == Faction.OfPlayer) Interlocked.Increment(ref killsPlayer); else Interlocked.Increment(ref killsOther); } }
        [HarmonyPatch(typeof(Pawn_HealthTracker), "MakeDowned"), BenchOnly]
        static class Patch_Downed { static void Postfix() { if (On) Interlocked.Increment(ref downs); } }
        [HarmonyPatch(typeof(Fire), nameof(Fire.SpawnSetup)), BenchOnly]
        static class Patch_FireOn { static void Postfix() { if (On) Interlocked.Increment(ref firesStarted); } }
        [HarmonyPatch(typeof(Fire), nameof(Fire.DeSpawn)), BenchOnly]
        static class Patch_FireOff { static void Postfix() { if (On) Interlocked.Increment(ref firesGone); } }
        [HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob)), BenchOnly]
        static class Patch_Jobs { static void Postfix() { if (On) Interlocked.Increment(ref jobsStarted); } }
        [HarmonyPatch(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.StartPath)), BenchOnly]
        static class Patch_Paths { static void Postfix() { if (On) Interlocked.Increment(ref pathsStarted); } }
        [HarmonyPatch, BenchOnly]
        static class Patch_Explosions
        {
            static MethodBase TargetMethod() => AccessTools.GetDeclaredMethods(typeof(GenExplosion)).FirstOrDefault(m => m.Name == "DoExplosion");
            static void Postfix() { if (On) Interlocked.Increment(ref explosions); }
        }
    }

    // ================================================================================================================
    // Where the time goes, method by method, in runs marked "probe": inclusive time and calls of about 80 named game
    // methods (each counted only at its outermost call; a total and its parts both appear). Patched in for the probe
    // run only and taken out after, since timing every call costs time itself (roughly 0.1 µs a call).
    public static class Probe
    {
        public static volatile bool On;
        static Harmony h;
        static readonly Dictionary<MethodBase, int> slotOf = new Dictionary<MethodBase, int>();
        static readonly List<string> names = new List<string>(); static readonly List<bool> perFrame = new List<bool>();
        static long[] time = new long[0], calls = new long[0];
        [ThreadStatic] static int[] depth;
        public static readonly List<string> missing = new List<string>();
        public static int patched;

        // "Type:Method" (every overload with a body); "+" also every override in subclasses; "@" timed per frame
        static readonly string[] Targets =
        {
            "Verse.TickManager:DoSingleTick", "Verse.Map:MapPreTick", "Verse.Map:MapPostTick", "Verse.TickList:Tick",
            "Verse.Pawn:Tick", "Verse.Pawn:TickInterval", "RimWorld.Fire:Tick", "RimWorld.Fire:TickInterval", "RimWorld.Fire:DoComplexCalcs", "RimWorld.Fire:TrySpread",
            "Verse.Projectile:Tick+", "Verse.Projectile:TickInterval+", "Verse.Projectile:Impact+", "Verse.Projectile:Launch", "RimWorld.Plant:TickLong",
            "Verse.AI.Pawn_PathFollower:PatherTick", "Verse.PathFinder:PathFinderTick", "Verse.PathFinder:FindPathNow", "Verse.PathFinderMapData:GatherData",
            "Verse.AI.Pawn_JobTracker:JobTrackerTick", "Verse.AI.Pawn_JobTracker:JobTrackerTickInterval", "Verse.AI.Pawn_JobTracker:TryFindAndStartJob", "Verse.AI.Pawn_JobTracker:DetermineNextJob", "Verse.AI.Pawn_JobTracker:StartJob",
            "Verse.AI.JobDriver:DriverTick", "Verse.AI.JobDriver:DriverTickInterval", "Verse.AI.JobDriver:CheckCurrentToilEndOrFail",
            "Verse.AI.Pawn_MindState:MindStateTickInterval", "RimWorld.Pawn_NeedsTracker:NeedsTrackerTickInterval", "Verse.Pawn_HealthTracker:HealthTick", "Verse.Pawn_HealthTracker:HealthTickInterval",
            "RimWorld.SituationalThoughtHandler:UpdateAllMoodThoughts",
            "Verse.Pawn_StanceTracker:StanceTrackerTick", "Verse.Pawn_EquipmentTracker:EquipmentTrackerTick", "Verse.VerbTracker:VerbsTick", "Verse.Verb:VerbTick", "Verse.Verb:TryStartCastOn",
            "Verse.Verb_LaunchProjectile:TryCastShot", "RimWorld.Verb_MeleeAttack:TryCastShot", "Verse.Verb:TryFindShootLineFromTo", "Verse.Verb:CanHitTarget",
            "Verse.Thing:TakeDamage", "Verse.DamageWorker:Apply+", "Verse.Pawn_HealthTracker:PostApplyDamage", "Verse.Pawn:Kill", "Verse.Pawn_HealthTracker:MakeDowned", "Verse.Pawn:PreApplyDamage",
            "Verse.AI.AttackTargetFinder:BestAttackTarget", "Verse.AI.AttackTargetFinder:BestShootTargetFromCurrentPosition", "Verse.AI.CastPositionFinder:TryFindCastPosition",
            "Verse.AI.AttackTargetsCache:GetPotentialTargetsFor", "RimWorld.JobGiver_AIFightEnemy:TryGiveJob+", "RimWorld.JobGiver_AIGotoNearestHostile:TryGiveJob", "Verse.AI.Group.LordManager:LordManagerTick",
            "Verse.Reachability:CanReach", "Verse.RegionAndRoomUpdater:TryRebuildDirtyRegionsAndRooms", "Verse.GenClosest:ClosestThing_Global", "Verse.GenClosest:ClosestThingReachable", "Verse.GenClosest:RegionwiseBFSWorker",
            "RimWorld.FireUtility:TryStartFireIn", "RimWorld.FireUtility:TryAttachFire", "RimWorld.FireWatcher:FireWatcherTick", "RimWorld.FleeUtility:FleeLargeFireJob", "RimWorld.PawnUtility:EnemiesAreNearby",
            "RimWorld.WorkGiver_FightFires:HasJobOnThing", "RimWorld.SteadyEnvironmentEffects:SteadyEnvironmentEffectsTick", "Verse.MapTemperature:MapTemperatureTick", "Verse.GenExplosion:DoExplosion",
            "Verse.GlowGrid:RegisterGlower", "Verse.GlowGrid:DeRegisterGlower", "Verse.GenSpawn:Spawn", "Verse.ListerThings:Add", "Verse.ListerThings:Remove", "Verse.RegionListersUpdater:RegisterInRegions",
            "Verse.ThingGrid:Register", "Verse.ThingGrid:Deregister", "Verse.BattleLog:Add", "RimWorld.FilthMaker:TryMakeFilth", "Verse.FleckManager:FleckManagerTick",
            "@Verse.GlowGrid:GlowGridUpdate_First", "@Verse.Map:MapUpdate", "@Verse.MapDrawer:MapMeshDrawerUpdate_First", "@Verse.MapDrawer:DrawMapMesh", "@Verse.DynamicDrawManager:DrawDynamicThings",
            "@Verse.FleckManager:FleckManagerDraw", "@Verse.FleckManager:FleckManagerUpdate", "@Verse.Sound.SustainerManager:SustainerManagerUpdate", "@RimWorld.UIRoot_Play:UIRootOnGUI", "@Verse.Root_Play:Update",
        };

        public static void Start()
        {
            if (h != null) return;
            h = new Harmony("wevegone.toplaid.probe");
            slotOf.Clear(); names.Clear(); perFrame.Clear(); missing.Clear(); patched = 0;
            foreach (var raw in Targets)
            {
                bool frame = raw.StartsWith("@"); string spec = frame ? raw.Substring(1) : raw;
                bool overrides = spec.EndsWith("+"); if (overrides) spec = spec.Substring(0, spec.Length - 1);
                int colon = spec.LastIndexOf(':'); string tn = spec.Substring(0, colon), mn = spec.Substring(colon + 1);
                var t = Named.Type(tn);
                if (t == null) { missing.Add(spec); continue; }
                var types = overrides ? new[] { t }.Concat(t.AllSubclasses()) : new[] { t };
                var ms = new List<MethodBase>();
                foreach (var ty in types)
                    foreach (var m in AccessTools.GetDeclaredMethods(ty))
                        if (m.Name == mn && !m.IsAbstract && !m.ContainsGenericParameters && m.GetMethodBody() != null) ms.Add(m);
                if (ms.Count == 0) { missing.Add(spec); continue; }
                int slot = names.Count;
                var st = SlotType(slot);
                if (st == null) { missing.Add(spec + " (no slot left)"); continue; }
                var pre = new HarmonyMethod(st.GetMethod("Prefix")) { priority = Priority.First + 100 };
                var fin = new HarmonyMethod(st.GetMethod("Finalizer")) { priority = Priority.Last - 100 };
                names.Add(spec.Replace("Verse.AI.", "").Replace("Verse.", "").Replace("RimWorld.", "") + (overrides ? " (and overrides)" : "")); perFrame.Add(frame);
                foreach (var m in ms)
                {
                    if (slotOf.ContainsKey(m)) continue;
                    slotOf[m] = slot;
                    try { h.Patch(m, prefix: pre, finalizer: fin); patched++; }
                    catch (Exception e) { missing.Add(spec + " (" + e.GetType().Name + ")"); slotOf.Remove(m); }
                }
            }
            time = new long[names.Count]; calls = new long[names.Count];
        }
        public static class ProbeMarkers
        {
            public sealed class M0 { }
            public sealed class M1 { }
            public sealed class M2 { }
            public sealed class M3 { }
            public sealed class M4 { }
            public sealed class M5 { }
            public sealed class M6 { }
            public sealed class M7 { }
            public sealed class M8 { }
            public sealed class M9 { }
            public sealed class M10 { }
            public sealed class M11 { }
            public sealed class M12 { }
            public sealed class M13 { }
            public sealed class M14 { }
            public sealed class M15 { }
            public sealed class M16 { }
            public sealed class M17 { }
            public sealed class M18 { }
            public sealed class M19 { }
            public sealed class M20 { }
            public sealed class M21 { }
            public sealed class M22 { }
            public sealed class M23 { }
            public sealed class M24 { }
            public sealed class M25 { }
            public sealed class M26 { }
            public sealed class M27 { }
            public sealed class M28 { }
            public sealed class M29 { }
            public sealed class M30 { }
            public sealed class M31 { }
            public sealed class M32 { }
            public sealed class M33 { }
            public sealed class M34 { }
            public sealed class M35 { }
            public sealed class M36 { }
            public sealed class M37 { }
            public sealed class M38 { }
            public sealed class M39 { }
            public sealed class M40 { }
            public sealed class M41 { }
            public sealed class M42 { }
            public sealed class M43 { }
            public sealed class M44 { }
            public sealed class M45 { }
            public sealed class M46 { }
            public sealed class M47 { }
            public sealed class M48 { }
            public sealed class M49 { }
            public sealed class M50 { }
            public sealed class M51 { }
            public sealed class M52 { }
            public sealed class M53 { }
            public sealed class M54 { }
            public sealed class M55 { }
            public sealed class M56 { }
            public sealed class M57 { }
            public sealed class M58 { }
            public sealed class M59 { }
            public sealed class M60 { }
            public sealed class M61 { }
            public sealed class M62 { }
            public sealed class M63 { }
            public sealed class M64 { }
            public sealed class M65 { }
            public sealed class M66 { }
            public sealed class M67 { }
            public sealed class M68 { }
            public sealed class M69 { }
            public sealed class M70 { }
            public sealed class M71 { }
            public sealed class M72 { }
            public sealed class M73 { }
            public sealed class M74 { }
            public sealed class M75 { }
            public sealed class M76 { }
            public sealed class M77 { }
            public sealed class M78 { }
            public sealed class M79 { }
            public sealed class M80 { }
            public sealed class M81 { }
            public sealed class M82 { }
            public sealed class M83 { }
            public sealed class M84 { }
            public sealed class M85 { }
            public sealed class M86 { }
            public sealed class M87 { }
            public sealed class M88 { }
            public sealed class M89 { }
            public sealed class M90 { }
            public sealed class M91 { }
            public sealed class M92 { }
            public sealed class M93 { }
            public sealed class M94 { }
            public sealed class M95 { }
            public sealed class M96 { }
            public sealed class M97 { }
            public sealed class M98 { }
            public sealed class M99 { }
            public sealed class M100 { }
            public sealed class M101 { }
            public sealed class M102 { }
            public sealed class M103 { }
            public sealed class M104 { }
            public sealed class M105 { }
            public sealed class M106 { }
            public sealed class M107 { }
            public sealed class M108 { }
            public sealed class M109 { }
            public sealed class M110 { }
            public sealed class M111 { }
            public sealed class M112 { }
            public sealed class M113 { }
            public sealed class M114 { }
            public sealed class M115 { }
            public sealed class M116 { }
            public sealed class M117 { }
            public sealed class M118 { }
            public sealed class M119 { }
            public sealed class M120 { }
            public sealed class M121 { }
            public sealed class M122 { }
            public sealed class M123 { }
            public sealed class M124 { }
            public sealed class M125 { }
            public sealed class M126 { }
            public sealed class M127 { }
            public sealed class M128 { }
            public sealed class M129 { }
            public sealed class M130 { }
            public sealed class M131 { }
            public sealed class M132 { }
            public sealed class M133 { }
            public sealed class M134 { }
            public sealed class M135 { }
            public sealed class M136 { }
            public sealed class M137 { }
            public sealed class M138 { }
            public sealed class M139 { }
            public sealed class M140 { }
            public sealed class M141 { }
            public sealed class M142 { }
            public sealed class M143 { }
            public sealed class M144 { }
            public sealed class M145 { }
            public sealed class M146 { }
            public sealed class M147 { }
            public sealed class M148 { }
            public sealed class M149 { }
            public sealed class M150 { }
            public sealed class M151 { }
            public sealed class M152 { }
            public sealed class M153 { }
            public sealed class M154 { }
            public sealed class M155 { }
            public sealed class M156 { }
            public sealed class M157 { }
            public sealed class M158 { }
            public sealed class M159 { }
        }

        public static void Stop()
        {
            On = false;
            if (h == null) return;
            try { h.UnpatchAll("wevegone.toplaid.probe"); } catch (Exception e) { Log.Warning("[Gone to Plaid] Probe: unpatching: " + e.Message); }
            h = null;
        }

        public static void Reset() { Array.Clear(time); Array.Clear(calls); }

        public struct State { public int slot; public long t; }
        internal static void Enter(int s, out State st)
        {
            st = new State { slot = -1 };
            if (!On) return;
            var d = depth;
            if (d == null || d.Length < names.Count) depth = d = new int[names.Count + 8];
            st.slot = s;
            st.t = d[s]++ == 0 ? Stopwatch.GetTimestamp() : 0;
        }
        internal static Exception Leave(State st, Exception e)
        {
            int s = st.slot;
            if (s >= 0)
            {
                var d = depth; if (d != null && d[s] > 0) d[s]--;
                if (st.t != 0) { Interlocked.Add(ref time[s], Stopwatch.GetTimestamp() - st.t); Interlocked.Increment(ref calls[s]); }
            }
            return e;
        }
        // one patch class per slot, each knowing its own slot number
        public static class Slot<T>
        {
            public static int index;
            public static void Prefix(out State __state) => Enter(index, out __state);
            public static Exception Finalizer(State __state, Exception __exception) => Leave(__state, __exception);
        }
        static readonly List<Type> markers = new List<Type>();
        static Type SlotType(int i)
        {
            while (markers.Count <= i) markers.Add(typeof(ProbeMarkers).GetNestedType("M" + markers.Count));
            var t = markers[i] == null ? null : typeof(Slot<>).MakeGenericType(markers[i]);
            t?.GetField("index").SetValue(null, i);
            return t;
        }

        public static string Report(long ticks, int frames, int top = 60)
        {
            if (names.Count == 0) return "";
            double f = Stopwatch.Frequency / 1000.0;
            int tickSlot = names.IndexOf("TickManager:DoSingleTick");
            double tickTotal = tickSlot >= 0 ? time[tickSlot] / f : 0;
            var rows = Enumerable.Range(0, names.Count).Where(i => calls[i] > 0).OrderByDescending(i => time[i]).Take(top).ToList();
            var sb = new StringBuilder();
            sb.Append($"      where the time goes ({patched} methods timed, each at its outermost call; ms per tick, % of tick time, calls per tick, µs per call; drawing per frame):\n");
            foreach (int i in rows)
            {
                double ms = time[i] / f;
                if (perFrame[i]) sb.Append($"        {names[i],-62} {ms / Math.Max(1, frames),8:0.000} ms/frame  {calls[i] / (double)Math.Max(1, frames),9:0.0} calls/frame  {ms * 1000 / calls[i],9:0.00} µs\n");
                else sb.Append($"        {names[i],-62} {ms / Math.Max(1, ticks),8:0.000} ms/tick  {(tickTotal > 0 ? ms / tickTotal * 100 : 0),5:0.0}%  {calls[i] / (double)Math.Max(1, ticks),9:0.0} calls/tick  {ms * 1000 / calls[i],9:0.00} µs\n");
            }
            if (missing.Count > 0) sb.Append("        (not found in this game: " + string.Join(", ", missing) + ")\n");
            return sb.ToString();
        }
    }
}
