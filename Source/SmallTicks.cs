using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using Verse.Sound;

namespace GoneToPlaid
{
    // Small things in the ticks that add up. Each has a bit of its own in MapWork, so the benchmark can switch it by turns; one setting (speedSmallTicks) for all of them.
    static class Small { internal static bool Wanted => PlaidMod.Settings.speedSmallTicks; internal static bool Free(params MethodBase[] ms) => ms.All(m => m != null && !Optimizations.OthersPatch(m)); }

    // ------------------------------------------------------------------------------------------------------------
    // "May this sound be played now?" The game goes through every sound that is playing and asks the clock for each. In a fight that is every shot, hit and cry.
    // Here the kind of sound is looked at first, the clock is asked once, and the count ends as soon as the answer is known.
    public static class SoundRoom
    {
        public static long asked, compared, wrong; public static bool Check; public static void Zero() => asked = compared = wrong = 0;
        static readonly AccessTools.FieldRef<SampleOneShotManager, List<SampleOneShot>> samples = AccessTools.FieldRefAccess<SampleOneShotManager, List<SampleOneShot>>("samples");
        [HarmonyPatch(typeof(SampleOneShotManager), nameof(SampleOneShotManager.CanAddPlayingOneShot))]
        static class Patch
        {
            static bool Prepare() => Small.Wanted;
            static bool Prefix(SampleOneShotManager __instance, SoundDef __0, SoundInfo __1, ref bool __result, out int __state)
            {
                __state = 0; if (!MapWork.Has(MapWork.Sounds) || !Crowd.OnMain) return true; asked++; bool r = SoundDefHelper.CorrectContextNow(__0, __1.Maker.Map) && Room(samples(__instance), __0);
                if (Check && (asked & 7) == 0) { __state = r ? 1 : 2; return true; } __result = r; return false;
            }
            static void Postfix(bool __result, int __state) { if (__state != 0) { compared++; if (__result != (__state == 1)) wrong++; } }
        }
        static bool Room(List<SampleOneShot> l, SoundDef d)
        {
            int most = d.MaxSimultaneousSamples, n = 0, frame = -1; float now = 0f;
            for (int i = 0; i < l.Count; i++)
            {
                var s = l[i]; if (!ReferenceEquals(s.subDef.parentDef, d)) continue; if (frame < 0) { frame = Time.frameCount; now = Time.realtimeSinceStartup; }
                if ((now - s.startRealTime < 0.05f || s.startFrame == frame) && ++n >= most) return false;
            }
            return n < most;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Where to flee to: for every tile of up to 20 regions the game looks for the nearest danger among all of them (in a large fight hundreds), one after the other. Here the places
    // of the dangers are kept side by side for that one search and measured eight at a time. The first of several equally near ones is taken, as in the game.
    public static class FleeFrom
    {
        static int[] xs = new int[64], zs = new int[64]; static int n; static List<Thing> of; public static long asked, tiles, compared, wrong; public static bool Check; public static void Zero() => asked = tiles = compared = wrong = 0;
        internal static void Begin(List<Thing> threats)
        {
            of = null; if (threats == null || !MapWork.Has(MapWork.Flee) || !Crowd.OnMain) return; n = threats.Count; if (n > xs.Length) { xs = new int[n + 64]; zs = new int[n + 64]; } for (int i = 0; i < n; i++) { var p = threats[i].Position; xs[i] = p.x; zs[i] = p.z; } of = threats; asked++;
        }
        internal static void End() => of = null;
        // what the loop in the game's code does: the nearest one and how far it is, squared
        internal static void Nearest(List<Thing> threats, IntVec3 c, ref Thing nearest, ref float far)
        {
            if (!ReferenceEquals(of, threats) || threats.Count != n) { Slow(threats, c, ref nearest, ref far); return; }
            tiles++; if (n == 0) { nearest = null; far = 0f; return; } int at = Closest(c.x, c.z, out int d); nearest = threats[at]; far = d;
            if (Check && (tiles & 63) == 0) { Thing t = null; float f = 0f; Slow(threats, c, ref t, ref f); compared++; if (!ReferenceEquals(t, nearest) || f != far) wrong++; }
        }
        static void Slow(List<Thing> threats, IntVec3 c, ref Thing nearest, ref float far) { nearest = null; far = 0f; for (int i = 0; i < threats.Count; i++) { float d = c.DistanceToSquared(threats[i].Position); if (nearest == null || d < far) { nearest = threats[i]; far = d; } } }
        internal static unsafe int Closest(int x, int z, out int best)
        {
            int i = 0, at = 0; best = int.MaxValue;
            if (Avx2.IsSupported && n >= 8)
                fixed (int* px = xs, pz = zs)
                {
                    var vx = Vector256.Create(x); var vz = Vector256.Create(z); var low = Vector256.Create(int.MaxValue);
                    for (; i + 8 <= n; i += 8) { var dx = Avx2.Subtract(Avx.LoadVector256(px + i), vx); var dz = Avx2.Subtract(Avx.LoadVector256(pz + i), vz); low = Avx2.Min(low, Avx2.Add(Avx2.MultiplyLow(dx, dx), Avx2.MultiplyLow(dz, dz))); }
                    var h = Sse41.Min(low.GetLower(), low.GetUpper()); h = Sse41.Min(h, Sse2.Shuffle(h, 0x4E)); h = Sse41.Min(h, Sse2.Shuffle(h, 0xB1)); best = h.ToScalar(); int whole = i; var want = Vector256.Create(best);
                    for (i = 0; i < whole; i += 8) { var dx = Avx2.Subtract(Avx.LoadVector256(px + i), vx); var dz = Avx2.Subtract(Avx.LoadVector256(pz + i), vz); int m = Avx.MoveMask(Avx2.CompareEqual(Avx2.Add(Avx2.MultiplyLow(dx, dx), Avx2.MultiplyLow(dz, dz)), want).AsSingle()); if (m != 0) { at = i + System.Numerics.BitOperations.TrailingZeroCount(m); break; } }
                    i = whole;
                }
            for (; i < n; i++) { int dx = xs[i] - x, dz = zs[i] - z, d = dx * dx + dz * dz; if (d < best) { best = d; at = i; } } return at;
        }
        internal static void Set(int[] x, int[] z) { n = x.Length; if (n > xs.Length) { xs = new int[n]; zs = new int[n]; } Array.Copy(x, xs, n); Array.Copy(z, zs, n); }      // for the check outside the game

        static readonly MethodInfo walk = AccessTools.Method(typeof(CellFinderLoose), "GetFleeDestToolUser");
        static MethodBase Look() { foreach (var t in typeof(CellFinderLoose).GetNestedTypes(BindingFlags.NonPublic)) foreach (var m in t.GetMethods(AccessTools.allDeclared)) if (m.Name.StartsWith("<GetFleeDestToolUser>") && m.GetParameters().Length == 1) return m; return null; }
        [HarmonyPatch]
        static class Patch_Walk { static bool Prepare() => Small.Wanted && walk != null && Look() != null; static MethodBase TargetMethod() => walk; static void Prefix(List<Thing> __1) => Begin(__1); static void Finalizer() => End(); }
        [HarmonyPatch]
        static class Patch_Tile
        {
            static bool Prepare() => Small.Wanted && walk != null && Look() != null; static MethodBase TargetMethod() => Look();
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); var root = AccessTools.Method(typeof(Mathf), nameof(Mathf.Sqrt), new[] { typeof(float) }); int end = l.FindIndex(c => c.Calls(root)) - 1, start = end; while (start > 0 && l[start].opcode != OpCodes.Ldnull) start--;
                var threats = l.Skip(start).Take(end - start).FirstOrDefault(c => c.opcode == OpCodes.Ldfld && c.operand is FieldInfo f && f.Name == "threats"); var pos = l.Skip(start).Take(end - start).ToList(); int first = pos.FindIndex(c => c.IsLdarg(0)); if (start <= 0 || end <= start || threats == null || first < 1 || !l[start + 1].IsStloc() || !l[end].IsLdloc()) throw new Exception("the search for a place to flee to looks different");
                var near = l[start + 1]; var far = l[end]; var cell = pos[first - 1]; if (!cell.IsLdloc()) throw new Exception("the tile wasn't found"); int N(CodeInstruction c) => c.LocalIndex();
                foreach (var c in l.Skip(start + 1).Take(end - start - 1)) if (c.blocks.Count > 0) throw new Exception("unexpected blocks"); if (l.Where((c, i) => i < start || i >= end).Any(c => c.operand is Label b && l.Skip(start + 1).Take(end - start - 1).Any(x => x.labels.Contains(b)))) throw new Exception("jumped into from outside");
                var put = new List<CodeInstruction> { new CodeInstruction(OpCodes.Ldarg_0) { labels = l[start].labels }, new CodeInstruction(OpCodes.Ldfld, threats.operand), new CodeInstruction(cell.opcode, cell.operand), new CodeInstruction(OpCodes.Ldloca, (short)N(near)), new CodeInstruction(OpCodes.Ldloca, (short)N(far)), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(FleeFrom), nameof(Nearest))) };
                l.RemoveRange(start, end - start); l.InsertRange(start, put); return l;
            }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // "How dangerous is this region for him?" (its temperature, no air). Every region keeps a table of the answers of one tick and empties it at the first question of the next: a table
    // that once had room for a crowd is wiped again and again for a handful of answers. Here all regions share one table that is never wiped; an answer counts for its tick only.
    public static class RegionDanger
    {
        struct One { public int region, pawn, tick; public Danger d; } struct Range { public int pawn, tick; public FloatRange r; } const int Slots = 1 << 14, Pawns = 1 << 12;
        static readonly One[] known = new One[Slots]; static readonly Range[] ranges = new Range[Pawns]; static Game game; public static long asked, made, compared, wrong; public static bool Check; static bool inside; public static void Zero() => asked = made = compared = wrong = 0;
        [HarmonyPatch(typeof(Region), nameof(Region.DangerFor))]
        static class Patch
        {
            static bool Prepare() => Small.Wanted;
            static bool Prefix(Region __instance, Pawn __0, ref Danger __result)
            {
                if (inside || !MapWork.Has(MapWork.Dangers) || Current.ProgramState != ProgramState.Playing || !Crowd.OnMain) return true; int tick = GenTicks.TicksGame, id = __0.thingIDNumber, reg = __instance.id; asked++;
                if (!ReferenceEquals(game, Current.Game)) { game = Current.Game; Array.Clear(known); Array.Clear(ranges); for (int i = 0; i < Slots; i++) known[i].tick = -1; for (int i = 0; i < Pawns; i++) ranges[i].tick = -1; }
                ref var k = ref known[(int)((uint)(reg * -1640531535 ^ id * 73856093) >> 18)]; if (k.tick == tick && k.region == reg && k.pawn == id) { __result = k.d; return false; }
                made++; var room = __instance.Room; float t = room.Temperature; ref var r = ref ranges[id & Pawns - 1]; if (r.tick != tick || r.pawn != id) { var x = __0.SafeTemperatureRange(); r.r = x; r.pawn = id; r.tick = tick; }
                Danger d = r.r.Includes(t) ? Danger.None : r.r.ExpandedBy(80f).Includes(t) ? Danger.Some : Danger.Deadly; if (room.Vacuum > 0.5f && __0.ConcernedByVacuum) d = Danger.Deadly;
                if (Check && (made & 15) == 0) { inside = true; try { var g = __instance.DangerFor(__0); compared++; if (g != d) wrong++; } finally { inside = false; } }
                k.region = reg; k.pawn = id; k.d = d; k.tick = tick; __result = d; return false;
            }
        }
        public static void Forget() => game = null;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Groups (raiders, guests, herds ...) are told of every noise and of every target one of them picks, each of them for himself, and every tick. All triggers of the group are asked
    // each time. Most of them only listen to one kind of news and say so in their first line. That line is read once per kind of trigger; news nobody in the group listens to is left out.
    public static class GroupNews
    {
        static readonly Dictionary<Type, int> listens = new Dictionary<Type, int>(); sealed class Known { public int count; public uint any; public uint[] each; } static readonly ConditionalWeakTable<StateGraph, Known> graphs = new ConditionalWeakTable<StateGraph, Known>();
        public static long asked, left, compared, wrong; public static bool Check; public static void Zero() => asked = left = compared = wrong = 0; const uint All = uint.MaxValue; static bool off;
        // the kinds of news (as bits) a trigger can say yes to or takes notice of; all of them if its code doesn't begin with "if it isn't this kind: no"
        internal static uint Of(Type t)
        {
            if (listens.TryGetValue(t, out int v)) return unchecked((uint)v); uint r = All;
            try
            {
                var m = AccessTools.Method(t, nameof(Trigger.ActivateOn), new[] { typeof(Lord), typeof(TriggerSignal) }); if (m != null && Harmony.GetPatchInfo(m) == null) { r = Read(m); if (r == All && Harm(m)) r = harm; }
            }
            catch { }
            listens[t] = unchecked((int)r); return r;
        }
        static readonly FieldInfo type = AccessTools.Field(typeof(TriggerSignal), nameof(TriggerSignal.type)); static readonly MethodInfo isHarm = AccessTools.Method(typeof(Trigger_PawnHarmed), nameof(Trigger_PawnHarmed.SignalIsHarm)); static readonly uint harm = 1u << (int)TriggerSignalType.PawnDamaged | 1u << (int)TriggerSignalType.PawnLost | 1u << (int)TriggerSignalType.PawnArrestAttempted;
        static uint Read(MethodInfo m)
        {
            // ldarg.2, ldfld type, ldc.i4 (which), bne.un to "ldc.i4.0, ret"
            var il = m.GetMethodBody()?.GetILAsByteArray(); if (il == null || il.Length < 12 || il[0] != 0x04 || il[1] != 0x7B || m.Module.ResolveField(BitConverter.ToInt32(il, 2)) != type) return All; int i = 6, which;
            if (il[i] >= 0x16 && il[i] <= 0x1E) which = il[i++] - 0x16; else if (il[i] == 0x1F) { which = (sbyte)il[i + 1]; i += 2; } else return All; int to;
            if (il[i] == 0x33) to = i + 2 + (sbyte)il[i + 1]; else if (il[i] == 0x40) to = i + 5 + BitConverter.ToInt32(il, i + 1); else if (il[i] == 0x2E) { int no = i + 2; return il[no] == 0x16 && il[no + 1] == 0x2A ? 1u << which : All; } else if (il[i] == 0xFE && il[i + 1] == 0x01 && il[i + 2] == 0x2A) return 1u << which; else return All;
            return to > 0 && to + 1 < il.Length && il[to] == 0x16 && il[to + 1] == 0x2A && (uint)which < 32u ? 1u << which : All;
        }
        // "if this isn't harm: no", and what counts as harm is one of three kinds
        static bool Harm(MethodInfo m)
        {
            var il = m.GetMethodBody().GetILAsByteArray(); if (il[0] != 0x04 || il[1] != 0x28 || m.Module.ResolveMethod(BitConverter.ToInt32(il, 2)) != isHarm || il[6] != 0x2D || il[8] != 0x16 || il[9] != 0x2A) return false; if (harmKnown == 0) { var h = isHarm.GetMethodBody().GetILAsByteArray(); var kinds = new List<int>(); for (int i = 0; i + 7 < h.Length; i++) if (h[i] == 0x02 && h[i + 1] == 0x7B && BitConverter.ToInt32(h, i + 2) == TypeToken(h)) kinds.Add(h[i + 6] - 0x16); harmKnown = kinds.Count > 0 && kinds.All(k => k >= 0 && k < 9 && (harm & 1u << k) != 0) ? 1 : -1; } return harmKnown == 1;
        }
        static int harmKnown; static int TypeToken(byte[] h) => BitConverter.ToInt32(h, 2);
        static Known Look(StateGraph g)
        {
            var ts = g.transitions; if (graphs.TryGetValue(g, out var k) && k.count == ts.Count) return k; if (k == null) graphs.Add(g, k = new Known()); k.count = ts.Count; k.any = 0; k.each = new uint[ts.Count];
            for (int i = 0; i < ts.Count; i++) { uint b = 0; foreach (var t in ts[i].triggers) b |= Of(t.GetType()); k.each[i] = b; k.any |= b; } return k;
        }
        [HarmonyPatch(typeof(Lord), "CheckTransitionOnSignal")]
        static class Patch
        {
            static bool Prepare() => Small.Wanted;
            static bool Prefix(Lord __instance, ref TriggerSignal __0, ref bool __result, out bool __state)
            {
                __state = false; var what = __0.type; if (what != TriggerSignalType.Clamor && what != TriggerSignalType.AcquiredTarget && what != TriggerSignalType.Tick || off || !MapWork.Has(MapWork.Groups) || __instance.graph == null) return true;
                var k = Look(__instance.graph); uint b = 1u << (int)what; asked++; if ((k.any & b) != 0) { if (what != TriggerSignalType.Tick) return true; if (Listening(__instance, k, b)) return true; } left++; if (Check && (left & 15) == 0) { __state = true; return true; } __result = false; return false;
            }
            static void Postfix(bool __result, bool __state) { if (__state) { compared++; if (__result) wrong++; } }
        }
        // does any way out of what the group is doing now listen to this?
        static bool Listening(Lord l, Known k, uint b) { var ts = l.graph.transitions; var now = l.curLordToil; for (int i = 0; i < k.each.Length; i++) if ((k.each[i] & b) != 0 && ts[i].sources.Contains(now)) return true; return false; }
        public static string Kinds() => string.Join(", ", listens.Select(x => $"{x.Key.Name} {(unchecked((uint)x.Value) == All ? "all" : x.Value.ToString("x"))}"));
    }

