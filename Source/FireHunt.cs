using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace GoneToPlaid.Benchmark
{
    // Which part of the mod makes more people die in a burning colony than in the unmodified game? The same short test again and again (a line with hunt=1 in the
    // queue). First with everything in; if it is still bad, with all parts out; then half of the suspects out, and so on. Parts that made no
    // difference stay out, so a second cause can't hide the first. What is known so far is in hunt.txt in the folder of the run.
    public static class FireHunt
    {
        // Deaths up to day 0.27 of the same colony, attacked and with nobody drafted: 3, 4 and 9 in the unmodified game, 30, 37 and 60 with the mod.
        // (The number of fires is no good for this: 179 to 786 without the mod, 857 to 922 with it.) One run says little, so every step is
        // done twice, and a third time when the two together are too close to the line.
        public const double Calm = 18;
        sealed class Known { public string stage = "all"; public long suspects, gone, trying; public int again; public double before; public string end = ""; }
        static string At(string dir) => Path.Combine(dir, "hunt.txt");
        static Known Read(string dir)
        {
            var k = new Known(); if (!File.Exists(At(dir))) return k; string last = File.ReadLines(At(dir)).LastOrDefault(l => l.StartsWith("=")); if (last == null) return k; var p = last.Substring(1).Split('|');
            k.stage = p[0]; k.suspects = long.Parse(p[1]); k.gone = long.Parse(p[2]); k.trying = long.Parse(p[3]); k.again = int.Parse(p[4]); k.before = double.Parse(p[5], CultureInfo.InvariantCulture); k.end = p[6]; return k;
        }
        static void Write(string dir, Known k, string say) => File.AppendAllText(At(dir), $"{say}\n={k.stage}|{k.suspects}|{k.gone}|{k.trying}|{k.again}|{k.before.ToString(CultureInfo.InvariantCulture)}|{k.end}\n");
        static string Names(long parts) => parts == 0 ? "none" : string.Join(", ", MapWork.Names.Where((_, i) => (parts >> i & 1) != 0));

        // the parts the next test runs with; false: nothing left to find out
        public static bool Next(string dir, long usual, out long parts)
        {
            var k = Read(dir); parts = usual; if (k.stage == "done") return false; parts = usual & ~k.trying; return true;
        }
        public static double Deaths(string colonyTsv)
        {
            if (!File.Exists(colonyTsv)) return -1; var l = File.ReadAllLines(colonyTsv); if (l.Length < 2) return -1; var head = l[0].Split('\t').ToList(); int d = head.IndexOf("day"), f = head.IndexOf("deaths"); if (d < 0 || f < 0) return -1;
            foreach (var s in l.Skip(1)) { var p = s.Split('\t'); if (p.Length > f && double.TryParse(p[d], NumberStyles.Any, CultureInfo.InvariantCulture, out double day) && day >= 0.2699 && double.TryParse(p[f], NumberStyles.Any, CultureInfo.InvariantCulture, out double n)) return n; } return -1;
        }
        public static string Result(string dir, long usual, double deaths)
        {
            var k = Read(dir); if (k.stage == "done") return "nothing left to find out"; string what = $"{k.stage}, without: {Names(k.trying)}: {deaths:0} deaths"; if (deaths < 0) { Write(dir, k, what + " (the test didn't get that far, it is done again)"); return what; }
            k.before += deaths; k.again++; double mean = k.before / k.again; if (k.again < 2 || k.again == 2 && mean > Calm * 0.65 && mean < Calm * 1.5) { Write(dir, k, what + (k.again < 2 ? " (first of two)" : $", {mean:0.0} on average (too close, a third time)")); return what; }
            bool calm = mean < Calm; what += $", {mean:0.0} on average of {k.again}" + (calm ? " - like the unmodified game" : " - as bad as with the mod"); k.again = 0; k.before = 0;
            switch (k.stage)
            {
                case "all": if (calm) { k.stage = "done"; k.end = "cured"; } else { k.stage = "none"; k.trying = usual; k.suspects = usual; } break;
                case "none": if (!calm) { k.stage = "done"; k.end = "not one of the parts"; } else { k.stage = "half"; k.trying = Half(k.suspects); } break;
                case "half":
                    if (calm) k.suspects &= k.trying & ~k.gone; else { k.gone |= k.trying; k.suspects &= ~k.trying; }
                    if (Count(k.suspects) <= 1) { k.stage = "alone"; k.trying = k.suspects; } else k.trying = k.gone | Half(k.suspects); break;
                case "alone": k.stage = "done"; k.end = Names(k.suspects).Replace('|', '/') + (calm ? " (out alone, it is calm)" : $" (out alone it is still bad: more than one cause; also out while searching: {Names(k.gone)})"); break;
            }
            if (k.stage == "done") what += ". FOUND: " + k.end; Write(dir, k, what); return what;
        }
        static int Count(long p) => System.Numerics.BitOperations.PopCount((ulong)p);
        static long Half(long p) { long h = 0; int n = (Count(p) + 1) / 2; for (int i = 0; i < 63 && n > 0; i++) if ((p >> i & 1) != 0) { h |= 1L << i; n--; } return h; }
    }
}
