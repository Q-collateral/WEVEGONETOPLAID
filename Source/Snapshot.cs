using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // Where a frame goes: the ticks, the map, the interface, the engine. Timed with one clock around each of a few methods that run once or a few times a frame, in the
    // same way for the base game and for the mod.
    public static class FrameSplit
    {
        // name, class, method, the part it lies in (-1: none)
        static readonly (string name, string type, string method, int inside)[] parts =
        {
            ("the game's ticks", "Verse.TickManager", "TickManagerUpdate", 13), ("the map", "Verse.Map", "MapUpdate", 13), ("changed pieces of the map made anew", "Verse.MapDrawer", "MapMeshDrawerUpdate_First", 1), ("ground, walls and plants", "Verse.MapDrawer", "DrawMapMesh", 1),
            ("pawns and other moving things", "Verse.DynamicDrawManager", "DrawDynamicThings", 1), ("small effects", "Verse.FleckManager", "FleckManagerDraw", 1), ("icons over things", "RimWorld.OverlayDrawer", "DrawAllOverlays", 1), ("pawns turned after the ticks", "Verse.PostTickVisuals", "ProcessPostTickVisuals", 1),
            ("sky", "Verse.SkyManager", "SkyManagerUpdate", 1), ("light", "Verse.GlowGrid", "GlowGridUpdate_First", 1), ("the interface", "Verse.Root", "OnGUI", 14), ("colonist bar", "RimWorld.ColonistBar", "ColonistBarOnGUI", 10), ("names and labels over things", "Verse.ThingOverlays", "ThingOverlaysOnGUI", 10),
            ("the game's whole update", "Verse.Root_Play", "Update", -1), ("the engine's picture", "Waylith.Rendering.FrameRenderer", "CaptureFrame", -1),
        };
        static readonly Dictionary<MethodBase, int> at = new Dictionary<MethodBase, int>(); static readonly long[] t = new long[parts.Length]; static readonly long[] sent = new long[parts.Length], sentAt = new long[parts.Length]; static long sentFrames, sentAll; static readonly System.Collections.ICollection commands = AccessTools.Field(Named.Type("Waylith.Rendering.MeshDrawSubmission"), "Commands")?.GetValue(null) as System.Collections.ICollection; static readonly int[] deep = new int[parts.Length]; static readonly List<string> missing = new List<string>(); static bool put;
        public static bool On; static long frames, all, last; static readonly List<double> each = new List<double>();
        public static void Install()
        {
            if (put) return; put = true; var h = new Harmony("wevegone.toplaid.framesplit");
            for (int i = 0; i < parts.Length; i++) try { var m = AccessTools.DeclaredMethod(Named.Type(parts[i].type), parts[i].method); if (m == null) { missing.Add(parts[i].name); continue; } at[m] = i; h.Patch(m, prefix: new HarmonyMethod(typeof(FrameSplit), nameof(Pre)) { priority = Priority.First }, finalizer: new HarmonyMethod(typeof(FrameSplit), nameof(Fin)) { priority = Priority.Last }); } catch (Exception e) { missing.Add(parts[i].name + " (" + e.Message + ")"); }
        }
        static void Pre(MethodBase __originalMethod, out long __state) { __state = 0; if (On && UnityData.IsInMainThread && at.TryGetValue(__originalMethod, out int i) && deep[i]++ == 0) { if (commands != null) { sentAt[i] = commands.Count; if (parts[i].method == "CaptureFrame") { sentFrames++; sentAll += commands.Count; } } __state = Stopwatch.GetTimestamp(); } }
        static void Fin(MethodBase __originalMethod, long __state) { if (!On || !UnityData.IsInMainThread || !at.TryGetValue(__originalMethod, out int i)) return; if (deep[i] > 0) deep[i]--; if (__state != 0) { t[i] += Stopwatch.GetTimestamp() - __state; if (commands != null) sent[i] += Math.Max(0, commands.Count - sentAt[i]); } }
        public static string Sent() => sentFrames == 0 ? "draw commands: not counted" : $"draw commands: {sentAll / (double)sentFrames:N0} a picture (" + string.Join(", ", Enumerable.Range(0, parts.Length).Where(i => sent[i] / sentFrames > 5 && parts[i].name != "the game's whole update" && parts[i].name != "the map").OrderByDescending(i => sent[i]).Select(i => $"{parts[i].name} {sent[i] / (double)sentFrames:N0}")) + ")";
        public static void Begin() { Array.Clear(sent); sentFrames = sentAll = 0; Array.Clear(t); Array.Clear(deep); frames = all = 0; last = 0; each.Clear(); On = true; ByTurns.Begin(t); }
        // called at the same place in every frame
        public static void Frame() { if (!On) return; long n = Stopwatch.GetTimestamp(); if (last != 0) { frames++; all += n - last; each.Add((n - last) * 1000.0 / Stopwatch.Frequency); ByTurns.Picture(t, n - last); } else Array.Clear(t); last = n; }
        // the longest parts since the last call (for a single slow picture)
        public static string Since() { double k = 1000.0 / Stopwatch.Frequency; var b = Enumerable.Range(0, parts.Length).Where(i => t[i] * k > 5).OrderByDescending(i => t[i]).Select(i => $"{parts[i].name} {t[i] * k:0}").ToList(); Array.Clear(t); return string.Join(", ", b); }
        public static void Stop() => On = false;
        public sealed class Result { public string turns = ""; public long frames; public double total, middle, slow, ticks, map, ui, engine, rest, update; public readonly List<(string name, double ms, int inside)> all = new List<(string, double, int)>(); public double Draw => total - ticks; }
        public static Result End()
        {
            On = false; var r = new Result { frames = frames, turns = ByTurns.End(parts.Select(p => p.name).ToArray()) }; if (frames == 0) return r; double F(long x) => x * 1000.0 / Stopwatch.Frequency / frames; var s = each.OrderBy(x => x).ToList(); r.total = F(all); r.middle = s[s.Count / 2]; r.slow = s[(int)(s.Count * 0.99)]; r.ticks = F(t[0]); r.map = F(t[1]); r.ui = F(t[10]); r.engine = Math.Max(0, F(t[14]) - r.ui); r.update = Math.Max(0, F(t[13]) - r.ticks - r.map); r.rest = Math.Max(0, r.total - F(t[13]) - F(t[14])); for (int i = 0; i < parts.Length; i++) r.all.Add((parts[i].name, F(t[i]), parts[i].inside)); return r;
        }
        public static string Text(Result r, string head)
        {
            if (r.frames == 0) return "        " + head + ": no frames\n"; string Sub(int of) => string.Join(", ", r.all.Where(x => x.inside == of).OrderByDescending(x => x.ms).Select(x => $"{x.name} {x.ms:0.00}"));
            return $"        {head}: {r.total:0.00} ms a frame ({r.frames:N0} frames; middle {r.middle:0.00}, slowest 1 in 100 over {r.slow:0.00}); ticks {r.ticks:0.00}, everything else {r.Draw:0.00}\n          the map {r.map:0.00} ({Sub(1)}); the interface {r.ui:0.00} ({Sub(10)}); the engine's picture {r.engine:0.00}; the rest of the game's update {r.update:0.00}; handing over and waiting {r.rest:0.00}{(missing.Count > 0 ? "; not timed: " + string.Join(", ", missing) : "")}\n" + r.turns;
        }
    }

    // A part switched off and on every few pictures within one run. Every fight goes its own way, so two runs can't show a small difference; here both ways
    // meet the same fight at nearly the same moment. Only for parts that give the same results as the game, or the fight itself would change.
    static class ByTurns
    {
        public static long Parts; static long full; static int state, left; static readonly long[][] sum = { new long[32], new long[32] }; static long[] was = new long[32]; static readonly long[] pictures = new long[2], ticks = new long[2], whole = new long[2]; static int tick0; static uint dice; static readonly List<(double tick, double rest)>[] blocks = { new List<(double, double)>(), new List<(double, double)>() }; static double bTick, bRest; static int bTicks, bPics;
        public static void Begin(long[] t) { if (Parts == 0) return; full = MapWork.Parts; state = 1; left = 5; dice = 12345; for (int i = 0; i < 2; i++) { Array.Clear(sum[i]); pictures[i] = ticks[i] = whole[i] = 0; blocks[i].Clear(); } Array.Clear(was); Array.Copy(t, was, t.Length); tick0 = Find.TickManager.TicksGame; bTick = bRest = 0; bTicks = bPics = 0; }
        public static void Picture(long[] t, long all)
        {
            if (Parts == 0) return; int now = Find.TickManager.TicksGame, n = now - tick0; tick0 = now; for (int i = 0; i < t.Length; i++) { sum[state][i] += t[i] - was[i]; } double k = 1000.0 / Stopwatch.Frequency, tk = (t[0] - was[0]) * k; Array.Copy(t, was, t.Length); pictures[state]++; ticks[state] += n; whole[state] += all; bTick += tk; bRest += all * k - tk; bTicks += n; bPics++;
            if (--left > 0) return; if (bTicks > 0) blocks[state].Add((bTick / bTicks, bRest / bPics)); bTick = bRest = 0; bTicks = bPics = 0; dice = dice * 1664525 + 1013904223; left = 4 + (int)(dice >> 16) % 5; state ^= 1; MapWork.Parts = state == 1 ? full : full & ~Parts;
        }
        public static string End(string[] names)
        {
            if (Parts == 0 || pictures[0] == 0 || pictures[1] == 0) { Parts = 0; return ""; } MapWork.Parts = full; double k = 1000.0 / Stopwatch.Frequency; double Per(int s, int i) => sum[s][i] * k / pictures[s]; string D(double off, double on, string f) => $"{off.ToString(f)} -> {on.ToString(f)} ({(on - off).ToString("+0.00;-0.00")})";
            int m = Math.Min(blocks[0].Count, blocks[1].Count); (double mean, double err) Pair(Func<(double tick, double rest), double> f) { var d = Enumerable.Range(0, m).Select(i => f(blocks[1][i]) - f(blocks[0][i])).ToArray(); double a = d.Average(), v = d.Sum(x => (x - a) * (x - a)) / Math.Max(1, m - 1); return (a, Math.Sqrt(v / Math.Max(1, m))); }
            var pt = Pair(x => x.tick); var pr = Pair(x => x.rest); Decide.Add(Parts, pt.mean, 2 * pt.err, pr.mean, 2 * pr.err, ticks[1] / (double)Math.Max(1, pictures[1]), pictures[0] + pictures[1]); var sb = new StringBuilder($"        BY TURNS, every 4 to 8 pictures, without -> with {PartsCompare.Names(Parts)}: {pictures[0]:N0} and {pictures[1]:N0} pictures, {ticks[0]:N0} and {ticks[1]:N0} ticks\n");
            sb.AppendLine($"          a tick {D(sum[0][0] * k / Math.Max(1, ticks[0]), sum[1][0] * k / Math.Max(1, ticks[1]), "0.000")} ms, from pairs next to each other {pt.mean:+0.000;-0.000} give or take {2 * pt.err:0.000}; a picture without its ticks {D((whole[0] - sum[0][0]) * k / pictures[0], (whole[1] - sum[1][0]) * k / pictures[1], "0.00")} ms, from pairs {pr.mean:+0.00;-0.00} give or take {2 * pr.err:0.00}");
            sb.AppendLine("          of the picture: " + string.Join(", ", Enumerable.Range(1, names.Length - 1).Where(i => Per(0, i) > 0.05).Select(i => $"{names[i]} {Per(0, i):0.00} -> {Per(1, i):0.00}"))); Parts = 0; return sb.ToString();
        }
    }

    // What the process holds: from the system, in the garbage collector's heap, in the engine's own memory, on the graphics card; and what of it is for drawing the map.
    public static class MemorySnap
    {
        public sealed class Snap
        {
            public string when = ""; public double committed, working, live, native, meshCopy, gpu, gpuMesh, gpuTargets, gpuTextures, gpuOther, lists; public long pieces, points, corners; public string gpuText = "", nativeText = "";
            // the parts that are there to draw: the pieces of the map on the card, the engine's copy of them, and the game's own lists they were made from
            public double Drawing => gpu + meshCopy + lists;
        }
        static object P(object o, string n) => o.GetType().GetProperty(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(o) ?? o.GetType().GetField(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(o);
        static readonly AccessTools.FieldRef<MapDrawer, Section[,]> sections = AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections"); static readonly AccessTools.FieldRef<Section, List<SectionLayer>> layers = AccessTools.FieldRefAccess<Section, List<SectionLayer>>("layers");

        public static Snap Take(string when, Map map)
        {
            var s = new Snap { when = when }; try { var (live, _, _) = MemoryReport.Live(); s.live = live; } catch { }
            try { using var p = Process.GetCurrentProcess(); s.committed = p.PrivateMemorySize64 / 1048576.0; s.working = p.WorkingSet64 / 1048576.0; } catch { }
            try
            {
                var o = Named.Type("Waylith.Runtime.NativeAllocationRuntime")?.GetMethod("GetDiagnosticsSnapshot", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(null, null);
                if (o != null) { s.native = Convert.ToDouble(P(o, "TotalBytes")) / 1048576; var b = new List<string>(); if (P(o, "Buckets") is IEnumerable e) foreach (var k in e) { double mb = Convert.ToDouble(P(k, "Bytes") ?? 0) / 1048576; var kind = P(k, "Kind")?.ToString(); if (kind == "MeshBacking") s.meshCopy = mb; if (mb >= 1) b.Add($"{kind} {mb:N0} MB in {Convert.ToInt64(P(k, "Count")):N0}"); } s.nativeText = string.Join(", ", b); }
            }
            catch (Exception e) { s.nativeText = "failed: " + (e.InnerException ?? e).Message; }
            try
            {
                var text = (string)Named.Type("Waylith.Graphics.GpuMemoryReport")?.GetMethod("BuildReport", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(null, new object[] { false }) ?? ""; bool cat = false; var b = new List<string>();
                foreach (var l in text.Replace("\r", "").Split('\n'))
                {
                    if (l.Contains("Device-local usage")) { var m0 = Regex.Match(l, @"([\d.,]+) (GiB|MiB|KiB|B)\b"); if (m0.Success) s.gpu = Mb(m0); }
                    if (l.Contains("By category")) { cat = true; continue; } if (!cat) continue; if (l.Contains("Tracked total")) break; var m = Regex.Match(l, @"^\s*(\w+): ([\d.,]+) (GiB|MiB|KiB|B) \((\d+)"); if (!m.Success) continue; double mb = Mb(m.Groups[2].Value, m.Groups[3].Value); var n = m.Groups[1].Value; b.Add($"{n} {mb:N0} MB in {m.Groups[4].Value}"); if (n.StartsWith("Mesh")) s.gpuMesh += mb; else if (n == "RenderTarget") s.gpuTargets += mb; else if (n.EndsWith("Texture") || n == "Atlas") s.gpuTextures += mb; else s.gpuOther += mb;
                }
                s.gpuText = string.Join(", ", b);
            }
            catch (Exception e) { s.gpuText = "failed: " + (e.InnerException ?? e).Message; }
            try
            {
                double bytes = 0; if (map != null) foreach (Section sec in (Array)sections(map.mapDrawer)) if (sec != null) foreach (var l in layers(sec)) if (l?.subMeshes != null) foreach (var q in l.subMeshes) { if (q == null) continue; s.pieces++; if (q.mesh != null) { s.points += q.mesh.vertexCount; } s.corners += q.tris?.Count ?? 0; bytes += 12.0 * (q.verts?.Capacity ?? 0) + 4.0 * (q.tris?.Capacity ?? 0) + 4.0 * (q.colors?.Capacity ?? 0) + 12.0 * (q.uvs?.Capacity ?? 0) + 12.0 * (q.uvsChannelTwo?.Capacity ?? 0) + 5 * 56 + 80; } s.lists = bytes / 1048576;
            }
            catch (Exception e) { s.gpuText += "; map pieces failed: " + e.Message; }
            return s;
        }
        static double Mb(Match m) => Mb(m.Groups[1].Value, m.Groups[2].Value);
        static double Mb(string v, string unit) => double.Parse(v.Replace(",", ""), CultureInfo.InvariantCulture) * (unit == "GiB" ? 1024 : unit == "MiB" ? 1 : unit == "KiB" ? 1 / 1024.0 : 1 / 1048576.0);
        public static string Text(Snap s) => $"        memory {s.when}: held from the system {s.committed:N0} MB (in working memory {s.working:N0}); the game's objects in use {s.live:N0} MB; the engine's own {s.native:N0} MB ({s.nativeText}); graphics card {s.gpu:N0} MB ({s.gpuText})\n          for drawing: {s.Drawing:N0} MB = graphics card {s.gpu:N0} (of it map pieces {s.gpuMesh:N0}, screen-sized pictures {s.gpuTargets:N0}, textures {s.gpuTextures:N0}, other {s.gpuOther:N0}) + the engine's second copy of the pieces {s.meshCopy:N0} + the game's own lists for them {s.lists:N0}; {s.pieces:N0} pieces with {s.points:N0} points\n";
    }

    // every single clean-up of the memory while a run plays: which kind, how long the game stood still. Asked after every tick and every frame.
    public static class PauseWatch
    {
        static bool on; static readonly int[] n0 = new int[3]; static int seen; static readonly List<(int gen, float ms, double mb)> list = new List<(int, float, double)>(); static long lastIndex; static int missed;
        public static void Begin() { list.Clear(); missed = 0; for (int i = 0; i < 3; i++) n0[i] = GC.CollectionCount(i); seen = n0[0]; lastIndex = GC.GetGCMemoryInfo(GCKind.Any).Index; on = true; }
        internal static void Look()
        {
            if (!on) return; int c = GC.CollectionCount(0); if (c == seen) return; int n = c - seen; seen = c; foreach (var kind in new[] { GCKind.Ephemeral, GCKind.FullBlocking, GCKind.Background }) { var i = GC.GetGCMemoryInfo(kind); if (i.Index <= lastIndex) continue; float ms = 0; foreach (var p in i.PauseDurations) ms += (float)p.TotalMilliseconds; list.Add((i.Generation, ms, i.PromotedBytes / 1048576.0)); n--; }
            lastIndex = GC.GetGCMemoryInfo(GCKind.Any).Index; if (n > 0) missed += n;
        }
        public static void End(BaseCompare.One o)
        {
            Look(); on = false; int a = GC.CollectionCount(0) - n0[0], b = GC.CollectionCount(1) - n0[1], c = GC.CollectionCount(2) - n0[2]; o.cleans = new[] { a - b, b - c, c }; o.pauseSum = list.Sum(x => x.ms); var m = list.Select(x => x.ms).Where(x => x >= 1.5f).OrderBy(x => x).ToArray(); o.real = m.Length; o.pauseMost = m.Length > 0 ? m[m.Length - 1] : 0; o.pauseMiddle = m.Length > 0 ? m[m.Length / 2] : 0; (o.over16, o.over33) = Benchmark.Metrics.Over();
        }
        public static string Text(BaseCompare.One o) => $"        memory clean-ups while playing: {o.cleans[0]} small, {o.cleans[1]} middle, {o.cleans[2]} big{(missed > 0 ? $" ({missed} not seen one by one)" : "")}; the game stood still {o.pauseSum:0} ms ({o.real} times over 1.5 ms: middle {o.pauseMiddle:0.0}, longest {o.pauseMost:0.0}); what lived on {(list.Count == 0 ? 0 : list.Average(x => x.mb)):0.0} MB each; ticks over 16.7 ms: {o.over16}, over 33 ms: {o.over33}; errors {o.errors}; each (kind, ms): {string.Join(" ", list.Take(80).Select(x => $"{x.gen}:{x.ms:0}"))}\n";
    }

    // what the colony is worth, counted at the end of a run the game's way and the short way by turns
    static class WorthTest
    {
        public static string Do(Map map)
        {
            try
            {
                var w = map.wealthWatcher; long keep = MapWork.Parts; bool check = GoneToPlaid.Wealth.Check; GoneToPlaid.Wealth.Check = false; string[] f = { "wealthItems", "wealthBuildings", "wealthPawns", "wealthFloorsOnly" }; var fs = f.Select(n => AccessTools.Field(typeof(WealthWatcher), n)).ToArray(); var health = AccessTools.Field(typeof(WealthWatcher), "totalHealth"); var items = AccessTools.Method(typeof(WealthWatcher), "CalculateWealthItems"); var t = new double[2]; var ti = new double[2]; int wrong = 0; string first = "", worth = ""; float[] was = null; int hw = 0;
                for (int i = 0; i < 6; i++)
                {
                    bool mine = i % 2 == 1; MapWork.Parts = mine ? keep : keep & ~MapWork.Wealth; var c = Stopwatch.StartNew(); w.ForceRecount(); double ms = c.Elapsed.TotalMilliseconds; if (i > 1) t[i % 2] += ms / 2; var now = fs.Select(x => (float)x.GetValue(w)).ToArray(); int h = Convert.ToInt32(health.GetValue(w)); c.Restart(); items.Invoke(w, null); if (i > 1) ti[i % 2] += c.Elapsed.TotalMilliseconds / 2;
                    if (was == null) { was = now; hw = h; worth = string.Join(", ", f.Select((n, k) => $"{n.Substring(6).ToLowerInvariant()} {now[k]:N0}")); } else for (int k = 0; k < now.Length; k++) if (BitConverter.SingleToInt32Bits(now[k]) != BitConverter.SingleToInt32Bits(was[k]) || h != hw) { wrong++; if (first == "") first = $"{f[k]} {was[k]:R} / {now[k]:R}"; }
                }
                MapWork.Parts = keep; GoneToPlaid.Wealth.Check = check; return $"        THE COLONY'S WORTH, counted by turns: the game's way {t[0]:0.0} ms (items alone {ti[0]:0.0}), here {t[1]:0.0} ms (items alone {ti[1]:0.0}); {(wrong == 0 ? "the same numbers" : "DIFFERENT " + wrong + ": " + first)} ({worth}); {GoneToPlaid.Wealth.Report()}\n";
            }
            catch (Exception e) { return "        the colony's worth: failed: " + (e.InnerException ?? e).Message + "\n"; }
        }
    }

    // each map size: the base game and the mod side by side
    static class SizesCompare
    {
        public static string Table(List<BaseCompare.One> all)
        {
            var sb = new StringBuilder("MAP SIZES: THE BASE GAME AGAINST THE MOD, AS A PLAYER GETS IT (middle of the runs)\n"); double M(List<BaseCompare.One> l, Func<BaseCompare.One, double> f) => l.Count == 0 ? 0 : l.Average(f);
            foreach (var g in all.GroupBy(o => o.what))
            {
                var a = g.Where(o => !o.on).ToList(); var b = g.Where(o => o.on).ToList(); bool map = g.Key.StartsWith("new"); sb.AppendLine($"  {g.Key,-44}{"base game",14}{"with the mod",16}{"times",9}   runs (base game | mod)");
                void R(string n, Func<BaseCompare.One, double> f, string unit, string fmt, bool runs = false) { double x = M(a, f), y = M(b, f); sb.AppendLine($"    {n,-42}{(a.Count == 0 ? "-" : x.ToString(fmt) + " " + unit),14}{(b.Count == 0 ? "-" : y.ToString(fmt) + " " + unit),16}{(x > 0 && y > 0 ? (x / y).ToString("0.0") : "-"),9}{(runs ? "   " + string.Join(" / ", a.Select(o => f(o).ToString(fmt))) + " | " + string.Join(" / ", b.Select(o => f(o).ToString(fmt))) : "")}"); }
                if (map) R("map made", o => o.makeS, "s", "0.00", true); R(map ? "playable after (world, map, drawing)" : g.Key.Contains("save") ? "loaded after" : "playable after (before the colony is built)", o => o.startS, "s", "0.0"); R("one tick", o => o.msTick, "ms", "0.000", true); R("ticks a second at top speed", o => o.tps, "", "0"); if (!map) R("all ticks together", o => o.playS, "s", "0.0", true); R("slowest 1 in 100 ticks over", o => o.p99, "ms", "0.00"); R("slowest tick", o => o.slowest, "ms", "0.0"); R("a frame without its ticks", o => o.play?.Draw ?? 0, "ms", "0.00"); R("clean-ups of the memory together", o => o.pauseSum, "ms", "0"); R("most memory held, playing", o => o.peakPlayCommitted, "MB", "N0"); R("errors", o => o.errors, "", "0.0");
                sb.AppendLine($"    pawns {M(a, o => o.pawns):N0} | {M(b, o => o.pawns):N0}, things {M(a, o => o.things):N0} | {M(b, o => o.things):N0}, ticks {M(a, o => o.ticks):N0} | {M(b, o => o.ticks):N0}");
            }
            return sb.Append(PartsCompare.Same()).ToString();
        }
    }

    // The base game (every fix switched off) against everything there is, one line each, at the end.
    public static class BaseCompare
    {
        public sealed class One { public string crowd = ""; public long parts = MapWork.All; public bool check, recorded; public int window, errors; public int[] cleans = new int[3]; public double pauseSum, pauseMost, pauseMiddle; public int over16, over33, real; public bool on; public string what; public double lostS, cpu0, cpuMs, makeS, startS, settleS, playS, wholeS, msTick, tps, middle, p99, slowest, gcPause; public long ticks, startCommitted, peakMakeCommitted, peakMakeWorking, peakMakeHeap, peakPlayCommitted, peakPlayWorking; public int pawns, colonists, things; public FrameSplit.Result play; public readonly List<(string view, FrameSplit.Result r)> views = new List<(string, FrameSplit.Result)>(); public MemorySnap.Snap menu, start, end; }
        public static readonly List<One> all = new List<One>(); public static One cur;
        public static void Forget() { all.Clear(); cur = null; JumpTest.On = false; }
        public static double Cpu() { try { using var p = Process.GetCurrentProcess(); return p.TotalProcessorTime.TotalMilliseconds; } catch { return 0; } }

        // the paused game, looked at from close by, from the middle and from as far as it goes: what drawing costs without any ticks
        static readonly (string name, float size)[] looks = { ("close (12)", 12f), ("middle (30)", 30f), ("far (60)", 60f) }; static int look, count; static Vector3 where; const int Settle = 40, Count = 150;
        public static void BeginViews() { look = -1; count = 0; try { where = Find.CameraDriver.transform.position; } catch { where = Find.CurrentMap.Center.ToVector3(); } }
        // one frame; true when all are done
        public static bool ViewFrame()
        {
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            if (look < 0 || count >= Settle + Count) { if (look >= 0) cur.views.Add((looks[look].name, FrameSplit.End())); if (++look >= looks.Length) return true; count = 0; var c = where; try { var pawns = Find.CurrentMap.mapPawns.FreeColonistsSpawned; if (pawns.Count > 0) { float x = 0, z = 0; foreach (var p in pawns) { x += p.Position.x; z += p.Position.z; } c = new Vector3(x / pawns.Count, where.y, z / pawns.Count); } } catch { } Find.CameraDriver.SetRootPosAndSize(c, looks[look].size); }
            if (count == Settle) FrameSplit.Begin(); if (count > Settle || count == Settle) FrameSplit.Frame(); count++; return false;
        }

        public static string Lines(One o)
        {
            var sb = new StringBuilder($"      SNAPSHOT, {o.what}, {(!o.on ? "the base game" : o.parts == MapWork.All ? "everything on" : "everything on but of the parts compared only: " + PartsCompare.Name(o.parts))}{(o.check ? ", EVERYTHING COMPARED (times mean nothing)" : "")}: {(o.what.StartsWith("new") ? $"map made in {o.makeS:0.0} s, " : "")}playable after {o.startS:0.0} s; {o.ticks:N0} ticks in {o.playS:0.0} s, {o.msTick:0.000} ms a tick, {o.tps:0} ticks/s, all cores together {(o.ticks > 0 ? o.cpuMs / o.ticks : 0):0.00} ms a tick; whole run {o.wholeS:0} s; {o.pawns:N0} pawns, {o.things:N0} things\n"); if (o.crowd != "") sb.AppendLine("        on the map when the fight starts: " + o.crowd);
            sb.AppendLine($"        most held from the system: {o.peakMakeCommitted:N0} MB while making or loading (from {o.startCommitted:N0}; in working memory {o.peakMakeWorking:N0}, the game's objects {o.peakMakeHeap:N0}), {o.peakPlayCommitted:N0} MB in play (in working memory {o.peakPlayWorking:N0})");
            if (o.menu != null) sb.Append(MemorySnap.Text(o.menu)); if (o.start != null) sb.Append(MemorySnap.Text(o.start)); if (o.end != null) sb.Append(MemorySnap.Text(o.end)); sb.Append(PauseWatch.Text(o)); if (o.play != null) sb.Append(FrameSplit.Text(o.play, "a frame while playing")); foreach (var v in o.views) sb.Append(FrameSplit.Text(v.r, "a frame while paused, " + v.view)); return sb.ToString();
        }
        public static string Table()
        {
            var sb = new StringBuilder("SNAPSHOT: THE BASE GAME (every fix off) AGAINST EVERYTHING ON\n");
            foreach (var g in all.GroupBy(x => x.what))
            {
                var a = g.FirstOrDefault(x => !x.on); var b = g.FirstOrDefault(x => x.on); sb.AppendLine($"  {g.Key}" + new string(' ', Math.Max(1, 52 - g.Key.Length)) + "      base game   everything on     change");
                void R(string n, Func<One, double> f, string unit, string fmt = "0.0") { string S(One o) => o == null ? "-" : f(o).ToString(fmt); double x = a == null ? 0 : f(a), y = b == null ? 0 : f(b); sb.AppendLine($"    {n,-50}{S(a),11} {unit,-3}{S(b),12} {unit,-3}" + (a != null && b != null && x > 0 ? $"{(y / x - 1) * 100,8:+0;-0;0}%" + (y > 0 && x / y >= 1.5 ? $" ({x / y:0.0} times less)" : "") : "")); }
                if (g.Key.StartsWith("new")) R("map made", o => o.makeS, "s"); R("playable after", o => o.startS, "s"); R("ticks played", o => o.ticks, "", "N0"); R("time for them", o => o.playS, "s"); R("one tick", o => o.msTick, "ms", "0.00"); R("  slowest 1 in 100 ticks over", o => o.p99, "ms", "0.00"); R("  slowest", o => o.slowest, "ms", "0.0"); R("work of all cores together, for one tick", o => o.ticks > 0 ? o.cpuMs / o.ticks : 0, "ms", "0.00"); R("whole run", o => o.wholeS, "s", "0");
                R("a frame without its ticks, playing", o => o.play?.Draw ?? 0, "ms", "0.00"); R("  the map", o => o.play?.map ?? 0, "ms", "0.00"); R("  the interface", o => o.play?.ui ?? 0, "ms", "0.00"); R("  the engine's picture", o => o.play?.engine ?? 0, "ms", "0.00"); for (int i = 0; i < looks.Length; i++) { int k = i; R("a frame paused without waiting, " + looks[i].name, o => o.views.Count > k ? o.views[k].r.total - o.views[k].r.rest : 0, "ms", "0.00"); }
                R("most held from the system, making or loading", o => o.peakMakeCommitted, "MB", "N0"); R("most held from the system, playing", o => o.peakPlayCommitted, "MB", "N0"); R("most in working memory, playing", o => o.peakPlayWorking, "MB", "N0"); R("held at the end", o => o.end?.committed ?? 0, "MB", "N0"); R("the game's objects in use at the end", o => o.end?.live ?? 0, "MB", "N0"); R("the engine's own memory at the end", o => o.end?.native ?? 0, "MB", "N0"); R("graphics card at the end", o => o.end?.gpu ?? 0, "MB", "N0"); R("all memory for drawing at the end", o => o.end?.Drawing ?? 0, "MB", "N0");
            }
            return sb.ToString();
        }
    }
}

namespace GoneToPlaid.Benchmark
{
    // What each of the seven parts that work with the map as a whole brings by itself, and what they bring together. The same save played the same way:
    // with none of them (the mod as it was before), with one at a time, with all. If the single gains add up to less than all together, they help each
    // other; if to more, they get in each other's way. None and all run twice, so the difference between two equal runs is known too.
    public static class PartsCompare
    {
        public static bool On; public static long Basis; static readonly List<string> prints = new List<string>(); public static string Print = ""; static List<(int r, int list, Thing t, int def, int at)> firstMap; static (int size, bool on) firstKind;   // the first map's lists, for finding what is different in a later one
        public static string Names(long parts) => string.Join(" + ", MapWork.Names.Where((n, i) => (parts >> i & 1) != 0));
        public static string Name(long parts) => parts == Basis ? "none (as before)" : parts == MapWork.All ? "all" : string.Join(" + ", MapWork.Names.Where((_, i) => ((parts & ~Basis) >> i & 1) != 0));
        // everything compared with the game (the times of such a run mean nothing)
        public static void Checks(bool on) { SelfCheck.Always = PeopleKnown.Every = WhoRemembers.Every = Holders.Check = Pockets.Every = OnTheWay.Check = FewerRoots.Check = on; PathSearch.Compare = on ? 16 : 0; CostMaps.Check = WeatherTiles.Check = RegionItems.Verify = EnemiesNear.Every = PlantsFast.Verify = BeautyTiles.Every = PawnTick.Every = JobChecks.Compare = Wealth.Check = BeliefThoughts.Every = EnemyNear.Every = MapPieces.Check = PawnTiles.Check = KeptDraws.Check = KeptLookups.Check = PartMarks.Check = StepWhenSeen.Check = LeanTiles.Check = PeopleAround.Check = SmokeAtOnce.Check = DepthBits.Check = AutoAttackInRange.CheckAll = SoundRoom.Check = FleeFrom.Check = RegionDanger.Check = GroupNews.Check = ColonyKin.Check = RoomTables.Check = FireMarks.Check = Making.Verify = SpeedCaches.Check = on; PlantsFast.Compare = on ? 50 : 0; }
        public static void Zero() { ColonyGroups.Zero(); Wardrobe.Zero(); Styles.Zero(); Ahead.Zero(); IdleTurns.Zero(); Pockets.Zero(); Holders.Zero(); OnTheWay.Zero(); FewerRoots.Zero(); SelfCheck.ZeroAll(); Herds.Zero(); WhoRemembers.Zero(); LeaveInTurns.Zero(); PeopleKnown.Zero(); ReuseKnown.Zero(); OneMove.Zero(); BodiesCarried.Zero(); PawnTick.farOnes = 0; FarSounds.Zero(); SeenPawns.Zero(); WildGrowth.Zero(); Decide.Collect(); SpeedCaches.ZeroCheck(); GroupPlaces.Zero(); LightRoom.Zero(); LavaLight.Zero(); LightsFast.Zero(); GasFast.Zero(); UpToDate.Zero(); RiverDepths.Zero(); RiverGrow.Zero(); RiverTiles.Zero(); PollutionWhole.Zero(); PathMemory.Zero(); PathSearch.Zero(); CostMaps.Zero(); StockCount.Zero(); WeatherTiles.Zero(); RegionItems.Zero(); EnoughYet.Zero(); EnemiesNear.Zero(); OpenRoofNumbers.Zero(); BeautyTiles.ResetCounters(); MapChanges.Zero(); PawnTick.Zero(); QuickAnswers.Zero(); PathDataInPlace.Zero(); Wealth.Zero(); LessRubbish.Zero(); PlayWindow.Zero(); EventsHeard.Zero(); BeliefThoughts.Zero(); EnemyNear.Zero(); MastersKnown.Zero(); MapPieces.Zero(); SmallPictures.Zero(); PawnPictures.Zero(); PawnTiles.Zero(); KeptDraws.Zero(); KeptLookups.Zero(); StepWhenSeen.Zero(); PartMarks.Zero(); LeanTiles.Zero(); PeopleAround.Zero(); SmokeAtOnce.Zero(); DepthBits.Zero(); SoundRoom.Zero(); FleeFrom.Zero(); RegionDanger.Zero(); GroupNews.Zero(); CarriedThings.Zero(); PathLists.Zero(); BattlesMerged.Zero(); ColonyKin.Zero(); Unhurried.Zero(); NamesArea.Zero(); Making.Zero(); RoomTables.Zero(); FireMarks.Zero(); }
        public static string Report(long ticks)
        {
            var sb = new StringBuilder($"      PARTS: {Name(MapWork.Parts)}\n"); void L(string s) => sb.AppendLine("        " + s); L(PathMemory.Report(ticks)); L(PathSearch.Report(ticks)); L(CostMaps.Report(ticks)); L(PlantsFast.Report()); L(TileOrder.Report()); if (UpToDate.Report() != "") L(UpToDate.Report().TrimEnd()); L(Making.Report()); if (BigRooms.Report() != "") L(BigRooms.Report()); foreach (var r in new[] { FarSounds.Report(), SeenPawns.Report(), WildGrowth.Report() }) if (r != "") L(r); if (GroupPlaces.Report() != "") L(GroupPlaces.Report()); if (LightRoom.Report() != "") L(LightRoom.Report()); if (LavaLight.Report() != "") L(LavaLight.Report()); if (LightsFast.Report() != "") L(LightsFast.Report()); if (NoiseWide.Report() != "") L(NoiseWide.Report()); if (GasFast.Report() != "") L(GasFast.Report()); L(WideWeather.Report()); L(TurretFloors.Report()); L(TurretsWait.Report()); if (RiverDepths.Report() != "") L(RiverDepths.Report()); if (RiverGrow.Report() != "") L(RiverGrow.Report()); if (RiverTiles.Report() != "") L(RiverTiles.Report()); L("shared pieces: " + Templates.Says); if (PollutionWhole.Report() != "") L(PollutionWhole.Report()); L(StockCount.Report(ticks)); L(WeatherTiles.Report(ticks)); L(RegionItems.Report(ticks)); L(EnoughYet.Report(ticks)); L(EnemiesNear.Report(ticks)); L(OpenRoofNumbers.Report(ticks)); L(BeautyTiles.Describe()); L(PawnTick.Report(ticks)); L(QuickAnswers.Report(ticks)); L(Wealth.Report()); L(LessRubbish.Report(ticks)); L(PlayWindow.Report()); L(EventsHeard.Report()); L(BeliefThoughts.Report()); L(EnemyNear.Report()); L(MastersKnown.Report()); L(MapPieces.Report()); L(SmallPictures.Report()); L(PawnPictures.Report()); L(PawnTiles.Report()); L(KeptDraws.Report()); L(KeptLookups.Report()); L(StepWhenSeen.Report()); L(PartMarks.Report()); L(PawnTick.Walkers(ticks)); L(LeanTiles.Report()); L(PeopleAround.Report()); L(SmokeAtOnce.Report()); L(DepthBits.Report()); L(SmallNews.Report(ticks)); L(Unhurried.Report()); L(NamesArea.Report()); L(RoomTables.Report()); L(FireMarks.Report(ticks)); L("limits: " + Limits.Report()); L(FrameSplit.Sent()); L(PathDataInPlace.Describe() + "; " + ReservationIndex.Summary()); L($"changes told to the map's boxes: {MapChanges.told:N0} ({MapChanges.told / (double)Math.Max(1, ticks):0.0} a tick)");
            foreach (var r in new[] { Ahead.Report(ticks), IdleTurns.Report(ticks), Pockets.Report(ticks), Holders.Report(), OnTheWay.Report(), Floors.Report(), ModPlay.Report(), VehicleRoom.Report(), Outlines.Report(), FewerRoots.Report(), SelfCheck.ReportAll(), Herds.Report(), ColonyGroups.Report(), Wardrobe.Report(), Styles.Report(), WhoRemembers.Report(), LeaveInTurns.Report(), PeopleKnown.Report(), PeopleCores.Report(), Sleepers.Report(), QuickPeople.Report(), PeopleKnown.Meter(), ReuseKnown.Report(), OneMove.Report(), ListIndex.Ready(), BodiesCarried.Report(), RuinsFast.Report(), PawnTick.ReportAway(ticks) }) if (r != "") L(r); L("long lists: " + ListIndex.Summary()); if (MapSearch.Installed) sb.Append(MapSearch.Report(ticks)); if (SpeedCaches.CheckReport() != "") L(SpeedCaches.CheckReport()); if (MapWork.Problem != "") L("PROBLEM: " + MapWork.Problem); if (KeptApart.Problem != "") L("short functions couldn't be kept apart: " + KeptApart.Problem); return sb.ToString();
        }
        // right after the plants are there: every plant with its place and its growth, and what lies in which list of which region, as one number
        [HarmonyPatch(typeof(GenStep_Plants), nameof(GenStep_Plants.Generate))]
        static class Patch_Print
        {
            [HarmonyPriority(Priority.First)]
            static void Finalizer(Map map)
            {
                if (!On || map == null) return; try
                {
                    ulong h = 14695981039346656037UL, q = h; void Mix(ref ulong x, long v) => x = (x ^ (ulong)v) * 1099511628211UL; int n = 0; foreach (var t in map.listerThings.ThingsInGroup(ThingRequestGroup.Plant)) { n++; Mix(ref h, t.def.shortHash); Mix(ref h, t.Position.z * 100000L + t.Position.x); if (t is Plant p) Mix(ref h, BitConverter.SingleToInt32Bits(p.Growth)); }
                    var seen = new HashSet<Region>(); int regs = 0; var now = new List<(int r, int list, Thing t, int def, int at)>(); int w = map.Size.x;
                    foreach (var r in map.regionGrid.DirectGrid) { if (r == null || !r.valid || !seen.Add(r)) continue; regs++; foreach (var t in r.ListerThings.ThingsInGroup(ThingRequestGroup.Everything)) { Mix(ref q, t.Position.z * 100000L + t.Position.x); now.Add((regs, 0, null, t.def.index, t.Position.z * w + t.Position.x)); } foreach (var t in r.ListerThings.ThingsInGroup(ThingRequestGroup.NonStumpPlant)) { Mix(ref q, t.def.shortHash * 100000000L + t.Position.z * 10000L + t.Position.x); now.Add((regs, 1, null, t.def.index, t.Position.z * w + t.Position.x)); } }
                    string other = ""; var kind = (map.Size.x, Optimizations.Applied); if (kind != firstKind) { firstMap = null; firstKind = kind; } if (firstMap == null) firstMap = now; else { string Say((int r, int list, Thing t, int def, int at) x) => $"{DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(d => d.index == x.def)?.defName} at {x.at % w}, {x.at / w}"; int k = 0, diff = 0; string first = ""; for (; k < Math.Min(now.Count, firstMap.Count); k++) if (now[k] != firstMap[k]) { diff++; if (first == "") first = $"region {now[k].r} (first map {firstMap[k].r}), {(now[k].list == 0 ? "everything" : "plants")}: {Say(now[k])}, in the first map {Say(firstMap[k])}"; } if (diff > 0 || now.Count != firstMap.Count) { var a1 = new HashSet<(int, int, int, int)>(firstMap.Select(x => (x.r, x.list, x.def, x.at))); int only = now.Count(x => !a1.Contains((x.r, x.list, x.def, x.at))); var a2 = new HashSet<(int, int, int, int)>(now.Select(x => (x.r, x.list, x.def, x.at))); string Some(IEnumerable<(int r, int list, Thing t, int def, int at)> l) => string.Join(", ", l.Take(12).Select(x => $"{Say(x)} (region {x.r}, {(x.list == 0 ? "everything" : "plants")})")); other = $"; {diff:N0} places different, {only:N0} entries the first map doesn't have, {now.Count:N0} and {firstMap.Count:N0} entries; first: {first}; only here: {Some(now.Where(x => !a1.Contains((x.r, x.list, x.def, x.at))))}; only in the first map: {Some(firstMap.Where(x => !a2.Contains((x.r, x.list, x.def, x.at))))}"; } }
                    Print = $"{n:N0} plants {h:x16}, lists of {regs:N0} regions {q:x16}, next random number {Rand.StateCompressed:x}{other}"; prints.Add($"{map.Size.x} {(Optimizations.Applied ? Name(MapWork.Parts) : "the base game"),-24} {Print}");
                }
                catch (Exception e) { prints.Add("the map's print failed: " + e.Message); }
            }
        }

        // every new map as one number, right after its plants were placed: did the same seed give the same map?
        public static string Same()
        {
            var sb = new StringBuilder();
            if (prints.Count > 0) { sb.AppendLine("  THE SAME MAP? (same seed; right after its plants were placed)"); foreach (var p in prints) sb.AppendLine("    " + p); } prints.Clear(); firstMap = null; return sb.ToString();
        }
        public static string Table(List<BaseCompare.One> all)
        {
            var sb = new StringBuilder("WHAT EACH PART BRINGS (against the mod without any of them; None and All are the middle of their runs)\n");
            foreach (var g in all.Where(o => o.on && !o.check && !o.recorded && o.window == 0).GroupBy(o => o.what))
            {
                bool map = g.Key.StartsWith("new"); var none = g.Where(o => o.parts == Basis).ToList(); string Pictures(IEnumerable<BaseCompare.One> l) { var p = l.Where(o => o.play != null && o.play.frames > 0).ToList(); return p.Count == 0 ? "" : $"{p.Average(o => o.play.total):0.0} ms a picture, {p.Average(o => o.play.Draw):0.00} of it not ticks (the map {p.Average(o => o.play.map):0.00}, interface {p.Average(o => o.play.ui):0.00}, engine {p.Average(o => o.play.engine):0.00}), {p.Average(o => o.play.frames / Math.Max(0.001, o.playS)):0.0} a second"; }
                if (none.Count == 0) { sb.AppendLine($"  {g.Key}: {g.Average(o => o.msTick):0.000} ms a tick, total {g.Average(o => o.playS):0.0} s; {Pictures(g)}"); continue; } double M(IEnumerable<BaseCompare.One> l, Func<BaseCompare.One, double> f) => l.Average(f); double Cpu(BaseCompare.One o) => o.ticks > 0 ? o.cpuMs / o.ticks : 0;
                double t0 = M(none, o => o.msTick), c0 = M(none, Cpu), m0 = M(none, o => o.makeS), e0 = M(none, o => o.end?.native ?? 0), p0 = M(none, o => o.peakPlayCommitted), s0 = M(none, o => o.playS * 1000 / Math.Max(1, o.ticks)); double sum = 0, sumC = 0;
                sb.AppendLine($"  {g.Key}\n    {"",-26}{(map ? "map made, s" : "loaded, s"),12}{"a tick, ms",12}{"saved",8}{"all cores",11}{"saved",8}{"total, s",10}{"engine's memory",17}{"most held",11}{"objects",9}  runs");
                sb.AppendLine($"    slowest 1 in 100 ticks over / slowest tick / clean-ups together: " + string.Join("; ", g.GroupBy(o => o.parts).OrderBy(x => x.Key == Basis ? -1 : x.Key == MapWork.All ? long.MaxValue : x.Key).Select(x => $"{Name(x.Key)} {M(x, o => o.p99):0.0} / {x.Max(o => o.slowest):0.0} / {M(x, o => o.pauseSum):0} ms")));
                foreach (var x in g.GroupBy(o => o.parts).OrderBy(x => x.Key == Basis ? -1 : x.Key == MapWork.All ? long.MaxValue : x.Key))
                {
                    double t = M(x, o => o.msTick), c = M(x, Cpu); if (x.Key != Basis && x.Key != MapWork.All) { sum += t0 - t; sumC += c0 - c; }
                    sb.AppendLine($"    {Name(x.Key),-26}{M(x, o => map ? o.makeS : o.startS),12:0.0}{t,12:0.000}{t0 - t,8:+0.000;-0.000;0}{c,11:0.00}{c0 - c,8:+0.00;-0.00;0}{M(x, o => o.playS),10:0.0}{M(x, o => o.end?.native ?? 0),14:N0} MB{M(x, o => o.peakPlayCommitted),8:N0} MB{M(x, o => o.end?.live ?? 0),6:N0} MB  {string.Join(" / ", x.Select(o => o.msTick.ToString("0.000")))}");
                }
                if (!map) foreach (var x in g.GroupBy(o => o.parts).OrderBy(x => x.Key == Basis ? -1 : x.Key == MapWork.All ? long.MaxValue : x.Key)) sb.AppendLine($"      {Name(x.Key),-40} {Pictures(x)}");
                var full = g.Where(o => o.parts == MapWork.All).ToList(); if (!map && full.Count > 0) sb.AppendLine($"    the single gains added up: {sum:+0.000;-0.000} ms a tick (all cores {sumC:+0.00;-0.00}); all together: {t0 - M(full, o => o.msTick):+0.000;-0.000} ms (all cores {c0 - M(full, Cpu):+0.00;-0.00})");
            }
            if (all.Any(o => !o.on))
            {
                sb.AppendLine("  THE BASE GAME ON THE SAME SAVE"); foreach (var g in all.Where(o => !o.check && !o.recorded && o.window == 0 && (!o.on || o.parts == MapWork.All)).GroupBy(o => o.what)) { var a = g.Where(o => !o.on).ToList(); var b = g.Where(o => o.on).ToList(); if (a.Count == 0) continue; string S(List<BaseCompare.One> l) => l.Count == 0 ? "-" : $"playable after {l.Average(o => o.startS):0.0} s, {l.Average(o => o.msTick):0.00} ms a tick, {l[0].ticks:N0} ticks in {l.Average(o => o.playS):0.0} s, slowest 1 in 100 over {l.Average(o => o.p99):0.0} ms, slowest {l.Max(o => o.slowest):0} ms, clean-ups {l.Average(o => o.real):0} ({l.Average(o => o.pauseSum):0} ms), errors {string.Join(" / ", l.Select(o => o.errors))}"; sb.AppendLine($"    {g.Key}\n      base game     {S(a)}\n      everything on {S(b)}"); }
            }
            if (all.Any(o => o.what.StartsWith("new") && o.on))
            {
                sb.AppendLine("  NEW MAPS (map made, s / playable after, s)"); foreach (var g in all.Where(o => o.what.StartsWith("new") && o.on).GroupBy(o => o.what + (o.check ? ", everything compared" : ""))) sb.AppendLine($"    {g.Key,-52}{g.Average(o => o.makeS),7:0.00} /{g.Average(o => o.startS),7:0.00}   runs {string.Join(" / ", g.Select(o => o.makeS.ToString("0.00")))}");
            }
            if (all.Any(o => o.window > 0))
            {
                sb.AppendLine("  ROOM FOR NEW OBJECTS BETWEEN TWO CLEAN-UPS (everything on; 0 = the runtime's own)"); foreach (var g in all.Where(o => o.on && !o.check && !o.recorded && o.parts == MapWork.All).GroupBy(o => o.what))
                {
                    sb.AppendLine($"    {g.Key}\n      {"room",8}{"runs",6}{"a tick, ms",12}{"total, s",10}{"clean-ups",11}{"together, ms",14}{"middle, ms",12}{"longest, ms",13}{"1 in 100 over",15}{"slowest tick",14}{"over 16.7 ms",14}{"over 33 ms",12}{"most held",12}  runs");
                    foreach (var x in g.GroupBy(o => o.window).OrderBy(x => x.Key)) sb.AppendLine($"      {x.Key + " MB",8}{x.Count(),6}{x.Average(o => o.msTick),12:0.000}{x.Average(o => o.playS),10:0.0}{x.Average(o => o.real),11:0.0}{x.Average(o => o.pauseSum),14:0}{x.Average(o => o.pauseMiddle),12:0.0}{x.Max(o => o.pauseMost),13:0.0}{x.Average(o => o.p99),15:0.0}{x.Average(o => o.slowest),14:0.0}{x.Average(o => o.over16),14:0.0}{x.Average(o => o.over33),12:0.0}{x.Average(o => o.peakPlayCommitted),9:N0} MB  {string.Join(" / ", x.Select(o => o.msTick.ToString("0.000")))}");
                }
            }
sb.Append(Same()); return sb.ToString();
        }
    }
}
