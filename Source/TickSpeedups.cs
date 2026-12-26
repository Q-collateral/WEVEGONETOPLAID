using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Every tick the game copies each pawn's whole hediff list (Pawn_HealthTracker.HealthTick: tmpHediffs.AddRange),
    // then ticks the hediffs from that copy, so hediffs added or removed while ticking don't upset the loop. Your
    // pawns have ~2,400 hediffs; the copying alone was 2.75 of 60 seconds on the main thread (19 Dec, 12:31).
    // Here each pawn keeps its copy, and it is made again only when the hediff list changed since (the list, its length
    // and its change counter, which every add, remove or replace moves). The hediffs ticked, and their order, are
    // exactly those of the game's copy. Off the main thread, or if the setting is off, the game's own copy is used.
    // The same copy is made by Pawn_HealthTracker.HealthTickInterval (7.1% of tick time on the benchmark map); it
    // gets the same treatment.
    [HarmonyPatch]
    public static class HediffTickSnapshot
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.HealthTick));
            var iv = AccessTools.Method(typeof(Pawn_HealthTracker), "HealthTickInterval");
            if (iv != null) yield return iv;
        }
        sealed class Snap { public readonly List<Hediff> list = new List<Hediff>(); public List<Hediff> src; public int version = -1, count = -1; }
        static readonly ConditionalWeakTable<Pawn_HealthTracker, Snap> snaps = new ConditionalWeakTable<Pawn_HealthTracker, Snap>();
        static readonly AccessTools.FieldRef<List<Hediff>, int> versionOf = AccessTools.FieldRefAccess<List<Hediff>, int>("_version");
        static readonly FieldInfo tmpHediffs = AccessTools.Field(typeof(Pawn_HealthTracker), "tmpHediffs");
        static readonly MethodInfo addRange = AccessTools.Method(typeof(List<Hediff>), nameof(List<Hediff>.AddRange));
        static readonly MethodInfo getEnum = AccessTools.Method(typeof(List<Hediff>), nameof(List<Hediff>.GetEnumerator));
        public static long reused, copied; internal static bool applied;
        static bool OnMain => System.Threading.Thread.CurrentThread.ManagedThreadId == SpeedCaches.mainThread;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var list = code.ToList();
            // expected: ldsfld tmpHediffs ... callvirt AddRange (one), then ldsfld tmpHediffs ; callvirt GetEnumerator (one)
            int add = -1, en = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Calls(addRange)) { if (add >= 0) { Log.Warning("[Gone to Plaid] A health tick method copies its list twice; left unchanged."); return list; } add = i; }
                if (i + 1 < list.Count && list[i].LoadsField(tmpHediffs) && list[i + 1].Calls(getEnum)) { if (en >= 0) return list; en = i; }
            }
            if (add < 0 || en < 0 || en < add) { Log.Warning("[Gone to Plaid] A health tick method looks different in this game version; left unchanged."); return list; }   // not the code this was written for: leave it alone
            var self = AccessTools.Method(typeof(HediffTickSnapshot), nameof(Skip));
            var get = AccessTools.Method(typeof(HediffTickSnapshot), nameof(ListFor));
            list[add] = new CodeInstruction(OpCodes.Call, self).MoveLabelsFrom(list[add]).MoveBlocksFrom(list[add]);
            var ld = new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(list[en]).MoveBlocksFrom(list[en]);
            list[en] = new CodeInstruction(OpCodes.Call, get);
            list.Insert(en, ld);
            applied = true;
            return list;
        }

        // takes the place of tmpHediffs.AddRange(hediffSet.hediffs); the copy is made in ListFor instead
        public static void Skip(List<Hediff> tmp, IEnumerable<Hediff> src) { }

        public static List<Hediff> ListFor(Pawn_HealthTracker h)
        {
            var src = h.hediffSet.hediffs;
            var s = PlaidMod.Settings;
            if (!OnMain || (s != null && !s.speedHediffSnapshot))
            {
                var tmp = (List<Hediff>)tmpHediffs.GetValue(null);
                tmp.Clear(); tmp.AddRange(src); copied++; return tmp;   // the game's own way
            }
            var sn = snaps.GetOrCreateValue(h);
            int v = versionOf(src);
            if (!ReferenceEquals(sn.src, src) || sn.version != v || sn.count != src.Count)
            {
                sn.list.Clear(); sn.list.AddRange(src); sn.src = src; sn.version = v; sn.count = src.Count; copied++;
            }
            else reused++;
            return sn.list;
        }
    }

    // Ancient release traps (Building_TrapReleaseEntity) check every pawn on the map every 60 ticks: not
    // psychologically invisible, hostile to the trap, and within 20 cells. On a large map: 186 traps x 396 pawns, and
    // the invisibility test walks each pawn's hediffs (2.3 of 60 seconds on 19 Dec). The three tests have no side
    // effects, so here the cheap distance test runs first and a pawn further than 20 cells is rejected at once. The
    // pawns that pass, and so the trap's behaviour, are the same.
    [HarmonyPatch]
    static class TrapReleaseDistanceFirst
    {
        static MethodInfo target;
        static bool Prepare()
        {
            foreach (var m in AccessTools.GetDeclaredMethods(typeof(Building_TrapReleaseEntity)))
            {
                if (m.IsStatic || m.ReturnType != typeof(bool) || !m.Name.Contains("<Tick>")) continue;
                var ps = m.GetParameters(); if (ps.Length != 1 || ps[0].ParameterType != typeof(Pawn)) continue;
                // only the test written for: IsPsychologicallyInvisible, HostileTo, DistanceTo ... 20
                var ins = PatchProcessor.GetOriginalInstructions(m);
                bool inv = ins.Any(c => c.operand is MethodInfo mi && mi.Name == "IsPsychologicallyInvisible");
                bool dist = ins.Any(c => c.operand is MethodInfo mi && mi.Name == "DistanceTo");
                bool twenty = ins.Any(c => c.opcode == OpCodes.Ldc_R4 && c.operand is float f && f == 20f);
                if (inv && dist && twenty) { target = m; return true; }
            }
            return false;
        }
        static MethodBase TargetMethod() => target;
        static bool Prefix(Building_TrapReleaseEntity __instance, Pawn __0, ref bool __result)
        {
            var s = PlaidMod.Settings; if (s != null && !s.speedTrapCheck) return true;
            if (__0 != null && __0.Position.DistanceTo(__instance.Position) > 20f) { __result = false; return false; }
            return true;
        }
    }
}
