using System; using System.Collections.Generic; using System.Globalization; using System.Linq; using System.Reflection; using System.Reflection.Emit; using System.Runtime.CompilerServices; using System.Text; using System.Text.RegularExpressions; using HarmonyLib; using UnityEngine; using Verse;

namespace GoneToPlaid.Benchmark
{
    // night play ... roots=1: how often is a square root taken, and where? Every place in the game's own code and in this mod's that takes one, itself or through a distance function, gets a counter in front of it.
    // roots=2: the same for everything else a processor or the memory is slow at: sines, powers, noise, curves, whole divisions, lists searched from the start or shifted along (with how many entries were passed over),
    // sorting, LINQ, looking things up by name, parts of a thing, values of a thing, rooms, ways. The times of such a run mean nothing, the numbers do. Each core counts for itself.
    public static class RootCount
    {
        const int Most = 1 << 16; sealed class Own { public readonly long[] n = new long[Most], len = new long[Most]; } static readonly List<Own> all = new List<Own>(); [ThreadStatic] static Own own; static long[] before = new long[Most], beforeLen = new long[Most];
        static readonly List<(string where, string what, int kind)> place = new List<(string, string, int)>(); static Harmony h; static MethodBase now; public static bool On => h != null;
        static readonly string[] kinds = { "square roots", "sines, angles, turning", "powers, exponents, logarithms", "noise", "curves", "divisions that aren't by a fixed number", "remainders that aren't by a fixed number", "lists searched from the start", "entries put into or taken out of the middle of a list", "sorting", "LINQ", "looked up in a table", "parts of a thing (comps)", "values of a thing (stats)", "region, room or district of a tile", "can it be reached?", "dice", "locks" };
        // what one of them costs roughly on this kind of processor, in ns, only to put the numbers in proportion (a list: for each entry passed over)
        static readonly double[] ns = { 4, 14, 25, 60, 25, 4, 6, 0.6, 0.15, 400, 80, 8, 8, 500, 12, 150, 4, 20 };
        static readonly Dictionary<MethodInfo, int> known = new Dictionary<MethodInfo, int>(); static bool every;
        static bool Helper(string n) => Regex.IsMatch(n, "^(DistanceTo|Distance|get_magnitude|Magnitude|get_Magnitude|get_normalized|Normalize|MagnitudeHorizontal|get_LengthHorizontal|Sqrt|ClampMagnitude|ApproxDistanceInTiles|DistanceToMouse)$");
        static int KindOf(MethodInfo m)
        {
            var t = m.DeclaringType; if (t == null) return -1; string n = m.Name, tn = t.IsGenericType ? t.GetGenericTypeDefinition().Name : t.Name; bool own = t.Assembly == typeof(Thing).Assembly || t.Assembly == typeof(RootCount).Assembly;
            if ((own || t == typeof(Mathf) || t == typeof(Math) || t == typeof(MathF) || t == typeof(Vector2) || t == typeof(Vector3)) && Helper(n) && !m.IsGenericMethod) return 0; if (tn.StartsWith("Vector") && t.Namespace == "System.Runtime.Intrinsics" && n == "Sqrt" || t.Namespace == "System.Runtime.Intrinsics.X86" && n.StartsWith("Sqrt")) return 0; if (!every) return -1;
            if (t == typeof(Math) || t == typeof(MathF) || t == typeof(Mathf)) return Regex.IsMatch(n, "^(Sin|Cos|Tan|Atan|Atan2|Asin|Acos|SinCos)$") ? 1 : Regex.IsMatch(n, "^(Pow|Exp|Log|Log10|Log2)$") ? 2 : -1;
            if (t == typeof(Quaternion) && (n == "AngleAxis" || n == "Euler" || n == "LookRotation") || n == "AngleFlat" || n == "ToAngleFlat" || n == "RotatedBy" && t.Name.StartsWith("Vector")) return 1; if (n == "GetValue" && t.Namespace == "Verse.Noise") return 3; if (t == typeof(SimpleCurve) && n == "Evaluate") return 4;
            if (tn == "List`1") { switch (n) { case "Contains": case "IndexOf": case "Remove": case "Find": case "FindIndex": case "Exists": return 7; case "Insert": case "RemoveAt": case "InsertRange": case "RemoveRange": return 8; case "Sort": return 9; } return -1; } if (t == typeof(Array) && n == "Sort") return 9; if (t == typeof(Enumerable)) return 10;
            if ((tn == "Dictionary`2" || tn == "HashSet`1") && (n == "TryGetValue" || n == "ContainsKey" || n == "get_Item" || n == "set_Item" || n == "Contains" || n == "Add" || n == "Remove")) return 11; if (n == "GetComp" || n == "TryGetComp") return 12; if (n == "GetStatValue") return 13; if (n == "GetRegion" || n == "GetRoom" || n == "GetDistrict") return 14; if (n == "CanReach") return 15; if (t == typeof(Rand)) return 16; if (t == typeof(System.Threading.Monitor) && n == "Enter") return 17; return -1;
        }
        static int Kind(MethodInfo m) { if (known.TryGetValue(m, out int k)) return k; return known[m] = KindOf(m); }
        // (called at every counted place)
        static Own New() { var o = new Own(); lock (all) all.Add(o); return own = o; }
        public static void Hit(int k) => (own ?? New()).n[k]++;
        public static bool ContainsN<T>(List<T> l, T x, int k) { int i = l.IndexOf(x); var o = own ?? New(); o.n[k]++; o.len[k] += i < 0 ? l.Count : i + 1; return i >= 0; }
        public static int IndexOfN<T>(List<T> l, T x, int k) { int i = l.IndexOf(x); var o = own ?? New(); o.n[k]++; o.len[k] += i < 0 ? l.Count : i + 1; return i; }
        public static bool RemoveN<T>(List<T> l, T x, int k) { int i = l.IndexOf(x); var o = own ?? New(); o.n[k]++; o.len[k] += i < 0 ? l.Count : l.Count; if (i < 0) return false; l.RemoveAt(i); return true; }
        public static void RemoveAtN<T>(List<T> l, int i, int k) { var o = own ?? New(); o.n[k]++; o.len[k] += Math.Max(0, l.Count - i); l.RemoveAt(i); }
        public static void InsertN<T>(List<T> l, int i, T x, int k) { var o = own ?? New(); o.n[k]++; o.len[k] += Math.Max(0, l.Count - i); l.Insert(i, x); }

