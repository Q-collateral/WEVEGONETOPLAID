using System; using System.Collections.Concurrent; using System.Collections.Generic; using System.Linq; using System.Reflection; using System.Runtime.CompilerServices; using System.Threading; using HarmonyLib;

namespace GoneToPlaid
{
    // Each time a function is changed, Harmony goes through all changes it already has and asks the same things about each one again. With 330 mods that is several seconds of a start, for every mod's changes.
    //  1. Which function is this (a module's number and a number in it)? It goes through all loaded files on several threads, each time. Here: a table of the modules.
    //  2. Does it rename its arguments? All its labels are made for that, with every type they name, only to look for one label nearly nobody uses. Here: looked up once without making them; only those who have one are asked in Harmony's way.
    //  3. .NET holds what it knows of a type only until the next memory clean-up (about 1,100 in a start), so Harmony's and .NET's own notes about functions are gone each time. Here the functions Harmony worked with are held until the main menu.
    //  4. The new code is written with Mono.Cecil: each function in it becomes a description, and is searched for by that description (as a text) a moment later. Here the function itself is kept beside its description.
    public static class AskedOnce
    {
        static readonly object L = new object(); static Dictionary<string, Module> modules = new Dictionary<string, Module>(); static readonly HashSet<string> twice = new HashSet<string>(); static readonly HashSet<Assembly> seen = new HashSet<Assembly>(); static int loads, known = -1; static bool on;
        static ConcurrentDictionary<nint, bool> plain = new ConcurrentDictionary<nint, bool>(); static ConcurrentDictionary<object, byte> held = new ConcurrentDictionary<object, byte>(ReferenceEqualityComparer.Instance);
        public static int byTable, searched, noNames, names, kept; static readonly HarmonyArgument[] none = Array.Empty<HarmonyArgument>();

        internal static bool Put(Harmony h)
        {
            var by = AccessTools.DeclaredMethod(typeof(AccessTools), "GetMethodByModuleAndToken", new[] { typeof(string), typeof(int) }); var ext = typeof(Harmony).Assembly.GetType("HarmonyLib.PatchArgumentExtensions", false); var a = ext == null ? null : AccessTools.DeclaredMethod(ext, "GetArgumentAttributes", new[] { typeof(MethodInfo) }); var t = ext == null ? null : AccessTools.DeclaredMethod(ext, "GetArgumentAttributes", new[] { typeof(Type) });
            if (by?.ReturnType != typeof(MethodInfo) || !by.IsStatic) throw new Exception("GetMethodByModuleAndToken has another shape"); if (a?.ReturnType != typeof(IEnumerable<HarmonyArgument>) || t?.ReturnType != a.ReturnType) throw new Exception("GetArgumentAttributes has another shape");
            // what it looks for is told by the label's name alone (labels of other copies of Harmony count too)
            var all = AccessTools.DeclaredMethod(ext, "AllHarmonyArguments"); var pick = all == null ? null : PatchProcessor.GetOriginalInstructions(all).Select(c => c.operand as MethodInfo).FirstOrDefault(m => m != null && m.DeclaringType?.DeclaringType == ext); if (pick == null || !PatchProcessor.GetOriginalInstructions(pick).Any(c => c.operand is string s && s == nameof(HarmonyArgument))) throw new Exception("the label is looked for in another way");
            if (!on) { on = true; AppDomain.CurrentDomain.AssemblyLoad += Loaded; } h.Patch(by, prefix: new HarmonyMethod(typeof(AskedOnce), nameof(Function))); h.Patch(a, prefix: new HarmonyMethod(typeof(AskedOnce), nameof(OfMethod))); h.Patch(t, prefix: new HarmonyMethod(typeof(AskedOnce), nameof(OfType)));
            var r = typeof(Harmony).Assembly.GetType("MonoMod.Utils.ReflectionHelper", false); var m2 = r == null ? null : AccessTools.GetDeclaredMethods(r).FirstOrDefault(m => m.Name == "_ResolveReflection" && m.ReturnType == typeof(MemberInfo)); if (m2 != null) h.Patch(m2, postfix: new HarmonyMethod(typeof(AskedOnce), nameof(Resolved))); try { Back(h); } catch (Exception e) { Problem = e.Message; } return true;
        }
        public static string Problem = ""; static ConditionalWeakTable<object, MemberInfo> from = new ConditionalWeakTable<object, MemberInfo>(); static bool backOff; public static int back, compared; public static int Compare = 300;
        static void Back(Harmony h)
        {
            var asm = typeof(Harmony).Assembly; var f = asm.GetType("HarmonyLib.FunctionPointerMetadata", false); var md = asm.GetType("Mono.Cecil.ModuleDefinition", false); if (f == null || md == null) throw new Exception("written in another way"); var rm = AccessTools.DeclaredMethod(f, "ResolveMethod"); var rf = AccessTools.DeclaredMethod(f, "ResolveField");
            foreach (var x in new[] { rm, rf }) { if (x == null || !x.IsStatic || x.GetParameters().Length != 1) throw new Exception("ResolveMethod or ResolveField has another shape"); var c = PatchProcessor.GetOriginalInstructions(x); if (!c.Any(i => i.operand is MethodInfo q && q.Name == "ResolveReflection")) throw new Exception(x.Name + " works in another way"); }
            var imports = AccessTools.GetDeclaredMethods(md).Where(m => m.Name == "ImportReference" && m.GetParameters() is { Length: 2 } p && (p[0].ParameterType == typeof(MethodBase) || p[0].ParameterType == typeof(FieldInfo))).ToList(); if (imports.Count != 2) throw new Exception("ImportReference has another shape");
            foreach (var m in imports) h.Patch(m, postfix: new HarmonyMethod(typeof(AskedOnce), nameof(Imported))); h.Patch(rm, prefix: new HarmonyMethod(typeof(AskedOnce), nameof(BackMethod))); h.Patch(rf, prefix: new HarmonyMethod(typeof(AskedOnce), nameof(BackField)));
        }
        static void Imported(MemberInfo __0, object __result) { if (__0 != null && __result != null && !(__0 is System.Reflection.Emit.DynamicMethod)) from.AddOrUpdate(__result, __0); }
        static bool BackMethod(object __0, ref MethodBase __result) { if (!Known(__0, out var m) || m is not MethodBase b) return true; if (Differs(__0, m)) return true; __result = b; back++; return false; }
        static bool BackField(object __0, ref FieldInfo __result) { if (!Known(__0, out var m) || m is not FieldInfo b) return true; if (Differs(__0, m)) return true; __result = b; back++; return false; }
        static bool Known(object r, out MemberInfo m) { m = null; return !backOff && r != null && from.TryGetValue(r, out m); }
        static Func<object, MemberInfo> search;
        // the first ones are searched for in Harmony's way as well
        static bool Differs(object r, MemberInfo m)
        {
            if (compared >= Compare) return false; compared++; search ??= Searching(); var x = search(r); bool same = x is MethodBase a && m is MethodBase b ? a.MethodHandle == b.MethodHandle && a.DeclaringType == b.DeclaringType : x is FieldInfo c && m is FieldInfo d && c.FieldHandle == d.FieldHandle && c.DeclaringType == d.DeclaringType; if (same) return false;
            backOff = true; Problem = $"another answer for {m.DeclaringType?.Name}.{m.Name} ({x?.DeclaringType?.Name}.{x?.Name})"; return true;
        }
        static Func<object, MemberInfo> Searching() { var m = AccessTools.GetDeclaredMethods(typeof(Harmony).Assembly.GetType("MonoMod.Utils.ReflectionHelper")).First(q => q.Name == "ResolveReflection" && q.GetParameters() is { Length: 1 } p && p[0].ParameterType.Name == "MemberReference"); return o => (MemberInfo)m.Invoke(null, new[] { o }); }
        static void Loaded(object s, AssemblyLoadEventArgs e) => Interlocked.Increment(ref loads);

