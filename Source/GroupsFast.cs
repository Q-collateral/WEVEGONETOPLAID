using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace GoneToPlaid
{
    // Groups of junk (GenStep_ScatterGroup: battlefields, crystals, wrecked caravans). To see whether a group fits at a place, the game tries every thing of the group in every direction on every tile of an area of up to 33 x 33,
    // and makes a new list of what stands on each tile for each of these tries: about 25,000 lists, 1 to 5 ms and a megabyte of garbage for one place. When few places will do, a step asks hundreds of thousands of them.
    // Here what stands on a tile is looked at once and kept as one of three answers: nothing in the way, in the way of everything, ask the game. The dice are thrown the same number of times in the same order, so the
    // same things stand at the same places.
    public static class GroupsFast
    {
        const byte Clear = 1, Blocked = 2, Ask = 3; const int B = 6;
        static byte[] state = new byte[0]; static int[] age = new int[0]; static int now = 1, W, H, across; static Map of; static bool looked, right, within; static readonly Dictionary<GenStep_ScatterGroup, bool> fits = new Dictionary<GenStep_ScatterGroup, bool>();
        public static string why = ""; public static long made, walls;
        public static void Zero() { made = walls = 0; } public static void Forget() { state = new byte[0]; age = new int[0]; of = null; wallsOf = null; wallX = new int[0]; rowStart = new int[0]; fits.Clear(); } public static void Again() { looked = false; }
        public static string Report() => made == 0 ? (why.Length > 0 ? "groups of junk: the game's way, " + why : "") : $"groups of junk: {made:N0} places worked out without lists";
        // things only change when a group is put down
        internal static void Changed() { now++; }

        [HarmonyPatch(typeof(GenStep_ScatterGroup), nameof(GenStep_ScatterGroup.Generate))]
        static class Patch_Step { static bool Prepare() => PlaidMod.Settings.speedMapPieces; [HarmonyPriority(Priority.First)] static void Prefix() { within = true; now++; } static void Finalizer() { within = false; now++; } }

        // the game's own code and nobody else's in it
        static readonly (string name, ulong code)[] own = { ("CalculateScatterInformation", 0x22d2599fabc46e71), ("g__CanSpawn", 0x26a741fdf83cbaf1), ("g__WritePossibleRotations", 0x8376e8c57986444c), ("IndoorRuinSpot", 0x8b8585cfbf0b12e9), ("GetGroup", 0x2381c3208ee94dc6) };
        internal static MethodBase Own(string n) => AccessTools.GetDeclaredMethods(typeof(GenStep_ScatterGroup)).First(m => m.Name == n || m.Name.EndsWith(n) || m.Name.Contains(n));
        static Func<GenStep_ScatterGroup, Map, GenStep_ScatterGroup.ScatterGroup> group;
        static void Look()
        {
            looked = true; right = false; why = "";
            try
            {
                foreach (var (n, code) in own)
                {
                    var m = Own(n); if (code != 0 && IslandsFast.Print(m) != code) { why = n + " looks different in this game version"; return; }
                    var p = Harmony.GetPatchInfo(m); if (p == null) continue; string me = Optimizations.Id; var other = p.Prefixes.Concat(p.Transpilers).Concat(n == "CalculateScatterInformation" ? Enumerable.Empty<Patch>() : p.Postfixes.Concat(p.Finalizers)).FirstOrDefault(x => !x.owner.StartsWith(me) && !(n == "CalculateScatterInformation" && Harmless(x.PatchMethod)));
                    if (other != null) { why = other.owner + " changes " + n; return; }
                }
                group ??= AccessTools.MethodDelegate<Func<GenStep_ScatterGroup, Map, GenStep_ScatterGroup.ScatterGroup>>(AccessTools.DeclaredMethod(typeof(GenStep_ScatterGroup), "GetGroup")); right = true;
            }
            catch (Exception e) { why = (e.InnerException ?? e).Message; }
        }
        // a change that only turns a place down before it is worked out says so itself
        internal static bool Harmless(MethodInfo m) => m?.DeclaringType?.GetField("OnlyTurnsDown", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) != null;

        static bool Fits(GenStep_ScatterGroup s)
        {
            if (fits.TryGetValue(s, out bool y)) return y; y = s.groups != null && s.groups.Count > 0;
            if (y) foreach (var g in s.groups) { if (g == null || g.spawnAtCenter != null || g.things == null || g.things.Count == 0 || g.things.Count > 16) { y = false; break; } foreach (var t in g.things) if (t?.thing == null || t.thing.category == ThingCategory.Plant || t.thing.category == ThingCategory.Filth || t.thing.size.x < 1 || t.thing.size.z < 1 || !OnItsTile(t.thing)) { y = false; break; } if (!y) break; }
            return fits[s] = y;
        }

        static bool OnItsTile(ThingDef d) { var c = new IntVec3(500, 0, 500); for (int q = 0; q < 4; q++) if (!GenAdj.OccupiedRect(c, new Rot4(q), d.size).Contains(c)) return false; return true; }
        internal static bool Can(GenStep_ScatterGroup s, Map map) { if (!looked) Look(); return right && map?.thingGrid != null && Fits(s); }

        // ---------------- what stands on a tile
        static void Ready(Map map, CellRect r)
        {
            if (!ReferenceEquals(of, map) || W != map.Size.x || H != map.Size.z) { of = map; W = map.Size.x; H = map.Size.z; across = (W >> B) + 1; if (state.Length < W * H) state = new byte[W * H]; int n = across * ((H >> B) + 1); if (age.Length < n) age = new int[n]; else Array.Clear(age, 0, age.Length); now++; wallsOf = null; }
            for (int bz = r.minZ >> B; bz <= r.maxZ >> B; bz++) for (int bx = r.minX >> B; bx <= r.maxX >> B; bx++)
            {
                int b = bz * across + bx; if (age[b] == now) continue; age[b] = now; int x0 = bx << B, n = Math.Min(W, x0 + (1 << B)) - x0; if (n > 0) for (int z = bz << B, e = Math.Min(H, z + (1 << B)); z < e; z++) Array.Clear(state, z * W + x0, n);
            }
        }
        static byte Tile(ThingGrid grid, int i)
        {
            var l = grid.ThingsListAtFast(i); byte s = Clear;
            for (int k = 0; k < l.Count; k++) { var d = l[k].def; var c = d.category; if (c == ThingCategory.Item || c == ThingCategory.Pawn || !d.destroyable || d.IsEdifice()) { s = Blocked; break; } if (c != ThingCategory.Plant && c != ThingCategory.Filth) s = Ask; }
            return state[i] = s;
        }
        static ThingDef asking; static readonly Predicate<Thing> inTheWay = t => t.def == asking || t.def.category != ThingCategory.Plant && t.def.category != ThingCategory.Filth;
        static bool Free(ThingGrid grid, Map map, ThingDef d, IntVec3 at, Rot4 rot, CellRect r)
        {
            bool ask = false; for (int z = r.minZ; z <= r.maxZ; z++) for (int x = r.minX, i = z * W + x; x <= r.maxX; x++, i++) { byte s = state[i]; if (s == 0) s = Tile(grid, i); if (s == Blocked) return false; if (s == Ask) ask = true; }
            if (!ask) return true; asking = d; return !GenSpawn.WouldWipeAnythingWith(at, rot, d, map, inTheWay);
        }

        // ---------------- is a wall near?
        static List<Thing> wallsOf; static int wallsAt, wallCount; static int[] wallX = new int[0], rowStart = new int[0];
        static bool Indoor(CellRect r, Map map)
        {
            float a = (r.minX - r.maxX) * 2f, b = (r.minZ - r.maxZ) * 2f, near = a * a + b * b; var c = r.CenterCell; if (!c.GetTerrain(map).BuildableByPlayer) return false; var l = map.listerThings.ThingsOfDef(ThingDefOf.Wall); int n = l.Count; if (n == 0) return false;
            if (n < 64) { for (int i = 0; i < n; i++) if (l[i].Position.DistanceToSquared(c) < near) return true; return false; }
            if (!ReferenceEquals(wallsOf, l) || wallsAt != now || wallCount != n)
            {
                wallsOf = l; wallsAt = now; wallCount = n; walls++; if (rowStart.Length < H + 2) rowStart = new int[H + 2]; else Array.Clear(rowStart, 0, rowStart.Length); if (wallX.Length < n) wallX = new int[n + n / 4];
                for (int i = 0; i < n; i++) { var p = l[i].Position; if ((uint)p.x >= (uint)W || (uint)p.z >= (uint)H) { wallsOf = null; for (int k = 0; k < n; k++) if (l[k].Position.DistanceToSquared(c) < near) return true; return false; } rowStart[p.z + 2]++; }
                for (int z = 2; z < H + 2; z++) rowStart[z] += rowStart[z - 1]; for (int i = 0; i < n; i++) { var p = l[i].Position; wallX[rowStart[p.z + 1]++] = p.x; }
                for (int z = 0; z < H; z++) { int s = rowStart[z], e = rowStart[z + 1]; if (e - s > 1) Array.Sort(wallX, s, e - s); }
            }
            int R = (int)Math.Ceiling(Math.Sqrt(near)); for (int z = Math.Max(0, c.z - R), e = Math.Min(H - 1, c.z + R); z <= e; z++)
            {
                int s = rowStart[z], t = rowStart[z + 1]; if (s == t) continue; int dz = z - c.z, k = Array.BinarySearch(wallX, s, t - s, c.x); if (k < 0) k = ~k; else { if (dz * dz < near) return true; continue; }
                if (k < t) { int dx = wallX[k] - c.x; if (dx * dx + dz * dz < near) return true; } if (k > s) { int dx = wallX[k - 1] - c.x; if (dx * dx + dz * dz < near) return true; }
            }
            return false;
        }

        // ---------------- the whole group, as the game does it
        static float[] key = new float[16]; static GenStep_ScatterGroup.ThingWeight[] order = new GenStep_ScatterGroup.ThingWeight[16]; static int[] cells = new int[0], plain = new int[0]; static bool[] taken = new bool[0]; static readonly Rot4[] dirs = new Rot4[4];
        static void Swap(int a, int b) { var o = order[a]; order[a] = order[b]; order[b] = o; float k = key[a]; key[a] = key[b]; key[b] = k; }
        static void Sort(int n)   // as List.Sort does it for up to 16
        {
            if (n == 2) { if (key[1] > key[0]) Swap(0, 1); return; } if (n == 3) { if (key[1] > key[0]) Swap(0, 1); if (key[2] > key[0]) Swap(0, 2); if (key[2] > key[1]) Swap(1, 2); return; }
            for (int i = 0; i < n - 1; i++) { var o = order[i + 1]; float k = key[i + 1]; int j = i; while (j >= 0 && key[j] < k) { key[j + 1] = key[j]; order[j + 1] = order[j]; j--; } key[j + 1] = k; order[j + 1] = o; }
        }
        static int Directions(ThingDef d) { if (!d.rotatable) { dirs[0] = Rot4.North; return 1; } dirs[0] = Rot4.North; dirs[1] = Rot4.East; dirs[2] = Rot4.South; dirs[3] = Rot4.West; for (int n = 3; n > 0; n--) { int k = Rand.RangeInclusive(0, n); var x = dirs[k]; dirs[k] = dirs[n]; dirs[n] = x; } return 4; }

        internal static bool Work(GenStep_ScatterGroup s, IntVec3 loc, Map map, ref CellRect rect, List<GenStep_ScatterGroup.ThingSpawn> outs, Func<bool> allowed)
        {
            made++; if (!within) now++; var g = group(s, map); uint dice = Rand.iterations; int radius = g.clusterRectRadius.RandomInRange; bool direct = g.clusterRectRadius.max > g.clusterRectRadius.min && Rand.iterations == dice + 1; rect = CellRect.CenteredOn(loc, radius); if (!rect.InBounds(map)) return false; Ready(map, rect); if (g.indoorRuin != Indoor(rect, map)) return false;
            var things = g.things; int n = things.Count, throws = 0, smallest = int.MaxValue; for (int i = 0; i < n; i++) { order[i] = things[i]; if (things[i].thing.rotatable) throws += 3; smallest = Math.Min(smallest, things[i].thing.size.Area); }
            var grid = map.thingGrid; int w = rect.maxX - rect.minX + 1, h = rect.maxZ - rect.minZ + 1, area = w * h, count = 0, minX = rect.minX, minZ = rect.minZ; bool valid = allowed();
            for (int z = 0; z < h; z++) for (int x = 0, i = (minZ + z) * W + minX; x < w; x++, i++)
            {
                byte st = state[i]; if (st == 0) st = Tile(grid, i); int thrown = 0;
                if (!valid || st == Blocked) thrown = throws;
                else
                {
                    var c = new IntVec3(minX + x, 0, minZ + z); bool can = false;
                    for (int k = 0; k < n && !can; k++) { var d = things[k].thing; if (d.rotatable) thrown += 3; if (d.size.x == 1 && d.size.z == 1 && st == Clear) { can = true; break; } for (int q = 0, e = d.rotatable ? 4 : 1; q < e; q++) { var rot = new Rot4(q); var r = GenAdj.OccupiedRect(c, rot, d.size); if (r.minX >= minX && r.minZ >= minZ && r.maxX <= rect.maxX && r.maxZ <= rect.maxZ && Free(grid, map, d, c, rot, r)) { can = true; break; } } }
                    if (can) count++;
                }
                if (thrown > 0) { if (direct) Rand.iterations += (uint)thrown; else for (int k = 0; k < thrown; k++) { var _ = Rand.Int; } }
            }
            var cover = g.coveredCellsPer10Cells; int least = (int)((float)count / 10f * cover.TrueMin), most = (int)((float)count / 10f * cover.TrueMax), want = (int)((float)count / 10f * cover.RandomInRange), have = 0;
            if (taken.Length < area) { taken = new bool[area]; cells = new int[area]; plain = Enumerable.Range(0, area).ToArray(); } else Array.Clear(taken, 0, area);
            if (outs.Count > 0) foreach (var o in outs) { var r = o.occupiedRect; for (int z = Math.Max(minZ, r.minZ); z <= Math.Min(rect.maxZ, r.maxZ); z++) for (int x = Math.Max(minX, r.minX); x <= Math.Min(rect.maxX, r.maxX); x++) taken[(z - minZ) * w + x - minX] = true; }
            while (have < want)
            {
                for (int i = 0; i < n; i++) key[i] = order[i].weight * Rand.Value; if (n > 1) Sort(n); bool put = false;
                for (int k = 0; k < n && !put; k++)
                {
                    var d = order[k].thing; int size = d.size.Area, ways = Directions(d), left = area; if (have + size > most) { Rand.Range(0, left); continue; }
                    Buffer.BlockCopy(plain, 0, cells, 0, area * 4);
                    while (left > 0 && !put)
                    {
                        int at = Rand.Range(0, left), i = cells[at], x = i % w, z = i / w; cells[at] = cells[left - 1]; cells[left - 1] = i; left--; if (!valid) continue; int m = (minZ + z) * W + minX + x; if (taken[i] || state[m] == Blocked) continue; var c = new IntVec3(minX + x, 0, minZ + z);
                        for (int q = 0; q < ways; q++)
                        {
                            var rot = dirs[q]; var r = GenAdj.OccupiedRect(c, rot, d.size); if (r.minX < minX || r.minZ < minZ || r.maxX > rect.maxX || r.maxZ > rect.maxZ) continue; bool over = false; for (int zz = r.minZ - minZ; zz <= r.maxZ - minZ && !over; zz++) for (int xx = r.minX - minX; xx <= r.maxX - minX; xx++) if (taken[zz * w + xx]) { over = true; break; }
                            if (over || !Free(grid, map, d, c, rot, r)) continue; for (int zz = r.minZ - minZ; zz <= r.maxZ - minZ; zz++) for (int xx = r.minX - minX; xx <= r.maxX - minX; xx++) taken[zz * w + xx] = true;
                            outs.Add(new GenStep_ScatterGroup.ThingSpawn { def = d, occupiedRect = r, pos = c, rotation = rot, sourceGroup = g, stackSize = g.stackSizeRange.RandomInRange, spawnForbidden = g.spawnForbidden }); have += r.Area; put = true; break;
                        }
                    }
                }
                if (!put) break;
            }
            return have >= least;
        }
    }
}
