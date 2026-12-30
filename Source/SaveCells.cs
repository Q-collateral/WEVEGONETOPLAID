using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Lists of other mods with an entry for every tile of the map, in saves.
    //  - Some mods keep a number or a colour for each tile and write it to the save as a line of its own, also where nothing was ever noted. A map with 16 floors
    //    has 27 million tiles: three such lists made 2.3 of the 2.7 GB of a save, and reading them took half of the time.
    //  - Reading: the same line many times over is found in the text itself. It is read once, by the game's own code, and its value put on all of its tiles.
    //  - Writing: the same value many times over is turned into text once, by the game's own code, and the text repeated. The file is the same, letter for letter.
    //  - A list in which nothing was ever noted isn't written, for the mods below only: they make exactly that list themselves when the save has none.
    // The list of the mod is the same afterwards. A save written here can be loaded without this mod.
    public static unsafe class SaveCells
    {
        public static long lists, tiles, wrote, leftOut; public static double cutMs, fillMs, writeMs, bytesLess; public static string why = ""; public static bool Off, WriteAll;   // (the last one for tests: empty lists are written too)
        public static void Zero() { lists = tiles = wrote = leftOut = 0; cutMs = fillMs = writeMs = bytesLess = 0; why = ""; }
        public static string Report() => lists + wrote + leftOut == 0 ? "" : $"lists with an entry for every tile: read {lists:N0} with {tiles:N0} entries ({bytesLess / 1048576:N0} MB of text that didn't have to be taken apart) in {cutMs + fillMs:N0} ms; written {wrote:N0}, empty ones not written {leftOut:N0}, {writeMs:N0} ms" + (why == "" ? "" : "; " + why);

        // ---------------- the mods ----------------
        const int Unused = 1, NoFlash = 2, UsualColor = 3;
        // what the function does, in one number: only then is it known that an empty list needn't be written
        static readonly (string cls, string tag, ulong print, int empty)[] known =
        {
            ("CombatExtended.DangerTracker", "dangerList", DangerPrint, Unused),             // (written, but what is read back is never used: the mod starts from zeros)
            ("CombatExtended.LightingTracker", "muzzle_grid", FlashPrint, NoFlash),
            ("VanillaGravshipExpanded.MaintenanceAndDeterioration_MapComponent", "vacBarrierColorGrid", ColorPrint, UsualColor),
        };
        const ulong DangerPrint = 0x0fbe1078b062a3d3, FlashPrint = 0xf9f0f0243a704273, ColorPrint = 0xe157932381353774;
        sealed class Kind { public string cls, tag; public Type type, of; public MethodInfo at; public int empty; public object usual, near; public FieldInfo light; public Func<object, bool> alive; }
        static readonly Dictionary<(string, string), Kind> kinds = new Dictionary<(string, string), Kind>(); static Harmony harmony;

        internal static void PutIn(Harmony h)
        {
            harmony = h; foreach (var k in kinds.Values.ToList()) if (k?.at != null && Harmony.GetPatchInfo(k.at)?.Owners.Contains(h.Id) != true) kinds.Remove((k.cls, k.tag));
            if (PlaidMod.Settings.speedLoadPieces || PlaidMod.Settings.speedSaveBehind) foreach (var (c, t, _, _) in known) Find(c, t);
        }
        // the place where a part of a map asks for the list with this name: exactly one, for a list of plain values. That one call goes to Look below
        static Kind Find(string cls, string tag)
        {
            if (kinds.TryGetValue((cls, tag), out var k)) return k; kinds[(cls, tag)] = null; if (harmony == null) return null;
            try
            {
                var t = GenTypes.GetTypeInAnyAssembly(cls, null); if (t == null || !typeof(MapComponent).IsAssignableFrom(t)) return null; MethodInfo at = null; Type of = null; int n = 0;
                foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m.IsAbstract || m.ContainsGenericParameters || !m.Name.Contains("Expose") || m.GetMethodBody() == null) continue; string word = null;
                    foreach (var c in PatchProcessor.GetOriginalInstructions(m)) { if (c.opcode == OpCodes.Ldstr) word = (string)c.operand; else if (c.operand is MethodInfo x && x.DeclaringType == typeof(Scribe_Collections)) { if (word == tag) { n++; if (Asked(x, out of)) at = m; } word = null; } }
                }
                if (n != 1 || at == null) return null; k = new Kind { cls = cls, tag = tag, type = t, of = of, at = at };
                foreach (var (c, g, print, empty) in known) if (c == cls && g == tag && IslandsFast.Print(at) == print) { k.empty = empty; if (!Ready(k)) k.empty = 0; }
                if (Harmony.GetPatchInfo(at)?.Transpilers.Any(p => p.PatchMethod == AccessTools.Method(typeof(SaveCells), nameof(Swap))) != true) { changed = 0; harmony.Patch(at, transpiler: new HarmonyMethod(typeof(SaveCells), nameof(Swap)) { priority = Priority.Last }); if (changed == 0) { harmony.Unpatch(at, AccessTools.Method(typeof(SaveCells), nameof(Swap))); return null; } }
                return kinds[(cls, tag)] = k;
            }
            catch (Exception e) { Log.Warning("[Gone to Plaid] Saves: the list \"" + tag + "\" of " + cls + " is read and written the long way: " + (e.InnerException ?? e).Message); return null; }
        }
        // Look<T>(ref List<T>, name, way, extras) for a T that is nothing but numbers
        static bool Asked(MethodInfo x, out Type of) { of = null; if (x.Name != "Look" || !x.IsGenericMethod) return false; var g = x.GetGenericArguments(); var p = x.GetParameters(); if (g.Length != 1 || !g[0].IsValueType || p.Length != 4 || p[0].ParameterType != typeof(List<>).MakeGenericType(g[0]).MakeByRefType() || p[1].ParameterType != typeof(string) || p[2].ParameterType != typeof(LookMode) || p[3].ParameterType != typeof(object[])) return false; of = g[0]; return true; }
        static int changed;
        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code)
        {
            int n = 0; var l = code.ToList(); foreach (var c in l) if (c.operand is MethodInfo x && x.DeclaringType == typeof(Scribe_Collections) && Asked(x, out var of)) { c.operand = AccessTools.Method(typeof(SaveCells), nameof(Look), new[] { typeof(List<>).MakeGenericType(Type.MakeGenericMethodParameter(0)).MakeByRefType(), typeof(string), typeof(LookMode), typeof(object[]) }).MakeGenericMethod(of); n++; }
            changed = n; return l;
        }
        static bool Ready(Kind k)
        {
            if (k.empty == NoFlash) 
            {
                // a flash is over after a while (its own question "Recent"); read back, an old one would start again
                k.light = AccessTools.DeclaredField(k.of, "intensity"); var m = AccessTools.DeclaredPropertyGetter(k.of, "Recent"); if (k.light?.FieldType != typeof(float) || m?.ReturnType != typeof(bool) || m.IsStatic) return false;
                k.alive = (Func<object, bool>)AccessTools.Method(typeof(SaveCells), nameof(Asker)).MakeGenericMethod(k.of).Invoke(null, new object[] { m }); return true;
            }
            if (k.empty == UsualColor) { var f = AccessTools.Field(k.type.Assembly.GetType("VanillaGravshipExpanded.VacBarrierRoofUtility"), "BaseColor"); if (k.of != typeof(Color) || f?.FieldType != typeof(Color) || !f.IsStatic) return false; var c = (Color)f.GetValue(null); k.usual = c; k.near = ParseHelper.FromString<Color>(c.ToString()); }
            return true;
        }
        delegate bool Question<T>(ref T v); static Func<object, bool> Asker<T>(MethodInfo m) where T : struct { var q = (Question<T>)m.CreateDelegate(typeof(Question<T>)); return o => q(ref Unsafe.Unbox<T>(o)); }
        static bool Nothing(Kind k, object v)
        {
            switch (k.empty) { case Unused: return true; case NoFlash: return (float)k.light.GetValue(v) == 0f || !k.alive(v); case UsualColor: var c = (Color)v; return Same(c, (Color)k.usual) || Same(c, (Color)k.near); default: return false; }
        }
        static bool Same(Color a, Color b) => a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a;

        // ---------------- reading: the text ----------------
        internal sealed class Cut { public string cls, tag; public long from, to; public byte[] instead; public List<int> times = new List<int>(); public long all; }
        const long Long = 1 << 20;      // (shorter lists are quick anyway)
        static Dictionary<XmlNode, Cut> now;
        static ReadOnlySpan<byte> CompsStart => "\n\t\t\t\t<components>"u8; static ReadOnlySpan<byte> CompsEnd => "\n\t\t\t\t</components>"u8; static ReadOnlySpan<byte> Comp => "\n\t\t\t\t\t<li Class=\""u8; static ReadOnlySpan<byte> Entry => "\n\t\t\t\t\t\t\t<li"u8; static ReadOnlySpan<byte> EntryEnd => "\n\t\t\t\t\t\t\t</li>"u8;
        public const string Marker = "plaidtiles";
        static bool IsEntry(byte* p, byte* end) => end - p > Entry.Length && Is(p, end, Entry) && (p[Entry.Length] is (byte)'>' or (byte)' ' or (byte)'/');
        static bool Is(byte* p, byte* end, ReadOnlySpan<byte> s) => end - p >= s.Length && new ReadOnlySpan<byte>(p, s.Length).SequenceEqual(s);
        static long Find(byte* t, long from, long to, ReadOnlySpan<byte> what) => SaveText.Find(t, from, to, what);

        // The long lists between a and b, where the text outside the lists of things is: one line for each value that comes up, and how many times in a row
        internal static void Search(byte* t, long a, long b, List<Cut> cuts)
        {
            if (Off || harmony == null) return; long p = a; while (true)
            {
                long c = Find(t, p, b, CompsStart); if (c < 0) return; p = c + CompsStart.Length; string cls = null;
                while (p < b)
                {   // line by line: a new part of the map, or a name followed by entries, or the end
                    long n = Find(t, p, b, "\n"u8); if (n < 0) return; if (Is(t + n, t + b, CompsEnd)) { p = n + 1; break; } p = n + 1; byte* e = t + b;
                    if (Is(t + n, e, Comp)) { byte* q = t + n + Comp.Length, s = q; while (q < e && *q != (byte)'"' && q - s < 300) q++; cls = q < e && *q == (byte)'"' ? Encoding.UTF8.GetString(s, (int)(q - s)) : null; continue; }
                    byte* l = t + n + 1; if (cls == null || e - l < 9 || *(uint*)l != 0x09090909 || l[4] != 9 || l[5] != 9 || l[6] != (byte)'<' || l[7] == (byte)'/') continue;
                    byte* w = l + 7, x = w; while (x < e && *x != (byte)'>' && *x != (byte)' ' && *x != (byte)'\n' && x - w < 200) x++; if (x >= e || *x != (byte)'>') continue; long first = x + 1 - t; long br = first < b && t[first] == (byte)'\r' ? first + 1 : first; if (!IsEntry(t + br, e)) continue;
                    var cut = new Cut { cls = cls, tag = Encoding.UTF8.GetString(w, (int)(x - w)), from = first }; if (!Runs(t, first, b, cut) || cut.to - cut.from < Long || Find(cut.cls, cut.tag) == null) { if (cut.to > p) p = cut.to; continue; }
                    cuts.Add(cut); p = cut.to;
                }
            }
        }
        // the entries from `at` on. False if they are too varied (then `to` is where this was seen)
        static bool Runs(byte* t, long at, long end, Cut c)
        {
            byte* e = t + end; var text = new List<byte>(256); long p = at; while (true)
            {
                long line = t[p] == (byte)'\r' ? p + 1 : p; if (!IsEntry(t + line, e)) break;
                long q = Find(t, line + 1, end, "\n"u8); if (q < 0) return false; long stop = t[q - 1] == (byte)'\r' ? q - 1 : q; if (!(t[stop - 1] == (byte)'>' && (t[stop - 2] == (byte)'/' || stop - line > 12 && Is(t + stop - 5, e, "</li>"u8)))) { long z = Find(t, line + 1, end, EntryEnd); if (z < 0) return false; stop = z + EntryEnd.Length; }
                long len = stop - p, more = 0; while (p + len + more < end) { int n = (int)Math.Min(end - (p + len + more), 1 << 30); int same = new ReadOnlySpan<byte>(t + p + more, n).CommonPrefixLength(new ReadOnlySpan<byte>(t + p + len + more, n)); more += same; if (same < n) break; }
                long k = more / len + 1; if (c.all + k > int.MaxValue - 64) return false; c.times.Add((int)k); c.all += k; for (long i = p; i < stop; i++) text.Add(t[i]); p += k * len; c.to = p;
                if (c.times.Count > 2000 && (p - at) / c.times.Count < 4 * len) return false;
            }
            c.instead = text.ToArray(); return c.all > 0;
        }
        internal static byte[] Instead(Cut c, int nr) => Encoding.UTF8.GetBytes("<" + Marker + ">" + nr + "</" + Marker + ">").Concat(c.instead).ToArray();
        // the marked lists are where the game looks for them
        internal static bool Found(XmlNode maps, List<Cut> cuts)
        {
            now = null; if (cuts.Count == 0) return true; var d = new Dictionary<XmlNode, Cut>(); if (maps != null) foreach (XmlNode m in maps.ChildNodes)
            {
                var comps = m["components"]; if (comps != null) foreach (XmlNode li in comps.ChildNodes)
                {
                    string cls = li.Attributes?["Class"]?.Value; if (cls == null) continue; foreach (XmlNode n in li.ChildNodes)
                    {
                        var f = n.FirstChild; if (f == null || f.Name != Marker) continue; int i = int.Parse(f.InnerText, System.Globalization.CultureInfo.InvariantCulture); if (i != d.Count || i >= cuts.Count || cuts[i].cls != cls || cuts[i].tag != n.Name || li[n.Name] != n) return false; n.RemoveChild(f); if (n.ChildNodes.Count != cuts[i].times.Count) return false; d[n] = cuts[i];
                    }
                }
            }
            if (d.Count != cuts.Count) return false; now = d; return true;
        }
        internal static void Forget() { if (now != null && now.Count > 0) { why = string.Join(", ", now.Values.Select(c => c.cls + "." + c.tag)) + " wasn't asked for"; } now = null; }

        // ---------------- where the mods ask ----------------
        public static void Look<T>(ref List<T> list, string label, LookMode mode, object[] args) where T : struct
        {
            if (Scribe.mode == LoadSaveMode.LoadingVars && now != null)
            {
                var n = Scribe.loader.curXmlParent?[label]; if (n != null && now.Remove(n, out var c))
                {
                    var sw = Stopwatch.StartNew(); if (mode == LookMode.Undefined && !Scribe_Universal.TryResolveLookMode(typeof(T), out mode)) mode = LookMode.Undefined; var l = new List<T>();
                    if (mode == LookMode.Value || mode == LookMode.Deep) { CollectionsMarshal.SetCount(l, (int)c.all); int at = 0, i = 0; foreach (XmlNode x in n.ChildNodes) { T v = mode == LookMode.Value ? ScribeExtractor.ValueFromNode(x, default(T)) : ScribeExtractor.SaveableFromNode<T>(x, args); int k = c.times[i++]; Fill(l, at, k, v); at += k; } list = l; lists++; tiles += c.all; bytesLess += c.to - c.from; fillMs += sw.Elapsed.TotalMilliseconds; return; }
                    // (another way of reading: all the entries as text again, for the game)
                    var one = n.ChildNodes.Cast<XmlNode>().ToList(); for (int i = 0; i < one.Count; i++) for (int k = 1; k < c.times[i]; k++) n.InsertAfter(one[i].CloneNode(true), one[i]);
                }
            }
            else if (Scribe.mode == LoadSaveMode.Saving && list != null && list.Count >= 65536 && !Off && PlaidMod.Settings.speedSaveBehind && Optimizations.Applied && (mode == LookMode.Value || mode == LookMode.Deep) && !RuntimeHelpers.IsReferenceOrContainsReferences<T>() && Write(list, label, mode, args)) return;
            Scribe_Collections.Look(ref list, label, mode, args);
        }
        static void Fill<T>(List<T> l, int at, int n, T v)
        {
            if (n < 1 << 20) { CollectionsMarshal.AsSpan(l).Slice(at, n).Fill(v); return; } const int Unit = 1 << 18; WorkScheduler.For((n + Unit - 1) / Unit, 1, (a, b) => CollectionsMarshal.AsSpan(l).Slice(at + a * Unit, Math.Min(n, b * Unit) - a * Unit).Fill(v));
        }

        // ---------------- writing ----------------
        static bool Write<T>(List<T> l, string label, LookMode mode, object[] args) where T : struct
        {
            var s = SaveBehind.Stream; var v = Scribe.saver; if (s == null || v.writer == null || v.savingForDebug || Environment.CurrentManagedThreadId != SpeedCaches.mainThread) return false; var sw = Stopwatch.StartNew();
            // the same value in a row, by its bytes
            var all = CollectionsMarshal.AsSpan(l); var raw = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(all)), 1); int size = Unsafe.SizeOf<T>(); var runs = new List<(int at, int n)>(); fixed (byte* p = raw)
            {
                long end = (long)all.Length * size, i = 0; while (i < end)
                {
                    long more = 0; while (i + size + more < end) { int n = (int)Math.Min(end - (i + size + more), 1 << 30); int same = new ReadOnlySpan<byte>(p + i + more, n).CommonPrefixLength(new ReadOnlySpan<byte>(p + i + size + more, n)); more += same; if (same < n) break; }
                    long k = more / size + 1; runs.Add(((int)(i / size), (int)k)); i += k * size; if (runs.Count > 4096 && i / size / runs.Count < 16) return false;
                }
            }
            Kind kind = null; foreach (var k in kinds.Values) if (k != null && k.tag == label && k.of == typeof(T)) kind = k; if (kind != null && kind.empty != 0 && !WriteAll && runs.Count <= 1 << 20 && (kind.empty == Unused || runs.All(r => Nothing(kind, l[r.at])))) { leftOut++; writeMs += sw.Elapsed.TotalMilliseconds; return true; }
            if (!Scribe.EnterNode(label)) return false; SaveThings.Text text = null; try
            {
                var w = v.writer; bool open = true; foreach (var (at, n) in runs)
                {
                    T x = l[at]; int left = n; if (open || n < 8) { int k = n < 8 ? n : 1; for (int i = 0; i < k; i++) One(x, mode, args); left -= k; open = false; } if (left == 0) continue;
                    w.Flush(); s.Room(1 << 15); int mark = s.Mark; One(x, mode, args); left--; w.Flush(); if (left == 0) continue; var got = s.Since(mark); int a = got.IndexOf((byte)'<'); if (a < 1 || got.Slice(0, a).IndexOfAnyExcept((byte)'\r', (byte)'\n', (byte)'\t') >= 0) { for (; left > 0; left--) One(x, mode, args); continue; }
                    var line = got.ToArray(); int copies = Math.Min(left, Math.Max(1, (1 << 20) / line.Length)); text = new SaveThings.Text(copies * line.Length); for (int i = 0; i < copies; i++) text.Put(line); for (; left > 0; left -= Math.Min(left, copies)) s.Put(text, 0, Math.Min(left, copies) * line.Length); text.Done(); text = null;
                }
            }
            finally { text?.Done(); Scribe.ExitNode(); }
            wrote++; writeMs += sw.Elapsed.TotalMilliseconds; return true;
        }
        static void One<T>(T x, LookMode mode, object[] args) where T : struct { if (mode == LookMode.Value) Scribe_Values.Look(ref x, "li", default(T), true); else Scribe_Deep.Look(ref x, false, "li", args); }
    }
}
