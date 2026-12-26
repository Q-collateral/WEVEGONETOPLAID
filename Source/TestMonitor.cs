using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using UnityEngine;
using Verse;
using Waylith;

namespace GoneToPlaid.Benchmark
{
    // Tests can have a monitor of their own (mod settings), so they don't lie on the one somebody works on. The numbers are those of the game's own
    // list (Options, Video, Monitor). The game's own choice isn't changed: as soon as no test is running or waiting, its window goes back there.
    public static class TestMonitor
    {
        static bool on, pending; static int moved = -1; static bool told; static readonly Stopwatch looked = new Stopwatch(); static Harmony h;
        static int Number => PlaidMod.Settings?.testMonitor ?? 0;
        public static string Name(int n) { if (n <= 0) return "where the game itself opens"; var m = EngineWindow.Monitors; return m != null && n <= m.Length ? n + ": " + m[n - 1].Name : n + " (not there now)"; }
        static string Wanted() { int n = Number; var m = EngineWindow.Monitors; return n > 0 && m != null && n <= m.Length ? m[n - 1].Id : null; }
        // called while the mods are loaded, long before the main menu; the window is moved with the next picture
        public static void Begin()
        {
            if (h != null) return; h = new Harmony("wevegone.toplaid.monitor"); pending = BenchQueue.AnyPending(); looked.Restart();
            h.Patch(AccessTools.Method(typeof(EngineWindow), nameof(EngineWindow.SetPreferredMonitor)), prefix: new HarmonyMethod(typeof(TestMonitor), nameof(Instead)));
            h.Patch(AccessTools.Method(typeof(LongEventHandler), nameof(LongEventHandler.LongEventsUpdate)), postfix: new HarmonyMethod(typeof(TestMonitor), nameof(Frame)));
        }
        // the game sets its own monitor again now and then (whenever its options are applied)
        static void Instead(ref string __0) { if (on && Wanted() is string w) __0 = w; }
        static bool Tests() { if (Bench.Running || Night.Active) return true; if (looked.Elapsed.TotalSeconds > 2) { looked.Restart(); pending = BenchQueue.AnyPending(); } return pending; }
        static void Frame()
        {
            int n = Number; if (n <= 0 && !on) return;
            try
            {
                bool want = n > 0 && Tests(); if (want && Wanted() == null) { var m = EngineWindow.Monitors; if (m != null && m.Length > 0 && !told) { told = true; Log.Warning($"[Gone to Plaid] The tests should open on monitor {n}, but there are only {m.Length}; the game stays where it is."); } want = false; }
                if (want == on && (!on || moved == n)) return; on = want; moved = want ? n : -1; if (want) told = false;
                string own = Prefs.PreferredMonitorId; EngineWindow.SetPreferredMonitor(want ? Wanted() : string.IsNullOrEmpty(own) ? null : own); Log.Message("[Gone to Plaid] " + (want ? "Tests: the window goes to monitor " + Name(n) : "No more tests: the window goes back to the game's own monitor") + ".");
            }
            catch (Exception e) { on = false; h.UnpatchAll(h.Id); Log.Warning("[Gone to Plaid] The monitor for tests: " + e.Message); }
        }
        public static void Menu(Listing_Standard l)
        {
            var s = PlaidMod.Settings; if (!l.ButtonTextLabeled("Tests open on this monitor (numbered as in Options, Video):", Name(s.testMonitor))) return;
            var o = new List<FloatMenuOption> { new FloatMenuOption(Name(0).CapitalizeFirst(), () => Pick(0)) }; int have = EngineWindow.Monitors?.Length ?? 0; for (int i = 1; i <= Math.Max(have, s.testMonitor); i++) { int n = i; o.Add(new FloatMenuOption(Name(n), () => Pick(n))); } Find.WindowStack.Add(new FloatMenu(o));
        }
        static void Pick(int n) { PlaidMod.Settings.testMonitor = n; told = false; try { PlaidMod.Instance.WriteSettings(); } catch { } }
    }
}
