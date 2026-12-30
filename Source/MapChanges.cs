using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace GoneToPlaid
{
    // Where on the map did something change, and when? The map is cut into boxes of 8 x 8 tiles (the boxes of the bitmaps). Every change takes the
    // next number, and the box remembers the number of its last change, one row of numbers for each kind of change. Who has worked something out
    // keeps the number of that moment; it still holds as long as no box it looked at has a later one. So any number of parts can use the same rows
    // without knowing of each other, and nobody has to be told anything.
    public static class MapChanges
    {
        public const int Looks = 0, Ways = 1, Kinds = 2;      // what a tile looks like (things, floor, roof, pollution, storage); which region it belongs to
        public sealed class State { public Map map; public int w, h, bw, bh; public int[][] at = new int[Kinds][]; public int now => clock; public int rooms; public readonly Dictionary<IntVec3, BeautyTiles.Memo> beauty = new Dictionary<IntVec3, BeautyTiles.Memo>(); public EnemiesNear.Walk[] walks; public List<Thing> targets; }
        static readonly ConditionalWeakTable<Map, State> states = new ConditionalWeakTable<Map, State>(); static State last; static int clock = 1;
        // (one row of numbers for all maps, so a number means the same everywhere; before it runs out everything begins anew)
        static int Next() { if (++clock < int.MaxValue - 8) return clock; clock = 1; Forget(); return clock; }
        public static long told;
        public static void Zero() => told = 0;
        public static State Of(Map m)
        {
            var s = last; if (s != null && ReferenceEquals(s.map, m)) return s; if (m == null) return null; if (states.TryGetValue(m, out s)) return last = s;
            if (m.cellIndices.NumGridCells == 0) return null; s = new State { map = m, w = m.Size.x, h = m.Size.z, walks = new EnemiesNear.Walk[(int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(m.cellIndices.NumGridCells / 1500, 4096, 1 << 16))] }; s.bw = (s.w + 7) >> 3; s.bh = (s.h + 7) >> 3; for (int k = 0; k < Kinds; k++) s.at[k] = new int[s.bw * s.bh]; states.Add(m, s); return last = s;
        }
        static State Known(Map m) { var s = last; if (s != null && ReferenceEquals(s.map, m)) return s; return m != null && !ModCompat.Preview && states.TryGetValue(m, out s) ? s : null; }
        public static void Forget() { last = null; states.Clear(); BeautyTiles.Forget(); }
        internal static void CameAll(Map m, int[] tile, int n) { if (Known(m) == null) return; int w = m.Size.x; for (int q = 0; q < n; q++) Tile(m, Looks, new IntVec3(tile[q] % w, 0, tile[q] / w)); }
        public static void Tile(Map m, int kind, IntVec3 c) { var s = Known(m); if (s == null || (uint)c.x >= (uint)s.w || (uint)c.z >= (uint)s.h) return; told++; s.at[kind][(c.z >> 3) * s.bw + (c.x >> 3)] = Next(); }
        public static void Rect(Map m, int kind, CellRect r) { var s = Known(m); if (s == null) return; told++; int n = Next(); var a = s.at[kind]; for (int z = Math.Max(0, r.minZ) >> 3, z1 = Math.Min(s.h - 1, r.maxZ) >> 3; z <= z1; z++) for (int x = Math.Max(0, r.minX) >> 3, x1 = Math.Min(s.w - 1, r.maxX) >> 3; x <= x1; x++) a[z * s.bw + x] = n; }
        public static void All(Map m, int kind) { var s = Known(m); if (s != null) Array.Fill(s.at[kind], Next()); }
        // nothing of this kind changed in these tiles since then?
        public static bool Same(State s, int kind, int x0, int z0, int x1, int z1, int since)
        {
            var a = s.at[kind]; x0 = Math.Max(0, x0) >> 3; z0 = Math.Max(0, z0) >> 3; x1 = Math.Min(s.w - 1, x1) >> 3; z1 = Math.Min(s.h - 1, z1) >> 3; for (int z = z0; z <= z1; z++) { int i = z * s.bw; for (int x = x0; x <= x1; x++) if (a[i + x] > since) return false; } return true;
        }

        [HarmonyPatch]
        static class Patch_Things
        {
            static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(ThingGrid), nameof(ThingGrid.Register)); yield return AccessTools.Method(typeof(ThingGrid), nameof(ThingGrid.Deregister)); }
            static void Postfix(ThingGrid __instance, Thing t) { if (last == null && t?.def == null || !BeautyUtility.BeautyRelevant(t.def.category)) return; if (t.def.size.x == 1 && t.def.size.z == 1) Tile(__instance.map, Looks, t.Position); else Rect(__instance.map, Looks, t.OccupiedRect()); }
        }
        [HarmonyPatch]
        static class Patch_Floor
        {
            static IEnumerable<MethodBase> TargetMethods() { foreach (var n in new[] { "SetTerrain", "SetUnderTerrain", "RemoveTopLayer", "SetFoundation", "RemoveFoundation", "SetTempTerrain", "RemoveTempTerrain", "RemoveGravshipTerrainUnsafe" }) foreach (var m in typeof(TerrainGrid).GetMethods(AccessTools.all).Where(x => x.Name == n && x.GetParameters().Length > 0 && x.GetParameters()[0].ParameterType == typeof(IntVec3))) yield return m; }
            static void Postfix(TerrainGrid __instance, IntVec3 __0) => Tile(__instance.map, Looks, __0);
        }
        [HarmonyPatch(typeof(RoofGrid), nameof(RoofGrid.SetRoof))]
        static class Patch_Roof
        {
            // (the game counts the room's open tiles again while it changes the roof: the number kept for this region has to be gone before that, not after)
            static void Prefix(RoofGrid __instance, IntVec3 c) { if (c.InBounds(__instance.map)) OpenRoofNumbers.Changed(__instance.map, c); }
            static void Postfix(RoofGrid __instance, IntVec3 c) { var m = __instance.map; Tile(m, Looks, c); OpenRoofNumbers.Changed(m, c); }
        }
        [HarmonyPatch(typeof(PollutionGrid), nameof(PollutionGrid.SetPolluted))]
        static class Patch_Pollution { static readonly AccessTools.FieldRef<PollutionGrid, Map> mapOf = AccessTools.FieldRefAccess<PollutionGrid, Map>("map"); static void Postfix(PollutionGrid __instance, IntVec3 __0) { var m = mapOf(__instance); Tile(m, Looks, __0); PlantsFast.GroundChanged(m, __0); } }
        [HarmonyPatch]
        static class Patch_Storage { static IEnumerable<MethodBase> TargetMethods() { foreach (var n in new[] { "Notify_AddedCell", "Notify_LostCell" }) yield return AccessTools.Method(typeof(SlotGroup), n); } static void Postfix(SlotGroup __instance, IntVec3 __0) => Tile(__instance.parent?.Map, Looks, __0); }
        [HarmonyPatch]
        static class Patch_Fog { static IEnumerable<MethodBase> TargetMethods() { foreach (var m in AccessTools.GetDeclaredMethods(typeof(FogGrid))) if (m.Name == "Refog" || m.Name == "SetAllFogged") yield return m; } static readonly AccessTools.FieldRef<FogGrid, Map> mapOf = AccessTools.FieldRefAccess<FogGrid, Map>("map"); static void Postfix(FogGrid __instance) => All(mapOf(__instance), Looks); }
        // rooms were put together anew: the same region can belong to another room
        [HarmonyPatch(typeof(RegionAndRoomUpdater), "CreateOrUpdateRooms")]
        static class Patch_Rooms { static void Postfix(RegionAndRoomUpdater __instance) { var s = Known(__instance.map); if (s != null) s.rooms++; } }
        // every tile whose region is made anew is in the list of dirty tiles
        [HarmonyPatch(typeof(RegionAndRoomUpdater), "RegenerateNewRegionsFromDirtyCells")]
        static class Patch_Regions { static void Prefix(RegionAndRoomUpdater __instance) { var m = __instance.map; var s = Known(m); if (s == null) return; var d = m.regionDirtyer.DirtyCells; told++; int n = Next(); var a = s.at[Ways]; if (d.Count > s.w * s.h / 4) { Array.Fill(a, n); return; } foreach (var c in d) if ((uint)c.x < (uint)s.w && (uint)c.z < (uint)s.h) a[(c.z >> 3) * s.bw + (c.x >> 3)] = n; } }
    }

    // "Are enemies nearby?" Every pawn asks every 100 ticks, and walks through up to 24 regions for it, though mostly there is no enemy anywhere near.
    // Where such a walk leads only depends on the region it begins in, so the tiles it covers are kept until a region in them is made anew. If nobody
    // in these tiles can be an enemy the answer is no without a walk. Otherwise the game's walk decides.
    public static class EnemiesNear
    {
        public sealed class Walk { public int region, regions, since, x0, z0, x1, z1; }
        public static long asked, calm, kept, compared, differ; public static bool Off, Every; internal static int turn;
        internal static void Wrong(Pawn p, int regions, Thing enemy)
        {
            if (differ++ == 0) { string more = ""; try { var root = p.Position.GetRegion(p.Map, (RegionType)14); var w = root == null ? null : MapChanges.Of(p.Map)?.walks is Walk[] all ? all[(root.id * 31 + regions) & all.Length - 1] : null; more = $" ({p.def.defName} of {p.Faction?.def.defName ?? "nobody"} at {p.Position}: {Benchmark.PawnStates.Seen(p)}; the enemy: {enemy} ({enemy?.def.defName}, {enemy?.def.size}) of {enemy?.Faction?.def.defName ?? "nobody"} at {enemy?.Position}: {Benchmark.PawnStates.Seen(enemy)}; {regions} regions, tiles looked at {w?.x0},{w?.z0} to {w?.x1},{w?.z1})"; } catch (Exception e) { more = " (" + e.Message + ")"; }
                Log.Warning("[Gone to Plaid] An enemy near " + p + " was missed" + more + "; enemies nearby are looked for the game's way from now on."); }
            if (!Every) Off = true;
        }
        public static void Zero() => asked = calm = kept = compared = differ = 0;
        public static bool Calm(Pawn pawn, int regions)
        {
            if (Off || !MapWork.Has(MapWork.Near) || pawn?.Map == null || !UnityData.IsInMainThread) return false; var m = pawn.Map; asked++; var root = pawn.Position.GetRegion(m, (RegionType)14); if (root == null) return false; var s = MapChanges.Of(m); if (s == null) return false;
            ref var w = ref s.walks[(root.id * 31 + regions) & s.walks.Length - 1]; if (w == null || w.region != root.id || w.regions != regions || !MapChanges.Same(s, MapChanges.Ways, w.x0 - 1, w.z0 - 1, w.x1 + 1, w.z1 + 1, w.since))
            {
                var n = w ?? new Walk(); n.region = root.id; n.regions = regions; n.since = s.now; n.x0 = n.z0 = int.MaxValue; n.x1 = n.z1 = int.MinValue; box = n; RegionTraverser.BreadthFirstTraverse(pawn.Position, m, enter, look, regions, (RegionType)14); box = null; w = n;
            }
            else kept++;
            // things are listed in the regions they touch as well, so one tile more to each side
            int x0 = w.x0 - 1, z0 = w.z0 - 1, x1 = w.x1 + 1, z1 = w.z1 + 1; if (Benchmark.PawnStates.CalmIn(pawn, x0, z0, x1, z1) != 1) return false; var others = Others(s); for (int i = 0; i < others.Count; i++) { var t = others[i]; var r = t.OccupiedRect(); if (r.maxX >= x0 && r.minX <= x1 && r.maxZ >= z0 && r.minZ <= z1 && t.HostileTo(pawn)) return false; }
            calm++; return true;
        }
        static Walk box; static readonly TraverseParms all = TraverseParms.For((TraverseMode)1, (Danger)3, false, false, false, true, false); static readonly RegionEntryPredicate enter = (a, b) => b.Allows(all, false); static readonly RegionProcessor look = r => { var e = r.extentsClose; var n = box; n.x0 = Math.Min(n.x0, e.minX); n.z0 = Math.Min(n.z0, e.minZ); n.x1 = Math.Max(n.x1, e.maxX); n.z1 = Math.Max(n.z1, e.maxZ); return false; };
        // whatever can be attacked and isn't a pawn (turrets and the like)
        static readonly AccessTools.FieldRef<AttackTargetsCache, HashSet<IAttackTarget>> allOf = AccessTools.FieldRefAccess<AttackTargetsCache, HashSet<IAttackTarget>>("allTargets"); static readonly AccessTools.FieldRef<AttackTargetsCache, Map> mapOf = AccessTools.FieldRefAccess<AttackTargetsCache, Map>("map");
        static List<Thing> Others(MapChanges.State s) { if (s.targets == null) { s.targets = new List<Thing>(); foreach (var t in allOf(s.map.attackTargetsCache)) if (!(t is Pawn) && t.Thing != null) s.targets.Add(t.Thing); } return s.targets; }
        [HarmonyPatch]
        static class Patch_Targets { static IEnumerable<MethodBase> TargetMethods() { foreach (var n in new[] { "RegisterTarget", "DeregisterTarget" }) yield return AccessTools.Method(typeof(AttackTargetsCache), n); } static void Postfix(AttackTargetsCache __instance, IAttackTarget __0) { if (__0 is Pawn) return; var s = MapChanges.Of(mapOf(__instance)); if (s != null) s.targets = null; } }
        public static string Report(long ticks) => $"enemies nearby: asked {asked:N0}, no without a walk {calm:N0}, the tiles known {kept:N0}{(compared > 0 ? $"; compared {compared:N0}, different {differ}" : "")}";
    }

    // How many tiles of a room have no roof: counted once for each region and kept until a roof in it changes. A district is the sum of its regions.
    public static class OpenRoofNumbers
    {
        const int Slots = 1 << 16; static readonly int[] who = new int[Slots]; static readonly short[] open = new short[Slots]; static bool used; public static long asked, regions, counted; public static bool Off;
        public static void Forget() { if (used) { Array.Clear(who); used = false; } } public static void Zero() => asked = regions = counted = 0;
        public static void Changed(Map m, IntVec3 c) { if (!used || m?.regionGrid == null) return; var r = m.regionGrid.regionGrid[c.z * m.cellIndices.SizeX + c.x]; if (r != null && who[r.id & Slots - 1] == r.id + 1) who[r.id & Slots - 1] = 0; }
        public static int Open(Region r)
        {
            int s = r.id & Slots - 1; if (who[s] == r.id + 1) return open[s]; var m = r.Map; var g = m.regionGrid.regionGrid; var roofs = TileNumbers.Roofs(m); int w = m.cellIndices.SizeX, n = 0; var e = r.extentsClose; for (int z = e.minZ; z <= e.maxZ; z++) for (int i = z * w + e.minX, k = z * w + e.maxX; i <= k; i++) if (ReferenceEquals(g[i], r) && roofs[i] == null) n++;
            counted++; used = true; who[s] = r.id + 1; open[s] = (short)n; return n;
        }
        // (for the snapshots: is a number kept for this region, and which?)
        internal static bool Kept(Region r, out int n) { int s = r.id & Slots - 1; n = open[s]; return used && who[s] == r.id + 1; }
        public static int Count(List<Region> l, int stopAt) { asked++; int n = 0; for (int i = 0; i < l.Count && n < stopAt; i++) { regions++; n += Open(l[i]); } return n; }
        public static string Report(long ticks) => $"tiles without a roof: asked {asked:N0}, {regions / (double)Math.Max(1, asked):0.0} regions each, regions counted {counted:N0}";
    }
}
