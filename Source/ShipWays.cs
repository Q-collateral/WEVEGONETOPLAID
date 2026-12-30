using System; using System.Collections; using System.Linq; using System.Reflection; using HarmonyLib; using Verse;

namespace GoneToPlaid
{
    // VehicleRaid Framework forgets the ways of ships on a map each time the ground of a tile changes. For that it goes through a list with three small helper objects and makes a new list, also when it knows no ways at all: about
    // 10 GB of throw-away memory while the ground of a map with sixteen floors is laid. When it has nothing to forget, it isn't asked.
    public static class ShipWays
    {
        static bool looked, inside; static MethodInfo of; static Func<int> known; public static long spared; public static string why = "";
        internal static void PutIn(Harmony h)
        {
            if (!PlaidMod.Settings.speedMaking) return; if (inside && Harmony.GetPatchInfo(of)?.Owners.Contains(h.Id) != true) inside = looked = false; if (looked) return; var t = AccessTools.TypeByName("VehicleRaidFramework.JobGiver_SeaVehicleMove"); if (t == null) return; looked = true;
            try
            {
                of = AccessTools.DeclaredMethod(t, "RemoveMap", new[] { typeof(Map) }); var a = AccessTools.Field(t, "navigation")?.GetValue(null) as ICollection; var b = AccessTools.Field(t, "timerMaps")?.GetValue(null) as ICollection; if (of == null || a == null || b == null || !AccessTools.Field(t, "navigation").IsInitOnly || !AccessTools.Field(t, "timerMaps").IsInitOnly) { why = "it looks different"; return; }
                // everything of its own that it uses has to be one of these two lists, or something made for the same maps
                foreach (var c in PatchProcessor.GetOriginalInstructions(of)) if (c.operand is FieldInfo f && f.IsStatic && f.DeclaringType == t && f.Name != "navigation" && f.Name != "timerMaps" && !(f.GetValue(null) is ICollection)) { why = "it uses " + f.Name; return; }
                var all = PatchProcessor.GetOriginalInstructions(of).Select(c => c.operand as FieldInfo).Where(f => f != null && f.IsStatic && f.DeclaringType == t).Distinct().Select(f => f.GetValue(null) as ICollection).ToArray(); known = () => { int n = 0; foreach (var l in all) n += l.Count; return n; };
                h.Patch(of, prefix: new HarmonyMethod(typeof(ShipWays), nameof(Prefix)) { priority = Priority.First }); inside = true;
            }
            catch (Exception e) { why = (e.InnerException ?? e).Message; }
        }
        static bool Prefix() { if (known() != 0) return true; spared++; return false; }
    }
}
