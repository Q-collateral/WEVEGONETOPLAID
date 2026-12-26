using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace GoneToPlaid.Benchmark
{
    // Where the time goes, sorted by what it is spent on: by job, by think node, by work giver, by kind of thing, by need, by window, by layer of the map and so on.
    // Every timed call knows what was timed inside it, so each entry has its own time (without what is inside) and its whole time. Kept apart: inside ticks, between
    // ticks (drawing, interface), and on other cores. The cost of timing itself is measured and taken off. A log keeps what the slowest ticks and frames were busy with.
    // Two sets of timers: the light one (the parts of a tick and of a frame, the things ticked) costs about 1% of a tick; the full one makes the game much slower, so
    // only its shares count, not its totals.
    public static class KindTimes
    {
        public enum G { Part, Thing, Job, JobCheck, Think, Giver, Work, Need, Hediff, HediffComp, Comp, Component, Thought, Stat, Alert, Window, Tab, LayerMade, LayerDrawn, DrawPrepare, DrawAhead, Draw, Label, Print, Lord, World, Incident, Quest, GenStep, Verb, Hit, Gene, Condition, Gizmo, Column }
        static readonly string[] groupNames = { "parts of the game", "things ticked, by kind", "jobs being done, by job", "asking whether a job should stop, by job", "choosing what to do: nodes of the think tree", "choosing what to do: job givers", "looking for work, by work giver", "needs", "health conditions", "parts of health conditions", "parts of things (comps)", "components of map, world and game", "thoughts", "stats worked out", "alerts", "windows", "tabs of the selected thing", "layers of map pieces made", "layers of map pieces drawn", "moving things made ready to draw", "moving things worked out ahead of drawing", "moving things drawn", "labels over things", "things put into map pieces", "groups with a plan (lords)", "world objects", "events", "quests", "steps of making a map or world", "attacks", "hits", "genes", "game conditions and weather", "buttons of selected things", "columns of tables" };
        static readonly int GN = groupNames.Length; const int Buckets = 3; static readonly string[] bucketNames = { "INSIDE TICKS", "BETWEEN TICKS (drawing, interface)", "ON OTHER CORES" };

        public static volatile bool On; static int mainThread; static bool inTick;
        struct Cell { public int no, calls; public long self, longest; }
        sealed class Row { public readonly long[] calls = new long[Buckets], total = new long[Buckets], self = new long[Buckets], kidCalls = new long[Buckets], bytes = new long[Buckets], longest = new long[Buckets]; public int deep; public Cell a, b; public readonly long[] slowSelf = new long[2], slowCalls = new long[2]; }
        struct Frame { public int key, kidCalls; public long t0, kids, b0, kidBytes; public Thing who; }
        sealed class Col { public bool main; public Frame[] st = new Frame[256]; public int d; public Row[] rows = new Row[4096]; public readonly Dictionary<object, int>[] keys = new Dictionary<object, int>[64]; }
        [ThreadStatic] static Col col; static readonly List<Col> cols = new List<Col>(); static readonly object L = new object();
        sealed class ByRef : IEqualityComparer<object> { public static readonly ByRef I = new ByRef(); public new bool Equals(object x, object y) => ReferenceEquals(x, y); public int GetHashCode(object o) => RuntimeHelpers.GetHashCode(o); }
        static readonly List<(G g, object key)> all = new List<(G, object)>(); static readonly Dictionary<object, int>[] known = new Dictionary<object, int>[64];

        static Col New() { var c = new Col { main = Thread.CurrentThread.ManagedThreadId == mainThread }; lock (L) cols.Add(c); return col = c; }
        static int KeyOf(Col c, int g, object key)
        {
            var d = c.keys[g] ??= new Dictionary<object, int>(ByRef.I); if (d.TryGetValue(key, out int k)) return k;
            lock (L) { var e = known[g] ??= new Dictionary<object, int>(ByRef.I); if (!e.TryGetValue(key, out k)) { k = all.Count; all.Add(((G)g, key)); e[key] = k; } } d[key] = k; return k;
        }
        internal static int Push(G g, object key, Thing who = null)
        {
            if (!On || key == null) return -1; var c = col ?? New(); int k = KeyOf(c, (int)g, key); if (k >= c.rows.Length) Array.Resize(ref c.rows, k * 2); (c.rows[k] ??= new Row()).deep++;
            if (c.d == c.st.Length) Array.Resize(ref c.st, c.d * 2); ref var f = ref c.st[c.d]; f.key = k; f.kidCalls = 0; f.kids = f.kidBytes = 0; f.who = who; f.b0 = GC.GetAllocatedBytesForCurrentThread(); f.t0 = Stopwatch.GetTimestamp(); return c.d++;
        }
        internal static void Pop(int at)
        {
            long now = Stopwatch.GetTimestamp(); var c = col; if (c == null) return; long by = GC.GetAllocatedBytesForCurrentThread();
            while (c.d > at)
            {
                ref var f = ref c.st[--c.d]; long dt = now - f.t0, self = dt - f.kids, all = by - f.b0; var r = c.rows[f.key]; if (r == null) { f.who = null; continue; } int b = !c.main ? 2 : inTick ? 0 : 1; r.deep--; r.calls[b]++; if (r.deep <= 0) { r.deep = 0; r.total[b] += dt; } r.self[b] += self; r.kidCalls[b] += f.kidCalls; r.bytes[b] += all - f.kidBytes; if (dt > r.longest[b]) r.longest[b] = dt;
                if (c.main)
                {
                    var w = inTick ? tick : frame; ref var x = ref (inTick ? ref r.a : ref r.b); if (x.no != w.no) { x.no = w.no; x.self = x.longest = 0; x.calls = 0; w.touched.Add(f.key); } x.self += self; x.calls++; if (dt > x.longest) x.longest = dt;
                    if (f.who != null) { if (dt > w.bigT) { w.bigT = dt; w.big = f.who; } f.who = null; }
                }
                else f.who = null;
                if (c.d > 0) { ref var p = ref c.st[c.d - 1]; p.kids += dt; p.kidCalls++; p.kidBytes += all; }
            }
        }

        // ---------------------------------------------------------------- the log of slow ticks and frames
        sealed class Slow { public int at; public double ms, gc, jit; public int g0, g1, g2, made; public double kb; public string big, top; }
        sealed class Win
        {
            public readonly string what; public readonly int i; public Win(string w, int n) { what = w; i = n; }
            public int no = 1; public readonly List<int> touched = new List<int>(512); public long t0, pause0, jit0, bytes0; public int c0, c1, c2, made0; public readonly List<float> each = new List<float>(1 << 14); public double middle; public Thing big; public long bigT; public readonly List<Slow> slow = new List<Slow>(); public int slowN; public double slowMs, slowGc, slowJit;
            public void Start() { no++; touched.Clear(); big = null; bigT = 0; pause0 = GC.GetTotalPauseDuration().Ticks; c0 = GC.CollectionCount(0); c1 = GC.CollectionCount(1); c2 = GC.CollectionCount(2); jit0 = JitInfo.GetCompilationTime(false).Ticks; made0 = (int)JitInfo.GetCompiledMethodCount(false); bytes0 = GC.GetTotalAllocatedBytes(false); t0 = Stopwatch.GetTimestamp(); }
            public void End(double ms, int at)
            {
                each.Add((float)ms); int n = each.Count; if (n == 64 || n % 128 == 0) { var a = each.GetRange(Math.Max(0, n - 256), Math.Min(256, n)); a.Sort(); middle = a[a.Count / 2]; } if (n <= 64 || ms <= Math.Max(middle * 1.6, middle + 1.5)) return;
                var s = new Slow { at = at, ms = ms, gc = (GC.GetTotalPauseDuration().Ticks - pause0) / 10000.0, g0 = GC.CollectionCount(0) - c0, g1 = GC.CollectionCount(1) - c1, g2 = GC.CollectionCount(2) - c2, jit = (JitInfo.GetCompilationTime(false).Ticks - jit0) / 10000.0, made = (int)JitInfo.GetCompiledMethodCount(false) - made0, kb = (GC.GetTotalAllocatedBytes(false) - bytes0) / 1024.0 };
                slowN++; slowMs += ms; slowGc += s.gc; slowJit += s.jit; var c = col; foreach (int k in touched) { var r = c.rows[k]; if (r == null) continue; ref var x = ref (i == 0 ? ref r.a : ref r.b); r.slowSelf[i] += x.self; r.slowCalls[i] += x.calls; }
                if (slow.Count >= 400) { if (ms <= slow[slow.Count - 1].ms) return; slow.RemoveAt(slow.Count - 1); }
                s.big = big == null ? "" : Say(big) + " " + Ms(bigT).ToString("0.00", Inv); s.top = string.Join(", ", touched.Select(k => (k, x: i == 0 ? c.rows[k].a : c.rows[k].b)).OrderByDescending(p => p.x.self).Take(9).Select(p => $"{Name(p.k)} {Ms(p.x.self).ToString("0.00", Inv)} ({p.x.calls}x{(p.x.calls > 1 ? ", longest " + Ms(p.x.longest).ToString("0.00", Inv) : "")})")); int j = slow.Count; while (j > 0 && slow[j - 1].ms < ms) j--; slow.Insert(j, s);
            }
            public void Zero() { no++; touched.Clear(); each.Clear(); slow.Clear(); slowN = 0; slowMs = slowGc = slowJit = 0; middle = 0; big = null; bigT = 0; }
        }
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture; static readonly Win tick = new Win("tick", 0), frame = new Win("frame, without its ticks", 1); static long tickTime, lastFrame;
        static string Say(Thing t) { try { return t is Pawn p ? $"{p.LabelShort} ({p.kindDef?.defName}, {p.CurJobDef?.defName ?? "no job"})" : t.def.defName; } catch { return "?"; } }
        static double Ms(long t) => t * 1000.0 / Stopwatch.Frequency;

        static void TickPre(out int __state) { __state = -1; if (!On || Thread.CurrentThread.ManagedThreadId != mainThread) return; inTick = true; tick.Start(); __state = Push(G.Part, "Verse.TickManager.DoSingleTick"); }
        static void TickFin(int __state) { if (__state < 0) return; Pop(__state); long dt = Stopwatch.GetTimestamp() - tick.t0; tickTime += dt; int at = 0; try { at = Find.TickManager.TicksGame; } catch { } if (On) tick.End(Ms(dt), at); inTick = false; }
        // once a frame, always from the same place
        public static void FrameEdge() { if (!On) return; long now = Stopwatch.GetTimestamp(); if (lastFrame != 0) frame.End(Ms(now - lastFrame - tickTime), UnityEngine.Time.frameCount); lastFrame = now; tickTime = 0; frame.Start(); }

        // ---------------------------------------------------------------- the timers
        const int None = -1;
        static void P_Thing(Thing __instance, out int __state) => __state = On ? Push(G.Thing, Kind(__instance), __instance) : None;
        static object Kind(Thing t) => t is Pawn p ? (object)p.kindDef ?? p.def : t.def;
        static void P_Job(JobDriver __instance, out int __state) => __state = On ? Push(G.Job, __instance.job?.def) : None;
        static void P_JobCheck(JobDriver __instance, out int __state) => __state = On ? Push(G.JobCheck, __instance.job?.def) : None;
        static void P_Think(ThinkNode __instance, out int __state) => __state = On ? Push(G.Think, __instance.GetType()) : None;
        static void P_Giver(ThinkNode __instance, out int __state) => __state = On ? Push(G.Giver, __instance.GetType()) : None;
        static void P_Work(WorkGiver __instance, out int __state) => __state = On ? Push(G.Work, __instance.def) : None;
        static void P_Need(Need __instance, out int __state) => __state = On ? Push(G.Need, __instance.def) : None;
        static void P_Hediff(Hediff __instance, out int __state) => __state = On ? Push(G.Hediff, __instance.def) : None;
        static void P_HediffComp(object __instance, out int __state) => __state = On ? Push(G.HediffComp, __instance.GetType()) : None;
        static void P_Comp(object __instance, out int __state) => __state = On ? Push(G.Comp, __instance.GetType()) : None;
        static void P_Component(object __instance, out int __state) => __state = On ? Push(G.Component, __instance.GetType()) : None;
        static void P_Thought(ThoughtWorker __instance, out int __state) => __state = On ? Push(G.Thought, __instance.def) : None;
        static void P_Stat(StatWorker __instance, out int __state) => __state = On ? Push(G.Stat, statOf(__instance)) : None;
        static void P_Alert(object __instance, out int __state) => __state = On ? Push(G.Alert, __instance.GetType()) : None;
        static void P_Window(object __instance, out int __state) => __state = On ? Push(G.Window, __instance.GetType()) : None;
        static void P_Tab(object __instance, out int __state) => __state = On ? Push(G.Tab, __instance.GetType()) : None;
        static void P_LayerMade(object __instance, out int __state) => __state = On ? Push(G.LayerMade, __instance.GetType()) : None;
        static void P_LayerDrawn(object __instance, out int __state) => __state = On ? Push(G.LayerDrawn, __instance.GetType()) : None;
        static void P_Draw(Thing __instance, DrawPhase phase, out int __state) => __state = On ? Push(phase == DrawPhase.Draw ? G.Draw : phase == DrawPhase.ParallelPreDraw ? G.DrawAhead : G.DrawPrepare, Kind(__instance)) : None;
        static void P_Label(Thing __instance, out int __state) => __state = On ? Push(G.Label, Kind(__instance)) : None;
        static void P_Print(Thing __instance, out int __state) => __state = On ? Push(G.Print, Kind(__instance)) : None;
        static void P_Lord(object __instance, out int __state) => __state = On ? Push(G.Lord, __instance.GetType()) : None;
        static void P_World(object __instance, out int __state) => __state = On ? Push(G.World, __instance.GetType()) : None;
        static void P_Incident(IncidentWorker __instance, out int __state) => __state = On ? Push(G.Incident, __instance.def) : None;
        static void P_Quest(object __instance, out int __state) => __state = On ? Push(G.Quest, __instance.GetType()) : None;
        static void P_GenStep(object __instance, out int __state) => __state = On ? Push(G.GenStep, __instance is GenStep s && s.def != null ? (object)s.def : __instance.GetType()) : None;
        static void P_Verb(object __instance, out int __state) => __state = On ? Push(G.Verb, __instance.GetType()) : None;
        static void P_Hit(object __instance, out int __state) => __state = On ? Push(G.Hit, __instance is Thing t ? (object)t.def : __instance.GetType()) : None;
        static void P_Gene(Gene __instance, out int __state) => __state = On ? Push(G.Gene, __instance.def) : None;
        static void P_Condition(object __instance, out int __state) => __state = On ? Push(G.Condition, __instance.GetType()) : None;
        static void P_Gizmo(object __instance, out int __state) => __state = On ? Push(G.Gizmo, __instance.GetType()) : None;
        static void P_Column(object __instance, out int __state) => __state = On ? Push(G.Column, __instance.GetType()) : None;
        static readonly AccessTools.FieldRef<StatWorker, StatDef> statOf = AccessTools.FieldRefAccess<StatWorker, StatDef>("stat");
        static void Fin(int __state) { if (__state >= 0) Pop(__state); }

        // one patch class for each named method, so the timer knows which it is without asking
        struct S0 { } struct S1 { } struct S2 { } struct S3 { } struct S4 { } struct S5 { } struct S6 { } struct S7 { } struct S8 { } struct S9 { } struct SA { } struct SB { } struct SC { } struct SD { } struct SE { } struct SF { }
        static readonly Type[] marks = { typeof(S0), typeof(S1), typeof(S2), typeof(S3), typeof(S4), typeof(S5), typeof(S6), typeof(S7), typeof(S8), typeof(S9), typeof(SA), typeof(SB), typeof(SC), typeof(SD), typeof(SE), typeof(SF) };
        static class Part<A, B, C> { public static object key; public static void Pre(out int __state) => __state = On ? Push(G.Part, key) : None; public static void Fin(int __state) { if (__state >= 0) Pop(__state); } }
        static int parts;

        static Harmony h; static readonly HashSet<MethodBase> put = new HashSet<MethodBase>(); public static int patched; public static readonly List<string> problems = new List<string>(); static int level; public static double PutSeconds;
        static bool Try(MethodBase m, HarmonyMethod pre, HarmonyMethod fin) { try { h.Patch(m, prefix: pre, finalizer: fin); patched++; return true; } catch (Exception e) { if (problems.Count < 60) problems.Add(m.DeclaringType?.Name + "." + m.Name + ": " + (e.InnerException ?? e).Message.Split('\n')[0]); return false; } }
        static int Size(MethodBase m) { try { return m.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0; } catch { return 0; } }
        static HarmonyMethod Pre(Type t, string n) => new HarmonyMethod(AccessTools.Method(t, n)) { priority = Priority.First + 200 }; static HarmonyMethod Post(Type t, string n) => new HarmonyMethod(AccessTools.Method(t, n)) { priority = Priority.Last - 200 };

        // every method of these names in a class and in all classes made from it
        static void Kinds(string prefix, string type, params string[] names)
        {
            var t = Named.Type(type); if (t == null) { problems.Add("no class " + type); return; } var pre = Pre(typeof(KindTimes), prefix); var fin = Post(typeof(KindTimes), nameof(Fin)); int n = 0;
            foreach (var ty in new[] { t }.Concat(t.AllSubclasses())) { if (ty.ContainsGenericParameters) continue; foreach (var m in ty.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) if (names.Contains(m.Name) && !m.IsAbstract && !m.ContainsGenericParameters && Size(m) > 3 && put.Add(m) && Try(m, pre, fin)) n++; }
            if (n == 0) problems.Add("nothing to time: " + type + " " + string.Join("/", names));
        }
        static void One(MethodBase m)
        {
            if (m == null || !put.Add(m)) return; int i = parts++; if (i >= 4096) { problems.Add("too many parts"); return; } var t = typeof(Part<,,>).MakeGenericType(marks[i >> 8 & 15], marks[i >> 4 & 15], marks[i & 15]); t.GetField("key").SetValue(null, m.DeclaringType.FullName + "." + m.Name); Try(m, Pre(t, "Pre"), Post(t, "Fin"));
        }
        static readonly HashSet<string> dull = new HashSet<string> { "Gen", "GenTicks", "GenText", "Log", "Rand", "Find", "Current", "ProfilerBlock", "DeepProfiler", "ModsConfig", "Prefs", "UnityData", "Scribe", "Scribe_Values", "Scribe_References", "Scribe_Deep", "Scribe_Collections", "Scribe_Defs", "Scribe_TargetInfo", "GenCollection", "IntVec3", "Rot4", "GenMath", "DebugSettings", "DebugViewSettings", "ColoredText", "Translator", "GenList", "ThingOwnerUtility", "DefDatabase", "SimplePool", "KeyBindingDef", "TickManager" };
        // what the named methods call, one step down: read from their code, so nothing is forgotten when the game changes
        static void PartsOf(params string[] containers)
        {
            foreach (var s in containers)
            {
                int c = s.IndexOf(':'); var t = AccessTools.TypeByName(s.Substring(0, c)); var ms = t?.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(m => m.Name == s.Substring(c + 1) && !m.IsAbstract && !m.ContainsGenericParameters).ToList(); if (ms == null || ms.Count == 0) { problems.Add("not in this game: " + s); continue; }
                foreach (var m in ms)
                {
                    One(m); List<MethodBase> called; try { called = PatchProcessor.ReadMethodBody(m).Select(x => x.Value).OfType<MethodInfo>().Cast<MethodBase>().Distinct().ToList(); } catch (Exception e) { problems.Add("can't read " + s + ": " + e.Message); continue; }
                    foreach (var k in called) { var d = k.DeclaringType; if (d == null || d.Assembly != typeof(Thing).Assembly || d.IsValueType || d.ContainsGenericParameters || d.IsGenericType || k.IsAbstract || k.IsSpecialName || k.ContainsGenericParameters || k.IsGenericMethod || dull.Contains(d.Name) || typeof(Delegate).IsAssignableFrom(d)) continue; int size = Size(k); bool big = size >= 24 || size >= 8 && (k.Name.Contains("Tick") || k.Name.Contains("Update") || k.Name.Contains("OnGUI") || k.Name.Contains("Draw") || k.Name.Contains("Render")); if (big) One(k); }
                }
            }
        }

        static readonly string[] light = { "Verse.TickManager:DoSingleTick", "Verse.TickManager:TickManagerUpdate", "Verse.Map:MapPreTick", "Verse.Map:MapPostTick", "RimWorld.Planet.World:WorldTick", "RimWorld.Planet.World:WorldPostTick", "Verse.Game:UpdatePlay", "Verse.Map:MapUpdate", "Verse.Root:Update", "Verse.Root_Play:Update", "Verse.Root:OnGUI", "RimWorld.UIRoot_Play:UIRootOnGUI", "RimWorld.UIRoot_Play:UIRootUpdate", "RimWorld.MapInterface:MapInterfaceOnGUI_BeforeMainTabs", "RimWorld.MapInterface:MapInterfaceUpdate", "Verse.DynamicDrawManager:DrawDynamicThings", "Verse.PathFinder:PathFinderTick" };
        static readonly string[] full =
        {
            "Verse.Pawn:Tick", "Verse.Pawn:TickInterval", "Verse.TickList:Tick", "Verse.AI.Pawn_JobTracker:JobTrackerTick", "Verse.AI.Pawn_JobTracker:JobTrackerTickInterval", "Verse.AI.Pawn_JobTracker:DetermineNextJob", "Verse.AI.Pawn_JobTracker:StartJob", "Verse.AI.Pawn_JobTracker:EndCurrentJob", "Verse.AI.Pawn_JobTracker:TryFindAndStartJob", "Verse.AI.Pawn_JobTracker:CleanupCurrentJob",
            "Verse.AI.JobDriver:DriverTick", "Verse.AI.JobDriver:DriverTickInterval", "Verse.AI.JobDriver:TryActuallyStartNextToil", "RimWorld.JobGiver_Work:TryIssueJobPackage", "Verse.AI.Pawn_PathFollower:PatherTick", "Verse.AI.Pawn_PathFollower:TryEnterNextPathCell", "Verse.AI.Pawn_PathFollower:SetupMoveIntoNextCell", "Verse.AI.Pawn_PathFollower:StartPath", "Verse.AI.Pawn_PathFollower:NeedNewPath",
            "Verse.Pawn_HealthTracker:HealthTick", "Verse.Pawn_HealthTracker:HealthTickInterval", "Verse.Pawn_HealthTracker:PreApplyDamage", "Verse.Pawn_HealthTracker:PostApplyDamage", "Verse.AI.Pawn_MindState:MindStateTickInterval", "RimWorld.Pawn_NeedsTracker:NeedsTrackerTickInterval", "RimWorld.Need_Mood:NeedInterval", "RimWorld.Need_Food:NeedInterval", "RimWorld.Need_Beauty:CurrentInstantBeauty", "RimWorld.SituationalThoughtHandler:SituationalThoughtInterval", "RimWorld.SituationalThoughtHandler:CheckRecalculateMoodThoughts", "RimWorld.ThoughtHandler:ThoughtInterval", "RimWorld.PawnRecentMemory:RecentMemoryInterval",
            "Verse.Pawn_EquipmentTracker:EquipmentTrackerTick", "RimWorld.Pawn_ApparelTracker:ApparelTrackerTickInterval", "RimWorld.Pawn_InteractionsTracker:InteractionsTrackerTickInterval", "RimWorld.Pawn_StyleObserverTracker:StyleObserverTickInterval", "RimWorld.Pawn_SurroundingsTracker:SurroundingsTrackerTickInterval", "Verse.PathFinder:FindPathNow", "Verse.PathFinderMapData:GatherData", "Verse.Reachability:CanReach", "Verse.GenClosest:ClosestThingReachable", "Verse.GenClosest:ClosestThing_Global_Reachable", "RimWorld.StoreUtility:TryFindBestBetterStorageFor", "RimWorld.StoreUtility:TryFindBestBetterStoreCellFor", "RimWorld.FoodUtility:TryFindBestFoodSourceFor", "RimWorld.RestUtility:FindBedFor",
            "Verse.AI.Group.LordManager:LordManagerTick", "Verse.AI.Group.Lord:LordTick", "Verse.AI.AttackTargetFinder:BestAttackTarget", "Verse.AI.CastPositionFinder:TryFindCastPosition", "Verse.AI.AttackTargetsCache:GetPotentialTargetsFor", "Verse.RegionAndRoomUpdater:TryRebuildDirtyRegionsAndRooms", "RimWorld.ListerHaulables:ListerHaulablesTick", "RimWorld.SteadyEnvironmentEffects:SteadyEnvironmentEffectsTick", "RimWorld.WildPlantSpawner:WildPlantSpawnerTickInternal", "Verse.MapTemperature:MapTemperatureTick", "RimWorld.PowerNetManager:PowerNetsTick", "RimWorld.PowerNet:PowerNetTick", "RimWorld.WeatherManager:WeatherManagerTick", "Verse.WeatherManager:WeatherManagerTick",
            "RimWorld.Planet.WorldPawns:WorldPawnsTick", "RimWorld.Planet.WorldObjectsHolder:WorldObjectsHolderTick", "RimWorld.FactionManager:FactionManagerTick", "RimWorld.Storyteller:StorytellerTick", "RimWorld.QuestManager:QuestManagerTick", "RimWorld.StoryWatcher:StoryWatcherTick", "RimWorld.IdeoManager:IdeoManagerTick", "RimWorld.History:HistoryTick", "Verse.FleckManager:FleckManagerTick", "Verse.GenSpawn:Spawn", "Verse.Thing:SpawnSetup", "Verse.Thing:DeSpawn", "Verse.ThingWithComps:SpawnSetup", "Verse.Building:SpawnSetup", "Verse.Pawn:SpawnSetup",
            "Verse.UIRoot:UIRootOnGUI", "Verse.UIRoot:UIRootUpdate", "RimWorld.MapInterface:MapInterfaceOnGUI_AfterMainTabs", "RimWorld.Planet.World:WorldUpdate", "RimWorld.Planet.World:WorldOnGUI", "RimWorld.WorldInterface:WorldInterfaceOnGUI", "RimWorld.WorldInterface:WorldInterfaceUpdate", "RimWorld.Planet.WorldRenderer:DrawWorldLayers", "Verse.MapDrawer:DrawMapMesh", "Verse.MapDrawer:MapMeshDrawerUpdate_First", "Verse.Section:DrawSection", "Verse.Section:RegenerateDirtyLayers", "Verse.Section:TryUpdate", "Verse.PawnRenderer:DynamicDrawPhaseAt", "Verse.PawnRenderer:RenderPawnAt", "Verse.PawnRenderer:RenderPawnInternal", "Verse.PawnRenderer:ParallelPreRenderPawnAt", "Verse.PawnRenderer:ParallelGetPreRenderResults", "Verse.PawnRenderer:EnsureGraphicsInitialized", "Verse.PawnRenderTree:Draw", "Verse.PawnRenderTree:ParallelPreDraw", "Verse.Pawn:ProcessPostTickVisuals", "Verse.PostTickVisuals:ProcessPostTickVisuals",
            "RimWorld.ColonistBar:ColonistBarOnGUI", "RimWorld.ColonistBarColonistDrawer:DrawColonist", "RimWorld.PortraitsCache:PortraitsCacheUpdate", "RimWorld.GlobalControls:GlobalControlsOnGUI", "RimWorld.ResourceReadout:ResourceReadoutOnGUI", "RimWorld.AlertsReadout:AlertsReadoutOnGUI", "RimWorld.AlertsReadout:AlertsReadoutUpdate", "Verse.MouseoverReadout:MouseoverReadoutOnGUI", "Verse.ThingOverlays:ThingOverlaysOnGUI", "RimWorld.OverlayDrawer:DrawAllOverlays", "RimWorld.MainButtonsRoot:MainButtonsOnGUI", "RimWorld.InspectPaneUtility:InspectPaneOnGUI", "RimWorld.MainTabWindow_Inspect:DoPaneContents", "RimWorld.PawnTable:PawnTableOnGUI", "RimWorld.GizmoGridDrawer:DrawGizmoGrid", "RimWorld.SelectionDrawer:DrawSelectionOverlays", "Verse.WindowStack:WindowStackOnGUI", "Verse.WindowStack:WindowsUpdate", "Verse.FleckManager:FleckManagerDraw", "Verse.SkyManager:SkyManagerUpdate", "Verse.GlowGrid:GlowGridUpdate_First", "Verse.Sound.SoundRoot:Update", "Verse.CameraDriver:Update", "Verse.CameraDriver:CameraDriverOnGUI",
            "Verse.MapGenerator:GenerateMap", "Verse.MapGenerator:GenerateContentsIntoMap", "Verse.Map:ConstructComponents", "Verse.Map:FinalizeInit", "Verse.Map:FinalizeLoading", "Verse.Map:ExposeData", "Verse.Game:InitNewGame", "Verse.Game:LoadGame", "Verse.Game:FinalizeInit", "Verse.Game:ExposeData", "Verse.Game:ExposeSmallComponents", "RimWorld.Planet.World:ExposeData", "RimWorld.Planet.World:ExposeComponents", "Verse.Map:ExposeComponents", "Verse.GameDataSaveLoader:SaveGame", "Verse.ScribeSaver:FinalizeSaving", "Verse.ScribeLoader:FinalizeLoading", "Verse.MapDrawer:RegenerateEverythingNow", "RimWorld.Planet.WorldGenerator:GenerateWorld", "RimWorld.Planet.WorldGenerator:GeneratePlanetLayer",
        };

        // want: 1 the light set, 2 everything. Only at the main menu, with nothing running
        public static void Install(int want)
        {
            mainThread = Thread.CurrentThread.ManagedThreadId; if (level >= want) return; var clock = Stopwatch.StartNew(); h ??= new Harmony("wevegone.toplaid.kinds");
            if (level < 1)
            {
                var m = AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick)); put.Add(m); Try(m, Pre(typeof(KindTimes), nameof(TickPre)), Post(typeof(KindTimes), nameof(TickFin))); Kinds(nameof(P_Thing), "Verse.Thing", "DoTick"); PartsOf(light);
                // a method that does nothing, to learn what the timing itself costs
                var e = AccessTools.Method(typeof(KindTimes), nameof(Nothing)); var pre = Pre(typeof(Part<S0, S0, int>), "Pre"); Part<S0, S0, int>.key = "(nothing)"; Try(e, pre, Post(typeof(Part<S0, S0, int>), "Fin"));
            }
            if (want >= 2 && level < 2)
            {
                Kinds(nameof(P_Thing), "Verse.Thing", "TickLong"); Kinds(nameof(P_Job), "Verse.AI.JobDriver", "DriverTick", "DriverTickInterval"); Kinds(nameof(P_JobCheck), "Verse.AI.JobDriver", "CheckCurrentToilEndOrFail"); Kinds(nameof(P_Think), "Verse.AI.ThinkNode", "TryIssueJobPackage"); Kinds(nameof(P_Giver), "Verse.AI.ThinkNode_JobGiver", "TryGiveJob");
                Kinds(nameof(P_Work), "RimWorld.WorkGiver", "ShouldSkip", "NonScanJob", "PotentialWorkThingsGlobal", "PotentialWorkCellsGlobal", "HasJobOnThing", "HasJobOnCell", "JobOnThing", "JobOnCell", "GetPriority"); Kinds(nameof(P_Need), "RimWorld.Need", "NeedInterval"); Kinds(nameof(P_Hediff), "Verse.Hediff", "Tick", "TickInterval", "PostTick", "PostTickInterval"); Kinds(nameof(P_HediffComp), "Verse.HediffComp", "CompPostTick", "CompPostTickInterval");
                Kinds(nameof(P_Comp), "Verse.ThingComp", "CompTick", "CompTickInterval", "CompTickRare", "CompTickLong"); foreach (var (t, n) in new[] { ("Verse.MapComponent", "Map"), ("Verse.GameComponent", "Game"), ("RimWorld.Planet.WorldComponent", "World") }) Kinds(nameof(P_Component), t, n + "ComponentTick", n + "ComponentUpdate", n + "ComponentOnGUI", n + "ComponentDraw");
                Kinds(nameof(P_Thought), "RimWorld.ThoughtWorker", "CurrentStateInternal", "CurrentSocialStateInternal", "ShouldHaveThought"); Kinds(nameof(P_Stat), "RimWorld.StatWorker", "GetValueUnfinalized", "FinalizeValue"); Kinds(nameof(P_Alert), "RimWorld.Alert", "Recalculate", "GetReport"); Kinds(nameof(P_Window), "Verse.Window", "WindowOnGUI", "WindowUpdate"); Kinds(nameof(P_Tab), "Verse.InspectTabBase", "DoTabGUI", "TabUpdate");
                Kinds(nameof(P_LayerMade), "Verse.SectionLayer", "Regenerate"); Kinds(nameof(P_LayerDrawn), "Verse.SectionLayer", "DrawLayer"); Kinds(nameof(P_Draw), "Verse.Thing", "DynamicDrawPhaseAt"); Kinds(nameof(P_Label), "Verse.Thing", "DrawGUIOverlay"); Kinds(nameof(P_Print), "Verse.Thing", "Print"); Kinds(nameof(P_Lord), "Verse.AI.Group.LordToil", "LordToilTick", "UpdateAllDuties"); Kinds(nameof(P_Lord), "Verse.AI.Group.LordJob", "LordJobTick"); Kinds(nameof(P_Lord), "Verse.AI.Group.Trigger", "ActivateOn");
                Kinds(nameof(P_World), "RimWorld.Planet.WorldObject", "DoTick", "Draw"); Kinds(nameof(P_World), "RimWorld.Planet.WorldDrawLayerBase", "Render", "RegenerateNow"); Kinds(nameof(P_Incident), "RimWorld.IncidentWorker", "TryExecuteWorker"); Kinds(nameof(P_Quest), "RimWorld.QuestPartActivable", "QuestPartTick"); Kinds(nameof(P_GenStep), "Verse.GenStep", "Generate"); Kinds(nameof(P_GenStep), "RimWorld.Planet.WorldGenStep", "GenerateFresh"); Kinds(nameof(P_Verb), "Verse.Verb", "TryCastShot", "TryStartCastOn");
                Kinds(nameof(P_Hit), "Verse.Projectile", "Impact"); Kinds(nameof(P_Hit), "Verse.DamageWorker", "Apply"); Kinds(nameof(P_Gene), "Verse.Gene", "Tick", "TickInterval"); Kinds(nameof(P_Condition), "RimWorld.GameCondition", "GameConditionTick", "GameConditionDraw", "DoCellSteadyEffects"); Kinds(nameof(P_Gizmo), "Verse.Gizmo", "GizmoOnGUI"); Kinds(nameof(P_Column), "RimWorld.PawnColumnWorker", "DoCell", "DoHeader"); PartsOf(full);
            }
            level = want; PutSeconds = clock.Elapsed.TotalSeconds; Calibrate(); Log.Message($"[Gone to Plaid] Timers put on {patched:N0} methods in {PutSeconds:0.0} s{(problems.Count > 0 ? "; " + problems.Count + " not: " + string.Join("; ", problems.Take(25)) : "")}");
        }
        static double costIn, costOut;
        [MethodImpl(MethodImplOptions.NoInlining)] static void Nothing() { }
        static void Calibrate()
        {
            if (level < 1) return; const int N = 60000; bool was = On; On = true; double full = double.MaxValue, inside = double.MaxValue;
            for (int k = 0; k < 9; k++) { Zero(); long t = Stopwatch.GetTimestamp(); for (int i = 0; i < N; i++) Nothing(); t = Stopwatch.GetTimestamp() - t; long self = 0; lock (L) foreach (var c in cols) for (int q = 0; q < all.Count && q < c.rows.Length; q++) if (all[q].g == G.Part && (all[q].key as string) == "(nothing)" && c.rows[q] != null) self += c.rows[q].self[0] + c.rows[q].self[1]; if (k > 2) { full = Math.Min(full, t / (double)N); inside = Math.Min(inside, self / (double)N); } }
            costIn = inside; costOut = Math.Max(0, full - inside); On = was; Zero();
        }

        // ---------------------------------------------------------------- using them
        static void Zero() { lock (L) foreach (var c in cols) { Array.Clear(c.rows); if (c.d > 0) { for (int i = 0; i < c.d; i++) c.st[i].who = null; c.d = 0; } } tick.Zero(); frame.Zero(); inTick = false; tickTime = lastFrame = 0; }
        public static void Begin() { if (level == 0) return; On = false; Zero(); On = true; }
        public static void Stop() { On = false; inTick = false; tick.big = frame.big = null; }
        public static bool Full => level >= 2;

        static string Name(int k) { var (g, key) = all[k]; string s = key is string t ? Short(t) : key is Def d ? d.defName : key is Type y ? y.Name : key.ToString(); return s; }
        static string Short(string s) => s.Replace("RimWorld.Planet.", "").Replace("Verse.AI.Group.", "").Replace("Verse.AI.", "").Replace("Verse.Sound.", "").Replace("RimWorld.", "").Replace("Verse.", "");
        sealed class Sum { public int k; public G g; public double own, total, longest, kb, slowMore; public long calls; }
        static List<Sum> Gather(int b)
        {
            var l = new List<Sum>(); lock (L) for (int k = 0; k < all.Count; k++) { long calls = 0, self = 0, total = 0, kid = 0, bytes = 0, longest = 0; foreach (var c in cols) if (k < c.rows.Length && c.rows[k] is Row r) { calls += r.calls[b]; self += r.self[b]; total += r.total[b]; kid += r.kidCalls[b]; bytes += r.bytes[b]; longest = Math.Max(longest, r.longest[b]); } if (calls > 0) l.Add(new Sum { k = k, g = all[k].g, calls = calls, own = Math.Max(0, Ms((long)(self - calls * costIn - kid * costOut))), total = Ms(total), longest = Ms(longest), kb = bytes / 1024.0 }); }
            return l;
        }
        // per tick inside ticks, per frame between them; the whole table goes to a file, the biggest entries into the report
        public static string Report(string head, long ticks, long frames, string file, int top = 12, string per = null)
        {
            var sb = new StringBuilder($"      WHERE THE TIME GOES, {head}: {ticks:N0} ticks, {frames:N0} frames; {patched:N0} methods timed; the timing itself (taken off the own times) costs {(costIn + costOut) * 1e9 / Stopwatch.Frequency:0} ns a call\n"); var tsv = new StringBuilder("where\tgroup\tname\town ms per\twhole ms per\tcalls per\tµs each (own)\tlongest ms\tKB per\tcalls in all\n");
            for (int b = 0; b < Buckets; b++)
            {
                double n = Math.Max(1, per != null ? 1 : b == 0 ? ticks : b == 1 ? frames : Math.Max(ticks, frames)); string unit = per ?? (b == 0 ? "a tick" : b == 1 ? "a frame" : ticks >= frames ? "a tick" : "a frame"); var l = Gather(b); if (l.Count == 0) continue; double own = l.Sum(x => x.own); sb.Append($"       {bucketNames[b]}: {own / n:0.000} ms {unit} in {l.Sum(x => x.calls) / n:N0} timed calls, {l.Sum(x => x.kb) / n:0.0} KB\n");
                foreach (var x in l.OrderBy(x => (int)x.g).ThenByDescending(x => x.own)) tsv.AppendLine(string.Join("\t", bucketNames[b], groupNames[(int)x.g], Name(x.k), (x.own / n).ToString("0.######", Inv), (x.total / n).ToString("0.######", Inv), (x.calls / n).ToString("0.####", Inv), (x.own * 1000 / x.calls).ToString("0.###", Inv), x.longest.ToString("0.###", Inv), (x.kb / n).ToString("0.###", Inv), x.calls.ToString(Inv)));
                foreach (var g in l.GroupBy(x => x.g).OrderByDescending(g => g.Sum(x => x.own)))
                {
                    double go = g.Sum(x => x.own); if (go / n < (per != null ? 1 : 0.004)) continue; int show = g.Key == G.Part ? top * 3 : top; sb.Append($"        {groupNames[(int)g.Key]}: {go / n:0.000} ms ({go / Math.Max(1e-9, own) * 100:0}%), {g.Sum(x => x.calls) / n:0.#} calls, {g.Sum(x => x.kb) / n:0.0} KB. ");
                    sb.Append(string.Join("; ", g.OrderByDescending(x => x.own).Take(show).Where(x => x.own / n >= (per != null ? 0.5 : 0.001)).Select(x => $"{Name(x.k)} {x.own / n:0.000}{(x.total > x.own * 1.3 ? $" (with what is inside {x.total / n:0.000})" : "")} [{x.calls / n:0.##} x {x.own * 1000 / x.calls:0.0} µs]"))).Append('\n');
                }
            }
            Write(file, tsv.ToString()); return sb.ToString();
        }
        // the ticks and frames that took much longer than the middle one: what they were busy with, and what they have more of than the others
        public static string SlowReport(string file)
        {
            var sb = new StringBuilder(); var tsv = new StringBuilder("what\tat\tms\tmemory clean-up ms\tcollections (young/middle/full)\tcode made ms\tmethods made\tKB\tlongest single thing\tbusy with (own ms)\n");
            foreach (var w in new[] { tick, frame })
            {
                int n = w.each.Count; if (n < 65) continue; var a = w.each.ToArray(); Array.Sort(a); double P(double q) => a[Math.Min(n - 1, (int)(n * q))]; double sum = a.Sum(x => (double)x); sb.Append($"      SLOW: {w.what}: {n:N0} in all, middle {P(0.5):0.00} ms, 1 in 10 over {P(0.9):0.00}, 1 in 100 over {P(0.99):0.00}, 1 in 1000 over {P(0.999):0.00}, slowest {a[n - 1]:0.0}; {w.slowN:N0} much slower than the middle take {(sum > 0 ? w.slowMs / sum * 100 : 0):0.0}% of the time (memory clean-ups {w.slowGc:0} ms, code being made {w.slowJit:0} ms of their {w.slowMs:0} ms)\n");
                if (w.slowN > 0)
                {
                    var more = new List<(int k, double extra, double usual)>(); lock (L) foreach (var c in cols) if (c.main) for (int k = 0; k < all.Count && k < c.rows.Length; k++) { var r = c.rows[k]; if (r == null || r.calls[w.i] == 0) continue; double usual = n > w.slowN ? Ms(r.self[w.i] - r.slowSelf[w.i]) / (n - w.slowN) : 0, slow = Ms(r.slowSelf[w.i]) / w.slowN; more.Add((k, slow - usual, usual)); }
                    sb.Append($"        what a slow one has more of, ms: {string.Join(", ", more.OrderByDescending(x => x.extra).Take(14).Where(x => x.extra > 0.01).Select(x => $"{Name(x.k)} +{x.extra:0.00} (usually {x.usual:0.00})"))}\n");
                    foreach (var s in w.slow.Take(10)) sb.Append($"        {(w.i == 0 ? "tick" : "frame")} {s.at:N0}: {s.ms:0.0} ms{(s.gc > 0.05 ? $", memory clean-up {s.gc:0.0} ({s.g0}/{s.g1}/{s.g2})" : "")}{(s.jit > 0.05 ? $", {s.made} methods made {s.jit:0.0}" : "")}, {s.kb:N0} KB{(s.big != "" ? $"; longest thing: {s.big}" : "")}; busy with {s.top}\n");
                }
                foreach (var s in w.slow) tsv.AppendLine(string.Join("\t", w.what, s.at, s.ms.ToString("0.###", Inv), s.gc.ToString("0.###", Inv), s.g0 + "/" + s.g1 + "/" + s.g2, s.jit.ToString("0.###", Inv), s.made, s.kb.ToString("0", Inv), s.big, s.top));
            }
            Write(file, tsv.ToString()); return sb.ToString();
        }
        public static string Dir { get { var d = Path.Combine(Recorder.Folder(), "profile"); try { Directory.CreateDirectory(d); } catch { } return d; } }
        internal static void Write(string file, string text) { if (file == null) return; try { File.WriteAllText(Path.Combine(Dir, file), text); } catch (Exception e) { problems.Add("couldn't write " + file + ": " + e.Message); } }
    }
}
