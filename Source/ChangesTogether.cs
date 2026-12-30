using System; using System.Collections; using System.Collections.Concurrent; using System.Collections.Generic; using System.Diagnostics; using System.Linq; using System.Reflection; using System.Runtime.CompilerServices; using System.Threading; using System.Threading.Tasks; using HarmonyLib;

namespace GoneToPlaid
{
    // Every mod changes functions of the game at the start: about 7,500 changes with 330 mods. Harmony writes the new code of a function, hands it to .NET, waits until all threads stand still, swaps it and compiles it,
    // one function after the other. Here Harmony still writes the new code at once and in the same order (so each mod's own code runs exactly when it did), but handing over, swapping and compiling waits
    // until the end of the group: one swap for all, compiled on several cores. A function changed several times in one group is swapped and compiled once, with all changes.
    // A group is one PatchAll of a mod, or this mod's own changes. If a function can't be compiled, it goes back to what it was and the mod gets the same error, only at the end of its group.
    public static class ChangesTogether
    {
        delegate Array Many(ReadOnlySpan<RuntimeMethodHandle> methods);
        sealed class Waiting { public MethodBase of; public object target; public RuntimeMethodHandle handle; public readonly List<(object code, byte[] known, bool had)> before = new List<(object, byte[], bool)>(); public Exception error; }

        const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        static object[] parts; static object door; static Action<MethodBase, MethodInfo, Func<Func<object, int>, byte[]>> real, mine; static IDictionary known;
        static MethodInfo getTarget, single, numbers; static Type closure; static FieldInfo closureOf, input, prepared, active, offered, fault, applied, detached, changed, broken, rebasing; static ConstructorInfo code;
        static Many many; static Action<RuntimeMethodHandle> compile; static Func<MethodBase, RuntimeMethodHandle> handleOf; static MethodInfo definition;
        static readonly Dictionary<object, Waiting> waiting = new Dictionary<object, Waiting>(ReferenceEqualityComparer.Instance); static readonly List<Waiting> order = new List<Waiting>(); static int depth; static Thread owner;
        public static int groups, swapped, spared, alone, failed; public static double ms, swapMs, compileMs; public static string off = "not started", firstError = ""; public static int Threads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
        public static bool On => mine != null && off == "";

