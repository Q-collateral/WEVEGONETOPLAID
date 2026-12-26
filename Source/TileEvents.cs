using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // A test for the tile table: a tunnel is dug into the mountain, a hidden room is opened, walls, doors and roofs come and go,
    // things explode, small maps of odd sizes come and go. After every step every tile is compared with the game.
    public static class TileEvents
    {
        public const int Ticks = 2200; public static bool Active; static Map map; static int next, done, failed; static readonly List<string> log = new List<string>(); static List<(int at, string what, Func<string> act)> plan; static Random rnd; static IntVec3 tunnel; static readonly List<Thing> built = new List<Thing>(); static int dug;
        public static void Begin(Map m) { map = m; next = done = failed = dug = 0; log.Clear(); built.Clear(); rnd = new Random(99); plan = Plan().OrderBy(x => x.at).ToList(); Active = true; }
        public static void End() { Active = false; map = null; plan = null; built.Clear(); }
        static IntVec3 Near(int r = 12) { var c = map.mapPawns.FreeColonistsSpawned[rnd.Next(map.mapPawns.FreeColonistsSpawnedCount)].Position; return CellFinder.TryFindRandomCellNear(c, map, r, x => x.Standable(map) && x.GetEdifice(map) == null, out var f) ? f : c; }
        static bool Rock(IntVec3 c) => c.InBounds(map) && c.GetEdifice(map) is Mineable;
        // one more rock of the tunnel is mined; the next one lies beside it, further in if there is one
        static bool Dig()
        {
            if (!Rock(tunnel)) { if (!map.AllCells.Where(c => Rock(c) && !c.Fogged(map) && GenAdj.CardinalDirections.Any(d => (c + d).InBounds(map) && (c + d).Fogged(map) && Rock(c + d))).TryRandomElement(out tunnel)) return false; }
            var at = tunnel; at.GetEdifice(map).Destroy(DestroyMode.KillFinalize); dug++; var on = GenAdj.CardinalDirections.Select(d => at + d).Where(Rock).ToList(); tunnel = on.Count == 0 ? IntVec3.Invalid : on.OrderByDescending(c => GenAdj.AdjacentCells.Count(d => (c + d).InBounds(map) && (c + d).Fogged(map))).First(); return true;
        }
        static IEnumerable<(int at, string what, Func<string> act)> Plan()
        {
            string Hid() { int n = 0; foreach (var c in map.AllCells) if (c.Fogged(map)) n++; return n.ToString("N0"); }
            yield return (20, "a tunnel is dug, 400 rocks", () => { string b = Hid(); int n = 0; for (int i = 0; i < 400; i++) if (Dig()) n++; return n + " dug, hidden tiles " + b + " -> " + Hid(); });
            yield return (100, "a hidden room is opened", () => { string b = Hid(); if (!map.AllCells.Where(c => c.Fogged(map) && c.Walkable(map)).TryRandomElement(out var r)) return "there is none"; map.fogGrid.FloodUnfogAdjacent(r, false); return "hidden tiles " + b + " -> " + Hid(); });
            yield return (180, "walls and doors are built", () => { for (int i = 0; i < 300; i++) { var d = i % 5 == 0 ? ThingDefOf.Door : ThingDefOf.Wall; var t = ThingMaker.MakeThing(d, ThingDefOf.Steel); t.SetFaction(Faction.OfPlayer); built.Add(GenSpawn.Spawn(t, Near(20), map)); } return built.Count.ToString(); });
            yield return (260, "larger buildings", () => { int n = 0; for (int i = 0; i < 40; i++) { var t = ThingMaker.MakeThing(ThingDefOf.Bed, ThingDefOf.WoodLog); t.SetFaction(Faction.OfPlayer); var c = Near(25); var r = Rot4.Random; if (!GenConstruct.CanPlaceBlueprintAt(ThingDefOf.Bed, c, r, map, true, null, null, ThingDefOf.WoodLog).Accepted) continue; built.Add(GenSpawn.Spawn(t, c, map, r)); n++; } return n.ToString(); });
            yield return (340, "roofs come and go", () => { int a = 0, b = 0; foreach (var c in CellRect.CenteredOn(Near(), 25).ClipInsideMap(map).Cells.ToList()) if (rnd.Next(2) == 0) { map.roofGrid.SetRoof(c, null); a++; } else { map.roofGrid.SetRoof(c, rnd.Next(4) == 0 ? RoofDefOf.RoofRockThick : RoofDefOf.RoofConstructed); b++; } return $"{a} gone, {b} new"; });
            yield return (420, "explosions", () => { for (int i = 0; i < 6; i++) GenExplosion.DoExplosion(built.Where(t => t.Spawned).RandomElement().Position, map, 5.9f, DamageDefOf.Bomb, null, 400); return "6"; });
            yield return (600, "walls and doors are torn down", () => { int n = 0; foreach (var t in built.Where(t => t.Spawned).ToList()) { t.Destroy(n % 2 == 0 ? DestroyMode.Deconstruct : DestroyMode.Vanish); n++; } return n.ToString(); });
            yield return (700, "a piece is hidden again", () => { map.fogGrid.Refog(CellRect.CenteredOn(map.Center, 15)); return "31 x 31"; });
            yield return (800, "a map of 99 x 101", () => Small(99, 101)); yield return (900, "a map of 75 x 130", () => Small(75, 130));
            yield return (1000, "a second tunnel, 300 rocks", () => { tunnel = IntVec3.Invalid; string b = Hid(); int n = 0; for (int i = 0; i < 300; i++) if (Dig()) n++; return n + " dug, hidden tiles " + b + " -> " + Hid(); });
            yield return (1300, "fires", () => { int n = 0; for (int i = 0; i < 25; i++) if (FireUtility.TryStartFireIn(Near(30), map, 0.8f, null)) n++; return n.ToString(); });
            yield return (2000, "everything is uncovered", () => { foreach (var c in map.AllCells) if (c.Fogged(map)) map.fogGrid.Unfog(c); return "hidden tiles now " + Hid(); });
        }
        static string Small(int x, int z) { if (!TileFinder.TryFindNewSiteTile(out var tile, 3, 12)) return "no place found"; var m = GetOrGenerateMapUtility.GetOrGenerateMap(tile, new IntVec3(x, 1, z), WorldObjectDefOf.Camp); var s = m.Size; bool have = MapTiles.Of(m) != null; MapTiles.Check(); Current.Game.DeinitAndRemoveMap(m, false); return $"{s.x} x {s.z}, in the table: {have}, gone again: {MapTiles.Of(m) == null}"; }
        public static void EachTick(int now)
        {
            if (!Active) return;
            while (plan != null && next < plan.Count && plan[next].at <= now)
            {
                var (at, what, act) = plan[next++]; string r; PawnTableLog.Step($"tick {now}: about to do: {what}"); long w = MapTiles.wrong + MapTiles.nearWrong; try { r = act(); done++; } catch (Exception e) { failed++; r = "FAILED: " + (e.InnerException ?? e); }
                if (Find.CurrentMap != map && Find.Maps.Contains(map)) Current.Game.CurrentMap = map; MapTiles.Check(); long w2 = MapTiles.wrong + MapTiles.nearWrong - w; PawnTableLog.Line($"tick {now}: {what}: {r}; wrong tiles {w2}"); log.Add($"{now,6}  {what}: {r.Split('\n')[0]}" + (w2 > 0 ? $"; WRONG TILES {w2}" : ""));
            }
            if (now % 100 == 0) MapTiles.Check();
        }
        public static string Report() { var sb = new StringBuilder($"      TILE EVENTS: {done} happened, {failed} failed\n"); foreach (var x in log) sb.AppendLine("        " + (x.Length > 240 ? x.Substring(0, 240) : x)); return sb.ToString(); }
    }
}
