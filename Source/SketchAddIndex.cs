using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Sketch.Add (how ruins, ancient structures and other generated buildings are drawn up before they are placed)
    // checks every piece already in the sketch twice for each piece added: "is it already in?" (List.Contains) and,
    // for a building, "does it overlap one it replaces?" (a loop over every building in the sketch). A ruin of a few
    // thousand pieces does millions of these; on one recorded escape pod map it was 3.9 s of the 61 s map generation.
    // Here each sketch gets an index of its pieces and of which cells its buildings cover. Add then does exactly what the
    // game's Add does, in the same order, using the index for those two questions. The index is only trusted while the
    // sketch's lists are exactly as the index last saw them (the change counter every List keeps); anything else that
    // changes a sketch (clearing, rotating, moving, recaching, loading) makes it rebuild on the next Add.
    public static class SketchAddIndex
    {
        sealed class Index
        {
            public List<SketchEntity> ents; public List<SketchBuildable> builds;
            public int entsVersion = -1, buildsVersion = -1;
            public readonly HashSet<SketchEntity> set = new HashSet<SketchEntity>();
            public readonly Dictionary<IntVec3, List<SketchBuildable>> cells = new Dictionary<IntVec3, List<SketchBuildable>>();
            public void AddCells(SketchBuildable b) { foreach (var c in b.OccupiedRect) { if (!cells.TryGetValue(c, out var l)) cells[c] = l = new List<SketchBuildable>(1); l.Add(b); } }
            public void RemoveCells(SketchBuildable b, CellRect r) { foreach (var c in r) if (cells.TryGetValue(c, out var l)) { l.Remove(b); if (l.Count == 0) cells.Remove(c); } }
        }
        static readonly ConditionalWeakTable<Sketch, Index> indexes = new ConditionalWeakTable<Sketch, Index>();
        static readonly AccessTools.FieldRef<Sketch, List<SketchEntity>> entitiesOf = AccessTools.FieldRefAccess<Sketch, List<SketchEntity>>("entities");
        static readonly AccessTools.FieldRef<Sketch, List<SketchBuildable>> buildablesOf = AccessTools.FieldRefAccess<Sketch, List<SketchBuildable>>("cachedBuildables");
        static readonly AccessTools.FieldRef<Sketch, Dictionary<IntVec3, SketchTerrain>> terrainAtOf = AccessTools.FieldRefAccess<Sketch, Dictionary<IntVec3, SketchTerrain>>("terrainAt");
        static readonly AccessTools.FieldRef<List<SketchEntity>, int> entsVer = AccessTools.FieldRefAccess<List<SketchEntity>, int>("_version");
        static readonly AccessTools.FieldRef<List<SketchBuildable>, int> buildsVer = AccessTools.FieldRefAccess<List<SketchBuildable>, int>("_version");
        static readonly Action<Sketch, SketchEntity> addToCache = AccessTools.MethodDelegate<Action<Sketch, SketchEntity>>(AccessTools.Method(typeof(Sketch), "AddToCache"));
        public static long fast, rebuilds;
        [ThreadStatic] static int busy;
        static bool On => PlaidMod.Settings == null || PlaidMod.Settings.speedSketchAdd;

        static bool InSync(Index ix, Sketch s)
        {
            var e = entitiesOf(s); var b = buildablesOf(s);
            return ReferenceEquals(ix.ents, e) && ReferenceEquals(ix.builds, b) && ix.entsVersion == entsVer(e) && ix.buildsVersion == buildsVer(b) && ix.set.Count == e.Count;
        }
        static void Stamp(Index ix, Sketch s) { ix.entsVersion = entsVer(ix.ents); ix.buildsVersion = buildsVer(ix.builds); }

        static Index Sync(Sketch s)
        {
            var ix = indexes.GetValue(s, _ => new Index());
            if (InSync(ix, s)) return ix;
            ix.ents = entitiesOf(s); ix.builds = buildablesOf(s);
            if (ix.ents == null || ix.builds == null) return null;
            ix.set.Clear(); ix.cells.Clear();
            foreach (var e in ix.ents) ix.set.Add(e);
            if (ix.set.Count != ix.ents.Count) { ix.ents = null; return null; }   // the same piece twice: leave it to the game
            foreach (var b in ix.builds) ix.AddCells(b);
            Stamp(ix, s); rebuilds++;
            return ix;
        }

        [HarmonyPatch(typeof(Sketch), nameof(Sketch.Add), new[] { typeof(SketchEntity), typeof(bool) })]
        static class Patch_Add
        {
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(Sketch __instance, SketchEntity entity, bool wipeIfCollides, ref bool __result)
            {
                if (!On || entity == null || addToCache == null || busy > 0) return true;
                busy++;
                try
                {
                    var ix = Sync(__instance); if (ix == null) return true;
                    if (ix.set.Contains(entity)) { __result = true; return false; }
                    if (wipeIfCollides) __instance.WipeColliding(entity);
                    else if (__instance.WouldCollide(entity)) { __result = false; return false; }
                    if (entity is SketchTerrain st && terrainAtOf(__instance).TryGetValue(st.pos, out var old)) __instance.Remove(old);
                    if (entity is SketchBuildable sb)
                    {
                        ix = Sync(__instance); if (ix == null) return Fallback(__instance, entity, sb);
                        var rect = sb.OccupiedRect;
                        List<SketchBuildable> hit = null; HashSet<SketchBuildable> seen = null;
                        foreach (var c in rect)
                        {
                            if (!ix.cells.TryGetValue(c, out var l)) continue;
                            foreach (var b in l)
                            {
                                seen ??= new HashSet<SketchBuildable>(); if (!seen.Add(b)) continue;
                                (hit ??= new List<SketchBuildable>()).Add(b);
                            }
                        }
                        if (hit != null)
                        {
                            // every one this replaces is removed, as the game's loop does; the order they go in leaves the same sketch
                            foreach (var b in hit)
                                if (b.OccupiedRect.Overlaps(rect) && GenSpawn.SpawningWipes(sb.Buildable, b.Buildable, false)) __instance.Remove(b);
                        }
                    }
                    ix = Sync(__instance);
                    entitiesOf(__instance).Add(entity);
                    addToCache(__instance, entity);
                    if (ix != null)
                    {
                        ix.set.Add(entity);
                        if (entity is SketchBuildable nb && ix.builds.Count > 0 && ReferenceEquals(ix.builds[ix.builds.Count - 1], nb)) ix.AddCells(nb);
                        else if (entity is SketchBuildable) { ix.ents = null; }   // the cache did something unexpected: rebuild next time
                        if (ix.ents != null) Stamp(ix, __instance);
                    }
                    fast++;
                    __result = true;
                    return false;
                }
                finally { busy--; }
            }

            // what the game does from the building step on, when the index can't be used
            static bool Fallback(Sketch s, SketchEntity entity, SketchBuildable sb)
            {
                var builds = buildablesOf(s);
                for (int i = builds.Count - 1; i >= 0; i--)
                    if (sb.OccupiedRect.Overlaps(builds[i].OccupiedRect) && GenSpawn.SpawningWipes(sb.Buildable, builds[i].Buildable, false)) s.Remove(builds[i]);
                entitiesOf(s).Add(entity); addToCache(s, entity);
                return false;
            }
        }

        // keep the index in step when a piece is removed
        [HarmonyPatch(typeof(Sketch), nameof(Sketch.Remove), new[] { typeof(SketchEntity) })]
        static class Patch_Remove
        {
            static void Prefix(Sketch __instance, SketchEntity entity, out (bool sync, CellRect rect) __state)
            {
                __state = (false, default);
                if (!On || entity == null || !indexes.TryGetValue(__instance, out var ix) || !InSync(ix, __instance)) return;
                __state = (true, entity is SketchBuildable b ? b.OccupiedRect : default);
            }
            static void Postfix(Sketch __instance, SketchEntity entity, bool __result, (bool sync, CellRect rect) __state)
            {
                if (!__state.sync || !indexes.TryGetValue(__instance, out var ix)) return;
                if (__result) { ix.set.Remove(entity); if (entity is SketchBuildable b) ix.RemoveCells(b, __state.rect); }
                Stamp(ix, __instance);
            }
        }

        public static string Summary() => $"Sketch building (ruins and other structures): pieces added through the index {fast:N0}, index rebuilt {rebuilds:N0}";
    }
}
