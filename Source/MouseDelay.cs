using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // How long the game takes to notice the mouse. While switched on in the settings and the game's window has the
    // focus, a thread looks at the left and right buttons once a millisecond and notes when one goes down; the game's
    // own thread notes when the game first sees that click, and when that frame is finished (about when it can show
    // something). It also compares where the pointer is with where the game thinks it is. Every 10 clicks a line goes
    // in the report. Only the time of a click is kept, nothing else about it, and only in memory until the line.
    [HarmonyPatch(typeof(Root), nameof(Root.Update))]
    public static class MouseDelay
    {
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out Point p);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr w, ref Point p);
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr w, out Box b);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out uint pid);
        struct Point { public int x, y; } struct Box { public int l, t, r, b; }

        static Thread thread; static volatile bool run, focused;
        static readonly ConcurrentQueue<long>[] downs = { new ConcurrentQueue<long>(), new ConcurrentQueue<long>() };
        static readonly List<double> seen = new List<double>(), shown = new List<double>(), frame = new List<double>(), off = new List<double>();
        static readonly List<long> waiting = new List<long>(); static int missed; static long lastFrame;
        public static string last = "";

        static bool Wanted => PlaidMod.Settings.measureMouse && !Bench.Running && OperatingSystem.IsWindows();
        static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        static void Watch()
        {
            var was = new bool[2];
            while (run)
            {
                for (int b = 0; b < 2; b++)
                {
                    bool now = (GetAsyncKeyState(b + 1) & 0x8000) != 0;
                    if (now && !was[b] && focused) downs[b].Enqueue(Stopwatch.GetTimestamp());
                    was[b] = now;
                }
                Thread.Sleep(1);
            }
        }

        [HarmonyPriority(Priority.First)]
        static void Prefix()
        {
            if (!Wanted) { if (run) { run = false; thread = null; Clear(); } return; }
            try
            {
                long now = Stopwatch.GetTimestamp();
                if (thread == null) { run = true; thread = new Thread(Watch) { IsBackground = true, Name = "plaid mouse delay", Priority = System.Threading.ThreadPriority.AboveNormal }; thread.Start(); }
                foreach (var t in waiting) shown.Add(Ms(now - t));    // the frame that saw them is finished
                waiting.Clear();
                if (lastFrame != 0) frame.Add(Ms(now - lastFrame));
                lastFrame = now;
                var w = GetForegroundWindow(); GetWindowThreadProcessId(w, out uint pid);
                focused = pid == (uint)Environment.ProcessId;
                if (focused && GetCursorPos(out var p) && ScreenToClient(w, ref p) && GetClientRect(w, out var box) && box.r > 0)
                {
                    var m = Input.mousePosition; double sx = Screen.width / (double)box.r, sy = Screen.height / (double)box.b;
                    double dx = p.x * sx - m.x, dy = (box.b - p.y) * sy - m.y;
                    double d = Math.Sqrt(dx * dx + dy * dy);
                    if (d > 2) off.Add(d);
                }
                for (int b = 0; b < 2; b++)
                {
                    if (Input.GetMouseButtonDown(b))
                    {
                        long newest = 0; int n = 0;
                        while (downs[b].TryDequeue(out var t)) { newest = newest == 0 ? t : newest; n++; }
                        if (n > 0) { seen.Add(Ms(now - newest)); waiting.Add(newest); missed += n - 1; }
                    }
                    else while (downs[b].TryPeek(out var t) && Ms(now - t) > 1000) { downs[b].TryDequeue(out _); missed++; }
                }
                if (seen.Count >= 10) Report();
            }
            catch (Exception e) { PlaidMod.Settings.measureMouse = false; Log.Warning("[Gone to Plaid] Mouse delay test stopped: " + e.Message); }
        }

        static void Report()
        {
            string S(List<double> l) { if (l.Count == 0) return "-"; l.Sort(); return $"middle {l[l.Count / 2]:0} ms, 90% {l[(int)(l.Count * 0.9)]:0} ms, longest {l[l.Count - 1]:0} ms"; }
            var map = Find.CurrentMap;
            off.Sort();
            last = $"Mouse delay {DateTime.Now:yyyy-MM-dd HH:mm}, {(map == null ? "menu" : map.Size.x + "x" + map.Size.z + " map, " + map.mapPawns.AllPawnsSpawned.Count + " pawns, " + (Find.TickManager.Paused ? "paused" : "speed " + Find.TickManager.CurTimeSpeed))}: {seen.Count} clicks; until the game sees a click {S(seen)}; until that frame is finished {S(shown)}; frame {S(frame)}; pointer more than 2 pixels from where the game had it in {off.Count:N0} frames (middle {(off.Count > 0 ? off[off.Count / 2] : 0):0} pixels); clicks joined together or not seen {missed}";
            try { File.AppendAllText(Bench.ReportPath, "\n" + last + "\n"); } catch { }
            Log.Message("[Gone to Plaid] " + last);
            Clear();
        }
        static void Clear() { seen.Clear(); shown.Clear(); frame.Clear(); off.Clear(); waiting.Clear(); missed = 0; lastFrame = 0; }
    }
}