        // the pieces of Harmony it works with; one that isn't there or looks different, and everything stays as it was
        public static bool Put()
        {
            try
            {
                var asm = AppDomain.CurrentDomain.GetAssemblies(); var t = asm.Where(a => a.GetName().Name == "HarmonyMod.RuntimeIL").Select(a => a.GetType("HarmonyMod.RuntimeILPatching", false)).FirstOrDefault(x => x != null); if (t == null) { off = "Harmony works in another way here"; return false; }
                var target = Need(t.GetNestedType("Target", All), "Target"); var gen = Need(t.GetNestedType("Generation", All), "Generation"); getTarget = Need(t.GetMethod("GetTarget", All, null, new[] { typeof(MethodBase) }, null), "GetTarget"); single = Need(t.GetMethod("Rebuild", All, null, new[] { target, gen }, null), "Rebuild");
                FieldInfo F(string n, Type want = null) { var f = Need(target.GetField(n, All), n); if (want != null && f.FieldType != want) throw new Exception(n + " is a " + f.FieldType.Name); return f; }
                input = F("Input"); prepared = F("PreparedInput", input.FieldType); active = F("Active", gen); offered = F("Offered", gen); fault = F("Fault", typeof(Exception)); applied = F("Applied", typeof(bool)); detached = F("Detached", typeof(bool)); changed = F("InputChanged", typeof(bool)); broken = F("Broken", typeof(bool)); rebasing = F("Rebasing", typeof(bool));
                code = Need(gen.GetConstructor(All, null, new[] { input.FieldType, typeof(byte[]) }, null), "Generation()");
                foreach (var n in t.GetNestedTypes(All)) foreach (var m in n.GetMethods(All)) if (m.ReturnType == typeof(int) && m.Name.Contains("<Install>") && m.GetParameters() is { Length: 1 } p && p[0].ParameterType == typeof(object)) { numbers = m; closure = n; closureOf = Need(n.GetFields(All).SingleOrDefault(f => f.FieldType == typeof(MethodBase)), "original"); }
                Need(numbers, "numbers"); var transformer = Need(t.GetField("transformer", All)?.GetValue(null), "transformer"); var tr = Need(typeof(object).Assembly.GetType("WaylithClr.MethodBodyTransformer"), "MethodBodyTransformer"); var up = Need(typeof(object).Assembly.GetType("WaylithClr.MethodBodyUpdater"), "MethodBodyUpdater");
                many = (Many)Delegate.CreateDelegate(typeof(Many), transformer, Need(tr.GetMethod("Rebuild", new[] { typeof(ReadOnlySpan<RuntimeMethodHandle>) }), "Rebuild of many")); compile = (Action<RuntimeMethodHandle>)Delegate.CreateDelegate(typeof(Action<RuntimeMethodHandle>), Need(up.GetMethod("PrepareMethodBody", new[] { typeof(RuntimeMethodHandle) }), "PrepareMethodBody"));
                handleOf = (Func<MethodBase, RuntimeMethodHandle>)Delegate.CreateDelegate(typeof(Func<MethodBase, RuntimeMethodHandle>), Need(up.GetMethod("GetDefinitionHandle", All, null, new[] { typeof(MethodBase) }, null), "GetDefinitionHandle"));
                var mbp = Need(typeof(Harmony).Assembly.GetType("HarmonyLib.MethodBodyPatching"), "MethodBodyPatching"); door = Need(mbp.GetField("shared", All)?.GetValue(null), "shared"); parts = Need((door as object[])?[0] as object[], "parts"); real = Need(parts.Length > 2 ? parts[2] as Action<MethodBase, MethodInfo, Func<Func<object, int>, byte[]>> : null, "installer");
                if (real.Method.DeclaringType != t || real.Method.Name != "Install") throw new Exception("the installer is " + real.Method.DeclaringType?.Name + "." + real.Method.Name); known = Need(typeof(Harmony).Assembly.GetType("HarmonyLib.HarmonySharedState")?.GetField("state", All)?.GetValue(null) as IDictionary, "state"); if (known is not Dictionary<MethodBase, byte[]>) throw new Exception("state is a " + known.GetType().Name);
                mine = Take; lock (door) parts[2] = mine; off = ""; return true;
            }
            catch (Exception e) { off = e.GetBaseException().Message; mine = null; return false; }
        }
        static T Need<T>(T x, string what) where T : class => x ?? throw new Exception(what + " isn't there");
        // after the start Harmony has its own way back
        public static void Out() { if (parts == null || mine == null) return; lock (door) { if (order.Count > 0) Swap(); if (ReferenceEquals(parts[2], mine)) parts[2] = real; mine = null; } }

        public static void Begin() { if (!On) return; lock (door) { if (depth > 0 && owner != Thread.CurrentThread) return; owner = Thread.CurrentThread; depth++; } }
        // the first error of the group, for the one who asked for the changes; none: null
        public static Exception End()
        {
            if (mine == null || depth == 0 || owner != Thread.CurrentThread) return null; lock (door) { if (--depth > 0) return null; owner = null; return order.Count == 0 ? null : Swap(); }
        }

        // in the place of Harmony's own installer; Harmony holds its lock here
        static void Take(MethodBase original, MethodInfo replacement, Func<Func<object, int>, byte[]> write)
        {
            if (depth == 0 || owner != Thread.CurrentThread || original.IsGenericMethod || original.DeclaringType == null || original.DeclaringType.IsGenericType) { real(original, replacement, write); return; }
            var t = getTarget.Invoke(null, new object[] { original }); if ((bool)broken.GetValue(t) || (bool)detached.GetValue(t) || (bool)rebasing.GetValue(t) || (bool)changed.GetValue(t) || input.GetValue(t) == null) { alone++; if (waiting.ContainsKey(t)) Swap(); real(original, replacement, write); return; }
            var c = Activator.CreateInstance(closure, true); closureOf.SetValue(c, original); var body = write((Func<object, int>)Delegate.CreateDelegate(typeof(Func<object, int>), c, numbers));
            var next = code.Invoke(new[] { prepared.GetValue(t) ?? input.GetValue(t), body }); if (!waiting.TryGetValue(t, out var w)) { w = new Waiting { of = original, target = t, handle = handleOf(original) }; waiting.Add(t, w); order.Add(w); } else spared++;
            var k = (Dictionary<MethodBase, byte[]>)known; byte[] was; bool had; lock (k) had = k.TryGetValue(original, out was); w.before.Add((active.GetValue(t), was, had)); active.SetValue(t, next); Thread.MemoryBarrier();
        }

