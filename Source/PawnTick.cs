using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace GoneToPlaid
{
    // One pawn's tick. The game asks 15 to 20 parts of every pawn, every tick, whether they have something to do: is it flying, is it on a rope, does it wear off, has
    // it an ability, a gene, an effect... Nearly always nothing has. Each question opens another object somewhere in memory: a quarter of a tick with 1,300 pawns.
    // Here the same steps are done in the same order, but a part that was seen to have nothing to do is marked (one bit a part, by the pawn's number) and passed by.
    // Everything that can give it something to do takes the mark away first. Every 60 ticks every part of a pawn is asked in the game's way again; if one is found
    // with something to do without its mark having been taken away, that kind of part is asked every tick again for the rest of the session.
    // Asking whether the pawn's job should stop is done here too (JobChecks below).
    // If another mod changes one of the steps, that step is done the game's way; if one rewrites the pawn's tick itself, all of it is.
    public static class PawnTick
    {
        public const byte Fight = 1, Odds = 2, Weapon = 4, Ability = 8, NoHediff = 16, NoEffect = 32, Calm = 64, Still = 128; const int Kinds = 8; static readonly string[] names = { "attacks and stance", "ropes, flight, unloading, attachments", "weapon", "abilities", "no health conditions", "no effects", "no enemies close by", "standing" };
        sealed class Rec { public Pawn pawn; public int hash; public List<ThingComp> comps; public int count; public ThingComp[] live = Array.Empty<ThingComp>(); public int n; public CompHoldingPlatformTarget hold; public bool holdPlain; public CompAttachBase attach; public bool sounds; public readonly JobChecks.Kept checks = new JobChecks.Kept(); }
        static int[] at = new int[1 << 16]; static Rec[] recs = new Rec[1024]; static int used = 1; static readonly Stack<int> free = new Stack<int>();
        static Game game; static int tick = -1, checkedAt = -100000, sweptAt; static bool on; static byte off; static readonly string[] offWhy = new string[Kinds];
        static bool holdPatched, stops, gameTick, gameComps, gameDriver, gameHealth, gameEffects, gameHidden, gameWorld, gameJobs, gameGenes, gameRain, geneTicks; static byte gameParts;
        public static bool Every;       // the benchmark: every mark of every pawn is checked every tick
        public static long pawns, passed, asked, late, checkedMarks; public static string Problem = "";

        static MethodInfo M(Type t, string n) => AccessTools.Method(t, n); static bool Others(Type t, params string[] n) => n.Any(x => Optimizations.OthersPatch(M(t, x))); static bool Tick(Type t, string n) => Optimizations.OthersPatch(M(t, n), ModCompat.For.Ticks);
        static void Look()
        {
            gameTick = false; var info = Harmony.GetPatchInfo(M(typeof(Pawn), "Tick")); if (info != null && info.Transpilers.Any(p => !Optimizations.IsMine(p.owner))) gameTick = true;
            gameComps = Others(typeof(ThingWithComps), "Tick"); holdPatched = Others(typeof(CompHoldingPlatformTarget), "CompTick", "get_CanBeCaptured"); empty.Clear(); JobChecks.Notes(); gameJobs = Tick(typeof(Pawn_JobTracker), "JobTrackerTick") || JobChecks.viewerLost; gameDriver = Tick(typeof(JobDriver), "DriverTick") || JobChecks.workerLost || JobChecks.Others(); gameHealth = Tick(typeof(Pawn_HealthTracker), "HealthTick"); gameHidden = Others(typeof(InvisibilityUtility), "IsHiddenFromPlayer"); gameWorld = Others(typeof(WorldPawnsUtility), "IsWorldPawn") || Others(typeof(WorldPawns), "Contains", "GetSituation") || Others(typeof(Pawn), "get_Suspended") || Others(typeof(Thing), "get_Suspended"); gameGenes = Others(typeof(Pawn_GeneTracker), "GeneTrackerTick") || Others(typeof(Gene), "Tick", "get_Active"); gameRain = Others(typeof(BloodRainUtility), "BloodRainTick", "ExposedToBloodRain");
            gameEffects = Others(typeof(PawnRenderer), "EffectersTick") || Others(typeof(PawnStatusEffecters), "EffectersTick") || Others(typeof(HediffComp_Effecter), "CurrentStateEffecter");
            gameWalk = Others(typeof(Pawn_PathFollower), "PatherTick", "CostToPayThisTick", "WillCollideWithPawnAt", "AtDestinationPosition", "TrySetMovePercent", "get_Moving", "get_WillCollideNextCell") || Others(typeof(PawnUtility), "ShouldCollideWithPawns") || Others(typeof(Pawn_StanceTracker), "get_FullBodyBusy") || Others(typeof(StaggerHandler), "get_Staggered") || Optimizations.OthersPatch(AccessTools.PropertyGetter(typeof(Pawn), nameof(Pawn.IsShambler))) || typeof(ReachabilityImmediate).GetMethods().Any(m => m.Name == "CanReachImmediate" && Optimizations.OthersPatch(m)) || OtherWriters();
            gameParts = 0; if (Others(typeof(Pawn_RopeTracker), "RopingTick") || Others(typeof(Pawn_FlightTracker), "FlightTick", "CheckFlyAnimation") || Others(typeof(Pawn_InventoryTracker), "InventoryTrackerTick") || Others(typeof(CompAttachBase), "CompTick")) gameParts |= Odds;
            if (Others(typeof(Pawn_EquipmentTracker), "EquipmentTrackerTick") || Others(typeof(VerbTracker), "VerbsTick") || Others(typeof(Verb), "VerbTick")) gameParts |= Weapon; if (Others(typeof(Pawn_AbilityTracker), "AbilitiesTick")) gameParts |= Ability; if (gameHealth) gameParts |= NoHediff; if (gameEffects) gameParts |= NoEffect;
        }
        static void NewTick(int now)
        {
            if (!ReferenceEquals(game, Current.Game)) { Forget(); game = Current.Game; } tick = now; RestingParts.Begin(now);
            if (now - checkedAt > 2500 || now < checkedAt)   /* asking Harmony takes its lock and is slow: once an in-game hour */ { checkedAt = now; Look(); geneTicks = typeof(Gene).AllSubclasses().Any(t => M(t, "Tick")?.DeclaringType != typeof(Gene)); } stops = MapWork.Has(MapWork.Stops); walks = waking && PlaidMod.Settings.speedWalk && MapWork.Has(MapWork.Walk) && !gameWalk && StepWhenSeen.InUse && ((off | gameParts) & Calm) == 0; on = PlaidMod.Settings.speedPawnTick && MapWork.Has(MapWork.Pawns) && Optimizations.Applied && !gameTick && Problem == "";
            if (now - sweptAt > 2500 || now < sweptAt) Sweep(now);
        }
        // the records of pawns that are no longer on a map are given back
        static void Sweep(int now) { sweptAt = now; for (int i = 1; i < used; i++) { var r = recs[i]; if (r == null || r.pawn.Spawned || !r.pawn.Destroyed && MapWork.Has(MapWork.Away) && RimWorld.Planet.WorldPawnsUtility.IsWorldPawn(r.pawn)) continue; at[r.pawn.thingIDNumber] = 0; recs[i] = null; free.Push(i); } }
        public static void Forget() { game = null; if (at.Length > 1 << 20) at = new int[1 << 16]; else Array.Clear(at); Array.Clear(recs); used = 1; free.Clear(); tick = -1; sweptAt = 0; checkedAt = -100000; rainMap = null; }
        public static void Zero() { farOnes = pawns = passed = asked = late = checkedMarks = stood = walked = whole = walkCompared = walkWrong = 0; walkFirst = ""; JobChecks.Zero(); }

        static readonly Dictionary<Type, bool> empty = new Dictionary<Type, bool>();
        // a kind of part whose own tick is the empty one every part starts with, and that nobody has added something to
        static bool DoesNothing(ThingComp c) { var t = c.GetType(); if (!empty.TryGetValue(t, out bool e)) { var m = M(t, nameof(ThingComp.CompTick)); empty[t] = e = m != null && m.DeclaringType == typeof(ThingComp) && !Optimizations.OthersPatch(m); } return e; }
        static Rec Of(Pawn p)
        {
            int id = p.thingIDNumber; if (id < 0 || id > 64 << 20) return null; if (id >= at.Length) Array.Resize(ref at, Math.Max(id + 1, at.Length * 2)); int k = at[id]; if (k != 0) { var r0 = recs[k]; if (ReferenceEquals(r0.pawn, p)) return r0; r0.pawn = p; r0.hash = p.HashOffset(); r0.comps = null; r0.checks.Drop(); r0.sounds = Sounds(p); return r0; }
            if (free.Count > 0) k = free.Pop(); else { k = used++; if (k >= recs.Length) Array.Resize(ref recs, k * 2); } at[id] = k; return recs[k] = new Rec { pawn = p, hash = p.HashOffset(), sounds = Sounds(p) };
        }
        // (for Ahead: this pawn's record will be needed in a moment)
        internal static unsafe void Ahead(Pawn p, int step)
        {
            int id = p.thingIDNumber; if ((uint)id >= (uint)at.Length) return; if (step == 0) { System.Runtime.Intrinsics.X86.Sse.Prefetch0(Unsafe.AsPointer(ref at[id])); return; } int k = at[id]; if (k == 0) return; if (step == 1) { var r0 = recs[k]; if (r0 == null) return; System.Runtime.Intrinsics.X86.Sse.Prefetch0(Unsafe.AsPointer(ref r0.pawn)); System.Runtime.Intrinsics.X86.Sse.Prefetch0(Unsafe.AsPointer(ref r0.n)); return; }
            var r = recs[k]; if (r == null) return; System.Runtime.Intrinsics.X86.Sse.Prefetch0(Unsafe.AsPointer(ref r.checks.driver)); if (r.n > 0) { System.Runtime.Intrinsics.X86.Sse.Prefetch0(Unsafe.AsPointer(ref r.live[0])); if (r.hold != null) System.Runtime.Intrinsics.X86.Sse.Prefetch0(Unsafe.AsPointer(ref r.hold.targetHolder)); }
        }
        static bool Sounds(Pawn p) { var r = p.RaceProps; return r.soundAmbience != null || r.soundMoving != null; }
        static void SetComps(Rec r, List<ThingComp> l)
        {
            r.comps = l; r.count = l.Count; r.n = 0; r.hold = null; r.attach = null; if (r.live.Length < l.Count) r.live = new ThingComp[l.Count];
            for (int i = 0; i < l.Count; i++) { var c = l[i]; if (c == null || !DoesNothing(c)) { r.live[r.n++] = c; if (c == null) continue; if (c.GetType() == typeof(CompHoldingPlatformTarget) && !holdPatched) { r.hold = (CompHoldingPlatformTarget)c; r.holdPlain = !l.Any(x => x is CompActivity); } else if (c.GetType() == typeof(CompAttachBase)) r.attach = (CompAttachBase)c; } }
            Array.Clear(r.live, r.n, r.live.Length - r.n);
        }

        static byte Marks(int id) => RestingParts.Of(id);
        // has this part of a pawn nothing to do?
        static bool Nothing(Pawn p, Rec r, byte part)
        {
            switch (part)
            {
                case Odds: { var o = p.roping; if (o != null && (o.ropedTo.IsValid || o.ropees.Count > 0)) return false; var f = p.flight; if (f != null && (f.flightState != 0 || f.playing != null || f.flightCooldownTicks > 0)) return false; if (p.inventory != null && p.inventory.unloadEverything) return false; return r.attach == null || r.attach.attachments == null || r.attach.attachments.Count == 0; }
                case Weapon: { var e = p.equipment; if (e == null) return true; var l = e.AllEquipmentListForReading; for (int i = 0; i < l.Count; i++) { var w = l[i]; if (w.def.tickerType == TickerType.Normal) continue; var c = w.GetComp<CompEquippable>(); if (c == null || !RestingParts.Quiet(c.verbTracker)) return false; } return true; }
                case Ability: { var a = p.abilities; return a == null || !a.allAbilitiesCachedDirty && a.allAbilitiesCached.Count == 0; }
                case Calm: return Peace(p);
                case Still: { var f = p.pather; return f != null && !f.moving && f.curPath == null && Peace(p); }
                case NoHediff: return p.health.hediffSet.hediffs.Count == 0;
                case NoEffect: { if (p.drawer == null || p.drawer.renderer.effecters.pairs.Count > 0 || p.mindState?.mentalStateHandler.curStateInt != null) return false; var h = p.health.hediffSet.hediffs; for (int i = 0; i < h.Count; i++) if (Effects(h[i])) return false; return true; }
            }
            return false;
        }
        static ByDef<HediffDef, byte> effects;
        static bool Effects(Hediff h)
        {
            ref byte b = ref (effects ??= new ByDef<HediffDef, byte>())[h.def]; if (b == 0) b = (byte)(h.def.comps != null && h.def.comps.Any(c => c?.compClass == null || typeof(HediffComp_Effecter).IsAssignableFrom(c.compClass)) ? 2 : 1); return b == 2 || h is HediffWithComps w && (w.comps?.Count ?? 0) != (h.def.comps?.Count ?? 0);
        }
        static readonly byte[] bits = { Odds, Weapon, Ability, NoHediff, NoEffect, Calm, Still };
        // the turn of a pawn to be looked at in full: are the marks still true? Then the new ones are set
        static void Full(Pawn p, Rec r, int id, bool set)
        {
            byte m = Marks(id); foreach (byte b in bits)
            {
                if (((off | gameParts) & b) != 0) { if ((m & b) != 0) RestingParts.Clear(id, b); continue; } bool nothing = Nothing(p, r, b); if ((m & b) != 0) { checkedMarks++; if (nothing) continue; late++; RestingParts.Clear(id, b); int k = System.Numerics.BitOperations.TrailingZeroCount(b); off |= b; offWhy[k] = p + " had something to do without a word (" + names[k] + ")"; Log.Warning("[Gone to Plaid] Passing by a pawn's parts: " + offWhy[k] + "; that part is asked every tick again."); }
                else if (set && nothing) RestingParts.Set(id, b);
            }
        }

        // ---------------- walking ----------------
        // Every tick the game asks every pawn: do you stand on somebody's tile, are you stunned, are you there yet, is a way being looked for, is one needed - and then takes
        // one off the time to the next tile, or nothing at all from someone who isn't walking. Most of the answers can't change from one tick to the next:
        //  - whether people get in each other's way at all depends on enemies close by (a mark, taken away when there are some);
        //  - someone without a way to go has nothing to do here until he is sent somewhere (a mark, taken away then);
        //  - a walker who is neither stunned nor slowed down, isn't next to his goal, and has more than one tick to go to the next tile only has the one tick taken off.
        // Everything else, and every pawn once in 60 ticks, goes the game's way.
        static bool walks, gameWalk, waking; public static long stood, walked, whole, walkCompared, walkWrong; static string walkFirst = "";
        static bool Peace(Pawn p) => p.mindState != null && !p.mindState.anyCloseHostilesRecently && !p.IsShambler;
        static void Walk(Pawn p, Rec r, int id, int now, bool full)
        {
            var f = p.pather; byte m = Marks(id);
            if (!full && !Every)
            {
                if ((m & Still) != 0) { stood++; return; }
                if ((m & Calm) != 0 && Step(p, f, r, id, now)) { f.nextCellCostLeft -= 1f; f.lastMovedTick = now; f.curPathJobIsStale = false; f.cachedWillCollideNextCell = false; if (f.lastBlocker != null) f.lastBlocker = null; walked++; return; }
            }
            else if (Every && !full && (m & (Calm | Still)) != 0) { Compare(p, f, r, id, now, m); return; }
            whole++; f.PatherTick(); if ((m & (Calm | Still)) == Calm && ((off | gameParts) & Still) == 0 && p.mapIndexOrState >= 0 && !f.moving && f.curPath == null && (Marks(id) & Calm) != 0) RestingParts.Set(id, Still);
        }
        // would this tick of a walker do nothing but bring him one tick nearer to the next tile?
        static bool Step(Pawn p, Pawn_PathFollower f, Rec r, int id, int now)
        {
            if (!f.moving || f.curPath == null || f.curPathRequest != null || f.debugDisabled || !(f.nextCellCostLeft > 1f) || !(f.nextCellCostTotal <= 450f) || f.peMode == PathEndMode.InteractionCell || (now + r.hash) % 30 == 0 || !RestingParts.Passes(p, id, now, false)) return false;
            if (p.flight != null && p.flight.flightState != 0) return false; int reach = 1; IntVec3 c; var t = f.destination.thingInt; if (t == null) c = f.destination.cellInt; else { if (t.mapIndexOrState < 0) return false; c = t.positionInt; var z = t.def.size; if (z.x != 1 || z.z != 1) reach += Math.Max(z.x, z.z); }
            var at = p.positionInt; return Math.Abs(at.x - c.x) > reach || Math.Abs(at.z - c.z) > reach;
        }
        // the test: what would have been done, against what the game does
        static void Compare(Pawn p, Pawn_PathFollower f, Rec r, int id, int now, byte m)
        {
            bool still = (m & Still) != 0, step = !still && Step(p, f, r, id, now); if (!still && !step) { whole++; f.PatherTick(); if (p.mapIndexOrState >= 0 && !f.moving && f.curPath == null && (Marks(id) & (Calm | Still)) == Calm && ((off | gameParts) & Still) == 0) RestingParts.Set(id, Still); return; }
            var at = p.Position; var next = f.nextCell; float left = f.nextCellCostLeft, total = f.nextCellCostTotal; var path = f.curPath; var ask = f.curPathRequest; bool moving = f.moving; int last = f.lastMovedTick; var job = p.CurJob; int dir = p.Rotation.AsInt; f.PatherTick(); walkCompared++; if (still) stood++; else walked++;
            bool same = p.mapIndexOrState >= 0 && p.Position == at && f.nextCell == next && f.nextCellCostLeft == (step ? left - 1f : left) && f.nextCellCostTotal == total && ReferenceEquals(f.curPath, path) && ReferenceEquals(f.curPathRequest, ask) && f.moving == moving && f.lastMovedTick == (step ? now : last) && ReferenceEquals(p.CurJob, job) && (!step || !f.curPathJobIsStale && !f.cachedWillCollideNextCell && f.lastBlocker == null) && p.Rotation.AsInt == dir;
            if (!same && walkWrong++ == 0) walkFirst = $"; first: {p} at {at}, {(still ? "standing" : "walking")}: {left} of {total} to {next}, in the game {f.nextCellCostLeft} of {f.nextCellCostTotal} to {f.nextCell}, now at {p.Position}, last moved {last} / {f.lastMovedTick}";
        }
        public static string Walkers(long ticks) => "walking: " + (!walks ? "the game's way" + (gameWalk ? " (another mod changes it)" : "") : $"{(stood + walked + whole) / (double)Math.Max(1, ticks):N0} pawns a tick, {stood:N0} times standing and passed by, {walked:N0} times one tick nearer to the next tile, {whole:N0} times the game's way") + (walkCompared > 0 ? $"; compared {walkCompared:N0}, wrong {walkWrong}{walkFirst}" : "");

        static Map rainMap; static int rainTick = -1; static bool rain;
        static bool Rain(Map m) { if (rainTick == tick && ReferenceEquals(rainMap, m)) return rain; rainTick = tick; rainMap = m; return rain = m.gameConditionManager.GetActiveCondition<GameCondition_BloodRain>() != null; }

        // The people away from the map (relatives, leaders, old visitors: 3,700 of them in the night run of 26 December, 3 ms a tick) tick like everybody else, each of them every tick, though next to nothing can happen to them. The same marks hold for them:
        // no weapon that does anything, no ability, nothing wrong with their health. What has a tile or a job in it isn't asked anyway for somebody who isn't on a map.
        static bool away; public static long farOnes; public static string ReportAway(long ticks) => farOnes == 0 ? "" : $"people away from the map: {farOnes / (double)Math.Max(1, ticks):N0} a tick asked by quick marks";
        [HarmonyPatch(typeof(RimWorld.Planet.WorldPawns), nameof(RimWorld.Planet.WorldPawns.WorldPawnsTick))]
        static class Patch_Away { static bool Prepare() => PlaidMod.Settings.speedPawnTick; static void Prefix() => away = MapWork.Has(MapWork.Away); static void Finalizer() => away = false; }

        // the whole tick of a pawn on a map; false: nothing was done, the game does it
        public static bool Do(Pawn p)
        {
            int now = Current.Game.tickManager.ticksGameInt; if (now != tick) NewTick(now); if (!on || p.mapIndexOrState < 0 && !away || DebugSettings.noAnimals) return false; if (away) farOnes++; int id = p.thingIDNumber; var r = Of(p); if (r == null) return false;
            pawns++; bool full = (now + id) % 60 == 0; if (full || Every) Full(p, r, id, full);

            // its parts (comps)
            if (gameComps) ((Action<ThingWithComps>)baseTick)(p); else { var l = p.comps; if (l != null) { if (!ReferenceEquals(l, r.comps) || l.Count != r.count || full) SetComps(r, l); var live = r.live; int n = r.n; for (int i = 0; i < n; i++) { var c = live[i]; if (ReferenceEquals(c, r.hold) && HoldNothing(r.hold, p, r)) continue; if (ReferenceEquals(c, r.attach) && (Marks(id) & Odds) != 0) continue; c.CompTick(); } } }
            if ((now + r.hash) % 250 == 0) p.TickRare();
            bool there = p.mapIndexOrState >= 0, suspended = (!there || gameWorld) && p.Suspended;
            if (!suspended)
            {
                if (there) { if (walks) Walk(p, r, id, now, full); else p.pather.PatherTick(); there = p.mapIndexOrState >= 0; }
                if (there) { if (!RestingParts.Passes(p, id, now, full)) { asked++; p.verbTracker.VerbsTick(); there = p.mapIndexOrState >= 0; } else passed++; }
                if (there)
                {
                    if ((Marks(id) & Odds) == 0) { p.roping?.RopingTick(); p.flight?.FlightTick(); } else { var j = p.jobs?.curJob; if (j != null && j.flying) p.flight?.FlightTick(); }
                    if (!RestingParts.Passes(p, id, now, full)) p.natives.NativeVerbsTick(); there = p.mapIndexOrState >= 0;
                }
                if (there) { RestingParts.StancesOf(p.stances, p); there = p.mapIndexOrState >= 0; }
                if (there && !gameWorld || !WorldPawnsUtility.IsWorldPawn(p)) { var t = p.jobs; if (t != null) { if (gameJobs) t.JobTrackerTick(); else { var d = t.curDriver; if (d != null) { if (JobChecks.viewer != null) JobChecks.Looking(d, r.checks, p, gameDriver || !stops); else if (gameDriver || !stops) d.DriverTick(); else JobChecks.Drive(d, r.checks); } t.jobsGivenThisTick = 0; if (!ReferenceEquals(t.jobsGivenThisTickTextual, "")) t.jobsGivenThisTickTextual = ""; } } }
                if ((Marks(id) & NoHediff) == 0) p.health.HealthTick();
                if (p.mapIndexOrState >= 0) { var s = Find.Selector; if ((gameHidden || s.selected.Count > 0) && InvisibilityUtility.IsHiddenFromPlayer(p) && s.IsSelected(p)) s.Deselect(p); }

                byte m = Marks(id); if ((m & Weapon) == 0) p.equipment?.EquipmentTrackerTick(); if ((m & Ability) == 0) p.abilities?.AbilitiesTick(); if ((m & Odds) == 0) p.inventory?.InventoryTrackerTick(); if (geneTicks || gameGenes) p.genes?.GeneTrackerTick();
                if (ModsConfig.AnomalyActive && p.mapIndexOrState >= 0) { p.mutant?.MutantTrackerTick(); if (gameRain || p.mapIndexOrState < 0 || Rain(p.Map)) BloodRainUtility.BloodRainTick(p); }
            }
            if ((r.sounds || p.sustainerAmbient != null) && p.mapIndexOrState >= 0) MakeSounds(p);
            if ((Marks(id) & NoEffect) == 0) { var d = p.drawer; if (d != null) d.renderer.EffectersTick(suspended || (p.mapIndexOrState < 0 || gameWorld) && WorldPawnsUtility.IsWorldPawn(p)); }
            return true;
        }
        static readonly Delegate baseTick = Base();
        // ThingWithComps' own tick, called on a pawn (only when another mod has changed it)
        static Delegate Base() { var d = new DynamicMethod("plaid_basetick", null, new[] { typeof(ThingWithComps) }, typeof(PawnTick).Module, true); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Call, AccessTools.Method(typeof(ThingWithComps), "Tick")); g.Emit(OpCodes.Ret); return d.CreateDelegate(typeof(Action<ThingWithComps>)); }

        // Anomaly's holding platforms: a pawn that is on a map, isn't meant for a platform, isn't escaping and couldn't be captured. (Captured can be who isn't of the
        // colony and is down, carried or asleep.)
        static bool HoldNothing(CompHoldingPlatformTarget c, Pawn p, Rec r) => r.holdPlain && c.targetHolder == null && !c.isEscaping && !c.extractBioferrite && p.mapIndexOrState >= 0 && (!p.Downed || p.factionInt != null && p.factionInt == Faction.OfPlayer);

        static void MakeSounds(Pawn p)
        {
            if (p.Position.Fogged(p.Map)) return; var race = p.RaceProps;
            if (race.soundAmbience != null && (p.sustainerAmbient == null || p.sustainerAmbient.Ended)) p.sustainerAmbient = race.soundAmbience.TrySpawnSustainer(SoundInfo.InMap(p, MaintenanceType.PerTick)); p.sustainerAmbient?.Maintain();
            if (p.pather == null || !p.pather.Moving || race.soundMoving == null) return; if (p.sustainerMoving == null || p.sustainerMoving.Ended) p.sustainerMoving = race.soundMoving.TrySpawnSustainer(SoundInfo.InMap(p, MaintenanceType.PerTick)); p.sustainerMoving?.Maintain();
        }

        // ---------------- the game's code has to be the one these steps were taken from ----------------
        // (A stricter version, with whole signatures, variables and jumps read from the code itself, was tried for 0.9.3. It found differences on the game's own runtime where there are none, so parts of the mod switched themselves off.)
        internal static ulong Shape(MethodBase m)
        {
            ulong h = 14695981039346656037UL; void Mix(string s) { foreach (char c in s) h = (h ^ c) * 1099511628211UL; h = (h ^ 0xffff) * 1099511628211UL; }
            foreach (var x in PatchProcessor.ReadMethodBody(m)) { Mix(x.Key.Name); if (x.Value is MemberInfo i) Mix((i.DeclaringType?.Name ?? "") + "." + i.Name); else if (x.Value is string s) Mix(s); else if (x.Value != null && x.Value.GetType().IsPrimitive) Mix(Convert.ToString(x.Value, System.Globalization.CultureInfo.InvariantCulture)); } return h;
        }
        internal static readonly (Type type, string name, ulong shape)[] known =
        {
            (typeof(Pawn), "Tick", 0x88ffecaf0b00e92c), (typeof(Pawn), "get_Suspended", 0x1846f3ef6b0ca7f6), (typeof(Thing), "get_Suspended", 0xfcb2bff984c300ab), (typeof(WorldPawns), "GetSituation", 0xb6b8620f49c21506), (typeof(ThingWithComps), "Tick", 0x76cf5b67d2059967), (typeof(Pawn_JobTracker), "JobTrackerTick", 0xfcf4ce37c603adb1), (typeof(JobDriver), "DriverTick", 0x9b27726f49dd3f57), (typeof(JobDriver), "CheckCurrentToilEndOrFail", 0xccc2ea44bf1347d8), (typeof(PawnStatusEffecters), "EffectersTick", 0xb22766f58ed6cb07), (typeof(Pawn_FlightTracker), "FlightTick", 0x3422718adacc8fc5), (typeof(Pawn_FlightTracker), "CheckFlyAnimation", 0x8f6902fb38657919), (typeof(Pawn_RopeTracker), "RopingTick", 0x8eca316b2b5d0c22),
            (typeof(Pawn_InventoryTracker), "InventoryTrackerTick", 0xd09b6e33473acb9e), (typeof(Pawn_AbilityTracker), "AbilitiesTick", 0x5e162f380bc2c0bf), (typeof(Pawn_EquipmentTracker), "EquipmentTrackerTick", 0xfc288a6a178fa584), (typeof(Pawn_GeneTracker), "GeneTrackerTick", 0xaef679be0d0e70c7), (typeof(BloodRainUtility), "BloodRainTick", 0x803ec96cb1c977be), (typeof(BloodRainUtility), "ExposedToBloodRain", 0x893927a5d22a3e3b), (typeof(CompHoldingPlatformTarget), "CompTick", 0x5ebccb63b2652d12), (typeof(CompHoldingPlatformTarget), "get_CanBeCaptured", 0x0b0a380df7d90a66), (typeof(CompAttachBase), "CompTick", 0x56ad0fef0525286a), (typeof(Pawn_HealthTracker), "HealthTick", 0xafbbb621ed8a919d),
        };
        static bool shapeDone, shapeOk;
        static bool SameGame()
        {
            if (shapeDone) return shapeOk; shapeDone = true; var bad = new List<string>(); foreach (var (t, n, s) in known) try { var m = M(t, n); if (m == null || Shape(m) != s) bad.Add(t.Name + "." + n); } catch (Exception e) { bad.Add(t.Name + "." + n + " (" + e.Message + ")"); }
            shapeOk = bad.Count == 0; if (!shapeOk) { Problem = "the game's code is different here: " + string.Join(", ", bad); Log.Warning("[Gone to Plaid] Pawns' ticks are left as the game has them; " + Problem); } return shapeOk;
        }

        [HarmonyPatch(typeof(Pawn), "Tick")]
        static class Patch_Tick
        {
            static bool Prepare() => PlaidMod.Settings.speedPawnTick && SameGame();
            [HarmonyPriority(Priority.Last)]
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, ILGenerator g)
            {
                var go = g.DefineLabel(); var l = code.ToList(); yield return new CodeInstruction(OpCodes.Ldarg_0); yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PawnTick), nameof(Do))); yield return new CodeInstruction(OpCodes.Brfalse, go); yield return new CodeInstruction(OpCodes.Ret); l[0].labels.Add(go); foreach (var c in l) yield return c;
            }
        }

        // ---------------- what gives a part something to do ----------------
        static void Wake(Pawn p, byte what) { if (p != null) RestingParts.Clear(p.thingIDNumber, what); }
        [HarmonyPatch]
        static class Wake_Ropes { static bool Prepare() => PlaidMod.Settings.speedPawnTick; static IEnumerable<MethodBase> TargetMethods() => AccessTools.GetDeclaredMethods(typeof(Pawn_RopeTracker)).Where(m => m.Name == "CreateRope" || m.Name == "RopePawn" || m.Name == "RopeToSpot" || m.Name == "RopeToHitchingPost"); static void Prefix(Pawn_RopeTracker __instance, object[] __args) { Wake(__instance.pawn, Odds); if (__args != null) foreach (var a in __args) if (a is Pawn q) Wake(q, Odds); else if (a is Pawn_RopeTracker t) Wake(t.pawn, Odds); } static void Postfix(Pawn_RopeTracker __instance) { foreach (var q in __instance.ropees) Wake(q, Odds); if (__instance.ropedTo.Thing is Pawn o) Wake(o, Odds); } }
        [HarmonyPatch]
        static class Wake_Flight { static bool Prepare() => PlaidMod.Settings.speedPawnTick; static IEnumerable<MethodBase> TargetMethods() { foreach (var n in new[] { "StartFlyingInternal", "ForceLand", "Notify_JobStarted" }) yield return M(typeof(Pawn_FlightTracker), n); } static void Prefix(Pawn_FlightTracker __instance) => Wake(__instance.pawn, Odds); }
        [HarmonyPatch(typeof(Pawn_InventoryTracker), "set_UnloadEverything")]
        static class Wake_Unload { static bool Prepare() => PlaidMod.Settings.speedPawnTick; static void Prefix(Pawn_InventoryTracker __instance) => Wake(__instance.pawn, Odds); }
        [HarmonyPatch(typeof(CompAttachBase), nameof(CompAttachBase.AddAttachment))]
        static class Wake_Attach { static bool Prepare() => PlaidMod.Settings.speedPawnTick; static void Prefix(CompAttachBase __instance) => Wake(__instance.parent as Pawn, Odds); }
        [HarmonyPatch(typeof(Pawn_AbilityTracker), nameof(Pawn_AbilityTracker.Notify_TemporaryAbilitiesChanged))]
        static class Wake_Ability { static bool Prepare() => PlaidMod.Settings.speedPawnTick; static void Prefix(Pawn_AbilityTracker __instance) => Wake(__instance.pawn, Ability); }
        [HarmonyPatch]
        static class Wake_Weapon { static bool Prepare() => PlaidMod.Settings.speedPawnTick; static IEnumerable<MethodBase> TargetMethods() { foreach (var n in new[] { "Notify_EquipmentAdded", "Notify_EquipmentRemoved" }) yield return M(typeof(Pawn_EquipmentTracker), n); } static void Prefix(Pawn_EquipmentTracker __instance) => Wake(__instance.pawn, Weapon); }
        [HarmonyPatch]
        static class Wake_Health { static bool Prepare() => PlaidMod.Settings.speedPawnTick; static IEnumerable<MethodBase> TargetMethods() { foreach (var n in new[] { "DirtyCache", "AddDirect" }) yield return M(typeof(HediffSet), n); } static void Prefix(HediffSet __instance) => Wake(__instance.pawn, NoHediff | NoEffect); }
        // walking: enemies came close, somebody became one of the dead that walk, somebody is sent somewhere
        [HarmonyPatch(typeof(Pawn_MindState), nameof(Pawn_MindState.MindStateTickInterval))]
        static class Wake_Enemies { static bool Prepare() => waking = PlaidMod.Settings.speedPawnTick && PlaidMod.Settings.speedWalk; static void Finalizer(Pawn_MindState __instance) { if (__instance.anyCloseHostilesRecently) Wake(__instance.pawn, unchecked((byte)(Calm | Still))); } }
        [HarmonyPatch]
        static class Wake_Mutant { static bool Prepare() => PlaidMod.Settings.speedPawnTick && PlaidMod.Settings.speedWalk; static IEnumerable<MethodBase> TargetMethods() { foreach (var n in new[] { "Turn", "Revert" }) yield return M(typeof(Pawn_MutantTracker), n); } static readonly AccessTools.FieldRef<Pawn_MutantTracker, Pawn> of = AccessTools.FieldRefAccess<Pawn_MutantTracker, Pawn>("pawn"); static void Prefix(Pawn_MutantTracker __instance) => Wake(of(__instance), unchecked((byte)(Calm | Still))); static void Finalizer(Pawn_MutantTracker __instance) => Wake(of(__instance), unchecked((byte)(Calm | Still))); }
        [HarmonyPatch(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.StartPath))]
        static class Wake_Walk { static bool Prepare() => PlaidMod.Settings.speedPawnTick && PlaidMod.Settings.speedWalk; static void Prefix(Pawn_PathFollower __instance) => Wake(__instance.pawn, Still); }
        [HarmonyPatch(typeof(HediffSet), nameof(HediffSet.AddDirect))]
        static class Wake_Shambler { static bool Prepare() => PlaidMod.Settings.speedPawnTick && PlaidMod.Settings.speedWalk; static void Finalizer(HediffSet __instance, Hediff __0) { if (__0?.def != null && __0.def == HediffDefOf.ShamblerCorpse) Wake(__instance.pawn, unchecked((byte)(Calm | Still))); } }
        // another mod that sets one of these by itself: then every pawn is asked every tick, as in the game
        internal static FieldInfo[] Watched => new[] { AccessTools.Field(typeof(Pawn_MindState), "anyCloseHostilesRecently"), AccessTools.Field(typeof(Pawn_PathFollower), "moving"), AccessTools.Field(typeof(Pawn_PathFollower), "curPath") };
        static bool writersAsked, writers; static bool OtherWriters()
        {
            if (writersAsked) return writers; writersAsked = true; try { writers = CodeScan.Writers(Watched).Any(m => m.Module.Assembly != typeof(Pawn).Assembly); } catch (Exception e) { writers = true; Log.Message("[Gone to Plaid] Walking pawns are left as the game has them: " + e.Message); } return writers;
        }
        [HarmonyPatch(typeof(MentalStateHandler), nameof(MentalStateHandler.TryStartMentalState))]
        static class Wake_Mind { static bool Prepare() => PlaidMod.Settings.speedPawnTick; static void Prefix(MentalStateHandler __instance) => Wake(__instance.pawn, NoEffect); static void Postfix(MentalStateHandler __instance) => Wake(__instance.pawn, NoEffect); }

        public static string Report(long ticks) => Problem != "" ? "pawns' ticks: the game's way (" + Problem + ")" : $"pawns' ticks: {pawns / (double)Math.Max(1, ticks):0} a tick done here; attacks and stance passed by {passed:N0} times, gone through {asked:N0}; marks checked {checkedMarks:N0}, found untrue {late}{(off != 0 ? " (" + string.Join("; ", offWhy.Where(x => x != null)) + ")" : "")}{(gameTick || gameComps || gameJobs || gameDriver || gameHealth || gameEffects || gameHidden || gameWorld || gameGenes || gameRain || gameParts != 0 ? "; some steps the game's way because another mod changes them" : "")}; {JobChecks.Report(ticks)}";
    }

    // Should this job stop? Every tick every pawn goes through a list of questions about its job: is the thing still there, is it on fire, is it forbidden... Most are a
    // function in a function in a function, each an object of its own. Here the innermost one is kept in a short list for as long as the same step of the same job lasts,
    // and asked directly. The same questions, in the same order, every tick.
    public static class JobChecks
    {
        public sealed class Kept { public JobDriver driver; public Toil toil; public int index, ng, nt, n; public object[] ask = new object[8]; public bool[] plain = new bool[8]; public void Drop() { driver = null; toil = null; Array.Clear(ask); n = 0; } }
        public static bool Compare; public static long lists, questions, direct, compared, wrong; public static string firstWrong = "";
        public static void Zero() { lists = questions = direct = compared = wrong = 0; firstWrong = ""; }
        internal static bool Others() => Optimizations.OthersPatch(AccessTools.Method(typeof(JobDriver), "CheckCurrentToilEndOrFail")) || Optimizations.OthersPatch(AccessTools.PropertyGetter(typeof(JobDriver), "CurToil"));

        // two mods write down whose turn it is before the job goes on (Hospitality: who is at work; Mechanoid Repurposing: who is looking, and afterwards who was before). Done here too
        internal static AccessTools.FieldRef<Pawn> worker, viewer; internal static bool workerLost, viewerLost;
        internal static void Notes() { worker = Note(typeof(JobDriver), "DriverTick", "Hospitality.Patches.JobDriver_Patch+DriverTick", "Hospitality.Patches.ForbidUtility_Patch", "currentToilWorker", out workerLost); viewer = Note(typeof(Pawn_JobTracker), "JobTrackerTick", "MechanoidRepurposing.Patch_Pawn_JobTracker_JobTrackerTick_MimicViewer", "MechanoidRepurposing.MimicUtility", "viewer", out viewerLost); }
        // null: that mod isn't here. lost: it is, but its note isn't where it was
        static AccessTools.FieldRef<Pawn> Note(Type t, string tick, string change, string holder, string field, out bool lost)
        {
            lost = false; var i = Harmony.GetPatchInfo(AccessTools.Method(t, tick)); var by = i?.Prefixes.Concat(i.Postfixes).Concat(i.Transpilers).Concat(i.Finalizers).FirstOrDefault(p => p.PatchMethod.DeclaringType?.FullName == change); if (by == null) return null;
            try { var f = by.PatchMethod.Module.GetType(holder)?.GetField(field, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic); if (f != null && f.FieldType == typeof(Pawn)) return AccessTools.StaticFieldRefAccess<Pawn>(f); } catch { } lost = true; return null;
        }
        internal static void Looking(JobDriver d, Kept k, Pawn p, bool game) { ref var v = ref viewer(); var was = v; v = p; try { if (game) d.DriverTick(); else Drive(d, k); } finally { viewer() = was; } }

        // the three ways the game wraps a yes-or-no question: which field holds it
        // (kept by the kind of the object the question belongs to; only for kinds that have this one question)
        static readonly Dictionary<Type, Func<object, Func<bool>>> inner = new Dictionary<Type, Func<object, Func<bool>>>();
        static Func<object, Func<bool>> Inner(Func<JobCondition> c)
        {
            var t = c.Target.GetType(); if (inner.TryGetValue(t, out var f)) return f; f = null; try
            {
                var m = c.Method; string name = m.Name; string field = null; if (m.DeclaringType != t || t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Length != 1) return inner[t] = null; if (t.IsNested && !Optimizations.OthersPatch(m)) { var o = t.DeclaringType; var top = o.IsGenericType ? o.GetGenericTypeDefinition() : o; if ((top == typeof(JobDriver) || top == typeof(Toil)) && name.StartsWith("<AddFailCondition>")) field = "newFailCondition"; else if (top == typeof(ToilFailConditions) && name.StartsWith("<FailOn>") && t.GetField("condition")?.FieldType == typeof(Func<bool>)) field = "condition"; }
                if (field != null && t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Length == 1 && Asks(m, field))
                {
                    var d = new DynamicMethod("plaid_inner", typeof(Func<bool>), new[] { typeof(object) }, typeof(JobChecks).Module, true); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Castclass, t); g.Emit(OpCodes.Ldfld, t.GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)); g.Emit(OpCodes.Ret); f = (Func<object, Func<bool>>)d.CreateDelegate(typeof(Func<object, Func<bool>>));
                }
            }
            catch { f = null; }
            return inner[t] = f;
        }
        // its code is: return this.question() ? Incompletable : Ongoing
        static bool Asks(MethodInfo m, string field)
        {
            var def = m.DeclaringType.IsGenericType ? (MethodBase)m.DeclaringType.GetGenericTypeDefinition().GetMethod(m.Name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) : m; var l = def.GetMethodBody()?.GetILAsByteArray(); if (l == null || l.Length != 17) return false;
            return l[0] == OpCodes.Ldarg_0.Value && l[1] == OpCodes.Ldfld.Value && l[6] == OpCodes.Callvirt.Value && l[11] == OpCodes.Brfalse_S.Value && l[12] == 2 && l[13] == OpCodes.Ldc_I4_4.Value && l[14] == OpCodes.Ret.Value && l[15] == OpCodes.Ldc_I4_1.Value && l[16] == OpCodes.Ret.Value && def.Module.ResolveField(BitConverter.ToInt32(l, 2), m.DeclaringType.IsGenericType ? m.DeclaringType.GetGenericTypeDefinition().GetGenericArguments() : null, null).Name == field && def.Module.ResolveMethod(BitConverter.ToInt32(l, 7)).Name == "Invoke";
        }
        static void Put(Kept k, JobDriver d, Toil t, List<Func<JobCondition>> g, List<Func<JobCondition>> e)
        {
            lists++; k.driver = d; k.toil = t; k.index = d.curToilIndex; k.ng = g?.Count ?? 0; k.nt = e?.Count ?? 0; int n = k.ng + k.nt, was = k.n; k.n = n; if (k.ask.Length < n) { k.ask = new object[n + 4]; k.plain = new bool[n + 4]; }
            for (int i = 0; i < n; i++) { var c = i < k.ng ? g[i] : e[i - k.ng]; Func<bool> q = null; if (c != null && c.Target != null && c.HasSingleTarget) q = Inner(c)?.Invoke(c.Target); k.ask[i] = (object)q ?? c; k.plain[i] = q != null; } for (int i = n; i < was; i++) k.ask[i] = null;
        }
        // true: the job was ended
        static bool Stop(JobDriver d, Kept k)
        {
            var t = d.CurToil; try
            {
                var g = d.globalFailConditions; var e = t?.endConditions; if (!ReferenceEquals(k.driver, d) || !ReferenceEquals(k.toil, t) || k.index != d.curToilIndex || k.ng != (g?.Count ?? 0) || k.nt != (e?.Count ?? 0)) Put(k, d, t, g, e);
                var ask = k.ask; var plain = k.plain; int n = k.n, ng = k.ng; questions += n; if (Compare) { compared++; int bad = Other(k, g, e); if (bad >= 0) { wrong++; if (firstWrong == "") firstWrong = $"; first: {d.pawn} {d.job}: question {bad} isn't the game's"; } }
                for (int i = 0; i < n; i++) { JobCondition r; if (plain[i]) { if (!Unsafe.As<Func<bool>>(ask[i])()) continue; r = JobCondition.Incompletable; } else { r = Unsafe.As<Func<JobCondition>>(ask[i])(); if (r == JobCondition.Ongoing) continue; } if (d.pawn.jobs.debugLog) d.pawn.jobs.DebugLogEvent(i < ng ? $"{d.GetType().Name} ends current job {d.job.ToStringSafe()} because of globalFailConditions[{i}]" : $"{d.GetType().Name} ends current job {d.job.ToStringSafe()} because of toil {t.ToStringSafe()} at toils[{d.curToilIndex}].endConditions[{i - ng}]"); d.EndJobWith(r); return true; }
                return false;
            }
            catch (Exception x) { JobUtility.TryStartErrorRecoverJob(d.pawn, "Exception in CheckCurrentToilEndOrFail for pawn " + d.pawn.ToStringSafe(), x, d); return true; }
        }
        // the benchmark: are these the game's questions, in its order? They can't simply be asked twice: some change the job when they are asked (hauling to a building site that has just become a frame
        // looks for the frame, or for the next site), and the second time the answer is a different one, in the game as well
        static int Other(Kept k, List<Func<JobCondition>> g, List<Func<JobCondition>> e)
        {
            int ng = g?.Count ?? 0, n = ng + (e?.Count ?? 0); if (n != k.n) return n; for (int i = 0; i < n; i++) { var c = i < ng ? g[i] : e[i - ng]; if (!k.plain[i]) { if (!ReferenceEquals(k.ask[i], c)) return i; continue; } if (c?.Target == null || !(k.ask[i] is Func<bool> q)) return i; bool own = false; foreach (var f in c.Target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) if (f.FieldType == typeof(Func<bool>)) own = ReferenceEquals(f.GetValue(c.Target), q); if (!own) return i; } return -1;
        }

        // JobDriver.DriverTick
        internal static void Drive(JobDriver d, Kept k)
        {
            try
            {
                if (worker != null) worker() = d.pawn; d.ticksLeftThisToil--; d.debugTicksSpentThisToil++; if (d.CurToil == null) { if (!d.pawn.stances.FullBodyBusy || d.CanStartNextToilInBusyStance) d.ReadyForNextToil(); return; } if (Stop(d, k)) return;
                var t = d.CurToil; var mode = t.defaultCompleteMode; if (mode == ToilCompleteMode.Instant) { d.ReadyForNextToil(); return; } if (mode == ToilCompleteMode.Delay) { if (d.ticksLeftThisToil <= 0) { d.ReadyForNextToil(); return; } } else if (mode == ToilCompleteMode.FinishedBusy && !d.pawn.stances.FullBodyBusy) { d.ReadyForNextToil(); return; }
                if (d.wantBeginNextToil) { d.TryActuallyStartNextToil(); return; } var job = d.pawn.CurJob; int id = job.loadID; bool Changed() { var j = d.pawn.CurJob; return j != job || j.loadID != id; }
                if (t.preTickActions != null) for (int i = 0; i < d.CurToil.preTickActions.Count; i++) { d.CurToil.preTickActions[i](); if (Changed()) return; if (d.CurToil != t || d.wantBeginNextToil) return; }
                var act = d.CurToil.tickAction; if (act != null) { act(); if (Changed()) return; } if (d.job.mote != null) d.job.mote.Maintain();
            }
            catch (Exception x) { JobUtility.TryStartErrorRecoverJob(d.pawn, "Exception in JobDriver fixed tick for pawn " + d.pawn.ToStringSafe(), x, d); }
        }
        public static string Report(long ticks) => $"jobs' stop questions: {questions / (double)Math.Max(1, ticks):0} a tick, lists made {lists / (double)Math.Max(1, ticks):0.0} a tick{(compared > 0 ? $"; compared {compared:N0} times, wrong {wrong}{firstWrong}" : "")}";
    }

    // Quick answers to two questions asked thousands of times a tick, when the answer can be seen at once.
    public static class QuickAnswers
    {
        public static long collide, fire; public static void Zero() => collide = fire = 0; public static string Report(long ticks) => $"quick answers: bumping into others {collide / (double)Math.Max(1, ticks):0} a tick, fire on a tile {fire / (double)Math.Max(1, ticks):0} a tick";
        // does this pawn bump into others? Only one that is a shambler or has had enemies close by lately
        [HarmonyPatch(typeof(PawnUtility), nameof(PawnUtility.ShouldCollideWithPawns))]
        static class Patch_Collide
        {
            static bool Prepare() => PlaidMod.Settings.speedPawnTick;
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(Pawn p, ref bool __result, bool __runOriginal)
            {
                if (!__runOriginal || p == null || p.mutant != null || !MapWork.Has(MapWork.Quick)) return true; var m = p.mindState; if (m == null || m.anyCloseHostilesRecently) return true; var h = p.health.hediffSet.hediffs; var s = HediffDefOf.ShamblerCorpse; for (int i = 0; i < h.Count; i++) if (h[i].def == s) return true; __result = false; collide++; return false;
            }
        }
        // is a tile on fire? With few fires on the map it is quicker to look at the fires than at what lies on the tile
        static ThingDef[] fires; static int firesFor = -1;
        [HarmonyPatch(typeof(FireUtility), nameof(FireUtility.ContainsStaticFire))]
        static class Patch_Fire
        {
            static bool Prepare() => PlaidMod.Settings.speedPawnTick;
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(IntVec3 c, Map map, ref bool __result, bool __runOriginal)
            {
                if (!__runOriginal || map == null || !MapWork.Has(MapWork.Quick)) return true; int defs = DefDatabase<ThingDef>.DefCount; if (firesFor != defs) { firesFor = defs; fires = DefDatabase<ThingDef>.AllDefsListForReading.Where(d => d.thingClass != null && typeof(Fire).IsAssignableFrom(d.thingClass)).ToArray(); }
                if (fires.Length != 1 || fires[0].size.x != 1 || fires[0].size.z != 1 || !c.InBounds(map)) return true; var l = map.listerThings.ThingsOfDef(fires[0]); int n = l.Count; if (n > 16) return true; __result = false; for (int i = 0; i < n; i++) { var f = (Fire)l[i]; if (f.parent == null && f.Position == c) { __result = true; break; } } fire++; return false;
            }
        }
    }
}
