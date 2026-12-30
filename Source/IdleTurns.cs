using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Things whose turn does nothing. Every tick everything that is marked as "ticks" gets a turn: a glowing crystal too, whose only parts are a light and something that explodes once it has been set off. The turn goes through the thing,
    // its list of parts and each part, all over the memory, to find out that there is nothing to do; with 44,000 crystals on a map that is 10 ms a tick.
    // Here a thing whose parts all do nothing in a turn gets a mark, and its next turns are left out. What can wake it (its fuse is lit) takes the mark away first. Every 64 ticks each one is looked at in full again.
    // Only things without a turn of their own (the game's plain building or thing) and parts that have none are meant; anything another mod gives a turn keeps it.
    public static class IdleTurns
    {
        static ulong[] marks = new ulong[1 << 12]; static readonly Dictionary<int, Thing> awake = new Dictionary<int, Thing>();      // (by number: when two things have the same one, the other must not be marked while this one is burning)
        static byte[] kinds = new byte[0]; static readonly Dictionary<Type, byte> parts = new Dictionary<Type, byte>(); static Game game; static int now = int.MinValue, looked; static bool on, free;
        public static bool Off, Put; public static long passed, turns, marked, woken, late; public static void Zero() => passed = turns = marked = woken = late = 0;
        public static void Forget() { if (marks.Length > 1 << 17) marks = new ulong[1 << 12]; else Array.Clear(marks, 0, marks.Length); awake.Clear(); act.Clear(); place.Clear(); whole = null; game = null; now = int.MinValue; } public static void Again() { kinds = new byte[0]; parts.Clear(); looked = 0; now = int.MinValue; Array.Clear(marks, 0, marks.Length); }

        const byte Unknown = 0, Never = 1, Maybe = 2; const byte NoTurn = 1, Fuse = 2, OwnTurn = 3, Hidden = 4;
        static readonly (Type t, string n)[] functions = { (typeof(Thing), "DoTick"), (typeof(Thing), "Tick"), (typeof(Thing), "TickInterval"), (typeof(ThingWithComps), "Tick"), (typeof(ThingWithComps), "TickInterval"), (typeof(ThingComp), "CompTick"), (typeof(ThingComp), "CompTickInterval") };
        static void NewTick(int tick)
        {
            now = tick; if (!ReferenceEquals(game, Current.Game)) { Forget(); game = Current.Game; now = tick; }
            if (looked-- <= 0) { looked = 2000; free = functions.All(f => { var m = AccessTools.DeclaredMethod(f.t, f.n); return m == null || !Optimizations.OthersPatch(m); }); if (!free) Array.Clear(marks, 0, marks.Length); } on = free && !Off && Optimizations.Applied && PlaidMod.Settings.speedPawnTick;
        }
        // The list the game is about to go through, without the things that rest, in the same order. One pass over the numbers of the things, the next ones asked for ahead.
        static readonly List<Thing> act = new List<Thing>(); static readonly List<int> place = new List<int>(); static List<Thing> whole; static int turn = -1;
        public static List<Thing> Of(List<Thing> list)
        {
            whole = null; turn = -1; int tick = GenTicks.TicksGame, n = list.Count; if (tick != now) NewTick(tick); if (!on || n < 256 || list[0].def.tickerType != TickerType.Normal) return list; act.Clear(); place.Clear(); var all = CollectionsMarshal.AsSpan(list); var m = marks; long left = 0;
            for (int i = 0; i < all.Length; i++)
            {
                if (i + 16 < all.Length) Near(all[i + 16]); var t = all[i]; int id = t.thingIDNumber, w = id >> 6;
                if ((uint)w < (uint)m.Length && (m[w] >> id & 1) != 0 && (tick + id & 63) != 0 && Kind(t) == Maybe) { left++; continue; } act.Add(t); place.Add(i);
            }
            passed += left; if (left == 0) return list; whole = list; return act;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static unsafe void Near(Thing t) { if (Sse.IsSupported && t != null) Sse.Prefetch0((byte*)*(void**)Unsafe.AsPointer(ref t) + 32); }
        // stands where a thing of that list gets its turn
        public static void Do(Thing t)
        {
            if (!on) { t.DoTick(); return; } if (whole != null) { do turn++; while (turn < act.Count && !ReferenceEquals(act[turn], t)); }      // (things that are gone don't come here)
            byte k = Kind(t); if (k != Maybe) { t.DoTick(); return; } turns++; int id = t.thingIDNumber, i = id >> 6; bool had = (uint)i < (uint)marks.Length && (marks[i] >> id & 1) != 0; if (had) Counted(t, now - 1); t.DoTick(); bool rest = !t.Destroyed && Rest(t);
            if (rest) { if (awake.Count > 0 && awake.TryGetValue(id, out var o)) { if (!ReferenceEquals(o, t) && !o.Destroyed) return; awake.Remove(id); } if (had || id < 0 || id > 128 << 20) return; if (i >= marks.Length) Array.Resize(ref marks, Math.Max(i + 1, marks.Length * 2)); marks[i] |= 1UL << id; marked++; }
            else if (t.Destroyed) { if (awake.Count > 0 && awake.TryGetValue(id, out var o) && ReferenceEquals(o, t)) awake.Remove(id); } else { if (had) { marks[i] &= ~(1UL << id); late++; } if (!awake.ContainsKey(id)) awake[id] = t; }
        }
        // set off by something that had its turn before it: then its own turn is still to come in this tick
        static bool Join(Thing t)
        {
            var l = whole; if (l == null || turn < 0 || turn >= place.Count) return false; int at = l.IndexOf(t); if (at < 0 || at <= place[turn]) return false; int k = place.BinarySearch(at); if (k >= 0) return true; place.Insert(~k, at); act.Insert(~k, t); return true;
        }
        // how many ticks it has been since its last turn "every few ticks", after so and so many ticks of the game: what the game would have counted meanwhile
static Func<Thing, int> Asker(string n) => AccessTools.MethodDelegate<Func<Thing, int>>(AccessTools.PropertyGetter(typeof(Thing), n)); static readonly Func<Thing, int> least = Asker("MinTickIntervalRate"), most = Asker("MaxTickIntervalRate"), offset = Asker("UpdateRateTickOffset");
        static void Counted(Thing t, int ticks) { int r = Mathf.Min(Mathf.Max(t.UpdateRateTicks, least(t)), most(t)); if (r <= 1) { t.tickDelta = 0; return; } long m = ((long)ticks + offset(t)) % r; t.tickDelta = (int)(m < 0 ? m + r : m); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static byte Kind(Thing t) { int d = t.def.index; var k = kinds; if ((uint)d < (uint)k.Length && k[d] != Unknown) return k[d]; return KindOf(t); }
        static byte KindOf(Thing t)
        {
            var d = t.def; if (d.index >= kinds.Length) Array.Resize(ref kinds, Math.Max(DefDatabase<ThingDef>.DefCount, d.index + 1)); byte k = Never;
            if (d.tickerType == TickerType.Normal && !(t is IThingHolder) && !(t is IThingHolderTickable) && !(t is Pawn)) { var c = t.GetType(); if (Plain(c, "Tick") && Plain(c, "TickInterval") && AccessTools.Method(c, "DoTick")?.DeclaringType == typeof(Thing)) k = Maybe; } return kinds[d.index] = k;
        }
        static bool Plain(Type c, string n) { var m = AccessTools.Method(c, n); return m != null && (m.DeclaringType == typeof(Thing) || m.DeclaringType == typeof(ThingWithComps)); }
        // nothing to do in a turn, as things are now?
        static bool Rest(Thing t)
        {
            if (!(t is ThingWithComps w)) return true; var l = w.comps; if (l == null) return true; for (int i = 0; i < l.Count; i++)
            {
                var c = l[i]; if (c == null) return false; var type = c.GetType(); if (!parts.TryGetValue(type, out byte p)) parts[type] = p = PartOf(type); if (p == NoTurn) continue; var e = p == Fuse ? (CompExplosive)c : null; if (p == Hidden) { if (HiddenAnimals.Rests(c)) continue; return false; } if (p == OwnTurn || (e.props as CompProperties_Explosive)?.countdownTicks != null) { kinds[t.def.index] = Never; return false; } if (e.wickStarted || countdown(e) > 0) return false;
            }
            return true;
        }
        static byte PartOf(Type c)
        {
            if (HiddenAnimals.Is(c)) return Hidden; if (AccessTools.Method(c, nameof(ThingComp.CompTickInterval))?.DeclaringType != typeof(ThingComp)) return OwnTurn; var m = AccessTools.Method(c, nameof(ThingComp.CompTick)); if (m == null) return OwnTurn; if (m.DeclaringType == typeof(ThingComp)) return NoTurn;
            return m.DeclaringType == typeof(CompExplosive) && !Optimizations.OthersPatch(m) && PawnTick.Shape(m) == FuseShape ? Fuse : OwnTurn;
        }
        static readonly AccessTools.FieldRef<CompExplosive, int> countdown = AccessTools.FieldRefAccess<CompExplosive, int>("countdownTicksLeft");
        const ulong FuseShape = 0x16a63091bf4272e6;
        static void Wake(CompExplosive __instance) => WakeUp(__instance); internal static void WakeUp(ThingComp __instance) { var t = __instance.parent; if (t == null) return; int id = t.thingIDNumber, i = id >> 6; if ((uint)i < (uint)marks.Length && (marks[i] >> id & 1) != 0) { marks[i] &= ~(1UL << id); woken++; bool yet = now != GenTicks.TicksGame || Join(t); Counted(t, yet ? GenTicks.TicksGame - 1 : GenTicks.TicksGame); } if (Current.ProgramState == ProgramState.Playing && Kind(t) == Maybe) { awake[id] = t; Join(t); } }

        // Ore with an animal hidden in it (Dark Ages: Beasts and Monsters: 28,844 pieces of it on a map with sixteen floors). Every tick each piece asks whether its animal is on the way out, and every 600 ticks whether it is damaged enough for that;
        // a hit asks as well. While nothing is counting down and it isn't damaged that much, a turn does nothing.
        static class HiddenAnimals
        {
            static Type type; static bool looked, ok; static Func<ThingComp, int> emerging, delay; static Func<ThingComp, bool> can; static AccessTools.FieldRef<object, float> least; const ulong Turn = TurnShape, Interval = IntervalShape, Damage = DamageShape;
            internal static bool Is(Type c)
            {
                if (c.FullName != "EmergingAnimals.CompEmergingAnimal") return false; if (looked) return ok && c == type; looked = true; type = c; try
                {
                    MethodInfo M(string n) => AccessTools.DeclaredMethod(c, n); MethodInfo t = M("CompTick"), v = M("CompTickInterval"), d = M("DamageCheck"), hit = M("PostPostApplyDamage"), later = M("AttackedDelay"); ulong a = IslandsFast.Print(t), b = IslandsFast.Print(v), e = IslandsFast.Print(d); Seen = $"{a:x16} {b:x16} {e:x16}"; if (a != Turn || b != Interval || e != Damage || hit == null || later == null || new[] { t, v, d, hit, later }.Any(Optimizations.OthersPatch)) return false;
                    var x = AccessTools.DeclaredField(c, "emergingTicks"); var y = AccessTools.DeclaredField(c, "naturalEmergeDelay"); var z = AccessTools.DeclaredField(c, "canEmerge"); var q = AccessTools.Field(c.Assembly.GetType("EmergingAnimals.CompProperties_EmergingAnimal"), "emergeAtHealthThreshold"); if (x?.FieldType != typeof(int) || y?.FieldType != typeof(int) || z?.FieldType != typeof(bool) || q?.FieldType != typeof(float)) return false;
                    var ex = AccessTools.FieldRefAccess<object, int>(x); var ey = AccessTools.FieldRefAccess<object, int>(y); var ez = AccessTools.FieldRefAccess<object, bool>(z); least = AccessTools.FieldRefAccess<object, float>(q); emerging = p => ex(p); delay = p => ey(p); can = p => ez(p);
                    var wake = new HarmonyMethod(typeof(IdleTurns), nameof(WakeUp)) { priority = Priority.First }; var h = new Harmony("wevegone.toplaid.idle"); h.Patch(hit, prefix: wake); h.Patch(later, prefix: wake); ok = true;
                }
                catch (Exception e) { Log.Message("[Gone to Plaid] Ore with an animal in it keeps its turns: " + (e.InnerException ?? e).Message); } return ok;
            }
            internal static string Seen = "";
            internal static bool Rests(ThingComp c) { if (emerging(c) > 0 || delay(c) > 0) return false; if (!can(c)) return true; var t = c.parent; return (float)t.HitPoints / t.MaxHitPoints >= least(c.props); }
        }
        const ulong TurnShape = 0x7dcd9c481c5c96a9, IntervalShape = 0xb937029b60772737, DamageShape = 0x0f50a81349cacdae;

        [HarmonyPatch(typeof(TickList), nameof(TickList.Tick))]
        static class Patch_Turn
        {
            static bool Prepare() => PlaidMod.Settings.speedPawnTick;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); var turn = AccessTools.Method(typeof(Thing), nameof(Thing.DoTick)); var at = l.Where(c => c.Calls(turn)).ToList(); if (at.Count != 1) { Log.Warning("[Gone to Plaid] The list of everything that ticks looks different (" + at.Count + " turns); things at rest keep theirs."); return l; } 
                // "list = lists[now % every]", just before it is put aside
                int k = l.FindIndex(c => c.opcode == OpCodes.Rem); if (k < 0 || k + 2 >= l.Count || !(l[k + 1].operand is MethodInfo g && g.Name == "get_Item" && g.ReturnType == typeof(List<Thing>)) || !l[k + 2].IsStloc()) { Log.Warning("[Gone to Plaid] The list of everything that ticks looks different; things at rest keep their turns."); return l; }
                at[0].opcode = OpCodes.Call; at[0].operand = AccessTools.Method(typeof(IdleTurns), nameof(Do)); l.Insert(k + 2, new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(IdleTurns), nameof(Of)))); Put = true; return l;
            }
        }
        [HarmonyPatch]
        static class Patch_Lit
        {
            static bool Prepare() => PlaidMod.Settings.speedPawnTick; static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(CompExplosive), nameof(CompExplosive.StartWick)); yield return AccessTools.Method(typeof(CompExplosive), nameof(CompExplosive.PostSpawnSetup)); }
            [HarmonyPriority(Priority.First)] static void Prefix(CompExplosive __instance) => Wake(__instance);
        }
        public static string Report(long ticks) => passed == 0 ? "" : $"turns of things at rest left out {passed / (double)Math.Max(1, ticks):N0} a tick, looked at {turns / (double)Math.Max(1, ticks):N0}; marked {marked:N0}, woken {woken:N0}, awake without a word {late:N0}";
    }
}
