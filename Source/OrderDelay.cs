using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using HarmonyLib;
using UnityEngine;
using Verse;
using Verse.AI;

namespace GoneToPlaid.Benchmark
{
    // How long it takes from an order to the first step. Only while "Measure mouse and orders" is switched on. For each order given to a colonist: when his job began, when he asked for the way, when he had it, and when he stood on another tile; in ticks and in
    // thousandths of a second while the game wasn't paused, with what a tick and a picture took meanwhile. One line for each order in OrderDelays.txt.
    public static class OrderDelay
    {
        sealed class Order { public Pawn pawn; public Job job; public string what; public int tick, far, jobT = -1, askT = -1, wayT = -1, stepT = -1, pictures; public double ms, jobMs, askMs, wayMs, stepMs, longest, left; public IntVec3 at; public bool drafted, moving; public TimeSpeed speed; public PathRequest old; }
        static readonly List<Order> open = new List<Order>(); static long last; static bool head; static bool On => PlaidMod.Settings.measureMouse && !Bench.Running;
        public static string FilePath => Path.Combine(Bench.Folder, "OrderDelays.txt"); public static void Forget() => open.Clear();

        [HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryTakeOrderedJob))]
        static class Patch_Order
        {
            static void Prefix(Pawn ___pawn, out PathRequest __state) => __state = On ? ___pawn?.pather?.curPathRequest : null;
            static void Postfix(Pawn ___pawn, Job job, bool __result, bool requestQueueing, PathRequest __state)
            {
                if (!On || !__result || requestQueueing || ___pawn == null || !___pawn.Spawned || open.Count >= 40) return; var p = ___pawn; var f = p.pather; int far = job != null && job.targetA.IsValid ? (int)(job.targetA.Cell - p.Position).LengthHorizontal : 0;
                open.RemoveAll(x => x.pawn == p); open.Add(new Order { pawn = p, job = job, what = job?.def?.defName ?? "?", tick = GenTicks.TicksGame, far = far, at = p.Position, drafted = p.Drafted, moving = f != null && f.Moving, left = f != null && f.Moving ? f.nextCellCostLeft : 0, speed = Find.TickManager.CurTimeSpeed, old = __state });
            }
        }
        [HarmonyPatch(typeof(Root_Play), nameof(Root_Play.Update))]
        static class Patch_Picture
        {
            static void Postfix()
            {
                long now = Stopwatch.GetTimestamp(); double ms = last == 0 ? 0 : (now - last) * 1e3 / Stopwatch.Frequency; last = now; if (open.Count == 0) return; bool stands = Find.TickManager == null || Find.TickManager.Paused; int t = GenTicks.TicksGame;
                for (int i = open.Count - 1; i >= 0; i--)
                {
                    var o = open[i]; var p = o.pawn; if (!stands) { o.ms += ms; o.pictures++; o.longest = Math.Max(o.longest, ms); } if (p == null || !p.Spawned || p.jobs == null) { open.RemoveAt(i); continue; } var f = p.pather;
                    if (o.jobT < 0 && p.CurJob == o.job) { o.jobT = t - o.tick; o.jobMs = o.ms; } if (o.askT < 0 && o.jobT >= 0 && f != null && f.Moving) { o.askT = t - o.tick; o.askMs = o.ms; } if (o.wayT < 0 && o.askT >= 0 && f.curPath != null && (f.curPathRequest == null || !ReferenceEquals(f.curPathRequest, o.old))) { o.wayT = t - o.tick; o.wayMs = o.ms; }
                    if (p.Position != o.at && o.wayT >= 0) { o.stepT = t - o.tick; o.stepMs = o.ms; Write(o, "went"); open.RemoveAt(i); } else if (o.jobT >= 0 && p.CurJob != o.job) { Write(o, "job over"); open.RemoveAt(i); } else if (o.ms > 20000) { Write(o, "still standing"); open.RemoveAt(i); }
                }
            }
        }
        static void Write(Order o, string end)
        {
            try
            {
                var m = o.pawn.Map; int ticks = Math.Max(1, GenTicks.TicksGame - o.tick); if (!head) { head = true; File.AppendAllText(FilePath, "\ntime\tmap\tpawns\tspeed\torder\ttiles_away\tdrafted\twas_walking\tcost_left_on_tile\tjob_began\tasked_for_way\thas_way\tfirst_step (ticks/ms)\tend\tms_per_tick\tms_per_picture\tlongest_picture\n"); }
                string F(int t, double ms) => t < 0 ? "-" : $"{t}/{ms:0}"; File.AppendAllText(FilePath, $"{DateTime.Now:HH:mm:ss}\t{m?.Size.x}x{m?.Size.z}\t{m?.mapPawns.AllPawnsSpawnedCount}\t{o.speed}\t{o.what}\t{o.far}\t{o.drafted}\t{o.moving}\t{o.left:0}\t{F(o.jobT, o.jobMs)}\t{F(o.askT, o.askMs)}\t{F(o.wayT, o.wayMs)}\t{F(o.stepT, o.stepMs)}\t{end}\t{o.ms / ticks:0.0}\t{o.ms / Math.Max(1, o.pictures):0.0}\t{o.longest:0}\n");
            }
            catch { }
        }
    }
}
