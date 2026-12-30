using System;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // Animals check for large fires to run from every time they look for something to do. The game's check first
    // makes a closure (an object for its region walk) and only then looks whether there are enough fires on the map
    // at all, which there almost never are: on the benchmark map, about 100 MB of these objects every 2 minutes. Here
    // that same "not enough fires" answer is given before anything is made; otherwise the game's own check runs.
    [HarmonyPatch(typeof(FleeUtility), nameof(FleeUtility.FleeLargeFireJob))]
    public static class FleeFireEarlyOut
    {
        public static long skipped;
        static bool Prepare() => PlaidMod.Settings.speedNoAllocChecks;

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(Pawn pawn, int minFiresNearbyToFlee, ref Job __result)
        {
            var map = pawn?.Map;
            if (map == null) return true;   // the game's own way, errors included
            if (map.listerThings.ThingsInGroup((ThingRequestGroup)25).Count >= minFiresNearbyToFlee) return true;   // 25: fire
            __result = null; skipped++;
            return false;
        }
    }

    // "Are enemies nearby" (used by idle pawns, animals and many job givers) made a closure and two delegates on every
    // call before walking the nearby regions. Here the same walk, with the same region rules and the same counting,
    // uses one reusable set per thread.
    [HarmonyPatch(typeof(PawnUtility), nameof(PawnUtility.EnemiesAreNearby))]
    public static class EnemiesNearbyNoAlloc
    {
        sealed class State
        {
            public Pawn pawn; public float maxDistance; public int maxCount, count; public bool invisible; public TraverseParms tp; public Thing hit;
            public readonly RegionEntryPredicate entry; public readonly RegionProcessor proc;
            public State()
            {
                entry = (from, to) => to.Allows(tp, false);
                proc = r =>
                {
                    var list = r.ListerThings.ThingsInGroup((ThingRequestGroup)16);   // 16: attack targets
                    for (int i = 0; i < list.Count; i++)
                    {
                        var t = list[i];
                        if (maxDistance > 0f && !t.Position.InHorDistOf(pawn.Position, maxDistance)) continue;
                        if (!t.HostileTo(pawn)) continue;
                        if (!invisible && t is Pawn p && p.IsPsychologicallyInvisible()) continue;
                        count++; hit = t;
                    }
                    return count >= maxCount;
                };
            }
        }
        [ThreadStatic] static State state;
        [ThreadStatic] static bool busy;
        public static long calls;
        static bool Prepare() => PlaidMod.Settings.speedNoAllocChecks;

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(Pawn pawn, int regionsToScan, bool passDoors, float maxDistance, int maxCount, bool invisible, ref bool __result)
        {
            if (busy || pawn == null) return true;
            bool calm = passDoors && maxCount >= 1 && regionsToScan != 24 && EnemiesNear.Calm(pawn, regionsToScan); if (calm && (++EnemiesNear.turn & 63) != 0 && !EnemiesNear.Every) { __result = false; calls++; return false; }
            busy = true;
            try
            {
                var s = state ??= new State();
                s.pawn = pawn; s.maxDistance = maxDistance; s.maxCount = maxCount; s.invisible = invisible; s.count = 0;
                s.tp = !passDoors
                    ? TraverseParms.For(pawn, (Danger)3, (TraverseMode)0, false, false, false, true)
                    : TraverseParms.For((TraverseMode)1, (Danger)3, false, false, false, true, false);
                RegionTraverser.BreadthFirstTraverse(pawn.Position, pawn.Map, s.entry, s.proc, regionsToScan, (RegionType)14);
                __result = s.count >= maxCount; if (calm) { EnemiesNear.compared++; if (__result) EnemiesNear.Wrong(pawn, regionsToScan, s.hit); }
                calls++;
                return false;
            }
            finally { busy = false; var s = state; if (s != null) { s.pawn = null; s.hit = null; s.tp = default; } }   // don't keep the pawn (and its map) alive
        }
    }
}
