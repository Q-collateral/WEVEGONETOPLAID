using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // The things of a map in a save. Nine out of ten are plants and dirt, and each of them is the same dozen lines of text with other numbers. The game writes them
    // one at a time, every number through several functions and a piece of text of its own.
    // Here the plain ones (a plant or dirt without parts, owner, quest or drawing of its own) are written straight as text by all cores, a few thousand at a time;
    // everything else is written by the game's own code, and the two are put together in the order of the game's list. The file is the same, letter for letter:
    // the first plain thing of every map is written by the game and compared with the text made here, and if a letter differs the game writes all of them.
    public static unsafe class SaveThings
    {
        public static bool Off, Verify; public static long plants, dirt, byGame, maps, compared, wrong; public static double lastTextMs, lastJoinMs; public static string why = "", firstWrong = "";
        public static void Zero() { plants = dirt = byGame = maps = compared = wrong = 0; lastTextMs = lastJoinMs = 0; why = firstWrong = ""; }
        const int Unit = 4096, Window = 64;

        // a piece of text outside the game's own memory, given back when the last one who uses it is done
        internal sealed class Text
        {
            public byte* p; public int n; int size, uses = 1; public static int Alive; public Text(int s) { p = (byte*)NativeMemory.Alloc((nuint)s); size = s; Interlocked.Increment(ref Alive); }      // Alive: how many pieces nobody has given back yet (0 after every save)
            public void Room(int more) { if (n + more <= size) return; size = Math.Max(size * 2, n + more); p = (byte*)NativeMemory.Realloc(p, (nuint)size); }
            public void Use() => Interlocked.Increment(ref uses); public void Done() { if (Interlocked.Decrement(ref uses) == 0) { NativeMemory.Free(p); p = null; Interlocked.Decrement(ref Alive); } }
            public void Put(byte[] b) { b.AsSpan().CopyTo(new Span<byte>(p + n, b.Length)); n += b.Length; }
            public void Int(int v) { if (v < 0) { if (v == int.MinValue) { Put(least); return; } p[n++] = (byte)'-'; v = -v; } int d = 1; for (int t = v; t >= 10; t /= 10) d++; for (int i = n + d - 1; i >= n; i--) { p[i] = (byte)('0' + v % 10); v /= 10; } n += d; }
            public void Float(float v) { v.TryFormat(new Span<byte>(p + n, 64), out int k, "G9", CultureInfo.InvariantCulture); n += k; }
            static readonly byte[] least = B("-2147483648");
        }
        static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

        // ---------------- which things are plain ----------------
        sealed class Kind { public bool dirt, health; public string name; public byte[] head, id; }
        static Kind[] kinds; static Map[] done = Array.Empty<Map>();
        static bool Word(string s) { if (string.IsNullOrEmpty(s) || s.Length > 200) return false; foreach (char c in s) if (c >= 128 || !char.IsLetterOrDigit(c) && c != '_' && c != '-' && c != '.') return false; return true; }
        static void LookAtKinds()
        {
            var all = DefDatabase<ThingDef>.AllDefsListForReading; var k = new Kind[all.Count == 0 ? 1 : all.Max(d => d.index) + 1]; foreach (var d in all)
            {
                bool plant = d.thingClass == typeof(Plant); if (!plant && d.thingClass != typeof(Filth) || !d.isSaveable || d.saveCompressible || !d.HasThingIDNumber || !Word(d.defName) || d.stackLimit > 1 || d.tradeability != Tradeability.None && d.category == ThingCategory.Item) continue;
                k[d.index] = new Kind { dirt = !plant, health = d.useHitPoints, name = d.defName };
            }
            kinds = k;
        }
        static Kind Plain(Thing t)
        {
            int i = t.def.index; var ks = kinds; if ((uint)i >= (uint)ks.Length) return null; var k = ks[i]; if (k == null || t.stuffInt != null || t.factionInt != null || t.questTags != null || t.overrideGraphicIndex.HasValue || t.mapIndexOrState < -1) return null;
            if (k.dirt) { if (t.GetType() != typeof(Filth)) return null; var f = (Filth)t; return f.drawInstances == null && f.sources == null ? k : null; } if (t.GetType() != typeof(Plant)) return null; var c = ((Plant)t).comps; return c == null || c.Count == 0 ? k : null;
        }

        // ---------------- the text of one ----------------
        static byte[] idEnd, map, mapEnd, pos, comma, posEnd, rot, rotEnd, locked, health, healthEnd, quest, spawned, spawnedEnd, gone, goneEnd, revealed, delta, deltaEnd, growth, growthEnd, age, ageEnd, unlit, unlitEnd, leafless, leaflessEnd, sown, growTick, growTickEnd, thick, thickEnd, vanish, vanishEnd, end;
        static void Words(string line)
        {
            string l = line + "\t"; byte[] O(string n) => B(l + "<" + n + ">"); byte[] E(string n) => B("</" + n + ">"); idEnd = E("id"); map = O("map"); mapEnd = E("map"); pos = B(l + "<pos>("); comma = B(", "); posEnd = B(")</pos>"); rot = O("rot"); rotEnd = E("rot"); locked = B(l + "<debugRotLocked>True</debugRotLocked>"); health = O("health"); healthEnd = E("health"); quest = B(l + "<questTags IsNull=\"True\" />"); spawned = O("spawnedTick"); spawnedEnd = E("spawnedTick"); gone = O("despawnedTick"); goneEnd = E("despawnedTick"); revealed = B(l + "<beenRevealed>True</beenRevealed>"); delta = O("tickDelta"); deltaEnd = E("tickDelta");
            growth = O("growth"); growthEnd = E("growth"); age = O("age"); ageEnd = E("age"); unlit = O("unlitTicks"); unlitEnd = E("unlitTicks"); leafless = O("madeLeaflessTick"); leaflessEnd = E("madeLeaflessTick"); sown = B(l + "<sown>True</sown>"); growTick = O("growTick"); growTickEnd = E("growTick"); thick = O("thickness"); thickEnd = E("thickness"); vanish = O("disappearAfterTicks"); vanishEnd = E("disappearAfterTicks"); end = B(line + "</thing>");
            foreach (var k in kinds) if (k != null) { k.head = B(line + "<thing Class=\"" + (k.dirt ? "Filth" : "Plant") + "\">" + l + "<def>" + k.name + "</def>"); k.id = B(l + "<id>" + k.name); }
        }
        // Thing.ExposeData, then Plant's or Filth's; what has its usual value isn't written
        static void Write(Text o, Thing t, Kind k)
        {
            o.Room(3072); o.Put(k.head); if (t.tickDelta != 0) { o.Put(delta); o.Int(t.tickDelta); o.Put(deltaEnd); } o.Put(k.id); o.Int(t.thingIDNumber); o.Put(idEnd); if (t.mapIndexOrState != -1) { o.Put(map); o.Int(t.mapIndexOrState); o.Put(mapEnd); }
            var p = t.positionInt; if (p != IntVec3.Invalid) { o.Put(pos); o.Int(p.x); o.Put(comma); o.Int(p.y); o.Put(comma); o.Int(p.z); o.Put(posEnd); } int r = t.rotationInt.rotInt; if (r != 0) { o.Put(rot); o.Int(r); o.Put(rotEnd); } if (t.debugRotLocked) o.Put(locked); if (k.health && t.hitPointsInt != -1) { o.Put(health); o.Int(t.hitPointsInt); o.Put(healthEnd); }
            o.Put(quest); if (t.spawnedTick != -1) { o.Put(spawned); o.Int(t.spawnedTick); o.Put(spawnedEnd); } if (t.despawnedTick != 0) { o.Put(gone); o.Int(t.despawnedTick); o.Put(goneEnd); } if (t.beenRevealed) o.Put(revealed);
            if (k.dirt) { var f = (Filth)t; if (f.growTick != 0) { o.Put(growTick); o.Int(f.growTick); o.Put(growTickEnd); } if (f.thickness != 1) { o.Put(thick); o.Int(f.thickness); o.Put(thickEnd); } if (f.disappearAfterTicks != 0) { o.Put(vanish); o.Int(f.disappearAfterTicks); o.Put(vanishEnd); } }
            else { var a = (Plant)t; if (a.growthInt != 0f) { o.Put(growth); o.Float(a.growthInt); o.Put(growthEnd); } if (a.ageInt != 0) { o.Put(age); o.Int(a.ageInt); o.Put(ageEnd); } if (a.unlitTicks != 0) { o.Put(unlit); o.Int(a.unlitTicks); o.Put(unlitEnd); } if (a.madeLeaflessTick != -99999) { o.Put(leafless); o.Int(a.madeLeaflessTick); o.Put(leaflessEnd); } if (a.sown) o.Put(sown); }
            o.Put(end);
        }

        // ---------------- may it be done here? ----------------
        internal static readonly (Type type, string name, ulong shape)[] known = { (typeof(Thing), "ExposeData", 0x13a4a00973d45c53), (typeof(ThingWithComps), "ExposeData", 0x742c3aa2df5122f4), (typeof(Plant), "ExposeData", 0x7164220a9989a835), (typeof(Filth), "ExposeData", 0x5ecd1878d478127e) };
        static bool looked, sameGame, sameNumbers; static string LookOnce()
        {
            if (!looked)
            {
                looked = true; sameGame = known.All(k => PawnTick.Shape(AccessTools.DeclaredMethod(k.type, k.name)) == k.shape); var r = new System.Random(5); var t = new Text(4096); sameNumbers = true; for (int i = 0; i < 3000 && sameNumbers; i++) { float v = i < 1000 ? (float)r.NextDouble() : i < 2000 ? BitConverter.Int32BitsToSingle(r.Next(int.MinValue, int.MaxValue)) : r.Next(100) / 100f; t.n = 0; t.Float(v); sameNumbers = new Span<byte>(t.p, t.n).SequenceEqual(B(v.ToString("G9"))); } t.Done();
            }
            if (!sameGame) return "the game writes its things differently in this version"; if (!sameNumbers || 1.5f.ToString() != "1.5" || (-1234567).ToString() != "-1234567") return "numbers are written differently here";
            foreach (var (t, n) in new[] { (typeof(Thing), "ExposeData"), (typeof(ThingWithComps), "ExposeData"), (typeof(Plant), "ExposeData"), (typeof(Filth), "ExposeData"), (typeof(Thing), "get_ThingID"), (typeof(BackCompatibility), "PostExposeData"), (typeof(ScribeSaver), "WriteElement"), (typeof(ScribeSaver), "WriteAttribute"), (typeof(ScribeSaver), "EnterNode"), (typeof(ScribeSaver), "ExitNode"), (typeof(GenTypes), "GetTypeNameWithoutIgnoredNamespaces"), (typeof(DebugLoadIDsSavingErrorsChecker), "RegisterDeepSaved"), (typeof(CompressibilityDeciderUtility), "IsSaveCompressible") }) { var m = AccessTools.Method(t, n); if (m == null || Optimizations.OthersPatch(m, ModCompat.For.Saving)) return t.Name + "." + n + " is changed by another mod"; }
            return "";
        }

        // ---------------- a whole map ----------------
        static HashSet<string> used;
        static bool Wanted(Thing t) => t.def.isSaveable && !t.IsSaveCompressible();
        // the game's loop over the things of a map, for one of them
        static void One(Thing t, bool ids)
        {
            try { if (!Wanted(t)) return; if (ids) { if (used.Contains(t.ThingID)) Log.Error("Saving Thing with already-used ID " + t.ThingID); else used.Add(t.ThingID); } var x = t; Scribe_Deep.Look(ref x, "thing"); byGame++; } catch (OutOfMemoryException) { throw; } catch (Exception e) { Log.Error($"Exception saving {t}: {e}"); }
        }
        sealed class Piece { public bool given; public Text text; public readonly List<(int at, int index)> others = new List<(int, int)>(); public int plants, dirt; }
        static readonly List<Thing> nothing = new List<Thing>();

        // called where the game asks for the list of the map's things: writes all of them and gives back an empty list; or leaves them to the game's loop
        static List<Thing> Things(ListerThings lister, Map m)
        {
            var all = lister.AllThings; var s = SaveBehind.Stream; if (Off || s == null || !PlaidMod.Settings.speedSaveBehind || !Optimizations.Applied || Scribe.mode != LoadSaveMode.Saving || Scribe.saver.savingForDebug || Scribe.saver.writer == null || all.Count < 2000 || Environment.CurrentManagedThreadId != SpeedCaches.mainThread) return all;
            try { why = LookOnce(); if (why != "") return all; LookAtKinds(); } catch (Exception e) { why = e.Message; return all; } var w = Scribe.saver.writer; int n = all.Count, i = 0; used = new HashSet<string>(); nothing.Clear(); maps++;
            // the game writes the first ones, up to the first plain one, which shows how the lines begin here and is compared
            bool same = false; long before = byGame; for (; i < n; i++)
            {
                var t = all[i]; var k = Plain(t); if (k == null || byGame == before) { One(t, true); continue; }   /* (not the very first: in front of it the list's own tag is still open) */ w.Flush(); s.Room(1 << 15); int mark = s.Mark; One(t, true); w.Flush(); i++; var got = s.Since(mark); int a = got.IndexOf((byte)'<'); if (a < 1 || got.Slice(0, a).IndexOfAnyExcept((byte)'\r', (byte)'\n', (byte)'\t') >= 0) { why = "a thing doesn't begin on a line of its own"; break; }
                Words(Encoding.UTF8.GetString(got.Slice(0, a))); var o = new Text(4096); try { Write(o, t, k); same = got.SequenceEqual(new ReadOnlySpan<byte>(o.p, o.n)); if (!same) why = "the text came out different: " + Encoding.UTF8.GetString(o.p, o.n) + " / " + Encoding.UTF8.GetString(got); } finally { o.Done(); } break;
            }
            if (same && !Numbers(all)) { same = false; why = "a number is used twice"; } if (!same) { if (why != "") Log.Warning("[Gone to Plaid] Saving: the things of this map are written by the game (" + why + ")."); for (; i < n; i++) One(all[i], true); used = null; return nothing; }
            var clock = new Stopwatch(); var join = new Stopwatch(); double text = 0; try
            {
                for (int from = i; from < n; from += Unit * Window)
                {
                    int to = Math.Min(n, from + Unit * Window), count = (to - from + Unit - 1) / Unit, start = from; var pieces = new Piece[count]; clock.Restart(); try
                    {
                    WorkScheduler.For(count, 1, (a, b) => { for (int c = a; c < b; c++) pieces[c] = Make(all, start + c * Unit, Math.Min(to, start + (c + 1) * Unit)); }); text += clock.Elapsed.TotalMilliseconds; join.Start();
                    for (int c = 0; c < count; c++)
                    {
                        var p = pieces[c]; int at = 0; foreach (var (x, j) in p.others) { var t = all[j]; try { if (!Wanted(t)) continue; } catch (Exception e) { Log.Error($"Exception saving {t}: {e}"); continue; } if (x > at) { w.Flush(); s.Put(p.text, at, x - at); at = x; } One(t, !t.def.HasThingIDNumber); }
                        if (p.text.n > at) { w.Flush(); s.Put(p.text, at, p.text.n - at); } p.given = true; p.text.Done(); plants += p.plants; dirt += p.dirt; if (Verify) Check(all, start + c * Unit, Math.Min(to, start + (c + 1) * Unit));
                    }
                    join.Stop();
                    }
                    finally { foreach (var p in pieces) if (p != null && !p.given) { p.given = true; p.text.Done(); } }      // (the disk was full, or a thing threw: the rest of the window goes back too)
                }
            }
            catch (Exception e) { Scribe.saver.anyInternalException = true; Log.Error("[Gone to Plaid] Exception while saving things: " + e); }
            lastTextMs = text; lastJoinMs = join.Elapsed.TotalMilliseconds; used = null; done = done.Append(m).ToArray(); return nothing;
        }
        static Piece Make(List<Thing> all, int a, int b)
        {
            var p = new Piece { text = new Text((b - a) * 480 + 8192) }; var o = p.text; bool ok = false; try { for (int i = a; i < b; i++) { var t = all[i]; if (!t.def.isSaveable) continue; var k = Plain(t); if (k == null) { p.others.Add((o.n, i)); continue; } Write(o, t, k); if (k.dirt) p.dirt++; else p.plants++; } ok = true; return p; } finally { if (!ok) o.Done(); }
        }
        // no number twice among the map's things (the game says so in the log if there is, so then it writes them all)
        static bool Numbers(List<Thing> all)
        {
            int n = all.Count, most = Find.UniqueIDsManager.nextThingID + 1; if (most < 0) return false; if (most / 8L > 16 << 20 && most / 8L > n * 8L) return Few(all, most); var seen = new int[(most >> 5) + 1]; int bad = 0; WorkScheduler.For((n + Unit - 1) / Unit, 1, (a, b) => { for (int i = a * Unit; i < Math.Min(n, b * Unit); i++) { var t = all[i]; if (!t.def.HasThingIDNumber) continue; int x = t.thingIDNumber; if ((uint)x >= (uint)most) { bad = 1; return; } int bit = 1 << (x & 31); if ((Interlocked.Or(ref seen[x >> 5], bit) & bit) != 0) { bad = 1; return; } } }); return bad == 0;
        }
        // (few things with very large numbers: the numbers themselves, sorted)
        static bool Few(List<Thing> all, int most) { var l = new List<int>(all.Count); foreach (var t in all) if (t.def.HasThingIDNumber) { if ((uint)t.thingIDNumber >= (uint)most) return false; l.Add(t.thingIDNumber); } l.Sort(); for (int i = 1; i < l.Count; i++) if (l[i] == l[i - 1]) return false; return true; }
        // the benchmark: every plain thing written once more by the game, into nowhere, and compared
        static void Check(List<Thing> all, int a, int b)
        {
            var sv = Scribe.saver; var was = sv.writer; var o = new Text(4096); using var mem = new System.IO.MemoryStream(); var info = AccessTools.Field(typeof(DebugLoadIDsSavingErrorsChecker), "deepSaved"); try
            {
                for (int i = a; i < b; i++) { var t = all[i]; if (!t.def.isSaveable) continue; var k = Plain(t); if (k == null || i % 7 != 0) continue; mem.SetLength(0); sv.writer = System.Xml.XmlWriter.Create(mem, new System.Xml.XmlWriterSettings { Indent = true, IndentChars = "\t", OmitXmlDeclaration = true, Encoding = new UTF8Encoding(false) }); sv.writer.WriteStartElement("thing"); sv.writer.WriteAttributeString("Class", k.dirt ? "Filth" : "Plant"); t.ExposeData(); sv.writer.WriteEndElement(); sv.writer.Close(); o.n = 0; Write(o, t, k); compared++; string g = Encoding.UTF8.GetString(mem.GetBuffer(), 0, (int)mem.Length), h = Encoding.UTF8.GetString(o.p, o.n); if (g.Replace("\r", "").Replace("\t", "") != h.Replace("\r", "").Replace("\t", "").TrimStart('\n')) { wrong++; if (firstWrong == "") firstWrong = g + " / " + h; } }
            }
            finally { sv.writer = was; o.Done(); }
        }

        [HarmonyPatch(typeof(Map), nameof(Map.ExposeData))]
        static class Patch_Map
        {
            static bool Prepare() => PlaidMod.Settings.speedSaveBehind;
            [HarmonyPriority(Priority.Last)]
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); var get = AccessTools.PropertyGetter(typeof(ListerThings), nameof(ListerThings.AllThings)); var at = Enumerable.Range(0, l.Count).Where(i => l[i].Calls(get)).ToList(); if (at.Count != 1) { Log.Warning("[Gone to Plaid] Saving a map looks different here (" + at.Count + " places); its things are written by the game."); return l; }
                int k = at[0]; l[k].opcode = OpCodes.Call; l[k].operand = AccessTools.Method(typeof(SaveThings), nameof(Things)); l.Insert(k, new CodeInstruction(OpCodes.Ldarg_0) { labels = new List<Label>(l[k].labels) }); l[k + 1].labels.Clear(); return l;
            }
        }
        // with the developer mode on, the game notes the ID of everything it saves and at the end warns of things that are asked for but weren't saved: those written here are looked up then
        [HarmonyPatch(typeof(DebugLoadIDsSavingErrorsChecker), nameof(DebugLoadIDsSavingErrorsChecker.CheckForErrorsAndClear))]
        static class Patch_Asked
        {
            static bool Prepare() => PlaidMod.Settings.speedSaveBehind;
            static void Prefix(DebugLoadIDsSavingErrorsChecker __instance)
            {
                var ms = done; done = Array.Empty<Map>(); if (ms.Length == 0 || !Prefs.DevMode) return; try
                {
                    var missing = new HashSet<int>(); foreach (var r in __instance.referenced) { if (__instance.deepSaved.Contains(r.loadID) || r.loadID == null || !r.loadID.StartsWith("Thing_")) continue; int e = r.loadID.Length; while (e > 0 && char.IsAsciiDigit(r.loadID[e - 1])) e--; if (int.TryParse(r.loadID.AsSpan(e), out int x)) missing.Add(x); }
                    if (missing.Count > 0) foreach (var m in ms) foreach (var t in m.listerThings.AllThings) if (missing.Contains(t.thingIDNumber) && Plain(t) != null) __instance.deepSaved.Add(t.GetUniqueLoadID());
                }
                catch (Exception e) { Log.Warning("[Gone to Plaid] Saving: looking for things asked for: " + e.Message); }
            }
        }
        public static void Forget() { done = Array.Empty<Map>(); used = null; }
        public static string Describe() => maps == 0 && why == "" ? "" : $"things written straight as text {plants + dirt:N0} (plants {plants:N0}, dirt {dirt:N0}) in {lastTextMs:0} ms, by the game {byGame:N0}, put together in {lastJoinMs:0} ms{(compared > 0 ? $"; compared {compared:N0}, wrong {wrong}{(firstWrong != "" ? ": " + firstWrong : "")}" : "")}{(why != "" ? "; left to the game: " + why : "")}";
    }
}
