using System; using System.Collections.Generic; using System.Diagnostics; using System.Linq; using System.Reflection; using System.Reflection.Emit; using System.Runtime.CompilerServices; using System.Threading; using HarmonyLib; using RimWorld; using UnityEngine; using Verse; using Verse.AI; using Verse.Noise;

namespace GoneToPlaid
{
    // As above, So below II: the floors above the ground. That mod goes over each of them tile by tile: what is below (rock, a roof, a building, nothing), how far it is to the edge of the rock, and then ground, roof and rock are put down
    // one tile after the other, each telling some 25 lists and grids. With twelve floors on a large map that is 20 million tiles, most of them open air. Here every floor is first worked out on paper from the finished floor right below it:
    // plain fields of bits say where there is rock, where a roof and where nothing (open air: whole rows at once); the distance to the edge, the ledges, the meadows and the kind of rock are worked out by all cores with that mod's own rules, numbers
    // and lots. Then the whole floor is put down together, and what the game keeps about rooms, walking and water is brought up to date once for each floor. The same ground, roofs, fog and rock on the same tiles; only the numbers of the things may differ.
    // It works with the version of that mod it was compared with (its code is checked). With any other version, that mod does it itself.
    public static unsafe class SkyFloors
    {
        public static bool Off, Verify; static bool looked, inside, known, others; public static string why = ""; public static long floors, tiles, air, rocks, single, cleared; public static double clearMs, paperMs, downMs, restMs; const BindingFlags A = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        internal static void Zero() { floors = tiles = air = rocks = single = cleared = 0; clearMs = paperMs = downMs = restMs = 0; }
        public static string Report() => floors == 0 ? (why == "" ? "" : "; sky floors: that mod's own way (" + why + ")") : $"; sky floors: {floors} ({tiles:N0} tiles, {air:N0} of them open air, {rocks:N0} rocks, {single:N0} tiles one by one): cleared {clearMs:0} ms, on paper {paperMs:0} ms, put down {downMs:0} ms, ore, caves and ponds {restMs:0} ms";
        static double Ms() => Stopwatch.GetTimestamp() * 1e3 / Stopwatch.Frequency;

        // that mod's own functions
        static Func<Map, IntVec3, Building, RoofDef, bool> builtBelow; static Func<Map, IntVec3, bool> pregenRoofOver; static Func<bool[], int, int, int, bool[]> dilate; static Func<Map, bool> inVacuum; static Func<Map, IntVec3, ThingDef> rockBelow; static Func<ThingDef, TerrainDef> mountainTopOf; static Func<RoofDef, ThingDef, TerrainDef> rooftopFor; static Func<RoofDef, bool> isRooftopRoof;
        static Func<Map, IntVec3, TerrainDef> unroofedTerrain; static Func<BiomeDef, float, TerrainDef> biomeGroundAt; static Func<BiomeDef, TerrainDef> arableFor; static Func<Map, BiomeDef, TerrainDef> gravelFor; static Func<Map, object, int, BiomeDef> biomeOf; static Action<Map, object, CellRect, List<IntVec3>> scatter; static Func<Map, CellRect, IntVec3, bool> isEnclosed; static Action<Map, CellRect, int, int, byte[], int[], object> tarns;
        static Action<byte[], bool[], int, int, int> despeckle; static Func<TerrainDef, ThingDef> rockOfFloor; static Func<object> settings; static Func<object, int, CellRect> rectOf; static Func<object, int> slotOf; static Action<Map, IntVec3> clearCell; static FieldInfo fSoil, fNatural, fMeadow, fScale, fTerrace, fReachMap; static MethodInfo mGen, mInner, mCarve; static Type active;
        static readonly (string, string, ulong)[] code =
        {
            ("ABSkyBandGen", "Generate", 0x580bbb2117178076), ("ABSkyBandGen", "Classify", 0x903f3493f5cc47a9), ("ABSkyBandGen", "TerraceWidth", 0x0990b9c0130bccb1), ("ABSkyBandGen", "Noise01", 0x78c20a385dc5fc04), ("ABSkyBandGen", "TopRock", 0x849bfab568ce5f38), ("ABSkyBandGen", "TopRockIfThin", 0x99ecb9f544e94200), ("ABSkyBandGen", "PregenRoofOver", 0xf8135dc89f4208ae), ("ABRockGen", "PickIndex", 0x624e15e4e254054d),
            ("ABBandedGeneration", "ClearCellHard", 0xad8dc79662071dcd), ("ABBands", "RooftopFor", 0xb9fc0f108f6cd056), ("ABSkySync", "UnroofedTerrain", 0x4dd5e361ee6d08bd), ("ABSkySync", "IsRooftopRoof", 0xcb4626ce0843b41e), ("ABRockTops", "RockBelow", 0x4202124ba5d5616a),
        };

