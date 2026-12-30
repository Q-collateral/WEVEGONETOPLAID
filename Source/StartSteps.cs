// The third part of ModStarts.cs: steps of the start that are slow with many mods, whichever they are. Found in the recording of a start with 342 mods on 27 December 2026.
// 12. Every step of a think tree that is copied gets a number of its own. The game tries one number after the other, from the beginning each time, until one is free. All steps of one kind try the
//     same row of numbers, so the thousandth tries a thousand. Here it goes on where the last one of its kind stopped. The same numbers come out. (8.3 s of that start)
// 13. A type looked up by its name that isn't there: Harmony goes through all types of all mods, twice, for each question. Here they are put in a table once. (7.3 s)
// 14. Harmony writes the changed functions again, with a number for each function they call. .NET remembers these numbers, except for functions with type parameters: those it looks for in a long
//     list each time. Here they are remembered too. (13.8 s)
// 15. The data files of the mods are opened one after the other by three threads, and the first time after the computer was started each takes milliseconds (the virus scanner looks at it).
//     Here other threads open them first, many at once. (18 s of a first start, nothing of a later one)
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // ---- 12
    public static class ThinkNumbers
    {
        struct At { public int key; public ulong dice; }
        static readonly Dictionary<(int start, int seed), At> at = new Dictionary<(int, int), At>(); static readonly Dictionary<Type, int> names = new Dictionary<Type, int>(); static readonly object L = new object(); public static int given;
        static readonly AccessTools.FieldRef<HashSet<int>> used = AccessTools.StaticFieldRefAccess<HashSet<int>>(AccessTools.Field(typeof(ThinkTreeKeyAssigner), "assignedKeys"));
        static readonly Action<ThinkNode, int> give = (Action<ThinkNode, int>)Delegate.CreateDelegate(typeof(Action<ThinkNode, int>), AccessTools.DeclaredMethod(typeof(ThinkNode), "SetUniqueSaveKey", new[] { typeof(int) }));
        internal static bool Put(Harmony h)
        {
            var one = AccessTools.DeclaredMethod(typeof(ThinkTreeKeyAssigner), "AssignSingleKey", new[] { typeof(ThinkNode), typeof(int) }); var next = AccessTools.DeclaredMethod(typeof(ThinkTreeKeyAssigner), "NextUnusedKeyFor", new[] { typeof(ThinkNode) }); var reset = AccessTools.DeclaredMethod(typeof(ThinkTreeKeyAssigner), "Reset");
            if (one == null || next == null || reset == null) throw new Exception("not found"); foreach (var m in new[] { one, next }) { var i = Harmony.GetPatchInfo(m); if (i != null && i.Owners.Count > 0) throw new Exception("another mod changes it"); }
            Same(one, "PushState", "NextUnusedKeyFor", "SetUniqueSaveKey", "PopState"); Same(next, "GetType", "get_Name", "StableStringHash", "HashCombineInt", "get_Int", "Contains", "Add");
            h.Patch(reset, postfix: new HarmonyMethod(typeof(ThinkNumbers), nameof(Forget))); h.Patch(one, prefix: new HarmonyMethod(typeof(ThinkNumbers), nameof(One))); return true;
        }
        internal static void Same(MethodInfo m, params string[] calls)
        {
            var l = PatchProcessor.GetOriginalInstructions(m).Select(c => (c.operand as MethodBase)?.Name).Where(n => n != null).ToList(); if (l.Count != calls.Length || l.Zip(calls, (a, b) => a == b).Any(x => !x)) throw new Exception(m.Name + " works in another way than expected");
        }
        public static void Forget() { lock (L) at.Clear(); }
        public static bool One(ThinkNode __0, int __1)
        {
            if (__0 == null) return true;
            lock (L)
            {
                int start = 0; for (var n = __0; n != null; n = n.parent) { var t = n.GetType(); if (!names.TryGetValue(t, out int s)) names[t] = s = GenText.StableStringHash(t.Name); start = Gen.HashCombineInt(start, s); }
                var u = used(); Rand.PushState(__1);
                try
                {
                    int key = start; if (at.TryGetValue((start, __1), out var a)) { key = a.key; Rand.StateCompressed = a.dice; }      // everything before it is taken, and nothing is ever given back (but by Reset, see above)
                    while (u.Contains(key)) key ^= Rand.Int; u.Add(key); at[(start, __1)] = new At { key = key, dice = Rand.StateCompressed }; given++; give(__0, key);
                }
                finally { Rand.PopState(); }
            }
            return false;
        }
    }

    // ---- 13
    public static class TypeTable
    {
        static readonly object L = new object(); static Dictionary<string, Type> byFull = new Dictionary<string, Type>(), byName = new Dictionary<string, Type>(); static readonly HashSet<Assembly> seen = new HashSet<Assembly>(); static readonly Assembly harmony = typeof(Harmony).Assembly, core = typeof(object).Assembly; public static int asked, missed, types;
        internal static bool Put(Harmony h)
        {
            var m = AccessTools.DeclaredMethod(typeof(AccessTools), nameof(AccessTools.TypeByName), new[] { typeof(string) }); if (m == null) throw new Exception("not found"); var l = PatchProcessor.GetOriginalInstructions(m).Select(c => (c.operand as MethodBase)?.Name).Where(n => n != null).ToList();
            if (l.Count(n => n == "GetType") != 2 || l.Count(n => n == "AllAssemblies") != 1 || l.Count(n => n == "AllTypes") != 1 || l.Count(n => n == "FirstOrDefault") != 2) throw new Exception("works in another way than expected"); h.Patch(m, prefix: new HarmonyMethod(typeof(TypeTable), nameof(Pre))); return true;
        }
        internal static void Forget() { lock (L) Clear(); }
        static void Clear() { byFull = new Dictionary<string, Type>(); byName = new Dictionary<string, Type>(); seen.Clear(); types = 0; }
        public static bool Pre(string __0, ref Type __result)
        {
            if (string.IsNullOrEmpty(__0) || __0.IndexOfAny(odd) >= 0) return true; if (!Monitor.TryEnter(L)) return true;      // (a search that starts another one while the table is made: the old way)
            try { asked++; return !Find(__0, out __result); } catch { return true; } finally { Monitor.Exit(L); }
        }
        static readonly char[] odd = { ',', '[', '\\', '*', '&' };
        // the same places in the same order as Harmony: its own assembly and .NET's, each assembly by the full name, all types by the full name, all types by the short name
        static bool Find(string name, out Type found)
        {
            found = harmony.GetType(name, false) ?? core.GetType(name, false); if (found != null) return true;
            var all = AccessTools.AllAssemblies().ToList(); foreach (var a in all) { found = a.GetType(name, false); if (found != null) return true; }
            missed++; Extend(all); if (!First(all, byFull, name, true, out found)) return false; if (found != null) return true; return First(all, byName, name, false, out found);
        }
        // assemblies made while the game runs can get more types at any time, so they are asked each time, in their place in the row
        static bool First(List<Assembly> all, Dictionary<string, Type> table, string name, bool full, out Type found)
        {
            table.TryGetValue(name, out found); int place = found == null ? all.Count : all.IndexOf(found.Assembly); if (place < 0) return false;
            for (int i = 0; i < place; i++) if (all[i].IsDynamic) foreach (var t in AccessTools.GetTypesFromAssembly(all[i])) if ((full ? t.FullName : t.Name) == name) { found = t; return true; }
            return true;
        }
        static void Extend(List<Assembly> all)
        {
            int last = -1, first = -1; for (int i = 0; i < all.Count; i++) if (!all[i].IsDynamic) { if (seen.Contains(all[i])) last = i; else if (first < 0) first = i; } if (first < 0) return; if (first < last) Clear();      // a new one in front of known ones: from the beginning
            var l = all.Where(a => !a.IsDynamic && !seen.Contains(a)).ToList(); var rows = new (Type[] t, string[] full, string[] name)[l.Count];
            void Read(int i) { var t = AccessTools.GetTypesFromAssembly(l[i]); var f = new string[t.Length]; var n = new string[t.Length]; for (int k = 0; k < t.Length; k++) { f[k] = t[k].FullName; n[k] = t[k].Name; } rows[i] = (t, f, n); }
            if (l.Count < 8) for (int i = 0; i < l.Count; i++) Read(i); else Parallel.ForEach(Partitioner.Create(Enumerable.Range(0, l.Count), EnumerablePartitionerOptions.NoBuffering), new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 16) }, Read);
            for (int i = 0; i < l.Count; i++) { var (t, f, n) = rows[i]; for (int k = 0; k < t.Length; k++) { if (f[k] != null) byFull.TryAdd(f[k], t[k]); byName.TryAdd(n[k], t[k]); } types += t.Length; seen.Add(l[i]); }
        }
    }

    // ---- 14
    public static class CallNumbers
    {
        // By the runtime's own numbers of the function and its type, not by the object that stands for it: .NET holds those objects only weakly and makes new ones after each memory clean-up,
        // and there are about 1,100 clean-ups in a start. Its own memory of these answers goes by object, so nearly each call in each changed function was looked up anew among all references of the game's code.
        // (In earlier builds this stood in place of GetTokenForDefinition only, which Harmony hardly ever asks: it asks GetTokenFor. Found on 28 December with the game's own runtime outside the game.)
        // Code that can be unloaded is asked each time.
        sealed class Table { public readonly ConcurrentDictionary<(nint, nint), int> of = new ConcurrentDictionary<(nint, nint), int>(), open = new ConcurrentDictionary<(nint, nint), int>(); }
        static readonly ConditionalWeakTable<Module, Table> tables = new ConditionalWeakTable<Module, Table>(); static bool Key(MethodBase f, out (nint, nint) k) { k = default; if (f is System.Reflection.Emit.DynamicMethod || f.Module.Assembly.IsCollectible) return false; k = (f.MethodHandle.Value, f.DeclaringType?.TypeHandle.Value ?? 0); return k.Item1 != 0; }
        static Func<Module, MethodBase, int> real, realOpen; static bool off; public static int kept, made; public static string wrong = ""; public static int Checked = 500;
        internal static bool Put(Harmony h)
        {
            var t = AccessTools.AllAssemblies().Where(a => a.GetName().Name == "HarmonyMod.RuntimeIL").Select(a => a.GetType("HarmonyMod.RuntimeILPatching", false)).FirstOrDefault(x => x != null); if (t == null) return false; return Put(h, t);
        }
        public static bool Put(Harmony h, Type t)
        {
            foreach (var n in t.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)) foreach (var m in n.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                var p = m.GetParameters(); if (m.ReturnType != typeof(int) || p.Length != 1 || p[0].ParameterType != typeof(object)) continue; var all = PatchProcessor.GetOriginalInstructions(m).Select(i => i.operand as MethodInfo).ToList(); var c = all.FirstOrDefault(x => Is(x, "GetTokenFor")); var d = all.FirstOrDefault(x => Is(x, "GetTokenForDefinition")); if (c == null && d == null) continue;
                if (c != null) real = (Func<Module, MethodBase, int>)Delegate.CreateDelegate(typeof(Func<Module, MethodBase, int>), c); if (d != null) realOpen = (Func<Module, MethodBase, int>)Delegate.CreateDelegate(typeof(Func<Module, MethodBase, int>), d); h.Patch(m, transpiler: new HarmonyMethod(typeof(CallNumbers), nameof(Swap))); return true;
            }
            throw new Exception("its lookup wasn't found");
        }
        static bool Is(MethodInfo m, string name) { if (m == null || m.Name != name || !m.IsStatic || m.ReturnType != typeof(int)) return false; var p = m.GetParameters(); return p.Length == 2 && p[0].ParameterType == typeof(Module) && p[1].ParameterType == typeof(MethodBase); }
        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code) { foreach (var c in code) { if (c.operand is MethodInfo m) { string to = Is(m, "GetTokenFor") ? nameof(Number) : Is(m, "GetTokenForDefinition") ? nameof(OpenNumber) : null; if (to != null) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(CallNumbers), to); } } yield return c; } }
        public static int Number(Module m, MethodBase f) => Of(m, f, real, false);
        public static int OpenNumber(Module m, MethodBase f) => Of(m, f, realOpen, true);
        // .NET keeps the numbers in the same way: by the module, then by the function. The first answers are compared with a new search; one that differs, and it is asked each time again
        static int Of(Module m, MethodBase f, Func<Module, MethodBase, int> real, bool open)
        {
            if (off || m == null || f == null || !Key(f, out var k)) return real(m, f); var t = tables.GetOrCreateValue(m); var of = open ? t.open : t.of;
            if (of.TryGetValue(k, out int b))
            {
                int n = Interlocked.Increment(ref kept); if (n > Checked) return b; int again = real(m, f); if (again == b) return again;
                off = true; wrong = $"different numbers for {f.DeclaringType?.Name}.{f.Name} ({b:X8}, {again:X8})"; return again;
            }
            int v = real(m, f); Interlocked.Increment(ref made); of.TryAdd(k, v); AskedOnce.Hold(f); return v;
        }
    }

    // ---- 15
    public static class DataFilesAhead
    {
        static int files, next, failed, running; static long bytes; static double ms; static Stopwatch clock; public static int Threads => Math.Clamp(Environment.ProcessorCount * 3 / 4, 2, 24);
        internal static bool Put() { var mods = LoadedModManager.RunningModsListForReading; if (mods == null || mods.Count < 12) return false; Start(mods.Select(m => m.foldersToLoadDescendingOrder?.ToList()).Where(l => l != null).ToList(), Threads); return true; }
        // in the order in which the game will want them: all data folders, then the patches
        public static List<Thread> Start(List<List<string>> mods, int threads)
        {
            clock = Stopwatch.StartNew(); files = next = failed = 0; bytes = 0; running = threads; var turn = new List<(string dir, int no)>(); foreach (var kind in new[] { "Defs", "Patches" }) foreach (var m in mods) foreach (var f in m) turn.Add((Path.Combine(f, kind), turn.Count));
            var lists = new ConcurrentQueue<string>[turn.Count]; int looked = 0; var l = new List<Thread>();
            void Work()
            {
                try
                {
                    // first the names, then the files. A thread that finds nothing more to look up starts to open files, from the front
                    for (int i; (i = Interlocked.Increment(ref looked) - 1) < turn.Count;) { var q = new ConcurrentQueue<string>(); try { var d = turn[i].dir; if (Directory.Exists(d)) foreach (var f in Directory.EnumerateFiles(d, "*.xml", SearchOption.AllDirectories)) q.Enqueue(f); } catch { } Volatile.Write(ref lists[i], q); }
                    for (int i = 0; i < turn.Count; i++) { ConcurrentQueue<string> q; while ((q = Volatile.Read(ref lists[i])) == null) Thread.Sleep(1); while (q.TryDequeue(out var f)) Open(f); }
                }
                catch { }
                finally { if (Interlocked.Decrement(ref running) == 0) ms = clock.Elapsed.TotalMilliseconds; }
            }
            for (int i = 0; i < threads; i++) { var t = new Thread(Work) { IsBackground = true, Name = "Plaid: data files ahead" }; l.Add(t); t.Start(); } return l;
        }
        // in the same way as the game (that's what the scanner looks at): mapped into memory, and touched once in every page
        static void Open(string path)
        {
            try { using var f = new MemoryMappedFileSpanWrapper(new FileInfo(path)); long n = f.FileSize; if (n > 0) { var s = f.GetReadOnlySpan(0, n); int x = 0; for (int i = 0; i < s.Length; i += 4096) x += s[i]; if (x == int.MinValue) failed++; } Interlocked.Increment(ref files); Interlocked.Add(ref bytes, n); }
            catch { Interlocked.Increment(ref failed); }
        }
        public static string Report() => files == 0 ? "" : $"{files:N0} data files ({bytes >> 20} MB) opened ahead by {Threads} threads" + (running == 0 ? $" in {ms / 1000:0.0} s" : ", not finished") + (failed > 0 ? $", {failed} not" : "");
    }

    // Not a step of the start: when a planet is made, the clothes that the roles of each belief may ask for are compared with one another, and for each comparison the game goes through all things
    // to find them. With 342 mods 5.9 of the 9.2 seconds that the factions took. While a planet is made each set is looked up once.
    public static class RoleClothes
    {
        static Dictionary<(ApparelRequirement, Gender), HashSet<ThingDef>> sets; static int owner; public static int looked, asked;
        static bool On => PlaidMod.Settings.speedWorldNoise;
        public static IEnumerable<ThingDef> All(ApparelRequirement r, Gender g)
        {
            var d = sets; if (d == null || r == null || Environment.CurrentManagedThreadId != owner) return r.AllRequiredApparel(g); asked++;
            if (d.TryGetValue((r, g), out var s)) return s; looked++; int n = 0; s = new HashSet<ThingDef>(); foreach (var t in r.AllRequiredApparel(g)) { s.Add(t); n++; } if (n != s.Count) return r.AllRequiredApparel(g); d[(r, g)] = s; return s;      // (in the order in which they were put in)
        }
        public static void Open() { sets = new Dictionary<(ApparelRequirement, Gender), HashSet<ThingDef>>(); owner = Environment.CurrentManagedThreadId; looked = asked = 0; }
        public static void Close() { sets = null; }
        static List<MethodBase> found;
        static List<MethodBase> Places() => found ??= new[] { typeof(Precept_Role) }.Concat(typeof(Precept_Role).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)).SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
            .Where(m => m.Name.Contains("<AllPossibleRequirements>") && !m.ContainsGenericParameters && PatchProcessor.GetOriginalInstructions(m).Any(c => c.operand is MethodInfo f && f.Name == nameof(ApparelRequirement.AllRequiredApparel) && f.DeclaringType == typeof(ApparelRequirement))).Cast<MethodBase>().ToList();
        [HarmonyPatch]
        static class Patch_Compare
        {
            static bool Prepare() => On && Places().Count == 2; static IEnumerable<MethodBase> TargetMethods() => Places();
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                foreach (var c in code) { if (c.operand is MethodInfo f && f.Name == nameof(ApparelRequirement.AllRequiredApparel) && f.DeclaringType == typeof(ApparelRequirement)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(RoleClothes), nameof(All)); } yield return c; }
            }
        }
        [HarmonyPatch(typeof(RimWorld.Planet.WorldGenerator), nameof(RimWorld.Planet.WorldGenerator.GenerateWorld))]
        static class Patch_World { static bool Prepare() => On; static void Prefix() => Open(); static void Finalizer() => Close(); }
    }
}
