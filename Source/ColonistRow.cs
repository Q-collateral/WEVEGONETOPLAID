using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // In developer mode the game draws its row of small buttons over the top of the portraits (the buttons end 28 pixels from the top, the portraits begin at 21). With the buttons there, the portraits begin below them.
    public static class ColonistRow
    {
        static bool dev; static float Top(float usual) { dev = Prefs.DevMode; return dev ? 34f : usual; }
        [HarmonyPatch]
        static class Patch_Top
        {
            static IEnumerable<MethodBase> TargetMethods() => AccessTools.GetDeclaredMethods(typeof(ColonistBarDrawLocsFinder)).Where(m => m.Name == "CalculateDrawLocs");
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) { foreach (var c in code) { yield return c; if (c.opcode == OpCodes.Ldc_R4 && c.operand is float f && f == 21f) yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ColonistRow), nameof(Top))); } }
        }
        // the places are only worked out again when somebody joins or leaves, so also when developer mode was switched
        [HarmonyPatch(typeof(ColonistBar), nameof(ColonistBar.ColonistBarOnGUI))]
        static class Patch_Switched { static void Prefix(ColonistBar __instance) { if (Prefs.DevMode != dev) { dev = Prefs.DevMode; __instance.MarkColonistsDirty(); } } }
    }

    // The portraits are put together anew whenever somebody joins, dies or picks up a dead colonist. For the last of these the game asks every pawn on the map what he carries, animals too: 15,900 of them on 7000 x 7000, 15 to 25 ms. A dead body that somebody picks up or
    // puts down is told to the row anyway (ThingOwner.NotifyColonistBarIfColonistCorpse), so those are remembered, and only who carries one of them is asked.
    public static class BodiesCarried
    {
        static readonly HashSet<Corpse> held = new HashSet<Corpse>(); static readonly List<Corpse> gone = new List<Corpse>(); static readonly List<Pawn> who = new List<Pawn>(); static Game of; public static long made, asked; public static void Zero() => made = asked = 0; public static string Report() => made == 0 ? "" : $"the row of portraits put together {made:N0} times, asked who carries a dead one {asked:N0} times";
        public static void Forget() { held.Clear(); gone.Clear(); who.Clear(); of = null; }
        [HarmonyPatch(typeof(ThingOwner), "NotifyColonistBarIfColonistCorpse")]
        static class Patch_Told { static bool Prepare() => PlaidMod.Settings.speedListCopies; static void Prefix(Thing __0) { if (__0 is Corpse c && of != null) held.Add(c); } }
        public static IReadOnlyList<Pawn> Who(MapPawns m)
        {
            made++; if (!ReferenceEquals(of, Current.Game)) { Forget(); of = Current.Game; foreach (var map in Find.Maps) foreach (var p in map.mapPawns.AllPawnsSpawned) if (p.carryTracker?.CarriedThing is Corpse c) held.Add(c); }
            who.Clear(); gone.Clear(); foreach (var c in held) { if (!(c.ParentHolder is Pawn_CarryTracker t)) { gone.Add(c); continue; } asked++; if (t.pawn != null && t.pawn.Spawned && ReferenceEquals(t.pawn.Map?.mapPawns, m)) who.Add(t.pawn); } foreach (var c in gone) held.Remove(c); return who;
        }
        [HarmonyPatch(typeof(ColonistBar), "CheckRecacheEntries")]
        static class Patch_Row
        {
            static bool Prepare() => PlaidMod.Settings.speedListCopies;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); var all = AccessTools.PropertyGetter(typeof(MapPawns), nameof(MapPawns.AllPawnsSpawned)); int k = l.FindIndex(c => c.Calls(all)); if (k < 0 || l.FindLastIndex(c => c.Calls(all)) != k || !l.Skip(k).Take(14).Any(c => c.operand is MethodInfo m && m.Name == "get_CarriedThing")) { Log.Warning("[Gone to Plaid] The row of portraits looks different in this game version; it is left as it is."); return l; }
                l[k].opcode = OpCodes.Call; l[k].operand = AccessTools.Method(typeof(BodiesCarried), nameof(Who)); return l;
            }
        }
    }
}
