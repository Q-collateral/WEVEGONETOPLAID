using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.IO;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // How long the game takes to start, from the process starting to the main menu, written to StartupReport.txt on
    // every launch. This mod's code first runs when the game creates the mods' classes, after the engine, the graphics,
    // the mod list and every mod's assemblies are loaded; from there each loading stage is timed, with the XML patches
    // by mod and the static constructors one by one. No [HarmonyPatch] attributes here: these patches are made from the
    // mod's constructor, long before the benchmark's own patches, and taken off again at the main menu.
    public static class StartupReport
    {
        public const string HarmonyId = "wevegone.toplaid.startup";
        public static string ReportPath => Path.Combine(Bench.Folder, "StartupReport.txt");
        static Harmony h;
        static bool active, done;
        static DateTime processStart;
        static double ctorAt;                 // seconds from process start to this mod's constructor
        static long ts0;                      // Stopwatch timestamp at the constructor
        static TimeSpan cpuAtCtor, pause0; static int g0, g1, g2; static long alloc0;
        static string recording = "";
        // garbage collector: no collections from this mod's start until just before the game's own clean-up at the end
        static string gcNote = "off"; static long noGcStart; static int gcAtStart; static bool noGcOn;
        static readonly List<(string name, double startS, double ms)> stages = new List<(string, double, double)>();
        static readonly Dictionary<MethodBase, string> names = new Dictionary<MethodBase, string>();
        static readonly Dictionary<string, double> patchMsByFile = new Dictionary<string, double>();
        static int patchOps;
        static readonly List<(Type t, double ms)> cctors = new List<(Type, double)>();
        static readonly List<string> notFound = new List<string>();
        static readonly object L = new object();
        [ThreadStatic] static Dictionary<MethodBase, int> depth;
        [ThreadStatic] static int patchDepth;

        static readonly (string, string, string)[] Timed =
        {
            ("LoadedModManager", "LoadModXML", "reading the mods' XML files"),
            ("LoadedModManager", "CombineIntoUnifiedXML", "combining the XML into one document"),
            ("TKeySystem", "Parse", "translation keys"),
            ("LoadedModManager", "ErrorCheckPatches", "checking the XML patches"),
            ("LoadedModManager", "ApplyPatches", "applying the XML patches"),
            ("LoadedModManager", "ParseAndProcessXML", "making defs from the XML (inheritance and parsing)"),
            ("XmlInheritance", "Resolve", "  of which: XML inheritance"),
            ("LoadedModManager", "ClearCachedPatches", "clearing patch caches"),
            ("LanguageDatabase", "InitAllMetadata", "language metadata"),
            ("DirectXmlCrossRefLoader", "ResolveAllWantedCrossReferences", "def cross references"),
            ("DefOfHelper", "RebindAllDefOfs", "binding DefOf fields"),
            ("TKeySystem", "BuildMappings", "translation key mappings"),
            ("BackstoryTranslationUtility", "LoadAndInjectBackstoryData", "backstory translations"),
            ("LoadedLanguage", "InjectIntoData_BeforeImpliedDefs", "translations into defs (before implied defs)"),
            ("DefGenerator", "GenerateImpliedDefs_PreResolve", "implied defs (before resolving)"),
            ("PlayDataLoader", "ResetStaticDataPre", "static data reset (before resolving)"),
            ("ShaderDefRegistry", "RegisterAll", "shaders registered"),
            ("DefGenerator", "GenerateImpliedDefs_PostResolve", "implied defs (after resolving)"),
            ("PlayDataLoader", "ResetStaticDataPost", "static data reset (after resolving)"),
            ("KeyPrefs", "Init", "key bindings"),
            ("ShortHashGiver", "GiveAllShortHashes", "def short hashes"),
            ("SolidBioDatabase", "LoadAllBios", "fixed pawn bios"),
            ("LoadedLanguage", "InjectIntoData_AfterImpliedDefs", "translations into defs (after implied defs)"),
            ("StaticConstructorOnStartupUtility", "CallAll", "static constructors"),
            ("FloatMenuMakerMap", "Init", "float menu setup"),
            ("GlobalTextureAtlasManager", "BakeStaticAtlases", "texture atlases"),
            ("ModContentPack", "ReloadContentInt", "mods' own pictures, sounds and texts"),
            ("SubSoundDef", "<ResolveReferences>b__37_0", "sound files"),
            ("ThinkTreeDef", "ResolveReferences", "think trees"),
            ("GraphicDatabase", "Clear", "pictures of things let go"),
            ("AbstractFilesystem", "ClearAllCache", "file system cache cleared"),
        };

        public static void Begin()
        {
            try
            {
                ts0 = Stopwatch.GetTimestamp();
                using (var p = Process.GetCurrentProcess()) { processStart = p.StartTime; cpuAtCtor = p.TotalProcessorTime; }
                ctorAt = (DateTime.Now - processStart).TotalSeconds;
                g0 = GC.CollectionCount(0); g1 = GC.CollectionCount(1); g2 = GC.CollectionCount(2); pause0 = GC.GetTotalPauseDuration(); alloc0 = GC.GetTotalAllocatedBytes();
                active = true;
                h = new Harmony(HarmonyId);
                var pre = new HarmonyMethod(typeof(StartupReport), nameof(Pre)); var fin = new HarmonyMethod(typeof(StartupReport), nameof(Fin));
                foreach (var (tn, m, name) in Timed)
                {
                    MethodInfo mi = null;
                    try { var t = Named.Game(tn); if (t != null) mi = AccessTools.DeclaredMethod(t, m); } catch { }
                    if (mi == null || mi.GetMethodBody() == null || names.ContainsKey(mi)) { notFound.Add(tn + "." + m); continue; }
                    names[mi] = name;
                    try { h.Patch(mi, prefix: pre, finalizer: fin); } catch (Exception e) { notFound.Add(tn + "." + m + " (" + e.Message + ")"); }
                }
                try { h.Patch(AccessTools.Method(typeof(ModContentPack), "ReloadContentInt"), prefix: new HarmonyMethod(typeof(ByMod), nameof(ByMod.ContentPre)), finalizer: new HarmonyMethod(typeof(ByMod), nameof(ByMod.ContentFin))); } catch (Exception e) { notFound.Add("content by mod (" + e.Message + ")"); }
                try { h.Patch(AccessTools.Constructor(typeof(Mod), new[] { typeof(ModContentPack) }), prefix: new HarmonyMethod(typeof(StartupReport), nameof(ClassPre))); h.Patch(AccessTools.Method(typeof(LoadedModManager), "LoadModXML"), prefix: new HarmonyMethod(typeof(StartupReport), nameof(ClassesDone))); } catch (Exception e) { notFound.Add("mod classes (" + e.Message + ")"); }
                try { h.Patch(AccessTools.Method(typeof(PatchOperation), nameof(PatchOperation.Apply)), prefix: new HarmonyMethod(typeof(StartupReport), nameof(PatchPre)), finalizer: new HarmonyMethod(typeof(StartupReport), nameof(PatchFin))); }
                catch (Exception e) { notFound.Add("PatchOperation.Apply (" + e.Message + ")"); }
                try { h.Patch(AccessTools.Method(typeof(StaticConstructorOnStartupUtility), nameof(StaticConstructorOnStartupUtility.CallAll)), transpiler: new HarmonyMethod(typeof(StartupReport), nameof(CallAllTranspiler))); }
                catch (Exception e) { notFound.Add("static constructors one by one (" + e.Message + ")"); }
                try { h.Patch(AccessTools.Method(typeof(LongEventHandler), "ExecuteToExecuteWhenFinished"), transpiler: new HarmonyMethod(typeof(StartupReport), nameof(QueuedTranspiler))); } catch (Exception e) { notFound.Add("jobs left for the end (" + e.Message + ")"); }
                var s = PlaidMod.Settings;
                if (s != null && s.gcNoCollectStartup) StartNoGc();
                try { h.Patch(AccessTools.Method(typeof(AbstractFilesystem), nameof(AbstractFilesystem.ClearAllCache)), prefix: new HarmonyMethod(typeof(StartupReport), nameof(BeforeCleanUp))); } catch { }
                if (s != null && s.recordNextStartup)
                {
                    s.recordNextStartup = false;
                    try { PlaidMod.Instance?.WriteSettings(); } catch { }
                    Recorder.Start("startup");
                }
            }
            catch (Exception e) { Log.Warning("[Gone to Plaid] Startup report: " + e.Message); active = false; }
        }

        // sizes to try, in MB, the biggest first. Not more than 2 GB: with 14 GB (tried on 27 December) the clean-ups in between were gone, but the two at its end took 7.7 and 5.6 seconds, because everything
        // that is still needed is moved at once, and out of memory that no cache holds any more. All in all 24 s of pauses instead of 17.
        public static List<long> Windows() => new List<long> { 2048, 1536, 1024, 768, 512 };
        static void StartNoGc()
        {
            foreach (long mb in Windows())
            {
                try
                {
                    if (GC.TryStartNoGCRegion(mb << 20))
                    {
                        noGcOn = true; noGcStart = Stopwatch.GetTimestamp(); gcAtStart = GC.CollectionCount(0);
                        gcNote = "no collections for up to " + mb + " MB";
                        return;
                    }
                }
                catch (ArgumentOutOfRangeException) { continue; }
                catch (Exception e) { gcNote = "could not hold off collections: " + e.Message; return; }
            }
            gcNote = "could not hold off collections";
        }

        static void EndNoGc(string when)
        {
            if (!noGcOn) return;
            noGcOn = false;
            double s = (Stopwatch.GetTimestamp() - noGcStart) / (double)Stopwatch.Frequency;
            bool still = System.Runtime.GCSettings.LatencyMode == System.Runtime.GCLatencyMode.NoGCRegion;
            if (still) { try { GC.EndNoGCRegion(); } catch { } }
            gcNote += still ? $"; held {s:0.00} s, until {when}" : $"; ran out of room after up to {s:0.00} s ({GC.CollectionCount(0) - gcAtStart} collections since)";
        }

        static void BeforeCleanUp() => EndNoGc("the game's own clean-up");

        static double Now() => ctorAt + (Stopwatch.GetTimestamp() - ts0) / (double)Stopwatch.Frequency;

        static void Pre(MethodBase __originalMethod, out double __state)
        {
            __state = -1;
            if (done) return;
            var d = depth ??= new Dictionary<MethodBase, int>();
            d.TryGetValue(__originalMethod, out int n); d[__originalMethod] = n + 1;
            __state = n == 0 ? Now() : -2;
        }
        static Exception Fin(MethodBase __originalMethod, double __state, Exception __exception)
        {
            if (__state == -1) return __exception;
            var d = depth;
            if (d != null && d.TryGetValue(__originalMethod, out int n)) { if (n <= 1) d.Remove(__originalMethod); else d[__originalMethod] = n - 1; }
            if (__state >= 0)
            {
                double ms = (Now() - __state) * 1000.0;
                lock (L) stages.Add((names.TryGetValue(__originalMethod, out var nm) ? nm : __originalMethod.Name, __state, ms));
            }
            return __exception;
        }

        // each mod by itself: its pictures, sounds and texts; its own class (from the moment the game makes it to the next mod's); with the patches and static constructors that gives a table
        static readonly Dictionary<string, double> contentMs = new Dictionary<string, double>(), classMs = new Dictionary<string, double>(); static string making; static long madeAt;
        // (a class of its own: patches of one class on the same method share their state)
        static class ByMod
        {
        internal static void ContentPre(out long __state) => __state = Stopwatch.GetTimestamp();
        internal static Exception ContentFin(ModContentPack __instance, long __state, Exception __exception) { if (!done) lock (L) { string n = __instance?.Name ?? "?"; contentMs.TryGetValue(n, out var v); contentMs[n] = v + (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency; } return __exception; }
        }
        static void ClassPre(ModContentPack __0) { ClassesDone(); making = __0?.Name ?? "?"; madeAt = Stopwatch.GetTimestamp(); }
        static void ClassesDone() { if (making == null) return; lock (L) { classMs.TryGetValue(making, out var v); classMs[making] = v + (Stopwatch.GetTimestamp() - madeAt) * 1000.0 / Stopwatch.Frequency; } making = null; }

        // XML patches: only the outermost operation counts (a sequence's parts are inside it), by the file it came from
        static void PatchPre(out long __state) => __state = patchDepth++ == 0 && !done ? Stopwatch.GetTimestamp() : 0;
        static string Asks(PatchOperation o) { try { var s = o is PatchOperationPathed ? AccessTools.Field(typeof(PatchOperationPathed), "xpath").GetValue(o) as string : null; return s == null ? "" : s.Length > 90 ? s.Substring(0, 90) + "..." : s; } catch { return ""; } }
        static Exception PatchFin(PatchOperation __instance, long __state, Exception __exception)
        {
            patchDepth--;
            if (__state != 0)
            {
                double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
                string f = __instance?.sourceFile ?? "? " + (__instance?.GetType().Name ?? "") + (ms > 200 ? " " + Asks(__instance) : "");
                lock (L) { patchMsByFile.TryGetValue(f, out var v); patchMsByFile[f] = v + ms; patchOps++; }
            }
            return __exception;
        }

        static IEnumerable<CodeInstruction> CallAllTranspiler(IEnumerable<CodeInstruction> code)
        {
            var target = AccessTools.Method(typeof(RuntimeHelpers), nameof(RuntimeHelpers.RunClassConstructor), new[] { typeof(RuntimeTypeHandle) });
            var mine = AccessTools.Method(typeof(StartupReport), nameof(RunTimed));
            int n = 0;
            foreach (var ci in code)
            {
                if (ci.Calls(target)) { ci.opcode = OpCodes.Call; ci.operand = mine; n++; }
                yield return ci;
            }
            if (n != 1) Log.Warning("[Gone to Plaid] Startup report: found " + n + " static constructor calls to time (expected 1).");
        }

        // jobs that mods leave for the end of loading, one by one
        static readonly Dictionary<Assembly, double> queuedMs = new Dictionary<Assembly, double>();
        static IEnumerable<CodeInstruction> QueuedTranspiler(IEnumerable<CodeInstruction> code) { var target = AccessTools.Method(typeof(Action), nameof(Action.Invoke)); foreach (var c in code) { if (c.Calls(target)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(StartupReport), nameof(RunQueued)); } yield return c; } }
        public static void RunQueued(Action a)
        {
            if (done) { a(); return; } long t = Stopwatch.GetTimestamp(); try { a(); } finally { try { var m = a.Method.DeclaringType?.Assembly; if (m != null) lock (L) { queuedMs.TryGetValue(m, out var v); queuedMs[m] = v + (Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency; } } catch { } }
        }

        public static void RunTimed(RuntimeTypeHandle handle)
        {
            long t = Stopwatch.GetTimestamp();
            try { try { if (PlaidMod.Settings?.optimizationsOn == true) ModStarts.BeforeStart(Type.GetTypeFromHandle(handle)); } catch { } RuntimeHelpers.RunClassConstructor(handle); }
            finally
            {
                double ms = (Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency;
                Type type = null; try { type = Type.GetTypeFromHandle(handle); } catch { }
                lock (L) cctors.Add((type, ms));
            }
        }

        // every frame from the benchmark's frame hook; writes the report once the main menu is up with nothing loading
        public static void Frame()
        {
            if (!active || done) return;
            if (Current.ProgramState != ProgramState.Entry || !PlayDataLoader.Loaded || LongEventHandler.AnyEventNowOrWaiting) return;
            done = true;
            EndNoGc("the main menu");
            try { Optimizations.CheckCompat("at the main menu"); } catch { }
            try { ModStarts.End(); } catch (Exception e) { Log.Warning("[Gone to Plaid] Taking out the steps for the start: " + e); }      // before the report: it writes down what they did
            try { Write(); } catch (Exception e) { Log.Warning("[Gone to Plaid] Startup report: " + e); }
            try { h?.UnpatchAll(HarmonyId); } catch { }
            StartAhead.End(); WarmCode.AtMenu(); try { Night.AtMenu(Now()); } catch { } KnownMods.AtMenu();
        }
        public static void Append(string line) { try { File.AppendAllText(ReportPath, line + "\n"); } catch { } }

        static void Write()
        {
            double menuAt = Now();
            TimeSpan cpu = TimeSpan.Zero;
            try { using var p = Process.GetCurrentProcess(); cpu = p.TotalProcessorTime; } catch { }
            if (Recorder.Recording) { var f = Recorder.Stop(); if (f != null) recording = Path.GetFileName(f); }
            var mods = LoadedModManager.RunningModsListForReading;
            var sb = new StringBuilder();
            sb.AppendLine("==================== Startup " + processStart.ToString("yyyy-MM-dd HH:mm:ss") + ", optimizations " + (Optimizations.Applied ? "ON" : "OFF") + ", " + mods.Count + " mods, game "
                + VersionControl.CurrentVersionStringWithRev + ", .NET " + Environment.Version + ", " + Environment.ProcessorCount + " CPU threads");
            sb.AppendLine("  " + HardwareInfo.Describe());
            sb.AppendLine($"  Process start to main menu: {menuAt:0.00} s (all threads used {cpu.TotalSeconds:0.0} s of CPU in that time, {cpu.TotalSeconds / Math.Max(0.01, menuAt):0.0} on average)");
            sb.AppendLine($"  Before any mod's code ran (engine, graphics, mod list, assemblies, the mods' other content): {ctorAt:0.00} s");
            sb.AppendLine($"  From then to the main menu: {menuAt - ctorAt:0.00} s (CPU {(cpu - cpuAtCtor).TotalSeconds:0.0} s)");
            List<(string name, double startS, double ms)> st; lock (L) st = stages.OrderBy(x => x.startS).ToList();
            sb.AppendLine("  Loading stages (start, seconds after the process started; then how long):");
            double covered = 0, lastEnd = ctorAt;
            foreach (var g in st.GroupBy(x => x.name).Select(g => (name: g.Key, start: g.Min(x => x.startS), ms: g.Sum(x => x.ms), n: g.Count())).OrderBy(x => x.start))
                sb.AppendLine($"    {g.start,7:0.00}  {g.ms / 1000,7:0.00} s  {g.name}{(g.n > 1 ? " (" + g.n + " calls)" : "")}");
            // time not inside any timed stage (stages can be inside one another, so walk the intervals)
            foreach (var x in st.Where(x => !x.name.StartsWith("  ")).OrderBy(x => x.startS))
            {
                double s = Math.Max(x.startS, lastEnd), e = x.startS + x.ms / 1000;
                if (e > s) { covered += e - s; lastEnd = e; }
            }
            sb.AppendLine($"    Not in any of those (the loading screen, mod classes, def resolving, textures, the work queued for the end): {Math.Max(0, menuAt - ctorAt - covered):0.00} s");
            // where exactly nothing is timed: between which two stages
            {
                double end = ctorAt; string before = "the mods' classes"; var gaps = new List<(double s, double at, string what)>(); foreach (var x in st.Where(x => !x.name.StartsWith("  ")).OrderBy(x => x.startS).Append((name: "the main menu", startS: menuAt, ms: 0.0)))
                { if (x.startS - end > 0.03) gaps.Add((x.startS - end, end, before == "static data reset (after resolving)" && x.name == "key bindings" && Prefs.DevMode ? "the game checks all defs for mistakes (only with development mode on)" : $"between \"{before}\" and \"{x.name}\"")); double e = x.startS + x.ms / 1000; if (e > end) { end = e; before = x.name; } }
                if (gaps.Count > 0) sb.AppendLine("    Of that: " + string.Join("; ", gaps.OrderByDescending(g => g.s).Take(8).Select(g => $"{g.s:0.00} s at {g.at:0.00}: {g.what}")));
            }
            Dictionary<string, double> pf; int ops; lock (L) { pf = new Dictionary<string, double>(patchMsByFile); ops = patchOps; }
            var byMod = new Dictionary<string, double>();
            if (ops > 0)
            {
                foreach (var kv in pf)
                {
                    string modName = "?"; int best = -1;
                    foreach (var m in mods)
                    {
                        string root = m.RootDir ?? "";
                        if (root.Length > best && kv.Key.StartsWith(root, StringComparison.OrdinalIgnoreCase)) { best = root.Length; modName = m.Name; }
                    }
                    byMod.TryGetValue(modName, out var v); byMod[modName] = v + kv.Value;
                }
                sb.AppendLine($"  XML patches: {ops:N0} operations, {pf.Values.Sum() / 1000:0.00} s; by mod: " + string.Join(", ", byMod.OrderByDescending(k => k.Value).Take(15).Select(k => k.Key + " " + (k.Value / 1000).ToString("0.00") + " s")));
                sb.AppendLine("    slowest files: " + string.Join(", ", pf.OrderByDescending(k => k.Value).Take(8).Select(k => (k.Key.StartsWith("? ") ? k.Key.Trim() : Path.GetFileName(k.Key)) + " " + (k.Value / 1000).ToString("0.00") + " s")));
            }
            List<(Type t, double ms)> cc; lock (L) cc = cctors.ToList();
            if (cc.Count > 0)
            {
                var asmToMod = new Dictionary<Assembly, string>();
                foreach (var m in mods) foreach (var a in m.assemblies?.loadedAssemblies ?? new List<Assembly>()) asmToMod[a] = m.Name;
                string Who(Type t) => t == null ? "?" : asmToMod.TryGetValue(t.Assembly, out var n) ? n : t.Assembly.GetName().Name;
                sb.AppendLine($"  Static constructors: {cc.Count:N0}, {cc.Sum(x => x.ms) / 1000:0.00} s; by mod: " + string.Join(", ", cc.GroupBy(x => Who(x.t)).Select(g => (g.Key, ms: g.Sum(x => x.ms))).OrderByDescending(x => x.ms).Take(10).Select(x => x.Key + " " + (x.ms / 1000).ToString("0.00") + " s")));
                sb.AppendLine("    slowest: " + string.Join(", ", cc.OrderByDescending(x => x.ms).Take(10).Select(x => (x.t?.FullName ?? "?") + " (" + Who(x.t) + ") " + (x.ms / 1000).ToString("0.00") + " s")));
            }
            {
                var byClass = new Dictionary<string, double>(); var modOf = new Dictionary<Assembly, string>(); foreach (var m in mods) foreach (var x in m.assemblies?.loadedAssemblies ?? new List<Assembly>()) modOf[x] = m.Name; foreach (var x in cc) if (x.t != null && modOf.TryGetValue(x.t.Assembly, out var n)) { byClass.TryGetValue(n, out var v); byClass[n] = v + x.ms; }
                double G(Dictionary<string, double> d, string n) => d.TryGetValue(n, out var v) ? v : 0; var rows = mods.Select(m => m.Name).Distinct().Select(n => (n, content: G(contentMs, n), own: G(classMs, n), xml: G(byMod, n), statics: G(byClass, n))).Select(x => (x.n, x.content, x.own, x.xml, x.statics, all: x.content + x.own + x.xml + x.statics)).OrderByDescending(x => x.all).ToList();
                sb.AppendLine($"  Mod by mod, ms (pictures, sounds and texts + its own class + XML patches + static constructors): " + string.Join("; ", rows.Take(20).Select(x => $"{x.n} {x.all:0} ({x.content:0} + {x.own:0} + {x.xml:0} + {x.statics:0})")));
                try
                {
                    var queued = new Dictionary<string, double>(); lock (L) foreach (var q in queuedMs) { string n = modOf.TryGetValue(q.Key, out var o) ? o : q.Key == typeof(Verse.Pawn).Assembly ? "(the game)" : q.Key.GetName().Name; queued.TryGetValue(n, out var v); queued[n] = v + q.Value; }
                    var defs = new Dictionary<string, int>(); foreach (var m in mods) { defs.TryGetValue(m.Name, out int k); defs[m.Name] = k + m.AllDefs.Count(); } string T(double z) => z.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture); var ids = mods.GroupBy(m => m.Name).ToDictionary(g => g.Key, g => g.First().PackageIdPlayerFacing); var by = cc.Where(x => x.t != null && modOf.ContainsKey(x.t.Assembly)).GroupBy(x => modOf[x.t.Assembly]).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.ms).First());
                    var lines = rows.Select(x => (x, q: G(queued, x.n))).OrderByDescending(x => x.x.all + x.q).Select(x => string.Join("\t", x.x.n.Replace('\t', ' '), ids.TryGetValue(x.x.n, out var id) ? id : "", T(x.x.all + x.q), T(x.x.content), T(x.x.own), T(x.x.xml), T(x.x.statics), T(x.q), defs.TryGetValue(x.x.n, out int k) ? k : 0, by.TryGetValue(x.x.n, out var b) ? b.t.FullName + " " + T(b.ms) : ""));
                    Directory.CreateDirectory(Bench.Folder); File.WriteAllText(Path.Combine(Bench.Folder, "StartupMods.tsv"), "# start\t" + processStart.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + "\tto_menu_s\t" + T((DateTime.Now - processStart).TotalSeconds) + "\tgame_jobs_for_the_end_ms\t" + T(G(queued, "(the game)")) + "\nmod\tid\tall_ms\tpictures_sounds_texts_ms\town_class_ms\txml_patches_ms\tstatic_constructors_ms\tjobs_for_the_end_ms\tdefinitions\tslowest_constructor\n" + string.Join("\n", lines) + "\n");
                }
                catch (Exception e) { sb.AppendLine("  (the table of all mods couldn't be written: " + e.Message + ")"); }
                if (Night.Active) Night.Write(Path.Combine(Night.Dir, $"mods_by_time_{DateTime.Now:HHmm}_{mods.Count}_mods.tsv"), "mod\tall_ms\tpictures_sounds_texts_ms\town_class_ms\txml_patches_ms\tstatic_constructors_ms\n" + string.Join("\n", rows.Select(x => $"{x.n}\t{Night.N(x.all, "0.0")}\t{Night.N(x.content, "0.0")}\t{Night.N(x.own, "0.0")}\t{Night.N(x.xml, "0.0")}\t{Night.N(x.statics, "0.0")}")) + "\n");
            }
            sb.AppendLine("  Garbage collector while loading: " + gcNote);
            sb.AppendLine($"  Garbage collector from the mod's start to the menu: {GC.CollectionCount(0) - g0} collections ({GC.CollectionCount(1) - g1} gen 1, {GC.CollectionCount(2) - g2} full), paused {(GC.GetTotalPauseDuration() - pause0).TotalMilliseconds:0} ms, allocated {(GC.GetTotalAllocatedBytes() - alloc0) >> 20:N0} MB, heap now {GC.GetGCMemoryInfo().HeapSizeBytes >> 20:N0} MB");
            var took = Optimizations.took; if (took.Count > 0) sb.AppendLine($"  This mod's patches: {took.Sum(x => x.ms):0} ms in {took.Count} groups; longest: " + string.Join(", ", took.OrderByDescending(x => x.ms).Take(8).Select(x => $"{x.name} {x.ms:0}")));
            foreach (var x in new[] { SoundsAhead.Report(), FilesAhead.Report(), ModStarts.Report(), WarmCode.Report() }) if (x != "") sb.AppendLine("  " + char.ToUpper(x[0]) + x.Substring(1));
            sb.AppendLine($"  Code made while it was needed: main thread {WarmCode.MineMs:0} ms; all threads, improved versions included, {WarmCode.AllMs:0} ms for {WarmCode.AllMethods:N0} methods");
            if (notFound.Count > 0) sb.AppendLine("  Not timed (not found in this game version): " + string.Join(", ", notFound));
            if (recording.Length > 0) sb.AppendLine("  Recording: " + recording);
            Directory.CreateDirectory(Bench.Folder);
            File.AppendAllText(ReportPath, sb.ToString());
            Log.Message($"[Gone to Plaid] Startup took {menuAt:0.0} s to the main menu ({ctorAt:0.0} s before mods' code ran). Details: {Shown.Path(ReportPath)}");
        }
    }
}
