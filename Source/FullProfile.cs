using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // How long each thread of the process worked between Begin and End: the game's main thread, the engine's drawing thread, the driver's, the collector's, the helpers.
    internal static class ThreadTimes
    {
        [DllImport("kernel32.dll")] static extern IntPtr OpenThread(uint access, bool inherit, uint id); [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h); [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p); [DllImport("kernel32.dll")] static extern int GetThreadDescription(IntPtr h, out IntPtr text); [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll")] static extern bool GetThreadTimes(IntPtr h, out long made, out long ended, out long kernel, out long user); [DllImport("ntdll.dll")] static extern int NtQueryInformationThread(IntPtr h, int what, out IntPtr value, int size, IntPtr got);
        static readonly Dictionary<uint, long> before = new Dictionary<uint, long>(); static uint main; static readonly Dictionary<uint, string> names = new Dictionary<uint, string>(); static List<(long at, long size, string name)> modules;
        static IEnumerable<(uint id, long t)> Now()
        {
            using var p = Process.GetCurrentProcess(); foreach (ProcessThread t in p.Threads) { uint id = (uint)t.Id; var h = OpenThread(0x40, false, id); if (h == IntPtr.Zero) continue; long k = 0, u = 0; bool ok = GetThreadTimes(h, out _, out _, out k, out u); if (ok && !names.ContainsKey(id)) names[id] = NameOf(h); CloseHandle(h); if (ok) yield return (id, k + u); }
        }
        static string NameOf(IntPtr h)
        {
            try { if (GetThreadDescription(h, out var s) >= 0 && s != IntPtr.Zero) { var n = Marshal.PtrToStringUni(s); LocalFree(s); if (!string.IsNullOrEmpty(n)) return n; } } catch { }
            try { if (NtQueryInformationThread(h, 9, out var at, IntPtr.Size, IntPtr.Zero) == 0) { if (modules == null) { using var p = Process.GetCurrentProcess(); modules = p.Modules.Cast<ProcessModule>().Select(m => (m.BaseAddress.ToInt64(), (long)m.ModuleMemorySize, m.ModuleName)).ToList(); } long a = at.ToInt64(); foreach (var m in modules) if (a >= m.at && a < m.at + m.size) return "a thread of " + m.name; } } catch { }
            return "unnamed";
        }
        public static void Begin() { before.Clear(); try { main = GetCurrentThreadId(); foreach (var (id, t) in Now()) before[id] = t; } catch { } }
        // milliseconds of work, by name of the thread
        public static List<(string name, int threads, double ms)> End() { try { return Now().Select(x => (n: x.id == main ? "the game's main thread" : names[x.id], ms: (x.t - (before.TryGetValue(x.id, out long b) ? b : 0)) / 10000.0)).Where(x => x.ms > 0).GroupBy(x => x.n).Select(g => (g.Key, g.Count(), g.Sum(x => x.ms))).OrderByDescending(x => x.Item3).ToList(); } catch { return new List<(string, int, double)>(); } }
    }

    // How long the graphics card worked for this game, from Windows' own counters (the ones the Task Manager shows).
    internal static class GpuLoad
    {
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQueryW(string source, IntPtr user, out IntPtr query); [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter); [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, ref uint count, IntPtr items); [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr query);
        static IntPtr query, counter; static bool tried; public static string Problem = "";
        public static void Begin()
        {
            try { if (!tried) { tried = true; uint a = PdhOpenQueryW(null, IntPtr.Zero, out query), b = a != 0 ? a : PdhAddEnglishCounterW(query, $"\\GPU Engine(pid_{Environment.ProcessId}_*)\\Utilization Percentage", IntPtr.Zero, out counter); if (b != 0) { Problem = "Windows' counters of the graphics card can't be read (" + b.ToString("x") + ")"; query = IntPtr.Zero; } } if (query != IntPtr.Zero) PdhCollectQueryData(query); } catch (Exception e) { Problem = e.Message; query = IntPtr.Zero; }
        }
        // share of the time each kind of work ran on the card since Begin (1 = all the time)
        public static List<(string kind, double share)> End()
        {
            var l = new List<(string, double)>(); if (query == IntPtr.Zero) return l; try
            {
                if (PdhCollectQueryData(query) != 0) return l; uint size = 0, n = 0; PdhGetFormattedCounterArrayW(counter, 0x200, ref size, ref n, IntPtr.Zero); if (size == 0) return l; var p = Marshal.AllocHGlobal((int)size); try { if (PdhGetFormattedCounterArrayW(counter, 0x200, ref size, ref n, p) == 0) for (int i = 0; i < n; i++) { var at = p + i * 24; string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(at)) ?? ""; uint state = (uint)Marshal.ReadInt32(at + 8); double v = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(at + 16)); int k = name.IndexOf("engtype_"); if (state <= 1 && v > 0) l.Add((k < 0 ? "other" : name.Substring(k + 8), v / 100)); } } finally { Marshal.FreeHGlobal(p); }
            }
            catch (Exception e) { Problem = e.Message; } return l.GroupBy(x => x.Item1).Select(g => (g.Key, g.Sum(x => x.Item2))).OrderByDescending(x => x.Item2).ToList();
        }
    }

    // The engine's own profiler: every step of its frame on every thread (what the drawing thread records for the card, waiting, jobs).
    internal static class EngineTimes
    {
        public static string Problem = "";
        public static void Begin() { try { Start(); } catch (Exception e) { Problem = (e.InnerException ?? e).Message; } }
        [MethodImpl(MethodImplOptions.NoInlining)] static void Start() { Waylith.Profiling.FrameProfiler.SetEnabled(false); Waylith.Profiling.FrameProfiler.SetMainThreadOnly(false); Waylith.Profiling.FrameProfiler.AutoMuteTrivialLabels = false; Waylith.Profiling.FrameProfiler.SetEnabled(true); }
        public static string End(string head, string file) { try { return Read(head, file); } catch (Exception e) { Problem = (e.InnerException ?? e).Message; try { Off(); } catch { } return "      the engine's own times: " + Problem + "\n"; } }
        [MethodImpl(MethodImplOptions.NoInlining)] static void Off() { Waylith.Profiling.FrameProfiler.SetEnabled(false); Waylith.Profiling.FrameProfiler.SetMainThreadOnly(true); Waylith.Profiling.FrameProfiler.AutoMuteTrivialLabels = true; }
        sealed class Node { public double total, own, kb; public long calls; }
        [MethodImpl(MethodImplOptions.NoInlining)]
        static string Read(string head, string file)
        {
            Waylith.Profiling.FrameProfiler.SetPaused(true); System.Threading.Thread.Sleep(120); int frames = 0; double all = 0; var by = new Dictionary<(string thread, int path), Node>(); int n = Waylith.Profiling.FrameProfiler.HistoryCount;
            using (Waylith.Profiling.FrameProfiler.BeginRead())
                for (int i = 0; i < n; i++)
                {
                    if (!Waylith.Profiling.FrameProfiler.TryGetHistorySnapshot(i, out var s) || s == null || !s.valid) continue; frames++; all += s.totalMs;
                    for (int j = 0; j < s.sectionCount; j++) { var sec = s.sections[j]; string t = Waylith.Profiling.FrameProfiler.GetLabel(sec.nameLabelId) ?? "?"; t = new string(t.Where(c => !char.IsDigit(c)).ToArray()).Trim(' ', '#', '-'); for (int k = sec.firstPathEntry; k < sec.firstPathEntry + sec.pathEntryCount && k < s.pathEntryCount; k++) { var e = s.pathEntries[k]; if (!by.TryGetValue((t, e.pathId), out var o)) by[(t, e.pathId)] = o = new Node(); o.total += e.totalMicroseconds / 1000.0; o.own += e.selfMicroseconds / 1000.0; o.calls += e.calls; o.kb += e.selfAllocBytes / 1024.0; } }
                }
            var paths = Waylith.Profiling.ProfilerPathTable.Entries; string Label(int p) => Waylith.Profiling.FrameProfiler.GetLabel(paths[p].labelId) ?? "?"; List<int> Up(int p) { var l = new List<int>(); for (int k = 0; p > 0 && p < paths.Length && k < 64; k++) { l.Add(p); int q = paths[p].parentPathId; if (q == p) break; p = q; } l.Reverse(); return l; }
            if (frames == 0) { Off(); return "      the engine's own times: no frames\n"; } var sb = new StringBuilder($"      THE ENGINE'S OWN TIMES, {head}: {frames:N0} frames, {all / frames:0.00} ms each\n"); var tsv = new StringBuilder("thread\tpath\tms a frame\town ms a frame\tcalls a frame\n"); var inv = CultureInfo.InvariantCulture;
            foreach (var g in by.GroupBy(x => x.Key.thread).OrderByDescending(g => g.Sum(x => x.Value.own)))
            {
                double busy = g.Sum(x => x.Value.own) / frames; if (busy < 0.01) continue; sb.Append($"       {g.Key}: {busy:0.00} ms a frame\n"); var rows = g.Select(x => (x.Value, up: Up(x.Key.path))).Select(x => (x.Value, x.up, text: string.Join(" > ", x.up.Select(Label)))).ToList();
                foreach (var r in rows.OrderBy(r => r.text, StringComparer.Ordinal)) tsv.AppendLine(string.Join("\t", g.Key, r.text, (r.Value.total / frames).ToString("0.#####", inv), (r.Value.own / frames).ToString("0.#####", inv), (r.Value.calls / (double)frames).ToString("0.###", inv)));
                foreach (var r in rows.OrderByDescending(r => r.Value.own).Take(16)) if (r.Value.own / frames >= 0.01) sb.Append($"        {r.Value.own / frames,7:0.000} ms own, {r.Value.total / frames,7:0.000} whole, {r.Value.calls / (double)frames,6:0.0} x  {(r.text.Length > 150 ? "…" + r.text.Substring(r.text.Length - 149) : r.text)}\n");
            }
            KindTimes.Write(file, tsv.ToString()); Off(); return sb.ToString();
        }
    }

    // The whole game measured with everything on: play (the colony, the fight, an empty big map), every way of looking at the map, every window, the world, saving, making
    // a map, loading. Each part of the plan measures one thing and leaves the rest alone, so nothing measured slows down something else that is measured.
    internal static class FullProfile
    {
        public const int Plain = 1, Watch = 2, Rec = 3, Engine = 4, Tour = 5, TourRec = 6, Timed = 7, TourTimed = 8;
        public static string Name(int k) => k switch { Plain => "nothing added", Watch => "slow ticks watched", Rec => "recorded", Engine => "the engine's own times", Tour => "a tour of every view and window", TourRec => "the tour, recorded", Timed => "all timers", TourTimed => "the tour, all timers", _ => "" };
        public static bool IsTour(int k) => k == Tour || k == TourRec || k == TourTimed; static bool Timers(int k) => k == Timed || k == TourTimed;
        static int kind; static string label = ""; static long tick0, frames0; static double cpu0; static bool making; static readonly Stopwatch clock = new Stopwatch(); static readonly CultureInfo Inv = CultureInfo.InvariantCulture; static long bytes0;
        static readonly List<(string what, int kind, double ms, double p99, double fps, double cpu, double main, double gpu)> plays = new List<(string, int, double, double, double, double, double, double)>();
        static string File1(string what) => $"{DateTime.Now:MMdd-HHmm}-{what}-{label}.tsv".Replace(' ', '-');

        // before a run starts, at the main menu
        public static void Prepare(int k, string what)
        {
            kind = k; label = what.Replace(' ', '-'); making = false; if (k == 0) return; if (k == Watch) KindTimes.Install(1); if (Timers(k)) KindTimes.Install(2); if (Timers(k)) { making = true; KindTimes.Begin(); }
        }
        public static string Made(string what)
        {
            if (!making) return ""; making = false; KindTimes.Stop(); return KindTimes.Report(what + " (whole seconds count here, in ms)", 0, 0, File1("made"), 14, "in all");
        }
        static void Meters() { tick0 = Find.TickManager.TicksGame; frames0 = Time.frameCount; cpu0 = BaseCompare.Cpu(); bytes0 = GC.GetTotalAllocatedBytes(false); ThreadTimes.Begin(); GpuLoad.Begin(); clock.Restart(); }
        sealed class Read { public double secs, cpu, mb; public long ticks, frames; public List<(string name, int threads, double ms)> threads; public List<(string kind, double share)> gpu; public double Gpu => gpu.Count == 0 ? 0 : gpu.Max(x => x.share) * secs * 1000 / Math.Max(1, frames); public double Main => threads.FirstOrDefault(x => x.name == "the game's main thread").ms; }
        static Read Stop()
        {
            var r = new Read { secs = clock.Elapsed.TotalSeconds, ticks = Find.TickManager.TicksGame - tick0, frames = Math.Max(1, Time.frameCount - frames0), mb = (GC.GetTotalAllocatedBytes(false) - bytes0) / 1048576.0 }; r.gpu = GpuLoad.End(); r.threads = ThreadTimes.End(); r.cpu = BaseCompare.Cpu() - cpu0; return r;
        }
        static string Text(Read r) => $"      THREADS AND GRAPHICS CARD: {r.secs:0.0} s, {r.frames:N0} frames; all cores {r.cpu / r.secs / 10:0}% of one core; the card busy {(r.gpu.Count == 0 ? "? " + GpuLoad.Problem : $"{r.Gpu:0.00} ms a frame ({string.Join(", ", r.gpu.Take(4).Select(x => $"{x.kind} {x.share * 100:0.0}%"))})")}; by thread, ms of work in each second: {string.Join(", ", r.threads.Where(x => x.ms / r.secs >= 1).Take(18).Select(x => $"{x.name}{(x.threads > 1 ? " x" + x.threads : "")} {x.ms / r.secs:0}"))}\n";

        public static void PlayBegin() { if (kind == 0) return; Meters(); if (kind == Watch || Timers(kind)) KindTimes.Begin(); if (kind == Engine) EngineTimes.Begin(); }
        public static void PlayFrame() { if (kind == Watch || Timers(kind)) KindTimes.FrameEdge(); }
        public static string PlayEnd(string what, double msTick, double p99)
        {
            if (kind == 0) return ""; var r = Stop(); KindTimes.Stop(); string s = Text(r); if (kind == Engine) s += EngineTimes.End(what + ", playing", File1("engine-play")); if (kind == Watch || Timers(kind)) { s += KindTimes.SlowReport(File1("slow")); s += KindTimes.Report(what + ", playing", r.ticks, r.frames, File1("kinds"), kind == Watch ? 10 : 16); }
            if (!IsTour(kind)) plays.Add((what, kind, msTick, p99, r.frames / r.secs, r.cpu / Math.Max(1, r.ticks), r.Main / Math.Max(1, r.ticks), r.Gpu)); return s;
        }

        // ---------------------------------------------------------------- the tour
        sealed class View { public string name; public Action enter, leave; public Action<double> each; public double secs = 1.8; public bool play; }
        static List<View> tour; static int at; static int count; static readonly StringBuilder told = new StringBuilder(), rows = new StringBuilder(); static readonly Stopwatch all = new Stopwatch(); static Vector3 middle; static double began; static string save = "plaid profile test"; static readonly List<string> skipped = new List<string>();
        static void Look(Vector3 c, float size) => Find.CameraDriver.SetRootPosAndSize(c, size);
        public static void TourBegin(bool shorter)
        {
            var map = Find.CurrentMap; at = -1; told.Clear(); rows.Clear(); rows.AppendLine("view\tframes\tms a frame (middle)\twork ms\tticks ms\tmap ms\tinterface ms\tengine ms\tother ms\tmain thread ms\tdrawing thread ms\tall cores ms\tcard ms\tKB a frame\tticks a frame\tfrom s\tto s"); skipped.Clear(); var ps = map.mapPawns.FreeColonistsSpawned.ToList(); middle = map.Center.ToVector3(); if (ps.Count > 0) middle = new Vector3(ps.Average(p => (float)p.Position.x), 0, ps.Average(p => (float)p.Position.z)); middle.y = Find.CameraDriver.transform.position.y; tour = new List<View>(); double secs = kind == TourRec ? 1.4 : 1.8;
            void V(string n, Action enter, Action leave = null, Action<double> each = null, double s = 0, bool play = false) => tour.Add(new View { name = n, enter = enter, leave = leave, each = each, secs = s > 0 ? s : secs, play = play });
            foreach (var (n, size) in new[] { ("paused, close (12)", 12f), ("paused, middle (30)", 30f), ("paused, far (60)", 60f) }) V(n, () => Look(middle, size), null, null, 3); int w = map.Size.x;
            Vector3 On(double t, double speed) { float x = middle.x + (float)(t * speed), z = middle.z + (float)(t * speed * 0.4); x = Mathf.PingPong(x, w - 20) + 10; z = Mathf.PingPong(z, map.Size.z - 20) + 10; return new Vector3(x, middle.y, z); }
            V("moving over the map, middle (30)", () => Look(middle, 30), null, t => Look(On(t, 70), 30), 5); V("moving over the map, far (60)", () => Look(middle, 60), null, t => Look(On(t, 110), 60), 5); V("zooming in and out", () => Look(middle, 30), null, t => Look(middle, 36 + 24 * (float)Math.Sin(t * 2)), 4);
            V("playing, close (12)", () => Look(middle, 12), null, null, 5, true); V("playing, far (60)", () => Look(middle, 60), null, null, 5, true);
            V("the world", () => CameraJumper.TryShowWorld(), () => { CameraJumper.TryHideWorld(); Look(middle, 30); }, null, 4);
            if (!shorter)
            {
                foreach (var d in DefDatabase<MainButtonDef>.AllDefsListForReading.OrderBy(x => x.order)) { bool ok = false; try { ok = d.tabWindowClass != null && d.buttonVisible && d.Worker.Visible && !typeof(MainTabWindow_Inspect).IsAssignableFrom(d.tabWindowClass); } catch { } if (!ok) { skipped.Add(d.defName); continue; } var e = d; V("tab " + d.defName, () => { Look(middle, 30); Find.MainTabsRoot.SetCurrentTab(e, false); }, () => Find.MainTabsRoot.EscapeCurrentTab(false)); }
                void Pick(string n, object o, bool tabs)
                {
                    if (o == null) { skipped.Add(n); return; } void Sel() { Look(middle, 30); Find.Selector.ClearSelection(); Find.Selector.Select(o, false, false); } V(n + " selected", Sel, () => Find.Selector.ClearSelection()); if (!tabs) return; IEnumerable<InspectTabBase> l = null; try { l = o is Thing t ? t.GetInspectTabs() : o is Zone z ? z.GetInspectTabs() : null; } catch { } if (l == null) return;
                    var pane = MainButtonDefOf.Inspect.TabWindow as MainTabWindow_Inspect; Find.Selector.ClearSelection(); try { Find.Selector.Select(o, false, false); foreach (var x in l.ToList()) { bool see = false; try { see = x.IsVisible && !x.Hidden; } catch { } if (!see) continue; var type = x.GetType(); V($"{n}: {type.Name}", () => { Sel(); InspectPaneUtility.OpenTab(type); }, () => { pane?.CloseOpenTab(); Find.Selector.ClearSelection(); }); } } finally { Find.Selector.ClearSelection(); }
                }
                var things = map.listerBuildings.allBuildingsColonist; Pick("a colonist", ps.FirstOrDefault(p => !p.Downed), true); Pick("an animal", map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.IsAnimal), false); Pick("a workbench", things.FirstOrDefault(b => b is Building_WorkTable t && t.BillStack.Count > 0) ?? things.FirstOrDefault(b => b is Building_WorkTable), true); Pick("a shelf", things.FirstOrDefault(b => b is Building_Storage), true); Pick("a stockpile", map.zoneManager.AllZones.FirstOrDefault(z => z is Zone_Stockpile), true); Pick("a field", map.zoneManager.AllZones.FirstOrDefault(z => z is Zone_Growing), false); Pick("a bed", things.FirstOrDefault(b => b is Building_Bed), false);
                V("200 colonists selected", () => { Look(middle, 60); Find.Selector.ClearSelection(); foreach (var p in ps.Take(200)) Find.Selector.Select(p, false, false); }, () => Find.Selector.ClearSelection()); var one = ps.FirstOrDefault(); if (one != null) V("information about a colonist", () => { Look(middle, 30); Find.WindowStack.Add(new Dialog_InfoCard(one)); }, () => { foreach (var x in Find.WindowStack.Windows.OfType<Dialog_InfoCard>().ToList()) x.Close(false); });
            }
            all.Restart(); began = 0; if (kind == TourRec) Recorder.Start("profile-tour-" + label);
        }
        static double baseWork;
        // one frame; true when the tour is over
        public static bool TourFrame()
        {
            if (at < 0) { at = 0; count = 0; Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; } if (at >= tour.Count) { TourEnd(); return true; } var v = tour[at]; Bench.SetStatus($"tour {at + 1} of {tour.Count}: {v.name}");
            if (count == 0) try { v.enter(); } catch (Exception e) { skipped.Add(v.name + " (" + e.Message.Split('\n')[0] + ")"); try { v.leave?.Invoke(); } catch { } at++; return false; }
            if (v.play) Bench.KeepGoing(); else Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            const int settle = 24; if (count == settle) { began = all.Elapsed.TotalSeconds; if (kind == TourTimed) KindTimes.Begin(); if (kind == Engine) EngineTimes.Begin(); Meters(); FrameSplit.Begin(); }
            if (count >= settle) { double t = clock.Elapsed.TotalSeconds; if (kind == TourTimed) KindTimes.FrameEdge(); FrameSplit.Frame(); if (count > settle && t >= v.secs && (count >= settle + 40 || t > 12)) { Row(v); try { v.leave?.Invoke(); } catch (Exception e) { skipped.Add("leaving " + v.name + ": " + e.Message); } at++; count = 0; return false; } try { v.each?.Invoke(t); } catch { } }
            count++; return false;
        }
        static void Row(View v)
        {
            var f = FrameSplit.End(); var r = Stop(); KindTimes.Stop(); if (f.frames == 0) return; double n = r.frames, work = f.total - f.rest, draw = r.threads.Where(x => x.name.IndexOf("Render", StringComparison.OrdinalIgnoreCase) >= 0).Sum(x => x.ms) / n; if (at == 1) baseWork = work; double tf = r.ticks / n;
            string S(double x) => x.ToString("0.###", Inv); rows.AppendLine(string.Join("\t", v.name, f.frames, S(f.middle), S(work), S(f.ticks), S(f.map), S(f.ui), S(f.engine), S(f.update), S(r.Main / n), S(draw), S(r.cpu / n), S(r.Gpu), S(r.mb * 1024 / n), S(tf), S(began), S(all.Elapsed.TotalSeconds)));
            told.Append($"        {v.name,-44} {f.middle,7:0.00} {work,8:0.00} {f.map,7:0.00} {f.ui,9:0.00} {f.engine,7:0.00} {f.ticks,7:0.00} {f.update,7:0.00} {draw,9:0.00} {r.Gpu,7:0.00} {r.cpu / n,9:0.00} {r.mb * 1024 / n,9:N0}\n"); string file = $"tour{at + 1:00}-" + new string(v.name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
            if (kind == TourTimed) more.Append(KindTimes.Report(v.name, r.ticks, r.frames, File1(file), at < 9 ? 10 : 6)); if (kind == Engine) more.Append(EngineTimes.End(v.name, File1("engine-" + file)));
        }
        static readonly StringBuilder more = new StringBuilder();
        static void TourEnd()
        {
            string rec = ""; if (kind == TourRec && Recorder.Recording) rec = Path.GetFileName(Recorder.Stop() ?? ""); CameraJumper.TryHideWorld();
            // saving, the way the game saves by itself
            string saved = ""; if (kind != Engine) try { if (kind == TourRec) Recorder.Start("profile-save-" + label); PhaseTimes.Reset(); PhaseTimes.On = true; if (kind == TourTimed) KindTimes.Begin(); long b = GC.GetTotalAllocatedBytes(false); var p0 = GC.GetTotalPauseDuration(); save = TestSaves.Free("plaid profile test"); var t = Stopwatch.StartNew(); GameDataSaveLoader.SaveGame(save); double s = t.Elapsed.TotalSeconds; TestSaves.Wrote(save); KindTimes.Stop(); PhaseTimes.On = false; string rec2 = kind == TourRec && Recorder.Recording ? Path.GetFileName(Recorder.Stop() ?? "") : ""; var fi = new FileInfo(GenFilePaths.FilePathForSavedGame(save)); saved = $"      SAVING: {s:0.00} s for {(fi.Exists ? fi.Length >> 20 : 0):N0} MB, {(GC.GetTotalAllocatedBytes(false) - b) >> 20:N0} MB of objects made, memory clean-ups {(GC.GetTotalPauseDuration() - p0).TotalMilliseconds:0} ms; {PhaseTimes.Top(PhaseTimes.Snapshot(), null, 8)}{(rec2 != "" ? "; recording " + rec2 : "")}\n"; if (kind == TourTimed) more.Append(KindTimes.Report("saving (whole seconds count here, in ms)", 0, 0, File1("saving"), 14, "in all")); TestSaves.Delete(save); } catch (Exception e) { saved = "      SAVING failed: " + e.Message + "\n"; } finally { PhaseTimes.On = false; KindTimes.Stop(); if (Recorder.Recording) Recorder.Stop(); }
            KindTimes.Write(File1("tour"), rows.ToString()); File.AppendAllText(Bench.ReportPath, $"      THE TOUR ({Name(kind)}), ms a frame{(rec != "" ? ", recording " + rec : "")}\n        {"",-44} {"middle",7} {"work",8} {"map",7} {"interface",9} {"engine",7} {"ticks",7} {"other",7} {"draw thr.",9} {"card",7} {"all cores",9} {"KB",9}\n{told}{(skipped.Count > 0 ? "        left out: " + string.Join(", ", skipped) + "\n" : "")}{saved}{more}"); more.Clear();
        }

        public static string Table()
        {
            if (plays.Count == 0) return ""; var sb = new StringBuilder("FULL PROFILE, everything on: the play runs\n    " + $"{"",-34}{"",-26}{"a tick, ms",12}{"1 in 100 over",15}{"all cores, ms",15}{"main thread",13}{"card, ms/frame",16}{"frames/s",10}\n"); foreach (var p in plays.OrderBy(x => x.what).ThenBy(x => x.kind)) sb.AppendLine($"    {p.what,-34}{Name(p.kind),-26}{p.ms,12:0.000}{p.p99,15:0.00}{p.cpu,15:0.00}{p.main,13:0.00}{p.gpu,16:0.00}{p.fps,10:0.0}");
            sb.AppendLine("  All tables: " + KindTimes.Dir); return sb.ToString();
        }
        public static void Forget() { plays.Clear(); kind = 0; making = false; KindTimes.Stop(); more.Clear(); }
        public static void Abort() { KindTimes.Stop(); PhaseTimes.On = false; try { if (kind == Engine) EngineTimes.End("stopped", null); } catch { } kind = 0; making = false; }
    }
}
