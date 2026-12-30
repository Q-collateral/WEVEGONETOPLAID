using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GoneToPlaid
{
    // Geological Landforms (and the biome mods that build on it) works a landform out tile by tile: hills, soil, caves and ground, each a tree of functions of the place. The functions only read.
    // So all cores ask them, and what they said is put down in the same order as before. The one part that isn't like that is the ground in patches: its noise is drawn by lot when somebody asks
    // for it the first time. Tiles that need it are noted; it is made for the first of them in order, as before, and the others follow on all cores.
    public static class LandformsFast
    {
        public static long atOnce, singles, patchy, asked, wrong; public static double ms; public static bool Off; static string why = ""; static bool looked, inside, stopped;
        internal static void Zero() { atOnce = singles = patchy = asked = 0; ms = 0; }
        public static string Report() => !inside ? (why == "" ? "" : "; landforms: " + why) : atOnce + singles == 0 ? "" : $"; landforms worked out by all cores {atOnce:N0} tiles ({ms:0} ms), {patchy:N0} of them with ground in patches, one after the other {singles:N0}{(why == "" ? "" : " (" + why + ")")}; looked at again {asked:N0}, wrong {wrong}";

        // put in once, when everybody's code is there
        internal static void PutIn(Harmony h)
        {
            if (!PlaidMod.Settings.speedMaking) return; if (inside && Harmony.GetPatchInfo(tpm)?.Owners.Contains(h.Id) != true) { inside = looked = false; } if (looked) return; var t = AccessTools.TypeByName("GeologicalLandforms.TileMutatorWorker_Landform"); if (t == null) return; looked = true; why = "";
            try
            {
                var b = AccessTools.DeclaredMethod(t, "ApplyBuffered"); var a = b?.GetParameters(); tpm = AccessTools.DeclaredMethod(t, "TpmTerrainAt"); var q = tpm?.GetParameters();
                if (b == null || b.IsStatic || !b.IsGenericMethodDefinition || a.Length != 3 || a[0].ParameterType != typeof(IntVec3) || tpm == null || tpm.IsStatic || tpm.ReturnType != typeof(TerrainDef) || q.Length != 4 || q[0].ParameterType != typeof(Map) || q[1].ParameterType != typeof(IntVec3) || q[2].ParameterType != typeof(BiomeDef) || q[3].ParameterType != typeof(float)) { why = "this version of Geological Landforms isn't known"; return; }
                askPatch = (Func<object, Map, IntVec3, BiomeDef, float, TerrainDef>)Caller(tpm); found = 0; foreach (var n in new[] { "GeneratePostElevationFertility", "GeneratePostTerrain" }) h.Patch(AccessTools.DeclaredMethod(t, n), transpiler: new HarmonyMethod(typeof(LandformsFast), nameof(Instead)));
                h.Patch(tpm, prefix: new HarmonyMethod(typeof(LandformsFast), nameof(Patchy)) { priority = Priority.First }); inside = found > 0; if (!inside) why = "this version of Geological Landforms isn't known";
            }
            catch (Exception e) { inside = false; why = (e.InnerException ?? e).Message; Log.Warning("[Gone to Plaid] Landforms on all cores: " + why + ". Geological Landforms works them out itself."); }
        }
        static int found; static MethodInfo tpm; static Func<object, Map, IntVec3, BiomeDef, float, TerrainDef> askPatch;
        static Delegate Caller(MethodInfo m) { var d = new DynamicMethod("askPatch", typeof(TerrainDef), new[] { typeof(object), typeof(Map), typeof(IntVec3), typeof(BiomeDef), typeof(float) }, typeof(LandformsFast).Module, true); var g = d.GetILGenerator(); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Castclass, m.DeclaringType); g.Emit(OpCodes.Ldarg_1); g.Emit(OpCodes.Ldarg_2); g.Emit(OpCodes.Ldarg_3); g.Emit(OpCodes.Ldarg_S, (byte)4); g.Emit(OpCodes.Call, m); g.Emit(OpCodes.Ret); return d.CreateDelegate(typeof(Func<object, Map, IntVec3, BiomeDef, float, TerrainDef>)); }
        static IEnumerable<CodeInstruction> Instead(IEnumerable<CodeInstruction> code)
        {
            foreach (var c in code) { if ((c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt) && c.operand is MethodInfo m && m.Name == "ApplyBuffered" && m.IsGenericMethod) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(LandformsFast), nameof(Buffered)).MakeGenericMethod(m.GetGenericArguments()); found++; } yield return c; }
        }

        // tiles whose ground may lie in patches, while the others are worked out
        struct Tile_ { public int i; public float fert; public BiomeDef biome; } sealed class Later { public Tile_[] list = new Tile_[1024]; public int n, now; public object self; public Map map; public BiomeDef last; public List<BiomeDef> biomes = new List<BiomeDef>(); public bool several; }
        [ThreadStatic] static Later later;
        static bool Patchy(object __instance, Map __0, IntVec3 __1, BiomeDef __2, float __3, ref TerrainDef __result) { var l = later; if (l == null) return true; if (l.n == l.list.Length) Array.Resize(ref l.list, l.n * 2); ref var t = ref l.list[l.n++]; t.i = l.now; t.fert = __3; t.biome = __2; if (!ReferenceEquals(__2, l.last)) { l.last = __2; if (!l.biomes.Contains(__2)) l.biomes.Add(__2); } if (l.self == null) { l.self = __instance; l.map = __0; } else if (l.self != __instance || l.map != __0) l.several = true; __result = null; return false; }

        // for previews of maps with floors (PreviewRows)
        static AccessTools.FieldRef<object, object> formOf; static MethodInfo biomeGrid;
        internal static bool InRows => inside && !stopped && !Off; internal static bool IsLandform(TileMutatorWorker w) => inside && w != null && w.GetType() == tpm.DeclaringType;
        // does this landform say which biome is where? (then there is more than one, and that is worked out for the whole map)
        internal static bool Biomes(TileMutatorWorker w) { try { if (formOf == null) { var f = AccessTools.Field(w.GetType(), "Landform"); biomeGrid = AccessTools.PropertyGetter(f.FieldType, "OutputBiomeGrid"); formOf = AccessTools.FieldRefAccess<object, object>(f); } var l = formOf(w); return l != null && (biomeGrid == null || biomeGrid.Invoke(l, null) != null); } catch (Exception) { return true; } }

        // zs: the rows that are worked out, in order. All of them, but for a preview only those somebody sees. Tiles are counted column by column within these rows
        public static void Buffered<T>(object self, IntVec3 size, Func<IntVec3, T> f, Action<IntVec3, T> put)
        {
            int w = size.x; var zs = PreviewRows.Lines(w, size.z); int h = zs != null ? zs.Length : size.z, n = w * h; if (zs == null) { zs = new int[h]; for (int z = 0; z < h; z++) zs[z] = z; } var v = new T[n]; bool done = false;
            if (Making.OnHere && !Making.OffHere && !Off && !stopped && n >= 10000)
            {
                if (!Known(f, out string no)) why = no;
                else
                {
                    var sw = Stopwatch.StartNew(); _ = MapGenerator.Elevation; _ = MapGenerator.Fertility; _ = MapGenerator.Caves;      // (made when they are asked for the first time)
                    try
                    {
                        v[0] = f(new IntVec3(0, 0, zs[0])); var notes = new List<Later>(); WorkScheduler.For(w, 1, (a, b) =>
                        {
                            var mine = new Later(); later = mine; try { for (int x = a; x < b; x++) for (int z = 0, i = x * h; z < h; z++, i++) { if (i == 0) continue; mine.now = i; v[i] = f(new IntVec3(x, 0, zs[z])); } } finally { later = null; } if (mine.n > 0) lock (notes) notes.Add(mine);
                        });
                        done = true; if (notes.Count > 0) { notes.Sort((p, q) => p.list[0].i.CompareTo(q.list[0].i)); Patches(notes, (TerrainDef[])(object)v, w, h, zs); }
                        // the same function again for a few of them
                        for (int k = 0; k < 24; k++) { int i = (int)((uint)(k * 7919 + 13) * 2654435761u % (uint)n); var g = f(new IntVec3(i / h, 0, zs[i % h])); asked++; if (!EqualityComparer<T>.Default.Equals(g, v[i])) { wrong++; stopped = true; done = false; why = "asked twice it gave two answers"; Log.Warning($"[Gone to Plaid] Landforms on all cores: at {i / h}, {i % h} {v[i]} instead of {g}. Geological Landforms works them out itself from now on."); break; } }
                    }
                    catch (Exception e) { done = false; stopped = true; why = (e.InnerException ?? e).Message; Log.Warning("[Gone to Plaid] Landforms on all cores: " + e + "\nGeological Landforms works them out itself from now on."); }
                    if (done) { atOnce += n; ms += sw.Elapsed.TotalMilliseconds; }
                }
            }
            if (!done) { singles += n; for (int x = 0, i = 0; x < w; x++) for (int z = 0; z < h; z++) v[i++] = f(new IntVec3(x, 0, zs[z])); }
            for (int x = 0, i = 0; x < w; x++) for (int z = 0; z < h; z++) put(new IntVec3(x, 0, zs[z]), v[i++]);
        }

        // ------------------------------------------------------------------------------------------------------------
        // Ground in patches (TpmTerrainAt): the first one of the biome's makers of patches that has something for this tile.
        static readonly AccessTools.FieldRef<TerrainPatchMaker, Verse.Noise.ModuleBase> NoiseOf = AccessTools.FieldRefAccess<TerrainPatchMaker, Verse.Noise.ModuleBase>("noise"); static bool lookedMakers, othersMakers;
        static unsafe void Patches(List<Later> notes, TerrainDef[] v, int w, int h, int[] zs)
        {
            int n = 0; foreach (var l in notes) n += l.n; var all = new Tile_[n]; { int at = 0; foreach (var l in notes) { Array.Copy(l.list, 0, all, at, l.n); at += l.n; } } patchy += n; var self = notes[0].self; var map = notes[0].map; var biomes = notes.SelectMany(l => l.biomes).Distinct().ToList(); var makers = biomes.SelectMany(b => b.terrainPatchMakers).Distinct().ToList();
            void Game(int k) { ref var t = ref all[k]; if (askPatch(self, map, new IntVec3(t.i / h, 0, zs[t.i % h]), t.biome, t.fert) is { } got) v[t.i] = got; } if (notes.Any(l => l.several || l.self != self || l.map != map)) throw new Exception("two landforms at once");
            if (!lookedMakers) { lookedMakers = true; othersMakers = Optimizations.OthersPatch(AccessTools.Method(typeof(TerrainPatchMaker), nameof(TerrainPatchMaker.TerrainAt))); }
            if (othersMakers || makers.Any(m => m.minSize > 0)) { why = othersMakers ? "another mod changes ground in patches" : "patches of a smallest size"; for (int k = 0; k < n; k++) Game(k); return; }
            var mutators = map.TileInfo.Mutators.ToList(); if (mutators.Any(m => m.preventPatches)) return; bool noPonds = mutators.Any(m => m.preventsPondGeneration);
            // each time round: the first one that is open asks the game (which makes the noise it needs), then all for which nothing is missing any more
            var open = Enumerable.Range(0, n).ToArray(); int from = 0; var tables = new Dictionary<TerrainPatchMaker, float[]>(); var sorts = biomes.ToDictionary(b => b, b => b.terrainPatchMakers.Where(m => !(noPonds && m.isPond)).ToArray()); for (int round = 0; from < open.Length; round++)
            {
                Game(open[from++]); if (round > 60) { for (; from < open.Length; from++) Game(open[from]); return; }
                foreach (var m in makers) if (NoiseOf(m) is { } x && m.currentlyInitializedForMap == map && !tables.ContainsKey(m))
                {
                    if (!Noise(x, 0)) { why = "the noise of the patches isn't known"; for (; from < open.Length; from++) Game(open[from]); return; }
                    // most of the map asks: row by row, many tiles at a time
                    float[] t = null; if (NoiseWide.On && open.Length - from > w * h / 4 && Making.NoiseBands.Plain(x, 0)) { t = GC.AllocateUninitializedArray<float>(w * h); WorkScheduler.For(h, 1, (a, b) => { fixed (float* o = t) for (int z = a; z < b; z++) NoiseWide.Row(x, 0, zs[z], w, o + z * w); }); } tables[m] = t;
                }
                var kinds = sorts.ToDictionary(k => k.Key, k => k.Value.Select(m => tables.TryGetValue(m, out var t) ? t : null).ToArray()); var ready = sorts.ToDictionary(k => k.Key, k => k.Value.Select(m => tables.ContainsKey(m)).ToArray());
                var missing = new List<(int first, List<int> l)>(); int start = from; WorkScheduler.For(open.Length - start, 512, (a, b) =>
                {
                    List<int> no = null; BiomeDef was = null; TerrainPatchMaker[] ms = null; float[][] ts = null; bool[] rs = null; for (int q = a; q < b; q++)
                    {
                        int k = open[start + q]; ref var t = ref all[k]; int x = t.i / h, z = t.i % h; float fert = t.fert; if (!ReferenceEquals(t.biome, was)) { was = t.biome; ms = sorts[was]; ts = kinds[was]; rs = ready[was]; } TerrainDef got = null; bool can = true; for (int j = 0; j < ms.Length; j++)
                        {
                            var m = ms[j]; if (fert < m.minFertility || fert > m.maxFertility) continue; if (!rs[j]) { can = false; break; }
                            got = TerrainThreshold.TerrainAtValue(m.thresholds, ts[j] != null ? ts[j][z * w + x] : NoiseOf(m).GetValue(new IntVec3(x, 0, zs[z]))); if (got != null) break;
                        }
                        if (!can) (no ??= new List<int>()).Add(k); else if (got != null) v[t.i] = got;
                    }
                    if (no != null) lock (missing) missing.Add((no[0], no));
                });
                missing.Sort((p, q) => p.first.CompareTo(q.first)); open = missing.SelectMany(m => m.l).ToArray(); from = 0;
            }
        }
        // noise that only reads: the game's own kinds, and landforms laid over it
        static bool Noise(Verse.Noise.ModuleBase m, int depth)
        {
            if (m == null || depth > 24) return false; if (Making.NoiseBands.Plain(m, 0)) return true; var t = m.GetType(); if (t.Assembly != typeof(Map).Assembly && !Theirs(t.Assembly)) return false; if (t.Assembly == typeof(Map).Assembly && !Making.NoiseBands.Pure(t)) return false;
            if (m.modules != null) foreach (var x in m.modules) if (x == null || !Noise(x, depth + 1)) return false; return t.Assembly == typeof(Map).Assembly || Walk(m, 0, new HashSet<object>(ReferenceEqualityComparer.Instance), out _);
        }

        // ------------------------------------------------------------------------------------------------------------
        // Is everything in this tree of functions known to read only?
        static readonly HashSet<string> functions = new HashSet<string> { "Const`1", "Select`1", "SelectDiscrete`2", "Interpolate`1", "Dyadic`1", "Add", "Subtract", "Multiply", "Divide", "Lerp", "ScaleWithBias", "ScaleAround", "Min", "Max", "Invert", "Clamp", "SpanFunction", "Rotate`1", "ApplyCurve`1", "DeltaMap", "KernelAggregation`1", "BilinearDiscrete", "WrapCoords", "Transform`1", "Cache`1", "GridSlice`1",
            "NodeGridPerlin+NoiseFunction", "NodeInputBase+DiscreteFloatGridWrapper", "NodeInputBase+DiscreteTerrainGridWrapper", "NodeInputBase+DiscreteBiomeGridWrapper", "NodeOutputBiomeGrid+BiomeBorderFunc", "NodeTerrainGridNaturalPriority+Function", "NodeTerrainGridNaturalRock+RockGridFunction", "ExtensionUtils+ModuleAdapter", "ExtensionUtils+FunctionAdapter" };
        static readonly Dictionary<Assembly, bool> theirs = new Dictionary<Assembly, bool>(); static bool Theirs(Assembly a) { if (!theirs.TryGetValue(a, out bool b)) { var n = a.GetName().Name; theirs[a] = b = n == "TerrainGraph" || n == "GeologicalLandforms"; } return b; }
        static readonly Dictionary<Type, FieldInfo[]> fields = new Dictionary<Type, FieldInfo[]>();
        static FieldInfo[] Fields(Type t) { if (!fields.TryGetValue(t, out var l)) { var x = new List<FieldInfo>(); for (var b = t; b != null && b != typeof(object); b = b.BaseType) x.AddRange(b.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)); fields[t] = l = x.ToArray(); } return l; }
        static bool Known(Delegate f, out string no) => Walk(f, 0, new HashSet<object>(ReferenceEqualityComparer.Instance), out no);
        static bool Walk(object o, int depth, HashSet<object> seen, out string no)
        {
            no = ""; if (o == null) return true; var t = o.GetType(); if (Plain(t)) return true; if (!seen.Add(o)) return true; if (depth > 200) { no = "too deep"; return false; }
            if (o is Map || o is Def || o is MapComponent || o is TileMutatorWorker || o is MapGenFloatGrid || o is TerrainGrid) return true;
            if (t.IsArray) { var e = t.GetElementType(); if (Plain(e) || typeof(Def).IsAssignableFrom(e)) return true; foreach (var x in (Array)o) if (!Walk(x, depth + 1, seen, out no)) return false; return true; }
            if (o is IList l && t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>)) { var e = t.GetGenericArguments()[0]; if (Plain(e) || typeof(Def).IsAssignableFrom(e)) return true; foreach (var x in l) if (!Walk(x, depth + 1, seen, out no)) return false; return true; }
            if (o is Delegate d) { var m = d.Method; if (d.GetInvocationList().Length > 1 || m.DeclaringType != null && !Theirs(m.DeclaringType.Assembly)) { no = "a function from " + m.DeclaringType?.FullName; return false; } return Walk(d.Target, depth + 1, seen, out no); }
            if (o is Verse.Noise.ModuleBase p && t.Assembly == typeof(Map).Assembly) { if (Making.NoiseBands.Plain(p, 0) || Noise(p, 0)) return true; no = "noise of the kind " + t.Name; return false; }
            if (!Theirs(t.Assembly)) { no = "something of the kind " + t.FullName; return false; }
            string name = t.IsNested ? t.DeclaringType.Name + "+" + t.Name : t.Name; bool own = t.IsNested && (t.DeclaringType.Name == "GridFunction" || t.DeclaringType.Name == "CurveFunction") && functions.Contains(t.Name) || functions.Contains(name) || t.Name.StartsWith("<>c", StringComparison.Ordinal) || t.IsValueType || name == "GridKernel" || name == "TerrainPriority+PriorityOptions"; if (!own) { no = "a function of the kind " + name; return false; }
            foreach (var x in Fields(t)) if (!Plain(x.FieldType) && !Walk(x.GetValue(o), depth + 1, seen, out no)) return false; return true;
        }
        static bool Plain(Type t) => t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(IntVec3) || t == typeof(IntVec2) || t == typeof(Vector3) || t == typeof(Vector2);
    }
}
