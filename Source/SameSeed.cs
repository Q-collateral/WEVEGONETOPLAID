using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // The same seed gave other ancient dangers, ruins and junk after every start of the game: the dice for them are thrown from Map.NextGenSeed, and that mixes place, count and seed of the world with
    // System.HashCode, which .NET starts from another random number in every program. The rooms of ancient ruins do the same. Here the same three numbers are mixed the same way every time.
    public static class SameSeed
    {
        static int Mix(uint h) { h ^= h >> 16; h *= 0x85ebca6b; h ^= h >> 13; h *= 0xc2b2ae35; h ^= h >> 16; return (int)h; }
        static uint Add(uint h, int v) { uint k = (uint)v * 0xcc9e2d51; k = k << 15 | k >> 17; h ^= k * 0x1b873593; h = h << 13 | h >> 19; return h * 5 + 0xe6546b64; }
        public static int Two(int a, int b) => Mix(Add(Add(0x504c4149, a), b));
        public static int Three(int a, int b, int c) => Mix(Add(Add(Add(0x504c4149, a), b), c));

        [HarmonyPatch]
        static class Patch_Seeds
        {
            static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.PropertyGetter(typeof(Map), nameof(Map.NextGenSeed)); yield return AccessTools.Method(typeof(LayoutWorker), "FillAllRooms"); }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase __originalMethod)
            {
                int n = 0; var l = code.ToList();
                foreach (var c in l) if (c.operand is MethodInfo m && m.DeclaringType == typeof(HashCode) && m.Name == nameof(HashCode.Combine) && m.GetParameters().All(p => p.ParameterType == typeof(int)) && m.GetParameters().Length is 2 or 3) { c.operand = AccessTools.Method(typeof(SameSeed), m.GetParameters().Length == 2 ? nameof(Two) : nameof(Three)); n++; }
                if (n == 0) Log.Warning("[Gone to Plaid] " + __originalMethod.DeclaringType?.Name + "." + __originalMethod.Name + " looks different in this game version; the same seed can give other ruins after every start."); return l;
            }
        }
    }

    // River deltas: every arm splits in two until it reaches the sea or the edge, and arms that end near another one are taken out of the list again, one at a time. Every time the list is searched from the
    // front and everything behind moved up. On a map of 1000 x 1000 that is about a million arms and 19 minutes. Here they are only noted and taken out together at the end: the same arms stay, in the same order.
    public static class RiverArms
    {
        [ThreadStatic] static HashSet<RiverNode> gone; [ThreadStatic] static List<RiverNode> from; public static long arms, taken;
        static bool Later(List<RiverNode> list, RiverNode node) { if (gone == null || from != null && !ReferenceEquals(from, list)) return list.Remove(node); from = list; return gone.Add(node); }
        [HarmonyPatch(typeof(TileMutatorWorker_RiverDelta), "MergeNearbyNodes")]
        static class Patch_Merge
        {
            static void Prefix() { gone = new HashSet<RiverNode>(ReferenceEqualityComparer.Instance); from = null; }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                int n = 0; var l = code.ToList(); foreach (var c in l) if (c.operand is MethodInfo m && m.Name == "Remove" && m.DeclaringType == typeof(List<RiverNode>)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(RiverArms), nameof(Later)); n++; }
                if (n != 1) Log.Warning("[Gone to Plaid] TileMutatorWorker_RiverDelta.MergeNearbyNodes looks different in this game version; river deltas on large maps stay slow."); return l;
            }
            static Exception Finalizer(Exception __exception) { var g = gone; var l = from; gone = null; from = null; if (l != null) { arms += l.Count; taken += g.Count; l.RemoveAll(g.Contains); } return __exception; }
        }
    }

    // Somebody without a nickname is shown by his first or his last name. Which one it is comes from the same function of .NET, so after every start of the game half of these people were called by their other name, and as names mustn't come up twice, new people got other names too.
    // Here it is decided by the letters of the name alone.
    [HarmonyPatch(typeof(NameTriple), nameof(NameTriple.Nick), MethodType.Getter)]
    static class SameName
    {
        static readonly AccessTools.FieldRef<NameTriple, string> nick = AccessTools.FieldRefAccess<NameTriple, string>("nickInt");
        static bool Prefix(NameTriple __instance, ref string __result)
        {
            string n = nick(__instance); if (!string.IsNullOrEmpty(n)) { __result = n; return false; } string f = __instance.First, l = __instance.Last; if (l == "") { __result = f; return false; } if (f == "") { __result = l; return false; }
            uint h = 2166136261; foreach (char c in f) h = (h ^ c) * 16777619; h = (h ^ 32) * 16777619; foreach (char c in l) h = (h ^ c) * 16777619; h ^= h >> 15; __result = (h & 1) != 0 ? f : l; return false;
        }
    }
}
