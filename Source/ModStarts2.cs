// The second half of ModStarts.cs: slow steps of the start, 5 to 9. See the top of that file.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.XPath;
using System.Xml.Xsl;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using UnityEngine.Rendering;
using Verse;

namespace GoneToPlaid
{
    // ---- 5. /Defs/TraderKindDef[defName = /Defs/FactionDef[...]/defName]: the inner path doesn't depend on the trader that is looked at, yet XPath works it out again for each one
    // The game's own .NET keeps an index of the entries of a document by what is in them (System.Xml.XmlChildKeyIndex), so the thousands of searches of the patch files don't go through all of them.
    // Entries that were put in, taken out or moved since the last search are given their place in the order again one by one, and for each of them it looks through the entries around it: after a
    // few thousand new ones, or when all were put back (28 s with 40,000 entries), that takes far longer than numbering all of them anew once. So with more than a few it is told to do that.
    // Where .NET has no such index, or it looks different, nothing is done.
    public static class EntryIndex
    {
        const int Few = 8; const BindingFlags A = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static readonly FieldInfo index = typeof(XmlDocument).GetField("ChildKeyIndex", A); static readonly FieldInfo parents = index?.FieldType.GetField("_parents", A); static readonly Type place = index?.FieldType.GetNestedType("Parent", BindingFlags.Public | BindingFlags.NonPublic);
        static readonly FieldInfo moved = place?.GetField("_moved", A); static readonly Action<object> renumber = Renumber(); public static bool Known => moved != null && moved.FieldType == typeof(HashSet<XmlElement>) && parents != null && renumber != null;
        static Action<object> Renumber()
        {
            var m = place?.GetMethod("Renumber", A, null, Type.EmptyTypes, null); if (m == null || m.ReturnType != typeof(void)) return null;
            try { return (Action<object>)typeof(EntryIndex).GetMethod(nameof(Open), BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(place).Invoke(null, new object[] { m }); } catch { return null; }
        }
        static Action<object> Open<T>(MethodInfo m) where T : class { var d = (Action<T>)Delegate.CreateDelegate(typeof(Action<T>), m); return o => d((T)o); }
        static object of; static HashSet<XmlElement> waiting; static object at; public static int times; public static long entries;
        // before a search
        public static void Tidy(XmlDocument doc)
        {
            if (!Known || doc == null) return; var x = index.GetValue(doc); if (x == null) return;
            if (!ReferenceEquals(x, of) || at == null) { of = x; at = null; waiting = null; var root = doc.DocumentElement; if (root == null || !(parents.GetValue(x) is System.Collections.IDictionary d) || !(d[root] is object p)) return; at = p; waiting = (HashSet<XmlElement>)moved.GetValue(p); }
            if (waiting == null || waiting.Count <= Few) return; times++; entries += waiting.Count; lock (x) { renumber(at); waiting.Clear(); }
        }
        // the whole document was put together anew: the index is made again by the next search
        public static void Drop(XmlDocument doc) { if (!Known || doc == null) return; index.SetValue(doc, null); of = at = null; waiting = null; }
        public static void Forget() { of = at = null; waiting = null; }
        internal static bool Put(Harmony h) { if (!Known) return false; h.Patch(AccessTools.Method(typeof(PatchOperation), nameof(PatchOperation.Apply)), prefix: new HarmonyMethod(typeof(EntryIndex), nameof(Before)) { priority = Priority.First }); return true; }
        static void Before(XmlDocument __0) => Tidy(__0);
    }
    public static class Paths
    {
        public static long asked, taken; static int swapped;
        internal static bool Put(Harmony h)
        {
            int n = 0; foreach (var t in new[] { typeof(PatchOperationConditional), typeof(PatchOperationAdd), typeof(PatchOperationReplace), typeof(PatchOperationRemove), typeof(PatchOperationInsert), typeof(PatchOperationTest) })
            { var m = AccessTools.DeclaredMethod(t, "ApplyWorker"); if (m == null) continue; swapped = 0; h.Patch(m, transpiler: new HarmonyMethod(typeof(Paths), nameof(Swap))); if (swapped > 0) n++; }
            return n > 0;
        }
        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code, MethodBase __originalMethod)
        {
            var all = AccessTools.Method(typeof(XmlNode), nameof(XmlNode.SelectNodes), new[] { typeof(string) }); var one = AccessTools.Method(typeof(XmlNode), nameof(XmlNode.SelectSingleNode), new[] { typeof(string) });
            foreach (var c in code) { if (c.Calls(all)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(Paths), __originalMethod?.DeclaringType == typeof(PatchOperationInsert) || __originalMethod?.DeclaringType == typeof(PatchOperationReplace) ? nameof(NodesInside) : nameof(Nodes)); swapped++; } else if (c.Calls(one)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(Paths), nameof(Node)); swapped++; } yield return c; }
        }
        public static XmlNodeList Nodes(XmlNode n, string path) { EntryIndex.Tidy(n as XmlDocument); var e = Prepare(n, path); return e == null ? n.SelectNodes(path) : new Found(n.CreateNavigator().Select(e)); }
        // these two put whole new entries beside or in place of what was found. If that is an entry itself, the new one can be of any kind, so there the game does it
        public static XmlNodeList NodesInside(XmlNode n, string path) => Whole(path, n) ? n.SelectNodes(path) : Nodes(n, path);
        static bool Whole(string s, XmlNode n) { EntryIndex.Tidy(n as XmlDocument); if (s == null) return true; int deep = 0, steps = 0; for (int i = 0; i < s.Length; i++) { char c = s[i]; if (c == '\'' || c == '"') { int e = s.IndexOf(c, i + 1); if (e < 0) return true; i = e; } else if (c == '[') deep++; else if (c == ']') deep--; else if (c == '/' && deep == 0) steps++; } return steps < 3; }
        // the game's own way to get one node: the first of all
        public static XmlNode Node(XmlNode n, string path) { EntryIndex.Tidy(n as XmlDocument); var e = Prepare(n, path); if (e == null) return n.SelectSingleNode(path); var i = n.CreateNavigator().Select(e); return i.MoveNext() ? ((IHasXmlNode)i.Current).GetNode() : null; }

        // null: nothing to gain, or not sure that it is the same
        static XPathExpression Prepare(XmlNode n, string path)
        {
            asked++; if (path == null || !(n is XmlDocument)) return null; int first = path.IndexOf("/Defs/", StringComparison.Ordinal); if (first != 0 || path.IndexOf("/Defs/", 6, StringComparison.Ordinal) < 0) return null;
            try { var v = new Vars(n); string s = Lift(path, v, false); if (s == null || v.paths.Count == 0) return null; var e = XPathExpression.Compile(s); e.SetContext(v); taken++; return e; } catch (Exception) { return null; }
        }
        // takes every path that starts at the top out of the conditions and puts a name in its place; the ones inside it first
        internal static string Lift(string path, Vars v, bool inner)
        {
            var b = new StringBuilder(); int i = 0, deep = 0; string main = Kind(path, 0); if (main == null) return null; if (path.IndexOf('|') >= 0 || path.Contains("//") || path.Contains("..") || path.Contains("::") || path.Contains("id(")) return null;
            while (i < path.Length)
            {
                char c = path[i]; if (c == '\'' || c == '"') { int e = path.IndexOf(c, i + 1); if (e < 0) return null; b.Append(path, i, e + 1 - i); i = e + 1; continue; }
                if (c == '[') deep++; else if (c == ']') deep--;
                if (deep > 0 && c == '/' && string.CompareOrdinal(path, i, "/Defs/", 0, 6) == 0 && Starts(path, i))
                {
                    int e = End(path, i); if (e < 0) return null; string sub = path.Substring(i, e - i), kind = Kind(sub, 0); if (!inner && v.main == null) v.main = main; if (kind == null || kind == v.main) return null;       // entries of the kind that is looked for may change while the answer is being read
                    string lifted = Lift(sub, v, true); if (lifted == null) return null; b.Append('$').Append(v.Name(lifted)); i = e; continue;
                }
                b.Append(c); i++;
            }
            return deep == 0 ? b.ToString() : null;
        }
        // does a path begin here, or is this the middle of a relative one?
        static bool Starts(string s, int i) { int k = i - 1; while (k >= 0 && char.IsWhiteSpace(s[k])) k--; if (k < 0) return true; char c = s[k]; if (c == '[' || c == '(' || c == '=' || c == ',' || c == '<' || c == '>' || c == '|' || c == '+') return true; return k < i - 1 && (Word(s, k, "or") || Word(s, k, "and")); }
        static bool Word(string s, int end, string w) => end + 1 >= w.Length + 1 && string.CompareOrdinal(s, end + 1 - w.Length, w, 0, w.Length) == 0 && !Letter(s[end - w.Length]);
        static bool Letter(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' || c == ':';
        // the end of the path that begins here
        static int End(string s, int i)
        {
            int deep = 0; for (; i < s.Length; i++) { char c = s[i]; if (c == '\'' || c == '"') { int e = s.IndexOf(c, i + 1); if (e < 0) return -1; if (deep == 0) return -1; i = e; continue; } if (c == '[') { deep++; continue; } if (c == ']') { if (deep == 0) return i; deep--; continue; } if (deep > 0) continue; if (Letter(c) || c == '/' || c == '@' || c == '*') continue; return i; }
            return deep == 0 ? i : -1;
        }
        static string Kind(string s, int i) { if (string.CompareOrdinal(s, i, "/Defs/", 0, 6) != 0) return null; int e = i += 6; while (e < s.Length && Letter(s[e])) e++; return e > i ? s.Substring(i, e - i) : null; }

        internal sealed class Vars : XsltContext
        {
            public readonly List<string> paths = new List<string>(); public string main; readonly XmlNode root; readonly Dictionary<string, Var> made = new Dictionary<string, Var>();
            public Vars(XmlNode n) : base(new NameTable()) { root = n; }
            public string Name(string path) { int k = paths.IndexOf(path); if (k < 0) { k = paths.Count; paths.Add(path); } return "p" + k; }
            public override IXsltContextVariable ResolveVariable(string prefix, string name) { if (!made.TryGetValue(name, out var v)) made[name] = v = new Var(this, paths[int.Parse(name.Substring(1))]); return v; }
            public override IXsltContextFunction ResolveFunction(string prefix, string name, XPathResultType[] args) => throw new XPathException("no function " + name);
            public override bool Whitespace => true; public override bool PreserveWhitespace(XPathNavigator node) => true; public override int CompareDocument(string a, string b) => string.CompareOrdinal(a, b);
            internal sealed class Var : IXsltContextVariable
            {
                readonly Vars of; readonly string path; List<XPathNavigator> found; public Var(Vars v, string p) { of = v; path = p; }
                public object Evaluate(XsltContext c) { if (found == null) { var e = XPathExpression.Compile(path); e.SetContext(of); found = new List<XPathNavigator>(); var i = of.root.CreateNavigator().Select(e); while (i.MoveNext()) found.Add(i.Current.Clone()); } return new Row(found); }
                public bool IsLocal => false; public bool IsParam => false; public XPathResultType VariableType => XPathResultType.NodeSet;
            }
        }
        sealed class Row : XPathNodeIterator
        {
            readonly List<XPathNavigator> l; int at; public Row(List<XPathNavigator> x) { l = x; } Row(Row o) { l = o.l; at = o.at; }
            public override XPathNodeIterator Clone() => new Row(this); public override bool MoveNext() { if (at >= l.Count) return false; at++; return true; } public override XPathNavigator Current => at == 0 ? null : l[at - 1]; public override int CurrentPosition => at; public override int Count => l.Count;
        }
        // reads on only when it is asked for more, like the list that XmlNode.SelectNodes gives
        sealed class Found : XmlNodeList
        {
            readonly XPathNodeIterator i; readonly List<XmlNode> l = new List<XmlNode>(); bool done; public Found(XPathNodeIterator x) { i = x; }
            int To(int k) { while (!done && l.Count <= k) { if (!i.MoveNext()) { done = true; break; } var n = (i.Current as IHasXmlNode)?.GetNode(); if (n != null) l.Add(n); } return l.Count; }
            public override XmlNode Item(int k) => k >= 0 && To(k) > k ? l[k] : null; public override int Count => To(int.MaxValue - 1); public override IEnumerator GetEnumerator() { for (int k = 0; To(k) > k; k++) yield return l[k]; }
        }
    }

    // ---- 6. Combat Extended: outlines of animals and plants
    public static class Outlines
    {
        static MethodInfo collect; static Func<Texture2D, (int, int)> size; static Func<Texture2D, int, int, RenderTexture> blit; static Action<PawnKindDef> ofKind; static Action<ThingDef> ofPlant; static ConcurrentDictionary<Texture2D, ValueTuple<Color[], int, int>> cache;
        static List<PawnKindDef> kinds; static List<ThingDef> plants; static List<Texture2D> todo; static int at, open; static bool working; public static int steps, pictures; public static double ms, longest, atOnce; public static string Problem = "";
        // for the tests: what is done with one picture
        internal static Action<Texture2D> one;
        internal static bool Put(Harmony h)
        {
            var t = Named.Type("CombatExtended.BoundsInjector"); if (t == null) return false; var u = Named.Type("CombatExtended.CE_Utility"); var inject = AccessTools.DeclaredMethod(t, "Inject"); collect = AccessTools.DeclaredMethod(t, "CollectTextures", new[] { typeof(List<PawnKindDef>), typeof(List<ThingDef>) }); var map = AccessTools.DeclaredMethod(t, "BoundMap");
            var done = AccessTools.GetDeclaredMethods(t).Concat(t.GetNestedTypes(AccessTools.all).SelectMany(AccessTools.GetDeclaredMethods)).FirstOrDefault(m => m.Name.StartsWith("<Inject>") && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(AsyncGPUReadbackRequest)); if (inject == null || collect == null || map == null || done == null || u == null) throw new Exception("its functions have other names than expected");
            Same(inject, "GetScaledSize", "BlitToRenderTexture", "CollectTextures", "Request", "get_Humanlike"); Same(done, "ReleaseTemporary", "get_hasError", "ConvertToColors", "Decrement", "ParallelForEach");
            size = AccessTools.MethodDelegate<Func<Texture2D, (int, int)>>(AccessTools.DeclaredMethod(u, "GetScaledSize", new[] { typeof(Texture2D) })); blit = AccessTools.MethodDelegate<Func<Texture2D, int, int, RenderTexture>>(AccessTools.DeclaredMethod(u, "BlitToRenderTexture", new[] { typeof(Texture2D), typeof(int), typeof(int) }));
            ofKind = AccessTools.MethodDelegate<Action<PawnKindDef>>(AccessTools.DeclaredMethod(t, "InjectPawnKinds")); ofPlant = AccessTools.MethodDelegate<Action<ThingDef>>(AccessTools.DeclaredMethod(t, "InjectPlants")); cache = (ConcurrentDictionary<Texture2D, ValueTuple<Color[], int, int>>)AccessTools.Field(t, "_textureCache").GetValue(null); if (size == null || blit == null || cache == null) throw new Exception("its functions look different than expected");
            one = Picture; var keep = new Harmony("wevegone.toplaid.modstarts.menu"); keep.Patch(inject, prefix: new HarmonyMethod(typeof(Outlines), nameof(Start))); keep.Patch(map, prefix: new HarmonyMethod(typeof(Outlines), nameof(Need)));
            foreach (var m in AccessTools.GetDeclaredMethods(typeof(LongEventHandler)).Where(m => m.Name == nameof(LongEventHandler.QueueLongEvent))) keep.Patch(m, prefix: new HarmonyMethod(typeof(Outlines), nameof(BeforeEvent)));
            return true;
        }
        static void Same(MethodInfo m, params string[] calls) { var l = PatchProcessor.GetOriginalInstructions(m).Select(c => (c.operand as MethodBase)?.Name).Where(n => n != null).ToHashSet(); foreach (var c in calls) if (!l.Contains(c)) throw new Exception("its way of measuring looks different than expected (" + c + ")"); }
        // instead of all at once: note what there is to do
        static bool Start()
        {
            if (todo != null || !UnityData.IsInMainThread) return true;
            try
            {
                long t0 = Stopwatch.GetTimestamp(); kinds = DefDatabase<PawnKindDef>.AllDefs.Where(k => !k.RaceProps.Humanlike).ToList(); plants = DefDatabase<ThingDef>.AllDefs.Where(d => d.plant != null).ToList();
                todo = ((HashSet<Texture2D>)collect.Invoke(null, new object[] { kinds, plants })).ToList(); at = 0; open = todo.Count; pictures = todo.Count; if (todo.Count == 0) Clear(); ms += Since(t0); return false;
            }
            catch (Exception e) { Clear(); Problem = (e.InnerException ?? e).Message; return true; }
        }
        // the first question for an outline has to wait until they are all there
        static void Need() { if (todo != null && !working && UnityData.IsInMainThread) Finish(); }
        static void BeforeEvent() { if (todo != null && !working && UnityData.IsInMainThread) Finish(); }
        internal static bool Busy => todo != null;
        static double Since(long t) => (Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency;
        // every frame of the main menu: about a hundredth of a second of it
        public static void Frame() { if (todo == null || working || Current.ProgramState != ProgramState.Entry || LongEventHandler.AnyEventNowOrWaiting) return; Work(10.0); steps++; }
        internal static void Finish() { long t = Stopwatch.GetTimestamp(); Work(double.MaxValue); atOnce += Since(t); }
        static void Work(double most)
        {
            long t0 = Stopwatch.GetTimestamp(); working = true; try { while (todo != null && at < todo.Count) { var x = todo[at++]; try { one(x); } catch (Exception e) { if (Problem == "") Problem = e.Message; Log.Error("Combat Extended :: " + (e.InnerException ?? e)); Done(); } if (Since(t0) >= most) break; } } finally { working = false; }
            double d = Since(t0); ms += d; if (d > longest) longest = d;
        }
        static void Picture(Texture2D x)
        {
            var (w, h) = size(x); var rt = blit(x, w, h);
            AsyncGPUReadback.Request(rt, 0, r => { RenderTexture.ReleaseTemporary(rt); if (r.hasError) Log.Error("Combat Extended :: AsyncGPUReadback failed for " + x.name); else cache[x] = (Colors(r), w, h); Done(); });
        }
        static Color[] Colors(AsyncGPUReadbackRequest r) { var a = r.GetData<Color32>(0); var c = new Color[a.Length]; for (int i = 0; i < c.Length; i++) { var p = a[i]; c[i] = new Color(p.r / 255f, p.g / 255f, p.b / 255f, p.a / 255f); } return c; }
        internal static void Done()
        {
            if (System.Threading.Interlocked.Decrement(ref open) > 0) return; var k = kinds; var p = plants; Clear(); GenThreading.ParallelForEach(k, ofKind); GenThreading.ParallelForEach(p, ofPlant); Log.Message("Combat Extended :: Bounds pre-generated");
        }
        static void Clear() { todo = null; kinds = null; plants = null; }
        public static string Report() => pictures == 0 ? "" : $"Combat Extended's outlines: {pictures:N0} pictures in {steps} steps at the main menu, {ms:0} ms (longest {longest:0}), at once before a game {atOnce:0}" + (Problem == "" ? "" : "; " + Problem);
    }

    // ---- 7. Synthriada: how far apart are the features of two genes? The same sums in the same order as its own function, so the same numbers to the last digit
    public static class GeneRows
    {
        sealed class Row { public int version; public int[] key; public float[] val; public float[] by; public int[] has; public int stamp; }
        static readonly AccessTools.FieldRef<Dictionary<string, float>, int> versionOf = AccessTools.FieldRefAccess<Dictionary<string, float>, int>("_version"); static ConditionalWeakTable<Dictionary<string, float>, Row> rows = new ConditionalWeakTable<Dictionary<string, float>, Row>(); static Dictionary<string, int> ids = new Dictionary<string, int>(); static Dictionary<string, float> lastA, lastB; static Row rowA, rowB;
        internal static bool Put(Harmony h)
        {
            var t = Named.Type("DMSSR.Gene.DMSGeneCompatibilityModel"); if (t == null) return false; var d = typeof(Dictionary<string, float>); var m = AccessTools.DeclaredMethod(t, "SparseDistance", new[] { d, d }); if (m == null || m.ReturnType != typeof(float)) throw new Exception("its function has another name");
            var calls = PatchProcessor.GetOriginalInstructions(m).Select(c => (c.operand as MethodBase)?.Name).Where(n => n != null).ToList(); if (calls.Count(n => n == "TryGetValue") != 1 || calls.Count(n => n == "ContainsKey") != 1 || calls.Count(n => n == "Sqrt") != 1 || calls.Count(n => n == "GetEnumerator") != 2) throw new Exception("it compares in another way than expected"); h.Patch(m, prefix: new HarmonyMethod(typeof(GeneRows), nameof(Distance))); return true;
        }
        internal static void Forget() { rows = new ConditionalWeakTable<Dictionary<string, float>, Row>(); ids = new Dictionary<string, int>(); lastA = lastB = null; rowA = rowB = null; }
        static Row Of(Dictionary<string, float> d)
        {
            int v = versionOf(d); if (rows.TryGetValue(d, out var r) && r.version == v && r.key.Length == d.Count) return r; r = new Row { version = v, key = new int[d.Count], val = new float[d.Count] }; int n = 0, top = -1; foreach (var x in d) { if (!ids.TryGetValue(x.Key, out int id)) ids[x.Key] = id = ids.Count; r.key[n] = id; r.val[n++] = x.Value; if (id > top) top = id; }
            r.by = new float[top + 1]; r.has = new int[(top >> 5) + 1]; for (int i = 0; i < n; i++) { r.by[r.key[i]] = r.val[i]; r.has[r.key[i] >> 5] |= 1 << (r.key[i] & 31); } rows.AddOrUpdate(d, r); return r;
        }
        public static bool Distance(Dictionary<string, float> __0, Dictionary<string, float> __1, ref float __result)
        {
            if (__0 == null || __1 == null || !System.Threading.Monitor.TryEnter(ids0)) return true; try { return Measure(__0, __1, ref __result); } finally { System.Threading.Monitor.Exit(ids0); }
        }
        static readonly object ids0 = new object();
        static bool Measure(Dictionary<string, float> __0, Dictionary<string, float> __1, ref float __result)
        {
            Row a, b; if (ReferenceEquals(__0, lastA) && rowA.version == versionOf(__0)) a = rowA; else { a = rowA = Of(__0); lastA = __0; } b = Of(__1);
            float s = 0f; var by = b.by; for (int i = 0; i < a.key.Length; i++) { int k = a.key[i]; float y = k < by.Length ? by[k] : 0f; float x = a.val[i] - y; s += x * x; }
            var has = a.has; for (int i = 0; i < b.key.Length; i++) { int k = b.key[i]; if ((k >> 5) < has.Length && (has[k >> 5] >> (k & 31) & 1) != 0) continue; s += b.val[i] * b.val[i]; }
            __result = Mathf.Sqrt(s); return false;
        }
    }

    // ---- 8. Exosuit Framework: old names for new ones, in every value of every definition
    public static class OldNames
    {
        static MethodInfo pairs; static object forWhom; static Dictionary<string, string> kept;
        internal static bool Put(Harmony h)
        {
            var t = Named.Type("Exosuit.XmlBackCompat"); if (t == null) return false; pairs = AccessTools.DeclaredPropertyGetter(t, "ReplacePairs"); var apply = AccessTools.DeclaredMethod(t, "ApplyWorker"); var node = AccessTools.DeclaredMethod(t, "ProcessNode"); if (pairs == null || apply == null || node == null || pairs.ReturnType != typeof(Dictionary<string, string>)) throw new Exception("its functions have other names than expected");
            if (!ModPlay.Calls(node, typeof(XmlNode), "set_Value")) throw new Exception("it replaces in another way than expected"); h.Patch(apply, prefix: new HarmonyMethod(typeof(OldNames), nameof(Apply))); return true;
        }
        internal static void Forget() { forWhom = null; kept = null; }
        // the same way through the document; what has to change is looked for by all cores and changed one after the other
        static bool Apply(object __instance, XmlDocument __0, ref bool __result)
        {
            Dictionary<string, string> d; try { d = (Dictionary<string, string>)pairs.Invoke(__instance, null); } catch { return true; } long t = Stopwatch.GetTimestamp(); Replace(__0, d); __result = true; ModStarts.Took("Exosuit Framework, old names", t); return false;
        }
        public static int Replace(XmlDocument doc, Dictionary<string, string> d)
        {
            var top = new List<XmlNode>(); for (var c = doc.FirstChild; c != null; c = c.NextSibling) if (c is XmlElement e) { Own(e, d, top); for (var x = e.FirstChild; x != null; x = x.NextSibling) top.Add(x); } else top.Add(c);
            var found = new List<XmlNode>[top.Count]; Parallel.For(0, (top.Count + 255) / 256, k => { for (int i = k * 256, end = Math.Min(top.Count, i + 256); i < end; i++) { List<XmlNode> l = null; Look(top[i], d, ref l); found[i] = l; } }); int n = 0; foreach (var l in found) if (l != null) foreach (var x in l) { Walk(x, d); n++; } return n;
        }
        static void Own(XmlElement e, Dictionary<string, string> d, List<XmlNode> into) { if (e.HasAttributes) foreach (XmlNode a in e.Attributes) into.Add(a); }
        static void Look(XmlNode n, Dictionary<string, string> d, ref List<XmlNode> l)
        {
            if (n is XmlElement e) { if (e.HasAttributes) foreach (XmlNode a in e.Attributes) if (a.Value != null && d.ContainsKey(a.Value)) (l ??= new List<XmlNode>()).Add(a); for (var c = e.FirstChild; c != null; c = c.NextSibling) Look(c, d, ref l); return; }
            var v = n.Value; if (v != null && d.ContainsKey(v)) { (l ??= new List<XmlNode>()).Add(n); return; } for (var c = n.FirstChild; c != null; c = c.NextSibling) Look(c, d, ref l);
        }
        // as in the original: the value first, then what is below it (an attribute's text can be an old name again)
        static void Walk(XmlNode n, Dictionary<string, string> d) { if (n.Value != null && d.TryGetValue(n.Value, out var s)) n.Value = s; for (var c = n.FirstChild; c != null; c = c.NextSibling) Walk(c, d); }
    }

    // ---- 9. Character Editor writes down the original values of everything at the first main menu, and asks for each thing which guns belong to which turrets. While it does that nothing about them changes
    public static class EditorLists
    {
        static int depth; static object kept; public static long asked, made;
        internal static bool Put(Harmony h)
        {
            var o = Named.Type("CharacterEditor.CEditor+ModOptions"); var p = Named.Type("CharacterEditor.PresetObject"); if (o == null || p == null) return false; if (Named.Type("CETweaks.DefaultLists") != null) return false; var get = AccessTools.DeclaredPropertyGetter(p, "DicGunAndTurret"); if (get == null || get.ReturnType != typeof(Dictionary<string, ThingDef>)) throw new Exception("its list has another name");
            int n = 0; foreach (var m in new[] { "CreateDefaultLists", "UpdatingCustoms" }) { var x = AccessTools.DeclaredMethod(o, m); if (x == null) continue; h.Patch(x, prefix: new HarmonyMethod(typeof(EditorLists), nameof(Enter)), finalizer: new HarmonyMethod(typeof(EditorLists), nameof(Leave))); n++; } if (n == 0) throw new Exception("its functions have other names");
            h.Patch(get, prefix: new HarmonyMethod(typeof(EditorLists), nameof(Known)), postfix: new HarmonyMethod(typeof(EditorLists), nameof(Keep))); return true;
        }
        static void Enter() { if (depth++ == 0) kept = null; }
        static void Leave() { if (depth > 0 && --depth == 0) kept = null; }
        static bool Known(ref Dictionary<string, ThingDef> __result) { if (depth == 0 || kept == null || !UnityData.IsInMainThread) return true; asked++; __result = (Dictionary<string, ThingDef>)kept; return false; }
        static void Keep(Dictionary<string, ThingDef> __result) { if (depth > 0 && kept == null && UnityData.IsInMainThread) { kept = __result; made++; } }
    }
}
