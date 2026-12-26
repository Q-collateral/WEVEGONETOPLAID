// The long unattended run: tests of the queue that each leave the game afterwards, so every test starts from clean memory. A small file outside the game (night-run.cmd) starts it again.
// Everything is written down while it happens, so a crash loses nothing: the next start sees which test didn't come to its end, notes it, and goes on with the next line of the queue.
// A thread of its own watches the memory and whether the game still draws pictures: over the limit, or standing still for too long, the test is ended from there.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using GoneToPlaid.Benchmark;

namespace GoneToPlaid
{
    public static class Night
    {
        public static string Root => Path.Combine(Recorder.Folder(), "night"); public static string Dir = ""; public static bool Active, Kept, Quitting; public static string Net = ""; static string lastLine = "";
        static string F(string n) => Path.Combine(Root, n); static readonly object L = new object(); static readonly DateTime started = DateTime.Now;
        public static string N(double x, string f = "0.###") => x.ToString(f, CultureInfo.InvariantCulture);
        public static void Note(string s) { if (Dir == "") return; try { lock (L) File.AppendAllText(Path.Combine(Dir, "night.log"), $"{DateTime.Now:MM-dd HH:mm:ss}  {s}\n"); } catch { } }
        public static void Write(string file, string text) { try { Directory.CreateDirectory(Path.GetDirectoryName(file)); lock (L) File.AppendAllText(file, text); } catch (Exception e) { Note("couldn't write " + Path.GetFileName(file) + ": " + e.Message); } }

