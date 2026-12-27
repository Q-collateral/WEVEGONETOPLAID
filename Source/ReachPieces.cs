using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // Lag: "can this pawn reach that?" (Reachability.CheckRegionBasedReachability) walks the map region by region
    // (12x12-tile pieces) until it finds the target. When the target is unreachable, it walks everything the pawn can
    // reach before it gives up. Your 1000x1000 map has ancient city blocks sealed in rock, so every work search that
    // looks at things inside them repeats that full walk. That one method was 31.5% of the frame time in a large colony.
    //
    // Fix: keep track of which regions are joined by any chain of region links at all, ignoring doors, pawns and
    // danger (the "wall-only pieces"). The game's walk can only move along those links. So if the pawn's regions and
    // every target region are in different pieces, the walk cannot reach any target, for any pawn or door rule. The
    // answer is the same "no", given at once, with the same reachability-cache entries the walk would have added.
    // Anything else, and anything this code is unsure about, goes to the game's own walk unchanged.
    //
    // Keeping the pieces up to date: the only place a link between two regions is completed is RegionLink.Register
    // (called by RegionMaker). Each completed link between two passable regions joins their pieces. Pieces are never
    // split when a wall is built, so they can only be too big, which just means the game's walk runs a little more
    // often, never a wrong "no". A full recount from the current regions every 2,500 ticks splits them again and drops
    // regions that no longer exist.
    //
    // Safety: the first 200 shortcuts, and every 50th after that, also run the game's walk and compare. Any
    // difference switches this off for the session and is logged. It also stays off if another mod patches
    // CheckRegionBasedReachability. Report: ReachCheck.txt in the WeveGoneToPlaid folder next to the saves.
    // Offline test against a 1000x1000 map: about 95% of the walk's work removed, no answer changed.
    public static class ReachPieces
    {
        static readonly Dictionary<Region, int> idOf = new Dictionary<Region, int>();
        static int[] parent = new int[1 << 15];
        static int count;
        static bool trusted = true;            // false: something looked inconsistent; recount before the next use
        static bool disabled; static string disabledWhy;
        static bool checkedOthers;
        internal static long shortcuts, asked, verified, mismatches, recounts, unknown, offThread;
        static double lastRecountMs; static int lastRegions, lastPieces; static string lastMismatch;
        static int lastRecountTick = -1, lastLazyTick = -1; static long lazyRecounts, linksSince = 1;
        internal static int VerifyFirst = 200, VerifyEvery = 50, VerifyEveryLater = 2000, VerifyLaterAfter = 5000;   // internal for tests
        // compare the first 200, then every 50th up to 5,000, then every 2,000th (26,000 comparisons in the first
        // session cost 3% of frame time; after thousands without a difference, a thinner sample is enough)
        static bool Sample(long n) => n <= VerifyFirst || (n <= VerifyLaterAfter ? n % VerifyEvery == 0 : n % VerifyEveryLater == 0);

        static readonly AccessTools.FieldRef<RegionGrid, Region[]> gridOf = AccessTools.FieldRefAccess<RegionGrid, Region[]>("regionGrid");

        static bool OnMain => System.Threading.Thread.CurrentThread.ManagedThreadId == SpeedCaches.mainThread;
        static bool On => !disabled && (PlaidMod.Settings == null || PlaidMod.Settings.speedReachPieces);

        static int NewId()
        {
            if (count == parent.Length) Array.Resize(ref parent, count * 2);
            parent[count] = count; return count++;
        }
        static int Root(int x) { var p = parent; while (p[x] != x) { p[x] = p[p[x]]; x = p[x]; } return x; }
        static int IdFor(Region r) { if (!idOf.TryGetValue(r, out int id)) { id = NewId(); idOf[r] = id; } return id; }
        static void Join(Region a, Region b) { int x = Root(IdFor(a)), y = Root(IdFor(b)); if (x != y) parent[x] = y; }

        // Safety net after map changes. A link only ever gets its regions when a new region is made, so every connection
        // the last full recount did not see belongs to a region made since. Before any "walled off" answer, the links of
        // those regions are checked against the pieces, and any connection the pieces lack is added. This never
        // happens if everything works; if it does, it is counted and reported once, and the answer is still right.
        static readonly List<Region> fresh = new List<Region>();
        internal static long audits, auditRegions, repaired; static long repairedTold;
        internal static void Audit()
        {
            if (fresh.Count == 0) return;
            audits++;
            for (int k = 0; k < fresh.Count; k++)
            {
                var r = fresh[k];
                if (r == null || !r.valid || !r.type.Passable()) continue;
                auditRegions++;
                var links = r.links;
                for (int i = 0; i < links.Count; i++)
                {
                    var o = links[i].GetOtherRegion(r);
                    if (o == null || o == r || !o.valid || !o.type.Passable()) continue;
                    int x = Root(IdFor(r)), y = Root(IdFor(o));
                    if (x != y) { parent[x] = y; repaired++; }
                }
            }
            fresh.Clear();
            if (repaired > repairedTold)
            {
                if (repairedTold == 0) Log.Warning($"[Gone to Plaid] Wall-only reachability check: found {repaired} connection(s) between areas it had not joined, and joined them before answering. please report it on the mod's page (ReachCheck.txt has the counts).");
                repairedTold = repaired;
            }
        }

        // A link gets its second region here, and only here: join the two pieces.
        [HarmonyPatch(typeof(RegionLink), nameof(RegionLink.Register))]
        static class Patch_Register
        {
            static void Postfix(RegionLink __instance, Region __0)
            {
                if (__0 != null && OnMain && (fresh.Count == 0 || fresh[fresh.Count - 1] != __0))
                {
                    if (fresh.Count >= 200000) { fresh.Clear(); trusted = false; }   // a whole map at once: a recount is cheaper
                    else fresh.Add(__0);
                }
                var rs = __instance.regions; var a = rs[0]; var b = rs[1];
                if (a == null || b == null || a == b || !a.valid || !b.valid) return;
                if (!a.type.Passable() || !b.type.Passable()) return;
                if (!OnMain) { offThread++; trusted = false; return; }
                Join(a, b); linksSince++;
            }
        }

        // two regions that were joined some other way (stairs between floors)
        internal static void Linked(Region a, Region b) { if (a == null || b == null || a == b || !a.valid || !b.valid || !a.type.Passable() || !b.type.Passable()) return; if (!OnMain) { offThread++; trusted = false; return; } Join(a, b); linksSince++; }

        // -1: not sure (use the game's walk)
        static int PieceOf(Region r)
        {
            if (r == null || !r.valid || !r.type.Passable()) return -1;
            if (idOf.TryGetValue(r, out int id)) return Root(id);
            // Not part of any completed link. That is right only for a region with no passable neighbour at all
            // (a pocket of one region). Anything else means a link was missed: recount before trusting the pieces again.
            var links = r.links;
            for (int i = 0; i < links.Count; i++)
            {
                var o = links[i].GetOtherRegion(r);
                if (o != null && o != r && o.valid && o.type.Passable()) { unknown++; trusted = false; return -1; }
            }
            return Root(IdFor(r));
        }

        static int[] startPieces = new int[8];

        [HarmonyPatch(typeof(Reachability), "CheckRegionBasedReachability")]
        static class Patch_Check
        {
            static bool Prefix(Reachability __instance, TraverseParms traverseParams, ref bool __result,
                List<Region> ___startingRegions, List<Region> ___destRegions, ReachabilityCache ___cache)
            {
                if (!On || !OnMain) return true;
                if (!checkedOthers) CheckOthers();
                if (disabled) return true;
                if (!trusted)
                {
                    // at most one catch-up recount per tick; if they keep being needed, something else is going on
                    int t = Current.Game == null ? 0 : (Find.TickManager?.TicksGame ?? 0);
                    if (t == lastLazyTick) return true;
                    lastLazyTick = t;
                    if (++lazyRecounts > 50 && lazyRecounts > recounts / 2) { Disable("the pieces kept going out of date (" + unknown + " unknown regions, " + offThread + " links made off the main thread)"); return true; }
                    Recount();
                }
                Audit();
                asked++;
                var starts = ___startingRegions; var dests = ___destRegions;
                int ns = starts.Count, nd = dests.Count;
                if (ns == 0 || nd == 0) return true;
                if (startPieces.Length < ns) startPieces = new int[ns * 2];
                for (int i = 0; i < ns; i++) { int p = PieceOf(starts[i]); if (p < 0) return true; startPieces[i] = p; }
                bool samePiece = false;
                for (int j = 0; j < nd && !samePiece; j++)
                {
                    int p = PieceOf(dests[j]); if (p < 0) return true;
                    for (int i = 0; i < ns; i++) if (startPieces[i] == p) { samePiece = true; break; }
                }
                if (!trusted) return true;   // a lookup above found something odd
                if (samePiece) return BothEnds(__instance, traverseParams, starts, dests, ___cache, ref __result);
                shortcuts++;
                if (Sample(shortcuts) && SelfCheck.Walled.May())
                {
                    verified++;
                    bool real = Original(__instance, traverseParams); SelfCheck.Walled.End();   // also adds the game's own cache entries
                    if (real) Mismatch(starts, dests);
                    __result = real; return false;
                }
                // exactly what the game's walk adds when it finds nothing
                for (int i = 0; i < ns; i++)
                    for (int j = 0; j < nd; j++)
                        ___cache.AddCachedResult(starts[i].District, dests[j].District, traverseParams, false);
                __result = false; return false;
            }
        }

        [HarmonyPatch(typeof(Reachability), "CheckRegionBasedReachability")]
        static class Patch_Original
        {
            [HarmonyReversePatch]
            internal static bool CheckRegionBasedReachability(Reachability instance, TraverseParms traverseParams) => throw new NotImplementedException("stub");
        }
        static bool Original(Reachability r, TraverseParms tp) => Patch_Original.CheckRegionBasedReachability(r, tp);

        // ---------------- searching from both ends (when the pieces match) ----------------
        // The game's walk spreads from the pawn until it reaches a target. Here the same walk also spreads backwards from
        // the targets, always growing the smaller side, and stops when the two meet or one side runs out. A region is
        // entered under exactly the game's rules (passable, and Region.Allows for this pawn); going backwards from a
        // region to a neighbour means that neighbour could step into it, so the neighbour must be enterable itself
        // unless it is a start region. That finds a way exactly when the game's walk would, usually after far fewer
        // regions when the target is close or boxed in. Same sampling against the game's walk as above, with its own
        // switch-off.
        // marks by region id (ids only grow; the arrays grow with them): which side reached a region in this search
        static int[] fMark = new int[1 << 16], bMark = new int[1 << 16], refused = new int[1 << 16]; static Region[] originOf = new Region[1 << 16]; static int gen;
        static readonly Queue<Region> fq = new Queue<Region>(), bq = new Queue<Region>();
        static bool bothOff; static string bothOffWhy;
        internal static long bothAsked, bothVerified, bothMismatches, bothRegions, bothYes, refusedSkips;

        static bool Enterable(Region r, TraverseParms tp) => r.type.Passable() && r.Allows(tp, false);
        static void Fit(int id)
        {
            if (id < fMark.Length) return;
            int n = fMark.Length; while (n <= id) n *= 2;
            Array.Resize(ref fMark, n); Array.Resize(ref bMark, n); Array.Resize(ref refused, n); Array.Resize(ref originOf, n);
        }

        // ---------------- one flood per nearest-thing search ----------------
        // A nearest-thing search (GenClosest.ClosestThing_Global, the "look at every thing of this kind" search for work)
        // asks "can this pawn reach it?" for thing after thing, from the same place with the same rules, and each ask
        // walks the regions again from the pawn. Here, inside one such search, the walk from the pawn is kept: regions
        // it has already reached stay reached, and the next ask carries the same walk on from where it stopped (same
        // rules for entering a region). A target region already reached is a "yes" at once; when the walk has run out,
        // anything not reached is a "no". The answers are the walk's answers; only repeated walking is saved. The walk
        // is dropped when the search ends, when regions change, or when an ask comes from somewhere else or with other
        // rules (those go to the usual search). Sampled against the game's walk like the rest.
        static int floodDepth, floodTick; static bool floodLive, floodComplete; static long floodEpoch, floodRestarts;
        static readonly List<Region> floodStarts = new List<Region>(); static TraverseParms floodTp;
        static int[] flStart = new int[1 << 16], flReached = new int[1 << 16], flRefused = new int[1 << 16], qMark = new int[1 << 16];
        static int flGen, qGen;
        static readonly Queue<Region> flq = new Queue<Region>();
        internal static long floodAsked, floodAtOnce, floodRegions, floods;
        static void FitFlood(int id)
        {
            if (id < flStart.Length) return;
            int n = flStart.Length; while (n <= id) n *= 2;
            Array.Resize(ref flStart, n); Array.Resize(ref flReached, n); Array.Resize(ref flRefused, n); Array.Resize(ref qMark, n);
        }

        // the same for a search that isn't the game's (on the main thread only)
        internal static void Enter() { if (floodDepth++ == 0) { floodLive = false; flq.Clear(); DoorGraph.Drop(); } }
        internal static void Leave() { if (--floodDepth <= 0) { floodDepth = 0; DoorGraph.Drop(); floodLive = false; flq.Clear(); floodStarts.Clear(); floodTp = default; } }

        [HarmonyPatch]
        static class Patch_FloodScope
        {
            static bool Prepare() => PlaidMod.Settings.speedClosestThing;
            static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(GenClosest), nameof(GenClosest.ClosestThing_Global));
                var r = AccessTools.Method(typeof(GenClosest), nameof(GenClosest.ClosestThing_Global_Reachable));
                if (r != null) yield return r;
                // round 8: one walk for a pawn's whole job search (every work giver asks from the same place in the same
                // tick, and nothing in a job search changes the map's regions or doors)
                if (PlaidMod.Settings.speedFloodJobSearch)
                {
                    var d = AccessTools.Method(typeof(Pawn_JobTracker), "DetermineNextJob");
                    if (d != null) yield return d;
                    var c = AccessTools.Method(typeof(Pawn_JobTracker), "DetermineNextConstantThinkTreeJob");
                    if (c != null) yield return c;
                }
            }
            static void Prefix(out bool __state)
            {
                __state = OnMain;
                if (__state && floodDepth++ == 0) { floodLive = false; flq.Clear(); DoorGraph.Drop(); }
            }
            static Exception Finalizer(bool __state, Exception __exception)
            {
                if (__state && --floodDepth <= 0) { floodDepth = 0; DoorGraph.Drop(); floodLive = false; flq.Clear(); floodStarts.Clear(); floodTp = default; }   // floodTp holds the pawn
                return __exception;
            }
        }

        // true when the flood answered (the answer in `yes`)
        static bool Flood(List<Region> starts, List<Region> dests, TraverseParms tp, out Region found, out bool yes)
        {
            found = null; yes = false;
            int tick = Find.TickManager?.TicksGame ?? -1;
            if (floodLive)
            {
                // the same walk carries on only for the same start, rules, tick and regions; anything else starts a new one
                bool same = floodEpoch == linksSince && tick == floodTick && tp == floodTp && starts.Count == floodStarts.Count;
                for (int i = 0; same && i < starts.Count; i++) same = ReferenceEquals(starts[i], floodStarts[i]);
                if (!same) { floodLive = false; floodRestarts++; }
            }
            if (!floodLive)
            {
                if (++flGen == int.MaxValue) { Array.Clear(flStart); Array.Clear(flReached); Array.Clear(flRefused); flGen = 1; }
                flq.Clear(); floodStarts.Clear(); floodTp = tp; floodEpoch = linksSince; floodTick = tick; floodComplete = false;
                for (int i = 0; i < starts.Count; i++)
                {
                    var r0 = starts[i]; floodStarts.Add(r0);
                    if (r0 == null) continue; FitFlood(r0.id);
                    if (flStart[r0.id] != flGen) { flStart[r0.id] = flGen; flq.Enqueue(r0); }
                }
                floodLive = true; floods++;
            }
            for (int i = 0; i < starts.Count; i++) if (starts[i] != null && !starts[i].valid) { floodLive = false; return false; }
            floodAsked++;
            int g = flGen;
            if (++qGen == int.MaxValue) { Array.Clear(qMark); qGen = 1; }
            int q = qGen; bool open = false;
            for (int j = 0; j < dests.Count; j++)
            {
                var d = dests[j];
                if (d == null) continue; FitFlood(d.id);
                if (!d.valid) { floodLive = false; return false; }
                int id = d.id;
                if (flStart[id] == g || flRefused[id] == g) continue;   // a start region is never "found"; refused stays refused
                if (flReached[id] == g) { floodAtOnce++; found = d; yes = true; return true; }
                if (!Enterable(d, tp)) { flRefused[id] = g; continue; }
                qMark[id] = q; open = true;
            }
            if (!open || floodComplete) return true;   // nothing left that the walk could still reach
            while (flq.Count > 0)
            {
                var x = flq.Dequeue(); var links = x.links; Region hit = null;
                for (int i = 0; i < links.Count; i++)
                {
                    var rs = links[i].regions;
                    for (int k = 0; k < 2; k++)
                    {
                        var n = rs[k];
                        if (n == null) continue; int id = n.id; FitFlood(id);
                        if (flStart[id] == g || flReached[id] == g || flRefused[id] == g) continue;
                        if (!Enterable(n, tp)) { flRefused[id] = g; continue; }
                        flReached[id] = g; flq.Enqueue(n); floodRegions++;
                        if (hit == null && qMark[id] == q) hit = n;
                    }
                }
                // x is fully expanded before answering, so the walk can carry on from the queue next time
                if (hit != null) { found = hit; yes = true; return true; }
            }
            floodComplete = true;
            return true;
        }

        internal static bool Search(List<Region> starts, List<Region> dests, TraverseParms tp, out Region found)
        {
            if (MapSearch.On && !MapSearch.original && OnMain && DoorGraph.Search(starts, dests, tp, floodDepth > 0, out found, out bool dy)) return dy;
            if (floodDepth > 0 && OnMain && Flood(starts, dests, tp, out found, out bool fy)) return fy;
            fq.Clear(); bq.Clear(); found = null; int nf = 0, nb = 0;
            if (++gen == int.MaxValue) { Array.Clear(fMark); Array.Clear(bMark); Array.Clear(refused); gen = 1; }
            int g = gen;
            for (int i = 0; i < starts.Count; i++) { var s = starts[i]; if (s == null) continue; Fit(s.id); if (fMark[s.id] != g) { fMark[s.id] = g; fq.Enqueue(s); nf++; } }
            for (int j = 0; j < dests.Count; j++)
            {
                var d = dests[j];
                if (d == null) continue; Fit(d.id);
                if (fMark[d.id] == g || bMark[d.id] == g || refused[d.id] == g) continue;   // the game's walk never "finds" a start region
                if (!Enterable(d, tp)) { refused[d.id] = g; continue; }
                bMark[d.id] = g; originOf[d.id] = d; bq.Enqueue(d); nb++;
            }
            try
            {
                while (fq.Count > 0 && bq.Count > 0)
                {
                    if (fq.Count <= bq.Count)
                    {
                        var x = fq.Dequeue(); var links = x.links;
                        for (int i = 0; i < links.Count; i++)
                        {
                            var rs = links[i].regions;
                            for (int k = 0; k < 2; k++)
                            {
                                var n = rs[k];
                                if (n == null) continue; int id = n.id; Fit(id);
                                // a region that can't be entered stays so for the whole search (nothing changes meanwhile):
                                // asked once, not again from each neighbour
                                if (fMark[id] == g) continue;
                                if (refused[id] == g) { refusedSkips++; continue; }
                                if (!Enterable(n, tp)) { refused[id] = g; continue; }
                                if (bMark[id] == g) { found = originOf[id]; return true; }
                                fMark[id] = g; fq.Enqueue(n); nf++;
                            }
                        }
                    }
                    else
                    {
                        var x = bq.Dequeue(); var links = x.links; var org = originOf[x.id];
                        for (int i = 0; i < links.Count; i++)
                        {
                            var rs = links[i].regions;
                            for (int k = 0; k < 2; k++)
                            {
                                var n = rs[k];
                                if (n == null) continue; int id = n.id; Fit(id);
                                if (bMark[id] == g) continue;
                                if (fMark[id] == g) { found = org; return true; }   // n was reached from the start, and can step into x
                                if (refused[id] == g) { refusedSkips++; continue; }
                                if (!Enterable(n, tp)) { refused[id] = g; continue; }
                                bMark[id] = g; originOf[id] = org; bq.Enqueue(n); nb++;
                            }
                        }
                    }
                }
                return false;
            }
            finally { bothRegions += nf + nb; fq.Clear(); bq.Clear(); }
        }

        static bool BothEnds(Reachability r, TraverseParms tp, List<Region> starts, List<Region> dests, ReachabilityCache cache, ref bool __result)
        {
            if (bothOff || PlaidMod.Settings != null && !PlaidMod.Settings.speedReachBothEnds) return true;
            bothAsked++;
            bool got = Search(starts, dests, tp, out var found);
            if (got) bothYes++;
            if (Sample(bothAsked) && SelfCheck.Both.May())
            {
                bothVerified++;
                bool real = Original(r, tp); SelfCheck.Both.End();   // the game's own walk, which also adds its cache entries
                if (real != got)
                {
                    bothMismatches++;
                    bothOff = true; bothOffWhy = "the game's walk said " + real + " where the both-ends search said " + got;
                    Log.Warning("[Gone to Plaid] Both-ends reachability search switched off for this session: " + bothOffWhy);
                    WriteReport();
                }
                __result = real; return false;
            }
            // exactly the entries the game's walk adds
            if (got) { for (int i = 0; i < starts.Count; i++) cache.AddCachedResult(starts[i].District, found.District, tp, true); }
            else for (int i = 0; i < starts.Count; i++) for (int j = 0; j < dests.Count; j++) cache.AddCachedResult(starts[i].District, dests[j].District, tp, false);
            __result = got; return false;
        }

        // ---------------- answering "walled off" before the game's CanReach starts its own checks ----------------
        // A work search asks CanReach about thousands of things; 94% of those asks on a large map were for things walled
        // off from the pawn, and CanReach spends ~2.5 us on each before it gets to the region walk (touch checks,
        // interaction cells, cache lookups). Here the same "no" is given first, when it is certain: every region the
        // game could pick as a target region lies on the thing's cells, the ring of cells around them, or its
        // interaction cell, and none of those regions is in the pawn's piece. Only for the walking modes, spawned
        // things (or plain cells) on the same map, no regions waiting to be rebuilt, and only if no other mod's prefix
        // already answered. Sampled against the game's own answer like the rest.
        internal static long earlyAsked, earlyNo, earlyVerified, earlyMismatches; static bool earlyOff, verifying; static string earlyOffWhy;
        static readonly AccessTools.FieldRef<Reachability, Map> mapOf = AccessTools.FieldRefAccess<Reachability, Map>("map");

        [HarmonyPatch(typeof(Reachability), nameof(Reachability.CanReach), new[] { typeof(IntVec3), typeof(LocalTargetInfo), typeof(PathEndMode), typeof(TraverseParms) })]
        static class Patch_CanReachEarly
        {
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(Reachability __instance, IntVec3 start, LocalTargetInfo dest, PathEndMode peMode, TraverseParms traverseParams, ref bool __result, bool __runOriginal)
            {
                if (!__runOriginal || verifying || earlyOff || !On || disabled || !trusted || !OnMain) return true;
                if (PlaidMod.Settings != null && !PlaidMod.Settings.speedReachEarly) return true;
                var mode = traverseParams.mode;
                if (mode != TraverseMode.ByPawn && mode != TraverseMode.PassDoors && mode != TraverseMode.NoPassClosedDoors && mode != TraverseMode.NoPassClosedDoorsOrWater) return true;
                var map = mapOf(__instance);
                if (map == null || map.regionGrid == null || map.regionDirtyer == null) return true;
                if (map.regionDirtyer.AnyDirty) return true;   // regions waiting to be rebuilt: cells may show no region for now
                if (!start.InBounds(map)) return true;
                var sr = map.regionGrid.GetValidRegionAt_NoRebuild(start);
                if (sr == null || (sr.type != RegionType.Normal && sr.type != RegionType.Portal)) return true;
                Audit();
                int ps = PieceOf(sr); if (ps < 0) return true;
                CellRect rect; Thing thing = null;
                if (dest.HasThing)
                {
                    thing = dest.Thing;
                    if (thing == null || !thing.Spawned || thing.Map != map) return true;
                    rect = thing.OccupiedRect().ExpandedBy(1);
                }
                else
                {
                    if (!dest.IsValid || !dest.Cell.InBounds(map)) return true;
                    rect = CellRect.SingleCell(dest.Cell).ExpandedBy(1);
                }
                rect = rect.ClipInsideMap(map);
                earlyAsked++;
                Region last = null;
                foreach (var c in rect)
                {
                    var r = map.regionGrid.GetValidRegionAt_NoRebuild(c);
                    if (r == null || r == last) continue; last = r;
                    if (!r.type.Passable()) continue;
                    int p = PieceOf(r); if (p < 0 || p == ps) return true;
                }
                if (thing != null && (thing.def.hasInteractionCell || peMode == PathEndMode.InteractionCell))
                {
                    var ic = thing.InteractionCell;
                    if (!ic.InBounds(map)) return true;
                    var r = map.regionGrid.GetValidRegionAt_NoRebuild(ic);
                    if (r != null && r.type.Passable()) { int p = PieceOf(r); if (p < 0 || p == ps) return true; }
                }
                if (!trusted) return true;
                earlyNo++;
                if (Sample(earlyNo) && SelfCheck.Early.May())
                {
                    earlyVerified++;
                    bool real;
                    verifying = true;
                    try { real = __instance.CanReach(start, dest, peMode, traverseParams); }
                    finally { verifying = false; SelfCheck.Early.End(); }
                    if (real)
                    {
                        earlyMismatches++; earlyOff = true;
                        earlyOffWhy = "the game reached " + (thing != null ? thing.LabelShort + " at " + thing.Position : dest.Cell.ToString()) + " from " + start;
                        Log.Warning("[Gone to Plaid] Early walled-off answer switched off for this session: " + earlyOffWhy);
                        WriteReport();
                    }
                    __result = real; return false;
                }
                __result = false; return false;
            }
        }

        public static string SummaryEarly()
        {
            if (earlyOff) return "Early walled-off answer: off for this session (" + earlyOffWhy + ")";
            if (earlyAsked == 0) return "Early walled-off answer: not used yet";
            return $"Early walled-off answer: {earlyNo:N0} of {earlyAsked:N0} asks answered before the game's checks, {earlyVerified:N0} compared with the game's answer, {earlyMismatches} differences";
        }

        static void CheckOthers()
        {
            checkedOthers = true;
            try
            {
                var m = AccessTools.Method(typeof(Reachability), "CheckRegionBasedReachability");
                var info = Harmony.GetPatchInfo(m);
                if (info == null) return;
                var others = new HashSet<string>();
                // a prefix or transpiler could change what the walk does (extra start or target regions, other links);
                // postfixes only see the result, which is the game's own answer either way
                foreach (var p in info.Prefixes) if (!Optimizations.IsMine(p.owner)) others.Add(p.owner);
                foreach (var p in info.Transpilers) if (!Optimizations.IsMine(p.owner)) others.Add(p.owner);
                if (others.Count > 0) Disable("another mod also changes this check (" + string.Join(", ", others) + ")");
            }
            catch (Exception e) { Disable("could not read the other patches: " + e.Message); }
        }

        static void Mismatch(List<Region> starts, List<Region> dests)
        {
            mismatches++;
            var sb = new StringBuilder("start regions ");
            foreach (var r in starts) sb.Append(r.id).Append('@').Append(r.extentsClose.minX).Append(',').Append(r.extentsClose.minZ).Append(' ');
            sb.Append("target regions ");
            foreach (var r in dests) sb.Append(r.id).Append('@').Append(r.extentsClose.minX).Append(',').Append(r.extentsClose.minZ).Append(' ');
            lastMismatch = sb.ToString();
            Disable("the game's own walk reached a target this check said was walled off: " + lastMismatch);
        }

        static void Disable(string why)
        {
            if (disabled) return;
            disabled = true; disabledWhy = why;
            Log.Warning("[Gone to Plaid] Wall-only reachability check switched off for this session: " + why);
            WriteReport();
        }

        // A game or map is going away: let go of its regions (they hold the map's things), recount before the next use.
        internal static void Forget()
        {
            idOf.Clear(); count = 0; fresh.Clear(); trusted = false;
            fq.Clear(); bq.Clear(); Array.Clear(originOf);   // the last search's regions, and where each came from
            floodLive = false; flq.Clear(); floodStarts.Clear(); floodDepth = 0; floodTp = default;
        }

        // Full recount from the regions that exist now: splits pieces that walls have cut, drops old regions.
        internal static void Recount()
        {
            var sw = Stopwatch.StartNew();
            idOf.Clear(); count = 0; fresh.Clear();
            var all = new List<Region>(32768);
            if (Find.Maps != null)
                foreach (var map in Find.Maps)
                {
                    var grid = map?.regionGrid == null ? null : gridOf(map.regionGrid);
                    if (grid == null) continue;
                    Region prev = null;
                    for (int i = 0; i < grid.Length; i++)
                    {
                        var r = grid[i];
                        if (r == null || r == prev) continue;
                        prev = r;
                        if (!r.valid || !r.type.Passable() || idOf.ContainsKey(r)) continue;
                        idOf[r] = NewId(); all.Add(r);
                    }
                }
            foreach (var r in all)
            {
                var links = r.links;
                for (int i = 0; i < links.Count; i++)
                {
                    var o = links[i].GetOtherRegion(r);
                    if (o == null || o == r || !o.valid || !o.type.Passable() || !idOf.TryGetValue(o, out int oid)) continue;
                    int x = Root(idOf[r]), y = Root(oid); if (x != y) parent[x] = y;
                }
            }
            int pieces = 0; for (int i = 0; i < count; i++) if (parent[i] == i) pieces++;
            trusted = true; recounts++; linksSince = 0; lastRecountMs = sw.Elapsed.TotalMilliseconds; lastRegions = all.Count; lastPieces = pieces;
        }

        [HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
        static class Patch_Tick
        {
            static void Postfix()
            {
                if (!On) return;
                int t = Find.TickManager.TicksGame;
                if (t % 2500 != 0 || t == lastRecountTick) return;
                lastRecountTick = t;
                // every in-game hour, whether or not anything changed: a fresh start whatever happened in between
                try { Recount(); WriteReport(); }
                catch (Exception e) { Disable("recount failed: " + e.Message); }
            }
        }

        public static string SummaryBoth()
        {
            if (bothOff) return "Both-ends reachability search: off for this session (" + bothOffWhy + ")";
            if (bothAsked == 0) return "Both-ends reachability search: not used yet";
            return $"Both-ends reachability search: {bothAsked:N0} searches, {bothYes:N0} reachable, {(double)bothRegions / Math.Max(1, bothAsked - floodAsked):0} regions looked at per search, {bothVerified:N0} compared with the game's search, {bothMismatches} differences"
                + $"; inside nearest-thing searches and job searches the walk was carried on: {floodAsked:N0} asks in {floods:N0} walks ({floodRestarts:N0} started over for another pawn or rules), {floodAtOnce:N0} answered from regions already reached, {floodRegions:N0} regions walked in all";
        }

        public static string Summary()
        {
            if (disabled) return "Wall-only reachability check: off for this session (" + disabledWhy + ")";
            if (asked == 0) return "Wall-only reachability check: not used yet";
            return $"Wall-only reachability check: {shortcuts:N0} of {asked:N0} searches answered at once ({100.0 * shortcuts / asked:0.#}%), "
                 + $"{verified:N0} compared with the game's search, {mismatches} differences. {lastPieces:N0} pieces, {lastRegions:N0} regions, last recount {lastRecountMs:0.0} ms; checks after map changes {audits:N0}, missed connections found {repaired:N0}";
        }

        static void WriteReport()
        {
            try
            {
                string dir = Path.Combine(GenFilePaths.SaveDataFolderPath, "WeveGoneToPlaid");
                Directory.CreateDirectory(dir);
                var sb = new StringBuilder();
                sb.AppendLine("Gone to Plaid - wall-only reachability check");
                sb.AppendLine("Written " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + ", game tick " + (Current.Game == null ? 0 : (Find.TickManager?.TicksGame ?? 0)));
                sb.AppendLine(Summary());
                sb.AppendLine($"Searches the game asked for: {asked:N0}. Answered \"walled off\" at once: {shortcuts:N0}. Compared with the game's own search: {verified:N0}. Differences: {mismatches}.");
                sb.AppendLine($"Recounts: {recounts:N0}, last one {lastRecountMs:0.0} ms for {lastRegions:N0} passable regions in {lastPieces:N0} pieces.");
                sb.AppendLine($"Regions not seen in a link that had neighbours (forces a recount): {unknown:N0}. Links completed off the main thread (forces a recount): {offThread:N0}.");
                sb.AppendLine($"Checks after map changes: {audits:N0}, {auditRegions:N0} new regions checked, connections found missing and joined: {repaired:N0}.");
                if (lastMismatch != null) sb.AppendLine("Last difference: " + lastMismatch);
                sb.AppendLine(SummaryBoth());
                sb.AppendLine(SummaryEarly());
                File.WriteAllText(Path.Combine(dir, "ReachCheck.txt"), sb.ToString());
            }
            catch { }
        }
    }
}
