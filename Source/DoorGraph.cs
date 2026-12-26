using System;
using System.Collections.Generic;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // "Can he get there?" from room to room instead of from region to region. The game cuts the map into pieces of 12 x 12 tiles
    // (regions) and walks from piece to piece; an open 1000 x 1000 map has thousands. It also numbers what is joined without a door
    // (districts). Inside a district nothing can stop a pawn half way: whether he may enter a piece depends there only on the room's
    // temperature and air (Region.Allows, Region.DangerFor), which are the same for the whole room. So only doors and fences have to be
    // asked one by one, with the game's own Region.Allows, and a district is entered once. (Two open districts can also touch without a door: MapSearch.Cross.)
    // The answer is that of the game's walk.
    // Anything out of the ordinary (a start piece that the pawn himself may not enter, pieces without a district) goes the old way.
    internal static class DoorGraph
    {
        // number -> number, emptied by counting up (no wiping)
        internal sealed class Numbers
        {
            int[] key = new int[1024], val = new int[1024], at = new int[1024]; int gen = 1, n;
            public void Clear() { n = 0; if (++gen == int.MaxValue) { Array.Clear(at); gen = 1; } }
            public bool Get(int k, out int v) { int m = key.Length - 1, i = (int)((uint)k * 2654435761u >> 7) & m; while (at[i] == gen) { if (key[i] == k) { v = val[i]; return true; } i = i + 1 & m; } v = 0; return false; }
            public void Put(int k, int v)
            {
                if (n * 2 >= key.Length) { var ok = key; var ov = val; var oa = at; int g = gen; key = new int[ok.Length * 2]; val = new int[ok.Length * 2]; at = new int[ok.Length * 2]; gen = 1; n = 0; for (int j = 0; j < ok.Length; j++) if (oa[j] == g) Put(ok[j], ov[j]); }
                int m = key.Length - 1, i = (int)((uint)k * 2654435761u >> 7) & m; while (at[i] == gen) i = i + 1 & m; key[i] = k; val[i] = v; at[i] = gen; n++;
            }
        }
        sealed class G
        {
            public Map map; public int epoch = -1, n, nd, edges; public readonly Numbers dist = new Numbers(), spec = new Numbers();
            public Region[] node = new Region[64]; public int[] first = new int[65], deg = new int[64], to = new int[256], from = new int[256]; public Region[] via = new Region[256], viaFrom = new Region[256]; public int[] order = new int[256];
            public int[] reached = new int[64], refused = new int[64];
        }
        static readonly List<G> graphs = new List<G>(); public static long built, builtTicks, asked, answered, atOnce, looked, doors, left, floods, pulled, crossed; public static int lastNodes, lastEdges;
        // a new search of a pawn begins or ends: doors may have changed since the last one
        internal static void Drop() { if (!live && fromStart.Count == 0) return; live = false; small.Clear(); large.Clear(); fromStart.Clear(); solo.Clear(); tpNow = default; }
        public static void Forget() { graphs.Clear(); live = false; cur = null; fromStart.Clear(); solo.Clear(); small.Clear(); large.Clear(); tpNow = default; }
        static G Of(Map m, int epoch)
        {
            G g = null; for (int i = 0; i < graphs.Count; i++) if (ReferenceEquals(graphs[i].map, m)) g = graphs[i]; if (g == null) { if (graphs.Count > 8) graphs.Clear(); graphs.Add(g = new G { map = m }); }
            if (g.epoch != epoch) { long t = System.Diagnostics.Stopwatch.GetTimestamp(); Build(g); g.epoch = epoch; built++; builtTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t; lastNodes = g.n; lastEdges = g.edges; } return g;
        }
        static void Edge(G g, int a, int b, Region into, Region outOf)
        {
            if (g.edges == g.to.Length) { int c = g.edges * 2; Array.Resize(ref g.to, c); Array.Resize(ref g.from, c); Array.Resize(ref g.via, c); Array.Resize(ref g.viaFrom, c); Array.Resize(ref g.order, c); }
            g.from[g.edges] = a; g.to[g.edges] = b; g.via[g.edges] = into; g.viaFrom[g.edges] = outOf; g.edges++;
        }
        static int Node(G g, Region r)
        {
            if (g.n + 1 >= g.node.Length) { int c = g.node.Length * 2; Array.Resize(ref g.node, c); Array.Resize(ref g.first, c + 1); Array.Resize(ref g.deg, c); }
            int id; if (r.type == RegionType.Normal) { var d = r.District; if (d == null) return -1; if (g.dist.Get(d.ID, out id)) return id; id = g.n++; g.dist.Put(d.ID, id); g.node[id] = null; return id; }
            if (g.spec.Get(r.id, out id)) return id; id = g.n++; g.spec.Put(r.id, id); g.node[id] = r; return id;
        }
        static void Build(G g)
        {
            Array.Clear(g.via, 0, g.edges); Array.Clear(g.viaFrom, 0, g.edges); Array.Clear(g.node, 0, g.n); g.dist.Clear(); g.spec.Clear(); g.n = g.edges = 0; var cross = MapSearch.Cross(g.map, out var all); if (all == null) return;
            for (int i = 0; i < all.Count; i++)
            {
                var r = all[i]; int me = Node(g, r); var links = r.links;
                for (int l = 0; l < links.Count; l++)
                {
                    var two = links[l].regions; var o = ReferenceEquals(two[0], r) ? two[1] : two[0]; if (o == null || !o.valid || !o.type.Passable()) continue; int other = Node(g, o); if (other < 0 || other == me) continue;
                    Edge(g, me, other, o, r); if (o.type == RegionType.Normal) Edge(g, other, me, r, o);      // between two doors or fences each side makes its own
                }
            }
            foreach (var r in cross) { int me = Node(g, r); if (me < 0) continue; var links = r.links; for (int l = 0; l < links.Count; l++) { var o = links[l].GetOtherRegion(r); if (o == null || o == r || !o.valid || o.type != RegionType.Normal || ReferenceEquals(o.District, r.District)) continue; int other = Node(g, o); if (other < 0) continue; Edge(g, me, other, o, r); Edge(g, other, me, r, o); crossed++; } }
            int n = g.n; Array.Clear(g.deg, 0, g.deg.Length); for (int e = 0; e < g.edges; e++) g.deg[g.from[e]]++; int s = 0; for (int i = 0; i < n; i++) { g.first[i] = s; s += g.deg[i]; g.deg[i] = 0; } g.first[n] = s;
            for (int e = 0; e < g.edges; e++) { int f = g.from[e]; g.order[g.first[f] + g.deg[f]++] = e; }
            if (g.reached.Length < g.node.Length) { g.reached = new int[g.node.Length]; g.refused = new int[g.node.Length]; gen = 0; foreach (var x in graphs) { Array.Clear(x.reached); Array.Clear(x.refused); } live = false; }
        }

        // the walk that is under way (kept inside one search of a pawn, as before)
        static bool live; static G cur; static int gen, tickNow; static TraverseParms tpNow; static readonly List<Region> fromStart = new List<Region>(); static readonly List<District> solo = new List<District>(); static readonly Queue<int> small = new Queue<int>(), large = new Queue<int>(); const int Large = 12;
        static bool Enterable(Region r, TraverseParms tp) { doors++; return r.type.Passable() && r.Allows(tp, false); }
        static void Reach(int i) { cur.reached[i] = gen; if (cur.deg[i] > Large) large.Enqueue(i); else small.Enqueue(i); }

        // false: not answered here
        internal static bool Search(List<Region> starts, List<Region> dests, TraverseParms tp, bool keep, out Region found, out bool yes)
        {
            found = null; yes = false; asked++; Map map = null; for (int i = 0; i < starts.Count && map == null; i++) map = starts[i]?.Map; if (map == null) { left++; return false; }
            int epoch = MapSearch.Epoch(map); if (epoch == 0) { left++; return false; } var g = Of(map, epoch); int tick = Find.TickManager?.TicksGame ?? -1;
            bool same = live && keep && cur == g && tick == tickNow && tp == tpNow && starts.Count == fromStart.Count; for (int i = 0; same && i < starts.Count; i++) same = ReferenceEquals(starts[i], fromStart[i]);
            if (!same || liveEpoch != epoch)
            {
                live = false; floods++; if (++gen == int.MaxValue) { foreach (var x in graphs) { Array.Clear(x.reached); Array.Clear(x.refused); } gen = 1; }
                cur = g; tickNow = tick; tpNow = tp; liveEpoch = epoch; small.Clear(); large.Clear(); fromStart.Clear(); solo.Clear();
                for (int i = 0; i < starts.Count; i++)
                {
                    var s = starts[i]; fromStart.Add(s); if (s == null) continue; if (!s.valid) { left++; return false; }
                    if (s.type == RegionType.Normal) { if (s.District == null || !Enterable(s, tp)) { left++; return false; } if (g.dist.Get(s.District.ID, out int id)) { if (g.reached[id] != gen) Reach(id); } else solo.Add(s.District); }
                    else if (g.spec.Get(s.id, out int id)) { if (g.reached[id] != gen) Reach(id); } else { left++; return false; }
                }
                live = keep;
            }
            bool open = false;
            for (int j = 0; j < dests.Count; j++)
            {
                var d = dests[j]; if (d == null) continue; if (!d.valid) { left++; live = false; return false; } int st = State(g, d, tp); if (st < 0) { left++; live = false; return false; } if (st == 1) { atOnce++; answered++; found = d; yes = true; return true; } if (st == 0) open = true;
            }
            answered++; if (!open) return true;
            while (small.Count > 0 || large.Count > 0)
            {
                int x = small.Count > 0 ? small.Dequeue() : large.Dequeue(); looked++; int e0 = g.first[x], e1 = e0 + g.deg[x]; bool news = false;
                for (int k = e0; k < e1; k++) { int e = g.order[k], y = g.to[e]; if (g.reached[y] == gen || g.refused[y] == gen) continue; if (!Enterable(g.via[e], tp)) { g.refused[y] = gen; continue; } Reach(y); news = true; }
                if (!news) continue; for (int j = 0; j < dests.Count; j++) { var d = dests[j]; if (d != null && State(g, d, tp) == 1) { found = d; yes = true; return true; } }
            }
            return true;
        }
        static int liveEpoch;
        // 1 reached, 0 not yet, 2 never (nothing leads there, or he may not enter), -1 don't know
        static int State(G g, Region d, TraverseParms tp)
        {
            int id;
            if (d.type == RegionType.Normal)
            {
                var q = d.District; if (q == null) return -1; if (!g.dist.Get(q.ID, out id)) { for (int i = 0; i < solo.Count; i++) if (ReferenceEquals(solo[i], q)) return 1; return 2; }
                if (g.reached[id] == gen) return 1; if (g.refused[id] == gen) return 2; if (g.deg[id] > 4) return 0;
                // a room with a few doors: is one of them, or what lies behind it, reached already? then no other door has to be asked first
                for (int k = g.first[id], end = k + g.deg[id]; k < end; k++)
                {
                    int e = g.order[k], p = g.to[e]; if (g.refused[p] == gen) continue;
                    if (g.reached[p] != gen) { bool beside = false; for (int m = g.first[p], me = m + g.deg[p]; m < me && !beside; m++) beside = g.reached[g.to[g.order[m]]] == gen; if (!beside) continue; if (!Enterable(g.via[e], tp)) { g.refused[p] = gen; continue; } Reach(p); }
                    if (!Enterable(d, tp)) { g.refused[id] = gen; return 2; } pulled++; Reach(id); return 1;
                }
                return 0;
            }
            if (!d.type.Passable()) return 2; if (!g.spec.Get(d.id, out id)) return -1; return g.reached[id] == gen ? 1 : g.refused[id] == gen ? 2 : 0;
        }
        public static string Report() => $"rooms and doors: {built:N0} times drawn up anew ({builtTicks * 1e6 / System.Diagnostics.Stopwatch.Frequency / Math.Max(1, built):0} \u00b5s each, last {lastNodes:N0} rooms, doors and fences, {lastEdges:N0} ways between them); asked {asked:N0}, answered {answered:N0} ({atOnce:N0} at once), {left:N0} left to the old way; {floods:N0} walks, {looked:N0} rooms and doors passed, {doors:N0} times asked whether he may enter; {crossed / Math.Max(1, built):N0} open pieces side by side with different numbers";
        public static void Zero() { built = builtTicks = asked = answered = atOnce = looked = doors = left = floods = pulled = crossed = 0; }
    }
}
