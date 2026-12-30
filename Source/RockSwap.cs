using System; using System.Collections.Generic; using System.Diagnostics; using System.Linq; using System.Reflection; using System.Runtime.InteropServices; using HarmonyLib; using RimWorld; using Verse; using Verse.AI;

namespace GoneToPlaid
{
    // Features of a tile that turn all rock of a map into another kind: jadeite mountains (Vanilla Landmarks Expanded), chocolate mountains (Alpha Biomes). They go from tile to tile, take the rock there away and put the other one down. Each rock is
    // looked for in the list of all things and the whole list behind it moves up by one: on a map of 1300 x 1300 that took four and a half minutes. Here all rocks are taken away together and the others are put down together (RocksFast).
    // The same rock on the same tiles, and as many lots are drawn as before; a rock with something else on its tile or a building beside it is changed the other mod's way.
    public static class RockSwap
    {
        static readonly (string type, string defs, string def, ulong code)[] known = { ("VanillaExplorationExpanded.TileMutatorWorker_JadeiteMountains", "VanillaExplorationExpanded.InternalDefOf", "VEE_MineableJadeite", 0x7cef872ca13ade6a), ("AlphaBiomes.TileMutatorWorker_ChocolateMountains", "AlphaBiomes.InternalDefOf", "AB_MineableChocolate", 0xf81e85ad35a89d91) };
        static readonly Dictionary<Type, FieldInfo> into = new Dictionary<Type, FieldInfo>(); static bool looked, asked, others; public static bool Off; public static string why = ""; public static long swaps, rocks, single; public static double ms; internal static void Zero() { swaps = rocks = single = 0; ms = 0; }
        public static string Report() => swaps == 0 ? (why == "" ? "" : "; rock turned into another kind: the other mod's way (" + why + ")") : $"; {rocks:N0} rocks turned into another kind in {ms:0} ms ({single:N0} one by one)"; const BindingFlags A = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        internal static void PutIn(Harmony h)
        {
            if (!PlaidMod.Settings.speedMaking) return; if (looked && into.Count > 0 && into.Keys.Any(t => Harmony.GetPatchInfo(AccessTools.DeclaredMethod(t, "GenerateCriticalStructures"))?.Owners.Contains(h.Id) != true)) { looked = false; into.Clear(); } if (looked) return;
            foreach (var (tn, dn, def, code) in known)
            {
                var t = AccessTools.TypeByName(tn); if (t == null) continue; looked = true; try { var m = AccessTools.DeclaredMethod(t, "GenerateCriticalStructures", new[] { typeof(Map) }); var f = AccessTools.Field(AccessTools.TypeByName(dn), def); if (m == null || f == null || IslandsFast.Print(m) != code) { why = "this version of " + t.Name + " isn't known" + (m == null ? "" : $" ({IslandsFast.Print(m):x16})"); continue; } h.Patch(m, prefix: new HarmonyMethod(typeof(RockSwap), nameof(Prefix)) { priority = Priority.Last }); into[t] = f; } catch (Exception e) { why = (e.InnerException ?? e).Message; }
            }
        }
        static bool Others()
        {
            if (asked) return others; asked = true; bool P(Type t, string n) { foreach (var m in AccessTools.GetDeclaredMethods(t)) if (m.Name == n && !m.IsAbstract && !m.IsGenericMethodDefinition && Optimizations.OthersPatch(m, ModCompat.For.Gone)) { why = "another mod changes " + t.Name + "." + n + " (" + string.Join(", ", ModCompat.Unknown(m, ModCompat.For.Gone)) + ")"; return true; } return false; }
            others = P(typeof(Mineable), "Destroy") || P(typeof(Building), "Destroy") || P(typeof(ThingWithComps), "Destroy") || P(typeof(Thing), "Destroy") || P(typeof(Building), "DeSpawn") || P(typeof(ThingWithComps), "DeSpawn") || P(typeof(Thing), "DeSpawn") || P(typeof(Entity), "DeSpawn") || P(typeof(Thing), "Discard") || P(typeof(MapEvents), "Notify_BuildingDespawned") || P(typeof(MapEvents), "Notify_ThingDespawned") || P(typeof(ThingGrid), "Deregister") || P(typeof(ThingGrid), "DeregisterInCell") || P(typeof(EdificeGrid), "DeRegister") || P(typeof(CoverGrid), "DeRegister")
                || P(typeof(OverlayDrawer), "DisposeHandle") || P(typeof(SmoothSurfaceDesignatorUtility), "Notify_BuildingDespawned") || P(typeof(SmoothableWallUtility), "Notify_BuildingDestroying") || P(typeof(FogGrid), "Notify_FogBlockerRemoved") || P(typeof(GenConstruct), "GetAttachedBuildings") || P(typeof(InstallBlueprintUtility), "CancelBlueprintsFor") || P(typeof(RegionListersUpdater), "DeregisterInRegions") || P(typeof(AttackTargetsCache), "Notify_ThingDespawned") || P(typeof(TickManager), "DeRegisterAllTickabilityFor");
            if (!others && RocksFast.OthersThere(out var r)) { others = true; why = r; } return others;
        }
        static bool Prefix(TileMutatorWorker __instance, Map __0, bool __runOriginal)
        {
            if (!__runOriginal || Off || __0 == null || MapGenerator.mapBeingGenerated != __0 || Making.Off || Current.ProgramState == ProgramState.Playing || ModCompat.Preview || !into.TryGetValue(__instance.GetType(), out var f) || !(f.GetValue(null) is ThingDef to) || Others() || !(__0.spawnedThings is ThingOwner<Thing>)) return true;
            bool entered = MapGenBulkDespawn.Enter(__0, false); try { Swap(__0, to); } finally { MapGenBulkDespawn.Exit(entered); } swaps++; return false;
        }
        static uint Lots => (uint)(Rand.StateCompressed >> 32); static void Skip(uint n) { ulong s = Rand.StateCompressed; Rand.StateCompressed = (s & 0xffffffffUL) | ((ulong)(uint)((uint)(s >> 32) + n) << 32); }

