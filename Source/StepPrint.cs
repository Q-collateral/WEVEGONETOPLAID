using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Does the same seed give the same map? After every step of making a map, what is there is put into a few numbers: the ground, the roofs, the grids
    // the steps hand on, and the things of each kind with their places. The first map with a key is written down, the next ones are held against it, and the
    // first step where they part is named, with the kinds of things it is about.
    public static class StepPrint
    {
        static string key; static readonly List<string> rows = new List<string>();
        public static bool On => key != null;
        public static void Begin(string k) { key = k; rows.Clear(); try { Row("before the map: the game's counters", string.Join(",", typeof(UniqueIDsManager).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Where(f => f.FieldType == typeof(int)).Select(f => f.GetValue(Find.UniqueIDsManager)))); } catch { } }
        static void Row(string step, string what) => rows.Add(rows.Count + " " + step + "\t" + what);
        static ulong Mix(ulong a, long x) { unchecked { a = (a ^ (ulong)x) * 1099511628211UL; return a ^ a >> 29; } }
        public static void After(string step, Map m)
        {
            if (key == null || m == null) return; try
            {
                int n = m.cellIndices.NumGridCells; ulong ground = 3, roof = 3, high = 3, soil = 3, caves = 3; var e = MapGenerator.Elevation; var f = MapGenerator.Fertility; var c = MapGenerator.Caves; var idx = m.cellIndices;
                for (int i = 0; i < n; i++) { var p = idx.IndexToCell(i); ground = Mix(ground, m.terrainGrid.TerrainAt(i)?.shortHash ?? 0); roof = Mix(roof, m.roofGrid.RoofAt(i)?.shortHash ?? 0); high = Mix(high, BitConverter.SingleToInt32Bits(e[p])); soil = Mix(soil, BitConverter.SingleToInt32Bits(f[p])); caves = Mix(caves, BitConverter.SingleToInt32Bits(c[p])); }
                var by = new Dictionary<ThingDef, (long n, ulong h)>(); ulong ids = 3; foreach (var t in m.listerThings.AllThings) { by.TryGetValue(t.def, out var x); ulong q = Mix(Mix(Mix(17, t.Position.x), t.Position.z), t.stackCount * 31L + t.HitPoints + (t.Stuff?.shortHash ?? 0) * 977L); by[t.def] = (x.n + 1, x.h + q); ids += Mix(q, t.thingIDNumber); }
                Row(step, $"ground={ground:x},roofs={roof:x},height={high:x},soil={soil:x},caves={caves:x},numbers of things={ids:x},next number={Find.UniqueIDsManager.nextThingID}," + string.Join(",", by.OrderBy(x => x.Key.defName, StringComparer.Ordinal).Select(x => $"{x.Key.defName}={x.Value.n}:{x.Value.h:x}")));
            }
            catch (Exception ex) { Row(step, "error=" + ex.GetType().Name); }
        }
        public static string End(string dir)
        {
            if (key == null) return ""; string file = Path.Combine(dir, "steps_" + key + ".tsv"), k = key; key = null; if (!File.Exists(file)) { File.WriteAllLines(file, rows); return $"steps of {k}: written down, {rows.Count}"; }
            var old = File.ReadAllLines(file); int bad = 0; string first = ""; for (int i = 0; i < Math.Max(old.Length, rows.Count); i++)
            {
                string a = i < old.Length ? old[i] : "\t", b = i < rows.Count ? rows[i] : "\t"; if (a == b) continue; bad++; if (first != "") continue;
                var x = a.Split('\t'); var y = b.Split('\t'); var p = x[1].Split(',').ToHashSet(); var q = y[1].Split(',').ToHashSet(); var d = p.Where(s => !q.Contains(s)).Select(s => s.Split('=')[0]).Union(q.Where(s => !p.Contains(s)).Select(s => s.Split('=')[0])).ToList(); first = $"first at step {(y[0] != "" ? y[0] : x[0])}{(x[0] != y[0] ? " (another step than before)" : "")}: {string.Join(", ", d.Take(12))}{(d.Count > 12 ? $" and {d.Count - 12} more" : "")}";
            }
            File.WriteAllLines(Path.Combine(dir, "steps_" + k + "_last.tsv"), rows); return bad == 0 ? $"steps of {k}: THE SAME after all {rows.Count}" : $"steps of {k}: {bad} of {rows.Count} differ, {first}";
        }
    }
}
