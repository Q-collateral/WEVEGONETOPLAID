using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid.Benchmark
{
    // The states of all pawns of a map side by side: one byte per pawn, in the order of the game's own list, from a start that
    // never moves to an end that moves as pawns come and go. 64 pawns share one line of memory, 32 are compared at once.
    // Who goes through all pawns takes number + 1 and touches a pawn only when it fits. A pawn holds its number in a field
    // that the engine adds to it. The few places that change a state write the byte anew right after. Part of the mod's
    // optimizations (PawnStatesPlay starts and ends it with each game); the benchmark can hold it off or start it itself.
    public static unsafe class PawnStates
    {
        public const byte Here = 1, Down = 2, Draft = 4, Mental = 8, Dead = 16, Free = 32, Lying = 64, Joyous = 128;
        public const byte Young = 1;       // second byte: a person who isn't grown up (or whose age hasn't been worked out yet)
        public const byte Special = 2;     // second byte: who is his enemy is not decided by his faction alone: berserk, prisoner, slave, predator ... : the game is asked
        const int Room = 65536, Areas = 32;     // 65,536 numbers for each map
        public static bool On, Installed, Getters; public static string Problem = "";
        // 0: as in play (on from a game's first tick to its end, and off for good at the first answer that differs from the game's); 1: held off; 2: the benchmark starts and ends it, differences are only counted
        public static int Mode; public static bool Every;     // Every: a test compares every single answer instead of one in many
        // number -> state; made once and never moved, so its address can stand in the game's code
        static readonly byte[] first = GC.AllocateArray<byte>(Room * Areas + 64, true), second = GC.AllocateArray<byte>(Room * Areas + 64, true); static readonly ushort[] factions = GC.AllocateArray<ushort>(Room * Areas + 64, true); static readonly byte[] groups = GC.AllocateArray<byte>(Room * Areas + 64, true), hostile = GC.AllocateArray<byte>(65536, true);
        static readonly byte* A = (byte*)Unsafe.AsPointer(ref first[0]), B = (byte*)Unsafe.AsPointer(ref second[0]); static readonly ushort* F = (ushort*)Unsafe.AsPointer(ref factions[0]); static readonly long at = (long)A;
        // number -> the faction he belongs to now (0: none, or too many factions: the game is asked); two factions -> 0 not hostile, 1 hostile, 2 ask the game
        static readonly byte* G = (byte*)Unsafe.AsPointer(ref groups[0]), R = (byte*)Unsafe.AsPointer(ref hostile[0]);
        // number -> where he is: x in the low 16 bits, z in the high ones
        static readonly int[] places = GC.AllocateArray<int>(Room * Areas + 64, true); static readonly int* P = (int*)Unsafe.AsPointer(ref places[0]); static int Place(Pawn p) { var c = p.Position; return c.z << 16 | c.x & 0xffff; }
        public static void Moved(Pawn p) { if (!On || number == null) return; int n = number(p); if (n != 0) P[n] = Place(p); }
        // How often each kind of thing has changed. Who has worked something out remembers the numbers it depends on; the same numbers: nothing to do.
        public static int moves, life, drafts, minds, frees, lies, joys, youngs, specials, relations, held, run; static bool relationsOld = true;

        public sealed class Area { public List<Pawn>[] free = new List<Pawn>[256]; public int[] freeAt = new int[256], freeCount = new int[256], calmAt = new int[256]; public int youngAt = -1, joyAt = -1, lyingAt = -1; public readonly List<Pawn> people = new List<Pawn>(), bigs = new List<Pawn>(), strangers = new List<Pawn>(); public int strangersAt = -1, strangersThere; public readonly List<Pawn> lying = new List<Pawn>(); public int index, end, holes, closed; public MapPawns owner; public Pawn[] who = new Pawn[1024]; public int Start => index * Room; }
        static readonly List<Area> areas = new List<Area>(); static Area last; static readonly Area[] slots = new Area[Areas]; public static int maps, mapsLeft;
        // is this really the pawn who has the number? (a mod can copy a pawn, number and all)
        static bool Mine(Pawn p, int n) { var a = slots[n >> 16]; int row = n & 65535; return a != null && row <= a.end && ReferenceEquals(a.who[row], p); }
        static readonly Dictionary<Faction, ushort> factionNo = new Dictionary<Faction, ushort>();
        static Area Find(MapPawns m) { var l = last; if (l != null && ReferenceEquals(l.owner, m)) return l; for (int i = 0; i < areas.Count; i++) if (ReferenceEquals(areas[i].owner, m)) return last = areas[i]; return null; }

        // ---------------- the pawn's number ----------------
        delegate ref int NumberOf(Pawn p); static NumberOf number; static FieldInfo numberField => PawnNumber.field; static string how => PawnNumber.how;

        // ---------------- what a pawn's bytes are ----------------
        static readonly AccessTools.FieldRef<Pawn_AgeTracker, int> stageOf = AccessTools.FieldRefAccess<Pawn_AgeTracker, int>("cachedLifeStageIndex");
        public static byte StateOf(Pawn p)
        {
            int s = Here; if (p.Downed) s |= Down | Lying; if (p.Drafted) s |= Draft; if (p.InMentalState) s |= Mental; if (p.Dead) s |= Dead | Lying;
            if (p.RaceProps.Humanlike && p.HostFaction == null && !(ModsConfig.AnomalyActive && p.IsSubhuman)) s |= Free;
            if (p.jobs != null && p.jobs.posture != PawnPosture.Standing) s |= Lying;
            var t = p.story?.traits?.allTraits; if (t != null) for (int i = 0; i < t.Count; i++) if (t[i].def == TraitDefOf.Joyous) { s |= Joyous; break; }
            return (byte)s;
        }
        static byte SecondOf(Pawn p) => (byte)((p.RaceProps.Humanlike && (p.ageTracker == null || stageOf(p.ageTracker) < 0 || !p.DevelopmentalStage.Adult()) ? Young : 0) | (SpecialOf(p) ? Special : 0));
        static readonly AccessTools.FieldRef<Pawn_MindState, bool> willJoin = AccessTools.FieldRefAccess<Pawn_MindState, bool>("willJoinColonyIfRescuedInt");
        // everything GenHostility.HostileTo asks two pawns before it comes to their factions, as far as it isn't the same for all
        static bool SpecialOf(Pawn p)
        {
            if (p.Faction == null || p.MentalState != null || p.HostFaction != null || p.IsSlave || p.IsPrisoner || p.mutant != null || p.canBeDormant != null || p.activity != null || p.kindDef == null || p.kindDef.hostileToAll || p.RaceProps.predator || p.RaceProps.Roamer || p.mindState == null || willJoin(p.mindState)) return true;
            var t = p.story?.traits?.allTraits; if (t != null) for (int i = 0; i < t.Count; i++) if (t[i].def.disableHostilityFromFaction != null || t[i].def.disableHostilityFromAnimalType.HasValue) return true;
            return ModsConfig.AnomalyActive && p.health.hediffSet.HasHediff(HediffDefOf.ShamblerCorpse);
        }
        static ushort NoOf(Faction f) { if (f == null) return 0; if (!factionNo.TryGetValue(f, out ushort n)) { factionNo[f] = n = (ushort)(factionNo.Count + 1); relationsOld = true; } return n; }
        static byte GroupOf(Pawn p) { int f = NoOf(p.Faction); return f > 255 ? (byte)0 : (byte)f; }
        static void Write(Pawn p, int n)
        {
            P[n] = Place(p); byte a = StateOf(p); int d = a ^ A[n]; A[n] = a; byte b = SecondOf(p), g = GroupOf(p); int e = b ^ B[n]; B[n] = b; if (g != G[n]) { G[n] = g; specials++; } if ((d | e) == 0) return;
            if ((d & (Down | Dead)) != 0) life++; if ((d & Draft) != 0) drafts++; if ((d & Mental) != 0) minds++; if ((d & Free) != 0) frees++; if ((d & Lying) != 0) lies++; if ((d & Joyous) != 0) joys++; if ((e & Young) != 0) youngs++; if ((e & Special) != 0) specials++;
        }

        // ---------------- pawns come and go ----------------
        public static long added, removed, refreshed, closings;
        static void Add(Area a, Pawn p)
        {
            if (a.end >= Room - 1 || a.holes > 64 && a.holes * 4 > a.end) { Close(a); if (a.end >= Room - 1) { Fail("more than 65,535 pawns on one map"); return; } }
            int row = ++a.end, n = a.Start + row; if (row >= a.who.Length) Array.Resize(ref a.who, a.who.Length * 2); a.who[row] = p; F[n] = NoOf(p.Faction); number(p) = n; Write(p, n); added++; moves++; if (Big(p)) a.bigs.Add(p); if (p.def?.race != null && p.def.race.Humanlike) a.people.Add(p);
        }
        static void Remove(Area a, Pawn p)
        {
            int n = number(p), row = n - a.Start; if (n == 0 || row < 1 || row > a.end || !ReferenceEquals(a.who[row], p)) return;
            a.who[row] = null; A[n] = B[n] = G[n] = 0; F[n] = 0; number(p) = 0; removed++; moves++; if (Big(p)) a.bigs.Remove(p); if (p.def?.race != null && p.def.race.Humanlike) a.people.Remove(p); if (row == a.end) { while (a.end > 0 && a.who[a.end] == null) { if (a.end != row) a.holes--; a.end--; } } else a.holes++;
        }
        // the gaps are closed, everyone keeps his place in the order
        static void Close(Area a)
        {
            int to = 0, s = a.Start; for (int i = 1; i <= a.end; i++) { var p = a.who[i]; if (p == null) continue; to++; if (to == i) continue; a.who[to] = p; A[s + to] = A[s + i]; B[s + to] = B[s + i]; F[s + to] = F[s + i]; G[s + to] = G[s + i]; P[s + to] = P[s + i]; number(p) = s + to; a.who[i] = null; A[s + i] = B[s + i] = G[s + i] = 0; F[s + i] = 0; }
            a.end = to; a.holes = 0; a.closed++; closings++;
        }
        static Area AreaOf(MapPawns m) { var a = Find(m); if (a != null) return a; int i = 0; while (i < Areas && slots[i] != null) i++; if (i == Areas) { Fail("more than 32 maps at once"); return null; } a = new Area { index = i, owner = m }; slots[i] = a; areas.Add(a); maps++; return a; }
        static void Empty(Area a) { for (int i = 1; i <= a.end; i++) { int n = a.Start + i; if (a.who[i] != null) { ref int x = ref number(a.who[i]); if (x == n) x = 0; } A[n] = B[n] = G[n] = 0; F[n] = 0; } a.end = a.holes = 0; a.bigs.Clear(); a.people.Clear(); a.strangers.Clear(); a.strangersAt = -1; slots[a.index] = null; }
        // a map is gone: its numbers are free for the next one
        public static void MapGone(MapPawns m) { if (!On || m == null) return; try { var a = Find(m); if (a == null) return; Empty(a); areas.Remove(a); last = null; moves++; held++; mapsLeft++; } catch (Exception e) { Fail(e.ToString()); } }
        static void Registered(MapPawns __instance, Pawn __0)
        {
            if (!On || __0 == null) return; odd++; try { int n = number(__0); if (n != 0 && !Mine(__0, n)) number(__0) = n = 0; if (n != 0) { if (Find(__instance) is Area b && n >= b.Start && n < b.Start + Room) { F[n] = NoOf(__0.Faction); Write(__0, n); moves++; return; } Remove(slots[n >> 16], __0); } var l = __instance.AllPawnsSpawned; if (l.Count > 0 && ReferenceEquals(l[l.Count - 1], __0) && AreaOf(__instance) is Area a) Add(a, __0); } catch (Exception e) { Fail(e.ToString()); }
        }
        static void Unregistered(MapPawns __instance, Pawn __0) { if (!On || __0 == null) return; odd++; try { if (Find(__instance) is Area a) Remove(a, __0); } catch (Exception e) { Fail(e.ToString()); } }

        // ---------------- states change ----------------
        static readonly Dictionary<Type, Func<object, Pawn>> pawnBehind = new Dictionary<Type, Func<object, Pawn>>();
        static bool harness;
        // everyone who was seen to be a baby; whether he still is one, and where, is looked at when it is asked
        static readonly HashSet<Pawn> babies = new HashSet<Pawn>(); static readonly List<Pawn> grown = new List<Pawn>();
        static bool BabyOn(Map m) { if (babies.Count == 0) return false; bool any = false; foreach (var p in babies) if (p.Dead || p.Destroyed || !IsBaby(p)) grown.Add(p); else if (p.MapHeld == m) { any = true; break; } if (grown.Count > 0) { foreach (var p in grown) babies.Remove(p); grown.Clear(); } return any; }
        static string swallowed = "";
        static void Touched(object o)
        {
            if (!On || o == null) return;
            try
            {
                Pawn p = o as Pawn; if (p == null) { if (o is FactionRelation) { relationsOld = true; relations++; return; } if (o is Thing) return; var t = o.GetType(); if (!pawnBehind.TryGetValue(t, out var f)) { var fi = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).First(x => x.FieldType == typeof(Pawn)); pawnBehind[t] = f = x => (Pawn)fi.GetValue(x); } p = f(o); if (p == null) return; }
                if (o is Pawn_AgeTracker && IsBaby(p)) babies.Add(p);
                int n = number(p); if (n == 0 || !Mine(p, n)) { if (o is Pawn_HealthTracker) held++; return; } Write(p, n); refreshed++;
            }
            catch (Exception e) { if (!harness) Fail(e.ToString()); else swallowed = e.ToString(); }
        }
        // for the tests
        public static void OtherTouched(Pawn p) => Touched(p); public static bool Right(Pawn p) { int n = number(p); return n != 0 && Mine(p, n) && A[n] == StateOf(p); } public static bool TheGame(Func<bool> f) { pass = true; try { return f(); } finally { pass = false; } }
        static bool IsBaby(Pawn p) => p.RaceProps.Humanlike && p.ageTracker != null && stageOf(p.ageTracker) >= 0 && p.DevelopmentalStage.Baby();
        static readonly (Type t, string f)[] watched = { (typeof(Pawn_HealthTracker), "healthState"), (typeof(Pawn_DraftController), "draftedInt"), (typeof(MentalStateHandler), "curStateInt"), (typeof(Pawn_GuestTracker), "hostFactionInt"), (typeof(Pawn), "mutant"), (typeof(Pawn), "drafter"), (typeof(Pawn), "health"), (typeof(Pawn), "mindState"), (typeof(Pawn), "guest"), (typeof(Pawn), "jobs"), (typeof(Pawn), "story"), (typeof(Pawn_JobTracker), "posture"), (typeof(Pawn_AgeTracker), "cachedLifeStageIndex"), (typeof(Pawn), "kindDef"), (typeof(Pawn_GuestTracker), "guestStatusInt"), (typeof(Pawn_GuestTracker), "slaveFactionInt"), (typeof(Pawn_MindState), "willJoinColonyIfRescuedInt"), (typeof(Pawn), "canBeDormant"), (typeof(Pawn), "activity"), (typeof(Thing), "factionInt"), (typeof(FactionRelation), "kind") };
        static HashSet<FieldInfo> watch; static readonly MethodInfo touch = AccessTools.Method(typeof(PawnStates), nameof(Touched));
        static IEnumerable<CodeInstruction> AfterWrite(IEnumerable<CodeInstruction> code, ILGenerator gen)
        {
            var v = new Dictionary<Type, LocalBuilder>();
            foreach (var c in code)
            {
                if (c.opcode != OpCodes.Stfld || !(c.operand is FieldInfo f) || !watch.Contains(f)) { yield return c; continue; }
                if (!v.TryGetValue(f.FieldType, out var l)) v[f.FieldType] = l = gen.DeclareLocal(f.FieldType);
                var s = new CodeInstruction(OpCodes.Stloc, l); s.labels.AddRange(c.labels); s.blocks.AddRange(c.blocks.Where(b => b.blockType != ExceptionBlockType.EndExceptionBlock)); yield return s;
                yield return new CodeInstruction(OpCodes.Dup); yield return new CodeInstruction(OpCodes.Ldloc, l); yield return new CodeInstruction(OpCodes.Stfld, f); var e = new CodeInstruction(OpCodes.Call, touch); e.blocks.AddRange(c.blocks.Where(b => b.blockType == ExceptionBlockType.EndExceptionBlock)); yield return e;
            }
        }
        static readonly AccessTools.FieldRef<TraitSet, Pawn> pawnOfTraits = AccessTools.FieldRefAccess<TraitSet, Pawn>("pawn");
        static void TraitsChanged(TraitSet __instance) { if (On) Touched(pawnOfTraits(__instance)); }
        internal static void RelationsChanged() { relationsOld = true; relations++; }
        static void HediffAdded(Pawn_HealthTracker __instance, Hediff __0) { if (On && __0 != null && __0.def == HediffDefOf.ShamblerCorpse) Touched(__instance); }

        // ---------------- pawns inside something ----------------
        // The list of them changes when a pawn, or something with a living pawn in it, goes in or out or comes to the map or leaves it.
        static readonly Dictionary<ThingDef, bool> canHold = new Dictionary<ThingDef, bool>(); static readonly List<IThingHolder> kids = new List<IThingHolder>(); static readonly List<Thing> self = new List<Thing>();
        static bool HoldsPawn(Thing t)
        {
            if (t.def == null) return false; if (!canHold.TryGetValue(t.def, out bool can)) canHold[t.def] = can = ThingRequestGroup.ThingHolder.Includes(t.def); if (!can || t is Corpse) return false;
            kids.Clear(); self.Clear(); self.Add(t); ThingOwnerUtility.AppendThingHoldersFromThings(kids, self); self.Clear();
            for (int i = 0; i < kids.Count && i < 500; i++) { var h = kids[i]; var o = h.GetDirectlyHeldThings(); if (o != null) for (int k = 0; k < o.Count; k++) if (o[k] is Pawn p && !p.Dead) return true; h.GetChildHolders(kids); }
            return false;
        }
        static void InOrOut(Thing __0) { if (!On || __0 == null) return; try { if (__0 is Pawn || HoldsPawn(__0)) held++; } catch (Exception e) { held++; Fail(e.ToString()); } }
        static void ToOrFromMap(Thing __instance) { if (!On || __instance == null) return; try { if (HoldsPawn(__instance)) held++; } catch (Exception e) { held++; Fail(e.ToString()); } }
        static void HoldersChanged() { held++; }
        // The game goes through the containers in the order of the map's list of them, and when one leaves that list the last one takes its place: then the order has changed, whoever is inside. Asked at the very moment the list changes.
        public static void ListChanged(ListerThings l, Thing t, bool gone)
        {
            if (!On || t?.def == null || l.use != ListerThingsUse.Global) return; try { if (!canHold.TryGetValue(t.def, out bool can)) canHold[t.def] = can = ThingRequestGroup.ThingHolder.Includes(t.def); if (can && (gone || HoldsPawn(t))) held++; } catch (Exception e) { held++; Fail(e.ToString()); }
        }
        public static long heldAsked, heldMade; public static bool heldOff;
        public static void JudgeHeld(bool ok, string what) { asked[7]++; Judge(7, ok, what); if (!ok) heldOff = true; }

        // ---------------- who is whose enemy ----------------
        static void Relations()
        {
            relationsOld = false; new Span<byte>(R, 65536).Clear(); for (int i = 0; i < 256; i++) R[i] = R[i << 8] = 2; foreach (var a in factionNo) foreach (var b in factionNo) { if (a.Value > 255 || b.Value > 255) continue; byte v = 0; if (a.Key != b.Key) { var x = a.Key.RelationWith(b.Key, true); v = x == null ? (byte)2 : x.kind == FactionRelationKind.Hostile ? (byte)1 : (byte)0; } R[a.Value << 8 | b.Value] = v; }
        }
        static int place; sealed class Raw { public byte first; }
        // a pawn's number, straight from the pawn
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static int Num(Thing p) => Unsafe.As<byte, int>(ref Unsafe.Add(ref Unsafe.As<Raw>(p).first, place));
        static void Measure(Pawn p) { place = (int)Unsafe.ByteOffset(ref Unsafe.As<Raw>(p).first, ref Unsafe.As<int, byte>(ref number(p))); }
        static bool main => System.Environment.CurrentManagedThreadId == mainThread; static int mainThread; public static long quick, slow; static long tenth;
        // two pawns nothing special is up with: their factions decide
        static bool Enemies(Thing __0, Thing __1, ref bool __result)
        {
            if (!On || pass || __0 == null || __1 == null || __0.GetType() != typeof(Pawn) || __1.GetType() != typeof(Pawn)) return true; int a = Num(__0), b = Num(__1); if (a == 0 || b == 0 || ((B[a] | B[b]) & Special) != 0 || relationsOld && !Fresh()) return true;
            byte v = R[G[a] << 8 | G[b]]; if (v > 1) return true; __result = v == 1; if (CompareEnemy()) Again(8, __result, __0, __1, null); return false;
        }
        sealed class Known { public Faction f; public int no; } static volatile Known lastFaction = new Known();
        static bool EnemyOf(Thing __0, Faction __1, ref bool __result)
        {
            if (!On || pass || __0 == null || __1 == null || __0.GetType() != typeof(Pawn)) return true; int a = Num(__0); if (a == 0 || (B[a] & Special) != 0 || relationsOld && !Fresh()) return true;
            var l = lastFaction; if (!ReferenceEquals(l.f, __1)) { if (!main || !factionNo.TryGetValue(__1, out ushort no) || no > 255) return true; lastFaction = l = new Known { f = __1, no = no }; } int f = l.no;
            byte v = R[G[a] << 8 | f]; if (v > 1) return true; __result = v == 1; if (CompareEnemy()) Again(8, __result, __0, null, __1); return false;
        }
        static bool Fresh() { if (!main) return false; Relations(); return true; }
        static void Again(int k, bool said, Thing a, Thing b, Faction f) { asked[k]++; pass = true; try { bool real = b != null ? GenHostility.HostileTo(a, b) : GenHostility.HostileTo(a, f); Judge(k, real == said, $"{a} and {b}{f}: the game says {real}"); } finally { pass = false; } }
        // Anyone in these tiles who could be this pawn's enemy? 1: nobody is; 0: somebody is, or it can't be told here. Those whose faction doesn't
        // settle it are asked about one by one. (All positions lie in one row, four are looked at in one go.)
        public static int CalmIn(Pawn me, int x0, int z0, int x1, int z1)
        {
            if (!On || number == null || relationsOld) return 0; int n = number(me); if (n == 0 || !Mine(me, n)) return 0; int g = G[n], left = 48; bool plain = (B[n] & Special) == 0 && g != 0; var a = slots[n >> 16];
            // somebody who takes up more than one tile reaches into these tiles from further away, and somebody who isn't in the table can't be found in it: both are asked about one by one (a troll's enemy was missed, 29 December)
            if (a.bigs.Count > 0 && !CalmAmong(a.bigs, me, x0, z0, x1, z1, ref left)) return 0; if (Strangers(a, me.Map.listerThings.ThingsInGroup(ThingRequestGroup.Pawn)) is List<Pawn> odds && !CalmAmong(odds, me, x0, z0, x1, z1, ref left)) return 0;
            int s = a.Start, i = s + 1, end = s + a.end; x0 = Math.Max(x0, 0); z0 = Math.Max(z0, 0); var low = Vector128.Create((ushort)x0, (ushort)z0, (ushort)x0, (ushort)z0, (ushort)x0, (ushort)z0, (ushort)x0, (ushort)z0); ushort w = (ushort)Math.Max(0, x1 - x0), h = (ushort)Math.Max(0, z1 - z0); var most = Vector128.Create(w, h, w, h, w, h, w, h);
            for (; i <= end; i += 4)
            {
                var v = Vector128.Load((ushort*)(P + i)) - low; uint m = Vector128.Equals(Vector128.Equals(Vector128.Min(v, most), v).AsInt32(), Vector128<int>.AllBitsSet).ExtractMostSignificantBits();
                while (m != 0) { int k = i + System.Numerics.BitOperations.TrailingZeroCount(m); m &= m - 1; if (k > end || k == n || (A[k] & Here) == 0) continue; if (plain && (B[k] & Special) == 0 && G[k] != 0 && R[g << 8 | G[k]] == 0) continue; var t = a.who[k - s]; if (t == null || !t.Spawned) continue; if (--left < 0 || GenHostility.HostileTo(t, me)) return 0; }
            }
            return 1;
        }
        static bool CalmAmong(List<Pawn> l, Pawn me, int x0, int z0, int x1, int z1, ref int left)
        {
            for (int i = 0; i < l.Count; i++) { var p = l[i]; if (ReferenceEquals(p, me) || !p.Spawned) continue; var c = p.Position; int r = Math.Max(p.def.size.x, p.def.size.z); if (c.x + r < x0 || c.x - r > x1 || c.z + r < z0 || c.z - r > z1) continue; if (--left < 0 || GenHostility.HostileTo(p, me)) return false; }
            return true;
        }
        internal static string Seen(Thing t) { if (t is not Pawn p) return "not a pawn"; int n = number == null ? 0 : number(p); bool mine = n != 0 && Mine(p, n); return $"in the table {mine}{(mine ? $", here {(A[n] & Here) != 0}, special {(B[n] & Special) != 0}, noted at {(ushort)P[n]}, {P[n] >> 16}, faction's number {G[n]}" : "")}"; }
        // Is there an active threat among the plain enemies of this pawn's faction? Yes is an answer; no only means that the others have to be looked at.
        public static bool PlainThreat(Pawn me)
        {
            if (!On || !(me.Map?.mapPawns is MapPawns m) || !(Find(m) is Area a)) return false; int n = Num(me); if (n == 0 || (B[n] & Special) != 0 || relationsOld && !Fresh()) return false; int g = G[n], stamp = moves + life + specials + relations; if (a.calmAt[g] == stamp) return false;
            int s = a.Start, end = a.end; bool any = false; for (int i = s + 1; i <= s + end; i++) if ((A[i] & (Here | Down)) == Here && (B[i] & Special) == 0 && R[g << 8 | G[i]] == 1) { any = true; if (GenHostility.IsActiveThreatToPlayer(a.who[i - s], false)) return true; }
            if (!any) a.calmAt[g] = stamp; return false;
        }

        // ---------------- looking at many places at once ----------------
        static int odd; static bool Big(Pawn p) => p.def.size.x != 1 || p.def.size.z != 1;
        // The targets one side can choose from: the numbers of the pawns among them, in the order the game keeps them in. The list is made anew when somebody
        // comes or goes; where they all are stands in the table, and eight of those places are measured in one go.
        sealed class Targets { public HashSet<IAttackTarget> of; public int version, count, free, moved, n; public int[] no = new int[64]; public IAttackTarget[] who = new IAttackTarget[64]; }
        static readonly Targets[] sides = new Targets[64]; static int side; static IAttackTarget[] near = new IAttackTarget[64]; public static long rangeAsked, rangeMade;
        static readonly AccessTools.FieldRef<HashSet<IAttackTarget>, int> setVersion = AccessTools.FieldRefAccess<HashSet<IAttackTarget>, int>("_version"), setCount = AccessTools.FieldRefAccess<HashSet<IAttackTarget>, int>("_count"), setFree = AccessTools.FieldRefAccess<HashSet<IAttackTarget>, int>("_freeCount");
        static Targets Of(HashSet<IAttackTarget> s)
        {
            Targets t = null; foreach (var x in sides) if (x != null && ReferenceEquals(x.of, s)) { t = x; break; } if (t == null) { t = sides[side] ??= new Targets(); side = (side + 1) % sides.Length; t.of = s; t.moved = -1; }
            int v = setVersion(s), c = setCount(s), f = setFree(s), m = moves + odd; if (t.moved == m && t.version == v && t.count == c && t.free == f) return t;      // (an addition changes the first, a removal the last)
            rangeMade++; if (t.no.Length < s.Count + 8) { t.no = new int[s.Count * 2 + 8]; t.who = new IAttackTarget[s.Count * 2 + 8]; } int i = 0; foreach (var x in s) { int n = x is Pawn p ? number(p) : 0; t.no[i] = n != 0 && Mine((Pawn)x, n) ? n : 0; t.who[i++] = x; }
            Array.Clear(t.no, i, 8); Array.Clear(t.who, i, t.who.Length - i); t.n = i; t.version = v; t.count = c; t.free = f; t.moved = m; return t;
        }
        // Those of them who are in range (or aren't in the table: they have to be looked at one by one), in the game's order; -1: can't be told here
        public static int InRange(HashSet<IAttackTarget> s, IntVec3 c, float farSquared, out IAttackTarget[] got)
        {
            got = near; if (!On || number == null || !main || !(farSquared >= 0f)) return -1; rangeAsked++; var t = Of(s); if (near.Length < t.n + 8) got = near = new IAttackTarget[t.no.Length]; int far = farSquared >= 2e9f ? int.MaxValue : (int)farSquared, h = 0, n = t.n; var who = t.who; int me = c.z << 16 | c.x & 0xffff;
            fixed (int* no = t.no)
            {
                if (Avx2.IsSupported)
                {
                    var at = Vector256.Create(me).AsInt16(); var most = Vector256.Create(far);
                    for (int i = 0; i < n; i += 8)
                    {
                        var k = Vector256.Load(no + i); var d = Avx2.GatherVector256(P, k, 4).AsInt16() - at; var sq = Avx2.MultiplyAddAdjacent(d, d);       // both differences squared and added, for eight at once
                        uint m = ~Vector256.GreaterThan(sq, most).ExtractMostSignificantBits() & 0xff | Vector256.Equals(k, Vector256<int>.Zero).ExtractMostSignificantBits();
                        while (m != 0) { int j = i + System.Numerics.BitOperations.TrailingZeroCount(m); m &= m - 1; if (j < n) near[h++] = who[j]; }
                    }
                }
                else for (int i = 0; i < n; i++) { int k = no[i]; if (k != 0) { int p = P[k], dx = (short)p - c.x, dz = (p >> 16) - c.z; if (dx * dx + dz * dz > far) continue; } near[h++] = who[i]; }
            }
            return h;
        }
        // Everybody whose place is on these tiles. -1: can't be told here: no table, too many, or somebody near who takes up more than one tile or isn't in the table (asleep until something wakes him).
        public static int Around(Map m, int x0, int z0, int x1, int z1, Pawn[] got, int upTo = 8000)
        {
            if (!On || number == null || !main || !(Find(m.mapPawns) is Area a) || a.end > upTo) return -1; var all = m.listerThings.ThingsInGroup(ThingRequestGroup.Pawn); if (a.bigs.Count > 0 && Close(a.bigs, x0, z0, x1, z1)) return -1;
            if (Strangers(a, all) is List<Pawn> odds && (odds.Count > 64 || Close(odds, x0, z0, x1, z1))) return -1;
            x0 = Math.Max(x0, 0); z0 = Math.Max(z0, 0); if (x1 < x0 || z1 < z0) return 0; int s = a.Start, end = s + a.end, h = 0; int low = z0 << 16 | x0, most = z1 - z0 << 16 | x1 - x0;
            if (!Vector256.IsHardwareAccelerated) { for (int i = s + 1; i <= end; i++) { int p = P[i]; if ((ushort)((ushort)p - x0) <= x1 - x0 && (ushort)((p >> 16) - z0) <= z1 - z0 && a.who[i - s] is Pawn w) { if (h == got.Length) return -1; got[h++] = w; } } return h; }
            var lo = Vector256.Create(low).AsUInt16(); var hi = Vector256.Create(most).AsUInt16();
            for (int i = s + 1; i <= end; i += 32)
            {
                Vector256<int> In(int at) { var v = Vector256.Load((ushort*)(P + at)) - lo; return Vector256.Equals(Vector256.Equals(Vector256.Min(v, hi), v).AsInt32(), Vector256<int>.AllBitsSet); }
                var q0 = In(i); var q1 = In(i + 8); var q2 = In(i + 16); var q3 = In(i + 24); if ((q0 | q1 | q2 | q3) == Vector256<int>.Zero) continue;
                uint b = q0.ExtractMostSignificantBits() | q1.ExtractMostSignificantBits() << 8 | q2.ExtractMostSignificantBits() << 16 | q3.ExtractMostSignificantBits() << 24;
                while (b != 0) { int k = i + System.Numerics.BitOperations.TrailingZeroCount(b); b &= b - 1; if (k > end || (A[k] & Here) == 0 || a.who[k - s] is not Pawn w) continue; if (h == got.Length) return -1; got[h++] = w; }
            }
            return h;
        }
        // those on the map who aren't in the table; null when there is nobody
        static List<Pawn> Strangers(Area a, List<Thing> all)
        {
            if (all.Count == a.end - a.holes) return null; if (a.strangersAt != moves + odd || a.strangersThere != all.Count) { a.strangers.Clear(); for (int i = 0; i < all.Count; i++) { var p = (Pawn)all[i]; int n = number(p); if (n == 0 || !Mine(p, n)) a.strangers.Add(p); } a.strangersAt = moves + odd; a.strangersThere = all.Count; }
            return a.strangers.Count == 0 ? null : a.strangers;
        }
        static void ForgetSides() { Array.Clear(sides); Array.Clear(near); }
        static bool Close(List<Pawn> l, int x0, int z0, int x1, int z1) { for (int i = 0; i < l.Count; i++) { var p = l[i]; var c = p.Position; int r = Math.Max(p.def.size.x, p.def.size.z); if (c.x + r >= x0 && c.x - r <= x1 && c.z + r >= z0 && c.z - r <= z1) return true; } return false; }

        // ---------------- going through all of them ----------------
        // how many have (first byte & mask) == want?
        public static int Count(Area a, byte mask, byte want)
        {
            byte* s = A + a.Start; int n = 0, end = a.end; var m = Vector256.Create(mask); var w = Vector256.Create(want);
            for (int i = 1; i <= end; i += 32) { uint bits = Vector256.Equals(Vector256.Load(s + i) & m, w).ExtractMostSignificantBits(); if (i + 32 > end + 1) bits &= (1u << (end + 1 - i)) - 1; n += System.Numerics.BitOperations.PopCount(bits); }
            return n;
        }
        // the k-th (from 0) of those, or null
        public static Pawn Pick(Area a, byte mask, byte want, int k)
        {
            byte* s = A + a.Start; int end = a.end; var m = Vector256.Create(mask); var w = Vector256.Create(want);
            for (int i = 1; i <= end; i += 32)
            {
                uint bits = Vector256.Equals(Vector256.Load(s + i) & m, w).ExtractMostSignificantBits(); if (i + 32 > end + 1) bits &= (1u << (end + 1 - i)) - 1; int c = System.Numerics.BitOperations.PopCount(bits); if (k >= c) { k -= c; continue; }
                while (k-- > 0) bits &= bits - 1; return a.who[i + System.Numerics.BitOperations.TrailingZeroCount(bits)];
            }
            return null;
        }
        // all of them, in the game's order
        public static void Fill(Area a, byte mask, byte want, List<Pawn> to)
        {
            byte* s = A + a.Start; int end = a.end; var m = Vector256.Create(mask); var w = Vector256.Create(want);
            for (int i = 1; i <= end; i += 32) { uint bits = Vector256.Equals(Vector256.Load(s + i) & m, w).ExtractMostSignificantBits(); if (i + 32 > end + 1) bits &= (1u << (end + 1 - i)) - 1; while (bits != 0) { to.Add(a.who[i + System.Numerics.BitOperations.TrailingZeroCount(bits)]); bits &= bits - 1; } }
        }
        // as Count, but only those of one faction, and with something asked of the second byte too
        public static int CountOf(Area a, Faction f, byte mask, byte want, byte mask2 = 0)
        {
            if (!factionNo.TryGetValue(f, out ushort no)) return 0; byte* s = A + a.Start, t = B + a.Start; ushort* g = F + a.Start; int n = 0, end = a.end; var m = Vector256.Create(mask); var w = Vector256.Create(want); var m2 = Vector256.Create(mask2); var fv = Vector256.Create(no);
            for (int i = 1; i <= end; i += 32)
            {
                uint bits = Vector256.Equals(Vector256.Load(s + i) & m, w).ExtractMostSignificantBits(); if (mask2 != 0) bits &= Vector256.Equals(Vector256.Load(t + i) & m2, m2).ExtractMostSignificantBits(); if (bits == 0) continue; if (i + 32 > end + 1) bits &= (1u << (end + 1 - i)) - 1;
                bits &= Vector256.Equals(Vector256.Load(g + i), fv).ExtractMostSignificantBits() | Vector256.Equals(Vector256.Load(g + i + 16), fv).ExtractMostSignificantBits() << 16; n += System.Numerics.BitOperations.PopCount(bits);
            }
            return n;
        }
        // one after the other, as simple as it gets
        public static int CountSimply(Area a, byte mask, byte want) { byte* s = A + a.Start; int n = 0; for (int i = 1, end = a.end; i <= end; i++) if ((s[i] & mask) == want) n++; return n; }

        // ---------------- the game's loops that use it ----------------
        static bool pass;      // the game's own way is asked for comparison
        public static readonly string[] loopNames = { "a baby to feed by itself", "a baby in an unsafe place", "hungry patients", "hungry babies (2 kinds of work)", "young people in a mood", "someone joyous around", "free people of a faction", "pawns inside something", "is he an enemy (1 of 4,096)", "people on the map" };
        public static readonly long[] asked = new long[10], same = new long[10], wrong = new long[10]; static string firstWrong = "";
        static bool Compare(int k) => (++asked[k] & 63) == 1 || Every; static bool CompareEnemy() { long t = ++tenth; return ((t & 4095) == 0 || Every && (t & 15) == 0) && main; }
        static void Judge(int k, bool ok, string what) { if (ok) same[k]++; else { wrong[k]++; if (firstWrong == "") firstWrong = loopNames[k] + ": " + what; if (Mode == 0) Differs(loopNames[k] + ": " + what); else if (wrong[k] <= 20) PawnTableLog.Line("another answer than the game's, " + loopNames[k] + ": " + what); } }
        // in play: the table stays off from here on, the game goes on in its own way
        static void Differs(string what) => Fail("it differed from the game, whose own way is used from here on (please tell the mod's author): " + what);

        static bool AutofeedBaby(Pawn __0, AutofeedMode __1, ref Pawn __result, ref Thing __2)
        {
            if (!On || pass || __1 == AutofeedMode.Never || __0?.MapHeld is not Map bm || BabyOn(bm)) return true; __result = null; __2 = null;
            if (Compare(0)) { pass = true; try { var b = ChildcareUtility.FindAutofeedBaby(__0, AutofeedMode.Urgent, out _); Judge(0, b == null, "the game found " + b); } finally { pass = false; } }
            return false;
        }
        static bool UnsafeBaby(Pawn __0, AutofeedMode __1, ref Pawn __result)
        {
            if (!On || pass || __0?.MapHeld is not Map bm || BabyOn(bm)) return true; __result = null;
            if (Compare(1)) { pass = true; try { var b = ChildcareUtility.FindUnsafeBaby(__0, __1); Judge(1, b == null, "the game found " + b); } finally { pass = false; } }
            return false;
        }
        static readonly List<Pawn> patients = new List<Pawn>(), nobody = new List<Pawn>();
        // Only who lies down can be a patient to feed (the work's own check says no to all others), so only they are asked if they are hungry.
        static bool Patients(Pawn __0, ref IEnumerable<Thing> __result)
        {
            if (!On || pass || !(__0?.Map?.mapPawns is MapPawns m) || !(Find(m) is Area a)) return true; var lying = a.lying; if (a.lyingAt != moves + lies) { a.lyingAt = moves + lies; lying.Clear(); Fill(a, Here | Lying, Here | Lying, lying); } patients.Clear(); for (int i = 0; i < lying.Count; i++) if (FeedPatientUtility.IsHungry(lying[i])) patients.Add(lying[i]); __result = patients;
            if (Compare(2)) { int k = 0; bool ok = true; string what = ""; foreach (var p in m.SpawnedHungryPawns) { if (k < patients.Count && ReferenceEquals(patients[k], p)) k++; else if (FeedPatientUtility.ShouldBeFed(p)) { ok = false; what = p + " is missing"; } } if (k != patients.Count) { ok = false; what = "too many or another order"; } Judge(2, ok, what); }
            return false;
        }
        static bool Babies(Pawn __0, ref IEnumerable<Thing> __result)
        {
            if (!On || pass || __0?.Map is not Map bm || BabyOn(bm)) return true; nobody.Clear(); __result = nobody;
            if (Compare(3)) { bool ok = true; foreach (var p in __0.Map.mapPawns.SpawnedHungryPawns) if (ChildcareUtility.CanSuckle(p, out _)) ok = false; Judge(3, ok, "a hungry baby"); }
            return false;
        }
        // everybody on the map who is a person, in the game's order; null: not known. The game walks through all pawns for that, 15,900 with the animals of a 7000 x 7000 map
        public static List<Pawn> PeopleOn(MapPawns m)
        {
            if (!On || pass || m == null || !main || !(Find(m) is Area a)) return null;
            if (Compare(9)) { int k = 0; bool ok = true; foreach (var p in m.AllPawnsSpawned) if (p.RaceProps.Humanlike && (k >= a.people.Count || !ReferenceEquals(a.people[k++], p))) ok = false; ok &= k == a.people.Count; Judge(9, ok, a.people.Count + " people"); if (!ok) { a.people.Clear(); foreach (var p in m.AllPawnsSpawned) if (p.RaceProps.Humanlike) a.people.Add(p); } }
            return a.people;
        }
        public static bool NobodyYoung(Map map)
        {
            if (!On || map == null || !(Find(map.mapPawns) is Area a)) return false; int stamp = moves + frees + youngs; if (a.youngAt != stamp) { if (CountOf(a, Faction.OfPlayer, Here | Free, Here | Free, Young) > 0) return false; a.youngAt = stamp; }
            if (Compare(4)) { bool ok = true; foreach (var p in map.mapPawns.FreeColonistsSpawned) if (p.RaceProps.Humanlike && !p.DevelopmentalStage.Adult()) ok = false; Judge(4, ok, "someone young"); }
            return true;
        }
        static bool JoyousAround(Pawn __0, ref ThoughtState __result)
        {
            if (!On || pass || !(__0?.MapHeld?.mapPawns is MapPawns m) || !(Find(m) is Area a)) return true; if (a.joyAt != moves + joys) { if (Count(a, Here | Joyous, Here | Joyous) > 0) return true; a.joyAt = moves + joys; } __result = ThoughtState.Inactive;
            if (Compare(5)) { bool ok = true; foreach (var p in m.FreeColonistsSpawned) if (p.story.traits.HasTrait(TraitDefOf.Joyous)) ok = false; Judge(5, ok, "someone joyous"); }
            return false;
        }
        static readonly AccessTools.FieldRef<MapPawns, object> freeResult = AccessTools.FieldRefAccess<MapPawns, object>("freeHumanlikesSpawnedOfFactionResult"); static Func<object, Faction, List<Pawn>> listOf; static long freeMade;
        // everyone of the faction is free: the list as it is
        static bool FreePeople(MapPawns __instance, Faction __0, ref List<Pawn> __result)
        {
            if (!On || pass || __0 == null || !(Find(__instance) is Area a) || !factionNo.TryGetValue(__0, out ushort no) || no > 255) return true; var r = a.free[no]; int stamp = moves + frees;
            if (r == null || a.freeAt[no] != stamp || r.Count != a.freeCount[no])
            {
                var l = __instance.SpawnedPawnsInFaction(__0); r = listOf(freeResult(__instance), __0); r.Clear(); if (l.Count > 0) { if (CountOf(a, __0, Here | Free, Here | Free) == l.Count) r.AddRange(l); else for (int i = 0; i < l.Count; i++) { int n = Num(l[i]); if (n == 0) return true; if ((A[n] & Free) != 0) r.Add(l[i]); } }
                a.free[no] = r; a.freeAt[no] = stamp; a.freeCount[no] = r.Count; freeMade++;
            }
            __result = r;
            if (Compare(6)) { var mine = r.ToArray(); pass = true; try { var real = __instance.FreeHumanlikesSpawnedOfFaction(__0); Judge(6, real.Count == mine.Length && !mine.Where((p, i) => !ReferenceEquals(p, real[i])).Any(), $"{mine.Length} against {real.Count}"); } finally { pass = false; } }
            return false;
        }

        // ---------------- single questions, in the game's own code ----------------
        // Only in methods that are too long to be copied into others by the runtime (over 100 bytes), so nothing loses that.
        static readonly Dictionary<MethodInfo, byte> questions = new Dictionary<MethodInfo, byte>(); static int replaced;
        static IEnumerable<CodeInstruction> Ask(IEnumerable<CodeInstruction> code, ILGenerator gen)
        {
            LocalBuilder n = null; CodeInstruction was = null;
            foreach (var c in code)
            {
                if (c.opcode != OpCodes.Call && c.opcode != OpCodes.Callvirt || !(c.operand is MethodInfo m) || !questions.TryGetValue(m, out byte bit) || c.blocks.Count > 0 || was != null && was.opcode == OpCodes.Constrained) { yield return c; was = c; continue; }
                n ??= gen.DeclareLocal(typeof(int)); var slow = gen.DefineLabel(); var done = gen.DefineLabel(); CodeInstruction I(OpCode o, object x = null) => new CodeInstruction(o, x); var d = I(OpCodes.Dup); d.labels.AddRange(c.labels); yield return d;
                yield return I(OpCodes.Ldfld, numberField); yield return I(OpCodes.Stloc, n); yield return I(OpCodes.Ldloc, n); yield return I(OpCodes.Brfalse, slow); yield return I(OpCodes.Pop); yield return I(OpCodes.Ldc_I8, at); yield return I(OpCodes.Conv_I); yield return I(OpCodes.Ldloc, n); yield return I(OpCodes.Conv_I); yield return I(OpCodes.Add); yield return I(OpCodes.Ldind_U1); yield return I(OpCodes.Ldc_I4, (int)bit); yield return I(OpCodes.And); yield return I(OpCodes.Ldc_I4_0); yield return I(OpCodes.Cgt_Un); yield return I(OpCodes.Br, done);
                var s = I(c.opcode, m); s.labels.Add(slow); yield return s; var e = I(OpCodes.Nop); e.labels.Add(done); yield return e; replaced++; was = c;
            }
        }

        // ---------------- putting it in ----------------
        public const string Id = "wevegone.toplaid.pawnstates";
        static void Fail(string what) { if (Problem != "") return; Problem = what; if (Mode == 0) Log.Warning("[Gone to Plaid] The table of pawn states is off until the game is started again: " + what); PawnTableLog.Line("THE STATES FAILED, the game goes on without them: " + what); End(); }
        static bool Number() { if (numberField == null) { Problem = how == "" ? "no field for the number" : how; return false; } if (number != null) return true; var d = new DynamicMethod("number", typeof(int).MakeByRefType(), new[] { typeof(Pawn) }, typeof(PawnStates).Module, true); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Ldflda, numberField); g.Emit(OpCodes.Ret); number = (NumberOf)d.CreateDelegate(typeof(NumberOf)); return true; }
        internal static IEnumerable<FieldInfo> Watched => watched.Select(w => AccessTools.Field(w.t, w.f)).Where(f => f != null);
        public static void Install()
        {
            if (Installed) return; Installed = true; PawnTableLog.Line("a number for each pawn: " + how); if (!Number()) { PawnTableLog.Line("the states can't be used: " + Problem); return; }
            var sw = Stopwatch.StartNew(); var h = new Harmony(Id); HarmonyMethod H(string n) => new HarmonyMethod(typeof(PawnStates), n); watch = new HashSet<FieldInfo>(Watched); int writers = 0, bad = 0; PawnTableLog.Quiet = true;
            foreach (var m in CodeScan.Writers(watch)) try { h.Patch(m, transpiler: H(nameof(AfterWrite))); writers++; } catch (Exception e) { bad++; PawnTableLog.Line("a writer can't be changed: " + PawnWatch.Name(m) + ": " + (e.InnerException ?? e).Message.Split('\n')[0]); }
            h.Patch(AccessTools.Method(typeof(MapPawns), nameof(MapPawns.RegisterPawn)), postfix: H(nameof(Registered))); h.Patch(AccessTools.Method(typeof(MapPawns), nameof(MapPawns.DeRegisterPawn)), prefix: new HarmonyMethod(typeof(PawnStates), nameof(Unregistered)) { priority = Priority.First });
            foreach (var n in new[] { "GainTrait", "RemoveTrait" }) h.Patch(AccessTools.Method(typeof(TraitSet), n), postfix: H(nameof(TraitsChanged)));
            foreach (var m in AccessTools.GetDeclaredMethods(typeof(Faction)).Where(x => x.Name == "SetRelation" || x.Name == "SetRelationDirect" || x.Name == "TryMakeInitialRelationsWith" || x.Name == "RemoveAllRelations")) h.Patch(m, postfix: H(nameof(RelationsChanged)));
            foreach (var m in AccessTools.GetDeclaredMethods(typeof(Pawn_HealthTracker)).Where(x => x.Name == "AddHediff" && x.GetParameters()[0].ParameterType == typeof(Hediff))) h.Patch(m, postfix: H(nameof(HediffAdded)));
            foreach (var n in new[] { "NotifyAdded", "NotifyRemoved" }) h.Patch(AccessTools.Method(typeof(ThingOwner), n), postfix: H(nameof(InOrOut)));
            h.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.SpawnSetup)), postfix: H(nameof(ToOrFromMap))); h.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.DeSpawn)), prefix: H(nameof(ToOrFromMap)));
            foreach (var n in new[] { "AddShip", "RemoveShip" }) h.Patch(AccessTools.Method(typeof(PassingShipManager), n), postfix: H(nameof(HoldersChanged)));
            h.Patch(AccessTools.Method(typeof(GenHostility), nameof(GenHostility.HostileTo), new[] { typeof(Thing), typeof(Thing) }), prefix: H(nameof(Enemies))); h.Patch(AccessTools.Method(typeof(GenHostility), nameof(GenHostility.HostileTo), new[] { typeof(Thing), typeof(Faction) }), prefix: H(nameof(EnemyOf)));
            h.Patch(AccessTools.Method(typeof(ChildcareUtility), nameof(ChildcareUtility.FindAutofeedBaby)), prefix: H(nameof(AutofeedBaby))); h.Patch(AccessTools.Method(typeof(ChildcareUtility), nameof(ChildcareUtility.FindUnsafeBaby)), prefix: H(nameof(UnsafeBaby)));
            h.Patch(AccessTools.DeclaredMethod(typeof(WorkGiver_FeedPatient), "PotentialWorkThingsGlobal"), prefix: H(nameof(Patients))); foreach (var t in new[] { typeof(WorkGiver_FeedBabyManually), typeof(WorkGiver_Breastfeed) }) h.Patch(AccessTools.DeclaredMethod(t, "PotentialWorkThingsGlobal"), prefix: H(nameof(Babies)));
            h.Patch(AccessTools.DeclaredMethod(typeof(ThoughtWorker_JoyousPresence), "CurrentStateInternal"), prefix: H(nameof(JoyousAround))); h.Patch(AccessTools.Method(typeof(ThoughtWorker_YoungstersMoodBase), "ChildrenWithMoodInColony"), prefix: new HarmonyMethod(typeof(PawnStates), nameof(Youngsters)) { priority = Priority.First });
            var ft = AccessTools.Field(typeof(MapPawns), "freeHumanlikesSpawnedOfFactionResult").FieldType; var gl = AccessTools.Method(ft, "GetPawnList"); listOf = (o, f) => (List<Pawn>)gl.Invoke(o, new object[] { f }); { var d = new DynamicMethod("list of", typeof(List<Pawn>), new[] { typeof(object), typeof(Faction) }, typeof(PawnStates).Module, true); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Ldarg_1); g.Emit(OpCodes.Callvirt, gl); g.Emit(OpCodes.Ret); listOf = (Func<object, Faction, List<Pawn>>)d.CreateDelegate(typeof(Func<object, Faction, List<Pawn>>)); }
            h.Patch(AccessTools.Method(typeof(MapPawns), nameof(MapPawns.FreeHumanlikesSpawnedOfFaction)), prefix: H(nameof(FreePeople)));
            PawnTableLog.Quiet = false; PawnTableLog.Line($"the states: {writers} places that write one tell the table, {bad} can't; {sw.Elapsed.TotalSeconds:0.0} s"); if (bad > 0) Problem = bad + " writers can't be changed";
            said = $"{writers} places that write a state tell the table, put in in {sw.Elapsed.TotalMilliseconds:0} ms (reading through {CodeScan.methods:N0} methods to find them: {CodeScan.ms:0} ms)";
        }
        static string said = "";
        public static string Summary() => numberField == null ? "off: " + how : Problem != "" ? "off: " + Problem : !Installed ? "not used" : (On ? "on" : "ready") + ", " + said + (On ? $"; {areas.Sum(a => a.end - a.holes):N0} pawns on {areas.Count} maps, {checks:N0} full checks without a difference" : "");
        // taken out again (only at the main menu, with no game)
        public static void Uninstall() { End(); if (!Installed) return; new Harmony(Id).UnpatchAll(Id); Installed = false; }
        static bool Youngsters(Pawn __0, ref int __result) { if (!On || pass || __0 == null || !__0.Spawned || !NobodyYoung(__0.Map)) return true; __result = 0; return false; }
        public static void InstallGetters(Action<string> say)
        {
            if (Getters || !Installed || numberField == null) return; Getters = true; var sw = Stopwatch.StartNew(); var h = new Harmony(Id + ".single"); int n = 0, bad = 0; PawnTableLog.Quiet = true;
            foreach (var (name, bit) in new[] { ("Dead", Dead), ("Downed", Down), ("Drafted", Draft), ("InMentalState", Mental) }) questions[AccessTools.PropertyGetter(typeof(Pawn), name)] = bit;
            foreach (var m in PawnWatch.MethodsOf(typeof(Pawn).Assembly))
            {
                byte[] il = null; try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { } if (il == null || il.Length <= 100 || m.IsConstructor || m.ContainsGenericParameters || m.DeclaringType.ContainsGenericParameters) continue; bool hit = false;
                foreach (var (op, tok) in PawnWatch.Tokens(il)) if (op == OpCodes.Call || op == OpCodes.Callvirt) { try { if (m.Module.ResolveMember(tok) is MethodInfo x && questions.ContainsKey(x)) { hit = true; break; } } catch { } }
                if (hit) { if (n % 50 == 0) say?.Invoke($"single questions, {n} methods"); try { h.Patch(m, transpiler: new HarmonyMethod(typeof(PawnStates), nameof(Ask)) { priority = Priority.Last }); n++; } catch (Exception e) { bad++; PawnTableLog.Line("not changed: " + PawnWatch.Name(m) + ": " + (e.InnerException ?? e).Message.Split('\n')[0]); } }
            }
            PawnTableLog.Quiet = false; PawnTableLog.Line($"single questions: {replaced:N0} places in {n:N0} methods ask the table, {bad} not changed; {sw.Elapsed.TotalSeconds:0.0} s");
        }

        // ---------------- start and end ----------------
        public static void Begin()
        {
            End(); if (!Installed || Problem != "" || number == null) return; added = removed = refreshed = closings = checks = checkWrong = tenth = 0; checkFirst = firstWrong = ""; Array.Clear(asked); Array.Clear(same); Array.Clear(wrong); factionNo.Clear(); if (Current.Game == null) return; var sw = Stopwatch.StartNew();
            mainThread = System.Environment.CurrentManagedThreadId; run++; held++; relationsOld = true; babies.Clear(); heldOff = false; heldAsked = heldMade = quick = slow = freeMade = 0; lastFaction = new Known(); var someone = Verse.Find.Maps.SelectMany(m => m.mapPawns.AllPawnsSpawned).FirstOrDefault(); if (someone == null) return; Measure(someone); number(someone) = 77; if (Num(someone) != 77) { number(someone) = 0; Fail("a pawn's number isn't where it should be"); return; } number(someone) = 0;
            On = true; maps = mapsLeft = 0; foreach (var m in Verse.Find.Maps) { var a = AreaOf(m.mapPawns); if (a == null) return; foreach (var p in m.mapPawns.AllPawnsSpawned) Add(a, p); foreach (var p in m.mapPawns.AllPawns) if (p.RaceProps.Humanlike && p.DevelopmentalStage.Baby()) babies.Add(p); }
            if (Verse.Find.WorldPawns != null) foreach (var p in Verse.Find.WorldPawns.AllPawnsAlive) if (IsBaby(p)) babies.Add(p); Relations(); begun = Numbers();
            PawnTableLog.Line($"{areas.Sum(a => a.end):N0} pawns numbered on {areas.Count} maps in {sw.Elapsed.TotalMilliseconds:0.0} ms; {babies.Count} babies in the game; {factionNo.Count} factions; special: {areas.Sum(a => Enumerable.Range(1, a.end).Count(i => (B[a.Start + i] & Special) != 0)):N0}");
        }
        static int[] begun = new int[11]; static int[] Numbers() => new[] { moves, life, drafts, minds, frees, lies, joys, youngs, specials, relations, held };
        public static void End()
        {
            On = false; foreach (var a in areas) Empty(a); Array.Clear(slots); lastFaction = new Known(); babies.Clear(); patients.Clear(); factionNo.Clear();
            areas.Clear(); last = null; ForgetSides();
        }

        // is the table what the game says? order and every state
        public static long checks, checkWrong; static string checkFirst = "";
        public static void Check()
        {
            if (!On) return; if (!relationsOld) foreach (var x in factionNo.ToArray()) foreach (var y in factionNo) if (x.Key != y.Key && x.Value < 256 && y.Value < 256) { var rel = x.Key.RelationWith(y.Key, true); int v = rel == null ? 2 : rel.kind == FactionRelationKind.Hostile ? 1 : 0; if (R[x.Value << 8 | y.Value] != v) { Bad($"{x.Key} and {y.Key}: table {R[x.Value << 8 | y.Value]}, game {v}"); relationsOld = true; } }
            foreach (var a in areas.ToArray()) { checks++; var l = a.owner.AllPawnsSpawned; int k = 0; for (int i = 1; i <= a.end && On; i++) { var p = a.who[i]; if (p == null) { if (A[a.Start + i] != 0) Bad("a gap isn't empty"); continue; } if (k >= l.Count || !ReferenceEquals(l[k], p)) { Bad($"order: place {k} is {p}, the game has {(k < l.Count ? l[k] : null)}"); return; } k++; One(p); } if (!On) return; if (k != l.Count) Bad($"{k} pawns, the game has {l.Count}"); }
        }
        internal static void One(Pawn p) { int n = number(p); if (n == 0) { Bad(p + " has no number"); return; } byte s = StateOf(p), t = SecondOf(p), g = GroupOf(p); if (A[n] != s || (B[n] & ~Special) != (t & ~Special) || (t & Special & ~B[n]) != 0 || G[n] != g) { Bad($"{p}: table {A[n]:x2} {B[n]:x2} {G[n]}, game {s:x2} {t:x2} {g}"); Write(p, n); } }
        static void Bad(string w) { checkWrong++; if (Mode == 0) { Differs(w); return; } if (checkFirst == "") { checkFirst = w; PawnTableLog.Line("the table differs: " + w); } }
        public static string Report()
        {
            var sb = new StringBuilder("      THE STATES OF ALL PAWNS IN ONE ROW" + (Problem == "" ? "" : "; PROBLEM: " + Problem) + "\n"); sb.AppendLine($"        {areas.Sum(a => a.end):N0} numbers in use ({areas.Sum(a => a.holes)} empty), came {added:N0}, went {removed:N0}, gaps closed {closings} times, a state written {refreshed:N0} times; babies known {babies.Count}");
            sb.AppendLine($"        compared with the game (order and every state): {checks} times all pawns, {checkWrong} differences{(checkFirst == "" ? "" : " (first: " + checkFirst + ")")}");
            for (int i = 0; i < loopNames.Length; i++) if (asked[i] > 0) sb.AppendLine($"        {loopNames[i],-34} asked {asked[i],9:N0} times, compared {same[i] + wrong[i]:N0}, wrong {wrong[i]}"); if (firstWrong != "") sb.AppendLine("        first wrong: " + firstWrong);
            { var n = Numbers(); var names = new[] { "came or went", "down or dead", "drafted", "mental states", "free or not", "lying", "joyous", "grown up", "special or faction", "relations of factions", "pawns inside something" }; sb.AppendLine("        how often something changed: " + string.Join(", ", names.Select((x, i) => $"{x} {n[i] - begun[i]:N0}"))); sb.AppendLine($"        enemy or not: answered by the table about {tenth:N0} times; pawns inside something asked {heldAsked:N0} times, looked for {heldMade:N0} times; list of free people made {freeMade:N0} times for {asked[6]:N0} questions"); }
            sb.Append(enemyTimes); if (maps > 1) sb.AppendLine($"        maps seen {maps}, gone again {mapsLeft}"); return sb.ToString();
        }

        // ---------------- how long one walk through all pawns takes ----------------
        [MethodImpl(MethodImplOptions.NoInlining)] static int GDown(List<Pawn> l) { int n = 0; for (int i = 0; i < l.Count; i++) if (l[i].Downed) n++; return n; }
        [MethodImpl(MethodImplOptions.NoInlining)] static int GMental(List<Pawn> l) { int n = 0; for (int i = 0; i < l.Count; i++) if (l[i].InMentalState) n++; return n; }
        [MethodImpl(MethodImplOptions.NoInlining)] static int GDraft(List<Pawn> l) { int n = 0; for (int i = 0; i < l.Count; i++) if (l[i].Drafted) n++; return n; }
        [MethodImpl(MethodImplOptions.NoInlining)] static int GThree(List<Pawn> l) { int n = 0; for (int i = 0; i < l.Count; i++) { var p = l[i]; if (!p.Dead && !p.Downed && !p.Drafted && !p.InMentalState) n++; } return n; }
        [MethodImpl(MethodImplOptions.NoInlining)] static int GFree(List<Pawn> l) { int n = 0; for (int i = 0; i < l.Count; i++) { var p = l[i]; if (!(ModsConfig.AnomalyActive && p.IsSubhuman) && p.HostFaction == null && p.RaceProps.Humanlike) n++; } return n; }
        [MethodImpl(MethodImplOptions.NoInlining)] static int GRandom(List<Pawn> l, int r) { int n = GDown(l); if (n == 0) return 0; r %= n; for (int i = 0; i < l.Count; i++) if (l[i].Downed && r-- == 0) return l[i].thingIDNumber; return 0; }
        static long sink; static readonly List<(string label, List<(string q, double game, double simple, double wide, double gameCold, double wideCold)> r)> walks = new List<(string, List<(string, double, double, double, double, double)>)>();
        public static void ForgetWalks() => walks.Clear();
        public static void Walk(Map map, string label) { try { WalkNow(map, label); } catch (Exception e) { PawnTableLog.Line("the walks failed: " + e); } }
        static void WalkNow(Map map, string label)
        {
            if (!On || !(Find(map.mapPawns) is Area a)) return; var l = map.mapPawns.AllPawnsSpawned.ToList(); var r = new List<(string, double, double, double, double, double)>();
            void Ask(string q, Func<int> game, Func<int> simple, Func<int> wide)
            {
                if (game() != wide() || simple != null && simple() != wide()) PawnTableLog.Line("a walk gives another answer: " + q + $" {game()} {wide()}");
                double Hot(Func<int> f) { if (f == null) return 0; for (int w = 0; w < 4; w++) { for (int k = 0; k < 60; k++) sink += f(); System.Threading.Thread.Sleep(w == 0 ? 300 : 120); } double b = 1e18; for (int k = 0; k < 60; k++) { long t = Stopwatch.GetTimestamp(); for (int i = 0; i < 40; i++) sink += f(); b = Math.Min(b, (Stopwatch.GetTimestamp() - t) * 1e6 / Stopwatch.Frequency / 40); } return b; }
                double Cold(Func<int> f) { var x = new List<double>(); for (int k = 0; k < 15; k++) { PawnAccess.EmptyCaches(); long t = Stopwatch.GetTimestamp(); sink += f(); x.Add((Stopwatch.GetTimestamp() - t) * 1e6 / Stopwatch.Frequency); } x.Sort(); return x[7]; }
                r.Add((q, Hot(game), Hot(simple), Hot(wide), Cold(game), Cold(wide)));
            }
            const byte H = Here; Ask("how many are down", () => GDown(l), () => CountSimply(a, H | Down, H | Down), () => Count(a, H | Down, H | Down)); Ask("in a mental state", () => GMental(l), () => CountSimply(a, H | Mental, H | Mental), () => Count(a, H | Mental, H | Mental)); Ask("drafted", () => GDraft(l), () => CountSimply(a, H | Draft, H | Draft), () => Count(a, H | Draft, H | Draft));
            Ask("alive, up, not drafted, calm", () => GThree(l), () => CountSimply(a, H | Down | Draft | Mental | Dead, H), () => Count(a, H | Down | Draft | Mental | Dead, H)); Ask("free people", () => GFree(l), () => CountSimply(a, H | Free, H | Free), () => Count(a, H | Free, H | Free));
            Ask("one who is down, at random", () => GRandom(l, 12345), null, () => { int n = Count(a, H | Down, H | Down); return n == 0 ? 0 : Pick(a, H | Down, H | Down, 12345 % n).thingIDNumber; }); walks.Add((label + $" ({l.Count} pawns)", r));
        }
        public static string enemyTimes = "";
        public static void EnemyWalk(Map map)
        {
            try
            {
                enemyTimes = ""; if (!On) return; var l = map.mapPawns.AllPawnsSpawned; var me = l.Where(p => p.IsColonist).Take(40).ToArray(); var all = l.ToArray(); if (me.Length == 0) return; int n = 0, ask = me.Length * all.Length;
                int Q() { int c = 0; foreach (var a in me) foreach (var b in all) if (GenHostility.HostileTo(a, b)) c++; return c; }
                double T() { double b = 1e18; for (int k = 0; k < 30; k++) { long t = Stopwatch.GetTimestamp(); n = Q(); b = Math.Min(b, (Stopwatch.GetTimestamp() - t) * 1e9 / Stopwatch.Frequency / ask); if (k == 10) System.Threading.Thread.Sleep(200); } return b; }
                double mine = T(); int m1 = n; pass = true; double game; int m2; try { game = T(); m2 = n; } finally { pass = false; } int special = 0; foreach (var a in me) foreach (var b in all) if (((B[Num(a)] | B[Num(b)]) & Special) != 0) special++;
                enemyTimes = $"        is he an enemy, {me.Length} colonists asked about all {all.Length:N0} pawns: the game {game:0.0} ns each, with the table {mine:0.0} ns ({special * 100.0 / ask:0}% have to be asked of the game); enemies found {m2:N0} and {m1:N0}{(m1 == m2 ? "" : " DIFFERENT")}\n";
            }
            catch (Exception e) { pass = false; PawnTableLog.Line("asking for enemies: " + e); }
        }
        public static string WalkReport()
        {
            if (walks.Count == 0) return ""; var sb = new StringBuilder("      ONE WALK THROUGH ALL PAWNS, in millionths of a second\n"); foreach (var (label, r) in walks) { sb.AppendLine("        " + label); sb.AppendLine("                                          the game   one by one   32 at once | nothing at hand: the game   32 at once"); foreach (var x in r) sb.AppendLine($"          {x.q,-30}{x.game,10:0.000}{x.simple,13:0.000}{x.wide,13:0.000} |{x.gameCold,26:0.00}{x.wideCold,13:0.00}"); }
            return sb.ToString() + (sink == 1 ? " " : "");
        }
    }

    // the field for the number, added to the game's pawn by the engine (a class of its own: it runs before all else)
    public static class PawnNumber
    {
        public static FieldInfo field; public static string how = "";
        // To be called before anything has been compiled that knows how a pawn is laid out (the mod's first moment, before its settings
        // are read: so the settings file is looked into as it lies there). Not when the table is switched off, except for a test.
        public static void AddFieldIfAsked(string settingsFile)
        {
            try
            {
                string q = Path.Combine(GenFilePaths.SaveDataFolderPath, "WeveGoneToPlaid", "BenchmarkQueue.txt"); bool test = File.Exists(q) && File.ReadAllText(q).Contains("pawn "); if (!test && File.Exists(settingsFile) && File.ReadAllText(settingsFile).Contains("<speedPawnStates>False</speedPawnStates>")) { how = "switched off in the settings"; return; }
                var core = typeof(object).Assembly; var inj = core.GetType("WaylithClr.FieldInjection"); var bt = core.GetType("WaylithClr.FieldInjectionBatch");
                if (inj == null || bt == null || !(bool)inj.GetProperty("IsSupported").GetValue(null)) { how = "the engine can't add fields here"; return; }
                var b = Activator.CreateInstance(bt); var f = bt.GetMethod("AddField").Invoke(b, new object[] { typeof(Pawn), "plaid_number", typeof(int), FieldAttributes.Public }); object res = null; int tries = 0; bt.GetMethod("Commit").Invoke(b, null);
                for (; tries < 50; tries++) { res = inj.GetMethod("ApplyPending").Invoke(null, null); string st = bt.GetProperty("Status").GetValue(b).ToString(); if (st == "Applied") break; if (st == "Failed") throw new Exception("" + bt.GetProperty("Error").GetValue(b)); System.Threading.Thread.Sleep(20); }
                field = (FieldInfo)f.GetType().GetProperty("Field").GetValue(f); int C(string n) => ((System.Collections.ICollection)res.GetType().GetProperty(n).GetValue(res)).Count;
                how = field == null ? $"the engine didn't add the field ({bt.GetProperty("LastRefusal").GetValue(b)}: {bt.GetProperty("PendingReason").GetValue(b)})" : $"field added at try {tries + 1}; {C("RejittedMethods")} methods made anew, {C("StaleDynamicMethods")} made code pieces out of date, {res.GetType().GetProperty("MigratedInstances").GetValue(res)} pawns moved over";
            }
            catch (Exception e) { field = null; how = "adding the field failed: " + (e.InnerException ?? e).Message; }
            if (field == null) Log.Warning("[Gone to Plaid] No number for each pawn, so the table of pawn states stays off: " + how); else Log.Message("[Gone to Plaid] A number for each pawn: " + how);
        }
    }
}
