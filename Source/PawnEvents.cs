using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace GoneToPlaid.Benchmark
{
    // A test: everything rare that can happen to pawns happens to a colony within a few thousand ticks, while the table of
    // pawn states is compared with the game after every tick and every single answer of the shortcuts with the game's own.
    public static class PawnEvents
    {
        public const int Ticks = 6500, After = 1500; public const string SaveName = "Plaid Benchmark - after events"; public static bool Active;
        static Map map; static int next, done, failed; static readonly List<string> log = new List<string>(); static long pairs, pairsWrong; static string pairFirst = ""; static readonly List<Pawn> made = new List<Pawn>(); static Caravan caravan; static Map second; static List<(int at, string what, Func<string> act)> plan; static Random rnd;

        public static void Begin(Map m) { map = m; next = done = failed = 0; log.Clear(); pairs = pairsWrong = 0; pairFirst = ""; made.Clear(); caravan = null; second = null; rnd = new Random(4711); plan = Plan().OrderBy(x => x.at).ToList(); Active = true; }
        public static void End() { Active = false; map = second = null; caravan = null; made.Clear(); plan = null; }

        static List<Pawn> Mine(Func<Pawn, bool> f, int n) => map.mapPawns.FreeColonistsSpawned.Where(p => !p.Dead && !p.Downed && !p.InMentalState && p.DevelopmentalStage.Adult() && f(p)).OrderBy(p => p.thingIDNumber).Skip(rnd.Next(20)).Take(n).ToList();
        static Faction Enemy => Find.FactionManager.AllFactions.First(f => !f.IsPlayer && f.def.humanlikeFaction && !f.Hidden && f.HostileTo(Faction.OfPlayer));
        static Faction Friend => Find.FactionManager.AllFactions.FirstOrDefault(f => !f.IsPlayer && f.def.humanlikeFaction && !f.Hidden && !f.HostileTo(Faction.OfPlayer) && !f.temporary);
        static Pawn New(PawnKindDef kind, Faction f, DevelopmentalStage stage = DevelopmentalStage.Adult, float? age = null) => PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, f, PawnGenerationContext.NonPlayer, map.Tile, forceGenerateNewPawn: true, canGeneratePawnRelations: false, allowDowned: true, developmentalStages: stage, fixedBiologicalAge: age, fixedChronologicalAge: age));
        static IntVec3 Near() { var c = map.mapPawns.FreeColonistsSpawned[rnd.Next(map.mapPawns.FreeColonistsSpawnedCount)].Position; return CellFinder.TryRandomClosewalkCellNear(c, map, 8, out var r) ? r : c; }
        static Pawn Put(Pawn p) { GenSpawn.Spawn(p, Near(), map); made.Add(p); return p; }
        static string Incident(IncidentDef d, Action<IncidentParms> more = null) { var parms = StorytellerUtility.DefaultParmsNow(d.category, map); parms.forced = true; more?.Invoke(parms); return d.Worker.TryExecute(parms) ? "yes" : "the game said no"; }
        static string Each(IEnumerable<Pawn> l, Action<Pawn> a) { int n = 0; foreach (var p in l.ToList()) { a(p); n++; } return n + " pawns"; }

        static IEnumerable<(int at, string what, Func<string> act)> Plan()
        {
            yield return (60, "babies come to the colony", () => { for (int i = 0; i < 6; i++) Put(New(PawnKindDefOf.Colonist, Faction.OfPlayer, DevelopmentalStage.Baby, 0.3f)); return "6"; });
            yield return (120, "children come to the colony", () => { for (int i = 0; i < 8; i++) Put(New(PawnKindDefOf.Colonist, Faction.OfPlayer, DevelopmentalStage.Child, 4 + i)); return "8"; });
            yield return (200, "a trade caravan arrives", () => Incident(IncidentDefOf.TraderCaravanArrival));
            yield return (240, "visitors arrive", () => Incident(IncidentDefOf.VisitorGroup));
            yield return (280, "a trade ship arrives", () => Incident(IncidentDefOf.OrbitalTraderArrival));
            yield return (320, "a trade ship with slaves", () => { var k = DefDatabase<TraderKindDef>.AllDefsListForReading.First(d => d.orbital && d.stockGenerators.Any(g => g is StockGenerator_Slaves)); var s = new TradeShip(k); map.passingShipManager.AddShip(s); s.GenerateThings(); return s.name; });
            yield return (400, "a raid", () => Incident(IncidentDefOf.RaidEnemy, p => { p.faction = Enemy; p.points = 2500; }));
            yield return (700, "prisoners", () => { for (int i = 0; i < 10; i++) { var p = Put(New(PawnKindDefOf.Villager, Enemy)); p.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner); } return "10"; });
            yield return (760, "slaves", () => { for (int i = 0; i < 6; i++) { var p = Put(New(PawnKindDefOf.Villager, Enemy)); p.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Slave); } return "6"; });
            yield return (1000, "a prison break", () => { var p = made.First(x => x.Spawned && x.IsPrisoner && !x.Downed); PrisonBreakUtility.StartPrisonBreak(p); return p.LabelShort; });
            yield return (1150, "a slave rebellion", () => { var p = made.First(x => x.Spawned && x.IsSlave && !x.Downed); return SlaveRebellionUtility.StartSlaveRebellion(p, true) ? p.LabelShort : "the game said no"; });
            yield return (1250, "mental breaks", () => { bool calm = ColonyBuilder.Active; ColonyBuilder.Active = false; try { var l = Mine(p => true, 10); int n = 0; for (int i = 0; i < l.Count; i++) if (l[i].mindState.mentalStateHandler.TryStartMentalState(i % 3 == 0 ? MentalStateDefOf.Berserk : i % 3 == 1 ? MentalStateDefOf.Wander_Psychotic : MentalStateDefOf.PanicFlee, null, true)) n++; return n.ToString(); } finally { ColonyBuilder.Active = calm; } });
            yield return (1300, "animals go mad", () => Each(map.mapPawns.AllPawnsSpawned.Where(p => p.RaceProps.Animal && !p.IsMutant && p.Faction == null && !p.Downed).Take(12), p => p.mindState.mentalStateHandler.TryStartMentalState(MentalStateDefOf.Manhunter, null, true)));
            yield return (1450, "a man-hunting pack", () => Incident(IncidentDefOf.ManhunterPack, p => p.points = 600));
            yield return (1550, "a friendly faction turns hostile", () => { var f = Friend; if (f == null) return "there is none"; f.TryAffectGoodwillWith(Faction.OfPlayer, -200, false, false); return f.Name + ": hostile " + f.HostileTo(Faction.OfPlayer); });
            yield return (1700, "a faction makes peace", () => { var f = Enemy; f.TryAffectGoodwillWith(Faction.OfPlayer, 180, false, false); return f.Name + ": hostile " + f.HostileTo(Faction.OfPlayer); });
            yield return (1800, "a caravan leaves", () => { var l = Mine(p => true, 6); int n = l.Count; caravan = CaravanExitMapUtility.ExitMapAndCreateCaravan(l, Faction.OfPlayer, map.Tile, map.Tile, PlanetTile.Invalid, false); return n + " pawns, " + caravan.LabelCap; });
            yield return (1900, "a prisoner joins", () => { var p = made.First(x => x.Spawned && x.IsPrisoner); RecruitUtility.Recruit(p, Faction.OfPlayer); return p.LabelShort; });
            yield return (1950, "a colonist is arrested", () => { var p = Mine(x => true, 1)[0]; p.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner); return p.LabelShort; });
            yield return (2000, "colonists are banished", () => Each(Mine(p => true, 2), p => PawnBanishUtility.Banish(p)));
            yield return (2050, "wild animals are tamed", () => Each(map.mapPawns.AllPawnsSpawned.Where(p => p.RaceProps.Animal && !p.IsMutant && p.Faction == null && !p.InMentalState).Take(15), p => p.SetFaction(Faction.OfPlayer)));
            yield return (2100, "animals run wild", () => Each(map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer).Where(p => p.RaceProps.Animal && !p.IsMutant).Take(5), p => p.SetFaction(null)));
            yield return (2200, "colonists die", () => Each(Mine(p => true, 8), p => { p.Kill(null); made.Add(p); }));
            yield return (2300, "the dead come back", () => Each(made.Where(p => p.Dead && p.Corpse != null && p.Corpse.Spawned).Take(3), p => ResurrectionUtility.TryResurrect(p)));
            yield return (2350, "shamblers rise", () => ModsConfig.AnomalyActive ? Each(made.Where(p => p.Dead && p.Corpse != null && p.Corpse.Spawned).Take(3), p => MutantUtility.ResurrectAsShambler(p, 60000, Faction.OfEntities)) : "no Anomaly");
            yield return (2400, "ghouls", () => ModsConfig.AnomalyActive ? Each(Mine(p => true, 2), p => MutantUtility.SetPawnAsMutantInstantly(p, MutantDefOf.Ghoul)) : "no Anomaly");
            yield return (2500, "colonists step into caskets", () => { var c = map.listerThings.AllThings.OfType<Building_CryptosleepCasket>().Where(x => !x.HasAnyContents).Take(5).ToList(); int n = 0; var l = Mine(p => true, c.Count); for (int i = 0; i < c.Count && i < l.Count; i++) { l[i].DeSpawn(); if (c[i].TryAcceptThing(l[i], false)) n++; else GenSpawn.Spawn(l[i], c[i].Position, map); } return n + " of " + c.Count; });
            yield return (2700, "caskets are opened", () => { int n = 0; foreach (var c in map.listerThings.AllThings.OfType<Building_CryptosleepCasket>().Where(x => x.HasAnyContents).Take(12).ToList()) { c.EjectContents(); n++; } return n.ToString(); });
            yield return (2800, "drop pods with people", () => { var l = new List<Thing>(); for (int i = 0; i < 5; i++) { var p = New(PawnKindDefOf.Colonist, Faction.OfPlayer); made.Add(p); l.Add(p); } DropPodUtility.DropThingsNear(Near(), map, l); return "5"; });
            yield return (3000, "someone joyous", () => Each(Mine(p => !p.story.traits.HasTrait(TraitDefOf.Joyous), 2), p => { p.story.traits.GainTrait(new Trait(TraitDefOf.Joyous, 0, true)); made.Add(p); }));
            yield return (3100, "babies and children grow up", () => Each(made.Where(p => p.Spawned && !p.Dead && p.DevelopmentalStage.Juvenile()).Take(8), p => p.ageTracker.DebugSetAge((p.DevelopmentalStage.Baby() ? 4L : 20L) * 3600000L)));
            yield return (3200, "no longer joyous", () => Each(made.Where(p => p.Spawned && !p.Dead && (p.story?.traits?.HasTrait(TraitDefOf.Joyous) ?? false)), p => p.story.traits.RemoveTrait(p.story.traits.GetTrait(TraitDefOf.Joyous))));
            yield return (3300, "a second map", () => { if (!TileFinder.TryFindNewSiteTile(out var tile, 3, 12)) return "no place found"; second = GetOrGenerateMapUtility.GetOrGenerateMap(tile, new IntVec3(100, 1, 100), WorldObjectDefOf.Camp); int n = second.mapPawns.AllPawnsSpawnedCount; if (caravan != null && !caravan.Destroyed) { CaravanEnterMapUtility.Enter(caravan, second, CaravanEnterMode.Edge); caravan = null; } return n + " pawns there, " + Find.Maps.Count + " maps, " + second.mapPawns.FreeColonistsSpawnedCount + " colonists went there"; });
            yield return (3420, "raiders on the second map", () => { if (second == null || !Find.Maps.Contains(second)) return "no map"; for (int i = 0; i < 6; i++) GenSpawn.Spawn(New(PawnKindDefOf.Villager, Enemy), CellFinder.RandomClosewalkCellNear(second.Center, second, 20), second); return "6"; });
            yield return (3900, "the caravan leaves the second map", () => { if (second == null || !Find.Maps.Contains(second)) return "no map"; var l = second.mapPawns.FreeColonistsSpawned.ToList(); if (l.Count == 0) return "nobody left"; caravan = CaravanExitMapUtility.ExitMapAndCreateCaravan(l, Faction.OfPlayer, second.Tile, second.Tile, PlanetTile.Invalid, false); return l.Count + " pawns"; });
            yield return (4000, "the second map is given up", () => { if (second == null || !Find.Maps.Contains(second)) return "no map"; var m = second; second = null; if (Find.Maps.Contains(m)) Current.Game.DeinitAndRemoveMap(m, false); return Find.Maps.Count + " maps left"; });
            yield return (4100, "the caravan comes home", () => { if (caravan == null || caravan.Destroyed) return "no caravan"; CaravanEnterMapUtility.Enter(caravan, map, CaravanEnterMode.Edge); caravan = null; return "yes"; });
            yield return (4200, "another small map comes and goes", () => { if (!TileFinder.TryFindNewSiteTile(out var tile, 3, 12)) return "no place found"; var m = GetOrGenerateMapUtility.GetOrGenerateMap(tile, new IntVec3(75, 1, 75), WorldObjectDefOf.Camp); int n = m.mapPawns.AllPawnsSpawnedCount; Current.Game.DeinitAndRemoveMap(m, false); return n + " pawns on it"; });
            yield return (4400, "many are put under and wake up", () => Each(Mine(p => true, 20), p => { p.health.AddHediff(HediffDefOf.Anesthetic); made.Add(p); }));
            yield return (4700, "a mechanoid raid", () => Incident(IncidentDefOf.RaidEnemy, p => { p.faction = Faction.OfMechanoids; p.points = 1500; }));
            yield return (5200, "a pawn copied by another mod (number and all)", () => { var p = Mine(x => true, 1)[0]; var c = (Pawn)HarmonyLib.AccessTools.Method(typeof(object), "MemberwiseClone").Invoke(p, null); PawnStates.OtherTouched(c); return "the copy left the table alone: " + (PawnStates.Right(p) ? "yes" : "NO"); });
            yield return (6000, "the game is saved", () => { TestSaves.MakeRoom(SaveName); GameDataSaveLoader.SaveGame(SaveName); TestSaves.Wrote(SaveName); return "yes"; });
        }

        public static void EachTick(int now)
        {
            if (!Active) return;
            while (plan != null && next < plan.Count && plan[next].at <= now)
            {
                var (at, what, act) = plan[next++]; string r; PawnTableLog.Step($"tick {now}: about to do: {what}"); try { r = act(); done++; } catch (Exception e) { failed++; r = "FAILED: " + (e.InnerException ?? e); }
                if (Find.CurrentMap != map && Find.Maps.Contains(map)) Current.Game.CurrentMap = map; PawnTableLog.Line($"tick {now}: {what}: {r}"); log.Add($"{now,6}  {what}: {r.Split('\n')[0]}"); PawnStates.Check(); Pairs(400);
            }
            PawnStates.Check(); if (now % 10 == 0) { Pairs(40); foreach (var m in Find.Maps) { _ = m.mapPawns.AllPawnsUnspawned; _ = m.mapPawns.FreeHumanlikesSpawnedOfFaction(Faction.OfPlayer); foreach (var f in Find.FactionManager.AllFactions) if (now % 100 == 0) _ = m.mapPawns.FreeHumanlikesSpawnedOfFaction(f); } }
        }
        // who is whose enemy, table against game
        static void Pairs(int n)
        {
            foreach (var m in Find.Maps)
            {
                var l = m.mapPawns.AllPawnsSpawned; if (l.Count < 2) continue; var fs = Find.FactionManager.AllFactions.ToList();
                for (int i = 0; i < n; i++)
                {
                    Pawn a = l[rnd.Next(l.Count)], b = rnd.Next(2) == 0 || made.Count == 0 ? l[rnd.Next(l.Count)] : made[rnd.Next(made.Count)]; bool one = GenHostility.HostileTo(a, b), two = PawnStates.TheGame(() => GenHostility.HostileTo(a, b)); pairs++; if (one != two) Wrong($"{a} and {b}: table {one}, game {two}");
                    var f = fs[rnd.Next(fs.Count)]; one = GenHostility.HostileTo(a, f); two = PawnStates.TheGame(() => GenHostility.HostileTo(a, f)); pairs++; if (one != two) Wrong($"{a} and {f}: table {one}, game {two}");
                }
            }
        }
        static void Wrong(string w) { pairsWrong++; if (pairFirst == "") { pairFirst = w; PawnTableLog.Line("ENEMY OR NOT DIFFERS: " + w); } }
        public static string Report()
        {
            var sb = new StringBuilder($"      RARE EVENTS: {done} happened, {failed} failed; enemy or not compared for {pairs:N0} pairs, {pairsWrong} wrong{(pairFirst == "" ? "" : " (first: " + pairFirst + ")")}\n"); foreach (var x in log) sb.AppendLine("        " + (x.Length > 260 ? x.Substring(0, 260) : x)); return sb.ToString();
        }
    }
}