    // ------------------------------------------------------------------------------------------------------------
    // A thing that carries things lets them tick as well. For every pawn and every tick the game makes a list of his pockets, hands, weapons and clothes and asks each thing in them.
    // Nearly nothing in there ever does anything. Here the four places are gone through without the list, and things of a kind that never ticks are passed by.
    public static class CarriedThings
    {
        static byte[] kinds; static int kindsFor = -1; public static long pawns, things, ticked; public static void Zero() => pawns = things = ticked = 0; static Map mapOf; static int tickOf = -1; static bool held;
        static readonly AccessTools.FieldRef<ThingOwner<Thing>, List<Thing>> inner = AccessTools.FieldRefAccess<ThingOwner<Thing>, List<Thing>>("innerList"); static readonly AccessTools.FieldRef<ThingOwner<Apparel>, List<Apparel>> worn = AccessTools.FieldRefAccess<ThingOwner<Apparel>, List<Apparel>>("innerList"); static readonly AccessTools.FieldRef<ThingOwner<ThingWithComps>, List<ThingWithComps>> gear = AccessTools.FieldRefAccess<ThingOwner<ThingWithComps>, List<ThingWithComps>>("innerList");
        // 1: this kind never ticks and holds nothing; 2: the game has to look
        static bool Never(Thing t)
        {
            int i = t.def.index; byte k = (uint)i < (uint)kinds.Length ? kinds[i] : (byte)2; if (k == 0) { var c = t.def.thingClass; kinds[i] = k = t.def.tickerType == TickerType.Never && c != null && !typeof(IThingHolder).IsAssignableFrom(c) && !typeof(IThingHolderTickable).IsAssignableFrom(c) && t.GetType() == c ? (byte)1 : (byte)2; }
            return k == 1;
        }
        static void Tick<T>(ThingOwner o, List<T> l) where T : Thing
        {
            if (o.dontTickContents) return; for (int i = l.Count - 1; i >= 0; i--) { if (i >= l.Count) continue; var t = l[i]; if (!Never(t)) { ticked++; ticks = true; t.DoTick(); } if (t.Destroyed && o.removeContentsIfDestroyed) o.Remove(t); }
        }
        static bool ticks;       // something in there ticked
        // true: done here
        static bool Done(Thing t)
        {
            if (!(t is Pawn p) || !MapWork.Has(MapWork.Carried) || t.GetType() != typeof(Pawn) || !p.Spawned) return false; if (Pockets.Empty(p, GenTicks.TicksGame)) return true; bool known = true; ticks = false; var m = p.Map; int n = DefDatabase<ThingDef>.DefCount; if (kindsFor != n) { kindsFor = n; kinds = new byte[n + 1]; }
            if (tickOf != GenTicks.TicksGame || !ReferenceEquals(mapOf, m)) { tickOf = GenTicks.TicksGame; mapOf = m; held = ThingOwnerUtility.ContentsSuspended(m); } if (held) return true; pawns++;
            if (p.inventory != null && p.inventory.innerContainer is { } a && a.GetType() == typeof(ThingOwner<Thing>)) Tick(a, inner(a)); else if (p.inventory != null) { known = false; p.inventory.GetDirectlyHeldThings()?.DoTick(); } if (p.Destroyed) return true;
            if (p.carryTracker != null && p.carryTracker.innerContainer is { } b && b.GetType() == typeof(ThingOwner<Thing>)) Tick(b, inner(b)); else if (p.carryTracker != null) { known = false; p.carryTracker.GetDirectlyHeldThings()?.DoTick(); } if (p.Destroyed) return true;
            if (p.equipment != null) { if (p.equipment.GetDirectlyHeldThings() is ThingOwner<ThingWithComps> e && e.GetType() == typeof(ThingOwner<ThingWithComps>)) Tick(e, gear(e)); else { known = false; p.equipment.GetDirectlyHeldThings()?.DoTick(); } if (p.Destroyed) return true; }
            if (p.apparel != null) { if (p.apparel.GetDirectlyHeldThings() is ThingOwner<Apparel> w && w.GetType() == typeof(ThingOwner<Apparel>)) Tick(w, worn(w)); else { known = false; p.apparel.GetDirectlyHeldThings()?.DoTick(); } }
            if (!p.Destroyed) Pockets.Seen(p, known && !ticks); return true;
        }
        public static void Forget() { mapOf = null; tickOf = -1; }

