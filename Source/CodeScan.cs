using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using HarmonyLib;
using Verse;
using GoneToPlaid.Benchmark;

namespace GoneToPlaid
{
    // Reads once through the code of the game and of all loaded mods (on all processor cores, a fraction of a second) and
    // notes which methods write one of the watched fields and which ones touch the map's list of everything on it.
    public static class CodeScan
    {
        public static double ms; public static int methods;
        static Dictionary<FieldInfo, List<MethodBase>> writers, users;
        static readonly HashSet<FieldInfo> asked = new HashSet<FieldInfo>();
        public static readonly FieldInfo Spawned = AccessTools.Field(typeof(Map), nameof(Map.spawnedThings));

        static IEnumerable<Assembly> Code() => new[] { typeof(Pawn).Assembly }.Concat(LoadedModManager.RunningModsListForReading?.SelectMany(m => m.assemblies.loadedAssemblies) ?? Enumerable.Empty<Assembly>())
            .Where(a => a != typeof(CodeScan).Assembly && !a.FullName.StartsWith("0Harmony")).Distinct();

        // read once on another thread while the game reads its data files, for everything this mod will ask
        static Task ahead;
        public static void Ahead() { ahead = Task.Run(() => { try { Read(PartMarks.Watched.Concat(PawnTick.Watched).Concat(PawnStates.Watched).Where(f => f != null).ToList()); } catch { writers = users = null; asked.Clear(); } }); }
        static void Wait() { var a = ahead; if (a == null) return; a.Wait(); ahead = null; }

        public static List<MethodBase> Writers(IEnumerable<FieldInfo> fields)
        {
            Wait(); var want = fields.ToList(); if (writers == null || want.Any(f => !asked.Contains(f))) Read(want);
            return want.SelectMany(f => writers.TryGetValue(f, out var l) ? l : new List<MethodBase>()).Distinct().ToList();
        }
        // everyone who reads the field, takes its address or writes it
        public static List<MethodBase> Users(FieldInfo f) { Wait(); if (users == null || !asked.Contains(f)) Read(new List<FieldInfo> { f }); return users.TryGetValue(f, out var l) ? l.Distinct().ToList() : new List<MethodBase>(); }

        static void Read(List<FieldInfo> more)
        {
            foreach (var f in more) asked.Add(f); asked.Add(Spawned);
            var sw = Stopwatch.StartNew(); int n = 0; var w = new ConcurrentBag<(FieldInfo f, MethodBase m)>(); var u = new ConcurrentBag<(FieldInfo f, MethodBase m)>(); var home = typeof(Pawn).Module; var known = new HashSet<int>(asked.Where(f => f.Module == home).Select(f => f.MetadataToken));
            foreach (var a in Code())
            {
                var types = AccessTools.GetTypesFromAssembly(a).Where(t => t != null && !t.ContainsGenericParameters).ToArray(); var memo = new ConcurrentDictionary<int, FieldInfo>();
                Parallel.ForEach(types, t =>
                {
                    MethodBase[] all; try { all = t.GetMethods(AccessTools.allDeclared).Cast<MethodBase>().ToArray(); } catch { return; }
                    foreach (var m in all)
                    {
                        if (m.ContainsGenericParameters) continue; byte[] il = null; try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { } if (il == null) continue; System.Threading.Interlocked.Increment(ref n);
                        // a quick look at the bytes first (0x7B read, 0x7C address, 0x7D write); only where something fits are the instructions taken apart
                        bool maybe = false; for (int i = 0; i + 4 < il.Length && !maybe; i++) { byte b = il[i]; if (b < 0x7B || b > 0x7D) continue; int tok = BitConverter.ToInt32(il, i + 1); maybe = m.Module == home ? known.Contains(tok) : il[i + 4] == 0x0A; }
                        if (!maybe) continue;
                        foreach (var (op, tok) in PawnWatch.Tokens(il))
                        {
                            if (op != OpCodes.Stfld && op != OpCodes.Ldfld && op != OpCodes.Ldflda) continue; if (m.Module == home && !known.Contains(tok)) continue;
                            var f = memo.GetOrAdd(tok, k => { try { return m.Module.ResolveMember(k) as FieldInfo; } catch { return null; } }); if (f == null || !asked.Contains(f)) continue;
                            if (op == OpCodes.Stfld) w.Add((f, m)); u.Add((f, m));
                        }
                    }
                });
            }
            Dictionary<FieldInfo, List<MethodBase>> Sort(IEnumerable<(FieldInfo f, MethodBase m)> x) => x.GroupBy(y => y.f).ToDictionary(g => g.Key, g => g.Select(y => y.m).Distinct().OrderBy(m => m.DeclaringType.FullName + "." + m.Name, StringComparer.Ordinal).ThenBy(m => m.MetadataToken).ToList());
            writers = Sort(w); users = Sort(u); methods = n; ms += sw.Elapsed.TotalMilliseconds;
        }
    }
}
