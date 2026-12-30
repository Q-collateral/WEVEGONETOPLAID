using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // .NET turns a method into machine code when it runs for the first time, on the thread that needs it. The first load of a save runs thousands of methods for the first time,
    // which is why it takes about three times as long as every later one. This mod notes once which methods a start and a first load need (again when the mods or the game
    // have changed) and has them made ready by other threads at the next start, beside everything else. Nothing is run, only prepared; what isn't there any more is passed over.
    // If the game should ever end while this is going on, the next start leaves it out.
    public static class WarmCode
    {
        static string Dir => Benchmark.Bench.Folder; static string ListPath => Path.Combine(Dir, "WarmCode.txt"); static string MarkPath => Path.Combine(Dir, "WarmCode.running");
        public static string Problem = ""; public static int listed, ready, renumbered, missing, refused, threads; public static double seconds, cpuMs; public static bool learning, done; static Ear ear; static string key; static int stage;
        static readonly object L = new object(); static readonly HashSet<(string type, int token)> seen = new HashSet<(string, int)>(); static readonly List<(int stage, string type, int token, string name)> notes = new List<(int, string, int, string)>();

        // what the list was made with: the game, and every mod's code
        static string Key()
        {
            ulong x = 14695981039346656037; void Add(Guid g) { foreach (byte b in g.ToByteArray()) { x ^= b; x *= 1099511628211; } }
            Add(typeof(Thing).Module.ModuleVersionId); Add(typeof(UnityEngine.Mesh).Module.ModuleVersionId); foreach (var a in LoadedModManager.RunningModsListForReading.SelectMany(m => m.assemblies.loadedAssemblies)) try { Add(a.ManifestModule.ModuleVersionId); } catch { } return "1 " + x.ToString("x16");
        }

        public static void Begin()
        {
            var s = PlaidMod.Settings; if (s == null || !s.speedWarmCode || !s.optimizationsOn) return;
            try
            {
                if (AppContext.TryGetSwitch("System.Runtime.TieredCompilation", out bool tiers) && !tiers || AppContext.TryGetSwitch("System.Runtime.TieredCompilation.QuickJit", out bool quick) && !quick) { Problem = "this .NET is set to make finished code at once"; return; }
                Directory.CreateDirectory(Dir); if (File.Exists(MarkPath)) { File.Delete(MarkPath); if (File.Exists(ListPath)) File.Delete(ListPath); Problem = "left out: the last start ended while it was going on"; Log.Message("[Gone to Plaid] Code made ready ahead: " + Problem); return; }
                key = Key(); string[] lines = File.Exists(ListPath) ? File.ReadAllLines(ListPath) : Array.Empty<string>(); bool same = lines.Length > 1 && lines[0] == key, onlyStart = lines.Length > 1 && lines[0] == key + OnlyStart; if (lines.Length > 1) Prepare(lines);
                if (!same) { learning = true; keep = lines.Skip(1).Where(x => x.StartsWith("1\t")).ToArray(); if (onlyStart) startNoted = lines.Skip(1).Where(x => x.StartsWith("0\t")).ToArray(); else ear = new Ear(); }
            }
            catch (Exception e) { Problem = e.Message; Stop(false); }
        }
        // from here on, what is made ready belongs to loading a game
        public static void AtMenu()
        {
            if (Interlocked.CompareExchange(ref stage, 1, 0) != 0 || !learning) return;
            // Many starts never get as far as playing. What this start needed is written down right here, with what the last first load needed; the first load is noted anew as soon as there is one.
            if (startNoted == null) { List<string> l; lock (L) l = notes.Where(x => x.stage == 0).Select(Line).ToList(); startNoted = l.ToArray(); Write(key + OnlyStart, startNoted.Concat(keep), $"  Code: noted {l.Count:N0} methods for the start; made ready by other threads from the next start on"); }
            else try { lock (L) { foreach (var x in startNoted) { var p = x.Split('\t'); if (p.Length == 4) seen.Add((p[1], int.Parse(p[2], System.Globalization.NumberStyles.HexNumber))); } } ear = new Ear(); } catch (Exception e) { Problem = e.Message; Stop(false); }
        }
        static readonly object file = new object(); const string OnlyStart = "\tstart"; static string[] keep = Array.Empty<string>(), startNoted; static string Line((int stage, string type, int token, string name) x) => $"{x.stage}\t{x.type}\t{x.token:x8}\t{x.name}";
        static void Write(string head, IEnumerable<string> lines, string say) { var l = new[] { head }.Concat(lines).ToArray(); new Thread(() => { try { lock (file) { File.WriteAllLines(ListPath + ".new", l); File.Move(ListPath + ".new", ListPath, true); } if (say != null) Benchmark.StartupReport.Append(say); } catch (Exception x) { Problem = x.Message; } }) { IsBackground = true }.Start(); }
        // the first game has been playing for a moment: write down what it needed
        public static void Playing() { if (!learning) return; Stop(true); }

        static void Stop(bool write)
        {
            learning = false; var e = ear; ear = null; try { e?.Dispose(); } catch { } if (!write) return;
            List<(int stage, string type, int token, string name)> l; lock (L) { l = notes.ToList(); notes.Clear(); seen.Clear(); }
            var first = l.Where(x => x.stage == 0).Select(Line).ToList(); if (startNoted != null && first.Count < startNoted.Length) first = startNoted.ToList(); var load = l.Where(x => x.stage == 1).Select(Line).ToList(); Write(key, first.Concat(load), $"  Code: noted {first.Count:N0} methods for the start and {load.Count:N0} for the first load; made ready by other threads from the next start on");
        }

        sealed class Ear : EventListener
        {
            protected override void OnEventSourceCreated(EventSource s) { if (s.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(s, EventLevel.Verbose, (EventKeywords)0x10); }
            protected override void OnEventWritten(EventWrittenEventArgs e)
            {
                if (!learning || e.EventName == null || !e.EventName.StartsWith("MethodLoadVerbose")) return;
                try
                {
                    // MethodID, ModuleID, MethodStartAddress, MethodSize, MethodToken, MethodFlags, MethodNamespace, MethodName, MethodSignature
                    uint flags = Convert.ToUInt32(e.Payload[5]); if ((flags & 1) != 0 || (flags & 2) != 0 || (flags & 8) == 0) return; uint tier = flags >> 7 & 7; if (tier == 4 || tier == 5) return;      // made while running, generic, not made here, or a second, better version
                    int token = (int)Convert.ToUInt32(e.Payload[4]); string type = (string)e.Payload[6], name = (string)e.Payload[7]; if (token == 0 || type.StartsWith("System.") || type.StartsWith("Internal.") || type.Contains('[')) return;
                    lock (L) if (seen.Add((type, token))) notes.Add((stage, type, token, name));
                }
                catch { }
            }
        }

        static bool One(MethodBase m)
        {
            if (m.IsAbstract || m.ContainsGenericParameters || m.IsGenericMethod || (m.MethodImplementationFlags & (MethodImplAttributes.AggressiveOptimization | MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime | MethodImplAttributes.Native)) != 0) return false; RuntimeHelpers.PrepareMethod(m.MethodHandle); return true;
        }

        static void Prepare(string[] lines)
        {
            var work = new List<(string type, int token, string name)>(lines.Length); foreach (int st in new[] { "0", "1" }.Select(int.Parse)) foreach (var x in lines.Skip(1)) { var p = x.Split('\t'); if (p.Length == 4 && p[0] == (st == 0 ? "0" : "1")) work.Add((p[1], int.Parse(p[2], System.Globalization.NumberStyles.HexNumber), p[3])); }
            listed = work.Count; if (listed == 0) return; File.WriteAllText(MarkPath, "made ready by other threads; this file is gone when it is finished"); threads = Math.Clamp(Environment.ProcessorCount / 2 - 1, 1, 12); int next = -1, running = threads; var sw = Stopwatch.StartNew(); long cpu = 0;
            for (int t = 0; t < threads; t++) new Thread(() =>
            {
                long c0 = JitInfo.GetCompilationTime(true).Ticks;
                try
                {
                    for (; ; )
                    {
                        int i = Interlocked.Increment(ref next); if (i >= work.Count) break; var (type, token, name) = work[i];
                        try
                        {
                            var ty = Named.Type(type); if (ty == null || ty.ContainsGenericParameters) { Interlocked.Increment(ref missing); continue; }
                            MethodBase m = null; try { m = ty.Module.ResolveMethod(token); } catch { } if (m != null && m.Name == name && m.DeclaringType == ty) { if (One(m)) Interlocked.Increment(ref ready); else Interlocked.Increment(ref missing); continue; }
                            // a new version of a mod: the numbers in it are others now, the names mostly not
                            bool any = false; foreach (var x in ty.GetMember(name, MemberTypes.Method | MemberTypes.Constructor, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) if (x is MethodBase o && One(o)) any = true;
                            if (any) { Interlocked.Increment(ref ready); Interlocked.Increment(ref renumbered); } else Interlocked.Increment(ref missing);
                        }
                        catch { Interlocked.Increment(ref refused); }
                    }
                }
                finally
                {
                    Interlocked.Add(ref cpu, JitInfo.GetCompilationTime(true).Ticks - c0);
                    if (Interlocked.Decrement(ref running) == 0) { seconds = sw.Elapsed.TotalSeconds; cpuMs = TimeSpan.FromTicks(Interlocked.Read(ref cpu)).TotalMilliseconds; done = true; try { File.Delete(MarkPath); } catch { } }
                }
            }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Code ahead" }.Start();
        }
        public static string Report() => Problem != "" ? "code made ready ahead: " + Problem : listed == 0 ? learning ? "code made ready ahead: none yet, this start is being noted" : "" : $"code made ready ahead: {ready:N0} of {listed:N0} methods on {threads} threads" + (done ? $" in {seconds:0.0} s ({cpuMs:0} ms of work)" : ", still going on") + (renumbered > 0 ? $"; {renumbered:N0} found by name after an update" : "") + (missing + refused > 0 ? $"; not there any more {missing}, refused {refused}" : "") + (!learning ? "" : startNoted != null && ear == null ? "; the first load of a game is still to be noted" : "; mods or game changed, being noted anew");
        // how long the threads of the game have waited for code to be made, since the program began (all threads; the improved versions .NET makes in the background are in it as well)
        public static double AllMs => JitInfo.GetCompilationTime().TotalMilliseconds; public static double MineMs => JitInfo.GetCompilationTime(true).TotalMilliseconds; public static long AllMethods => JitInfo.GetCompiledMethodCount();
    }
}
