using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // The parts of one fix go in together or not at all.
    // A fix is an outermost class with all of its patches. They rely on each other: one asks for something to be left out, another one puts it back. If a single one can't be put in (another version of the game) or is taken out later (another mod), the others go too, and the game does that work itself.
    public static class Together
    {
        static readonly Dictionary<Type, HashSet<(MethodBase game, MethodInfo ours)>> put = new Dictionary<Type, HashSet<(MethodBase, MethodInfo)>>(); static readonly Dictionary<Type, string> off = new Dictionary<Type, string>(); static readonly HashSet<Type> failed = new HashSet<Type>(); static bool settled;
        public static readonly List<string> Stuck = new List<string>();      // patches that couldn't be taken out
        internal static Type Fix(Type t) { while (t?.DeclaringType != null) t = t.DeclaringType; return t; }
        public static void Begin() { put.Clear(); off.Clear(); failed.Clear(); Stuck.Clear(); settled = false; }
        public static void Failed(Type part) => failed.Add(Fix(part));
        // are all parts of it in? (before anything was put in, in tests, nobody can tell: yes)
        public static bool In(Type fix) => !settled || put.ContainsKey(fix) && !off.ContainsKey(fix);
        public static string Why(Type fix) => off.TryGetValue(fix, out var w) ? w : "";
        static Dictionary<Type, HashSet<(MethodBase, MethodInfo)>> Now(Harmony h)
        {
            var r = new Dictionary<Type, HashSet<(MethodBase, MethodInfo)>>(); foreach (var m in h.GetPatchedMethods().ToList())
            {
                var i = Harmony.GetPatchInfo(m); if (i == null) continue; foreach (var p in i.Prefixes.Concat(i.Postfixes).Concat(i.Transpilers).Concat(i.Finalizers)) if (p.owner == h.Id) { var f = Fix(p.PatchMethod?.DeclaringType); if (f == null) continue; if (!r.TryGetValue(f, out var s)) r[f] = s = new HashSet<(MethodBase, MethodInfo)>(); s.Add((m, p.PatchMethod)); }
            }
            return r;
        }
        // after everything was put in: whatever has a part that failed goes out again
        public static void Settle(Harmony h) { put.Clear(); foreach (var k in Now(h)) put[k.Key] = k.Value; settled = true; foreach (var f in failed.ToList()) Out(h, f, "a part of it couldn't be put in"); }
        // after other mods were looked at: is every part still there?
        public static void Look(Harmony h)
        {
            if (!settled) return; var now = Now(h); foreach (var k in put.ToList()) { if (off.ContainsKey(k.Key)) { if (now.TryGetValue(k.Key, out var rest) && rest.Count > 0) Out(h, k.Key, off[k.Key]); continue; } int there = now.TryGetValue(k.Key, out var s) ? k.Value.Count(s.Contains) : 0; if (there < k.Value.Count) Out(h, k.Key, there == 0 ? "stepped aside for another mod" : $"{k.Value.Count - there} of its {k.Value.Count} parts are gone"); }
        }
        static void Out(Harmony h, Type fix, string why)
        {
            bool first = !off.ContainsKey(fix); off[fix] = why; if (!put.TryGetValue(fix, out var l)) return; foreach (var (m, p) in l)
            {
                try { h.Unpatch(m, p); } catch (Exception e) { Stuck.Add($"{m.DeclaringType?.Name}.{m.Name} ({fix.Name}): {(e.InnerException ?? e).Message}"); continue; }
                var i = Harmony.GetPatchInfo(m); if (i != null && i.Prefixes.Concat(i.Postfixes).Concat(i.Transpilers).Concat(i.Finalizers).Any(x => x.owner == h.Id && x.PatchMethod == p)) Stuck.Add($"{m.DeclaringType?.Name}.{m.Name} ({fix.Name}): still there");
            }
            if (first && why != "stepped aside for another mod") Log.Warning($"[Gone to Plaid] {fix.Name} is left out completely: {why}. The game does this itself.");
        }
        public static string Report() => (off.Count == 0 ? "" : "  Left out as a whole: " + string.Join("; ", off.Select(k => k.Key.Name + " (" + k.Value + ")")) + "\n") + (Stuck.Count == 0 ? "" : "  COULD NOT BE TAKEN OUT: " + string.Join("; ", Stuck.Distinct()) + "\n");
    }
}
