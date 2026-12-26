using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // Are maps of games that ended still in memory, and who holds them? Every map is noted (weakly) when its game ends. The benchmark asks at the main menu, after a full
    // clean-up: how many are still there. If there are any, it walks from every static field of the game, the engine and this mod to the nearest old map and names the way.
    public static class OldGames
    {
        static readonly List<(System.WeakReference<Map> map, int game)> ended = new List<(System.WeakReference<Map>, int)>(); static int games;
        public static void Note() { try { var g = Current.Game; if (g == null || g.Maps.Count == 0) return; games++; foreach (var m in g.Maps) if (!ended.Any(e => e.map.TryGetTarget(out var x) && ReferenceEquals(x, m))) ended.Add((new System.WeakReference<Map>(m), games)); } catch { } }

        [MethodImpl(MethodImplOptions.NoInlining)] static List<int> Alive() { var l = new List<int>(); foreach (var (m, g) in ended) if (m.TryGetTarget(out _)) l.Add(g); return l; }
        [MethodImpl(MethodImplOptions.NoInlining)] static HashSet<object> Targets() { var s = new HashSet<object>(ReferenceEqualityComparer.Instance); foreach (var (m, _) in ended) if (m.TryGetTarget(out var x)) s.Add(x); return s; }

        public static string Report(bool search)
        {
            var alive = Alive(); if (games == 0) return ""; string s = $"maps of games that ended: {ended.Count}, still in memory {alive.Count}" + (alive.Count > 0 ? $" (of games {string.Join(", ", alive)} of {games})" : "");
            if (alive.Count == 0 || !search) return s; try { return s + "\n" + Search(6, 8_000_000, 40); } catch (Exception e) { return s + "; the search failed: " + e.Message; }
        }

        static readonly Dictionary<Type, FieldInfo[]> fieldsOf = new Dictionary<Type, FieldInfo[]>();
        static readonly Dictionary<Type, bool> plain = new Dictionary<Type, bool>();
        // can something of this type lead to an object at all?
        static bool Plain(Type t)
        {
            if (t.IsPrimitive || t.IsEnum || t.IsPointer || t.IsByRefLike || t == typeof(string) || t == typeof(decimal)) return true; if (!t.IsValueType) return typeof(MemberInfo).IsAssignableFrom(t) || typeof(Module).IsAssignableFrom(t) || typeof(Assembly).IsAssignableFrom(t) || t.FullName == "System.WeakReference" || t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(System.WeakReference<>) || t.GetGenericTypeDefinition() == typeof(ConditionalWeakTable<,>));
            if (plain.TryGetValue(t, out var p)) return p; plain[t] = true; p = Fields(t).Length == 0; plain[t] = p; return p;
        }
        static FieldInfo[] Fields(Type t)
        {
            if (fieldsOf.TryGetValue(t, out var f)) return f; var l = new List<FieldInfo>();
            for (var b = t; b != null && b != typeof(object); b = b.BaseType) foreach (var x in b.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) if (!Plain(x.FieldType)) l.Add(x);
            return fieldsOf[t] = l.ToArray();
        }

        struct Node { public object o; public int from; public string by; }
        static string Search(int most, int limit, double seconds)
        {
            var sw = Stopwatch.StartNew(); var want = Targets(); var seen = new HashSet<object>(1 << 20, ReferenceEqualityComparer.Instance); var q = new List<Node>(1 << 20); var ways = new List<string>(); int roots = 0;
            void Add(object v, int from, string by, int depth = 0)
            {
                if (v == null) return; var t = v.GetType(); if (Plain(t)) return; if (t.IsValueType) { if (depth > 4) return; foreach (var f in Fields(t)) { object x; try { x = f.GetValue(v); } catch { continue; } Add(x, from, by + "." + f.Name, depth + 1); } return; }
                if (want.Contains(v)) { if (ways.Count < most) ways.Add(Way(q, from, by)); want.Remove(v); return; } if (seen.Add(v)) q.Add(new Node { o = v, from = from, by = by });
            }
            foreach (var a in new[] { typeof(OldGames).Assembly, typeof(Thing).Assembly, Named.Type("Waylith.Rendering.DrawItemFactory")?.Assembly, Named.Type("RimWorldWaylith.Rendering.TransparentDepthOrder")?.Assembly, typeof(UnityEngine.Mesh).Assembly }.Where(x => x != null).Distinct())
                foreach (var t in AccessTools.GetTypesFromAssembly(a))
                {
                    if (t == null || t.ContainsGenericParameters || t == typeof(OldGames)) continue; FieldInfo[] fs; try { fs = t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); } catch { continue; }
                    foreach (var f in fs) { if (f.IsLiteral) continue; object v; try { if (Plain(f.FieldType)) continue; v = f.GetValue(null); } catch { continue; } roots++; Add(v, -1, t.FullName + "." + f.Name); }
                }
            for (int i = 0; i < q.Count && q.Count < limit && ways.Count < most && want.Count > 0; i++)
            {
                if ((i & 0xFFFF) == 0 && sw.Elapsed.TotalSeconds > seconds) break; var o = q[i].o; q[i] = new Node { from = q[i].from, by = q[i].by, o = o }; var t = o.GetType();
                if (o is Array arr) { var et = t.GetElementType(); if (Plain(et)) continue; if (arr.Rank == 1) for (int k = 0; k < arr.Length; k++) Add(arr.GetValue(k), i, "[" + k + "]"); else { int k = 0; foreach (var x in arr) Add(x, i, "[" + k++ + "]"); } continue; }
                if (o is Delegate d) { foreach (var x in d.GetInvocationList()) Add(x.Target, i, "(" + x.Method.DeclaringType?.Name + "." + x.Method.Name + ")"); continue; }
                foreach (var f in Fields(t)) { object v; try { v = f.GetValue(o); } catch { continue; } Add(v, i, "." + f.Name); }
            }
            return $"        looked through {q.Count:N0} objects from {roots:N0} fields in {sw.Elapsed.TotalSeconds:0.0} s; who holds the old maps:" + (ways.Count == 0 ? " not found (a thread, a handle or a weak table)" : string.Concat(ways.Select(w => "\n          " + w))) + (want.Count > 0 && ways.Count > 0 ? $"\n          and {want.Count} more not found" : "");
        }
        static string Way(List<Node> q, int i, string by)
        {
            var l = new List<string> { by }; for (; i >= 0; i = q[i].from) l.Add(q[i].by + "{" + q[i].o.GetType().Name + "}"); l.Reverse(); if (l.Count > 14) l = l.Take(7).Append("...").Concat(l.TakeLast(6)).ToList(); return string.Concat(l);
        }
    }
}
