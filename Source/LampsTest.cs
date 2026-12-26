using System; using System.Collections.Generic; using System.Diagnostics; using System.Globalization; using System.Linq; using System.Text; using RimWorld; using UnityEngine; using Verse;

namespace GoneToPlaid.Benchmark
{
    // night play ... lamps=100,5000,20000  burn=120: puts so many burning torches on the map (one after the other: 100, then up to 5,000 ...) and measures what it costs to bring the light up to date after one torch or one wall
    // has come or gone, with the templates and without them; and whether both ways give the same light. burn: then a square of this many tiles is set on fire.
    static class LampsTest
    {
        public static string Run(Map m, string counts, int burn, string path)
        {
            var sb = new StringBuilder("lamps\ttemplates\tone on, ms\tone off, ms\twall, ms\twhole map, ms\n"); var r = new System.Random(12); var torch = DefDatabase<ThingDef>.GetNamed("TorchLamp"); var g = m.glowGrid; var on = new List<Thing>(); bool usual = Templates.On; string says = ""; int w = m.Size.x, h = m.Size.z;
            Thing Put() { for (int t = 0; t < 400; t++) { var c = new IntVec3(r.Next(5, w - 5), 0, r.Next(5, h - 5)); if (!c.Standable(m) || c.GetEdifice(m) != null || c.GetTerrain(m).passability == Traversability.Impassable || !c.GetTerrain(m).affordances.Contains(TerrainAffordanceDefOf.Light)) continue; var x = ThingMaker.MakeThing(torch); GenSpawn.Spawn(x, c, m, WipeMode.Vanish); x.TryGetComp<CompRefuelable>()?.Refuel(10f); on.Add(x); return x; } return null; }
            double Ms(Action a) { long t = Stopwatch.GetTimestamp(); a(); return (Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency; } double Mid(List<double> l) { l.Sort(); return l.Count == 0 ? -1 : l[l.Count / 2]; } void Light() => g.GlowGridUpdate_First();
            foreach (var s in counts.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(s, out int n)) continue; var sw = Stopwatch.StartNew(); while (on.Count < n && Put() != null) { } double putting = sw.Elapsed.TotalSeconds; Light(); foreach (bool t in Optimizations.Applied ? new[] { true, false } : new[] { false })
                {
                    if (Optimizations.Applied) Templates.Force(t); g.hasRunInitially = false; g.anyDirtyCell = true; double whole = Ms(Light); Light(); List<double> a = new(), b = new(), c = new(); for (int k = 0; k < 24; k++) { var x = Put(); if (x == null) break; a.Add(Ms(Light)); on.Remove(x); x.Destroy(); b.Add(Ms(Light)); var by = on[r.Next(on.Count)].Position + new IntVec3(1, 0, 1); if (by.InBounds(m) && by.GetEdifice(m) == null && by.Standable(m)) { var wall = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog), by, m, WipeMode.Vanish); double q = Ms(Light); wall.Destroy(); q += Ms(Light); c.Add(q / 2); } }
                    sb.AppendLine(string.Join("\t", new[] { on.Count.ToString("N0"), Optimizations.Applied ? t ? "yes" : "no" : "base game", Mid(a).ToString("0.000"), Mid(b).ToString("0.000"), Mid(c).ToString("0.000"), whole.ToString("0.0") })); says += $"{on.Count:N0} lamps{(Optimizations.Applied ? t ? "" : " without templates" : " base game")}: {Mid(a):0.00} ms for one more; ";
                }
                if (Optimizations.Applied) { Templates.Force(true); var x1 = Put(); Light(); var one = g.accumulatedGlow.ToArray(); var two = g.accumulatedGlowNoCavePlants.ToArray(); Templates.Force(false); g.hasRunInitially = false; g.anyDirtyCell = true; Light(); int bad = 0; for (int i = 0; i < one.Length; i++) { var p = g.accumulatedGlow[i]; var q = g.accumulatedGlowNoCavePlants[i]; if (p.r != one[i].r || p.g != one[i].g || p.b != one[i].b || p.a != one[i].a || q.r != two[i].r || q.g != two[i].g || q.b != two[i].b || q.a != two[i].a) bad++; } sb.AppendLine($"# {on.Count:N0} lamps: {one.Length:N0} tiles compared between both ways, {bad:N0} different; putting them down took {putting:0.0} s"); says += $"{bad:N0} tiles different; "; }
            }
            if (Optimizations.Applied) Templates.Force(usual); int lit = 0; if (burn > 0) { var mid = m.Center; foreach (var c in CellRect.CenteredOn(mid, burn / 2).ClipInsideMap(m)) if (FireUtility.TryStartFireIn(c, m, 1f, null, null)) lit++; sb.AppendLine($"# {lit:N0} fires lit in a square of {burn} x {burn}"); says += $"{lit:N0} fires lit; "; } Night.Write(path, sb.ToString()); return says;
        }
    }
}
