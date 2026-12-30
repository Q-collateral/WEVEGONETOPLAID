using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // As above, So below II: whoever shoots and finds nobody on his own floor looks for somebody on all the others. For that the mod takes everybody hostile on the whole map (sixteen floors: 1,100 of them), and finds out for one after the other
    // that he is too far away or that no line leads there. Three turrets a tick took 8 ms that way.
    // A line from one floor to another goes through a tile of open air of the upper of the two (its ABShaft.SolveRay asks exactly that), and that tile lies between the two, so not farther away than the weapon reaches. Without open air in reach there
    // is nothing to be seen on the next floor, and none of its people is looked at; with it, only those of the floors that can be seen, and only the ones in range. Who is chosen among them is up to the mod, as before.
    // A turret with a roof over it doesn't look up. (That is a rule of its own: through a gap beside its roof the mod would have let it shoot at somebody above.) Mortars and the like fire over everything and keep all floors, those in range only.
    public static class TurretFloors
    {
        public static bool Off; public static long asked, nothing, listed, looked, scans, fallback; static bool On => !Off && Optimizations.Applied && PlaidMod.Settings.speedAutoAttack;
        public static void Zero() => asked = nothing = listed = looked = scans = fallback = 0; public static void Forget() { seen.Clear(); seenOn = null; floors = 0; who = null; }
        public static string Report() => asked == 0 ? "" : $"targets on other floors: asked {asked:N0} times, no other floor in sight {nothing:N0}, otherwise {looked / (double)Math.Max(1, listed):0} looked at instead of everybody hostile; openings looked for {scans:N0} times" + (fallback > 0 ? $", the mod's own list {fallback:N0}" : "");

        // ------------------------------------------------------------------ open air in reach
        struct Known { public bool open; public int version, tick; }
        static readonly Dictionary<(int cell, int floor, int far), Known> seen = new Dictionary<(int, int, int), Known>(); static Map seenOn; static int version; const int Again = 600;
        static readonly TerrainDef air = DefDatabase<TerrainDef>.GetNamedSilentFail("AB_OpenAir");
        static bool Air(TerrainDef t) => t != null && (t == AirDef || t == TerrainDefOf.Space); static TerrainDef airDef; static TerrainDef AirDef => airDef ??= air ?? DefDatabase<TerrainDef>.GetNamedSilentFail("AB_OpenAir");
        // is there a tile of open air on this floor, not farther than `far` from x, z (of the floor)?
        internal static bool Opening(Map m, int slot, int floor, int x, int z, int far)
        {
            if (floor < 0 || (floor + 1) * slot > m.Size.z) return false; if (!ReferenceEquals(m, seenOn) || seen.Count > 8192) { seen.Clear(); seenOn = m; }
            var key = (z * m.Size.x + x, floor, far); int now = GenTicks.TicksGame; if (seen.TryGetValue(key, out var k) && k.version == version && (k.open || now >= k.tick && now - k.tick < Again)) return k.open;
            scans++; k = new Known { open = Scan(m, slot, floor, x, z, far), version = version, tick = now }; seen[key] = k; return k.open;
        }
        static bool Scan(Map m, int slot, int floor, int x, int z, int far)
        {
            var g = m.terrainGrid; int w = m.Size.x, high = slot - 2; long far2 = (long)far * far;
            for (int d = 0; d <= far; d++) for (int s = 0; s < (d == 0 ? 1 : 2); s++)
            {
                int r = s == 0 ? z + d : z - d; if (r < 0 || r >= high) continue; int half = (int)Math.Sqrt(far2 - (long)d * d), a = Math.Max(0, x - half), b = Math.Min(w - 1, x + half), row = (floor * slot + r) * w; for (int c = a; c <= b; c++) if (Air(g.TerrainAt(row + c))) return true;
            }
            return false;
        }
        // the floors that can be seen from here, a bit for each
        internal static ulong Seen(Map m, int slot, Thing t, float range)
        {
            var p = t.Position; int own = p.z / slot, z = p.z - own * slot, floorsOf = Math.Min(64, (m.Size.z + 2) / slot), far = Mathf.CeilToInt(Mathf.Min(range, 1000f)) + Math.Max(t.def.size.x, t.def.size.z) + 3; ulong f = 0;
            if (!(t is Building_Turret && p.Roofed(m))) for (int k = own + 1; k < floorsOf && Opening(m, slot, k, p.x, z, far); k++) f |= 1UL << k;
            for (int k = own; k > 0 && Opening(m, slot, k, p.x, z, far); k--) f |= 1UL << (k - 1); return f;
        }

        // ------------------------------------------------------------------ the mod's search
        static ulong floors; static IAttackTargetSearcher who; static float range; static int slotNow; static readonly List<IAttackTarget> list = new List<IAttackTarget>();
        public static List<IAttackTarget> Potential(AttackTargetsCache cache, IAttackTargetSearcher s)
        {
            if (floors == 0 || !ReferenceEquals(s, who)) return cache.GetPotentialTargetsFor(s); list.Clear(); if (!AutoAttackInRange.OnFloors(list, cache, s, floors, slotNow, range)) { fallback++; return cache.GetPotentialTargetsFor(s); } listed++; looked += list.Count; return list;
        }
        [HarmonyPatch]
        static class Patch_Find
        {
            static readonly MethodInfo find = AccessTools.TypeByName("AsAboveSoBelow.ABCombatAcquisition") is Type t ? AccessTools.DeclaredMethod(t, "FindCrossBandTarget") : null, potential = AccessTools.Method(typeof(AttackTargetsCache), nameof(AttackTargetsCache.GetPotentialTargetsFor));
            static bool Prepare() { if (find == null || !PlaidMod.Settings.speedAutoAttack) return false; var p = find.GetParameters(); return find.IsStatic && find.ReturnType == typeof(IAttackTarget) && p.Length == 11 && p[0].ParameterType == typeof(IAttackTargetSearcher) && p[4].ParameterType == typeof(float); }
            static MethodBase TargetMethod() => find;
            static bool Prefix(IAttackTargetSearcher __0, float __4, ref IAttackTarget __result)
            {
                floors = 0; who = null; if (!On) return true; var t = __0?.Thing; if (t == null || !t.Spawned) return true; var m = t.Map; int slot = PlantsFast.SlotOf(m); if (slot <= 2) return true; var v = __0.CurrentEffectiveVerb; if (v?.verbProps == null || v.verbProps.IsMeleeAttack) return true;
                asked++; float far = Mathf.Min(__4, v.EffectiveRange); ulong f = !v.verbProps.requireLineOfSight || VerbUtility.ProjectileFliesOverhead(v) ? ~0UL : Seen(m, slot, t, far); if (f == 0) { nothing++; __result = null; return false; }
                floors = f; who = __0; range = far; slotNow = slot; return true;
            }
            static void Finalizer() { floors = 0; who = null; }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); var at = l.Where(c => c.Calls(potential)).ToList(); if (at.Count != 1) { Log.Warning("[Gone to Plaid] As above, So below II looks for targets on other floors in another way in this version; only floors nobody can see are left out."); return l; }
                at[0].opcode = OpCodes.Call; at[0].operand = AccessTools.Method(typeof(TurretFloors), nameof(Potential)); return l;
            }
        }
        // open air comes or goes: what was found out before doesn't count any more
        [HarmonyPatch(typeof(TerrainGrid), "DoTerrainChangedEffects")]
        static class Patch_Ground
        {
            static bool Prepare() => PlaidMod.Settings.speedAutoAttack && AccessTools.TypeByName("AsAboveSoBelow.ABCombatAcquisition") != null;
            static void Postfix(TerrainDef __1, TerrainDef __2) { if (Air(__1) != Air(__2)) version++; }
        }
    }

    // A turret with a gun looks for somebody to shoot at again and again as long as it stands idle: every fifteenth tick in the game, every single tick with Combat Extended. The whole search only ever finds somebody within the gun's range.
    // So first of all is asked whether anybody who could be a target is in range at all, on the turret's own floor or on one it can see (measured for eight at once, from the table of where everybody is). If not, the turret goes on waiting: no search,
    // on no floor. The moment somebody comes into range it looks for a target as before. Mortars and the like reach nearly everybody and search as before.
    public static class TurretsWait
    {
        public static bool Off; public static long asked, waiting, compared; static bool wrong; static bool On => !Off && !wrong && Optimizations.Applied && PlaidMod.Settings.speedAutoAttack;
        public static void Zero() => asked = waiting = compared = 0;
        public static string Report() => asked == 0 ? "" : $"turrets: asked {asked:N0} times whether to look for a target, nobody in range {waiting:N0} times (no search; {compared:N0} compared, {(wrong ? "one was wrong, switched off" : "none wrong")})" + (others == null ? "" : ", not used: " + others);

        static bool looked; static string others; static Func<Map, bool> vehicleMaps; static Func<Thing, bool> airborne;
        // other mods' parts in the search that don't bring in anybody from further away (or are asked about below)
        static readonly HashSet<string> known = new HashSet<string> { "VEF.Weapons.VanillaExpandedFramework_AttackTargetFinder_BestAttackTarget_Patch", "VanillaPsycastsExpanded.Nightstalker.Decoy", "VehicleMapFramework.VMF_HarmonyPatches.Patch_AttackTargetFinder_BestAttackTarget",
            "VehicleRaid.HoverCombatTargetSearchPatch", "VehicleRaid.VehicleHover_BestAttackTarget_Patch", "AsAboveSoBelow.Patch_AttackTargetFinder_ABCrossBand", "ApexMechanoids.Patch_AttackTargetFinder_BestAttackTarget", "MAP_MechanoidMechanitor.MechanicalFlightMeleeTargetPatch",
            "ThornHive.V13.ProtectedTargetSearch", "CombatExtended.HarmonyCE.Harmony_AttackTargetFinder+Harmony_AttackTargetFinder_BestAttackTarget" };
        static void Look()
        {
            looked = true; others = null; try
            {
                foreach (var name in new[] { "BestAttackTarget", "BestShootTargetFromCurrentPosition" }) if (Harmony.GetPatchInfo(AccessTools.Method(typeof(AttackTargetFinder), name)) is Patches info) foreach (var p in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers))
                {
                    if (Optimizations.IsMine(p.owner)) continue; string t = p.PatchMethod.DeclaringType?.FullName ?? ""; if (!known.Contains(t)) others = t + " changes the search";
                }
                Func<A, bool> Ask<A>(string type, string method) { var y = AccessTools.TypeByName(type); if (y == null) return null; var m = AccessTools.Method(y, method, new[] { typeof(A) }); if (m == null || !m.IsStatic || m.ReturnType != typeof(bool)) { others = type + " looks different"; return null; } return AccessTools.MethodDelegate<Func<A, bool>>(m); }
                vehicleMaps = Ask<Map>("VehicleMapFramework.VehicleMapUtility", "get_CrossMapContext"); airborne = Ask<Thing>("VehicleRaid.HoverCombatProjection", "HasAirborneOnMap");
            }
            catch (Exception e) { others = e.Message; }
            if (others != null) Log.Message("[Gone to Plaid] Turrets with nobody in range keep searching: " + others + ".");
        }
        public static void Forget() { looked = false; }

        // nobody in range who could be a target, on the turret's own floor or one it can see
        internal static bool Nobody(Building_Turret t, IAttackTargetSearcher s, Verb v, float far)
        {
            var m = t.Map; var cache = m.attackTargetsCache; if (AutoAttackInRange.OwnList(s.Thing, out var aggro, out var factionless, cache)) return false; var f = t.Faction; var foes = f == null ? null : cache.TargetsHostileToFaction(f); var c = t.Position; if (Any(foes, aggro, factionless, c, far)) return false;
            int slot = PlantsFast.SlotOf(m); if (slot <= 2) return true; ulong floors = TurretFloors.Seen(m, slot, t, far); int own = c.z / slot; for (int k = 0; floors != 0; k++, floors >>= 1) if ((floors & 1) != 0 && Any(foes, aggro, factionless, new IntVec3(c.x, 0, c.z + (k - own) * slot), far + 9f)) return false; return true;      // (on other floors the target's size counts too)
        }
        static bool Any(HashSet<IAttackTarget> foes, HashSet<Pawn> aggro, HashSet<Pawn> factionless, IntVec3 c, float far)
        {
            float sq = far * far; IAttackTarget[] near = null; if (foes != null) { int n = MapWork.Has(MapWork.Ranges) ? Benchmark.PawnStates.InRange(foes, c, sq, out near) : -1; for (int i = 0; i < n; i++) if (AutoAttackInRange.Near(near[i], c, far, sq)) return true; if (n < 0) foreach (var x in foes) if (AutoAttackInRange.Near(x, c, far, sq)) return true; }
            foreach (var x in aggro) if (AutoAttackInRange.Near(x, c, far, sq)) return true; foreach (var x in factionless) if (AutoAttackInRange.Near(x, c, far, sq)) return true; return false;
        }
        [HarmonyPatch(typeof(AttackTargetFinder), nameof(AttackTargetFinder.BestShootTargetFromCurrentPosition))]
        static class Patch_Shoot
        {
            static bool Prepare() => PlaidMod.Settings.speedAutoAttack;
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(IAttackTargetSearcher __0, float __4, ref IAttackTarget __result)
            {
                if (!On || !(__0 is Building_Turret t) || !t.Spawned) return true; if (!looked) Look(); if (others != null) return true; var v = __0.CurrentEffectiveVerb; var p = v?.verbProps; if (p == null || p.IsMeleeAttack || !p.requireLineOfSight || VerbUtility.ProjectileFliesOverhead(v)) return true;
                if (vehicleMaps != null && vehicleMaps(t.Map) || airborne != null && airborne(t)) return true; asked++; float far = Mathf.Min(__4, v.EffectiveRange); if (!Nobody(t, __0, v, far)) return true; waiting++;
                if (waiting <= 50 || waiting % 2000 == 0) { compared++; foreach (var x in t.Map.attackTargetsCache.GetPotentialTargetsFor(__0)) if (AutoAttackInRange.Near(x, t.Position, far, far * far)) { wrong = true; Log.Warning($"[Gone to Plaid] {t} was told that nobody is in range, but {x} is. Turrets search as the game has it from now on."); return true; } }
                __result = null; return false;
            }
        }
    }
}