        // ---------------- starting: from the mod's constructor ----------------
        internal static void Begin()
        {
            if (!BenchQueue.Asked) return; string cur = F("current.txt"); if (!File.Exists(cur)) return; Dir = Path.Combine(Root, File.ReadAllText(cur).Trim()); Directory.CreateDirectory(Dir); Active = true;
            try { var k = F("keeper.txt"); if (File.Exists(k) && (DateTime.Now - File.GetLastWriteTime(k)).TotalMinutes < 10) { Kept = true; File.Delete(k); } } catch { }
            string run = F("running.txt"); if (File.Exists(run))
            {
                var r = File.ReadAllLines(run); string why = File.Exists(F("reason.txt")) ? File.ReadAllText(F("reason.txt")).Trim() : "the game ended by itself (a crash)"; string folder = r.Length > 1 ? r[1] : Dir;
                Note("NOT FINISHED: " + r[0] + ": " + why); Write(Path.Combine(Dir, "results.tsv"), $"{DateTime.Now:MM-dd HH:mm}\tnot finished\t{r[0]}\t{why}\n"); try { File.Delete(run); File.Delete(F("reason.txt")); } catch { } CopyLog(folder);
            }
            try { foreach (var f in TestSaves.DeleteLeft("Plaid Night - ")) Note("deleted the save of a test: " + f); } catch (Exception e) { Note("old test saves: " + e.Message); }
            // the log of the start before this one, whatever it was
            try { string prev = Path.Combine(Application.persistentDataPath, "Logs", "Player-prev.log"); if (File.Exists(prev)) { string to = Path.Combine(Dir, "logs"); Directory.CreateDirectory(to); Copy(prev, Path.Combine(to, $"until_{DateTime.Now:MMdd-HHmmss}.log")); } } catch { }
            if (File.Exists(F("mods_failed.txt"))) { Note("The start with all mods failed; the normal mod list is back. " + File.ReadAllText(F("mods_failed.txt"))); try { File.Move(F("mods_failed.txt"), Path.Combine(Dir, "mods_failed.txt"), true); } catch { } }
            try { var set = Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(Tells).OrderBy(k => k).Select(k => k + "=" + Environment.GetEnvironmentVariable(k)).ToList(); var gc = GC.GetConfigurationVariables(); Net = $"{(System.Runtime.GCSettings.IsServerGC ? "server" : "workstation")} clean-up, {(gc.TryGetValue("HeapCount", out var hc) ? hc : "?")} heaps, young objects up to {(gc.TryGetValue("GCGen0MaxBudget", out var gb0) ? Convert.ToInt64(gb0) >> 20 : 0):N0} MB{(set.Count > 0 ? "; given from outside: " + string.Join(", ", set.Select(x => x.Length > 90 ? x.Substring(0, 90) + "..." : x)) : "")}"; Note(".NET: " + Net); } catch (Exception e) { Note(".NET: " + e.Message); }
            Note($"start: {LoadedModManager.RunningModsListForReading.Count} mods{(Kept ? "" : ", without the restart file")}"); Guard.Begin("starting the game", 50, 30 * 60);
        }
        // A log names the folders of the PC and with them the name of the Windows account. In the copies it says %USERPROFILE% instead.
        static void Copy(string from, string to)
        {
            string home = ""; try { home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); } catch { } if (home.Length < 4) { File.Copy(from, to, true); return; } string other = home.Replace('\\', '/');
            using var r = new StreamReader(from); using var w = new StreamWriter(to, false); for (string l; (l = r.ReadLine()) != null;) w.WriteLine(l.Replace(home, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase).Replace(other, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase));
        }
        // settings of .NET that change how fast something is; anything else that is set on the PC isn't written down
        static bool Tells(string name) => name.StartsWith("DOTNET_GC", StringComparison.OrdinalIgnoreCase) || name.StartsWith("DOTNET_Tiered", StringComparison.OrdinalIgnoreCase) || name.StartsWith("DOTNET_TC_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("DOTNET_ReadyToRun", StringComparison.OrdinalIgnoreCase) || name.StartsWith("DOTNET_Enable", StringComparison.OrdinalIgnoreCase);
        static void CopyLog(string folder) { try { string logs = Path.Combine(Application.persistentDataPath, "Logs", "Player-prev.log"); if (File.Exists(logs)) { Directory.CreateDirectory(folder); Copy(logs, Path.Combine(folder, "Player.log")); } } catch (Exception e) { Note("log not copied: " + e.Message); } }
        // the main menu is there: what the script looks for, and the time the start took
        static bool menu; internal static void AtMenu(double seconds)
        {
            if (!Active || menu) return; menu = true; Guard.End(); try { File.WriteAllText(F("menu.txt"), DateTime.Now.ToString()); } catch { }
            Note($"main menu after {N(seconds, "0.0")} s; {PeakMemory.Now().committed:N0} MB; errors so far in the log: {Errors()}"); Write(Path.Combine(Dir, "starts.tsv"), $"{DateTime.Now:MM-dd HH:mm:ss}\t{LoadedModManager.RunningModsListForReading.Count}\t{N(seconds, "0.00")}\t{N(PeakMemory.Now().committed, "0")}\t{Errors()}\t{(Optimizations.Applied ? "fixes on" : "fixes off")}\t{WarmCode.ready}\t{N(WarmCode.seconds, "0.00")}\n");
        }
        static int Errors() { try { return Log.Messages.Count(m => m.type == LogMessageType.Error); } catch { return -1; } }

        // ---------------- the queue ----------------
        public static Dictionary<string, string> Args(string line) { var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); foreach (var w in line.Split(' ', StringSplitOptions.RemoveEmptyEntries)) { int i = w.IndexOf('='); if (i > 0) d[w.Substring(0, i)] = w.Substring(i + 1); } return d; }
        // true: something was started, or the game is about to close; the rest of the queue waits
        internal static bool Command(string line)
        {
            var w = line.Split(' ', StringSplitOptions.RemoveEmptyEntries); string what = w.Length > 1 ? w[1].ToLowerInvariant() : ""; var a = Args(line); lastLine = line;
            if (what == "start")
            {
                // the run goes ahead however the game was started: between tests it starts itself anew. Only after a crash does it need the file outside
                // the game (START NIGHT RUN) or somebody who opens it again, and then it goes on where it was. It never waits for an answer: nobody may be there.
                Directory.CreateDirectory(Root); string stamp = DateTime.Now.ToString("yyyy-MM-dd_HHmm"); File.WriteAllText(F("current.txt"), stamp); Dir = Path.Combine(Root, stamp); Directory.CreateDirectory(Dir); Active = true; if (a.TryGetValue("hours", out var hh) && double.TryParse(hh, NumberStyles.Any, CultureInfo.InvariantCulture, out double hx)) File.WriteAllText(F("until.txt"), DateTime.Now.AddHours(hx).ToString("o")); else try { File.Delete(F("until.txt")); } catch { } try { File.WriteAllText(F("free.txt"), Free().ToString()); } catch { } foreach (var f in Directory.GetFiles(Root, "group_*.txt")) try { File.Delete(f); } catch { } foreach (var f in new[] { "DONE.txt", "running.txt", "reason.txt" }) try { File.Delete(F(f)); } catch { }
                Note($"NIGHT RUN {stamp}: {Environment.ProcessorCount} threads, {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 30} GB, {RuntimeName()}, screen {Screen.width}x{Screen.height}"); menu = false; AtMenu(0); try { var k = F("keeper.txt"); if (File.Exists(k)) { Kept = true; File.Delete(k); } } catch { } return false;
            }
            if (!Active) { Log.Warning("[Gone to Plaid] Night run: \"night start\" is missing, skipped: " + line); return false; }
            if (a.TryGetValue("needs", out var need) && need == "mods" && !ModsTrial.On) { Note("skipped, all mods aren't loaded: " + line); return false; } if (a.TryGetValue("needs", out need) && need == "normal" && ModsTrial.On) { Note("skipped: " + line); return false; }
            // the end of the time that was given: what doesn't fit any more is shortened or left out (putting things back is always done)
            if (what == "play" || what == "maps" || what == "decide") { double left = MinutesLeft(); if (left < 6) { Note($"no time left ({left:0} minutes), skipped: {line}"); return false; } if (a.TryGetValue("minutes", out var mm) && double.TryParse(mm, NumberStyles.Any, CultureInfo.InvariantCulture, out double mx) && mx > left - 4) { a["minutes"] = N(left - 4, "0"); Note($"shortened to {a["minutes"]} minutes, the time given ends then: {line}"); } }
            // of a group of map sizes, the first (largest) one that can be made is enough
            if (a.TryGetValue("group", out var grp) && File.Exists(F($"group_{grp}.txt"))) { Note($"skipped, a larger map of this group could be made ({File.ReadAllText(F($"group_{grp}.txt"))}): {line}"); return false; }
            if (what == "fixes") { bool on = w.Length > 2 && w[2] == "on"; if (!File.Exists(F("fixes_before.txt"))) try { File.WriteAllText(F("fixes_before.txt"), PlaidMod.Settings.optimizationsOn ? "on" : "off"); } catch (Exception e) { Note("fixes: the setting from before can't be kept, so it isn't changed: " + e.Message); return false; } PlaidMod.Settings.optimizationsOn = on; try { PlaidMod.Instance.WriteSettings(); } catch { } Note("this mod's fixes from the next start: " + (on ? "ON" : "OFF")); Quit("start with the fixes " + (on ? "on" : "off")); return true; }
            if (what == "decide") { var s = PlaidMod.Settings; s.partsOff = 0; MapWork.Parts = MapWork.Usual; Note("the new parts: compared with the game, then each by turns"); Running(line, Path.Combine(Dir, "decide")); if (Bench.StartDecide()) { Guard.Begin("deciding which parts stay on", Gb(a), 15 * 60); return true; } Ended(); Note("couldn't be started"); return false; }
            if (what == "settle") { string t = Decide.Settle(true); Ended(); Guard.End(); Note(t); try { File.AppendAllText(Bench.ReportPath, t); File.Copy(Bench.ReportPath, Path.Combine(Dir, "BenchmarkReport.txt"), true); } catch { } return false; }
            if (what == "restart") { Quit("restart"); return true; }
            // settings of .NET that can only be given before the game starts (how the memory is cleaned up, how code is made): for the next start only, put in by the file outside the game
            if (what == "env") { var l = w.Skip(2).Where(x => x.StartsWith("DOTNET_") && x.Contains('=')).ToList(); try { File.WriteAllLines(F("env.txt"), l); } catch (Exception e) { Note("env: " + e.Message); return false; } Note("for the next start: " + string.Join(", ", l)); if (!Kept) Note("(the game wasn't started by the file outside: these settings have no effect)"); Quit("start with other .NET settings"); return true; }
            // the next start is recorded from its first moment, by .NET itself and by a small script outside
            if (what == "measure") { string mn = a.TryGetValue("name", out var mv) ? mv : "start"; var l = w.Skip(2).Where(x => x.StartsWith("DOTNET_") && x.Contains('=')).ToList(); try { if (l.Count > 0) File.WriteAllLines(F("env.txt"), l); File.WriteAllText(F("measure.txt"), mn); } catch (Exception e) { Note("measure: " + e.Message); return false; } Note("the next start is measured: " + mn + (l.Count > 0 ? " with " + string.Join(", ", l) : "")); Quit("a measured start"); return true; }
            if (what == "play") { Bench.StartJob(() => new NightPlay(line, a)); return true; }
            if (what == "maps") { Bench.StartJob(() => new NightMaps(line, a)); return true; }
            if (what == "mods") { if (w.Length > 2 && w[2] == "all") return ModsTrial.All(); if (w.Length > 2 && w[2] == "back") return ModsTrial.Back(); }
            if (what == "end") { Note("THE END"); TestSummaries.Run(Dir); Finish(); return true; }
            Note("not understood: " + line); return false;
        }
        static double MinutesLeft() { try { return File.Exists(F("until.txt")) ? (DateTime.Parse(File.ReadAllText(F("until.txt")), null, DateTimeStyles.RoundtripKind) - DateTime.Now).TotalMinutes : 1e6; } catch { return 1e6; } }
        internal static void MadeIt(string group, string what) { try { File.WriteAllText(F($"group_{group}.txt"), what); } catch { } }
        static long Free() { try { return new DriveInfo(Path.GetPathRoot(Root)).AvailableFreeSpace; } catch { return long.MaxValue; } }
        // recordings may take up to 900 GB in one run
        public static bool Room() { try { long f = Free(); if (f < 100L << 30) return false; return !File.Exists(F("free.txt")) || long.Parse(File.ReadAllText(F("free.txt"))) - f < 900L << 30; } catch { return true; } }
        // the benchmark's other tests inside a night run: watched and written down the same way
        static bool other; internal static void Between(string line) { if (!Active) return; if (other) { other = false; Ended(); Guard.End(); try { File.Copy(Bench.ReportPath, Path.Combine(Dir, "BenchmarkReport.txt"), true); } catch { } Note("done"); } if (line == null || line.StartsWith("night") || line.StartsWith("#")) return; other = true; Running(line, Path.Combine(Dir, "report")); Guard.Begin(line, 50, 20 * 60); }
        internal static double Gb(Dictionary<string, string> a) => a.TryGetValue("gb", out var g) && double.TryParse(g, NumberStyles.Any, CultureInfo.InvariantCulture, out double x) ? x : 50;
        static string RuntimeName() => System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
        public static void Running(string line, string folder) { try { Directory.CreateDirectory(folder); File.WriteAllText(F("running.txt"), line + "\n" + folder); try { File.Delete(F("reason.txt")); } catch { } } catch { } Note("TEST: " + line); }
        public static void Ended() { TestSummaries.Test(Dir); try { File.Delete(F("running.txt")); File.Delete(F("reason.txt")); } catch { } }
        internal static void Reason(string s) { try { File.WriteAllText(F("reason.txt"), s); } catch { } Note(s); }