        static void Swap(Map m, ThingDef to)
        {
            long t0 = Stopwatch.GetTimestamp(); int w = m.Size.x, h = m.Size.z; var lists = m.thingGrid.thingGrid; bool[] all = null; if ((object)m.AllCells is CellRect r) { all = new bool[h]; if (r.minX > 0 || r.maxX < w - 1) throw new Exception("a part of the map"); for (int z = Math.Max(r.minZ, 0); z <= r.maxZ && z < h; z++) all[z] = true; }
            Buried.OpenAll(m, all);
            var plain = new sbyte[DefDatabase<ThingDef>.DefCount + 1]; bool Plain(Thing t) { var d = t.def; var v = plain[d.index]; if (v == 0) plain[d.index] = v = t.GetType() == typeof(Mineable) && RocksFast.Ordinary(d) && !ModCompat.OneByOne(d) && ListerThings.EverListable(d, ListerThingsUse.Global) ? (sbyte)1 : (sbyte)-1; return v > 0 && t.GetType() == typeof(Mineable); }
            // which tiles: 1 a plain rock with nothing else on its tile and no other building beside it, 2 everything else that can be made smooth
            var what = new byte[w * h]; WorkScheduler.For(h, 8, (a, b) =>
            {
                for (int z = a; z < b; z++) { if (all != null && !all[z]) continue; for (int x = 0, i = z * w; x < w; x++, i++) { var l = lists[i]; int n = l.Count; if (n == 0) continue; Thing t = null; for (int k = 0; k < n; k++) if (l[k].def.building?.smoothedThing != null) { t = l[k]; break; } if (t == null) continue; what[i] = 2; if (n == 1 && Plain(t) && t.questTags == null) what[i] = 1; } }
            });
            WorkScheduler.For(h, 8, (a, b) => { for (int z = a; z < b; z++) for (int x = 0, i = z * w; x < w; x++, i++) { if (what[i] != 1) continue; bool other = false; for (int dz = -1; dz <= 1 && !other; dz++) for (int dx = -1; dx <= 1; dx++) { int xx = x + dx, zz = z + dz; if ((uint)xx >= (uint)w || (uint)zz >= (uint)h) continue; var l = lists[zz * w + xx]; for (int k = 0; k < l.Count; k++) if (l[k].def.category == ThingCategory.Building && l[k].GetType() != typeof(Mineable)) { other = true; break; } } if (other) what[i] = 3; } });
            // the first two of each kind go the other mod's way: how many lots are drawn for one?
            void One(int i) { var c = new IntVec3(i % w, 0, i / w); var l = lists[i]; for (int k = 0; k < l.Count; k++) if (l[k].def.building?.smoothedThing != null) { l[k].Destroy(); break; } GenSpawn.Spawn(to, c, m); single++; }
            long lots = -1; bool same = true; var seen = new Dictionary<ThingDef, int>(); long count = 0; for (int i = 0; i < what.Length; i++) { if (what[i] != 1) continue; var d = lists[i][0].def; seen.TryGetValue(d, out int q); if (q >= 2) { count++; continue; } seen[d] = q + 1; uint was = Lots; what[i] = 0; One(i); long n = (uint)(Lots - was); if (lots < 0) lots = n; else if (lots != n) same = false; }
            if (!same || count < 64) { for (int i = 0; i < what.Length; i++) if (what[i] != 0) One(i); ms += (Stopwatch.GetTimestamp() - t0) * 1e3 / Stopwatch.Frequency; return; }
            // away with them
            var gone = new List<Thing>((int)count); for (int i = 0; i < what.Length; i++) if (what[i] == 1) gone.Add(lists[i][0]); var hearBuilt = ModCompat.Listeners(builtOf(m.events)); var hearCame = ModCompat.Listeners(cameOf(m.events)); foreach (var a in hearBuilt) foreach (var t in gone) a((Building)t); foreach (var a in hearCame) foreach (var t in gone) a(t);
            var lt = m.listerThings; foreach (var t in gone) lt.Remove(t); var ed = m.edificeGrid.innerArray; var cover = m.coverGrid?.innerArray; var link = m.linkGrid?.linkGrid; WorkScheduler.For(gone.Count, 4096, (a, b) => { for (int q = a; q < b; q++) { var t = gone[q]; int i = t.positionInt.z * w + t.positionInt.x; lists[i].Clear(); ed[i] = null; if (cover != null) cover[i] = null; if (link != null) link[i] = LinkFlags.None; t.holdingOwner = null; t.mapIndexOrState = -2; } });
            var list = PlantsFast.InnerOf((ThingOwner<Thing>)m.spawnedThings); { var s = CollectionsMarshal.AsSpan(list); int k = 0; for (int i = 0; i < s.Length; i++) { var t = s[i]; if (t.mapIndexOrState != -2 || t.holdingOwner != null) s[k++] = t; } list.RemoveRange(k, list.Count - k); }
            // and the others down
            var put = new byte[w * h]; for (int i = 0; i < what.Length; i++) if (what[i] == 1) put[i] = 1; RocksFast.PutRows(m, 0, h, put, new List<ThingDef> { to }); Skip((uint)(lots * count)); rocks += count; for (int i = 0; i < what.Length; i++) if (what[i] > 1) One(i);
            if (m.regionAndRoomUpdater.initialized) { var y = m.regionDirtyer; Region last = null; var g = m.regionGrid.regionGrid; for (int z = 0; z < h; z++) for (int x = 0, i = z * w; x < w; x++, i++) { if (put[i] == 0) continue; for (int dz = -1; dz <= 1; dz++) for (int dx = -1; dx <= 1; dx++) { int xx = x + dx, zz = z + dz; if ((uint)xx >= (uint)w || (uint)zz >= (uint)h) continue; var v = g[zz * w + xx]; if (v == null || ReferenceEquals(v, last)) continue; last = v; if (v.valid) y.SetRegionDirty(v, true); } } }
            m.reachability?.ClearCache(); ms += (Stopwatch.GetTimestamp() - t0) * 1e3 / Stopwatch.Frequency;
        }
        static readonly AccessTools.FieldRef<MapEvents, Action<Building>> builtOf = AccessTools.FieldRefAccess<MapEvents, Action<Building>>("BuildingDespawned"); static readonly AccessTools.FieldRef<MapEvents, Action<Thing>> cameOf = AccessTools.FieldRefAccess<MapEvents, Action<Thing>>("ThingDespawned");
    }
}