        static Exception Swap()
        {
            var l = order.ToArray(); order.Clear(); waiting.Clear(); groups++; long t0 = Stopwatch.GetTimestamp(); var hs = new RuntimeMethodHandle[l.Length]; for (int i = 0; i < l.Length; i++) { hs[i] = l[i].handle; offered.SetValue(l[i].target, null); } Thread.MemoryBarrier();
            Exception all = null; Array bad = null; try { bad = many(hs); } catch (Exception e) { all = e; }
            if (bad != null && bad.Length > 0) { PropertyInfo m = null, x = null; foreach (var b in bad) { m ??= b.GetType().GetProperty("Method"); x ??= b.GetType().GetProperty("Exception"); var h = (RuntimeMethodHandle)m.GetValue(b); foreach (var w in l) if (w.handle == h) w.error = x.GetValue(b) as Exception ?? new Exception("unknown"); } }
            foreach (var w in l) if (w.error == null && (all != null || !ReferenceEquals(offered.GetValue(w.target), active.GetValue(w.target)) && !(bool)applied.GetValue(w.target))) w.error = all ?? new InvalidOperationException("Harmony's runtime stage did not accept this generation: " + w.of);
            long t1 = Stopwatch.GetTimestamp(); void One(Waiting w) { if (w.error != null) return; try { compile(w.handle); } catch (Exception e) { w.error = e; } }
            if (l.Length < 6 || Threads < 2) foreach (var w in l) One(w); else Parallel.ForEach(Partitioner.Create(l, true), new ParallelOptions { MaxDegreeOfParallelism = Threads }, One);
            long t2 = Stopwatch.GetTimestamp(); swapped += l.Length; swapMs += Ms(t1 - t0); compileMs += Ms(t2 - t1); Exception first = null; foreach (var w in l) if (w.error != null) { if (Alone(w)) continue; failed++; first ??= w.error; if (firstError == "") firstError = $"{w.of.DeclaringType?.Name}.{w.of.Name}: {w.error.GetBaseException().Message.Split('\n')[0]}"; }
            ms += Ms(Stopwatch.GetTimestamp() - t0); return first;
        }
        static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        // one that failed in the group: once more by itself in Harmony's way, then the state before its last change, and before that one, until one works. What Harmony knows of the function goes back with it
        static bool Alone(Waiting w)
        {
            if (Try(w, active.GetValue(w.target), out var e)) { alone++; w.error = null; return true; }
            w.error = e ?? w.error; for (int i = w.before.Count - 1; i >= 0; i--) { var b = w.before[i]; if (!Try(w, b.code, out _)) continue; var k = (Dictionary<MethodBase, byte[]>)known; lock (k) { if (b.had) k[w.of] = b.known; else k.Remove(w.of); } return false; }
            broken.SetValue(w.target, true); fault.SetValue(w.target, w.error); return false;
        }
        static bool Try(Waiting w, object c, out Exception e)
        {
            e = null; try { active.SetValue(w.target, c); detached.SetValue(w.target, false); fault.SetValue(w.target, null); Thread.MemoryBarrier(); single.Invoke(null, new[] { w.target, c }); compile(w.handle); return true; }
            catch (TargetInvocationException x) { e = x.InnerException; return false; } catch (Exception x) { e = x; return false; }
        }
        public static string Report() => off != "" ? "code changes in groups: off: " + off : groups == 0 ? "" : $"code changes in {groups:N0} groups: {swapped:N0} functions swapped, {spared:N0} further changes of the same functions went along, {ms / 1000:0.0} s (swapping {swapMs / 1000:0.0}, compiling {compileMs / 1000:0.0} on {Threads} cores)" + (alone > 0 ? $", {alone} by themselves" : "") + (failed > 0 ? $", {failed} failed, first {firstError}" : "");
    }