        // a delegate for a function whose own types this mod can't name (they are handed over as plain objects)
        internal static D To<D>(MethodInfo m) where D : Delegate
        {
            var inv = typeof(D).GetMethod("Invoke"); var ps = inv.GetParameters().Select(p => p.ParameterType).ToArray(); var own = (m.IsStatic ? Type.EmptyTypes : new[] { m.DeclaringType }).Concat(m.GetParameters().Select(p => p.ParameterType)).ToArray(); if (own.Length != ps.Length) throw new Exception(m.Name + " takes " + own.Length + " things"); if (ps.SequenceEqual(own) && m.IsStatic && inv.ReturnType == m.ReturnType) return (D)Delegate.CreateDelegate(typeof(D), m);
            var d = new DynamicMethod("sky " + m.Name, inv.ReturnType, ps, typeof(SkyFloors).Module, true); var g = d.GetILGenerator(); for (int i = 0; i < ps.Length; i++) { g.Emit(OpCodes.Ldarg, i); if (ps[i] != own[i]) { if (own[i].IsValueType || ps[i] != typeof(object)) throw new Exception(m.Name + " takes a " + own[i].Name); g.Emit(OpCodes.Castclass, own[i]); } } g.Emit(m.IsStatic ? OpCodes.Call : OpCodes.Callvirt, m); if (inv.ReturnType != m.ReturnType && m.ReturnType.IsValueType) throw new Exception(m.Name + " gives a " + m.ReturnType.Name); g.Emit(OpCodes.Ret); return (D)d.CreateDelegate(typeof(D));
        }
        static Type T(string n) => AccessTools.TypeByName("AsAboveSoBelow." + n) ?? throw new Exception(n + " isn't there"); static MethodInfo M(string t, string n, params Type[] a) => (a.Length == 0 ? AccessTools.GetDeclaredMethods(T(t)).SingleOrDefault(m => m.Name == n) : AccessTools.DeclaredMethod(T(t), n, a)) ?? throw new Exception(t + "." + n + " isn't there");

        internal static void PutIn(Harmony h)
        {
            if (!PlaidMod.Settings.speedMaking) return; if (inside && Harmony.GetPatchInfo(mGen)?.Owners.Contains(h.Id) != true) inside = looked = false; if (looked) return; if (AccessTools.TypeByName("AsAboveSoBelow.ABSkyBandGen") == null) return; looked = true; why = "";
            try
            {
                foreach (var (t, n, want) in code) { var p = IslandsFast.Print(M(t, n)); if (p != want && !(n == "PickIndex" && p == 0xade713565ea83f34))   // (the game's own .NET writes long numbers with fewer digits)
                     throw new Exception($"this version isn't known: {t}.{n} {p:x16}"); }
                mGen = M("ABSkyBandGen", "Generate"); mInner = M("ABBandedGeneration", "CarveInner"); mCarve = M("ABBandedGeneration", "Carve");
                builtBelow = To<Func<Map, IntVec3, Building, RoofDef, bool>>(M("ABSkyBandGen", "BuiltBelow", typeof(Map), typeof(IntVec3), typeof(Building), typeof(RoofDef))); pregenRoofOver = To<Func<Map, IntVec3, bool>>(M("ABSkyBandGen", "PregenRoofOver")); dilate = To<Func<bool[], int, int, int, bool[]>>(M("ABSkyBandGen", "Dilate")); inVacuum = To<Func<Map, bool>>(M("ABOrbitRules", "InVacuum", typeof(Map))); rockBelow = To<Func<Map, IntVec3, ThingDef>>(M("ABRockTops", "RockBelow")); mountainTopOf = To<Func<ThingDef, TerrainDef>>(M("ABRockTops", "MountainTopOf")); rooftopFor = To<Func<RoofDef, ThingDef, TerrainDef>>(M("ABBands", "RooftopFor")); isRooftopRoof = To<Func<RoofDef, bool>>(M("ABSkySync", "IsRooftopRoof"));
                unroofedTerrain = To<Func<Map, IntVec3, TerrainDef>>(M("ABSkySync", "UnroofedTerrain")); biomeGroundAt = To<Func<BiomeDef, float, TerrainDef>>(M("ABSkyBandGen", "BiomeGroundAt")); arableFor = To<Func<BiomeDef, TerrainDef>>(M("ABSkyBandGen", "ArableTerrainFor")); gravelFor = To<Func<Map, BiomeDef, TerrainDef>>(M("ABBandRocks", "GravelFor")); biomeOf = To<Func<Map, object, int, BiomeDef>>(M("ABBandRocks", "BiomeOfBand")); scatter = To<Action<Map, object, CellRect, List<IntVec3>>>(M("ABUpperOre", "Scatter")); isEnclosed = To<Func<Map, CellRect, IntVec3, bool>>(M("ABSkyBandGen", "IsEnclosed")); tarns = To<Action<Map, CellRect, int, int, byte[], int[], object>>(M("ABSkyBandGen", "CarveTarns"));
                despeckle = To<Action<byte[], bool[], int, int, int>>(M("ABSkyBandGen", "Despeckle")); rockOfFloor = To<Func<TerrainDef, ThingDef>>(M("ABRockTops", "RockOfFloor")); settings = To<Func<object>>(AccessTools.PropertyGetter(T("ABMod"), "Settings")); rectOf = To<Func<object, int, CellRect>>(M("ABBandMap", "RectOfBand")); slotOf = To<Func<object, int>>(AccessTools.PropertyGetter(T("ABBandMap"), "Slot")); clearCell = To<Action<Map, IntVec3>>(M("ABBandedGeneration", "ClearCellHard"));
                var s = T("ABSettings"); FieldInfo F(Type t, string n, Type of) { var f = AccessTools.Field(t, n); if (f == null || f.FieldType != of) throw new Exception(t.Name + "." + n + " isn't there"); return f; } fSoil = F(s, "peakSoilFraction", typeof(float)); fNatural = F(s, "naturalPeaks", typeof(bool)); fMeadow = F(s, "peakMeadowCutoff", typeof(float)); fScale = F(s, "peakMeadowScale", typeof(float)); fTerrace = F(s, "peakTerraceMax", typeof(int)); fReachMap = F(T("ABStackedReach"), "map", typeof(Map)); active = AccessTools.TypeByName("VEF.Maps.ActiveTerrainDef");
                known = others = false; h.Patch(mGen, prefix: new HarmonyMethod(typeof(SkyFloors), nameof(Generate)) { priority = Priority.Last }); h.Patch(mInner, prefix: new HarmonyMethod(typeof(SkyFloors), nameof(Starts)), transpiler: new HarmonyMethod(typeof(SkyFloors), nameof(NoLoop)), finalizer: new HarmonyMethod(typeof(SkyFloors), nameof(Ends))); h.Patch(mCarve, prefix: new HarmonyMethod(typeof(SkyFloors), nameof(Window)) { priority = Priority.First }, finalizer: new HarmonyMethod(typeof(SkyFloors), nameof(WindowEnds)) { priority = Priority.Last }); inside = true;
            }
            catch (Exception e) { why = (e.InnerException ?? e).Message; }
        }
        static readonly AccessTools.FieldRef<MapEvents, Action<IntVec3>> groundOf = AccessTools.FieldRefAccess<MapEvents, Action<IntVec3>>("TerrainChanged"), roofOf = AccessTools.FieldRefAccess<MapEvents, Action<IntVec3>>("RoofChanged"), costOf = AccessTools.FieldRefAccess<MapEvents, Action<IntVec3>>("PathCostRecalculate"); static readonly AccessTools.FieldRef<MapEvents, Action<IntVec3, bool>> fogOf = AccessTools.FieldRefAccess<MapEvents, Action<IntVec3, bool>>("CellFogChanged");
        static void Bits(FogGrid f, int from, int n, bool to) { var g = f.fogGrid; for (int i = from; i < from + n; i++) if (g.IsSet(i) != to) g.Set(i, to); }
        static bool Wanted => !Off && PlaidMod.Settings.speedMaking && !Making.Off;
        // changes of other mods to putting down ground, roofs and rock
        static bool Others()
        {
            if (known) return others; known = true; bool P(Type t, string n, ModCompat.For f) { foreach (var m in AccessTools.GetDeclaredMethods(t)) if (m.Name == n && !m.IsAbstract && !m.IsGenericMethodDefinition && Optimizations.OthersPatch(m, f)) { why = "another mod changes " + t.Name + "." + n + " (" + string.Join(", ", ModCompat.Unknown(m, f)) + ")"; return true; } return false; }
            var g = ModCompat.For.Floors; others = P(typeof(TerrainGrid), "SetTerrain", g) || P(typeof(TerrainGrid), "DoTerrainChangedEffects", g) || P(typeof(FogGrid), "Unfog", g) || P(typeof(FogGrid), "UnfogWorker", g) || P(typeof(FogGrid), "Refog", g) || P(typeof(Pathing), "RecalculatePerceivedPathCostAt", g) || P(typeof(PathGrid), "CalculatedCostAt", ModCompat.For.Costs) || P(mGen.DeclaringType, "Generate", ModCompat.For.Anything) || RocksFast.OthersThere(out why); if (!others) why = "";
            if (!others && !testWater) { hygiene = AccessTools.TypeByName("DubsBadHygiene.MapComponent_Hygiene"); var m = hygiene == null ? null : AccessTools.DeclaredMethod(hygiene, "SetWaterCellsCache", new[] { typeof(IntVec3) }); setWater = m == null ? null : To<Action<object, IntVec3>>(m); if (hygiene != null && setWater == null) { others = true; why = "Dubs Bad Hygiene keeps its water in another way"; } }
            return others;
        }
        static Type hygiene; static Action<object, IntVec3> setWater; static bool testWater;

