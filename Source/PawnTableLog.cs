using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;

namespace GoneToPlaid.Benchmark
{
    // What the pawn table test was doing, line by line, handed to Windows at once: if the game crashes, everything up to
    // the last step is still in the file (PawnTableLog.txt, beside the benchmark report).
    public static class PawnTableLog
    {
        static FileStream file; static readonly object gate = new object(); static int caught; static bool hooked; static readonly Stopwatch clock = new Stopwatch();
        [ThreadStatic] static bool inside;
        public static string FilePath => Path.Combine(Bench.Folder, "PawnTableLog.txt");

        public static bool Quiet;     // while checks are put in: errors thrown and caught on purpose there aren't noted
        public static void Open(string what)
        {
            if (file != null) { Line("================ GOES ON: " + what); return; }
            try
            {
                Directory.CreateDirectory(Bench.Folder);
                string before = "";
                if (File.Exists(FilePath))
                {
                    var old = File.ReadAllLines(FilePath); string last = old.Length > 0 ? old[old.Length - 1] : "";
                    if (last.Length > 0 && !last.Contains("RUN ENDED")) before = "THE RUN BEFORE THIS ONE DID NOT END NORMALLY; its last step: " + (File.Exists(LastPath) ? File.ReadAllText(LastPath).Trim() : "?") + "; last line here: " + last;
                    if (new FileInfo(FilePath).Length > 200L << 20) File.Move(FilePath, FilePath + ".old", true);
                }
                file = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 1);
                PawnTableLog.last?.Dispose(); PawnTableLog.last = new FileStream(LastPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 1);
                caught = 0; clock.Restart();
                if (before.Length > 0) Line(before);
                Line("================ RUN STARTED " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + ": " + what + "; process " + System.Environment.ProcessId);
                if (!hooked) { hooked = true; AppDomain.CurrentDomain.UnhandledException += Unhandled; AppDomain.CurrentDomain.FirstChanceException += First; AppDomain.CurrentDomain.ProcessExit += Exit; }
            }
            catch (Exception e) { Verse.Log.Warning("[Gone to Plaid] pawn table log: " + e.Message); }
        }
        public static void Line(string s)
        {
            var f = file; if (f == null) return;
            try { var b = Encoding.UTF8.GetBytes(clock.Elapsed.TotalSeconds.ToString("0.000") + " " + s + "\n"); lock (gate) { f.Write(b, 0, b.Length); f.Flush(false); } } catch { }
        }
        // the step being done now, in one small file written over each time: after a crash it says where the game was
        static FileStream last; static readonly byte[] slot = new byte[400];
        public static string LastPath => Path.Combine(Bench.Folder, "PawnTableLastStep.txt");
        public static void Step(string s)
        {
            var f = last; if (f == null) return;
            try { lock (gate) { Array.Fill(slot, (byte)' '); string t = clock.Elapsed.TotalSeconds.ToString("0.000") + " " + s; if (t.Length > 390) t = t.Substring(0, 390); Encoding.ASCII.GetBytes(t, 0, t.Length, slot, 0); slot[slot.Length - 1] = (byte)'\n'; f.Position = 0; f.Write(slot, 0, slot.Length); f.Flush(false); } } catch { }
        }
        public static void Close(string why) { if (file == null) return; Line("RUN ENDED: " + why); lock (gate) { file?.Dispose(); file = null; last?.Dispose(); last = null; } }

        static void Unhandled(object o, UnhandledExceptionEventArgs e) => Line("THE GAME IS GOING DOWN, unhandled: " + e.ExceptionObject);
        static void Exit(object o, EventArgs e) { if (file != null) Line("the game's process ends while the test runs"); }
        // every error thrown while the test runs, also those somebody catches (the first 200)
        static void First(object o, FirstChanceExceptionEventArgs e)
        {
            if (file == null || Quiet || inside || caught >= 200) return;
            inside = true;
            try { caught++; Line("error thrown: " + e.Exception.GetType().FullName + ": " + e.Exception.Message + "\n" + new StackTrace(1, false)); } catch { } finally { inside = false; }
        }
    }
}
