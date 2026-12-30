using System;
using System.IO;
using Verse;

namespace GoneToPlaid
{
    // Single searches of this mod that take so long that a picture is late: a line each in SlowSteps.txt, beside the other reports, at most 300 in one start. For finding out what is still slow on very large maps.
    public static class SlowSteps
    {
        static int lines; static bool failed; static readonly object gate = new object(); public static string PathOf => Path.Combine(Benchmark.Bench.Folder, "SlowSteps.txt");
        public static void Note(string what)
        {
            if (failed || lines >= 300 || Current.ProgramState != ProgramState.Playing) return; try { lock (gate) { var p = PathOf; if (lines++ == 0 && File.Exists(p) && new FileInfo(p).Length > 500000) File.Delete(p); File.AppendAllText(p, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {what}{Environment.NewLine}"); } } catch { failed = true; }
        }
    }
}
