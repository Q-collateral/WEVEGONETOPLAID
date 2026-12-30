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
    // ------------------------------------------------------------------------------------------------------------
    // Choosing whom to shoot: for every possible target, the game scores how likely a miss is to hit a friend. It takes
    // the cells around the target that a miss can land in, draws the line of fire to each, and walks every line up to
    // the first cell that blocks sight; every cell met (once each, in the order first met) adds a score for the things
    // standing in it. The game builds that as a chain of LINQ queries ending in Distinct, so every call makes a new
    // hash set and grows it over and over (11.5% of tick time in a 350-a-side fight, most of it the hash set).
    //
    // Here the same cells are walked in the same order (the same radial pattern, the same line-drawing steps, the same
    // "stop at the first cell that blocks sight", the target cell itself added after each line as the game's Concat
    // does), cells already met are skipped with a stamp per map cell instead of a hash set, and each new cell adds the
    // same score in the same order, so the float sum comes out bit for bit the same.
    public static class FriendlyFireCone
    {
        public interface IVisitor
        {
            bool InBounds(IntVec3 c);
            bool SeeOver(IntVec3 c);
            int Index(IntVec3 c);
            void Visit(IntVec3 c);
        }

        [ThreadStatic] static int[] stamp;
        [ThreadStatic] static int cur;
        public static long calls, cells, linesOnly;

        // the cells of the game's query, in its order, each once
        public static void Walk<V>(IntVec3 src, IntVec3 dest, int numRadial, int gridCells, ref V v) where V : struct, IVisitor
        {
            var st = stamp;
            if (st == null || st.Length < gridCells) stamp = st = new int[Math.Max(gridCells, 1)];
            if (++cur == int.MaxValue) { Array.Clear(st); cur = 1; }
            int mark = cur;
            var pattern = GenRadial.RadialPattern;
            for (int i = 0; i < numRadial; i++)
            {
                IntVec3 end = pattern[i] + dest;
                if (!v.InBounds(end)) continue;
                // GenSight.PointsOnLineOfSight(src, end), step for step
                bool sideOnEqual = src.x == end.x ? src.z < end.z : src.x < end.x;
                int dx = Math.Abs(end.x - src.x), dz = Math.Abs(end.z - src.z);
                int x = src.x, z = src.z;
                int n = 1 + dx + dz;
                int xInc = end.x > src.x ? 1 : -1, zInc = end.z > src.z ? 1 : -1;
                int error = dx - dz;
                dx *= 2; dz *= 2;
                bool blocked = false;
                for (; n > 0; n--)
                {
                    var p = new IntVec3(x, 0, z);
                    if (!v.SeeOver(p)) { blocked = true; break; }
                    int k = v.Index(p);
                    if (st[k] != mark) { st[k] = mark; v.Visit(p); }
                    if (error > 0 || (error == 0 && sideOnEqual)) { x += xInc; error -= dz; }
                    else { z += zInc; error += dx; }
                }
                if (blocked) continue;
                // .Concat(line.Dest): the end cell once more, still under TakeWhile
                if (!v.SeeOver(end)) continue;
                int ke = v.Index(end);
                if (st[ke] != mark) { st[ke] = mark; v.Visit(end); }
            }
        }

        // for tests: the cells in the order they are scored
        struct Lister : IVisitor
        {
            public int sx, sz; public Func<IntVec3, bool> see; public List<IntVec3> got;
            public bool InBounds(IntVec3 c) => c.x >= 0 && c.x < sx && c.z >= 0 && c.z < sz;
            public bool SeeOver(IntVec3 c) => see(c);
            public int Index(IntVec3 c) => c.z * sx + c.x;
            public void Visit(IntVec3 c) => got.Add(c);
        }
        public static List<IntVec3> TestCells(IntVec3 src, IntVec3 dest, float radius, int sizeX, int sizeZ, Func<IntVec3, bool> seeOver)
        {
            var v = new Lister { sx = sizeX, sz = sizeZ, see = seeOver, got = new List<IntVec3>() };
            Walk(src, dest, GenRadial.NumCellsInRadius(radius), sizeX * sizeZ, ref v);
            return v.got;
        }

        struct Scorer : IVisitor
        {
            public Map map; public int sizeX, sizeZ; public Vector3 srcV;
            public IAttackTarget target; public IAttackTargetSearcher searcher; public Thing searcherThing;
            public float sum;
            public bool InBounds(IntVec3 c) => c.InBounds(map);
            public bool SeeOver(IntVec3 c) => c.CanBeSeenOverFast(map);
            public int Index(IntVec3 c) => c.z * sizeX + c.x;
            public void Visit(IntVec3 c)
            {
                cells++;
                float f = VerbUtility.InterceptChanceFactorFromDistance(srcV, c);
                if (f <= 0f) return;
                var list = c.GetThingList(map);
                for (int i = 0; i < list.Count; i++)
                {
                    Thing t = list[i];
                    if (!(t is IAttackTarget) || (object)t == (object)target) continue;
                    float s;
                    if ((object)t == (object)searcher) s = 40f;
                    else if (t is Pawn) s = t.def.race.Animal ? 7f : 18f;
                    else s = 10f;
                    s *= f;
                    s = searcherThing.HostileTo(t) ? s * 0.6f : s * -1f;
                    sum += s;
                }
            }
        }

        [HarmonyPatch(typeof(AttackTargetFinder), "FriendlyFireConeTargetScoreOffset")]
        static class Original
        {
            [HarmonyReversePatch]
            internal static float Call(IAttackTarget target, IAttackTargetSearcher searcher, Verb verb) => throw new NotImplementedException("stub");
        }
        public static long verified, mismatches; static bool off; public static string offWhy = "";

        [HarmonyPatch(typeof(AttackTargetFinder), "FriendlyFireConeTargetScoreOffset")]
        static class Patch
        {
            static int othersChecked = -1; static bool others;
            static bool OthersPatchReport()
            {
                int f = Time.frameCount;
                if (othersChecked >= 0 && f - othersChecked < 600) return others;
                othersChecked = f;
                return others = Optimizations.OthersPatch(AccessTools.Method(typeof(ShotReport), nameof(ShotReport.HitReportFor)));
            }

            static bool Prepare() => PlaidMod.Settings.speedFriendlyFire;
            static bool Prefix(IAttackTarget target, IAttackTargetSearcher searcher, Verb verb, ref float __result)
            {
                if (off) return true;
                var pawn = searcher.Thing as Pawn;
                if (pawn == null) { __result = 0f; return false; }
                if (pawn.RaceProps.intelligence < Intelligence.ToolUser) { __result = 0f; return false; }
                if (pawn.RaceProps.IsMechanoid) { __result = 0f; return false; }
                var shoot = verb as Verb_Shoot;
                if (shoot == null) { __result = 0f; return false; }
                var proj = shoot.verbProps.defaultProjectile;
                if (proj == null) { __result = 0f; return false; }
                if (proj.projectile.flyOverhead) { __result = 0f; return false; }
                Map map = pawn.Map;
                // the game makes a whole shot report here (accuracy, cover, light, weather) and reads only its line of
                // fire: only the line is asked for, the same way the report asks for it
                ShootLine line;
                if (OthersPatchReport()) line = ShotReport.HitReportFor(pawn, verb, (Thing)target).ShootLine;
                else if (!verb.TryFindShootLineFromTo(verb.caster.Position, (Thing)target, out line, false)) line = new ShootLine(IntVec3.Invalid, IntVec3.Invalid);
                else linesOnly++;
                IntVec3 dest = line.Dest, src = line.Source;
                float radius = Mathf.Max(VerbUtility.CalculateAdjustedForcedMiss(verb.verbProps.ForcedMissRadius, dest - src), 1.5f);
                int num = GenRadial.NumCellsInRadius(radius);
                if (dest.y != 0 || src.y != 0 || map == null) return true;   // a shot line off the ground (never seen): the game's code
                var size = map.Size;
                var v = new Scorer { map = map, sizeX = size.x, sizeZ = size.z, srcV = src.ToVector3Shifted(), target = target, searcher = searcher, searcherThing = searcher.Thing };
                Walk(src, dest, num, size.x * size.z, ref v);
                calls++;
                __result = v.sum;
                // the first 100 and every 500th after: the game's own code gives the same score, bit for bit?
                if (calls <= 100 || calls % 500 == 0)
                {
                    verified++;
                    float real = Original.Call(target, searcher, verb);
                    if (BitConverter.SingleToInt32Bits(real) != BitConverter.SingleToInt32Bits(v.sum))
                    {
                        mismatches++; off = true; offWhy = $"the game scored {real:R} where this scored {v.sum:R}";
                        Log.Warning("[Gone to Plaid] Friendly-fire score switched off for this session: " + offWhy);
                        __result = real;
                    }
                }
                return false;
            }
        }

        public static string Describe() => $"friendly-fire cone scored without LINQ {calls:N0} times ({cells:N0} cells, {linesOnly:N0} with only the line of fire worked out), {verified:N0} compared with the game's code, {mismatches} differences" + (off ? " (switched off: " + offWhy + ")" : "");
    }

    // ------------------------------------------------------------------------------------------------------------
    // "Is this pawn hostile to that one?" asks both pawns' traits whether any of them turns hostility off (a trait
    // that makes one faction or one kind of animal leave the pawn alone). For each trait it first asks whether the
    // trait is suppressed, and only then looks at the two fields that matter (a third of all hostility-check time in
    // a 350-a-side fight). Almost no trait has either field, so here a pawn whose traits all lack both is answered
    // "no" at once; "suppressed" only reads fields, so skipping it changes nothing. Any trait with either field set
    // sends the whole question to the game as before.
    [HarmonyPatch(typeof(TraitSet), nameof(TraitSet.DisableHostilityFrom))]
    public static class HostilityTraitsFirst
    {
        public static long answered, passed;
        static bool Prepare() => PlaidMod.Settings.speedHostility;
        static bool Prefix(TraitSet __instance, Pawn p, ref bool __result)
        {
            var list = __instance.allTraits;
            for (int i = 0; i < list.Count; i++)
            {
                var d = list[i].def;
                if (d.disableHostilityFromFaction != null || d.disableHostilityFromAnimalType.HasValue) { passed++; return true; }
            }
            // with neither field, the game's test can only come out true for a pawn whose faction has no def at all
            if (list.Count > 0) { var f = p.Faction; if (f != null && f.def == null) { passed++; return true; } }
            answered++;
            __result = false;
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // A drafted colonist standing still is undrafted once no enemy is a threat any more. To find out, every 100 ticks
    // the game builds the full list of everyone hostile to the colonist (one hostility check per enemy on the map)
    // and then walks it for the first active threat (8.7% of tick time in a 350-a-side fight). Here the same people
    // are looked at in the same order, and it stops at the first who is both hostile and an active threat; the answer
    // is the same yes or no, and none of the checks change anything.
    [HarmonyPatch(typeof(AutoUndrafter), "AnyHostilePreventingAutoUndraft")]
    public static class AutoUndraftFirstThreat
    {
        [HarmonyPatch(typeof(AutoUndrafter), "AnyHostilePreventingAutoUndraft")]
        static class Original
        {
            [HarmonyReversePatch]
            internal static bool Call(AutoUndrafter instance) => throw new NotImplementedException("stub");
        }
        public static long verified, mismatches; static bool off;
        static readonly AccessTools.FieldRef<AutoUndrafter, Pawn> pawnOf = AccessTools.FieldRefAccess<AutoUndrafter, Pawn>("pawn");
        static readonly AccessTools.FieldRef<AttackTargetsCache, HashSet<Pawn>> aggroOf = AccessTools.FieldRefAccess<AttackTargetsCache, HashSet<Pawn>>("pawnsInAggroMentalState");
        static readonly AccessTools.FieldRef<AttackTargetsCache, HashSet<Pawn>> factionlessOf = AccessTools.FieldRefAccess<AttackTargetsCache, HashSet<Pawn>>("factionlessHumanlikes");
        static readonly AccessTools.FieldRef<AttackTargetsCache, Map> mapOf = AccessTools.FieldRefAccess<AttackTargetsCache, Map>("map");
        public static long asks, checks, full;
        static bool Prepare() => PlaidMod.Settings.speedAutoUndraft;

        static bool Prefix(AutoUndrafter __instance, ref bool __result)
        {
            if (off) return true;
            Pawn pawn = pawnOf(__instance);
            var cache = pawn.Map.attackTargetsCache;
            asks++;
            __result = Any(cache, pawn);
            if (asks <= 100 || asks % 200 == 0)
            {
                verified++;
                bool real = Original.Call(__instance);
                if (real != __result)
                {
                    mismatches++; off = true; __result = real;
                    Log.Warning($"[Gone to Plaid] Auto-undraft early stop switched off for this session: the game said {real} for {pawn}");
                }
            }
            return false;
        }

        static bool Threat(Thing me, IAttackTarget t)
        {
            checks++;
            return GenHostility.HostileTo(me, t.Thing) && GenHostility.IsActiveThreatToPlayer(t, false);
        }

        // AttackTargetsCache.GetPotentialTargetsFor, source by source, stopping at the first active threat
        public static bool Any(AttackTargetsCache cache, Pawn pawn)
        {
            if (Benchmark.PawnStates.On && Benchmark.PawnStates.PlainThreat(pawn)) return true;
            Thing me = pawn;
            Faction faction = me.Faction;
            if (faction != null)
                foreach (var t in cache.TargetsHostileToFaction(faction))
                    if (Threat(me, t)) return true;
            foreach (var p in aggroOf(cache))
                if (GenHostility.HostileTo(me, p) && Active(p)) return true;
            foreach (var p in factionlessOf(cache))
                if (GenHostility.HostileTo(me, p) && Active(p)) return true;
            if (PrisonBreakUtility.IsPrisonBreaking(pawn))
            {
                var list = mapOf(cache).mapPawns.SpawnedPawnsInFaction(pawn.guest.HostFaction);
                for (int i = 0; i < list.Count; i++) if (GenHostility.HostileTo(me, list[i]) && Active(list[i])) return true;
            }
            if (ModsConfig.IdeologyActive && SlaveRebellionUtility.IsRebelling(pawn))
            {
                var list = mapOf(cache).mapPawns.SpawnedPawnsInFaction(pawn.Faction);
                for (int i = 0; i < list.Count; i++) if (GenHostility.HostileTo(me, list[i]) && Active(list[i])) return true;
            }
            full++;
            return false;
        }
        static bool Active(Pawn p) { checks++; return GenHostility.IsActiveThreatToPlayer(p, false); }

        public static string Describe() => $"auto-undraft asked {asks:N0} times, {checks:N0} people checked, {full:N0} times nobody was a threat, {verified:N0} compared with the game's code, {mismatches} differences" + (off ? " (switched off)" : "");
    }
    // ------------------------------------------------------------------------------------------------------------
    // "Every pawn on the map, spawned or carried" (asked by tales, death thoughts, the storyteller, alerts and more;
    // in a big fight several times per death) collects the unspawned pawns by copying everything every holder on the
    // map holds - each pawn's apparel, weapon and inventory, each corpse, each container - into a scratch list, then
    // keeping the pawns. Here the same holders are walked in the same order (the same stack, the same child holders),
    // each held thing is looked at where it lies instead of being copied first, and the pawns come out in the same
    // order; dead ones are taken out the same way at the end.
    [HarmonyPatch(typeof(MapPawns), nameof(MapPawns.AllPawnsUnspawned), MethodType.Getter)]
    public static class UnspawnedPawnsNoCopy
    {
        [HarmonyPatch(typeof(MapPawns), nameof(MapPawns.AllPawnsUnspawned), MethodType.Getter)]
        static class Original
        {
            [HarmonyReversePatch]
            internal static List<Pawn> Call(MapPawns instance) => throw new NotImplementedException("stub");
        }
        public static long verified, mismatches; static bool off; static readonly List<Pawn> mine = new List<Pawn>();
        static readonly AccessTools.FieldRef<MapPawns, Map> mapOf = AccessTools.FieldRefAccess<MapPawns, Map>("map");
        static readonly AccessTools.FieldRef<MapPawns, List<Pawn>> resultOf = AccessTools.FieldRefAccess<MapPawns, List<Pawn>>("allPawnsUnspawnedResult");
        static readonly Action assertMain = AccessTools.MethodDelegate<Action>(AccessTools.Method(typeof(MapPawns), "AssertMainThread"));
        static readonly List<IThingHolder> mapHolders = new List<IThingHolder>(), kids = new List<IThingHolder>();
        static readonly Stack<IThingHolder> stack = new Stack<IThingHolder>();
        static bool busy;
        public static long calls, looked;
        static bool Prepare() => PlaidMod.Settings.speedBulletHits;

        static bool Prefix(MapPawns __instance, ref List<Pawn> __result)
        {
            if (busy || off) return true;   // asked again from inside a holder: the game's own way
            assertMain();
            busy = true;
            try
            {
                var res = resultOf(__instance);
                res.Clear();
                var map = mapOf(__instance);
                var req = ThingRequest.ForGroup(ThingRequestGroup.Pawn);
                mapHolders.Clear();
                map.GetChildHolders(mapHolders);
                for (int h = 0; h < mapHolders.Count; h++)
                {
                    stack.Clear();
                    stack.Push(mapHolders[h]);
                    while (stack.Count > 0)
                    {
                        var holder = stack.Pop();
                        var owner = holder.GetDirectlyHeldThings();
                        if (owner != null)
                        {
                            int n = owner.Count;
                            for (int i = 0; i < n; i++)
                            {
                                Thing t = owner[i];
                                looked++;
                                if (t is Pawn p && req.Accepts(p)) res.Add(p);
                            }
                        }
                        kids.Clear();
                        holder.GetChildHolders(kids);
                        for (int k = 0; k < kids.Count; k++) stack.Push(kids[k]);
                    }
                }
                for (int i = res.Count - 1; i >= 0; i--) if (res[i].Dead) res.RemoveAt(i);
                calls++;
                __result = res;
                if (calls <= 100 || calls % 200 == 0)
                {
                    // the game's own walk fills the same list; it must come out the same, pawn for pawn
                    verified++;
                    mine.Clear(); mine.AddRange(res);
                    var real = Original.Call(__instance);
                    bool same = real.Count == mine.Count;
                    for (int i = 0; same && i < mine.Count; i++) same = ReferenceEquals(real[i], mine[i]);
                    mine.Clear();
                    if (!same) { mismatches++; off = true; Log.Warning("[Gone to Plaid] Carried-pawn list switched off for this session: the game's list differed"); }
                    __result = real;
                }
                return false;
            }
            finally { stack.Clear(); kids.Clear(); mapHolders.Clear(); busy = false; }
        }
        public static string Describe() => $"carried pawns listed without copying {calls:N0} times ({looked:N0} held things looked at), {verified:N0} compared with the game's list, {mismatches} differences" + (off ? " (switched off)" : "");
    }

    // ------------------------------------------------------------------------------------------------------------
    // "What is this pawn to that one?" (for tale text and death thoughts, once per colonist per death) makes a new
    // iterator every time, even though for almost every pair it stops before its first step: same pawn, not flesh,
    // or one of them related to nobody. Those same checks, in the same order, are made here first; only a pair that
    // passes them goes to the game's own code.
    [HarmonyPatch(typeof(PawnRelationUtility), nameof(PawnRelationUtility.GetMostImportantRelation))]
    public static class RelationQuickNo
    {
        public static long quick, passed;
        static bool Prepare() => PlaidMod.Settings.speedCombatAlloc;
        static bool Prefix(Pawn me, Pawn other, ref PawnRelationDef __result)
        {
            if (me == other || !me.RaceProps.IsFlesh || !other.RaceProps.IsFlesh
                || !me.relations.RelatedToAnyoneOrAnyoneRelatedToMe || !other.relations.RelatedToAnyoneOrAnyoneRelatedToMe)
            { quick++; __result = null; return false; }
            passed++;
            return true;
        }
    }

    // "Do these two know each other?" (asked for every social thought about a tale) made a closure and two delegates
    // on every call. The same checks in the same order, with plain loops.
    [HarmonyPatch(typeof(RelationsUtility), nameof(RelationsUtility.PawnsKnowEachOther))]
    public static class KnowEachOtherNoAlloc
    {
        static readonly Func<Pawn, Pawn, bool> socialMemory = AccessTools.MethodDelegate<Func<Pawn, Pawn, bool>>(AccessTools.Method(typeof(RelationsUtility), "HasAnySocialMemoryWith"));
        public static long calls;
        static bool Prepare() => PlaidMod.Settings.speedCombatAlloc;
        static bool Prefix(Pawn p1, Pawn p2, ref bool __result)
        {
            calls++;
            __result = Know(p1, p2);
            return false;
        }
        static bool Know(Pawn p1, Pawn p2)
        {
            if (p1.Faction != null && p1.Faction == p2.Faction) return true;
            if (p1.RaceProps.IsFlesh && Has(p1.relations.DirectRelations, p2)) return true;
            if (p2.RaceProps.IsFlesh && Has(p2.relations.DirectRelations, p1)) return true;
            if (socialMemory(p1, p2)) return true;
            if (socialMemory(p2, p1)) return true;
            return false;
        }
        // List.Find(x => x.otherPawn == p) != null
        static bool Has(List<DirectPawnRelation> l, Pawn p)
        {
            for (int i = 0; i < l.Count; i++) { var r = l[i]; if (r.otherPawn == p) return r != null; }
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Choosing whom to shoot (every few ticks for every pawn standing still with a gun, 17.5% of tick time in a
    // 350-a-side fight): the game asks the map for everyone hostile to the shooter - one hostility check per enemy on
    // the whole map - copies that list, takes out the non-combatants it should ignore, and then only ever looks at the
    // ones within its range: the "can I shoot anyone?" pass skips the rest, the list handed to the scoring keeps only
    // those in range, and the "closest" pass turns away everything beyond the same range before looking at it.
    // So here the same people are gone through in the same order, from the same sources, and anyone too far for both
    // range tests is left out before the hostility and non-combatant checks (neither changes anything); the rest get
    // the same checks and land in the same list in the same order, with no copy. Everything after that is the game's.
    [HarmonyPatch(typeof(AttackTargetFinder), nameof(AttackTargetFinder.BestAttackTarget))]
    public static class AutoAttackInRange
    {
        static readonly MethodInfo potential = AccessTools.Method(typeof(AttackTargetsCache), nameof(AttackTargetsCache.GetPotentialTargetsFor));
        static readonly Func<Thing, IAttackTarget, TargetScanFlags, bool> ignore =
            AccessTools.MethodDelegate<Func<Thing, IAttackTarget, TargetScanFlags, bool>>(AccessTools.Method(typeof(AttackTargetFinder), "ShouldIgnoreNoncombatant"));
        static readonly AccessTools.FieldRef<AttackTargetsCache, HashSet<Pawn>> aggroOf = AccessTools.FieldRefAccess<AttackTargetsCache, HashSet<Pawn>>("pawnsInAggroMentalState");
        static readonly AccessTools.FieldRef<AttackTargetsCache, HashSet<Pawn>> factionlessOf = AccessTools.FieldRefAccess<AttackTargetsCache, HashSet<Pawn>>("factionlessHumanlikes");
        static readonly AccessTools.FieldRef<AttackTargetsCache, Map> mapOf = AccessTools.FieldRefAccess<AttackTargetsCache, Map>("map");
        public static long calls, looked, kept, farAway, fallback, verified, mismatches, atOnce; public static bool CheckAll;
        public static bool installed, off; static bool checkedOthers; static string offWhy;
        static readonly List<IAttackTarget> real = new List<IAttackTarget>();
        static bool Prepare() => PlaidMod.Settings.speedAutoAttack;

        // the game's lines:  tmpTargets.AddRange(searcherThing.Map.attackTargetsCache.GetPotentialTargetsFor(searcher));
        //                    tmpTargets.RemoveAll(t => ShouldIgnoreNoncombatant(searcherThing, t, flags));
        // become:            Fill(tmpTargets, searcherThing, searcher, flags, maxDist);
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            int p = code.FindIndex(c => c.Calls(potential));
            string why = null;
            // Combat Extended puts a search of its own in the place of these lines; there AutoAttackCE does the same
            if (p < 0 && AutoAttackCE.Target() != null) { offWhy = "Combat Extended's own search is used"; return code; }
            if (p < 7 || p + 7 >= code.Count) why = "the target list call was not found";
            else
            {
                var s = p - 7;
                var closureLoad = code[s + 1];
                var b2 = code[p + 4].operand as MethodInfo;
                Type closure = b2?.DeclaringType;
                FieldInfo fThing = closure == null ? null : AccessTools.Field(closure, "searcherThing"), fSearcher = closure == null ? null : AccessTools.Field(closure, "searcher"),
                          fFlags = closure == null ? null : AccessTools.Field(closure, "flags"), fDist = closure == null ? null : AccessTools.Field(closure, "maxDist");
                bool shape = code[s].opcode == OpCodes.Ldsfld && (code[s].operand as FieldInfo)?.Name == "tmpTargets"
                    && closureLoad.IsLdloc() && code[s + 2].opcode == OpCodes.Ldfld && code[s + 2].operand as FieldInfo == fThing
                    && code[s + 5].IsLdloc() && code[s + 6].operand as FieldInfo == fSearcher
                    && (code[p + 1].operand as MethodInfo)?.Name == "AddRange"
                    && code[p + 2].opcode == OpCodes.Ldsfld && Equals(code[p + 2].operand, code[s].operand)
                    && code[p + 3].IsLdloc() && code[p + 4].opcode == OpCodes.Ldftn && code[p + 5].opcode == OpCodes.Newobj
                    && (code[p + 6].operand as MethodInfo)?.Name == "RemoveAll" && code[p + 7].opcode == OpCodes.Pop
                    && fThing != null && fSearcher != null && fFlags != null && fDist != null
                    && fFlags.FieldType == typeof(TargetScanFlags) && fDist.FieldType == typeof(float);
                if (!shape) why = "the code around the target list is not the expected shape";
                else if (!OnlyIgnores(b2)) why = "the list is trimmed by something else";
                else
                {
                    for (int i = s + 1; i <= p + 7; i++) if (code[i].labels.Count > 0 || code[i].blocks.Count > 0) why = "a jump lands inside the replaced lines";
                    if (why == null)
                    {
                        var head = code[s];   // ldsfld tmpTargets stays, keeping any labels on it
                        var repl = new List<CodeInstruction> { head,
                            closureLoad.Clone(), new CodeInstruction(OpCodes.Ldfld, fThing),
                            closureLoad.Clone(), new CodeInstruction(OpCodes.Ldfld, fSearcher),
                            closureLoad.Clone(), new CodeInstruction(OpCodes.Ldfld, fFlags),
                            closureLoad.Clone(), new CodeInstruction(OpCodes.Ldfld, fDist),
                            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(AutoAttackInRange), nameof(Fill))) };
                        code.RemoveRange(s, p + 8 - s);
                        code.InsertRange(s, repl);
                        installed = true;
                        return code;
                    }
                }
            }
            offWhy = why; Log.Warning("[Gone to Plaid] Auto-attack target list left as the game has it: " + why);
            return code;
        }

        // b__2 must be exactly "return ShouldIgnoreNoncombatant(searcherThing, t, flags);"
        static bool OnlyIgnores(MethodInfo m)
        {
            try
            {
                var il = PatchProcessor.GetOriginalInstructions(m).Where(c => c.opcode != OpCodes.Nop).ToList();
                return il.Count == 7 && (il[1].operand as FieldInfo)?.Name == "searcherThing" && il[2].opcode == OpCodes.Ldarg_1 && (il[4].operand as FieldInfo)?.Name == "flags"
                    && il[5].opcode == OpCodes.Call && (il[5].operand as MethodInfo)?.Name == "ShouldIgnoreNoncombatant" && il[6].opcode == OpCodes.Ret;
            }
            catch { return false; }
        }

        static void CheckOthers()
        {
            checkedOthers = true;
            try
            {
                var info = Harmony.GetPatchInfo(potential);
                if (info == null) return;
                var others = new HashSet<string>();
                foreach (var p in info.Prefixes) if (!Optimizations.IsMine(p.owner)) others.Add(p.owner);
                // Vanilla Psycasts Expanded: turrets that went haywire shoot at their own side. They are asked for in Fill
                haywire = null; foreach (var p in info.Postfixes) if (!Optimizations.IsMine(p.owner) && !(ModCompat.NameOf(p.PatchMethod) == "VanillaPsycastsExpanded.Technomancer.HaywireManager::ChangeTargets" && (haywire = AccessTools.Field(p.PatchMethod.DeclaringType, "HaywireThings")?.GetValue(null) as HashSet<Thing>) != null)) others.Add(p.owner);
                foreach (var p in info.Transpilers) if (!Optimizations.IsMine(p.owner)) others.Add(p.owner);
                foreach (var p in info.Finalizers) if (!Optimizations.IsMine(p.owner)) others.Add(p.owner);
                if (others.Count > 0) { off = true; offWhy = "another mod changes the list of possible targets (" + string.Join(", ", others) + ")"; }
            }
            catch (Exception e) { off = true; offWhy = "could not read the other patches: " + e.Message; }
        }

        static HashSet<Thing> haywire; static bool everybody; static readonly List<IAttackTarget> inRange = new List<IAttackTarget>(); public static long asked;
        // Combat Extended's search goes through the game's list, takes who is in range and asks its own questions about them. Here it gets the ones in range only, in the same order
        public static List<IAttackTarget> InRange(AttackTargetsCache cache, IAttackTargetSearcher searcher, float maxDist)
        {
            var me = searcher.Thing; if (!checkedOthers) CheckOthers(); if (off || haywire != null && haywire.Contains(me)) { fallback++; return cache.GetPotentialTargetsFor(searcher); }
            asked++; inRange.Clear(); everybody = true; try { Fill(inRange, me, searcher, TargetScanFlags.None, maxDist); } finally { everybody = false; } return inRange;
        }
        public static void Fill(List<IAttackTarget> tmp, Thing searcherThing, IAttackTargetSearcher searcher, TargetScanFlags flags, float maxDist)
        {
            if (!checkedOthers) CheckOthers();
            var cache = searcherThing.Map.attackTargetsCache;
            if (off || haywire != null && haywire.Contains(searcher.Thing)) { fallback++; Game(tmp, cache, searcherThing, searcher, flags); return; }
            calls++;
            int start = tmp.Count;
            Thing me = searcher.Thing;
            IntVec3 c = searcherThing.Position;
            float maxSq = maxDist * maxDist;
            Faction faction = me.Faction;
            if (faction != null)
            {
                var foes = cache.TargetsHostileToFaction(faction); IAttackTarget[] near = null;
                int n = MapWork.Has(MapWork.Ranges) ? Benchmark.PawnStates.InRange(foes, c, maxSq, out near) : -1;     // who is in range is worked out for eight at once
                if (n < 0) foreach (var t in foes) Consider(tmp, t, me, searcherThing, flags, c, maxDist, maxSq);
                else { looked += foes.Count - n; farAway += foes.Count - n; atOnce += foes.Count; for (int i = 0; i < n; i++) Consider(tmp, near[i], me, searcherThing, flags, c, maxDist, maxSq); }
            }
            foreach (var p in aggroOf(cache)) Consider(tmp, p, me, searcherThing, flags, c, maxDist, maxSq);
            foreach (var p in factionlessOf(cache)) Consider(tmp, p, me, searcherThing, flags, c, maxDist, maxSq);
            var pawn = searcher as Pawn;
            if (pawn != null && PrisonBreakUtility.IsPrisonBreaking(pawn))
            {
                var list = mapOf(cache).mapPawns.SpawnedPawnsInFaction(pawn.guest.HostFaction);
                for (int i = 0; i < list.Count; i++) Consider(tmp, list[i], me, searcherThing, flags, c, maxDist, maxSq);
            }
            if (pawn != null && ModsConfig.IdeologyActive && SlaveRebellionUtility.IsRebelling(pawn))
            {
                var list = mapOf(cache).mapPawns.SpawnedPawnsInFaction(pawn.Faction);
                for (int i = 0; i < list.Count; i++) Consider(tmp, list[i], me, searcherThing, flags, c, maxDist, maxSq);
            }
            kept += tmp.Count - start;
            if (calls <= 100 || calls % 500 == 0 || CheckAll) Verify(tmp, start, cache, searcherThing, searcher, flags, c, maxDist, maxSq);
        }

        // for TurretsWait: the two short lists besides the enemies of the faction; true if this one's targets come from somewhere else as well
        internal static bool OwnList(Thing me, out HashSet<Pawn> aggro, out HashSet<Pawn> factionless, AttackTargetsCache cache) { if (!checkedOthers) CheckOthers(); aggro = aggroOf(cache); factionless = factionlessOf(cache); return off || haywire != null && haywire.Contains(me); }
        // for As above, So below II (TurretFloors): the same people from the same sources in the same order, those on the floors asked for and in range on their floor. Whether they are hostile is asked by the mod itself.
        internal static bool OnFloors(List<IAttackTarget> to, AttackTargetsCache cache, IAttackTargetSearcher searcher, ulong floors, int slot, float range)
        {
            if (!checkedOthers) CheckOthers(); var me = searcher.Thing; if (off || haywire != null && haywire.Contains(me)) return false; var at = me.Position; int own = at.z / slot, z = at.z - own * slot; var faction = me.Faction;
            void One(IAttackTarget t)
            {
                var th = t.Thing; if (th == null) return; var p = th.Position; int f = p.z / slot; if (f == own || (uint)f >= 64u || (floors >> f & 1) == 0) return; var size = th.def.size; float far = range + Math.Max(size.x, size.z); float dx = p.x - at.x, dz = p.z - f * slot - z; if (dx * dx + dz * dz > far * far) return; to.Add(t);
            }
            if (faction != null) foreach (var t in cache.TargetsHostileToFaction(faction)) One(t); foreach (var p in aggroOf(cache)) One(p); foreach (var p in factionlessOf(cache)) One(p); if (!(searcher is Pawn pawn)) return true;
            if (PrisonBreakUtility.IsPrisonBreaking(pawn)) foreach (var p in mapOf(cache).mapPawns.SpawnedPawnsInFaction(pawn.guest.HostFaction)) One(p); if (ModsConfig.IdeologyActive && SlaveRebellionUtility.IsRebelling(pawn)) foreach (var p in mapOf(cache).mapPawns.SpawnedPawnsInFaction(pawn.Faction)) One(p); return true;
        }

        static void Consider(List<IAttackTarget> tmp, IAttackTarget t, Thing me, Thing searcherThing, TargetScanFlags flags, IntVec3 c, float maxDist, float maxSq)
        {
            looked++;
            if (!Near(t, c, maxDist, maxSq)) { farAway++; return; }
            if (!GenHostility.HostileTo(me, t.Thing)) return;
            if (!everybody && ignore(searcherThing, t, flags)) return;
            tmp.Add(t);
        }

        // in range for either of the game's two tests: t.Thing.Position.InHorDistOf(searcher, maxDist) (the "anyone
        // to shoot?" pass and the trim before scoring), or ClosestThing_Global's (center - PositionHeld) squared,
        // turned away only when greater than maxDist squared
        internal static bool Near(IAttackTarget t, IntVec3 c, float maxDist, float maxSq)
        {
            if (t.Thing.Position.InHorDistOf(c, maxDist)) return true;
            if (!(t is Thing th)) return true;
            float d = (c - th.PositionHeld).LengthHorizontalSquared;
            return !(d > maxSq);
        }

        static void Game(List<IAttackTarget> tmp, AttackTargetsCache cache, Thing searcherThing, IAttackTargetSearcher searcher, TargetScanFlags flags)
        {
            int start = tmp.Count;
            tmp.AddRange(cache.GetPotentialTargetsFor(searcher));
            int w = start;
            for (int i = start; i < tmp.Count; i++) { var t = tmp[i]; if (everybody || !ignore(searcherThing, t, flags)) tmp[w++] = t; }
            tmp.RemoveRange(w, tmp.Count - w);
        }

        // the game's list, trimmed to the same range, must be exactly what was built here
        static void Verify(List<IAttackTarget> tmp, int start, AttackTargetsCache cache, Thing searcherThing, IAttackTargetSearcher searcher, TargetScanFlags flags, IntVec3 c, float maxDist, float maxSq)
        {
            verified++;
            real.Clear();
            Game(real, cache, searcherThing, searcher, flags);
            int j = start; bool same = true;
            for (int i = 0; i < real.Count && same; i++)
            {
                if (!Near(real[i], c, maxDist, maxSq)) continue;
                if (j >= tmp.Count || tmp[j] != real[i]) same = false; else j++;
            }
            if (j != tmp.Count) same = false;
            if (!same)
            {
                mismatches++; off = true; offWhy = "a difference from the game's list for " + searcherThing;
                tmp.RemoveRange(start, tmp.Count - start);
                tmp.AddRange(real);
                Log.Warning("[Gone to Plaid] Auto-attack target list switched off for this session: " + offWhy);
            }
            real.Clear();
        }

        public static string Describe()
        {
            if (!installed && !AutoAttackCE.installed) return "auto-attack target list: " + (PlaidMod.Settings.speedAutoAttack ? "not installed (" + offWhy + ")" : "off");
            return $"auto-attack target lists built {calls:N0} times: {looked:N0} people looked at, {farAway:N0} out of range left out before the hostility check, {kept:N0} kept; {verified:N0} compared with the game's list, {mismatches} differences"
                + (fallback > 0 ? $", {fallback:N0} built the game's way" : "") + (off ? " (switched off: " + offWhy + ")" : "");
        }
    }

    // the same for Combat Extended, which has a search of its own for everybody with a gun
    [HarmonyPatch]
    public static class AutoAttackCE
    {
        public static bool installed; static readonly MethodInfo potential = AccessTools.Method(typeof(AttackTargetsCache), nameof(AttackTargetsCache.GetPotentialTargetsFor));
        internal static MethodInfo Target() { var t = AccessTools.TypeByName("CombatExtended.HarmonyCE.Harmony_AttackTargetFinder+Harmony_AttackTargetFinder_BestAttackTarget"); return t == null ? null : AccessTools.DeclaredMethod(t, "FindAttackTargetForRangedAttack"); }
        static bool Prepare() => PlaidMod.Settings.speedAutoAttack && Target() != null; static MethodBase TargetMethod() => Target();
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase __originalMethod)
        {
            var l = code.ToList(); var ps = __originalMethod.GetParameters(); int far = Array.FindIndex(ps, p => p.ParameterType == typeof(float)), at = l.FindIndex(c => c.Calls(potential)); bool range = l.Any(c => c.operand is MethodInfo m && m.Name == "InHorDistOf");
            if (far < 0 || ps.Count(p => p.ParameterType == typeof(float)) != 1 || at < 0 || !range || l.FindLastIndex(c => c.Calls(potential)) != at || !__originalMethod.IsStatic) { Log.Warning("[Gone to Plaid] Combat Extended's search for somebody to shoot at looks different than expected; left as it is."); return l; }
            l[at] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(AutoAttackInRange), nameof(AutoAttackInRange.InRange))).MoveLabelsFrom(l[at]).MoveBlocksFrom(l[at]); l.Insert(at, new CodeInstruction(OpCodes.Ldarg_S, (byte)far)); installed = true; return l;
        }
    }
}
