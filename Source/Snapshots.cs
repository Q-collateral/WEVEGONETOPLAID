using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using RimWorld;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // The whole state of a map at one moment, in tables: every room, every fire, everybody, every kind of building and what is in store. With it,
    // whatever the game or the mod has noted about the rooms next to the same thing counted anew, so a note that wasn't kept up to date shows.
    // Nothing is asked in a way that would make the game work something out earlier than it would have by itself.
    public static class Snapshots
    {
        static string f(double x, string s = "0.##") => x.ToString(s, CultureInfo.InvariantCulture);
        static void Add(string file, string head, StringBuilder rows) { if (!File.Exists(file)) File.WriteAllText(file, head + "\n"); File.AppendAllText(file, rows.ToString()); }
        public static long taken, stale; public static string firstStale = "";
        public static void Zero() { taken = stale = 0; firstStale = ""; }

        static readonly HashSet<string> told = new HashSet<string>();
        // one table that can't be made doesn't cost the others
        static void Part(string name, Action a) { try { a(); } catch (Exception e) { if (told.Add(name)) Night.Note($"snapshot, {name}: {e.GetType().Name}: {e.Message} {e.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}"); } }

        public static void Take(Map m, string dir, int tick)
        {
            taken++; string D(string n) => Path.Combine(dir, "snap_" + n + ".tsv"); var g = m.regionGrid.regionGrid; int w = m.Size.x; var roofs = m.roofGrid.roofGrid; var idx = m.cellIndices;
            // every tile once: how many tiles and how many without a roof each region has right now
            var cells = new Dictionary<Region, (int all, int open)>(ReferenceEqualityComparer.Instance as IEqualityComparer<Region>); for (int i = 0; i < g.Length; i++) { var r = g[i]; if (r == null || !r.valid) continue; cells.TryGetValue(r, out var c); cells[r] = (c.all + 1, c.open + (roofs[i] == null ? 1 : 0)); }
            var fires = m.listerThings.ThingsOfDef(ThingDefOf.Fire); var burnt = new Dictionary<Room, (int n, float size)>(); var sb = new StringBuilder();
            Part("fires", () => { foreach (var t in fires) { var x = (Fire)t; var r = Of(g, idx, x.Position); if (r != null) { burnt.TryGetValue(r, out var b); burnt[r] = (b.n + 1, b.size + x.fireSize); } sb.Append($"{tick}\t{x.thingIDNumber}\t{x.Position.x}\t{x.Position.z}\t{f(x.fireSize)}\t{x.TicksSinceSpawn}\t{x.parent?.ThingID}\t{x.instigator?.def.defName}\t{(r == null ? "" : r.ID.ToString())}\t{(r == null ? "" : f(r.Temperature, "0"))}\t{(roofs[idx.CellToIndex(x.Position)] == null ? 0 : 1)}\n"); }
            Add(D("fires"), "tick\tid\tx\tz\tsize\tage_ticks\ton\tset_by\troom\troom_temp\troofed", sb); }); sb.Clear();
            var inRoom = new Dictionary<Room, int>(); foreach (var p in m.mapPawns.AllPawnsSpawned) { var r = Of(g, idx, p.Position); if (r != null) { inRoom.TryGetValue(r, out int n); inRoom[r] = n + 1; } }

            var bad = new StringBuilder(); void Stale(string what, Room r, string noted, string real) { stale++; string s = $"{what}, room {r.ID}: noted {noted}, really {real}"; if (firstStale == "") firstStale = $"tick {tick}: {s}"; bad.Append($"{tick}\t{what}\t{r.ID}\t{noted}\t{real}\n"); }
            Part("rooms", () => { foreach (var r in m.regionGrid.AllRooms)
            {
                if (r == null || r.districts.Count == 0) continue; int all = 0, open = 0, regions = 0; bool edge = false, whole = true;
                foreach (var d in r.districts)
                {
                    int dOpen = 0, dAll = 0; edge |= d.numRegionsTouchingMapEdge > 0; foreach (var q in d.regions) { regions++; if (!cells.TryGetValue(q, out var c)) { whole = false; continue; } dAll += c.all; dOpen += c.open; if (OpenRoofNumbers.Kept(q, out int k) && k != c.open) Stale("tiles without a roof, kept by the mod for a region", r, k.ToString(), c.open.ToString()); }
                    if (d.cachedOpenRoofCount != -1 && d.cachedOpenRoofState == null && d.cachedOpenRoofCount != dOpen) Stale("tiles without a roof, district", r, d.cachedOpenRoofCount.ToString(), dOpen.ToString()); all += dAll; open += dOpen;
                }
                if (!whole) continue; bool outside = edge || open >= (int)Math.Ceiling(all * 0.25f); var t = r.tempTracker; if (r.cachedCellCount != -1 && r.cachedCellCount != all) Stale("tiles", r, r.cachedCellCount.ToString(), all.ToString());
                if (r.cachedOpenRoofCount != -1 && r.cachedOpenRoofCount != open) Stale("tiles without a roof, room", r, r.cachedOpenRoofCount.ToString(), open.ToString()); if (!edge && r.cachedOpenRoofCount != -1 && r.cachedOpenRoofCount >= (int)Math.Ceiling(all * 0.25f) != outside) Stale("counts as outdoors", r, (!outside).ToString(), outside.ToString());
                if (t != null && !outside && Math.Abs(t.noRoofCoverage - open / (float)all) > 0.002f) Stale("share without a roof, for the heat", r, f(t.noRoofCoverage, "0.000"), f(open / (float)all, "0.000"));
                burnt.TryGetValue(r, out var b); inRoom.TryGetValue(r, out int people); if (all == 1 && b.n == 0 && people == 0 && Math.Abs(r.Temperature - m.mapTemperature.OutdoorTemp) < 15) continue;     // (doors and single tiles with nothing going on)
                sb.Append($"{tick}\t{r.ID}\t{all}\t{open}\t{regions}\t{(edge ? 1 : 0)}\t{(outside ? 1 : 0)}\t{f(r.Temperature, "0.#")}\t{f(m.mapTemperature.OutdoorTemp, "0.#")}\t{(t == null ? "" : f(t.noRoofCoverage, "0.###"))}\t{t?.equalizeCells.Count}\t{b.n}\t{f(b.size)}\t{people}\t{r.role?.defName}\t{(r.statsAndRoleDirty ? 1 : 0)}\n");
            }
            Add(D("rooms"), "tick\troom\ttiles\twithout_roof\tregions\tat_the_edge\toutdoors\ttemp\toutside_temp\tshare_open\twall_places\tfires\tfire_size\tpeople\trole\tto_be_looked_at", sb); }); sb.Clear(); if (bad.Length > 0) Add(D("STALE"), "tick\twhat\troom\tnoted\treally", bad);

            Part("everybody", () => { foreach (var p in m.mapPawns.AllPawnsSpawned) { if (!p.RaceProps.Humanlike && !p.RaceProps.IsMechanoid && !p.HostileTo(Faction.OfPlayer) && p.Faction != Faction.OfPlayer) continue; var j = p.CurJob; sb.Append($"{tick}\t{p.ThingID}\t{p.kindDef.defName}\t{p.Faction?.def.defName}\t{(p.HostileTo(Faction.OfPlayer) ? 1 : 0)}\t{p.Position.x}\t{p.Position.z}\t{j?.def.defName}\t{(j != null && j.targetA.HasThing ? j.targetA.Thing.ThingID : "")}\t{(p.Drafted ? 1 : 0)}\t{(p.Downed ? 1 : 0)}\t{p.MentalStateDef?.defName}\t{f(p.health.summaryHealth.SummaryHealthPercent)}\t{p.equipment?.Primary?.def.defName}\t{(p.HasAttachment(ThingDefOf.Fire) ? 1 : 0)}\n"); }
            Add(D("everybody"), "tick\tid\tkind\tfaction\tenemy\tx\tz\tjob\ttarget\tdrafted\tdown\tmental_state\thealth\tweapon\ton_fire", sb); }); sb.Clear();
            Part("buildings", () => { var kinds = new Dictionary<ThingDef, (int n, long hp, long max)>(); foreach (var t in m.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial)) { kinds.TryGetValue(t.def, out var x); kinds[t.def] = (x.n + 1, x.hp + t.HitPoints, x.max + t.MaxHitPoints); }
            foreach (var x in kinds.OrderByDescending(x => x.Value.n)) sb.Append($"{tick}\t{x.Key.defName}\t{x.Value.n}\t{x.Value.hp}\t{x.Value.max}\n"); Add(D("buildings"), "tick\tkind\tnumber\thitpoints\tof", sb); }); sb.Clear();
            Part("store", () => { foreach (var x in m.resourceCounter.AllCountedAmounts.Where(x => x.Value > 0)) sb.Append($"{tick}\t{x.Key.defName}\t{x.Value}\n"); Add(D("in_store"), "tick\tkind\tnumber", sb); }); sb.Clear();
            Part("map", () => { int roofed = 0; foreach (var r in roofs) if (r != null) roofed++; var c0 = GC.GetGCMemoryInfo(); sb.Append($"{tick}\t{roofed}\t{m.listerThings.AllThings.Count}\t{m.mapPawns.AllPawnsSpawnedCount}\t{fires.Count}\t{f(m.weatherManager.RainRate)}\t{m.weatherManager.curWeather.defName}\t{f(m.fireWatcher.FireDanger)}\t{c0.HeapSizeBytes >> 20}\t{c0.TotalCommittedBytes >> 20}\t{stale}\n"); Add(D("map"), "tick\troofed_tiles\tthings\tpawns\tfires\train\tweather\tfire_danger\theap_MB\tcommitted_MB\tstale_so_far", sb); });
        }
        static Room Of(Region[] g, CellIndices idx, IntVec3 c) { var r = g[idx.CellToIndex(c)]; return r == null || !r.valid ? null : r.District?.Room; }
    }
}
