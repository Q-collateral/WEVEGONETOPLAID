using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace GoneToPlaid
{
    // Did the cores that make people touch something that belongs to everybody? A fingerprint before and after: for numbers the value, for lists and tables how often they were changed (.NET counts that itself), for other things which object it is.
    // Always: the values each core should have its own copy of. In tests (peoplecores=2): every static value of the game, and what is inside its kinds, stat workers, factions, beliefs and world. Whatever changed is named.
    public static class PeopleWatch
    {
        const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        static readonly Dictionary<Type, FieldInfo> version = new Dictionary<Type, FieldInfo>(), size = new Dictionary<Type, FieldInfo>();
        static long Print(object o)
        {
            if (o == null) return 0; var t = o.GetType(); if (t.IsPrimitive || t.IsEnum || o is string) return o.GetHashCode() * 31L + 1; if (t.IsValueType) { long h = 7; try { h = o.GetHashCode(); } catch { } return h; }
            long id = RuntimeHelpers.GetHashCode(o); if (o is System.Text.StringBuilder b) return id * 31 + b.Length;
            if (!version.TryGetValue(t, out var v)) { v = null; if (t.IsGenericType && t.Assembly == typeof(List<>).Assembly || t.IsGenericType && t.Namespace == "System.Collections.Generic") v = t.GetField("_version", All); version[t] = v; } if (v != null) { long n = Convert.ToInt64(v.GetValue(o)) * 1000003L; if (o is ICollection c) n += c.Count; else { if (!size.TryGetValue(t, out var s)) size[t] = s = t.GetField("_count", All); if (s != null) n += Convert.ToInt64(s.GetValue(o)); } return id * 31 + n; }
            if (o is Array a && a.Length <= 4096 && a.Rank == 1) { long h = id; var e = t.GetElementType(); if (e.IsPrimitive) foreach (var x in a) h = h * 31 + x.GetHashCode(); return h; } return id;
        }
        public static long[] Few(FieldInfo[] f) { var r = new long[f.Length]; for (int i = 0; i < f.Length; i++) try { r[i] = Print(f[i].GetValue(null)); } catch { } return r; }
        public static string Changed(FieldInfo[] f, long[] a, long[] b) { var l = new List<string>(); for (int i = 0; i < f.Length; i++) if (a[i] != b[i]) l.Add(f[i].DeclaringType.Name + "." + f[i].Name); return string.Join(", ", l); }

        static FieldInfo[] statics; static readonly Dictionary<Type, FieldInfo[]> inside = new Dictionary<Type, FieldInfo[]>();
        static FieldInfo[] Inside(Type t) { if (inside.TryGetValue(t, out var f)) return f; var l = new List<FieldInfo>(); for (var x = t; x != null && x != typeof(object); x = x.BaseType) foreach (var q in x.GetFields(All)) if (!q.IsStatic) l.Add(q); return inside[t] = l.ToArray(); }
        // label -> what it adds up to; the objects of one kind are taken together
        public static int Watched => statics?.Length ?? 0;
        public static Dictionary<string, long> Everything()
        {
            var r = new Dictionary<string, long>(); if (statics == null)
            {
                // the static values of all classes that the making of a person can get to (from PEOPLEREACH; written next to the tests). Not of all classes of the game: looking at a value wakes its class up
                var l = new List<FieldInfo>(); string file = System.IO.Path.Combine(Night.Root, "people_types.txt"); if (System.IO.File.Exists(file)) foreach (var n in System.IO.File.ReadAllLines(file)) { var t = typeof(Pawn).Assembly.GetType(n); if (t == null || t.ContainsGenericParameters) continue; foreach (var f in t.GetFields(All)) if (f.IsStatic && !f.IsLiteral && !f.Name.StartsWith("<>9") && !f.FieldType.IsPointer && !f.IsDefined(typeof(ThreadStaticAttribute), false)) l.Add(f); } statics = l.ToArray();
            }
            foreach (var f in statics) { try { r[f.DeclaringType.FullName + "." + f.Name] = Print(f.GetValue(null)); } catch { } }
            var done = new HashSet<object>(ReferenceEqualityComparer.Instance); void In(object o, string of, int deep)
            {
                if (o == null || !done.Add(o)) return; foreach (var f in Inside(o.GetType())) { object v; try { if (f.FieldType.IsPointer) continue; v = f.GetValue(o); } catch { continue; } string k = of + "." + f.Name; r.TryGetValue(k, out long h); r[k] = unchecked(h * 16777619L + Print(v)); if (deep > 0 && v != null && !(v is string) && !v.GetType().IsValueType && !(v is Def) && !(v is Thing) && !(v is Map)) { if (v is IList li && li.Count < 5000) { if (!(v is Array ar && ar.GetType().GetElementType().IsPrimitive)) for (int i = 0; i < li.Count; i++) { var x = li[i]; if (x != null && !(x is string) && !x.GetType().IsValueType && !(x is Def) && !(x is Thing) && !(x is Map)) In(x, k + "[]", deep - 1); } } else if (v.GetType().Assembly == typeof(Pawn).Assembly) In(v, k, deep - 1); } }
            }
            foreach (var t in GenDefDatabase.AllDefTypesWithDatabases()) foreach (var d in GenDefDatabase.GetAllDefsInDatabaseForDef(t)) In(d, "kinds: " + d.GetType().Name, 2);
            var g = Current.Game; In(g?.uniqueIDsManager, "numbers", 0); In(g?.storyteller, "storyteller", 1); In(g?.tickManager, "clock", 0); In(Find.FactionManager, "factions", 2); In(Find.IdeoManager, "beliefs", 3); In(Find.WorldPawns, "people of the world", 1); In(Find.Scenario, "scenario", 2); In(Find.HistoryEventsManager, "history", 1); In(LanguageDatabase.activeLanguage, "language", 1); In(Find.StoryWatcher, "story", 1); In(Find.TaleManager, "tales", 0); In(Find.PlayLog, "log", 0); In(Find.BattleLog, "battles", 0); In(Find.QuestManager, "quests", 0); In(Find.World, "world", 0); return r;
        }
        public static string Changed(Dictionary<string, long> a, Dictionary<string, long> b) => string.Join(", ", b.Where(k => !a.TryGetValue(k.Key, out long v) || v != k.Value).Select(k => k.Key.Replace("RimWorld.", "").Replace("Verse.", "")).OrderBy(x => x));
    }
}
