using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // River deltas. Every 30 to 70 tiles an arm splits in two, until it reaches the sea or the edge of the map. The game first makes all of them and then takes out every arm that ends within 25 tiles of another one, with everything that grew from it. The arms
    // double each time: a thousand on a small map, a million on 1000 x 1000, and on 7000 x 7000 a number with thirty digits (30 GB were full after three minutes, and it would never have ended). Here an arm is looked at before it splits: when another one
    // ends within 25 tiles it stops there, and what the game would have thrown away is never made. The splitting itself, the angles, lengths and widths are the game's own code, and the order is the one in which the game takes them out,
    // so the same kind of delta comes out. The dice fall in another order, so maps up to 500 across, where the game's way is quick, are left to the game and stay as they are without the mod.
    public static class RiverGrow
    {
        public static int UpTo = 500; const float Near = 25f; [ThreadStatic] static bool single, grown; public static long deltas, arms, stopped; public static double ms;
        public static string Report() => deltas == 0 ? "" : $"river deltas: {deltas:N0} with {arms:N0} arms, {stopped:N0} of them ended at another one, {ms:0} ms"; public static void Zero() { deltas = arms = stopped = 0; ms = 0; }

        [HarmonyPatch(typeof(TileMutatorWorker_RiverDelta), "SplitRiver")]
        static class Patch_Split
        {
            static bool Prepare() => PlaidMod.Settings.speedMaking;
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(TileMutatorWorker_RiverDelta __instance, Map __0, RiverNode __1, float __2)
            {
                if (single) return depth++ == 0;      // one arm splits once; what comes out of it waits for its turn
                if (__0 == null || Math.Max(__0.Size.x, __0.Size.z) <= UpTo) return true; Grow(__instance, __0, __1, __2); return false;
            }
        }
        [ThreadStatic] static int depth; static readonly Action<TileMutatorWorker_RiverDelta, Map, RiverNode, float> split = AccessTools.MethodDelegate<Action<TileMutatorWorker_RiverDelta, Map, RiverNode, float>>(AccessTools.Method(typeof(TileMutatorWorker_RiverDelta), "SplitRiver"));
        [HarmonyPatch(typeof(TileMutatorWorker_RiverDelta), "MergeNearbyNodes")]
        static class Patch_Merge { static bool Prepare() => PlaidMod.Settings.speedMaking; [HarmonyPriority(Priority.First)] static bool Prefix() { bool done = grown; grown = false; return !done; } }

        static void Grow(TileMutatorWorker_RiverDelta r, Map map, RiverNode root, float angle)
        {
            var sw = Stopwatch.StartNew(); var ends = new Dictionary<(int, int), List<Vector3>>(); var wait = new Queue<RiverNode>(); wait.Enqueue(root); int n = 0, s = 0; int Box(float v) => Mathf.FloorToInt(v / Near);
            try
            {
                while (wait.Count > 0)
                {
                    var a = wait.Dequeue(); n++; int bx = Box(a.end.x), bz = Box(a.end.z); float best = Near * Near; bool near = false; Vector3 at = default;
                    for (int z = bz - 1; z <= bz + 1; z++) for (int x = bx - 1; x <= bx + 1; x++) if (ends.TryGetValue((x, z), out var l)) foreach (var e in l) { float d = (a.end - e).sqrMagnitude; if (d < best) { best = d; near = true; at = e; } }
                    if (near) { a.end = at; s++; continue; }
                    if (!ends.TryGetValue((bx, bz), out var here)) ends[(bx, bz)] = here = new List<Vector3>(); here.Add(a.end);
                    single = true; depth = 0; split(r, map, a, angle); single = false; foreach (var c in a.childNodes.InRandomOrder()) wait.Enqueue(c);
                }
            }
            finally { single = false; }
            grown = true; deltas++; arms += n; stopped += s; ms += sw.Elapsed.TotalMilliseconds;
        }
    }
}