        [HarmonyPatch(typeof(Thing), nameof(Thing.DoTick))]
        static class Patch
        {
            static bool Prepare() => Small.Wanted && Small.Free(AccessTools.Method(typeof(Thing), nameof(Thing.DoTick)), AccessTools.Method(typeof(Pawn), nameof(Pawn.GetChildHolders)), AccessTools.Method(typeof(ThingOwner), nameof(ThingOwner.DoTick)), AccessTools.Method(typeof(ThingOwnerUtility), nameof(ThingOwnerUtility.ContentsSuspended)));
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, ILGenerator gen)
            {
                // "if (!isHolder) return;" comes right before "if (tickable != null && ...)": in between
                var l = code.ToList(); int i = l.FindIndex(c => c.opcode == OpCodes.Ldfld && c.operand is FieldInfo f && f.Name == "cachedTickable") - 1; if (i < 3 || !l[i].IsLdarg(0) || l[i - 1].opcode != OpCodes.Ret || l[i].labels.Count == 0) throw new Exception("the end of a thing's tick looks different");
                var go = gen.DefineLabel(); var first = new CodeInstruction(OpCodes.Ldarg_0) { labels = l[i].labels }; l[i].labels = new List<Label> { go }; l.InsertRange(i, new[] { first, new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(CarriedThings), nameof(Done))), new CodeInstruction(OpCodes.Brfalse, go), new CodeInstruction(OpCodes.Ret) }); return l;
            }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // For the paths asked for in a tick the game copies its list of doors, of things that make a way dearer and of all pawns on the map. They are copied again only when one of the
    // three has changed. The doors are still asked every tick whether they are about to close.
    public static class PathLists
    {
        sealed class Seen { public int tick; public List<Thing> doors, dear; public IReadOnlyList<Pawn> pawns; public int doorsV, dearV, pawnsV, doorsN, dearN, pawnsN, outV; } static readonly ConditionalWeakTable<PathFinder, Seen> all = new ConditionalWeakTable<PathFinder, Seen>(); public static long kept, copied, compared, wrong; public static bool Check; public static void Zero() => kept = copied = compared = wrong = 0;
        static readonly AccessTools.FieldRef<PathFinder, int> tickOf = AccessTools.FieldRefAccess<PathFinder, int>("cachedTick"); static readonly AccessTools.FieldRef<PathFinder, Map> mapOf = AccessTools.FieldRefAccess<PathFinder, Map>("map");
        static readonly AccessTools.FieldRef<PathFinder, List<Thing>> doorsOf = AccessTools.FieldRefAccess<PathFinder, List<Thing>>("cachedDoors"); static readonly AccessTools.FieldRef<PathFinder, List<Pawn>> pawnsOf = AccessTools.FieldRefAccess<PathFinder, List<Pawn>>("cachedPawns"); static readonly AccessTools.FieldRef<PathFinder, List<IPathFindCostProvider>> dearOf = AccessTools.FieldRefAccess<PathFinder, List<IPathFindCostProvider>>("cachedProviders");
        static void Lists(PathFinder f, out List<Thing> doors, out List<Thing> dear, out List<Pawn> pawns) { var m = mapOf(f); doors = m.listerThings.ThingsInGroup((ThingRequestGroup)79); dear = m.listerThings.ThingsInGroup((ThingRequestGroup)80); pawns = m.mapPawns.AllPawnsSpawned as List<Pawn>; }
        [HarmonyPatch(typeof(PathFinder), "EnsureDoorsPawnsCached")]
        static class Patch
        {
            // the two kinds of lists by their numbers in the game's code: only if they are what they are called there
            static bool Prepare() => Small.Wanted && ((ThingRequestGroup)79).ToString().Contains("Door") && AccessTools.Method(typeof(PathFinder), "EnsureDoorsPawnsCached") != null;
            static bool Prefix(PathFinder __instance)
            {
                int now = GenTicks.TicksGame; if (tickOf(__instance) == now || !MapWork.Has(MapWork.PathLists) || !Crowd.OnMain) return true; if (!all.TryGetValue(__instance, out var s)) return true; Lists(__instance, out var d, out var x, out var p); if (p == null) return true; var od = doorsOf(__instance);
                if (!ReferenceEquals(s.doors, d) || !ReferenceEquals(s.dear, x) || !ReferenceEquals(s.pawns, p) || s.doorsV != ListVersion<Thing>.Of(d) || s.dearV != ListVersion<Thing>.Of(x) || s.pawnsV != ListVersion<Pawn>.Of(p) || s.doorsN != d.Count || s.dearN != x.Count || s.pawnsN != p.Count || od.Count != d.Count || pawnsOf(__instance).Count != p.Count || dearOf(__instance).Count != x.Count) return true;
                if (Check && (kept & 31) == 0) { compared++; var op = pawnsOf(__instance); bool ok = true; for (int i = 0; ok && i < p.Count; i++) ok = ReferenceEquals(op[i], p[i]); for (int i = 0; ok && i < d.Count; i++) ok = ReferenceEquals(od[i], d[i]); if (!ok) wrong++; }
                kept++; tickOf(__instance) = now; for (int i = 0; i < od.Count; i++) if (od[i] is Building_Door b) b.SnapshotWillCloseSoonForJobs(); return false;
            }
            static void Postfix(PathFinder __instance, bool __runOriginal)
            {
                if (!__runOriginal || !MapWork.Has(MapWork.PathLists)) return; Lists(__instance, out var d, out var x, out var p); if (p == null) return; copied++; var s = all.GetOrCreateValue(__instance); s.doors = d; s.dear = x; s.pawns = p; s.doorsV = ListVersion<Thing>.Of(d); s.dearV = ListVersion<Thing>.Of(x); s.pawnsV = ListVersion<Pawn>.Of(p); s.doorsN = d.Count; s.dearN = x.Count; s.pawnsN = p.Count;
            }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // The combat log: when two fights turn out to be one, the game puts their entries together and sorts all of them anew by age, for nearly every shot of a large fight. Both lists are
    // in order already, so they are only merged. Anything out of order is left to the game.
    public static class BattlesMerged
    {
        static readonly AccessTools.FieldRef<LogEntry, int> madeAt = AccessTools.FieldRefAccess<LogEntry, int>("ticksAbs"); public static long merged, left; public static void Zero() => merged = left = 0; static readonly List<LogEntry> spare = new List<LogEntry>();
        internal static bool Sorted(List<LogEntry> l) { for (int i = 1; i < l.Count; i++) if (madeAt(l[i]) > madeAt(l[i - 1])) return false; return true; }
        // stable, as the game's sort: of the same age, his own entries first, each side in its order
        internal static void Merge(List<LogEntry> a, List<LogEntry> b)
        {
            int m = b.Count; if (m == 0) return; spare.Clear(); spare.AddRange(b); int i = a.Count - 1, j = m - 1; a.AddRange(b); int k = a.Count - 1; while (j >= 0) { if (i >= 0 && madeAt(a[i]) < madeAt(spare[j])) a[k--] = a[i--]; else a[k--] = spare[j--]; } spare.Clear();
        }
        [HarmonyPatch(typeof(Battle), nameof(Battle.Absorb))]
        static class Patch
        {
            static bool Prepare() => Small.Wanted;
            static bool Prefix(Battle __instance, Battle __0)
            {
                if (!MapWork.Has(MapWork.CombatLog) || __0 == null || ReferenceEquals(__0, __instance) || !Crowd.OnMain || !Sorted(__0.entries) || !Sorted(__instance.entries)) { left++; return true; } merged++;
                __instance.creationTimestamp = Mathf.Min(__instance.creationTimestamp, __0.creationTimestamp); Merge(__instance.entries, __0.entries); foreach (var c in __0.concerns) __instance.concerns.Add(c); __0.entries.Clear(); __0.concerns.Clear(); __0.absorbedBy = __instance; __instance.battleName = null; return false;
            }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // "Which of the colony's people is he related to?" is asked for everybody who is killed. The game puts together the list of all people of the colony, free or prisoner, wherever they
    // are, and asks for each. Whoever is related to him is among those the game itself calls possibly related; if nobody there belongs to the colony, the answer is known.
    public static class ColonyKin
    {
        public static long asked, atOnce, compared, wrong; public static bool Check; public static void Zero() => asked = atOnce = compared = wrong = 0;
        [HarmonyPatch(typeof(PawnRelationUtility), nameof(PawnRelationUtility.GetMostImportantColonyRelative))]
        static class Patch
        {
            static bool Prepare() => Small.Wanted;
            static bool Prefix(Pawn __0, ref Pawn __result, out bool __state)
            {
                __state = false; if (!MapWork.Has(MapWork.Kin) || !Crowd.OnMain || __0?.relations == null) return true; asked++; if (!__0.relations.RelatedToAnyoneOrAnyoneRelatedToMe) { __result = null; return false; }
                foreach (var p in __0.relations.PotentiallyRelatedPawns) if (!p.Dead && (p.Faction == Faction.OfPlayer || p.HostFaction == Faction.OfPlayer || p.IsPrisoner)) return true;
                atOnce++; if (Check && (atOnce & 3) == 0) { __state = true; return true; } __result = null; return false;
            }
            static void Postfix(Pawn __result, bool __state) { if (__state) { compared++; if (__result != null) wrong++; } }
        }
    }
}

namespace GoneToPlaid
{
    // what all the small parts did, for the benchmark's report
    public static class SmallNews
    {
        static string C(long compared, long wrong) => compared == 0 ? "" : $" (compared {compared:N0}, wrong {wrong:N0})";
        public static (long part, long compared, long wrong)[] Compared() => new[] { (MapWork.Sounds, SoundRoom.compared, SoundRoom.wrong), (MapWork.Flee, FleeFrom.compared, FleeFrom.wrong), (MapWork.Dangers, RegionDanger.compared, RegionDanger.wrong), (MapWork.Groups, GroupNews.compared, GroupNews.wrong), (MapWork.PathLists, PathLists.compared, PathLists.wrong), (MapWork.Kin, ColonyKin.compared, ColonyKin.wrong) };
        public static string Report(long ticks) => $"small parts: sounds asked {SoundRoom.asked:N0}{C(SoundRoom.compared, SoundRoom.wrong)}; fleeing {FleeFrom.asked:N0} times, {FleeFrom.tiles:N0} tiles{C(FleeFrom.compared, FleeFrom.wrong)}; danger of regions asked {RegionDanger.asked:N0}, worked out {RegionDanger.made:N0}{C(RegionDanger.compared, RegionDanger.wrong)}; "
            + $"news for groups {GroupNews.asked:N0}, nobody listens {GroupNews.left:N0}{C(GroupNews.compared, GroupNews.wrong)}; carried things: people {CarriedThings.pawns:N0}, things {CarriedThings.things:N0}, ticked {CarriedThings.ticked:N0}; lists for paths kept {PathLists.kept:N0}, made anew {PathLists.copied:N0}{C(PathLists.compared, PathLists.wrong)}; fights put together {BattlesMerged.merged:N0}, left to the game {BattlesMerged.left:N0}; relatives in the colony asked {ColonyKin.asked:N0}, known at once {ColonyKin.atOnce:N0}{C(ColonyKin.compared, ColonyKin.wrong)}";
    }
}
