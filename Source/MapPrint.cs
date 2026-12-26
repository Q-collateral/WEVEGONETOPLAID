using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // What a new map is made of, in a few dozen numbers: the ground, the roofs, every thing with its place, material, state and number, everybody with name, age, wounds and clothes, and the order of the
    // game's lists. Two maps from the same seed, made in different ways, have to give the same numbers.
    public static class MapPrint
    {
        struct Sum { ulong a; public long n; public void Add(long x) { unchecked { a = (a ^ (ulong)x) * 1099511628211UL; a ^= a >> 29; } n++; } public override string ToString() => $"{n} {a:x16}"; }
        public static string Take(Map m, string key)
        {
            var l = new SortedDictionary<string, string>(StringComparer.Ordinal); int n = m.cellIndices.NumGridCells; void Grid(string what, Func<int, long> f) { var s = new Sum(); for (int i = 0; i < n; i++) s.Add(f(i)); l[what] = s.ToString(); }
            Grid("ground", i => m.terrainGrid.TerrainAt(i)?.shortHash ?? 0); Grid("ground below", i => m.terrainGrid.UnderTerrainAt(i)?.shortHash ?? 0); Grid("roofs", i => m.roofGrid.RoofAt(i)?.shortHash ?? 0); Grid("fog", i => m.fogGrid.IsFogged(i) ? 1 : 0); Grid("snow", i => (long)(m.snowGrid.GetDepth(m.cellIndices.IndexToCell(i)) * 1e6)); Grid("path costs", i => m.pathing.Normal.pathGrid.pathGrid[i]);
            Grid("things on tiles", i => { long h = 17; foreach (var t in m.thingGrid.ThingsListAtFast(i)) h = h * 31 + t.thingIDNumber; return h; }); Grid("divided into regions", i => m.regionGrid.regionGrid[i] is { } r ? r.extentsClose.minX * 7919L + r.extentsClose.minZ * 104729L + r.CellCount : -1); Grid("rooms", i => m.regionGrid.regionGrid[i]?.Room is { } r ? r.CellCount * 31L + (long)(r.Temperature * 1000) : -1);
            var order = new Sum(); var by = new Dictionary<string, Sum>(); foreach (var t in m.listerThings.AllThings) { long h = t.def.shortHash; h = h * 7919 + t.Position.x; h = h * 7919 + t.Position.z; h = h * 31 + t.Rotation.AsInt; h = h * 31 + (t.Stuff?.shortHash ?? 0); h = h * 31 + t.stackCount; h = h * 31 + t.HitPoints; h = h * 31 + t.thingIDNumber; order.Add(h); string k = "things: " + (t is Pawn ? "people and animals" : t.def.category == ThingCategory.Plant ? "plants" : t.def.category == ThingCategory.Building ? "buildings and rock" : t.def.category == ThingCategory.Filth ? "dirt" : t.def.category == ThingCategory.Item ? "items" : "others"); by.TryGetValue(k, out var s); s.Add(h); by[k] = s; } l["things, in the game's order"] = order.ToString(); foreach (var k in by) l[k.Key] = k.Value.ToString();
            var spawned = new Sum(); foreach (var t in (IList<Thing>)m.spawnedThings) spawned.Add(t.thingIDNumber); l["the list of all things on the map"] = spawned.ToString();
            var who = new Sum(); var text = new StringBuilder(); foreach (var p in m.mapPawns.AllPawns) { long h = p.thingIDNumber; h = h * 31 + p.kindDef.shortHash; h = h * 31 + p.ageTracker.AgeBiologicalTicks; h = h * 31 + (int)p.gender; h = h * 31 + GenText.StableStringHash(p.Name?.ToStringFull ?? ""); foreach (var x in p.health.hediffSet.hediffs) h = h * 31 + x.def.shortHash + (long)(x.Severity * 1000) + (x.Part?.Index ?? -1); if (p.story != null) { foreach (var t in p.story.traits.allTraits) h = h * 31 + t.def.shortHash + t.Degree; h = h * 31 + (p.story.Childhood?.shortHash ?? 0) + (p.story.Adulthood?.shortHash ?? 0); } if (p.apparel != null) foreach (var a in p.apparel.WornApparel) h = h * 31 + a.def.shortHash + a.HitPoints; if (p.equipment?.Primary != null) h = h * 31 + p.equipment.Primary.def.shortHash; if (p.relations != null) foreach (var r in p.relations.DirectRelations) h = h * 31 + r.def.shortHash + (r.otherPawn?.thingIDNumber ?? 0); who.Add(h); } l["who is there, with names, wounds, clothes and family"] = who.ToString();
            l["people asleep in caskets"] = Sleepers.Print();
            l["place to land"] = MapGenerator.PlayerStartSpotValid ? MapGenerator.PlayerStartSpot.ToString() : "-"; l["next number for a thing"] = Find.UniqueIDsManager.nextThingID.ToString();
            string file = Path.Combine(Night.Dir, "print_" + key + ".tsv"); if (!File.Exists(file)) { File.WriteAllLines(file, l.Select(x => x.Key + "\t" + x.Value)); return $"map {key}: written down, {l.Count} numbers"; }
            var old = File.ReadAllLines(file).Select(x => x.Split('\t')).Where(x => x.Length == 2).ToDictionary(x => x[0], x => x[1]); var diff = l.Keys.Union(old.Keys).Where(k => !l.TryGetValue(k, out var a) || !old.TryGetValue(k, out var b) || a != b).ToList(); File.WriteAllLines(Path.Combine(Night.Dir, "print_" + key + "_second.tsv"), l.Select(x => x.Key + "\t" + x.Value));
            return diff.Count == 0 ? $"map {key}: THE SAME as before in all {l.Count} numbers" : $"map {key}: DIFFERENT in {diff.Count} of {l.Count}: {string.Join("; ", diff.Take(14).Select(k => k + " (" + (old.TryGetValue(k, out var b) ? b : "-") + " / " + (l.TryGetValue(k, out var a) ? a : "-") + ")"))}";
        }
    }
}
