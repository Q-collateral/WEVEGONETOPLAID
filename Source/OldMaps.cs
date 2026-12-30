using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // The maps of a game that has ended.
    //
    // The game empties each map when it is left. But every thing that stood on it still knows the list it was in, and that list knows all the others. So one thing remembered by any mod, a corpse, the last building
    // somebody looked at, keeps the whole colony in memory: 24 million things on a map with 16 floors, with everything they know. The next colony then has to fit in beside it.
    // Here the lists of the old maps are emptied as well, and mods' own notes about the old maps are taken out. What is left are single things nobody asks about any more.
    // After a big colony the memory is cleaned up once the main menu is there (or before the next game begins); .NET would only do so when it needs the room.
    public static class OldMaps
    {
        sealed class Lists { public List<Thing> all; public List<Thing>[] tiles; public ListerThings lister; }
        static readonly List<Lists> lists = new List<Lists>(); static readonly HashSet<Map> gone = new HashSet<Map>(ReferenceEqualityComparer.Instance); static long things; static bool clean;
        static readonly AccessTools.FieldRef<ListerThings, Dictionary<ThingDef, List<Thing>>> byDef = AccessTools.FieldRefAccess<ListerThings, Dictionary<ThingDef, List<Thing>>>("listsByDef"); static readonly AccessTools.FieldRef<ListerThings, List<Thing>[]> byGroup = AccessTools.FieldRefAccess<ListerThings, List<Thing>[]>("listsByGroup");
        public static long emptied, notes; public static int cleaned; public static double cleanMs, notesMs; public static long gaveBack; public static string wrong = "";

        internal static void Note()
        {
            lists.Clear(); gone.Clear(); things = 0; try { var g = Current.Game; if (g?.Maps == null) return; foreach (var m in g.Maps) { if (m == null) continue; gone.Add(m); var l = new Lists { all = m.spawnedThings is ThingOwner<Thing> o ? PlantsFast.InnerOf(o) : null, tiles = m.thingGrid?.thingGrid, lister = m.listerThings }; things += l.all?.Count ?? 0; lists.Add(l); } } catch (Exception e) { wrong = e.Message; }
        }
        internal static void Empty()
        {
            if (lists.Count == 0) return; try
            {
                foreach (var l in lists)
                {
                    if (l.all != null) { emptied += l.all.Count; l.all.Clear(); l.all.TrimExcess(); } if (l.tiles != null) Array.Clear(l.tiles);
                    if (l.lister != null) { var d = byDef(l.lister); if (d != null) { foreach (var x in d.Values) if (x != null) { x.Clear(); x.TrimExcess(); } d.Clear(); } var g = byGroup(l.lister); if (g != null) foreach (var x in g) if (x != null) { x.Clear(); x.TrimExcess(); } }
                }
                if (things > 300_000) clean = true; Notes();
            }
            catch (Exception e) { wrong = (e.InnerException ?? e).Message; }
            finally { lists.Clear(); gone.Clear(); }
        }

        // ---- what other mods note about a map: one map, one part of a map, or a table by map
        static List<FieldInfo> single, tables;
        static void Look()
        {
            if (single != null) return; single = new List<FieldInfo>(); tables = new List<FieldInfo>(); var own = typeof(OldMaps).Assembly; bool Of(Type t) => t == typeof(Map) || typeof(MapComponent).IsAssignableFrom(t); bool Tab(Type t) { for (; t != null && t != typeof(object); t = t.BaseType) if (t.IsGenericType) { var a = t.GetGenericArguments(); if (a.Length <= 2 && a.Any(Of) && (typeof(IDictionary).IsAssignableFrom(t) || typeof(IList).IsAssignableFrom(t) || t.GetGenericTypeDefinition() == typeof(HashSet<>))) return true; } return false; }
            foreach (var a in LoadedModManager.RunningModsListForReading.SelectMany(m => m.assemblies.loadedAssemblies).Distinct()) { if (a == own) continue; foreach (var t in AccessTools.GetTypesFromAssembly(a)) { if (t == null || t.ContainsGenericParameters) continue; bool? may = null; FieldInfo[] fs; try { fs = t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); } catch { continue; } foreach (var f in fs) try { if (f.IsLiteral) continue; bool one = Of(f.FieldType); if (one ? f.IsInitOnly : !Tab(f.FieldType)) continue; if (!(may ??= Safe(t))) { passed++; continue; } (one ? single : tables).Add(f); } catch { } } }
        }
        // Looking at a field makes .NET run what the type does when it is used for the first time. If that hasn't happened yet there is nothing to find, and it may do more than it should at this moment: only types are looked at that do nothing then but make empty tables, or that the game has started already
        static int passed;
        static bool Safe(Type t)
        {
            var c = t.TypeInitializer; if (c == null || t.GetCustomAttributes(typeof(StaticConstructorOnStartup), false).Length > 0) return true;
            foreach (var (op, x) in PatchProcessor.ReadMethodBody(c)) { string n = op.Name; if (n == "nop" || n == "ret" || n == "dup" || n.StartsWith("ldc") || n == "ldnull" || n == "ldstr" || n == "stsfld" || n == "newarr") continue; if (n == "newobj" && x is ConstructorInfo k && k.DeclaringType?.Namespace is string s && (s == "System" || s.StartsWith("System."))) continue; return false; } return true;
        }
        static bool Old(object o) => o is Map m ? gone.Contains(m) : o is MapComponent c && c.map != null && gone.Contains(c.map);
        static void Notes()
        {
            long t0 = Stopwatch.GetTimestamp(); Look();
            foreach (var f in single) try { if (Old(f.GetValue(null))) { f.SetValue(null, null); notes++; } } catch { }
            foreach (var f in tables) try
            {
                var v = f.GetValue(null); if (v == null) continue; if (v is IDictionary d) { if (d.Count == 0) continue; var l = new List<object>(); foreach (DictionaryEntry e in d) if (Old(e.Key) || Old(e.Value)) l.Add(e.Key); foreach (var k in l) d.Remove(k); notes += l.Count; }
                else if (v is IList li) { for (int i = li.Count - 1; i >= 0; i--) if (Old(li[i])) { li.RemoveAt(i); notes++; } }
                else if (v is HashSet<Map> s) notes += s.RemoveWhere(Old);
            }
            catch { }
            notesMs += (Stopwatch.GetTimestamp() - t0) * 1e3 / Stopwatch.Frequency;
        }

        internal static void GiveBack()
        {
            if (!clean) return; clean = false; try { long t0 = Stopwatch.GetTimestamp(), was = GC.GetTotalMemory(false); GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true); long now = GC.GetTotalMemory(false); double ms = (Stopwatch.GetTimestamp() - t0) * 1e3 / Stopwatch.Frequency; cleaned++; cleanMs += ms; gaveBack += Math.Max(0, was - now); Log.Message($"[Gone to Plaid] The colony that was left is out of memory: {was >> 20:N0} MB in use before, {now >> 20:N0} MB now ({ms:N0} ms; {things:N0} things, {notes:N0} notes of other mods about old maps)."); } catch (Exception e) { wrong = e.Message; }
        }
        public static string Report() => emptied == 0 && wrong == "" ? "" : $"{emptied:N0} things let go at once, {notes:N0} notes of other mods about old maps taken out ({notesMs:N0} ms), {passed} fields not looked at, cleaned up {cleaned} times ({cleanMs:N0} ms, {gaveBack >> 20:N0} MB){(wrong == "" ? "" : ", PROBLEM: " + wrong)}; ";
    }
}
