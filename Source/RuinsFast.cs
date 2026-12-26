using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Ancient ruins: joining building plots. The map is cut into plots of 45 tiles (24,000 on 7000 x 7000), and up to a third of them are joined with another one in the same row or column. For every joining the game goes through all plots in random order, for each of them through all plots again to
    // find a partner, and then once more to see whether a third plot lies in between: plots x plots for one joining, 8,000 times. On 7000 x 7000 that wasn't done after 17 minutes (night run of 26 December).
    // Here every plot knows who else stands in its row and column. A partner can only be the next one on each of the four sides (whoever is farther away has that one in between), so four are looked at instead of 24,000. The plots are asked in the game's order, with the game's dice, so the same ruins come out.
    [HarmonyPatch(typeof(GenStep_BaseRuins), "MergeRandomRects")]
    public static class RuinsFast
    {
        public static bool Off; public static long plots, joined, asked; public static double ms; public static string why = "";
        static readonly Func<GenStep_BaseRuins, FloatRange> rangeOf = AccessTools.MethodDelegate<Func<GenStep_BaseRuins, FloatRange>>(AccessTools.PropertyGetter(typeof(GenStep_BaseRuins), "MergeRange")); static readonly Func<GenStep_BaseRuins, CellRect, Map, bool> suits = AccessTools.MethodDelegate<Func<GenStep_BaseRuins, CellRect, Map, bool>>(AccessTools.Method(typeof(GenStep_BaseRuins), "IsValidRect"));
        static bool Prepare() => PlaidMod.Settings.speedMaking;
        static bool Prefix(GenStep_BaseRuins __instance, List<CellRect> __0, Map __1)
        {
            if (Off || __0 == null || __0.Count < 3 || Optimizations.OthersPatch(AccessTools.Method(typeof(GenStep_BaseRuins), "MergeRandomRects"))) return true; var w = Stopwatch.StartNew(); var p = new Plots(); if (!p.Read(__0)) { why = "plots that lie on one another"; return true; }
            int times = UnityEngine.Mathf.RoundToInt(rangeOf(__instance).RandomInRange * __0.Count); p.Join(__0, times, r => suits(__instance, r, __1)); plots += p.n; ms += w.Elapsed.TotalMilliseconds; return false;
        }
        internal sealed class Plots
        {
            const int Side = 32; public int n; CellRect[] r; bool[] gone, done; readonly Dictionary<(int, int), List<int>> rows = new Dictionary<(int, int), List<int>>(), columns = new Dictionary<(int, int), List<int>>(); readonly Dictionary<(int, int), List<int>> near = new Dictionary<(int, int), List<int>>(); readonly Dictionary<CellRect, bool> valid = new Dictionary<CellRect, bool>();
            public bool Read(List<CellRect> l)
            {
                n = l.Count; r = l.ToArray(); gone = new bool[n]; done = new bool[n]; for (int i = 0; i < n; i++) { if (r[i].IsEmpty) return false; if (Hit(r[i], i, i)) return false; Put(i); } return true;
            }
            void Put(int i) { var q = r[i]; Add(rows, (q.minZ, q.maxZ), i, true); Add(columns, (q.minX, q.maxX), i, false); for (int z = Down(q.minZ); z <= Down(q.maxZ); z++) for (int x = Down(q.minX); x <= Down(q.maxX); x++) { if (!near.TryGetValue((x, z), out var l)) near[(x, z)] = l = new List<int>(2); l.Add(i); } }
            void Take(int i) { var q = r[i]; rows[(q.minZ, q.maxZ)].Remove(i); columns[(q.minX, q.maxX)].Remove(i); for (int z = Down(q.minZ); z <= Down(q.maxZ); z++) for (int x = Down(q.minX); x <= Down(q.maxX); x++) near[(x, z)].Remove(i); }
            static int Down(int v) => v >> 5;
            void Add(Dictionary<(int, int), List<int>> d, (int, int) k, int i, bool row) { if (!d.TryGetValue(k, out var l)) d[k] = l = new List<int>(); int at = row ? r[i].minX : r[i].minZ, a = 0; while (a < l.Count && (row ? r[l[a]].minX : r[l[a]].minZ) < at) a++; l.Insert(a, i); }
            // does any other plot lie in this place?
            bool Hit(CellRect q, int a, int b) { for (int z = Down(q.minZ); z <= Down(q.maxZ); z++) for (int x = Down(q.minX); x <= Down(q.maxX); x++) if (near.TryGetValue((x, z), out var l)) for (int k = 0; k < l.Count; k++) if (l[k] != a && l[k] != b && r[l[k]].Overlaps(q)) return true; return false; }
            // the partner for plot i: of those that suit, the one that comes first in the list
            int Partner(int i, Func<CellRect, bool> ok, out CellRect both)
            {
                int best = int.MaxValue; both = default; for (int side = 0; side < 2; side++)
                {
                    var l = side == 0 ? rows[(r[i].minZ, r[i].maxZ)] : columns[(r[i].minX, r[i].maxX)]; if (l.Count < 2) continue; int at = l.IndexOf(i); for (int k = at - 1; k <= at + 1; k += 2)
                    {
                        if (k < 0 || k >= l.Count) continue; int j = l[k]; if (done[j] || j >= best) continue; var q = r[i].Encapsulate(r[j]); if (Hit(q, i, j)) continue; asked++; if (!valid.TryGetValue(q, out bool v)) valid[q] = v = ok(q); if (!v) continue; best = j; both = q;
                    }
                }
                return best == int.MaxValue ? -1 : best;
            }
            public void Join(List<CellRect> l, int times, Func<CellRect, bool> ok)
            {
                // who can still be asked, in the order of the list; a joined plot covers all that the two covered and is never a partner again, so whoever has found nobody once never will: he is only passed over from then on
                var free = new int[n]; var turn = new int[n]; int f = n, there = n; for (int i = 0; i < n; i++) free[i] = i; var none = new bool[n];
                for (int t = 0; t < times && there > 2 && f > 0; t++)
                {
                    Array.Copy(free, turn, f); for (int left = f; left > 0; left--)
                    {
                        int k = Rand.Range(0, left), i = turn[k]; turn[k] = turn[left - 1]; if (none[i]) continue; int j = Partner(i, ok, out var both); if (j < 0) { none[i] = true; continue; }
                        // the plot that was found leaves the list, the joined one takes the place of the first
                        Take(i); Take(j); gone[j] = true; there--; r[i] = both; done[i] = true; Put(i); f = Drop(free, f, i); f = Drop(free, f, j); joined++; break;
                    }
                }
                l.Clear(); for (int i = 0; i < n; i++) if (!gone[i]) l.Add(r[i]);
            }
            static int Drop(int[] a, int n, int v) { int i = Array.BinarySearch(a, 0, n, v); if (i < 0) return n; Array.Copy(a, i + 1, a, i, n - i - 1); return n - 1; }
        }
        public static string Report() => plots == 0 ? "" : $"ancient ruins: {plots:N0} plots, {joined:N0} joined, {asked:N0} looked at, {ms:N0} ms{(why == "" ? "" : "; left to the game: " + why)}";
    }
}