        // ---------------- rock of a new map (RocksFast): that mod keeps it away from floors it lays out itself later, and from everything but the ground floor when only that one is made. Both go by rows
        static int rowsKnown; static Func<Map, IntVec3, bool> doomed; static Func<Map, bool> alone; static Func<CellRect> aloneRect; static AccessTools.FieldRef<bool> skipRock;
        internal static bool RowsKnown()
        {
            if (rowsKnown != 0) return rowsKnown > 0; if (AccessTools.TypeByName("AsAboveSoBelow.ABBandScope") == null) { rowsKnown = 1; return true; }
            try { doomed = To<Func<Map, IntVec3, bool>>(M("ABDoomedBands", "InDoomedBand")); alone = To<Func<Map, bool>>(M("ABBandScope", "AppliesTo")); aloneRect = To<Func<CellRect>>(AccessTools.PropertyGetter(T("ABBandScope"), "Rect")); skipRock = AccessTools.StaticFieldRefAccess<bool>(AccessTools.Field(T("ABDoomedBands"), "SkipRockInSkyBands")); rowsKnown = 1; } catch (Exception e) { why = (e.InnerException ?? e).Message; rowsKnown = -1; } return rowsKnown > 0;
        }
        internal static void RockRows(Map m, out bool[] rock, out bool[] roof)
        {
            rock = roof = null; if (doomed == null) return; int h = m.Size.z; if (alone(m)) { var r = aloneRect(); if (r.minX > 0 || r.maxX < m.Size.x - 1) throw new Exception("the floor is narrower than the map"); roof = new bool[h]; for (int z = Math.Max(0, r.minZ); z <= r.maxZ && z < h; z++) roof[z] = true; }
            if (skipRock()) { rock = new bool[h]; for (int z = 0; z < h; z++) rock[z] = !doomed(m, new IntVec3(0, 0, z)) && (roof == null || roof[z]); } else rock = roof;
        }

