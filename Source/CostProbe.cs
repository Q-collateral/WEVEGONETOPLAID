using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Verse;
using Verse.AI;

namespace GoneToPlaid.Benchmark
{
    // What a single call of a patched method costs in the running game, with each way of patching it by itself, with and without a recording. (In the fight of
    // 2026-12-24 every nearest search cost 20 millionths of a second more than what happens inside it; not so outside the game.) Asked once, after the last measured run.
    public static class CostProbe
    {
        const string Id = "wevegone.toplaid.costprobe";
        static readonly Predicate<Thing> no = t => false; static IntVec3 at; static Map map; static List<Thing> few;
        [MethodImpl(MethodImplOptions.NoInlining)] static int Own(int x) => x + 1;
        static void Empty() { } static void EmptyFin() { } static void ClockPre(out long __state) => __state = Stopwatch.GetTimestamp(); static void ClockPost(long __state) { spent += Stopwatch.GetTimestamp() - __state; } static long spent; static int sum;
        static bool Args(IntVec3 center, IEnumerable searchSet, float maxDistance, Predicate<Thing> validator, Func<Thing, float> priorityGetter, bool lookInHaulSources, ref Thing __result, bool __runOriginal) => true;
        static void Search(int n) { for (int i = 0; i < n; i++) GenClosest.ClosestThing_Global(at, few, 9999f, no, null, false); }
        static void Reach(int n) { for (int i = 0; i < n; i++) GenClosest.ClosestThingReachable(at, map, ThingRequest.ForUndefined(), PathEndMode.Touch, TraverseParms.For(TraverseMode.PassDoors), 9999f, no, few, 0, -1, true); }
        static void Mine(int n) { for (int i = 0; i < n; i++) sum += Own(i); }
        static void Clock(int n) { for (int i = 0; i < n; i++) spent += Stopwatch.GetTimestamp(); }
        static void ThreadNo(int n) { for (int i = 0; i < n; i++) sum += System.Threading.Thread.CurrentThread.ManagedThreadId; }
        static double Time(Action<int> a) { a(400); System.Threading.Thread.Sleep(120); a(400); var r = new double[5]; for (int k = 0; k < 5; k++) { long t = Stopwatch.GetTimestamp(); a(2000); r[k] = (Stopwatch.GetTimestamp() - t) * 1e9 / Stopwatch.Frequency / 2000; } Array.Sort(r); return r[2]; }

        public static string Run(Map m)
        {
            var sb = new StringBuilder("      WHAT ONE CALL COSTS IN THE GAME, billionths of a second (a search through 6 things that finds nothing)\n        " + new string(' ', 62) + "not recording   recording\n");
            try
            {
                map = m; few = m.mapPawns.AllPawnsSpawned.Take(6).Select(p => (Thing)p).ToList(); at = few[0].Position; var h = new Harmony(Id); var search = AccessTools.Method(typeof(GenClosest), nameof(GenClosest.ClosestThing_Global)); var own = AccessTools.Method(typeof(CostProbe), nameof(Own)); HarmonyMethod H(string n) => new HarmonyMethod(typeof(CostProbe), n); void Off() { h.Unpatch(search, HarmonyPatchType.All, Id); h.Unpatch(own, HarmonyPatchType.All, Id); }
                var all = new (string what, Action set, Action<int> run)[]
                {
                    ("the clock itself", null, Clock), ("the thread's number", null, ThreadNo), ("a small method of the mod", null, Mine), ("  with an empty prefix", () => h.Patch(own, prefix: H(nameof(Empty))), Mine), ("  with a clock around it (prefix, postfix)", () => h.Patch(own, prefix: H(nameof(ClockPre)), postfix: H(nameof(ClockPost))), Mine), ("  with a clock and a finalizer", () => h.Patch(own, prefix: H(nameof(ClockPre)), finalizer: H(nameof(ClockPost))), Mine),
                    ("nearest search, as it is", null, Search), ("  with an empty prefix", () => h.Patch(search, prefix: H(nameof(Empty))), Search), ("  with a prefix that gets everything", () => h.Patch(search, prefix: H(nameof(Args))), Search), ("  with a clock around it (prefix, postfix)", () => h.Patch(search, prefix: H(nameof(ClockPre)), postfix: H(nameof(ClockPost))), Search), ("  with an empty finalizer", () => h.Patch(search, finalizer: H(nameof(EmptyFin))), Search), ("  with a clock and a finalizer (as on 2026-12-24)", () => h.Patch(search, prefix: H(nameof(ClockPre)), finalizer: H(nameof(ClockPost))), Search), ("nearest search, everything taken out again", null, Search), ("nearest one he can reach (its call was changed)", null, Reach),
                };
                var got = new double[all.Length, 2];
                for (int r = 0; r < 2; r++)
                {
                    if (r == 1 && !Recorder.Start("costprobe")) break;
                    try { for (int i = 0; i < all.Length; i++) { PawnTableLog.Step("what a call costs: " + all[i].what.Trim()); try { all[i].set?.Invoke(); got[i, r] = Time(all[i].run); } finally { Off(); } } } finally { if (r == 1) Recorder.Stop(); }
                }
                for (int i = 0; i < all.Length; i++) sb.AppendLine($"        {all[i].what,-62}{got[i, 0],13:N0}{got[i, 1],12:N0}");
            }
            catch (Exception e) { sb.AppendLine("        failed: " + e); }
            map = null; few = null; return sb.ToString();
        }
    }
}