        // leaves the game; the file outside starts it again. Without that file the game starts itself anew.
        public static void Quit(string why)
        {
            Quitting = true; Guard.End(); BenchQueue.Hold(); if (Recorder.Recording) Recorder.Stop(); bool more = BenchQueue.AnyPending(); Note("leaving the game (" + why + ")" + (Kept ? "" : more ? ", starting it anew from here" : ", nothing left to do"));
            if (Kept) Leave(); else if (more) { BenchQueue.AfterRestart(); GenCommandLine.Restart(); } else { Quitting = false; }
        }
        // closing can hang; after a minute and a half it is ended the hard way
        static void Leave() { new Thread(() => { Thread.Sleep(90000); Note("closing took too long, ended"); try { Process.GetCurrentProcess().Kill(); } catch { } }) { IsBackground = true, Name = "plaid night leave" }.Start(); Verse.Root.Shutdown(); }
        static void Finish() { try { File.WriteAllText(F("DONE.txt"), DateTime.Now.ToString()); File.Delete(F("current.txt")); } catch { } Guard.End(); BenchQueue.Hold(); try { if (File.Exists(F("fixes_before.txt"))) { PlaidMod.Settings.optimizationsOn = File.ReadAllText(F("fixes_before.txt")).Trim() != "off"; PlaidMod.Instance.WriteSettings(); File.Delete(F("fixes_before.txt")); } } catch (Exception e) { Note("the setting of the fixes couldn't be put back: " + e.Message); } if (Kept) { Quitting = true; Leave(); } Active = false; }

