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
    // on that method from having its effect. ModCompat knows which pieces can stay all the same, and which only have to be asked
    // after the other mod's. For all others, where another mod has a prefix or a code change (transpiler) on such a
    // method, this mod's prefix there is taken off and the game's method (with the other mod's changes) runs as usual.
    // Code changes of this mod's own check the code they expect and leave it alone when it is different, so they stay.
    // Checked when the optimizations are put in and again at the main menu (mods that patch later are seen then).
    public static class CompatReport
    {
        public static string ReportPath => Path.Combine(Benchmark.Bench.Folder, "CompatReport.txt");
        public static readonly List<string> steppedAside = new List<string>();
        public static readonly Dictionary<string, (string method, string mods)> why = new Dictionary<string, (string, string)>();     // fix -> the game's method, and the other mods that change it

        // For the list of mods that work together with this one: each mod with the pieces of game code that both change, and the fixes of this mod that it switches off
        public static string Table()
        {
            var by = new Dictionary<string, (HashSet<string> pieces, HashSet<string> off)>(); (HashSet<string> pieces, HashSet<string> off) Of(string mod) { if (!by.TryGetValue(mod, out var x)) by[mod] = x = (new HashSet<string>(), new HashSet<string>()); return x; }
            foreach (var m in Harmony.GetAllPatchedMethods().ToList())
            {
                var info = Harmony.GetPatchInfo(m); if (info == null || !info.Owners.Any(Optimizations.IsMine)) continue;
                foreach (var p in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)) if (!Optimizations.IsMine(p.owner) && !ModCompat.OnlyPreviews(p)) Of(ModOf(p.PatchMethod)).pieces.Add((m.DeclaringType?.Name ?? "?") + "." + m.Name);
            }
            foreach (var kv in why) foreach (var mod in kv.Value.mods.Split(new[] { "; " }, StringSplitOptions.RemoveEmptyEntries)) Of(mod).off.Add(kv.Key + " (" + kv.Value.method + ")");
            var sb = new StringBuilder("mod\tid\tshared pieces\tfixes switched off\twhich fixes\twhich pieces\n");
            foreach (var mod in LoadedModManager.RunningModsListForReading) { by.TryGetValue(mod.Name, out var x); by.Remove(mod.Name); sb.AppendLine($"{mod.Name}\t{mod.PackageIdPlayerFacing}\t{x.pieces?.Count ?? 0}\t{x.off?.Count ?? 0}\t{(x.off == null ? "" : string.Join("; ", x.off.OrderBy(q => q)))}\t{(x.pieces == null ? "" : string.Join("; ", x.pieces.OrderBy(q => q)))}"); }
            foreach (var kv in by) sb.AppendLine($"{kv.Key}\t?\t{kv.Value.pieces.Count}\t{kv.Value.off.Count}\t{string.Join("; ", kv.Value.off)}\t{string.Join("; ", kv.Value.pieces)}"); return sb.ToString();
        }
        // for each code file of another mod: how many of the functions this mod changes it changes too
        public static Dictionary<Assembly, int> Shared()
        {
            var r = new Dictionary<Assembly, int>(); foreach (var m in Harmony.GetAllPatchedMethods().ToList())
            {
                var info = Harmony.GetPatchInfo(m); if (info == null || !info.Owners.Any(Optimizations.IsMine)) continue; var here = new HashSet<Assembly>();
                foreach (var p in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)) if (!Optimizations.IsMine(p.owner) && p.PatchMethod?.DeclaringType?.Assembly is Assembly a && here.Add(a)) r[a] = r.TryGetValue(a, out int n) ? n + 1 : 1;
            }
            return r;
        }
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
                    foreach (var p in info.Prefixes.Where(p => !Optimizations.IsMine(p.owner) && !ModCompat.OnlyPreviews(p))) theirs.Add(ModOf(p.PatchMethod) + " prefix");
                    foreach (var p in info.Postfixes.Where(p => !Optimizations.IsMine(p.owner) && !ModCompat.OnlyPreviews(p))) theirs.Add(ModOf(p.PatchMethod) + " postfix");
                    foreach (var p in info.Transpilers.Where(p => !Optimizations.IsMine(p.owner) && !ModCompat.OnlyPreviews(p))) theirs.Add(ModOf(p.PatchMethod) + " code change");
                    foreach (var p in info.Finalizers.Where(p => !Optimizations.IsMine(p.owner) && !ModCompat.OnlyPreviews(p))) theirs.Add(ModOf(p.PatchMethod) + " finalizer");
                    // a prefix of ours that can stand in for the method keeps a code change of theirs from running, and
                    // a prefix of theirs that can skip the method wouldn't stop ours: both matter; their postfixes don't
                    bool theirsMatter = info.Prefixes.Any(p => !Optimizations.IsMine(p.owner) && !ModCompat.OnlyPreviews(p) && p.PatchMethod.ReturnType == typeof(bool) && !(p.priority > Priority.Normal && GroupsFast.Harmless(p.PatchMethod)))
                        || info.Transpilers.Any(p => !Optimizations.IsMine(p.owner) && !ModCompat.OnlyPreviews(p));
                    var ourStandIns = info.Prefixes.Where(p => p.owner == mine.Id && p.PatchMethod.ReturnType == typeof(bool)).ToList();
                    string what = "";
                    if (theirsMatter && ourStandIns.Count > 0)
                    {
                        // what is known about these mods (ModCompat): some of this mod's pieces can stay, others only have to be asked after theirs
                        var stay = new List<string>(); var after = new List<Patch>(); foreach (var p in ourStandIns.ToList()) { string fix = Outer(p.PatchMethod)?.Name; var v = ModCompat.About(fix, info, m); if (v == ModCompat.Verdict.Aside) continue; ourStandIns.Remove(p); if (v == ModCompat.Verdict.After) after.Add(p); else stay.Add(fix); }
                        if (after.Count > 0) { try { ModCompat.GoLast(mine, m, info, after); what += " -> " + string.Join(", ", after.Select(p => Outer(p.PatchMethod)?.Name).Distinct()) + " answers after theirs"; } catch (Exception e) { Log.Warning("[Gone to Plaid] " + name + ": " + (e.InnerException ?? e).Message); ourStandIns.AddRange(after); } } if (stay.Count > 0) what += " -> " + string.Join(", ", stay.Distinct()) + " stays";
                    }
                    if (theirsMatter && ourStandIns.Count > 0)
                    {
                        string who = string.Join("; ", info.Prefixes.Where(p => p.PatchMethod.ReturnType == typeof(bool)).Concat(info.Transpilers).Where(p => !Optimizations.IsMine(p.owner) && !ModCompat.OnlyPreviews(p)).Select(p => ModOf(p.PatchMethod)).Distinct());
                        foreach (var p in ourStandIns) { var fix = Outer(p.PatchMethod); if (fix == null) continue; if (!stepAside.ContainsKey(fix)) stepAside[fix] = name; if (!why.TryGetValue(fix.Name, out var w)) why[fix.Name] = ((m.DeclaringType?.Name ?? "?") + "." + m.Name, who); else why[fix.Name] = (w.method, string.Join("; ", (w.mods + "; " + who).Split(new[] { "; " }, StringSplitOptions.RemoveEmptyEntries).Distinct())); }
                        what += " -> " + string.Join(", ", ourStandIns.Select(p => Outer(p.PatchMethod)?.Name ?? "?").Distinct()) + " steps aside";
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
                            if (stepAside.ContainsKey(Outer(p.PatchMethod) ?? typeof(object))) { try { mine.Unpatch(m, p.PatchMethod); } catch (Exception e) { Together.Stuck.Add($"{m.DeclaringType?.Name}.{m.Name}: {(e.InnerException ?? e).Message}"); } }
                    }
                    foreach (var kv in stepAside)
                        if (!steppedAside.Contains(kv.Key.Name))
                        {
                            steppedAside.Add(kv.Key.Name);
                            Log.Message("[Gone to Plaid] Another mod (" + (why.TryGetValue(kv.Key.Name, out var w) ? w.mods : "?") + ") also changes " + kv.Value + "; this mod's " + kv.Key.Name + " steps aside (see CompatReport.txt).");
                        }
                }
                Together.Look(mine);
                sb.AppendLine("==================== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + " (" + when + "), " + LoadedModManager.RunningModsListForReading.Count + " mods");
                sb.AppendLine($"  This mod changes {methods} game methods; {overlaps} of them are also changed by other mods" + (steppedAside.Count > 0 ? "; stepped aside: " + string.Join(", ", steppedAside) : "") + ".");
                sb.Append(Together.Report()); foreach (var l in lines) sb.AppendLine(l);
                if (lines.Count == 0) sb.AppendLine("  No other mod changes the methods this mod changes."); sb.Append(ModCompat.Report());
                Directory.CreateDirectory(Benchmark.Bench.Folder);
                File.WriteAllText(ReportPath, sb.ToString());
            }
            catch (Exception e) { Log.Warning("[Gone to Plaid] Compatibility report: " + e.Message); }
        }
    }
}
