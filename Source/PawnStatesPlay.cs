using HarmonyLib;
using Verse;
using Verse.Profile;
using GoneToPlaid.Benchmark;

namespace GoneToPlaid
{
    // Starts the table of pawn states (PawnStates) with a game's first tick, compares it with the game every 2,000 ticks and
    // ends it with the game. A map that is removed gives its numbers back.
    public static class PawnStatesPlay
    {
        const int CheckTicks = 2000;
        static int newGames; static System.WeakReference<Game> game = new System.WeakReference<Game>(null);
        public static bool Wanted => PlaidMod.Settings.speedPawnStates;

        [HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
        static class Patch_Tick
        {
            [HarmonyPriority(Priority.First)]
            static void Prefix(TickManager __instance)
            {
                var g = Current.Game; if (g == null) return;
                if (!game.TryGetTarget(out var was) || !ReferenceEquals(was, g)) { game.SetTarget(g); newGames++; if (PawnStates.Mode == 0) PawnStates.End(); ListCopies.NewGame(); }
                if (PawnStates.Mode == 0 && !Wanted && PawnStates.On) PawnStates.End();
                if (PawnStates.Mode != 0 || !Wanted || !PawnStates.Installed || PawnStates.Problem != "") return;
                if (!PawnStates.On) PawnStates.Begin(); else if (__instance.TicksGame % CheckTicks == 0) PawnStates.Check();
            }
        }

        [HarmonyPatch(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld))]
        static class Patch_GameEnds { static void Prefix() { PawnStates.End(); game.SetTarget(null); ListCopies.NewGame(); } }

        [HarmonyPatch(typeof(Game), nameof(Game.DeinitAndRemoveMap))]
        static class Patch_MapGone
        {
            static void Prefix(Map __0, out MapPawns __state) => __state = __0?.mapPawns;
            static void Postfix(MapPawns __state) => PawnStates.MapGone(__state);
        }
    }
}