        // ---------------- every tick's time ----------------
        public static volatile bool Timing; static readonly int[] hist = new int[320]; static long tickSum, tickMax, tickN; static readonly double perUs = 1e6 / Stopwatch.Frequency;
        internal static void Tick(long d) { tickSum += d; tickN++; if (d > tickMax) tickMax = d; double us = d * perUs; int b = us < 1 ? 0 : Math.Min(319, (int)(Math.Log2(us) * 12)); hist[b]++; }
        public static (long n, double avg, double p50, double p95, double p99, double max) Ticks()
        {
            double P(double q) { long want = (long)(tickN * q), c = 0; for (int i = 0; i < hist.Length; i++) { c += hist[i]; if (c > want) return Math.Pow(2, (i + 0.5) / 12) / 1000; } return tickMax * perUs / 1000; }
            var r = tickN == 0 ? (0L, 0.0, 0.0, 0.0, 0.0, 0.0) : (tickN, tickSum * perUs / 1000 / tickN, P(0.5), P(0.95), P(0.99), tickMax * perUs / 1000); Array.Clear(hist); tickSum = tickMax = tickN = 0; return r;
        }
    }

    // Memory and standstill, looked at four times a second from a thread of its own, so it also works while a map is made (when the game draws nothing).
    public static class Guard
    {
        static Thread thread; static volatile bool on; static volatile string what = ""; static double limitMb; static volatile int standS; static long beat; public static volatile bool Over; static long peakC, peakW, peakH; static string trail; static readonly Stopwatch clock = new Stopwatch();
        public static double PeakC => Interlocked.Read(ref peakC); public static double PeakW => Interlocked.Read(ref peakW); public static double PeakH => Interlocked.Read(ref peakH);
        public static void Beat() => Interlocked.Exchange(ref beat, Stopwatch.GetTimestamp());
        // hard: over the limit the game is ended at once (nothing else can be done while a map is made); otherwise only Over is set and the test ends itself
        static volatile bool hard = true;
        public static void Begin(string doing, double gb, int stand, string file = null) { limitMb = gb * 1024; what = doing; standS = stand; hard = true; trail = file; Over = false; recStep = ""; totalLimit = 0; peakC = peakW = peakH = 0; clock.Restart(); Beat(); if (on) return; on = true; thread = new Thread(Loop) { IsBackground = true, Name = "plaid night guard", Priority = System.Threading.ThreadPriority.AboveNormal }; thread.Start(); }
        public static void Now(string doing, int stand, bool ends) { totalLimit = 0; what = doing; standS = stand; hard = ends; Beat(); }
        // recordings taken while a map is made (the main thread is busy then): when this step has been going on for so long, for so many seconds
        static string recStep = ""; static double recAfter, recFor, stepSince; static string stepNow = ""; static bool recOn; static string recName = ""; static double totalLimit;
        public static void RecordStep(string step, double after, double secs, string name) { recStep = step; recAfter = after; recFor = secs; recName = name; recOn = false; stepNow = ""; recDone.Clear(); } static readonly HashSet<string> recDone = new HashSet<string>(); static string recOf = "";
        public static void MostSeconds(double s) => totalLimit = s;
        static void Steps()
        {
            double now = clock.Elapsed.TotalSeconds; string s = recStep == "*" ? MakingTable.Current : StepGc.current ?? ""; if (s != stepNow) { stepNow = s; if (!recOn) stepSince = now; } if (recStep == "") return;
            if (recStep == "*")
            {
                // every part that takes longer than so many seconds gets one short recording of its own
                if (!recOn) { if (s != "" && now - stepSince > recAfter && Night.Room() && recDone.Add(s)) { if (Recorder.Start($"night-{recName}-{s.Replace(' ', '_')}")) { recOn = true; recOf = s; stepSince = now; } else { Night.Note("the step couldn't be recorded: " + Recorder.LastError); recStep = ""; } } }
                else if (now - stepSince > recFor || s != recOf) { recOn = false; stepSince = now; Night.Note("recorded while making the map: " + Path.GetFileName(Recorder.Stop() ?? "nothing")); }
                return;
            }
            if (!recOn && s == recStep && now - stepSince > recAfter && Night.Room()) { recOn = true; stepSince = now; if (!Recorder.Start($"night-{recName}-{s}")) { Night.Note("the step couldn't be recorded: " + Recorder.LastError); recStep = ""; } }
            else if (recOn && (now - stepSince > recFor || s != recStep)) { recStep = ""; recOn = false; Night.Note("recorded while making the map: " + Path.GetFileName(Recorder.Stop() ?? "nothing")); }
        }
        public static void ResetPeak() { Interlocked.Exchange(ref peakC, 0); Interlocked.Exchange(ref peakW, 0); Interlocked.Exchange(ref peakH, 0); }
        public static void End() { on = false; }
        static void Loop()
        {
            int n = 0; var sb = new StringBuilder(); double last = 0; int over = 0;
            while (on)
            {
                Thread.Sleep(250); if (!on) return; var (c, w, h) = PeakMemory.Now(); if (c > peakC) Interlocked.Exchange(ref peakC, (long)c); if (w > peakW) Interlocked.Exchange(ref peakW, (long)w); if (h > peakH) Interlocked.Exchange(ref peakH, (long)h);
                // the way the memory went, whenever it moved
                if (trail != null && (Math.Abs(c - last) > 100 || n % 40 == 0)) { last = c; sb.Append($"{Night.N(clock.Elapsed.TotalSeconds, "0.0")}\t{c:0}\t{w:0}\t{h:0}\t{StepGc.current ?? what}\n"); if (sb.Length > 4000 || n % 40 == 0) { Night.Write(trail, sb.ToString()); sb.Clear(); } } n++;
                over = c > limitMb ? over + 1 : 0; if (over > 0) { Over = true; if (hard && over >= 2 || c > limitMb * 1.12) { if (trail != null) Night.Write(trail, sb.ToString()); Kill($"over the limit of {limitMb / 1024:0} GB ({c / 1024:0.0} GB) while {what}{(StepGc.current != null ? ", step " + StepGc.current : "")}, after {clock.Elapsed.TotalSeconds:0} s"); } }
                try { Steps(); } catch { } if (totalLimit > 0 && hard && clock.Elapsed.TotalSeconds > totalLimit) Kill($"took longer than {totalLimit / 60:0} minutes while {what}{(StepGc.current != null ? ", step " + StepGc.current : "")}");
                double stood = (Stopwatch.GetTimestamp() - Interlocked.Read(ref beat)) / (double)Stopwatch.Frequency; if (stood > standS) Kill($"stood still for {stood:0} s while {what}{(StepGc.current != null ? ", step " + StepGc.current : "")}");
            }
        }
        static void Kill(string why) { Night.Reason(why); try { Recorder.Stop(); } catch { } Thread.Sleep(300); try { Process.GetCurrentProcess().Kill(); } catch { Environment.FailFast(why); } }
    }

    // All mods of the folders at once: the list is written by the game itself, the list from before is kept and put back afterwards (also by the file outside, if the start fails).
    public static class ModsTrial
    {
        static string Before => Path.Combine(Night.Root, "mods_before.xml"); static string Mark => Path.Combine(Night.Root, "mods_trial.txt"); public static bool On => File.Exists(Mark);
        static string Config => GenFilePaths.ModsConfigFilePath;
        public static bool All()
        {
            try
            {
                if (!File.Exists(Before)) File.Copy(Config, Before); if (!On && !Same(Before, Config)) { File.Copy(Config, Before, true); if (!Same(Before, Config)) { Night.Note("all mods: the mod list couldn't be kept, nothing was changed"); return false; } } File.Copy(Config, Path.Combine(Night.Dir, "ModsConfig_before.xml"), true); var left = new List<string>(); var take = new List<ModMetaData>(); var seen = new HashSet<string>(); var titles = new Dictionary<string, string>(); var never = new HashSet<string>(StringComparer.OrdinalIgnoreCase); try { string lf = Path.Combine(Night.Root, "mods_leave_out.txt"); if (File.Exists(lf)) foreach (var x in File.ReadAllLines(lf)) { var id0 = x.Split('#')[0].Trim(); if (id0 != "") never.Add(id0); } } catch { }
                // the same mod under another name: brackets, "continued", "forked", numbers and signs don't count
                string Title(string n) { n = System.Text.RegularExpressions.Regex.Replace((n ?? "").ToLowerInvariant(), @"\([^)]*\)|\[[^\]]*\]|\b(continued|forked|fork|reupload|updated|unofficial|temp|1\.\d)\b", ""); return new string(n.Where(char.IsLetterOrDigit).ToArray()); }
                foreach (var m in ModLister.AllInstalledMods.ToList())
                {
                    string id = m.PackageIdPlayerFacing.ToLowerInvariant(); if (m.Active) { if (seen.Add(id)) take.Add(m); titles[Title(m.Name)] = m.Name; continue; }
                }
                foreach (var m in ModLister.AllInstalledMods.Where(m => !m.Active).OrderByDescending(m => m.VersionCompatible).ToList())
                {
                    string id = m.PackageIdPlayerFacing.ToLowerInvariant(); if (never.Contains(id)) { left.Add($"{m.Name}: on the list to leave out"); continue; } if (!m.VersionCompatible) { left.Add($"{m.Name}: not for this version of the game"); continue; } if (seen.Contains(id)) { left.Add($"{m.Name}: there twice"); continue; } string title = Title(m.Name); if (title.Length > 2 && titles.TryGetValue(title, out var other)) { left.Add($"{m.Name}: the same as {other}"); continue; } titles[title] = m.Name; seen.Add(id); take.Add(m);
                }
                // what needs something that isn't there, or can't be with another one that is, stays out; until nothing changes
                for (bool again = true; again;)
                {
                    again = false; foreach (var m in take.ToList())
                    {
                        if (m.Active || m.Official) continue; string bad = null; foreach (var x in m.IncompatibleWith ?? new List<string>()) if (seen.Contains(x.ToLowerInvariant())) bad = "can't be with " + x;
                        try { foreach (var r in m.GetRequirements().OfType<ModDependency>()) if (!seen.Contains(r.packageId.ToLowerInvariant()) && !(r.alternativePackageIds ?? new List<string>()).Any(x => seen.Contains(x.ToLowerInvariant()))) bad = "needs " + (r.displayName ?? r.packageId) + ", which isn't there"; } catch { }
                        if (bad != null) { left.Add($"{m.Name}: {bad}"); take.Remove(m); seen.Remove(m.PackageIdPlayerFacing.ToLowerInvariant()); again = true; }
                    }
                }
                ModsConfig.SetActiveToList(take.Select(m => m.PackageId).ToList()); try { ModsConfig.TrySortMods(); } catch (Exception e) { Night.Note("sorting the mods: " + e.Message); }
                // this mod right after the game's own, so that it can time the others
                var ids = ModsConfig.ActiveModsInLoadOrder.Select(m => m.PackageId).ToList(); string me = ids.FirstOrDefault(i => i.StartsWith("wevegone.toplaid", StringComparison.OrdinalIgnoreCase)); if (me != null) { ids.Remove(me); int at = ids.FindLastIndex(i => i.StartsWith("ludeon.", StringComparison.OrdinalIgnoreCase) || i.StartsWith("brrainz.harmony", StringComparison.OrdinalIgnoreCase)); ids.Insert(at + 1, me); ModsConfig.SetActiveToList(ids); }
                var warn = ModsConfig.GetModWarnings().Where(x => !string.IsNullOrEmpty(x.Value)).Select(x => $"  {x.Key}: {x.Value.Replace("\n", " ")}").ToList(); File.WriteAllText(Mark, ids.Count.ToString()); ModsConfig.Save();      // (the mark first: whatever happens now, the next start knows that the list has to go back)
                File.WriteAllText(Path.Combine(Night.Dir, "mods.txt"), $"{ids.Count} mods, in this order:\n" + string.Join("\n", ModsConfig.ActiveModsInLoadOrder.Select(m => $"  {m.PackageIdPlayerFacing}\t{m.Name}")) + $"\n\nLeft out ({left.Count}):\n" + string.Join("\n", left.Select(x => "  " + x)) + "\n\nWhat the game's mod list warns about:\n" + string.Join("\n", warn) + "\n");
                Night.Note($"all mods: {ids.Count} go in, {left.Count} left out, {warn.Count} warnings (mods.txt)"); Night.Quit("start with all mods"); return true;
            }
            catch (Exception e) { Night.Note("all mods: " + e); PutBack(); return false; }
        }
        static bool Same(string a, string b) { try { return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b)); } catch { return false; } }
        static bool PutBack() { try { if (!File.Exists(Before)) { Night.Note("the mod list from before isn't there any more (" + Before + "); the list stays as it is"); return false; } File.Copy(Before, Config, true); if (!Same(Before, Config)) { Night.Note("the mod list wasn't written completely; the one from before is still in " + Before); return false; } File.Delete(Mark); File.Delete(Before); return true; } catch (Exception e) { Night.Note("the mod list couldn't be put back: " + e.Message); return false; } }
        public static bool Back() { if (!On) { Night.Note("the normal mod list is in place already"); return false; } if (!PutBack()) return false; Night.Note("the normal mod list is back"); Night.Quit("start with the normal list"); return true; }
    }
}
