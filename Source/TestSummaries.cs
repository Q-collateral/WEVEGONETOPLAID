using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace GoneToPlaid.Benchmark
{
    // When a test ends, everything it left is summed up (TestArchive) in the folder "summaries" beside the recordings: at once for the test itself, and at the end of a night run for the
    // whole run and all tests together. Benchmarks and starts of the game that aren't in there yet are added from their long reports.
    public static class TestSummaries
    {
        public static string To => Path.Combine(Recorder.Folder(), "summaries"); static readonly object L = new object();
        // the test that has just ended: its folder is in running.txt, how it went in the last line of results.tsv
        internal static void Test(string run)
        {
            try
            {
                string f = Path.Combine(Night.Root, "running.txt"); if (run == "" || !File.Exists(f)) return; var r = File.ReadAllLines(f); if (r.Length < 2 || !Directory.Exists(r[1])) return; string line = r[0], dir = r[1]; string[] c = null; string res = Path.Combine(run, "results.tsv"); if (File.Exists(res)) c = File.ReadAllLines(res).Reverse().Select(l => l.Split('\t')).FirstOrDefault(x => x.Length >= 3 && x[2] == line);
                lock (L) { var e = TestArchive.Folder(dir, Path.GetFileName(run), Path.GetFileName(dir), To, line, c == null ? "" : c[1] + (c.Length > 3 && c[3] != "" ? ": " + c[3] : ""), c == null ? "" : string.Join("; ", c.Skip(4).Where(x => x != "")), null, DateTime.Now.ToString("yyyy-MM-dd HH:mm")); TestArchive.Index(To, new[] { e }); }
            }
            catch (Exception e) { Night.Note("no summary of this test: " + e.Message); }
        }
        internal static void Run(string run) { try { lock (L) { TestArchive.Index(To, TestArchive.Night(run, To)); Reports(); TestArchive.Together(To); } Night.Note("summaries of all tests: " + To); } catch (Exception e) { Night.Note("no summaries: " + e.Message); } }
        // parts of the long reports that have no page yet
        static void Reports()
        {
            var known = new HashSet<string>(); string index = Path.Combine(To, "INDEX.tsv"); if (File.Exists(index)) foreach (var l in File.ReadLines(index).Skip(1)) { var c = l.Split('\t'); if (c.Length > 5) known.Add(c[3] + c[5]); } var more = new List<TestArchive.Entry>(); foreach (var (kind, run, file) in new[] { ("benchmark", "Benchmarks", "BenchmarkReport.txt"), ("start", "Starts of the game", "StartupReport.txt") }) { string f = Path.Combine(Bench.Folder, file); if (!File.Exists(f)) continue; int no = 0; foreach (var (title, text) in TestArchive.Parts(File.ReadAllText(f).Replace("\r\n", "\n"))) { no++; if (known.Add(kind + title.Replace('\t', ' '))) more.Add(TestArchive.Part(title, text, run, kind, To, f, no)); } } TestArchive.Index(To, more);
        }
        // after a benchmark that wasn't part of a night run
        internal static void AfterBenchmark() { if (Night.Active) return; try { lock (L) { Reports(); TestArchive.Together(To); } } catch (Exception e) { Verse.Log.Warning("[Gone to Plaid] No summary of this benchmark: " + e.Message); } }
    }
}
