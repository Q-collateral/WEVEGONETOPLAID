using System; using System.Collections.Generic; using System.Globalization; using System.Linq; using System.Reflection; using System.Reflection.Emit; using System.Text; using System.Text.RegularExpressions; using HarmonyLib; using UnityEngine; using Verse;

namespace GoneToPlaid.Benchmark
{
    // night play ... roots=1: how often does the game take a square root, and where? Every place in the game's own code that takes one, itself or through a distance function, gets a counter in front of it.
    public static class RootCount
    {
        public static long[] n = new long[4096]; static readonly List<string> place = new List<string>(); static Harmony h; static MethodBase now; static long[] before = new long[4096]; public static bool On => h != null; static readonly HashSet<MethodInfo> roots = new HashSet<MethodInfo>();
        static bool Helper(string n) => Regex.IsMatch(n, "^(DistanceTo|Distance|get_magnitude|Magnitude|get_Magnitude|get_normalized|Normalize|MagnitudeHorizontal|get_LengthHorizontal|Sqrt|ClampMagnitude|ApproxDistanceInTiles|DistanceToMouse)$");
        public static string Start()
        {
            if (h != null) return ""; foreach (var t in new[] { typeof(Mathf), typeof(Math), typeof(MathF), typeof(Vector2), typeof(Vector3) }) foreach (var m in t.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public)) if (Helper(m.Name)) roots.Add(m); var types = typeof(Thing).Assembly.GetTypes(); var helpers = new List<MethodInfo>(); foreach (var t in types) foreach (var m in AccessTools.GetDeclaredMethods(t)) if (Helper(m.Name) && !m.IsGenericMethod) helpers.Add(m);
            foreach (var m in helpers) roots.Add(m); h = new Harmony("wevegone.toplaid.roots"); var put = new HarmonyMethod(typeof(RootCount), nameof(Put)); int funcs = 0, failed = 0; string why = ""; foreach (var t in types) { if (t.ContainsGenericParameters) continue; foreach (var m in AccessTools.GetDeclaredMethods(t).Cast<MethodBase>().Concat(AccessTools.GetDeclaredConstructors(t))) { if (m.IsAbstract || m.ContainsGenericParameters || m is MethodInfo mi && roots.Contains(mi)) continue; try { if (m.GetMethodBody() == null || !Uses(m)) continue; now = m; h.Patch(m, transpiler: put); funcs++; } catch (Exception e) { failed++; if (failed < 4) why += $" {t.Name}.{m.Name}: {(e.InnerException ?? e).Message.Split('\n')[0]};"; } } }
            return $"{place.Count} places with a square root in {funcs} functions get a counter, {failed} functions could not be counted" + why;
        }
        static bool Uses(MethodBase m) { var il = m.GetMethodBody().GetILAsByteArray(); var mod = m.Module; for (int i = 0; i + 4 < il.Length; i++) if (il[i] == 0x28 || il[i] == 0x6F) { int tok = BitConverter.ToInt32(il, i + 1); int kind = tok >>> 24; if (kind != 0x06 && kind != 0x0A) continue; try { if (mod.ResolveMethod(tok, m.DeclaringType?.GetGenericArguments(), null) is MethodInfo r && roots.Contains(r)) return true; } catch { } } return false; }
        static IEnumerable<CodeInstruction> Put(IEnumerable<CodeInstruction> code)
        {
            foreach (var c in code)
            {
                if ((c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt) && c.operand is MethodInfo r && roots.Contains(r) && place.Count < n.Length)
                { int k = place.Count; place.Add($"{now.DeclaringType?.FullName}.{now.Name}\t{r.DeclaringType?.Name}.{r.Name}"); var first = new CodeInstruction(OpCodes.Ldsfld, AccessTools.Field(typeof(RootCount), nameof(n))) { labels = c.labels, blocks = c.blocks.Where(b => b.blockType != ExceptionBlockType.EndExceptionBlock).ToList() }; c.labels = new List<Label>(); c.blocks = c.blocks.Where(b => b.blockType == ExceptionBlockType.EndExceptionBlock).ToList(); yield return first; yield return new CodeInstruction(OpCodes.Ldc_I4, k); yield return new CodeInstruction(OpCodes.Ldelema, typeof(long)); yield return new CodeInstruction(OpCodes.Dup); yield return new CodeInstruction(OpCodes.Ldind_I8); yield return new CodeInstruction(OpCodes.Ldc_I4_1); yield return new CodeInstruction(OpCodes.Conv_I8); yield return new CodeInstruction(OpCodes.Add); yield return new CodeInstruction(OpCodes.Stind_I8); }
                yield return c;
            }
        }
        public static void Mark() => Array.Copy(n, before, n.Length);
        // what was counted since the last mark
        public static string Table(string what, int ticks)
        {
            var l = new List<(long c, string p)>(); long all = 0; for (int i = 0; i < place.Count; i++) { long c = n[i] - before[i]; if (c > 0) { l.Add((c, place[i])); all += c; } } var sb = new StringBuilder($"# {what}: {all:N0} square roots at {l.Count} of {place.Count} places" + (ticks > 0 ? $", {all / (double)ticks:N1} a tick" : "") + $"; at 3 ns each {all * 3e-6:0.00} ms in all\ntimes\t{(ticks > 0 ? "a tick" : "")}\tfunction\troot through\n"); foreach (var (c, p) in l.OrderByDescending(x => x.c)) sb.AppendLine($"{c}\t{(ticks > 0 ? (c / (double)ticks).ToString("0.###", CultureInfo.InvariantCulture) : "")}\t{p}"); Mark(); return sb.ToString();
        }
        public static void Stop() { if (h == null) return; h.UnpatchAll("wevegone.toplaid.roots"); h = null; place.Clear(); Array.Clear(n); Array.Clear(before); }
    }
}
