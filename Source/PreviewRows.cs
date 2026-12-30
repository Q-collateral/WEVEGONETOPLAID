using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Map Preview beside As above, So below II: a preview is made as tall as the real map, with all floors on top of each other (16 floors of 1000 x 1000 are 16 million tiles), because the ground floor's hills
    // and rivers depend on where it lies in there. The picture only shows the ground floor. Steps and features that work tile by tile, each tile for itself, only do the rows that are shown here (and some around
    // them). Whatever looks at the map as a whole (caves, the largest cavern, landforms) still gets everything, and so does all that comes before it. Which is which is read from the code itself.
    public static class PreviewRows
    {
        internal const int First = 64, Around = 64; public static bool Off; public static long previews, tilesLeft, tilesAll, listsLeft, unsure; public static string lastWhy = ""; static bool looked, inside; static string why = ""; static MethodInfo bandRows;
        static readonly AccessTools.FieldRef<TerrainPatchMaker, Verse.Noise.ModuleBase> noiseOf = AccessTools.FieldRefAccess<TerrainPatchMaker, Verse.Noise.ModuleBase>("noise"); static readonly AccessTools.FieldRef<TerrainPatchMaker, Map> mapOf = AccessTools.FieldRefAccess<TerrainPatchMaker, Map>("currentlyInitializedForMap");
        delegate bool Shown(IntVec2 size, out int from, out int rows); static Shown shown;
        [ThreadStatic] static Plan plan; [ThreadStatic] static bool only; internal static bool Only => only;
        internal static void Zero() { previews = tilesLeft = tilesAll = listsLeft = unsure = 0; }
        public static string Report() => why != "" ? "; previews of maps with floors: " + why : previews == 0 ? "" : $"; previews of maps with floors {previews}: {tilesLeft:N0} of {tilesAll:N0} tiles of floors nobody sees left out{(lastWhy == "" ? "" : " (last time done as a whole: " + lastWhy + ")")}{(unsure > 0 ? ", order of patches of ground not sure " + unsure + " times" : "")}";

        internal static void PutIn(Harmony h)
        {
            if (!PlaidMod.Settings.speedMaking) return; var cells = AccessTools.PropertyGetter(typeof(Map), nameof(Map.AllCells)); if (inside && Harmony.GetPatchInfo(cells)?.Owners.Contains(h.Id) != true) inside = looked = false; if (looked) return;
            var c = AccessTools.TypeByName("AsAboveSoBelow.MapPreviewCompat"); if (c == null || AccessTools.TypeByName("MapPreview.MapPreviewGenerator") == null) return; looked = true; why = "";
            try
            {
                bandRows = AccessTools.DeclaredMethod(c, "TryBandRows", new[] { typeof(IntVec2), typeof(int).MakeByRefType(), typeof(int).MakeByRefType() }); if (bandRows == null || !bandRows.IsStatic || bandRows.ReturnType != typeof(bool)) { why = "this version of As above, So below II isn't known"; return; }
                // only while that mod cuts the picture to the ground floor (it puts that in itself, perhaps later than now)
                var cut = AccessTools.PropertyGetter(AccessTools.TypeByName("MapPreview.MapPreviewResult"), "TexCoords"); if (cut == null || Harmony.GetPatchInfo(cut)?.Owners.Contains("astryl.asabovesobelow") != true) { why = "the picture may show other floors"; looked = false; return; }
                shown = AccessTools.MethodDelegate<Shown>(bandRows); h.Patch(cells, prefix: new HarmonyMethod(typeof(PreviewRows), nameof(Cells)) { priority = Priority.First }); inside = true;
            }
            catch (Exception e) { inside = false; why = (e.InnerException ?? e).Message; Log.Warning("[Gone to Plaid] Previews of maps with floors: " + why + ". They are made as a whole."); }
        }
        static bool Cells(Map __instance, ref IEnumerable<IntVec3> __result) { if (!only) return true; var p = plan; if (p == null || !ReferenceEquals(p.map, __instance)) return true; __result = p.Walk(); return false; }

        // ---------------------------------------------------------------- what is done as a whole, and what only where it is seen
        sealed class Plan
        {
            public Map map; public int first = First, z0, z1; public HashSet<(object, int)> rows = new HashSet<(object, int)>(); public List<TerrainPatchMaker> makers; public bool soil = true;
            public IEnumerable<IntVec3> Walk()
            {
                int w = map.Size.x, h = map.Size.z; int a = Math.Min(first, z0); for (int z = 0; z < a; z++) for (int x = 0; x < w; x++) yield return new IntVec3(x, 0, z);
                if (makers != null) { int open = 0; foreach (var m in makers) if (noiseOf(m) == null || mapOf(m) != map) open++; if (open > 1 && Ordered(makers) == false) unsure++; }
                for (int z = z0; z < z1; z++) for (int x = 0; x < w; x++) yield return new IntVec3(x, 0, z);
            }
        }
        // patches of ground draw their noise by lot when they are asked the first time. Without limits for the soil they are always asked in the order of their list
        static bool Ordered(List<TerrainPatchMaker> l) { for (int i = 0; i < l.Count - 1; i++) if (l[i].minFertility > -100f || l[i].maxFertility < 100f) return false; return true; }

        // the preview begins: steps as they will run (kind 0: a step, 4: what a feature does after height and soil, 3: after the ground)
        // (looked at when the first step starts: until then other mods may still change what is done)
        static readonly AccessTools.FieldRef<List<GenStepWithParams>> stepsNow = AccessTools.StaticFieldRefAccess<List<GenStepWithParams>>(AccessTools.Field(typeof(MapGenerator), "tmpGenSteps")); [ThreadStatic] static Map coming; internal static void Coming(Map m) { if (inside && !Off) coming = m; }
        static string note = "";
        static void Begin(Map m)
        {
            note = ""; coming = null; var steps = stepsNow(); plan = null; only = false; if (!inside || Off || m == null || m.Size.y != 1 || !shown(new IntVec2(m.Size.x, m.Size.z), out int from, out int rows) || rows <= 0 || from < 0 || from + rows > m.Size.z || rows * 2 > m.Size.z) return; previews++;
            try
            {
                var p = new Plan { map = m, z0 = Math.Max(0, from - Around), z1 = Math.Min(m.Size.z, from + rows + Around) }; var order = new List<(object who, int kind, string whole)>(); string stop = null; var muts = m.TileInfo.Mutators.Select(x => x.Worker).Where(x => x != null).ToList(); bool mixed = MapGenUtility.IsMixedBiome(m);
                // Geological Landforms works its landforms out for a map of one floor, on the lowest rows; As above, So below II lifts them to the ground floor from there. So those rows are needed too
                foreach (var w in muts) if (LandformsFast.IsLandform(w)) { p.first = Math.Min(m.Size.z, rows + Around); if (LandformsFast.Biomes(w)) mixed = true; }
                foreach (var s in steps)
                {
                    var g = s.def.genStep; if (g is GenStep_ElevationFertility || g is GenStep_Terrain) { order.Add((g, 0, g.GetType() != typeof(GenStep_ElevationFertility) && g.GetType() != typeof(GenStep_Terrain) ? "a step of its own kind" : mixed && g is GenStep_Terrain ? "more than one biome" : Whole(g.GetType(), "Generate", m))); continue; }
                    if (g.GetType() == typeof(GenStep_MutatorPostElevationFertility) || g.GetType() == typeof(GenStep_MutatorPostTerrain)) { int k = g is GenStep_MutatorPostTerrain ? 3 : 4; foreach (var w in muts) order.Add((w, k, LandformsFast.IsLandform(w) && LandformsFast.InRows ? k == 4 && LandformsFast.Biomes(w) ? "a landform with more than one biome" : null : Whole(w.GetType(), k == 3 ? "GeneratePostTerrain" : "GeneratePostElevationFertility", m))); continue; }
                    // its biome variants: other ground for tiles that meet conditions, each tile for itself
                    if (g.GetType().FullName == "GeologicalLandforms.GenStep_BiomeVariants") { order.Add((g, 0, VariantsKnown(g.GetType()) ? null : "biome variants of a version this mod doesn't know")); continue; }
                    if (g.GetType().Name == "PreviewTextureGenStep") continue; stop = "a step this mod doesn't know: " + (s.def.defName ?? g.GetType().Name); break;
                }
                if (stop != null) { lastWhy = note = stop; return; } int last = order.FindLastIndex(o => o.whole != null); lastWhy = last < 0 ? "" : order[last].who.GetType().Name + ", " + order[last].whole; for (int i = last + 1; i < order.Count; i++) p.rows.Add((order[i].who, order[i].kind)); p.soil = last < 0 || order[last].kind != 4 || order.Take(last + 1).Any(o => o.kind == 0 ? o.whole != null : Soil(o.who.GetType())); plan = p;
            }
            catch (Exception e) { plan = null; lastWhy = note = e.Message; Log.Warning("[Gone to Plaid] A preview of a map with floors is made as a whole: " + e); }
        }
        // for the list of times: which floors were worked out
        internal static string Note() { var p = plan; return p == null ? inside && !Off && note != "" ? " [all floors: " + note + "]" : "" : lastWhy == "" ? " [only the floor that is shown]" : " [all floors up to " + lastWhy.Substring(0, Math.Min(90, lastWhy.IndexOf(',') is int c && c > 0 ? c : lastWhy.Length)) + "]"; }
        internal static void End() { note = ""; plan = null; coming = null; only = false; }
        internal static bool Start(object who, int kind)
        {
            if (coming != null) Begin(coming); var p = plan; if (p == null || only || !p.rows.Contains((who, kind))) return false; long all = (long)p.map.Size.x * p.map.Size.z; tilesAll += all; tilesLeft += all - (long)p.map.Size.x * (p.z1 - p.z0 + Math.Min(p.first, p.z0));
            p.makers = kind == 0 && who is GenStep_Terrain ? p.map.Biome.terrainPatchMakers : kind == 3 ? (who as TileMutatorWorker)?.def?.terrainPatchMakers : null; only = true; return true;
        }
        internal static void Stop() => only = false;
        // the rows a loop over height or soil is about now. Soil is only needed as a whole when something that looks at the whole map asks for it
        internal static bool Rows(Map m, bool ofSoil, ref int a0, ref int a1, ref int b0, ref int b1) { var p = plan; if (p == null || !ReferenceEquals(p.map, m) || !only && !(ofSoil && !p.soil)) return false; a0 = 0; a1 = Math.Min(p.first, p.z0); b0 = p.z0; b1 = p.z1; return true; }
        // the same as a list, for landforms; null: all of them
        internal static int[] Lines(int w, int h) { var p = plan; if (p == null || !only || p.map.Size.x != w || p.map.Size.z != h) return null; int a = Math.Min(p.first, p.z0); var l = new int[a + p.z1 - p.z0]; for (int i = 0; i < l.Length; i++) l[i] = i < a ? i : i - a + p.z0; return l; }
        static readonly Dictionary<Type, bool> variants = new Dictionary<Type, bool>(); static bool VariantsKnown(Type t) { lock (variants) { if (!variants.TryGetValue(t, out bool b)) { var m = AccessTools.DeclaredMethod(t, "Generate"); variants[t] = b = m != null && IslandsFast.Print(m) == VariantsCode && !(Harmony.GetPatchInfo(m)?.Owners.Any(o => !Mine(o)) ?? false); } return b; } }
        internal const ulong VariantsCode = 0x7a80603f7a7ec78d;
        // the rows of the picture that anybody sees
        internal static bool Seen(int w, int h, out int from, out int to) { from = 0; to = h; if (!inside || Off || !shown(new IntVec2(w, h), out int a, out int n) || n <= 0 || a < 0 || a + n > h) return false; from = a; to = a + n; return true; }
        internal static bool Tall(Map m) => inside && !Off && ModCompat.Preview && m != null && shown(new IntVec2(m.Size.x, m.Size.z), out _, out _);

        // ---------------------------------------------------------------- reading the code
        static readonly Dictionary<(Type, string), string> known = new Dictionary<(Type, string), string>(); internal static void Forget() { lock (known) known.Clear(); }
        const string Fine = "";
        // null: tile by tile; otherwise what speaks against it
        static string Whole(Type t, string name, Map map)
        {
            string s; lock (known) if (!known.TryGetValue((t, name), out s)) known[(t, name)] = s = Look(t, name);
            return s == Fine ? null : s.StartsWith("?") ? Depends(s, map) : s;
        }
        // does what a feature does after height and soil have to do with the soil?
        static bool Soil(Type t) { lock (known) { if (!known.TryGetValue((t, "soil"), out var s)) known[(t, "soil")] = s = Asks(AccessTools.Method(t, "GeneratePostElevationFertility", new[] { typeof(Map) }), t, 0, new HashSet<MethodBase>()) || Harmony.GetPatchInfo(AccessTools.Method(t, "GeneratePostElevationFertility", new[] { typeof(Map) }))?.Owners.Any(o => !Mine(o)) == true ? "yes" : "no"; return s == "yes"; } }
        static bool Asks(MethodBase m, Type actual, int depth, HashSet<MethodBase> on)
        {
            m = Real(m, actual); var n = Name(m); if (n == "MapGenerator.get_Fertility" || n == "MapGenerator.FloatGridNamed" || n.StartsWith("TerrainGrid.") || n.StartsWith("FertilityGrid.") || n == "GridsUtility.GetFertility" || n == "GridsUtility.GetTerrain" || n.StartsWith("MapGenUtility.")) return true; if (n == "MapGenerator.get_Elevation" || n == "MapGenerator.get_Caves" || never.Contains(n) || n.StartsWith("Log.")) return false;
            var space = m.DeclaringType?.Namespace ?? ""; if (space.StartsWith("System") || space.StartsWith("UnityEngine") || space.StartsWith("Unity") || Noise(m.DeclaringType) || !on.Add(m)) return false; if (depth > 9 || m.IsAbstract || m.GetMethodBody() == null) return true;
            foreach (var i in PatchProcessor.GetOriginalInstructions(m)) if (i.operand is MethodBase x && x.DeclaringType != null && !numbers.Contains(x.DeclaringType.Name) && !typeof(Def).IsAssignableFrom(x.DeclaringType) && x.DeclaringType.Name != "Find" && x.DeclaringType.Namespace != "RimWorld.Planet" && x.DeclaringType != typeof(MapGenFloatGrid) && Asks(x, x.DeclaringType.IsAssignableFrom(actual) ? actual : x.DeclaringType, depth + 1, on)) return true; return false;
        }
        // Biomes! Core looks after height and soil whether the biome is one of its islands or valleys
        static string Depends(string s, Map map) { var x = map?.Biome?.modExtensions; return x != null && x.Any(e => e.GetType().FullName == "BiomesCore.DefModExtensions.BiomesMap") ? s.Substring(1) : null; }
        internal static string Look(Type t, string name)
        {
            var m = AccessTools.Method(t, name, name == "Generate" ? new[] { typeof(Map), typeof(GenStepParams) } : new[] { typeof(Map) }); if (m == null) return "not found"; made = null; var r = Judge(m, t, 0, false, new HashSet<MethodBase>()); if (r != null) return r; string maybe = Fine;
            var i = Harmony.GetPatchInfo(m); if (i != null) foreach (var p in i.Prefixes.Concat(i.Postfixes).Concat(i.Finalizers))
                {
                    if (Mine(p.owner)) continue; var q = p.PatchMethod; if (q.DeclaringType?.Assembly.GetName().Name == "BiomesCore" && t == typeof(GenStep_ElevationFertility)) { maybe = "?" + q.DeclaringType.Name + " of Biomes! Core"; continue; }
                    r = Judge(q, q.DeclaringType, 0, false, new HashSet<MethodBase>()); if (r != null) return "changed by " + p.owner + ": " + r;
                }
            if (i != null && i.Transpilers.Any(p => !Mine(p.owner))) return "changed by " + i.Transpilers.First(p => !Mine(p.owner)).owner; return maybe;
        }
        static bool Mine(string owner) => Optimizations.IsMine(owner) || owner == "astryl.asabovesobelow";

        static readonly HashSet<string> numbers = new HashSet<string> { "Mathf", "Math", "MathF", "IntVec3", "IntVec2", "Vector2", "Vector3", "Single", "Double", "Int32", "Boolean", "SimpleCurve", "GenMath", "Nullable`1", "Func`2", "Predicate`1", "Object", "String", "Type", "ModsConfig" };
        // what one tile is asked, and what is put there (Map Preview lets nothing appear on the map of a preview: things that would be put there cost nothing and change nothing)
        static readonly HashSet<string> tile = new HashSet<string>
        {
            "GenSpawn.Spawn", "ModuleBase.GetValue", "MapGenFloatGrid.get_Item", "MapGenFloatGrid.set_Item", "TerrainGrid.SetTerrain", "TerrainGrid.TerrainAt", "TerrainGrid.BaseTerrainAt", "RoofGrid.SetRoof", "RoofGrid.RoofAt", "RoofGrid.Roofed", "FertilityGrid.FertilityAt", "GridsUtility.GetTerrain", "GridsUtility.GetEdifice", "GridsUtility.GetFertility", "GridsUtility.GetRoof", "GridsUtility.Roofed",
            "GenStep_RocksFromGrid.RockDefAt", "TerrainPatchMaker.TerrainAt", "TerrainThreshold.TerrainAtValue", "IntRange.Lerped", "FloatRange.Includes", "FloatRange.LerpThroughRange", "MapGenUtility.BiomeAt", "MixedBiomeMapComponent.GetBiomeAt", "TerrainDef.Named", "Thing.Destroy", "Thing.get_Position", "GenGrid.InBounds", "CellIndices.CellToIndex", "ThingDef.get_Fillage",
            "Map.get_TileInfo", "Map.get_Tile", "Map.get_Biome", "Map.get_Size", "Map.get_Center", "Map.get_MixedBiomeComp", "Tile.get_Mutators", "TileMutatorDef.get_Worker", "MapGenerator.get_Elevation", "MapGenerator.get_Fertility", "MapGenerator.get_Caves", "IEnumerator.MoveNext", "IEnumerator`1.get_Current", "IEnumerable`1.GetEnumerator", "IDisposable.Dispose", "List`1.GetEnumerator", "List`1.get_Item", "List`1.get_Count", "Enumerator.get_Current", "Enumerator.MoveNext", "Def.HasModExtension", "Def.GetModExtension", "Enumerable.Any", "GenCollection.Any", "Dictionary`2.get_Item", "Dictionary`2.TryGetValue", "Log.Error", "Log.ErrorOnce", "Log.Warning"
        };
        // what may come before and after the tiles: numbers drawn by lot and noise made of them
        static readonly HashSet<string> around = new HashSet<string>
        {
            "NoiseDebugUI.StoreNoiseRender", "NoiseDebugUI.set_RenderSize", "NoiseDebugUI.StoreTexture", "Pathing.DisableIncrementalScope", "TerrainPatchMaker.Cleanup", "RoofCollapseCellsFinder.RemoveBulkCollapsingRoofs", "RoofCollapseCellsFinder.CheckAndRemoveCollpsingRoofs", "Enumerable.FirstOrDefault", "GenCollection.FirstOrDefault", "Tile.get_HillinessForElevationGen", "Tile.get_WaterCovered", "Tile.get_IsCoastal", "World.CoastDirectionAt", "World.CoastAngleAt", "Find.get_World", "Find.get_WorldGrid", "GenList.NullOrEmpty", "WaterInfo.get_Map", "Map.get_AllCells"
        };
        static readonly HashSet<string> harmless = new HashSet<string> { "MapGenUtility.debug_WarnedMissingTerrain" };
        static readonly HashSet<string> lists = new HashSet<string> { "RimWorld.GenStep_Terrain.Generate", "RimWorld.TileMutatorWorker_River.GeneratePostTerrain" };      // (they collect rocks they take away, for the roofs)
        static string Name(MethodBase m) { var n = m.DeclaringType?.Name ?? "?"; return n + "." + m.Name; }
        static bool Noise(Type t) => t?.Namespace == "Verse.Noise" || t?.Name == "MapNoiseUtility"; static bool Lot(MethodBase m) => m.DeclaringType == typeof(Rand) || m.DeclaringType == typeof(FloatRange) || m.DeclaringType == typeof(IntRange);
        static int Local(CodeInstruction c) { var n = c.opcode.Name; if (!n.StartsWith("ldloc") && !n.StartsWith("stloc")) return -1; if (c.operand is LocalBuilder l) return l.LocalIndex; if (c.operand is LocalVariableInfo v) return v.LocalIndex; if (c.operand is IConvertible k) return k.ToInt32(null); return n.Length > 6 && char.IsDigit(n[n.Length - 1]) ? n[n.Length - 1] - '0' : -1; }

        // one: only for the tile it is given
        static string Judge(MethodBase m, Type actual, int depth, bool one, HashSet<MethodBase> on)
        {
            if (depth > 6) return "too deep"; if (!on.Add(m)) return null; if (m.GetMethodBody() == null) return Name(m) + " has no code"; List<CodeInstruction> c; try { c = PatchProcessor.GetOriginalInstructions(m); } catch (Exception e) { return Name(m) + ": " + e.Message; }
            var at = new Dictionary<Label, int>(); for (int i = 0; i < c.Count; i++) foreach (var l in c[i].labels) at[l] = i; var inLoop = new bool[c.Count];
            if (!one) for (int i = 0; i < c.Count; i++)
                {
                    if (!(c[i].operand is MethodInfo g) || g.Name != "get_AllCells" || g.DeclaringType != typeof(Map)) continue; if (i + 2 >= c.Count || !(c[i + 1].operand is MethodInfo e) || e.Name != "GetEnumerator") return "uses the tiles of the map in another way"; int it = Local(c[i + 2]); if (it < 0) return "uses the tiles of the map in another way";
                    int end = -1; for (int k = i + 3; k + 1 < c.Count; k++) if (Local(c[k]) == it && c[k].opcode.Name.StartsWith("ldloc") && c[k + 1].operand is MethodInfo mv && mv.Name == "MoveNext") { end = k; break; } if (end < 0) return "a loop that isn't understood";
                    int from = i + 3; for (int k = from; k < end; k++) inLoop[k] = true; var put = new HashSet<int>();
                    for (int k = from; k < end; k++)
                    {
                        var n = c[k].opcode.Name; if (n == "stsfld" || n == "stfld" || n == "ret") return "keeps something from tile to tile"; if (c[k].operand is Label to && at.TryGetValue(to, out int go) && (go < from || go > end)) return "stops in the middle"; if (c[k].operand is Label[] more && more.Any(x => at[x] < from || at[x] > end)) return "stops in the middle";
                        int v = Local(c[k]); if (v < 0 || v == it) continue; if (n.StartsWith("stloc") || n.StartsWith("ldloca")) put.Add(v);
                    }
                    foreach (var v in put)
                    {
                        // within the loop it is set before it is read, and nobody reads it behind the loop before it is set again
                        for (int k = from; k < end; k++) if (Local(c[k]) == v) { if (c[k].opcode.Name.StartsWith("ldloc") && !c[k].opcode.Name.StartsWith("ldloca")) return "counts from tile to tile"; break; }
                        for (int k = end + 1; k < c.Count; k++) if (Local(c[k]) == v) { if (c[k].opcode.Name.StartsWith("ldloc") && !c[k].opcode.Name.StartsWith("ldloca")) return "counts tiles"; break; }
                    }
                }
            for (int i = 0; i < c.Count; i++)
            {
                bool each = one || inLoop[i]; if (one && (c[i].opcode == OpCodes.Stsfld || c[i].opcode == OpCodes.Stfld) && !(c[i].operand is FieldInfo kept && (kept.DeclaringType?.Name.StartsWith("<>c") == true && (kept.IsStatic || kept.DeclaringType.DeclaringType == m.DeclaringType && !m.DeclaringType.Name.StartsWith("<>c")) || harmless.Contains(kept.DeclaringType?.Name + "." + kept.Name)))) return Name(m) + " keeps something"; if (!(c[i].operand is MethodBase x)) continue; string n = Name(x), r;
                // a small function without anything of its surroundings (a filter for a list)
                if (c[i].opcode == OpCodes.Ldftn) { if (x.DeclaringType.Name == "<>c") { if ((r = Judge(x, x.DeclaringType, depth + 1, each, on)) != null) return r; } else if (each) { if (!one || (r = Judge(x, x.DeclaringType, depth + 1, true, on)) != null) return one ? n : "calls something at a tile that isn't known: " + n; } else if ((r = Blind(x, x.DeclaringType, depth + 1, null, on)) != null) return r; continue; }
                if (x.DeclaringType.Name.StartsWith("<>c") && x.IsConstructor && (one || !each)) continue;
                if (numbers.Contains(x.DeclaringType?.Name ?? "") || tile.Contains(n)) { if (!each && Reads(n)) return "looks at single tiles: " + n; continue; }
                if (typeof(Def).IsAssignableFrom(x.DeclaringType) && x.Name.StartsWith("get_")) continue; if (each && n == "List`1.Add" && lists.Contains(m.DeclaringType.FullName + "." + m.Name)) continue;
                if (!each && (around.Contains(n) || Noise(x.DeclaringType) || Lot(x))) continue; if (each && Lot(x)) return "draws by lot for each tile";
                // a function of its own, or one of the game's small ones
                var y = c[i].opcode == OpCodes.Callvirt ? Real(x, actual) : x; bool own = y.DeclaringType != null && y.DeclaringType.IsAssignableFrom(actual), game = y.DeclaringType?.Assembly == typeof(Map).Assembly && (y.IsStatic || !y.IsVirtual);
                if (!each && !(own && Loops(y))) { if ((r = Blind(y, own ? actual : Made(c, x) ?? y.DeclaringType, depth + 1, c, on)) != null) return n + ": " + r; continue; }
                if (!own && !game) return "calls " + n; if ((r = Judge(y, own ? actual : y.DeclaringType, depth + 1, each, on)) != null) return n + ": " + r;
                var pi = Harmony.GetPatchInfo(y); if (pi != null) { foreach (var p in pi.Prefixes.Concat(pi.Postfixes).Concat(pi.Finalizers)) if (!Mine(p.owner)) { r = Judge(p.PatchMethod, p.PatchMethod.DeclaringType, depth + 1, each, on); if (r != null) return n + " changed by " + p.owner + ": " + r; } if (pi.Transpilers.Any(p => !Mine(p.owner))) return n + " changed by " + pi.Transpilers.First(p => !Mine(p.owner)).owner; }
            }
            return null;
        }
        [ThreadStatic] static List<Type> made; static MethodBase Real(MethodBase x, Type actual) { if (made != null && x.IsVirtual) foreach (var t in made) if (x.DeclaringType.IsAssignableFrom(t) && (actual.IsAssignableFrom(t) || !x.DeclaringType.IsAssignableFrom(actual))) { actual = t; break; } return Real0(x, actual); }
        static MethodBase Real0(MethodBase x, Type actual) => x.IsVirtual && x is MethodInfo && x.DeclaringType.IsAssignableFrom(actual) ? AccessTools.Method(actual, x.Name, x.GetParameters().Select(p => p.ParameterType).ToArray()) ?? x : x;
        static bool Loops(MethodBase m) { try { return m.GetMethodBody() != null && PatchProcessor.GetOriginalInstructions(m).Any(c => c.operand is MethodInfo g && (g.Name == "get_AllCells" || g.DeclaringType == m.DeclaringType && g.Name == m.Name && c.opcode == OpCodes.Call)); } catch { return true; } }
        // a step made on the spot: what kind
        static Type Made(List<CodeInstruction> c, MethodBase x) { Type t = null; foreach (var i in c) if (i.opcode == OpCodes.Newobj && i.operand is ConstructorInfo k && x.DeclaringType.IsAssignableFrom(k.DeclaringType)) { if (t != null && t != k.DeclaringType) return null; t = k.DeclaringType; } if (t != null && !t.IsAbstract && typeof(GenStep).IsAssignableFrom(t)) (made = made ?? new List<Type>()).Add(t); return t; }

        // does it look at heights, soil or ground at all? (buildings don't count: a preview has none, nobody puts the rocks there)
        static bool Reads(string n) => n == "MapGenFloatGrid.get_Item" || n == "TerrainGrid.TerrainAt" || n == "TerrainGrid.BaseTerrainAt" || n == "GridsUtility.GetTerrain" || n == "GridsUtility.GetFertility" || n == "FertilityGrid.FertilityAt" || n == "Map.get_AllCells" || n == "FloodFiller.FloodFill" || n == "GenGrid.Standable" || n == "GenGrid.Walkable" || n == "MapGenUtility.GetNaturalTerrainAt";
        static readonly HashSet<string> never = new HashSet<string> { "GenSpawn.Spawn", "ThingMaker.MakeThing", "GenStep_RocksFromGrid.GetResourceBlotchesPer10KCellsForMap", "Sketch.get_OccupiedRect", "MapGenerator.get_Elevation", "MapGenerator.get_Fertility", "MapGenerator.get_Caves", "MapGenFloatGrid.set_Item", "GenStep_ScatterLumpsMineable.Generate" };      // (lumps of ore only look for rock that stands there)
        static string Blind(MethodBase m, Type actual, int depth, List<CodeInstruction> from, HashSet<MethodBase> on)
        {
            m = Real(m, actual); var n = Name(m); if (Reads(n)) return "looks at " + n; if (never.Contains(n) || n.StartsWith("Log.")) return null; var space = m.DeclaringType?.Namespace ?? ""; if (space.StartsWith("System") || space.StartsWith("UnityEngine") || Noise(m.DeclaringType) || Lot(m) || !on.Add(m)) return null; if (depth > 9) return "too deep: " + n;
            if (m.IsAbstract || m.GetMethodBody() == null) return "calls " + n; List<CodeInstruction> c; try { c = PatchProcessor.GetOriginalInstructions(m); } catch (Exception e) { return n + ": " + e.Message; }
            foreach (var i in c)
            {
                if (i.operand is FieldInfo f && (f.DeclaringType == typeof(MapGenFloatGrid) || f.DeclaringType == typeof(TerrainGrid) && f.Name.EndsWith("Grid")) && i.opcode != OpCodes.Stfld) return "looks into " + f.DeclaringType.Name; if (!(i.operand is MethodBase x) || x.DeclaringType == null) continue;
                if (numbers.Contains(x.DeclaringType.Name) || typeof(Def).IsAssignableFrom(x.DeclaringType) || x.DeclaringType.Name == "Find" || x.DeclaringType.Namespace == "RimWorld.Planet") continue; bool own = x.DeclaringType.IsAssignableFrom(actual); var r = Blind(x, own ? actual : Made(c, x) ?? x.DeclaringType, depth + 1, c, on); if (r != null) return n + ": " + r;
            }
            return null;
        }
    }
}
