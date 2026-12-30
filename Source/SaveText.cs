using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Xml;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Which parts of the quicker loading are used. Each can be measured by itself.
    public static class LoadWork
    {
        public const int Reading = 1, Placing = 2, Setup = 4, Memory = 8, All = 15;
        public static readonly string[] Names = { "reading in pieces", "placing", "setting the map up", "no memory clean-ups" };
        public static int Parts = All;
        public static string Problem = "";
        public static bool Has(int part) => (Parts & part) != 0 && PlaidMod.Settings != null && PlaidMod.Settings.speedLoadPieces && Optimizations.Applied;
        public static void Fail(int part, string what, Exception e)
        {
            string s = what + ": " + (e.InnerException ?? e).GetType().Name + " " + (e.InnerException ?? e).Message; if (Problem == "") Problem = s;
            Parts &= ~part; Log.Warning("[Gone to Plaid] Loading: \"" + string.Join(", ", Names.Where((n, i) => (part >> i & 1) != 0)) + "\" is off, the game's own way is used. " + s);
        }
    }

    // Reading a save in pieces.
    //  - The game reads a save as one long text on one core: the whole file becomes a tree of text nodes, and then every
    //    thing on the map is built from its nodes. On a big map nearly all of that is plants and dirt.
    //  - Here the list of things is cut into pieces at the start of a thing. Every core takes pieces. A plant or dirt that
    //    is written in the plain way (only the tags and the kinds of numbers the game itself writes for them) is built
    //    straight from the text. Everything else keeps its text and becomes nodes, piece by piece on all cores, and the game's
    //    own code builds it, in the same order as always.
    //  - The rest of the file (the world, the map's grids, everything outside the list) becomes nodes the usual way, at the
    //    same time.
    //  - The finished list has the same things in the same places.
    // Whatever looks different from what is expected here is left to the game: a thing with an unknown tag, a kind of plant
    // with extra parts, a class another mod has changed, or the whole file when its layout isn't the game's own.
    public static unsafe class SaveText
    {
        const long Smallest = 2L << 20;      // files under 2 MB are quick anyway
        public static long smallest = Smallest;
        public static bool Ready;            // the list of things is asked for here (without that nothing may be cut out)

        // ---------------- counts ----------------
        public static long files, madeHere, plants, dirt, leftToGame, linked, sameId, given; public static double readMs, cutMs, gameMs; public static string why = "";
        public static void Zero() { files = madeHere = plants = dirt = leftToGame = linked = sameId = given = 0; readMs = cutMs = gameMs = 0; why = ""; }
        public static string Report() => $"files read in pieces {files:N0}, left to the game whole {given:N0}{(why == "" ? "" : " (" + why + ")")}; things built straight from the text {madeHere:N0} (plants {plants:N0}, dirt {dirt:N0}), built by the game {leftToGame:N0}; "
            + $"asked for by others and linked {linked:N0}, ID used twice {sameId:N0}; reading {readMs:N0} ms, cutting and building {cutMs:N0} ms, the game's part of the list {gameMs:N0} ms";

        // ---------------- one list of things ----------------
        sealed class Piece { public Thing[] all; public int n; public List<(long a, long b)> raw = new List<(long, long)>(); public XmlDocument doc; public int plants, dirt; }
        sealed class Things { public long from, to; public Piece[] pieces; public int Count => pieces.Sum(p => p.n); }
        sealed class Open { public Dictionary<XmlNode, Things> lists = new Dictionary<XmlNode, Things>(); public ScribeLoader loader; }
        static Open now;                     // the file being loaded, until its things are handed over
        // things built here that are waiting for the linking step, each with the place it would have had in the game's list
        static List<(Thing thing, int at)> waiting;

        // ---------------- which kinds may be built here ----------------
        const byte Yes = 1, HasHealth = 2, IsDirt = 4;
        static Dictionary<ulong, List<(byte[] name, ThingDef def, byte flags)>> kinds;
        static ulong Key(byte* p, int n) { ulong h = 14695981039346656037UL ^ (ulong)n; while (n >= 8) { h = (h ^ *(ulong*)p) * 0x9E3779B97F4A7C15UL; h ^= h >> 29; p += 8; n -= 8; } ulong t = 0; for (int i = 0; i < n; i++) t = t << 8 | p[i]; h = (h ^ t) * 0x9E3779B97F4A7C15UL; return h ^ h >> 32; }
        static readonly string[] plainThing = { "ExposeData", "set_ThingID", "get_ThingID", "IDNumberFromThingID" };
        static bool plantOk, dirtOk; static string notPlant = "", notDirt = "";
        static string Changed(Type t)
        {
            foreach (var c in new[] { (MethodBase)AccessTools.DeclaredConstructor(t, Type.EmptyTypes), AccessTools.DeclaredMethod(t, "ExposeData") }) if (c != null && Optimizations.OthersPatch(c, ModCompat.For.Saving)) return t.Name + "." + c.Name + " is changed by " + string.Join(", ", Optimizations.OtherOwners(c));
            return "";
        }
        static string FirstOf(params string[] s) => s.FirstOrDefault(x => x != "") ?? "";
        // the classes behind "Plant" and "Filth" are the game's, unchanged, and nothing converts them while loading
        static void LookAtClasses()
        {
            string shared = Changed(typeof(Thing)); if (shared == "") foreach (var n in plainThing) { var m = AccessTools.DeclaredMethod(typeof(Thing), n); if (m != null && Optimizations.OthersPatch(m, ModCompat.For.Saving)) { shared = "Thing." + n + " is changed by another mod"; break; } }
            foreach (var (t, n) in new[] { (typeof(PostLoadIniter), "RegisterForPostLoadInit"), (typeof(CrossRefHandler), "RegisterForCrossRefResolve"), (typeof(ScribeExtractor), "CreateInstance"), (typeof(BackCompatibility), "PostExposeData"), (typeof(BackCompatibility), "GetBackCompatibleType"), (typeof(LoadedObjectDirectory), "RegisterLoaded") })
                if (shared == "") { var m = AccessTools.DeclaredMethod(t, n); if (m == null) shared = t.Name + "." + n + " isn't there"; else if (Optimizations.OthersPatch(m, ModCompat.For.Saving)) shared = t.Name + "." + n + " is changed by another mod"; }
            if (shared == "") shared = Converters();
            string withParts = FirstOf(shared, Changed(typeof(ThingWithComps)), Optimizations.OthersPatch(AccessTools.DeclaredMethod(typeof(ThingWithComps), "InitializeComps"), ModCompat.For.Saving) ? "ThingWithComps.InitializeComps is changed by another mod" : "");
            notPlant = FirstOf(withParts, Changed(typeof(Plant)), Named("Plant", typeof(Plant))); notDirt = FirstOf(shared, Changed(typeof(Filth)), Named("Filth", typeof(Filth)));
            plantOk = notPlant == ""; dirtOk = notDirt == "";
        }
        static string Named(string name, Type want) { var t = GenTypes.GetTypeInAnyAssembly(name, null); return t == want ? "" : "\"" + name + "\" means " + (t?.FullName ?? "nothing"); }
        // a save from another version or with other mods goes through converters: only ones known to leave plants and dirt alone
        static string version;
        static string Converters()
        {
            if (version == null) return "no game version in it"; int major = VersionControl.MajorFromVersionString(version), minor = VersionControl.MinorFromVersionString(version);
            foreach (var c in BackCompatibility.conversionChain)
            {
                if (!c.AppliesToVersion(major, minor)) continue; var t = c.GetType(); if (t == typeof(BackCompatibilityConverter_Universal)) { if (Optimizations.OthersPatch(AccessTools.DeclaredMethod(t, "PostExposeData"))) return "the converter of old saves is changed by another mod"; continue; }
                foreach (var n in new[] { "PostExposeData", "GetBackCompatibleType" }) { var m = AccessTools.Method(t, n); var il = m?.GetMethodBody()?.GetILAsByteArray(); if (m != null && m.DeclaringType != typeof(BackCompatibilityConverter) && !(il != null && (il.Length <= 1 || il.Length == 2 && il[0] == 0x14))) return "a converter for older saves (" + t.Name + ")"; }
            }
            return "";
        }
        static void LookAtKinds()
        {
            var d = new Dictionary<ulong, List<(byte[], ThingDef, byte)>>(); var all = DefDatabase<ThingDef>.AllDefsListForReading;
            foreach (var t in all)
            {
                // (the game reads an ID from its text again in every step of loading; behind a name that ends in a digit it grows each time)
                byte f = 0; if (t.defName.NullOrEmpty() || char.IsDigit(t.defName[t.defName.Length - 1])) continue;
                bool plain = t.HasThingIDNumber && !t.MadeFromStuff && !Stacks(t); if (plain && plantOk && t.thingClass == typeof(Plant) && t.comps.NullOrEmpty()) f = Yes; else if (plain && dirtOk && t.thingClass == typeof(Filth)) f = Yes | IsDirt; else continue;
                if (t.useHitPoints) f |= HasHealth; var b = Encoding.UTF8.GetBytes(t.defName); ulong k; fixed (byte* p = b) k = Key(p, b.Length); if (!d.TryGetValue(k, out var l)) d[k] = l = new List<(byte[], ThingDef, byte)>(1); if (ReferenceEquals(DefDatabase<ThingDef>.GetNamedSilentFail(t.defName), t)) l.Add((b, t, f));
            }
            kinds = d;
        }
        // Thing.ExposeData reads the amount only for these
        static bool Stacks(ThingDef d) => d.stackLimit > 1 || d.tradeability != Tradeability.None && d.category == ThingCategory.Item;
        static ThingDef Kind(byte* p, int n, out byte flags)
        {
            flags = 0; if (!kinds.TryGetValue(Key(p, n), out var l)) return null; var s = new ReadOnlySpan<byte>(p, n); foreach (var x in l) if (s.SequenceEqual(x.name)) { flags = x.flags; return x.def; } return null;
        }

        // ---------------- the file ----------------
        // the text between two places of the file, as a stream for the XML reader
        sealed class Parts : Stream
        {
            readonly byte* text; readonly List<(long a, long b)> list; readonly byte[] head, tail; int at = -1; long pos;
            public Parts(byte* text, List<(long, long)> list, byte[] head, byte[] tail) { this.text = text; this.list = list; this.head = head; this.tail = tail; }
            public override int Read(byte[] buffer, int offset, int count) => Read(new Span<byte>(buffer, offset, count));
            public override int Read(Span<byte> to)
            {
                int done = 0;
                while (done < to.Length)
                {
                    ReadOnlySpan<byte> s; if (at < 0) s = head; else if (at < list.Count) { long left = list[at].b - list[at].a - pos; s = new ReadOnlySpan<byte>(text + list[at].a + pos, (int)Math.Min(left, 1 << 30)); if (s.Length < left) { int m = Math.Min(s.Length, to.Length - done); s.Slice(0, m).CopyTo(to.Slice(done)); done += m; pos += m; continue; } } else if (at == list.Count) s = tail; else return done;
                    if (at < 0 || at == list.Count) s = s.Slice((int)pos); int n = Math.Min(s.Length, to.Length - done); s.Slice(0, n).CopyTo(to.Slice(done)); done += n; pos += n; if (n == s.Length) { at++; pos = 0; }
                }
                return done;
            }
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false; public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
        }
        // the same readers in the same settings as the game's
        static XmlDocument Nodes(Stream s) { using var r = new StreamReader(s); using var x = new XmlTextReader(r); var d = new XmlDocument(); d.Load(x); return d; }

        internal static long Find(byte* t, long from, long to, ReadOnlySpan<byte> what)
        {
            while (from < to) { int n = (int)Math.Min(to - from, 1 << 30); int i = new ReadOnlySpan<byte>(t + from, n).IndexOf(what); if (i >= 0) return from + i; if (n == to - from) return -1; from += n - what.Length + 1; } return -1;
        }
        static ReadOnlySpan<byte> ListStart => "\n\t\t\t\t<things>"u8; static ReadOnlySpan<byte> ListEnd => "\n\t\t\t\t</things>"u8; static ReadOnlySpan<byte> ThingStart => "\n\t\t\t\t\t<thing"u8; static ReadOnlySpan<byte> ThingEnd => "\n\t\t\t\t\t</thing>"u8;

        public static XmlElement Read(string path, ScribeLoader loader, int threads = 0)
        {
            byte* text = null; now = null;
            try
            {
                var sw = Stopwatch.StartNew(); long size;
                using (var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess))
                {
                    size = RandomAccess.GetLength(h); if (size < smallest) return null; text = (byte*)NativeMemory.Alloc((nuint)size); byte* t0 = text; const int Block = 8 << 20; int blocks = (int)((size + Block - 1) / Block); int bad = 0;
                    WorkScheduler.For(blocks, 1, (a, b) => { for (int i = a; i < b; i++) { long at = (long)i * Block, end = Math.Min(size, at + Block); while (at < end) { int n = RandomAccess.Read(h, new Span<byte>(t0 + at, (int)(end - at)), at); if (n <= 0) { Interlocked.Increment(ref bad); return; } at += n; } } });
                    if (bad > 0) { why = "the file changed while it was read"; given++; return null; }
                }
                readMs += sw.Elapsed.TotalMilliseconds; sw.Restart();
                bool mark = size > 3 && text[0] == 0xEF && text[1] == 0xBB && text[2] == 0xBF; if (!mark && text[0] != (byte)'<') { why = "not written as UTF-8"; given++; return null; }
                var lists = new List<Things>(); long p = 0;
                while (true) { long a = Find(text, p, size, ListStart); if (a < 0) break; a += ListStart.Length; long b = Find(text, a, size, ListEnd); if (b < 0) { why = "a list of things without an end"; given++; return null; } if (b - a > 65536) lists.Add(new Things { from = a, to = b + 1 }); p = b; }   // `to` is just behind the line break before </things>
                if (lists.Count == 0) { why = "no long list of things in it"; given++; return null; }
                version = null; { long a = Find(text, 0, Math.Min(size, 65536), "<gameVersion>"u8); if (a >= 0) { a += 13; long b = Find(text, a, Math.Min(size, a + 200), "</gameVersion>"u8); if (b > a) version = Encoding.UTF8.GetString(text + a, (int)(b - a)); } }
                // lists of other mods with an entry for every tile
                var cw = Stopwatch.StartNew(); var cells = new List<SaveCells.Cut>(); { long g = 0; foreach (var l in lists) { SaveCells.Search(text, g, l.from, cells); g = l.to; } SaveCells.Search(text, g, size, cells); } SaveCells.cutMs += cw.Elapsed.TotalMilliseconds;
                LookAtClasses(); if (!plantOk && !dirtOk && cells.Count == 0) { why = FirstOf(notPlant, notDirt); given++; return null; } if (!plantOk || !dirtOk) why = "the game builds " + (plantOk ? "dirt" : dirtOk ? "plants" : "plants and dirt") + ": " + FirstOf(notPlant, notDirt); LookAtKinds(); RuntimeHelpers.RunClassConstructor(typeof(Plant).TypeHandle); RuntimeHelpers.RunClassConstructor(typeof(Filth).TypeHandle); RuntimeHelpers.RunClassConstructor(typeof(IntVec3).TypeHandle); RuntimeHelpers.RunClassConstructor(typeof(Rot4).TypeHandle);

                // cut at the start of a thing, about 2 MB each
                var work = new List<(Things l, int i, long a, long b)>(); const long Cut = 2 << 20;
                foreach (var l in lists)
                {
                    var at = new List<long>(); long first = Find(text, l.from, l.to, ThingStart); if (first < 0 || first > l.from + 1) { why = "the list of things doesn't start with a thing"; given++; return null; } at.Add(first); for (long q = l.from + Cut; q < l.to; q += Cut) { long c = Find(text, q, l.to, ThingStart); if (c < 0) break; if (c > at[at.Count - 1]) at.Add(c); q = Math.Max(q, c); }
                    l.pieces = new Piece[at.Count]; for (int i = 0; i < at.Count; i++) work.Add((l, i, at[i], i + 1 < at.Count ? at[i + 1] : l.to - 1));
                }
                // everything outside the lists, with a marker inside each list; and all the pieces: at the same time
                var rest = new List<(long, long, byte[])>(); long from = 0; foreach (var (a, b, w) in lists.Select((l, i) => (l.from, l.to, Encoding.UTF8.GetBytes("<" + Marker + ">" + i + "</" + Marker + ">"))).Concat(cells.Select((c, i) => (c.from, c.to, SaveCells.Instead(c, i)))).OrderBy(x => x.Item1)) { rest.Add((from, a, w)); from = b; } rest.Add((from, size, Array.Empty<byte>())); XmlDocument main = null; byte* t = text; string bad2 = null; var gate = new object();
                WorkScheduler.For(work.Count + 1, 1, (a, b) =>
                {
                    for (int k = a; k < b; k++)
                    {
                        if (k == 0) { main = Nodes(new Rest(t, rest)); continue; }
                        var (l, i, x, y) = work[k - 1]; string s = Do(t, x, y, out var piece); if (s != null) { lock (gate) bad2 ??= s; return; } l.pieces[i] = piece; if (piece.raw.Count > 0) { piece.doc = Nodes(new Parts(t, piece.raw, "<things>"u8.ToArray(), "\n</things>"u8.ToArray())); if (piece.doc.DocumentElement.ChildNodes.Count != piece.raw.Count) lock (gate) bad2 ??= "a thing's text isn't one thing"; }
                    }
                });
                if (bad2 != null) { why = bad2; given++; return null; }
                // the marked lists are where the game looks for them
                var open = new Open { loader = loader }; int found = 0; var root = main.DocumentElement; var maps = root?.Name == "savegame" ? root["game"]?["maps"] : null; if (maps != null) foreach (XmlNode m in maps.ChildNodes) { var n = m["things"]; if (n != null && n.ChildNodes.Count == 1 && n.FirstChild.Name == Marker) { if (int.Parse(n.FirstChild.InnerText, CultureInfo.InvariantCulture) != found || found >= lists.Count) { found = -1; break; } open.lists[n] = lists[found++]; } }
                if (found != lists.Count) { why = "the lists of things aren't where they belong"; given++; return null; }
                if (!SaveCells.Found(maps, cells)) { why = "a list with an entry for every tile isn't where it belongs"; given++; return null; }
                cutMs += sw.Elapsed.TotalMilliseconds; files++; now = open; waiting = null; return root;
            }
            finally { if (text != null) NativeMemory.Free(text); }
        }
        const string Marker = "plaidthings";
        // the text outside the lists; between two parts goes the marker with the list's number
        sealed class Rest : Stream
        {
            readonly Parts[] parts; int at; public Rest(byte* t, List<(long a, long b, byte[] then)> l) { parts = l.Select(x => new Parts(t, new List<(long, long)> { (x.a, x.b) }, Array.Empty<byte>(), x.then)).ToArray(); }
            public override int Read(byte[] b, int o, int c) => Read(new Span<byte>(b, o, c));
            public override int Read(Span<byte> to) { int d = 0; while (d < to.Length && at < parts.Length) { int n = parts[at].Read(to.Slice(d)); if (n == 0) at++; d += n; } return d; }
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false; public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
        }

        // ---------------- one piece ----------------
        // text[a] is the line break in front of the first thing, text[b] the one in front of the next piece (or of the list's end)
        static string Do(byte* text, long a, long b, out Piece piece)
        {
            var r = piece = new Piece { all = new Thing[(b - a) / 330 + 8] }; long p = a;
            while (p < b)
            {
                byte* q = text + p, end = text + b; if (!Starts(q, end, ThingStart)) { if (*q == (byte)'\r' && p + 1 == b) break; return "something other than a thing in the list of things"; }
                if (r.n == r.all.Length) Array.Resize(ref r.all, r.n * 3 / 2 + 8);
                var t = Plain(q + ThingStart.Length, end, out byte* next);
                if (t != null) { r.all[r.n++] = t; if (t is Plant) r.plants++; else r.dirt++; p = next - text; continue; }
                // the game builds this one. It ends at the closing tag on its own line, or on the same line
                long line = Find(text, p + 1, b, "\n"u8); if (line < 0) line = b; long last = line - 1; if (last > p && text[last] == (byte)'\r') last--; long stop;
                if (text[last] == (byte)'>' && text[last - 1] == (byte)'/') stop = last + 1; else if (last - p > 8 && Starts(text + last - 7, end, "</thing>"u8)) stop = last + 1; else { long c = Find(text, p + 1, b, ThingEnd); if (c < 0) return "a thing without an end"; stop = c + ThingEnd.Length; }
                r.raw.Add((p, stop)); r.n++; p = stop; if (p < b && text[p] == (byte)'\r') p++;
            }
            return null;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static bool Starts(byte* p, byte* end, ReadOnlySpan<byte> s) => end - p >= s.Length && new ReadOnlySpan<byte>(p, s.Length).SequenceEqual(s);

        const int Def = 1, Id = 2, MapNr = 4, Pos = 8, Rot = 16, Health = 32, Quest = 64, Spawned = 128, Despawned = 256, Revealed = 512, Look = 1024, TickD = 2048, Growth = 4096, Age = 8192, Unlit = 16384, Leafless = 32768, Sown = 65536, Grow = 1 << 17, Thick = 1 << 18, Gone = 1 << 19;
        // p is behind "<thing". Builds the plant or dirt if it is written in the plain way; otherwise null.
        static Thing Plain(byte* p, byte* end, out byte* next)
        {
            next = null; bool dirt; if (Starts(p, end, " Class=\"Plant\">"u8)) { if (!plantOk) return null; dirt = false; } else if (Starts(p, end, " Class=\"Filth\">"u8)) { if (!dirtOk) return null; dirt = true; } else return null; p += 15;
            ThingDef def = null; byte flags = 0; int seen = 0, id = 0, health = -1, spawned = -1, despawned = 0, look = 0, tickD = 0, age = 0, unlit = 0, leafless = -99999, grow = 0, thick = 1, gone = 0; float growth = 0f; bool revealed = false, sown = false; IntVec3 pos = IntVec3.Invalid; int rot = -1;
            while (true)
            {
                if (p < end && *p == (byte)'\r') p++; if (end - p < 14 || *p != (byte)'\n' || *(uint*)(p + 1) != 0x09090909 || p[5] != 9) return null;
                if (p[6] != 9) { if (!Starts(p + 6, end, "</thing>"u8)) return null; p += 14; break; }   // the end
                p += 7; if (*p != (byte)'<') return null; byte* tag = ++p; while (p < end && *p != (byte)'>' && *p != (byte)' ') p++; if (p >= end) return null; int tn = (int)(p - tag);
                if (*p == (byte)' ') { if (tn != 9 || !Starts(tag, end, "questTags IsNull=\"True\" />"u8) || (seen & Quest) != 0) return null; seen |= Quest; p = tag + 26; continue; }
                byte* v = ++p; while (p < end && *p != (byte)'<') { if (*p < 32 || *p == (byte)'&' || *p > 126) return null; p++; } int vn = (int)(p - v); if (vn == 0 || end - p < tn + 3 || p[1] != (byte)'/' || p[2 + tn] != (byte)'>' || !new ReadOnlySpan<byte>(tag, tn).SequenceEqual(new ReadOnlySpan<byte>(p + 2, tn))) return null; p += tn + 3;
                int bit; bool ok; int x;
                switch (tn << 8 | *tag)
                {
                    case 3 << 8 | 'd': if (!Starts(tag, end, "def"u8)) return null; bit = Def; def = Kind(v, vn, out flags); ok = def != null && (flags & IsDirt) != 0 == dirt; break;
                    case 2 << 8 | 'i': if (tag[1] != (byte)'d') return null; bit = Id; ok = Digits(v, vn, out id); break;
                    case 3 << 8 | 'm': if (!Starts(tag, end, "map"u8)) return null; bit = MapNr; ok = Number(v, vn, out x) && x >= -1 && x <= 127; break;
                    case 3 << 8 | 'p': if (!Starts(tag, end, "pos"u8)) return null; bit = Pos; ok = Cell(v, vn, out pos); break;
                    case 3 << 8 | 'r': if (!Starts(tag, end, "rot"u8)) return null; bit = Rot; ok = vn == 1 && *v >= (byte)'0' && *v <= (byte)'3'; rot = *v - '0'; break;
                    case 3 << 8 | 'a': if (dirt || !Starts(tag, end, "age"u8)) return null; bit = Age; ok = Number(v, vn, out age); break;
                    case 4 << 8 | 's': if (dirt || !Starts(tag, end, "sown"u8)) return null; bit = Sown; ok = Bool(v, vn, out sown); break;
                    case 6 << 8 | 'h': if (!Starts(tag, end, "health"u8)) return null; bit = Health; ok = Number(v, vn, out health); break;
                    case 6 << 8 | 'g': if (dirt || !Starts(tag, end, "growth"u8)) return null; bit = Growth; ok = Real(v, vn, out growth); break;
                    case 8 << 8 | 'g': if (!dirt || !Starts(tag, end, "growTick"u8)) return null; bit = Grow; ok = Number(v, vn, out grow); break;
                    case 9 << 8 | 't': if (Starts(tag, end, "tickDelta"u8)) { bit = TickD; ok = Number(v, vn, out tickD); } else if (dirt && Starts(tag, end, "thickness"u8)) { bit = Thick; ok = Number(v, vn, out thick); } else return null; break;
                    case 10 << 8 | 'u': if (dirt || !Starts(tag, end, "unlitTicks"u8)) return null; bit = Unlit; ok = Number(v, vn, out unlit); break;
                    case 11 << 8 | 's': if (!Starts(tag, end, "spawnedTick"u8)) return null; bit = Spawned; ok = Number(v, vn, out spawned); break;
                    case 12 << 8 | 'b': if (!Starts(tag, end, "beenRevealed"u8)) return null; bit = Revealed; ok = Bool(v, vn, out revealed); break;
                    case 13 << 8 | 'd': if (!Starts(tag, end, "despawnedTick"u8)) return null; bit = Despawned; ok = Number(v, vn, out despawned); break;
                    case 16 << 8 | 'm': if (dirt || !Starts(tag, end, "madeLeaflessTick"u8)) return null; bit = Leafless; ok = Number(v, vn, out leafless); break;
                    case 19 << 8 | 'd': if (!dirt || !Starts(tag, end, "disappearAfterTicks"u8)) return null; bit = Gone; ok = Number(v, vn, out gone); break;
                    case 20 << 8 | 'o': if (!Starts(tag, end, "overrideGraphicIndex"u8)) return null; bit = Look; ok = Number(v, vn, out look); break;
                    default: return null;
                }
                if (!ok || (seen & bit) != 0) return null; seen |= bit;
            }
            if ((seen & (Def | Id)) != (Def | Id)) return null; if (p < end && *p == (byte)'\r') p++; if (p < end && *p != (byte)'\n') return null;
            // what the game's own code leaves in a thing it has just read (Thing, ThingWithComps, Plant and Filth.ExposeData)
            Thing t; if (dirt) { var f = new Filth(); f.growTick = grow; f.thickness = thick; f.disappearAfterTicks = gone; f.drawInstances = null; f.sources = null; t = f; } else { var g = new Plant(); g.growthInt = growth; g.ageInt = age; g.unlitTicks = unlit; g.madeLeaflessTick = leafless; g.sown = sown; t = g; }
            t.def = def; t.tickDelta = tickD; t.thingIDNumber = id; t.mapIndexOrState = -1; t.positionInt = pos; t.rotationInt = rot >= 0 ? new Rot4((byte)rot) : Rot4.North; t.debugRotLocked = false; if ((flags & HasHealth) != 0) t.hitPointsInt = health;
            t.stuffInt = null; t.factionInt = null; t.questTags = null; t.overrideGraphicIndex = (seen & Look) != 0 ? look : (int?)null; t.spawnedTick = spawned; t.despawnedTick = despawned; t.beenRevealed = revealed; next = p; return t;
        }
        // whole numbers as the game writes them: no plus sign, no spaces, at most nine digits
        static bool Number(byte* v, int n, out int r) { r = 0; bool neg = *v == (byte)'-'; if (neg) { v++; n--; } if (n < 1 || n > 9 || n > 1 && *v == (byte)'0') return false; int x = 0; for (int i = 0; i < n; i++) { uint d = (uint)(v[i] - '0'); if (d > 9) return false; x = x * 10 + (int)d; } r = neg ? -x : x; return !(neg && x == 0); }
        // the digits at the end of an ID
        static bool Digits(byte* v, int n, out int r) { r = 0; int s = n; while (s > 0 && (uint)(v[s - 1] - '0') <= 9) s--; if (n - s < 1 || n - s > 9) return false; for (int i = s; i < n; i++) r = r * 10 + (v[i] - '0'); return true; }
        static bool Bool(byte* v, int n, out bool r) { r = n == 4; return n == 4 && *(uint*)v == 0x65757254 || n == 5 && *(uint*)v == 0x736C6146 && v[4] == (byte)'e'; }
        static bool Cell(byte* v, int n, out IntVec3 c)
        {
            c = IntVec3.Invalid; if (n < 9 || *v != (byte)'(' || v[n - 1] != (byte)')') return false; byte* e = v + n - 1; v++; int* q = stackalloc int[3];
            for (int k = 0; k < 3; k++) { byte* s = v; while (v < e && *v != (byte)',') v++; if (!Number(s, (int)(v - s), out q[k])) return false; if (k < 2) { if (v >= e || v[0] != (byte)',' || v[1] != (byte)' ') return false; v += 2; } } if (v != e) return false; c = new IntVec3(q[0], q[1], q[2]); return true;
        }
        // the same call as the game's (float.Parse with the invariant culture), on the characters as they stand
        static bool Real(byte* v, int n, out float r) { r = 0; if (n > 24) return false; char* c = stackalloc char[24]; for (int i = 0; i < n; i++) { byte b = v[i]; if (!((uint)(b - '0') <= 9 || b == (byte)'.' || b == (byte)'-' || b == (byte)'E' || b == (byte)'+')) return false; c[i] = (char)b; } return float.TryParse(new ReadOnlySpan<char>(c, n), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out r); }

        // ---------------- handing the list over ----------------
        // stands where Map.ExposeData asks for its things
        public static void ListOfThings(ref List<Thing> list, string label, LookMode mode, object[] args) { var from = MapTimes.Mark(); try { TheList(ref list, label, mode, args); } finally { if (Scribe.mode == LoadSaveMode.LoadingVars) MapTimes.Since("the things built", from); } }
        static void TheList(ref List<Thing> list, string label, LookMode mode, object[] args)
        {
            var o = now; Things l = null; if (o != null && Scribe.mode == LoadSaveMode.LoadingVars && ReferenceEquals(o.loader, Scribe.loader)) { var n = Scribe.loader.curXmlParent?[label]; if (n != null) o.lists.TryGetValue(n, out l); }
            if (l == null) { Scribe_Collections.Look(ref list, label, mode, args); return; }
            if (!Scribe.EnterNode(label)) throw new InvalidOperationException("the list of things can't be entered");
            try
            {
                var sw = Stopwatch.StartNew(); list = new List<Thing>(l.Count); var w = waiting ??= new List<(Thing, int)>(l.Count); var refs = Scribe.loader.crossRefs.crossReferencingExposables;
                foreach (var p in l.pieces)
                {
                    var node = p.doc?.DocumentElement.FirstChild;
                    for (int i = 0; i < p.n; i++)
                    {
                        var t = p.all[i]; if (t != null) { w.Add((t, refs.Count)); list.Add(t); continue; }
                        t = ScribeExtractor.SaveableFromNode<Thing>(node, args); node = node.NextSibling; list.Add(t); leftToGame++;
                    }
                    madeHere += p.plants + p.dirt; plants += p.plants; dirt += p.dirt; p.all = null; p.doc = null;
                }
                gameMs += sw.Elapsed.TotalMilliseconds; o.lists.Remove(o.lists.First(x => ReferenceEquals(x.Value, l)).Key); if (o.lists.Count == 0) now = null;
            }
            finally { Scribe.ExitNode(); }
        }
        // ---------------- linking ----------------
        // The game writes every loaded thing down under its ID, and then asks each one for what it refers to. A plant or
        // dirt built here refers to nothing, so it is only written down when something else asks for its ID (a job, a
        // reservation, a quest) or when its ID is used twice; then it stands in the game's list where it would have stood.
        static void BeforeLinks(CrossRefHandler __instance)
        {
            var w = waiting; waiting = null; if (w == null || w.Count == 0) return;
            var asked = new HashSet<int>(); void Ask(string s) { if (s != null && s.Length > 6 && ThingIdFast.TryRead(s, out int n)) asked.Add(n); }
            foreach (var r in __instance.loadIDs.idsRead) Ask(r.Value.targetLoadID); foreach (var r in __instance.loadIDs.idListsRead) if (r.Value.targetLoadIDs != null) foreach (var s in r.Value.targetLoadIDs) Ask(s);
            int top = 0; foreach (var (t, _) in w) if (t.thingIDNumber > top) top = t.thingIDNumber; var refs = __instance.crossReferencingExposables; var twice = new Twice(top, w.Count + refs.Count);
            foreach (var (t, _) in w) twice.Note(t.thingIDNumber); foreach (var e in refs) if (e is Thing t) twice.Note(t.thingIDNumber); twice.Ready();
            var put = new List<(Thing t, int at)>(); foreach (var (t, at) in w) { int n = t.thingIDNumber; bool dup = twice.Has(n); if (!dup && !asked.Contains(n)) continue; if (dup) sameId++; else linked++; put.Add((t, at)); }
            if (put.Count == 0) return; var all = new List<IExposable>(refs.Count + put.Count); int k = 0;
            for (int i = 0; i <= refs.Count; i++) { while (k < put.Count && put[k].at == i) all.Add(put[k++].t); if (i < refs.Count) all.Add(refs[i]); }
            if (k != put.Count) throw new InvalidOperationException("a linked thing has no place"); refs.Clear(); refs.AddRange(all);
        }

        // Which numbers come up more than once? Two bits for each number up to the largest one, or, when there are few things with very large numbers, the numbers themselves in order.
        internal sealed class Twice
        {
            readonly int top; readonly ulong[] one, two; readonly List<int> all; readonly HashSet<int> dup; public bool Listed => all != null;
            public Twice(int top, int things) { this.top = top; if (top / 4L > 16 << 20 && top / 4L > things * 8L) { all = new List<int>(things); dup = new HashSet<int>(); } else { one = new ulong[(top >> 6) + 1]; two = new ulong[(top >> 6) + 1]; } }
            public void Note(int n) { if ((uint)n > (uint)top) return; if (all != null) { all.Add(n); return; } ulong b = 1UL << n; ref ulong x = ref one[n >> 6]; if ((x & b) != 0) two[n >> 6] |= b; x |= b; }
            public void Ready() { if (all == null) return; all.Sort(); for (int i = 1; i < all.Count; i++) if (all[i] == all[i - 1]) dup.Add(all[i]); all.Clear(); all.TrimExcess(); }
            public bool Has(int n) => all != null ? dup.Contains(n) : (uint)n <= (uint)top && (two[n >> 6] >> n & 1) != 0;
        }

        // ---------------- hooks ----------------
        [HarmonyPatch(typeof(ScribeLoader), nameof(ScribeLoader.InitLoading))]
        static class Patch_Open
        {
            static bool Prepare() => PlaidMod.Settings.speedLoadPieces;
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(ScribeLoader __instance, string __0)
            {
                Forget(); if (!Ready || !Together.In(typeof(SaveText)) || !LoadWork.Has(LoadWork.Reading) || DebugViewSettings.logMapLoad || Scribe.mode != LoadSaveMode.Inactive || !ReferenceEquals(__instance, Scribe.loader) || __instance.curParent != null || __instance.curPathRelToParent != null) return true;
                try { var e = Read(__0, __instance); if (e == null) return true; __instance.curXmlParent = e; Scribe.mode = LoadSaveMode.LoadingVars; return false; }
                catch (Exception e) { Forget(); given++; why = (e.InnerException ?? e).Message; return true; }   // the game's own reader says what is wrong with the file
            }
        }
        [HarmonyPatch(typeof(Map), nameof(Map.ExposeData))]
        static class Patch_List
        {
            static bool Prepare() => PlaidMod.Settings.speedLoadPieces;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); int hit = 0, at = -1; for (int i = 5; i < l.Count; i++) if (l[i].operand is MethodInfo m && m.DeclaringType == typeof(Scribe_Collections) && m.Name == "Look" && m.GetParameters().Length == 4 && m.IsGenericMethod && m.GetGenericArguments()[0] == typeof(Thing))
                    { for (int k = i - 1; k >= i - 6 && k >= 0; k--) if (l[k].opcode == OpCodes.Ldstr) { if ((string)l[k].operand == "things") { hit++; at = i; } break; } }
                Ready = hit == 1; if (Ready) l[at] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SaveText), nameof(ListOfThings))) { labels = l[at].labels, blocks = l[at].blocks }; else Log.Warning("[Gone to Plaid] Saves are read the game's way: Map.ExposeData looks different (" + hit + " lists of things).");
                return l;
            }
        }
        [HarmonyPatch(typeof(CrossRefHandler), nameof(CrossRefHandler.ResolveAllCrossReferences))]
        static class Patch_Links { static bool Prepare() => PlaidMod.Settings.speedLoadPieces; [HarmonyPriority(Priority.First)] static void Prefix(CrossRefHandler __instance) => BeforeLinks(__instance); }
        [HarmonyPatch(typeof(ScribeLoader), nameof(ScribeLoader.ForceStop))]
        static class Patch_Stop { static bool Prepare() => PlaidMod.Settings.speedLoadPieces; static void Postfix() => Forget(); }
        // for the tests: every thing of every list, built here or as the node the game will build it from
        internal static IEnumerable<List<(Thing, XmlNode)>> TestLists(XmlElement root) { foreach (var l in now.lists.Values.ToList()) { var r = new List<(Thing, XmlNode)>(); foreach (var p in l.pieces) { var node = p.doc?.DocumentElement.FirstChild; for (int i = 0; i < p.n; i++) if (p.all[i] != null) r.Add((p.all[i], null)); else { r.Add((null, node)); node = node.NextSibling; } madeHere += p.plants + p.dirt; plants += p.plants; dirt += p.dirt; leftToGame += p.raw.Count; } yield return r; } }
        public static void Forget() { now = null; waiting = null; SaveCells.Forget(); }
    }
}
