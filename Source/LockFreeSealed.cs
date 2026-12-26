using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // Lag: GetComp<T>() on any thing with 3 or more comps asks GenTypes.IsSealedWithCache(typeof(T)), and that method
    // takes a lock on one shared dictionary for every call, only to look up t.IsSealed. Pawns, doors and most
    // buildings go through it many times per tick: every door a reachability search crosses calls HostileTo, which
    // calls GetComp. Pawn rendering (Power Armor Platform's helmet patch) and Waylith's door path-cost job call it
    // from other threads at the same time, so the lock is contended and the main thread waits.
    // A dotnet-trace of your colony (19 Dec, lag-103812) had the main thread spending 49 of 60 seconds waiting on this lock,
    // mostly from colonists' work searches (JobGiver_Work > ClosestThing_Global > CanReach > Region.Allows > HostileTo).
    // The cache only stores t.IsSealed, a fixed property of the type that the runtime already answers quickly, so here the
    // method returns t.IsSealed directly with no lock. Every result is the same as before.
    [HarmonyPatch]
    public static class LockFreeSealed
    {
        static MethodBase TargetMethod() => AccessTools.Method(typeof(GenTypes), "IsSealedWithCache", new[] { typeof(Type) });

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> original)
        {
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Callvirt, AccessTools.PropertyGetter(typeof(Type), nameof(Type.IsSealed)));
            yield return new CodeInstruction(OpCodes.Ret);
        }
    }
}