        static bool Function(string __0, int __1, ref MethodInfo __result)
        {
            if (__0 == null) return true; Module m; lock (L) { if (known != Volatile.Read(ref loads)) Read(); if (!modules.TryGetValue(__0, out m)) { searched++; return true; } byTable++; }
            __result = (MethodInfo)m.ResolveMethod(__1); return false;
        }
        static void Read()
        {
            int now = Volatile.Read(ref loads); foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.IsDynamic || a.IsCollectible || !seen.Add(a)) continue; try { foreach (var m in a.GetModules()) { var id = m.ModuleVersionId.ToString(); if (twice.Contains(id)) continue; if (modules.TryGetValue(id, out var other) && other != m) { modules.Remove(id); twice.Add(id); } else modules[id] = m; } } catch { }
            }
            known = now;
        }

        static bool OfMethod(MethodInfo __0, ref IEnumerable<HarmonyArgument> __result)
        {
            if (__0 == null || __0 is System.Reflection.Emit.DynamicMethod || __0.IsVirtual) return true; try { nint k = __0.MethodHandle.Value; if (!plain.TryGetValue(k, out bool no)) { no = !Has(__0); plain[k] = no; } if (!no) { names++; return true; } } catch { return true; } noNames++; __result = none; return false;
        }
        static bool OfType(Type __0, ref IEnumerable<HarmonyArgument> __result)
        {
            if (__0 == null) return true; try { nint k = __0.TypeHandle.Value; if (!plain.TryGetValue(k, out bool no)) { no = true; for (var t = __0; t != null && no; t = t.BaseType) no = !Has(t); plain[k] = no; } if (!no) { names++; return true; } } catch { return true; } noNames++; __result = none; return false;
        }
        static bool Has(MemberInfo m) { foreach (var d in m.GetCustomAttributesData()) if (d.AttributeType.Name == nameof(HarmonyArgument)) return true; return false; }

        static void Resolved(MemberInfo __result) { if (__result != null && held.TryAdd(__result, 0)) kept++; }
        public static void Hold(MethodBase m) { if (on && m != null && held.TryAdd(m, 0)) kept++; }
        // at the main menu, together with the changes above
        public static void Forget() { if (!on) return; on = false; AppDomain.CurrentDomain.AssemblyLoad -= Loaded; lock (L) { modules = new Dictionary<string, Module>(); twice.Clear(); seen.Clear(); known = -1; } plain = new ConcurrentDictionary<nint, bool>(); held = new ConcurrentDictionary<object, byte>(ReferenceEqualityComparer.Instance); from = new ConditionalWeakTable<object, MemberInfo>(); }
        public static string Report() => byTable + noNames == 0 ? "" : (Problem != "" ? "a part left out: " + Problem + "; " : "") + $"{byTable:N0} functions by the table ({searched:N0} searched for), {noNames:N0} times no renamed arguments ({names:N0} with), {back:N0} functions and fields given back without a search ({compared} compared), {kept:N0} held until the menu";
    }
}
