using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // Finding the nearest thing with bitmaps. The game goes through a whole list (GenClosest.ClosestThing_Global) and asks for every
    // thing that is nearer than the best so far: can he get there, is it forbidden, is there a job. Here:
    //   1. where the things of a list lie is kept as one bit per tile (Bits), made the first time a long list is searched;
    //   2. that map is compared with "can be touched from where he stands" (Access), his allowed area and "not forbidden", 64 tiles
    //      at a time, whole empty blocks at once;
    //   3. what is left is tried from the nearest outwards; the first one that passes the game's own checks is the answer.
    // The game's answer is the nearest thing that passes, and of several equally near the one that comes first in its list: so is this
    // one. The maps may let through what the checks then refuse, never the other way round. Short lists, lists of pawns (they move) and
    // lists put together on the spot are not kept as maps: their things are sorted by distance and tried in the same way.
    public static class MapSearch
    {
        public static bool On, Installed; public static string Problem = ""; public const string Id = "wevegone.toplaid.mapsearch"; internal const int Long = 96;
        static bool Main => System.Threading.Thread.CurrentThread.ManagedThreadId == SpeedCaches.mainThread;

        // ================================================================ what is kept for a map
        internal sealed class State
        {
            public readonly Map map; public readonly int w, h; public readonly Access acc; public bool accReady; public int epoch = 1; public readonly Bits forb; public readonly List<Region> fresh = new List<Region>(), cross = new List<Region>(), special = new List<Region>(); public bool crossKnown; public readonly List<SetMap> sets = new List<SetMap>(); public readonly ConditionalWeakTable<object, SetMap> of = new ConditionalWeakTable<object, SetMap>();
            public ulong[] byDef; public SetMap haul; public readonly Dictionary<Area, AreaBits> areas = new Dictionary<Area, AreaBits>();
            public State(Map m) { map = m; w = m.Size.x; h = m.Size.z; acc = new Access(w, h); forb = new Bits(w, h); byDef = new ulong[DefDatabase<ThingDef>.DefCount + 64]; }
            public long Bytes { get { long b = acc.Bytes + forb.Bytes; foreach (var s in sets) b += s.Bytes; foreach (var a in areas.Values) b += a.bits.Bytes; return b; } }
        }
        internal sealed class AreaBits { public Bits bits; public int count; }
        // the things of one of the game's lists, as bits
        internal sealed class SetMap
        {
            public State s; public int no; public string name; public List<Thing> list; public HashSet<Thing> hash; public bool[] inc; public Bits bits, big; public readonly List<Thing> odd = new List<Thing>(); public int count; public bool off; public bool home, tiles, pawns; public long searches, made, changes;
            public long Bytes => (bits?.Bytes ?? 0) + (big?.Bytes ?? 0);
            public int Now => hash != null ? hash.Count : list.Count;
            [MethodImpl(MethodImplOptions.AggressiveInlining)] public bool Has(Thing t) => hash != null ? hash.Contains(t) : (uint)t.def.index < (uint)inc.Length && inc[t.def.index];
        }
        static readonly List<State> states = new List<State>(); static State last;
        internal static State Of(Map m) { var l = last; if (l != null && ReferenceEquals(l.map, m)) return l; for (int i = 0; i < states.Count; i++) if (ReferenceEquals(states[i].map, m)) return last = states[i]; return null; }
        internal static int Epoch(Map m) => Get(m)?.epoch ?? 0;
        internal static void Linked(Map m) { var s = Of(m); if (s != null) { s.epoch++; s.crossKnown = false; } }
        static State Get(Map m) { var s = Of(m); if (s != null) return s; if (ReferenceEquals(MapGenerator.mapBeingGenerated, m)) return null; if (m?.regionGrid == null || m.thingGrid == null || m.listerThings == null) return null; s = new State(m); states.Add(s); last = s; Forbid(s); return s; }

        // ================================================================ walkable and accessible
        static readonly AccessTools.FieldRef<RegionGrid, Region[]> gridOf = AccessTools.FieldRefAccess<RegionGrid, Region[]>("regionGrid"); static readonly AccessTools.FieldRef<RegionDirtyer, HashSet<IntVec3>> dirtyOf = AccessTools.FieldRefAccess<RegionDirtyer, HashSet<IntVec3>>("dirtyCells"); static readonly AccessTools.FieldRef<RegionAndRoomUpdater, Map> updMap = AccessTools.FieldRefAccess<RegionAndRoomUpdater, Map>("map"); static readonly AccessTools.FieldRef<RegionAndRoomUpdater, List<Region>> updNew = AccessTools.FieldRefAccess<RegionAndRoomUpdater, List<Region>>("newRegions");
        static bool Walk(Region r) => r != null && r.valid && r.type.Passable();
        static void FillWalk(State s) { var g = gridOf(s.map.regionGrid); var b = s.acc.walk; s.acc.Forget(); b.Clear(); int i = 0; for (int z = 0; z < s.h; z++) for (int x = 0; x < s.w; x++, i++) if (Walk(g[i])) b.t[b.Word(x, z)] |= Bits.Bit(x, z); for (int k = 0; k < b.t.Length; k++) if (b.t[k] != 0) { b.box[k >> 6] |= 1UL << (k & 63); b.blk[k >> 12] |= 1UL << (k >> 6 & 63); } s.accReady = true; walkMade++; }
        // Regions side by side without a door between them mostly have the same district, but not always: after some changes the game leaves two open pieces that
        // touch with different numbers. Such pairs always have a region made since the last look, so only those have to be looked at (all of them the first time).
        static bool Crosses(Region r) { if (!r.valid || r.type != RegionType.Normal) return false; var l = r.links; for (int i = 0; i < l.Count; i++) { var o = l[i].GetOtherRegion(r); if (o != null && o != r && o.valid && o.type == RegionType.Normal && !ReferenceEquals(o.District, r.District)) return true; } return false; }
        // and the doors and fences (they are made anew like every region, so the list only needs the new ones)
        internal static List<Region> Cross(Map m, out List<Region> special)
        {
            var s = Of(m); special = s?.special; if (s == null) return null; if (!s.crossKnown) { s.cross.Clear(); s.fresh.Clear(); special.Clear(); foreach (var d in m.regionGrid.allDistricts) foreach (var r in d.Regions) if (Crosses(r)) s.cross.Add(r); else if (r.valid && r.type != RegionType.Normal && r.type.Passable()) special.Add(r); s.crossKnown = true; return s.cross; }
            special.RemoveAll(r => !r.valid); s.cross.RemoveAll(r => !Crosses(r)); foreach (var r in s.fresh) if (Crosses(r) && !s.cross.Contains(r)) s.cross.Add(r); s.fresh.Clear(); return s.cross;
        }
        // the regions of these tiles were just made anew
        static void AfterRegions(RegionAndRoomUpdater __instance)
        {
            if (!On) return; try
            {
                var m = updMap(__instance); var s = Of(m); if (s == null) return; s.epoch++; var d = dirtyOf(m.regionDirtyer); regionRounds++; if (s.crossKnown) { var nr = updNew(__instance); if (s.fresh.Count + nr.Count > 20000) { s.crossKnown = false; s.fresh.Clear(); } else foreach (var r in nr) if (r.type == RegionType.Normal) s.fresh.Add(r); else if (r.type.Passable()) s.special.Add(r); } if (!s.accReady) return; if (d.Count > 20000) { s.accReady = false; s.acc.Forget(); return; }
                long t = Stopwatch.GetTimestamp(); var g = gridOf(m.regionGrid); foreach (var c in d) { if ((uint)c.x >= (uint)s.w || (uint)c.z >= (uint)s.h) continue; regionTiles++; s.acc.Change(c.x, c.z, Walk(g[c.z * s.w + c.x])); } upkeep += Stopwatch.GetTimestamp() - t;
            }
            catch (Exception e) { Fail("walkable tiles: " + e); }
        }

        // ================================================================ forbidden: everything that lies on the tile is
        // (a pawn, a bullet or a fire on somebody passing over doesn't count: the lists that are searched here never hold any of those)
        static bool IsForb(Thing t) => t is ThingWithComps c && c.compForbiddable != null && c.compForbiddable.Forbidden;
        static bool ForbAt(State s, int x, int z)
        {
            var l = s.map.thingGrid.ThingsListAtFast(z * s.w + x); bool any = false; for (int i = 0; i < l.Count; i++) { var t = l[i]; if (Moves(t.def)) continue; var p = t.Position; if (p.x != x || p.z != z) continue; if (!IsForb(t)) return false; any = true; } return any;
        }
        static void Forbid(State s) { s.forb.Clear(); foreach (var t in s.map.listerThings.AllThings) if (IsForb(t) && t.Spawned) { var c = t.Position; s.forb.Set(c.x, c.z, ForbAt(s, c.x, c.z)); } }
        static void ForbiddenSet(CompForbiddable __instance)
        {
            if (!On) return; try { var t = __instance.parent; if (t == null || !t.Spawned) return; var s = Of(t.Map); if (s == null) return; var c = t.Position; s.forb.Set(c.x, c.z, ForbAt(s, c.x, c.z)); forbChanges++; } catch (Exception e) { Fail("forbidden: " + e); }
        }

        // ================================================================ allowed areas
        static readonly Func<Area, BoolGrid> innerOf = AccessTools.MethodDelegate<Func<Area, BoolGrid>>(AccessTools.PropertyGetter(typeof(Area), "InnerGrid"));
        static Bits AreaOf(State s, Area a)
        {
            if (!s.areas.TryGetValue(a, out var b)) s.areas[a] = b = new AreaBits { count = -1 }; if (b.count == a.TrueCount && b.bits != null) return b.bits;
            b.bits ??= new Bits(s.w, s.h); b.bits.Clear(); var g = innerOf(a); int i = 0; for (int z = 0; z < s.h; z++) for (int x = 0; x < s.w; x++, i++) if (g[i]) b.bits.Set(x, z, true); b.count = a.TrueCount; areaMade++; return b.bits;
        }
        static void AreaSet(Area __instance, IntVec3 __0) { if (!On) return; try { var s = Of(__instance.Map); if (s == null || !s.areas.TryGetValue(__instance, out var b) || b.bits == null) return; if (b.bits.Set(__0.x, __0.z, __instance[__0])) b.count = __instance.TrueCount; areaChanges++; } catch (Exception e) { Fail("areas: " + e); } }
        static void AreaAll(Area __instance) { if (!On) return; var s = Of(__instance.Map); if (s != null && s.areas.TryGetValue(__instance, out var b)) b.count = -1; }

        // ================================================================ where the things of a list are
        static readonly AccessTools.FieldRef<ListerThings, List<Thing>[]> groupsOf = AccessTools.FieldRefAccess<ListerThings, List<Thing>[]>("listsByGroup"); static readonly AccessTools.FieldRef<ListerThings, Dictionary<ThingDef, List<Thing>>> defsOf = AccessTools.FieldRefAccess<ListerThings, Dictionary<ThingDef, List<Thing>>>("listsByDef"); static readonly AccessTools.FieldRef<ListerHaulables, HashSet<Thing>> haulOf = AccessTools.FieldRefAccess<ListerHaulables, HashSet<Thing>>("haulables"); static readonly AccessTools.FieldRef<ListerHaulables, Map> haulMap = AccessTools.FieldRefAccess<ListerHaulables, Map>("map");
        static readonly SetMap none = new SetMap { off = true };
        static bool Moves(ThingDef d) => d.category == ThingCategory.Pawn || d.category == ThingCategory.Projectile || d.category == ThingCategory.Mote || d.category == ThingCategory.Ethereal || d.category == ThingCategory.PsychicEmitter || d.category == ThingCategory.Gas || d.category == ThingCategory.Attachment;
        static bool Big(Thing t) => t.def.size.x != 1 || t.def.size.z != 1 || t.def.hasInteractionCell;
        static SetMap SetOf(State s, IEnumerable src)
        {
            if (s.of.TryGetValue(src, out var m)) return m.off ? null : m; m = null;
            if (src is HashSet<Thing> hs) { if (ReferenceEquals(hs, haulOf(s.map.listerHaulables))) { m = new SetMap { hash = hs, name = "needs hauling" }; } }
            else if (src is List<Thing> l)
            {
                var gs = groupsOf(s.map.listerThings); int g = -1; for (int i = 0; i < gs.Length && g < 0; i++) if (ReferenceEquals(gs[i], l)) g = i; ThingDef d = null; if (g < 0) foreach (var kv in defsOf(s.map.listerThings)) if (ReferenceEquals(kv.Value, l)) { d = kv.Key; break; }
                bool home = g < 0 && d == null && ReferenceEquals(l, s.map.listerFilthInHomeArea.FilthInHomeArea); if (home) g = (int)ThingRequestGroup.Filth;
                if (g >= 0 || d != null)
                {
                    var inc = new bool[DefDatabase<ThingDef>.DefCount]; bool moves = false; foreach (var x in DefDatabase<ThingDef>.AllDefsListForReading) if (d != null ? x == d : ThingListGroupHelper.Includes((ThingRequestGroup)g, x)) { if (x.index < inc.Length) inc[x.index] = true; }
                    int other = 0; for (int i = 0; i < l.Count && !moves; i++) moves = Moves(l[i].def); if (!home && (moves || s.sets.Count >= 63))
                    {
                        // people and animals move, and more than 63 lists aren't kept: but who is meant by the list is told by the kind alone, so the tiles around can be looked at instead
                        foreach (var x in DefDatabase<ThingDef>.AllDefsListForReading) if (x.index < inc.Length && inc[x.index] && Moves(x)) { if (x.category != ThingCategory.Pawn) other++; } bool people = g == (int)ThingRequestGroup.Pawn; if (people || other == 0 && !moves) { s.of.Add(src, new SetMap { s = s, list = l, inc = inc, off = true, tiles = true, pawns = people, name = d != null ? d.defName : ((ThingRequestGroup)g).ToString() }); return null; }
                    }
                    if (!moves) m = new SetMap { list = home ? gs[g] ?? l : l, inc = inc, home = home, name = home ? "filth in the home area" : d != null ? d.defName : ((ThingRequestGroup)g).ToString() };
                }
            }
            if (m == null || s.sets.Count >= 63) { if (src is List<Thing> || src is HashSet<Thing>) s.of.Add(src, none); return null; }
            m.s = s; m.no = s.sets.Count; m.bits = new Bits(s.w, s.h); s.sets.Add(m); s.of.Add(src, m); if (m.hash != null) s.haul = m; else for (int i = 0; i < m.inc.Length; i++) if (m.inc[i]) s.byDef[i] |= 1UL << m.no; Make(m); return m;
        }
        static void Make(SetMap m)
        {
            long t0 = Stopwatch.GetTimestamp(); m.bits.Clear(); m.big?.Clear(); m.odd.Clear(); if (m.hash != null) foreach (var t in m.hash) Put(m, t); else { var l = m.list; for (int i = 0; i < l.Count; i++) Put(m, l[i]); } m.count = m.Now; m.made++; upkeep += Stopwatch.GetTimestamp() - t0;
        }
        static void Put(SetMap m, Thing t)
        {
            if (Moves(t.def)) { m.off = true; return; } if (!t.Spawned) { m.odd.Add(t); return; } var c = t.Position; m.bits.Set(c.x, c.z, true); if (Big(t)) { m.big ??= new Bits(m.s.w, m.s.h); m.big.Set(c.x, c.z, true); }
        }
        // what lies on this tile now decides its bit
        static void Again(SetMap m, int x, int z)
        {
            var l = m.s.map.thingGrid.ThingsListAtFast(z * m.s.w + x); bool any = false, big = false; for (int i = 0; i < l.Count; i++) { var t = l[i]; var p = t.Position; if (p.x != x || p.z != z || !m.Has(t)) continue; any = true; if (Big(t)) big = true; }
            m.bits.Set(x, z, any); if (big && m.big == null) m.big = new Bits(m.s.w, m.s.h); m.big?.Set(x, z, big); m.changes++;
        }
        internal static void Came(Thing t) => Spawned(t);
        static void Spawned(Thing __instance)
        {
            if (!On) return; var t = __instance; var d = t.def; if (d == null || d.category == ThingCategory.Mote || !t.Spawned) return; try
            {
                var s = Of(t.Map); if (s == null) return; var c = t.Position; if (d.index < s.byDef.Length) for (ulong b = s.byDef[d.index]; b != 0; b &= b - 1) { var m = s.sets[BitOperations.TrailingZeroCount(b)]; if (m.off) continue; Put(m, t); m.count = m.Now; m.changes++; }
                if (d.category != ThingCategory.Pawn && (IsForb(t) || s.forb.Get(c.x, c.z))) s.forb.Set(c.x, c.z, ForbAt(s, c.x, c.z));
            }
            catch (Exception e) { Fail("a thing came: " + e); }
        }
        static void Leaving(Thing __instance, out (Map m, IntVec3 c) __state) { __state = default; if (On && __instance.Spawned) __state = (__instance.Map, __instance.Position); }
        static void Left(Thing __instance, (Map m, IntVec3 c) __state)
        {
            if (!On || __state.m == null || __instance.Spawned) return; var d = __instance.def; try
            {
                var s = Of(__state.m); if (s == null) return; var c = __state.c; if ((uint)c.x >= (uint)s.w || (uint)c.z >= (uint)s.h) return; if (d.index < s.byDef.Length) for (ulong b = s.byDef[d.index]; b != 0; b &= b - 1) { var m = s.sets[BitOperations.TrailingZeroCount(b)]; if (m.off) continue; Again(m, c.x, c.z); m.count = m.Now; }
                if (d.category != ThingCategory.Pawn && d.category != ThingCategory.Mote) s.forb.Set(c.x, c.z, ForbAt(s, c.x, c.z));
            }
            catch (Exception e) { Fail("a thing went: " + e); }
        }
        static void Hauling(ListerHaulables __instance, Thing __0)
        {
            if (!On || __0 == null) return; try
            {
                var s = Of(haulMap(__instance)); var m = s?.haul; if (m == null) return; var t = __0; bool now = m.hash.Contains(t); if (now && t.Spawned) { var c = t.Position; m.bits.Set(c.x, c.z, true); if (Big(t)) { m.big ??= new Bits(s.w, s.h); m.big.Set(c.x, c.z, true); } if (m.odd.Count > 0) m.odd.Remove(t); m.changes++; }
                else if (now) { if (!m.odd.Contains(t)) m.odd.Add(t); }
                else { if (m.odd.Count > 0) m.odd.Remove(t); var c = t.Position; if ((uint)c.x < (uint)s.w && (uint)c.z < (uint)s.h && m.bits.Get(c.x, c.z)) Again(m, c.x, c.z); }
                m.count = m.hash.Count;
            }
            catch (Exception e) { Fail("hauling: " + e); }
        }
        static void MapGone(Map __0) { var s = __0 == null ? null : Of(__0); if (s != null) { states.Remove(s); last = null; } DoorGraph.Forget(); StorageBits.Forget(); }

        // ================================================================ the search
        // the game's own closures: what is behind the check that ClosestThing_Global gets
        static Type reachT, workT, workT0; static AccessTools.FieldRef<object, Map> rMap; static AccessTools.FieldRef<object, IntVec3> rRoot; static AccessTools.FieldRef<object, PathEndMode> rPe; static AccessTools.FieldRef<object, TraverseParms> rTp; static AccessTools.FieldRef<object, Predicate<Thing>> rVal; static AccessTools.FieldRef<object, WorkGiver_Scanner> wScan; static FieldInfo wOuter; static AccessTools.FieldRef<object, object> wOut; static AccessTools.FieldRef<object, Pawn> wPawn; static string reachM, workM;
        static bool FindClosures()
        {
            foreach (var t in typeof(GenClosest).GetNestedTypes(BindingFlags.NonPublic)) { var m = AccessTools.GetDeclaredMethods(t).FirstOrDefault(x => x.Name.StartsWith("<ClosestThingReachable>") && x.ReturnType == typeof(bool)); if (m != null && AccessTools.Field(t, "peMode") != null) { reachT = t; reachM = m.Name; } }
            foreach (var t in typeof(JobGiver_Work).GetNestedTypes(BindingFlags.NonPublic)) { var m = AccessTools.GetDeclaredMethods(t).FirstOrDefault(x => x.Name.Contains("<TryIssueJobPackage>g__Validator") && x.ReturnType == typeof(bool)); if (m != null && AccessTools.Field(t, "scanner") != null) { workT = t; workM = m.Name; } }
            if (reachT != null && AccessTools.GetDeclaredMethods(reachT).Count(x => x.ReturnType == typeof(bool)) != 1 || workT != null && AccessTools.GetDeclaredMethods(workT).Count(x => x.ReturnType == typeof(bool)) != 1) { Problem = "the game's searches have more checks than expected"; return false; }
            if (reachT == null || workT == null) { Problem = "the game's search looks different than expected"; return false; }
            wOuter = workT.GetFields(AccessTools.all).FirstOrDefault(f => f.Name.StartsWith("CS$<>8__locals")); if (wOuter == null) { Problem = "the game's work search looks different than expected"; return false; } workT0 = wOuter.FieldType;
            rMap = AccessTools.FieldRefAccess<Map>(reachT, "map"); rRoot = AccessTools.FieldRefAccess<IntVec3>(reachT, "root"); rPe = AccessTools.FieldRefAccess<PathEndMode>(reachT, "peMode"); rTp = AccessTools.FieldRefAccess<TraverseParms>(reachT, "traverseParams"); rVal = AccessTools.FieldRefAccess<Predicate<Thing>>(reachT, "validator"); wScan = AccessTools.FieldRefAccess<WorkGiver_Scanner>(workT, "scanner"); wPawn = AccessTools.FieldRefAccess<Pawn>(workT0, "pawn"); wOut = AccessTools.FieldRefAccess<object>(workT, wOuter.Name); return true;
        }
        sealed class How { public bool jobFirst, reserve; public string name; public Func<WorkGiver_Scanner, Pawn, Thing, bool> may; public long n, found, tried, reach, jobs, ticks, sizes, quick; }
        static readonly Dictionary<Type, How> hows = new Dictionary<Type, How>(); static readonly How other = new How { name = "searches that aren't for work" }, plain = new How { name = "searches without a way to walk" };
        static How HowOf(WorkGiver_Scanner w)
        {
            var t = w.GetType(); if (hows.TryGetValue(t, out var h)) return h; var m = AccessTools.Method(t, nameof(WorkGiver_Scanner.HasJobOnThing), new[] { typeof(Pawn), typeof(Thing), typeof(bool) });
            // a work giver that says for itself what a job is mostly refuses quickly (not hurt, not downed, no fire): asked before the way there. The others look for the whole job
            // (where to bring it, what is needed): asked last
            return hows[t] = new How { name = t.Name, may = JobHints.For(t), jobFirst = m != null && m.DeclaringType != typeof(WorkGiver_Scanner) && !t.Name.StartsWith("WorkGiver_ConstructDeliver"), reserve = t == typeof(WorkGiver_HaulGeneral) || t == typeof(WorkGiver_HaulCorpses) || t == typeof(WorkGiver_CleanFilth) };
        }
        struct Ask { public IntVec3 center, root; public float max2; public Map map; public PathEndMode pe; public TraverseParms tp; public bool reach, work, own; public Predicate<Thing> inner; public Func<WorkGiver_Scanner, Pawn, Thing, bool> may; public WorkGiver_Scanner scan; public Pawn pawn; public How how; public State s; public Bits touch; public Floors.Place fp; public Floors.From ff, open; }
        sealed class Buf { public long[] key = new long[512]; public Thing[] th = new Thing[512]; public int n; public readonly List<Thing> tie = new List<Thing>(); }
        static readonly Stack<Buf> bufs = new Stack<Buf>();

        // stands in the place of the one call to ClosestThing_Global inside ClosestThingReachable (its other callers, mostly shooters with a handful of
        // targets, keep the game's own search)
        public static Thing Global(IntVec3 center, IEnumerable searchSet, float maxDistance, Predicate<Thing> validator, Func<Thing, float> priorityGetter, bool lookInHaulSources)
        {
            if (!On || searchSet == null || !Main) return GenClosest.ClosestThing_Global(center, searchSet, maxDistance, validator, priorityGetter, lookInHaulSources);
            if (priorityGetter == null && !lookInHaulSources) { ReachPieces.Enter(); try { if (Near(center, searchSet, maxDistance, validator, out var got)) return got; } finally { ReachPieces.Leave(); } } toGame++;
            return GenClosest.ClosestThing_Global(center, searchSet, maxDistance, validator, priorityGetter, lookInHaulSources);
        }
        static bool Near(IntVec3 center, IEnumerable searchSet, float maxDistance, Predicate<Thing> validator, out Thing got)
        {
            got = null; long t0 = Stopwatch.GetTimestamp(); var a = new Ask { center = center, max2 = maxDistance * maxDistance, inner = validator, how = plain }; var tg = validator?.Target;
            try
            {
                if (tg != null && tg.GetType() == reachT)
                {
                    a.reach = true; a.map = rMap(tg); a.root = rRoot(tg); a.pe = rPe(tg); a.tp = rTp(tg); a.inner = rVal(tg); a.how = other; var g = a.inner?.Target;
                    if (g != null && g.GetType() == workT) { a.work = true; a.scan = wScan(g); a.pawn = wPawn(wOut(g)); a.how = HowOf(a.scan); a.may = a.how.may; }
                    if (a.map != null && a.map.regionDirtyer.AnyDirty) { a.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); if (a.map.regionDirtyer.AnyDirty) return false; }
                    a.s = a.map == null ? null : Get(a.map); if (a.s != null && !a.s.accReady) FillWalk(a.s); if (Floors.On && a.map != null && (a.fp = Floors.Of(a.map)) != null) { if ((a.ff = Floors.Start(a.fp, a.center, Floors.Cares(a.tp.pawn))) == null) return false; if (ByTouch(a.pe, a.tp)) a.open = Floors.Start(a.fp, a.center, false); } else if (a.s != null) a.touch = TouchOf(a.s, a.root, a.pe, a.tp);
                }
                uint seed = randSeed(), draws = randDraws(); long left0 = tilesLeft, tried0 = a.how.tried, reach0 = a.how.reach, jobs0 = a.how.jobs, quick0 = a.how.quick; double ready = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency; int calls0 = depth++; Buf b = bufs.Count > 0 ? bufs.Pop() : new Buf(); try
                {
                    SetMap m = null; if (a.s != null && (searchSet is HashSet<Thing> hs ? hs.Count >= Long : searchSet is List<Thing> l && l.Count >= Long)) m = SetOf(a.s, searchSet); if (m != null && m.count != m.Now) { Make(m); remade++; } if (m != null && m.off) m = null; SetMap close = null; if (m == null && a.fp == null && a.s != null && a.max2 <= 64f * 64f && MapWork.Has(MapWork.Close) && searchSet is List<Thing> l2 && l2.Count >= Long && a.s.of.TryGetValue(l2, out close) && (!close.tiles || l2.Count < (close.pawns ? 400 : 3000))) close = null;
                    got = m != null && a.fp != null ? FromFloors(m, searchSet, ref a, b) : m != null ? FromBits(m, searchSet, ref a, b) : close != null ? FromTiles(close, ref a, b) : FromList(searchSet, ref a, b);
                }
                finally { depth--; Array.Clear(b.th, 0, Math.Min(b.n, b.th.Length)); b.n = 0; b.tie.Clear(); bufs.Push(b); }
                long dt = Stopwatch.GetTimestamp() - t0; if (dt > Stopwatch.Frequency / 25 && calls0 == 0) SlowSteps.Note($"search for {a.how.name}{(a.pawn != null ? " by " + a.pawn.kindDef?.defName : "")}: {dt * 1000.0 / Stopwatch.Frequency:0} ms ({ready:0} getting ready), {(got == null ? "nothing found" : got.def.defName)}; list of {(searchSet is ICollection co ? co.Count.ToString("N0") : searchSet is HashSet<Thing> hs2 ? hs2.Count.ToString("N0") : "?")}, tiles {tilesLeft - left0:N0}, ruled out at a glance {a.how.quick - quick0:N0}, tried {a.how.tried - tried0:N0}, ways {a.how.reach - reach0:N0}, jobs {a.how.jobs - jobs0:N0}{(a.fp != null ? ", over the floors" : "")}"); a.how.n++; a.how.ticks += dt; if (got != null) a.how.found++; if (calls0 == 0) { searches++; inSearch += dt; if (a.fp == null && ((searches & every) == 0 || searches <= 64) && SelfCheck.Near.May()) Compare(center, searchSet, maxDistance, validator, got, a.how.name, seed, draws); }
                return true;
            }
            catch (Exception e) { Fail("search: " + e); return false; }
        }
        static readonly AccessTools.FieldRef<uint> randSeed = AccessTools.StaticFieldRefAccess<uint>(AccessTools.Field(typeof(Rand), "seed")), randDraws = AccessTools.StaticFieldRefAccess<uint>(AccessTools.Field(typeof(Rand), "iterations"));
        static int swapped;
        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code)
        {
            var from = AccessTools.Method(typeof(GenClosest), nameof(GenClosest.ClosestThing_Global)); var to = AccessTools.Method(typeof(MapSearch), nameof(Global)); foreach (var c in code) { if (c.Calls(from)) { swapped++; yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, to) { labels = c.labels, blocks = c.blocks }; } else yield return c; }
        }
        static int depth;
        // for OnTheWay: the things to be hauled as bits, and where one of them comes in the game's order
        internal static SetMap Haulables(Map map, HashSet<Thing> h) { var s = Get(map); if (s == null) return null; var m = SetOf(s, h); if (m == null) return null; if (m.count != m.Now) { Make(m); remade++; } return m.off ? null : m; }
        internal static int PlaceIn(HashSet<Thing> h, Thing t) { int i = hashIndex(h, t); return i < 0 ? int.MaxValue : i; }
        static Bits TouchOf(State s, IntVec3 root, PathEndMode pe, in TraverseParms tp)
        {
            return ByTouch(pe, tp) ? s.acc.At(root.x, root.z)?.touch : null;
        }
        static bool ByTouch(PathEndMode pe, in TraverseParms tp) => (pe == PathEndMode.Touch || pe == PathEndMode.ClosestTouch || pe == PathEndMode.OnCell) && (tp.mode == TraverseMode.ByPawn || tp.mode == TraverseMode.PassDoors || tp.mode == TraverseMode.NoPassClosedDoors || tp.mode == TraverseMode.NoPassClosedDoorsOrWater);
        // ruled out at a glance; the first 300 of every kind of work and then one in 1,024 are put to the game's own check as well, which has to say no too
        static bool Out(ref Ask a, Thing t)
        {
            var h = a.how; if (a.may(a.scan, a.pawn, t)) return false; h.quick++; if (h.quick > 300 && (h.quick & 1023) != 0) return true; hintChecked++; uint s1 = randSeed(), d1 = randDraws(); bool yes; try { yes = !t.IsForbidden(a.pawn) && a.scan.HasJobOnThing(a.pawn, t); } finally { randSeed() = s1; randDraws() = d1; }
            if (!yes) return true; hintWrong++; h.may = a.may = null; if (hintFirst == "") { hintFirst = h.name + ": " + t; Benchmark.PawnTableLog.Line("A JOB WAS RULED OUT WRONGLY: " + hintFirst); } return false;
        }
        public static long hintChecked, hintWrong; public static string hintFirst = "";
        static bool Passes(Thing t, ref Ask a)
        {
            a.how.tried++;
            if (a.work)
            {
                if (t.IsForbidden(a.pawn)) return false; if (a.how.reserve && !a.pawn.CanReserve(t)) return false;
                if (a.how.jobFirst) { a.how.jobs++; if (!a.scan.HasJobOnThing(a.pawn, t)) return false; a.how.reach++; return a.map.reachability.CanReach(a.root, t, a.pe, a.tp); }
                a.how.reach++; if (!a.map.reachability.CanReach(a.root, t, a.pe, a.tp)) return false; a.how.jobs++; return a.scan.HasJobOnThing(a.pawn, t);
            }
            if (a.reach) { a.how.reach++; if (!a.map.reachability.CanReach(a.root, t, a.pe, a.tp)) return false; } if (a.inner == null) return true; a.how.jobs++; return a.inner(t);
        }
        static void Add(Buf b, long key, Thing t) { if (b.n == b.key.Length) { Array.Resize(ref b.key, b.n * 2); Array.Resize(ref b.th, b.n * 2); } b.key[b.n] = key; b.th[b.n++] = t; }

        // a short list, or one that isn't kept: every distance worked out, then a heap gives the nearest first (of equally near ones the first in the list)
        static Thing FromList(IEnumerable src, ref Ask a, Buf b)
        {
            fromList++; int i = 0;
            if (src is List<Thing> l) { for (int k = 0; k < l.Count; k++) Take(l[k], k, ref a, b); i = l.Count; } else if (src is List<Pawn> p) { for (int k = 0; k < p.Count; k++) Take(p[k], k, ref a, b); i = p.Count; } else if (src is IList<Thing> q) { for (int k = 0; k < q.Count; k++) Take(q[k], k, ref a, b); i = q.Count; } else foreach (var o in src) Take((Thing)o, i++, ref a, b);
            a.how.sizes += i; var key = b.key; var th = b.th; int n = b.n; for (int k = n / 2 - 1; k >= 0; k--) Down(key, th, k, n);
            while (n > 0) { var t = th[0]; if (Passes(t, ref a)) return t; key = b.key; n--; key[0] = key[n]; th[0] = th[n]; Down(key, th, 0, n); }
            return null;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Take(Thing t, int i, ref Ask a, Buf b)
        {
            if (a.may != null && Out(ref a, t)) return; if (!t.Spawned && !HaulAIUtility.IsInHaulableInventory(t)) return; var c = t.PositionHeld; 
            if (a.fp != null) { int f = Floors.Far2(a.fp, a.ff, t); if ((f < Floors.Far ? f : f - Floors.Far) > a.max2) return; if (f >= Floors.Far && a.open != null && t.Spawned && t.def.category != ThingCategory.Pawn && !Big(t) && Floors.Shut(a.fp, a.open, c.x, c.z)) { shut++; return; } Add(b, (long)f << 32 | (uint)i, t); return; }
            int d = (a.center - c).LengthHorizontalSquared; if ((float)d > a.max2) return;
            if (a.touch != null && t.Spawned && t.def.category != ThingCategory.Pawn && t.def.size.x == 1 && t.def.size.z == 1 && !t.def.hasInteractionCell && !a.touch.Get(c.x, c.z)) { shut++; return; } Add(b, (long)d << 32 | (uint)i, t);
        }
        static void Down(long[] key, Thing[] th, int k, int n)
        {
            long v = key[k]; var t = th[k]; while (true) { int c = 2 * k + 1; if (c >= n) break; if (c + 1 < n && key[c + 1] < key[c]) c++; if (key[c] >= v) break; key[k] = key[c]; th[k] = th[c]; k = c; } key[k] = v; th[k] = t;
        }

        static Thing FromBits(SetMap m, IEnumerable src, ref Ask a, Buf b)
        {
            fromBits++; m.searches++; a.how.sizes += m.Now; var s = m.s; var map = s.map; Bits area = null, home = null, forb = null; if (m.home) { var ha = map.areaManager.Home; home = AreaOf(s, ha); }
            if (a.work && ForbidUtility.CaresAboutForbidden(a.pawn, false, false))
            {
                if ((a.pawn.Faction == Faction.OfPlayer || a.pawn.HostFaction == Faction.OfPlayer)) forb = s.forb;
                if (ForbidUtility.CaresAboutForbidden(a.pawn, true, false)) { var ar = a.pawn.playerSettings?.EffectiveAreaRestrictionInPawnCurrentMap; if (ar != null && ar.TrueCount > 0 && ReferenceEquals(ar.Map, map)) area = AreaOf(s, ar); }
            }
            int px = a.center.x, pz = a.center.z; long fx = Math.Max(px, s.w - 1 - px), fz = Math.Max(pz, s.h - 1 - pz), far = fx * fx + fz * fz; long most = a.max2 >= int.MaxValue ? int.MaxValue : (long)Math.Floor(a.max2); if (far > most) far = most; long lo = -1; var big = m.big;
            for (long r = 12; ; r *= 2)
            {
                long hi = Math.Min(r * r, far); b.n = 0; rounds++; Collect(m.bits, a.touch, big, area, home, forb, px, pz, lo, hi, b, s.w);
                for (int i = 0; i < m.odd.Count; i++) { var t = m.odd[i]; if (!t.Spawned && !HaulAIUtility.IsInHaulableInventory(t)) continue; long d = (a.center - t.PositionHeld).LengthHorizontalSquared; if (d > lo && d <= hi) Add(b, d << 32 | 0x80000000L | (uint)i, null); }
                int n = b.n; if (n > 1) Array.Sort(b.key, 0, n); tilesLeft += n;
                for (int i = 0; i < n;)
                {
                    long d = b.key[i] >> 32; var tie = b.tie; tie.Clear();
                    for (; i < n && b.key[i] >> 32 == d; i++)
                    {
                        uint c = (uint)b.key[i]; if ((c & 0x80000000) != 0) { var o = m.odd[(int)(c & 0x7fffffff)]; if (a.may == null || !Out(ref a, o)) tie.Add(o); continue; } var l = map.thingGrid.ThingsListAtFast((int)c); int x = (int)c % s.w, z = (int)c / s.w; for (int k = 0; k < l.Count; k++) { var t = l[k]; var p = t.Position; if (p.x == x && p.z == z && m.Has(t)) { if (a.may == null || !Out(ref a, t)) tie.Add(t); } }
                    }
                    if (tie.Count == 0) continue; if (tie.Count == 1) { var t = tie[0]; if (Passes(t, ref a)) return t; continue; }
                    // equally near: the one that comes first in the game's list counts
                    ties++; var best = First(src, tie.ToArray(), ref a); if (best != null) return best;
                }
                if (hi >= far) return null; lo = hi;
            }
        }
        // Floors on top of each other: rings around the place itself and around every staircase somebody can come out of, each as much smaller as the way there is long. How far something really is
        // (the shortest of all these ways) is asked for every tile that is found, so the nearest comes first here too; of equally near ones the first in the list.
        static (int x, int z, int z0, int z1, float way)[] exits = new (int, int, int, int, float)[32]; public static long fromFloors;
        static int WayTo(SetMap m, ref Ask a, int x, int z)
        {
            if (m.big == null || !m.big.Get(x, z)) return Floors.Far2(a.fp, a.ff, new IntVec3(x, 0, z)); int least = int.MaxValue; var l = m.s.map.thingGrid.ThingsListAtFast(z * m.s.w + x); for (int k = 0; k < l.Count; k++) { var t = l[k]; var p = t.Position; if (p.x == x && p.z == z && m.Has(t)) least = Math.Min(least, Floors.Far2(a.fp, a.ff, t)); } return least;
        }
        static Thing FromFloors(SetMap m, IEnumerable src, ref Ask a, Buf b)
        {
            fromFloors++; m.searches++; a.how.sizes += m.Now; var s = m.s; var map = s.map; Bits area = null, home = null, forb = null; if (m.home) home = AreaOf(s, map.areaManager.Home);
            if (a.work && ForbidUtility.CaresAboutForbidden(a.pawn, false, false)) { if (a.pawn.Faction == Faction.OfPlayer || a.pawn.HostFaction == Faction.OfPlayer) forb = s.forb; if (ForbidUtility.CaresAboutForbidden(a.pawn, true, false)) { var ar = a.pawn.playerSettings?.EffectiveAreaRestrictionInPawnCurrentMap; if (ar != null && ar.TrueCount > 0 && ReferenceEquals(ar.Map, map)) area = AreaOf(s, ar); } }
            var e = exits; int ne = Floors.Exits(a.fp, a.ff, ref e); exits = e; float far = 0f, most = MathF.Sqrt(Math.Min(a.max2, (float)(Floors.Far - 1))); for (int i = 0; i < ne; i++) { float fx = Math.Max(e[i].x, s.w - 1 - e[i].x), fz = Math.Max(e[i].z - e[i].z0, e[i].z1 - e[i].z); far = Math.Max(far, e[i].way + MathF.Sqrt(fx * fx + fz * fz) + 1f); } if (far > most) far = most; long most2 = (long)Math.Min(a.max2, (float)(Floors.Far - 1));
            long done = -1; float lo = -1f; for (float r = 12f; ; r *= 2f)
            {
                float hi = Math.Min(r, far); long hi2 = hi >= far ? most2 : (long)(hi * hi); b.n = 0; rounds++; for (int i = 0; i < ne; i++) { float q = hi - e[i].way + 0.05f; if (q < 0f) continue; float u = lo - e[i].way - 0.05f; Rows(m.bits, area, home, forb, e[i].x, e[i].z, e[i].z0, e[i].z1, u <= 0f ? -1L : (long)(u * u) - 1, (long)(q * q) + 1, b, s.w); }
                int k = 0; for (int i = 0; i < b.n; i++) { int c = (int)b.key[i], w = WayTo(m, ref a, c % s.w, c / s.w); if (w < Floors.Far && w > done && w <= hi2) b.key[k++] = (long)w << 32 | (uint)c; } b.n = k;
                for (int i = 0; i < m.odd.Count; i++) { var t = m.odd[i]; if (!t.Spawned && !HaulAIUtility.IsInHaulableInventory(t)) continue; int w = Floors.Far2(a.fp, a.ff, t); if (w < Floors.Far && w > done && w <= hi2) Add(b, (long)w << 32 | 0x80000000L | (uint)i, null); }
                var got = Nearest(m, src, ref a, b); if (got != null) return got; if (hi >= far) break; lo = hi; done = hi2;
            }
            // what there is no known way to: asked last, in case there is one after all
            b.n = 0; Rows(m.bits, area, home, forb, a.center.x, a.center.z, 0, s.h - 1, -1, long.MaxValue, b, s.w); { int k = 0; for (int i = 0; i < b.n; i++) { int c = (int)b.key[i], x = c % s.w, z = c / s.w, w = WayTo(m, ref a, x, z); if (w < Floors.Far || w == int.MaxValue || w - Floors.Far > a.max2) continue; if ((m.big == null || !m.big.Get(x, z)) && Floors.Shut(a.fp, a.open, x, z)) { shut++; continue; } b.key[k++] = (long)w << 32 | (uint)c; } b.n = k; }
            for (int i = 0; i < m.odd.Count; i++) { var t = m.odd[i]; if (!t.Spawned && !HaulAIUtility.IsInHaulableInventory(t)) continue; int w = Floors.Far2(a.fp, a.ff, t); if (w >= Floors.Far && w - Floors.Far <= a.max2) Add(b, (long)w << 32 | 0x80000000L | (uint)i, null); } return Nearest(m, src, ref a, b);
        }
        // the tiles that were found, nearest first, and the things on them put to the question
        static Thing Nearest(SetMap m, IEnumerable src, ref Ask a, Buf b)
        {
            var s = m.s; int n = b.n; if (n > 1) Array.Sort(b.key, 0, n); tilesLeft += n; for (int i = 0; i < n;)
            {
                long d = b.key[i] >> 32; var tie = b.tie; tie.Clear(); for (; i < n && b.key[i] >> 32 == d; i++)
                {
                    if (i > 0 && b.key[i] == b.key[i - 1]) continue;      // found from two staircases
                    uint c = (uint)b.key[i]; if ((c & 0x80000000) != 0) { var o = m.odd[(int)(c & 0x7fffffff)]; if (a.may == null || !Out(ref a, o)) tie.Add(o); continue; } var l = s.map.thingGrid.ThingsListAtFast((int)c); int x = (int)c % s.w, z = (int)c / s.w; for (int k = 0; k < l.Count; k++) { var t = l[k]; var p = t.Position; if (p.x == x && p.z == z && m.Has(t) && (a.may == null || !Out(ref a, t))) tie.Add(t); }
                }
                if (tie.Count == 0) continue; if (tie.Count == 1) { var t = tie[0]; if (Passes(t, ref a)) return t; continue; } ties++; var best = First(src, tie.ToArray(), ref a); if (best != null) return best;
            }
            return null;
        }
        // Collect for one floor: only its rows count
        static void Rows(Bits w, Bits area, Bits home, Bits forb, int px, int pz, int z0, int z1, long lo, long hi, Buf b, int width)
        {
            for (int i = 0; i < w.blk.Length; i++) { ulong k = w.blk[i]; if (area != null) k &= area.blk[i]; if (home != null) k &= home.blk[i]; for (; k != 0; k &= k - 1)
            {
                int q = i << 6 | BitOperations.TrailingZeroCount(k), X = q % w.bw << 6, Z = q / w.bw << 6; if (Z > z1 || Z + 63 < z0 || Out(px, pz, X, Z, 64, lo, hi)) continue; blocks++; ulong o = w.box[q]; if (area != null) o &= area.box[q]; if (home != null) o &= home.box[q]; for (; o != 0; o &= o - 1)
                {
                    int j = BitOperations.TrailingZeroCount(o), x0 = X + ((j & 7) << 3), y0 = Z + (j >> 3 << 3); if (y0 > z1 || y0 + 7 < z0 || Out(px, pz, x0, y0, 8, lo, hi)) continue; boxes++; int u = q << 6 | j; ulong v = w.t[u]; if (area != null) v &= area.t[u]; if (home != null) v &= home.t[u]; if (forb != null) v &= ~forb.t[u];
                    for (; v != 0; v &= v - 1) { int c = BitOperations.TrailingZeroCount(v), x = x0 + (c & 7), z = y0 + (c >> 3); if (z < z0 || z > z1) continue; long dx = x - px, dz = z - pz, d = dx * dx + dz * dz; if (d > lo && d <= hi) Add(b, z * width + x, null); }
                }
            } }
        }
        // Somebody or something close by out of a very long list (an animal looks for its herd: 16,000 people and animals on a map of 7000 x 7000; a chair within 32 tiles: 146,000 buildings). Not the list is gone
        // through but the tiles around, ring by ring from the inside; people and animals come from the table of pawns, eight at a time. The nearest first, of equally near ones the first in the list: the same answer.
        static Pawn[] who = new Pawn[4096]; public static long fromTiles, byTable;
        static Thing FromTiles(SetMap m, ref Ask a, Buf b)
        {
            fromTiles++; m.searches++; var s = m.s; var map = s.map; int px = a.center.x, pz = a.center.z; long most = (long)Math.Floor(a.max2), lo = -1; bool table = m.pawns;
            for (long r = table ? 16 : 8; ; r *= 2)
            {
                long hi = Math.Min(r * r, most); int R = (int)Math.Min(r, 64); b.n = 0; rounds++;
                if (table)
                {
                    int k = Benchmark.PawnStates.Around(map, px - R, pz - R, px + R, pz + R, who, int.MaxValue); if (k < 0) table = false; else byTable++;
                    for (int i = 0; i < k; i++) { var c = who[i].Position; who[i] = null; long dx = c.x - px, dz = c.z - pz, d = dx * dx + dz * dz; if (d > lo && d <= hi) Add(b, d << 32 | (uint)(c.z * s.w + c.x), null); }
                }
                int half = 0; if (!table)        // half the width of the circle in this row: wider row by row down to the middle, then narrower again, so no root is needed
                    for (int z = Math.Max(0, pz - R), z1 = Math.Min(s.h - 1, pz + R); z <= z1; z++)
                    {
                        long dz = z - pz, room = hi - dz * dz; if (room < 0) continue; while ((half + 1L) * (half + 1L) <= room) half++; while ((long)half * half > room) half--; for (int x = Math.Max(0, px - half), x1 = Math.Min(s.w - 1, px + half); x <= x1; x++)
                        {
                            long d = dz * dz + (long)(x - px) * (x - px); if (d <= lo) { x = Math.Max(x, px + (px - x) - 1); continue; } var l = map.thingGrid.ThingsListAtFast(z * s.w + x); for (int k = 0; k < l.Count; k++) { var t = l[k]; if (!m.Has(t)) continue; var p = t.Position; if (p.x == x && p.z == z) { Add(b, d << 32 | (uint)(z * s.w + x), null); break; } }
                        }
                    }
                int n = b.n; if (n > 1) Array.Sort(b.key, 0, n); tilesLeft += n;
                for (int i = 0; i < n;)
                {
                    long d = b.key[i] >> 32; var tie = b.tie; tie.Clear();
                    for (; i < n && b.key[i] >> 32 == d; i++)
                    {
                        if (i > 0 && b.key[i] == b.key[i - 1]) continue;      // two of them on one tile
                        int c = (int)(uint)b.key[i], x = c % s.w, z = c / s.w; var l = map.thingGrid.ThingsListAtFast(c); for (int k = 0; k < l.Count; k++) { var t = l[k]; if (!m.Has(t)) continue; var p = t.Position; if (p.x == x && p.z == z && (a.may == null || !Out(ref a, t))) tie.Add(t); }
                    }
                    if (tie.Count == 0) continue; if (tie.Count == 1) { var t = tie[0]; if (Passes(t, ref a)) return t; continue; } ties++; var best = First(m.list, tie.ToArray(), ref a); if (best != null) return best;
                }
                if (hi >= most) return null; lo = hi;
            }
        }
        static readonly Func<HashSet<Thing>, Thing, int> hashIndex = AccessTools.MethodDelegate<Func<HashSet<Thing>, Thing, int>>(AccessTools.Method(typeof(HashSet<Thing>), "FindItemIndex"));
        static Thing First(IEnumerable src, Thing[] g, ref Ask a)
        {
            if (src is HashSet<Thing> h) { var at = new int[g.Length]; for (int i = 0; i < g.Length; i++) { at[i] = hashIndex(h, g[i]); if (at[i] < 0) at[i] = int.MaxValue; } Array.Sort(at, g); foreach (var t in g) if (Passes(t, ref a)) return t; return null; }
            int n = 0; for (int i = 0; i < g.Length; i++) if (Passes(g[i], ref a)) g[n++] = g[i]; if (n < 2) return n == 0 ? null : g[0];
            var sp = CollectionsMarshal.AsSpan((List<Thing>)src); for (int i = 0; i < sp.Length; i++) for (int k = 0; k < n; k++) if (ReferenceEquals(sp[i], g[k])) return g[k]; return g[0];
        }

        // the comparison itself: blocks, then boxes, then tiles; what is left comes with its distance
        static unsafe void Collect(Bits w, Bits touch, Bits big, Bits area, Bits home, Bits forb, int px, int pz, long lo, long hi, Buf b, int width)
        {
            for (int i = 0; i < w.blk.Length; i++)
            {
                ulong k = w.blk[i]; if (touch != null) k &= big != null ? touch.blk[i] | big.blk[i] : touch.blk[i]; if (area != null) k &= area.blk[i]; if (home != null) k &= home.blk[i];
                for (; k != 0; k &= k - 1)
                {
                    int q = i << 6 | BitOperations.TrailingZeroCount(k), X = q % w.bw << 6, Z = q / w.bw << 6; if (Out(px, pz, X, Z, 64, lo, hi)) continue; blocks++;
                    ulong o = w.box[q]; if (touch != null) o &= big != null ? touch.box[q] | big.box[q] : touch.box[q]; if (area != null) o &= area.box[q]; if (home != null) o &= home.box[q];
                    for (; o != 0; o &= o - 1)
                    {
                        int j = BitOperations.TrailingZeroCount(o), x0 = X + ((j & 7) << 3), z0 = Z + (j >> 3 << 3); if (Out(px, pz, x0, z0, 8, lo, hi)) continue; boxes++; int u = q << 6 | j; ulong v = w.t[u]; if (touch != null) v &= big != null ? touch.t[u] | big.t[u] : touch.t[u]; if (area != null) v &= area.t[u]; if (home != null) v &= home.t[u]; if (forb != null) v &= ~forb.t[u];
                        for (; v != 0; v &= v - 1) { int c = BitOperations.TrailingZeroCount(v), x = x0 + (c & 7), z = z0 + (c >> 3); long dx = x - px, dz = z - pz, d = dx * dx + dz * dz; if (d > lo && d <= hi) Add(b, d << 32 | (uint)(z * width + x), null); }
                    }
                }
            }
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool Out(int px, int pz, int x, int z, int len, long lo, long hi)
        {
            long nx = px < x ? x - px : px >= x + len ? px - x - len + 1 : 0, nz = pz < z ? z - pz : pz >= z + len ? pz - z - len + 1 : 0; if (nx * nx + nz * nz > hi) return true;
            long gx = Math.Max(Math.Abs(px - x), Math.Abs(px - x - len + 1)), gz = Math.Max(Math.Abs(pz - z), Math.Abs(pz - z - len + 1)); return gx * gx + gz * gz <= lo;
        }

        // ================================================================ is it the game's answer?
        internal static bool original; public static long compared, different, compareTicks, coins, coinsDifferent; public static string firstDifferent = ""; public static readonly List<string> coinKinds = new List<string>();
        // the game's own search from the same place with the same random numbers ahead, and without the maps. A search whose own check throws dice (which animal of the
        // herd to stay near) can come out differently each time it is asked, and is counted apart
        static void Compare(IntVec3 center, IEnumerable set, float max, Predicate<Thing> v, Thing got, string what, uint seed, uint draws)
        {
            if (!(set is ICollection) && !(set is ICollection<Thing>)) return; long t0 = Stopwatch.GetTimestamp(); uint s1 = randSeed(), d1 = randDraws(); original = true; try
            {
                randSeed() = seed; randDraws() = draws; var g = GenClosest.ClosestThing_Global(center, set, max, v, null, false); compared++; bool dice = randDraws() != draws || d1 != draws;
                if (dice) { coins++; var k = (v.Target != null && v.Target.GetType() == reachT ? rVal(v.Target) : v)?.Method; var n = k == null ? what : k.DeclaringType?.DeclaringType?.Name + "." + k.Name; if (coinKinds.Count < 8 && !coinKinds.Contains(n)) coinKinds.Add(n); if (!ReferenceEquals(g, got)) coinsDifferent++; }
                else if (!ReferenceEquals(g, got)) { different++; if (Playing && different >= 3) Fail("three answers that aren't the game's, the last from " + what); if (firstDifferent == "") { firstDifferent = $"{what}, from {center}: game {Say(g, center)}, here {Say(got, center)}"; Benchmark.PawnTableLog.Line("THE SEARCH DIFFERS: " + firstDifferent); } }
            }
            catch (Exception e) { if (firstDifferent == "") firstDifferent = "comparing failed: " + e; }
            finally { randSeed() = s1; randDraws() = d1; original = false; compareTicks += Stopwatch.GetTimestamp() - t0; SelfCheck.Near.End(); }
        }
        static string Say(Thing t, IntVec3 c) => t == null ? "nothing" : t + " at " + t.PositionHeld + " (" + (t.PositionHeld - c).LengthHorizontalSquared + ")";
        // every map against the game, tile by tile
        public static long mapChecks, mapWrong; public static string firstWrong = "";
        static void Wrong(string w) { mapWrong++; if (Playing) Fail(w); if (firstWrong == "") { firstWrong = w; Benchmark.PawnTableLog.Line("THE MAPS DIFFER: " + w); } }
        public static void Check()
        {
            if (!On) return; foreach (var s in states.ToArray())
            {
                mapChecks++; if (s.accReady && !s.map.regionDirtyer.AnyDirty) { var g = gridOf(s.map.regionGrid); int i = 0; for (int z = 0; z < s.h; z++) for (int x = 0; x < s.w; x++, i++) if (s.acc.walk.Get(x, z) != Walk(g[i])) { Wrong($"walkable, tile {x}, {z}"); break; } var a = s.acc.Wrong(); if (a != null) Wrong("accessible: " + a); }
                for (int z = 0; z < s.h; z++) for (int x = 0; x < s.w; x++) if (s.forb.Get(x, z) != ForbAt(s, x, z)) { if (s.forb.Get(x, z)) Wrong($"forbidden, tile {x}, {z}"); else late++; s.forb.Set(x, z, ForbAt(s, x, z)); }
                foreach (var kv in s.areas) if (kv.Value.bits != null && kv.Value.count == kv.Key.TrueCount) { var g = innerOf(kv.Key); int i = 0; for (int z = 0; z < s.h; z++) for (int x = 0; x < s.w; x++, i++) if (kv.Value.bits.Get(x, z) != g[i]) { Wrong($"area {kv.Key.Label}, tile {x}, {z}"); z = s.h; break; } }
                foreach (var m in s.sets) if (!m.off) { if (m.count != m.Now) { Wrong($"{m.name}: {m.count} known, {m.Now} there"); continue; } var c = new Bits(s.w, s.h); int odd = 0; foreach (var t in m.hash != null ? (IEnumerable<Thing>)m.hash : m.list) if (t.Spawned) c.Set(t.Position.x, t.Position.z, true); else odd++; for (int i = 0; i < c.t.Length; i++) if (c.t[i] != m.bits.t[i]) { Wrong($"{m.name}: box {i} is {m.bits.t[i]:x}, should be {c.t[i]:x}"); break; } if (odd != m.odd.Count) Wrong($"{m.name}: {m.odd.Count} not on the map known, {odd} there"); if (!m.bits.LevelsRight()) Wrong(m.name + ": the levels"); }
            }
        }

        // ================================================================ in and out
        internal static void Fail(string what) { if (Problem != "") return; Problem = what; On = false; Benchmark.PawnTableLog.Line("THE MAP SEARCH FAILED, the game goes on without it: " + what); Log.Warning("[Gone to Plaid] The map search is off: " + what); }
        public static void Install()
        {
            if (Installed) return; Installed = true; var h = new Harmony(Id); HarmonyMethod H(string n, int p = Priority.Last) => new HarmonyMethod(AccessTools.Method(typeof(MapSearch), n)) { priority = p };
            MethodInfo M(Type t, string n, Type[] a = null) { var m = AccessTools.DeclaredMethod(t, n, a); if (m == null) throw new Exception(t.Name + "." + n + " isn't there"); return m; }
            try
            {
                if (!FindClosures()) return;
                h.Patch(M(typeof(RegionAndRoomUpdater), "RegenerateNewRegionsFromDirtyCells"), postfix: H(nameof(AfterRegions))); h.Patch(M(typeof(CompForbiddable), "set_Forbidden"), postfix: H(nameof(ForbiddenSet))); h.Patch(M(typeof(Area), "Set"), postfix: H(nameof(AreaSet))); foreach (var n in new[] { "Invert", "Clear" }) h.Patch(M(typeof(Area), n), postfix: H(nameof(AreaAll)));
                h.Patch(M(typeof(Thing), nameof(Thing.SpawnSetup)), postfix: H(nameof(Spawned))); h.Patch(M(typeof(Thing), nameof(Thing.DeSpawn)), prefix: H(nameof(Leaving), Priority.First), postfix: H(nameof(Left))); foreach (var n in new[] { "Check", "CheckAdd", "TryRemove" }) h.Patch(M(typeof(ListerHaulables), n), postfix: H(nameof(Hauling)));
                swapped = 0; h.Patch(M(typeof(GenClosest), nameof(GenClosest.ClosestThingReachable)), transpiler: H(nameof(Swap))); if (swapped != 1) throw new Exception("the game's nearest search looks different than expected (" + swapped + ")"); h.Patch(AccessTools.Method(typeof(Verse.Game), nameof(Verse.Game.DeinitAndRemoveMap)), prefix: H(nameof(MapGone))); StorageBits.Install(h);   // (PathNotes isn't needed any more: PathSearch keeps its own notes)
            }
            catch (Exception e) { Problem = (e.InnerException ?? e).ToString(); }
        }
        // taken out again, for runs of the base game
        public static void Uninstall() { End(); if (!Installed) return; new Harmony(Id).UnpatchAll(Id); Installed = false; }

        // ================================================================ while somebody plays
        // Started with a game's first tick, ended with the game. A strip of the map and one of the lists are compared with the game every 250 ticks, one search in 512 is
        // done in the game's way as well. If a map is wrong, or three searches came out differently, the game goes on without any of it until the next start.
        internal static bool Playing => On && Benchmark.PawnStates.Mode == 0; static int every => Benchmark.PawnStates.Mode == 0 ? 511 : 63; static int step; static readonly System.WeakReference<Game> playedIn = new System.WeakReference<Game>(null);
        internal static void PlayTick(Game g, int tick)
        {
            if (Benchmark.PawnStates.Mode != 0) return; bool wanted = PlaidMod.Settings.speedMapSearch && Installed && Problem == "" && MapWork.Has(MapWork.Bitmaps); if (!wanted) { if (On) End(); return; }
            if (!playedIn.TryGetTarget(out var was) || !ReferenceEquals(was, g)) { playedIn.SetTarget(g); End(); } if (!On) Begin(); else if (tick % 250 == 0) CheckSome(step++);
        }
        internal static void PlayEnds() { if (Benchmark.PawnStates.Mode == 0) End(); playedIn.SetTarget(null); }
        static void CheckSome(int n)
        {
            foreach (var s in states.ToArray())
            {
                if (!On) return; int rows = Math.Clamp(40000 / s.w, 2, 32), strips = (s.h + rows - 1) / rows, z0 = n % strips * rows, z1 = Math.Min(s.h, z0 + rows); bool walk = s.accReady && !s.map.regionDirtyer.AnyDirty; var g = gridOf(s.map.regionGrid); mapChecks++;
                for (int z = z0; z < z1; z++) for (int x = 0; x < s.w; x++) { if (walk && s.acc.walk.Get(x, z) != Walk(g[z * s.w + x])) { Wrong($"walkable, tile {x}, {z}"); return; } bool f = ForbAt(s, x, z); if (s.forb.Get(x, z) != f) { if (!f) { Wrong($"forbidden, tile {x}, {z}"); return; } late++; s.forb.Set(x, z, true); } }
                if (s.sets.Count == 0) continue; var m = s.sets[n % s.sets.Count]; if (m.off || m.bits == null) continue; if (m.count != m.Now) continue;   // (made anew by the next search)
                for (int z = z0; z < z1; z++) for (int x = 0; x < s.w; x++) { var tl = s.map.thingGrid.ThingsListAtFast(z * s.w + x); bool any = false; for (int k = 0; k < tl.Count && !any; k++) { var t = tl[k]; any = m.Has(t) && t.Position.x == x && t.Position.z == z; } if (any != m.bits.Get(x, z)) { Wrong($"{m.name}: tile {x}, {z} is different"); return; } }
            }
        }
        public static void Begin() { End(); if (!Installed || Problem != "" || Current.Game == null) return; Zero(); On = true; foreach (var m in Find.Maps) Get(m); PathNotes.On = true; Benchmark.PawnTableLog.Line($"the map search is on: {states.Count} maps"); }
        public static void End() { On = PathNotes.On = false; states.Clear(); last = null; DoorGraph.Forget(); StorageBits.Forget(); PathNotes.Forget(); depth = 0; original = false; }
        public static void Zero()
        {
            searches = fromTiles = byTable = fromBits = fromList = toGame = remade = rounds = blocks = boxes = tilesLeft = ties = shut = inSearch = upkeep = regionRounds = regionTiles = forbChanges = areaMade = areaChanges = walkMade = compared = different = hintChecked = hintWrong = coins = coinsDifferent = compareTicks = mapChecks = mapWrong = late = 0; firstDifferent = firstWrong = hintFirst = ""; coinKinds.Clear(); hows.Clear(); foreach (var h in new[] { other, plain }) h.n = h.found = h.tried = h.reach = h.jobs = h.ticks = h.sizes = h.quick = 0; DoorGraph.Zero(); StorageBits.Zero(); PathNotes.Zero();
        }
        public static long searches, fromBits, fromList, toGame, remade, rounds, blocks, boxes, tilesLeft, ties, shut, inSearch, upkeep, regionRounds, regionTiles, forbChanges, areaMade, areaChanges, walkMade, late;
        static double Us(long t) => t * 1e6 / Stopwatch.Frequency;
        public static string Report(long ticks)
        {
            var sb = new StringBuilder("      FINDING THINGS WITH BITMAPS" + (Problem == "" ? "" : "; PROBLEM: " + Problem) + "\n"); double per = Math.Max(1, ticks);
            sb.AppendLine($"        searches {searches:N0} ({searches / per:0.0} a tick), {Us(inSearch) / per:0.0} \u00b5s a tick, {Us(inSearch) / Math.Max(1, searches):0.0} \u00b5s each; {fromBits:N0} with a map, {fromTiles:N0} from the tiles around ({byTable:N0} rings from the table of pawns), {fromList:N0} from a list, {toGame:N0} left to the game; keeping the maps up {Us(upkeep) / per:0.0} \u00b5s a tick (walkable tiles and lists)");
            sb.AppendLine($"        compared with the game's own answer {compared:N0}, different {different}{(firstDifferent == "" ? "" : " (first: " + firstDifferent + ")")}, searches that throw dice {coins:N0} (came out differently {coinsDifferent:N0}{(coinKinds.Count == 0 ? "" : ": " + string.Join(", ", coinKinds))}); comparing took {Us(compareTicks) / 1e6:0.00} s of the run; every tile checked {mapChecks} times, wrong {mapWrong}{(firstWrong == "" ? "" : " (first: " + firstWrong + ")")}, forbidden tiles not marked {late}");
            sb.AppendLine($"        in maps: {rounds:N0} rings, {blocks:N0} blocks and {boxes:N0} boxes opened, {tilesLeft:N0} tiles left to try, {ties:N0} times several equally near; things shut off and never asked about {shut:N0}; made anew {remade}; ruled out at a glance and asked of the game as well {hintChecked:N0}, wrong {hintWrong}{(hintFirst == "" ? "" : " (first: " + hintFirst + ")")}");
            foreach (var h in hows.Values.Concat(new[] { other, plain }).Where(x => x.n > 0).OrderByDescending(x => x.ticks).Take(24)) sb.AppendLine($"          {h.name,-44} {h.n,8:N0} searches, {Us(h.ticks) / per,7:0.0} \u00b5s a tick, {Us(h.ticks) / h.n,7:0.0} \u00b5s each; {h.sizes / (double)h.n,7:0} in the list, {h.quick / (double)h.n,7:0.0} ruled out at a glance, {h.tried / (double)h.n,6:0.0} tried, {h.reach / (double)h.n,6:0.0} ways, {h.jobs / (double)h.n,6:0.0} job checks, found {h.found * 100.0 / h.n:0}%");
            foreach (var s in states)
            {
                sb.AppendLine($"        map {s.w} x {s.h}: {s.Bytes / 1e6:0.0} MB in all; joined parts kept {s.acc.Parts}, tiles changed {s.acc.changes:N0} ({s.acc.opened:N0} opened, {s.acc.closed:N0} closed, {s.acc.atOnce:N0} of them settled by the 8 tiles around), {s.acc.cuts:N0} cut something off, {s.acc.merged:N0} joined parts, {s.acc.floods:N0} floods over {s.acc.floodBoxes:N0} boxes; regions made anew {regionRounds:N0} times ({regionTiles:N0} tiles), forbidden changed {forbChanges:N0}, areas {s.areas.Count} ({areaChanges:N0} tiles changed)");
                foreach (var m in s.sets.OrderByDescending(x => x.searches).Take(20)) sb.AppendLine($"          list \"{m.name}\"{(m.off ? " (not used)" : "")}: {m.Now:N0} things, {m.bits.Count():N0} tiles, {m.searches:N0} searches, {m.changes:N0} changes, made {m.made} times{(m.odd.Count > 0 ? ", in containers " + m.odd.Count : "")}{(m.big != null ? ", large " + m.big.Count() : "")}");
            }
            sb.AppendLine("        " + DoorGraph.Report()); sb.AppendLine("        " + StorageBits.Report(ticks)); sb.AppendLine("        " + PathNotes.Report(ticks)); return sb.ToString();
        }
    }

    static class MapSearchPlay
    {
        [HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
        static class Patch_Tick { [HarmonyPriority(Priority.First - 50)] static void Prefix(TickManager __instance) { var g = Current.Game; if (g != null) MapSearch.PlayTick(g, __instance.TicksGame); } }
        [HarmonyPatch(typeof(Verse.Profile.MemoryUtility), nameof(Verse.Profile.MemoryUtility.ClearAllMapsAndWorld))]
        static class Patch_GameEnds { static void Prefix() => MapSearch.PlayEnds(); }
    }
}