    // where the groups begin and end: every PatchAll, and the loops of the mods with the most changes. Those were read one by one: after the loop they only write to the log or note work for later,
    // so nothing in them needs a function that is still waiting (list of 28 December 2026, with the time their swapping took: As above, So below II 0.8 s, Vehicle Map Framework 1.5, Mechanoid Mechanitor 0.9, Mechanoid Repurposing 0.4)
    static class ChangeGroups
    {
        static readonly (string type, string method)[] loops = { ("VehicleMapFramework.VMF_HarmonyPatches.VMF_Harmony", "PatchAllUncategorized"), ("VehicleMapFramework.VMF_HarmonyPatches.VMF_Harmony", "PatchCategory"), ("MAP_MechanoidMechanitor.ModInit", "ApplyAssemblyPatchesIsolated"), ("AsAboveSoBelow.HarmonyBoot", null), ("MechanoidRepurposing.MechanoidRepurposingStartup", null) };
        static readonly HashSet<string> not = new HashSet<string>(); static string path; public static int found; static bool loopsIn;
        public static bool Put(Harmony h, string folder)
        {
            // a mod whose change failed in a group goes the old way from the next start on
            try { path = System.IO.Path.Combine(folder, "NotInGroups.txt"); if (System.IO.File.Exists(path)) foreach (var l in System.IO.File.ReadAllLines(path)) if (l.Trim() != "") not.Add(l.Split('\t')[0].Trim()); } catch { }
            if (!ChangesTogether.Put()) throw new Exception(ChangesTogether.off); var pre = new HarmonyMethod(typeof(ChangeGroups), nameof(In)); var fin = new HarmonyMethod(typeof(ChangeGroups), nameof(Out));
            foreach (var m in typeof(Harmony).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)) if (m.Name is "PatchAll" or "PatchAllUncategorized" or "PatchCategory" && m.GetParameters() is { Length: > 0 } p && p[0].ParameterType == typeof(Assembly)) { h.Patch(m, prefix: pre, finalizer: fin); found++; }
            if (found == 0) throw new Exception("Harmony's PatchAll wasn't found"); return true;
        }
        // the mods' own loops: once all mods' code is loaded
        public static void Loops(Harmony h, Func<string, Type> named)
        {
            if (loopsIn || !ChangesTogether.On) return; loopsIn = true; foreach (var (t, n) in loops) try
            {
                var type = named(t); if (type == null || not.Contains(type.Assembly.GetName().Name)) continue; var m = n == null ? (MethodBase)type.TypeInitializer : type.GetMethod(n, BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (m == null) continue; h.Patch(m, prefix: new HarmonyMethod(typeof(ChangeGroups), nameof(InLoop)), finalizer: new HarmonyMethod(typeof(ChangeGroups), nameof(OutLoop))); found++;
            }
            catch (Exception e) { ChangesTogether.firstError = ChangesTogether.firstError == "" ? t + ": " + (e.InnerException ?? e).Message : ChangesTogether.firstError; }
        }
        static void In(Assembly __0, out bool __state) { __state = __0 != null && ChangesTogether.On && !not.Contains(__0.GetName().Name); if (__state) ChangesTogether.Begin(); }
        static Exception Out(Exception __exception, Assembly __0, bool __state) { if (!__state) return __exception; var e = ChangesTogether.End(); if (e != null) Remember(__0, e); return __exception ?? e; }
        static void InLoop(out bool __state) { __state = ChangesTogether.On; if (__state) ChangesTogether.Begin(); }
        // these loops go on after an error and write it to the log: the same here
        static Exception OutLoop(Exception __exception, MethodBase __originalMethod, bool __state) { if (__state) { var e = ChangesTogether.End(); if (e != null) { Remember(__originalMethod.DeclaringType.Assembly, e); Error?.Invoke(__originalMethod.DeclaringType.Assembly.GetName().Name + ": " + e.GetBaseException().Message + "\n" + ChangesTogether.firstError); } } return __exception; }
        public static Action<string> Error;
        static void Remember(Assembly a, Exception e) { try { var n = a.GetName().Name; if (not.Add(n) && path != null) System.IO.File.AppendAllText(path, n + "\t" + e.GetBaseException().Message.Split('\n')[0] + "\n"); } catch { } }
    }
}
