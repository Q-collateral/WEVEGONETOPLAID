using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // How far a walking pawn is between two tiles. The game works that out twice in every tick, looking for a wall or a door on the next tile
    // each time, but only drawing asks for it: once for each picture and only for pawns in view. At top speed that is one time in 24. Here it is
    // worked out when it is asked for, by the game's own method. A pawn waiting at a door keeps the number it had, as in the game.
    public static class StepWhenSeen
    {
        public static long left, asked, compared, differs; public static double furthest; public static long doors, others; public static bool Check; public static void Zero() { left = asked = compared = differs = doors = others = 0; first = ""; furthest = 0; }
        static readonly MethodInfo set = AccessTools.Method(typeof(Pawn_PathFollower), "TrySetMovePercent"); static readonly Action<Pawn_PathFollower> Set = set == null ? null : AccessTools.MethodDelegate<Action<Pawn_PathFollower>>(set);
        static readonly AccessTools.FieldRef<Pawn_PathFollower, float> Cached = AccessTools.FieldRefAccess<Pawn_PathFollower, float>("cachedMovePercentage");
        static string first = ""; static bool On => MapWork.Has(MapWork.Steps); static bool put; internal static bool InUse => On && put && PlaidMod.Settings.speedSteps;      // (put: left out of the ticks in the game that runs now)
        static void Later(Pawn_PathFollower f) { if (On && !Check) left++; else Set(f); }      // (while it is compared, both: the ticks as in the game, and once more when drawn)
        static float Now(Pawn_PathFollower f) { if (On && UnityData.IsInMainThread) { asked++; if (Check) { float was = Cached(f); Set(f); compared++; float d = Math.Abs(Cached(f) - was); var p = f.pawn; if (d > 0 && f.nextCell != p.Position) { differs++; furthest = Math.Max(furthest, d); if (p.Spawned && f.nextCell.InBounds(p.Map) && f.nextCell.GetEdifice(p.Map) != null) doors++; else { others++; if (first == "") first = $"; first: {p} from {p.Position} to {f.nextCell}: {was:0.000}, when drawn {Cached(f):0.000}"; } } } else Set(f); } return Cached(f); }
        [HarmonyPatch(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.PatherTick))]
        static class Patch_Tick
        {
            static bool Prepare() => PlaidMod.Settings.speedSteps && Set != null;
            // at the start of a tick and at its end
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); int n = 0; foreach (var c in l) if (c.Calls(set)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(StepWhenSeen), nameof(Later)); n++; } if (n != 2) throw new Exception("how far a step is looks different than expected (" + n + " times)"); put = true; return l;
            }
        }
        // everyone who asks, other mods included
        [HarmonyPatch(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.MovePercentage), MethodType.Getter)]
        static class Patch_Ask { static bool Prepare() => PlaidMod.Settings.speedSteps && Set != null; static bool Prefix(Pawn_PathFollower __instance, ref float __result) { __result = Now(__instance); return false; } }
        [HarmonyPatch(typeof(PawnTweener), "TweenedPosRoot")]
        static class Patch_Draw
        {
            static bool Prepare() => PlaidMod.Settings.speedSteps && Set != null;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Crowd.Replace(code, "the place between two tiles", (AccessTools.PropertyGetter(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.MovePercentage)), new[] { new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(StepWhenSeen), nameof(Now))) }));
        }
        public static string Report() => $"steps between two tiles: {(On ? "worked out when drawn" : "the game's way")}, left out in ticks {left:N0} times, asked for {asked:N0} times" + (compared > 0 ? $"; compared {compared:N0}, drawn elsewhere {differs}, of them at a door that had just opened or closed {doors}, others {others}{first}; at most {furthest:0.00} of a tile" : "");
    }

    // Is a part of a pawn to be made anew? Every part (body, head, each piece of clothing) has a mark for that. For every picture the game goes
    // through all parts of every pawn in view and looks at the marks, on the main thread and again on the other cores. In the whole game only a
    // developer's window ever sets one: clothes, wounds and hair throw all parts away instead, which is noticed before. So nobody looks any
    // more, unless that window was opened or another mod sets the mark; then it is the game's way again.
    public static class PartMarks
    {
        static readonly FieldInfo mark = AccessTools.Field(typeof(PawnRenderNode), nameof(PawnRenderNode.requestRecache)); static readonly MethodInfo asks = AccessTools.PropertyGetter(typeof(PawnRenderNode), nameof(PawnRenderNode.RecacheRequested));
        internal static FieldInfo[] Watched => new[] { mark };
        static bool looked, needed = true; static string why = ""; public static bool Check; public static long compared, wrong; public static void Zero() { compared = wrong = 0; }
        static void Look()
        {
            looked = true; try
            {
                var other = CodeScan.Writers(new[] { mark }).Where(m => m.DeclaringType != typeof(Dialog_DebugRenderTree) && !(m.DeclaringType?.DeclaringType == typeof(PawnRenderTree) && m.Name.Contains("ParallelPreDraw"))).ToList();
                var own = GenTypes.AllTypes.Where(t => t.IsSubclassOf(typeof(PawnRenderNode)) && AccessTools.DeclaredPropertyGetter(t, nameof(PawnRenderNode.RecacheRequested)) != null).ToList(); var info = Harmony.GetPatchInfo(asks);
                needed = other.Count > 0 || own.Count > 0 || info != null; if (needed) { why = other.Count > 0 ? Benchmark.PawnWatch.Name(other[0]) : own.Count > 0 ? own[0].FullName : "a patch"; Log.Message("[Gone to Plaid] Parts of pawns are looked through for every picture as in the base game, because of " + why); }
            }
            catch (Exception e) { needed = true; why = e.Message; }
        }
        static bool Asked(PawnRenderNode n)
        {
            if (needed || !MapWork.Has(MapWork.Marks)) return n.RecacheRequested; if (Check) { System.Threading.Interlocked.Increment(ref compared); if (n.RecacheRequested) { System.Threading.Interlocked.Increment(ref wrong); return true; } } return false;
        }
        [HarmonyPatch]
        static class Patch_Asks
        {
            static bool Prepare() { if (!PlaidMod.Settings.speedPartMarks) return false; if (!looked) Look(); return !needed; }
            static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(PawnRenderNode), nameof(PawnRenderNode.EnsureInitialized)); yield return AccessTools.Method(typeof(PawnRenderTree), nameof(PawnRenderTree.ParallelPreDraw)); }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => Crowd.Replace(code, "marks on parts of pawns", (asks, new[] { new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PartMarks), nameof(Asked))) }));
        }
        [HarmonyPatch(typeof(Dialog_DebugRenderTree), MethodType.Constructor, new[] { typeof(Pawn) })]
        static class Patch_Window { static bool Prepare() => PlaidMod.Settings.speedPartMarks && AccessTools.Constructor(typeof(Dialog_DebugRenderTree), new[] { typeof(Pawn) }) != null; static void Prefix() { needed = true; why = "the developer's window"; } }
        public static string Report() => $"marks on parts of pawns: {(needed ? "looked at as in the game" + (why == "" ? "" : " because of " + why) : MapWork.Has(MapWork.Marks) ? "not looked at, nobody sets them" : "the game's way")}" + (compared > 0 ? $"; compared {compared:N0}, wrong {wrong}" : "");
    }
}