        public static string Start(bool everything = false)
        {
            if (h != null) return ""; every = everything; known.Clear(); var watch = System.Diagnostics.Stopwatch.StartNew(); h = new Harmony("wevegone.toplaid.roots"); var put = new HarmonyMethod(typeof(RootCount), nameof(Put)) { priority = Priority.Last - 100 }; int funcs = 0, mine = 0, failed = 0, looked = 0; string why = "";
            foreach (var asm in new[] { typeof(Thing).Assembly, typeof(RootCount).Assembly }) foreach (var t in asm.GetTypes())
            {
                bool me = asm == typeof(RootCount).Assembly; if (t.ContainsGenericParameters || t == typeof(RootCount) || me && (t.Namespace == "GoneToPlaid.Benchmark" && t.Name != "PawnStates" || typeof(System.Diagnostics.Tracing.EventListener).IsAssignableFrom(t) || t.Name.StartsWith("Night") || t == typeof(CleanUps) || t == typeof(Guard))) continue;
                foreach (var m in AccessTools.GetDeclaredMethods(t).Cast<MethodBase>().Concat(AccessTools.GetDeclaredConstructors(t)))
                {
                    if (m.IsAbstract || m.ContainsGenericParameters || m is MethodInfo mi && Kind(mi) == 0 && Helper(mi.Name)) continue; if (me && (m.IsDefined(typeof(HarmonyReversePatch), false) || t.Name == "Original" || m.GetCustomAttribute<HarmonyPatch>() != null || m.Name == "Transpiler" || m.Name == "Prepare" || m.Name.StartsWith("TargetMethod"))) continue; try { if (m.GetMethodBody() == null) continue; looked++; if (!Uses(m)) continue; now = m; h.Patch(m, transpiler: put); funcs++; if (me) mine++; } catch (Exception e) { failed++; if (failed <= 5) why += $"; {t.Name}.{m.Name}: {(e.InnerException ?? e).Message.Split('\n')[0]}"; } if (place.Count >= Most - 64) break;
                    if (funcs % 200 == 0) Guard.Beat();
                }
            }
            return $"{place.Count:N0} places in {funcs:N0} of {looked:N0} functions get a counter ({mine:N0} of them this mod's), {failed} functions could not be counted, in {watch.Elapsed.TotalSeconds:0.0} s{why}";
        }
        static bool Uses(MethodBase m)
        {
            var il = m.GetMethodBody().GetILAsByteArray(); var mod = m.Module; Type[] ta = m.DeclaringType != null && m.DeclaringType.IsGenericType ? m.DeclaringType.GetGenericArguments() : null;
            for (int i = 0; i < il.Length;)
            {
                int op = il[i]; if (op == 0xFE && i + 1 < il.Length) op = 0xFE00 | il[i + 1]; if (every && (op == 0x5B || op == 0x5C || op == 0x5D || op == 0x5E) && !Fixed(il, i)) return true; if ((op == 0x28 || op == 0x6F) && i + 4 < il.Length) try { if (mod.ResolveMethod(BitConverter.ToInt32(il, i + 1), ta, null) is MethodInfo r && Kind(r) >= 0) return true; } catch { }
                i += Size(il, i, op);
            }
            return false;
        }
        static bool Fixed(byte[] il, int i) => i > 0 && (il[i - 1] >= 0x15 && il[i - 1] <= 0x1E || i > 1 && il[i - 2] == 0x1F || i > 4 && (il[i - 5] == 0x20 || il[i - 5] == 0x22) || i > 8 && il[i - 9] == 0x23);
        static readonly int[] one = new int[256], two = new int[256]; static RootCount()
        {
            foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)) if (f.GetValue(null) is OpCode o) { int n = o.OperandType switch { OperandType.InlineNone => 0, OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1, OperandType.InlineVar => 2, OperandType.InlineI8 or OperandType.InlineR => 8, OperandType.InlineSwitch => -1, _ => 4 }; if (o.Size == 1) one[o.Value & 255] = n; else two[o.Value & 255] = n; }
        }
        static int Size(byte[] il, int i, int op) { if (op == 0x45) return 5 + 4 * BitConverter.ToInt32(il, i + 1); return op > 255 ? 2 + two[op & 255] : 1 + one[op]; }
        static bool Constant(CodeInstruction c) { var o = c.opcode; return o == OpCodes.Ldc_R4 || o == OpCodes.Ldc_R8 || o == OpCodes.Ldc_I4 || o == OpCodes.Ldc_I4_S || o == OpCodes.Ldc_I8 || o.Name.StartsWith("ldc.i4"); }
        static CodeInstruction Before(CodeInstruction c, CodeInstruction first) { first.labels = c.labels; first.blocks = c.blocks.Where(b => b.blockType != ExceptionBlockType.EndExceptionBlock).ToList(); c.labels = new List<Label>(); c.blocks = c.blocks.Where(b => b.blockType == ExceptionBlockType.EndExceptionBlock).ToList(); return first; }
        static readonly MethodInfo hit = AccessTools.Method(typeof(RootCount), nameof(Hit));
        static IEnumerable<CodeInstruction> Put(IEnumerable<CodeInstruction> code)
        {
            CodeInstruction last = null, pre = null; string where = $"{now.DeclaringType?.FullName}.{now.Name}"; foreach (var c in code)
            {
                int kind = -1; string what = ""; MethodInfo swap = null; if (pre != null && (pre.opcode == OpCodes.Constrained || pre.opcode == OpCodes.Tailcall)) { pre = c; last = c; yield return c; continue; }
                if ((c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt) && c.operand is MethodInfo r) { kind = Kind(r); if (kind >= 0) { what = $"{Named(r.DeclaringType)}.{r.Name}"; if (kind >= 7 && kind <= 8 && r.DeclaringType.IsGenericType && r.GetParameters().Length <= 2) { string w = r.Name == "Contains" ? nameof(ContainsN) : r.Name == "IndexOf" && r.GetParameters().Length == 1 ? nameof(IndexOfN) : r.Name == "Remove" ? nameof(RemoveN) : r.Name == "RemoveAt" ? nameof(RemoveAtN) : r.Name == "Insert" ? nameof(InsertN) : null; if (w != null) try { swap = typeof(RootCount).GetMethod(w).MakeGenericMethod(r.DeclaringType.GetGenericArguments()[0]); } catch { } } } }
                else if (every && (c.opcode == OpCodes.Div || c.opcode == OpCodes.Div_Un) && last != null && !Constant(last)) { kind = 5; what = "a / b"; } else if (every && (c.opcode == OpCodes.Rem || c.opcode == OpCodes.Rem_Un) && last != null && !Constant(last)) { kind = 6; what = "a % b"; }
                pre = last = c; if (kind < 0 || place.Count >= Most) { yield return c; continue; } int k = place.Count; place.Add((where, what, kind));
                if (swap != null) { yield return Before(c, new CodeInstruction(OpCodes.Ldc_I4, k)); c.opcode = OpCodes.Call; c.operand = swap; yield return c; continue; }
                yield return Before(c, new CodeInstruction(OpCodes.Ldc_I4, k)); yield return new CodeInstruction(OpCodes.Call, hit); yield return c;
            }
        }
        static string Named(Type t) => t == null ? "?" : t.IsGenericType ? t.Name.Split('`')[0] + "<" + string.Join(",", t.GetGenericArguments().Select(x => x.Name)) + ">" : t.Name;
        static (long[] n, long[] len) Sum() { var n = new long[place.Count]; var len = new long[place.Count]; lock (all) foreach (var o in all) for (int i = 0; i < n.Length; i++) { n[i] += o.n[i]; len[i] += o.len[i]; } return (n, len); }
        public static void Mark() { var (n, len) = Sum(); before = n; beforeLen = len; }
        // what was counted since the last mark: first the sums, then the places, the costly ones first
        public static string Table(string what, int ticks)
        {
            var (n, len) = Sum(); double T(double x) => ticks > 0 ? x / ticks : x; string per = ticks > 0 ? " a tick" : ""; string F(double x) => x.ToString(x < 100 ? "0.##" : "0", CultureInfo.InvariantCulture); long N(int i) => n[i] - (i < before.Length ? before[i] : 0); long L(int i) => len[i] - (i < beforeLen.Length ? beforeLen[i] : 0);
            double Cost(int i) { int k = place[i].kind; return k == 7 || k == 8 ? N(i) * 5 + L(i) * ns[k] : N(i) * ns[k]; } var used = Enumerable.Range(0, n.Length).Where(i => N(i) > 0).ToList(); var sb = new StringBuilder($"# {what}{(ticks > 0 ? $", {ticks:N0} ticks" : "")}: {used.Count:N0} of {place.Count:N0} places were reached\nkind\ttimes{per}\tentries passed over{per}\troughly ms{per}\tplaces\n");
            foreach (var g in used.GroupBy(i => place[i].kind).OrderByDescending(g => g.Sum(Cost))) sb.AppendLine($"{kinds[g.Key]}\t{F(T(g.Sum(i => (double)N(i))))}\t{F(T(g.Sum(i => (double)L(i))))}\t{F(T(g.Sum(Cost)) / 1e6)}\t{g.Count()}");
            sb.AppendLine("\nkind\ttimes" + per + "\tentries passed over" + per + "\troughly ms" + per + "\tfunction\tthrough"); foreach (var i in used.OrderByDescending(Cost).Take(1500)) sb.AppendLine($"{kinds[place[i].kind]}\t{F(T(N(i)))}\t{F(T(L(i)))}\t{(T(Cost(i)) / 1e6).ToString("0.####", CultureInfo.InvariantCulture)}\t{place[i].where}\t{place[i].what}"); Mark(); return sb.ToString();
        }
        public static void Stop() { if (h == null) return; h.UnpatchAll("wevegone.toplaid.roots"); h = null; place.Clear(); lock (all) all.Clear(); own = null; before = beforeLen = Array.Empty<long>(); known.Clear(); }
    }
}
