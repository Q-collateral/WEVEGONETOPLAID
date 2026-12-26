using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // Which other mods change the same game methods as this mod, written to CompatReport.txt, and stepping aside where
    // that matters. A fix whose prefix can stand in for the game's method would keep another mod's prefix or code change
    // on that method from having its effect, so where another mod has a prefix or a code change (transpiler) on such a
    // method, this mod's prefix there is taken off and the game's method (with the other mod's changes) runs as usual.
    // Code changes of this mod's own check the code they expect and leave it alone when it is different, so they stay.
    // Checked when the optimizations are put in and again at the main menu (mods that patch later are seen then).
    public static class CompatReport
    {
        public static string ReportPath => Path.Combine(Benchmark.Bench.Folder, "CompatReport.txt");
        public static readonly List<string> steppedAside = new List<string>();
        public static int overlaps;

        static string ModOf(MethodInfo m)
        {
            try
            {
                var asm = m?.DeclaringType?.Assembly;
                if (asm == null) return "?";
                foreach (var mod in LoadedModManager.RunningModsListForReading)
                    if (mod.assemblies?.loadedAssemblies?.Contains(asm) == true) return mod.Name;
                return asm.GetName().Name;
            }
            catch { return "?"; }
        }

        static Type Outer(MethodInfo m)
        {
            var t = m?.DeclaringType;
            while (t?.DeclaringType != null) t = t.DeclaringType;
            return t;
        }

        public static void Run(Harmony mine, string when)
        {
            try
            {
                var sb = new StringBuilder();
                int methods = 0; overlaps = 0;
                var lines = new List<string>();
                var stepAside = new Dictionary<Type, string>();   // fix -> the method that made it step aside
                var patched = mine.GetPatchedMethods().ToList();
                foreach (var m in patched)
                {
                    var info = Harmony.GetPatchInfo(m);
                    if (info == null || !info.Owners.Contains(mine.Id)) continue;
                    methods++;
                    if (!info.Owners.Any(o => !Optimizations.IsMine(o))) continue;
                    overlaps++;
                    string name = (m.DeclaringType?.FullName ?? "?") + "." + m.Name;
                    var theirs = new List<string>();
                    foreach (var p in info.Prefixes.Where(p => !Optimizations.IsMine(p.owner))) theirs.Add(ModOf(p.PatchMethod) + " prefix");
                    foreach (var p in info.Postfixes.Where(p => !Optimizations.IsMine(p.owner))) theirs.Add(ModOf(p.PatchMethod) + " postfix");
                    foreach (var p in info.Transpilers.Where(p => !Optimizations.IsMine(p.owner))) theirs.Add(ModOf(p.PatchMethod) + " code change");
                    foreach (var p in info.Finalizers.Where(p => !Optimizations.IsMine(p.owner))) theirs.Add(ModOf(p.PatchMethod) + " finalizer");
                    // a prefix of ours that can stand in for the method keeps a code change of theirs from running, and
                    // a prefix of theirs that can skip the method wouldn't stop ours: both matter; their postfixes don't
                    bool theirsMatter = info.Prefixes.Any(p => !Optimizations.IsMine(p.owner) && p.PatchMethod.ReturnType == typeof(bool))
                        || info.Transpilers.Any(p => !Optimizations.IsMine(p.owner));
                    var ourStandIns = info.Prefixes.Where(p => p.owner == mine.Id && p.PatchMethod.ReturnType == typeof(bool)).ToList();
                    string what = "";
                    if (theirsMatter && ourStandIns.Count > 0)
                    {
                        foreach (var p in ourStandIns) { var fix = Outer(p.PatchMethod); if (fix != null && !stepAside.ContainsKey(fix)) stepAside[fix] = name; }
                        what = " -> " + string.Join(", ", ourStandIns.Select(p => Outer(p.PatchMethod)?.Name ?? "?").Distinct()) + " steps aside";
                    }
                    lines.Add("  " + name + ": " + string.Join(", ", theirs.Distinct()) + what);
                }
                // a fix steps aside as a whole: all of its patches go, wherever they are (its parts work together)
                if (stepAside.Count > 0)
                {
                    foreach (var m in patched)
                    {
                        var info = Harmony.GetPatchInfo(m);
                        if (info == null) continue;
                        foreach (var p in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers).Where(p => p.owner == mine.Id).ToList())
                            if (stepAside.ContainsKey(Outer(p.PatchMethod) ?? typeof(object))) { try { mine.Unpatch(m, p.PatchMethod); } catch { } }
                    }
                    foreach (var kv in stepAside)
                        if (!steppedAside.Contains(kv.Key.Name))
                        {
                            steppedAside.Add(kv.Key.Name);
                            Log.Message("[Gone to Plaid] Another mod also changes " + kv.Value + "; this mod's " + kv.Key.Name + " steps aside (see CompatReport.txt).");
                        }
                }
                sb.AppendLine("==================== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + " (" + when + "), " + LoadedModManager.RunningModsListForReading.Count + " mods");
                sb.AppendLine($"  This mod changes {methods} game methods; {overlaps} of them are also changed by other mods" + (steppedAside.Count > 0 ? "; stepped aside: " + string.Join(", ", steppedAside) : "") + ".");
                foreach (var l in lines) sb.AppendLine(l);
                if (lines.Count == 0) sb.AppendLine("  No other mod changes the methods this mod changes.");
                Directory.CreateDirectory(Benchmark.Bench.Folder);
                File.WriteAllText(ReportPath, sb.ToString());
            }
            catch (Exception e) { Log.Warning("[Gone to Plaid] Compatibility report: " + e.Message); }
        }
    }
}
