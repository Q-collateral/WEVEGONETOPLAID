using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace GoneToPlaid
{
    // People who aren't on a map and whom nobody needs any more are looked for every 15,000 ticks, a few steps in each tick, and then all thrown away in one tick (1,574 of 2,230 after making a map of 7000 x 7000). Here at most 25 leave in a tick; the others wait
    // for the next one and are asked again then: is he still away from the map, still not needed? If the game takes somebody up or gives somebody away meanwhile it would have looked through all of them again; then those who still wait stay until the next time.
    // On a map just made there are most of them, and until tick 15,000 everyone ticks for nothing. So with more than 500 the first look begins at once.
    public static class LeaveInTurns
    {
        const int Each = 25, Many = 500; static readonly Queue<Pawn> wait = new Queue<Pawn>(); static int now; static bool pass, letting; static readonly System.WeakReference<Game> of = new System.WeakReference<Game>(null); public static bool Off; public static long left, later, stayed, early; static int most;
        public static void Zero() { left = later = stayed = early = 0; most = 0; } public static void Forget() { wait.Clear(); of.SetTarget(null); pass = letting = false; }
        public static string Report() => left == 0 ? "" : $"people nobody needs: {left:N0} let go, {later:N0} of them in a later tick (at most {most:N0} waiting), {stayed:N0} stayed after all{(early > 0 ? "; looked for at once on a new map" : "")}";
        static readonly AccessTools.FieldRef<WorldPawnGC, int> last = AccessTools.FieldRefAccess<WorldPawnGC, int>("lastSuccessfulGCTick"); static readonly AccessTools.FieldRef<WorldPawnGC, System.Collections.IEnumerator> active = AccessTools.FieldRefAccess<WorldPawnGC, System.Collections.IEnumerator>("activeGCProcess"); static readonly Func<WorldPawnGC, Pawn, string> reason = AccessTools.MethodDelegate<Func<WorldPawnGC, Pawn, string>>(AccessTools.Method(typeof(WorldPawnGC), "GetCriticalPawnReason"));
        static void Stay() { stayed += wait.Count; while (wait.Count > 0) { var p = wait.Dequeue(); if (p != null) p.markedForDiscard = false; } }

        [HarmonyPatch(typeof(WorldPawnGC), nameof(WorldPawnGC.WorldPawnGCTick))]
        static class Patch_Tick
        {
            static bool Prepare() => PlaidMod.Settings.speedDeaths;
            static void Prefix(WorldPawnGC __instance)
            {
                now = 0; if (Off) return; if (!of.TryGetTarget(out var g) || !ReferenceEquals(g, Current.Game)) { wait.Clear(); of.SetTarget(Current.Game); }
                if (wait.Count > 0) { var w = Find.WorldPawns; letting = true; try { while (wait.Count > 0 && now < Each) { var p = wait.Dequeue(); if (p == null) continue; if (!p.markedForDiscard || p.Discarded || !w.Contains(p) || reason(__instance, p) != null) { p.markedForDiscard = false; stayed++; continue; } now++; left++; later++; w.RemoveAndDiscardPawnViaGC(p); } } finally { letting = false; } }
                if (last(__instance) == 0 && active(__instance) == null && GenTicks.TicksGame < 15000 && Current.ProgramState == ProgramState.Playing && Find.WorldPawns.AllPawnsAliveOrDead.Count > Many) { last(__instance) = -1; early++; }
                pass = true;
            }
            static void Finalizer() => pass = false;
        }
        [HarmonyPatch(typeof(WorldPawns), nameof(WorldPawns.RemoveAndDiscardPawnViaGC))]
        static class Patch_Leave
        {
            static bool Prepare() => PlaidMod.Settings.speedDeaths;
            static bool Prefix(Pawn __0) { if (Off || !pass || letting) return true; if (now >= Each) { wait.Enqueue(__0); most = Math.Max(most, wait.Count); return false; } now++; left++; return true; }
        }
        // somebody came or went: the game begins its look anew, so nobody leaves on the old one
        [HarmonyPatch(typeof(WorldPawnGC), nameof(WorldPawnGC.CancelGCPass))]
        static class Patch_Anew { static bool Prepare() => PlaidMod.Settings.speedDeaths; static void Prefix() { if (!letting && !pass && wait.Count > 0) Stay(); } }
    }
}
