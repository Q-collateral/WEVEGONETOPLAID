using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using UnityEngine;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // Jumping over the map, paused: how long the first pictures of a place take that hasn't been looked at yet. Twelve places all over the map
    // from as far out as the game allows, then eight more from the middle distance, then one long move without stopping.
    static class JumpTest
    {
        public static bool On; const int Settle = 30; static readonly List<(string name, Vector3 at, float size)> places = new List<(string, Vector3, float)>(); static int at, count; static long last; static readonly List<double> frames = new List<double>(), moving = new List<double>(); static readonly List<(string kind, double first, double usual)> rows = new List<(string, double, double)>(); static float far; static Stopwatch clock; static long made0, past0; static TimeSpan stood0; static readonly List<string> slow = new List<string>();
        public static void Begin()
        {
            places.Clear(); rows.Clear(); slow.Clear(); FrameSplit.Begin(); frames.Clear(); moving.Clear(); at = -1; count = 0; last = 0; far = 60f; var s = Find.CurrentMap.Size; for (int i = 0; i < 12; i++) places.Add(("far", new Vector3((i * 5 % 12 + 0.5f) / 12f * s.x, 0, (i * 7 % 12 + 0.5f) / 12f * s.z), far)); for (int i = 0; i < 8; i++) places.Add(("middle", new Vector3((i * 3 % 8 + 0.3f) / 8f * s.x, 0, (i * 5 % 8 + 0.8f) / 8f * s.z), 24f));
        }
        // one frame; true when it is over
        public static bool Frame()
        {
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; long t = Stopwatch.GetTimestamp(); double ms = last == 0 ? 0 : (t - last) * 1e3 / Stopwatch.Frequency; last = t;
            if (at >= places.Count)
            {
                if (clock == null) clock = Stopwatch.StartNew(); else moving.Add(ms); double s = clock.Elapsed.TotalSeconds; var z = Find.CurrentMap.Size; Find.CameraDriver.SetRootPosAndSize(new Vector3(30 + (float)Math.Min(z.x - 60, s * 120), 0, z.z * (0.2f + 0.6f * (float)Math.Min(1, s * 120 / z.x))), far); if (s < 6) return false; clock = null; FrameSplit.Stop(); return true;
            }
            if (at >= 0)
            {
                frames.Add(ms); count++; var stood = GC.GetTotalPauseDuration(); string parts = FrameSplit.Since();
                if (ms > 150 && slow.Count < 12) slow.Add($"{places[at].name} {at + 1}, picture {count}: {ms:0} ms, {MapPieces.now - made0} squares made here, {MapPieces.past - past0} found made by the game, clean-ups {(stood - stood0).TotalMilliseconds:0} ms; {parts}");
            }
            made0 = MapPieces.now; past0 = MapPieces.past; stood0 = GC.GetTotalPauseDuration();
            if (at < 0 || count >= Settle)
            {
                if (at >= 0) { var u = frames.Skip(Settle / 2).OrderBy(x => x).ToList(); rows.Add((places[at].name, frames.Take(4).Max(), u[u.Count / 2])); }
                at++; count = 0; frames.Clear(); if (at < places.Count) Find.CameraDriver.SetRootPosAndSize(places[at].at, places[at].size);
            }
            return false;
        }
        public static string Text()
        {
            var sb = new StringBuilder("      JUMPS OVER THE MAP (paused; the slowest of the first four pictures of a new place, against the usual one there)\n");
            foreach (var g in rows.GroupBy(r => r.kind)) { var f = g.Select(r => r.first).OrderBy(x => x).ToList(); sb.AppendLine($"        {g.Key,-8} first {f[f.Count / 2],6:0.0} ms in the middle, {f[^1],6:0.0} at worst; usual {g.Average(r => r.usual),5:0.0} ms   ({string.Join(" ", g.Select(r => r.first.ToString("0")))})"); }
            if (moving.Count > 10) { var m = moving.OrderBy(x => x).ToList(); sb.AppendLine($"        moving over the whole map for 6 s: {moving.Count} pictures, {m[m.Count / 2]:0.0} ms in the middle, slowest 1 in 100 {m[(int)(m.Count * 0.99)]:0.0}, slowest {m[^1]:0.0} ms"); }
            foreach (var l in slow) sb.AppendLine("        SLOW: " + l);
            return sb.ToString();
        }
    }
}
