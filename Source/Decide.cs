// The benchmark's own decision which of the new parts stay on: each was switched off and on every few pictures within the same run (ByTurns), in a large colony and in a large fight,
// and compared with the game's own answers in runs of their own. A part stays if it saved time and gave no wrong answer; otherwise it is left out from then on (setting partsOff).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Verse;

namespace GoneToPlaid
{
    public static class Decide
    {
        sealed class One { public long parts; public string where; public double tick, tickErr, rest, restErr, perPicture; public long pictures; public double Picture => tick * perPicture + rest; public double Err => Math.Sqrt(tickErr * perPicture * tickErr * perPicture + restErr * restErr); }
        static readonly List<One> all = new List<One>(); static readonly Dictionary<long, (long compared, long wrong)> right = new Dictionary<long, (long, long)>(); public static string Where = "";
        public static void Clear() { all.Clear(); right.Clear(); }
        internal static void Add(long parts, double tick, double tickErr, double rest, double restErr, double perPicture, long pictures) { if (!double.IsNaN(tick) && !double.IsNaN(rest)) all.Add(new One { parts = parts, where = Where, tick = tick, tickErr = tickErr, rest = rest, restErr = restErr, perPicture = perPicture, pictures = pictures }); }
        // before the counters go back to zero
        internal static void Collect() { foreach (var (part, compared, wrong) in SmallNews.Compared()) { right.TryGetValue(part, out var r); right[part] = (r.compared + compared, r.wrong + wrong); } }

        public static string Settle(bool keep)
        {
            Collect(); long off = 0; var sb = new StringBuilder("WHICH NEW PARTS STAY ON (time saved per picture, with its ticks; minus is faster)\n");
            foreach (var g in all.GroupBy(x => x.parts))
            {
                double sum = g.Sum(x => x.Picture); bool worse = g.Any(x => x.Picture > x.Err && x.Picture > 0.02), stays = sum < 0 && !worse; if (!stays) off |= g.Key;
                sb.AppendLine($"  {Benchmark.PartsCompare.Names(g.Key)}: {(stays ? "stays on" : "left out")}; " + string.Join("; ", g.Select(x => $"{x.where} {x.Picture:+0.00;-0.00} ms give or take {x.Err:0.00} (a tick {x.tick * 1000:+0;-0} µs, the rest of a picture {x.rest:+0.00;-0.00} ms; {x.pictures:N0} pictures, {x.perPicture:0.0} ticks each)")));
            }
            if (all.Count == 0) sb.AppendLine("  nothing was measured: everything stays as it is");
            foreach (var r in right.Where(r => r.Value.compared > 0)) { sb.AppendLine($"  compared with the game: {Benchmark.PartsCompare.Names(r.Key)} {r.Value.compared:N0} times, wrong {r.Value.wrong:N0}{(r.Value.wrong > 0 ? " -> left out" : "")}"); if (r.Value.wrong > 0) off |= r.Key; }
            if (keep) { var s = PlaidMod.Settings; s.partsOff = off; MapWork.Parts = MapWork.Usual; try { PlaidMod.Instance.WriteSettings(); } catch { } }
            sb.AppendLine(off == 0 ? "  Everything stays on." : "  Left out from now on: " + Benchmark.PartsCompare.Names(off)); return sb.ToString();
        }
    }
}
