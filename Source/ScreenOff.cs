using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // Benchmarks go on when the screen goes to sleep or the PC is locked.
    //  - While one runs (or waits in the queue at the main menu) Windows is asked not to put the PC to sleep and not to slow the game down as a
    //    background program; the game is told to go on in the background. The screen is kept on as well (it can be let off
    //    in the settings). All of it ends with the benchmark.
    //  - With the screen off (its button, or the PC locked) the engine stops drawing, so a run would no longer be the same work. Here it is told that its window can be seen, so
    //    every picture is still made and sent. Should that ever hold the game up (nearly a second for a frame, a few times in a row),
    //    drawing is left out as the engine does it.
    //  - The report says for each run how long the screen was off and whether the pictures were made.
    static class ScreenOff
    {
        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
        [StructLayout(LayoutKind.Sequential)] struct Throttling { public uint Version, ControlMask, StateMask; }
        [DllImport("kernel32.dll")] static extern bool SetProcessInformation(IntPtr process, int kind, ref Throttling info, uint size);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        const uint Continuous = 0x80000000, SystemRequired = 1, DisplayRequired = 2;
        static bool on, looked, leaveOut, off; static int slow; static long last; static object window, system; static AccessTools.FieldRef<object, bool> hidden; static Func<object, bool> displayOff, locked; static string problem = "";
        public static double offS, notDrawnS; static double runOff, runNotDrawn; static bool told;

        static void Look()
        {
            looked = true; try
            {
                var app = Waylith.EngineApplication.Instance; window = AccessTools.Property(app.GetType(), "Window").GetValue(app); system = AccessTools.Property(app.GetType(), "WindowSystem").GetValue(app);
                var t = window.GetType(); while (t != null && t.Name != "WindowBase") t = t.BaseType; var f = t == null ? null : AccessTools.Field(t, "_occluded"); if (f == null || f.FieldType != typeof(bool)) throw new Exception("the engine's window is a different one"); hidden = AccessTools.FieldRefAccess<object, bool>(f);
                Func<object, bool> Get(string n) { var g = AccessTools.PropertyGetter(system.GetType(), n); if (g == null) return _ => false; return o => (bool)g.Invoke(o, null); } displayOff = Get("DisplayOff"); locked = Get("SessionLocked");
            }
            catch (Exception e) { problem = (e.InnerException ?? e).Message; window = null; Log.Message("[Gone to Plaid] Benchmark: whether the screen is off can't be seen (" + problem + "); the PC is still kept awake."); }
        }
        static void Set(bool want)
        {
            on = want; try
            {
                SetThreadExecutionState(want ? Continuous | SystemRequired | (PlaidMod.Settings.benchScreenOn ? DisplayRequired : 0) : Continuous); var p = new Throttling { Version = 1, ControlMask = want ? 5u : 0u, StateMask = 0 }; SetProcessInformation(GetCurrentProcess(), 4, ref p, 12);      // full speed, exact timers
            }
            catch (Exception) { }
            Application.runInBackground = want || Prefs.RunInBackground; if (want) { leaveOut = false; slow = 0; }
        }
        // every frame, from the benchmark
        public static void Frame(bool wanted)
        {
            if (wanted != on) Set(wanted); if (!on) return; if (!looked) Look(); long t = Stopwatch.GetTimestamp(); double s = last == 0 ? 0 : (t - last) / (double)Stopwatch.Frequency; last = t; if (window == null) return;
            if (!Application.runInBackground) Application.runInBackground = true;
            try
            {
                bool gone = displayOff(system) || locked(system); if (gone)
                {
                    offS += s; if (!off && !told) { told = true; Log.Message("[Gone to Plaid] Benchmark: the screen is off or the PC locked; it goes on" + (leaveOut ? " without drawing." : ", pictures are still made.")); }
                    if (leaveOut) notDrawnS += s; else hidden(window) = false;
                }
                else if (off) hidden(window) = false;
                off = gone; if (gone && !leaveOut) { if (s < 0.9 || LongEventHandler.AnyEventNowOrWaiting) slow = 0; else if (++slow >= 4) { leaveOut = true; Log.Message("[Gone to Plaid] Benchmark: with the screen off a picture holds the game up for a second, so none are made until the benchmark ends."); } }
            }
            catch (Exception e) { problem = e.Message; window = null; }
        }
        public static void RunStarts() { runOff = offS; runNotDrawn = notDrawnS; }
        public static string RunTold() { double a = offS - runOff, b = notDrawnS - runNotDrawn; return a < 0.5 ? "" : $"; SCREEN OFF for {a:0} s of it" + (b < 0.5 ? " (pictures still made)" : $", {b:0} s of that without drawing: its times are not comparable"); }
    }
}