        // ---------------- the whole of it: things that go are taken out of the list of all things together
        static void Window(Map __0, out bool __state) => __state = Wanted && MapGenBulkDespawn.Enter(__0, false); static void WindowEnds(bool __state) => MapGenBulkDespawn.Exit(__state);

        // ---------------- a floor is cleared: only where there is something, and the fog in whole rows
        [ThreadStatic] static Map now; static void Starts(Map __0) => now = Wanted && MapGenerator.mapBeingGenerated == __0 && !Others() ? __0 : null; static void Ends() => now = null;
        static IEnumerable<CodeInstruction> NoLoop(IEnumerable<CodeInstruction> code)
        {
            var l = code.ToList(); var each = AccessTools.Method(typeof(CellRect), "GetEnumerator"); int n = l.Count(c => c.operand is MethodInfo m && m == each); if (n != 1) { why = "its floors are cleared in another way"; return l; }
            foreach (var c in l) if (c.operand is MethodInfo m && m == each) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(SkyFloors), nameof(Cells)); } return l;
        }
        static CellRect.Enumerator Cells(ref CellRect r) { var m = now; if (m == null || r.minX != 0 || r.Width != m.Size.x || r.minZ < 0 || r.maxZ >= m.Size.z) return r.GetEnumerator(); Clear(m, r); return new CellRect(0, 0, 0, 0).GetEnumerator(); }
        static void Clear(Map m, CellRect r)
        {
            double t = Ms(); int w = m.Size.x, h = r.Height, z0 = r.minZ; var lists = m.thingGrid.thingGrid; var some = new List<int>[h]; WorkScheduler.For(h, 16, (a, b) => { for (int z = a; z < b; z++) { List<int> l = null; for (int i = (z0 + z) * w, e = i + w; i < e; i++) if (lists[i].Count != 0) (l ??= new List<int>()).Add(i); some[z] = l; } });
            foreach (var l in some) if (l != null) foreach (int i in l) if (lists[i].Count != 0) { clearCell(m, new IntVec3(i % w, 0, i / w)); cleared++; }
            var hear = fogOf(m.events); var game = m.pathFinder?.MapData; var who = new List<Action<IntVec3, bool>>(); if (hear != null) foreach (var d in hear.GetInvocationList()) if (!(d.Target is PathFinderMapData p && p == game && p.lastGatherTick < 0)) who.Add((Action<IntVec3, bool>)d);
            var fog = m.fogGrid; if (m.designationManager.AllDesignations.Count > 0 || Current.ProgramState == ProgramState.Playing) foreach (var c in r) fog.Unfog(c); else { Bits(fog, z0 * w, w * h, false); foreach (var a in who) foreach (var c in r) a(c, false); }
            clearMs += Ms() - t;
        }

        // ---------------- a floor
        static bool Generate(Map __0, object __1, int __2, List<ThingDef> __3, List<Perlin> __4, bool __runOriginal)
        {
            if (!__runOriginal || now != __0 || __0 == null || __3 == null || __4 == null || __4.Count == 0 || __3.Count < __4.Count || __3.Count > 200) return true; var m = __0; var r = rectOf(__1, __2); int slot = slotOf(__1); if (r.minX != 0 || r.Width != m.Size.x || r.minZ - slot < 0 || r.maxZ >= m.Size.z || slot < r.Height) return true;
            var lots = Rand.StateCompressed; bool begun = false; try { Lay(m, __1, __2, __3, __4, r, slot, ref begun); floors++; return false; }
            catch (Exception e) { if (begun) throw; Rand.StateCompressed = lots; Off = true; why = "it failed: " + (e.InnerException ?? e).Message; Log.Warning("[Gone to Plaid] The floors above the ground couldn't be worked out ahead; As above, So below II does it itself. " + e); return true; }
        }
        static float Of(object s, FieldInfo f, float or) => s == null ? or : (float)f.GetValue(s);
        static void Rows(Perlin p, int x, int z, int n, double[] o) => NoiseWide.Row(p, x, z, n, o);
        static float To01(double v) => (float)(v + 1.0) * 0.5f;

        static void Lay(Map m, object bands, int band, List<ThingDef> rocks_, List<Perlin> noises, CellRect r, int slot, ref bool begun)
        {
            double t0 = Ms(); int w = r.Width, h = r.Height, n = w * h, z0 = r.minZ, up = z0 * w, dn = (z0 - slot) * w; var tg = m.terrainGrid; var top = TileNumbers.Tops(m); var roofs = TileNumbers.Roofs(m); var eds = m.edificeGrid.innerArray; int defs = DefDatabase<TerrainDef>.DefCount + 1;
            // 1. the floor below: rock (a thick roof of rock, or something to dig out), what holds a roof of rock, what somebody has built
            var rise = new bool[n]; var solid = new bool[n]; var built = new bool[n]; var firstRise = new int[h]; var lastRise = new int[h]; var made = new sbyte[defs]; int anyBuilt = 0, anyRise = 0; rockOfFloor(TerrainDefOf.Soil);
            WorkScheduler.For(h, 8, (a, b) =>
            {
                bool seen = false, high = false; for (int z = a; z < b; z++) for (int x = 0, i = z * w, q = dn + i; x < w; x++, i++, q++)
                {
                    var ro = roofs[q]; var ed = eds[q]; if (ro == null && ed == null) { var g = top[q]; if (g == null) continue; var k = made[g.index]; if (k == 0) made[g.index] = k = (sbyte)(builtBelow(m, new IntVec3(x, 0, z0 - slot + z), null, null) ? 2 : 1); if (k == 2) built[i] = seen = true; continue; }
                    bool thick = ro != null && ro.isNatural && ro.isThickRoof; solid[i] = thick || ed != null && ed.def.mineable; if (thick) rise[i] = high = true; if (builtBelow(m, new IntVec3(x, 0, z0 - slot + z), ed, ro)) built[i] = seen = true;
                }
                if (seen) Interlocked.Exchange(ref anyBuilt, 1); if (high) Interlocked.Exchange(ref anyRise, 1);
            });
            // rock hangs together: from the thick roofs on over everything that is rock
            if (anyRise != 0)
            {
                var edge = new List<int>[h]; WorkScheduler.For(h, 8, (a, b) => { for (int z = a; z < b; z++) { List<int> l = null; for (int x = 0, i = z * w; x < w; x++, i++) { if (!rise[i]) continue; bool open = false; for (int dz = -1; dz <= 1 && !open; dz++) { int zz = z + dz; if ((uint)zz >= (uint)h) continue; for (int dx = -1; dx <= 1; dx++) { int xx = x + dx; if ((uint)xx < (uint)w && solid[zz * w + xx] && !rise[zz * w + xx]) { open = true; break; } } } if (open) (l ??= new List<int>()).Add(i); } edge[z] = l; } });
                var stack = new Stack<int>(); foreach (var l in edge) if (l != null) foreach (int i in l) stack.Push(i); while (stack.Count > 0) { int i = stack.Pop(), x = i % w, z = i / w; for (int dz = -1; dz <= 1; dz++) { int zz = z + dz; if ((uint)zz >= (uint)h) continue; for (int dx = -1; dx <= 1; dx++) { int xx = x + dx; if ((uint)xx >= (uint)w) continue; int j = zz * w + xx; if (solid[j] && !rise[j]) { rise[j] = true; stack.Push(j); } } } }
            }
            // 2. beside buildings
            bool[] over = null; if (anyBuilt != 0 && !inVacuum(m)) { var ring = dilate(built, w, h, 1); for (int i = 0; i < n; i++) { if (!ring[i]) continue; var c = new IntVec3(i % w, 0, z0 - slot + i / w); if (roofs[dn + i] != null && pregenRoofOver(m, c)) { over ??= new bool[n]; over[i] = true; rise[i] = false; } } } var near = anyBuilt != 0 ? dilate(built, w, h, 2) : null;
            // 3. ledge, rock or meadow
            var s = settings(); var kind = Kinds(rise, near, w, h, s, firstRise, lastRise, out var far);
            float soil = Mathf.Clamp(Of(s, fSoil, 0.15f), 0f, 0.5f); var p1 = new Perlin(0.05, 2.0, 0.5, 5, Rand.Range(0, int.MaxValue), QualityMode.Medium); var p2 = new Perlin(0.06, 2.0, 0.5, 4, Rand.Range(0, int.MaxValue), QualityMode.Medium); var biome = biomeOf(m, bands, band); var arable = arableFor(biome ?? m.Biome); var gravel = gravelFor(m, biome); TerrainDef rich = null, ground = null; TerrainDef mud = TerrainDefOf.Mud ?? TerrainDefOf.Soil; float rare = 1f - soil; if (anyRise != 0) { rich = biomeGroundAt(biome, 0.95f) ?? TerrainDefOf.SoilRich ?? arable; ground = biomeGroundAt(biome, 0.6f) ?? TerrainDefOf.Soil; }
            // 4. ground and rock of every tile. Rows with nothing below are open air as a whole
            var open_ = (TerrainDef)AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABDefOf"), "AB_OpenAir").GetValue(null); var newTop = new TerrainDef[n]; var rock = new byte[n]; long airTiles = 0, rockTiles = 0; int nk = noises.Count; string bad = null;
            WorkScheduler.For(h, 4, (a, b) =>
            {
                var o = new double[nk][]; for (int k = 0; k < nk; k++) o[k] = new double[w]; var m1 = new double[w]; var m2 = new double[w]; long av = 0, rv = 0; for (int z = a; z < b; z++)
                {
                    int at = z * w, qt = dn + at, x0 = firstRise[z], x1 = lastRise[z]; bool noise = false, meadow = false; int Pick(int x) { if (!noise) { noise = true; for (int k = 0; k < nk; k++) Rows(noises[k], x0, z0 + z, x1 - x0 + 1, o[k]); } double best = double.MinValue; int g = 0; for (int k = 0; k < nk; k++) if (o[k][x - x0] > best) { best = o[k][x - x0]; g = k; } return g; }
                    int PickOne(int x) { double best = double.MinValue; int g = 0; for (int k = 0; k < nk; k++) { double v = noises[k].GetValue(x, 0.0, z0 + z); if (v > best) { best = v; g = k; } } return g; }
                    for (int x = 0; x < w; x++)
                    {
                        int i = at + x; byte k = kind[i]; if (k == 0) { var ro = roofs[qt + x]; var below = new IntVec3(x, 0, z0 - slot + z); if (over != null && over[i] || isRooftopRoof(ro)) { newTop[i] = rooftopFor(ro, ro == RoofDefOf.RoofRockThin ? rockBelow(m, below) ?? rocks_[PickOne(x)] : null); continue; } if (ro != null) { newTop[i] = mountainTopOf(rockBelow(m, below) ?? rocks_[PickOne(x)]); continue; } if (eds[qt + x] == null) { newTop[i] = open_; av++; continue; } var t = unroofedTerrain(m, below); newTop[i] = t; if (t == open_) av++; continue; }
                        if (k == 1) { newTop[i] = mountainTopOf(rockBelow(m, new IntVec3(x, 0, z0 - slot + z)) ?? rocks_[Pick(x)]); continue; }
                        if (k == 2) { int g = Pick(x); rock[i] = (byte)(g + 1); newTop[i] = mountainTopOf(rocks_[g]); rv++; continue; }
                        if (k == 3) { if (!meadow) { meadow = true; Rows(p1, x0, z0 + z, x1 - x0 + 1, m1); Rows(p2, x0, z0 + z, x1 - x0 + 1, m2); } float n1 = To01(m1[x - x0]), n2 = To01(m2[x - x0]); newTop[i] = (n1 < 0.22f ? rocks_[Pick(x)].building?.naturalTerrain ?? gravel : n1 < 0.4f ? gravel : n1 > rare ? n2 > 0.8f ? rich : arable : n2 > 0.9f ? mud : ground) ?? gravel; continue; }
                        bad = "a tile of kind " + k;
                    }
                }
                Interlocked.Add(ref airTiles, av); Interlocked.Add(ref rockTiles, rv);
            });
            if (bad != null) throw new Exception(bad); for (int i = 0; i < n; i++) if (newTop[i] == null) throw new Exception("a tile without ground"); air += airTiles; tiles += n; paperMs += Ms() - t0; t0 = Ms();

            // 5. put it down
            begun = true; Down(m, w, h, z0, newTop, rock, rocks_); rocks += rockTiles; downMs += Ms() - t0; t0 = Ms();

            // 6. what is left to that mod: ore, closed caves, ponds
            var cells = new List<IntVec3>((int)rockTiles); if (rockTiles > 0) { for (int i = 0; i < n; i++) if (kind[i] == 2) cells.Add(new IntVec3(i % w, 0, z0 + i / w)); scatter(m, bands, r, cells); var shut = new bool[n]; WorkScheduler.For(cells.Count, 4096, (a, b) => { for (int q = a; q < b; q++) { var c = cells[q]; if (isEnclosed(m, r, c)) shut[(c.z - z0) * w + c.x] = true; } }); Refog(m, w, h, z0, shut); }
            tarns(m, r, w, h, kind, far, s); restMs += Ms() - t0;
        }

        // How far each tile of rock is from the edge (the ring around it counts as one step, corners too), and from that and two noises: 1 ledge, 2 rock, 3 meadow
        static byte[] Kinds(bool[] rise, bool[] near, int w, int h, object s, int[] first, int[] last, out int[] far)
        {
            int n = w * h; var d = new int[n]; far = d; var k = new byte[n]; bool any = false, all = true; WorkScheduler.For(h, 16, (a, b) => { bool some = false, full = true; for (int z = a; z < b; z++) { int f = -1, l = -2; for (int x = 0, i = z * w; x < w; x++, i++) if (rise[i]) { if (f < 0) f = x; l = x; d[i] = int.MaxValue; some = true; } else full = false; first[z] = f; last[z] = l; } if (some) any = true; if (!full) all = false; });
            if (any && !all)
            {
                // (the way with steps in eight directions, every step one: there and back over the rows)
                const int big = int.MaxValue - 1; for (int z = 0; z < h; z++) { int at = z * w; for (int x = 0; x < w; x++) { int i = at + x; int v = d[i]; if (v == 0) continue; int q = big; if (x > 0 && d[i - 1] < q) q = d[i - 1]; if (z > 0) { int j = i - w; if (d[j] < q) q = d[j]; if (x > 0 && d[j - 1] < q) q = d[j - 1]; if (x < w - 1 && d[j + 1] < q) q = d[j + 1]; } if (q < big && q + 1 < v) d[i] = q + 1; } }
                for (int z = h - 1; z >= 0; z--) { int at = z * w; for (int x = w - 1; x >= 0; x--) { int i = at + x; int v = d[i]; if (v == 0) continue; int q = big; if (x < w - 1 && d[i + 1] < q) q = d[i + 1]; if (z < h - 1) { int j = i + w; if (d[j] < q) q = d[j]; if (x > 0 && d[j - 1] < q) q = d[j - 1]; if (x < w - 1 && d[j + 1] < q) q = d[j + 1]; } if (q < big && q + 1 < v) d[i] = q + 1; } }
            }
            if (s != null && !(bool)fNatural.GetValue(s)) { WorkScheduler.For(h, 16, (a, b) => { for (int i = a * w; i < b * w; i++) if (rise[i]) k[i] = d[i] <= 1 ? (byte)1 : (byte)2; }); return k; }
            float cut = Mathf.Clamp(Of(s, fMeadow, 0.62f), 0.45f, 0.75f), scale = Mathf.Clamp(Of(s, fScale, 0.024f), 0.012f, 0.048f); int most = Mathf.Clamp(s == null ? 4 : (int)fTerrace.GetValue(s), 1, 6); var p1 = new Perlin(scale, 2.0, 0.5, 5, Rand.Range(0, int.MaxValue), QualityMode.Medium); var p2 = new Perlin(0.035, 2.0, 0.5, 4, Rand.Range(0, int.MaxValue), QualityMode.Medium); if (!any) return k;
            WorkScheduler.For(h, 4, (a, b) =>
            {
                var n1 = new double[w]; var n2 = new double[w]; for (int z = a; z < b; z++)
                {
                    int x0 = first[z], x1 = last[z]; if (x0 < 0) continue; Rows(p1, x0, z, x1 - x0 + 1, n1); bool two = false; for (int x = x0, i = z * w + x0; x <= x1; x++, i++)
                    {
                        if (!rise[i]) continue; int v = d[i]; if ((near == null || !near[i]) && To01(n1[x - x0]) > cut) { k[i] = v <= 1 ? (byte)1 : (byte)3; continue; }
                        if (v <= 1) { k[i] = 1; continue; } if (v > most) { k[i] = 2; continue; } if (!two) { two = true; Rows(p2, x0, z, x1 - x0 + 1, n2); } k[i] = v <= Terrace(To01(n2[x - x0]), most) ? (byte)1 : (byte)2;
                    }
                }
            });
            despeckle(k, rise, w, h, 2); return k;
        }
        static int Terrace(float n, int most) { if (n < 0.5f || most <= 1) return 1; return Mathf.Clamp(1 + Mathf.FloorToInt(Mathf.Pow(Mathf.InverseLerp(0.5f, 1f, n), 1.6f) * most), 1, most); }

        // ground, roofs and rock of a floor. Nothing stands there (it was cleared before)
        static void Down(Map m, int w, int h, int z0, TerrainDef[] newTop, byte[] rock, List<ThingDef> rocks_)
        {
            int n = w * h, up = z0 * w; var tg = m.terrainGrid; var top = TileNumbers.Tops(m); var under = TileNumbers.Unders(m); var color = TileNumbers.Colors(m); var found = TileNumbers.Founds(m); var temp = TileNumbers.Temps(m); var roofs = TileNumbers.Roofs(m); var lists = m.thingGrid.thingGrid; var snow = m.snowGrid; var sand = m.sandGrid; bool white = snow != null && snow.depthGrid.IsCreated && snow.totalDepth != 0, sandy = sand != null && sand.depthGrid.IsCreated && sand.totalDepth != 0, marks = m.designationManager.AllDesignations.Count > 0;
            // tiles that need more than new ground are done the game's own way (glowing or temporary ground, ground that does something, a thing that came back, water that is kept in a list)
            var plain = new sbyte[DefDatabase<TerrainDef>.DefCount + 1]; bool Plain(TerrainDef d) { var v = plain[d.index]; if (v == 0) plain[d.index] = v = d.temporary || d.isFoundation || d.layerable || d.glowRadius > 0f || active != null && active.IsInstanceOfType(d) ? (sbyte)-1 : (sbyte)1; return v > 0; } bool Wet(TerrainDef d) => d.IsWater || d.tags != null && d.tags.Count > 0;
            var odd = new List<int>[h]; var wet = new List<int>[h]; var game = new bool[n]; var ways = m.pathing.contexts.Values.Select(c => c.pathGrid).ToList(); var walked = ways.Select(p => p.dirty.IsCreated ? null : new bool[n]).ToList(); int changed = 0; var heavy = RoofDefOf.RoofRockThick;
            WorkScheduler.For(h, 8, (a, b) => { for (int z = a; z < b; z++) for (int x = 0, i = z * w, g = up + i; x < w; x++, i++, g++) { var old = top[g]; if (old == null || !Plain(old) || !Plain(newTop[i]) || lists[g].Count != 0 || marks || found.There && found[g] != null || temp.There && temp[g] != null) { (odd[z] ??= new List<int>()).Add(i); game[i] = true; continue; } if (Wet(old) || Wet(newTop[i])) (wet[z] ??= new List<int>()).Add(i); } });
            foreach (var l in wet) if (l != null) foreach (int i in l) { int g = up + i; var c = new IntVec3(i % w, 0, z0 + i / w); if (top[g].IsWater) tg.waterCells.Remove(c); if (newTop[i].IsWater) tg.waterCells.Add(c); }
            WorkScheduler.For(h, 8, (a, b) =>
            {
                for (int z = a; z < b; z++) for (int x = 0, i = z * w, g = up + i; x < w; x++, i++, g++) { roofs[g] = rock[i] != 0 ? heavy : null; if (game[i]) continue; top[g] = newTop[i]; under[g] = null; color[g] = null; }
                for (int k = 0; k < ways.Count; k++) { var p = ways[k]; var was = walked[k]; if (was == null) continue; for (int i = a * w, g = up + i; i < b * w; i++, g++) { if (game[i]) continue; bool before = p.WalkableFast(g); p.pathGrid[g] = p.CalculatedCostAt(new IntVec3(i % w, 0, z0 + i / w), true, IntVec3.Invalid, null); if (before != p.WalkableFast(g)) was[i] = true; } }
            });
            for (int k = 0; k < ways.Count; k++) if (walked[k] == null) { var p = ways[k]; for (int i = 0; i < n; i++) if (!game[i]) p.dirty.Set(up + i, true); } else if (changed == 0 && Array.IndexOf(walked[k], true) >= 0) changed = 1;
            if (white || sandy) for (int i = 0; i < n; i++) if (!game[i] && !newTop[i].holdSnowOrSand) { var c = new IntVec3(i % w, 0, z0 + i / w); if (white && snow.depthGrid[up + i] != 0f) snow.SetDepth(c, 0f); if (sandy && sand.depthGrid[up + i] != 0f) sand.SetDepth(c, 0f); }
            foreach (var l in odd) if (l != null) foreach (int i in l) { tg.SetTerrain(new IntVec3(i % w, 0, z0 + i / w), newTop[i]); single++; }
            // everybody who wants to know that ground or roofs changed
            var first = new IntVec3(0, 0, z0); tg.SetTerrain(first, newTop[0]); m.mapDrawer.MapMeshDirty(first, MapMeshFlagDefOf.Roofs); tg.drawerInt?.SetDirty(); m.roofGrid.drawerInt?.SetDirty(); m.fertilityGrid.Drawer.SetDirty(); if ((Map)fReachMap.GetValue(null) == m) fReachMap.SetValue(null, null);
            var data = m.pathFinder?.MapData; bool Asleep(Delegate d) => d.Target is PathFinderMapData p && p == data && p.lastGatherTick < 0 && !Making.Off || d.Target is LavaFXComponent; void Say(Action<IntVec3> all) { if (all == null) return; foreach (var d in all.GetInvocationList()) if (!Asleep(d)) { var a = (Action<IntVec3>)d; for (int i = 0; i < n; i++) a(new IntVec3(i % w, 0, z0 + i / w)); } } Say(groundOf(m.events)); Say(roofOf(m.events)); Say(costOf(m.events));
            if (setWater != null) { var k = m.components.FirstOrDefault(x => x.GetType() == hygiene); if (k != null) foreach (var l in wet) if (l != null) foreach (int i in l) setWater(k, new IntVec3(i % w, 0, z0 + i / w)); }
            var all_ = new int[n]; for (int i = 0; i < n; i++) all_[i] = up + i; WeatherTiles.CameAll(m, all_, n); MapChanges.CameAll(m, all_, n);
            // rock, all at once
            RocksFast.PutRows(m, z0, h, rock, rocks_); m.reachability?.ClearCache(); Again(m, w, h, z0);
        }
        // the game's map of rooms: this floor is looked at anew the next time somebody asks
        static void Again(Map m, int w, int h, int z0)
        {
            if (!m.regionAndRoomUpdater.initialized) return; var g = m.regionGrid.regionGrid; var y = m.regionDirtyer; int from = Math.Max(0, z0 - 1), to = Math.Min(m.Size.z, z0 + h + 1); for (int z = from; z < to; z++) { Region was = null; for (int i = z * w, e = i + w; i < e; i++) { var q = g[i]; if (q == null || ReferenceEquals(q, was)) continue; was = q; if (q.valid) y.SetRegionDirty(q, true); } }
            var p = m.pathing.Normal.pathGrid; bool all = p.dirty.IsCreated; for (int z = z0; z < z0 + h; z++) for (int x = 0, i = z * w; x < w; x++, i++) if (all || p.WalkableFast(i)) y.dirtyCells.Add(new IntVec3(x, 0, z));
        }
        static void Refog(Map m, int w, int h, int z0, bool[] shut)
        {
            var f = m.fogGrid; int up = z0 * w; var hear = fogOf(m.events); var game = m.pathFinder?.MapData; bool heard = hear != null && hear.GetInvocationList().Any(d => !(d.Target is PathFinderMapData p && p == game && p.lastGatherTick < 0)); if (heard || Current.ProgramState == ProgramState.Playing) { for (int i = 0; i < shut.Length; i++) if (shut[i]) f.Refog(CellRect.SingleCell(new IntVec3(i % w, 0, z0 + i / w))); return; }
            for (int z = 0; z < h; z++) for (int x = 0, i = z * w; x < w;) { if (!shut[i + x]) { x++; continue; } int a = x; while (x < w && shut[i + x]) x++; Bits(f, up + i + a, x - a, true); }
        }

        // An area (allowed, water ...) changes on a tile: the part of the map this tile belongs to forgets what it knew about areas. The game asks for that part in a way that first brings the whole map of rooms up to date. When ground is
        // laid tile by tile while a mod keeps areas of water (Dubs Bad Hygiene), that happened after each single tile, and each time took longer the larger the map. A part that has to be made anew knows nothing yet, so there is nothing to forget.
        [HarmonyPatch(typeof(Area), "MarkDirty")]
        static class AreaMarks
        {
            static bool Prepare() => PlaidMod.Settings.speedMaking; public static long asked;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) { var get = AccessTools.Method(typeof(GridsUtility), nameof(GridsUtility.GetRegion), new[] { typeof(IntVec3), typeof(Map), typeof(RegionType) }); foreach (var c in code) { if (c.operand is MethodInfo m && m == get) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(AreaMarks), nameof(There)); } yield return c; } }
            static Region There(IntVec3 c, Map m, RegionType t) { asked++; if (!c.InBounds(m)) return null; var r = m.regionGrid.GetValidRegionAt_NoRebuild(c); return r != null && (r.type & t) != 0 ? r : null; }
        }
    }
}
