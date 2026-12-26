using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // Very large rooms, above all the outdoors. The game divides the map into areas of up to 12 x 12 tiles, puts those that hang together into districts, and districts into rooms. All of the outdoors is one district: 340,000 areas on 7000 x 7000. Each time
    // a wall or a door goes up or down it asks that district several times what lies beside it, and goes through all of its areas each time: 0.15 s for a single wall, in the middle of play. (Placing 300 people with their rooms: 93% of five minutes.)
    //  - What lies beside a large district is kept: for each of its areas that touches another district, which ones, and how many areas touch each. When areas change, only they and the ones beside them are looked at again.
    //  - Where a change could have cut a district in two, the parts are walked over in turns, a few areas each. The small one (the new room) is done soon; the last one left doesn't have to be walked over: it is everything else, and keeps its name.
    // Which tiles belong together is the same as in the game.
    public static class BigRooms
    {
        internal const int Big = 512; const int Many = 20000;
        sealed class Info { public District d; public readonly List<District> list = new List<District>(); public readonly Dictionary<District, int> at = new Dictionary<District, int>(ByRef<District>.It); public readonly List<int> n = new List<int>(); }
        sealed class State { public readonly List<Region> touched = new List<Region>(); public readonly Dictionary<Region, (Info info, District[] beside)> border = new Dictionary<Region, (Info, District[])>(ByRef<Region>.It); public readonly Dictionary<District, Info> infos = new Dictionary<District, Info>(ByRef<District>.It); }
        sealed class ByRef<T> : IEqualityComparer<T> where T : class { public static readonly ByRef<T> It = new ByRef<T>(); public bool Equals(T a, T b) => ReferenceEquals(a, b); public int GetHashCode(T o) => RuntimeHelpers.GetHashCode(o); }
        static readonly ConditionalWeakTable<Map, State> states = new ConditionalWeakTable<Map, State>(); static bool any; static readonly AccessTools.FieldRef<Region, District> districtOf = AccessTools.FieldRefAccess<Region, District>("districtInt");
        public static long asked, walkedAll, looked, compared, wrong, halves, halfSteps, wholeSaved; public static bool Check, Off; static readonly HashSet<Region> now = new HashSet<Region>(ByRef<Region>.It); static readonly List<District> some = new List<District>();

        // an area got another district, or is gone
        internal static void Touch(Region r) { if (!any || r == null) return; var m = r.Map; if (m != null && states.TryGetValue(m, out var s)) s.touched.Add(r); }
        // (while it still has its neighbours: they may lose one)
        internal static void TouchAround(Region r) { if (!any || r == null) return; var m = r.Map; if (m == null || !states.TryGetValue(m, out var s)) return; s.touched.Add(r); var links = r.links; for (int k = 0; k < links.Count; k++) { var two = links[k].regions; for (int j = 0; j < 2; j++) if (two[j] != null && !ReferenceEquals(two[j], r)) s.touched.Add(two[j]); } }
        internal static void Forget(Map m) { if (m != null) states.Remove(m); }
        public static void ForgetAll() { states.Clear(); any = false; now.Clear(); some.Clear(); }

        internal static bool Neighbours(District d, out List<District> list)
        {
            list = null; if (Off) return false; var m = d.Map; if (m == null) return false; asked++; var s = states.GetValue(m, _ => new State()); any = true;
            if (s.touched.Count > Many) { s.touched.Clear(); s.border.Clear(); s.infos.Clear(); } else if (s.touched.Count > 0) Again(s);
            if (!s.infos.TryGetValue(d, out var x)) { walkedAll++; x = new Info { d = d }; s.infos[d] = x; var all = d.regions; for (int i = 0; i < all.Count; i++) Look(s, all[i], x); }
            list = x.list; if (Check || (asked & 1023) == 0 && SelfCheck.Rooms.May()) { Compare(s, d, x); SelfCheck.Rooms.End(); } return !Off;
        }
        static void Again(State s)
        {
            now.Clear(); var t = s.touched; int n = t.Count; for (int i = 0; i < n; i++) { var r = t[i]; One(s, r); var links = r.links; for (int k = 0; k < links.Count; k++) { var two = links[k].regions; for (int j = 0; j < 2; j++) if (two[j] != null) One(s, two[j]); } }
            t.Clear(); now.Clear(); List<District> gone = null; foreach (var kv in s.infos) if (kv.Key.regions.Count < Big / 2) (gone ??= new List<District>()).Add(kv.Key); if (gone == null) return;
            foreach (var d in gone) { var x = s.infos[d]; s.infos.Remove(d); var of = new List<Region>(); foreach (var kv in s.border) if (ReferenceEquals(kv.Value.info, x)) of.Add(kv.Key); foreach (var r in of) s.border.Remove(r); }
        }
        static void One(State s, Region r)
        {
            if (!now.Add(r)) return; looked++; if (s.border.TryGetValue(r, out var e)) { foreach (var o in e.beside) Less(e.info, o); s.border.Remove(r); } var d = districtOf(r); if (r.valid && d != null && s.infos.TryGetValue(d, out var x)) Look(s, r, x);
        }
        static void Look(State s, Region r, Info x)
        {
            some.Clear(); var links = r.links; for (int k = 0; k < links.Count; k++) { var two = links[k].regions; for (int j = 0; j < 2; j++) { var o = two[j]; if (o == null || ReferenceEquals(o, r) || !o.valid) continue; var d = districtOf(o); if (d == null || ReferenceEquals(d, x.d) || some.Contains(d)) continue; some.Add(d); } }
            if (some.Count == 0) return; var a = some.ToArray(); s.border[r] = (x, a); foreach (var d in a) { if (x.at.TryGetValue(d, out int i)) x.n[i]++; else { x.at[d] = x.list.Count; x.list.Add(d); x.n.Add(1); } }
        }
        static void Less(Info x, District d)
        {
            if (!x.at.TryGetValue(d, out int i) || --x.n[i] > 0) return; int last = x.list.Count - 1; var o = x.list[last]; x.list[i] = o; x.n[i] = x.n[last]; x.at[o] = i; x.at.Remove(d); x.list.RemoveAt(last); x.n.RemoveAt(last);
        }
        static void Compare(State s, District d, Info x)
        {
            compared++; var all = new HashSet<District>(ByRef<District>.It); foreach (var r in d.regions) foreach (var l in r.links) for (int j = 0; j < 2; j++) { var o = l.regions[j]; if (o == null || ReferenceEquals(o, r) || !o.valid) continue; var e = districtOf(o); if (e != null && !ReferenceEquals(e, d)) all.Add(e); }
            if (all.SetEquals(x.list)) return; wrong++; Off = true; ForgetAll(); Log.Warning($"[Gone to Plaid] What lies beside a large room was out of date ({x.list.Count} kept, {all.Count} found); it is worked out the game's way from now on.");
        }
        public static string Report() => asked == 0 ? "" : $"large rooms: asked what lies beside them {asked:N0} times, walked over completely {walkedAll:N0} times, areas looked at again {looked:N0}; compared {compared:N0}, wrong {wrong:N0}; cut in two or put together {halves:N0} times with {halfSteps:N0} steps instead of {wholeSaved:N0}";
        public static void Zero() => asked = walkedAll = looked = compared = wrong = halves = halfSteps = wholeSaved = 0;
    }
}
